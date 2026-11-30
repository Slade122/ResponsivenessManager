namespace ResponsivenessManager.Core.Updates;

/// <summary>Created and verified before any archive, stage, plan, helper, or diagnostic file is written.</summary>
public sealed class ProtectedUpdateWorkspace : IDisposable
{
    private readonly UpdatePathGuard rootGuard;
    private readonly UpdatePathGuard jobGuard;
    private UpdatePathGuard? sealedGuard;
    public string DirectoryPath { get; }
    public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ResponsivenessManager.UpdateJobs");

    public static ProtectedUpdateWorkspace CreateDefault()
    {
        using var anchor = UpdatePathGuard.LockAnchor(Path.GetDirectoryName(DefaultRoot)!);
        return Create(DefaultRoot);
    }

    private ProtectedUpdateWorkspace(UpdatePathGuard root, UpdatePathGuard job, string directory)
    {
        rootGuard = root;
        jobGuard = job;
        DirectoryPath = directory;
    }

    public static ProtectedUpdateWorkspace Create(string root)
    {
        UpdatePathGuard rootLease;
        try { rootLease = UpdatePathGuard.CreateDirectory(root); }
        catch (System.ComponentModel.Win32Exception exception) when (exception.NativeErrorCode == 183)
        {
            rootLease = UpdatePathGuard.LockBoundary(root); // Never adopt writable, wrongly-owned, inherited or linked roots.
        }
        try
        {
            var path = Path.Combine(root, Guid.NewGuid().ToString("N"));
            return new ProtectedUpdateWorkspace(rootLease, UpdatePathGuard.CreateDirectory(path), path);
        }
        catch { rootLease.Dispose(); throw; }
    }

    public void Seal() => sealedGuard = UpdatePathGuard.LockTree(DirectoryPath, true);

    public void Dispose()
    {
        sealedGuard?.Dispose();
        jobGuard.Dispose();
        rootGuard.Dispose();
    }
}
