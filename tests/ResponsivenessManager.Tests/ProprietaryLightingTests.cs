using System.Buffers.Binary;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Tests;

public sealed class ProprietaryLightingTests
{
    [Fact]
    public void CommanderResponsesValidateFramingAndDeviceStatus()
    {
        var response = new byte[97];
        response[2] = 2;
        response[4] = 2;
        response[5] = 11;
        response[6] = 221;
        Assert.Equal(new byte[] { 2, 11, 221 }, CorsairLightingProtocol.Response(response, 2)[..3]);
        Assert.Throws<InvalidDataException>(() => CorsairLightingProtocol.Response(response, 8));
        response[3] = 3;
        Assert.Throws<IOException>(() => CorsairLightingProtocol.Response(response, 2));
    }

    [Fact]
    public void CommanderCountTableRejectsLayoutsThatCannotFitTheFrame()
    {
        var data = new byte[29];
        data[0] = 7;
        for (var index = 0; index < 7; index++)
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(3 + 4 * index), (ushort)(index == 0 ? 29 : 34));
        Assert.Equal(new[] { 29, 34, 34, 34, 34, 34, 34 }, CorsairLightingProtocol.LedCounts(data));
        data[3] = 30;
        Assert.Throws<NotSupportedException>(() => CorsairLightingProtocol.LedCounts(data));
    }

    [Fact]
    public void CommanderColorFrameIsChunkedWithoutLosingColorBytes()
    {
        var frame = CorsairLightingProtocol.SolidFrame([29, 34, 34, 34, 34, 34, 34], 255, 100, 0, 50);
        Assert.Equal(699, frame.Length);
        Assert.Equal(new byte[] { 128, 50, 0 }, frame[..3]);
        var packets = CorsairLightingProtocol.WritePackets(0x22, 0x0012, frame);
        Assert.Equal(new byte[] { 0, 8, 0x0D, 0, 0x22, 0 }, packets[0][..6]);
        Assert.Equal(701, BinaryPrimitives.ReadUInt16LittleEndian(packets[1].AsSpan(4, 2)));
        var reconstructed = packets[1][10..].Concat(packets.Skip(2).SkipLast(1).SelectMany(packet => packet[4..])).Take(frame.Length).ToArray();
        Assert.Equal(frame, reconstructed);
        Assert.Equal(new byte[] { 0, 8, 5, 1 }, packets[^1][..4]);
        Assert.All(packets, packet => Assert.Equal(97, packet.Length));
    }

    [Fact]
    public void LightingBuilderCannotWriteCommanderCoolingEndpoints()
    {
        foreach (var endpoint in new byte[] { 0x60, 0x61, 0x62, 0x17, 0x21 })
            Assert.Throws<ArgumentException>(() => CorsairLightingProtocol.WritePackets(endpoint, 4, new byte[15]));
        Assert.Throws<ArgumentException>(() => CorsairLightingProtocol.WritePackets(0x22, 0x12, new byte[700]));
        Assert.Throws<ArgumentOutOfRangeException>(() => CorsairLightingProtocol.SolidFrame([8, 34, 34, 34, 34, 34, 34], 0, 0, 0, 101));
    }

    [Fact]
    public void MsiAdapterRejectsOtherPciIdentitiesAndNeverBuildsFlashWrites()
    {
        Assert.True(MsiLightingProtocol.Supports(0x268410DE, 0x51031462));
        Assert.False(MsiLightingProtocol.Supports(0x268410DE, 0x51031463));
        Assert.False(MsiLightingProtocol.Supports(0x268510DE, 0x51031462));
        var writes = MsiLightingProtocol.BuildEffect(LedEffect.Static, 255, 100, 0, 50);
        Assert.Contains(new MsiLightingWrite(0x30, 128), writes);
        Assert.Contains(new MsiLightingWrite(0x31, 50), writes);
        Assert.Equal(new MsiLightingWrite(0x22, 0x13), writes[^1]);
        Assert.DoesNotContain(writes, write => write.Register == 0x3F);
        Assert.Throws<NotSupportedException>(() => MsiLightingProtocol.BuildEffect(LedEffect.Breathing, 0, 0, 0, 100));
    }
}
