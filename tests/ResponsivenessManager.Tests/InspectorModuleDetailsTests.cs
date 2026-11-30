using System.Diagnostics;
using ResponsivenessManager.Core.Recording;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Tests;

public sealed class InspectorModuleDetailsTests
{
    [Fact]
    public void ReadsLoadedModuleMetadataAndRejectsChangedIdentity()
    {
        using var process = Process.GetCurrentProcess();
        var identity = new ProcessIdentity(process.Id, process.StartTime.ToFileTime(), process.ProcessName);
        var modules = ProcessInspector.Collect(identity, "Modules", null, null, CancellationToken.None);
        var module = Assert.Single(modules.Rows, row => string.Equals(row.Field(1), process.MainModule!.FileName, StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(module.Field(4));
        var details = InspectorModuleDetails.Inspect(identity, module, CancellationToken.None);
        Assert.Contains(details.Rows, row => row.Item == "File version");
        Assert.Contains(details.Rows, row => row.Item == "Signature");
        Assert.Contains("offline", details.Status);
        var stale = InspectorModuleDetails.Inspect(identity with { CreateTime = identity.CreateTime + 1 }, module, CancellationToken.None);
        Assert.Empty(stale.Rows);
    }

    [Fact]
    public void MemoryMapClassifiesKindsAndMatchesWorkingSet()
    {
        using var process = Process.GetCurrentProcess();
        var identity = new ProcessIdentity(process.Id, process.StartTime.ToFileTime(), process.ProcessName);
        var result = ProcessInspector.Collect(identity, "Memory", null, null, CancellationToken.None);
        var kinds = result.Rows.Select(row => row.Field(3)).ToHashSet();
        Assert.Contains("Image", kinds);
        Assert.Contains("Heap", kinds);
        Assert.Contains("Stack", kinds);
        var total = Assert.Single(result.MemoryTypes, type => type.Type == "Total");
        Assert.Equal(result.MemoryTypes.Where(type => type.Type != "Total").Sum(type => type.WorkingSet), total.WorkingSet);
        process.Refresh();
        Assert.InRange(total.WorkingSet, process.WorkingSet64 / 2, process.WorkingSet64 * 2);
        Assert.Equal(total.WorkingSet, total.PrivateWorkingSet + total.ShareableWorkingSet);
    }

    [Fact]
    public void VerifiesCatalogSignedWindowsBinary()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe");
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.StartsWith("Trusted catalog", InspectorCatalogSignature.Verify(path, file, CancellationToken.None));
    }

    [Fact]
    public void EmbeddedSignatureDistinguishesSignedAndUnsignedFiles()
    {
        var signed = Path.Combine(AppContext.BaseDirectory, "testhost.exe");
        using var signedFile = File.Open(signed, FileMode.Open, FileAccess.Read, FileShare.Read);
        Assert.Equal("Trusted (offline)", InspectorModuleDetails.VerifyEmbeddedSignature(signed, signedFile.SafeFileHandle.DangerousGetHandle()));
        using var unsignedFile = new FileStream(Path.GetTempFileName(), FileMode.Open, FileAccess.ReadWrite, FileShare.Read,
            4096, FileOptions.DeleteOnClose);
        unsignedFile.WriteByte(42);
        unsignedFile.Flush();
        Assert.StartsWith("Not verified", InspectorModuleDetails.VerifyEmbeddedSignature(unsignedFile.Name, unsignedFile.SafeFileHandle.DangerousGetHandle()));
    }

    [Fact]
    public void RefusesRemoteModulePaths()
    {
        using var process = Process.GetCurrentProcess();
        var identity = new ProcessIdentity(process.Id, process.StartTime.ToFileTime(), process.ProcessName);
        var module = new InspectorEntry("Module", "remote", "") { Fields = ["remote", @"\\host\share\remote.dll", "0x1000"] };
        var result = InspectorModuleDetails.Inspect(identity, module, CancellationToken.None);
        Assert.Empty(result.Rows);
        Assert.Contains("remote", result.Status);
    }
}
