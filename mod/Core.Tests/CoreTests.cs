using System.Text.Json;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class CoreTests
{
    static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    static PlotReading Harvestable => new(CanHarvest: true, CanPlant: false, CanWater: false, TimerEndsAt: null);
    static PlotReading Empty => new(CanHarvest: false, CanPlant: true, CanWater: false, TimerEndsAt: null);
    static PlotReading Growing(int minutes) => new(false, false, CanWater: true, Noon.AddMinutes(minutes));
    static PlotReading GivingBonus(int minutes) => new(false, false, CanWater: false, Noon.AddMinutes(minutes));

    [Fact]
    public void AHarvestablePlotIsReady() =>
        Assert.Equal(new FarmingInfo(1, 0, 0, 0, null), PlotSorting.Count([Harvestable]));

    [Fact]
    public void EveryPlotThatCanBePlantedIsEmpty() =>
        Assert.Equal(new FarmingInfo(0, 0, 0, 9, null), PlotSorting.Count(Enumerable.Repeat(Empty, 9)));

    [Fact]
    public void AWaterablePlotWithATimerIsGrowing() =>
        Assert.Equal(new FarmingInfo(0, 1, 0, 0, Noon.AddMinutes(30)), PlotSorting.Count([Growing(30)]));

    [Fact]
    public void AGrownPlotGivingItsBonusIsNeitherGrowingNorNext() =>
        Assert.Equal(new FarmingInfo(0, 0, 1, 0, null), PlotSorting.Count([GivingBonus(30)]));

    [Fact]
    public void APlotWithNoTimerThatIsNeitherReadyNorEmptyIsNotCounted() =>
        Assert.Equal(
            new FarmingInfo(0, 0, 0, 0, null),
            PlotSorting.Count([new PlotReading(false, false, CanWater: true, TimerEndsAt: null)]));

    [Fact]
    public void MixedPlotsAreCountedApartAndTheEarliestGrowingOneIsNext()
    {
        PlotReading[] plots =
        [
            GivingBonus(5),
            Growing(40), Growing(20),
            Harvestable,
            GivingBonus(50), GivingBonus(60),
            Empty, Empty, Empty, Empty,
        ];
        Assert.Equal(new FarmingInfo(1, 2, 3, 4, Noon.AddMinutes(20)), PlotSorting.Count(plots));
    }

    [Fact]
    public void TheStatusExampleIsASnapshotAndBack()
    {
        string text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "examples", "status-response.json"));
        using JsonDocument example = JsonDocument.Parse(text);
        JsonElement data = example.RootElement.GetProperty("data");
        Snapshot snapshot = data.Deserialize<Snapshot>(Wire.Options)!;
        Assert.True(JsonElement.DeepEquals(data, JsonSerializer.SerializeToElement(snapshot, Wire.Options)));
    }

    [Fact]
    public void AlertEventsMatchTheContractExamples()
    {
        TimeSpan offset = TimeSpan.FromHours(13);
        DateTimeOffset At(int hour, int minute, int second = 0) =>
            new(2026, 12, 29, hour, minute, second, offset);

        Snapshot Fight(DateTimeOffset at, int quantity, DateTimeOffset? runsOutAt) =>
            new(at, "running", "ExampleCharacter", new ActionInfo("MelvorBase:Combat", "Example Enemy"),
                new CombatInfo(310, 420, new Supply("MelvorBase:ExampleFood", quantity, runsOutAt, "Example Food"), null, null),
                null, null, null);

        Snapshot Hunt(DateTimeOffset at, long quantity, DateTimeOffset? runsOutAt) =>
            new(at, "running", "ExampleCharacter",
                new ActionInfo("MelvorBase:Hunting", "Example Prey", null,
                    [new UsedSupply("MelvorBase:ExampleTrap", "Example Trap", "item", quantity, runsOutAt)]),
                null, null, null, null);

        var alerts = new Alerts("a1b2");

        // Settle over 30 s with plenty of food.
        Assert.Empty(alerts.Update(Fight(At(6, 29, 0), 100, null)));
        Assert.Empty(alerts.Update(Fight(At(6, 29, 30), 100, null)));

        // 06:30:00: 18 left, runs out at 06:55:00 -> opens food:1 (warn).
        IReadOnlyList<AlertEvent> opened = alerts.Update(Fight(At(6, 30), 18, At(6, 55)));
        Assert.Single(opened);

        // Advance without gaps until 06:55:00: 0 left -> resolves food:2 and opens food_out:3 (error).
        for (DateTimeOffset t = At(6, 30, 20); t < At(6, 55); t = t.AddSeconds(20))
            Assert.Empty(alerts.Update(Fight(t, 10, At(6, 55))));
        IReadOnlyList<AlertEvent> worsened = alerts.Update(Fight(At(6, 55), 0, At(6, 55)));
        Assert.Equal(2, worsened.Count);
        Assert.Equal("resolved", worsened[0].State);
        Assert.Equal("open", worsened[1].State);

        // Advance until 07:02:00: restocked to 500 -> resolves food_out:4 (error).
        for (DateTimeOffset t = At(6, 55, 20); t < At(7, 2); t = t.AddSeconds(20))
            Assert.Empty(alerts.Update(Fight(t, 0, At(6, 55))));
        IReadOnlyList<AlertEvent> resolved = alerts.Update(Fight(At(7, 2), 500, null));
        Assert.Single(resolved);

        // 08:10:00: death -> death:5.
        IReadOnlyList<AlertEvent> died = alerts.Died(
            new Death(At(8, 10), "ExampleCharacter", "MelvorBase:ExampleHelmet", 1, "Example Helmet"));
        Assert.Single(died);

        // Advance without gaps to 08:24:40 while fighting, then hunt with traps over 45m for 5m to arm at 08:29:40.
        for (DateTimeOffset t = At(7, 2, 20); t < At(8, 24, 40); t = t.AddSeconds(20))
            Assert.Empty(alerts.Update(Fight(t, 500, null)));
        for (DateTimeOffset t = At(8, 24, 40); t <= At(8, 29, 40); t = t.AddSeconds(20))
            Assert.Empty(alerts.Update(Hunt(t, 600, t.AddHours(1))));

        // 08:30:00: 20 traps left, runs out at 08:55:00 -> opens supply:6.
        IReadOnlyList<AlertEvent> supplyOpened = alerts.Update(Hunt(At(8, 30), 20, At(8, 55)));
        Assert.Single(supplyOpened);

        // 08:32:00: restocked to 500, runs out at 18:57:00 -> resolves supply:7.
        for (DateTimeOffset t = At(8, 30, 20); t < At(8, 32); t = t.AddSeconds(20))
            Assert.Empty(alerts.Update(Hunt(t, 20, At(8, 55))));
        IReadOnlyList<AlertEvent> supplyResolved = alerts.Update(Hunt(At(8, 32), 500, At(18, 57)));
        Assert.Single(supplyResolved);

        // 08:33:00: Example Feed drops within 12h -> opens feed:8.
        Assert.Empty(alerts.Update(Hunt(At(8, 32, 20), 500, At(18, 57))));
        Assert.Empty(alerts.Update(Hunt(At(8, 32, 40), 500, At(18, 57))));
        IReadOnlyList<AlertEvent> feedOpened = alerts.Update(Hunt(At(8, 33), 500, At(18, 57)) with
        {
            Ranching = new RanchingInfo(
                6, false, At(8, 42),
                new RanchingNeeds(0, 0, null, 0, 0, 0),
                [new FeedSupply("MelvorBase:ExampleFeed", "Example Feed", 2640, 240, At(19, 33))])
            {
                FeedingInterval = TimeSpan.FromHours(1),
            },
        });
        Assert.Single(feedOpened);

        // 08:40:00: thieving death -> death:9.
        IReadOnlyList<AlertEvent> thievingDied = alerts.Died(
            new Death(At(8, 40), "ExampleCharacter", "MelvorBase:ExampleGloves", 1, "Example Gloves", DeathPlace.Thieving));
        Assert.Single(thievingDied);

        AssertMatchesExample("food-low-event.json", opened[0]);
        AssertMatchesExample("food-out-event.json", worsened[1]);
        AssertMatchesExample("food-resolved-event.json", resolved[0]);
        AssertMatchesExample("death-event.json", died[0]);
        AssertMatchesExample("supply-low-event.json", supplyOpened[0]);
        AssertMatchesExample("supply-resolved-event.json", supplyResolved[0]);
        AssertMatchesExample("feed-low-event.json", feedOpened[0]);
        AssertMatchesExample("thieving-death-event.json", thievingDied[0]);
    }

    static void AssertMatchesExample(string filename, AlertEvent actual)
    {
        string text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "examples", filename));
        using JsonDocument example = JsonDocument.Parse(text);
        JsonElement expectedData = example.RootElement.GetProperty("data");
        JsonElement actualData = JsonSerializer.SerializeToElement(actual, Wire.Options);
        Assert.True(
            JsonElement.DeepEquals(expectedData, actualData),
            $"Expected {filename} data:\n{expectedData}\nActual:\n{actualData}");
    }
}
