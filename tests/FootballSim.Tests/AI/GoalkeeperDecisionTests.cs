using System.Collections.Generic;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using Xunit;

namespace FootballSim.Tests.AI;

/// <summary>
/// A6.5 at the decision level, and the A6 exit gate's keeper clause: <b>keeper and striker arrival
/// perturbations change sweep choices sensibly, and infeasible sweeps are declined</b>.
///
/// Every fixture is the keeper's own observation — a believed ball, believed opponents, the one reach model — and
/// the ball's real trajectory rolled from its believed state. The model's own physics lives in
/// <see cref="BallTrajectoryTests"/>; this file proves the two comparisons and that the controller acts on them.
/// </summary>
public sealed class GoalkeeperDecisionTests
{
    private static readonly PitchDimensions Pitch = new();

    private const int KeeperId = 1;
    private const int StrikerId = 15;
    private const int MateId = 6;

    // ---------------------------------------------------------------------------------------------
    // The gate clause: arrival perturbations.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// The same ball, the same keeper, the only difference a striker's distance. A striker already between the
    /// ball and the goal wins the race and the keeper stays on his line; a striker chasing from behind cannot
    /// catch the ball and the keeper sweeps. "Sensibly" is the point: the choice follows the arrival, not a
    /// radius.
    /// </summary>
    [Fact]
    public void SweepChoices_RespondToTheStrikerArrival()
    {
        BallState ball = RollingInward();

        GoalkeeperRace beaten = EvaluateSweep(ball, strikerXZ: new Vector2(-42f, 3f));
        GoalkeeperRace free = EvaluateSweep(ball, strikerXZ: new Vector2(-20f, 3f));

        Assert.True(free.ShouldGo,
            $"a striker 22 m behind the ball did not leave the keeper free to sweep: {free.Describe()}");
        Assert.Equal(GoalkeeperRaceReason.KeeperFirst, free.Reason);

        Assert.False(beaten.ShouldGo,
            $"a striker standing on the ball's path did not beat the keeper to it: {beaten.Describe()}");
        Assert.True(beaten.Reason is GoalkeeperRaceReason.OpponentFirst
                or GoalkeeperRaceReason.Contested
                or GoalkeeperRaceReason.KeeperCannotReach,
            $"the decline was reported as {beaten.Reason}");
        Assert.True(beaten.OpponentSeconds < free.OpponentSeconds,
            $"the near striker ({beaten.OpponentSeconds:F2} s) must arrive before the far one " +
            $"({free.OpponentSeconds:F2} s)");

        // Both worlds run the identical model over the identical ball: only the belief differs.
        Assert.True(free.KeeperSeconds < float.MaxValue);
    }

    /// <summary>
    /// An infeasible sweep is declined with a stated reason: the point the keeper would meet the ball at is
    /// outside his area (so his hands are no use there), or it is more ground than the horizon allows, or it is
    /// not the opponents' ball at all, or there is no prediction to race on. Evaluated on the model directly,
    /// because the controller's own gates are the cheap half of the question.
    ///
    /// A6.5b: the reported reason for "outside the area" is now the <b>meeting point's</b>, so the fixture is a
    /// keeper who is himself up the pitch — a sweeper-keeper's ordinary error, and the one the law is about.
    /// </summary>
    [Fact]
    public void InfeasibleSweeps_AreDeclinedWithAReason()
    {
        GoalkeeperRace outsideRace = ModelSweep(
            Stationary(position: new Vector3(-33f, 0.11f, 2f)), keeperXZ: new Vector2(-30f, 0f));
        Assert.False(outsideRace.ShouldGo);
        Assert.Equal(GoalkeeperRaceReason.OutsideArea, outsideRace.Reason);

        // Inside the area but 20 m away: no horizon puts him there in time.
        GoalkeeperRace farRace = ModelSweep(
            Stationary(position: new Vector3(-38f, 0.11f, 15f)), keeperXZ: new Vector2(-52f, 0f));
        Assert.False(farRace.ShouldGo);
        Assert.Equal(GoalkeeperRaceReason.KeeperCannotReach, farRace.Reason);

        // A friendly loose ball is never charged: the keeper's own back-pass is played with the feet.
        GoalkeeperRace friendly = ModelSweep(RollingInward(), possessingTeam: TeamId.Home);
        Assert.False(friendly.ShouldGo);
        Assert.Equal(GoalkeeperRaceReason.NotTheOpponentsBall, friendly.Reason);

        // No prediction, no sweeping: a guess is worse than staying home.
        GoalkeeperRace unpredicted = ModelSweep(RollingInward(), buildTrajectory: false);
        Assert.False(unpredicted.ShouldGo);
        Assert.Equal(GoalkeeperRaceReason.NoTrajectory, unpredicted.Reason);
    }

    /// <summary>
    /// A6.5b: the sweep's gates are the <b>meeting point's</b>, not the ball's current position. The same ball,
    /// the same keeper, only its direction differing: rolling in, the point he would meet it at is inside his
    /// area and he takes the race; rolling away, every point he could meet it at is outside the area, and the
    /// law says his hands are useless there, so he stays home.
    ///
    /// The ball starts 22.5 m from the goal line, which the old gate tested directly — so this is exactly the
    /// ball a keeper could not sweep before, even though he would meet it 15 m out.
    /// </summary>
    [Fact]
    public void TheSweepIsDecidedAtTheMeetingPoint_NotAtTheBallsCurrentPosition()
    {
        // A keeper 7.5 m off his line, with a ball rolling back toward him and his goal.
        var keeper = new Vector2(-45f, 0f);
        var incoming = new BallState
        {
            Position = new Vector3(-33f, 0.11f, 0f),
            PreviousPosition = new Vector3(-33f, 0.11f, 0f),
            Velocity = new Vector3(-4f, 0f, 0f)
        };

        GoalkeeperRace toward = ModelSweep(incoming, keeperXZ: keeper);
        Assert.True(toward.ShouldGo, $"a ball rolling into the area was declined: {toward.Describe()}");
        Assert.Equal(GoalkeeperRaceReason.KeeperFirst, toward.Reason);
        Assert.True(MathF.Abs(toward.MeetingPoint.X + Pitch.HalfLength) < Pitch.PenaltyAreaLength,
            $"the meeting point {toward.MeetingPoint} is outside the area in depth");

        // The same ball rolling the other way: the keeper cannot be at any point of its path, and every point he
        // could reach is behind the area line anyway.
        var away = new BallState
        {
            Position = new Vector3(-33f, 0.11f, 0f),
            PreviousPosition = new Vector3(-33f, 0.11f, 0f),
            Velocity = new Vector3(4f, 0f, 0f)
        };

        GoalkeeperRace outbound = ModelSweep(away, keeperXZ: keeper);
        Assert.False(outbound.ShouldGo, $"a ball rolling out of the area was swept: {outbound.Describe()}");
    }

    // ---------------------------------------------------------------------------------------------
    // The shot: dive only for a ball that is going in and can be reached.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A shot on target inside the dive launch window that the body can reach is dived for, and the dive goes
    /// to the ball's own interception point rather than to a fixed spot on the goal line.
    /// </summary>
    [Fact]
    public void AReachableShot_IsDivedFor_AtTheInterceptionPoint()
    {
        var controller = new GoalkeeperController(Pitch);
        FootballerState keeperState = Keeper(new Vector3(-50f, 0f, 0f));
        BallState ball = ShotFrom(new Vector3(-42f, 0.11f, -2.8f), new Vector3(-20f, 0f, 2f));

        FootballerCommand command = controller.Decide(
            Observe(keeperState, ball, possession: TeamId.Away), dt: 1f / 60f);

        Assert.True(controller.LastShot.IsOnTarget, "the shot was not recognised as on target");
        Assert.True(controller.LastShot.CanIntercept, "a shot at the keeper was declared out of reach");
        Assert.True(command.RequestKeeperDive, "the keeper did not dive for a reachable shot");
        Assert.StartsWith("GK:DiveSave", controller.GetDebugSummary());

        // The dive is aimed at a point on the ball's path, inside the goal mouth, in front of the line.
        Vector3 aim = keeperState.Position + command.KeeperDiveDirection;
        Assert.InRange(aim.X, -Pitch.HalfLength, -Pitch.HalfLength + 12f);
        Assert.InRange(aim.Z, -Pitch.HalfGoalWidth, Pitch.HalfGoalWidth);
    }

    /// <summary>
    /// A long-range on-target shot arriving later than <see cref="BallContactRules.KeeperDiveSeconds"/> (0.55 s)
    /// must NOT launch a premature dive on tick 1: the keeper tracks the interception point on foot first, then
    /// dives only inside the launch window (or catches standing) and physically saves the shot.
    /// </summary>
    [Fact]
    public void ALongRangeShotOutsideDiveWindow_TracksOnFootFirst_AndSavesWithoutPrematureDive()
    {
        var controller = new GoalkeeperController(Pitch);
        var execution = new FootballerExecutionSystem(Pitch);
        var ballPhysics = new BallPhysicsSolver(pitch: Pitch);
        var rng = new SeededRandom(12345UL);
        FootballerState keeperState = Keeper(new Vector3(-50.5f, 0f, 0f));
        // Driven 20 m shot at ~23 m/s toward Z = 2.4 m: crosses goal line in ~0.95 s, reaches keeper in ~0.85 s (> 0.55 s dive).
        BallState ball = ShotFrom(new Vector3(-32.5f, 0.45f, 0.4f), new Vector3(-23f, 2.8f, 2.1f));
        ball.LastTouchedByTeam = TeamId.Away;
        ball.LastTouchedByPlayerId = StrikerId;

        FootballerCommand firstCmd = controller.Decide(
            Observe(keeperState, ball, possession: TeamId.Away), dt: 1f / 60f);

        Assert.True(controller.LastShot.IsOnTarget, controller.LastShot.Describe());
        Assert.True(controller.LastShot.CanSave, controller.LastShot.Describe());
        Assert.True(controller.LastShot.InterceptSeconds > BallContactRules.KeeperDiveSeconds,
            $"fixture needs intercept beyond 0.55 s dive window, got {controller.LastShot.InterceptSeconds:F2} s");
        Assert.Equal(GoalkeeperState.Saving, controller.State);
        Assert.False(firstCmd.RequestKeeperDive,
            "keeper must not launch a 0.55 s dive when the ball is still ~0.95 s away");
        Assert.True(firstCmd.DesiredMoveDirectionXZ.LengthSquared() > 0.1f,
            "keeper must move on foot toward the interception point while waiting for the dive window");

        // Step the shot in real physics: verify the keeper actually saves it without diving prematurely.
        bool saved = false;
        bool divedWhileStillFar = false;
        for (int tick = 0; tick < 90; tick++)
        {
            keeperState.LastCommand = controller.Decide(
                Observe(keeperState, ball, possession: TeamId.Away), dt: SimConstants.FixedDeltaTime);
            if (keeperState.LastCommand.RequestKeeperDive &&
                controller.LastShot.InterceptSeconds > BallContactRules.KeeperDiveSeconds)
            {
                divedWhileStillFar = true;
            }

            execution.UpdateLocomotionAndContacts([keeperState], ball, rng, SimConstants.FixedDeltaTime, tick: tick);
            if (ball.HeldByPlayerId == keeperState.Id ||
                keeperState.LastExecutionDiagnostic is "GK:CleanCatch" or "GK:ReflexParry")
            {
                saved = true;
                break;
            }

            ballPhysics.Step(ball, SimConstants.FixedDeltaTime);
        }

        Assert.False(divedWhileStillFar, "keeper launched a dive while intercept was still beyond 0.55 s");
        Assert.True(saved, $"keeper failed to save the long-range shot (ball X={ball.Position.X:F2}, Z={ball.Position.Z:F2}, keeper Z={keeperState.Position.Z:F2})");
    }

    /// <summary>
    /// A shot only ~1.0 m off the keeper's line arriving in ~0.53 s must not trigger a full-speed dive at t=0
    /// (which would carry the keeper ~2.5 m across and overshoot the ball by 1.5 m). Tracking on foot first
    /// keeps the keeper on the line and produces a clean save.
    /// </summary>
    [Fact]
    public void AShortOffsetShotWithHalfSecondFlight_DoesNotOvershootWithPrematureDive()
    {
        var controller = new GoalkeeperController(Pitch);
        var execution = new FootballerExecutionSystem(Pitch);
        var ballPhysics = new BallPhysicsSolver(pitch: Pitch);
        var rng = new SeededRandom(12345UL);
        FootballerState keeperState = Keeper(new Vector3(-50f, 0f, 0f));
        BallState ball = ShotFrom(new Vector3(-40f, 0.11f, -2f), new Vector3(-20f, 0f, 2f));
        ball.LastTouchedByTeam = TeamId.Away;
        ball.LastTouchedByPlayerId = StrikerId;

        FootballerCommand firstCmd = controller.Decide(
            Observe(keeperState, ball, possession: TeamId.Away), dt: SimConstants.FixedDeltaTime);
        Assert.True(controller.LastShot.CanSave, controller.LastShot.Describe());
        Assert.False(firstCmd.RequestKeeperDive,
            "keeper should not launch a full-speed dive 0.53 s early for a 1.0 m lateral offset");

        bool saved = false;
        for (int tick = 0; tick < 60; tick++)
        {
            keeperState.LastCommand = controller.Decide(
                Observe(keeperState, ball, possession: TeamId.Away), dt: SimConstants.FixedDeltaTime);
            execution.UpdateLocomotionAndContacts([keeperState], ball, rng, SimConstants.FixedDeltaTime, tick: tick);
            if (ball.HeldByPlayerId == keeperState.Id ||
                keeperState.LastExecutionDiagnostic is "GK:CleanCatch" or "GK:ReflexParry")
            {
                saved = true;
                break;
            }

            ballPhysics.Step(ball, SimConstants.FixedDeltaTime);
        }

        Assert.True(saved, $"keeper failed to save the 1.0 m offset shot (ball={ball.Position}, keeper={keeperState.Position})");
    }

    /// <summary>
    /// A ball still under an opponent's control (dribbling fast toward goal) is not an in-flight shot and must
    /// never trigger a premature shot dive before the striker actually shoots.
    /// </summary>
    [Fact]
    public void AControlledBallDribblingTowardGoal_DoesNotTriggerShotDive()
    {
        var controller = new GoalkeeperController(Pitch);
        FootballerState keeperState = Keeper(new Vector3(-50f, 0f, 0f));
        BallState ball = ShotFrom(new Vector3(-44f, 0.11f, -1.5f), new Vector3(-9.5f, 0f, 0f));

        FootballerObservation obs = Observe(
            keeperState, ball, possession: TeamId.Away,
            controlState: BallControlState.Controlled, controllingPlayerId: StrikerId);

        FootballerCommand cmd = controller.Decide(obs, SimConstants.FixedDeltaTime);
        Assert.False(controller.ShotEvaluated, "a controlled dribble must not be evaluated as an in-flight shot");
        Assert.False(cmd.RequestKeeperDive, "keeper must not dive at a ball still controlled by a dribbler");
    }

    /// <summary>
    /// Once a dive finishes (<see cref="BallContactRules.KeeperDiveSeconds"/>), execution must transition cleanly
    /// out of <see cref="FootballerState.IsDiving"/> and enforce <see cref="BallContactRules.KeeperDiveRecoverySeconds"/>
    /// instead of chaining a second airborne dive immediately off the turf.
    /// </summary>
    [Fact]
    public void CompletedDive_EnforcesGetUpCooldown_BeforeSecondDiveCanLaunch()
    {
        var execution = new FootballerExecutionSystem(Pitch);
        FootballerState keeperState = Keeper(new Vector3(-50f, 0f, 0f));
        BallState ball = ShotFrom(new Vector3(-30f, 0.11f, 0f), Vector3.Zero);

        var diveCmd = new FootballerCommand(
            new Vector2(0f, 1f), new Vector2(1f, 0f), true, false, false, false,
            RequestKeeperDive: true,
            KeeperDiveDirection: new Vector3(0f, 1.2f, 2.2f),
            KickIntentType.None, Vector3.UnitX, 0f, 0f);
        keeperState.LastCommand = diveCmd;

        // First tick launches the dive.
        execution.UpdateLocomotionOnly([keeperState], ball, SimConstants.FixedDeltaTime);
        Assert.True(keeperState.IsDiving);

        // Step through the 0.55 s dive duration (33 ticks at 60 Hz) while RequestKeeperDive stays true.
        for (int i = 0; i < 34; i++)
            execution.UpdateLocomotionOnly([keeperState], ball, SimConstants.FixedDeltaTime);

        // Dive must have ended and entered recovery cooldown — NOT immediately relaunched.
        Assert.False(keeperState.IsDiving, "completed dive chained directly into a second dive without getting up");
        Assert.True(keeperState.DribbleTouchTimer > 0f, "post-dive recovery cooldown was not applied");

        // During recovery (~0.35 s = 21 ticks), a continued RequestKeeperDive stays blocked until cooldown expires.
        for (int i = 0; i < 10; i++)
            execution.UpdateLocomotionOnly([keeperState], ball, SimConstants.FixedDeltaTime);
        Assert.False(keeperState.IsDiving, "second dive launched during get-up recovery cooldown");
    }

    /// <summary>
    /// The dive the keeper prices is the dive he asks for. The controller used to cap the lateral offset at
    /// 2.6 m, a second and tighter reach than <see cref="GoalkeeperDecisionModel.DiveReachMeters"/>; a shot
    /// 3 m to the keeper's side was reported as saveable while the command carried no dive request.
    /// </summary>
    [Fact]
    public void AReachableShotBeyondTheOldTwoPointSixMetreCap_IsStillDivedFor()
    {
        var controller = new GoalkeeperController(Pitch);
        // A straight 20 m/s shot along the goal line, crossing in 0.525 s. The keeper is 3 m to its side;
        // the dive reach at the interception is about 3.5 m, so the model says saveable.
        FootballerState keeperState = Keeper(new Vector3(-50.5f, 0f, 3.0f));
        BallState ball = ShotFrom(new Vector3(-42f, 0.11f, 0f), new Vector3(-20f, 0f, 0f));

        FootballerCommand command = controller.Decide(
            Observe(keeperState, ball, possession: TeamId.Away), dt: 1f / 60f);

        Assert.True(controller.LastShot.CanSave,
            $"the fixture needs a saveable shot: {controller.LastShot.Describe()}");
        Assert.True(MathF.Abs(controller.LastShot.InterceptPoint.Z - keeperState.Position.Z) > 2.6f,
            "the fixture needs an interception beyond the old 2.6 m command cap");
        Assert.True(command.RequestKeeperDive,
            "the keeper priced a save but the command did not request the dive");
        Assert.StartsWith("GK:DiveSave", controller.GetDebugSummary());
    }

    /// <summary>
    /// The other side of the rule: a shot that is on target but aimed at the far corner is not dived for. The old
    /// gate dived whenever the ball was heading at the goal, whether or not the body could get there — a late dive
    /// is a goal with an empty net behind it.
    /// </summary>
    [Fact]
    public void AShotBeyondReach_IsNotDivedFor()
    {
        var controller = new GoalkeeperController(Pitch);
        // Standing at one post, with the shot going in at the other: about 6.5 m across, in six tenths of a second.
        FootballerState keeperState = Keeper(new Vector3(-50f, 0f, 3.4f));
        BallState ball = ShotFrom(new Vector3(-41f, 0.11f, -2.5f), new Vector3(-18f, 0f, -1f));

        FootballerCommand command = controller.Decide(
            Observe(keeperState, ball, possession: TeamId.Away), dt: 1f / 60f);

        Assert.True(controller.LastShot.IsOnTarget, "the fixture is meant to be a shot on target");
        Assert.False(controller.LastShot.CanIntercept,
            $"a shot with a {controller.LastShot.ClosestApproachMeters:F1} m nearest approach was declared " +
            "interceptable");
        Assert.False(command.RequestKeeperDive, "the keeper dived for a shot it could not reach");
        Assert.StartsWith("GK:AngleBisect", controller.GetDebugSummary());
    }

    /// <summary>
    /// A6.6: reach is not permission. The same shot, the same keeper, the keeper's distance from his goal
    /// the only difference: standing inside his area the body can reach the ball's path and the hands may
    /// use it, so he dives; standing just outside the area the body can still reach it, but handling it
    /// would be an offence, so he must not.
    /// </summary>
    [Fact]
    public void AShotReachableOnlyOutsideTheArea_IsNotDivedFor()
    {
        // A 30 m/s shot from 19.5 m out crosses the goal line inside the 0.9 s horizon. The area line is
        // 16.5 m from the goal, so -36.6 m is inside it and -34.2 m is 2 m outside: the ball passes each
        // keeper at a sample the body can reach, and only the legality of the handling differs.
        var controller = new GoalkeeperController(Pitch);
        BallState shot = ShotFrom(new Vector3(-33f, 0.11f, 0.6f), new Vector3(-30f, 0f, 0f));

        FootballerState insideKeeper = Keeper(new Vector3(-36.6f, 0f, 1.8f));
        FootballerCommand inside = controller.Decide(
            Observe(insideKeeper, shot, TeamId.Away), dt: 1f / 60f);

        Assert.True(controller.LastShot.IsOnTarget, controller.LastShot.Describe());
        Assert.True(controller.LastShot.CanIntercept, controller.LastShot.Describe());
        Assert.Equal(GoalkeeperHandlingReason.Allowed, controller.LastShot.HandlingBlocked);
        Assert.True(inside.RequestKeeperDive, "the keeper did not dive for a shot he may handle");

        FootballerState outsideKeeper = Keeper(new Vector3(-34.2f, 0f, 1.8f));
        FootballerCommand outside = controller.Decide(
            Observe(outsideKeeper, shot, TeamId.Away), dt: 1f / 60f);

        Assert.True(controller.LastShot.IsOnTarget, controller.LastShot.Describe());
        Assert.True(controller.LastShot.CanIntercept,
            $"the fixture needs a physically reachable ball: {controller.LastShot.Describe()}");
        Assert.Equal(GoalkeeperHandlingReason.OutsideOwnPenaltyArea, controller.LastShot.HandlingBlocked);
        Assert.False(controller.LastShot.CanSave, "a shot outside the area was declared saveable");
        Assert.False(outside.RequestKeeperDive, "the keeper dived for a ball he may not handle");
        Assert.DoesNotContain("DiveSave", controller.GetDebugSummary());
    }

    /// <summary>
    /// A6.6: the handling gate is the same one the execution layer applies. A ball at 1.8 m is above the keeper's
    /// feet and inside his hands — an opponent's ball he plays, a team-mate's deliberate kick he must leave alone
    /// (his feet cannot reach it), which is exactly the "played with the feet" rule.
    ///
    /// A6.5b restated the first half: with the claim in place, "plays it" now means he goes and gathers it, so
    /// the observable is the claim's answer rather than a kick. The second half is unchanged — the same ball,
    /// the same height, and the hands are barred — and the claim must decline for the law's reason, not merely
    /// fail to execute.
    /// </summary>
    [Fact]
    public void ABackPassAtHandlingHeight_IsNotGathered()
    {
        var controller = new GoalkeeperController(Pitch);
        FootballerState keeperState = Keeper(new Vector3(-51.9f, 0f, 0f));
        BallState ball = ShotFrom(new Vector3(-51.3f, 1.8f, 0f), Vector3.Zero);

        FootballerCommand opponentsBall = controller.Decide(
            Observe(keeperState, ball, TeamId.Away), dt: 1f / 60f);
        Assert.True(controller.LastHandling.MayUseHands, controller.LastHandling.Describe());
        Assert.True(controller.LastClaim.ShouldAttack,
            $"the keeper declined his own ball: {controller.LastClaim.Describe()}");
        Assert.Equal(GoalkeeperClaimMode.Gather, controller.LastClaim.Mode);
        Assert.Equal(KickIntentType.None, opponentsBall.KickType);

        var backPass = new BallLastPlay(BallContactKind.Kick, KickIntentType.GroundPass, MateId, TeamId.Home);
        FootballerCommand matesBall = controller.Decide(
            Observe(keeperState, ball, TeamId.Home, lastPlay: backPass), dt: 1f / 60f);

        Assert.False(controller.LastHandling.MayUseHands);
        Assert.Equal(GoalkeeperHandlingReason.TeamMateDeliberateKick, controller.LastHandling.Reason);
        Assert.Equal(GoalkeeperClaimReason.HandsBarred, controller.LastClaim.Reason);
        Assert.False(controller.LastClaim.ShouldAttack, controller.LastClaim.Describe());
        Assert.Equal(KickIntentType.None, matesBall.KickType);
    }

    /// <summary>
    /// Nothing carries over between decisions: a shot evaluated last tick must not still be "on target" after
    /// the ball has become a slow loose ball somewhere else.
    /// </summary>
    [Fact]
    public void TheDecisionsDoNotCarryOverBetweenTicks()
    {
        var controller = new GoalkeeperController(Pitch);
        FootballerState keeperState = Keeper(new Vector3(-50f, 0f, 0f));

        controller.Decide(Observe(keeperState,
            ShotFrom(new Vector3(-40f, 0.11f, -2f), new Vector3(-20f, 0f, 2f)), TeamId.Away), 1f / 60f);
        Assert.True(controller.LastShot.IsOnTarget);

        BallState settled = ShotFrom(new Vector3(-20f, 0.11f, 6f), Vector3.Zero);
        controller.Decide(Observe(keeperState, settled, TeamId.Home), 1f / 60f);

        Assert.False(controller.LastShot.IsOnTarget, "last tick's shot is still reported as this tick's");
        Assert.False(controller.LastSweep.ShouldGo, "last tick's sweep is still reported as this tick's");
    }

    // ---------------------------------------------------------------------------------------------
    // Fixtures.
    // ---------------------------------------------------------------------------------------------

    /// <summary>The same ball every sweep fixture shares: rolling into the box from the corner of the area.</summary>
    private static BallState RollingInward(Vector3? position = null) => ShotFrom(
        position ?? new Vector3(-38f, 0.11f, 3f),
        new Vector3(-6f, 0f, -0.3f));

    private static BallState ShotFrom(Vector3 position, Vector3 velocity) => new()
    {
        Position = position,
        PreviousPosition = position,
        Velocity = velocity
    };

    /// <summary>A ball that is not going anywhere: for the fixtures about where it <i>is</i>.</summary>
    private static BallState Stationary(Vector3 position) => ShotFrom(position, Vector3.Zero);

    private static FootballerState Keeper(Vector3 position) => new()
    {
        Id = KeeperId,
        Team = TeamId.Home,
        ShirtNumber = 1,
        Role = TacticalRole.Goalkeeper,
        Attributes = new PlayerAttributes(),
        Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Goalkeeper),
        Position = position,
        Velocity = Vector3.Zero,
        FacingXZ = new Vector2(1f, 0f)
    };

    /// <summary>One keeper's observation of the ball and of one believed striker.</summary>
    private static FootballerObservation Observe(
        FootballerState keeper,
        BallState ball,
        TeamId possession,
        Vector2? strikerXZ = null,
        BallLastPlay? lastPlay = null,
        BallControlState? controlState = null,
        int? controllingPlayerId = null)
    {
        var visible = new List<PerceivedEntity>
        {
            new(StrikerId, TeamId.Away, TacticalRole.Striker,
                new Vector3(strikerXZ?.X ?? -20f, 0f, strikerXZ?.Y ?? 3f),
                Vector3.Zero, 1f)
        };

        return new FootballerObservation
        {
            SelfId = keeper.Id,
            SelfTeam = keeper.Team,
            SelfRole = keeper.Role,
            SelfPosition = keeper.Position,
            SelfVelocity = keeper.Velocity,
            SelfFacingXZ = keeper.FacingXZ,
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 0f,
            IsSetPieceTaker = false,
            PerceivedBallPosition = ball.Position,
            PerceivedBallVelocity = ball.Velocity,
            PossessingTeam = possession,
            BallLastTouchedByPlayerId = lastPlay?.PlayerId ?? (possession == TeamId.Home ? keeper.Id : StrikerId),
            BallLastTouchedByTeam = lastPlay?.Team ?? possession,
            BallLastPlay = lastPlay ?? BallLastPlay.None,
            BallControlState = controlState ?? (possession == TeamId.Home
                ? BallControlState.Controlled
                : BallControlState.Loose),
            BallControllingPlayerId = controllingPlayerId ?? (possession == TeamId.Home ? keeper.Id : null),
            TacticalAnchorPosition = keeper.Position,
            TacticalJob = Tactics.TacticalJob.Shape,
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 30f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            Tick = 900,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = keeper.Tendencies,
            SelfAttributes = keeper.Attributes
        };
    }

    /// <summary>Runs the sweep model on a fresh trajectory for these positions.</summary>
    private static GoalkeeperRace EvaluateSweep(
        BallState ball,
        Vector2 strikerXZ,
        Vector2? keeperXZ = null,
        TeamId possessingTeam = TeamId.Away)
    {
        var keeper = new GoalkeeperController(Pitch);
        keeper.Decide(
            Observe(Keeper(new Vector3(keeperXZ?.X ?? -49f, 0f, keeperXZ?.Y ?? 0f)), ball, possessingTeam, strikerXZ),
            1f / 60f);

        return keeper.LastSweep;
    }

    /// <summary>
    /// Runs the sweep model directly, bypassing the controller's own early exits, so the model's guards are the
    /// thing under test.
    /// </summary>
    private static GoalkeeperRace ModelSweep(
        BallState ball,
        Vector2? keeperXZ = null,
        TeamId possessingTeam = TeamId.Away,
        bool buildTrajectory = true)
    {
        FootballerObservation observation = Observe(
            Keeper(new Vector3(keeperXZ?.X ?? -49f, 0f, keeperXZ?.Y ?? 0f)),
            ball,
            possessingTeam,
            strikerXZ: new Vector2(-20f, 3f));

        var trajectory = new BallTrajectoryEstimate(pitch: Pitch);
        if (buildTrajectory)
        {
            trajectory.TryBuild(ball, GoalkeeperDecisionModel.TrajectoryHorizonSeconds);
        }

        return GoalkeeperDecisionModel.EvaluateSweep(observation, trajectory, Pitch);
    }
}
