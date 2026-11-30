namespace ResponsivenessManager.Core.Hardware;

public enum LedEffect { Off = 0, Static = 1, Breathing = 2, Spectrum = 4, Rainbow = 5 }

public sealed record LedZone(string Name, byte EffectChannel, int ColorOffset, int ColorCount);

public static class AuraLightingProtocol
{
    // ASUS HID protocol: report EC, firmware query 82, configuration query B0,
    // effect 35, color 36. Runtime effects need no flash-save (3F) command.
    public static LedZone[] ParseConfiguration(byte[] response, string firmware)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response.Length != 65 || response[0] != 0xEC || response[1] != 0x30)
            throw new InvalidDataException("Invalid ASUS lighting configuration response.");
        if (string.IsNullOrWhiteSpace(firmware) ||
            !(firmware.StartsWith("AURA", StringComparison.Ordinal) || firmware.StartsWith("AULA", StringComparison.Ordinal)))
            throw new NotSupportedException($"Unrecognized ASUS lighting firmware: {firmware}.");
        var addressable = response[4 + 0x02];
        var fixedColors = response[4 + 0x1B];
        if (addressable > 8 || fixedColors + addressable is 0 or > 16)
            throw new NotSupportedException("ASUS lighting layout exceeds the supported effect-color table.");
        var channelsFromZero = firmware.StartsWith("AULA3-AR32", StringComparison.Ordinal);
        var zones = new List<LedZone>();
        if (fixedColors > 0)
            zones.Add(new("Motherboard / RGB headers", channelsFromZero ? addressable : (byte)0, 0, fixedColors));
        for (byte index = 0; index < addressable; index++)
            zones.Add(new($"Addressable header {index + 1}", (byte)(index + (!channelsFromZero && fixedColors > 0 ? 1 : 0)), fixedColors + index, 1));
        return zones.ToArray();
    }

    public static byte[][] BuildEffect(LedZone zone, LedEffect effect, byte red, byte green, byte blue, int brightness)
    {
        if (!Enum.IsDefined(effect)) throw new ArgumentOutOfRangeException(nameof(effect));
        if (brightness is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(brightness));
        if (zone.EffectChannel > 8 || zone.ColorOffset < 0 || zone.ColorCount < 1 || zone.ColorOffset + zone.ColorCount > 16)
            throw new ArgumentException("Unsupported lighting zone.", nameof(zone));
        if (brightness != 100 && effect is LedEffect.Spectrum or LedEffect.Rainbow)
            throw new ArgumentException("Firmware rainbow effects do not support brightness scaling.");

        var color = new byte[65];
        color[0] = 0xEC;
        color[1] = 0x36;
        var mask = ((1 << zone.ColorCount) - 1) << zone.ColorOffset;
        color[2] = (byte)(mask >> 8);
        color[3] = (byte)mask;
        for (var index = zone.ColorOffset; index < zone.ColorOffset + zone.ColorCount; index++)
        {
            color[5 + index * 3] = (byte)((red * brightness + 50) / 100);
            color[6 + index * 3] = (byte)((green * brightness + 50) / 100);
            color[7 + index * 3] = (byte)((blue * brightness + 50) / 100);
        }
        var mode = new byte[65];
        mode[0] = 0xEC;
        mode[1] = 0x35;
        mode[2] = zone.EffectChannel;
        mode[5] = (byte)effect;
        return [mode, color];
    }
}
