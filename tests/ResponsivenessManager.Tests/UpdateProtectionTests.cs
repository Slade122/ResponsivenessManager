using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using ResponsivenessManager.Core.Updates;

namespace ResponsivenessManager.Tests;

/// <summary>Elevated Windows tests, confined to new disposable fixtures. No production updater directories are used.</summary>
public sealed class UpdateProtectionTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "RM-protection-test-" + Guid.NewGuid().ToString("N"));
    private readonly string protectedRoot = Path.Combine(Path.GetPathRoot(Path.GetTempPath())!, "RM-protection-fixture-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> guards = [];

    public UpdateProtectionTests()
    {
        Directory.CreateDirectory(scratch);
        NativeMedium.SetMediumLabel(scratch);
        guards.Add(UpdatePathGuard.CreateDirectory(protectedRoot));
    }

    public void Dispose()
    {
        foreach (var guard in guards.AsEnumerable().Reverse()) guard.Dispose();
        Directory.Delete(protectedRoot, true);
        Directory.Delete(scratch, true);
    }

    private ProtectedUpdateWorkspace Workspace()
    {
        var workspace = ProtectedUpdateWorkspace.Create(Path.Combine(protectedRoot, "jobs"));
        guards.Add(workspace);
        return workspace;
    }

    [Fact]
    public void WritablePrecreatedRootIsRejectedBeforeArtifactsExist()
    {
        var untrusted = Path.Combine(scratch, "precreated");
        Directory.CreateDirectory(untrusted);
        Assert.ThrowsAny<IOException>(() => ProtectedUpdateWorkspace.Create(untrusted));
        Assert.Empty(Directory.GetFileSystemEntries(untrusted));
    }

    [Fact]
    public void InheritedUserWritePermissionsAreRejected()
    {
        var directory = Path.Combine(protectedRoot, "inherited");
        Directory.CreateDirectory(directory);
        var security = new DirectoryInfo(directory).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.Write,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(security);
        Directory.CreateDirectory(Path.Combine(directory, "child"));
        Assert.ThrowsAny<IOException>(() => UpdatePathGuard.LockTree(directory, true));
    }

    [Fact]
    public void InheritingBoundaryIsRejectedEvenWhenItsCurrentAclIsAdministratorOnly()
    {
        var directory = Path.Combine(protectedRoot, "inherited-boundary");
        Directory.CreateDirectory(directory);
        Assert.ThrowsAny<IOException>(() => UpdatePathGuard.LockBoundary(directory));
    }

    [Fact]
    public void UserOwnedAncestorCannotAnchorAnElevatedInstallation()
    {
        var target = Path.Combine(scratch, "protected-child");
        using var guard = UpdatePathGuard.CreateDirectory(target);
        Assert.ThrowsAny<IOException>(() => UpdatePathGuard.LockInstallation(target));
    }

    [Fact]
    public void LinkedRootAndLinkedAncestorAreRejectedWithoutTouchingVictim()
    {
        var victim = Path.Combine(protectedRoot, "victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "sentinel"), "unchanged");
        var link = Path.Combine(protectedRoot, "link");
        Directory.CreateSymbolicLink(link, victim);
        Assert.ThrowsAny<IOException>(() => ProtectedUpdateWorkspace.Create(link));
        Assert.ThrowsAny<IOException>(() => UpdatePathGuard.LockPath(Path.Combine(link, "sentinel"), true, true));
        Assert.Equal("unchanged", File.ReadAllText(Path.Combine(victim, "sentinel")));
    }

    [Fact]
    public void PinnedAncestorsAndSealedArtifactsCannotBeSwappedEvenByTheTestAdministrator()
    {
        var workspace = Workspace();
        var plan = Path.Combine(workspace.DirectoryPath, "plan.json");
        File.WriteAllText(plan, "trusted");
        workspace.Seal();
        Assert.ThrowsAny<IOException>(() => Directory.Move(protectedRoot, protectedRoot + "-swapped"));
        Assert.ThrowsAny<IOException>(() => File.Move(plan, plan + ".old"));
        Assert.ThrowsAny<IOException>(() => File.WriteAllText(plan, "tampered"));
        Assert.Equal("trusted", File.ReadAllText(plan));
    }

    [Fact]
    public void SealRejectsWritablePlanInsteadOfTrustingItsHashes()
    {
        var workspace = Workspace();
        var plan = Path.Combine(workspace.DirectoryPath, "plan.json");
        File.WriteAllText(plan, """{"Files":[{"Hash":"attacker-controlled"}]}""");
        var security = new FileInfo(plan).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(plan).SetAccessControl(security);
        Assert.ThrowsAny<IOException>(() => workspace.Seal());
    }

    [Fact]
    public void MissingHighIntegrityLabelIsRejected()
    {
        var ordinary = Path.Combine(protectedRoot, "ordinary");
        Directory.CreateDirectory(ordinary);
        // A medium label is assigned through the native API only on this newly created fixture.
        NativeMedium.SetMediumLabel(ordinary);
        Assert.ThrowsAny<IOException>(() => UpdatePathGuard.LockPath(ordinary, true, true));
    }

    [Fact]
    public async Task RealMediumIntegrityProcessCannotCreateOrTamperWithJobInputs()
    {
        var workspace = Workspace(); // Protection exists before ZIP/stage/plan/script creation.
        await ProbeDenied(workspace.DirectoryPath, beforeCreation: true);
        var stage = Path.Combine(workspace.DirectoryPath, "stage");
        Directory.CreateDirectory(stage);
        Directory.CreateDirectory(Path.Combine(workspace.DirectoryPath, "backup"));
        foreach (var path in new[] { "release.zip", "plan.json", "install.ps1", "recover.ps1", "transaction.json", "backup/payload.dll", "stage/payload.dll" })
            File.WriteAllText(Path.Combine(workspace.DirectoryPath, path), "trusted");
        using (var verifiedInheritance = UpdatePathGuard.LockTree(workspace.DirectoryPath, true)) { }
        await ProbeDenied(workspace.DirectoryPath, beforeCreation: false);
        // ACL + integrity protection persists after the parent releases its file/directory leases.
        workspace.Dispose();
        await ProbeDenied(workspace.DirectoryPath, beforeCreation: false);
        Assert.Equal("trusted", File.ReadAllText(Path.Combine(stage, "payload.dll")));
    }

    [Fact]
    public void HelperEnvironmentDoesNotInheritCodeInjectionInputs()
    {
        var workspace = Workspace();
        var script = Path.Combine(workspace.DirectoryPath, "install.ps1");
        File.WriteAllText(script, "# fixture");
        var start = UpdateInstaller.CreateStartInfo(script);
        Assert.Equal(workspace.DirectoryPath, start.Environment["TEMP"]);
        Assert.Equal(workspace.DirectoryPath, start.Environment["TMP"]);
        Assert.Equal("NUL", start.Environment["PSModuleAnalysisCachePath"]);
        Assert.DoesNotContain("LocalAppData", start.Environment["PSModulePath"]!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(start.Environment.Keys, key => key.StartsWith("COR_", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase) || key.StartsWith("COMPLUS_", StringComparison.OrdinalIgnoreCase));
    }

    private async Task ProbeDenied(string directory, bool beforeCreation)
    {
        var output = Path.Combine(scratch, Guid.NewGuid().ToString("N") + ".txt");
        static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
        var job = Quote(directory);
        var operations = new List<string>();
        foreach (var name in new[] { "release.zip", "plan.json", "install.ps1", "recover.ps1", "transaction.json", "backup/payload.dll", "stage/payload.dll" })
            operations.Add($"[IO.File]::WriteAllText((Join-Path {job} {Quote(name)}), 'attacker')");
        operations.Add($"[IO.Directory]::CreateDirectory((Join-Path {job} 'injected')) | Out-Null");
        operations.Add($"[IO.Directory]::Move({job}, {Quote(directory + "-swapped")})");
        if (!beforeCreation)
        {
            operations.Add($"[IO.File]::Delete((Join-Path {job} 'plan.json'))");
            operations.Add($"$acl = Get-Acl -LiteralPath {job}; $acl.SetOwner([Security.Principal.WindowsIdentity]::GetCurrent().User); Set-Acl -LiteralPath {job} -AclObject $acl");
        }
        var command = new StringBuilder("$ErrorActionPreference='Stop'; $results=[Collections.Generic.List[string]]::new(); ");
        command.Append("$groups = & ($env:SystemRoot + '\\System32\\whoami.exe') /groups; " +
            "$results.Add('Medium=' + [bool]($groups -match 'S-1-16-8192')); " +
            "$results.Add('Admin=' + ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)); ");
        for (var index = 0; index < operations.Count; index++)
            command.Append($"try {{ {operations[index]}; $results.Add('ALLOW:{index}') }} catch {{ $results.Add('DENY:{index}') }}; ");
        command.Append($"[IO.File]::WriteAllLines({Quote(output)}, $results); exit 0");
        using var process = NativeMedium.Start(command.ToString(), scratch);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch { process.Kill(entireProcessTree: true); throw; }
        Assert.Equal(0, process.ExitCode);
        var results = File.ReadAllLines(output);
        Assert.Contains("Medium=True", results);
        // Deliberately keep Administrators enabled: this is a stronger MIC probe than a normal
        // UAC-filtered medium token (which the admin-only DACL already excludes).
        Assert.Contains("Admin=True", results);
        Assert.DoesNotContain(results, value => value.StartsWith("ALLOW:", StringComparison.Ordinal));
        Assert.Equal(operations.Count, results.Count(value => value.StartsWith("DENY:", StringComparison.Ordinal)));
    }

    private static class NativeMedium
    {
        public static void SetMediumLabel(string path)
        {
            if (!ConvertStringSecurityDescriptorToSecurityDescriptor("S:(ML;OICI;NW;;;ME)", 1, out var descriptor, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (!SetFileSecurity(path, 0x10, descriptor)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { LocalFree(descriptor); }
        }

        public static Process Start(string script, string workingDirectory)
        {
            if (!OpenProcessToken(Process.GetCurrentProcess().Handle, 0xF01FF, out var original))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            IntPtr token = IntPtr.Zero, medium = IntPtr.Zero;
            try
            {
                if (!DuplicateTokenEx(original, 0xF01FF, IntPtr.Zero, 2, 1, out token))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                if (!ConvertStringSidToSid("S-1-16-8192", out medium)) throw new Win32Exception(Marshal.GetLastWin32Error());
                var label = new SidAndAttributes { Sid = medium, Attributes = 0x20 };
                if (!SetTokenInformation(token, 25, ref label, Marshal.SizeOf<SidAndAttributes>() + GetLengthSid(medium)))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                // CreateProcessWithTokenW limits its command line to 1024 characters.
                // This probe script executes ONLY at medium integrity, outside the protected job.
                var probe = Path.Combine(workingDirectory, "medium-probe-" + Guid.NewGuid().ToString("N") + ".ps1");
                File.WriteAllText(probe, script, Encoding.UTF8);
                var command = new StringBuilder($"\"{exe}\" -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{probe}\"");
                var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" };
                if (!CreateProcessWithToken(token, 0, exe, command, 0x08000000, IntPtr.Zero,
                    Environment.GetFolderPath(Environment.SpecialFolder.System), ref startup, out var info))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try { return Process.GetProcessById(info.Id); }
                finally { CloseHandle(info.Thread); CloseHandle(info.Process); }
            }
            finally
            {
                if (token != IntPtr.Zero) CloseHandle(token);
                if (medium != IntPtr.Zero) LocalFree(medium);
                CloseHandle(original);
            }
        }

        [StructLayout(LayoutKind.Sequential)] private struct SidAndAttributes { public IntPtr Sid; public uint Attributes; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct StartupInfo
        {
            public int Size; public string? Reserved, Desktop, Title; public int X, Y, Width, Height, CharsX, CharsY, Fill, Flags;
            public short Show, ReservedSize; public IntPtr ReservedPointer, Input, Output, Error;
        }
        [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { public IntPtr Process, Thread; public int Id, ThreadId; }
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr duplicate);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SetTokenInformation(IntPtr token, int kind, ref SidAndAttributes label, int size);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ConvertStringSidToSidW")]
        private static extern bool ConvertStringSidToSid(string value, out IntPtr sid);
        [DllImport("advapi32.dll")] private static extern int GetLengthSid(IntPtr sid);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateProcessWithTokenW")]
        private static extern bool CreateProcessWithToken(IntPtr token, uint logonFlags, string application, StringBuilder command, uint flags,
            IntPtr environment, string directory, ref StartupInfo startup, out ProcessInformation info);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW")]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr descriptor, out uint size);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "SetFileSecurityW")]
        private static extern bool SetFileSecurity(string path, uint information, IntPtr descriptor);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);
    }
}
