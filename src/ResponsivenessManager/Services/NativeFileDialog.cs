using System.Runtime.InteropServices;

namespace ResponsivenessManager.Services;

/// <summary>Common file dialogs via comdlg32; the WinRT pickers don't work in an elevated process.</summary>
public static class NativeFileDialog
{
    private const int OverwritePrompt = 0x2;
    private const int NoChangeDirectory = 0x8;
    private const int PathMustExist = 0x800;
    private const int FileMustExist = 0x1000;

    /// <param name="filter">Pairs separated by '|', e.g. "CSV files|*.csv|All files|*.*".</param>
    public static string? Save(IntPtr owner, string title, string fileName, string filter, string extension) =>
        Show(owner, title, fileName, filter, extension, OverwritePrompt | PathMustExist | NoChangeDirectory, save: true, null);

    public static string? Open(IntPtr owner, string title, string filter, string? initialDirectory) =>
        Show(owner, title, "", filter, null, FileMustExist | PathMustExist | NoChangeDirectory, save: false, initialDirectory);

    private static string? Show(IntPtr owner, string title, string fileName, string filter, string? extension, int flags, bool save, string? initialDirectory)
    {
        const int Capacity = 1024;
        var buffer = Marshal.AllocHGlobal(Capacity * 2);
        try
        {
            var initial = (fileName + '\0').ToCharArray();
            Marshal.Copy(initial, 0, buffer, Math.Min(initial.Length, Capacity));
            var dialog = new OpenFileName
            {
                StructSize = Marshal.SizeOf<OpenFileName>(),
                Owner = owner,
                Filter = filter.Replace('|', '\0') + "\0\0",
                File = buffer,
                MaxFile = Capacity,
                Title = title,
                Flags = flags,
                DefaultExtension = extension,
                InitialDirectory = initialDirectory,
            };
            var accepted = save ? GetSaveFileNameW(ref dialog) : GetOpenFileNameW(ref dialog);
            return accepted ? Marshal.PtrToStringUni(buffer) : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OpenFileName
    {
        public int StructSize;
        public IntPtr Owner;
        public IntPtr Instance;
        public string Filter;
        public IntPtr CustomFilter;
        public int MaxCustomFilter;
        public int FilterIndex;
        public IntPtr File;
        public int MaxFile;
        public IntPtr FileTitle;
        public int MaxFileTitle;
        public string? InitialDirectory;
        public string Title;
        public int Flags;
        public short FileOffset;
        public short FileExtension;
        public string? DefaultExtension;
        public IntPtr CustomData;
        public IntPtr Hook;
        public IntPtr TemplateName;
        public IntPtr Reserved;
        public int ReservedValue;
        public int FlagsEx;
    }

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSaveFileNameW(ref OpenFileName dialog);

    [DllImport("comdlg32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetOpenFileNameW(ref OpenFileName dialog);
}
