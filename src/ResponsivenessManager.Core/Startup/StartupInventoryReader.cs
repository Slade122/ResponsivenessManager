using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace ResponsivenessManager.Core.Startup;

public static class StartupInventoryReader
{
    private const int MaximumEntries = 5000;
    private const uint UnavailableFileFlags = 0x441400;

    public static StartupInventorySnapshot Read()
    {
        var entries = new List<StartupEntry>();
        var warnings = new List<string>();
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User?.Value;
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        foreach (var view in hive == RegistryHive.CurrentUser
            ? new[] { RegistryView.Registry64 }
            : new[] { RegistryView.Registry64, RegistryView.Registry32 })
        foreach (var key in new[] { "Run", "RunOnce" })
            ReadRegistry(hive, view, key, hive == RegistryHive.CurrentUser ? sid : null, entries, warnings);
        ReadFolder(Environment.SpecialFolder.Startup, "User Startup folder", sid, entries, warnings);
        ReadFolder(Environment.SpecialFolder.CommonStartup, "Common Startup folder", null, entries, warnings);
        ReadTasks(entries, warnings, sid, identity.Name);
        StartupExtendedInventory.ReadServices(entries, warnings, MaximumEntries);
        StartupExtendedInventory.ReadPackages(entries, warnings, sid, MaximumEntries);
        warnings.Insert(0, "Inventory: Run/RunOnce, Startup folders, boot/sign-in tasks, automatic services and packaged declarations.\nOther entry points and user-enabled states are unverified; configuration is not execution.");
        return new(entries.ToArray(), warnings.ToArray(), DateTime.UtcNow);
    }

    private static void ReadRegistry(RegistryHive hive, RegistryView view, string keyName, string? sid,
        List<StartupEntry> entries, List<string> warnings)
    {
        var location = $@"Software\Microsoft\Windows\CurrentVersion\{keyName}";
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey(location, writable: false);
            if (key is null) return;
            foreach (var name in key.GetValueNames())
            {
                if (entries.Count >= MaximumEntries) { warnings.Add("Startup inventory entry limit reached."); return; }
                if (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string command) continue;
                var parsed = StartupAttribution.ParseCommand(Environment.ExpandEnvironmentVariables(command));
                entries.Add(new()
                {
                    Id = $"registry:{hive}:{view}:{keyName}:{name}",
                    Name = name,
                    Source = $"{(hive == RegistryHive.CurrentUser ? "User" : "Machine")} {keyName}" +
                        (view == RegistryView.Registry32 ? " (32-bit)" : ""),
                    Command = command,
                    Executable = StartupAttribution.NormalizePath(parsed.Executable),
                    Arguments = parsed.Arguments,
                    UserSid = sid,
                    Trigger = "Sign-in",
                    Details = $@"{hive}\{location}\{name} ({view}). Enabled state is not exposed here; StartupApproved private data is not decoded.",
                });
            }
        }
        catch (Exception exception) when (exception is UnauthorizedAccessException or SecurityException or IOException)
        {
            warnings.Add($"{hive} {view} {keyName}: {exception.Message}");
        }
    }

    private static void ReadFolder(Environment.SpecialFolder folder, string source, string? sid,
        List<StartupEntry> entries, List<string> warnings)
    {
        var path = Environment.GetFolderPath(folder);
        if (path.Length == 0) { warnings.Add($"{source}: no known-folder path."); return; }
        try
        {
            if (!CanReadFile(File.GetAttributes(path)))
            {
                warnings.Add($"{source}: offline, recall, or reparse folder was not opened.");
                return;
            }
            foreach (var file in Directory.EnumerateFiles(path))
            {
                if (entries.Count >= MaximumEntries) { warnings.Add("Startup inventory entry limit reached."); return; }
                if (Path.GetFileName(file).Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                var entry = new StartupEntry
                {
                    Id = $"folder:{file}", Name = Path.GetFileNameWithoutExtension(file), Source = source,
                    Command = file, UserSid = sid, Trigger = "Sign-in",
                    Details = "Folder entry. Enabled state is unknown. Link targets are not opened or resolved.",
                };
                try
                {
                    if (!CanReadFile(File.GetAttributes(file)))
                        entry = entry with { Details = "Offline, recall, or reparse entry was not read. Target and enabled state are unavailable." };
                    else if (Path.GetExtension(file).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                        entry = ReadShortcut(file, entry);
                    else if (Path.GetExtension(file).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                             Path.GetExtension(file).Equals(".com", StringComparison.OrdinalIgnoreCase))
                        entry = entry with { Executable = file, Arguments = "" };
                }
                catch (Exception exception) when (exception is COMException or UnauthorizedAccessException or IOException)
                {
                    entry = entry with { Details = $"Entry could not be read: {exception.Message}" };
                    warnings.Add($"{source} / {entry.Name}: {exception.Message}");
                }
                entries.Add(entry);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"{source}: {exception.Message}");
        }
    }

    private static StartupEntry ReadShortcut(string file, StartupEntry entry)
    {
        var instance = Activator.CreateInstance(Type.GetTypeFromCLSID(new("00021401-0000-0000-C000-000000000046"), throwOnError: true)!)
            ?? throw new COMException("Shell link reader could not be created.");
        try
        {
            ((IPersistFile)instance).Load(file, 0);
            var link = (IShellLink)instance;
            var target = new StringBuilder(32768);
            var arguments = new StringBuilder(32768);
            var working = new StringBuilder(32768);
            link.GetPath(target, target.Capacity, 0, 4);
            link.GetArguments(arguments, arguments.Capacity);
            link.GetWorkingDirectory(working, working.Capacity);
            return entry with
            {
                Command = $"\"{target}\" {arguments}".TrimEnd(),
                Executable = StartupAttribution.NormalizePath(target.ToString()),
                Arguments = arguments.ToString(), WorkingDirectory = working.ToString(),
            };
        }
        finally { Marshal.FinalReleaseComObject(instance); }
    }

    private static void ReadTasks(List<StartupEntry> entries, List<string> warnings, string? currentSid, string currentName)
    {
        object? service = null;
        var timer = Stopwatch.StartNew();
        try
        {
            service = Activator.CreateInstance(Type.GetTypeFromCLSID(new("0F87369F-A4E5-4CFC-BD3E-73E6154572DD"), true)!)
                ?? throw new COMException("Task Scheduler could not be opened.");
            dynamic scheduler = service;
            scheduler.Connect();
            object root = scheduler.GetFolder("\\");
            try { ReadTaskFolder(root, entries, warnings, currentSid, currentName, timer, 0); }
            finally { Marshal.FinalReleaseComObject(root); }
        }
        catch (Exception exception) when (exception is COMException or UnauthorizedAccessException)
        {
            warnings.Add($"Task Scheduler: {exception.Message}");
        }
        finally { if (service is not null) Marshal.FinalReleaseComObject(service); }
    }

    private static void ReadTaskFolder(object instance, List<StartupEntry> entries, List<string> warnings,
        string? currentSid, string currentName, Stopwatch timer, int depth)
    {
        if (depth > 32 || timer.Elapsed > TimeSpan.FromSeconds(5) || entries.Count >= MaximumEntries)
        {
            if (!warnings.Contains("Task inventory limit reached; results are partial."))
                warnings.Add("Task inventory limit reached; results are partial.");
            return;
        }
        dynamic folder = instance;
        object tasks = folder.GetTasks(1);
        try
        {
            dynamic collection = tasks;
            for (var index = 1; index <= (int)collection.Count; index++)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(5) || entries.Count >= MaximumEntries)
                {
                    warnings.Add("Task inventory limit reached; results are partial.");
                    return;
                }
                object task = collection.Item(index);
                try { ReadTask(task, entries, currentSid, currentName); }
                catch (COMException exception) { warnings.Add($"A scheduled task was unavailable: {exception.Message}"); }
                finally { Marshal.FinalReleaseComObject(task); }
            }
        }
        finally { Marshal.FinalReleaseComObject(tasks); }
        object folders = folder.GetFolders(0);
        try
        {
            dynamic collection = folders;
            for (var index = 1; index <= (int)collection.Count; index++)
            {
                if (timer.Elapsed > TimeSpan.FromSeconds(5) || entries.Count >= MaximumEntries)
                {
                    if (!warnings.Contains("Task inventory limit reached; results are partial."))
                        warnings.Add("Task inventory limit reached; results are partial.");
                    return;
                }
                object child = collection.Item(index);
                try { ReadTaskFolder(child, entries, warnings, currentSid, currentName, timer, depth + 1); }
                catch (COMException exception) { warnings.Add($"A task folder was unavailable: {exception.Message}"); }
                finally { Marshal.FinalReleaseComObject(child); }
            }
        }
        finally { Marshal.FinalReleaseComObject(folders); }
    }

    private static void ReadTask(dynamic task, List<StartupEntry> entries, string? currentSid, string currentName)
    {
        object definitionObject = task.Definition;
        try
        {
            dynamic definition = definitionObject;
            object triggersObject = definition.Triggers;
            var triggers = new List<string>();
            try
            {
                dynamic collection = triggersObject;
                for (var index = 1; index <= (int)collection.Count; index++)
                {
                    object triggerObject = collection.Item(index);
                    try
                    {
                        dynamic trigger = triggerObject;
                        var type = (int)trigger.Type;
                        if (type is not (8 or 9) || !(bool)trigger.Enabled) continue;
                        var triggerUser = type == 9 ? (string)trigger.UserId : "";
                        if (!string.IsNullOrEmpty(triggerUser) && !IsCurrentUser(triggerUser, currentSid, currentName)) continue;
                        triggers.Add((type == 8 ? "Boot" : "Sign-in") + Delay((string)trigger.Delay));
                    }
                    finally { Marshal.FinalReleaseComObject(triggerObject); }
                }
            }
            finally { Marshal.FinalReleaseComObject(triggersObject); }
            if (triggers.Count == 0) return;
            object principalObject = definition.Principal;
            string? sid;
            try
            {
                dynamic principal = principalObject;
                var user = (string)principal.UserId;
                sid = IsCurrentUser(user, currentSid, currentName) ? currentSid :
                    user?.ToUpperInvariant() switch
                    {
                        "SYSTEM" or "NT AUTHORITY\\SYSTEM" or "S-1-5-18" => "S-1-5-18",
                        "LOCAL SERVICE" or "NT AUTHORITY\\LOCAL SERVICE" or "S-1-5-19" => "S-1-5-19",
                        "NETWORK SERVICE" or "NT AUTHORITY\\NETWORK SERVICE" or "S-1-5-20" => "S-1-5-20",
                        _ => user?.StartsWith("S-1-", StringComparison.Ordinal) == true ? user : null,
                    };
            }
            finally { Marshal.FinalReleaseComObject(principalObject); }
            object actionsObject = definition.Actions;
            try
            {
                dynamic collection = actionsObject;
                for (var index = 1; index <= (int)collection.Count && entries.Count < MaximumEntries; index++)
                {
                    object actionObject = collection.Item(index);
                    try
                    {
                        dynamic action = actionObject;
                        var executable = (int)action.Type == 0 ? (string)action.Path : null;
                        var arguments = (int)action.Type == 0 ? (string)action.Arguments : "";
                        entries.Add(new()
                        {
                            Id = $"task:{(string)task.Path}:{index}", Name = (string)task.Name, Source = "Scheduled task",
                            Command = executable is null ? "Non-executable task action" : $"\"{executable}\" {arguments}".TrimEnd(),
                            Executable = StartupAttribution.NormalizePath(executable), Arguments = arguments,
                            WorkingDirectory = (int)action.Type == 0 ? (string)action.WorkingDirectory : null,
                            Enabled = (bool)task.Enabled, UserSid = sid, Trigger = string.Join(", ", triggers),
                            Details = $"Task: {(string)task.Path}. Only enabled boot/sign-in triggers are listed; conditional execution is not guaranteed.",
                        });
                    }
                    finally { Marshal.FinalReleaseComObject(actionObject); }
                }
            }
            finally { Marshal.FinalReleaseComObject(actionsObject); }
        }
        finally { Marshal.FinalReleaseComObject(definitionObject); }
    }

    private static bool IsCurrentUser(string? user, string? sid, string name) =>
        !string.IsNullOrEmpty(user) && (user.Equals(sid, StringComparison.OrdinalIgnoreCase) || user.Equals(name, StringComparison.OrdinalIgnoreCase));
    private static string Delay(string value) => string.IsNullOrEmpty(value) || value == "PT0S" ? "" : $" (delay {value})";
    internal static bool CanReadFile(FileAttributes attributes) => ((uint)attributes & UnavailableFileFlags) == 0;

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int maximum, nint findData, uint flags);
        void GetIDList(out nint item);
        void SetIDList(nint item);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int maximum);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int maximum);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string path);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int maximum);
    }
}
