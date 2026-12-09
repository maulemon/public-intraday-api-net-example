using NPS.ID.PublicApi.BinaryApiClient.Recording;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

public sealed class UploadServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bapi-s3b-" + Guid.NewGuid().ToString("N"), "20261209-100000Z");

    public UploadServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(Path.GetDirectoryName(_dir)!, true);

    private sealed class FakeTarget : IAppendTarget
    {
        public bool Fail;
        public bool ThrowAfterCountOnce; // a timeout after the server committed
        public int Appends;

        public Task AppendAsync(string blobName, ReadOnlyMemory<byte> data)
        {
            if (Fail) throw new IOException("boom");
            Appends++;
            if (ThrowAfterCountOnce) { ThrowAfterCountOnce = false; throw new TimeoutException("timeout"); }
            return Task.CompletedTask;
        }

        public Task UploadOnceAsync(string blobName, Stream data) => Task.CompletedTask;
    }

    private (UploadService Svc, FakeTarget Target, List<(string Type, string Data)> Events) Make(bool delete = true)
    {
        var t = new FakeTarget();
        var events = new List<(string, string)>();
        var svc = new UploadService(new UploadSettings { Enabled = true, Prefix = "p", DeleteLocalAfterUpload = delete }, _dir, t,
            (type, data) => events.Add((type, System.Text.Json.JsonSerializer.Serialize(data))));
        return (svc, t, events);
    }

    [Fact]
    public async Task RotatedSegmentIsUploadedThenDeletedWithLineCount()
    {
        var (svc, t, events) = Make();
        var file = Path.Combine(_dir, "pmd-0001.ndjson");
        File.WriteAllText(file, "a\nb\nc\n");
        svc.QueueSegment("pmd-0001.ndjson");
        Assert.True(await svc.PassAsync());
        Assert.Equal(1, t.Appends);
        Assert.False(File.Exists(file));
        var done = Assert.Single(events, e => e.Type == "upload.segment-done");
        Assert.Contains("\"lines\":3", done.Data);
        await svc.PassAsync(); // the dropped offset must not resurrect the file or resend
        Assert.Equal(1, t.Appends);
    }

    [Fact]
    public async Task FailedAppendKeepsTheFileAndRetries()
    {
        var (svc, t, events) = Make();
        var file = Path.Combine(_dir, "pmd-0001.ndjson");
        File.WriteAllText(file, "a\n");
        svc.QueueSegment("pmd-0001.ndjson");
        t.Fail = true;
        Assert.False(await svc.PassAsync());
        Assert.True(File.Exists(file));
        Assert.Contains(events, e => e.Type == "upload.error");
        Assert.DoesNotContain(events, e => e.Type == "upload.segment-done");
        t.Fail = false;
        Assert.True(await svc.PassAsync());
        Assert.False(File.Exists(file));
    }

    [Fact]
    public async Task NoDeleteWhenNotAskedAndOpenFileIsKept()
    {
        var (svc, _, _) = Make(delete: false);
        var closed = Path.Combine(_dir, "pmd-0001.ndjson");
        File.WriteAllText(closed, "a\n");
        svc.QueueSegment("pmd-0001.ndjson");
        await svc.PassAsync();
        Assert.True(File.Exists(closed));
    }

    [Fact]
    public async Task ConcurrentPassesNeverSendTheSameBytesTwice()
    {
        var (svc, t, _) = Make();
        File.WriteAllText(Path.Combine(_dir, "pmd-0001.ndjson"), "a\nb\n");
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(svc.PassAsync)));
        Assert.Equal(1, t.Appends);
    }

    [Fact]
    public async Task ConsoleLogFailureIsRecordedButDoesNotBackOff()
    {
        var (svc, t, events) = Make();
        File.WriteAllText(Path.Combine(_dir, "console.log"), "a\n");
        t.Fail = true;
        Assert.True(await svc.PassAsync()); // true = no back-off
        Assert.Contains(events, e => e.Type == "upload.error");
        File.WriteAllText(Path.Combine(_dir, "pmd-0001.ndjson"), "x\n");
        Assert.False(await svc.PassAsync());
    }

    [Fact]
    public async Task ConsoleLogFailureKeepsLagSmall()
    {
        var (svc, t, _) = Make();
        File.WriteAllText(Path.Combine(_dir, "console.log"), "a\n");
        t.Fail = true;
        await svc.PassAsync();
        var json = System.Text.Json.JsonSerializer.Serialize(svc.Status());
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        Assert.InRange(doc.RootElement.GetProperty("lagSeconds").GetDouble(), 0, 5);
        Assert.Equal(1, doc.RootElement.GetProperty("errors").GetInt64());
    }

    [Fact]
    public async Task PendingRetryRangeKeepsTheSegmentUntilItIsResent()
    {
        var (svc, t, events) = Make();
        var file = Path.Combine(_dir, "pmd-0001.ndjson");
        File.WriteAllText(file, "a\nb\n");
        svc.QueueSegment("pmd-0001.ndjson");
        t.ThrowAfterCountOnce = true;
        Assert.False(await svc.PassAsync());
        Assert.True(File.Exists(file));
        Assert.DoesNotContain(events, e => e.Type == "upload.segment-done");
        Assert.True(await svc.PassAsync());
        Assert.False(File.Exists(file));
        Assert.Equal(2, t.Appends); // the same range was sent again, then the file went
        Assert.Contains(events, e => e.Type == "upload.segment-done");
    }

    private sealed class HangingTarget : IAppendTarget
    {
        public Task AppendAsync(string blobName, ReadOnlyMemory<byte> data) => new TaskCompletionSource().Task;
        public Task UploadOnceAsync(string blobName, Stream data) => new TaskCompletionSource().Task;
    }

    [Fact]
    public async Task HungTargetEndsThePassAsAnErrorAndBackOffGrows()
    {
        var events = new List<string>();
        var svc = new UploadService(new UploadSettings { Enabled = true, Prefix = "p" }, _dir,
            new BoundedTarget(new HangingTarget(), TimeSpan.FromMilliseconds(100)), (type, _) => events.Add(type));
        File.WriteAllText(Path.Combine(_dir, "pmd-0001.ndjson"), "a\n");
        Assert.False(await svc.PassAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("upload.error", events);
        var interval = TimeSpan.FromSeconds(10);
        var d = UploadService.NextDelay(interval, interval, false);
        Assert.Equal(TimeSpan.FromSeconds(20), d);
        Assert.Equal(TimeSpan.FromMinutes(5), UploadService.NextDelay(TimeSpan.FromMinutes(4), interval, false));
        Assert.Equal(interval, UploadService.NextDelay(d, interval, true));
    }

    [Fact]
    public void AppendPositionRule()
    {
        Assert.True(AppendPosition.AlreadyAppended(100, 20, 120));
        Assert.False(AppendPosition.AlreadyAppended(100, 20, 100));
        Assert.False(AppendPosition.AlreadyAppended(100, 20, 130));
    }

    private static IEnumerable<string> UploadErrors(Action<UploadSettings, RecordingSettings> tweak)
    {
        var s = new BinaryApiSettings();
        s.Recording.Upload.Enabled = true;
        s.Recording.Upload.AccountUrl = "https://x.blob.core.windows.net";
        s.Recording.Upload.Prefix = "p";
        tweak(s.Recording.Upload, s.Recording);
        return s.Validate().Where(e => e.Contains("Upload"));
    }

    [Fact]
    public void ConfigValidation()
    {
        Assert.Empty(UploadErrors((_, _) => { }));
        Assert.Single(UploadErrors((_, r) => r.CompressClosedSegments = true));
        Assert.Single(UploadErrors((u, _) => u.AccountUrl = ""));
        Assert.Single(UploadErrors((u, _) => u.Prefix = " "));
        Assert.Single(UploadErrors((u, _) => u.IntervalSeconds = 1));
        Assert.DoesNotContain(new BinaryApiSettings().Validate(), e => e.Contains("Upload")); // off by default
    }
}
