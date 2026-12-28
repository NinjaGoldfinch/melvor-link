using System.Text.Json;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class CoreTests
{
    [Fact]
    public void LowSupplySpeaksOncePerCrossing()
    {
        var food = new LowSupply(20);
        SupplyChange[] seen = [food.Update(30), food.Update(20), food.Update(5), food.Update(21), food.Update(40)];
        Assert.Equal(
            [SupplyChange.None, SupplyChange.Opened, SupplyChange.None, SupplyChange.Resolved, SupplyChange.None], seen);
    }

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
}
