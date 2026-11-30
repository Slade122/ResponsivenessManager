using System.Buffers.Binary;
using System.Text;
using ResponsivenessManager.Core.Hardware;

namespace ResponsivenessManager.Tests;

public sealed class RamAndLightingSyncTests
{
    private sealed class Device : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task HungDiscoveryStepTimesOutAndReleasesLateDevice()
    {
        var late = new TaskCompletionSource<Device>(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = await Assert.ThrowsAsync<TimeoutException>(() => NativeLighting.Bounded(late.Task, "Test device", TimeSpan.FromMilliseconds(20)));
        Assert.Contains("Test device", error.Message);
        var device = new Device();
        late.SetResult(device);
        for (var wait = 0; wait < 100 && !device.Disposed; wait++) await Task.Delay(10);
        Assert.True(device.Disposed);
    }

    [Fact]
    public void RamIdentityRequiresMatchingChecksumVendorAndTitaniumProduct()
    {
        Assert.Equal(0xF4, CorsairRamProtocol.Crc8(Encoding.ASCII.GetBytes("123456789")));
        var identity = new byte[32];
        BinaryPrimitives.WriteUInt16LittleEndian(identity, 0x1B1C);
        BinaryPrimitives.WriteUInt16LittleEndian(identity.AsSpan(2), 0x0811);
        Assert.Equal(0x0811, CorsairRamProtocol.ValidateIdentity(identity, CorsairRamProtocol.Crc8(identity)));
        Assert.Throws<InvalidDataException>(() => CorsairRamProtocol.ValidateIdentity(identity, 0));
        identity[2] = 0;
        identity[3] = 7;
        Assert.Throws<NotSupportedException>(() => CorsairRamProtocol.ValidateIdentity(identity, CorsairRamProtocol.Crc8(identity)));
    }

    [Fact]
    public void RamEffectsEncodeStaticBrightnessAndOffWithoutFirmwareCommands()
    {
        var packet = CorsairRamProtocol.Effect(LedEffect.Static, 104, 190, 255, 50);
        Assert.Equal(20, packet.Length);
        Assert.Equal(new byte[] { 0x10, 1, 1, 0, 104, 190, 255, 128, 104, 190, 255, 128 }, packet[..12]);
        var off = CorsairRamProtocol.Effect(LedEffect.Off, 255, 255, 255, 100);
        Assert.All(off[4..7], value => Assert.Equal(0, value));
        Assert.Throws<ArgumentOutOfRangeException>(() => CorsairRamProtocol.Effect(LedEffect.Static, 0, 0, 0, 101));
    }

    private static LightingTarget Target(string id, LedEffect[] effects, params string[] zones) =>
        new(id, id, "", zones.Select((zone, index) => new LedZone(zone, (byte)index, 0, 1)).ToArray(), effects);

    [Fact]
    public void RamCommitWaitsThroughTemporaryNackAndBusyWithoutHidingPermanentFailure()
    {
        var responses = new Queue<byte?>([null, 8, 0]);
        var delays = 0;
        CorsairRamProtocol.WaitReady(() => responses.Dequeue(), () => delays++);
        Assert.Equal(2, delays);
        Assert.Throws<TimeoutException>(() => CorsairRamProtocol.WaitReady(() => null, () => { }));
        Assert.Throws<IOException>(() => CorsairRamProtocol.WaitReady(() => throw new IOException("bus failure"), () => { }));
    }

    [Theory]
    [InlineData(LedEffect.Static, 100, 104, 190, 255)]
    [InlineData(LedEffect.Static, 50, 52, 95, 128)]
    [InlineData(LedEffect.Static, 0, 0, 0, 0)]
    [InlineData(LedEffect.Off, 100, 0, 0, 0)]
    public void RamStaticAndOffCommitEveryLedColorAfterModeSettles(LedEffect effect, int brightness,
        byte red, byte green, byte blue)
    {
        var operations = new List<string>();
        CorsairRamProtocol.Apply(effect, 104, 190, 255, brightness, (id, data) =>
        {
            operations.Add($"commit:{id}");
            if (id == 1) Assert.Equal(0x10, data[0]);
            else
            {
                Assert.Equal(48, data.Length);
                for (var led = 0; led < 12; led++)
                    Assert.Equal(new byte[] { red, green, blue, 255 }, data[(led * 4)..((led + 1) * 4)]);
            }
        }, milliseconds => operations.Add($"wait:{milliseconds}"));
        Assert.Equal(new[] { "commit:1", "wait:15", "commit:2" }, operations);
    }

    [Fact]
    public void RamAnimatedEffectsDoNotOverwritePerLedColorsAndCommitFailuresPropagate()
    {
        var committed = new List<byte>();
        CorsairRamProtocol.Apply(LedEffect.Rainbow, 104, 190, 255, 100,
            (id, _) => committed.Add(id), _ => throw new InvalidOperationException("Unexpected color delay."));
        Assert.Equal(new byte[] { 1 }, committed);
        Assert.Throws<IOException>(() => CorsairRamProtocol.Apply(LedEffect.Static, 104, 190, 255, 100,
            (_, _) => throw new IOException("commit failed"), _ => throw new InvalidOperationException("Continued after failure.")));
    }

    [Fact]
    public void RamReadbackRestartsEntireBufferAfterTransientNackAndStillRequiresCrc()
    {
        var expected = Enumerable.Range(0, 20).Select(value => (byte)value).ToArray();
        var attempt = 0;
        var index = 0;
        var waits = 0;
        var actual = CorsairRamProtocol.ReadConfiguration(expected.Length, () => { attempt++; index = 0; },
            register => register == 0x42 ? CorsairRamProtocol.Crc8(expected) :
                attempt == 1 && index == 3 ? null : expected[index++], () => waits++);
        Assert.Equal(expected, actual);
        Assert.Equal(2, attempt);
        Assert.Equal(1, waits);
        Assert.Throws<IOException>(() => CorsairRamProtocol.ReadConfiguration(20, () => { }, _ => null, () => { }));
        Assert.Throws<IOException>(() => CorsairRamProtocol.ReadConfiguration(20, () => { },
            register => register == 0x42 ? (byte)1 : (byte)0, () => { }));
    }

    [Fact]
    public async Task SyncCoversEveryDeviceAndZoneAndRejectsUnsupportedEffectsBeforeWrites()
    {
        LightingTarget[] targets =
        [
            Target("board", [LedEffect.Off, LedEffect.Static, LedEffect.Rainbow], "RGB", "ARGB"),
            Target("ram", [LedEffect.Off, LedEffect.Static], "DIMM1", "DIMM2")
        ];
        var applied = new List<string>();
        Task Apply(LightingTarget target, LedZone zone) { applied.Add($"{target.Id}:{zone.Name}"); return Task.CompletedTask; }
        await Assert.ThrowsAsync<NotSupportedException>(() => LightingSynchronization.ApplyAsync(targets, LedEffect.Rainbow, 100, Apply));
        Assert.Empty(applied);
        await LightingSynchronization.ApplyAsync(targets, LedEffect.Static, 70, Apply);
        Assert.Equal(new[] { "board:RGB", "board:ARGB", "ram:DIMM1", "ram:DIMM2" }, applied);
    }

    [Fact]
    public async Task SyncContinuesOtherZonesButReportsPartialFailure()
    {
        var target = Target("RAM", [LedEffect.Static], "DIMM1", "DIMM2");
        var seen = new List<string>();
        var failure = await Assert.ThrowsAsync<AggregateException>(() => LightingSynchronization.ApplyAsync([target], LedEffect.Static, 100,
            (_, zone) =>
            {
                seen.Add(zone.Name);
                return zone.Name == "DIMM1" ? Task.FromException(new IOException("disconnected")) : Task.CompletedTask;
            }));
        Assert.Equal(new[] { "DIMM1", "DIMM2" }, seen);
        Assert.Contains("RAM / DIMM1", failure.InnerExceptions.Single().Message);
    }
}
