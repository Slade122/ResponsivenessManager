using System.Buffers.Binary;

namespace ResponsivenessManager.Core.Hardware;

public static class CorsairCoolingProtocol
{
    public static (int Channel, int Rpm)[] Fans(byte[] connected, byte[] speeds)
    {
        if (connected.Length < 1 || connected[0] is < 1 or > 7 || speeds.Length < 1 ||
            speeds[0] != connected[0] || connected.Length < connected[0] + 1 || speeds.Length < 1 + connected[0] * 2)
            throw new InvalidDataException("Invalid Commander CORE fan telemetry.");
        var fans = new List<(int, int)>();
        for (var channel = 0; channel < connected[0]; channel++)
        {
            if (connected[channel + 1] is not (1 or 3 or 7))
                throw new InvalidDataException("Unknown Commander CORE fan connection status.");
            if (connected[channel + 1] is 3 or 7)
                fans.Add((channel, BinaryPrimitives.ReadUInt16LittleEndian(speeds.AsSpan(1 + channel * 2))));
        }
        return fans.ToArray();
    }

    public static double?[] Temperatures(byte[] data)
    {
        if (data.Length < 1 || data[0] is < 1 or > 4 || data.Length < 1 + data[0] * 3)
            throw new InvalidDataException("Invalid Commander CORE temperature telemetry.");
        var temperatures = new double?[data[0]];
        for (var index = 0; index < temperatures.Length; index++)
        {
            if (data[1 + index * 3] != 0) continue;
            var value = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2 + index * 3)) / 10.0;
            if (value is > 0 and <= 125) temperatures[index] = value;
        }
        return temperatures;
    }

    public static byte[] SoftwareDuty(IReadOnlyDictionary<int, double> duties)
    {
        if (duties.Count is < 1 or > 7) throw new ArgumentException("Select connected Commander CORE channels.");
        var payload = new byte[1 + duties.Count * 4];
        payload[0] = (byte)duties.Count;
        var offset = 1;
        foreach (var (channel, duty) in duties.OrderBy(pair => pair.Key))
        {
            if (channel is < 0 or > 6 || !double.IsFinite(duty) || duty < (channel == 0 ? 50 : 30) || duty > 100)
                throw new ArgumentOutOfRangeException(nameof(duties), "Unsafe Commander CORE channel or duty.");
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(offset), (ushort)channel);
            BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(offset + 2), (ushort)Math.Round(duty));
            offset += 4;
        }
        return payload;
    }

    public static byte[][] WritePackets(IReadOnlyDictionary<int, double> duties)
    {
        var data = SoftwareDuty(duties);
        var payload = new byte[6 + data.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(payload, (ushort)(data.Length + 2));
        BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4), 7);
        data.CopyTo(payload, 6);
        return
        [
            CorsairLightingProtocol.Command(0x0D, 0, [0x18, 0]),
            CorsairLightingProtocol.Command(6, 0, payload),
            CorsairLightingProtocol.Command(5, 1, [])
        ];
    }
}
