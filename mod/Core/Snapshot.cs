using System.Text.Json;
using System.Text.Json.Serialization;

namespace MelvorLink.Core;

/// <summary>One read of the game, made on the game's thread. Plain values only: any thread may use it.</summary>
public sealed record Snapshot(
    DateTimeOffset TakenAt, string GameState, string Character, ActionInfo? Action,
    CombatInfo? Combat, FarmingInfo? Farming, RanchingInfo? Ranching, BankInfo? Bank,
    StoppedInfo? Stopped = null, BonfireInfo? Bonfire = null);

/// <summary>A food or bait item held for a non-combat activity.</summary>
public sealed record HeldItem(string Id, string Name, int Quantity);

/// <summary>Bonfire burning state and when it runs out, or null when not read.</summary>
public sealed record BonfireInfo(bool Burning, DateTimeOffset? RunsOutAt)
{
    [JsonIgnore]
    public bool Paused { get; init; }
}

/// <summary>
/// Times of the newest stop-related log entries and whether bank-full stops the action.
/// Null while an action runs or when the event log could not be read.
/// </summary>
public sealed record StoppedInfo(DateTimeOffset? ReasonAt, DateTimeOffset? BankLostAt, bool? StopsWhenFull);

/// <summary>
/// Active action, or null when idle.
/// Skills and Supplies are null when the entity has no tracker and empty when there is nothing to show.
/// ActionsPerHour counts kills in a fight; it and GoldPerHour are null when not known, and gold can be below 0.
/// </summary>
public sealed record ActionInfo(
    string SkillId, string Target, IReadOnlyList<SkillInfo>? Skills = null, IReadOnlyList<UsedSupply>? Supplies = null,
    HeldItem? Food = null, HeldItem? Bait = null, long? ActionsPerHour = null, long? GoldPerHour = null);

/// <summary>
/// One skill tracked by the active action. Name is translated and only for showing.
/// XpIntoLevel and XpToNextLevel are null at the level cap; XpPerHour is null when not known.
/// </summary>
public sealed record SkillInfo(
    string Id, string Name, int Level, long? XpIntoLevel, long? XpToNextLevel, long? XpPerHour, DateTimeOffset? NextLevelAt);

/// <summary>
/// One item or currency used up by the active action. Name is translated and only for showing.
/// Kind is "item" or "currency". RunsOutAt is null when not enough samples are covered or over 100 years off.
/// </summary>
public sealed record UsedSupply(string Id, string Name, string Kind, long Quantity, DateTimeOffset? RunsOutAt);

/// <summary>
/// RunsOutAt is when it runs out at the recent rate of use, or null when that is not known.
/// Name is translated and only for showing.
/// </summary>
public sealed record Supply(string Id, int Quantity, DateTimeOffset? RunsOutAt = null, string? Name = null);
public sealed record RuneSupply(string Id, int PerCast, int Quantity, DateTimeOffset? RunsOutAt = null, string? Name = null);
/// <summary>Name is translated and only for showing.</summary>
public sealed record SpellInfo(string Id, IReadOnlyList<RuneSupply> Runes, string? Name = null);

/// <summary>
/// Ammo is null when the weapon needs none, and has a quantity of 0 when it needs some and none is equipped.
/// Spell is null when no spell can be used or none is selected.
/// </summary>
public sealed record CombatInfo(double Hp, double MaxHp, Supply? Food, Supply? Ammo, SpellInfo? Spell);

public sealed record FarmFailure(string What, string Id, string Name);

public sealed record MillInfo(bool Active, bool CanRun, string Name)
{
    [JsonIgnore]
    public string? RecipeId { get; init; }
}

/// <summary>
/// AutomationItems lists each farming automation item in use, or null when not read.
/// RunsOutAt is null when an item ran out and dropped out of the game's estimate while plots remain empty.
/// </summary>
public sealed record FarmingInfo(
    int Ready, int Growing, int GivingBonus, int Empty, DateTimeOffset? NextReadyAt,
    IReadOnlyList<Supply>? AutomationItems = null,
    IReadOnlyList<FarmFailure>? Failing = null,
    MillInfo? Mill = null)
{
    [JsonIgnore]
    public bool MillRead { get; init; } = true;
}
public sealed record RanchingNeeds(
    int Pets, int Repairs, int? LowestMaintenance, int Hungry, int Unhappy, int Unsatisfied);

public sealed record FeedSupply(
    string Id, string Name, int Quantity, double PerFeeding, DateTimeOffset? RunsOutAt);

public sealed record RanchingInfo(
    int Animals, bool NeedsAttention, DateTimeOffset? NextFeedingAt,
    RanchingNeeds? Needs = null, IReadOnlyList<FeedSupply>? Feed = null)
{
    [JsonIgnore]
    public TimeSpan? FeedingInterval { get; init; }

    [JsonIgnore]
    public IReadOnlyList<FeedSupply>? AllFeed { get; init; }
}

public sealed record LostItem(string Id, string Name);
public sealed record BankInfo(int Used, int Max, IReadOnlyList<LostItem>? Lost = null);

public static class Wire
{
    /// <summary>The JSON settings of every message: snake_case names, one line.</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };
}
