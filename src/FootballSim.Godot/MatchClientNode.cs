using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.GodotClient.Ui;
using FootballSim.GodotClient.Visuals;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Presentation;
using FootballSim.Rules;
using FootballSim.Scenarios;
using FootballSim.World.Bridge;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.Simulation;

namespace FootballSim.GodotClient;

public partial class MatchClientNode : Node3D
{
    /// <summary>
    /// Developer escape hatch for the old text debug dump. It is off by default and the HUD overhaul
    /// deliberately hides it: the supported debug path is <see cref="MatchDebugView"/> behind the Match
    /// Setup "Debug mode" option (or F5 in a match). The text methods below are kept for now rather
    /// than deleted, as requested.
    /// </summary>
    [Export] public bool ShowDebugOverlay { get; set; } = false;

    /// <summary>
    /// A2.6: labelled belief/pressure readout next to the player line. Text only — the rendereds
    /// heat map needs a human at the machine and belongs to A9.4.
    /// </summary>
    [Export] public bool ShowSpatialOverlay { get; set; } = true;

    /// <summary>Camera height; the inspector range matches <see cref="BroadcastCamera"/>'s clamp.</summary>
    [Export(PropertyHint.Range, "18,65,0.5")] public float CameraZoomHeight { get; set; } = 34.0f;

    /// <summary>
    /// Presentation-only dial for the articulated model dynamics. 1.0 is the tuned grounded-athletic default;
    /// higher exaggerates squash/stretch for readability from the broadcast camera, lower makes it subtler.
    /// It changes nothing in the simulation.
    /// </summary>
    [Export(PropertyHint.Range, "0,2.5,0.05")] public float MotionIntensity { get; set; } = 1.0f;

    private MatchSimulationEngine _engine = null!;
    private Node3D _ballNode = null!;
    /// <summary>Handle to the procedural pitch surface; drives the analytic ball contact shadow.</summary>
    private PitchSurfaceHandle _pitchSurface = null!;
    /// <summary>Owns every articulated player rig and its presentation-only pose solver.</summary>
    private PlayerVisualManager _visuals = null!;
    private Camera3D _camera = null!;
    private Label _legacyHudLabel = null!;
    private MatchHud _hud = null!;
    private PitchRadarControl _radar = null!;
    private OnPitchPlayerIndicatorOverlay _playerIndicators = null!;
    private MatchDebugView _debugView = null!;
    private SetPieceOverlayNode _setPieceOverlay = null!;
    private int _lastStoppageCutCount;
    private bool _preferSetPieceBroadcastCamera;
    private bool _prevCameraToggleHeld;
    private bool _prevSpectatorSkipHeld;
    private Vector3 _setPieceCameraLookTarget;
    private bool _debugMode;

    // Debug-only review controls (F1 slow / F2 pause / F3 fast). They change how many fixed ticks run per
    // rendered second — never what the simulation does — so the same tick sequence is replayed either way.
    private const float DebugTimeScaleStep = 0.25f;
    private const float MinDebugTimeScale = 0.25f;
    private const float MaxDebugTimeScale = 2f;
    private float _debugTimeScale = 1f;
    private bool _debugPaused;
    private readonly HumanControlReader _controls = new();
    private MeshInstance3D _humanAimArrow = null!;
    private int _inspectedPlayerId = 9;
    private int _lastActivePlayerId = -1;
    private int _lastFocusPlayerId = -1;
    private int? _humanPlayerId;
    private float _halfDurationSeconds = MatchSetupOptions.DefaultHalfDurationSeconds;
    private float _ballRadius = BallGeometry.DefaultRadius;

    // Interactive debug scenario state (null/inert for normal and career matches).
    private string? _scenarioKey;
    private int _scenarioVariant;
    private OneTwoDebugRecorder? _scenarioRecorder;
    private int _scenarioDeadBallTicks;
    private int _scenarioLastLoggedPassCount;
    private int _scenarioLastLoggedResolvedCount;
    private float _scenarioSaveFlashSeconds;
    private string _scenarioLogPath = string.Empty;

    // ---------------------------------------------------------------------------------------------
    // W7 career match state. All of it is null/inert for a quick match, which keeps that path identical.
    // ---------------------------------------------------------------------------------------------

    /// <summary>The career match being played, or null for a quick match.</summary>
    private WorldMatchSetup? _careerMatch;

    /// <summary>Optional world-club teams for a Quick Match, or null for a generic match or career match.</summary>
    private QuickMatchTeamSetup? _quickMatchTeams;

    /// <summary>The career that owns the match.</summary>
    private CareerSession? _careerSession;

    /// <summary>True once the engine reached full time and the result was committed to the career.</summary>
    private bool _careerCommitted;

    /// <summary>True once the Quick Match Full-Time broadcast report has been opened.</summary>
    private bool _quickMatchFullTimeShown;

    /// <summary>Stage U5 unified Pause Menu overlay (Quick Match &amp; Career Match).</summary>
    private MatchPauseOverlay _pauseOverlay = null!;

    /// <summary>Stage U5 unified Post-Match &amp; Career matchday modal overlay.</summary>
    private PostMatchOverlay _postMatchOverlay = null!;

    /// <summary>Resolved club identity &amp; mode badge shared with the Pause and Post-Match overlays.</summary>
    private MatchClubIdentity _clubIdentity = MatchClubIdentity.Generic();

    /// <summary>True while any blocking pause or post-match modal is open; simulation and input freeze cleanly.</summary>
    private bool IsMatchPaused =>
        (_pauseOverlay is not null && _pauseOverlay.IsOpen) ||
        (_postMatchOverlay is not null && _postMatchOverlay.IsOpen);

    /// <summary>True while "sim to full time" is fast-forwarding the engine tick-by-tick.</summary>
    private bool _careerFastForward;

    /// <summary>Full-screen loading/progress overlay shown while fast-forwarding a career match to full time.</summary>
    private Control? _simProgressOverlay;
    private ProgressBar? _simProgressBar;
    private Label? _simProgressPercentLabel;

    /// <summary>
    /// Brief presentation hold at 00:00 before tick 1 so the player sees the kickoff formation at the
    /// centre spot instead of loading into live play with the ball already kicked to their feet.
    /// </summary>
    private float _preKickoffHoldSeconds;
    private bool _skipFirstProcessDelta = true;

    /// <summary>Stage C5: AI substitution director driving both teams' benches during career matches.</summary>
    private MatchSubstitutionDirector? _substitutionDirector;

    /// <summary>Number of executed engine substitutions already synchronised to visual rigs.</summary>
    private int _lastSyncedSubstitutionCount;

    /// <summary>True once the career human player has been active on the pitch in this match.</summary>
    private bool _humanWasActiveOnPitch;

    /// <summary>Smooth live playback speed presets while watching from the touchline (bench or subbed off).</summary>
    private static readonly float[] TouchlineSpeeds = { 1f, 2f, 4f, 8f, 16f, 32f };

    /// <summary>Index into <see cref="TouchlineSpeeds"/> while watching from the touchline.</summary>
    private int _touchlineSpeedIndex;

    /// <summary>True after the human is subbed off and chooses to watch the remainder from the touchline.</summary>
    private bool _touchlineWatchingRemainder;

    /// <summary>Stage C5 compact HUD touchline speed bar shown while watching from the bench or after sub-off.</summary>
    private Control? _benchBanner;

    /// <summary>Speed preset buttons inside <see cref="_benchBanner"/> for active-state highlighting.</summary>
    private Button[]? _touchlineSpeedButtons;

    /// <summary>Status label inside <see cref="_benchBanner"/>.</summary>
    private Label? _touchlineStatusLabel;

    /// <summary>Shared mutable surname lookup updated dynamically when substitutes enter the pitch.</summary>
    private Dictionary<int, string>? _careerPlayerSurnames;
    private Dictionary<int, int>? _careerPlayerExternalIds;
    private Dictionary<int, int>? _careerPlayerAges;
    private int? _homeCaptainPlayerId;
    private int? _awayCaptainPlayerId;

    /// <summary>True once the substituted-off prompt has been shown (so "Watch Remainder" won't re-open it).</summary>
    private bool _subOffPromptShown;

    /// <summary>True while the human is watching the live match from the touchline (on bench or after sub-off).</summary>
    private bool IsTouchlineSpectating =>
        _careerMatch is not null &&
        !_careerCommitted &&
        !_careerFastForward &&
        !_engine.ActiveHumanPlayerId.HasValue &&
        ((_careerMatch.HumanStartsOnBench && !_humanWasActiveOnPitch) || _touchlineWatchingRemainder);

    /// <summary>The career player's condition before kick-off (for the post-match fatigue delta).</summary>
    private float _careerConditionBefore = 1f;

    /// <summary>The HUD canvas layer, so career overlays sit above the in-match HUD.</summary>
    private CanvasLayer _hudCanvas = null!;

    /// <summary>True once the career result has been committed (dev boot-check accessor).</summary>
    public bool CareerMatchCommittedForBootCheck => _careerCommitted;

    /// <summary>True when this scene is playing a career match (dev boot-check accessor).</summary>
    public bool IsCareerMatchForBootCheck => _careerMatch is not null;

    // Audit F22: bounded, diagnosed fixed-step clock instead of an unbounded raw accumulator.
    private readonly FixedStepClock _clock = new();
    private float _mouseAimActiveSeconds;

    public override void _Ready()
    {
        // Idempotent: a direct scene launch skips the menu, so the scene itself has to make sure the
        // persisted render settings (pitch detail tier) are loaded before the pitch is built.
        GameSettings.Load();
        UiInputRouter.EnsureUiActionsRegistered();

        // Dev-only scene smoke check (W7 gate): --boot-quick-match / --boot-career-match configure the scene
        // before it builds. With no such user argument this is a no-op.
        if (GameSession.ApplyDevBootArgs(out string devBootError))
        {
            if (devBootError.Length > 0)
            {
                GD.PrintErr($"MATCH_BOOT: dev boot setup failed {devBootError}");
                Callable.From(() => GetTree().Quit(1)).CallDeferred();
                return;
            }
        }

        _scenarioKey = GameSession.PendingScenarioKey;
        _scenarioVariant = GameSession.PendingScenarioVariant;
        _careerMatch = _scenarioKey is null ? GameSession.PendingCareerMatch : null;
        if (_scenarioKey is not null && DebugScenarios.Find(_scenarioKey) is { } scenarioDef)
        {
            _scenarioVariant = ((_scenarioVariant % scenarioDef.VariantCount) + scenarioDef.VariantCount) % scenarioDef.VariantCount;
            _engine = scenarioDef.CreateEngine(_scenarioVariant);
            _humanPlayerId = null;
            _halfDurationSeconds = _engine.Config.HalfDurationSeconds;
            _debugMode = true;
            _scenarioRecorder = new OneTwoDebugRecorder(_engine, _engine.Scenario?.Name ?? scenarioDef.Key);
            _scenarioLogPath = ResolveScenarioLogPath();
        }
        else if (_careerMatch is not null)
        {
            _careerSession = GameSession.ActiveCareer;
            if (_careerSession is null)
            {
                // A career match without its career is a broken handoff; fall back to the entry screen.
                GD.PushError("Career match started without an active career; returning to the career entry screen.");
                Callable.From(() => GetTree().ChangeSceneToFile(GameSession.CareerEntryScene)).CallDeferred();
                return;
            }

            _humanPlayerId = _careerMatch.HumanEnginePlayerId;
            _halfDurationSeconds = _careerMatch.Config.HalfDurationSeconds;
            _debugMode = false;
            _engine = WorldMatchBridge.CreateEngine(_careerMatch);
            _careerConditionBefore = _careerSession.HumanPlayer.Condition01;
            _humanWasActiveOnPitch = _engine.ActiveHumanPlayerId.HasValue;
            if (_careerMatch.HomeBenchPlayers.Count > 0 || _careerMatch.AwayBenchPlayers.Count > 0)
            {
                _substitutionDirector = new MatchSubstitutionDirector(_careerSession.World, _careerMatch);
            }
        }
        else
        {
            _scenarioKey = null;
            MatchSetupOptions setup = GameSession.PendingMatch;
            _quickMatchTeams = GameSession.PendingQuickMatchTeams;
            _humanPlayerId = setup.HumanPlayerId;
            _halfDurationSeconds = setup.HalfDurationSeconds;
            _debugMode = GameSettings.ShowDeveloperTools && setup.DebugMode;

            ulong matchSeed = setup.Seed ?? GenerateLiveMatchSeed();
            var config = new PreMatchConfig
            {
                Seed = matchSeed,
                PlayersPerTeam = 11,
                HalfDurationSeconds = setup.HalfDurationSeconds,
                DesignatedHumanPlayerId = setup.HumanPlayerId,
                HomeProfile = _quickMatchTeams?.HomeProfile ?? TeamTacticalProfile.PossessionControl,
                AwayProfile = _quickMatchTeams?.AwayProfile ?? TeamTacticalProfile.DirectCounterattack,
                HomeLineup = _quickMatchTeams?.HomeLineup,
                AwayLineup = _quickMatchTeams?.AwayLineup
            };

            _engine = new MatchSimulationEngine(config);
        }

        // Audit F22: never index the squad by player id — a short-handed or spectated match has fewer
        // players than the default striker's shirt number.
        _inspectedPlayerId = _scenarioKey is not null
            ? (_engine.Possession.ControllingPlayerId ?? _engine.Players[0].Id)
            : MatchPositions.ResolveInspectedPlayerId(_humanPlayerId, _engine.Players.Count);
        _ballRadius = _engine.BallRadius;

        BuildLightingAndPitchVisuals();
        BuildClubIdentity();
        BuildPlayerAndBallVisuals();
        BuildCameraAndHud();
        if (_scenarioKey is not null)
        {
            BroadcastCamera.SnapTo(
                _camera,
                new Vector3(_engine.Ball.Position.X * 0.72f, 0f, _engine.Ball.Position.Z * 0.60f),
                CameraZoomHeight);
        }
        else if (!GameSession.DevBootQuickMatch &&
                 !GameSession.DevBootCareerMatch &&
                 _engine.CurrentTick == 0 &&
                 _engine.Rules.ActiveRestart == RestartKind.Kickoff)
        {
            _preKickoffHoldSeconds = 1.25f;
            BroadcastCamera.SnapTo(_camera, Vector3.Zero, CameraZoomHeight);
        }
        UpdateDebugStatus();

        if (_careerMatch is not null && _careerMatch.HumanStartsOnBench && !_humanWasActiveOnPitch &&
            !GameSession.DevBootCareerMatch)
        {
            ShowTouchlineSpeedBar(waitingForSubIn: true);
        }

        if (GameSession.DevBootQuickMatch)
        {
            GD.Print("MATCH_BOOT: quick scene ready");
            SceneTree tree = GetTree();
            tree.CreateTimer(1.0).Timeout += () =>
            {
                GD.Print("MATCH_BOOT: quick scene done");
                tree.Quit();
            };
        }
        else if (_careerMatch is not null && GameSession.DevBootCareerMatch)
        {
            GD.Print(
                $"MATCH_BOOT: career scene ready clubs={_careerMatch.HomeClubName} v " +
                $"{_careerMatch.AwayClubName} humanEngineId={_careerMatch.HumanEnginePlayerId}");
        }
    }

    public override void _Process(double delta)
    {
        float frameDelta = (float)delta;

        _hud.AdvanceBroadcastWipe(frameDelta);
        _hud.AdvanceStatusToast(frameDelta);

        // Stage U5: any active pause or post-match modal freezes simulation and human input cleanly
        // while keeping HUD/Radar/FPS presentation live so Quick Settings apply immediately.
        if (IsMatchPaused)
        {
            UpdatePresentation(frameDelta);
            return;
        }

        // Discard the initial frame's scene-load delta hitch so tick 1 never fires during scene load.
        if (_skipFirstProcessDelta)
        {
            _skipFirstProcessDelta = false;
            SyncVisualTransforms(0f, 0f, 0f);
            UpdatePresentation(0f);
            return;
        }

        // Brief pre-kickoff hold at 00:00 so both teams visibly line up for kick-off before play begins.
        if (_preKickoffHoldSeconds > 0f && !_careerFastForward)
        {
            _preKickoffHoldSeconds = MathF.Max(0f, _preKickoffHoldSeconds - MathF.Min(frameDelta, 0.05f));
            SyncVisualTransforms(0f, frameDelta, 0f);
            UpdatePresentation(frameDelta);
            return;
        }

        // Fast-forwarding a career match to full time: keep the live pitch/HUD hidden behind the
        // loading progress overlay and only advance the simulation ticks + progress bar.
        if (_careerMatch is not null && _careerFastForward)
        {
            const int ticksPerFrame = 2_500;
            for (int i = 0; i < ticksPerFrame && _engine.Rules.Phase != MatchPhase.FullTime; i++)
            {
                _engine.StepTick();
                _substitutionDirector?.Evaluate(_engine);
            }

            UpdateSimProgressOverlay();

            if (!_careerCommitted && _engine.Rules.Phase == MatchPhase.FullTime)
            {
                CommitCareerMatch();
            }
            return;
        }

        if (Godot.Input.IsPhysicalKeyPressed(Key.Equal))
            CameraZoomHeight = Mathf.Clamp(CameraZoomHeight - 15f * frameDelta,
                BroadcastCamera.MinZoomHeight, BroadcastCamera.MaxZoomHeight);
        if (Godot.Input.IsPhysicalKeyPressed(Key.Minus))
            CameraZoomHeight = Mathf.Clamp(CameraZoomHeight + 15f * frameDelta,
                BroadcastCamera.MinZoomHeight, BroadcastCamera.MaxZoomHeight);

        bool camToggleHeld = Godot.Input.IsPhysicalKeyPressed(Key.B);
        if (camToggleHeld && !_prevCameraToggleHeld)
            _preferSetPieceBroadcastCamera = !_preferSetPieceBroadcastCamera;
        _prevCameraToggleHeld = camToggleHeld;

        // Cursor aiming (audit F16): active for a couple of seconds after the mouse is used, then
        // keyboard/stick aim takes over again, so an idle cursor cannot hijack movement aim.
        bool mouseInUse = MouseAim.HasRecentMotion() ||
                          Godot.Input.IsMouseButtonPressed(MouseButton.Left) ||
                          Godot.Input.IsMouseButtonPressed(MouseButton.Right);
        if (mouseInUse)
            _mouseAimActiveSeconds = 2.0f;
        else
            _mouseAimActiveSeconds = MathF.Max(0f, _mouseAimActiveSeconds - frameDelta);

        System.Numerics.Vector2? mouseAimPoint = _mouseAimActiveSeconds > 0f
            ? MouseAim.TryGetPitchPoint(_camera)
            : null;

        _controls.Read(_engine.LockedHumanController, frameDelta, mouseAimPoint, _engine.Rules.IsInteractiveSkipReady);

        // Allow spectator / AI-only matches to skip stoppages with Space / Enter / Gamepad A.
        bool isSpectating = _engine.LockedHumanController is null || _engine.LockedHumanController.IsSpectatorMode;
        if (isSpectating)
        {
            int padId = GamepadBindings.PrimaryDeviceId;
            bool spectatorSkipHeld = Godot.Input.IsPhysicalKeyPressed(Key.Space) ||
                                     Godot.Input.IsPhysicalKeyPressed(Key.Enter) ||
                                     (padId >= 0 && Godot.Input.IsJoyButtonPressed(padId, JoyButton.A));
            if (_engine.Rules.IsInteractiveSkipReady && spectatorSkipHeld && !_prevSpectatorSkipHeld)
                _engine.RequestSkipStoppage();
            _prevSpectatorSkipHeld = spectatorSkipHeld;
        }
        else
        {
            _prevSpectatorSkipHeld = false;
        }

        double timeScale = _engine.IsSpectatorFastForwardActive ? 4.0 : 1.0;
        if (IsTouchlineSpectating)
        {
            timeScale = Math.Max(timeScale, TouchlineSpeeds[_touchlineSpeedIndex]);
        }
        if (_debugMode)
        {
            // Debug review controls. Pause stops the live tick for inspection; slow/fast only change the
            // presentation cadence, so the simulated tick sequence is exactly the same at every speed.
            timeScale = _debugPaused ? 0.0 : timeScale * _debugTimeScale;
        }

        int steps;
        {
            steps = _clock.Advance(delta, (float)timeScale);
            int actualSteps = 0;
            bool waitingForHumanSubIn = _careerMatch is not null &&
                                        _careerMatch.HumanStartsOnBench &&
                                        !_humanWasActiveOnPitch;
            for (int i = 0; i < steps; i++)
            {
                _engine.StepTick();
                _substitutionDirector?.Evaluate(_engine);
                _scenarioRecorder?.AfterTick();
                actualSteps++;

                // Hand over control at 1x on the exact tick the human enters the pitch.
                if (waitingForHumanSubIn && _engine.ActiveHumanPlayerId.HasValue)
                {
                    _clock.Reset();
                    break;
                }
            }
            steps = actualSteps;
        }

        if (_engine.ExecutedSubstitutions.Count != _lastSyncedSubstitutionCount)
        {
            SyncSubstitutionsAndHumanLifecycle();
        }

        if (_scenarioRecorder is not null)
        {
            UpdateDebugScenarioLifecycle(steps, frameDelta);
        }

        // The pose solver advances on simulated time, not wall clock: paused frames pass zero, slow-mo a
        // fraction and 4x spectator fast-forward several fixed ticks, so the pose is always a function of
        // the ticks that actually ran.
        float simulatedDelta = steps * SimConstants.FixedDeltaTime;
        SyncVisualTransforms(_clock.Alpha, frameDelta, simulatedDelta);
        UpdatePresentation(frameDelta);

        if (_careerMatch is not null && !_careerCommitted && _engine.Rules.Phase == MatchPhase.FullTime)
        {
            CommitCareerMatch();
        }
        else if (_careerMatch is null &&
                 !_quickMatchFullTimeShown &&
                 _engine.Rules.Phase == MatchPhase.FullTime &&
                 !GameSession.DevBootQuickMatch &&
                 _scenarioRecorder is null)
        {
            ShowQuickMatchFullTime();
        }
    }

    public override void _UnhandledInput(InputEvent @event)
    {
        InputDeviceTracker.ProcessInput(@event);

        // Active Pause / Post-Match / Sim-Progress overlays consume their own inputs.
        if (IsMatchPaused || _careerFastForward)
        {
            return;
        }

        if (@event.IsActionPressed(UiInputRouter.ActionPause, allowEcho: false))
        {
            OpenPauseMenu();
            GetViewport().SetInputAsHandled();
            return;
        }

        if (@event is InputEventKey keyEvent && keyEvent.Pressed && !keyEvent.Echo)
        {
            if (IsTouchlineSpectating && HandleTouchlineSpeedKey(keyEvent.Keycode))
            {
                GetViewport().SetInputAsHandled();
                return;
            }

            // The Match Setup option persists; F5 and F4 are the in-match convenience switches, and while the
            // overlay is on F1/F2/F3/F6/F7/F8 drive the debug-only time and layer controls.
            if (HandleDebugShortcutKey(keyEvent.Keycode))
            {
                GetViewport().SetInputAsHandled();
                return;
            }
        }

        if (@event is InputEventJoypadButton joyEvent && joyEvent.Pressed && IsTouchlineSpectating)
        {
            if (joyEvent.ButtonIndex == JoyButton.LeftShoulder)
            {
                SetTouchlineSpeedIndex(_touchlineSpeedIndex - 1);
                GetViewport().SetInputAsHandled();
                return;
            }
            if (joyEvent.ButtonIndex == JoyButton.RightShoulder)
            {
                SetTouchlineSpeedIndex(_touchlineSpeedIndex + 1);
                GetViewport().SetInputAsHandled();
                return;
            }
        }

        if (@event is InputEventMouseButton mouseButton && mouseButton.Pressed)
        {
            if (mouseButton.ButtonIndex == MouseButton.WheelUp)
            {
                CameraZoomHeight = Mathf.Clamp(CameraZoomHeight - 2.5f,
                    BroadcastCamera.MinZoomHeight, BroadcastCamera.MaxZoomHeight);
            }
            else if (mouseButton.ButtonIndex == MouseButton.WheelDown)
            {
                CameraZoomHeight = Mathf.Clamp(CameraZoomHeight + 2.5f,
                    BroadcastCamera.MinZoomHeight, BroadcastCamera.MaxZoomHeight);
            }
            else if (mouseButton.ButtonIndex == MouseButton.Left && _debugMode)
            {
                if (_debugView.TrySelectPlayerAtScreenPoint(mouseButton.Position, _camera))
                {
                    UpdateDebugStatus();
                    GetViewport().SetInputAsHandled();
                }
            }
        }
    }

    /// <summary>
    /// Handles the debug-only shortcut keys. F5 toggles the on-pitch overlay and F4 switches the inspected
    /// team. While the overlay is on, F1/F2/F3 control simulation playback speed and F6/F7/F8 toggle debug
    /// layers (Decision Rays, Off-Ball Jobs, Territory Grid).
    /// </summary>
    private bool HandleDebugShortcutKey(Key keycode)
    {
        if (!GameSettings.ShowDeveloperTools && _scenarioKey is null)
            return false;

        if (keycode == Key.F5)
        {
            _debugMode = !_debugMode;
            _debugView.SetEnabled(_debugMode);
            _visuals.SetDebugBadgesVisible(_debugMode);
            if (!_debugMode)
            {
                _debugPaused = false;
                _debugTimeScale = 1f;
            }

            UpdateDebugStatus();
            return true;
        }

        if (!_debugMode) return false;

        switch (keycode)
        {
            case Key.F1:
                _debugPaused = false;
                _debugTimeScale = Mathf.Max(MinDebugTimeScale, _debugTimeScale - DebugTimeScaleStep);
                break;
            case Key.F2:
                _debugPaused = !_debugPaused;
                break;
            case Key.F3:
                _debugPaused = false;
                _debugTimeScale = Mathf.Min(MaxDebugTimeScale, _debugTimeScale + DebugTimeScaleStep);
                break;
            case Key.F4:
                _debugView.ToggleWatchedTeam();
                break;
            case Key.F6:
                _debugView.ToggleDecisionRays();
                break;
            case Key.F7:
                _debugView.ToggleOffBallJobs();
                break;
            case Key.F8:
                _debugView.ToggleSpatialGrid();
                break;
            case Key.F9 when _scenarioKey is not null:
                ResetDebugScenario(_scenarioVariant);
                break;
            case Key.F10 when _scenarioKey is not null:
                ResetDebugScenario(_scenarioVariant + 1);
                break;
            case Key.F11 when _scenarioKey is not null:
                FlushScenarioReport();
                _scenarioSaveFlashSeconds = 2.0f;
                break;
            default:
                return false;
        }

        UpdateDebugStatus();
        return true;
    }

    /// <summary>
    /// Pushes the debug-only status bar to the top centre of the screen (speed/pause, watched team, and
    /// active layer toggles).
    /// </summary>
    private void UpdateDebugStatus()
    {
        if (!_debugMode)
        {
            _debugView.SetStatus(string.Empty);
            return;
        }

        string speed = _debugTimeScale.ToString("0.##");
        string timePart = _debugPaused
            ? $"PAUSED ({speed}×)"
            : $"{speed}×";
        string teamPart = $"TEAM: {(_debugView.WatchedTeam == TeamId.Home ? "HOME" : "AWAY")}";
        string raysPart = _debugView.ShowDecisionRays ? "F6:RAYS ON" : "F6:RAYS OFF";
        string jobsPart = _debugView.ShowOffBallJobs ? "F7:JOBS ON" : "F7:JOBS OFF";
        string gridPart = _debugView.ShowSpatialGrid ? "F8:GRID ON" : "F8:GRID OFF";
        if (_scenarioKey is not null && _scenarioRecorder is not null)
        {
            DebugScenarios.VariantInfo info = DebugScenarios.GetOneTwoVariantInfo(_scenarioVariant);
            string savedPart = _scenarioSaveFlashSeconds > 0f ? "  ·  LOG SAVED" : string.Empty;
            _debugView.SetStatus(
                $"{timePart}  ·  1-2 [{info.Index + 1}/{DebugScenarios.OneTwoVariants.Count} {info.Code}]  ·  " +
                $"PASS {_scenarioRecorder.CompletedPasses}/{_scenarioRecorder.TotalPasses} (EARLY {_scenarioRecorder.EarlyBallPasses})  ·  " +
                $"F9:RESET  ·  F10:VAR  ·  F11:LOG{savedPart}");
            return;
        }
        _debugView.SetStatus($"{timePart}  ·  {teamPart}  ·  SEED {_engine.Config.Seed}  ·  {raysPart}  ·  {jobsPart}  ·  {gridPart}");
    }

    private static ulong GenerateLiveMatchSeed()
    {
        ulong z = unchecked((ulong)Random.Shared.NextInt64())
                  ^ unchecked((ulong)System.Diagnostics.Stopwatch.GetTimestamp() * 0x9E3779B97F4A7C15UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return z == 0UL ? 0x9E3779B97F4A7C15UL : z;
    }

    public override void _ExitTree()
    {
        FlushScenarioReport();
        UiFocusManager.Reset();
    }

    private void UpdateDebugScenarioLifecycle(int steps, float frameDelta)
    {
        if (_scenarioRecorder is null) return;

        bool statusDirty = false;
        if (_scenarioSaveFlashSeconds > 0f)
        {
            _scenarioSaveFlashSeconds = MathF.Max(0f, _scenarioSaveFlashSeconds - frameDelta);
            if (_scenarioSaveFlashSeconds <= 0f) statusDirty = true;
        }

        int total = _scenarioRecorder.TotalPasses;
        int resolved = 0;
        for (int i = 0; i < total; i++)
            if (_scenarioRecorder.Passes[i].Resolved) resolved++;

        if (total != _scenarioLastLoggedPassCount || resolved != _scenarioLastLoggedResolvedCount)
        {
            _scenarioLastLoggedPassCount = total;
            _scenarioLastLoggedResolvedCount = resolved;
            FlushScenarioReport();
            statusDirty = true;
        }

        if (_engine.Rules.IsPlaySuspended)
        {
            _scenarioDeadBallTicks += steps;
            if (_scenarioDeadBallTicks >= 90)
            {
                ResetDebugScenario(_scenarioVariant);
                return;
            }
        }
        else
        {
            _scenarioDeadBallTicks = 0;
        }

        if (statusDirty) UpdateDebugStatus();
    }

    private void ResetDebugScenario(int nextVariant)
    {
        if (_scenarioKey is null || DebugScenarios.Find(_scenarioKey) is not { } scenarioDef) return;

        FlushScenarioReport();

        _scenarioVariant = ((nextVariant % scenarioDef.VariantCount) + scenarioDef.VariantCount) % scenarioDef.VariantCount;
        GameSession.PendingScenarioVariant = _scenarioVariant;
        _engine = scenarioDef.CreateEngine(_scenarioVariant);
        _scenarioRecorder = new OneTwoDebugRecorder(_engine, _engine.Scenario?.Name ?? scenarioDef.Key);
        _scenarioDeadBallTicks = 0;
        _scenarioLastLoggedPassCount = 0;
        _scenarioLastLoggedResolvedCount = 0;
        _inspectedPlayerId = _engine.Possession.ControllingPlayerId ?? _engine.Players[0].Id;

        _visuals.Clear();
        foreach (FootballerState p in _engine.Players)
            _visuals.Register(this, p, isHuman: false, BuildPlayerDescriptor(p));
        _visuals.SetDebugBadgesVisible(_debugMode);

        _debugView.Reset();
        BroadcastCamera.SnapTo(
            _camera,
            new Vector3(_engine.Ball.Position.X * 0.72f, 0f, _engine.Ball.Position.Z * 0.60f),
            CameraZoomHeight);
        UpdateDebugStatus();
    }

    private void FlushScenarioReport()
    {
        if (_scenarioRecorder is null || string.IsNullOrWhiteSpace(_scenarioLogPath)) return;
        try
        {
            _scenarioRecorder.WriteReportToFile(_scenarioLogPath);
        }
        catch (IOException exception)
        {
            GD.PushWarning($"Could not write one-two debug log to {_scenarioLogPath}: {exception.Message}");
        }
    }

    private static string ResolveScenarioLogPath()
    {
        string projectDir = ProjectSettings.GlobalizePath("res://");
        string repoCandidate = Path.GetFullPath(Path.Combine(projectDir, "..", "..", "artifacts", "advanced-ai", "one-two-debug.txt"));
        if (Directory.Exists(Path.GetFullPath(Path.Combine(projectDir, "..", "..", "src"))))
            return repoCandidate;
        return Path.Combine(OS.GetUserDataDir(), "one-two-debug.txt");
    }

    private void SyncVisualTransforms(float alpha, float deltaSeconds, float simulatedDelta)
    {
        var bPos = System.Numerics.Vector3.Lerp(_engine.Ball.PreviousPosition, _engine.Ball.Position, alpha);
        _ballNode.Position = new Vector3(bPos.X, bPos.Y, bPos.Z);
        // Ball contact shadow is analytic and lives in the pitch shader (one grounding pass, no extra
        // draw call, no floating disc): the ball's height above y = 0 drives size and opacity.
        _pitchSurface.SetBallShadow(new Vector3(bPos.X, bPos.Y, bPos.Z), _ballRadius);

        // Players: the manager reads the authoritative state, steps every presentation spring on the
        // simulated clock and applies the articulated pose. It never writes simulation state.
        _visuals.Settings.MotionIntensity = MotionIntensity;
        _visuals.UpdateMatch(_engine, alpha, simulatedDelta);

        // Aim arrow follows the resolved aim direction from the human controller (hidden when
        // SetPieceOverlayNode renders dedicated set-piece reticles).
        HumanInputController? humanController = _engine.LockedHumanController;
        bool usingSetPieceOverlay = humanController is { IsSpectatorMode: false, IsInSetPieceControlMode: true }
            && _engine.Rules.SubPhase == StoppageSubPhase.Ready;
        if (!usingSetPieceOverlay && humanController is { IsSpectatorMode: false } && _humanPlayerId.HasValue)
        {
            FootballerState? humanPlayer = _engine.Players.FirstOrDefault(p => p.Id == humanController.LockedPlayerId);
            if (humanPlayer is not null)
            {
                System.Numerics.Vector2 aim = humanController.LastResolvedAimDirectionXZ;
                _humanAimArrow.Visible = humanPlayer.IsActiveOnPitch;
                _humanAimArrow.Position = new Vector3(
                    humanPlayer.Position.X + aim.X * 0.85f,
                    0.04f,
                    humanPlayer.Position.Z + aim.Y * 0.85f);
                _humanAimArrow.Rotation = new Vector3(0f, MathF.Atan2(-aim.Y, aim.X), 0f);
            }
        }
        else
        {
            _humanAimArrow.Visible = false;
        }

        _setPieceOverlay.Refresh(_engine, humanController);
        UpdateCamera(bPos, humanController, deltaSeconds);
    }

    private void UpdateCamera(
        System.Numerics.Vector3 interpolatedBallPos,
        HumanInputController? humanController,
        float deltaSeconds)
    {
        MatchRulesEngine rules = _engine.Rules;
        bool useBehindTaker = humanController is { IsSpectatorMode: false, IsInSetPieceControlMode: true }
            && !_preferSetPieceBroadcastCamera
            && rules.SubPhase is StoppageSubPhase.Ready or StoppageSubPhase.RunUp
            && rules.ActiveRestart is RestartKind.CornerKick or RestartKind.FreeKick
                or RestartKind.IndirectFreeKick or RestartKind.PenaltyKick;

        // Skip / timeout cut: trigger a crisp 0.20 s broadcast wipe and snap camera cleanly.
        if (rules.StoppageTransitionCutCount != _lastStoppageCutCount)
        {
            _lastStoppageCutCount = rules.StoppageTransitionCutCount;
            _hud.TriggerBroadcastWipe(0.20f);
            if (useBehindTaker && humanController is not null)
            {
                System.Numerics.Vector2 snapAim = humanController.IsSetPieceAimInitialized
                    ? humanController.SetPieceAimDirectionXZ
                    : rules.TakerSetupFacingXZ;
                BroadcastCamera.SnapToSetPieceBehindTaker(
                    _camera,
                    rules.RestartSpot,
                    snapAim,
                    rules.ActiveRestart,
                    out _setPieceCameraLookTarget);
            }
            else
            {
                BroadcastCamera.SnapTo(
                    _camera,
                    new Vector3(interpolatedBallPos.X * 0.72f, 0f, interpolatedBallPos.Z * 0.60f),
                    CameraZoomHeight);
                _setPieceCameraLookTarget = new Vector3(interpolatedBallPos.X, 0.5f, interpolatedBallPos.Z);
            }
            return;
        }

        // Goal scored aftermath: gently zoom/frame the scorer while celebrating.
        if (rules.Phase == MatchPhase.GoalScored && rules.SubPhase == StoppageSubPhase.Aftermath)
        {
            System.Numerics.Vector3 focusPos = interpolatedBallPos;
            if (rules.LastGoalScorerId.HasValue)
            {
                FootballerState? scorer = FindPlayer(rules.LastGoalScorerId.Value);
                if (scorer is not null) focusPos = scorer.Position;
            }
            BroadcastCamera.FollowGoalAftermath(_camera, focusPos, CameraZoomHeight, deltaSeconds);
            _setPieceCameraLookTarget = new Vector3(focusPos.X, 0.8f, focusPos.Z);
            return;
        }

        // Human set-piece taker framing (corners, free kicks, penalties -> behind-taker; throw-in/kickoff -> zoomed broadcast).
        if (useBehindTaker && humanController is not null)
        {
            BroadcastCamera.FollowSetPieceBehindTaker(
                _camera,
                rules.RestartSpot,
                humanController.SetPieceAimDirectionXZ,
                rules.ActiveRestart,
                deltaSeconds,
                ref _setPieceCameraLookTarget);
            return;
        }

        if (humanController is { IsSpectatorMode: false, IsInSetPieceControlMode: true }
            && rules.SubPhase is StoppageSubPhase.Ready or StoppageSubPhase.RunUp)
        {
            BroadcastCamera.FollowSetPieceBroadcast(_camera, rules.RestartSpot, CameraZoomHeight, deltaSeconds);
            _setPieceCameraLookTarget = new Vector3(rules.RestartSpot.X, 0.5f, rules.RestartSpot.Z);
            return;
        }

        BroadcastCamera.Follow(_camera, interpolatedBallPos, CameraZoomHeight, deltaSeconds);
        _setPieceCameraLookTarget = new Vector3(interpolatedBallPos.X, 0.5f, interpolatedBallPos.Z);
    }

    /// <summary>
    /// Pushes the frame's presentation state: the in-match HUD and — when debug mode is on — the
    /// on-pitch AI debug overlay. The old text dump is only refreshed through its developer export
    /// (off by default), and is hidden from the player otherwise.
    /// </summary>
    private void UpdatePresentation(float deltaSeconds)
    {
        FootballerState active = ResolveActivePlayer();
        FootballerState focus = ResolveFocusPlayer(active);
        _inspectedPlayerId = active.Id;

        HumanInputController? human = _engine.LockedHumanController;
        bool humanControlActive = human is { IsSpectatorMode: false };

        FootballerState? setPieceTaker = _engine.Rules.DesignatedSetPieceTakerId.HasValue
            ? FindPlayer(_engine.Rules.DesignatedSetPieceTakerId.Value)
            : null;
        FootballerState? goalScorer = _engine.Rules.LastGoalScorerId.HasValue
            ? FindPlayer(_engine.Rules.LastGoalScorerId.Value)
            : null;

        _hud.Refresh(
            _engine.Rules,
            active,
            focus,
            human,
            humanControlActive,
            IsBallCarrier(active),
            IsBallCarrier(focus),
            setPieceTaker,
            goalScorer,
            _halfDurationSeconds,
            _engine.Players);

        _radar.Refresh(_engine, humanControlActive ? human?.LockedPlayerId : null, deltaSeconds);

        FootballerState? humanPlayer = humanControlActive && human is not null
            ? FindPlayer(human.LockedPlayerId)
            : null;

        FootballerState? ballFocus = null;
        bool ballFocusHasControl = false;
        if (_engine.Possession.ControllingPlayerId is int carrierId &&
            FindPlayer(carrierId) is { IsActiveOnPitch: true } carrier)
        {
            ballFocus = carrier;
            ballFocusHasControl = true;
        }
        else if (_engine.Possession.IntendedReceiverId is int receiverId &&
                 FindPlayer(receiverId) is { IsActiveOnPitch: true } receiver)
        {
            ballFocus = receiver;
        }
        else
        {
            ballFocus = NearestPlayerAnyTeam(_engine.Ball.Position);
        }

        _playerIndicators.Refresh(
            _camera,
            _engine.Rules.Phase,
            humanPlayer,
            human,
            humanControlActive,
            ballFocus,
            ballFocusHasControl,
            _clock.Alpha);

        if (_debugMode)
            _debugView.Refresh(_engine, active, _visuals);

        if (ShowDebugOverlay)
        {
            _legacyHudLabel.Visible = true;
            UpdateHudText();
        }
        else
        {
            _legacyHudLabel.Visible = false;
        }
    }

    private FootballerState ResolveActivePlayer()
    {
        HumanInputController? human = _engine.LockedHumanController;
        if (human is { IsSpectatorMode: false })
        {
            FootballerState? locked = FindPlayer(human.LockedPlayerId);
            if (locked is { IsActiveOnPitch: true })
            {
                _lastActivePlayerId = locked.Id;
                return locked;
            }
        }

        // Freeze active-card polling during goal celebration aftermath: keep the scorer (or last active
        // player) locked on the HUD instead of flickering through nearby players after possession resets.
        if (_engine.Rules.Phase == MatchPhase.GoalScored)
        {
            if (_engine.Rules.LastGoalScorerId is int scorerId &&
                FindPlayer(scorerId) is { IsActiveOnPitch: true } scorer)
            {
                _lastActivePlayerId = scorer.Id;
                return scorer;
            }

            if (_lastActivePlayerId >= 0 &&
                FindPlayer(_lastActivePlayerId) is { IsActiveOnPitch: true } frozenActive)
            {
                return frozenActive;
            }
        }

        if (_engine.Possession.ControllingPlayerId is int carrierId &&
            FindPlayer(carrierId) is { IsActiveOnPitch: true } carrier)
        {
            _lastActivePlayerId = carrier.Id;
            return carrier;
        }

        if (_engine.Possession.State == BallControlState.InFlightPass &&
            _engine.Possession.IntendedReceiverId is int receiverId &&
            FindPlayer(receiverId) is { IsActiveOnPitch: true } receiver)
        {
            _lastActivePlayerId = receiver.Id;
            return receiver;
        }

        if (_engine.Rules.ActiveRestart != RestartKind.None &&
            _engine.Rules.DesignatedSetPieceTakerId is int takerId &&
            FindPlayer(takerId) is { IsActiveOnPitch: true } taker)
        {
            _lastActivePlayerId = taker.Id;
            return taker;
        }

        // Loose-ball stability: avoid snapping/flashing to Home #1 GK (Players[0]) when possession is
        // momentarily null. Switch only if a live contender is right on the loose ball; otherwise retain
        // the last valid active player (with POSSESSION cleared to ACTIVE).
        FootballerState? nearestContender = NearestPlayerAnyTeam(_engine.Ball.Position);
        if (nearestContender is not null)
        {
            float dx = nearestContender.Position.X - _engine.Ball.Position.X;
            float dz = nearestContender.Position.Z - _engine.Ball.Position.Z;
            if (dx * dx + dz * dz <= 4.5f * 4.5f)
            {
                _lastActivePlayerId = nearestContender.Id;
                return nearestContender;
            }
        }

        if (_lastActivePlayerId >= 0 &&
            FindPlayer(_lastActivePlayerId) is { IsActiveOnPitch: true } previousActive)
        {
            return previousActive;
        }

        FootballerState fallback = nearestContender
            ?? NearestOutfieldOrAnyPlayer(_engine.Ball.Position)
            ?? _engine.Players[0];
        _lastActivePlayerId = fallback.Id;
        return fallback;
    }

    /// <summary>
    /// The second card is the duel context: the ball carrier if that is somebody other than the active
    /// player, otherwise the nearest opponent. In a spectator match it is the nearest opponent to the
    /// ball carrier, which is what the viewer is watching anyway.
    /// </summary>
    private FootballerState ResolveFocusPlayer(FootballerState active)
    {
        if (_engine.Rules.Phase == MatchPhase.GoalScored &&
            _lastFocusPlayerId >= 0 &&
            _lastFocusPlayerId != active.Id &&
            FindPlayer(_lastFocusPlayerId) is { IsActiveOnPitch: true } frozenFocus)
        {
            return frozenFocus;
        }

        if (_engine.Possession.ControllingPlayerId is int carrierId && carrierId != active.Id &&
            FindPlayer(carrierId) is { IsActiveOnPitch: true } carrier)
        {
            _lastFocusPlayerId = carrier.Id;
            return carrier;
        }

        TeamId otherTeam = active.Team == TeamId.Home ? TeamId.Away : TeamId.Home;
        FootballerState focus = NearestPlayer(active.Position, otherTeam) ?? active;
        _lastFocusPlayerId = focus.Id;
        return focus;
    }

    private FootballerState? NearestOutfieldOrAnyPlayer(System.Numerics.Vector3 point)
    {
        FootballerState? bestOutfield = null;
        float bestOutfieldDistSq = float.MaxValue;
        FootballerState? bestAny = null;
        float bestAnyDistSq = float.MaxValue;
        IReadOnlyList<FootballerState> players = _engine.Players;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState player = players[i];
            if (!player.IsActiveOnPitch) continue;
            float dx = player.Position.X - point.X;
            float dz = player.Position.Z - point.Z;
            float distSq = dx * dx + dz * dz;
            if (distSq < bestAnyDistSq)
            {
                bestAnyDistSq = distSq;
                bestAny = player;
            }
            if (player.Role != TacticalRole.Goalkeeper && distSq < bestOutfieldDistSq)
            {
                bestOutfieldDistSq = distSq;
                bestOutfield = player;
            }
        }
        return bestOutfield ?? bestAny;
    }

    private FootballerState? FindPlayer(int playerId)
    {
        for (int index = 0; index < _engine.Players.Count; index++)
        {
            FootballerState player = _engine.Players[index];
            if (player.Id == playerId) return player;
        }
        return null;
    }

    private FootballerState? NearestPlayer(System.Numerics.Vector3 point, TeamId team)
    {
        FootballerState? best = null;
        float bestDistance = float.MaxValue;
        foreach (FootballerState player in _engine.Players)
        {
            if (!player.IsActiveOnPitch || player.Team != team) continue;
            float dx = player.Position.X - point.X;
            float dz = player.Position.Z - point.Z;
            float distance = dx * dx + dz * dz;
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            best = player;
        }
        return best;
    }

    private FootballerState? NearestPlayerAnyTeam(System.Numerics.Vector3 point)
    {
        FootballerState? best = null;
        float bestDistance = float.MaxValue;
        IReadOnlyList<FootballerState> players = _engine.Players;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState player = players[i];
            if (!player.IsActiveOnPitch) continue;
            float dx = player.Position.X - point.X;
            float dz = player.Position.Z - point.Z;
            float distance = dx * dx + dz * dz;
            if (distance >= bestDistance) continue;
            bestDistance = distance;
            best = player;
        }
        return best;
    }

    private bool IsBallCarrier(FootballerState player) =>
        _engine.Possession.ControllingPlayerId == player.Id;

    /// <summary>
    /// The player shown in the inspector, resolved by id. Audit F22: the HUD indexed
    /// <c>Players[id - 1]</c>, which silently inspected the wrong player whenever the squad was
    /// smaller than the id (5-a-side, a send-off) and threw when it was empty.
    /// </summary>
    private FootballerState InspectedPlayer =>
        _engine.Players.FirstOrDefault(p => p.Id == _inspectedPlayerId) ?? _engine.Players[0];

    private void UpdateHudText()
    {
        if (!ShowDebugOverlay)
        {
            _legacyHudLabel.Text = "";
            return;
        }

        var inspected = InspectedPlayer;
        var ctrl = _engine.GetController(inspected.Id);
        var human = _engine.LockedHumanController;
        string clockReadout = MatchDisplayClock.FormatClockWithRaw(
            _engine.Rules.MatchClockSeconds,
            _halfDurationSeconds,
            _engine.Rules.Period,
            _engine.Rules.Phase);

        int bars = human != null ? (int)MathF.Round(human.ChargedPower01 * 10f) : 0;
        string powerBar = new string('█', bars) + new string('░', 10 - bars);

        MatchPositionOption position = MatchPositions.Find(_humanPlayerId);
        string mode = _humanPlayerId.HasValue
            ? $"CONTROLLING {position.Label.ToUpperInvariant()} #{_humanPlayerId}"
            : "SPECTATOR — FULL AI SIMULATION";
        string half = $"{_halfDurationSeconds / 60f:F0} min halves";

        string activeMod = human is null ? "OFF"
            : human.TriggerModifierHeld ? "LB (LOB/CHIP)"
            : human.ChipShotHeld ? "CHIP"
            : human.FinesseModifierHeld ? "RB (FINESSE/DRIVEN)"
            : human.ShieldHeld ? "LT (SHIELD/TRIVELA)"
            : "OFF";
        string powerLine = human != null
            ? $"POWER BAR: [{powerBar}] {human.ChargedPower01 * 100f:F0}% | Modifier: {activeMod}"
            : "POWER BAR: — (spectator)";

        string status = _engine.Rules.Phase == MatchPhase.FullTime
            ? "   ·   FULL TIME — ESC for main menu"
            : string.Empty;

        // Audit F22: a capped catch-up frame is reported instead of being silently swallowed.
        string catchUp = _clock.IsCatchingUp
            ? $"   ·   CATCH-UP CAPPED (frames {_clock.CappedFrames}, dropped {_clock.DroppedSeconds * 1000d:F0} ms)"
            : string.Empty;

        _legacyHudLabel.Text =
            $"[{_engine.Rules.Phase}] {clockReadout} | HOME (Blue) {_engine.Rules.HomeScore} - {_engine.Rules.AwayScore} AWAY (Red) | {half}{status}{catchUp}\n" +
            $"{mode}   ·   {powerLine}\n" +
            // Generated from the live bindings (audit F16), so help can never drift from the keys.
            $"Controls: {HumanControlReader.DescribeControls()}\n" +
            $"Player #{inspected.Id} ({inspected.Team} {inspected.Role}): Stamina={inspected.Stamina01 * 100f:F0}% | {ctrl.GetDebugSummary()} | Exec={inspected.LastExecutionDiagnostic}\n" +
            // A4.6: why the inspected AI player chose what it chose — the four value terms, then the
            // candidates its action set refused and why.
            $"{DescribeDecisionTerms(inspected)}" +
            (ShowSpatialOverlay ? DescribeSpatialOverlay(inspected) : string.Empty);
    }

    /// <summary>
    /// A4.6: the term-by-term explanation of the inspected player's last decision, plus the refusals the
    /// action set recorded. Empty for a controller that does not expose candidates (keeper, human, script).
    /// </summary>
    private string DescribeDecisionTerms(FootballerState inspected)
    {
        if (_engine.GetController(inspected.Id) is not TacticalUtilityAiController ai) return string.Empty;

        UtilityCandidate selected = ai.LastSelected;
        var text = new System.Text.StringBuilder();
        text.Append("   chose ").Append(selected.Key.IsNone ? selected.ActionName : selected.Key.Describe());
        if (selected.Terms.IsPresent) text.Append("  [").Append(selected.Terms.Describe()).Append(']');

        int refusals = ai.RejectionCount;
        if (refusals > 0)
        {
            text.Append("   refused: ");
            for (int index = 0; index < refusals; index++)
            {
                CandidateRejection rejection = ai.GetRejection(index);
                if (index > 0) text.Append(", ");
                text.Append('#').Append(rejection.TargetPlayerId).Append(' ').Append(rejection.Reason);
            }
        }

        text.Append('\n');
        return text.ToString();
    }

    /// <summary>
    /// A2.6: the labelled spatial readout — belief age, known opponents, and the pressure/control split at
    /// the ball. It is text rather than a rendered heat map on purpose: a rendered overlay needs a human at
    /// the machine to review, which is A9.4's job. The numbers are the same ones the decisions use.
    /// </summary>
    private string DescribeSpatialOverlay(FootballerState inspected)
    {
        FootballerObservation? observation = _engine.GetLastObservation(inspected.Id);
        TeamBelief belief = _engine.TeamBeliefOf(inspected.Team);
        IFootballerController controller = _engine.GetController(inspected.Id);

        int totalOpponents = 0;
        foreach (FootballerState player in _engine.Players)
            if (player.Team != inspected.Team && player.IsActiveOnPitch && player.Role != TacticalRole.Goalkeeper)
                totalOpponents++;

        string beliefLine = $"\nBELIEF (team, not truth): {belief.Count}/{totalOpponents} opponents known" +
                            $" | oldest {belief.OldestAgeTicks} ticks" +
                            (observation is null ? string.Empty : $" | this look {observation.KnowledgeAgeTicks} ticks");

        // A7.1: what the inspected player's head is doing. The yaw is shown off the body facing because that
        // is what a scan is — a neutral state (yaw 0, attention None) is the pre-A7.1 fixed cone.
        string scanLine = observation is null
            ? "\nSCAN (player belief): no observation yet"
            : $"\nSCAN (player belief): head {observation.Scan.HeadYawDegrees:+0;-0;0}° off facing" +
              $" | attention {observation.Scan.Attention}" +
              (observation.Scan.Attention == ScanAttentionKind.None
                  ? " (neutral)"
                  : observation.Scan.IsScanning ? " (fixed)" : " (turning)");

        // A7.2: what this player hears from his own team. Only calls from his own board can appear here —
        // the delay is already applied by the time the observation is built.
        string callsLine = observation is null
            ? "\nCALLS (team, delayed): no observation yet"
            : $"\nCALLS (team, delayed): {observation.Calls.Describe()}" +
              $" | {_engine.Communication.Calls.VisibleCount(inspected.Team, _engine.CurrentTick)} live on the team board";

        // A7.3: the receiver's plan for the first touch, recorded on the controller's last decision. It
        // is shown as its own line because "which touch, facing where" is the decision A7.3 exists for
        // and the candidate table alone only shows its score.
        string receptionLine = controller is TacticalUtilityAiController aiController
            ? $"\nRECEPTION (first touch): {aiController.LastReceptionPlan.Describe()}"
            : "\nRECEPTION (first touch): not an AI player";

        // A3.1: the team context is several facts, so it is printed as several facts. Collapsing it
        // back to one label is exactly what the old TeamTacticalState did and what this replaced.
        TeamContext context = observation?.TacticalContext ?? _engine.Tactics.ContextFor(inspected.Team);
        string contextLine = $"\nCONTEXT: {context.Phase} | ball {context.Stability}" +
                             $" | claim {(context.ClaimedTeam?.ToString() ?? "none")}" +
                             $" | zone {context.Zone} | transition {context.Transition}" +
                             (context.Restart.IsArmed
                                 ? $" | RESTART {context.Restart.Kind} for {context.Restart.Team}"
                                 : string.Empty) +
                             (context.IsUnderEmergencyDefence ? " | EMERGENCY DEFENCE" : string.Empty);

        // A6.3: the line's shared depth band, with the terms that moved it. A team in possession (or one
        // with no line at all) has no band and says so rather than showing a stale depth.
        AI.DefensiveLineBand band = _engine.TeamJobs.LineBandOf(inspected.Team);
        string bandLine = band.IsValid
            ? $"\nLINE BAND: {band.ProjX:F1} m | range {band.MinProjX:F0}..{band.MaxProjX:F0}" +
              $" | field {band.FieldShiftMeters:+0.0;-0.0} | pressure {band.PasserPressure01:F2}" +
              $" | turnover {band.TurnoverShiftMeters:+0.0;-0.0}" +
              $" | run {(band.HasCredibleRunner ? $"#{band.DeepestRunnerId}" : "none")}" +
              $" | keeper reach {band.KeeperReachMeters:F0} m"
            : "\nLINE BAND: none (in possession or no line)";

        // A6.4: the team's answer to its own turnover, with the four inputs it was compared on. Read from the
        // same object the players' observations carry, so the readout cannot disagree with the decision.
        AI.TurnoverSituation turnover = _engine.TeamJobs.TurnoverOf(inspected.Team);
        string turnoverLine = $"\nTURNOVER: {turnover.Describe()}";

        if (controller is not TacticalUtilityAiController ai || !ai.PressureField.HasBuild)
            return contextLine + bandLine + turnoverLine + scanLine + callsLine + receptionLine + beliefLine;

        PressureCell cell = ai.PressureField.Read(
            new System.Numerics.Vector2(_engine.Ball.Position.X, _engine.Ball.Position.Z), out bool inside);
        string cellLine = inside
            ? $"\nPRESSURE @ball {cell.Pressure01:F2} | mine {cell.InfluenceShare:F2} / theirs {cell.OpponentInfluenceShare:F2} / unclaimed {cell.UnclaimedShare:F2}" +
              $" | arrivals {DescribeArrival(cell.MyArrivalSeconds)} vs {DescribeArrival(cell.OpponentArrivalSeconds)}"
            : "\nPRESSURE @ball — outside this player's local window";

        return contextLine + bandLine + turnoverLine + scanLine + callsLine + receptionLine + beliefLine + cellLine;
        static string DescribeArrival(float seconds) => seconds < 0f ? "out of reach" : $"{seconds:F2}s";
    }

    private void BuildLightingAndPitchVisuals()
    {
        // The Settings page's "Pitch detail" row resolves the surface tier; the tier also owns the
        // anti-aliasing choice (High = SMAA, Medium = FXAA, Low = off) per docs/football-grass.md §5.7.
        PitchQualitySettings quality = PitchQualitySettings.For(GameSettings.PitchDetail);
        _pitchSurface = PitchVisualBuilder.Build(this, _engine.Pitch, quality, -1f, 1f);
        GetViewport().ScreenSpaceAA = quality.ScreenSpaceAA;
    }

    private void BuildClubIdentity()
    {
        int homeClubId = QuickMatchWorld.GenericClubId;
        int awayClubId = QuickMatchWorld.GenericClubId;
        string homeName = "HOME";
        string awayName = "AWAY";
        string homeShortCode = "HOM";
        string awayShortCode = "AWY";
        Color homePrimary = UiPalette.GenericHomePrimary;
        Color homeSecondary = UiPalette.GenericHomeSecondary;
        Color awayPrimary = UiPalette.GenericAwayPrimary;
        Color awaySecondary = UiPalette.GenericAwaySecondary;
        IReadOnlyDictionary<int, string>? playerSurnames = null;

        if (_careerMatch is not null)
        {
            homeClubId = _careerMatch.HomeClubId.Value;
            awayClubId = _careerMatch.AwayClubId.Value;
            homeName = _careerMatch.HomeClubName;
            awayName = _careerMatch.AwayClubName;
            homeShortCode = _careerMatch.HomeShortCode;
            awayShortCode = _careerMatch.AwayShortCode;
            homePrimary = UiPalette.FromRgb(_careerMatch.HomePrimaryColor);
            homeSecondary = UiPalette.FromRgb(_careerMatch.HomeSecondaryColor);
            awayPrimary = UiPalette.FromRgb(_careerMatch.AwayPrimaryColor);
            awaySecondary = UiPalette.FromRgb(_careerMatch.AwaySecondaryColor);
            _careerPlayerSurnames = BuildCareerPlayerMetadata(out _careerPlayerExternalIds, out _careerPlayerAges, out _homeCaptainPlayerId, out _awayCaptainPlayerId);
            playerSurnames = _careerPlayerSurnames;
        }
        else if (_quickMatchTeams is { HasWorldClubs: true })
        {
            homeClubId = _quickMatchTeams.HomeClubId;
            awayClubId = _quickMatchTeams.AwayClubId;
            homeName = _quickMatchTeams.HomeName;
            awayName = _quickMatchTeams.AwayName;
            homeShortCode = _quickMatchTeams.HomeShortCode;
            awayShortCode = _quickMatchTeams.AwayShortCode;
            homePrimary = UiPalette.FromRgb(_quickMatchTeams.HomePrimaryColor);
            homeSecondary = UiPalette.FromRgb(_quickMatchTeams.HomeSecondaryColor);
            awayPrimary = UiPalette.FromRgb(_quickMatchTeams.AwayPrimaryColor);
            awaySecondary = UiPalette.FromRgb(_quickMatchTeams.AwaySecondaryColor);
            playerSurnames = _quickMatchTeams.PlayerSurnames;
            _homeCaptainPlayerId = _quickMatchTeams.HomeCaptainPlayerId;
            _awayCaptainPlayerId = _quickMatchTeams.AwayCaptainPlayerId;
        }

        string modeBadge = _careerMatch is not null
            ? (_careerMatch.IsTrialMatch ? "TRIAL MATCH" : "CAREER MATCH")
            : (_scenarioKey is not null ? "SCENARIO" : "QUICK MATCH");

        _clubIdentity = new MatchClubIdentity(
            homeClubId, homeName, homeShortCode, homePrimary, homeSecondary,
            awayClubId, awayName, awayShortCode, awayPrimary, awaySecondary,
            playerSurnames, modeBadge,
            GameSession.PendingHomeKitMode, GameSession.PendingAwayKitMode);
    }

    private PlayerVisualDescriptor BuildPlayerDescriptor(FootballerState player)
    {
        string? surname = null;
        if (_clubIdentity.PlayerSurnames is not null &&
            _clubIdentity.PlayerSurnames.TryGetValue(player.Id, out string? mapped))
        {
            surname = mapped;
        }

        int? externalId = null;
        if (_careerPlayerExternalIds is not null &&
            _careerPlayerExternalIds.TryGetValue(player.Id, out int careerExtId))
        {
            externalId = careerExtId;
        }
        else if (_careerMatch is not null)
        {
            if (player.Id >= 1 && player.Id <= _careerMatch.HomeShirtPlayers.Count)
                externalId = _careerMatch.HomeShirtPlayers[player.Id - 1].Value;
            else if (player.Id >= 12 && player.Id - 12 < _careerMatch.AwayShirtPlayers.Count)
                externalId = _careerMatch.AwayShirtPlayers[player.Id - 12].Value;
        }
        else if (_quickMatchTeams?.PlayerExternalIds is not null &&
                 _quickMatchTeams.PlayerExternalIds.TryGetValue(player.Id, out int qmExtId))
        {
            externalId = qmExtId;
        }

        int age = 24;
        if (_careerPlayerAges is not null &&
            _careerPlayerAges.TryGetValue(player.Id, out int careerAge))
        {
            age = careerAge;
        }
        else if (_quickMatchTeams?.PlayerAges is not null &&
                 _quickMatchTeams.PlayerAges.TryGetValue(player.Id, out int qmAge))
        {
            age = qmAge;
        }

        bool isCaptain = (_homeCaptainPlayerId.HasValue && player.Id == _homeCaptainPlayerId.Value) ||
                         (_awayCaptainPlayerId.HasValue && player.Id == _awayCaptainPlayerId.Value);

        return PlayerVisualDescriptor.FromState(player, surname, externalId, isCaptain: isCaptain, age: age);
    }

    private void BuildPlayerAndBallVisuals()
    {
        EnsureFallbackCaptains();

        // Phase P0 / Stage V1: every player is one articulated rig from the shared factory, wired with
        // resolved club kits, crest, shirt number, and surname; the solver owns all motion.
        _visuals = new PlayerVisualManager(
            new PlayerDynamicsSettings { MotionIntensity = MotionIntensity },
            _clubIdentity);
        foreach (var p in _engine.Players)
            _visuals.Register(this, p, _humanPlayerId.HasValue && p.Id == _humanPlayerId.Value, BuildPlayerDescriptor(p));

        // Audit F22: one dimension source. The rendered ball is exactly the physical ball, so its
        // apparent size, contact and reach match what the simulation resolves.
        _ballNode = new MeshInstance3D
        {
            Mesh = new SphereMesh
            {
                Radius = BallGeometry.SphereRadius(_ballRadius),
                Height = BallGeometry.Diameter(_ballRadius)
            },
            MaterialOverride = new StandardMaterial3D { AlbedoColor = Colors.White, Roughness = 0.3f }
        };
        AddChild(_ballNode);

        // Audit F16: the aim pointer shows the resolved aim direction (movement, or cursor when no
        // gamepad is connected), not the body facing. Draw it as an arrow in front of the human.
        _humanAimArrow = new MeshInstance3D
        {
            Mesh = new BoxMesh { Size = new Vector3(1.35f, 0.05f, 0.18f) },
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.0f, 0.95f, 1.0f),
                EmissionEnabled = true,
                Emission = new Color(0.0f, 0.85f, 1.0f),
                EmissionEnergyMultiplier = 1.5f
            }
        };
        AddChild(_humanAimArrow);
    }

    private void BuildCameraAndHud()
    {
        _camera = BroadcastCamera.Create(this, CameraZoomHeight);
        _setPieceOverlay = new SetPieceOverlayNode(this);
        _lastStoppageCutCount = _engine.Rules.StoppageTransitionCutCount;

        var canvas = new CanvasLayer();
        AddChild(canvas);
        _hudCanvas = canvas;

        int homeClubId = _clubIdentity.HomeClubId;
        int awayClubId = _clubIdentity.AwayClubId;
        string homeName = _clubIdentity.HomeName;
        string awayName = _clubIdentity.AwayName;
        string homeShortCode = _clubIdentity.HomeShortCode;
        string awayShortCode = _clubIdentity.AwayShortCode;
        Color homePrimary = _clubIdentity.HomePrimary;
        Color homeSecondary = _clubIdentity.HomeSecondary;
        Color awayPrimary = _clubIdentity.AwayPrimary;
        Color awaySecondary = _clubIdentity.AwaySecondary;
        IReadOnlyDictionary<int, string>? playerSurnames = _clubIdentity.PlayerSurnames;

        _playerIndicators = new OnPitchPlayerIndicatorOverlay();
        _playerIndicators.SetTeamColors(homePrimary, awayPrimary);
        _playerIndicators.SetPlayerSurnames(playerSurnames);
        canvas.AddChild(_playerIndicators);

        _radar = new PitchRadarControl();
        _radar.SetTeamColors(homePrimary, homeSecondary, awayPrimary, awaySecondary);
        canvas.AddChild(_radar);

        _hud = new MatchHud();
        _hud.SetClubIdentity(
            homeClubId, homeName, homeShortCode, homePrimary, homeSecondary,
            awayClubId, awayName, awayShortCode, awayPrimary, awaySecondary);
        _hud.SetPlayerSurnames(playerSurnames);
        canvas.AddChild(_hud);

        // Small always-on performance readout; the top-right corner is free of HUD elements.
        FpsCounter.Attach(canvas);

        // Stage U5 unified Pause Menu & Post-Match broadcast overlays sit above the live HUD.
        _pauseOverlay = new MatchPauseOverlay();
        canvas.AddChild(_pauseOverlay);

        _postMatchOverlay = new PostMatchOverlay();
        canvas.AddChild(_postMatchOverlay);

        // Kept (not deleted) for the developer export above; invisible in normal play and in debug mode.
        _legacyHudLabel = new Label
        {
            Position = new Vector2(16f, 16f),
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            CustomMinimumSize = new Vector2(1200f, 0f),
            Visible = false
        };
        canvas.AddChild(_legacyHudLabel);

        _debugView = new MatchDebugView();
        AddChild(_debugView);
        _debugView.SetEnabled(_debugMode);
        _visuals.SetDebugBadgesVisible(_debugMode);
    }

    private void EnsureFallbackCaptains()
    {
        if (!_homeCaptainPlayerId.HasValue)
            _homeCaptainPlayerId = PickFallbackCaptain(TeamId.Home);
        if (!_awayCaptainPlayerId.HasValue)
            _awayCaptainPlayerId = PickFallbackCaptain(TeamId.Away);
    }

    private int? PickFallbackCaptain(TeamId team)
    {
        FootballerState? best = null;
        foreach (var p in _engine.Players)
        {
            if (p.Team != team || p.Role == TacticalRole.Goalkeeper) continue;
            if (best is null || p.ShirtNumber < best.ShirtNumber)
                best = p;
        }
        return best?.Id;
    }

    private Dictionary<int, string>? BuildCareerPlayerMetadata(
        out Dictionary<int, int>? externalIds,
        out Dictionary<int, int>? ages,
        out int? homeCaptainId,
        out int? awayCaptainId)
    {
        externalIds = null;
        ages = null;
        homeCaptainId = null;
        awayCaptainId = null;
        if (_careerMatch is null || _careerSession is null) return null;

        var surnames = new Dictionary<int, string>(32);
        var extMap = new Dictionary<int, int>(32);
        var ageMap = new Dictionary<int, int>(32);
        homeCaptainId = PopulateCareerSideMetadata(
            _careerSession.World, _careerMatch.HomeShirtPlayers, baseEngineId: 1, surnames, extMap, ageMap);
        awayCaptainId = PopulateCareerSideMetadata(
            _careerSession.World, _careerMatch.AwayShirtPlayers, baseEngineId: 12, surnames, extMap, ageMap);

        externalIds = extMap.Count > 0 ? extMap : null;
        ages = ageMap.Count > 0 ? ageMap : null;
        return surnames.Count > 0 ? surnames : null;
    }

    private static int? PopulateCareerSideMetadata(
        FootballSim.World.World.WorldState world,
        IReadOnlyList<PlayerId> shirtPlayers,
        int baseEngineId,
        Dictionary<int, string> surnames,
        Dictionary<int, int> externalIds,
        Dictionary<int, int> ages)
    {
        var players = world.Players;
        int? captainId = null;
        int bestAge = -1;
        float bestOvr = -1f;
        int bestShirt = int.MaxValue;

        for (int i = 0; i < shirtPlayers.Count; i++)
        {
            int engineId = baseEngineId + i;
            PlayerId worldId = shirtPlayers[i];
            externalIds[engineId] = worldId.Value;

            if (!players.TryGet(worldId, out var worldPlayer) || worldPlayer is null) continue;

            surnames[engineId] = worldPlayer.LastName.ToUpperInvariant();
            ages[engineId] = worldPlayer.Age;

            // Shirt 1 (index 0) is the goalkeeper; pick oldest outfield starter as captain.
            if (i == 0) continue;

            float ovr = worldPlayer.Attributes.MeanCurrent();
            int shirt = i + 1;
            if (worldPlayer.Age > bestAge ||
                (worldPlayer.Age == bestAge && ovr > bestOvr + 1e-4f) ||
                (worldPlayer.Age == bestAge && MathF.Abs(ovr - bestOvr) <= 1e-4f && shirt < bestShirt))
            {
                bestAge = worldPlayer.Age;
                bestOvr = ovr;
                bestShirt = shirt;
                captainId = engineId;
            }
        }

        return captainId;
    }

    // ---------------------------------------------------------------------------------------------
    // W7 career matchday: commit, post-match summary, pause menu and the return to the hub.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Commits the finished career match to the career: the bridge turns the engine output into the living
    /// world's report, the session queues it, and the post-match summary is shown. The queued result is only
    /// applied to the world on <see cref="FinishCareerMatch"/>'s advance, exactly like a quick-simulated match.
    /// </summary>
    private void CommitCareerMatch()
    {
        if (_careerMatch is null || _careerSession is null || _careerCommitted) return;

        _careerFastForward = false;
        HideSimProgressOverlay();
        _touchlineSpeedIndex = 0;
        _touchlineWatchingRemainder = false;
        DismissBenchUi();
        DismissSubOffOverlay();
        HideCareerPause();
        SyncVisualTransforms(0f, 0f, 0f);
        UpdatePresentation(0f);

        try
        {
            if (_careerMatch.IsTrialMatch)
            {
                TrialVerdict verdict = _careerSession.CommitHumanTrialMatchEngine(_engine);
                _careerCommitted = true;
                GameSession.LastCareerMatchSummary = $"{verdict.Headline} — {verdict.Explanation}";
                ShowTrialPostMatch(verdict);
                return;
            }

            CareerMatchResult result = _careerSession.CommitHumanLiveMatchEngine(_engine, _careerMatch);
            _careerCommitted = true;
            GameSession.LastCareerMatchSummary = result.ToString();

            if (GameSession.DevBootCareerMatch)
            {
                // Dev smoke check: prove the commit applies to the career, then exit (no autosave, so no
                // developer career slots are touched).
                GD.Print(
                    $"MATCH_BOOT: career committed summary={GameSession.LastCareerMatchSummary} " +
                    $"minutes={result.HumanLine?.Minutes.ToString() ?? "-"} " +
                    $"rating={result.HumanLine?.Rating.ToString("0.0") ?? "-"}");
                try
                {
                    _careerSession.AdvanceToNextEventOrMatchday();
                    GD.Print(
                        $"MATCH_BOOT: career applied playerAppearances=" +
                        $"{_careerSession.HumanPlayer.CurrentSeason.Appearances} " +
                        $"canSave={_careerSession.CanSave}");
                }
                catch (InvalidOperationException exception)
                {
                    GD.PrintErr($"MATCH_BOOT: apply failed {exception.Message}");
                    GetTree().Quit(1);
                    return;
                }

                GD.Print("MATCH_BOOT: career done");
                GetTree().Quit();
                return;
            }

            ShowCareerPostMatch(result);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            GD.PushError($"Career match commit failed: {exception.Message}");
            _careerCommitted = true;
            ShowCareerError(exception.Message);
        }
    }

    /// <summary>Opens the unified Stage U5 Pause Menu for Quick Match or Career Match.</summary>
    private void OpenPauseMenu()
    {
        if (IsMatchPaused) return;

        bool isCareer = _careerMatch is not null;
        bool showSubOutOption = isCareer && _substitutionDirector is not null && _humanPlayerId.HasValue;
        bool canRequestSubOut = false;
        string? requestSubOutDisabledReason = null;
        if (showSubOutOption)
        {
            canRequestSubOut = _substitutionDirector!.CanRequestHumanSubOut(_engine, out requestSubOutDisabledReason);
        }

        _pauseOverlay.Open(new MatchPauseContext
        {
            Mode = isCareer ? PauseMode.CareerMatch : PauseMode.QuickMatch,
            Identity = _clubIdentity,
            Engine = _engine,
            HalfDurationSeconds = _halfDurationSeconds,
            HumanPlayerId = _humanPlayerId,
            GetCameraZoomHeight = () => CameraZoomHeight,
            SetCameraZoomHeight = zoom => CameraZoomHeight = Mathf.Clamp(
                zoom, BroadcastCamera.MinZoomHeight, BroadcastCamera.MaxZoomHeight),
            OnResume = () => { },
            OnRestartMatch = isCareer ? null : RestartQuickMatch,
            OnReturnToMainMenu = isCareer ? null : LeaveQuickMatchToMainMenu,
            OnSimToFullTime = isCareer ? SimCareerMatchToFullTime : null,
            OnReturnToCareerHub = isCareer ? ReturnToCareerHubEarly : null,
            OnRequestSubOut = showSubOutOption ? RequestHumanSubOut : null,
            CanRequestSubOut = canRequestSubOut,
            RequestSubOutDisabledReason = requestSubOutDisabledReason
        });
    }

    private void RequestHumanSubOut()
    {
        if (_substitutionDirector is null) return;
        if (_substitutionDirector.TryRequestHumanSubOut(_engine, out string statusMessage))
        {
            _hud.SubRequestedActive = true;
            _hud.ShowStatusToast(statusMessage, 4.5f);
        }
        else
        {
            _hud.ShowStatusToast(statusMessage, 3.0f);
        }
    }

    private void RestartQuickMatch()
    {
        FlushScenarioReport();
        GetTree().ChangeSceneToFile(GameSession.MatchScene);
    }

    private void LeaveQuickMatchToMainMenu()
    {
        FlushScenarioReport();
        GameSession.PendingScenarioKey = null;
        GetTree().ChangeSceneToFile(GameSession.MainMenuScene);
    }

    private void LeaveQuickMatchToSetup()
    {
        FlushScenarioReport();
        GameSession.PendingScenarioKey = null;
        GameSession.OpenMatchSetupOnMenuLoad = true;
        GetTree().ChangeSceneToFile(GameSession.MainMenuScene);
    }

    private void SimCareerMatchToFullTime()
    {
        _touchlineSpeedIndex = 0;
        _touchlineWatchingRemainder = false;
        DismissBenchUi();
        _postMatchOverlay.CloseSilent();
        _pauseOverlay.CloseSilent();
        _preKickoffHoldSeconds = 0f;
        _careerFastForward = true;
        ShowSimProgressOverlay();
        UpdateSimProgressOverlay();
    }

    private void ShowSimProgressOverlay()
    {
        HideSimProgressOverlay();

        var backdrop = new ColorRect
        {
            Color = UiPalette.BgCanvas,
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        backdrop.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);

        var center = new CenterContainer
        {
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        center.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        backdrop.AddChild(center);

        var card = new LiquidGlassPanel
        {
            CustomMinimumSize = new Vector2(460f, 0f)
        };
        card.SetPadding(28, 28, 24, 24);
        card.SetAccentTints(_clubIdentity.HomePrimary, _clubIdentity.AwayPrimary, washStrength: 0.14f, topStripePx: 3f);
        center.AddChild(card);

        var stack = new VBoxContainer();
        stack.AddThemeConstantOverride("separation", 12);
        card.AddContent(stack);

        var eyebrow = new Label
        {
            Text = $"{_clubIdentity.HomeName.ToUpperInvariant()}  VS  {_clubIdentity.AwayName.ToUpperInvariant()}",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        eyebrow.AddThemeFontOverride("font", UiTheme.BodySemiBold);
        eyebrow.AddThemeFontSizeOverride("font_size", 12);
        eyebrow.AddThemeColorOverride("font_color", UiPalette.TextSecondary);
        stack.AddChild(eyebrow);

        var heading = new Label
        {
            Text = "SIMULATING MATCH",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        UiTheme.ApplyDisplayFont(heading, 24);
        heading.AddThemeColorOverride("font_color", UiPalette.TextPrimary);
        stack.AddChild(heading);

        var bar = new ProgressBar
        {
            MinValue = 0.0,
            MaxValue = 100.0,
            Value = 0.0,
            ShowPercentage = false,
            CustomMinimumSize = new Vector2(0f, 12f),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        var trackStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.SurfacePressed,
            CornerRadiusTopLeft = 6,
            CornerRadiusTopRight = 6,
            CornerRadiusBottomLeft = 6,
            CornerRadiusBottomRight = 6
        };
        var fillStyle = new StyleBoxFlat
        {
            BgColor = UiPalette.AccentPrimary,
            CornerRadiusTopLeft = 6,
            CornerRadiusTopRight = 6,
            CornerRadiusBottomLeft = 6,
            CornerRadiusBottomRight = 6
        };
        bar.AddThemeStyleboxOverride("background", trackStyle);
        bar.AddThemeStyleboxOverride("fill", fillStyle);
        stack.AddChild(bar);

        var footer = new HBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        stack.AddChild(footer);

        var subLabel = new Label
        {
            Text = "Simulating to full time...",
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        subLabel.AddThemeFontOverride("font", UiTheme.BodyFont);
        subLabel.AddThemeFontSizeOverride("font_size", 12);
        subLabel.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        footer.AddChild(subLabel);

        var pctLabel = new Label
        {
            Text = "0%",
            HorizontalAlignment = HorizontalAlignment.Right
        };
        pctLabel.AddThemeFontOverride("font", UiTheme.BodyTabularFont);
        pctLabel.AddThemeFontSizeOverride("font_size", 13);
        pctLabel.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
        footer.AddChild(pctLabel);

        _simProgressOverlay = backdrop;
        _simProgressBar = bar;
        _simProgressPercentLabel = pctLabel;
        _hudCanvas.AddChild(backdrop);
    }

    private void UpdateSimProgressOverlay()
    {
        if (_simProgressBar is null || _simProgressPercentLabel is null) return;

        float totalSeconds = MathF.Max(1f, 2f * _halfDurationSeconds);
        float pct = _engine.Rules.Phase == MatchPhase.FullTime
            ? 100f
            : Math.Clamp((_engine.Rules.MatchClockSeconds / totalSeconds) * 100f, 0f, 99f);
        _simProgressBar.Value = pct;
        _simProgressPercentLabel.Text = $"{MathF.Round(pct):0}%";
    }

    private void HideSimProgressOverlay()
    {
        if (_simProgressOverlay is null) return;
        _simProgressOverlay.QueueFree();
        _simProgressOverlay = null;
        _simProgressBar = null;
        _simProgressPercentLabel = null;
    }

    /// <summary>Opens the Stage U5 Quick Match Full-Time broadcast report.</summary>
    private void ShowQuickMatchFullTime()
    {
        _quickMatchFullTimeShown = true;
        _pauseOverlay.CloseSilent();
        _hud.SuppressFullTimeBanner = true;

        _postMatchOverlay.OpenQuickMatchFullTime(
            _engine,
            _clubIdentity,
            _halfDurationSeconds,
            _humanPlayerId,
            onRematch: RestartQuickMatch,
            onMatchSetup: LeaveQuickMatchToSetup,
            onMainMenu: LeaveQuickMatchToMainMenu);
    }

    /// <summary>Shows the career post-match summary overlay.</summary>
    private void ShowCareerPostMatch(CareerMatchResult result)
    {
        _hud.SuppressFullTimeBanner = true;
        string reaction = result.HumanLine is { } line ? ManagerReaction(result, line) : string.Empty;
        _postMatchOverlay.OpenCareerPostMatch(
            result,
            _engine,
            _clubIdentity,
            _halfDurationSeconds,
            _careerConditionBefore,
            reaction,
            FinishCareerMatch);
    }

    /// <summary>Shows the Stage C3 post-trial scrimmage verdict overlay.</summary>
    private void ShowTrialPostMatch(TrialVerdict verdict)
    {
        _hud.SuppressFullTimeBanner = true;
        _postMatchOverlay.OpenTrialPostMatch(
            verdict,
            _engine,
            _clubIdentity,
            _halfDurationSeconds,
            FinishCareerMatch);
    }

    private static string ManagerReaction(CareerMatchResult result, PlayerMatchLine line)
    {
        string verdict = line.Rating >= 8.0f ? "outstanding"
            : line.Rating >= 7.0f ? "very good"
            : line.Rating >= 6.0f ? "solid"
            : line.Rating >= 5.0f ? "quiet"
            : "below par";
        string resultWord = result.HumanWon ? "the win" : result.HumanDrew ? "the draw" : "the defeat";
        return $"\"A {verdict} personal performance in {resultWord}.\"";
    }

    /// <summary>Shows a commit-failure overlay with a safe way back to the hub.</summary>
    private void ShowCareerError(string message)
    {
        _hud.SuppressFullTimeBanner = true;
        _postMatchOverlay.OpenCareerError(_clubIdentity, message, ReturnToCareerHubEarly);
    }

    private void HideCareerPause()
    {
        _pauseOverlay.CloseSilent();
    }

    // ---------------------------------------------------------------------------------------------
    // Stage C5: True in-match substitution visual sync, bench start & sub-off touchline flow.
    // ---------------------------------------------------------------------------------------------

    private void SyncSubstitutionsAndHumanLifecycle()
    {
        int prevCount = _lastSyncedSubstitutionCount;
        IReadOnlyList<MatchSubstitutionEvent> subs = _engine.ExecutedSubstitutions;
        if (_careerPlayerSurnames is not null)
        {
            for (int i = prevCount; i < subs.Count; i++)
            {
                RegisterSubstituteSurname(subs[i]);
            }
        }

        _lastSyncedSubstitutionCount = subs.Count;
        _visuals.SyncSubstitutions(this, _engine, BuildPlayerDescriptor);

        int? activeHuman = _engine.ActiveHumanPlayerId;
        _humanPlayerId = activeHuman;
        if (!activeHuman.HasValue || _engine.Rules.Phase == MatchPhase.FullTime)
        {
            _hud.SubRequestedActive = false;
        }

        // Case 1: Human started on the bench and just entered the pitch.
        if (activeHuman.HasValue && !_humanWasActiveOnPitch)
        {
            _humanWasActiveOnPitch = true;
            _touchlineSpeedIndex = 0;
            _touchlineWatchingRemainder = false;
            _inspectedPlayerId = activeHuman.Value;
            DismissBenchUi();
            return;
        }

        // Case 2: Human was active on the pitch and just got substituted off.
        if (!activeHuman.HasValue && _humanWasActiveOnPitch &&
            _careerMatch is not null &&
            !_subOffPromptShown &&
            !_careerFastForward &&
            _engine.Rules.Phase != MatchPhase.FullTime)
        {
            _subOffPromptShown = true;
            _touchlineSpeedIndex = 0;
            ShowSubstitutedOffOverlay();
        }
    }

    private void RegisterSubstituteSurname(MatchSubstitutionEvent ev)
    {
        if (ev.IncomingExternalId is int extId)
        {
            _careerPlayerExternalIds ??= new Dictionary<int, int>(8);
            _careerPlayerExternalIds[ev.IncomingPlayerId] = extId;

            if (_careerSession is not null &&
                _careerSession.World.Players.TryGet(new PlayerId(extId), out var worldPlayer) &&
                worldPlayer is not null)
            {
                _careerPlayerAges ??= new Dictionary<int, int>(8);
                _careerPlayerAges[ev.IncomingPlayerId] = worldPlayer.Age;

                if (_careerPlayerSurnames is not null && !string.IsNullOrWhiteSpace(worldPlayer.LastName))
                {
                    _careerPlayerSurnames[ev.IncomingPlayerId] = worldPlayer.LastName.ToUpperInvariant();
                    return;
                }
            }
        }

        if (_careerPlayerSurnames is null) return;

        if (!string.IsNullOrWhiteSpace(ev.IncomingName))
        {
            string trimmed = ev.IncomingName.Trim();
            int lastSpace = trimmed.LastIndexOf(' ');
            string surname = lastSpace >= 0 && lastSpace + 1 < trimmed.Length
                ? trimmed[(lastSpace + 1)..]
                : trimmed;
            _careerPlayerSurnames[ev.IncomingPlayerId] = surname.ToUpperInvariant();
        }
    }

    private bool HandleTouchlineSpeedKey(Key keycode)
    {
        switch (keycode)
        {
            case Key.Key1:
                SetTouchlineSpeedIndex(0);
                return true;
            case Key.Key2:
                SetTouchlineSpeedIndex(1);
                return true;
            case Key.Key3:
                SetTouchlineSpeedIndex(2);
                return true;
            case Key.Key4:
                SetTouchlineSpeedIndex(3);
                return true;
            case Key.Key5:
                SetTouchlineSpeedIndex(4);
                return true;
            case Key.Key6:
                SetTouchlineSpeedIndex(5);
                return true;
            case Key.Bracketleft:
            case Key.Comma:
                SetTouchlineSpeedIndex(_touchlineSpeedIndex - 1);
                return true;
            case Key.Bracketright:
            case Key.Period:
                SetTouchlineSpeedIndex(_touchlineSpeedIndex + 1);
                return true;
            case Key.F8:
                SetTouchlineSpeedIndex((_touchlineSpeedIndex + 1) % TouchlineSpeeds.Length);
                return true;
            default:
                return false;
        }
    }

    private void SetTouchlineSpeedIndex(int nextIndex)
    {
        _touchlineSpeedIndex = Math.Clamp(nextIndex, 0, TouchlineSpeeds.Length - 1);
        RefreshTouchlineSpeedBarStyles();
    }

    private void ShowTouchlineSpeedBar(bool waitingForSubIn)
    {
        DismissBenchUi();

        var panel = new PanelContainer();
        var style = new StyleBoxFlat
        {
            BgColor = UiPalette.WithAlpha(UiPalette.SurfaceSolid, 0.90f),
            BorderColor = UiPalette.BorderStrong,
            BorderWidthLeft = 1,
            BorderWidthTop = 2,
            BorderWidthRight = 1,
            BorderWidthBottom = 1,
            ContentMarginLeft = 14,
            ContentMarginRight = 14,
            ContentMarginTop = 6,
            ContentMarginBottom = 6
        };
        style.SetCornerRadiusAll(UiPalette.RadiusSm);
        panel.AddThemeStyleboxOverride("panel", style);
        panel.SetAnchorsPreset(Control.LayoutPreset.CenterTop);
        panel.GrowHorizontal = Control.GrowDirection.Both;
        panel.OffsetTop = 58f;
        panel.MouseFilter = Control.MouseFilterEnum.Pass;

        var row = new HBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
        row.AddThemeConstantOverride("separation", 8);
        panel.AddChild(row);

        _touchlineStatusLabel = new Label
        {
            Text = waitingForSubIn ? "ON BENCH" : "SUBSTITUTED OFF",
            VerticalAlignment = VerticalAlignment.Center
        };
        _touchlineStatusLabel.AddThemeFontOverride("font", UiTheme.DisplaySemiBold);
        _touchlineStatusLabel.AddThemeFontSizeOverride("font_size", 13);
        _touchlineStatusLabel.AddThemeColorOverride("font_color", UiPalette.AccentPrimary);
        row.AddChild(_touchlineStatusLabel);

        var speedButtons = new Button[TouchlineSpeeds.Length];
        for (int i = 0; i < TouchlineSpeeds.Length; i++)
        {
            int capturedIndex = i;
            var btn = new Button
            {
                Text = $"{TouchlineSpeeds[i]:0}×",
                CustomMinimumSize = new Vector2(44f, 28f),
                FocusMode = Control.FocusModeEnum.None
            };
            btn.Pressed += () => SetTouchlineSpeedIndex(capturedIndex);
            row.AddChild(btn);
            speedButtons[i] = btn;
        }
        _touchlineSpeedButtons = speedButtons;

        var hintLbl = new Label
        {
            Text = waitingForSubIn ? "[1–6 / F8] Speed" : "[1–6 / F8] Speed",
            VerticalAlignment = VerticalAlignment.Center
        };
        hintLbl.AddThemeFontOverride("font", UiTheme.BodyFont);
        hintLbl.AddThemeFontSizeOverride("font_size", 11);
        hintLbl.AddThemeColorOverride("font_color", UiPalette.TextMuted);
        row.AddChild(hintLbl);

        if (!waitingForSubIn)
        {
            var simFtBtn = new Button
            {
                Text = "Sim FT",
                CustomMinimumSize = new Vector2(64f, 28f),
                FocusMode = Control.FocusModeEnum.None
            };
            UiTheme.ApplySecondaryButton(simFtBtn);
            simFtBtn.Pressed += SimCareerMatchToFullTime;
            row.AddChild(simFtBtn);
        }

        _hudCanvas.AddChild(panel);
        _benchBanner = panel;
        RefreshTouchlineSpeedBarStyles();
    }

    private void RefreshTouchlineSpeedBarStyles()
    {
        if (_touchlineSpeedButtons is null) return;
        for (int i = 0; i < _touchlineSpeedButtons.Length; i++)
        {
            Button btn = _touchlineSpeedButtons[i];
            if (!GodotObject.IsInstanceValid(btn)) continue;
            if (i == _touchlineSpeedIndex)
                UiTheme.ApplyPrimaryButton(btn);
            else
                UiTheme.ApplySecondaryButton(btn);
        }
    }

    private void DismissBenchUi()
    {
        _touchlineSpeedButtons = null;
        _touchlineStatusLabel = null;
        if (_benchBanner is not null)
        {
            _benchBanner.QueueFree();
            _benchBanner = null;
        }
    }

    private void DismissSubOffOverlay()
    {
        _postMatchOverlay.CloseSilent();
    }

    private void ShowSubstitutedOffOverlay()
    {
        if (_careerMatch is null) return;

        int exitMinute = 0;
        float liveRating = 6.5f;
        IReadOnlyList<MatchSubstitutionEvent> subs = _engine.ExecutedSubstitutions;
        for (int i = subs.Count - 1; i >= 0; i--)
        {
            MatchSubstitutionEvent ev = subs[i];
            MatchPlayerPerformance? outPerf = _engine.PlayerStats.Get(ev.OutgoingPlayerId);
            if (outPerf is null) continue;
            bool isHumanOut = _careerMatch.HumanPlayerId.HasValue &&
                              outPerf.ExternalId == _careerMatch.HumanPlayerId.Value.Value;
            if (!isHumanOut && _careerMatch.HumanEnginePlayerId != ev.OutgoingPlayerId) continue;

            float fullMinutes = MathF.Max(0.001f, (2f * _careerMatch.Config.HalfDurationSeconds) / 60f);
            exitMinute = Math.Clamp((int)MathF.Round((ev.MatchMinute / fullMinutes) * _careerMatch.ReportedMatchMinutes), 1, 90);
            bool isHome = outPerf.Team == TeamId.Home;
            int teamGoals = isHome ? _engine.Rules.HomeScore : _engine.Rules.AwayScore;
            int oppGoals = isHome ? _engine.Rules.AwayScore : _engine.Rules.HomeScore;
            float poss = isHome ? _engine.Analytics.HomePossessionShare : 1f - _engine.Analytics.HomePossessionShare;
            liveRating = MatchRatingCalculator.Rate(outPerf, isHome, teamGoals, oppGoals, outPerf.Role, poss);
            break;
        }

        _postMatchOverlay.OpenSubstitutedOff(
            _clubIdentity,
            exitMinute,
            liveRating,
            _engine.Rules.HomeScore,
            _engine.Rules.AwayScore,
            onSimToFullTime: SimCareerMatchToFullTime,
            onWatchRemainder: () =>
            {
                _touchlineWatchingRemainder = true;
                ShowTouchlineSpeedBar(waitingForSubIn: false);
            });
    }

    /// <summary>
    /// Applies the queued career result (the same applier a quick-simmed fixture uses), autosaves and returns
    /// to the hub. Called from the post-match overlay, or from Esc after full time.
    /// </summary>
    private void FinishCareerMatch()
    {
        if (_careerSession is not null)
        {
            if (!_careerCommitted)
            {
                // Leaving before full time: the match is abandoned, not half-applied.
                _careerSession.DiscardLiveMatch();
                GameSession.LastCareerAdvanceEvent = null;
            }
            else if (_careerMatch?.IsTrialMatch != true)
            {
                try
                {
                    // Phase 1: resolve this week's fixtures so the Hub opens in Post-Match Recovery
                    // with updated stats/form and real post-whistle condition, ready for Advance Week.
                    _careerSession.ApplyMatchdayResults();
                    GameSession.LastCareerAdvanceEvent = null;
                }
                catch (InvalidOperationException exception)
                {
                    GameSession.LastCareerAdvanceEvent = null;
                    GD.PushError($"Career matchday apply failed: {exception.Message}");
                }
            }
            else
            {
                GameSession.LastCareerAdvanceEvent = null;
            }

            CareerSaveFiles.TryAutosave(_careerSession, out _);
        }

        GameSession.PendingCareerMatch = null;
        _careerMatch = null;
        GetTree().ChangeSceneToFile(GameSession.CareerHubScene);
    }

    /// <summary>
    /// Leaves a career match without recording a result. The career keeps its live match prepared, so it must
    /// be discarded before the hub takes over, or the career would stay locked (CanSave would be false).
    /// </summary>
    private void ReturnToCareerHubEarly()
    {
        if (_careerSession is not null)
        {
            if (!_careerCommitted) _careerSession.DiscardLiveMatch();
            GameSession.LastCareerAdvanceEvent = null;
            CareerSaveFiles.TryAutosave(_careerSession, out _);
        }

        GameSession.PendingCareerMatch = null;
        _careerMatch = null;
        GetTree().ChangeSceneToFile(GameSession.CareerHubScene);
    }

    /// <summary>Dev-only hook: continues the career match as if the post-match Continue button was pressed.</summary>
    public void BootCheckContinueToHub() => FinishCareerMatch();
}
