using System.Text.Json;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class CoreTests
{
    [Fact]
    public void LowSupplySpeaksOncePerCrossing()
    {
        var food = new LowSupply(20);
        SupplyChange[] seen = [food.Update(30), food.Update(20), food.Update(5), food.Update(21), food.Update(40)];
        Assert.Equal(
            [SupplyChange.None, SupplyChange.Opened, SupplyChange.None, SupplyChange.Resolved, SupplyChange.None], seen);
    }

    [Fact]
    public void TheStatusExampleIsASnapshotAndBack()
    {
        string text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "examples", "status-response.json"));
        using JsonDocument example = JsonDocument.Parse(text);
        JsonElement data = example.RootElement.GetProperty("data");
        Snapshot snapshot = data.Deserialize<Snapshot>(Wire.Options)!;
        Assert.True(JsonElement.DeepEquals(data, JsonSerializer.SerializeToElement(snapshot, Wire.Options)));
    }
}
