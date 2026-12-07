namespace MerkleLog.Logging.Tests;

public class DiskSpoolTests
{
    private static string Text(long seq) => $"entry {seq}";

    [Fact]
    public void Gives_increasing_sequence_numbers_and_reads_them_back_in_order()
    {
        using var dir = new TempDir();
        using var spool = new DiskSpool(dir.Path, 1 << 20, 1 << 20);

        for (int i = 0; i < 3; i++) spool.TryAppend("web1/app", Text).ShouldBeTrue();

        for (long expected = 1; expected <= 3; expected++)
        {
            spool.TryPeek(out var record, out _, out long next).ShouldBeTrue();
            record!.Seq.ShouldBe(expected);
            record.Text.ShouldBe($"entry {expected}");
            spool.Ack(next, record.Seq);
        }
        spool.TryPeek(out _, out _, out _).ShouldBeFalse();
        spool.BufferedBytes.ShouldBe(0);
    }

    [Fact]
    public void Keeps_unacknowledged_entries_and_the_sequence_across_a_restart()
    {
        using var dir = new TempDir();
        Guid firstId;
        using (var spool = new DiskSpool(dir.Path, 1 << 20, 1 << 20))
        {
            for (int i = 0; i < 3; i++) spool.TryAppend("s", Text);
            spool.TryPeek(out var first, out _, out long next);
            firstId = first!.Id;
            spool.Ack(next, first.Seq);
        }

        using (var spool = new DiskSpool(dir.Path, 1 << 20, 1 << 20))
        {
            spool.NextSeq.ShouldBe(4);
            spool.LastAckedSeq.ShouldBe(1);
            spool.TryPeek(out var record, out _, out _).ShouldBeTrue();
            record!.Seq.ShouldBe(2);
            record.Id.ShouldNotBe(firstId);
        }
    }

    [Fact]
    public void Continues_the_sequence_after_everything_was_shipped_and_deleted()
    {
        using var dir = new TempDir();
        using (var spool = new DiskSpool(dir.Path, 1 << 20, segmentBytes: 64))
        {
            for (int i = 0; i < 5; i++) spool.TryAppend("s", Text);
            while (spool.TryPeek(out var r, out _, out long next)) spool.Ack(next, r!.Seq);
        }
        Directory.GetFiles(dir.Path, "segment-*").Length.ShouldBe(1); // only the active one is left

        using var reopened = new DiskSpool(dir.Path, 1 << 20, 64);
        reopened.NextSeq.ShouldBe(6);
    }

    [Fact]
    public void Rolls_segments_and_deletes_the_shipped_ones()
    {
        using var dir = new TempDir();
        using var spool = new DiskSpool(dir.Path, 1 << 20, segmentBytes: 64);
        for (int i = 0; i < 10; i++) spool.TryAppend("s", Text);
        Directory.GetFiles(dir.Path, "segment-*").Length.ShouldBeGreaterThan(1);

        var seen = new List<long>();
        while (spool.TryPeek(out var r, out _, out long next)) { seen.Add(r!.Seq); spool.Ack(next, r.Seq); }

        seen.ShouldBe(Enumerable.Range(1, 10).Select(i => (long)i));
        Directory.GetFiles(dir.Path, "segment-*").Length.ShouldBe(1);
    }

    [Fact]
    public void Drops_entries_when_full_but_burns_their_sequence_numbers()
    {
        using var dir = new TempDir();
        using var spool = new DiskSpool(dir.Path, maxBufferBytes: 200, segmentBytes: 1 << 20);

        int written = 0;
        for (int i = 0; i < 10; i++) if (spool.TryAppend("s", Text)) written++;
        written.ShouldBeLessThan(10);
        spool.Dropped.ShouldBe(10 - written);

        // Free the buffer, write again: the new entry's number shows the gap.
        while (spool.TryPeek(out var r, out _, out long next)) spool.Ack(next, r!.Seq);
        spool.TryAppend("s", Text).ShouldBeTrue();
        spool.TryPeek(out var after, out _, out _);
        after!.Seq.ShouldBe(11);
    }

    [Fact]
    public void Removes_a_line_cut_by_a_crash()
    {
        using var dir = new TempDir();
        using (var spool = new DiskSpool(dir.Path, 1 << 20, 1 << 20))
            for (int i = 0; i < 2; i++) spool.TryAppend("s", Text);

        string segment = Directory.GetFiles(dir.Path, "segment-*").Single();
        File.AppendAllText(segment, "{\"seq\":3,\"id\":\"0193");

        using var reopened = new DiskSpool(dir.Path, 1 << 20, 1 << 20);
        reopened.NextSeq.ShouldBe(3);
        int count = 0;
        while (reopened.TryPeek(out var r, out _, out long next)) { r.ShouldNotBeNull(); count++; reopened.Ack(next, r.Seq); }
        count.ShouldBe(2);
    }

    [Fact]
    public void Refuses_a_folder_already_used_by_another_spool()
    {
        using var dir = new TempDir();
        using var first = new DiskSpool(dir.Path, 1 << 20, 1 << 20);
        Should.Throw<InvalidOperationException>(() => new DiskSpool(dir.Path, 1 << 20, 1 << 20));
    }
}
