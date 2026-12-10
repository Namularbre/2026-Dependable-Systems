using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MerkleLog.Logging;

/// <summary>One entry of the log, as returned by <c>GET /v1/entries</c>.</summary>
public sealed record LogEntryView(
    [property: JsonPropertyName("index")] long Index,
    [property: JsonPropertyName("received_at")] DateTimeOffset ReceivedAt,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("text")] string Text)
{
    /// <summary>The <c>[meta sequenceId="N"]</c> of the RFC 5424 text, or <see langword="null"/> when it has none.</summary>
    public long? SequenceId => SyslogText.SequenceId(Text);

    /// <summary>The syslog severity (0 to 7) from the PRI, or <see langword="null"/>.</summary>
    public int? Severity => SyslogText.Severity(Text);

    /// <summary>The free-text message after the structured data.</summary>
    public string Message => SyslogText.Message(Text);
}

/// <summary>What the log holds for one source (one pod): counts, sequence range and the gaps (lost entries).</summary>
/// <param name="Source">The source, <c>HOSTNAME/APP-NAME</c>.</param>
/// <param name="Entries">Entries of this source in the window read.</param>
/// <param name="FirstSequenceId">Lowest sequenceId seen.</param>
/// <param name="LastSequenceId">Highest sequenceId seen.</param>
/// <param name="LastReceivedAt">When the log received the most recent entry of this source.</param>
/// <param name="Gaps">Ranges of missing sequenceIds between two entries seen: entries that never reached the log.</param>
/// <param name="Restarts">Times the sequence went backwards (a lost buffer, or a source name reused).</param>
public sealed record SourceSummary(
    string Source,
    int Entries,
    long? FirstSequenceId,
    long? LastSequenceId,
    DateTimeOffset LastReceivedAt,
    IReadOnlyList<SequenceGap> Gaps,
    int Restarts)
{
    /// <summary>Total number of missing entries.</summary>
    public long Missing => Gaps.Sum(g => g.Count);
}

/// <summary>Missing sequenceIds <paramref name="From"/> to <paramref name="To"/>, both included.</summary>
public sealed record SequenceGap(long From, long To)
{
    /// <summary>Number of missing entries.</summary>
    public long Count => To - From + 1;
}

/// <summary>A window of the log and what it says per source.</summary>
/// <param name="TreeSize">Size of the log when it was read.</param>
/// <param name="FirstIndex">Index of the first entry read (older entries are not analysed).</param>
/// <param name="Entries">The entries read, oldest first.</param>
/// <param name="Sources">One summary per source, most recent first.</param>
public sealed record LogWindow(long TreeSize, long FirstIndex, IReadOnlyList<LogEntryView> Entries, IReadOnlyList<SourceSummary> Sources);

/// <summary>Parses the parts of an RFC 5424 message this library writes.</summary>
public static partial class SyslogText
{
    [GeneratedRegex(@"\[meta(?: [^\]]*?)? sequenceId=""(\d+)""")]
    private static partial Regex SequenceIdPattern();

    [GeneratedRegex(@"^<(\d{1,3})>1 ")]
    private static partial Regex PriPattern();

    /// <summary>The sequenceId of <paramref name="text"/>, or <see langword="null"/>.</summary>
    public static long? SequenceId(string text)
    {
        Match m = SequenceIdPattern().Match(text);
        return m.Success && long.TryParse(m.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out long v) ? v : null;
    }

    /// <summary>The severity (PRI modulo 8), or <see langword="null"/>.</summary>
    public static int? Severity(string text)
    {
        Match m = PriPattern().Match(text);
        return m.Success ? int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture) % 8 : null;
    }

    /// <summary>The MSG part: what follows the header and the structured data.</summary>
    public static string Message(string text)
    {
        // Header: PRI+VERSION TIMESTAMP HOSTNAME APP-NAME PROCID MSGID (6 space-separated fields), then SD.
        int pos = 0;
        for (int field = 0; field < 6 && pos >= 0; field++)
            pos = text.IndexOf(' ', pos) is var i and >= 0 ? i + 1 : -1;
        if (pos < 0) return text;

        if (pos < text.Length && text[pos] == '-') return text[Math.Min(pos + 2, text.Length)..];
        while (pos < text.Length && text[pos] == '[')
        {
            // Skip one SD-ELEMENT, honouring the \" \] \\ escapes inside PARAM-VALUEs.
            bool inValue = false;
            for (pos++; pos < text.Length; pos++)
            {
                char c = text[pos];
                if (inValue && c == '\\') { pos++; continue; }
                if (c == '"') inValue = !inValue;
                else if (c == ']' && !inValue) { pos++; break; }
            }
        }
        return pos < text.Length && text[pos] == ' ' ? text[(pos + 1)..] : text[pos..];
    }

    /// <summary>Groups <paramref name="entries"/> (oldest first) by source and finds the sequence gaps.</summary>
    public static IReadOnlyList<SourceSummary> Summarize(IEnumerable<LogEntryView> entries) =>
        entries
            .GroupBy(e => e.Source, StringComparer.Ordinal)
            .Select(g =>
            {
                var gaps = new List<SequenceGap>();
                int restarts = 0;
                long? previous = null, first = null, last = null;
                foreach (long seq in g.Select(e => e.SequenceId).OfType<long>())
                {
                    first = first is null ? seq : Math.Min(first.Value, seq);
                    last = last is null ? seq : Math.Max(last.Value, seq);
                    if (previous is { } p)
                    {
                        if (seq > p + 1) gaps.Add(new SequenceGap(p + 1, seq - 1));
                        else if (seq <= p) restarts++;
                    }
                    previous = seq;
                }
                return new SourceSummary(g.Key, g.Count(), first, last, g.Max(e => e.ReceivedAt), gaps, restarts);
            })
            .OrderByDescending(s => s.LastReceivedAt)
            .ToList();
}

/// <summary>
/// Reads the most recent entries of the Merkle Log Service (the read API is public, no key needed) and summarises
/// them per source, to see which replicas write and whether entries were lost.
/// </summary>
public sealed class MerkleLogReader(HttpClient http)
{
    /// <summary>The service returns at most this many entries per request.</summary>
    private const int PageSize = 1000;

    private sealed record LogInfo([property: JsonPropertyName("tree_size")] long TreeSize);

    private sealed record EntriesPage([property: JsonPropertyName("entries")] List<LogEntryView> Entries);

    /// <summary>Reads the last <paramref name="count"/> entries and summarises them.</summary>
    public async Task<LogWindow> ReadLatestAsync(int count, CancellationToken cancellationToken = default)
    {
        LogInfo info = await http.GetFromJsonAsync<LogInfo>("v1/log-info", cancellationToken).ConfigureAwait(false)
                       ?? throw new InvalidOperationException("Empty answer from /v1/log-info.");

        long first = Math.Max(0, info.TreeSize - count);
        var entries = new List<LogEntryView>();
        for (long start = first; start < info.TreeSize;)
        {
            long end = Math.Min(info.TreeSize - 1, start + PageSize - 1);
            EntriesPage? page = await http.GetFromJsonAsync<EntriesPage>(
                $"v1/entries?start={start.ToString(CultureInfo.InvariantCulture)}&end={end.ToString(CultureInfo.InvariantCulture)}",
                cancellationToken).ConfigureAwait(false);
            if (page is null || page.Entries.Count == 0) break;
            entries.AddRange(page.Entries);
            start = page.Entries[^1].Index + 1;
        }

        return new LogWindow(info.TreeSize, first, entries, SyslogText.Summarize(entries));
    }
}
