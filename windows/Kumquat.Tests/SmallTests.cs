using KumquatApp;

namespace KumquatTests;

public sealed class SmallTests
{
    [Theory]
    [InlineData("1-3, 5", new[] { 0, 1, 2, 4 }), InlineData("8-", new[] { 7, 8 }), InlineData("-2", new[] { 0, 1 }), InlineData("3-1", new[] { 2, 1, 0 })]
    public void PageRanges(string spec, int[] pages) => Assert.Equal(pages, PageRange.Parse(spec, 9)!);

    [Theory]
    [InlineData(""), InlineData("0"), InlineData("10"), InlineData("a"), InlineData("1-2-3"), InlineData("-"), InlineData("1-99")]
    public void BadPageRanges(string spec) => Assert.Null(PageRange.Parse(spec, 9));

    [Fact]
    public void EveryLanguageLoads()
    {
        foreach (var (code, _) in Loc.Languages.Where(l => l.Code != "en"))
        {
            Loc.Use(code);
            Assert.NotEqual("Choose what appears on the ring for each kind of file. Fewer slices make bigger targets.", Loc.L("Choose what appears on the ring for each kind of file. Fewer slices make bigger targets."));
        }
        Loc.Use("es");
        Assert.Equal("3 archivos guardados", Loc.L("%d files saved", 3));
        Loc.Use("en");
    }

    [Fact]
    public void ActionIdsGoRoundTrip()
    {
        foreach (var kind in Enum.GetValues<FileKind>())
        {
            var (convert, tools) = Catalog.All(kind);
            foreach (var action in convert.Concat(tools)) Assert.Equal(action, KQAction.FromId(action.Id));
        }
    }

    [Fact]
    public void RingHitsTheSliceUnderTheCursor()
    {
        var ring = new RingGeometry(300);
        Assert.Equal(RingGeometry.HubHit, ring.Hit(new(10, 10), 8));
        Assert.Equal(0, ring.Hit(new(0, -100), 8));
        Assert.Equal(2, ring.Hit(new(100, 0), 8));
        Assert.Equal(4, ring.Hit(new(0, 100), 8));
        Assert.Equal(6, ring.Hit(new(-100, 0), 8));
        Assert.Equal(RingGeometry.Outside, ring.Hit(new(200, 0), 8));
        Assert.Equal(RingGeometry.Outside, ring.Hit(new(100, 0), 0));
    }

    [Fact]
    public void NewerVersions()
    {
        Assert.True(Updates.IsNewer("1.10.0", "1.9.9"));
        Assert.False(Updates.IsNewer("1.1.0", "1.1.0"));
        Assert.False(Updates.IsNewer("nonsense", "1.1.0"));
    }
}
