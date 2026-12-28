using System.Text.Json;

namespace MelvorLink.Core;

/// <summary>One read of the game, made on the game's thread. Plain values only: any thread may use it.</summary>
public sealed record Snapshot(
    DateTimeOffset TakenAt, string GameState, string Character, ActionInfo? Action,
    CombatInfo? Combat, FarmingInfo? Farming, RanchingInfo? Ranching, BankInfo? Bank);

public sealed record ActionInfo(string SkillId, string Target);
public sealed record Supply(string Id, int Quantity);

/// <summary>Ammo is null when the weapon needs none, and has a quantity of 0 when it needs some and none is equipped.</summary>
public sealed record CombatInfo(double Hp, double MaxHp, Supply? Food, Supply? Ammo);

public sealed record FarmingInfo(int Ready, int Growing, int GivingBonus, int Empty, DateTimeOffset? NextReadyAt);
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
