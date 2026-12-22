using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;

namespace FootballSim.Rules;

/// <summary>Explicit goalkeeper lifecycle (audit F03).</summary>
public enum GoalkeeperState
{
    Positioning,
    Saving,
    HoldingBall,
    Distribution,
    Recovering,

    /// <summary>A6.5b: leaving the line to meet a delivery in the air (a claim or a punch).</summary>
    Claiming
}

/// <summary>
/// A6.5b: which family a keeper's distribution took, and what it was priced at. Published per decision so the
/// <c>--keepers</c> probe can say whether the keeper's first ball is still the unpriced hoof it used to be.
/// </summary>
public enum GoalkeeperDistributionKind
{
    /// <summary>No distribution was decided this tick.</summary>
    None = 0,

    /// <summary>A planned ground pass to a priced receiver.</summary>
    Ground = 1,

    /// <summary>A raised ball, offered only where the ground route could not reach the receiver.</summary>
    Raised = 2,

    /// <summary>The last-resort ball down the line: no receiver was worth playing.</summary>
    SafeBall = 3
}

/// <summary>One keeper distribution: the family, the receiver, the completion it was priced at, and how far.</summary>
public readonly record struct GoalkeeperDistribution(
    GoalkeeperDistributionKind Kind,
    int ReceiverId,
    float Completion01,
    float DistanceMeters)
{
    /// <summary>No distribution this decision.</summary>
    public static GoalkeeperDistribution None => default;

    /// <summary>Compact text form for a probe or a failure message.</summary>
    public string Describe() => Kind == GoalkeeperDistributionKind.None
        ? "none"
        : $"{Kind} to #{ReceiverId} p {Completion01:F2} at {DistanceMeters:F0} m";
}

public sealed class GoalkeeperController : IFootballerController
{
    private const float MaxReceivableSpeed = 8.0f;

    /// <summary>Closest team-mate a distribution is played to, in metres.</summary>
    private const float MinDistributionMeters = 4.0f;

    /// <summary>Furthest team-mate a distribution is played to, in metres.</summary>
    private const float MaxDistributionMeters = 46.0f;

    /// <summary>
    /// How much the profile's own distribution style moves the value of a long ball, in scale units
    /// (A6.5b). The value model is greedy about where the ball ends up, not about how it gets there, so a
    /// side that wants to play out from the back (or to go long) states that here rather than in a filter.
    /// </summary>
    private const float DistributionStyleBias01 = 0.18f;

    /// <summary>
    /// Bounded value the team's goal-kick routine adds to the receiver it named (A8.5), on the same scale as
    /// <see cref="DistributionStyleBias01"/>. A goal kick is the one restart the keeper takes, so his A6.5b
    /// distribution is the decision the routine feeds: the routine chooses among lawful options, and this preference
    /// says "the team's picture favours this outlet" without replacing the keeper's own valuation.
    /// </summary>
    private const float RestartRoutinePreference = 0.16f;

    private readonly PitchDimensions _pitch;
    private readonly PassPlanner _passPlanner;
    private readonly PassSuccessModel _passSuccess;
    private readonly ReceptionValueModel _receptionValue;

    /// <summary>
    /// A6.5: the keeper's own prediction of the ball's real future path. One reusable estimate, so a sweep
    /// race, a claim and a dive answer the same question from the same trajectory instead of linear guesses.
    /// A6.5b: one build per decision, at the model's one horizon, for every question that needs it.
    /// </summary>
    private readonly BallTrajectoryEstimate _trajectory;

    private string _debugSummary = "GK:Positioning";
    private bool _recoveringToLine;

    /// <summary>
    /// A9.2: whether this keeper runs the sweep/1v1 race for a loose or moving ball (A6.5). On unless a
    /// configuration says otherwise; standalone fixtures keep today's behaviour. The delivery claim (A6.5b)
    /// is a separate duty decided before this branch and is not gated.
    /// </summary>
    private readonly bool _sweepEnabled;

    /// <param name="pitch">The pitch the keeper defends.</param>
    /// <param name="ai">
    /// The match's validated AI configuration (A9.2). Null — standalone fixtures and drills — keeps every
    /// ablation switch at its shipped default, which is what makes an unconfigured keeper behave exactly as
    /// before.
    /// </param>
    public GoalkeeperController(PitchDimensions pitch, AiRuntimeConfig? ai = null)
    {
        _pitch = pitch;
        _sweepEnabled = ai?.EnableGoalkeeperSweep != false;
        _passPlanner = new PassPlanner(pitch);
        _passSuccess = new PassSuccessModel(_passPlanner);
        _receptionValue = new ReceptionValueModel(pitch);
        _trajectory = new BallTrajectoryEstimate(pitch: pitch);
    }

    /// <summary>
    /// A9.3: cumulative trajectory work this keeper has done (one estimate per gated race/shot/claim
    /// decision). Diagnostics only — the decision model reads the estimate, never the counter.
    /// </summary>
    public AiWorkStats Work { get; } = new();

    /// <summary>Last sweep race the keeper evaluated (A6.5), for tests and probes.</summary>
    public GoalkeeperRace LastSweep { get; private set; }

    /// <summary>Last shot this keeper evaluated (A6.5), for tests and probes.</summary>
    public GoalkeeperShot LastShot { get; private set; }

    /// <summary>Last delivery this keeper evaluated (A6.5b), for tests and probes.</summary>
    public GoalkeeperClaim LastClaim { get; private set; } = GoalkeeperClaim.None;

    /// <summary>
    /// A6.6: the law's answer for the ball this keeper is looking at, published per decision so a probe can
    /// say whether the keeper is even allowed to use his hands (and why not).
    /// </summary>
    public GoalkeeperHandlingVerdict LastHandling { get; private set; } = GoalkeeperHandlingVerdict.Allowed;

    /// <summary>True when this decision actually ran the sweep race (A6.5). A probe needs it to tell "declined" from "not asked".</summary>
    public bool SweepEvaluated { get; private set; }

    /// <summary>True when this decision actually evaluated a shot (A6.5).</summary>
    public bool ShotEvaluated { get; private set; }

    /// <summary>True when this decision actually evaluated a delivery (A6.5b).</summary>
    public bool ClaimEvaluated { get; private set; }

    /// <summary>A6.5b: the distribution this decision chose, and what it was priced at, for tests and probes.</summary>
    public GoalkeeperDistribution LastDistribution { get; private set; } = GoalkeeperDistribution.None;

    public ControllerSourceType SourceType => ControllerSourceType.AI;
    public string GetDebugSummary() => _debugSummary;

    /// <summary>Current goalkeeper lifecycle state (audit F03), for tests and diagnostics.</summary>
    public GoalkeeperState State { get; private set; } = GoalkeeperState.Positioning;

    public FootballerCommand Decide(in FootballerObservation obs, float dt)
    {
        float ownGoalX = -obs.AttackingDirectionX * _pitch.HalfLength;
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);

        // A6.5/A6.5b: the prediction is per decision, never carried over from last tick's question.
        _trajectory.Invalidate();
        LastSweep = default;
        LastShot = GoalkeeperShot.None;
        LastClaim = GoalkeeperClaim.None;
        LastDistribution = GoalkeeperDistribution.None;
        SweepEvaluated = false;
        ShotEvaluated = false;
        ClaimEvaluated = false;

        float distToBall = Vector2.Distance(selfXZ, ballXZ);
        float verticalDelta = obs.PerceivedBallPosition.Y - obs.SelfPosition.Y;

        // A6.6: the law decides what the keeper's hands may do, once per decision, from the ball's position
        // and how it was last played. The decision below uses exactly this verdict, so the keeper never
        // starts a movement the execution layer will refuse (or, worse, the referee would punish).
        LastHandling = GoalkeeperLawModel.EvaluateHandling(
            _pitch, ownGoalX, obs.SelfId, obs.SelfTeam, obs.PerceivedBallPosition, obs.BallLastPlay);
        bool keeperMayHandle = LastHandling.MayUseHands;

        // Audit F03: the keeper is holding the ball in its hands. This must be handled before any
        // reach/recovery gate: while holding, the keeper cannot rush, dive or tackle, and the only
        // legal action is a single, deliberate release once the hold delay has elapsed.
        bool isHoldingBall = obs.BallControlState == BallControlState.KeeperHeld &&
                             obs.BallControllingPlayerId == obs.SelfId;
        if (isHoldingBall)
            return DecideHeldBall(obs, ownGoalX);

        // Stage SP4: defending a penalty kick — hold the goal line during Ready/RunUp facing the
        // taker; once the ball is struck (live play), EvaluateShot below handles the dive reaction.
        if (obs.TacticalContext.Restart.Kind == RestartKind.PenaltyKick &&
            !obs.TacticalContext.Restart.IsFor(obs.SelfTeam) &&
            obs.StoppageSubPhase is StoppageSubPhase.Ready or StoppageSubPhase.RunUp)
        {
            Vector2 lineAnchor = new(ownGoalX + obs.AttackingDirectionX * 0.15f, 0f);
            Vector2 toAnchor = lineAnchor - selfXZ;
            float distToAnchor = toAnchor.Length();
            Vector2 moveDir = distToAnchor > 0.15f
                ? (toAnchor / distToAnchor) * Math.Clamp(distToAnchor / 1.5f, 0.25f, 0.85f)
                : Vector2.Zero;
            Vector2 faceDir = SimMath.SafeNormalize(ballXZ - selfXZ, new Vector2(obs.AttackingDirectionX, 0f));
            State = GoalkeeperState.Positioning;
            _debugSummary = "GK:PenaltyHoldLine";
            return new FootballerCommand(
                moveDir, faceDir, false, false, false, false, false, Vector3.Zero,
                KickIntentType.None, Vector3.UnitX, 0f, 0f);
        }

        // Stage SP4: taking a goal kick from the 1.6 m setup mark behind the ball — decide distribution
        // in Ready so MatchEngine's RunUp closes the step-up and strikes cleanly on impact reach.
        if (obs.IsSetPieceTaker &&
            obs.AvailableToKick &&
            obs.StoppageSubPhase == StoppageSubPhase.Ready &&
            GoalkeeperDecisionModel.IsGoalKickRestart(obs))
        {
            State = GoalkeeperState.Distribution;
            return DecideDistributionOrSave(obs, ownGoalX);
        }

        State = obs.AvailableToKick ? GoalkeeperState.Positioning : GoalkeeperState.Recovering;

        // A6.5b / Phase 6: one trajectory per decision, gated on radial closing speed toward own goal
        // (so angled 45 deg shots at 14+ m/s trigger evaluation cleanly) or box/delivery proximity.
        Vector2 goalXZ = new(ownGoalX, 0f);
        Vector2 ballToGoalXZ = goalXZ - ballXZ;
        float distBallToGoal = ballToGoalXZ.Length();
        Vector2 toGoalDir = distBallToGoal > 1e-4f
            ? ballToGoalXZ / distBallToGoal
            : new Vector2(-obs.AttackingDirectionX, 0f);
        Vector2 ballVelXZ = new(obs.PerceivedBallVelocity.X, obs.PerceivedBallVelocity.Z);
        float radialClosingSpeed = Vector2.Dot(ballVelXZ, toGoalDir);
        float ballSpeedXZ = ballVelXZ.Length();
        bool ballControlledByPlayer = obs.BallControlState is BallControlState.Controlled or BallControlState.KeeperHeld;
        bool shotThreateningGoal = !ballControlledByPlayer &&
                                   (radialClosingSpeed > 8.5f ||
                                    (distBallToGoal <= 22f && ballSpeedXZ > 10.0f));
        bool nearOwnGoal =
            MathF.Abs(ballXZ.X - ownGoalX) <= GoalkeeperDecisionModel.TrajectoryBuildRangeMeters;
        bool trajectoryReady = false;
        if (shotThreateningGoal ||
            (nearOwnGoal &&
             (obs.PossessingTeam != obs.SelfTeam ||
              obs.PerceivedBallPosition.Y >= GoalkeeperDecisionModel.ClaimAirborneHeightMeters)))
        {
            trajectoryReady = _trajectory.TryBuild(
                obs.PerceivedBallPosition, obs.PerceivedBallVelocity,
                GoalkeeperDecisionModel.TrajectoryHorizonSeconds);
            if (trajectoryReady) Work.RecordTrajectory(_trajectory.Count);
        }

        // 1. A shot on target, decided on the ball's real trajectory (A6.5). The old gate extrapolated the
        // flight in a straight line and dived at a fixed plane inside the goal line whether or not the body
        // could get there; now the crossing time and the reachable interception point come from one estimate,
        // and a shot the keeper cannot reach is deliberately not dived for. A6.6: a physically reachable shot
        // the keeper may not handle (the interception point outside his own area) is not dived for either.
        if (shotThreateningGoal && trajectoryReady)
        {
            GoalkeeperShot shot = GoalkeeperDecisionModel.EvaluateShot(obs, _trajectory, _pitch);
            LastShot = shot;
            ShotEvaluated = true;
            if (shot.IsOnTarget && shot.CanSave)
            {
                Vector3 interceptPoint = shot.InterceptPoint;
                Vector3 diveVec = interceptPoint - obs.SelfPosition;
                Vector2 diveXZ = new(diveVec.X, diveVec.Z);
                float lateralOffset = diveXZ.Length();
                if (lateralOffset > 1e-4f) diveXZ /= lateralOffset;

                // The dive request must match both the model's reach AND the ballistic dive's own timing
                // window: launching earlier than the 0.55 s dive can stay airborne (or far earlier than
                // needed for a short lateral offset) drops the keeper onto the turf or slides him past the
                // shot before the ball arrives. Before that window opens, track the intercept on foot in
                // Saving (pre-dive coil) so the launch arrives cleanly with the ball.
                bool dive = GoalkeeperDecisionModel.ShouldLaunchDive(obs, shot, lateralOffset);
                State = GoalkeeperState.Saving;
                _debugSummary = dive
                    ? $"GK:DiveSave(z={interceptPoint.Z:F1}m,{shot.InterceptSeconds:F2}s)"
                    : $"GK:Save(z={interceptPoint.Z:F1}m,{shot.InterceptSeconds:F2}s)";
                Vector2 faceDir = SimMath.SafeNormalize(ballXZ - selfXZ, new Vector2(obs.AttackingDirectionX, 0f));
                Vector2 moveDir = lateralOffset > 0.15f
                    ? diveXZ * Math.Clamp(lateralOffset / GoalkeeperDecisionModel.DiveMinLateralOffsetMeters, 0.35f, 1.0f)
                    : Vector2.Zero;
                return new FootballerCommand(
                    moveDir, faceDir, lateralOffset > GoalkeeperDecisionModel.DiveMinLateralOffsetMeters,
                    false, false, false,
                    dive, diveVec,
                    KickIntentType.None, Vector3.UnitX, 0f, 0f);
            }

            // A6.5: a shot that is on target is a shot, not a loose ball. Falling through to the sweep when the
            // dive was declined would have the keeper charge a moving shot he had just decided he could not
            // reach.
            if (shot.IsOnTarget) return DecidePositioning(obs, ownGoalX);
        }

        // 2. A delivery in the air (A6.5b). The sweep's gates were written for a ball already inside the box,
        // so a cross on its way there was never even considered; this asks about the point the ball is going
        // to, and it owns the answer it produces — a delivery he has decided not to claim is not a loose ball
        // to sweep a tick later.
        if (trajectoryReady &&
            obs.PerceivedBallPosition.Y >= GoalkeeperDecisionModel.ClaimAirborneHeightMeters)
        {
            GoalkeeperClaim claim = GoalkeeperDecisionModel.EvaluateClaim(obs, _trajectory, _pitch);
            LastClaim = claim;
            ClaimEvaluated = true;

            if (claim.ShouldAttack) return DecideClaim(obs, claim);
            if (claim.Reason is GoalkeeperClaimReason.KeeperFirst or GoalkeeperClaimReason.Contested
                or GoalkeeperClaimReason.OpponentFirst)
            {
                return DecidePositioning(obs, ownGoalX);
            }

            // L25: "cannot reach it with the hands" is only final when the ball is up where the hands are.
            // A flight that never enters the hands band is the below-torso ball the sweep is documented to
            // own; finalising it here made the keeper ignore a ball arriving at his feet.
            if (claim.Reason == GoalkeeperClaimReason.KeeperCannotReach &&
                verticalDelta >= BallContactRules.TorsoContactHeightFor(obs.SelfAttributes.HeightMeters))
            {
                return DecidePositioning(obs, ownGoalX);
            }
        }

        // Audit F12: decision and execution must agree on reach. The keeper can only handle the ball
        // inside the reach and below the height the execution layer accepts — the old gate used the wider
        // approach radius (≈1.24 m), so the keeper would start distribution movement while still unable to
        // touch the ball. A6.6: both numbers now come from BallContactRules with the law's verdict, so a
        // ball he may not handle (a back-pass) is judged by his feet and head, not by his hands.
        bool ballWithinHandlingReach =
            distToBall <= BallContactRules.ReachRadius(
                obs.SelfAttributes.ReachRadius, keeperMayHandle, isDiving: false,
                requestingTackle: false, receivingOrDribbling: false)
            && verticalDelta >= BallContactRules.MinContactHeightDelta
            && verticalDelta <= BallContactRules.MaxContactHeight(
                keeperMayHandle, jumpingOrHeading: false, obs.SelfAttributes.HeightMeters);
        if (obs.AvailableToKick && ballWithinHandlingReach)
        {
            // Phase 4.3 (scoped): smother genuine slow loose balls (< 6.5 m/s) inside the penalty area
            // into KeeperHands instead of swinging a pressured one-time foot kick. Controlled opponent
            // balls, back-passes, set pieces, and fast balls continue through normal distribution/contest.
            bool shouldSmotherInHands = keeperMayHandle &&
                                        !obs.IsSetPieceTaker &&
                                        obs.TacticalContext.Restart.Kind == RestartKind.None &&
                                        obs.BallControlState == BallControlState.Loose &&
                                        ballSpeedXZ < 6.5f;
            if (shouldSmotherInHands)
            {
                Vector2 toBall = ballXZ - selfXZ;
                Vector2 moveDir = toBall.LengthSquared() > 0.04f
                    ? Vector2.Normalize(toBall)
                    : Vector2.Zero;
                Vector2 faceDir = SimMath.SafeNormalize(toBall, new Vector2(obs.AttackingDirectionX, 0f));
                State = GoalkeeperState.Claiming;
                _debugSummary = "GK:SmotherLooseBall";
                return new FootballerCommand(
                    moveDir, faceDir, false, false, false, false, false, Vector3.Zero,
                    KickIntentType.None, Vector3.UnitX, 0f, 0f);
            }

            State = GoalkeeperState.Distribution;
            return DecideDistributionOrSave(obs, ownGoalX);
        }

        // 3. Sweep or 1v1 block (A6.5/A6.5b). Audit F03: only ever sweep an opponent's ball. A friendly loose
        // ball (a back-pass, or the keeper's own parry) must be played with the feet or left to a defender —
        // never charged down and tackled toward its own goal. The race itself, and whether the ball is loose or
        // controlled, is the model's answer now: A6.5b moved its gates from the ball's current position to the
        // point the keeper would meet it at, so a ball rolling in from the corner and a 1v1 at the edge of the
        // box are decided like any other race.
        //
        // A9.2: the whole loose/moving-ball race is the ablated mechanism. With the sweep switch off the keeper
        // never leaves his line for it — the sweep race and the 1v1 block it also carries are not run, so
        // SweepEvaluated stays false and LastSweep stays default. Saves, claims, distribution and support depth
        // are separate duties above/below and are untouched.
        if (_sweepEnabled && trajectoryReady && obs.PossessingTeam != obs.SelfTeam)
        {
            GoalkeeperRace race = GoalkeeperDecisionModel.EvaluateSweep(obs, _trajectory, _pitch);
            LastSweep = race;
            SweepEvaluated = true;

            if (race.ShouldGo)
            {
                Vector2 meetXZ = new(race.MeetingPoint.X, race.MeetingPoint.Z);
                Vector2 dirToBall = SimMath.SafeNormalize(meetXZ - selfXZ, new Vector2(obs.AttackingDirectionX, 0f));
                _debugSummary = race.Mode == GoalkeeperRaceMode.Block
                    ? $"GK:Block1v1({race.Reason})"
                    : $"GK:Rush1v1Sweep({race.Reason})";
                return new FootballerCommand(
                    dirToBall, dirToBall, true, false, distToBall < 1.3f, false, false, Vector3.Zero,
                    KickIntentType.None, Vector3.UnitX, 0f, 0f);
            }
        }

        // 4. Positioning: the shot-blocking angle while defending, and the support depth while his team has
        // the ball (A6.5b's buildup duty).
        return DecidePositioning(obs, ownGoalX);
    }

    /// <summary>
    /// A6.5b: go and take the delivery. The command is the same whether the contact will be a catch or a
    /// punch — he has to be at the ball either way — and the mode says which, because "went for the cross"
    /// is not an answer a probe can use.
    /// </summary>
    private FootballerCommand DecideClaim(in FootballerObservation obs, in GoalkeeperClaim claim)
    {
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 meetXZ = new(claim.MeetPoint.X, claim.MeetPoint.Z);
        Vector2 toMeet = meetXZ - selfXZ;
        Vector2 dir = SimMath.SafeNormalize(toMeet, new Vector2(obs.AttackingDirectionX, 0f));

        State = GoalkeeperState.Claiming;
        _debugSummary = $"GK:{(claim.WillHold ? "ClaimCross" : "PunchClear")}({claim.Reason}," +
                        $"{claim.ArrivalSpeedMps:F1}m/s in {claim.KeeperSeconds:F2}s)";

        return new FootballerCommand(
            dir, dir, toMeet.Length() > 1.5f, false, false, false, false, Vector3.Zero,
            KickIntentType.None, Vector3.UnitX, 0f, 0f);
    }

    /// <summary>
    /// The shot-blocking angle while defending and the support depth while his team has the ball (A6.5b).
    /// One rule, two standoffs: an angle to a ball the opponent may shoot from, or a position behind his
    /// team-mates that makes him a real outlet. <see cref="GoalkeeperSupportModel"/> owns the depth.
    /// </summary>
    private FootballerCommand DecidePositioning(in FootballerObservation obs, float ownGoalX)
    {
        State = GoalkeeperState.Positioning;

        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        Vector2 goalCenter = new(ownGoalX, 0f);
        Vector2 goalToBall = ballXZ - goalCenter;
        float distGoalToBall = goalToBall.Length();
        Vector2 dirGoalToBall = SimMath.SafeNormalize(goalToBall, new Vector2(obs.AttackingDirectionX, 0f));

        bool teamHasBall = obs.PossessingTeam == obs.SelfTeam;
        float depthFromOwnGoalLine = MathF.Abs(selfXZ.X - ownGoalX);
        if (teamHasBall)
        {
            _recoveringToLine = false;
        }
        else if (depthFromOwnGoalLine > GoalkeeperSupportModel.MaxDefensiveDepthMeters + 1.5f)
        {
            _recoveringToLine = true;
        }
        else if (depthFromOwnGoalLine <= 4.5f)
        {
            _recoveringToLine = false;
        }

        float security01 = obs.TeamSecurity.Security01 > 0f ? obs.TeamSecurity.Security01 : 1f;
        bool oneVsOneClose = !teamHasBall && distGoalToBall <= 18f && !HasGoalSideOutfieldDefender(obs, ownGoalX, ballXZ);

        // A7.6 + Phase 6: sweeper preference + security-scaled support + unscreened 1v1 closing depth.
        float standoff = GoalkeeperSupportModel.StandoffMeters(
            distGoalToBall, teamHasBall, obs.SelfTendencies.SweepAggression01, security01, oneVsOneClose);

        Vector2 idealSpot;
        if (teamHasBall)
        {
            idealSpot = goalCenter + dirGoalToBall * standoff;
        }
        else
        {
            // Phase 4.1: true angle bisection between both goalposts from a pitch-side effective ball X
            // using the Angle Bisector Theorem so balls near/behind the byline stay continuous with no
            // near-zero X-component snap and never pull the keeper behind the goal line.
            float minEffectiveBallX = ownGoalX + obs.AttackingDirectionX * 0.25f;
            float effectiveBallX = (ballXZ.X - minEffectiveBallX) * obs.AttackingDirectionX < 0f
                ? minEffectiveBallX
                : ballXZ.X;
            Vector2 effectiveBallXZ = new(effectiveBallX, ballXZ.Y);
            Vector2 leftPost = new(ownGoalX, -_pitch.HalfGoalWidth);
            Vector2 rightPost = new(ownGoalX, _pitch.HalfGoalWidth);
            float dLeft = Vector2.Distance(effectiveBallXZ, leftPost);
            float dRight = Vector2.Distance(effectiveBallXZ, rightPost);
            float bisectorGoalZ = (dLeft + dRight) > 1e-4f
                ? _pitch.HalfGoalWidth * ((dLeft - dRight) / (dLeft + dRight))
                : 0f;
            float maxGoalLineZ = _pitch.HalfGoalWidth * 0.72f;
            bisectorGoalZ = Math.Clamp(bisectorGoalZ, -maxGoalLineZ, maxGoalLineZ);

            Vector2 goalAnchor = new(ownGoalX, bisectorGoalZ);
            Vector2 dirFromAnchorToBall = SimMath.SafeNormalize(
                effectiveBallXZ - goalAnchor,
                new Vector2(obs.AttackingDirectionX, 0f));
            idealSpot = goalAnchor + dirFromAnchorToBall * standoff;
        }

        // Phase 4.1: strictly clamp keeper X-depth inside the pitch in front of own goal line so the
        // keeper never retreats behind the line / inside the goal net mesh.
        float minGoalLineX = ownGoalX + obs.AttackingDirectionX * GoalkeeperSupportModel.MinGoalLineDepthMeters;
        if ((idealSpot.X - minGoalLineX) * obs.AttackingDirectionX < 0f)
            idealSpot.X = minGoalLineX;

        // The keeper stays in front of his goal in both phases: the angle can point wide, but his job is to be
        // between the ball and the goal, so a wide ball does not take him with it.
        float lateral = _pitch.HalfGoalWidth * 0.78f;
        idealSpot.Y = Math.Clamp(idealSpot.Y, -lateral, lateral);

        Vector2 move = idealSpot - selfXZ;
        float moveDist = move.Length();
        Vector2 moveDir = moveDist > 0.15f ? (move / moveDist) * Math.Clamp(moveDist / 1.8f, 0.45f, 1.0f) : Vector2.Zero;
        bool sprint = moveDist > 2.0f || (_recoveringToLine && !teamHasBall && moveDist > 0.25f);
        Vector2 faceDir = SimMath.SafeNormalize(ballXZ - selfXZ, dirGoalToBall);

        _debugSummary = teamHasBall ? "GK:Support" : "GK:AngleBisect";
        return new FootballerCommand(
            moveDir, faceDir, sprint, false, false, false, false, Vector3.Zero,
            KickIntentType.None, Vector3.UnitX, 0f, 0f);
    }

    private static bool HasGoalSideOutfieldDefender(
        in FootballerObservation obs,
        float ownGoalX,
        Vector2 ballXZ)
    {
        float ballProgress = (ballXZ.X - ownGoalX) * obs.AttackingDirectionX;
        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity entity = obs.VisiblePlayers[i];
            if (entity.Team != obs.SelfTeam || entity.Role == TacticalRole.Goalkeeper) continue;
            float mateProgress = (entity.EstimatedPosition.X - ownGoalX) * obs.AttackingDirectionX;
            if (mateProgress <= ballProgress + 0.5f && MathF.Abs(entity.EstimatedPosition.Z - ballXZ.Y) <= 14f)
                return true;
        }

        return false;
    }

    /// <summary>
    /// A caught ball is held, not chased. Audit F03: the keeper stood still for a beat, then chose
    /// distribution — never <c>GK:Rush1v1Sweep</c> on its own catch, and never the generic tackle
    /// branch that used to propel the ball toward its own goal.
    /// </summary>
    private FootballerCommand DecideHeldBall(in FootballerObservation obs, float ownGoalX)
    {
        Vector2 upfield = new(obs.AttackingDirectionX, 0f);

        if (obs.BallHoldRemainingSeconds > 0f || !obs.AvailableToKick)
        {
            State = obs.BallHoldRemainingSeconds > 0f
                ? GoalkeeperState.HoldingBall
                : GoalkeeperState.Recovering;
            _debugSummary = $"GK:HoldingBall({obs.BallHoldRemainingSeconds:F2}s)";
            return new FootballerCommand(
                Vector2.Zero, upfield, false, false, false, false, false, Vector3.Zero,
                KickIntentType.None, Vector3.UnitX, 0f, 0f);
        }

        State = GoalkeeperState.Distribution;
        return DecideDistributionOrSave(obs, ownGoalX);
    }

    /// <summary>
    /// A6.5b: the keeper's distribution is <b>priced</b>, not ranked by a heuristic.
    ///
    /// What it replaces (A4.9 left it open): every team-mate within 6–42 m was scored by
    /// <c>laneClearance × 2 − distance × (profile ? 0.8 : −0.4)</c>, the lane threshold was a bare 0.45, and if
    /// nothing cleared it the keeper hoofed a fixed 0.72-power lofted ball down the line with no receiver at all.
    /// The first ball a team plays is the one that decides whether it plays out, and it was the only ball in the
    /// match that had no success estimate.
    ///
    /// Now every candidate is the carrier's own chain: <see cref="PassPlanner"/> plans the ball,
    /// <see cref="PassSuccessModel"/> estimates the completion, <see cref="ReceptionValueModel"/> values what
    /// the receiver gets, and <see cref="ActionValueScale"/> composes them into
    /// <c>p × reception − (1 − p) × loss</c> — the same scale, in the same units, as every other pass in the
    /// match. A raised ball is only priced where the ground route cannot reach the receiver at all, and it is
    /// priced on its own flight (<see cref="PassSuccessModel.EstimateLofted"/>). The profile's own style enters
    /// as a stated preference on the length of the ball, so a short-distribution side still plays out.
    ///
    /// The alternatives are the *clearance*, priced at <see cref="ActionValueScale.ClearanceBaseValue"/> on the
    /// same scale, so "no outlet good enough" is a real answer rather than a failed search; the wide safe ball
    /// survives only as the last resort when no delivery can be planned at all.
    /// </summary>
    private FootballerCommand DecideDistributionOrSave(in FootballerObservation obs, float ownGoalX)
    {
        State = GoalkeeperState.Distribution;
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);

        // A6.B9: the keeper's distribution is a pass like any other, so it keeps the same offside margin the
        // carrier's target gate keeps — every other ball in the match already does, and this one alone could
        // give away an indirect free kick in the keeper's own half. A goal kick is the one restart Law 11
        // exempts the receiver from, so there the gate is off (infinity never rejects).
        //
        // M5: read from the *armed restart*, not from the phase. Controllers are only asked for a decision on
        // a live tick, and a restart's pause resets the phase before play resumes, so a controller never sees
        // MatchPhase.GoalKick — the exemption was dead code while it read the phase.
        bool goalKick = GoalkeeperDecisionModel.IsGoalKickRestart(obs);
        float offsideLineProjX = goalKick
            ? float.PositiveInfinity
            : OffsideTactics.BelievedLineProjX(obs, _pitch.HalfLength);

        // What losing the ball here costs, on the same scale every other pass uses: this is the keeper's own
        // goal, so it is the most expensive place on the pitch to give it away.
        float loss = ActionValueScale.LossCost(obs.PerceivedBallPosition.X * obs.AttackingDirectionX);
        float bestScore = ActionValueScale.ClearanceBaseValue;
        FootballerCommand bestCommand = default;
        string bestLabel = string.Empty;
        int bestMateId = 0;
        float bestCompletion = 0f;
        float bestDistance = 0f;
        GoalkeeperDistributionKind bestKind = GoalkeeperDistributionKind.None;

        // A8.5: this goal kick's routine names the outlet the team's shared picture chose. It is a bounded
        // preference on the keeper's own score, never a replacement for it — and only for the designated taker,
        // which on a goal kick is this keeper (a locked human never inherits an AI routine).
        int routineReceiverId = goalKick && obs.Routine.IsTaker ? obs.Routine.ReceiverId : 0;

        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity mate = obs.VisiblePlayers[index];
            if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;

            // An offside receiver is not an outlet, whatever the ball is worth.
            if (mate.EstimatedPosition.X * obs.AttackingDirectionX >
                offsideLineProjX - OffsideTactics.MarginMeters)
            {
                continue;
            }

            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            float distance = Vector2.Distance(ballXZ, mateXZ);
            if (distance < MinDistributionMeters || distance > MaxDistributionMeters) continue;

            float preference = DistributionPreference(obs, distance);
            if (mate.PlayerId == routineReceiverId) preference += RestartRoutinePreference;

            Vector2 mateVelocityXZ = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);
            PassPlan plan = _passPlanner.PlanGroundPass(
                ballXZ, mate.PlayerId, mateXZ, mateVelocityXZ, MaxReceivableSpeed);

            // Audit F03/F12: a distribution that would run through the keeper's own goal mouth is never a
            // safe outlet, however well it is priced. When off the goal line in open play, also refuse
            // backward ground passes aimed toward own goal so scatter or a pressing striker cannot turn
            // a release into a point-blank conceded goal.
            bool backwardGroundOffLine = !goalKick &&
                                         MathF.Abs(ballXZ.X - ownGoalX) > 4.0f &&
                                         plan.AimDirectionXZ.X * obs.AttackingDirectionX < -0.15f;
            if (plan.Feasible && !backwardGroundOffLine && !AimCrossesOwnGoal(ballXZ, plan.AimDirectionXZ, ownGoalX))
            {
                float lane = TacticalUtilityAiController.EvaluateLaneClearance(
                    ballXZ, plan.TargetXZ, obs.VisiblePlayers, obs.SelfTeam);
                PassSuccessTerms terms = _passSuccess.Estimate(obs, mate, plan, lane);
                // Reject blocked ground lanes or an opponent standing directly inside the keeper's
                // immediate release cone so the keeper never rolls the ball straight into a striker.
                if (terms.LaneBlocked || HasOpponentInImmediateReleaseCone(obs, ballXZ, plan.AimDirectionXZ))
                    continue;
                float reception = _receptionValue.Evaluate(
                    obs, mate.PlayerId, plan.TargetXZ, terms.DefenderPressure01).Value;
                float score = ActionValueScale.ExpectedValue(terms.CompletionProbability01, reception, loss)
                              + preference;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestMateId = mate.PlayerId;
                    bestLabel = $"Ground {terms.CompletionProbability01:F2}";
                    bestCompletion = terms.CompletionProbability01;
                    bestDistance = distance;
                    bestKind = GoalkeeperDistributionKind.Ground;
                    bestCommand = BuildPassCommand(
                        plan.AimDirectionXZ, plan.Power01, KickIntentType.GroundPass, mate.PlayerId);
                }

                continue;
            }

            // The ground route cannot reach him: price the raised ball on its own flight. A raised ball into a
            // receiver the defender can also reach is expensive, which is the model doing its job.
            float raisedLane = goalKick
                ? TacticalUtilityAiController.EvaluateLaneClearance(ballXZ, mateXZ, obs.VisiblePlayers, obs.SelfTeam)
                : 1f;
            LoftedPassTerms raised = _passSuccess.EstimateLofted(obs, mate, distance, raisedLane);
            if (!raised.Feasible) continue;

            Vector2 aim = SimMath.SafeNormalize(raised.LandingXZ - ballXZ,
                new Vector2(obs.AttackingDirectionX, 0f));
            if (AimCrossesOwnGoal(ballXZ, aim, ownGoalX)) continue;

            float raisedReception = _receptionValue.Evaluate(
                obs, mate.PlayerId, raised.LandingXZ, raised.LandingPressure01).Value;
            float raisedScore = ActionValueScale.ExpectedValue(
                raised.CompletionProbability01, raisedReception, loss) + preference;

            if (raisedScore > bestScore)
            {
                bestScore = raisedScore;
                bestMateId = mate.PlayerId;
                bestLabel = $"Raised {raised.CompletionProbability01:F2}";
                bestCompletion = raised.CompletionProbability01;
                bestDistance = raised.DistanceMeters;
                bestKind = GoalkeeperDistributionKind.Raised;
                bestCommand = BuildPassCommand(aim, raised.Power01, KickIntentType.LoftedPass, mate.PlayerId);
            }
        }

        if (bestMateId != 0)
        {
            LastDistribution = new GoalkeeperDistribution(bestKind, bestMateId, bestCompletion, bestDistance);
            _debugSummary = $"GK:PassTo#{bestMateId}({bestLabel})";
            return bestCommand;
        }

        return SafeDistribution(obs, ownGoalX);
    }

    /// <summary>
    /// The profile's distribution style as a stated preference on the length of the ball (A6.5b): a side that
    /// plays out from the back values a shorter outlet, a direct side values the ground gained. It is a
    /// preference, not a filter — a short side still goes long when nothing short is playable.
    /// </summary>
    private static float DistributionPreference(in FootballerObservation obs, float distanceMeters)
    {
        float reach = Math.Clamp(distanceMeters / MaxDistributionMeters, 0f, 1f);
        return obs.TeamProfile.ShortGoalkeeperDistribution
            ? -DistributionStyleBias01 * reach
            : DistributionStyleBias01 * reach;
    }

    private static FootballerCommand BuildPassCommand(
        Vector2 aimDirection, float power01, KickIntentType kickType, int receiverId) =>
        new(aimDirection, aimDirection, false, false, false, false, false, Vector3.Zero,
            kickType, new Vector3(aimDirection.X, 0f, aimDirection.Y), power01, 0f)
        {
            IntendedReceiverId = receiverId
        };

    /// <summary>
    /// Last resort: no team-mate could be given a ball that is worth playing, so the keeper gets it away from
    /// his own goal down the line. Deliberately plain — a keeper must release the ball, and the six-second rule
    /// that would otherwise punish holding it is not modelled (A6.6's law-model limitations).
    /// </summary>
    private FootballerCommand SafeDistribution(in FootballerObservation obs, float ownGoalX)
    {
        Vector2 wideAim = SimMath.SafeNormalize(
            new Vector2(obs.AttackingDirectionX, obs.SelfPosition.Z >= 0f ? 0.35f : -0.35f),
            new Vector2(obs.AttackingDirectionX, 0f));

        // A ball aimed at his own goal mouth is not a release, whatever else is true.
        if (AimCrossesOwnGoal(new Vector2(obs.SelfPosition.X, obs.SelfPosition.Z), wideAim, ownGoalX))
            wideAim = new Vector2(obs.AttackingDirectionX, 0f);

        LastDistribution = new GoalkeeperDistribution(GoalkeeperDistributionKind.SafeBall, 0, 0f, 0f);
        _debugSummary = "GK:SafeDistribution";
        return new FootballerCommand(
            wideAim, wideAim, false, false, false, false, false, Vector3.Zero,
            KickIntentType.LoftedPass, new Vector3(wideAim.X, 0f, wideAim.Y), 0.72f, 0f);
    }

    private static bool HasOpponentInImmediateReleaseCone(
        in FootballerObservation obs,
        Vector2 ballXZ,
        Vector2 aimDirXZ)
    {
        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity opp = obs.VisiblePlayers[i];
            if (opp.Team == obs.SelfTeam) continue;
            Vector2 toOpp = new(opp.EstimatedPosition.X - ballXZ.X, opp.EstimatedPosition.Z - ballXZ.Y);
            float distSq = toOpp.LengthSquared();
            if (distSq > 2.8f * 2.8f) continue;
            if (distSq <= 1.35f * 1.35f) return true;
            float dist = MathF.Sqrt(distSq);
            if (Vector2.Dot(toOpp / dist, aimDirXZ) > 0.25f) return true;
        }
        return false;
    }

    /// <summary>
    /// True when a kick from <paramref name="fromXZ"/> along <paramref name="aimDirXZ"/> would cross
    /// the goalkeeper's own goal line inside (or just beside) the goal mouth.
    /// </summary>
    private bool AimCrossesOwnGoal(Vector2 fromXZ, Vector2 aimDirXZ, float ownGoalX)
    {
        float towardOwnGoal = ownGoalX > 0f ? aimDirXZ.X : -aimDirXZ.X;
        if (towardOwnGoal <= 0.05f) return false;

        float distanceToGoalLine = MathF.Abs(ownGoalX - fromXZ.X);
        float timeToGoalLine = distanceToGoalLine / MathF.Max(0.05f, MathF.Abs(aimDirXZ.X));
        float zAtGoalLine = fromXZ.Y + aimDirXZ.Y * timeToGoalLine;
        return MathF.Abs(zAtGoalLine) <= _pitch.HalfGoalWidth + 1.5f;
    }
}

public readonly record struct MatchRuleEvent(
    float MatchTimeSeconds,
    string EventType,
    TeamId Team,
    int? PlayerId,
    Vector3 Location,
    string Details
)
{
    /// <summary>
    /// The attacking player credited with a goal, or null for an own goal (audit F20). <see cref="PlayerId"/>
    /// stays the physical last toucher, so a keeper's failed save is no longer indistinguishable from a
    /// defender's own goal or from an attacker's goal after a save.
    /// </summary>
    public int? ScorerPlayerId { get; init; }

    /// <summary>The defending player who put the ball into their own goal, when that is how it went in.</summary>
    public int? OwnGoalPlayerId { get; init; }

    /// <summary>True when the goal is credited as an own goal.</summary>
    public bool IsOwnGoal => OwnGoalPlayerId.HasValue;
}

/// <summary>
/// The world as it stood when the ball was played, captured by the engine before the physics step and
/// handed to the rules engine with the tick's contacts.
///
/// Why it exists: <see cref="MatchRulesEngine.StepRules"/> runs *after* <c>BallPhysicsSolver.Step</c>,
/// so the live <see cref="BallState"/> has already moved when a contact is judged. A laws decision
/// read from a post-integration ball is decided by where the ball is going, not by where it was played.
///
/// The buffer is reused: <see cref="Capture"/> overwrites a preallocated array, so turning this on
/// costs no per-tick allocation. Player geometry is recorded even though locomotion and contact
/// resolution currently happen in one call, because A1.2 moves kicks to the intent executor and the
/// positions can then legitimately differ between the play and the rules pass.
/// </summary>
public sealed class ContactGeometrySnapshot
{
    private readonly int[] _playerIds;
    private readonly TeamId[] _playerTeams;
    private readonly Vector3[] _playerPositions;
    private readonly bool[] _playerActive;

    public ContactGeometrySnapshot(int capacity = 48)
    {
        if (capacity < 1) throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "Capacity must be positive.");
        _playerIds = new int[capacity];
        _playerTeams = new TeamId[capacity];
        _playerPositions = new Vector3[capacity];
        _playerActive = new bool[capacity];
    }

    /// <summary>True once <see cref="Capture"/> ran for the current tick.</summary>
    public bool IsCaptured { get; private set; }

    public int Tick { get; private set; }
    public Vector3 BallPosition { get; private set; }
    public int Count { get; private set; }

    public void Reset()
    {
        IsCaptured = false;
        Tick = 0;
        BallPosition = default;
        Count = 0;
    }

    /// <summary>Overwrites the buffer with the players and ball position of one play.</summary>
    public void Capture(int tick, IReadOnlyList<FootballerState> players, Vector3 ballPosition)
    {
        Tick = tick;
        BallPosition = ballPosition;
        Count = 0;

        for (int i = 0; i < players.Count && Count < _playerIds.Length; i++)
        {
            FootballerState player = players[i];
            _playerIds[Count] = player.Id;
            _playerTeams[Count] = player.Team;
            _playerPositions[Count] = player.Position;
            _playerActive[Count] = player.IsActiveOnPitch;
            Count++;
        }

        IsCaptured = true;
    }

    public int PlayerIdAt(int index) => _playerIds[index];
    public TeamId TeamAt(int index) => _playerTeams[index];
    public Vector3 PositionAt(int index) => _playerPositions[index];
    public bool IsActiveAt(int index) => _playerActive[index];
}

public sealed partial class MatchRulesEngine
{
    private readonly PitchDimensions _pitch;
    private readonly float _ballRadius;
    private readonly HashSet<int> _playersInOffsidePositionAtLastPass = new();
    private TeamId? _lastPassTeam;
    private bool _restartAwaitingKick;

    // Audit F14: a restart that cannot score directly (an indirect free kick, a throw-in) is armed
    // when its first play is made and satisfied by the next touch of any player.
    private bool _secondTouchPending;
    private TeamId _secondTouchRestartTeam;

    // Audit F20: goal attribution is tracked separately from the ball's last touch. The shot survives
    // a save (a parried shot that still goes in is the shooter's goal, not the keeper's own goal) but
    // is cleared by any other touch.
    private BallContactEvent? _lastShotContact;

    public MatchRulesEngine(
        PitchDimensions pitch,
        float ballRadius = BallGeometry.DefaultRadius,
        StoppageTransitionMode transitionMode = StoppageTransitionMode.InstantReady)
    {
        ArgumentNullException.ThrowIfNull(pitch);
        // Audit F22: the rules' whole-ball plane comes from this radius, so it is validated instead
        // of silently replaced, and the pitch must be a real pitch.
        SimulationConfigValidation.ValidatePitch(pitch);
        if (!float.IsFinite(ballRadius) || ballRadius <= 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ballRadius), ballRadius, "The ball radius must be a finite, positive number.");
        }

        _pitch = pitch;
        _ballRadius = ballRadius;
        TransitionMode = transitionMode;
        _fallbackSetPieceJobs = new Tactics.TeamJobCoordinator(_pitch);
    }

    public MatchPhase Phase { get; private set; } = MatchPhase.PreKickoff;

    /// <summary>Half currently being played. Independent of <see cref="Phase"/> (audit F05).</summary>
    public MatchPeriod Period { get; private set; } = MatchPeriod.FirstHalf;

    public float MatchClockSeconds { get; private set; }
    public int HomeScore { get; private set; }
    public int AwayScore { get; private set; }
    public TeamId RestartTeam { get; private set; } = TeamId.Home;
    public Vector3 RestartSpot { get; private set; } = Vector3.Zero;
    public int? DesignatedSetPieceTakerId { get; private set; }
    public float PhasePauseTimer { get; private set; }
    public List<MatchRuleEvent> Events { get; } = new();

    /// <summary>
    /// The restart that put the ball back into play and has not had its first touch yet (audit F14).
    /// It is set when the restart is set up, stamped onto that first contact, and then cleared, so
    /// open play can never inherit a restart's exemptions.
    /// </summary>
    public RestartKind ActiveRestart { get; private set; } = RestartKind.None;

    /// <summary>
    /// True when the currently armed <see cref="RestartKind.IndirectFreeKick"/> was awarded for an
    /// offside offence, allowing presentation layers to display an explicit OFFSIDE banner.
    /// </summary>
    public bool ActiveRestartIsOffside { get; private set; }

    /// <summary>
    /// Accumulated stoppage time (in raw simulation seconds) for the current half. Applied only on
    /// match-length halves (&gt;= 60 s) so accelerated broadcast clocks display realistic added time
    /// without shifting short unit-test halves.
    /// </summary>
    public float AddedHalfTimeSeconds { get; private set; }

    private const float DynamicStoppageMinHalfSeconds = 60f;
    private const float NeutralWhistleMaxExtensionSeconds = 3.5f;
    private float _firstHalfRegulationSeconds;
    private bool _firstHalfHadStoppageTime;

    /// <summary>
    /// The restart stamped onto the most recent restart's first contact (audit F14). Diagnostic only:
    /// it proves what the match engine actually handed to the rules engine, while
    /// <see cref="ActiveRestart"/> is the live value.
    /// </summary>
    public RestartKind LastStampedRestartOrigin { get; private set; } = RestartKind.None;

    /// <summary>
    /// True while an indirect restart (an offside free kick or a throw-in) still needs a second touch
    /// before a goal can be awarded (audit F14).
    /// </summary>
    public bool AwaitingSecondTouchForGoal => _secondTouchPending;

    /// <summary>
    /// True while a whistle/setup delay or real-time stoppage aftermath/jog keeps open play suspended.
    /// Match clock and open-play possession/pass analytics pause while this is set (audit F06, SP1).
    /// </summary>
    public bool IsPlaySuspended =>
        PhasePauseTimer > 0f || SubPhase is StoppageSubPhase.Aftermath or StoppageSubPhase.TransitionJog;

    /// <summary>
    /// True only while a designated taker still has to take the restart. It is cleared by the
    /// taker's first real kick, so it cannot leak into open play (audit F07).
    /// </summary>
    public bool RestartAwaitingKick => _restartAwaitingKick;

    /// <summary>
    /// Stamps this tick's first contact with <see cref="ActiveRestart"/> (audit F14). The ball is
    /// stationary at a restart, so the first touch after it is the restart's first play. The engine
    /// calls this after execution and before <see cref="StepRules"/> so the rules engine can apply
    /// the Law 11 restart exemptions to the touch that actually made the restart.
    /// </summary>
    public void StampRestartOrigin(IList<BallContactEvent> contacts)
    {
        if (contacts.Count == 0 || ActiveRestart == RestartKind.None) return;

        RestartKind origin = ActiveRestart;
        ActiveRestart = RestartKind.None;
        ActiveRestartIsOffside = false;

        // The first contact is only the restart's own play when it belongs to the team that was
        // awarded the restart. An opponent who intercepts the first touch is playing the ball in
        // open play: the restart's Law 11 exemption and its direct-goal restriction are the
        // restarting team's, not the interceptor's. Stamping the intercepting touch would arm the
        // wrong team's second-touch requirement and exempt the wrong team from offside.
        if (contacts[0].Team != RestartTeam)
        {
            LastStampedRestartOrigin = RestartKind.None;
            return;
        }

        LastStampedRestartOrigin = origin;
        contacts[0] = contacts[0] with { RestartOrigin = origin };

        // SP1/SP2: a lawful restart execution ends the dead-ball sub-phase and arms IFAB's
        // double-touch prohibition against the taker until another active player touches the ball.
        if (contacts[0].Kind == BallContactKind.Kick)
        {
            SubPhase = StoppageSubPhase.None;
            SubPhaseTimer = 0f;
            SubPhaseMaxDuration = 0f;
            CommittedRunUpCommand = null;
            _restartAwaitingKick = false;
            DesignatedSetPieceTakerId = null;
            ArmDoubleTouchRestriction(contacts[0].PlayerId);
        }
    }

    public float GetHomeAttackDirectionX() => Period == MatchPeriod.SecondHalf ? -1.0f : 1.0f;

    public void StartMatch(IReadOnlyList<FootballerState> players, BallState ball)
    {
        Phase = MatchPhase.FirstHalf;
        Period = MatchPeriod.FirstHalf;
        MatchClockSeconds = 0f;
        AddedHalfTimeSeconds = 0f;
        _firstHalfRegulationSeconds = 0f;
        _firstHalfHadStoppageTime = false;
        ActiveRestartIsOffside = false;
        RestartTeam = TeamId.Home;
        DesignatedSetPieceTakerId = null;
        _restartAwaitingKick = false;
        SetupKickoffPositions(players, ball, TeamId.Home, GetHomeAttackDirectionX());
        Events.Add(new MatchRuleEvent(0f, "Kickoff", TeamId.Home, null, Vector3.Zero, "First Half Kickoff"));
    }

    /// <summary>
    /// Starts a match fragment from an already-described world (a scenario), instead of from a
    /// kickoff. The caller has already placed the players and the ball, so this only establishes the
    /// phase, clock and scoreboard, and clears every restart/offside trace that a kickoff would have
    /// reset.
    ///
    /// No restart is active: a fragment starts in open play. A fixture that wants a throw-in or a
    /// corner should ask for one rather than inherit an exemption by accident.
    /// </summary>
    public void StartScenario(
        float clockSeconds,
        MatchPeriod period,
        int homeScore,
        int awayScore,
        string label)
    {
        if (!float.IsFinite(clockSeconds) || clockSeconds < 0f)
            throw new ArgumentOutOfRangeException(nameof(clockSeconds), clockSeconds,
                "A scenario clock must be finite and non-negative.");
        if (homeScore < 0) throw new ArgumentOutOfRangeException(nameof(homeScore), homeScore, "Score cannot be negative.");
        if (awayScore < 0) throw new ArgumentOutOfRangeException(nameof(awayScore), awayScore, "Score cannot be negative.");

        Phase = MatchPhase.FirstHalf;
        Period = period;
        MatchClockSeconds = clockSeconds;
        HomeScore = homeScore;
        AwayScore = awayScore;
        RestartTeam = TeamId.Home;
        RestartSpot = Vector3.Zero;
        PhasePauseTimer = 0f;
        DesignatedSetPieceTakerId = null;
        _restartAwaitingKick = false;
        ActiveRestart = RestartKind.None;
        ActiveRestartIsOffside = false;
        AddedHalfTimeSeconds = 0f;
        _firstHalfRegulationSeconds = 0f;
        _firstHalfHadStoppageTime = false;
        LastStampedRestartOrigin = RestartKind.None;
        SubPhase = StoppageSubPhase.None;
        SubPhaseTimer = 0f;
        SubPhaseMaxDuration = 0f;
        CommittedRunUpCommand = null;
        _pendingKickoffFromGoalOrHalfTime = false;
        _stoppageAnchors.Clear();
        ClearDoubleTouchRestriction();
        ClearSecondTouchRequirement();
        ClearOffsidePhase();
        _lastShotContact = null;
        Events.Clear();
        Events.Add(new MatchRuleEvent(clockSeconds, "ScenarioStart", TeamId.Home, null, Vector3.Zero,
            string.IsNullOrWhiteSpace(label) ? "Scenario start" : label));
    }

    public void StepRules(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        float halfDurationSeconds,
        float dt,
        IReadOnlyList<BallContactEvent>? contactEvents = null,
        ContactGeometrySnapshot? contactGeometry = null)
    {
        if (Phase == MatchPhase.FullTime)
            return;

        TickDoubleTouchTimers(dt);

        if (SubPhase is StoppageSubPhase.Aftermath or StoppageSubPhase.TransitionJog)
        {
            StepStoppageSubPhase(players, ball, dt);
            return;
        }

        if (PhasePauseTimer > 0f)
        {
            PhasePauseTimer -= dt;
            if (PhasePauseTimer <= 0f)
                ResumePlayFromRestart(players, ball);
            return;
        }

        ConsumeRestartIfTaken(players, ball, contactEvents);

        if (SubPhase is StoppageSubPhase.Ready or StoppageSubPhase.RunUp)
        {
            SubPhaseTimer += dt;

            // SP1 deterministic ceiling: if a taker never executes within ReadyMaxSeconds (or is
            // blocked past RunUp expiry + grace window), release the dead-ball lock so a match can never stall.
            bool readyTimedOut = SubPhase == StoppageSubPhase.Ready &&
                                 SubPhaseMaxDuration > 0f &&
                                 SubPhaseTimer >= SubPhaseMaxDuration;
            bool runUpTimedOut = SubPhase == StoppageSubPhase.RunUp &&
                                 SubPhaseMaxDuration > 0f &&
                                 SubPhaseTimer >= SubPhaseMaxDuration + 0.25f;
            if (readyTimedOut || runUpTimedOut)
            {
                if (ball.HoldKind == BallHoldKind.ThrowInOverhead)
                {
                    float inwardZ = RestartSpot.Z >= 0f ? -1f : 1f;
                    ball.HeldByPlayerId = null;
                    ball.HoldKind = BallHoldKind.None;
                    ball.Position = new Vector3(RestartSpot.X, _ballRadius, RestartSpot.Z + inwardZ * 0.6f);
                    ball.PreviousPosition = ball.Position;
                    ball.Velocity = new Vector3(0f, 0.2f, inwardZ * 3.5f);
                }
                SubPhase = StoppageSubPhase.None;
                SubPhaseTimer = 0f;
                SubPhaseMaxDuration = 0f;
                CommittedRunUpCommand = null;
                _restartAwaitingKick = false;
                DesignatedSetPieceTakerId = null;
                ActiveRestart = RestartKind.None;
                ActiveRestartIsOffside = false;
            }
        }

        MatchClockSeconds += dt;
        float homeDirX = GetHomeAttackDirectionX();

        if (Phase == MatchPhase.FirstHalf)
        {
            float effectiveFirstHalfEnd = ResolveHalfEndClockSeconds(halfDurationSeconds, isSecondHalf: false, ball);
            if (MatchClockSeconds >= effectiveFirstHalfEnd)
            {
                _firstHalfRegulationSeconds = halfDurationSeconds;
                _firstHalfHadStoppageTime = halfDurationSeconds >= DynamicStoppageMinHalfSeconds &&
                                            MatchClockSeconds > halfDurationSeconds + 0.01f;
                BeginHalfTimeAftermath();
                Events.Add(new MatchRuleEvent(MatchClockSeconds, "HalfTime", TeamId.Away, null, Vector3.Zero, $"HT {HomeScore}-{AwayScore}"));
                return;
            }
        }
        if (Phase == MatchPhase.SecondHalf)
        {
            float effectiveSecondHalfEnd = ResolveHalfEndClockSeconds(halfDurationSeconds, isSecondHalf: true, ball);
            if (MatchClockSeconds >= effectiveSecondHalfEnd)
            {
                Phase = MatchPhase.FullTime;
                Events.Add(new MatchRuleEvent(MatchClockSeconds, "FullTime", TeamId.Home, null, Vector3.Zero, $"FT {HomeScore}-{AwayScore}"));
                return;
            }
        }

        if (contactEvents is { Count: > 0 } && ProcessContactEvents(contactEvents, players, ball, homeDirX, contactGeometry))
            return;

        if (TryResolveBoundaryEvent(ball, players, homeDirX))
            return;
    }

    /// <summary>
    /// Classifies the ball's first exit from the field of play, or a goal (audit F20). The crossing the
    /// physics solver recorded on its substeps is authoritative: it carries the position at the moment
    /// the whole ball crossed, so the geometry is read there (a high shot descending behind the goal is
    /// not a goal) and the first event of the tick wins (a diagonal exit can cross a touchline before a
    /// goal line). Only a ball moved without physics falls back to the endpoint check.
    /// </summary>
    private bool TryResolveBoundaryEvent(
        BallState ball,
        IReadOnlyList<FootballerState> players,
        float homeDirX)
    {
        // SP2: while a throw-in ball is legally held overhead outside the touchline (or awaiting
        // release in Ready/RunUp), do not re-trigger out-of-play boundary events.
        if (ActiveRestart == RestartKind.ThrowIn && SubPhase is StoppageSubPhase.Ready or StoppageSubPhase.RunUp)
            return false;

        if (!TryGetBoundaryEvent(ball, out BallBoundary boundary, out Vector3 at))
            return false;

        if (boundary is BallBoundary.GoalLineNegativeX or BallBoundary.GoalLinePositiveX)
        {
            bool crossedPositiveX = boundary == BallBoundary.GoalLinePositiveX;
            TeamId defendingEndTeam = (crossedPositiveX && homeDirX > 0f) || (!crossedPositiveX && homeDirX < 0f)
                ? TeamId.Away
                : TeamId.Home;

            // Whole-ball geometry (Law 9/10): a goal needs the ball's whole body past the line, between
            // the posts and under the crossbar. The frame's swept collision already rejects contact, so
            // this only decides balls that cleared the frame.
            bool inGoalMouth = MathF.Abs(at.Z) + _ballRadius <= _pitch.HalfGoalWidth &&
                               at.Y + _ballRadius <= _pitch.GoalHeight;

            if (inGoalMouth)
            {
                // Audit F14: an indirect restart (an offside free kick, or a throw-in) cannot score
                // until another player has touched the ball. A ball that goes straight in is a goal
                // kick - or a corner kick if the restart team put it into its own goal.
                if (_secondTouchPending)
                {
                    TeamId restartTeam = _secondTouchRestartTeam;
                    ClearSecondTouchRequirement();
                    if (restartTeam == defendingEndTeam)
                    {
                        TeamId attackingTeam = restartTeam == TeamId.Home ? TeamId.Away : TeamId.Home;
                        float ownGoalCornerX = crossedPositiveX ? _pitch.HalfLength - 0.5f : -_pitch.HalfLength + 0.5f;
                        float ownGoalCornerZ = at.Z >= 0f ? _pitch.HalfWidth - 0.5f : -_pitch.HalfWidth + 0.5f;
                        TriggerSetPiece(MatchPhase.CornerKick, attackingTeam,
                            new Vector3(ownGoalCornerX, _ballRadius, ownGoalCornerZ), players, ball,
                            "Corner Kick (indirect restart into own goal)", RestartKind.CornerKick);
                    }
                    else
                    {
                        float restartGoalKickX = crossedPositiveX ? _pitch.HalfLength - 5.5f : -_pitch.HalfLength + 5.5f;
                        TriggerSetPiece(MatchPhase.GoalKick, defendingEndTeam,
                            new Vector3(restartGoalKickX, _ballRadius, 0f), players, ball,
                            "Goal Kick (indirect restart cannot score directly)", RestartKind.GoalKick);
                    }
                    return true;
                }

                TeamId scoringTeam = defendingEndTeam == TeamId.Home ? TeamId.Away : TeamId.Home;

                if (scoringTeam == TeamId.Home) HomeScore++;
                else AwayScore++;

                // Audit F20: the goal event keeps the physical last toucher in PlayerId but carries the
                // attribution separately, so a failed save is not reported as an own goal.
                AttributeGoal(ball, scoringTeam, out int? scorerId, out int? ownGoalId);
                string credit = scorerId is int scorer
                    ? $"scorer #{scorer}"
                    : ownGoalId is int ownGoal
                        ? $"own goal #{ownGoal}"
                        : "unattributed";
                Events.Add(new MatchRuleEvent(MatchClockSeconds, "Goal", scoringTeam, ball.LastTouchedByPlayerId, at,
                    $"Goal! Score {HomeScore}-{AwayScore} ({credit})")
                {
                    ScorerPlayerId = scorerId,
                    OwnGoalPlayerId = ownGoalId
                });

                BeginGoalScoredAftermath(scoringTeam, scorerId);
                return true;
            }

            if (ball.LastTouchedByTeam == defendingEndTeam)
            {
                TeamId attackingTeam = defendingEndTeam == TeamId.Home ? TeamId.Away : TeamId.Home;
                float cornerX = crossedPositiveX ? _pitch.HalfLength - 0.35f : -_pitch.HalfLength + 0.35f;
                float cornerZ = at.Z >= 0f ? _pitch.HalfWidth - 0.35f : -_pitch.HalfWidth + 0.35f;
                TriggerSetPiece(MatchPhase.CornerKick, attackingTeam, new Vector3(cornerX, _ballRadius, cornerZ), players, ball, "Corner Kick", RestartKind.CornerKick);
            }
            else
            {
                float gkX = crossedPositiveX ? _pitch.HalfLength - 5.5f : -_pitch.HalfLength + 5.5f;
                TriggerSetPiece(MatchPhase.GoalKick, defendingEndTeam, new Vector3(gkX, _ballRadius, 0f), players, ball, "Goal Kick", RestartKind.GoalKick);
            }
            return true;
        }

        TeamId throwTeam = ball.LastTouchedByTeam == TeamId.Home ? TeamId.Away : TeamId.Home;
        float clampedX = Math.Clamp(at.X, -_pitch.HalfLength + 1f, _pitch.HalfLength - 1f);
        float touchZ = boundary == BallBoundary.TouchlinePositiveZ ? _pitch.HalfWidth : -_pitch.HalfWidth;
        TriggerSetPiece(MatchPhase.ThrowIn, throwTeam, new Vector3(clampedX, _ballRadius, touchZ), players, ball, "Throw-In", RestartKind.ThrowIn);
        return true;
    }

    /// <summary>
    /// The first boundary event of this tick (audit F20): the physics crossing when there is one,
    /// otherwise the endpoint of a ball that was moved without physics (a teleport, a test fixture, a
    /// drill reset) - classified with the same whole-ball rule.
    /// </summary>
    private bool TryGetBoundaryEvent(BallState ball, out BallBoundary boundary, out Vector3 at)
    {
        if (ball.BoundaryCrossings.Count > 0)
        {
            BallBoundaryCrossing crossing = ball.BoundaryCrossings[0];
            boundary = crossing.Boundary;
            at = crossing.CrossingPosition;
            return true;
        }

        float goalLinePlane = _pitch.HalfLength + _ballRadius;
        float touchLinePlane = _pitch.HalfWidth + _ballRadius;
        Vector3 position = ball.Position;
        if (MathF.Abs(position.X) > goalLinePlane)
            boundary = position.X > 0f ? BallBoundary.GoalLinePositiveX : BallBoundary.GoalLineNegativeX;
        else if (MathF.Abs(position.Z) > touchLinePlane)
        {
            // SP2: a throw-in released from outside the touchline travels inward onto the pitch
            // on its first tick; do not mistake its inward entry for an out-of-bounds exit.
            bool movingInward = (position.Z > touchLinePlane && ball.Velocity.Z < -0.5f) ||
                                (position.Z < -touchLinePlane && ball.Velocity.Z > 0.5f);
            if (movingInward)
            {
                boundary = default;
                at = default;
                return false;
            }
            boundary = position.Z > 0f ? BallBoundary.TouchlinePositiveZ : BallBoundary.TouchlineNegativeZ;
        }
        else
        {
            boundary = default;
            at = default;
            return false;
        }

        at = position;
        return true;
    }

    /// <summary>
    /// Credits a goal (audit F20). The attacking scorer and an own goal are different outcomes:
    /// a ball put in by the scoring team's own last touch is that player's goal; a ball a save only
    /// deflected in stays the shooter's goal; anything else that a defender last played is an own goal.
    /// </summary>
    private void AttributeGoal(BallState ball, TeamId scoringTeam, out int? scorerId, out int? ownGoalId)
    {
        scorerId = null;
        ownGoalId = null;

        if (ball.LastTouchedByTeam == scoringTeam)
        {
            scorerId = ball.LastTouchedByPlayerId;
        }
        else if (_lastShotContact is { } shot && shot.Team == scoringTeam)
        {
            // A save is a deflection, not a deliberate play: the shot was still the play that beat the
            // keeper, so the goal is credited to the shooter rather than to the keeper as an own goal.
            scorerId = shot.PlayerId;
        }
        else
        {
            ownGoalId = ball.LastTouchedByPlayerId;
        }
    }

    /// <summary>
    /// Applies a tackle foul. Returns true when the foul produced a restart, which tells the
    /// execution layer to cancel the pending ball contact instead of overwriting the new setup
    /// (audit F13).
    /// </summary>
    public bool EvaluateTackleFoul(
        int tacklerId,
        int victimId,
        Vector3 contactLocation,
        float severity,
        IReadOnlyList<FootballerState> players,
        BallState ball)
    {
        if (severity < 0.72f) return false;

        FootballerState? tackler = null;
        FootballerState? victim = null;
        foreach (var p in players)
        {
            if (p.Id == tacklerId) tackler = p;
            if (p.Id == victimId) victim = p;
        }
        if (tackler == null || victim == null) return false;

        float homeDirX = GetHomeAttackDirectionX();
        float tacklerOwnGoalX = tackler.Team == TeamId.Home ? -homeDirX * _pitch.HalfLength : homeDirX * _pitch.HalfLength;
        bool inPenaltyBox = MathF.Abs(contactLocation.X - tacklerOwnGoalX) <= _pitch.PenaltyAreaLength &&
                            MathF.Abs(contactLocation.Z) <= _pitch.PenaltyAreaWidth * 0.5f;

        if (severity > 1.15f)
        {
            tackler.YellowCards++;
            if (severity > 1.55f || tackler.YellowCards >= 2)
            {
                tackler.IsSentOff = true;
                Events.Add(new MatchRuleEvent(MatchClockSeconds, "RedCard", tackler.Team, tackler.Id, contactLocation, "Sent Off"));
            }
            else
            {
                Events.Add(new MatchRuleEvent(MatchClockSeconds, "YellowCard", tackler.Team, tackler.Id, contactLocation, "Caution"));
            }
        }

        if (inPenaltyBox)
        {
            float penSpotX = tacklerOwnGoalX + (tacklerOwnGoalX < 0 ? _pitch.PenaltySpotDistance : -_pitch.PenaltySpotDistance);
            AccumulateStoppageTime(0.90f);
            TriggerSetPiece(MatchPhase.PenaltyKick, victim.Team, new Vector3(penSpotX, _ballRadius, 0f), players, ball, "Penalty Kick", RestartKind.PenaltyKick);
        }
        else
        {
            AccumulateStoppageTime(0.65f);
            TriggerSetPiece(MatchPhase.FreeKick, victim.Team, new Vector3(contactLocation.X, _ballRadius, contactLocation.Z), players, ball, "Free Kick", RestartKind.FreeKick);
        }

        return true;
    }

    /// <summary>
    /// Applies plays/touches reported by the execution layer. Offside eligibility is snapshotted at
    /// the moment the ball is played — including a second touch by the same player — instead of when
    /// the "last toucher" id happens to change (audit F08). Returns true if play was restarted.
    /// </summary>
    private bool ProcessContactEvents(
        IReadOnlyList<BallContactEvent> contacts,
        IReadOnlyList<FootballerState> players,
        BallState ball,
        float homeDirX,
        ContactGeometrySnapshot? contactGeometry)
    {
        foreach (var contact in contacts)
        {
            // SP2 IFAB Double-Touch Law: once a restart taker plays the ball, they may not play it
            // again until another active player has touched it. A different player's touch clears
            // the restriction; a deliberate second touch by the restricted taker awards an indirect
            // free kick to the opponent.
            if (DoubleTouchRestrictedPlayerId is int restrictedId && contact.RestartOrigin == RestartKind.None)
            {
                if (contact.PlayerId != restrictedId)
                {
                    ClearDoubleTouchRestriction();
                }
                else
                {
                    TeamId opponentTeam = contact.Team == TeamId.Home ? TeamId.Away : TeamId.Home;
                    Vector3 offenceSpot = contactGeometry is { IsCaptured: true }
                        ? contactGeometry.BallPosition
                        : contact.BallPosition;
                    TriggerSetPiece(MatchPhase.FreeKick, opponentTeam,
                        new Vector3(offenceSpot.X, _ballRadius, offenceSpot.Z), players, ball,
                        $"Double touch on restart by Player #{contact.PlayerId}", RestartKind.IndirectFreeKick);
                    return true;
                }
            }

            // Audit F20: attribution state follows the play, independently of the ball's last touch.
            // A shot survives a save (a parried shot that still goes in stays the shooter's goal) and
            // is cleared by any other touch, so an old shot can never be credited much later.
            if (contact.Kind == BallContactKind.Kick && KickIntents.IsShot(contact.Intent))
                _lastShotContact = contact;
            else if (!contact.IsSaveOrDeflection)
                _lastShotContact = null;

            // An offence is judged at the touch itself, before this touch's own phase transition
            // (audit F08/F14). A save no longer clears the restriction, so an attacker who was in an
            // offside position when the ball was played is still penalised if the keeper parries it
            // and they then play it.
            if (_lastPassTeam == contact.Team && _playersInOffsidePositionAtLastPass.Contains(contact.PlayerId))
            {
                TeamId defendingTeam = contact.Team == TeamId.Home ? TeamId.Away : TeamId.Home;
                // Audit F14: an offside offence is restarted with an INDIRECT free kick, so the ball
                // must be touched again before a goal can count (see StepRules).
                // The spot is where the offence happened — the touch — not where the ball has since
                // been integrated to (A1.4).
                Vector3 offenceSpot = contactGeometry is { IsCaptured: true }
                    ? contactGeometry.BallPosition
                    : contact.BallPosition;
                TriggerSetPiece(MatchPhase.FreeKick, defendingTeam,
                    new Vector3(offenceSpot.X, _ballRadius, offenceSpot.Z), players, ball,
                    $"Offside against Player #{contact.PlayerId}", RestartKind.IndirectFreeKick, isOffside: true);
                return true;
            }

            bool armsSecondTouch = ApplyContactToOffsidePhase(contact, players, ball, homeDirX, contactGeometry);

            // Any touch other than the restart kick itself satisfies an indirect restart's
            // second-touch requirement, after which a goal is allowed again.
            if (_secondTouchPending && !armsSecondTouch)
                ClearSecondTouchRequirement();
        }

        return false;
    }

    /// <summary>
    /// Applies one touch to the offside phase (audit F08/F14) and returns true when that touch is the
    /// first play of an indirect restart, i.e. when it arms the second-touch requirement rather than
    /// satisfying it.
    /// </summary>
    private bool ApplyContactToOffsidePhase(
        BallContactEvent contact,
        IReadOnlyList<FootballerState> players,
        BallState ball,
        float homeDirX,
        ContactGeometrySnapshot? contactGeometry)
    {
        // Law 11 restart exemptions: no offside offence can be committed from a throw-in, a goal
        // kick or a corner kick, so the restarting team's receivers are deliberately not snapshot.
        // A kickoff, a direct free kick and a penalty are normal play and do snapshot.
        //
        // A restart can be BOTH offside-exempt and unable-to-score-directly (a throw-in). The two
        // rules are independent, so the second-touch requirement must be armed before the exemption
        // returns: otherwise a throw-in could score directly, which Law 15 forbids.
        if (contact.Kind == BallContactKind.Kick && contact.RestartOrigin != RestartKind.None)
        {
            bool armsSecondTouch = false;
            if (RestartRules.RequiresSecondTouchBeforeGoal(contact.RestartOrigin))
            {
                _secondTouchPending = true;
                _secondTouchRestartTeam = contact.Team;
                armsSecondTouch = true;
            }

            if (RestartRules.ExemptsOffside(contact.RestartOrigin))
                ClearOffsidePhase();
            else
                SnapshotOffsidePositions(contact.PlayerId, contact.Team, players, ball, homeDirX, contactGeometry);

            return armsSecondTouch;
        }

        // Audit F14: a deliberate save is not a deliberate play under Law 11. It cannot remove an
        // existing offside restriction, so the snapshot is left exactly as it was.
        if (contact.IsSaveOrDeflection || !contact.IsDeliberatePlay)
            return false;

        if (contact.Kind == BallContactKind.Collection)
        {
            // A controlled touch ends the phase without starting a new one.
            ClearOffsidePhase();
        }
        else
        {
            // A kick or a tackle is a deliberate play: it ends the previous offside phase and opens
            // a new one for the team that just played the ball.
            SnapshotOffsidePositions(contact.PlayerId, contact.Team, players, ball, homeDirX, contactGeometry);
        }

        return false;
    }

    private void ClearOffsidePhase()
    {
        _playersInOffsidePositionAtLastPass.Clear();
        _lastPassTeam = null;
    }

    private void ClearSecondTouchRequirement()
    {
        _secondTouchPending = false;
        _secondTouchRestartTeam = default;
    }

    private void SnapshotOffsidePositions(
        int passerId,
        TeamId passerTeam,
        IReadOnlyList<FootballerState> players,
        BallState ball,
        float homeDirX,
        ContactGeometrySnapshot? contactGeometry)
    {
        _lastPassTeam = passerTeam;
        _playersInOffsidePositionAtLastPass.Clear();

        float attackDirX = passerTeam == TeamId.Home ? homeDirX : -homeDirX;

        // A1.4: judge the play by the geometry that existed when the ball was played. Without a
        // snapshot this falls back to live state, which is what every pre-A1.4 caller and test does.
        bool useSnapshot = contactGeometry is { IsCaptured: true };

        var oppCoords = new List<float>();
        if (useSnapshot)
        {
            for (int i = 0; i < contactGeometry!.Count; i++)
            {
                if (!contactGeometry.IsActiveAt(i) || contactGeometry.TeamAt(i) == passerTeam) continue;
                oppCoords.Add(contactGeometry.PositionAt(i).X * attackDirX);
            }
        }
        else
        {
            foreach (var p in players)
            {
                if (!p.IsActiveOnPitch || p.Team == passerTeam) continue;
                oppCoords.Add(p.Position.X * attackDirX);
            }
        }

        oppCoords.Sort();
        float secondLastOpponentProj = oppCoords.Count >= 2 ? oppCoords[^2] : _pitch.HalfLength;
        Vector3 ballAtPlay = useSnapshot ? contactGeometry!.BallPosition : ball.Position;
        float ballProj = ballAtPlay.X * attackDirX;
        float offsideLineProj = MathF.Max(0f, MathF.Max(secondLastOpponentProj, ballProj));

        if (useSnapshot)
        {
            for (int i = 0; i < contactGeometry!.Count; i++)
            {
                if (!contactGeometry.IsActiveAt(i) || contactGeometry.TeamAt(i) != passerTeam) continue;
                if (contactGeometry.PlayerIdAt(i) == passerId) continue;
                if (contactGeometry.PositionAt(i).X * attackDirX > offsideLineProj + 0.15f)
                    _playersInOffsidePositionAtLastPass.Add(contactGeometry.PlayerIdAt(i));
            }

            return;
        }

        foreach (var mate in players)
        {
            if (!mate.IsActiveOnPitch || mate.Team != passerTeam || mate.Id == passerId) continue;
            if (mate.Position.X * attackDirX > offsideLineProj + 0.15f)
            {
                _playersInOffsidePositionAtLastPass.Add(mate.Id);
            }
        }
    }

    private void TriggerSetPiece(
        MatchPhase restartPhase,
        TeamId awardedTeam,
        Vector3 spot,
        IReadOnlyList<FootballerState> players,
        BallState ball,
        string reason,
        RestartKind restartKind,
        bool isOffside = false)
    {
        Phase = restartPhase;
        RestartTeam = awardedTeam;
        RestartSpot = spot;
        _playersInOffsidePositionAtLastPass.Clear();
        AccumulateStoppageTime(restartKind switch
        {
            RestartKind.PenaltyKick => 1.10f,
            RestartKind.CornerKick => 0.45f,
            RestartKind.FreeKick or RestartKind.IndirectFreeKick => 0.45f,
            RestartKind.GoalKick => 0.35f,
            RestartKind.ThrowIn => 0.30f,
            _ => 0f
        });

        // Audit F13: a restart is an atomic state transition. Anything the previous passage of
        // play left behind (stale toucher, stale offside state, ball history, recovery timers,
        // residual velocity) must not leak into the restart.
        _lastPassTeam = null;
        ClearSecondTouchRequirement();
        ClearDoubleTouchRestriction();
        CommittedRunUpCommand = null;
        _pendingKickoffFromGoalOrHalfTime = false;
        _stoppageAnchors.Clear();
        _lastShotContact = null;
        LastGoalScorerId = null;
        LastGoalScoringTeam = null;

        // Audit F14: carry the restart's Law 11 semantics until its first touch is played. A corner
        // kick that never happens (the phase is replaced again) must not leave an exemption behind.
        ActiveRestart = restartKind;
        ActiveRestartIsOffside = isOffside && restartKind == RestartKind.IndirectFreeKick;
        LastStampedRestartOrigin = RestartKind.None;

        FootballerState? taker = SetPieceTakerSelector.SelectTaker(
            restartKind, awardedTeam, spot, players, GetHomeAttackDirectionX(), _pitch,
            _humanPlayerId, _humanSetPiecePreference);

        // Always refresh the designation: keeping a stale taker here is what let a sent-off
        // (or distant) player stay designated for the rest of the match (audit F07).
        DesignatedSetPieceTakerId = taker?.Id;
        _restartAwaitingKick = taker != null;

        GetStoppageBudgets(restartKind, awardedTeam, spot,
            out float aftermathSeconds, out float jogCeilingSeconds, out float readyMaxSeconds);
        ComputeTakerSetup(restartKind, awardedTeam, spot, taker, out Vector3 takerSpot, out Vector2 takerFacing);
        TakerSetupSpot = takerSpot;
        TakerSetupFacingXZ = takerFacing;

        if (TransitionMode == StoppageTransitionMode.RealTimeSkippable)
        {
            // SP1: let the ball settle and players decelerate during Aftermath, then jog in real time
            // during TransitionJog before entering Ready (skippable at any tick).
            PhasePauseTimer = 0f;
            ball.HeldByPlayerId = null;
            ball.HoldKind = BallHoldKind.None;
            ball.HeldReleaseDelaySeconds = 0f;
            ball.LastPlay = BallLastPlay.None;

            _pendingJogCeilingSeconds = jogCeilingSeconds;
            _pendingReadyMaxSeconds = readyMaxSeconds;
            SubPhase = StoppageSubPhase.Aftermath;
            SubPhaseTimer = 0f;
            SubPhaseMaxDuration = aftermathSeconds;

            Events.Add(new MatchRuleEvent(MatchClockSeconds, restartPhase.ToString(), awardedTeam, taker?.Id, spot, reason));
            return;
        }

        // InstantReady mode: preserve the brief setup pause while enforcing all SP2 taker positions,
        // overhead throw-in holding, and IFAB encroachment clamps immediately.
        PhasePauseTimer = 0.25f;
        SubPhase = StoppageSubPhase.Ready;
        SubPhaseTimer = 0f;
        SubPhaseMaxDuration = readyMaxSeconds;

        ResetTransientPlayerState(players);
        ComputeSetPieceAnchors(players, restartKind, awardedTeam, spot);

        foreach (var p in players)
        {
            if (!p.IsActiveOnPitch) continue;
            if (_stoppageAnchors.TryGetValue(p.Id, out Vector3 anchor))
            {
                p.Position = anchor;
                p.PreviousPosition = anchor;
            }
            if (taker != null && p.Id == taker.Id)
                p.FacingXZ = takerFacing;
        }

        SpotBallForRestart(ball, holdForThrowIn: restartKind == RestartKind.ThrowIn);

        Events.Add(new MatchRuleEvent(MatchClockSeconds, restartPhase.ToString(), awardedTeam, taker?.Id, spot, reason));
    }

    /// <summary>
    /// Clears transient contact/movement state so a restart starts from a known baseline (audit F13).
    /// </summary>
    private static void ResetTransientPlayerState(IReadOnlyList<FootballerState> players)
    {
        foreach (var p in players)
        {
            if (!p.IsActiveOnPitch) continue;
            p.Velocity = Vector3.Zero;
            p.KickRecoveryTimer = 0f;
            p.TackleRecoveryTimer = 0f;
            p.DribbleTouchTimer = 0f;
            p.ClearDribbleMoveState();
            p.ControlQuality01 = 0f;
        }
    }

    /// <summary>
    /// Consumes the restart designation once a lawful restart kick/throw is executed (SP2), or when
    /// the designated taker is no longer active on the pitch (audit F07).
    /// When <paramref name="contactEvents"/> is provided (live engine ticks), only a verified
    /// <see cref="BallContactKind.Kick"/> from the designated taker consumes the restart — never a
    /// stray velocity bump or accidental touch. When <paramref name="contactEvents"/> is null (direct
    /// rules-only unit fixtures), falls back to the ball velocity/toucher check.
    /// </summary>
    private void ConsumeRestartIfTaken(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        IReadOnlyList<BallContactEvent>? contactEvents = null)
    {
        if (!_restartAwaitingKick) return;

        // A designated taker who is no longer on the pitch must not strand the restart.
        if (DesignatedSetPieceTakerId is int takerId && !IsPlayerActive(players, takerId))
        {
            _restartAwaitingKick = false;
            DesignatedSetPieceTakerId = null;
            ActiveRestart = RestartKind.None;
            ActiveRestartIsOffside = false;
            SubPhase = StoppageSubPhase.None;
            CommittedRunUpCommand = null;
            return;
        }

        if (contactEvents is not null)
        {
            for (int i = 0; i < contactEvents.Count; i++)
            {
                BallContactEvent ev = contactEvents[i];
                if (ev.Kind != BallContactKind.Kick) continue;
                if (DesignatedSetPieceTakerId is int expectedTaker && ev.PlayerId != expectedTaker) continue;

                _restartAwaitingKick = false;
                DesignatedSetPieceTakerId = null;
                ActiveRestart = RestartKind.None;
                ActiveRestartIsOffside = false;
                SubPhase = StoppageSubPhase.None;
                SubPhaseTimer = 0f;
                SubPhaseMaxDuration = 0f;
                CommittedRunUpCommand = null;
                return;
            }
            return;
        }

        // Direct rules-only unit test fallback (no execution layer contact list supplied).
        if (!ball.LastTouchedByPlayerId.HasValue) return;
        if (ball.Velocity.LengthSquared() <= 0.01f) return;

        _restartAwaitingKick = false;
        DesignatedSetPieceTakerId = null;
        ActiveRestart = RestartKind.None;
        ActiveRestartIsOffside = false;
        SubPhase = StoppageSubPhase.None;
        CommittedRunUpCommand = null;
    }

    private static bool IsPlayerActive(IReadOnlyList<FootballerState> players, int playerId)
    {
        foreach (var p in players)
            if (p.Id == playerId) return p.IsActiveOnPitch;
        return false;
    }

    private void ResumePlayFromRestart(IReadOnlyList<FootballerState> players, BallState ball)
    {
        if (Phase == MatchPhase.HalfTime)
            TransitionToSecondHalfPeriod();

        if (Phase is MatchPhase.HalfTime or MatchPhase.GoalScored)
        {
            Phase = Period == MatchPeriod.SecondHalf ? MatchPhase.SecondHalf : MatchPhase.FirstHalf;
            SetupKickoffPositions(players, ball, RestartTeam, GetHomeAttackDirectionX());
            return;
        }

        // Audit F13: the taker designation must survive the resume. Clearing it here (the old
        // behaviour) meant the restart was never actually taken by the designated player: it was
        // dropped at the exact moment play became live, and the AI reverted to generic chasing.
        Phase = Period == MatchPeriod.SecondHalf ? MatchPhase.SecondHalf : MatchPhase.FirstHalf;
        if (ActiveRestart != RestartKind.None)
            SubPhase = StoppageSubPhase.Ready;
    }

    public void SetupKickoffPositions(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        TeamId kickoffTeam,
        float homeAttackDirX)
    {
        RestartTeam = kickoffTeam;
        RestartSpot = new Vector3(0f, _ballRadius, 0f);
        ball.Position = RestartSpot;
        ball.PreviousPosition = ball.Position;
        ball.Velocity = Vector3.Zero;
        ball.AngularVelocity = Vector3.Zero;
        ball.HeldByPlayerId = null;
        ball.HoldKind = BallHoldKind.None;
        ball.HeldReleaseDelaySeconds = 0f;
        ball.LastTouchedByTeam = kickoffTeam;
        ball.LastTouchedByPlayerId = null;
        ball.LastPlay = BallLastPlay.None;
        _playersInOffsidePositionAtLastPass.Clear();
        DesignatedSetPieceTakerId = null;
        _restartAwaitingKick = false;
        ClearOffsidePhase();
        ClearSecondTouchRequirement();
        ClearDoubleTouchRestriction();
        CommittedRunUpCommand = null;
        _pendingKickoffFromGoalOrHalfTime = false;
        _stoppageAnchors.Clear();
        _lastShotContact = null;
        LastGoalScorerId = null;
        LastGoalScoringTeam = null;

        // Audit F14: the kickoff is the restart in play until its first touch. It is NOT an offside
        // exemption (a player can be offside from a kickoff), so it is informational only.
        ActiveRestart = RestartKind.Kickoff;
        ActiveRestartIsOffside = false;
        LastStampedRestartOrigin = RestartKind.None;
        SubPhase = StoppageSubPhase.Ready;
        SubPhaseTimer = 0f;
        SubPhaseMaxDuration = ReadyTimeoutKickoffSeconds;

        ComputeKickoffAnchorsAndTaker(players, kickoffTeam, homeAttackDirX);

        foreach (var p in players)
        {
            if (!p.IsActiveOnPitch) continue;
            float sideDir = p.Team == TeamId.Home ? -homeAttackDirX : homeAttackDirX;
            if (_stoppageAnchors.TryGetValue(p.Id, out Vector3 anchor))
            {
                p.Position = anchor;
                p.PreviousPosition = anchor;
            }
            p.Velocity = Vector3.Zero;
            p.FacingXZ = DesignatedSetPieceTakerId == p.Id
                ? TakerSetupFacingXZ
                : new Vector2(-sideDir, 0f);
        }
    }

    private void AccumulateStoppageTime(float seconds)
    {
        if (seconds <= 0f) return;
        AddedHalfTimeSeconds += seconds;
    }

    private void TransitionToSecondHalfPeriod()
    {
        Period = MatchPeriod.SecondHalf;
        AddedHalfTimeSeconds = 0f;
        if (_firstHalfHadStoppageTime && _firstHalfRegulationSeconds >= DynamicStoppageMinHalfSeconds)
        {
            // Normalize second-half kickoff clock to the regulation half boundary so MatchDisplayClock
            // opens the second half cleanly at 45:00 rather than carrying first-half added time over.
            MatchClockSeconds = _firstHalfRegulationSeconds;
        }
        _firstHalfHadStoppageTime = false;
    }

    private float ResolveHalfEndClockSeconds(float halfDurationSeconds, bool isSecondHalf, BallState ball)
    {
        float regulationEnd = isSecondHalf ? halfDurationSeconds * 2.0f : halfDurationSeconds;
        if (halfDurationSeconds < DynamicStoppageMinHalfSeconds)
            return regulationEnd;

        float minAdded = MathF.Min(halfDurationSeconds * 0.022f, 5.5f); // ~1' broadcast minimum on 4-min half
        float maxAdded = MathF.Min(halfDurationSeconds * 0.075f, 18.0f);
        float targetAdded = Math.Clamp(MathF.Max(AddedHalfTimeSeconds, minAdded), minAdded, maxAdded);
        float baseEnd = regulationEnd + targetAdded;

        if (MatchClockSeconds < baseEnd)
            return baseEnd;

        // Neutral-phase whistle guard: never blow mid-shot or during an imminent box attack;
        // wait briefly until play clears the final 20 m or the hard extension cap expires.
        bool activeDanger = IsBallInAttackingDangerForWhistle(ball);
        if (activeDanger && MatchClockSeconds < baseEnd + NeutralWhistleMaxExtensionSeconds)
            return baseEnd + NeutralWhistleMaxExtensionSeconds;

        return baseEnd;
    }

    private bool IsBallInAttackingDangerForWhistle(BallState ball)
    {
        if (ActiveRestart is RestartKind.PenaltyKick or RestartKind.CornerKick)
            return true;

        float distToNearestGoalLine = _pitch.HalfLength - MathF.Abs(ball.Position.X);
        if (distToNearestGoalLine <= 20.0f && MathF.Abs(ball.Position.Z) <= _pitch.PenaltyAreaWidth * 0.55f)
            return true;

        // Live shot travelling toward either goal mouth.
        if (KickIntents.IsShot(ball.LastPlay.Intent))
        {
            float vx = ball.Velocity.X;
            if (MathF.Abs(vx) > 6.0f && (ball.Position.X * vx > 0f || distToNearestGoalLine <= 30.0f))
                return true;
        }

        return false;
    }
}
