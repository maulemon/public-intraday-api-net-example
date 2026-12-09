using System.Collections.Concurrent;

namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>
/// Runs a <see cref="BlobUploader"/> every <see cref="UploadSettings.IntervalSeconds"/>. One <see cref="SemaphoreSlim"/>
/// serialises the timer pass, the rotation handling and the final pass (the uploader is not thread-safe). A rotated
/// segment is deleted locally (when asked) only once its offset equals its length. Failures never reach the recorder
/// and never delete anything: they are counted, recorded as <c>upload.error</c> (first 50) and the interval doubles up to 5 min.
/// </summary>
public sealed class UploadService
{
    private const int MaxLoggedErrors = 50;
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    private readonly UploadSettings _settings;
    private readonly string _sessionDirectory;
    private readonly BlobUploader _uploader;
    private readonly Action<string, object> _record;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentQueue<string> _closed = new();
    private readonly List<string> _pending = []; // guarded by _gate
    private CancellationTokenSource? _cts;
    private long _errors;
    private int _segmentsDone;
    private string? _lastError;
    private DateTime? _lastOk;

    /// <param name="record">Writes a ctl event: <c>(type, data)</c>.</param>
    public UploadService(UploadSettings settings, string sessionDirectory, IAppendTarget target, Action<string, object> record)
    {
        _settings = settings;
        _sessionDirectory = sessionDirectory;
        _record = record;
        _uploader = new BlobUploader(sessionDirectory, target, settings.Prefix);
    }

    /// <summary>A rotated segment was closed (file name only). Safe from any thread.</summary>
    public void QueueSegment(string fileName) => _closed.Enqueue(fileName);

    public void Start(CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(() => LoopAsync(_cts.Token));
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(_settings.IntervalSeconds);
        var delay = interval;
        while (true)
        {
            try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { return; }
            delay = NextDelay(delay, interval, await PassAsync());
        }
    }

    /// <summary>The wait before the next pass: the interval after a success, else double the current wait up to 5 min.</summary>
    public static TimeSpan NextDelay(TimeSpan current, TimeSpan interval, bool ok) =>
        ok ? interval : TimeSpan.FromTicks(Math.Min(current.Ticks * 2, MaxBackoff.Ticks));

    /// <summary>Final pass for shutdown, bounded by <paramref name="cap"/> (default 10 s). Never throws.</summary>
    public async Task StopAsync(TimeSpan? cap = null)
    {
        _cts?.Cancel();
        try { await PassAsync(true).WaitAsync(cap ?? TimeSpan.FromSeconds(10)); } catch (TimeoutException) { }
    }

    /// <summary>One serialised pass: upload everything new, then finish the rotated segments. False when a <c>*.ndjson</c> file or a segment failed (back off).</summary>
    public Task<bool> PassAsync() => PassAsync(false);

    private async Task<bool> PassAsync(bool final)
    {
        await _gate.WaitAsync();
        try
        {
            while (_closed.TryDequeue(out var name)) _pending.Add(name);
            string? failure = null;
            try { await _uploader.TickAsync(final); } catch (Exception ex) { failure = ex.Message; }
            var backOff = _uploader.NdjsonFailed;
            try { FinishSegments(); } catch (Exception ex) { failure ??= ex.Message; backOff = true; }
            if (!backOff) _lastOk = DateTime.UtcNow; // every *.ndjson is current even when console.log failed: lag stays honest
            if (failure is null) return true;
            _lastError = failure;
            if (++_errors <= MaxLoggedErrors) _record("upload.error", new { message = failure, errors = _errors });
            return !backOff; // a console.log or once-file failure is recorded but does not slow the *.ndjson files down
        }
        finally { _gate.Release(); }
    }

    private void FinishSegments()
    {
        foreach (var name in _pending.ToList())
        {
            if (!_uploader.IsFullySent(name)) continue; // an append failed: keep the file
            if (_settings.DeleteLocalAfterUpload)
            {
                var path = Path.Combine(_sessionDirectory, name);
                var lines = File.Exists(path) ? CountLines(path) : 0;
                File.Delete(path);
                _uploader.Forget(name);
                _segmentsDone++;
                _record("upload.segment-done", new { file = name, lines });
            }
            _pending.Remove(name);
        }
    }

    private static long CountLines(string path)
    {
        long n = 0;
        var buf = new byte[81920];
        using var fs = File.OpenRead(path);
        int read;
        while ((read = fs.Read(buf)) > 0) n += buf.AsSpan(0, read).Count((byte)'\n');
        return n;
    }

    public object Status() => new
    {
        enabled = true,
        prefix = _settings.Prefix,
        lagSeconds = _lastOk is { } ok ? Math.Round((DateTime.UtcNow - ok).TotalSeconds, 1) : (double?)null,
        bytesSent = _uploader.BytesSent,
        blobs = _uploader.TrackedFiles + _segmentsDone,
        errors = Interlocked.Read(ref _errors),
        lastError = _lastError,
    };
}
