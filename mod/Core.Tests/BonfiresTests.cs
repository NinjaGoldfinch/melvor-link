using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class BonfiresTests
{
    static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BurningHasTimeLeft()
    {
        BonfireInfo info = Bonfires.Read(active: true, hasTime: true, paused: false, timeLeftMs: 1_800_000, Noon);
        Assert.True(info.Burning);
        Assert.False(info.Paused);
        Assert.Equal(Noon.AddMinutes(30), info.RunsOutAt);
    }

    [Fact]
    public void PausedIsNotBurningAndHasPausedFlag()
    {
        BonfireInfo info = Bonfires.Read(active: true, hasTime: true, paused: true, timeLeftMs: 1_800_000, Noon);
        Assert.False(info.Burning);
        Assert.True(info.Paused);
        Assert.Null(info.RunsOutAt);
    }

    [Theory]
    [InlineData(false, true, false, 60_000)]
    [InlineData(false, true, true, 60_000)]
    [InlineData(true, false, false, 60_000)]
    [InlineData(true, false, true, 60_000)]
    [InlineData(true, true, false, 0)]
    [InlineData(true, true, false, -500)]
    public void OutStatesAreNeitherBurningNorPaused(bool active, bool hasTime, bool paused, double timeLeftMs)
    {
        BonfireInfo info = Bonfires.Read(active, hasTime, paused, timeLeftMs, Noon);
        Assert.False(info.Burning);
        Assert.False(info.Paused);
        Assert.Null(info.RunsOutAt);
    }

    [Fact]
    public void UnusableTimesGiveNullRunsOutAt()
    {
        BonfireInfo nan = Bonfires.Read(true, true, false, double.NaN, Noon);
        Assert.False(nan.Burning);
        Assert.Null(nan.RunsOutAt);

        BonfireInfo posInf = Bonfires.Read(true, true, false, double.PositiveInfinity, Noon);
        Assert.True(posInf.Burning);
        Assert.Null(posInf.RunsOutAt);

        BonfireInfo negInf = Bonfires.Read(true, true, false, double.NegativeInfinity, Noon);
        Assert.False(negInf.Burning);
        Assert.Null(negInf.RunsOutAt);

        BonfireInfo overHundredYears = Bonfires.Read(true, true, false, TimeSpan.FromDays(36526).TotalMilliseconds, Noon);
        Assert.True(overHundredYears.Burning);
        Assert.Null(overHundredYears.RunsOutAt);

        BonfireInfo atHundredYears = Bonfires.Read(true, true, false, TimeSpan.FromDays(36525).TotalMilliseconds, Noon);
        Assert.True(atHundredYears.Burning);
        Assert.Equal(Noon.AddDays(36525), atHundredYears.RunsOutAt);

        BonfireInfo nearMax = Bonfires.Read(true, true, false, 60_000, DateTimeOffset.MaxValue.AddSeconds(-10));
        Assert.True(nearMax.Burning);
        Assert.Null(nearMax.RunsOutAt);
    }
}
