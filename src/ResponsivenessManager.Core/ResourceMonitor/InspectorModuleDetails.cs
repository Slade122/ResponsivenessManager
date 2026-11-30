using System.Diagnostics;
using System.Runtime.InteropServices;
using ResponsivenessManager.Core.Recording;

namespace ResponsivenessManager.Core.ResourceMonitor;

public static class InspectorModuleDetails
{
    public static InspectorResult Inspect(ProcessIdentity identity, InspectorEntry module, CancellationToken cancellationToken)
    {
        var path = module.Field(1);
        var address = module.Field(2);
        if (path.Length == 0 || !address.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return new([], "Module identity unavailable.");
        if (!IsLocal(path)) return new([], "Module metadata is unavailable for remote or non-local paths.");
        if (!StillLoaded(identity, path, address, cancellationToken))
            return new([], "Process or module changed; refresh the module list.");
        cancellationToken.ThrowIfCancellationRequested();
        FileVersionInfo version;
        string signature;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            version = FileVersionInfo.GetVersionInfo(path);
            cancellationToken.ThrowIfCancellationRequested();
            signature = VerifyEmbeddedSignature(path, file.SafeFileHandle.DangerousGetHandle());
            if (signature == "No embedded signature")
            {
                cancellationToken.ThrowIfCancellationRequested();
                signature = InspectorCatalogSignature.Verify(path, file, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new([], $"Module file metadata unavailable: {exception.Message}");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!StillLoaded(identity, path, address, cancellationToken))
            return new([], "Process or module changed while reading metadata.");
        return new([
            new("Path", path),
            new("Description", Value(version.FileDescription)),
            new("Company", Value(version.CompanyName)),
            new("Product", Value(version.ProductName)),
            new("File version", Value(version.FileVersion)),
            new("Product version", Value(version.ProductVersion)),
            new("Signature", signature),
        ], "Metadata and signature apply to the current file, not necessarily the loaded image. Verification is offline; revocation information may be incomplete.");
    }

    internal static string VerifyEmbeddedSignature(string path, nint fileHandle)
    {
        var file = new WinTrustFileInfo
        {
            Size = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
            Path = path,
            File = fileHandle
        };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            Marshal.StructureToPtr(file, pointer, false);
            try
            {
                var status = VerifyTrust(1, pointer);
                return unchecked((uint)status) switch
                {
                    0 => "Trusted (offline)",
                    0x800B0100 => "No embedded signature",
                    var code => $"Not verified (0x{code:X8})"
                };
            }
            finally { Marshal.DestroyStructure<WinTrustFileInfo>(pointer); }
        }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    internal static int VerifyTrust(uint unionChoice, nint pointer)
    {
        var data = new WinTrustData
        {
            Size = (uint)Marshal.SizeOf<WinTrustData>(),
            UiChoice = 2,
            UnionChoice = unionChoice,
            FileInfo = pointer,
            StateAction = 1,
            ProviderFlags = 0x1000
        };
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
        try { return WinVerifyTrust(new nint(-1), ref action, ref data); }
        finally
        {
            data.StateAction = 2;
            WinVerifyTrust(new nint(-1), ref action, ref data);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo
    {
        public uint Size;
        [MarshalAs(UnmanagedType.LPWStr)] public string Path;
        public nint File;
        public nint KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public nint FileInfo;
        public uint StateAction;
        public nint StateData;
        public nint UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int WinVerifyTrust(nint window, ref Guid action, ref WinTrustData data);

    private static bool StillLoaded(ProcessIdentity identity, string path, string address, CancellationToken cancellationToken)
    {
        var modules = ProcessInspector.Collect(identity, "Modules", null, null, cancellationToken);
        return modules.Rows.Any(row => string.Equals(row.Field(1), path, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(row.Field(2), address, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsLocal(string path)
    {
        try
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            var root = Path.GetPathRoot(path);
            return root is not null && new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string Value(string? value) => string.IsNullOrWhiteSpace(value) ? "Unavailable" : value;
}
