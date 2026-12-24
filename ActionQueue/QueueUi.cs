using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Godot;

namespace ActionQueue;

/// <summary>
/// Overlay UI built from plain Godot controls (no Godot script subclasses, because mods are not
/// compiled with Godot's source generators). Everything here runs on the main thread.
/// </summary>
public sealed class QueueUi
{
    private sealed class UiSettings
    {
        public float ToggleX { get; set; } = -1;
        public float ToggleY { get; set; } = -1;
        public float PanelX { get; set; } = -1;
        public float PanelY { get; set; } = -1;
        public bool PanelOpen { get; set; }
        public bool Minimized { get; set; }
        public string? Skill { get; set; }
        /// <summary>"None", "Actions", "Minutes" or a game option class name.</summary>
        public string StopType { get; set; } = "None";
        public double Actions { get; set; } = 100;
        public double Minutes { get; set; } = 60;
    }

    /// <summary>One line of the "Stop Condition" dropdown.</summary>
    private sealed record StopEntry(string Key, string Label, StopKind Kind, GamesByMalcs.Melvor2.Components.ActionUntilX.IStopOption? Option);

    private readonly record struct RowView(string Label, string Condition, string? Error, bool Resolved, bool Current, Texture2D? Icon);

    private static readonly Color Accent = new(0.95f, 0.75f, 0.30f);
    private static readonly Color Muted = new(0.70f, 0.72f, 0.78f);
    private static readonly Color ErrorColor = new(0.95f, 0.45f, 0.40f);

    private readonly QueueManager _manager;
    private readonly UiSettings _settings;
    private readonly string _settingsPath;

    public CanvasLayer Layer { get; }

    private readonly Button _toggle;
    private readonly PanelContainer _panel;
    private readonly Label _status;
    private readonly OptionButton _stop;
    private readonly VBoxContainer _stopForm;
    private readonly List<StopEntry> _stopEntries = new();
    private (object? component, object? target) _stopFor;
    private readonly Button _add;
    private readonly Button _addRunning;
    private readonly SearchDropdown _skill;
    private readonly SearchDropdown _target;
    private readonly List<GamesByMalcs.Melvor2.Components.Actions.ActionComponent> _skills = new();
    private readonly List<object> _targets = new();
    private GamesByMalcs.Melvor2.Game? _pickerGame;
    private readonly VBoxContainer _rows;
    private readonly Label _empty;
    private readonly Button _startPause;
    private readonly Button _skip;
    private readonly CheckBox _loop;
    private readonly Button _clear;
    private readonly Button _minimize;
    private readonly Label _mini;
    private readonly List<Control> _fullOnly = new();

    private readonly List<(Label condition, Label marker, PanelContainer bg)> _rowWidgets = new();
    private readonly List<bool> _rowCurrent = new();
    private readonly List<bool> _rowStyled = new();
    private int _seenRevision = -1;
    private string _rowsSignature = "";
    private bool _positioned;
    private string? _flashMessage;
    private ulong _flashUntil;

    public QueueUi(QueueManager manager)
    {
        _manager = manager;
        _settingsPath = Path.Combine(ModEntry.DataDirectory, "ui.json");
        _settings = LoadSettings();

        Layer = new CanvasLayer { Layer = 100, Name = "ActionQueueLayer" };

        // ---------------------------------------------------------------- toggle button
        _toggle = new Button { Text = "Queue", TooltipText = "Action Queue (drag to move)", FocusMode = Control.FocusModeEnum.None };
        GameStyle.UseTheme(_toggle);
        if (GameStyle.Theme != null) GameStyle.Variation(_toggle, GameStyle.Button);
        else
        {
            _toggle.AddThemeStyleboxOverride("normal", MakeBox(new Color(0.13f, 0.14f, 0.18f, 0.92f), 6, 6));
            _toggle.AddThemeStyleboxOverride("hover", MakeBox(new Color(0.20f, 0.22f, 0.28f, 0.95f), 6, 6));
            _toggle.AddThemeStyleboxOverride("pressed", MakeBox(new Color(0.20f, 0.22f, 0.28f, 0.95f), 6, 6));
        }
        MakeDraggable(_toggle, _toggle, isToggle: true);
        _toggle.Pressed += () =>
        {
            if (_suppressTogglePress) { _suppressTogglePress = false; return; }
            SetPanelOpen(!_panel!.Visible);
        };
        Layer.AddChild(_toggle);

        // ---------------------------------------------------------------- panel
        _panel = new PanelContainer { Visible = false, CustomMinimumSize = new Vector2(480, 0) };
        GameStyle.UseTheme(_panel);
        _panel.AddThemeStyleboxOverride("panel", GameStyle.Frame() ?? MakeBox(new Color(0.10f, 0.11f, 0.14f, 0.97f), 8, 12));
        Layer.AddChild(_panel);

        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 8);
        _panel.AddChild(root);

        // header (drag handle): a parchment banner like the game's window titles
        var header = new HBoxContainer();
        header.AddThemeConstantOverride("separation", 6);
        var title = new Label { Text = "Action Queue", MouseFilter = Control.MouseFilterEnum.Stop, HorizontalAlignment = HorizontalAlignment.Center };
        title.MouseDefaultCursorShape = Control.CursorShape.Move;
        Control titleBox = title;
        if (GameStyle.BannerImage is { } bannerTex)
        {
            if (GameStyle.BoldFont is { } bold) title.AddThemeFontOverride("font", bold);
            title.AddThemeFontSizeOverride("font_size", 17);
            title.VerticalAlignment = VerticalAlignment.Center;
            title.AddThemeColorOverride("font_color", new Color(0.16f, 0.13f, 0.10f));
            // The parchment image is drawn whole at (close to) its own 4.4:1 shape, with the title
            // centred on top; nine-slicing it squashed it into a thin strip.
            var bannerBox = new Control { CustomMinimumSize = new Vector2(210, 46), MouseFilter = Control.MouseFilterEnum.Ignore,
                SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
            var bannerImage = new TextureRect { Texture = bannerTex, ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale, MouseFilter = Control.MouseFilterEnum.Ignore };
            bannerImage.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            bannerBox.AddChild(bannerImage);
            title.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            title.OffsetBottom = -3; // the parchment's visible band sits slightly above centre
            bannerBox.AddChild(title);
            titleBox = bannerBox;
        }
        else
        {
            title.AddThemeFontSizeOverride("font_size", 20);
            title.AddThemeColorOverride("font_color", Accent);
        }
        MakeDraggable(title, _panel, isToggle: false);
        // Keep the banner centred: equal flexible space on both sides, the close button on the right.
        var leftPad = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore };
        var rightPad = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore };
        header.AddChild(new Control { CustomMinimumSize = new Vector2(70, 0), MouseFilter = Control.MouseFilterEnum.Ignore }); // balances the two buttons
        header.AddChild(leftPad);
        header.AddChild(titleBox);
        header.AddChild(rightPad);
        var close = GameStyle.Variation(new Button { Text = "X", FocusMode = Control.FocusModeEnum.None, TooltipText = "Close",
            CustomMinimumSize = new Vector2(32, 32), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter }, GameStyle.CloseButton);
        close.Pressed += () => SetPanelOpen(false);
        _minimize = GameStyle.Variation(new Button { Text = "–", FocusMode = Control.FocusModeEnum.None, TooltipText = "Minimize",
            CustomMinimumSize = new Vector2(32, 32), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter }, GameStyle.SmallButton);
        _minimize.Pressed += () => SetMinimized(!_settings.Minimized);
        header.AddChild(_minimize);
        header.AddChild(close);
        root.AddChild(header);

        _status = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(440, 0) };
        _status.AddThemeColorOverride("font_color", Muted);
        root.AddChild(_status);

        // Minimized view: the current entry's stop condition / progress on one line.
        _mini = new Label { ClipText = true, Visible = false };
        _mini.AddThemeColorOverride("font_color", Accent);
        root.AddChild(_mini);

        var separator = new HSeparator();
        root.AddChild(separator);
        _fullOnly.Add(separator);

        // picker row: choose any skill + target without starting it
        var pickRow = new HBoxContainer();
        pickRow.AddThemeConstantOverride("separation", 6);
        _skill = new SearchDropdown(Layer, "Skill…", "Skill to add: type to search or click the arrow");
        _skill.Root.CustomMinimumSize = new Vector2(180, 0);
        _skill.ItemSelected += idx => { RefreshTargets(selectDefault: true); _settings.Skill = SelectedComponent?.Entity.Id; SaveSettings(); };
        pickRow.AddChild(_skill.Root);
        _target = new SearchDropdown(Layer, "Search recipes…", "What to do: type to search (e.g. \"earth\", \"rune\"). Locked entries can be queued; they're skipped until unlocked.");
        _target.Root.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _target.AboutToPopup += () => RefreshTargets(selectDefault: false);
        _target.ItemSelected += _ => RefreshStopOptions();
        pickRow.AddChild(_target.Root);
        root.AddChild(pickRow);
        _fullOnly.Add(pickRow);

        // stop condition (same options as the game's crafting pages)
        var stopRow = new HBoxContainer();
        stopRow.AddThemeConstantOverride("separation", 6);
        stopRow.AddChild(new Label { Text = "Stop Condition:" });
        _stop = GameStyle.Variation(new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true,
            TooltipText = "When should this entry end?" }, GameStyle.LightDropdown);
        _stop.ItemSelected += _ => { ShowStopForm(); _settings.StopType = SelectedStop?.Key ?? "None"; SaveSettings(); };
        stopRow.AddChild(_stop);
        root.AddChild(stopRow);
        _fullOnly.Add(stopRow);

        _stopForm = new VBoxContainer();
        root.AddChild(_stopForm);
        _fullOnly.Add(_stopForm);

        var addRow = new HBoxContainer();
        addRow.AddThemeConstantOverride("separation", 6);
        _add = GameStyle.Variation(new Button { Text = "Add to queue", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None,
            TooltipText = "Adds the skill/target picked above to the end of the queue. Doesn't interrupt anything." }, GameStyle.GreenButton);
        _add.Pressed += AddPressed;
        addRow.AddChild(_add);
        _addRunning = GameStyle.Variation(new Button { Text = "Pick running", FocusMode = Control.FocusModeEnum.None,
            TooltipText = "Selects whatever you are doing right now in the pickers above." }, GameStyle.Button);
        _addRunning.Pressed += PickRunning;
        addRow.AddChild(_addRunning);
        root.AddChild(addRow);
        _fullOnly.Add(addRow);

        // list
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(0, 260), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
        _rows = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _rows.AddThemeConstantOverride("separation", 4);
        scroll.AddChild(_rows);
        // The list sits in the darker inner panel, like the guild's task column.
        var listPanel = new PanelContainer();
        if (GameStyle.Inner() is { } inner) listPanel.AddThemeStyleboxOverride("panel", inner);
        listPanel.AddChild(scroll);
        root.AddChild(listPanel);
        _fullOnly.Add(listPanel);
        _empty = new Label
        {
            Text = "The queue is empty.\n\n1. Pick a skill and what to do above (\"Pick running\" selects what you're doing now).\n2. Pick a stop condition and press \"Add to queue\". Nothing is interrupted.\n3. Repeat, then press Start.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _empty.AddThemeColorOverride("font_color", Muted);

        // footer
        var footer = new HBoxContainer();
        footer.AddThemeConstantOverride("separation", 6);
        _startPause = GameStyle.Variation(new Button { Text = "Start", CustomMinimumSize = new Vector2(90, 0), FocusMode = Control.FocusModeEnum.None }, GameStyle.Button);
        _startPause.Pressed += () => { if (_manager.Running) _manager.Pause(); else _manager.Start(); };
        footer.AddChild(_startPause);
        _skip = GameStyle.Variation(new Button { Text = "Skip", FocusMode = Control.FocusModeEnum.None, TooltipText = "End the current entry and move to the next one." }, GameStyle.Button);
        _skip.Pressed += () => _manager.Skip();
        footer.AddChild(_skip);
        _loop = new CheckBox { Text = "Loop", FocusMode = Control.FocusModeEnum.None, TooltipText = "Go back to the first entry after the last one." };
        _loop.Toggled += on => _manager.SetLoop(on);
        footer.AddChild(_loop);
        footer.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _clear = GameStyle.Variation(new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None }, GameStyle.CancelButton);
        _clear.Pressed += () => _manager.Clear();
        footer.AddChild(_clear);
        root.AddChild(footer);

        var hint = new Label { Text = $"Action Queue v{ModEntry.Version}  ·  starting another action by hand pauses the queue", AutowrapMode = TextServer.AutowrapMode.WordSmart };
        hint.AddThemeFontSizeOverride("font_size", 12);
        hint.AddThemeColorOverride("font_color", new Color(Muted, 0.6f));
        root.AddChild(hint);
        _fullOnly.Add(hint);
        _fullOnly.Add(_loop);
        _fullOnly.Add(_clear);

        _panel.Visible = _settings.PanelOpen;
        ApplyMinimized();
    }

    /// <summary>Minimized: just the title, status, current progress and Pause/Skip.</summary>
    private void SetMinimized(bool minimized)
    {
        _settings.Minimized = minimized;
        SaveSettings();
        ApplyMinimized();
        _seenRevision = -1;
        if (!minimized) _rowsSignature = "\u0001";
    }

    private void ApplyMinimized()
    {
        bool min = _settings.Minimized;
        if (min) { _skill.Close(revert: true); _target.Close(revert: true); }
        foreach (var c in _fullOnly) c.Visible = !min;
        _minimize.Text = min ? "+" : "–";
        _minimize.TooltipText = min ? "Expand" : "Minimize";
        _panel.CustomMinimumSize = new Vector2(min ? 340 : 480, 0);
        _status.CustomMinimumSize = new Vector2(min ? 300 : 440, 0);
        // Shrink to fit once the hidden parts are gone.
        Callable.From(() => _panel.ResetSize()).CallDeferred();
    }

    private GamesByMalcs.Melvor2.Components.Actions.ActionComponent? SelectedComponent
        => _skill.Selected >= 0 && _skill.Selected < _skills.Count ? _skills[_skill.Selected] : null;

    private void RefreshSkills()
    {
        _pickerGame = _manager.BoundGame;
        _skills.Clear();
        _skill.Clear();
        if (_pickerGame != null) _skills.AddRange(_manager.SupportedComponents());
        foreach (var c in _skills) _skill.AddIconItem(c.Entity.Icon, c.Entity.DisplayName.Text);

        // Prefer the last skill used in the picker, then the skill currently running.
        string? wanted = _settings.Skill ?? _pickerGame?.ActionManager.ActiveActions.FirstOrDefault()?.Entity.Id;
        int idx = _skills.FindIndex(c => c.Entity.Id == wanted);
        _skill.Selected = _skills.Count == 0 ? -1 : Math.Max(0, idx);
        RefreshTargets(selectDefault: true);
    }

    /// <summary>Fills the target list for the selected skill (hidden/undiscovered content is left out).</summary>
    private void RefreshTargets(bool selectDefault)
    {
        object? keep = !selectDefault && _target.Selected >= 0 && _target.Selected < _targets.Count ? _targets[_target.Selected] : null;
        _targets.Clear();
        _target.Clear();
        var comp = SelectedComponent;
        var adapter = comp != null ? Adapters.For(comp) : null;
        if (comp == null || adapter == null) return;

        int firstUnlocked = -1;
        foreach (var t in adapter.AllTargets(comp))
        {
            var availability = Adapters.GetAvailability(adapter, t);
            if (availability == Adapters.Availability.Hidden) continue;
            string label = adapter.Name(t) + (availability == Adapters.Availability.Locked ? "  (locked)" : "");
            var icon = adapter.Describe(t)?.Icon;
            _target.AddIconItem(icon, label, dimmed: availability == Adapters.Availability.Locked);
            if (availability == Adapters.Availability.Unlocked && firstUnlocked < 0) firstUnlocked = _targets.Count;
            _targets.Add(t);
        }

        // Default: what the skill is doing or has selected in its own UI, else the first unlocked entry.
        object? preferred = keep
            ?? adapter.GetActiveTarget(comp)
            ?? comp.GetType().GetProperty("SelectedRecipe")?.GetValue(comp);
        int sel = preferred != null ? _targets.IndexOf(preferred) : -1;
        _target.Selected = sel >= 0 ? sel : firstUnlocked >= 0 ? firstUnlocked : (_targets.Count > 0 ? 0 : -1);
        RefreshStopOptions();
    }

    private StopEntry? SelectedStop => _stop.Selected >= 0 && _stop.Selected < _stopEntries.Count ? _stopEntries[_stop.Selected] : null;

    private object? SelectedTarget => _target.Selected >= 0 && _target.Selected < _targets.Count ? _targets[_target.Selected] : null;

    /// <summary>Rebuilds the stop-condition list for the picked skill/target, keeping the chosen type and values.</summary>
    private void RefreshStopOptions(bool force = false)
    {
        var comp = SelectedComponent;
        var target = SelectedTarget;
        if (!force && ReferenceEquals(_stopFor.component, comp) && ReferenceEquals(_stopFor.target, target)) return;
        _stopFor = (comp, target);

        // Remember what the user had so it carries over to the new recipe.
        var previous = SelectedStop;
        (double amount, string? itemId)? previousValues = previous?.Option != null ? StopOptions.Extract(previous.Option) : null;
        string wantedKey = previous?.Key ?? _settings.StopType;

        _stopEntries.Clear();
        _stop.Clear();
        _stopEntries.Add(new StopEntry("None", "None (until it stops)", StopKind.UntilStopped, null));
        if (comp != null && target != null)
        {
            var options = StopOptions.Build(comp, target);
            foreach (var o in options)
                _stopEntries.Add(new StopEntry(StopOptions.TypeKey(o), o.DisplayName.Text, StopKind.GameOption, o));
            if (!options.Any(o => o is GamesByMalcs.Melvor2.Components.ActionUntilX.BaseRecipeCreationsStopOption))
                _stopEntries.Add(new StopEntry("Actions", "Actions Performed", StopKind.Actions, null));

            if (MasteryStops.Guild(comp) != null)
            {
                var tasks = MasteryStops.RecipeTasks(comp, target);
                if (tasks.Count > 0)
                {
                    int done = tasks.Count(t => t.IsComplete);
                    if (done < tasks.Count)
                        _stopEntries.Add(new StopEntry("MasteryTask",
                            $"Next Mastery Task ({tasks.Count - done} unfinished for this recipe)",
                            StopKind.MasteryTask, null));
                    _stopEntries.Add(new StopEntry("MasteryTasks",
                        $"Recipe Mastery Tasks ({done}/{tasks.Count} done)",
                        StopKind.MasteryTasks, null));
                }
            }
        }
        _stopEntries.Add(new StopEntry("Minutes", "Time (minutes)", StopKind.Minutes, null));
        foreach (var e in _stopEntries) _stop.AddItem(e.Label);

        int idx = _stopEntries.FindIndex(e => e.Key == wantedKey);
        _stop.Selected = Math.Max(0, idx);
        if (SelectedStop?.Option is { } option && previousValues is { } v && previous!.Key == SelectedStop.Key)
        {
            if (!StopOptions.Apply(option, v.amount, v.itemId)) StopOptions.Apply(option, v.amount, null);
        }
        ShowStopForm();
    }

    /// <summary>Shows the settings for the selected stop condition: the game's own form, or a number box.</summary>
    private void ShowStopForm()
    {
        foreach (var child in _stopForm.GetChildren())
        {
            _stopForm.RemoveChild(child);
            child.QueueFree();
        }
        var stop = SelectedStop;
        if (stop == null) return;

        if (stop.Option != null)
        {
            try { _stopForm.AddChild(stop.Option.CreateSettingsForm()); }
            catch (Exception e) { ModEntry.LogError($"Stop condition form failed: {e.Message}"); }
            return;
        }
        if (stop.Kind is StopKind.Actions or StopKind.Minutes)
        {
            bool minutes = stop.Kind == StopKind.Minutes;
            var row = new HBoxContainer();
            row.AddChild(new Label { Text = minutes ? "Minutes:" : "Quantity:" });
            var spin = new SpinBox
            {
                MinValue = minutes ? 0.1 : 1, MaxValue = 1_000_000, Step = minutes ? 0.5 : 1,
                Value = minutes ? _settings.Minutes : _settings.Actions, CustomMinimumSize = new Vector2(130, 0),
            };
            spin.ValueChanged += v => { if (minutes) _settings.Minutes = v; else _settings.Actions = v; SaveSettings(); };
            row.AddChild(spin);
            _stopForm.AddChild(row);
        }
    }

    private StopChoice? CurrentStopChoice(out string? problem)
    {
        problem = null;
        var stop = SelectedStop;
        switch (stop)
        {
            case null:
            case { Kind: StopKind.UntilStopped }:
                return new StopChoice(StopKind.UntilStopped, 0, null, null, null);
            case { Kind: StopKind.Actions }:
                return new StopChoice(StopKind.Actions, Math.Round(_settings.Actions), null, null, null);
            case { Kind: StopKind.Minutes }:
                return new StopChoice(StopKind.Minutes, _settings.Minutes, null, null, null);
            case { Kind: StopKind.MasteryUnlock or StopKind.MasteryTasks or StopKind.MasteryTask }:
                return new StopChoice(stop.Kind, 0, null, null, null);
        }
        var option = stop.Option!;
        if (!option.IsConfigurationValid) { problem = $"\"{stop.Label}\" is already reached or not set up."; return null; }
        var (amount, itemId) = StopOptions.Extract(option);
        return new StopChoice(StopKind.GameOption, amount, stop.Key, itemId, StopOptions.Describe(option));
    }

    private void AddPressed()
    {
        if (SelectedComponent is not { } comp || SelectedTarget is not { } target) { Flash("Pick a skill and a target first."); return; }
        var choice = CurrentStopChoice(out var problem);
        if (choice == null) { Flash(problem ?? "Invalid stop condition."); return; }
        Flash(_manager.AddTarget(comp, target, choice));
    }

    private void PickRunning()
    {
        var active = _manager.BoundGame?.ActionManager.ActiveActions.FirstOrDefault();
        if (active == null) { Flash("Nothing is running right now."); return; }
        int idx = _skills.IndexOf(active);
        if (idx < 0) { Flash($"{active.Entity.DisplayName.Text} isn't supported by the queue yet."); return; }
        _skill.Selected = idx;
        _settings.Skill = active.Entity.Id;
        SaveSettings();
        RefreshTargets(selectDefault: true);
    }

    public bool PanelOpen => _panel.Visible;
    public Rect2 ToggleRect => _toggle.GetGlobalRect();
    public Rect2 PanelRect => _panel.GetGlobalRect();

    public void SetPanelOpen(bool open, bool persist = true)
    {
        if (!open) { _skill.Close(revert: true); _target.Close(revert: true); }
        _panel.Visible = open;
        if (persist)
        {
            _settings.PanelOpen = open;
            SaveSettings();
        }
        if (open) { _seenRevision = -1; _rowsSignature = "\u0001"; }
    }

    private void Flash(string message)
    {
        _flashMessage = message;
        _flashUntil = Time.GetTicksMsec() + 4000;
        _seenRevision = -1;
    }

    // ------------------------------------------------------------------ per-frame update

    public void Update()
    {
        if (!Layer.IsInsideTree()) return;
        var screen = Layer.GetViewport().GetVisibleRect().Size;

        if (!_positioned && screen.X > 0)
        {
            _positioned = true;
            _toggle.Position = _settings.ToggleX >= 0 ? new Vector2(_settings.ToggleX, _settings.ToggleY) : new Vector2(12, screen.Y - 56);
            _panel.Position = _settings.PanelX >= 0 ? new Vector2(_settings.PanelX, _settings.PanelY) : new Vector2(screen.X - 520, 80);
        }
        ClampInto(_toggle, screen);
        ClampInto(_panel, screen);

        if (!ReferenceEquals(_manager.BoundGame, _pickerGame)) RefreshSkills();

        if (_flashMessage != null && Time.GetTicksMsec() > _flashUntil) { _flashMessage = null; _seenRevision = -1; }

        if (_manager.Revision == _seenRevision) return;
        _seenRevision = _manager.Revision;

        // Snapshot under the lock (the queue may be advancing on the offline-progress thread).
        List<RowView> rows;
        bool running, loop, bound;
        string status;
        int current, count;
        lock (_manager.Sync)
        {
            running = _manager.Running;
            loop = _manager.Loop;
            bound = _manager.IsBound;
            status = _manager.Status;
            current = _manager.CurrentIndex;
            count = _manager.Entries.Count;
            rows = new List<RowView>(count);
            for (int i = 0; i < count; i++)
            {
                var e = _manager.Entries[i];
                _manager.RefreshPresentation(e);
                bool isCurrent = running && i == current;
                rows.Add(new RowView(e.Label, e.ConditionText(isCurrent), e.LastError, e.IsResolved, isCurrent, e.Icon));
            }
        }

        _toggle.Text = running && current >= 0 ? $"Queue {current + 1}/{count}" : count > 0 ? $"Queue ({count})" : "Queue";
        _status.Text = _flashMessage ?? status;
        _status.AddThemeColorOverride("font_color", _flashMessage != null ? Accent : running ? new Color(0.55f, 0.85f, 0.55f) : Muted);
        _startPause.Text = running ? "Pause" : "Start";
        _startPause.Disabled = !bound || (count == 0 && !running);
        _skip.Disabled = !running;
        _clear.Disabled = count == 0;
        _add.Disabled = !bound;
        _addRunning.Disabled = !bound;
        _loop.SetPressedNoSignal(loop);
        bool showMini = _settings.Minimized && running && current >= 0 && current < rows.Count;
        _mini.Visible = showMini;
        if (showMini) _mini.Text = rows[current].Condition;

        if (!_panel.Visible) return;

        string signature = string.Join("\n", rows.Select(r => r.Label + r.Resolved)) + "#" + count;
        if (signature != _rowsSignature)
        {
            _rowsSignature = signature;
            RebuildRows(rows);
        }
        for (int i = 0; i < rows.Count && i < _rowWidgets.Count; i++)
        {
            var (cond, marker, bg) = _rowWidgets[i];
            var r = rows[i];
            cond.Text = r.Error != null && !r.Current ? $"{r.Condition}  ·  last try: {r.Error}" : r.Condition;
            cond.AddThemeColorOverride("font_color", r.Current ? Accent : r.Error != null || !r.Resolved ? ErrorColor : Muted);
            marker.Text = r.Current ? ">" : $"{i + 1}.";
            marker.AddThemeColorOverride("font_color", r.Current ? Accent : Muted);
            if (r.Current != _rowCurrent[i] || !_rowStyled[i])
            {
                _rowStyled[i] = true;
                _rowCurrent[i] = r.Current;
                bg.AddThemeStyleboxOverride("panel", GameStyle.Row(r.Current)
                    ?? MakeBox(r.Current ? new Color(0.25f, 0.21f, 0.10f, 0.9f) : new Color(0.15f, 0.16f, 0.20f, 0.9f), 5, 6));
            }
        }
    }

    private void RebuildRows(List<RowView> rows)
    {
        foreach (var child in _rows.GetChildren())
        {
            _rows.RemoveChild(child);
            if (!ReferenceEquals(child, _empty)) child.QueueFree();
        }
        _rowWidgets.Clear();
        _rowCurrent.Clear();
        _rowStyled.Clear();

        if (rows.Count == 0)
        {
            _rows.AddChild(_empty);
            return;
        }

        for (int i = 0; i < rows.Count; i++)
        {
            int index = i;
            var r = rows[i];

            var bg = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            var line = new HBoxContainer();
            line.AddThemeConstantOverride("separation", 8);
            bg.AddChild(line);

            var marker = new Label { CustomMinimumSize = new Vector2(26, 0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            line.AddChild(marker);

            var icon = new TextureRect
            {
                Texture = r.Icon,
                CustomMinimumSize = new Vector2(32, 32),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            };
            line.AddChild(icon);

            var text = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            text.AddThemeConstantOverride("separation", 0);
            var name = new Label { Text = r.Resolved ? r.Label : r.Label + "  (missing)", ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            var cond = new Label { ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            cond.AddThemeFontSizeOverride("font_size", 13);
            text.AddChild(name);
            text.AddChild(cond);
            line.AddChild(text);

            line.AddChild(SmallButton("^", "Move up", () => _manager.Move(index, -1)));
            line.AddChild(SmallButton("v", "Move down", () => _manager.Move(index, +1)));
            line.AddChild(SmallButton("x", "Remove", () => _manager.Remove(index)));

            _rows.AddChild(bg);
            _rowWidgets.Add((cond, marker, bg));
            _rowCurrent.Add(false);
            _rowStyled.Add(false);
        }
    }

    private static Button SmallButton(string text, string tooltip, Action onPressed)
    {
        var b = GameStyle.Variation(new Button { Text = text, TooltipText = tooltip, CustomMinimumSize = new Vector2(30, 30), FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter }, text == "x" ? GameStyle.CloseButton : GameStyle.SmallButton);
        b.Pressed += onPressed;
        return b;
    }

    // ------------------------------------------------------------------ dragging

    private bool _suppressTogglePress;

    private void MakeDraggable(Control handle, Control moved, bool isToggle)
    {
        bool dragging = false;
        float distance = 0;
        handle.GuiInput += ev =>
        {
            switch (ev)
            {
                case InputEventMouseButton { ButtonIndex: MouseButton.Left } mb:
                    if (mb.Pressed) { dragging = true; distance = 0; }
                    else if (dragging)
                    {
                        dragging = false;
                        if (isToggle) _suppressTogglePress = distance > 6;
                        SavePositions();
                    }
                    break;
                case InputEventMouseMotion mm when dragging:
                    distance += mm.Relative.Length();
                    if (!isToggle || distance > 6) moved.Position += mm.Relative;
                    break;
            }
        };
    }

    private static void ClampInto(Control c, Vector2 screen)
    {
        if (screen.X <= 0) return;
        var size = c.Size;
        var p = c.Position;
        var clamped = new Vector2(Math.Clamp(p.X, 0, Math.Max(0, screen.X - size.X)), Math.Clamp(p.Y, 0, Math.Max(0, screen.Y - Math.Min(size.Y, 40))));
        if (clamped != p) c.Position = clamped;
    }

    // ------------------------------------------------------------------ settings

    private void SavePositions()
    {
        _settings.ToggleX = _toggle.Position.X;
        _settings.ToggleY = _toggle.Position.Y;
        _settings.PanelX = _panel.Position.X;
        _settings.PanelY = _panel.Position.Y;
        SaveSettings();
    }

    private UiSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
                return JsonSerializer.Deserialize<UiSettings>(File.ReadAllText(_settingsPath)) ?? new UiSettings();
        }
        catch (Exception e)
        {
            ModEntry.LogError($"Could not read UI settings: {e.Message}");
        }
        return new UiSettings();
    }

    private void SaveSettings()
    {
        try { File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings)); }
        catch (Exception e) { ModEntry.LogError($"Could not save UI settings: {e.Message}"); }
    }

    private static StyleBoxFlat MakeBox(Color bg, int radius, int margin)
    {
        var box = new StyleBoxFlat { BgColor = bg, BorderColor = new Color(0.35f, 0.38f, 0.48f, 0.9f) };
        box.SetCornerRadiusAll(radius);
        box.SetBorderWidthAll(1);
        box.SetContentMarginAll(margin);
        return box;
    }
}
