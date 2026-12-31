namespace MelvorLink.Core;

/// <summary>One purchased farming plot's automation state, as plain values copied from the game.</summary>
public sealed record FarmingAutomationReading(
    bool AutoPlant,
    bool CanPlant,
    string? SelectedRecipeId,
    string? SelectedRecipeName,
    bool RequirementsMet,
    bool AutomationRequirementsMet,
    bool CanAffordRecipe,
    bool AutoHarvest,
    bool CanHarvest,
    string? HarvestProductId,
    string? HarvestProductName,
    int HarvestProductQuantity,
    bool AutoCompost,
    bool CategoryCanCompost,
    string? SelectedCompostId,
    string? SelectedCompostName,
    int SelectedCompostQuantity);

/// <summary>Finds failed automatic farming steps across purchased plots.</summary>
public static class FarmFailures
{
    const int MaxFailures = 5;

    public static IReadOnlyList<FarmFailure> List(IEnumerable<FarmingAutomationReading> plots, BankInfo? bank)
    {
        bool bankFull = bank != null && bank.Used >= bank.Max;
        var seen = new HashSet<(string What, string Id)>();
        var result = new List<FarmFailure>();

        foreach (FarmingAutomationReading plot in plots)
        {
            if (plot.AutoPlant
                && plot.CanPlant
                && plot.SelectedRecipeId is { } recipeId
                && plot.RequirementsMet
                && plot.AutomationRequirementsMet
                && !plot.CanAffordRecipe)
            {
                Add(seen, result, "plant", recipeId, plot.SelectedRecipeName);
            }

            if (plot.AutoHarvest
                && plot.CanHarvest
                && bankFull
                && plot.HarvestProductId is { } productId
                && plot.HarvestProductQuantity <= 0)
            {
                Add(seen, result, "harvest", productId, plot.HarvestProductName);
            }

            if (plot.AutoCompost
                && plot.CategoryCanCompost
                && plot.SelectedCompostId is { } compostId
                && plot.SelectedCompostQuantity <= 0)
            {
                Add(seen, result, "compost", compostId, plot.SelectedCompostName);
            }
        }

        result.Sort((a, b) =>
        {
            int byWhat = WhatOrder(a.What).CompareTo(WhatOrder(b.What));
            return byWhat != 0 ? byWhat : string.CompareOrdinal(a.Id, b.Id);
        });

        if (result.Count > MaxFailures) result.RemoveRange(MaxFailures, result.Count - MaxFailures);
        return result;
    }

    static void Add(HashSet<(string What, string Id)> seen, List<FarmFailure> result, string what, string id, string? name)
    {
        if (seen.Add((what, id))) result.Add(new FarmFailure(what, id, name ?? ""));
    }

    static int WhatOrder(string what) => what switch
    {
        "plant" => 0,
        "harvest" => 1,
        "compost" => 2,
        _ => 3,
    };
}
