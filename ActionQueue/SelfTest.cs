using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using GamesByMalcs.Melvor2.Components.Actions;
using Godot;

namespace ActionQueue;

/// <summary>
/// Diagnostics that run inside the game when "Mods/ActionQueue/selftest" exists.
/// The file's content picks the level:
///   (empty)  static checks only: never starts or stops anything.
///   "live"   also runs a temporary queue on the action currently being performed
///            (1 action, then 3 seconds), then restarts that action. The real queue is set aside
///            and nothing is saved while this runs.
/// The report goes to Mods/ActionQueue/selftest_result.txt (and the log), plus a screenshot
/// selftest_panel.png with the queue panel open.
/// </summary>
internal sealed class SelfTest
{
    private enum Phase { WaitForSave, Static, WaitTicks, Screenshot, LiveSetup, LiveRunning, Done }

    private readonly QueueManager _m;
    private readonly QueueUi _ui;
    private readonly string _dir;
    private readonly bool _live;
    private readonly StringBuilder _report = new();
    private int _pass, _fail, _warn;
    private Phase _phase = Phase.WaitForSave;
    private ulong _phaseStart;
    private long _ticksAtStart;
    private ActionComponent? _liveComponent;
    private object? _liveTarget;
    private IActionAdapter? _liveAdapter;
    private bool _panelWasOpen;

    public static SelfTest? TryCreate(QueueManager m, QueueUi ui)
    {
        var dir = Path.GetDirectoryName(typeof(SelfTest).Assembly.Location) ?? "";
        var flag = Path.Combine(dir, "selftest");
        if (!File.Exists(flag)) return null;
        bool live = File.ReadAllText(flag).Trim().Equals("live", StringComparison.OrdinalIgnoreCase);
        return new SelfTest(m, ui, dir, live);
    }

    private SelfTest(QueueManager m, QueueUi ui, string dir, bool live)
    {
        _m = m; _ui = ui; _dir = dir; _live = live;
        Line($"Action Queue self-test v{ModEntry.Version}, live={live}, {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
    }

    public bool Finished => _phase == Phase.Done;

    private void Line(string s) { _report.AppendLine(s); ModEntry.Log("[selftest] " + s); }
    private void Check(bool ok, string what) { if (ok) _pass++; else _fail++; Line((ok ? "PASS " : "FAIL ") + what); }
    private void Warn(string what) { _warn++; Line("WARN " + what); }

    private void Enter(Phase p) { _phase = p; _phaseStart = Time.GetTicksMsec(); }
    private ulong Elapsed => Time.GetTicksMsec() - _phaseStart;

    public void Update()
    {
        try { Step(); }
        catch (Exception e)
        {
            Check(false, $"self-test crashed: {e}");
            Finish();
        }
    }

    private void Step()
    {
        switch (_phase)
        {
            case Phase.WaitForSave:
                if (_m.IsBound) { Line("Save loaded and queue bound."); Enter(Phase.Static); }
                break;

            case Phase.Static:
                StaticChecks();
                _ticksAtStart = _m.TicksSeen;
                Enter(Phase.WaitTicks);
                break;

            case Phase.WaitTicks:
                if (Elapsed < 5000) break;
                long ticks = _m.TicksSeen - _ticksAtStart;
                Check(ticks > 0, $"game ticks reach the queue ({ticks} ticks in {Elapsed / 1000.0:0.0}s)");
                if (_m.BoundGame!.ActionManager.HasActiveAction)
                    Check(_m.ActionEventsSeen > 0, $"ActionPerformed events counted ({_m.ActionEventsSeen} so far)");
                else
                    Warn("no action running, so action counting can't be observed");
                _panelWasOpen = _ui.PanelOpen;
                _ui.SetPanelOpen(true, persist: false);
                Enter(Phase.Screenshot);
                break;

            case Phase.Screenshot:
                if (Elapsed < 1000) break; // let the panel lay out and draw
                TakeScreenshot("selftest_panel.png");
                CheckUiGeometry();
                if (_live) Enter(Phase.LiveSetup);
                else Finish();
                break;

            case Phase.LiveSetup:
                LiveSetup();
                break;

            case Phase.LiveRunning:
                LiveRunning();
                break;
        }
    }

    // ------------------------------------------------------------------ static checks

    private void StaticChecks()
    {
        var game = _m.BoundGame!;
        var field = typeof(GamesByMalcs.Melvor2.Game).GetField("<TickingEntities>k__BackingField",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var list = field?.GetValue(game) as System.Collections.IEnumerable;
        Check(list != null && list.OfType<QueueTicker>().Count() == 1, "queue ticker installed exactly once in Game.TickingEntities");
        Check(_m.IsCountingActions, "subscribed to EventBus.ActionPerformed");

        var components = game.Entities.GetAllObjects().SelectMany(e => e.Components.Values).OfType<ActionComponent>().ToList();
        Line($"{components.Count} action components in this save:");
        foreach (var c in components)
        {
            var adapter = Adapters.For(c);
            string name = $"{c.Entity.DisplayName.Text} ({c.GetType().Name})";
            if (adapter == null) { Line($"  -    {name}: not supported"); continue; }

            int total = 0, ok = 0, described = 0;
            var problems = new List<string>();
            foreach (var t in adapter.AllTargets(c))
            {
                total++;
                string key = adapter.GetKey(t);
                var back = adapter.FindTarget(c, key);
                if (ReferenceEquals(back, t)) ok++;
                else if (problems.Count < 3) problems.Add(key);
                var d = adapter.Describe(t);
                if (d != null && !string.IsNullOrWhiteSpace(d.DisplayName.Text)) described++;
            }
            var sample = adapter.AllTargets(c).FirstOrDefault();
            if (sample != null)
            {
                var opts = StopOptions.Build(c, sample);
                int roundTrip = 0;
                foreach (var o in opts)
                {
                    var (amount, item) = StopOptions.Extract(o);
                    var fresh = StopOptions.Build(c, sample).FirstOrDefault(x => StopOptions.TypeKey(x) == StopOptions.TypeKey(o));
                    if (fresh != null && StopOptions.Apply(fresh, amount, item) && StopOptions.Extract(fresh) == (amount, item)) roundTrip++;
                }
                if (MasteryStops.Guild(c) is { } guild)
                {
                    var tasks = MasteryStops.RecipeTasks(c, sample);
                    Line($"  INFO {name} mastery: next unlock '{MasteryStops.NextUnlock(guild)?.DisplayName.Text ?? "(all unlocked)"}', {tasks.Count} task(s) linked to '{adapter.Name(sample)}' ({tasks.Count(t => t.IsComplete)} done)");
                }
                Check(roundTrip == opts.Count, $"  {name} stop options for '{adapter.Name(sample)}': {string.Join(", ", opts.Select(o => o.DisplayName.Text))} ({roundTrip}/{opts.Count} save/restore)");
            }
            bool pass = total > 0 && ok == total;
            Check(pass, $"  {name} via {adapter.GetType().Name}: {ok}/{total} targets save/reload by id, {described}/{total} have a name"
                        + (problems.Count > 0 ? $" (failed: {string.Join(", ", problems)})" : ""));
        }

        var active = game.ActionManager.ActiveActions.FirstOrDefault();
        if (active == null) { Warn("nothing is running, so capturing the current action wasn't tested"); return; }
        var a = Adapters.For(active);
        if (a == null) { Warn($"current action ({active.Entity.DisplayName.Text}) isn't supported"); return; }
        var target = a.GetActiveTarget(active);
        Check(target != null, $"current action captured: {active.Entity.DisplayName.Text}: {(target != null ? a.Describe(target)?.DisplayName.Text : "null")}");
        if (target != null)
        {
            Check(Adapters.IsRunning(a, active, target), "captured target is reported as running");
            Check(ReferenceEquals(a.FindTarget(active, a.GetKey(target)), target), $"current target resolves from its key '{a.GetKey(target)}'");
        }
    }

    private void CheckUiGeometry()
    {
        var screen = _ui.Layer.GetViewport().GetVisibleRect().Size;
        Check(_ui.Layer.IsInsideTree(), "overlay layer is in the scene tree");
        var t = _ui.ToggleRect;
        var p = _ui.PanelRect;
        Line($"screen {screen.X}x{screen.Y}, toggle at {t.Position} size {t.Size}, panel at {p.Position} size {p.Size}");
        Check(t.Size.X > 0 && new Rect2(Vector2.Zero, screen).Encloses(t), "toggle button is fully on screen");
        Check(p.Size.X > 0 && p.Position.X >= 0 && p.Position.Y >= 0 && p.End.X <= screen.X + 1, "panel is on screen");
    }

    private void TakeScreenshot(string file)
    {
        var img = _ui.Layer.GetViewport().GetTexture().GetImage();
        var path = Path.Combine(_dir, file);
        var err = img.SavePng(path);
        Check(err == Error.Ok, $"screenshot saved to {file} ({img.GetWidth()}x{img.GetHeight()})");
    }

    // ------------------------------------------------------------------ live test

    private void LiveSetup()
    {
        var game = _m.BoundGame!;
        var active = game.ActionManager.ActiveActions.FirstOrDefault();
        var adapter = active != null ? Adapters.For(active) : null;
        var target = adapter?.GetActiveTarget(active!);
        if (active == null || adapter == null || target == null)
        {
            Warn("live test skipped: start a supported action first");
            Finish();
            return;
        }
        _liveComponent = active; _liveAdapter = adapter; _liveTarget = target;

        _m.BeginIsolatedSession();
        string r1 = _m.AddCurrentAction(new StopChoice(StopKind.Actions, 1, null, null, null));
        string r2 = _m.AddCurrentAction(new StopChoice(StopKind.Minutes, 0.05, null, null, null)); // 3 s
        Check(_m.Entries.Count == 2, $"live: built a 2-entry test queue ({r1} / {r2})");
        // Stop it first so the queue has to start entry 1 itself.
        active.TryStop(force: true);
        Check(!game.ActionManager.HasActiveAction, "live: action stopped before starting the queue");
        _m.Start();
        Enter(Phase.LiveRunning);
    }

    private int _maxIndexSeen = -1;
    private bool _sawEntry1Running;

    private void LiveRunning()
    {
        bool running; int idx; string status;
        lock (_m.Sync) { running = _m.Running; idx = _m.CurrentIndex; status = _m.Status; }
        if (idx > _maxIndexSeen) { _maxIndexSeen = idx; Line($"live: now on entry {idx + 1} ({status}) at {Elapsed / 1000.0:0.0}s"); }
        if (idx == 0 && _liveAdapter != null && Adapters.IsRunning(_liveAdapter, _liveComponent!, _liveTarget!)) _sawEntry1Running = true;

        if (running && Elapsed < 180_000) return;

        Check(_sawEntry1Running, "live: queue started entry 1 itself");
        Check(_maxIndexSeen == 1, "live: queue advanced to entry 2 after 1 action");
        var e2 = _m.Entries.Count > 1 ? _m.Entries[1] : null;
        Check(!running && status == "Queue finished.", $"live: queue finished on its own (status: '{status}', {Elapsed / 1000.0:0.0}s)");
        Check(e2 != null && e2.ElapsedMs >= 3000, $"live: minutes condition measured {e2?.ElapsedMs / 1000.0:0.0}s of game time");
        Check(!_m.BoundGame!.ActionManager.HasActiveAction, "live: action stopped when the queue finished");

        if (running) _m.Pause("Self-test timed out.");
        _m.EndIsolatedSession();
        // Put the player back to what they were doing.
        _liveAdapter!.Start(_liveComponent!, _liveTarget!);
        Check(Adapters.IsRunning(_liveAdapter, _liveComponent!, _liveTarget!), "live: original action restarted");
        Finish();
    }

    private void Finish()
    {
        _ui.SetPanelOpen(_panelWasOpen, persist: false);
        Line($"RESULT: {_pass} passed, {_fail} failed, {_warn} warnings");
        try { File.WriteAllText(Path.Combine(_dir, "selftest_result.txt"), _report.ToString()); }
        catch (Exception e) { ModEntry.LogError($"could not write self-test report: {e.Message}"); }
        _phase = Phase.Done;
    }
}
