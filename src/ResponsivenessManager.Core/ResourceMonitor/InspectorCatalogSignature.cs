using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.ResourceMonitor;

internal static class InspectorCatalogSignature
{
    private const long MaximumHashBytes = 256L * 1024 * 1024;

    public static string Verify(string path, FileStream file, CancellationToken cancellationToken)
    {
        if (file.Length > MaximumHashBytes)
            return "Catalog verification unavailable: file exceeds 256 MB";
        foreach (var algorithm in new[] { "SHA256", "SHA1" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CryptCATAdminAcquireContext2(out var admin, 0, algorithm, 0, 0))
                return $"Catalog verification unavailable (Windows error {Marshal.GetLastWin32Error()})";
            try
            {
                file.Position = 0;
                uint size = 0;
                if (!CryptCATAdminCalcHashFromFileHandle2(admin, file.SafeFileHandle.DangerousGetHandle(), ref size, null, 0) || size is 0 or > 128)
                    return $"Catalog hash unavailable (Windows error {Marshal.GetLastWin32Error()})";
                var hash = new byte[size];
                file.Position = 0;
                if (!CryptCATAdminCalcHashFromFileHandle2(admin, file.SafeFileHandle.DangerousGetHandle(), ref size, hash, 0))
                    return $"Catalog hash unavailable (Windows error {Marshal.GetLastWin32Error()})";
                cancellationToken.ThrowIfCancellationRequested();
                var catalog = CryptCATAdminEnumCatalogFromHash(admin, hash, size, 0, 0);
                if (catalog == 0) continue;
                try
                {
                    var info = new CatalogInfo { Size = (uint)Marshal.SizeOf<CatalogInfo>(), Path = "" };
                    if (!CryptCATCatalogInfoFromContext(catalog, ref info, 0))
                        return $"Catalog details unavailable (Windows error {Marshal.GetLastWin32Error()})";
                    var member = new WinTrustCatalogInfo
                    {
                        Size = (uint)Marshal.SizeOf<WinTrustCatalogInfo>(),
                        CatalogPath = info.Path,
                        MemberTag = Convert.ToHexString(hash),
                        MemberPath = path,
                        MemberFile = file.SafeFileHandle.DangerousGetHandle(),
                        CatalogAdmin = admin
                    };
                    var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustCatalogInfo>());
                    try
                    {
                        Marshal.StructureToPtr(member, pointer, false);
                        try
                        {
                            var result = unchecked((uint)InspectorModuleDetails.VerifyTrust(2, pointer));
                            return result == 0 ? $"Trusted catalog ({algorithm}, offline)"
                                : $"Catalog not verified (0x{result:X8}; first matching catalog)";
                        }
                        finally { Marshal.DestroyStructure<WinTrustCatalogInfo>(pointer); }
                    }
                    finally { Marshal.FreeHGlobal(pointer); }
                }
                finally { CryptCATAdminReleaseCatalogContext(admin, catalog, 0); }
            }
            finally { CryptCATAdminReleaseContext(admin, 0); }
        }
        return "No embedded signature; no catalog found or catalog lookup unavailable";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CatalogInfo
    {
        public uint Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Path;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustCatalogInfo
    {
        public uint Size;
        public uint CatalogVersion;
        [MarshalAs(UnmanagedType.LPWStr)] public string CatalogPath;
        [MarshalAs(UnmanagedType.LPWStr)] public string MemberTag;
        [MarshalAs(UnmanagedType.LPWStr)] public string MemberPath;
        public nint MemberFile;
        public nint CalculatedHash;
        public uint CalculatedHashSize;
        public nint CatalogContext;
        public nint CatalogAdmin;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CryptCATAdminAcquireContext2(out nint admin, nint subsystem, string algorithm, nint policy, uint flags);
    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern bool CryptCATAdminCalcHashFromFileHandle2(nint admin, nint file, ref uint size, byte[]? hash, uint flags);
    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern nint CryptCATAdminEnumCatalogFromHash(nint admin, byte[] hash, uint size, uint flags, nint previous);
    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern bool CryptCATCatalogInfoFromContext(nint catalog, ref CatalogInfo info, uint flags);
    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern bool CryptCATAdminReleaseCatalogContext(nint admin, nint catalog, uint flags);
    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern bool CryptCATAdminReleaseContext(nint admin, uint flags);
}
