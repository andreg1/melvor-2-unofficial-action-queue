using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using GamesByMalcs.Melvor2;
using GamesByMalcs.Melvor2.Components.Actions;
using GamesByMalcs.Melvor2.Core;
using GamesByMalcs.Melvor2.Data;
using GamesByMalcs.Melvor2.Entities;
using GamesByMalcs.Melvor2.EventBus;
using GamesByMalcs.Melvor2.Localization;
using GamesByMalcs.Melvor2.Saves;
using Godot;

namespace ActionQueue;

/// <summary>
/// Owns the queue and drives it from the game tick (so it also runs during offline progress).
///
/// Threading: Tick() runs on the main thread while playing, but on a worker thread while
/// the game simulates offline progress. All state is guarded by <see cref="Sync"/>, and nothing
/// in the tick path touches Godot nodes. The UI polls <see cref="Revision"/> to know when to redraw.
/// </summary>
public sealed class QueueManager
{
    public readonly object Sync = new();

    private readonly List<QueueEntry> _entries = new();
    private Game? _game;
    private EventChannel<ActionPerformedEventArgs>? _actionPerformed;
    private string? _savePath;
    private volatile bool _saveRequested;
    /// <summary>
    /// Where the next tick should start when there is no current entry (after Start resumes a paused
    /// queue, or the current entry was removed); -1 means "after CurrentIndex".
    /// </summary>
    private int _startAt = -1;

    /// <summary>Run snapshot taken at the game's last save; written with the queue file.</summary>
    private SavedRun? _lastRun;
    /// <summary>Set when a run was restored from disk: the first tick re-starts or settles it.</summary>
    private bool _resumePending;
    private bool _resumeFailed;

    // Combat: the game doesn't publish ActionPerformed for fights, so kills/completions/tasks are counted here.
    private GamesByMalcs.Melvor2.Entities.Combat.CombatEntity? _combat;
    private GamesByMalcs.Melvor2.Components.SlayerTasks.SlayerTasksComponent? _slayer;
    /// <summary>Label of the combat entry the player died in (set by the death event, handled on the next tick).</summary>
    private string? _diedFighting;

    public IReadOnlyList<QueueEntry> Entries => _entries;

    // Draft: a saved queue being built in the panel while the live queue keeps running. No run state.
    private List<QueueEntry>? _draft;
    private (List<QueueEntry>? entries, string name, bool loop)? _draftStash; // set aside during the self-test
    public bool HasDraft => _draft != null;
    public IReadOnlyList<QueueEntry> DraftEntries => (IReadOnlyList<QueueEntry>?)_draft ?? Array.Empty<QueueEntry>();
    public string DraftName { get; private set; } = "";
    public bool DraftLoop { get; private set; }
    public int CurrentIndex { get; private set; } = -1;
    public bool Running { get; private set; }
    public bool Loop { get; private set; }
    public string Status { get; private set; } = "Load a save to use the queue.";
    public bool IsBound => _game != null;
    public Game? BoundGame => _game;
    public bool IsCountingActions => _actionPerformed != null;

    /// <summary>Game ticks received since binding (diagnostics).</summary>
    public long TicksSeen;
    /// <summary>Non-sub ActionPerformed events seen since binding, any component (diagnostics).</summary>
    public long ActionEventsSeen;

    /// <summary>Incremented on every visible change; the UI redraws when it changes.</summary>
    public int Revision { get; private set; }

    /// <summary>The entry the queue is on or will start with next (for estimates).</summary>
    /// <summary>Where the queue is or goes next: the running entry, else the chosen start, else the paused entry, else the top.</summary>
    public int NextIndex => Running && CurrentIndex >= 0 ? CurrentIndex : _startAt >= 0 ? _startAt : CurrentIndex >= 0 ? CurrentIndex : 0;

    /// <summary>The entry picked to run next (clicked row), or -1.</summary>
    public int StartAt => _startAt;

    /// <summary>
    /// Picks the entry Start begins with (stopped/paused), or the one to run after the current entry
    /// (running; the current entry isn't interrupted). Clicking the running entry clears the choice.
    /// </summary>
    public string SetStartAt(int index)
    {
        lock (Sync)
        {
            if (index < 0 || index >= _entries.Count) return "";
            string label = $"{index + 1}. {_entries[index].Label}";
            if (Running && index == CurrentIndex)
            {
                _startAt = -1;
                Touch();
                return "The queue carries on in order.";
            }
            _startAt = index;
            Touch();
            return Running ? $"Next after the current entry: {label}" : $"Start will begin at {label}";
        }
    }

    public QueueEntry? Current => CurrentIndex >= 0 && CurrentIndex < _entries.Count ? _entries[CurrentIndex] : null;

    // ------------------------------------------------------------------ binding

    public void Bind(Game game)
    {
        lock (Sync)
        {
            if (ReferenceEquals(_game, game)) return;
            Unbind();
            _game = game;
            TicksSeen = 0;
            ActionEventsSeen = 0;

            // Count completed actions through the game's global event bus.
            var busProp = typeof(Game).GetProperty("EventBus", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (busProp?.GetValue(game) is GameEventBus bus)
            {
                _actionPerformed = bus.ActionPerformed;
                _actionPerformed.Subscribe(ActionPerformedHandler);
            }
            else
            {
                ModEntry.LogError("Could not find Game.EventBus; 'actions' stop conditions will not count.");
            }

            CombatAdapter.Game = game;
            SubscribeCombat(game);
            InstallTicker(game);
            SaveManager.LocalSaved += GameSavedHandler;

            _savePath = BuildSavePath(game);
            SlayerLog.FileSink = AppendSlayerLog;
            SlayerLog.Clock = () => _gameClock;
            // Offline progress replays the time since this save: the game clock starts there.
            var savedAt = game.LoadedSaveTimestamp.ToUniversalTime();
            _gameClock = savedAt > DateTime.UtcNow.AddDays(-30) && savedAt <= DateTime.UtcNow ? savedAt : DateTime.UtcNow;
            var run = LoadFromDisk();
            Status = _entries.Count == 0 ? "Pick a skill and target, then press \"Add\"." : "Ready.";
            if (run != null) TryResume(game, run);
            Touch();
        }
    }

    public void Unbind()
    {
        lock (Sync)
        {
            if (_game == null) return;
            FlushSave();
            SaveManager.LocalSaved -= GameSavedHandler;
            _actionPerformed?.Unsubscribe(ActionPerformedHandler);
            _actionPerformed = null;
            UnsubscribeCombat();
            CombatAdapter.Game = null;
            SlayerLog.FileSink = null;
            SlayerLog.Clock = null;
            _game = null;
            foreach (var e in _entries) e.EndRun();
            _entries.Clear();
            _draft = null; // it's on disk with the queue
            CurrentIndex = -1; _startAt = -1;
            Running = false;
            _lastRun = null;
            _resumePending = false;
            Status = "Load a save to use the queue.";
            Touch();
        }
    }

    /// <summary>
    /// Adds our ticker to Game.TickingEntities. The list is replaced (not mutated) so a concurrently
    /// running offline-progress loop keeps enumerating the old instance safely.
    /// </summary>
    private void InstallTicker(Game game)
    {
        var field = typeof(Game).GetField("<TickingEntities>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (field?.GetValue(game) is not List<ITickingEntity> list)
        {
            ModEntry.LogError("Could not find Game.TickingEntities; the queue cannot run.");
            return;
        }
        if (list.OfType<QueueTicker>().Any()) return;
        var copy = new List<ITickingEntity>(list) { new QueueTicker(this) };
        field.SetValue(game, copy);
    }

    // ------------------------------------------------------------------ user commands (UI thread)

    /// <summary>Captures whatever the player is doing right now as a new queue entry.</summary>
    public string AddCurrentAction(StopChoice stop)
    {
        lock (Sync)
        {
            if (_game == null) return "No save loaded.";
            var active = _game.ActionManager.ActiveActions.FirstOrDefault();
            if (active == null) return "Nothing is running. Start an action in game first.";
            var adapter = Adapters.For(active);
            if (adapter == null) return $"{active.Entity.DisplayName.Text} isn't supported by the queue yet.";
            var target = adapter.GetActiveTarget(active);
            if (target == null) return "Couldn't work out what the current action is doing.";
            return AddTarget(active, target, stop);
        }
    }

    /// <summary>Adds any target (e.g. picked from the list) without touching what is running.</summary>
    /// <param name="atStart">
    /// Put it where the queue goes next instead of at the end: right after the running entry (so it
    /// runs next without interrupting), or, when paused/stopped, where Start will begin.
    /// </param>
    public string AddTarget(ActionComponent component, object target, StopChoice stop, bool atStart = false)
    {
        lock (Sync)
        {
            if (_game == null) return "No save loaded.";
            var adapter = Adapters.For(component);
            if (adapter == null) return $"{component.Entity.DisplayName.Text} isn't supported by the queue yet.";
            var entry = CreateEntry(component, adapter, target, stop);
            if (!atStart || _entries.Count == 0)
            {
                _entries.Add(entry);
                Changed();
                return $"Added to the end: {entry.Label}";
            }

            bool runningEntry = Running && CurrentIndex >= 0;
            int index = Math.Clamp(runningEntry ? CurrentIndex + 1 : NextIndex, 0, _entries.Count);
            _entries.Insert(index, entry);
            if (CurrentIndex >= index) CurrentIndex++;
            if (_lastRun is { } run && run.CurrentIndex >= index) run.CurrentIndex++;
            if (runningEntry) { if (_startAt >= index) _startAt++; }
            else _startAt = index; // Start begins with the new entry (a paused entry follows, keeping its progress)
            Changed();
            return runningEntry ? $"Added next (after the current entry): {entry.Label}" : $"Added to the start: {entry.Label}";
        }
    }

    /// <summary>
    /// Replaces a queue entry with a new skill/target/stop (the panel's edit mode), in the same place.
    /// Same target: keeps the slayer log, and progress too when the stop type is unchanged; a running
    /// entry keeps running with the new stop. Another target: a running entry is stopped and the queue
    /// starts the new one in its place.
    /// </summary>
    public string ReplaceEntry(QueueEntry old, ActionComponent component, object target, StopChoice stop)
    {
        lock (Sync)
        {
            if (_game == null) return "No save loaded.";
            int index = _entries.IndexOf(old);
            if (index < 0) return "That entry is no longer in the queue.";
            var adapter = Adapters.For(component);
            if (adapter == null) return $"{component.Entity.DisplayName.Text} isn't supported by the queue yet.";
            var entry = CreateEntry(component, adapter, target, stop);
            bool sameTarget = entry.EntityId == old.EntityId && entry.ComponentId == old.ComponentId && entry.TargetKey == old.TargetKey;
            bool sameStop = sameTarget && entry.Kind == old.Kind && entry.OptionType == old.OptionType && entry.ItemId == old.ItemId;
            if (sameTarget) entry.SlayerLog = old.SlayerLog;
            if (sameStop) entry.Carried = old.SnapshotProgress() ?? old.Carried; // e.g. 616 of 4,800 made so far

            bool isCurrent = index == CurrentIndex;
            bool wasRunning = Running && isCurrent && old.IsRunning;
            old.EndRun();
            _entries[index] = entry;
            if (isCurrent && Running)
            {
                if (sameTarget && wasRunning)
                {
                    // Same action: it carries on, now counted against the new stop.
                    if (entry.BeginRun() is { } error)
                    {
                        entry.LastError = error;
                        entry.Component!.TryStop(force: true); // the next tick moves on
                    }
                    else entry.Carried = null;
                }
                else
                {
                    if (wasRunning) old.Component!.TryStop(force: true);
                    // No current entry; the next tick begins with the edited entry, in its place.
                    CurrentIndex = -1;
                    _startAt = index;
                }
            }
            Changed();
            return $"Updated {index + 1}. {entry.Label}";
        }
    }

    private QueueEntry CreateEntry(ActionComponent component, IActionAdapter adapter, object target, StopChoice stop)
    {
        var entry = new QueueEntry
        {
            EntityId = component.Entity.Id,
            ComponentId = component.Id,
            TargetKey = adapter.GetKey(target),
            Label = BuildLabel(component, adapter, target),
            Kind = stop.Kind,
            Amount = stop.Amount,
            OptionType = stop.OptionType,
            ItemId = stop.ItemId,
            StopLabel = stop.Label,
            Slayer = target is CombatTarget { Kind: CombatKind.Slayer } && stop.Slayer is { IsEmpty: false } rules ? rules.Copy() : null,
            TaskIds = stop.Kind == StopKind.MasteryChosen && stop.TaskIds is { } ids ? new List<string>(ids) : null,
        };
        Resolve(entry);
        return entry;
    }

    /// <summary>
    /// How long <paramref name="target"/> would take with this stop if started now (not added to the
    /// queue). Used to show estimates in the stop-condition picker. Main thread only.
    /// </summary>
    /// <summary>The recipe's mastery tasks with progress and estimates, for the picker (not queued). Main thread only.</summary>
    public List<TaskLine> PreviewTasks(ActionComponent component, object target, StopKind kind)
    {
        lock (Sync)
        {
            if (_game == null || Adapters.For(component) is not { } adapter) return new();
            var entry = CreateEntry(component, adapter, target, new StopChoice(kind, 0, null, null, null));
            return entry.IsResolved ? Estimator.TaskBreakdown(entry, isCurrent: false) : new();
        }
    }

    public Eta? PreviewEta(ActionComponent component, object target, StopChoice stop)
    {
        lock (Sync)
        {
            if (_game == null || Adapters.For(component) is not { } adapter) return null;
            var entry = CreateEntry(component, adapter, target, stop);
            return entry.IsResolved ? Estimator.For(entry, isCurrent: false) : null;
        }
    }

    /// <summary>Action components in the loaded save that the queue can drive, sorted by skill name.</summary>
    public List<ActionComponent> SupportedComponents()
    {
        lock (Sync)
        {
            if (_game == null) return new();
            return _game.Entities.GetAllObjects()
                .SelectMany(e => e.Components.Values).OfType<ActionComponent>()
                .Where(c => Adapters.For(c) != null)
                .OrderBy(c => c.Entity.DisplayName.Text, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
    }

    public void Start()
    {
        lock (Sync)
        {
            if (_game == null || _entries.Count == 0) return;
            Running = true;
            _resumePending = false;
            Status = "Starting…";
            // If the current entry is already being performed (e.g. the player started it), keep it
            // and restart its stop-condition tracking.
            if (Current is { IsRunning: true } keep && keep.BeginRun() == null)
            {
                keep.Carried = null; // now part of the live run
                Status = $"Running {CurrentIndex + 1}/{_entries.Count}: {keep.Label}";
            }
            else
            {
                // Carry on from the entry the queue was on when it paused (it is re-checked, so an
                // entry whose goal was already reached is skipped); a fresh or finished queue starts at the top.
                int resumeAt = _startAt >= 0 ? _startAt : CurrentIndex >= 0 ? CurrentIndex : 0;
                Current?.EndRun();
                CurrentIndex = -1;
                _startAt = resumeAt;
            }
            Touch();
        }
    }

    public void Pause(string reason = "Paused.")
    {
        lock (Sync)
        {
            Running = false;
            _resumePending = false;
            KeepOrPassCurrent();
            StopCurrentAction(); // progress was kept above
            Current?.EndRun();
            Status = reason;
            // Kept progress reaches the queue file with the next game save (like the run snapshot),
            // so it never gets ahead of the game's own save.
            Touch();
        }
    }

    /// <summary>Stops the current entry; the next tick moves on to the following one.</summary>
    public void Skip()
    {
        lock (Sync)
        {
            if (!Running || Current is not { } e) return;
            if (e.IsRunning) e.Component!.TryStop(force: true);
            Touch();
        }
    }

    public void Remove(int index)
    {
        lock (Sync)
        {
            if (index < 0 || index >= _entries.Count) return;
            var removed = _entries[index];
            removed.EndRun();
            var wasCurrent = index == CurrentIndex;
            _entries.RemoveAt(index);
            if (index < CurrentIndex) CurrentIndex--;
            if (_startAt > index) _startAt--;
            if (wasCurrent)
            {
                if (Running && removed.IsRunning)
                    removed.Component!.TryStop(force: true);
                // No current entry; the next tick (or Start) begins with whatever took its place.
                CurrentIndex = -1;
                _startAt = index;
            }
            if (_entries.Count == 0) { Running = false; CurrentIndex = -1; _startAt = -1; Status = "Queue is empty."; }
            Changed();
        }
    }

    public void Move(int index, int delta)
    {
        lock (Sync)
        {
            int to = index + delta;
            if (index < 0 || index >= _entries.Count || to < 0 || to >= _entries.Count) return;
            (_entries[index], _entries[to]) = (_entries[to], _entries[index]);
            if (CurrentIndex == index) CurrentIndex = to;
            else if (CurrentIndex == to) CurrentIndex = index;
            if (_startAt == index) _startAt = to;
            else if (_startAt == to) _startAt = index;
            Changed();
        }
    }

    public void Clear()
    {
        lock (Sync)
        {
            if (Running) StopCurrentAction();
            foreach (var e in _entries) e.EndRun();
            _entries.Clear();
            CurrentIndex = -1; _startAt = -1;
            Running = false;
            _lastRun = null; _resumePending = false; // the old queue's run must not resume into a new one
            Status = "Queue cleared.";
            Changed();
        }
    }

    // ------------------------------------------------------------------ saved queues

    private QueueEntry FromSaved(SavedEntry s)
    {
        var entry = new QueueEntry
        {
            EntityId = s.EntityId, ComponentId = s.ComponentId, TargetKey = s.TargetKey,
            Label = s.Label, Kind = s.Kind, Amount = s.Amount,
            OptionType = s.OptionType, ItemId = s.ItemId, StopLabel = s.StopLabel,
            Carried = s.Progress, Slayer = s.Slayer, SlayerLog = s.SlayerLog, TaskIds = s.TaskIds,
        };
        Resolve(entry);
        return entry;
    }

    // ------------------------------------------------------------------ draft (saved queue being built)

    /// <summary>Starts an empty draft (replacing any open one).</summary>
    public string NewDraft(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return "Type a name for the new saved queue first.";
        lock (Sync)
        {
            if (_game == null) return "No save loaded.";
            _draft = new List<QueueEntry>();
            DraftName = name;
            DraftLoop = false;
            Changed();
            return $"Building \"{name}\": add entries with the picker, then press Save. The running queue isn't affected.";
        }
    }

    public string DraftAdd(ActionComponent component, object target, StopChoice stop, bool atStart)
    {
        lock (Sync)
        {
            if (_game == null || _draft == null) return "No saved queue is being built.";
            var adapter = Adapters.For(component);
            if (adapter == null) return $"{component.Entity.DisplayName.Text} isn't supported by the queue yet.";
            var entry = CreateEntry(component, adapter, target, stop);
            if (atStart) _draft.Insert(0, entry); else _draft.Add(entry);
            Changed();
            return $"Added to \"{DraftName}\": {entry.Label}";
        }
    }

    public void DraftRemove(int index)
    {
        lock (Sync)
        {
            if (_draft == null || index < 0 || index >= _draft.Count) return;
            _draft.RemoveAt(index);
            Changed();
        }
    }

    public void DraftMove(int index, int delta)
    {
        lock (Sync)
        {
            int to = index + delta;
            if (_draft == null || index < 0 || index >= _draft.Count || to < 0 || to >= _draft.Count) return;
            (_draft[index], _draft[to]) = (_draft[to], _draft[index]);
            Changed();
        }
    }

    public string DraftReplace(QueueEntry old, ActionComponent component, object target, StopChoice stop)
    {
        lock (Sync)
        {
            if (_game == null || _draft == null) return "No saved queue is being built.";
            int index = _draft.IndexOf(old);
            if (index < 0) return "That entry is no longer in the queue.";
            var adapter = Adapters.For(component);
            if (adapter == null) return $"{component.Entity.DisplayName.Text} isn't supported by the queue yet.";
            var entry = CreateEntry(component, adapter, target, stop);
            _draft[index] = entry;
            Changed();
            return $"Updated {index + 1}. {entry.Label}";
        }
    }

    public void DraftClear()
    {
        lock (Sync)
        {
            if (_draft == null) return;
            _draft.Clear();
            Changed();
        }
    }

    public void SetDraftLoop(bool on)
    {
        lock (Sync)
        {
            if (_draft == null || DraftLoop == on) return;
            DraftLoop = on;
            Changed();
        }
    }

    /// <summary>Saves the draft as a saved queue (it stays open for more changes).</summary>
    public string SaveDraft(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return "Type a name for the saved queue first.";
        NamedQueue queue;
        lock (Sync)
        {
            if (_draft == null) return "No saved queue is being built.";
            if (_draft.Count == 0) return "Add some entries first.";
            var entries = _draft.Select(e =>
            {
                var saved = e.ToSaved();
                saved.Progress = null;
                saved.SlayerLog = null;
                return saved;
            }).ToList();
            queue = new NamedQueue { Name = name, Loop = DraftLoop, SavedAtUtc = DateTime.UtcNow, Entries = entries };
            if (DraftName != name) { DraftName = name; Changed(); }
        }
        if (SavedQueues.Put(queue) is not { } replaced) return "Couldn't write the saved queues file (see log).";
        return $"{(replaced ? "Updated" : "Saved")} \"{name}\" ({queue.Entries.Count} entries).";
    }

    /// <summary>Discards the draft (what was saved stays saved).</summary>
    public void CloseDraft()
    {
        lock (Sync)
        {
            if (_draft == null) return;
            _draft = null;
            Changed();
        }
    }

    /// <summary>Saves the current queue under a name for later (replacing one with the same name).</summary>
    public string SaveQueueAs(string name)
    {
        name = name.Trim();
        if (name.Length == 0) return "Type a name for the saved queue first.";
        NamedQueue queue;
        lock (Sync)
        {
            // From the current entry on: entries already done this pass are left out. A looping queue
            // has no "done" entries, so it keeps the whole cycle, starting at the current entry.
            int from = Math.Clamp(NextIndex, 0, _entries.Count);
            int total = Loop ? _entries.Count : _entries.Count - from;
            if (total == 0) return "Nothing left in the queue to save.";
            var entries = new List<SavedEntry>();
            for (int k = 0; k < total; k++)
            {
                int i = (from + k) % _entries.Count;
                var saved = _entries[i].ToSaved();
                // The running entry's progress so far (616/4,800 ...), so it carries on when loaded.
                if (Running && i == CurrentIndex && _entries[i].SnapshotProgress() is { } live) saved.Progress = live;
                saved.SlayerLog = null; // a loaded saved queue starts a fresh slayer log
                entries.Add(saved);
            }
            queue = new NamedQueue { Name = name, Loop = Loop, SavedAtUtc = DateTime.UtcNow, Entries = entries };
        }
        if (SavedQueues.Put(queue) is not { } replaced) return "Couldn't write the saved queues file (see log).";
        return $"{(replaced ? "Updated" : "Saved")} \"{name}\" ({queue.Entries.Count} entries).";
    }

    /// <summary>Loads a saved queue: replaces the current one (stopping it), or adds to the end.</summary>
    public string LoadSavedQueue(string name, bool append)
    {
        if (SavedQueues.Get(name) is not { } queue) return $"No saved queue called \"{name}\".";
        lock (Sync)
        {
            if (_game == null) return "No save loaded.";
            if (!append)
            {
                if (Running) StopCurrentAction();
                foreach (var e in _entries) e.EndRun();
                _entries.Clear();
                CurrentIndex = -1; _startAt = -1;
                Running = false;
                _lastRun = null; _resumePending = false;
                Loop = queue.Loop;
            }
            int unavailable = 0;
            foreach (var saved in queue.Entries)
            {
                var entry = FromSaved(saved);
                if (!entry.IsResolved) unavailable++;
                _entries.Add(entry);
            }
            Status = append ? $"Added \"{queue.Name}\" to the queue." : $"Loaded \"{queue.Name}\". Press Start to run it.";
            Changed();
            string note = unavailable > 0 ? $" {unavailable} couldn't be found in this save and will be skipped." : "";
            return (append ? $"Added {queue.Entries.Count} entries from \"{queue.Name}\"." : $"Loaded \"{queue.Name}\" ({queue.Entries.Count} entries).") + note;
        }
    }

    public string DeleteSavedQueue(string name) => SavedQueues.Delete(name) switch
    {
        true => $"Deleted \"{name}\".",
        false => $"No saved queue called \"{name}\".",
        null => "Couldn't write the saved queues file (see log).",
    };

    /// <summary>Stopping the queue stops what it was doing in the game too (not an action the player started).</summary>
    private void StopCurrentAction()
    {
        try { if (Current is { IsRunning: true } running) running.Component!.TryStop(force: true); }
        catch (Exception e) { ModEntry.LogError($"Couldn't stop {Current?.Label}: {e.Message}"); }
    }

    /// <summary>
    /// On pause: keep the current entry's progress, or, if it has just met its stop condition (the
    /// queue hadn't moved on yet), make Start carry on from the next entry instead of redoing it.
    /// </summary>
    private void KeepOrPassCurrent()
    {
        if (Current is not { } c) return;
        bool finished;
        try { finished = c.IsConditionMet(); } catch (Exception) { finished = false; }
        if (!finished) { c.KeepProgress(); return; }
        c.Carried = null;
        _startAt = CurrentIndex + 1 < _entries.Count ? CurrentIndex + 1 : Loop ? 0 : _entries.Count;
    }

    public void SetLoop(bool loop)
    {
        lock (Sync)
        {
            Loop = loop;
            Changed();
        }
    }

    // ------------------------------------------------------------------ self-test isolation

    private (List<QueueEntry> entries, bool loop, string? path)? _stash;

    /// <summary>Sets the real queue aside (unsaved) so the self-test can use a scratch queue.</summary>
    internal void BeginIsolatedSession()
    {
        lock (Sync)
        {
            FlushSave();
            Current?.EndRun();
            _stash = (new List<QueueEntry>(_entries), Loop, _savePath);
            _draftStash = (_draft, DraftName, DraftLoop);
            _draft = null;
            _savePath = null;
            _entries.Clear();
            Loop = false;
            CurrentIndex = -1; _startAt = -1;
            Running = false;
            Touch();
        }
    }

    internal void EndIsolatedSession()
    {
        lock (Sync)
        {
            if (_stash is not { } s) return;
            foreach (var e in _entries) e.EndRun();
            _entries.Clear();
            _entries.AddRange(s.entries);
            Loop = s.loop;
            _savePath = s.path;
            _stash = null;
            if (_draftStash is { } d) { _draft = d.entries; DraftName = d.name; DraftLoop = d.loop; _draftStash = null; }
            _saveRequested = false;
            CurrentIndex = -1; _startAt = -1;
            Running = false;
            Status = "Ready.";
            Touch();
        }
    }

    // ------------------------------------------------------------------ game tick (main or offline thread)

    internal void Tick()
    {
        System.Threading.Interlocked.Increment(ref TicksSeen);
        lock (Sync)
        {
            if (_game == null) return;
            AdvanceClock(_game);
            if (!Running) return;

            if (_resumePending) SettleResume();

            if (_diedFighting is { } died)
            {
                // The game stopped combat on death; don't walk into the next entry (maybe another fight).
                _diedFighting = null;
                KeepOrPassCurrent();
                Current?.EndRun();
                Running = false;
                Status = $"Paused: you died ({died}).";
                Touch();
                return;
            }

            var current = Current;
            if (current is { IsResolved: true } && current.Component!.IsStarted)
            {
                try
                {
                    // Slayer: a new task may need a reroll or an extension before Maintain goes to fight it.
                    if (current.Target is CombatTarget { Kind: CombatKind.Slayer } slayer && current.IsRunning
                        && CombatAdapter.ApplySlayerRules(slayer, current.Slayer, current.SlayerLog ??= new SlayerLog(), () => _saveRequested = true) is { } refused)
                    {
                        current.LastError = refused;
                        current.Component.TryStop(force: true); // the queue moves on
                    }
                    current.Adapter!.Maintain(current.Component, current.Target!);
                }
                catch (Exception e) { ModEntry.LogError($"Keeping {current.Label} going failed: {e.Message}"); }
            }
            if (current != null && current.IsRunning)
            {
                current.ElapsedMs += Constants.TickInterval;
                if (current.IsConditionMet())
                {
                    // Stop it; the next tick sees it idle and advances.
                    current.Component!.TryStop(force: true);
                }
                Touch(throttled: true);
                return;
            }

            if (current != null && _game.ActionManager.HasActiveAction)
            {
                // The player started something else by hand: step aside (keeping the entry's progress).
                KeepOrPassCurrent();
                Running = false;
                Status = "Paused: another action was started manually.";
                Touch();
                return;
            }

            // Either nothing has started yet, or the current entry ended (condition met, out of
            // materials, stopped by the player...). Move on.
            StartFrom(_startAt >= 0 ? _startAt : CurrentIndex + 1);
        }
    }

    /// <summary>
    /// Game time (UTC) for log entries. Online it is the real clock. While the game replays offline
    /// time (hours in seconds), it moves one tick per simulated tick from where the game left off.
    /// </summary>
    private DateTime _gameClock = DateTime.UtcNow;

    private void AdvanceClock(Game game)
    {
        var now = DateTime.UtcNow;
        bool offline;
        try { offline = game.Flags.IsOffline; } catch (Exception) { offline = false; }
        _gameClock = offline ? _gameClock.AddMilliseconds(Constants.TickInterval) : now;
        if (_gameClock > now) _gameClock = now;
    }

    private void StartFrom(int index)
    {
        _startAt = -1;
        Current?.EndRun();
        int count = _entries.Count;
        if (count == 0) { Finish("Queue is empty."); return; }

        for (int attempt = 0; attempt < count; attempt++)
        {
            int i = index + attempt;
            if (i >= count)
            {
                if (!Loop) break;
                i %= count;
            }

            var entry = _entries[i];
            if (TryStartEntry(entry))
            {
                CurrentIndex = i;
                Status = $"Running {i + 1}/{count}: {entry.Label}";
                Touch();
                return;
            }
        }

        Finish(Loop ? "Paused: no entry in the queue can be started right now." : "Queue finished.");
    }

    private void Finish(string status)
    {
        Current?.EndRun();
        Running = false;
        CurrentIndex = -1; _startAt = -1;
        Status = status;
        Touch();
    }

    private bool TryStartEntry(QueueEntry entry)
    {
        entry.LastError = null;
        if (!entry.IsResolved && !Resolve(entry))
        {
            entry.LastError = "not available in this save";
            return false;
        }
        string? notStartable;
        try { notStartable = entry.BeginRun(); }
        catch (Exception e)
        {
            ModEntry.LogError($"Stop condition for {entry.Label} failed: {e}");
            notStartable = "stop condition error";
        }
        if (notStartable != null)
        {
            entry.EndRun();
            entry.LastError = notStartable;
            return false;
        }

        var component = entry.Component!;
        try
        {
            // Slayer: get a task the rules allow (rerolling "don't fight" monsters) before going to fight it.
            if (entry.Target is CombatTarget { Kind: CombatKind.Slayer } slayer
                && CombatAdapter.ApplySlayerRules(slayer, entry.Slayer, entry.SlayerLog ??= new SlayerLog(), () => _saveRequested = true) is { } refused)
            {
                entry.EndRun();
                entry.LastError = refused;
                return false;
            }
            if (!entry.IsRunning)
                entry.Adapter!.Start(component, entry.Target!);
        }
        catch (Exception e)
        {
            entry.EndRun();
            entry.LastError = "error starting";
            ModEntry.LogError($"Failed to start {entry.Label}: {e}");
            return false;
        }

        if (entry.IsRunning) { entry.Carried = null; return true; }

        // Some start methods silently fall back to a previously selected recipe when the requested
        // one's requirements aren't met; never leave the wrong thing running.
        if (component.IsStarted) component.TryStop(force: true);
        entry.EndRun();
        entry.LastError = "couldn't start (requirements or materials?)";
        return false;
    }

    private void ActionPerformedHandler(object? sender, ActionPerformedEventArgs e)
    {
        if (e.IsSubAction) return;
        System.Threading.Interlocked.Increment(ref ActionEventsSeen);
        lock (Sync)
        {
            if (Running && Current is { } cur && ReferenceEquals(sender, cur.Component))
            {
                cur.ActionsDone++;
                cur.ElapsedAtLastAction = cur.ElapsedMs;
            }
        }
    }

    // ------------------------------------------------------------------ combat counting

    private void SubscribeCombat(Game game)
    {
        try
        {
            var all = game.Entities.GetAllObjects().ToList();
            _combat = all.OfType<GamesByMalcs.Melvor2.Entities.Combat.CombatEntity>().FirstOrDefault();
            _slayer = all.OfType<GamesByMalcs.Melvor2.Entities.Slayer.SlayerEntity>().FirstOrDefault()?.Tasks;
            if (_combat != null)
            {
                _combat.Enemy.Killed += EnemyKilledHandler;
                _combat.Areas.DungeonCompleted += DungeonCompletedHandler;
                _combat.Action.PlayerDied += PlayerDiedHandler;
            }
            if (_slayer != null) _slayer.TaskCompleted += SlayerTaskCompletedHandler;
        }
        catch (Exception e) { ModEntry.LogError($"Couldn't hook combat events; combat counts won't work: {e.Message}"); }
    }

    private void UnsubscribeCombat()
    {
        if (_combat != null)
        {
            _combat.Enemy.Killed -= EnemyKilledHandler;
            _combat.Areas.DungeonCompleted -= DungeonCompletedHandler;
            _combat.Action.PlayerDied -= PlayerDiedHandler;
            _combat = null;
        }
        if (_slayer != null) { _slayer.TaskCompleted -= SlayerTaskCompletedHandler; _slayer = null; }
        _diedFighting = null;
    }

    /// <summary>Counts one for the running combat entry when <paramref name="matches"/> says the event is its own.</summary>
    private void CountCombat(Func<CombatTarget, bool> matches)
    {
        lock (Sync)
        {
            if (Running && Current is { Target: CombatTarget t } cur && matches(t))
            {
                cur.ActionsDone++;
                cur.ElapsedAtLastAction = cur.ElapsedMs;
                Touch(throttled: true);
            }
        }
    }

    private void EnemyKilledHandler(object? sender, GamesByMalcs.Melvor2.Components.Characters.EnemyKilledEventArgs e)
        => CountCombat(t => t.Kind == CombatKind.Monster && ReferenceEquals(t.Enemy, e.Enemy));

    private void DungeonCompletedHandler(object? sender, GamesByMalcs.Melvor2.Components.CombatAreas.DungeonEventArgs e)
        => CountCombat(t => t.Kind == CombatKind.Dungeon && ReferenceEquals(t.Dungeon, e.Dungeon));

    private void SlayerTaskCompletedHandler(object? sender, GamesByMalcs.Melvor2.Components.SlayerTasks.TaskCompletedEventArgs e)
        => CountCombat(t => t.Kind == CombatKind.Slayer && ReferenceEquals(t.Master!.Data, e.Master));

    private void PlayerDiedHandler(object? sender, GamesByMalcs.Melvor2.Entities.Combat.PlayerDiedEventArgs e)
    {
        lock (Sync)
        {
            if (Running && Current is { Target: CombatTarget } cur) _diedFighting = cur.Label;
        }
    }

    // ------------------------------------------------------------------ save / resume

    /// <summary>
    /// The game just wrote its save. Snapshot the queue's progress now so that, when this save is
    /// loaded again (with offline progress), the queue picks up exactly where the game does.
    /// </summary>
    private void GameSavedHandler(object? sender, EventArgs e)
    {
        try
        {
            lock (Sync)
            {
                if (_game == null || _stash != null) return;
                _lastRun = Running && Current is { } c
                    ? new SavedRun
                    {
                        CurrentIndex = CurrentIndex,
                        EntityId = c.EntityId, ComponentId = c.ComponentId, TargetKey = c.TargetKey,
                        ActionsDone = c.ActionsDone, ElapsedMs = c.ElapsedMs, GoalProgress = c.GoalProgress,
                        SavedAtUtc = DateTime.UtcNow,
                    }
                    : null;
                _saveRequested = true;
            }
            FlushSave();
        }
        catch (Exception ex) { ModEntry.LogError($"Saving queue progress failed: {ex}"); }
    }

    /// <summary>Restores a running queue saved with the game save that was just loaded.</summary>
    private void TryResume(Game game, SavedRun run)
    {
        // Only trust a snapshot taken with this very save (not an older backup / cloud save).
        double drift = Math.Abs((game.LoadedSaveTimestamp.ToUniversalTime() - run.SavedAtUtc).TotalSeconds);
        if (drift > 120)
        {
            ModEntry.Log($"Not resuming the queue: its snapshot is {drift:0}s away from the loaded save.");
            return;
        }

        int index = run.CurrentIndex >= 0 && run.CurrentIndex < _entries.Count && _entries[run.CurrentIndex].Matches(run)
            ? run.CurrentIndex
            : _entries.FindIndex(e => e.Matches(run));
        if (index < 0) return;
        var entry = _entries[index];
        if (!entry.IsResolved && !Resolve(entry)) return;

        string? error;
        try { error = entry.BeginRun(); }
        catch (Exception e) { ModEntry.LogError($"Resuming {entry.Label} failed: {e}"); error = "stop condition error"; }
        if (error == null) { entry.RestoreProgress(run); entry.Carried = null; }
        else entry.EndRun();

        CurrentIndex = index;
        Running = true;
        _resumePending = true;
        _resumeFailed = error != null;
        _lastRun = run;
        Status = $"Resumed {index + 1}/{_entries.Count}: {entry.Label}";
        ModEntry.Log($"Resumed queue at entry {index + 1} ({entry.Label}){(error != null ? $"; it is already done ({error})" : "")}.");
    }

    /// <summary>First tick after a resume: make sure the restored entry is really the one running.</summary>
    private void SettleResume()
    {
        _resumePending = false;
        if (Current is not { } cur || _game == null) return;
        if (_resumeFailed)
        {
            // Its stop condition was already reached: stop it so the queue moves on.
            if (cur.IsRunning) cur.Component!.TryStop(force: true);
            return;
        }
        if (cur.IsRunning || _game.ActionManager.HasActiveAction) return;
        // The game didn't bring the action back by itself: start it again, keeping its progress.
        try
        {
            cur.Adapter!.Start(cur.Component!, cur.Target!);
            if (!cur.IsRunning && cur.Component!.IsStarted) cur.Component.TryStop(force: true);
        }
        catch (Exception e) { ModEntry.LogError($"Restarting {cur.Label} after load failed: {e}"); }
    }

    // ------------------------------------------------------------------ helpers

    private bool Resolve(QueueEntry entry)
    {
        if (_game == null) return false;
        if (!_game.Entities.TryGetObjectById(entry.EntityId, out var entity)) return false;
        var component = entity.Components.Values.OfType<ActionComponent>().FirstOrDefault(c => c.Id == entry.ComponentId);
        if (component == null) return false;
        var adapter = Adapters.For(component);
        var target = adapter?.FindTarget(component, entry.TargetKey);
        if (adapter == null || target == null) return false;

        entry.Component = component;
        entry.Adapter = adapter;
        entry.Target = target;
        return true;
    }

    /// <summary>Main thread only (touches localisation and textures).</summary>
    public void RefreshPresentation(QueueEntry entry)
    {
        if (!entry.IsResolved) return;
        entry.Label = BuildLabel(entry.Component!, entry.Adapter!, entry.Target!);
        entry.Icon = entry.Adapter!.Describe(entry.Target!)?.Icon ?? entry.Component!.Entity.Icon;
    }

    private static string BuildLabel(ActionComponent component, IActionAdapter adapter, object target)
    {
        string skill = component.Entity.DisplayName.Text;
        string what = adapter.Name(target);
        return $"{skill}: {what}";
    }

    private void Changed()
    {
        _saveRequested = true;
        Touch();
    }

    private long _lastThrottledTouch;

    private void Touch(bool throttled = false)
    {
        if (throttled)
        {
            long now = System.Environment.TickCount64;
            if (now - _lastThrottledTouch < 250) return;
            _lastThrottledTouch = now;
        }
        Revision++;
    }

    // ------------------------------------------------------------------ persistence

    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };

    private static string BuildSavePath(Game game)
    {
        string name = string.IsNullOrWhiteSpace(game.CharacterName) ? "default" : game.CharacterName;
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return Path.Combine(ModEntry.DataDirectory, $"queue_{name}.json");
    }

    /// <summary>One line in slayer_&lt;character&gt;.log, next to the queue file (none in the self-test's scratch queue).</summary>
    private void AppendSlayerLog(DateTime utc, string text)
    {
        if (_savePath is not { } path) return;
        string file = Path.Combine(Path.GetDirectoryName(path)!, "slayer_" + Path.GetFileNameWithoutExtension(path)["queue_".Length..] + ".log");
        File.AppendAllText(file, $"{utc.ToLocalTime():yyyy-MM-dd HH:mm:ss}  {text}{System.Environment.NewLine}");
    }

    private SavedRun? LoadFromDisk()
    {
        _entries.Clear();
        CurrentIndex = -1; _startAt = -1;
        Running = false;
        Loop = false; // per character; never inherit the previous character's setting
        _lastRun = null;
        _resumePending = false;
        _draft = null;
        if (_savePath == null || !File.Exists(_savePath)) return null;
        try
        {
            var saved = JsonSerializer.Deserialize<SavedQueue>(File.ReadAllText(_savePath));
            if (saved == null) return null;
            Loop = saved.Loop;
            foreach (var s in saved.Entries) _entries.Add(FromSaved(s));
            if (saved.Draft is { } draft)
            {
                _draft = draft.Entries.Select(FromSaved).ToList();
                DraftName = draft.Name;
                DraftLoop = draft.Loop;
            }
            return saved.Run;
        }
        catch (Exception e)
        {
            // Keep the unreadable file for the player instead of overwriting it with an empty queue.
            string kept = $"{_savePath}.unreadable-{DateTime.Now:yyyyMMdd-HHmmss}";
            try { File.Move(_savePath, kept); } catch (Exception moveError) { kept = $"(couldn't move it: {moveError.Message})"; }
            ModEntry.LogError($"Could not read {_savePath}: {e.Message}. Kept it as {kept}; starting with an empty queue.");
            _entries.Clear();
            Loop = false;
            return null;
        }
    }

    /// <summary>Called from the UI loop and after game saves; writes the file if something changed.</summary>
    public void FlushSave()
    {
        if (!_saveRequested) return;
        // Snapshot and write under the same lock, so two callers (UI frame, game save) can never
        // write an older snapshot over a newer one. The file is tiny, so holding it is cheap.
        lock (Sync)
        {
            string? path = _savePath;
            if (path == null || !_saveRequested) return;
            _saveRequested = false;
            try
            {
                // Progress is only ever written as of the last game save, so it matches the game's state on load.
                string json = JsonSerializer.Serialize(new SavedQueue
                {
                    Loop = Loop, Entries = _entries.Select(e => e.ToSaved()).ToList(), Run = _lastRun,
                    Draft = _draft == null ? null : new NamedQueue { Name = DraftName, Loop = DraftLoop, Entries = _draft.Select(e => e.ToSaved()).ToList() },
                }, s_json);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // Write a temp file and swap it in: a crash mid-write can't leave a truncated queue file.
                string temp = path + ".tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception e)
            {
                ModEntry.LogError($"Could not write {path}: {e.Message}");
            }
        }
    }
}

/// <summary>Fake game entity whose only job is to receive Tick() from the game loop.</summary>
internal sealed class QueueTicker(QueueManager manager) : ITickingEntity
{
    private static readonly LocalizedString s_name = new("Action Queue");

    public void Tick()
    {
        try { manager.Tick(); }
        catch (Exception e) { ModEntry.LogError($"Tick failed: {e}"); manager.Pause("Paused after an error (see log)."); }
    }

    public LocalizedString DisplayName => s_name;
    public string IconPath => "";
    public Texture2D Icon => null!;
    public Texture2D Background => null!;
    public bool RequiresAttention => false;
    public event EventHandler<ValueChangedEventArgs<bool>>? RequiresAttentionChanged { add { } remove { } }
    public GamesByMalcs.Melvor2.Entities.Views.BaseActiveEntityView? GetActiveView() => null;
    public void SelectCurrentAction() { }
    public string Id => "actionqueue:Ticker";
    public DataNamespace Namespace => null!;
    public string LocalId => "Ticker";
}
