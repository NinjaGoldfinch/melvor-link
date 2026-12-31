using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class LostItemsTests
{
    static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    static LogEntry Loss(DateTimeOffset at, string id, string name) =>
        new(LogEntryKind.BankLost, at, id, name);

    [Fact]
    public void ItemsLostBeforeFullDoNotCountAndWhileFullUpToFiveNewestUniqueCount()
    {
        var tracker = new LostItems();

        // t0: bank has room; a loss happened before full.
        BankInfo b1 = tracker.Update(90, 100, [Loss(Noon.AddSeconds(-2), "MelvorBase:Old", "Old")], Noon);
        Assert.Empty(b1.Lost!);

        // t0+5: bank turns full -> fullSince = t0. Loss at t0 does NOT count (strictly after), losses after t0 count.
        LogEntry[] entries =
        [
            Loss(Noon.AddSeconds(1), "MelvorBase:A", "Item A"),
            Loss(Noon.AddSeconds(4), "MelvorBase:B", "Item B"),
            Loss(Noon.AddSeconds(2), "MelvorBase:A", "Item A"),
            Loss(Noon.AddSeconds(3), "MelvorBase:C", "Item C"),
            Loss(Noon.AddSeconds(5), "MelvorBase:D", "Item D"),
            Loss(Noon.AddSeconds(6), "MelvorBase:E", "Item E"),
            Loss(Noon.AddSeconds(7), "MelvorBase:F", "Item F"),
            Loss(Noon, "MelvorBase:AtPrev", "At Prev"),
        ];
        BankInfo b2 = tracker.Update(100, 100, entries, Noon.AddSeconds(5));
        Assert.Equal(
            [
                new LostItem("MelvorBase:F", "Item F"),
                new LostItem("MelvorBase:E", "Item E"),
                new LostItem("MelvorBase:D", "Item D"),
                new LostItem("MelvorBase:B", "Item B"),
                new LostItem("MelvorBase:C", "Item C"),
            ],
            b2.Lost);

        // Loss more than 10s in the future is ignored; same item twice keeps newest position.
        BankInfo b3 = tracker.Update(
            100, 100,
            [
                Loss(Noon.AddSeconds(21), "MelvorBase:Future", "Future"),
                Loss(Noon.AddSeconds(8), "MelvorBase:A", "Item A"),
                Loss(Noon.AddSeconds(2), "MelvorBase:A", "Item A"),
            ],
            Noon.AddSeconds(10));
        Assert.Equal([new LostItem("MelvorBase:A", "Item A")], b3.Lost);
    }

    [Fact]
    public void RoomClearsLostAndResetsStartForNextFullPeriod()
    {
        var tracker = new LostItems();

        tracker.Update(99, 100, [], Noon);
        BankInfo full1 = tracker.Update(100, 100, [Loss(Noon.AddSeconds(2), "MelvorBase:Lobster", "Raw Lobster")], Noon.AddSeconds(5));
        Assert.Single(full1.Lost!);

        // Bank has room again -> empty list.
        BankInfo room = tracker.Update(99, 100, [Loss(Noon.AddSeconds(2), "MelvorBase:Lobster", "Raw Lobster")], Noon.AddSeconds(10));
        Assert.Empty(room.Lost!);

        // Full again at t+15 -> fullSince is t+10, so t+2 loss does not count; t+12 does.
        BankInfo full2 = tracker.Update(
            100, 100,
            [
                Loss(Noon.AddSeconds(2), "MelvorBase:Lobster", "Raw Lobster"),
                Loss(Noon.AddSeconds(12), "MelvorBase:Ring", "Example Ring"),
            ],
            Noon.AddSeconds(15));
        Assert.Equal([new LostItem("MelvorBase:Ring", "Example Ring")], full2.Lost);
    }

    [Fact]
    public void FirstSnapshotAlreadyFullCountsFromItsOwnTime()
    {
        var tracker = new LostItems();
        BankInfo first = tracker.Update(
            100, 100,
            [
                Loss(Noon, "MelvorBase:AtNow", "At Now"),
                Loss(Noon.AddSeconds(1), "MelvorBase:After", "After"),
            ],
            Noon);
        Assert.Equal([new LostItem("MelvorBase:After", "After")], first.Lost);
    }

    [Fact]
    public void UnreadLogReturnsNullWhileKeepingFullSinceTime()
    {
        var tracker = new LostItems();
        tracker.Update(99, 100, [], Noon);

        BankInfo fullUnread = tracker.Update(100, 100, null, Noon.AddSeconds(5));
        Assert.Null(fullUnread.Lost);

        // Next snapshot reads the log: loss from Noon+2 (after Noon) still counts.
        BankInfo fullRead = tracker.Update(
            100, 100,
            [Loss(Noon.AddSeconds(2), "MelvorBase:Shrimp", "Raw Shrimp")],
            Noon.AddSeconds(10));
        Assert.Equal([new LostItem("MelvorBase:Shrimp", "Raw Shrimp")], fullRead.Lost);

        // Room with unread log returns null and clears _fullSince.
        BankInfo roomUnread = tracker.Update(90, 100, null, Noon.AddSeconds(15));
        Assert.Null(roomUnread.Lost);
    }

    [Fact]
    public void ClockSetBackWhileFullOrWhenTurningFullRestartsFromNow()
    {
        var tracker = new LostItems();

        // Clock set back while already full.
        tracker.Update(100, 100, [], Noon);
        BankInfo setBackFull = tracker.Update(
            100, 100,
            [
                Loss(Noon.AddSeconds(-15), "MelvorBase:Before", "Before"),
                Loss(Noon.AddSeconds(-5), "MelvorBase:After", "After"),
            ],
            Noon.AddSeconds(-10));
        Assert.Equal([new LostItem("MelvorBase:After", "After")], setBackFull.Lost);

        // Clock set back in the same step in which the bank turns full (Condition 5).
        var tracker2 = new LostItems();
        tracker2.Update(95, 100, [], Noon.AddMinutes(10));
        DateTimeOffset backNow = Noon;
        BankInfo turnedFullOnSetBack = tracker2.Update(
            100, 100,
            [Loss(backNow.AddSeconds(2), "MelvorBase:Coal", "Coal")],
            backNow);
        Assert.Equal([new LostItem("MelvorBase:Coal", "Coal")], turnedFullOnSetBack.Lost);
    }
}
