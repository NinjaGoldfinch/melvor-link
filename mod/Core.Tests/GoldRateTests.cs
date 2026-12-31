using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class GoldRateTests
{
    static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    /// <summary>Samples that add up to <paramref name="total"/>, one for each second.</summary>
    static GoldReading Reading(long price, long total, int seconds = 600)
    {
        long[] samples = new long[seconds];
        samples[0] = total;
        return new GoldReading(price, samples);
    }

    static long? PerHour(params GoldReading[] readings) => GoldRate.PerHour(Second, readings);

    [Fact]
    public void CoinsOnly() => Assert.Equal(6000, PerHour(Reading(1, 1000)));

    [Fact]
    public void ItemsOnly() => Assert.Equal(1200, PerHour(Reading(20, 10)));

    [Fact]
    public void CoinsAndItemsTogether() => Assert.Equal(7200, PerHour(Reading(1, 1000), Reading(20, 10)));

    [Fact]
    public void ItemsUsedUpCountBelowZero()
    {
        Assert.Equal(900, PerHour(Reading(20, 10), Reading(5, -10)));
        Assert.Equal(-1800, PerHour(Reading(20, 10), Reading(50, -10)));
    }

    [Fact]
    public void AnotherCurrencyAndAPriceOfZeroAddNothing()
    {
        Assert.Equal(25, GoldRate.Price("MelvorBase:GoldPieces", 25));
        Assert.Equal(0, GoldRate.Price("MelvorBase:SlayerCoins", 25));
        Assert.Equal(0, GoldRate.Price(null, 25));
        Assert.Null(PerHour(Reading(0, 500)));
        Assert.Equal(6000, PerHour(Reading(1, 1000), Reading(0, 500)));
    }

    [Fact]
    public void AnExactBalanceIsZero() => Assert.Equal(0, PerHour(Reading(1, 100), Reading(10, -10)));

    [Fact]
    public void NothingGainedOrUsedIsNull()
    {
        Assert.Null(PerHour());
        Assert.Null(PerHour(Reading(5, 0)));
        Assert.Null(PerHour(new GoldReading(5, [])));
    }

    [Fact]
    public void NeedsSixtySecondsOfSamples()
    {
        Assert.Null(PerHour(Reading(1, 100, 59)));
        Assert.Equal(6000, PerHour(Reading(1, 100, 60)));
        Assert.Null(GoldRate.PerHour(TimeSpan.Zero, [Reading(1, 100)]));
    }

    [Fact]
    public void RoundsToAWholeNumber()
    {
        Assert.Equal(5, GoldRate.PerHour(Hour / 2 * 3, [new GoldReading(1, [7])]));
        Assert.Equal(-5, GoldRate.PerHour(Hour / 2 * 3, [new GoldReading(1, [-7])]));
        Assert.Equal(2, GoldRate.PerHour(Hour * 2, [new GoldReading(1, [5])]));
        Assert.Equal(-2, GoldRate.PerHour(Hour * 2, [new GoldReading(1, [-5])]));
    }

    [Fact]
    public void VeryLargeNumbersThatCancelStayExact() =>
        Assert.Equal(7, GoldRate.PerHour(Hour, [
            new GoldReading(long.MaxValue, [long.MaxValue]),
            new GoldReading(-long.MaxValue, [long.MaxValue]),
            new GoldReading(1, [7]),
        ]));

    [Fact]
    public void ARateOutsideALongIsNull()
    {
        var most = new GoldReading(1, [long.MaxValue]);
        Assert.Equal(long.MaxValue, GoldRate.PerHour(Hour, [most]));
        Assert.Null(GoldRate.PerHour(Hour, [most, new GoldReading(1, [1])]));
        var least = new GoldReading(1, [long.MinValue]);
        Assert.Equal(long.MinValue, GoldRate.PerHour(Hour, [least]));
        Assert.Null(GoldRate.PerHour(Hour, [least, new GoldReading(1, [-1])]));
        Assert.Null(PerHour(Reading(long.MaxValue, long.MaxValue)));
    }

    [Fact]
    public void TheExamplesRate() => Assert.Equal(14250, PerHour(Reading(19, 125)));
}
