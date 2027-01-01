namespace MelvorLink.Core;

public enum ConnectionStatus { NotSetUp, Connecting, Connected, Refused, NotConnected }

/// <summary>
/// The connection to the bridge, as it may be shown. Since is set when connected, NextAttempt after a failure,
/// and Reason when not connected, in the log's words. It holds no address and no token.
/// </summary>
public sealed record ConnectionState(
    ConnectionStatus Status, DateTimeOffset? Since = null, string? Reason = null, DateTimeOffset? NextAttempt = null);
