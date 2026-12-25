using System;
using System.Collections.Generic;
using Godot;

namespace ActionQueue;

/// <summary>
/// Borrows the game's own look: its default Theme (fonts, textured buttons, dropdowns) and the
/// StyleBoxes/textures its Mastery Guild window uses. Every lookup is optional: if a resource is
/// missing after a game update, callers fall back to the mod's plain styles.
/// </summary>
internal static class GameStyle
{
    // Paths inside the game's pack (see Assets/Styles and Assets/UI in Melvor2.exe).
    private const string ThemePath = "res://Assets/Styles/Themes/default.tres";
    private const string FramePath = "res://Assets/UI/StyleBoxes/panel_textured_mastery_guild_view.tres";
    private const string InnerPath = "res://Assets/UI/StyleBoxes/panel_inner_1_8x.tres";
    private const string RowPath = "res://Assets/Styles/Panel/mastery_guild_task_default_panel.tres";
    private const string DropdownPath = "res://Assets/UI/StyleBoxes/dropdown_panel_normal.tres";
    private const string TooltipPath = "res://Assets/UI/StyleBoxes/tooltip_textured_dark_thin.tres";
    private const string DividerTexture = "res://Assets/UI/Textures/Combat/TEX_Combat_Divider_1.png";
    private const string BannerTexture = "res://Assets/UI/Textures/Crafting/TEX_Crafting_0.png";

    // Theme type variations defined in the game's default theme.
    public const string Button = "TexturedButton8x";
    public const string SmallButton = "TexturedButton4x";
    public const string GreenButton = "TexturedActionButtonGreen8x";
    public const string CancelButton = "TexturedButtonCancel8x";
    public const string CloseButton = "TexturedButtonCancel2x";
    public const string LightDropdown = "TexturedOptionButtonLight";
    private const string BoldFontPath = "res://Assets/Fonts/Default/Static/Default_Bold.ttf";

    public static readonly Color Gold = new(0.95f, 0.75f, 0.30f);

    private static readonly Dictionary<string, Resource?> s_cache = new();

    private static T? Load<T>(string path) where T : Resource
    {
        if (s_cache.TryGetValue(path, out var cached)) return cached as T;
        Resource? res = null;
        try
        {
            if (ResourceLoader.Exists(path)) res = ResourceLoader.Load<T>(path);
        }
        catch (Exception e) { ModEntry.LogError($"Couldn't load game style {path}: {e.Message}"); }
        if (res == null) ModEntry.Log($"Game style not found, using fallback: {path}");
        s_cache[path] = res;
        return res as T;
    }

    public static Theme? Theme => Load<Theme>(ThemePath);

    /// <summary>The game's bold UI font (used for the banner title).</summary>
    public static Font? BoldFont => Load<Font>(BoldFontPath);

    /// <summary>Gives a top-level control (and its children) the game's theme.</summary>
    public static void UseTheme(Control control)
    {
        if (Theme is { } theme) control.Theme = theme;
    }

    /// <summary>Sets a theme variation; harmless if the theme doesn't have it (base type is used).</summary>
    public static T Variation<T>(T control, string variation) where T : Control
    {
        if (Theme != null) control.ThemeTypeVariation = variation;
        return control;
    }

    private static StyleBox? Copy(string path, float h, float v)
    {
        if (Load<StyleBox>(path)?.Duplicate() is not StyleBox box) return null;
        box.ContentMarginLeft = box.ContentMarginRight = h;
        box.ContentMarginTop = box.ContentMarginBottom = v;
        return box;
    }

    /// <summary>The dark, torn-edged frame of the Mastery Guild window.</summary>
    public static StyleBox? Frame() => Copy(FramePath, 18, 14);

    /// <summary>The darker inner column panel (Task Categories / Tasks).</summary>
    public static StyleBox? Inner() => Copy(InnerPath, 8, 8);

    /// <summary>A Mastery Guild task row; the current entry gets a gold border.</summary>
    public static StyleBox? Row(bool current)
    {
        var box = Copy(RowPath, 8, 5);
        if (current && box is StyleBoxFlat flat)
        {
            flat.BorderColor = Gold;
            flat.SetBorderWidthAll(Math.Max(2, flat.BorderWidthTop));
            flat.BgColor = flat.BgColor.Lerp(new Color(0.35f, 0.27f, 0.08f, flat.BgColor.A), 0.45f);
        }
        return box;
    }

    /// <summary>Dark, gold-edged box the game uses for dropdowns (text boxes and lists here).</summary>
    public static StyleBox? Dropdown(float h = 8, float v = 4) => Copy(DropdownPath, h, v);

    /// <summary>A style box from the game theme (e.g. "panel"/"PopupMenu"), copied; null if absent.</summary>
    public static StyleBox? ThemeBox(string name, string type)
        => ThemeWith(t => t.HasStylebox(name, type)) is { } t ? t.GetStylebox(name, type).Duplicate() as StyleBox : null;

    /// <summary>An icon from the game theme (e.g. "arrow"/"OptionButton"); null if absent.</summary>
    public static Texture2D? ThemeIcon(string name, string type)
        => ThemeWith(t => t.HasIcon(name, type))?.GetIcon(name, type);

    /// <summary>A colour from the game theme; null if absent.</summary>
    public static Color? ThemeColor(string name, string type)
        => ThemeWith(t => t.HasColor(name, type)) is { } t ? t.GetColor(name, type) : null;

    /// <summary>
    /// Same lookup order as the game's own controls: its theme, then the project theme, then the
    /// engine's default theme (which supplies e.g. the dropdown arrow and menu boxes it doesn't override).
    /// </summary>
    private static Theme? ThemeWith(Func<Theme, bool> has)
    {
        foreach (var t in new[] { Theme, SafeTheme(ThemeDB.GetProjectTheme), SafeTheme(ThemeDB.GetDefaultTheme) })
            if (t != null && has(t)) return t;
        return null;
    }

    private static Theme? SafeTheme(Func<Theme> get)
    {
        try { return get(); } catch (Exception) { return null; }
    }

    /// <summary>The dark, chipped-edge box the game's own text tooltips use.</summary>
    public static StyleBox? Tooltip() => Copy(TooltipPath, 16, 12);

    /// <summary>The thin divider line the game draws under tooltip headers.</summary>
    public static Texture2D? Divider => Load<Texture2D>(DividerTexture);

    /// <summary>The check / cross the game's item panel shows for "found in Completion Log".</summary>
    public static Texture2D? FoundIcon => Load<Texture2D>("res://Assets/CheckMark.png");
    public static Texture2D? NotFoundIcon => Load<Texture2D>("res://Assets/cross.png");

    /// <summary>The parchment banner image itself (460x104), drawn whole rather than nine-sliced.</summary>
    public static Texture2D? BannerImage => Load<Texture2D>(BannerTexture);

    /// <summary>The parchment banner used for headers such as "Task Categories".</summary>
    public static StyleBox? Banner()
    {
        var tex = Load<Texture2D>(BannerTexture);
        if (tex == null) return null;
        var box = new StyleBoxTexture { Texture = tex };
        box.TextureMarginLeft = box.TextureMarginRight = 22;
        box.TextureMarginTop = box.TextureMarginBottom = 14;
        box.ContentMarginLeft = box.ContentMarginRight = 26;
        box.ContentMarginTop = 7;
        box.ContentMarginBottom = 9;
        return box;
    }
}
