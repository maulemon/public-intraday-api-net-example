namespace NPS.ID.PublicApi.BinaryApiClient.Recording;

/// <summary>Opens a recorded segment for reading, tolerating a file that was compressed or removed meanwhile.</summary>
public static class SegmentOpener
{
    /// <summary>
    /// Opens the file <paramref name="resolve"/> names. If it is missing, asks <paramref name="resolve"/> once more
    /// (compression may have switched the segment to <c>.gz</c>) and opens that. Still missing: calls
    /// <paramref name="onMissing"/> with the last path and returns null.
    /// </summary>
    public static (FileStream File, string Path, bool Compressed)? Open(
        Func<(string Path, bool Compressed)> resolve, Action<string> onMissing)
    {
        var (path, compressed) = resolve();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return (file, path, compressed);
            }
            // UnauthorizedAccessException: Windows reports a file that is being deleted (delete pending) this way.
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
            {
                if (attempt == 1) { onMissing(path); return null; }
                var (path2, compressed2) = resolve();
                if (path2 == path) { onMissing(path); return null; }
                (path, compressed) = (path2, compressed2);
            }
        }
    }
}
