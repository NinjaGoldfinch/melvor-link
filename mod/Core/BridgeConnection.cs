using System.Net.Sockets;
using System.Net.WebSockets;

namespace MelvorLink.Core;

/// <summary>
/// The connection to the bridge. <see cref="RunAsync"/> owns all sends and keeps one read pending. It never
/// ends, and touches nothing of the game: its log lines wait in <see cref="LogLines"/>.
/// No line holds the address, the token, anything received or an exception's text.
/// Without an address or a token it waits until <see cref="Use"/> gives them.
/// </summary>
public sealed class BridgeConnection(
    Uri? address, Token? token, string session, Func<Uri, ISocket> open, TimeProvider time,
    Func<TimeSpan, Task> pause, Func<double> random, LogLines log) : ISink
{
    public const int MaxMessage = 64 * 1024;
    const int GoingAway = 1001;
    const int PolicyViolation = 1008;

    static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(1);
    // A refused token closes the connection just after hello, so it counts as connected only after this.
    static readonly TimeSpan Steady = TimeSpan.FromSeconds(3);

    readonly Outbox _outbox = new();
    Backoff _backoff = new(random);
    readonly LogLimit _failures = new(time, TimeSpan.FromMinutes(10));
    readonly LogLimit _ignored = new(time, TimeSpan.FromMinutes(1));

    long _number;
    bool _saidConnected;

    // For what both threads use: the target, the state and when hello was sent.
    readonly Lock _lock = new();
    Target _target = Target.For(address, token, log);
    ConnectionState? _state;
    (long Mark, DateTimeOffset At)? _hello;

    /// <summary>
    /// Where to connect, and with what: always together. Replaced as a whole, never changed. A class and not a
    /// record, whose ToString would print the address.
    /// </summary>
    sealed class Target
    {
        // The continuation never runs on the caller's thread, which is the game's.
        readonly TaskCompletionSource _replaced = new(TaskCreationOptions.RunContinuationsAsynchronously);

        Target(Uri? address, Token? token) => (Address, Token) = (address, token);

        public Uri? Address { get; }
        public Token? Token { get; }
        public bool SetUp => Address != null;
        public Task Replaced => _replaced.Task;

        public void Replace() => _replaced.TrySetResult();

        public bool Same(Target other) =>
            Address?.AbsoluteUri == other.Address?.AbsoluteUri && Token?.Reveal() == other.Token?.Reveal();

        /// <summary>Not set up without both, or with an address that the settings file would refuse.</summary>
        public static Target For(Uri? address, Token? token, LogLines log)
        {
            if (address == null || token == null) return new Target(null, null);
            if (SettingsFile.CheckAddress(address.OriginalString) is { } allowed) return new Target(allowed, token);
            log.Add("The address for the bridge may not be used. Not connecting.");
            return new Target(null, null);
        }
    }

    /// <summary>How an attempt ended. Connected is zero when it never connected.</summary>
    sealed record Ending(
        string Reason, bool Refused = false, bool Restarting = false, bool WasConnected = false,
        TimeSpan Connected = default);

    /// <summary>
    /// Called on the connection's task when it has found nothing to send, before it waits. A test hands
    /// something over here, where a wake-up could be lost.
    /// </summary>
    public Action? FoundNothing { get; set; }

    /// <summary>The state now. Any thread may read it.</summary>
    public ConnectionState State
    {
        get
        {
            lock (_lock)
            {
                if (_hello is { } hello && time.GetElapsedTime(hello.Mark) >= Steady)
                    return new ConnectionState(ConnectionStatus.Connected, Since: hello.At);
                return _state ?? Starting(_target);
            }
        }
    }

    /// <summary>
    /// Another address and token, at any time: the present connection ends and the new one is made without a
    /// pause. It does not block. The same as now does nothing; null for either ends the connection.
    /// </summary>
    public void Use(Uri? address, Token? token)
    {
        Target next = Target.For(address, token, log);
        Target old;
        lock (_lock)
        {
            if (_target.Same(next)) return;
            (old, _target) = (_target, next);
            _state = null;
            _hello = null;
        }
        old.Replace();
    }

    static ConnectionState Starting(Target target) =>
        new(target.SetUp ? ConnectionStatus.Connecting : ConnectionStatus.NotSetUp);

    // In one lock with the check, so that an old target's state never lands on the new one's.
    void Show(Target target, ConnectionState? state, (long, DateTimeOffset)? hello = null)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(target, _target)) return;
            _state = state;
            _hello = hello;
        }
    }

    public void SnapshotTaken(Snapshot? snapshot) => _outbox.SnapshotTaken(snapshot);

    public void AlertRaised(AlertEvent alert)
    {
        if (_outbox.AlertRaised(alert)) log.Add("Too many alerts wait to be sent. The oldest are dropped.");
    }

    /// <summary>Start it with Task.Run, so that nothing continues on the game's main thread.</summary>
    public async Task RunAsync()
    {
        Target? previous = null;
        while (true)
        {
            Target target;
            lock (_lock) target = _target;
            if (previous != null && !ReferenceEquals(previous, target)) StartAgain(target);
            previous = target;
            if (!target.SetUp)
            {
                await target.Replaced;
                continue;
            }

            try
            {
                Show(target, null);
                Ending ending = await Attempt(target);
                if (target.Replaced.IsCompleted) continue;
                TimeSpan wait = _backoff.Next(ending.Connected, ending.Refused);
                Report(ending, wait);
                DateTimeOffset next = time.GetUtcNow() + wait;
                Show(target, ending.Refused
                    ? new ConnectionState(ConnectionStatus.Refused, NextAttempt: next)
                    : new ConnectionState(
                        ConnectionStatus.NotConnected,
                        Reason: ending.Restarting ? "the bridge is restarting" : ending.Reason, NextAttempt: next));
                Task over = pause(wait);
                await Task.WhenAny(over, target.Replaced);
                // Awaited when it ended first, so that a failing pause cannot make this spin.
                if (over.IsCompleted) await over;
            }
            catch (Exception e)
            {
                log.Add($"The connection to the bridge failed ({e.GetType().Name}).");
                Show(target, new ConnectionState(
                    ConnectionStatus.NotConnected, Reason: Reason(e), NextAttempt: time.GetUtcNow() + Backoff.Lasting));
                using var stop = new CancellationTokenSource();
                await Task.WhenAny(Task.Delay(Backoff.Lasting, time, stop.Token), target.Replaced);
                stop.Cancel();
            }
        }
    }

    // New settings are a new start: the pauses, and what was already logged.
    void StartAgain(Target target)
    {
        _backoff = new Backoff(random);
        _failures.Clear();
        _saidConnected = false;
        if (target.SetUp) log.Add("The settings have changed. Connecting to the bridge again.");
    }

    async Task<Ending> Attempt(Target target)
    {
        ISocket? socket = null;
        Task<Ending>? read = null;
        long? since = null;
        bool lasted = false;
        bool heldBack = false;
        using var done = new CancellationTokenSource();
        // What an attempt gives when its target is replaced. Nobody reads it.
        Ending ending = new("replaced");
        try
        {
            socket = open(target.Address!);
            Task connect = Limited(socket.ConnectAsync, done.Token);
            await Task.WhenAny(connect, target.Replaced);
            if (target.Replaced.IsCompleted)
            {
                done.Cancel();
                await Task.WhenAny(connect);
                _ = connect.Exception;
            }
            else
            {
                await connect;
                since = time.GetTimestamp();
                _outbox.Begin();
                ISocket connected = socket;
                read = Task.Run(() => Read(connected));
                Task mark = Task.Delay(Backoff.Lasting, time, done.Token);
                if (_failures.Allow("connected")) SayConnected();
                else heldBack = true;

                byte[] message = Messages.Hello(++_number, session, time.GetLocalNow(), target.Token!);
                bool hello = true;
                Outbox.Item? item = null;
                // Checked before every send, so that the old token is not sent once it has been replaced.
                while (!target.Replaced.IsCompleted)
                {
                    Task send = Limited(limit => connected.SendAsync(message, limit), done.Token);
                    await Task.WhenAny(send, read, target.Replaced);
                    if (!send.IsCompleted)
                    {
                        // The connection ends under the send, which counts as unfinished.
                        done.Cancel();
                        connected.Dispose();
                        await Task.WhenAny(send);
                        _ = send.Exception;
                        if (!target.Replaced.IsCompleted) ending = await read;
                        break;
                    }
                    if (!send.IsCompletedSuccessfully)
                    {
                        // The read may still say why, as with a refused token.
                        await Task.WhenAny(read, Task.Delay(CloseWait, time, done.Token), target.Replaced);
                        if (read.IsCompleted) ending = await read;
                        else ending = new Ending(Reason(send.Exception?.InnerException));
                        _ = send.Exception;
                        break;
                    }
                    if (item is Outbox.AlertItem sent) _outbox.Sent(sent.Alert);
                    if (hello && !read.IsCompleted) Show(target, null, (time.GetTimestamp(), time.GetUtcNow()));
                    hello = false;

                    while (true)
                    {
                        if (!lasted && mark.IsCompleted)
                        {
                            lasted = true;
                            Lasted(heldBack);
                        }
                        // Taken before looking: what is handed over after the look then ends the wait.
                        Task work = _outbox.Work();
                        bool ended = read.IsCompleted || target.Replaced.IsCompleted;
                        item = ended ? null : _outbox.Next();
                        if (item != null || ended) break;
                        FoundNothing?.Invoke();
                        await (lasted
                            ? Task.WhenAny(work, read, target.Replaced)
                            : Task.WhenAny(work, read, mark, target.Replaced));
                    }
                    if (item == null)
                    {
                        if (!target.Replaced.IsCompleted) ending = await read;
                        break;
                    }
                    message = Encode(item);
                }
            }
        }
        catch (Exception e)
        {
            // An OperationCanceledException is an error like any other here, never a wish to stop.
            string reason = Reason(e);
            if (since == null && socket is { HttpStatus: not 0 }) reason += $", HTTP {socket.HttpStatus}";
            ending = new Ending(reason);
        }

        if (since is { } start)
        {
            ending = ending with { WasConnected = true, Connected = time.GetElapsedTime(start) };
            if (!lasted && ending.Connected >= Backoff.Lasting && !target.Replaced.IsCompleted) Lasted(heldBack);
        }
        done.Cancel();
        try { socket?.Dispose(); }
        catch (Exception e) { log.Add($"Could not close the connection to the bridge ({e.GetType().Name})."); }
        if (read != null) await read;
        return ending;
    }

    // Stop gives the act up early, as when its target is replaced.
    async Task Limited(Func<CancellationToken, Task> act, CancellationToken stop)
    {
        using var limit = new CancellationTokenSource(Limit, time);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, stop);
        try
        {
            await act(either.Token).WaitAsync(either.Token);
        }
        catch (Exception) when (limit.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    /// <summary>Reads until the connection ends, and says why. It never throws.</summary>
    async Task<Ending> Read(ISocket socket)
    {
        try
        {
            byte[] buffer = new byte[MaxMessage + 1];
            int length = 0;
            bool binary = false;
            while (true)
            {
                // A binary message is only counted: its bytes are written over.
                Received got = await socket.ReceiveAsync(buffer.AsMemory(binary ? 0 : length));
                if (got.Kind == ReceivedKind.Close)
                    return new Ending(
                        "the bridge closed it",
                        Refused: got.CloseStatus == PolicyViolation,
                        Restarting: got.CloseStatus == GoingAway);
                binary = got.Kind == ReceivedKind.Binary;
                length += got.Count;
                if (length > MaxMessage) return new Ending("a message over 64 KB");
                if (!got.EndOfMessage) continue;

                Request? request = binary ? null : Messages.Read(buffer.AsMemory(0, length));
                length = 0;
                binary = false;
                if (request == null)
                {
                    if (_ignored.Allow("ignored")) log.Add("Ignored a message from the bridge.");
                }
                else if (!_outbox.Requested(request) && _ignored.Allow("dropped"))
                {
                    log.Add("Too many requests from the bridge. Some are dropped.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // What the keep-alive timeout looks like.
            return new Ending("the bridge went silent");
        }
        catch (Exception e)
        {
            return new Ending(Reason(e));
        }
    }

    byte[] Encode(Outbox.Item item) => item switch
    {
        Outbox.SnapshotItem s => Messages.Snapshot(++_number, session, time.GetLocalNow(), s.Snapshot),
        Outbox.AlertItem a => Messages.Event(++_number, session, time.GetLocalNow(), a.Alert),
        Outbox.AnswerItem { Request.Method: "status.get" } a => Messages.Status(++_number, a.Request.Id, a.Snapshot),
        Outbox.AnswerItem a => Messages.UnknownMethod(++_number, a.Request.Id),
        _ => throw new InvalidOperationException(),
    };

    void SayConnected()
    {
        log.Add("Connected to the bridge.");
        _saidConnected = true;
    }

    // A connection that has lasted: what fails from now on is news again.
    void Lasted(bool heldBack)
    {
        _failures.Clear();
        if (!heldBack) return;
        _failures.Allow("connected");
        SayConnected();
    }

    void Report(Ending ending, TimeSpan wait)
    {
        string next = $"Next attempt in {Math.Round(wait.TotalSeconds)} seconds.";
        (string key, string line) = ending switch
        {
            { Refused: true } => ("refused", $"The bridge refused the token. {next}"),
            { Restarting: true } => ("restarting", $"The bridge is restarting. {next}"),
            { WasConnected: true } =>
                ("lost " + ending.Reason, $"Lost the connection to the bridge ({ending.Reason}). {next}"),
            _ => ("failed " + ending.Reason, $"Could not connect to the bridge ({ending.Reason}). {next}"),
        };
        // After a line that says it is connected, the loss is always written.
        if (!_failures.Allow(key) && !(ending.WasConnected && _saidConnected)) return;
        log.Add(line);
        _saidConnected = false;
    }

    /// <summary>
    /// The innermost error code, or else the innermost type's name. Never an exception's text, which .NET
    /// fills with the host and port.
    /// </summary>
    static string Reason(Exception? error)
    {
        if (error is null) return "unknown";
        if (error is TimeoutException) return "timed out";
        string? code = null;
        Exception innermost = error;
        for (Exception? e = error; e != null; e = e.InnerException)
        {
            innermost = e;
            code = e switch
            {
                SocketException s => Enum.GetName(s.SocketErrorCode) ?? code,
                HttpRequestException { HttpRequestError: not HttpRequestError.Unknown } h =>
                    Enum.GetName(h.HttpRequestError) ?? code,
                WebSocketException w => Enum.GetName(w.WebSocketErrorCode) ?? code,
                _ => code,
            };
        }
        return code ?? innermost.GetType().Name;
    }
}
