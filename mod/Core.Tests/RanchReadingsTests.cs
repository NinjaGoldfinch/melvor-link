using System.Text.Json;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class RanchReadingsTests
{
    static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void NeedsCountsEachAloneAllTogetherBoundaryAndSkipsEmptyEnclosures()
    {
        // No animals.
        Assert.Equal(new RanchingNeeds(0, 0, null, 0, 0, 0), RanchReadings.Needs([]));

        // Empty enclosure needing everything is skipped.
        Assert.Equal(
            new RanchingNeeds(0, 0, null, 0, 0, 0),
            RanchReadings.Needs([new EnclosureReading(0, 0.2, 0.1, 0.1, 0.1, 4)]));

        // Each need alone and exact 0.75 vs 0.7501.
        Assert.Equal(new RanchingNeeds(3, 0, null, 0, 0, 0), RanchReadings.Needs([new EnclosureReading(2, 1, 1, 1, 1, 3)]));
        Assert.Equal(new RanchingNeeds(0, 1, 75, 0, 0, 0), RanchReadings.Needs([new EnclosureReading(2, 0.75, 0.7501, 0.7501, 0.7501, 0)]));
        Assert.Equal(new RanchingNeeds(0, 0, null, 1, 0, 0), RanchReadings.Needs([new EnclosureReading(2, 0.7501, 0.75, 1, 1, 0)]));
        Assert.Equal(new RanchingNeeds(0, 0, null, 0, 1, 0), RanchReadings.Needs([new EnclosureReading(2, 1, 1, 0.75, 1, 0)]));
        Assert.Equal(new RanchingNeeds(0, 0, null, 0, 0, 1), RanchReadings.Needs([new EnclosureReading(2, 1, 1, 1, 0.75, 0)]));

        // All together across enclosures.
        RanchingNeeds mixed = RanchReadings.Needs(
        [
            new EnclosureReading(0, 0.10, 0.10, 0.10, 0.10, 9),
            new EnclosureReading(5, 0.719, 0.50, 0.80, 0.75, 6),
            new EnclosureReading(3, 0.74, 0.90, 0.60, 0.90, 8),
        ]);
        Assert.Equal(new RanchingNeeds(14, 2, 71, 1, 1, 1), mixed);
    }

    [Fact]
    public void LowestMaintenanceFloorsAfterSixDecimalRounding()
    {
        Assert.Equal(56, RanchReadings.Needs([new EnclosureReading(1, 0.5699, 1, 1, 1, 0)]).LowestMaintenance);
        Assert.Equal(57, RanchReadings.Needs([new EnclosureReading(1, 0.57, 1, 1, 1, 0)]).LowestMaintenance);
        Assert.Equal(57, RanchReadings.Needs([new EnclosureReading(1, (double)0.57f, 1, 1, 1, 0)]).LowestMaintenance);
        Assert.Equal(58, RanchReadings.Needs([new EnclosureReading(1, (double)0.58f, 1, 1, 1, 0)]).LowestMaintenance);
    }

    [Fact]
    public void FeedHandlesSharedAndMultiItemAnimalsChancesQuantitiesTimersAndLimits()
    {
        TimeSpan oneHour = RanchReadings.IntervalFromMs(3_600_000)!.Value;
        TimeSpan thirtyMin = RanchReadings.IntervalFromMs(1_800_000)!.Value;

        // Two animals eating Hay, one animal also eating Grain; chance 0, 0.5, 1.
        IReadOnlyList<FeedSupply>? result = RanchReadings.Feed(
        [
            new FeedReading("MelvorBase:Hay", "Hay", 2640, 120, 0.0),
            new FeedReading("MelvorBase:Hay", "Hay", 2640, 240, 0.5),
            new FeedReading("MelvorBase:Grain", "Grain", 500, 100, 1.0),
        ], Noon, oneHour);
        Assert.NotNull(result);
        Assert.Equal(
            [
                new FeedSupply("MelvorBase:Hay", "Hay", 2640, 240, Noon.AddHours(10)),
                new FeedSupply("MelvorBase:Grain", "Grain", 500, 0, null),
            ],
            result);

        // Quantity 0, exactly one feeding, and just under one feeding -> all run out at nextFeedingAt.
        IReadOnlyList<FeedSupply>? edge = RanchReadings.Feed(
        [
            new FeedReading("MelvorBase:Zero", "Zero", 0, 10, 0),
            new FeedReading("MelvorBase:Exact", "Exact", 10, 10, 0),
            new FeedReading("MelvorBase:Under", "Under", 9, 10, 0),
            new FeedReading("MelvorBase:Two", "Two", 20, 10, 0),
        ], Noon, thirtyMin);
        Assert.Equal(
            [
                new FeedSupply("MelvorBase:Exact", "Exact", 10, 10, Noon),
                new FeedSupply("MelvorBase:Under", "Under", 9, 10, Noon),
                new FeedSupply("MelvorBase:Zero", "Zero", 0, 10, Noon),
                new FeedSupply("MelvorBase:Two", "Two", 20, 10, Noon.AddMinutes(30)),
            ],
            edge);

        // Timer not running -> runs_out_at null.
        IReadOnlyList<FeedSupply>? noTimer = RanchReadings.Feed(
            [new FeedReading("MelvorBase:Hay", "Hay", 200, 20, 0)], null, oneHour);
        Assert.Equal([new FeedSupply("MelvorBase:Hay", "Hay", 200, 20, null)], noTimer);

        // Invalid intervals give null.
        Assert.Null(RanchReadings.IntervalFromMs(0));
        Assert.Null(RanchReadings.IntervalFromMs(-100));
        Assert.Null(RanchReadings.IntervalFromMs(double.NaN));
        Assert.Null(RanchReadings.IntervalFromMs(double.PositiveInfinity));

        // Over 100 years -> null without overflowing DateTimeOffset.
        IReadOnlyList<FeedSupply>? far = RanchReadings.Feed(
            [new FeedReading("MelvorBase:Hay", "Hay", 1_000_000, 1, 0)],
            DateTimeOffset.MaxValue.AddDays(-1), oneHour);
        Assert.Equal([new FeedSupply("MelvorBase:Hay", "Hay", 1_000_000, 1, null)], far);

        // More than 10 feeds: AllFeed keeps all sorted soonest first, null last, then by id; CapFeed/Feed caps at 10; JSON omits AllFeed.
        var many = new List<FeedReading>();
        for (int i = 11; i >= 1; i--)
        {
            many.Add(new FeedReading($"MelvorBase:F{i:D2}", $"F{i:D2}", i * 10, 10, 0));
        }
        many.Add(new FeedReading("MelvorBase:F00", "F00", 100, 10, 1.0));
        IReadOnlyList<FeedSupply>? all = RanchReadings.AllFeed(many, Noon, oneHour);
        Assert.Equal(12, all!.Count);
        Assert.Equal("MelvorBase:F01", all[0].Id);
        Assert.Equal("MelvorBase:F11", all[10].Id);
        Assert.Equal("MelvorBase:F00", all[11].Id);

        IReadOnlyList<FeedSupply>? capped = RanchReadings.Feed(many, Noon, oneHour);
        Assert.Equal(10, capped!.Count);
        Assert.Equal("MelvorBase:F01", capped[0].Id);
        Assert.Equal("MelvorBase:F10", capped[^1].Id);

        var cappedSnap = new Snapshot(
            Noon, "running", "Hero", null, null, null,
            new RanchingInfo(2, false, Noon, new RanchingNeeds(0, 0, null, 0, 0, 0), capped)
            {
                FeedingInterval = oneHour,
                AllFeed = all,
            },
            new BankInfo(10, 100, []));
        using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(cappedSnap, Wire.Options));
        JsonElement ranchEl = doc.RootElement.GetProperty("ranching");
        Assert.Equal(10, ranchEl.GetProperty("feed").GetArrayLength());
        Assert.False(ranchEl.TryGetProperty("all_feed", out _));
        Assert.False(ranchEl.TryGetProperty("feeding_interval", out _));
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void NonFinitePreservationChanceReturnsNullFeedAndSnapshotSerialisesCleanly(double badChance)
    {
        IReadOnlyList<FeedSupply>? feed = RanchReadings.Feed(
            [new FeedReading("MelvorBase:Hay", "Hay", 100, 10, badChance)],
            Noon, TimeSpan.FromHours(1));
        Assert.Null(feed);

        var snapshot = new Snapshot(
            Noon, "running", "Hero", null, null, null,
            new RanchingInfo(2, false, Noon, new RanchingNeeds(0, 0, null, 0, 0, 0), feed),
            new BankInfo(10, 100, []));
        string json = JsonSerializer.Serialize(snapshot, Wire.Options);
        Assert.Contains("\"feed\":null", json);
    }
}
