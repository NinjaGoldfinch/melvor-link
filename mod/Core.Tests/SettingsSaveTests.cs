using System.Text;
using System.Text.Json;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public sealed class SettingsSaveTests : IDisposable
{
    const string Secret = "made-up-token-for-tests-of-saving";
    const string NewSecret = "another-made-up-token-for-saving+/=";
    const string Here = "ws://127.0.0.1:8790";
    const string There = "wss://bridge.example/mod";

    readonly string _folder = Directory.CreateTempSubdirectory("melvor-link-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    string Settings => Path.Combine(_folder, "MelvorLink", "settings.json");

    static string Old => $$"""{ "address": "{{Here}}", "token": "{{Secret}}", "alerts": { "idle_seconds": 20 } }""";

    void Write(string text) => Write(Encoding.UTF8.GetBytes(text));

    void Write(byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
        File.WriteAllBytes(Settings, bytes);
    }

    SaveResult Save(SettingsChange change) => Checked(SettingsFile.SaveTo(_folder, change));

    // No reason, log line or ToString holds a token or an address.
    static SaveResult Checked(SaveResult result)
    {
        string said = $"{result} {result.Reason} {result.Saved} {result.Saved?.Token} "
            + string.Join(" ", result.Saved?.Log ?? []);
        // Not Assert.DoesNotContain: its failure would print the token.
        Assert.False(
            said.Contains(Secret) || said.Contains(NewSecret) || said.Contains("127.0.0.1") || said.Contains("bridge.example"),
            "a reason or a log line holds the token or the address");
        Assert.True((result.Reason == null) != (result.Saved == null));
        if (result.Reason is { } reason) Assert.True(reason.Length <= 100 && !reason.Contains('\n'), reason);
        return result;
    }

    string[] Files() => Directory.GetFileSystemEntries(Path.GetDirectoryName(Settings)!).Select(Path.GetFileName)
        .Order(StringComparer.Ordinal).ToArray()!;

    void AssertRefused(SettingsChange change, string reason)
    {
        byte[] before = File.ReadAllBytes(Settings);
        string[] files = Files();

        Assert.Equal(reason, Save(change).Reason);

        Assert.Equal(before, File.ReadAllBytes(Settings));
        Assert.Equal(files, Files());
    }

    JsonElement Saved()
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Settings));
        return document.RootElement.Clone();
    }

    static void AssertSame(LoadedSettings expected, LoadedSettings actual)
    {
        Assert.Equal(expected.Alerts, actual.Alerts);
        Assert.Equal(expected.Address, actual.Address);
        Assert.True(expected.Token?.Reveal() == actual.Token?.Reveal(), "another token");
        Assert.Equal(expected.Log, actual.Log);
    }

    [Fact]
    public void MakesTheFolderAndTheFileAndReadsBackTheSame()
    {
        SaveResult result = Save(new SettingsChange
        {
            Address = $" {There}\r\n",
            Token = new Token($"\n {NewSecret} "),
            Off = AlertGroup.Bank | AlertGroup.Farming,
            SupplyOpenMinutes = 20,
            IdleSeconds = 30,
            FarmingSeconds = 0,
            WineOpenHours = 6,
            RanchingMinutes = 7,
            BankOpenFree = 2,
        });

        Assert.Null(result.Reason);
        JsonElement root = Saved();
        Assert.Equal(There, root.GetProperty("address").GetString());
        Assert.True(root.GetProperty("token").GetString() == NewSecret);
        Assert.Equal(["farming", "bank"], root.GetProperty("alerts").GetProperty("off").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(
            new AlertSettings
            {
                Off = AlertGroup.Bank | AlertGroup.Farming,
                SupplyOpenTime = TimeSpan.FromMinutes(20),
                Idle = TimeSpan.FromSeconds(30),
                Farming = TimeSpan.Zero,
                WineOpenTime = TimeSpan.FromHours(6),
                Ranching = TimeSpan.FromMinutes(7),
                BankOpenFree = 2,
            },
            result.Saved!.Alerts);
        AssertSame(result.Saved, SettingsFile.LoadFrom(_folder));
        byte[] bytes = File.ReadAllBytes(Settings);
        Assert.Equal((byte)'{', bytes[0]);
        Assert.Contains("\n  \"address\"", Encoding.UTF8.GetString(bytes).ReplaceLineEndings("\n"));
        Assert.True(Encoding.UTF8.GetString(bytes).Contains(NewSecret), "the token is escaped");
        Assert.Equal(["settings.json"], Files());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Settings));
            Assert.Equal(
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(Settings)!));
        }
    }

    [Fact]
    public void TheAddressMayBeSavedBeforeTheToken()
    {
        SaveResult result = Save(new SettingsChange { Address = There });

        Assert.Null(result.Reason);
        Assert.Null(result.Saved!.Address);
        Assert.Equal(There, Saved().GetProperty("address").GetString());
    }

    [Fact]
    public void ChangesOnlyTheKeyAndKeepsEveryOtherOne()
    {
        Write("""
            { "mine": { "a": [1, { "b": null }], "big": 123456789012345678901234567890, "e": 1.50e+3 },
              "address": "not checked when unchanged",
              "alerts": { "my_note": "kept", "idle_seconds": 20, "bank_open_free": "wrong" }, "last": true }
            """);

        Assert.Null(Save(new SettingsChange { IdleSeconds = 40 }).Reason);

        string text = File.ReadAllText(Settings);
        Assert.Contains("123456789012345678901234567890", text);
        Assert.Contains("1.50e+3", text);
        JsonElement root = Saved();
        Assert.Equal(["mine", "address", "alerts", "last"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("not checked when unchanged", root.GetProperty("address").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("mine").GetProperty("a")[1].GetProperty("b").ValueKind);
        JsonElement alerts = root.GetProperty("alerts");
        Assert.Equal(["my_note", "idle_seconds", "bank_open_free"], alerts.EnumerateObject().Select(p => p.Name));
        Assert.Equal(40, alerts.GetProperty("idle_seconds").GetInt32());
        Assert.Equal("wrong", alerts.GetProperty("bank_open_free").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Utf16IsReadAndWrittenAsUtf8(bool bigEndian)
    {
        var encoding = new UnicodeEncoding(bigEndian, true);
        Write([.. encoding.GetPreamble(), .. encoding.GetBytes(Old)]);

        Assert.Null(Save(new SettingsChange { IdleSeconds = 30 }).Reason);

        Assert.Equal((byte)'{', File.ReadAllBytes(Settings)[0]);
        Assert.Equal(30, Saved().GetProperty("alerts").GetProperty("idle_seconds").GetInt32());
        Assert.True(Saved().GetProperty("token").GetString() == Secret);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \r\n\t ")]
    public void AnEmptyFileCountsAsAnEmptyObject(string text)
    {
        Write(text);

        Assert.Null(Save(new SettingsChange { IdleSeconds = 30 }).Reason);

        Assert.Equal(30, Saved().GetProperty("alerts").GetProperty("idle_seconds").GetInt32());
    }

    [Theory]
    [InlineData("{ broken", "The settings file is not valid JSON (line 1). Nothing was saved.")]
    [InlineData("[]", "The settings file must hold one JSON object. Nothing was saved.")]
    [InlineData("""{ "a": 1, "a": 2 }""", "The settings file has a key twice. Nothing was saved.")]
    [InlineData("""{ "x": { "a": 1, "a": 2 } }""", "The settings file has a key twice. Nothing was saved.")]
    [InlineData("""{ "x": [ { "a": 1, "a": 2 } ] }""", "The settings file has a key twice. Nothing was saved.")]
    [InlineData("""{ "y": { "a": 1, "\u0061": 2 } }""", "The settings file has a key twice. Nothing was saved.")]
    [InlineData("""{ "alerts": [] }""", "alerts in the settings file is not an object. Nothing was saved.")]
    [InlineData("""{ "alerts": null }""", "alerts in the settings file is not an object. Nothing was saved.")]
    public void AFileThatCannotBeKeptIsNeverOverwritten(string text, string reason)
    {
        Write(text);

        AssertRefused(new SettingsChange { IdleSeconds = 30 }, reason);
    }

    [Theory]
    [InlineData("""{ "x": "\ud800" }""")]
    [InlineData("""{ "\ud800": 1 }""")]
    public void HalfASurrogatePairIsRefusedAndNotChanged(string text)
    {
        Write(text);
        byte[] before = File.ReadAllBytes(Settings);

        Assert.NotNull(Save(new SettingsChange { IdleSeconds = 30 }).Reason);

        Assert.Equal(before, File.ReadAllBytes(Settings));
        Assert.Equal(["settings.json"], Files());
    }

    [Fact]
    public void ABadByteIsNeverOverwritten()
    {
        Write([(byte)'{', 0xFF, (byte)'}']);

        AssertRefused(
            new SettingsChange { IdleSeconds = 30 },
            "The settings file could not be understood (DecoderFallbackException). Nothing was saved.");
    }

    [Fact]
    public void TooBigBeforeOrAfterTheChangeIsRefused()
    {
        Write(Old.PadRight(SettingsFile.MaxBytes + 1));
        AssertRefused(new SettingsChange { IdleSeconds = 30 }, "The settings file is over 64 KB. Nothing was saved.");

        Write($$"""{ "x": "{{new string('x', SettingsFile.MaxBytes - 20)}}" }""");
        AssertRefused(new SettingsChange { IdleSeconds = 30 }, "The settings file would be over 64 KB. Nothing was saved.");
    }

    [Fact]
    public void ARelativeFolderIsRefusedAndNothingIsMade()
    {
        string relative = "melvor-link-relative-" + Guid.NewGuid().ToString("N");

        SaveResult result = Checked(SettingsFile.SaveTo(relative, new SettingsChange { IdleSeconds = 30 }));

        Assert.Equal("There is no application data folder. Nothing was saved.", result.Reason);
        Assert.False(Directory.Exists(relative));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALinkIsRefused(bool dangling)
    {
        if (OperatingSystem.IsWindows()) return;
        string target = Path.Combine(_folder, "elsewhere.json");
        if (!dangling) File.WriteAllText(target, Old);
        Directory.CreateDirectory(Path.GetDirectoryName(Settings)!);
        File.CreateSymbolicLink(Settings, target);

        Assert.Equal("The settings file is a link. Nothing was saved.", Save(new SettingsChange { IdleSeconds = 30 }).Reason);

        Assert.Equal(target, new FileInfo(Settings).LinkTarget);
        Assert.Equal(!dangling, File.Exists(target));
        if (!dangling) Assert.Equal(Old, File.ReadAllText(target));
        Assert.Equal(["settings.json"], Files());
    }

    [Fact]
    public void AFileWhereTheFolderShouldBeIsAReason()
    {
        string folder = Path.Combine(_folder, "MelvorLink");
        File.WriteAllText(folder, "in the way");

        Assert.NotNull(Save(new SettingsChange { IdleSeconds = 30 }).Reason);

        Assert.Equal("in the way", File.ReadAllText(folder));
        Assert.Single(Directory.GetFileSystemEntries(_folder));
    }

    [Fact]
    public void AFolderWhereTheFileShouldBeIsAReason()
    {
        Directory.CreateDirectory(Settings);

        Assert.StartsWith("The settings file could not be read (", Save(new SettingsChange { IdleSeconds = 30 }).Reason);

        Assert.Equal(["settings.json"], Files());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailedWriteOrMoveLeavesTheOldFileWholeAndNoOther(bool atTheMove)
    {
        Write(Old);
        Action<FileStream, byte[]>? write = atTheMove ? null : (file, bytes) =>
        {
            file.Write(bytes.AsSpan(0, 5));
            throw new IOException($"{Secret} {Here}");
        };
        Action<string, string>? move = atTheMove ? (_, _) => throw new IOException($"{Secret} {Here}") : null;

        SaveResult result = Checked(SettingsFile.SaveFile(Settings, new SettingsChange { IdleSeconds = 30 }, move, write));

        Assert.Equal("The settings file could not be written (IOException). Nothing was saved.", result.Reason);
        Assert.Equal(Old, File.ReadAllText(Settings));
        Assert.Equal(["settings.json"], Files());
    }

    [Fact]
    public void AFolderThatCannotBeWrittenIsAReason()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess) return;
        Write(Old);
        string folder = Path.GetDirectoryName(Settings)!;
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            AssertRefused(
                new SettingsChange { IdleSeconds = 30 },
                "The settings file could not be written (UnauthorizedAccessException). Nothing was saved.");
        }
        finally
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void WhatACrashedSaveLeftIsRemovedAndNothingElse()
    {
        Write(Old);
        File.WriteAllText($"{Settings}.{Guid.NewGuid():N}.tmp", "left behind");
        File.WriteAllText($"{Settings}.bak", "kept");
        File.WriteAllText($"{Settings}.{new string('z', 32)}.tmp", "kept");

        Assert.Null(Save(new SettingsChange { IdleSeconds = 30 }).Reason);

        Assert.Equal(["settings.json", "settings.json.bak", $"settings.json.{new string('z', 32)}.tmp"], Files());
    }

    [Fact]
    public void ASecondSaveWhileOneRunsIsRefused()
    {
        Write(Old);
        SaveResult? second = null;

        SaveResult first = SettingsFile.SaveFile(Settings, new SettingsChange { IdleSeconds = 30 }, (from, to) =>
        {
            second = Checked(SettingsFile.SaveFile(Settings, new SettingsChange { IdleSeconds = 40 }));
            File.Move(from, to, overwrite: true);
        });

        Assert.Equal("A save is already running.", second!.Reason);
        Assert.Null(first.Reason);
        Assert.Equal(30, Saved().GetProperty("alerts").GetProperty("idle_seconds").GetInt32());
        Assert.Null(Save(new SettingsChange { IdleSeconds = 40 }).Reason);
    }

    [Theory]
    // The key, its resolving one, the file's resolving value, what is saved and the resolving value after it.
    [InlineData("supply_open_minutes", "supply_resolve_minutes", null, 44, null)]
    [InlineData("supply_open_minutes", "supply_resolve_minutes", null, 45, 68)]
    [InlineData("supply_open_minutes", "supply_resolve_minutes", 90, 89, 90)]
    [InlineData("supply_open_minutes", "supply_resolve_minutes", 45, 60, 90)]
    [InlineData("supply_open_minutes", "supply_resolve_minutes", null, 1439, 1440)]
    [InlineData("wine_open_hours", "wine_resolve_hours", null, 8759, 8760)]
    [InlineData("wine_open_hours", "wine_resolve_hours", 5, 5, 8)]
    [InlineData("bank_open_free", "bank_resolve_free", 0, 0, 1)]
    [InlineData("bank_open_free", "bank_resolve_free", null, 999, 1000)]
    public void TheResolvingLimitGoesUpWithTheOpeningOne(string open, string resolve, int? old, int saved, int? after)
    {
        Write(old is { } value ? $$"""{ "alerts": { "{{resolve}}": {{value}} } }""" : "{}");

        SaveResult result = Save(Opening(open, saved));

        Assert.Null(result.Reason);
        JsonElement alerts = Saved().GetProperty("alerts");
        Assert.Equal(saved, alerts.GetProperty(open).GetInt32());
        Assert.Equal(after, alerts.TryGetProperty(resolve, out JsonElement now) ? now.GetInt32() : null);
        Assert.DoesNotContain(result.Saved!.Log, line => line.Contains("must be greater"));
    }

    [Theory]
    [InlineData("supply_open_minutes", 1440, "supply_open_minutes must be less than 1440.")]
    [InlineData("wine_open_hours", 8760, "wine_open_hours must be less than 8760.")]
    [InlineData("bank_open_free", 1000, "bank_open_free must be less than 1000.")]
    [InlineData("supply_open_minutes", 0, "supply_open_minutes must be a whole number from 1 to 1440.")]
    [InlineData("bank_open_free", 1001, "bank_open_free must be a whole number from 0 to 1000.")]
    public void AnOpeningLimitWithNoRoomIsRefused(string open, int value, string reason)
    {
        Write(Old);

        AssertRefused(Opening(open, value), reason);
    }

    static SettingsChange Opening(string key, int value) => key switch
    {
        "supply_open_minutes" => new() { SupplyOpenMinutes = value },
        "wine_open_hours" => new() { WineOpenHours = value },
        _ => new() { BankOpenFree = value },
    };

    public static TheoryData<string, string> BadTokens => new()
    {
        { new string('a', 31), "The token must be 32 to 1024 characters long." },
        { new string('a', 1025), "The token must be 32 to 1024 characters long." },
        { "", "The token must be 32 to 1024 characters long." },
        { new string('a', 32) + "é", "The token may hold only letters, digits and -._~+/=." },
        { new string('a', 32) + "٣", "The token may hold only letters, digits and -._~+/=." },
        { new string('a', 20) + " " + new string('a', 20), "The token may hold only letters, digits and -._~+/=." },
        { new string('a', 20) + "\n" + new string('a', 20), "The token may hold only letters, digits and -._~+/=." },
        { new string('a', 32) + "\u200b", "The token may hold only letters, digits and -._~+/=." },
    };

    [Theory]
    [MemberData(nameof(BadTokens))]
    public void ATokenThatTheBridgeWouldRefuseIsNotSaved(string token, string reason)
    {
        Write(Old);

        AssertRefused(new SettingsChange { Token = new Token(token) }, reason);
    }

    [Fact]
    public void TheMadeUpTokenOfTheExamplesIsRefused()
    {
        Write(Old);

        AssertRefused(
            new SettingsChange { Token = new Token("  example-token-not-real ") },
            "This is the made-up token of the examples. Use your own.");
    }

    [Theory]
    [InlineData(32)]
    [InlineData(1024)]
    public void ATokenOfTheShortestAndTheLongestLengthIsSaved(int length)
    {
        string token = "-._~+/=9Z" + new string('a', length - 9);

        Assert.Null(Save(new SettingsChange { Token = new Token(token) }).Reason);

        Assert.True(Saved().GetProperty("token").GetString() == token);
    }

    [Theory]
    [InlineData("")]
    [InlineData("ws://bridge.example")]
    [InlineData("wss://user@bridge.example")]
    [InlineData("wss://bridge.example?a=1")]
    [InlineData("wss://bridge.example#a")]
    [InlineData("wss://")]
    [InlineData("https://bridge.example")]
    public void AnAddressThatIsRefusedOnReadingIsNotSaved(string address)
    {
        Write(Old);

        AssertRefused(
            new SettingsChange { Address = address },
            "The address must be wss://, or ws:// to this computer only.");
    }

    // Built here, because an attribute's text loses a lone surrogate.
    [Theory]
    [InlineData(0xD800)]
    [InlineData(0xDBFF)]
    [InlineData(0xDC00)]
    public void AnAddressThatWouldBeWrittenAsAnotherIsNotSaved(int half)
    {
        Write(Old);

        AssertRefused(
            new SettingsChange { Address = There + "/" + (char)half },
            "The new settings would not be used. Nothing was saved.");
    }

    [Fact]
    public void AnUnknownGroupIsRefused()
    {
        Write(Old);

        AssertRefused(
            new SettingsChange { Off = (AlertGroup)(1 << 20) }, "An unknown group of alerts cannot be switched off.");
    }
}
