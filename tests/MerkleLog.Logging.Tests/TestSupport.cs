using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace MerkleLog.Logging.Tests;

/// <summary>A temporary folder, deleted after the test.</summary>
public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "merkle-log-tests", Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
    }
}

/// <summary>A received POST /v1/entries.</summary>
public sealed record ReceivedEntry(string Source, string Text, Guid ClientId, string? ApiKey);

/// <summary>A fake Merkle Log Service: answers with the next status of a script, then 201, and records every request.</summary>
public sealed class FakeMerkleLog : HttpMessageHandler
{
    private readonly ConcurrentQueue<Func<HttpResponseMessage>> _script = new();

    public ConcurrentQueue<ReceivedEntry> Requests { get; } = new();

    /// <summary>Entries stored, deduplicated by client id like the real service.</summary>
    public ConcurrentDictionary<Guid, ReceivedEntry> Stored { get; } = new();

    public void Then(HttpStatusCode status, TimeSpan? retryAfter = null) => _script.Enqueue(() =>
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent("{\"detail\":\"scripted\"}") };
        if (retryAfter is { } after) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(after);
        return response;
    });

    public void ThenNetworkError() => _script.Enqueue(() => throw new HttpRequestException("connection refused"));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.RequestUri!.AbsolutePath.ShouldBe("/v1/entries");
        using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var entry = new ReceivedEntry(
            body.RootElement.GetProperty("source").GetString()!,
            body.RootElement.GetProperty("text").GetString()!,
            body.RootElement.GetProperty("client_id").GetGuid(),
            request.Headers.TryGetValues("X-Api-Key", out var keys) ? keys.Single() : null);
        Requests.Enqueue(entry);

        if (_script.TryDequeue(out var next)) return next();

        bool created = Stored.TryAdd(entry.ClientId, entry);
        return new HttpResponseMessage(created ? HttpStatusCode.Created : HttpStatusCode.OK) { Content = new StringContent("{}") };
    }
}

public static class Wait
{
    public static async Task Until(Func<bool> condition, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("condition not met in time");
            await Task.Delay(20);
        }
    }
}
