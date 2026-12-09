using System.IO.Compression;

namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>
/// Copies a session directory to an <see cref="IAppendTarget"/>. Per <c>*.ndjson</c> file and <c>console.log</c> it keeps
/// an in-memory offset; each tick appends the new complete lines as one gzip member (several when the compressed size
/// would pass 3 MiB). The offset moves only after the append succeeded. <c>session.json</c> and <c>schema/*</c> go up
/// once, plain. No resume state: a new process is a new session. Not thread-safe: serialise callers (see UploadService).
/// </summary>
public sealed class BlobUploader(string sessionDirectory, IAppendTarget target, string prefix, int sliceBytes = 8 * 1024 * 1024, Func<DateTime>? utcNow = null)
{
    /// <summary>The append-blob block limit is 4 MiB; stay below it.</summary>
    public const int MaxCompressedBytes = 3 * 1024 * 1024;

    private readonly string _root = $"{prefix.Trim('/')}/session={Path.GetFileName(Path.TrimEndingDirectorySeparator(sessionDirectory))}";
    private readonly Dictionary<string, long> _offsets = new();
    private readonly HashSet<string> _uploaded = new();
    // An append that threw may still have been committed (timeout). Its exact raw range is re-sent first, so the same gzip
    // member goes out again and the target's position check recognises the earlier commit.
    private readonly Dictionary<string, (long Offset, int Length)> _failed = new();
    private readonly Func<DateTime> _now = utcNow ?? (() => DateTime.UtcNow);
    private DateTime _consoleSentAt = DateTime.MinValue;

    /// <summary>console.log is appended at most this often (it never rotates, so it would hit the block limit first).</summary>
    public static readonly TimeSpan ConsoleInterval = TimeSpan.FromSeconds(60);

    /// <summary>True when the last <see cref="TickAsync(bool)"/> failed on a <c>*.ndjson</c> file (the failures that matter for back-off).</summary>
    public bool NdjsonFailed { get; private set; }

    /// <summary>Compressed bytes appended so far.</summary>
    public long BytesSent { get; private set; }

    /// <summary>Files with an offset entry.</summary>
    public int TrackedFiles => _offsets.Count;

    /// <summary>True when the offset equals the file length (or the file is gone): nothing is left to send.</summary>
    public bool IsFullySent(string fileName)
    {
        var path = Path.Combine(sessionDirectory, fileName);
        return !File.Exists(path) || _offsets.GetValueOrDefault(fileName) == new FileInfo(path).Length;
    }

    /// <summary>Drops a file's offset (call only after the local file is deleted, else it would be sent again).</summary>
    public void Forget(string fileName) => _offsets.Remove(fileName);

    /// <summary>Runs one pass over every tracked file. Continues past a failing file, then rethrows the first failure.</summary>
    public Task TickAsync() => TickAsync(false);

    /// <summary><paramref name="force"/> also sends console.log now (final pass).</summary>
    public async Task TickAsync(bool force)
    {
        NdjsonFailed = false;
        Exception? first = null;
        var names = Directory.EnumerateFiles(sessionDirectory)
            .Select(Path.GetFileName).OfType<string>()
            .Where(n => n.EndsWith(".ndjson", StringComparison.Ordinal) || n == "console.log").Order().ToList();
        foreach (var name in names)
        {
            if (name == "console.log")
            {
                if (!force && _now() - _consoleSentAt < ConsoleInterval) continue;
                _consoleSentAt = _now();
            }
            try { await FlushAsync(name); }
            catch (Exception ex)
            {
                first ??= ex;
                NdjsonFailed |= name.EndsWith(".ndjson", StringComparison.Ordinal);
            }
        }
        try { await UploadOnceFilesAsync(); } catch (Exception ex) { first ??= ex; }
        if (first is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(first).Throw();
    }

    /// <summary>Final append for one file (name only, e.g. <c>pmd-0001.ndjson</c>): everything up to its last newline.</summary>
    public async Task FlushAsync(string fileName)
    {
        var path = Path.Combine(sessionDirectory, fileName);
        if (!File.Exists(path)) return;
        // Bounded memory: read raw slices of ~sliceBytes (grown only for a longer line), so a backlog after an outage drains.
        if (_failed.TryGetValue(fileName, out var f))
        {
            var again = new byte[f.Length];
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                fs.Seek(f.Offset, SeekOrigin.Begin);
                fs.ReadExactly(again);
            }
            await AppendLinesAsync($"{_root}/{fileName}.gz", again, fileName, f.Offset);
        }
        var size = sliceBytes;
        while (true)
        {
            _offsets.TryGetValue(fileName, out var offset);
            byte[] buf;
            bool more;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var remaining = fs.Length - offset;
                if (remaining <= 0) return;
                buf = new byte[Math.Min(remaining, size)];
                more = remaining > buf.Length;
                fs.Seek(offset, SeekOrigin.Begin);
                fs.ReadExactly(buf);
            }
            var end = Array.LastIndexOf(buf, (byte)'\n') + 1; // a partial last line waits for the next tick
            if (end == 0)
            {
                if (!more) return;
                size = checked(size * 2); // one line longer than the slice
                continue;
            }
            await AppendLinesAsync($"{_root}/{fileName}.gz", buf.AsMemory(0, end), fileName, offset);
            size = sliceBytes;
        }
    }

    private async Task AppendLinesAsync(string blob, ReadOnlyMemory<byte> lines, string fileName, long offset)
    {
        var member = Gzip(lines.Span);
        if (member.Length > MaxCompressedBytes && lines.Span[..^1].Contains((byte)'\n'))
        {
            // Split at a line boundary near the middle; each half is sent (and the offset advanced) in order.
            var mid = lines.Span[..(lines.Length / 2)].LastIndexOf((byte)'\n') + 1;
            if (mid == 0) mid = lines.Span.IndexOf((byte)'\n') + 1;
            await AppendLinesAsync(blob, lines[..mid], fileName, offset);
            await AppendLinesAsync(blob, lines[mid..], fileName, offset + mid);
            return;
        }
        try { await target.AppendAsync(blob, member); }
        catch { _failed[fileName] = (offset, lines.Length); throw; }
        _failed.Remove(fileName);
        BytesSent += member.Length;
        _offsets[fileName] = offset + lines.Length;
    }

    private async Task UploadOnceFilesAsync()
    {
        var files = new List<string> { "session.json" };
        var schema = Path.Combine(sessionDirectory, "schema");
        if (Directory.Exists(schema))
            files.AddRange(Directory.EnumerateFiles(schema).Order().Select(f => $"schema/{Path.GetFileName(f)}"));
        foreach (var rel in files)
        {
            var path = Path.Combine(sessionDirectory, rel);
            if (_uploaded.Contains(rel) || !File.Exists(path)) continue;
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await target.UploadOnceAsync($"{_root}/{rel}", fs);
            _uploaded.Add(rel);
        }
    }

    private static byte[] Gzip(ReadOnlySpan<byte> data)
    {
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)) gz.Write(data);
        return ms.ToArray();
    }
}
