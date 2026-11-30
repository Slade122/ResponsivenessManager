using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Tests;

public sealed class AuraLightingProtocolTests
{
    private static byte[] Configuration(int fixedColors, int addressable)
    {
        var response = new byte[65];
        response[0] = 0xEC;
        response[1] = 0x30;
        response[4 + 0x02] = (byte)addressable;
        response[4 + 0x1B] = (byte)fixedColors;
        return response;
    }

    [Theory]
    [InlineData("AURA-MB", 0, 1)]
    [InlineData("AULA3-AR32", 3, 0)]
    public void FirmwareLayoutDeterminesEffectChannelsAndColorOffsets(string firmware, int boardChannel, int firstArgbChannel)
    {
        var zones = AuraLightingProtocol.ParseConfiguration(Configuration(4, 3), firmware);
        Assert.Equal(4, zones.Length);
        Assert.Equal(boardChannel, zones[0].EffectChannel);
        Assert.Equal(firstArgbChannel, zones[1].EffectChannel);
        Assert.Equal(4, zones[1].ColorOffset);
        Assert.Equal(6, zones[3].ColorOffset);
    }

    [Fact]
    public void InvalidConfigurationAndUnknownFirmwareAreRejected()
    {
        Assert.Throws<InvalidDataException>(() => AuraLightingProtocol.ParseConfiguration(new byte[65], "AURA-MB"));
        Assert.Throws<NotSupportedException>(() => AuraLightingProtocol.ParseConfiguration(Configuration(1, 1), "unknown"));
        Assert.Throws<NotSupportedException>(() => AuraLightingProtocol.ParseConfiguration(Configuration(16, 1), "AURA-MB"));
        Assert.Throws<NotSupportedException>(() => AuraLightingProtocol.ParseConfiguration(Configuration(0, 0), "AURA-MB"));
    }

    [Fact]
    public void EffectTargetsOnlySelectedColorSlotsAndScalesBrightnessWithoutFlashSave()
    {
        var reports = AuraLightingProtocol.BuildEffect(new("Header 2", 2, 9, 2), LedEffect.Static, 255, 100, 0, 50);
        Assert.Equal(new byte[] { 0xEC, 0x35, 2, 0, 0, 1 }, reports[0][..6]);
        var color = reports[1];
        Assert.Equal(new byte[] { 0xEC, 0x36, 0x06, 0x00, 0x00 }, color[..5]);
        Assert.All(color[5..32], value => Assert.Equal(0, value));
        Assert.Equal(new byte[] { 128, 50, 0, 128, 50, 0 }, color[32..38]);
        Assert.All(color[38..], value => Assert.Equal(0, value));
        Assert.DoesNotContain(reports, report => report[1] == 0x3F);
    }

    [Fact]
    public void UnsupportedEffectBrightnessAndOutOfBoundsZonesAreRejected()
    {
        var zone = new LedZone("Board", 0, 0, 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => AuraLightingProtocol.BuildEffect(zone, (LedEffect)99, 0, 0, 0, 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => AuraLightingProtocol.BuildEffect(zone, LedEffect.Static, 0, 0, 0, -1));
        Assert.Throws<ArgumentException>(() => AuraLightingProtocol.BuildEffect(zone, LedEffect.Rainbow, 0, 0, 0, 50));
        Assert.Throws<ArgumentException>(() => AuraLightingProtocol.BuildEffect(zone with { ColorOffset = 16 }, LedEffect.Static, 0, 0, 0, 100));
    }
}
