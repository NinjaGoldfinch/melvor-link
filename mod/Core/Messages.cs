using System.Text.Json;

namespace MelvorLink.Core;

/// <summary>A request from the bridge. Its params are not kept: no method takes any.</summary>
public sealed record Request(string Id, string Method);

/// <summary>The messages of contract/examples, each as one line of UTF-8 JSON.</summary>
public static class Messages
{
    public static byte[] Hello(long number, string session, DateTimeOffset sentAt, Token token) => Bytes(new
    {
        V = 1,
        Type = "hello",
        Id = Id(number),
        Session = session,
        SentAt = sentAt,
        Token = token.Reveal(),
    });

    /// <summary>Data is null when no character is open.</summary>
    public static byte[] Snapshot(long number, string session, DateTimeOffset sentAt, Snapshot? data) => Bytes(new
    {
        V = 1,
        Type = "snapshot",
        Id = Id(number),
        Session = session,
        SentAt = sentAt,
        Data = data,
    });

    public static byte[] Event(long number, string session, DateTimeOffset sentAt, AlertEvent data) => Bytes(new
    {
        V = 1,
        Type = "event",
        Id = Id(number),
        Session = session,
        SentAt = sentAt,
        Data = data,
    });

    /// <summary>The answer to status.get.</summary>
    public static byte[] Status(long number, string replyTo, Snapshot? data) => Bytes(new
    {
        V = 1,
        Type = "response",
        Id = Id(number),
        ReplyTo = replyTo,
        Ok = true,
        Data = data,
    });

    public static byte[] UnknownMethod(long number, string replyTo) => Bytes(new
    {
        V = 1,
        Type = "response",
        Id = Id(number),
        ReplyTo = replyTo,
        Ok = false,
        Data = new { Error = "unknown_method" },
    });

    /// <summary>The request in a received text, or null for anything else, which is to be ignored.</summary>
    public static Request? Read(ReadOnlyMemory<byte> text)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out JsonElement v)
                || v.ValueKind != JsonValueKind.Number
                || !v.TryGetInt32(out int version)
                || version != 1
                || Text(root, "type") != "request"
                || Text(root, "id") is not { } id
                || Text(root, "method") is not { } method)
                return null;
            return new Request(id, method);
        }
        catch
        {
            // Untrusted input: GetString, for one, throws on broken UTF-8 and lone surrogates.
            return null;
        }
    }

    static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    static string Id(long number) => $"m-{number}";

    static byte[] Bytes<T>(T message) => JsonSerializer.SerializeToUtf8Bytes(message, Wire.Options);
}
