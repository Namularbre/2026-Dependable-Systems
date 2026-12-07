using Microsoft.Extensions.Logging;

namespace MerkleLog.Logging.Tests;

public class Rfc5424FormatterTests
{
    private static readonly SyslogHeader Header = new(16, "web1", "MyShop.Web", "42");
    private static readonly DateTimeOffset At = new(2026, 12, 7, 17, 5, 49, 123, TimeSpan.FromHours(1));

    private static LogEvent Event(LogLevel level = LogLevel.Information, string message = "Order placed",
        EventId eventId = default, Exception? exception = null, params KeyValuePair<string, object?>[] props) =>
        new(At, level, "MyShop.Application.CheckoutService", eventId, message, exception, props);

    [Fact]
    public void Writes_the_rfc5424_header_and_the_meta_sequence_id()
    {
        string line = Rfc5424Formatter.Format(Header, Event(eventId: new EventId(1200, "OrderPlaced")), sequence: 7, maxBytes: 65536);

        // PRI = local0 (16) * 8 + informational (6) = 134; timestamp in UTC
        line.ShouldBe("<134>1 2026-12-07T16:05:49.123000Z web1 MyShop.Web 42 OrderPlaced "
                      + "[meta sequenceId=\"7\"][log@32473 category=\"MyShop.Application.CheckoutService\" eventId=\"1200\"] Order placed");
    }

    [Theory]
    [InlineData(LogLevel.Critical, "<130>")]
    [InlineData(LogLevel.Error, "<131>")]
    [InlineData(LogLevel.Warning, "<132>")]
    [InlineData(LogLevel.Debug, "<135>")]
    public void Maps_levels_to_syslog_severities(LogLevel level, string pri) =>
        Rfc5424Formatter.Format(Header, Event(level), 1, 65536).ShouldStartWith(pri + "1 ");

    [Fact]
    public void Writes_template_values_as_escaped_sd_params()
    {
        string line = Rfc5424Formatter.Format(Header, Event(props:
        [
            new("OrderId", Guid.Empty),
            new("Total", 12.5m),
            new("Name", "a \"quoted\" ] \\ name"),
            new("{OriginalFormat}", "Order {OrderId}"),
        ]), 1, 65536);

        line.ShouldContain("[props@32473 OrderId=\"00000000-0000-0000-0000-000000000000\" Total=\"12.5\" Name=\"a \\\"quoted\\\" \\] \\\\ name\"]");
        line.ShouldNotContain("OriginalFormat");
    }

    [Fact]
    public void Uses_nil_values_and_replaces_spaces_in_header_fields()
    {
        string line = Rfc5424Formatter.Format(new SyslogHeader(16, "my host", "app", ""), Event(), 1, 65536);
        line.ShouldStartWith("<134>1 2026-12-07T16:05:49.123000Z my_host app - - [meta");
    }

    [Fact]
    public void Appends_the_exception()
    {
        string line = Rfc5424Formatter.Format(Header, Event(LogLevel.Error, "boom", exception: new InvalidOperationException("bad")), 1, 65536);
        line.ShouldContain("exception=\"System.InvalidOperationException\"");
        line.ShouldContain("boom" + Environment.NewLine + "System.InvalidOperationException: bad");
    }

    [Fact]
    public void Wraps_the_sequence_id_after_int_max()
    {
        Rfc5424Formatter.ToSequenceId(int.MaxValue).ShouldBe(int.MaxValue);
        Rfc5424Formatter.ToSequenceId(int.MaxValue + 1L).ShouldBe(1);
    }

    [Fact]
    public void Truncates_to_the_byte_limit_without_splitting_characters()
    {
        string line = Rfc5424Formatter.Format(Header, Event(message: new string('é', 1000)), 1, maxBytes: 300);
        System.Text.Encoding.UTF8.GetByteCount(line).ShouldBeLessThanOrEqualTo(300);
        line.ShouldEndWith("…[truncated]");
    }
}
