using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class AutomationItemsTests
{
    static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ComputesRunOutTimeFromDailyRate()
    {
        var items = new AutomationItems();
        IReadOnlyList<Supply> result = items.Update([new AutomationReading("wine", 120, 48)], 0, Noon);
        Assert.Equal([new Supply("wine", 120, Noon.AddDays(2.5))], result);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    public void ZeroPerDayIsTreatedAsNotInTheEstimate(int quantity)
    {
        var items = new AutomationItems();
        Assert.Empty(items.Update([new AutomationReading("wine", quantity, 0)], 2, Noon));
    }

    [Fact]
    public void VeryLargeQuantityIsCappedAtOneHundredYearsAndNotNull()
    {
        var items = new AutomationItems();
        IReadOnlyList<Supply> result = items.Update([new AutomationReading("wine", int.MaxValue, 0.0001)], 0, Noon);
        Supply item = Assert.Single(result);
        Assert.Equal(Noon.AddDays(36525), item.RunsOutAt);
    }

    [Fact]
    public void ItemDroppingOutWithZeroStaysListedWhilePlotsAreEmpty()
    {
        var items = new AutomationItems();
        Assert.Equal(
            [new Supply("wine", 0, Noon)],
            items.Update([new AutomationReading("wine", 0, 10)], 1, Noon));

        Assert.Equal(
            [new Supply("wine", 0, null)],
            items.Update([], 1, Noon.AddSeconds(5)));

        Assert.Empty(items.Update([], 0, Noon.AddSeconds(10)));
    }

    [Fact]
    public void ItemDroppingOutWithSomeLeftIsDroppedAtOnce()
    {
        var items = new AutomationItems();
        items.Update([new AutomationReading("wine", 10, 10)], 1, Noon);
        Assert.Empty(items.Update([], 1, Noon.AddSeconds(5)));
    }

    [Fact]
    public void QuantityFallingToZeroAsItemDropsOutStaysListed()
    {
        var items = new AutomationItems();
        items.Update([new AutomationReading("wine", 10, 10)], 0, Noon);

        Assert.Equal(
            [new Supply("wine", 0, null)],
            items.Update([new AutomationReading("wine", 0, 0)], 1, Noon.AddSeconds(5)));
    }

    [Fact]
    public void RestockingWhilePlotsAreEmptyKeepsItemListedUntilPlantedOrUsed()
    {
        var items = new AutomationItems();
        items.Update([new AutomationReading("wine", 0, 10)], 1, Noon);
        Assert.Equal([new Supply("wine", 0, null)], items.Update([], 1, Noon.AddSeconds(5)));

        // Restocked in bank, still no active automation (0/day) and plots remain empty.
        Assert.Equal(
            [new Supply("wine", 200, null)],
            items.Update([new AutomationReading("wine", 200, 0)], 1, Noon.AddSeconds(10)));

        // Use starts again -> gets a valid RunsOutAt.
        Assert.Equal(
            [new Supply("wine", 200, Noon.AddSeconds(10).AddDays(2))],
            items.Update([new AutomationReading("wine", 200, 100)], 1, Noon.AddSeconds(10)));
    }

    [Fact]
    public void FewerThanOneStepCostIsUsedUpInEstimateAndAfterDroppingOut()
    {
        var items = new AutomationItems();
        Assert.Equal(
            [new Supply("wine", 3, Noon)],
            items.Update([new AutomationReading("wine", 3, 10, StepCost: 5)], 0, Noon));

        // Drops out with 3 left (< cost 5) while a plot is empty -> stays listed with null RunsOutAt.
        Assert.Equal(
            [new Supply("wine", 3, null)],
            items.Update([new AutomationReading("wine", 3, 0, StepCost: 5)], 1, Noon.AddSeconds(5)));

        // Once no plot is empty, it is dropped.
        Assert.Empty(items.Update([new AutomationReading("wine", 3, 0, StepCost: 5)], 0, Noon.AddSeconds(10)));
    }

    [Fact]
    public void NameIsKeptWhileHeldInTheList()
    {
        var items = new AutomationItems();
        Assert.Equal(
            [new Supply("wine", 0, Noon, "Example Wine")],
            items.Update([new AutomationReading("wine", 0, 10, Name: "Example Wine")], 1, Noon));

        Assert.Equal(
            [new Supply("wine", 0, null, "Example Wine")],
            items.Update([], 1, Noon.AddSeconds(5)));

        Assert.Equal(
            [new Supply("wine", 50, null, "Example Wine")],
            items.Update([new AutomationReading("wine", 50, 0, Name: "Example Wine")], 1, Noon.AddSeconds(10)));
    }
}
