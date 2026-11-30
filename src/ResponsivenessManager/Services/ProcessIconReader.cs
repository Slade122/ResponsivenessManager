using System.Runtime.InteropServices;
using ResponsivenessManager.Core.ResourceMonitor;

namespace ResponsivenessManager.Services;

internal static unsafe partial class ProcessIconReader
{
    internal readonly record struct Pixels(int Width, int Height, byte[] Data);
    private const int SourceIconSize = 64;
    private static readonly Guid FactoryClass = new("CACAF262-9370-4615-A13B-9F5539DA4C0A");
    private static readonly Guid FactoryInterface = new("EC5EC8A9-C395-4314-9C77-54D7A935FF70");
    private static readonly Guid PremultipliedBgra = new("6FDDC324-4E03-4BFE-B185-3D77768DC910");

    public static Pixels? Read(int processId, long creationTime)
    {
        var path = ProcessDetails.ImagePathForIdentity(processId, creationTime);
        if (path is null || SHDefExtractIconW(path, 0, 0, out var icon, 0, SourceIconSize) != 0 || icon == 0) return null;
        try
        {
            var apartment = CoInitializeEx(0, 0);
            // A thread already initialized as STA can also use its own WIC factory.
            if (apartment < 0 && apartment != unchecked((int)0x80010106)) return null;
            try { return ReadIcon(icon); }
            finally { if (apartment >= 0) CoUninitialize(); }
        }
        finally { DestroyIcon(icon); }
    }

    private static Pixels? ReadIcon(nint icon)
    {
        if (CoCreateInstance(FactoryClass, 0, 1, FactoryInterface, out var factory) < 0) return null;
        try
        {
            // IWICImagingFactory::CreateBitmapFromHICON.
            var create = (delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)(*(nint**)factory)[22];
            nint source;
            if (create(factory, icon, &source) < 0) return null;
            try
            {
                if (WICConvertBitmapSource(PremultipliedBgra, source, out var bitmap) < 0) return null;
                try
                {
                    var methods = *(nint**)bitmap;
                    var getSize = (delegate* unmanaged[Stdcall]<nint, uint*, uint*, int>)methods[3];
                    var copy = (delegate* unmanaged[Stdcall]<nint, nint, uint, uint, byte*, int>)methods[7];
                    uint width, height;
                    if (getSize(bitmap, &width, &height) < 0 || width is 0 or > SourceIconSize || height is 0 or > SourceIconSize) return null;
                    var data = new byte[width * height * 4];
                    fixed (byte* bytes = data)
                        return copy(bitmap, 0, width * 4, (uint)data.Length, bytes) < 0 ? null : new((int)width, (int)height, data);
                }
                finally { Marshal.Release(bitmap); }
            }
            finally { Marshal.Release(source); }
        }
        finally { Marshal.Release(factory); }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHDefExtractIconW(string file, int index, uint flags, out nint largeIcon, nint smallIcon, uint size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint flags);

    [LibraryImport("ole32.dll")]
    private static partial void CoUninitialize();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint factory);

    [LibraryImport("windowscodecs.dll")]
    private static partial int WICConvertBitmapSource(in Guid format, nint source, out nint bitmap);
}
