using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace MelvorLink.Core;

/// <summary>The bridge's token. Only <see cref="Reveal"/> gives it, so printing an object cannot.</summary>
public sealed class Token(string value)
{
    public string Reveal() => value;

    public override string ToString() => "(hidden)";
}

/// <summary>
/// What the settings file gave. Address and Token are both set or the mod does not connect. Log holds what to
/// write about the file, with no value from it.
/// </summary>
public sealed class LoadedSettings(AlertSettings alerts, Uri? address, Token? token, IReadOnlyList<string> log)
{
    public AlertSettings Alerts { get; } = alerts;
    public Uri? Address { get; } = address;
    public Token? Token { get; } = token;
    public IReadOnlyList<string> Log { get; } = log;
}

/// <summary>
/// Reads MelvorLink/settings.json, and writes it when the player saves (SettingsSave.cs). Nothing here throws,
/// and loading writes nothing.
/// </summary>
public static partial class SettingsFile
{
    public const int MaxBytes = 64 * 1024;

    /// <summary>One number of <see cref="AlertSettings"/>: its key, its range and where it goes.</summary>
    sealed record Number(
        string Key, int Min, int Max, Func<AlertSettings, int, AlertSettings> Set);

    static readonly Number[] Numbers =
    [
        new("settle_seconds", 10, 300, (s, n) => s with { Settle = TimeSpan.FromSeconds(n) }),
        new("gap_seconds", 10, 3600, (s, n) => s with { Gap = TimeSpan.FromSeconds(n) }),
        new("supply_open_minutes", 1, 1440, (s, n) => s with { SupplyOpenTime = TimeSpan.FromMinutes(n) }),
        new("supply_resolve_minutes", 1, 1440, (s, n) => s with { SupplyResolveTime = TimeSpan.FromMinutes(n) }),
        new("supply_open_quantity", 0, 1_000_000, (s, n) => s with { SupplyOpenQuantity = n }),
        new("supply_resolve_quantity", 0, 1_000_000, (s, n) => s with { SupplyResolveQuantity = n }),
        new("rune_resolve_casts", 0, 1_000_000, (s, n) => s with { RuneResolveCasts = n }),
        new("idle_seconds", 2, 86400, (s, n) => s with { Idle = TimeSpan.FromSeconds(n) }),
        new("farming_seconds", 0, 86400, (s, n) => s with { Farming = TimeSpan.FromSeconds(n) }),
        new("wine_open_hours", 1, 8760, (s, n) => s with { WineOpenTime = TimeSpan.FromHours(n) }),
        new("wine_resolve_hours", 1, 8760, (s, n) => s with { WineResolveTime = TimeSpan.FromHours(n) }),
        new("ranching_minutes", 0, 1440, (s, n) => s with { Ranching = TimeSpan.FromMinutes(n) }),
        new("bank_open_free", 0, 1000, (s, n) => s with { BankOpenFree = n }),
        new("bank_resolve_free", 0, 1000, (s, n) => s with { BankResolveFree = n }),
    ];

    /// <summary>Loads the file from the user's application data folder.</summary>
    public static LoadedSettings Load() => LoadFrom(
        // Without DoNotVerify, a folder that does not exist yet comes back empty on Linux.
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify));

    public static LoadedSettings LoadFrom(string applicationData) =>
        // A relative path would be read from the game's folder, where a shared mod folder could plant a file.
        Path.IsPathFullyQualified(applicationData)
            ? LoadFile(Path.Combine(applicationData, "MelvorLink", "settings.json"))
            : Unused("Settings error: there is no application data folder. The default numbers are used.");

    public static LoadedSettings LoadFile(string path)
    {
        try
        {
            byte[] bytes = new byte[MaxBytes + 1];
            int length;
            using (FileStream file = File.OpenRead(path))
                length = file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return length > MaxBytes
                ? Unused("Settings error: the file is larger than 64 KB. The default numbers are used.")
                : Parse(bytes.AsSpan(0, length));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return Unused($"No settings file at {path}. The default numbers are used.");
        }
        catch (Exception e)
        {
            return Unused($"Settings error: the file could not be read ({e.GetType().Name}). The default numbers are used.");
        }
    }

    public static LoadedSettings Parse(ReadOnlySpan<byte> bytes)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(Decode(bytes));
            return Read(document.RootElement);
        }
        catch (JsonException e)
        {
            // Its message quotes the file.
            return Unused($"Settings error: the file is not valid JSON (line {e.LineNumber + 1}, position {e.BytePositionInLine + 1}). "
                + "The default numbers are used.");
        }
        catch (Exception e)
        {
            return Unused($"Settings error: the file could not be understood ({e.GetType().Name}). The default numbers are used.");
        }
    }

    static LoadedSettings Unused(string line) => new(new AlertSettings(), null, null, [line]);

    // Strict after a byte order mark too: a bad byte must not turn into another token.
    static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes is [0xFF, 0xFE, ..]) return new UnicodeEncoding(false, false, true).GetString(bytes[2..]);
        if (bytes is [0xFE, 0xFF, ..]) return new UnicodeEncoding(true, false, true).GetString(bytes[2..]);
        if (bytes is [0xEF, 0xBB, 0xBF, ..]) bytes = bytes[3..];
        return new UTF8Encoding(false, true).GetString(bytes);
    }

    static LoadedSettings Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return Unused("Settings error: the file must hold one JSON object. The default numbers are used.");

        var log = new List<string>();
        var alerts = new AlertSettings();
        JsonElement? address = null;
        JsonElement? token = null;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (property.Name == "address") address = property.Value;
            else if (property.Name == "token") token = property.Value;
            else if (property.Name == "alerts") alerts = ReadAlerts(property.Value, log);
            else log.Add($"Settings error: unknown key {Shown(property.Name)}.");
        }

        Uri? checkedAddress = null;
        string? text = Text(address, "address", log);
        if (!string.IsNullOrEmpty(text) && (checkedAddress = CheckAddress(text)) == null)
        {
            log.Add("Settings error: address must be wss://, or ws:// to this computer only, "
                + "with no user name, password, query or fragment. Not connecting.");
        }
        else if (checkedAddress == null)
        {
            log.Add("Not connecting: there is no address in the settings.");
        }
        string? secret = Text(token, "token", log);
        if (string.IsNullOrEmpty(secret)) log.Add("Not connecting: there is no token in the settings.");

        bool connects = checkedAddress != null && !string.IsNullOrEmpty(secret);
        return new LoadedSettings(alerts, connects ? checkedAddress : null, connects ? new Token(secret!) : null, log);
    }

    static string? Text(JsonElement? value, string key, List<string> log)
    {
        if (value is not { } given) return null;
        if (given.ValueKind == JsonValueKind.String) return given.GetString();
        log.Add($"Settings error: {key} must be a text.");
        return null;
    }

    static AlertSettings ReadAlerts(JsonElement alerts, List<string> log)
    {
        var settings = new AlertSettings();
        if (alerts.ValueKind != JsonValueKind.Object)
        {
            log.Add("Settings error: alerts must be an object. The default numbers are used.");
            return settings;
        }

        // Applied at the end: a key given twice counts as its last value, a wrong one as the default.
        var given = new Dictionary<Number, int>();

        JsonElement? off = null;
        foreach (JsonProperty property in alerts.EnumerateObject())
        {
            if (property.Name == "off")
                off = property.Value;
            else if (Numbers.FirstOrDefault(n => n.Key == property.Name) is not { } number)
                log.Add($"Settings error: unknown key alerts.{Shown(property.Name)}.");
            else if (property.Value.ValueKind == JsonValueKind.Number
                && property.Value.TryGetInt32(out int value) && value >= number.Min && value <= number.Max)
                given[number] = value;
            else
            {
                given.Remove(number);
                log.Add($"Settings error: alerts.{number.Key} must be a whole number from {number.Min} to {number.Max}. "
                    + "The default is used.");
            }
        }
        foreach ((Number number, int value) in given) settings = number.Set(settings, value);
        if (off is { } list) settings = settings with { Off = ReadOff(list, log) };
        return Consistent(settings, log);
    }

    // No line holds an entry's text, which is a value from the file.
    static AlertGroup ReadOff(JsonElement list, List<string> log)
    {
        if (list.ValueKind != JsonValueKind.Array)
        {
            log.Add("Settings error: alerts.off must be a list of group names. The default is used.");
            return AlertGroup.None;
        }

        AlertGroup off = AlertGroup.None;
        int entry = 0;
        foreach (JsonElement item in list.EnumerateArray())
        {
            entry++;
            AlertGroup group = AlertGroup.None;
            try
            {
                if (item.ValueKind == JsonValueKind.String) group = AlertGroups.Named(item.GetString()!);
            }
            catch (InvalidOperationException)
            {
                // Half a surrogate pair, which is no group's name.
            }

            if (group == AlertGroup.None)
                log.Add($"Settings error: alerts.off, entry {entry} is not the name of a group.");
            else if ((off & group) != 0)
                log.Add($"Settings error: alerts.off, entry {entry} is there twice.");
            off |= group;
        }
        return off;
    }

    // Each resolving limit must be further out than its opening one.
    static AlertSettings Consistent(AlertSettings s, List<string> log)
    {
        var defaults = new AlertSettings();
        void Contradiction(string open, string resolve) => log.Add(
            $"Settings error: alerts.{resolve} must be greater than alerts.{open}. Both defaults are used.");

        if (s.SupplyResolveTime <= s.SupplyOpenTime)
        {
            Contradiction("supply_open_minutes", "supply_resolve_minutes");
            s = s with { SupplyOpenTime = defaults.SupplyOpenTime, SupplyResolveTime = defaults.SupplyResolveTime };
        }
        if (s.SupplyResolveQuantity <= s.SupplyOpenQuantity)
        {
            Contradiction("supply_open_quantity", "supply_resolve_quantity");
            s = s with { SupplyOpenQuantity = defaults.SupplyOpenQuantity, SupplyResolveQuantity = defaults.SupplyResolveQuantity };
        }
        if (s.WineResolveTime <= s.WineOpenTime)
        {
            Contradiction("wine_open_hours", "wine_resolve_hours");
            s = s with { WineOpenTime = defaults.WineOpenTime, WineResolveTime = defaults.WineResolveTime };
        }
        if (s.BankResolveFree <= s.BankOpenFree)
        {
            Contradiction("bank_open_free", "bank_resolve_free");
            s = s with { BankOpenFree = defaults.BankOpenFree, BankResolveFree = defaults.BankResolveFree };
        }
        return s;
    }

    // A key as it may be written to the log.
    static string Shown(string key)
    {
        // 0x2028 and 0x2029 end a line too.
        string clean = string.Concat(key.Where(c => !char.IsControl(c) && (int)c is not (0x2028 or 0x2029)));
        return clean.Length > 64 ? clean[..64] : clean;
    }

    // ws:// carries the token in the clear, so it may only go to this computer.
    internal static Uri? CheckAddress(string text)
    {
        if (text.Contains('?') || text.Contains('#')) return null;
        if (!Uri.TryCreate(text, UriKind.Absolute, out Uri? address)
            || address.Host.Length == 0 || address.UserInfo.Length != 0)
            return null;
        if (address.Scheme == Uri.UriSchemeWss) return address;
        if (address.Scheme != Uri.UriSchemeWs) return null;
        if (address.Host == "localhost") return address;
        if (!IPAddress.TryParse(address.IdnHost, out IPAddress? ip)) return null;
        bool here = ip.AddressFamily == AddressFamily.InterNetwork
            ? ip.GetAddressBytes()[0] == 127
            : ip.Equals(IPAddress.IPv6Loopback);
        return here ? address : null;
    }
}
