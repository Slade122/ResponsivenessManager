namespace ResponsivenessManager.Core.Startup;

internal static class StartupObservationTasks
{
    internal static string Name(StartupRecordingManifest manifest, string kind) => $"ResponsivenessManager.StartupObserver.{manifest.Id}.{kind}";
    internal static string Description(StartupRecordingManifest manifest) => $"ResponsivenessManager startup observations; Owner={manifest.OwnerSid}; Id={manifest.Id}";

    internal static void Prepare(string applicationDirectory, string directory)
    {
        foreach (var name in new[] { "ResponsivenessManager.StartupWorker.exe", "ResponsivenessManager.StartupWorker.dll",
            "ResponsivenessManager.StartupWorker.deps.json", "ResponsivenessManager.StartupWorker.runtimeconfig.json" })
        {
            var source = Path.Combine(applicationDirectory, name);
            if (!File.Exists(source) || !StartupInventoryReader.CanReadFile(File.GetAttributes(source)))
                throw new IOException($"The startup observation helper is unavailable: {name}");
            File.Copy(source, Path.Combine(directory, name), overwrite: false);
        }
    }

    internal static void Register(StartupRecordingManifest manifest, string directory)
    {
        foreach (var kind in new[] { "memory", "usability" })
            StartupRecordingPlatform.RegisterObservationTask(Name(manifest, kind), Description(manifest), directory,
                manifest.OwnerSid, kind);
    }

    internal static void Cleanup(StartupRecordingManifest manifest, string directory)
    {
        if (!manifest.ObservationHelpers) return;
        File.WriteAllText(Path.Combine(directory, "observation-stop"), manifest.Id);
        foreach (var kind in new[] { "memory", "usability" })
            StartupRecordingPlatform.StopAndDeleteObservationTask(Name(manifest, kind), Description(manifest));
    }
}
