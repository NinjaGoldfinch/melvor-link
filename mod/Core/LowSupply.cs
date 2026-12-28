namespace MelvorLink.Core;

public enum SupplyChange { None, Opened, Resolved }

/// <summary>Says once that a supply ran low, and once that it recovered.</summary>
public sealed class LowSupply(int threshold)
{
    public bool IsLow { get; private set; }

    public SupplyChange Update(int quantity)
    {
        bool low = quantity <= threshold;
        if (low == IsLow) return SupplyChange.None;
        IsLow = low;
        return low ? SupplyChange.Opened : SupplyChange.Resolved;
    }
}
