using System;
using System.Collections.Generic;
using System.Linq;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Components.ActionUntilX;
using GamesByMalcs.Melvor2.Components.Experience;
using GamesByMalcs.Melvor2.Conditions;
using GamesByMalcs.Melvor2.Entities;
using GamesByMalcs.Melvor2.Goals;
using Godot;

namespace ActionQueue;

public enum StopKind
{
    /// <summary>Run until the game stops the action itself (out of materials, bank full, ...). Shown as "None".</summary>
    UntilStopped = 0,
    /// <summary>Run for N completed actions (gathering skills; crafting uses the game's "Recipe Creations").</summary>
    Actions = 1,
    /// <summary>Run for N minutes of game time (offline time counts).</summary>
    Minutes = 2,
    /// <summary>Legacy (v1.0 saves): run until the skill reaches level N. New entries use the game's Reach Level.</summary>
    Level = 3,
    /// <summary>One of the game's own stop options (Products Owned, Ingredients Spent, Reach Level, ...).</summary>
    GameOption = 4,
    /// <summary>Until the skill's next Mastery Guild bonus unlocks.</summary>
    MasteryUnlock = 5,
    /// <summary>Until every Mastery Guild task for this recipe is complete.</summary>
    MasteryTasks = 6,
    /// <summary>Until any one unfinished Mastery Guild task for this recipe completes.</summary>
    MasteryTask = 7,
    /// <summary>Until the Mastery Guild tasks the user picked (TaskIds) are all complete.</summary>
    MasteryChosen = 8,
    /// <summary>Until a consumable runs out (ItemId; Consumables.Any = whichever of those in use runs out first).</summary>
    Consumable = 9,
}

/// <summary>Persisted form of an entry.</summary>
public sealed class SavedEntry
{
    public string EntityId { get; set; } = "";
    public string ComponentId { get; set; } = "";
    public string TargetKey { get; set; } = "";
    public string Label { get; set; } = "";
    public StopKind Kind { get; set; }
    public double Amount { get; set; }
    public string? OptionType { get; set; }
    public string? ItemId { get; set; }
    public string? StopLabel { get; set; }
    /// <summary>Progress made before the entry was paused or saved for later (null = none).</summary>
    public SavedProgress? Progress { get; set; }
    /// <summary>Slayer entries: monsters to reroll away from / tasks to extend.</summary>
    public SlayerRules? Slayer { get; set; }
    /// <summary>Slayer entries: what the rules did so far (rerolls, extensions, latest events).</summary>
    public SlayerLog? SlayerLog { get; set; }
    /// <summary>MasteryChosen: the picked Mastery Guild task ids.</summary>
    public List<string>? TaskIds { get; set; }
}

/// <summary>Slayer task rules (enemy ids): reroll a task for a "don't fight" monster, extend tasks for "extend" ones.</summary>
public sealed class SlayerRules
{
    public List<string> Skip { get; set; } = new();
    public List<string> Extend { get; set; } = new();
    public bool IsEmpty => Skip.Count == 0 && Extend.Count == 0;
    public SlayerRules Copy() => new() { Skip = new List<string>(Skip), Extend = new List<string>(Extend) };
}

/// <summary>
/// What a slayer entry's rules did: reroll/extension counts, currency spent, and the latest events
/// (newest last). Kept with the entry in the queue file; each event is also appended to slayer_*.log.
/// </summary>
public sealed class SlayerLog
{
    public const int MaxLines = 15;

    public int Rerolls { get; set; }
    public int Extensions { get; set; }
    /// <summary>Currency spent, by currency display name.</summary>
    public Dictionary<string, long> Spent { get; set; } = new();
    public List<SlayerLogLine> Lines { get; set; } = new();
    /// <summary>The task last logged (enemy id) and its kill progress, to spot new tasks.</summary>
    public string? TaskId { get; set; }
    public int TaskProgress { get; set; }

    /// <summary>Set by QueueManager: appends one line (with its game time, UTC) to the character's slayer log file.</summary>
    [System.Text.Json.Serialization.JsonIgnore] internal static Action<DateTime, string>? FileSink;
    /// <summary>Set by QueueManager: the game's time (UTC), which runs behind the real clock while offline progress catches up.</summary>
    [System.Text.Json.Serialization.JsonIgnore] internal static Func<DateTime>? Clock;

    internal void Add(string text, string? currency, long spent)
    {
        if (currency != null && spent > 0) Spent[currency] = (Spent.TryGetValue(currency, out var s) ? s : 0) + spent;
        var when = Clock?.Invoke() ?? DateTime.UtcNow;
        Lines.Add(new SlayerLogLine { Utc = when, Text = text });
        if (Lines.Count > MaxLines) Lines.RemoveRange(0, Lines.Count - MaxLines);
        try { FileSink?.Invoke(when, text); } catch (Exception) { /* the log file is best effort */ }
    }

    /// <summary>"skipped 12, extended 3" (empty when nothing happened yet).</summary>
    public string Counts()
    {
        var parts = new List<string>();
        if (Rerolls > 0) parts.Add($"rerolled {Rerolls:N0}");
        if (Extensions > 0) parts.Add($"extended {Extensions:N0}");
        return string.Join(", ", parts);
    }
}

public sealed class SlayerLogLine
{
    public DateTime Utc { get; set; }
    public string Text { get; set; } = "";
}

/// <summary>Counted progress of an unfinished entry (actions, time, game goal such as Products Gained).</summary>
public sealed class SavedProgress
{
    public int ActionsDone { get; set; }
    public double ElapsedMs { get; set; }
    public double? GoalProgress { get; set; }
}

public sealed class SavedQueue
{
    public int Version { get; set; } = 3;
    public bool Loop { get; set; }
    public List<SavedEntry> Entries { get; set; } = new();
    /// <summary>Queue progress at the moment the game last saved (null when it wasn't running).</summary>
    public SavedRun? Run { get; set; }
    /// <summary>A saved queue being built in the panel (not saved yet), kept until saved or closed.</summary>
    public NamedQueue? Draft { get; set; }
}

/// <summary>
/// Snapshot of a running queue, taken whenever the game writes its save so the two always agree.
/// On load it lets the queue carry on through the offline-progress catch-up.
/// </summary>
public sealed class SavedRun
{
    public int CurrentIndex { get; set; }
    public string EntityId { get; set; } = "";
    public string ComponentId { get; set; } = "";
    public string TargetKey { get; set; } = "";
    public int ActionsDone { get; set; }
    public double ElapsedMs { get; set; }
    public double? GoalProgress { get; set; }
    /// <summary>UTC time of the game save this belongs to.</summary>
    public DateTime SavedAtUtc { get; set; }
}

public sealed class QueueEntry
{
    public required string EntityId { get; init; }
    public required string ComponentId { get; init; }
    public required string TargetKey { get; init; }
    public required string Label { get; set; }
    public StopKind Kind { get; set; }
    public double Amount { get; set; }
    /// <summary>For GameOption: the game's option class name, e.g. "OwnProductStopOption".</summary>
    public string? OptionType { get; set; }
    /// <summary>For item/currency options: the selected item or currency id.</summary>
    public string? ItemId { get; set; }
    /// <summary>Text describing the stop condition (computed on the main thread).</summary>
    public string? StopLabel { get; set; }
    /// <summary>Slayer entries: reroll/extend rules (null = none).</summary>
    public SlayerRules? Slayer { get; set; }
    /// <summary>Slayer entries: what the rules did (null until they first do something).</summary>
    public SlayerLog? SlayerLog { get; set; }
    /// <summary>MasteryChosen: the picked Mastery Guild task ids.</summary>
    public List<string>? TaskIds { get; set; }

    // Resolved at runtime (null when the save doesn't have this content).
    public ActionComponent? Component { get; set; }
    public IActionAdapter? Adapter { get; set; }
    public object? Target { get; set; }
    public Texture2D? Icon { get; set; }

    /// <summary>Progress kept from an earlier, unfinished run; put back when the entry next starts.</summary>
    public SavedProgress? Carried;

    // Progress of the current run.
    public int ActionsDone;
    public double ElapsedMs;
    public string? LastError;
    private IActiveGoal? _goal;
    private Condition? _condition;
    private GamesByMalcs.Melvor2.Components.MasteryGuild.MasteryGuildBonus? _masteryBonus;
    private List<GamesByMalcs.Melvor2.Components.MasteryGuild.ActiveMasteryGuildTask>? _masteryTasks;
    private List<GamesByMalcs.Melvor2.Data.Items.Item>? _consumables;
    /// <summary>Consumables this entry watches (while running).</summary>
    internal List<GamesByMalcs.Melvor2.Data.Items.Item>? ConsumableList => _consumables;

    // Estimation (see Estimator): where the current run started, and the stop option used to read items.
    internal int BaseActions;
    internal double BaseElapsedMs;
    /// <summary>ElapsedMs when the last action completed (so speed isn't skewed by a half-done action).</summary>
    internal double ElapsedAtLastAction;
    internal double? BaseProgress;
    internal GamesByMalcs.Melvor2.Components.ActionUntilX.IStopOption? EstimateOption;
    private bool _runActive;
    internal IActiveGoal? Goal => _goal;
    /// <summary>Mastery tasks this entry tracks (while running).</summary>
    internal List<GamesByMalcs.Melvor2.Components.MasteryGuild.ActiveMasteryGuildTask>? MasteryTaskList => _masteryTasks;
    /// <summary>Recipe tasks looked up for estimating an entry that isn't running (cached).</summary>
    internal List<GamesByMalcs.Melvor2.Components.MasteryGuild.ActiveMasteryGuildTask>? EstimateTasks;
    internal long EstimateTasksAt;
    /// <summary>Each tracked task's progress when the run started (for measuring its speed).</summary>
    internal Dictionary<object, double>? TaskBase;

    public bool IsResolved => Component != null && Adapter != null && Target != null;

    public bool IsRunning => IsResolved && Adapters.IsRunning(Adapter!, Component!, Target!);

    /// <summary>The skill whose level this entry tracks: the Reach Level option's skill (combat picks one), else the entry's own.</summary>
    public ExperienceComponent? Experience => (EstimateOption as LevelStopOption)?.Experience
        ?? OptionSkill()
        ?? (Component?.Entity as ILeveledEntity<ExperienceComponent>)?.Experience;

    /// <summary>Combat level stops ("LevelStopOption:&lt;entity id&gt;") before their first run: that skill's XP.</summary>
    private ExperienceComponent? OptionSkill()
    {
        const string prefix = "LevelStopOption:";
        if (OptionType is not { } key || !key.StartsWith(prefix, StringComparison.Ordinal) || CombatAdapter.Game is not { } game) return null;
        return game.Entities.TryGetObjectById(key[prefix.Length..], out var entity)
            ? (entity as ILeveledEntity<ExperienceComponent>)?.Experience
            : null;
    }

    /// <summary>
    /// Prepares the stop condition for a new run. Returns an error text when the entry shouldn't
    /// run (goal already reached, option no longer available), otherwise null.
    /// </summary>
    public string? BeginRun()
    {
        string? error = BeginRunCore();
        if (error == null)
        {
            _runActive = true;
            // Kept progress is put back here but only dropped once the entry is really running
            // (QueueManager.CarriedConsumed), so a start that fails afterwards doesn't lose it.
            if (Carried is { } carried)
            {
                ActionsDone = carried.ActionsDone;
                ElapsedMs = carried.ElapsedMs;
                ElapsedAtLastAction = ElapsedMs;
                if (_goal != null && carried.GoalProgress is { } p && p > 0)
                    _goal.SetCurrentProgress(Math.Min(p, _goal.MaxProgress));
            }
            try { Estimator.Baseline(this); } catch (Exception) { /* estimates are best effort */ }
        }
        return error;
    }

    private string? BeginRunCore()
    {
        EndRun();
        ActionsDone = 0;
        ElapsedMs = 0;
        LastError = null;

        switch (Kind)
        {
            case StopKind.Level when Experience is { } xp && xp.Level >= (int)Amount:
                return "level already reached";
            case StopKind.MasteryUnlock:
                var guild = MasteryStops.Guild(Component!);
                if (guild == null) return "this skill has no Mastery Guild";
                _masteryBonus = MasteryStops.NextUnlock(guild);
                if (_masteryBonus == null) return "all mastery unlocks already reached";
                break;
            case StopKind.MasteryTasks:
            case StopKind.MasteryTask:
                _masteryTasks = MasteryStops.RecipeTasks(Component!, Target!).Where(t => !t.IsComplete).ToList();
                if (_masteryTasks.Count == 0) return "recipe mastery tasks already complete";
                break;
            case StopKind.MasteryChosen:
                _masteryTasks = MasteryStops.RecipeTasks(Component!, Target!)
                    .Where(t => TaskIds?.Contains(t.Task.Id) == true && !t.IsComplete).ToList();
                if (_masteryTasks.Count == 0) return "chosen mastery tasks already complete";
                break;
            case StopKind.Consumable:
                var inUse = Consumables.InUse(Component!, Target!);
                _consumables = ItemId == Consumables.Any ? inUse : inUse.Where(i => i.Id == ItemId).ToList();
                if (_consumables.Count == 0)
                {
                    _consumables = null;
                    return ItemId == Consumables.Any ? "no consumables equipped" : $"{StopLabel ?? "the consumable"}: none left or not equipped";
                }
                break;
            case StopKind.GameOption:
                var option = StopOptions.Build(Component!, Target!).FirstOrDefault(o => StopOptions.TypeKey(o) == OptionType);
                if (option == null) return "stop condition not available for this recipe";
                if (!StopOptions.Apply(option, Amount, ItemId)) return "stop condition item not available";
                if (!option.IsConfigurationValid) return "goal already reached";
                EstimateOption = option;
                if (option.IsCondition)
                {
                    _condition = option.CreateCondition();
                    if (_condition.IsMet) { _condition = null; return "goal already reached"; }
                }
                else if (option.IsGoal)
                {
                    _goal = option.CreateGoal().CreateActive();
                    _goal.SetActive();
                }
                break;
        }
        return null;
    }

    /// <summary>Progress of the game goal (Recipe Creations, Products Gained, ...) if one is active.</summary>
    public double? GoalProgress => _goal?.CurrentProgress;

    /// <summary>Puts back progress saved with the game (call right after a successful BeginRun).</summary>
    public void RestoreProgress(SavedRun run)
    {
        ActionsDone = run.ActionsDone;
        ElapsedMs = run.ElapsedMs;
        if (_goal != null && run.GoalProgress is { } p && p > 0)
            _goal.SetCurrentProgress(Math.Min(p, _goal.MaxProgress));
        try { Estimator.Baseline(this); } catch (Exception) { /* estimates are best effort */ }
    }

    /// <summary>
    /// The current run's progress, when it is a count worth keeping (actions, minutes, or a game goal
    /// like "Products Gained 616/4,800"); null otherwise. State-based stops (owned, level, mastery) need none.
    /// </summary>
    public SavedProgress? SnapshotProgress()
    {
        if (!_runActive) return null;
        bool counted = Kind switch
        {
            StopKind.Actions => ActionsDone > 0,
            StopKind.Minutes => ElapsedMs > 0,
            StopKind.GameOption => _goal != null && _goal.CurrentProgress > 0,
            _ => false,
        };
        return counted ? new SavedProgress { ActionsDone = ActionsDone, ElapsedMs = ElapsedMs, GoalProgress = _goal?.CurrentProgress } : null;
    }

    /// <summary>Remembers the current run's progress so the next start carries on from it.</summary>
    public void KeepProgress()
    {
        if (SnapshotProgress() is { } p) Carried = p;
    }

    public bool Matches(SavedRun run) =>
        EntityId == run.EntityId && ComponentId == run.ComponentId && TargetKey == run.TargetKey;

    /// <summary>Releases the game goal (it unsubscribes from game events).</summary>
    public void EndRun()
    {
        if (_runActive)
        {
            _runActive = false;
            try { Estimator.Learn(this); } catch (Exception) { /* estimates are best effort */ }
        }
        _goal?.Reset();
        _goal = null;
        _condition = null;
        _masteryBonus = null;
        _masteryTasks = null;
        _consumables = null;
    }

    public bool IsConditionMet() => Kind switch
    {
        StopKind.Actions => ActionsDone >= (int)Amount,
        StopKind.Minutes => ElapsedMs >= Amount * 60_000.0,
        StopKind.Level => Experience is { } xp && xp.Level >= (int)Amount,
        StopKind.GameOption => _goal?.IsComplete == true || _condition?.IsMet == true,
        StopKind.MasteryUnlock => _masteryBonus?.Requirements.AreMet == true,
        StopKind.MasteryTasks or StopKind.MasteryChosen => _masteryTasks != null && _masteryTasks.All(t => t.IsComplete),
        StopKind.MasteryTask => _masteryTasks != null && _masteryTasks.Any(t => t.IsComplete),
        StopKind.Consumable => _consumables != null && _consumables.Any(i => Consumables.Left(Component!, Target!, i) <= 0),
        _ => false,
    };

    public string ConditionText(bool active)
    {
        switch (Kind)
        {
            case StopKind.Actions:
                string noun = IsResolved ? Adapter!.CountNoun(Target!) : "actions";
                return active ? $"{ActionsDone:N0}/{(int)Amount:N0} {noun}"
                    : Carried is { } ca ? $"{ca.ActionsDone:N0}/{(int)Amount:N0} {noun}" : $"{(int)Amount:N0} {noun}";
            case StopKind.Minutes:
                return active ? $"{ElapsedMs / 60_000.0:0.0}/{Amount:0.#} min"
                    : Carried is { } cm ? $"{cm.ElapsedMs / 60_000.0:0.0}/{Amount:0.#} min" : $"{Amount:0.#} min";
            case StopKind.Level:
                var lvl = Experience?.Level;
                return lvl is { } l ? $"to level {(int)Amount} (now {l})" : $"to level {(int)Amount}";
            case StopKind.GameOption:
                string label = StopLabel ?? OptionType ?? "stop condition";
                if (!active) return Carried?.GoalProgress is { } cg ? $"{label}  ({cg:N0}/{Amount:N0})" : label;
                if (_goal != null) return $"{label}  ({_goal.CurrentProgress:N0}/{_goal.MaxProgress:N0})";
                if (_condition != null)
                {
                    // Reach Level: the game's % is total XP / total XP for the level, which sits at 99% for a
                    // whole high level. Show the level and the XP still to go instead.
                    if (OptionType?.Contains("Level") == true && Experience is { } exp)
                    {
                        double toGo = Math.Max(0, exp.Table.GetXpForLevel((int)Amount) - exp.Xp);
                        return $"{label}  (level {exp.Level}, {toGo:N0} XP to go)";
                    }
                    // Owned / remaining: the real count reads better than the game's "% since this run started".
                    if (OwnedNow() is { } have)
                        return OptionType?.Contains("Remaining") == true
                            ? $"{label}  ({have:N0} left)"
                            : $"{label}  ({have:N0}/{Amount:N0})";
                    return $"{label}  ({Math.Clamp(_condition.ProgressPercent, 0, 1):P0})";
                }
                return label;
            case StopKind.MasteryUnlock:
                return active && _masteryBonus != null
                    ? $"until {UnlockText(_masteryBonus)}"
                    : "until next mastery unlock";
            case StopKind.MasteryTasks:
                return active && _masteryTasks != null
                    ? $"recipe mastery tasks ({_masteryTasks.Count(t => t.IsComplete)}/{_masteryTasks.Count})"
                    : "until recipe mastery tasks are done";
            case StopKind.MasteryTask:
                return active && _masteryTasks != null
                    ? $"until next mastery task ({_masteryTasks.Count} unfinished)"
                    : "until next mastery task";
            case StopKind.MasteryChosen:
                int n = TaskIds?.Count ?? 0;
                return active && _masteryTasks != null
                    ? $"until {n} chosen mastery task{(n == 1 ? "" : "s")} ({n - _masteryTasks.Count(t => !t.IsComplete)}/{n})"
                    : $"until {n} chosen mastery task{(n == 1 ? "" : "s")}";
            case StopKind.Consumable:
                string what = ItemId == Consumables.Any ? "a consumable" : StopLabel ?? "consumable";
                if (active && _consumables != null && _consumables.Count > 0)
                {
                    int left = _consumables.Min(i => Consumables.Left(Component!, Target!, i));
                    return $"until {what} runs out ({left:N0} left)";
                }
                return $"until {what} runs out";
            default:
                return "until it stops";
        }
    }

    private string UnlockText(GamesByMalcs.Melvor2.Components.MasteryGuild.MasteryGuildBonus bonus)
        => Component != null && MasteryStops.Guild(Component) is { } guild
            ? MasteryStops.UnlockLabel(guild, bonus)
            : bonus.DisplayName.Text;

    /// <summary>How many of the stop option's item/currency there are now (owned/remaining stops), or null.</summary>
    private double? OwnedNow()
    {
        if (Component is not IInventoryWalletComponent inv || EstimateOption is not ItemCurrencyQuantityStopOption q)
            return null;
        try
        {
            if (q.IsItemSelected) return inv.Inventory.GetQuantity(q.SelectedItem);
            if (q.IsCurrencySelected) return inv.Wallet.GetQuantity(q.SelectedCurrency);
        }
        catch (Exception) { }
        return null;
    }

    public SavedEntry ToSaved() => new()
    {
        EntityId = EntityId, ComponentId = ComponentId, TargetKey = TargetKey,
        Label = Label, Kind = Kind, Amount = Amount,
        OptionType = OptionType, ItemId = ItemId, StopLabel = StopLabel,
        Progress = Carried, Slayer = Slayer, SlayerLog = SlayerLog,
        TaskIds = TaskIds is { } ids ? new List<string>(ids) : null,
    };

    /// <summary>" · don't fight 3, extend 2" for slayer entries with rules, else "".</summary>
    public string RulesText()
    {
        if (Slayer is not { IsEmpty: false } r) return "";
        var parts = new List<string>();
        if (r.Skip.Count > 0) parts.Add($"don't fight {r.Skip.Count}");
        if (r.Extend.Count > 0) parts.Add($"extend {r.Extend.Count}");
        string done = SlayerLog?.Counts() ?? "";
        return "  ·  " + string.Join(", ", parts) + (done.Length > 0 ? $"  ·  {done}" : "");
    }
}

/// <summary>What the user picked in the panel's "Stop Condition" area.</summary>
public sealed record StopChoice(StopKind Kind, double Amount, string? OptionType, string? ItemId, string? Label)
{
    /// <summary>Slayer entries: reroll/extend rules.</summary>
    public SlayerRules? Slayer { get; init; }
    /// <summary>MasteryChosen: the picked Mastery Guild task ids.</summary>
    public List<string>? TaskIds { get; init; }
}
