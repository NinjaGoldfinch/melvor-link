using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

/// <summary>A clock and timers that move only when a test moves them.</summary>
sealed class ManualTime : TimeProvider
{
    readonly Lock _lock = new();
    readonly List<Timer> _timers = [];
    readonly Channel<TimeSpan> _started = Channel.CreateUnbounded<TimeSpan>();
    TaskCompletionSource<bool> _stopped = Make.Source<bool>();
    DateTimeOffset _now = new(2026, 12, 28, 17, 0, 0, TimeSpan.Zero);

    public override TimeZoneInfo LocalTimeZone { get; } =
        TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(13), "test", "test");

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => GetUtcNow().Ticks;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock) return _now;
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>Completes once a timer of this length has been started.</summary>
    public async Task Started(TimeSpan length)
    {
        while (await _started.Reader.ReadAsync() != length) { }
    }

    /// <summary>
    /// Completes once no timer of this length runs. A send that the test has just finished still has its
    /// limit until the connection has seen it finish.
    /// </summary>
    public async Task Stopped(TimeSpan length)
    {
        while (true)
        {
            Task changed;
            lock (_lock)
            {
                if (_timers.All(t => t.Length != length)) return;
                changed = _stopped.Task;
            }
            await changed;
        }
    }

    public bool Running(TimeSpan length)
    {
        lock (_lock) return _timers.Any(t => t.Length == length);
    }

    public void Advance(TimeSpan by)
    {
        List<Timer> due;
        lock (_lock)
        {
            _now += by;
            due = _timers.Where(t => t.Due <= _now).ToList();
            foreach (Timer timer in due) _timers.Remove(timer);
        }
        foreach (Timer timer in due) timer.Fire();
    }

    sealed class Timer(ManualTime time, Action fire) : ITimer
    {
        public DateTimeOffset Due { get; private set; }
        public TimeSpan Length { get; private set; }

        public void Fire() => fire();

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (time._lock)
            {
                time._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = time._now + dueTime;
                Length = dueTime;
                time._timers.Add(this);
            }
            time._started.Writer.TryWrite(dueTime);
            return true;
        }

        public void Dispose()
        {
            TaskCompletionSource<bool> stopped;
            lock (time._lock)
            {
                time._timers.Remove(this);
                stopped = time._stopped;
                time._stopped = Make.Source<bool>();
            }
            stopped.TrySetResult(true);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

static class Make
{
    public static TaskCompletionSource<T> Source<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// Holds back what the code under test would continue with, until the test runs it one step at a time. When a
/// step returns, everything it could do without waiting has been done.
/// </summary>
sealed class Steps : SynchronizationContext
{
    readonly Channel<Action> _waiting = Channel.CreateUnbounded<Action>();

    public override void Post(SendOrPostCallback callback, object? state) =>
        _waiting.Writer.TryWrite(() => callback(state));

    public void Run(Action step)
    {
        SynchronizationContext? before = Current;
        SetSynchronizationContext(this);
        try { step(); }
        finally { SetSynchronizationContext(before); }
    }

    /// <summary>Completes once a step waits to be run.</summary>
    public async Task Posted() => await _waiting.Reader.WaitToReadAsync();

    public async Task Until(Func<bool> done)
    {
        while (!done()) Run(await _waiting.Reader.ReadAsync());
    }
}

sealed record Send(byte[] Bytes, TaskCompletionSource<bool> Done)
{
    public JsonElement Json
    {
        get
        {
            using JsonDocument document = JsonDocument.Parse(Bytes);
            return document.RootElement.Clone();
        }
    }
}

sealed record Read(Memory<byte> Buffer, TaskCompletionSource<Received> Done);

/// <summary>Every connect, send and receive is a task that the test completes.</summary>
sealed class FakeSocket : ISocket
{
    readonly Lock _lock = new();
    readonly List<Action> _abort = [];
    readonly Channel<Send> _sends = Channel.CreateUnbounded<Send>();
    readonly Channel<Read> _reads = Channel.CreateUnbounded<Read>();

    public TaskCompletionSource<bool> Connecting { get; } = Make.Source<bool>();
    public TaskCompletionSource<bool> Connected { get; } = Make.Source<bool>();
    public bool Disposed { get; private set; }
    /// <summary>Dispose then leaves reads pending, for the test to end.</summary>
    public bool HoldReads { get; set; }
    public bool HasSend => _sends.Reader.TryPeek(out _);
    public int HttpStatus { get; set; }

    public Task ConnectAsync(CancellationToken limit)
    {
        Pending(Connected);
        Connecting.TrySetResult(true);
        return Connected.Task;
    }

    public Task SendAsync(ReadOnlyMemory<byte> text, CancellationToken limit)
    {
        var send = new Send(text.ToArray(), Make.Source<bool>());
        Pending(send.Done);
        _sends.Writer.TryWrite(send);
        return send.Done.Task;
    }

    public Task<Received> ReceiveAsync(Memory<byte> buffer)
    {
        var read = new Read(buffer, Make.Source<Received>());
        if (!HoldReads) Pending(read.Done);
        _reads.Writer.TryWrite(read);
        return read.Done.Task;
    }

    void Pending<T>(TaskCompletionSource<T> source)
    {
        lock (_lock)
        {
            if (Disposed) source.TrySetException(new ObjectDisposedException("socket"));
            else _abort.Add(() => source.TrySetException(new ObjectDisposedException("socket")));
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            Disposed = true;
            foreach (Action abort in _abort) abort();
        }
    }

    /// <summary>The next send, still unfinished.</summary>
    public async Task<Send> Sending() => await _sends.Reader.ReadAsync();

    /// <summary>The next message, sent successfully.</summary>
    public async Task<JsonElement> Sent()
    {
        Send send = await Sending();
        send.Done.SetResult(true);
        return send.Json;
    }

    /// <summary>Waits until a read is pending, so that all received before it has been dealt with.</summary>
    public async Task Reading() => await _reads.Reader.WaitToReadAsync();

    public Task Receive(string text) => Receive(Encoding.UTF8.GetBytes(text));

    public async Task Receive(byte[] bytes, bool end = true, ReceivedKind kind = ReceivedKind.Text)
    {
        Read read = await _reads.Reader.ReadAsync();
        Assert.True(bytes.Length <= read.Buffer.Length, "the fake's message does not fit the buffer");
        bytes.CopyTo(read.Buffer);
        read.Done.SetResult(new Received(bytes.Length, end, kind));
    }

    public async Task Close(int? status = 1000)
    {
        Read read = await _reads.Reader.ReadAsync();
        read.Done.SetResult(new Received(0, true, ReceivedKind.Close, status));
    }

    public async Task FailRead(Exception error)
    {
        Read read = await _reads.Reader.ReadAsync();
        read.Done.SetException(error);
    }
}

/// <summary>A connection with a fake socket, made-up time and pauses that the test ends.</summary>
sealed class Harness
{
    public const string Secret = "made-up-token-for-tests";
    public static readonly Uri Address = new("wss://bridge.example:8790/");

    readonly Channel<FakeSocket> _sockets = Channel.CreateUnbounded<FakeSocket>();
    readonly Channel<(TimeSpan, TaskCompletionSource<bool>)> _pauses =
        Channel.CreateUnbounded<(TimeSpan, TaskCompletionSource<bool>)>();
    readonly LogLines _log = new();
    readonly List<string> _lines = [];
    readonly List<(Uri Address, FakeSocket Socket)> _opened = [];

    public ManualTime Time { get; } = new();
    public BridgeConnection Connection { get; }
    public double Random { get; set; } = 1;
    /// <summary>Thrown instead of making a socket.</summary>
    public Exception? NoSocket { get; set; }

    /// <summary>Called as a socket is made, on the thread that makes it.</summary>
    public Action? Opening { get; set; }

    /// <summary>Every socket that was opened, with the address it was opened for.</summary>
    public IReadOnlyList<(Uri Address, FakeSocket Socket)> Opened
    {
        get
        {
            lock (_opened) return _opened.ToList();
        }
    }

    /// <summary>A pause that was asked for and not yet taken.</summary>
    public async Task<(TimeSpan Length, TaskCompletionSource<bool> Over)> Pause() => await _pauses.Reader.ReadAsync();

    public Harness(bool setUp = true)
    {
        Connection = new BridgeConnection(
            setUp ? Address : null, setUp ? new Token(Secret) : null, "a1b2",
            to =>
            {
                Opening?.Invoke();
                if (NoSocket is { } error) throw error;
                var socket = new FakeSocket();
                lock (_opened) _opened.Add((to, socket));
                _sockets.Writer.TryWrite(socket);
                return socket;
            },
            Time,
            pause =>
            {
                TaskCompletionSource<bool> over = Make.Source<bool>();
                _pauses.Writer.TryWrite((pause, over));
                return over.Task;
            },
            () => Random,
            _log);
    }

    public void Start() => _ = Task.Run(Connection.RunAsync);

    /// <summary>Whether a pause has been asked for that no test has taken.</summary>
    public bool Pausing => _pauses.Reader.TryPeek(out _);

    public async Task<FakeSocket> Socket()
    {
        FakeSocket socket = await _sockets.Reader.ReadAsync();
        await socket.Connecting.Task;
        return socket;
    }

    /// <summary>The next socket, connected, with its hello and first snapshot sent.</summary>
    public async Task<FakeSocket> Connected()
    {
        FakeSocket socket = await Socket();
        socket.Connected.SetResult(true);
        Assert.Equal("hello", (await socket.Sent()).GetProperty("type").GetString());
        Assert.Equal("snapshot", (await socket.Sent()).GetProperty("type").GetString());
        return socket;
    }

    /// <summary>Waits for the next pause, ends it and gives its length in seconds.</summary>
    public async Task<double> Paused(Action? during = null)
    {
        (TimeSpan length, TaskCompletionSource<bool> over) = await _pauses.Reader.ReadAsync();
        during?.Invoke();
        over.SetResult(true);
        return length.TotalSeconds;
    }

    /// <summary>Moves time on, once the connection has finished with what was sent.</summary>
    public async Task Advance(TimeSpan by)
    {
        await Time.Stopped(TimeSpan.FromSeconds(10));
        Time.Advance(by);
    }

    /// <summary>Every log line so far.</summary>
    public IReadOnlyList<string> Lines
    {
        get
        {
            while (_log.TryTake(out string line)) _lines.Add(line);
            return _lines.ToList();
        }
    }
}
