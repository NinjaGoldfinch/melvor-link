using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class SupplyTimesTests
{
    static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
    static readonly IReadOnlyDictionary<string, long> NoUses = new Dictionary<string, long>();

    static DateTimeOffset At(double minutes) => Noon.AddMinutes(minutes);

    static Snapshot Fight(
        double minutes, int food, SpellInfo? spell = null, string foodId = "food", string character = "one",
        Supply? ammo = null) =>
        new(At(minutes), "running", character, null,
            new CombatInfo(10, 10, new Supply(foodId, food), ammo, spell), null, null, null);

    static DateTimeOffset? Food(
        SupplyTimes times, double minutes, int food, long used = 0, string foodId = "food", string character = "one") =>
        times.Update(Fight(minutes, food, null, foodId, character), new Dictionary<string, long> { [foodId] = used })
            .Combat!.Food!.RunsOutAt;

    static DateTimeOffset? Ammo(SupplyTimes times, double minutes, string id, int quantity, long used) =>
        times.Update(Fight(minutes, 1, ammo: new Supply(id, quantity)), new Dictionary<string, long> { [id] = used })
            .Combat!.Ammo!.RunsOutAt;

    /// <summary>Feeds one food a minute, from the first minute to the last, and returns the last answer.</summary>
    static DateTimeOffset? Steady(SupplyTimes times, int from, int to, int start = 100, long startUsed = 0)
    {
        DateTimeOffset? result = null;
        for (int m = from; m <= to; m++) result = Food(times, m, start - (m - from), startUsed + (m - from));
        return result;
    }

    /// <summary>Feeds the same quantity and use every 15 seconds, up to but not at the last minute, expecting no answer.</summary>
    static void Unused(SupplyTimes times, double from, double to, int food, long used = 0)
    {
        for (double m = from; m < to; m += 0.25) Assert.Null(Food(times, m, food, used));
    }

    static SpellInfo Spell(int air, int mind, string id = "spell") =>
        new(id, [new RuneSupply("air", 4, air), new RuneSupply("mind", 1, mind)]);

    static IReadOnlyList<RuneSupply> Runes(SupplyTimes times, double minutes, SpellInfo spell, long airUsed, long mindUsed) =>
        times.Update(
            Fight(minutes, 1, spell),
            new Dictionary<string, long> { ["air"] = airUsed, ["mind"] = mindUsed }).Combat!.Spell!.Runes;

    [Fact]
    public void SteadyUseGivesTheTimeLeft() =>
        Assert.Equal(At(10 + 90), Steady(new SupplyTimes(), 0, 10));

    [Fact]
    public void FoodAndAmmoAreTimedApart()
    {
        var times = new SupplyTimes();
        times.Update(Fight(0, 100, ammo: new Supply("arrows", 1000)), NoUses);
        CombatInfo combat = times.Update(
            Fight(10, 90, ammo: new Supply("arrows", 800)),
            new Dictionary<string, long> { ["food"] = 10, ["arrows"] = 200 }).Combat!;
        Assert.Equal(At(10 + 90), combat.Food!.RunsOutAt);
        Assert.Equal(At(10 + 40), combat.Ammo!.RunsOutAt);
    }

    [Fact]
    public void UseInBurstsIsAveraged()
    {
        var times = new SupplyTimes();
        Food(times, 0, 100, 0);
        Food(times, 2, 95, 5);
        Food(times, 8, 95, 5);
        Assert.Equal(At(10 + 90), Food(times, 10, 90, 10));
    }

    [Fact]
    public void ARestockDoesNotHideTheUse()
    {
        var times = new SupplyTimes();
        Food(times, 0, 100, 0);
        Food(times, 4, 95, 5);
        Food(times, 5, 500, 5);
        Assert.Equal(At(10 + 495), Food(times, 10, 495, 10));   // 5 used before the restock and 5 after
    }

    [Fact]
    public void NoUseIsNull()
    {
        var times = new SupplyTimes();
        for (int m = 0; m <= 60; m++) Assert.Null(times.Update(Fight(m, 100), NoUses).Combat!.Food!.RunsOutAt);
    }

    [Fact]
    public void TenMinutesOfReadingsAreNeeded()
    {
        var times = new SupplyTimes();
        Food(times, 0, 100, 0);
        Assert.Null(Food(times, 9, 91, 9));
        Assert.Equal(At(10 + 90), Food(times, 10, 90, 10));
    }

    [Fact]
    public void AnotherItemStartsAgain()
    {
        var times = new SupplyTimes();
        Steady(times, 0, 10);
        Assert.Null(Food(times, 11, 50, 0, "other"));
        Assert.Null(Food(times, 20, 41, 9, "other"));
        Assert.Equal(At(21 + 40), Food(times, 21, 40, 10, "other"));
    }

    [Fact]
    public void CombatStoppingStartsAgain()
    {
        var times = new SupplyTimes();
        Steady(times, 0, 10);
        times.Update(Fight(11, 89) with { Combat = null }, new Dictionary<string, long> { ["food"] = 11 });
        Assert.Null(Food(times, 12, 88, 12));
    }

    [Fact]
    public void AnotherCharacterStartsAgain()
    {
        var times = new SupplyTimes();
        Steady(times, 0, 10);
        Assert.Null(Food(times, 11, 89, 11, character: "two"));
    }

    [Fact]
    public void UseOlderThanAnHourNoLongerCounts()
    {
        var times = new SupplyTimes();
        Steady(times, 0, 10);
        for (int m = 20; m <= 70; m += 10) Food(times, m, 90, 10);
        Assert.Null(Food(times, 71, 90, 10));
    }

    [Fact]
    public void AGapOfOverAnHourStartsAgain()
    {
        var times = new SupplyTimes();
        Steady(times, 0, 10);
        Assert.Null(Food(times, 71, 50, 50));
    }

    [Fact]
    public void AClockSetBackStartsAgain()
    {
        var times = new SupplyTimes();
        Steady(times, 0, 10);
        Assert.Null(Food(times, 5, 89, 11));
        Assert.Equal(At(15 + 79), Food(times, 15, 79, 21));
    }

    [Fact]
    public void NothingIsKeptWhileSettling()
    {
        var times = new SupplyTimes(TimeSpan.FromSeconds(30));
        Assert.Null(Food(times, 0, 10_000, 0));
        Assert.Null(Food(times, 0.25, 100, 9_900));   // offline progress is applied
        Unused(times, 0.5, 10.5, 100, 9_900);
        Assert.Equal(At(10.5 + 90), Food(times, 10.5, 90, 9_910));
    }

    [Fact]
    public void UseWhileThePcSleptIsNotCounted()
    {
        var times = new SupplyTimes(TimeSpan.FromSeconds(30));
        Unused(times, 0, 11, 1000, 0);
        Assert.Null(Food(times, 300, 1000, 0));   // awake, offline progress not yet applied
        Assert.Null(Food(times, 300.25, 200, 800));
        Unused(times, 300.5, 310.5, 200, 800);
        Assert.Equal(At(310.5 + 190), Food(times, 310.5, 190, 810));
    }

    [Fact]
    public void TheCostlierRuneRunsOutFirst()
    {
        var times = new SupplyTimes();
        Runes(times, 0, Spell(240, 110), 0, 0);
        IReadOnlyList<RuneSupply> runes = Runes(times, 10, Spell(200, 100), 40, 10);
        Assert.Equal([At(10 + 50), At(10 + 100)], runes.Select(r => r.RunsOutAt!.Value));
    }

    [Fact]
    public void AnotherSpellForgetsTheRunes()
    {
        var times = new SupplyTimes();
        Runes(times, 0, Spell(240, 110), 0, 0);
        Runes(times, 10, Spell(200, 100), 40, 10);
        Assert.All(Runes(times, 11, Spell(196, 99, "other"), 44, 11), r => Assert.Null(r.RunsOutAt));
    }

    [Fact]
    public void RunesTooFewForACastAreRunOut()
    {
        var times = new SupplyTimes();
        Runes(times, 0, Spell(43, 20), 0, 0);
        Assert.Equal(At(10), Runes(times, 10, Spell(3, 10), 40, 10)[0].RunsOutAt);
    }

    [Fact]
    public void ACostOfNothingDoesNotDivide()
    {
        var times = new SupplyTimes();
        Runes(times, 0, new SpellInfo("spell", [new RuneSupply("air", 0, 20)]), 0, 0);
        IReadOnlyList<RuneSupply> runes = Runes(times, 10, new SpellInfo("spell", [new RuneSupply("air", 0, 10)]), 10, 0);
        Assert.Equal(At(20), runes[0].RunsOutAt);
    }

    [Fact]
    public void ATimeTooFarAheadIsNull()
    {
        var times = new SupplyTimes();
        Food(times, 0, int.MaxValue, 0);
        Assert.Null(Food(times, 10, int.MaxValue - 1, 1));
    }

    [Fact]
    public void SellingHalfHalvesTimeLeftWithoutChangingRate()
    {
        var times = new SupplyTimes();
        Assert.Equal(At(30 + 940), Steady(times, 0, 30, start: 970));
        Assert.Equal(At(30 + 470), Food(times, 30, 470, 30));
        Assert.Equal(At(60 + 440), Steady(times, 31, 60, start: 469, startUsed: 31));
    }

    [Fact]
    public void ASaleWithNoUseIsNull()
    {
        var times = new SupplyTimes();
        Food(times, 0, 100, 0);
        Assert.Null(Food(times, 10, 50, 0));
    }

    [Fact]
    public void ARestockDoublesTimeLeft()
    {
        var times = new SupplyTimes();
        Assert.Equal(At(10 + 90), Steady(times, 0, 10, start: 100));
        Assert.Equal(At(10 + 180), Food(times, 10, 180, 10));
    }

    [Fact]
    public void UseAndARestockBetweenSnapshotsAreBothSeen()
    {
        var times = new SupplyTimes();
        Food(times, 0, 100, 0);
        Assert.Equal(At(10 + 590), Food(times, 10, 590, 10));
    }

    [Fact]
    public void EquippingFewerOfTheSameArrowsIsNotUse()
    {
        var times = new SupplyTimes();
        Ammo(times, 0, "arrows", 1000, 0);
        Assert.Null(Ammo(times, 10, "arrows", 300, 0));
        Assert.Equal(At(20 + 280), Ammo(times, 20, "arrows", 280, 20));
    }

    [Fact]
    public void TwoRunesWithDifferentUseGetTheirOwnTimes()
    {
        var times = new SupplyTimes();
        Runes(times, 0, Spell(220, 200), 0, 0);
        IReadOnlyList<RuneSupply> before = Runes(times, 10, Spell(200, 160), 20, 40);
        Assert.Equal([At(10 + 100), At(10 + 40)], before.Select(r => r.RunsOutAt!.Value));
        IReadOnlyList<RuneSupply> afterSale = Runes(times, 10, Spell(100, 160), 20, 40);
        Assert.Equal([At(10 + 50), At(10 + 40)], afterSale.Select(r => r.RunsOutAt!.Value));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WakeFromSleepIgnoresSleepUse(bool sleepUseAtFirstSnapshot)
    {
        var times = new SupplyTimes(TimeSpan.FromSeconds(30));
        for (int i = 0; i <= 44; i++) Food(times, i * 0.25, 1000 - i, i);

        Assert.Null(Food(times, 300, sleepUseAtFirstSnapshot ? 200 : 956, sleepUseAtFirstSnapshot ? 800 : 44));
        Assert.Null(Food(times, 300.25, 200, 800));

        for (double m = 300.5; m < 310.5; m += 0.25)
        {
            int newUsed = (int)(m - 300.5);
            Assert.Null(Food(times, m, 200 - newUsed, 800 + newUsed));
        }
        Assert.Equal(At(310.5 + 190), Food(times, 310.5, 190, 810));
    }

    [Fact]
    public void MissingIdInFirstTotalsCountsAsZero()
    {
        var times = new SupplyTimes();
        times.Update(Fight(0, 100), NoUses);
        Assert.Equal(At(10 + 90), Food(times, 10, 90, 10));
    }

    [Fact]
    public void NamesAndActionSuppliesPassThroughUnchanged()
    {
        var times = new SupplyTimes();
        UsedSupply[] supplies =
        [
            new("MelvorBase:Potion", "Example Potion", "item", 20, At(60)),
            new("MelvorBase:Prayer", "Prayer Points", "currency", 9000, At(600)),
        ];
        var snap = new Snapshot(
            At(10), "running", "one",
            new ActionInfo("MelvorBase:Combat", "Goblin", null, supplies),
            new CombatInfo(
                100, 100,
                new Supply("food", 50, Name: "Example Food"),
                new Supply("arrows", 200, Name: "Example Arrows"),
                new SpellInfo("bolt", [new RuneSupply("air", 4, 100, Name: "Air Rune")])),
            null, null, null);

        Snapshot updated = times.Update(snap, new Dictionary<string, long> { ["food"] = 1, ["arrows"] = 5, ["air"] = 4 });

        Assert.Equal(supplies, updated.Action!.Supplies);
        Assert.Equal("Example Food", updated.Combat!.Food!.Name);
        Assert.Equal("Example Arrows", updated.Combat.Ammo!.Name);
        Assert.Equal("Air Rune", updated.Combat.Spell!.Runes[0].Name);
    }
}
