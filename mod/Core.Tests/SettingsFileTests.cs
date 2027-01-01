using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public sealed class SettingsFileTests : IDisposable
{
    const string Secret = "made-up-token-for-tests";
    const string Here = "ws://127.0.0.1:8790";

    readonly string _folder = Directory.CreateTempSubdirectory("melvor-link-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    static LoadedSettings Parse(string json) => SettingsFile.Parse(Encoding.UTF8.GetBytes(json));

    static string With(string alerts) => $$"""{ "address": "{{Here}}", "token": "{{Secret}}", "alerts": {{alerts}} }""";

    static void AssertNoToken(LoadedSettings loaded)
    {
        // Not Assert.DoesNotContain: its failure would print the token.
        Assert.False(loaded.Log.Any(line => line.Contains(Secret)), "a log line holds the token");
        Assert.False(($"{loaded} {loaded.Token}").Contains(Secret), "ToString holds the token");
    }

    static void AssertUnused(LoadedSettings loaded)
    {
        Assert.Equal(new AlertSettings(), loaded.Alerts);
        Assert.Null(loaded.Address);
        Assert.Null(loaded.Token);
    }

    [Fact]
    public void ReadsTheAddressTheTokenAndEveryNumber()
    {
        LoadedSettings loaded = Parse(With("""
            { "settle_seconds": 11, "gap_seconds": 12, "supply_open_minutes": 13, "supply_resolve_minutes": 14,
              "supply_open_quantity": 15, "supply_resolve_quantity": 16, "rune_resolve_casts": 17, "idle_seconds": 18,
              "farming_seconds": 19, "wine_open_hours": 20, "wine_resolve_hours": 21, "ranching_minutes": 22,
              "bank_open_free": 23, "bank_resolve_free": 24, "off": ["death", "bank"] }
            """));

        Assert.Empty(loaded.Log);
        Assert.Equal(new Uri(Here), loaded.Address);
        Assert.True(loaded.Token!.Reveal() == Secret);
        Assert.Equal("(hidden)", loaded.Token.ToString());
        Assert.Equal(
            new AlertSettings
            {
                Settle = TimeSpan.FromSeconds(11),
                Gap = TimeSpan.FromSeconds(12),
                SupplyOpenTime = TimeSpan.FromMinutes(13),
                SupplyResolveTime = TimeSpan.FromMinutes(14),
                SupplyOpenQuantity = 15,
                SupplyResolveQuantity = 16,
                RuneResolveCasts = 17,
                Idle = TimeSpan.FromSeconds(18),
                Farming = TimeSpan.FromSeconds(19),
                WineOpenTime = TimeSpan.FromHours(20),
                WineResolveTime = TimeSpan.FromHours(21),
                Ranching = TimeSpan.FromMinutes(22),
                BankOpenFree = 23,
                BankResolveFree = 24,
                Off = AlertGroup.Death | AlertGroup.Bank,
            },
            loaded.Alerts);
        // A new number of AlertSettings needs a key, and a line above (except SupplyArmTime, which is not in the file).
        var defaults = new AlertSettings();
        foreach (PropertyInfo property in typeof(AlertSettings).GetProperties())
        {
            if (property.Name == nameof(AlertSettings.SupplyArmTime))
                Assert.Equal(property.GetValue(defaults), property.GetValue(loaded.Alerts));
            else
                Assert.NotEqual(property.GetValue(defaults), property.GetValue(loaded.Alerts));
        }
    }

    [Fact]
    public void ReadsEveryGroupThatIsOff()
    {
        LoadedSettings loaded = Parse(With("""
            { "off": ["death", "supplies", "idle", "farming", "wine", "ranching", "bank", "slayer"] }
            """));

        Assert.Empty(loaded.Log);
        Assert.Equal(AlertGroups.All, loaded.Alerts.Off);
    }

    [Theory]
    [InlineData("\"bank\"")]
    [InlineData("null")]
    [InlineData("{ \"bank\": true }")]
    public void OffThatIsNotAListIsAnError(string value)
    {
        LoadedSettings loaded = Parse(With($$"""{ "off": {{value}}, "idle_seconds": 20 }"""));

        Assert.Equal(["Settings error: alerts.off must be a list of group names. The default is used."], loaded.Log);
        Assert.Equal(AlertGroup.None, loaded.Alerts.Off);
        Assert.Equal(TimeSpan.FromSeconds(20), loaded.Alerts.Idle);
    }

    [Fact]
    public void AWrongOrRepeatedGroupIsAnErrorAndTheRestCounts()
    {
        LoadedSettings loaded = Parse(With($$"""
            { "off": ["bank", "{{Secret}}", "bank", 7, "\ud800", "Idle", "wine"] }
            """));

        Assert.Equal(AlertGroup.Bank | AlertGroup.Wine, loaded.Alerts.Off);
        Assert.Equal(
            [
                "Settings error: alerts.off, entry 2 is not the name of a group.",
                "Settings error: alerts.off, entry 3 is there twice.",
                "Settings error: alerts.off, entry 4 is not the name of a group.",
                "Settings error: alerts.off, entry 5 is not the name of a group.",
                "Settings error: alerts.off, entry 6 is not the name of a group.",
            ],
            loaded.Log);
        AssertNoToken(loaded);
        Assert.NotNull(loaded.Token);
    }

    [Fact]
    public void NoFileIsOneLineWithThePath()
    {
        LoadedSettings loaded = SettingsFile.LoadFrom(_folder);

        AssertUnused(loaded);
        string path = Path.Combine(_folder, "MelvorLink", "settings.json");
        Assert.Equal([$"No settings file at {path}. The default numbers are used."], loaded.Log);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative/folder")]
    public void ReadsNothingWithoutARootedFolder(string folder)
    {
        LoadedSettings loaded = SettingsFile.LoadFrom(folder);

        AssertUnused(loaded);
        Assert.Contains("no application data folder", Assert.Single(loaded.Log));
    }

    [Fact]
    public void AFolderAtThePathIsAnError()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "MelvorLink", "settings.json"));

        LoadedSettings loaded = SettingsFile.LoadFrom(_folder);

        AssertUnused(loaded);
        Assert.Contains("(UnauthorizedAccessException)", Assert.Single(loaded.Log));
    }

    [Fact]
    public void AFileOverTheLimitIsAnError()
    {
        string path = Path.Combine(_folder, "settings.json");
        File.WriteAllText(path, With("{}").PadRight(SettingsFile.MaxBytes));
        Assert.NotNull(SettingsFile.LoadFile(path).Address);

        File.AppendAllText(path, " ");
        LoadedSettings loaded = SettingsFile.LoadFile(path);

        AssertUnused(loaded);
        Assert.Contains("larger than 64 KB", Assert.Single(loaded.Log));
    }

    [Fact]
    public void AnUnknownKeyIsNamedAndTheRestCounts()
    {
        LoadedSettings loaded = Parse($$"""
            { "address": "{{Here}}", "token": "{{Secret}}", "adress\n{{new string('x', 100)}}": 1,
              "alerts": { "suply_open_minutes": 1, "idle_seconds": 20 } }
            """);

        Assert.NotNull(loaded.Address);
        Assert.Equal(TimeSpan.FromSeconds(20), loaded.Alerts.Idle);
        Assert.Equal(
            [$"Settings error: unknown key adress{new string('x', 58)}.", "Settings error: unknown key alerts.suply_open_minutes."],
            loaded.Log);
    }

    [Theory]
    [InlineData("\"25\"")]
    [InlineData("1.5")]
    [InlineData("20.0")]
    [InlineData("1e400")]
    [InlineData("99999999999")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("1")]
    [InlineData("86401")]
    public void AWrongTypeOrAValueOutOfRangeGetsItsDefault(string value)
    {
        LoadedSettings loaded = Parse(With($$"""{ "idle_seconds": {{value}}, "farming_seconds": 5 }"""));

        Assert.Equal(new AlertSettings { Farming = TimeSpan.FromSeconds(5) }, loaded.Alerts);
        Assert.Equal(
            "Settings error: alerts.idle_seconds must be a whole number from 2 to 86400. The default is used.",
            Assert.Single(loaded.Log));
        Assert.NotNull(loaded.Address);
    }

    [Theory]
    [InlineData("\"x\"")]
    [InlineData("1")]
    public void AKeyGivenTwiceWithAWrongSecondValueGetsItsDefault(string second)
    {
        LoadedSettings loaded = Parse(With($$"""{ "idle_seconds": 20, "idle_seconds": {{second}} }"""));

        Assert.Equal(new AlertSettings(), loaded.Alerts);
        Assert.Contains("alerts.idle_seconds must be", Assert.Single(loaded.Log));
    }

    [Theory]
    [InlineData("supply_open_minutes", 50, "supply_resolve_minutes", 49)]
    [InlineData("supply_open_quantity", 20, "supply_resolve_quantity", 20)]
    [InlineData("wine_open_hours", 30, "wine_resolve_hours", 24)]
    [InlineData("bank_open_free", 9, "bank_resolve_free", 9)]
    public void ContradictingLimitsBothGetTheirDefaults(string open, int opens, string resolve, int resolves)
    {
        LoadedSettings loaded = Parse(With($$"""{ "{{open}}": {{opens}}, "{{resolve}}": {{resolves}} }"""));

        Assert.Equal(new AlertSettings(), loaded.Alerts);
        Assert.Contains($"alerts.{resolve} must be greater than alerts.{open}", Assert.Single(loaded.Log));
    }

    [Fact]
    public void BrokenJsonIsAnErrorThatQuotesNothing()
    {
        LoadedSettings loaded = Parse($$"""{ "address": "{{Here}}", "token": {{Secret}} }""");

        AssertUnused(loaded);
        Assert.Contains("not valid JSON (line 1,", Assert.Single(loaded.Log));
        AssertNoToken(loaded);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"made-up-token-for-tests\"")]
    public void ARootThatIsNotAnObjectIsAnError(string json)
    {
        LoadedSettings loaded = Parse(json);

        AssertUnused(loaded);
        Assert.Contains("one JSON object", Assert.Single(loaded.Log));
        AssertNoToken(loaded);
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    [InlineData("utf-16BE")]
    public void AFileWithAByteOrderMarkLoads(string name)
    {
        Encoding encoding = Encoding.GetEncoding(name);
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(With("{}"))];
        Assert.NotEmpty(encoding.GetPreamble());

        LoadedSettings loaded = SettingsFile.Parse(bytes);

        Assert.Empty(loaded.Log);
        Assert.True(loaded.Token!.Reveal() == Secret);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ABadByteIsRefusedAndNotReplaced(bool mark)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(With("{}").Replace(Secret, "?"));
        bytes[Array.IndexOf(bytes, (byte)'?')] = 0xFF;
        if (mark) bytes = [0xEF, 0xBB, 0xBF, .. bytes];

        LoadedSettings loaded = SettingsFile.Parse(bytes);

        AssertUnused(loaded);
        Assert.Single(loaded.Log);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALoneSurrogateInUtf16IsRefusedAndNotReplaced(bool bigEndian)
    {
        var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: true);
        string[] around = With("{}").Split(Secret);
        byte[] surrogate = bigEndian ? [0xD8, 0x00] : [0x00, 0xD8];
        byte[] bytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(around[0]), .. surrogate, .. encoding.GetBytes(around[1])];

        LoadedSettings loaded = SettingsFile.Parse(bytes);

        AssertUnused(loaded);
        Assert.Single(loaded.Log);
    }

    [Theory]
    [InlineData("""{ "token": "made-up-token-for-tests" }""", "no address")]
    [InlineData("""{ "address": "", "token": "made-up-token-for-tests" }""", "no address")]
    [InlineData("""{ "address": 5, "token": "made-up-token-for-tests" }""", "no address")]
    [InlineData("""{ "address": "ws://localhost" }""", "no token")]
    [InlineData("""{ "address": "ws://localhost", "token": "" }""", "no token")]
    [InlineData("""{ "address": "ws://localhost", "token": 12345 }""", "no token")]
    public void WithoutAnAddressOrATokenDoesNotConnectAndSaysWhich(string json, string missing)
    {
        LoadedSettings loaded = Parse(json);

        AssertUnused(loaded);
        Assert.Contains(missing, loaded.Log[^1]);
        Assert.DoesNotContain(loaded.Log, line => line.Contains("12345"));
        AssertNoToken(loaded);
    }

    [Theory]
    [InlineData("wss://bridge.example")]
    [InlineData("wss://bridge.example:8790/mod")]
    [InlineData("WSS://192.168.1.2")]
    [InlineData("ws://localhost:8790")]
    [InlineData("ws://LOCALHOST")]
    [InlineData("ws://127.0.0.1:8790")]
    [InlineData("ws://127.1.2.3")]
    [InlineData("ws://[::1]:8790")]
    public void AllowsAnEncryptedAddressOrThisComputer(string address)
    {
        LoadedSettings loaded = Parse($$"""{ "address": "{{address}}", "token": "{{Secret}}" }""");

        Assert.Empty(loaded.Log);
        Assert.Equal(new Uri(address), loaded.Address);
    }

    [Theory]
    [InlineData("ws://192.168.1.2")]
    [InlineData("ws://0.0.0.0")]
    [InlineData("ws://128.0.0.1")]
    [InlineData("ws://[::2]")]
    [InlineData("ws://[::ffff:127.0.0.1]")]
    [InlineData("ws://localhost.example.com")]
    [InlineData("ws://127.0.0.1.example.com")]
    [InlineData("http://localhost")]
    [InlineData("https://bridge.example")]
    [InlineData("bridge.example:8790")]
    [InlineData("/bridge")]
    [InlineData("wss://user@bridge.example")]
    [InlineData("wss://user:password@bridge.example")]
    [InlineData("wss://bridge.example/?a=1")]
    [InlineData("wss://bridge.example/?")]
    [InlineData("wss://bridge.example/#part")]
    [InlineData("wss://")]
    public void RefusesAnyOtherAddressWithoutRepeatingIt(string address)
    {
        LoadedSettings loaded = Parse($$"""{ "address": "{{address}}", "token": "{{Secret}}" }""");

        AssertUnused(loaded);
        Assert.StartsWith("Settings error: address must be wss://", Assert.Single(loaded.Log));
        Assert.DoesNotContain(address, loaded.Log[0].Replace("wss://,", "").Replace("ws://", ""));
        AssertNoToken(loaded);
    }

    [Theory]
    [InlineData("ws://127.0.0.1:8790", false)]
    [InlineData("wss://bridge.example", true)]
    public void TheSocketFollowsNoRedirectAndUsesNoProxyInTheClear(string address, bool proxy)
    {
        (ClientWebSocket socket, SocketsHttpHandler handler) = ClientSocket.Build(new Uri(address));
        using (socket)
        using (handler)
        {
            Assert.False(handler.AllowAutoRedirect);
            Assert.False(handler.UseCookies);
            Assert.Equal(proxy, handler.UseProxy);
            Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
            Assert.Equal(TimeSpan.FromSeconds(15), socket.Options.KeepAliveInterval);
            Assert.Equal(TimeSpan.FromSeconds(15), socket.Options.KeepAliveTimeout);
            Assert.True(socket.Options.CollectHttpResponseDetails);
            Assert.Null(socket.Options.DangerousDeflateOptions);
        }
    }
}
