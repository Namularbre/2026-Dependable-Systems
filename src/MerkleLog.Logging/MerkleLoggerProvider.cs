using System.Reflection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MerkleLog.Logging;

/// <summary>A snapshot of the provider, for a health check or a dashboard.</summary>
/// <param name="Enabled">Whether the provider ships anything (<c>MerkleLog:Url</c> is set).</param>
/// <param name="Source">The <c>source</c> of the entries, <c>HOSTNAME/APP-NAME</c>.</param>
/// <param name="BufferedBytes">Bytes on disk not acknowledged yet.</param>
/// <param name="NextSequenceId">The internal sequence number of the next entry.</param>
/// <param name="LastAcknowledgedSequenceId">The last sequence number the service acknowledged.</param>
/// <param name="Delivered">Entries acknowledged since the start.</param>
/// <param name="Rejected">Entries refused by the service since the start.</param>
/// <param name="Dropped">Entries dropped because the buffer was full, since the start.</param>
/// <param name="FailingSince">Since when deliveries fail, or <see langword="null"/>.</param>
/// <param name="LastError">The reason of the last failure, or <see langword="null"/>.</param>
public sealed record MerkleLogStatus(
    bool Enabled,
    string? Source,
    long BufferedBytes,
    long NextSequenceId,
    long LastAcknowledgedSequenceId,
    long Delivered,
    long Rejected,
    long Dropped,
    DateTimeOffset? FailingSince,
    string? LastError);

/// <summary>
/// An <see cref="ILoggerProvider"/> that writes every log event as an RFC 5424 message into a disk buffer, and ships
/// the buffer to the Merkle Log Service in the background, at least once and in order.
/// </summary>
/// <remarks>
/// Logging never blocks on the network: <see cref="ILogger.Log{TState}"/> only appends a line to a local file.
/// Configure the levels under <c>Logging:MerkleLog:LogLevel</c>.
/// </remarks>
[ProviderAlias("MerkleLog")]
public sealed class MerkleLoggerProvider : ILoggerProvider
{
    private readonly MerkleLogOptions _options;
    private readonly TimeProvider _time;
    private readonly Action<string> _diagnostics;
    private readonly DiskSpool? _spool;
    private readonly HttpClient? _http;
    private readonly LogShipper? _shipper;
    private readonly Task? _loop;
    private readonly ITimer? _flushTimer;
    private readonly SyslogHeader? _header;
    private readonly string? _source;
    private int _disposed;

    /// <summary>Creates the provider from the bound <see cref="MerkleLogOptions"/>.</summary>
    public MerkleLoggerProvider(IOptions<MerkleLogOptions> options)
        : this(options.Value, handler: null, TimeProvider.System, message => Console.Error.WriteLine(message))
    {
    }

    internal MerkleLoggerProvider(MerkleLogOptions options, HttpMessageHandler? handler, TimeProvider time, Action<string> diagnostics)
    {
        _options = options;
        _time = time;
        _diagnostics = diagnostics;
        if (!options.Enabled) return;

        string host = string.IsNullOrWhiteSpace(options.HostName) ? Environment.MachineName : options.HostName;
        string app = string.IsNullOrWhiteSpace(options.AppName) ? Assembly.GetEntryAssembly()?.GetName().Name ?? "app" : options.AppName;
        _header = new SyslogHeader(Math.Clamp(options.Facility, 0, 23), host, app, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _source = $"{host}/{app}";
        if (_source.Length > 255) _source = _source[..255];

        string root = string.IsNullOrWhiteSpace(options.SpoolDirectory)
            ? Path.Combine(Path.GetTempPath(), "merkle-log")
            : options.SpoolDirectory;
        string folder = Path.Combine(root, string.Concat(host.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_')));
        _spool = new DiskSpool(folder, options.MaxBufferBytes, options.SegmentBytes);

        string url = options.Url!.EndsWith('/') ? options.Url : options.Url + "/";
        _http = new HttpClient(handler ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(1) })
        {
            BaseAddress = new Uri(url),
            Timeout = Timeout.InfiniteTimeSpan, // per request, see MerkleLogOptions.RequestTimeout
        };

        _shipper = new LogShipper(_spool, _http, options, time, diagnostics);
        _loop = Task.Run(_shipper.RunAsync);
        _flushTimer = time.CreateTimer(_ => SyncQuietly(), null, options.FlushInterval, options.FlushInterval);
        diagnostics($"merkle-log: shipping logs of {_source} to {url}, buffer in {folder}");
    }

    /// <summary>The current state of the buffer and of the deliveries.</summary>
    public MerkleLogStatus Status => _spool is null || _shipper is null
        ? new MerkleLogStatus(false, null, 0, 0, 0, 0, 0, 0, null, null)
        : new MerkleLogStatus(true, _source, _spool.BufferedBytes, _spool.NextSeq, _spool.LastAckedSeq,
            _shipper.Delivered, _shipper.Rejected, _spool.Dropped, _shipper.FailingSince, _shipper.LastError);

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) =>
        _spool is null || categoryName.StartsWith("MerkleLog.", StringComparison.Ordinal)
            ? NullLogger.Instance // never log about shipping logs into the shipped logs
            : new MerkleLogger(categoryName, this);

    /// <summary>Formats <paramref name="e"/> and appends it to the buffer. Never throws into the app.</summary>
    internal void Write(LogEvent e)
    {
        if (_spool is null || Volatile.Read(ref _disposed) != 0) return;
        try
        {
            if (!_spool.TryAppend(_source!, seq => Rfc5424Formatter.Format(_header!, e, seq, _options.MaxTextBytes)))
                _diagnostics($"merkle-log: buffer full ({_options.MaxBufferBytes} bytes), entry dropped; the sequence gap shows the loss");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _diagnostics($"merkle-log: cannot write to the buffer: {ex.Message}");
        }
    }

    internal TimeProvider Time => _time;

    /// <summary>Sends what is left for <see cref="MerkleLogOptions.ShutdownDrainTimeout"/>, then closes the buffer.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0 || _spool is null) return;
        _flushTimer!.Dispose();
        _shipper!.StopAsync(_loop!, _options.ShutdownDrainTimeout).GetAwaiter().GetResult();
        _spool.Dispose();
        _http!.Dispose();
    }

    private void SyncQuietly()
    {
        try { _spool?.Sync(); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }
}

/// <summary>The logger of one category: turns each call into a <see cref="LogEvent"/>.</summary>
internal sealed class MerkleLogger(string category, MerkleLoggerProvider provider) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        var properties = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];
        provider.Write(new LogEvent(provider.Time.GetUtcNow(), logLevel, category, eventId, formatter(state, exception), exception, properties));
    }
}
