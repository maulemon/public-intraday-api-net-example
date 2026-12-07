using NPS.ID.PublicApi.BinaryApiClient.Cli;
using NPS.ID.PublicApi.BinaryApiClient.Connection;
using NPS.ID.PublicApi.BinaryApiClient.Recording;
using NPS.ID.PublicApi.BinaryApiClient.Trading;

namespace NPS.ID.PublicApi.BinaryApiClient.Control;

/// <summary>
/// Protections for unattended long runs (R-13), checked every 5 s. Each action is recorded as a <c>guard.*</c> ctl
/// event (conn ALL):
/// <list type="bullet">
/// <item><c>guard.print-off</c>: console printing switched off because PMD exceeded the frame-rate threshold</item>
/// <item><c>guard.disk-low</c>: free space below <see cref="GuardSettings.MinFreeDiskMb"/> (at most hourly)</item>
/// <item><c>guard.disk-critical</c>: below <see cref="GuardSettings.CriticalFreeDiskMb"/>; <c>raw</c> recording is switched off</item>
/// <item><c>checks.snapshot</c>: all check counters and rates, every <see cref="GuardSettings.ChecksSnapshotMinutes"/></item>
/// </list>
/// With the order guard on (R-42), the file <c>STOP</c> in the control folder trips it (checked every 5 s, also when
/// these protections are off).
/// </summary>
public sealed class Guards(GuardSettings settings, FrameRecorder recorder, Connections connections, string? controlRoot = null)
{
    private OrderGuard? OrderGuard => connections.Guard is { Enabled: true } g ? g : null;

    private DateTime _lastDiskWarning = DateTime.MinValue;
    private DateTime _lastChecksSnapshot = DateTime.UtcNow;
    private bool _critical;

    public async Task RunAsync(CancellationToken ct)
    {
        if (!settings.Enabled && OrderGuard is null) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { Tick(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    ConsoleIO.WriteError($"[GUARD] {ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void Tick()
    {
        if (OrderGuard is { Tripped: false } guard && controlRoot is not null && File.Exists(Path.Combine(controlRoot, "STOP")))
            guard.Trip("control/STOP");
        if (!settings.Enabled) return;

        var now = DateTime.UtcNow;

        // Printing thousands of frames per second makes the console the bottleneck.
        if (settings.AutoPrintOffFramesPerSecond > 0 && connections.Pmd.PrintFrames)
        {
            var fps = connections.Pmd.Rates.FramesPerSecond1m();
            if (fps > settings.AutoPrintOffFramesPerSecond)
            {
                connections.Pmd.PrintFrames = false;
                recorder.RecordControl(FrameRecorder.AllConnections, "guard.print-off", null,
                    new { framesPerSec1m = Math.Round(fps, 1), threshold = settings.AutoPrintOffFramesPerSecond });
                ConsoleIO.Write($"[GUARD] PMD at {fps:0} frames/s — console printing switched off (recording continues). 'print on' to re-enable.");
            }
        }

        if (recorder.SessionDirectory is { } dir)
        {
            var drive = new DriveInfo(Path.GetPathRoot(dir)!);
            var freeMb = drive.AvailableFreeSpace / (1024 * 1024);
            if (freeMb < settings.CriticalFreeDiskMb && !_critical)
            {
                _critical = true;
                recorder.IncludeRaw = false;
                recorder.RecordControl(FrameRecorder.AllConnections, "guard.disk-critical", null,
                    new { freeMb, threshold = settings.CriticalFreeDiskMb, action = "raw recording off" });
                ConsoleIO.WriteError($"[GUARD] Only {freeMb:N0} MB free on {drive.Name} — 'raw' is no longer recorded.");
            }
            else if (freeMb < settings.MinFreeDiskMb && now - _lastDiskWarning > TimeSpan.FromHours(1))
            {
                _lastDiskWarning = now;
                recorder.RecordControl(FrameRecorder.AllConnections, "guard.disk-low", null,
                    new { freeMb, threshold = settings.MinFreeDiskMb });
                ConsoleIO.WriteError($"[GUARD] Low disk space: {freeMb:N0} MB free on {drive.Name}.");
            }
        }

        if (settings.ChecksSnapshotMinutes > 0 && now - _lastChecksSnapshot >= TimeSpan.FromMinutes(settings.ChecksSnapshotMinutes))
        {
            _lastChecksSnapshot = now;
            recorder.RecordControl(FrameRecorder.AllConnections, "checks.snapshot", null, new
            {
                pmd = new { wsSession = connections.Pmd.WsSession, checks = connections.Pmd.Checks.Snapshot(), rates = connections.Pmd.Rates.Snapshot() },
                pmd2 = connections.Pmd2.IsRunning
                    ? new { wsSession = connections.Pmd2.WsSession, checks = connections.Pmd2.Checks.Snapshot(), rates = connections.Pmd2.Rates.Snapshot() }
                    : null,
                silence = connections.SilenceCounters(),
                lastSeq = recorder.LastSeq,
            });
        }
    }
}
