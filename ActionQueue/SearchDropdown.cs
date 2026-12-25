using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace ActionQueue;

/// <summary>
/// A combo box: type to search, or click the arrow to browse like a normal dropdown.
/// Built by composition (LineEdit + Button + an overlay list) because mods can't subclass Godot types.
///
/// Keyboard: typing filters (every word must match, prefix matches rank first), Up/Down move,
/// Enter picks, Escape closes and restores the current choice.
/// Mirrors the bits of OptionButton's API the panel uses: Clear/AddItem/AddIconItem/Selected/ItemSelected.
/// </summary>
public sealed class SearchDropdown
{
    /// <param name="Found">Completion Log state of the item's product: check (true), cross (false), none (null).</param>
    private sealed record Entry(string Label, Texture2D? Icon, bool Dimmed, bool? Found = null);

    private readonly List<Entry> _items = new();
    private readonly List<int> _visible = new(); // list row -> item index
    private readonly LineEdit _edit;
    private readonly TextureRect _icon;
    private readonly Button _arrow;
    private readonly PanelContainer _popup;
    private readonly ItemList _list;
    private readonly Node _overlay;
    private int _selected = -1;
    private bool _choseSinceOpen;
    private bool _suppressTextChanged;

    public HBoxContainer Root { get; }

    /// <summary>Raised when the user picks an item (not when Selected is set from code).</summary>
    public event Action<long>? ItemSelected;

    /// <summary>Raised just before the list opens, so the owner can refresh the items.</summary>
    public event Action? AboutToPopup;

    public int ItemCount => _items.Count;

    /// <summary>
    /// Search-box mode: the text box only holds the search, and picking an item doesn't replace it, so
    /// several items from one search ("dawnsteel") can be picked one after another. The choice is
    /// shown by the icon and read from <see cref="Selected"/>/<see cref="SelectedLabel"/>.
    /// </summary>
    public bool KeepQuery { get; set; }

    public string? SelectedLabel => _selected >= 0 ? _items[_selected].Label : null;

    /// <summary>Empties the search box (e.g. when switching skill).</summary>
    public void ClearQuery()
    {
        SetText("");
        if (_popup.Visible) Filter("");
    }

    public SearchDropdown(Node overlayParent, string placeholder, string tooltip)
    {
        _overlay = overlayParent;
        Root = new HBoxContainer();

        // Small icon of the current choice. (LineEdit.RightIcon draws textures at full size, so a
        // separate fixed-size TextureRect is used instead.)
        _icon = new TextureRect
        {
            CustomMinimumSize = new Vector2(26, 26),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            SizeFlagsVertical = Control.SizeFlags.ShrinkCenter,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        Root.AddChild(_icon);
        Root.AddThemeConstantOverride("separation", 4);

        _edit = new LineEdit
        {
            PlaceholderText = placeholder,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SelectAllOnFocus = true,
            ClearButtonEnabled = false,
            CaretBlink = true,
        };
        // No style override: the game theme's own text box look (same as its Quantity/Count boxes).
        Root.AddChild(_edit);

        // The game's own dropdown arrow, drawn as a plain icon (like the arrow on its option buttons).
        _arrow = new Button { FocusMode = Control.FocusModeEnum.None, Flat = true,
            CustomMinimumSize = new Vector2(24, 0), IconAlignment = HorizontalAlignment.Center };
        if (GameStyle.ThemeIcon("arrow", "OptionButton") is { } arrowIcon) _arrow.Icon = arrowIcon;
        else _arrow.Text = "v";
        _arrow.Pressed += () =>
        {
            if (_popup!.Visible) Close(revert: true);
            else { _edit.GrabFocus(); Open(filter: OpenFilter); }
        };
        Root.AddChild(_arrow);

        _list = new ItemList
        {
            FocusMode = Control.FocusModeEnum.None, // keep keyboard focus in the text box
            SelectMode = ItemList.SelectModeEnum.Single,
            FixedIconSize = new Vector2I(22, 22),
            AllowReselect = true,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        _list.ItemClicked += (index, _, button) => { if (button == (long)MouseButton.Left) Choose((int)index); };
        // Completion check/cross at the right end of each row (ItemList has one icon per row).
        _list.Draw += DrawFoundMarks;
        _list.GetVScrollBar().ValueChanged += _ => _list.QueueRedraw();

        _popup = new PanelContainer { Visible = false, TopLevel = true, ZIndex = 10 };
        GameStyle.UseTheme(_popup); // the list lives on the overlay layer, outside the panel's theme
        // Same look as the game's own dropdown menus (e.g. the Stop Condition list).
        var box = GameStyle.ThemeBox("panel", "PopupMenu") ?? GameStyle.Dropdown(6, 6);
        if (box == null)
        {
            var flat = new StyleBoxFlat { BgColor = new Color(0.08f, 0.09f, 0.11f, 0.98f), BorderColor = new Color(0.95f, 0.75f, 0.30f, 0.7f) };
            flat.SetBorderWidthAll(1);
            flat.SetCornerRadiusAll(4);
            flat.SetContentMarginAll(4);
            box = flat;
        }
        _popup.AddThemeStyleboxOverride("panel", box);
        // ItemList's own background would hide the menu box; let it show through, and use the menu's
        // hover highlight and text colours for rows.
        _list.AddThemeStyleboxOverride("panel", new StyleBoxEmpty());
        _list.AddThemeStyleboxOverride("cursor", new StyleBoxEmpty());
        _list.AddThemeStyleboxOverride("cursor_unfocused", new StyleBoxEmpty());
        if (GameStyle.ThemeBox("hover", "PopupMenu") is { } hover)
        {
            foreach (var name in new[] { "hovered", "selected", "selected_focus", "hovered_selected", "hovered_selected_focus" })
                _list.AddThemeStyleboxOverride(name, hover);
        }
        if (GameStyle.ThemeColor("font_color", "PopupMenu") is { } fontColor) _list.AddThemeColorOverride("font_color", fontColor);
        _list.AddThemeColorOverride("font_hovered_color", GameStyle.ThemeColor("font_hover_color", "PopupMenu") ?? GameStyle.Gold);
        if (GameStyle.ThemeColor("font_hover_color", "PopupMenu") is { } selColor) _list.AddThemeColorOverride("font_selected_color", selColor);
        _popup.AddChild(_list);

        _edit.TextChanged += text => { if (!_suppressTextChanged) Open(filter: text); };
        _edit.FocusEntered += () => Open(filter: OpenFilter);
        _edit.FocusExited += () => Callable.From(() => { if (!_edit.HasFocus()) Close(revert: true); }).CallDeferred();
        _edit.GuiInput += OnKey;
    }

    // ------------------------------------------------------------------ OptionButton-like API

    public void Clear()
    {
        _items.Clear();
        _selected = -1;
        if (!KeepQuery) SetText("");
        if (_popup.Visible) Filter(_edit.Text);
    }

    public void AddItem(string label, bool dimmed = false) => _items.Add(new Entry(label, null, dimmed));

    public void AddIconItem(Texture2D? icon, string label, bool dimmed = false, bool? found = null) => _items.Add(new Entry(label, icon, dimmed, found));

    public int Selected
    {
        get => _selected;
        set
        {
            _selected = value >= 0 && value < _items.Count ? value : -1;
            if (!KeepQuery) SetText(_selected >= 0 ? _items[_selected].Label : "");
            _icon.Texture = _selected >= 0 ? _items[_selected].Icon : null;
        }
    }

    public void Close(bool revert)
    {
        if (!_popup.Visible) return;
        _popup.Visible = false;
        if (revert && !_choseSinceOpen && !KeepQuery) Selected = _selected; // restore text of the current choice
    }

    // ------------------------------------------------------------------ behaviour

    /// <summary>What the list shows when it opens: everything, or (search-box mode) the current search.</summary>
    private string OpenFilter => KeepQuery ? _edit.Text : "";

    private void SetText(string text)
    {
        _suppressTextChanged = true;
        _edit.Text = text;
        _suppressTextChanged = false;
    }

    private void Open(string filter)
    {
        if (!_popup.Visible)
        {
            AboutToPopup?.Invoke();
            _choseSinceOpen = false;
            if (_popup.GetParent() == null) _overlay.AddChild(_popup);
            else _overlay.MoveChild(_popup, -1); // draw above the panel
            _popup.Visible = true;
        }
        Filter(filter);
        Place();
    }

    private void Place()
    {
        var rect = Root.GetGlobalRect();
        var screen = Root.GetViewportRect().Size;
        float rowHeight = 30;
        float height = Math.Clamp(_visible.Count * rowHeight + 10, 40, 340);
        float below = screen.Y - rect.End.Y;
        bool openUp = below < height && rect.Position.Y > below;
        // Fit the list inside the menu box's own margins.
        var margins = _popup.GetThemeStylebox("panel")?.GetMinimumSize() ?? new Vector2(8, 8);
        _list.CustomMinimumSize = new Vector2(Math.Max(rect.Size.X, 260) - margins.X, Math.Max(20, height - margins.Y));
        _popup.Size = new Vector2(Math.Max(rect.Size.X, 260), height);
        _popup.GlobalPosition = openUp ? new Vector2(rect.Position.X, rect.Position.Y - height) : new Vector2(rect.Position.X, rect.End.Y);
    }

    /// <summary>All words must appear; rank: label starts with query, then a word starts with it, then anywhere.</summary>
    private void Filter(string text)
    {
        string query = text.Trim();
        // While the box still shows the current choice, show everything.
        if (_selected >= 0 && query == _items[_selected].Label) query = "";
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        var matches = new List<(int index, int rank)>();
        for (int i = 0; i < _items.Count; i++)
        {
            string label = _items[i].Label;
            bool? found = _items[i].Found;
            // "new" lists products not in the Completion Log yet, "found" the ones that are.
            bool Matches(string w) => label.Contains(w, StringComparison.OrdinalIgnoreCase)
                || (found == false && w.Equals("new", StringComparison.OrdinalIgnoreCase))
                || (found == true && w.Equals("found", StringComparison.OrdinalIgnoreCase));
            if (!words.All(Matches)) continue;
            int rank = query.Length == 0 ? 0
                : label.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0
                : label.Split(' ', '(', '-').Any(part => part.StartsWith(words[0], StringComparison.OrdinalIgnoreCase)) ? 1
                : 2;
            matches.Add((i, rank));
        }

        _visible.Clear();
        _visible.AddRange(matches.OrderBy(m => m.rank).ThenBy(m => m.index).Select(m => m.index));

        _list.Clear();
        foreach (int i in _visible)
        {
            var e = _items[i];
            int row = e.Icon != null ? _list.AddItem(e.Label, e.Icon) : _list.AddItem(e.Label);
            if (e.Dimmed) _list.SetItemCustomFgColor(row, new Color(0.6f, 0.6f, 0.65f));
        }
        if (_visible.Count == 0)
        {
            int row = _list.AddItem("No matches");
            _list.SetItemDisabled(row, true);
            _list.SetItemSelectable(row, false);
        }

        // Highlight the current choice when browsing (or when it's in this search's results), otherwise the best match.
        int highlight = query.Length == 0 || (KeepQuery && _visible.Contains(_selected)) ? Math.Max(0, _visible.IndexOf(_selected)) : 0;
        if (_visible.Count > 0) { _list.Select(highlight); _list.EnsureCurrentIsVisible(); }
        if (_popup.Visible) Place();
    }

    private void DrawFoundMarks()
    {
        var check = GameStyle.FoundIcon;
        var cross = GameStyle.NotFoundIcon;
        if (check == null && cross == null) return;
        const float size = 16;
        float scroll = (float)_list.GetVScrollBar().Value;
        float width = _list.Size.X - (_list.GetVScrollBar().Visible ? _list.GetVScrollBar().Size.X : 0);
        for (int row = 0; row < _visible.Count && row < _list.ItemCount; row++)
        {
            if (_items[_visible[row]].Found is not { } found || (found ? check : cross) is not { } tex) continue;
            var rect = _list.GetItemRect(row);
            // Item rects are in content space; check against the list in case they already include the scroll.
            float top = rect.Position.Y - scroll;
            if (_list.GetItemAtPosition(new Vector2(rect.Position.X + 4, top + rect.Size.Y / 2), true) != row) top = rect.Position.Y;
            float y = top + (rect.Size.Y - size) / 2;
            if (y + size < 0 || y > _list.Size.Y) continue; // scrolled out of view
            _list.DrawTextureRect(tex, new Rect2(width - size - 10, y, size, size), tile: false);
        }
    }

    private void Choose(int row)
    {
        if (row < 0 || row >= _visible.Count) return;
        int index = _visible[row];
        Selected = index;
        _choseSinceOpen = true;
        _popup.Visible = false;
        _edit.ReleaseFocus();
        ItemSelected?.Invoke(index);
    }

    private void OnKey(InputEvent ev)
    {
        if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } && !_popup.Visible && _edit.HasFocus())
        {
            Open(filter: OpenFilter);
            return;
        }
        if (ev is not InputEventKey { Pressed: true } key) return;
        int current = _list.GetSelectedItems() is { Length: > 0 } sel ? sel[0] : -1;
        switch (key.Keycode)
        {
            case Key.Down:
                if (!_popup.Visible) Open(filter: OpenFilter);
                else if (_visible.Count > 0) { _list.Select(Math.Min(current + 1, _visible.Count - 1)); _list.EnsureCurrentIsVisible(); }
                _edit.AcceptEvent();
                break;
            case Key.Up:
                if (_popup.Visible && _visible.Count > 0) { _list.Select(Math.Max(current - 1, 0)); _list.EnsureCurrentIsVisible(); }
                _edit.AcceptEvent();
                break;
            case Key.Pagedown:
            case Key.Pageup:
                if (_popup.Visible && _visible.Count > 0)
                {
                    int step = key.Keycode == Key.Pagedown ? 10 : -10;
                    _list.Select(Math.Clamp(current + step, 0, _visible.Count - 1));
                    _list.EnsureCurrentIsVisible();
                }
                _edit.AcceptEvent();
                break;
            case Key.Enter:
            case Key.KpEnter:
                if (_popup.Visible && _visible.Count > 0) Choose(Math.Max(current, 0));
                _edit.AcceptEvent();
                break;
            case Key.Escape:
                Close(revert: true);
                _edit.ReleaseFocus();
                _edit.AcceptEvent();
                break;
        }
    }
}
