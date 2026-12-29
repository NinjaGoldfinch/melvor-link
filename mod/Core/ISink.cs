namespace MelvorLink.Core;

/// <summary>
/// Where snapshots and alerts go. Both are called on the game's thread: they never block and never throw.
/// </summary>
public interface ISink
{
    /// <summary>The newest snapshot, or null when no character is open.</summary>
    void SnapshotTaken(Snapshot? snapshot);

    void AlertRaised(AlertEvent alert);
}
