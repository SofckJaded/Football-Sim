using System;
using System.Collections.Generic;
using Godot;

namespace FootballSim.GodotClient.Ui.Widgets;

/// <summary>Descriptor for a single tab inside a <see cref="TabRail"/>.</summary>
public sealed record TabRailItem(string Id, string Label, string? IconName = null, int BadgeCount = 0);

/// <summary>
/// Horizontal broadcast tab rail with active emerald underline, optional unread badge counters, and
/// live device-aware <c>LB</c>/<c>RB</c> (<c>L1</c>/<c>R1</c> / <c>Q</c>/<c>E</c>) prompt glyphs on the ends.
/// </summary>
public partial class TabRail : PanelContainer
{
    private readonly List<TabRailItem> _tabs = new();
    private readonly List<Button> _buttons = new();
    private readonly List<Label> _badgeLabels = new();

    private HBoxContainer? _tabContainer;
    private TextureRect? _leftPrompt;
    private TextureRect? _rightPrompt;

    private int _activeIndex;
    private bool _handleGlobalShortcuts = true;

    /// <summary>Raised whenever the active tab changes.</summary>
    public event Action<int>? TabChanged;

    /// <summary>Number of tabs currently registered.</summary>
    public int TabCount => _tabs.Count;

    /// <summary>Index of the currently active tab.</summary>
    public int ActiveIndex => _activeIndex;

    /// <summary>Identifier of the currently active tab, or empty string if no tabs exist.</summary>
    public string ActiveTabId =>
        _activeIndex >= 0 && _activeIndex < _tabs.Count ? _tabs[_activeIndex].Id : string.Empty;

    /// <summary>When <c>true</c>, responds to <c>ui_tab_prev</c> / <c>ui_tab_next</c> while visible and unblocked.</summary>
    public bool HandleGlobalShortcuts
    {
        get => _handleGlobalShortcuts;
        set => _handleGlobalShortcuts = value;
    }

    public TabRail()
    {
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        CustomMinimumSize = new Vector2(0f, 46f);
        BuildLayout();
    }

    public override void _EnterTree()
    {
        InputDeviceTracker.DeviceChanged += OnDeviceChanged;
        RefreshPromptGlyphs();
    }

    public override void _ExitTree()
    {
        InputDeviceTracker.DeviceChanged -= OnDeviceChanged;
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (!_handleGlobalShortcuts || !IsVisibleInTree() || _tabs.Count <= 1)
        {
            return;
        }

        if (!UiFocusManager.IsAllowedInActiveModal(this))
        {
            return;
        }

        if (@event.IsActionPressed(UiInputRouter.ActionTabPrev, allowEcho: false))
        {
            SelectPrevious();
            GetViewport()?.SetInputAsHandled();
        }
        else if (@event.IsActionPressed(UiInputRouter.ActionTabNext, allowEcho: false))
        {
            SelectNext();
            GetViewport()?.SetInputAsHandled();
        }
    }

    /// <summary>Replaces all tabs and selects <paramref name="initialIndex"/>.</summary>
    public void SetTabs(IReadOnlyList<TabRailItem> tabs, int initialIndex = 0)
    {
        _tabs.Clear();
        _buttons.Clear();
        _badgeLabels.Clear();

        if (_tabContainer is not null)
        {
            foreach (Node child in _tabContainer.GetChildren())
            {
                _tabContainer.RemoveChild(child);
                child.QueueFree();
            }
        }

        for (int i = 0; i < tabs.Count; i++)
        {
            TabRailItem item = tabs[i];
            _tabs.Add(item);

            int capturedIndex = i;
            var wrapper = new HBoxContainer
            {
                Alignment = BoxContainer.AlignmentMode.Center,
                SizeFlagsHorizontal = SizeFlags.ExpandFill
            };
            wrapper.AddThemeConstantOverride("separation", 4);

            var button = new Button
            {
                Text = item.Label,
                FocusMode = FocusModeEnum.All,
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                CustomMinimumSize = new Vector2(0f, 38f)
            };
            if (!string.IsNullOrWhiteSpace(item.IconName))
            {
                button.Icon = UiIcons.GetIcon(item.IconName);
                button.ExpandIcon = false;
                button.AddThemeConstantOverride("icon_max_width", 16);
                button.AddThemeConstantOverride("h_separation", 6);
            }
            button.AddThemeFontOverride("font", UiTheme.BodySemiBold);
            button.AddThemeFontSizeOverride("font_size", 14);
            button.AddThemeStyleboxOverride("focus", UiTheme.FocusRing());
            button.Pressed += () => SelectTab(capturedIndex, notify: true);
            wrapper.AddChild(button);

            var badge = new Label
            {
                Visible = item.BadgeCount > 0,
                Text = item.BadgeCount > 0 ? FormatBadge(item.BadgeCount) : string.Empty,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                CustomMinimumSize = new Vector2(22f, 20f)
            };
            badge.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
            badge.AddThemeFontSizeOverride("font_size", 11);
            badge.AddThemeColorOverride("font_color", UiPalette.TextOnAccent);
            badge.AddThemeStyleboxOverride("normal", UiTheme.PillBadge(UiPalette.AccentPrimary, UiPalette.AccentPrimaryHover));
            wrapper.AddChild(badge);

            _tabContainer?.AddChild(wrapper);
            _buttons.Add(button);
            _badgeLabels.Add(badge);
        }

        _activeIndex = _tabs.Count > 0 ? Math.Clamp(initialIndex, 0, _tabs.Count - 1) : 0;
        UpdateTabStyles();
    }

    /// <summary>Selects a tab by index.</summary>
    public void SelectTab(int index, bool notify = true)
    {
        if (_tabs.Count == 0) return;

        int wrapped = ((index % _tabs.Count) + _tabs.Count) % _tabs.Count;
        bool changed = wrapped != _activeIndex;
        _activeIndex = wrapped;
        UpdateTabStyles();

        if (changed && notify)
        {
            TabChanged?.Invoke(_activeIndex);
        }
    }

    /// <summary>Cycles to the previous tab (wrapping around).</summary>
    public void SelectPrevious() => SelectTab(_activeIndex - 1, notify: true);

    /// <summary>Cycles to the next tab (wrapping around).</summary>
    public void SelectNext() => SelectTab(_activeIndex + 1, notify: true);

    /// <summary>Updates the optional pill badge count on tab <paramref name="index"/> (0 hides the badge).</summary>
    public void SetBadge(int index, int count)
    {
        if (index < 0 || index >= _badgeLabels.Count) return;

        int clamped = Math.Max(0, count);
        _tabs[index] = _tabs[index] with { BadgeCount = clamped };
        Label badge = _badgeLabels[index];
        badge.Visible = clamped > 0;
        badge.Text = clamped > 0 ? FormatBadge(clamped) : string.Empty;
    }

    private static string FormatBadge(int count) => count > 99 ? "99+" : count.ToString();

    /// <summary>Refreshes the end-cap shoulder/key prompt glyphs for the active input device.</summary>
    public void RefreshPromptGlyphs()
    {
        InputDeviceFamily device = InputDeviceTracker.ActiveDevice;
        if (_leftPrompt is not null)
        {
            Texture2D leftTex = UiIcons.GetPrompt(InputPromptGlyph.TabPrev, device);
            _leftPrompt.Texture = leftTex;
            _leftPrompt.CustomMinimumSize = UiIcons.ComputePromptDisplaySize(leftTex, targetHeight: 17f);
        }
        if (_rightPrompt is not null)
        {
            Texture2D rightTex = UiIcons.GetPrompt(InputPromptGlyph.TabNext, device);
            _rightPrompt.Texture = rightTex;
            _rightPrompt.CustomMinimumSize = UiIcons.ComputePromptDisplaySize(rightTex, targetHeight: 17f);
        }
    }

    private void BuildLayout()
    {
        var bg = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfaceBase,
            BorderColor = UiPalette.BorderSubtle,
            BorderWidthBottom = 1,
            ContentMarginLeft = UiPalette.SpaceSm,
            ContentMarginRight = UiPalette.SpaceSm,
            ContentMarginTop = 4,
            ContentMarginBottom = 4
        };
        bg.SetCornerRadiusAll(UiPalette.RadiusMd);
        AddThemeStyleboxOverride("panel", bg);

        var row = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        row.AddThemeConstantOverride("separation", UiPalette.SpaceSm);
        AddChild(row);

        _leftPrompt = CreatePromptIcon();
        row.AddChild(_leftPrompt);

        _tabContainer = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        _tabContainer.AddThemeConstantOverride("separation", 6);
        row.AddChild(_tabContainer);

        _rightPrompt = CreatePromptIcon();
        row.AddChild(_rightPrompt);
    }

    private static TextureRect CreatePromptIcon() => new()
    {
        CustomMinimumSize = new Vector2(18f, 17f),
        ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
        StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
        TextureFilter = TextureFilterEnum.LinearWithMipmaps,
        SizeFlagsVertical = SizeFlags.ShrinkCenter,
        Modulate = UiPalette.TextSecondary,
        MouseFilter = MouseFilterEnum.Ignore
    };

    private void OnDeviceChanged(InputDeviceFamily _)
    {
        RefreshPromptGlyphs();
    }

    private void UpdateTabStyles()
    {
        StyleBoxFlat active = UiTheme.TabActive();
        StyleBoxFlat inactive = UiTheme.TabInactive();

        for (int i = 0; i < _buttons.Count; i++)
        {
            bool isActive = i == _activeIndex;
            Button btn = _buttons[i];
            btn.AddThemeStyleboxOverride("normal", isActive ? active : inactive);
            btn.AddThemeStyleboxOverride("hover", isActive ? active : UiTheme.SecondaryButton());
            btn.AddThemeStyleboxOverride("pressed", active);
            btn.AddThemeColorOverride("font_color", isActive ? UiPalette.TextPrimary : UiPalette.TextSecondary);
            btn.AddThemeColorOverride("font_hover_color", UiPalette.TextPrimary);
            btn.AddThemeColorOverride("icon_normal_color", isActive ? UiPalette.AccentPrimary : UiPalette.TextSecondary);
        }
    }
}
