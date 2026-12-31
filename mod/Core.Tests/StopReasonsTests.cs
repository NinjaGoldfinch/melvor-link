using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class StopReasonsTests
{
    static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    static Snapshot Snap(
        DateTimeOffset at,
        StoppedInfo? stopped,
        BankInfo? bank = null,
        ActionInfo? action = null) =>
        new(at, "running", "Hero", action, null, null, null, bank, stopped);

    [Fact]
    public void StoppedReturnsNullWhileActionRunsOrLogUnreadAndUsesMaxTimestampRegardlessOfOrder()
    {
        LogEntry[] entries =
        [
            new(LogEntryKind.Reason, Noon.AddSeconds(1)),
            new(LogEntryKind.BankLost, Noon.AddSeconds(2), "MelvorBase:Ore", "Ore"),
            new(LogEntryKind.Reason, Noon.AddSeconds(5)),
            new(LogEntryKind.BankLost, Noon.AddSeconds(8), "MelvorBase:Gem", "Gem"),
            new(LogEntryKind.Reason, Noon.AddSeconds(3)),
        ];

        Assert.Null(StopReasons.Stopped(new ActionInfo("MelvorBase:Mining", "Copper"), entries, true));
        Assert.Null(StopReasons.Stopped(null, null, true));

        StoppedInfo? stopped = StopReasons.Stopped(null, entries, true);
        Assert.Equal(new StoppedInfo(Noon.AddSeconds(5), Noon.AddSeconds(8), true), stopped);

        StoppedInfo? empty = StopReasons.Stopped(null, [], false);
        Assert.Equal(new StoppedInfo(null, null, false), empty);
    }

    [Fact]
    public void ReasonEntryTimeWindowIsInclusiveOfTenSecondsAroundLastSeenAndNow()
    {
        DateTimeOffset lastSeenAt = Noon;
        DateTimeOffset now = Noon.AddSeconds(5);
        var crafting = new ActionInfo("MelvorBase:Crafting", "Leather Body");

        // Just inside lower bound (lastSeenAt - 10s) and upper bound (now + 10s).
        Assert.Equal(
            new StopReason(StopCauseKind.OutOfSupply),
            StopReasons.Why(crafting, lastSeenAt, Snap(now, new StoppedInfo(lastSeenAt.AddSeconds(-10), null, true))));
        Assert.Equal(
            new StopReason(StopCauseKind.OutOfSupply),
            StopReasons.Why(crafting, lastSeenAt, Snap(now, new StoppedInfo(now.AddSeconds(10), null, true))));

        // Just outside lower bound (-11s) and upper bound (+11s).
        Assert.Null(StopReasons.Why(crafting, lastSeenAt, Snap(now, new StoppedInfo(lastSeenAt.AddSeconds(-11), null, true))));
        Assert.Null(StopReasons.Why(crafting, lastSeenAt, Snap(now, new StoppedInfo(now.AddSeconds(11), null, true))));
    }

    [Fact]
    public void ReasonEntryPicksSoonestSupplyWithinTwoMinutesAndTiesById()
    {
        DateTimeOffset lastSeenAt = Noon;
        DateTimeOffset now = Noon.AddSeconds(5);
        var stopped = new StoppedInfo(Noon.AddSeconds(2), null, true);

        // Exactly 2 minutes counts; 2m01s does not.
        var atBoundary = new ActionInfo("MelvorBase:Crafting", "Leather Body", null,
        [
            new UsedSupply("MelvorBase:Thread", "Thread", "item", 50, lastSeenAt.AddMinutes(2).AddSeconds(1)),
            new UsedSupply("MelvorBase:Leather", "Leather", "item", 2, lastSeenAt.AddMinutes(2)),
        ]);
        Assert.Equal(
            new StopReason(StopCauseKind.OutOfSupply, "MelvorBase:Leather", "Leather"),
            StopReasons.Why(atBoundary, lastSeenAt, Snap(now, stopped)));

        var outside = new ActionInfo("MelvorBase:Crafting", "Leather Body", null,
        [
            new UsedSupply("MelvorBase:Leather", "Leather", "item", 2, lastSeenAt.AddMinutes(2).AddSeconds(1)),
        ]);
        Assert.Equal(
            new StopReason(StopCauseKind.OutOfSupply),
            StopReasons.Why(outside, lastSeenAt, Snap(now, stopped)));

        // Ties in runs_out_at break by id.
        var tied = new ActionInfo("MelvorBase:Crafting", "Leather Body", null,
        [
            new UsedSupply("MelvorBase:Zed", "Zed", "item", 2, lastSeenAt.AddMinutes(1)),
            new UsedSupply("MelvorBase:Alpha", "Alpha", "item", 2, lastSeenAt.AddMinutes(1)),
        ]);
        Assert.Equal(
            new StopReason(StopCauseKind.OutOfSupply, "MelvorBase:Alpha", "Alpha"),
            StopReasons.Why(tied, lastSeenAt, Snap(now, stopped)));

        // Hunting without named supply still returns OutOfSupply with null item.
        var hunting = new ActionInfo("MelvorBase:Hunting", "Wild Wolf");
        Assert.Equal(
            new StopReason(StopCauseKind.OutOfSupply),
            StopReasons.Why(hunting, lastSeenAt, Snap(now, stopped)));
    }

    [Fact]
    public void BankFullReasonRespectsWindowSettingFullnessAndReasonPriority()
    {
        DateTimeOffset lastSeenAt = Noon;
        DateTimeOffset now = Noon.AddSeconds(5);
        var mining = new ActionInfo("MelvorBase:Mining", "Mithril");

        // Just inside bounds.
        Assert.Equal(
            new StopReason(StopCauseKind.BankFull),
            StopReasons.Why(mining, lastSeenAt, Snap(now, new StoppedInfo(null, lastSeenAt.AddSeconds(-10), true), new BankInfo(100, 100))));
        Assert.Equal(
            new StopReason(StopCauseKind.BankFull),
            StopReasons.Why(mining, lastSeenAt, Snap(now, new StoppedInfo(null, now.AddSeconds(10), true), new BankInfo(100, 100))));

        // Just outside bounds.
        Assert.Null(StopReasons.Why(mining, lastSeenAt, Snap(now, new StoppedInfo(null, lastSeenAt.AddSeconds(-11), true), new BankInfo(100, 100))));
        Assert.Null(StopReasons.Why(mining, lastSeenAt, Snap(now, new StoppedInfo(null, now.AddSeconds(11), true), new BankInfo(100, 100))));

        // Setting off or unknown, or bank has room.
        Assert.Null(StopReasons.Why(mining, lastSeenAt, Snap(now, new StoppedInfo(null, Noon.AddSeconds(2), false), new BankInfo(100, 100))));
        Assert.Null(StopReasons.Why(mining, lastSeenAt, Snap(now, new StoppedInfo(null, Noon.AddSeconds(2), null), new BankInfo(100, 100))));
        Assert.Null(StopReasons.Why(mining, lastSeenAt, Snap(now, new StoppedInfo(null, Noon.AddSeconds(2), true), new BankInfo(99, 100))));
        Assert.Null(StopReasons.Why(mining, lastSeenAt, Snap(now, new StoppedInfo(null, Noon.AddSeconds(2), true), null)));

        // Both entries present: reason entry wins even when bank is newer.
        Assert.Equal(
            new StopReason(StopCauseKind.OutOfSupply),
            StopReasons.Why(mining, lastSeenAt, Snap(now, new StoppedInfo(Noon.AddSeconds(1), Noon.AddSeconds(4), true), new BankInfo(100, 100))));
    }

    [Fact]
    public void ClockSetBackReturnsNoReason()
    {
        DateTimeOffset lastSeenAt = Noon;
        DateTimeOffset setBackNow = Noon.AddSeconds(-30);
        var mining = new ActionInfo("MelvorBase:Mining", "Mithril");

        // Entry near old time or near new set-back time cannot satisfy [lastSeenAt - 10s, now + 10s].
        Assert.Null(StopReasons.Why(mining, lastSeenAt, Snap(setBackNow, new StoppedInfo(Noon, null, true))));
        Assert.Null(StopReasons.Why(mining, lastSeenAt, Snap(setBackNow, new StoppedInfo(setBackNow, null, true))));
    }
}
