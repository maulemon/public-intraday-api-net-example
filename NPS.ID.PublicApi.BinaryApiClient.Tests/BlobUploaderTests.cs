using System.IO.Compression;
using NPS.ID.PublicApi.BinaryApiClient.Recording;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

public sealed class BlobUploaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bapi-s3a-" + Guid.NewGuid().ToString("N"), "20261209-100000Z");

    public BlobUploaderTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_dir)!, true);

    private sealed class FakeTarget : IAppendTarget
    {
        public bool Fail;
        public int FailAtAppend = -1; // 1-based index of the append that throws
        public readonly List<(string Name, byte[] Data)> Appends = new();
        public readonly List<(string Name, byte[] Data)> Uploads = new();

        public Task AppendAsync(string blobName, ReadOnlyMemory<byte> data)
        {
            if (Fail || Appends.Count + 1 == FailAtAppend) throw new IOException("boom");
            Appends.Add((blobName, data.ToArray()));
            return Task.CompletedTask;
        }

        public Task UploadOnceAsync(string blobName, Stream data)
        {
            if (Fail) throw new IOException("boom");
            var ms = new MemoryStream();
            data.CopyTo(ms);
            Uploads.Add((blobName, ms.ToArray()));
            return Task.CompletedTask;
        }
    }

    private static byte[] Gunzip(byte[] data)
    {
        var ms = new MemoryStream();
        using (var gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress)) gz.CopyTo(ms);
        return ms.ToArray();
    }

    private static byte[] Concat(IEnumerable<byte[]> parts) => parts.SelectMany(p => p).ToArray();

    /// <summary>Commits the data, then throws once (a timeout after the server accepted the append). Rejects a different member at the old position like the 412 check.</summary>
    private sealed class CommitThenThrowTarget : IAppendTarget
    {
        public bool ThrowAfterCommitOnce = true;
        public bool FailPlain;
        public readonly List<byte[]> Blob = new();
        private int _committedLen;

        public Task AppendAsync(string blobName, ReadOnlyMemory<byte> data)
        {
            if (FailPlain) throw new IOException("plain");
            var d = data.ToArray();
            // Same position as a previous committed attempt: only the identical member counts as "already appended".
            if (Blob.Count > 0 && _lastFailedCommit is { } last && last.SequenceEqual(d)) { _lastFailedCommit = null; return Task.CompletedTask; }
            Blob.Add(d);
            _committedLen += d.Length;
            if (ThrowAfterCommitOnce) { ThrowAfterCommitOnce = false; _lastFailedCommit = d; throw new TimeoutException("timeout"); }
            return Task.CompletedTask;
        }

        private byte[]? _lastFailedCommit;
        public Task UploadOnceAsync(string blobName, Stream data) => Task.CompletedTask;
    }

    [Fact]
    public async Task TimedOutButCommittedAppendIsNotDuplicatedWhenTheFileGrew()
    {
        var t = new CommitThenThrowTarget();
        var up = new BlobUploader(_dir, t, "p");
        var path = Path.Combine(_dir, "pmd-0001.ndjson");
        File.WriteAllText(path, "l1\nl2\n");
        await Assert.ThrowsAsync<TimeoutException>(up.TickAsync);
        File.AppendAllText(path, "l3\nl4\n"); // the recorder kept writing
        await up.TickAsync();
        await up.TickAsync();
        Assert.Equal(File.ReadAllText(path), System.Text.Encoding.UTF8.GetString(Concat(t.Blob.Select(Gunzip))));
        Assert.Equal(2, t.Blob.Count); // the retried member was recognised, not sent as a bigger one
    }

    [Fact]
    public async Task PlainFailureLosesNothing()
    {
        var t = new CommitThenThrowTarget { ThrowAfterCommitOnce = false, FailPlain = true };
        var up = new BlobUploader(_dir, t, "p");
        var path = Path.Combine(_dir, "pmd-0001.ndjson");
        File.WriteAllText(path, "l1\n");
        await Assert.ThrowsAsync<IOException>(up.TickAsync);
        File.AppendAllText(path, "l2\n");
        t.FailPlain = false;
        await up.TickAsync();
        await up.TickAsync();
        Assert.Equal("l1\nl2\n", System.Text.Encoding.UTF8.GetString(Concat(t.Blob.Select(Gunzip))));
    }

    [Fact]
    public async Task ConsoleLogIsThrottledAndItsFailureDoesNotFlagNdjson()
    {
        var now = new DateTime(2026, 12, 9, 10, 0, 0, DateTimeKind.Utc);
        var t = new FakeTarget();
        var up = new BlobUploader(_dir, t, "p", utcNow: () => now);
        var path = Path.Combine(_dir, "console.log");
        File.WriteAllText(path, "a\n");
        await up.TickAsync();
        File.AppendAllText(path, "b\n");
        now += TimeSpan.FromSeconds(30);
        await up.TickAsync();
        Assert.Single(t.Appends);
        now += TimeSpan.FromSeconds(31);
        await up.TickAsync();
        Assert.Equal(2, t.Appends.Count);
        File.AppendAllText(path, "c\n");
        await up.TickAsync(true); // final pass ignores the throttle
        Assert.Equal(3, t.Appends.Count);

        File.AppendAllText(path, "d\n");
        now += TimeSpan.FromSeconds(61);
        t.Fail = true;
        await Assert.ThrowsAsync<IOException>(up.TickAsync);
        Assert.False(up.NdjsonFailed);
        File.WriteAllText(Path.Combine(_dir, "pmd-0001.ndjson"), "x\n");
        now += TimeSpan.FromSeconds(61);
        await Assert.ThrowsAsync<IOException>(up.TickAsync);
        Assert.True(up.NdjsonFailed);
    }

    [Fact]
    public void GzipOfTheSameInputIsDeterministic()
    {
        var data = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 500).Select(i => $"line {i}\n")));
        var a = new MemoryStream();
        var b = new MemoryStream();
        foreach (var ms in new[] { a, b })
            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true)) gz.Write(data);
        Assert.Equal(a.ToArray(), b.ToArray());
    }

    [Fact]
    public async Task OffsetAdvancesOnlyOnSuccess()
    {
        var t = new FakeTarget();
        var up = new BlobUploader(_dir, t, "env=mt/host=x");
        File.WriteAllText(Path.Combine(_dir, "pmd-0001.ndjson"), "a\nb\n");
        t.Fail = true;
        await Assert.ThrowsAsync<IOException>(up.TickAsync);
        Assert.Empty(t.Appends);
        t.Fail = false;
        await up.TickAsync();
        Assert.Equal("a\nb\n", System.Text.Encoding.UTF8.GetString(Gunzip(t.Appends.Single().Data)));
        await up.TickAsync(); // nothing new: nothing sent
        Assert.Single(t.Appends);
        Assert.Equal("env=mt/host=x/session=20261209-100000Z/pmd-0001.ndjson.gz", t.Appends[0].Name);
    }

    [Fact]
    public async Task PartialLineWaitsForItsNewline()
    {
        var t = new FakeTarget();
        var up = new BlobUploader(_dir, t, "p");
        var path = Path.Combine(_dir, "pmd-0001.ndjson");
        File.WriteAllText(path, "one\ntw");
        await up.TickAsync();
        Assert.Equal("one\n", System.Text.Encoding.UTF8.GetString(Gunzip(t.Appends.Single().Data)));
        File.AppendAllText(path, "o\n");
        await up.TickAsync();
        Assert.Equal("two\n", System.Text.Encoding.UTF8.GetString(Gunzip(t.Appends[1].Data)));
        File.AppendAllText(path, "tail-no-newline");
        await up.TickAsync();
        Assert.Equal(2, t.Appends.Count);
    }

    [Fact]
    public async Task ConcatenatedMembersEqualOriginal_AndWriteSampleForPython()
    {
        var t = new FakeTarget();
        var up = new BlobUploader(_dir, t, "p");
        var path = Path.Combine(_dir, "pmd-0001.ndjson");
        var all = new List<byte[]>();
        for (var i = 0; i < 4; i++)
        {
            var chunk = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 50).Select(n => $"{{\"seq\":{i * 50 + n},\"x\":\"ä€\"}}\n")));
            all.Add(chunk);
            File.AppendAllBytes(path, chunk);
            await up.TickAsync();
        }
        Assert.Equal(4, t.Appends.Count);
        var joined = Concat(t.Appends.Select(a => a.Data));
        Assert.Equal(Concat(all), Gunzip(joined));
        File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "bapi-s3a-multimember.gz"), joined);
        File.WriteAllBytes(Path.Combine(Path.GetTempPath(), "bapi-s3a-multimember.expected"), Concat(all));
    }

    [Fact]
    public async Task SplitsOverThreeMiBCompressedAtLineBoundaries()
    {
        var t = new FakeTarget();
        var up = new BlobUploader(_dir, t, "p");
        var rnd = new Random(1);
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < 80; i++)
        {
            var b = new byte[60_000];
            rnd.NextBytes(b);
            sb.Append(Convert.ToBase64String(b)).Append('\n'); // ~6.4 MB raw, ~4.8 MB compressed
        }
        var bytes = System.Text.Encoding.ASCII.GetBytes(sb.ToString());
        File.WriteAllBytes(Path.Combine(_dir, "stomp-0001.ndjson"), bytes);
        await up.TickAsync();
        Assert.True(t.Appends.Count >= 2);
        Assert.All(t.Appends, a => Assert.True(a.Data.Length <= BlobUploader.MaxCompressedBytes));
        Assert.All(t.Appends, a => Assert.Equal((byte)10, Gunzip(a.Data)[^1]));
        Assert.Equal(bytes, Concat(t.Appends.Select(a => Gunzip(a.Data))));
    }

    [Fact]
    public async Task BacklogLargerThanSliceIsSentInSeveralAppends_IncludingALineLongerThanTheSlice()
    {
        var t = new FakeTarget();
        var up = new BlobUploader(_dir, t, "p", sliceBytes: 100);
        var bytes = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 40).Select(n => $"line-{n}\n"))
            + new string('x', 450) + "\nlast\n");
        File.WriteAllBytes(Path.Combine(_dir, "pmd-0001.ndjson"), bytes);
        await up.TickAsync();
        Assert.True(t.Appends.Count >= 4);
        Assert.Equal(bytes, Concat(t.Appends.Select(a => Gunzip(a.Data))));
    }

    [Fact]
    public async Task FailedSecondHalfOfSplitKeepsOffsetAfterFirstHalf()
    {
        var t = new FakeTarget();
        var up = new BlobUploader(_dir, t, "p");
        var rnd = new Random(2);
        var bytes = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 80).Select(_ =>
        {
            var b = new byte[60_000];
            rnd.NextBytes(b);
            return Convert.ToBase64String(b) + "\n";
        })));
        File.WriteAllBytes(Path.Combine(_dir, "pmd-0001.ndjson"), bytes);
        t.FailAtAppend = 2;
        await Assert.ThrowsAsync<IOException>(up.TickAsync);
        Assert.Single(t.Appends);
        var firstHalf = Gunzip(t.Appends[0].Data);
        t.FailAtAppend = -1;
        await up.TickAsync();
        Assert.Equal(firstHalf.Concat(Concat(t.Appends.Skip(1).Select(a => Gunzip(a.Data)))).ToArray(), bytes);
    }

    [Fact]
    public async Task SessionJsonAndSchemaGoUpOncePlain()
    {
        var t = new FakeTarget();
        var up = new BlobUploader(_dir, t, "p");
        File.WriteAllText(Path.Combine(_dir, "session.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_dir, "schema"));
        File.WriteAllText(Path.Combine(_dir, "schema", "a.proto"), "syntax");
        await up.TickAsync();
        await up.TickAsync();
        Assert.Equal(new[] { "p/session=20261209-100000Z/session.json", "p/session=20261209-100000Z/schema/a.proto" },
            t.Uploads.Select(u => u.Name));
        Assert.Equal("{}", System.Text.Encoding.UTF8.GetString(t.Uploads[0].Data));
        Assert.Empty(t.Appends);
    }
}
