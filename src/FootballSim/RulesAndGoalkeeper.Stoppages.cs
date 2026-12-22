using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;

namespace FootballSim.Rules;

public sealed partial class MatchRulesEngine
{
    // Stage SP1 deterministic 60 Hz stoppage timing budgets.
    private const float GoalAftermathSeconds = 3.2f;
    private const float GoalJogCeilingSeconds = 6.0f;
    private const float HalfTimeAftermathSeconds = 1.5f;
    private const float ThrowInAftermathSeconds = 0.55f;
    private const float ThrowInJogCeilingSeconds = 3.5f;
    private const float CornerAftermathSeconds = 0.75f;
    private const float CornerJogCeilingSeconds = 5.5f;
    private const float DirectFreeKickAftermathSeconds = 0.75f;
    private const float DirectFreeKickJogCeilingSeconds = 5.0f;
    private const float DeepFreeKickAftermathSeconds = 0.45f;
    private const float DeepFreeKickJogCeilingSeconds = 2.6f;
    private const float GoalKickAftermathSeconds = 0.45f;
    private const float GoalKickJogCeilingSeconds = 2.6f;
    private const float PenaltyAftermathSeconds = 1.0f;
    private const float PenaltyJogCeilingSeconds = 5.0f;

    private const float ReadyTimeoutKickoffSeconds = 4.0f;
    private const float ReadyTimeoutThrowInSeconds = 6.0f;
    private const float ReadyTimeoutCornerSeconds = 7.0f;
    private const float ReadyTimeoutDirectFkSeconds = 7.0f;
    private const float ReadyTimeoutDeepFkSeconds = 5.0f;
    private const float ReadyTimeoutGoalKickSeconds = 6.0f;
    private const float ReadyTimeoutPenaltySeconds = 10.0f;

    private const float DoubleTouchSelfExclusionSeconds = 0.25f;
    private const float TakerArrivalRadiusMeters = 0.45f;
    private const float PlayerArrivalRadiusMeters = 2.25f;
    private const float EarlyArrivalFraction = 0.85f;

    private readonly Dictionary<int, Vector3> _stoppageAnchors = new(24);
    private readonly Tactics.TeamJobCoordinator _fallbackSetPieceJobs;
    private Tactics.TeamJobCoordinator? _setPieceJobCoordinator;
    private TeamTacticalProfile _homeProfile = TeamTacticalProfile.PossessionControl;
    private TeamTacticalProfile _awayProfile = TeamTacticalProfile.DirectCounterattack;
    private int? _humanPlayerId;
    private HumanSetPiecePreference _humanSetPiecePreference = HumanSetPiecePreference.RoleAppropriate;
    private bool _pendingKickoffFromGoalOrHalfTime;
    private float _pendingJogCeilingSeconds;
    private float _pendingReadyMaxSeconds;

    /// <summary>
    /// Binds the match's single <see cref="Tactics.TeamJobCoordinator"/>, tactical profiles, and
    /// locked-human set-piece preference so SP3 taker selection and tactical shapes share one allocator.
    /// </summary>
    public void ConfigureSetPieceContext(
        Tactics.TeamJobCoordinator? jobCoordinator,
        TeamTacticalProfile homeProfile,
        TeamTacticalProfile awayProfile,
        int? humanPlayerId,
        HumanSetPiecePreference humanPreference = HumanSetPiecePreference.RoleAppropriate)
    {
        _setPieceJobCoordinator = jobCoordinator;
        _homeProfile = homeProfile ?? TeamTacticalProfile.PossessionControl;
        _awayProfile = awayProfile ?? TeamTacticalProfile.DirectCounterattack;
        _humanPlayerId = humanPlayerId;
        _humanSetPiecePreference = humanPreference;
    }

    /// <summary>Transition mode controlling whether stoppages run real-time aftermath/jog or snap to Ready.</summary>
    public StoppageTransitionMode TransitionMode { get; }

    /// <summary>Current stoppage lifecycle sub-phase (Stage SP1).</summary>
    public StoppageSubPhase SubPhase { get; private set; } = StoppageSubPhase.None;

    /// <summary>Elapsed time in the current <see cref="SubPhase"/>.</summary>
    public float SubPhaseTimer { get; private set; }

    /// <summary>Deterministic ceiling duration for the current <see cref="SubPhase"/>.</summary>
    public float SubPhaseMaxDuration { get; private set; }

    /// <summary>True whenever the user/controller may invoke <see cref="RequestSkipStoppage"/> to cut to Ready.</summary>
    public bool CanSkipCurrentStoppage =>
        SubPhase is StoppageSubPhase.Aftermath or StoppageSubPhase.TransitionJog;

    /// <summary>
    /// True when interactive skip prompts and keypresses should be accepted: enforces a brief grace
    /// window during Aftermath (0.60 s after goals, 0.20 s after other stoppages) so a live-play
    /// button tap never accidentally skips a goal celebration or whistle.
    /// </summary>
    public bool IsInteractiveSkipReady =>
        SubPhase == StoppageSubPhase.TransitionJog ||
        (SubPhase == StoppageSubPhase.Aftermath &&
         SubPhaseTimer >= (Phase == MatchPhase.GoalScored ? 0.60f : 0.20f));

    /// <summary>Alias for <see cref="DesignatedSetPieceTakerId"/> during stoppage setup.</summary>
    public int? PendingRestartTakerId => DesignatedSetPieceTakerId;

    /// <summary>World-space position where the designated taker sets up (distinct from <see cref="RestartSpot"/>).</summary>
    public Vector3 TakerSetupSpot { get; private set; } = Vector3.Zero;

    /// <summary>Horizontal facing direction the designated taker adopts at <see cref="TakerSetupSpot"/>.</summary>
    public Vector2 TakerSetupFacingXZ { get; private set; } = Vector2.UnitX;

    /// <summary>
    /// Player id prohibited from touching the ball a second time under IFAB double-touch laws
    /// (Laws 13–17) until another active player touches the ball or the next stoppage occurs.
    /// </summary>
    public int? DoubleTouchRestrictedPlayerId { get; private set; }

    /// <summary>Short post-launch self-touch exclusion window guarding against next-tick self-contact.</summary>
    public float DoubleTouchSelfExclusionTimer { get; private set; }

    /// <summary>
    /// Monotonic counter incremented whenever a skip or timeout snap cuts players directly to Ready,
    /// allowing presentation/camera layers to trigger a brief broadcast wipe without polling heuristics.
    /// </summary>
    public int StoppageTransitionCutCount { get; private set; }

    /// <summary>Scorer player id for the active goal aftermath, if attributed.</summary>
    public int? LastGoalScorerId { get; private set; }

    /// <summary>Scoring team for the active goal aftermath, if any.</summary>
    public TeamId? LastGoalScoringTeam { get; private set; }

    /// <summary>Committed command held during <see cref="StoppageSubPhase.RunUp"/>.</summary>
    public FootballerCommand? CommittedRunUpCommand { get; private set; }

    /// <summary>Read-only map of player id to stoppage jog/setup anchor for the active stoppage.</summary>
    public IReadOnlyDictionary<int, Vector3> StoppageAnchors => _stoppageAnchors;

    /// <summary>Builds the lightweight restart/double-touch context passed into locomotion and contact resolution.</summary>
    public RestartExecutionContext BuildExecutionContext() => new(
        SubPhase,
        ActiveRestart,
        DesignatedSetPieceTakerId,
        RestartTeam,
        RestartSpot,
        DoubleTouchRestrictedPlayerId,
        DoubleTouchSelfExclusionTimer,
        GetHomeAttackDirectionX());

    /// <summary>
    /// Deterministic skip cut: while <see cref="CanSkipCurrentStoppage"/> is true, snaps all players
    /// cleanly to their legal <see cref="StoppageSubPhase.Ready"/> positions, spots the ball, clears
    /// residual velocity, increments <see cref="StoppageTransitionCutCount"/>, and enters Ready.
    /// </summary>
    public bool RequestSkipStoppage(IReadOnlyList<FootballerState> players, BallState ball)
    {
        if (!CanSkipCurrentStoppage)
            return false;

        CutToReady(players, ball, incrementCutCount: true);
        return true;
    }

    /// <summary>
    /// Commits the designated taker to a brief deterministic <see cref="StoppageSubPhase.RunUp"/>
    /// before executing <paramref name="command"/> at the ball.
    /// </summary>
    public bool CommitRunUp(int takerId, FootballerCommand command, float durationSeconds = 0.95f)
    {
        if (SubPhase != StoppageSubPhase.Ready || DesignatedSetPieceTakerId != takerId)
            return false;

        CommittedRunUpCommand = command;
        SubPhase = StoppageSubPhase.RunUp;
        SubPhaseTimer = 0f;
        SubPhaseMaxDuration = Math.Clamp(durationSeconds, 0.25f, 1.80f);
        return true;
    }

    /// <summary>Returns the assigned stoppage anchor for a player during TransitionJog, if any.</summary>
    public bool TryGetStoppageAnchor(int playerId, out Vector3 anchor) =>
        _stoppageAnchors.TryGetValue(playerId, out anchor);

    /// <summary>
    /// Stage SP3 in-match opt-in: re-designates an eligible locked human player on the restarting team
    /// as the active set-piece taker during <see cref="StoppageSubPhase.Aftermath"/> or
    /// <see cref="StoppageSubPhase.TransitionJog"/>, recomputing taker setup and team shapes.
    /// Never overrides GK goal kicks unless the requesting player is a goalkeeper.
    /// </summary>
    public bool RequestTakeSetPiece(int playerId, IReadOnlyList<FootballerState> players, BallState ball)
    {
        if (SubPhase is not (StoppageSubPhase.Aftermath or StoppageSubPhase.TransitionJog))
            return false;
        if (ActiveRestart == RestartKind.None)
            return false;

        FootballerState? requester = FindActivePlayer(players, playerId);
        if (requester == null || !SetPieceTakerSelector.CanHumanRequestTakeSetPiece(requester, ActiveRestart, RestartTeam))
            return false;

        DesignatedSetPieceTakerId = requester.Id;
        _restartAwaitingKick = true;
        ComputeSetPieceAnchors(players, ActiveRestart, RestartTeam, RestartSpot);

        if (SubPhase == StoppageSubPhase.TransitionJog)
            UpdateTransitionJogBallState(players, ball);

        return true;
    }

    /// <summary>
    /// Refreshes the shared <see cref="Tactics.TeamJobCoordinator"/> set-piece shape for the active
    /// stoppage (for example right after an authoritative phase reset).
    /// </summary>
    public void RefreshSetPieceShape(IReadOnlyList<FootballerState> players, int tick = 0)
    {
        if (ActiveRestart == RestartKind.None)
            return;
        if (SubPhase is not (StoppageSubPhase.TransitionJog or StoppageSubPhase.Ready or StoppageSubPhase.RunUp))
            return;

        ComputeSetPieceAnchors(players, ActiveRestart, RestartTeam, RestartSpot, tick);
    }

    private void ClearDoubleTouchRestriction()
    {
        DoubleTouchRestrictedPlayerId = null;
        DoubleTouchSelfExclusionTimer = 0f;
    }

    private void ArmDoubleTouchRestriction(int takerId)
    {
        DoubleTouchRestrictedPlayerId = takerId;
        DoubleTouchSelfExclusionTimer = DoubleTouchSelfExclusionSeconds;
    }

    private void TickDoubleTouchTimers(float dt)
    {
        if (DoubleTouchSelfExclusionTimer > 0f)
            DoubleTouchSelfExclusionTimer = MathF.Max(0f, DoubleTouchSelfExclusionTimer - dt);
    }

    private void BeginGoalScoredAftermath(TeamId scoringTeam, int? scorerId)
    {
        RestartTeam = scoringTeam == TeamId.Home ? TeamId.Away : TeamId.Home;
        Phase = MatchPhase.GoalScored;
        LastGoalScorerId = scorerId;
        LastGoalScoringTeam = scoringTeam;
        ActiveRestartIsOffside = false;
        AccumulateStoppageTime(1.60f);
        ClearDoubleTouchRestriction();
        CommittedRunUpCommand = null;

        if (TransitionMode == StoppageTransitionMode.InstantReady)
        {
            PhasePauseTimer = 0.5f;
            SubPhase = StoppageSubPhase.None;
            SubPhaseTimer = 0f;
            SubPhaseMaxDuration = 0f;
            _pendingKickoffFromGoalOrHalfTime = false;
            return;
        }

        PhasePauseTimer = 0f;
        ActiveRestart = RestartKind.Kickoff;
        RestartSpot = new Vector3(0f, _ballRadius, 0f);
        _pendingKickoffFromGoalOrHalfTime = true;
        _pendingJogCeilingSeconds = GoalJogCeilingSeconds;
        _pendingReadyMaxSeconds = ReadyTimeoutKickoffSeconds;
        SubPhase = StoppageSubPhase.Aftermath;
        SubPhaseTimer = 0f;
        SubPhaseMaxDuration = GoalAftermathSeconds;
    }

    private void BeginHalfTimeAftermath()
    {
        Phase = MatchPhase.HalfTime;
        RestartTeam = TeamId.Away;
        LastGoalScorerId = null;
        LastGoalScoringTeam = null;
        ActiveRestartIsOffside = false;
        ClearDoubleTouchRestriction();
        CommittedRunUpCommand = null;

        if (TransitionMode == StoppageTransitionMode.InstantReady)
        {
            PhasePauseTimer = 0.5f;
            SubPhase = StoppageSubPhase.None;
            SubPhaseTimer = 0f;
            SubPhaseMaxDuration = 0f;
            _pendingKickoffFromGoalOrHalfTime = false;
            return;
        }

        PhasePauseTimer = 0f;
        ActiveRestart = RestartKind.Kickoff;
        RestartSpot = new Vector3(0f, _ballRadius, 0f);
        _pendingKickoffFromGoalOrHalfTime = true;
        _pendingJogCeilingSeconds = 0f; // Half-time cuts directly across the interval into kickoff Ready.
        _pendingReadyMaxSeconds = ReadyTimeoutKickoffSeconds;
        SubPhase = StoppageSubPhase.Aftermath;
        SubPhaseTimer = 0f;
        SubPhaseMaxDuration = HalfTimeAftermathSeconds;
    }

    private void StepStoppageSubPhase(IReadOnlyList<FootballerState> players, BallState ball, float dt)
    {
        SubPhaseTimer += dt;

        if (SubPhase == StoppageSubPhase.Aftermath)
        {
            if (SubPhaseTimer >= SubPhaseMaxDuration)
            {
                if (_pendingJogCeilingSeconds <= 0f)
                {
                    CutToReady(players, ball, incrementCutCount: true);
                }
                else
                {
                    EnterTransitionJog(players, ball);
                }
            }
            return;
        }

        if (SubPhase == StoppageSubPhase.TransitionJog)
        {
            // Keep the ball spotted during TransitionJog (or held overhead once throw-in taker arrives).
            UpdateTransitionJogBallState(players, ball);

            if (HasArrivedForReady(players))
            {
                EnterReadyOrganically(players, ball);
                return;
            }

            if (SubPhaseTimer >= SubPhaseMaxDuration)
            {
                CutToReady(players, ball, incrementCutCount: true);
            }
        }
    }

    private void EnterTransitionJog(IReadOnlyList<FootballerState> players, BallState ball)
    {
        if (Phase == MatchPhase.HalfTime)
            TransitionToSecondHalfPeriod();

        if (_pendingKickoffFromGoalOrHalfTime)
        {
            RestartSpot = new Vector3(0f, _ballRadius, 0f);
            ActiveRestart = RestartKind.Kickoff;
            ComputeKickoffAnchorsAndTaker(players, RestartTeam, GetHomeAttackDirectionX());
        }
        else
        {
            ComputeSetPieceAnchors(players, ActiveRestart, RestartTeam, RestartSpot);
        }

        SpotBallForRestart(ball, holdForThrowIn: false);

        SubPhase = StoppageSubPhase.TransitionJog;
        SubPhaseTimer = 0f;
        SubPhaseMaxDuration = _pendingJogCeilingSeconds;
    }

    private void EnterReadyOrganically(IReadOnlyList<FootballerState> players, BallState ball)
    {
        if (Phase == MatchPhase.HalfTime)
            TransitionToSecondHalfPeriod();

        _pendingKickoffFromGoalOrHalfTime = false;
        Phase = Period == MatchPeriod.SecondHalf ? MatchPhase.SecondHalf : MatchPhase.FirstHalf;
        PhasePauseTimer = 0f;
        SubPhase = StoppageSubPhase.Ready;
        SubPhaseTimer = 0f;
        SubPhaseMaxDuration = _pendingReadyMaxSeconds;
        CommittedRunUpCommand = null;

        // Align taker facing and spot/hold the ball without teleporting players who already arrived.
        if (DesignatedSetPieceTakerId is int takerId)
        {
            FootballerState? taker = FindActivePlayer(players, takerId);
            if (taker != null)
            {
                taker.FacingXZ = TakerSetupFacingXZ;
                taker.Velocity = Vector3.Zero;
            }
        }

        SpotBallForRestart(ball, holdForThrowIn: ActiveRestart == RestartKind.ThrowIn);
    }

    private void CutToReady(IReadOnlyList<FootballerState> players, BallState ball, bool incrementCutCount)
    {
        if (Phase == MatchPhase.HalfTime)
            TransitionToSecondHalfPeriod();

        if (_pendingKickoffFromGoalOrHalfTime)
        {
            _pendingKickoffFromGoalOrHalfTime = false;
            Phase = Period == MatchPeriod.SecondHalf ? MatchPhase.SecondHalf : MatchPhase.FirstHalf;
            SetupKickoffPositions(players, ball, RestartTeam, GetHomeAttackDirectionX());
            if (incrementCutCount)
                StoppageTransitionCutCount++;
            return;
        }

        if (_stoppageAnchors.Count == 0)
            ComputeSetPieceAnchors(players, ActiveRestart, RestartTeam, RestartSpot);

        ResetTransientPlayerState(players);
        foreach (var p in players)
        {
            if (!p.IsActiveOnPitch) continue;
            if (_stoppageAnchors.TryGetValue(p.Id, out Vector3 anchor))
            {
                p.Position = anchor;
                p.PreviousPosition = anchor;
            }

            if (DesignatedSetPieceTakerId == p.Id)
            {
                p.FacingXZ = TakerSetupFacingXZ;
            }
            else
            {
                Vector2 toBall = new(RestartSpot.X - p.Position.X, RestartSpot.Z - p.Position.Z);
                if (toBall.LengthSquared() > 1e-4f)
                    p.FacingXZ = Vector2.Normalize(toBall);
            }
        }

        Phase = Period == MatchPeriod.SecondHalf ? MatchPhase.SecondHalf : MatchPhase.FirstHalf;
        PhasePauseTimer = 0f;
        SubPhase = StoppageSubPhase.Ready;
        SubPhaseTimer = 0f;
        SubPhaseMaxDuration = _pendingReadyMaxSeconds;
        CommittedRunUpCommand = null;
        SpotBallForRestart(ball, holdForThrowIn: ActiveRestart == RestartKind.ThrowIn);

        if (incrementCutCount)
            StoppageTransitionCutCount++;
    }

    private void SpotBallForRestart(BallState ball, bool holdForThrowIn)
    {
        ball.Velocity = Vector3.Zero;
        ball.AngularVelocity = Vector3.Zero;
        ball.HeldReleaseDelaySeconds = 0f;
        ball.LastTouchedByTeam = RestartTeam;
        ball.LastTouchedByPlayerId = null;
        ball.LastPlay = BallLastPlay.None;

        if (holdForThrowIn && ActiveRestart == RestartKind.ThrowIn && DesignatedSetPieceTakerId is int takerId)
        {
            ball.HeldByPlayerId = takerId;
            ball.HoldKind = BallHoldKind.ThrowInOverhead;
            ball.Position = new Vector3(
                TakerSetupSpot.X + TakerSetupFacingXZ.X * 0.14f,
                1.98f,
                TakerSetupSpot.Z + TakerSetupFacingXZ.Y * 0.14f);
            ball.PreviousPosition = ball.Position;
        }
        else
        {
            ball.HeldByPlayerId = null;
            ball.HoldKind = BallHoldKind.None;
            ball.Position = RestartSpot;
            ball.PreviousPosition = RestartSpot;
        }
    }

    private void UpdateTransitionJogBallState(IReadOnlyList<FootballerState> players, BallState ball)
    {
        if (ActiveRestart == RestartKind.ThrowIn && DesignatedSetPieceTakerId is int takerId)
        {
            FootballerState? taker = FindActivePlayer(players, takerId);
            if (taker != null &&
                Vector2.Distance(
                    new Vector2(taker.Position.X, taker.Position.Z),
                    new Vector2(TakerSetupSpot.X, TakerSetupSpot.Z)) <= 1.2f)
            {
                ball.HeldByPlayerId = taker.Id;
                ball.HoldKind = BallHoldKind.ThrowInOverhead;
                ball.Position = new Vector3(
                    taker.Position.X + taker.FacingXZ.X * 0.14f,
                    1.98f,
                    taker.Position.Z + taker.FacingXZ.Y * 0.14f);
                ball.PreviousPosition = ball.Position;
                ball.Velocity = Vector3.Zero;
                ball.AngularVelocity = Vector3.Zero;
                return;
            }
        }

        ball.HeldByPlayerId = null;
        ball.HoldKind = BallHoldKind.None;
        ball.Position = RestartSpot;
        ball.PreviousPosition = RestartSpot;
        ball.Velocity = Vector3.Zero;
        ball.AngularVelocity = Vector3.Zero;
    }

    private bool HasArrivedForReady(IReadOnlyList<FootballerState> players)
    {
        if (DesignatedSetPieceTakerId is int takerId)
        {
            FootballerState? taker = FindActivePlayer(players, takerId);
            if (taker != null)
            {
                float takerDist = Vector2.Distance(
                    new Vector2(taker.Position.X, taker.Position.Z),
                    new Vector2(TakerSetupSpot.X, TakerSetupSpot.Z));
                if (takerDist > TakerArrivalRadiusMeters)
                    return false;
            }
        }

        int activeCount = 0;
        int arrivedCount = 0;
        float homeDirX = GetHomeAttackDirectionX();

        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch) continue;
            activeCount++;

            // Zero encroachment violations permitted before transitioning organically to Ready.
            if (IsPlayerEncroaching(p, ActiveRestart, RestartTeam, RestartSpot, DesignatedSetPieceTakerId, homeDirX, _pitch))
                return false;

            if (_stoppageAnchors.TryGetValue(p.Id, out Vector3 anchor))
            {
                float dist = Vector2.Distance(
                    new Vector2(p.Position.X, p.Position.Z),
                    new Vector2(anchor.X, anchor.Z));
                if (dist <= PlayerArrivalRadiusMeters)
                {
                    arrivedCount++;
                }
                else if (p.Role == TacticalRole.Goalkeeper)
                {
                    return false;
                }
            }
            else
            {
                arrivedCount++;
            }
        }

        if (ActiveRestart == RestartKind.ThrowIn && SubPhaseTimer >= 0.8f)
        {
            // Quick throw-in organic readiness: once the taker is at the touchline holding the ball,
            // GKs are settled, and zero opponents are encroaching, enter Ready organically so
            // throw-in receivers can keep darting into their pockets without a timeout cut.
            return true;
        }

        if (ActiveRestart == RestartKind.GoalKick && SubPhaseTimer >= 0.70f)
        {
            // Faster organic goal-kick setup: once the GK taker is set, zero opponents are inside the
            // penalty area, and at least 60% of players have reached their marks, enter Ready without
            // waiting for distant opposite-end runners to finish jogging.
            return activeCount == 0 || (float)arrivedCount / activeCount >= 0.60f;
        }

        return activeCount == 0 || (float)arrivedCount / activeCount >= EarlyArrivalFraction;
    }

    private void ComputeTakerSetup(
        RestartKind restartKind,
        TeamId awardedTeam,
        Vector3 spot,
        FootballerState? taker,
        out Vector3 takerSpot,
        out Vector2 takerFacing)
    {
        float homeDirX = GetHomeAttackDirectionX();
        float attackDirX = awardedTeam == TeamId.Home ? homeDirX : -homeDirX;

        switch (restartKind)
        {
            case RestartKind.ThrowIn:
            {
                float sideSign = spot.Z >= 0f ? 1f : -1f;
                takerSpot = new Vector3(
                    Math.Clamp(spot.X, -_pitch.HalfLength + 1f, _pitch.HalfLength - 1f),
                    0f,
                    sideSign * (_pitch.HalfWidth + 0.55f));
                takerFacing = new Vector2(0f, -sideSign);
                return;
            }

            case RestartKind.CornerKick:
            {
                float signX = spot.X >= 0f ? 1f : -1f;
                float signZ = spot.Z >= 0f ? 1f : -1f;
                Vector2 boxTarget = new(signX * (_pitch.HalfLength - _pitch.PenaltySpotDistance), 0f);
                Vector2 cornerXZ = new(spot.X, spot.Z);
                takerFacing = SimMath.SafeNormalize(boxTarget - cornerXZ, new Vector2(-signX, -signZ));
                // Stand outside the corner arc angled directly toward the penalty area.
                takerSpot = new Vector3(
                    signX * (_pitch.HalfLength + 0.35f),
                    0f,
                    signZ * (_pitch.HalfWidth + 0.35f));
                return;
            }

            case RestartKind.PenaltyKick:
            {
                takerFacing = new Vector2(attackDirX, 0f);
                // 4.2 m behind penalty spot, angled 0.6 m onto the open hip side for a natural run-up.
                float footOffsetSign = taker?.Attributes.PreferredFoot == Footedness.Left ? 1f : -1f;
                float lateralOffset = attackDirX * footOffsetSign * 0.6f;
                takerSpot = new Vector3(spot.X - attackDirX * 4.2f, 0f, lateralOffset);
                return;
            }

            case RestartKind.GoalKick:
            {
                takerFacing = new Vector2(attackDirX, 0f);
                takerSpot = new Vector3(
                    Math.Clamp(spot.X - attackDirX * 1.6f, -_pitch.HalfLength + 0.5f, _pitch.HalfLength - 0.5f),
                    0f,
                    spot.Z);
                return;
            }

            case RestartKind.Kickoff:
            {
                takerFacing = new Vector2(attackDirX, 0f);
                takerSpot = new Vector3(-attackDirX * 0.55f, 0f, 0.15f);
                return;
            }

            default:
            {
                Vector2 oppGoal = new(attackDirX * _pitch.HalfLength, 0f);
                Vector2 spotXZ = new(spot.X, spot.Z);
                takerFacing = SimMath.SafeNormalize(oppGoal - spotXZ, new Vector2(attackDirX, 0f));
                float pullback = SetPieceTakerSelector.IsDirectShotFreeKickZone(spot, attackDirX, _pitch) ? 2.2f : 0.75f;
                takerSpot = new Vector3(
                    Math.Clamp(spot.X - takerFacing.X * pullback, -_pitch.HalfLength + 0.3f, _pitch.HalfLength - 0.3f),
                    0f,
                    Math.Clamp(spot.Z - takerFacing.Y * pullback, -_pitch.HalfWidth + 0.3f, _pitch.HalfWidth - 0.3f));
                return;
            }
        }
    }

    private void ComputeSetPieceAnchors(
        IReadOnlyList<FootballerState> players,
        RestartKind restartKind,
        TeamId awardedTeam,
        Vector3 spot,
        int tick = 0)
    {
        FootballerState? taker = DesignatedSetPieceTakerId is int id ? FindActivePlayer(players, id) : null;
        ComputeTakerSetup(restartKind, awardedTeam, spot, taker, out Vector3 takerSpot, out Vector2 takerFacing);
        TakerSetupSpot = takerSpot;
        TakerSetupFacingXZ = takerFacing;

        Tactics.TeamJobCoordinator coordinator = _setPieceJobCoordinator ?? _fallbackSetPieceJobs;
        coordinator.AssignSetPieceShape(
            players,
            restartKind,
            awardedTeam,
            spot,
            DesignatedSetPieceTakerId,
            takerSpot,
            GetHomeAttackDirectionX(),
            _homeProfile,
            _awayProfile,
            tick,
            _stoppageAnchors);
    }

    private void ComputeKickoffAnchorsAndTaker(
        IReadOnlyList<FootballerState> players,
        TeamId kickoffTeam,
        float homeAttackDirX)
    {
        FootballerState? taker = SetPieceTakerSelector.SelectTaker(
            RestartKind.Kickoff, kickoffTeam, RestartSpot, players, homeAttackDirX, _pitch,
            _humanPlayerId, _humanSetPiecePreference);
        DesignatedSetPieceTakerId = taker?.Id;
        _restartAwaitingKick = DesignatedSetPieceTakerId.HasValue;

        ComputeSetPieceAnchors(players, RestartKind.Kickoff, kickoffTeam, RestartSpot);
    }

    private void GetStoppageBudgets(
        RestartKind restartKind,
        TeamId awardedTeam,
        Vector3 spot,
        out float aftermathSeconds,
        out float jogCeilingSeconds,
        out float readyMaxSeconds)
    {
        switch (restartKind)
        {
            case RestartKind.ThrowIn:
                aftermathSeconds = ThrowInAftermathSeconds;
                jogCeilingSeconds = ThrowInJogCeilingSeconds;
                readyMaxSeconds = ReadyTimeoutThrowInSeconds;
                return;

            case RestartKind.CornerKick:
                aftermathSeconds = CornerAftermathSeconds;
                jogCeilingSeconds = CornerJogCeilingSeconds;
                readyMaxSeconds = ReadyTimeoutCornerSeconds;
                return;

            case RestartKind.GoalKick:
                aftermathSeconds = GoalKickAftermathSeconds;
                jogCeilingSeconds = GoalKickJogCeilingSeconds;
                readyMaxSeconds = ReadyTimeoutGoalKickSeconds;
                return;

            case RestartKind.PenaltyKick:
                aftermathSeconds = PenaltyAftermathSeconds;
                jogCeilingSeconds = PenaltyJogCeilingSeconds;
                readyMaxSeconds = ReadyTimeoutPenaltySeconds;
                return;

            case RestartKind.FreeKick:
            case RestartKind.IndirectFreeKick:
            {
                float homeDirX = GetHomeAttackDirectionX();
                float attackDirX = awardedTeam == TeamId.Home ? homeDirX : -homeDirX;
                float oppGoalX = attackDirX * _pitch.HalfLength;
                float distToOppGoal = Vector2.Distance(new Vector2(spot.X, spot.Z), new Vector2(oppGoalX, 0f));
                if (distToOppGoal <= 34.0f)
                {
                    aftermathSeconds = DirectFreeKickAftermathSeconds;
                    jogCeilingSeconds = DirectFreeKickJogCeilingSeconds;
                    readyMaxSeconds = ReadyTimeoutDirectFkSeconds;
                }
                else
                {
                    aftermathSeconds = DeepFreeKickAftermathSeconds;
                    jogCeilingSeconds = DeepFreeKickJogCeilingSeconds;
                    readyMaxSeconds = ReadyTimeoutDeepFkSeconds;
                }
                return;
            }

            default:
                aftermathSeconds = 0.50f;
                jogCeilingSeconds = 3.0f;
                readyMaxSeconds = ReadyTimeoutKickoffSeconds;
                return;
        }
    }

    /// <summary>
    /// Authoritative SP2 encroachment test for a single player against the active restart's IFAB laws.
    /// </summary>
    public static bool IsPlayerEncroaching(
        FootballerState player,
        RestartKind restartKind,
        TeamId restartTeam,
        Vector3 restartSpot,
        int? designatedTakerId,
        float homeAttackDirX,
        PitchDimensions pitch)
    {
        if (restartKind == RestartKind.None || designatedTakerId == player.Id)
            return false;

        Vector3 legal = ClampToLegalStoppagePosition(
            player.Position, player.Team, player.Role, player.Id,
            restartKind, restartTeam, restartSpot, designatedTakerId, homeAttackDirX, pitch);

        return Vector2.DistanceSquared(
            new Vector2(player.Position.X, player.Position.Z),
            new Vector2(legal.X, legal.Z)) > 0.02f;
    }

    /// <summary>
    /// Authoritative SP2 encroachment clamp shared by <see cref="MatchRulesEngine"/> (anchors/snap) and
    /// <see cref="Locomotion.FootballerExecutionSystem"/> (per-tick hard positional clamp in Ready/RunUp
    /// for both AI and locked human players).
    /// </summary>
    public static Vector3 ClampToLegalStoppagePosition(
        Vector3 position,
        TeamId playerTeam,
        TacticalRole role,
        int playerId,
        RestartKind restartKind,
        TeamId restartTeam,
        Vector3 restartSpot,
        int? designatedTakerId,
        float homeAttackDirX,
        PitchDimensions pitch)
    {
        if (restartKind == RestartKind.None || designatedTakerId == playerId)
            return position;

        bool isOpponent = playerTeam != restartTeam;
        float x = position.X;
        float z = position.Z;

        switch (restartKind)
        {
            case RestartKind.ThrowIn:
            {
                if (!isOpponent) return position;
                // IFAB Law 15: opponents must stand at least 2.0 m from the throw-in spot.
                const float minDist = 2.05f;
                PushOutsideCircle(ref x, ref z, restartSpot.X, restartSpot.Z, minDist, pitch);
                return new Vector3(x, position.Y, z);
            }

            case RestartKind.CornerKick:
            case RestartKind.FreeKick:
            case RestartKind.IndirectFreeKick:
            {
                if (!isOpponent) return position;
                // IFAB Laws 13 & 17: opponents must remain at least 9.15 m from the ball (9.25 m buffer).
                const float minDist = 9.25f;
                PushOutsideCircle(ref x, ref z, restartSpot.X, restartSpot.Z, minDist, pitch);
                return new Vector3(x, position.Y, z);
            }

            case RestartKind.Kickoff:
            {
                // IFAB Law 8: every player in their own half; opponents outside the 9.15 m centre circle.
                float ownHalfSign = playerTeam == TeamId.Home ? -homeAttackDirX : homeAttackDirX;
                if (ownHalfSign > 0f && x < 0.20f) x = 0.20f;
                if (ownHalfSign < 0f && x > -0.20f) x = -0.20f;

                if (isOpponent)
                {
                    const float minDist = 9.20f;
                    Vector2 v = new(x, z);
                    float d = v.Length();
                    if (d < minDist)
                    {
                        Vector2 dir = d > 1e-4f ? v / d : new Vector2(ownHalfSign, 0f);
                        if (dir.X * ownHalfSign < 0f) dir.X = MathF.Abs(dir.X) * ownHalfSign;
                        dir = SimMath.SafeNormalize(dir, new Vector2(ownHalfSign, 0f));
                        x = Math.Clamp(dir.X * minDist, -pitch.HalfLength, pitch.HalfLength);
                        z = Math.Clamp(dir.Y * minDist, -pitch.HalfWidth, pitch.HalfWidth);
                    }
                }
                return new Vector3(x, position.Y, z);
            }

            case RestartKind.GoalKick:
            {
                if (!isOpponent) return position;
                // IFAB Law 16: opponents must remain outside the restarting team's penalty area.
                float restartOwnGoalX = restartTeam == TeamId.Home
                    ? -homeAttackDirX * pitch.HalfLength
                    : homeAttackDirX * pitch.HalfLength;
                PushOutsidePenaltyArea(ref x, ref z, restartOwnGoalX, pitch);
                return new Vector3(x, position.Y, z);
            }

            case RestartKind.PenaltyKick:
            {
                float defendingOwnGoalX = restartTeam == TeamId.Home
                    ? homeAttackDirX * pitch.HalfLength
                    : -homeAttackDirX * pitch.HalfLength;

                // IFAB Law 14: defending goalkeeper constrained to the goal line until the ball is struck.
                if (isOpponent && role == TacticalRole.Goalkeeper)
                {
                    float clampedGkX = Math.Clamp(x, defendingOwnGoalX - 0.35f, defendingOwnGoalX + 0.35f);
                    clampedGkX = Math.Clamp(clampedGkX, -pitch.HalfLength, pitch.HalfLength);
                    float clampedGkZ = Math.Clamp(z, -pitch.HalfGoalWidth + 0.25f, pitch.HalfGoalWidth - 0.25f);
                    return new Vector3(clampedGkX, position.Y, clampedGkZ);
                }

                // All other 20 players must be outside the penalty area AND outside the 9.15 m penalty arc.
                PushOutsidePenaltyArea(ref x, ref z, defendingOwnGoalX, pitch);
                PushOutsideCircle(ref x, ref z, restartSpot.X, restartSpot.Z, 9.25f, pitch);
                // Re-verify penalty area in case circle push nudged them onto the box line.
                PushOutsidePenaltyArea(ref x, ref z, defendingOwnGoalX, pitch);
                return new Vector3(x, position.Y, z);
            }

            default:
                return position;
        }
    }

    private static void PushOutsideCircle(
        ref float x, ref float z, float cx, float cz, float radius, PitchDimensions pitch)
    {
        Vector2 diff = new(x - cx, z - cz);
        float d = diff.Length();
        if (d >= radius) return;

        // Deterministic fallback toward pitch centre if coincident with the spot.
        Vector2 pushDir = d > 1e-4f
            ? diff / d
            : SimMath.SafeNormalize(new Vector2(-cx, -cz), new Vector2(0f, cz >= 0f ? -1f : 1f));

        Vector2 pushed = new Vector2(cx, cz) + pushDir * (radius + 0.05f);
        x = Math.Clamp(pushed.X, -pitch.HalfLength + 0.2f, pitch.HalfLength - 0.2f);
        z = Math.Clamp(pushed.Y, -pitch.HalfWidth + 0.2f, pitch.HalfWidth - 0.2f);

        // If clamping against the touchline/goal line left the player inside the circle,
        // push strictly toward the pitch centre along the inward vector.
        Vector2 recheck = new(x - cx, z - cz);
        if (recheck.Length() < radius)
        {
            Vector2 inward = SimMath.SafeNormalize(new Vector2(-cx, -cz), new Vector2(-MathF.Sign(cx), -MathF.Sign(cz)));
            pushed = new Vector2(cx, cz) + inward * (radius + 0.10f);
            x = Math.Clamp(pushed.X, -pitch.HalfLength + 0.2f, pitch.HalfLength - 0.2f);
            z = Math.Clamp(pushed.Y, -pitch.HalfWidth + 0.2f, pitch.HalfWidth - 0.2f);
        }
    }

    private static void PushOutsidePenaltyArea(ref float x, ref float z, float goalLineX, PitchDimensions pitch)
    {
        float halfBoxW = pitch.PenaltyAreaWidth * 0.5f + 0.25f;
        float boxDepth = pitch.PenaltyAreaLength + 0.25f;
        float distFromGoalLine = MathF.Abs(x - goalLineX);

        if (distFromGoalLine >= boxDepth || MathF.Abs(z) >= halfBoxW)
            return;

        float outwardSign = goalLineX >= 0f ? -1f : 1f;
        float distToFront = boxDepth - distFromGoalLine;
        float distToSide = halfBoxW - MathF.Abs(z);

        if (distToFront <= distToSide)
        {
            x = goalLineX + outwardSign * boxDepth;
        }
        else
        {
            float zSign = z >= 0f ? 1f : -1f;
            z = Math.Clamp(zSign * halfBoxW, -pitch.HalfWidth + 0.2f, pitch.HalfWidth - 0.2f);
        }
    }

    private static FootballerState? FindActivePlayer(IReadOnlyList<FootballerState> players, int playerId)
    {
        for (int i = 0; i < players.Count; i++)
        {
            if (players[i].Id == playerId && players[i].IsActiveOnPitch)
                return players[i];
        }
        return null;
    }
}
