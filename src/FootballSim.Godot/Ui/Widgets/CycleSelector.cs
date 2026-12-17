using System;
using System.Collections.Generic;
using Godot;

namespace FootballSim.GodotClient.Ui.Widgets;

/// <summary>Single selectable option displayed inside a <see cref="CycleSelector"/>.</summary>
public sealed record CycleOption(
    string Label,
    object? Value = null,
    Texture2D? Icon = null,
    Color? BadgeColor = null,
    string? Subtitle = null);

/// <summary>
/// Gamepad-native horizontal cycle selector (<c>Label | &lt; [Badge] Value &gt;</c>) that replaces fragile
/// native <see cref="OptionButton"/> popups. Supports D-pad/Left-Stick Left/Right cycling, optional
/// full-picker trigger on Accept/center click, and unmistakable <see cref="UiTheme.FocusRing"/> feedback.
/// </summary>
public partial class CycleSelector : PanelContainer
{
    private readonly List<CycleOption> _items = new();
    private int _selectedIndex = -1;

    private Label? _captionLabel;
    private Button? _prevButton;
    private Button? _nextButton;
    private TextureRect? _iconRect;
    private ColorRect? _colorSwatch;
    private Label? _valueLabel;
    private Label? _subtitleLabel;
    private PanelContainer? _pill;

    private StyleBoxFlat? _normalStyle;
    private StyleBoxFlat? _focusedStyle;

    private string _caption = string.Empty;
    private bool _wrapAround = true;
    private bool _disabled;

    /// <summary>Raised whenever <see cref="SelectedIndex"/> changes.</summary>
    public event Action<int>? SelectedIndexChanged;

    /// <summary>
    /// Optional hook raised when the user presses Accept (<c>A</c>/<c>Enter</c>) or clicks the center
    /// pill. When subscribed, large lists (e.g. clubs) can open a dedicated picker modal.
    /// </summary>
    public event Action? PickerRequested;

    /// <summary>Optional left-aligned field caption.</summary>
    public string Caption
    {
        get => _caption;
        set
        {
            _caption = value ?? string.Empty;
            if (_captionLabel is not null)
            {
                _captionLabel.Text = _caption;
                _captionLabel.Visible = !string.IsNullOrEmpty(_caption);
            }
        }
    }

    /// <summary>Whether cycling past the first/last item wraps around (default <c>true</c>).</summary>
    public bool WrapAround
    {
        get => _wrapAround;
        set
        {
            _wrapAround = value;
            UpdateVisuals();
        }
    }

    /// <summary>Disables interaction and dims the selector when <c>true</c>.</summary>
    public bool Disabled
    {
        get => _disabled;
        set
        {
            _disabled = value;
            FocusMode = _disabled ? FocusModeEnum.None : FocusModeEnum.All;
            UpdateVisuals();
        }
    }

    /// <summary>Number of items currently loaded.</summary>
    public int ItemCount => _items.Count;

    /// <summary>Current selected index, or <c>-1</c> when empty.</summary>
    public int SelectedIndex
    {
        get => _selectedIndex;
        set => Select(value, notify: true);
    }

    /// <summary>Current selected option, or <c>null</c> when empty.</summary>
    public CycleOption? SelectedItem =>
        _selectedIndex >= 0 && _selectedIndex < _items.Count ? _items[_selectedIndex] : null;

    public CycleSelector()
    {
        FocusMode = FocusModeEnum.All;
        MouseFilter = MouseFilterEnum.Stop;
        CustomMinimumSize = new Vector2(0f, 44f);
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        BuildLayout();
    }

    public override void _EnterTree()
    {
        FocusEntered += OnFocusChanged;
        FocusExited += OnFocusChanged;
        UpdateFocusStyle();
    }

    public override void _ExitTree()
    {
        FocusEntered -= OnFocusChanged;
        FocusExited -= OnFocusChanged;
    }

    /// <summary>Populates the selector with rich <see cref="CycleOption"/> entries.</summary>
    public void SetItems(IReadOnlyList<CycleOption> items, int initialIndex = 0)
    {
        _items.Clear();
        for (int i = 0; i < items.Count; i++)
        {
            _items.Add(items[i]);
        }

        _selectedIndex = _items.Count > 0
            ? Math.Clamp(initialIndex, 0, _items.Count - 1)
            : -1;
        UpdateVisuals();
    }

    /// <summary>Populates the selector with plain text labels.</summary>
    public void SetItems(IReadOnlyList<string> labels, int initialIndex = 0)
    {
        var list = new List<CycleOption>(labels.Count);
        for (int i = 0; i < labels.Count; i++)
        {
            list.Add(new CycleOption(labels[i], i));
        }
        SetItems(list, initialIndex);
    }

    /// <summary>Selects <paramref name="index"/>, optionally suppressing <see cref="SelectedIndexChanged"/>.</summary>
    public void Select(int index, bool notify = true)
    {
        if (_items.Count == 0)
        {
            _selectedIndex = -1;
            UpdateVisuals();
            return;
        }

        int clamped = _wrapAround
            ? ((index % _items.Count) + _items.Count) % _items.Count
            : Math.Clamp(index, 0, _items.Count - 1);

        bool changed = clamped != _selectedIndex;
        _selectedIndex = clamped;
        UpdateVisuals();

        if (changed && notify)
        {
            SelectedIndexChanged?.Invoke(_selectedIndex);
        }
    }

    /// <summary>Cycles to the previous option.</summary>
    public void SelectPrevious()
    {
        if (_disabled || _items.Count <= 1) return;
        Select(_selectedIndex - 1, notify: true);
    }

    /// <summary>Cycles to the next option.</summary>
    public void SelectNext()
    {
        if (_disabled || _items.Count <= 1) return;
        Select(_selectedIndex + 1, notify: true);
    }

    /// <summary>Activates the picker if subscribed; otherwise advances to the next option.</summary>
    public void Activate()
    {
        if (_disabled || _items.Count == 0) return;

        if (PickerRequested is not null)
        {
            PickerRequested.Invoke();
        }
        else
        {
            SelectNext();
        }
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (_disabled) return;

        if (@event.IsActionPressed("ui_left", allowEcho: true))
        {
            SelectPrevious();
            AcceptEvent();
            return;
        }

        if (@event.IsActionPressed("ui_right", allowEcho: true))
        {
            SelectNext();
            AcceptEvent();
            return;
        }

        if (@event.IsActionPressed("ui_accept", allowEcho: false))
        {
            Activate();
            AcceptEvent();
            return;
        }

        if (@event is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
        {
            GrabFocus();
            Activate();
            AcceptEvent();
        }
    }

    private void BuildLayout()
    {
        _normalStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfaceElevated,
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = UiPalette.SpaceMd,
            ContentMarginRight = UiPalette.SpaceSm,
            ContentMarginTop = 6,
            ContentMarginBottom = 6
        };
        _normalStyle.SetBorderWidthAll(1);
        _normalStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        _focusedStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfaceHover,
            BorderColor = UiPalette.AccentFocus,
            ShadowColor = UiPalette.WithAlpha(UiPalette.AccentFocus, 0.30f),
            ShadowSize = 6,
            ContentMarginLeft = UiPalette.SpaceMd,
            ContentMarginRight = UiPalette.SpaceSm,
            ContentMarginTop = 6,
            ContentMarginBottom = 6
        };
        _focusedStyle.SetBorderWidthAll(2);
        _focusedStyle.SetCornerRadiusAll(UiPalette.RadiusMd);

        AddThemeStyleboxOverride("panel", _normalStyle);

        var row = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        row.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        AddChild(row);

        _captionLabel = new Label
        {
            Visible = false,
            CustomMinimumSize = new Vector2(140f, 0f),
            VerticalAlignment = VerticalAlignment.Center
        };
        _captionLabel.AddThemeFontOverride("font", UiTheme.BodyMedium);
        _captionLabel.AddThemeFontSizeOverride("font_size", 14);
        _captionLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        row.AddChild(_captionLabel);

        _prevButton = CreateChevronButton("chevron-left", SelectPrevious);
        row.AddChild(_prevButton);

        _pill = new PanelContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Pass
        };
        var pillStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.BgCanvas, 0.45f),
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = UiPalette.SpaceSm + 2,
            ContentMarginRight = UiPalette.SpaceSm + 2,
            ContentMarginTop = 4,
            ContentMarginBottom = 4
        };
        pillStyle.SetBorderWidthAll(1);
        pillStyle.SetCornerRadiusAll(UiPalette.RadiusSm);
        _pill.AddThemeStyleboxOverride("panel", pillStyle);
        row.AddChild(_pill);

        var center = new HBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        center.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        _pill.AddChild(center);

        _colorSwatch = new ColorRect
        {
            Visible = false,
            CustomMinimumSize = new Vector2(10f, 18f),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        center.AddChild(_colorSwatch);

        _iconRect = new TextureRect
        {
            Visible = false,
            CustomMinimumSize = new Vector2(22f, 22f),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            MouseFilter = MouseFilterEnum.Ignore
        };
        center.AddChild(_iconRect);

        var textStack = new VBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        textStack.AddThemeConstantOverride("separation", 0);
        center.AddChild(textStack);

        _valueLabel = new Label
        {
            Text = "—",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        _valueLabel.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        _valueLabel.AddThemeFontSizeOverride("font_size", 15);
        _valueLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        textStack.AddChild(_valueLabel);

        _subtitleLabel = new Label
        {
            Visible = false,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            MouseFilter = MouseFilterEnum.Ignore
        };
        _subtitleLabel.AddThemeFontOverride("font", UiTheme.BodyFont);
        _subtitleLabel.AddThemeFontSizeOverride("font_size", 11);
        _subtitleLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        textStack.AddChild(_subtitleLabel);

        _nextButton = CreateChevronButton("chevron-right", SelectNext);
        row.AddChild(_nextButton);
    }

    private Button CreateChevronButton(string iconName, Action onPress)
    {
        var btn = new Button
        {
            Icon = UiIcons.GetIcon(iconName),
            FocusMode = FocusModeEnum.None,
            CustomMinimumSize = new Vector2(30f, 30f),
            IconAlignment = HorizontalAlignment.Center,
            ExpandIcon = false,
            TextureFilter = TextureFilterEnum.LinearWithMipmaps
        };

        var normal = new StyleBoxFlat
        {
            BgColor = new Color(0f, 0f, 0f, 0f),
            ContentMarginLeft = 4,
            ContentMarginRight = 4,
            ContentMarginTop = 4,
            ContentMarginBottom = 4
        };
        normal.SetCornerRadiusAll(UiPalette.RadiusSm);

        var hover = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceHover, 0.85f),
            BorderColor = UiPalette.BorderSubtle,
            ContentMarginLeft = 4,
            ContentMarginRight = 4,
            ContentMarginTop = 4,
            ContentMarginBottom = 4
        };
        hover.SetBorderWidthAll(1);
        hover.SetCornerRadiusAll(UiPalette.RadiusSm);

        var pressed = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfacePressed,
            ContentMarginLeft = 4,
            ContentMarginRight = 4,
            ContentMarginTop = 4,
            ContentMarginBottom = 4
        };
        pressed.SetCornerRadiusAll(UiPalette.RadiusSm);

        btn.AddThemeStyleboxOverride("normal", normal);
        btn.AddThemeStyleboxOverride("hover", hover);
        btn.AddThemeStyleboxOverride("pressed", pressed);
        btn.AddThemeStyleboxOverride("disabled", normal);
        btn.AddThemeColorOverride("icon_normal_color", UiPalette.TextSecondary);
        btn.AddThemeColorOverride("icon_hover_color", UiPalette.AccentPrimary);
        btn.AddThemeColorOverride("icon_pressed_color", UiPalette.AccentPrimary);
        btn.AddThemeColorOverride("icon_disabled_color", UiPalette.WithAlpha(UiPalette.TextMuted, 0.35f));
        btn.AddThemeConstantOverride("icon_max_width", 14);

        btn.Pressed += () =>
        {
            GrabFocus();
            onPress();
        };
        return btn;
    }

    private void OnFocusChanged()
    {
        UpdateFocusStyle();
    }

    private void UpdateFocusStyle()
    {
        if (_normalStyle is null || _focusedStyle is null) return;
        AddThemeStyleboxOverride("panel", HasFocus() ? _focusedStyle : _normalStyle);
    }

    private void UpdateVisuals()
    {
        CycleOption? item = SelectedItem;
        if (_valueLabel is not null)
        {
            _valueLabel.Text = item?.Label ?? "—";
            _valueLabel.AddThemeColorOverride("font_color", _disabled ? UiPalette.TextMuted : UiPalette.TextPrimary);
        }

        if (_subtitleLabel is not null)
        {
            bool hasSub = !string.IsNullOrWhiteSpace(item?.Subtitle);
            _subtitleLabel.Visible = hasSub;
            _subtitleLabel.Text = item?.Subtitle ?? string.Empty;
        }

        if (_iconRect is not null)
        {
            _iconRect.Visible = item?.Icon is not null;
            _iconRect.Texture = item?.Icon;
        }

        if (_colorSwatch is not null)
        {
            _colorSwatch.Visible = item?.BadgeColor.HasValue == true;
            if (item?.BadgeColor is { } color)
            {
                _colorSwatch.Color = color;
            }
        }

        bool canPrev = !_disabled && _items.Count > 1 && (_wrapAround || _selectedIndex > 0);
        bool canNext = !_disabled && _items.Count > 1 && (_wrapAround || _selectedIndex < _items.Count - 1);
        if (_prevButton is not null) _prevButton.Disabled = !canPrev;
        if (_nextButton is not null) _nextButton.Disabled = !canNext;
    }
}
