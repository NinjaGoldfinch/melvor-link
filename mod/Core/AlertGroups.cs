namespace MelvorLink.Core;

/// <summary>The groups of alerts that can be switched off.</summary>
[Flags]
public enum AlertGroup
{
    None = 0,
    Death = 1,
    Supplies = 2,
    Idle = 4,
    Farming = 8,
    Wine = 16,
    Ranching = 32,
    Bank = 64,
    Slayer = 128,
}

/// <summary>The names of the alerts, which end their ids and dedupe keys.</summary>
public static class AlertName
{
    public const string Death = "death";
    public const string Food = "food";
    public const string FoodOut = "food_out";
    public const string Ammo = "ammo";
    public const string AmmoOut = "ammo_out";
    public const string Runes = "runes";
    public const string RunesOut = "runes_out";
    public const string Supply = "supply";
    public const string BaitOut = "bait_out";
    public const string Bonfire = "bonfire";
    public const string Idle = "idle";
    public const string Farming = "farming";
    public const string FarmFailing = "farm_failing";
    public const string Mill = "mill";
    public const string Wine = "wine";
    public const string WineOut = "wine_out";
    public const string Feed = "feed";
    public const string FeedOut = "feed_out";
    public const string Ranching = "ranching";
    public const string Bank = "bank";
    public const string BankFull = "bank_full";
    public const string BankLost = "bank_lost";
    public const string Slayer = "slayer";
}

/// <summary>Which alerts each group covers, and its name in the settings file.</summary>
public static class AlertGroups
{
    public sealed record Entry(AlertGroup Group, string Name, IReadOnlyList<string> Alerts);

    public static IReadOnlyList<Entry> Table { get; } =
    [
        new(AlertGroup.Death, "death", [AlertName.Death]),
        new(AlertGroup.Supplies, "supplies",
        [
            AlertName.Food, AlertName.FoodOut, AlertName.Ammo, AlertName.AmmoOut, AlertName.Runes, AlertName.RunesOut,
            AlertName.Supply, AlertName.BaitOut, AlertName.Bonfire,
        ]),
        new(AlertGroup.Idle, "idle", [AlertName.Idle]),
        new(AlertGroup.Farming, "farming", [AlertName.Farming, AlertName.FarmFailing, AlertName.Mill]),
        new(AlertGroup.Wine, "wine", [AlertName.Wine, AlertName.WineOut, AlertName.Feed, AlertName.FeedOut]),
        new(AlertGroup.Ranching, "ranching", [AlertName.Ranching]),
        new(AlertGroup.Bank, "bank", [AlertName.Bank, AlertName.BankFull, AlertName.BankLost]),
        new(AlertGroup.Slayer, "slayer", [AlertName.Slayer]),
    ];

    public static AlertGroup All { get; } = Table.Aggregate(AlertGroup.None, (all, entry) => all | entry.Group);

    /// <summary>The group of an alert. One that is in no group gives None, so it counts as on.</summary>
    public static AlertGroup Of(string alertName) =>
        Table.FirstOrDefault(entry => entry.Alerts.Contains(alertName))?.Group ?? AlertGroup.None;

    /// <summary>The group with this name in the settings file, or None.</summary>
    public static AlertGroup Named(string name) =>
        Table.FirstOrDefault(entry => entry.Name == name)?.Group ?? AlertGroup.None;
}
