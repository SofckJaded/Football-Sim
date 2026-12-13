using System;
using System.Collections.Generic;
using Godot;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.GodotClient.Visuals;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Scenarios;
using FootballSim.Tactics;
using NVector2 = System.Numerics.Vector2;
using NVector3 = System.Numerics.Vector3;

namespace FootballSim.GodotClient;

/// <summary>
/// Overhauled on-pitch AI decision &amp; tactical visual inspector (debug mode only).
///
/// Key design principles:
/// <list type="bullet">
/// <item><b>Model position identity</b>: every player rig displays <c>#Shirt Position</c> (<c>GK</c>, <c>RCB</c>,
/// <c>LCB</c>, <c>RB</c>, <c>LB</c>, <c>CDM</c>, <c>RCM</c>, <c>LCM</c>, <c>CAM</c>, <c>RW</c>, <c>LW</c>,
/// <c>ST</c>) directly on the model.</item>
/// <item><b>Click-to-inspect any player</b>: left-clicking any player on the pitch locks the AI Decision
/// Inspector onto that player (on-ball or off-ball), showing their head gaze cone, formation slot anchor,
/// target vector, believed opponents, and top 5 utility candidates. Clicking empty grass returns to
/// auto-following the ball carrier.</item>
/// <item><b>Zero-clutter carrier decision tree</b>: options are deduplicated per target teammate; the chosen
/// action and top 3 viable alternatives render as clean rays with compact <c>P/G/L</c> pills, while refused
/// targets render as short 2.2 m directional stubs plus a compact tag beside the refused teammate instead of
/// a midfield spiderweb.</item>
/// <item><b>Layer toggles</b>: <c>F6</c> Decision Rays, <c>F7</c> Off-Ball Jobs, <c>F8</c> Territory Grid.</item>
/// </list>
/// </summary>
public partial class MatchDebugView : Node3D
{
    private const int HeatMapRefreshTicks = 8;
    private const int MaxContactSettleTicks = 180;
    private const int DeliveryLifetimeTicks = 1800;
    private const int ResolvedDeliveryLifetimeTicks = 300;
    private const int DecisionLifetimeTicks = 180;
    private const float FallbackCorridorHalfWidthMeters = 1.20f;
    private const float MaxDefenderCircleMeters = 14f;
    private const float RefusalStubLengthMeters = 2.35f;

    private static readonly Color SupportColour = new(0.32f, 0.92f, 0.52f);
    private static readonly Color DefendColour = new(0.38f, 0.72f, 1.00f);
    private static readonly Color WatchedColour = new(0.13f, 0.83f, 0.93f);
    private static readonly Color OpponentColour = new(0.97f, 0.44f, 0.44f);
    private static readonly Color HomeBadgeColour = new(0.56f, 0.84f, 1.00f);
    private static readonly Color AwayBadgeColour = new(1.00f, 0.62f, 0.58f);
    private static readonly Color GoldColour = new(1.00f, 0.85f, 0.24f);
    private static readonly Color Cyan = new(0.20f, 0.95f, 1.00f);
    private static readonly Color Yellow = new(1.00f, 0.86f, 0.16f);
    private static readonly Color Magenta = new(0.98f, 0.42f, 0.98f);
    private static readonly Color RejectColour = new(1.00f, 0.30f, 0.30f);
    private static readonly Color UnsafeCorridorColour = new(1.00f, 0.55f, 0.10f);
    private static readonly Color ChosenColour = new(0.18f, 1.00f, 0.46f);

    private readonly Dictionary<int, FootballerState> _byId = new();
    private readonly List<FootballerState> _activePlayers = new();
    private readonly BallFlightPreview _flight = new();
    private readonly TouchRejectionTracker _touchRejections = new();

    private DebugMeshPainter _painter = null!;
    private MatchDebugLabels _labels = null!;
    private MatchDebugPanel _panel = null!;
    private BallPhysicsSolver? _ballSolver;
    private PitchDimensions? _solverPitch;
    private PassPlanner? _passPlanner;
    private SpatialOverlayMap? _heatMap;
    private Color[] _heatColours = Array.Empty<Color>();
    private int _heatBuiltTick = -1;
    private DeliverySnapshot? _delivery;
    private DecisionSnapshot? _decision;
    private int _lastContactTick = -1;
    private TeamId _watchedTeam = TeamId.Home;
    private int? _lockedPlayerId;
    private bool _enabled;

    public bool Enabled => _enabled;

    public TeamId WatchedTeam => _watchedTeam;

    public bool ShowDecisionRays { get; private set; } = true;

    public bool ShowOffBallJobs { get; private set; } = true;

    public bool ShowSpatialGrid { get; private set; } = false;

    public int? InspectedPlayerLockId => _lockedPlayerId;

    public override void _Ready()
    {
        _painter = new DebugMeshPainter(this);

        var canvas = new CanvasLayer();
        AddChild(canvas);
        _labels = new MatchDebugLabels();
        canvas.AddChild(_labels);
        _panel = new MatchDebugPanel();
        canvas.AddChild(_panel);

        _painter.Visible = _enabled;
        _labels.SetLayerVisible(false);
        _panel.SetSnapshot(null);
    }

    public void SetEnabled(bool enabled)
    {
        _enabled = enabled;
        if (_painter is not null) _painter.Visible = enabled;
        if (_labels is not null) _labels.SetLayerVisible(enabled);
        if (_panel is not null) _panel.SetSnapshot(enabled ? _decision : null);

        if (!enabled)
        {
            _delivery = null;
            _decision = null;
            _lockedPlayerId = null;
            _touchRejections.Clear();
            _lastContactTick = -1;
            return;
        }

        _heatBuiltTick = -1;
        _lastContactTick = -1;
    }

    /// <summary>Clears cached pass/decision/contact state when resetting a debug scenario.</summary>
    public void Reset()
    {
        _delivery = null;
        _decision = null;
        _lockedPlayerId = null;
        _touchRejections.Clear();
        _lastContactTick = -1;
        _heatBuiltTick = -1;
        if (_panel is not null) _panel.SetSnapshot(null);
    }

    /// <summary>F4: switch which team the territory grid shows.</summary>
    public void ToggleWatchedTeam()
    {
        _watchedTeam = _watchedTeam == TeamId.Home ? TeamId.Away : TeamId.Home;
        _heatBuiltTick = -1;
    }

    /// <summary>F6: toggle carrier decision rays and pass forensics.</summary>
    public void ToggleDecisionRays() => ShowDecisionRays = !ShowDecisionRays;

    /// <summary>F7: toggle off-ball job labels and tethers.</summary>
    public void ToggleOffBallJobs() => ShowOffBallJobs = !ShowOffBallJobs;

    /// <summary>F8: toggle territory control grid and defensive line band.</summary>
    public void ToggleSpatialGrid()
    {
        ShowSpatialGrid = !ShowSpatialGrid;
        _heatBuiltTick = -1;
    }

    /// <summary>Left-click in debug mode: lock the AI Inspector onto the clicked player, or clear on empty grass.</summary>
    public bool TrySelectPlayerAtScreenPoint(Vector2 screenPos, Camera3D? camera)
    {
        if (!_enabled || camera is null || _activePlayers.Count == 0) return false;

        FootballerState? best = null;
        float bestPixelDist = 36f;
        for (int index = 0; index < _activePlayers.Count; index++)
        {
            FootballerState player = _activePlayers[index];
            Vector3 chestWorld = Ground(player.Position, 0.90f);
            if (camera.IsPositionBehind(chestWorld)) continue;
            Vector2 projected = camera.UnprojectPosition(chestWorld);
            float dist = projected.DistanceTo(screenPos);
            if (dist < bestPixelDist)
            {
                bestPixelDist = dist;
                best = player;
            }
        }

        if (best is not null)
        {
            _lockedPlayerId = best.Id;
            _decision = null;
            return true;
        }

        if (_lockedPlayerId is not null)
        {
            _lockedPlayerId = null;
            _decision = null;
            return true;
        }

        return false;
    }

    /// <summary>Top-center status bar text (speed, pause, watched team, active debug layers).</summary>
    public void SetStatus(string status)
    {
        if (_labels is not null) _labels.SetStatus(status);
    }

    public void Refresh(MatchSimulationEngine engine, FootballerState activePlayer, PlayerVisualManager? visuals = null)
    {
        if (!_enabled || _painter is null) return;

        EnsureServices(engine);
        BuildPlayerLookup(engine);

        if (_lastContactTick < 0) _lastContactTick = engine.CurrentTick - 1;
        ProcessContacts(engine);
        UpdateDecision(engine, activePlayer);
        UpdateTouchRejections(engine);
        ExpireState(engine);
        SyncModelPositionBadges(engine, visuals);

        _painter.Begin();
        _labels.Begin();
        try
        {
            if (ShowSpatialGrid)
            {
                DrawControlMap(engine);
                DrawLineBands(engine);
            }

            DrawInspectedPlayerBrain(engine);

            if (ShowOffBallJobs)
                DrawPlayerStates(engine);

            if (ShowDecisionRays)
            {
                DrawLiveCombinations(engine);
                DrawDelivery(engine);
                DrawDecision();
            }

            DrawTouchRejections(engine);
        }
        finally
        {
            _labels.End();
            _painter.End();
        }

        if (_decision is { IsFrozenWindow: true } frozenDecision)
            frozenDecision.SecondsLeft = Mathf.Max(0f, (frozenDecision.ExpiresTick - engine.CurrentTick) / 60f);
        _panel.SetSnapshot(_decision);
    }

    // ---------------------------------------------------------------------------------------------
    // Model position badges (#Shirt + Position code on every player rig)
    // ---------------------------------------------------------------------------------------------

    private void SyncModelPositionBadges(MatchSimulationEngine engine, PlayerVisualManager? visuals)
    {
        if (visuals is null) return;

        int? inspectedId = _decision?.PlayerId ?? _lockedPlayerId;
        int teamSize = engine.Config.PlayersPerTeam;

        for (int index = 0; index < _activePlayers.Count; index++)
        {
            FootballerState player = _activePlayers[index];
            TeamFormation formation = engine.Tactics.FormationFor(player.Team);
            string code = PlayerPositionCodes.ForPlayer(player, formation, teamSize);
            bool isInspected = inspectedId == player.Id;
            string badgeText = isInspected
                ? $"★ #{player.ShirtNumber} {code}"
                : $"#{player.ShirtNumber} {code}";
            Color colour = isInspected
                ? GoldColour
                : player.Team == TeamId.Home ? HomeBadgeColour : AwayBadgeColour;
            visuals.UpdatePositionBadge(player.Id, badgeText, colour);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Services and lookups
    // ---------------------------------------------------------------------------------------------

    private void EnsureServices(MatchSimulationEngine engine)
    {
        if (_ballSolver is not null && ReferenceEquals(_solverPitch, engine.Pitch)) return;

        _ballSolver = new BallPhysicsSolver(null, engine.Pitch);
        _solverPitch = engine.Pitch;
        _passPlanner = new PassPlanner(engine.Pitch);
    }

    private void BuildPlayerLookup(MatchSimulationEngine engine)
    {
        _byId.Clear();
        _activePlayers.Clear();
        foreach (FootballerState player in engine.Players)
        {
            _byId[player.Id] = player;
            if (player.IsActiveOnPitch) _activePlayers.Add(player);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Contact log: kick detection, pass snapshot, arrival resolution
    // ---------------------------------------------------------------------------------------------

    private void ProcessContacts(MatchSimulationEngine engine)
    {
        IReadOnlyList<BallContactEvent> log = engine.ContactLog;
        if (log.Count == 0)
        {
            if (_lastContactTick > engine.CurrentTick) _lastContactTick = engine.CurrentTick;
            return;
        }

        int processed = _lastContactTick;
        for (int index = 0; index < log.Count; index++)
        {
            BallContactEvent contact = log[index];
            if (contact.Tick <= processed) continue;
            ProcessContact(engine, contact);
            processed = Mathf.Max(processed, contact.Tick);
        }

        _lastContactTick = processed;
    }

    private void ProcessContact(MatchSimulationEngine engine, in BallContactEvent contact)
    {
        if (_delivery is { } delivery && contact.Kind != BallContactKind.Kick)
        {
            if (!delivery.Resolved && contact.PlayerId != delivery.KickerId)
                ResolveDelivery(delivery, contact.Tick, contact.PlayerId);
        }
        else if (_delivery is { } passing && contact.Kind == BallContactKind.Kick &&
                 contact.PlayerId != passing.KickerId && !passing.Resolved)
        {
            ResolveDelivery(passing, contact.Tick, contact.PlayerId);
        }

        if (contact.Kind == BallContactKind.Tackle && contact.IsSpill)
            TagTouch(contact.PlayerId, "SPILL", contact.Tick);

        if (contact.Kind != BallContactKind.Kick) return;
        if (!KickIntents.IsPass(contact.Intent) && contact.IntendedReceiverId is null) return;
        CreateDelivery(engine, contact);
    }

    private void CreateDelivery(MatchSimulationEngine engine, in BallContactEvent contact)
    {
        if (!_byId.TryGetValue(contact.PlayerId, out FootballerState? kicker)) return;

        int? receiverId = contact.IntendedReceiverId;
        FootballerState? receiver = receiverId is int rid && _byId.TryGetValue(rid, out FootballerState? recv)
            ? recv
            : null;

        NVector2 targetXZ = default;
        bool hasTarget = false;
        string variantTag = string.Empty;
        float kickPower01 = kicker.LastCommand.KickPower01;
        if (TryGetDiagnosticAi(engine, kicker.Id, out _, out UtilityCandidate selected) &&
            selected.Key.Kind == CandidateKind.Pass &&
            selected.Key.TargetPlayerId == (receiverId ?? 0))
        {
            variantTag = FormatVariantTag(selected.Key.TargetTag);
            if (selected.Command.KickPower01 > 0f) kickPower01 = selected.Command.KickPower01;
            if (selected.TargetXZ is NVector3 candidateTarget)
            {
                targetXZ = new NVector2(candidateTarget.X, candidateTarget.Z);
                hasTarget = true;
            }
        }

        if (!hasTarget && receiver is not null)
        {
            targetXZ = new NVector2(receiver.Position.X, receiver.Position.Z);
            hasTarget = true;
        }

        if (!hasTarget && engine.LockedHumanController is { IsSpectatorMode: false } human &&
            human.LockedPlayerId == kicker.Id && human.AimPointXZ is NVector2 aimPoint &&
            (aimPoint - new NVector2(kicker.Position.X, kicker.Position.Z)).LengthSquared() > 1f)
        {
            targetXZ = aimPoint;
            hasTarget = true;
        }

        if (!hasTarget)
        {
            NVector3 aim = kicker.LastCommand.KickAimDirectionXZ;
            var aimXZ = new NVector2(aim.X, aim.Z);
            if (aimXZ.LengthSquared() < 1e-4f) return;
            float range = _passPlanner?.RangeFor(kicker.LastCommand.KickPower01) ?? 20f;
            if (!float.IsFinite(range) || range <= 0f) range = 20f;
            aimXZ = NVector2.Normalize(aimXZ);
            targetXZ = new NVector2(kicker.Position.X, kicker.Position.Z) + aimXZ * range;
        }

        var delivery = new DeliverySnapshot
        {
            KickerId = kicker.Id,
            Team = kicker.Team,
            Intent = contact.Intent,
            VariantTag = variantTag,
            KickPower01 = kickPower01,
            KickTick = contact.Tick,
            ReceiverId = receiverId,
            PasserPosition = Ground(kicker.Position, 0.08f),
            ContactBallPosition = Ground(contact.BallPosition, 0.07f),
            Target = new Vector3(targetXZ.X, 0.07f, targetXZ.Y),
            InitialVelocity = new Vector3(engine.Ball.Velocity.X, engine.Ball.Velocity.Y, engine.Ball.Velocity.Z),
            ReceiverStart = receiver is null ? Vector3.Zero : Ground(receiver.Position, 0.08f),
            CorridorHalfWidth = DefenderTackleReach(engine, kicker.Team)
        };

        _flight.Build(engine.Ball, _ballSolver!, delivery.ContactBallPosition, engine.Pitch);
        if (_flight.TryClosestApproach(new NVector2(targetXZ.X, targetXZ.Y), 6f,
                out float closestDistance, out float ballEta, out Vector3 closestPoint))
        {
            delivery.BallEtaSeconds = ballEta;
            delivery.BallClosestPoint = closestPoint;
            if (closestDistance > 3f) delivery.BallEtaSeconds = -1f;
        }

        if (receiver is not null)
        {
            ReachKinematics kinematics = ReachKinematics.From(receiver);
            ReachEstimate estimate = TimeToReachModel.ToPoint(
                kinematics, targetXZ, horizonSeconds: 8f, sprint: true);
            delivery.ReceiverEtaSeconds = estimate.Reachable ? estimate.Seconds : -1f;
        }

        delivery.RestingPoint = _flight.RestingPoint;
        delivery.WouldLeavePitch = _flight.LeftPitch;
        BuildCorridor(delivery);
        _delivery = delivery;
    }

    private static float DefenderTackleReach(MatchSimulationEngine engine, TeamId passerTeam)
    {
        float widest = 0f;
        foreach (FootballerState player in engine.Players)
        {
            if (!player.IsActiveOnPitch || player.Team == passerTeam) continue;
            float reach = BallContactRules.ReachRadius(
                player.Attributes.ReachRadius, keeperHandling: false, player.IsDiving,
                requestingTackle: true, receivingOrDribbling: false);
            if (reach > widest) widest = reach;
        }

        return widest > 0.2f ? widest : FallbackCorridorHalfWidthMeters;
    }

    private void BuildCorridor(DeliverySnapshot delivery)
    {
        Vector3 start = delivery.ContactBallPosition;
        Vector3 target = delivery.Target;
        Vector3 delta = target - start;
        float length = new Vector2(delta.X, delta.Z).Length();
        if (length < 0.5f) return;

        var origin = new NVector2(start.X, start.Z);
        var end = new NVector2(target.X, target.Z);
        NVector2 direction = NVector2.Normalize(end - origin);

        foreach (FootballerState defender in _activePlayers)
        {
            if (defender.Team == delivery.Team) continue;

            var position = new NVector2(defender.Position.X, defender.Position.Z);
            float along = NVector2.Dot(position - origin, direction);
            if (along <= 0f || along >= length) continue;

            NVector2 projection = origin + direction * along;
            float perpendicular = (position - projection).Length();
            if (perpendicular > 18f) continue;

            float eta = _flight.TimeAtProjection(start, target, along);
            if (eta < 0f) continue;

            float sprintSpeed = TimeToReachModel.SpeedCap(ReachKinematics.From(defender), sprint: true);
            float radius = Mathf.Min(MaxDefenderCircleMeters, sprintSpeed * eta);
            if (radius < 0.6f) continue;

            bool overlaps = perpendicular <= radius + delivery.CorridorHalfWidth;
            delivery.DefenderReaches.Add(new DefenderReach(
                defender.Id, Ground(defender.Position, 0.06f), radius, overlaps));
            if (overlaps) delivery.CorridorUnsafe = true;
        }
    }

    private void ResolveDelivery(DeliverySnapshot delivery, int tick, int toucherId)
    {
        delivery.Resolved = true;
        delivery.ResolvedTick = tick;
        delivery.ActualToucherId = toucherId;

        FootballerState? receiver = delivery.ReceiverId is int id && _byId.TryGetValue(id, out FootballerState? found)
            ? found
            : null;
        delivery.ReceiverEnd = receiver is not null
            ? Ground(receiver.Position, 0.08f)
            : _byId.TryGetValue(toucherId, out FootballerState? toucher)
                ? Ground(toucher.Position, 0.08f)
                : delivery.Target;
        delivery.ArrivalDeltaMeters = new Vector2(
            delivery.ReceiverEnd.X - delivery.Target.X,
            delivery.ReceiverEnd.Z - delivery.Target.Z).Length();
    }

    // ---------------------------------------------------------------------------------------------
    // AI Decision & Perception Snapshot (supports both auto-carrier and click-locked player)
    // ---------------------------------------------------------------------------------------------

    private void UpdateDecision(MatchSimulationEngine engine, FootballerState activePlayer)
    {
        bool isLocked = _lockedPlayerId is int lockedId &&
                        _byId.TryGetValue(lockedId, out FootballerState? lockedPlayer) &&
                        lockedPlayer.IsActiveOnPitch;

        if (!isLocked)
        {
            _lockedPlayerId = null;
            // Hold a carrier's decision for 3 s so a quick pass can still be read in real time.
            if (_decision is { IsLockedSelection: false, IsFrozenWindow: true } frozen &&
                engine.CurrentTick <= frozen.ExpiresTick)
            {
                return;
            }
        }

        int targetPlayerId = isLocked
            ? _lockedPlayerId!.Value
            : engine.Possession.ControllingPlayerId ?? activePlayer.Id;

        if (!_byId.TryGetValue(targetPlayerId, out FootballerState? player) || !player.IsActiveOnPitch)
            return;

        FootballerObservation? obs = engine.GetLastObservation(player.Id);
        TeamContext context = obs?.TacticalContext ?? engine.Tactics.ContextFor(player.Team);
        TeamFormation formation = engine.Tactics.FormationFor(player.Team);
        string posCode = PlayerPositionCodes.ForPlayer(player, formation, engine.Config.PlayersPerTeam);
        bool isBallCarrier = engine.Possession.ControllingPlayerId == player.Id;

        int totalOpponents = 0;
        for (int i = 0; i < _activePlayers.Count; i++)
        {
            FootballerState other = _activePlayers[i];
            if (other.Team != player.Team && other.Role != TacticalRole.Goalkeeper) totalOpponents++;
        }

        TacticalJob job = obs?.TacticalJob ?? engine.TeamJobs.Get(player.Id)?.Job ?? TacticalJob.Shape;
        string jobReason = obs?.JobReason ?? engine.TeamJobs.Get(player.Id)?.Reason ?? string.Empty;
        string respSource = obs?.ResponsibilitySourcePlayerId is int srcId ? PlayerLabel(srcId) : string.Empty;

        var snapshot = new DecisionSnapshot
        {
            PlayerId = player.Id,
            ShirtNumber = player.ShirtNumber,
            PositionCode = posCode,
            Team = player.Team,
            ArchetypeLabel = FormatArchetype(obs?.SelfArchetype ?? PlayerArchetype.None),
            IsLockedSelection = isLocked,
            IsBallCarrier = isBallCarrier,
            CreatedTick = engine.CurrentTick,
            ExpiresTick = engine.CurrentTick + DecisionLifetimeTicks,
            Origin = Ground(player.Position, 0.08f),
            SecondsLeft = DecisionLifetimeTicks / 60f,
            IsFrozenWindow = !isLocked && isBallCarrier,
            PhaseLabel = context.Phase == TeamPhase.Attacking ? "ATTACKING" : "DEFENDING",
            ZoneLabel = FormatZone(context.Zone),
            TransitionLabel = FormatTransition(context.Transition),
            StabilityLabel = context.Stability.ToString().ToUpperInvariant(),
            JobLabel = FormatJobShort(job),
            JobReason = jobReason,
            IsTemporaryDuty = obs?.IsTemporaryResponsibility ?? false,
            ResponsibilitySourceLabel = respSource,
            HeadYawDegrees = obs?.Scan.HeadYawDegrees ?? 0f,
            ScanAttentionLabel = obs?.Scan.Attention.ToString() ?? "None",
            IsScanning = obs?.Scan.IsScanning ?? false,
            KnownOpponents = obs?.VisiblePlayers.Count ?? 0,
            TotalOpponents = totalOpponents,
            OldestBeliefTicks = obs?.KnowledgeAgeTicks ?? 0
        };

        if (!TryGetDiagnosticAi(engine, player.Id, out TacticalUtilityAiController? controller, out UtilityCandidate selected) ||
            controller is null)
        {
            snapshot.Title = player.Role == TacticalRole.Goalkeeper ? "GOALKEEPER" : "HUMAN / SCRIPT";
            _decision = snapshot;
            return;
        }

        snapshot.CommittedAction = controller.CommittedActionName;
        snapshot.CommitmentSecondsLeft = controller.CommitmentRemainingSeconds;
        snapshot.ReceptionPlanLabel = controller.LastReceptionPlan.IsPlanned
            ? $"{controller.LastReceptionPlan.TouchKind}→{controller.LastReceptionPlan.NextAction}"
            : "None";

        IReadOnlyList<UtilityCandidate> candidates = controller.LastCandidates;
        UtilityCandidate chosen = selected;
        for (int index = 0; index < candidates.Count; index++)
        {
            if (candidates[index].Key != selected.Key) continue;
            chosen = candidates[index];
            break;
        }

        snapshot.SelectedIdentity = chosen.Identity;
        snapshot.Title = ActionLabel(chosen);

        // Build ranked list of all candidates (for the panel's top-5 utility breakdown).
        var allCandidates = new List<UtilityCandidate>(candidates.Count);
        for (int index = 0; index < candidates.Count; index++)
        {
            UtilityCandidate c = candidates[index];
            if (c.Key == chosen.Key) continue;
            allCandidates.Add(c);
        }

        allCandidates.Sort((left, right) => right.UtilityScore.CompareTo(left.UtilityScore));

        DecisionOption chosenRow = ToOption(chosen, chosen: true, rejected: false, reason: string.Empty);
        snapshot.PanelRows.Add(chosenRow);
        for (int index = 0; index < allCandidates.Count && snapshot.PanelRows.Count < 5; index++)
        {
            snapshot.PanelRows.Add(ToOption(allCandidates[index], chosen: false, rejected: false, reason: string.Empty));
        }

        // Deduplicate spatial pitch options per target player so one teammate never gets 4 overlapping lines!
        var seenTargets = new HashSet<int>();
        snapshot.Options.Add(chosenRow);
        if (chosenRow.TargetPlayerId > 0) seenTargets.Add(chosenRow.TargetPlayerId);

        int viableAlternativesAdded = 0;
        for (int index = 0; index < allCandidates.Count && viableAlternativesAdded < 3; index++)
        {
            UtilityCandidate alt = allCandidates[index];
            if (alt.Key.TargetPlayerId > 0 && !seenTargets.Add(alt.Key.TargetPlayerId)) continue;
            snapshot.Options.Add(ToOption(alt, chosen: false, rejected: false, reason: string.Empty));
            viableAlternativesAdded++;
        }

        // Group refusals per target teammate (eliminates the midfield red text pile-up).
        var groupedRefusals = new Dictionary<int, GroupedRejection>();
        var refusalOrder = new List<GroupedRejection>();
        for (int index = 0; index < controller.RejectionCount; index++)
        {
            CandidateRejection rejection = controller.GetRejection(index);
            if (!_byId.TryGetValue(rejection.TargetPlayerId, out FootballerState? target)) continue;

            string shortReason = RejectionLabel(rejection.Reason);
            if (!groupedRefusals.TryGetValue(rejection.TargetPlayerId, out GroupedRejection? group))
            {
                group = new GroupedRejection
                {
                    TargetPlayerId = rejection.TargetPlayerId,
                    TargetLabel = PlayerLabel(rejection.TargetPlayerId),
                    PrimaryReason = shortReason,
                    SummaryReason = shortReason,
                    VariantCount = 1,
                    Target = Ground(target.Position, 0.08f)
                };
                groupedRefusals[rejection.TargetPlayerId] = group;
                refusalOrder.Add(group);
            }
            else
            {
                group.VariantCount++;
                if (!group.SummaryReason.Contains(shortReason, StringComparison.Ordinal))
                    group.SummaryReason = $"{group.SummaryReason}, {shortReason}";
            }
        }

        for (int index = 0; index < refusalOrder.Count; index++)
        {
            GroupedRejection group = refusalOrder[index];
            if (index < 4) snapshot.RefusalRows.Add(group);

            // Only draw a spatial refusal stub if this teammate wasn't already viable via another pass variant.
            if (seenTargets.Add(group.TargetPlayerId))
            {
                snapshot.Options.Add(new DecisionOption
                {
                    ActionLabel = $"PASS {group.TargetLabel}",
                    Reason = group.PrimaryReason,
                    Rejected = true,
                    Kind = CandidateKind.Pass,
                    TargetPlayerId = group.TargetPlayerId,
                    Target = group.Target
                });
            }
        }

        _decision = snapshot;
    }

    private static bool TryGetDiagnosticAi(
        MatchSimulationEngine engine,
        int playerId,
        out TacticalUtilityAiController? controller,
        out UtilityCandidate selected)
    {
        IFootballerController raw = engine.GetController(playerId);
        if (raw is TacticalUtilityAiController direct)
        {
            controller = direct;
            selected = direct.LastSelected;
            return true;
        }
        if (raw is IDiagnosticAiController wrapped)
        {
            controller = wrapped.InnerAi;
            selected = wrapped.EffectiveSelected;
            return true;
        }
        controller = null;
        selected = default;
        return false;
    }

    private string PlayerLabel(int playerId) =>
        _byId.TryGetValue(playerId, out FootballerState? player) ? $"#{player.ShirtNumber}" : $"#{playerId}";

    private DecisionOption ToOption(UtilityCandidate candidate, bool chosen, bool rejected, string reason) =>
        new()
        {
            ActionLabel = ActionLabel(candidate),
            VariantTag = FormatVariantTag(candidate.Key.TargetTag),
            Score = candidate.UtilityScore,
            Chosen = chosen,
            Rejected = rejected,
            Reason = reason,
            Terms = candidate.Terms,
            Kind = candidate.Key.Kind,
            TargetPlayerId = candidate.Key.TargetPlayerId,
            Target = candidate.TargetXZ is NVector3 target
                ? new Vector3(target.X, 0.08f, target.Z)
                : Vector3.Zero
        };

    private string ActionLabel(UtilityCandidate candidate)
    {
        string label = candidate.Key.Kind switch
        {
            CandidateKind.Pass => "PASS",
            CandidateKind.Carry => "CARRY",
            CandidateKind.Dribble => "DRIBBLE",
            CandidateKind.Shot => "SHOT",
            CandidateKind.Shield => "SHIELD",
            CandidateKind.Clearance => "CLEAR",
            CandidateKind.Press => "PRESS",
            CandidateKind.Intercept => "INTERCEPT",
            CandidateKind.Challenge => "CHALLENGE",
            CandidateKind.Run => "RUN",
            CandidateKind.Job => "JOB",
            CandidateKind.Shape => "SHAPE",
            _ => candidate.ActionName.ToUpperInvariant()
        };

        return candidate.Key.TargetPlayerId > 0
            ? $"{label} {PlayerLabel(candidate.Key.TargetPlayerId)}"
            : label;
    }

    private static string FormatVariantTag(string tag) => tag switch
    {
        "" => string.Empty,
        "GroundPass" => "Ground",
        "ThroughPass" => "Through",
        "LoftedPass" => "Lofted",
        "LobbedThroughPass" => "LobThrough",
        "DrivenPass" => "Driven",
        "ToSpace" => "Space",
        "ToRun" => "Run",
        _ => tag
    };

    private static string RejectionLabel(string reason) => reason switch
    {
        "lane-blocked" => "BLOCKED",
        "low-completion" => "LOW_P",
        "offside" => "OFFSIDE",
        "out-of-range" => "RANGE",
        "unplannable" => "NO_PLAN",
        "own-goal-margin" => "OWN_GOAL",
        "space-race-lost" => "RACE_LOST",
        "space-contested" => "CONTESTED",
        _ => reason.ToUpperInvariant()
    };

    // ---------------------------------------------------------------------------------------------
    // Touch rejection tracker
    // ---------------------------------------------------------------------------------------------

    private void UpdateTouchRejections(MatchSimulationEngine engine)
    {
        int tick = engine.CurrentTick;
        _touchRejections.Update(tick);
        TagRefusedAttempts(engine, tick);
        TagReceiverTrapFailure(engine, tick);
    }

    private void TagRefusedAttempts(MatchSimulationEngine engine, int tick)
    {
        IReadOnlyList<BallContactAttempt> attempts = engine.LastContactAttempts;
        for (int index = 0; index < attempts.Count; index++)
        {
            BallContactAttempt attempt = attempts[index];
            if (attempt.Executed || attempt.Tick != tick) continue;

            string? reason = attempt.Reason switch
            {
                ContactRejectionReason.BallTooHigh => "TOO_HIGH",
                ContactRejectionReason.FacingAway => "WRONG_STATE",
                ContactRejectionReason.InRecovery => "ON_COOLDOWN",
                ContactRejectionReason.LostArbitration => "CONTESTED",
                ContactRejectionReason.BallHeld => "HELD",
                ContactRejectionReason.RestartTriggered => "RESTART",
                ContactRejectionReason.TackleMissed => "MISSED_TACKLE",
                _ => null
            };
            if (reason is not null) TagTouch(attempt.PlayerId, reason, tick);
        }
    }

    private void TagReceiverTrapFailure(MatchSimulationEngine engine, int tick)
    {
        if (_delivery is not { Resolved: false } delivery || delivery.ReceiverId is not int receiverId) return;
        if (!_byId.TryGetValue(receiverId, out FootballerState? receiver) || !receiver.IsActiveOnPitch) return;
        if (engine.Rules.IsPlaySuspended) return;
        if (engine.Possession.ControllingPlayerId == receiverId || engine.Ball.HeldByPlayerId is not null) return;

        BallState ball = engine.Ball;
        var toBall = new NVector2(ball.Position.X - receiver.Position.X,
            ball.Position.Z - receiver.Position.Z);
        float distance = toBall.Length();
        bool receiving = BallContactRules.IsReceivingOrDribbling(
            ball.LastTouchedByTeam, ball.LastTouchedByPlayerId, receiver.Team, receiver.Id);
        float reach = BallContactRules.ReachRadius(
            receiver.Attributes.ReachRadius, keeperHandling: false, receiver.IsDiving,
            receiver.LastCommand.RequestTackle, receiving);
        if (distance > reach) return;

        float maxHeight = BallContactRules.MaxContactHeight(
            keeperHandling: false,
            jumpingOrHeading: receiver.IsJumping || receiver.LastCommand.KickType == KickIntentType.Header);
        if (!BallContactRules.IsHeightReachable(ball.Position.Y, receiver.Position.Y, maxHeight))
        {
            TagTouch(receiver.Id, "TOO_HIGH", tick);
            return;
        }

        if (!receiver.AvailableToKick)
        {
            TagTouch(receiver.Id, "ON_COOLDOWN", tick);
            return;
        }

        float facingDot = distance > 1e-4f
            ? NVector2.Dot(toBall * (1f / distance), new NVector2(receiver.FacingXZ.X, receiver.FacingXZ.Y))
            : 1f;
        if (!BallContactRules.IsFacingTheBall(facingDot, receiving, keeperHandling: false))
            TagTouch(receiver.Id, "WRONG_STATE", tick);
    }

    private void TagTouch(int playerId, string reason, int tick) =>
        _touchRejections.Tag(playerId, reason, tick);

    // ---------------------------------------------------------------------------------------------
    // Expiry / settling
    // ---------------------------------------------------------------------------------------------

    private void ExpireState(MatchSimulationEngine engine)
    {
        int tick = engine.CurrentTick;

        if (_decision is { IsLockedSelection: false } && tick > _decision.ExpiresTick)
            _decision = null;

        if (_delivery is null) return;

        int age = _delivery.AgeTicks(tick);
        int lifetime = _delivery.Resolved ? ResolvedDeliveryLifetimeTicks : DeliveryLifetimeTicks;
        if (age > lifetime)
        {
            _delivery = null;
            return;
        }

        if (_delivery.Resolved || age < 30) return;

        if (engine.Possession.ControllingPlayerId is int controllerId && controllerId != _delivery.KickerId)
        {
            ResolveDelivery(_delivery, tick, controllerId);
            return;
        }

        float speed = new NVector2(engine.Ball.Velocity.X, engine.Ball.Velocity.Z).Length();
        bool settling = speed < 0.25f && engine.Ball.ContactState == BallContactSurface.RollingOrSlidingGround;
        if (settling || age > MaxContactSettleTicks)
        {
            ResolveDelivery(_delivery, tick, _delivery.KickerId);
            _delivery.ReceiverEnd = _delivery.ReceiverId is int receiverId &&
                                    _byId.TryGetValue(receiverId, out FootballerState? receiver)
                ? Ground(receiver.Position, 0.08f)
                : Ground(engine.Ball.Position, 0.08f);
            _delivery.ArrivalDeltaMeters = new Vector2(
                _delivery.ReceiverEnd.X - _delivery.Target.X,
                _delivery.ReceiverEnd.Z - _delivery.Target.Z).Length();
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Inspected Player Brain: selection ring, head gaze cone, formation slot, intent vector, memory
    // ---------------------------------------------------------------------------------------------

    private void DrawInspectedPlayerBrain(MatchSimulationEngine engine)
    {
        DecisionSnapshot? snapshot = _decision;
        if (snapshot is null) return;
        if (!_byId.TryGetValue(snapshot.PlayerId, out FootballerState? player) || !player.IsActiveOnPitch) return;

        Vector3 feet = Ground(player.Position, 0.055f);
        Color ringColour = snapshot.IsLockedSelection ? GoldColour : Cyan;

        // Crisp double ring around the inspected player's feet.
        _painter.Ring(feet, 1.05f, 0.12f, WithAlpha(ringColour, 0.92f), 28);
        _painter.Ring(feet, 1.32f, 0.06f, WithAlpha(ringColour, 0.45f), 28);

        FootballerObservation? obs = engine.GetLastObservation(player.Id);
        if (obs is null) return;

        // 1. Head Gaze Cone (shows where the AI is actually looking vs body facing).
        NVector2 gaze = obs.EffectiveGazeXZ;
        if (gaze.LengthSquared() > 1e-4f)
        {
            _painter.Wedge(
                Ground(player.Position, 0.042f),
                new Vector2(gaze.X, gaze.Y),
                radius: 7.5f,
                halfAngleRadians: Mathf.DegToRad(38f),
                color: WithAlpha(Cyan, 0.075f),
                segments: 20);
        }

        // 2. Formation Slot Anchor (ghost diamond + faint tether showing positional drift).
        Vector3 slotWorld = Ground(player.TacticalAnchor, 0.050f);
        if (feet.DistanceTo(slotWorld) > 1.2f)
        {
            _painter.DashedLine(feet, slotWorld, 0.065f, WithAlpha(ringColour, 0.35f), 0.40f, 0.45f);
            _painter.Cross(slotWorld, 0.55f, 0.08f, WithAlpha(ringColour, 0.55f));
            _labels.Add(slotWorld + Vector3.Up * 0.25f, "SLOT", WithAlpha(ringColour, 0.85f), 9, priority: 20);
        }

        // 3. Off-ball player's chosen movement / job target arrow (when inspecting a non-carrier).
        if (!snapshot.IsBallCarrier && snapshot.Options.Count > 0)
        {
            DecisionOption chosen = snapshot.Options[0];
            Vector3 target = chosen.Target != Vector3.Zero
                ? chosen.Target
                : obs.TacticalJobAnchor is NVector3 jobAnchor
                    ? Ground(jobAnchor, 0.07f)
                    : Vector3.Zero;

            if (target != Vector3.Zero && feet.DistanceTo(target) > 1.0f)
            {
                _painter.Arrow(feet, target, 0.13f, WithAlpha(ChosenColour, 0.92f), headLength: 0.95f, headWidth: 0.48f);
                string intentPill = $"{chosen.ActionLabel} · {chosen.Score:F2}";
                _labels.Add(target + Vector3.Up * 0.45f, intentPill, ChosenColour, 11, priority: 75, withPill: true);
            }
        }

        // 4. When manually locked onto a player, show which opponents are currently in their mental belief!
        if (snapshot.IsLockedSelection)
        {
            IReadOnlyList<PerceivedEntity> perceived = obs.VisiblePlayers;
            for (int index = 0; index < perceived.Count; index++)
            {
                PerceivedEntity entity = perceived[index];
                if (entity.Team == player.Team) continue;
                Vector3 estPos = Ground(entity.EstimatedPosition, 0.055f);
                float freshness = Mathf.Clamp(1f - entity.ObservedAgeTicks / 60f, 0.25f, 1f);
                _painter.Ring(estPos, 0.78f, 0.08f, WithAlpha(OpponentColour, 0.72f * freshness), 20);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Optional Layer: Territory Control Map & Defensive Line Band (F8)
    // ---------------------------------------------------------------------------------------------

    private void DrawControlMap(MatchSimulationEngine engine)
    {
        if (_heatMap is null || !ReferenceEquals(_heatMap.Pitch, engine.Pitch))
        {
            _heatMap = new SpatialOverlayMap(engine.Pitch);
            _heatColours = new Color[_heatMap.CellCount];
            _heatBuiltTick = -1;
        }

        if (_heatBuiltTick < 0 || engine.CurrentTick - _heatBuiltTick >= HeatMapRefreshTicks)
        {
            _heatMap.Build(engine.Players, _watchedTeam, engine.TeamBeliefOf(_watchedTeam));
            _heatBuiltTick = engine.CurrentTick;

            for (int index = 0; index < _heatColours.Length; index++)
            {
                float mine = _heatMap.InfluenceShare[index];
                float theirs = _heatMap.OpponentInfluenceShare[index];
                float total = Mathf.Clamp(mine + theirs, 0f, 1f);
                if (total <= 0.08f)
                {
                    _heatColours[index] = new Color(0f, 0f, 0f, 0f);
                    continue;
                }

                float dominance = (mine - theirs) / Mathf.Max(total, 1e-4f);
                float watched = (dominance + 1f) * 0.5f;
                Color tint = new(
                    Mathf.Lerp(OpponentColour.R, WatchedColour.R, watched),
                    Mathf.Lerp(OpponentColour.G, WatchedColour.G, watched),
                    Mathf.Lerp(OpponentColour.B, WatchedColour.B, watched));
                _heatColours[index] = new Color(tint.R, tint.G, tint.B, 0.008f + 0.048f * total);
            }
        }

        const float y = 0.030f;
        const float half = SpatialOverlayMap.CellSizeMeters * 0.5f - 0.15f;
        for (int row = 0; row < _heatMap.Rows; row++)
        {
            for (int column = 0; column < _heatMap.Columns; column++)
            {
                Color colour = _heatColours[row * _heatMap.Columns + column];
                if (colour.A <= 0.001f) continue;

                NVector2 centre = _heatMap.CellCentre(column, row);
                var topLeft = new Vector3(centre.X - half, y, centre.Y - half);
                var topRight = new Vector3(centre.X + half, y, centre.Y - half);
                var bottomRight = new Vector3(centre.X + half, y, centre.Y + half);
                var bottomLeft = new Vector3(centre.X - half, y, centre.Y + half);
                _painter.Quad(topLeft, topRight, bottomRight, bottomLeft, colour);
            }
        }
    }

    private void DrawLineBands(MatchSimulationEngine engine)
    {
        float homeDir = engine.Rules.GetHomeAttackDirectionX();
        DrawLineBand(engine, TeamId.Home, homeDir);
        DrawLineBand(engine, TeamId.Away, -homeDir);
    }

    private void DrawLineBand(MatchSimulationEngine engine, TeamId team, float attackDirX)
    {
        DefensiveLineBand band = engine.TeamJobs.LineBandOf(team);
        if (!band.IsValid) return;

        Color colour = team == _watchedTeam ? WatchedColour : OpponentColour;
        float halfWidth = engine.Pitch.HalfWidth;
        float x1 = band.MinProjX * attackDirX;
        float x2 = band.MaxProjX * attackDirX;
        float lineX = band.ProjX * attackDirX;
        float minX = MathF.Min(x1, x2);
        float maxX = MathF.Max(x1, x2);

        const float y = 0.040f;
        _painter.Quad(
            new Vector3(minX, y, -halfWidth), new Vector3(maxX, y, -halfWidth),
            new Vector3(maxX, y, halfWidth), new Vector3(minX, y, halfWidth),
            WithAlpha(colour, 0.016f));
        _painter.Line(new Vector3(lineX, 0.060f, -halfWidth), new Vector3(lineX, 0.060f, halfWidth),
            0.080f, WithAlpha(colour, 0.42f));
    }

    // ---------------------------------------------------------------------------------------------
    // Off-ball state tags (compact, under-foot so they never collide with model position badges)
    // ---------------------------------------------------------------------------------------------

    private void DrawPlayerStates(MatchSimulationEngine engine)
    {
        for (int index = 0; index < _activePlayers.Count; index++)
        {
            FootballerState player = _activePlayers[index];
            FootballerObservation? observation = engine.GetLastObservation(player.Id);
            TeamContext context = observation?.TacticalContext ?? engine.Tactics.ContextFor(player.Team);
            Color phaseColour = context.Phase == TeamPhase.Attacking ? SupportColour : DefendColour;

            string state = DescribePlayerState(engine, player, observation, context);
            if (!string.IsNullOrEmpty(state))
            {
                _labels.Add(Ground(player.Position, 0.05f), state, phaseColour, 10, priority: 10,
                    withPill: false, anchorBelow: true);
            }

            DrawMarkingTether(player, observation);
            DrawTargetTether(engine, player, observation, context);
        }
    }

    private string DescribePlayerState(MatchSimulationEngine engine, FootballerState player,
        FootballerObservation? observation, TeamContext context)
    {
        if (engine.Ball.HeldByPlayerId == player.Id) return "HOLD";
        if (engine.Possession.ControllingPlayerId == player.Id) return "BALL";
        if (engine.Possession.IntendedReceiverId == player.Id &&
            engine.Possession.State == BallControlState.InFlightPass) return "RECV";
        if (player.Role == TacticalRole.Goalkeeper) return string.Empty;

        TacticalJob job = observation?.TacticalJob ?? engine.TeamJobs.Get(player.Id)?.Job ?? TacticalJob.Shape;
        bool attacking = context.Phase == TeamPhase.Attacking;

        if (!attacking &&
            engine.GetController(player.Id) is TacticalUtilityAiController ai &&
            DescribePressOverride(ai.LastSelected.ActionName) is string pressOverride)
        {
            return pressOverride;
        }

        if (job == TacticalJob.Marker && observation?.JobTargetPlayerId is int markId)
            return $"MARK {PlayerLabel(markId)}";

        return job switch
        {
            TacticalJob.BallResponder => attacking ? "SUP" : "CHASE",
            TacticalJob.Presser => "PRESS",
            TacticalJob.Marker => "MARK",
            TacticalJob.CoverDefender => "COVER",
            TacticalJob.DefensiveCover => "REST",
            TacticalJob.DefensiveLine => "LINE",
            TacticalJob.ProtectGap => "GAP",
            TacticalJob.NearOutlet => "OUTLET",
            TacticalJob.ThirdPlayerOption => "3RD",
            TacticalJob.DepthRun => "RUN",
            TacticalJob.Overlap => "OVLP",
            TacticalJob.FarSideWidth => "WIDTH",
            _ => DescribeShapeState(engine, player, context, attacking)
        };
    }

    private static string DescribeShapeState(MatchSimulationEngine engine, FootballerState player,
        TeamContext context, bool attacking)
    {
        if (attacking)
            return context.Transition == TransitionMode.CounterAttack ? "COUNTER" : string.Empty;

        TurnoverSituation turnover = engine.TeamJobs.TurnoverOf(player.Team);
        if (turnover.Response == TurnoverResponse.Retreat) return "RECOVER";
        if (turnover.Response == TurnoverResponse.CounterPress) return "C-PRESS";
        return string.Empty;
    }

    private static string? DescribePressOverride(string actionName) => actionName switch
    {
        "ChallengeCarrier" or "ChallengeCarrierTackle" => "2ND_PRESS",
        "DelayCarrier" => "DELAY",
        "InterceptPass" => "INTERCEPT",
        "BlockShot" => "BLOCK",
        "DropAndHold" => "DROP",
        "ScreenThePass" => "SCREEN",
        "CoverTheLane" => "LANE",
        _ => null
    };

    private void DrawMarkingTether(FootballerState player, FootballerObservation? observation)
    {
        if (observation is not { TacticalJob: TacticalJob.Marker, JobTargetPlayerId: int targetId }) return;
        if (!_byId.TryGetValue(targetId, out FootballerState? target) || !target.IsActiveOnPitch) return;

        Vector3 from = Ground(player.Position, 0.065f);
        Vector3 to = Ground(target.Position, 0.065f);
        _painter.DashedLine(from, to, 0.085f, WithAlpha(DefendColour, 0.65f), 0.45f, 0.40f);
        _painter.Disc(to + Vector3.Up * 0.005f, 0.28f, WithAlpha(DefendColour, 0.70f), 12);
    }

    private void DrawTargetTether(MatchSimulationEngine engine, FootballerState player,
        FootballerObservation? observation, TeamContext context)
    {
        if (context.Phase != TeamPhase.Attacking) return;

        TacticalJob job = observation?.TacticalJob ?? TacticalJob.Shape;
        if (job is not (TacticalJob.DepthRun or TacticalJob.Overlap or TacticalJob.FarSideWidth or
            TacticalJob.NearOutlet or TacticalJob.ThirdPlayerOption)) return;

        Vector3 from = Ground(player.Position, 0.065f);
        Vector3 target;
        if (engine.Communication.Runs.TryGetAdvertisement(player.Team, player.Id, engine.CurrentTick,
                out RunAdvertisement advertisement) && advertisement.IsUsableAt(engine.CurrentTick))
        {
            target = Ground(advertisement.MeetXZ, 0.065f);
            _painter.DashedLine(from, target, 0.080f, WithAlpha(SupportColour, 0.75f), 0.50f, 0.42f);
        }
        else
        {
            if (observation?.TacticalJobAnchor is not NVector3 anchor) return;
            target = Ground(anchor, 0.065f);
            _painter.DashedLine(from, target, 0.065f, WithAlpha(SupportColour, 0.45f), 0.35f, 0.55f);
        }

        _painter.Cross(target, 0.60f, 0.075f, WithAlpha(SupportColour, 0.75f));
    }

    // ---------------------------------------------------------------------------------------------
    // Live combination contracts (One-Two return region & run/return vectors)
    // ---------------------------------------------------------------------------------------------

    private void DrawLiveCombinations(MatchSimulationEngine engine)
    {
        CombinationCoordinator board = engine.Communication.Combinations;
        int tick = engine.CurrentTick;

        for (int teamIndex = 0; teamIndex < 2; teamIndex++)
        {
            TeamId team = teamIndex == 0 ? TeamId.Home : TeamId.Away;
            int count = board.LiveCount(team, tick);
            for (int i = 0; i < count; i++)
            {
                if (!board.TryGetLiveAt(team, i, tick, out CombinationContract contract)) continue;

                Vector3 region = Ground(contract.ReturnXZ, 0.068f);
                _painter.Ring(region, contract.ReturnRadiusMeters, 0.085f, WithAlpha(GoldColour, 0.65f), 28);
                _painter.Cross(region, 0.70f, 0.100f, WithAlpha(GoldColour, 0.92f));

                if (_byId.TryGetValue(contract.InitiatorId, out FootballerState? init) && init.IsActiveOnPitch)
                {
                    _painter.DashedLine(Ground(init.Position, 0.065f), region, 0.095f,
                        WithAlpha(GoldColour, 0.85f), 0.45f, 0.30f);
                }

                if (_byId.TryGetValue(contract.ReceiverId, out FootballerState? recv) && recv.IsActiveOnPitch)
                {
                    _painter.DashedLine(Ground(recv.Position, 0.065f), region, 0.075f,
                        WithAlpha(Cyan, 0.55f), 0.30f, 0.40f);
                }

                float secsToMeet = (contract.ExpectedArrivalTick - tick) / 60f;
                string heardTag = tick >= contract.VisibleTick ? "HEARD" : "DELAY";
                string kindTag = contract.Kind == CombinationKind.OneTwo ? "1-2 RETURN" : "3RD MAN";
                string label = $"{kindTag} ({heardTag}) · {secsToMeet:+0.00;-0.00}s · {contract.Confidence01 * 100f:F0}%";
                _labels.Add(region + Vector3.Up * 0.65f, label, GoldColour, 10, priority: 88, withPill: true);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Pass forensics (active delivery)
    // ---------------------------------------------------------------------------------------------

    private void DrawDelivery(MatchSimulationEngine engine)
    {
        DeliverySnapshot? delivery = _delivery;
        if (delivery is null) return;

        if (!delivery.Resolved)
        {
            DrawCorridor(delivery);
            DrawTargetMarker(delivery, withEtas: true);
            DrawInitialVelocity(delivery);
            DrawRestingPoint(delivery);
            DrawReceiverVector(delivery);
            DrawTrapRadius(engine, delivery);
            return;
        }

        DrawTargetMarker(delivery, withEtas: false);
        DrawArrivalDelta(delivery);
    }

    private void DrawCorridor(DeliverySnapshot delivery)
    {
        Vector3 start = delivery.ContactBallPosition;
        Vector3 target = delivery.Target;
        var delta = new Vector3(target.X - start.X, 0f, target.Z - start.Z);
        float length = delta.Length();
        if (length < 1f) return;

        Vector3 direction = delta / length;
        Vector3 side = direction.Cross(Vector3.Up).Normalized() * delivery.CorridorHalfWidth;
        Vector3 a = start - side;
        Vector3 b = start + side;
        Vector3 c = target + side;
        Vector3 d = target - side;

        Color fill = delivery.CorridorUnsafe
            ? new Color(1f, 0.55f, 0.10f, 0.08f)
            : new Color(0.75f, 0.90f, 1f, 0.045f);
        _painter.Quad(a, b, c, d, fill);
        _painter.QuadOutline(a, b, c, d, 0.100f,
            delivery.CorridorUnsafe
                ? WithAlpha(UnsafeCorridorColour, 0.80f)
                : new Color(0.75f, 0.92f, 1f, 0.65f));

        // Only draw circles for defenders whose sprint reach actually overlaps the pass corridor.
        foreach (DefenderReach reach in delivery.DefenderReaches)
        {
            if (!reach.OverlapsCorridor) continue;
            _painter.WireCircle(reach.Position, reach.Radius, 0.120f,
                WithAlpha(UnsafeCorridorColour, 0.85f), spokes: 8);
        }
    }

    private void DrawTargetMarker(DeliverySnapshot delivery, bool withEtas)
    {
        _painter.Line(delivery.PasserPosition, delivery.Target, 0.120f, new Color(1f, 1f, 1f, 0.78f));
        _painter.Cross(delivery.Target, 0.90f, 0.140f, Cyan);

        if (!withEtas) return;

        bool hasBoth = delivery.BallEtaSeconds >= 0f && delivery.ReceiverEtaSeconds >= 0f;
        float delta = hasBoth ? delivery.BallEtaSeconds - delivery.ReceiverEtaSeconds : 0f;
        bool ballEarly = hasBoth && delta < -0.15f;
        string tagPrefix = string.IsNullOrEmpty(delivery.VariantTag) ? string.Empty : $"{delivery.VariantTag} · ";
        string deltaSuffix = hasBoth ? $" (Δ {delta:+0.00;-0.00}s)" : string.Empty;
        string eta = $"{tagPrefix}Ball {FormatSeconds(delivery.BallEtaSeconds)} · Recv {FormatSeconds(delivery.ReceiverEtaSeconds)}{deltaSuffix}";
        _labels.Add(delivery.Target + Vector3.Up * 1.45f, eta, ballEarly ? UnsafeCorridorColour : Cyan, 11, priority: 100, withPill: true);
    }

    private void DrawInitialVelocity(DeliverySnapshot delivery)
    {
        Vector3 velocity = delivery.InitialVelocity;
        float speed = new Vector2(velocity.X, velocity.Z).Length();
        if (speed < 0.25f) return;

        Vector3 direction = new(velocity.X / speed, 0f, velocity.Z / speed);
        float length = Mathf.Clamp(speed * 0.45f, 1.8f, 8.5f);
        Vector3 from = delivery.ContactBallPosition;
        Vector3 to = from + direction * length;

        _painter.Arrow(from, to, 0.100f, WithAlpha(Yellow, 0.88f), headLength: 0.70f, headWidth: 0.36f);
        Vector3 perpendicular = direction.Cross(Vector3.Up).Normalized() * 1.3f;
        _labels.Add(from.Lerp(to, 0.55f) + perpendicular + Vector3.Up * 0.4f, $"{speed:F1} m/s", Yellow,
            10, priority: 80, withPill: true);
    }

    private void DrawRestingPoint(DeliverySnapshot delivery)
    {
        _painter.Ring(delivery.RestingPoint + Vector3.Up * 0.02f, 0.60f, 0.130f, WithAlpha(Magenta, 0.90f), 24);
        _painter.Disc(delivery.RestingPoint + Vector3.Up * 0.015f, 0.18f, WithAlpha(Magenta, 0.85f), 10);

        var delta = new NVector2(delivery.RestingPoint.X - delivery.Target.X,
            delivery.RestingPoint.Z - delivery.Target.Z);
        float distance = delta.Length();
        if (distance < 0.35f) return;

        var passDirection = new NVector2(delivery.Target.X - delivery.ContactBallPosition.X,
            delivery.Target.Z - delivery.ContactBallPosition.Z);
        float along = passDirection.LengthSquared() > 1e-4f
            ? NVector2.Dot(delta, NVector2.Normalize(passDirection))
            : distance;
        string text = delivery.WouldLeavePitch
            ? along < 0f ? $"out ({distance:F1}m short)" : $"out ({distance:F1}m past)"
            : along < 0f ? $"stop -{distance:F1}m" : $"stop +{distance:F1}m";

        if (distance > 1.2f)
            _painter.DashedLine(delivery.Target, delivery.RestingPoint, 0.080f,
                WithAlpha(Magenta, 0.55f), 0.45f, 0.40f);
        _labels.Add(delivery.RestingPoint + Vector3.Up * 0.45f, text, Magenta, 10, priority: 95, withPill: true);
    }

    private void DrawReceiverVector(DeliverySnapshot delivery)
    {
        if (delivery.ReceiverId is null) return;
        _painter.DashedLine(delivery.ReceiverStart, delivery.Target, 0.110f,
            new Color(0.92f, 0.98f, 1f, 0.85f), 0.30f, 0.25f);
    }

    private void DrawTrapRadius(MatchSimulationEngine engine, DeliverySnapshot delivery)
    {
        if (delivery.Resolved || delivery.ReceiverId is not int receiverId) return;
        if (!_byId.TryGetValue(receiverId, out FootballerState? receiver) || !receiver.IsActiveOnPitch) return;

        bool receiving = BallContactRules.IsReceivingOrDribbling(
            engine.Ball.LastTouchedByTeam, engine.Ball.LastTouchedByPlayerId, receiver.Team, receiver.Id);
        float radius = BallContactRules.ReachRadius(
            receiver.Attributes.ReachRadius, keeperHandling: false, receiver.IsDiving,
            receiver.LastCommand.RequestTackle, receiving);

        _painter.WireCircle(Ground(receiver.Position, 0.060f), radius, 0.100f,
            WithAlpha(Cyan, 0.80f), spokes: 10);
    }

    private void DrawArrivalDelta(DeliverySnapshot delivery)
    {
        if (!delivery.Resolved) return;

        _painter.Line(delivery.Target, delivery.ReceiverEnd, 0.130f, WithAlpha(RejectColour, 0.90f));
        _painter.Disc(delivery.ReceiverEnd + Vector3.Up * 0.02f, 0.25f, WithAlpha(RejectColour, 0.88f), 12);
        Vector3 midpoint = (delivery.Target + delivery.ReceiverEnd) * 0.5f + Vector3.Up * 0.45f;
        _labels.Add(midpoint, $"Δ {delivery.ArrivalDeltaMeters:F1}m", RejectColour, 11, priority: 70, withPill: true);
    }

    // ---------------------------------------------------------------------------------------------
    // Zero-Clutter Carrier Decision Tree (chosen + top 3 viable + stub/tag for refused teammates)
    // ---------------------------------------------------------------------------------------------

    private void DrawDecision()
    {
        DecisionSnapshot? decision = _decision;
        if (decision is null || !decision.IsBallCarrier) return;

        bool passLive = _delivery is { Resolved: false };
        float lineAlpha = passLive ? 0.35f : 1f;

        for (int index = 0; index < decision.Options.Count; index++)
        {
            DecisionOption option = decision.Options[index];
            if (option.Target == Vector3.Zero) continue;

            Vector3 delta = option.Target - decision.Origin;
            float dist = delta.Length();
            if (dist < 0.8f) continue;

            if (option.Rejected)
            {
                if (passLive) continue;

                // Short directional stub from the carrier + compact badge beside the refused teammate:
                // keeps midfield completely open while showing exact refusal reasons per target.
                Vector3 dir = delta / dist;
                float stubLen = MathF.Min(RefusalStubLengthMeters, dist * 0.45f);
                _painter.DashedLine(
                    decision.Origin,
                    decision.Origin + dir * stubLen,
                    0.095f,
                    WithAlpha(RejectColour, 0.78f),
                    0.35f,
                    0.25f);

                _labels.Add(
                    option.Target + Vector3.Up * 0.95f,
                    option.Reason,
                    RejectColour,
                    10,
                    priority: 45,
                    withPill: true);
                continue;
            }

            Color colour = option.Chosen ? ChosenColour : Yellow;
            float width = option.Chosen ? 0.150f : 0.090f;

            if (option.Chosen)
            {
                _painter.Arrow(
                    decision.Origin,
                    option.Target,
                    width,
                    WithAlpha(colour, lineAlpha),
                    headLength: 0.95f,
                    headWidth: 0.45f);
            }
            else
            {
                _painter.Line(
                    decision.Origin,
                    option.Target,
                    width,
                    WithAlpha(colour, 0.82f * lineAlpha));
            }

            if (passLive) continue;

            string text = option.Chosen && option.Terms.IsPresent
                ? $"{option.ActionLabel} · {option.Score:F2} (P{option.Terms.Probability01 * 100f:F0}% G{option.Terms.Gain:F2})"
                : $"{option.ActionLabel} · {option.Score:F2}";

            Vector3 labelPosition = decision.Origin.Lerp(option.Target, option.Chosen ? 0.48f : 0.56f) + Vector3.Up * 0.35f;
            _labels.Add(
                labelPosition,
                text,
                colour,
                option.Chosen ? 11 : 10,
                priority: option.Chosen ? 75 : 55,
                withPill: true);
        }
    }

    private void DrawTouchRejections(MatchSimulationEngine engine)
    {
        int tick = engine.CurrentTick;
        foreach (FootballerState player in _activePlayers)
        {
            if (!_touchRejections.TryGet(player.Id, tick, out string reason)) continue;
            _labels.Add(Ground(player.Position, 2.35f), reason, RejectColour, 11, priority: 90, withPill: true);
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Formatting helpers
    // ---------------------------------------------------------------------------------------------

    private static string FormatSeconds(float seconds) =>
        float.IsFinite(seconds) && seconds >= 0f ? $"{seconds:F2}s" : "—";

    private static string FormatZone(TeamZone zone) => zone switch
    {
        TeamZone.OwnThird => "OWN 3RD",
        TeamZone.MiddleThird => "MID 3RD",
        TeamZone.FinalThird => "FINAL 3RD",
        _ => zone.ToString().ToUpperInvariant()
    };

    private static string FormatTransition(TransitionMode transition) => transition switch
    {
        TransitionMode.CounterAttack => "COUNTER",
        TransitionMode.CounterPress => "C-PRESS",
        _ => "SETTLED"
    };

    private static string FormatJobShort(TacticalJob job) => job switch
    {
        TacticalJob.BallResponder => "RESPONDER",
        TacticalJob.Presser => "PRESSER",
        TacticalJob.Marker => "MARKER",
        TacticalJob.CoverDefender => "COVER",
        TacticalJob.DefensiveCover => "REST_DEF",
        TacticalJob.DefensiveLine => "DEF_LINE",
        TacticalJob.ProtectGap => "PROTECT_GAP",
        TacticalJob.NearOutlet => "OUTLET",
        TacticalJob.ThirdPlayerOption => "3RD_OPTION",
        TacticalJob.DepthRun => "DEPTH_RUN",
        TacticalJob.Overlap => "OVERLAP",
        TacticalJob.FarSideWidth => "WIDTH",
        _ => "SHAPE"
    };

    private static string FormatArchetype(PlayerArchetype archetype) => archetype switch
    {
        PlayerArchetype.None => string.Empty,
        PlayerArchetype.Playmaker => "Playmaker",
        PlayerArchetype.BallWinner => "BallWinner",
        PlayerArchetype.InvertedFullBack => "InvFB",
        PlayerArchetype.TouchlineWinger => "Winger",
        PlayerArchetype.InsideForward => "InsideFwd",
        PlayerArchetype.TargetForward => "TargetFwd",
        PlayerArchetype.SweeperKeeper => "SweeperGK",
        _ => archetype.ToString()
    };

    private static Color WithAlpha(Color colour, float alpha) => new(colour.R, colour.G, colour.B, alpha);

    private static Vector3 Ground(NVector3 position, float y) => new(position.X, y, position.Z);

    private static Vector3 Ground(NVector2 position, float y) => new(position.X, y, position.Y);
}
