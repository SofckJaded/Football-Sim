using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Batch 1 (ai86-rs1) tests: 3-outcome standing tackle duel, rear-hemisphere shielding protection,
/// banded scouting duel capabilities, and off-ball defensive jockey stance (shared by AI and human).
/// </summary>
public sealed class DribbleDuelTests
{
    private const float Dt = SimConstants.FixedDeltaTime;
    private static readonly PitchDimensions Pitch = new();

    private static FootballerState MakePlayer(
        int id,
        TeamId team,
        TacticalRole role,
        Vector3 position,
        Vector2 facing,
        Vector3? velocity = null,
        PlayerAttributes? attributes = null) =>
        new()
        {
            Id = id,
            Team = team,
            ShirtNumber = id,
            Role = role,
            Position = position,
            Velocity = velocity ?? Vector3.Zero,
            FacingXZ = Vector2.Normalize(facing),
            Attributes = attributes ?? new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(role),
            LastCommand = FootballerCommand.Idle
        };

    [Fact]
    public void StandingTackleDuel_ProducesAllThreeOutcomes_AndFavoursSkillAndApproachAngle()
    {
        int frontCleanWins = 0;
        int frontSpills = 0;
        int frontMisses = 0;

        int rearCleanWins = 0;
        int rearSpills = 0;
        int rearMisses = 0;

        int sideSpills = 0;

        for (ulong seed = 1; seed <= 60; seed++)
        {
            // Case A: high-Tackling01 defender stepping in front-on against a low-Dribbling01 carrier.
            var frontCarrier = MakePlayer(
                11, TeamId.Home, TacticalRole.CenterBack,
                position: new Vector3(0f, 0f, 0f),
                facing: new Vector2(1f, 0f),
                velocity: new Vector3(3.0f, 0f, 0f),
                attributes: new PlayerAttributes { Dribbling01 = 0.55f, FirstTouch01 = 0.60f, AgilityTurnRate = 8.0f });
            frontCarrier.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(1f, 0f)
            };

            var frontTackler = MakePlayer(
                22, TeamId.Away, TacticalRole.CenterBack,
                position: new Vector3(0.90f, 0f, 0f),
                facing: new Vector2(-1f, 0f),
                velocity: new Vector3(-2.5f, 0f, 0f),
                attributes: new PlayerAttributes { Tackling01 = 0.92f, Strength01 = 0.88f });
            frontTackler.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(-1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(-1f, 0f),
                RequestTackle = true
            };

            var frontBall = new BallState
            {
                Position = new Vector3(0.45f, BallGeometry.DefaultRadius, 0f),
                Velocity = new Vector3(3.0f, 0f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = frontCarrier.Id
            };

            var execFront = new FootballerExecutionSystem(Pitch);
            execFront.UpdateLocomotionAndContacts(
                new[] { frontCarrier, frontTackler }, frontBall, new SeededRandom(seed), Dt, tick: 1);

            if (frontTackler.LastExecutionDiagnostic == "TackleWonBall!") frontCleanWins++;
            else if (frontTackler.LastExecutionDiagnostic == "TackleSpill") frontSpills++;
            else if (frontTackler.LastExecutionDiagnostic == "TackleMissed") frontMisses++;

            // Case B: high-Dribbling01 winger attacked from behind/side by an average tackler.
            var rearCarrier = MakePlayer(
                7, TeamId.Home, TacticalRole.Winger,
                position: new Vector3(0f, 0f, 0f),
                facing: new Vector2(1f, 0f),
                velocity: new Vector3(3.2f, 0f, 0f),
                attributes: new PlayerAttributes { Dribbling01 = 0.94f, FirstTouch01 = 0.90f, AgilityTurnRate = 10.8f });
            rearCarrier.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(1f, 0f)
            };

            var rearTackler = MakePlayer(
                14, TeamId.Away, TacticalRole.FullBack,
                position: new Vector3(-0.60f, 0f, 0.20f),
                facing: new Vector2(1f, 0f),
                velocity: new Vector3(3.5f, 0f, 0f),
                attributes: new PlayerAttributes { Tackling01 = 0.68f });
            rearTackler.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(1f, 0f),
                RequestTackle = true
            };

            var rearBall = new BallState
            {
                Position = new Vector3(0.42f, BallGeometry.DefaultRadius, 0f),
                Velocity = new Vector3(3.2f, 0f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = rearCarrier.Id
            };

            var execRear = new FootballerExecutionSystem(Pitch);
            execRear.UpdateLocomotionAndContacts(
                new[] { rearCarrier, rearTackler }, rearBall, new SeededRandom(seed), Dt, tick: 1);

            if (rearTackler.LastExecutionDiagnostic == "TackleWonBall!")
            {
                rearCleanWins++;
            }
            else if (rearTackler.LastExecutionDiagnostic == "TackleSpill")
            {
                rearSpills++;
                BallContactEvent spillEvent = Assert.Single(execRear.ContactEvents);
                Assert.True(spillEvent.IsSpill);
                var tracker = new BallPossessionTracker();
                tracker.Update(new[] { rearCarrier, rearTackler }, rearBall, execRear.ContactEvents, Dt);
                Assert.Equal(BallControlState.Loose, tracker.Current.State);
            }
            else if (rearTackler.LastExecutionDiagnostic == "TackleMissed")
            {
                rearMisses++;
                Assert.True(rearTackler.TackleRecoveryTimer >= 0.35f,
                    $"missed lunge must impose >= 0.35 s recovery, got {rearTackler.TackleRecoveryTimer:F2}s");
                Assert.Equal(0f, rearCarrier.KickRecoveryTimer);
                Assert.Contains(execRear.ContactAttempts,
                    a => a.PlayerId == rearTackler.Id && a.Reason == ContactRejectionReason.TackleMissed && !a.Executed);
            }

            // Case C: balanced side-on matchup (equal default attributes) exercises the Spill band.
            var sideCarrier = MakePlayer(
                8, TeamId.Home, TacticalRole.CentralMidfielder,
                position: new Vector3(0f, 0f, 0f),
                facing: new Vector2(1f, 0f),
                velocity: new Vector3(3.0f, 0f, 0f));
            sideCarrier.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(1f, 0f)
            };

            var sideTackler = MakePlayer(
                18, TeamId.Away, TacticalRole.CentralMidfielder,
                position: new Vector3(0.20f, 0f, 0.85f),
                facing: new Vector2(0f, -1f),
                velocity: new Vector3(3.0f, 0f, -1.0f));
            sideTackler.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(0f, -1f),
                DesiredFacingDirectionXZ = new Vector2(0f, -1f),
                RequestTackle = true
            };

            var sideBall = new BallState
            {
                Position = new Vector3(0.42f, BallGeometry.DefaultRadius, 0f),
                Velocity = new Vector3(3.0f, 0f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = sideCarrier.Id
            };

            var execSide = new FootballerExecutionSystem(Pitch);
            execSide.UpdateLocomotionAndContacts(
                new[] { sideCarrier, sideTackler }, sideBall, new SeededRandom(seed), Dt, tick: 1);

            if (sideTackler.LastExecutionDiagnostic == "TackleSpill")
            {
                sideSpills++;
                BallContactEvent spillEvent = Assert.Single(execSide.ContactEvents);
                Assert.True(spillEvent.IsSpill);
                var tracker = new BallPossessionTracker();
                tracker.Update(new[] { sideCarrier, sideTackler }, sideBall, execSide.ContactEvents, Dt);
                Assert.Equal(BallControlState.Loose, tracker.Current.State);
            }
        }

        Assert.True(frontCleanWins >= 45, $"front high-Tackling defender should win cleanly often ({frontCleanWins}/60)");
        Assert.True(rearMisses >= 25, $"rear tackle on elite dribbler should miss lunge often ({rearMisses}/60)");
        Assert.True(frontCleanWins > rearCleanWins,
            $"front clean wins ({frontCleanWins}) must exceed rear clean wins ({rearCleanWins})");
        Assert.True(frontSpills + rearSpills + sideSpills > 0, "expected at least one TackleSpill across 180 duels");
    }

    [Fact]
    public void RearHemisphereShieldBall_ProtectsPossessionAgainstSingleTrailingTackler()
    {
        int resisted = 0;
        int cleanLosses = 0;

        for (ulong seed = 1; seed <= 50; seed++)
        {
            var carrier = MakePlayer(
                9, TeamId.Home, TacticalRole.Striker,
                position: new Vector3(0f, 0f, 0f),
                facing: new Vector2(1f, 0f),
                velocity: new Vector3(1.5f, 0f, 0f));
            carrier.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(1f, 0f),
                ShieldBall = true
            };

            // Trailing defender directly behind the carrier's back (~175 deg).
            var tackler = MakePlayer(
                15, TeamId.Away, TacticalRole.CenterBack,
                position: new Vector3(-0.75f, 0f, 0.05f),
                facing: new Vector2(1f, 0f),
                velocity: new Vector3(2.0f, 0f, 0f));
            tackler.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(1f, 0f),
                RequestTackle = true
            };

            var ball = new BallState
            {
                Position = new Vector3(0.40f, BallGeometry.DefaultRadius, 0f),
                Velocity = new Vector3(1.5f, 0f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = carrier.Id
            };

            var exec = new FootballerExecutionSystem(Pitch);
            exec.UpdateLocomotionAndContacts(
                new[] { carrier, tackler }, ball, new SeededRandom(seed), Dt, tick: 1);

            if (tackler.LastExecutionDiagnostic == "TackleWonBall!")
                cleanLosses++;
            else
                resisted++;
        }

        Assert.True(resisted >= 40,
            $"shielding carrier with body between ball and trailing tackler must resist most tackles (resisted={resisted}/50, cleanLosses={cleanLosses}/50)");
    }

    [Fact]
    public void ScoutingReport_QuantisesDuelAttributesIntoBands_WithoutLeakingRawValues()
    {
        var player = MakePlayer(
            7, TeamId.Away, TacticalRole.Winger, Vector3.Zero, new Vector2(1f, 0f),
            attributes: new PlayerAttributes { Tackling01 = 0.63f, Dribbling01 = 0.91f });

        ScoutingReport report = ScoutingReport.FromSquad(new[] { player });
        CapabilityEstimate estimate = report.Get(7);

        Assert.True(estimate.IsScouted);
        Assert.NotEqual(player.Attributes.Tackling01, estimate.Tackling01);
        Assert.NotEqual(player.Attributes.Dribbling01, estimate.Dribbling01);
        Assert.Equal(0.65f, estimate.Tackling01, precision: 3);
        Assert.Equal(0.90f, estimate.Dribbling01, precision: 3);
        Assert.Equal(0.80f, CapabilityEstimate.Generic.Tackling01, precision: 3);
        Assert.Equal(0.80f, CapabilityEstimate.Generic.Dribbling01, precision: 3);
    }

    [Fact]
    public void OffBallDefensiveJockey_TurnsAndReversesFaster_AndHumanFacesBallAutomatically()
    {
        // Measure turn rate over 3 ticks with ShieldBall off-ball (jockey) vs plain jog.
        float TurnProgress(bool jockey)
        {
            var defender = MakePlayer(
                2, TeamId.Home, TacticalRole.FullBack, Vector3.Zero, new Vector2(1f, 0f));
            defender.LastCommand = FootballerCommand.Idle with
            {
                DesiredFacingDirectionXZ = new Vector2(0f, 1f),
                ShieldBall = jockey
            };
            var ball = new BallState { Position = new Vector3(10f, BallGeometry.DefaultRadius, 10f) };
            var exec = new FootballerExecutionSystem(Pitch);
            for (int tick = 1; tick <= 3; tick++)
                exec.UpdateLocomotionAndContacts(new[] { defender }, ball, new SeededRandom(1), Dt, tick: tick);
            return defender.FacingXZ.Y;
        }

        float jockeyTurn = TurnProgress(jockey: true);
        float plainTurn = TurnProgress(jockey: false);
        Assert.True(jockeyTurn > plainTurn,
            $"off-ball jockey must turn faster toward desired facing (jockey={jockeyTurn:F3} vs plain={plainTurn:F3})");

        // Verify HumanInputController squares facing toward the ball when holding Shield off-ball.
        var human = new HumanInputController(preMatchDesignatedPlayerId: 2)
        {
            MoveStickXZ = new Vector2(-1f, 0f), // backpedalling left
            ShieldHeld = true
        };
        var obs = new FootballerObservation
        {
            SelfId = 2,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.FullBack,
            SelfPosition = Vector3.Zero,
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(-1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 0f,
            PerceivedBallPosition = new Vector3(6f, BallGeometry.DefaultRadius, 0f),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Away,
            BallLastTouchedByPlayerId = 19,
            BallLastTouchedByTeam = TeamId.Away,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = 19,
            TacticalAnchorPosition = Vector3.Zero,
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 10f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 60,
            VisiblePlayers = Array.Empty<PerceivedEntity>(),
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes()
        };

        FootballerCommand cmd = human.Decide(obs, Dt);
        Assert.True(cmd.ShieldBall);
        Assert.True(cmd.DesiredMoveDirectionXZ.X < -0.9f, "human should still move along stick while jockeying");
        Assert.True(cmd.DesiredFacingDirectionXZ.X > 0.9f,
            $"human off-ball jockey must face the ball (+X), got ({cmd.DesiredFacingDirectionXZ.X:F2},{cmd.DesiredFacingDirectionXZ.Y:F2})");
    }

    [Fact]
    public void TackleSpill_ClearsControlLock_SoBystanderCanClaimLooseBallImmediately()
    {
        // First give carrier a fresh dribble touch to arm _controlLockSeconds, then trigger a contested spill,
        // and verify a third player standing on the spilled ball can collect it on the very next tick.
        var carrier = MakePlayer(
            7, TeamId.Home, TacticalRole.Winger, Vector3.Zero, new Vector2(1f, 0f),
            velocity: new Vector3(1.5f, 0f, 0f),
            attributes: new PlayerAttributes { Dribbling01 = 0.80f, Strength01 = 0.78f, Balance01 = 0.80f });
        var tackler = MakePlayer(
            14, TeamId.Away, TacticalRole.CenterBack, new Vector3(0.95f, 0f, 0f), new Vector2(-1f, 0f),
            velocity: new Vector3(-2.5f, 0f, 0f),
            attributes: new PlayerAttributes { Tackling01 = 0.78f, Strength01 = 0.78f, Balance01 = 0.80f });
        var scavenger = MakePlayer(
            18, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(10f, 0f, 10f), new Vector2(-1f, 0f));

        bool verifiedSpillPickup = false;
        for (ulong seed = 1; seed <= 80; seed++)
        {
            carrier.Position = Vector3.Zero;
            carrier.Velocity = new Vector3(1.5f, 0f, 0f);
            carrier.Balance01 = 1f;
            carrier.KickRecoveryTimer = 0f;
            carrier.DribbleTouchTimer = 0f;
            carrier.LastCommand = FootballerCommand.Idle with { DesiredMoveDirectionXZ = new Vector2(1f, 0f) };

            tackler.Position = new Vector3(0.95f, 0f, 0f);
            tackler.Velocity = new Vector3(-2.5f, 0f, 0f);
            tackler.Balance01 = 1f;
            tackler.TackleRecoveryTimer = 0f;
            tackler.KickRecoveryTimer = 0f;
            tackler.LastCommand = FootballerCommand.Idle;

            scavenger.Position = new Vector3(10f, 0f, 10f);
            scavenger.LastCommand = FootballerCommand.Idle;

            var ball = new BallState
            {
                Position = new Vector3(0.42f, BallGeometry.DefaultRadius, 0f),
                Velocity = new Vector3(1.5f, 0f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = carrier.Id
            };

            var exec = new FootballerExecutionSystem(Pitch);
            // Tick 1: carrier plain touch arms _controlLockSeconds = 0.15 s for player #7.
            exec.UpdateLocomotionAndContacts(new[] { carrier, tackler, scavenger }, ball, new SeededRandom(seed), Dt, tick: 1);

            // Tick 2: tackler executes standing tackle -> search for a Spill seed.
            tackler.LastCommand = FootballerCommand.Idle with
            {
                DesiredFacingDirectionXZ = new Vector2(-1f, 0f),
                RequestTackle = true
            };
            exec.UpdateLocomotionAndContacts(new[] { carrier, tackler, scavenger }, ball, new SeededRandom(seed + 1000), Dt, tick: 2);
            if (tackler.LastExecutionDiagnostic != "TackleSpill") continue;

            // Tick 3 (still inside old 0.15 s control lock window): place scavenger right on the loose ball
            // with a plain touch (no tackle/kick) — he must collect it immediately because Spill cleared the lock.
            tackler.LastCommand = FootballerCommand.Idle;
            scavenger.Position = new Vector3(ball.Position.X - 0.15f, 0f, ball.Position.Z);
            scavenger.FacingXZ = new Vector2(1f, 0f);
            scavenger.LastCommand = FootballerCommand.Idle with { DesiredMoveDirectionXZ = new Vector2(1f, 0f) };

            exec.UpdateLocomotionAndContacts(new[] { carrier, tackler, scavenger }, ball, new SeededRandom(seed + 2000), Dt, tick: 3);
            Assert.Equal(scavenger.Id, ball.LastTouchedByPlayerId);
            verifiedSpillPickup = true;
            break;
        }

        Assert.True(verifiedSpillPickup, "Must find a Spill seed and verify immediate plain-touch pickup after clearing control lock");
    }
}
