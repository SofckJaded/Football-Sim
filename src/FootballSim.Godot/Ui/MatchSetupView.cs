using System;
using System.Collections.Generic;
using FootballSim;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.Presentation;
using Godot;

namespace FootballSim.GodotClient.Ui;

/// <summary>
/// Stage U3 Match Setup ("Matchday Lobby"): horizontal Home vs. Away broadcast split layout with
/// live club-tinted <see cref="LiquidGlassPanel"/> cards, procedural 72px crests, division and club
/// <see cref="CycleSelector"/>s, XI OVR / tactical identity / cohesion <see cref="StatBar"/> readouts,
/// quick Swap/Randomize actions, and a bottom Match Rules bar with a live <see cref="PositionZonePreview"/>.
/// </summary>
public partial class MatchSetupView : VBoxContainer
{
    private sealed class ClubSidePanel
    {
        public required bool IsHome { get; init; }
        public required LiquidGlassPanel Card { get; init; }
        public required Label DivisionBadge { get; init; }
        public required ClubCrestControl Crest { get; init; }
        public required Label ClubNameLabel { get; init; }
        public required Label ShortCodePill { get; init; }
        public required Label OvrValueLabel { get; init; }
        public required CycleSelector DivisionSelector { get; init; }
        public required CycleSelector ClubSelector { get; init; }
        public required Button BrowseButton { get; init; }
        public required CycleSelector KitSelector { get; init; }
        public required ColorRect KitSwatchPrimary { get; init; }
        public required ColorRect KitSwatchSecondary { get; init; }
        public required Label KitPreviewLabel { get; init; }
        public required Label TacticalPill { get; init; }
        public required StatBar CohesionBar { get; init; }
    }

    private readonly bool _worldReady;
    private readonly string _worldError;
    private readonly Random _rng = new();

    private ClubSidePanel _homePanel = null!;
    private ClubSidePanel _awayPanel = null!;
    private Button _swapButton = null!;
    private Button _randomButton = null!;
    private Label _kitClashWarning = null!;
    private PositionZonePreview _positionPreview = null!;
    private CycleSelector _positionSelector = null!;
    private CycleSelector _halfLengthSelector = null!;
    private CycleSelector? _debugSelector;
    private Button _backButton = null!;
    private Button _kickOffButton = null!;

    private int _homeClubId;
    private int _awayClubId;
    private bool _suppressCallbacks;

    /// <summary>Raised when the user presses Kick Off.</summary>
    public event Action? KickOffRequested;

    /// <summary>Raised when the user presses Back.</summary>
    public event Action? BackRequested;

    /// <summary>
    /// Raised when the user opens the scalable Club Browser for either side
    /// (<c>isHome</c>, <c>currentClubId</c>, <c>currentTier</c>, <c>accentColor</c>).
    /// </summary>
    public event Action<bool, int, int, Color>? BrowseClubsRequested;

    /// <summary>Raised whenever either club changes so the backdrop tint stays in sync.</summary>
    public event Action<Color, Color>? ClubTintsChanged;

    /// <summary>Selected Home world club id, or <see cref="QuickMatchWorld.GenericClubId"/>.</summary>
    public int HomeClubId => _homeClubId;

    /// <summary>Selected Away world club id, or <see cref="QuickMatchWorld.GenericClubId"/>.</summary>
    public int AwayClubId => _awayClubId;

    /// <summary>Selected Home pre-match kit mode.</summary>
    public KitSelectionMode HomeKitMode =>
        _homePanel.KitSelector.SelectedItem?.Value is KitSelectionMode m ? m : KitSelectionMode.Auto;

    /// <summary>Selected Away pre-match kit mode.</summary>
    public KitSelectionMode AwayKitMode =>
        _awayPanel.KitSelector.SelectedItem?.Value is KitSelectionMode m ? m : KitSelectionMode.Auto;

    /// <summary>Selected position index in <see cref="MatchPositions.All"/>.</summary>
    public int SelectedPositionIndex => Math.Clamp(_positionSelector.SelectedIndex, 0, MatchPositions.All.Count - 1);

    /// <summary>Selected half length in real minutes.</summary>
    public int SelectedHalfLengthMinutes =>
        MatchPresets.HalfLengthMinuteOptions[
            Math.Clamp(_halfLengthSelector.SelectedIndex, 0, MatchPresets.HalfLengthMinuteOptions.Count - 1)];

    /// <summary>Whether AI visual debug overlay is enabled (always false when developer tools are hidden).</summary>
    public bool DebugModeEnabled => GameSettings.ShowDeveloperTools && _debugSelector?.SelectedIndex == 1;

    /// <summary>Preferred initial focus target when entering Match Setup.</summary>
    public Control InitialFocusControl => _worldReady ? _homePanel.ClubSelector : _positionSelector;

    // Exposed controls for headless verification & tests.
    internal CycleSelector HomeDivisionSelector => _homePanel.DivisionSelector;
    internal CycleSelector HomeClubSelector => _homePanel.ClubSelector;
    internal Button HomeBrowseButton => _homePanel.BrowseButton;
    internal CycleSelector HomeKitSelector => _homePanel.KitSelector;
    internal CycleSelector AwayDivisionSelector => _awayPanel.DivisionSelector;
    internal CycleSelector AwayClubSelector => _awayPanel.ClubSelector;
    internal Button AwayBrowseButton => _awayPanel.BrowseButton;
    internal CycleSelector AwayKitSelector => _awayPanel.KitSelector;
    internal Button SwapSidesButton => _swapButton;
    internal Button RandomizeButton => _randomButton;
    internal CycleSelector PositionSelector => _positionSelector;
    internal CycleSelector HalfLengthSelector => _halfLengthSelector;
    internal CycleSelector? DebugSelector => _debugSelector;
    internal Button KickOffButton => _kickOffButton;
    internal Button BackButton => _backButton;
    internal PositionZonePreview PositionPreview => _positionPreview;

    public MatchSetupView()
    {
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        SizeFlagsVertical = SizeFlags.ExpandFill;
        AddThemeConstantOverride("separation", 12);

        _worldReady = QuickMatchWorld.TryEnsureLoaded(out _worldError);
        _homeClubId = _worldReady ? NormalizeClubId(GameSettings.HomeClubId) : QuickMatchWorld.GenericClubId;
        _awayClubId = _worldReady ? NormalizeClubId(GameSettings.AwayClubId) : QuickMatchWorld.GenericClubId;

        BuildLayout();
        ApplySideSelection(_homePanel, _homeClubId, syncSelectors: true);
        ApplySideSelection(_awayPanel, _awayClubId, syncSelectors: true);
        RefreshKitPreviews();
        UpdatePositionPreview();
        EmitClubTints();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (!IsVisibleInTree() || UiFocusManager.ModalDepth > 0 || !_worldReady) return;

        // Gamepad [X] / Keyboard [R] -> Randomize matchup.
        if ((@event is InputEventJoypadButton jbX && jbX.Pressed && jbX.ButtonIndex == JoyButton.X) ||
            (@event is InputEventKey keyR && keyR.Pressed && !keyR.Echo && keyR.Keycode == Key.R))
        {
            RandomizeMatchup();
            GetViewport()?.SetInputAsHandled();
            return;
        }

        // Gamepad [Y] / Keyboard [S] -> Swap Home & Away sides.
        if ((@event is InputEventJoypadButton jbY && jbY.Pressed && jbY.ButtonIndex == JoyButton.Y) ||
            (@event is InputEventKey keyS && keyS.Pressed && !keyS.Echo && keyS.Keycode == Key.S))
        {
            SwapSides();
            GetViewport()?.SetInputAsHandled();
        }
    }

    /// <summary>Sets the Home club programmatically (e.g. from <see cref="ClubBrowserModal"/>).</summary>
    public void SetHomeClub(int clubId)
    {
        _homeClubId = _worldReady ? NormalizeClubId(clubId) : QuickMatchWorld.GenericClubId;
        ApplySideSelection(_homePanel, _homeClubId, syncSelectors: true);
        RefreshKitPreviews();
        UpdatePositionPreview();
        EmitClubTints();
    }

    /// <summary>Sets the Away club programmatically (e.g. from <see cref="ClubBrowserModal"/>).</summary>
    public void SetAwayClub(int clubId)
    {
        _awayClubId = _worldReady ? NormalizeClubId(clubId) : QuickMatchWorld.GenericClubId;
        ApplySideSelection(_awayPanel, _awayClubId, syncSelectors: true);
        RefreshKitPreviews();
        EmitClubTints();
    }

    /// <summary>Swaps Home and Away clubs cleanly.</summary>
    public void SwapSides()
    {
        (_homeClubId, _awayClubId) = (_awayClubId, _homeClubId);
        int homeKitIdx = _homePanel.KitSelector.SelectedIndex;
        int awayKitIdx = _awayPanel.KitSelector.SelectedIndex;
        _homePanel.KitSelector.Select(awayKitIdx, notify: false);
        _awayPanel.KitSelector.Select(homeKitIdx, notify: false);
        ApplySideSelection(_homePanel, _homeClubId, syncSelectors: true);
        ApplySideSelection(_awayPanel, _awayClubId, syncSelectors: true);
        RefreshKitPreviews();
        UpdatePositionPreview();
        EmitClubTints();
    }

    /// <summary>Picks two distinct random world clubs for an instant exhibition matchup.</summary>
    public void RandomizeMatchup()
    {
        if (!_worldReady || QuickMatchWorld.AllClubs.Count < 2) return;

        IReadOnlyList<QuickMatchClubEntry> all = QuickMatchWorld.AllClubs;
        int homeIdx = _rng.Next(all.Count);
        int awayIdx = _rng.Next(all.Count - 1);
        if (awayIdx >= homeIdx) awayIdx++;

        _homeClubId = all[homeIdx].ClubId;
        _awayClubId = all[awayIdx].ClubId;
        _homePanel.KitSelector.Select(0, notify: false);
        _awayPanel.KitSelector.Select(0, notify: false);
        ApplySideSelection(_homePanel, _homeClubId, syncSelectors: true);
        ApplySideSelection(_awayPanel, _awayClubId, syncSelectors: true);
        RefreshKitPreviews();
        UpdatePositionPreview();
        EmitClubTints();
    }

    /// <summary>Builds the <see cref="QuickMatchTeamSetup"/> snapshot for the currently selected clubs.</summary>
    public QuickMatchTeamSetup? BuildTeamSetup() =>
        _worldReady ? QuickMatchWorld.BuildTeamSetup(_homeClubId, _awayClubId) : null;

    /// <summary>Persists all current Match Setup selections into <see cref="GameSettings"/>.</summary>
    public void PersistSelectionsToSettings()
    {
        GameSettings.SetLastPositionIndex(SelectedPositionIndex);
        GameSettings.SetHalfLengthMinutes(SelectedHalfLengthMinutes);
        GameSettings.SetDebugMode(DebugModeEnabled);
        if (_worldReady)
        {
            GameSettings.SetMatchClubs(_homeClubId, _awayClubId);
        }
        GameSettings.Save();
    }

    private void BuildLayout()
    {
        if (!_worldReady)
        {
            var warning = new Label
            {
                Text = $"World club pack unavailable ({_worldError}). Using balanced generic Home & Away sides.",
                AutowrapMode = TextServer.AutowrapMode.WordSmart
            };
            warning.AddThemeFontOverride("font", UiTheme.BodyMedium);
            warning.AddThemeFontSizeOverride("font_size", 12);
            warning.AddThemeColorOverride("font_color", UiPalette.SemanticWarn);
            AddChild(warning);
        }

        // --- Center Split: Home Card | VS & Quick Actions | Away Card ---
        var splitRow = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        splitRow.AddThemeConstantOverride("separation", 14);
        AddChild(splitRow);

        _homePanel = BuildClubSidePanel(isHome: true);
        splitRow.AddChild(_homePanel.Card);

        splitRow.AddChild(BuildCenterVsColumn());

        _awayPanel = BuildClubSidePanel(isHome: false);
        splitRow.AddChild(_awayPanel.Card);

        // --- Bottom Match Rules Bar ---
        AddChild(BuildMatchRulesBar());

        // --- Bottom Action Bar ---
        AddChild(BuildActionBar());

        WireFocusNeighbors();
    }

    private ClubSidePanel BuildClubSidePanel(bool isHome)
    {
        var card = new LiquidGlassPanel
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        card.SetPadding(18, 18, 14, 14);
        card.SetGlassStyle(new Color(0.052f, 0.078f, 0.125f, 0.78f), blurLod: 2.6f, sheenStrength: 0.045f);

        var stack = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        stack.AddThemeConstantOverride("separation", 10);
        card.AddContent(stack);

        // Top eyebrow row: HOME SIDE / AWAY SIDE + Division badge.
        var topRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        stack.AddChild(topRow);

        var sideTag = new Label { Text = isHome ? "HOME SIDE" : "AWAY SIDE" };
        sideTag.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        sideTag.AddThemeFontSizeOverride("font_size", 11);
        sideTag.AddThemeColorOverride("font_color", isHome ? UiPalette.AccentPrimary : UiPalette.TextSecondary);
        topRow.AddChild(sideTag);

        topRow.AddChild(new Control { SizeFlagsHorizontal = SizeFlags.ExpandFill });

        var divisionBadge = new Label
        {
            Text = "EXHIBITION",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        divisionBadge.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        divisionBadge.AddThemeFontSizeOverride("font_size", 10);
        divisionBadge.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        divisionBadge.AddThemeStyleboxOverride("normal", UiTheme.PillBadge(UiPalette.WithAlpha(UiPalette.BgCanvas, 0.72f), UiPalette.BorderSubtle));
        topRow.AddChild(divisionBadge);

        // Identity header: 72px Crest + Club Name + ShortCode + XI OVR dark-glass badge.
        var identityRow = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        identityRow.AddThemeConstantOverride("separation", 14);
        stack.AddChild(identityRow);

        var crest = new ClubCrestControl();
        crest.SetGeneric(!isHome, displaySize: 72);
        identityRow.AddChild(crest);

        var nameCol = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        nameCol.AddThemeConstantOverride("separation", 4);
        identityRow.AddChild(nameCol);

        var clubNameLabel = new Label
        {
            Text = isHome ? "DEFAULT HOME" : "DEFAULT AWAY",
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        UiTheme.ApplyDisplayFont(clubNameLabel, 28);
        clubNameLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        nameCol.AddChild(clubNameLabel);

        var badgeRow = new HBoxContainer();
        badgeRow.AddThemeConstantOverride("separation", 8);
        nameCol.AddChild(badgeRow);

        var shortCodePill = new Label
        {
            Text = isHome ? "HOM" : "AWY",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        shortCodePill.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        shortCodePill.AddThemeFontSizeOverride("font_size", 11);
        shortCodePill.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        shortCodePill.AddThemeStyleboxOverride("normal", UiTheme.PillBadge(UiPalette.SurfaceElevated, UiPalette.BorderStrong));
        badgeRow.AddChild(shortCodePill);

        var tacticalPill = new Label
        {
            Text = "Possession Control",
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        tacticalPill.AddThemeFontOverride("font", UiTheme.BodyMedium);
        tacticalPill.AddThemeFontSizeOverride("font_size", 11);
        tacticalPill.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        tacticalPill.AddThemeStyleboxOverride("normal", UiTheme.PillBadge(UiPalette.WithAlpha(UiPalette.BgCanvas, 0.65f), UiPalette.BorderSubtle));
        badgeRow.AddChild(tacticalPill);

        // XI OVR dark-glass badge (clean dark backing + crisp gold numerals, zero muddy olive fills).
        var ovrBox = new PanelContainer
        {
            CustomMinimumSize = new Vector2(64f, 60f),
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        var ovrStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.BgCanvas, 0.78f),
            BorderColor = UiPalette.BorderStrong,
            ContentMarginLeft = 8,
            ContentMarginRight = 8,
            ContentMarginTop = 4,
            ContentMarginBottom = 4
        };
        ovrStyle.SetBorderWidthAll(1);
        ovrStyle.SetCornerRadiusAll(UiPalette.RadiusMd);
        ovrBox.AddThemeStyleboxOverride("panel", ovrStyle);
        identityRow.AddChild(ovrBox);

        var ovrCol = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        ovrCol.AddThemeConstantOverride("separation", 0);
        ovrBox.AddChild(ovrCol);

        var ovrCaption = new Label
        {
            Text = "XI OVR",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        ovrCaption.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        ovrCaption.AddThemeFontSizeOverride("font_size", 9);
        ovrCaption.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        ovrCol.AddChild(ovrCaption);

        var ovrValueLabel = new Label
        {
            Text = "70.0",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        ovrValueLabel.AddThemeFontOverride("font", UiTheme.DisplayTabularFont);
        ovrValueLabel.AddThemeFontSizeOverride("font_size", 26);
        ovrValueLabel.AddThemeColorOverride("font_color", UiPalette.AccentGold);
        ovrCol.AddChild(ovrValueLabel);

        // Cohesion StatBar.
        var cohesionBar = new StatBar
        {
            Title = "COHESION",
            MinValue = 0f,
            MaxValue = 100f,
            Value = 75f,
            Segments = 5,
            ValueFormat = "0'%'"
        };
        stack.AddChild(cohesionBar);

        stack.AddChild(CreateDivider());

        // Division CycleSelector.
        var divisionSelector = new CycleSelector
        {
            Caption = "Division",
            CustomMinimumSize = new Vector2(0f, 40f),
            Disabled = !_worldReady
        };
        PopulateDivisionSelector(divisionSelector);
        stack.AddChild(divisionSelector);

        // Club CycleSelector (Left/Right cycles within division; Accept/Center click opens ClubBrowserModal).
        var clubSelector = new CycleSelector
        {
            Caption = "Club",
            CustomMinimumSize = new Vector2(0f, 42f),
            Disabled = !_worldReady
        };
        stack.AddChild(clubSelector);

        // Browse All Clubs CTA.
        var browseBtn = new Button
        {
            Text = "Browse All Clubs",
            Icon = UiIcons.GetIcon("search"),
            CustomMinimumSize = new Vector2(0f, 36f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            FocusMode = FocusModeEnum.All,
            Disabled = !_worldReady
        };
        UiTheme.ApplySecondaryButton(browseBtn);
        stack.AddChild(browseBtn);

        // Pre-match Kit Selection row (Auto / Home / Change / Third) + live colour swatch preview.
        var kitRow = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        kitRow.AddThemeConstantOverride("separation", 8);
        stack.AddChild(kitRow);

        var kitSelector = new CycleSelector
        {
            Caption = "Kit",
            CustomMinimumSize = new Vector2(0f, 38f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        PopulateKitSelector(kitSelector);
        kitRow.AddChild(kitSelector);

        var swatchBox = new VBoxContainer
        {
            CustomMinimumSize = new Vector2(84f, 38f),
            SizeFlagsVertical = SizeFlags.ShrinkCenter,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        swatchBox.AddThemeConstantOverride("separation", 3);
        kitRow.AddChild(swatchBox);

        var swatchStrip = new HBoxContainer
        {
            CustomMinimumSize = new Vector2(84f, 16f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        swatchStrip.AddThemeConstantOverride("separation", 2);
        swatchBox.AddChild(swatchStrip);

        var kitSwatchPrimary = new ColorRect
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(40f, 16f)
        };
        var kitSwatchSecondary = new ColorRect
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(24f, 16f)
        };
        swatchStrip.AddChild(kitSwatchPrimary);
        swatchStrip.AddChild(kitSwatchSecondary);

        var kitPreviewLabel = new Label
        {
            Text = "AUTO",
            HorizontalAlignment = HorizontalAlignment.Center,
            ClipText = true
        };
        kitPreviewLabel.AddThemeFontOverride("font", UiTheme.BodyMedium);
        kitPreviewLabel.AddThemeFontSizeOverride("font_size", 10);
        kitPreviewLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        swatchBox.AddChild(kitPreviewLabel);

        var panel = new ClubSidePanel
        {
            IsHome = isHome,
            Card = card,
            DivisionBadge = divisionBadge,
            Crest = crest,
            ClubNameLabel = clubNameLabel,
            ShortCodePill = shortCodePill,
            OvrValueLabel = ovrValueLabel,
            DivisionSelector = divisionSelector,
            ClubSelector = clubSelector,
            BrowseButton = browseBtn,
            KitSelector = kitSelector,
            KitSwatchPrimary = kitSwatchPrimary,
            KitSwatchSecondary = kitSwatchSecondary,
            KitPreviewLabel = kitPreviewLabel,
            TacticalPill = tacticalPill,
            CohesionBar = cohesionBar
        };

        divisionSelector.SelectedIndexChanged += _ => OnDivisionChanged(panel);
        clubSelector.SelectedIndexChanged += _ => OnClubSelectorChanged(panel);
        clubSelector.PickerRequested += () => RequestClubBrowser(panel);
        browseBtn.Pressed += () => RequestClubBrowser(panel);
        kitSelector.SelectedIndexChanged += _ => RefreshKitPreviews();

        return panel;
    }

    private Control BuildCenterVsColumn()
    {
        var col = new VBoxContainer
        {
            CustomMinimumSize = new Vector2(92f, 0f),
            SizeFlagsVertical = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        col.AddThemeConstantOverride("separation", 10);

        var vsBadge = new PanelContainer
        {
            CustomMinimumSize = new Vector2(64f, 64f),
            SizeFlagsHorizontal = SizeFlags.ShrinkCenter
        };
        var vsStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.BgCanvas, 0.85f),
            BorderColor = UiPalette.BorderStrong
        };
        vsStyle.SetBorderWidthAll(1);
        vsStyle.SetCornerRadiusAll(UiPalette.RadiusMd);
        vsBadge.AddThemeStyleboxOverride("panel", vsStyle);
        col.AddChild(vsBadge);

        var vsLabel = new Label
        {
            Text = "VS",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        UiTheme.ApplyDisplayFont(vsLabel, 30);
        vsLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        vsBadge.AddChild(vsLabel);

        _swapButton = new Button
        {
            Text = "Swap",
            Icon = UiIcons.GetIcon("sub-arrows"),
            CustomMinimumSize = new Vector2(92f, 36f),
            FocusMode = FocusModeEnum.All,
            Disabled = !_worldReady
        };
        UiTheme.ApplySecondaryButton(_swapButton);
        _swapButton.Pressed += SwapSides;
        col.AddChild(_swapButton);

        _randomButton = new Button
        {
            Text = "Random",
            Icon = UiIcons.GetIcon("ball"),
            CustomMinimumSize = new Vector2(92f, 36f),
            FocusMode = FocusModeEnum.All,
            Disabled = !_worldReady
        };
        UiTheme.ApplySecondaryButton(_randomButton);
        _randomButton.Pressed += RandomizeMatchup;
        col.AddChild(_randomButton);

        _kitClashWarning = new Label
        {
            Text = "KIT CLASH",
            HorizontalAlignment = HorizontalAlignment.Center,
            Visible = false
        };
        _kitClashWarning.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        _kitClashWarning.AddThemeFontSizeOverride("font_size", 11);
        _kitClashWarning.AddThemeColorOverride("font_color", UiPalette.SemanticWarn);
        col.AddChild(_kitClashWarning);

        return col;
    }

    private Control BuildMatchRulesBar()
    {
        var rulesPanel = new LiquidGlassPanel
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ShrinkCenter
        };
        rulesPanel.SetPadding(18, 18, 12, 12);
        rulesPanel.SetGlassStyle(new Color(0.052f, 0.078f, 0.125f, 0.80f), blurLod: 2.4f, sheenStrength: 0.035f);
        rulesPanel.SetAccentTints(UiPalette.AccentPrimary, UiPalette.AccentPrimary, washStrength: 0.06f, topStripePx: 1f);

        var row = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        row.AddThemeConstantOverride("separation", 16);
        rulesPanel.AddContent(row);

        // Mini-pitch role zone preview paired with Controlled Position selector.
        _positionPreview = new PositionZonePreview();
        row.AddChild(_positionPreview);

        var controlsGrid = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        controlsGrid.AddThemeConstantOverride("separation", 8);
        row.AddChild(controlsGrid);

        var topSelectors = new HBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        topSelectors.AddThemeConstantOverride("separation", 12);
        controlsGrid.AddChild(topSelectors);

        _positionSelector = new CycleSelector
        {
            Caption = "Position",
            CustomMinimumSize = new Vector2(0f, 40f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        var posOptions = new List<CycleOption>(MatchPositions.All.Count);
        for (int i = 0; i < MatchPositions.All.Count; i++)
        {
            MatchPositionOption opt = MatchPositions.All[i];
            string label = opt.PlayerId.HasValue ? $"{opt.Label} {opt.ShirtNumber}" : "Spectate Full AI";
            posOptions.Add(new CycleOption(label, i));
        }
        _positionSelector.SetItems(posOptions, Math.Clamp(GameSettings.LastPositionIndex, 0, posOptions.Count - 1));
        _positionSelector.SelectedIndexChanged += _ => UpdatePositionPreview();
        topSelectors.AddChild(_positionSelector);

        _halfLengthSelector = new CycleSelector
        {
            Caption = "Half Length",
            CustomMinimumSize = new Vector2(0f, 40f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        var halfOptions = new List<CycleOption>(MatchPresets.HalfLengthMinuteOptions.Count);
        int halfIdx = 0;
        for (int i = 0; i < MatchPresets.HalfLengthMinuteOptions.Count; i++)
        {
            int mins = MatchPresets.HalfLengthMinuteOptions[i];
            string label = mins == 45
                ? "45 min (real time)"
                : $"{mins} min (45' half)";
            halfOptions.Add(new CycleOption(label, mins));
            if (mins == GameSettings.HalfLengthMinutes) halfIdx = i;
        }
        _halfLengthSelector.SetItems(halfOptions, halfIdx);
        topSelectors.AddChild(_halfLengthSelector);

        if (GameSettings.ShowDeveloperTools)
        {
            _debugSelector = new CycleSelector
            {
                Caption = "AI Debug Overlay",
                CustomMinimumSize = new Vector2(0f, 38f),
                SizeFlagsHorizontal = SizeFlags.ExpandFill
            };
            _debugSelector.SetItems(new[] { "Off", "On — on-pitch AI visual debug" }, GameSettings.DebugMode ? 1 : 0);
            controlsGrid.AddChild(_debugSelector);
        }

        return rulesPanel;
    }

    private Control BuildActionBar()
    {
        var row = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.End
        };
        row.AddThemeConstantOverride("separation", 12);

        _backButton = new Button
        {
            Text = "Back",
            Icon = UiIcons.GetIcon("chevron-left"),
            CustomMinimumSize = new Vector2(128f, 46f),
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplySecondaryButton(_backButton);
        _backButton.Pressed += () => BackRequested?.Invoke();
        row.AddChild(_backButton);

        _kickOffButton = new Button
        {
            Text = "KICK OFF",
            Icon = UiIcons.GetIcon("play"),
            CustomMinimumSize = new Vector2(220f, 46f),
            FocusMode = FocusModeEnum.All
        };
        UiTheme.ApplyPrimaryButton(_kickOffButton);
        UiTheme.ApplyDisplayFont(_kickOffButton, 22);
        _kickOffButton.Pressed += () => KickOffRequested?.Invoke();
        row.AddChild(_kickOffButton);

        return row;
    }

    private void WireFocusNeighbors()
    {
        // Clean vertical & horizontal gamepad flow across Home <-> Center <-> Away -> Rules -> Kick Off.
        if (_worldReady)
        {
            _homePanel.DivisionSelector.FocusNeighborRight = _homePanel.DivisionSelector.GetPathTo(_swapButton);
            _homePanel.ClubSelector.FocusNeighborRight = _homePanel.ClubSelector.GetPathTo(_swapButton);
            _homePanel.BrowseButton.FocusNeighborRight = _homePanel.BrowseButton.GetPathTo(_randomButton);

            _awayPanel.DivisionSelector.FocusNeighborLeft = _awayPanel.DivisionSelector.GetPathTo(_swapButton);
            _awayPanel.ClubSelector.FocusNeighborLeft = _awayPanel.ClubSelector.GetPathTo(_swapButton);
            _awayPanel.BrowseButton.FocusNeighborLeft = _awayPanel.BrowseButton.GetPathTo(_randomButton);

            _swapButton.FocusNeighborLeft = _swapButton.GetPathTo(_homePanel.ClubSelector);
            _swapButton.FocusNeighborRight = _swapButton.GetPathTo(_awayPanel.ClubSelector);
            _swapButton.FocusNeighborBottom = _swapButton.GetPathTo(_randomButton);

            _randomButton.FocusNeighborLeft = _randomButton.GetPathTo(_homePanel.BrowseButton);
            _randomButton.FocusNeighborRight = _randomButton.GetPathTo(_awayPanel.BrowseButton);
            _randomButton.FocusNeighborTop = _randomButton.GetPathTo(_swapButton);
            _randomButton.FocusNeighborBottom = _randomButton.GetPathTo(_positionSelector);

            _homePanel.BrowseButton.FocusNeighborBottom = _homePanel.BrowseButton.GetPathTo(_homePanel.KitSelector);
            _homePanel.KitSelector.FocusNeighborTop = _homePanel.KitSelector.GetPathTo(_homePanel.BrowseButton);
            _homePanel.KitSelector.FocusNeighborRight = _homePanel.KitSelector.GetPathTo(_randomButton);
            _homePanel.KitSelector.FocusNeighborBottom = _homePanel.KitSelector.GetPathTo(_positionSelector);

            _awayPanel.BrowseButton.FocusNeighborBottom = _awayPanel.BrowseButton.GetPathTo(_awayPanel.KitSelector);
            _awayPanel.KitSelector.FocusNeighborTop = _awayPanel.KitSelector.GetPathTo(_awayPanel.BrowseButton);
            _awayPanel.KitSelector.FocusNeighborLeft = _awayPanel.KitSelector.GetPathTo(_randomButton);
            _awayPanel.KitSelector.FocusNeighborBottom = _awayPanel.KitSelector.GetPathTo(_halfLengthSelector);

            _positionSelector.FocusNeighborTop = _positionSelector.GetPathTo(_homePanel.KitSelector);
            _halfLengthSelector.FocusNeighborTop = _halfLengthSelector.GetPathTo(_awayPanel.KitSelector);
        }

        Control bottomRuleControl = _debugSelector ?? _halfLengthSelector;
        _positionSelector.FocusNeighborBottom = _positionSelector.GetPathTo(_debugSelector ?? (Control)_kickOffButton);
        _halfLengthSelector.FocusNeighborBottom = _halfLengthSelector.GetPathTo(_debugSelector ?? (Control)_kickOffButton);

        if (_debugSelector is not null)
        {
            _debugSelector.FocusNeighborTop = _debugSelector.GetPathTo(_positionSelector);
            _debugSelector.FocusNeighborBottom = _debugSelector.GetPathTo(_kickOffButton);
        }

        _kickOffButton.FocusNeighborTop = _kickOffButton.GetPathTo(bottomRuleControl);
        _kickOffButton.FocusNeighborLeft = _kickOffButton.GetPathTo(_backButton);
        _backButton.FocusNeighborTop = _backButton.GetPathTo(_debugSelector ?? (Control)_positionSelector);
        _backButton.FocusNeighborRight = _backButton.GetPathTo(_kickOffButton);
    }

    private void PopulateDivisionSelector(CycleSelector selector)
    {
        var options = new List<CycleOption>(QuickMatchWorld.Divisions.Count + 1)
        {
            new("Default · Balanced XI", 0)
        };
        for (int i = 0; i < QuickMatchWorld.Divisions.Count; i++)
        {
            QuickMatchDivisionEntry div = QuickMatchWorld.Divisions[i];
            options.Add(new CycleOption($"Div {div.Tier} · {div.ShortName}", div.Tier));
        }

        selector.SetItems(options, 0);
    }

    private void PopulateClubSelectorForTier(CycleSelector selector, int tier, int selectedClubId, bool isHome)
    {
        if (tier <= 0)
        {
            selector.SetItems(new[]
            {
                new CycleOption(
                    isHome ? "Default Home (Balanced)" : "Default Away (Balanced)",
                    QuickMatchWorld.GenericClubId,
                    ClubCrestGenerator.GetGenericCrest(!isHome, 48),
                    isHome ? UiPalette.GenericHomePrimary : UiPalette.GenericAwayPrimary,
                    "Exhibition XI")
            }, 0);
            return;
        }

        IReadOnlyList<QuickMatchClubEntry> clubs = QuickMatchWorld.ClubsInTier(tier);
        var options = new List<CycleOption>(clubs.Count);
        int selectedIndex = 0;
        for (int i = 0; i < clubs.Count; i++)
        {
            QuickMatchClubEntry club = clubs[i];
            if (club.ClubId == selectedClubId)
            {
                selectedIndex = i;
            }

            options.Add(new CycleOption(
                club.Name,
                club.ClubId,
                ClubCrestGenerator.GetCrest(
                    club.ClubId,
                    club.Name,
                    club.ShortCode,
                    UiPalette.FromRgb(club.PrimaryColor),
                    UiPalette.FromRgb(club.SecondaryColor),
                    48),
                UiPalette.FromRgb(club.PrimaryColor),
                $"{club.ShortCode} · OVR {club.SquadOverall:0.0}"));
        }

        selector.SetItems(options, selectedIndex);
    }

    private void OnDivisionChanged(ClubSidePanel panel)
    {
        if (_suppressCallbacks || !_worldReady) return;

        int tier = panel.DivisionSelector.SelectedItem?.Value is int t ? t : 0;
        int newClubId = QuickMatchWorld.GenericClubId;
        if (tier > 0)
        {
            IReadOnlyList<QuickMatchClubEntry> clubs = QuickMatchWorld.ClubsInTier(tier);
            if (clubs.Count > 0)
            {
                newClubId = clubs[0].ClubId;
            }
        }

        if (panel.IsHome) _homeClubId = newClubId;
        else _awayClubId = newClubId;

        ApplySideSelection(panel, newClubId, syncSelectors: true);
        RefreshKitPreviews();
        if (panel.IsHome) UpdatePositionPreview();
        EmitClubTints();
    }

    private void OnClubSelectorChanged(ClubSidePanel panel)
    {
        if (_suppressCallbacks || !_worldReady) return;

        int clubId = panel.ClubSelector.SelectedItem?.Value is int id ? id : QuickMatchWorld.GenericClubId;
        if (panel.IsHome) _homeClubId = clubId;
        else _awayClubId = clubId;

        ApplySideSelection(panel, clubId, syncSelectors: false);
        RefreshKitPreviews();
        if (panel.IsHome) UpdatePositionPreview();
        EmitClubTints();
    }

    private static void PopulateKitSelector(CycleSelector selector)
    {
        selector.SetItems(new[]
        {
            new CycleOption("Auto", KitSelectionMode.Auto),
            new CycleOption("Home", KitSelectionMode.Home),
            new CycleOption("Change", KitSelectionMode.Change),
            new CycleOption("Third", KitSelectionMode.Third),
        }, 0);
    }

    private void RefreshKitPreviews()
    {
        QuickMatchSideSummary home = QuickMatchWorld.GetSideSummary(_homeClubId, isHome: true);
        QuickMatchSideSummary away = QuickMatchWorld.GetSideSummary(_awayClubId, isHome: false);

        MatchKitAssignment resolved = ClubKitGenerator.ResolveMatchKits(
            homeClubId: home.IsGeneric ? -1 : home.ClubId,
            homeName: home.Name,
            homePrimary: new KitRgb(home.PrimaryColor.R, home.PrimaryColor.G, home.PrimaryColor.B),
            homeSecondary: new KitRgb(home.SecondaryColor.R, home.SecondaryColor.G, home.SecondaryColor.B),
            awayClubId: away.IsGeneric ? -2 : away.ClubId,
            awayName: away.Name,
            awayPrimary: new KitRgb(away.PrimaryColor.R, away.PrimaryColor.G, away.PrimaryColor.B),
            awaySecondary: new KitRgb(away.SecondaryColor.R, away.SecondaryColor.G, away.SecondaryColor.B),
            homeChoice: HomeKitMode,
            awayChoice: AwayKitMode);

        ApplyKitPreview(_homePanel, resolved.HomeOutfield, HomeKitMode);
        ApplyKitPreview(_awayPanel, resolved.AwayOutfield, AwayKitMode);

        _kitClashWarning.Visible = ClubKitGenerator.AreOutfieldKitsClashing(
            resolved.HomeOutfield,
            resolved.AwayOutfield);
    }

    private static void ApplyKitPreview(ClubSidePanel panel, ClubKitRecipe recipe, KitSelectionMode mode)
    {
        panel.KitSwatchPrimary.Color = ToGodotColor(recipe.JerseyPrimary);
        panel.KitSwatchSecondary.Color = ToGodotColor(recipe.JerseySecondary);
        string resolvedTag = mode == KitSelectionMode.Auto
            ? (recipe.IsChangeStrip ? "AUTO · ALT" : "AUTO · HOME")
            : mode.ToString().ToUpperInvariant();
        panel.KitPreviewLabel.Text = resolvedTag;
    }

    private static Color ToGodotColor(KitRgb c) => new(c.R / 255f, c.G / 255f, c.B / 255f);

    private void RequestClubBrowser(ClubSidePanel panel)
    {
        if (!_worldReady) return;

        int currentId = panel.IsHome ? _homeClubId : _awayClubId;
        QuickMatchSideSummary summary = QuickMatchWorld.GetSideSummary(currentId, panel.IsHome);
        BrowseClubsRequested?.Invoke(
            panel.IsHome,
            currentId,
            summary.Tier,
            UiPalette.FromRgb(summary.PrimaryColor));
    }

    private void ApplySideSelection(ClubSidePanel panel, int clubId, bool syncSelectors)
    {
        QuickMatchSideSummary summary = QuickMatchWorld.GetSideSummary(clubId, panel.IsHome);
        Color primary = UiPalette.FromRgb(summary.PrimaryColor);
        Color secondary = UiPalette.FromRgb(summary.SecondaryColor);

        panel.Card.SetAccentTints(primary, secondary, washStrength: 0.18f, topStripePx: 3f);
        panel.DivisionBadge.Text = summary.IsGeneric ? "EXHIBITION" : $"DIV {summary.Tier} · {summary.DivisionName.ToUpperInvariant()}";

        if (summary.IsGeneric)
        {
            panel.Crest.SetGeneric(!panel.IsHome, displaySize: 72);
        }
        else
        {
            panel.Crest.SetClub(summary.ClubId, summary.Name, summary.ShortCode, primary, secondary, displaySize: 72);
        }

        panel.ClubNameLabel.Text = summary.Name.ToUpperInvariant();
        panel.ShortCodePill.Text = summary.ShortCode;
        panel.TacticalPill.Text = summary.TacticalName;
        panel.OvrValueLabel.Text = $"{summary.XiOverall:0.0}";
        panel.CohesionBar.Value = MathF.Round(Math.Clamp(summary.TacticalCohesion01, 0f, 1f) * 100f);

        if (syncSelectors && _worldReady)
        {
            _suppressCallbacks = true;
            try
            {
                int divIndex = FindDivisionSelectorIndex(panel.DivisionSelector, summary.Tier);
                panel.DivisionSelector.Select(divIndex, notify: false);
                PopulateClubSelectorForTier(panel.ClubSelector, summary.Tier, clubId, panel.IsHome);
            }
            finally
            {
                _suppressCallbacks = false;
            }
        }
    }

    private void UpdatePositionPreview()
    {
        MatchPositionOption pos = MatchPositions.All[SelectedPositionIndex];
        QuickMatchSideSummary home = QuickMatchWorld.GetSideSummary(_homeClubId, isHome: true);
        _positionPreview.SetSelection(pos.PlayerId, UiPalette.FromRgb(home.PrimaryColor));
    }

    private void EmitClubTints()
    {
        QuickMatchSideSummary home = QuickMatchWorld.GetSideSummary(_homeClubId, isHome: true);
        QuickMatchSideSummary away = QuickMatchWorld.GetSideSummary(_awayClubId, isHome: false);
        ClubTintsChanged?.Invoke(UiPalette.FromRgb(home.PrimaryColor), UiPalette.FromRgb(away.PrimaryColor));
    }

    private static int FindDivisionSelectorIndex(CycleSelector selector, int tier)
    {
        if (tier <= 0) return 0;
        for (int i = 0; i < QuickMatchWorld.Divisions.Count; i++)
        {
            if (QuickMatchWorld.Divisions[i].Tier == tier)
            {
                return i + 1;
            }
        }

        return 0;
    }

    private static int NormalizeClubId(int clubId) =>
        QuickMatchWorld.FindClub(clubId) is not null ? clubId : QuickMatchWorld.GenericClubId;

    private static ColorRect CreateDivider() => new()
    {
        Color = UiPalette.BorderSubtle,
        CustomMinimumSize = new Vector2(0f, 1f),
        SizeFlagsHorizontal = SizeFlags.ExpandFill,
        MouseFilter = MouseFilterEnum.Ignore
    };
}
