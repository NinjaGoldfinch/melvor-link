using System.Text.Json;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class ActionSuppliesTests
{
    static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
    static readonly TimeSpan TwoSeconds = TimeSpan.FromSeconds(2);

    static long[] Samples(int count, long each) => Enumerable.Repeat(each, count).ToArray();

    [Fact]
    public void EightUsedInTenMinutesWithSixHundredThirtySevenLeftGivesThirteenHoursSixteenMinutes()
    {
        // 300 samples * 2 s = 10 min; -8 total -> 637 * 10 min / 8 = 796.25 min = 13 h 16 m 15 s.
        long[] samples = [-8, .. Samples(299, 0)];
        var reading = new SupplyReading("MelvorBase:ReinforcedSnare", "Reinforced Snare", "item", 637, samples);

        UsedSupply supply = Assert.Single(ActionSupplies.InUse(Noon, TwoSeconds, [reading], null));

        Assert.Equal(new UsedSupply(
            "MelvorBase:ReinforcedSnare",
            "Reinforced Snare",
            "item",
            637,
            Noon.AddHours(13).AddMinutes(16).AddSeconds(15)), supply);
    }

    [Fact]
    public void NeedsAtLeastSixtySecondsCoveredForRunsOutAt()
    {
        SupplyReading ReadingWith(int count) =>
            new("MelvorBase:Bait", "Bait", "item", 100, [-5, .. Samples(count - 1, 0)]);

        UsedSupply under = Assert.Single(ActionSupplies.InUse(Noon, TwoSeconds, [ReadingWith(29)], null));
        Assert.Null(under.RunsOutAt);
        Assert.Equal(100, under.Quantity);

        UsedSupply enough = Assert.Single(ActionSupplies.InUse(Noon, TwoSeconds, [ReadingWith(30)], null));
        Assert.Equal(Noon.AddMinutes(20), enough.RunsOutAt);
    }

    [Fact]
    public void ZeroOrPositiveSumIsNotListedAndEmptyRangeGivesEmptyList()
    {
        SupplyReading[] readings =
        [
            new("MelvorBase:Zero", "Zero", "item", 50, Samples(300, 0)),
            new("MelvorBase:Gain", "Gain", "item", 50, [10, -5, .. Samples(298, 0)]),
        ];
        Assert.Empty(ActionSupplies.InUse(Noon, TwoSeconds, readings, null));
        Assert.Empty(ActionSupplies.InUse(Noon, TwoSeconds, [new SupplyReading("MelvorBase:Empty", "Empty", "item", 50, [])], null));
    }

    [Fact]
    public void ZeroQuantityGivesSnapshotTimeAndOverOneHundredYearsGivesNull()
    {
        SupplyReading[] readings =
        [
            new("MelvorBase:Empty", "Empty", "item", 0, [-10, .. Samples(299, 0)]),
            new("MelvorBase:Negative", "Negative", "item", -5, [-10, .. Samples(299, 0)]),
            new("MelvorBase:Forever", "Forever", "currency", 1_000_000_000_000L, [-1, .. Samples(299, 0)]),
        ];

        IReadOnlyList<UsedSupply> result = ActionSupplies.InUse(Noon, TwoSeconds, readings, null);

        Assert.Equal(3, result.Count);
        Assert.Equal(Noon, result[0].RunsOutAt);
        Assert.Equal(Noon, result[1].RunsOutAt);
        Assert.Null(result[2].RunsOutAt);
    }

    [Fact]
    public void DuplicateIdInItemsAndEquipablesKeepsEarlierTimeInEitherOrder()
    {
        var later = new SupplyReading("MelvorBase:Shared", "Shared", "item", 100, [-5, .. Samples(299, 0)]);   // 200 m
        var earlier = new SupplyReading("MelvorBase:Shared", "Shared", "item", 25, [-5, .. Samples(299, 0)]);  // 50 m

        UsedSupply firstThenSecond = Assert.Single(ActionSupplies.InUse(Noon, TwoSeconds, [later, earlier], null));
        Assert.Equal(25, firstThenSecond.Quantity);
        Assert.Equal(Noon.AddMinutes(50), firstThenSecond.RunsOutAt);

        UsedSupply secondThenFirst = Assert.Single(ActionSupplies.InUse(Noon, TwoSeconds, [earlier, later], null));
        Assert.Equal(25, secondThenFirst.Quantity);
        Assert.Equal(Noon.AddMinutes(50), secondThenFirst.RunsOutAt);

        // Known time beats null; on a tie the first wins.
        var unknown = new SupplyReading("MelvorBase:Shared", "Shared", "item", 999_999_999_999L, [-1, .. Samples(299, 0)]);
        UsedSupply knownWins = Assert.Single(ActionSupplies.InUse(Noon, TwoSeconds, [unknown, earlier], null));
        Assert.Equal(25, knownWins.Quantity);
        Assert.Equal(Noon.AddMinutes(50), knownWins.RunsOutAt);

        var tieA = new SupplyReading("MelvorBase:Shared", "Shared", "item", 10, [-1, .. Samples(299, 0)]);
        var tieB = new SupplyReading("MelvorBase:Shared", "Shared", "item", 20, [-2, .. Samples(299, 0)]);
        UsedSupply firstTieWins = Assert.Single(ActionSupplies.InUse(Noon, TwoSeconds, [tieA, tieB], null));
        Assert.Equal(10, firstTieWins.Quantity);
    }

    [Fact]
    public void SortsSoonestFirstNullsLastThenByIdAndKeepsTenAfterFilteringCombat()
    {
        var combat = new CombatInfo(
            100, 100,
            new Supply("MelvorBase:CombatFood", 10),
            null,
            null);

        var readings = new List<SupplyReading>
        {
            new("MelvorBase:CombatFood", "Combat Food", "item", 10, [-10, .. Samples(299, 0)]),
            new("MelvorBase:NullB", "Null B", "item", 10, [-1, .. Samples(28, 0)]),
            new("MelvorBase:NullA", "Null A", "item", 10, [-1, .. Samples(28, 0)]),
            new("MelvorBase:Item10", "Item 10", "item", 100, [-1, .. Samples(299, 0)]),
            new("MelvorBase:Item02B", "Item 02B", "item", 20, [-1, .. Samples(299, 0)]),
            new("MelvorBase:Item02A", "Item 02A", "item", 20, [-1, .. Samples(299, 0)]),
            new("MelvorBase:Item01", "Item 01", "item", 10, [-1, .. Samples(299, 0)]),
            new("MelvorBase:Item03", "Item 03", "item", 30, [-1, .. Samples(299, 0)]),
            new("MelvorBase:Item04", "Item 04", "item", 40, [-1, .. Samples(299, 0)]),
            new("MelvorBase:Item05", "Item 05", "item", 50, [-1, .. Samples(299, 0)]),
            new("MelvorBase:Item06", "Item 06", "item", 60, [-1, .. Samples(299, 0)]),
            new("MelvorBase:Item07", "Item 07", "item", 70, [-1, .. Samples(299, 0)]),
        };

        IReadOnlyList<UsedSupply> kept = ActionSupplies.InUse(Noon, TwoSeconds, readings, combat);

        Assert.Equal(
            [
                "MelvorBase:Item01",
                "MelvorBase:Item02A",
                "MelvorBase:Item02B",
                "MelvorBase:Item03",
                "MelvorBase:Item04",
                "MelvorBase:Item05",
                "MelvorBase:Item06",
                "MelvorBase:Item07",
                "MelvorBase:Item10",
                "MelvorBase:NullA",
            ],
            kept.Select(s => s.Id));

        // Add one more non-combat item -> NullA drops out because only 10 are kept.
        readings.Add(new SupplyReading("MelvorBase:Item08", "Item 08", "item", 80, [-1, .. Samples(299, 0)]));
        IReadOnlyList<UsedSupply> capped = ActionSupplies.InUse(Noon, TwoSeconds, readings, combat);
        Assert.Equal(10, capped.Count);
        Assert.DoesNotContain(capped, s => s.Id == "MelvorBase:NullA");
        Assert.Contains(capped, s => s.Id == "MelvorBase:Item08");
    }

    [Fact]
    public void CurrencyAboveThirtyTwoBitsKeepsExactQuantity()
    {
        long large = 5_000_000_000L;
        var reading = new SupplyReading("MelvorBase:Gold", "GP", "currency", large, [-1_000_000_000L, .. Samples(299, 0)]);

        UsedSupply supply = Assert.Single(ActionSupplies.InUse(Noon, TwoSeconds, [reading], null));

        Assert.Equal(large, supply.Quantity);
        Assert.Equal("currency", supply.Kind);
        Assert.Equal(Noon.AddMinutes(50), supply.RunsOutAt);
    }

    [Fact]
    public void FightLeavesOutFoodAmmoAndRunesAndKeepsPrayerPoints()
    {
        var combat = new CombatInfo(
            300, 400,
            new Supply("MelvorBase:Food", 10),
            new Supply("MelvorBase:Arrows", 100),
            new SpellInfo("MelvorBase:Spell", [
                new RuneSupply("MelvorBase:AirRune", 4, 200),
                new RuneSupply("MelvorBase:MindRune", 1, 100),
            ]));

        SupplyReading[] readings =
        [
            new("MelvorBase:Food", "Food", "item", 10, [-1, .. Samples(299, 0)]),
            new("MelvorBase:Arrows", "Arrows", "item", 100, [-5, .. Samples(299, 0)]),
            new("MelvorBase:AirRune", "Air Rune", "item", 200, [-20, .. Samples(299, 0)]),
            new("MelvorBase:MindRune", "Mind Rune", "item", 100, [-5, .. Samples(299, 0)]),
            new("MelvorBase:PrayerPoints", "Prayer Points", "currency", 9000, [-150, .. Samples(299, 0)]),
        ];

        UsedSupply kept = Assert.Single(ActionSupplies.InUse(Noon, TwoSeconds, readings, combat));
        Assert.Equal("MelvorBase:PrayerPoints", kept.Id);
        Assert.Equal(9000, kept.Quantity);
    }

    [Fact]
    public void NoTrackerSerializesSuppliesAsNull()
    {
        var action = new ActionInfo("MelvorBase:Woodcutting", "Oak", null, null);
        JsonElement json = JsonSerializer.SerializeToElement(action, Wire.Options);
        Assert.True(json.TryGetProperty("supplies", out JsonElement prop));
        Assert.Equal(JsonValueKind.Null, prop.ValueKind);
    }

    [Fact]
    public void HandBuiltReadingsMatchContractExamples()
    {
        var at = new DateTimeOffset(2026, 12, 29, 6, 30, 1, TimeSpan.FromHours(13));
        var combat = new CombatInfo(
            310, 420,
            new Supply("MelvorBase:ExampleFood", 18),
            new Supply("MelvorBase:ExampleArrows", 640),
            new SpellInfo("MelvorBase:ExampleSpell", [
                new RuneSupply("MelvorBase:ExampleAirRune", 4, 2000),
                new RuneSupply("MelvorBase:ExampleMindRune", 1, 1500),
            ]));

        SupplyReading[] readings =
        [
            new("MelvorBase:ExampleFood", "Example Food", "item", 18, [-6, .. Samples(299, 0)]),
            new("MelvorBase:ExampleArrows", "Example Arrows", "item", 640, [-160, .. Samples(299, 0)]),
            new("MelvorBase:ExampleAirRune", "Example Air Rune", "item", 2000, [-1000, .. Samples(299, 0)]),
            new("MelvorBase:ExampleMindRune", "Example Mind Rune", "item", 1500, [-250, .. Samples(299, 0)]),
            new("MelvorBase:ExamplePotion", "Example Potion", "item", 24, [-4, .. Samples(299, 0)]),
            new("MelvorBase:ExamplePrayerPoints", "Example Prayer Points", "currency", 9000, [-150, .. Samples(299, 0)]),
        ];

        IReadOnlyList<UsedSupply> actual = ActionSupplies.InUse(at, TwoSeconds, readings, combat);

        foreach (string file in new[] { "snapshot.json", "status-response.json" })
        {
            using JsonDocument example = JsonDocument.Parse(
                File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "examples", file)));
            JsonElement expectedSupplies = example.RootElement
                .GetProperty("data")
                .GetProperty("action")
                .GetProperty("supplies");
            JsonElement actualSupplies = JsonSerializer.SerializeToElement(actual, Wire.Options);
            Assert.True(
                JsonElement.DeepEquals(expectedSupplies, actualSupplies),
                $"{file} action.supplies differs:\nExpected:\n{expectedSupplies}\nActual:\n{actualSupplies}");
        }
    }
}
