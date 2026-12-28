using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class BackoffTests
{
    static double Next(Backoff backoff, double connected = 0, bool refused = false) =>
        backoff.Next(TimeSpan.FromSeconds(connected), refused).TotalSeconds;

    [Theory]
    [InlineData(0.0, new double[] { 2, 2, 4, 8, 16, 30, 30 })]
    [InlineData(0.5, new double[] { 2, 3, 6, 12, 24, 45, 45 })]
    [InlineData(1.0, new double[] { 2, 4, 8, 16, 32, 60, 60 })]
    public void GrowsToSixtyBetweenHalfTheLimitAndTheLimit(double random, double[] pauses)
    {
        var backoff = new Backoff(() => random);
        Assert.Equal(pauses, pauses.Select(_ => Next(backoff)).ToArray());
    }

    [Fact]
    public void GoesBackToTwoOnlyAfterSixtySeconds()
    {
        var backoff = new Backoff(() => 1);
        Assert.Equal(2, Next(backoff));
        Assert.Equal(4, Next(backoff, connected: 59.9));
        Assert.Equal(2, Next(backoff, connected: 60));
    }

    [Fact]
    public void ARefusalUsesTheLongestLimitUntilAConnectionLasts()
    {
        var backoff = new Backoff(() => 1);
        Assert.Equal(60, Next(backoff, refused: true));
        Assert.Equal(60, Next(backoff));
        Assert.Equal(60, Next(backoff, connected: 90, refused: true));
        Assert.Equal(2, Next(backoff, connected: 60));
    }
}
