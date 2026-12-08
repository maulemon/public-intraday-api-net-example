using NPS.ID.PublicApi.BinaryApiClient.Recording;

namespace NPS.ID.PublicApi.BinaryApiClient.Tests;

public sealed class SegmentOpenerTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("segopen").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Existing_file_opens()
    {
        var p = Path.Combine(_dir, "a.ndjson");
        File.WriteAllText(p, "x");
        var r = SegmentOpener.Open(() => (p, false), _ => Assert.Fail("not missing"));
        Assert.NotNull(r);
        r!.Value.File.Dispose();
    }

    [Fact]
    public void Missing_file_is_skipped_and_reported_without_exception()
    {
        var p = Path.Combine(_dir, "gone.ndjson");
        string? reported = null;
        Assert.Null(SegmentOpener.Open(() => (p, false), m => reported = m));
        Assert.Equal(p, reported);
    }

    [Fact]
    public void Missing_directory_is_skipped()
    {
        var p = Path.Combine(_dir, "nodir", "a.ndjson");
        Assert.Null(SegmentOpener.Open(() => (p, false), _ => { }));
    }

    [Fact]
    public void Access_denied_is_skipped_like_a_missing_file()
    {
        // Opening a directory as a file throws UnauthorizedAccessException, as a delete-pending file does on Windows.
        string? reported = null;
        Assert.Null(SegmentOpener.Open(() => (_dir, false), m => reported = m));
        Assert.Equal(_dir, reported);
    }

    [Fact]
    public void Segment_compressed_meanwhile_opens_the_gz()
    {
        var plain = Path.Combine(_dir, "a.ndjson");
        var gz = plain + ".gz";
        File.WriteAllText(gz, "x");
        var calls = 0;
        var r = SegmentOpener.Open(() => ++calls == 1 ? (plain, false) : (gz, true), _ => Assert.Fail("not missing"));
        Assert.NotNull(r);
        Assert.True(r!.Value.Compressed);
        Assert.Equal(gz, r.Value.Path);
        r.Value.File.Dispose();
    }
}
