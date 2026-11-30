using ResponsivenessManager.Core.Collectors;

namespace ResponsivenessManager.Tests;

public sealed class MouseInputTimingTests
{
    [Fact]
    public void UsesMatchingMessageTimeAndReturnsDeviceReadToQueueOnly()
    {
        var result = MouseInputTiming.Pair([new(100_000, 42)],
            [new(99_000, 42), new(99_750, 43)], [97_500, 99_500], 0, 1_000_000);

        Assert.Equal(1.5, Assert.Single(result));
    }

    [Fact]
    public void RejectsIncompleteOrAmbiguousObservations()
    {
        Assert.Empty(MouseInputTiming.Pair([new(100_000, 10)], [new(98_000, 10)], [97_000], 80_000, 1_000_000));
        Assert.Empty(MouseInputTiming.Pair([new(100_000, 10)], [new(98_000, 10)], [97_000, 97_500], 0, 1_000_000));
        Assert.Empty(MouseInputTiming.Pair([new(100_000, 10)], [new(98_000, 10), new(99_000, 10)], [97_000], 0, 1_000_000));
        Assert.Empty(MouseInputTiming.Pair([new(100_000, 10), new(101_000, 11)],
            [new(98_000, 10), new(99_000, 11)], [97_000], 0, 1_000_000));
    }
}
