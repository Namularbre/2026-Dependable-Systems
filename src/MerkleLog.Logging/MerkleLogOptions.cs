namespace MerkleLog.Logging;

/// <summary>
/// Settings of the Merkle log provider, bound from the <c>MerkleLog</c> configuration section.
/// </summary>
/// <remarks>
/// The provider is off while <see cref="Url"/> is empty, so an app can ship the code and turn it on per environment.
/// Which categories and levels are shipped is set like any other provider, under <c>Logging:MerkleLog:LogLevel</c>.
/// </remarks>
public sealed class MerkleLogOptions
{
    /// <summary>Name of the configuration section.</summary>
    public const string SectionName = "MerkleLog";

    /// <summary>Base URL of the Merkle Log Service (any replica, or the Service in front of them), e.g. <c>http://merkle-log:8080</c>.</summary>
    public string? Url { get; set; }

    /// <summary>The writer's API key, sent in the <c>X-Api-Key</c> header. Keep it in a secret, never in a committed file.</summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Folder of the disk buffer. Each host gets its own sub-folder, so several replicas can share one volume.
    /// It must survive a restart of the app (a volume in a container), or buffered entries are lost on restart.
    /// Defaults to a folder under the temp directory, which is fine for development only.
    /// </summary>
    public string? SpoolDirectory { get; set; }

    /// <summary>RFC 5424 HOSTNAME: the replica that produced the entry. Defaults to the machine name.</summary>
    public string? HostName { get; set; }

    /// <summary>RFC 5424 APP-NAME: the application that produced the entry. Defaults to the entry assembly name.</summary>
    public string? AppName { get; set; }

    /// <summary>RFC 5424 facility code (0 to 23). Defaults to 16, <c>local0</c>.</summary>
    public int Facility { get; set; } = 16;

    /// <summary>
    /// Largest disk buffer, in bytes. When the service is down long enough to fill it, new entries are dropped,
    /// and each dropped entry still consumes a <c>sequenceId</c>, so the loss shows up as a gap. Default 256 MiB.
    /// </summary>
    public long MaxBufferBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>Size at which the buffer starts a new segment file. Shipped segments are deleted. Default 4 MiB.</summary>
    public long SegmentBytes { get; set; } = 4L * 1024 * 1024;

    /// <summary>Largest entry text, in UTF-8 bytes; longer messages are truncated. Must not exceed the service's <c>MaxTextBytes</c>.</summary>
    public int MaxTextBytes { get; set; } = 65536;

    /// <summary>How often the buffer is forced to disk (fsync). Entries reach the OS cache at once, so this only matters on a power loss.</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Timeout of one <c>POST /v1/entries</c>.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>First retry delay. Each failed attempt doubles it, up to <see cref="MaxRetryDelay"/>.</summary>
    public TimeSpan MinRetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Longest retry delay.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>On shutdown, how long the provider keeps sending what is left in the buffer. What is not sent stays on disk.</summary>
    public TimeSpan ShutdownDrainTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Gets whether the provider is turned on.</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(Url);
}
