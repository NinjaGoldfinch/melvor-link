using System.Net.Sockets;
using System.Net.WebSockets;

namespace MelvorLink.Core;

/// <summary>
/// The connection to the bridge. <see cref="RunAsync"/> owns all sends and keeps one read pending. It never
/// ends, and touches nothing of the game: its log lines wait in <see cref="LogLines"/>.
/// No line holds the address, the token, anything received or an exception's text.
/// </summary>
public sealed class BridgeConnection(
    Uri address, Token token, string session, Func<Uri, ISocket> open, TimeProvider time,
    Func<TimeSpan, Task> pause, Func<double> random, LogLines log) : ISink
{
    public const int MaxMessage = 64 * 1024;
    const int GoingAway = 1001;
    const int PolicyViolation = 1008;

    static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);
    static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(1);

    readonly Outbox _outbox = new();
    readonly Backoff _backoff = new(random);
    readonly LogLimit _failures = new(time, TimeSpan.FromMinutes(10));
    readonly LogLimit _ignored = new(time, TimeSpan.FromMinutes(1));

    long _number;
    bool _saidConnected;

    /// <summary>How an attempt ended. Connected is zero when it never connected.</summary>
    sealed record Ending(
        string Reason, bool Refused = false, bool Restarting = false, bool WasConnected = false,
        TimeSpan Connected = default);

    /// <summary>
    /// Called on the connection's task when it has found nothing to send, before it waits. A test hands
    /// something over here, where a wake-up could be lost.
    /// </summary>
    public Action? FoundNothing { get; set; }

    public void SnapshotTaken(Snapshot? snapshot) => _outbox.SnapshotTaken(snapshot);

    public void AlertRaised(AlertEvent alert)
    {
        if (_outbox.AlertRaised(alert)) log.Add("Too many alerts wait to be sent. The oldest are dropped.");
    }

    /// <summary>Start it with Task.Run, so that nothing continues on the game's main thread.</summary>
    public async Task RunAsync()
    {
        while (true)
        {
            try
            {
                Ending ending = await Attempt();
                TimeSpan wait = _backoff.Next(ending.Connected, ending.Refused);
                Report(ending, wait);
                await pause(wait);
            }
            catch (Exception e)
            {
                log.Add($"The connection to the bridge failed ({e.GetType().Name}).");
                await Task.Delay(Backoff.Lasting, time);
            }
        }
    }

    async Task<Ending> Attempt()
    {
        ISocket? socket = null;
        Task<Ending>? read = null;
        long? since = null;
        bool lasted = false;
        bool heldBack = false;
        using var done = new CancellationTokenSource();
        Ending ending;
        try
        {
            socket = open(address);
            await Limited(socket.ConnectAsync);
            since = time.GetTimestamp();
            _outbox.Begin();
            ISocket connected = socket;
            read = Task.Run(() => Read(connected));
            Task mark = Task.Delay(Backoff.Lasting, time, done.Token);
            if (_failures.Allow("connected")) SayConnected();
            else heldBack = true;

            byte[] message = Messages.Hello(++_number, session, time.GetLocalNow(), token);
            Outbox.Item? item = null;
            while (true)
            {
                Task send = Limited(limit => connected.SendAsync(message, limit));
                await Task.WhenAny(send, read);
                if (!send.IsCompleted)
                {
                    // The connection ended under the send, which counts as unfinished.
                    connected.Dispose();
                    await Task.WhenAny(send);
                    _ = send.Exception;
                    ending = await read;
                    break;
                }
                if (!send.IsCompletedSuccessfully)
                {
                    // The read may still say why, as with a refused token.
                    await Task.WhenAny(read, Task.Delay(CloseWait, time, done.Token));
                    if (read.IsCompleted) ending = await read;
                    else ending = new Ending(Reason(send.Exception?.InnerException));
                    _ = send.Exception;
                    break;
                }
                if (item is Outbox.AlertItem sent) _outbox.Sent(sent.Alert);

                while (true)
                {
                    if (!lasted && mark.IsCompleted)
                    {
                        lasted = true;
                        Lasted(heldBack);
                    }
                    // Taken before looking: what is handed over after the look then ends the wait.
                    Task work = _outbox.Work();
                    item = read.IsCompleted ? null : _outbox.Next();
                    if (item != null || read.IsCompleted) break;
                    FoundNothing?.Invoke();
                    await (lasted ? Task.WhenAny(work, read) : Task.WhenAny(work, read, mark));
                }
                if (item == null)
                {
                    ending = await read;
                    break;
                }
                message = Encode(item);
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
            if (!lasted && ending.Connected >= Backoff.Lasting) Lasted(heldBack);
        }
        done.Cancel();
        try { socket?.Dispose(); }
        catch (Exception e) { log.Add($"Could not close the connection to the bridge ({e.GetType().Name})."); }
        if (read != null) await read;
        return ending;
    }

    async Task Limited(Func<CancellationToken, Task> act)
    {
        using var limit = new CancellationTokenSource(Limit, time);
        try
        {
            await act(limit.Token).WaitAsync(limit.Token);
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
