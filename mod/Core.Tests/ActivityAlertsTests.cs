using MelvorLink.Core;
using Xunit;

namespace MelvorLink.Core.Tests;

public class ActivityAlertsTests
{
    static readonly TimeSpan Offset = TimeSpan.FromHours(13);
    static readonly DateTimeOffset Base = new(2026, 12, 29, 2, 51, 0, Offset);

    static Snapshot Snap(
        DateTimeOffset at,
        string character = "Sam",
        ActionInfo? action = null,
        CombatInfo? combat = null,
        FarmingInfo? farming = null,
        BonfireInfo? bonfire = null) =>
        new(at, "running", character, action, combat, farming, null, null, null, bonfire);

    static ActionInfo Thieving(string target = "Farmer", HeldItem? food = null, IReadOnlyList<UsedSupply>? supplies = null) =>
        new("MelvorBase:Thieving", target, [new SkillInfo("MelvorBase:Thieving", "Thieving", 40, 0, 100, null, null)], supplies, Food: food);

    static ActionInfo Agility(string target = "Gnome Course", HeldItem? food = null) =>
        new("MelvorBase:Agility", target, [new SkillInfo("MelvorBase:Agility", "Agility", 40, 0, 100, null, null)], Food: food);

    static ActionInfo Fishing(string target = "Trout", HeldItem? bait = null, IReadOnlyList<UsedSupply>? supplies = null) =>
        new("MelvorBase:Fishing", target, [new SkillInfo("MelvorBase:Fishing", "Fishing", 40, 0, 100, null, null)], supplies, Bait: bait);

    static ActionInfo Hunting(string target = "Wild Wolf", HeldItem? bait = null, IReadOnlyList<UsedSupply>? supplies = null) =>
        new("MelvorBase:Hunting", target, [new SkillInfo("MelvorBase:Hunting", "Hunting", 40, 0, 100, null, null)], supplies, Bait: bait);

    static Alerts Settled(DateTimeOffset? start = null, ActionInfo? action = null, AlertSettings? settings = null, string character = "Sam")
    {
        var alerts = new Alerts("s1", settings);
        DateTimeOffset t0 = start ?? Base;
        ActionInfo initial = action ?? new ActionInfo("MelvorBase:Woodcutting", "Oak");
        Assert.Empty(alerts.Update(Snap(t0, character, initial)));
        Assert.Empty(alerts.Update(Snap(t0.AddSeconds(30), character, initial)));
        return alerts;
    }

    [Fact]
    public void ThievingAndAgilityDeathsEmitActivityDeathAndKeepIdleAwayUntilAnotherActionStops()
    {
        Alerts alerts = Settled(action: Thieving("Farmer", new HeldItem("bread", "Bread", 5)));
        DateTimeOffset t = Base.AddSeconds(35);

        AlertEvent thievingLost = Assert.Single(alerts.Died(
            new Death(t, "Sam", "MelvorBase:Gloves", 1, "Thieving Gloves", DeathPlace.Thieving)));
        Assert.Equal("activity.death", thievingLost.Kind);
        Assert.Equal("error", thievingLost.Severity);
        Assert.Null(thievingLost.State);
        Assert.Null(thievingLost.DedupeKey);
        Assert.Equal("💀 You died while thieving", thievingLost.Title);
        Assert.Equal("Lost: 1 Thieving Gloves.\n\nSam", thievingLost.Body);
        Assert.Equal("Sam", thievingLost.Fields["character"]);
        Assert.Equal("MelvorBase:Gloves", thievingLost.Fields["item_id"]);
        Assert.Equal(1, thievingLost.Fields["quantity"]);

        // No idle alert follows after death while idle.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), action: null)));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(20), action: null)));

        // Positive half: once another action runs and stops, idle opens.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(25), action: Fishing("Trout"))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(30), action: null)));
        AlertEvent idle = Assert.Single(alerts.Update(Snap(t.AddSeconds(40), action: null)));
        Assert.Equal("activity.idle", idle.Kind);

        // Thieving death with nothing lost and agility death.
        AlertEvent thievingNothing = Assert.Single(alerts.Died(new Death(t.AddSeconds(45), "Sam", Place: DeathPlace.Thieving)));
        Assert.Equal("💀 You died while thieving", thievingNothing.Title);
        Assert.Equal("Lost: nothing.\n\nSam", thievingNothing.Body);
        Assert.Null(thievingNothing.Fields["item_id"]);
        Assert.Null(thievingNothing.Fields["quantity"]);

        AlertEvent agility = Assert.Single(alerts.Died(
            new Death(t.AddSeconds(50), "Sam", "MelvorBase:Boots", 1, "Boots", DeathPlace.Agility)));
        Assert.Equal("activity.death", agility.Kind);
        Assert.Equal("💀 You died on an agility course", agility.Title);
        Assert.Equal("Lost: 1 Boots.\n\nSam", agility.Body);
    }

    [Fact]
    public void ActivityFoodOpensResolvesMovesBackAndForthAndHandlesTargetOrSkillChanges()
    {
        var bread10 = new HeldItem("MelvorBase:Bread", "Bread", 10);
        var bread0 = new HeldItem("MelvorBase:Bread", "Bread", 0);
        var bread1 = new HeldItem("MelvorBase:Bread", "Bread", 1);
        var bread20 = new HeldItem("MelvorBase:Bread", "Bread", 20);
        var trout50 = new HeldItem("MelvorBase:Trout", "Trout", 50);

        // Food at 0 from the start never alerts.
        Alerts alerts = Settled(action: Thieving("Farmer", bread0));
        DateTimeOffset t = Base.AddSeconds(35);
        Assert.Empty(alerts.Update(Snap(t, action: Thieving("Farmer", bread0))));

        // Positive half: once food is above 0 and drops to 0, it alerts.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), action: Thieving("Farmer", bread10))));
        AlertEvent opened = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), action: Thieving("Farmer", bread0))));
        Assert.Equal("activity.food_out", opened.Kind);
        Assert.Equal("error", opened.Severity);
        Assert.Equal("open", opened.State);
        Assert.Equal("melvor-idle-2:Sam:food_out", opened.DedupeKey);
        Assert.Equal("🛑 No food left", opened.Title);
        Assert.Equal("Sam · Thieving: Farmer", opened.Body);

        // Null food on the same skill and target leaves it open.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(15), action: Thieving("Farmer", null))));

        // Restocking to 1 (> 0) resolves it, but <= 15 does not re-arm on the same skill and target.
        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(20), action: Thieving("Farmer", bread1))));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("activity.food_out", resolved.Kind);
        Assert.Equal("✅ Bread restocked", resolved.Title);
        Assert.Equal("1 left.\n\nSam · Thieving: Farmer", resolved.Body);
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(25), action: Thieving("Farmer", bread0))));

        // Going above 15 re-arms, so 0 opens again.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(30), action: Thieving("Farmer", bread20))));
        Assert.Single(alerts.Update(Snap(t.AddSeconds(35), action: Thieving("Farmer", bread0))));

        // Different target on the same skill resolves as ended; switching straight to 0 food never alerts.
        AlertEvent targetChanged = Assert.Single(alerts.Update(Snap(t.AddSeconds(40), action: Thieving("Guard", bread0))));
        Assert.Equal("resolved", targetChanged.State);
        Assert.Equal("✅ The activity has ended", targetChanged.Title);
        Assert.Equal("Sam · Thieving: Guard", targetChanged.Body);
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(45), action: Thieving("Guard", bread0))));

        // Two skills in a row with the same food: armed on Thieving, then Agility starts at 0 -> no alert.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(50), action: Thieving("Guard", trout50))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(55), action: Agility("Gnome Course", trout50 with { Quantity = 0 }))));

        // Arm on Agility, open on Agility, then resolve across gap & closing.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(60), action: Agility("Gnome Course", trout50))));
        Assert.Single(alerts.Update(Snap(t.AddSeconds(65), action: Agility("Gnome Course", trout50 with { Quantity = 0 }))));

        // Gap > 30s keeps the open alert and armed state during settle.
        DateTimeOffset afterGap = t.AddSeconds(120);
        Assert.Empty(alerts.Update(Snap(afterGap, action: Agility("Gnome Course", trout50 with { Quantity = 0 }))));
        Assert.Empty(alerts.Update(Snap(afterGap.AddSeconds(30), action: Agility("Gnome Course", trout50 with { Quantity = 0 }))));

        // Character closed resolves with null fields.
        AlertEvent closed = Assert.Single(alerts.Closed(afterGap.AddSeconds(35)));
        Assert.Equal("resolved", closed.State);
        Assert.Equal("✅ Character closed", closed.Title);
        Assert.Null(closed.Fields["item_id"]);
        Assert.Null(closed.Fields["quantity"]);
    }

    [Fact]
    public void FightFoodOutResolvingOverGapDelaysActivityFoodOutToNextSnapshot()
    {
        Alerts alerts = Settled();
        DateTimeOffset t = Base.AddSeconds(35);

        // Fight food runs out -> combat.food_out opens.
        var fightAction = new ActionInfo("MelvorBase:Combat", "Goblin");
        AlertEvent combatOut = Assert.Single(alerts.Update(Snap(t, action: fightAction,
            combat: new CombatInfo(100, 100, new Supply("bread", 0), null, null))));
        Assert.Equal("combat.food_out", combatOut.Kind);

        // Gap > 30s, then during settling player switches to Thieving, arms bread (> 0) and runs out (0).
        DateTimeOffset wake = t.AddMinutes(2);
        Assert.Empty(alerts.Update(Snap(wake, action: Thieving("Farmer", new HeldItem("bread", "Bread", 5)))));
        Assert.Empty(alerts.Update(Snap(wake.AddSeconds(15), action: Thieving("Farmer", new HeldItem("bread", "Bread", 0)))));

        // First settled snapshot resolves combat.food_out and does NOT open activity.food_out yet.
        AlertEvent resolvedCombat = Assert.Single(alerts.Update(Snap(wake.AddSeconds(30),
            action: Thieving("Farmer", new HeldItem("bread", "Bread", 0)))));
        Assert.Equal("combat.food_out", resolvedCombat.Kind);
        Assert.Equal("resolved", resolvedCombat.State);
        Assert.Equal("✅ The fight has ended", resolvedCombat.Title);

        // Next snapshot opens activity.food_out.
        AlertEvent activityOut = Assert.Single(alerts.Update(Snap(wake.AddSeconds(35),
            action: Thieving("Farmer", new HeldItem("bread", "Bread", 0)))));
        Assert.Equal("activity.food_out", activityOut.Kind);
        Assert.Equal("open", activityOut.State);
        Assert.Equal("🛑 No food left", activityOut.Title);
    }

    [Fact]
    public void BaitOutAndSupplyEmojisWorkAcrossFishingAndHunting()
    {
        var bait10 = new HeldItem("MelvorBase:Feather_Bait", "Feather Bait", 10);
        var bait0 = new HeldItem("MelvorBase:Feather_Bait", "Feather Bait", 0);
        var bait1 = new HeldItem("MelvorBase:Feather_Bait", "Feather Bait", 1);
        var bait20 = new HeldItem("MelvorBase:Feather_Bait", "Feather Bait", 20);

        Alerts alerts = Settled(action: Fishing("Trout", bait10));
        DateTimeOffset t = Base.AddSeconds(35);

        AlertEvent opened = Assert.Single(alerts.Update(Snap(t, action: Fishing("Trout", bait0))));
        Assert.Equal("activity.bait_out", opened.Kind);
        Assert.Equal("info", opened.Severity);
        Assert.Equal("open", opened.State);
        Assert.Equal("melvor-idle-2:Sam:bait_out", opened.DedupeKey);
        Assert.Equal("🪱 Feather Bait has run out", opened.Title);
        Assert.Equal("Sam · Fishing: Trout", opened.Body);

        // Null bait on same skill and target stays open.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), action: Fishing("Trout", null))));

        // Restock resolves; moving 1 -> 0 does not re-open; > 15 re-arms.
        AlertEvent restocked = Assert.Single(alerts.Update(Snap(t.AddSeconds(10), action: Fishing("Trout", bait1))));
        Assert.Equal("resolved", restocked.State);
        Assert.Equal("✅ Feather Bait restocked", restocked.Title);
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(15), action: Fishing("Trout", bait0))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(20), action: Fishing("Trout", bait20))));
        Assert.Single(alerts.Update(Snap(t.AddSeconds(25), action: Fishing("Trout", bait0))));

        // Skill change resolves as ended.
        AlertEvent ended = Assert.Single(alerts.Update(Snap(t.AddSeconds(30), action: Hunting("Wild Wolf"))));
        Assert.Equal("resolved", ended.State);
        Assert.Equal("✅ The activity has ended", ended.Title);

        // Supply alert emojis: 🍖 for action.food, 🪱 for action.bait (even while hunting), 📦 when multiple are low.
        var food = new HeldItem("MelvorBase:Food", "Cooked Trout", 500);
        var thievingSupplies = new UsedSupply[] { new("MelvorBase:Food", "Cooked Trout", "item", 500, t.AddMinutes(90)) };
        DateTimeOffset armStart = t.AddSeconds(35);
        for (int s = 0; s <= 300; s += 20)
        {
            Assert.Empty(alerts.Update(Snap(armStart.AddSeconds(s),
                action: Thieving("Farmer", food, [thievingSupplies[0] with { RunsOutAt = armStart.AddSeconds(s).AddMinutes(90) }]))));
        }
        DateTimeOffset foodLowAt = armStart.AddSeconds(305);
        AlertEvent foodSupply = Assert.Single(alerts.Update(Snap(foodLowAt,
            action: Thieving("Farmer", food, [new UsedSupply("MelvorBase:Food", "Cooked Trout", "item", 40, foodLowAt.AddMinutes(20))]))));
        Assert.Equal("🍖 Cooked Trout running low", foodSupply.Title);

        // Hunting with bait: bait gets 🪱 instead of 🪤.
        var huntBait = new HeldItem("MelvorBase:Bait", "Raw Meat", 500);
        DateTimeOffset huntStart = foodLowAt.AddSeconds(5);
        for (int s = 0; s <= 300; s += 20)
        {
            DateTimeOffset cur = huntStart.AddSeconds(s);
            ActionInfo hunt = Hunting("Wild Wolf", huntBait,
                [new UsedSupply("MelvorBase:Bait", "Raw Meat", "item", 500, cur.AddMinutes(90))]);
            IReadOnlyList<AlertEvent> evs = alerts.Update(Snap(cur, action: hunt));
            if (s == 0)
                Assert.Equal("✅ The activity has ended", Assert.Single(evs).Title);
            else
                Assert.Empty(evs);
        }
        DateTimeOffset baitLowAt = huntStart.AddSeconds(305);
        AlertEvent baitSupply = Assert.Single(alerts.Update(Snap(baitLowAt,
            action: Hunting("Wild Wolf", huntBait,
                [new UsedSupply("MelvorBase:Bait", "Raw Meat", "item", 20, baitLowAt.AddMinutes(20))]))));
        Assert.Equal("🪱 Raw Meat running low", baitSupply.Title);
    }

    [Fact]
    public void BonfireOpensResolvesAllThreeWaysAndIgnoresNullOrUnknownTime()
    {
        Alerts alerts = Settled(action: Hunting("Wild Wolf"));
        DateTimeOffset t = Base;

        // Unknown time or null bonfire neither opens nor resolves.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(35), action: Hunting("Wild Wolf"), bonfire: null)));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(40), action: Hunting("Wild Wolf"), bonfire: new BonfireInfo(true, null))));

        // Burning within 30m opens.
        DateTimeOffset tOpen = t.AddSeconds(45);
        AlertEvent opened = Assert.Single(alerts.Update(Snap(tOpen, action: Hunting("Wild Wolf"),
            bonfire: new BonfireInfo(true, tOpen.AddMinutes(28)))));
        Assert.Equal("firemaking.bonfire_low", opened.Kind);
        Assert.Equal("info", opened.Severity);
        Assert.Equal("open", opened.State);
        Assert.Equal("melvor-idle-2:Sam:bonfire", opened.DedupeKey);
        Assert.Equal("🔥 The bonfire is nearly out", opened.Title);
        Assert.Equal("About 28 minutes left (3:19 am).\n\nSam · Hunting: Wild Wolf", opened.Body);
        Assert.Equal(tOpen.AddMinutes(28), opened.Fields["runs_out_at"]);

        // Moving between 30m and 45m does not resolve or duplicate.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(50), action: Hunting("Wild Wolf"),
            bonfire: new BonfireInfo(true, Base.AddMinutes(40)))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(55), action: Hunting("Wild Wolf"),
            bonfire: new BonfireInfo(true, Base.AddMinutes(20)))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(60), action: Hunting("Wild Wolf"),
            bonfire: new BonfireInfo(true, null))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(65), action: Hunting("Wild Wolf"), bonfire: null)));

        // Over 45m resolves as fuel again.
        AlertEvent fuelAgain = Assert.Single(alerts.Update(Snap(t.AddSeconds(70), action: Hunting("Wild Wolf"),
            bonfire: new BonfireInfo(true, t.AddSeconds(70).AddMinutes(46)))));
        Assert.Equal("resolved", fuelAgain.State);
        Assert.Equal("✅ The bonfire has fuel again", fuelAgain.Title);

        // Open with less than a minute left, then resolve as paused.
        DateTimeOffset t2 = t.AddSeconds(75);
        AlertEvent lessThanMin = Assert.Single(alerts.Update(Snap(t2, action: Hunting("Wild Wolf"),
            bonfire: new BonfireInfo(true, t2.AddSeconds(30)))));
        Assert.StartsWith("Less than a minute left (", lessThanMin.Body);

        AlertEvent paused = Assert.Single(alerts.Update(Snap(t2.AddSeconds(5), action: Hunting("Wild Wolf"),
            bonfire: new BonfireInfo(false, null) { Paused = true })));
        Assert.Equal("resolved", paused.State);
        Assert.Equal("✅ The bonfire is paused", paused.Title);

        // Open again, survive a gap, then resolve as gone out.
        DateTimeOffset t3 = t2.AddSeconds(10);
        Assert.Single(alerts.Update(Snap(t3, action: Hunting("Wild Wolf"),
            bonfire: new BonfireInfo(true, t3.AddMinutes(10)))));
        DateTimeOffset afterGap = t3.AddMinutes(2);
        Assert.Empty(alerts.Update(Snap(afterGap, action: Hunting("Wild Wolf"),
            bonfire: new BonfireInfo(true, afterGap.AddMinutes(5)))));
        Assert.Empty(alerts.Update(Snap(afterGap.AddSeconds(30), action: Hunting("Wild Wolf"),
            bonfire: new BonfireInfo(true, afterGap.AddMinutes(4)))));

        AlertEvent goneOut = Assert.Single(alerts.Update(Snap(afterGap.AddSeconds(35), action: Hunting("Wild Wolf"),
            bonfire: new BonfireInfo(false, null))));
        Assert.Equal("resolved", goneOut.State);
        Assert.Equal("🔥 The bonfire has gone out", goneOut.Title);

        // Closing resolves with null runs_out_at.
        Assert.Single(alerts.Update(Snap(afterGap.AddSeconds(40), action: Hunting("Wild Wolf"),
            bonfire: new BonfireInfo(true, afterGap.AddMinutes(5)))));
        AlertEvent closed = Assert.Single(alerts.Closed(afterGap.AddSeconds(45)));
        Assert.Null(closed.Fields["runs_out_at"]);
    }

    [Fact]
    public void FarmFailingWaitsResolvesAndHoldsWhileWineOutIsOpen()
    {
        Alerts alerts = Settled(action: Hunting("Wild Wolf"));
        DateTimeOffset t = Base.AddSeconds(35);

        FarmFailure plant = new("plant", "MelvorBase:Potato", "Potato");
        FarmFailure harvest = new("harvest", "MelvorBase:Carrot", "Carrot");
        FarmFailure compost = new("compost", "MelvorBase:Compost", "Compost");

        FarmingInfo Failing(IReadOnlyList<FarmFailure>? list, IReadOnlyList<Supply>? auto = null) =>
            new(0, 0, 0, 1, null, auto ?? [], list);

        // Interruption before 60s resets the wait.
        Assert.Empty(alerts.Update(Snap(t, action: Hunting("Wild Wolf"), farming: Failing([plant]))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(20), action: Hunting("Wild Wolf"), farming: Failing([plant]))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(40), action: Hunting("Wild Wolf"), farming: Failing([plant]))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(50), action: Hunting("Wild Wolf"), farming: Failing([]))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(55), action: Hunting("Wild Wolf"), farming: Failing([plant]))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(75), action: Hunting("Wild Wolf"), farming: Failing([plant]))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(95), action: Hunting("Wild Wolf"), farming: Failing([plant]))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(110), action: Hunting("Wild Wolf"), farming: Failing([plant]))));

        // 60s continuous opens with all three lines.
        AlertEvent opened = Assert.Single(alerts.Update(Snap(t.AddSeconds(115), action: Hunting("Wild Wolf"),
            farming: Failing([plant, harvest, compost]))));
        Assert.Equal("farming.automation_failed", opened.Kind);
        Assert.Equal("warn", opened.Severity);
        Assert.Equal("open", opened.State);
        Assert.Equal("melvor-idle-2:Sam:farm_failing", opened.DedupeKey);
        Assert.Equal("🌱 Automatic farming failed", opened.Title);
        Assert.Equal(
            "Potato: not enough to plant it\nCarrot: no room in the bank to harvest it\nCompost: none left\n\nSam · Hunting: Wild Wolf",
            opened.Body);
        Assert.Equal(3, opened.Fields["failing"]);

        // More failures or null list while open send nothing; empty list resolves.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(120), action: Hunting("Wild Wolf"), farming: Failing([plant]))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(125), action: Hunting("Wild Wolf"), farming: Failing(null))));
        AlertEvent resolved = Assert.Single(alerts.Update(Snap(t.AddSeconds(130), action: Hunting("Wild Wolf"), farming: Failing([]))));
        Assert.Equal("resolved", resolved.State);
        Assert.Equal("✅ Automatic farming is fine again", resolved.Title);

        // While wine_out is open, farm_failing does not open and resets its wait.
        DateTimeOffset tWine = t.AddSeconds(135);
        Supply wineOut = new("MelvorBase:Wine", 0, null, "Wine");
        AlertEvent wineAlert = Assert.Single(alerts.Update(Snap(tWine, action: Hunting("Wild Wolf"),
            farming: Failing([plant], [wineOut]))));
        Assert.Equal("farming.wine_out", wineAlert.Kind);
        for (int s = 20; s <= 70; s += 20)
        {
            Assert.Empty(alerts.Update(Snap(tWine.AddSeconds(s), action: Hunting("Wild Wolf"),
                farming: Failing([plant], [wineOut]))));
        }

        // Positive half: wine_out resolves, then farm_failing must wait the full 60s before opening.
        DateTimeOffset tRestock = tWine.AddSeconds(75);
        Supply wineOk = new("MelvorBase:Wine", 500, tRestock.AddHours(24), "Wine");
        AlertEvent wineResolved = Assert.Single(alerts.Update(Snap(tRestock, action: Hunting("Wild Wolf"),
            farming: Failing([plant], [wineOk]))));
        Assert.Equal("farming.wine_out", wineResolved.Kind);
        Assert.Equal("resolved", wineResolved.State);
        Assert.Empty(alerts.Update(Snap(tRestock.AddSeconds(20), action: Hunting("Wild Wolf"),
            farming: Failing([plant], [wineOk]))));
        Assert.Empty(alerts.Update(Snap(tRestock.AddSeconds(40), action: Hunting("Wild Wolf"),
            farming: Failing([plant], [wineOk]))));
        Assert.Empty(alerts.Update(Snap(tRestock.AddSeconds(55), action: Hunting("Wild Wolf"),
            farming: Failing([plant], [wineOk]))));
        AlertEvent afterWine = Assert.Single(alerts.Update(Snap(tRestock.AddSeconds(60), action: Hunting("Wild Wolf"),
            farming: Failing([plant], [wineOk]))));
        Assert.Equal("farming.automation_failed", afterWine.Kind);

        // Harvest alone and compost alone each produce their exact line.
        Assert.Equal("resolved", Assert.Single(alerts.Update(Snap(tRestock.AddSeconds(65), action: Hunting("Wild Wolf"),
            farming: Failing([], [wineOk])))).State);
        DateTimeOffset tHarvest = tRestock.AddSeconds(70);
        for (int s = 0; s < 60; s += 20)
            Assert.Empty(alerts.Update(Snap(tHarvest.AddSeconds(s), action: Hunting("Wild Wolf"), farming: Failing([harvest], [wineOk]))));
        AlertEvent harvestOnly = Assert.Single(alerts.Update(Snap(tHarvest.AddSeconds(60), action: Hunting("Wild Wolf"),
            farming: Failing([harvest], [wineOk]))));
        Assert.Equal("Carrot: no room in the bank to harvest it\n\nSam · Hunting: Wild Wolf", harvestOnly.Body);

        Assert.Equal("resolved", Assert.Single(alerts.Update(Snap(tHarvest.AddSeconds(65), action: Hunting("Wild Wolf"),
            farming: Failing([], [wineOk])))).State);
        DateTimeOffset tCompost = tHarvest.AddSeconds(70);
        for (int s = 0; s < 60; s += 20)
            Assert.Empty(alerts.Update(Snap(tCompost.AddSeconds(s), action: Hunting("Wild Wolf"), farming: Failing([compost], [wineOk]))));
        AlertEvent compostOnly = Assert.Single(alerts.Update(Snap(tCompost.AddSeconds(60), action: Hunting("Wild Wolf"),
            farming: Failing([compost], [wineOk]))));
        Assert.Equal("Compost: none left\n\nSam · Hunting: Wild Wolf", compostOnly.Body);

        // Closing resolves with null count.
        AlertEvent closed = Assert.Single(alerts.Closed(tCompost.AddSeconds(65)));
        Assert.Null(closed.Fields["failing"]);
    }

    [Fact]
    public void MillAlertsOnResourceExhaustionIgnoresManualStopAndUnreadMillAndResolvesAllThreeWays()
    {
        Alerts alerts = Settled(action: Hunting("Wild Wolf"));
        DateTimeOffset t = Base.AddSeconds(35);

        FarmingInfo MillSnap(MillInfo? mill, bool millRead = true) =>
            new(0, 0, 0, 0, null, [], [], mill) { MillRead = millRead };

        MillInfo flourActive = new(true, true, "Flour") { RecipeId = "MelvorBase:Flour" };
        MillInfo flourOffHand = new(false, true, "Flour") { RecipeId = "MelvorBase:Flour" };
        MillInfo flourOut = new(false, false, "Flour") { RecipeId = "MelvorBase:Flour" };
        MillInfo cornOut = new(false, false, "Cornmeal") { RecipeId = "MelvorBase:Cornmeal" };

        // Turning off by hand (Active=false, CanRun=true), then taking grain out -> no alert.
        Assert.Empty(alerts.Update(Snap(t, action: Hunting("Wild Wolf"), farming: MillSnap(flourActive))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(5), action: Hunting("Wild Wolf"), farming: MillSnap(flourOffHand))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(10), action: Hunting("Wild Wolf"), farming: MillSnap(flourOut))));

        // Positive half: start the mill again, then let it run out of resources -> alerts.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(15), action: Hunting("Wild Wolf"), farming: MillSnap(flourActive))));

        // Unread mill and null farming neither open, resolve, nor forget the remembered recipe.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(20), action: Hunting("Wild Wolf"), farming: MillSnap(null, millRead: false))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(25), action: Hunting("Wild Wolf"), farming: null)));

        AlertEvent opened = Assert.Single(alerts.Update(Snap(t.AddSeconds(30), action: Hunting("Wild Wolf"), farming: MillSnap(flourOut))));
        Assert.Equal("farming.mill_stopped", opened.Kind);
        Assert.Equal("info", opened.Severity);
        Assert.Equal("open", opened.State);
        Assert.Equal("melvor-idle-2:Sam:mill", opened.DedupeKey);
        Assert.Equal("⚙️ The grain mill is out of resources", opened.Title);
        Assert.Equal("Sam · Hunting: Wild Wolf", opened.Body);

        // Unread mill and null farming do not resolve an open mill alert.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(35), action: Hunting("Wild Wolf"), farming: MillSnap(null, millRead: false))));
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(40), action: Hunting("Wild Wolf"), farming: null)));

        // Resolve 1: active again.
        AlertEvent runningAgain = Assert.Single(alerts.Update(Snap(t.AddSeconds(45), action: Hunting("Wild Wolf"), farming: MillSnap(flourActive))));
        Assert.Equal("✅ The grain mill is running again", runningAgain.Title);

        // Open again, then resolve 2: can run again.
        Assert.Single(alerts.Update(Snap(t.AddSeconds(50), action: Hunting("Wild Wolf"), farming: MillSnap(flourOut))));
        AlertEvent canRunAgain = Assert.Single(alerts.Update(Snap(t.AddSeconds(55), action: Hunting("Wild Wolf"), farming: MillSnap(flourOffHand))));
        Assert.Equal("✅ The grain mill can run again", canRunAgain.Title);
        // Going back to CanRun=false without restarting alerts nothing.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(60), action: Hunting("Wild Wolf"), farming: MillSnap(flourOut))));

        // Open again, then resolve 3: another recipe or none.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(65), action: Hunting("Wild Wolf"), farming: MillSnap(flourActive))));
        Assert.Single(alerts.Update(Snap(t.AddSeconds(70), action: Hunting("Wild Wolf"), farming: MillSnap(flourOut))));
        AlertEvent changedRecipe = Assert.Single(alerts.Update(Snap(t.AddSeconds(75), action: Hunting("Wild Wolf"), farming: MillSnap(cornOut))));
        Assert.Equal("✅ The grain mill's recipe has changed", changedRecipe.Title);

        Assert.Empty(alerts.Update(Snap(t.AddSeconds(80), action: Hunting("Wild Wolf"), farming: MillSnap(flourActive))));
        Assert.Single(alerts.Update(Snap(t.AddSeconds(85), action: Hunting("Wild Wolf"), farming: MillSnap(flourOut))));
        AlertEvent clearedRecipe = Assert.Single(alerts.Update(Snap(t.AddSeconds(90), action: Hunting("Wild Wolf"), farming: MillSnap(null, millRead: true))));
        Assert.Equal("✅ The grain mill's recipe has changed", clearedRecipe.Title);
    }

    [Fact]
    public void SlayerDoneRespectsAutoSlayerNextTaskActionAndOfflineBatching()
    {
        var alerts = new Alerts("s1");
        DateTimeOffset t = Base;

        // Works even while settling, before 30s has elapsed, using current action if same character.
        var fight = new ActionInfo("MelvorBase:Combat", "Black Knight");
        Assert.Empty(alerts.Update(Snap(t, action: fight)));

        // Auto slayer on or unknown -> nothing.
        Assert.Empty(alerts.SlayerDone([new SlayerTask(t.AddSeconds(2), "Sam", "MelvorBase:Knight", "Black Knight", 120, AutoSlayer: true)]));
        Assert.Empty(alerts.SlayerDone([new SlayerTask(t.AddSeconds(3), "Sam", "MelvorBase:Knight", "Black Knight", 120, AutoSlayer: null)]));

        // Positive half: auto slayer off -> alerts with next task and last line.
        AlertEvent done = Assert.Single(alerts.SlayerDone([
            new SlayerTask(t.AddSeconds(5), "Sam", "MelvorBase:Knight", "Black Knight", 120, AutoSlayer: false,
                "MelvorBase:Troll", "Ice Troll", 85),
        ]));
        Assert.Equal("combat.slayer_done", done.Kind);
        Assert.Equal("info", done.Severity);
        Assert.Null(done.State);
        Assert.Null(done.DedupeKey);
        Assert.Equal("✅ Slayer task done: 120 Black Knight", done.Title);
        Assert.Equal("New task: 85 Ice Troll.\n\nSam · Fighting: Black Knight", done.Body);
        Assert.Equal("Sam", done.Fields["character"]);
        Assert.Equal("MelvorBase:Knight", done.Fields["enemy_id"]);
        Assert.Equal(120, done.Fields["length"]);
        Assert.Equal("MelvorBase:Troll", done.Fields["next_enemy_id"]);
        Assert.Equal(85, done.Fields["next_length"]);

        // No next task, no fight running -> omits detail line and activity part.
        Assert.Empty(alerts.Update(Snap(t.AddSeconds(10), action: null)));
        AlertEvent noNext = Assert.Single(alerts.SlayerDone([
            new SlayerTask(t.AddSeconds(12), "Sam", "MelvorBase:Demon", "Lesser Demon", 50, AutoSlayer: false),
        ]));
        Assert.Equal("✅ Slayer task done: 50 Lesser Demon", noNext.Title);
        Assert.Equal("Sam", noNext.Body);
        Assert.Null(noNext.Fields["next_enemy_id"]);
        Assert.Null(noNext.Fields["next_length"]);

        // Three tasks at once from offline progress -> one alert for the newest with auto slayer off.
        AlertEvent batch = Assert.Single(alerts.SlayerDone([
            new SlayerTask(t.AddSeconds(20), "Sam", "MelvorBase:A", "Goblin", 10, false, "MelvorBase:B", "Cow", 20),
            new SlayerTask(t.AddSeconds(21), "Sam", "MelvorBase:B", "Cow", 20, false, "MelvorBase:C", "Dragon", 30),
            new SlayerTask(t.AddSeconds(22), "Sam", "MelvorBase:C", "Dragon", 30, true, "MelvorBase:D", "Demon", 40),
        ]));
        Assert.Equal("✅ Slayer task done: 20 Cow", batch.Title);
        Assert.Equal("New task: 30 Dragon.\n\nSam", batch.Body);
    }

    [Fact]
    public void CharacterChangeGapsFightStartAndSingleFarmFailures()
    {
        Alerts alerts = Settled(action: Thieving("Farmer", new HeldItem("bread", "Bread", 10)));
        DateTimeOffset t = Base.AddSeconds(35);

        // Open activity.food_out, then fight starts -> resolves as activity ended.
        Assert.Single(alerts.Update(Snap(t, action: Thieving("Farmer", new HeldItem("bread", "Bread", 0)))));
        AlertEvent fightEndedFood = Assert.Single(alerts.Update(Snap(t.AddSeconds(5),
            action: new ActionInfo("MelvorBase:Combat", "Goblin"),
            combat: new CombatInfo(100, 100, new Supply("bread", 100, t.AddHours(5)), null, null))));
        Assert.Equal("activity.food_out", fightEndedFood.Kind);
        Assert.Equal("✅ The activity has ended", fightEndedFood.Title);

        // Open bait_out, survive a gap, then switch character -> resolves all open alerts under old character.
        DateTimeOffset t2 = t.AddSeconds(10);
        Assert.Empty(alerts.Update(Snap(t2, action: Fishing("Trout", new HeldItem("bait", "Worm", 5)))));
        Assert.Single(alerts.Update(Snap(t2.AddSeconds(5), action: Fishing("Trout", new HeldItem("bait", "Worm", 0)))));

        // Also open bonfire, mill, and farm_failing (each failure alone tested too).
        FarmingInfo MillSnap(MillInfo mill) => new(0, 0, 0, 0, null, [], [], mill);
        AlertEvent bonfireOpen = Assert.Single(alerts.Update(Snap(t2.AddSeconds(10),
            action: Fishing("Trout", new HeldItem("bait", "Worm", 0)),
            farming: MillSnap(new MillInfo(true, true, "Flour") { RecipeId = "MelvorBase:Flour" }),
            bonfire: new BonfireInfo(true, t2.AddSeconds(10).AddMinutes(10)))));
        Assert.Equal("firemaking.bonfire_low", bonfireOpen.Kind);

        var plantOnly = new FarmFailure("plant", "MelvorBase:Potato", "Potato");
        AlertEvent millOpened = Assert.Single(alerts.Update(Snap(t2.AddSeconds(15),
            action: Fishing("Trout", new HeldItem("bait", "Worm", 0)),
            farming: new FarmingInfo(0, 0, 0, 1, null, [], [plantOnly],
                new MillInfo(false, false, "Flour") { RecipeId = "MelvorBase:Flour" }),
            bonfire: new BonfireInfo(true, t2.AddSeconds(15).AddMinutes(10)))));
        Assert.Equal("farming.mill_stopped", millOpened.Kind);

        // Wait 60s for farm_failing; test gap resets wait before 60s.
        DateTimeOffset afterGap = t2.AddSeconds(70); // > 30s gap
        Assert.Empty(alerts.Update(Snap(afterGap,
            action: Fishing("Trout", new HeldItem("bait", "Worm", 0)),
            farming: new FarmingInfo(0, 0, 0, 1, null, [], [plantOnly],
                new MillInfo(false, false, "Flour") { RecipeId = "MelvorBase:Flour" }),
            bonfire: new BonfireInfo(true, afterGap.AddMinutes(10)))));
        Assert.Empty(alerts.Update(Snap(afterGap.AddSeconds(30),
            action: Fishing("Trout", new HeldItem("bait", "Worm", 0)),
            farming: new FarmingInfo(0, 0, 0, 1, null, [], [plantOnly],
                new MillInfo(false, false, "Flour") { RecipeId = "MelvorBase:Flour" }),
            bonfire: new BonfireInfo(true, afterGap.AddMinutes(9)))));
        Assert.Empty(alerts.Update(Snap(afterGap.AddSeconds(50),
            action: Fishing("Trout", new HeldItem("bait", "Worm", 0)),
            farming: new FarmingInfo(0, 0, 0, 1, null, [], [plantOnly],
                new MillInfo(false, false, "Flour") { RecipeId = "MelvorBase:Flour" }),
            bonfire: new BonfireInfo(true, afterGap.AddMinutes(9)))));
        Assert.Empty(alerts.Update(Snap(afterGap.AddSeconds(70),
            action: Fishing("Trout", new HeldItem("bait", "Worm", 0)),
            farming: new FarmingInfo(0, 0, 0, 1, null, [], [plantOnly],
                new MillInfo(false, false, "Flour") { RecipeId = "MelvorBase:Flour" }),
            bonfire: new BonfireInfo(true, afterGap.AddMinutes(8)))));
        Assert.Empty(alerts.Update(Snap(afterGap.AddSeconds(85),
            action: Fishing("Trout", new HeldItem("bait", "Worm", 0)),
            farming: new FarmingInfo(0, 0, 0, 1, null, [], [plantOnly],
                new MillInfo(false, false, "Flour") { RecipeId = "MelvorBase:Flour" }),
            bonfire: new BonfireInfo(true, afterGap.AddMinutes(8)))));
        AlertEvent farmOpened = Assert.Single(alerts.Update(Snap(afterGap.AddSeconds(90),
            action: Fishing("Trout", new HeldItem("bait", "Worm", 0)),
            farming: new FarmingInfo(0, 0, 0, 1, null, [], [plantOnly],
                new MillInfo(false, false, "Flour") { RecipeId = "MelvorBase:Flour" }),
            bonfire: new BonfireInfo(true, afterGap.AddMinutes(8)))));
        Assert.Equal("Potato: not enough to plant it\n\nSam · Fishing: Trout", farmOpened.Body);

        // Switch character -> resolves bait_out, farm_failing, mill, bonfire under Sam.
        IReadOnlyList<AlertEvent> switched = alerts.Update(Snap(afterGap.AddSeconds(95), character: "Alt",
            action: Fishing("Trout", new HeldItem("bait", "Worm", 5))));
        Assert.Equal(["activity.bait_out", "farming.automation_failed", "farming.mill_stopped", "firemaking.bonfire_low"],
            switched.Select(e => e.Kind).ToArray());
        Assert.All(switched, e => Assert.Equal("Sam", e.Fields["character"]));
    }
}
