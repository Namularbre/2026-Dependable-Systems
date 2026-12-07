using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace MerkleLog.Logging;

/// <summary>One log event, before it is written as an RFC 5424 line.</summary>
/// <param name="Timestamp">When the event happened.</param>
/// <param name="Level">The <see cref="LogLevel"/>, mapped to the syslog severity.</param>
/// <param name="Category">The logger category.</param>
/// <param name="EventId">The event id; its name (or number) becomes the MSGID.</param>
/// <param name="Message">The rendered message.</param>
/// <param name="Exception">The exception, appended to the message.</param>
/// <param name="Properties">The structured values of the message template, written as SD-PARAMs.</param>
internal sealed record LogEvent(
    DateTimeOffset Timestamp,
    LogLevel Level,
    string Category,
    EventId EventId,
    string Message,
    Exception? Exception,
    IReadOnlyList<KeyValuePair<string, object?>> Properties);

/// <summary>The constant RFC 5424 header fields of a producer.</summary>
/// <param name="Facility">The facility code (0 to 23).</param>
/// <param name="HostName">HOSTNAME.</param>
/// <param name="AppName">APP-NAME.</param>
/// <param name="ProcId">PROCID.</param>
internal sealed record SyslogHeader(int Facility, string HostName, string AppName, string ProcId);

/// <summary>
/// Writes log events as RFC 5424 syslog messages, the format the Merkle Log Service stores and hashes (spec §4.1).
/// </summary>
/// <remarks>
/// <para>Layout: <c>&lt;PRI&gt;1 TIMESTAMP HOSTNAME APP-NAME PROCID MSGID [meta sequenceId="N"][log@32473 ...][props@32473 ...] MSG</c>.</para>
/// <para><c>meta</c> and its <c>sequenceId</c> parameter are registered by RFC 5424 §7.3.1. 32473 is the private
/// enterprise number reserved for documentation (RFC 5612), used here for the two custom SD-IDs.</para>
/// </remarks>
internal static class Rfc5424Formatter
{
    /// <summary>Largest <c>sequenceId</c> allowed by RFC 5424 §7.3.1; the counter then starts again at 1.</summary>
    public const long MaxSequenceId = int.MaxValue;

    private const string EnterpriseNumber = "32473";
    private const string Nil = "-";
    private const int MaxPropertyValueChars = 512;

    /// <summary>Maps the internal, never-wrapping counter (1, 2, …) to an RFC 5424 sequenceId (1 to 2147483647).</summary>
    public static long ToSequenceId(long sequence) => (sequence - 1) % MaxSequenceId + 1;

    /// <summary>Maps a <see cref="LogLevel"/> to a syslog severity (RFC 5424 §6.2.1).</summary>
    public static int Severity(LogLevel level) => level switch
    {
        LogLevel.Critical => 2,    // critical
        LogLevel.Error => 3,       // error
        LogLevel.Warning => 4,     // warning
        LogLevel.Information => 6, // informational
        _ => 7,                    // debug (Trace, Debug)
    };

    /// <summary>Writes <paramref name="e"/> as one RFC 5424 message of at most <paramref name="maxBytes"/> UTF-8 bytes.</summary>
    public static string Format(SyslogHeader header, LogEvent e, long sequence, int maxBytes)
    {
        var sb = new StringBuilder(256);
        sb.Append('<').Append(header.Facility * 8 + Severity(e.Level)).Append(">1 ")
            .Append(e.Timestamp.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture)).Append(' ')
            .Append(HeaderField(header.HostName, 255)).Append(' ')
            .Append(HeaderField(header.AppName, 48)).Append(' ')
            .Append(HeaderField(header.ProcId, 128)).Append(' ')
            .Append(HeaderField(e.EventId.Name ?? (e.EventId.Id != 0 ? e.EventId.Id.ToString(CultureInfo.InvariantCulture) : null), 32)).Append(' ');

        sb.Append("[meta sequenceId=\"").Append(ToSequenceId(sequence)).Append("\"]");

        sb.Append("[log@").Append(EnterpriseNumber);
        AppendParam(sb, "category", e.Category);
        if (e.EventId.Id != 0) AppendParam(sb, "eventId", e.EventId.Id.ToString(CultureInfo.InvariantCulture));
        if (e.Exception is not null) AppendParam(sb, "exception", e.Exception.GetType().FullName ?? e.Exception.GetType().Name);
        sb.Append(']');

        var props = e.Properties.Where(p => p.Key != "{OriginalFormat}").ToList();
        if (props.Count > 0)
        {
            sb.Append("[props@").Append(EnterpriseNumber);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (key, value) in props)
            {
                string name = ParamName(key);
                if (name.Length > 0 && seen.Add(name)) AppendParam(sb, name, Render(value));
            }
            sb.Append(']');
        }

        string message = e.Exception is null ? e.Message : $"{e.Message}{Environment.NewLine}{e.Exception}";
        if (message.Length > 0) sb.Append(' ').Append(message);

        return Truncate(sb.ToString(), maxBytes);
    }

    /// <summary>A header field: printable US-ASCII without spaces (RFC 5424 §6), cut to its maximum length, or NILVALUE.</summary>
    private static string HeaderField(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return Nil;
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (char c in value)
        {
            if (sb.Length == maxLength) break;
            sb.Append(c is > ' ' and < '\x7f' ? c : '_');
        }
        return sb.ToString();
    }

    /// <summary>An SD-NAME: 1 to 32 printable US-ASCII characters, except '=', space, ']' and '"'.</summary>
    private static string ParamName(string key)
    {
        var sb = new StringBuilder(Math.Min(key.Length, 32));
        foreach (char c in key)
        {
            if (sb.Length == 32) break;
            if (c is > ' ' and < '\x7f' and not '=' and not ']' and not '"') sb.Append(c);
        }
        return sb.ToString();
    }

    private static string Render(object? value) => value switch
    {
        null => "",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "",
    };

    /// <summary>Writes <c> name="value"</c>, escaping '"', '\' and ']' as RFC 5424 §6.3.3 requires.</summary>
    private static void AppendParam(StringBuilder sb, string name, string value)
    {
        sb.Append(' ').Append(name).Append("=\"");
        int length = Math.Min(value.Length, MaxPropertyValueChars);
        for (int i = 0; i < length; i++)
        {
            char c = value[i];
            if (c is '"' or '\\' or ']') sb.Append('\\');
            sb.Append(c);
        }
        sb.Append('"');
    }

    /// <summary>Cuts <paramref name="text"/> to <paramref name="maxBytes"/> UTF-8 bytes without splitting a character.</summary>
    internal static string Truncate(string text, int maxBytes)
    {
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;

        const string marker = "…[truncated]";
        int budget = maxBytes - Encoding.UTF8.GetByteCount(marker);
        int bytes = 0, i = 0;
        while (i < text.Length)
        {
            int step = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
            int size = Encoding.UTF8.GetByteCount(text.AsSpan(i, step));
            if (bytes + size > budget) break;
            bytes += size;
            i += step;
        }
        return text[..i] + marker;
    }
}
