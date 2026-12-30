using System.Text.Json;
using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class AlertsTests
{
    static readonly DateTimeOffset Noon = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    static Snapshot Snap(
        DateTimeOffset at,
        string character = "Hero",
        ActionInfo? action = null,
        CombatInfo? combat = null,
        FarmingInfo? farming = null,
        RanchingInfo? ranching = null,
        BankInfo? bank = null) =>
        new(at, "running", character, action ?? new ActionInfo("MelvorBase:Woodcutting", "Oak"), combat, farming, ranching, bank);

    static Alerts SettledAlerts(DateTimeOffset? start = null, AlertSettings? settings = null, string character = "Hero")
    {
        var alerts = new Alerts("s1", settings);
        DateTimeOffset t0 = start ?? Noon;
        alerts.Update(Snap(t0, character));
        alerts.Update(Snap(t0.AddSeconds(30), character));
        return alerts;
    }

    static CombatInfo Combat(Supply? food = null, Supply? ammo = null, SpellInfo? spell = null, double hp = 100, double maxHp = 100) =>
        new(hp, maxHp, food ?? new Supply("food", 1000, Noon.AddHours(10)), ammo, spell);

    [Fact]
    public void DefaultsMatchPlan()
    {
        var s = new AlertSettings();
        Assert.Equal(TimeSpan.FromSeconds(30), s.Settle);
        Assert.Equal(TimeSpan.FromSeconds(30), s.Gap);
        Assert.Equal(TimeSpan.FromMinutes(30), s.SupplyOpenTime);
        Assert.Equal(TimeSpan.FromMinutes(45), s.SupplyResolveTime);
        Assert.Equal(TimeSpan.FromMinutes(5), s.SupplyArmTime);
        Assert.Equal(10, s.SupplyOpenQuantity);
        Assert.Equal(15, s.SupplyResolveQuantity);
        Assert.Equal(10, s.RuneResolveCasts);
        Assert.Equal(TimeSpan.FromSeconds(10), s.Idle);
        Assert.Equal(TimeSpan.FromSeconds(60), s.Farming);
        Assert.Equal(TimeSpan.FromHours(12), s.WineOpenTime);
        Assert.Equal(TimeSpan.FromHours(18), s.WineResolveTime);
        Assert.Equal(TimeSpan.FromMinutes(5), s.Ranching);
        Assert.Equal(5, s.BankOpenFree);
        Assert.Equal(8, s.BankResolveFree);
    }

    [Fact]
    public void ChangedSettingsAreUsed()
    {
        var custom = new AlertSettings { Settle = TimeSpan.FromSeconds(5), Idle = TimeSpan.FromSeconds(3), BankOpenFree = 2, BankResolveFree = 4 };
        var alerts = new Alerts("s1", custom);
        Assert.Empty(alerts.Update(Snap(Noon)));
        Assert.Empty(alerts.Update(Snap(Noon.AddSeconds(5))));

        Assert.Empty(alerts.Update(Snap(Noon.AddSeconds(6), action: null, bank: new BankInfo(7, 10)) with { Action = null }));
        IReadOnlyList<AlertEvent> opened = alerts.Update(Snap(Noon.AddSeconds(9), bank: new BankInfo(8, 10)) with { Action = null });
        Assert.Equal(["activity.idle", "bank.full"], opened.Select(e => e.Kind));
    }

    [Fact]
    public void FoodOpensWorsensAndResolvesOnceWithSameDedupeKey()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        AlertEvent warn = Assert.Single(alerts.Update(Snap(t, combat: Combat(food: new Supply("shrimp", 20, t.AddMinutes(30))))));
        Assert.Equal("combat.food_low", warn.Kind);
        Assert.Equal("warn", warn.Severity);
        Assert.Equal("open", warn.State);
        Assert.Equal("melvor-idle-2:Hero:food", warn.DedupeKey);

        // Still warn -> no duplicate.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), combat: Combat(food: new Supply("shrimp", 10, t.AddMinutes(10))))));

        // Worsens to 0 left -> error with same dedupe key.
        AlertEvent error = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), combat: Combat(food: new Supply("shrimp", 0, t.AddSeconds(10))))));
        Assert.Equal("error", error.Severity);
        Assert.Equal("open", error.State);
        Assert.Equal(warn.DedupeKey, error.DedupeKey);

        // Restocked above 45m and above 15 left -> resolves once with error severity.
        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(15), combat: Combat(food: new Supply("shrimp", 100, t.AddMinutes(60))))));
        Assert.Equal("error", resolved.Severity);
        Assert.Equal("resolved", resolved.State);
        Assert.Equal(warn.DedupeKey, resolved.DedupeKey);
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(20), combat: Combat(food: new Supply("shrimp", 100, t.AddMinutes(60))))));
    }

    [Fact]
    public void FoodCanOpenStraightAtErrorWhenNoneSelectedOrNoneLeft()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        AlertEvent noFood = Assert.Single(alerts.Update(Snap(t, combat: new CombatInfo(100, 100, null, null, null))));
        Assert.Equal("error", noFood.Severity);
        Assert.Equal("open", noFood.State);

        // Combat ends -> resolves with fight-ended title, not recovery title.
        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), combat: null)));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("error", resolved.Severity);
        Assert.Equal("The fight ended", resolved.Title);
    }

    [Fact]
    public void AmmoOpensWorsensAndResolvesWhenFightEndsOrWeaponNeedsNone()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        AlertEvent warn = Assert.Single(alerts.Update(Snap(t, combat: Combat(ammo: new Supply("arrows", 10)))));
        Assert.Equal("combat.ammo_low", warn.Kind);
        Assert.Equal("warn", warn.Severity);

        AlertEvent error = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), combat: Combat(ammo: new Supply("ammo_type", 0)))));
        Assert.Equal("error", error.Severity);
        Assert.Equal("open", error.State);
        Assert.Equal(warn.DedupeKey, error.DedupeKey);

        AlertEvent noAmmoNeeded = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), combat: Combat(ammo: null))));
        Assert.Equal("resolved", noAmmoNeeded.State);
        Assert.Equal("error", noAmmoNeeded.Severity);
        Assert.Equal("No ammo needed", noAmmoNeeded.Title);

        // Combat ending also resolves an open ammo alert with "The fight ended".
        Assert.Single(alerts.Update(Snap(t.AddSeconds(15), combat: Combat(ammo: new Supply("arrows", 5)))));
        AlertEvent fightEnded = Assert.Single(alerts.Update(Snap(t.AddSeconds(20), combat: null)));
        Assert.Equal("resolved", fightEnded.State);
        Assert.Equal("The fight ended", fightEnded.Title);
    }

    [Fact]
    public void RunesOpenWorsenAndResolve()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);
        var spellWarn = new SpellInfo("bolt", [
            new RuneSupply("air", 4, 200, t.AddMinutes(30)),
            new RuneSupply("mind", 1, 200, t.AddMinutes(60)),
        ]);

        AlertEvent warn = Assert.Single(alerts.Update(Snap(t, combat: Combat(spell: spellWarn))));
        Assert.Equal("combat.runes_low", warn.Kind);
        Assert.Equal("warn", warn.Severity);
        Assert.Equal("air", warn.Fields["item_id"]);

        var spellErr = new SpellInfo("bolt", [
            new RuneSupply("air", 4, 3, t),
            new RuneSupply("mind", 1, 200, t.AddMinutes(60)),
        ]);
        AlertEvent err = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), combat: Combat(spell: spellErr))));
        Assert.Equal("error", err.Severity);
        Assert.Equal(warn.DedupeKey, err.DedupeKey);

        var spellOk = new SpellInfo("bolt", [
            new RuneSupply("air", 4, 2000, t.AddMinutes(50)),
            new RuneSupply("mind", 1, 2000, t.AddMinutes(60)),
        ]);
        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), combat: Combat(spell: spellOk))));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("error", resolved.Severity);
        Assert.Equal("Runes are no longer low", resolved.Title);

        // No spell or spell with no rune costs also resolves an open rune alert.
        Assert.Single(alerts.Update(Snap(t.AddSeconds(15), combat: Combat(spell: spellErr))));
        AlertEvent noSpell = Assert.Single(alerts.Update(Snap(t.AddSeconds(20), combat: Combat(spell: null))));
        Assert.Equal("resolved", noSpell.State);
        Assert.Equal("No runes needed", noSpell.Title);

        Assert.Single(alerts.Update(Snap(t.AddSeconds(22), combat: Combat(spell: spellErr))));
        AlertEvent freeSpell = Assert.Single(alerts.Update(Snap(t.AddSeconds(24), combat: Combat(spell: new SpellInfo("free", [])))));
        Assert.Equal("resolved", freeSpell.State);
        Assert.Equal("No runes needed", freeSpell.Title);

        // Combat ending resolves an open rune alert as "The fight ended".
        Assert.Single(alerts.Update(Snap(t.AddSeconds(25), combat: Combat(spell: spellErr))));
        AlertEvent fightEnded = Assert.Single(alerts.Update(Snap(t.AddSeconds(30), combat: null)));
        Assert.Equal("resolved", fightEnded.State);
        Assert.Equal("The fight ended", fightEnded.Title);
    }

    [Fact]
    public void Point1_FoodAndAmmoWithUnknownTime()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        // Open at quantity 18 due to time <= 30m.
        Assert.Single(alerts.Update(Snap(t, combat: Combat(food: new Supply("shrimp", 18, t.AddMinutes(25))))));

        // Wake from sleep clears time to null, quantity unchanged (18 > 15) -> stays open.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), combat: Combat(food: new Supply("shrimp", 18, null)))));

        // Eating more (16 > 15) -> still stays open.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(10), combat: Combat(food: new Supply("shrimp", 16, null)))));

        // Restock same item above 18 (higher than last sent) -> resolves.
        Assert.Equal("resolved", Assert.Single(alerts.Update(Snap(t.AddSeconds(15), combat: Combat(food: new Supply("shrimp", 19, null))))).State);

        // Another item with > 15 and unknown time also resolves.
        Assert.Single(alerts.Update(Snap(t.AddSeconds(20), combat: Combat(ammo: new Supply("bronze", 10, null)))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(25), combat: Combat(ammo: new Supply("bronze", 15, null)))));
        Assert.Equal("resolved", Assert.Single(alerts.Update(Snap(t.AddSeconds(30), combat: Combat(ammo: new Supply("iron", 16, null))))).State);
    }

    [Fact]
    public void Point1_RunesWithUnknownTimeCheckScarcestCastsAndReportedRune()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        // Air is reported because it runs out first by time (qty 100 = 25 casts), mind has 50 casts.
        Assert.Single(alerts.Update(Snap(t, combat: Combat(spell: new SpellInfo("bolt", [
            new RuneSupply("air", 4, 100, t.AddMinutes(20)),
            new RuneSupply("mind", 1, 50, t.AddMinutes(50)),
        ])))));

        // Wake from sleep clears times -> air still 100 (> 10 casts) and mind 50 (> 10 casts),
        // but air was not restocked (100 not > 100) -> stays open!
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), combat: Combat(spell: new SpellInfo("bolt", [
            new RuneSupply("air", 4, 100, null),
            new RuneSupply("mind", 1, 50, null),
        ])))));

        // Mind restocked to 200 (mind is no longer scarcest; air has 25 casts) -> air still unchanged -> stays open!
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(10), combat: Combat(spell: new SpellInfo("bolt", [
            new RuneSupply("air", 4, 100, null),
            new RuneSupply("mind", 1, 200, null),
        ])))));

        // Air restocked to 104, mind dropped to 8 casts (<= 10) -> stays open because scarcest <= 10 casts!
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(15), combat: Combat(spell: new SpellInfo("bolt", [
            new RuneSupply("air", 4, 104, null),
            new RuneSupply("mind", 1, 8, null),
        ])))));

        // Mind restocked to 11 casts (> 10) and air is 104 (> 100) -> resolves!
        Assert.Equal("resolved", Assert.Single(alerts.Update(Snap(t.AddSeconds(20), combat: Combat(spell: new SpellInfo("bolt", [
            new RuneSupply("air", 4, 104, null),
            new RuneSupply("mind", 1, 11, null),
        ]))))).State);

        // Also resolves when the reported rune is no longer in the spell and scarcest > 10 casts.
        Assert.Single(alerts.Update(Snap(t.AddSeconds(25), combat: Combat(spell: new SpellInfo("bolt", [
            new RuneSupply("air", 4, 100, t.AddMinutes(20)),
            new RuneSupply("mind", 1, 50, t.AddMinutes(50)),
        ])))));
        Assert.Equal("resolved", Assert.Single(alerts.Update(Snap(t.AddSeconds(30), combat: Combat(spell: new SpellInfo("earth_bolt", [
            new RuneSupply("earth", 4, 44, null),
            new RuneSupply("mind", 1, 50, null),
        ]))))).State);
    }

    [Fact]
    public void Point2_GettingBetterWithoutResolvingSendsNothingAndKeepsWorseSeverity()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        AlertEvent error = Assert.Single(alerts.Update(Snap(t, combat: Combat(food: new Supply("shrimp", 0, t)))));
        Assert.Equal("error", error.Severity);

        // Restocked to 12 (warn level, still <= 15) -> sends nothing.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), combat: Combat(food: new Supply("shrimp", 12, null)))));

        // Falls back to 0 -> sends nothing (still at error).
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(10), combat: Combat(food: new Supply("shrimp", 0, null)))));

        // Restocked to 50 -> resolves with error severity!
        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(15), combat: Combat(food: new Supply("shrimp", 50, null)))));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("error", resolved.Severity);
    }

    [Fact]
    public void Point3_WineStaysOpenWhilePlotsAreEmptyEvenIfRestocked()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        AlertEvent info = Assert.Single(alerts.Update(Snap(t,
            farming: new FarmingInfo(0, 1, 0, 0, null, [new Supply("wine", 20, t.AddHours(12))]))));
        Assert.Equal("farming.wine_low", info.Kind);
        Assert.Equal("info", info.Severity);

        // Used up -> drops out with null RunsOutAt while plots are empty -> worsens to warn.
        AlertEvent warn = Assert.Single(alerts.Update(Snap(t.AddSeconds(5),
            farming: new FarmingInfo(0, 0, 0, 2, null, [new Supply("wine", 0, null)]))));
        Assert.Equal("warn", warn.Severity);
        Assert.Equal(info.DedupeKey, warn.DedupeKey);

        // Restocked in bank, still null RunsOutAt while plots are empty -> stays open!
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(10),
            farming: new FarmingInfo(0, 0, 0, 2, null, [new Supply("wine", 200, null)]))));

        // Plots planted and item no longer listed -> resolves as warn with neutral title.
        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(15),
            farming: new FarmingInfo(0, 2, 0, 0, null, []))));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("warn", resolved.Severity);
        Assert.Equal("No automation uses it now", resolved.Title);
        Assert.Equal("wine", resolved.Fields["item_id"]);
        Assert.Null(resolved.Fields["quantity"]);
    }

    [Fact]
    public void WineWithFewLeftBelowStepCostOpensAsWarnAndStaysOpen()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        // AutomationItems sets RunsOutAt == snapshot time when quantity < stepCost.
        AlertEvent warn = Assert.Single(alerts.Update(Snap(t,
            farming: new FarmingInfo(0, 1, 0, 0, null, [new Supply("wine", 3, t)]))));
        Assert.Equal("warn", warn.Severity);

        // Drops out with 3 left -> RunsOutAt == null -> stays open.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5),
            farming: new FarmingInfo(0, 0, 0, 1, null, [new Supply("wine", 3, null)]))));

        // Used again with > 18h -> resolves.
        Assert.Equal("resolved", Assert.Single(alerts.Update(Snap(t.AddSeconds(10),
            farming: new FarmingInfo(0, 1, 0, 0, null, [new Supply("wine", 100, t.AddHours(19))])))).State);
    }

    [Fact]
    public void WineResolveNamesTheItemThatOpenedTheAlert()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        AlertEvent opened = Assert.Single(alerts.Update(Snap(t, farming: new FarmingInfo(0, 2, 0, 0, null, [
            new Supply("wine_a", 500, t.AddHours(24)),
            new Supply("wine_b", 10, t.AddHours(10)),
        ]))));
        Assert.Equal("wine_b", opened.Fields["item_id"]);

        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), farming: new FarmingInfo(0, 2, 0, 0, null, [
            new Supply("wine_a", 500, t.AddHours(24)),
            new Supply("wine_b", 200, t.AddHours(30)),
        ]))));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("wine_b", resolved.Fields["item_id"]);
        Assert.Equal(200, resolved.Fields["quantity"]);
        Assert.Equal("Farming automation items are no longer low", resolved.Title);

        // If wine_b drops out of the list while wine_a remains > 18h, it resolves with the neutral title.
        Assert.Single(alerts.Update(Snap(t.AddSeconds(10), farming: new FarmingInfo(0, 2, 0, 0, null, [
            new Supply("wine_a", 500, t.AddHours(24)),
            new Supply("wine_b", 10, t.AddHours(10)),
        ]))));
        AlertEvent stopped = Assert.Single(alerts.Update(Snap(t.AddSeconds(15), farming: new FarmingInfo(0, 2, 0, 0, null, [
            new Supply("wine_a", 500, t.AddHours(24)),
        ]))));
        Assert.Equal("resolved", stopped.State);
        Assert.Equal("wine_b", stopped.Fields["item_id"]);
        Assert.Null(stopped.Fields["quantity"]);
        Assert.Equal("No automation uses it now", stopped.Title);
    }

    [Fact]
    public void ValuesMovingBackAndForthAcrossLimitsSendOneAlert()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        // Food quantity moving across 10 and 15 without crossing > 15.
        Assert.Single(alerts.Update(Snap(t, combat: Combat(food: new Supply("shrimp", 10, null)))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), combat: Combat(food: new Supply("shrimp", 11, null)))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(10), combat: Combat(food: new Supply("shrimp", 10, null)))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(15), combat: Combat(food: new Supply("shrimp", 15, null)))));
        Assert.Equal("resolved", Assert.Single(alerts.Update(Snap(t.AddSeconds(20), combat: Combat(food: new Supply("shrimp", 16, null))))).State);

        // Food time moving between 30m and 45m.
        DateTimeOffset t2 = t.AddSeconds(25);
        Assert.Single(alerts.Update(Snap(t2, combat: Combat(food: new Supply("shrimp", 100, t2.AddMinutes(30))))));
        Assert.Empty(alerts.Update(Snap(t2.AddSeconds(5), combat: Combat(food: new Supply("shrimp", 100, t2.AddSeconds(5).AddMinutes(40))))));
        Assert.Empty(alerts.Update(Snap(t2.AddSeconds(10), combat: Combat(food: new Supply("shrimp", 100, t2.AddSeconds(10).AddMinutes(25))))));
        Assert.Empty(alerts.Update(Snap(t2.AddSeconds(15), combat: Combat(food: new Supply("shrimp", 100, t2.AddSeconds(15).AddMinutes(45))))));
        Assert.Equal("resolved", Assert.Single(alerts.Update(Snap(t2.AddSeconds(20), combat: Combat(food: new Supply("shrimp", 100, t2.AddSeconds(20).AddMinutes(46)))))).State);

        // Wine moving between 12h and 18h.
        DateTimeOffset t3 = t2.AddSeconds(25);
        Assert.Single(alerts.Update(Snap(t3, farming: new FarmingInfo(0, 1, 0, 0, null, [new Supply("w", 10, t3.AddHours(12))]))));
        Assert.Empty(alerts.Update(Snap(t3.AddSeconds(5), farming: new FarmingInfo(0, 1, 0, 0, null, [new Supply("w", 10, t3.AddSeconds(5).AddHours(18))]))));
        Assert.Empty(alerts.Update(Snap(t3.AddSeconds(10), farming: new FarmingInfo(0, 1, 0, 0, null, [new Supply("w", 10, t3.AddSeconds(10).AddHours(11))]))));
        Assert.Equal("resolved", Assert.Single(alerts.Update(Snap(t3.AddSeconds(15), farming: new FarmingInfo(0, 1, 0, 0, null, [new Supply("w", 10, t3.AddSeconds(15).AddHours(19))])))).State);

        // Bank moving between 5 and 8 free slots.
        DateTimeOffset t4 = t3.AddSeconds(20);
        Assert.Single(alerts.Update(Snap(t4, bank: new BankInfo(195, 200))));
        Assert.Empty(alerts.Update(Snap(t4.AddSeconds(5), bank: new BankInfo(192, 200))));
        Assert.Empty(alerts.Update(Snap(t4.AddSeconds(10), bank: new BankInfo(195, 200))));
        Assert.Equal("resolved", Assert.Single(alerts.Update(Snap(t4.AddSeconds(15), bank: new BankInfo(191, 200)))).State);

        // Runes moving across 30m and 45m: 30, 40, 25, 45, then 46 minutes.
        DateTimeOffset t5 = t4.AddSeconds(20);
        SpellInfo RunesAt(DateTimeOffset at, int airMinutes) => new("bolt", [
            new RuneSupply("air", 4, 500, at.AddMinutes(airMinutes)),
            new RuneSupply("mind", 1, 500, at.AddMinutes(80)),
        ]);
        Assert.Single(alerts.Update(Snap(t5, combat: Combat(spell: RunesAt(t5, 30)))));
        Assert.Empty(alerts.Update(Snap(t5.AddSeconds(5), combat: Combat(spell: RunesAt(t5.AddSeconds(5), 40)))));
        Assert.Empty(alerts.Update(Snap(t5.AddSeconds(10), combat: Combat(spell: RunesAt(t5.AddSeconds(10), 25)))));
        Assert.Empty(alerts.Update(Snap(t5.AddSeconds(15), combat: Combat(spell: RunesAt(t5.AddSeconds(15), 45)))));
        Assert.Equal("resolved", Assert.Single(alerts.Update(Snap(t5.AddSeconds(20), combat: Combat(spell: RunesAt(t5.AddSeconds(20), 46))))).State);
    }

    [Fact]
    public void IdleFarmingAndRanchingWaitForFullDelayAndResolveOnRecovery()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        // Short breaks open nothing.
        Assert.Empty(alerts.Update(Snap(t, farming: new FarmingInfo(1, 0, 0, 0, null), ranching: new RanchingInfo(2, true, null)) with { Action = null }));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(9), farming: new FarmingInfo(1, 0, 0, 0, null), ranching: new RanchingInfo(2, true, null)) with { Action = null }));
        // Break reset:
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(10), farming: new FarmingInfo(0, 0, 0, 0, null), ranching: new RanchingInfo(2, false, null))));

        // Continuous idle 10s, farming 60s, ranching 5m.
        DateTimeOffset tStart = t.AddSeconds(15);
        for (int s = 0; s < 300; s += 5)
        {
            IReadOnlyList<AlertEvent> evs = alerts.Update(Snap(
                tStart.AddSeconds(s),
                farming: new FarmingInfo(2, 0, 0, 0, null),
                ranching: new RanchingInfo(3, true, null)) with
            { Action = null });

            if (s == 10) Assert.Equal("activity.idle", Assert.Single(evs).Kind);
            else if (s == 60) Assert.Equal("farming.ready", Assert.Single(evs).Kind);
            else Assert.Empty(evs);
        }

        IReadOnlyList<AlertEvent> ranch = alerts.Update(Snap(
            tStart.AddSeconds(300),
            farming: new FarmingInfo(2, 0, 0, 0, null),
            ranching: new RanchingInfo(3, true, null)) with
        { Action = null });
        Assert.Equal("ranching.attention", Assert.Single(ranch).Kind);

        // All three recover.
        IReadOnlyList<AlertEvent> resolved = alerts.Update(Snap(
            tStart.AddSeconds(305),
            farming: new FarmingInfo(0, 0, 0, 0, null),
            ranching: new RanchingInfo(3, false, null)));
        Assert.Equal(3, resolved.Count);
        Assert.All(resolved, e => Assert.Equal("resolved", e.State));
    }

    [Fact]
    public void BankOpensWorsensAndResolves()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        AlertEvent info = Assert.Single(alerts.Update(Snap(t, bank: new BankInfo(95, 100))));
        Assert.Equal("bank.full", info.Kind);
        Assert.Equal("info", info.Severity);

        AlertEvent warn = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), bank: new BankInfo(100, 100))));
        Assert.Equal("warn", warn.Severity);
        Assert.Equal(info.DedupeKey, warn.DedupeKey);

        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), bank: new BankInfo(91, 100))));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("warn", resolved.Severity);
    }

    [Fact]
    public void DeathEmitsEvenWhileSettlingAndSuppressesIdleUntilNextAction()
    {
        var alerts = new Alerts("s1");

        // Death during settling (or before any snapshot) still fires.
        AlertEvent lost = Assert.Single(alerts.Died(new Death(Noon, "Hero", "MelvorBase:Helm", 1)));
        Assert.Equal("combat.death", lost.Kind);
        Assert.Equal("error", lost.Severity);
        Assert.Null(lost.DedupeKey);
        Assert.Null(lost.State);
        Assert.Equal("Died, lost 1 MelvorBase:Helm", lost.Title);

        // Settle with an action, then die with nothing lost.
        Assert.Empty(alerts.Update(Snap(Noon)));
        Assert.Empty(alerts.Update(Snap(Noon.AddSeconds(30))));

        AlertEvent nothing = Assert.Single(alerts.Died(new Death(Noon.AddSeconds(35), "Hero")));
        Assert.Equal("Died, lost nothing", nothing.Title);
        Assert.Null(nothing.Fields["item_id"]);
        Assert.Null(nothing.Fields["quantity"]);

        // No idle alert follows death even after 30 s with no action.
        for (int s = 40; s <= 70; s += 5)
            Assert.Empty(alerts.Update(Snap(Noon.AddSeconds(s)) with { Action = null }));

        // Once an action starts and stops, idle opens after 10 s.
        Assert.Empty(alerts.Update(Snap(Noon.AddSeconds(75))));
        Assert.Empty(alerts.Update(Snap(Noon.AddSeconds(80)) with { Action = null }));
        Assert.Equal("activity.idle", Assert.Single(alerts.Update(Snap(Noon.AddSeconds(90)) with { Action = null })).Kind);
    }

    [Fact]
    public void NothingOpensWhileSettlingAfterGapOrClockSetBackAndWaitsAreCleared()
    {
        var alerts = new Alerts("s1");

        // During first 30s, even critical conditions and actions are ignored.
        Assert.Empty(alerts.Update(Snap(Noon, bank: new BankInfo(100, 100))));
        Assert.Empty(alerts.Update(Snap(Noon.AddSeconds(29), bank: new BankInfo(100, 100)) with { Action = null }));
        // At 30s: settled, action is null, _actionSeen is false (since settling snapshot action wasn't counted), bank opens.
        AlertEvent bank = Assert.Single(alerts.Update(Snap(Noon.AddSeconds(30), bank: new BankInfo(100, 100)) with { Action = null }));
        Assert.Equal("bank.full", bank.Kind);

        // See an action, start a farming wait (25s) and idle wait (0s), then gap > 30s.
        Assert.Empty(alerts.Update(Snap(Noon.AddSeconds(35))));
        Assert.Empty(alerts.Update(Snap(Noon.AddSeconds(40), farming: new FarmingInfo(1, 0, 0, 0, null))));
        Assert.Empty(alerts.Update(Snap(Noon.AddSeconds(65), farming: new FarmingInfo(1, 0, 0, 0, null)) with { Action = null }));

        // Gap of 35s (> 30s): clears waits, keeps open bank alert and _actionSeen, starts 30s settling.
        DateTimeOffset wake = Noon.AddSeconds(100);
        Assert.Empty(alerts.Update(Snap(wake, bank: new BankInfo(80, 100)))); // would resolve bank if not settling
        Assert.Empty(alerts.Update(Snap(wake.AddSeconds(29), bank: new BankInfo(80, 100))));

        // At wake + 30s: bank resolves (kept across gap!), farming wait starts fresh, _actionSeen was kept so idle starts fresh.
        DateTimeOffset settled = wake.AddSeconds(30);
        IReadOnlyList<AlertEvent> atSettled = alerts.Update(Snap(settled, bank: new BankInfo(80, 100), farming: new FarmingInfo(1, 0, 0, 0, null)) with { Action = null });
        Assert.Equal("resolved", Assert.Single(atSettled).State);
        Assert.Equal("activity.idle", Assert.Single(alerts.Update(Snap(settled.AddSeconds(10), bank: new BankInfo(80, 100), farming: new FarmingInfo(1, 0, 0, 0, null)) with { Action = null })).Kind);
        // Farming still needs the full 60s from settled because the earlier 25s wait was cleared.
        Assert.Empty(alerts.Update(Snap(settled.AddSeconds(40), bank: new BankInfo(80, 100), farming: new FarmingInfo(1, 0, 0, 0, null)) with { Action = null }));
        Assert.Equal("farming.ready", Assert.Single(alerts.Update(Snap(settled.AddSeconds(60), bank: new BankInfo(80, 100), farming: new FarmingInfo(1, 0, 0, 0, null)) with { Action = null })).Kind);

        // Clock set back restarts settling and clears waits.
        DateTimeOffset back = settled.AddSeconds(5);
        Assert.Empty(alerts.Update(Snap(back, bank: new BankInfo(100, 100)) with { Action = null }));
        Assert.Empty(alerts.Update(Snap(back.AddSeconds(25), bank: new BankInfo(100, 100)) with { Action = null }));
        Assert.Equal("bank.full", Assert.Single(alerts.Update(Snap(back.AddSeconds(30), bank: new BankInfo(100, 100)) with { Action = null })).Kind);
    }

    [Fact]
    public void ClosingOrChangingCharacterResolvesOpenAlertsAndResetsSettlingAndActionSeen()
    {
        Alerts alerts = SettledAlerts(character: "Alice");
        DateTimeOffset t = Noon.AddSeconds(35);

        Assert.Single(alerts.Update(Snap(t, character: "Alice", bank: new BankInfo(100, 100))));
        // Open idle too so we verify its closed title is not "Action started".
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), character: "Alice", bank: new BankInfo(100, 100)) with { Action = null }));
        Assert.Equal("activity.idle", Assert.Single(alerts.Update(Snap(t.AddSeconds(15), character: "Alice", bank: new BankInfo(100, 100)) with { Action = null })).Kind);

        // Same character reopened 8 seconds after last snapshot (via Closed):
        IReadOnlyList<AlertEvent> closed = alerts.Closed(t.AddSeconds(18));
        Assert.Equal(2, closed.Count);
        Assert.All(closed, e =>
        {
            Assert.Equal("resolved", e.State);
            Assert.Equal("Character closed", e.Title);
        });
        Assert.Equal(["melvor-idle-2:Alice:idle", "melvor-idle-2:Alice:bank"], closed.Select(e => e.DedupeKey));

        // Reopened at t + 23s (only 8s after last snapshot!): must settle for 30s and _actionSeen is false.
        DateTimeOffset reopen = t.AddSeconds(23);
        Assert.Empty(alerts.Update(Snap(reopen, character: "Alice", bank: new BankInfo(100, 100)) with { Action = null }));
        Assert.Empty(alerts.Update(Snap(reopen.AddSeconds(25), character: "Alice", bank: new BankInfo(100, 100)) with { Action = null }));
        // At reopen + 30s: settled, bank opens, idle does NOT open because actionSeen was cleared.
        AlertEvent bankReopened = Assert.Single(alerts.Update(Snap(reopen.AddSeconds(30), character: "Alice", bank: new BankInfo(100, 100)) with { Action = null }));
        Assert.Equal("bank.full", bankReopened.Kind);

        // Another character opened 8 seconds after last snapshot (without Closed): resolves Alice and settles Bob for 30s.
        DateTimeOffset switchAt = reopen.AddSeconds(38);
        AlertEvent aliceResolved = Assert.Single(alerts.Update(Snap(switchAt, character: "Bob", bank: new BankInfo(100, 100))));
        Assert.Equal("resolved", aliceResolved.State);
        Assert.Equal("melvor-idle-2:Alice:bank", aliceResolved.DedupeKey);
        Assert.Equal("Character closed", aliceResolved.Title);

        Assert.Empty(alerts.Update(Snap(switchAt.AddSeconds(25), character: "Bob", bank: new BankInfo(100, 100))));
        AlertEvent bobBank = Assert.Single(alerts.Update(Snap(switchAt.AddSeconds(30), character: "Bob", bank: new BankInfo(100, 100))));
        Assert.Equal("melvor-idle-2:Bob:bank", bobBank.DedupeKey);
    }

    [Fact]
    public void NegativeChecksAndPayloadConstraints()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        // Unknown runs_out_at alone, low HP with plenty of food, and null optional sections open nothing.
        var combat = new CombatInfo(
            1, 1000,
            new Supply("shrimp", 100, null),
            new Supply("arrows", 100, null),
            new SpellInfo("bolt", [new RuneSupply("air", 4, 100, null)]));
        Assert.Empty(alerts.Update(Snap(t, combat: combat, farming: null, ranching: null, bank: null)));

        // Trigger every alert type (stepping <= 30s so settling does not restart) and check all kinds, severities, keys, and constraints.
        var all = new List<AlertEvent>();
        for (int s = 5; s <= 305; s += 10)
        {
            all.AddRange(alerts.Update(Snap(t.AddSeconds(s),
                combat: new CombatInfo(10, 100, null, new Supply("a", 0), new SpellInfo("s", [new RuneSupply("r", 4, 0)])),
                farming: new FarmingInfo(1, 0, 0, 0, null, [new Supply("w", 0, null)]),
                ranching: new RanchingInfo(1, true, null),
                bank: new BankInfo(10, 10)) with
            { Action = null }));
        }
        all.AddRange(alerts.Died(new Death(t.AddSeconds(306), "Hero")));

        var expected = new (string Kind, string Severity, string? DedupeKey)[]
        {
            ("combat.food_low", "error", "melvor-idle-2:Hero:food"),
            ("combat.ammo_low", "error", "melvor-idle-2:Hero:ammo"),
            ("combat.runes_low", "error", "melvor-idle-2:Hero:runes"),
            ("farming.wine_low", "warn", "melvor-idle-2:Hero:wine"),
            ("bank.full", "warn", "melvor-idle-2:Hero:bank"),
            ("activity.idle", "warn", "melvor-idle-2:Hero:idle"),
            ("farming.ready", "info", "melvor-idle-2:Hero:farming"),
            ("ranching.attention", "info", "melvor-idle-2:Hero:ranching"),
            ("combat.death", "error", null),
        };
        Assert.Equal(expected, all.Select(e => (e.Kind, e.Severity, e.DedupeKey)).ToArray());

        foreach (AlertEvent ev in all)
        {
            Assert.NotEqual("critical", ev.Severity);
            JsonElement json = JsonSerializer.SerializeToElement(ev, Wire.Options);
            Assert.False(json.TryGetProperty("needs_action", out _));
        }
    }

    [Fact]
    public void AlertsAreUnchangedByActionSkills()
    {
        IReadOnlyList<AlertEvent> Run(bool withSkills)
        {
            IReadOnlyList<SkillInfo>? skills = withSkills
                ? [new SkillInfo("MelvorBase:Woodcutting", "Woodcutting", 34, 810, 1245, 3600, Noon.AddMinutes(20))]
                : null;
            var alerts = new Alerts("s1");
            var emitted = new List<AlertEvent>();

            void Step(DateTimeOffset at, BankInfo bank) =>
                emitted.AddRange(alerts.Update(Snap(at, action: new ActionInfo("MelvorBase:Woodcutting", "Oak", skills), bank: bank)));

            Step(Noon, new BankInfo(100, 200));
            Step(Noon.AddSeconds(30), new BankInfo(100, 200));
            Step(Noon.AddSeconds(35), new BankInfo(196, 200));
            Step(Noon.AddSeconds(40), new BankInfo(180, 200));
            return emitted;
        }

        JsonElement without = JsonSerializer.SerializeToElement(Run(false), Wire.Options);
        JsonElement with = JsonSerializer.SerializeToElement(Run(true), Wire.Options);
        Assert.Equal(2, without.GetArrayLength());
        Assert.True(JsonElement.DeepEquals(without, with));
    }

    static UsedSupply Trap(
        long quantity, DateTimeOffset? runsOutAt,
        string id = "MelvorBase:Trap", string name = "Reinforced Snare", string kind = "item") =>
        new(id, name, kind, quantity, runsOutAt);

    static Snapshot HuntSnap(
        DateTimeOffset at, string character = "Hero", string skillId = "MelvorBase:Hunting",
        string target = "Crimson Bear", params UsedSupply[] supplies) =>
        Snap(at, character: character, action: new ActionInfo(skillId, target, null, supplies));

    static void StepWithoutAlert(Alerts alerts, ref DateTimeOffset t, TimeSpan duration, Func<DateTimeOffset, Snapshot> make)
    {
        DateTimeOffset end = t + duration;
        while (t < end)
        {
            TimeSpan step = end - t > TimeSpan.FromSeconds(20) ? TimeSpan.FromSeconds(20) : end - t;
            t += step;
            Assert.Empty(alerts.Update(make(t)));
        }
    }

    static void ArmTrap(Alerts alerts, ref DateTimeOffset t, string id = "MelvorBase:Trap", string name = "Reinforced Snare")
    {
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: Trap(500, t.AddMinutes(60), id, name))));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(5),
            at => HuntSnap(at, supplies: Trap(500, at.AddMinutes(60), id, name)));
    }

    [Fact]
    public void SupplyArmsAtFiveMinutesAndNotFourFiftyNine()
    {
        // Control: 5 minutes over 45m -> drops to 30m -> opens.
        Alerts control = SettledAlerts();
        DateTimeOffset ct = Noon.AddSeconds(35);
        ArmTrap(control, ref ct);
        AlertEvent opened = Assert.Single(control.Update(HuntSnap(ct.AddSeconds(20), supplies: Trap(20, ct.AddSeconds(20).AddMinutes(30)))));
        Assert.Equal("activity.supply_low", opened.Kind);

        // Test: 4 minutes 59 seconds over 45m -> drops to 30m and stays <= 30m -> never opens.
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: Trap(500, t.AddMinutes(60)))));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59),
            at => HuntSnap(at, supplies: Trap(500, at.AddMinutes(60))));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(10),
            at => HuntSnap(at, supplies: Trap(20, at.AddMinutes(25))));
    }

    public enum WaitBreak { NearerTime, UnknownTime, NotListed }

    [Theory]
    [InlineData(WaitBreak.NearerTime)]
    [InlineData(WaitBreak.UnknownTime)]
    [InlineData(WaitBreak.NotListed)]
    public void SupplyBreakInWaitRestartsArming(WaitBreak kind)
    {
        // Control: uninterrupted 5m over 45m opens on drop.
        Alerts control = SettledAlerts();
        DateTimeOffset ct = Noon.AddSeconds(35);
        ArmTrap(control, ref ct);
        Assert.Single(control.Update(HuntSnap(ct.AddSeconds(20), supplies: Trap(20, ct.AddSeconds(20).AddMinutes(30)))));

        // Broken wait: 3m over 45m, 1 snapshot break, then another 1m40s (total 5m from start, <5m since restart) -> does NOT open!
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: Trap(500, t.AddMinutes(60)))));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(3),
            at => HuntSnap(at, supplies: Trap(500, at.AddMinutes(60))));

        t = t.AddSeconds(20);
        Snapshot breakSnap = kind switch
        {
            WaitBreak.NearerTime => HuntSnap(t, supplies: Trap(500, t.AddMinutes(40))),
            WaitBreak.UnknownTime => HuntSnap(t, supplies: Trap(500, null)),
            WaitBreak.NotListed => HuntSnap(t),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        Assert.Empty(alerts.Update(breakSnap));

        // Resume wait: 4m40s from restart is not armed yet.
        t = t.AddSeconds(20);
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: Trap(500, t.AddMinutes(60)))));
        DateTimeOffset restart = t;
        StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(40),
            at => HuntSnap(at, supplies: Trap(500, at.AddMinutes(60))));
        Assert.Empty(alerts.Update(HuntSnap(t.AddSeconds(20), supplies: Trap(20, t.AddSeconds(20).AddMinutes(30)))));

        // Re-arm for full 5m from a fresh >45m wait -> now opens.
        t = t.AddSeconds(40);
        ArmTrap(alerts, ref t);
        Assert.Single(alerts.Update(HuntSnap(t.AddSeconds(20), supplies: Trap(20, t.AddSeconds(20).AddMinutes(30)))));
        _ = restart;
    }

    [Fact]
    public void SupplyBatchStartingAtFortyMinutesNeverAlerts()
    {
        // Control: starting at 46m for 5m then dropping to 30m opens.
        Alerts control = SettledAlerts();
        DateTimeOffset ct = Noon.AddSeconds(35);
        Assert.Empty(control.Update(HuntSnap(ct, supplies: Trap(500, ct.AddMinutes(46)))));
        StepWithoutAlert(control, ref ct, TimeSpan.FromMinutes(5),
            at => HuntSnap(at, supplies: Trap(500, at.AddMinutes(46))));
        Assert.Single(control.Update(HuntSnap(ct.AddSeconds(20), supplies: Trap(20, ct.AddSeconds(20).AddMinutes(30)))));

        // Test: starting at 40m and running down over 35m (stepping every 20s) never opens.
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);
        DateTimeOffset runsOut = t.AddMinutes(40);
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: Trap(40, runsOut))));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(35),
            at => HuntSnap(at, supplies: Trap(Math.Max(1, (long)(runsOut - at).TotalMinutes), runsOut)));
    }

    [Fact]
    public void SupplyOpensOnceAndMovesAcrossLimits()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);
        ArmTrap(alerts, ref t);

        // Drops to 30m -> opens once.
        t = t.AddSeconds(20);
        AlertEvent opened = Assert.Single(alerts.Update(HuntSnap(t, supplies: Trap(20, t.AddMinutes(30)))));
        Assert.Equal("activity.supply_low", opened.Kind);
        Assert.Equal("warn", opened.Severity);
        Assert.Equal("open", opened.State);
        Assert.Equal("melvor-idle-2:Hero:supply", opened.DedupeKey);
        Assert.Equal("Low Reinforced Snare: 20 left", opened.Title);
        Assert.Equal("Hero", opened.Fields["character"]);
        Assert.Equal("MelvorBase:Trap", opened.Fields["item_id"]);
        Assert.Equal("Reinforced Snare", opened.Fields["item"]);
        Assert.Equal(20L, opened.Fields["quantity"]);
        Assert.Equal(t.AddMinutes(30), opened.Fields["runs_out_at"]);

        // Down to 20m, up to 40m, down to 25m, up to 45m exact -> sends nothing.
        foreach (int mins in new[] { 20, 40, 25, 45 })
        {
            t = t.AddSeconds(20);
            Assert.Empty(alerts.Update(HuntSnap(t, supplies: Trap(25, t.AddMinutes(mins)))));
        }

        // Over 45m (45m + 1s) -> resolves once.
        t = t.AddSeconds(20);
        DateTimeOffset recoveredAt = t.AddMinutes(45).AddSeconds(1);
        AlertEvent resolved = Assert.Single(alerts.Update(HuntSnap(t, supplies: Trap(500, recoveredAt))));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("warn", resolved.Severity);
        Assert.Equal(opened.DedupeKey, resolved.DedupeKey);
        Assert.Equal("Reinforced Snare is no longer low", resolved.Title);
        Assert.Equal("MelvorBase:Trap", resolved.Fields["item_id"]);
        Assert.Equal("Reinforced Snare", resolved.Fields["item"]);
        Assert.Equal(500L, resolved.Fields["quantity"]);
        Assert.Equal(recoveredAt, resolved.Fields["runs_out_at"]);

        // Opening disarmed the item: dropping back to 25m immediately does not re-open.
        t = t.AddSeconds(20);
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: Trap(15, t.AddMinutes(25)))));
    }

    [Fact]
    public void SupplyUnknownTimeNeitherOpensNorResolvesAndMissingItemResolves()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);
        ArmTrap(alerts, ref t);

        // Armed item with null time does not open.
        t = t.AddSeconds(20);
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: Trap(20, null))));

        // Re-arm and open.
        t = t.AddSeconds(20);
        ArmTrap(alerts, ref t);
        t = t.AddSeconds(20);
        Assert.Single(alerts.Update(HuntSnap(t, supplies: Trap(20, t.AddMinutes(25)))));

        // Unknown time does not resolve an open alert.
        t = t.AddSeconds(20);
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: Trap(20, null))));

        // No longer listed -> resolves with "<name> is no longer used" and null quantity/runs_out_at.
        t = t.AddSeconds(20);
        AlertEvent resolved = Assert.Single(alerts.Update(HuntSnap(t)));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("Reinforced Snare is no longer used", resolved.Title);
        Assert.Equal("MelvorBase:Trap", resolved.Fields["item_id"]);
        Assert.Equal("Reinforced Snare", resolved.Fields["item"]);
        Assert.Null(resolved.Fields["quantity"]);
        Assert.Null(resolved.Fields["runs_out_at"]);

        // Null supplies list is treated as empty and also resolves as no longer used.
        t = t.AddSeconds(20);
        ArmTrap(alerts, ref t);
        t = t.AddSeconds(20);
        Assert.Single(alerts.Update(HuntSnap(t, supplies: Trap(10, t.AddMinutes(15)))));
        t = t.AddSeconds(20);
        AlertEvent fromNull = Assert.Single(alerts.Update(Snap(t, action: new ActionInfo("MelvorBase:Hunting", "Crimson Bear", null, null))));
        Assert.Equal("Reinforced Snare is no longer used", fromNull.Title);
    }

    public enum ActivityEnd { Stop, ChangeSkill, ChangeTarget, ChangeCharacter }

    [Theory]
    [InlineData(ActivityEnd.Stop)]
    [InlineData(ActivityEnd.ChangeSkill)]
    [InlineData(ActivityEnd.ChangeTarget)]
    [InlineData(ActivityEnd.ChangeCharacter)]
    public void SupplyActivityEndOrChangeResolvesAndDisarms(ActivityEnd end)
    {
        // Control: keeping the same action keeps the item armed and opens at 30m.
        Alerts control = SettledAlerts();
        DateTimeOffset ct = Noon.AddSeconds(35);
        ArmTrap(control, ref ct);
        Assert.Single(control.Update(HuntSnap(ct.AddSeconds(20), supplies: Trap(20, ct.AddSeconds(20).AddMinutes(30)))));

        // Case A: open alert resolves with expected title and fields.
        Alerts openCase = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);
        ArmTrap(openCase, ref t);
        t = t.AddSeconds(20);
        Assert.Single(openCase.Update(HuntSnap(t, supplies: Trap(20, t.AddMinutes(25)))));

        t = t.AddSeconds(20);
        Snapshot endedSnap = end switch
        {
            ActivityEnd.Stop => Snap(t) with { Action = null },
            ActivityEnd.ChangeSkill => HuntSnap(t, skillId: "MelvorBase:Fishing", supplies: Trap(20, t.AddMinutes(25))),
            ActivityEnd.ChangeTarget => HuntSnap(t, target: "Polar Bear", supplies: Trap(20, t.AddMinutes(25))),
            ActivityEnd.ChangeCharacter => HuntSnap(t, character: "Bob", supplies: Trap(20, t.AddMinutes(25))),
            _ => throw new ArgumentOutOfRangeException(nameof(end)),
        };
        AlertEvent resolved = Assert.Single(openCase.Update(endedSnap));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal(end == ActivityEnd.ChangeCharacter ? "Character closed" : "The activity ended", resolved.Title);
        Assert.Null(resolved.Fields["quantity"]);
        Assert.Null(resolved.Fields["runs_out_at"]);
        if (end == ActivityEnd.ChangeCharacter)
        {
            Assert.Null(resolved.Fields["item_id"]);
            Assert.Null(resolved.Fields["item"]);
        }
        else
        {
            Assert.Equal("MelvorBase:Trap", resolved.Fields["item_id"]);
            Assert.Equal("Reinforced Snare", resolved.Fields["item"]);
        }

        // Case B: armed item is disarmed by the change, so dropping to 30m opens nothing.
        Alerts disarmCase = SettledAlerts();
        DateTimeOffset dt = Noon.AddSeconds(35);
        ArmTrap(disarmCase, ref dt);
        dt = dt.AddSeconds(20);
        switch (end)
        {
            case ActivityEnd.Stop:
                Assert.Empty(disarmCase.Update(Snap(dt) with { Action = null }));
                dt = dt.AddSeconds(20);
                // Even resuming the same hunt does not restore arming.
                Assert.Empty(disarmCase.Update(HuntSnap(dt, supplies: Trap(20, dt.AddMinutes(25)))));
                break;
            case ActivityEnd.ChangeSkill:
                Assert.Empty(disarmCase.Update(HuntSnap(dt, skillId: "MelvorBase:Fishing", supplies: Trap(20, dt.AddMinutes(25)))));
                break;
            case ActivityEnd.ChangeTarget:
                Assert.Empty(disarmCase.Update(HuntSnap(dt, target: "Polar Bear", supplies: Trap(20, dt.AddMinutes(25)))));
                break;
            case ActivityEnd.ChangeCharacter:
                Assert.Empty(disarmCase.Update(HuntSnap(dt, character: "Bob", supplies: Trap(500, dt.AddMinutes(60)))));
                // Settle Bob for 30s without gaps, then drop to 25m -> nothing opens.
                StepWithoutAlert(disarmCase, ref dt, TimeSpan.FromSeconds(30),
                    at => HuntSnap(at, character: "Bob", supplies: Trap(500, at.AddMinutes(60))));
                Assert.Empty(disarmCase.Update(HuntSnap(dt.AddSeconds(20), character: "Bob", supplies: Trap(20, dt.AddSeconds(20).AddMinutes(25)))));
                break;
        }

        // Closing explicitly also resolves open supply alert with "Character closed".
        AlertEvent closed = Assert.Single(control.Closed(ct.AddSeconds(25)));
        Assert.Equal("resolved", closed.State);
        Assert.Equal("Character closed", closed.Title);
        Assert.Null(closed.Fields["item_id"]);
        Assert.Null(closed.Fields["item"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SupplyGapAndClockSetBackDisarmAfterSettling(bool isGap)
    {
        // Control: continuous 20s steps from armed state open at 25m.
        Alerts control = SettledAlerts();
        DateTimeOffset ct = Noon.AddSeconds(35);
        ArmTrap(control, ref ct);
        StepWithoutAlert(control, ref ct, TimeSpan.FromSeconds(30),
            at => HuntSnap(at, supplies: Trap(500, at.AddMinutes(60))));
        Assert.Single(control.Update(HuntSnap(ct.AddSeconds(20), supplies: Trap(20, ct.AddSeconds(20).AddMinutes(25)))));

        // Test: gap (> 30s) or clock set-back disarms; drive past 30s settling before asserting nothing opens.
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);
        ArmTrap(alerts, ref t);

        t = isGap ? t.AddSeconds(35) : t.AddSeconds(-5);
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: Trap(20, t.AddMinutes(25)))));
        // Settle for 30s (at 20m -> cannot re-arm while settling or below 45m).
        StepWithoutAlert(alerts, ref t, TimeSpan.FromSeconds(30),
            at => HuntSnap(at, supplies: Trap(20, at.AddMinutes(25))));
        // Now settled -> still nothing opens!
        Assert.Empty(alerts.Update(HuntSnap(t.AddSeconds(20), supplies: Trap(20, t.AddSeconds(20).AddMinutes(25)))));
    }

    [Fact]
    public void SupplyGapKeepsOpenAlertAndResolvesIfActivityChangedDuringGap()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);
        ArmTrap(alerts, ref t);
        t = t.AddSeconds(20);
        Assert.Single(alerts.Update(HuntSnap(t, supplies: Trap(20, t.AddMinutes(25)))));

        // Gap of 40s with the same activity -> settles for 30s, keeps alert open, then resolves when > 45m.
        t = t.AddSeconds(40);
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: Trap(20, t.AddMinutes(25)))));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromSeconds(30),
            at => HuntSnap(at, supplies: Trap(20, at.AddMinutes(25))));
        Assert.Single(alerts.Update(HuntSnap(t.AddSeconds(20), supplies: Trap(500, t.AddSeconds(20).AddMinutes(60)))));

        // Open again, then gap while activity target changed -> resolves with "The activity ended" right after settling!
        t = t.AddSeconds(40);
        ArmTrap(alerts, ref t);
        t = t.AddSeconds(20);
        Assert.Single(alerts.Update(HuntSnap(t, supplies: Trap(20, t.AddMinutes(25)))));

        t = t.AddSeconds(40);
        Assert.Empty(alerts.Update(HuntSnap(t, target: "Polar Bear", supplies: Trap(20, t.AddMinutes(25)))));
        Assert.Empty(alerts.Update(HuntSnap(t.AddSeconds(20), target: "Polar Bear", supplies: Trap(20, t.AddSeconds(20).AddMinutes(25)))));
        AlertEvent ended = Assert.Single(alerts.Update(HuntSnap(t.AddSeconds(30), target: "Polar Bear", supplies: Trap(20, t.AddSeconds(30).AddMinutes(25)))));
        Assert.Equal("resolved", ended.State);
        Assert.Equal("The activity ended", ended.Title);
    }

    [Fact]
    public void SupplyTwoArmedItemsOpenSoonestAndSecondOpensNextSnapshot()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: [
            Trap(500, t.AddMinutes(60), "MelvorBase:TrapA", "Trap A"),
            Trap(500, t.AddMinutes(60), "MelvorBase:TrapB", "Trap B"),
        ])));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(5), at => HuntSnap(at, supplies: [
            Trap(500, at.AddMinutes(60), "MelvorBase:TrapA", "Trap A"),
            Trap(500, at.AddMinutes(60), "MelvorBase:TrapB", "Trap B"),
        ]));

        // Both drop within 30m: Trap B is sooner (20m vs 25m) -> only Trap B opens.
        t = t.AddSeconds(20);
        AlertEvent first = Assert.Single(alerts.Update(HuntSnap(t, supplies: [
            Trap(15, t.AddMinutes(25), "MelvorBase:TrapA", "Trap A"),
            Trap(10, t.AddMinutes(20), "MelvorBase:TrapB", "Trap B"),
        ])));
        Assert.Equal("MelvorBase:TrapB", first.Fields["item_id"]);

        // Still open for Trap B -> Trap A waits.
        t = t.AddSeconds(20);
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: [
            Trap(15, t.AddMinutes(25), "MelvorBase:TrapA", "Trap A"),
            Trap(10, t.AddMinutes(20), "MelvorBase:TrapB", "Trap B"),
        ])));

        // Trap B resolves -> Trap A does NOT open in the same snapshot.
        t = t.AddSeconds(20);
        AlertEvent resolved = Assert.Single(alerts.Update(HuntSnap(t, supplies: [
            Trap(15, t.AddMinutes(25), "MelvorBase:TrapA", "Trap A"),
            Trap(500, t.AddMinutes(60), "MelvorBase:TrapB", "Trap B"),
        ])));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("MelvorBase:TrapB", resolved.Fields["item_id"]);

        // Next snapshot -> now Trap A opens.
        t = t.AddSeconds(20);
        AlertEvent second = Assert.Single(alerts.Update(HuntSnap(t, supplies: [
            Trap(15, t.AddMinutes(25), "MelvorBase:TrapA", "Trap A"),
            Trap(500, t.AddMinutes(60), "MelvorBase:TrapB", "Trap B"),
        ])));
        Assert.Equal("open", second.State);
        Assert.Equal("MelvorBase:TrapA", second.Fields["item_id"]);
    }

    [Fact]
    public void SupplyLargeCurrencyQuantityAndUnchangedFoodAlert()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);
        long large = 5_000_000_000L;
        Assert.Empty(alerts.Update(HuntSnap(t, supplies: Trap(large, t.AddMinutes(60), "MelvorBase:Prayer", "Prayer Points", "currency"))));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(5),
            at => HuntSnap(at, supplies: Trap(large, at.AddMinutes(60), "MelvorBase:Prayer", "Prayer Points", "currency")));

        t = t.AddSeconds(20);
        AlertEvent opened = Assert.Single(alerts.Update(HuntSnap(t, supplies: Trap(large, t.AddMinutes(25), "MelvorBase:Prayer", "Prayer Points", "currency"))));
        Assert.Equal($"Low Prayer Points: {large} left", opened.Title);
        Assert.Equal(large, opened.Fields["quantity"]);

        // Food alert events are unchanged when action.supplies holds non-alerting items.
        IReadOnlyList<AlertEvent> RunFood(bool withSupplies)
        {
            var a = new Alerts("s1");
            var evs = new List<AlertEvent>();
            UsedSupply[]? sup = withSupplies ? [Trap(100, Noon.AddMinutes(35))] : null;
            void Step(DateTimeOffset at, Supply food) =>
                evs.AddRange(a.Update(Snap(at, action: new ActionInfo("MelvorBase:Combat", "Goblin", null, sup), combat: Combat(food: food))));
            Step(Noon, new Supply("shrimp", 100, Noon.AddHours(5)));
            Step(Noon.AddSeconds(30), new Supply("shrimp", 100, Noon.AddHours(5)));
            Step(Noon.AddSeconds(35), new Supply("shrimp", 18, Noon.AddSeconds(35).AddMinutes(25)));
            Step(Noon.AddSeconds(40), new Supply("shrimp", 0, Noon.AddSeconds(40)));
            Step(Noon.AddSeconds(45), new Supply("shrimp", 200, Noon.AddSeconds(45).AddMinutes(60)));
            return evs;
        }

        JsonElement without = JsonSerializer.SerializeToElement(RunFood(false), Wire.Options);
        JsonElement with = JsonSerializer.SerializeToElement(RunFood(true), Wire.Options);
        Assert.Equal(3, without.GetArrayLength());
        Assert.True(JsonElement.DeepEquals(without, with));
    }
}
