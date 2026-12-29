using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class OutboxTests
{
    static AlertEvent Alert(string id, string? key, string? state = "open") => new(
        1, id, "melvor-idle-2", "test.kind", "warn", state, key, id, new Dictionary<string, object?>(), default);

    static Snapshot Of(string character) => new(default, "running", character, null, null, null, null, null);

    // Takes everything that waits, as a connection whose sends all succeed does.
    static List<string> Drain(Outbox outbox)
    {
        var sent = new List<string>();
        while (outbox.Next() is { } item)
        {
            switch (item)
            {
                case Outbox.SnapshotItem s: sent.Add(s.Snapshot?.Character ?? "closed"); break;
                case Outbox.AlertItem a: sent.Add(a.Alert.Id); outbox.Sent(a.Alert); break;
                case Outbox.AnswerItem r: sent.Add(r.Request.Id); break;
            }
        }
        return sent;
    }

    [Fact]
    public void WhileOfflineKeepsTheNewestSnapshotTheNewestOfEachKeyAndEveryDeath()
    {
        var outbox = new Outbox();
        outbox.SnapshotTaken(Of("old"));
        outbox.AlertRaised(Alert("food-1", "food"));
        outbox.AlertRaised(Alert("death-1", null, null));
        outbox.AlertRaised(Alert("bank-1", "bank"));
        outbox.AlertRaised(Alert("death-2", null, null));
        outbox.AlertRaised(Alert("food-2", "food"));
        outbox.SnapshotTaken(Of("new"));

        Assert.Equal(["new", "death-1", "bank-1", "death-2", "food-2"], Drain(outbox));
    }

    [Fact]
    public void ANewConnectionStartsWithTheSnapshotAndRepeatsWhatIsOpenAndNotWaiting()
    {
        var outbox = new Outbox();
        outbox.AlertRaised(Alert("food", "food"));
        outbox.AlertRaised(Alert("bank", "bank"));
        outbox.AlertRaised(Alert("idle", "idle"));
        Drain(outbox);
        outbox.AlertRaised(Alert("bank-over", "bank", "resolved"));
        outbox.AlertRaised(Alert("idle-worse", "idle"));

        outbox.Begin();

        Assert.Equal(["closed", "food", "bank-over", "idle-worse"], Drain(outbox));
    }

    [Fact]
    public void AnOpenAlertResolvedAfterBeginIsNotRepeated()
    {
        var outbox = new Outbox();
        outbox.AlertRaised(Alert("food", "food"));
        Drain(outbox);
        outbox.Begin();
        outbox.AlertRaised(Alert("food-over", "food", "resolved"));

        Assert.Equal(["closed", "food-over"], Drain(outbox));
    }

    [Fact]
    public void AnOpenAlertReplacedAfterBeginIsNotRepeated()
    {
        var outbox = new Outbox();
        outbox.AlertRaised(Alert("food", "food"));
        Drain(outbox);
        outbox.Begin();
        outbox.AlertRaised(Alert("food-worse", "food"));

        Assert.Equal(["closed", "food-worse"], Drain(outbox));
    }

    [Fact]
    public void StopsAt256AndSaysSoOnceUntilThereIsRoom()
    {
        var outbox = new Outbox();
        int said = 0;
        for (int i = 0; i < Outbox.MaxAlerts + 10; i++)
            if (outbox.AlertRaised(Alert($"{i}", null))) said++;
        Assert.Equal(1, said);

        var first = Assert.IsType<Outbox.AlertItem>(outbox.Next());
        Assert.Equal("10", first.Alert.Id);
        outbox.Sent(first.Alert);
        Assert.False(outbox.AlertRaised(Alert("fits", null)));
        Assert.True(outbox.AlertRaised(Alert("over", null)));
        Assert.Equal(Outbox.MaxAlerts, Drain(outbox).Count);
    }

    [Fact]
    public void AnOpenAlertPushedOutIsRepeatedOnTheNextConnection()
    {
        var outbox = new Outbox();
        outbox.AlertRaised(Alert("food", "food"));
        for (int i = 0; i < Outbox.MaxAlerts; i++) outbox.AlertRaised(Alert($"{i}", null));
        outbox.Begin();

        Assert.Equal(["closed", "food"], Drain(outbox).Take(2));
    }

    [Fact]
    public void SentRemovesOnlyThatAlert()
    {
        var outbox = new Outbox();
        outbox.AlertRaised(Alert("food-1", "food"));
        var first = Assert.IsType<Outbox.AlertItem>(outbox.Next());
        outbox.AlertRaised(Alert("food-2", "food"));
        outbox.Sent(first.Alert);

        Assert.Equal(["food-2"], Drain(outbox));
    }

    [Fact]
    public void HoldsSixteenRequestsAndForgetsThemOnANewConnection()
    {
        var outbox = new Outbox();
        for (int i = 0; i < Outbox.MaxRequests; i++) Assert.True(outbox.Requested(new Request($"{i}", "status.get")));
        Assert.False(outbox.Requested(new Request("over", "status.get")));

        outbox.Begin();
        Assert.Equal(["closed"], Drain(outbox));
    }
}
