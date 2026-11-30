// Also compiled by the protected Windows PowerShell helper. Keep this file compatible with C# 5 / .NET Framework.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ResponsivenessManager.Core.Updates
{
    /// <summary>Pins every path component against write/delete/reparse races and validates security from handles.</summary>
    public sealed class UpdatePathGuard : IDisposable
    {
        private readonly List<SafeFileHandle> handles = new List<SafeFileHandle>();
        private const string Descriptor = "O:BAG:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)S:(ML;OICI;NW;;;HI)";
        private const string InstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

        public static string Canonical(string path)
        {
            string full = Path.GetFullPath(path).TrimEnd('\\');
            if (full.Length == 2 && full[1] == ':') full += "\\";
            if (full.Length < 3 || full[1] != ':' || full[2] != '\\' || full.IndexOf(':', 2) >= 0)
                throw new IOException("Updates require a local, drive-qualified path.");
            return full;
        }

        public static UpdatePathGuard LockPath(string path, bool requireProtected, bool requireHighIntegrity)
        {
            return LockPathCore(path, requireProtected, requireHighIntegrity, false, false);
        }

        public static UpdatePathGuard LockAnchor(string path)
        {
            return LockPathCore(path, true, false, true, false);
        }

        public static UpdatePathGuard LockBoundary(string path)
        {
            return LockPathCore(path, true, true, false, true);
        }

        private static UpdatePathGuard LockPathCore(string path, bool requireProtected, bool requireHighIntegrity, bool anchor, bool boundary)
        {
            var guard = new UpdatePathGuard();
            try
            {
                string full = Canonical(path);
                var components = new Stack<string>();
                for (string item = full; !string.IsNullOrEmpty(item); item = Path.GetDirectoryName(item) ?? string.Empty)
                    components.Push(item);
                while (components.Count != 0)
                {
                    string component = components.Pop();
                    // READ_CONTROL | FILE_READ_ATTRIBUTES | FILE_READ_DATA/LIST_DIRECTORY.
                    // A metadata-only handle does NOT participate in all Windows sharing checks.
                    // No share-write or share-delete:
                    // existing writers make this fail, and new writers/reparse setters/renamers cannot open it.
                    SafeFileHandle handle = CreateFile(component, 0x20081, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                    if (handle.IsInvalid) { handle.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot pin update path: " + component); }
                    guard.handles.Add(handle);
                    FileInformation information;
                    if (!GetFileInformationByHandle(handle, out information)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    if ((information.Attributes & 0x400) != 0) throw new IOException("Linked update path refused: " + component);
                    if ((information.Attributes & 0x10) != 0)
                    {
                        // Windows atomic child-file renames need share-write on the parent directory.
                        // Relax sharing ONLY after proving permanent ownership/ACLs deny untrusted
                        // directory mutation. Keep no-share-delete to pin its identity; files and
                        // untrusted ancestors retain the original strict sharing.
                        bool trustedDirectory = false;
                        try { ValidateSecurity(handle, false, true, false); trustedDirectory = true; }
                        catch (IOException) { }
                        if (trustedDirectory)
                        {
                            SafeFileHandle mutable = CreateFile(component, 0x20081, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                            if (mutable.IsInvalid) { mutable.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot pin trusted update directory: " + component); }
                            guard.handles[guard.handles.Count - 1] = mutable;
                            handle.Dispose();
                            handle = mutable;
                        }
                    }
                    var resolved = new StringBuilder(32768);
                    uint length = GetFinalPathNameByHandle(handle, resolved, (uint)resolved.Capacity, 0);
                    if (length == 0 || length >= resolved.Capacity ||
                        !string.Equals(Canonical(resolved.ToString().Replace(@"\\?\", "")), component, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("Update path changed or is an alias: " + component);
                    if (anchor || component == full && requireProtected) ValidateSecurity(handle, requireHighIntegrity, anchor, boundary && component == full);
                }
                return guard;
            }
            catch { guard.Dispose(); throw; }
        }

        public static UpdatePathGuard LockTree(string directory, bool requireHighIntegrity)
        {
            var guard = LockPath(directory, true, requireHighIntegrity);
            try
            {
                guard.AddTree(Canonical(directory), requireHighIntegrity, false, "");
                return guard;
            }
            catch { guard.Dispose(); throw; }
        }

        public static UpdatePathGuard LockInstallation(string directory)
        {
            return LockInstallationCore(directory, false);
        }

        // The transaction has verified and exclusively opened this file before tree validation.
        internal static UpdatePathGuard LockInstallationExceptTransactionLock(string directory)
        {
            return LockInstallationCore(directory, true);
        }

        private static UpdatePathGuard LockInstallationCore(string directory, bool transactionLockHeld)
        {
            UpdatePathGuard guard;
            using (var anchor = LockAnchor(Path.GetDirectoryName(Canonical(directory)) ?? string.Empty))
                guard = LockPath(directory, true, false);
            try
            {
                string full = Canonical(directory);
                guard.AddTree(full, false, true, transactionLockHeld ? Path.Combine(full, ".rm-update.lock") : "");
                return guard;
            }
            catch { guard.Dispose(); throw; }
        }

        private void AddTree(string directory, bool high, bool releaseFiles, string excluded)
        {
            // Enumeration is under a pinned, protected directory: medium integrity cannot add/swap children.
            foreach (string child in Directory.GetFileSystemEntries(directory))
            {
                if (string.Equals(child, excluded, StringComparison.OrdinalIgnoreCase)) continue;
                var lease = LockPath(child, true, high);
                bool isDirectory = (File.GetAttributes(child) & FileAttributes.Directory) != 0;
                if (releaseFiles && !isDirectory) { lease.Dispose(); continue; }
                handles.AddRange(lease.handles);
                lease.handles.Clear();
                if (isDirectory) AddTree(child, high, releaseFiles, excluded);
            }
        }

        public static UpdatePathGuard CreateDirectory(string path)
        {
            string full = Canonical(path);
            string parentPath = Path.GetDirectoryName(full) ?? string.Empty;
            if (string.IsNullOrEmpty(parentPath)) throw new IOException("A protected directory must have a parent.");
            using (var parent = LockPath(parentPath, false, false))
            {
                IntPtr descriptor;
                uint size;
                if (!ConvertStringSecurityDescriptorToSecurityDescriptor(Descriptor, 1, out descriptor, out size))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    var attributes = new SecurityAttributes { Length = Marshal.SizeOf(typeof(SecurityAttributes)), Descriptor = descriptor };
                    // Initial owner, protected DACL and inheritable high label are applied atomically.
                    // Never "secure" an existing untrusted directory after creating files inside it.
                    if (!CreateDirectoryNative(full, ref attributes)) throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot create protected update directory: " + full);
                    return LockBoundary(full);
                }
                finally { LocalFree(descriptor); }
            }
        }

        private static bool Trusted(string sid)
        {
            return sid == "S-1-5-18" || sid == "S-1-5-32-544" || sid == InstallerSid;
        }

        private static void ValidateSecurity(SafeFileHandle handle, bool high, bool allowChildCreation, bool boundary)
        {
            IntPtr owner, group, dacl, sacl, descriptor;
            uint error = GetSecurityInfo(handle, 1, 0x17, out owner, out group, out dacl, out sacl, out descriptor);
            if (error != 0) throw new Win32Exception((int)error, "Cannot verify update path security.");
            try
            {
                if (owner == IntPtr.Zero || !Trusted(new SecurityIdentifier(owner).Value) || dacl == IntPtr.Zero)
                    throw new IOException("Update path owner/DACL is not administrator-protected.");
                byte[] bytes = new byte[GetSecurityDescriptorLength(descriptor)];
                Marshal.Copy(descriptor, bytes, 0, bytes.Length);
                var security = new RawSecurityDescriptor(bytes, 0);
                if (security.DiscretionaryAcl == null) throw new IOException("Missing update path DACL.");
                if (boundary && (security.ControlFlags & ControlFlags.DiscretionaryAclProtected) == 0)
                    throw new IOException("The update boundary must block inherited DACL changes.");
                // Conservative allow-list: untrusted allow ACEs may grant reads only. Inherit-only ACEs do not apply here.
                foreach (GenericAce ace in security.DiscretionaryAcl)
                {
                    if ((ace.AceFlags & AceFlags.InheritOnly) != 0) continue;
                    var known = ace as CommonAce;
                    if (known == null) throw new IOException("Unsupported update path ACL.");
                    if (known.AceQualifier != AceQualifier.AccessAllowed) continue;
                    const int writes = unchecked((int)0x500D0156); // GENERIC_ALL/WRITE, DELETE, WRITE_DAC/OWNER, write/append/EA/attributes/delete-child
                    int forbidden = allowChildCreation ? writes & ~6 : writes;
                    if ((known.AccessMask & forbidden) != 0 && !Trusted(known.SecurityIdentifier.Value))
                        throw new IOException("Update path grants write access to an untrusted principal.");
                }
                if (high)
                {
                    bool label = false;
                    if (sacl != IntPtr.Zero)
                    {
                        int count = (ushort)Marshal.ReadInt16(sacl, 4);
                        int offset = 8;
                        for (int index = 0; index < count; index++)
                        {
                            IntPtr ace = IntPtr.Add(sacl, offset);
                            byte flags = Marshal.ReadByte(ace, 1);
                            if (Marshal.ReadByte(ace) == 17 && (flags & 8) == 0 && (Marshal.ReadInt32(ace, 4) & 1) != 0 &&
                                (!boundary || (flags & 3) == 3))
                            {
                                string sid = new SecurityIdentifier(IntPtr.Add(ace, 8)).Value;
                                uint level;
                                label |= sid.StartsWith("S-1-16-", StringComparison.Ordinal) &&
                                    uint.TryParse(sid.Substring(7), out level) && level >= 12288;
                            }
                            offset += (ushort)Marshal.ReadInt16(ace, 2);
                        }
                    }
                    if (!label) throw new IOException("The update path lacks a high-integrity no-write-up label.");
                }
            }
            finally { LocalFree(descriptor); }
        }

        public void Dispose()
        {
            for (int index = handles.Count - 1; index >= 0; index--) handles[index].Dispose();
            handles.Clear();
        }

        [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { public int Length; public IntPtr Descriptor; public int Inherit; }
        [StructLayout(LayoutKind.Sequential)] private struct FileInformation
        {
            public uint Attributes; public System.Runtime.InteropServices.ComTypes.FILETIME Creation, Access, Write;
            public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateDirectoryW")]
        private static extern bool CreateDirectoryNative(string path, ref SecurityAttributes attributes);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
        private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr attributes, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint length, uint flags);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern uint GetSecurityInfo(SafeFileHandle handle, int type, uint flags,
            out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
        [DllImport("advapi32.dll")] private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW")]
        private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint revision, out IntPtr descriptor, out uint size);
        [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);
    }
}
