using System;
using System.Collections.Generic;
using Godot;

namespace FootballSim.GodotClient.Ui.Widgets;

/// <summary>Single action hint entry displayed inside a <see cref="FooterHintBar"/>.</summary>
public readonly record struct FooterHintItem(InputPromptGlyph Glyph, string Label);

/// <summary>
/// Slim bottom bar showing contextual action pills with live device-aware SVG prompt glyphs
/// (e.g. <c>[A] Select   [B] Back   [LB/RB] Switch Tab</c>) that automatically switch between
/// Keyboard/Mouse, Xbox, and PlayStation glyphs whenever <see cref="InputDeviceTracker.ActiveDevice"/> changes.
/// </summary>
public partial class FooterHintBar : PanelContainer
{
    private readonly List<FooterHintItem> _hints = new();
    private readonly List<TextureRect> _glyphRects = new();
    private HBoxContainer? _row;
    private Label? _rightMetaLabel;

    /// <summary>Number of hints currently displayed.</summary>
    public int HintCount => _hints.Count;

    public FooterHintBar()
    {
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        CustomMinimumSize = new Vector2(0f, 38f);
        MouseFilter = MouseFilterEnum.Ignore;
        BuildLayout();
    }

    public override void _EnterTree()
    {
        InputDeviceTracker.DeviceChanged += OnDeviceChanged;
        RefreshGlyphs();
    }

    public override void _ExitTree()
    {
        InputDeviceTracker.DeviceChanged -= OnDeviceChanged;
    }

    /// <summary>Replaces the bar's displayed hints.</summary>
    public void SetHints(params FooterHintItem[] hints)
    {
        SetHints((IReadOnlyList<FooterHintItem>)hints);
    }

    /// <summary>Replaces the bar's displayed hints.</summary>
    public void SetHints(IReadOnlyList<FooterHintItem> hints)
    {
        _hints.Clear();
        _glyphRects.Clear();

        if (_row is not null)
        {
            foreach (Node child in _row.GetChildren())
            {
                _row.RemoveChild(child);
                child.QueueFree();
            }
        }

        InputDeviceFamily device = InputDeviceTracker.ActiveDevice;
        for (int i = 0; i < hints.Count; i++)
        {
            FooterHintItem hint = hints[i];
            _hints.Add(hint);

            var pill = new HBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                MouseFilter = MouseFilterEnum.Ignore
            };
            pill.AddThemeConstantOverride("separation", 6);

            Texture2D glyphTexture = UiIcons.GetPrompt(hint.Glyph, device);
            var icon = new TextureRect
            {
                Texture = glyphTexture,
                CustomMinimumSize = UiIcons.ComputePromptDisplaySize(glyphTexture, targetHeight: 16f),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                TextureFilter = TextureFilterEnum.LinearWithMipmaps,
                SizeFlagsVertical = SizeFlags.ShrinkCenter,
                Modulate = UiPalette.TextPrimary,
                MouseFilter = MouseFilterEnum.Ignore
            };
            pill.AddChild(icon);
            _glyphRects.Add(icon);

            var label = new Label
            {
                Text = hint.Label,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = MouseFilterEnum.Ignore
            };
            label.AddThemeFontOverride("font", UiTheme.BodyMedium);
            label.AddThemeFontSizeOverride("font_size", 13);
            label.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
            pill.AddChild(label);

            _row?.AddChild(pill);
        }
    }

    /// <summary>Updates all displayed prompt glyph textures for the current <see cref="InputDeviceTracker.ActiveDevice"/>.</summary>
    public void RefreshGlyphs()
    {
        InputDeviceFamily device = InputDeviceTracker.ActiveDevice;
        int count = Math.Min(_hints.Count, _glyphRects.Count);
        for (int i = 0; i < count; i++)
        {
            Texture2D tex = UiIcons.GetPrompt(_hints[i].Glyph, device);
            _glyphRects[i].Texture = tex;
            _glyphRects[i].CustomMinimumSize = UiIcons.ComputePromptDisplaySize(tex, targetHeight: 16f);
        }
    }

    /// <summary>
    /// Sets an optional quiet right-aligned metadata tag (e.g. a development build watermark),
    /// leaving the hint pills cleanly aligned. Pass <c>null</c> or empty to hide it.
    /// </summary>
    public void SetRightMetaText(string? text, Color? color = null)
    {
        if (_rightMetaLabel is null) return;
        bool visible = !string.IsNullOrWhiteSpace(text);
        _rightMetaLabel.Visible = visible;
        _rightMetaLabel.Text = visible ? text : string.Empty;
        _rightMetaLabel.AddThemeColorOverride("font_color", color ?? UiPalette.TextMuted);
    }

    /// <summary>
    /// Configures the bar for compact edge-to-edge use inside modal dialogs (tighter horizontal margins
    /// and centered or left-aligned hints so it never creates an inset sub-box).
    /// </summary>
    public void SetCompactModalStyle(int horizontalPadding = 24, bool centerHints = false)
    {
        CustomMinimumSize = new Vector2(0f, 34f);

        var style = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.BgCanvas, 0.52f),
            BorderColor = UiPalette.BorderSubtle,
            BorderWidthTop = 1,
            ContentMarginLeft = horizontalPadding,
            ContentMarginRight = horizontalPadding,
            ContentMarginTop = 8,
            ContentMarginBottom = 8
        };
        AddThemeStyleboxOverride("panel", style);

        if (_row is not null)
        {
            _row.Alignment = centerHints
                ? BoxContainer.AlignmentMode.Center
                : BoxContainer.AlignmentMode.Begin;
        }
    }

    private void BuildLayout()
    {
        var style = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.BgCanvas, 0.78f),
            BorderColor = new Color(1f, 1f, 1f, 0.12f),
            BorderWidthTop = 1,
            ContentMarginLeft = 44,
            ContentMarginRight = 44,
            ContentMarginTop = 7,
            ContentMarginBottom = 7
        };
        AddThemeStyleboxOverride("panel", style);

        var outer = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Begin,
            MouseFilter = MouseFilterEnum.Ignore
        };
        outer.AddThemeConstantOverride("separation", UiPalette.SpaceMd);
        AddChild(outer);

        _row = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Begin,
            MouseFilter = MouseFilterEnum.Ignore
        };
        _row.AddThemeConstantOverride("separation", UiPalette.SpaceLg);
        outer.AddChild(_row);

        _rightMetaLabel = new Label
        {
            Visible = false,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            MouseFilter = MouseFilterEnum.Ignore
        };
        _rightMetaLabel.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        _rightMetaLabel.AddThemeFontSizeOverride("font_size", 11);
        _rightMetaLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        outer.AddChild(_rightMetaLabel);
    }

    private void OnDeviceChanged(InputDeviceFamily _)
    {
        RefreshGlyphs();
    }
}
