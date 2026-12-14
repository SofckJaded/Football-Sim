using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Xunit;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using FootballSim.Tactics;

namespace FootballSim.Tests;

public sealed partial class AuditRegressionTests
{
    // ---------------------------------------------------------------------
    // Batch 12 — F16 (shot aim from the current aim source, one charge at a time)
    // ---------------------------------------------------------------------

    private static (HumanInputController Human, FootballerState Self, BallState Ball, FootballerObservation Obs)
        ShootingScenario(FootballerState? goalkeeper = null)
    {
        var human = new HumanInputController(9);
        var self = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(40f, 0f, 0f));
        var ball = new BallState
        {
            Position = new Vector3(40.4f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 9
        };

        var players = goalkeeper is null ? new[] { self } : new[] { self, goalkeeper };
        return (human, self, ball, Observe(self, players, ball));
    }

    /// <summary>
    /// The right stick is no longer an aim input: aim follows the movement direction, and a shot
    /// follows that direction into the goal.
    /// </summary>
    [Theory]
    [InlineData(-1f)]
    [InlineData(1f)]
    public void F16_ShotAim_FollowsTheMovementDirection(float aimZ)
    {
        var (human, _, _, observation) = ShootingScenario();
        human.MoveStickXZ = new Vector2(1f, aimZ);

        human.ReleaseChargedKick(KickIntentType.Shot, 0.8f);
        var command = human.Decide(observation, Dt);

        Assert.Equal(KickIntentType.Shot, command.KickType);
        Assert.True(command.KickAimDirectionXZ.X > 0f);
        Assert.Equal(MathF.Sign(aimZ), MathF.Sign(command.KickAimDirectionXZ.Z));
    }

    /// <summary>
    /// A cursor aim point is a real aim source, even when the movement stick says something else
    /// (only when no gamepad is connected, which the Godot reader enforces).
    /// </summary>
    [Theory]
    [InlineData(-3f)]
    [InlineData(3f)]
    public void F16_ShotAim_UsesTheMouseAimPoint(float aimPointZ)
    {
        var (human, _, _, observation) = ShootingScenario();
        human.AimPointXZ = new Vector2(52f, aimPointZ);
        human.MoveStickXZ = new Vector2(-1f, 0f); // deliberately the opposite hint

        human.ReleaseChargedKick(KickIntentType.Shot, 0.8f);
        var command = human.Decide(observation, Dt);

        Assert.Equal(KickIntentType.Shot, command.KickType);
        Assert.Equal(MathF.Sign(aimPointZ), MathF.Sign(command.KickAimDirectionXZ.Z));
    }

    /// <summary>
    /// An aim point wide of the goal is clamped just inside the posts instead of missing the target.
    /// </summary>
    [Fact]
    public void F16_ShotAim_IsClampedInsideThePosts()
    {
        var (human, self, _, observation) = ShootingScenario();
        human.AimPointXZ = new Vector2(52f, 30f);
        human.MoveStickXZ = Vector2.Zero;

        human.ReleaseChargedKick(KickIntentType.Shot, 0.8f);
        var command = human.Decide(observation, Dt);

        Vector2 aim = new(command.KickAimDirectionXZ.X, command.KickAimDirectionXZ.Z);
        Assert.True(aim.X > 0.1f, "Shot did not head toward the goal");
        float t = (52.15f - self.Position.X) / aim.X;
        float zAtGoalLine = self.Position.Z + aim.Y * t;
        Assert.InRange(zAtGoalLine, -3.35f, 3.35f);
    }

    /// <summary>
    /// With no directional input at all, assistance may still pick the corner away from the keeper.
    /// </summary>
    [Fact]
    public void F16_ShotAim_WithoutInput_AimsAwayFromTheKeeper()
    {
        var keeper = Player(12, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(52f, 0f, 2.5f));
        var (human, _, _, observation) = ShootingScenario(keeper);
        human.MoveStickXZ = Vector2.Zero;
        human.AimPointXZ = null;

        human.ReleaseChargedKick(KickIntentType.Shot, 0.8f);
        var command = human.Decide(observation, Dt);

        Assert.True(command.KickAimDirectionXZ.Z < 0f,
            $"Aim was {command.KickAimDirectionXZ} — expected the corner away from the keeper");
    }

    /// <summary>
    /// A cursor aim point selects the pass target even while the player runs another way (mouse
    /// users only; a gamepad player aims with the movement stick).
    /// </summary>
    [Fact]
    public void F16_AssistedPass_UsesTheCursorAimWhileMovementPointsElsewhere()
    {
        var human = new HumanInputController(9);
        var self = Player(9, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero);
        var mateUp = Player(10, TeamId.Home, TacticalRole.Striker, new Vector3(0f, 0f, -12f));
        var mateDown = Player(11, TeamId.Home, TacticalRole.Striker, new Vector3(0f, 0f, 12f));
        var ball = new BallState
        {
            Position = new Vector3(0.4f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 9
        };
        var observation = Observe(self, new[] { self, mateUp, mateDown }, ball);

        human.MoveStickXZ = new Vector2(1f, 0f);        // running forward
        human.AimPointXZ = new Vector2(0f, -14f);       // cursor on the up-field team-mate
        human.ReleaseChargedKick(KickIntentType.GroundPass, 0.5f);
        var command = human.Decide(observation, Dt);

        Assert.Equal(KickIntentType.GroundPass, command.KickType);
        Assert.Equal(10, command.IntendedReceiverId);
    }

    // ---- FIFA-style shooting model: power/height, finesse, chip, trivela, foot strike ----

    private static (
        float CrossingY,
        float CrossingZ,
        float MaxOffLine,
        float MaxY,
        string Diagnostic) ExecuteShot(
        float power,
        KickIntentType type,
        float cornerZ,
        float startX = 36f,
        Footedness foot = Footedness.Right)
    {
        var pitch = new PitchDimensions();
        var shooter = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(startX, 0f, 0f));
        var attributes = new PlayerAttributes { PreferredFoot = foot };
        var shooterWithFoot = new FootballerState
        {
            Id = shooter.Id,
            Team = shooter.Team,
            ShirtNumber = shooter.ShirtNumber,
            Role = shooter.Role,
            Attributes = attributes,
            Tendencies = shooter.Tendencies,
            Position = shooter.Position,
            FacingXZ = new Vector2(1f, 0f)
        };
        shooter = shooterWithFoot;

        var ball = new BallState
        {
            Position = new Vector3(startX + 0.4f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 9
        };

        Vector2 aim = SimMath.SafeNormalize(
            new Vector2(pitch.HalfLength, cornerZ) - new Vector2(startX, 0f),
            new Vector2(1f, 0f));
        float curve = 0f;
        if (type is KickIntentType.CurledShot or KickIntentType.TrivelaShot)
        {
            float side = aim.X * aim.Y;
            curve = MathF.Abs(side) > 0.005f ? MathF.Sign(side) : 1f;
        }

        shooter.LastCommand = new FootballerCommand(
            aim, aim, false, false, false, false, false, Vector3.Zero,
            type, new Vector3(aim.X, 0f, aim.Y), power, curve);

        new FootballerExecutionSystem(pitch).UpdateLocomotionAndContacts(
            new[] { shooter }, ball, new SeededRandom(1), Dt);

        var solver = new BallPhysicsSolver();
        float crossingY = float.NaN;
        float crossingZ = float.NaN;
        float maxOffLine = 0f;
        float maxY = 0f;
        Vector2 origin = new(startX, 0f);

        for (int i = 1; i <= 240; i++)
        {
            solver.Step(ball, Dt);
            Vector2 ballXZ = new(ball.Position.X, ball.Position.Z);
            float along = Vector2.Dot(ballXZ - origin, aim);
            Vector2 onLine = origin + aim * MathF.Max(0f, along);
            maxOffLine = MathF.Max(maxOffLine, Vector2.Distance(ballXZ, onLine));
            maxY = MathF.Max(maxY, ball.Position.Y);

            if (ball.Position.X < pitch.HalfLength) continue;
            crossingY = ball.Position.Y;
            crossingZ = ball.Position.Z;
            break;
        }

        return (crossingY, crossingZ, maxOffLine, maxY, shooter.LastExecutionDiagnostic);
    }

    /// <summary>
    /// FIFA-style power curve: a light tap stays down, ~85 % is the sweet spot under the bar, and a
    /// full-power shot clears the bar instead of always scoring.
    /// </summary>
    [Fact]
    public void F16_ShotPower_HasASweetSpotAndFliesOverAtFullPower()
    {
        var low = ExecuteShot(0.30f, KickIntentType.Shot, 0f);
        var sweet = ExecuteShot(0.85f, KickIntentType.Shot, 0f);
        var full = ExecuteShot(1.00f, KickIntentType.Shot, 0f);

        Assert.True(low.CrossingY < 1.0f, $"A tap rose to {low.CrossingY:F2} m");
        Assert.InRange(sweet.CrossingY, 1.6f, 2.44f);
        Assert.True(full.CrossingY > 2.44f,
            $"A 100 % shot crossed at {full.CrossingY:F2} m — it must clear the crossbar");
    }

    /// <summary>
    /// The finesse shot must visibly bend: aiming at the far corner, the ball curves back toward the
    /// goal and still crosses inside the posts under the bar.
    /// </summary>
    [Fact]
    public void F16_FinesseShot_CurvesInwardAndStaysOnTarget()
    {
        var finesse = ExecuteShot(0.85f, KickIntentType.CurledShot, 3.2f);

        Assert.True(finesse.MaxOffLine > 0.8f,
            $"Finesse only deviated {finesse.MaxOffLine:F2} m from its initial line");
        Assert.True(finesse.CrossingZ < 3.2f, "Finesse did not bend back toward the goal");
        Assert.InRange(finesse.CrossingZ, -3.66f, 3.66f);
        Assert.InRange(finesse.CrossingY, 0.4f, 2.44f);
    }

    /// <summary>
    /// A chip is a lofted shot: it rises over the keeper and drops under the bar at the goal line.
    /// </summary>
    [Fact]
    public void F16_ChipShot_IsLoftedAndDropsUnderTheBar()
    {
        var chip = ExecuteShot(0.85f, KickIntentType.ChipShot, 0f);

        Assert.True(chip.MaxY > 2.0f, $"Chip only reached {chip.MaxY:F2} m");
        Assert.InRange(chip.CrossingY, 0.2f, 2.44f);
        Assert.InRange(chip.CrossingZ, -3.66f, 3.66f);
    }

    /// <summary>
    /// FIFA Classic shot modifiers resolve in priority order: chip (LB/Q/V) &gt; finesse (RB/Z) &gt;
    /// trivela (LT/Ctrl) &gt; plain shot.
    /// </summary>
    [Fact]
    public void F16_ShotModifiers_ResolveChipFinesseAndTrivela()
    {
        KickIntentType Resolve(bool triggerOrChip, bool finesse, bool shield)
        {
            var (human, _, _, observation) = ShootingScenario();
            human.TriggerModifierHeld = triggerOrChip;
            human.FinesseModifierHeld = finesse;
            human.ShieldHeld = shield;
            human.ReleaseChargedKick(KickIntentType.Shot, 0.6f);
            return human.Decide(observation, Dt).KickType;
        }

        Assert.Equal(KickIntentType.ChipShot, Resolve(triggerOrChip: true, finesse: true, shield: true));
        Assert.Equal(KickIntentType.CurledShot, Resolve(triggerOrChip: false, finesse: true, shield: true));
        Assert.Equal(KickIntentType.TrivelaShot, Resolve(triggerOrChip: false, finesse: false, shield: true));
        Assert.Equal(KickIntentType.Shot, Resolve(triggerOrChip: false, finesse: false, shield: false));
    }

    /// <summary>
    /// Shooting across the body to the weak-foot side is an outside-foot/weak-foot contact and is
    /// flagged as less accurate; the strong-foot side is a clean strike.
    /// </summary>
    [Fact]
    public void F16_FootStrike_SideOfTheBodyDecidesTheContact()
    {
        var strong = ExecuteShot(0.85f, KickIntentType.Shot, 12f);
        var across = ExecuteShot(0.85f, KickIntentType.Shot, -12f);

        Assert.Contains("StrongFoot", strong.Diagnostic);
        Assert.Contains("OffFoot", across.Diagnostic);

        // The same geometry mirrored for a left-footed player.
        var leftStrong = ExecuteShot(0.85f, KickIntentType.Shot, -12f, foot: Footedness.Left);
        var leftAcross = ExecuteShot(0.85f, KickIntentType.Shot, 12f, foot: Footedness.Left);
        Assert.Contains("StrongFoot", leftStrong.Diagnostic);
        Assert.Contains("OffFoot", leftAcross.Diagnostic);
    }

    /// <summary>
    /// Audit F16: four kick buttons shared one charge. Pressing a second one reset the intent and the
    /// timer every frame; releasing either fired with the other's charge.
    /// </summary>
    [Fact]
    public void F16_SecondKickButton_DoesNotStealTheCharge()
    {
        var human = new HumanInputController(9);

        human.UpdateButtonCharge(KickIntentType.GroundPass, 0.20f);
        float charged = human.ChargedPower01;
        Assert.Equal(KickIntentType.GroundPass, human.ChargingIntent);

        human.UpdateButtonCharge(KickIntentType.Shot, 0.20f);

        Assert.Equal(KickIntentType.GroundPass, human.ChargingIntent);
        Assert.Equal(charged, human.ChargedPower01, 3);

        human.UpdateButtonCharge(KickIntentType.GroundPass, 0.20f);
        Assert.True(human.ChargedPower01 > charged, "The active charge stopped growing");

        // Releasing the other button must not fire.
        human.ReleaseActiveCharge(KickIntentType.Shot, 0.9f);
        Assert.Equal(KickIntentType.GroundPass, human.ChargingIntent);

        human.ReleaseActiveCharge(KickIntentType.GroundPass, 0.9f);
        Assert.Equal(KickIntentType.None, human.ChargingIntent);
    }

    /// <summary>
    /// Audit F04: the controller must actually play the assigned job — offering the job's own movement
    /// options, not just the formation anchor.
    ///
    /// Restated in A5.1: a receiving duty's options are its run paths
    /// (<see cref="RunCandidateGenerator"/>), so "the job is played" now means the duty's kinds are on
    /// the table and the feet follow the target the chosen path published. For an outlet the played
    /// expression is measurable: the meeting region has to be nearer the ball than the player is, which
    /// is what "offer a short outlet" means and which the old anchor alignment could not check.
    /// </summary>
    [Fact]
    public void F04_ControllerOffersTheAssignedJobTargetAndAnAlternative()
    {
        var pitch = new PitchDimensions();
        var (players, ball) = JobScenario();
        var self = players.Single(p => p.Id == 10);
        var job = new TeamJobAssignment(
            TacticalJob.NearOutlet, new Vector3(-5f, 0f, 3f), null, "Offer a short outlet");

        FootballerObservation observation = Observe(self, players, ball, HomePossession(),
            isDesignatedBallResponder: false, job: job);

        var ai = new TacticalUtilityAiController(pitch);
        for (int i = 0; i < 12; i++) ai.Decide(observation, Dt);

        // The duty is played: its run paths are offered, and there is more than one of them (the audit's
        // complaint was a single support/hold action with no situational alternative).
        UtilityCandidate run = ai.LastCandidates.First(c => c.Key.Kind == CandidateKind.Run);
        int runOptions = ai.LastCandidates.Count(c => c.Key.Kind == CandidateKind.Run);
        Assert.True(runOptions >= 2,
            $"the outlet offered {runOptions} run path(s); a checking run and a recycle support both exist here");

        // The published target is the job's own intent, and the feet follow it.
        Assert.NotNull(run.TargetXZ);
        Vector3 target = run.TargetXZ!.Value;
        Vector2 selfXZ = new(self.Position.X, self.Position.Z);
        Vector2 targetXZ = new(target.X, target.Z);
        Vector2 ballXZ = new(ball.Position.X, ball.Position.Z);

        float targetToBall = Vector2.Distance(targetXZ, ballXZ);
        float playerToBall = Vector2.Distance(selfXZ, ballXZ);
        Assert.True(targetToBall < playerToBall - 1f,
            $"the run target is {targetToBall:F1} m from the ball and the player is {playerToBall:F1} m: " +
            "an outlet has to shorten the pass");

        Vector2 toTarget = targetXZ - selfXZ;
        float alignment = Vector2.Dot(
            Vector2.Normalize(run.Command.DesiredMoveDirectionXZ),
            Vector2.Normalize(toTarget));
        Assert.True(alignment > 0.9f, $"job movement points {alignment:F2} away from the job target");
    }

    // =============================================================================================
    // F17 — statistics and input buffers follow authoritative execution, not proposed commands
    // =============================================================================================

    /// <summary>A 5-a-side match with a locked human striker (#5), 10 minutes per half.</summary>
    private static MatchSimulationEngine HumanMatch(ulong seed = 424242UL)
    {
        return new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = seed,
            PlayersPerTeam = 5,
            HalfDurationSeconds = 600f,
            DesignatedHumanPlayerId = 5
        });
    }

    /// <summary>Parks every player except <paramref name="keep"/> well away from the contested ball.</summary>
    private static void ParkEveryoneExcept(MatchSimulationEngine sim, params int[] keep)
    {
        // Transition out of the initial kickoff dead-ball state into open play so open-play contact
        // fixtures are not blocked by the SP2 dead-ball kickoff lock.
        sim.Rules.StartScenario(0f, MatchPeriod.FirstHalf, 0, 0, "OpenPlayFixture");

        int slot = 0;
        foreach (var p in sim.Players)
        {
            if (keep.Contains(p.Id)) continue;
            p.Position = new Vector3(slot % 2 == 0 ? -44f : 44f, 0f, -30f + slot * 1.1f);
            p.Velocity = Vector3.Zero;
            slot++;
        }
    }

    private static IFootballerController IdleController(MatchSimulationEngine sim) =>
        new RecordedCommandController(ControllerSourceType.Scripted, new Dictionary<int, FootballerCommand>(),
            () => sim.CurrentTick);

    /// <summary>One live execution tick for a player with an explicit kick command, on a still ball.</summary>
    private static FootballerExecutionSystem ExecuteKickCommand(
        FootballerState player,
        BallState ball,
        KickIntentType intent,
        float distance = 0.3f,
        int? intendedReceiverId = null,
        int tick = 1)
    {
        player.Position = new Vector3(0f, 0f, 0f);
        player.FacingXZ = new Vector2(1f, 0f);
        // Each call is an independent attempt from a player free to play the ball.
        player.KickRecoveryTimer = 0f;
        player.TackleRecoveryTimer = 0f;
        player.DribbleTouchTimer = 0f;
        ball.Position = new Vector3(distance, 0.11f, 0f);
        ball.Velocity = Vector3.Zero;
        ball.LastTouchedByTeam = player.Team;
        ball.LastTouchedByPlayerId = player.Id;

        Vector2 aim = new(1f, 0f);
        player.LastCommand = new FootballerCommand(
            aim, aim, false, false, false, false, false, Vector3.Zero,
            intent, new Vector3(aim.X, 0f, aim.Y), 0.6f, 0f)
        {
            IntendedReceiverId = intendedReceiverId
        };

        var execution = new FootballerExecutionSystem(new PitchDimensions());
        execution.UpdateLocomotionAndContacts(new[] { player }, ball, new SeededRandom(7), Dt, tick: tick);
        return execution;
    }

    /// <summary>
    /// Audit F17: the pass count used a hand-written intent list that omitted ThroughPass and
    /// LobbedThroughPass entirely. Every pass type must be one attempt, every shot one shot, and a
    /// header/clearance neither.
    /// </summary>
    [Fact]
    public void F17_AllPassTypesAndShots_AreCountedExactlyOnce()
    {
        var analytics = new MatchAnalyticsSummary();
        var stats = new MatchStatisticsTracker(analytics);
        int tick = 0;

        foreach (KickIntentType passType in new[]
                 {
                     KickIntentType.GroundPass, KickIntentType.LoftedPass, KickIntentType.ThroughPass,
                     KickIntentType.LobbedThroughPass, KickIntentType.DrivenPass, KickIntentType.Cross
                 })
        {
            var passer = Player(9, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero);
            var execution = ExecuteKickCommand(passer, new BallState(), passType, tick: ++tick);

            Assert.True(execution.ContactEvents.Count == 1,
                $"{passType} produced {execution.ContactEvents.Count} contacts");
            Assert.Equal(BallContactKind.Kick, execution.ContactEvents[0].Kind);
            Assert.Equal(passType, execution.ContactEvents[0].Intent);

            stats.ApplyContacts(execution.ContactEvents, tick);
        }

        Assert.Equal(6, analytics.HomePassesAttempted);
        Assert.Equal(0, analytics.HomeShots);

        foreach (KickIntentType shotType in new[]
                 {
                     KickIntentType.Shot, KickIntentType.CurledShot, KickIntentType.ChipShot,
                     KickIntentType.TrivelaShot
                 })
        {
            var shooter = Player(10, TeamId.Home, TacticalRole.Striker, Vector3.Zero);
            var execution = ExecuteKickCommand(shooter, new BallState(), shotType, tick: ++tick);
            stats.ApplyContacts(execution.ContactEvents, tick);
        }

        Assert.Equal(4, analytics.HomeShots);
        Assert.Equal(6, analytics.HomePassesAttempted);

        foreach (KickIntentType other in new[] { KickIntentType.Header, KickIntentType.Clearance })
        {
            var player = Player(11, TeamId.Home, TacticalRole.CenterBack, Vector3.Zero);
            var execution = ExecuteKickCommand(player, new BallState(), other, tick: ++tick);
            stats.ApplyContacts(execution.ContactEvents, tick);
        }

        Assert.Equal(6, analytics.HomePassesAttempted);
        Assert.Equal(4, analytics.HomeShots);
    }

    /// <summary>
    /// Audit F17: an attempt exists only when execution played the ball. A kick from outside the
    /// physical reach is refused, publishes no contact, and must not be counted.
    /// </summary>
    [Fact]
    public void F17_RefusedContact_IsNotCountedAsAnAttempt()
    {
        var analytics = new MatchAnalyticsSummary();
        var stats = new MatchStatisticsTracker(analytics);

        var passer = Player(9, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero);
        var execution = ExecuteKickCommand(passer, new BallState(), KickIntentType.GroundPass, distance: 2.0f);

        Assert.Empty(execution.ContactEvents);
        BallContactAttempt attempt = Assert.Single(execution.ContactAttempts);
        Assert.False(attempt.Executed);
        Assert.Equal(ContactRejectionReason.OutOfReach, attempt.Reason);
        Assert.Equal(KickIntentType.GroundPass, attempt.Intent);

        stats.ApplyContacts(execution.ContactEvents, 1);
        Assert.Equal(0, analytics.HomePassesAttempted);
        Assert.Equal(0, analytics.HomeShots);
    }

    /// <summary>
    /// Audit F17: the human press used its own 1.125 m strike range while execution accepted 0.825 m
    /// for an opponent's loose ball — so a press could be recorded as an attempt in a place where
    /// the ball could provably not be played. The controller now uses the execution reach.
    /// </summary>
    [Fact]
    public void F17_OutOfReachPress_IsNotAttempted_ThenFiresInsideTheRealReach()
    {
        var sim = HumanMatch();
        var human = sim.LockedHumanController!;
        var humanPlayer = sim.Players.Single(p => p.Id == 5);
        ParkEveryoneExcept(sim, 5);

        humanPlayer.Position = new Vector3(0f, 0f, 0f);
        sim.Ball.Position = new Vector3(1.0f, 0.11f, 0f);
        sim.Ball.PreviousPosition = sim.Ball.Position;
        sim.Ball.Velocity = Vector3.Zero;
        // An opponent played it last, so the reaching tolerance is the 1.10x base reach (0.825 m).
        sim.Ball.LastTouchedByTeam = TeamId.Away;
        sim.Ball.LastTouchedByPlayerId = 10;

        human.ReleaseChargedKick(KickIntentType.GroundPass, 0.5f);
        sim.StepTick();

        Assert.Equal(KickIntentType.None, humanPlayer.LastCommand.KickType);
        Assert.Empty(sim.LastContactAttempts);
        Assert.Equal(0, sim.Analytics.HomePassesAttempted);
        Assert.True(human.HasBufferedKickRequest, "The press should stay queued while the ball is unreachable");

        // Move the ball inside the real reach: the queued press now executes and is counted once.
        sim.Ball.Position = new Vector3(0.7f, 0.11f, 0f);
        sim.Ball.PreviousPosition = sim.Ball.Position;
        sim.Ball.Velocity = Vector3.Zero;
        sim.StepTick();

        Assert.Equal(KickIntentType.GroundPass, humanPlayer.LastCommand.KickType);
        Assert.Equal(1, sim.Analytics.HomePassesAttempted);
        BallContactAttempt executed = Assert.Single(sim.LastContactAttempts);
        Assert.True(executed.Executed);
        Assert.False(human.HasBufferedKickRequest, "The press must be consumed by the accepted kick");
    }

    /// <summary>
    /// Audit F17: a kick consumed by the controller could be lost to the tick's single-contact
    /// arbitration with no trace. It must not count as an attempt, and the queued press must be
    /// retried on the next tick.
    /// </summary>
    [Fact]
    public void F17_LostArbitration_IsNotAPassAttempt_AndThePressIsRetried()
    {
        var sim = HumanMatch();
        var human = sim.LockedHumanController!;
        var humanPlayer = sim.Players.Single(p => p.Id == 5);
        var rival = sim.Players.Single(p => p.Id == 10);
        ParkEveryoneExcept(sim, 5, 10);

        // The human is 0.9 m away and last played the ball (1.24 m tolerance); the rival is on top of
        // it (0.15 m), so it wins the contact for this tick.
        humanPlayer.Position = new Vector3(0.9f, 0f, 0f);
        humanPlayer.FacingXZ = new Vector2(-1f, 0f);
        rival.Position = new Vector3(-0.15f, 0f, 0f);
        rival.FacingXZ = new Vector2(1f, 0f);
        sim.OverrideController(10, IdleController(sim));

        sim.Ball.Position = new Vector3(0f, 0.11f, 0f);
        sim.Ball.PreviousPosition = sim.Ball.Position;
        sim.Ball.Velocity = Vector3.Zero;
        sim.Ball.LastTouchedByTeam = TeamId.Home;
        sim.Ball.LastTouchedByPlayerId = 5;

        human.ReleaseChargedKick(KickIntentType.GroundPass, 0.5f);
        sim.StepTick();

        Assert.Equal(KickIntentType.GroundPass, humanPlayer.LastCommand.KickType);
        BallContactAttempt refused = Assert.Single(sim.LastContactAttempts, a => a.PlayerId == 5);
        Assert.False(refused.Executed);
        Assert.Equal(ContactRejectionReason.LostArbitration, refused.Reason);
        Assert.Equal(0, sim.Analytics.HomePassesAttempted);
        Assert.True(human.HasBufferedKickRequest, "A press lost to arbitration must be retried");

        // The rival's own dribble cooldown blocks it next tick, so the retried press goes through.
        sim.OverrideController(10, IdleController(sim));
        sim.StepTick();

        Assert.Equal(1, sim.Analytics.HomePassesAttempted);
        Assert.Contains(sim.LastContactAttempts, a => a.PlayerId == 5 && a.Executed);
    }

    /// <summary>
    /// Audit F17: a ball above the reachable height is refused by execution (a header only reaches
    /// 2.27 m). It must not be counted as a shot or a pass, and the press must not be dropped.
    /// </summary>
    [Fact]
    public void F17_AerialBall_IsNotCountedAsAnyAttempt()
    {
        var sim = HumanMatch();
        var human = sim.LockedHumanController!;
        var humanPlayer = sim.Players.Single(p => p.Id == 5);
        ParkEveryoneExcept(sim, 5);

        humanPlayer.Position = new Vector3(0f, 0f, 0f);
        sim.Ball.Position = new Vector3(0.5f, 3.0f, 0f);
        sim.Ball.PreviousPosition = sim.Ball.Position;
        sim.Ball.Velocity = Vector3.Zero;
        sim.Ball.LastTouchedByTeam = TeamId.Home;
        sim.Ball.LastTouchedByPlayerId = 5;

        human.ReleaseChargedKick(KickIntentType.Shot, 0.8f);
        sim.StepTick();

        Assert.Equal(KickIntentType.Header, humanPlayer.LastCommand.KickType);
        BallContactAttempt refused = Assert.Single(sim.LastContactAttempts, a => a.PlayerId == 5);
        Assert.Equal(ContactRejectionReason.BallTooHigh, refused.Reason);
        Assert.Equal(0, sim.Analytics.HomeShots);
        Assert.Equal(0, sim.Analytics.HomePassesAttempted);
        Assert.True(human.HasBufferedKickRequest);
    }

    /// <summary>
    /// Audit F17: a press made while the player is still in kick recovery must not fire early and
    /// must not be lost — it fires once recovery ends.
    /// </summary>
    [Fact]
    public void F17_BufferedKickDuringRecovery_FiresWhenThePlayerCanPlayAgain()
    {
        var sim = HumanMatch();
        var human = sim.LockedHumanController!;
        var humanPlayer = sim.Players.Single(p => p.Id == 5);
        ParkEveryoneExcept(sim, 5);

        humanPlayer.Position = Vector3.Zero;
        humanPlayer.KickRecoveryTimer = 0.10f;
        sim.Ball.Position = new Vector3(0.4f, 0.11f, 0f);
        sim.Ball.PreviousPosition = sim.Ball.Position;
        sim.Ball.Velocity = Vector3.Zero;
        sim.Ball.LastTouchedByTeam = TeamId.Home;
        sim.Ball.LastTouchedByPlayerId = 5;

        human.ReleaseChargedKick(KickIntentType.GroundPass, 0.5f);
        sim.StepTick();

        Assert.Equal(KickIntentType.None, humanPlayer.LastCommand.KickType);
        Assert.Empty(sim.LastContactAttempts);
        Assert.Equal(0, sim.Analytics.HomePassesAttempted);

        int firedAt = 0;
        for (int i = 0; i < 20 && firedAt == 0; i++)
        {
            sim.StepTick();
            if (sim.Analytics.HomePassesAttempted > 0) firedAt = sim.CurrentTick;
        }

        Assert.True(firedAt > 0, "The press queued during recovery never fired");
        Assert.Equal(1, sim.Analytics.HomePassesAttempted);
    }

    /// <summary>
    /// Audit F17: attempts and completions are separate. A pass completes only when a team-mate (not
    /// the passer) controls the ball next; an opponent control or a second kick does not complete it.
    /// </summary>
    [Fact]
    public void F17_PassCompletion_RequiresATeamMateToControlTheBallNext()
    {
        var analytics = new MatchAnalyticsSummary();
        var stats = new MatchStatisticsTracker(analytics);

        var passer = Player(9, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero);
        var ball = new BallState();
        var firstPass = ExecuteKickCommand(passer, ball, KickIntentType.GroundPass,
            intendedReceiverId: 8, tick: 1);
        stats.ApplyContacts(firstPass.ContactEvents, 1);

        Assert.Equal(1, analytics.HomePassesAttempted);
        Assert.Equal(0, analytics.HomePassesCompleted);
        Assert.True(stats.HasPassInFlight);

        // Re-touching his own pass is not a completion.
        stats.ApplyContacts(
            new[] { new BallContactEvent(2, BallContactKind.Collection, 9, TeamId.Home, ball.Position) }, 2);
        Assert.Equal(0, analytics.HomePassesCompleted);
        Assert.False(stats.HasPassInFlight);

        // A team-mate collecting it is.
        var secondPass = ExecuteKickCommand(passer, ball, KickIntentType.ThroughPass,
            intendedReceiverId: 8, tick: 3);
        stats.ApplyContacts(secondPass.ContactEvents, 3);
        stats.ApplyContacts(
            new[] { new BallContactEvent(4, BallContactKind.Collection, 8, TeamId.Home, ball.Position) }, 4);
        Assert.Equal(2, analytics.HomePassesAttempted);
        Assert.Equal(1, analytics.HomePassesCompleted);

        // An opponent intercepting it leaves the pass incomplete.
        var thirdPass = ExecuteKickCommand(passer, ball, KickIntentType.LobbedThroughPass,
            intendedReceiverId: 8, tick: 5);
        stats.ApplyContacts(thirdPass.ContactEvents, 5);
        stats.ApplyContacts(
            new[] { new BallContactEvent(6, BallContactKind.Collection, 12, TeamId.Away, ball.Position) }, 6);
        Assert.Equal(3, analytics.HomePassesAttempted);
        Assert.Equal(1, analytics.HomePassesCompleted);

        // A whistle (restart) ends the flight: an untouched ball controlled much later is not a pass.
        var fourthPass = ExecuteKickCommand(passer, ball, KickIntentType.GroundPass,
            intendedReceiverId: 8, tick: 7);
        stats.ApplyContacts(fourthPass.ContactEvents, 7);
        stats.ResetPassPhase();
        stats.ApplyContacts(
            new[] { new BallContactEvent(20, BallContactKind.Collection, 8, TeamId.Home, ball.Position) }, 20);
        Assert.Equal(1, analytics.HomePassesCompleted);

        // A team-mate playing the ball straight out of the air (a one-touch touch) also completes it.
        var fifthPass = ExecuteKickCommand(passer, ball, KickIntentType.GroundPass,
            intendedReceiverId: 8, tick: 30);
        stats.ApplyContacts(fifthPass.ContactEvents, 30);
        stats.ApplyContacts(
            new[]
            {
                new BallContactEvent(31, BallContactKind.Kick, 8, TeamId.Home, ball.Position)
                {
                    Intent = KickIntentType.Clearance
                }
            }, 31);
        Assert.Equal(5, analytics.HomePassesAttempted);
        Assert.Equal(2, analytics.HomePassesCompleted);

        // A pass that is never controlled inside the completion window expires incomplete.
        var sixthPass = ExecuteKickCommand(passer, ball, KickIntentType.GroundPass,
            intendedReceiverId: 8, tick: 40);
        stats.ApplyContacts(sixthPass.ContactEvents, 40);
        Assert.True(stats.HasPassInFlight);
        Assert.Equal(6, analytics.HomePassesAttempted);
        int expiryTick = 40 + (int)(MatchStatisticsTracker.MaxPassCompletionSeconds / Dt) + 2;
        stats.ApplyContacts(
            new[] { new BallContactEvent(expiryTick, BallContactKind.Collection, 8, TeamId.Home, ball.Position) },
            expiryTick);
        Assert.Equal(2, analytics.HomePassesCompleted);
    }

    /// <summary>
    /// Audit F17: possession analytics counted last touch, so a keeper's parry silently gave the
    /// defending team possession for the rest of the phase. Possession must follow the ownership
    /// model (a parry is a deflection) and controlled possession must be tracked separately.
    /// </summary>
    [Fact]
    public void F17_PossessionAnalytics_FollowTheOwnershipModelNotLastTouch()
    {
        var sim = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 55UL,
            PlayersPerTeam = 5,
            HalfDurationSeconds = 600f
        });
        ParkEveryoneExcept(sim, 5, 6);

        var kicker = sim.Players.Single(p => p.Id == 5);
        var awayKeeper = sim.Players.Single(p => p.Id == 6);

        // Tick 1: Home #5 deliberately plays the ball — a pass in flight, owned by Home.
        kicker.Position = new Vector3(30f, 0f, 0f);
        kicker.FacingXZ = new Vector2(1f, 0f);
        sim.Ball.Position = new Vector3(30.3f, 0.11f, 0f);
        sim.Ball.PreviousPosition = sim.Ball.Position;
        sim.Ball.Velocity = Vector3.Zero;
        sim.Ball.LastTouchedByTeam = TeamId.Home;
        sim.Ball.LastTouchedByPlayerId = 5;

        sim.OverrideController(5, new RecordedCommandController(
            ControllerSourceType.Scripted,
            new Dictionary<int, FootballerCommand>
            {
                [1] = new FootballerCommand(
                    new Vector2(1f, 0f), new Vector2(1f, 0f), false, false, false, false, false,
                    Vector3.Zero, KickIntentType.GroundPass, new Vector3(1f, 0f, 0f), 0.6f, 0f)
            },
            () => sim.CurrentTick));
        sim.OverrideController(6, IdleController(sim));

        sim.StepTick();
        Assert.Equal(TeamId.Home, sim.Ball.LastTouchedByTeam);
        Assert.Equal(1, sim.Analytics.HomePassesAttempted);
        Assert.Equal(1, sim.Analytics.HomePossessionTicks);
        Assert.Equal(0, sim.Analytics.AwayPossessionTicks);

        // Tick 2: the ball arrives at the away keeper, who can only parry it. Last touch becomes Away,
        // but a deflection is not possession — the attacking team still owns the ball.
        awayKeeper.Position = new Vector3(50.4f, 0f, 0f);
        awayKeeper.FacingXZ = new Vector2(-1f, 0f);
        sim.Ball.Position = new Vector3(50.0f, 0.11f, 0f);
        sim.Ball.PreviousPosition = sim.Ball.Position;
        sim.Ball.Velocity = new Vector3(16f, 0f, 0f);
        sim.Ball.LastTouchedByTeam = TeamId.Home;
        sim.Ball.LastTouchedByPlayerId = 5;

        sim.StepTick();

        Assert.Equal(TeamId.Away, sim.Ball.LastTouchedByTeam);
        Assert.Equal("GK:ReflexParry", awayKeeper.LastExecutionDiagnostic);
        Assert.Equal(2, sim.Analytics.HomePossessionTicks);
        Assert.Equal(0, sim.Analytics.AwayPossessionTicks);
        Assert.Equal(0, sim.Analytics.HomeControlledPossessionTicks);

        // Tick 3: a Home player takes control. Controlled possession is now Home's, separately.
        var collector = sim.Players.Single(p => p.Id == 4);
        ParkEveryoneExcept(sim, 4);
        collector.Position = new Vector3(20f, 0f, 0f);
        collector.FacingXZ = new Vector2(1f, 0f);
        sim.Ball.Position = new Vector3(20.3f, 0.11f, 0f);
        sim.Ball.PreviousPosition = sim.Ball.Position;
        sim.Ball.Velocity = Vector3.Zero;

        sim.StepTick();

        Assert.Equal(1, sim.Analytics.HomeControlledPossessionTicks);
        Assert.Equal(3, sim.Analytics.HomePossessionTicks);
        Assert.Equal(0, sim.Analytics.AwayPossessionTicks);
    }

}
