using System.Runtime.InteropServices;

namespace ResponsivenessManager.Core.Hardware;

public sealed record MsiLightingWrite(byte Register, byte Value);

public static class MsiLightingProtocol
{
    public static bool Supports(uint device, uint subsystem) => device == 0x268410DE && subsystem == 0x51031462;

    public static MsiLightingWrite[] BuildEffect(LedEffect effect, byte red, byte green, byte blue, int brightness)
    {
        if (brightness is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(brightness));
        if (effect is not (LedEffect.Off or LedEffect.Static or LedEffect.Rainbow))
            throw new NotSupportedException("MSI GPU lighting supports static, off and hardware rainbow here.");
        if (effect == LedEffect.Rainbow && brightness != 100)
            throw new ArgumentException("Rainbow uses the firmware brightness.");
        var writes = new List<MsiLightingWrite> { new(0x2E, 0), new(0x22, 0x1C) };
        if (effect == LedEffect.Static)
        {
            writes.Add(new(0x30, (byte)((red * brightness + 50) / 100)));
            writes.Add(new(0x31, (byte)((green * brightness + 50) / 100)));
            writes.Add(new(0x32, (byte)((blue * brightness + 50) / 100)));
            writes.Add(new(0x36, 100));
        }
        else if (effect == LedEffect.Rainbow)
        {
            writes.Add(new(0x46, 0));
            writes.Add(new(0x36, 100));
            writes.Add(new(0x38, 2));
        }
        writes.Add(new(0x22, effect switch { LedEffect.Off => 1, LedEffect.Static => 0x13, _ => 8 }));
        return writes.ToArray();
    }
}

internal sealed class MsiGpuLighting : IDisposable
{
    private static readonly byte[] Registers = [0x2E, 0x22, 0x30, 0x31, 0x32, 0x36, 0x38, 0x46];
    private readonly nint library;
    private readonly QueryInterface query;
    private readonly Transfer write;
    private readonly Initialize? unload;
    private bool initialized;
    private nint gpu;
    private Semaphore? ownership;
    private bool ownsController;
    private bool disposed;

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate nint QueryInterface(uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Initialize();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Enumerate([Out] nint[] handles, out int count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PciIdentifiers(nint handle, out uint device, out uint subsystem, out uint revision, out uint extended);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Transfer(nint handle, ref I2cInfo info, ref uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct I2cInfo
    {
        public uint Version, DisplayMask;
        public byte IsDdcPort, DeviceAddress;
        public nint RegisterAddress;
        public uint RegisterLength;
        public nint Data;
        public uint DataLength, Speed, SpeedKhz;
        public byte Port;
        public uint PortIsSet;
    }

    private MsiGpuLighting()
    {
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || Marshal.SizeOf<I2cInfo>() != 64)
            throw new PlatformNotSupportedException("Native MSI NVIDIA lighting requires the x64 NVAPI ABI.");
        library = NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "nvapi64.dll"));
        try
        {
            query = Marshal.GetDelegateForFunctionPointer<QueryInterface>(NativeLibrary.GetExport(library, "nvapi_QueryInterface"));
            unload = Function<Initialize>(0xD22BDD7E);
            Check(Function<Initialize>(0x0150E828)(), "initialize NVAPI");
            initialized = true;
            write = Function<Transfer>(0x283AC65A);
        }
        catch (Exception exception)
        {
            var cleanup = initialized ? unload!() : 0;
            NativeLibrary.Free(library);
            if (cleanup != 0) throw new AggregateException(exception, new IOException($"NVAPI initialization cleanup failed ({cleanup})."));
            throw;
        }
    }

    public static MsiGpuLighting? Open()
    {
        var controller = new MsiGpuLighting();
        try
        {
            var handles = new nint[64];
            Check(controller.Function<Enumerate>(0xE5AC921F)(handles, out var count), "enumerate GPUs");
            if (count is < 0 or > 64) throw new InvalidDataException("Invalid NVAPI GPU count.");
            var identify = controller.Function<PciIdentifiers>(0x2DDFB66E);
            foreach (var handle in handles.Take(count))
            {
                Check(identify(handle, out var device, out var subsystem, out _, out _), "identify GPU");
                if (!MsiLightingProtocol.Supports(device, subsystem)) continue;
                controller.gpu = handle;
                return controller;
            }
            controller.Dispose();
            return null;
        }
        catch { controller.Dispose(); throw; }
    }

    private T Function<T>(uint id) where T : Delegate
    {
        var address = query(id);
        return address == 0 ? throw new NotSupportedException($"NVAPI lighting interface {id:X8} unavailable.") :
            Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    private static void Check(int status, string action)
    {
        if (status != 0) throw new IOException($"Could not {action} (NVAPI {status}).");
    }

    private unsafe void Write(byte register, byte value)
    {
        if (!Registers.Contains(register)) throw new ArgumentOutOfRangeException(nameof(register));
        Exchange(register, &value);
        Thread.Sleep(20);
    }

    private unsafe void Exchange(byte register, byte* value)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!Registers.Contains(register)) throw new ArgumentOutOfRangeException(nameof(register));
        var info = new I2cInfo
        {
            Version = 64 | (3u << 16), IsDdcPort = 0, DeviceAddress = 0xD0,
            RegisterAddress = (nint)(&register), RegisterLength = 1, Data = (nint)value, DataLength = 1,
            Speed = 0xFFFF, SpeedKhz = 0, Port = 1, PortIsSet = 1
        };
        uint reserved = 0;
        Check(write(gpu, ref info, ref reserved), $"write MSI lighting register {register:X2}");
        if (info.DataLength != 1) throw new IOException("Incomplete MSI lighting transfer.");
    }

    public void Apply(LedEffect effect, byte red, byte green, byte blue, int brightness)
    {
        var commands = MsiLightingProtocol.BuildEffect(effect, red, green, blue, brightness);
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!ownsController)
        {
            ownership ??= new Semaphore(1, 1, @"Global\ResponsivenessManager.MsiLighting");
            if (!ownership.WaitOne(0)) throw new IOException("MSI lighting is owned by another Responsiveness Manager instance.");
            ownsController = true;
        }
        foreach (var command in commands) Write(command.Register, command.Value);
    }

    public void Dispose()
    {
        if (disposed) return;
        if (initialized)
        {
            Check(unload!(), "release NVAPI");
            initialized = false;
        }
        if (ownsController) ownership!.Release();
        ownership?.Dispose();
        disposed = true;
        NativeLibrary.Free(library);
    }
}
