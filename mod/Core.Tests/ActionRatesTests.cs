using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class ActionRatesTests
{
    const string Woodcutting = "MelvorBase:Woodcutting";
    const string Combat = "MelvorBase:Combat";
    static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(100);
    const long Minute = 600;   // ticks of 100 ms

    static long? Read(ActionRate rate, long count, long tick, string target = "Oak", string skill = Woodcutting) =>
        rate.Update(skill, target, count, tick, Tick);

    /// <summary>One reading every 5 seconds, adding <paramref name="each"/> actions each time.</summary>
    static (long Count, long Tick, long? Rate) Play(ActionRate rate, long count, long tick, int readings, long each)
    {
        long? result = null;
        for (int i = 0; i < readings; i++)
        {
            count += each;
            tick += 50;
            result = Read(rate, count, tick);
        }
        return (count, tick, result);
    }

    [Fact]
    public void ASteadyRate()
    {
        var rate = new ActionRate();
        Assert.Null(Read(rate, 0, 0));
        Assert.Equal(1440, Play(rate, 0, 0, 100, 2).Rate);
    }

    [Fact]
    public void NeedsSixtySecondsOfTicks()
    {
        var rate = new ActionRate();
        Read(rate, 0, 0);
        Assert.Null(Read(rate, 10, Minute - 10));
        Assert.Equal(600, Read(rate, 10, Minute));
    }

    [Fact]
    public void ReadingsOlderThanTenMinutesAreDropped()
    {
        var rate = new ActionRate();
        Read(rate, 0, 0);
        var fast = Play(rate, 0, 0, 120, 10);
        Assert.Equal(7200, fast.Rate);
        Assert.Equal(720, Play(rate, fast.Count, fast.Tick, 120, 1).Rate);
        Assert.Equal(121, rate.Kept);
    }

    [Fact]
    public void AStopWithTheTickStandingStillDoesNotCount()
    {
        var rate = new ActionRate();
        Read(rate, 0, 0);
        var before = Play(rate, 0, 0, 20, 1);
        for (int i = 0; i < 100; i++) Assert.Equal(720, Read(rate, before.Count, before.Tick));
        Assert.Equal(720, Play(rate, before.Count, before.Tick, 20, 1).Rate);
    }

    [Fact]
    public void AnUnchangedTickKeepsTheOnlyReadingAsTheBase()
    {
        var rate = new ActionRate();
        Read(rate, 0, 0);
        Read(rate, 5, 0);
        Assert.Equal(600, Read(rate, 10, Minute));
        Assert.Equal(660, Read(rate, 11, Minute));
        Assert.Equal(2, rate.Kept);
    }

    [Fact]
    public void HoursOfflineCountWholeUntilNewReadingsCoverTenMinutes()
    {
        var rate = new ActionRate();
        Read(rate, 0, 0);
        // Three hours in one reading, at 100 an hour.
        Assert.Equal(100, Read(rate, 300, 180 * Minute));
        var soon = Play(rate, 300, 180 * Minute, 60, 5);
        Assert.Equal(195, soon.Rate);   // 600 in 3 hours 5 minutes
        Assert.Equal(3600, Play(rate, soon.Count, soon.Tick, 60, 5).Rate);
    }

    [Fact]
    public void AnotherTargetOrSkillStartsAfresh()
    {
        var rate = new ActionRate();
        Read(rate, 0, 0);
        Assert.NotNull(Read(rate, 10, Minute));
        Assert.Null(Read(rate, 20, 2 * Minute, "Willow"));
        Assert.Equal(300, Read(rate, 25, 3 * Minute, "Willow"));
        Assert.Null(Read(rate, 30, 4 * Minute, "Willow", "MelvorBase:Mining"));
    }

    [Fact]
    public void ATickOrCountThatGoesBackwardsStartsAfresh()
    {
        var rate = new ActionRate();
        Read(rate, 0, 5 * Minute);
        Assert.NotNull(Read(rate, 10, 6 * Minute));
        Assert.Null(Read(rate, 20, Minute));
        Assert.Equal(300, Read(rate, 25, 2 * Minute));
        Assert.Null(Read(rate, 1, 3 * Minute));
        Assert.Equal(1, rate.Kept);
    }

    [Fact]
    public void NoActionIsNull()
    {
        var rate = new ActionRate();
        Read(rate, 7, 0);
        Assert.Null(Read(rate, 7, 5 * Minute));
    }

    [Fact]
    public void AMissingCountTickOrTickLengthForgetsTheReadings()
    {
        foreach ((long? count, long? tick, TimeSpan length) in new (long?, long?, TimeSpan)[]
        {
            (null, Minute, Tick), (10, null, Tick), (10, Minute, TimeSpan.Zero),
        })
        {
            var rate = new ActionRate();
            Read(rate, 0, 0);
            Assert.Null(rate.Update(Woodcutting, "Oak", count, tick, length));
            Assert.Equal(0, rate.Kept);
        }
    }

    [Fact]
    public void ATickLengthThatDoesNotDivideTenMinutes()
    {
        var length = TimeSpan.FromMilliseconds(70);
        var rate = new ActionRate();
        long? result = null;
        // 1,000 ticks are 70 seconds, and 10 actions in them are 514 an hour.
        for (int i = 0; i <= 30; i++) result = rate.Update(Woodcutting, "Oak", i * 10, i * 1000, length);
        Assert.Equal(514, result);
        Assert.Equal(10, rate.Kept);   // the base is 630 seconds old, the next one 560
    }

    [Fact]
    public void TheReadingsKeptHaveALimit()
    {
        var rate = new ActionRate();
        long? result = null;
        for (int i = 0; i <= 2000; i++)
        {
            result = rate.Update(Woodcutting, "Oak", i, i * 1_000_000L, TimeSpan.FromTicks(1));
            Assert.InRange(rate.Kept, 1, ActionRate.MaxReadings);
        }
        Assert.Equal(ActionRate.MaxReadings, rate.Kept);
        Assert.Equal(36000, result);
        // The first reading is still the base: 2,000 actions in 400 seconds.
        Assert.Equal(18000, rate.Update(Woodcutting, "Oak", 2000, 4_000_000_000L, TimeSpan.FromTicks(1)));
    }

    [Fact]
    public void ARateOutsideALongIsNull()
    {
        var rate = new ActionRate();
        Read(rate, 0, 0);
        Assert.Null(Read(rate, long.MaxValue, Minute));
        var longest = new ActionRate();
        longest.Update(Woodcutting, "Oak", 0, long.MinValue, TimeSpan.MaxValue);
        Assert.Equal(0, longest.Update(Woodcutting, "Oak", 1, long.MaxValue, TimeSpan.MaxValue));
        var fits = new ActionRate();
        fits.Update(Woodcutting, "Oak", 0, 0, TimeSpan.FromHours(1));
        Assert.Equal(long.MaxValue, fits.Update(Woodcutting, "Oak", long.MaxValue, 1, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void SubActionsAreNotCountedAndKillsOnlyInAFight()
    {
        var counter = new ActionCounter { WatchesActions = true, WatchesKills = true };
        counter.ActionDone(isSubAction: true);
        counter.ActionDone(isSubAction: false);
        counter.ActionDone(isSubAction: false);
        counter.EnemyKilled();
        Assert.Equal(2, counter.Count(Woodcutting));
        Assert.Equal(1, counter.Count(Combat));
    }

    [Fact]
    public void ASourceThatIsNotWatchedGivesNull()
    {
        var kills = new ActionCounter { WatchesKills = true };
        Assert.Null(kills.Count(Woodcutting));
        Assert.Equal(0, kills.Count(Combat));
        var actions = new ActionCounter { WatchesActions = true };
        Assert.Null(actions.Count(Combat));
        Assert.Equal(0, actions.Count(Woodcutting));
    }

    [Fact]
    public void AddsFromSeveralThreadsAreAllCounted()
    {
        const int Threads = 4, Each = 1_000_000;
        var counter = new ActionCounter { WatchesActions = true, WatchesKills = true };
        using var start = new Barrier(Threads);
        var threads = Enumerable.Range(0, Threads).Select(_ => new Thread(() =>
        {
            start.SignalAndWait();
            for (int i = 0; i < Each; i++)
            {
                counter.ActionDone(isSubAction: false);
                counter.EnemyKilled();
            }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Assert.Equal(Threads * Each, counter.Count(Woodcutting));
        Assert.Equal(Threads * Each, counter.Count(Combat));
    }

    [Fact]
    public void TheExamplesRate()
    {
        var rate = new ActionRate();
        Read(rate, 0, 0, "Example Enemy", Combat);
        Assert.Equal(240, Read(rate, 20, 5 * Minute, "Example Enemy", Combat));
    }
}
