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
        BankInfo? bank = null,
        StoppedInfo? stopped = null) =>
        new(at, "running", character, action ?? new ActionInfo("MelvorBase:Woodcutting", "Oak"), combat, farming, ranching, bank, stopped);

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
        Assert.Equal(["activity.idle", "bank.nearly_full"], opened.Select(e => e.Kind));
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

        // Worsens to 0 left -> resolves food and opens food_out with its own dedupe key.
        IReadOnlyList<AlertEvent> outEvents = alerts.Update(Snap(t.AddSeconds(10), combat: Combat(food: new Supply("shrimp", 0, t.AddSeconds(10)))));
        Assert.Equal(2, outEvents.Count);
        Assert.Equal("resolved", outEvents[0].State);
        Assert.Equal("warn", outEvents[0].Severity);
        Assert.Equal(warn.DedupeKey, outEvents[0].DedupeKey);

        AlertEvent error = outEvents[1];
        Assert.Equal("combat.food_out", error.Kind);
        Assert.Equal("error", error.Severity);
        Assert.Equal("open", error.State);
        Assert.Equal("melvor-idle-2:Hero:food_out", error.DedupeKey);

        // Restocked above 45m and above 15 left -> resolves once with error severity.
        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(15), combat: Combat(food: new Supply("shrimp", 100, t.AddMinutes(60))))));
        Assert.Equal("error", resolved.Severity);
        Assert.Equal("resolved", resolved.State);
        Assert.Equal(error.DedupeKey, resolved.DedupeKey);
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(20), combat: Combat(food: new Supply("shrimp", 100, t.AddMinutes(60))))));
    }

    [Fact]
    public void FoodCanOpenStraightAtErrorWhenNoneSelectedOrNoneLeft()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        AlertEvent noFood = Assert.Single(alerts.Update(Snap(t, combat: new CombatInfo(100, 100, null, null, null))));
        Assert.Equal("combat.food_out", noFood.Kind);
        Assert.Equal("error", noFood.Severity);
        Assert.Equal("open", noFood.State);

        // Combat ends -> resolves with fight-ended title, not recovery title.
        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), combat: null)));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("error", resolved.Severity);
        Assert.Equal("✅ The fight has ended", resolved.Title);
    }

    [Fact]
    public void AmmoOpensWorsensAndResolvesWhenFightEndsOrWeaponNeedsNone()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        AlertEvent warn = Assert.Single(alerts.Update(Snap(t, combat: Combat(ammo: new Supply("arrows", 10)))));
        Assert.Equal("combat.ammo_low", warn.Kind);
        Assert.Equal("warn", warn.Severity);

        IReadOnlyList<AlertEvent> outEvents = alerts.Update(Snap(t.AddSeconds(5), combat: Combat(ammo: new Supply("ammo_type", 0))));
        Assert.Equal(2, outEvents.Count);
        Assert.Equal("resolved", outEvents[0].State);
        Assert.Equal(warn.DedupeKey, outEvents[0].DedupeKey);
        AlertEvent error = outEvents[1];
        Assert.Equal("combat.ammo_out", error.Kind);
        Assert.Equal("error", error.Severity);
        Assert.Equal("open", error.State);
        Assert.Equal("melvor-idle-2:Hero:ammo_out", error.DedupeKey);

        AlertEvent noAmmoNeeded = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), combat: Combat(ammo: null))));
        Assert.Equal("resolved", noAmmoNeeded.State);
        Assert.Equal("error", noAmmoNeeded.Severity);
        Assert.Equal("✅ ammo_type is no longer used", noAmmoNeeded.Title);

        // Combat ending also resolves an open ammo alert with "✅ The fight has ended".
        Assert.Single(alerts.Update(Snap(t.AddSeconds(15), combat: Combat(ammo: new Supply("arrows", 5)))));
        AlertEvent fightEnded = Assert.Single(alerts.Update(Snap(t.AddSeconds(20), combat: null)));
        Assert.Equal("resolved", fightEnded.State);
        Assert.Equal("✅ The fight has ended", fightEnded.Title);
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
        IReadOnlyList<AlertEvent> errEvents = alerts.Update(Snap(t.AddSeconds(5), combat: Combat(spell: spellErr)));
        Assert.Equal(2, errEvents.Count);
        Assert.Equal("resolved", errEvents[0].State);
        Assert.Equal(warn.DedupeKey, errEvents[0].DedupeKey);
        AlertEvent err = errEvents[1];
        Assert.Equal("combat.runes_out", err.Kind);
        Assert.Equal("error", err.Severity);
        Assert.Equal("melvor-idle-2:Hero:runes_out", err.DedupeKey);

        var spellOk = new SpellInfo("bolt", [
            new RuneSupply("air", 4, 2000, t.AddMinutes(50)),
            new RuneSupply("mind", 1, 2000, t.AddMinutes(60)),
        ]);
        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), combat: Combat(spell: spellOk))));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("error", resolved.Severity);
        Assert.Equal("✅ air restocked", resolved.Title);

        // No spell or spell with no rune costs also resolves an open rune alert.
        Assert.Single(alerts.Update(Snap(t.AddSeconds(15), combat: Combat(spell: spellErr))));
        AlertEvent noSpell = Assert.Single(alerts.Update(Snap(t.AddSeconds(20), combat: Combat(spell: null))));
        Assert.Equal("resolved", noSpell.State);
        Assert.Equal("✅ air is no longer used", noSpell.Title);

        Assert.Single(alerts.Update(Snap(t.AddSeconds(22), combat: Combat(spell: spellErr))));
        AlertEvent freeSpell = Assert.Single(alerts.Update(Snap(t.AddSeconds(24), combat: Combat(spell: new SpellInfo("free", [])))));
        Assert.Equal("resolved", freeSpell.State);
        Assert.Equal("✅ air is no longer used", freeSpell.Title);

        // Combat ending resolves an open rune alert as "✅ The fight has ended".
        Assert.Single(alerts.Update(Snap(t.AddSeconds(25), combat: Combat(spell: spellErr))));
        AlertEvent fightEnded = Assert.Single(alerts.Update(Snap(t.AddSeconds(30), combat: null)));
        Assert.Equal("resolved", fightEnded.State);
        Assert.Equal("✅ The fight has ended", fightEnded.Title);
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

        // Used up -> drops out with null RunsOutAt while plots are empty -> resolves wine, opens wine_out.
        IReadOnlyList<AlertEvent> warnEvents = alerts.Update(Snap(t.AddSeconds(5),
            farming: new FarmingInfo(0, 0, 0, 2, null, [new Supply("wine", 0, null)])));
        Assert.Equal(2, warnEvents.Count);
        Assert.Equal("resolved", warnEvents[0].State);
        Assert.Equal(info.DedupeKey, warnEvents[0].DedupeKey);
        AlertEvent warn = warnEvents[1];
        Assert.Equal("farming.wine_out", warn.Kind);
        Assert.Equal("warn", warn.Severity);
        Assert.Equal("melvor-idle-2:Hero:wine_out", warn.DedupeKey);

        // Restocked in bank, still null RunsOutAt while plots are empty -> stays open!
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(10),
            farming: new FarmingInfo(0, 0, 0, 2, null, [new Supply("wine", 200, null)]))));

        // Plots planted and item no longer listed -> resolves as warn with neutral title.
        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(15),
            farming: new FarmingInfo(0, 2, 0, 0, null, []))));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("warn", resolved.Severity);
        Assert.Equal("✅ wine is no longer used", resolved.Title);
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
        Assert.Equal("✅ wine_b restocked", resolved.Title);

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
        Assert.Equal("✅ wine_b is no longer used", stopped.Title);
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
        Assert.Equal("bank.nearly_full", info.Kind);
        Assert.Equal("info", info.Severity);

        IReadOnlyList<AlertEvent> fullEvents = alerts.Update(Snap(t.AddSeconds(5), bank: new BankInfo(100, 100)));
        Assert.Equal(2, fullEvents.Count);
        Assert.Equal("resolved", fullEvents[0].State);
        Assert.Equal(info.DedupeKey, fullEvents[0].DedupeKey);
        AlertEvent warn = fullEvents[1];
        Assert.Equal("bank.full", warn.Kind);
        Assert.Equal("warn", warn.Severity);
        Assert.Equal("melvor-idle-2:Hero:bank_full", warn.DedupeKey);

        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), bank: new BankInfo(91, 100))));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("warn", resolved.Severity);
        Assert.Equal(warn.DedupeKey, resolved.DedupeKey);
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
        Assert.Equal("💀 You died in a fight", lost.Title);

        // Settle with an action, then die with nothing lost.
        Assert.Empty(alerts.Update(Snap(Noon)));
        Assert.Empty(alerts.Update(Snap(Noon.AddSeconds(30))));

        AlertEvent nothing = Assert.Single(alerts.Died(new Death(Noon.AddSeconds(35), "Hero")));
        Assert.Equal("💀 You died in a fight", nothing.Title);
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
            Assert.Equal("✅ Character closed", e.Title);
        });
        Assert.Equal(["melvor-idle-2:Alice:idle", "melvor-idle-2:Alice:bank_full"], closed.Select(e => e.DedupeKey));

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
        Assert.Equal("melvor-idle-2:Alice:bank_full", aliceResolved.DedupeKey);
        Assert.Equal("✅ Character closed", aliceResolved.Title);

        Assert.Empty(alerts.Update(Snap(switchAt.AddSeconds(25), character: "Bob", bank: new BankInfo(100, 100))));
        AlertEvent bobBank = Assert.Single(alerts.Update(Snap(switchAt.AddSeconds(30), character: "Bob", bank: new BankInfo(100, 100))));
        Assert.Equal("melvor-idle-2:Bob:bank_full", bobBank.DedupeKey);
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
            ("combat.food_out", "error", "melvor-idle-2:Hero:food_out"),
            ("combat.ammo_out", "error", "melvor-idle-2:Hero:ammo_out"),
            ("combat.runes_out", "error", "melvor-idle-2:Hero:runes_out"),
            ("farming.wine_out", "warn", "melvor-idle-2:Hero:wine_out"),
            ("bank.full", "warn", "melvor-idle-2:Hero:bank_full"),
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
        Assert.Equal("🪤 Reinforced Snare running low", opened.Title);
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
        Assert.Equal("✅ Reinforced Snare restocked", resolved.Title);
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
        Assert.Equal("✅ Reinforced Snare is no longer used", resolved.Title);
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
        Assert.Equal("✅ Reinforced Snare is no longer used", fromNull.Title);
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
        Assert.Equal(end == ActivityEnd.ChangeCharacter ? "✅ Character closed" : "✅ The activity has ended", resolved.Title);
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

        // Closing explicitly also resolves open supply alert with "✅ Character closed".
        AlertEvent closed = Assert.Single(control.Closed(ct.AddSeconds(25)));
        Assert.Equal("resolved", closed.State);
        Assert.Equal("✅ Character closed", closed.Title);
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
        Assert.Equal("✅ The activity has ended", ended.Title);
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
        Assert.Equal("🪤 Prayer Points running low", opened.Title);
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
        Assert.Equal(4, without.GetArrayLength());
        Assert.True(JsonElement.DeepEquals(without, with));
    }

    [Fact]
    public void EveryAlertRowMatchesOwnerWordingOpenAndResolved()
    {
        TimeSpan plus13 = TimeSpan.FromHours(13);
        DateTimeOffset At(int hour, int minute, int second = 0) => new(2026, 12, 29, hour, minute, second, plus13);

        var samFight = new ActionInfo("MelvorBase:Combat", "Black Knight");
        var samHunt = new ActionInfo(
            "MelvorBase:Hunting", "Wild Wolf",
            [new SkillInfo("MelvorBase:Hunting", "Hunting", 81, 0, 100, null, null)], null);

        // 1. food + food_out
        {
            Alerts alerts = SettledAlerts(At(2, 50), character: "Sam");
            DateTimeOffset t = At(2, 51);
            AlertEvent open = Assert.Single(alerts.Update(Snap(t, "Sam", samFight,
                Combat(food: new Supply("MelvorBase:Cooked_Trout", 212, t.AddMinutes(28), "Cooked Trout"), hp: 310, maxHp: 420))));
            Assert.Equal("combat.food_low", open.Kind);
            Assert.Equal("warn", open.Severity);
            Assert.Equal("🍖 Cooked Trout running low", open.Title);
            Assert.Equal("212 left, gone in about 28 minutes (3:19 am).\n\nSam · Fighting: Black Knight", open.Body);

            AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), "Sam", samFight,
                Combat(food: new Supply("MelvorBase:Cooked_Trout", 640, t.AddSeconds(5).AddHours(13), "Cooked Trout")))));
            Assert.Equal("✅ Cooked Trout restocked", resolved.Title);
            Assert.Equal("640 left, enough for about 13 hours.\n\nSam · Fighting: Black Knight", resolved.Body);

            AlertEvent outEv = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), "Sam", samFight,
                new CombatInfo(310, 420, null, null, null))));
            Assert.Equal("combat.food_out", outEv.Kind);
            Assert.Equal("error", outEv.Severity);
            Assert.Equal("🛑 No food left", outEv.Title);
            Assert.Equal("Health 310 of 420.\n\nSam · Fighting: Black Knight", outEv.Body);
        }

        // 2. ammo + ammo_out
        {
            Alerts alerts = SettledAlerts(At(2, 50), character: "Sam");
            DateTimeOffset t = At(2, 51);
            AlertEvent open = Assert.Single(alerts.Update(Snap(t, "Sam", samFight,
                Combat(ammo: new Supply("MelvorBase:Iron_Arrows", 212, t.AddMinutes(28), "Iron Arrows")))));
            Assert.Equal("🏹 Iron Arrows running low", open.Title);
            Assert.Equal("212 left, gone in about 28 minutes (3:19 am).\n\nSam · Fighting: Black Knight", open.Body);

            IReadOnlyList<AlertEvent> toOut = alerts.Update(Snap(t.AddSeconds(5), "Sam", samFight,
                Combat(ammo: new Supply("MelvorBase:Arrow", 0, null, "Arrows"))));
            Assert.Equal(2, toOut.Count);
            Assert.Equal("🛑 Iron Arrows has run out", toOut[0].Title);
            Assert.Equal("Sam · Fighting: Black Knight", toOut[0].Body);
            Assert.Equal("🛑 Out of ammo", toOut[1].Title);
            Assert.Equal("Sam · Fighting: Black Knight", toOut[1].Body);

            AlertEvent restocked = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), "Sam", samFight,
                Combat(ammo: new Supply("MelvorBase:Iron_Arrows", 640, t.AddSeconds(10).AddHours(13), "Iron Arrows")))));
            Assert.Equal("✅ Iron Arrows restocked", restocked.Title);
            Assert.Equal("640 left, enough for about 13 hours.\n\nSam · Fighting: Black Knight", restocked.Body);
        }

        // 3. runes + runes_out (with Next and Fire Blast)
        {
            Alerts alerts = SettledAlerts(At(2, 50), character: "Sam");
            DateTimeOffset t = At(2, 51);
            var lowSpell = new SpellInfo("MelvorBase:Fire_Blast", [
                new RuneSupply("MelvorBase:Fire_Rune", 5, 212, t.AddMinutes(28), "Fire Rune"),
                new RuneSupply("MelvorBase:Air_Rune", 4, 800, t.AddHours(4), "Air Rune"),
                new RuneSupply("MelvorBase:Earth_Rune", 1, 9000, t.AddHours(30), "Earth Rune"),
            ], "Fire Blast");
            AlertEvent open = Assert.Single(alerts.Update(Snap(t, "Sam", samFight, Combat(spell: lowSpell))));
            Assert.Equal("🔮 Fire Rune running low", open.Title);
            Assert.Equal("212 left, gone in about 28 minutes (3:19 am).\nNext: Air Rune, in about 4 hours.\n\nSam · Fighting: Black Knight", open.Body);

            var outSpell = new SpellInfo("MelvorBase:Fire_Blast", [
                new RuneSupply("MelvorBase:Fire_Rune", 5, 3, t.AddSeconds(5), "Fire Rune"),
                new RuneSupply("MelvorBase:Air_Rune", 4, 800, t.AddHours(4), "Air Rune"),
            ], "Fire Blast");
            IReadOnlyList<AlertEvent> toOut = alerts.Update(Snap(t.AddSeconds(5), "Sam", samFight, Combat(spell: outSpell)));
            Assert.Equal(2, toOut.Count);
            Assert.Equal("🛑 Fire Rune has run out", toOut[0].Title);
            Assert.Equal("🛑 Can't cast Fire Blast", toOut[1].Title);
            Assert.Equal("Not enough Fire Rune: 3 left, a cast needs 5.\n\nSam · Fighting: Black Knight", toOut[1].Body);

            var okSpell = new SpellInfo("MelvorBase:Fire_Blast", [
                new RuneSupply("MelvorBase:Fire_Rune", 5, 640, t.AddSeconds(10).AddHours(13), "Fire Rune"),
                new RuneSupply("MelvorBase:Air_Rune", 4, 800, t.AddHours(14), "Air Rune"),
            ], "Fire Blast");
            AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), "Sam", samFight, Combat(spell: okSpell))));
            Assert.Equal("✅ Fire Rune restocked", resolved.Title);
            Assert.Equal("640 left, enough for about 13 hours.\n\nSam · Fighting: Black Knight", resolved.Body);
        }

        // 4. supply (Crafting 📦 with Next, plus Hunting 🪤 and combat currency 🙏)
        {
            Alerts alerts = SettledAlerts(At(2, 50), character: "Sam");
            DateTimeOffset t = At(2, 51);
            ActionInfo Craft(DateTimeOffset at, long leatherQty, DateTimeOffset? leatherAt, DateTimeOffset? threadAt) =>
                new("MelvorBase:Crafting", "Leather Body",
                    [new SkillInfo("MelvorBase:Crafting", "Crafting", 50, 0, 100, null, null)],
                    [
                        new UsedSupply("MelvorBase:Leather", "Leather", "item", leatherQty, leatherAt),
                        new UsedSupply("MelvorBase:Thread", "Thread", "item", 500, threadAt),
                    ]);

            Assert.Empty(alerts.Update(Snap(t, "Sam", Craft(t, 1000, t.AddHours(1), t.AddHours(4)))));
            StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(5), at => Snap(at, "Sam", Craft(at, 1000, at.AddHours(1), at.AddHours(4))));

            t = t.AddSeconds(5);
            AlertEvent open = Assert.Single(alerts.Update(Snap(t, "Sam", Craft(t, 212, t.AddMinutes(28), t.AddHours(4)))));
            Assert.Equal("📦 Leather running low", open.Title);
            Assert.Equal($"212 left, gone in about 28 minutes ({AlertText.Clock(t.AddMinutes(28), plus13)}).\nNext: Thread, in about 4 hours.\n\nSam · Crafting: Leather Body", open.Body);

            AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), "Sam", Craft(t.AddSeconds(5), 640, t.AddSeconds(5).AddHours(13), t.AddHours(14)))));
            Assert.Equal("✅ Leather restocked", resolved.Title);
            Assert.Equal("640 left, enough for about 13 hours.\n\nSam · Crafting: Leather Body", resolved.Body);
        }

        // 5. idle (started -> ran 3h5m -> stopped -> resumed)
        {
            Alerts alerts = SettledAlerts(At(2, 50), character: "Sam");
            DateTimeOffset t = At(2, 51);
            Assert.Empty(alerts.Update(Snap(t, "Sam", samHunt)));
            DateTimeOffset endHunt = t.AddHours(3).AddMinutes(5);
            StepWithoutAlert(alerts, ref t, TimeSpan.FromHours(3) + TimeSpan.FromMinutes(5),
                at => Snap(at, "Sam", samHunt));
            Assert.Equal(endHunt, t);

            Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), "Sam") with { Action = null }));
            AlertEvent idle = Assert.Single(alerts.Update(Snap(t.AddSeconds(15), "Sam") with { Action = null }));
            Assert.Equal("⏸️ Hunting stopped", idle.Title);
            Assert.Equal("Wild Wolf, level 81, for 3 hours 5 minutes.\n\nSam", idle.Body);

            AlertEvent runningAgain = Assert.Single(alerts.Update(Snap(t.AddSeconds(20), "Sam", samHunt)));
            Assert.Equal("✅ Running again", runningAgain.Title);
            Assert.Equal("Sam · Hunting: Wild Wolf", runningAgain.Body);
        }

        // 6. farming
        {
            Alerts alerts = SettledAlerts(At(2, 49), character: "Sam");
            DateTimeOffset t = At(2, 50);
            Assert.Empty(alerts.Update(Snap(t, "Sam", samHunt, farming: new FarmingInfo(4, 13, 0, 0, At(3, 41)))));
            StepWithoutAlert(alerts, ref t, TimeSpan.FromSeconds(55),
                at => Snap(at, "Sam", samHunt, farming: new FarmingInfo(4, 13, 0, 0, At(3, 41))));
            t = t.AddSeconds(5); // 2:51 am
            AlertEvent farm = Assert.Single(alerts.Update(Snap(t, "Sam", samHunt, farming: new FarmingInfo(4, 13, 0, 0, At(3, 41)))));
            Assert.Equal("🌱 4 plots are ready", farm.Title);
            Assert.Equal("13 growing, the next in about 50 minutes (3:41 am).\n\nSam · Hunting: Wild Wolf", farm.Body);

            AlertEvent farmRes = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), "Sam", samHunt, farming: new FarmingInfo(0, 17, 0, 0, At(3, 41)))));
            Assert.Equal("✅ No plots are ready", farmRes.Title);
            Assert.Equal("Sam · Hunting: Wild Wolf", farmRes.Body);
        }

        // 7. wine + wine_out
        {
            Alerts alerts = SettledAlerts(At(2, 50), character: "Sam");
            DateTimeOffset t = At(2, 51);
            AlertEvent wine = Assert.Single(alerts.Update(Snap(t, "Sam", samHunt,
                farming: new FarmingInfo(0, 5, 0, 0, null, [new Supply("MelvorBase:ExampleWine", 120, At(13, 50), "Example Wine")]))));
            Assert.Equal("farming.wine_low", wine.Kind);
            Assert.Equal("info", wine.Severity);
            Assert.Equal("🍷 Example Wine running low", wine.Title);
            Assert.Equal("120 left, gone in about 10 hours (1:50 pm).\n\nSam · Hunting: Wild Wolf", wine.Body);

            IReadOnlyList<AlertEvent> wineOut = alerts.Update(Snap(t.AddSeconds(5), "Sam", samHunt,
                farming: new FarmingInfo(0, 0, 0, 9, null, [new Supply("MelvorBase:ExampleWine", 0, t.AddSeconds(5), "Example Wine")])));
            Assert.Equal(2, wineOut.Count);
            Assert.Equal("🛑 Example Wine has run out", wineOut[0].Title);
            Assert.Equal("farming.wine_out", wineOut[1].Kind);
            Assert.Equal("warn", wineOut[1].Severity);
            Assert.Equal("🛑 Out of Example Wine", wineOut[1].Title);
            Assert.Equal("9 plots are empty.\n\nSam · Hunting: Wild Wolf", wineOut[1].Body);

            AlertEvent wineRes = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), "Sam", samHunt,
                farming: new FarmingInfo(0, 9, 0, 0, null, [new Supply("MelvorBase:ExampleWine", 640, t.AddSeconds(10).AddHours(20), "Example Wine")]))));
            Assert.Equal("✅ Example Wine restocked", wineRes.Title);
            Assert.Equal("640 left, enough for about 20 hours.\n\nSam · Hunting: Wild Wolf", wineRes.Body);
        }

        // 8. bank + bank_full
        {
            Alerts alerts = SettledAlerts(At(2, 50), character: "Sam");
            DateTimeOffset t = At(2, 51);
            AlertEvent bank = Assert.Single(alerts.Update(Snap(t, "Sam", samHunt, bank: new BankInfo(2302, 2305))));
            Assert.Equal("bank.nearly_full", bank.Kind);
            Assert.Equal("info", bank.Severity);
            Assert.Equal("🎒 Bank nearly full", bank.Title);
            Assert.Equal("3 slots left of 2,305.\n\nSam · Hunting: Wild Wolf", bank.Body);

            IReadOnlyList<AlertEvent> full = alerts.Update(Snap(t.AddSeconds(5), "Sam", samHunt, bank: new BankInfo(2305, 2305)));
            Assert.Equal(2, full.Count);
            Assert.Equal("🛑 Bank is full", full[0].Title);
            Assert.Equal("bank.full", full[1].Kind);
            Assert.Equal("warn", full[1].Severity);
            Assert.Equal("🛑 Bank is full", full[1].Title);
            Assert.Equal("Sam · Hunting: Wild Wolf", full[1].Body);

            AlertEvent room = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), "Sam", samHunt, bank: new BankInfo(2290, 2305))));
            Assert.Equal("✅ Bank has room again", room.Title);
            Assert.Equal("15 slots left of 2,305.\n\nSam · Hunting: Wild Wolf", room.Body);
        }

        // 9. ranching
        {
            Alerts alerts = SettledAlerts(At(2, 50), character: "Sam");
            DateTimeOffset t = At(2, 51);
            Assert.Empty(alerts.Update(Snap(t, "Sam", samHunt, ranching: new RanchingInfo(3, true, null))));
            StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(55),
                at => Snap(at, "Sam", samHunt, ranching: new RanchingInfo(3, true, null)));
            t = t.AddSeconds(5);
            AlertEvent ranch = Assert.Single(alerts.Update(Snap(t, "Sam", samHunt, ranching: new RanchingInfo(3, true, null))));
            Assert.Equal("🐄 Ranching needs you", ranch.Title);
            Assert.Equal("Sam · Hunting: Wild Wolf", ranch.Body);

            AlertEvent ranchRes = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), "Sam", samHunt, ranching: new RanchingInfo(3, false, null))));
            Assert.Equal("✅ Ranching is fine again", ranchRes.Title);
            Assert.Equal("Sam · Hunting: Wild Wolf", ranchRes.Body);
        }

        // 10. death
        {
            Alerts alerts = SettledAlerts(At(2, 50), character: "Sam");
            DateTimeOffset t = At(2, 51);
            Assert.Empty(alerts.Update(Snap(t, "Sam", samFight, Combat())));
            AlertEvent lost = Assert.Single(alerts.Died(new Death(t.AddSeconds(2), "Sam", "MelvorBase:Rune_Helmet", 1, "Rune Helmet")));
            Assert.Equal("💀 You died to Black Knight", lost.Title);
            Assert.Equal("Lost: 1 Rune Helmet.\n\nSam", lost.Body);

            AlertEvent nothing = Assert.Single(alerts.Died(new Death(t.AddSeconds(3), "Sam")));
            Assert.Equal("💀 You died to Black Knight", nothing.Title);
            Assert.Equal("Lost: nothing.\n\nSam", nothing.Body);
        }
    }

    [Fact]
    public void UnknownTimesNamesTargetsSkillsAndNonFiniteHealthAreHandledCleanly()
    {
        Alerts alerts = SettledAlerts(Noon, character: "Sam");
        DateTimeOffset t = Noon.AddSeconds(35);

        // Unknown food time & unknown name -> falls back to id after colon, omits time.
        AlertEvent food = Assert.Single(alerts.Update(Snap(t, "Sam",
            new ActionInfo("MelvorBase:Mining", ""),
            Combat(food: new Supply("MelvorBase:Cooked_Trout", 8, null, null)))));
        Assert.Equal("🍖 Cooked_Trout running low", food.Title);
        Assert.Equal("8 left.\n\nSam · Mining", food.Body);

        // Non-finite HP/MaxHp omits Health line on food_out.
        IReadOnlyList<AlertEvent> foodOut = alerts.Update(Snap(t.AddSeconds(5), "Sam",
            new ActionInfo("MelvorBase:Mining", ""),
            new CombatInfo(double.NaN, 420, null, null, null)));
        Assert.Equal(2, foodOut.Count);
        Assert.Equal("🛑 No food left", foodOut[1].Title);
        Assert.Equal("Sam · Mining", foodOut[1].Body);

        // Unknown rune & spell names fall back to id part after colon; Next omitted when > 24h or null.
        IReadOnlyList<AlertEvent> runesEvs = alerts.Update(Snap(t.AddSeconds(10), "Sam",
            new ActionInfo("MelvorBase:Combat", "Goblin"),
            Combat(food: new Supply("MelvorBase:Cooked_Trout", 100, null, "Cooked Trout"),
                spell: new SpellInfo("MelvorBase:Fire_Blast", [
                    new RuneSupply("MelvorBase:Fire_Rune", 5, 20, t.AddSeconds(10).AddMinutes(20), null),
                    new RuneSupply("MelvorBase:Air_Rune", 4, 5000, null, null),
                ]))));
        Assert.Equal(2, runesEvs.Count); // food_out resolves + runes opens
        AlertEvent runes = runesEvs[1];
        Assert.Equal("🔮 Fire_Rune running low", runes.Title);
        Assert.Equal("20 left, gone in about 20 minutes (12:20 pm).\n\nSam · Fighting: Goblin", runes.Body);

        IReadOnlyList<AlertEvent> runesOut = alerts.Update(Snap(t.AddSeconds(15), "Sam",
            new ActionInfo("MelvorBase:Combat", "Goblin"),
            Combat(food: new Supply("MelvorBase:Cooked_Trout", 100, null, "Cooked Trout"),
                spell: new SpellInfo("MelvorBase:Fire_Blast", [
                    new RuneSupply("MelvorBase:Fire_Rune", 5, 3, null, null),
                ]))));
        Assert.Equal("🛑 Can't cast Fire_Blast", runesOut[1].Title);
        Assert.Equal("Not enough Fire_Rune: 3 left, a cast needs 5.\n\nSam · Fighting: Goblin", runesOut[1].Body);

        // Farming: 0 growing omits line, 1 growing with time, unknown time omits "the next".
        DateTimeOffset ft = t.AddSeconds(20);
        Assert.Single(alerts.Update(Snap(ft, "Sam", new ActionInfo("MelvorBase:CustomSkill", ""), farming: new FarmingInfo(1, 0, 0, 0, null)))); // resolves runes_out
        StepWithoutAlert(alerts, ref ft, TimeSpan.FromSeconds(55),
            at => Snap(at, "Sam", new ActionInfo("MelvorBase:CustomSkill", ""), farming: new FarmingInfo(1, 0, 0, 0, null)));
        AlertEvent farmZero = Assert.Single(alerts.Update(Snap(ft.AddSeconds(5), "Sam",
            new ActionInfo("MelvorBase:CustomSkill", ""), farming: new FarmingInfo(1, 0, 0, 0, null))));
        Assert.Equal("🌱 1 plot is ready", farmZero.Title);
        Assert.Equal("Sam · CustomSkill", farmZero.Body);

        // Resolve then open with 1 growing + time -> "1 growing, the next in ...", then unknown next time -> "13 growing."
        Assert.Single(alerts.Update(Snap(ft.AddSeconds(10), "Sam", farming: new FarmingInfo(0, 1, 0, 0, null))));
        DateTimeOffset ft2 = ft.AddSeconds(15);
        Assert.Empty(alerts.Update(Snap(ft2, "Sam", farming: new FarmingInfo(1, 1, 0, 0, ft2.AddMinutes(65)))));
        StepWithoutAlert(alerts, ref ft2, TimeSpan.FromSeconds(55),
            at => Snap(at, "Sam", farming: new FarmingInfo(1, 1, 0, 0, at.AddMinutes(10))));
        DateTimeOffset nextAt = ft2.AddSeconds(5).AddMinutes(10);
        AlertEvent farmOneGrowing = Assert.Single(alerts.Update(Snap(ft2.AddSeconds(5), "Sam", farming: new FarmingInfo(1, 1, 0, 0, nextAt))));
        Assert.Equal("🌱 1 plot is ready", farmOneGrowing.Title);
        Assert.Equal($"1 growing, the next in about 10 minutes ({AlertText.Clock(nextAt, ft2.Offset)}).\n\nSam · Woodcutting: Oak", farmOneGrowing.Body);

        Assert.Single(alerts.Update(Snap(ft2.AddSeconds(10), "Sam", farming: new FarmingInfo(0, 13, 0, 0, null))));
        DateTimeOffset ft3 = ft2.AddSeconds(15);
        Assert.Empty(alerts.Update(Snap(ft3, "Sam", farming: new FarmingInfo(2, 13, 0, 0, null))));
        StepWithoutAlert(alerts, ref ft3, TimeSpan.FromSeconds(55),
            at => Snap(at, "Sam", farming: new FarmingInfo(2, 13, 0, 0, null)));
        AlertEvent farmUnknownTime = Assert.Single(alerts.Update(Snap(ft3.AddSeconds(5), "Sam", farming: new FarmingInfo(2, 13, 0, 0, null))));
        Assert.Equal("🌱 2 plots are ready", farmUnknownTime.Title);
        Assert.Equal("13 growing.\n\nSam · Woodcutting: Oak", farmUnknownTime.Body);

        // wine_out with 0 empty plots leaves out empty line.
        IReadOnlyList<AlertEvent> wineEvs = alerts.Update(Snap(ft3.AddSeconds(10), "Sam",
            farming: new FarmingInfo(0, 1, 0, 0, null, [new Supply("MelvorBase:Example_Wine", 0, null, null)])));
        Assert.Equal(2, wineEvs.Count); // farming resolves + wine_out opens
        AlertEvent wineOut = wineEvs[1];
        Assert.Equal("🛑 Out of Example_Wine", wineOut.Title);
        Assert.Equal("Sam · Woodcutting: Oak", wineOut.Body);
    }

    [Fact]
    public void IdleUnknownTargetSkillAndDurationAndGapRules()
    {
        // Case 1: Action already running on character's first snapshot -> no duration.
        var firstSnap = new Alerts("s1");
        Assert.Empty(firstSnap.Update(Snap(Noon, "Sam", new ActionInfo("MelvorBase:Hunting", "",
            [new SkillInfo("MelvorBase:Hunting", "Hunting", 81, 0, 100, null, null)]))));
        Assert.Empty(firstSnap.Update(Snap(Noon.AddSeconds(30), "Sam", new ActionInfo("MelvorBase:Hunting", "",
            [new SkillInfo("MelvorBase:Hunting", "Hunting", 81, 0, 100, null, null)]))));
        Assert.Empty(firstSnap.Update(Snap(Noon.AddSeconds(35), "Sam") with { Action = null }));
        AlertEvent idleLevelOnly = Assert.Single(firstSnap.Update(Snap(Noon.AddSeconds(45), "Sam") with { Action = null }));
        Assert.Equal("⏸️ Hunting stopped", idleLevelOnly.Title);
        Assert.Equal("Level 81.\n\nSam", idleLevelOnly.Body);

        // Case 2: Seen starting with unknown skill name and empty target and null skills -> no detail line.
        Alerts alerts = SettledAlerts(Noon, character: "Sam");
        DateTimeOffset t = Noon.AddSeconds(35);
        Assert.Empty(alerts.Update(Snap(t, "Sam") with { Action = null }));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), "Sam", new ActionInfo("MelvorBase:Firemaking", ""))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(10), "Sam") with { Action = null }));
        AlertEvent durOnly = Assert.Single(alerts.Update(Snap(t.AddSeconds(20), "Sam") with { Action = null }));
        Assert.Equal("⏸️ Firemaking stopped", durOnly.Title);
        Assert.Equal("For less than a minute.\n\nSam", durOnly.Body);

        // Case 3: Target changed across a gap -> no duration (treated as first snapshot after gap).
        t = t.AddSeconds(25);
        Assert.Single(alerts.Update(Snap(t, "Sam", new ActionInfo("MelvorBase:Hunting", "Wild Wolf"))));
        t = t.AddSeconds(40); // gap > 30s with different target
        Assert.Empty(alerts.Update(Snap(t, "Sam", new ActionInfo("MelvorBase:Hunting", "Polar Bear"))));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromSeconds(30),
            at => Snap(at, "Sam", new ActionInfo("MelvorBase:Hunting", "Polar Bear")));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), "Sam") with { Action = null }));
        AlertEvent afterGap = Assert.Single(alerts.Update(Snap(t.AddSeconds(15), "Sam") with { Action = null }));
        Assert.Equal("⏸️ Hunting stopped", afterGap.Title);
        Assert.Equal("Polar Bear.\n\nSam", afterGap.Body);

        // Case 4: Going idle across a gap still names the skill and target without duration.
        t = t.AddSeconds(20);
        Assert.Single(alerts.Update(Snap(t, "Sam", new ActionInfo("MelvorBase:Mining", "Mithril",
            [new SkillInfo("MelvorBase:Mining", "Mining", 44, 0, 100, null, null)]))));
        t = t.AddSeconds(40); // gap > 30s straight to idle
        Assert.Empty(alerts.Update(Snap(t, "Sam") with { Action = null }));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromSeconds(30), at => Snap(at, "Sam") with { Action = null });
        AlertEvent idleAcrossGap = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), "Sam") with { Action = null }));
        Assert.Equal("⏸️ Mining stopped", idleAcrossGap.Title);
        Assert.Equal("Mithril, level 44.\n\nSam", idleAcrossGap.Body);

        // Case 5: Clock set-back clears start time.
        t = t.AddSeconds(15);
        Assert.Single(alerts.Update(Snap(t, "Sam", new ActionInfo("MelvorBase:Woodcutting", "Oak")))); // resolves idle
        t = t.AddSeconds(-5); // set back
        Assert.Empty(alerts.Update(Snap(t, "Sam", new ActionInfo("MelvorBase:Woodcutting", "Oak"))));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromSeconds(30),
            at => Snap(at, "Sam", new ActionInfo("MelvorBase:Woodcutting", "Oak")));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), "Sam") with { Action = null }));
        AlertEvent afterSetBack = Assert.Single(alerts.Update(Snap(t.AddSeconds(15), "Sam") with { Action = null }));
        Assert.Equal("Oak.\n\nSam", afterSetBack.Body);
    }

    [Fact]
    public void AllFivePairsLowThenOutBackAndForthAndClosingFields()
    {
        // 1. Low -> Out resolves low first with exact field keys, then opens out; back to low sends nothing; fight ends / restock resolves out.
        // Food (selected -> deselected uses low alert's item_id and quantity 0!)
        {
            Alerts alerts = SettledAlerts();
            DateTimeOffset t = Noon.AddSeconds(35);
            Assert.Single(alerts.Update(Snap(t, combat: Combat(food: new Supply("MelvorBase:Trout", 10, t.AddMinutes(20), "Trout")))));

            IReadOnlyList<AlertEvent> evs = alerts.Update(Snap(t.AddSeconds(5), combat: new CombatInfo(100, 100, null, null, null)));
            Assert.Equal(2, evs.Count);
            Assert.Equal("melvor-idle-2:Hero:food", evs[0].DedupeKey);
            Assert.Equal("resolved", evs[0].State);
            Assert.Equal("🛑 Trout has run out", evs[0].Title);
            Assert.Equal(["character", "item_id", "quantity", "runs_out_at"], evs[0].Fields.Keys.OrderBy(k => k));
            Assert.Equal("MelvorBase:Trout", evs[0].Fields["item_id"]);
            Assert.Equal(0, evs[0].Fields["quantity"]);

            Assert.Equal("melvor-idle-2:Hero:food_out", evs[1].DedupeKey);
            Assert.Equal("open", evs[1].State);
            Assert.Equal("combat.food_out", evs[1].Kind);

            // Back to low qty 5 -> nothing opens while food_out is open.
            Assert.Empty(alerts.Update(Snap(t.AddSeconds(10), combat: Combat(food: new Supply("MelvorBase:Trout", 5, null, "Trout")))));

            // Back to 0 -> no duplicate food_out.
            Assert.Empty(alerts.Update(Snap(t.AddSeconds(15), combat: Combat(food: new Supply("MelvorBase:Trout", 0, null, "Trout")))));

            // Fight ends while food_out is open -> resolves food_out.
            AlertEvent ended = Assert.Single(alerts.Update(Snap(t.AddSeconds(20), combat: null)));
            Assert.Equal("melvor-idle-2:Hero:food_out", ended.DedupeKey);
            Assert.Equal("✅ The fight has ended", ended.Title);
        }

        // Ammo (low -> out -> back to low -> restocked; low resolved title/fields use low alert's item_id!)
        {
            Alerts alerts = SettledAlerts();
            DateTimeOffset t = Noon.AddSeconds(35);
            Assert.Single(alerts.Update(Snap(t, combat: Combat(ammo: new Supply("MelvorBase:Iron_Arrows", 8, t.AddMinutes(20), "Iron Arrows")))));

            IReadOnlyList<AlertEvent> evs = alerts.Update(Snap(t.AddSeconds(5), combat: Combat(ammo: new Supply("MelvorBase:Arrow", 0, null, "Arrows"))));
            Assert.Equal(2, evs.Count);
            Assert.Equal("melvor-idle-2:Hero:ammo", evs[0].DedupeKey);
            Assert.Equal("🛑 Iron Arrows has run out", evs[0].Title);
            Assert.Equal("MelvorBase:Iron_Arrows", evs[0].Fields["item_id"]);
            Assert.Equal(0, evs[0].Fields["quantity"]);
            Assert.Equal("melvor-idle-2:Hero:ammo_out", evs[1].DedupeKey);
            Assert.Equal("combat.ammo_out", evs[1].Kind);

            // Back to 8 arrows -> low does not open while out is open.
            Assert.Empty(alerts.Update(Snap(t.AddSeconds(10), combat: Combat(ammo: new Supply("MelvorBase:Iron_Arrows", 8, t.AddMinutes(20), "Iron Arrows")))));
            // Fight ends while out is open -> resolves ammo_out.
            AlertEvent ended = Assert.Single(alerts.Update(Snap(t.AddSeconds(15), combat: null)));
            Assert.Equal("melvor-idle-2:Hero:ammo_out", ended.DedupeKey);
            Assert.Equal("✅ The fight has ended", ended.Title);
        }

        // Runes (low -> out -> back to 20m -> uncastable -> fight ends)
        {
            Alerts alerts = SettledAlerts();
            DateTimeOffset t = Noon.AddSeconds(35);
            SpellInfo LowSpell(DateTimeOffset at) => new("MelvorBase:Fire_Blast", [new RuneSupply("MelvorBase:Fire_Rune", 5, 100, at.AddMinutes(20), "Fire Rune")], "Fire Blast");
            SpellInfo OutSpell() => new("MelvorBase:Fire_Blast", [new RuneSupply("MelvorBase:Fire_Rune", 5, 3, null, "Fire Rune")], "Fire Blast");

            Assert.Single(alerts.Update(Snap(t, combat: Combat(spell: LowSpell(t)))));
            IReadOnlyList<AlertEvent> evs = alerts.Update(Snap(t.AddSeconds(5), combat: Combat(spell: OutSpell())));
            Assert.Equal(2, evs.Count);
            Assert.Equal("melvor-idle-2:Hero:runes", evs[0].DedupeKey);
            Assert.Equal("🛑 Fire Rune has run out", evs[0].Title);
            Assert.Equal(["character", "item_id", "quantity", "runs_out_at", "spell_id"], evs[0].Fields.Keys.OrderBy(k => k));
            Assert.Equal("MelvorBase:Fire_Rune", evs[0].Fields["item_id"]);
            Assert.Equal(3, evs[0].Fields["quantity"]);
            Assert.Equal("melvor-idle-2:Hero:runes_out", evs[1].DedupeKey);

            Assert.Empty(alerts.Update(Snap(t.AddSeconds(10), combat: Combat(spell: LowSpell(t.AddSeconds(10))))));
            Assert.Empty(alerts.Update(Snap(t.AddSeconds(15), combat: Combat(spell: OutSpell()))));
            AlertEvent ended = Assert.Single(alerts.Update(Snap(t.AddSeconds(20), combat: null)));
            Assert.Equal("melvor-idle-2:Hero:runes_out", ended.DedupeKey);
            Assert.Equal("✅ The fight has ended", ended.Title);
        }

        // Wine & Bank: low -> out -> back to low -> restock
        {
            Alerts alerts = SettledAlerts();
            DateTimeOffset t = Noon.AddSeconds(35);
            Assert.Equal(2, alerts.Update(Snap(t,
                farming: new FarmingInfo(0, 1, 0, 0, null, [new Supply("w", 10, t.AddHours(10), "Wine")]),
                bank: new BankInfo(95, 100))).Count);

            IReadOnlyList<AlertEvent> evs = alerts.Update(Snap(t.AddSeconds(5),
                farming: new FarmingInfo(0, 0, 0, 1, null, [new Supply("w", 0, t.AddSeconds(5), "Wine")]),
                bank: new BankInfo(100, 100)));
            Assert.Equal(4, evs.Count);
            Assert.Equal("🛑 Wine has run out", evs[0].Title);
            Assert.Equal("melvor-idle-2:Hero:wine_out", evs[1].DedupeKey);
            Assert.Equal("🛑 Bank is full", evs[2].Title);
            Assert.Equal("melvor-idle-2:Hero:bank_full", evs[3].DedupeKey);

            // Back to low (wine 10h, bank 3 free) -> nothing opens while out is open.
            Assert.Empty(alerts.Update(Snap(t.AddSeconds(10),
                farming: new FarmingInfo(0, 1, 0, 0, null, [new Supply("w", 10, t.AddSeconds(10).AddHours(10), "Wine")]),
                bank: new BankInfo(97, 100))));

            // Restocked -> resolves out alerts.
            IReadOnlyList<AlertEvent> resolved = alerts.Update(Snap(t.AddSeconds(15),
                farming: new FarmingInfo(0, 1, 0, 0, null, [new Supply("w", 500, t.AddSeconds(15).AddHours(20), "Wine")]),
                bank: new BankInfo(90, 100)));
            Assert.Equal(2, resolved.Count);
            Assert.Equal(["melvor-idle-2:Hero:wine_out", "melvor-idle-2:Hero:bank_full"], resolved.Select(e => e.DedupeKey));
        }

        // 2. Closing character while all five *_out alerts are open asserts exact field keys for each!
        {
            Alerts alerts = SettledAlerts();
            DateTimeOffset t = Noon.AddSeconds(35);
            IReadOnlyList<AlertEvent> opened = alerts.Update(Snap(t,
                combat: new CombatInfo(10, 100, null, new Supply("a", 0), new SpellInfo("s", [new RuneSupply("r", 4, 0)])),
                farming: new FarmingInfo(0, 0, 0, 1, null, [new Supply("w", 0, null)]),
                bank: new BankInfo(100, 100)));
            Assert.Equal(5, opened.Count);

            IReadOnlyList<AlertEvent> closed = alerts.Closed(t.AddSeconds(5));
            Assert.Equal(5, closed.Count);
            Assert.Equal(
                ["melvor-idle-2:Hero:food_out", "melvor-idle-2:Hero:ammo_out", "melvor-idle-2:Hero:runes_out", "melvor-idle-2:Hero:wine_out", "melvor-idle-2:Hero:bank_full"],
                closed.Select(e => e.DedupeKey));
            Assert.All(closed, e =>
            {
                Assert.Equal("✅ Character closed", e.Title);
                Assert.Equal("Hero", e.Body);
            });
            Assert.Equal(["character", "item_id", "quantity", "runs_out_at"], closed[0].Fields.Keys.OrderBy(k => k));
            Assert.Equal(["character", "item_id", "quantity", "runs_out_at"], closed[1].Fields.Keys.OrderBy(k => k));
            Assert.Equal(["character", "item_id", "quantity", "runs_out_at", "spell_id"], closed[2].Fields.Keys.OrderBy(k => k));
            Assert.Equal(["character", "item_id", "quantity", "runs_out_at"], closed[3].Fields.Keys.OrderBy(k => k));
            Assert.Equal(["character", "free", "max", "used"], closed[4].Fields.Keys.OrderBy(k => k));
        }

        // 3. Gap and settling while *_out is open keeps *_out open and resolves after settling.
        {
            Alerts alerts = SettledAlerts();
            DateTimeOffset t = Noon.AddSeconds(35);
            Assert.Single(alerts.Update(Snap(t, bank: new BankInfo(100, 100))));
            t = t.AddSeconds(40); // gap
            Assert.Empty(alerts.Update(Snap(t, bank: new BankInfo(80, 100))));
            Assert.Empty(alerts.Update(Snap(t.AddSeconds(29), bank: new BankInfo(80, 100))));
            AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(30), bank: new BankInfo(80, 100))));
            Assert.Equal("melvor-idle-2:Hero:bank_full", resolved.DedupeKey);
            Assert.Equal("resolved", resolved.State);
        }
    }

    [Fact]
    public void SwitchingFoodOrAmmoDiffersBetweenLowAndOut()
    {
        Alerts alerts = SettledAlerts();
        DateTimeOffset t = Noon.AddSeconds(35);

        // Low food switched to another food -> "no longer used"
        Assert.Single(alerts.Update(Snap(t, combat: Combat(food: new Supply("MelvorBase:Shrimp", 8, null, "Shrimps")))));
        AlertEvent lowSwitched = Assert.Single(alerts.Update(Snap(t.AddSeconds(5),
            combat: Combat(food: new Supply("MelvorBase:Shark", 50, null, "Sharks")))));
        Assert.Equal("✅ Shrimps is no longer used", lowSwitched.Title);
        Assert.Equal("Hero · Woodcutting: Oak", lowSwitched.Body);

        // Out food (none selected) switched to Shark -> "restocked"
        Assert.Single(alerts.Update(Snap(t.AddSeconds(10), combat: new CombatInfo(100, 100, null, null, null))));
        AlertEvent outSelected = Assert.Single(alerts.Update(Snap(t.AddSeconds(15),
            combat: Combat(food: new Supply("MelvorBase:Shark", 50, null, "Sharks")))));
        Assert.Equal("✅ Sharks restocked", outSelected.Title);
        Assert.Equal("50 left.\n\nHero · Woodcutting: Oak", outSelected.Body);

        // Low ammo switched to another ammo -> "no longer used"
        Assert.Single(alerts.Update(Snap(t.AddSeconds(20), combat: Combat(ammo: new Supply("MelvorBase:Bronze_Arrows", 8, null, "Bronze Arrows")))));
        AlertEvent lowAmmoSwitched = Assert.Single(alerts.Update(Snap(t.AddSeconds(25),
            combat: Combat(ammo: new Supply("MelvorBase:Iron_Arrows", 50, null, "Iron Arrows")))));
        Assert.Equal("✅ Bronze Arrows is no longer used", lowAmmoSwitched.Title);

        // Out ammo (ammo type id) switched to Iron Arrows -> "restocked"
        Assert.Single(alerts.Update(Snap(t.AddSeconds(30), combat: Combat(ammo: new Supply("MelvorBase:Arrows", 0, null, "Arrows")))));
        AlertEvent outAmmoRestocked = Assert.Single(alerts.Update(Snap(t.AddSeconds(35),
            combat: Combat(ammo: new Supply("MelvorBase:Iron_Arrows", 50, null, "Iron Arrows")))));
        Assert.Equal("✅ Iron Arrows restocked", outAmmoRestocked.Title);
        Assert.Equal("50 left.\n\nHero · Woodcutting: Oak", outAmmoRestocked.Body);
    }

    [Fact]
    public void SupplyMultipleLowItemsAndCurrencyInFight()
    {
        // More than 5 supplies within opening limit (including unarmed ones): caps at 5, soonest first, no Next, kind stays activity.supply_low.
        Alerts alerts = SettledAlerts(Noon, character: "Sam");
        DateTimeOffset t = Noon.AddSeconds(35);

        Snapshot Make(DateTimeOffset at, params UsedSupply[] supplies) =>
            Snap(at, "Sam", new ActionInfo("MelvorBase:Smithing", "Bronze Platebody",
                [new SkillInfo("MelvorBase:Smithing", "Smithing", 30, 0, 100, null, null)], supplies));

        Assert.Empty(alerts.Update(Make(t, Trap(500, t.AddMinutes(60), "MelvorBase:Coal", "Coal"))));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(5), at => Make(at, Trap(500, at.AddMinutes(60), "MelvorBase:Coal", "Coal")));

        t = t.AddSeconds(5);
        AlertEvent multi = Assert.Single(alerts.Update(Make(t,
            Trap(10, t.AddMinutes(29), "MelvorBase:Item6", "Item 6"),
            Trap(20, t.AddMinutes(25), "MelvorBase:Item5", "Item 5"),
            Trap(30, t.AddMinutes(22), "MelvorBase:Item4", "Item 4"),
            Trap(40, t.AddMinutes(20), "MelvorBase:Item3", "Item 3"),
            Trap(96, t.AddMinutes(19), "MelvorBase:Bronze_Bar", "Bronze Bar"),
            Trap(50, t.AddMinutes(10), "MelvorBase:Coal", "Coal"))));
        Assert.Equal("activity.supply_low", multi.Kind);
        Assert.Equal("📦 6 supplies running low", multi.Title);
        string[] lines = multi.Body!.Split('\n');
        Assert.Equal(7, lines.Length); // 5 items + blank line + last line
        Assert.StartsWith("Coal: 50 left, about 10 minutes", lines[0]);
        Assert.StartsWith("Bronze Bar: 96 left, about 19 minutes", lines[1]);
        Assert.StartsWith("Item 3: 40 left, about 20 minutes", lines[2]);
        Assert.StartsWith("Item 4: 30 left, about 22 minutes", lines[3]);
        Assert.StartsWith("Item 5: 20 left, about 25 minutes", lines[4]);
        Assert.Equal("", lines[5]);
        Assert.Equal("Sam · Smithing: Bronze Platebody", lines[6]);
        Assert.DoesNotContain("Item 6", multi.Body);
        Assert.DoesNotContain("Next:", multi.Body);

        // Currency in a fight uses 🙏 emoji when 1 supply is low.
        Alerts fightAlerts = SettledAlerts(Noon, character: "Sam");
        DateTimeOffset ft = Noon.AddSeconds(35);
        Snapshot FightPrayer(DateTimeOffset at, DateTimeOffset runsOut) =>
            Snap(at, "Sam", new ActionInfo("MelvorBase:Combat", "Black Knight", null,
                [new UsedSupply("MelvorBase:Prayer", "Prayer Points", "currency", 212, runsOut)]), Combat());

        Assert.Empty(fightAlerts.Update(FightPrayer(ft, ft.AddMinutes(60))));
        StepWithoutAlert(fightAlerts, ref ft, TimeSpan.FromMinutes(5), at => FightPrayer(at, at.AddMinutes(60)));
        ft = ft.AddSeconds(5);
        AlertEvent prayer = Assert.Single(fightAlerts.Update(FightPrayer(ft, ft.AddMinutes(28))));
        Assert.Equal("🙏 Prayer Points running low", prayer.Title);
    }

    [Fact]
    public void DeathDuringSettlingAndAfterGapUsesLastSnapshotEnemy()
    {
        var alerts = new Alerts("s1");

        // During first 30 seconds settling:
        Assert.Empty(alerts.Update(Snap(Noon, "Sam", new ActionInfo("MelvorBase:Combat", "Black Knight"), Combat())));
        AlertEvent duringSettle = Assert.Single(alerts.Died(new Death(Noon.AddSeconds(10), "Sam")));
        Assert.Equal("💀 You died to Black Knight", duringSettle.Title);

        // Settle, then gap > 30s with a new enemy, death while re-settling after gap:
        Assert.Empty(alerts.Update(Snap(Noon.AddSeconds(30), "Sam", new ActionInfo("MelvorBase:Combat", "Black Knight"), Combat())));
        DateTimeOffset afterGap = Noon.AddSeconds(70);
        Assert.Empty(alerts.Update(Snap(afterGap, "Sam", new ActionInfo("MelvorBase:Combat", "Malcs"), Combat())));
        AlertEvent afterGapDeath = Assert.Single(alerts.Died(new Death(afterGap.AddSeconds(5), "Sam")));
        Assert.Equal("💀 You died to Malcs", afterGapDeath.Title);

        // Death for another character does not use Sam's enemy.
        AlertEvent otherChar = Assert.Single(alerts.Died(new Death(afterGap.AddSeconds(6), "Bob")));
        Assert.Equal("💀 You died in a fight", otherChar.Title);
        Assert.Equal("Lost: nothing.\n\nBob", otherChar.Body);
    }

    [Fact]
    public void StopReasonSetsIdleTitleAndSupplyRunOutAndIsFixedWhenIdleStarts()
    {
        // 1. Named supply runs out -> supply resolves with "has run out", idle names the supply.
        {
            Alerts alerts = SettledAlerts(Noon, character: "Sam");
            DateTimeOffset t = Noon.AddSeconds(35);
            ActionInfo Craft(DateTimeOffset at, DateTimeOffset runsOut) =>
                new("MelvorBase:Crafting", "Leather Body",
                    [new SkillInfo("MelvorBase:Crafting", "Crafting", 50, 0, 100, null, null)],
                    [new UsedSupply("MelvorBase:Leather", "Leather", "item", 2, runsOut)]);

            Assert.Empty(alerts.Update(Snap(t, "Sam", Craft(t, t.AddHours(1)))));
            StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(5), at => Snap(at, "Sam", Craft(at, at.AddHours(1))));
            t = t.AddSeconds(5);
            AlertEvent supplyLow = Assert.Single(alerts.Update(Snap(t, "Sam", Craft(t, t.AddMinutes(10)))));
            Assert.Equal("activity.supply_low", supplyLow.Kind);

            t = t.AddSeconds(5);
            Assert.Empty(alerts.Update(Snap(t, "Sam", Craft(t, t.AddSeconds(30)))));

            DateTimeOffset stoppedAt = t.AddSeconds(5);
            IReadOnlyList<AlertEvent> ended = alerts.Update(
                Snap(stoppedAt, "Sam", stopped: new StoppedInfo(t.AddSeconds(2), null, true)) with { Action = null });
            AlertEvent supplyOut = Assert.Single(ended);
            Assert.Equal("resolved", supplyOut.State);
            Assert.Equal("🛑 Leather has run out", supplyOut.Title);
            Assert.Null(supplyOut.Fields["quantity"]);
            Assert.Null(supplyOut.Fields["runs_out_at"]);

            AlertEvent idle = Assert.Single(alerts.Update(
                Snap(stoppedAt.AddSeconds(10), "Sam", stopped: new StoppedInfo(t.AddSeconds(2), null, true)) with { Action = null }));
            Assert.Equal("⏸️ Crafting stopped: out of Leather", idle.Title);
            Assert.Equal("Leather Body, level 50, for 5 minutes.\n\nSam", idle.Body);
        }

        // 2. Hunting without named supply -> "out of traps"; Crafting without named supply -> "out of materials";
        //    supply alert for another item resolves with "The activity has ended".
        {
            Alerts alerts = SettledAlerts(Noon, character: "Sam");
            DateTimeOffset t = Noon.AddSeconds(35);
            var hunt = new ActionInfo("MelvorBase:Hunting", "Wild Wolf");
            Assert.Empty(alerts.Update(Snap(t, "Sam", hunt)));
            t = t.AddSeconds(5);
            Assert.Empty(alerts.Update(
                Snap(t, "Sam", stopped: new StoppedInfo(t.AddSeconds(-1), null, true)) with { Action = null }));
            AlertEvent idleHunt = Assert.Single(alerts.Update(
                Snap(t.AddSeconds(10), "Sam", stopped: new StoppedInfo(t.AddSeconds(-1), null, true)) with { Action = null }));
            Assert.Equal("⏸️ Hunting stopped: out of traps", idleHunt.Title);

            // Resume with Crafting and an unrelated supply open, then stop without a named supply within 2 minutes.
            t = t.AddSeconds(15);
            ActionInfo Craft(DateTimeOffset at, DateTimeOffset runsOut) =>
                new("MelvorBase:Crafting", "Leather Body", null,
                    [new UsedSupply("MelvorBase:Thread", "Thread", "item", 50, runsOut)]);
            Assert.Single(alerts.Update(Snap(t, "Sam", Craft(t, t.AddHours(1))))); // resolves idle
            StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(5), at => Snap(at, "Sam", Craft(at, at.AddHours(1))));
            t = t.AddSeconds(5);
            Assert.Single(alerts.Update(Snap(t, "Sam", Craft(t, t.AddMinutes(10))))); // opens supply for Thread
            t = t.AddSeconds(5);
            AlertEvent resolved = Assert.Single(alerts.Update(
                Snap(t, "Sam", stopped: new StoppedInfo(t.AddSeconds(-1), null, true)) with { Action = null }));
            Assert.Equal("✅ The activity has ended", resolved.Title);

            AlertEvent idleCraft = Assert.Single(alerts.Update(
                Snap(t.AddSeconds(10), "Sam", stopped: new StoppedInfo(t.AddSeconds(-1), null, true)) with { Action = null }));
            Assert.Equal("⏸️ Crafting stopped: out of materials", idleCraft.Title);
        }

        // 3. Condition 1: Stop reason is computed once when idle starts and kept across longer idle_seconds.
        {
            var longIdle = new AlertSettings { Idle = TimeSpan.FromSeconds(60) };
            Alerts alerts = SettledAlerts(Noon, longIdle, character: "Sam");
            DateTimeOffset t = Noon.AddSeconds(35);
            var mining = new ActionInfo("MelvorBase:Mining", "Mithril");
            Assert.Empty(alerts.Update(Snap(t, "Sam", mining, bank: new BankInfo(90, 100))));

            // Stopped by hand at t+5 (no log entry); at t+35 an automatic harvest loses an item with full bank.
            DateTimeOffset stopByHand = t.AddSeconds(5);
            Assert.Empty(alerts.Update(Snap(stopByHand, "Sam", bank: new BankInfo(90, 100),
                stopped: new StoppedInfo(null, null, true)) with
            { Action = null }));
            AlertEvent autoFull = Assert.Single(alerts.Update(Snap(stopByHand.AddSeconds(30), "Sam", bank: new BankInfo(100, 100),
                stopped: new StoppedInfo(null, stopByHand.AddSeconds(28), true)) with
            { Action = null }));
            Assert.Equal("bank.full", autoFull.Kind);
            AlertEvent handIdle = Assert.Single(alerts.Update(Snap(stopByHand.AddSeconds(60), "Sam", bank: new BankInfo(100, 100),
                stopped: new StoppedInfo(null, stopByHand.AddSeconds(28), true)) with
            { Action = null }));
            Assert.Equal("activity.idle", handIdle.Kind);
            Assert.Equal("⏸️ Mining stopped", handIdle.Title);

            // Resume, then stop due to full bank at stopFull; bank is emptied before idle_seconds expires -> still "the bank is full".
            DateTimeOffset resume = stopByHand.AddSeconds(65);
            Assert.Equal(2, alerts.Update(Snap(resume, "Sam", mining, bank: new BankInfo(90, 100))).Count); // resolves idle + bank_full
            DateTimeOffset stopFull = resume.AddSeconds(5);
            AlertEvent fullAtStop = Assert.Single(alerts.Update(Snap(stopFull, "Sam", bank: new BankInfo(100, 100),
                stopped: new StoppedInfo(null, stopFull.AddSeconds(-1), true)) with
            { Action = null }));
            Assert.Equal("bank.full", fullAtStop.Kind);
            AlertEvent bankEmptied = Assert.Single(alerts.Update(Snap(stopFull.AddSeconds(30), "Sam", bank: new BankInfo(50, 100),
                stopped: new StoppedInfo(null, stopFull.AddSeconds(-1), true)) with
            { Action = null }));
            Assert.Equal("bank.full", bankEmptied.Kind);
            Assert.Equal("resolved", bankEmptied.State);
            AlertEvent fullIdle = Assert.Single(alerts.Update(Snap(stopFull.AddSeconds(60), "Sam", bank: new BankInfo(50, 100),
                stopped: new StoppedInfo(null, stopFull.AddSeconds(-1), true)) with
            { Action = null }));
            Assert.Equal("activity.idle", fullIdle.Kind);
            Assert.Equal("⏸️ Mining stopped: the bank is full", fullIdle.Title);
        }
    }

    [Fact]
    public void RanchingNeedsListsEveryPresentNeedInOrder()
    {
        Alerts alerts = SettledAlerts(Noon, character: "Sam");
        DateTimeOffset t = Noon.AddSeconds(35);
        var needs = new RanchingNeeds(14, 2, 71, 1, 1, 1);
        var ranching = new RanchingInfo(10, true, null, needs);

        Assert.Empty(alerts.Update(Snap(t, "Sam", ranching: ranching)));
        StepWithoutAlert(alerts, ref t, TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(55),
            at => Snap(at, "Sam", ranching: ranching));
        AlertEvent open = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), "Sam", ranching: ranching)));
        Assert.Equal("🐄 Ranching needs you", open.Title);
        Assert.Equal(
            "✋ 14 animals want to be petted\n"
            + "🔨 2 enclosures need a repair (lowest 71%)\n"
            + "🌾 Animals are hungry in 1 enclosure\n"
            + "💔 Animals are unhappy in 1 enclosure\n"
            + "🧸 Animals are not satisfied in 1 enclosure\n\nSam · Woodcutting: Oak",
            open.Body);

        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), "Sam",
            ranching: new RanchingInfo(10, false, null, new RanchingNeeds(0, 0, null, 0, 0, 0)))));
        Assert.Equal("✅ Ranching is fine again", resolved.Title);
    }

    [Fact]
    public void BankLostOpensOnceForUntoldItemsAndResolvesWithBankFull()
    {
        Alerts alerts = SettledAlerts(Noon, character: "Sam");
        DateTimeOffset t = Noon.AddSeconds(35);

        // With room, lost list never opens bank_lost.
        Assert.Empty(alerts.Update(Snap(t, "Sam", bank: new BankInfo(90, 100, [new LostItem("MelvorBase:Shrimp", "Raw Shrimp")]))));

        // Bank nearly full opens plain bank alert.
        AlertEvent nearly = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), "Sam", bank: new BankInfo(96, 100, []))));
        Assert.Equal("bank.nearly_full", nearly.Kind);

        // Bank full with Raw Lobster already lost -> bank resolves plain; bank_full names Raw Lobster.
        IReadOnlyList<AlertEvent> toFull = alerts.Update(Snap(t.AddSeconds(10), "Sam",
            bank: new BankInfo(100, 100, [new LostItem("MelvorBase:Raw_Lobster", "Raw Lobster")])));
        Assert.Equal(2, toFull.Count);
        Assert.Equal("🛑 Bank is full", toFull[0].Title);
        Assert.Equal("Sam · Woodcutting: Oak", toFull[0].Body);
        Assert.Equal("bank.full", toFull[1].Kind);
        Assert.Equal("🛑 Bank is full", toFull[1].Title);
        Assert.Equal("Lost: Raw Lobster.\n\nSam · Woodcutting: Oak", toFull[1].Body);

        // Example Ring lost while bank_full is open -> bank_lost opens once, naming only Example Ring.
        AlertEvent lostOpened = Assert.Single(alerts.Update(Snap(t.AddSeconds(15), "Sam",
            bank: new BankInfo(100, 100,
            [
                new LostItem("MelvorBase:Ring", "Example Ring"),
                new LostItem("MelvorBase:Raw_Lobster", "Raw Lobster"),
            ]))));
        Assert.Equal("bank.item_lost", lostOpened.Kind);
        Assert.Equal("warn", lostOpened.Severity);
        Assert.Equal("open", lostOpened.State);
        Assert.Equal("melvor-idle-2:Sam:bank_lost", lostOpened.DedupeKey);
        Assert.Equal("🎒 Items are being lost", lostOpened.Title);
        Assert.Equal("Lost: Example Ring.\n\nSam · Woodcutting: Oak", lostOpened.Body);

        // Another new loss while bank_lost is open -> no duplicate.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(20), "Sam",
            bank: new BankInfo(100, 100, [new LostItem("MelvorBase:Gem", "Gem")]))));

        // Bank recovers (> 8 free) -> both bank_full and bank_lost resolve in the same update with the same text.
        IReadOnlyList<AlertEvent> resolved = alerts.Update(Snap(t.AddSeconds(25), "Sam",
            bank: new BankInfo(91, 100, [])));
        Assert.Equal(2, resolved.Count);
        Assert.Equal(["melvor-idle-2:Sam:bank_full", "melvor-idle-2:Sam:bank_lost"], resolved.Select(e => e.DedupeKey));
        Assert.All(resolved, e =>
        {
            Assert.Equal("resolved", e.State);
            Assert.Equal("✅ Bank has room again", e.Title);
            Assert.Equal("9 slots left of 100.\n\nSam · Woodcutting: Oak", e.Body);
        });

        // Clearing < 8 slots while bank_full is open forgets told items so a re-loss opens bank_lost.
        Assert.Single(alerts.Update(Snap(t.AddSeconds(30), "Sam",
            bank: new BankInfo(100, 100, [new LostItem("MelvorBase:Raw_Lobster", "Raw Lobster")]))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(35), "Sam", bank: new BankInfo(95, 100, []))));
        AlertEvent reLost = Assert.Single(alerts.Update(Snap(t.AddSeconds(40), "Sam",
            bank: new BankInfo(100, 100, [new LostItem("MelvorBase:Raw_Lobster", "Raw Lobster")]))));
        Assert.Equal("bank.item_lost", reLost.Kind);
        Assert.Equal("Lost: Raw Lobster.\n\nSam · Woodcutting: Oak", reLost.Body);
    }

    [Fact]
    public void FeedOpensResolvesMovesAcrossLimitsAndSwitchesToFeedOut()
    {
        // 1. Back and forth across 12h / 18h, plus custom wine hours governing feed.
        {
            var custom = new AlertSettings { WineOpenTime = TimeSpan.FromHours(6), WineResolveTime = TimeSpan.FromHours(10) };
            Alerts alerts = SettledAlerts(Noon, custom, character: "Sam");
            DateTimeOffset t = Noon.AddSeconds(35);

            RanchingInfo Ranch(params FeedSupply[] feed) =>
                new(4, false, t.AddHours(1), new RanchingNeeds(0, 0, null, 0, 0, 0), feed)
                {
                    FeedingInterval = TimeSpan.FromHours(1),
                };

            // 7 hours > 6h custom open limit -> nothing opens.
            Assert.Empty(alerts.Update(Snap(t, "Sam", ranching: Ranch(new FeedSupply("MelvorBase:Hay", "Hay", 800, 100, t.AddHours(7))))));
            // 6 hours -> opens once.
            t = t.AddSeconds(5);
            AlertEvent open = Assert.Single(alerts.Update(Snap(t, "Sam", ranching: Ranch(new FeedSupply("MelvorBase:Hay", "Hay", 700, 100, t.AddHours(6))))));
            Assert.Equal("ranching.feed_low", open.Kind);
            Assert.Equal("info", open.Severity);
            Assert.Equal("melvor-idle-2:Sam:feed", open.DedupeKey);

            // Moves to 9h (between 6h and 10h) and back to 5h -> stays open, no duplicate.
            t = t.AddSeconds(5);
            Assert.Empty(alerts.Update(Snap(t, "Sam", ranching: Ranch(new FeedSupply("MelvorBase:Hay", "Hay", 1000, 100, t.AddHours(9))))));
            t = t.AddSeconds(5);
            Assert.Empty(alerts.Update(Snap(t, "Sam", ranching: Ranch(new FeedSupply("MelvorBase:Hay", "Hay", 600, 100, t.AddHours(5))))));

            // Unknown time (timer not running or interval unknown) resolves nothing.
            t = t.AddSeconds(5);
            Assert.Empty(alerts.Update(Snap(t, "Sam", ranching: new RanchingInfo(
                4, false, null, new RanchingNeeds(0, 0, null, 0, 0, 0),
                [new FeedSupply("MelvorBase:Hay", "Hay", 2000, 100, null)])
            {
                FeedingInterval = TimeSpan.FromHours(1),
            })));
            t = t.AddSeconds(5);
            Assert.Empty(alerts.Update(Snap(t, "Sam", ranching: new RanchingInfo(
                4, false, t.AddHours(1), new RanchingNeeds(0, 0, null, 0, 0, 0),
                [new FeedSupply("MelvorBase:Hay", "Hay", 2000, 100, null)]))));

            // Over 10h -> resolves with restocked.
            t = t.AddSeconds(5);
            AlertEvent resolved = Assert.Single(alerts.Update(Snap(t, "Sam", ranching: Ranch(new FeedSupply("MelvorBase:Hay", "Hay", 1200, 100, t.AddHours(11))))));
            Assert.Equal("resolved", resolved.State);
            Assert.Equal("✅ Hay restocked", resolved.Title);
        }

        // 2. Condition 2: Hay open as feed, Barley goes to 0 -> resolving feed uses Barley (never "Hay has run out"),
        //    then Barley restocked past 18h resolves feed_out and Hay opens as low on next snapshot.
        {
            Alerts alerts = SettledAlerts(Noon, character: "Sam");
            DateTimeOffset t = Noon.AddSeconds(35);

            RanchingInfo Ranch(params FeedSupply[] feed) =>
                new(4, false, t.AddHours(1), new RanchingNeeds(0, 0, null, 0, 0, 0), feed)
                {
                    FeedingInterval = TimeSpan.FromHours(1),
                };

            var hayLow = new FeedSupply("MelvorBase:Hay", "Hay", 2640, 240, t.AddHours(11));
            var barleyOk = new FeedSupply("MelvorBase:Barley", "Barley", 2000, 100, t.AddHours(20));
            AlertEvent hayOpen = Assert.Single(alerts.Update(Snap(t, "Sam", ranching: Ranch(hayLow, barleyOk))));
            Assert.Equal("🌾 Hay running low", hayOpen.Title);

            t = t.AddSeconds(5);
            var hayStillLow = new FeedSupply("MelvorBase:Hay", "Hay", 2400, 240, t.AddHours(10));
            var barleyOut = new FeedSupply("MelvorBase:Barley", "Barley", 0, 100, t.AddHours(1));
            IReadOnlyList<AlertEvent> switched = alerts.Update(Snap(t, "Sam", ranching: Ranch(hayStillLow, barleyOut)));
            Assert.Equal(2, switched.Count);

            AlertEvent resolvedFeed = switched[0];
            Assert.Equal("resolved", resolvedFeed.State);
            Assert.Equal("melvor-idle-2:Sam:feed", resolvedFeed.DedupeKey);
            Assert.Equal("🛑 Barley has run out", resolvedFeed.Title);
            Assert.DoesNotContain("Hay", resolvedFeed.Title);
            Assert.Equal("MelvorBase:Barley", resolvedFeed.Fields["item_id"]);
            Assert.Equal(0, resolvedFeed.Fields["quantity"]);
            Assert.Equal(t.AddHours(1), resolvedFeed.Fields["runs_out_at"]);

            AlertEvent outBarley = switched[1];
            Assert.Equal("open", outBarley.State);
            Assert.Equal("ranching.feed_out", outBarley.Kind);
            Assert.Equal("warn", outBarley.Severity);
            Assert.Equal("melvor-idle-2:Sam:feed_out", outBarley.DedupeKey);
            Assert.Equal("🛑 Out of Barley", outBarley.Title);

            // Barley restocked past 18h resolves feed_out and returns without opening Hay yet.
            t = t.AddSeconds(5);
            var barleyRestocked = new FeedSupply("MelvorBase:Barley", "Barley", 2000, 100, t.AddHours(20));
            AlertEvent outResolved = Assert.Single(alerts.Update(Snap(t, "Sam", ranching: Ranch(hayStillLow, barleyRestocked))));
            Assert.Equal("resolved", outResolved.State);
            Assert.Equal("melvor-idle-2:Sam:feed_out", outResolved.DedupeKey);
            Assert.Equal("✅ Barley restocked", outResolved.Title);

            // Next snapshot: Hay opens as low again.
            t = t.AddSeconds(5);
            AlertEvent hayAgain = Assert.Single(alerts.Update(Snap(t, "Sam", ranching: Ranch(hayStillLow, barleyRestocked))));
            Assert.Equal("🌾 Hay running low", hayAgain.Title);

            // PerFeeding drops to 0 -> resolves as no longer used.
            t = t.AddSeconds(5);
            AlertEvent hayUnused = Assert.Single(alerts.Update(Snap(t, "Sam",
                ranching: Ranch(new FeedSupply("MelvorBase:Hay", "Hay", 2400, 0, null), barleyRestocked))));
            Assert.Equal("resolved", hayUnused.State);
            Assert.Equal("✅ Hay is no longer used", hayUnused.Title);
        }
    }

    [Fact]
    public void FeedEvaluatesAllFeedsBeyondTopTen()
    {
        Alerts alerts = SettledAlerts(Noon, character: "Sam");
        DateTimeOffset t = Noon.AddSeconds(35);
        TimeSpan interval = TimeSpan.FromHours(1);

        RanchingInfo BuildRanch(DateTimeOffset? nextFeedingAt, IReadOnlyList<FeedReading> readings)
        {
            IReadOnlyList<FeedSupply>? all = RanchReadings.AllFeed(readings, nextFeedingAt, interval);
            IReadOnlyList<FeedSupply>? capped = RanchReadings.CapFeed(all);
            return new RanchingInfo(12, false, nextFeedingAt, new RanchingNeeds(0, 0, null, 0, 0, 0), capped)
            {
                FeedingInterval = interval,
                AllFeed = all,
            };
        }

        List<FeedReading> WithHay(int hayQty)
        {
            var list = new List<FeedReading> { new("MelvorBase:Hay", "Hay", hayQty, 10, 0) };
            for (int i = 1; i <= 10; i++)
                list.Add(new FeedReading($"MelvorBase:F{i:D2}", $"F{i:D2}", 130 + i, 10, 0));
            return list;
        }

        // 100 Hay -> 10h left -> opens feed for Hay (sorts 1st).
        AlertEvent opened = Assert.Single(alerts.Update(Snap(t, "Sam", ranching: BuildRanch(t.AddHours(1), WithHay(100)))));
        Assert.Equal("🌾 Hay running low", opened.Title);

        // Restock Hay to 150 (15h) while 10 other feeds are 13h..14h -> Hay sorts 11th (cut from Feed), stays open.
        t = t.AddSeconds(5);
        RanchingInfo midRanch = BuildRanch(t.AddHours(1), WithHay(150));
        Assert.Equal(10, midRanch.Feed!.Count);
        Assert.DoesNotContain(midRanch.Feed, f => f.Id == "MelvorBase:Hay");
        Assert.Empty(alerts.Update(Snap(t, "Sam", ranching: midRanch)));

        // Restock Hay to 200 (20h > 18h) -> still sorts 11th (cut from Feed), resolves as "restocked" (not "no longer used").
        t = t.AddSeconds(5);
        RanchingInfo fullRanch = BuildRanch(t.AddHours(1), WithHay(200));
        Assert.Equal(10, fullRanch.Feed!.Count);
        Assert.DoesNotContain(fullRanch.Feed, f => f.Id == "MelvorBase:Hay");
        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t, "Sam", ranching: fullRanch)));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("melvor-idle-2:Sam:feed", resolved.DedupeKey);
        Assert.Equal("✅ Hay restocked", resolved.Title);
        Assert.Equal(200, resolved.Fields["quantity"]);
        Assert.Equal(t.AddHours(20), resolved.Fields["runs_out_at"]);

        // Timer not running (all RunsOutAt null) with 11 feeds: 11th alphabetically ("MelvorBase:Zucchini") is empty -> opens feed_out.
        t = t.AddSeconds(5);
        var noTimerReadings = new List<FeedReading>();
        for (int i = 1; i <= 10; i++)
            noTimerReadings.Add(new FeedReading($"MelvorBase:F{i:D2}", $"F{i:D2}", 500, 10, 0));
        noTimerReadings.Add(new FeedReading("MelvorBase:Zucchini", "Zucchini", 0, 10, 0));

        RanchingInfo noTimerRanch = BuildRanch(null, noTimerReadings);
        Assert.Equal(10, noTimerRanch.Feed!.Count);
        Assert.DoesNotContain(noTimerRanch.Feed, f => f.Id == "MelvorBase:Zucchini");
        AlertEvent zucOut = Assert.Single(alerts.Update(Snap(t, "Sam", ranching: noTimerRanch)));
        Assert.Equal("ranching.feed_out", zucOut.Kind);
        Assert.Equal("🛑 Out of Zucchini", zucOut.Title);
        Assert.Equal("MelvorBase:Zucchini", zucOut.Fields["item_id"]);
    }

    [Fact]
    public void FeedResolvesOverHundredYearsButNotWhenTimerStopped()
    {
        TimeSpan interval = TimeSpan.FromHours(1);

        RanchingInfo BuildRanch(DateTimeOffset? nextFeedingAt, params FeedReading[] readings)
        {
            IReadOnlyList<FeedSupply>? all = RanchReadings.AllFeed(readings, nextFeedingAt, interval);
            IReadOnlyList<FeedSupply>? capped = RanchReadings.CapFeed(all);
            return new RanchingInfo(2, false, nextFeedingAt, new RanchingNeeds(0, 0, null, 0, 0, 0), capped)
            {
                FeedingInterval = interval,
                AllFeed = all,
            };
        }

        // Case 1: feed (low) -> timer stopped with 1,000,000 does not resolve; timer running with 1,000,000 (>100y) resolves as restocked.
        {
            Alerts alerts = SettledAlerts(Noon, character: "Sam");
            DateTimeOffset t = Noon.AddSeconds(35);

            AlertEvent opened = Assert.Single(alerts.Update(Snap(t, "Sam",
                ranching: BuildRanch(t.AddHours(1),
                    new FeedReading("MelvorBase:Hay", "Hay", 10, 1, 0),
                    new FeedReading("MelvorBase:Barley", "Barley", 8, 1, 0)))));
            Assert.Equal("🌾 Barley running low", opened.Title);

            t = t.AddSeconds(5);
            Assert.Empty(alerts.Update(Snap(t, "Sam",
                ranching: BuildRanch(null,
                    new FeedReading("MelvorBase:Hay", "Hay", 10, 1, 0),
                    new FeedReading("MelvorBase:Barley", "Barley", 1_000_000, 1, 0)))));

            t = t.AddSeconds(5);
            AlertEvent resolved = Assert.Single(alerts.Update(Snap(t, "Sam",
                ranching: BuildRanch(t.AddHours(1),
                    new FeedReading("MelvorBase:Hay", "Hay", 10, 1, 0),
                    new FeedReading("MelvorBase:Barley", "Barley", 1_000_000, 1, 0)))));
            Assert.Equal("resolved", resolved.State);
            Assert.Equal("melvor-idle-2:Sam:feed", resolved.DedupeKey);
            Assert.Equal("✅ Barley restocked", resolved.Title);
            Assert.Equal("1,000,000 left.\n\nSam · Woodcutting: Oak", resolved.Body);
            Assert.Equal(1_000_000, resolved.Fields["quantity"]);
            Assert.Null(resolved.Fields["runs_out_at"]);

            // Next snapshot can now open Hay as low.
            t = t.AddSeconds(5);
            AlertEvent hayOpen = Assert.Single(alerts.Update(Snap(t, "Sam",
                ranching: BuildRanch(t.AddHours(1),
                    new FeedReading("MelvorBase:Hay", "Hay", 10, 1, 0),
                    new FeedReading("MelvorBase:Barley", "Barley", 1_000_000, 1, 0)))));
            Assert.Equal("🌾 Hay running low", hayOpen.Title);
        }

        // Case 2: feed_out -> timer stopped with 1,000,000 does not resolve; timer running with 1,000,000 (>100y) resolves as restocked.
        {
            Alerts alerts = SettledAlerts(Noon, character: "Sam");
            DateTimeOffset t = Noon.AddSeconds(35);

            AlertEvent outOpened = Assert.Single(alerts.Update(Snap(t, "Sam",
                ranching: BuildRanch(t.AddHours(1), new FeedReading("MelvorBase:Hay", "Hay", 0, 1, 0)))));
            Assert.Equal("ranching.feed_out", outOpened.Kind);

            t = t.AddSeconds(5);
            Assert.Empty(alerts.Update(Snap(t, "Sam",
                ranching: BuildRanch(null, new FeedReading("MelvorBase:Hay", "Hay", 1_000_000, 1, 0)))));

            t = t.AddSeconds(5);
            AlertEvent resolved = Assert.Single(alerts.Update(Snap(t, "Sam",
                ranching: BuildRanch(t.AddHours(1), new FeedReading("MelvorBase:Hay", "Hay", 1_000_000, 1, 0)))));
            Assert.Equal("resolved", resolved.State);
            Assert.Equal("melvor-idle-2:Sam:feed_out", resolved.DedupeKey);
            Assert.Equal("✅ Hay restocked", resolved.Title);
            Assert.Equal(1_000_000, resolved.Fields["quantity"]);
            Assert.Null(resolved.Fields["runs_out_at"]);
        }
    }

    [Fact]
    public void ClosingCharacterResolvesFeedFeedOutAndBankLostWithNullFields()
    {
        // Case 1: feed and bank_lost open when Alice closes.
        {
            Alerts alerts = SettledAlerts(Noon, character: "Alice");
            DateTimeOffset t = Noon.AddSeconds(35);

            var ranch = new RanchingInfo(2, false, t.AddHours(1), new RanchingNeeds(0, 0, null, 0, 0, 0),
                [new FeedSupply("MelvorBase:Hay", "Hay", 1000, 100, t.AddHours(9))])
            {
                FeedingInterval = TimeSpan.FromHours(1),
            };
            Assert.Equal(2, alerts.Update(Snap(t, "Alice", ranching: ranch, bank: new BankInfo(100, 100, []))).Count);
            AlertEvent bankLost = Assert.Single(alerts.Update(Snap(t.AddSeconds(5), "Alice",
                ranching: ranch, bank: new BankInfo(100, 100, [new LostItem("MelvorBase:Ore", "Ore")]))));
            Assert.Equal("bank.item_lost", bankLost.Kind);

            IReadOnlyList<AlertEvent> closed = alerts.Closed(t.AddSeconds(10));
            Assert.Equal(3, closed.Count);
            Assert.Equal(
                ["melvor-idle-2:Alice:feed", "melvor-idle-2:Alice:bank_full", "melvor-idle-2:Alice:bank_lost"],
                closed.Select(e => e.DedupeKey));
            Assert.All(closed, e =>
            {
                Assert.Equal("resolved", e.State);
                Assert.Equal("✅ Character closed", e.Title);
                Assert.Equal("Alice", e.Body);
            });

            Assert.Equal(["character", "item_id", "quantity", "runs_out_at"], closed[0].Fields.Keys.OrderBy(k => k));
            Assert.Equal("Alice", closed[0].Fields["character"]);
            Assert.Null(closed[0].Fields["item_id"]);
            Assert.Null(closed[0].Fields["quantity"]);
            Assert.Null(closed[0].Fields["runs_out_at"]);

            Assert.Equal(["character", "free", "max", "used"], closed[2].Fields.Keys.OrderBy(k => k));
            Assert.Equal("Alice", closed[2].Fields["character"]);
            Assert.Null(closed[2].Fields["free"]);
            Assert.Null(closed[2].Fields["max"]);
            Assert.Null(closed[2].Fields["used"]);
        }

        // Case 2: feed_out open when Bob closes.
        {
            Alerts alerts = SettledAlerts(Noon, character: "Bob");
            DateTimeOffset t = Noon.AddSeconds(35);

            var ranch = new RanchingInfo(2, false, t.AddHours(1), new RanchingNeeds(0, 0, null, 0, 0, 0),
                [new FeedSupply("MelvorBase:Hay", "Hay", 12, 240, t.AddHours(1))])
            {
                FeedingInterval = TimeSpan.FromHours(1),
            };
            AlertEvent feedOut = Assert.Single(alerts.Update(Snap(t, "Bob", ranching: ranch)));
            Assert.Equal("ranching.feed_out", feedOut.Kind);

            AlertEvent closed = Assert.Single(alerts.Closed(t.AddSeconds(5)));
            Assert.Equal("resolved", closed.State);
            Assert.Equal("✅ Character closed", closed.Title);
            Assert.Equal("Bob", closed.Body);
            Assert.Equal("melvor-idle-2:Bob:feed_out", closed.DedupeKey);
            Assert.Equal(["character", "item_id", "quantity", "runs_out_at"], closed.Fields.Keys.OrderBy(k => k));
            Assert.Equal("Bob", closed.Fields["character"]);
            Assert.Null(closed.Fields["item_id"]);
            Assert.Null(closed.Fields["quantity"]);
            Assert.Null(closed.Fields["runs_out_at"]);
        }
    }
}
