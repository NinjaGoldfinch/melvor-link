using System.Globalization;
using System.Text;

namespace MelvorLink.Core;

/// <summary>Builds plain-text alert titles and bodies from snapshot and death values.</summary>
public static class AlertText
{
    public const int MaxNameLength = 50;
    public const int MaxTitleLength = 200;
    public const int MaxBodyLength = 600;

    public static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append(c);
                    sb.Append(text[i + 1]);
                    i++;
                }
                continue;
            }
            if (char.IsLowSurrogate(c)) continue;
            if (char.IsControl(c) || IsLineOrDirectionControl(c)) continue;
            sb.Append(c);
        }

        return Cut(sb.ToString().Trim(), MaxNameLength);
    }

    public static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        int length = max;
        if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length];
    }

    public static string Name(string? name, string? id)
    {
        string cleaned = Clean(name);
        if (cleaned.Length > 0) return cleaned;
        if (string.IsNullOrEmpty(id)) return "";
        int colon = id.IndexOf(':');
        return Clean(colon >= 0 ? id[(colon + 1)..] : id);
    }

    public static string Number(long value) =>
        value.ToString("N0", CultureInfo.InvariantCulture);

    public static string Left(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1)) return "less than a minute";
        if (span < TimeSpan.FromHours(1)) return Unit((long)span.TotalMinutes, "minute", "about ");
        if (span < TimeSpan.FromDays(1)) return Unit((long)span.TotalHours, "hour", "about ");
        return Unit((long)span.TotalDays, "day", "about ");
    }

    public static string Clock(DateTimeOffset at, TimeSpan offset)
    {
        DateTimeOffset local = at.ToOffset(offset);
        int hour = local.Hour;
        string suffix = hour < 12 ? "am" : "pm";
        int hour12 = hour % 12;
        if (hour12 == 0) hour12 = 12;
        return string.Create(CultureInfo.InvariantCulture, $"{hour12}:{local.Minute:00} {suffix}");
    }

    public static string Duration(TimeSpan span)
    {
        if (span < TimeSpan.FromMinutes(1)) return "less than a minute";
        if (span < TimeSpan.FromHours(1)) return Unit((long)span.TotalMinutes, "minute");
        if (span < TimeSpan.FromDays(1))
        {
            long hours = (long)span.TotalHours;
            int minutes = span.Minutes;
            return minutes > 0 ? $"{Unit(hours, "hour")} {Unit(minutes, "minute")}" : Unit(hours, "hour");
        }

        long days = (long)span.TotalDays;
        int remHours = span.Hours;
        return remHours > 0 ? $"{Unit(days, "day")} {Unit(remHours, "hour")}" : Unit(days, "day");
    }

    public static string? Body(IReadOnlyList<string> lines, string character, ActionInfo? action)
    {
        string lastLine = LastLine(character, action);
        var kept = new List<string>(lines.Count);
        foreach (string line in lines)
        {
            if (!string.IsNullOrEmpty(line)) kept.Add(line);
        }

        while (true)
        {
            string candidate = JoinBody(kept, lastLine);
            if (candidate.Length <= MaxBodyLength || kept.Count == 0)
                return candidate.Length == 0 ? null : candidate;
            kept.RemoveAt(kept.Count - 1);
        }
    }

    public static (string Title, string? Body) SupplyOpen(
        string emoji, string? itemName, string? itemId, long quantity, DateTimeOffset? runsOutAt,
        DateTimeOffset at, string? nextLine, string character, ActionInfo? action)
    {
        string title = Title($"{emoji} {Name(itemName, itemId)} running low");
        string first = SupplyLine(quantity, runsOutAt, at);
        IReadOnlyList<string> lines = nextLine != null ? [first, nextLine] : [first];
        return (title, Body(lines, character, action));
    }

    public static string? NextSupplyLine(string? name, string? id, DateTimeOffset? runsOutAt, DateTimeOffset at)
    {
        if (runsOutAt is not { } target || target < at || target - at > TimeSpan.FromHours(24)) return null;
        return $"Next: {Name(name, id)}, in {Left(target - at)}.";
    }

    public static (string Title, string? Body) MultiSupplyOpen(
        IReadOnlyList<UsedSupply> lowSupplies, DateTimeOffset at, string character, ActionInfo? action)
    {
        string title = Title($"📦 {Number(lowSupplies.Count)} supplies running low");
        var lines = new List<string>(Math.Min(5, lowSupplies.Count));
        for (int i = 0; i < lowSupplies.Count && i < 5; i++)
        {
            UsedSupply s = lowSupplies[i];
            string name = Name(s.Name, s.Id);
            if (s.Quantity <= 0 || s.RunsOutAt is not { } target || target < at)
            {
                lines.Add($"{name}: {Number(s.Quantity)} left");
            }
            else
            {
                TimeSpan left = target - at;
                lines.Add(left < TimeSpan.FromHours(24)
                    ? $"{name}: {Number(s.Quantity)} left, {Left(left)} ({Clock(target, at.Offset)})"
                    : $"{name}: {Number(s.Quantity)} left, {Left(left)}");
            }
        }
        return (title, Body(lines, character, action));
    }

    public static (string Title, string? Body) FoodOut(
        double hp, double maxHp, string character, ActionInfo? action)
    {
        IReadOnlyList<string> lines = IsDisplayableHealth(hp, maxHp)
            ? [$"Health {Number((long)Math.Floor(hp))} of {Number((long)Math.Floor(maxHp))}."]
            : [];
        return ("🛑 No food left", Body(lines, character, action));
    }

    public static (string Title, string? Body) AmmoOut(string character, ActionInfo? action) =>
        ("🛑 Out of ammo", Body([], character, action));

    public static (string Title, string? Body) RunesOut(
        string? spellName, string spellId, string? runeName, string runeId, int quantity, int perCast,
        string character, ActionInfo? action)
    {
        string title = Title($"🛑 Can't cast {Name(spellName, spellId)}");
        string line = $"Not enough {Name(runeName, runeId)}: {Number(quantity)} left, a cast needs {Number(perCast)}.";
        return (title, Body([line], character, action));
    }

    public static (string Title, string? Body) IdleOpen(
        ActionInfo lastAction, TimeSpan? duration, string character, ActionInfo? currentAction,
        StopReason? reason = null)
    {
        string skill = SkillName(lastAction);
        string baseTitle = skill.Length > 0 ? $"⏸️ {skill} stopped" : "⏸️ Activity stopped";
        string suffix = reason switch
        {
            { Kind: StopCauseKind.OutOfSupply } => Name(reason.ItemName, reason.ItemId) is { Length: > 0 } item
                ? $": out of {item}"
                : string.Equals(lastAction.SkillId, "MelvorBase:Hunting", StringComparison.Ordinal)
                    ? ": out of traps"
                    : ": out of materials",
            { Kind: StopCauseKind.BankFull } => ": the bank is full",
            _ => "",
        };
        string title = Title(baseTitle + suffix);

        var parts = new List<string>(3);
        string target = Clean(lastAction.Target);
        if (target.Length > 0) parts.Add(target);

        int? level = lastAction.Skills?
            .FirstOrDefault(s => string.Equals(s.Id, lastAction.SkillId, StringComparison.Ordinal))?.Level;
        if (level is { } lv)
            parts.Add(parts.Count == 0 ? $"Level {Number(lv)}" : $"level {Number(lv)}");

        if (duration is { } d && d >= TimeSpan.Zero)
            parts.Add(parts.Count == 0 ? $"For {Duration(d)}" : $"for {Duration(d)}");

        IReadOnlyList<string> lines = parts.Count > 0 ? [string.Join(", ", parts) + "."] : [];
        return (title, Body(lines, character, currentAction));
    }

    public static (string Title, string? Body) FarmingOpen(
        int ready, int growing, DateTimeOffset? nextReadyAt, DateTimeOffset at,
        string character, ActionInfo? action)
    {
        string title = Title(ready == 1 ? "🌱 1 plot is ready" : $"🌱 {Number(ready)} plots are ready");
        var lines = new List<string>(1);
        if (growing > 0)
        {
            if (nextReadyAt is { } next && next >= at)
            {
                TimeSpan left = next - at;
                lines.Add(left < TimeSpan.FromHours(24)
                    ? $"{Number(growing)} growing, the next in {Left(left)} ({Clock(next, at.Offset)})."
                    : $"{Number(growing)} growing, the next in {Left(left)}.");
            }
            else
            {
                lines.Add($"{Number(growing)} growing.");
            }
        }
        return (title, Body(lines, character, action));
    }

    public static (string Title, string? Body) WineOut(
        string? itemName, string itemId, int emptyPlots, string character, ActionInfo? action)
    {
        string title = Title($"🛑 Out of {Name(itemName, itemId)}");
        IReadOnlyList<string> lines = emptyPlots switch
        {
            1 => ["1 plot is empty."],
            > 1 => [$"{Number(emptyPlots)} plots are empty."],
            _ => [],
        };
        return (title, Body(lines, character, action));
    }

    public static (string Title, string? Body) BankOpen(
        int free, int max, string character, ActionInfo? action) =>
        ("🎒 Bank nearly full", Body([SlotsLeftLine(free, max)], character, action));

    public static (string Title, string? Body) BankFull(
        string character, ActionInfo? action, IReadOnlyList<LostItem>? lost = null)
    {
        IReadOnlyList<string> lines = LostLine(lost) is { } line ? [line] : [];
        return ("🛑 Bank is full", Body(lines, character, action));
    }

    public static (string Title, string? Body) ItemsLost(
        IReadOnlyList<LostItem> lost, string character, ActionInfo? action)
    {
        IReadOnlyList<string> lines = LostLine(lost) is { } line ? [line] : [];
        return ("🎒 Items are being lost", Body(lines, character, action));
    }

    public static (string Title, string? Body) RanchingOpen(
        string character, ActionInfo? action, RanchingNeeds? needs = null)
    {
        var lines = new List<string>(5);
        if (needs != null)
        {
            if (needs.Pets > 0)
                lines.Add(needs.Pets == 1
                    ? "✋ 1 animal wants to be petted"
                    : $"✋ {Number(needs.Pets)} animals want to be petted");

            if (needs.Repairs > 0)
            {
                string head = needs.Repairs == 1
                    ? "🔨 1 enclosure needs a repair"
                    : $"🔨 {Number(needs.Repairs)} enclosures need a repair";
                lines.Add(needs.LowestMaintenance is { } low ? $"{head} (lowest {Number(low)}%)" : head);
            }

            if (needs.Hungry > 0)
                lines.Add(EnclosureLine("🌾 Animals are hungry", needs.Hungry));
            if (needs.Unhappy > 0)
                lines.Add(EnclosureLine("💔 Animals are unhappy", needs.Unhappy));
            if (needs.Unsatisfied > 0)
                lines.Add(EnclosureLine("🧸 Animals are not satisfied", needs.Unsatisfied));
        }
        return ("🐄 Ranching needs you", Body(lines, character, action));
    }

    public static (string Title, string? Body) FeedOpen(
        FeedSupply feed, TimeSpan? interval, DateTimeOffset at, string character, ActionInfo? action)
    {
        string title = Title($"🌾 {Name(feed.Name, feed.Id)} running low");
        var parts = new List<string>(3) { $"{Number(feed.Quantity)} left" };

        if (interval is { } iv && iv > TimeSpan.Zero && double.IsFinite(feed.PerFeeding) && feed.PerFeeding > 0)
        {
            double perHourRaw = feed.PerFeeding * TimeSpan.TicksPerHour / iv.Ticks;
            long perHour = double.IsFinite(perHourRaw) ? (long)Math.Round(perHourRaw) : 0;
            if (perHour > 0) parts.Add($"{Number(perHour)} an hour");
        }

        if (feed.Quantity > 0 && feed.RunsOutAt is { } target && target >= at)
        {
            TimeSpan left = target - at;
            parts.Add(left < TimeSpan.FromHours(24)
                ? $"gone in {Left(left)} ({Clock(target, at.Offset)})"
                : $"gone in {Left(left)}");
        }

        string line = string.Join(", ", parts) + ".";
        return (title, Body([line], character, action));
    }

    public static (string Title, string? Body) FeedOut(
        FeedSupply feed, string character, ActionInfo? action)
    {
        string title = Title($"🛑 Out of {Name(feed.Name, feed.Id)}");
        var lines = new List<string>(1);
        if (feed.Quantity > 0 && double.IsFinite(feed.PerFeeding) && feed.PerFeeding > 0)
        {
            long need = (long)Math.Ceiling(feed.PerFeeding);
            lines.Add($"{Number(feed.Quantity)} left, a feeding needs {Number(need)}.");
        }
        return (title, Body(lines, character, action));
    }

    public static (string Title, string? Body) Death(string? enemy, MelvorLink.Core.Death death)
    {
        string title = death.Place switch
        {
            DeathPlace.Thieving => "💀 You died while thieving",
            DeathPlace.Agility => "💀 You died on an agility course",
            _ => Title(Clean(enemy) is { Length: > 0 } cleanEnemy
                ? $"💀 You died to {cleanEnemy}"
                : "💀 You died in a fight"),
        };
        string line = death.ItemId != null && death.Quantity != null
            ? $"Lost: {Number(death.Quantity.Value)} {Name(death.ItemName, death.ItemId)}."
            : "Lost: nothing.";
        return (title, Body([line], death.Character, action: null));
    }

    public static (string Title, string? Body) ActivityFoodOut(string character, ActionInfo? action) =>
        ("🛑 No food left", Body([], character, action));

    public static (string Title, string? Body) BaitOut(
        string? itemName, string? itemId, string character, ActionInfo? action) =>
        (Title($"🪱 {Name(itemName, itemId)} has run out"), Body([], character, action));

    public static (string Title, string? Body) BonfireOpen(
        DateTimeOffset runsOutAt, DateTimeOffset at, string character, ActionInfo? action)
    {
        TimeSpan left = runsOutAt >= at ? runsOutAt - at : TimeSpan.Zero;
        string text = Left(left);
        string cap = char.ToUpperInvariant(text[0]) + text[1..];
        string line = left < TimeSpan.FromHours(24)
            ? $"{cap} left ({Clock(runsOutAt, at.Offset)})."
            : $"{cap} left.";
        return ("🔥 The bonfire is nearly out", Body([line], character, action));
    }

    public static (string Title, string? Body) BonfireFuelAgain(string character, ActionInfo? action) =>
        ("✅ The bonfire has fuel again", Body([], character, action));

    public static (string Title, string? Body) BonfirePaused(string character, ActionInfo? action) =>
        ("✅ The bonfire is paused", Body([], character, action));

    public static (string Title, string? Body) BonfireOut(string character, ActionInfo? action) =>
        ("🔥 The bonfire has gone out", Body([], character, action));

    public static (string Title, string? Body) FarmFailingOpen(
        IReadOnlyList<FarmFailure> failing, string character, ActionInfo? action)
    {
        var lines = new List<string>(failing.Count);
        foreach (FarmFailure item in failing)
        {
            string name = Name(item.Name, item.Id);
            string line = item.What switch
            {
                "plant" => $"{name}: not enough to plant it",
                "harvest" => $"{name}: no room in the bank to harvest it",
                "compost" => $"{name}: none left",
                _ => $"{name}: failed",
            };
            lines.Add(line);
        }
        return ("🌱 Automatic farming failed", Body(lines, character, action));
    }

    public static (string Title, string? Body) FarmFailingResolved(string character, ActionInfo? action) =>
        ("✅ Automatic farming is fine again", Body([], character, action));

    public static (string Title, string? Body) MillStopped(string character, ActionInfo? action) =>
        ("⚙️ The grain mill is out of resources", Body([], character, action));

    public static (string Title, string? Body) MillRunningAgain(string character, ActionInfo? action) =>
        ("✅ The grain mill is running again", Body([], character, action));

    public static (string Title, string? Body) MillCanRunAgain(string character, ActionInfo? action) =>
        ("✅ The grain mill can run again", Body([], character, action));

    public static (string Title, string? Body) MillRecipeChanged(string character, ActionInfo? action) =>
        ("✅ The grain mill's recipe has changed", Body([], character, action));

    public static (string Title, string? Body) SlayerDone(SlayerTask task, ActionInfo? action)
    {
        string title = Title($"✅ Slayer task done: {Number(task.Length)} {Name(task.EnemyName, task.EnemyId)}");
        IReadOnlyList<string> lines = task.NextId != null && task.NextLength is { } nextLen
            ? [$"New task: {Number(nextLen)} {Name(task.NextName, task.NextId)}."]
            : [];
        return (title, Body(lines, task.Character, action));
    }

    public static (string Title, string? Body) HasRunOut(
        string? itemName, string? itemId, string character, ActionInfo? action) =>
        (Title($"🛑 {Name(itemName, itemId)} has run out"), Body([], character, action));

    public static (string Title, string? Body) Restocked(
        string? itemName, string? itemId, long quantity, DateTimeOffset? runsOutAt, DateTimeOffset at,
        string character, ActionInfo? action)
    {
        string title = Title($"✅ {Name(itemName, itemId)} restocked");
        return (title, Body([RestockedLine(quantity, runsOutAt, at)], character, action));
    }

    public static (string Title, string? Body) NoLongerUsed(
        string? itemName, string? itemId, string character, ActionInfo? action) =>
        (Title($"✅ {Name(itemName, itemId)} is no longer used"), Body([], character, action));

    public static (string Title, string? Body) FightEnded(string character, ActionInfo? action) =>
        ("✅ The fight has ended", Body([], character, action));

    public static (string Title, string? Body) ActivityEnded(string character, ActionInfo? action) =>
        ("✅ The activity has ended", Body([], character, action));

    public static (string Title, string? Body) IdleResolved(string character, ActionInfo? action) =>
        ("✅ Running again", Body([], character, action));

    public static (string Title, string? Body) FarmingResolved(string character, ActionInfo? action) =>
        ("✅ No plots are ready", Body([], character, action));

    public static (string Title, string? Body) BankResolved(
        int free, int max, string character, ActionInfo? action) =>
        ("✅ Bank has room again", Body([SlotsLeftLine(free, max)], character, action));

    public static (string Title, string? Body) RanchingResolved(string character, ActionInfo? action) =>
        ("✅ Ranching is fine again", Body([], character, action));

    public static (string Title, string? Body) SwitchedOff(string character, ActionInfo? action) =>
        ("🔕 Alert switched off", Body([], character, action));

    public static (string Title, string? Body) CharacterClosed(string character) =>
        ("✅ Character closed", Body([], character, action: null));

    static string? LostLine(IReadOnlyList<LostItem>? lost)
    {
        if (lost == null || lost.Count == 0) return null;
        var names = new List<string>(lost.Count);
        foreach (LostItem item in lost)
        {
            string name = Name(item.Name, item.Id);
            if (name.Length > 0) names.Add(name);
        }
        return names.Count > 0 ? $"Lost: {string.Join(", ", names)}." : null;
    }

    static string EnclosureLine(string prefix, int count) =>
        count == 1 ? $"{prefix} in 1 enclosure" : $"{prefix} in {Number(count)} enclosures";

    static string Title(string text) => Cut(text, MaxTitleLength);

    static string SupplyLine(long quantity, DateTimeOffset? runsOutAt, DateTimeOffset at)
    {
        if (quantity <= 0 || runsOutAt is not { } target || target < at)
            return $"{Number(quantity)} left.";
        TimeSpan left = target - at;
        return left < TimeSpan.FromHours(24)
            ? $"{Number(quantity)} left, gone in {Left(left)} ({Clock(target, at.Offset)})."
            : $"{Number(quantity)} left, gone in {Left(left)}.";
    }

    static string RestockedLine(long quantity, DateTimeOffset? runsOutAt, DateTimeOffset at)
    {
        if (quantity <= 0 || runsOutAt is not { } target || target < at)
            return $"{Number(quantity)} left.";
        return $"{Number(quantity)} left, enough for {Left(target - at)}.";
    }

    static string SlotsLeftLine(int free, int max) =>
        free == 1 ? $"1 slot left of {Number(max)}." : $"{Number(free)} slots left of {Number(max)}.";

    static string SkillName(ActionInfo action)
    {
        if (string.Equals(action.SkillId, "MelvorBase:Combat", StringComparison.Ordinal))
            return "Fighting";
        string? entryName = action.Skills?
            .FirstOrDefault(s => string.Equals(s.Id, action.SkillId, StringComparison.Ordinal))?.Name;
        return Name(entryName, action.SkillId);
    }

    static string LastLine(string character, ActionInfo? action)
    {
        string cleanChar = Clean(character);
        string activity = "";
        if (action != null)
        {
            string skill = SkillName(action);
            string target = Clean(action.Target);
            activity = (skill, target) switch
            {
                ({ Length: > 0 }, { Length: > 0 }) => $"{skill}: {target}",
                ({ Length: > 0 }, _) => skill,
                (_, { Length: > 0 }) => target,
                _ => "",
            };
        }

        return (cleanChar, activity) switch
        {
            ({ Length: > 0 }, { Length: > 0 }) => $"{cleanChar} · {activity}",
            ({ Length: > 0 }, _) => cleanChar,
            (_, { Length: > 0 }) => activity,
            _ => "",
        };
    }

    static string JoinBody(List<string> lines, string lastLine)
    {
        if (lines.Count == 0) return lastLine;
        string details = string.Join("\n", lines);
        return lastLine.Length == 0 ? details : details + "\n\n" + lastLine;
    }

    static string Unit(long count, string word, string prefix = "") =>
        count == 1 ? $"{prefix}1 {word}" : $"{prefix}{Number(count)} {word}s";

    static bool IsDisplayableHealth(double hp, double maxHp) =>
        double.IsFinite(hp) && double.IsFinite(maxHp) && hp >= 0 && maxHp >= 0 && hp <= 1e15 && maxHp <= 1e15;

    static bool IsLineOrDirectionControl(char c) =>
        c is '\u061c' or '\u200e' or '\u200f'
            or (>= '\u2028' and <= '\u202e')
            or (>= '\u2066' and <= '\u2069');
}
