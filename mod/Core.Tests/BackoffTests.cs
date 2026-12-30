using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class BackoffTests
{
    static double Next(Backoff backoff, double connected = 0, bool refused = false) =>
        backoff.Next(TimeSpan.FromSeconds(connected), refused).TotalSeconds;

    [Theory]
    [InlineData(0.0, new double[] { 4, 8, 16, 30, 30 })]
    [InlineData(0.5, new double[] { 6, 12, 24, 45, 45 })]
    [InlineData(1.0, new double[] { 8, 16, 32, 60, 60 })]
    public void GrowsToSixtyBetweenHalfTheLimitAndTheLimit(double random, double[] pauses)
    {
        var backoff = new Backoff(() => random);
        Assert.Equal(pauses, pauses.Select(_ => Next(backoff)).ToArray());
    }

    [Fact]
    public void GoesBackToTheFirstLimitOnlyAfterSixtySeconds()
    {
        var backoff = new Backoff(() => 1);
        Assert.Equal(8, Next(backoff));
        Assert.Equal(16, Next(backoff, connected: 59.9));
        Assert.Equal(8, Next(backoff, connected: 60));
    }

    [Fact]
    public void ARefusalUsesTheLongestLimitUntilAConnectionLasts()
    {
        var backoff = new Backoff(() => 1);
        Assert.Equal(60, Next(backoff, refused: true));
        Assert.Equal(60, Next(backoff));
        Assert.Equal(60, Next(backoff, connected: 90, refused: true));
        Assert.Equal(8, Next(backoff, connected: 60));
    }

    [Theory]
    [InlineData(0.0, 30)]
    [InlineData(1.0, 60)]
    public void ARefusalPausesBetweenThirtyAndSixtySeconds(double random, double pause) =>
        Assert.Equal(pause, Next(new Backoff(() => random), refused: true));
}
