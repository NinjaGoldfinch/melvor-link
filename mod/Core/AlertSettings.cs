namespace MelvorLink.Core;

/// <summary>Thresholds and delays for alerts.</summary>
public sealed record AlertSettings
{
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan Gap { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan SupplyOpenTime { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan SupplyResolveTime { get; init; } = TimeSpan.FromMinutes(45);
    // Not in the settings file.
    public TimeSpan SupplyArmTime { get; init; } = TimeSpan.FromMinutes(5);
    public int SupplyOpenQuantity { get; init; } = 10;
    public int SupplyResolveQuantity { get; init; } = 15;
    public int RuneResolveCasts { get; init; } = 10;
    public TimeSpan Idle { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Farming { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan WineOpenTime { get; init; } = TimeSpan.FromHours(12);
    public TimeSpan WineResolveTime { get; init; } = TimeSpan.FromHours(18);
    public TimeSpan Ranching { get; init; } = TimeSpan.FromMinutes(5);
    public int BankOpenFree { get; init; } = 5;
    public int BankResolveFree { get; init; } = 8;
    /// <summary>The groups whose alerts are not sent.</summary>
    public AlertGroup Off { get; init; }
}
