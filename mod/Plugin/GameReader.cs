using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Equipment;
using GamesByMalcs.Melvor2.Components.Trackers;
using GamesByMalcs.Melvor2.Core;
using GamesByMalcs.Melvor2.Core.QueuedTimers;
using GamesByMalcs.Melvor2.Core.TickTimer;
using GamesByMalcs.Melvor2.Data.Items;
using GamesByMalcs.Melvor2.Entities;
using GamesByMalcs.Melvor2.Entities.Agility;
using GamesByMalcs.Melvor2.Entities.Bank;
using GamesByMalcs.Melvor2.Entities.Combat;
using GamesByMalcs.Melvor2.Entities.Farming;
using GamesByMalcs.Melvor2.Entities.Firemaking;
using GamesByMalcs.Melvor2.Entities.Fishing;
using GamesByMalcs.Melvor2.Entities.Hunting;
using GamesByMalcs.Melvor2.Entities.Ranching;
using GamesByMalcs.Melvor2.Entities.Thieving;
using GamesByMalcs.Melvor2.EventLog;
using GamesByMalcs.Melvor2.Settings;
using MelvorLink.Core;

namespace MelvorLink;

/// <summary>Reads the game. Call it from the Frame event only: never from the network's thread.</summary>
internal sealed class GameReader
{
    readonly AutomationItems _automation = new();
    readonly Dictionary<string, Item> _seenAutomation = new(StringComparer.Ordinal);
    readonly LostItems _lost = new();
    readonly ActionRate _rate = new();
    readonly Action<string> _log;
    bool _goldFailed;

    public GameReader(Action<string> log) => _log = log;

    public Snapshot Read(Game game, ActionCounter counter)
    {
        DateTimeOffset now = DateTimeOffset.Now;
        CombatInfo? combat = Combat(game);
        ActionInfo? action = Action(game, now, combat, counter);
        IReadOnlyList<LogEntry>? entries = ReadLog(game, now);
        bool? stopsWhenFull = ReadStopsWhenFull();
        BankInfo? bank = Bank(game, entries, now);
        return new Snapshot(
            now, "running", game.CharacterName, action, combat,
            Farming(game, bank, now), Ranching(game, now), bank,
            StopReasons.Stopped(action, entries, stopsWhenFull),
            Bonfire(game, now));
    }

    public static T? Entity<T>(Game game, string id) where T : GameEntity =>
        game.Entities.TryGetObjectById(id, out GameEntity? entity) ? entity as T : null;

    ActionInfo? Action(Game game, DateTimeOffset now, CombatInfo? combat, ActionCounter counter)
    {
        if (game.ActionManager.ActiveActions.LastOrDefault() is not { } action) return null;
        (IReadOnlyList<SkillInfo>? skills, IReadOnlyList<UsedSupply>? supplies, long? goldPerHour) =
            Tracked(action.Entity, now, combat);
        HeldItem? food = ActionFood(action.Entity);
        HeldItem? bait = ActionBait(action.Entity);
        string skillId = action.Entity.Id;
        string target = action.CurrentDescription?.DisplayName.Text ?? "";
        return new ActionInfo(
            skillId, target, skills, supplies, food, bait, ActionsPerHour(action.Entity, skillId, target, counter),
            goldPerHour);
    }

    long? ActionsPerHour(GameEntity entity, string skillId, string target, ActionCounter counter)
    {
        long? tick = null;
        TimeSpan tickLength = TimeSpan.Zero;
        long? count = counter.Count(skillId);
        try
        {
            if (entity is ITrackedEntity { Tracker: { } tracker })
            {
                tick = tracker.CurrentTick;
                tickLength = TimeSpan.FromMilliseconds(Constants.TickInterval);
            }
        }
        catch
        {
            tick = null;
        }
        return _rate.Update(skillId, target, count, tick, tickLength);
    }

    static HeldItem? ActionFood(GameEntity entity)
    {
        try
        {
            Item? item = null;
            int quantity = 0;
            if (entity is ThievingEntity thieving)
            {
                item = thieving.Food.SelectedFood?.Item;
                if (item != null) quantity = thieving.Food.Inventory.GetQuantity(item);
            }
            else if (entity is AgilityEntity agility)
            {
                item = agility.Food.SelectedFood?.Item;
                if (item != null) quantity = agility.Food.Inventory.GetQuantity(item);
            }
            if (item == null) return null;
            string name = "";
            try { name = item.DisplayName.GetPluralText(1); }
            catch { }
            return new HeldItem(item.Id, name, quantity);
        }
        catch
        {
            return null;
        }
    }

    static HeldItem? ActionBait(GameEntity entity)
    {
        try
        {
            Item? item = null;
            int quantity = 0;
            if (entity is FishingEntity fishing)
            {
                item = fishing.BaitComponent.SelectedBait;
                if (item != null) quantity = fishing.BaitComponent.Inventory.GetQuantity(item);
            }
            else if (entity is HuntingEntity hunting)
            {
                if (hunting.Action.CurrentAnimal is { UseBait: true } current && current.Animal.PreferredBait is { } preferred)
                {
                    item = preferred;
                    quantity = hunting.Action.Inventory.GetQuantity(item);
                }
            }
            if (item == null) return null;
            string name = "";
            try { name = item.DisplayName.GetPluralText(1); }
            catch { }
            return new HeldItem(item.Id, name, quantity);
        }
        catch
        {
            return null;
        }
    }

    (IReadOnlyList<SkillInfo>? Skills, IReadOnlyList<UsedSupply>? Supplies, long? GoldPerHour) Tracked(
        GameEntity entity, DateTimeOffset now, CombatInfo? combat)
    {
        if (entity is not ITrackedEntity { Tracker: { } tracker }) return (null, null, null);

        double shortestMs = LevelProgress.ShortestPeriod.TotalMilliseconds;
        var period = tracker.Periods.FirstOrDefault(p => p.CycleDuration >= shortestMs);
        var range = period != null && tracker.ActionDescription is { } desc
            ? tracker.GetSampleRangeForDescription(desc, period)
            : default;
        bool hasRange = period != null && tracker.ActionDescription != null && range.Min >= 0 && range.Max > range.Min;
        TimeSpan samplePeriod = period != null ? TimeSpan.FromMilliseconds(period.SamplePeriod) : TimeSpan.Zero;

        var skillReadings = new List<SkillReading>();
        foreach (var component in tracker.TrackedExperience)
        {
            IReadOnlyList<double> samples = hasRange && period!.Experience.TryGetValue(component, out var raw)
                ? raw.Skip(range.Min).Take(range.Max - range.Min).Select(x => (double)x).ToList()
                : [];
            skillReadings.Add(new SkillReading(
                component.Entity.Id,
                component.Entity.DisplayName.Text,
                component.Level,
                component.IsAtLevelCap,
                component.ProgressToNextLevel.Value,
                component.XpToNextLevel,
                samples));
        }

        var supplyReadings = new List<SupplyReading>();
        if (hasRange)
        {
            var inventory = tracker.TrackedInventories.FirstOrDefault();
            if (inventory != null)
            {
                foreach (var (item, raw) in period!.Items)
                {
                    supplyReadings.Add(new SupplyReading(
                        item.Id,
                        item.DisplayName.GetPluralText(1),
                        "item",
                        inventory.GetQuantity(item),
                        raw.Skip(range.Min).Take(range.Max - range.Min).Select(x => (long)x).ToList()));
                }
            }

            foreach (var (item, raw) in period!.Equipables)
            {
                supplyReadings.Add(new SupplyReading(
                    item.Id,
                    item.DisplayName.GetPluralText(1),
                    "item",
                    tracker.GetEquipableQuantity(item),
                    raw.Skip(range.Min).Take(range.Max - range.Min).Select(x => (long)x).ToList()));
            }

            var wallet = tracker.TrackedWallets.FirstOrDefault();
            if (wallet != null)
            {
                foreach (var (currency, raw) in period!.Currencies)
                {
                    supplyReadings.Add(new SupplyReading(
                        currency.Id,
                        currency.DisplayName.Text,
                        "currency",
                        wallet.GetQuantity(currency),
                        raw.Skip(range.Min).Take(range.Max - range.Min).Select(x => (long)x).ToList()));
                }
            }
        }

        return (
            LevelProgress.Skills(now, samplePeriod, skillReadings),
            ActionSupplies.InUse(now, samplePeriod, supplyReadings, combat),
            hasRange ? Gold(period!, range.Min, range.Max, samplePeriod) : null);
    }

    // The footer's bank total: items and currencies, without ammo and toolbelt items (Equipables).
    long? Gold(IReadOnlyTrackerPeriod period, int min, int max, TimeSpan samplePeriod)
    {
        try
        {
            var readings = new List<GoldReading>();
            foreach (var (item, raw) in period.Items)
            {
                long price = item.SellsFor is { Currency: { } currency } sells
                    ? GoldRate.Price(currency.Id, sells.Quantity)
                    : 0;
                readings.Add(new GoldReading(price, raw.Skip(min).Take(max - min).Select(x => (long)x).ToList()));
            }
            foreach (var (currency, raw) in period.Currencies)
            {
                readings.Add(new GoldReading(
                    GoldRate.Price(currency.Id, 1), raw.Skip(min).Take(max - min).Select(x => (long)x).ToList()));
            }
            return GoldRate.PerHour(samplePeriod, readings);
        }
        catch (Exception e)
        {
            if (!_goldFailed)
            {
                _goldFailed = true;
                _log($"Gold could not be read ({e.GetType().Name}). Gold an hour is not sent while this lasts.");
            }
            return null;
        }
    }

    static CombatInfo? Combat(Game game)
    {
        if (Entity<CombatEntity>(game, "MelvorBase:Combat") is not { } combat || !combat.Action.IsStarted) return null;
        Item? food = combat.Food.SelectedFood?.Item;
        return new CombatInfo(
            combat.Player.Health.Current, combat.Player.Health.Max,
            food == null ? null : new Supply(food.Id, combat.Food.Inventory.GetQuantity(food), Name: food.DisplayName.GetPluralText(1)),
            Ammo(game, combat),
            Spell(combat));
    }

    static SpellInfo? Spell(CombatEntity combat)
    {
        if (!combat.MagicSpells.CanUseSpells || combat.MagicSpells.SelectedSpell is not { } spell) return null;
        string? name = null;
        try { name = spell.Data.DisplayName.Text; }
        catch { }
        return new SpellInfo(spell.Data.Id, spell.RuneStats.RuneCosts.Values.Select(cost => new RuneSupply(
            cost.Value.Item.Id, cost.Value.Quantity, combat.MagicSpells.Inventory.GetQuantity(cost.Value.Item),
            Name: cost.Value.Item.DisplayName.GetPluralText(1))).ToList(), name);
    }

    static Supply? Ammo(Game game, CombatEntity combat)
    {
        if (combat.Equipment.CurrentWeapon.Weapon.RequiredAmmoType is not { } needed) return null;
        foreach (EquipmentSlot slot in game.Data.GetDataRegistryOutput<EquipmentSlot>().GetAllObjects())
            if (combat.Equipment.TryGetActiveSlot(slot, out IActiveEquipmentSlot? active) && active.Equipped is { } equipped
                && equipped.Item.Capabilities.TryGet(out EquipmentCapability? gear) && gear.AmmoType == needed)
                return new Supply(equipped.Item.Id, active.Quantity, Name: equipped.Item.DisplayName.GetPluralText(1));
        return new Supply(needed.Id, 0, Name: needed.DisplayName.Text);   // the game takes an empty stack off
    }

    FarmingInfo? Farming(Game game, BankInfo? bank, DateTimeOffset now)
    {
        if (Entity<FarmingEntity>(game, "MelvorBase:Farming") is not { } farming) return null;
        var plotReadings = new List<PlotReading>();
        var maxCosts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var plot in farming.Passive.ActivePlots.Values)
        {
            if (!plot.IsPurchased) continue;
            plotReadings.Add(new PlotReading(plot.CanHarvest, plot.State.CanPlant, plot.State.CanWater, Due(plot.State.Timer, now)));
            if (plot.AutoPlant || plot.AutoHarvest || plot.AutoWater || plot.AutoCompost)
            {
                if (plot.SelectedRecipe is { } selected)
                    foreach (var cost in selected.Stats.AutomationItemCost.Values)
                        maxCosts[cost.Value.Item.Id] = Math.Max(maxCosts.GetValueOrDefault(cost.Value.Item.Id), cost.Value.Quantity);
                if (plot.PlantedRecipe is { } planted)
                    foreach (var cost in planted.Stats.AutomationItemCost.Values)
                        maxCosts[cost.Value.Item.Id] = Math.Max(maxCosts.GetValueOrDefault(cost.Value.Item.Id), cost.Value.Quantity);
            }
        }
        FarmingInfo info = PlotSorting.Count(plotReadings);
        IReadOnlyList<FarmFailure>? failing = ReadFarmFailures(farming, bank);
        (MillInfo? mill, bool millRead) = ReadMill(farming);
        return info with
        {
            AutomationItems = ReadAutomation(farming, maxCosts, info.Empty, now),
            Failing = failing,
            Mill = mill,
            MillRead = millRead,
        };
    }

    static IReadOnlyList<FarmFailure>? ReadFarmFailures(FarmingEntity farming, BankInfo? bank)
    {
        try
        {
            var readings = new List<FarmingAutomationReading>();
            foreach (var plot in farming.Passive.ActivePlots.Values)
            {
                if (!plot.IsPurchased) continue;
                var selected = plot.SelectedRecipe;
                string? recipeName = null;
                if (selected != null)
                {
                    try { recipeName = selected.Recipe.DisplayName.Text; }
                    catch { }
                }

                Item? harvestProduct = plot.ReadyToHarvestProduct?.Item;
                string? harvestName = null;
                if (harvestProduct != null)
                {
                    try { harvestName = harvestProduct.DisplayName.GetPluralText(1); }
                    catch { }
                }

                var compost = plot.SelectedCompost;
                string? compostName = null;
                if (compost != null)
                {
                    try { compostName = compost.DisplayName.GetPluralText(1); }
                    catch { }
                }

                readings.Add(new FarmingAutomationReading(
                    plot.AutoPlant,
                    plot.CanPlant,
                    selected?.Recipe.Id,
                    recipeName,
                    selected != null && selected.Requirements.AreMet,
                    selected != null && (selected.AutomationRequirements == null || selected.AutomationRequirements.AreMet),
                    selected != null && plot.CanAffordSelectedRecipe(),
                    plot.AutoHarvest,
                    plot.CanHarvest,
                    harvestProduct?.Id,
                    harvestName,
                    harvestProduct != null ? farming.Passive.Inventory.GetQuantity(harvestProduct) : 0,
                    plot.AutoCompost,
                    plot.Plot.Category.CanCompost,
                    compost?.Id,
                    compostName,
                    compost != null ? farming.Passive.Inventory.GetQuantity(compost) : 0));
            }
            return FarmFailures.List(readings, bank);
        }
        catch
        {
            return null;
        }
    }

    static (MillInfo? Mill, bool Read) ReadMill(FarmingEntity farming)
    {
        try
        {
            if (farming.GrainMill is not { } grainMill) return (null, false);
            if (grainMill.SelectedRecipe is not { } recipe) return (null, true);
            string name = "";
            try { name = recipe.Recipe.DisplayName.Text; }
            catch { }
            return (new MillInfo(grainMill.IsActive, grainMill.CanCreateRecipe(recipe), name) { RecipeId = recipe.Recipe.Id }, true);
        }
        catch
        {
            return (null, false);
        }
    }

    static BonfireInfo? Bonfire(Game game, DateTimeOffset now)
    {
        try
        {
            if (Entity<FiremakingEntity>(game, "MelvorBase:Firemaking") is not { } firemaking) return null;
            var bonfire = firemaking.Bonfire;
            var timer = bonfire.DurationTimer;
            return Bonfires.Read(bonfire.IsActive, timer.HasTime, timer.Paused, timer.TimeLeft, now);
        }
        catch
        {
            return null;
        }
    }

    IReadOnlyList<Supply> ReadAutomation(
        FarmingEntity farming, Dictionary<string, int> maxCosts, int emptyPlots, DateTimeOffset now)
    {
        var estimate = farming.Passive.GetWineUsageEstimate();
        foreach (var (item, _) in estimate)
            _seenAutomation[item.Id] = item;

        var readings = new List<AutomationReading>(_seenAutomation.Count);
        foreach ((string id, Item item) in _seenAutomation)
        {
            double perDay = estimate.TryGetValue(item, out double rate) ? rate : 0;
            int quantity = farming.Passive.Inventory.GetQuantity(item);
            readings.Add(new AutomationReading(id, quantity, perDay, maxCosts.GetValueOrDefault(id), item.DisplayName.GetPluralText(1)));
        }
        return _automation.Update(readings, emptyPlots, now);
    }

    static RanchingInfo? Ranching(Game game, DateTimeOffset now)
    {
        if (Entity<RanchingEntity>(game, "MelvorBase:Ranching") is not { } ranching) return null;
        int animals = ranching.Passive.ActiveLand.Values.Sum(land => land.ActiveEnclosure?.ActiveAnimals.Count ?? 0);
        DateTimeOffset? nextFeedingAt = animals == 0 ? null : Due(ranching.Passive.FoodConsumptionTimer, now);

        RanchingNeeds? needs = null;
        try
        {
            var enclosureReadings = new List<EnclosureReading>();
            foreach (var land in ranching.Passive.ActiveLand.Values)
            {
                if (land.ActiveEnclosure is not { } enc) continue;
                enclosureReadings.Add(new EnclosureReading(
                    enc.ActiveAnimals.Count,
                    enc.Maintenance,
                    enc.AvgHunger,
                    enc.AvgHappiness,
                    enc.AvgSatisfaction,
                    enc.AnimalsWantingPets));
            }
            needs = RanchReadings.Needs(enclosureReadings);
        }
        catch
        {
        }

        IReadOnlyList<FeedSupply>? feed = null;
        IReadOnlyList<FeedSupply>? allFeed = null;
        TimeSpan? interval = null;
        if (animals == 0)
        {
            feed = [];
            allFeed = [];
        }
        else
        {
            try
            {
                if (ranching.Passive.Stats is { } stats)
                {
                    interval = RanchReadings.IntervalFromMs(stats.FoodConsumptionInterval.Value);
                    double chance = stats.FoodPreservationChance.Total.Value;
                    var feedReadings = new List<FeedReading>();
                    foreach (var land in ranching.Passive.ActiveLand.Values)
                    {
                        if (land.ActiveEnclosure is not { } enc) continue;
                        foreach (var animal in enc.ActiveAnimals)
                        {
                            foreach (var eat in animal.Recipe.Eats)
                            {
                                string name = "";
                                try { name = eat.Item.DisplayName.GetPluralText(1); }
                                catch { }
                                feedReadings.Add(new FeedReading(
                                    eat.Item.Id,
                                    name,
                                    ranching.Passive.Inventory.GetQuantity(eat.Item),
                                    eat.Quantity,
                                    chance));
                            }
                        }
                    }
                    allFeed = RanchReadings.AllFeed(feedReadings, nextFeedingAt, interval);
                    feed = RanchReadings.CapFeed(allFeed);
                }
            }
            catch
            {
                feed = null;
                allFeed = null;
                interval = null;
            }
        }

        return new RanchingInfo(animals, ranching.Passive.RequiresAttention, nextFeedingAt, needs, feed)
        {
            FeedingInterval = interval,
            AllFeed = allFeed,
        };
    }

    BankInfo? Bank(Game game, IReadOnlyList<LogEntry>? entries, DateTimeOffset now) =>
        Entity<BankEntity>(game, "MelvorBase:Bank") is { } bank
            ? _lost.Update(bank.Inventory.StackCount, bank.Inventory.MaxStacks, entries, now)
            : null;

    static IReadOnlyList<LogEntry>? ReadLog(Game game, DateTimeOffset now)
    {
        try
        {
            var entries = new List<LogEntry>();
            foreach (IEventLogEntry entry in game.EventLog.Entries)
            {
                if (entry is ActionStoppedWithReasonEventLogEntry)
                {
                    entries.Add(new LogEntry(LogEntryKind.Reason, ToSnapshotOffset(entry.EventTime, now)));
                }
                else if (entry is BankFullItemEventLogEntry bankFull && bankFull.CombineKey is Item item)
                {
                    string? itemName = null;
                    try { itemName = item.DisplayName.GetPluralText(1); }
                    catch { }
                    entries.Add(new LogEntry(LogEntryKind.BankLost, ToSnapshotOffset(entry.EventTime, now), item.Id, itemName));
                }
            }
            return entries;
        }
        catch
        {
            return null;
        }
    }

    static bool? ReadStopsWhenFull()
    {
        try { return LocalSettingsManager.Settings.Game.StopActionOnBankFull; }
        catch { return null; }
    }

    static DateTimeOffset ToSnapshotOffset(DateTime utcTime, DateTimeOffset now) =>
        new DateTimeOffset(DateTime.SpecifyKind(utcTime, DateTimeKind.Utc)).ToOffset(now.Offset);

    // Farming plots and ranching use different timer classes with the same members.
    static DateTimeOffset? Due(QueuedTimer? timer, DateTimeOffset now) =>
        timer is { IsRunning: true } ? now.AddMilliseconds(TickTimer.TicksToMS(timer.TicksLeft)) : null;

    static DateTimeOffset? Due(TickTimer? timer, DateTimeOffset now) =>
        timer is { IsRunning: true } ? now.AddMilliseconds(TickTimer.TicksToMS(timer.TicksLeft)) : null;
}
