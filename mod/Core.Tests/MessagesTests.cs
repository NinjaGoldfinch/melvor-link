using System.Text;
using System.Text.Json;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class MessagesTests
{
    static DateTimeOffset At(int hour, int minute, int second = 0) =>
        new(2026, 12, 29, hour, minute, second, TimeSpan.FromHours(13));

    static JsonElement Example(string name)
    {
        using JsonDocument example = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "examples", name)));
        return example.RootElement.Clone();
    }

    static void Matches(string name, byte[] message)
    {
        using JsonDocument actual = JsonDocument.Parse(message);
        Assert.True(JsonElement.DeepEquals(Example(name), actual.RootElement), $"{name} differs from what is produced");
    }

    static Snapshot StatusSnapshot() =>
        Example("status-response.json").GetProperty("data").Deserialize<Snapshot>(Wire.Options)!;

    [Fact]
    public void TheNewExamplesAreWhatTheCodeProduces()
    {
        Matches("hello.json", Messages.Hello(1040, "a1b2", At(6, 29, 58), new Token("example-token-not-real")));
        Matches("snapshot.json", Messages.Snapshot(1041, "a1b2", At(6, 30, 1), StatusSnapshot()));
        Matches("snapshot-closed.json", Messages.Snapshot(1046, "a1b2", At(8, 15), null));
        Matches("unknown-method-response.json", Messages.UnknownMethod(1047, "r-78"));
        Matches("status-response.json", Messages.Status(1043, "r-77", StatusSnapshot()));
    }

    [Theory]
    [InlineData("food-low-event.json", 1042)]
    [InlineData("food-out-event.json", 1050)]
    [InlineData("food-resolved-event.json", 1044)]
    [InlineData("death-event.json", 1045)]
    [InlineData("supply-low-event.json", 1048)]
    [InlineData("supply-resolved-event.json", 1049)]
    [InlineData("feed-low-event.json", 1051)]
    [InlineData("thieving-death-event.json", 1052)]
    public void AnEventCarriesTheAlert(string name, int number)
    {
        JsonElement example = Example(name);
        AlertEvent alert = example.GetProperty("data").Deserialize<AlertEvent>(Wire.Options)!;
        DateTimeOffset sentAt = example.GetProperty("sent_at").GetDateTimeOffset();
        Matches(name, Messages.Event(number, "a1b2", sentAt, alert));
    }

    static Request? Read(string text) => Messages.Read(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void ReadsARequestWhateverItsParams()
    {
        Assert.Equal(new Request("r-77", "status.get"), Messages.Read(
            File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "examples", "status-request.json"))));
        Assert.Equal(new Request("r", "status.get"), Read("""{"v":1,"type":"request","id":"r","method":"status.get","params":[5]}"""));
        Assert.Equal(new Request("r", "other"), Read("""{"v":1,"type":"request","id":"r","method":"other"}"""));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ broken")]
    [InlineData("[]")]
    [InlineData("1")]
    [InlineData("""{"v":1,"type":"event","id":"r","method":"status.get"}""")]
    [InlineData("""{"v":2,"type":"request","id":"r","method":"status.get"}""")]
    [InlineData("""{"v":1.5,"type":"request","id":"r","method":"status.get"}""")]
    [InlineData("""{"v":"1","type":"request","id":"r","method":"status.get"}""")]
    [InlineData("""{"v":99999999999,"type":"request","id":"r","method":"status.get"}""")]
    [InlineData("""{"v":1,"type":7,"id":"r","method":"status.get"}""")]
    [InlineData("""{"v":1,"type":"request","id":7,"method":"status.get"}""")]
    [InlineData("""{"v":1,"type":"request","id":"r","method":{}}""")]
    [InlineData("""{"v":1,"type":"request","id":"\ud800","method":"status.get"}""")]
    [InlineData("""{"v":1,"type":"request","id":"r"}""")]
    public void IgnoresAnythingElse(string text) => Assert.Null(Read(text));

    [Fact]
    public void IgnoresBrokenUtf8()
    {
        byte[] bytes = Encoding.UTF8.GetBytes("""{"v":1,"type":"request","id":"?","method":"status.get"}""");
        bytes[Array.IndexOf(bytes, (byte)'?')] = 0xFF;
        Assert.Null(Messages.Read(bytes));
    }
}
