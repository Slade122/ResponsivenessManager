using System.Buffers.Binary;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ResponsivenessManager.Core.Hardware;

public static class CorsairRamProtocol
{
    public static byte Crc8(ReadOnlySpan<byte> data)
    {
        byte crc = 0;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++) crc = (byte)((crc << 1) ^ ((crc & 0x80) != 0 ? 7 : 0));
        }
        return crc;
    }

    public static ushort ValidateIdentity(byte[] data, byte checksum)
    {
        if (data.Length != 32 || Crc8(data) != checksum) throw new InvalidDataException("RAM lighting identity checksum failed.");
        var vendor = BinaryPrimitives.ReadUInt16LittleEndian(data);
        var product = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2));
        if (vendor != 0x1B1C || product is not (0x0800 or 0x0801 or 0x0810 or 0x0811))
            throw new NotSupportedException("Not a supported Corsair Dominator Titanium lighting controller.");
        return product;
    }

    public static byte[] Effect(LedEffect effect, byte red, byte green, byte blue, int brightness)
    {
        if (brightness is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(brightness));
        if (effect is not (LedEffect.Off or LedEffect.Static or LedEffect.Breathing or LedEffect.Rainbow))
            throw new NotSupportedException("Unsupported RAM lighting effect.");
        var data = new byte[20];
        data[0] = effect switch { LedEffect.Rainbow => 3, LedEffect.Breathing => 1, _ => 0x10 };
        data[1] = 1;
        data[2] = effect == LedEffect.Rainbow ? (byte)0 : (byte)1;
        data[4] = data[8] = effect == LedEffect.Off ? (byte)0 : red;
        data[5] = data[9] = effect == LedEffect.Off ? (byte)0 : green;
        data[6] = data[10] = effect == LedEffect.Off ? (byte)0 : blue;
        data[7] = data[11] = (byte)((brightness * 255 + 50) / 100);
        return data;
    }

    public static void WaitReady(Func<byte?> readStatus, Action wait)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (readStatus() is { } status && (status & 8) == 0) return;
            if (attempt < 4) wait();
        }
        throw new TimeoutException("RAM lighting controller remained busy.");
    }

    public static void Apply(LedEffect effect, byte red, byte green, byte blue, int brightness,
        Action<byte, byte[]> commit, Action<int> wait)
    {
        var configuration = Effect(effect, red, green, blue, brightness);
        var staticColors = effect is LedEffect.Static or LedEffect.Off;
        if (staticColors) configuration[7] = configuration[11] = 255;
        commit(1, configuration);
        if (!staticColors) return;

        wait(15);
        var colors = new byte[12 * 4];
        for (var led = 0; led < 12; led++)
        {
            colors[led * 4] = effect == LedEffect.Off ? (byte)0 : (byte)((red * brightness + 50) / 100);
            colors[led * 4 + 1] = effect == LedEffect.Off ? (byte)0 : (byte)((green * brightness + 50) / 100);
            colors[led * 4 + 2] = effect == LedEffect.Off ? (byte)0 : (byte)((blue * brightness + 50) / 100);
            colors[led * 4 + 3] = 255;
        }
        commit(2, colors);
    }

    public static byte[] ReadConfiguration(int length, Action restart, Func<byte, byte?> read, Action wait)
    {
        if (length is < 1 or > 48) throw new ArgumentOutOfRangeException(nameof(length));
        for (var attempt = 0; attempt < 2; attempt++)
        {
            restart();
            var data = new byte[length];
            var complete = true;
            for (var index = 0; index < data.Length; index++)
            {
                if (read(0x40) is not { } value) { complete = false; break; }
                data[index] = value;
            }
            if (complete && read(0x42) is { } checksum && Crc8(data) == checksum) return data;
            if (attempt == 0) wait();
        }
        throw new IOException("RAM lighting configuration readback could not be verified.");
    }
}

internal sealed class CorsairRamLighting : IDisposable
{
    private readonly PawnSmbus bus;
    private readonly List<(int Port, byte Address)> modules = [];
    public LedZone[] Zones => modules.Select((module, index) => new LedZone($"DIMM {index + 1}", (byte)index, 0, 12)).ToArray();

    private CorsairRamLighting(PawnSmbus bus) => this.bus = bus;

    public static CorsairRamLighting? Open()
    {
        using var searcher = new ManagementObjectSearcher("SELECT Manufacturer, PartNumber FROM Win32_PhysicalMemory");
        using var memory = searcher.Get();
        var expected = 0;
        foreach (ManagementObject item in memory)
        {
            using (item)
                if (((string?)item["Manufacturer"])?.Contains("Corsair", StringComparison.OrdinalIgnoreCase) == true &&
                    ((string?)item["PartNumber"])?.Trim().StartsWith("CMP", StringComparison.OrdinalIgnoreCase) == true) expected++;
        }
        if (expected == 0) return null;
        var controller = new CorsairRamLighting(new PawnSmbus());
        try
        {
            foreach (var port in new[] { 0, 1 })
            {
                controller.bus.Exclusive(port, () =>
                {
                    foreach (var address in Enumerable.Range(0x18, 8).Concat(Enumerable.Range(0x58, 8)).Select(value => (byte)value))
                    {
                        if (!controller.bus.TryRead(address, 0x43, out var signature)) continue;
                        if (signature is not (0x1A or 0x1B or 0x1C)) continue;
                        var version = controller.bus.Read(address, 0x44);
                        if (version is not (1 or 3 or 4)) continue;
                        controller.bus.Write(address, 0x61, 0);
                        controller.bus.Write(address, 0x21, 0);
                        var info = Enumerable.Range(0, 32).Select(_ => controller.bus.Read(address, 0x40)).ToArray();
                        CorsairRamProtocol.ValidateIdentity(info, controller.bus.Read(address, 0x42));
                        controller.modules.Add((port, address));
                    }
                });
                if (controller.modules.Count == expected) break;
            }
            if (controller.modules.Count != expected)
                throw new IOException($"Found {controller.modules.Count}/{expected} Corsair RAM lighting controllers.");
            return controller;
        }
        catch { controller.Dispose(); throw; }
    }

    public void Apply(LedZone zone, LedEffect effect, byte red, byte green, byte blue, int brightness)
    {
        if (!Zones.Contains(zone)) throw new ArgumentException("Unknown RAM lighting zone.");
        var module = modules[zone.EffectChannel];
        bus.Exclusive(module.Port, () =>
        {
            CorsairRamProtocol.Apply(effect, red, green, blue, brightness, (id, data) =>
            {
                bus.Write(module.Address, 0x0B, 0);
                bus.Write(module.Address, 0x21, 0);
                foreach (var value in data) bus.Write(module.Address, 0x20, value);
                if (bus.Read(module.Address, 0x42) != CorsairRamProtocol.Crc8(data))
                    throw new IOException($"RAM lighting buffer {id} write checksum failed; configuration was not committed.");
                bus.Write(module.Address, 0x82, id);
                Thread.Sleep(5);
                CorsairRamProtocol.WaitReady(
                    () => bus.TryRead(module.Address, 0x30, out var status) ? status : null,
                    () => Thread.Sleep(10));
                var stored = CorsairRamProtocol.ReadConfiguration(data.Length, () =>
                {
                    bus.Write(module.Address, 0x63, id);
                    Thread.Sleep(5);
                    CorsairRamProtocol.WaitReady(
                        () => bus.TryRead(module.Address, 0x30, out var status) ? status : null,
                        () => Thread.Sleep(10));
                    bus.Write(module.Address, 0x21, 0);
                }, register => bus.TryRead(module.Address, register, out var value) ? value : null,
                    () => Thread.Sleep(10));
                if (!stored.AsSpan().SequenceEqual(data))
                    throw new IOException($"RAM lighting controller {module.Address:X2} did not retain buffer {id}.");
            }, Thread.Sleep);
        });
    }

    public void Dispose() => bus.Dispose();

    private sealed class PawnSmbus : IDisposable
    {
        private readonly nint library;
        private readonly Execute execute;
        private readonly Close close;
        private nint handle;
        private bool disposed;
        private readonly Mutex mutex = new(false, @"Global\Access_SMBUS.HTP.Method");
        private bool locked;

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Open(out nint handle);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Load(nint handle, byte[] data, nuint count);
        [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
        private delegate int Execute(nint handle, [MarshalAs(UnmanagedType.LPStr)] string name, long[] input, nuint inputCount, [Out] long[] output, nuint outputCount, out nuint returned);
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate int Close(nint handle);

        public PawnSmbus()
        {
            if (!Environment.IsPrivilegedProcess) throw new UnauthorizedAccessException("RAM lighting requires administrator access.");
            library = NativeLibrary.Load(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIOLib.dll"));
            try
            {
                T Function<T>(string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
                execute = Function<Execute>("pawnio_execute_nt");
                close = Function<Close>("pawnio_close_nt");
                Check(Function<Open>("pawnio_open_nt")(out handle), "open PawnIO");
                using var resource = typeof(CorsairRamLighting).Assembly.GetManifestResourceStream("ResponsivenessManager.Core.ThirdParty.PawnIO.SmbusPIIX4.bin")
                    ?? throw new FileNotFoundException("Signed RAM bus module is missing.");
                using var buffer = new MemoryStream();
                resource.CopyTo(buffer);
                var bytes = buffer.ToArray();
                if (Convert.ToHexString(SHA256.HashData(bytes)) != "91F9B4B1C39E3D399CE48477A89D8F6BD3E58A2241064A4DAEC3A1513DFF56E5")
                    throw new InvalidDataException("Signed RAM bus module hash mismatch.");
                Check(Function<Load>("pawnio_load_nt")(handle, bytes, (nuint)bytes.Length), "load signed AMD SMBus module");
                var identity = Call("ioctl_identity", [], 3);
                if ((identity[2] & 0xFFFFFFFFL) != 0x790B1022L) throw new NotSupportedException("Unsupported RAM SMBus chipset.");
                Call("ioctl_set_sleep_mode", [2], 0);
            }
            catch
            {
                try { if (handle != 0 && close is not null) Check(close(handle), "close PawnIO after initialization failure"); }
                finally { NativeLibrary.Free(library); mutex.Dispose(); }
                throw;
            }
        }

        private static void Check(int status, string action)
        {
            if (status != 0) throw new IOException($"Could not {action} (NTSTATUS {status:X8}).");
        }

        private long[] Call(string name, long[] input, int outputLength)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var output = new long[outputLength];
            Check(execute(handle, name, input, (nuint)input.Length, output, (nuint)output.Length, out var returned), name);
            if (returned != (nuint)outputLength) throw new IOException($"Incomplete PawnIO response for {name}.");
            return output;
        }

        public void Exclusive(int port, Action action)
        {
            if (port is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(port));
            var acquired = false;
            try { acquired = mutex.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("RAM SMBus is busy.");
            try
            {
                var previous = Call("ioctl_piix4_port_sel", [port], 1)[0];
                locked = true;
                try { action(); }
                finally { locked = false; Call("ioctl_piix4_port_sel", [previous], 1); }
            }
            finally { mutex.ReleaseMutex(); }
        }

        private void Validate(byte address)
        {
            if (!locked) throw new InvalidOperationException("RAM bus access requires exclusive ownership.");
            if (address is not (>= 0x18 and <= 0x1F) and not (>= 0x58 and <= 0x5F))
                throw new ArgumentOutOfRangeException(nameof(address));
        }

        public bool TryRead(byte address, byte register, out byte value)
        {
            Validate(address);
            var output = new long[1];
            var status = execute(handle, "ioctl_smbus_xfer", [address, 1, register, 2], 4, output, 1, out var returned);
            if (status == unchecked((int)0xC000000E)) { value = 0; return false; }
            Check(status, $"read RAM lighting {address:X2}:{register:X2}");
            if (returned != 1 || output[0] is < 0 or > 255) throw new InvalidDataException("Invalid RAM bus response.");
            value = (byte)output[0];
            return true;
        }

        public byte Read(byte address, byte register) => TryRead(address, register, out var value) ? value :
            throw new IOException($"RAM lighting controller {address:X2} did not acknowledge register {register:X2}.");

        public void Write(byte address, byte register, byte value)
        {
            Validate(address);
            if (register is not (0x0B or 0x20 or 0x21 or 0x61 or 0x63 or 0x82) ||
                (register is 0x63 or 0x82 && value is not (1 or 2)))
                throw new ArgumentException("Only RAM lighting buffer/effect commands are allowed.");
            Call("ioctl_smbus_xfer", [address, 0, register, 2, value], 0);
        }

        public void Dispose()
        {
            if (disposed) return;
            Check(close(handle), "close RAM bus");
            disposed = true;
            NativeLibrary.Free(library);
            mutex.Dispose();
        }
    }
}
