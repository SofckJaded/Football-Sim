using System;
using System.Collections.Generic;
using System.IO;
using FootballSim.Core;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.World.Career;
using FootballSim.World.Players;
using Godot;

namespace FootballSim.GodotClient;

/// <summary>
/// Stage U6 Career Creation Wizard: 2-column broadcast layout with gamepad-friendly <see cref="CycleSelector"/>s,
/// grouped position picker pills, a <c>Randomize Name</c> button for effortless controller-only creation, and a
/// live right-hand Player Card Preview featuring a 2D <see cref="PositionZonePreview"/> pitch and attribute bars.
/// </summary>
public partial class CareerCreationNode : Control
{
    private static readonly string[] FirstNames =
    {
        "Lucas", "Mateo", "Marcus", "Soren", "Kenji", "Rafael", "Tariq", "Callum",
        "Diego", "Hugo", "Emil", "Noah", "Liam", "Tomas", "Nico", "Julian",
        "Ibrahima", "Kieran", "Milo", "Jude", "Dante", "Theo", "Arjun", "Gabriel"
    };

    private static readonly string[] LastNames =
    {
        "Vargas", "Lindqvist", "Sterling", "Moreira", "Nakamura", "Okafor", "Bianchi", "Gallagher",
        "Alvarez", "Kowalski", "Diallo", "Fernandez", "Sato", "Delgado", "Mendes", "Berger",
        "Mensah", "Reyes", "Keller", "Silva", "Haddad", "Novak", "Costa", "Mercer"
    };

    private static readonly string[] BackstoryTitles =
    {
        "Elite Academy",
        "Regional Academy",
        "Local Club Youth",
        "Street Football",
        "Multisport Late Starter"
    };

    private static readonly string[] BackstoryTierTags =
    {
        "Tier 1–2 Youth Contract (2 Seasons)",
        "Tier 3–4 Contract (2 Seasons)",
        "Tier 5–6 Contract (1 Season)",
        "Unattached Free Agent (Trials Board)",
        "Unattached Free Agent (Trials Board)"
    };

    private static readonly string[] BackstoryDescriptions =
    {
        "Starts contracted at a Tier 1 (Premier) or Tier 2 (Division 1) club on a 2-season youth deal. Highest " +
        "starting realization, early technical tilts, top coaching and high visibility — request a loan if you " +
        "need first-team minutes.",
        "Starts contracted at a Tier 3 or Tier 4 club on a 2-season deal. Medium-high realization, balanced " +
        "technical/mental tilts, good coaching and medium-high visibility. No notable weakness.",
        "Starts contracted at a Tier 5 or Tier 6 club on a 1-season deal. Baseline realization with a small " +
        "stamina/work-ethic tilt, modest coaching and low visibility — the classic non-league grind.",
        "Starts unattached (no club, £0 wage). High resilience, creativity and dribbling tilts, but very low " +
        "visibility: train solo and earn a contract through the Free Agent & Trials board.",
        "Starts unattached (no club, £0 wage). Body-first start (stamina and strength), high work ethic and " +
        "resilience, raw technique and low visibility: prove yourself in trial scrimmages."
    };

    private static readonly string[] PotentialTitles =
    {
        "Journeyman",
        "Regional Standout",
        "Pro Prospect",
        "Top-Flight Star",
        "Generational"
    };

    private static readonly string[] PotentialSubtitles =
    {
        "Amateur / semi-pro ceiling",
        "Solid lower-league ceiling",
        "Top-flight prospect ceiling",
        "Top-flight star ceiling",
        "The rarest generational ceiling"
    };

    private static readonly (string Group, PlayerPosition[] Positions)[] PositionGroups =
    {
        ("GK", new[] { PlayerPosition.GK }),
        ("DEF", new[] { PlayerPosition.LB, PlayerPosition.CB, PlayerPosition.RB }),
        ("MID", new[] { PlayerPosition.CDM, PlayerPosition.CM, PlayerPosition.CAM }),
        ("FWD", new[] { PlayerPosition.LW, PlayerPosition.ST, PlayerPosition.RW })
    };

    private readonly Random _nameRng = new();
    private readonly Dictionary<PlayerPosition, Button> _positionButtons = new();

    private BroadcastBackdrop _backdrop = null!;
    private ScrollContainer _formScroll = null!;
    private LineEdit _firstName = null!;
    private LineEdit _lastName = null!;
    private CycleSelector _footSelector = null!;
    private CycleSelector _ageSelector = null!;
    private HSlider _heightSlider = null!;
    private Label _heightValueLabel = null!;
    private Label _heightTradeOffLabel = null!;
    private bool _heightCustomized;
    private bool _updatingHeightProgrammatically;
    private CycleSelector _modeSelector = null!;
    private CycleSelector _backstorySelector = null!;
    private Label _positionSummary = null!;
    private Label _backstoryDescription = null!;

    private VBoxContainer _customPanel = null!;
    private CycleSelector _potentialSelector = null!;
    private CycleSelector _aptitudeModeSelector = null!;
    private VBoxContainer _sliderPanel = null!;
    private HSlider _athleticism = null!;
    private HSlider _technical = null!;
    private HSlider _mental = null!;
    private Label _athleticismValue = null!;
    private Label _technicalValue = null!;
    private Label _mentalValue = null!;
    private CycleSelector _showPotentialSelector = null!;

    // Right-column live preview widgets.
    private LiquidGlassPanel _previewCard = null!;
    private Label _previewName = null!;
    private Label _previewSubline = null!;
    private HBoxContainer _previewBadges = null!;
    private PositionZonePreview _pitchPreview = null!;
    private Label _previewRoleText = null!;
    private Label _previewBackstoryTag = null!;
    private Label _previewBackstoryNote = null!;
    private StatBar _previewAthBar = null!;
    private StatBar _previewTecBar = null!;
    private StatBar _previewMenBar = null!;
    private StatBar _previewGkBar = null!;
    private Label _previewProfileCaption = null!;

    private Label _status = null!;
    private Button _startButton = null!;
    private Control _primaryFocusControl = null!;
    private ConfirmModal _confirmModal = null!;

    private PlayerPosition _selectedPosition = PlayerPosition.ST;

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        UiTheme.ApplyTo(this);
        UiFocusManager.Reset();

        BuildLayout();
        RefreshAll();
    }

    public override void _ExitTree()
    {
        UiFocusManager.Reset();
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (_confirmModal.IsOpen || UiFocusManager.ModalDepth > 0)
        {
            return;
        }

        if (@event.IsActionPressed("ui_cancel", allowEcho: false))
        {
            // If typing inside a text field, Esc/B first exits the text box instead of leaving the screen.
            if (GetViewport()?.GuiGetFocusOwner() is LineEdit focusedEdit)
            {
                focusedEdit.ReleaseFocus();
                if (GodotObject.IsInstanceValid(_primaryFocusControl) && _primaryFocusControl.IsVisibleInTree())
                {
                    _primaryFocusControl.GrabFocus();
                }
                else
                {
                    UiFocusManager.EnsureFocus(this, immediate: true);
                }

                GetViewport()?.SetInputAsHandled();
                return;
            }

            PromptLeaveCreation();
            GetViewport()?.SetInputAsHandled();
        }
    }

    private void PromptLeaveCreation()
    {
        _confirmModal.Open(
            "Leave Career Creation",
            "Discard your current player setup and return to Career Entry?",
            confirmLabel: "Leave",
            cancelLabel: "Keep Editing",
            isDestructive: true);
    }

    private void BuildLayout()
    {
        _backdrop = new BroadcastBackdrop();
        AddChild(_backdrop);

        var rootStack = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill, SizeFlagsVertical = SizeFlags.ExpandFill };
        rootStack.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        rootStack.AddThemeConstantOverride("separation", 0);
        AddChild(rootStack);

        var outerMargin = new MarginContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        outerMargin.AddThemeConstantOverride("margin_left", 36);
        outerMargin.AddThemeConstantOverride("margin_right", 36);
        outerMargin.AddThemeConstantOverride("margin_top", 18);
        outerMargin.AddThemeConstantOverride("margin_bottom", 12);
        rootStack.AddChild(outerMargin);

        var shell = new VBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        shell.AddThemeConstantOverride("separation", 12);
        outerMargin.AddChild(shell);

        // Header bar.
        var headerRow = CareerUi.Row(shell, separation: 16);
        headerRow.Alignment = BoxContainer.AlignmentMode.Begin;

        var titleCol = CareerUi.Column(headerRow, separation: 2);
        titleCol.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        var titleLabel = new Label { Text = "CREATE YOUR PLAYER" };
        UiTheme.ApplyDisplayFont(titleLabel, 30);
        titleLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        titleCol.AddChild(titleLabel);

        CareerUi.BodyText(
            titleCol,
            "Both Authentic and Custom modes run the exact same living-world simulation. Backstory sets your starting club tier — never your hidden potential.",
            12,
            UiPalette.TextSecondary);

        CareerUi.MakeButton(
            headerRow,
            "Back",
            PromptLeaveCreation,
            CareerButtonStyle.Ghost,
            iconName: "chevron-left",
            minHeight: 36f,
            minWidth: 104f);

        // 2-Column split body (ratio 64% form / 36% live preview so 1280x720 never clips horizontally).
        var split = new HBoxContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        split.AddThemeConstantOverride("separation", 18);
        shell.AddChild(split);

        // LEFT COLUMN: Scrollable interactive controls.
        _formScroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 0.64f,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            FollowFocus = true
        };
        split.AddChild(_formScroll);

        var formStack = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        formStack.AddThemeConstantOverride("separation", 12);
        _formScroll.AddChild(formStack);

        Control firstFocus = BuildIdentityCard(formStack);
        _primaryFocusControl = firstFocus;
        BuildPositionCard(formStack);
        BuildBackstoryAndModeCard(formStack);

        // RIGHT COLUMN: Live Player Card Preview.
        BuildLivePreviewColumn(split);

        // Status & action footer row.
        _status = new Label
        {
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        _status.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        _status.AddThemeFontSizeOverride("font_size", 13);
        _status.AddThemeColorOverride("font_color", UiPalette.SemanticWarn);
        shell.AddChild(_status);

        var actionRow = CareerUi.Row(shell, separation: 12);
        actionRow.Alignment = BoxContainer.AlignmentMode.End;

        CareerUi.MakeButton(
            actionRow,
            "Back to Career Entry",
            PromptLeaveCreation,
            CareerButtonStyle.Secondary,
            minHeight: 42f,
            minWidth: 180f);

        _startButton = CareerUi.MakeButton(
            actionRow,
            "Start Career",
            StartCareer,
            CareerButtonStyle.Primary,
            iconName: "play",
            minHeight: 42f,
            minWidth: 190f);

        var footer = new FooterHintBar();
        footer.SetHints(
            new FooterHintItem(InputPromptGlyph.Navigate, "Navigate / Cycle"),
            new FooterHintItem(InputPromptGlyph.Accept, "Select"),
            new FooterHintItem(InputPromptGlyph.Scroll, "Scroll Form"),
            new FooterHintItem(InputPromptGlyph.Cancel, "Back"));
        rootStack.AddChild(footer);

        _confirmModal = new ConfirmModal();
        _confirmModal.Confirmed += () => GetTree().ChangeSceneToFile(GameSession.CareerEntryScene);
        AddChild(_confirmModal);

        UiFocusManager.SetPrimaryRoot(this, firstFocus);
        UiFocusManager.SetPrimaryScrollHost(_formScroll);
        UiFocusManager.EnsureFocus(this, immediate: false);
    }

    private Control BuildIdentityCard(VBoxContainer host)
    {
        VBoxContainer card = CareerUi.AddCard(host, elevated: false, separation: 10);
        CareerUi.SectionHeader(card, "PLAYER IDENTITY", "user", 16);

        var nameRow = CareerUi.Row(card, separation: 8);
        _firstName = new LineEdit
        {
            PlaceholderText = "First name",
            Text = "Alex",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 38f),
            FocusMode = FocusModeEnum.All
        };
        _firstName.TextChanged += _ => RefreshPreview();
        nameRow.AddChild(_firstName);

        _lastName = new LineEdit
        {
            PlaceholderText = "Last name",
            Text = "Player",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 38f),
            FocusMode = FocusModeEnum.All
        };
        _lastName.TextChanged += _ => RefreshPreview();
        nameRow.AddChild(_lastName);

        Button randomizeBtn = CareerUi.MakeButton(
            nameRow,
            "Randomize Name",
            RandomizeName,
            CareerButtonStyle.Secondary,
            iconName: "user",
            minHeight: 38f,
            minWidth: 158f);

        _footSelector = new CycleSelector { Caption = "Preferred Foot" };
        _footSelector.SetItems(new[] { "Generated", "Right Foot", "Left Foot" }, initialIndex: 0);
        _footSelector.SelectedIndexChanged += _ => RefreshPreview();
        card.AddChild(_footSelector);

        var ageItems = new List<string>();
        for (int age = CareerConfig.MinimumStartingAge; age <= CareerConfig.MaximumStartingAge; age++)
        {
            ageItems.Add($"{age} years old");
        }
        _ageSelector = new CycleSelector { Caption = "Starting Age" };
        _ageSelector.SetItems(ageItems, initialIndex: Math.Clamp(1, 0, ageItems.Count - 1));
        _ageSelector.SelectedIndexChanged += _ => RefreshPreview();
        card.AddChild(_ageSelector);

        int defaultHeight = PlayerGenerator.DefaultHeightCmForPosition(_selectedPosition);
        var heightHeader = CareerUi.Row(card, separation: 8);
        Label heightCaption = CareerUi.BodyText(heightHeader, "Height", 13, UiPalette.TextSecondary);
        heightCaption.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _heightValueLabel = CareerUi.TableCell($"{defaultHeight} cm", UiPalette.AccentPrimary, tabular: true, align: HorizontalAlignment.Right, minWidth: 64f);
        heightHeader.AddChild(_heightValueLabel);

        _heightSlider = new HSlider
        {
            MinValue = WorldPlayer.MinimumHeightCm,
            MaxValue = WorldPlayer.MaximumHeightCm,
            Step = 1,
            Value = defaultHeight,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 28f),
            FocusMode = FocusModeEnum.All
        };
        _heightSlider.ValueChanged += _ =>
        {
            if (!_updatingHeightProgrammatically)
                _heightCustomized = true;
            RefreshHeightLabels();
            RefreshPreview();
        };
        card.AddChild(_heightSlider);

        _heightTradeOffLabel = CareerUi.BodyText(card, string.Empty, 12, UiPalette.TextSecondary);
        RefreshHeightLabels();

        return randomizeBtn;
    }

    private void BuildPositionCard(VBoxContainer host)
    {
        VBoxContainer card = CareerUi.AddCard(host, elevated: false, separation: 10);
        CareerUi.SectionHeader(card, "STARTING POSITION", "target", 16);

        for (int g = 0; g < PositionGroups.Length; g++)
        {
            (string groupLabel, PlayerPosition[] positions) = PositionGroups[g];
            var row = CareerUi.Row(card, separation: 8);
            row.Alignment = BoxContainer.AlignmentMode.Begin;

            var groupTag = new Label
            {
                Text = groupLabel,
                CustomMinimumSize = new Vector2(46f, 0f),
                VerticalAlignment = VerticalAlignment.Center
            };
            UiTheme.ApplyDisplayFont(groupTag, 15);
            groupTag.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
            row.AddChild(groupTag);

            for (int p = 0; p < positions.Length; p++)
            {
                PlayerPosition pos = positions[p];
                PlayerPosition captured = pos;
                var btn = CareerUi.MakeButton(
                    row,
                    FormatPositionButtonLabel(pos),
                    () =>
                    {
                        _selectedPosition = captured;
                        if (!_heightCustomized)
                        {
                            _updatingHeightProgrammatically = true;
                            _heightSlider.Value = PlayerGenerator.DefaultHeightCmForPosition(captured);
                            _updatingHeightProgrammatically = false;
                            RefreshHeightLabels();
                        }
                        RefreshPositionButtons();
                        RefreshPreview();
                    },
                    CareerButtonStyle.Secondary,
                    minHeight: 34f);
                btn.SizeFlagsHorizontal = SizeFlags.ExpandFill;
                btn.ClipText = true;
                btn.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
                btn.AddThemeFontSizeOverride("font_size", 13);
                _positionButtons[pos] = btn;
            }
        }

        _positionSummary = CareerUi.BodyText(card, string.Empty, 12, UiPalette.TextSecondary);
    }

    private static string FormatPositionButtonLabel(PlayerPosition position) => position switch
    {
        PlayerPosition.GK => "GK · Goalkeeper",
        PlayerPosition.LB => "LB · Left-Back",
        PlayerPosition.CB => "CB · Centre-Back",
        PlayerPosition.RB => "RB · Right-Back",
        PlayerPosition.CDM => "CDM · Def. Mid",
        PlayerPosition.CM => "CM · Central Mid",
        PlayerPosition.CAM => "CAM · Att. Mid",
        PlayerPosition.LW => "LW · Left Wing",
        PlayerPosition.CF => "CF · Centre Fwd",
        PlayerPosition.ST => "ST · Striker",
        PlayerPosition.RW => "RW · Right Wing",
        _ => position.ToString()
    };

    private void BuildBackstoryAndModeCard(VBoxContainer host)
    {
        VBoxContainer card = CareerUi.AddCard(host, elevated: false, separation: 10);
        CareerUi.SectionHeader(card, "BACKSTORY & CAREER MODE", "trophy", 16);

        _backstorySelector = new CycleSelector { Caption = "Backstory / Academy" };
        var backstoryOptions = new List<CycleOption>(BackstoryTitles.Length);
        for (int i = 0; i < BackstoryTitles.Length; i++)
        {
            backstoryOptions.Add(new CycleOption(BackstoryTitles[i], BackstoryTierTags[i]));
        }
        _backstorySelector.SetItems(backstoryOptions, initialIndex: 2); // Local Club Youth
        _backstorySelector.SelectedIndexChanged += _ => RefreshAll();
        card.AddChild(_backstorySelector);

        _backstoryDescription = CareerUi.BodyText(card, string.Empty, 12, UiPalette.TextSecondary);

        _modeSelector = new CycleSelector { Caption = "Creation Mode" };
        _modeSelector.SetItems(new[]
        {
            new CycleOption("Authentic", "Hidden potential rolled from pyramid"),
            new CycleOption("Custom", "Choose potential preset or aptitudes")
        }, initialIndex: 0);
        _modeSelector.SelectedIndexChanged += _ => RefreshAll();
        card.AddChild(_modeSelector);

        _customPanel = CareerUi.Column(card, separation: 10);

        var customDivider = new ColorRect
        {
            Color = UiPalette.BorderSubtle,
            CustomMinimumSize = new Vector2(0f, 1f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            MouseFilter = MouseFilterEnum.Ignore
        };
        _customPanel.AddChild(customDivider);

        _aptitudeModeSelector = new CycleSelector { Caption = "Potential Source" };
        _aptitudeModeSelector.SetItems(new[]
        {
            new CycleOption("Preset Ceiling", "Choose a named ceiling tier"),
            new CycleOption("Custom Sliders", "Shape Athleticism / Technical / Mental")
        }, initialIndex: 0);
        _aptitudeModeSelector.SelectedIndexChanged += _ => RefreshAll();
        _customPanel.AddChild(_aptitudeModeSelector);

        _potentialSelector = new CycleSelector { Caption = "Potential Preset" };
        var potOptions = new List<CycleOption>(PotentialTitles.Length);
        for (int i = 0; i < PotentialTitles.Length; i++)
        {
            potOptions.Add(new CycleOption(PotentialTitles[i], PotentialSubtitles[i]));
        }
        _potentialSelector.SetItems(potOptions, initialIndex: 1);
        _potentialSelector.SelectedIndexChanged += _ => RefreshPreview();
        _customPanel.AddChild(_potentialSelector);

        _sliderPanel = CareerUi.Column(_customPanel, separation: 8);
        (_athleticism, _athleticismValue) = AddAptitudeSlider(_sliderPanel, "Athleticism", 52);
        (_technical, _technicalValue) = AddAptitudeSlider(_sliderPanel, "Technical", 52);
        (_mental, _mentalValue) = AddAptitudeSlider(_sliderPanel, "Mental", 55);

        _showPotentialSelector = new CycleSelector { Caption = "Show Exact Ceilings" };
        _showPotentialSelector.SetItems(new[]
        {
            new CycleOption("Hidden", "Scout & coach estimates only"),
            new CycleOption("Visible", "Reveal exact ceiling numbers in Player tab")
        }, initialIndex: 0);
        _customPanel.AddChild(_showPotentialSelector);
    }

    private void BuildLivePreviewColumn(HBoxContainer split)
    {
        _previewCard = new LiquidGlassPanel
        {
            CustomMinimumSize = new Vector2(340f, 0f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = 0.36f
        };
        _previewCard.SetPadding(16, 16, 14, 14);
        _previewCard.SetAccentTints(UiPalette.AccentPrimary, new Color(0.24f, 0.56f, 0.92f, 1f), washStrength: 0.16f, topStripePx: 2f);
        split.AddChild(_previewCard);

        // Wrap preview contents in a ScrollContainer with 0 minimum height so it can never push
        // the bottom Start Career / Back action bar or FooterHintBar off-screen at 1280x720.
        var previewScroll = new ScrollContainer
        {
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsVertical = SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            FollowFocus = true
        };
        _previewCard.AddContent(previewScroll);

        var col = CareerUi.Column(separation: 8);
        col.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        previewScroll.AddChild(col);

        var kicker = new Label { Text = "LIVE PLAYER CARD PREVIEW" };
        UiTheme.ApplyDisplayFont(kicker, 12);
        kicker.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
        col.AddChild(kicker);

        _previewName = new Label
        {
            Text = "ALEX PLAYER",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        UiTheme.ApplyDisplayFont(_previewName, 26);
        _previewName.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        col.AddChild(_previewName);

        _previewSubline = CareerUi.BodyText(col, string.Empty, 12, UiPalette.TextSecondary);

        _previewBadges = CareerUi.Row(col, separation: 8);

        // Mini 2D pitch graphic highlighting the chosen position's zone.
        var pitchFrame = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        pitchFrame.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());
        col.AddChild(pitchFrame);

        var pitchCol = CareerUi.Column(pitchFrame, separation: 6);
        _pitchPreview = new PositionZonePreview
        {
            CustomMinimumSize = new Vector2(0f, 108f),
            SizeFlagsHorizontal = SizeFlags.ExpandFill
        };
        pitchCol.AddChild(_pitchPreview);

        _previewRoleText = CareerUi.BodyText(pitchCol, string.Empty, 11, UiPalette.TextSecondary);

        // Backstory starting-club tier preview.
        var tierCard = CareerUi.AddCard(col, elevated: true, separation: 3);
        var tierKicker = new Label { Text = "STARTING PATH" };
        UiTheme.ApplyDisplayFont(tierKicker, 12);
        tierKicker.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        tierCard.AddChild(tierKicker);

        _previewBackstoryTag = new Label { Text = string.Empty, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        _previewBackstoryTag.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        _previewBackstoryTag.AddThemeFontSizeOverride("font_size", 13);
        _previewBackstoryTag.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
        tierCard.AddChild(_previewBackstoryTag);

        _previewBackstoryNote = CareerUi.BodyText(tierCard, string.Empty, 11, UiPalette.TextSecondary);

        // Attribute summary bars.
        var attrCard = CareerUi.AddCard(col, elevated: true, separation: 6);
        _previewProfileCaption = new Label { Text = "STARTING PROFILE PREVIEW" };
        UiTheme.ApplyDisplayFont(_previewProfileCaption, 12);
        _previewProfileCaption.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        attrCard.AddChild(_previewProfileCaption);

        _previewAthBar = CreatePreviewBar(attrCard, "Athleticism");
        _previewTecBar = CreatePreviewBar(attrCard, "Technical");
        _previewMenBar = CreatePreviewBar(attrCard, "Mental");
        _previewGkBar = CreatePreviewBar(attrCard, "Goalkeeping");
    }

    private static StatBar CreatePreviewBar(Node parent, string title)
    {
        var bar = new StatBar
        {
            Title = title,
            MinValue = 0f,
            MaxValue = 99f,
            Value = 50f,
            ValueFormat = "0",
            BarHeight = 8f
        };
        parent.AddChild(bar);
        return bar;
    }

    private (HSlider Slider, Label ValueLabel) AddAptitudeSlider(Node parent, string label, int initial)
    {
        HBoxContainer row = CareerUi.Row(parent, separation: 10);
        row.Alignment = BoxContainer.AlignmentMode.Center;

        var text = new Label
        {
            Text = label,
            CustomMinimumSize = new Vector2(124f, 0f),
            VerticalAlignment = VerticalAlignment.Center
        };
        text.AddThemeFontOverride("font", UiTheme.BodyMedium);
        text.AddThemeFontSizeOverride("font_size", 13);
        text.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        row.AddChild(text);

        var slider = new HSlider
        {
            MinValue = 20,
            MaxValue = 95,
            Step = 1,
            Value = initial,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 28f),
            FocusMode = FocusModeEnum.All
        };
        row.AddChild(slider);

        Label valuePill = CareerUi.MakePill(
            initial.ToString(),
            fgColor: UiPalette.AccentPrimary,
            bgColor: UiPalette.SurfacePressed,
            borderColor: UiPalette.WithAlpha(UiPalette.AccentPrimary, 0.45f),
            tabular: true,
            fontSize: 12);
        valuePill.CustomMinimumSize = new Vector2(44f, 26f);
        row.AddChild(valuePill);

        slider.ValueChanged += newValue =>
        {
            valuePill.Text = ((int)newValue).ToString();
            RefreshPreview();
        };

        return (slider, valuePill);
    }

    private void RandomizeName()
    {
        string first = FirstNames[_nameRng.Next(FirstNames.Length)];
        string last = LastNames[_nameRng.Next(LastNames.Length)];
        _firstName.Text = first;
        _lastName.Text = last;
        RefreshPreview();
    }

    private void RefreshAll()
    {
        bool custom = _modeSelector.SelectedIndex == 1;
        bool useSliders = custom && _aptitudeModeSelector.SelectedIndex == 1;

        _customPanel.Visible = custom;
        _potentialSelector.Visible = custom && !useSliders;
        _sliderPanel.Visible = useSliders;

        int backstoryIdx = Math.Clamp(_backstorySelector.SelectedIndex, 0, BackstoryDescriptions.Length - 1);
        _backstoryDescription.Text = BackstoryDescriptions[backstoryIdx];

        RefreshPositionButtons();
        RefreshPreview();
    }

    private void RefreshPositionButtons()
    {
        foreach (KeyValuePair<PlayerPosition, Button> pair in _positionButtons)
        {
            if (pair.Key == _selectedPosition)
            {
                UiTheme.ApplyPrimaryButton(pair.Value);
            }
            else
            {
                UiTheme.ApplySecondaryButton(pair.Value);
            }
        }

        _positionSummary.Text = PositionGraph.RoleSummary(_selectedPosition);
    }

    private void RefreshPreview()
    {
        string first = _firstName.Text.Trim();
        string last = _lastName.Text.Trim();
        string fullName = string.IsNullOrWhiteSpace(first) && string.IsNullOrWhiteSpace(last)
            ? "UNNAMED PLAYER"
            : $"{first} {last}".Trim().ToUpperInvariant();
        _previewName.Text = fullName;

        int age = CareerConfig.MinimumStartingAge + _ageSelector.SelectedIndex;
        int heightCm = (int)MathF.Round((float)_heightSlider.Value);
        string footLabel = _footSelector.SelectedIndex switch
        {
            1 => "Right Foot",
            2 => "Left Foot",
            _ => "Generated Foot"
        };
        _previewSubline.Text = $"Age {age}  ·  {heightCm} cm  ·  {footLabel}  ·  {PositionGraph.DisplayName(_selectedPosition)}";

        CareerUi.Clear(_previewBadges);
        _previewBadges.AddChild(CareerUi.MakePositionPill(_selectedPosition.ToString()));

        bool custom = _modeSelector.SelectedIndex == 1;
        _previewBadges.AddChild(CareerUi.MakePill(
            custom ? "CUSTOM MODE" : "AUTHENTIC MODE",
            fgColor: custom ? UiPalette.AccentGold : UiPalette.AccentPrimary,
            bgColor: UiPalette.SurfacePressed,
            borderColor: UiPalette.WithAlpha(custom ? UiPalette.AccentGold : UiPalette.AccentPrimary, 0.45f)));

        _pitchPreview.SetSelection(CareerUi.PositionToShirtSlot(_selectedPosition), UiPalette.AccentPrimary);
        _previewRoleText.Text = PositionGraph.RoleSummary(_selectedPosition);

        int backstoryIdx = Math.Clamp(_backstorySelector.SelectedIndex, 0, BackstoryTitles.Length - 1);
        _previewBackstoryTag.Text = $"{BackstoryTitles[backstoryIdx]} — {BackstoryTierTags[backstoryIdx]}";
        _previewBackstoryNote.Text = backstoryIdx <= 2
            ? "Contracted club start with structured weekly coaching."
            : "Unattached start: train solo and impress clubs via the Free Agent & Trials board.";

        // Estimate preview bars for immediate visual feedback.
        bool useSliders = custom && _aptitudeModeSelector.SelectedIndex == 1;
        float ath, tec, men;
        if (useSliders)
        {
            _previewProfileCaption.Text = "CUSTOM LATENT APTITUDES";
            ath = (float)_athleticism.Value;
            tec = (float)_technical.Value;
            men = (float)_mental.Value;
        }
        else if (custom)
        {
            _previewProfileCaption.Text = $"PRESET CEILING: {PotentialTitles[_potentialSelector.SelectedIndex].ToUpperInvariant()}";
            float baseVal = _potentialSelector.SelectedIndex switch
            {
                0 => 46f,
                1 => 58f,
                2 => 70f,
                3 => 82f,
                _ => 92f
            };
            ath = baseVal;
            tec = baseVal;
            men = baseVal + 2f;
        }
        else
        {
            _previewProfileCaption.Text = "BACKSTORY STARTING TILT (CEILING HIDDEN)";
            (ath, tec, men) = backstoryIdx switch
            {
                0 => (54f, 62f, 56f), // Elite Academy
                1 => (52f, 56f, 55f), // Regional Academy
                2 => (55f, 48f, 52f), // Local Club Youth
                3 => (52f, 58f, 54f), // Street Football
                _ => (64f, 44f, 58f)  // Multisport Late Starter
            };
        }

        _previewAthBar.Value = ath;
        _previewTecBar.Value = tec;
        _previewMenBar.Value = men;
        _previewGkBar.Visible = _selectedPosition == PlayerPosition.GK;
        if (_previewGkBar.Visible)
        {
            _previewGkBar.Value = Math.Clamp((ath + tec + men) / 3f + 8f, 20f, 98f);
        }
    }

    private void StartCareer()
    {
        try
        {
            CareerConfig config = BuildConfig();
            config.Validate();

            _startButton.Disabled = true;
            _status.Visible = true;
            _status.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
            _status.Text = "Generating the living world…";

            CareerSession session = CareerSession.StartNewCareer(config);
            GameSession.ActiveCareer = session;
            GameSession.PendingCareerMatch = null;
            GameSession.LastCareerMatchSummary = string.Empty;
            GameSession.LastCareerAdvanceEvent = null;
            CareerSaveFiles.TryAutosave(session, out _);
            GetTree().ChangeSceneToFile(GameSession.CareerHubScene);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
            InvalidDataException or FileNotFoundException or IOException or
            FootballSim.World.Data.WorldPackException)
        {
            _startButton.Disabled = false;
            _status.Visible = true;
            _status.AddThemeColorOverride("font_color", UiPalette.SemanticDanger);
            _status.Text = $"Could not start the career: {exception.Message}";
        }
    }

    private CareerConfig BuildConfig()
    {
        bool custom = _modeSelector.SelectedIndex == 1;
        bool sliders = custom && _aptitudeModeSelector.SelectedIndex == 1;

        LatentAptitudes? aptitudes = null;
        if (sliders)
        {
            float athleticism = (float)_athleticism.Value;
            float technical = (float)_technical.Value;
            float mental = (float)_mental.Value;
            float goalkeeping = _selectedPosition == PlayerPosition.GK
                ? Math.Clamp((athleticism + technical + mental) / 3f + 8f, 5f, 98f)
                : 20f;
            aptitudes = new LatentAptitudes(athleticism, technical, mental, goalkeeping);
        }

        PotentialPreset? potential = custom && !sliders
            ? (PotentialPreset)Math.Clamp(_potentialSelector.SelectedIndex, 0, PotentialTitles.Length - 1)
            : null;

        Footedness? foot = _footSelector.SelectedIndex switch
        {
            1 => Footedness.Right,
            2 => Footedness.Left,
            _ => null
        };

        return new CareerConfig
        {
            Mode = custom ? CareerCreationMode.Custom : CareerCreationMode.Authentic,
            FirstName = _firstName.Text.Trim(),
            LastName = _lastName.Text.Trim(),
            PreferredFoot = foot,
            HeightCm = (int)MathF.Round((float)_heightSlider.Value),
            StartingAge = CareerConfig.MinimumStartingAge + _ageSelector.SelectedIndex,
            Backstory = (BackstoryKind)Math.Clamp(_backstorySelector.SelectedIndex, 0, 4),
            StartingPosition = _selectedPosition,
            CustomAptitudes = aptitudes,
            Potential = potential,
            ShowHiddenPotential = custom && _showPotentialSelector.SelectedIndex == 1,
            InitialTrainingFocus = TrainingFocus.Balanced
        };
    }

    private void RefreshHeightLabels()
    {
        int cm = (int)MathF.Round((float)_heightSlider.Value);
        _heightValueLabel.Text = $"{cm} cm";
        int delta = cm - WorldPlayer.DefaultHeightCm;
        _heightTradeOffLabel.Text = delta >= 6
            ? "Tall frame · Higher aerial & header reach, wider natural reach"
            : delta >= 2
                ? "Above-average frame · Slight aerial reach advantage"
                : delta <= -6
                    ? "Compact frame · Lower centre of gravity, natural agility & balance edge"
                    : delta <= -2
                        ? "Agile frame · Slight agility & balance edge"
                        : "Balanced frame · Neutral aerial reach and agility";
    }
}
