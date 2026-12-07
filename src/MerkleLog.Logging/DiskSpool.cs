using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MerkleLog.Logging;

/// <summary>One buffered entry.</summary>
/// <param name="Seq">The producer's sequence number (never wraps; see <see cref="Rfc5424Formatter.ToSequenceId"/>).</param>
/// <param name="Id">The idempotency key sent as <c>client_id</c>, chosen once so every retry reuses it.</param>
/// <param name="Source">The <c>source</c> field of the API.</param>
/// <param name="Text">The RFC 5424 message.</param>
internal sealed record SpoolRecord(
    [property: JsonPropertyName("seq")] long Seq,
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("src")] string Source,
    [property: JsonPropertyName("text")] string Text);

/// <summary>Where the shipper is: the next byte to send, and the last sequence number the service acknowledged.</summary>
internal sealed record SpoolCursor(
    [property: JsonPropertyName("segment")] long Segment,
    [property: JsonPropertyName("offset")] long Offset,
    [property: JsonPropertyName("last_seq")] long LastSeq);

/// <summary>
/// The disk buffer: an append-only queue of JSON lines split into numbered segment files, plus a cursor file.
/// </summary>
/// <remarks>
/// <para>The app's logging threads append (<see cref="TryAppend"/>); one shipper reads in order
/// (<see cref="TryPeek"/>) and moves the cursor once the service acknowledged (<see cref="Ack"/>).
/// A segment is deleted once fully shipped.</para>
/// <para>Each entry is written to the OS before <see cref="TryAppend"/> returns, so it survives a crash of the app;
/// <see cref="Sync"/> forces it to the disk itself (power loss). The sequence number is assigned under the same
/// lock as the write, so the file order is the sequence order.</para>
/// <para>After a restart the sequence continues from the highest number found in the segments or the cursor.
/// The folder is locked, so two processes never share one buffer.</para>
/// </remarks>
internal sealed class DiskSpool : IDisposable
{
    private const string CursorFile = "cursor.json";
    private const string RejectedFile = "rejected.log";
    private const string SegmentPrefix = "segment-";
    private const string SegmentSuffix = ".log";

    private readonly string _dir;
    private readonly long _maxBufferBytes;
    private readonly long _segmentBytes;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly FileStream _lockFile;

    private long _activeSegment;
    private FileStream _writer;
    private long _activeLength;
    private bool _dirty;

    private long _readSegment;
    private long _readOffset;
    private long _lastAckedSeq;
    private FileStream? _reader;
    private long _readerSegment;

    private long _nextSeq;
    private long _bufferedBytes;
    private long _dropped;

    public DiskSpool(string directory, long maxBufferBytes, long segmentBytes)
    {
        _dir = directory;
        _maxBufferBytes = maxBufferBytes;
        _segmentBytes = segmentBytes;
        Directory.CreateDirectory(directory);

        try
        {
            _lockFile = new FileStream(Path.Combine(directory, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException e)
        {
            throw new InvalidOperationException(
                $"The log buffer '{directory}' is already used by another process. Give each replica its own HostName or SpoolDirectory.", e);
        }

        SpoolCursor cursor = ReadCursor() ?? new SpoolCursor(0, 0, 0);
        List<long> segments = ListSegments();

        // Segments before the cursor were fully shipped; a crash between moving the cursor and deleting them leaves them behind.
        foreach (long id in segments.Where(id => id < cursor.Segment)) File.Delete(SegmentPath(id));
        segments.RemoveAll(id => id < cursor.Segment);

        if (segments.Count == 0 || segments[0] != cursor.Segment)
            cursor = cursor with { Segment = segments.Count > 0 ? segments[0] : Math.Max(cursor.Segment, 1), Offset = 0 };

        _readSegment = cursor.Segment;
        _readOffset = cursor.Offset;
        _lastAckedSeq = cursor.LastSeq;

        long lastWritten = 0;
        for (int i = segments.Count - 1; i >= 0 && lastWritten == 0; i--)
            lastWritten = RepairAndFindLastSeq(segments[i], isNewest: i == segments.Count - 1);
        _nextSeq = Math.Max(lastWritten, _lastAckedSeq) + 1;

        _activeSegment = segments.Count > 0 ? segments[^1] : _readSegment;
        _writer = OpenWriter(_activeSegment);
        _activeLength = _writer.Length;

        _bufferedBytes = segments.Sum(id => new FileInfo(SegmentPath(id)).Length) - _readOffset;
        if (_bufferedBytes < 0) (_readOffset, _bufferedBytes) = (0, _activeLength);
        SaveCursor();
    }

    /// <summary>Bytes written and not acknowledged yet.</summary>
    public long BufferedBytes { get { lock (_gate) return _bufferedBytes; } }

    /// <summary>Entries dropped because the buffer was full (each left a gap in the sequence).</summary>
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>The sequence number the next entry gets.</summary>
    public long NextSeq { get { lock (_gate) return _nextSeq; } }

    /// <summary>The last sequence number the service acknowledged.</summary>
    public long LastAckedSeq { get { lock (_gate) return _lastAckedSeq; } }

    /// <summary>
    /// Assigns the next sequence number, builds the text with it and appends the entry.
    /// When the buffer is full the entry is dropped but its number is used anyway, so the loss is visible as a gap.
    /// </summary>
    /// <returns><see langword="false"/> when the entry was dropped.</returns>
    public bool TryAppend(string source, Func<long, string> buildText)
    {
        lock (_gate)
        {
            long seq = _nextSeq++;
            var record = new SpoolRecord(seq, Guid.CreateVersion7(), source, buildText(seq));
            byte[] line = JsonSerializer.SerializeToUtf8Bytes(record);

            if (_bufferedBytes + line.Length + 1 > _maxBufferBytes)
            {
                Interlocked.Increment(ref _dropped);
                return false;
            }

            if (_activeLength >= _segmentBytes) Roll();

            _writer.Write(line);
            _writer.WriteByte((byte)'\n');
            _writer.Flush(flushToDisk: false);
            _activeLength += line.Length + 1;
            _bufferedBytes += line.Length + 1;
            _dirty = true;
        }

        if (_signal.CurrentCount == 0) _signal.Release();
        return true;
    }

    /// <summary>Forces written entries to the disk (fsync).</summary>
    public void Sync()
    {
        lock (_gate)
        {
            if (!_dirty) return;
            _writer.Flush(flushToDisk: true);
            _dirty = false;
        }
    }

    /// <summary>Waits until an entry is appended (or returns at once if one was appended since the last wait).</summary>
    public Task WaitForDataAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        _signal.WaitAsync(timeout, cancellationToken);

    /// <summary>Reads the oldest entry not acknowledged yet. Only the shipper calls this.</summary>
    /// <param name="record">The entry, or <see langword="null"/> when its line is unreadable (it must be skipped).</param>
    /// <param name="rawLine">The line as read, for the rejected file.</param>
    /// <param name="nextOffset">The offset to pass to <see cref="Ack"/>.</param>
    /// <returns><see langword="false"/> when everything was shipped.</returns>
    public bool TryPeek(out SpoolRecord? record, out string rawLine, out long nextOffset)
    {
        while (true)
        {
            long segment, offset, committed;
            bool isActive;
            lock (_gate)
            {
                segment = _readSegment;
                offset = _readOffset;
                isActive = segment == _activeSegment;
                committed = isActive ? _activeLength : new FileInfo(SegmentPath(segment)).Length;
            }

            if (offset < committed)
            {
                byte[] bytes = ReadLine(segment, offset, committed);
                nextOffset = offset + bytes.Length + 1;
                rawLine = Encoding.UTF8.GetString(bytes);
                try { record = JsonSerializer.Deserialize<SpoolRecord>(bytes); }
                catch (JsonException) { record = null; }
                return true;
            }

            if (isActive)
            {
                (record, rawLine, nextOffset) = (null, "", offset);
                return false;
            }

            // The segment is fully shipped: move the cursor first, then delete it.
            lock (_gate)
            {
                _readSegment = segment + 1;
                _readOffset = 0;
                SaveCursor();
            }
            CloseReader();
            File.Delete(SegmentPath(segment));
        }
    }

    /// <summary>Marks everything before <paramref name="nextOffset"/> as delivered.</summary>
    /// <param name="nextOffset">The offset returned by <see cref="TryPeek"/>.</param>
    /// <param name="seq">The sequence number of the entry, or <see langword="null"/> for an unreadable line.</param>
    public void Ack(long nextOffset, long? seq)
    {
        lock (_gate)
        {
            _bufferedBytes -= nextOffset - _readOffset;
            _readOffset = nextOffset;
            if (seq is { } s) _lastAckedSeq = s;
            SaveCursor();
        }
    }

    /// <summary>Keeps an entry the service refused (400), so that nobody loses it silently, then it can be skipped.</summary>
    public void SaveRejected(string rawLine, string reason) =>
        File.AppendAllText(Path.Combine(_dir, RejectedFile),
            $"{DateTimeOffset.UtcNow:O}\t{reason.ReplaceLineEndings(" ")}\t{rawLine}\n");

    public void Dispose()
    {
        lock (_gate)
        {
            _writer.Flush(flushToDisk: true);
            _writer.Dispose();
            SaveCursor();
        }
        CloseReader();
        _lockFile.Dispose();
        _signal.Dispose();
    }

    private void Roll()
    {
        _writer.Flush(flushToDisk: true);
        _writer.Dispose();
        _activeSegment++;
        _writer = OpenWriter(_activeSegment);
        _activeLength = 0;
    }

    private FileStream OpenWriter(long segment) =>
        new(SegmentPath(segment), FileMode.Append, FileAccess.Write, FileShare.Read | FileShare.Delete);

    private byte[] ReadLine(long segment, long offset, long committed)
    {
        if (_reader is null || _readerSegment != segment)
        {
            CloseReader();
            _reader = new FileStream(SegmentPath(segment), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            _readerSegment = segment;
        }

        _reader.Seek(offset, SeekOrigin.Begin);
        using var line = new MemoryStream();
        var buffer = new byte[16 * 1024];
        long remaining = committed - offset;
        while (remaining > 0)
        {
            int read = _reader.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0) break;
            int newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            if (newline >= 0)
            {
                line.Write(buffer, 0, newline);
                return line.ToArray();
            }
            line.Write(buffer, 0, read);
            remaining -= read;
        }
        return line.ToArray(); // only a line cut by a crash has no newline, and RepairAndFindLastSeq removes those
    }

    private void CloseReader()
    {
        _reader?.Dispose();
        _reader = null;
    }

    /// <summary>Removes a line cut by a crash at the end of the newest segment, and returns the last sequence number in the segment.</summary>
    private long RepairAndFindLastSeq(long segment, bool isNewest)
    {
        string path = SegmentPath(segment);
        byte[] content = File.ReadAllBytes(path);
        int end = Array.LastIndexOf(content, (byte)'\n') + 1;
        if (isNewest && end < content.Length)
        {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Write);
            f.SetLength(end);
        }

        int lineEnd = end - 1;
        while (lineEnd > 0)
        {
            int start = Array.LastIndexOf(content, (byte)'\n', lineEnd - 1) + 1;
            try
            {
                if (JsonSerializer.Deserialize<SpoolRecord>(content.AsSpan(start, lineEnd - start)) is { } r) return r.Seq;
            }
            catch (JsonException)
            {
                // an unreadable line: look at the one before
            }
            lineEnd = start - 1;
        }
        return 0;
    }

    private SpoolCursor? ReadCursor()
    {
        string path = Path.Combine(_dir, CursorFile);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<SpoolCursor>(File.ReadAllBytes(path)); }
        catch (JsonException) { return null; }
    }

    /// <summary>Writes the cursor atomically (temporary file, then rename).</summary>
    private void SaveCursor()
    {
        string path = Path.Combine(_dir, CursorFile);
        string temp = path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new SpoolCursor(_readSegment, _readOffset, _lastAckedSeq)));
        File.Move(temp, path, overwrite: true);
    }

    private List<long> ListSegments() =>
        Directory.EnumerateFiles(_dir, SegmentPrefix + "*" + SegmentSuffix)
            .Select(Path.GetFileName)
            .Select(name => long.TryParse(name![SegmentPrefix.Length..^SegmentSuffix.Length], NumberStyles.None, CultureInfo.InvariantCulture, out long id) ? id : -1)
            .Where(id => id > 0)
            .Order()
            .ToList();

    private string SegmentPath(long segment) =>
        Path.Combine(_dir, $"{SegmentPrefix}{segment.ToString("D10", CultureInfo.InvariantCulture)}{SegmentSuffix}");
}
