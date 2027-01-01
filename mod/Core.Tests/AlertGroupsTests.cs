using System.Text.Json;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class AlertGroupsTests
{
    static readonly DateTimeOffset Noon = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

    // Every wait is nothing, so that each snapshot of the script alerts at once.
    static readonly AlertSettings Quick = new()
    {
        Settle = TimeSpan.Zero,
        Gap = TimeSpan.Zero,
        SupplyArmTime = TimeSpan.Zero,
        Idle = TimeSpan.Zero,
        Farming = TimeSpan.Zero,
        Ranching = TimeSpan.Zero,
    };

    static readonly ActionInfo Woodcutting = new("MelvorBase:Woodcutting", "Oak");

    static Snapshot Snap(
        DateTimeOffset at, ActionInfo? action = null, CombatInfo? combat = null, FarmingInfo? farming = null,
        RanchingInfo? ranching = null, BankInfo? bank = null, BonfireInfo? bonfire = null) =>
        new(at, "running", "Hero", action ?? Woodcutting, combat, farming, ranching, bank, null, bonfire);

    static Snapshot Fight(DateTimeOffset at, int quantity, int minutes) => Snap(
        at, new ActionInfo("MelvorBase:Combat", "Chicken"),
        combat: new CombatInfo(
            90, 100, new Supply("food", quantity, at.AddMinutes(minutes)), new Supply("arrows", quantity, at.AddMinutes(minutes)),
            new SpellInfo("spell", [new RuneSupply("rune", 2, quantity, at.AddMinutes(minutes))])));

    static Snapshot Thieving(DateTimeOffset at, int food, int minutes) => Snap(at, new ActionInfo(
        "MelvorBase:Thieving", "Farmer", Supplies: [new UsedSupply("seed", "Seed", "item", 100, at.AddMinutes(minutes))],
        Food: new HeldItem("shrimp", "Shrimp", food)));

    static Snapshot Fishing(DateTimeOffset at, int bait) => Snap(
        at, new ActionInfo("MelvorBase:Fishing", "Trout", Bait: new HeldItem("worm", "Worm", bait)));

    static Snapshot Farm(
        DateTimeOffset at, int ready = 0, int? wine = null, int wineHours = 0, bool failing = false, bool? milling = null) =>
        Snap(at, farming: new FarmingInfo(
            ready, 0, 0, 1, null,
            wine is { } quantity ? [new Supply("wine", quantity, at.AddHours(wineHours))] : [],
            failing ? [new FarmFailure("plant", "seed", "Seed")] : [],
            milling is { } active ? new MillInfo(active, false, "Flour") { RecipeId = "flour" } : null));

    static Snapshot Feeding(DateTimeOffset at, int quantity, int hours, bool attention = false) => Snap(
        at, ranching: new RanchingInfo(
            3, attention, at.AddMinutes(10), null, [new FeedSupply("hay", "Hay", quantity, 10, at.AddHours(hours))]));

    static Snapshot Bank(DateTimeOffset at, int used, params string[] lost) =>
        Snap(at, bank: new BankInfo(used, 100, lost.Select(id => new LostItem(id, id)).ToList()));

    /// <summary>One step of the script: a snapshot, or something that happens once.</summary>
    sealed record Step(Func<DateTimeOffset, Snapshot>? Taken, Func<Alerts, DateTimeOffset, IReadOnlyList<AlertEvent>>? Happens = null,
        bool Between = false)
    {
        public IReadOnlyList<AlertEvent> Run(Alerts alerts, DateTimeOffset at) =>
            Taken != null ? alerts.Update(Taken(at)) : Happens!(alerts, at);
    }

    static Step S(Func<DateTimeOffset, Snapshot> taken) => new(taken);

    // Opens and resolves every alert.
    static readonly Step[] Script =
    [
        S(t => Fight(t, 5, 10)),
        S(t => Fight(t, 0, 0)),
        S(t => Fight(t, 500, 600)),
        S(t => Thieving(t, 5, 60)),
        S(t => Thieving(t, 0, 10)),
        S(t => Thieving(t, 50, 60)),
        S(t => Fishing(t, 5)),
        S(t => Fishing(t, 0)),
        S(t => Fishing(t, 50)),
        S(t => Snap(t, bonfire: new BonfireInfo(true, t.AddMinutes(10)))),
        S(t => Snap(t, bonfire: new BonfireInfo(true, t.AddMinutes(60)))),
        S(t => Snap(t) with { Action = null }),
        S(t => Snap(t)),
        S(t => Farm(t, ready: 2)),
        S(t => Farm(t)),
        S(t => Farm(t, failing: true)),
        S(t => Farm(t)),
        S(t => Farm(t, milling: true)),
        S(t => Farm(t, milling: false)),
        S(t => Farm(t, milling: true)),
        S(t => Farm(t, wine: 5, wineHours: 5)),
        S(t => Farm(t, wine: 0)),
        // Held back by the wine that ran out, whether or not anyone was told.
        S(t => Farm(t, wine: 0, failing: true)),
        // Between the wine's two limits: what is open stays open, and nothing opens.
        S(t => Farm(t, wine: 500, wineHours: 15, failing: true)) with { Between = true },
        S(t => Farm(t, wine: 500, wineHours: 30, failing: true)),
        S(t => Farm(t)),
        S(t => Feeding(t, 100, 5)),
        S(t => Feeding(t, 5, 0)),
        S(t => Feeding(t, 1000, 30)),
        S(t => Feeding(t, 1000, 30, attention: true)),
        S(t => Feeding(t, 1000, 30)),
        S(t => Bank(t, 97)),
        S(t => Bank(t, 100, "a")),
        S(t => Bank(t, 100, "a", "b")),
        S(t => Bank(t, 10)),
        new(null, (alerts, t) => alerts.Died(new Death(t, "Hero", "sword", 1, "Sword"))),
        new(null, (alerts, t) => alerts.SlayerDone(
            [new SlayerTask(t, "Hero", "cow", "Cow", 10, false)])),
    ];

    static DateTimeOffset At(int step) => Noon.AddSeconds(5 * step);

    static string Name(AlertEvent alert) => alert.Id.Split(':')[1];

    static AlertSettings Off(AlertGroup group) => Quick with { Off = group };

    static IEnumerable<string> Others(IEnumerable<AlertEvent> events, AlertGroup group) => events
        .Where(e => AlertGroups.Of(Name(e)) != group)
        .Select(e => JsonSerializer.Serialize(e, Wire.Options));

    // Without the number of the id, which is one count for all alerts.
    static IEnumerable<string> Unnumbered(IEnumerable<AlertEvent> events, AlertGroup group) =>
        Others(events.Select(e => e with { Id = $"s1:{Name(e)}" }), group);

    static List<AlertEvent> Run(Alerts alerts, int from, int to)
    {
        var events = new List<AlertEvent>();
        for (int i = from; i < to; i++) events.AddRange(Script[i].Run(alerts, At(i)));
        return events;
    }

    static IEnumerable<string> OpenAfter(IEnumerable<AlertEvent> events, AlertGroup group)
    {
        var open = new HashSet<string>();
        foreach (AlertEvent e in events.Where(e => e.State != null && AlertGroups.Of(Name(e)) == group))
        {
            if (e.State == "open") open.Add(Name(e));
            else open.Remove(Name(e));
        }
        return open.Order();
    }

    public static TheoryData<AlertGroup> Groups => [.. AlertGroups.Table.Select(entry => entry.Group)];

    [Fact]
    public void EveryAlertIsInExactlyOneGroup()
    {
        Assert.Equal(Alerts.Names.Order(), AlertGroups.Table.SelectMany(entry => entry.Alerts).Order());
        Assert.Equal(Alerts.Names.Count, Alerts.Names.Distinct().Count());
        // A new constant needs a place in Alerts.Names and in a group.
        Assert.Equal(
            Alerts.Names.Order(),
            typeof(AlertName).GetFields().Select(field => (string)field.GetValue(null)!).Order());
    }

    [Fact]
    public void TheScriptOpensAndResolvesEveryAlert()
    {
        List<AlertEvent> events = Run(new Alerts("s1", Quick), 0, Script.Length);

        Assert.Equal(Alerts.Names.Order(), events.Select(Name).Distinct().Order());
        foreach (string name in Alerts.Names.Except(["death", "slayer"]))
        {
            Assert.Contains(events, e => Name(e) == name && e.State == "open");
            Assert.Contains(events, e => Name(e) == name && e.State == "resolved");
        }
        Assert.Equal(events.Count, events.Select(e => e.Id).Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(Groups))]
    public void AGroupThatIsOffSendsNothingAndChangesNoOtherGroup(AlertGroup group)
    {
        List<AlertEvent> baseline = Run(new Alerts("s1", Quick), 0, Script.Length);
        List<AlertEvent> off = Run(new Alerts("s1", Off(group)), 0, Script.Length);

        Assert.DoesNotContain(off, e => AlertGroups.Of(Name(e)) == group);
        Assert.Equal(Others(baseline, group), Others(off, group));
    }

    [Theory]
    [MemberData(nameof(Groups))]
    public void SwitchingOffResolvesWhatIsOpenOnceAndThenStaysSilent(AlertGroup group)
    {
        List<AlertEvent> baseline = Run(new Alerts("s1", Quick), 0, Script.Length);
        for (int i = 1; i <= Script.Length; i++)
        {
            var alerts = new Alerts("s1", Quick);
            List<AlertEvent> before = Run(alerts, 0, i);

            IReadOnlyList<AlertEvent> switched = alerts.Use(Off(group), At(i));

            Assert.Equal(OpenAfter(before, group), switched.Select(Name).Order());
            Assert.All(switched, e =>
            {
                Assert.Equal("resolved", e.State);
                Assert.Equal("🔕 Alert switched off", e.Title);
                Assert.Equal($"melvor-idle-2:Hero:{Name(e)}", e.DedupeKey);
            });
            Assert.Empty(alerts.Use(Off(group), At(i)));
            List<AlertEvent> after = Run(alerts, i, Script.Length);
            // Each "switched off" takes a number, so later ids are further on.
            Assert.Equal(Unnumbered(baseline, group), Unnumbered(before.Concat(after), group));
            after.AddRange(alerts.Closed(At(Script.Length)));
            Assert.DoesNotContain(after, e => AlertGroups.Of(Name(e)) == group);
        }
    }

    [Theory]
    [MemberData(nameof(Groups))]
    public void SwitchingOnHalfWayChangesNoOtherGroup(AlertGroup group)
    {
        List<AlertEvent> baseline = Run(new Alerts("s1", Quick), 0, Script.Length);
        int sameIds = 0;
        for (int i = 1; i < Script.Length; i++)
        {
            bool nothingOpen = !OpenAfter(Run(new Alerts("s1", Quick), 0, i), group).Any();
            var alerts = new Alerts("s1", Off(group));
            List<AlertEvent> events = Run(alerts, 0, i);
            Assert.Empty(alerts.Use(Quick, At(i)));
            events.AddRange(Run(alerts, i, Script.Length));

            Assert.Equal(Unnumbered(baseline, group), Unnumbered(events, group));
            // An alert that was open while off opens again, or ends untold, and that moves the count.
            if (!nothingOpen) continue;
            Assert.Equal(Others(baseline, group), Others(events, group));
            sameIds++;
        }
        Assert.NotEqual(0, sameIds);
    }

    [Theory]
    [MemberData(nameof(Groups))]
    public void SwitchedOnAgainItOpensAtTheNextSnapshotWhenItsConditionHolds(AlertGroup group)
    {
        for (int i = 0; i < Script.Length; i++)
        {
            if (Script[i] is not { Taken: { } taken, Between: false }) continue;
            var alerts = new Alerts("s1", Quick);
            List<AlertEvent> before = Run(alerts, 0, i + 1);
            alerts.Use(Off(group), At(i));
            Assert.Empty(alerts.Use(Quick, At(i)));

            IReadOnlyList<AlertEvent> next = alerts.Update(taken(At(i).AddSeconds(1)));

            // A full bank tells its lost items again in bank_full, so bank_lost has nothing new to say.
            Assert.Equal(
                OpenAfter(before, group).Except(["bank_lost"]),
                next.Where(e => AlertGroups.Of(Name(e)) == group && e.State == "open").Select(Name).Order());
        }
    }

    [Theory]
    [MemberData(nameof(Groups))]
    public void SwitchedOnAgainItStaysSilentWhenNothingHolds(AlertGroup group)
    {
        for (int i = 1; i <= Script.Length; i++)
        {
            var alerts = new Alerts("s1", Quick);
            Run(alerts, 0, i);
            alerts.Use(Off(group), At(i));
            alerts.Use(Quick, At(i));

            IReadOnlyList<AlertEvent> next = alerts.Update(Snap(At(i)));

            Assert.DoesNotContain(next, e => AlertGroups.Of(Name(e)) == group);
        }
    }

    [Fact]
    public void OffAndOnTwiceBetweenTwoSnapshotsResolvesOnceAndOpensOnce()
    {
        var alerts = new Alerts("s1", Quick);
        alerts.Update(Bank(At(0), 97));

        var events = new List<AlertEvent>();
        for (int i = 0; i < 2; i++)
        {
            events.AddRange(alerts.Use(Off(AlertGroup.Bank), At(0)));
            events.AddRange(alerts.Use(Quick, At(0)));
        }
        events.AddRange(alerts.Update(Bank(At(1), 97)));
        events.AddRange(alerts.Update(Bank(At(2), 97)));

        Assert.Equal(["resolved", "open"], events.Select(e => e.State));
    }

    [Fact]
    public void BetweenItsTwoLimitsAnAlertIsNotOpenedAgain()
    {
        var alerts = new Alerts("s1", Quick);
        alerts.Update(Bank(At(0), 97));
        alerts.Use(Off(AlertGroup.Bank), At(0));
        alerts.Use(Quick, At(0));

        Assert.Empty(alerts.Update(Bank(At(1), 93)));
        Assert.Equal("open", Assert.Single(alerts.Update(Bank(At(2), 97))).State);
    }

    static readonly AlertSettings Settling = Quick with
    {
        Settle = TimeSpan.FromSeconds(30),
        Gap = TimeSpan.FromSeconds(60),
    };

    static Snapshot Milling(int seconds, string recipe, bool active) => Snap(
        Noon.AddSeconds(seconds),
        farming: new FarmingInfo(0, 0, 0, 1, null, [], [], new MillInfo(active, false, recipe) { RecipeId = recipe }));

    [Fact]
    public void SwitchedOnWhileSettlingTheMillThatRunsNowIsStillTracked()
    {
        var alerts = new Alerts("s1", Settling with { Off = AlertGroup.Farming });
        alerts.Update(Milling(0, "flour", true));
        alerts.Update(Milling(30, "flour", true));
        Assert.Empty(alerts.Update(Milling(35, "flour", false)));
        // After a gap another recipe runs, while the alert for the first is still held.
        alerts.Update(Milling(600, "bread", true));
        Assert.Empty(alerts.Use(Settling, Noon.AddSeconds(601)));
        alerts.Update(Milling(605, "bread", false));

        AlertEvent opened = Assert.Single(alerts.Update(Milling(630, "bread", false)));
        Assert.Equal("farming.mill_stopped", opened.Kind);
        Assert.Equal("open", opened.State);
    }

    static Snapshot Bait(int seconds, string target, int bait) => Snap(
        Noon.AddSeconds(seconds),
        new ActionInfo("MelvorBase:Fishing", target, Bait: new HeldItem("worm", "Worm", bait)));

    [Fact]
    public void SwitchedOnAfterTheActivityChangedTheOldBaitIsNotArmedForTheNewOne()
    {
        var alerts = new Alerts("s1", Settling with { Off = AlertGroup.Supplies });
        alerts.Update(Bait(0, "Trout", 5));
        alerts.Update(Bait(30, "Trout", 5));
        Assert.Empty(alerts.Update(Bait(35, "Trout", 0)));
        // After a gap the fish is another, while the alert for the first is still held.
        alerts.Update(Bait(600, "Salmon", 0));
        Assert.Empty(alerts.Use(Settling, Noon.AddSeconds(601)));

        Assert.Empty(alerts.Update(Bait(630, "Salmon", 0)));
    }

    [Fact]
    public void ADeathWithDeathOffStillHoldsBackTheIdleAlert()
    {
        var alerts = new Alerts("s1", Off(AlertGroup.Death));
        alerts.Update(Snap(At(0)));

        Assert.Empty(alerts.Died(new Death(At(1), "Hero")));
        Assert.Empty(alerts.Update(Snap(At(2)) with { Action = null }));
    }

    [Fact]
    public void NewSettingsBeforeAnySnapshotGiveNoEvents()
    {
        var alerts = new Alerts("s1");

        Assert.Empty(alerts.Use(new AlertSettings { Off = AlertGroups.All }, At(0)));
        Assert.Empty(alerts.Use(new AlertSettings(), At(0)));
    }

    [Fact]
    public void NewLimitsCountFromTheNextSnapshotAndResetNothing()
    {
        var alerts = new Alerts("s1", Quick with { Settle = TimeSpan.FromSeconds(5) });
        alerts.Update(Bank(At(0), 97));
        Assert.Single(alerts.Update(Bank(At(1), 97)));

        AlertSettings wider = Quick with { Settle = TimeSpan.FromSeconds(300), BankOpenFree = 20, BankResolveFree = 30 };
        Assert.Empty(alerts.Use(wider, At(1)));
        // Open stays open, past the old resolving limit, and no new settling holds back the resolved one.
        Assert.Empty(alerts.Update(Bank(At(2), 97)));
        Assert.Empty(alerts.Update(Bank(At(3), 80)));
        Assert.Equal("resolved", Assert.Single(alerts.Update(Bank(At(4), 60))).State);
        Assert.Equal("open", Assert.Single(alerts.Update(Bank(At(5), 80))).State);
    }
}
