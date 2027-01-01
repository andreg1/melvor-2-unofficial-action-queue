using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.Statistics;
using GamesByMalcs.Melvor2.Components.ActionUntilX;
using GamesByMalcs.Melvor2.Components.MasteryGuild;
using GamesByMalcs.Melvor2.Data.Items;

namespace ActionQueue;

public enum EtaKind { Known, Unbounded, Unknown }

/// <summary>Estimated time an entry still needs. Ms is only meaningful for Known.</summary>
public readonly record struct Eta(EtaKind Kind, double Ms, bool Limited = false)
{
    public static readonly Eta Unknown = new(EtaKind.Unknown, 0);
    public static readonly Eta Unbounded = new(EtaKind.Unbounded, 0);
    public static Eta Of(double ms, bool limited = false) => new(EtaKind.Known, Math.Max(0, ms), limited);

    public string Short() => Kind switch
    {
        EtaKind.Known => "~" + Format(Ms),
        EtaKind.Unbounded => "no end",
        _ => "?",
    };

    public static string Format(double ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        if (t.TotalSeconds < 60) return $"{Math.Max(1, (int)t.TotalSeconds)}s";
        if (t.TotalMinutes < 60) return $"{(int)t.TotalMinutes}m";
        if (t.TotalHours < 48) return $"{(int)t.TotalHours}h {t.Minutes}m";
        return $"{(int)t.TotalDays}d {t.Hours}h";
    }
}

/// <summary>
/// Rates measured while entries run (ms per action, goal units per action), remembered across
/// sessions in rates.json. Measured rates beat the static numbers from the game's stats, which
/// ignore random effects (double drops, preservation, tree health, ...).
/// </summary>
internal sealed class RateBook
{
    private sealed class Data
    {
        public Dictionary<string, double> MsPerAction { get; set; } = new();
        public Dictionary<string, double> UnitsPerAction { get; set; } = new();
    }

    private readonly object _lock = new();
    private Data _data = new();
    private string? _path;
    private bool _dirty;

    public void Load(string path)
    {
        lock (_lock)
        {
            _path = path;
            try { if (File.Exists(path)) _data = JsonSerializer.Deserialize<Data>(File.ReadAllText(path)) ?? new Data(); }
            catch (Exception e) { ModEntry.LogError($"Could not read {path}: {e.Message}"); _data = new Data(); }
        }
    }

    public double? Ms(string key) { lock (_lock) return _data.MsPerAction.TryGetValue(key, out var v) ? v : null; }
    public double? Units(string key) { lock (_lock) return _data.UnitsPerAction.TryGetValue(key, out var v) ? v : null; }

    public void LearnMs(string key, double value) => Learn(_data.MsPerAction, key, value);
    public void LearnUnits(string key, double value) => Learn(_data.UnitsPerAction, key, value);

    private void Learn(Dictionary<string, double> map, string key, double value)
    {
        if (!double.IsFinite(value) || value <= 0) return;
        lock (_lock)
        {
            // Blend with what we knew, so one unlucky run doesn't swing the estimate.
            map[key] = map.TryGetValue(key, out var old) ? old * 0.5 + value * 0.5 : value;
            _dirty = true;
        }
    }

    public void Flush()
    {
        string? json, path;
        lock (_lock)
        {
            if (!_dirty || _path == null) return;
            _dirty = false;
            json = JsonSerializer.Serialize(_data);
            path = _path;
        }
        try
        {
            File.WriteAllText(path + ".tmp", json);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception e) { ModEntry.LogError($"Could not write {path}: {e.Message}"); }
    }
}

/// <summary>
/// Estimates how long queue entries take: remaining "units" (actions, items, XP...) divided by units
/// per action, times ms per action. Rates come from the running entry when it has run a while, then
/// from rates measured on earlier runs, then from the game's per-recipe stats.
/// </summary>
/// <summary>One mastery task in the hover box: BBCode description, percent done, estimate.</summary>
public sealed record TaskLine(string Bbcode, string Progress, string Eta, bool OutOfMaterials, string Id = "");

internal static class Estimator
{
    public static readonly RateBook Rates = new();

    private const int MinLiveActions = 3;

    private enum Unit { None, Actions, Creations, Gain, Own, Spend, Remaining, Xp }

    // ------------------------------------------------------------------ public API

    public static Eta For(QueueEntry e, bool isCurrent)
    {
        try { return Compute(e, isCurrent, out _); }
        catch (Exception) { return Eta.Unknown; }
    }

    /// <summary>
    /// Estimates the queue from <paramref name="from"/> onwards, in order, carrying an inventory
    /// forecast: each entry sees the items earlier entries are expected to make and use. Returns the
    /// estimate and the mastery task breakdown per entry (null before <paramref name="from"/>).
    /// UI thread only.
    /// </summary>
    public static (Eta eta, List<TaskLine> tasks, string? shortage)?[] ForQueue(IReadOnlyList<QueueEntry> entries, int from, int current, bool running)
    {
        var result = new (Eta, List<TaskLine>, string?)?[entries.Count];
        s_ledger = new Dictionary<string, double>();
        s_taskLedger = new Dictionary<object, double>(ReferenceEqualityComparer.Instance);
        s_xpLedger = new Dictionary<object, double>(ReferenceEqualityComparer.Instance);
        try
        {
            for (int i = Math.Max(0, from); i < entries.Count; i++)
            {
                var e = entries[i];
                bool isCurrent = running && i == current;
                Eta eta;
                double? actions = null, needed = null, crafts = null, craftsNeeded = null;
                try { eta = Compute(e, isCurrent, out actions, out needed, out crafts, out craftsNeeded); }
                catch (Exception) { eta = Eta.Unknown; }
                // Before this entry's own flows are applied: what it will find when it starts.
                string? shortage = null;
                if (eta.Limited && needed is { } want)
                {
                    // Shortage works in actions; express known crafts as their actions (crafts x steps).
                    double wantActions = craftsNeeded is { } cn ? cn * StepsPerCraft(Stats(e.Target!)) : want;
                    try { shortage = Shortage(e, wantActions); } catch (Exception) { /* best effort */ }
                }
                else if (e.Kind == StopKind.UntilStopped && eta.Kind == EtaKind.Known)
                {
                    try { shortage = RunsOut(e); } catch (Exception) { /* best effort */ }
                }
                result[i] = (eta, TaskBreakdown(e, isCurrent), shortage);
                if (actions is { } n && n > 0 && e.IsResolved)
                {
                    // Items and XP follow crafts when they're known; otherwise the estimated actions.
                    double flowActions = crafts is { } c ? c * StepsPerCraft(Stats(e.Target!)) : n;
                    try
                    {
                        ApplyFlows(e, flowActions);
                    }
                    catch (Exception) { /* forecast is best effort */ }
                    try { ApplyTaskFlows(e, isCurrent, n); } catch (Exception) { /* forecast is best effort */ }
                }
            }
        }
        finally { s_ledger = null; s_taskLedger = null; s_xpLedger = null; }
        return result;
    }

    /// <summary>
    /// Forecast change per item id (made minus used by earlier entries) while ForQueue runs. Thread-static,
    /// so the game-thread paths (measuring, learning) always see the real inventory.
    /// </summary>
    [ThreadStatic] private static Dictionary<string, double>? s_ledger;

    /// <summary>Forecast XP earned by earlier entries, per skill (ExperienceComponent), while ForQueue runs.</summary>
    [ThreadStatic] private static Dictionary<object, double>? s_xpLedger;

    private static double Have(IInventoryWalletComponent inv, Item item)
    {
        double have = inv.Inventory.GetQuantity(item);
        if (s_ledger != null && s_ledger.TryGetValue(item.Id, out var delta)) have += delta;
        return Math.Max(0, have);
    }

    /// <summary>
    /// The ingredients this entry runs short of for <paramref name="actions"/> actions, as a BBCode table:
    /// item, needed, available when the entry starts (after earlier entries), missing. Null if none.
    /// </summary>
    private static string? Shortage(QueueEntry e, double actions)
    {
        if (e.Component is not IInventoryWalletComponent inv) return null;
        var stats = Stats(e.Target!);
        double steps = StepsPerCraft(stats);
        var rows = new System.Text.StringBuilder();
        foreach (var v in Values(Prop(stats, "ItemCost")))
        {
            if (v is not ItemQuantity iq || iq.Quantity <= 0) continue;
            double need = Math.Ceiling(Math.Ceiling(actions / steps) * iq.Quantity);
            double have = Math.Floor(Have(inv, iq.Item));
            if (have >= need) continue;
            string icon = iq.Item.Icon?.ResourcePath is { Length: > 0 } path ? $"[img height=1.25em]{path}[/img] " : "";
            rows.Append($"[cell]{icon}{iq.Item.DisplayName.GetPluralText(2)}[/cell]")
                .Append($"[cell][right]{need:N0}[/right][/cell][cell][right]{have:N0}[/right][/cell]")
                .Append($"[cell][right][color=#F27366]{need - have:N0}[/color][/right][/cell]");
        }
        if (rows.Length == 0) return null;
        return "[table=4][cell][color=#A89F86]Ingredient[/color][/cell][cell][right][color=#A89F86]Needed[/color][/right][/cell]"
            + "[cell][right][color=#A89F86]Have[/color][/right][/cell][cell][right][color=#A89F86]Missing[/color][/right][/cell]"
            + rows + "[/table]";
    }

    /// <summary>
    /// For "until it stops": which ingredient runs out first, as BBCode. A line naming it, then a table:
    /// item, per craft, available when the entry starts (after earlier entries), crafts it's enough for.
    /// </summary>
    private static string? RunsOut(QueueEntry e)
    {
        if (e.Component is not IInventoryWalletComponent inv) return null;
        var stats = Stats(e.Target!);
        var items = new List<(Item item, double per, double have, double crafts)>();
        foreach (var v in Values(Prop(stats, "ItemCost")))
            if (v is ItemQuantity iq && iq.Quantity > 0)
            {
                double have = Math.Floor(Have(inv, iq.Item));
                items.Add((iq.Item, iq.Quantity, have, Math.Floor(have / iq.Quantity)));
            }
        if (items.Count == 0) return null;
        double min = items.Min(x => x.crafts);
        string Icon(Item item) => item.Icon?.ResourcePath is { Length: > 0 } path ? $"[img height=1.25em]{path}[/img] " : "";
        var first = items.Where(x => x.crafts == min).Select(x => Icon(x.item) + x.item.DisplayName.GetPluralText(2));
        var sb = new System.Text.StringBuilder();
        sb.Append($"Runs out of [color=#F27366]{string.Join(", ", first)}[/color] after {min:N0} crafts.\n\n");
        sb.Append("[table=4][cell][color=#A89F86]Ingredient[/color][/cell][cell][right][color=#A89F86]Per craft[/color][/right][/cell]")
          .Append("[cell][right][color=#A89F86]Have[/color][/right][/cell][cell][right][color=#A89F86]Enough for[/color][/right][/cell]");
        foreach (var (item, per, have, crafts) in items)
        {
            string enough = crafts == min ? $"[color=#F27366]{crafts:N0}[/color]" : $"{crafts:N0}";
            sb.Append($"[cell]{Icon(item)}{item.DisplayName.GetPluralText(2)}[/cell]")
              .Append($"[cell][right]{per:N0}[/right][/cell][cell][right]{have:N0}[/right][/cell][cell][right]{enough}[/right][/cell]");
        }
        return sb.Append("[/table]").ToString();
    }

    /// <summary>Adds what <paramref name="actions"/> actions of this entry make, and removes what they use.</summary>
    private static void ApplyFlows(QueueEntry e, double actions)
    {
        if (s_ledger is not { } ledger) return;
        var stats = Stats(e.Target!);
        double steps = StepsPerCraft(stats);
        void Add(Item item, double perAction)
            => ledger[item.Id] = (ledger.TryGetValue(item.Id, out var v) ? v : 0) + perAction * actions;

        bool made = false;
        if (Prop(Prop(stats, "Product"), "Value") is ItemQuantity single) { Add(single.Item, single.Quantity / steps); made = true; }
        foreach (var v in Values(Prop(stats, "Products")))
            if (v is ItemQuantityChance qc) { Add(qc.Item, qc.Quantity * Math.Clamp(qc.Chance, 0, 1) / steps); made = true; }
        if (!made && Prop(e.Adapter!.Describe(e.Target!), "Product") is ItemQuantity main && Num(Prop(stats, "ProductQuantity")) is { } q)
            Add(main.Item, q / steps);
        foreach (var v in Values(Prop(stats, "ItemCost")))
            if (v is ItemQuantity iq && iq.Quantity > 0) Add(iq.Item, -iq.Quantity / steps);

        if (s_xpLedger != null && e.Experience is { } xp && Num(Prop(Prop(stats, "Experience"), "XpToAdd")) is { } xpPer)
            s_xpLedger[xp] = (s_xpLedger.TryGetValue(xp, out var x) ? x : 0) + xpPer / steps * actions;
    }

    /// <summary>Called by QueueEntry when a run starts (or resumes): remembers the starting point.</summary>
    public static void Baseline(QueueEntry e)
    {
        e.BaseActions = e.ActionsDone;
        e.BaseElapsedMs = e.ElapsedMs;
        e.ElapsedAtLastAction = e.ElapsedMs;
        e.BaseProgress = SafeProgress(e);
        e.TaskBase = null;
        if (e.Kind is StopKind.MasteryTask or StopKind.MasteryTasks or StopKind.MasteryChosen && e.MasteryTaskList is { } tasks)
        {
            e.TaskBase = new Dictionary<object, double>(ReferenceEqualityComparer.Instance);
            foreach (var t in tasks)
                if (TaskProgress(t) is { } p) e.TaskBase[t] = p.done;
        }
        else if (e.Kind == StopKind.Consumable && e.ConsumableList is { } used)
        {
            // How many of each consumable are left at the start (for measuring how fast they're used).
            e.TaskBase = new Dictionary<object, double>(ReferenceEqualityComparer.Instance);
            foreach (var item in used) e.TaskBase[item] = Consumables.Left(e.Component!, e.Target!, item);
        }
    }

    /// <summary>Called by QueueEntry when a run ends: keeps what was measured for next time.</summary>
    public static void Learn(QueueEntry e)
    {
        int actions = e.ActionsDone - e.BaseActions;
        if (actions < MinLiveActions || !e.IsResolved) return;
        Rates.LearnMs(MsKey(e), (e.ElapsedMs - e.BaseElapsedMs) / actions);
        if (e.BaseProgress is { } start && SafeProgress(e) is { } now && now > start)
            Rates.LearnUnits(UnitsKey(e), (now - start) / actions);
        if (e.TaskBase != null)
            foreach (var (task, from) in e.TaskBase)
                if (task is ActiveMasteryGuildTask t && TaskProgress(t) is { } p && p.done > from)
                    Rates.LearnUnits(TaskKey(e, t), (p.done - from) / actions);
                else if (task is Item item && Consumables.Left(e.Component!, e.Target!, item) is var left && left < from && left > 0)
                    Rates.LearnUnits(ConsumableKey(e, item), (from - left) / actions); // not when refilled or used up (the end isn't counted)
    }

    // ------------------------------------------------------------------ core

    /// <param name="actions">Actions the entry is expected to perform (for the inventory forecast), if known.</param>
    private static Eta Compute(QueueEntry e, bool isCurrent, out double? actions) => Compute(e, isCurrent, out actions, out _, out _, out _);

    private static Eta Compute(QueueEntry e, bool isCurrent, out double? actions, out double? needed, out double? crafts, out double? craftsNeeded)
    {
        var count = new ActionCount();
        var eta = Compute(e, isCurrent, count);
        actions = count.Value;
        needed = count.Needed;
        crafts = count.Crafts;
        craftsNeeded = count.CraftsNeeded;
        return eta;
    }

    private sealed class ActionCount
    {
        public double? Value;
        /// <summary>Actions the stop condition needs, ignoring materials (to list what's missing).</summary>
        public double? Needed;
        /// <summary>
        /// Crafts the stop needs / will do (after materials), when known directly from the goal (e.g.
        /// "gain 115 staves" = 115 crafts). Items made and used follow crafts, not the measured actions.
        /// </summary>
        public double? CraftsNeeded, Crafts;
    }

    private static Eta Compute(QueueEntry e, bool isCurrent, ActionCount actions)
    {
        if (!e.IsResolved) return Eta.Unknown;
        var stats = Stats(e.Target!);
        double? ms = MsPerAction(e, isCurrent, stats);

        if (e.Kind == StopKind.Minutes)
        {
            double left = Math.Max(0, e.Amount * 60_000.0 - (isCurrent ? e.ElapsedMs : e.Carried?.ElapsedMs ?? 0));
            if (ms is not > 0) return Eta.Of(left);
            double byTime = Math.Floor(left / ms.Value);
            actions.Needed = byTime;
            // Crafting can run out of materials before the time is up.
            if (MaxActionsByMaterials(e.Component!, stats) is { } cap && cap < byTime)
            {
                actions.Value = cap;
                return Eta.Of(cap * ms.Value, limited: true);
            }
            actions.Value = byTime;
            return Eta.Of(left);
        }
        if (e.Kind == StopKind.MasteryUnlock)
            return Eta.Unknown;

        if (ms is not { } msPer) return Eta.Unknown;
        double? materialCap = MaxActionsByMaterials(e.Component!, stats);

        Eta Capped(double needed)
        {
            actions.Needed = needed;
            bool limited = materialCap is { } cap && cap < needed;
            actions.Value = limited ? materialCap!.Value : needed;
            return Eta.Of(actions.Value.Value * msPer, limited);
        }
        Eta UntilOutOfMaterials()
        {
            actions.Value = materialCap;
            return materialCap is { } c ? Eta.Of(c * msPer) : Eta.Unknown;
        }

        // If the stop condition itself can't be estimated, say so ("?") rather than showing the time
        // until materials run out as if it were the estimate.
        if (e.Kind == StopKind.Consumable)
            return ConsumableActions(e, isCurrent, stats) is { } lasts ? Capped(lasts) : Eta.Unknown;
        if (e.Kind is StopKind.MasteryTask or StopKind.MasteryTasks or StopKind.MasteryChosen)
            return MasteryActions(e, isCurrent, stats) is { } needed ? Capped(needed) : Eta.Unknown;

        if (e.Kind == StopKind.UntilStopped)
            return materialCap != null ? UntilOutOfMaterials() : Eta.Unbounded;

        var unit = UnitOf(e);
        double? remaining = RemainingUnits(e, unit, isCurrent);
        double? perAction = UnitsPerAction(e, unit, isCurrent, stats);
        if (remaining is not { } rem || perAction is not { } per || per <= 0)
            return Eta.Unknown;
        double neededActions = Math.Ceiling(Math.Max(0, rem) / per);
        // Products Gained / Recipe Creations: the crafts are known from the goal itself. Use them for
        // materials, so a measured speed (actions per craft) only changes the time, not the items.
        if ((unit == Unit.Creations || unit == Unit.Gain || unit == Unit.Own) && CraftsFor(e, unit, Math.Max(0, rem), stats) is { } craftsNeeded && craftsNeeded > 0)
        {
            double steps = StepsPerCraft(stats);
            double? materialCrafts = materialCap is { } mc ? Math.Floor(mc / steps) : null;
            bool limited = materialCrafts is { } m && m < craftsNeeded;
            double crafts = limited ? materialCrafts!.Value : craftsNeeded;
            actions.Needed = craftsNeeded * steps;
            actions.CraftsNeeded = craftsNeeded;
            actions.Crafts = crafts;
            actions.Value = crafts * steps;
            return Eta.Of(actions.Value.Value * msPer, limited);
        }
        return Capped(neededActions);
    }

    /// <summary>Crafts needed for <paramref name="remaining"/> creations or products (from recipe stats).</summary>
    private static double? CraftsFor(QueueEntry e, Unit unit, double remaining, object? stats)
    {
        if (unit == Unit.Creations) return Math.Ceiling(remaining);
        if (SelectedItem(e) is not { } item) return null;
        if (ProductPerAction(stats, item, e.Adapter!.Describe(e.Target!)) is not { } perAction || perAction <= 0) return null;
        return Math.Ceiling(remaining / (perAction * StepsPerCraft(stats)));
    }

    private static Unit UnitOf(QueueEntry e)
    {
        switch (e.Kind)
        {
            case StopKind.Actions: return Unit.Actions;
            case StopKind.Level: return Unit.Xp;
            case StopKind.GameOption:
                string t = e.OptionType ?? "";
                if (t.Contains("Creation")) return Unit.Creations;
                if (t.Contains("Level")) return Unit.Xp;
                if (t.Contains("Gain")) return Unit.Gain;
                if (t.Contains("Own")) return Unit.Own;
                if (t.Contains("Spend")) return Unit.Spend;
                if (t.Contains("Remaining")) return Unit.Remaining;
                return Unit.None;
            default: return Unit.None;
        }
    }

    /// <summary>How many units are left before the stop condition is met.</summary>
    private static double? RemainingUnits(QueueEntry e, Unit unit, bool isCurrent)
    {
        switch (unit)
        {
            case Unit.Actions:
                return e.Amount - (isCurrent ? e.ActionsDone : e.Carried?.ActionsDone ?? 0);
            case Unit.Creations or Unit.Gain or Unit.Spend:
                if (isCurrent && e.Goal is { } g) return g.MaxProgress - g.CurrentProgress;
                return e.Amount - (e.Carried?.GoalProgress ?? 0); // progress kept from a paused run
            case Unit.Own:
                return Owned(e) is { } own ? e.Amount - own : null;
            case Unit.Remaining:
                return Owned(e) is { } have ? have - e.Amount : null;
            case Unit.Xp:
                if (e.Experience is not { } xp) return null;
                int level = (int)e.Amount;
                if (xp.Level >= level) return 0;
                // Include XP earlier queue entries of the same skill are forecast to earn.
                double forecastXp = xp.Xp + (s_xpLedger != null && s_xpLedger.TryGetValue(xp, out var gained) ? gained : 0);
                return Math.Max(0, xp.Table.GetXpForLevel(level) - forecastXp);
            default:
                return null;
        }
    }

    private static double? UnitsPerAction(QueueEntry e, Unit unit, bool isCurrent, object? stats)
    {
        if (unit == Unit.Actions) return 1;
        if (unit == Unit.Creations) return 1 / StepsPerCraft(stats);

        // Quantities are a plain estimate from the recipe: its listed output and full ingredient cost,
        // and step count, without doubling, preservation, step skipping or other chance bonuses. Measured rates are only a fallback
        // for what the recipe doesn't describe.
        // 1. The game's per-recipe stats.
        var item = SelectedItem(e);
        double? fromRecipe = unit switch
        {
            Unit.Xp => Num(Prop(Prop(stats, "Experience"), "XpToAdd")) / StepsPerCraft(stats),
            Unit.Gain or Unit.Own => item != null ? ProductPerAction(stats, item, e.Adapter!.Describe(e.Target!)) : null,
            Unit.Spend or Unit.Remaining => item != null ? CostPerAction(stats, item) : null,
            _ => null,
        };
        if (fromRecipe is > 0) return fromRecipe;
        // 2. Live rate of the running entry.
        int actions = e.ActionsDone - e.BaseActions;
        if (isCurrent && actions >= MinLiveActions && e.BaseProgress is { } start && SafeProgress(e) is { } now && now > start)
            return (now - start) / actions;
        // 3. Measured on an earlier run.
        return Rates.Units(UnitsKey(e));
    }

    private static double? MsPerAction(QueueEntry e, bool isCurrent, object? stats)
    {
        int actions = e.ActionsDone - e.BaseActions;
        if (isCurrent && actions >= MinLiveActions)
            return (e.ElapsedAtLastAction - e.BaseElapsedMs) / actions;
        if (Rates.Ms(MsKey(e)) is { } learned) return learned;
        return Num(Prop(stats, "Interval"));
    }

    /// <summary>The progress measure for the entry's unit, for measuring rates. Null when not tracked.</summary>
    private static double? SafeProgress(QueueEntry e)
    {
        try
        {
            return UnitOf(e) switch
            {
                Unit.Creations or Unit.Gain or Unit.Spend => e.Goal?.CurrentProgress,
                Unit.Own => Owned(e),
                Unit.Remaining => Owned(e) is { } o ? -o : null,
                Unit.Xp => e.Experience?.Xp,
                _ => null,
            };
        }
        catch (Exception) { return null; }
    }

    // ------------------------------------------------------------------ consumables

    private static string ConsumableKey(QueueEntry e, Item item) => $"{MsKey(e)}|Consumable|{item.Id}";

    /// <summary>
    /// Actions until the watched consumable (or the first of them) runs out: what's left divided by the
    /// plain use per action (from the item's data), else the live rate, else one measured before.
    /// </summary>
    private static double? ConsumableActions(QueueEntry e, bool isCurrent, object? stats)
    {
        var items = isCurrent && e.ConsumableList != null
            ? e.ConsumableList
            : Consumables.InUse(e.Component!, e.Target!).Where(i => e.ItemId == Consumables.Any || i.Id == e.ItemId).ToList();
        if (items.Count == 0) return null;
        double? soonest = null;
        int actions = e.ActionsDone - e.BaseActions;
        foreach (var item in items)
        {
            double left = Consumables.Left(e.Component!, e.Target!, item);
            double? per = Consumables.PerAction(e.Component!, item, StepsPerCraft(stats));
            if (per is not > 0 && isCurrent && actions >= MinLiveActions && e.TaskBase != null
                && e.TaskBase.TryGetValue(item, out var from) && from > left)
                per = (from - left) / actions;
            if (per is not > 0) per = Rates.Units(ConsumableKey(e, item));
            if (per is not { } r || r <= 0) continue; // can't tell for this one
            double n = Math.Ceiling(left / r);
            soonest = soonest is { } s ? Math.Min(s, n) : n;
        }
        return soonest;
    }

    // ------------------------------------------------------------------ mastery tasks

    /// <summary>(done, needed) in the task's own units: goal progress, or condition progress (0..1).</summary>
    private static (double done, double needed)? TaskProgress(ActiveMasteryGuildTask t)
    {
        if (t.ActiveGoal is { } g) return (g.CurrentProgress, g.MaxProgress);
        if (t.ConditionGoal is { } c) return (Math.Clamp(c.ProgressPercent, 0, 1), 1);
        return null; // trigger tasks (one-off events) can't be measured
    }

    /// <summary>
    /// Actions until the entry's mastery stop is met: for "Next Mastery Task" the soonest unfinished
    /// task, for "Recipe Mastery Tasks" the slowest (they all progress from the same actions).
    /// </summary>
    private static double? MasteryActions(QueueEntry e, bool isCurrent, object? stats)
    {
        double? soonest = null, slowest = 0;
        foreach (var need in TaskNeeds(e, isCurrent, stats))
        {
            if (need.Done) { if (e.Kind == StopKind.MasteryTask && isCurrent && need.Task.IsComplete) return 0; continue; }
            if (need.Actions is { } n) soonest = soonest is { } s ? Math.Min(s, n) : n;
            if (slowest is { } sl) slowest = need.Actions is { } n2 ? Math.Max(sl, n2) : null; // one unknown task makes "all" unknown
        }
        // "Next task": the soonest known one. "All tasks": the slowest, or unknown if any task can't be estimated.
        return e.Kind == StopKind.MasteryTask ? soonest : slowest;
    }

    private sealed record TaskNeed(ActiveMasteryGuildTask Task, (double done, double needed)? Progress, double? PerAction, double? Actions, bool Done);

    /// <summary>The recipe tasks an entry advances (the running entry's own list while it runs).</summary>
    /// <param name="all">Every task of the recipe (the hover table), not just the ones the running stop tracks.</param>
    private static List<ActiveMasteryGuildTask> TasksOf(QueueEntry e, bool isCurrent, bool all = false)
    {
        if (!all && isCurrent && e.MasteryTaskList != null) return e.MasteryTaskList;
        // Cached (the lookup walks the game data), but refreshed every 30 s so it follows the guild.
        long now = System.Environment.TickCount64;
        if (e.EstimateTasks == null || now - e.EstimateTasksAt > 30_000)
        {
            e.EstimateTasks = MasteryStops.RecipeTasks(e.Component!, e.Target!);
            e.EstimateTasksAt = now;
        }
        // "Specific Mastery Tasks": only the picked ones.
        if (!all && e.Kind == StopKind.MasteryChosen && e.TaskIds is { } ids)
            return e.EstimateTasks.Where(t => ids.Contains(t.Task.Id)).ToList();
        return e.EstimateTasks;
    }

    /// <summary>
    /// Each of the entry's recipe tasks: progress (including what earlier queue entries are forecast to
    /// add), progress per action, and the actions it still needs (null = can't tell).
    /// </summary>
    private static List<TaskNeed> TaskNeeds(QueueEntry e, bool isCurrent, object? stats, bool all = false)
    {
        var tasks = TasksOf(e, isCurrent, all);
        int actions = e.ActionsDone - e.BaseActions;
        var result = new List<TaskNeed>(tasks.Count);
        foreach (var t in tasks)
        {
            var progress = ForecastProgress(t);
            if (t.IsComplete || progress is { } fp && fp.done >= fp.needed) { result.Add(new TaskNeed(t, progress, null, 0, true)); continue; }
            // 1. from the goal's definition and the recipe's stats (plain: no doubling/preservation),
            // 2. live, 3. measured before (only for goals the recipe can't describe)
            double? perAction = StaticTaskRate(e, t, stats);
            if (perAction is not > 0)
            {
                perAction = null;
                if (isCurrent && TaskProgress(t) is { } now && actions >= MinLiveActions && e.TaskBase != null
                    && e.TaskBase.TryGetValue(t, out var from) && now.done > from)
                    perAction = (now.done - from) / actions;
                perAction ??= Rates.Units(TaskKey(e, t));
            }
            double? need = progress is { } p && perAction is { } r && r > 0 ? Math.Ceiling(Math.Max(0, p.needed - p.done) / r) : null;
            result.Add(new TaskNeed(t, progress, perAction, need, false));
        }
        return result;
    }

    /// <summary>Task progress plus what earlier entries in the queue are forecast to add (during ForQueue).</summary>
    private static (double done, double needed)? ForecastProgress(ActiveMasteryGuildTask t)
    {
        if (TaskProgress(t) is not { } p) return null;
        if (s_taskLedger != null && s_taskLedger.TryGetValue(t, out var added)) p.done += added;
        return p;
    }

    /// <summary>Forecast task progress added by earlier entries (by task object) while ForQueue runs.</summary>
    [ThreadStatic] private static Dictionary<object, double>? s_taskLedger;

    /// <summary>Records the task progress <paramref name="actions"/> actions of this entry will make.</summary>
    private static void ApplyTaskFlows(QueueEntry e, bool isCurrent, double actions)
    {
        if (s_taskLedger == null) return;
        // Every action advances all the recipe's tasks, picked or not.
        var needs = TaskNeeds(e, isCurrent, Stats(e.Target!), all: e.Kind == StopKind.MasteryChosen);
        // "Next Mastery Task" stops when one task completes. Others the estimate says finish on the same
        // action (rounding, e.g. 25,000 trees vs 75,000 sticks) are still separate steps: leave them one
        // action short, so the next entry gets them instead of all completing here.
        TaskNeed? first = e.Kind == StopKind.MasteryTask
            ? needs.Where(n => !n.Done && n.Actions != null).OrderBy(n => n.Actions).FirstOrDefault()
            : null;
        foreach (var need in needs)
        {
            if (need.Done || need.PerAction is not { } r) continue;
            double add = r * actions;
            if (first != null && !ReferenceEquals(need, first) && need.Progress is { } p && p.done + add >= p.needed)
                add = Math.Max(0, p.needed - p.done - r);
            s_taskLedger[need.Task] = (s_taskLedger.TryGetValue(need.Task, out var v) ? v : 0) + add;
        }
    }

    /// <summary>
    /// Per-task lines for the hover box: the game's description, % done (as forecast for when this
    /// entry runs), and the estimate. Empty for entries without mastery task stops.
    /// </summary>
    public static List<TaskLine> TaskBreakdown(QueueEntry e, bool isCurrent)
    {
        var lines = new List<TaskLine>();
        if (e.Kind is not (StopKind.MasteryTask or StopKind.MasteryTasks or StopKind.MasteryChosen) || !e.IsResolved) return lines;
        try
        {
            var stats = Stats(e.Target!);
            double? msPer = MsPerAction(e, isCurrent, stats);
            double? cap = MaxActionsByMaterials(e.Component!, stats);
            foreach (var need in TaskNeeds(e, isCurrent, stats, all: true))
            {
                if (need.Task.IsComplete) continue; // only what's left to do (earlier entries' tasks stay, marked)
                if (e.Kind == StopKind.MasteryChosen && e.TaskIds is { } ids && !ids.Contains(need.Task.Task.Id)) continue;
                string name = TaskName(need.Task);
                // Goal descriptions already show the game's "done / needed"; add the forecast percentage.
                string progress = need.Progress is { } p && p.needed > 0 ? $"{Math.Clamp(p.done / p.needed, 0, 1):P0}" : "";
                string eta;
                if (need.Done) eta = "done by an earlier entry";
                else if (need.Actions is { } n && msPer is { } ms)
                    eta = cap is { } c && c < n ? $"~{Eta.Format(c * ms)}, then out of materials" : "~" + Eta.Format(n * ms);
                else if (msPer is { } msLuck && LuckPerAction(e, need.Task, stats) is { } luck)
                    eta = $"1 every ~{Eta.Format(msLuck / luck)}"; // chance-based: average time per occurrence
                else eta = "?";
                lines.Add(new TaskLine(name, progress, eta, !need.Done && eta.Contains("materials"), need.Task.Task.Id));
            }
        }
        catch (Exception) { /* tooltip is best effort */ }
        return lines;
    }

    /// <summary>The game's own task text, as BBCode (with item icons), on one line.</summary>
    private static string TaskName(ActiveMasteryGuildTask t)
    {
        string? text = null;
        try { text = t.ActiveGoal?.GetDescription() ?? t.ConditionGoal?.GetTaskDescription(false, true); }
        catch (Exception) { }
        return (text ?? t.Task.Id).Replace("\n", " ").Trim();
    }

    /// <summary>Per-action progress for common task goals, worked out from the recipe's stats.</summary>
    private static double? StaticTaskRate(QueueEntry e, ActiveMasteryGuildTask t, object? stats)
    {
        var recipe = e.Adapter!.Describe(e.Target!);
        // Lifetime-statistic tasks ("Gain 200,000 Water Runes from Runecrafting"): no Goal, only a
        // condition whose progress is a 0..1 fraction of the statistic's target value.
        if (t.Task.Goal == null && ItemStatCondition(t.ConditionGoal) is { } stat)
        {
            if (stat.Statistic is not ItemGainedStatistic gained || stat.Value <= 0) return null;
            if (gained.Component is { } source && !ReferenceEquals(source, e.Component)) return null;
            return ProductPerAction(stats, stat.Item, recipe) is { } perAction ? perAction / stat.Value : null;
        }
        var goal = t.Task.Goal;
        // Goals tied to one recipe (or constellation, thieving target) only progress on that one.
        if (!Same(goal, "Recipe", recipe, null) || !Same(goal, "Target", recipe, null) || !Same(goal, "Constellation", recipe, null))
            return null;
        double perCraft = 1 / StepsPerCraft(stats);
        switch (goal)
        {
            case GainItemGoal gain:
                return ProductPerAction(stats, gain.Item, recipe);
            case SpendItemGoal spend:
                return CostPerAction(stats, spend.Item);
            case GainCurrencyGoal gainCurrency:
                return CurrencyPerAction(stats, gainCurrency.Currency, "CurrencyReward", "CurrencyRewards");
            case SpendCurrencyGoal spendCurrency:
                return CurrencyPerAction(stats, spendCurrency.Currency, "CurrencyCost");
            case LoseItemValueGoal lose:
            {
                // "Input N gold worth of items": ingredient quantity x sell price.
                double total = 0;
                foreach (var v in Values(Prop(stats, "ItemCost")))
                    if (v is ItemQuantity iq && (lose.Item == null || lose.Item.Id == iq.Item.Id) && iq.Item.SellsFor.Currency == lose.Currency)
                        total += iq.Quantity * iq.Item.SellsFor.Quantity;
                return total > 0 ? total * perCraft : null;
            }
            case GamesByMalcs.Melvor2.Components.Experience.ExperienceGoal:
                return Num(Prop(Prop(stats, "Experience"), "XpToAdd")) is { } xp ? xp * perCraft : null;
            case GamesByMalcs.Melvor2.Components.ArtisanAction.CompleteStepGoal:
                return Same(goal, "Category", recipe, "Category") && Same(goal, "Subcategory", recipe, "Subcategory") ? 1 : null; // one step per action
            case GamesByMalcs.Melvor2.Entities.Mining.Goals.MineRockGoal:
                return perCraft; // "Break N rocks": one break per StepsPerCraft hits
            case GamesByMalcs.Melvor2.Entities.Woodcutting.Goals.CutTreeGoal:
                return perCraft; // "Cut N trees": one tree falls per MaxHealth hits
            case GamesByMalcs.Melvor2.Entities.Woodcutting.Goals.DamageTreeGoal:
                return 1; // 1 damage per hit (plain: no weak spots, double damage or instant cuts)
            case GamesByMalcs.Melvor2.Entities.Fishing.FishRecipeGoal:
            case GamesByMalcs.Melvor2.Entities.Firemaking.BurnRecipeGoal:
            case GamesByMalcs.Melvor2.Entities.Herblore.Goals.BrewPotionTimesGoal:
            case GamesByMalcs.Melvor2.Entities.Astrology.Goals.StudyConstellationGoal:
            case GamesByMalcs.Melvor2.Entities.Thieving.Goals.PickpocketTargetGoal:
                return perCraft; // counted once per catch / burn / brew / study / completed pickpocket
            case GamesByMalcs.Melvor2.Entities.Thieving.Goals.PickpocketTargetTypeGoal:
                return Same(goal, "TargetType", recipe, "RecipeType", optional: false) && Same(goal, "Location", recipe, "Category") ? perCraft : null;
            case GamesByMalcs.Melvor2.Entities.Herblore.Goals.BrewPotionCategoryGoal:
            case GamesByMalcs.Melvor2.Entities.Herblore.Goals.BrewPotionGroupGoal:
            {
                // "Brew N <category / group>" counts potions made by matching recipes.
                bool matches = goal is GamesByMalcs.Melvor2.Entities.Herblore.Goals.BrewPotionCategoryGoal
                    ? Same(goal, "Category", recipe, "Category", optional: false)
                    : Same(goal, "PotionGroup", recipe, "PotionGroup", optional: false);
                if (!matches || !Same(goal, "Potency", recipe, "Potency")) return null;
                double brewed = 0; // one potency is rolled per brew: expected quantity = sum of quantity x chance
                foreach (var v in Values(Prop(stats, "Products")))
                    if (v is ItemQuantityChance qc) brewed += qc.Quantity * Math.Clamp(qc.Chance, 0, 1);
                return brewed > 0 ? brewed * perCraft : null;
            }
            case GainItemValueGoal value:
                // "Create N gold worth of products": product quantity x sell price.
                if (MainProduct(stats, recipe) is not { } main) return null;
                if (value.Item != null && value.Item.Id != main.item.Id) return null;
                var sells = main.item.SellsFor;
                return sells.Currency == value.Currency ? main.perAction * sells.Quantity : null;
        }
        // "Create N <recipe / category>" goals count creations, usually by product quantity.
        string name = t.Task.Goal?.GetType().Name ?? "";
        if (!(name.Contains("Recipe") || name.Contains("Craft") || name.Contains("Create"))) return null;
        bool byQuantity = Prop(t.Task.Goal, "UseOutputQuantity") is not false;
        return byQuantity && MainProduct(stats, recipe) is { } made ? made.perAction : 1 / StepsPerCraft(stats);
    }

    private static ItemStatisticCondition? ItemStatCondition(object? condition) => condition as ItemStatisticCondition;

    /// <summary>
    /// Chance-based tasks (early breaks, instant cuts, double damage, skipped steps, preservation,
    /// astrology events): how often one happens per action, from the game's chance stat. Shown as an
    /// average ("1 every ~3h"), not counted into stop estimates.
    /// </summary>
    private static double? LuckPerAction(QueueEntry e, ActiveMasteryGuildTask t, object? stats)
    {
        var goal = t.Task.Goal;
        var recipe = e.Adapter!.Describe(e.Target!);
        if (goal == null || !Same(goal, "Recipe", recipe, null)) return null;
        double? Chance(string name) => Num(Prop(Prop(stats, name), "Total")) ?? Num(Prop(stats, name));
        double? rate = goal switch
        {
            GamesByMalcs.Melvor2.Entities.Mining.EarlyBreakGoal => Num(Prop(stats, "RockBreakChance")), // rolled every hit
            GamesByMalcs.Melvor2.Entities.Woodcutting.Goals.InstantCutGoal => Chance("InstantCutChance"),
            GamesByMalcs.Melvor2.Entities.Woodcutting.Goals.DealDoubleDamageGoal => Chance("DoubleDamageChance"),
            GamesByMalcs.Melvor2.Components.ArtisanAction.SkipStepGoal => Chance("SkipStepChance"),
            GamesByMalcs.Melvor2.Components.ArtisanAction.PreserveItemGoal
                or GamesByMalcs.Melvor2.Entities.Cooking.Goals.PreserveCookingItemGoal
                or GamesByMalcs.Melvor2.Entities.Firemaking.PreserveFiremakingItemGoal
                or GamesByMalcs.Melvor2.Entities.Herblore.Goals.PreserveHerbloreItemGoal
                => Chance("PreservationChance") / StepsPerCraft(stats), // rolled once per craft
            GamesByMalcs.Melvor2.Entities.Astrology.Goals.ObserveEventGoal => EventChance(goal, stats),
            _ => null,
        };
        return rate is { } r && r > 0 ? Math.Min(r, 1) : null;
    }

    /// <summary>Astrology: chance per study of the goal's event (or any event).</summary>
    private static double? EventChance(object goal, object? stats)
    {
        var wanted = Prop(goal, "Event");
        double none = 1;
        foreach (var ev in Prop(Prop(stats, "EventStats"), "List") as IEnumerable ?? Array.Empty<object>())
        {
            if (wanted != null && !ReferenceEquals(Prop(Prop(ev, "Event"), "Value"), wanted)) continue;
            if (Num(Prop(ev, "Chance")) is { } c) none *= 1 - Math.Clamp(c, 0, 1);
        }
        return 1 - none;
    }

    /// <summary>
    /// Whether a goal's filter property matches the recipe: true when the goal leaves it unset (unless
    /// <paramref name="optional"/> is false). <paramref name="recipeProp"/> null compares with the recipe itself.
    /// </summary>
    private static bool Same(object? goal, string goalProp, object? recipe, string? recipeProp, bool optional = true)
    {
        var wanted = Prop(goal, goalProp);
        if (wanted == null) return optional;
        return ReferenceEquals(wanted, recipeProp == null ? recipe : Prop(recipe, recipeProp));
    }

    /// <summary>Currency per action from a single CurrencyQuantity stat or a list of them, by name.</summary>
    private static double? CurrencyPerAction(object? stats, object currency, params string[] props)
    {
        double total = 0;
        foreach (var name in props)
        {
            var node = Prop(stats, name);
            var items = Prop(node, "Values") is IEnumerable ? Values(node) : Prop(node, "Value") is { } one ? new[] { one } : Array.Empty<object>();
            foreach (var cq in items)
                if (ReferenceEquals(Prop(cq, "Currency"), currency) && Num(Prop(cq, "Quantity")) is { } q) total += q;
        }
        return total > 0 ? total / StepsPerCraft(stats) : null;
    }

    /// <summary>The item a target mainly makes (recipe product, logs, ore...), or null (e.g. agility).</summary>
    public static Item? ProductItem(IActionAdapter adapter, object target)
    {
        try { return MainProduct(Stats(target), adapter.Describe(target))?.item; }
        catch (Exception) { return null; }
    }

    private static (Item item, double perAction)? MainProduct(object? stats, object? recipe)
    {
        if (Prop(Prop(stats, "Product"), "Value") is ItemQuantity single) return (single.Item, single.Quantity / StepsPerCraft(stats));
        if (Values(Prop(stats, "Products")).FirstOrDefault() is ItemQuantity first) return (first.Item, first.Quantity / StepsPerCraft(stats));
        if (Prop(recipe, "Product") is ItemQuantity main && Num(Prop(stats, "ProductQuantity")) is { } q)
            return (main.Item, q / StepsPerCraft(stats));
        return null;
    }

    private static string TaskKey(QueueEntry e, ActiveMasteryGuildTask t) => $"{MsKey(e)}|task:{t.Task.Id}";

    // ------------------------------------------------------------------ game data (reflection on the recipe's Stats)

    private static string MsKey(QueueEntry e) => $"{e.EntityId}|{e.ComponentId}|{e.TargetKey}";
    private static string UnitsKey(QueueEntry e) => $"{MsKey(e)}|{e.OptionType ?? e.Kind.ToString()}|{e.ItemId}";

    private static object? Stats(object target) => Prop(target, "Stats");

    private static object? Prop(object? o, string name)
    {
        if (o == null) return null;
        try { return o.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(o); }
        catch (Exception) { return null; }
    }

    /// <summary>Value of a ValueStatNode (or a plain number).</summary>
    private static double? Num(object? nodeOrValue)
    {
        object? v = nodeOrValue is null or double or int or long or float ? nodeOrValue : Prop(nodeOrValue, "Value");
        return v switch
        {
            double d => d, int i => i, long l => l, float f => f,
            // Fishing's interval is a (Min, Max) range rolled uniformly each catch: use the average.
            ValueTuple<double, double> range => (range.Item1 + range.Item2) / 2,
            _ => null,
        };
    }

    /// <summary>Items of a ValuesStatNode&lt;T&gt; (its Values are ValueStatNodes).</summary>
    private static IEnumerable<object> Values(object? valuesNode)
    {
        if (Prop(valuesNode, "Values") is not IEnumerable list) yield break;
        foreach (var node in list)
            if (Prop(node, "Value") is { } v) yield return v;
    }

    /// <summary>
    /// Actions per completed craft. The game fires an action per step, but products, XP and costs come
    /// when the craft completes: artisan recipes take Stats.Steps steps; a tree falls after MaxHealth hits.
    /// </summary>
    private static double StepsPerCraft(object? stats)
    {
        if (stats == null) return 1;
        string type = stats.GetType().Name;
        if (type.StartsWith("Woodcutting", StringComparison.Ordinal))
            return Math.Max(1, Num(Prop(stats, "MaxHealth")) ?? 1);
        if (type.StartsWith("Thieving", StringComparison.Ordinal))
            return Math.Max(1, Num(Prop(stats, "MaxStages")) ?? 1); // a pickpocket completes (XP, task count) after MaxStages successes
        if (type.StartsWith("Mining", StringComparison.Ordinal))
        {
            // Each hit adds RockBreakChance to the rock's progress; it breaks (and gives ore and XP) at
            // 1, then restarts from MinimumProspecting. Plain estimate: no lucky early breaks.
            double perHit = Num(Prop(stats, "RockBreakChance")) ?? 0;
            double start = Num(Prop(stats, "MinimumProspecting")) ?? 0;
            return perHit > 0 ? Math.Max(1, Math.Ceiling((0.9999 - Math.Clamp(start, 0, 0.9999)) / perHit)) : 1;
        }
        return Math.Max(1, Num(Prop(stats, "Steps")) ?? 1);
    }

    /// <summary>Chance-drop tables on recipe stats, and whether each rolls once per craft (else every action).</summary>
    private static readonly (string table, bool perCraft)[] s_chanceTables =
    {
        ("OnHitItemChances", false),      // woodcutting, mining: every hit
        ("OnCutItemChances", true),       // woodcutting: when the tree falls
        ("SpecialProductChances", false), // fishing: every catch
        ("ProductChances", true),         // firemaking: every burn
    };

    private static double? ProductPerAction(object? stats, Item item, object? recipe)
    {
        double total = 0;
        if (Prop(Prop(stats, "Product"), "Value") is ItemQuantity single && single.Item.Id == item.Id) total += single.Quantity;
        foreach (var v in Values(Prop(stats, "Products")))
            if (v is ItemQuantityChance qc && qc.Item.Id == item.Id)
                total += qc.Quantity * Math.Clamp(qc.Chance, 0, 1); // Chance is a 0..1 fraction, rolled per product
        double perAction = total / StepsPerCraft(stats);
        // Chance drops (bird nests and seeds, gems, fishing specials, firemaking extras): quantity x chance,
        // the average. On-hit tables roll every action; on-cut / per-product tables once per completed craft.
        foreach (var (table, perCraft) in s_chanceTables)
            foreach (var v in Values(Prop(stats, table)))
                if (v is ItemQuantityChance qc && qc.Item.Id == item.Id)
                    perAction += qc.Quantity * Math.Clamp(qc.Chance, 0, 1) / (perCraft ? StepsPerCraft(stats) : 1);
        // Gathering skills: ProductQuantity is for the recipe's main product only (not gems, bonus drops...),
        // when the stats don't list products themselves.
        bool isMain = Prop(recipe, "Product") is not ItemQuantity main || main.Item.Id == item.Id; // unknown main: as before
        if (total == 0 && isMain && Num(Prop(stats, "ProductQuantity")) is { } q && q > 0)
            perAction += q / StepsPerCraft(stats);
        return perAction > 0 ? perAction : null;
    }

    private static double? CostPerAction(object? stats, Item item)
    {
        foreach (var v in Values(Prop(stats, "ItemCost")))
            if (v is ItemQuantity iq && iq.Item.Id == item.Id && iq.Quantity > 0) return iq.Quantity / StepsPerCraft(stats);
        return null;
    }

    /// <summary>Actions the current materials allow (crafting skills), or null when there are no costs.</summary>
    private static double? MaxActionsByMaterials(ActionComponent component, object? stats)
    {
        if (component is not IInventoryWalletComponent inv) return null;
        double? cap = null;
        bool hasCosts = false;
        foreach (var v in Values(Prop(stats, "ItemCost")))
        {
            if (v is not ItemQuantity iq || iq.Quantity <= 0) continue;
            hasCosts = true;
            double n = Math.Floor(Have(inv, iq.Item) / iq.Quantity);
            cap = cap is { } c ? Math.Min(c, n) : n;
        }
        // Costs are paid once per craft, which takes StepsPerCraft actions.
        return hasCosts && cap is { } crafts ? crafts * StepsPerCraft(stats) : null;
    }

    /// <summary>The item picked in an item/currency stop option (built lazily from the saved settings).</summary>
    private static Item? SelectedItem(QueueEntry e)
    {
        if (e.OptionType == null || e.ItemId == null) return null;
        if (e.EstimateOption == null)
        {
            var option = StopOptions.Build(e.Component!, e.Target!).FirstOrDefault(o => StopOptions.TypeKey(o) == e.OptionType);
            if (option == null || !StopOptions.Apply(option, e.Amount, e.ItemId)) return null;
            e.EstimateOption = option;
        }
        return e.EstimateOption is ItemCurrencyQuantityStopOption { IsItemSelected: true } sel ? sel.SelectedItem : null;
    }

    private static double? Owned(QueueEntry e)
    {
        if (e.Component is not IInventoryWalletComponent inv) return null;
        if (SelectedItem(e) is { } item) return Have(inv, item);
        if (e.EstimateOption is ItemCurrencyQuantityStopOption { IsCurrencySelected: true } cur)
            return inv.Wallet.GetQuantity(cur.SelectedCurrency);
        return null;
    }
}
