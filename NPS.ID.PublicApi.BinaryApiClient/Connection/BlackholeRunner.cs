using System.Diagnostics;

namespace NPS.ID.PublicApi.BinaryApiClient.Connection;

/// <summary>
/// Runs <c>[sudo -n] blackhole.sh [--dry-run] &lt;args…&gt;</c> (R-44, R-53) and returns its exit code and output.
/// </summary>
public static class BlackholeRunner
{
    /// <summary>The script path, or an exception when <c>Blackhole:Script</c> is not set.</summary>
    public static string RequireScript(BlackholeSettings? settings, string what) =>
        string.IsNullOrWhiteSpace(settings?.Script)
            ? throw new InvalidOperationException($"{what} is disabled: set BinaryApi:Blackhole:Script (see docs/commands.md and docs/operations.md, R-44).")
            : settings.Script;

    public static async Task<(int Exit, string Output)> RunAsync(BlackholeSettings settings, IEnumerable<string> args,
        Action<string> log, CancellationToken ct)
    {
        var script = RequireScript(settings, "blackhole.sh");
        var psi = new ProcessStartInfo { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (settings.Sudo)
        {
            psi.FileName = "sudo";
            psi.ArgumentList.Add("-n");
            psi.ArgumentList.Add(script);
        }
        else if (OperatingSystem.IsWindows())
        {
            psi.FileName = "bash"; // offline tests on Windows (Git Bash), dry-run only
            psi.ArgumentList.Add(script);
        }
        else
        {
            psi.FileName = script;
        }
        if (settings.DryRun) psi.ArgumentList.Add("--dry-run");
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Cannot start {psi.FileName}.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            return (-1, "timeout after 30 s");
        }
        var output = ((await stdout) + (await stderr)).Trim();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries)) log(line.TrimEnd('\r'));
        return (process.ExitCode, output);
    }
}
