using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class BridgeConnectionTests
{
    const int Guard = 30_000;
    const string Request = """{"v":1,"type":"request","id":"r-1","method":"status.get","params":{}}""";

    static readonly TimeSpan TenSeconds = TimeSpan.FromSeconds(10);
    static readonly TimeSpan OneMinute = TimeSpan.FromMinutes(1);

    static Snapshot At(string character) => new(
        new DateTimeOffset(2026, 12, 29, 6, 0, 0, TimeSpan.FromHours(13)), "running", character,
        null, null, null, null, null);

    static AlertEvent Alert(string id, string? name, string? state = "open") => new(
        1, id, "melvor-idle-2", "test.kind", "warn", state, name == null ? null : "melvor-idle-2:x:" + name, id,
        new Dictionary<string, object?>(), At("x").TakenAt);

    static string Type(JsonElement message) => message.GetProperty("type").GetString()!;
    static string DataId(JsonElement message) => message.GetProperty("data").GetProperty("id").GetString()!;
    static string Id(JsonElement message) => message.GetProperty("id").GetString()!;
    static string Character(JsonElement message) => message.GetProperty("data").GetProperty("character").GetString()!;

    [Fact(Timeout = Guard)]
    public async Task SendsHelloTheSnapshotAndThenWhatWaitsInOrder()
    {
        var bridge = new Harness();
        bridge.Connection.AlertRaised(Alert("food", "food"));
        bridge.Connection.SnapshotTaken(At("first"));
        bridge.Connection.AlertRaised(Alert("death", null, null));
        bridge.Connection.SnapshotTaken(At("newest"));
        bridge.Start();
        FakeSocket socket = await bridge.Socket();
        socket.Connected.SetResult(true);

        JsonElement hello = await socket.Sent();
        Assert.Equal("hello", Type(hello));
        Assert.True(hello.GetProperty("token").GetString() == Harness.Secret);
        Assert.Equal("m-1", Id(hello));
        Assert.Equal("2026-12-29T06:00:00+13:00", hello.GetProperty("sent_at").GetString());
        Assert.Equal("newest", Character(await socket.Sent()));
        Assert.Equal("food", DataId(await socket.Sent()));
        Assert.Equal("death", DataId(await socket.Sent()));

        bridge.Connection.AlertRaised(Alert("bank", "bank"));
        JsonElement later = await socket.Sent();
        Assert.Equal("bank", DataId(later));
        Assert.Equal("m-5", Id(later));
        bridge.Connection.SnapshotTaken(null);
        Assert.Equal(JsonValueKind.Null, (await socket.Sent()).GetProperty("data").ValueKind);
    }

    [Fact(Timeout = Guard)]
    public async Task AfterReconnectingRepeatsOnlyTheOpenAlertsOnceEach()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Connected();
        bridge.Connection.AlertRaised(Alert("food", "food"));
        bridge.Connection.AlertRaised(Alert("bank", "bank"));
        bridge.Connection.AlertRaised(Alert("bank-over", "bank", "resolved"));
        bridge.Connection.AlertRaised(Alert("death", null, null));
        string firstEnvelope = "";
        foreach (string expected in new[] { "food", "bank-over", "death" })
        {
            // The resolved one may have replaced the open one before or after that was sent.
            JsonElement message = await socket.Sent();
            if (DataId(message) == "bank") message = await socket.Sent();
            Assert.Equal(expected, DataId(message));
            if (expected == "food") firstEnvelope = Id(message);
        }
        // Closing before the connection has seen the last send finish would keep that alert.
        await bridge.Time.Stopped(TenSeconds);
        await socket.Close();
        await bridge.Paused();
        bridge.Connection.AlertRaised(Alert("idle", "idle"));

        FakeSocket second = await bridge.Connected();
        JsonElement repeated = await second.Sent();
        Assert.Equal("food", DataId(repeated));
        Assert.NotEqual(firstEnvelope, Id(repeated));
        Assert.Equal("idle", DataId(await second.Sent()));
        bridge.Connection.AlertRaised(Alert("last", null, null));
        Assert.Equal("last", DataId(await second.Sent()));
    }

    [Fact(Timeout = Guard)]
    public async Task ADropInTheMiddleOfASendKeepsTheAlert()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Connected();
        bridge.Connection.AlertRaised(Alert("death", null, null));
        await socket.Sending();
        await socket.Close();
        await bridge.Paused();
        Assert.True(socket.Disposed);

        Assert.Equal("death", DataId(await (await bridge.Connected()).Sent()));
    }

    [Fact(Timeout = Guard)]
    public async Task ANewerAlertThatArrivesDuringTheSendIsStillSent()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Connected();
        bridge.Connection.AlertRaised(Alert("food-1", "food"));
        Send first = await socket.Sending();
        bridge.Connection.AlertRaised(Alert("food-2", "food"));
        first.Done.SetResult(true);

        Assert.Equal("food-2", DataId(await socket.Sent()));
    }

    [Fact(Timeout = Guard)]
    public async Task HandingOverReturnsWhileASendNeverFinishes()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Socket();
        socket.Connected.SetResult(true);
        Send hello = await socket.Sending();

        for (int i = 0; i < 1000; i++)
        {
            bridge.Connection.SnapshotTaken(At("x"));
            bridge.Connection.AlertRaised(Alert($"death-{i}", null, null));
        }

        Assert.False(hello.Done.Task.IsCompleted);
        Assert.Single(bridge.Lines, line => line.StartsWith("Too many alerts"));
    }

    [Fact(Timeout = Guard)]
    public async Task ConnectingAndEachSendGetTenSeconds()
    {
        var bridge = new Harness();
        bridge.Start();
        await bridge.Socket();
        bridge.Time.Advance(TenSeconds);
        await bridge.Paused();
        Assert.Equal("Could not connect to the bridge (timed out). Next attempt in 8 seconds.", bridge.Lines[^1]);

        FakeSocket socket = await bridge.Socket();
        socket.Connected.SetResult(true);
        await socket.Sending();
        bridge.Time.Advance(TenSeconds);
        // The read gets a second to say why the send failed.
        await bridge.Time.Started(TimeSpan.FromSeconds(1));
        bridge.Time.Advance(TimeSpan.FromSeconds(1));
        await bridge.Paused();
        Assert.Equal("Lost the connection to the bridge (timed out). Next attempt in 16 seconds.", bridge.Lines[^1]);
        Assert.True(socket.Disposed);
    }

    [Fact(Timeout = Guard)]
    public async Task AReadThatEndsAsCancelledLeadsToAReconnect()
    {
        var bridge = new Harness();
        bridge.Start();
        await (await bridge.Connected()).FailRead(new OperationCanceledException());
        await bridge.Paused();

        await bridge.Connected();
        Assert.Contains("Lost the connection to the bridge (the bridge went silent). Next attempt in 8 seconds.", bridge.Lines);
    }

    [Theory(Timeout = Guard)]
    [InlineData(0.0, new double[] { 4, 8, 16, 30, 30 })]
    [InlineData(1.0, new double[] { 8, 16, 32, 60, 60 })]
    public async Task ThePausesGrowToSixtySeconds(double random, double[] pauses)
    {
        var bridge = new Harness { Random = random };
        bridge.Start();
        foreach (double expected in pauses)
        {
            FakeSocket socket = await bridge.Socket();
            socket.Connected.SetException(new IOException());
            Assert.Equal(expected, await bridge.Paused());
        }
    }

    [Fact(Timeout = Guard)]
    public async Task ThePauseStartsAgainOnlyAfterAConnectionOfSixtySeconds()
    {
        var bridge = new Harness();
        bridge.Start();
        foreach ((double seconds, double pause) in new[] { (0.0, 8.0), (59.0, 16.0), (60.0, 8.0), (0.0, 16.0) })
        {
            FakeSocket socket = await bridge.Connected();
            await bridge.Advance(TimeSpan.FromSeconds(seconds));
            await socket.Close();
            Assert.Equal(pause, await bridge.Paused());
        }
    }

    [Theory(Timeout = Guard)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARefusedTokenPausesForTheLongestTime(bool sendFailsFirst)
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Socket();
        socket.Connected.SetResult(true);
        Send hello = await socket.Sending();
        if (sendFailsFirst) hello.Done.SetException(new WebSocketException());
        else hello.Done.SetResult(true);
        await socket.Close(1008);

        Assert.Equal(60, await bridge.Paused());
        Assert.Equal("The bridge refused the token. Next attempt in 60 seconds.", bridge.Lines[^1]);
        await bridge.Socket();
    }

    [Theory(Timeout = Guard)]
    [InlineData(0.0, 4)]
    [InlineData(0.5, 6)]
    [InlineData(1.0, 8)]
    public async Task ARestartingBridgeIsSaidAndGetsWhatWaitsAfterTheUsualPause(double random, double pause)
    {
        var bridge = new Harness { Random = random };
        bridge.Start();
        FakeSocket socket = await bridge.Connected();
        bridge.Connection.AlertRaised(Alert("food", "food"));
        bridge.Connection.AlertRaised(Alert("bank", "bank"));
        Assert.Equal("food", DataId(await socket.Sent()));
        Assert.Equal("bank", DataId(await socket.Sent()));
        await bridge.Advance(OneMinute);
        await socket.Close(1001);

        Assert.Equal(pause, await bridge.Paused(() =>
        {
            bridge.Connection.AlertRaised(Alert("idle", "idle"));
            bridge.Connection.AlertRaised(Alert("bank-over", "bank", "resolved"));
            bridge.Connection.SnapshotTaken(At("after"));
        }));
        Assert.Equal(
            ["Connected to the bridge.", $"The bridge is restarting. Next attempt in {pause} seconds."],
            bridge.Lines);

        FakeSocket second = await bridge.Socket();
        second.Connected.SetResult(true);
        Assert.Equal("hello", Type(await second.Sent()));
        Assert.Equal("after", Character(await second.Sent()));
        Assert.Equal("food", DataId(await second.Sent()));
        Assert.Equal("idle", DataId(await second.Sent()));
        Assert.Equal("bank-over", DataId(await second.Sent()));
        Assert.Equal("Connected to the bridge.", bridge.Lines[^1]);
    }

    [Fact(Timeout = Guard)]
    public async Task RestartsKeepTheUsualPausesAndTheLimitOnLines()
    {
        var bridge = new Harness();
        bridge.Start();
        foreach (double pause in new double[] { 8, 16, 32 })
        {
            await (await bridge.Connected()).Close(1001);
            Assert.Equal(pause, await bridge.Paused());
        }
        Assert.Equal(
            ["Connected to the bridge.", "The bridge is restarting. Next attempt in 8 seconds."],
            bridge.Lines);

        FakeSocket socket = await bridge.Connected();
        await bridge.Advance(OneMinute);
        await socket.Close(1001);
        Assert.Equal(8, await bridge.Paused());
        Assert.Equal(4, bridge.Lines.Count);
        Assert.Equal("Connected to the bridge.", bridge.Lines[2]);
        Assert.Equal("The bridge is restarting. Next attempt in 8 seconds.", bridge.Lines[3]);
    }

    [Theory(Timeout = Guard)]
    [InlineData(1000, 8, "Lost the connection to the bridge (the bridge closed it). Next attempt in 8 seconds.")]
    [InlineData(1008, 60, "The bridge refused the token. Next attempt in 60 seconds.")]
    [InlineData(1013, 8, "Lost the connection to the bridge (the bridge closed it). Next attempt in 8 seconds.")]
    [InlineData(null, 8, "Lost the connection to the bridge (the bridge closed it). Next attempt in 8 seconds.")]
    public async Task OtherClosesKeepTheirLineAndPause(int? status, double pause, string line)
    {
        var bridge = new Harness();
        bridge.Start();
        await (await bridge.Connected()).Close(status);

        Assert.Equal(pause, await bridge.Paused());
        Assert.Equal(line, bridge.Lines[^1]);
    }

    [Fact(Timeout = Guard)]
    public async Task AnswersStatusGetWithTheNewestSnapshotAndRefusesOtherMethods()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Connected();

        await socket.Receive(Request);
        JsonElement closed = await socket.Sent();
        Assert.Equal("response", Type(closed));
        Assert.Equal("r-1", closed.GetProperty("reply_to").GetString());
        Assert.True(closed.GetProperty("ok").GetBoolean());
        Assert.Equal(JsonValueKind.Null, closed.GetProperty("data").ValueKind);

        bridge.Connection.SnapshotTaken(At("now"));
        await socket.Sent();
        await socket.Receive("""{"v":1,"type":"request","id":"r-2","method":"status.get","params":{"include":[1]}}""");
        Assert.Equal("now", Character(await socket.Sent()));

        await socket.Receive("""{"v":1,"type":"request","id":"r-3","method":"settings.set","params":{}}""");
        JsonElement refused = await socket.Sent();
        Assert.False(refused.GetProperty("ok").GetBoolean());
        Assert.Equal("unknown_method", refused.GetProperty("data").GetProperty("error").GetString());
    }

    [Fact(Timeout = Guard)]
    public async Task ARequestThatComesBeforeHelloIsSentIsAnswered()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Socket();
        socket.Connected.SetResult(true);
        Send hello = await socket.Sending();
        await socket.Receive(Request);
        await socket.Reading();
        hello.Done.SetResult(true);

        Assert.Equal("snapshot", Type(await socket.Sent()));
        Assert.Equal("response", Type(await socket.Sent()));
    }

    [Fact(Timeout = Guard)]
    public async Task ARequestOfAnOldConnectionIsNotAnswered()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Connected();
        bridge.Connection.AlertRaised(Alert("death", null, null));
        await socket.Sending();
        await socket.Receive(Request);
        await socket.Reading();
        await socket.Close();
        await bridge.Paused();

        FakeSocket second = await bridge.Connected();
        Assert.Equal("event", Type(await second.Sent()));
        bridge.Connection.AlertRaised(Alert("next", null, null));
        Assert.Equal("next", DataId(await second.Sent()));
    }

    [Fact(Timeout = Guard)]
    public async Task WhatIsHandedOverJustBeforeTheWaitIsSent()
    {
        var bridge = new Harness();
        bool handed = false;
        bridge.Connection.FoundNothing = () =>
        {
            if (handed) return;
            handed = true;
            bridge.Connection.AlertRaised(Alert("late", null, null));
        };
        bridge.Start();
        FakeSocket socket = await bridge.Connected();

        Assert.Equal("late", DataId(await socket.Sent()));
    }

    [Fact(Timeout = Guard)]
    public async Task TheOldReadHasEndedBeforeTheNextAttempt()
    {
        var bridge = new Harness();
        var steps = new Steps();
        steps.Run(() => _ = bridge.Connection.RunAsync());
        FakeSocket socket = await bridge.Socket();
        socket.HoldReads = true;
        socket.Connected.SetResult(true);
        await steps.Until(() => socket.HasSend);
        await socket.Reading();
        (await socket.Sending()).Done.SetException(new IOException());
        await steps.Until(() => bridge.Time.Running(TimeSpan.FromSeconds(1)));
        bridge.Time.Advance(TimeSpan.FromSeconds(1));
        await steps.Until(() => socket.Disposed);

        Assert.False(bridge.Pausing);

        await socket.FailRead(new ObjectDisposedException("socket"));
        await steps.Until(() => bridge.Pausing);
    }

    [Fact(Timeout = Guard)]
    public async Task IgnoresNonsenseWithOneLineAMinute()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Connected();
        await socket.Receive("{ broken");
        await socket.Receive("""{"v":1,"type":"unknown-thing","id":"x"}""");
        await socket.Receive([1, 2, 3], kind: ReceivedKind.Binary);
        await socket.Reading();
        Assert.Single(bridge.Lines, line => line == "Ignored a message from the bridge.");

        await bridge.Advance(OneMinute);
        await socket.Receive("{ broken");
        await socket.Receive(Request);
        Assert.Equal("response", Type(await socket.Sent()));
        Assert.Equal(2, bridge.Lines.Count(line => line == "Ignored a message from the bridge."));
        Assert.DoesNotContain(bridge.Lines, line => line.Contains("broken") || line.Contains("unknown-thing"));
    }

    [Fact(Timeout = Guard)]
    public async Task DropsRequestsPastSixteen()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Socket();
        socket.Connected.SetResult(true);
        Send hello = await socket.Sending();
        for (int i = 0; i < 20; i++) await socket.Receive(Request);
        await socket.Reading();
        hello.Done.SetResult(true);

        await socket.Sent();   // the snapshot
        for (int i = 0; i < Outbox.MaxRequests; i++) Assert.Equal("response", Type(await socket.Sent()));
        bridge.Connection.AlertRaised(Alert("next", null, null));
        Assert.Equal("event", Type(await socket.Sent()));
        Assert.Single(bridge.Lines, line => line.StartsWith("Too many requests"));
    }

    [Fact(Timeout = Guard)]
    public async Task AMessageOfSixtyFourKilobytesIsReadAndOneByteMoreClosesTheConnection()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Connected();
        byte[] largest = Encoding.UTF8.GetBytes(Request.PadRight(BridgeConnection.MaxMessage));
        await socket.Receive(largest[..100], end: false);
        await socket.Receive(largest[100..]);
        Assert.Equal("response", Type(await socket.Sent()));

        await socket.Receive(largest, end: false);
        await socket.Receive([(byte)' ']);
        await bridge.Paused();
        Assert.True(socket.Disposed);
        Assert.Contains("(a message over 64 KB)", bridge.Lines[^1]);
        await bridge.Socket();
    }

    [Fact(Timeout = Guard)]
    public async Task ABinaryMessageCountsAgainstTheLimit()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Connected();
        for (int i = 0; i < 3; i++) await socket.Receive(new byte[30_000], end: false, ReceivedKind.Binary);

        await bridge.Paused();
        Assert.Contains("(a message over 64 KB)", bridge.Lines[^1]);
    }

    [Fact(Timeout = Guard)]
    public async Task LogsARepeatedFailureOnceInTenMinutes()
    {
        var bridge = new Harness();
        bridge.Start();
        async Task Fail(Action? during = null)
        {
            FakeSocket socket = await bridge.Socket();
            socket.Connected.SetException(new IOException());
            await bridge.Paused(during);
        }

        await Fail();
        // Time moves in the pause, where no connect is waiting for its limit.
        await Fail(() => bridge.Time.Advance(TimeSpan.FromMinutes(10)));
        Assert.Single(bridge.Lines);
        await Fail();
        Assert.Equal(2, bridge.Lines.Count);
    }

    [Fact(Timeout = Guard)]
    public async Task ABridgeThatAcceptsAndDropsDoesNotFillTheLogAndALastingConnectionIsSaid()
    {
        var bridge = new Harness();
        bridge.Start();
        for (int i = 0; i < 3; i++)
        {
            await (await bridge.Connected()).Close();
            await bridge.Paused();
        }
        Assert.Equal(2, bridge.Lines.Count);
        Assert.Equal("Connected to the bridge.", bridge.Lines[0]);
        Assert.StartsWith("Lost the connection", bridge.Lines[1]);

        FakeSocket socket = await bridge.Connected();
        await bridge.Advance(OneMinute);
        foreach (string id in new[] { "one", "two" })
        {
            bridge.Connection.AlertRaised(Alert(id, null, null));
            await socket.Sent();
        }
        Assert.Equal(3, bridge.Lines.Count);
        Assert.Equal("Connected to the bridge.", bridge.Lines[2]);

        await socket.Close();
        await bridge.Paused();
        Assert.StartsWith("Lost the connection", bridge.Lines[3]);
    }

    const string OtherSecret = "another-made-up-token-for-tests";
    static readonly Uri OtherAddress = new("wss://other.example/mod");
    static readonly TimeSpan ThreeSeconds = TimeSpan.FromSeconds(3);

    /// <summary>The address and the token of a socket's hello, and that they were given together.</summary>
    static async Task<FakeSocket> HelloTo(Harness bridge, Uri address, string secret)
    {
        FakeSocket socket = await bridge.Socket();
        socket.Connected.SetResult(true);
        JsonElement hello = await socket.Sent();
        Assert.Equal("hello", Type(hello));
        Assert.True(hello.GetProperty("token").GetString() == secret, "another token");
        Assert.Equal(address, bridge.Opened.Single(opened => opened.Socket == socket).Address);
        return socket;
    }

    public enum Changed { Address, Token, Both }

    static (Uri Address, string Secret) Next(Changed what) => (
        what == Changed.Token ? Harness.Address : OtherAddress,
        what == Changed.Address ? Harness.Secret : OtherSecret);

    static void Change(Harness bridge, Changed what)
    {
        (Uri address, string secret) = Next(what);
        bridge.Connection.Use(address, new Token(secret));
    }

    [Theory(Timeout = Guard)]
    [InlineData(Changed.Address)]
    [InlineData(Changed.Token)]
    [InlineData(Changed.Both)]
    public async Task AChangeWhileConnectingStartsAgainAtOnce(Changed what)
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket old = await bridge.Socket();

        Change(bridge, what);

        (Uri address, string secret) = Next(what);
        await HelloTo(bridge, address, secret);
        Assert.True(old.Disposed);
        Assert.False(old.HasSend);
        Assert.False(bridge.Pausing);
        Assert.Equal("The settings have changed. Connecting to the bridge again.", bridge.Lines[0]);
    }

    [Theory(Timeout = Guard)]
    [InlineData(Changed.Address)]
    [InlineData(Changed.Token)]
    [InlineData(Changed.Both)]
    public async Task AChangeJustAfterTheConnectFinishedSendsNoOldHello(Changed what)
    {
        var bridge = new Harness();
        var steps = new Steps();
        steps.Run(() => _ = bridge.Connection.RunAsync());
        FakeSocket old = await bridge.Socket();
        old.Connected.SetResult(true);
        // The connect has finished, and the connection has not yet gone on to its hello.
        await steps.Posted();

        Change(bridge, what);

        await steps.Until(() => old.HasSend || bridge.Opened.Count == 2);
        Assert.False(old.HasSend);
        Assert.True(old.Disposed);
    }

    [Theory(Timeout = Guard)]
    [InlineData(Changed.Address)]
    [InlineData(Changed.Token)]
    [InlineData(Changed.Both)]
    public async Task AChangeWhileConnectedSendsTheOpenAlertsToTheNewOneAndStartsThePausesAgain(Changed what)
    {
        var bridge = new Harness();
        bridge.Start();
        // Two failures first, so that the pauses have grown.
        foreach (int _ in new[] { 1, 2 })
        {
            (await bridge.Socket()).Connected.SetException(new IOException());
            await bridge.Paused();
        }
        FakeSocket old = await bridge.Connected();
        bridge.Connection.AlertRaised(Alert("food", "food"));
        Assert.Equal("food", DataId(await old.Sent()));
        await bridge.Time.Stopped(TenSeconds);

        Change(bridge, what);

        (Uri address, string secret) = Next(what);
        FakeSocket socket = await HelloTo(bridge, address, secret);
        Assert.True(old.Disposed);
        Assert.False(old.HasSend);
        Assert.Equal("snapshot", Type(await socket.Sent()));
        Assert.Equal("food", DataId(await socket.Sent()));
        await socket.Close();
        Assert.Equal(8, await bridge.Paused());
    }

    [Theory(Timeout = Guard)]
    [InlineData(Changed.Address)]
    [InlineData(Changed.Token)]
    [InlineData(Changed.Both)]
    public async Task AChangeInTheMiddleOfASendKeepsTheAlertAndUsesTheOldTokenNoMore(Changed what)
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket old = await bridge.Connected();
        bridge.Connection.AlertRaised(Alert("death", null, null));
        Send unfinished = await old.Sending();

        Change(bridge, what);

        (Uri address, string secret) = Next(what);
        FakeSocket socket = await HelloTo(bridge, address, secret);
        Assert.True(old.Disposed);
        Assert.True(unfinished.Done.Task.IsFaulted);
        Assert.False(old.HasSend);
        Assert.Equal("snapshot", Type(await socket.Sent()));
        Assert.Equal("death", DataId(await socket.Sent()));
        Assert.Equal(2, bridge.Opened.Count);
    }

    [Fact(Timeout = Guard)]
    public async Task AChangeDuringTheWaitForACloseReasonDoesNotWaitForIt()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket old = await bridge.Connected();
        bridge.Connection.AlertRaised(Alert("death", null, null));
        (await old.Sending()).Done.SetException(new IOException());
        await bridge.Time.Started(TimeSpan.FromSeconds(1));

        Change(bridge, Changed.Both);

        await HelloTo(bridge, OtherAddress, OtherSecret);
        Assert.True(old.Disposed);
        Assert.False(bridge.Pausing);
    }

    [Fact(Timeout = Guard)]
    public async Task AChangeWhilePausingConnectsAtOnceAndTheOldPauseDoesNothing()
    {
        var bridge = new Harness();
        bridge.Start();
        (await bridge.Socket()).Connected.SetException(new IOException());
        (TimeSpan _, TaskCompletionSource<bool> over) = await bridge.Pause();

        Change(bridge, Changed.Both);

        FakeSocket socket = await HelloTo(bridge, OtherAddress, OtherSecret);
        over.SetResult(true);
        Assert.Equal("snapshot", Type(await socket.Sent()));
        bridge.Connection.AlertRaised(Alert("next", null, null));
        Assert.Equal("next", DataId(await socket.Sent()));
        Assert.Equal(2, bridge.Opened.Count);
        await socket.Close();
        Assert.Equal(8, await bridge.Paused());
    }

    [Fact(Timeout = Guard)]
    public async Task TheSameSettingsAgainDoNothing()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Connected();

        bridge.Connection.Use(new Uri("WSS://BRIDGE.EXAMPLE:8790/"), new Token(Harness.Secret));

        bridge.Connection.AlertRaised(Alert("next", null, null));
        Assert.Equal("next", DataId(await socket.Sent()));
        Assert.False(socket.Disposed);
        Assert.Single(bridge.Opened);
    }

    [Fact(Timeout = Guard)]
    public async Task CanBeGivenItsSettingsLater()
    {
        var bridge = new Harness(setUp: false);
        Assert.Equal(new ConnectionState(ConnectionStatus.NotSetUp), bridge.Connection.State);
        bridge.Connection.AlertRaised(Alert("food", "food"));
        bridge.Start();

        bridge.Connection.Use(OtherAddress, new Token(OtherSecret));

        FakeSocket socket = await HelloTo(bridge, OtherAddress, OtherSecret);
        Assert.Equal("snapshot", Type(await socket.Sent()));
        Assert.Equal("food", DataId(await socket.Sent()));
        Assert.Single(bridge.Opened);
    }

    [Fact(Timeout = Guard)]
    public async Task WithoutSettingsAgainTheConnectionEndsUntilTheyAreGiven()
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Connected();

        bridge.Connection.Use(null, null);

        Assert.Equal(new ConnectionState(ConnectionStatus.NotSetUp), bridge.Connection.State);
        bridge.Connection.Use(OtherAddress, new Token(OtherSecret));
        await HelloTo(bridge, OtherAddress, OtherSecret);
        Assert.True(socket.Disposed);
        Assert.Equal(2, bridge.Opened.Count);
    }

    [Fact(Timeout = Guard)]
    public async Task WithoutSettingsNothingIsOpenedWhenTheOldPauseEnds()
    {
        var bridge = new Harness();
        var steps = new Steps();
        steps.Run(() => _ = bridge.Connection.RunAsync());
        FakeSocket socket = await bridge.Socket();
        steps.Run(() => socket.Connected.SetResult(true));
        await steps.Until(() => socket.HasSend);

        bridge.Connection.Use(null, null);
        await steps.Until(() => socket.Disposed);
        bridge.Connection.Use(Harness.Address, new Token(Harness.Secret));
        await steps.Until(() => bridge.Opened.Count == 2);
        bridge.Opened[1].Socket.Connected.SetException(new IOException());
        await steps.Until(() => bridge.Pausing);
        (TimeSpan _, TaskCompletionSource<bool> over) = await bridge.Pause();

        bridge.Connection.Use(null, null);
        over.SetResult(true);
        // Everything the connection can do without waiting is done when the next settings open a socket.
        bridge.Connection.Use(OtherAddress, new Token(OtherSecret));
        await steps.Until(() => bridge.Opened.Count == 3);

        Assert.Equal(OtherAddress, bridge.Opened[2].Address);
    }

    [Theory(Timeout = Guard)]
    [InlineData("ws://bridge.example")]
    [InlineData("wss://bridge.example/?a=1")]
    public async Task AnAddressThatTheSettingsWouldRefuseOpensNothing(string address)
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Connected();

        bridge.Connection.Use(new Uri(address), new Token(OtherSecret));

        Assert.Equal(new ConnectionState(ConnectionStatus.NotSetUp), bridge.Connection.State);
        Assert.Equal("The address for the bridge may not be used. Not connecting.", bridge.Lines[^1]);
        bridge.Connection.Use(OtherAddress, new Token(OtherSecret));
        await HelloTo(bridge, OtherAddress, OtherSecret);
        Assert.True(socket.Disposed);
        Assert.Equal(2, bridge.Opened.Count);
    }

    [Fact(Timeout = Guard)]
    public async Task UseReturnsWhileASendNeverFinishes()
    {
        var bridge = new Harness();
        var steps = new Steps();
        steps.Run(() => _ = bridge.Connection.RunAsync());
        FakeSocket socket = await bridge.Socket();
        steps.Run(() => socket.Connected.SetResult(true));
        await steps.Until(() => socket.HasSend);

        // The connection runs only when the test lets it, so Use cannot have waited for it.
        bridge.Connection.Use(OtherAddress, new Token(OtherSecret));

        Assert.False((await socket.Sending()).Done.Task.IsCompleted);
        Assert.False(socket.Disposed);
        await steps.Until(() => socket.Disposed);
    }

    [Fact(Timeout = Guard)]
    public async Task IsConnectedOnlyAfterThreeSeconds()
    {
        var bridge = new Harness();
        var connecting = new ConnectionState(ConnectionStatus.Connecting);
        Assert.Equal(connecting, bridge.Connection.State);
        bridge.Start();
        FakeSocket socket = await bridge.Socket();
        Assert.Equal(connecting, bridge.Connection.State);
        DateTimeOffset at = bridge.Time.GetUtcNow();
        socket.Connected.SetResult(true);
        await socket.Sent();
        await socket.Sent();

        await bridge.Advance(ThreeSeconds - TimeSpan.FromTicks(1));
        Assert.Equal(connecting, bridge.Connection.State);
        bridge.Time.Advance(TimeSpan.FromTicks(1));
        var connected = new ConnectionState(ConnectionStatus.Connected, Since: at);
        Assert.Equal(connected, bridge.Connection.State);
        Assert.Equal(connected, await Task.Run(() => bridge.Connection.State));

        DateTimeOffset lost = bridge.Time.GetUtcNow();
        await socket.Close();
        (TimeSpan length, TaskCompletionSource<bool> _) = await bridge.Pause();
        Assert.Equal(
            new ConnectionState(ConnectionStatus.NotConnected, Reason: "the bridge closed it", NextAttempt: lost + length),
            bridge.Connection.State);
    }

    [Theory(Timeout = Guard)]
    [InlineData(1008)]
    [InlineData(1001)]
    public async Task ARefusedTokenNeverReadsAsConnectedAndARestartIsSaid(int status)
    {
        var bridge = new Harness();
        bridge.Start();
        FakeSocket socket = await bridge.Connected();
        DateTimeOffset at = bridge.Time.GetUtcNow();
        await socket.Close(status);
        (TimeSpan length, TaskCompletionSource<bool> _) = await bridge.Pause();
        bridge.Time.Advance(ThreeSeconds);

        Assert.Equal(
            status == 1008
                ? new ConnectionState(ConnectionStatus.Refused, NextAttempt: at + length)
                : new ConnectionState(
                    ConnectionStatus.NotConnected, Reason: "the bridge is restarting", NextAttempt: at + length),
            bridge.Connection.State);
    }

    [Fact(Timeout = Guard)]
    public async Task AnOldAttemptThatFailsAfterTheChangeLeavesTheNewStateAndPauses()
    {
        var bridge = new Harness();
        var steps = new Steps();
        steps.Run(() => _ = bridge.Connection.RunAsync());
        FakeSocket old = await bridge.Socket();

        bridge.Connection.Use(OtherAddress, new Token(OtherSecret));
        old.Connected.SetException(new IOException());
        await steps.Until(() => bridge.Opened.Count == 2);

        Assert.Equal(new ConnectionState(ConnectionStatus.Connecting), bridge.Connection.State);
        Assert.False(bridge.Pausing);
        bridge.Opened[1].Socket.Connected.SetException(new IOException());
        await steps.Until(() => bridge.Pausing);
        Assert.Equal(8, await bridge.Paused());
    }

    [Fact(Timeout = Guard)]
    public async Task WithoutSettingsAConnectedStateIsGoneAtOnceAndStaysGone()
    {
        var bridge = new Harness();
        bridge.Start();
        await bridge.Connected();
        await bridge.Advance(ThreeSeconds);
        Assert.Equal(ConnectionStatus.Connected, bridge.Connection.State.Status);

        bridge.Connection.Use(null, null);

        Assert.Equal(new ConnectionState(ConnectionStatus.NotSetUp), bridge.Connection.State);
        bridge.Time.Advance(ThreeSeconds);
        Assert.Equal(new ConnectionState(ConnectionStatus.NotSetUp), bridge.Connection.State);
    }

    [Fact(Timeout = Guard)]
    public async Task WithoutSettingsTheStateOfAPauseIsGone()
    {
        var bridge = new Harness();
        bridge.Start();
        await (await bridge.Connected()).Close();
        await bridge.Pause();
        Assert.Equal(ConnectionStatus.NotConnected, bridge.Connection.State.Status);

        bridge.Connection.Use(null, null);

        Assert.Equal(new ConnectionState(ConnectionStatus.NotSetUp), bridge.Connection.State);
    }

    [Fact(Timeout = Guard)]
    public async Task AnOldHelloThatFinishesAfterTheChangeDoesNotReadAsConnected()
    {
        var bridge = new Harness();
        var steps = new Steps();
        steps.Run(() => _ = bridge.Connection.RunAsync());
        FakeSocket socket = await bridge.Socket();
        steps.Run(() => socket.Connected.SetResult(true));
        await steps.Until(() => socket.HasSend);

        // The send's end waits first in line, so the connection sees it finished when it runs on.
        (await socket.Sending()).Done.SetResult(true);
        await steps.Posted();
        bridge.Connection.Use(null, null);
        await steps.Until(() => socket.Disposed);
        bridge.Time.Advance(ThreeSeconds);

        Assert.Equal(new ConnectionState(ConnectionStatus.NotSetUp), bridge.Connection.State);
    }

    [Fact(Timeout = Guard)]
    public async Task AChangeEndsTheWaitAfterAnUnexpectedError()
    {
        var bridge = new Harness();
        bridge.Start();
        (await bridge.Socket()).Connected.SetException(new IOException());
        (await bridge.Pause()).Over.SetException(new InvalidOperationException());
        // No connection was made, so the only timer of this length is that wait.
        await bridge.Time.Started(Backoff.Lasting);

        Change(bridge, Changed.Both);

        await HelloTo(bridge, OtherAddress, OtherSecret);
    }

    [Fact(Timeout = Guard)]
    public async Task TheSameFailureAfterAChangeIsLoggedAgain()
    {
        var bridge = new Harness();
        bridge.Start();
        (await bridge.Socket()).Connected.SetException(new IOException());
        await bridge.Pause();

        Change(bridge, Changed.Address);
        (await bridge.Socket()).Connected.SetException(new IOException());
        await bridge.Pause();

        Assert.Equal(2, bridge.Lines.Count(line => line.StartsWith("Could not connect")));
    }

    [Fact(Timeout = Guard)]
    public async Task UseDoesNoneOfTheConnectionsWorkOnTheCallersThread()
    {
        var bridge = new Harness(setUp: false);
        int caller = 0;
        bool openedByCaller = false;
        bridge.Opening = () => openedByCaller |= Environment.CurrentManagedThreadId == Volatile.Read(ref caller);

        // On the pool, with no context of the test's that would hold back what runs inside Use. The connection
        // is waiting for its settings when RunAsync returns.
        await Task.Run(() =>
        {
            _ = bridge.Connection.RunAsync();
            Volatile.Write(ref caller, Environment.CurrentManagedThreadId);
            bridge.Connection.Use(OtherAddress, new Token(OtherSecret));
            Volatile.Write(ref caller, 0);
        });

        await bridge.Socket();
        Assert.False(openedByCaller);
    }

    [Fact(Timeout = Guard)]
    public async Task TheReasonIsAnErrorCodeAndNeverAnExceptionsText()
    {
        string secretText = $"{Harness.Address} {Harness.Secret}";
        var bridge = new Harness { NoSocket = new FileNotFoundException(secretText) };
        bridge.Start();
        await bridge.Paused(() => bridge.NoSocket = null);
        Assert.StartsWith("Could not connect to the bridge (FileNotFoundException).", bridge.Lines[0]);

        FakeSocket refused = await bridge.Socket();
        refused.Connected.SetException(new WebSocketException(
            WebSocketError.Faulted, secretText,
            new HttpRequestException(HttpRequestError.ConnectionError, secretText,
                new SocketException((int)SocketError.ConnectionRefused, secretText))));
        await bridge.Paused();
        Assert.Contains("(ConnectionRefused)", bridge.Lines[^1]);

        FakeSocket proxy = await bridge.Socket();
        proxy.HttpStatus = 502;
        proxy.Connected.SetException(new WebSocketException(WebSocketError.NotAWebSocket, secretText));
        await bridge.Paused();
        Assert.Contains("(NotAWebSocket, HTTP 502)", bridge.Lines[^1]);

        FakeSocket socket = await bridge.Connected();
        await socket.FailRead(new InvalidOperationException(secretText));
        await bridge.Paused();
        string state = bridge.Connection.State.ToString();
        Assert.False(
            state.Contains(Harness.Secret) || state.Contains("bridge.example"), "the state holds the token or the address");

        // Not Assert.DoesNotContain: its failure would print the token.
        Assert.False(
            bridge.Lines.Any(line =>
                line.Contains(Harness.Secret) || line.Contains("bridge.example") || line.Contains("8790")),
            "a log line holds the token or the address");
    }
}
