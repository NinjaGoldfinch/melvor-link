using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class SupplyTimesTests
{
    static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    static DateTimeOffset At(double minutes) => Noon.AddMinutes(minutes);

    static Snapshot Fight(
        double minutes, int food, SpellInfo? spell = null, string foodId = "food", string character = "one") =>
        new(At(minutes), "running", character, null,
            new CombatInfo(10, 10, new Supply(foodId, food), null, spell), null, null, null);

    static DateTimeOffset? Food(SupplyTimes times, double minutes, int food, string foodId = "food", string character = "one") =>
        times.Update(Fight(minutes, food, null, foodId, character)).Combat!.Food!.RunsOutAt;

    /// <summary>Feeds one food a minute, from the first minute to the last, and returns the last answer.</summary>
    static DateTimeOffset? Steady(SupplyTimes times, int from, int to, int start = 100)
    {
        DateTimeOffset? result = null;
        for (int m = from; m <= to; m++) result = Food(times, m, start - (m - from));
        return result;
    }

    static SpellInfo Spell(int air, int mind, string id = "spell") =>
        new(id, [new RuneSupply("air", 4, air), new RuneSupply("mind", 1, mind)]);

    static IReadOnlyList<RuneSupply> Runes(SupplyTimes times, double minutes, SpellInfo spell) =>
        times.Update(Fight(minutes, 1, spell)).Combat!.Spell!.Runes;

    [Fact]
    public void SteadyUseGivesTheTimeLeft() =>
        Assert.Equal(At(10 + 90), Steady(new SupplyTimes(), 0, 10));

    [Fact]
    public void UseInBurstsIsAveraged()
    {
        var times = new SupplyTimes();
        Food(times, 0, 100);
        Food(times, 2, 95);
        Food(times, 8, 95);
        Assert.Equal(At(10 + 90), Food(times, 10, 90));
    }

    [Fact]
    public void ARestockDoesNotHideTheUse()
    {
        var times = new SupplyTimes();
        Food(times, 0, 100);
        Food(times, 4, 95);
        Food(times, 5, 500);
        Assert.Equal(At(10 + 495), Food(times, 10, 495));   // 5 used before the restock and 5 after
    }

    [Fact]
    public void NoUseIsNull()
    {
        var times = new SupplyTimes();
        for (int m = 0; m <= 60; m++) Assert.Null(Food(times, m, 100));
    }

    [Fact]
    public void TenMinutesOfReadingsAreNeeded()
    {
        var times = new SupplyTimes();
        Food(times, 0, 100);
        Assert.Null(Food(times, 9, 91));
        Assert.Equal(At(10 + 90), Food(times, 10, 90));
    }

    [Fact]
    public void AnotherItemStartsAgain()
    {
        var times = new SupplyTimes();
        Steady(times, 0, 10);
        Assert.Null(Food(times, 11, 50, "other"));
        Assert.Null(Food(times, 20, 41, "other"));
        Assert.Equal(At(21 + 40), Food(times, 21, 40, "other"));
    }

    [Fact]
    public void CombatStoppingStartsAgain()
    {
        var times = new SupplyTimes();
        Steady(times, 0, 10);
        times.Update(Fight(11, 89) with { Combat = null });
        Assert.Null(Food(times, 12, 88));
    }

    [Fact]
    public void AnotherCharacterStartsAgain()
    {
        var times = new SupplyTimes();
        Steady(times, 0, 10);
        Assert.Null(Food(times, 11, 89, character: "two"));
    }

    [Fact]
    public void UseOlderThanAnHourNoLongerCounts()
    {
        var times = new SupplyTimes();
        Steady(times, 0, 10);
        for (int m = 20; m <= 70; m += 10) Food(times, m, 90);
        Assert.Null(Food(times, 71, 90));
    }

    [Fact]
    public void AGapOfOverAnHourStartsAgain()
    {
        var times = new SupplyTimes();
        Steady(times, 0, 10);
        Assert.Null(Food(times, 71, 50));
    }

    [Fact]
    public void AClockSetBackStartsAgain()
    {
        var times = new SupplyTimes();
        Steady(times, 0, 10);
        Assert.Null(Food(times, 5, 89));
        Assert.Equal(At(15 + 79), Food(times, 15, 79));
    }

    [Fact]
    public void NothingIsKeptWhileSettling()
    {
        var times = new SupplyTimes(TimeSpan.FromSeconds(30));
        Assert.Null(Food(times, 0, 10_000));
        Assert.Null(Food(times, 0.25, 100));   // offline progress is applied
        Assert.Null(Food(times, 0.5, 100));
        Assert.Null(Food(times, 10, 91));
        Assert.Equal(At(10.5 + 90), Food(times, 10.5, 90));
    }

    [Fact]
    public void TheCostlierRuneRunsOutFirst()
    {
        var times = new SupplyTimes();
        Runes(times, 0, Spell(240, 110));
        IReadOnlyList<RuneSupply> runes = Runes(times, 10, Spell(200, 100));
        Assert.Equal([At(10 + 50), At(10 + 100)], runes.Select(r => r.RunsOutAt!.Value));
    }

    [Fact]
    public void AnotherSpellForgetsTheRunes()
    {
        var times = new SupplyTimes();
        Runes(times, 0, Spell(240, 110));
        Runes(times, 10, Spell(200, 100));
        Assert.All(Runes(times, 11, Spell(196, 99, "other")), r => Assert.Null(r.RunsOutAt));
    }

    [Fact]
    public void RunesTooFewForACastAreRunOut()
    {
        var times = new SupplyTimes();
        Runes(times, 0, Spell(43, 20));
        Assert.Equal(At(10), Runes(times, 10, Spell(3, 10))[0].RunsOutAt);
    }

    [Fact]
    public void ACostOfNothingDoesNotDivide()
    {
        var times = new SupplyTimes();
        Runes(times, 0, new SpellInfo("spell", [new RuneSupply("air", 0, 20)]));
        IReadOnlyList<RuneSupply> runes = Runes(times, 10, new SpellInfo("spell", [new RuneSupply("air", 0, 10)]));
        Assert.Equal(At(20), runes[0].RunsOutAt);
    }

    [Fact]
    public void ATimeTooFarAheadIsNull()
    {
        var times = new SupplyTimes();
        Food(times, 0, int.MaxValue);
        Assert.Null(Food(times, 10, int.MaxValue - 1));
    }
}
