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
        public float PanelX { get; set; } = -1;
        public float PanelY { get; set; } = -1;
        public bool Minimized { get; set; }
        public string? Skill { get; set; }
        /// <summary>"None", "Actions", "Minutes" or a game option class name.</summary>
        public string StopType { get; set; } = "None";
        public double Actions { get; set; } = 100;
        public double Minutes { get; set; } = 60;
        /// <summary>Check GitHub for a newer version once per game start (set false to turn off).</summary>
        public bool CheckForUpdates { get; set; } = true;
        /// <summary>A newer version the player chose to hide the notice for.</summary>
        public string? HiddenUpdate { get; set; }
        /// <summary>Slayer reroll/extend picks per slayer master id (used for new slayer entries).</summary>
        public Dictionary<string, SlayerRules> SlayerRules { get; set; } = new();
    }

    /// <summary>One line of the "Stop Condition" dropdown.</summary>
    private sealed record StopEntry(string Key, string Label, StopKind Kind, GamesByMalcs.Melvor2.Components.ActionUntilX.IStopOption? Option);

    private readonly record struct RowView(string Label, string Condition, string? Error, bool Resolved, bool Current, Texture2D? Icon, Eta? Eta, string? Tasks, string? Shortage, string? SlayerLog = null, bool Editing = false);

    private static readonly Color Accent = new(0.95f, 0.75f, 0.30f);
    private const int PanelWidth = 580;
    private static readonly Color Muted = new(0.70f, 0.72f, 0.78f);
    private static readonly Color ErrorColor = new(0.95f, 0.45f, 0.40f);

    private readonly QueueManager _manager;
    private readonly UiSettings _settings;
    private readonly string _settingsPath;

    public CanvasLayer Layer { get; }

    private readonly PanelContainer _panel;
    private readonly Label _status;
    private readonly OptionButton _stop;
    private readonly VBoxContainer _stopForm;
    /// <summary>Slayer entries: "Don't fight" / "Extend" checklist for the master's monsters.</summary>
    private readonly VBoxContainer _slayerBox;
    private readonly List<StopEntry> _stopEntries = new();
    private (object? component, object? target) _stopFor;
    private readonly Button _add;
    private readonly Button _addStart;
    // Edit mode: clicking a queue row loads it into the picker; Save changes replaces it in place.
    private QueueEntry? _editing;
    private readonly HBoxContainer _addRow, _editRow;
    private object? _preferTarget;
    // Draft: a saved queue being built while the live queue runs (the list and picker act on it).
    private readonly VBoxContainer _draftBanner;
    private readonly LineEdit _draftName;
    private readonly CheckBox _draftLoop;
    private readonly Button _draftClose;
    private bool _draftView;
    private bool _draftDirty = true; // a draft restored from disk may hold unsaved changes
    private ulong _closeArmedUntil;
    private bool DraftView => _manager.HasDraft && !_settings.Minimized;
    private (string key, double amount, string? itemId)? _preferStop;
    private readonly Label _selectedName;
    private readonly HBoxContainer _updateRow;
    private readonly Button _updateLink;
    /// <summary>Mastery task table shown under the stop condition for the mastery stops (null otherwise).</summary>
    private RichTextLabel? _stopTasks;
    private ulong _stopTasksAt;
    /// <summary>"Specific Mastery Tasks": the checklist grid (null otherwise), its rows by task id, and the ticked ids.</summary>
    private GridContainer? _taskGrid;
    private Label? _chosenSummary;
    private readonly Dictionary<string, (Label progress, Label eta)> _taskRows = new();
    private readonly HashSet<string> _chosenTasks = new();
    /// <summary>Editing an entry: its picked task ids, ticked when the stop list is rebuilt.</summary>
    private List<string>? _preferTasks;
    private readonly Button _savedToggle;
    private readonly VBoxContainer _savedBox;
    private readonly LineEdit _saveName;
    private readonly OptionButton _savedList;
    private readonly Button _deleteSaved;
    private ulong _deleteArmedUntil;
    private readonly SearchDropdown _skill;
    private readonly SearchDropdown _target;
    private readonly List<GamesByMalcs.Melvor2.Components.Actions.ActionComponent> _skills = new();
    private readonly List<object> _targets = new();
    /// <summary>Plain recipe names, parallel to _targets (the list labels carry "(locked)").</summary>
    private readonly List<string> _targetNames = new();
    private GamesByMalcs.Melvor2.Game? _pickerGame;
    private readonly VBoxContainer _rows;
    private readonly Label _empty;
    private readonly Button _startPause;
    private readonly Button _skip;
    private readonly CheckBox _loop;
    private readonly Button _clear;
    private readonly Button _minimize;
    private readonly Label _mini;
    private readonly Label _eta;
    private readonly List<Control> _fullOnly = new();

    private readonly List<(Label condition, Label marker, PanelContainer bg, Label eta)> _rowWidgets = new();
    private readonly List<(string Title, string Body)> _rowTips = new();
    private readonly PanelContainer _tip;
    private readonly Label _tipTitle;
    private readonly RichTextLabel _tipLabel;

    // The game's tooltip text colours (cream body, gold highlights).
    private const string TipText = "#E9DFC1";
    private const string TipGold = "#FFD16D";
    private const string TipDim = "#A89F86";
    private const string TipGreen = "#9BD67A";
    private const string TipRed = "#F27366";
    private readonly List<bool> _rowCurrent = new();
    private readonly List<bool> _rowStyled = new();
    private int _seenRevision = -1;
    private string _rowsSignature = "";
    private (Eta eta, List<TaskLine> tasks, string? shortage)?[]? _estimates;
    private string _estimateKey = "";
    private long _estimatedAt;

    /// <summary>
    /// Smoothed estimates per entry: the running entry counts down to a finish time, the others keep
    /// their duration; either only moves when a new estimate differs by more than a minute or 3%.
    /// </summary>
    private readonly Dictionary<QueueEntry, (double value, bool finishTime, bool limited)> _etaShown = new(ReferenceEqualityComparer.Instance);
    private bool _positioned;
    private string? _flashMessage;
    private ulong _flashUntil;

    public QueueUi(QueueManager manager)
    {
        _manager = manager;
        _settingsPath = Path.Combine(ModEntry.DataDirectory, "ui.json");
        _settings = LoadSettings();

        Layer = new CanvasLayer { Layer = 100, Name = "ActionQueueLayer" };

        // ---------------------------------------------------------------- panel
        _panel = new PanelContainer { CustomMinimumSize = new Vector2(PanelWidth, 0) };
        GameStyle.UseTheme(_panel);
        _panel.AddThemeStyleboxOverride("panel", GameStyle.Frame() ?? MakeBox(new Color(0.10f, 0.11f, 0.14f, 0.97f), 8, 12));
        Layer.AddChild(_panel);

        // Hover info box for rows (Godot tooltips don't show reliably in the game, so we draw our own).
        _tip = new PanelContainer { TopLevel = true, Visible = false, ZIndex = 20, MouseFilter = Control.MouseFilterEnum.Ignore };
        GameStyle.UseTheme(_tip);
        _tip.AddThemeStyleboxOverride("panel", GameStyle.Tooltip() ?? GameStyle.Dropdown(12, 8)
            ?? MakeBox(new Color(0.08f, 0.09f, 0.11f, 0.97f), 4, 8));
        var tipBox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        tipBox.AddThemeConstantOverride("separation", 6);
        _tip.AddChild(tipBox);
        // Header like the game's tooltips: bold gold title over a thin divider.
        _tipTitle = new Label { MouseFilter = Control.MouseFilterEnum.Ignore };
        _tipTitle.AddThemeColorOverride("font_color", new Color(TipGold));
        _tipTitle.AddThemeFontSizeOverride("font_size", 16);
        if (GameStyle.BoldFont is { } titleFont) _tipTitle.AddThemeFontOverride("font", titleFont);
        tipBox.AddChild(_tipTitle);
        if (GameStyle.Divider is { } divider)
            tipBox.AddChild(new TextureRect { Texture = divider, ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.Scale, CustomMinimumSize = new Vector2(0, 2), MouseFilter = Control.MouseFilterEnum.Ignore });
        // Rich text: the game's task descriptions are BBCode with item icons.
        _tipLabel = new RichTextLabel { MouseFilter = Control.MouseFilterEnum.Ignore, BbcodeEnabled = true, FitContent = true,
            AutowrapMode = TextServer.AutowrapMode.Off, ScrollActive = false };
        foreach (var size in new[] { "normal_font_size", "bold_font_size", "italics_font_size", "bold_italics_font_size" })
            _tipLabel.AddThemeFontSizeOverride(size, 14);
        if (GameStyle.BoldFont is { } bodyFont) _tipLabel.AddThemeFontOverride("normal_font", bodyFont);
        _tipLabel.AddThemeColorOverride("default_color", new Color(TipText));
        _tipLabel.AddThemeConstantOverride("table_h_separation", 16);
        _tipLabel.AddThemeConstantOverride("table_v_separation", 4);
        tipBox.AddChild(_tipLabel);
        Layer.AddChild(_tip);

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
        MakeDraggable(title, _panel);
        // Keep the banner centred: equal flexible space on both sides, the close button on the right.
        var leftPad = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore };
        var rightPad = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseFilter = Control.MouseFilterEnum.Ignore };
        header.AddChild(new Control { CustomMinimumSize = new Vector2(32, 0), MouseFilter = Control.MouseFilterEnum.Ignore }); // balances the minimize button
        header.AddChild(leftPad);
        header.AddChild(titleBox);
        header.AddChild(rightPad);
        _minimize = GameStyle.Variation(new Button { Text = "–", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(32, 32), SizeFlagsVertical = Control.SizeFlags.ShrinkCenter }, GameStyle.SmallButton);
        _minimize.Pressed += () => SetMinimized(!_settings.Minimized);
        header.AddChild(_minimize);
        root.AddChild(header);

        // "New version available" notice: click to open the GitHub page, x to hide it for that version.
        _updateRow = new HBoxContainer { Visible = false };
        _updateRow.AddThemeConstantOverride("separation", 6);
        _updateLink = GameStyle.Variation(new Button { Flat = true, FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Alignment = HorizontalAlignment.Left, MouseDefaultCursorShape = Control.CursorShape.PointingHand }, GameStyle.SmallButton);
        _updateLink.Flat = true;
        _updateLink.AddThemeColorOverride("font_color", Accent);
        _updateLink.AddThemeColorOverride("font_hover_color", new Color(1f, 0.85f, 0.45f));
        _updateLink.Pressed += () => OS.ShellOpen(UpdateCheck.RepoUrl);
        _updateRow.AddChild(_updateLink);
        var hideUpdate = SmallButton("x", "", () =>
        {
            _settings.HiddenUpdate = UpdateCheck.NewerVersion;
            SaveSettings();
            _updateRow!.Visible = false;
        });
        _updateRow.AddChild(hideUpdate);
        root.AddChild(_updateRow);

        _status = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(PanelWidth - 40, 0) };
        _status.AddThemeColorOverride("font_color", Muted);
        root.AddChild(_status);

        // Estimated time for the rest of the queue (shown in both full and minimized views).
        _eta = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, Visible = false };
        _eta.MouseFilter = Control.MouseFilterEnum.Pass;
        _eta.AddThemeColorOverride("font_color", Muted);
        root.AddChild(_eta);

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
        _skill.ItemSelected += idx => { _target!.ClearQuery(); RefreshTargets(selectDefault: true); _settings.Skill = SelectedComponent?.Entity.Id; SaveSettings(); };
        pickRow.AddChild(_skill.Root);
        _target = new SearchDropdown(Layer, "Search recipes…", "What to do: type to search (e.g. \"earth\", \"rune\"). Locked entries can be queued; they're skipped until unlocked.");
        _target.Root.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _target.KeepQuery = true; // type "dawnsteel" once, then pick and add items one after another
        _target.AboutToPopup += () => RefreshTargets(selectDefault: false);
        _target.ItemSelected += _ => RefreshStopOptions();
        pickRow.AddChild(_target.Root);
        root.AddChild(pickRow);
        _fullOnly.Add(pickRow);

        // stop condition (same options as the game's crafting pages)
        var stopRow = new HBoxContainer();
        stopRow.AddThemeConstantOverride("separation", 6);
        stopRow.AddChild(new Label { Text = "Stop Condition:" });
        _stop = GameStyle.Variation(new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true }, GameStyle.LightDropdown);
        // Refresh the estimates in the list each time it opens (tasks and inventory change as you play).
        _stop.Pressed += UpdateStopEstimates;
        _stop.ItemSelected += _ => { ShowStopForm(); _settings.StopType = SelectedStop?.Key ?? "None"; SaveSettings(); };
        stopRow.AddChild(_stop);
        root.AddChild(stopRow);
        _fullOnly.Add(stopRow);

        _stopForm = new VBoxContainer();
        root.AddChild(_stopForm);
        _fullOnly.Add(_stopForm);

        _slayerBox = new VBoxContainer();
        root.AddChild(_slayerBox);
        _fullOnly.Add(_slayerBox);

        _selectedName = new Label { Text = "Selected: nothing yet", ClipText = true };
        _selectedName.AddThemeFontSizeOverride("font_size", 13);
        _selectedName.AddThemeColorOverride("font_color", Muted);
        root.AddChild(_selectedName);
        _fullOnly.Add(_selectedName);

        var addRow = _addRow = new HBoxContainer();
        addRow.AddThemeConstantOverride("separation", 6);
        // "Add to start" puts the entry where the queue goes next (after the running entry, or first
        // when stopped); the green button adds to the end.
        // Two equal buttons; the picked recipe is named on the line above them.
        _addStart = GameStyle.Variation(new Button { Text = "Add to start", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None }, GameStyle.GreenButton);
        _addStart.Pressed += () => AddPressed(atStart: true);
        addRow.AddChild(_addStart);
        _add = GameStyle.Variation(new Button { Text = "Add to end", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None }, GameStyle.GreenButton);
        _add.Pressed += () => AddPressed(atStart: false);
        addRow.AddChild(_add);
        root.AddChild(addRow);

        // Edit mode replaces the add buttons.
        _editRow = new HBoxContainer { Visible = false };
        _editRow.AddThemeConstantOverride("separation", 6);
        var saveEdit = GameStyle.Variation(new Button { Text = "Save changes", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None }, GameStyle.GreenButton);
        saveEdit.Pressed += SaveEditPressed;
        _editRow.AddChild(saveEdit);
        var cancelEdit = GameStyle.Variation(new Button { Text = "Cancel", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, FocusMode = Control.FocusModeEnum.None }, GameStyle.CancelButton);
        cancelEdit.Pressed += () => EndEdit();
        _editRow.AddChild(cancelEdit);
        root.AddChild(_editRow);

        // Draft banner: shown while a saved queue is being built (the list below is the draft).
        _draftBanner = new VBoxContainer { Visible = false };
        _draftBanner.AddThemeConstantOverride("separation", 4);
        var draftTop = new HBoxContainer();
        draftTop.AddThemeConstantOverride("separation", 6);
        var draftTitle = new Label { Text = "Building saved queue:" };
        draftTitle.AddThemeColorOverride("font_color", Accent);
        draftTop.AddChild(draftTitle);
        _draftName = new LineEdit { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MaxLength = 60, PlaceholderText = "Name…" };
        draftTop.AddChild(_draftName);
        _draftBanner.AddChild(draftTop);
        var draftButtons = new HBoxContainer();
        draftButtons.AddThemeConstantOverride("separation", 6);
        _draftLoop = new CheckBox { Text = "Loop", FocusMode = Control.FocusModeEnum.None };
        _draftLoop.Toggled += on => { _manager.SetDraftLoop(on); _draftDirty = true; };
        draftButtons.AddChild(_draftLoop);
        var draftHint = new Label { Text = "The running queue isn't affected.", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
        draftHint.AddThemeFontSizeOverride("font_size", 12);
        draftHint.AddThemeColorOverride("font_color", Muted);
        draftButtons.AddChild(draftHint);
        var draftSave = GameStyle.Variation(new Button { Text = "Save", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(80, 0) }, GameStyle.GreenButton);
        draftSave.Pressed += SaveDraftPressed;
        draftButtons.AddChild(draftSave);
        _draftClose = GameStyle.Variation(new Button { Text = "Close", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(84, 0) }, GameStyle.CancelButton);
        _draftClose.Pressed += CloseDraftPressed;
        draftButtons.AddChild(_draftClose);
        _draftBanner.AddChild(draftButtons);
        root.AddChild(_draftBanner);

        // list
        var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(0, 360), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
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
            Text = EmptyText,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        _empty.AddThemeColorOverride("font_color", Muted);

        // footer
        var footer = new HBoxContainer();
        footer.AddThemeConstantOverride("separation", 6);
        _startPause = GameStyle.Variation(new Button { Text = "Start", CustomMinimumSize = new Vector2(90, 0), FocusMode = Control.FocusModeEnum.None }, GameStyle.Button);
        _startPause.Pressed += () => { if (_manager.Running) _manager.Pause(); else _manager.Start(); };
        footer.AddChild(_startPause);
        _skip = GameStyle.Variation(new Button { Text = "Skip", FocusMode = Control.FocusModeEnum.None }, GameStyle.Button);
        _skip.Pressed += () => _manager.Skip();
        footer.AddChild(_skip);
        _loop = new CheckBox { Text = "Loop", FocusMode = Control.FocusModeEnum.None };
        _loop.Toggled += on => _manager.SetLoop(on);
        footer.AddChild(_loop);
        footer.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        _savedToggle = GameStyle.Variation(new Button { Text = "Saved…", FocusMode = Control.FocusModeEnum.None, ToggleMode = true }, GameStyle.Button);
        _savedToggle.Toggled += on => { _savedBox!.Visible = on; if (on) RefreshSavedList(); };
        footer.AddChild(_savedToggle);
        _clear = GameStyle.Variation(new Button { Text = "Clear", FocusMode = Control.FocusModeEnum.None }, GameStyle.CancelButton);
        _clear.Pressed += () => _manager.Clear();
        footer.AddChild(_clear);
        root.AddChild(footer);

        // Saved queues (shown with the "Saved…" button): save the current queue under a name, or load one.
        _savedBox = new VBoxContainer { Visible = false };
        _savedBox.AddThemeConstantOverride("separation", 6);
        var saveRow = new HBoxContainer();
        saveRow.AddThemeConstantOverride("separation", 6);
        _saveName = new LineEdit { PlaceholderText = "Name for this queue…", SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MaxLength = 60 };
        _saveName.TextSubmitted += _ => SaveCurrentQueue();
        saveRow.AddChild(_saveName);
        var saveButton = GameStyle.Variation(new Button { Text = "Save", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(80, 0) }, GameStyle.GreenButton);
        saveButton.Pressed += SaveCurrentQueue;
        saveRow.AddChild(saveButton);
        // New: build a saved queue from scratch without touching the running one.
        var newButton = GameStyle.Variation(new Button { Text = "New", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(70, 0) }, GameStyle.Button);
        newButton.TooltipText = "Build a new saved queue with this name. The running queue isn't affected.";
        newButton.Pressed += NewDraftPressed;
        saveRow.AddChild(newButton);
        _savedBox.AddChild(saveRow);

        var loadRow = new HBoxContainer();
        loadRow.AddThemeConstantOverride("separation", 6);
        _savedList = GameStyle.Variation(new OptionButton { FocusMode = Control.FocusModeEnum.None, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true }, GameStyle.LightDropdown);
        _savedList.ItemSelected += idx => { _saveName.Text = _savedList.GetItemText((int)idx); DisarmDelete(); };
        loadRow.AddChild(_savedList);
        var loadButton = GameStyle.Variation(new Button { Text = "Load", FocusMode = Control.FocusModeEnum.None }, GameStyle.Button);
        loadButton.Pressed += () => { if (SelectedSaved() is { } name) Flash(_manager.LoadSavedQueue(name, append: false)); };
        loadRow.AddChild(loadButton);
        var appendButton = GameStyle.Variation(new Button { Text = "Append", FocusMode = Control.FocusModeEnum.None }, GameStyle.Button);
        appendButton.Pressed += () => { if (SelectedSaved() is { } name) Flash(_manager.LoadSavedQueue(name, append: true)); };
        loadRow.AddChild(appendButton);
        _deleteSaved = GameStyle.Variation(new Button { Text = "Delete", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(84, 0) }, GameStyle.CancelButton);
        _deleteSaved.Pressed += DeleteSelectedSaved;
        loadRow.AddChild(_deleteSaved);
        _savedBox.AddChild(loadRow);
        root.AddChild(_savedBox);

        var hint = new Label { Text = $"Action Queue v{ModEntry.Version}  ·  starting another action by hand pauses the queue", AutowrapMode = TextServer.AutowrapMode.WordSmart };
        hint.AddThemeFontSizeOverride("font_size", 12);
        hint.AddThemeColorOverride("font_color", new Color(Muted, 0.6f));
        root.AddChild(hint);
        _fullOnly.Add(hint);
        _fullOnly.Add(_loop);
        _fullOnly.Add(_clear);
        _fullOnly.Add(_savedToggle);

        ApplyMinimized();
    }

    /// <summary>Minimized: just the title, status, current progress and Pause/Skip.</summary>
    public void SetMinimized(bool minimized, bool persist = true)
    {
        _settings.Minimized = minimized;
        if (persist) SaveSettings();
        ApplyMinimized();
        _seenRevision = -1;
        if (!minimized) _rowsSignature = "\u0001";
    }

    private void ApplyMinimized()
    {
        bool min = _settings.Minimized;
        if (min) { _skill.Close(revert: true); _target.Close(revert: true); }
        foreach (var c in _fullOnly) c.Visible = !min;
        ApplyChrome();
        _minimize.Text = min ? "+" : "–";
        _panel.CustomMinimumSize = new Vector2(min ? 360 : PanelWidth, 0);
        _status.CustomMinimumSize = new Vector2(min ? 320 : PanelWidth - 40, 0);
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
        _targetNames.Clear();
        _target.Clear();
        var comp = SelectedComponent;
        var adapter = comp != null ? Adapters.For(comp) : null;
        if (comp == null || adapter == null) return;
        // Completion log: each product gets the game's check (found) or cross (not found yet).
        GamesByMalcs.Melvor2.Components.ItemCompletion.ItemCompletionComponent? log = null;
        GamesByMalcs.Melvor2.Components.EnemyCompletion.EnemyCompletionComponent? enemyLog = null;
        try
        {
            var completion = _manager.BoundGame?.Entities.GetAllObjects()
                .OfType<GamesByMalcs.Melvor2.Entities.CompletionLog.CompletionLogEntity>().FirstOrDefault();
            log = completion?.ItemCompletion;
            enemyLog = completion?.EnemyCompletion;
        }
        catch (Exception) { /* indicator is optional */ }

        int firstUnlocked = -1;
        foreach (var t in adapter.AllTargets(comp))
        {
            var availability = Adapters.GetAvailability(adapter, t);
            if (availability == Adapters.Availability.Hidden) continue;
            string name = adapter.Name(t);
            bool isNew = false, tracked = false;
            if (t is CombatTarget ct)
            {
                // Monsters: the Completion Log's enemy entry (killed before or not).
                if (enemyLog != null && ct.Kind == CombatKind.Monster && !ct.Enemy!.IgnoreCompletion)
                {
                    try { isNew = !enemyLog.IsEnemyComplete(ct.Enemy); tracked = true; } catch (Exception) { }
                }
            }
            else if (log != null && Estimator.ProductItem(adapter, t) is { IgnoreCompletion: false } product)
            {
                try { isNew = !log.IsItemFound(product); tracked = true; } catch (Exception) { }
            }
            string label = name + (availability == Adapters.Availability.Locked ? "  (locked)" : "");
            var icon = adapter.Describe(t)?.Icon;
            _target.AddIconItem(icon, label, dimmed: availability == Adapters.Availability.Locked, found: tracked ? !isNew : null);
            _targetNames.Add(name);
            if (availability == Adapters.Availability.Unlocked && firstUnlocked < 0) firstUnlocked = _targets.Count;
            _targets.Add(t);
        }

        // Default: what the skill is doing or has selected in its own UI, else the first unlocked entry.
        object? preferred = _preferTarget
            ?? keep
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
        // The search box keeps the search text, so the Add button names what will be added.
        string? name = _target.Selected >= 0 && _target.Selected < _targetNames.Count ? _targetNames[_target.Selected] : null;
        _selectedName.Text = name != null ? $"Selected: {name}" : "Selected: nothing yet";
        if (_editing != null) _selectedName.Text = $"Editing: {_editing.Label}  →  {name ?? "nothing"}";
        if (!force && ReferenceEquals(_stopFor.component, comp) && ReferenceEquals(_stopFor.target, target)) return;
        _stopFor = (comp, target);
        BuildSlayerRules(target as CombatTarget);
        // Picked mastery tasks belong to one recipe.
        _chosenTasks.Clear();
        if (_preferTasks != null) _chosenTasks.UnionWith(_preferTasks);

        // Remember what the user had so it carries over to the new recipe.
        var previous = SelectedStop;
        (double amount, string? itemId)? previousValues = previous?.Option != null ? StopOptions.Extract(previous.Option) : null;
        string wantedKey = _preferStop?.key ?? previous?.Key ?? _settings.StopType;

        _stopEntries.Clear();
        _stop.Clear();
        _stopEntries.Add(new StopEntry("None", "None (until it stops)", StopKind.UntilStopped, null));
        if (comp != null && target != null)
        {
            var options = StopOptions.Build(comp, target);
            foreach (var o in options)
                _stopEntries.Add(new StopEntry(StopOptions.TypeKey(o), StopOptions.Label(o), StopKind.GameOption, o));
            if (!options.Any(o => o is GamesByMalcs.Melvor2.Components.ActionUntilX.BaseRecipeCreationsStopOption))
                _stopEntries.Add(new StopEntry("Actions", Adapters.For(comp)?.CountLabel(target) ?? "Actions Performed", StopKind.Actions, null));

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
                    if (done < tasks.Count)
                        _stopEntries.Add(new StopEntry("MasteryChosen", "Specific Mastery Tasks…", StopKind.MasteryChosen, null));
                }
            }
        }
        if (comp != null && target != null)
        {
            // Potions, oven mitts, bait...: what this skill is using up right now.
            var used = Consumables.InUse(comp, target);
            foreach (var item in used)
                _stopEntries.Add(new StopEntry(ConsumablePrefix + item.Id,
                    $"Until {item.DisplayName.GetPluralText(1)} runs out ({Consumables.Left(comp, target, item):N0} left)", StopKind.Consumable, null));
            if (used.Count > 1)
                _stopEntries.Add(new StopEntry(ConsumablePrefix + Consumables.Any, "Until any consumable runs out", StopKind.Consumable, null));
        }
        if (target is not CombatTarget) // combat: kills, levels and drops only
            _stopEntries.Add(new StopEntry("Minutes", "Time (minutes)", StopKind.Minutes, null));
        foreach (var e in _stopEntries) _stop.AddItem(e.Label);
        UpdateStopEstimates();

        int idx = _stopEntries.FindIndex(e => e.Key == wantedKey);
        _stop.Selected = Math.Max(0, idx);
        if (_preferStop is { } pref && SelectedStop is { } chosen && chosen.Key == pref.key)
        {
            // Editing an entry: its own values.
            if (chosen.Option is { } o) { if (!StopOptions.Apply(o, pref.amount, pref.itemId)) StopOptions.Apply(o, pref.amount, null); }
            else if (chosen.Kind == StopKind.Actions) _settings.Actions = pref.amount;
            else if (chosen.Kind == StopKind.Minutes) _settings.Minutes = pref.amount;
        }
        else if (SelectedStop?.Option is { } option && previousValues is { } v && previous!.Key == SelectedStop.Key)
        {
            if (!StopOptions.Apply(option, v.amount, v.itemId)) StopOptions.Apply(option, v.amount, null);
        }
        ShowStopForm();
    }

    /// <summary>
    /// Adds "· ~2h 10m until out of materials" to None: how long the picked recipe would run if started
    /// now. (The mastery stops show their times in the task table under the dropdown instead.)
    /// </summary>
    private void UpdateStopEstimates()
    {
        var comp = SelectedComponent;
        var target = SelectedTarget;
        for (int i = 0; i < _stopEntries.Count && i < _stop.ItemCount; i++)
        {
            var entry = _stopEntries[i];
            string text = entry.Label;
            if (comp != null && target != null && entry.Kind == StopKind.UntilStopped)
            {
                Eta? eta = null;
                try { eta = _manager.PreviewEta(comp, target, new StopChoice(entry.Kind, 0, null, null, null)); }
                catch (Exception) { /* best effort */ }
                if (eta is { Kind: EtaKind.Known } known)
                    text += $"  ·  {known.Short()} until out of materials";
            }
            else if (comp != null && target != null && entry.Kind == StopKind.Consumable)
            {
                Eta? eta = null;
                try { eta = _manager.PreviewEta(comp, target, new StopChoice(StopKind.Consumable, 0, null, entry.Key[ConsumablePrefix.Length..], null)); }
                catch (Exception) { /* best effort */ }
                if (eta is { Kind: EtaKind.Known } known) text += $"  ·  {known.Short()}";
            }
            if (_stop.GetItemText(i) != text) _stop.SetItemText(i, text);
        }
    }

    /// <summary>Shows the settings for the selected stop condition: the game's own form, or a number box.</summary>
    private void ShowStopForm()
    {
        foreach (var child in _stopForm.GetChildren())
        {
            _stopForm.RemoveChild(child);
            child.QueueFree();
        }
        _stopTasks = null;
        _taskGrid = null;
        _chosenSummary = null;
        _taskRows.Clear();
        var stop = SelectedStop;
        if (stop == null) return;

        if (stop.Kind == StopKind.MasteryChosen)
        {
            // A checklist of the recipe's unfinished tasks: the entry runs until every ticked one is done.
            var list = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            _chosenSummary = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
            _chosenSummary.AddThemeFontSizeOverride("font_size", 13);
            _chosenSummary.AddThemeColorOverride("font_color", Muted);
            list.AddChild(_chosenSummary);
            _taskGrid = new GridContainer { Columns = 4, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            _taskGrid.AddThemeConstantOverride("h_separation", 10);
            _taskGrid.AddThemeConstantOverride("v_separation", 2);
            list.AddChild(_taskGrid);
            var box = new PanelContainer();
            if (GameStyle.Inner() is { } inner) box.AddThemeStyleboxOverride("panel", inner);
            box.AddChild(list);
            _stopForm.AddChild(box);
            RefreshStopTasks();
            return;
        }

        if (stop.Kind is StopKind.MasteryTask or StopKind.MasteryTasks)
        {
            // The recipe's tasks with progress and estimates, like the queue row's hover box.
            _stopTasks = new RichTextLabel { BbcodeEnabled = true, FitContent = true, ScrollActive = false,
                AutowrapMode = TextServer.AutowrapMode.Off, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            foreach (var size in new[] { "normal_font_size", "bold_font_size" }) _stopTasks.AddThemeFontSizeOverride(size, 13);
            _stopTasks.AddThemeColorOverride("default_color", new Color(TipText));
            _stopTasks.AddThemeConstantOverride("table_h_separation", 14);
            _stopTasks.AddThemeConstantOverride("table_v_separation", 3);
            var box = new PanelContainer();
            if (GameStyle.Inner() is { } inner) box.AddThemeStyleboxOverride("panel", inner);
            box.AddChild(_stopTasks);
            _stopForm.AddChild(box);
            RefreshStopTasks();
            return;
        }

        if (stop.Option != null)
        {
            try
            {
                // Creating the form applies the game's limit to the amount (e.g. "owned + 1"); remember
                // the chosen amount and put it back once the limit is lifted.
                var (amount, itemId) = StopOptions.Extract(stop.Option);
                var form = stop.Option.CreateSettingsForm();
                _stopForm.AddChild(form);
                Uncap(form);
                if (stop.Option is GamesByMalcs.Melvor2.Components.ActionUntilX.ItemCurrencyQuantityStopOption
                    && Math.Abs(StopOptions.Extract(stop.Option).amount - amount) > 0.5)
                    StopOptions.Apply(stop.Option, amount, itemId);
            }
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
            case { Kind: StopKind.Consumable }:
            {
                string id = stop.Key[ConsumablePrefix.Length..];
                string? name = id == Consumables.Any ? null : Consumables.Find(id)?.DisplayName.GetPluralText(1);
                return new StopChoice(StopKind.Consumable, 0, null, id, name);
            }
            case { Kind: StopKind.MasteryChosen }:
                if (_chosenTasks.Count == 0) { problem = "Tick at least one mastery task."; return null; }
                return new StopChoice(stop.Kind, 0, null, null, null) { TaskIds = _chosenTasks.ToList() };
        }
        var option = stop.Option!;
        // Owned/remaining targets may be "already reached" right now and still make sense later in the
        // queue (earlier entries use or make the item); the entry is re-checked when its turn comes.
        bool quantityTarget = option is GamesByMalcs.Melvor2.Components.ActionUntilX.ItemCurrencyQuantityStopOption q && (q.IsItemSelected || q.IsCurrencySelected);
        if (!option.IsConfigurationValid && !quantityTarget) { problem = $"\"{stop.Label}\" is already reached or not set up."; return null; }
        var (amount, itemId) = StopOptions.Extract(option);
        return new StopChoice(StopKind.GameOption, amount, stop.Key, itemId, StopOptions.Describe(option));
    }

    /// <summary>What the picker describes now (skill, target, stop with slayer rules), or null after flashing why not.</summary>
    private (GamesByMalcs.Melvor2.Components.Actions.ActionComponent comp, object target, StopChoice choice)? PickedEntry()
    {
        if (SelectedComponent is not { } comp || SelectedTarget is not { } target) { Flash("Pick a skill and a target first."); return null; }
        CommitTypedValues(_stopForm);
        SyncOptionAmount();
        var choice = CurrentStopChoice(out var problem);
        if (choice == null) { Flash(problem ?? "Invalid stop condition."); return null; }
        if (target is CombatTarget { Kind: CombatKind.Slayer } slayer && RulesFor(slayer) is { IsEmpty: false } rules)
            choice = choice with { Slayer = rules };
        return (comp, target, choice);
    }

    /// <summary>Loads a queue entry into the picker for editing (row click).</summary>
    private void BeginEdit(int index)
    {
        QueueEntry? entry;
        lock (_manager.Sync)
        {
            var list = DraftView ? _manager.DraftEntries : _manager.Entries;
            entry = index >= 0 && index < list.Count ? list[index] : null;
        }
        if (entry == null) return;
        if (!entry.IsResolved) { Flash("This entry's skill or target isn't available in this save, so it can't be edited."); return; }
        int skill = _skills.FindIndex(c => ReferenceEquals(c, entry.Component));
        if (skill < 0) { Flash("This entry's skill isn't in the picker."); return; }
        _editing = entry;
        _skill.Close(revert: true);
        _target.Close(revert: true);
        _target.ClearQuery();
        _preferTarget = entry.Target;
        _preferStop = (entry.Kind switch
        {
            StopKind.UntilStopped => "None",
            StopKind.Actions => "Actions",
            StopKind.Minutes => "Minutes",
            StopKind.MasteryTask => "MasteryTask",
            StopKind.MasteryTasks => "MasteryTasks",
            StopKind.MasteryChosen => "MasteryChosen",
            StopKind.Consumable => ConsumablePrefix + entry.ItemId,
            _ => entry.OptionType ?? "None",
        }, entry.Amount, entry.ItemId);
        _preferTasks = entry.TaskIds;
        // The checklist shows the entry's own slayer rules (they become the remembered picks for that master).
        if (entry.Target is CombatTarget { Kind: CombatKind.Slayer } slayer)
            _settings.SlayerRules[slayer.Master!.Data.Id] = entry.Slayer?.Copy() ?? new SlayerRules();
        try
        {
            _skill.Selected = skill;
            RefreshTargets(selectDefault: false);
            RefreshStopOptions(force: true);
        }
        finally { _preferTarget = null; _preferStop = null; _preferTasks = null; }
        ApplyEditMode();
        Flash(ReferenceEquals(SelectedTarget, entry.Target)
            ? $"Editing {index + 1}. {entry.Label}: change it above, then press Save changes."
            : $"Editing {index + 1}. {entry.Label}: its target isn't in the list right now, so pick one above.");
    }

    private void EndEdit(string? message = null)
    {
        _editing = null;
        ApplyEditMode();
        try { RefreshStopOptions(force: true); } catch (Exception) { /* back to the "Selected: …" line; best effort */ }
        if (message != null) Flash(message);
    }

    private const string ConsumablePrefix = "Consumable:";

    private const string EmptyText = "The queue is empty.\n\n1. Pick a skill and what to do above.\n2. Pick a stop condition and press \"Add to end\" (or \"Add to start\"). Nothing is interrupted.\n3. Repeat, then press Start.";

    private void ApplyEditMode()
    {
        ApplyChrome();
        _seenRevision = -1; // redraw the rows (edit marker)
    }

    /// <summary>Which controls show: add or edit buttons, and the draft banner instead of the live queue's Clear/Saved…/Loop.</summary>
    private void ApplyChrome()
    {
        bool min = _settings.Minimized;
        bool draft = !min && _manager.HasDraft;
        _addRow.Visible = !min && _editing == null;
        _editRow.Visible = !min && _editing != null;
        _draftBanner.Visible = draft;
        _clear.Visible = !min && !draft;
        _loop.Visible = !min && !draft;
        _savedToggle.Visible = !min && !draft;
        _savedBox.Visible = !min && !draft && _savedToggle.ButtonPressed;
        Callable.From(() => _panel.ResetSize()).CallDeferred();
    }

    // ------------------------------------------------------------------ draft

    private void NewDraftPressed()
    {
        string name = _saveName.Text.Trim();
        string result = _manager.NewDraft(name);
        Flash(result);
        if (!_manager.HasDraft) return;
        _saveName.ReleaseFocus();
        _savedToggle.ButtonPressed = false;
        _draftDirty = false;
        SyncDraftView();
    }

    private void SaveDraftPressed()
    {
        string name = _draftName.Text.Trim();
        string result = _manager.SaveDraft(name);
        Flash(result);
        if (result.StartsWith("Saved") || result.StartsWith("Updated")) { _draftDirty = false; RefreshSavedList(select: name); }
        _draftName.ReleaseFocus();
    }

    /// <summary>Close discards the draft; with unsaved changes it needs a second click within 3 s.</summary>
    private void CloseDraftPressed()
    {
        if (_draftDirty && _manager.DraftEntries.Count > 0 && Time.GetTicksMsec() > _closeArmedUntil)
        {
            _closeArmedUntil = Time.GetTicksMsec() + 3000;
            _draftClose.Text = "Discard?";
            Flash("Unsaved changes: press again to discard them, or Save first.");
            return;
        }
        _closeArmedUntil = 0;
        _draftClose.Text = "Close";
        _manager.CloseDraft();
        SyncDraftView();
        Flash("Closed the saved queue. Back to the running queue.");
    }

    /// <summary>Switches the list and controls between the live queue and the draft when that changes.</summary>
    private void SyncDraftView()
    {
        bool view = DraftView;
        if (view == _draftView) return;
        _draftView = view;
        if (_editing != null) { _editing = null; RefreshStopOptions(force: true); }
        _empty.Text = view
            ? "This saved queue is empty.\n\nPick a skill and what to do above, then press \"Add to end\". Press Save when it's ready; the running queue isn't affected."
            : EmptyText;
        if (view)
        {
            _draftName.Text = _manager.DraftName;
            _draftLoop.SetPressedNoSignal(_manager.DraftLoop);
        }
        ApplyChrome();
        _rowsSignature = "\u0001";
        _seenRevision = -1;
    }

    private void SaveEditPressed()
    {
        if (_editing is not { } entry) return;
        if (PickedEntry() is not { } picked) return;
        string result;
        if (DraftView) { result = _manager.DraftReplace(entry, picked.comp, picked.target, picked.choice); _draftDirty = true; }
        else result = _manager.ReplaceEntry(entry, picked.comp, picked.target, picked.choice);
        EndEdit(result);
    }

    private void AddPressed(bool atStart)
    {
        if (PickedEntry() is not { } picked) return;
        var (comp, target, choice) = picked;
        if (DraftView)
        {
            Flash(_manager.DraftAdd(comp, target, choice, atStart));
            _draftDirty = true;
            return;
        }
        string added = _manager.AddTarget(comp, target, choice, atStart);
        if (SelectedStop?.Option is { IsConfigurationValid: false })
            added += ". Already met right now: it runs only if earlier entries change that, otherwise it's skipped.";
        Flash(added);
    }

    private SlayerRules RulesFor(CombatTarget slayer)
    {
        string id = slayer.Master!.Data.Id;
        if (!_settings.SlayerRules.TryGetValue(id, out var rules)) _settings.SlayerRules[id] = rules = new SlayerRules();
        return rules;
    }

    /// <summary>
    /// Slayer targets: a checklist of the master's monsters. "Don't fight" rerolls a task for that monster,
    /// "Extend" extends its task (both cost the master's currency). Picks are remembered per master.
    /// </summary>
    private void BuildSlayerRules(CombatTarget? target)
    {
        foreach (var child in _slayerBox.GetChildren())
        {
            _slayerBox.RemoveChild(child);
            child.QueueFree();
        }
        if (target is not { Kind: CombatKind.Slayer } slayer) return;
        var rules = RulesFor(slayer);
        var master = slayer.Master!;

        var title = new Label { Text = "Slayer tasks for these monsters:", AutowrapMode = TextServer.AutowrapMode.WordSmart };
        title.AddThemeFontSizeOverride("font_size", 13);
        title.AddThemeColorOverride("font_color", Muted);
        _slayerBox.AddChild(title);

        var grid = new GridContainer { Columns = 3, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        grid.AddThemeConstantOverride("h_separation", 12);
        var scroll = new ScrollContainer
        {
            CustomMinimumSize = new Vector2(0, 150),
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        };
        var box = new PanelContainer();
        if (GameStyle.Inner() is { } inner) box.AddThemeStyleboxOverride("panel", inner);
        scroll.AddChild(grid);
        box.AddChild(scroll);
        _slayerBox.AddChild(box);

        foreach (var enemy in CombatAdapter.MasterEnemies(master))
        {
            if (enemy.DisplayRequirements is { AreMet: false }) continue; // the game hides these too
            bool blocked = master.IsEnemyBlocked(enemy);
            if (!blocked && !CombatAdapter.CanBeTask(master, enemy)) continue; // demo-locked: not in this version
            var nameRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            nameRow.AddChild(new TextureRect { Texture = ((GamesByMalcs.Melvor2.Data.IDescribedObject)enemy).Icon, CustomMinimumSize = new Vector2(22, 22),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered });
            var nameLabel = new Label { Text = enemy.DisplayName.Text + (blocked ? "  (blocked)" : ""), ClipText = true, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            if (blocked) nameLabel.AddThemeColorOverride("font_color", Muted);
            nameRow.AddChild(nameLabel);
            grid.AddChild(nameRow);
            if (blocked)
            {
                // Blocked monsters are never given as tasks: listed for reference, nothing to choose.
                grid.AddChild(new Control());
                grid.AddChild(new Control());
                continue;
            }

            string id = enemy.Id;
            var skip = new CheckBox { Text = "Don't fight", ButtonPressed = rules.Skip.Contains(id), FocusMode = Control.FocusModeEnum.None };
            var extend = new CheckBox { Text = "Extend", ButtonPressed = rules.Extend.Contains(id), FocusMode = Control.FocusModeEnum.None, Disabled = skip.ButtonPressed };
            skip.Toggled += on =>
            {
                rules.Skip.Remove(id);
                if (on) { rules.Skip.Add(id); rules.Extend.Remove(id); extend.SetPressedNoSignal(false); }
                extend.Disabled = on;
                SaveSettings();
            };
            extend.Toggled += on =>
            {
                rules.Extend.Remove(id);
                if (on) rules.Extend.Add(id);
                SaveSettings();
            };
            grid.AddChild(skip);
            grid.AddChild(extend);
        }

        var cost = new Label
        {
            Text = $"Rerolls cost {Money(master.Stats.RerollCost.Value)}, extending costs {Money(master.Stats.ExtensionCost.Value)}. "
                 + "Without enough, the entry is skipped (reroll) or the task runs at normal length (extend).",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        cost.AddThemeFontSizeOverride("font_size", 12);
        cost.AddThemeColorOverride("font_color", new Color(Muted, 0.8f));
        _slayerBox.AddChild(cost);
    }

    private static string Money(GamesByMalcs.Melvor2.Data.Currencies.CurrencyQuantity q)
        => $"{q.Quantity:N0} {q.Currency.DisplayName.Text}";

    /// <summary>
    /// The game's quantity boxes only take a typed number on Enter or when editing ends, and the Add
    /// button doesn't take focus. Commit whatever is typed so "115" isn't read as the old value.
    /// </summary>
    private static void CommitTypedValues(Node node)
    {
        foreach (var child in node.GetChildren())
        {
            if (child is SpinBox spin)
            {
                try { spin.Apply(); } catch (Exception) { }
                spin.GetLineEdit()?.ReleaseFocus();
            }
            CommitTypedValues(child);
        }
    }

    /// <summary>
    /// Safety net: if the game's form has one number box and the stop option still holds a different
    /// amount (the form didn't pass the edit on), write the box's value into the option directly.
    /// </summary>
    private void SyncOptionAmount()
    {
        if (SelectedStop?.Option is not { } option) return;
        var spins = new List<SpinBox>();
        void Find(Node n) { foreach (var c in n.GetChildren()) { if (c is SpinBox sb) spins.Add(sb); Find(c); } }
        Find(_stopForm);
        if (spins.Count != 1) return;
        var (amount, itemId) = StopOptions.Extract(option);
        double shown = spins[0].Value;
        if (Math.Abs(amount - shown) > 0.5)
        {
            ModEntry.Log($"Stop option held {amount}, box shows {shown}: using the box.");
            StopOptions.Apply(option, shown, itemId);
        }
    }

    /// <summary>Starts the once-per-start version check and shows the notice when a newer version exists.</summary>
    private void UpdateNotice()
    {
        if (!_settings.CheckForUpdates) { _updateRow.Visible = false; return; }
        UpdateCheck.StartOnce();
        string? newer = UpdateCheck.NewerVersion;
        bool show = newer != null && newer != _settings.HiddenUpdate;
        if (show) _updateLink.Text = $"Action Queue v{newer} is available on GitHub (you have v{ModEntry.Version})";
        if (_updateRow.Visible != show) _updateRow.Visible = show;
    }

    /// <summary>Fills the picker's mastery task table (called on change and about once a second).</summary>
    private void RefreshStopTasks()
    {
        if (_taskGrid != null) { RefreshTaskChecklist(); return; }
        if (_stopTasks == null || SelectedStop is not { } stop || SelectedComponent is not { } comp || SelectedTarget is not { } target) return;
        _stopTasksAt = Time.GetTicksMsec();
        List<TaskLine> lines;
        try { lines = _manager.PreviewTasks(comp, target, stop.Kind); }
        catch (Exception) { lines = new(); }
        string text = lines.Count > 0 ? TasksBbcode(lines) : $"[color={TipDim}]No unfinished Mastery Guild tasks for this recipe.[/color]";
        if (_stopTasks.Text != text) _stopTasks.Text = text;
    }

    /// <summary>Fills or updates the "Specific Mastery Tasks" checklist (rows are rebuilt only when the task list changes).</summary>
    private void RefreshTaskChecklist()
    {
        if (_taskGrid == null || SelectedComponent is not { } comp || SelectedTarget is not { } target) return;
        _stopTasksAt = Time.GetTicksMsec();
        List<TaskLine> lines;
        try { lines = _manager.PreviewTasks(comp, target, StopKind.MasteryChosen).Where(l => l.Id.Length > 0).ToList(); }
        catch (Exception) { lines = new(); }

        if (lines.Count != _taskRows.Count || lines.Any(l => !_taskRows.ContainsKey(l.Id)))
        {
            foreach (var child in _taskGrid.GetChildren())
            {
                _taskGrid.RemoveChild(child);
                child.QueueFree();
            }
            _taskRows.Clear();
            _chosenTasks.IntersectWith(lines.Select(l => l.Id)); // finished tasks drop out
            foreach (var line in lines)
            {
                string id = line.Id;
                var check = new CheckBox { ButtonPressed = _chosenTasks.Contains(id), FocusMode = Control.FocusModeEnum.None };
                check.Toggled += on =>
                {
                    if (on) _chosenTasks.Add(id); else _chosenTasks.Remove(id);
                    UpdateChosenSummary();
                };
                _taskGrid.AddChild(check);
                var name = new RichTextLabel { BbcodeEnabled = true, FitContent = true, ScrollActive = false, Text = line.Bbcode,
                    AutowrapMode = TextServer.AutowrapMode.Off, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                    SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
                foreach (var size in new[] { "normal_font_size", "bold_font_size" }) name.AddThemeFontSizeOverride(size, 13);
                name.AddThemeColorOverride("default_color", new Color(TipText));
                // Clicking the text ticks the box too.
                name.GuiInput += ev =>
                {
                    if (ev is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true }) check.ButtonPressed = !check.ButtonPressed;
                };
                _taskGrid.AddChild(name);
                var progress = new Label { HorizontalAlignment = HorizontalAlignment.Right };
                progress.AddThemeFontSizeOverride("font_size", 13);
                progress.AddThemeColorOverride("font_color", new Color(TipDim));
                _taskGrid.AddChild(progress);
                var eta = new Label();
                eta.AddThemeFontSizeOverride("font_size", 13);
                _taskGrid.AddChild(eta);
                _taskRows[id] = (progress, eta);
            }
        }

        foreach (var line in lines)
        {
            var (progress, eta) = _taskRows[line.Id];
            if (progress.Text != line.Progress) progress.Text = line.Progress;
            if (eta.Text != line.Eta) eta.Text = line.Eta;
            eta.AddThemeColorOverride("font_color", new Color(line.OutOfMaterials ? TipRed : TipGold));
        }
        UpdateChosenSummary(lines.Count);
    }

    /// <summary>"2 of 5 tasks ticked · ~2h 10m for all" above the checklist.</summary>
    private void UpdateChosenSummary(int? total = null)
    {
        if (_chosenSummary == null) return;
        total ??= _taskRows.Count;
        string text;
        if (total == 0) text = "No unfinished Mastery Guild tasks for this recipe.";
        else if (_chosenTasks.Count == 0) text = "Tick the tasks to finish before the queue moves on:";
        else
        {
            text = $"{_chosenTasks.Count} of {total} task{(total == 1 ? "" : "s")} ticked";
            Eta? eta = null;
            if (SelectedComponent is { } comp && SelectedTarget is { } target)
            {
                try { eta = _manager.PreviewEta(comp, target, new StopChoice(StopKind.MasteryChosen, 0, null, null, null) { TaskIds = _chosenTasks.ToList() }); }
                catch (Exception) { /* best effort */ }
            }
            text += eta is { Kind: EtaKind.Known } known ? $"  ·  {known.Short()} for all ticked" : "  ·  run until all ticked are done";
        }
        if (_chosenSummary.Text != text) _chosenSummary.Text = text;
    }

    /// <summary>
    /// The game limits "Products Owned" to more than you own now and "Ingredients Remaining" to less,
    /// because a lower/higher target would already be met. In a queue, earlier entries change those
    /// amounts first, so lift the limit (the entry is checked again when it starts).
    /// </summary>
    private static void Uncap(Node node)
    {
        if (node is GamesByMalcs.Melvor2.Components.ActionUntilX.ItemCurrencyQuantityStopOptionView view)
        {
            try { view.CapMode = GamesByMalcs.Melvor2.Components.ActionUntilX.QuantityCapMode.None; }
            catch (Exception e) { ModEntry.LogError($"Couldn't lift the quantity limit: {e.Message}"); }
        }
        foreach (var child in node.GetChildren()) Uncap(child);
    }

    // ------------------------------------------------------------------ saved queues

    private void RefreshSavedList(string? select = null)
    {
        string? keep = select ?? SelectedSaved();
        _savedList.Clear();
        var names = SavedQueues.Names();
        foreach (var n in names) _savedList.AddItem(n);
        if (names.Count == 0) { _savedList.AddItem("(no saved queues yet)"); _savedList.SetItemDisabled(0, true); }
        int idx = keep != null ? names.FindIndex(n => string.Equals(n, keep, StringComparison.CurrentCultureIgnoreCase)) : -1;
        // With no saved queues, show the "(no saved queues yet)" line rather than a blank box.
        _savedList.Selected = Math.Max(0, idx);
        DisarmDelete();
    }

    private string? SelectedSaved()
    {
        if (_savedList.Selected < 0 || _savedList.IsItemDisabled(_savedList.Selected)) { return null; }
        return _savedList.GetItemText(_savedList.Selected);
    }

    private void SaveCurrentQueue()
    {
        string name = _saveName.Text.Trim();
        Flash(_manager.SaveQueueAs(name));
        if (name.Length > 0) RefreshSavedList(select: name);
        _saveName.ReleaseFocus();
    }

    /// <summary>Delete needs a second click within 3 s.</summary>
    private void DeleteSelectedSaved()
    {
        if (SelectedSaved() is not { } name) { Flash("Pick a saved queue first."); return; }
        if (Time.GetTicksMsec() > _deleteArmedUntil)
        {
            _deleteArmedUntil = Time.GetTicksMsec() + 3000;
            _deleteSaved.Text = "Sure?";
            return;
        }
        Flash(_manager.DeleteSavedQueue(name));
        RefreshSavedList();
    }

    private void DisarmDelete()
    {
        _deleteArmedUntil = 0;
        _deleteSaved.Text = "Delete";
    }

    public bool Minimized => _settings.Minimized;
    public Rect2 PanelRect => _panel.GetGlobalRect();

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
        // Only show the queue once a save is loaded (not on the title or character select screens).
        bool inGame = _manager.IsBound;
        if (Layer.Visible != inGame)
        {
            Layer.Visible = inGame;
            if (inGame) SetMinimized(true); // a save was loaded: start minimized
            else
            {
                _skill.Close(revert: true);
                _target.Close(revert: true);
                _tip.Visible = false;
            }
            _seenRevision = -1;
        }
        if (!inGame) return;
        // Containers only ever grow to fit; shrink back when content goes away (minimizing, a size
        // computed while the panel was still hidden on the loading screen, fewer rows...).
        var fit = _panel.GetCombinedMinimumSize();
        if (_panel.Size.X > fit.X + 0.5f || _panel.Size.Y > fit.Y + 0.5f) _panel.ResetSize();
        UpdateHover();
        UpdateNotice();
        if ((_stopTasks ?? (Control?)_taskGrid) is { } tasksView && tasksView.IsVisibleInTree() && Time.GetTicksMsec() - _stopTasksAt > 1000) RefreshStopTasks();
        var screen = Layer.GetViewport().GetVisibleRect().Size;

        if (!_positioned && screen.X > 0)
        {
            _positioned = true;
            _panel.Position = _settings.PanelX >= 0 ? new Vector2(_settings.PanelX, _settings.PanelY) : new Vector2(screen.X - 520, 80);
        }
        ClampInto(_panel, screen);

        if (!ReferenceEquals(_manager.BoundGame, _pickerGame)) RefreshSkills();

        if (_flashMessage != null && Time.GetTicksMsec() > _flashUntil) { _flashMessage = null; _seenRevision = -1; }
        if (_deleteArmedUntil != 0 && Time.GetTicksMsec() > _deleteArmedUntil) DisarmDelete();
        if (_closeArmedUntil != 0 && Time.GetTicksMsec() > _closeArmedUntil) { _closeArmedUntil = 0; _draftClose.Text = "Close"; }
        SyncDraftView();

        if (_manager.Revision == _seenRevision) return;
        _seenRevision = _manager.Revision;

        // Snapshot under the lock (the queue may be advancing on the offline-progress thread).
        List<RowView> rows;
        bool running, loop, bound, editGone, liveRunning;
        string status;
        int current, count, next, startAt, liveCount;
        bool draftView = _draftView;
        lock (_manager.Sync)
        {
            // The live queue drives the status and Start/Pause/Skip; the list shows the draft when one is open.
            liveRunning = _manager.Running;
            liveCount = _manager.Entries.Count;
            bound = _manager.IsBound;
            status = _manager.Status;
            var list = draftView ? _manager.DraftEntries : _manager.Entries;
            running = !draftView && liveRunning;
            loop = draftView ? _manager.DraftLoop : _manager.Loop;
            current = draftView ? -1 : _manager.CurrentIndex;
            count = list.Count;
            editGone = _editing != null && (!bound || !list.Contains(_editing));
            next = draftView ? 0 : _manager.NextIndex;
            startAt = draftView ? -1 : _manager.StartAt;
            rows = new List<RowView>(count);
            // Estimated in queue order, so each entry sees what earlier entries make and use.
            // Entries before the queue's position are done for this pass: no estimate.
            // Recomputed at most once a second (reflection over game data), or when the queue's shape changes.
            string estimateKey = $"{draftView}|{count}|{next}|{current}|{running}|{_rowsSignature}";
            long nowMs = System.Environment.TickCount64;
            if (_estimates == null || estimateKey != _estimateKey || nowMs - _estimatedAt > 1000)
            {
                _estimates = Estimator.ForQueue(list, next, current, running);
                _estimateKey = estimateKey;
                _estimatedAt = nowMs;
            }
            var estimates = _estimates;
            for (int i = 0; i < count; i++)
            {
                var e = list[i];
                _manager.RefreshPresentation(e);
                bool isCurrent = running && i == current;
                Eta? eta = estimates[i] is { } est ? Steady(e, est.eta, isCurrent) : null;
                var tasks = estimates[i]?.tasks;
                string? tasksText = tasks is { Count: > 0 } ? TasksBbcode(tasks) : null;
                rows.Add(new RowView(e.Label, e.ConditionText(isCurrent) + e.RulesText(), e.LastError, e.IsResolved, isCurrent, e.Icon, eta, tasksText, estimates[i]?.shortage, e.Target is CombatTarget { Kind: CombatKind.Slayer } ? SlayerLogBbcode(e.SlayerLog) : null, ReferenceEquals(e, _editing)));
            }
            if (_etaShown.Count > count)
            {
                var live = new HashSet<QueueEntry>(_manager.Entries.Concat(_manager.DraftEntries), ReferenceEqualityComparer.Instance);
                foreach (var gone in _etaShown.Keys.Where(k => !live.Contains(k)).ToList()) _etaShown.Remove(gone);
            }
        }

        _status.Text = _flashMessage ?? status;
        _status.AddThemeColorOverride("font_color", _flashMessage != null ? Accent : liveRunning ? new Color(0.55f, 0.85f, 0.55f) : Muted);
        _startPause.Text = liveRunning ? "Pause" : "Start";
        _startPause.Disabled = !bound || (liveCount == 0 && !liveRunning);
        _skip.Disabled = !liveRunning;
        _clear.Disabled = count == 0;
        _add.Disabled = !bound;
        if (editGone) EndEdit("The entry being edited left the queue: edit cancelled.");
        _addStart.Disabled = !bound;
        if (draftView) _draftLoop.SetPressedNoSignal(loop); else _loop.SetPressedNoSignal(loop);
        bool showMini = _settings.Minimized && running && current >= 0 && current < rows.Count;
        _mini.Visible = showMini;
        if (showMini) _mini.Text = WithEta(rows[current].Condition, rows[current].Eta);
        _eta.Text = TotalText(rows, next, running, loop);
        if (draftView) _eta.Text = _eta.Text.Replace("Queue length", "Saved queue length").Replace("Time left: can't", "Saved queue length: can't");
        _eta.Visible = count > 0 && _eta.Text.Length > 0;

        if (!_panel.Visible) return;

        string signature = string.Join("\n", rows.Select(r => r.Label + r.Resolved)) + "#" + count + (draftView ? "#draft" : "");
        if (signature != _rowsSignature)
        {
            _rowsSignature = signature;
            RebuildRows(rows);
        }
        for (int i = 0; i < rows.Count && i < _rowWidgets.Count; i++)
        {
            var (cond, marker, bg, etaLabel) = _rowWidgets[i];
            var r = rows[i];
            cond.Text = r.Error != null && !r.Current ? $"{r.Condition}  ·  last try: {r.Error}" : r.Condition;
            etaLabel.Text = r.Eta is { Kind: not EtaKind.Unknown } eta ? eta.Short() : r.Eta != null ? "?" : "";
            bool limited = r.Eta is { Limited: true };
            etaLabel.AddThemeColorOverride("font_color", limited ? ErrorColor : r.Current ? Accent : Muted);
            string warning = $"[color={TipRed}]Not enough materials for the full amount: it will stop early, after about this long.[/color]"
                + (r.Shortage != null ? "\n\n" + r.Shortage : "");
            // Not limited but with a materials note: "until it stops", naming what runs out first.
            string? runsOut = !limited ? r.Shortage : null;
            var tip = r.Tasks != null
                ? ("Mastery Tasks for this Recipe", limited ? warning + "\n\n" + r.Tasks : runsOut != null ? runsOut + "\n\n" + r.Tasks : r.Tasks)
                : limited ? ("Not Enough Materials", warning)
                : runsOut != null ? ("Until Materials Run Out", runsOut)
                : r.SlayerLog != null ? ("Slayer Log", r.SlayerLog) : ("", "");
            if (i < _rowTips.Count) _rowTips[i] = tip;
            // Highlighted: the running entry, or (stopped/paused) the entry Start will begin with.
            bool highlight = r.Current || (!running && !draftView && count > 0 && i == next);
            bool chosenNext = running && i == startAt && !r.Current;
            cond.AddThemeColorOverride("font_color", highlight ? Accent : r.Error != null || !r.Resolved ? ErrorColor : Muted);
            marker.Text = r.Editing ? "edit" : r.Current ? ">" : chosenNext ? "next" : $"{i + 1}.";
            marker.AddThemeColorOverride("font_color", r.Editing || highlight || chosenNext ? Accent : Muted);
            if (highlight != _rowCurrent[i] || !_rowStyled[i])
            {
                _rowStyled[i] = true;
                _rowCurrent[i] = highlight;
                bg.AddThemeStyleboxOverride("panel", GameStyle.Row(highlight)
                    ?? MakeBox(highlight ? new Color(0.25f, 0.21f, 0.10f, 0.9f) : new Color(0.15f, 0.16f, 0.20f, 0.9f), 5, 6));
            }
        }
    }

    /// <summary>Shows the hovered row's info (material warning, per-task estimates) next to the mouse.</summary>
    private void UpdateHover()
    {
        (string Title, string Body)? text = null;
        if (_panel.Visible && !_settings.Minimized && _tip.IsInsideTree())
        {
            var mouse = _panel.GetGlobalMousePosition();
            // Only inside the list's visible area (rows scrolled out of view still have rects).
            bool inList = _rows.GetParent() is Control scroll && scroll.GetGlobalRect().HasPoint(mouse);
            for (int i = 0; inList && i < _rowWidgets.Count && i < _rowTips.Count; i++)
            {
                var bg = _rowWidgets[i].bg;
                if (bg.IsVisibleInTree() && bg.GetGlobalRect().HasPoint(mouse) && _rowTips[i].Body.Length > 0)
                {
                    text = _rowTips[i];
                    break;
                }
            }
            if (text != null)
            {
                var (title, body) = text.Value;
                if (_tipLabel.Text != body || _tipTitle.Text != title)
                {
                    _tipTitle.Text = title;
                    _tipLabel.Text = body;
                    _tipLabel.ResetSize();
                    _tip.ResetSize();
                }
                // Size the box to the text's natural width (measured once laid out).
                float w = Math.Min(_tipLabel.GetContentWidth(), 1000);
                if (w > 0 && Math.Abs(_tipLabel.CustomMinimumSize.X - w) > 1)
                {
                    _tipLabel.CustomMinimumSize = new Vector2(w, 0);
                    _tip.ResetSize();
                }
                var screen = _tip.GetViewportRect().Size;
                var size = _tip.GetCombinedMinimumSize();
                var pos = mouse + new Vector2(18, 18);
                if (pos.X + size.X > screen.X) pos.X = Math.Max(0, mouse.X - size.X - 8);
                if (pos.Y + size.Y > screen.Y) pos.Y = Math.Max(0, mouse.Y - size.Y - 8);
                _tip.Position = pos;
                if (!_tip.Visible) { _tip.Visible = true; _tip.MoveToFront(); }
                return;
            }
        }
        if (_tip.Visible) _tip.Visible = false;
    }

    /// <summary>A slayer entry's log for the hover box: totals, then the latest events (newest first).</summary>
    private static string? SlayerLogBbcode(SlayerLog? log)
    {
        if (log == null || log.Lines.Count == 0)
            return $"[color={TipDim}]Nothing rerolled or extended yet. New tasks, rerolls and extensions show here once this entry runs.[/color]";
        var sb = new System.Text.StringBuilder();
        var totals = new List<string>();
        if (log.Rerolls > 0) totals.Add($"Rerolled {log.Rerolls:N0} {(log.Rerolls == 1 ? "time" : "times")}");
        if (log.Extensions > 0) totals.Add($"Extended {log.Extensions:N0} {(log.Extensions == 1 ? "task" : "tasks")}");
        sb.Append(totals.Count > 0 ? string.Join("  ·  ", totals) : $"[color={TipDim}]Nothing rerolled or extended yet.[/color]");
        if (log.Spent.Count > 0)
            sb.Append($"\n[color={TipDim}]Spent {string.Join(", ", log.Spent.Select(kv => $"{kv.Value:N0} {kv.Key}"))}[/color]");
        sb.Append("\n\n[table=2]");
        for (int i = log.Lines.Count - 1; i >= 0; i--)
        {
            var line = log.Lines[i];
            var local = line.Utc.ToLocalTime();
            string when = local.Date == DateTime.Today ? $"{local:HH:mm}" : $"{local:MMM d, HH:mm}";
            sb.Append($"[cell][color={TipDim}]{when}[/color]   [/cell][cell]{line.Text}[/cell]");
        }
        return sb.Append("[/table]").ToString();
    }

    /// <summary>Mastery tasks as a 3-column table: the game's description (with icons), % done, estimate.</summary>
    private static string TasksBbcode(List<TaskLine> tasks)
    {
        var sb = new System.Text.StringBuilder("[table=3]");
        foreach (var t in tasks)
        {
            string eta = t.Eta.StartsWith("done") ? $"[color={TipGreen}]{t.Eta}[/color]"
                : t.OutOfMaterials ? $"[color={TipRed}]{t.Eta}[/color]" : $"[color={TipGold}]{t.Eta}[/color]";
            sb.Append($"[cell]{t.Bbcode}[/cell][cell][right][color={TipDim}]{t.Progress}[/color][/right][/cell][cell]{eta}[/cell]");
        }
        return sb.Append("[/table]").ToString();
    }

    private Eta Steady(QueueEntry e, Eta eta, bool isCurrent)
    {
        if (eta.Kind != EtaKind.Known) { _etaShown.Remove(e); return eta; }
        double now = Time.GetTicksMsec();
        double candidate = isCurrent ? now + eta.Ms : eta.Ms;
        if (!_etaShown.TryGetValue(e, out var shown) || shown.finishTime != isCurrent || shown.limited != eta.Limited
            || Math.Abs(shown.value - candidate) > Math.Max(60_000, eta.Ms * 0.03))
        {
            shown = (candidate, isCurrent, eta.Limited);
            _etaShown[e] = shown;
        }
        return Eta.Of(isCurrent ? shown.value - now : shown.value, eta.Limited);
    }

    private static string WithEta(string condition, Eta? eta)
        => eta is { Kind: not EtaKind.Unknown } e ? $"{condition}  ·  {e.Short()}" : condition;

    /// <summary>"Time left: ~2h 14m · done around 18:40", with caveats for unknown or endless entries.</summary>
    private static string TotalText(List<RowView> rows, int next, bool running, bool loop)
    {
        double total = 0;
        int unknown = 0;
        int endless = -1;
        for (int i = Math.Max(0, next); i < rows.Count; i++)
        {
            if (rows[i].Eta is not { } eta) continue;
            if (eta.Kind == EtaKind.Unbounded) { endless = i; break; }
            if (eta.Kind == EtaKind.Unknown) unknown++;
            else total += eta.Ms;
        }

        string label = running ? "Time left" : "Queue length";
        string text;
        if (endless >= 0)
            text = total > 0
                ? $"{label}: ~{Eta.Format(total)}, then entry {endless + 1} runs until it is stopped"
                : $"Entry {endless + 1} runs until it is stopped";
        else if (total <= 0 && unknown > 0)
            return "Time left: can't be estimated for these stop conditions";
        else
        {
            text = $"{label}: {(unknown > 0 ? "at least " : "")}~{Eta.Format(total)}";
            if (loop) text += next > 0 ? " left this pass" : " per loop";
            else if (running && total > 0)
            {
                var at = DateTime.Now.AddMilliseconds(total);
                text += $"  ·  done around {(at.Date == DateTime.Today ? at.ToString("HH:mm") : at.ToString("ddd HH:mm"))}";
            }
        }
        if (unknown > 0) text += $"  ({unknown} {(unknown == 1 ? "entry" : "entries")} can't be estimated)";
        return text;
    }

    private void RebuildRows(List<RowView> rows)
    {
        foreach (var child in _rows.GetChildren())
        {
            _rows.RemoveChild(child);
            if (!ReferenceEquals(child, _empty)) child.QueueFree();
        }
        _rowWidgets.Clear();
        _rowTips.Clear();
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

            var bg = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, MouseDefaultCursorShape = Control.CursorShape.PointingHand };
            // Click a row: edit it in the picker above (Save changes replaces it in place).
            bg.GuiInput += ev =>
            {
                if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
                {
                    BeginEdit(index);
                    bg.AcceptEvent();
                }
            };
            var line = new HBoxContainer();
            line.AddThemeConstantOverride("separation", 8);
            bg.AddChild(line);

            var marker = new Label { CustomMinimumSize = new Vector2(36, 0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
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
            // Wraps onto a second line rather than cutting off the progress counter.
            var cond = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(120, 0) };
            cond.AddThemeFontSizeOverride("font_size", 13);
            text.AddChild(name);
            text.AddChild(cond);
            line.AddChild(text);

            // Estimated time left for this entry, right-aligned so long condition text can't hide it.
            var etaLabel = new Label { CustomMinimumSize = new Vector2(64, 0), HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center };
            line.AddChild(etaLabel);

            line.AddChild(SmallButton("^", "Move up", () => { if (DraftView) { _manager.DraftMove(index, -1); _draftDirty = true; } else _manager.Move(index, -1); }));
            line.AddChild(SmallButton("v", "Move down", () => { if (DraftView) { _manager.DraftMove(index, +1); _draftDirty = true; } else _manager.Move(index, +1); }));
            line.AddChild(SmallButton("x", "Remove", () => { if (DraftView) { _manager.DraftRemove(index); _draftDirty = true; } else _manager.Remove(index); }));

            _rows.AddChild(bg);
            _rowWidgets.Add((cond, marker, bg, etaLabel));
            _rowTips.Add(("", ""));
            _rowCurrent.Add(false);
            _rowStyled.Add(false);
        }
    }

    private static Button SmallButton(string text, string tooltip, Action onPressed)
    {
        var b = GameStyle.Variation(new Button { Text = text, CustomMinimumSize = new Vector2(30, 30), FocusMode = Control.FocusModeEnum.None,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter }, text == "x" ? GameStyle.CloseButton : GameStyle.SmallButton);
        b.Pressed += onPressed;
        return b;
    }

    // ------------------------------------------------------------------ dragging

    private void MakeDraggable(Control handle, Control moved)
    {
        bool dragging = false;
        handle.GuiInput += ev =>
        {
            switch (ev)
            {
                case InputEventMouseButton { ButtonIndex: MouseButton.Left } mb:
                    if (mb.Pressed) dragging = true;
                    else if (dragging)
                    {
                        dragging = false;
                        SavePositions();
                    }
                    break;
                case InputEventMouseMotion mm when dragging:
                    moved.Position += mm.Relative;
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
