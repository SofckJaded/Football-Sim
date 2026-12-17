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
    // =============================================================================================
    // F18 — advertised behaviour fields must do something, and A/B one parameter at a time
    // =============================================================================================

    private static PlayerTendencies Tendencies(
        float risk = PlayerTendencyBaselines.RiskTolerance,
        float direct = PlayerTendencyBaselines.DirectPassPreference,
        float shooting = PlayerTendencyBaselines.ShootingAppetite,
        float dribble = PlayerTendencyBaselines.DribblePreference,
        float discipline = PlayerTendencyBaselines.PositionalDiscipline,
        float pressing = PlayerTendencyBaselines.PressingAggression) => new()
    {
        RiskTolerance01 = risk,
        DirectPassPreference01 = direct,
        ShootingAppetite01 = shooting,
        DribblePreference01 = dribble,
        PositionalDiscipline01 = discipline,
        PressingAggression01 = pressing
    };

    private static FootballerState WithTendencies(FootballerState player, PlayerTendencies tendencies) => new()
    {
        Id = player.Id,
        Team = player.Team,
        ShirtNumber = player.ShirtNumber,
        Role = player.Role,
        Attributes = player.Attributes,
        Tendencies = tendencies,
        Position = player.Position,
        FacingXZ = player.FacingXZ,
        TacticalAnchor = player.TacticalAnchor
    };

    private static FootballerState WithAttributes(FootballerState player, PlayerAttributes attributes) => new()
    {
        Id = player.Id,
        Team = player.Team,
        ShirtNumber = player.ShirtNumber,
        Role = player.Role,
        Attributes = attributes,
        Tendencies = player.Tendencies,
        Position = player.Position,
        FacingXZ = player.FacingXZ,
        TacticalAnchor = player.TacticalAnchor
    };

    /// <summary>The controller's on-ball candidate set after it has settled on the ball.</summary>
    private static IReadOnlyList<UtilityCandidate> OnBallCandidates(
        FootballerState self,
        IReadOnlyList<FootballerState> players,
        BallState ball,
        TeamTacticalProfile? profile = null,
        int settleTicks = 30)
    {
        var controller = new TacticalUtilityAiController(new PitchDimensions());
        FootballerObservation observation = Observe(self, players, ball, profile: profile);
        for (int i = 0; i < settleTicks; i++)
            controller.Decide(observation, Dt);
        return controller.LastCandidates;
    }

    /// <summary>
    /// Audit F18: <c>ShieldBall</c> was written by the AI (opponent within 2 m) and the human (shield
    /// button) but never read by execution, so shielding did nothing. A shielded ball must survive a
    /// contest that would otherwise be nicked away.
    /// </summary>
    [Fact]
    public void F18_ShieldingUnderPressure_KeepsTheBallAgainstAnOpponent()
    {
        int ContestWinner(bool shield)
        {
            var holder = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(0.7f, 0f, 0f));
            holder.FacingXZ = new Vector2(-1f, 0f);
            holder.LastCommand = FootballerCommand.Idle with { ShieldBall = shield };

            var opponent = Player(10, TeamId.Away, TacticalRole.CenterBack, new Vector3(-0.15f, 0f, 0f));
            opponent.FacingXZ = new Vector2(1f, 0f);
            opponent.LastCommand = FootballerCommand.Idle;

            var ball = new BallState
            {
                Position = new Vector3(0f, 0.11f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 9
            };

            var execution = new FootballerExecutionSystem(new PitchDimensions());
            execution.UpdateLocomotionAndContacts(
                new[] { holder, opponent }, ball, new SeededRandom(11), Dt, tick: 1);

            BallContactEvent contact = Assert.Single(execution.ContactEvents);
            return contact.PlayerId;
        }

        Assert.Equal(10, ContestWinner(shield: false));
        Assert.Equal(9, ContestWinner(shield: true));
    }

    /// <summary>
    /// Audit F18: shielding is a stance, not a free bonus — the player moves slower while using their
    /// body, so the field is a genuine trade-off rather than a pure upgrade.
    /// </summary>
    [Fact]
    public void F18_Shielding_SlowsThePlayerDown()
    {
        float Speed(bool shield)
        {
            var player = Player(9, TeamId.Home, TacticalRole.Striker, Vector3.Zero);
            player.LastCommand = new FootballerCommand(
                new Vector2(1f, 0f), new Vector2(1f, 0f), Sprint: false, ShieldBall: shield,
                RequestTackle: false, RequestJumpHeader: false, RequestKeeperDive: false,
                KeeperDiveDirection: Vector3.Zero, KickType: KickIntentType.None,
                KickAimDirectionXZ: Vector3.UnitX, KickPower01: 0f, RequestedCurveSpin: 0f);

            var ball = new BallState { Position = new Vector3(30f, 0.11f, 0f) };
            var execution = new FootballerExecutionSystem(new PitchDimensions());
            // Long enough to reach the target speed rather than one acceleration step.
            for (int i = 0; i < 90; i++)
                execution.UpdateLocomotionAndContacts(new[] { player }, ball, new SeededRandom(1), Dt, tick: i);

            return new Vector2(player.Velocity.X, player.Velocity.Z).Length();
        }

        Assert.True(Speed(shield: true) < Speed(shield: false) * 0.85f,
            $"Shielding speed {Speed(true):F2} m/s is not clearly below {Speed(false):F2} m/s");
    }

    /// <summary>
    /// Audit F18: shooting appetite must move the value of taking a shot (same geometry, one field).
    /// </summary>
    [Fact]
    public void F18_ShootingAppetite_MovesTheShotUtility()
    {
        float ShotUtility(float appetite)
        {
            var self = WithTendencies(
                Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(35f, 0f, 0f)),
                Tendencies(shooting: appetite));
            var ball = new BallState
            {
                Position = new Vector3(35.3f, 0.11f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 9
            };

            var candidates = OnBallCandidates(self, new[] { self }, ball, settleTicks: 1);
            return candidates.Single(c => c.ActionName == "ShootAtGoal").UtilityScore;
        }

        Assert.True(ShotUtility(0.95f) > ShotUtility(0.20f) + 0.1f,
            "Shooting appetite had no measurable effect on the shot utility");
    }

    /// <summary>
    /// Audit F18: risk tolerance (individual and team) must make a tight-lane pass more attractive,
    /// and direct-pass preference must make a forward pass more attractive. Defaults are neutral.
    /// </summary>
    [Fact]
    public void F18_RiskToleranceAndDirectPreference_MoveThePassUtility()
    {
        var riskyProfile = new TeamTacticalProfile { RiskTolerance01 = 0.90f };
        var safeProfile = new TeamTacticalProfile { RiskTolerance01 = 0.10f };

        float PassUtility(PlayerTendencies tendencies, TeamTacticalProfile? profile = null)
        {
            var passer = WithTendencies(
                Player(9, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero), tendencies);
            var mate = Player(8, TeamId.Home, TacticalRole.Striker, new Vector3(15f, 0f, 3f));
            var blocker = Player(12, TeamId.Away, TacticalRole.CenterBack, new Vector3(7f, 0f, -0.2f));
            var ball = new BallState
            {
                Position = new Vector3(0.3f, 0.11f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 9
            };

            var candidates = OnBallCandidates(passer, new[] { passer, mate, blocker }, ball, profile);
            // ai88: select ToFeet (GroundPass) explicitly since lane-aware ToSpace now also offers an open diagonal pass.
            return candidates.Single(c => c.Command.KickType == KickIntentType.GroundPass).UtilityScore;
        }

        float risky = PassUtility(Tendencies(risk: 0.95f));
        float safe = PassUtility(Tendencies(risk: 0.15f));
        Assert.True(risky > safe, $"Player risk tolerance: {risky:F3} vs {safe:F3}");

        float direct = PassUtility(Tendencies(direct: 0.95f));
        float patient = PassUtility(Tendencies(direct: 0.15f));
        Assert.True(direct > patient, $"Direct pass preference: {direct:F3} vs {patient:F3}");

        float teamRisky = PassUtility(Tendencies(), riskyProfile);
        float teamSafe = PassUtility(Tendencies(), safeProfile);
        Assert.True(teamRisky > teamSafe, $"Team risk tolerance: {teamRisky:F3} vs {teamSafe:F3}");
    }

    /// <summary>
    /// Audit F18: dribble preference must move the value of carrying the ball.
    /// </summary>
    [Fact]
    public void F18_DribblePreference_MovesTheCarryUtility()
    {
        float CarryUtility(float preference)
        {
            var self = WithTendencies(
                Player(9, TeamId.Home, TacticalRole.Winger, new Vector3(10f, 0f, 10f)), Tendencies(dribble: preference));
            var ball = new BallState
            {
                Position = new Vector3(10.3f, 0.11f, 10f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 9
            };

            var candidates = OnBallCandidates(self, new[] { self }, ball, settleTicks: 1);
            return candidates.Single(c => c.ActionName == "DriveWithBall").UtilityScore;
        }

        Assert.True(CarryUtility(0.95f) > CarryUtility(0.10f) + 0.2f,
            "Dribble preference had no measurable effect on the carry utility");
    }

    /// <summary>
    /// Audit F18: positional discipline (player) and positional freedom (team) bound how far a player
    /// strays from their formation anchor instead of being inert profile data.
    /// </summary>
    [Fact]
    public void F18_PositionalDisciplineAndFreedom_BoundTheSupportDrift()
    {
        float Drift(float discipline, float freedom)
        {
            var self = WithTendencies(
                Player(6, TeamId.Home, TacticalRole.CenterBack, new Vector3(-10f, 0f, 0f)),
                Tendencies(discipline: discipline));
            self.TacticalAnchor = new Vector3(-10f, 0f, 0f);

            // A wall of team-mates to the east pushes the support target far from the anchor.
            var mates = new List<FootballerState> { self };
            for (int i = 0; i < 4; i++)
                mates.Add(Player(7 + i, TeamId.Home, TacticalRole.CentralMidfielder,
                    new Vector3(-10f + 0.8f + i * 1.6f, 0f, 0f)));

            var ball = new BallState
            {
                Position = new Vector3(-8.2f, 0.11f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 8
            };

            var profile = new TeamTacticalProfile { PositionalFreedom01 = freedom };
            FootballerObservation observation = Observe(
                self, mates, ball,
                possession: new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Home, 8, null),
                isDesignatedBallResponder: false,
                profile: profile);

            var controller = new TacticalUtilityAiController(new PitchDimensions());
            controller.Decide(observation, Dt);

            UtilityCandidate shape = controller.LastCandidates
                .Single(c => c.ActionName is "OnsideSupportLane" or "HoldDefensiveZone");
            Assert.NotNull(shape.TargetXZ);

            Vector3 anchor = self.TacticalAnchor;
            return Vector2.Distance(
                new Vector2(anchor.X, anchor.Z),
                new Vector2(shape.TargetXZ!.Value.X, shape.TargetXZ.Value.Z));
        }

        float undisciplined = Drift(discipline: 0.15f, freedom: 0.55f);
        float disciplined = Drift(discipline: 0.95f, freedom: 0.55f);
        Assert.True(disciplined < undisciplined - 1f,
            $"Discipline did not bound the drift: {disciplined:F1} m vs {undisciplined:F1} m");

        float free = Drift(discipline: 0.70f, freedom: 0.95f);
        float rigid = Drift(discipline: 0.70f, freedom: 0.15f);
        Assert.True(free > rigid + 1f,
            $"Team positional freedom did not widen the drift: {free:F1} m vs {rigid:F1} m");
    }

    /// <summary>
    /// Audit F18: tempo must change how quickly a carrier releases the ball. Same geometry, only the
    /// team tempo differs.
    /// </summary>
    [Fact]
    public void F18_Tempo_ChangesThePassReleaseTime()
    {
        int TicksUntilPass(double tempo)
        {
            var self = Player(9, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero);
            var mate = Player(8, TeamId.Home, TacticalRole.Striker, new Vector3(15f, 0f, 3f));
            var ball = new BallState
            {
                Position = new Vector3(0.3f, 0.11f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 9
            };

            var profile = new TeamTacticalProfile { Tempo01 = (float)tempo };
            FootballerObservation observation = Observe(self, new[] { self, mate }, ball, profile: profile);
            var controller = new TacticalUtilityAiController(new PitchDimensions());

            for (int tick = 1; tick <= 60; tick++)
            {
                controller.Decide(observation, Dt);
                if (controller.LastCandidates.Any(c => c.ActionName.StartsWith("Pass(", StringComparison.Ordinal)))
                    return tick;
            }

            return int.MaxValue;
        }

        int fast = TicksUntilPass(0.90);
        int slow = TicksUntilPass(0.20);
        Assert.True(fast < slow, $"High tempo passed at tick {fast}, low tempo at {slow}");
    }

    /// <summary>
    /// Audit F18: pressing aggression must move the tackle commitment range (same distance, one field).
    /// ai67 tightened the trigger multiplier inside execution's 1.60x (1.20 m) tackle reach
    /// (1.0275 m at 0.20 vs 1.1475 m at 1.00), so the probe sits at 1.10 m inside physical tackle reach.
    /// </summary>
    [Fact]
    public void F18_PressingAggression_MovesTheTackleCommitmentRange()
    {
        string PressAction(float aggression)
        {
            var self = WithTendencies(
                Player(4, TeamId.Home, TacticalRole.CenterBack, new Vector3(0f, 0f, 0f)),
                Tendencies(pressing: aggression));
            var carrier = Player(12, TeamId.Away, TacticalRole.Striker, new Vector3(1.10f, 0f, 0f));
            var ball = new BallState
            {
                Position = new Vector3(1.10f, 0.11f, 0f),
                LastTouchedByTeam = TeamId.Away,
                LastTouchedByPlayerId = 12
            };

            FootballerObservation observation = Observe(
                self, new[] { self, carrier }, ball,
                possession: new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, 12, null),
                isDesignatedBallResponder: true);

            var controller = new TacticalUtilityAiController(new PitchDimensions());
            controller.Decide(observation, Dt);
            return controller.LastCandidates.Single().ActionName;
        }

        Assert.Equal("CloseDownCarrier", PressAction(0.20f));
        Assert.Equal("ExecuteTackle", PressAction(1.00f));
    }

    /// <summary>
    /// Audit F18: <c>ReactionDelaySeconds</c> scaled perception noise instead of delaying perception.
    /// A player must track steady motion accurately but only notice a *change* after their reaction
    /// delay (and a slower reactor stays wrong for longer), while execution still plays the live ball.
    /// </summary>
    [Fact]
    public void F18_ReactionDelay_TracksSteadyMotionButReactsLateToAChange()
    {
        (float SteadyError, float AfterThreeTicks, float AfterEightTicks) Response(float reactionDelay)
        {
            var self = WithAttributes(
                Player(9, TeamId.Home, TacticalRole.Striker, Vector3.Zero),
                new PlayerAttributes { ReactionDelaySeconds = reactionDelay });

            var perception = new PerceptionSystem();
            var ball = new BallState();
            var observations = new Dictionary<int, FootballerObservation>();

            // 12 m/s straight line for 20 ticks, then a sudden reversal (a deflection).
            static (Vector3 Position, Vector3 Velocity) BallAt(int tick) => tick <= 20
                ? (new Vector3(tick * 0.2f, 0.11f, 0f), new Vector3(12f, 0f, 0f))
                : (new Vector3((40 - tick) * 0.2f, 0.11f, 0f), new Vector3(-12f, 0f, 0f));

            for (int t = 0; t <= 28; t++)
            {
                (ball.Position, ball.Velocity) = BallAt(t);
                observations[t] = perception.BuildObservation(
                    self, new[] { self }, ball, TeamId.Home, MatchPhase.FirstHalf,
                    t * Dt, 1f, false, TeamTacticalProfile.PossessionControl, new SeededRandom(1));
            }

            float ErrorAt(int tick) =>
                MathF.Abs(observations[tick].PerceivedBallPosition.X - BallAt(tick).Position.X);

            return (ErrorAt(20), ErrorAt(23), ErrorAt(28));
        }

        (float fastSteady, float fastThree, float fastEight) = Response(0f);
        (float normalSteady, float normalThree, float normalEight) = Response(0.08f);
        (float slowSteady, float slowThree, float slowEight) = Response(0.20f);

        // Steady motion is tracked through the delay.
        Assert.True(fastSteady < 0.05f && normalSteady < 0.05f && slowSteady < 0.05f,
            $"Steady tracking errors: {fastSteady:F2}/{normalSteady:F2}/{slowSteady:F2} m");

        // Three ticks after the reversal the instant reactor has it; the others are still on the old line.
        Assert.True(fastThree < 0.05f, $"Zero-delay error after the change: {fastThree:F2} m");
        Assert.True(normalThree > 1f, $"0.08 s reactor saw the change instantly ({normalThree:F2} m error)");
        Assert.True(slowThree > 1f, $"0.20 s reactor saw the change instantly ({slowThree:F2} m error)");

        // The normal reactor has caught up after one delay; the slow one is still behind.
        Assert.True(normalEight < 0.05f, $"0.08 s reactor was still wrong 8 ticks later ({normalEight:F2} m)");
        Assert.True(slowEight > 2f, $"0.20 s reactor caught up too early ({slowEight:F2} m error)");
    }

    /// <summary>
    /// Audit F18: <c>ShotPowerMax</c> was advertised on every player but the shot speed was
    /// hard-coded. A weaker shooter must produce a slower ball while the height solution keeps the
    /// shot honest; the 31 m/s default is unchanged.
    /// </summary>
    [Fact]
    public void F18_ShotPowerMax_ScalesTheShotSpeed()
    {
        (float Speed, float CrossingY) Shot(float maxPower)
        {
            var shooter = WithAttributes(
                Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(36f, 0f, 0f)),
                new PlayerAttributes { ShotPowerMax = maxPower });
            shooter.FacingXZ = new Vector2(1f, 0f);

            var ball = new BallState
            {
                Position = new Vector3(36.4f, 0.11f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 9
            };
            Vector2 aim = new(1f, 0f);
            shooter.LastCommand = new FootballerCommand(
                aim, aim, Sprint: false, ShieldBall: false, RequestTackle: false,
                RequestJumpHeader: false, RequestKeeperDive: false, KeeperDiveDirection: Vector3.Zero,
                KickType: KickIntentType.Shot, KickAimDirectionXZ: new Vector3(1f, 0f, 0f),
                KickPower01: 0.85f, RequestedCurveSpin: 0f);

            new FootballerExecutionSystem(new PitchDimensions()).UpdateLocomotionAndContacts(
                new[] { shooter }, ball, new SeededRandom(5), Dt, tick: 1);

            float speed = new Vector2(ball.Velocity.X, ball.Velocity.Z).Length();

            var solver = new BallPhysicsSolver();
            float crossingY = float.NaN;
            for (int i = 0; i < 240 && float.IsNaN(crossingY); i++)
            {
                solver.Step(ball, Dt);
                if (ball.Position.X >= new PitchDimensions().HalfLength) crossingY = ball.Position.Y;
            }

            return (speed, crossingY);
        }

        (float strongSpeed, float strongY) = Shot(31f);
        (float weakSpeed, float weakY) = Shot(24f);

        Assert.True(weakSpeed < strongSpeed * 0.85f,
            $"ShotPowerMax had no effect: {weakSpeed:F1} m/s vs {strongSpeed:F1} m/s");
        Assert.InRange(strongY, 0.4f, 2.44f);
        Assert.InRange(weakY, 0.4f, 2.44f);
    }

    /// <summary>
    /// Audit F18: a kick made with the body facing away from the aim must lose accuracy. The
    /// diagnostic exposes the alignment so the A/B case is checkable, and the launch direction
    /// actually deviates further from the aim.
    /// </summary>
    [Fact]
    public void F18_KickBehindTheBody_IsLessAccurateThanOneInFront()
    {
        (int Align, float Deviation) Kick(float facingX)
        {
            var shooter = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(40f, 0f, 0f));
            shooter.FacingXZ = new Vector2(facingX, 0f);

            var ball = new BallState
            {
                Position = new Vector3(40.4f, 0.11f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 9
            };

            Vector2 aim = new(1f, 0f);
            shooter.LastCommand = new FootballerCommand(
                aim, aim, Sprint: false, ShieldBall: false, RequestTackle: false,
                RequestJumpHeader: false, RequestKeeperDive: false, KeeperDiveDirection: Vector3.Zero,
                KickType: KickIntentType.Shot, KickAimDirectionXZ: new Vector3(1f, 0f, 0f),
                KickPower01: 0.85f, RequestedCurveSpin: 0f);

            new FootballerExecutionSystem(new PitchDimensions()).UpdateLocomotionAndContacts(
                new[] { shooter }, ball, new SeededRandom(3), Dt, tick: 1);

            string diagnostic = shooter.LastExecutionDiagnostic;
            int align = int.Parse(diagnostic.Split("Align=")[1].Split('%')[0]);

            Vector2 launch = SimMath.SafeNormalize(new Vector2(ball.Velocity.X, ball.Velocity.Z), aim);
            float deviation = MathF.Acos(Math.Clamp(Vector2.Dot(launch, aim), -1f, 1f));
            return (align, deviation);
        }

        (int inFrontAlign, float inFrontDeviation) = Kick(1f);
        (int behindAlign, float behindDeviation) = Kick(-1f);

        Assert.True(inFrontAlign >= 95, $"Facing the aim reported only {inFrontAlign}% alignment");
        Assert.True(behindAlign < 70, $"Kicking backwards reported {behindAlign}% alignment");
        Assert.True(behindDeviation > inFrontDeviation,
            $"The backwards kick deviated {behindDeviation:F4} rad vs {inFrontDeviation:F4} rad");
    }

    // =============================================================================================
    // F21 — the controller override API must not bypass the pre-match human lock
    // =============================================================================================

    private static RecordedCommandController HumanLabelledReplay(MatchSimulationEngine sim) =>
        new(ControllerSourceType.HumanPreMatchLocked, new Dictionary<int, FootballerCommand>(),
            () => sim.CurrentTick);

    /// <summary>
    /// Audit F21: mid-match human overrides were rejected only when the config already named a human,
    /// so a match created without one could be given a human after kickoff.
    /// </summary>
    [Fact]
    public void F21_NoHumanMatch_CannotGainHumanControlAfterKickoff()
    {
        var sim = new MatchSimulationEngine(new PreMatchConfig { Seed = 31UL, PlayersPerTeam = 5, HalfDurationSeconds = 600f });

        // Before kickoff, a labelled human replay is legitimate setup (determinism tests rely on it).
        sim.OverrideController(5, HumanLabelledReplay(sim));
        sim.OverrideController(5, new TacticalUtilityAiController(new PitchDimensions()));

        for (int i = 0; i < 3; i++) sim.StepTick();

        Assert.Throws<InvalidOperationException>(() => sim.OverrideController(5, new HumanInputController(5)));
        Assert.Throws<InvalidOperationException>(() => sim.OverrideController(5, HumanLabelledReplay(sim)));
        Assert.Null(sim.LockedHumanController);
        Assert.False(sim.IsSpectatorFastForwardActive);
    }

    /// <summary>
    /// Audit F21: a human controller must only ever drive the player it is locked to — the old API
    /// let the object and the authored observation disagree.
    /// </summary>
    [Fact]
    public void F21_HumanController_CannotDriveAnotherPlayer()
    {
        var sim = new MatchSimulationEngine(new PreMatchConfig { Seed = 32UL, PlayersPerTeam = 5, HalfDurationSeconds = 600f });

        Assert.Throws<InvalidOperationException>(() => sim.OverrideController(5, new HumanInputController(6)));

        var human = new HumanInputController(5);
        sim.OverrideController(5, human);
        Assert.Same(human, sim.LockedHumanController);
        Assert.Same(human, sim.GetController(5));

        // The lock also holds once the match is live.
        sim.StepTick();
        Assert.Throws<InvalidOperationException>(() => sim.OverrideController(6, new HumanInputController(6)));
    }

    /// <summary>
    /// Audit F21: replacing the designated player's controller left <see cref="MatchSimulationEngine.LockedHumanController"/>
    /// pointing at the detached object, so live input and spectator state were tied to a stale reference.
    /// </summary>
    [Fact]
    public void F21_ReplacingTheLockedHumanController_KeepsTheAuthoritativeReference()
    {
        var sim = HumanMatch();
        var original = sim.LockedHumanController!;
        Assert.Equal(5, original.LockedPlayerId);

        sim.StepTick();

        var replacement = new HumanInputController(5);
        sim.OverrideController(5, replacement);

        Assert.Same(replacement, sim.LockedHumanController);
        Assert.Same(replacement, sim.GetController(5));

        // The engine must read the new object, not the detached original.
        replacement.NotifyPlayerUnavailableForMatch();
        Assert.True(sim.IsSpectatorFastForwardActive);
        Assert.False(original.IsSpectatorMode);

        // The locked player cannot be handed to an AI controller mid-match, so the reference can never
        // be left describing a controller that is not installed.
        Assert.Throws<InvalidOperationException>(() => sim.OverrideController(5, IdleController(sim)));
        Assert.Same(replacement, sim.LockedHumanController);
    }

    /// <summary>
    /// Audit F21: the dictionary accepted ids that are not players in the match. Unknown ids and a
    /// locked player who has been sent off must not create an inconsistent controller graph.
    /// </summary>
    [Fact]
    public void F21_UnknownPlayer_IsRejectedAndSentOffHumanStaysAuthoritative()
    {
        var sim = HumanMatch();
        var ai = new TacticalUtilityAiController(new PitchDimensions());

        Assert.Throws<ArgumentOutOfRangeException>(() => sim.OverrideController(999, ai));
        sim.StepTick();
        Assert.Throws<ArgumentOutOfRangeException>(() => sim.OverrideController(999, ai));

        // Removing the locked player from the pitch (red card) still leaves a valid human reference.
        var human = sim.LockedHumanController!;
        sim.Players.Single(p => p.Id == 5).IsSentOff = true;
        sim.StepTick();

        Assert.True(sim.IsSpectatorFastForwardActive);
        Assert.Same(human, sim.GetController(5));
        Assert.Throws<InvalidOperationException>(() => sim.OverrideController(5, ai));
    }

    // =============================================================================================
    // ai67 — defending onBall guard, moving-carry shield arbitration, angled keeper parry
    // =============================================================================================

    /// <summary>
    /// ai67 (Task 1): a defending presser closing within <c>ReachRadius * 1.35f</c> (1.0125 m) of an
    /// opponent carrier's controlled ball used to enter <c>onBall</c> and emit <c>DriveWithBall</c>
    /// (<c>ShieldBall = true</c>, <c>Sprint = false</c>) side-by-side instead of pressing/tackling.
    /// </summary>
    [Fact]
    public void DefendingPresser_WithinOnBallRadiusOfOpponentCarrier_StaysInOffBallPressInsteadOfDriveWithBall()
    {
        var carrier = Player(11, TeamId.Home, TacticalRole.Winger, new Vector3(12f, 0f, -29.9f));
        carrier.FacingXZ = new Vector2(1f, 0f);
        carrier.Velocity = new Vector3(4.2f, 0f, 0f);

        var presser = Player(22, TeamId.Away, TacticalRole.FullBack, new Vector3(12.2f, 0f, -29.1f));
        presser.FacingXZ = new Vector2(0f, -1f);

        var ball = new BallState
        {
            Position = new Vector3(12.2f, 0.11f, -29.9f), // 0.80 m from presser (<= 1.0125 m onBall radius)
            Velocity = new Vector3(4.2f, 0f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = carrier.Id
        };

        var possession = new BallPossessionSnapshot(
            BallControlState.Controlled,
            TeamId.Home,
            carrier.Id,
            IntendedReceiverId: null);

        var obs = Observe(
            presser,
            new[] { carrier, presser },
            ball,
            possession: possession,
            isDesignatedBallResponder: true);

        var controller = new TacticalUtilityAiController(new PitchDimensions());
        FootballerCommand cmd = controller.Decide(obs, Dt);

        Assert.NotEqual(CandidateKind.Carry, controller.LastSelected.Key.Kind);
        Assert.NotEqual("DriveWithBall", controller.LastSelected.ActionName);
        Assert.Equal(CandidateKind.Press, controller.LastSelected.Key.Kind);
        Assert.True(
            controller.LastSelected.ActionName is "ExecuteTackle" or "CloseDownCarrier",
            $"Expected off-ball press candidate, got {controller.LastSelected.ActionName}");
        Assert.True(cmd.Sprint, "Off-ball presser should sprint instead of jogging in DriveWithBall");
    }

    /// <summary>
    /// ai67 (Task 2): exact <c>t=481</c> side-by-side carry geometry — a moving carrier with
    /// <c>ShieldBall = true</c> must be dispossessable by an active <c>RequestTackle = true</c> presser
    /// instead of losing every arbitration, while stationary shielding against a plain touch
    /// (<see cref="F18_ShieldingUnderPressure_KeepsTheBallAgainstAnOpponent"/>) keeps its full leverage.
    /// </summary>
    [Fact]
    public void ActiveStandingTackle_DispossessesMovingShieldedCarrier_InsteadOfLosingArbitrationRepeatedly()
    {
        var carrier = Player(11, TeamId.Home, TacticalRole.Winger, new Vector3(0f, 0f, 0f));
        carrier.FacingXZ = new Vector2(1f, 0f);
        carrier.Velocity = new Vector3(4.2f, 0f, 0f);
        carrier.LastCommand = FootballerCommand.Idle with
        {
            DesiredMoveDirectionXZ = new Vector2(1f, 0f),
            DesiredFacingDirectionXZ = new Vector2(1f, 0f),
            ShieldBall = true
        };

        // Side-by-side presser at dB = 1.02 m executing an active standing tackle.
        var presser = Player(22, TeamId.Away, TacticalRole.FullBack, new Vector3(0.45f, 0f, -1.02f));
        presser.FacingXZ = new Vector2(0f, 1f);
        presser.Velocity = new Vector3(4.2f, 0f, 0f);
        presser.LastCommand = FootballerCommand.Idle with
        {
            DesiredMoveDirectionXZ = new Vector2(0f, 1f),
            DesiredFacingDirectionXZ = new Vector2(0f, 1f),
            Sprint = true,
            RequestTackle = true
        };

        var ball = new BallState
        {
            Position = new Vector3(0.45f, 0.11f, 0f),
            Velocity = new Vector3(4.2f, 0f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = carrier.Id
        };

        var execution = new FootballerExecutionSystem(new PitchDimensions());
        execution.UpdateLocomotionAndContacts(
            new[] { carrier, presser }, ball, new SeededRandom(481), Dt, tick: 481);

        Assert.DoesNotContain(execution.ContactAttempts,
            a => a.PlayerId == presser.Id && a.Reason == ContactRejectionReason.LostArbitration);
        BallContactEvent contact = Assert.Single(execution.ContactEvents);
        Assert.Equal(presser.Id, contact.PlayerId);
        Assert.Equal(BallContactKind.Tackle, contact.Kind);
    }

    /// <summary>
    /// ai67 (Task 3): exact <c>t=978</c> angled flank shot geometry — an angled shot from the <c>-Z</c>
    /// flank must be parried out away from the own goal line and wide toward the far <c>+Z</c> flank,
    /// not reversed straight back toward the <c>-Z</c> shooter.
    /// </summary>
    [Fact]
    public void ReflexParry_OnAngledFlankShot_DeflectsAwayFromShooterSideInsteadOfBackToShooter()
    {
        var pitch = new PitchDimensions();
        var keeper = Player(12, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(50.5f, 0f, -2.8f));
        keeper.FacingXZ = new Vector2(-1f, 0f);
        keeper.LastCommand = FootballerCommand.Idle;

        var ball = new BallState
        {
            Position = new Vector3(49.9f, 0.45f, -3.1f),
            Velocity = new Vector3(8.93f, 0f, 24.69f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 11
        };

        var execution = new FootballerExecutionSystem(pitch);
        execution.UpdateLocomotionAndContacts(new[] { keeper }, ball, new SeededRandom(978), Dt, tick: 978);

        Assert.Equal("GK:ReflexParry", keeper.LastExecutionDiagnostic);
        Assert.True(ball.Velocity.X < 0f,
            $"Away keeper parry must clear away from own goal (velX={ball.Velocity.X:F2})");
        Assert.True(ball.Velocity.Z > 0f,
            $"Angled -Z flank shot must deflect toward +Z away from shooter (velZ={ball.Velocity.Z:F2})");
    }
}
