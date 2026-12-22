using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Physics;
using FootballSim.Rules;

namespace FootballSim.Locomotion;

public sealed partial class FootballerExecutionSystem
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

    /// <summary>
    /// Steps player locomotion and player-player separation during stoppage <see cref="StoppageSubPhase.Aftermath"/>
    /// and <see cref="StoppageSubPhase.TransitionJog"/> without resolving any ball contacts or tackles (Stage SP1).
    /// </summary>
    public void UpdateLocomotionOnly(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        float dt,
        RestartExecutionContext? restartContext = null)
    {
        ContactEvents.Clear();
        ContactAttempts.Clear();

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

            StepPlayerLocomotion(p, players, ball, dt, receptionAssist: null);
        }

        UpdateHeldBall(players, ball, dt);
        ResolvePlayerCollisions(players);
    }

    public void UpdateLocomotionAndContacts(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        SeededRandom rng,
        float dt,
        Func<int, int, Vector3, float, bool>? onTackleContactCallback = null,
        int tick = 0,
        ReceptionAssistContext? receptionAssist = null,
        float homeAttackDirX = 1f,
        RestartExecutionContext? restartContext = null)
    {
        _currentTick = tick;
        ContactEvents.Clear();
        ContactAttempts.Clear();
        RestartExecutionContext ctx = restartContext ?? RestartExecutionContext.OpenPlay;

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

        // SP2: hard positional encroachment clamp during Ready / RunUp for both AI and locked humans.
        if (ctx.SubPhase is StoppageSubPhase.Ready or StoppageSubPhase.RunUp &&
            ctx.ActiveRestart != RestartKind.None)
        {
            ApplyStoppageEncroachmentClamp(players, ctx);
        }

        // Audit F03: keep a held ball attached to its holder (and tick its release delay) before
        // any collision or contact resolution can treat it as a free ball.
        UpdateHeldBall(players, ball, dt);

        ResolvePlayerCollisions(players);

        if (ctx.SubPhase is StoppageSubPhase.Ready or StoppageSubPhase.RunUp &&
            ctx.ActiveRestart != RestartKind.None)
        {
            ApplyStoppageEncroachmentClamp(players, ctx);
        }

        ResolveBallInteractions(players, ball, rng, dt, onTackleContactCallback, homeAttackDirX, ctx);
    }

    private void ApplyStoppageEncroachmentClamp(
        IReadOnlyList<FootballerState> players,
        in RestartExecutionContext ctx)
    {
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (!p.IsActiveOnPitch) continue;
            if (ctx.DesignatedTakerId == p.Id) continue;

            Vector3 legal = MatchRulesEngine.ClampToLegalStoppagePosition(
                p.Position, p.Team, p.Role, p.Id,
                ctx.ActiveRestart, ctx.RestartTeam, ctx.RestartSpot,
                ctx.DesignatedTakerId, ctx.HomeAttackDirX, _pitch);

            if (Vector2.DistanceSquared(
                    new Vector2(p.Position.X, p.Position.Z),
                    new Vector2(legal.X, legal.Z)) > 1e-6f)
            {
                p.Position = legal;
                p.Velocity = new Vector3(0f, p.Velocity.Y, 0f);
            }
        }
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

        if (ball.HoldKind != BallHoldKind.ThrowInOverhead)
            ball.HeldReleaseDelaySeconds = MathF.Max(0f, ball.HeldReleaseDelaySeconds - dt);

        ball.Position = HeldBallPosition(holder, ball.HoldKind);
        ball.PreviousPosition = ball.Position;
        ball.Velocity = Vector3.Zero;
        ball.AngularVelocity = Vector3.Zero;
    }

    private static Vector3 HeldBallPosition(FootballerState holder, BallHoldKind holdKind = BallHoldKind.KeeperHands) =>
        holdKind == BallHoldKind.ThrowInOverhead
            ? new Vector3(
                holder.Position.X + holder.FacingXZ.X * 0.14f,
                holder.Position.Y + 1.98f,
                holder.Position.Z + holder.FacingXZ.Y * 0.14f)
            : new Vector3(
                holder.Position.X + holder.FacingXZ.X * 0.30f,
                holder.Position.Y + 1.05f,
                holder.Position.Z + holder.FacingXZ.Y * 0.30f);

    private static void ReleaseHeldBall(BallState ball)
    {
        ball.HeldByPlayerId = null;
        ball.HoldKind = BallHoldKind.None;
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

        // FIFA-style two-tier stamina model:
        // - Stamina01 is short-term sprint energy (0..MaxStamina01) that drains briskly while sprinting
        //   and recovers smoothly when resting/walking, strictly capped at MaxStamina01.
        // - MaxStamina01 is the long-term match fatigue ceiling (initialized from pre-match condition)
        //   that permanently erodes under sprint/high-speed load and never recovers mid-match.
        float capFloor = MathF.Min(0.10f, p.MaxStamina01);
        bool sprinting = cmd.Sprint && cmd.DesiredMoveDirectionXZ.LengthSquared() > 0.05f && p.TackleRecoveryTimer <= 0f;
        if (sprinting)
        {
            float cap = p.Attributes.StaminaCapacity;
            float sprintDrain = 0.0167f / (cap * cap);
            p.Stamina01 = MathF.Max(0.0f, p.Stamina01 - sprintDrain * dt);

            float maxSq = p.MaxStamina01 * p.MaxStamina01;
            float capTaper = 0.01f + 0.99f * maxSq * maxSq * p.MaxStamina01;
            float maxSprintDrain = (0.0042f * capTaper) / cap;
            p.MaxStamina01 = MathF.Max(capFloor, p.MaxStamina01 - maxSprintDrain * dt);
            if (p.Stamina01 > p.MaxStamina01)
                p.Stamina01 = p.MaxStamina01;
        }
        else
        {
            float horizSpeedSq = p.Velocity.X * p.Velocity.X + p.Velocity.Z * p.Velocity.Z;
            if (horizSpeedSq > 16.0f)
            {
                // Sustained fast non-sprint running (> 4.0 m/s) applies light permanent fatigue while fresh
                // (> 68% cap) and modest short-term catch-breath recovery.
                if (p.MaxStamina01 > 0.68f)
                {
                    float maxJogDrain = (0.00045f * p.MaxStamina01) / p.Attributes.StaminaCapacity;
                    p.MaxStamina01 = MathF.Max(capFloor, p.MaxStamina01 - maxJogDrain * dt);
                }

                float slowRecover = 0.032f * p.Attributes.StaminaCapacity;
                p.Stamina01 = MathF.Min(p.MaxStamina01, p.Stamina01 + slowRecover * dt);
            }
            else
            {
                // Walking, standing, or light jogging recovers short-term energy back up to MaxStamina01
                // — never above the permanent match stamina ceiling.
                float recoverRate = (horizSpeedSq <= 2.25f ? 0.085f : 0.055f) * p.Attributes.StaminaCapacity;
                p.Stamina01 = MathF.Min(p.MaxStamina01, p.Stamina01 + recoverRate * dt);
            }
        }

        Vector2 toBallXZ = new(ball.Position.X - p.Position.X, ball.Position.Z - p.Position.Z);
        Vector2 ballVelXZ = new(ball.Velocity.X, ball.Velocity.Z);
        float distToBallXZ = toBallXZ.Length();
        float ballSpeedXZ = ballVelXZ.Length();

        bool carryingBall = !ball.HeldByPlayerId.HasValue &&
                            ball.LastTouchedByPlayerId == p.Id &&
                            distToBallXZ <= p.Attributes.ReachRadius * 1.8f;
        bool hasActiveExitClaim = !ball.HeldByPlayerId.HasValue &&
                                  ball.LastTouchedByPlayerId == p.Id &&
                                  distToBallXZ <= (p.ActiveDribbleMove == DribbleKind.KnockOn ? 3.2f : 2.6f);
        bool isReceivingFriendlyPass = cmd.ReceptionIntent.IsPlanned ||
                                       (receptionAssist is { ControlState: BallControlState.InFlightPass } assistCtx &&
                                        assistCtx.IntendedReceiverId == p.Id);
        bool isDefensiveJockey = cmd.ShieldBall &&
                                 !carryingBall &&
                                 !isReceivingFriendlyPass &&
                                 p.TackleRecoveryTimer <= 0f;
        bool isRunningJockey = isDefensiveJockey && sprinting;

        // Batch 2.2: step physical dribble-move / body-feint state machine on live dt.
        StepDribbleMoveState(p, cmd, carryingBall, hasActiveExitClaim, dt);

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
                // Drop shoulder and check stride into the sell angle while leaving the ball coasting
                // on its track — enough lateral lean to sell the dummy without building heavy wrong-way
                // momentum that would blunt the opposite-lane explosion.
                moveInput = moveInput.LengthSquared() > 1e-4f
                    ? SimMath.SafeNormalize(moveInput * 0.62f + p.FeintSellDirXZ * 0.38f, p.FeintSellDirXZ)
                    : p.FeintSellDirXZ * 0.60f;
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

        // FIFA two-tier fatigue: sprinting speed tracks short-term Stamina01 (so hitting 0% kills
        // sprint burst until you catch your breath), while non-sprint jogging tracks long-term MaxStamina01.
        bool burstSpeed = sprinting || p.FeintPhase == DribbleFeintPhase.Exit || p.KnockOnBurstTimer > 0f;
        float fatigueFactor = 0.68f + 0.32f * (burstSpeed ? p.Stamina01 : p.MaxStamina01);
        float baseMaxSpeed = burstSpeed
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
            baseMaxSpeed *= p.ActiveDribbleMove == DribbleKind.CutBack ? 0.35f : 0.70f;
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
            ? 1.95f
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
        else if (p.Role == TacticalRole.Goalkeeper && p.IsDiving)
        {
            // Dive just finished (or was cleared on a catch): exit diving cleanly and enforce a brief
            // get-up cooldown so the keeper cannot chain a second airborne dive directly from the turf.
            p.IsDiving = false;
            p.DribbleTouchTimer = BallContactRules.KeeperDiveRecoverySeconds;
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
        bool hasActiveExitClaim,
        float dt)
    {
        // Advance active feint / cut-back / knock-on phase timers.
        if (p.FeintPhase != DribbleFeintPhase.None)
        {
            // Cancel cleanly if the carrier lost the ball, entered recovery, or issued a deliberate kick.
            // During Exit, KnockOn, or a coasting BodyFeint Sell, allow the ball to sit slightly ahead
            // of boots (up to 2.6-3.2 m) as long as nobody else touched it, so high-speed feints do not
            // abort mid-Sell and carriers finish accelerating onto their own touch.
            bool stillOwnsMove = p.FeintPhase == DribbleFeintPhase.Exit ||
                                 p.ActiveDribbleMove is DribbleKind.KnockOn or DribbleKind.BodyFeintLeft or DribbleKind.BodyFeintRight
                ? hasActiveExitClaim
                : carryingBall;
            if (p.TackleRecoveryTimer > 0f ||
                cmd.KickType != KickIntentType.None ||
                !stillOwnsMove)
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
                p.Stamina01 = MathF.Max(0.0f, p.Stamina01 - 0.018f);
                p.MaxStamina01 = MathF.Max(MathF.Min(0.10f, p.MaxStamina01), p.MaxStamina01 - 0.003f);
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
                p.PendingDribbleMoveTouch = false;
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
                p.FeintPhaseTimer = 0.28f;
                p.FeintSideSign = 0f;
                p.FeintSellDirXZ = exitDir;
                p.FeintExitDirXZ = exitDir;
                p.KnockOnBurstTimer = BallContactRules.KnockOnBurstSeconds;
                p.DribbleMoveCooldownTimer = BallContactRules.DribbleMoveCooldownSeconds;
                p.PendingDribbleMoveTouch = true;
                p.Stamina01 = MathF.Max(0.0f, p.Stamina01 - 0.018f);
                p.MaxStamina01 = MathF.Max(MathF.Min(0.10f, p.MaxStamina01), p.MaxStamina01 - 0.003f);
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
        // Two deterministic relaxation passes keep crowded box/touchline piles cleanly separated
        // instead of pushing player B straight into player C on a single pass.
        for (int pass = 0; pass < 2; pass++)
        {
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
                    if (MathF.Abs(a.Position.Y - b.Position.Y) >= MathF.Max(a.Attributes.HeightMeters, b.Attributes.HeightMeters)) continue;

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

                    if (pass == 0)
                    {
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
        }
    }

}
