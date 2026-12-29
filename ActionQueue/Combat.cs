using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.CombatAreas;
using GamesByMalcs.Melvor2.Components.SlayerTasks;
using GamesByMalcs.Melvor2.Conditions;
using GamesByMalcs.Melvor2.Data;
using GamesByMalcs.Melvor2.Entities.Combat;
using GamesByMalcs.Melvor2.Entities.Slayer;

namespace ActionQueue;

public enum CombatKind { Monster, Dungeon, Slayer }

/// <summary>
/// A combat queue target: one enemy in a combat area, a dungeon, or a slayer master's tasks.
/// Instances are cached per key (the queue compares targets by reference).
/// </summary>
public sealed class CombatTarget
{
    public required CombatKind Kind { get; init; }
    public required string Key { get; init; }
    public CombatArea? Area { get; init; }
    public Enemy? Enemy { get; init; }
    public Dungeon? Dungeon { get; init; }
    public ActiveSlayerMaster? Master { get; init; }
    /// <summary>Slayer: the task enemy the queue last sent the player to (to follow the next task).</summary>
    internal Enemy? LastTask;
}

/// <summary>
/// Drives CombatActionComponent. The game starts combat when an area/enemy or dungeon is selected
/// (CombatAreasComponent.AreaSelected → TryStart) and unselects it when combat stops.
/// </summary>
internal sealed class CombatAdapter : IActionAdapter
{
    /// <summary>The bound game (set by QueueManager), for slayer masters, which live on another entity.</summary>
    internal static Game? Game;

    private static readonly Dictionary<string, CombatTarget> s_cache = new();
    private static object? s_cacheOwner;

    public bool Handles(ActionComponent c) => c is CombatActionComponent;

    private static CombatAreasComponent Areas(ActionComponent c) => ((CombatEntity)c.Entity).Areas;

    internal static IEnumerable<ActiveSlayerMaster> Masters()
        => Game?.Entities.GetAllObjects().OfType<SlayerEntity>().FirstOrDefault()?.Tasks.ActiveMasters.Values
           ?? Enumerable.Empty<ActiveSlayerMaster>();

    private static CombatTarget Cached(CombatAreasComponent areas, string key, Func<CombatTarget> create)
    {
        lock (s_cache)
        {
            if (!ReferenceEquals(s_cacheOwner, areas)) { s_cache.Clear(); s_cacheOwner = areas; } // new save
            if (!s_cache.TryGetValue(key, out var t)) s_cache[key] = t = create();
            return t;
        }
    }

    private static CombatTarget MonsterTarget(CombatAreasComponent areas, CombatArea area, Enemy enemy)
    {
        string key = $"enemy:{area.Id}|{enemy.Id}";
        return Cached(areas, key, () => new CombatTarget { Kind = CombatKind.Monster, Key = key, Area = area, Enemy = enemy });
    }

    private static CombatTarget DungeonTarget(CombatAreasComponent areas, Dungeon dungeon)
    {
        string key = $"dungeon:{dungeon.Id}";
        return Cached(areas, key, () => new CombatTarget { Kind = CombatKind.Dungeon, Key = key, Dungeon = dungeon });
    }

    private static CombatTarget SlayerTarget(CombatAreasComponent areas, ActiveSlayerMaster master)
    {
        string key = $"slayer:{master.Data.Id}";
        return Cached(areas, key, () => new CombatTarget { Kind = CombatKind.Slayer, Key = key, Master = master });
    }

    public object? GetActiveTarget(ActionComponent c)
    {
        var areas = Areas(c);
        return areas.CurrentArea?.Area switch
        {
            Dungeon d => DungeonTarget(areas, d),
            CombatArea a when areas.SelectedEnemy is { } enemy => MonsterTarget(areas, a, enemy),
            _ => null,
        };
    }

    public string GetKey(object t) => ((CombatTarget)t).Key;

    public object? FindTarget(ActionComponent c, string key)
    {
        var areas = Areas(c);
        int colon = key.IndexOf(':');
        if (colon < 0) return null;
        string kind = key[..colon], rest = key[(colon + 1)..];
        switch (kind)
        {
            case "enemy":
                var parts = rest.Split('|');
                if (parts.Length != 2) return null;
                if (areas.ActiveAreas.Keys.FirstOrDefault(a => a.Id == parts[0]) is not CombatArea area) return null;
                var enemy = area.Enemies.FirstOrDefault(x => x.Id == parts[1]);
                return enemy != null ? MonsterTarget(areas, area, enemy) : null;
            case "dungeon":
                return areas.ActiveAreas.Keys.FirstOrDefault(a => a.Id == rest) is Dungeon d ? DungeonTarget(areas, d) : null;
            case "slayer":
                var master = Masters().FirstOrDefault(m => m.Data.Id == rest);
                return master != null ? SlayerTarget(areas, master) : null;
        }
        return null;
    }

    public IEnumerable<object> AllTargets(ActionComponent c)
    {
        var areas = Areas(c);
        var list = new List<object>();
        foreach (var active in areas.ActiveAreas.Values)
            if (active.Area is CombatArea area)
                foreach (var enemy in area.Enemies)
                    list.Add(MonsterTarget(areas, area, enemy));
        foreach (var active in areas.ActiveAreas.Values)
            if (active.Area is Dungeon dungeon)
                list.Add(DungeonTarget(areas, dungeon));
        foreach (var master in Masters())
            list.Add(SlayerTarget(areas, master));
        return list;
    }

    public IDescribedObject? Describe(object t)
    {
        var ct = (CombatTarget)t;
        return ct.Kind switch
        {
            CombatKind.Monster => ct.Enemy,
            CombatKind.Dungeon => ct.Dungeon,
            _ => ct.Master!.Data,
        };
    }

    public string Name(object t)
    {
        var ct = (CombatTarget)t;
        return ct.Kind switch
        {
            CombatKind.Monster => $"{ct.Enemy!.DisplayName.Text} ({ct.Area!.DisplayName.Text})",
            CombatKind.Dungeon => $"Dungeon: {ct.Dungeon!.DisplayName.Text}",
            _ => $"Slayer tasks: {ct.Master!.Data.DisplayName.Text}",
        };
    }

    public string CountLabel(object t) => ((CombatTarget)t).Kind switch
    {
        CombatKind.Monster => "Kills",
        CombatKind.Dungeon => "Dungeon Completions",
        _ => "Slayer Tasks Completed",
    };

    public string CountNoun(object t) => ((CombatTarget)t).Kind switch
    {
        CombatKind.Monster => "kills",
        CombatKind.Dungeon => "completions",
        _ => "tasks",
    };

    private static bool Met(ConditionGroup? group) => group == null || group.AreMet;

    public Adapters.Availability? AvailabilityOf(object t)
    {
        var ct = (CombatTarget)t;
        switch (ct.Kind)
        {
            case CombatKind.Monster:
                if (!Met(ct.Area!.DisplayRequirements) || !Met(ct.Enemy!.DisplayRequirements)) return Adapters.Availability.Hidden;
                return Met(ct.Area.UnlockRequirements) && Met(ct.Enemy.Requirements) ? Adapters.Availability.Unlocked : Adapters.Availability.Locked;
            case CombatKind.Dungeon:
                if (!Met(ct.Dungeon!.DisplayRequirements)) return Adapters.Availability.Hidden;
                return Met(ct.Dungeon.UnlockRequirements) ? Adapters.Availability.Unlocked : Adapters.Availability.Locked;
            default:
                return Met(ct.Master!.Data.UnlockRequirements) ? Adapters.Availability.Unlocked : Adapters.Availability.Locked;
        }
    }

    public bool IsActive(ActionComponent c, object t)
    {
        var ct = (CombatTarget)t;
        var areas = Areas(c);
        switch (ct.Kind)
        {
            case CombatKind.Monster:
                return ReferenceEquals(areas.CurrentArea?.Area, ct.Area) && ReferenceEquals(areas.SelectedEnemy, ct.Enemy);
            case CombatKind.Dungeon:
                return ReferenceEquals(areas.CurrentArea?.Area, ct.Dungeon);
            default:
                var task = ct.Master!.CurrentTask;
                var fighting = areas.SelectedEnemy;
                // Right after a task completes the old enemy is still selected until Maintain moves on.
                return fighting != null && task != null && (ReferenceEquals(fighting, task) || ReferenceEquals(fighting, ct.LastTask));
        }
    }

    public void Start(ActionComponent c, object t)
    {
        var ct = (CombatTarget)t;
        var areas = Areas(c);
        switch (ct.Kind)
        {
            case CombatKind.Monster:
                areas.SelectEnemy(ct.Area!, ct.Enemy!);
                break;
            case CombatKind.Dungeon:
                areas.SelectDungeon(ct.Dungeon!);
                break;
            default:
                var master = ct.Master!;
                if (master.CurrentTask == null) master.StartInitialTask();
                if (master.CurrentTask is not { } task) return; // no enemy available: the start fails
                ct.LastTask = task;
                areas.SelectEnemy(master.GetCurrentTaskArea(task), task);
                break;
        }
    }

    /// <summary>
    /// Slayer rules: reroll while the task is a "don't fight" monster, then extend it if it's an "extend" one
    /// (both cost the master's currency). Returns why the entry can't go on, or null.
    /// </summary>
    /// <param name="log">The entry's slayer log: new tasks, rerolls and extensions are added to it.</param>
    /// <param name="changed">Called when the log changes (to save it).</param>
    internal static string? ApplySlayerRules(CombatTarget t, SlayerRules? rules, SlayerLog? log = null, Action? changed = null)
    {
        if (t.Kind != CombatKind.Slayer) return null;
        var master = t.Master!;
        if (master.CurrentTask == null) master.StartInitialTask();
        if (master.CurrentTask == null) return null;
        var wallet = Game?.Entities.GetAllObjects().OfType<SlayerEntity>().FirstOrDefault()?.Tasks.Wallet;
        bool CanPay(GamesByMalcs.Melvor2.Data.Currencies.CurrencyQuantity cost)
            => wallet == null || wallet.GetQuantity(cost.Currency) >= cost.Quantity;

        var skip = new HashSet<string>(rules?.Skip ?? new List<string>());
        if (skip.Contains(master.CurrentTask.Id))
        {
            // The game gives any monster of the master's areas that isn't blocked or demo-locked.
            bool anyAllowed = MasterEnemies(master).Any(e => !skip.Contains(e.Id) && CanBeTask(master, e));
            if (!anyAllowed) return "every monster this master gives is on the don't-fight list";
            // If auto-slayer already sent the fight to this monster, Maintain follows the reroll from it.
            // Otherwise LastTask stays the enemy being fought (the finished task), which Maintain moves on from.
            var areas = Game?.Entities.GetAllObjects().OfType<CombatEntity>().FirstOrDefault()?.Areas;
            if (areas == null || ReferenceEquals(areas.SelectedEnemy, master.CurrentTask)) t.LastTask = master.CurrentTask;
            var skipped = master.CurrentTask;
            var rerollCurrency = master.Stats.RerollCost.Value.Currency;
            long before = Have(rerollCurrency);
            int rerolls = 0;
            string? refused = null;
            for (int i = 0; i < MaxRerolls && master.CurrentTask is { } task && skip.Contains(task.Id); i++)
            {
                var cost = master.Stats.RerollCost.Value;
                if (!CanPay(cost)) { refused = $"not enough {cost.Currency.DisplayName.Text} to reroll the slayer task"; break; }
                var was = master.CurrentTask;
                master.RerollTask();
                if (!ReferenceEquals(was, master.CurrentTask) || Have(rerollCurrency) < before) rerolls++;
            }
            if (rerolls > 0 && log != null)
            {
                long spent = Math.Max(0, before - Have(rerollCurrency));
                log.Rerolls += rerolls;
                string to = master.CurrentTask is { } now ? $"{Name(now)} ({master.TaskLength:N0} kills)" : "no task";
                string times = rerolls == 1 ? "" : $"{rerolls:N0} rerolls, ";
                log.Add($"Skipped {Name(skipped)} \u2192 {to}, {times}{Cost(spent, rerollCurrency)}", rerollCurrency.DisplayName.Text, spent);
                Seen(); // the reroll line names the new task: no separate "New task" line
            }
            if (refused != null) return refused;
            // Still unlucky after MaxRerolls: carry on next tick (running) rather than give up after paying.
            if (master.CurrentTask is { } still && skip.Contains(still.Id)) return null;
        }

        // A task the game gave (after a finished one, or the first one the entry sees).
        if (log != null && master.CurrentTask is { } got && (got.Id != log.TaskId || master.TaskProgress < log.TaskProgress))
        {
            log.Add(master.TaskProgress > 0
                ? $"Task: {Name(got)} ({master.TaskProgress:N0} / {master.TaskLength:N0} kills)"
                : $"New task: {Name(got)} ({master.TaskLength:N0} kills)", null, 0);
            Seen();
        }
        if (log != null) log.TaskProgress = master.TaskProgress;

        if (rules != null && master.CurrentTask is { } current && !master.IsTaskExtended && rules.Extend.Contains(current.Id)
            && CanPay(master.Stats.ExtensionCost.Value))
        {
            // can't afford it: fight the normal length
            var currency = master.Stats.ExtensionCost.Value.Currency;
            long before = Have(currency);
            int length = master.TaskLength;
            master.ExtendTask();
            if (master.IsTaskExtended && log != null)
            {
                long spent = Math.Max(0, before - Have(currency));
                log.Extensions++;
                int more = master.TaskLength - length;
                // Net for the whole task: coins per kill x task kills, minus what the extension cost
                // (plain: no task doubling). Shown instead of the cost, to see if the farm pays.
                string result = Cost(spent, currency);
                if (RewardPerKill(master, current) is { } reward && ReferenceEquals(reward.Currency, currency))
                {
                    long net = reward.Quantity * master.TaskLength - spent;
                    result = $"net {(net >= 0 ? "+" : "\u2212")}{Math.Abs(net):N0} {currency.DisplayName.Text}";
                }
                log.Add($"Extended {Name(current)} ({(more > 0 ? $"+{more:N0} kills, " : "")}{result})", currency.DisplayName.Text, spent);
                changed?.Invoke();
            }
        }
        return null;

        long Have(GamesByMalcs.Melvor2.Data.Currencies.Currency c) => wallet?.GetQuantity(c) ?? 0;
        void Seen()
        {
            log!.TaskId = master.CurrentTask?.Id;
            log.TaskProgress = master.TaskProgress;
            changed?.Invoke();
        }
    }

    /// <summary>Slayer currency the master pays per kill of <paramref name="enemy"/> (as the game's task panel shows it).</summary>
    private static GamesByMalcs.Melvor2.Data.Currencies.CurrencyQuantity? RewardPerKill(ActiveSlayerMaster master, Enemy enemy)
    {
        try
        {
            master.Stats.SetInput("EnemyHitpoints", enemy.BaseMaxHitpoints);
            return master.Stats.RewardCurrency.Value;
        }
        catch (Exception) { return null; }
    }

    private static string Name(Enemy? e) => e == null ? "?" : ((IDescribedObject)e).DisplayName.Text;
    private static string Cost(long spent, GamesByMalcs.Melvor2.Data.Currencies.Currency c)
        => spent > 0 ? $"{spent:N0} {c.DisplayName.Text}" : "free";

    /// <summary>Rerolls tried per call (each costs the master's currency); more follow on the next tick.</summary>
    private const int MaxRerolls = 50;

    /// <summary>Whether the game can give this monster as a task (same rule as ActiveSlayerMaster's list).</summary>
    internal static bool CanBeTask(ActiveSlayerMaster master, Enemy enemy)
        => !master.IsEnemyBlocked(enemy)
           && enemy.Requirements?.Conditions.Any(c => c is GamesByMalcs.Melvor2.Components.Completion.DemoLockedCondition) != true;

    /// <summary>The monsters in a slayer master's areas (for the rules picker and drop stops).</summary>
    internal static List<Enemy> MasterEnemies(ActiveSlayerMaster master)
        => master.Data.Areas.SelectMany(a => a.Enemies).Distinct().ToList();

    /// <summary>Slayer: after a task completes the game picks the next one; go and fight it.</summary>
    public void Maintain(ActionComponent c, object t)
    {
        var ct = (CombatTarget)t;
        if (ct.Kind != CombatKind.Slayer || !c.IsStarted) return;
        var areas = Areas(c);
        var master = ct.Master!;
        if (master.CurrentTask is not { } task)
        {
            c.TryStop(force: true); // the master has no more tasks to give
            return;
        }
        var fighting = areas.SelectedEnemy;
        if (ReferenceEquals(fighting, task)) { ct.LastTask = task; return; } // auto-slayer already moved on
        if (fighting != null && ReferenceEquals(fighting, ct.LastTask))
        {
            ct.LastTask = task;
            areas.SelectEnemy(master.GetCurrentTaskArea(task), task);
        }
    }
}
