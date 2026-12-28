namespace MelvorLink.Core;

/// <summary>
/// One purchased farming plot, as plain values. CanPlant and CanWater come from the plot's State:
/// the plot's own CanPlant is false until a crop is selected. TimerEndsAt is null when no timer is running.
/// </summary>
public readonly record struct PlotReading(bool CanHarvest, bool CanPlant, bool CanWater, DateTimeOffset? TimerEndsAt);

public static class PlotSorting
{
    public static FarmingInfo Count(IEnumerable<PlotReading> plots)
    {
        int ready = 0, growing = 0, givingBonus = 0, empty = 0;
        DateTimeOffset? next = null;
        foreach (PlotReading plot in plots)
        {
            if (plot.CanHarvest) ready++;
            else if (plot.CanPlant) empty++;
            else if (plot.TimerEndsAt is not { } due) continue;
            else if (plot.CanWater)
            {
                growing++;
                if (next == null || due < next) next = due;
            }
            else givingBonus++;   // a grown plot: its timer is the bonus, not the crop
        }
        return new FarmingInfo(ready, growing, givingBonus, empty, next);
    }
}
