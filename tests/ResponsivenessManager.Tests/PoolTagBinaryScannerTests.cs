using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class PoolTagBinaryScannerTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "ResponsivenessManager-pool-tags-" + Guid.NewGuid().ToString("N"));
    private string CachePath => Path.Combine(directory, "cache.json");

    [Fact]
    public void StreamingFindsExactTagBytesAcrossBlocksAndHashesEachByteOnce()
    {
        var bytes = new byte[1024 * 1024 + 20];
        Encoding.ASCII.GetBytes("Abcd").CopyTo(bytes, 1024 * 1024 - 2);
        Encoding.ASCII.GetBytes("dcbaXy  ").CopyTo(bytes, 1024 * 1024 + 6);
        var lookup = new[] { "Abcd", "abcd", "Xy" }.ToDictionary(
            tag => BinaryPrimitives.ReadUInt32LittleEndian(Encoding.ASCII.GetBytes(tag.PadRight(4))), tag => tag);

        var result = PoolTagBinaryScanner.ScanBytes(new MemoryStream(bytes), lookup, CancellationToken.None);

        Assert.Equal(["Abcd", "Xy"], result.Tags);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)), result.Hash);
    }

    [Fact]
    public void PersistentCacheRestoresCandidatesAndAvoidsReadingUnchangedImages()
    {
        var binary = Image("one.dll", "Z9qA");
        var scanner = new PoolTagBinaryScanner(CachePath);
        var first = scanner.Scan([binary], ["Z9qA"]);
        Assert.Equal(1, first.Scanned);
        Assert.Null(first.SaveError);
        Assert.False(Assert.Single(scanner.Find("Z9qA")).Cached);

        var reloaded = new PoolTagBinaryScanner(CachePath);
        Assert.True(Assert.Single(reloaded.Find("Z9qA")).Cached);
        Assert.Empty(reloaded.Find("z9qa"));
        var second = reloaded.Scan([binary], ["Z9qA"]);
        Assert.Equal(0, second.Scanned);
        Assert.Equal(1, second.Reused);
        Assert.True(Assert.Single(reloaded.Find("Z9qA")).Cached);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(binary))), reloaded.Find("Z9qA")[0].Sha256);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ChangedImagesAreInvalidatedAndTheirNewContentIsScanned(bool changeLength)
    {
        var binary = Image("changed.dll", "Z9qA");
        var scanner = new PoolTagBinaryScanner(CachePath);
        scanner.Scan([binary], ["Z9qA", "Z9qB"]);
        var hash = scanner.Find("Z9qA")[0].Sha256;
        var previousWrite = File.GetLastWriteTimeUtc(binary);
        using (var stream = File.Open(binary, FileMode.Open))
        {
            stream.Seek(changeLength ? 0 : -4, SeekOrigin.End);
            stream.Write(Encoding.ASCII.GetBytes("Z9qB"));
        }
        File.SetLastWriteTimeUtc(binary, previousWrite.AddSeconds(2));

        var reloaded = new PoolTagBinaryScanner(CachePath);
        Assert.Empty(reloaded.Find("Z9qA"));
        Assert.Equal(1, reloaded.InvalidatedFiles);
        Assert.NotNull(reloaded.Problem);
        Assert.Equal(1, reloaded.Scan([binary], ["Z9qA", "Z9qB"]).Scanned);
        Assert.Single(reloaded.Find("Z9qB"));
        Assert.NotEqual(hash, reloaded.Find("Z9qB")[0].Sha256);
    }

    [Fact]
    public void NewlyObservedTagsCannotReusePreviouslyNegativeResults()
    {
        var binary = Image("more-tags.dll", "Z9qAZ9qB");
        var scanner = new PoolTagBinaryScanner(CachePath);
        scanner.Scan([binary], ["Z9qA"]);
        var reloaded = new PoolTagBinaryScanner(CachePath);
        Assert.Empty(reloaded.Find("Z9qB"));
        Assert.Equal(1, reloaded.Scan([binary], ["Z9qA", "Z9qB"]).Scanned);
        Assert.Single(reloaded.Find("Z9qB"));
    }

    [Fact]
    public void InvalidImagesAreReportedWithoutDiscardingValidMatches()
    {
        var binary = Image("valid.dll", "Z9qA");
        var invalid = Path.Combine(directory, "invalid.dll");
        File.WriteAllText(invalid, "Not a PE image");
        var scanner = new PoolTagBinaryScanner(CachePath);
        var result = scanner.Scan([invalid, binary], ["Z9qA"]);
        Assert.Equal(1, result.Scanned);
        Assert.Equal(1, result.Skipped);
        Assert.Contains("invalid.dll", Assert.Single(result.Errors));
        Assert.Single(scanner.Find("Z9qA"));
    }

    [Fact]
    public void MissingAndOfflineBinariesCannotSupplyCachedCandidatesOrBeScanned()
    {
        var deleted = Image("deleted.dll", "Z9qA");
        var offline = Image("offline.dll", "Z9qB");
        new PoolTagBinaryScanner(CachePath).Scan([deleted, offline], ["Z9qA", "Z9qB"]);
        File.Delete(deleted);
        File.SetAttributes(offline, FileAttributes.Offline);
        try
        {
            var reloaded = new PoolTagBinaryScanner(CachePath);
            Assert.Empty(reloaded.Find("Z9qA"));
            Assert.Empty(reloaded.Find("Z9qB"));
            Assert.Equal(2, reloaded.InvalidatedFiles);
            var error = Assert.Throws<IOException>(() => reloaded.Scan([deleted, offline], ["Z9qA", "Z9qB"]));
            Assert.Contains("hydration is disabled", error.Message);
        }
        finally { File.SetAttributes(offline, FileAttributes.Normal); }
    }

    [Theory]
    [InlineData("{")]
    [InlineData("{\"Version\":99,\"Files\":[],\"SearchedTags\":[]}")]
    [InlineData("{\"Version\":1,\"Files\":[null],\"SearchedTags\":[]}")]
    public void CorruptOrUnsupportedCacheIsExplicitAndCanBeRebuilt(string contents)
    {
        var binary = Image("repair.dll", "Z9qA");
        File.WriteAllText(CachePath, contents);
        var scanner = new PoolTagBinaryScanner(CachePath);
        Assert.NotNull(scanner.Problem);
        Assert.Empty(scanner.Find("Z9qA"));
        Assert.Null(scanner.Scan([binary], ["Z9qA"]).SaveError);
        Assert.Null(scanner.Problem);
        Assert.Single(new PoolTagBinaryScanner(CachePath).Find("Z9qA"));
    }

    [Fact]
    public void CancellationKeepsThePreviousCacheAndCandidates()
    {
        var first = Image("first.dll", "Z9qAZ9qB");
        var second = Image("second.dll", "Z9qB");
        var scanner = new PoolTagBinaryScanner(CachePath);
        scanner.Scan([first], ["Z9qA"]);
        var saved = File.ReadAllBytes(CachePath);
        using var cancellation = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => scanner.Scan([first, second], ["Z9qA", "Z9qB"],
            new CancellingProgress(cancellation), cancellation.Token));
        Assert.Equal(saved, File.ReadAllBytes(CachePath));
        Assert.Empty(scanner.Find("Z9qB"));
        Assert.Single(scanner.Find("Z9qA"));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public void SaveFailureIsExplicitWithoutDiscardingTheScan()
    {
        var binary = Image("save-error.dll", "Z9qA");
        Directory.CreateDirectory(CachePath);
        var scanner = new PoolTagBinaryScanner(CachePath);
        var result = scanner.Scan([binary], ["Z9qA"]);
        Assert.NotNull(result.SaveError);
        Assert.NotNull(scanner.Problem);
        Assert.Single(scanner.Find("Z9qA"));
        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    [Fact]
    public void CandidatesAreSearchableWithoutOverridingCatalogOwnersOrInventingPurposes()
    {
        var row = new PoolTagRow("Z9qA", 4096, 0, 1)
        {
            BinaryCandidates = [new(@"C:\Windows\candidate.sys", new string('A', 64), true)],
        };
        Assert.Equal("Possible: candidate.sys", row.BinaryDisplay);
        Assert.True(row.Matches("CANDIDATE.SYS"));
        Assert.Contains("not proof", row.Details);
        Assert.Null(row.Definition);
        var documented = row with { Definition = PoolTagCatalog.Parse(["Z9qA - known.sys - Documented objects"], "fixture").Find("Z9qA") };
        Assert.Equal("known.sys", documented.BinaryDisplay);
        Assert.Equal("known.sys | Possible: candidate.sys", documented.BinaryDisplayForQuery("CANDIDATE.SYS"));
        Assert.Equal("Documented objects", documented.Definition.Purpose);
        Assert.True(documented.Matches("candidate.sys"));
    }

    [Fact]
    public void SearchPrioritizesItsMatchingCandidateInDisplayAndBoundedHelp()
    {
        var row = new PoolTagRow("Z9qA", 4096, 0, 1)
        {
            BinaryCandidates = Enumerable.Range(0, 20)
                .Select(index => new PoolTagBinaryMatch($@"C:\Windows\candidate{index:00}.sys", new string('A', 64), true)).ToArray(),
        };
        Assert.Equal("Possible: candidate19.sys", row.BinaryDisplayForQuery("candidate19"));
        Assert.Contains("candidate19.sys", row.DetailsForQuery("candidate19"));
        Assert.Contains("more matches", row.DetailsForQuery("candidate19"));
    }

    private string Image(string name, string suffix)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.Copy(typeof(PoolTagBinaryScanner).Assembly.Location, path);
        using var stream = File.Open(path, FileMode.Append);
        stream.Write(Encoding.ASCII.GetBytes(suffix));
        return path;
    }

    public void Dispose()
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private sealed class CancellingProgress(CancellationTokenSource cancellation) : IProgress<PoolTagBinaryProgress>
    {
        public void Report(PoolTagBinaryProgress value) => cancellation.Cancel();
    }
}
