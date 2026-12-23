using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Physics;
using FootballSim.Rules;

namespace FootballSim.Locomotion;

public sealed partial class FootballerExecutionSystem
{
    private void ExecuteBallContact(
        FootballerState player,
        IReadOnlyList<FootballerState> allPlayers,
        BallState ball,
        SeededRandom rng,
        RestartExecutionContext restartCtx = default)
    {
        var cmd = player.LastCommand;
        Vector2 preContactFacing = player.FacingXZ;

        // Audit F03 / SP2: releasing a held ball. A throw-in releases from overhead (~1.95 m);
        // a goalkeeper catch releases onto the foot contact point.
        if (ball.HeldByPlayerId == player.Id)
        {
            Vector2 releaseAim = new(cmd.KickAimDirectionXZ.X, cmd.KickAimDirectionXZ.Z);
            releaseAim = SimMath.SafeNormalize(releaseAim, player.FacingXZ);

            BallHoldKind priorHoldKind = ball.HoldKind;
            ball.HeldByPlayerId = null;
            ball.HoldKind = BallHoldKind.None;
            ball.HeldReleaseDelaySeconds = 0f;

            if (priorHoldKind == BallHoldKind.ThrowInOverhead || cmd.KickType == KickIntentType.ThrowIn)
            {
                float touchSign = restartCtx.RestartSpot.Z != 0f
                    ? MathF.Sign(restartCtx.RestartSpot.Z)
                    : (player.Position.Z >= 0f ? 1f : -1f);
                Vector2 clampedAim = ThrowInLaunchModel.ClampInwardAim(releaseAim, touchSign);
                ball.Position = new Vector3(
                    player.Position.X + clampedAim.X * 0.25f,
                    ThrowInLaunchModel.ReleaseHeightFor(player.Attributes.HeightMeters),
                    player.Position.Z + clampedAim.Y * 0.25f);
            }
            else if (cmd.KickType is KickIntentType.LoftedPass or KickIntentType.Clearance or KickIntentType.Cross)
            {
                // Drop-kick / punt release from the keeper's hands clears ground-level lunges.
                ball.Position = new Vector3(
                    player.Position.X + releaseAim.X * 0.38f,
                    0.72f,
                    player.Position.Z + releaseAim.Y * 0.38f);
            }
            else
            {
                ball.Position = new Vector3(
                    player.Position.X + releaseAim.X * 0.45f,
                    0.11f,
                    player.Position.Z + releaseAim.Y * 0.45f);
            }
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
                    ball.HoldKind = BallHoldKind.KeeperHands;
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
                    // Phase 2 (ai97): bounded seeded Gaussian angular jitter (±13°) and speed variance (±12%),
                    // while preserving outward X direction away from own goal (F02 own-goal safety).
                    float parryJitterRad = Math.Clamp(rng.NextGaussian(0f, 6.5f), -13f, 13f) * (MathF.PI / 180f);
                    Vector2 jitteredParry = RotateVector2(parryDir, parryJitterRad);
                    if (Vector2.Dot(jitteredParry, outward) > 0.15f)
                        parryDir = SimMath.SafeNormalize(jitteredParry, parryDir);

                    float parrySpeedScale = Math.Clamp(1.0f + rng.NextGaussian(0f, 0.06f), 0.88f, 1.12f);
                    float parrySpeed = Math.Clamp(shotSpeed * 0.45f * parrySpeedScale, 5.5f, 13.0f);
                    float parryY = Math.Clamp(1.4f + rng.NextRange(-0.25f, 0.35f), 0.9f, 2.2f);
                    ball.Velocity = new Vector3(parryDir.X * parrySpeed, parryY, parryDir.Y * parrySpeed);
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
            ball.Position.Y - player.Position.Y > BallContactRules.TorsoContactHeightFor(player.Attributes.HeightMeters))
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
                ball.HoldKind = BallHoldKind.KeeperHands;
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

        // Phase 4.3 (scoped): legal-handling ground smother/collect for slow loose ground balls (< 6.5 m/s)
        // inside the keeper's own penalty area so six-yard rebounds/loose balls are gathered cleanly without
        // vacuuming fast cutbacks, crosses, or contested dribbles off attackers' feet.
        bool canGroundSmother = ball.LastTouchedByPlayerId != player.Id ||
                                ball.LastPlay.Kind is BallContactKind.Save or BallContactKind.Tackle;
        if (player.Role == TacticalRole.Goalkeeper &&
            canGroundSmother &&
            KeeperMayHandle(player, ball) &&
            restartCtx.ActiveRestart == RestartKind.None &&
            cmd.KickType == KickIntentType.None &&
            !cmd.RequestTackle &&
            ball.Velocity.Length() < 6.5f)
        {
            ball.Position = HeldBallPosition(player);
            ball.PreviousPosition = ball.Position;
            ball.Velocity = Vector3.Zero;
            ball.AngularVelocity = Vector3.Zero;
            ball.HeldByPlayerId = player.Id;
            ball.HoldKind = BallHoldKind.KeeperHands;
            ball.HeldReleaseDelaySeconds = BallContactRules.KeeperHoldSeconds;
            ball.LastTouchedByPlayerId = player.Id;
            ball.LastTouchedByTeam = player.Team;
            player.KickRecoveryTimer = 0.15f;
            player.TackleRecoveryTimer = 0f;
            player.DribbleTouchTimer = 0f;
            player.LastExecutionDiagnostic = "GK:GroundSmother";
            EmitContact(player, BallContactKind.Save, ball);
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
            float baseAccuracy = isShotIntent
                ? player.Attributes.EffectiveFinishingAccuracy01
                : player.Attributes.FootAccuracy01;
            float effectiveAccuracy = Math.Clamp(
                baseAccuracy * alignmentQuality * footPenalty * (1.0f - pressurePenalty - fatiguePenalty),
                0.20f, 1.0f);

            player.FacingXZ = aimXZ;

            // Skill-anchored execution scatter: elite/default passers (FootAccuracy01 >= 0.72) stay crisp
            // (~0.6° 1σ straight, ~1.4° turned, ~1% weight error), while lower-tier amateurs (< 0.72)
            // keep routine short ground passes playable and lose accuracy mainly on longer or pressured deliveries.
            bool isPassIntent = KickIntents.IsPass(cmd.KickType);
            float basePower01 = Math.Clamp(cmd.KickPower01, 0.15f, 1.0f);
            float distanceScale = 0.55f + 0.80f * basePower01;
            float amateurDeficit = MathF.Max(0f, 0.72f - baseAccuracy)
                                   * (1.0f + 0.65f * pressure01) * distanceScale;
            float maxAngularErrorRad = (1.0f - effectiveAccuracy) * (isShotIntent ? 0.22f : 0.15f)
                                       + amateurDeficit * (isShotIntent ? 0.65f : 0.55f);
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
            if (isPassIntent)
            {
                float maxPowerError = (1.0f - effectiveAccuracy) * 0.16f + amateurDeficit * 0.60f;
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
                    bool isSetPieceCross = restartCtx.ActiveRestart is RestartKind.CornerKick
                        or RestartKind.FreeKick or RestartKind.IndirectFreeKick;
                    KickLaunch launch = isSetPieceCross
                        ? KickLaunchModel.ForSetPieceCross(power01, actualDirXZ, cmd.RequestedCurveSpin)
                        : KickLaunchModel.For(cmd.KickType, power01, actualDirXZ, cmd.RequestedCurveSpin);
                    launchVel = launch.Velocity;
                    launchSpin = launch.Spin;
                    player.KickRecoveryTimer = 0.32f;
                    break;
                }
                case KickIntentType.ThrowIn:
                {
                    float touchSign = restartCtx.RestartSpot.Z != 0f
                        ? MathF.Sign(restartCtx.RestartSpot.Z)
                        : (player.Position.Z >= 0f ? 1f : -1f);
                    Vector2 clampedDir = ThrowInLaunchModel.ClampInwardAim(actualDirXZ, touchSign);
                    player.FacingXZ = clampedDir;
                    ball.Position = new Vector3(
                        player.Position.X + clampedDir.X * 0.25f,
                        ThrowInLaunchModel.ReleaseHeightFor(player.Attributes.HeightMeters),
                        player.Position.Z + clampedDir.Y * 0.25f);
                    ball.PreviousPosition = ball.Position;

                    KickLaunch launch = ThrowInLaunchModel.ComputeLaunch(
                        power01, clampedDir, touchSign, player.Attributes.Strength01);
                    launchVel = launch.Velocity;
                    launchSpin = launch.Spin;
                    player.KickRecoveryTimer = 0.30f;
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
                    bool isDirectFreeKick = restartCtx.ActiveRestart == RestartKind.FreeKick;
                    launchVel = ResolveShotLaunch(player, ball, actualDirXZ, power01, cmd.KickType,
                        cmd.RequestedCurveSpin, out launchSpin, isDirectFreeKick);
                    float shotGoalLineX = aimXZ.X >= 0f ? _pitch.HalfLength : -_pitch.HalfLength;
                    float shotGoalDist = Vector2.Distance(
                        new Vector2(player.Position.X, player.Position.Z),
                        new Vector2(shotGoalLineX, 0f));
                    player.KickRecoveryTimer = shotGoalDist <= 12.0f ? 0.18f : 0.35f;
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
            float moveFatigueFactor = 0.68f + 0.32f * player.Stamina01;
            float carrierTopSpeed = player.Attributes.MaxSprintSpeed * moveFatigueFactor;
            float exitForwardSpeed = MathF.Max(0f, Vector2.Dot(playerVelXZ, moveExitDir));

            if (player.ActiveDribbleMove == DribbleKind.KnockOn)
            {
                if (player.PendingDribbleMoveTouch)
                {
                    // Push briskly ahead relative to actual velocity along the exit lane so the ball
                    // opens 1.7-2.3 m of running room while staying inside recoverable control distance.
                    float pushSpeed = Math.Clamp(
                        exitForwardSpeed + 3.40f + 1.10f * dribbling01,
                        6.0f,
                        carrierTopSpeed * 1.32f);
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
                    player.DribbleTouchTimer = 0.28f;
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
                        ? Math.Clamp(exitForwardSpeed + 3.2f + 1.0f * dribbling01, 3.2f, MathF.Min(4.4f, carrierTopSpeed * 0.78f))
                        : Math.Clamp(exitForwardSpeed + 1.5f, 2.8f, carrierTopSpeed * 0.85f);
                    Vector2 dragVel = moveExitDir * dragSpeed;
                    ball.Velocity = new Vector3(dragVel.X, MathF.Min(ball.Velocity.Y * 0.10f, 0.16f), dragVel.Y);
                    Vector2 dragSpot = playerXZ + moveExitDir * 0.45f;
                    Vector2 dragCorrection = ClampVectorLength(dragSpot - ballXZ, 0.18f);
                    ball.Position = new Vector3(ballXZ.X + dragCorrection.X, MathF.Min(ball.Position.Y, 0.15f), ballXZ.Y + dragCorrection.Y);
                    player.DribbleTouchTimer = player.PendingDribbleMoveTouch ? 0.11f : 0.04f;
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
                    // True body feint: leave the ball coasting on its line while the body steps beside it.
                    player.DribbleTouchTimer = 0.04f;
                    player.PendingDribbleMoveTouch = false;
                    player.LastExecutionDiagnostic = "BodyFeintSell";
                    return;
                }
                else
                {
                    if (player.PendingDribbleMoveTouch)
                    {
                        float exitSpeed = Math.Clamp(
                            exitForwardSpeed + 2.6f + 1.0f * dribbling01,
                            4.2f,
                            MathF.Min(7.6f, carrierTopSpeed * 0.98f));
                        Vector2 exitVel = moveExitDir * exitSpeed;
                        ball.Velocity = new Vector3(exitVel.X, MathF.Min(ball.Velocity.Y * 0.10f, 0.18f), exitVel.Y);
                        Vector2 exitSpot = playerXZ + moveExitDir * 0.48f;
                        Vector2 correction = ClampVectorLength(exitSpot - ballXZ, 0.20f);
                        ball.Position = new Vector3(ballXZ.X + correction.X, MathF.Min(ball.Position.Y, 0.15f), ballXZ.Y + correction.Y);
                        player.DribbleTouchTimer = 0.16f;
                        player.PendingDribbleMoveTouch = false;
                        player.LastExecutionDiagnostic = "BodyFeintExit";
                    }
                    else
                    {
                        Vector2 exitSpot = playerXZ + moveExitDir * 0.42f;
                        Vector2 toExit = exitSpot - ballXZ;
                        float alongExit = Vector2.Dot(toExit, moveExitDir);
                        if (alongExit < 0f)
                            toExit -= moveExitDir * alongExit;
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
            // During a KnockOn burst, never yank a forward-rolling ball backward onto the feet.
            Vector2 effectiveToSweetSpot = toSweetSpot;
            if (player.KnockOnBurstTimer > 0f)
            {
                float forwardDelta = Vector2.Dot(effectiveToSweetSpot, controlDirXZ);
                if (forwardDelta < 0f)
                    effectiveToSweetSpot -= controlDirXZ * forwardDelta;
            }

            float springGain = isCloseControlDribble ? 7.5f : 6.0f;
            float maxSpringSpeed = isCloseControlDribble ? 3.0f : 2.6f;
            Vector2 spring = ClampVectorLength(effectiveToSweetSpot * springGain, maxSpringSpeed);
            Vector2 targetVel = ClampVectorLength(
                playerVelXZ + spring, playerVelXZ.Length() + maxSpringSpeed);

            ball.Velocity = new Vector3(targetVel.X, MathF.Min(ball.Velocity.Y * 0.12f, 0.20f), targetVel.Y);

            Vector2 correction = ClampVectorLength(effectiveToSweetSpot, 0.10f);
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
        out Vector3 spin,
        bool isDirectFreeKick = false)
    {
        // ai91 Phase 1.3: decouple firm close-range strike velocity from ShotTargetHeight(power01) so placed
        // low-corner finishes (power01 ~ 0.45-0.55) carry crisp pace without lifting to keeper chest height.
        float speed = type switch
        {
            KickIntentType.CurledShot => Math.Clamp(21.0f + 7.5f * power01, 23.5f, 28.5f),
            KickIntentType.TrivelaShot => Math.Clamp(22.0f + 8.5f * power01, 24.5f, 30.0f),
            KickIntentType.ChipShot => Math.Clamp(13f + 6f * power01, 14f, 20f),
            _ => Math.Clamp(25.0f + 8.5f * power01, 27.5f, 31.8f)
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

        bool freeKickWallDip = isDirectFreeKick &&
                               distanceToGoal >= 16f && distanceToGoal <= 30f &&
                               type is KickIntentType.Shot or KickIntentType.CurledShot;
        if (freeKickWallDip)
            targetHeight += 0.22f;

        float flightTime = MathF.Max(0.16f, distanceToGoal / speed * 1.10f);
        float vertical = (targetHeight - ball.Position.Y
                          + 0.5f * SimConstants.Gravity * flightTime * flightTime) / flightTime;
        vertical = Math.Clamp(vertical, 0.5f, 20f);
        if (type == KickIntentType.ChipShot)
            vertical = MathF.Max(vertical, 5.5f);

        // Sidespin bends the ball back toward the goal centre from the aimed corner; a trivela
        // bends the other way. The controller already signs the request.
        float curve = MathF.Abs(curveRequest) > 0.05f ? curveRequest : 0f;
        float topSpinMag = freeKickWallDip ? 22f : 10f;
        spin = type switch
        {
            // A visible curler that bends back toward the goal centre from the aimed corner.
            KickIntentType.CurledShot => new Vector3(dir.Y * topSpinMag, (curve == 0f ? 1f : curve) * 55f, -dir.X * topSpinMag),
            // Trivela: outside-foot contact, a flatter and slightly weaker bend than the finesse.
            KickIntentType.TrivelaShot => new Vector3(dir.Y * 10f, (curve == 0f ? 1f : curve) * 50f, -dir.X * 10f),
            KickIntentType.ChipShot => new Vector3(-dir.Y * 18f, 0f, dir.X * 18f),
            _ => new Vector3(dir.Y * (freeKickWallDip ? 20f : 12f), 0f, -dir.X * (freeKickWallDip ? 20f : 12f))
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
