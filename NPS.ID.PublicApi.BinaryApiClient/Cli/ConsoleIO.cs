using System.Text;

namespace NPS.ID.PublicApi.BinaryApiClient.Cli;

/// <summary>
/// Synchronised console I/O that keeps the user's input prompt visually
/// separated from asynchronous output.  Output lines are printed above the
/// prompt, and the prompt is redrawn with whatever the user has typed so far.
/// When stdin/stdout are redirected (headless, e.g. launched by an agent) the
/// prompt handling is skipped and plain line I/O is used instead.
/// </summary>
public static class ConsoleIO
{
    private const string Prompt = "> ";

    private static readonly Lock Lock = new();
    private static readonly StringBuilder InputBuffer = new();
    private static bool _promptVisible;

    private static readonly bool Interactive = !Console.IsInputRedirected && !Console.IsOutputRedirected;

    /// <summary>Optional sink receiving every output line (used to persist the console log).</summary>
    public static Action<string>? Tee { get; set; }

    /// <summary>
    /// Writes one or more lines to the console, preserving the current
    /// input prompt.  Thread-safe — can be called from any async context.
    /// </summary>
    /// <param name="capture">False keeps the line out of a command reply (<see cref="CommandCapture"/>); console and log still get it.</param>
    public static void Write(string text, bool capture = true) => WriteCore(text, error: false, capture);

    /// <summary>Same as <see cref="Write"/> but rendered in red.</summary>
    public static void WriteError(string text) => WriteCore(text, error: true, capture: true);

    private static void WriteCore(string text, bool error, bool capture)
    {
        if (string.IsNullOrEmpty(text)) return;

        if (capture) CommandCapture.Current?.AddLine(text);
        Tee?.Invoke(error ? $"[ERR] {text}" : text);

        lock (Lock)
        {
            ClearPromptLine();
            var previous = Console.ForegroundColor;
            if (error) Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine(text);
            if (error) Console.ForegroundColor = previous;
            RedrawPrompt();
        }
    }

    /// <summary>
    /// Reads a full line of input character-by-character so that
    /// concurrent <see cref="Write"/> calls can safely redraw the prompt.
    /// Returns null when stdin is closed or cancellation is requested.
    /// </summary>
    public static async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        // Redirected stdin reads may not observe cancellation, so detach the wait from the read.
        if (Console.IsInputRedirected)
            return await Console.In.ReadLineAsync(ct).AsTask().WaitAsync(ct);

        lock (Lock)
        {
            InputBuffer.Clear();
            RedrawPrompt();
        }

        while (!ct.IsCancellationRequested)
        {
            // Yield until a key is available — avoids busy-waiting.
            while (!Console.KeyAvailable)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(50, ct);
            }

            ConsoleKeyInfo key;
            try
            {
                key = Console.ReadKey(intercept: true);
            }
            catch (InvalidOperationException)
            {
                return null; // stdin redirected / closed
            }

            lock (Lock)
            {
                switch (key.Key)
                {
                    case ConsoleKey.Enter:
                    {
                        var line = InputBuffer.ToString();
                        InputBuffer.Clear();
                        // Move past the prompt line so the next output starts fresh.
                        Console.WriteLine();
                        _promptVisible = false;
                        return line;
                    }

                    case ConsoleKey.Backspace:
                    {
                        if (InputBuffer.Length > 0)
                        {
                            InputBuffer.Remove(InputBuffer.Length - 1, 1);
                            RedrawPrompt();
                        }

                        break;
                    }

                    case ConsoleKey.Escape:
                    {
                        InputBuffer.Clear();
                        RedrawPrompt();
                        break;
                    }

                    default:
                    {
                        if (key.KeyChar >= ' ') // printable
                        {
                            InputBuffer.Append(key.KeyChar);
                            RedrawPrompt();
                        }

                        break;
                    }
                }
            }
        }

        return null;
    }

    // ── internals (caller must hold Lock) ────────────────────────────────

    private static void ClearPromptLine()
    {
        if (!_promptVisible) return;
        // \x1b[2K  = ANSI: erase entire line
        // \r       = carriage return (cursor to column 0)
        Console.Write("\x1b[2K\r");
        _promptVisible = false;
    }

    private static void RedrawPrompt()
    {
        if (!Interactive) return;
        ClearPromptLine();
        Console.Write(Prompt);
        Console.Write(InputBuffer);
        _promptVisible = true;
    }
}
