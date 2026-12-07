using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace MerkleLog.Logging;

/// <summary>Body of <c>POST /v1/entries</c>.</summary>
internal sealed record AppendEntryBody(
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("client_id")] Guid ClientId);

/// <summary>What happened to one delivery attempt.</summary>
internal abstract record DeliveryOutcome
{
    /// <summary>The service stored the entry (201) or already had it (200).</summary>
    public sealed record Delivered : DeliveryOutcome;

    /// <summary>The service refused the entry itself (400, 413, 422): retrying would never work.</summary>
    public sealed record Rejected(string Reason) : DeliveryOutcome;

    /// <summary>Try again later. <paramref name="Misconfigured"/> marks a bad key or URL, retried at the slowest pace.</summary>
    public sealed record Retry(string Reason, TimeSpan? RetryAfter, bool Misconfigured) : DeliveryOutcome;
}

/// <summary>
/// Sends the buffered entries to the Merkle Log Service, one at a time and in order, at least once.
/// </summary>
/// <remarks>
/// <para>An entry leaves the buffer only after the service acknowledged it, that is once it is committed on a majority
/// of replicas. Every retry sends the same <c>client_id</c>, so a retry after a lost answer never creates a duplicate.</para>
/// <para>Failures are retried with an exponential backoff with jitter, and <c>Retry-After</c> is honoured.</para>
/// </remarks>
internal sealed class LogShipper(
    DiskSpool spool,
    HttpClient http,
    MerkleLogOptions options,
    TimeProvider time,
    Action<string> diagnostics)
{
    private readonly CancellationTokenSource _idle = new();
    private readonly CancellationTokenSource _hard = new();
    private volatile bool _draining;
    private int _failedAttempts;
    private long _delivered;
    private long _rejected;

    /// <summary>Entries acknowledged by the service since the start.</summary>
    public long Delivered => Interlocked.Read(ref _delivered);

    /// <summary>Entries the service refused, kept in <c>rejected.log</c>.</summary>
    public long Rejected => Interlocked.Read(ref _rejected);

    /// <summary>The reason of the last failed attempt, or <see langword="null"/> once a delivery succeeds.</summary>
    public string? LastError { get; private set; }

    /// <summary>Since when the service cannot be reached, or <see langword="null"/>.</summary>
    public DateTimeOffset? FailingSince { get; private set; }

    /// <summary>The delivery loop. Returns when <see cref="StopAsync"/> is called.</summary>
    public async Task RunAsync()
    {
        CancellationToken hard = _hard.Token;
        while (!hard.IsCancellationRequested)
        {
            try
            {
                if (!spool.TryPeek(out SpoolRecord? record, out string raw, out long next))
                {
                    if (_draining) return;
                    await spool.WaitForDataAsync(TimeSpan.FromSeconds(5), _idle.Token).ConfigureAwait(false);
                    continue;
                }

                if (record is null)
                {
                    spool.SaveRejected(raw, "unreadable line in the buffer");
                    spool.Ack(next, seq: null);
                    continue;
                }

                DeliveryOutcome outcome = await SendAsync(record, hard).ConfigureAwait(false);
                switch (outcome)
                {
                    case DeliveryOutcome.Delivered:
                        spool.Ack(next, record.Seq);
                        Interlocked.Increment(ref _delivered);
                        OnSuccess();
                        break;

                    case DeliveryOutcome.Rejected r:
                        spool.SaveRejected(raw, r.Reason);
                        spool.Ack(next, record.Seq);
                        Interlocked.Increment(ref _rejected);
                        diagnostics($"merkle-log: entry {record.Seq} refused by the service ({r.Reason}); kept in rejected.log");
                        break;

                    case DeliveryOutcome.Retry r:
                        OnFailure(r.Reason);
                        if (_draining) return; // shutting down: what is left stays on disk for the next start
                        await Task.Delay(NextDelay(r), time, hard).ConfigureAwait(false);
                        break;
                }
            }
            catch (OperationCanceledException) when (_idle.IsCancellationRequested || hard.IsCancellationRequested)
            {
                if (hard.IsCancellationRequested) return;
                // idle wait interrupted by StopAsync: loop once more to drain
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                diagnostics($"merkle-log: buffer error: {e.Message}");
                try { await Task.Delay(options.MaxRetryDelay, time, hard).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>Sends what is left for at most <paramref name="drainTimeout"/>, then stops.</summary>
    public async Task StopAsync(Task loop, TimeSpan drainTimeout)
    {
        _draining = true;
        await _idle.CancelAsync().ConfigureAwait(false);
        try
        {
            await loop.WaitAsync(drainTimeout, time).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // the service is slow or down: the rest stays on disk
        }
        await _hard.CancelAsync().ConfigureAwait(false);
        try { await loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        if (spool.BufferedBytes > 0)
            diagnostics($"merkle-log: stopped with {spool.BufferedBytes} byte(s) still buffered; they are sent at the next start");
    }

    /// <summary>One <c>POST /v1/entries</c>.</summary>
    internal async Task<DeliveryOutcome> SendAsync(SpoolRecord record, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(options.RequestTimeout);

        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/entries")
        {
            Content = JsonContent.Create(new AppendEntryBody(record.Source, record.Text, record.Id)),
        };
        if (!string.IsNullOrEmpty(options.ApiKey)) request.Headers.Add("X-Api-Key", options.ApiKey);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            return new DeliveryOutcome.Retry($"cannot reach the service: {e.Message}", null, false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new DeliveryOutcome.Retry($"no answer within {options.RequestTimeout.TotalSeconds:0.#} s", null, false);
        }

        using (response)
        {
            int status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode) return new DeliveryOutcome.Delivered();

            TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta
                ?? (response.Headers.RetryAfter?.Date is { } date ? date - time.GetUtcNow() : null);
            string reason = $"HTTP {status} {response.ReasonPhrase}";

            return response.StatusCode switch
            {
                HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnprocessableEntity
                    => new DeliveryOutcome.Rejected($"{reason}: {await ReadDetailAsync(response).ConfigureAwait(false)}"),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    => new DeliveryOutcome.Retry($"{reason}: check MerkleLog:ApiKey", retryAfter, true),
                HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                    => new DeliveryOutcome.Retry($"{reason}: check MerkleLog:Url", retryAfter, true),
                _ => new DeliveryOutcome.Retry(reason, retryAfter, false), // 408, 429, 5xx...
            };
        }
    }

    /// <summary>Exponential backoff with jitter: base·2^(n-1), capped, times a random factor in [0.5, 1].</summary>
    internal TimeSpan NextDelay(DeliveryOutcome.Retry retry)
    {
        TimeSpan max = options.MaxRetryDelay;
        TimeSpan delay = retry.Misconfigured
            ? max
            : TimeSpan.FromTicks((long)Math.Min(max.Ticks, options.MinRetryDelay.Ticks * Math.Pow(2, Math.Min(_failedAttempts - 1, 30))));
        delay *= 0.5 + Random.Shared.NextDouble() * 0.5;
        if (retry.RetryAfter is { } after && after > delay) delay = after < max ? after : max;
        return delay;
    }

    private void OnFailure(string reason)
    {
        _failedAttempts++;
        LastError = reason;
        if (FailingSince is null)
        {
            FailingSince = time.GetUtcNow();
            diagnostics($"merkle-log: cannot deliver ({reason}); buffering on disk and retrying");
        }
    }

    private void OnSuccess()
    {
        if (FailingSince is { } since)
            diagnostics($"merkle-log: delivery resumed after {_failedAttempts} failed attempt(s) over {(time.GetUtcNow() - since).TotalSeconds:0} s");
        _failedAttempts = 0;
        LastError = null;
        FailingSince = null;
    }

    private static async Task<string> ReadDetailAsync(HttpResponseMessage response)
    {
        string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return body.Length > 500 ? body[..500] : body;
    }
}
