using System.Buffers.Binary;

namespace ResponsivenessManager.Core.Hardware;

public static class CorsairLightingProtocol
{
    public static byte[] Command(byte operation, byte parameter, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > 93) throw new ArgumentOutOfRangeException(nameof(payload));
        var report = new byte[97];
        report[1] = 8;
        report[2] = operation;
        report[3] = parameter;
        payload.CopyTo(report.AsSpan(4));
        return report;
    }

    public static byte[] Response(byte[] report, byte operation)
    {
        if (report.Length != 97 || report[0] != 0 || report[1] != 0 || report[2] != operation)
            throw new InvalidDataException("Unexpected Commander CORE response.");
        if (report[3] != 0) throw new IOException($"Commander CORE rejected command {operation:X2} (status {report[3]:X2}).");
        return report[4..];
    }

    public static int[] LedCounts(byte[] data)
    {
        if (data.Length < 29 || data[0] != 7) throw new InvalidDataException("Unsupported Commander CORE lighting layout.");
        var counts = Enumerable.Range(0, 7).Select(index => (int)BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(3 + 4 * index, 2))).ToArray();
        if (counts[0] > 29 || counts.Skip(1).Any(count => count > 34))
            throw new NotSupportedException("Commander CORE LED counts exceed the supported RGB frame.");
        return counts;
    }

    public static byte[] SolidFrame(int[] counts, byte red, byte green, byte blue, int brightness)
    {
        if (counts.Length != 7 || counts[0] is < 0 or > 29 || counts.Skip(1).Any(count => count is < 0 or > 34))
            throw new ArgumentException("Unsupported Commander CORE lighting layout.", nameof(counts));
        if (brightness is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(brightness));
        var frame = new byte[3 * (counts[0] + 6 * 34)];
        var scaled = new byte[] { (byte)((red * brightness + 50) / 100), (byte)((green * brightness + 50) / 100), (byte)((blue * brightness + 50) / 100) };
        for (var led = 0; led < frame.Length / 3; led++) scaled.CopyTo(frame, led * 3);
        return frame;
    }

    public static byte[][] WritePackets(byte endpoint, ushort type, byte[] data)
    {
        if (endpoint != 0x1E && endpoint != 0x22) throw new ArgumentException("Only lighting endpoints may be written.", nameof(endpoint));
        if ((endpoint == 0x1E && (type != 0x000D || data.Length != 15 || data[0] != 7)) ||
            (endpoint == 0x22 && (type != 0x0012 || data.Length is < 612 or > 699)))
            throw new ArgumentException("Invalid Commander CORE lighting payload.");
        var packets = new List<byte[]> { Command(0x0D, 0, [endpoint, 0]) };
        var offset = 0;
        while (offset < data.Length)
        {
            var first = offset == 0;
            var count = Math.Min(first ? 87 : 93, data.Length - offset);
            var payload = new byte[count + (first ? 6 : 0)];
            if (first)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(payload, checked((ushort)(data.Length + 2)));
                BinaryPrimitives.WriteUInt16LittleEndian(payload.AsSpan(4), type);
            }
            data.AsSpan(offset, count).CopyTo(payload.AsSpan(first ? 6 : 0));
            packets.Add(Command(first ? (byte)6 : (byte)7, 0, payload));
            offset += count;
        }
        packets.Add(Command(5, 1, []));
        return packets.ToArray();
    }
}
