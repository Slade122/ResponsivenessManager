using System.Globalization;
using ResponsivenessManager.Core;

namespace ResponsivenessManager.Tests;

public sealed class ByteUnitsTests
{
    [Theory]
    [InlineData(0d, "0 KB")]
    [InlineData(50d, "<0.1 KB")]
    [InlineData(1024d, "1.0 KB")]
    [InlineData(150_000d, "146 KB")]
    [InlineData(1_048_576d * 2.5, "2.5 MB")]
    [InlineData(1_048_576d * 999, "999 MB")]
    [InlineData(1_048_576d * 1000, "1.0 GB")]
    [InlineData(1_073_741_824d * 64, "64.0 GB")]
    [InlineData(1_099_511_627_776d * 2, "2.0 TB")]
    public void SizeScalesWithoutRawBytes(double bytes, string expected)
    {
        using var _ = new InvariantCulture();
        Assert.Equal(expected, ByteUnits.Size(bytes));
    }

    [Fact]
    public void CallbackLoadUsesPercentWithoutClaimingCpuOrElapsedWait()
    {
        using var _ = new InvariantCulture();
        Assert.Equal("15.00% aggregate callback load", ByteUnits.Quantity(150, "ms/s"));
        Assert.Equal("150.00% aggregate callback load", ByteUnits.Quantity(1500, "ms/s"));
        Assert.Equal("5.00% aggregate callback load -> 15.00% aggregate callback load",
            ByteUnits.Change(50, 150, "ms/s"));
    }

    [Fact]
    public void RatesConvertSourceUnits()
    {
        using var _ = new InvariantCulture();
        Assert.Equal("12.5 MB/s", ByteUnits.Rate(ByteUnits.FromMebibytes(12.5)));
        Assert.Equal("122 KB/s", ByteUnits.Rate(ByteUnits.FromMegabits(1)));
        Assert.Equal("768 MB", ByteUnits.Quantity(768, "MiB"));
        Assert.Equal("244 KB/s", ByteUnits.Quantity(2, "Mb/sample"));
        Assert.Equal("0.50% of time waiting", ByteUnits.Quantity(5, "ms/sample"));
        Assert.Equal("4.00 ms", ByteUnits.Quantity(4, "ms"));
    }

    private sealed class InvariantCulture : IDisposable
    {
        private readonly CultureInfo previous = CultureInfo.CurrentCulture;

        public InvariantCulture() => CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        public void Dispose() => CultureInfo.CurrentCulture = previous;
    }
}
