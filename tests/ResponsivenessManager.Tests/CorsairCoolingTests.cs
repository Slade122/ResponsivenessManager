using System.Buffers.Binary;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Tests;

public sealed class CorsairCoolingTests
{
    [Fact]
    public void TelemetryExposesOnlyConnectedChannelsAndKeepsPumpMapping()
    {
        byte[] connected = [7, 7, 3, 1, 7, 1, 1, 1];
        var speeds = new byte[15];
        speeds[0] = 7;
        for (var index = 0; index < 7; index++)
            BinaryPrimitives.WriteUInt16LittleEndian(speeds.AsSpan(1 + index * 2), (ushort)(1000 + index * 100));
        Assert.Equal(new[] { (0, 1000), (1, 1100), (3, 1300) }, CorsairCoolingProtocol.Fans(connected, speeds));
        Assert.Throws<InvalidDataException>(() => CorsairCoolingProtocol.Fans(connected, speeds[..10]));
        connected[1] = 0xFF;
        Assert.Throws<InvalidDataException>(() => CorsairCoolingProtocol.Fans(connected, speeds));
        Assert.Equal(new double?[] { 32.5, null }, CorsairCoolingProtocol.Temperatures([2, 0, 0x45, 1, 1, 0, 0]));
    }

    [Fact]
    public void SoftwareDutyWritesOnlyRequestedChannelsAndNeverStoredProfiles()
    {
        var packets = CorsairCoolingProtocol.WritePackets(new Dictionary<int, double> { [6] = 90, [3] = 60 });
        Assert.Equal(0x18, packets[0][4]);
        var data = packets[1];
        Assert.Equal(7, BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(8)));
        Assert.Equal(new byte[] { 2, 3, 0, 60, 0, 6, 0, 90, 0 }, data[10..19]);
        Assert.Equal(new byte[] { 0, 8, 5, 1 }, packets[2][..4]);
        Assert.Equal(3, packets.Length);
    }

    [Theory]
    [InlineData(0, 49)]
    [InlineData(1, 29)]
    [InlineData(7, 100)]
    [InlineData(2, 101)]
    [InlineData(2, double.NaN)]
    public void UnsafePumpFanAndUnknownChannelsAreRejected(int channel, double duty)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CorsairCoolingProtocol.WritePackets(new Dictionary<int, double> { [channel] = duty }));
    }
}
