using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Builds and caches the shared Godot <see cref="Theme"/>, bundled OpenType fonts (Barlow Condensed + Inter,
/// including tabular-numeral variations), and reusable <see cref="StyleBoxFlat"/> factories for the
/// "Modern Broadcast Slate" UI design system.
/// </summary>
public static class UiTheme
{
    private const string BarlowBoldPath = "res://Assets/Fonts/BarlowCondensed-Bold.ttf";
    private const string BarlowSemiBoldPath = "res://Assets/Fonts/BarlowCondensed-SemiBold.ttf";
    private const string InterRegularPath = "res://Assets/Fonts/Inter-Regular.ttf";
    private const string InterMediumPath = "res://Assets/Fonts/Inter-Medium.ttf";
    private const string InterSemiBoldPath = "res://Assets/Fonts/Inter-SemiBold.ttf";
    private const string InterBoldPath = "res://Assets/Fonts/Inter-Bold.ttf";

    private static Theme? _cachedTheme;

    private static Font? _displayFont;
    private static Font? _displaySemiBold;
    private static Font? _displayTabularFont;
    private static Font? _bodyFont;
    private static Font? _bodyMedium;
    private static Font? _bodySemiBold;
    private static Font? _bodyBold;
    private static Font? _bodyTabularFont;

    private static StyleBoxFlat? _card;
    private static StyleBoxFlat? _elevatedCard;
    private static StyleBoxFlat? _modalPanel;
    private static StyleBoxFlat? _focusRing;
    private static StyleBoxFlat? _focusRingHighContrast;

    private static StyleBoxFlat? _primaryBtnNormal;
    private static StyleBoxFlat? _primaryBtnHover;
    private static StyleBoxFlat? _primaryBtnPressed;
    private static StyleBoxFlat? _primaryBtnDisabled;

    private static StyleBoxFlat? _secondaryBtnNormal;
    private static StyleBoxFlat? _secondaryBtnHover;
    private static StyleBoxFlat? _secondaryBtnPressed;
    private static StyleBoxFlat? _secondaryBtnDisabled;

    private static StyleBoxFlat? _ghostBtnNormal;
    private static StyleBoxFlat? _ghostBtnHover;
    private static StyleBoxFlat? _ghostBtnPressed;

    private static StyleBoxFlat? _dangerBtnNormal;
    private static StyleBoxFlat? _dangerBtnHover;
    private static StyleBoxFlat? _dangerBtnPressed;

    private static StyleBoxFlat? _tabActive;
    private static StyleBoxFlat? _tabInactive;
    private static StyleBoxFlat? _tabHover;

    private static StyleBoxFlat? _tableRowEven;
    private static StyleBoxFlat? _tableRowOdd;
    private static StyleBoxFlat? _tableRowHighlight;

    private static StyleBoxFlat? _inputNormal;
    private static StyleBoxFlat? _inputFocus;

    // --- Bundled Fonts ---

    /// <summary>Barlow Condensed Bold — screen titles, uppercase section headers, scoreboard scores.</summary>
    public static Font DisplayFont => _displayFont ??= LoadFontOrFallback(BarlowBoldPath);

    /// <summary>Barlow Condensed SemiBold — compact subheaders and broadcast badges.</summary>
    public static Font DisplaySemiBold => _displaySemiBold ??= LoadFontOrFallback(BarlowSemiBoldPath);

    /// <summary>Barlow Condensed Bold with OpenType tabular figures (<c>tnum</c>) for jitter-free clocks/scores.</summary>
    public static Font DisplayTabularFont => _displayTabularFont ??= CreateTabularVariation(DisplayFont);

    /// <summary>Inter Regular — body copy, descriptions, and default UI labels.</summary>
    public static Font BodyFont => _bodyFont ??= LoadFontOrFallback(InterRegularPath);

    /// <summary>Inter Medium — secondary buttons and table cells.</summary>
    public static Font BodyMedium => _bodyMedium ??= LoadFontOrFallback(InterMediumPath);

    /// <summary>Inter SemiBold — buttons, active tabs, and table headers.</summary>
    public static Font BodySemiBold => _bodySemiBold ??= LoadFontOrFallback(InterSemiBoldPath);

    /// <summary>Inter Bold — emphasized values and primary CTAs.</summary>
    public static Font BodyBold => _bodyBold ??= LoadFontOrFallback(InterBoldPath);

    /// <summary>Inter SemiBold with OpenType tabular figures (<c>tnum</c>) for aligned stat tables and FPS.</summary>
    public static Font BodyTabularFont => _bodyTabularFont ??= CreateTabularVariation(BodySemiBold);

    // --- Shared Theme ---

    /// <summary>Returns the cached global UI <see cref="Theme"/>.</summary>
    public static Theme Default => _cachedTheme ??= BuildTheme();

    /// <summary>Applies the shared theme to <paramref name="root"/>.</summary>
    public static void ApplyTo(Control root)
    {
        root.Theme = Default;
    }

    // --- Reusable StyleBoxFlat Factories ---

    /// <summary>Primary panel container style (dark broadcast slate with subtle hairline border).</summary>
    public static StyleBoxFlat Card() => _card ??= MakeBox(
        UiPalette.SurfaceBase,
        UiPalette.BorderSubtle,
        borderWidth: 1,
        radius: UiPalette.RadiusLg,
        padH: UiPalette.SpaceMd,
        padV: UiPalette.SpaceMd);

    /// <summary>Elevated card style for nested widgets, table headers, and highlighted subpanels.</summary>
    public static StyleBoxFlat ElevatedCard() => _elevatedCard ??= MakeBox(
        UiPalette.SurfaceElevated,
        UiPalette.BorderStrong,
        borderWidth: 1,
        radius: UiPalette.RadiusMd,
        padH: UiPalette.SpaceMd,
        padV: UiPalette.SpaceSm + 4);

    /// <summary>Modal dialog panel with stronger border and soft drop shadow.</summary>
    public static StyleBoxFlat ModalPanel()
    {
        if (_modalPanel is not null) return _modalPanel;

        StyleBoxFlat box = MakeBox(
            UiPalette.SurfaceSolid,
            UiPalette.BorderStrong,
            borderWidth: 1,
            radius: UiPalette.RadiusLg,
            padH: UiPalette.SpaceLg,
            padV: UiPalette.SpaceLg);
        box.ShadowColor = new Color(0f, 0f, 0f, 0.55f);
        box.ShadowSize = 24;
        box.ShadowOffset = new Vector2(0f, 8f);
        _modalPanel = box;
        return _modalPanel;
    }

    /// <summary>Sharp architectural 2px focus outline (no neon blur) for gamepad navigation.</summary>
    public static StyleBoxFlat FocusRing()
    {
        if (_focusRing is not null) return _focusRing;

        var box = new StyleBoxFlat
        {
            DrawCenter = false,
            BorderColor = UiPalette.AccentPrimary
        };
        box.SetBorderWidthAll(2);
        box.SetCornerRadiusAll(UiPalette.RadiusMd);
        box.SetExpandMarginAll(0f);
        _focusRing = box;
        return _focusRing;
    }

    /// <summary>
    /// High-contrast white outer focus ring for brightly colored buttons (Primary green / Danger red)
    /// where a green outline would lack contrast or tint the fill.
    /// </summary>
    public static StyleBoxFlat FocusRingHighContrast()
    {
        if (_focusRingHighContrast is not null) return _focusRingHighContrast;

        var box = new StyleBoxFlat
        {
            DrawCenter = false,
            BorderColor = UiPalette.TextPrimary
        };
        box.SetBorderWidthAll(2);
        box.SetCornerRadiusAll(UiPalette.RadiusMd);
        box.SetExpandMarginAll(1f);
        _focusRingHighContrast = box;
        return _focusRingHighContrast;
    }

    /// <summary>Primary CTA button normal style.</summary>
    public static StyleBoxFlat PrimaryButton() => _primaryBtnNormal ??= MakeBox(
        UiPalette.AccentPrimary,
        UiPalette.AccentPrimaryHover,
        borderWidth: 1,
        radius: UiPalette.RadiusMd,
        padH: UiPalette.SpaceMd + 4,
        padV: UiPalette.SpaceSm + 2);

    /// <summary>Secondary button normal style.</summary>
    public static StyleBoxFlat SecondaryButton() => _secondaryBtnNormal ??= MakeBox(
        UiPalette.SurfaceElevated,
        UiPalette.BorderStrong,
        borderWidth: 1,
        radius: UiPalette.RadiusMd,
        padH: UiPalette.SpaceMd,
        padV: UiPalette.SpaceSm + 2);

    /// <summary>Ghost / borderless button normal style.</summary>
    public static StyleBoxFlat GhostButton() => _ghostBtnNormal ??= MakeBox(
        new Color(0f, 0f, 0f, 0f),
        new Color(0f, 0f, 0f, 0f),
        borderWidth: 1,
        radius: UiPalette.RadiusMd,
        padH: UiPalette.SpaceMd - 2,
        padV: UiPalette.SpaceSm);

    /// <summary>Destructive / danger button normal style.</summary>
    public static StyleBoxFlat DangerButton() => _dangerBtnNormal ??= MakeBox(
        UiPalette.SemanticDanger,
        UiPalette.SemanticDangerHover,
        borderWidth: 1,
        radius: UiPalette.RadiusMd,
        padH: UiPalette.SpaceMd,
        padV: UiPalette.SpaceSm + 2);

    /// <summary>Active tab style with a crisp bottom accent bar.</summary>
    public static StyleBoxFlat TabActive()
    {
        if (_tabActive is not null) return _tabActive;

        var box = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfaceElevated,
            BorderColor = UiPalette.AccentPrimary,
            BorderWidthBottom = 3,
            ContentMarginLeft = UiPalette.SpaceMd,
            ContentMarginRight = UiPalette.SpaceMd,
            ContentMarginTop = UiPalette.SpaceSm + 2,
            ContentMarginBottom = UiPalette.SpaceSm + 2
        };
        box.CornerRadiusTopLeft = UiPalette.RadiusSm;
        box.CornerRadiusTopRight = UiPalette.RadiusSm;
        _tabActive = box;
        return _tabActive;
    }

    /// <summary>Inactive tab style.</summary>
    public static StyleBoxFlat TabInactive()
    {
        if (_tabInactive is not null) return _tabInactive;

        var box = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceBase, 0.55f),
            BorderColor = UiPalette.BorderSubtle,
            BorderWidthBottom = 1,
            ContentMarginLeft = UiPalette.SpaceMd,
            ContentMarginRight = UiPalette.SpaceMd,
            ContentMarginTop = UiPalette.SpaceSm + 2,
            ContentMarginBottom = UiPalette.SpaceSm + 2
        };
        box.CornerRadiusTopLeft = UiPalette.RadiusSm;
        box.CornerRadiusTopRight = UiPalette.RadiusSm;
        _tabInactive = box;
        return _tabInactive;
    }

    /// <summary>Creates a pill-shaped badge style (returns a fresh instance for custom tints).</summary>
    public static StyleBoxFlat PillBadge(Color? background = null, Color? border = null)
    {
        Color bg = background ?? UiPalette.SurfaceElevated;
        Color bd = border ?? UiPalette.BorderStrong;
        return MakeBox(bg, bd, borderWidth: 1, radius: UiPalette.RadiusPill, padH: 10, padV: 3);
    }

    /// <summary>Even zebra table row background.</summary>
    public static StyleBoxFlat TableRowEven() => _tableRowEven ??= MakeBox(
        UiPalette.WithAlpha(UiPalette.SurfaceBase, 0.70f),
        new Color(0f, 0f, 0f, 0f),
        borderWidth: 0,
        radius: UiPalette.RadiusSm,
        padH: UiPalette.SpaceSm + 4,
        padV: UiPalette.SpaceSm);

    /// <summary>Odd zebra table row background.</summary>
    public static StyleBoxFlat TableRowOdd() => _tableRowOdd ??= MakeBox(
        UiPalette.WithAlpha(UiPalette.SurfaceElevated, 0.55f),
        new Color(0f, 0f, 0f, 0f),
        borderWidth: 0,
        radius: UiPalette.RadiusSm,
        padH: UiPalette.SpaceSm + 4,
        padV: UiPalette.SpaceSm);

    /// <summary>Highlighted table row (selected club, human player, or promotion zone).</summary>
    public static StyleBoxFlat TableRowHighlight() => _tableRowHighlight ??= MakeBox(
        UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.16f),
        UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.45f),
        borderWidth: 1,
        radius: UiPalette.RadiusSm,
        padH: UiPalette.SpaceSm + 4,
        padV: UiPalette.SpaceSm);

    // --- Button & Typography Helpers ---

    /// <summary>Styles a <see cref="Button"/> as a high-contrast primary CTA.</summary>
    public static void ApplyPrimaryButton(Button button)
    {
        button.AddThemeStyleboxOverride("normal", PrimaryButton());
        button.AddThemeStyleboxOverride("hover", _primaryBtnHover ??= MakeBox(
            UiPalette.AccentPrimaryHover, UiPalette.AccentFocus, 1, UiPalette.RadiusMd, UiPalette.SpaceMd + 4, UiPalette.SpaceSm + 2));
        button.AddThemeStyleboxOverride("pressed", _primaryBtnPressed ??= MakeBox(
            UiPalette.AccentPrimaryPressed, UiPalette.AccentPrimary, 1, UiPalette.RadiusMd, UiPalette.SpaceMd + 4, UiPalette.SpaceSm + 2));
        button.AddThemeStyleboxOverride("disabled", _primaryBtnDisabled ??= MakeBox(
            UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.25f), UiPalette.BorderSubtle, 1, UiPalette.RadiusMd, UiPalette.SpaceMd + 4, UiPalette.SpaceSm + 2));
        button.AddThemeStyleboxOverride("focus", FocusRingHighContrast());

        button.AddThemeFontOverride("font", BodyBold);
        button.AddThemeColorOverride("font_color", UiPalette.TextOnAccent);
        button.AddThemeColorOverride("font_hover_color", UiPalette.TextOnAccent);
        button.AddThemeColorOverride("font_pressed_color", UiPalette.TextOnAccent);
        button.AddThemeColorOverride("font_focus_color", UiPalette.TextOnAccent);
        button.AddThemeColorOverride("font_disabled_color", UiPalette.TextMuted);
        button.AddThemeColorOverride("icon_normal_color", UiPalette.TextOnAccent);
        button.AddThemeColorOverride("icon_hover_color", UiPalette.TextOnAccent);
        button.AddThemeColorOverride("icon_pressed_color", UiPalette.TextOnAccent);
        button.AddThemeColorOverride("icon_focus_color", UiPalette.TextOnAccent);
        button.AddThemeConstantOverride("icon_max_width", 18);
        button.AddThemeConstantOverride("h_separation", 8);
    }

    /// <summary>Styles a <see cref="Button"/> as a standard secondary action.</summary>
    public static void ApplySecondaryButton(Button button)
    {
        button.AddThemeStyleboxOverride("normal", SecondaryButton());
        button.AddThemeStyleboxOverride("hover", _secondaryBtnHover ??= MakeBox(
            UiPalette.SurfaceHover, UiPalette.BorderStrong, 1, UiPalette.RadiusMd, UiPalette.SpaceMd, UiPalette.SpaceSm + 2));
        button.AddThemeStyleboxOverride("pressed", _secondaryBtnPressed ??= MakeBox(
            UiPalette.SurfacePressed, UiPalette.BorderStrong, 1, UiPalette.RadiusMd, UiPalette.SpaceMd, UiPalette.SpaceSm + 2));
        button.AddThemeStyleboxOverride("disabled", _secondaryBtnDisabled ??= MakeBox(
            UiPalette.WithAlpha(UiPalette.SurfaceBase, 0.50f), UiPalette.BorderSubtle, 1, UiPalette.RadiusMd, UiPalette.SpaceMd, UiPalette.SpaceSm + 2));
        button.AddThemeStyleboxOverride("focus", FocusRing());

        button.AddThemeFontOverride("font", BodySemiBold);
        button.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_hover_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_pressed_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_focus_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_disabled_color", UiPalette.TextMuted);
        button.AddThemeConstantOverride("icon_max_width", 18);
        button.AddThemeConstantOverride("h_separation", 8);
    }

    /// <summary>Styles a <see cref="Button"/> as a low-emphasis ghost button.</summary>
    public static void ApplyGhostButton(Button button)
    {
        button.AddThemeStyleboxOverride("normal", GhostButton());
        button.AddThemeStyleboxOverride("hover", _ghostBtnHover ??= MakeBox(
            UiPalette.WithAlpha(UiPalette.SurfaceHover, 0.65f), UiPalette.BorderSubtle, 1, UiPalette.RadiusMd, UiPalette.SpaceMd - 2, UiPalette.SpaceSm));
        button.AddThemeStyleboxOverride("pressed", _ghostBtnPressed ??= MakeBox(
            UiPalette.SurfacePressed, UiPalette.BorderSubtle, 1, UiPalette.RadiusMd, UiPalette.SpaceMd - 2, UiPalette.SpaceSm));
        button.AddThemeStyleboxOverride("focus", FocusRing());

        button.AddThemeFontOverride("font", BodyMedium);
        button.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        button.AddThemeColorOverride("font_hover_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_pressed_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_focus_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("icon_normal_color", UiPalette.TextSecondary);
        button.AddThemeColorOverride("icon_hover_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("icon_pressed_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("icon_focus_color", UiPalette.TextPrimary);
        button.AddThemeConstantOverride("icon_max_width", 16);
        button.AddThemeConstantOverride("h_separation", 8);
    }

    /// <summary>Styles a <see cref="Button"/> as a destructive / danger confirmation action.</summary>
    public static void ApplyDangerButton(Button button)
    {
        button.AddThemeStyleboxOverride("normal", DangerButton());
        button.AddThemeStyleboxOverride("hover", _dangerBtnHover ??= MakeBox(
            UiPalette.SemanticDangerHover, UiPalette.TextPrimary, 1, UiPalette.RadiusMd, UiPalette.SpaceMd, UiPalette.SpaceSm + 2));
        button.AddThemeStyleboxOverride("pressed", _dangerBtnPressed ??= MakeBox(
            UiPalette.SemanticDanger.Darkened(0.18f), UiPalette.SemanticDanger, 1, UiPalette.RadiusMd, UiPalette.SpaceMd, UiPalette.SpaceSm + 2));
        button.AddThemeStyleboxOverride("focus", FocusRingHighContrast());

        button.AddThemeFontOverride("font", BodyBold);
        button.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_hover_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_pressed_color", UiPalette.TextPrimary);
        button.AddThemeColorOverride("font_focus_color", UiPalette.TextPrimary);
        button.AddThemeConstantOverride("icon_max_width", 18);
        button.AddThemeConstantOverride("h_separation", 8);
    }

    /// <summary>Applies the athletic display font (optionally with tabular numerals) to a label or control.</summary>
    public static void ApplyDisplayFont(Control control, int fontSize, bool tabular = false)
    {
        control.AddThemeFontOverride("font", tabular ? DisplayTabularFont : DisplayFont);
        control.AddThemeFontSizeOverride("font_size", fontSize);
    }

    /// <summary>Resets cached theme resources (useful in tests or theme hot-reload).</summary>
    public static void ClearCache()
    {
        _cachedTheme = null;
    }

    // --- Internal Theme Construction ---

    private static Theme BuildTheme()
    {
        var theme = new Theme
        {
            DefaultFont = BodyFont,
            DefaultFontSize = 15
        };

        // Label
        theme.SetFont("font", "Label", BodyFont);
        theme.SetFontSize("font_size", "Label", 15);
        theme.SetColor("font_color", "Label", UiPalette.TextPrimary);

        // PanelContainer
        theme.SetStylebox("panel", "PanelContainer", Card());

        // Button (Secondary default)
        StyleBoxFlat btnNormal = SecondaryButton();
        StyleBoxFlat btnHover = _secondaryBtnHover ??= MakeBox(
            UiPalette.SurfaceHover, UiPalette.BorderStrong, 1, UiPalette.RadiusMd, UiPalette.SpaceMd, UiPalette.SpaceSm + 2);
        StyleBoxFlat btnPressed = _secondaryBtnPressed ??= MakeBox(
            UiPalette.SurfacePressed, UiPalette.BorderStrong, 1, UiPalette.RadiusMd, UiPalette.SpaceMd, UiPalette.SpaceSm + 2);
        StyleBoxFlat btnDisabled = _secondaryBtnDisabled ??= MakeBox(
            UiPalette.WithAlpha(UiPalette.SurfaceBase, 0.50f), UiPalette.BorderSubtle, 1, UiPalette.RadiusMd, UiPalette.SpaceMd, UiPalette.SpaceSm + 2);
        StyleBoxFlat focus = FocusRing();

        theme.SetFont("font", "Button", BodySemiBold);
        theme.SetFontSize("font_size", "Button", 15);
        theme.SetStylebox("normal", "Button", btnNormal);
        theme.SetStylebox("hover", "Button", btnHover);
        theme.SetStylebox("pressed", "Button", btnPressed);
        theme.SetStylebox("disabled", "Button", btnDisabled);
        theme.SetStylebox("focus", "Button", focus);
        theme.SetColor("font_color", "Button", UiPalette.TextPrimary);
        theme.SetColor("font_hover_color", "Button", UiPalette.TextPrimary);
        theme.SetColor("font_pressed_color", "Button", UiPalette.TextPrimary);
        theme.SetColor("font_focus_color", "Button", UiPalette.TextPrimary);
        theme.SetColor("font_disabled_color", "Button", UiPalette.TextMuted);
        theme.SetColor("icon_normal_color", "Button", UiPalette.TextPrimary);
        theme.SetColor("icon_hover_color", "Button", UiPalette.TextPrimary);
        theme.SetColor("icon_pressed_color", "Button", UiPalette.TextPrimary);
        theme.SetColor("icon_focus_color", "Button", UiPalette.TextPrimary);
        theme.SetColor("icon_disabled_color", "Button", UiPalette.TextMuted);
        theme.SetConstant("icon_max_width", "Button", 18);
        theme.SetConstant("h_separation", "Button", 8);

        // LineEdit
        _inputNormal ??= MakeBox(UiPalette.SurfacePressed, UiPalette.BorderStrong, 1, UiPalette.RadiusSm, 12, 8);
        _inputFocus ??= MakeBox(UiPalette.SurfacePressed, UiPalette.AccentFocus, 2, UiPalette.RadiusSm, 12, 8);
        theme.SetFont("font", "LineEdit", BodyFont);
        theme.SetFontSize("font_size", "LineEdit", 15);
        theme.SetStylebox("normal", "LineEdit", _inputNormal);
        theme.SetStylebox("focus", "LineEdit", _inputFocus);
        theme.SetColor("font_color", "LineEdit", UiPalette.TextPrimary);
        theme.SetColor("font_placeholder_color", "LineEdit", UiPalette.TextMuted);
        theme.SetColor("caret_color", "LineEdit", UiPalette.AccentPrimary);
        theme.SetColor("selection_color", "LineEdit", UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.35f));

        // TabBar
        _tabHover ??= MakeBox(UiPalette.SurfaceHover, UiPalette.BorderStrong, 1, UiPalette.RadiusSm, UiPalette.SpaceMd, UiPalette.SpaceSm + 2);
        theme.SetFont("font", "TabBar", BodySemiBold);
        theme.SetFontSize("font_size", "TabBar", 14);
        theme.SetStylebox("tab_selected", "TabBar", TabActive());
        theme.SetStylebox("tab_unselected", "TabBar", TabInactive());
        theme.SetStylebox("tab_hovered", "TabBar", _tabHover);
        theme.SetStylebox("tab_focus", "TabBar", focus);
        theme.SetColor("font_selected_color", "TabBar", UiPalette.TextPrimary);
        theme.SetColor("font_unselected_color", "TabBar", UiPalette.TextSecondary);
        theme.SetColor("font_hovered_color", "TabBar", UiPalette.TextPrimary);

        // ProgressBar
        StyleBoxFlat barBg = MakeBox(UiPalette.SurfacePressed, UiPalette.BorderSubtle, 1, UiPalette.RadiusPill, 0, 0);
        StyleBoxFlat barFill = MakeBox(UiPalette.AccentPrimary, UiPalette.AccentPrimary, 0, UiPalette.RadiusPill, 0, 0);
        theme.SetStylebox("background", "ProgressBar", barBg);
        theme.SetStylebox("fill", "ProgressBar", barFill);

        // HSlider
        StyleBoxFlat sliderTrack = MakeBox(UiPalette.SurfacePressed, UiPalette.BorderSubtle, 1, UiPalette.RadiusPill, 0, 3);
        StyleBoxFlat sliderFill = MakeBox(UiPalette.AccentPrimary, UiPalette.AccentPrimary, 0, UiPalette.RadiusPill, 0, 3);
        theme.SetStylebox("slider", "HSlider", sliderTrack);
        theme.SetStylebox("grabber_area", "HSlider", sliderFill);
        theme.SetStylebox("grabber_area_highlight", "HSlider", sliderFill);

        // ScrollBars
        StyleBoxFlat scrollTrack = MakeBox(UiPalette.WithAlpha(UiPalette.BgCanvas, 0.45f), new Color(0f, 0f, 0f, 0f), 0, UiPalette.RadiusPill, 2, 2);
        StyleBoxFlat scrollGrabber = MakeBox(UiPalette.WithAlpha(UiPalette.TextMuted, 0.55f), new Color(0f, 0f, 0f, 0f), 0, UiPalette.RadiusPill, 3, 3);
        StyleBoxFlat scrollGrabberHover = MakeBox(UiPalette.WithAlpha(UiPalette.TextSecondary, 0.80f), new Color(0f, 0f, 0f, 0f), 0, UiPalette.RadiusPill, 3, 3);
        theme.SetStylebox("scroll", "VScrollBar", scrollTrack);
        theme.SetStylebox("grabber", "VScrollBar", scrollGrabber);
        theme.SetStylebox("grabber_highlight", "VScrollBar", scrollGrabberHover);
        theme.SetStylebox("grabber_pressed", "VScrollBar", scrollGrabberHover);
        theme.SetStylebox("scroll", "HScrollBar", scrollTrack);
        theme.SetStylebox("grabber", "HScrollBar", scrollGrabber);
        theme.SetStylebox("grabber_highlight", "HScrollBar", scrollGrabberHover);
        theme.SetStylebox("grabber_pressed", "HScrollBar", scrollGrabberHover);

        // CheckBox / CheckButton
        theme.SetFont("font", "CheckBox", BodyMedium);
        theme.SetColor("font_color", "CheckBox", UiPalette.TextPrimary);
        theme.SetColor("font_hover_color", "CheckBox", UiPalette.TextPrimary);
        theme.SetColor("font_focus_color", "CheckBox", UiPalette.AccentFocus);
        theme.SetStylebox("focus", "CheckBox", focus);
        theme.SetFont("font", "CheckButton", BodyMedium);
        theme.SetColor("font_color", "CheckButton", UiPalette.TextPrimary);
        theme.SetStylebox("focus", "CheckButton", focus);

        // PopupMenu & Tooltip
        theme.SetStylebox("panel", "PopupMenu", ElevatedCard());
        theme.SetStylebox("hover", "PopupMenu", MakeBox(UiPalette.SurfaceHover, UiPalette.BorderSubtle, 0, UiPalette.RadiusSm, 10, 6));
        theme.SetColor("font_color", "PopupMenu", UiPalette.TextPrimary);
        theme.SetColor("font_hover_color", "PopupMenu", UiPalette.AccentFocus);
        theme.SetStylebox("panel", "TooltipPanel", ElevatedCard());
        theme.SetColor("font_color", "TooltipLabel", UiPalette.TextPrimary);

        return theme;
    }

    private static StyleBoxFlat MakeBox(
        Color bg,
        Color border,
        int borderWidth,
        int radius,
        float padH,
        float padV)
    {
        var box = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV
        };
        box.SetBorderWidthAll(borderWidth);
        box.SetCornerRadiusAll(radius);
        return box;
    }

    private static Font LoadFontOrFallback(string resPath)
    {
        if (ResourceLoader.Exists(resPath))
        {
            Font? loaded = ResourceLoader.Load<Font>(resPath);
            if (loaded is not null)
            {
                return loaded;
            }
        }

        // Fallback for fresh headless environments before Godot's editor has written .import metadata.
        if (FileAccess.FileExists(resPath))
        {
            byte[] bytes = FileAccess.GetFileAsBytes(resPath);
            if (bytes.Length > 0)
            {
                var fontFile = new FontFile
                {
                    Data = bytes
                };
                return fontFile;
            }
        }

        return ThemeDB.FallbackFont;
    }

    private static Font CreateTabularVariation(Font baseFont)
    {
        var variation = new FontVariation
        {
            BaseFont = baseFont,
            OpentypeFeatures = new Godot.Collections.Dictionary
            {
                ["tnum"] = 1
            }
        };
        return variation;
    }
}
