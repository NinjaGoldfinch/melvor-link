using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class FarmFailuresTests
{
    static FarmingAutomationReading Plot(
        bool autoPlant = false,
        bool canPlant = false,
        string? recipeId = null,
        string? recipeName = null,
        bool reqMet = true,
        bool autoReqMet = true,
        bool canAfford = true,
        bool autoHarvest = false,
        bool canHarvest = false,
        string? productId = null,
        string? productName = null,
        int productQty = 0,
        bool autoCompost = false,
        bool canCompost = false,
        string? compostId = null,
        string? compostName = null,
        int compostQty = 0) =>
        new(
            autoPlant, canPlant, recipeId, recipeName, reqMet, autoReqMet, canAfford,
            autoHarvest, canHarvest, productId, productName, productQty,
            autoCompost, canCompost, compostId, compostName, compostQty);

    [Fact]
    public void PlantFailureChecksAllConditions()
    {
        var fullBank = new BankInfo(100, 100);
        FarmingAutomationReading failing = Plot(
            autoPlant: true, canPlant: true, recipeId: "MelvorBase:Potato", recipeName: "Potato",
            reqMet: true, autoReqMet: true, canAfford: false);
        Assert.Equal([new FarmFailure("plant", "MelvorBase:Potato", "Potato")], FarmFailures.List([failing], fullBank));

        Assert.Empty(FarmFailures.List([failing with { AutoPlant = false }], fullBank));
        Assert.Empty(FarmFailures.List([failing with { CanPlant = false }], fullBank));
        Assert.Empty(FarmFailures.List([failing with { SelectedRecipeId = null }], fullBank));
        Assert.Empty(FarmFailures.List([failing with { RequirementsMet = false }], fullBank));
        Assert.Empty(FarmFailures.List([failing with { AutomationRequirementsMet = false }], fullBank));
        Assert.Empty(FarmFailures.List([failing with { CanAffordRecipe = true }], fullBank));
    }

    [Fact]
    public void HarvestFailureChecksAllConditions()
    {
        var fullBank = new BankInfo(100, 100);
        var roomBank = new BankInfo(99, 100);
        FarmingAutomationReading failing = Plot(
            autoHarvest: true, canHarvest: true, productId: "MelvorBase:Carrot", productName: "Carrot", productQty: 0);
        Assert.Equal([new FarmFailure("harvest", "MelvorBase:Carrot", "Carrot")], FarmFailures.List([failing], fullBank));

        Assert.Empty(FarmFailures.List([failing with { AutoHarvest = false }], fullBank));
        Assert.Empty(FarmFailures.List([failing with { CanHarvest = false }], fullBank));
        Assert.Empty(FarmFailures.List([failing with { HarvestProductId = null }], fullBank));
        Assert.Empty(FarmFailures.List([failing with { HarvestProductQuantity = 1 }], fullBank));
        Assert.Empty(FarmFailures.List([failing], roomBank));
        Assert.Empty(FarmFailures.List([failing], null));
    }

    [Fact]
    public void CompostFailureChecksAllConditions()
    {
        FarmingAutomationReading failing = Plot(
            autoCompost: true, canCompost: true, compostId: "MelvorBase:Compost", compostName: "Compost", compostQty: 0);
        Assert.Equal([new FarmFailure("compost", "MelvorBase:Compost", "Compost")], FarmFailures.List([failing], null));

        Assert.Empty(FarmFailures.List([failing with { AutoCompost = false }], null));
        Assert.Empty(FarmFailures.List([failing with { CategoryCanCompost = false }], null));
        Assert.Empty(FarmFailures.List([failing with { SelectedCompostId = null }], null));
        Assert.Empty(FarmFailures.List([failing with { SelectedCompostQuantity = 1 }], null));
    }

    [Fact]
    public void DeduplicatesOrdersAndCapsAtFive()
    {
        var fullBank = new BankInfo(100, 100);
        FarmingAutomationReading[] plots =
        [
            Plot(autoCompost: true, canCompost: true, compostId: "MelvorBase:C2", compostName: "Compost 2", compostQty: 0),
            Plot(autoCompost: true, canCompost: true, compostId: "MelvorBase:C1", compostName: "Compost 1", compostQty: 0),
            Plot(autoHarvest: true, canHarvest: true, productId: "MelvorBase:H2", productName: "Harvest 2", productQty: 0),
            Plot(autoHarvest: true, canHarvest: true, productId: "MelvorBase:H1", productName: "Harvest 1", productQty: 0),
            Plot(autoPlant: true, canPlant: true, recipeId: "MelvorBase:P2", recipeName: "Plant 2", canAfford: false),
            Plot(autoPlant: true, canPlant: true, recipeId: "MelvorBase:P1", recipeName: "Plant 1", canAfford: false),
            // Duplicate (plant, P1) is dropped; (harvest, P1) has a different "what" so it counts separately.
            Plot(autoPlant: true, canPlant: true, recipeId: "MelvorBase:P1", recipeName: "Plant 1", canAfford: false),
            Plot(autoHarvest: true, canHarvest: true, productId: "MelvorBase:P1", productName: "Plant 1", productQty: 0),
        ];

        IReadOnlyList<FarmFailure> list = FarmFailures.List(plots, fullBank);
        Assert.Equal(5, list.Count);
        Assert.Equal(
        [
            new FarmFailure("plant", "MelvorBase:P1", "Plant 1"),
            new FarmFailure("plant", "MelvorBase:P2", "Plant 2"),
            new FarmFailure("harvest", "MelvorBase:H1", "Harvest 1"),
            new FarmFailure("harvest", "MelvorBase:H2", "Harvest 2"),
            new FarmFailure("harvest", "MelvorBase:P1", "Plant 1"),
        ], list);
    }
}
