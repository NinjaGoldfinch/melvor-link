using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class UseCounterTests
{
    [Fact]
    public void TotalsAddUpById()
    {
        var counter = new UseCounter();
        counter.Add("food", 3);
        counter.Add("food", 5);
        counter.Add("air", 10);

        IReadOnlyDictionary<string, long> totals = counter.Totals();
        Assert.Equal(8, totals["food"]);
        Assert.Equal(10, totals["air"]);
    }

    [Fact]
    public void ZeroAndNegativeAmountsAreIgnored()
    {
        var counter = new UseCounter();
        counter.Add("food", 0);
        counter.Add("food", -5);
        Assert.Empty(counter.Totals());

        counter.Add("food", 4);
        counter.Add("food", 0);
        counter.Add("food", -2);
        IReadOnlyDictionary<string, long> totals = counter.Totals();
        Assert.Single(totals);
        Assert.Equal(4, totals["food"]);
    }

    [Fact]
    public void TotalsReturnsACopy()
    {
        var counter = new UseCounter();
        counter.Add("food", 5);
        IReadOnlyDictionary<string, long> snapshot = counter.Totals();

        counter.Add("food", 7);
        counter.Add("arrows", 1);

        Assert.Equal(5, snapshot["food"]);
        Assert.False(snapshot.ContainsKey("arrows"));
        IReadOnlyDictionary<string, long> latest = counter.Totals();
        Assert.Equal(12, latest["food"]);
        Assert.Equal(1, latest["arrows"]);
    }

    [Fact]
    public void ConcurrentAddsAndReadsGiveExactTotals()
    {
        const int workers = 8;
        const int perWorker = 5000;
        var counter = new UseCounter();

        Parallel.For(0, workers, w =>
        {
            for (int i = 0; i < perWorker; i++)
            {
                counter.Add("shared", 1);
                counter.Add($"worker-{w}", 2);
                if (i % 500 == 0) _ = counter.Totals();
            }
        });

        IReadOnlyDictionary<string, long> totals = counter.Totals();
        Assert.Equal((long)workers * perWorker, totals["shared"]);
        for (int w = 0; w < workers; w++)
            Assert.Equal((long)perWorker * 2, totals[$"worker-{w}"]);
    }
}
