using System.Text.Json;

namespace MelvorLink.Core;

/// <summary>One read of the game, made on the game's thread. Plain values only: any thread may use it.</summary>
public sealed record Snapshot(
    DateTimeOffset TakenAt, string GameState, string Character, ActionInfo? Action,
    CombatInfo? Combat, FarmingInfo? Farming, RanchingInfo? Ranching, BankInfo? Bank);

/// <summary>
/// Active action, or null when idle.
/// Skills is null when the entity has no tracker and empty when there is nothing to show.
/// </summary>
public sealed record ActionInfo(string SkillId, string Target, IReadOnlyList<SkillInfo>? Skills = null);

/// <summary>
/// One skill tracked by the active action. Name is translated and only for showing.
/// XpIntoLevel and XpToNextLevel are null at the level cap; XpPerHour is null when not known.
/// </summary>
public sealed record SkillInfo(
    string Id, string Name, int Level, long? XpIntoLevel, long? XpToNextLevel, long? XpPerHour, DateTimeOffset? NextLevelAt);

/// <summary>RunsOutAt is when it runs out at the recent rate of use, or null when that is not known.</summary>
public sealed record Supply(string Id, int Quantity, DateTimeOffset? RunsOutAt = null);
public sealed record RuneSupply(string Id, int PerCast, int Quantity, DateTimeOffset? RunsOutAt = null);
public sealed record SpellInfo(string Id, IReadOnlyList<RuneSupply> Runes);

/// <summary>
/// Ammo is null when the weapon needs none, and has a quantity of 0 when it needs some and none is equipped.
/// Spell is null when no spell can be used or none is selected.
/// </summary>
public sealed record CombatInfo(double Hp, double MaxHp, Supply? Food, Supply? Ammo, SpellInfo? Spell);

/// <summary>
/// AutomationItems lists each farming automation item in use, or null when not read.
/// RunsOutAt is null when an item ran out and dropped out of the game's estimate while plots remain empty.
/// </summary>
public sealed record FarmingInfo(
    int Ready, int Growing, int GivingBonus, int Empty, DateTimeOffset? NextReadyAt,
    IReadOnlyList<Supply>? AutomationItems = null);
public sealed record RanchingInfo(int Animals, bool NeedsAttention, DateTimeOffset? NextFeedingAt);
public sealed record BankInfo(int Used, int Max);

public static class Wire
{
    /// <summary>The JSON settings of every message: snake_case names, one line.</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };
}
