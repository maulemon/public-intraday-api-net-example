namespace NPS.ID.PublicApi.BinaryApiClient.Cli;

/// <summary>Reads command lines from the console and executes them until 'quit' or cancellation.</summary>
public sealed class CommandLoop(CommandProcessor processor, bool keepAliveWithoutInput)
{
    public async Task RunAsync(CancellationToken ct)
    {
        CommandProcessor.PrintHelp();

        while (!ct.IsCancellationRequested)
        {
            string? line;
            try
            {
                line = await ConsoleIO.ReadLineAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }

            if (line is null)
            {
                // stdin closed (headless run, e.g. started by an agent): keep running for the control API.
                if (keepAliveWithoutInput)
                {
                    ConsoleIO.Write("[CMD] Console input closed — waiting for control API commands.");
                    try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
                }
                return;
            }

            if (string.IsNullOrWhiteSpace(line)) continue;

            var result = await processor.ExecuteAsync(line, ct);
            if (result.Quit) return;
        }
    }
}
