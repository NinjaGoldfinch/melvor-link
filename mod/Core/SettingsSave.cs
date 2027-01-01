using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MelvorLink.Core;

/// <summary>
/// What the player changed; null means unchanged. A class and not a record, because a record's ToString would
/// print the address.
/// </summary>
public sealed class SettingsChange
{
    public string? Address { get; init; }
    public Token? Token { get; init; }
    public AlertGroup? Off { get; init; }
    public int? SupplyOpenMinutes { get; init; }
    public int? IdleSeconds { get; init; }
    public int? FarmingSeconds { get; init; }
    public int? WineOpenHours { get; init; }
    public int? RanchingMinutes { get; init; }
    public int? BankOpenFree { get; init; }
}

/// <summary>
/// The settings now in force, or why nothing was saved: one line for the window, with no token and no address.
/// </summary>
public sealed class SaveResult
{
    public LoadedSettings? Saved { get; private init; }
    public string? Reason { get; private init; }

    internal static SaveResult Done(LoadedSettings saved) => new() { Saved = saved };
    internal static SaveResult Refused(string reason) => new() { Reason = reason };
}

// Writing the file. A save may run off the game's thread. A second save of the same file while one runs is
// refused, and never waits.
public static partial class SettingsFile
{
    const string ExampleToken = "example-token-not-real";

    static readonly ConcurrentDictionary<string, bool> Saving =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    // Each opening limit a save may change, its resolving one and that one's default.
    static readonly (string Open, string Resolve, Func<AlertSettings, int> Default)[] Limits =
    [
        ("supply_open_minutes", "supply_resolve_minutes", s => (int)s.SupplyResolveTime.TotalMinutes),
        ("wine_open_hours", "wine_resolve_hours", s => (int)s.WineResolveTime.TotalHours),
        ("bank_open_free", "bank_resolve_free", s => s.BankResolveFree),
    ];

    /// <summary>Saves to the file in the user's application data folder.</summary>
    public static SaveResult Save(SettingsChange change) => SaveTo(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        change);

    public static SaveResult SaveTo(string applicationData, SettingsChange change) =>
        Path.IsPathFullyQualified(applicationData)
            ? SaveFile(Path.Combine(applicationData, "MelvorLink", "settings.json"), change)
            : SaveResult.Refused("There is no application data folder. Nothing was saved.");

    /// <summary>
    /// Changes only the keys of the change and keeps all others. The write and the move are given by a test
    /// that makes them fail.
    /// </summary>
    public static SaveResult SaveFile(
        string path, SettingsChange change, Action<string, string>? move = null,
        Action<FileStream, byte[]>? write = null)
    {
        try
        {
            var numbers = new List<(Number Number, int Value)>();
            if (Check(change, numbers, out string? address, out string? token) is { } wrong)
                return SaveResult.Refused(wrong);

            string full = Path.GetFullPath(path);
            if (!Saving.TryAdd(full, true)) return SaveResult.Refused("A save is already running.");
            try
            {
                return Change(full, change.Off, numbers, address, token, move ?? Move, write ?? Write);
            }
            finally
            {
                Saving.TryRemove(full, out _);
            }
        }
        catch (Exception e)
        {
            return SaveResult.Refused($"The settings file could not be written ({e.GetType().Name}). Nothing was saved.");
        }
    }

    // What is wrong with the change, before the file is touched.
    static string? Check(
        SettingsChange change, List<(Number, int)> numbers, out string? address, out string? token)
    {
        address = change.Address?.Trim();
        token = change.Token?.Reveal().Trim();
        if (address != null && CheckAddress(address) == null)
            return "The address must be wss://, or ws:// to this computer only.";
        if (token != null)
        {
            if (!token.All(c => char.IsAsciiLetterOrDigit(c) || "-._~+/=".Contains(c)))
                return "The token may hold only letters, digits and -._~+/=.";
            // Before the length, as in the bridge: this one is short too, and this says more.
            if (token == ExampleToken) return "This is the made-up token of the examples. Use your own.";
            if (token.Length is < 32 or > 1024) return "The token must be 32 to 1024 characters long.";
        }
        if (change.Off is { } off && (off & ~AlertGroups.All) != 0)
            return "An unknown group of alerts cannot be switched off.";

        foreach ((string key, int? given) in ((string, int?)[])
        [
            ("supply_open_minutes", change.SupplyOpenMinutes),
            ("idle_seconds", change.IdleSeconds),
            ("farming_seconds", change.FarmingSeconds),
            ("wine_open_hours", change.WineOpenHours),
            ("ranching_minutes", change.RanchingMinutes),
            ("bank_open_free", change.BankOpenFree),
        ])
        {
            if (given is not { } value) continue;
            Number number = Numbers.First(n => n.Key == key);
            if (value < number.Min || value > number.Max)
                return $"{key} must be a whole number from {number.Min} to {number.Max}.";
            numbers.Add((number, value));
        }
        return null;
    }

    static SaveResult Change(
        string path, AlertGroup? off, List<(Number Number, int Value)> numbers, string? address, string? token,
        Action<string, string> move, Action<FileStream, byte[]> write)
    {
        // A move over a link would replace the link, and leave the old token where nothing reads it.
        if (new FileInfo(path).LinkTarget != null)
            return SaveResult.Refused("The settings file is a link. Nothing was saved.");

        if (ReadOld(path, out string text) is { } unreadable) return SaveResult.Refused(unreadable);
        JsonObject root = JsonNode.Parse(text)!.AsObject();

        if (address != null) root["address"] = address;
        if (token != null) root["token"] = token;
        if (off != null || numbers.Count > 0)
        {
            if (!root.ContainsKey("alerts")) root["alerts"] = new JsonObject();
            if (root["alerts"] is not JsonObject alerts)
                return SaveResult.Refused("alerts in the settings file is not an object. Nothing was saved.");
            if (off is { } groups)
            {
                alerts["off"] = new JsonArray(AlertGroups.Table
                    .Where(entry => (groups & entry.Group) != 0)
                    .Select(entry => (JsonNode?)JsonValue.Create(entry.Name))
                    .ToArray());
            }
            foreach ((Number number, int value) in numbers)
            {
                alerts[number.Key] = value;
                if (Raise(alerts, number.Key, value) is { } noRoom) return SaveResult.Refused(noRoom);
            }
        }

        var buffer = new ArrayBufferWriter<byte>();
        // The relaxed encoder keeps a + in a token readable.
        using (var writer = new Utf8JsonWriter(
            buffer, new JsonWriterOptions { Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            root.WriteTo(writer);
        byte[] bytes = buffer.WrittenSpan.ToArray();
        if (bytes.Length > MaxBytes)
            return SaveResult.Refused("The settings file would be over 64 KB. Nothing was saved.");

        // Read as a reader would before it goes in place, so that a mistake here never reaches the file.
        LoadedSettings saved = Parse(bytes);
        bool inForce = (off == null || saved.Alerts.Off == off)
            && numbers.All(n => n.Number.Set(saved.Alerts, n.Value) == saved.Alerts)
            && Holds(bytes, "address", address)
            && Holds(bytes, "token", token);
        if (!inForce) return SaveResult.Refused("The new settings would not be used. Nothing was saved.");

        Replace(path, bytes, move, write);
        return SaveResult.Done(saved);
    }

    // Whether the new bytes hold this text. The writer changes half a surrogate pair without saying so.
    static bool Holds(byte[] bytes, string key, string? value)
    {
        if (value == null) return true;
        using JsonDocument written = JsonDocument.Parse(bytes);
        return written.RootElement.GetProperty(key).GetString() == value;
    }

    // The old text, "{}" when there is nothing to lose, or why it must not be overwritten.
    static string? ReadOld(string path, out string text)
    {
        text = "{}";
        byte[] bytes = new byte[MaxBytes + 1];
        int length;
        try
        {
            using FileStream file = File.OpenRead(path);
            length = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception e)
        {
            return $"The settings file could not be read ({e.GetType().Name}). Nothing was saved.";
        }
        if (length > MaxBytes) return "The settings file is over 64 KB. Nothing was saved.";

        try
        {
            string old = Decode(bytes.AsSpan(0, length));
            if (string.IsNullOrWhiteSpace(old)) return null;
            using (JsonDocument document = JsonDocument.Parse(old))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return "The settings file must hold one JSON object. Nothing was saved.";
            }
            try
            {
                using JsonDocument strict = JsonDocument.Parse(
                    old, new JsonDocumentOptions { AllowDuplicateProperties = false });
            }
            catch (JsonException)
            {
                // Its message quotes the key.
                return "The settings file has a key twice. Nothing was saved.";
            }
            text = old;
            return null;
        }
        catch (JsonException e)
        {
            return $"The settings file is not valid JSON (line {e.LineNumber + 1}). Nothing was saved.";
        }
        catch (Exception e)
        {
            return $"The settings file could not be understood ({e.GetType().Name}). Nothing was saved.";
        }
    }

    // When an opening limit reaches its resolving one, the resolving one goes up with it.
    static string? Raise(JsonObject alerts, string key, int open)
    {
        foreach ((string openKey, string resolveKey, Func<AlertSettings, int> standard) in Limits)
        {
            if (openKey != key) continue;
            Number resolve = Numbers.First(n => n.Key == resolveKey);
            int current = alerts[resolveKey] is JsonValue given && given.GetValueKind() == JsonValueKind.Number
                && int.TryParse(given.ToJsonString(), out int read) && read >= resolve.Min && read <= resolve.Max
                    ? read
                    : standard(new AlertSettings());
            if (open < current) continue;

            // One and a half times, rounded up. The open + 1 is for 0.
            int raised = Math.Min(resolve.Max, Math.Max(open + 1, (3 * open + 1) / 2));
            if (raised <= open) return $"{openKey} must be less than {resolve.Max}.";
            alerts[resolveKey] = raised;
        }
        return null;
    }

    // Writes a new file beside the old one and moves it over it. A failure leaves the old one whole.
    static void Replace(string path, byte[] bytes, Action<string, string> move, Action<FileStream, byte[]> write)
    {
        string folder = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(folder);
        else
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        RemoveLeftovers(folder, Path.GetFileName(path));

        string fresh = $"{path}.{Guid.NewGuid():N}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        bool created = false;
        bool moved = false;
        try
        {
            using (var file = new FileStream(fresh, options))
            {
                created = true;
                write(file, bytes);
            }
            move(fresh, path);
            moved = true;
        }
        finally
        {
            if (created && !moved) Delete(fresh);
        }
    }

    // What a save that crashed left behind holds a token that nothing reads.
    static void RemoveLeftovers(string folder, string name)
    {
        try
        {
            foreach (string entry in Directory.GetFileSystemEntries(folder))
            {
                string left = Path.GetFileName(entry);
                if (left.Length == name.Length + 37
                    && left.StartsWith(name + ".", StringComparison.Ordinal)
                    && left.EndsWith(".tmp", StringComparison.Ordinal)
                    && left.AsSpan(name.Length + 1, 32).IndexOfAnyExcept("0123456789abcdef") < 0)
                    Delete(entry);
            }
        }
        catch (Exception)
        {
            // Tidying up must not stop a save.
        }
    }

    static void Delete(string path)
    {
        try { File.Delete(path); }
        catch (Exception)
        {
            // The next save tries again.
        }
    }

    static void Write(FileStream file, byte[] bytes)
    {
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    static void Move(string from, string to) => File.Move(from, to, overwrite: true);
}
