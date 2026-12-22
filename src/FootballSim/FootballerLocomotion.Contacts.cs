using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Physics;
using FootballSim.Rules;

namespace FootballSim.Locomotion;

public sealed partial class FootballerExecutionSystem
{
    private void ResolveBallInteractions(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        SeededRandom rng,
        float dt,
        Func<int, int, Vector3, float, bool>? onTackleContactCallback,
        float homeAttackDirX = 1f,
        RestartExecutionContext restartCtx = default)
    {
        ContactAttempts.Clear();

        // SP2 Law 1: No ball contacts during Aftermath or TransitionJog.
        if (restartCtx.SubPhase is StoppageSubPhase.Aftermath or StoppageSubPhase.TransitionJog)
            return;

        // Audit F03 / SP2: a held ball (keeper catch or overhead throw-in) can only be released
        // by its holder via a lawful release intent. No opponent tackle, deflection or foot contact may win it.
        if (ball.HeldByPlayerId is int heldById)
        {
            FootballerState? holder = FindActivePlayer(players, heldById);
            if (holder is null)
            {
                ReleaseHeldBall(ball);
                return;
            }

            if (ball.HoldKind == BallHoldKind.ThrowInOverhead)
            {
                bool mayThrow = holder.LastCommand.KickType == KickIntentType.ThrowIn &&
                                holder.AvailableToKick;
                if (!mayThrow)
                {
                    RecordWantedAttempts(players, ContactRejectionReason.BallHeld);
                    return;
                }

                RecordWantedAttempts(players, ContactRejectionReason.BallHeld, holder.Id);
                NoteAttempt(holder, ContactRejectionReason.None, true);
                ExecuteBallContact(holder, players, ball, rng, restartCtx);
                MarkAttemptExecuted(holder.Id);
                return;
            }

            bool keeperMayRelease = holder.LastCommand.KickType != KickIntentType.None &&
                                    holder.LastCommand.KickType != KickIntentType.ThrowIn &&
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
            ExecuteBallContact(holder, players, ball, rng, restartCtx);
            MarkAttemptExecuted(holder.Id);
            return;
        }

        bool isDeadBallRestart = restartCtx.SubPhase is StoppageSubPhase.Ready or StoppageSubPhase.RunUp &&
                                 restartCtx.ActiveRestart != RestartKind.None;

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

            // SP2 Law 2: During Ready / RunUp, only the designated taker may interact with the dead
            // ball, and only with a lawful restart action (never a plain touch/dribble or wrong intent).
            if (isDeadBallRestart)
            {
                if (restartCtx.DesignatedTakerId is int takerId && p.Id != takerId)
                    continue;
                if (p.LastCommand.KickType == KickIntentType.None || p.LastCommand.RequestTackle)
                    continue;
                if (restartCtx.ActiveRestart == RestartKind.ThrowIn &&
                    p.LastCommand.KickType != KickIntentType.ThrowIn)
                    continue;
                if (restartCtx.ActiveRestart != RestartKind.ThrowIn &&
                    p.LastCommand.KickType == KickIntentType.ThrowIn)
                    continue;
            }
            else
            {
                // ThrowIn intent is only lawful on a throw-in restart.
                if (p.LastCommand.KickType == KickIntentType.ThrowIn)
                    continue;

                // SP2 Law 3: short post-launch self-touch exclusion window prevents accidental next-tick
                // self-contact after launching a restart; once expired, a deliberate second touch by the
                // taker before another player touches the ball is caught by MatchRulesEngine as an IFAB
                // double-touch indirect free kick.
                if (restartCtx.DoubleTouchRestrictedPlayerId == p.Id &&
                    restartCtx.DoubleTouchSelfExclusionTimer > 0f)
                    continue;
            }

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
                verticalDelta <= p.Attributes.HeightMeters &&
                facingAlignment >= -0.05f)
            {
                float defDirX = p.Team == TeamId.Home ? homeAttackDirX : -homeAttackDirX;
                Vector2 ownGoalXZ = new(-defDirX * _pitch.HalfLength, 0f);
                Vector2 ballXZ = new(ball.Position.X, ball.Position.Z);
                Vector2 toOwnGoal = SimMath.SafeNormalize(ownGoalXZ - ballXZ, new Vector2(-defDirX, 0f));
                if (Vector2.Dot(ballVelXZ / ballSpeedXZ, toOwnGoal) > 0.30f)
                    isReflexShotBlock = true;
            }

            // A6.6: the keeper's handling privileges are a law, not a role. Outside his own penalty area, or
            // for a ball he may not handle (a team-mate's deliberate kick, his own release), he is an outfield
            // player: the same reach, the same contact height, the same body-orientation rule and the same
            // claim priority.
            bool keeperMayHandle = p.Role == TacticalRole.Goalkeeper && KeeperMayHandle(p, ball);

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
                        verticalDelta,
                        p.Attributes.HeightMeters)
                    : BallContactRules.ReachRadius(
                        p.Attributes.ReachRadius,
                        keeperMayHandle,
                        p.IsDiving,
                        p.LastCommand.RequestTackle,
                        isReceivingOrDribbling);

            float maxVerticalReach = isReflexShotBlock
                ? p.Attributes.HeightMeters
                : BallContactRules.MaxContactHeight(
                    keeperMayHandle,
                    p.IsJumping || p.LastCommand.KickType == KickIntentType.Header,
                    p.Attributes.HeightMeters);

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
            bool isBodyFeintSell = p.FeintPhase == DribbleFeintPhase.Sell &&
                                   p.ActiveDribbleMove is DribbleKind.BodyFeintLeft or DribbleKind.BodyFeintRight;
            if (!isReflexShotBlock && !wantsImmediateStrike && isBodyFeintSell && ball.LastTouchedByPlayerId == p.Id)
                continue;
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

            bool isAerialContest = !keeperMayHandle &&
                                   (verticalDelta > BallContactRules.TorsoContactHeight ||
                                    p.IsJumping ||
                                    p.LastCommand.KickType == KickIntentType.Header);
            float aerialHeightAdjustment = isAerialContest
                ? Math.Clamp((p.Attributes.HeightMeters - FootballerState.PlayerHeight) * 0.75f, -0.18f, 0.20f)
                : 0f;

            float challengeScore = control
                + (p.LastCommand.RequestTackle ? (0.42f + 0.30f * p.Attributes.Tackling01) : 0f)
                + (isReflexShotBlock ? 0.55f : 0f)
                + (keeperMayHandle ? 0.35f : 0f)
                + (ball.LastTouchedByPlayerId == p.Id ? (0.06f + 0.08f * p.Attributes.Dribbling01) : 0f)
                + shieldAdjustment
                + aerialHeightAdjustment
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
                    : (effectiveApproachDot >= -0.35f ? 0.07f : 0.12f);
                if (facingApproachDot < -0.35f && effectiveApproachDot < 0f)
                    rearClipSeverityScale = 1.45f;

                float shieldBonus = 0f;
                if (controlledCarrier.LastCommand.ShieldBall)
                {
                    float carrierSpeed = new Vector2(controlledCarrier.Velocity.X, controlledCarrier.Velocity.Z).Length();
                    float stanceScale = 1.0f - 0.55f * Math.Clamp((carrierSpeed - 2.0f) / 2.0f, 0f, 1f);
                    float directionalShield = effectiveApproachDot < -0.15f
                        ? 0.13f
                        : (effectiveApproachDot < 0.25f ? 0.07f : 0.02f);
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

                float closeControlBonus = controlledCarrier.FeintPhase == DribbleFeintPhase.None &&
                                          controlledCarrier.LastCommand.DribbleIntent.Kind == DribbleKind.CloseControl &&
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
                    // Evaluate fouls both for rear-clipping lunges and for decisively beaten late side/body lunges
                    // where the tackler misses the ball at speed inside body-contact distance.
                    float tacklerSpeed = bestChallenger.Velocity.Length();
                    float bodyDist = Vector3.Distance(bestChallenger.Position, controlledCarrier.Position);
                    bool rearClipLunge = facingApproachDot < -0.35f &&
                                         effectiveApproachDot < 0f &&
                                         tacklerSpeed > 4.2f;
                    bool lateBeatenLunge = margin < -0.14f &&
                                           effectiveApproachDot < 0.35f &&
                                           tacklerSpeed > 3.8f;
                    if (bodyDist < 1.35f && (rearClipLunge || lateBeatenLunge))
                    {
                        float tackleTechniqueScale = 1.20f - 0.25f * bestChallenger.Attributes.Tackling01;
                        float severity = rearClipLunge
                            ? (tacklerSpeed / 8.0f)
                              * (1.05f - bestChallenger.ControlQuality01)
                              * tackleTechniqueScale
                              * rearClipSeverityScale
                            : (tacklerSpeed / 7.2f)
                              * (1.0f - bestChallenger.ControlQuality01 * 0.60f)
                              * tackleTechniqueScale
                              * (0.95f + Math.Clamp(-margin, 0f, 0.35f));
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
                            ExecuteBallContact(bestNonTackleFallback, players, ball, rng, restartCtx);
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
            ExecuteBallContact(bestChallenger, players, ball, rng, restartCtx);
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
        // Near touchlines/bylines, a contested lateral spill naturally tends outward when the tackle
        // already pushes across the ball toward the boundary, producing organic throw-ins and corners.
        bool nearTouchline = _pitch.HalfWidth - MathF.Abs(ballXZ.Y) <= 5.0f;
        if (nearTouchline && MathF.Abs(lateral.Y) > 0.35f)
        {
            float outwardZ = ballXZ.Y >= 0f ? 1f : -1f;
            float outwardLateralSign = lateral.Y * outwardZ >= 0f ? 1f : -1f;
            if (rng.NextFloat() < 0.65f)
                sideSign = outwardLateralSign;
        }
        Vector2 spillDir = SimMath.SafeNormalize(tackleDir * 0.45f + lateral * (sideSign * 0.89f), lateral);

        float spillSpeed = rng.NextRange(3.2f, 5.4f);
        float spillY = rng.NextRange(0.20f, 0.55f);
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
        bool glancingWideBlock = MathF.Abs(ballXZ.Y) > 3.5f &&
                                 MathF.Abs(ballXZ.X - ownGoalXZ.X) <= _pitch.PenaltyAreaLength;
        Vector2 deflectDir = glancingWideBlock
            ? SimMath.SafeNormalize(
                awayFromOwnGoal * 0.25f + offBody * 0.40f + new Vector2(-defDirX * 0.30f, lateralSign * 0.72f),
                new Vector2(0f, lateralSign))
            : SimMath.SafeNormalize(
                awayFromOwnGoal * 0.60f + offBody * 0.45f + new Vector2(0f, lateralSign * 0.35f),
                awayFromOwnGoal);

        float incomingSpeed = new Vector2(ball.Velocity.X, ball.Velocity.Z).Length();
        float deflectSpeed = Math.Clamp(incomingSpeed * (glancingWideBlock ? 0.38f : 0.32f), 3.5f, glancingWideBlock ? 11.5f : 9.5f);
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

}
