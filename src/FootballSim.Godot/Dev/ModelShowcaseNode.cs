using System;
using System.Collections.Generic;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Ui.Widgets;
using FootballSim.GodotClient.Visuals;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Presentation;
using FootballSim.Rules;
using Godot;
using NVector2 = System.Numerics.Vector2;
using NVector3 = System.Numerics.Vector3;

namespace FootballSim.GodotClient.Dev;

/// <summary>
/// Interactive close-up 3D Model &amp; Kit Showcase for verifying Stages V1–V4 on real stadium turf:
/// <list type="bullet">
/// <item><description><b>V1</b>: Home/Away club selection (108 world clubs + Generic), kit patterns, crests, numbers, surnames, automatic kit-clash resolution, and GK strips.</description></item>
/// <item><description><b>V2</b>: Close-up 360° orbit inspection of rig silhouettes, UVs, and <see cref="PlayerVisualStyle"/> toggles.</description></item>
/// <item><description><b>V3</b>: Full XI lineup view + seed reroll for inspecting per-player hairstyles, skin/hair palettes, body builds, sleeves, boots, and captain armband.</description></item>
/// <item><description><b>V4</b>: Side-by-side Height Scale lineup (166 cm – 200 cm) + broadcast distance comparison (1.8 m to 34 m).</description></item>
/// </list>
/// </summary>
public partial class ModelShowcaseNode : Node3D
{
    private enum LineupMode
    {
        MatchupSix = 0,
        HeroPair = 1,
        FrontAndBack = 2,
        HeightScale = 3,
        FullHomeXi = 4,
        AppearanceSweep = 5
    }

    private enum PoseMode
    {
        Idle = 0,
        Jog = 1,
        Sprint = 2,
        ShieldCrouch = 3,
        KickLoop = 4,
        KeeperDive = 5
    }

    private enum RigStyleMode
    {
        Recommended = 0,
        WithBoots = 1,
        NoLegs = 2,
        StrictFourPiece = 3
    }

    private sealed class ShowcaseActor
    {
        public required FootballerState State { get; init; }
        public required PlayerVisualRig Rig { get; init; }
        public required PlayerDynamicsSolver Solver { get; init; }
        public required NVector3 AnchorPosition { get; init; }
        public required NVector2 BaseFacingXZ { get; init; }
        public required PlayerVisualDescriptor Descriptor { get; init; }
    }

    private static readonly string[] FallbackHomeNames =
    {
        "HENDERSON", "WARD", "BENNETT", "COLEMAN", "TAYLOR", "CARTER",
        "MILLER", "BROOKS", "PRICE", "BRANNWELL", "FOSTER"
    };

    private static readonly string[] FallbackAwayNames =
    {
        "MORENO", "SILVA", "CASTRO", "NAVARRO", "ORTEGA", "DELGADO",
        "VARGAS", "RAMOS", "SOTO", "ALVAREZ", "MENDEZ"
    };

    private static readonly TacticalRole[] ElevenRoles =
    {
        TacticalRole.Goalkeeper,
        TacticalRole.FullBack,
        TacticalRole.CenterBack,
        TacticalRole.CenterBack,
        TacticalRole.FullBack,
        TacticalRole.DefensiveMidfielder,
        TacticalRole.CentralMidfielder,
        TacticalRole.CentralMidfielder,
        TacticalRole.Winger,
        TacticalRole.Striker,
        TacticalRole.Winger
    };

    private readonly List<ShowcaseActor> _actors = new();
    private readonly List<int> _clubOrder = new();
    private readonly Random _uiRng = new(20261217);

    private PitchSurfaceHandle? _pitchSurface;
    private Camera3D _camera = null!;
    private Node3D _stageRoot = null!;
    private MeshInstance3D _ballNode = null!;
    private PlayerDynamicsSettings _dynamicsSettings = new();

    // Orbit camera state
    private Vector3 _cameraTarget = new(0f, 1.05f, 0f);
    private float _cameraYawRad = 0.32f;
    private float _cameraPitchRad = 0.24f;
    private float _cameraDistance = 5.4f;
    private bool _autoOrbit;
    private bool _isDraggingOrbit;
    private Vector2 _lastDragPos;

    // Selection state
    private int _homeClubId = QuickMatchWorld.GenericClubId;
    private int _awayClubId = QuickMatchWorld.GenericClubId;
    private LineupMode _lineupMode = LineupMode.MatchupSix;
    private PoseMode _poseMode = PoseMode.Idle;
    private RigStyleMode _styleMode = RigStyleMode.Recommended;
    private int _appearanceSeedOffset;
    private bool _show3dBadges = true;
    private bool _uiVisible = true;
    private float _simTime;
    private float _actionLoopTimer;
    private int _syntheticTick;

    // HUD / Inspector references
    private CanvasLayer _uiCanvas = null!;
    private Control _hudRoot = null!;
    private LiquidGlassPanel _inspectorPanel = null!;
    private ClubBrowserModal _clubBrowserModal = null!;
    private bool _browserTargetIsHome;

    private ClubCrestControl _homeCrest = null!;
    private ClubCrestControl _awayCrest = null!;
    private Label _homeNameLabel = null!;
    private Label _awayNameLabel = null!;
    private Label _homeKitMetaLabel = null!;
    private Label _awayKitMetaLabel = null!;
    private Label _clashStatusLabel = null!;
    private Label _cameraStatusLabel = null!;
    private Button _autoSpinButton = null!;
    private Button _badgesButton = null!;
    private Label _hiddenHintBanner = null!;

    public override void _Ready()
    {
        GameSettings.Load();
        UiInputRouter.EnsureUiActionsRegistered();

        BuildClubList();
        BuildWorldStage();
        BuildHud();
        RebuildActors();
        UpdateCameraTransform(0f);
    }

    public override void _ExitTree()
    {
        ClearActors();
        UiFocusManager.Reset();
    }

    public override void _Process(double delta)
    {
        float dt = (float)Math.Clamp(delta, 0.0, 0.05);
        _simTime += dt;
        _actionLoopTimer += dt;

        HandleKeyboardCameraOrbit(dt);

        if (_autoOrbit && !_isDraggingOrbit)
        {
            _cameraYawRad += dt * 0.55f;
        }

        UpdateCameraTransform(dt);
        StepShowcaseActors(dt);
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        if (_clubBrowserModal.IsOpen)
        {
            return;
        }

        if (@event is InputEventKey key && key.Pressed && !key.Echo)
        {
            switch (key.Keycode)
            {
                case Key.Escape:
                    GameSession.ReturnToDebugMenu(GetTree());
                    GetViewport()?.SetInputAsHandled();
                    return;

                case Key.Tab:
                    SetUiVisible(!_uiVisible);
                    GetViewport()?.SetInputAsHandled();
                    return;

                case Key.Space:
                    ToggleAutoSpin();
                    GetViewport()?.SetInputAsHandled();
                    return;

                case Key.R:
                    ApplyCameraPreset(yawRad: 0.32f, pitchRad: 0.24f, distance: DefaultDistanceForLineup(_lineupMode));
                    GetViewport()?.SetInputAsHandled();
                    return;

                case Key.Key1:
                    ApplyCameraPreset(yawRad: 0f, pitchRad: 0.16f, distance: 3.1f);
                    GetViewport()?.SetInputAsHandled();
                    return;

                case Key.Key2:
                    ApplyCameraPreset(yawRad: MathF.PI, pitchRad: 0.18f, distance: 3.1f);
                    GetViewport()?.SetInputAsHandled();
                    return;

                case Key.Key3:
                    ApplyCameraPreset(yawRad: 0.45f, pitchRad: 0.26f, distance: DefaultDistanceForLineup(_lineupMode));
                    GetViewport()?.SetInputAsHandled();
                    return;

                case Key.Key4:
                    ApplyCameraPreset(yawRad: 0f, pitchRad: 0.90f, distance: 34f);
                    GetViewport()?.SetInputAsHandled();
                    return;
            }
        }

        if (@event is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.WheelUp && mb.Pressed)
            {
                _cameraDistance = Math.Clamp(_cameraDistance * 0.88f, 1.8f, 38f);
                GetViewport()?.SetInputAsHandled();
            }
            else if (mb.ButtonIndex == MouseButton.WheelDown && mb.Pressed)
            {
                _cameraDistance = Math.Clamp(_cameraDistance * 1.14f, 1.8f, 38f);
                GetViewport()?.SetInputAsHandled();
            }
            else if (mb.ButtonIndex is MouseButton.Left or MouseButton.Right)
            {
                _isDraggingOrbit = mb.Pressed;
                _lastDragPos = mb.Position;
                if (mb.Pressed)
                {
                    GetViewport()?.SetInputAsHandled();
                }
            }
        }
        else if (@event is InputEventMouseMotion mm && _isDraggingOrbit)
        {
            Vector2 delta = mm.Position - _lastDragPos;
            _lastDragPos = mm.Position;
            _cameraYawRad -= delta.X * 0.0085f;
            _cameraPitchRad = Math.Clamp(_cameraPitchRad + delta.Y * 0.0065f, 0.04f, 1.32f);
            GetViewport()?.SetInputAsHandled();
        }
    }

    // -------------------------------------------------------------------------
    // World Stage Setup (real pitch lighting & turf)
    // -------------------------------------------------------------------------

    private void BuildClubList()
    {
        _clubOrder.Clear();
        _clubOrder.Add(QuickMatchWorld.GenericClubId);

        if (QuickMatchWorld.TryEnsureLoaded(out _) && QuickMatchWorld.AllClubs.Count > 0)
        {
            for (int i = 0; i < QuickMatchWorld.AllClubs.Count; i++)
            {
                _clubOrder.Add(QuickMatchWorld.AllClubs[i].ClubId);
            }

            // Start on two real Division 1 clubs so procedural kits & crests are visible immediately.
            _homeClubId = QuickMatchWorld.AllClubs[0].ClubId;
            _awayClubId = QuickMatchWorld.AllClubs.Count > 1
                ? QuickMatchWorld.AllClubs[1].ClubId
                : QuickMatchWorld.AllClubs[0].ClubId;
        }
        else
        {
            _homeClubId = QuickMatchWorld.GenericClubId;
            _awayClubId = QuickMatchWorld.GenericClubId;
        }
    }

    private void BuildWorldStage()
    {
        PitchQualitySettings quality = PitchQualitySettings.For(GameSettings.PitchDetail);
        _pitchSurface = PitchVisualBuilder.Build(this, new PitchDimensions(), quality, -1f, 1f);
        GetViewport().ScreenSpaceAA = quality.ScreenSpaceAA;

        // Soft cool fill light opposite the sun so the shadowed back of jerseys remains clearly inspectable.
        var fillLight = new DirectionalLight3D
        {
            Name = "ShowcaseFillLight",
            RotationDegrees = new Vector3(-22f, -150f, 0f),
            LightColor = new Color(0.88f, 0.93f, 1.0f),
            LightEnergy = 0.35f,
            ShadowEnabled = false
        };
        AddChild(fillLight);

        _stageRoot = new Node3D { Name = "ShowcaseActors" };
        AddChild(_stageRoot);

        _ballNode = new MeshInstance3D
        {
            Name = "ShowcaseBall",
            Mesh = new SphereMesh { Radius = 0.11f, Height = 0.22f },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = Colors.White, Roughness = 0.32f },
            Position = new Vector3(0f, 0.11f, 1.35f)
        };
        AddChild(_ballNode);

        _camera = new Camera3D
        {
            Name = "ShowcaseCamera",
            Fov = 40f,
            Near = 0.1f,
            Far = 250f
        };
        AddChild(_camera);
        _camera.MakeCurrent();
    }

    // -------------------------------------------------------------------------
    // Inspector UI (Modern Broadcast Slate / Liquid Glass)
    // -------------------------------------------------------------------------

    private void BuildHud()
    {
        _uiCanvas = new CanvasLayer();
        AddChild(_uiCanvas);

        _hudRoot = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
        _hudRoot.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        UiTheme.ApplyTo(_hudRoot);
        _uiCanvas.AddChild(_hudRoot);

        // --- Left Inspector Dock ---
        _inspectorPanel = new LiquidGlassPanel
        {
            AnchorLeft = 0f,
            AnchorRight = 0f,
            AnchorTop = 0f,
            AnchorBottom = 1f,
            OffsetLeft = 16f,
            OffsetTop = 16f,
            OffsetRight = 376f,
            OffsetBottom = -16f,
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        _inspectorPanel.SetPadding(16, 16, 14, 14);
        _inspectorPanel.SetGlassStyle(new Color(0.045f, 0.068f, 0.112f, 0.86f), blurLod: 2.8f, sheenStrength: 0.045f);
        _inspectorPanel.SetAccentTints(UiPalette.AccentGold, UiPalette.AccentPrimary, washStrength: 0.14f, topStripePx: 2f);
        _hudRoot.AddChild(_inspectorPanel);

        var dockVBox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        dockVBox.AddThemeConstantOverride("separation", 10);
        _inspectorPanel.AddContent(dockVBox);

        // Header row
        var headerRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        headerRow.AddThemeConstantOverride("separation", 8);
        dockVBox.AddChild(headerRow);

        var titleCol = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        titleCol.AddThemeConstantOverride("separation", 0);
        headerRow.AddChild(titleCol);

        var eyebrow = new Label { Text = "DEBUG // STAGES V1–V4" };
        eyebrow.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        eyebrow.AddThemeFontSizeOverride("font_size", 10);
        eyebrow.AddThemeColorOverride("font_color", UiPalette.AccentGold);
        titleCol.AddChild(eyebrow);

        var titleLabel = new Label { Text = "MODEL & KIT SHOWCASE" };
        UiTheme.ApplyDisplayFont(titleLabel, 24);
        titleLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        titleCol.AddChild(titleLabel);

        var backBtn = new Button
        {
            Text = "Back",
            CustomMinimumSize = new Vector2(72f, 34f),
            FocusMode = Control.FocusModeEnum.All
        };
        UiTheme.ApplySecondaryButton(backBtn);
        backBtn.Pressed += () => GameSession.ReturnToDebugMenu(GetTree());
        headerRow.AddChild(backBtn);

        dockVBox.AddChild(MakeDivider());

        // Scrollable controls body
        var scroll = new ScrollContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
        };
        dockVBox.AddChild(scroll);

        var controls = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        controls.AddThemeConstantOverride("separation", 10);
        scroll.AddChild(controls);

        // --- Section: Club Kits ---
        controls.AddChild(MakeSectionHeader("CLUB KITS & CLASH TEST"));
        controls.AddChild(BuildClubRow(isHome: true));
        controls.AddChild(BuildClubRow(isHome: false));

        var kitActionRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        kitActionRow.AddThemeConstantOverride("separation", 6);
        controls.AddChild(kitActionRow);

        kitActionRow.AddChild(MakeCompactButton("Swap", SwapClubs));
        kitActionRow.AddChild(MakeCompactButton("Random", RandomizeClubs));
        kitActionRow.AddChild(MakeCompactButton("Test Clash", PickClashingAwayClub, highlight: true));

        _clashStatusLabel = new Label
        {
            Text = string.Empty,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        _clashStatusLabel.AddThemeFontOverride("font", UiTheme.BodyFont);
        _clashStatusLabel.AddThemeFontSizeOverride("font_size", 11);
        _clashStatusLabel.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        controls.AddChild(_clashStatusLabel);

        controls.AddChild(MakeDivider());

        // --- Section: Stage & Pose ---
        controls.AddChild(MakeSectionHeader("STAGE, RIG & POSES"));

        var lineupSelector = new CycleSelector { Caption = "Lineup" };
        lineupSelector.SetItems(new[]
        {
            new CycleOption("Matchup (6 · H/A + GK)", LineupMode.MatchupSix),
            new CycleOption("Hero Pair (2)", LineupMode.HeroPair),
            new CycleOption("Front & Back (4)", LineupMode.FrontAndBack),
            new CycleOption("Height Scale (166–200cm)", LineupMode.HeightScale),
            new CycleOption("Full Home XI (11)", LineupMode.FullHomeXi),
            new CycleOption("Appearance Sweep (12 · V3)", LineupMode.AppearanceSweep)
        }, initialIndex: 0);
        lineupSelector.SelectedIndexChanged += idx =>
        {
            _lineupMode = (LineupMode)idx;
            _cameraDistance = DefaultDistanceForLineup(_lineupMode);
            RebuildActors();
        };
        controls.AddChild(lineupSelector);

        var poseSelector = new CycleSelector { Caption = "Pose" };
        poseSelector.SetItems(new[]
        {
            new CycleOption("Idle / Scan", PoseMode.Idle),
            new CycleOption("Jog Stride", PoseMode.Jog),
            new CycleOption("Sprint Lean", PoseMode.Sprint),
            new CycleOption("Shield / Crouch", PoseMode.ShieldCrouch),
            new CycleOption("Kick Impulse Loop", PoseMode.KickLoop),
            new CycleOption("Keeper Dive Loop", PoseMode.KeeperDive)
        }, initialIndex: 0);
        poseSelector.SelectedIndexChanged += idx =>
        {
            _poseMode = (PoseMode)idx;
            _actionLoopTimer = 0f;
            ResetActorPoses();
        };
        controls.AddChild(poseSelector);

        var styleSelector = new CycleSelector { Caption = "Rig Style" };
        styleSelector.SetItems(new[]
        {
            new CycleOption("Recommended", RigStyleMode.Recommended),
            new CycleOption("With Boots", RigStyleMode.WithBoots),
            new CycleOption("No Legs", RigStyleMode.NoLegs),
            new CycleOption("Strict 4-Piece", RigStyleMode.StrictFourPiece)
        }, initialIndex: 0);
        styleSelector.SelectedIndexChanged += idx =>
        {
            _styleMode = (RigStyleMode)idx;
            _dynamicsSettings.Style = ResolveStyle(_styleMode);
            RebuildActors();
        };
        controls.AddChild(styleSelector);

        var utilityRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        utilityRow.AddThemeConstantOverride("separation", 6);
        controls.AddChild(utilityRow);

        utilityRow.AddChild(MakeCompactButton("Reroll Seeds", () =>
        {
            _appearanceSeedOffset += 17;
            RebuildActors();
        }));

        _badgesButton = MakeCompactButton("3D Tags: ON", () =>
        {
            _show3dBadges = !_show3dBadges;
            _badgesButton.Text = _show3dBadges ? "3D Tags: ON" : "3D Tags: OFF";
            for (int i = 0; i < _actors.Count; i++)
                _actors[i].Rig.SetPositionBadgeVisible(_show3dBadges);
        });
        utilityRow.AddChild(_badgesButton);

        controls.AddChild(MakeDivider());

        // --- Section: Camera Presets ---
        controls.AddChild(MakeSectionHeader("CAMERA PRESETS"));

        var camRow1 = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        camRow1.AddThemeConstantOverride("separation", 6);
        controls.AddChild(camRow1);
        camRow1.AddChild(MakeCompactButton("Front [1]", () => ApplyCameraPreset(0f, 0.16f, 3.1f)));
        camRow1.AddChild(MakeCompactButton("Back [2]", () => ApplyCameraPreset(MathF.PI, 0.18f, 3.1f)));
        camRow1.AddChild(MakeCompactButton("3/4 [3]", () => ApplyCameraPreset(0.45f, 0.26f, DefaultDistanceForLineup(_lineupMode))));

        var camRow2 = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        camRow2.AddThemeConstantOverride("separation", 6);
        controls.AddChild(camRow2);
        camRow2.AddChild(MakeCompactButton("Broadcast [4]", () => ApplyCameraPreset(0f, 0.90f, 34f)));

        _autoSpinButton = MakeCompactButton("Spin: OFF", ToggleAutoSpin);
        camRow2.AddChild(_autoSpinButton);
        camRow2.AddChild(MakeCompactButton("Hide UI [Tab]", () => SetUiVisible(false)));

        // Footer camera readout
        dockVBox.AddChild(MakeDivider());
        _cameraStatusLabel = new Label
        {
            Text = "Drag: Orbit · Scroll: Zoom · Space: Spin · Tab: Hide UI",
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        _cameraStatusLabel.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        _cameraStatusLabel.AddThemeFontSizeOverride("font_size", 11);
        _cameraStatusLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        dockVBox.AddChild(_cameraStatusLabel);

        // Minimal corner hint when UI is hidden via Tab
        _hiddenHintBanner = new Label
        {
            Text = "Press Tab to restore Showcase UI  ·  Drag to Orbit  ·  Scroll to Zoom  ·  Esc to Exit",
            Visible = false,
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 1f,
            AnchorBottom = 1f,
            OffsetLeft = -280f,
            OffsetRight = 280f,
            OffsetTop = -36f,
            OffsetBottom = -12f,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _hiddenHintBanner.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        _hiddenHintBanner.AddThemeFontSizeOverride("font_size", 12);
        _hiddenHintBanner.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        _hiddenHintBanner.AddThemeStyleboxOverride("normal", UiTheme.PillBadge(
            UiPalette.WithAlpha(UiPalette.BgCanvas, 0.78f), UiPalette.BorderStrong));
        _uiCanvas.AddChild(_hiddenHintBanner);

        // Shared scalable Club Browser modal
        _clubBrowserModal = new ClubBrowserModal();
        _clubBrowserModal.ClubSelected += clubId =>
        {
            if (_browserTargetIsHome)
                _homeClubId = clubId;
            else
                _awayClubId = clubId;
            RebuildActors();
        };
        _uiCanvas.AddChild(_clubBrowserModal);
    }

    private Control BuildClubRow(bool isHome)
    {
        var card = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        card.AddThemeStyleboxOverride("panel", UiTheme.ElevatedCard());

        var vbox = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        vbox.AddThemeConstantOverride("separation", 6);
        card.AddChild(vbox);

        var topRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        topRow.AddThemeConstantOverride("separation", 8);
        vbox.AddChild(topRow);

        var crest = new ClubCrestControl();
        topRow.AddChild(crest);

        var textCol = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center
        };
        textCol.AddThemeConstantOverride("separation", 1);
        topRow.AddChild(textCol);

        var sideTag = new Label { Text = isHome ? "HOME CLUB" : "AWAY CLUB" };
        sideTag.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        sideTag.AddThemeFontSizeOverride("font_size", 10);
        sideTag.AddThemeColorOverride("font_color", isHome ? UiPalette.AccentPrimary : UiPalette.AccentGold);
        textCol.AddChild(sideTag);

        var nameLabel = new Label
        {
            Text = isHome ? "HOME" : "AWAY",
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        UiTheme.ApplyDisplayFont(nameLabel, 19);
        nameLabel.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        textCol.AddChild(nameLabel);

        var kitMeta = new Label
        {
            Text = string.Empty,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        kitMeta.AddThemeFontOverride("font", UiTheme.BodyFont);
        kitMeta.AddThemeFontSizeOverride("font_size", 11);
        kitMeta.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        textCol.AddChild(kitMeta);

        if (isHome)
        {
            _homeCrest = crest;
            _homeNameLabel = nameLabel;
            _homeKitMetaLabel = kitMeta;
        }
        else
        {
            _awayCrest = crest;
            _awayNameLabel = nameLabel;
            _awayKitMetaLabel = kitMeta;
        }

        var btnRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        btnRow.AddThemeConstantOverride("separation", 6);
        vbox.AddChild(btnRow);

        btnRow.AddChild(MakeCompactButton("< Prev", () => StepClub(isHome, -1)));
        btnRow.AddChild(MakeCompactButton("Next >", () => StepClub(isHome, +1)));
        btnRow.AddChild(MakeCompactButton("Browse…", () => OpenClubBrowser(isHome), highlight: true));

        return card;
    }

    // -------------------------------------------------------------------------
    // Club Selection & Clash Helpers
    // -------------------------------------------------------------------------

    private void StepClub(bool isHome, int delta)
    {
        if (_clubOrder.Count == 0) return;

        int current = isHome ? _homeClubId : _awayClubId;
        int index = _clubOrder.IndexOf(current);
        if (index < 0) index = 0;

        index = (index + delta + _clubOrder.Count) % _clubOrder.Count;
        int nextId = _clubOrder[index];

        if (isHome) _homeClubId = nextId;
        else _awayClubId = nextId;
        RebuildActors();
    }

    private void OpenClubBrowser(bool isHome)
    {
        if (!QuickMatchWorld.TryEnsureLoaded(out _)) return;

        _browserTargetIsHome = isHome;
        int currentId = isHome ? _homeClubId : _awayClubId;
        QuickMatchSideSummary summary = QuickMatchWorld.GetSideSummary(currentId, isHome);
        _clubBrowserModal.Open(
            isHome ? "Showcase: Select Home Club" : "Showcase: Select Away Club",
            currentId,
            initialTierFilter: summary.Tier,
            accentColor: UiPalette.FromRgb(summary.PrimaryColor));
    }

    private void SwapClubs()
    {
        (_homeClubId, _awayClubId) = (_awayClubId, _homeClubId);
        RebuildActors();
    }

    private void RandomizeClubs()
    {
        if (_clubOrder.Count < 3) return;
        int hIdx = 1 + _uiRng.Next(_clubOrder.Count - 1);
        int aIdx = 1 + _uiRng.Next(_clubOrder.Count - 1);
        if (aIdx == hIdx) aIdx = 1 + (aIdx % (_clubOrder.Count - 1));
        _homeClubId = _clubOrder[hIdx];
        _awayClubId = _clubOrder[aIdx];
        RebuildActors();
    }

    private void PickClashingAwayClub()
    {
        QuickMatchSideSummary homeSummary = QuickMatchWorld.GetSideSummary(_homeClubId, isHome: true);
        KitRgb homePrimary = KitTextureBaker.FromGodotColor(UiPalette.FromRgb(homeSummary.PrimaryColor));
        KitRgb homeSecondary = KitTextureBaker.FromGodotColor(UiPalette.FromRgb(homeSummary.SecondaryColor));
        ClubKitRecipe homeBase = ClubKitGenerator.DeriveRecipe(
            _homeClubId <= 0 ? -1 : _homeClubId, homeSummary.Name, homePrimary, homeSecondary);

        // Find a distinct club whose primary colour clashes with Home, cycling past the current Away club.
        var clashingIds = new List<int>();
        IReadOnlyList<QuickMatchClubEntry> clubs = QuickMatchWorld.AllClubs;
        for (int i = 0; i < clubs.Count; i++)
        {
            QuickMatchClubEntry entry = clubs[i];
            if (entry.ClubId == _homeClubId) continue;

            KitRgb awayP = KitTextureBaker.FromGodotColor(UiPalette.FromRgb(entry.PrimaryColor));
            KitRgb awayS = KitTextureBaker.FromGodotColor(UiPalette.FromRgb(entry.SecondaryColor));
            ClubKitRecipe awayBase = ClubKitGenerator.DeriveRecipe(entry.ClubId, entry.Name, awayP, awayS);
            if (ClubKitGenerator.AreOutfieldKitsClashing(homeBase, awayBase))
            {
                clashingIds.Add(entry.ClubId);
            }
        }

        if (clashingIds.Count > 0)
        {
            int curPos = clashingIds.IndexOf(_awayClubId);
            _awayClubId = clashingIds[(curPos + 1) % clashingIds.Count];
        }
        else
        {
            // Fallback: mirror the exact same club to force guaranteed clash resolution.
            _awayClubId = _homeClubId;
        }

        RebuildActors();
    }

    // -------------------------------------------------------------------------
    // Rig Construction & Actor Lineups
    // -------------------------------------------------------------------------

    private void ClearActors()
    {
        for (int i = 0; i < _actors.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_actors[i].Rig))
            {
                _actors[i].Rig.QueueFree();
            }
        }
        _actors.Clear();
    }

    private void RebuildActors()
    {
        ClearActors();

        MatchClubIdentity identity = BuildCurrentClubIdentity(out QuickMatchTeamSetup? teamSetup);
        var factory = new PlayerRigFactory(identity);
        PlayerVisualStyle style = ResolveStyle(_styleMode);

        UpdateClubInspectorReadout(identity, factory.Kits);

        switch (_lineupMode)
        {
            case LineupMode.MatchupSix:
                SpawnMatchupSix(factory, style, identity, teamSetup);
                break;

            case LineupMode.HeroPair:
                SpawnHeroPair(factory, style, identity, teamSetup);
                break;

            case LineupMode.FrontAndBack:
                SpawnFrontAndBack(factory, style, identity, teamSetup);
                break;

            case LineupMode.HeightScale:
                SpawnHeightScale(factory, style, identity, teamSetup);
                break;

            case LineupMode.FullHomeXi:
                SpawnFullHomeXi(factory, style, identity, teamSetup);
                break;

            case LineupMode.AppearanceSweep:
                SpawnAppearanceSweep(factory, style, identity, teamSetup);
                break;
        }

        _ballNode.Visible = _lineupMode is LineupMode.MatchupSix or LineupMode.HeroPair;
        if (_ballNode.Visible)
            _pitchSurface?.SetBallShadow(_ballNode.Position, 0.11f);
        else
            _pitchSurface?.ClearBallShadow();
        ResetActorPoses();
    }

    private void SpawnMatchupSix(
        PlayerRigFactory factory,
        PlayerVisualStyle style,
        MatchClubIdentity identity,
        QuickMatchTeamSetup? setup)
    {
        // Home side (left): GK, Striker facing camera (+Z), Midfielder facing away (-Z) to show back number & name
        SpawnActor(factory, style, id: 1, TeamId.Home, shirt: 1, TacticalRole.Goalkeeper,
            anchor: new NVector3(-2.6f, 0f, -0.3f), facingXZ: new NVector2(0f, 1f),
            identity, setup, heightMeters: 1.92f, isCaptain: false, isHuman: false, useSpecHeight: true);

        SpawnActor(factory, style, id: 10, TeamId.Home, shirt: 10, TacticalRole.Striker,
            anchor: new NVector3(-1.35f, 0f, 0.25f), facingXZ: new NVector2(0.18f, 0.98f),
            identity, setup, heightMeters: 1.82f, isCaptain: true, isHuman: true, useSpecHeight: true);

        SpawnActor(factory, style, id: 7, TeamId.Home, shirt: 7, TacticalRole.Winger,
            anchor: new NVector3(-0.35f, 0f, -0.45f), facingXZ: new NVector2(0f, -1f),
            identity, setup, heightMeters: 1.74f, isCaptain: false, isHuman: false, useSpecHeight: true);

        // Away side (right): Winger facing away (-Z), Striker facing camera (+Z), GK
        SpawnActor(factory, style, id: 19, TeamId.Away, shirt: 8, TacticalRole.CentralMidfielder,
            anchor: new NVector3(0.65f, 0f, -0.45f), facingXZ: new NVector2(0f, -1f),
            identity, setup, heightMeters: 1.79f, isCaptain: false, isHuman: false, useSpecHeight: true);

        SpawnActor(factory, style, id: 21, TeamId.Away, shirt: 9, TacticalRole.Striker,
            anchor: new NVector3(1.65f, 0f, 0.25f), facingXZ: new NVector2(-0.18f, 0.98f),
            identity, setup, heightMeters: 1.88f, isCaptain: true, isHuman: false, useSpecHeight: true);

        SpawnActor(factory, style, id: 12, TeamId.Away, shirt: 1, TacticalRole.Goalkeeper,
            anchor: new NVector3(2.9f, 0f, -0.3f), facingXZ: new NVector2(0f, 1f),
            identity, setup, heightMeters: 1.94f, isCaptain: false, isHuman: false, useSpecHeight: true);
    }

    private void SpawnHeroPair(
        PlayerRigFactory factory,
        PlayerVisualStyle style,
        MatchClubIdentity identity,
        QuickMatchTeamSetup? setup)
    {
        SpawnActor(factory, style, id: 10, TeamId.Home, shirt: 10, TacticalRole.Striker,
            anchor: new NVector3(-0.75f, 0f, 0f), facingXZ: new NVector2(0.12f, 0.99f),
            identity, setup, heightMeters: 1.84f, isCaptain: true, isHuman: false);

        SpawnActor(factory, style, id: 21, TeamId.Away, shirt: 9, TacticalRole.Striker,
            anchor: new NVector3(0.75f, 0f, 0f), facingXZ: new NVector2(-0.12f, 0.99f),
            identity, setup, heightMeters: 1.84f, isCaptain: true, isHuman: false);
    }

    private void SpawnFrontAndBack(
        PlayerRigFactory factory,
        PlayerVisualStyle style,
        MatchClubIdentity identity,
        QuickMatchTeamSetup? setup)
    {
        SpawnActor(factory, style, id: 10, TeamId.Home, shirt: 10, TacticalRole.Striker,
            anchor: new NVector3(-1.8f, 0f, 0f), facingXZ: new NVector2(0f, 1f),
            identity, setup, heightMeters: 1.82f, isCaptain: true, isHuman: false);

        SpawnActor(factory, style, id: 8, TeamId.Home, shirt: 8, TacticalRole.CentralMidfielder,
            anchor: new NVector3(-0.6f, 0f, 0f), facingXZ: new NVector2(0f, -1f),
            identity, setup, heightMeters: 1.82f, isCaptain: false, isHuman: false);

        SpawnActor(factory, style, id: 21, TeamId.Away, shirt: 9, TacticalRole.Striker,
            anchor: new NVector3(0.6f, 0f, 0f), facingXZ: new NVector2(0f, 1f),
            identity, setup, heightMeters: 1.82f, isCaptain: true, isHuman: false);

        SpawnActor(factory, style, id: 19, TeamId.Away, shirt: 7, TacticalRole.Winger,
            anchor: new NVector3(1.8f, 0f, 0f), facingXZ: new NVector2(0f, -1f),
            identity, setup, heightMeters: 1.82f, isCaptain: false, isHuman: false);
    }

    private void SpawnHeightScale(
        PlayerRigFactory factory,
        PlayerVisualStyle style,
        MatchClubIdentity identity,
        QuickMatchTeamSetup? setup)
    {
        float[] heights = { 1.66f, 1.74f, 1.82f, 1.90f, 2.00f };
        int[] shirts = { 7, 11, 8, 4, 1 };
        TacticalRole[] roles =
        {
            TacticalRole.Winger,
            TacticalRole.FullBack,
            TacticalRole.CentralMidfielder,
            TacticalRole.CenterBack,
            TacticalRole.Goalkeeper
        };

        for (int i = 0; i < heights.Length; i++)
        {
            float x = (i - 2) * 1.15f;
            int id = i + 1;
            SpawnActor(factory, style, id, TeamId.Home, shirts[i], roles[i],
                anchor: new NVector3(x, 0f, 0f), facingXZ: new NVector2(0f, 1f),
                identity, setup, heightMeters: heights[i], isCaptain: i == 3, isHuman: false,
                customBadgeText: $"#{shirts[i]} {MathF.Round(heights[i] * 100f):0}cm");
        }
    }

    private void SpawnFullHomeXi(
        PlayerRigFactory factory,
        PlayerVisualStyle style,
        MatchClubIdentity identity,
        QuickMatchTeamSetup? setup)
    {
        for (int i = 0; i < 11; i++)
        {
            float t = (i - 5) / 5f;
            float x = t * 5.6f;
            float z = -0.85f * (1f - t * t);
            float height = i == 0 ? 1.93f : (i is 2 or 3 ? 1.89f : (i is 8 or 10 ? 1.73f : 1.81f));

            SpawnActor(factory, style, id: i + 1, TeamId.Home, shirt: i + 1, ElevenRoles[i],
                anchor: new NVector3(x, 0f, z), facingXZ: new NVector2(-t * 0.22f, 0.97f),
                identity, setup, heightMeters: height, isCaptain: i == 3, isHuman: i == 9, useSpecHeight: true);
        }
    }

    private void SpawnAppearanceSweep(
        PlayerRigFactory factory,
        PlayerVisualStyle style,
        MatchClubIdentity identity,
        QuickMatchTeamSetup? setup)
    {
        // All 12 hairstyles arranged in 2 close staggered rows of 6 so every silhouette is large and
        // inspectable up close, cycling skin tones, hair colours (incl. grey), boot colours, 3 facial hair
        // variants, headbands, short/long sleeves, captain's armband, and lean->broad build widths.
        int count = PlayerAppearanceProfile.HairstyleCount;
        int perRow = 6;
        for (int i = 0; i < count; i++)
        {
            int row = i / perRow; // 0 = front row, 1 = back row
            int col = i % perRow;
            float colNorm = (col / (float)(perRow - 1)) * 2f - 1f; // -1 .. +1
            float x = colNorm * 3.1f + (row == 1 ? 0.25f : -0.25f);
            float z = row == 0 ? 0.65f : -0.85f;
            float frac = i / (float)Math.Max(1, count - 1);
            float buildWidth = Math.Clamp(
                PlayerAppearanceProfile.MinBuildWidthScale + frac * (PlayerAppearanceProfile.MaxBuildWidthScale - PlayerAppearanceProfile.MinBuildWidthScale),
                PlayerAppearanceProfile.MinBuildWidthScale,
                PlayerAppearanceProfile.MaxBuildWidthScale);

            var hair = (Hairstyle)i;
            FacialHairStyle facialHair = (i % 4) switch
            {
                0 => FacialHairStyle.StubbleJaw,
                2 => FacialHairStyle.Goatee,
                3 => FacialHairStyle.FullBeard,
                _ => FacialHairStyle.None
            };
            bool headband = i is 1 or 5 or 10;
            var profile = new PlayerAppearanceProfile(
                SkinToneIndex: i % PlayerAppearanceProfile.SkinToneCount,
                HairColorIndex: i % PlayerAppearanceProfile.HairColorCount,
                Hairstyle: hair,
                BootColorIndex: i % PlayerAppearanceProfile.BootColorCount,
                SleeveLength: (i % 2 == 1) ? SleeveLength.Long : SleeveLength.Short,
                HasHeadband: headband,
                HeadbandPalette: i == 1 ? HeadbandPalette.ClubPrimary : (i == 5 ? HeadbandPalette.White : HeadbandPalette.ClubSecondary),
                FacialHair: facialHair,
                HasCaptainArmband: i == 3,
                BuildWidthScale: buildWidth);

            string badge = $"{hair} · {(profile.SleeveLength == SleeveLength.Long ? "LS" : "SS")}";
            int shirt = (i % 10) + 2;
            SpawnActor(factory, style, id: i + 2, TeamId.Home, shirt: shirt, ElevenRoles[(i % 10) + 1],
                anchor: new NVector3(x, 0f, z), facingXZ: new NVector2(-colNorm * 0.14f, 0.99f),
                identity, setup, heightMeters: 1.82f, isCaptain: i == 3, isHuman: false,
                customBadgeText: badge, appearanceOverride: profile);
        }
    }

    private void SpawnActor(
        PlayerRigFactory factory,
        PlayerVisualStyle style,
        int id,
        TeamId team,
        int shirt,
        TacticalRole role,
        NVector3 anchor,
        NVector2 facingXZ,
        MatchClubIdentity identity,
        QuickMatchTeamSetup? setup,
        float heightMeters,
        bool isCaptain,
        bool isHuman,
        string? customBadgeText = null,
        PlayerAppearanceProfile? appearanceOverride = null,
        bool useSpecHeight = false)
    {
        MatchPlayerSpec? spec = ResolveSpec(setup, team, shirt);
        float resolvedHeight = useSpecHeight && spec?.Attributes is { HeightMeters: > 0.5f } specAttrs
            ? specAttrs.HeightMeters
            : heightMeters;
        PlayerAttributes attrs = spec?.Attributes ?? new PlayerAttributes
        {
            Strength01 = role is TacticalRole.CenterBack or TacticalRole.Goalkeeper ? 0.88f : 0.68f,
            AgilityTurnRate = role is TacticalRole.Winger or TacticalRole.FullBack ? 10.6f : 8.5f,
            HeightMeters = resolvedHeight
        };

        NVector2 normFacing = facingXZ.LengthSquared() > 1e-6f ? NVector2.Normalize(facingXZ) : new NVector2(0f, 1f);

        var state = new FootballerState
        {
            Id = id,
            Team = team,
            ShirtNumber = shirt,
            Role = role,
            Attributes = attrs,
            Tendencies = PlayerTendencyProfile.ForRole(role),
            Position = anchor,
            PreviousPosition = anchor,
            FacingXZ = normFacing
        };

        string surname = ResolveSurname(identity, team, id, shirt);
        int baseSeed = spec?.ExternalId
            ?? (setup?.PlayerExternalIds is not null && setup.PlayerExternalIds.TryGetValue(id, out int qmExt) ? qmExt : (id * 97 + shirt * 13));
        int visualSeed = baseSeed + _appearanceSeedOffset;
        int age = setup?.PlayerAges is not null && setup.PlayerAges.TryGetValue(id, out int qmAge)
            ? qmAge
            : 20 + ((visualSeed & 15) % 16);

        PlayerVisualDescriptor descriptor = PlayerVisualDescriptor.FromState(
            state,
            surname: surname,
            externalId: visualSeed,
            isCaptain: isCaptain,
            age: age,
            heightMeters: resolvedHeight,
            appearanceOverride: appearanceOverride);

        PlayerVisualRig rig = factory.Create(state, isHuman, style, descriptor);
        string badgeText = customBadgeText ??
            $"#{shirt} {PlayerPositionCodes.ForPlayer(state)} · {MathF.Round(resolvedHeight * 100f):0}cm";
        Color badgeColor = team == TeamId.Home
            ? new Color(0.56f, 0.84f, 1.00f)
            : new Color(1.00f, 0.62f, 0.58f);
        rig.SetPositionBadge(badgeText, badgeColor);
        rig.SetPositionBadgeVisible(_show3dBadges);
        _stageRoot.AddChild(rig);

        var solver = new PlayerDynamicsSolver(state.Id, role == TacticalRole.Goalkeeper, _dynamicsSettings);
        _actors.Add(new ShowcaseActor
        {
            State = state,
            Rig = rig,
            Solver = solver,
            AnchorPosition = anchor,
            BaseFacingXZ = normFacing,
            Descriptor = descriptor
        });
    }

    private MatchClubIdentity BuildCurrentClubIdentity(out QuickMatchTeamSetup? teamSetup)
    {
        teamSetup = QuickMatchWorld.BuildTeamSetup(_homeClubId, _awayClubId);
        QuickMatchSideSummary home = QuickMatchWorld.GetSideSummary(_homeClubId, isHome: true);
        QuickMatchSideSummary away = QuickMatchWorld.GetSideSummary(_awayClubId, isHome: false);

        return new MatchClubIdentity(
            HomeClubId: home.ClubId,
            HomeName: home.Name,
            HomeShortCode: home.ShortCode,
            HomePrimary: UiPalette.FromRgb(home.PrimaryColor),
            HomeSecondary: UiPalette.FromRgb(home.SecondaryColor),
            AwayClubId: away.ClubId,
            AwayName: away.Name,
            AwayShortCode: away.ShortCode,
            AwayPrimary: UiPalette.FromRgb(away.PrimaryColor),
            AwaySecondary: UiPalette.FromRgb(away.SecondaryColor),
            PlayerSurnames: teamSetup?.PlayerSurnames,
            ModeBadge: "MODEL SHOWCASE");
    }

    private static MatchPlayerSpec? ResolveSpec(QuickMatchTeamSetup? setup, TeamId team, int shirt)
    {
        IReadOnlyList<MatchPlayerSpec>? lineup = team == TeamId.Home ? setup?.HomeLineup : setup?.AwayLineup;
        if (lineup is null || shirt < 1 || shirt > lineup.Count) return null;
        return lineup[shirt - 1];
    }

    private static string ResolveSurname(MatchClubIdentity identity, TeamId team, int engineId, int shirt)
    {
        if (identity.PlayerSurnames is not null)
        {
            if (identity.PlayerSurnames.TryGetValue(engineId, out string? byId) && !string.IsNullOrWhiteSpace(byId))
                return byId;

            int mappedId = team == TeamId.Home ? shirt : 11 + shirt;
            if (identity.PlayerSurnames.TryGetValue(mappedId, out string? byShirt) && !string.IsNullOrWhiteSpace(byShirt))
                return byShirt;
        }

        string[] fallback = team == TeamId.Home ? FallbackHomeNames : FallbackAwayNames;
        return fallback[(Math.Max(1, shirt) - 1) % fallback.Length];
    }

    private void UpdateClubInspectorReadout(MatchClubIdentity identity, MatchKitAssignment kits)
    {
        _homeCrest.SetClub(identity.HomeClubId, identity.HomeName, identity.HomeShortCode,
            identity.HomePrimary, identity.HomeSecondary, displaySize: 40);
        if (identity.HomeClubId <= QuickMatchWorld.GenericClubId)
            _homeCrest.SetGeneric(isAway: false, displaySize: 40);

        _awayCrest.SetClub(identity.AwayClubId, identity.AwayName, identity.AwayShortCode,
            identity.AwayPrimary, identity.AwaySecondary, displaySize: 40);
        if (identity.AwayClubId <= QuickMatchWorld.GenericClubId)
            _awayCrest.SetGeneric(isAway: true, displaySize: 40);

        _homeNameLabel.Text = identity.HomeName.ToUpperInvariant();
        _awayNameLabel.Text = identity.AwayName.ToUpperInvariant();

        _homeKitMetaLabel.Text = $"{FormatPattern(kits.HomeOutfield.Pattern)}  ·  GK {DescribeHex(kits.HomeGoalkeeper.JerseyPrimary)}";
        string awayStripTag = kits.AwayOutfield.IsChangeStrip ? " [CHANGE STRIP]" : string.Empty;
        _awayKitMetaLabel.Text = $"{FormatPattern(kits.AwayOutfield.Pattern)}{awayStripTag}  ·  GK {DescribeHex(kits.AwayGoalkeeper.JerseyPrimary)}";

        float contrast = kits.HomeOutfield.JerseyPrimary.ContrastRatio(kits.AwayOutfield.JerseyPrimary);
        float perceptual = KitRgb.PerceptualDistance01(kits.HomeOutfield.JerseyPrimary, kits.AwayOutfield.JerseyPrimary);

        if (kits.AwayOutfield.IsChangeStrip)
        {
            _clashStatusLabel.Text = $"Kit clash detected → Away switched to Change/Third Strip (contrast {contrast:0.00}:1, dist {perceptual:0.00}).";
            _clashStatusLabel.AddThemeColorOverride("font_color", UiPalette.AccentGold);
        }
        else
        {
            _clashStatusLabel.Text = $"No kit clash — primary strips active (contrast {contrast:0.00}:1, dist {perceptual:0.00}).";
            _clashStatusLabel.AddThemeColorOverride("font_color", UiPalette.SemanticGood);
        }

        _inspectorPanel.SetAccentTints(identity.HomePrimary, identity.AwayPrimary, washStrength: 0.14f, topStripePx: 2f);
    }

    // -------------------------------------------------------------------------
    // Live PlayerDynamicsSolver Animation Loop
    // -------------------------------------------------------------------------

    private void ResetActorPoses()
    {
        for (int i = 0; i < _actors.Count; i++)
        {
            ShowcaseActor actor = _actors[i];
            actor.State.Position = actor.AnchorPosition;
            actor.State.PreviousPosition = actor.AnchorPosition;
            actor.State.Velocity = NVector3.Zero;
            actor.State.FacingXZ = actor.BaseFacingXZ;
            actor.State.IsDiving = false;
            actor.State.IsJumping = false;
            actor.State.LastCommand = FootballerCommand.Idle;

            var input = new PlayerDynamicsInput
            {
                Player = actor.State,
                VisualPosition = actor.AnchorPosition,
                BallPosition = new NVector3(_ballNode.Position.X, _ballNode.Position.Y, _ballNode.Position.Z),
                Phase = MatchPhase.FirstHalf
            };
            actor.Solver.Step(in input, 0f);
            actor.Rig.ApplyPose(actor.Solver.Pose);
        }
    }

    private void StepShowcaseActors(float dt)
    {
        _syntheticTick++;

        bool fireKick = _poseMode == PoseMode.KickLoop && _actionLoopTimer >= 1.35f;
        bool diveWindow = _poseMode == PoseMode.KeeperDive && (_actionLoopTimer % 2.2f) < 0.65f;
        bool triggerDiveEvent = _poseMode == PoseMode.KeeperDive && _actionLoopTimer >= 2.2f;

        if (fireKick) _actionLoopTimer = 0f;
        if (triggerDiveEvent) _actionLoopTimer %= 2.2f;

        NVector3 ballPos = new(_ballNode.Position.X, _ballNode.Position.Y, _ballNode.Position.Z);

        for (int i = 0; i < _actors.Count; i++)
        {
            ShowcaseActor actor = _actors[i];
            FootballerState p = actor.State;
            bool isGk = p.Role == TacticalRole.Goalkeeper;

            p.Position = actor.AnchorPosition;
            p.PreviousPosition = actor.AnchorPosition;
            p.FacingXZ = actor.BaseFacingXZ;
            p.IsDiving = false;
            p.IsJumping = false;
            p.Velocity = NVector3.Zero;
            p.LastCommand = FootballerCommand.Idle;

            GoalkeeperState gkState = GoalkeeperState.Positioning;

            switch (_poseMode)
            {
                case PoseMode.Idle:
                    p.Velocity = NVector3.Zero;
                    break;

                case PoseMode.Jog:
                    p.Velocity = new NVector3(actor.BaseFacingXZ.X * 3.8f, 0f, actor.BaseFacingXZ.Y * 3.8f);
                    break;

                case PoseMode.Sprint:
                    p.Velocity = new NVector3(actor.BaseFacingXZ.X * 7.8f, 0f, actor.BaseFacingXZ.Y * 7.8f);
                    break;

                case PoseMode.ShieldCrouch:
                    p.LastCommand = FootballerCommand.Idle with { ShieldBall = true };
                    break;

                case PoseMode.KickLoop:
                    p.Velocity = new NVector3(actor.BaseFacingXZ.X * 2.2f, 0f, actor.BaseFacingXZ.Y * 2.2f);
                    if (fireKick)
                    {
                        var kickEvt = new BallContactEvent(_syntheticTick, BallContactKind.Kick, p.Id, p.Team, ballPos)
                        {
                            Intent = KickIntentType.Shot
                        };
                        actor.Solver.NotifyContact(in kickEvt);
                    }
                    break;

                case PoseMode.KeeperDive:
                    if (isGk)
                    {
                        NVector2 rightXZ = new(-actor.BaseFacingXZ.Y, actor.BaseFacingXZ.X);
                        float sideSign = (p.Team == TeamId.Home) ? 1f : -1f;
                        p.IsDiving = diveWindow;
                        gkState = diveWindow ? GoalkeeperState.Saving : GoalkeeperState.Positioning;
                        p.LastCommand = FootballerCommand.Idle with
                        {
                            RequestKeeperDive = diveWindow,
                            KeeperDiveDirection = new NVector3(rightXZ.X * 1.9f * sideSign, 1.35f, rightXZ.Y * 1.9f * sideSign)
                        };
                        if (diveWindow)
                        {
                            p.Velocity = new NVector3(rightXZ.X * 5.2f * sideSign, 0f, rightXZ.Y * 5.2f * sideSign);
                        }
                        if (triggerDiveEvent)
                        {
                            actor.Solver.NotifyKeeperEvent(KeeperVisualEvent.ReflexParry);
                        }
                    }
                    break;
            }

            var input = new PlayerDynamicsInput
            {
                Player = p,
                VisualPosition = actor.AnchorPosition,
                BallPosition = ballPos,
                GoalkeeperState = gkState,
                Phase = MatchPhase.FirstHalf
            };

            actor.Solver.Step(in input, dt);
            actor.Rig.ApplyPose(actor.Solver.Pose);
        }
    }

    // -------------------------------------------------------------------------
    // Camera Controls
    // -------------------------------------------------------------------------

    private void HandleKeyboardCameraOrbit(float dt)
    {
        if (_clubBrowserModal.IsOpen) return;

        float yawInput = 0f;
        if (Godot.Input.IsKeyPressed(Key.A) || Godot.Input.IsKeyPressed(Key.Left)) yawInput -= 1f;
        if (Godot.Input.IsKeyPressed(Key.D) || Godot.Input.IsKeyPressed(Key.Right)) yawInput += 1f;
        if (MathF.Abs(yawInput) > 0f) _cameraYawRad += yawInput * dt * 1.7f;

        float pitchInput = 0f;
        if (Godot.Input.IsKeyPressed(Key.W) || Godot.Input.IsKeyPressed(Key.Up)) pitchInput += 1f;
        if (Godot.Input.IsKeyPressed(Key.S) || Godot.Input.IsKeyPressed(Key.Down)) pitchInput -= 1f;
        if (MathF.Abs(pitchInput) > 0f)
            _cameraPitchRad = Math.Clamp(_cameraPitchRad + pitchInput * dt * 1.1f, 0.04f, 1.32f);

        float zoomInput = 0f;
        if (Godot.Input.IsKeyPressed(Key.Q)) zoomInput -= 1f;
        if (Godot.Input.IsKeyPressed(Key.E)) zoomInput += 1f;
        if (MathF.Abs(zoomInput) > 0f)
            _cameraDistance = Math.Clamp(_cameraDistance * (1f + zoomInput * dt * 1.2f), 1.8f, 38f);
    }

    private void UpdateCameraTransform(float _)
    {
        // Offset target slightly to the left when inspector panel is open so players stay centered in the open viewport.
        float targetX = _uiVisible ? -0.35f : 0f;
        _cameraTarget = new Vector3(targetX, 0.98f, 0f);

        float horiz = _cameraDistance * MathF.Cos(_cameraPitchRad);
        float y = _cameraTarget.Y + _cameraDistance * MathF.Sin(_cameraPitchRad);
        float x = _cameraTarget.X + horiz * MathF.Sin(_cameraYawRad);
        float z = _cameraTarget.Z + horiz * MathF.Cos(_cameraYawRad);

        _camera.Position = new Vector3(x, MathF.Max(0.35f, y), z);
        _camera.LookAt(_cameraTarget, Vector3.Up);

        if (_cameraStatusLabel is not null)
        {
            float degYaw = Mathf.RadToDeg(_cameraYawRad) % 360f;
            if (degYaw < 0f) degYaw += 360f;
            _cameraStatusLabel.Text =
                $"Dist {_cameraDistance:0.0} m  ·  Yaw {degYaw:0}°  ·  Pitch {Mathf.RadToDeg(_cameraPitchRad):0}°\n" +
                "Drag: Orbit · Scroll: Zoom · Space: Spin · Tab: UI";
        }
    }

    private void ApplyCameraPreset(float yawRad, float pitchRad, float distance)
    {
        _autoOrbit = false;
        _autoSpinButton.Text = "Spin: OFF";
        _cameraYawRad = yawRad;
        _cameraPitchRad = pitchRad;
        _cameraDistance = distance;
    }

    private void ToggleAutoSpin()
    {
        _autoOrbit = !_autoOrbit;
        _autoSpinButton.Text = _autoOrbit ? "Spin: ON" : "Spin: OFF";
    }

    private void SetUiVisible(bool visible)
    {
        _uiVisible = visible;
        _hudRoot.Visible = visible;
        _hiddenHintBanner.Visible = !visible;
    }

    private static float DefaultDistanceForLineup(LineupMode mode) => mode switch
    {
        LineupMode.HeroPair => 3.4f,
        LineupMode.FrontAndBack => 5.0f,
        LineupMode.HeightScale => 6.0f,
        LineupMode.FullHomeXi => 10.5f,
        LineupMode.AppearanceSweep => 6.8f,
        _ => 6.2f
    };

    private static PlayerVisualStyle ResolveStyle(RigStyleMode mode) => mode switch
    {
        RigStyleMode.WithBoots => PlayerVisualStyle.WithBoots,
        RigStyleMode.NoLegs => PlayerVisualStyle.NoLegs,
        RigStyleMode.StrictFourPiece => PlayerVisualStyle.StrictFourPiece,
        _ => PlayerVisualStyle.Recommended
    };

    // -------------------------------------------------------------------------
    // Small UI Helpers
    // -------------------------------------------------------------------------

    private static Label MakeSectionHeader(string text)
    {
        var label = new Label { Text = text };
        label.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        label.AddThemeFontSizeOverride("font_size", 11);
        label.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        return label;
    }

    private static Control MakeDivider() => new ColorRect
    {
        Color = UiPalette.BorderSubtle,
        CustomMinimumSize = new Vector2(0f, 1f),
        SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
        MouseFilter = Control.MouseFilterEnum.Ignore
    };

    private static Button MakeCompactButton(string text, Action onPressed, bool highlight = false)
    {
        var btn = new Button
        {
            Text = text,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(0f, 32f),
            FocusMode = Control.FocusModeEnum.All
        };
        if (highlight) UiTheme.ApplyPrimaryButton(btn);
        else UiTheme.ApplySecondaryButton(btn);
        btn.AddThemeFontSizeOverride("font_size", 12);
        btn.Pressed += onPressed;
        return btn;
    }

    private static string FormatPattern(KitPattern pattern) => pattern switch
    {
        KitPattern.VerticalStripes3 => "3 Stripes",
        KitPattern.VerticalStripes5 => "5 Stripes",
        KitPattern.HorizontalHoops => "Hoops",
        KitPattern.VerticalHalves => "Halves",
        KitPattern.DiagonalSash => "Diagonal Sash",
        KitPattern.ChestBand => "Chest Band",
        KitPattern.YokeAndSleeves => "Yoke & Sleeves",
        _ => "Solid"
    };

    private static string DescribeHex(KitRgb c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";
}
