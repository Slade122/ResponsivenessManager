using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class PoolTagCatalogTests
{
    [Fact]
    public void ExactCaseSensitiveTagsOverrideGeneralPatternsAndPreserveUnknownBinaries()
    {
        var catalog = PoolTagCatalog.Parse(
        [
            "// Header",
            "rem Comment",
            "FM?? - fltmgr.sys - General filter allocations",
            "FMfn - fltmgr.sys - Name cache",
            "EtwB - nt!etw - Trace buffers",
            "Etwb - nt!etw - Provider tracking",
            "File - <unknown> - File objects",
            "ATmp - Mount-point buffer",
            "Test- driver.sys - Compact separator",
            "Allocation tags run through a documented range",
            "\u001A",
        ], "fixture");

        Assert.Null(catalog.Problem);
        Assert.Equal("Name cache", catalog.Find("FMfn").Purpose);
        Assert.False(catalog.Find("FMfn").IsPattern);
        Assert.Equal("Trace buffers", catalog.Find("EtwB").Purpose);
        Assert.Equal("Provider tracking", catalog.Find("Etwb").Purpose);
        Assert.Equal("Not documented", catalog.Find("etwb").Purpose);
        Assert.Equal("Unknown", catalog.Find("File").Binary);
        Assert.Equal("File objects", catalog.Find("File").Purpose);
        Assert.Equal("Mount-point buffer", catalog.Find("ATmp").Purpose);
        Assert.Equal("Compact separator", catalog.Find("Test").Purpose);
    }

    [Fact]
    public void MostSpecificWildcardWinsWithoutPromotingItToExactOwnership()
    {
        var catalog = PoolTagCatalog.Parse(
        [
            "F* - broad.sys - Broad family",
            "FM?? - filter.sys - Filter family",
            "FM?z - narrow.sys - Narrow family",
        ], "fixture");

        var match = catalog.Find("FMaz");
        Assert.Equal("narrow.sys", match.Binary);
        Assert.True(match.IsPattern);
        Assert.Contains("Wildcard", match.Details);
        Assert.Contains("not a traced allocation owner", match.Details);
        Assert.Equal("filter.sys", catalog.Find("FMxy").Binary);
    }

    [Fact]
    public void DuplicateTagsRetainAllPossibleBinaryPurposePairs()
    {
        var catalog = PoolTagCatalog.Parse(
        [
            "Dup1 - one.sys - Connection objects",
            "Dup1 - two.sys - Packet buffers",
            "Dup1 - one.sys - Connection objects",
        ], "fixture");

        var match = catalog.Find("Dup1");
        Assert.True(match.IsAmbiguous);
        Assert.Equal("one.sys; two.sys", match.Binary);
        Assert.Equal("one.sys: Connection objects; two.sys: Packet buffers", match.Purpose);
        Assert.Contains("Multiple catalog mappings", match.Details);
    }

    [Fact]
    public void PaddedTagsAndDescriptionsWithSeparatorsRemainIntact()
    {
        var catalog = PoolTagCatalog.Parse(
        [
            "Ab   - driver.sys - Buffers - worker queue",
            "A?   - generic.sys - Two-character tags",
        ], "fixture");

        Assert.Equal("Buffers - worker queue", catalog.Find("Ab").Purpose);
        Assert.Equal("generic.sys", catalog.Find("Ac").Binary);
        Assert.Equal("Unknown", catalog.Find("Acd").Binary);
    }

    [Fact]
    public void MissingOrMalformedCatalogIsExplicitWhileUnknownTagsRemainUnknown()
    {
        var missing = PoolTagCatalog.Load([Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "pooltag.txt")]);
        Assert.NotNull(missing.Problem);
        Assert.Equal("Unknown", missing.Find("Test").Binary);
        var malformed = PoolTagCatalog.Parse(["TOO_LONG - driver.sys - Invalid tag", "Good - valid.sys - Valid purpose"], "fixture");
        Assert.Contains("1 line", malformed.Problem);
        Assert.Equal("Valid purpose", malformed.Find("Good").Purpose);
        Assert.NotNull(PoolTagCatalog.Parse([], "empty").Problem);
    }

    [Theory]
    [InlineData("mfn")]
    [InlineData("FILTER.SYS")]
    [InlineData("name cache")]
    public void SearchIncludesDocumentedBinaryAndPurpose(string query)
    {
        var catalog = PoolTagCatalog.Parse(["FMfn - filter.sys - File name cache"], "fixture");
        var row = new PoolTagRow("FMfn", 4096, 1024, 2) { Definition = catalog.Find("FMfn") };

        Assert.True(row.Matches(query));
        Assert.False(row.Matches("no matching entry"));
    }
}
