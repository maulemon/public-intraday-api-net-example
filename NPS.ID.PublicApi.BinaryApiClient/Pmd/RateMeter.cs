namespace NPS.ID.PublicApi.BinaryApiClient.Pmd;

/// <summary>
/// Live incoming frame rates per (frame type, delivery area) over sliding 1-minute and 5-minute windows (R-06),
/// in one-second buckets. Thread-safe.
/// </summary>
public sealed class RateMeter
{
    private const int WindowSeconds = 300;

    private sealed class Series
    {
        public readonly long[] Second = new long[WindowSeconds];
        public readonly long[] Frames = new long[WindowSeconds];
        public readonly long[] Bytes = new long[WindowSeconds];
        public readonly long[] Books = new long[WindowSeconds];
        public long TotalFrames, TotalBytes;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<(string Type, int? Area), Series> _series = new();

    public void Add(string type, int? area, int bytes, int books)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var i = (int)(now % WindowSeconds);
        lock (_lock)
        {
            if (!_series.TryGetValue((type, area), out var s)) _series[(type, area)] = s = new Series();
            if (s.Second[i] != now)
            {
                s.Second[i] = now;
                s.Frames[i] = s.Bytes[i] = s.Books[i] = 0;
            }
            s.Frames[i]++;
            s.Bytes[i] += bytes;
            s.Books[i] += books;
            s.TotalFrames++;
            s.TotalBytes += bytes;
        }
    }

    /// <summary>All frames per second over the last minute, across types and areas.</summary>
    public double FramesPerSecond1m()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_lock) return _series.Values.Sum(s => Sum(s, s.Frames, now, 60)) / 60.0;
    }

    public object Snapshot(int? areaFilter = null)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_lock)
        {
            return _series
                .Where(kv => areaFilter is null || kv.Key.Area == areaFilter)
                .OrderBy(kv => kv.Key.Type).ThenBy(kv => kv.Key.Area)
                .Select(kv => new
                {
                    type = kv.Key.Type,
                    area = kv.Key.Area,
                    framesPerSec1m = Math.Round(Sum(kv.Value, kv.Value.Frames, now, 60) / 60.0, 2),
                    bytesPerSec1m = Math.Round(Sum(kv.Value, kv.Value.Bytes, now, 60) / 60.0),
                    booksPerSec1m = Math.Round(Sum(kv.Value, kv.Value.Books, now, 60) / 60.0, 2),
                    framesPerSec5m = Math.Round(Sum(kv.Value, kv.Value.Frames, now, 300) / 300.0, 2),
                    bytesPerSec5m = Math.Round(Sum(kv.Value, kv.Value.Bytes, now, 300) / 300.0),
                    booksPerSec5m = Math.Round(Sum(kv.Value, kv.Value.Books, now, 300) / 300.0, 2),
                    totalFrames = kv.Value.TotalFrames,
                    totalBytes = kv.Value.TotalBytes,
                })
                .ToList();
        }
    }

    /// <summary>Sum over the last <paramref name="seconds"/> complete-or-current seconds.</summary>
    private static long Sum(Series s, long[] values, long now, int seconds)
    {
        long sum = 0;
        for (var k = 0; k < WindowSeconds; k++)
            if (s.Second[k] > now - seconds && s.Second[k] <= now) sum += values[k];
        return sum;
    }
}
