using System;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Physics;
using FootballSim.Locomotion;

namespace FootballSim.Input;

public sealed partial class HumanInputController
{
    private const float ThrowInLateralShimmyMaxMeters = 1.50f;
    private const float ThrowInTeammateConeMaxDist = 24.0f;

    private float _setPieceCurve01;
    private float _setPieceElevation01 = 0.5f;
    private bool _setPieceAimInitialized;
    private RestartKind _initializedRestartKind = RestartKind.None;

    /// <summary>
    /// Stage SP5: true when the locked human is the designated set-piece taker and the stoppage is in
    /// <see cref="StoppageSubPhase.Ready"/> or <see cref="StoppageSubPhase.RunUp"/>.
    /// </summary>
    public bool IsInSetPieceControlMode { get; private set; }

    /// <summary>Stage SP5/SP6: true once set-piece aim has been initialized for the active restart kind.</summary>
    public bool IsSetPieceAimInitialized => _setPieceAimInitialized;

    /// <summary>Stage SP5: resolved world-space XZ aim direction for the active set piece (read by reticles/camera).</summary>
    public Vector2 SetPieceAimDirectionXZ { get; private set; } = new(1f, 0f);

    /// <summary>Stage SP5: world-space XZ landing/target point for corners, free kicks, penalties, and throw-ins.</summary>
    public Vector2? SetPieceTargetPointXZ { get; private set; }

    /// <summary>Stage SP5: teammate currently highlighted inside the set-piece aim cone (throw-ins / corners).</summary>
    public int? SetPieceHighlightedTeammateId { get; private set; }

    /// <summary>Stage SP5: manual curve spin in [-1, +1] applied to curled free kicks, corners, and penalties.</summary>
    public float SetPieceCurve01
    {
        get => _setPieceCurve01;
        set => _setPieceCurve01 = Math.Clamp(value, -1f, 1f);
    }

    /// <summary>Stage SP5: manual elevation preference in [0, 1] for lofted vs. driven corners and free kicks.</summary>
    public float SetPieceElevation01
    {
        get => _setPieceElevation01;
        set => _setPieceElevation01 = Math.Clamp(value, 0f, 1f);
    }

    /// <summary>Stage SP5: one-shot skip-stoppage request polled once per tick by <c>MatchSimulationEngine</c>.</summary>
    public bool PendingSkipStoppage { get; private set; }

    /// <summary>Stage SP5: one-shot take-set-piece opt-in request polled once per tick by <c>MatchSimulationEngine</c>.</summary>
    public bool PendingTakeSetPieceRequest { get; private set; }

    /// <summary>Stage SP5: last observed skippable state (used by Godot input reader / HUD).</summary>
    public bool LastCanSkipStoppage { get; private set; }

    /// <summary>Stage SP5: true when the locked human may currently opt in to take the active set piece.</summary>
    public bool LastCanTakeSetPiece { get; private set; }

    /// <summary>Stage SP5: last observed stoppage sub-phase.</summary>
    public StoppageSubPhase LastStoppageSubPhase { get; private set; } = StoppageSubPhase.None;

    /// <summary>Stage SP5: last observed active restart kind.</summary>
    public RestartKind LastActiveRestart { get; private set; } = RestartKind.None;

    /// <summary>Queues a deterministic skip-stoppage request for the next engine tick.</summary>
    public void RequestSkipStoppage() => PendingSkipStoppage = true;

    /// <summary>Consumes a pending skip-stoppage request once (called by <c>MatchSimulationEngine.StepTick</c>).</summary>
    public bool ConsumePendingSkipStoppage()
    {
        if (!PendingSkipStoppage) return false;
        PendingSkipStoppage = false;
        return true;
    }

    /// <summary>Queues a deterministic request to designate this locked human as the active set-piece taker.</summary>
    public void RequestTakeSetPiece() => PendingTakeSetPieceRequest = true;

    /// <summary>Consumes a pending take-set-piece request once (called by <c>MatchSimulationEngine.StepTick</c>).</summary>
    public bool ConsumePendingTakeSetPieceRequest()
    {
        if (!PendingTakeSetPieceRequest) return false;
        PendingTakeSetPieceRequest = false;
        return true;
    }

    /// <summary>Adjusts <see cref="SetPieceCurve01"/> smoothly within [-1, +1].</summary>
    public void AdjustSetPieceCurve(float delta) =>
        _setPieceCurve01 = Math.Clamp(_setPieceCurve01 + delta, -1f, 1f);

    /// <summary>Adjusts <see cref="SetPieceElevation01"/> smoothly within [0, 1].</summary>
    public void AdjustSetPieceElevation(float delta) =>
        _setPieceElevation01 = Math.Clamp(_setPieceElevation01 + delta, 0f, 1f);

    /// <summary>
    /// Stage SP5: zero-allocation locomotion tick for the locked human during
    /// <see cref="StoppageSubPhase.Aftermath"/> and <see cref="StoppageSubPhase.TransitionJog"/>.
    /// Keeps movement responsive and updates stoppage UI flags without consuming RNG or firing kicks.
    /// </summary>
    public FootballerCommand DecideStoppageJog(
        FootballerState self,
        StoppageSubPhase subPhase,
        RestartKind activeRestart,
        TeamId restartTeam,
        Vector3 restartSpot,
        bool canSkipStoppage,
        bool isDesignatedTaker,
        float dt)
    {
        if (IsSpectatorMode)
            return FootballerCommand.Idle;

        _bufferedKickTimer = MathF.Max(0f, _bufferedKickTimer - dt);
        _bufferedTackleTimer = MathF.Max(0f, _bufferedTackleTimer - dt);
        _bufferedDribbleTimer = MathF.Max(0f, _bufferedDribbleTimer - dt);
        Communication.TickCallForPassTimer(dt);
        Communication.TickDirectiveTimer(dt);

        LastStoppageSubPhase = subPhase;
        LastActiveRestart = activeRestart;
        LastCanSkipStoppage = canSkipStoppage;
        LastCanTakeSetPiece = !isDesignatedTaker &&
                              subPhase is StoppageSubPhase.Aftermath or StoppageSubPhase.TransitionJog &&
                              activeRestart != RestartKind.None &&
                              restartTeam == self.Team &&
                              (activeRestart != RestartKind.GoalKick || self.Role == TacticalRole.Goalkeeper);

        if (IsInSetPieceControlMode)
            ResetSetPieceAimState();
        IsInSetPieceControlMode = false;
        HasBallAtFeet = false;

        _lastSelfXZ = new Vector2(self.Position.X, self.Position.Z);
        if (self.FacingXZ.LengthSquared() > 1e-4f)
            LastSelfFacingXZ = Vector2.Normalize(self.FacingXZ);

        Vector2 moveDir = MoveStickXZ.LengthSquared() > 1f ? Vector2.Normalize(MoveStickXZ) : MoveStickXZ;
        Vector2 faceDir = moveDir.LengthSquared() > 1e-4f
            ? Vector2.Normalize(moveDir)
            : (restartSpot != Vector3.Zero
                ? SimMath.SafeNormalize(new Vector2(restartSpot.X - self.Position.X, restartSpot.Z - self.Position.Z), LastSelfFacingXZ)
                : LastSelfFacingXZ);

        return new FootballerCommand(
            DesiredMoveDirectionXZ: moveDir,
            DesiredFacingDirectionXZ: faceDir,
            Sprint: SprintHeld,
            ShieldBall: false,
            RequestTackle: false,
            RequestJumpHeader: false,
            RequestKeeperDive: false,
            KeeperDiveDirection: Vector3.Zero,
            KickType: KickIntentType.None,
            KickAimDirectionXZ: Vector3.Zero,
            KickPower01: 0f,
            RequestedCurveSpin: 0f);
    }

    private void ResetSetPieceAimState()
    {
        if (!IsInSetPieceControlMode && !_setPieceAimInitialized)
            return;

        IsInSetPieceControlMode = false;
        _setPieceAimInitialized = false;
        _initializedRestartKind = RestartKind.None;
        _setPieceCurve01 = 0f;
        _setPieceElevation01 = 0.5f;
        SetPieceTargetPointXZ = null;
        SetPieceHighlightedTeammateId = null;
    }

    private FootballerCommand DecideSetPieceTaker(
        in FootballerObservation obs,
        float dt,
        Vector2 selfXZ,
        Vector2 ballXZ,
        Vector2 moveDir,
        bool immediateKick)
    {
        RestartKind kind = obs.TacticalContext.Restart.Kind;
        if (_initializedRestartKind != kind)
        {
            _setPieceAimInitialized = false;
            _initializedRestartKind = kind;
            SetPieceTargetPointXZ = null;
            SetPieceHighlightedTeammateId = null;
        }

        // Gamepad shared Cross/Tackle button must act as Cross when human is taking a set piece.
        HasBallAtFeet = true;
        IsInSetPieceControlMode = true;

        // During RunUp, the engine drives the approach sprint and fires CommittedRunUpCommand on reach.
        if (obs.StoppageSubPhase == StoppageSubPhase.RunUp)
        {
            Vector2 runFace = SimMath.SafeNormalize(SetPieceAimDirectionXZ, obs.SelfFacingXZ);
            return new FootballerCommand(
                Vector2.Zero, runFace, false, false, false, false, false, Vector3.Zero,
                KickIntentType.None, new Vector3(runFace.X, 0f, runFace.Y), 0f, 0f);
        }

        // Honour Call Short / Send Run directives while setting up a throw-in, corner, or free kick.
        if (_pendingTeammateDirective != HumanTeammateDirectiveKind.None)
        {
            HumanTeammateDirectiveKind directive = _pendingTeammateDirective;
            _pendingTeammateDirective = HumanTeammateDirectiveKind.None;
            Vector2 probeDir = SetPieceAimDirectionXZ.LengthSquared() > 1e-4f
                ? SetPieceAimDirectionXZ
                : new Vector2(obs.AttackingDirectionX, 0f);
            if (TryFindTeammateForDirective(obs, selfXZ, probeDir, out int targetMateId) ||
                TryFindNearestTeammate(obs, selfXZ, out targetMateId))
            {
                Communication.IssueTeammateDirective(obs.SelfTeam, targetMateId, directive, 3.0f);
            }
        }

        bool hasKick = _bufferedKick != KickIntentType.None && (obs.AvailableToKick || immediateKick);
        KickIntentType requestedKick = hasKick ? _bufferedKick : KickIntentType.None;
        float chargedPower01 = _bufferedPower01;

        Vector2 desiredMove = Vector2.Zero;
        Vector2 desiredFace = obs.SelfFacingXZ;
        KickIntentType activeKick = KickIntentType.None;
        Vector2 kickAimXZ = SetPieceAimDirectionXZ;
        float kickPower01 = chargedPower01;
        float curveSpin = 0f;
        int? intendedReceiverId = null;

        switch (kind)
        {
            case RestartKind.ThrowIn:
                ResolveHumanThrowIn(
                    obs, selfXZ, ballXZ, moveDir, requestedKick, chargedPower01,
                    out desiredMove, out desiredFace, out activeKick, out kickAimXZ, out kickPower01, out intendedReceiverId);
                break;

            case RestartKind.CornerKick:
                ResolveHumanCornerKick(
                    obs, dt, selfXZ, ballXZ, moveDir, requestedKick, chargedPower01,
                    out desiredFace, out activeKick, out kickAimXZ, out kickPower01, out curveSpin, out intendedReceiverId);
                break;

            case RestartKind.FreeKick:
            case RestartKind.IndirectFreeKick:
                ResolveHumanFreeKick(
                    obs, dt, selfXZ, ballXZ, moveDir, requestedKick, chargedPower01,
                    out desiredFace, out activeKick, out kickAimXZ, out kickPower01, out curveSpin, out intendedReceiverId);
                break;

            case RestartKind.PenaltyKick:
                ResolveHumanPenaltyKick(
                    obs, ballXZ, moveDir, requestedKick, chargedPower01,
                    out desiredFace, out activeKick, out kickAimXZ, out kickPower01, out curveSpin);
                break;

            case RestartKind.GoalKick:
                ResolveHumanGoalKick(
                    obs, selfXZ, ballXZ, moveDir, requestedKick, chargedPower01,
                    out desiredFace, out activeKick, out kickAimXZ, out kickPower01, out intendedReceiverId);
                break;

            case RestartKind.Kickoff:
            default:
                ResolveHumanKickoff(
                    obs, selfXZ, ballXZ, moveDir, requestedKick, chargedPower01,
                    out desiredFace, out activeKick, out kickAimXZ, out kickPower01, out intendedReceiverId);
                break;
        }

        _setPieceAimInitialized = true;
        LastResolvedAimDirectionXZ = SetPieceAimDirectionXZ;

        if (activeKick != KickIntentType.None)
        {
            _bufferedKick = KickIntentType.None;
            _bufferedKickTimer = 0f;
            _bufferedThreadedThrough = false;
            _bufferedCrossVariant = false;
            _bufferedOneTwo = false;
        }

        return new FootballerCommand(
            DesiredMoveDirectionXZ: desiredMove,
            DesiredFacingDirectionXZ: SimMath.SafeNormalize(desiredFace, SetPieceAimDirectionXZ),
            Sprint: false,
            ShieldBall: false,
            RequestTackle: false,
            RequestJumpHeader: false,
            RequestKeeperDive: false,
            KeeperDiveDirection: Vector3.Zero,
            KickType: activeKick,
            KickAimDirectionXZ: new Vector3(kickAimXZ.X, 0f, kickAimXZ.Y),
            KickPower01: activeKick != KickIntentType.None ? Math.Clamp(kickPower01, 0.22f, 0.98f) : 0f,
            RequestedCurveSpin: curveSpin)
        {
            IntendedReceiverId = intendedReceiverId
        };
    }

    private void ResolveHumanThrowIn(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 ballXZ,
        Vector2 moveDir,
        KickIntentType requestedKick,
        float chargedPower01,
        out Vector2 desiredMove,
        out Vector2 desiredFace,
        out KickIntentType activeKick,
        out Vector2 kickAimXZ,
        out float kickPower01,
        out int? intendedReceiverId)
    {
        Vector2 spotXZ = obs.RestartSpot != Vector3.Zero
            ? new Vector2(obs.RestartSpot.X, obs.RestartSpot.Z)
            : ballXZ;
        float touchlineSignZ = MathF.Abs(spotXZ.Y) > 1.0f
            ? MathF.Sign(spotXZ.Y)
            : (selfXZ.Y >= 0f ? 1f : -1f);
        Vector2 defaultInward = new(obs.AttackingDirectionX * 0.35f, -touchlineSignZ);

        Vector2 rawAim;
        if (AimPointXZ is Vector2 mousePt && Vector2.Distance(mousePt, selfXZ) > 0.50f)
            rawAim = mousePt - selfXZ;
        else if (moveDir.LengthSquared() > 0.04f)
            rawAim = moveDir;
        else if (_bufferedAimDirectionXZ.LengthSquared() > 0.04f)
            rawAim = _bufferedAimDirectionXZ;
        else
            rawAim = _setPieceAimInitialized ? SetPieceAimDirectionXZ : defaultInward;

        Vector2 inwardAim = ThrowInLaunchModel.ClampInwardAim(rawAim, touchlineSignZ);
        SetPieceAimDirectionXZ = inwardAim;

        // Highlight the best teammate inside the inward throw-in aim cone.
        PerceivedEntity? coneMate = FindTeammateInCone(obs, selfXZ, inwardAim, ThrowInTeammateConeMaxDist, 0.55f);
        SetPieceHighlightedTeammateId = coneMate?.PlayerId;
        SetPieceTargetPointXZ = coneMate is PerceivedEntity highlighted
            ? new Vector2(highlighted.EstimatedPosition.X, highlighted.EstimatedPosition.Z)
            : selfXZ + inwardAim * 11.0f;

        // Legal lateral shimmy along the touchline within +/- 1.5 m of RestartSpot.X.
        desiredMove = Vector2.Zero;
        if (MathF.Abs(moveDir.X) > 0.12f && MathF.Abs(moveDir.Y) < 0.70f)
        {
            float dxFromSpot = selfXZ.X - spotXZ.X;
            bool blockedRight = moveDir.X > 0f && dxFromSpot >= ThrowInLateralShimmyMaxMeters - 0.05f;
            bool blockedLeft = moveDir.X < 0f && dxFromSpot <= -(ThrowInLateralShimmyMaxMeters - 0.05f);
            if (!blockedRight && !blockedLeft)
                desiredMove = new Vector2(moveDir.X * 0.55f, 0f);
        }

        desiredFace = inwardAim;
        activeKick = KickIntentType.None;
        kickAimXZ = inwardAim;
        kickPower01 = chargedPower01;
        intendedReceiverId = null;

        if (requestedKick == KickIntentType.None)
            return;

        // Throw-ins ALWAYS emit KickIntentType.ThrowIn with strictly inward-clamped aim.
        activeKick = KickIntentType.ThrowIn;
        bool isLongThrow = requestedKick is KickIntentType.Cross or KickIntentType.ThroughPass
            or KickIntentType.LobbedThroughPass or KickIntentType.Shot;

        if (!isLongThrow && coneMate is PerceivedEntity targetMate)
        {
            Vector2 mateXZ = new(targetMate.EstimatedPosition.X, targetMate.EstimatedPosition.Z);
            float dist = Vector2.Distance(selfXZ, mateXZ);
            float solvedPower = ThrowInLaunchModel.SolvePowerForDistance(dist, obs.SelfAttributes.Strength01, obs.SelfAttributes.HeightMeters);
            kickAimXZ = ThrowInLaunchModel.ClampInwardAim(mateXZ - selfXZ, touchlineSignZ);
            kickPower01 = Math.Clamp(solvedPower * 0.75f + chargedPower01 * 0.25f, 0.22f, 0.92f);
            intendedReceiverId = targetMate.PlayerId;
        }
        else if (isLongThrow)
        {
            kickAimXZ = inwardAim;
            kickPower01 = Math.Clamp(0.55f + chargedPower01 * 0.43f, 0.55f, 0.98f);
            intendedReceiverId = coneMate?.PlayerId;
        }
        else
        {
            kickAimXZ = inwardAim;
            kickPower01 = Math.Clamp(0.24f + chargedPower01 * 0.52f, 0.22f, 0.80f);
        }
    }

    private void ResolveHumanCornerKick(
        in FootballerObservation obs,
        float dt,
        Vector2 selfXZ,
        Vector2 ballXZ,
        Vector2 moveDir,
        KickIntentType requestedKick,
        float chargedPower01,
        out Vector2 desiredFace,
        out KickIntentType activeKick,
        out Vector2 kickAimXZ,
        out float kickPower01,
        out float curveSpin,
        out int? intendedReceiverId)
    {
        float attackDirX = obs.AttackingDirectionX;
        float oppGoalX = attackDirX * _pitch.HalfLength;
        Vector2 defaultTarget = new(oppGoalX - attackDirX * 10.5f, 0f);

        Vector2 targetXZ;
        if (AimPointXZ is Vector2 mousePt)
        {
            targetXZ = ClampToPitch(mousePt, 1.0f);
        }
        else
        {
            targetXZ = _setPieceAimInitialized && SetPieceTargetPointXZ.HasValue
                ? SetPieceTargetPointXZ.Value
                : defaultTarget;
            if (moveDir.LengthSquared() > 0.04f)
            {
                targetXZ += moveDir * (14.0f * dt);
                targetXZ = ClampToAttackingHalf(targetXZ, attackDirX);
            }
        }

        SetPieceTargetPointXZ = targetXZ;
        Vector2 aimDir = SimMath.SafeNormalize(
            targetXZ - ballXZ,
            SimMath.SafeNormalize(defaultTarget - ballXZ, new Vector2(-attackDirX, 0f)));
        SetPieceAimDirectionXZ = aimDir;

        PerceivedEntity? nearTargetMate = FindTeammateNearPoint(obs, targetXZ, 6.5f);
        SetPieceHighlightedTeammateId = nearTargetMate?.PlayerId;

        desiredFace = aimDir;
        activeKick = KickIntentType.None;
        kickAimXZ = aimDir;
        kickPower01 = chargedPower01;
        curveSpin = 0f;
        intendedReceiverId = null;

        if (requestedKick == KickIntentType.None)
            return;

        if (requestedKick is KickIntentType.GroundPass or KickIntentType.DrivenPass)
        {
            activeKick = FinesseModifierHeld ? KickIntentType.DrivenPass : KickIntentType.GroundPass;
            if (TryFindPassToFeetTarget(obs, selfXZ, aimDir, chargedPower01, activeKick,
                    out Vector2 assistedDir, out float assistedPower, out int receiverId))
            {
                kickAimXZ = assistedDir;
                kickPower01 = assistedPower;
                intendedReceiverId = receiverId;
            }
            else if (TryFindNearestTeammate(obs, selfXZ, out int shortId, out Vector2 shortXZ) &&
                     Vector2.Distance(selfXZ, shortXZ) <= 22.0f)
            {
                kickAimXZ = SimMath.SafeNormalize(shortXZ - ballXZ, aimDir);
                kickPower01 = Math.Clamp(0.32f + Vector2.Distance(ballXZ, shortXZ) * 0.022f, 0.30f, 0.72f);
                intendedReceiverId = shortId;
            }
            return;
        }

        // Whipped corner delivery into the box (Cross / Lob / Through / Shot).
        activeKick = KickIntentType.Cross;
        kickAimXZ = aimDir;
        float dist = Vector2.Distance(ballXZ, targetXZ);
        if (RaisedPassModel.Default.TryPowerForLanding(
                RaisedPassProfile.Cross, dist, out float solvedPower, out _, out _))
        {
            kickPower01 = Math.Clamp(solvedPower * 0.65f + chargedPower01 * 0.35f, 0.35f, 0.96f);
        }
        else
        {
            kickPower01 = Math.Clamp(0.45f + chargedPower01 * 0.50f, 0.45f, 0.96f);
        }

        if (MathF.Abs(_setPieceCurve01) > 0.02f)
        {
            curveSpin = _setPieceCurve01;
        }
        else
        {
            // Natural corner whip: inswinger bends toward the goal line; outswinger bends away.
            float cornerSignZ = ballXZ.Y >= 0f ? 1f : -1f;
            float inswingSign = -cornerSignZ * attackDirX;
            bool preferInswing = FinesseModifierHeld ||
                                 (cornerSignZ > 0f && obs.SelfAttributes.PreferredFoot == Footedness.Left) ||
                                 (cornerSignZ < 0f && obs.SelfAttributes.PreferredFoot == Footedness.Right);
            curveSpin = preferInswing ? inswingSign * 0.75f : -inswingSign * 0.55f;
        }
        intendedReceiverId = nearTargetMate?.PlayerId;
    }

    private void ResolveHumanFreeKick(
        in FootballerObservation obs,
        float dt,
        Vector2 selfXZ,
        Vector2 ballXZ,
        Vector2 moveDir,
        KickIntentType requestedKick,
        float chargedPower01,
        out Vector2 desiredFace,
        out KickIntentType activeKick,
        out Vector2 kickAimXZ,
        out float kickPower01,
        out float curveSpin,
        out int? intendedReceiverId)
    {
        float attackDirX = obs.AttackingDirectionX;
        float oppGoalX = attackDirX * _pitch.HalfLength;
        Vector2 oppGoalCenter = new(oppGoalX, 0f);
        float distToGoal = Vector2.Distance(ballXZ, oppGoalCenter);
        Vector2 defaultTarget = distToGoal <= 32.0f
            ? oppGoalCenter
            : new Vector2(oppGoalX - attackDirX * 12.0f, 0f);

        Vector2 targetXZ;
        if (AimPointXZ is Vector2 mousePt)
        {
            targetXZ = ClampToPitch(mousePt, 0.0f);
        }
        else
        {
            targetXZ = _setPieceAimInitialized && SetPieceTargetPointXZ.HasValue
                ? SetPieceTargetPointXZ.Value
                : defaultTarget;
            if (moveDir.LengthSquared() > 0.04f)
            {
                targetXZ += moveDir * (14.0f * dt);
                targetXZ = ClampToPitch(targetXZ, 0.0f);
            }
        }

        SetPieceTargetPointXZ = targetXZ;
        Vector2 aimDir = SimMath.SafeNormalize(targetXZ - ballXZ, new Vector2(attackDirX, 0f));
        SetPieceAimDirectionXZ = aimDir;

        PerceivedEntity? targetMate = FindTeammateInCone(obs, ballXZ, aimDir, 38.0f, 0.85f);
        SetPieceHighlightedTeammateId = targetMate?.PlayerId;

        desiredFace = aimDir;
        activeKick = KickIntentType.None;
        kickAimXZ = aimDir;
        kickPower01 = chargedPower01;
        curveSpin = 0f;
        intendedReceiverId = null;

        if (requestedKick == KickIntentType.None)
            return;

        if (requestedKick is KickIntentType.Shot or KickIntentType.CurledShot
            or KickIntentType.ChipShot or KickIntentType.TrivelaShot)
        {
            activeKick = requestedKick;
            if (TriggerModifierHeld || ChipShotHeld)
                activeKick = KickIntentType.ChipShot;
            else if (FinesseModifierHeld || MathF.Abs(_setPieceCurve01) >= 0.20f)
                activeKick = KickIntentType.CurledShot;
            else if (ShieldHeld)
                activeKick = KickIntentType.TrivelaShot;

            kickAimXZ = aimDir;
            kickPower01 = Math.Clamp(chargedPower01, 0.35f, 0.96f);
            if (MathF.Abs(_setPieceCurve01) > 0.02f)
            {
                curveSpin = _setPieceCurve01;
            }
            else if (activeKick is KickIntentType.CurledShot or KickIntentType.TrivelaShot)
            {
                float side = kickAimXZ.X * kickAimXZ.Y;
                curveSpin = MathF.Abs(side) > 0.005f ? MathF.Sign(side) * 0.75f : 0.75f;
            }
            return;
        }

        if (requestedKick is KickIntentType.Cross or KickIntentType.LoftedPass)
        {
            activeKick = (_setPieceElevation01 > 0.72f || TriggerModifierHeld)
                ? KickIntentType.LoftedPass
                : KickIntentType.Cross;
            kickAimXZ = aimDir;
            float dist = Vector2.Distance(ballXZ, targetXZ);
            RaisedPassProfile profile = activeKick == KickIntentType.LoftedPass
                ? RaisedPassProfile.Lofted
                : RaisedPassProfile.Cross;
            if (RaisedPassModel.Default.TryPowerForLanding(profile, dist, out float solvedPower, out _, out _))
                kickPower01 = Math.Clamp(solvedPower * 0.65f + chargedPower01 * 0.35f, 0.35f, 0.96f);
            else
                kickPower01 = Math.Clamp(0.45f + chargedPower01 * 0.50f, 0.45f, 0.96f);

            curveSpin = MathF.Abs(_setPieceCurve01) > 0.02f ? _setPieceCurve01 : 0f;
            intendedReceiverId = targetMate?.PlayerId;
            return;
        }

        if (requestedKick is KickIntentType.ThroughPass or KickIntentType.LobbedThroughPass)
        {
            activeKick = requestedKick;
            ComputeSemiAssistedThroughPass(
                obs, selfXZ, aimDir, chargedPower01, activeKick, _bufferedThreadedThrough,
                out kickAimXZ, out kickPower01, out intendedReceiverId);
            return;
        }

        // GroundPass / DrivenPass short layoff
        activeKick = FinesseModifierHeld ? KickIntentType.DrivenPass : KickIntentType.GroundPass;
        if (TryFindPassToFeetTarget(obs, selfXZ, aimDir, chargedPower01, activeKick,
                out Vector2 assistedDir, out float assistedPower, out int receiverId))
        {
            kickAimXZ = assistedDir;
            kickPower01 = assistedPower;
            intendedReceiverId = receiverId;
        }
    }

    private void ResolveHumanPenaltyKick(
        in FootballerObservation obs,
        Vector2 ballXZ,
        Vector2 moveDir,
        KickIntentType requestedKick,
        float chargedPower01,
        out Vector2 desiredFace,
        out KickIntentType activeKick,
        out Vector2 kickAimXZ,
        out float kickPower01,
        out float curveSpin)
    {
        float attackDirX = obs.AttackingDirectionX;
        float oppGoalX = attackDirX * _pitch.HalfLength;
        float goalHalfWidth = _pitch.GoalWidth * 0.5f;
        float maxAimZ = goalHalfWidth + 0.55f;

        float targetZ;
        if (AimPointXZ is Vector2 mousePt)
        {
            float dx = mousePt.X - ballXZ.X;
            if (dx * attackDirX > 0.5f)
            {
                float t = (oppGoalX - ballXZ.X) / dx;
                targetZ = ballXZ.Y + (mousePt.Y - ballXZ.Y) * t;
            }
            else
            {
                targetZ = mousePt.Y;
            }
            targetZ = Math.Clamp(targetZ, -maxAimZ, maxAimZ);
        }
        else if (moveDir.LengthSquared() > 0.04f)
        {
            targetZ = Math.Clamp(moveDir.Y * (goalHalfWidth - 0.15f), -maxAimZ, maxAimZ);
        }
        else if (_setPieceAimInitialized && SetPieceTargetPointXZ.HasValue)
        {
            targetZ = SetPieceTargetPointXZ.Value.Y;
        }
        else
        {
            targetZ = 0f;
        }

        Vector2 targetXZ = new(oppGoalX, targetZ);
        SetPieceTargetPointXZ = targetXZ;
        Vector2 aimDir = SimMath.SafeNormalize(targetXZ - ballXZ, new Vector2(attackDirX, 0f));
        SetPieceAimDirectionXZ = aimDir;
        SetPieceHighlightedTeammateId = null;

        desiredFace = aimDir;
        activeKick = KickIntentType.None;
        kickAimXZ = aimDir;
        kickPower01 = chargedPower01;
        curveSpin = 0f;

        if (requestedKick == KickIntentType.None)
            return;

        if (TriggerModifierHeld || ChipShotHeld || requestedKick == KickIntentType.ChipShot)
            activeKick = KickIntentType.ChipShot;
        else if (FinesseModifierHeld || requestedKick == KickIntentType.CurledShot || MathF.Abs(_setPieceCurve01) >= 0.20f)
            activeKick = KickIntentType.CurledShot;
        else if (ShieldHeld || requestedKick == KickIntentType.TrivelaShot)
            activeKick = KickIntentType.TrivelaShot;
        else
            activeKick = KickIntentType.Shot;

        kickAimXZ = aimDir;
        kickPower01 = Math.Clamp(chargedPower01, 0.30f, 0.96f);
        if (MathF.Abs(_setPieceCurve01) > 0.02f)
            curveSpin = _setPieceCurve01;
        else if (activeKick == KickIntentType.CurledShot)
            curveSpin = MathF.Abs(targetZ) > 0.2f ? -MathF.Sign(targetZ) * 0.65f : 0.55f;
    }

    private void ResolveHumanGoalKick(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 ballXZ,
        Vector2 moveDir,
        KickIntentType requestedKick,
        float chargedPower01,
        out Vector2 desiredFace,
        out KickIntentType activeKick,
        out Vector2 kickAimXZ,
        out float kickPower01,
        out int? intendedReceiverId)
    {
        Vector2 defaultAim = new(obs.AttackingDirectionX, 0f);
        Vector2 aimDir;
        if (AimPointXZ is Vector2 mousePt && Vector2.Distance(mousePt, ballXZ) > 0.5f)
            aimDir = SimMath.SafeNormalize(mousePt - ballXZ, defaultAim);
        else if (moveDir.LengthSquared() > 0.04f)
            aimDir = Vector2.Normalize(moveDir);
        else if (_setPieceAimInitialized && SetPieceAimDirectionXZ.LengthSquared() > 1e-4f)
            aimDir = SetPieceAimDirectionXZ;
        else
            aimDir = defaultAim;

        SetPieceAimDirectionXZ = aimDir;
        PerceivedEntity? coneMate = FindTeammateInCone(obs, ballXZ, aimDir, 42.0f, 0.72f);
        SetPieceHighlightedTeammateId = coneMate?.PlayerId;
        SetPieceTargetPointXZ = coneMate is PerceivedEntity m
            ? new Vector2(m.EstimatedPosition.X, m.EstimatedPosition.Z)
            : ballXZ + aimDir * 28.0f;

        desiredFace = aimDir;
        activeKick = KickIntentType.None;
        kickAimXZ = aimDir;
        kickPower01 = chargedPower01;
        intendedReceiverId = null;

        if (requestedKick == KickIntentType.None)
            return;

        if (requestedKick is KickIntentType.GroundPass or KickIntentType.DrivenPass)
        {
            activeKick = FinesseModifierHeld ? KickIntentType.DrivenPass : KickIntentType.GroundPass;
            if (TryFindPassToFeetTarget(obs, selfXZ, aimDir, chargedPower01, activeKick,
                    out Vector2 assistedDir, out float assistedPower, out int receiverId))
            {
                kickAimXZ = assistedDir;
                kickPower01 = assistedPower;
                intendedReceiverId = receiverId;
            }
        }
        else
        {
            // Cross / Lob / Through / Shot -> long lofted goal-kick distribution.
            activeKick = KickIntentType.LoftedPass;
            kickAimXZ = aimDir;
            kickPower01 = Math.Clamp(0.55f + chargedPower01 * 0.43f, 0.55f, 0.98f);
            intendedReceiverId = coneMate?.PlayerId;
        }
    }

    private void ResolveHumanKickoff(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 ballXZ,
        Vector2 moveDir,
        KickIntentType requestedKick,
        float chargedPower01,
        out Vector2 desiredFace,
        out KickIntentType activeKick,
        out Vector2 kickAimXZ,
        out float kickPower01,
        out int? intendedReceiverId)
    {
        Vector2 defaultAim = new(-obs.AttackingDirectionX, 0f);
        if (TryFindNearestTeammate(obs, ballXZ, out _, out Vector2 nearestMateXZ))
            defaultAim = SimMath.SafeNormalize(nearestMateXZ - ballXZ, defaultAim);

        Vector2 aimDir;
        if (AimPointXZ is Vector2 mousePt && Vector2.Distance(mousePt, ballXZ) > 0.5f)
            aimDir = SimMath.SafeNormalize(mousePt - ballXZ, defaultAim);
        else if (moveDir.LengthSquared() > 0.04f)
            aimDir = Vector2.Normalize(moveDir);
        else if (_setPieceAimInitialized && SetPieceAimDirectionXZ.LengthSquared() > 1e-4f)
            aimDir = SetPieceAimDirectionXZ;
        else
            aimDir = defaultAim;

        SetPieceAimDirectionXZ = aimDir;
        PerceivedEntity? coneMate = FindTeammateInCone(obs, ballXZ, aimDir, 22.0f, 0.60f);
        SetPieceHighlightedTeammateId = coneMate?.PlayerId;
        SetPieceTargetPointXZ = coneMate is PerceivedEntity m
            ? new Vector2(m.EstimatedPosition.X, m.EstimatedPosition.Z)
            : ballXZ + aimDir * 8.0f;

        desiredFace = aimDir;
        activeKick = KickIntentType.None;
        kickAimXZ = aimDir;
        kickPower01 = chargedPower01;
        intendedReceiverId = null;

        if (requestedKick == KickIntentType.None)
            return;

        activeKick = requestedKick is KickIntentType.ThroughPass or KickIntentType.LobbedThroughPass
            ? KickIntentType.ThroughPass
            : KickIntentType.GroundPass;

        if (TryFindPassToFeetTarget(obs, selfXZ, aimDir, chargedPower01, KickIntentType.GroundPass,
                out Vector2 assistedDir, out float assistedPower, out int receiverId))
        {
            kickAimXZ = assistedDir;
            kickPower01 = assistedPower;
            intendedReceiverId = receiverId;
        }
        else
        {
            kickAimXZ = aimDir;
            kickPower01 = Math.Clamp(0.32f + chargedPower01 * 0.40f, 0.30f, 0.72f);
        }
    }

    private Vector2 ClampToPitch(Vector2 pt, float margin) => new(
        Math.Clamp(pt.X, -_pitch.HalfLength + margin, _pitch.HalfLength - margin),
        Math.Clamp(pt.Y, -_pitch.HalfWidth + margin, _pitch.HalfWidth - margin));

    private Vector2 ClampToAttackingHalf(Vector2 pt, float attackDirX)
    {
        float minX = attackDirX > 0f ? 0f : -_pitch.HalfLength + 1.0f;
        float maxX = attackDirX > 0f ? _pitch.HalfLength - 1.0f : 0f;
        return new Vector2(
            Math.Clamp(pt.X, minX, maxX),
            Math.Clamp(pt.Y, -_pitch.HalfWidth + 1.0f, _pitch.HalfWidth - 1.0f));
    }

    private static PerceivedEntity? FindTeammateInCone(
        in FootballerObservation obs,
        Vector2 originXZ,
        Vector2 aimDirXZ,
        float maxDist,
        float minDot)
    {
        PerceivedEntity? best = null;
        float bestScore = float.NegativeInfinity;
        var visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity mate = visible[i];
            if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;
            Vector2 delta = new Vector2(mate.EstimatedPosition.X, mate.EstimatedPosition.Z) - originXZ;
            float dist = delta.Length();
            if (dist < 1.5f || dist > maxDist) continue;
            float dot = Vector2.Dot(delta / dist, aimDirXZ);
            if (dot < minDot) continue;

            float score = dot * 2.0f - dist / (maxDist * 1.5f);
            if (score > bestScore)
            {
                bestScore = score;
                best = mate;
            }
        }
        return best;
    }

    private static PerceivedEntity? FindTeammateNearPoint(
        in FootballerObservation obs,
        Vector2 pointXZ,
        float maxRadius)
    {
        PerceivedEntity? best = null;
        float bestDistSq = maxRadius * maxRadius;
        var visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity mate = visible[i];
            if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;
            float dSq = Vector2.DistanceSquared(new Vector2(mate.EstimatedPosition.X, mate.EstimatedPosition.Z), pointXZ);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                best = mate;
            }
        }
        return best;
    }

    private static bool TryFindNearestTeammate(
        in FootballerObservation obs,
        Vector2 originXZ,
        out int teammateId) =>
        TryFindNearestTeammate(obs, originXZ, out teammateId, out _);

    private static bool TryFindNearestTeammate(
        in FootballerObservation obs,
        Vector2 originXZ,
        out int teammateId,
        out Vector2 teammateXZ)
    {
        teammateId = 0;
        teammateXZ = Vector2.Zero;
        float bestDistSq = float.PositiveInfinity;
        var visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity mate = visible[i];
            if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;
            Vector2 pos = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            float dSq = Vector2.DistanceSquared(pos, originXZ);
            if (dSq < bestDistSq)
            {
                bestDistSq = dSq;
                teammateId = mate.PlayerId;
                teammateXZ = pos;
            }
        }
        return teammateId > 0;
    }
}
