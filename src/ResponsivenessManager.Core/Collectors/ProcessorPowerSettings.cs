using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace ResponsivenessManager.Core.Collectors;

public sealed record ProcessorPowerSetting(Guid Id, string Name, string AcValue, string DcValue);

public sealed record ProcessorPowerSettings(string Scheme, bool? OnAcPower, IReadOnlyList<ProcessorPowerSetting> Settings);

public static class ProcessorPowerSettingsReader
{
    private static readonly Guid ProcessorSubgroup = new("54533251-82be-4824-96c1-47b60b740d00");

    public static ProcessorPowerSettings Read()
    {
        var status = PowerGetActiveScheme(IntPtr.Zero, out var pointer);
        if (status != 0) throw new Win32Exception((int)status, "Could not read the active power plan.");
        if (pointer == IntPtr.Zero) throw new InvalidOperationException("Windows returned no active power plan.");

        Guid scheme;
        try { scheme = Marshal.PtrToStructure<Guid>(pointer); }
        finally { LocalFree(pointer); }

        var policy = SystemConfigurationReader.ReadCpuPowerPolicy();
        var schemeName = ReadText((byte[]? buffer, ref uint length) =>
            PowerReadSchemeName(IntPtr.Zero, ref scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref length));
        var subgroup = ProcessorSubgroup;
        var settings = new List<ProcessorPowerSetting>();
        for (uint index = 0; ; index++)
        {
            uint size = 16;
            status = PowerEnumerate(IntPtr.Zero, ref scheme, ref subgroup, 18, index, out var setting, ref size);
            if (status == 259) break;
            if (status != 0) throw new Win32Exception((int)status, "Could not enumerate processor power settings.");
            var name = ReadText((byte[]? buffer, ref uint length) =>
                PowerReadFriendlyName(IntPtr.Zero, ref scheme, ref subgroup, ref setting, buffer, ref length)) ?? setting.ToString("D");
            var units = ReadText((byte[]? buffer, ref uint length) =>
                PowerReadValueUnitsSpecifier(IntPtr.Zero, ref subgroup, ref setting, buffer, ref length));

            string Value(bool ac)
            {
                var result = ac
                    ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out var acValue)
                    : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out acValue);
                if (result != 0) return $"Unavailable (Windows error {result})";
                var choice = string.IsNullOrWhiteSpace(units)
                    ? ReadText((byte[]? buffer, ref uint length) =>
                        PowerReadPossibleFriendlyName(IntPtr.Zero, ref subgroup, ref setting, acValue, buffer, ref length))
                    : null;
                return FormatValue(acValue, choice, units);
            }

            settings.Add(new(setting, name, Value(true), Value(false)));
        }

        return new(schemeName ?? scheme.ToString("D"), policy.OnAcPower,
            settings.OrderBy(setting => setting.Name, StringComparer.CurrentCultureIgnoreCase).ToArray());
    }

    internal static string FormatValue(uint value, string? choice, string? units) =>
        !string.IsNullOrWhiteSpace(choice) ? $"{choice} ({value.ToString(CultureInfo.CurrentCulture)})"
        : string.IsNullOrWhiteSpace(units) ? value.ToString(CultureInfo.CurrentCulture)
        : $"{value.ToString(CultureInfo.CurrentCulture)} {units}";

    private delegate uint ReadString(byte[]? buffer, ref uint size);

    private static string? ReadText(ReadString read)
    {
        uint size = 0;
        var status = read(null, ref size);
        if ((status != 0 && status != 234) || size == 0) return null;
        var buffer = new byte[size];
        return read(buffer, ref size) == 0 ? Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0') : null;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("powrprof.dll")]
    private static extern uint PowerEnumerate(IntPtr root, ref Guid scheme, ref Guid subgroup, uint access, uint index, out Guid setting, ref uint size);
    [DllImport("powrprof.dll")]
    private static extern uint PowerReadFriendlyName(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, byte[]? buffer, ref uint size);
    [DllImport("powrprof.dll", EntryPoint = "PowerReadFriendlyName")]
    private static extern uint PowerReadSchemeName(IntPtr root, ref Guid scheme, IntPtr subgroup, IntPtr setting, byte[]? buffer, ref uint size);
    [DllImport("powrprof.dll")]
    private static extern uint PowerReadValueUnitsSpecifier(IntPtr root, ref Guid subgroup, ref Guid setting, byte[]? buffer, ref uint size);
    [DllImport("powrprof.dll")]
    private static extern uint PowerReadPossibleFriendlyName(IntPtr root, ref Guid subgroup, ref Guid setting, uint index, byte[]? buffer, ref uint size);
    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid subgroup, ref Guid setting, out uint value);
}
