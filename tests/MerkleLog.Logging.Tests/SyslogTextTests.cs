using Microsoft.Extensions.Logging;

namespace MerkleLog.Logging.Tests;

public class SyslogTextTests
{
    private static string Line(long seq, string message = "Order placed", LogLevel level = LogLevel.Information) =>
        Rfc5424Formatter.Format(new SyslogHeader(16, "web-0", "MyShop.Web", "1"),
            new LogEvent(DateTimeOffset.UnixEpoch, level, "Cat", new EventId(1200, "OrderPlaced"), message, null,
                [new("Name", "a \"quoted\" ] name")]), seq, 65536);

    private static LogEntryView Entry(long index, string source, long seq) =>
        new(index, DateTimeOffset.UnixEpoch.AddSeconds(index), source, Line(seq));

    [Fact]
    public void Reads_back_what_the_formatter_writes()
    {
        string line = Line(42, "Order 1 placed", LogLevel.Warning);
        SyslogText.SequenceId(line).ShouldBe(42);
        SyslogText.Severity(line).ShouldBe(4);
        SyslogText.Message(line).ShouldBe("Order 1 placed");
    }

    [Fact]
    public void Handles_text_that_is_not_rfc5424()
    {
        SyslogText.SequenceId("hello").ShouldBeNull();
        SyslogText.Severity("hello").ShouldBeNull();
        SyslogText.Message("hello").ShouldBe("hello");
    }

    [Fact]
    public void Summarizes_per_source_and_finds_gaps_and_restarts()
    {
        var entries = new[]
        {
            Entry(0, "web-0/MyShop.Web", 1), Entry(1, "web-2/MyShop.Web", 7), Entry(2, "web-0/MyShop.Web", 2),
            Entry(3, "web-0/MyShop.Web", 5), Entry(4, "web-2/MyShop.Web", 8), Entry(5, "web-0/MyShop.Web", 6),
            Entry(6, "web-2/MyShop.Web", 1),
        };

        var summaries = SyslogText.Summarize(entries).ToDictionary(s => s.Source);

        var web0 = summaries["web-0/MyShop.Web"];
        web0.Entries.ShouldBe(4);
        (web0.FirstSequenceId, web0.LastSequenceId).ShouldBe((1L, 6L));
        web0.Gaps.ShouldBe([new SequenceGap(3, 4)]);
        web0.Missing.ShouldBe(2);

        var web2 = summaries["web-2/MyShop.Web"];
        web2.Gaps.ShouldBeEmpty();
        web2.Restarts.ShouldBe(1);
        SyslogText.Summarize(entries)[0].Source.ShouldBe("web-2/MyShop.Web"); // most recent first
    }
}
