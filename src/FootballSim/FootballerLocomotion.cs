using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Physics;
using FootballSim.Rules;

namespace FootballSim.Locomotion;

public sealed class FootballerState
{
    public required int Id { get; init; }
    public required TeamId Team { get; init; }
    public required int ShirtNumber { get; init; }
    public required TacticalRole Role { get; set; }
    public required PlayerAttributes Attributes { get; init; }
    public required PlayerTendencies Tendencies { get; init; }

    /// <summary>
    /// A7.6: the player's archetype. It is a preference bundle, not a role: the role still decides the
    /// formation slot and the duties, and the archetype's tendency deltas are already folded into
    /// <see cref="Tendencies"/>. Default <see cref="PlayerArchetype.None"/> (a fixture built before A7.6 is
    /// the pre-A7.6 player).
    /// </summary>
    public PlayerArchetype Archetype { get; init; } = PlayerArchetype.None;

    public Vector3 Position { get; set; }
    public Vector3 PreviousPosition { get; set; }
    public Vector3 Velocity { get; set; }
    public Vector2 FacingXZ { get; set; } = new(1f, 0f);
    public float Stamina01 { get; set; } = 1.0f;
    public float Balance01 { get; set; } = 1.0f;
    public float ControlQuality01 { get; set; } = 0.0f;
    public float KickRecoveryTimer { get; set; } = 0.0f;
    public float DribbleTouchTimer { get; set; } = 0.0f;
    public float TackleRecoveryTimer { get; set; } = 0.0f;
    public DribbleKind ActiveDribbleMove { get; set; } = DribbleKind.None;
    public DribbleFeintPhase FeintPhase { get; set; } = DribbleFeintPhase.None;
    public float FeintPhaseTimer { get; set; } = 0.0f;
    public float FeintSideSign { get; set; } = 0.0f;
    public Vector2 FeintSellDirXZ { get; set; }
    public Vector2 FeintExitDirXZ { get; set; }
    public float KnockOnBurstTimer { get; set; } = 0.0f;
    public float DribbleMoveCooldownTimer { get; set; } = 0.0f;
    public bool PendingDribbleMoveTouch { get; set; }
    public bool IsJumping { get; set; }
    public bool IsDiving { get; set; }

    /// <summary>Clears transient dribble/feint execution state (used on restarts, teleports, and drill resets).</summary>
    public void ClearDribbleMoveState()
    {
        ActiveDribbleMove = DribbleKind.None;
        FeintPhase = DribbleFeintPhase.None;
        FeintPhaseTimer = 0f;
        FeintSideSign = 0f;
        FeintSellDirXZ = Vector2.Zero;
        FeintExitDirXZ = Vector2.Zero;
        KnockOnBurstTimer = 0f;
        DribbleMoveCooldownTimer = 0f;
        PendingDribbleMoveTouch = false;
    }
    public int YellowCards { get; set; }
    public bool IsSentOff { get; set; }
    public bool IsSubstitutedOrInjured { get; set; }
    public Vector3 TacticalAnchor { get; set; }
    public FootballerCommand LastCommand { get; set; } = FootballerCommand.Idle;
    public string LastExecutionDiagnostic { get; set; } = "Idle";

    public const float CapsuleRadius = 0.36f;
    public const float PlayerHeight = 1.82f;

    public bool IsActiveOnPitch => !IsSentOff && !IsSubstitutedOrInjured;
    // Dribble micro-touches never block a player from executing a pass or shot
    public bool AvailableToKick => IsActiveOnPitch && KickRecoveryTimer <= 0f && TackleRecoveryTimer <= 0f;
}

/// <summary>
/// The physical rules for touching the ball: how far a player can reach, how high, and whether their
/// body is facing it. Shared by the execution layer (which applies them) and by controllers (which use
/// them to decide whether a press can be executed at all).
///
/// Audit F17: the human controller had its own 1.125 m planar "strike range" and no vertical check,
/// while execution accepted 0.825–1.2375 m depending on the situation and refused balls above
/// 1.45 m. A press could therefore be "fired" in a place where execution provably could not play the
/// ball, and analytics counted it as an attempt.
/// </summary>
public static class BallContactRules
{
    /// <summary>Lowest accepted ball height relative to the player's feet (a ball on the grass).</summary>
    public const float MinContactHeightDelta = -0.05f;

    /// <summary>Standing torso/leg reach: a ball higher than this cannot be played without a jump.</summary>
    public const float TorsoContactHeight = 1.45f;

    /// <summary>Reach while jumping or heading (the ball can be met above the head).</summary>
    public const float HeaderContactHeight = FootballerState.PlayerHeight + 0.45f;

    /// <summary>Goalkeeper handling height (hands, not feet).</summary>
    public const float KeeperContactHeight = 2.42f;

    /// <summary>
    /// Contest bonus for a player using their body to shield the ball (audit F18). Shielding used to
    /// be written onto the command and never read, so holding the shield button did nothing.
    /// </summary>
    public const float ShieldContestBonus = 0.18f;

    /// <summary>Contest penalty for an opponent trying to take a shielded ball.</summary>
    public const float ShieldOpponentPenalty = 0.40f;

    /// <summary>A tackling opponent suffers only 20% of the shielding penalty — a real tackle still contests a moving shielded carrier.</summary>
    public const float ShieldTacklePenaltyFactor = 0.20f;

    /// <summary>Movement speed while shielding on the ball: the player uses their body instead of running.</summary>
    public const float ShieldSpeedFactor = 0.72f;

    /// <summary>Movement speed while jockeying off the ball (defensive stance): agile lateral mirror.</summary>
    public const float JockeySpeedFactor = 0.80f;

    /// <summary>Movement speed during FIFA-style Running Jockey (Shield + Sprint off the ball).</summary>
    public const float RunningJockeySpeedFactor = 0.90f;

    /// <summary>Turn-rate multiplier during off-ball defensive jockeying.</summary>
    public const float JockeyTurnRateMultiplier = 1.30f;

    /// <summary>Braking and lateral-acceleration multiplier during off-ball defensive jockeying.</summary>
    public const float JockeyLateralAccelMultiplier = 1.20f;

    /// <summary>Movement speed factor during held close-control technical dribble.</summary>
    public const float CloseControlSpeedFactor = 0.82f;

    /// <summary>Turn-rate multiplier during held close-control technical dribble.</summary>
    public const float CloseControlTurnRateMultiplier = 1.25f;

    /// <summary>Anti-spam cooldown after triggering any one-shot dribble move or feint.</summary>
    public const float DribbleMoveCooldownSeconds = 0.60f;

    /// <summary>Sprint carry speed unlock window after a one-shot knock-on touch.</summary>
    public const float KnockOnBurstSeconds = 0.65f;

    /// <summary>
    /// Top-speed factor while the ball is at the player's feet in open space. A dribbler is slightly
    /// slower than an off-ball defender so equal-pace defenders can close a recovery gap.
    /// </summary>
    public const float OpenDribbleSpeedFactor = 0.96f;

    /// <summary>
    /// Top-speed factor while the ball is at the player's feet with an opponent within
    /// <see cref="PressedDribbleRadiusMeters"/>.
    /// </summary>
    public const float DribbleSpeedFactor = 0.91f;

    /// <summary>Distance within which an opponent forces the tighter pressed-dribble speed factor.</summary>
    public const float PressedDribbleRadiusMeters = 5.5f;

    /// <summary>
    /// True when the ball belongs to this player's team and was last played by someone else (a pass
    /// to them), or was last touched by them. This extends the reaching tolerance in execution.
    /// </summary>
    public static bool IsReceivingOrDribbling(
        TeamId? lastTouchedByTeam,
        int? lastTouchedByPlayerId,
        TeamId playerTeam,
        int playerId) =>
        (lastTouchedByTeam == playerTeam && lastTouchedByPlayerId != playerId) ||
        lastTouchedByPlayerId == playerId;

    /// <summary>
    /// Initial horizontal launch speed of a diving goalkeeper at reflex 1.0, in metres per second. A dive is a
    /// ballistic launch from standing, not a sprint: it replaces velocity immediately and decelerates at
    /// <see cref="KeeperDiveDeceleration"/> over <see cref="KeeperDiveSeconds"/>. Public because the AI's save
    /// decision estimates the exact same travel (<see cref="KeeperDiveTravelMeters"/>).
    /// </summary>
    public const float KeeperDiveLaunchSpeed = 6.8f;

    /// <summary>Horizontal deceleration during a goalkeeper dive (air/turf drag), in m/s².</summary>
    public const float KeeperDiveDeceleration = 3.0f;

    /// <summary>How long a dive lasts (and its cooldown), in seconds.</summary>
    public const float KeeperDiveSeconds = 0.55f;

    /// <summary>
    /// Non-linear dive launch speed in m/s for a keeper with <paramref name="reflex01"/>. Anchored at the
    /// neutral 0.82 default so standard matches keep calibrated reach while lower-tier keepers dive noticeably
    /// slower than top-flight keepers.
    /// </summary>
    public static float KeeperDiveLaunchSpeedFor(float reflex01)
    {
        float reflex = Math.Clamp(reflex01, 0.1f, 1f);
        float effectiveReflex = Math.Clamp(reflex * (0.55f + 0.55f * reflex), 0.15f, 1.05f);
        return KeeperDiveLaunchSpeed * effectiveReflex;
    }

    /// <summary>
    /// Horizontal distance covered by a diving keeper over <paramref name="seconds"/> from launch speed
    /// <see cref="KeeperDiveLaunchSpeedFor"/> under <see cref="KeeperDiveDeceleration"/>.
    /// Single source of truth shared by execution physics and <c>GoalkeeperDecisionModel.DiveReachMeters</c>.
    /// </summary>
    public static float KeeperDiveTravelMeters(float reflex01, float seconds)
    {
        float time = float.IsFinite(seconds) ? Math.Clamp(seconds, 0f, KeeperDiveSeconds) : 0f;
        float launchSpeed = KeeperDiveLaunchSpeedFor(reflex01);
        float stopTime = launchSpeed / KeeperDiveDeceleration;
        float effectiveTime = MathF.Min(time, stopTime);
        return MathF.Max(0f, launchSpeed * effectiveTime - 0.5f * KeeperDiveDeceleration * effectiveTime * effectiveTime);
    }

    /// <summary>
    /// Effective planar save reach against a live opponent shot: the keeper's central torso/legs core (0.36 m)
    /// stays solid on body-line shots, while the outstretched arm/dive reach beyond it scales with reflexes,
    /// incoming shot pace (rockets beat fingertips), and height stretch (diving horizontally cannot cover full
    /// overhead crossbar height at full lateral extension).
    /// </summary>
    public static float KeeperShotSaveReach(
        float baseReachRadius,
        bool isDiving,
        float reflex01,
        float shotSpeedMps,
        float verticalDeltaMeters)
    {
        const float coreBodyRadius = 0.36f;
        float nominalReach = ReachRadius(
            baseReachRadius,
            keeperHandling: true,
            isDiving: isDiving,
            requestingTackle: false,
            receivingOrDribbling: false);
        float extension = MathF.Max(0f, nominalReach - coreBodyRadius);
        float reflexFactor = Math.Clamp((reflex01 - 0.35f) / 0.60f, 0.22f, 1.0f);
        float paceFactor = Math.Clamp(1.0f - MathF.Max(0f, shotSpeedMps - 19.0f) * 0.032f, 0.52f, 1.0f);
        float heightStretch = verticalDeltaMeters > 1.20f
            ? Math.Clamp((verticalDeltaMeters - 1.20f) / (KeeperContactHeight - 1.20f), 0f, 1f)
            : 0f;
        float heightFactor = 1.0f - (isDiving ? 0.50f : 0.30f) * heightStretch;
        return coreBodyRadius + extension * reflexFactor * paceFactor * heightFactor;
    }

    /// <summary>
    /// Full-stretch dive/claim clean-catch pace limit in m/s before reflex scaling; central body-line
    /// catches within <see cref="KeeperCentralCatchHalfWidthMeters"/> hold up to
    /// <see cref="KeeperCentralCatchSpeedLimit"/>.
    /// </summary>
    public const float KeeperCatchSpeedLimit = 17.5f;

    /// <summary>Central body-line clean-catch pace limit in m/s (Phase 6).</summary>
    public const float KeeperCentralCatchSpeedLimit = 19.5f;

    /// <summary>Half-width around the keeper's centerline qualifying for central clean catches, in metres.</summary>
    public const float KeeperCentralCatchHalfWidthMeters = 0.85f;

    /// <summary>The pace this keeper can hold a ball at, in m/s scaled by reflexes (A6.5b / Phase 6).</summary>
    public static float KeeperCatchSpeed(float reflex01, float centerlineOffsetMeters = float.MaxValue) =>
        (MathF.Abs(centerlineOffsetMeters) <= KeeperCentralCatchHalfWidthMeters
            ? KeeperCentralCatchSpeedLimit
            : KeeperCatchSpeedLimit) * Math.Clamp(reflex01, 0.1f, 1f);

    /// <summary>
    /// How long a keeper holds a caught ball before he may release it. One owner (L2): the catch and the
    /// scenario seed both use it, so a seeded <c>KeeperHeld</c> fixture starts in the same state a real
    /// catch does instead of letting the keeper distribute on tick 1.
    /// </summary>
    public const float KeeperHoldSeconds = 0.55f;

    /// <summary>
    /// Planar reach for the player's current action, in metres.
    ///
    /// A6.6: <paramref name="keeperHandling"/> is the keeper's <i>lawful</i> handling privilege, not his
    /// role. A keeper outside his own penalty area, or going for a ball he may not handle (a team-mate's
    /// deliberate kick, his own release), must be passed <c>false</c> so he reaches like an outfielder —
    /// <see cref="GoalkeeperLawModel.EvaluateHandling"/> is the one thing that answers the question.
    /// </summary>
    public static float ReachRadius(
        float baseReachRadius,
        bool keeperHandling,
        bool isDiving,
        bool requestingTackle,
        bool receivingOrDribbling) =>
        keeperHandling
            ? baseReachRadius * (isDiving ? 1.42f : 1.12f)
            : requestingTackle
                ? baseReachRadius * 1.60f
                : baseReachRadius * (receivingOrDribbling ? 1.65f : 1.10f);

    /// <summary>
    /// Highest ball height (relative to the player's feet) the player can play.
    /// <paramref name="keeperHandling"/> carries the same meaning as in <see cref="ReachRadius"/>: the
    /// 2.42 m handling height belongs to a keeper's hands, so it exists only where the law allows them.
    /// </summary>
    public static float MaxContactHeight(bool keeperHandling, bool jumpingOrHeading) =>
        keeperHandling
            ? KeeperContactHeight
            : jumpingOrHeading
                ? HeaderContactHeight
                : TorsoContactHeight;

    /// <summary>
    /// The pressure a body is under when it touches the ball, 0..1: the nearest opponent inside
    /// <see cref="ContactPressureRangeMeters"/>, linearly. One owner since A7.5 — the kick's accuracy and the
    /// first touch's quality read the same number, and the cognitive probe measures with it, so "under
    /// pressure" means one thing everywhere.
    /// </summary>
    public static float PressureAtContact(
        Vector3 position,
        TeamId team,
        IReadOnlyList<FootballerState> players)
    {
        float pressure = 0f;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState other = players[i];
            if (!other.IsActiveOnPitch || other.Team == team) continue;
            float distance = Vector3.Distance(position, other.Position);
            if (distance < ContactPressureRangeMeters)
                pressure = MathF.Max(pressure, (ContactPressureRangeMeters - distance) / ContactPressureRangeMeters);
        }

        return pressure;
    }

    /// <summary>Range inside which an opponent puts a body under pressure at contact, in metres.</summary>
    public const float ContactPressureRangeMeters = 3.0f;

    /// <summary>True when the ball's height is inside the player's reach window.</summary>
    public static bool IsHeightReachable(float ballY, float playerY, float maxContactHeight)
    {
        float delta = ballY - playerY;
        return delta >= MinContactHeightDelta && delta <= maxContactHeight;
    }

    /// <summary>
    /// True when a non-keeper can physically play a ball at this planar direction: execution refuses
    /// a ball that is mostly behind the player unless it was played by their own team or by them.
    /// A keeper's exemption is his hands, so it follows <paramref name="keeperHandling"/> and not his
    /// role (A6.6).
    /// </summary>
    public static bool IsFacingTheBall(float facingDot, bool receivingOrDribbling, bool keeperHandling) =>
        facingDot >= -0.55f || receivingOrDribbling || keeperHandling;
}

public sealed class FootballerExecutionSystem
{
    /// <summary>
    /// Short exclusive claim the player who just controlled the ball has on it. It only stops a
    /// plain touch, never a requested tackle, so pressing is not weakened.
    /// </summary>
    private const float ControlLockSeconds = 0.12f;

    /// <summary>
    /// After winning a tackle the new carrier is protected from being immediately tackled back.
    /// Without this two AI players facing each other traded the ball every half second (the reported
    /// "tackle spam"): each tackle put the ball at the winner's feet, the dispossessed player
    /// recovered first and poked it straight back, forever, before either could start moving.
    /// </summary>
    private const float TackleShieldSeconds = 0.4f;

    private readonly PitchDimensions _pitch;
    private readonly bool _cognitiveError;
    private int _currentTick;
    private int _controlLockPlayerId = -1;
    private float _controlLockSeconds;
    private int _tackleShieldPlayerId = -1;
    private float _tackleShieldSeconds;

    /// <param name="pitch">The pitch geometry the laws and the boundaries use.</param>
    /// <param name="cognitiveError">
    /// A7.5: whether fatigue and contact pressure degrade a first touch
    /// (<see cref="AI.PlayerCognitiveState.ExecutionError01"/>). On by default — it is physical, not a
    /// decision heuristic — and the match passes its own <see cref="AI.AiRuntimeConfig.EnableCognitiveError"/>
    /// so the whole feature can be ablated in one place.
    /// </param>
    public FootballerExecutionSystem(PitchDimensions pitch, bool cognitiveError = true)
    {
        _pitch = pitch;
        _cognitiveError = cognitiveError;
    }

    /// <summary>
    /// Plays/touches produced by the most recent <see cref="UpdateLocomotionAndContacts"/> call.
    /// Rebuilt every tick; the engine drains this into the rules engine (audit F08).
    /// </summary>
    public List<BallContactEvent> ContactEvents { get; } = new();

    /// <summary>
    /// The ball contacts players asked for in the most recent update, including the ones that were
    /// refused and why (audit F17). A command is not an attempt: only an entry with
    /// <see cref="BallContactAttempt.Executed"/> means the ball was actually played.
    /// </summary>
    public List<BallContactAttempt> ContactAttempts { get; } = new();

    public void UpdateLocomotionAndContacts(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        SeededRandom rng,
        float dt,
        Func<int, int, Vector3, float, bool>? onTackleContactCallback = null,
        int tick = 0,
        ReceptionAssistContext? receptionAssist = null,
        float homeAttackDirX = 1f)
    {
        _currentTick = tick;
        ContactEvents.Clear();
        ContactAttempts.Clear();

        if (_controlLockSeconds > 0f)
        {
            _controlLockSeconds = MathF.Max(0f, _controlLockSeconds - dt);
            if (_controlLockSeconds <= 0f) _controlLockPlayerId = -1;
        }

        if (_tackleShieldSeconds > 0f)
        {
            _tackleShieldSeconds = MathF.Max(0f, _tackleShieldSeconds - dt);
            if (_tackleShieldSeconds <= 0f) _tackleShieldPlayerId = -1;
        }

        // A9.3 part 2: index loop over the list rather than its enumerator, which the interface type boxes.
        // The loop changes player state only; it does not add or remove players.
        for (int index = 0; index < players.Count; index++)
        {
            FootballerState p = players[index];
            if (!p.IsActiveOnPitch) continue;
            p.PreviousPosition = p.Position;
            p.KickRecoveryTimer = MathF.Max(0f, p.KickRecoveryTimer - dt);
            p.DribbleTouchTimer = MathF.Max(0f, p.DribbleTouchTimer - dt);
            p.TackleRecoveryTimer = MathF.Max(0f, p.TackleRecoveryTimer - dt);
            p.KnockOnBurstTimer = MathF.Max(0f, p.KnockOnBurstTimer - dt);
            p.DribbleMoveCooldownTimer = MathF.Max(0f, p.DribbleMoveCooldownTimer - dt);
            p.Balance01 = Math.Clamp(p.Balance01 + 0.65f * dt, 0.2f, 1.0f);

            StepPlayerLocomotion(p, players, ball, dt, receptionAssist);
        }

        // Audit F03: keep a held ball attached to its holder (and tick its release delay) before
        // any collision or contact resolution can treat it as a free ball.
        UpdateHeldBall(players, ball, dt);

        ResolvePlayerCollisions(players);
        ResolveBallInteractions(players, ball, rng, dt, onTackleContactCallback, homeAttackDirX);
    }

    private static void UpdateHeldBall(IReadOnlyList<FootballerState> players, BallState ball, float dt)
    {
        if (!ball.HeldByPlayerId.HasValue) return;

        FootballerState? holder = FindActivePlayer(players, ball.HeldByPlayerId.Value);
        if (holder is null)
        {
            ReleaseHeldBall(ball);
            return;
        }

        ball.HeldReleaseDelaySeconds = MathF.Max(0f, ball.HeldReleaseDelaySeconds - dt);
        ball.Position = HeldBallPosition(holder);
        ball.PreviousPosition = ball.Position;
        ball.Velocity = Vector3.Zero;
        ball.AngularVelocity = Vector3.Zero;
    }

    private static Vector3 HeldBallPosition(FootballerState holder) => new(
        holder.Position.X + holder.FacingXZ.X * 0.30f,
        holder.Position.Y + 1.05f,
        holder.Position.Z + holder.FacingXZ.Y * 0.30f);

    private static void ReleaseHeldBall(BallState ball)
    {
        ball.HeldByPlayerId = null;
        ball.HeldReleaseDelaySeconds = 0f;
        ball.Position = new Vector3(ball.Position.X, 0.11f, ball.Position.Z);
        ball.Velocity = Vector3.Zero;
        ball.AngularVelocity = Vector3.Zero;
    }

    private static FootballerState? FindActivePlayer(IReadOnlyList<FootballerState> players, int playerId)
    {
        foreach (FootballerState player in players)
            if (player.Id == playerId && player.IsActiveOnPitch) return player;
        return null;
    }

    private void StepPlayerLocomotion(
        FootballerState p,
        IReadOnlyList<FootballerState> players,
        BallState ball,
        float dt,
        ReceptionAssistContext? receptionAssist)
    {
        var cmd = p.LastCommand;

        bool sprinting = cmd.Sprint && cmd.DesiredMoveDirectionXZ.LengthSquared() > 0.05f && p.TackleRecoveryTimer <= 0f;
        if (sprinting)
        {
            p.Stamina01 = MathF.Max(0.15f, p.Stamina01 - (0.0031f / p.Attributes.StaminaCapacity) * dt);
        }
        else
        {
            float horizSpeedSq = p.Velocity.X * p.Velocity.X + p.Velocity.Z * p.Velocity.Z;
            float recoverRate = horizSpeedSq <= 2.25f ? 0.0072f : 0.0052f;
            p.Stamina01 = MathF.Min(1.0f, p.Stamina01 + recoverRate * dt);
        }

        Vector2 toBallXZ = new(ball.Position.X - p.Position.X, ball.Position.Z - p.Position.Z);
        Vector2 ballVelXZ = new(ball.Velocity.X, ball.Velocity.Z);
        float distToBallXZ = toBallXZ.Length();
        float ballSpeedXZ = ballVelXZ.Length();

        bool carryingBall = !ball.HeldByPlayerId.HasValue &&
                            ball.LastTouchedByPlayerId == p.Id &&
                            distToBallXZ <= p.Attributes.ReachRadius * 1.8f;
        bool isReceivingFriendlyPass = cmd.ReceptionIntent.IsPlanned ||
                                       (receptionAssist is { ControlState: BallControlState.InFlightPass } assistCtx &&
                                        assistCtx.IntendedReceiverId == p.Id);
        bool isDefensiveJockey = cmd.ShieldBall &&
                                 !carryingBall &&
                                 !isReceivingFriendlyPass &&
                                 p.TackleRecoveryTimer <= 0f;
        bool isRunningJockey = isDefensiveJockey && sprinting;

        // Batch 2.2: step physical dribble-move / body-feint state machine on live dt.
        StepDribbleMoveState(p, cmd, carryingBall, dt);

        bool isCloseControl = carryingBall &&
                              p.FeintPhase == DribbleFeintPhase.None &&
                              cmd.DribbleIntent.Kind == DribbleKind.CloseControl &&
                              !cmd.ShieldBall;

        Vector2 desiredFace = cmd.DesiredFacingDirectionXZ.LengthSquared() > 1e-4f
            ? Vector2.Normalize(cmd.DesiredFacingDirectionXZ)
            : (cmd.DesiredMoveDirectionXZ.LengthSquared() > 1e-4f
                ? Vector2.Normalize(cmd.DesiredMoveDirectionXZ)
                : p.FacingXZ);

        if (p.FeintPhase == DribbleFeintPhase.Sell && p.FeintSellDirXZ.LengthSquared() > 1e-4f)
            desiredFace = p.FeintSellDirXZ;
        else if (p.FeintPhase == DribbleFeintPhase.Exit && p.FeintExitDirXZ.LengthSquared() > 1e-4f)
            desiredFace = p.FeintExitDirXZ;

        float currentAngle = MathF.Atan2(p.FacingXZ.Y, p.FacingXZ.X);
        float targetAngle = MathF.Atan2(desiredFace.Y, desiredFace.X);
        float angleDiff = WrapAngle(targetAngle - currentAngle);
        float speedRatio = new Vector2(p.Velocity.X, p.Velocity.Z).Length() / p.Attributes.MaxSprintSpeed;
        float turnMultiplier = isRunningJockey
            ? 1.20f
            : isDefensiveJockey
                ? BallContactRules.JockeyTurnRateMultiplier
                : isCloseControl
                    ? BallContactRules.CloseControlTurnRateMultiplier
                    : (p.FeintPhase != DribbleFeintPhase.None ? 1.45f : 1.0f);
        float maxTurn = (p.Attributes.AgilityTurnRate * 1.25f * turnMultiplier) * (1.0f - 0.25f * speedRatio) * dt;
        float newAngle = currentAngle + Math.Clamp(angleDiff, -maxTurn, maxTurn);
        p.FacingXZ = new Vector2(MathF.Cos(newAngle), MathF.Sin(newAngle));

        Vector2 moveInput = cmd.DesiredMoveDirectionXZ;
        if (moveInput.LengthSquared() > 1f)
            moveInput = Vector2.Normalize(moveInput);

        if (p.FeintPhase == DribbleFeintPhase.Sell)
        {
            if (p.ActiveDribbleMove is DribbleKind.BodyFeintLeft or DribbleKind.BodyFeintRight)
            {
                // Drop shoulder and check stride into the sell angle without building heavy wrong-way
                // momentum, keeping the carrier coiled to explode into the exit lane.
                moveInput = moveInput.LengthSquared() > 1e-4f
                    ? SimMath.SafeNormalize(moveInput * 0.80f + p.FeintSellDirXZ * 0.20f, p.FeintSellDirXZ)
                    : p.FeintSellDirXZ * 0.55f;
            }
            else if (p.ActiveDribbleMove == DribbleKind.CutBack)
            {
                moveInput = p.FeintExitDirXZ * 0.35f;
            }
        }
        else if (p.FeintPhase == DribbleFeintPhase.Exit && p.FeintExitDirXZ.LengthSquared() > 1e-4f)
        {
            moveInput = p.FeintExitDirXZ;
        }

        float fatigueFactor = 0.68f + 0.32f * p.Stamina01;
        float baseMaxSpeed = sprinting || p.FeintPhase == DribbleFeintPhase.Exit || p.KnockOnBurstTimer > 0f
            ? p.Attributes.MaxSprintSpeed * fatigueFactor
            : p.Attributes.MaxSprintSpeed * 0.75f * fatigueFactor;

        // Carrying the ball costs a little top speed, but only when an opponent is close enough to
        // contest it: a carrier in open space must still be able to break away (a blanket slow-down
        // made every attack stall in midfield), while a pressed carrier can be caught.
        if (carryingBall)
        {
            if (p.KnockOnBurstTimer > 0f)
            {
                baseMaxSpeed *= 0.98f;
            }
            else
            {
                float dribbling01 = p.Attributes.Dribbling01;
                baseMaxSpeed *= NearestOpponentDistance(players, p) <= BallContactRules.PressedDribbleRadiusMeters
                    ? (0.86f + 0.08f * dribbling01)
                    : (0.93f + 0.05f * dribbling01);
            }
        }

        if (isCloseControl)
            baseMaxSpeed *= BallContactRules.CloseControlSpeedFactor;

        if (p.FeintPhase == DribbleFeintPhase.Sell)
            baseMaxSpeed *= p.ActiveDribbleMove == DribbleKind.CutBack ? 0.35f : 0.78f;
        else if (p.FeintPhase == DribbleFeintPhase.Exit && p.ActiveDribbleMove != DribbleKind.KnockOn)
            baseMaxSpeed *= 1.06f;

        // Audit F18, Batch 1.3 & FIFA Running Jockey: shielding on the ball slows the carrier to
        // protect possession; off-ball Shield enters Jockey (0.80x) or Running Jockey with Sprint (0.90x).
        if (cmd.ShieldBall)
        {
            baseMaxSpeed *= isRunningJockey
                ? BallContactRules.RunningJockeySpeedFactor
                : (isDefensiveJockey ? BallContactRules.JockeySpeedFactor : BallContactRules.ShieldSpeedFactor);
        }

        if (p.TackleRecoveryTimer > 0f)
            baseMaxSpeed *= 0.55f;

        float alignment = moveInput.LengthSquared() > 1e-4f
            ? Vector2.Dot(Vector2.Normalize(moveInput), p.FacingXZ)
            : 1.0f;
        float directionalMultiplier = 0.85f + 0.15f * MathF.Max(0f, alignment);

        // Pass Reception Assistance, scoped to the designated receiver (audit F11). It used to fire
        // for ANY teammate within 6.5 m of any moving friendly ball — including around a teammate's
        // dribble — and could drag a human off their own input. Now it needs an actual pass in
        // flight with this player as its planned receiver, predicts the closest approach with the
        // ball's real velocity, and gives explicit human input priority.
        bool isDesignatedReceiver = receptionAssist is { ControlState: BallControlState.InFlightPass } assistContext
                                    && assistContext.IntendedReceiverId == p.Id;
        bool incomingPassToMe = isDesignatedReceiver &&
                                ball.LastTouchedByTeam == p.Team &&
                                ball.LastTouchedByPlayerId != p.Id &&
                                distToBallXZ < 6.5f &&
                                ballSpeedXZ > 2.0f &&
                                Vector2.Dot(
                                    SimMath.SafeNormalize(ballVelXZ, Vector2.Zero),
                                    SimMath.SafeNormalize(-toBallXZ, Vector2.Zero)) > 0.35f;

        if (incomingPassToMe)
        {
            // Closest approach of the ball's current trajectory: t* = -(relative · v) / |v|².
            Vector2 relativeToBall = new(ball.Position.X - p.Position.X, ball.Position.Z - p.Position.Z);
            float closestApproachTime = -Vector2.Dot(relativeToBall, ballVelXZ) / MathF.Max(1e-4f, ballSpeedXZ * ballSpeedXZ);
            closestApproachTime = Math.Clamp(closestApproachTime, 0f, 2.0f);
            Vector2 interceptSpotXZ = new Vector2(ball.Position.X, ball.Position.Z) + ballVelXZ * closestApproachTime;
            Vector2 toIntercept = interceptSpotXZ - new Vector2(p.Position.X, p.Position.Z);
            float interceptDist = toIntercept.Length();

            float assistSkill01 = Math.Clamp((p.Attributes.FirstTouch01 - 0.48f) / 0.34f, 0f, 1f);
            float maxAssistDist = 2.90f + 0.90f * assistSkill01;
            if (interceptDist > 0.20f && interceptDist < maxAssistDist)
            {
                Vector2 assistDir = toIntercept / interceptDist;
                float assistBlend = 0.62f + 0.16f * assistSkill01;

                if (receptionAssist is { } context && context.HumanPlayerId == p.Id)
                {
                    if (distToBallXZ <= 1.0f && cmd.DribbleIntent.IsOneShotMove)
                    {
                        // Queued first-touch feint/turn: never drag the human off their planned exit.
                        assistBlend = 0f;
                    }
                    else if (moveInput.LengthSquared() > 1e-4f)
                    {
                        float directionAgreement = Vector2.Dot(Vector2.Normalize(moveInput), assistDir);
                        // Running away from the pass: the human declined the ball. Do nothing.
                        assistBlend = directionAgreement < -0.35f ? 0f : 0.30f;
                    }
                }

                if (assistBlend > 0f)
                {
                    // ai64 (Task 2.2): preserve deliberate braking throttle magnitude instead of
                    // re-normalizing moveInput back to 1.0, and cap assist speed once approaching
                    // interceptSpotXZ at/above safe stopping speed.
                    float inputMag = moveInput.Length();
                    Vector2 blendedDir = inputMag > 1e-4f
                        ? SimMath.SafeNormalize(Vector2.Lerp(moveInput / inputMag, assistDir, assistBlend), assistDir)
                        : assistDir;

                    float currentSpeed = new Vector2(p.Velocity.X, p.Velocity.Z).Length();
                    float brakeDecel = MathF.Max(1f, p.Attributes.Acceleration * 1.45f * p.Balance01);
                    float safeStopSpeed = MathF.Sqrt(2f * brakeDecel * MathF.Max(0f, interceptDist - 0.15f));
                    float maxAssistMag = currentSpeed >= safeStopSpeed * 0.75f && baseMaxSpeed > 1e-3f
                        ? Math.Clamp(safeStopSpeed / baseMaxSpeed, 0.15f, 1f)
                        : 1f;
                    float finalMag = inputMag > 1e-4f
                        ? MathF.Min(inputMag, maxAssistMag)
                        : maxAssistMag;
                    moveInput = blendedDir * finalMag;
                }
            }
            else if (interceptDist <= 0.20f)
            {
                if (distToBallXZ < 2.2f)
                {
                    // Already on the pass line: slow down to cushion the ball cleanly
                    baseMaxSpeed *= 0.50f;
                }
                else if (ballSpeedXZ > 1e-3f)
                {
                    // On the pass line while the ball is still arriving (2.2-6.5 m): damp perpendicular
                    // speed so lateral momentum does not carry the receiver off the line before contact.
                    Vector2 ballDir = ballVelXZ / ballSpeedXZ;
                    Vector2 ballPerp = new(-ballDir.Y, ballDir.X);
                    float perpSpeed = MathF.Abs(Vector2.Dot(new Vector2(p.Velocity.X, p.Velocity.Z), ballPerp));
                    if (perpSpeed > 1.5f)
                        baseMaxSpeed *= 0.50f;
                }
            }
        }

        Vector2 targetVelXZ = moveInput * (baseMaxSpeed * directionalMultiplier);
        Vector2 currentVelXZ = new(p.Velocity.X, p.Velocity.Z);
        Vector2 deltaV = targetVelXZ - currentVelXZ;
        float deltaLen = deltaV.Length();

        bool isBraking = Vector2.Dot(targetVelXZ, currentVelXZ) < 0f || targetVelXZ.LengthSquared() < currentVelXZ.LengthSquared();
        bool isLateralChange = currentVelXZ.LengthSquared() > 0.25f && targetVelXZ.LengthSquared() > 0.25f &&
                               Vector2.Dot(Vector2.Normalize(targetVelXZ), Vector2.Normalize(currentVelXZ)) < 0.70f;
        float jockeyAccelMultiplier = isDefensiveJockey && (isBraking || isLateralChange)
            ? BallContactRules.JockeyLateralAccelMultiplier
            : 1.0f;
        float feintAccelMultiplier = p.FeintPhase == DribbleFeintPhase.Exit
            ? 1.45f
            : (p.FeintPhase == DribbleFeintPhase.Sell && p.ActiveDribbleMove == DribbleKind.CutBack ? 1.35f : 1.0f);
        float maxAccel = (isBraking ? p.Attributes.Acceleration * 1.45f : p.Attributes.Acceleration * 1.15f)
                         * jockeyAccelMultiplier * feintAccelMultiplier * p.Balance01;
        if (deltaLen > maxAccel * dt && deltaLen > 1e-5f)
            currentVelXZ += (deltaV / deltaLen) * (maxAccel * dt);
        else
            currentVelXZ = targetVelXZ;

        // GK Dive: use DribbleTouchTimer for dive cooldown so KickRecoveryTimer stays 0 and GK can actually save the ball!
        // While airborne/sliding in a dive, decelerate ballistically instead of accelerating/steering mid-air at sprint speed.
        if (p.Role == TacticalRole.Goalkeeper && p.IsDiving && p.DribbleTouchTimer > 0f)
        {
            Vector2 diveVel = new(p.Velocity.X, p.Velocity.Z);
            float diveSpeed = diveVel.Length();
            float nextSpeed = MathF.Max(0f, diveSpeed - BallContactRules.KeeperDiveDeceleration * dt);
            currentVelXZ = diveSpeed > 1e-4f ? (diveVel / diveSpeed) * nextSpeed : Vector2.Zero;
        }
        else if (p.Role == TacticalRole.Goalkeeper && cmd.RequestKeeperDive && p.DribbleTouchTimer <= 0f)
        {
            Vector2 diveXZ = new(cmd.KeeperDiveDirection.X, cmd.KeeperDiveDirection.Z);
            if (diveXZ.LengthSquared() > 1e-4f)
            {
                currentVelXZ = Vector2.Normalize(diveXZ) * BallContactRules.KeeperDiveLaunchSpeedFor(p.Attributes.GoalkeepingReflex01);
                p.DribbleTouchTimer = BallContactRules.KeeperDiveSeconds;
                p.IsDiving = true;
            }
        }
        else if (p.DribbleTouchTimer <= 0f)
        {
            p.IsDiving = false;
        }

        float velY = p.Velocity.Y;
        float posY = p.Position.Y;
        if (cmd.RequestJumpHeader && posY <= 1e-3f && p.KickRecoveryTimer <= 0f)
        {
            velY = 3.6f;
            p.IsJumping = true;
        }

        posY += velY * dt;
        if (posY > 0f)
        {
            velY -= SimConstants.Gravity * dt;
        }
        else
        {
            posY = 0f;
            velY = 0f;
            p.IsJumping = false;
        }

        p.Velocity = new Vector3(currentVelXZ.X, velY, currentVelXZ.Y);
        Vector3 nextPos = p.Position + p.Velocity * dt;
        nextPos.Y = MathF.Max(0f, posY); // Never allow falling through the floor
        nextPos.X = Math.Clamp(nextPos.X, -_pitch.HalfLength - 3.0f, _pitch.HalfLength + 3.0f);
        nextPos.Z = Math.Clamp(nextPos.Z, -_pitch.HalfWidth - 3.0f, _pitch.HalfWidth + 3.0f);
        p.Position = nextPos;
    }

    /// <summary>
    /// Steps the carrier's physical dribble-move / body-feint state machine on live <paramref name="dt"/>
    /// (Rule 5: cadence never slows timers). Moves only execute when the player controls the ball and
    /// is off cooldown; defenders react solely through their own perception of the carrier's sell facing
    /// and velocity.
    /// </summary>
    private static void StepDribbleMoveState(
        FootballerState p,
        in FootballerCommand cmd,
        bool carryingBall,
        float dt)
    {
        // Advance active feint / cut-back / knock-on phase timers.
        if (p.FeintPhase != DribbleFeintPhase.None)
        {
            // Cancel cleanly if the carrier lost the ball (except KnockOn where the ball intentionally rolls ahead),
            // entered recovery, or issued a deliberate kick.
            if (p.TackleRecoveryTimer > 0f ||
                cmd.KickType != KickIntentType.None ||
                (!carryingBall && p.ActiveDribbleMove != DribbleKind.KnockOn))
            {
                p.ActiveDribbleMove = DribbleKind.None;
                p.FeintPhase = DribbleFeintPhase.None;
                p.FeintPhaseTimer = 0f;
                p.FeintSideSign = 0f;
                p.PendingDribbleMoveTouch = false;
                return;
            }

            p.FeintPhaseTimer = MathF.Max(0f, p.FeintPhaseTimer - dt);
            if (p.FeintPhase == DribbleFeintPhase.Sell && p.FeintPhaseTimer <= 0f)
            {
                // Transition Sell -> Exit: allow live steering during the sell window (human or AI)
                // when the player actively steers Left Stick >= ~28 deg off the pre-feint travel line
                // (so fake-right + hold forward still bursts cleanly into the opposite exit lane, while
                // steering left or right during Sell lets a human pick the exact exit or hesitation).
                Vector2 liveExit = p.FeintExitDirXZ;
                if (cmd.DribbleIntent.IsOneShotMove && cmd.DribbleIntent.ExitDirectionXZ.LengthSquared() > 1e-4f)
                {
                    liveExit = Vector2.Normalize(cmd.DribbleIntent.ExitDirectionXZ);
                }
                else if (p.ActiveDribbleMove != DribbleKind.CutBack && cmd.DesiredMoveDirectionXZ.LengthSquared() > 0.25f)
                {
                    Vector2 liveMove = Vector2.Normalize(cmd.DesiredMoveDirectionXZ);
                    Vector2 preFeintForward = RotateVector2(p.FeintSellDirXZ, -p.FeintSideSign * (35f * MathF.PI / 180f));
                    if (Vector2.Dot(liveMove, preFeintForward) < 0.88f)
                        liveExit = liveMove;
                }

                if (p.ActiveDribbleMove != DribbleKind.CutBack && liveExit.LengthSquared() > 1e-4f)
                    p.FeintExitDirXZ = liveExit;

                float agilityNorm = Math.Clamp((p.Attributes.AgilityTurnRate - 7.2f) / 4.0f, 0f, 1f);
                p.FeintPhase = DribbleFeintPhase.Exit;
                p.FeintPhaseTimer = p.ActiveDribbleMove == DribbleKind.CutBack
                    ? 0.22f
                    : (0.30f - 0.06f * agilityNorm);
                p.PendingDribbleMoveTouch = true;
                p.Stamina01 = MathF.Max(0.15f, p.Stamina01 - 0.015f);
            }
            else if (p.FeintPhase == DribbleFeintPhase.Exit && p.FeintPhaseTimer <= 0f)
            {
                p.ActiveDribbleMove = DribbleKind.None;
                p.FeintPhase = DribbleFeintPhase.None;
                p.FeintPhaseTimer = 0f;
                p.FeintSideSign = 0f;
                p.PendingDribbleMoveTouch = false;
            }
            return;
        }

        // Start a new one-shot move when carrying the ball and off anti-spam cooldown.
        DribbleIntent intent = cmd.DribbleIntent;
        if (!carryingBall ||
            !intent.IsOneShotMove ||
            p.DribbleMoveCooldownTimer > 0f ||
            p.TackleRecoveryTimer > 0f ||
            p.KickRecoveryTimer > 0f ||
            cmd.KickType != KickIntentType.None)
        {
            p.ActiveDribbleMove = carryingBall && intent.Kind == DribbleKind.CloseControl && !cmd.ShieldBall
                ? DribbleKind.CloseControl
                : DribbleKind.None;
            return;
        }

        Vector2 baseForward = p.Velocity.X * p.Velocity.X + p.Velocity.Z * p.Velocity.Z > 0.64f
            ? Vector2.Normalize(new Vector2(p.Velocity.X, p.Velocity.Z))
            : (cmd.DesiredMoveDirectionXZ.LengthSquared() > 1e-4f
                ? Vector2.Normalize(cmd.DesiredMoveDirectionXZ)
                : SimMath.SafeNormalize(p.FacingXZ, new Vector2(1f, 0f)));
        Vector2 requestedExit = intent.ExitDirectionXZ.LengthSquared() > 1e-4f
            ? Vector2.Normalize(intent.ExitDirectionXZ)
            : Vector2.Zero;
        float agility01 = Math.Clamp((p.Attributes.AgilityTurnRate - 7.2f) / 4.0f, 0f, 1f);

        switch (intent.Kind)
        {
            case DribbleKind.BodyFeintLeft:
            case DribbleKind.BodyFeintRight:
            {
                float sideSign = intent.Kind == DribbleKind.BodyFeintRight ? 1f : -1f;
                float sellAngle = sideSign * (35f * MathF.PI / 180f);
                Vector2 sellDir = RotateVector2(baseForward, sellAngle);
                Vector2 defaultExit = RotateVector2(baseForward, -sideSign * (60f * MathF.PI / 180f));

                p.ActiveDribbleMove = intent.Kind;
                p.FeintPhase = DribbleFeintPhase.Sell;
                p.FeintPhaseTimer = 0.20f - 0.04f * agility01;
                p.FeintSideSign = sideSign;
                p.FeintSellDirXZ = sellDir;
                p.FeintExitDirXZ = requestedExit.LengthSquared() > 1e-4f ? requestedExit : defaultExit;
                p.DribbleMoveCooldownTimer = BallContactRules.DribbleMoveCooldownSeconds;
                p.PendingDribbleMoveTouch = true;
                break;
            }
            case DribbleKind.CutBack:
            {
                Vector2 exitDir = requestedExit.LengthSquared() > 1e-4f && Vector2.Dot(requestedExit, baseForward) < 0.1f
                    ? requestedExit
                    : -baseForward;
                p.ActiveDribbleMove = DribbleKind.CutBack;
                p.FeintPhase = DribbleFeintPhase.Sell;
                p.FeintPhaseTimer = 0.14f;
                p.FeintSideSign = 0f;
                p.FeintSellDirXZ = baseForward;
                p.FeintExitDirXZ = exitDir;
                p.DribbleMoveCooldownTimer = BallContactRules.DribbleMoveCooldownSeconds;
                p.PendingDribbleMoveTouch = true;
                break;
            }
            case DribbleKind.KnockOn:
            {
                Vector2 exitDir = requestedExit.LengthSquared() > 1e-4f ? requestedExit : baseForward;
                p.ActiveDribbleMove = DribbleKind.KnockOn;
                p.FeintPhase = DribbleFeintPhase.Exit;
                p.FeintPhaseTimer = 0.22f;
                p.FeintSideSign = 0f;
                p.FeintSellDirXZ = exitDir;
                p.FeintExitDirXZ = exitDir;
                p.KnockOnBurstTimer = BallContactRules.KnockOnBurstSeconds;
                p.DribbleMoveCooldownTimer = BallContactRules.DribbleMoveCooldownSeconds;
                p.PendingDribbleMoveTouch = true;
                p.Stamina01 = MathF.Max(0.15f, p.Stamina01 - 0.015f);
                break;
            }
        }
    }

    private static Vector2 RotateVector2(Vector2 v, float radians)
    {
        float cos = MathF.Cos(radians);
        float sin = MathF.Sin(radians);
        return new Vector2(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos);
    }

    /// <summary>Planar distance to the nearest active opponent (for the pressed-carrier slow-down).</summary>
    private static float NearestOpponentDistance(IReadOnlyList<FootballerState> players, FootballerState self)
    {
        float nearest = float.MaxValue;
        foreach (var other in players)
        {
            if (!other.IsActiveOnPitch || other.Team == self.Team) continue;
            float distance = Vector2.Distance(
                new Vector2(self.Position.X, self.Position.Z),
                new Vector2(other.Position.X, other.Position.Z));
            if (distance < nearest) nearest = distance;
        }
        return nearest;
    }

    private static void ResolvePlayerCollisions(IReadOnlyList<FootballerState> players)
    {
        float minDist = FootballerState.CapsuleRadius * 2.0f;
        int count = players.Count;
        for (int i = 0; i < count; i++)
        {
            var a = players[i];
            if (!a.IsActiveOnPitch) continue;
            for (int j = i + 1; j < count; j++)
            {
                var b = players[j];
                if (!b.IsActiveOnPitch) continue;

                // Audit F22: an airborne player whose body clears the other's head is not a
                // horizontal contact. Position.Y is the feet height, so the gap is the vertical
                // separation of the two standing bodies (a real jump still collides).
                if (MathF.Abs(a.Position.Y - b.Position.Y) >= FootballerState.PlayerHeight) continue;

                Vector2 diff = new(b.Position.X - a.Position.X, b.Position.Z - a.Position.Z);
                float dist = diff.Length();

                // Audit F22: exactly coincident centres were skipped, so two players could stand on
                // the same spot forever. Separate them along their relative motion when there is any,
                // otherwise along a fixed pitch axis, so the outcome is deterministic.
                Vector2 normal;
                if (dist > 1e-5f)
                {
                    normal = diff / dist;
                }
                else
                {
                    Vector2 relativeMotion = new(b.Velocity.X - a.Velocity.X, b.Velocity.Z - a.Velocity.Z);
                    normal = relativeMotion.LengthSquared() > 0.0025f
                        ? Vector2.Normalize(relativeMotion)
                        : new Vector2(1f, 0f);
                    dist = 0f;
                }

                if (dist >= minDist) continue;

                float overlap = minDist - dist;
                float totalStrength = a.Attributes.Strength01 + b.Attributes.Strength01;
                // Degenerate attributes must not divide by zero and poison both positions with NaNs.
                float shareA = totalStrength > 1e-4f ? b.Attributes.Strength01 / totalStrength : 0.5f;
                float shareB = totalStrength > 1e-4f ? a.Attributes.Strength01 / totalStrength : 0.5f;

                a.Position -= new Vector3(normal.X * overlap * shareA, 0f, normal.Y * overlap * shareA);
                b.Position += new Vector3(normal.X * overlap * shareB, 0f, normal.Y * overlap * shareB);

                Vector2 relV = new(b.Velocity.X - a.Velocity.X, b.Velocity.Z - a.Velocity.Z);
                float vn = Vector2.Dot(relV, normal);
                if (vn < 0f)
                {
                    Vector2 impulse = normal * (vn * 0.45f);
                    a.Velocity += new Vector3(impulse.X * shareA, 0f, impulse.Y * shareA);
                    b.Velocity -= new Vector3(impulse.X * shareB, 0f, impulse.Y * shareB);
                }
            }
        }
    }

    private void ResolveBallInteractions(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        SeededRandom rng,
        float dt,
        Func<int, int, Vector3, float, bool>? onTackleContactCallback,
        float homeAttackDirX = 1f)
    {
        ContactAttempts.Clear();

        // Audit F03: a held ball can only be released by its holder, and only with a kick once the
        // hold delay has elapsed. No opponent tackle, deflection or foot contact may win it.
        if (ball.HeldByPlayerId is int heldById)
        {
            FootballerState? holder = FindActivePlayer(players, heldById);
            if (holder is null)
            {
                ReleaseHeldBall(ball);
                return;
            }

            bool keeperMayRelease = holder.LastCommand.KickType != KickIntentType.None &&
                                    holder.AvailableToKick &&
                                    ball.HeldReleaseDelaySeconds <= 0f;
            if (!keeperMayRelease)
            {
                RecordWantedAttempts(players, ContactRejectionReason.BallHeld);
                return;
            }

            RecordWantedAttempts(players, ContactRejectionReason.BallHeld, holder.Id);
            NoteAttempt(holder, ContactRejectionReason.None,
                holder.LastCommand.KickType != KickIntentType.None || holder.LastCommand.RequestTackle);
            ExecuteBallContact(holder, players, ball, rng);
            MarkAttemptExecuted(holder.Id);
            return;
        }

        FootballerState? bestChallenger = null;
        bool bestIsReflexShotBlock = false;
        float bestChallengeScore = float.MinValue;
        FootballerState? bestNonTackleFallback = null;
        bool bestNonTackleIsReflexShotBlock = false;
        float bestNonTackleScore = float.MinValue;

        // Audit F18: shielding is authoritative now. The holder protecting the ball with their body
        // wins more contests, and opponents contesting a shielded ball lose part of their challenge
        // score (a real tackle only half of it). Without this, ShieldBall was written by the
        // controllers and never read.
        int? shieldingHolderId = FindShieldingHolder(players, ball, out TeamId shieldingTeam);

        Vector2 ballVelXZ = new(ball.Velocity.X, ball.Velocity.Z);
        float ballSpeedXZ = ballVelXZ.Length();
        bool fastOpponentShot = KickIntents.IsShot(ball.LastPlay.Intent);

        foreach (var p in players)
        {
            if (!p.IsActiveOnPitch) continue;

            bool wantedContact = p.LastCommand.KickType != KickIntentType.None || p.LastCommand.RequestTackle;

            // L28: clear the published control quality before any skip. A player the arbitration skips for a
            // whole possession used to keep publishing the quality of a touch he made earlier.
            p.ControlQuality01 = 0f;

            Vector2 toBallXZ = new(ball.Position.X - p.Position.X, ball.Position.Z - p.Position.Z);
            float planarDist = toBallXZ.Length();
            float verticalDelta = ball.Position.Y - p.Position.Y;
            float facingAlignment = planarDist > 1e-4f
                ? Vector2.Dot(toBallXZ / planarDist, p.FacingXZ)
                : 1.0f;

            bool plainTouchOnly = p.LastCommand.KickType == KickIntentType.None && !p.LastCommand.RequestTackle;

            // Phase 3 (D11) / ai83: reflex body block/deflection when an opponent shot enters a square-on
            // defender's body cylinder (skill-scaled reach ~0.63-0.73 m, rather than a 2.1 m wall).
            // Live opponent shots (> 12 m/s) cannot be vacuumed up by normal 1.10x/1.60x tackle/trap reach
            // outside the body cylinder.
            float reflexBlockReach = p.Attributes.ReachRadius * (0.76f + 0.16f * p.Attributes.Tackling01);
            bool isLiveOpponentShot = fastOpponentShot &&
                                      ballSpeedXZ > 12.0f &&
                                      p.Role != TacticalRole.Goalkeeper &&
                                      ball.LastTouchedByTeam is TeamId shotTeam &&
                                      shotTeam != p.Team;
            bool isReflexShotBlock = false;
            if ((plainTouchOnly || p.LastCommand.RequestTackle) &&
                p.Role != TacticalRole.Goalkeeper &&
                p.TackleRecoveryTimer <= 0f &&
                fastOpponentShot &&
                ballSpeedXZ > 0.5f &&
                ball.LastTouchedByTeam is TeamId lastTeam &&
                lastTeam != p.Team &&
                planarDist <= reflexBlockReach &&
                verticalDelta >= BallContactRules.MinContactHeightDelta &&
                verticalDelta <= FootballerState.PlayerHeight &&
                facingAlignment >= -0.05f)
            {
                float defDirX = p.Team == TeamId.Home ? homeAttackDirX : -homeAttackDirX;
                Vector2 ownGoalXZ = new(-defDirX * _pitch.HalfLength, 0f);
                Vector2 ballXZ = new(ball.Position.X, ball.Position.Z);
                Vector2 toOwnGoal = SimMath.SafeNormalize(ownGoalXZ - ballXZ, new Vector2(-defDirX, 0f));
                if (Vector2.Dot(ballVelXZ / ballSpeedXZ, toOwnGoal) > 0.30f)
                    isReflexShotBlock = true;
            }

            if (!isReflexShotBlock)
            {
                // The player who just controlled the ball has a short exclusive claim on it: a plain
                // touch from anybody else (team-mate or opponent) is not allowed; a deliberate kick or a
                // tackle is. This is what stops two players on the same spot from taking turns to
                // teleport the ball between their feet on consecutive ticks.
                if (plainTouchOnly && _controlLockSeconds > 0f && _controlLockPlayerId >= 0 &&
                    p.Id != _controlLockPlayerId)
                {
                    continue;
                }

                // A team-mate never nicks the ball off a player who is still on it. Team-mates used to
                // compete in the same arbitration as opponents, so a second AI arriving at a loose ball
                // could repeatedly steal it from its own carrier.
                if (plainTouchOnly &&
                    p.Id != ball.LastTouchedByPlayerId &&
                    ball.LastTouchedByTeam == p.Team &&
                    ball.LastTouchedByPlayerId is int currentOwnerId &&
                    OwnerIsStillOnTheBall(players, currentOwnerId, ball))
                {
                    continue;
                }

                // The player who just won a tackle cannot be tackled straight back: they get a short
                // protected window to take the ball away or play it. This is what breaks the two-player
                // tackle exchange (each winner was poked by the dispossessed player once he recovered).
                if (_tackleShieldSeconds > 0f &&
                    _tackleShieldPlayerId >= 0 &&
                    p.Id != _tackleShieldPlayerId &&
                    p.Team != ball.LastTouchedByTeam &&
                    ball.LastTouchedByPlayerId == _tackleShieldPlayerId)
                {
                    continue;
                }
            }

            // A6.6: the keeper's handling privileges are a law, not a role. Outside his own penalty area, or
            // for a ball he may not handle (a team-mate's deliberate kick, his own release), he is an outfield
            // player: the same reach, the same contact height, the same body-orientation rule and the same
            // claim priority. The old code gave the keeper's 1.12 x reach and 2.42 m handling height wherever
            // he stood, which is exactly the handling offence the law forbids.
            bool keeperMayHandle = p.Role == TacticalRole.Goalkeeper && KeeperMayHandle(p, ball);

            // Mild reception reach extension when receiving a pass from a teammate or controlling the ball (Section 3.2)
            bool isReceivingOrDribbling = BallContactRules.IsReceivingOrDribbling(
                ball.LastTouchedByTeam, ball.LastTouchedByPlayerId, p.Team, p.Id);

            bool isKeeperSavingShot = keeperMayHandle &&
                                      fastOpponentShot &&
                                      ballSpeedXZ > 10.0f &&
                                      ball.LastTouchedByTeam is TeamId keeperShotTeam &&
                                      keeperShotTeam != p.Team;

            float effectiveReach = isReflexShotBlock || isLiveOpponentShot
                ? reflexBlockReach
                : isKeeperSavingShot
                    ? BallContactRules.KeeperShotSaveReach(
                        p.Attributes.ReachRadius,
                        p.IsDiving,
                        p.Attributes.GoalkeepingReflex01,
                        ball.Velocity.Length(),
                        verticalDelta)
                    : BallContactRules.ReachRadius(
                        p.Attributes.ReachRadius,
                        keeperMayHandle,
                        p.IsDiving,
                        p.LastCommand.RequestTackle,
                        isReceivingOrDribbling);

            float maxVerticalReach = isReflexShotBlock
                ? FootballerState.PlayerHeight
                : BallContactRules.MaxContactHeight(
                    keeperMayHandle,
                    p.IsJumping || p.LastCommand.KickType == KickIntentType.Header);

            if (planarDist > effectiveReach)
            {
                NoteAttempt(p, ContactRejectionReason.OutOfReach, wantedContact);
                continue;
            }

            if (!BallContactRules.IsHeightReachable(ball.Position.Y, p.Position.Y, maxVerticalReach))
            {
                NoteAttempt(
                    p,
                    verticalDelta < BallContactRules.MinContactHeightDelta
                        ? ContactRejectionReason.OutOfReach
                        : ContactRejectionReason.BallTooHigh,
                    wantedContact);
                continue;
            }

            if (!isReflexShotBlock &&
                !BallContactRules.IsFacingTheBall(facingAlignment, isReceivingOrDribbling, keeperMayHandle))
            {
                NoteAttempt(p, ContactRejectionReason.FacingAway, wantedContact);
                continue;
            }

            float proximityScore = 1.0f - (planarDist / effectiveReach);
            float control = Math.Clamp(
                0.45f * proximityScore + 0.35f * p.Attributes.FirstTouch01 + 0.20f * p.Balance01,
                0.15f, 1.0f);
            p.ControlQuality01 = control;

            if (!isReflexShotBlock && !p.AvailableToKick)
            {
                NoteAttempt(p, ContactRejectionReason.InRecovery, wantedContact);
                continue;
            }

            bool wantsImmediateStrike = p.LastCommand.KickType != KickIntentType.None ||
                                        p.LastCommand.RequestTackle ||
                                        keeperMayHandle ||
                                        p.PendingDribbleMoveTouch;
            if (!isReflexShotBlock && !wantsImmediateStrike && p.DribbleTouchTimer > 0f && ball.LastTouchedByPlayerId == p.Id)
                continue;

            // Give active tacklers a decisive +0.65 priority so defenders actually dispossess dribblers!
            float shieldAdjustment = 0f;
            if (p.LastCommand.ShieldBall)
            {
                float holderSpeed = new Vector2(p.Velocity.X, p.Velocity.Z).Length();
                // Full shield leverage when planted/slow (<= 2.0 m/s); reduced to half when driving forward at pace (>= 4.0 m/s).
                float shieldStanceScale = 1f - 0.5f * Math.Clamp((holderSpeed - 2.0f) / 2.0f, 0f, 1f);
                shieldAdjustment += BallContactRules.ShieldContestBonus * shieldStanceScale
                                    * (0.75f + 0.30f * p.Attributes.Dribbling01);
            }
            if (shieldingHolderId is int shieldedId && p.Id != shieldedId && p.Team != shieldingTeam)
            {
                shieldAdjustment -= BallContactRules.ShieldOpponentPenalty *
                                    (p.LastCommand.RequestTackle ? BallContactRules.ShieldTacklePenaltyFactor : 1f);
            }

            float challengeScore = control
                + (p.LastCommand.RequestTackle ? (0.42f + 0.30f * p.Attributes.Tackling01) : 0f)
                + (isReflexShotBlock ? 0.55f : 0f)
                + (keeperMayHandle ? 0.35f : 0f)
                + (ball.LastTouchedByPlayerId == p.Id ? (0.06f + 0.08f * p.Attributes.Dribbling01) : 0f)
                + shieldAdjustment
                + rng.NextRange(-0.02f, 0.02f);

            // Provisional: still in the arbitration. It becomes Executed or LostArbitration below.
            NoteAttempt(p, ContactRejectionReason.None, wantedContact);

            if (challengeScore > bestChallengeScore)
            {
                bestChallengeScore = challengeScore;
                bestChallenger = p;
                bestIsReflexShotBlock = isReflexShotBlock;
            }

            if (!p.LastCommand.RequestTackle && challengeScore > bestNonTackleScore)
            {
                bestNonTackleScore = challengeScore;
                bestNonTackleFallback = p;
                bestNonTackleIsReflexShotBlock = isReflexShotBlock;
            }
        }

        if (bestChallenger == null)
            return;

        bool restartTriggered = false;
        if (bestChallenger.LastCommand.RequestTackle)
        {
            FootballerState? controlledCarrier = FindControlledOpponentCarrier(players, bestChallenger, ball);
            float rearClipSeverityScale = 1.0f;

            if (controlledCarrier is not null)
            {
                Vector2 carrierXZ = new(controlledCarrier.Position.X, controlledCarrier.Position.Z);
                Vector2 tacklerXZ = new(bestChallenger.Position.X, bestChallenger.Position.Z);
                Vector2 ballPosXZ = new(ball.Position.X, ball.Position.Z);

                Vector2 dirFromCarrierToTackler = SimMath.SafeNormalize(
                    tacklerXZ - carrierXZ,
                    -controlledCarrier.FacingXZ);
                Vector2 dirFromCarrierToBall = SimMath.SafeNormalize(
                    ballPosXZ - carrierXZ,
                    controlledCarrier.FacingXZ);

                // Approach relative to carrier facing (for rear-clip foul severity) and relative to
                // the ball's actual side of the carrier's body (a tackler standing on the ball side is
                // not reaching through the carrier's back even if the ball sits behind the carrier).
                float facingApproachDot = Vector2.Dot(controlledCarrier.FacingXZ, dirFromCarrierToTackler);
                float ballSideDot = Vector2.Dot(dirFromCarrierToBall, dirFromCarrierToTackler);
                bool tacklerCloserToBall = Vector2.DistanceSquared(tacklerXZ, ballPosXZ)
                                           <= Vector2.DistanceSquared(carrierXZ, ballPosXZ);
                float effectiveApproachDot = tacklerCloserToBall
                    ? MathF.Max(ballSideDot, 0.35f)
                    : ballSideDot;

                // Approach penalty calibrated to the 0..1 duel scale: front/ball-side has no penalty,
                // side-on loses a moderate margin, and reaching from behind the carrier's body is hard
                // (and nearly impossible to win cleanly if the carrier is actively shielding).
                float approachPenalty = effectiveApproachDot >= 0.25f
                    ? 0.00f
                    : (effectiveApproachDot >= -0.35f ? 0.07f : 0.17f);
                if (facingApproachDot < -0.35f && effectiveApproachDot < 0f)
                    rearClipSeverityScale = 1.45f;

                float shieldBonus = 0f;
                if (controlledCarrier.LastCommand.ShieldBall)
                {
                    float carrierSpeed = new Vector2(controlledCarrier.Velocity.X, controlledCarrier.Velocity.Z).Length();
                    float stanceScale = 1.0f - 0.55f * Math.Clamp((carrierSpeed - 2.0f) / 2.0f, 0f, 1f);
                    float directionalShield = effectiveApproachDot < -0.15f
                        ? 0.22f
                        : (effectiveApproachDot < 0.25f ? 0.08f : 0.02f);
                    float shieldSkillScale = 0.65f + 0.45f * controlledCarrier.Attributes.Dribbling01;
                    shieldBonus = directionalShield * stanceScale * shieldSkillScale;
                }

                // A carrier sprinting straight without shielding leaves a longer dribble touch out front,
                // and a completely stationary unshielded carrier offers no body protection against a
                // defender stepping into reach.
                float carrierPlanarSpeed = new Vector2(controlledCarrier.Velocity.X, controlledCarrier.Velocity.Z).Length();
                float exposurePenalty = 0f;
                if (!controlledCarrier.LastCommand.ShieldBall)
                {
                    if (controlledCarrier.LastCommand.Sprint && effectiveApproachDot >= -0.20f)
                        exposurePenalty = 0.10f;
                    else if (carrierPlanarSpeed < 0.8f)
                        exposurePenalty = 0.14f;
                }

                float closeControlBonus = controlledCarrier.LastCommand.DribbleIntent.Kind == DribbleKind.CloseControl &&
                                          !controlledCarrier.LastCommand.ShieldBall
                    ? 0.10f
                    : 0f;
                float feintExitBonus = 0f;
                if (controlledCarrier.FeintPhase == DribbleFeintPhase.Exit &&
                    controlledCarrier.ActiveDribbleMove is DribbleKind.BodyFeintLeft or DribbleKind.BodyFeintRight or DribbleKind.CutBack &&
                    controlledCarrier.FeintSellDirXZ.LengthSquared() > 1e-4f)
                {
                    Vector2 tacklerVelXZ = new(bestChallenger.Velocity.X, bestChallenger.Velocity.Z);
                    if (tacklerVelXZ.LengthSquared() > 0.25f)
                    {
                        Vector2 tacklerVelDir = Vector2.Normalize(tacklerVelXZ);
                        if (Vector2.Dot(tacklerVelDir, controlledCarrier.FeintSellDirXZ) > 0.25f)
                            feintExitBonus = 0.18f;
                    }
                    else
                    {
                        feintExitBonus = 0.08f;
                    }
                }

                float agilityNorm = Math.Clamp((controlledCarrier.Attributes.AgilityTurnRate - 7.2f) / 4.0f, 0f, 1f);
                float tacklerEffectiveBalance = bestChallenger.Balance01 * bestChallenger.Attributes.Balance01;
                float carrierEffectiveBalance = controlledCarrier.Balance01 * controlledCarrier.Attributes.Balance01;
                float tacklerPower = 0.50f * bestChallenger.Attributes.Tackling01
                                     + 0.15f * bestChallenger.ControlQuality01
                                     + 0.20f * tacklerEffectiveBalance
                                     + 0.15f * bestChallenger.Attributes.Strength01
                                     + 0.11f
                                     - approachPenalty;
                float carrierResistance = 0.45f * controlledCarrier.Attributes.Dribbling01
                                          + 0.15f * controlledCarrier.Attributes.FirstTouch01
                                          + 0.15f * carrierEffectiveBalance
                                          + 0.15f * controlledCarrier.Attributes.Strength01
                                          + 0.10f * agilityNorm
                                          + shieldBonus
                                          + closeControlBonus
                                          + feintExitBonus
                                          - exposurePenalty;
                float margin = tacklerPower - carrierResistance + rng.NextRange(-0.14f, 0.14f);

                if (margin < -0.06f)
                {
                    // Outcome 3: Missed Lunge — carrier keeps control cleanly; tackler pays a 0.38 s lunge recovery.
                    float tacklerSpeed = bestChallenger.Velocity.Length();
                    if (facingApproachDot < -0.35f &&
                        effectiveApproachDot < 0f &&
                        tacklerSpeed > 5.5f &&
                        Vector3.Distance(bestChallenger.Position, controlledCarrier.Position) < 1.35f)
                    {
                        float tackleTechniqueScale = 1.20f - 0.25f * bestChallenger.Attributes.Tackling01;
                        float severity = (tacklerSpeed / 8.5f)
                                         * (1.05f - bestChallenger.ControlQuality01)
                                         * tackleTechniqueScale
                                         * rearClipSeverityScale;
                        if (onTackleContactCallback?.Invoke(bestChallenger.Id, controlledCarrier.Id, controlledCarrier.Position, severity) == true)
                        {
                            ResolveProvisionalAttempts(ContactRejectionReason.RestartTriggered);
                            return;
                        }
                    }

                    bestChallenger.TackleRecoveryTimer = 0.38f;
                    bestChallenger.Balance01 = MathF.Max(0.25f, bestChallenger.Balance01 - 0.35f);
                    bestChallenger.LastExecutionDiagnostic = "TackleMissed";
                    MarkAttemptRejected(bestChallenger.Id, ContactRejectionReason.TackleMissed);

                    if (bestNonTackleFallback is not null && bestNonTackleFallback.Id != bestChallenger.Id)
                    {
                        if (bestNonTackleIsReflexShotBlock)
                            ExecuteReflexShotBlock(bestNonTackleFallback, ball, homeAttackDirX);
                        else
                            ExecuteBallContact(bestNonTackleFallback, players, ball, rng);
                        MarkAttemptExecuted(bestNonTackleFallback.Id);
                    }
                    else
                    {
                        ResolveProvisionalAttempts(ContactRejectionReason.LostArbitration);
                    }
                    return;
                }

                if (margin < 0.04f)
                {
                    // Outcome 2: Spill / Deflection — ball pops loose laterally; both players take a brief balance drop.
                    float tacklerSpeed = bestChallenger.Velocity.Length();
                    if (facingApproachDot < -0.35f &&
                        effectiveApproachDot < 0f &&
                        tacklerSpeed > 5.5f &&
                        Vector3.Distance(bestChallenger.Position, controlledCarrier.Position) < 1.35f)
                    {
                        float tackleTechniqueScale = 1.20f - 0.25f * bestChallenger.Attributes.Tackling01;
                        float severity = (tacklerSpeed / 8.5f)
                                         * (1.05f - bestChallenger.ControlQuality01)
                                         * tackleTechniqueScale
                                         * rearClipSeverityScale;
                        if (onTackleContactCallback?.Invoke(bestChallenger.Id, controlledCarrier.Id, controlledCarrier.Position, severity) == true)
                        {
                            ResolveProvisionalAttempts(ContactRejectionReason.RestartTriggered);
                            return;
                        }
                    }

                    ExecuteTackleSpill(bestChallenger, controlledCarrier, ball, rng);
                    MarkAttemptExecuted(bestChallenger.Id);
                    return;
                }
            }

            // Outcome 1 (Clean Tackle Win) or loose-ball tackle claim.
            // A tackle is a short commitment, not a 0.4 s freeze. It used to slow the winner to 30 %
            // for 0.38 s and block their touch for the whole window, so the player who had just won
            // the ball walked away from it and the dispossessed player (recovering at 0.45 s) simply
            // picked it back up. Both players then kept trading the ball every half second.
            bestChallenger.TackleRecoveryTimer = 0.08f;
            foreach (var other in players)
            {
                if (!other.IsActiveOnPitch || other.Team == bestChallenger.Team) continue;
                float distToOther = Vector3.Distance(bestChallenger.Position, other.Position);
                float ballDistOther = Vector3.Distance(other.Position, ball.Position);
                if (distToOther < 1.35f && ballDistOther < 1.50f)
                {
                    // Stun the dispossessed ball carrier so they don't immediately steal the ball back
                    other.KickRecoveryTimer = 0.48f;
                    other.Balance01 = MathF.Max(0.25f, other.Balance01 - 0.40f);
                    float speed = bestChallenger.Velocity.Length();
                    float tackleTechniqueScale = 1.20f - 0.25f * bestChallenger.Attributes.Tackling01;
                    float severity = (speed / 8.5f) * (1.05f - bestChallenger.ControlQuality01) * tackleTechniqueScale * rearClipSeverityScale;
                    restartTriggered |= onTackleContactCallback?.Invoke(bestChallenger.Id, other.Id, other.Position, severity) == true;
                }
            }
        }

        // Audit F13: a foul may have just reset the ball and players for a restart. Executing the
        // normal ball contact here would overwrite that setup with a tackle outcome.
        if (restartTriggered)
        {
            ResolveProvisionalAttempts(ContactRejectionReason.RestartTriggered);
            return;
        }

        if (bestIsReflexShotBlock)
            ExecuteReflexShotBlock(bestChallenger, ball, homeAttackDirX);
        else
            ExecuteBallContact(bestChallenger, players, ball, rng);
        MarkAttemptExecuted(bestChallenger.Id);
    }

    private void ExecuteTackleSpill(
        FootballerState tackler,
        FootballerState carrier,
        BallState ball,
        SeededRandom rng)
    {
        Vector2 tacklerXZ = new(tackler.Position.X, tackler.Position.Z);
        Vector2 ballXZ = new(ball.Position.X, ball.Position.Z);
        Vector2 tackleDir = SimMath.SafeNormalize(ballXZ - tacklerXZ, tackler.FacingXZ);
        Vector2 lateral = new(-tackleDir.Y, tackleDir.X);
        float sideSign = rng.NextFloat() < 0.5f ? -1f : 1f;
        Vector2 spillDir = SimMath.SafeNormalize(tackleDir * 0.45f + lateral * (sideSign * 0.89f), lateral);

        float spillSpeed = rng.NextRange(3.5f, 6.2f);
        float spillY = rng.NextRange(0.3f, 0.8f);
        ball.Velocity = new Vector3(spillDir.X * spillSpeed, spillY, spillDir.Y * spillSpeed);
        ball.AngularVelocity = new Vector3(spillDir.Y * 5f, 0f, -spillDir.X * 5f);
        ball.LastTouchedByPlayerId = tackler.Id;
        ball.LastTouchedByTeam = tackler.Team;

        tackler.Balance01 = MathF.Max(0.25f, tackler.Balance01 - 0.18f);
        tackler.KickRecoveryTimer = 0.14f;
        tackler.TackleRecoveryTimer = 0.20f;
        tackler.LastExecutionDiagnostic = "TackleSpill";

        carrier.Balance01 = MathF.Max(0.25f, carrier.Balance01 - 0.18f);
        carrier.KickRecoveryTimer = 0.14f;

        // Clear any prior control/tackle lock so the spilled loose ball is immediately contestable.
        _controlLockSeconds = 0f;
        _controlLockPlayerId = -1;
        _tackleShieldSeconds = 0f;
        _tackleShieldPlayerId = -1;

        EmitContact(tackler, BallContactKind.Tackle, ball, isSpill: true);
    }

    /// <summary>
    /// Returns the opposing ball carrier currently controlling the ball at their feet, or null when
    /// the ball is loose, in flight from a kick, or already controlled by the tackler's team.
    /// </summary>
    private static FootballerState? FindControlledOpponentCarrier(
        IReadOnlyList<FootballerState> players,
        FootballerState tackler,
        BallState ball)
    {
        if (ball.HeldByPlayerId.HasValue) return null;
        if (ball.LastPlay.Kind == BallContactKind.Kick && ball.LastPlay.Intent != KickIntentType.None) return null;
        if (ball.LastTouchedByPlayerId is not int ownerId || ball.LastTouchedByTeam == tackler.Team) return null;

        FootballerState? carrier = FindActivePlayer(players, ownerId);
        if (carrier is null || carrier.Team == tackler.Team) return null;

        float carrierReach = BallContactRules.ReachRadius(
            carrier.Attributes.ReachRadius,
            carrier.Role == TacticalRole.Goalkeeper,
            carrier.IsDiving,
            requestingTackle: false,
            receivingOrDribbling: true);
        float distCarrierToBall = Vector2.Distance(
            new Vector2(carrier.Position.X, carrier.Position.Z),
            new Vector2(ball.Position.X, ball.Position.Z));
        return distCarrierToBall <= carrierReach ? carrier : null;
    }

    private void ExecuteReflexShotBlock(FootballerState player, BallState ball, float homeAttackDirX)
    {
        float defDirX = player.Team == TeamId.Home ? homeAttackDirX : -homeAttackDirX;
        Vector2 ownGoalXZ = new(-defDirX * _pitch.HalfLength, 0f);
        Vector2 ballXZ = new(ball.Position.X, ball.Position.Z);
        Vector2 playerXZ = new(player.Position.X, player.Position.Z);
        Vector2 awayFromOwnGoal = SimMath.SafeNormalize(ballXZ - ownGoalXZ, new Vector2(defDirX, 0f));
        Vector2 offBody = SimMath.SafeNormalize(ballXZ - playerXZ, player.FacingXZ);
        float lateralSign = ballXZ.Y >= 0f ? 1f : -1f;
        Vector2 deflectDir = SimMath.SafeNormalize(
            awayFromOwnGoal * 0.60f + offBody * 0.45f + new Vector2(0f, lateralSign * 0.35f),
            awayFromOwnGoal);

        float incomingSpeed = new Vector2(ball.Velocity.X, ball.Velocity.Z).Length();
        float deflectSpeed = Math.Clamp(incomingSpeed * 0.32f, 3.5f, 9.5f);
        float deflectY = Math.Clamp(ball.Velocity.Y * 0.25f, 0.5f, 3.5f);

        ball.Velocity = new Vector3(deflectDir.X * deflectSpeed, deflectY, deflectDir.Y * deflectSpeed);
        ball.AngularVelocity = Vector3.Zero;
        ball.LastTouchedByPlayerId = player.Id;
        ball.LastTouchedByTeam = player.Team;
        player.DribbleTouchTimer = 0.08f;
        player.KickRecoveryTimer = 0.12f;
        player.LastExecutionDiagnostic = "ReflexShotBlock";
        EmitContact(player, BallContactKind.Collection, ball);
    }

    /// <summary>
    /// The player currently shielding the ball, if any: the last toucher, still on the ball and
    /// actively shielding with their body (audit F18).
    /// </summary>
    private static int? FindShieldingHolder(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        out TeamId shieldingTeam)
    {
        shieldingTeam = default;
        if (ball.LastTouchedByPlayerId is not int holderId) return null;

        foreach (var p in players)
        {
            if (p.Id != holderId || !p.IsActiveOnPitch || !p.LastCommand.ShieldBall) continue;
            if (Vector3.Distance(p.Position, ball.Position) > p.Attributes.ReachRadius * 2.0f) continue;
            shieldingTeam = p.Team;
            return p.Id;
        }

        return null;
    }

    /// <summary>
    /// Records that a player asked for a ball contact. Only requested contacts are recorded: a plain
    /// first touch by a player who was not trying to kick or tackle is not an attempt (audit F17).
    /// </summary>
    private void NoteAttempt(FootballerState player, ContactRejectionReason reason, bool wantedContact)
    {
        if (!wantedContact) return;
        ContactAttempts.Add(new BallContactAttempt(
            _currentTick,
            player.Id,
            player.Team,
            player.LastCommand.KickType,
            player.LastCommand.RequestTackle,
            Executed: false,
            reason));
    }

    private void RecordWantedAttempts(
        IReadOnlyList<FootballerState> players,
        ContactRejectionReason reason,
        int exceptPlayerId = -1)
    {
        foreach (var p in players)
        {
            if (!p.IsActiveOnPitch || p.Id == exceptPlayerId) continue;
            bool wantedContact = p.LastCommand.KickType != KickIntentType.None || p.LastCommand.RequestTackle;
            NoteAttempt(p, reason, wantedContact);
        }
    }

    /// <summary>Marks the contact this player actually executed and settles the arbitration for the rest.</summary>
    private void MarkAttemptExecuted(int playerId)
    {
        for (int i = 0; i < ContactAttempts.Count; i++)
        {
            BallContactAttempt attempt = ContactAttempts[i];
            if (attempt.PlayerId == playerId)
            {
                ContactAttempts[i] = attempt with { Executed = true, Reason = ContactRejectionReason.None };
            }
            else if (!attempt.Executed && attempt.Reason == ContactRejectionReason.None)
            {
                ContactAttempts[i] = attempt with { Reason = ContactRejectionReason.LostArbitration };
            }
        }
    }

    private void MarkAttemptRejected(int playerId, ContactRejectionReason reason)
    {
        for (int i = 0; i < ContactAttempts.Count; i++)
        {
            BallContactAttempt attempt = ContactAttempts[i];
            if (attempt.PlayerId == playerId && !attempt.Executed && attempt.Reason == ContactRejectionReason.None)
                ContactAttempts[i] = attempt with { Reason = reason };
        }
    }

    private void ResolveProvisionalAttempts(ContactRejectionReason reason)
    {
        for (int i = 0; i < ContactAttempts.Count; i++)
        {
            BallContactAttempt attempt = ContactAttempts[i];
            if (!attempt.Executed && attempt.Reason == ContactRejectionReason.None)
                ContactAttempts[i] = attempt with { Reason = reason };
        }
    }

    private void ExecuteBallContact(
        FootballerState player,
        IReadOnlyList<FootballerState> allPlayers,
        BallState ball,
        SeededRandom rng)
    {
        var cmd = player.LastCommand;
        Vector2 preContactFacing = player.FacingXZ;

        // Audit F03: releasing a held ball. The ball leaves the hands onto the foot contact point
        // and the normal kick path below plays it; from this tick it is a free ball again.
        if (ball.HeldByPlayerId == player.Id)
        {
            Vector2 releaseAim = new(cmd.KickAimDirectionXZ.X, cmd.KickAimDirectionXZ.Z);
            releaseAim = SimMath.SafeNormalize(releaseAim, player.FacingXZ);

            ball.HeldByPlayerId = null;
            ball.HeldReleaseDelaySeconds = 0f;
            ball.Position = new Vector3(
                player.Position.X + releaseAim.X * 0.45f,
                0.11f,
                player.Position.Z + releaseAim.Y * 0.45f);
            ball.PreviousPosition = ball.Position;
            ball.Velocity = Vector3.Zero;
            ball.AngularVelocity = Vector3.Zero;
        }

        // Goalkeeper Save & Parry.
        // Audit F12: a save requires a ball actually travelling toward the keeper's own goal and
        // inside the keeper's own penalty area. The old check accepted any fast ball with an
        // opposing last touch, so a keeper could "save" a rebound or a back-pass moving away.
        // A6.6: the handling permission itself is the law's (GoalkeeperLawModel), not a last-touch team
        // test. That is what lets a deflected team-mate ball be caught while a deliberate back-pass is
        // still refused, and it is the same verdict the keeper's own decision used.
        if (player.Role == TacticalRole.Goalkeeper && KeeperMayHandle(player, ball) && ball.Velocity.Length() > 6.5f)
        {
            float ownGoalX = player.Position.X >= 0f ? _pitch.HalfLength : -_pitch.HalfLength;
            bool movingTowardOwnGoal = ownGoalX > 0f ? ball.Velocity.X > 0f : ball.Velocity.X < 0f;

            if (movingTowardOwnGoal)
            {
                float shotSpeed = ball.Velocity.Length();
                Vector2 relXZ = new(ball.Position.X - player.Position.X, ball.Position.Z - player.Position.Z);
                Vector2 perpFacing = player.FacingXZ.LengthSquared() > 1e-4f
                    ? new Vector2(-player.FacingXZ.Y, player.FacingXZ.X)
                    : new Vector2(0f, 1f);
                float centerlineOffset = player.IsDiving
                    ? float.MaxValue
                    : MathF.Abs(Vector2.Dot(relXZ, perpFacing));
                if (shotSpeed < BallContactRules.KeeperCatchSpeed(player.Attributes.GoalkeepingReflex01, centerlineOffset))
                {
                    // Clean Catch — audit F03: the ball is authoritatively held in the hands, not a
                    // loose ball nudged 0.42 m in front. It follows the keeper, is excluded from
                    // physics and from every contact, and is only released by a deliberate kick.
                    ball.Position = HeldBallPosition(player);
                    ball.PreviousPosition = ball.Position;
                    ball.Velocity = Vector3.Zero;
                    ball.AngularVelocity = Vector3.Zero;
                    ball.HeldByPlayerId = player.Id;
                    ball.HeldReleaseDelaySeconds = BallContactRules.KeeperHoldSeconds;
                    ball.LastTouchedByPlayerId = player.Id;
                    ball.LastTouchedByTeam = player.Team;
                    player.KickRecoveryTimer = 0.15f;
                    player.DribbleTouchTimer = 0f;
                    player.LastExecutionDiagnostic = "GK:CleanCatch";
                    EmitContact(player, BallContactKind.Save, ball);
                }
                else
                {
                    // Audit F02 + ai67: drive the parry outward away from the own goal line and wide of the goal mouth.
                    // For an angled shot from a flank (|incomingDir.Y| > 0.35), deflect away from the shooter's side
                    // (continuing across/wide past the far post or out toward the flank) rather than reversing along
                    // -incomingXZ straight back onto the shooter's foot.
                    Vector2 incomingXZ = new(ball.Velocity.X, ball.Velocity.Z);
                    Vector2 incomingDir = SimMath.SafeNormalize(incomingXZ, -player.FacingXZ);
                    Vector2 outward = new(-MathF.Sign(ownGoalX), 0f);
                    float sideSign = MathF.Abs(incomingDir.Y) > 0.35f
                        ? MathF.Sign(incomingDir.Y)
                        : (ball.Position.Z >= player.Position.Z ? 1f : -1f);
                    Vector2 parryDir = SimMath.SafeNormalize(outward * 0.85f + new Vector2(0f, sideSign * 1.15f), outward);

                    float parrySpeed = Math.Clamp(shotSpeed * 0.45f, 6.0f, 12.0f);
                    ball.Velocity = new Vector3(parryDir.X * parrySpeed, 1.4f, parryDir.Y * parrySpeed);
                    // Controlled rolling spin matching the new direction; incoming spin is discarded.
                    ball.AngularVelocity = new Vector3(parryDir.Y * 6f, 0f, -parryDir.X * 6f);

                    ball.LastTouchedByPlayerId = player.Id;
                    ball.LastTouchedByTeam = player.Team;
                    player.KickRecoveryTimer = 0.35f;
                    player.LastExecutionDiagnostic = "GK:ReflexParry";
                    EmitContact(player, BallContactKind.Save, ball, isParry: true);
                }
                return;
            }
        }

        // A6.5b: the claim. A keeper whose hands are legal gathers a ball he meets in the air, whether or not
        // the ball is travelling toward his own goal.
        //
        // Why it is separate from the save above: the save exists for a shot, and it is gated on the ball moving
        // at his goal at pace. A cross dropping onto the penalty spot has almost no horizontal velocity by the
        // time it arrives, so the save branch never saw it and the keeper "controlled" it with a foot — which is
        // to say no keeper in this simulation could claim a cross. The missing physical action was the handling
        // itself, not the decision to go for the ball (which A6.5b's GoalkeeperClaim decides).
        //
        // The height band is the contact model's own: above the torso a keeper's body cannot play the ball, and
        // below the handling height he must use his hands. A ball he can hold is caught; one arriving faster than
        // he can hold is punched clear, away from his own goal so the punch can never become an own goal (F02).
        if (player.Role == TacticalRole.Goalkeeper && KeeperMayHandle(player, ball) &&
            ball.Position.Y - player.Position.Y > BallContactRules.TorsoContactHeight)
        {
            float ownGoalX = player.Position.X >= 0f ? _pitch.HalfLength : -_pitch.HalfLength;
            float arrivalSpeed = ball.Velocity.Length();

            if (arrivalSpeed < BallContactRules.KeeperCatchSpeed(player.Attributes.GoalkeepingReflex01))
            {
                ball.Position = HeldBallPosition(player);
                ball.PreviousPosition = ball.Position;
                ball.Velocity = Vector3.Zero;
                ball.AngularVelocity = Vector3.Zero;
                ball.HeldByPlayerId = player.Id;
                ball.HeldReleaseDelaySeconds = BallContactRules.KeeperHoldSeconds;
                ball.LastTouchedByPlayerId = player.Id;
                ball.LastTouchedByTeam = player.Team;
                player.KickRecoveryTimer = 0.15f;
                player.DribbleTouchTimer = 0f;
                player.LastExecutionDiagnostic = "GK:CrossClaim";
                EmitContact(player, BallContactKind.Save, ball);
            }
            else
            {
                // A punch, not a parry: the ball goes upfield and wide rather than back along its own path. A
                // cross arriving at 20 m/s did not come at the goal, so "back where it came from" is a ball
                // across his own face.
                Vector2 outward = new(-MathF.Sign(ownGoalX), 0f);
                float sideSign = ball.Position.Z >= 0f ? 1f : -1f;
                Vector2 punchDir = SimMath.SafeNormalize(
                    outward + new Vector2(0f, sideSign * 0.85f), player.FacingXZ);

                float punchSpeed = Math.Clamp(arrivalSpeed * 0.45f, 6.0f, 12.0f);
                ball.Velocity = new Vector3(punchDir.X * punchSpeed, 1.4f, punchDir.Y * punchSpeed);
                ball.AngularVelocity = new Vector3(punchDir.Y * 6f, 0f, -punchDir.X * 6f);

                ball.LastTouchedByPlayerId = player.Id;
                ball.LastTouchedByTeam = player.Team;
                player.KickRecoveryTimer = 0.45f;
                player.LastExecutionDiagnostic = "GK:PunchClear";
                EmitContact(player, BallContactKind.Save, ball, isParry: true, punchedClearance: true);
            }

            return;
        }

        float pressure01 = BallContactRules.PressureAtContact(player.Position, player.Team, allPlayers);

        // Case 1: Explicit Kick Intention (Passes & Shots)
        if (cmd.KickType != KickIntentType.None)
        {
            Vector2 aimXZ = new(cmd.KickAimDirectionXZ.X, cmd.KickAimDirectionXZ.Z);
            if (aimXZ.LengthSquared() < 1e-4f)
                aimXZ = player.FacingXZ;
            else
                aimXZ = Vector2.Normalize(aimXZ);

            // Alignment is judged on the body facing BEFORE the kick turns the player (audit F18):
            // the old code assigned FacingXZ = aim first, so the dot product was always 1.
            float bodyAlignment = Math.Clamp(Vector2.Dot(aimXZ, preContactFacing), -1f, 1f);
            float alignmentQuality = 0.75f + 0.25f * bodyAlignment;

            // Strong/weak-side strike: shooting across the body to the weak-foot side is less
            // accurate (an outside-of-the-foot or weak-foot contact).
            bool isShotIntent = cmd.KickType is KickIntentType.Shot or KickIntentType.CurledShot
                or KickIntentType.ChipShot or KickIntentType.TrivelaShot;
            float footPenalty = 1f;
            string strikeNote = string.Empty;
            if (isShotIntent)
            {
                Vector2 rightOfBody = new(-preContactFacing.Y, preContactFacing.X);
                float aimSide = Vector2.Dot(aimXZ, rightOfBody);
                bool leftFooted = player.Attributes.PreferredFoot == Footedness.Left;
                bool acrossBody = aimSide * (leftFooted ? -1f : 1f) < -0.22f;
                footPenalty = acrossBody ? 0.84f : 1f;
                strikeNote = acrossBody ? " OffFoot" : " StrongFoot";
            }

            float fatigue01 = 1.0f - Math.Clamp(player.Stamina01, 0f, 1f);
            float pressurePenalty = 0.25f * pressure01 * (1.0f - player.Attributes.Composure01);
            float fatiguePenalty = _cognitiveError ? 0.10f * fatigue01 : 0f;
            float effectiveAccuracy = Math.Clamp(
                player.Attributes.FootAccuracy01 * alignmentQuality * footPenalty * (1.0f - pressurePenalty - fatiguePenalty),
                0.20f, 1.0f);

            player.FacingXZ = aimXZ;

            // Skill-anchored execution scatter: elite/default passers (FootAccuracy01 >= 0.72) stay crisp
            // (~0.6° 1σ straight, ~1.4° turned, ~1% weight error), while lower-tier amateurs (< 0.72)
            // keep short passes playable and lose accuracy mainly on longer or pressured deliveries.
            float basePower01 = Math.Clamp(cmd.KickPower01, 0.15f, 1.0f);
            float distanceScale = 0.55f + 0.80f * basePower01;
            float amateurDeficit = MathF.Max(0f, 0.72f - player.Attributes.FootAccuracy01)
                                   * (1.0f + 0.65f * pressure01) * distanceScale;
            float maxAngularErrorRad = (1.0f - effectiveAccuracy) * (isShotIntent ? 0.22f : 0.15f)
                                       + amateurDeficit * (isShotIntent ? 0.65f : 1.05f);
            float angularError = Math.Clamp(
                rng.NextGaussian(0f, maxAngularErrorRad * 0.42f),
                -maxAngularErrorRad * 1.25f,
                maxAngularErrorRad * 1.25f);
            float cosE = MathF.Cos(angularError);
            float sinE = MathF.Sin(angularError);
            Vector2 actualDirXZ = new(
                aimXZ.X * cosE - aimXZ.Y * sinE,
                aimXZ.X * sinE + aimXZ.Y * cosE);

            float power01 = basePower01;
            bool isPassIntent = cmd.KickType is KickIntentType.GroundPass or KickIntentType.ThroughPass
                or KickIntentType.DrivenPass or KickIntentType.LoftedPass
                or KickIntentType.LobbedThroughPass or KickIntentType.Cross;
            if (isPassIntent)
            {
                float maxPowerError = (1.0f - effectiveAccuracy) * 0.16f + amateurDeficit * 1.15f;
                float powerNoise = Math.Clamp(
                    rng.NextGaussian(0f, maxPowerError * 0.42f),
                    -maxPowerError * 1.25f,
                    maxPowerError * 1.25f);
                power01 = Math.Clamp(power01 + powerNoise, 0.15f, 1.0f);
            }

            Vector3 launchVel;
            Vector3 launchSpin = Vector3.Zero;

            switch (cmd.KickType)
            {
                case KickIntentType.GroundPass:
                case KickIntentType.ThroughPass:
                {
                    // Launch geometry lives in KickLaunchModel (A5.5) so the AI's flight prediction and the
                    // execution cannot drift apart.
                    KickLaunch launch = KickLaunchModel.For(cmd.KickType, power01, actualDirXZ, cmd.RequestedCurveSpin);
                    launchVel = launch.Velocity;
                    launchSpin = launch.Spin;
                    player.KickRecoveryTimer = 0.26f;
                    break;
                }
                case KickIntentType.DrivenPass:
                {
                    KickLaunch launch = KickLaunchModel.For(cmd.KickType, power01, actualDirXZ, cmd.RequestedCurveSpin);
                    launchVel = launch.Velocity;
                    launchSpin = launch.Spin;
                    player.KickRecoveryTimer = 0.28f;
                    break;
                }
                case KickIntentType.LoftedPass:
                case KickIntentType.LobbedThroughPass:
                {
                    KickLaunch launch = KickLaunchModel.For(cmd.KickType, power01, actualDirXZ, cmd.RequestedCurveSpin);
                    launchVel = launch.Velocity;
                    launchSpin = launch.Spin;
                    player.KickRecoveryTimer = 0.30f;
                    break;
                }
                case KickIntentType.Cross:
                {
                    KickLaunch launch = KickLaunchModel.For(cmd.KickType, power01, actualDirXZ, cmd.RequestedCurveSpin);
                    launchVel = launch.Velocity;
                    launchSpin = launch.Spin;
                    player.KickRecoveryTimer = 0.32f;
                    break;
                }
                case KickIntentType.Shot:
                case KickIntentType.CurledShot:
                case KickIntentType.ChipShot:
                case KickIntentType.TrivelaShot:
                {
                    // FIFA-style power curve: a tap is a low driven shot, 80–90 % is the sweet spot
                    // under the bar, and full power sails over it. The launch height is solved from
                    // the distance to the goal line, so the same power behaves sensibly at any range.
                    launchVel = ResolveShotLaunch(player, ball, actualDirXZ, power01, cmd.KickType,
                        cmd.RequestedCurveSpin, out launchSpin);
                    player.KickRecoveryTimer = 0.35f;
                    break;
                }
                case KickIntentType.Header:
                {
                    float speed = Math.Clamp(12.0f + power01 * 8.0f, 11.0f, 20.0f);
                    launchVel = new Vector3(actualDirXZ.X * speed, 0.5f + power01 * 1.5f, actualDirXZ.Y * speed);
                    player.KickRecoveryTimer = 0.32f;
                    break;
                }
                case KickIntentType.Clearance:
                default:
                {
                    float horizSpeed = 19.0f + power01 * 9.0f;
                    launchVel = new Vector3(actualDirXZ.X * horizSpeed, 8.5f + power01 * 4.5f, actualDirXZ.Y * horizSpeed);
                    player.KickRecoveryTimer = 0.35f;
                    break;
                }
            }

            ball.Velocity = launchVel;
            ball.AngularVelocity = launchSpin;
            ball.LastTouchedByPlayerId = player.Id;
            ball.LastTouchedByTeam = player.Team;
            // A deliberate kick ends the post-tackle protection: the pass/shot is a normal loose
            // ball the opponent may read and intercept.
            if (player.Id == _tackleShieldPlayerId)
            {
                _tackleShieldPlayerId = -1;
                _tackleShieldSeconds = 0f;
            }
            player.LastExecutionDiagnostic =
                $"Kick:{cmd.KickType} Pwr={power01 * 100f:F0}% Align={alignmentQuality * 100f:F0}%{strikeNote}";
            EmitContact(player, BallContactKind.Kick, ball, cmd.KickType, cmd.IntendedReceiverId);
            return;
        }

        // Case 2: Standing Tackle Dispossession (Cleanly wins the ball into the tackler's stride)
        if (cmd.RequestTackle)
        {
            Vector2 winDir = cmd.DesiredMoveDirectionXZ.LengthSquared() > 1e-4f
                ? Vector2.Normalize(cmd.DesiredMoveDirectionXZ)
                : player.FacingXZ;

            // Place the won ball just in front of the tackler's stride so they take control. The
            // ball keeps only a fraction of the tackler's run: the old +1.8 m/s on top of full sprint
            // launched it 2 m away from the player who had just won it.
            ball.Position = new Vector3(
                player.Position.X + winDir.X * 0.45f,
                0.11f,
                player.Position.Z + winDir.Y * 0.45f);
            ball.Velocity = new Vector3(
                player.Velocity.X * 0.55f + winDir.X * 0.6f,
                0.1f,
                player.Velocity.Z * 0.55f + winDir.Y * 0.6f);
            ball.AngularVelocity = Vector3.Zero;
            ball.LastTouchedByPlayerId = player.Id;
            ball.LastTouchedByTeam = player.Team;
            // The winner must be able to take the ball they just won: a long touch lock here is what
            // let the ball roll away towards the recovering victim.
            player.KickRecoveryTimer = 0.08f;
            player.LastExecutionDiagnostic = "TackleWonBall!";
            LockBallToToucher(player.Id);
            _tackleShieldPlayerId = player.Id;
            _tackleShieldSeconds = TackleShieldSeconds;
            EmitContact(player, BallContactKind.Tackle, ball);
            return;
        }

        // Case 3: controlled touch — a cushioned first touch and a dribble that keeps the ball at
        // the feet, plus physical dribble moves (CloseControl, BodyFeint, CutBack, KnockOn).
        bool isMoving = cmd.DesiredMoveDirectionXZ.LengthSquared() > 1e-4f;
        bool isCloseControlDribble = player.FeintPhase == DribbleFeintPhase.None &&
                                     cmd.DribbleIntent.Kind == DribbleKind.CloseControl &&
                                     !cmd.ShieldBall;
        Vector2 controlDirXZ = isMoving ? Vector2.Normalize(cmd.DesiredMoveDirectionXZ) : player.FacingXZ;
        float sweetSpotLeadDist = !isMoving || isCloseControlDribble
            ? 0.30f
            : (cmd.Sprint ? 0.53f + (1.0f - player.Attributes.Dribbling01) * 0.14f : 0.42f);

        Vector2 ballXZ = new(ball.Position.X, ball.Position.Z);
        Vector2 playerXZ = new(player.Position.X, player.Position.Z);
        Vector2 playerVelXZ = new(player.Velocity.X, player.Velocity.Z);
        Vector2 sweetSpotXZ = playerXZ + controlDirXZ * sweetSpotLeadDist;
        Vector2 toSweetSpot = sweetSpotXZ - ballXZ;

        bool isFirstTouchReception = ball.LastTouchedByPlayerId != player.Id;

        // First-touch quality: a sure touch kills almost all of the incoming pace and keeps the ball
        // on the player's foot; a poor one lets the ball run away from them.
        float controlQuality = Math.Clamp(
            0.50f * player.Attributes.FirstTouch01 +
            0.30f * player.Balance01 +
            0.20f * player.ControlQuality01, 0.15f, 1f);

        // A7.5: one owner for execution error. A body under pressure or short of stamina controls the
        // ball less well — the touch keeps more of the pass's pace and (through the intent blend in A7.4)
        // realises less of the planned touch. Zero at no pressure and full stamina, so an untouched,
        // fresh player's first touch is exactly the pre-A7.5 cushion. This is also the only place the
        // four error sources of A7.5 meet the ball, so the A7 exit gate's "pressure reduces control
        // quality" clause is measured on this number.
        if (_cognitiveError && isFirstTouchReception)
        {
            float executionError = AI.PlayerCognitiveState.ExecutionError01(
                player.Attributes, player.Stamina01, pressure01);
            if (executionError > 0f)
                controlQuality = Math.Clamp(controlQuality * (1f - executionError), 0.15f, 1f);
        }

        if (isFirstTouchReception)
        {
            Vector2 incomingXZ = new(ball.Velocity.X, ball.Velocity.Z);
            float incomingSpeed = incomingXZ.Length();

            // Incoming pace retained by the touch: near zero for a clean trap, slightly heavier bobble for
            // low-touch or pressed amateurs (neutral for controlQuality >= 0.68 so elite/default touches stay crisp).
            float bobbleScale = 0.30f + 0.30f * MathF.Max(0f, 0.68f - controlQuality);
            Vector2 retained = incomingSpeed > 1e-4f
                ? incomingXZ * ((1f - controlQuality) * bobbleScale)
                : Vector2.Zero;

            // Gentle settle velocity toward the sweet spot (no position jump): a ball already past
            // the foot is checked back, a ball short of it is nudged on.
            float toSweetSpotLen = toSweetSpot.Length();
            Vector2 settleDir = toSweetSpotLen > 1e-4f ? toSweetSpot / toSweetSpotLen : Vector2.Zero;
            float settleSpeed = MathF.Min(0.9f, 0.35f + toSweetSpotLen * 1.2f);

            Vector2 cushionedVel = playerVelXZ * 0.95f + settleDir * settleSpeed + retained;
            float maxFirstTouchSpeed = playerVelXZ.Length() + 1.2f + (1f - controlQuality) * incomingSpeed * 0.15f;
            cushionedVel = ClampVectorLength(cushionedVel, maxFirstTouchSpeed);

            // A7.4: the planned touch shapes a contact that already passed reach, height, orientation and
            // arbitration. A neutral intent (the locked human, training, replay, every fixture) skips this
            // branch entirely, so the pre-A7.4 cushion is reproduced bit for bit.
            ReceptionIntent receptionIntent = cmd.ReceptionIntent;
            if (receptionIntent.IsPlanned)
            {
                Vector2 touchDirection = cmd.DesiredFacingDirectionXZ.LengthSquared() > 1e-6f
                    ? cmd.DesiredFacingDirectionXZ
                    : controlDirXZ;

                // A7.5: how wrong the plan's anticipation was — the distance between where the receiver
                // expected to meet the ball and where it actually is at this contact. Execution owns the
                // ball's true position here; the intent owns only what the receiver believed. The whole
                // A7.5 mechanism (four error sources and this) is ablated by EnableCognitiveError, so the
                // off run is the previous build rather than a near-miss of it.
                float anticipationError = _cognitiveError
                    ? Vector2.Distance(ballXZ, receptionIntent.MeetingPointXZ)
                    : 0f;

                cushionedVel = ReceptionTouchModel.Resolve(
                    receptionIntent, cushionedVel, playerVelXZ, incomingXZ, controlQuality,
                    touchDirection, maxFirstTouchSpeed, anticipationError);
            }

            ball.Velocity = new Vector3(cushionedVel.X, MathF.Min(ball.Velocity.Y * 0.10f, 0.20f), cushionedVel.Y);

            // The cushion may nudge the ball a few centimetres onto the foot, never by the old 55 %
            // lerp (that was a ~1 m teleport, which the eye reads as a kick).
            Vector2 correction = ClampVectorLength(toSweetSpot, 0.15f);
            ball.Position = new Vector3(ballXZ.X + correction.X, MathF.Min(ball.Position.Y, 0.15f), ballXZ.Y + correction.Y);

            player.DribbleTouchTimer = 0.07f;
            player.LastExecutionDiagnostic = receptionIntent.IsPlanned
                ? $"FirstTouchCushion:{receptionIntent.Describe()}"
                : "FirstTouchCushion";
        }
        else if (player.FeintPhase != DribbleFeintPhase.None)
        {
            // Batch 2.2: physical dribble-move / feint ball touches.
            Vector2 moveExitDir = player.FeintExitDirXZ.LengthSquared() > 1e-4f
                ? Vector2.Normalize(player.FeintExitDirXZ)
                : controlDirXZ;
            float dribbling01 = player.Attributes.Dribbling01;

            if (player.ActiveDribbleMove == DribbleKind.KnockOn)
            {
                if (player.PendingDribbleMoveTouch)
                {
                    float pushSpeed = Math.Clamp(playerVelXZ.Length() + 2.8f + 1.0f * dribbling01, 5.5f, 12.2f);
                    // Trim push speed slightly when heading close to a pitch boundary so knock-ons stay playable.
                    float distToX = _pitch.HalfLength - MathF.Abs(ballXZ.X + moveExitDir.X * 2.0f);
                    float distToZ = _pitch.HalfWidth - MathF.Abs(ballXZ.Y + moveExitDir.Y * 2.0f);
                    float boundaryClearance = MathF.Min(distToX, distToZ);
                    if (boundaryClearance < 2.5f)
                        pushSpeed *= Math.Clamp(0.55f + 0.18f * boundaryClearance, 0.50f, 1.0f);

                    Vector2 knockVel = moveExitDir * pushSpeed;
                    ball.Velocity = new Vector3(knockVel.X, MathF.Min(ball.Velocity.Y * 0.10f, 0.18f), knockVel.Y);
                    Vector2 leadNudge = ClampVectorLength((playerXZ + moveExitDir * 0.65f) - ballXZ, 0.25f);
                    ball.Position = new Vector3(ballXZ.X + leadNudge.X, MathF.Min(ball.Position.Y, 0.15f), ballXZ.Y + leadNudge.Y);
                    player.DribbleTouchTimer = 0.22f;
                    player.PendingDribbleMoveTouch = false;
                    player.LastExecutionDiagnostic = "KnockOn";
                    controlDirXZ = moveExitDir;
                }
                else
                {
                    // Let the knock-on ball run ahead during its burst window without pulling it back.
                    player.DribbleTouchTimer = 0.06f;
                    player.LastExecutionDiagnostic = "KnockOnChase";
                }
            }
            else if (player.ActiveDribbleMove == DribbleKind.CutBack)
            {
                if (player.FeintPhase == DribbleFeintPhase.Sell)
                {
                    Vector2 brakeVel = playerVelXZ * 0.20f + moveExitDir * 0.65f;
                    ball.Velocity = new Vector3(brakeVel.X, MathF.Min(ball.Velocity.Y * 0.08f, 0.15f), brakeVel.Y);
                    Vector2 dragSpot = playerXZ + moveExitDir * 0.30f;
                    Vector2 dragCorrection = ClampVectorLength(dragSpot - ballXZ, 0.18f);
                    ball.Position = new Vector3(ballXZ.X + dragCorrection.X, MathF.Min(ball.Position.Y, 0.15f), ballXZ.Y + dragCorrection.Y);
                    player.DribbleTouchTimer = 0.05f;
                    player.PendingDribbleMoveTouch = false;
                    player.LastExecutionDiagnostic = "CutBackPlant";
                }
                else
                {
                    float dragSpeed = player.PendingDribbleMoveTouch
                        ? (3.4f + 1.4f * dribbling01)
                        : MathF.Max(playerVelXZ.Length() + 1.2f, 2.8f);
                    Vector2 dragVel = moveExitDir * dragSpeed;
                    ball.Velocity = new Vector3(dragVel.X, MathF.Min(ball.Velocity.Y * 0.10f, 0.16f), dragVel.Y);
                    Vector2 dragSpot = playerXZ + moveExitDir * 0.45f;
                    Vector2 dragCorrection = ClampVectorLength(dragSpot - ballXZ, 0.18f);
                    ball.Position = new Vector3(ballXZ.X + dragCorrection.X, MathF.Min(ball.Position.Y, 0.15f), ballXZ.Y + dragCorrection.Y);
                    player.DribbleTouchTimer = player.PendingDribbleMoveTouch ? 0.12f : 0.04f;
                    player.PendingDribbleMoveTouch = false;
                    player.LastExecutionDiagnostic = "CutBackExit";
                    controlDirXZ = moveExitDir;
                }
            }
            else
            {
                // BodyFeintLeft / BodyFeintRight
                if (player.FeintPhase == DribbleFeintPhase.Sell)
                {
                    Vector2 sellDir = player.FeintSellDirXZ.LengthSquared() > 1e-4f
                        ? Vector2.Normalize(player.FeintSellDirXZ)
                        : controlDirXZ;
                    Vector2 sellSide = new(-sellDir.Y, sellDir.X);
                    Vector2 sellSpot = playerXZ + sellDir * 0.36f + sellSide * (player.FeintSideSign * 0.18f);
                    Vector2 toSellSpot = sellSpot - ballXZ;
                    Vector2 sellVel = ClampVectorLength(playerVelXZ * 0.85f + ClampVectorLength(toSellSpot * 6.5f, 2.4f),
                        playerVelXZ.Length() + 2.4f);
                    ball.Velocity = new Vector3(sellVel.X, MathF.Min(ball.Velocity.Y * 0.10f, 0.16f), sellVel.Y);
                    Vector2 correction = ClampVectorLength(toSellSpot, 0.14f);
                    ball.Position = new Vector3(ballXZ.X + correction.X, MathF.Min(ball.Position.Y, 0.15f), ballXZ.Y + correction.Y);
                    player.DribbleTouchTimer = 0.04f;
                    player.PendingDribbleMoveTouch = false;
                    player.LastExecutionDiagnostic = "BodyFeintSell";
                    controlDirXZ = sellDir;
                }
                else
                {
                    if (player.PendingDribbleMoveTouch)
                    {
                        float exitSpeed = Math.Clamp(
                            MathF.Max(playerVelXZ.Length() * 0.65f, 3.4f) + 1.7f + 1.5f * dribbling01,
                            4.5f, 8.8f);
                        Vector2 exitVel = moveExitDir * exitSpeed;
                        ball.Velocity = new Vector3(exitVel.X, MathF.Min(ball.Velocity.Y * 0.10f, 0.18f), exitVel.Y);
                        Vector2 exitSpot = playerXZ + moveExitDir * 0.50f;
                        Vector2 correction = ClampVectorLength(exitSpot - ballXZ, 0.20f);
                        ball.Position = new Vector3(ballXZ.X + correction.X, MathF.Min(ball.Position.Y, 0.15f), ballXZ.Y + correction.Y);
                        player.DribbleTouchTimer = 0.14f;
                        player.PendingDribbleMoveTouch = false;
                        player.LastExecutionDiagnostic = "BodyFeintExit";
                    }
                    else
                    {
                        Vector2 exitSpot = playerXZ + moveExitDir * 0.42f;
                        Vector2 toExit = exitSpot - ballXZ;
                        Vector2 spring = ClampVectorLength(toExit * 6.5f, 2.8f);
                        Vector2 targetVel = ClampVectorLength(playerVelXZ + spring, playerVelXZ.Length() + 2.8f);
                        ball.Velocity = new Vector3(targetVel.X, MathF.Min(ball.Velocity.Y * 0.12f, 0.18f), targetVel.Y);
                        Vector2 correction = ClampVectorLength(toExit, 0.12f);
                        ball.Position = new Vector3(ballXZ.X + correction.X, MathF.Min(ball.Position.Y, 0.15f), ballXZ.Y + correction.Y);
                        player.DribbleTouchTimer = 0.04f;
                        player.LastExecutionDiagnostic = "BodyFeintExit";
                    }
                    controlDirXZ = moveExitDir;
                }
            }
        }
        else
        {
            // Dribble touch: a spring that keeps the ball inside a short carry distance. CloseControl
            // tightens the spring and lead so pivots stay glued to the carrier's boots.
            float springGain = isCloseControlDribble ? 7.5f : 6.0f;
            float maxSpringSpeed = isCloseControlDribble ? 3.0f : 2.6f;
            Vector2 spring = ClampVectorLength(toSweetSpot * springGain, maxSpringSpeed);
            Vector2 targetVel = ClampVectorLength(
                playerVelXZ + spring, playerVelXZ.Length() + maxSpringSpeed);

            ball.Velocity = new Vector3(targetVel.X, MathF.Min(ball.Velocity.Y * 0.12f, 0.20f), targetVel.Y);

            Vector2 correction = ClampVectorLength(toSweetSpot, 0.10f);
            ball.Position = new Vector3(ballXZ.X + correction.X, MathF.Min(ball.Position.Y, 0.15f), ballXZ.Y + correction.Y);

            player.DribbleTouchTimer = isCloseControlDribble ? 0.035f : 0.04f;
            player.LastExecutionDiagnostic = isCloseControlDribble
                ? "CloseControl"
                : (cmd.Sprint ? "SprintDribble" : "CloseDribble");
        }

        ball.AngularVelocity = new Vector3(controlDirXZ.Y * 6f, 0f, -controlDirXZ.X * 6f);
        ball.LastTouchedByPlayerId = player.Id;
        ball.LastTouchedByTeam = player.Team;
        LockBallToToucher(player.Id);
        EmitContact(player, BallContactKind.Collection, ball);
    }

    /// <summary>
    /// Gives the player who just controlled the ball a very short exclusive claim on it. Without
    /// this, two players standing on the same spot re-touched the ball on alternating ticks and
    /// threw it back and forth between their feet (the "something weird" and camera shake when two
    /// AI players get close). Only an opponent's tackle can break the claim.
    /// </summary>
    private void LockBallToToucher(int playerId)
    {
        _controlLockPlayerId = playerId;
        _controlLockSeconds = ControlLockSeconds;
    }

    private static Vector2 ClampVectorLength(Vector2 v, float maxLength)
    {
        float length = v.Length();
        if (!float.IsFinite(length) || length <= maxLength || length <= 1e-5f) return v;
        return v * (maxLength / length);
    }

    /// <summary>True while <paramref name="ownerId"/> is still physically on the ball.</summary>
    private static bool OwnerIsStillOnTheBall(
        IReadOnlyList<FootballerState> players,
        int ownerId,
        BallState ball)
    {
        FootballerState? owner = FindActivePlayer(players, ownerId);
        if (owner is null || !owner.AvailableToKick) return false;

        float reach = BallContactRules.ReachRadius(
            owner.Attributes.ReachRadius,
            owner.Role == TacticalRole.Goalkeeper,
            owner.IsDiving,
            requestingTackle: false,
            receivingOrDribbling: true);
        return Vector2.Distance(
            new Vector2(owner.Position.X, owner.Position.Z),
            new Vector2(ball.Position.X, ball.Position.Z)) <= reach;
    }

    /// <summary>
    /// FIFA-style shot launch: horizontal speed grows with power while the height at the goal line
    /// follows a curve whose sweet spot is ~80–90 %; 100 % clears the bar. The vertical speed is
    /// solved from the distance to the goal line so the same power works at any range.
    /// </summary>
    private Vector3 ResolveShotLaunch(
        FootballerState player,
        BallState ball,
        Vector2 dir,
        float power01,
        KickIntentType type,
        float curveRequest,
        out Vector3 spin)
    {
        float speed = type switch
        {
            KickIntentType.CurledShot => Math.Clamp(19f + 8f * power01, 22f, 28f),
            KickIntentType.TrivelaShot => Math.Clamp(21f + 9f * power01, 24f, 30f),
            KickIntentType.ChipShot => Math.Clamp(13f + 6f * power01, 14f, 20f),
            _ => Math.Clamp(22.5f + 11.5f * power01, 25f, 31.5f)
        };

        // Audit F18: ShotPowerMax was another advertised-but-inert attribute (the shot speed was
        // hard-coded). Scaling by it keeps the 31 m/s default identical and makes a weaker shooter
        // weaker; the launch height below is solved from the resulting speed, so aim stays honest.
        speed *= player.Attributes.ShotPowerMax / 31.0f;

        float goalLineX = dir.X >= 0f ? _pitch.HalfLength : -_pitch.HalfLength;
        float dx = goalLineX - player.Position.X;
        float distanceToGoal = Math.Clamp(
            MathF.Abs(dx / MathF.Max(0.2f, MathF.Abs(dir.X))), 3f, 60f);

        float targetHeight = ShotTargetHeight(power01);
        if (type == KickIntentType.CurledShot)
            targetHeight += 0.10f;   // slower flight drops more, so aim a little higher
        else if (type == KickIntentType.TrivelaShot)
            targetHeight += 0.0f;
        else if (type == KickIntentType.ChipShot)
            targetHeight = 1.20f;    // a chip must drop under the bar, not clear it

        float flightTime = MathF.Max(0.16f, distanceToGoal / speed * 1.10f);
        float vertical = (targetHeight - ball.Position.Y
                          + 0.5f * SimConstants.Gravity * flightTime * flightTime) / flightTime;
        vertical = Math.Clamp(vertical, 0.5f, 20f);
        if (type == KickIntentType.ChipShot)
            vertical = MathF.Max(vertical, 5.5f);

        // Sidespin bends the ball back toward the goal centre from the aimed corner; a trivela
        // bends the other way. The controller already signs the request.
        float curve = MathF.Abs(curveRequest) > 0.05f ? curveRequest : 0f;
        spin = type switch
        {
            // A visible curler that bends back toward the goal centre from the aimed corner.
            KickIntentType.CurledShot => new Vector3(dir.Y * 10f, (curve == 0f ? 1f : curve) * 55f, -dir.X * 10f),
            // Trivela: outside-foot contact, a flatter and slightly weaker bend than the finesse.
            KickIntentType.TrivelaShot => new Vector3(dir.Y * 10f, (curve == 0f ? 1f : curve) * 50f, -dir.X * 10f),
            KickIntentType.ChipShot => new Vector3(-dir.Y * 18f, 0f, dir.X * 18f),
            _ => new Vector3(dir.Y * 12f, 0f, -dir.X * 12f)
        };

        return new Vector3(dir.X * speed, vertical, dir.Y * speed);
    }

    /// <summary>
    /// Height the shot should reach at the goal line for a given power. Low power stays on the deck,
    /// ~85 % is just under the crossbar, and 100 % flies over.
    /// </summary>
    private static float ShotTargetHeight(float power01)
    {
        if (power01 <= 0.36f) return 0.28f;
        if (power01 <= 0.75f) return 0.28f + (power01 - 0.36f) / 0.39f * 2.20f;
        if (power01 <= 0.92f) return 2.48f + (power01 - 0.75f) / 0.17f * 0.70f;
        return 3.18f + (power01 - 0.92f) / 0.08f * 1.50f;
    }

    /// <summary>
    /// Publishes a play/touch for the rules engine. Emitted exactly where the ball's
    /// <see cref="BallState.LastTouchedByPlayerId"/> is mutated, so a contact can never be missed.
    /// </summary>
    private void EmitContact(
        FootballerState player,
        BallContactKind kind,
        BallState ball,
        KickIntentType intent = KickIntentType.None,
        int? intendedReceiverId = null,
        bool isParry = false,
        bool punchedClearance = false,
        bool isSpill = false)
    {
        // A6.6: the ball's play history moves with its last touch, so a law that distinguishes a
        // deliberate kick from a deflection (the keeper's back-pass restriction) reads the same fact the
        // ownership model does. One write per contact, in the one place every contact passes through.
        ball.LastPlay = new BallLastPlay(kind, intent, player.Id, player.Team)
        {
            PunchedClearance = punchedClearance
        };

        ContactEvents.Add(new BallContactEvent(_currentTick, kind, player.Id, player.Team, ball.Position)
        {
            Intent = intent,
            IntendedReceiverId = intendedReceiverId,
            IsParry = isParry,
            IsSpill = isSpill
        });
    }

    /// <summary>
    /// A6.6: whether this keeper may use his hands for this ball right now.
    ///
    /// The execution layer knows the ball's play history but not the half being played, so — exactly like
    /// the F12 save gate this replaces — it reads the keeper's own goal from the side of the pitch he
    /// stands on. A keeper is stationed at his own goal; if a fixture ever put one in the other half the
    /// verdict would come out <see cref="GoalkeeperHandlingReason.OutsideOwnPenaltyArea"/>, which is the
    /// conservative answer rather than the permissive one.
    /// </summary>
    private bool KeeperMayHandle(FootballerState keeper, BallState ball)
    {
        float ownGoalX = keeper.Position.X >= 0f ? _pitch.HalfLength : -_pitch.HalfLength;
        return GoalkeeperLawModel.EvaluateHandling(
            _pitch, ownGoalX, keeper.Id, keeper.Team, ball.Position, ball.LastPlay).MayUseHands;
    }

    private static float WrapAngle(float radians)
    {
        while (radians > MathF.PI) radians -= 2.0f * MathF.PI;
        while (radians < -MathF.PI) radians += 2.0f * MathF.PI;
        return radians;
    }
}
