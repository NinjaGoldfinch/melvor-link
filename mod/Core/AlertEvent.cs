namespace MelvorLink.Core;

/// <summary>A ninja-contract v1 event produced by the mod.</summary>
public sealed record AlertEvent(
    int V,
    string Id,
    string Service,
    string Kind,
    string Severity,
    string? State,
    string? DedupeKey,
    string Title,
    IReadOnlyDictionary<string, object?> Fields,
    DateTimeOffset OccurredAt,
    string? Body = null);

public enum DeathPlace
{
    Fight,
    Thieving,
    Agility,
}

/// <summary>One player death, reported from the game's PlayerDied event.</summary>
public sealed record Death(
    DateTimeOffset At, string Character, string? ItemId = null, int? Quantity = null, string? ItemName = null,
    DeathPlace Place = DeathPlace.Fight);

/// <summary>One completed slayer task, drained from the game's queue on Frame.</summary>
public sealed record SlayerTask(
    DateTimeOffset At,
    string Character,
    string EnemyId,
    string? EnemyName,
    int Length,
    bool? AutoSlayer,
    string? NextId = null,
    string? NextName = null,
    int? NextLength = null);
