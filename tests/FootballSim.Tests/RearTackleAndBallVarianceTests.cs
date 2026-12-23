using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Phase 2 (ai97-rs1) tests: rear-tackle body occlusion and kick-release priority,
/// outer-shell ball-line gaps / glancing deflections, goalkeeper fingertip &amp; parry variance,
/// and graded outer-edge lane risk in <see cref="PassSuccessModel"/>.
/// </summary>
public sealed class RearTackleAndBallVarianceTests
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
    public void TrailingDefender_CannotSnatchBallCleanly_WhenCarrierReleasesShot()
    {
        int shotsReleased = 0;
        int rearFouls = 0;
        int cleanRearSnatches = 0;

        for (ulong seed = 1; seed <= 40; seed++)
        {
            var shooter = MakePlayer(
                9, TeamId.Home, TacticalRole.Striker,
                position: new Vector3(36f, 0f, 0f),
                facing: new Vector2(1f, 0f),
                velocity: new Vector3(5.2f, 0f, 0f),
                attributes: new PlayerAttributes { Dribbling01 = 0.72f, Balance01 = 0.72f });
            shooter.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(1f, 0f),
                KickType = KickIntentType.Shot,
                KickAimDirectionXZ = new Vector3(1f, 0f, 0f),
                KickPower01 = 0.78f
            };

            var trailingDefender = MakePlayer(
                24, TeamId.Away, TacticalRole.CenterBack,
                position: new Vector3(35.15f, 0f, 0.05f),
                facing: new Vector2(1f, 0f),
                velocity: new Vector3(5.8f, 0f, 0f),
                attributes: new PlayerAttributes { Tackling01 = 0.85f, Strength01 = 0.85f, Balance01 = 0.80f });
            trailingDefender.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(1f, 0f),
                RequestTackle = true
            };

            var ball = new BallState
            {
                Position = new Vector3(36.42f, BallGeometry.DefaultRadius, 0f),
                Velocity = new Vector3(5.2f, 0f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = shooter.Id
            };

            bool foulTriggered = false;
            var exec = new FootballerExecutionSystem(Pitch);
            exec.UpdateLocomotionAndContacts(
                new[] { shooter, trailingDefender },
                ball,
                new SeededRandom(seed),
                Dt,
                tick: 1,
                onTackleContactCallback: (_, _, _, severity) =>
                {
                    if (severity >= 0.72f)
                    {
                        foulTriggered = true;
                        return true;
                    }
                    return false;
                });

            if (foulTriggered)
                rearFouls++;
            else if (ball.LastTouchedByPlayerId == shooter.Id && ball.Velocity.X > 14.0f)
                shotsReleased++;
            else if (trailingDefender.LastExecutionDiagnostic == "TackleWonBall!")
                cleanRearSnatches++;
        }

        Assert.Equal(0, cleanRearSnatches);
        Assert.True(shotsReleased + rearFouls >= 38,
            $"Carrier should release the shot or win a foul from behind (shots={shotsReleased}, fouls={rearFouls}, snatches={cleanRearSnatches}).");
    }

    [Fact]
    public void LungingRearTackle_ThroughCarriersBack_CrossesFoulThresholdOrMisses()
    {
        int fouls = 0;
        int misses = 0;
        int cleanRearWins = 0;

        for (ulong seed = 101; seed <= 160; seed++)
        {
            var carrier = MakePlayer(
                10, TeamId.Home, TacticalRole.Striker,
                position: new Vector3(10f, 0f, 0f),
                facing: new Vector2(1f, 0f),
                velocity: new Vector3(4.5f, 0f, 0f),
                attributes: new PlayerAttributes { Dribbling01 = 0.72f, Balance01 = 0.75f, Strength01 = 0.70f });
            carrier.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(1f, 0f)
            };

            var chaser = MakePlayer(
                25, TeamId.Away, TacticalRole.CenterBack,
                position: new Vector3(9.45f, 0f, 0f),
                facing: new Vector2(1f, 0f),
                velocity: new Vector3(6.2f, 0f, 0f),
                attributes: new PlayerAttributes { Tackling01 = 0.78f, Strength01 = 0.80f, Balance01 = 0.78f });
            chaser.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(1f, 0f),
                RequestTackle = true
            };

            var ball = new BallState
            {
                Position = new Vector3(10.42f, BallGeometry.DefaultRadius, 0f),
                Velocity = new Vector3(4.5f, 0f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = carrier.Id
            };

            bool foulTriggered = false;
            var exec = new FootballerExecutionSystem(Pitch);
            exec.UpdateLocomotionAndContacts(
                new[] { carrier, chaser },
                ball,
                new SeededRandom(seed),
                Dt,
                tick: 1,
                onTackleContactCallback: (_, _, _, severity) =>
                {
                    if (severity >= 0.72f)
                    {
                        foulTriggered = true;
                        return true;
                    }
                    return false;
                });

            if (foulTriggered) fouls++;
            else if (chaser.LastExecutionDiagnostic == "TackleMissed") misses++;
            else if (chaser.LastExecutionDiagnostic == "TackleWonBall!") cleanRearWins++;
        }

        Assert.True(fouls > 0, $"Expected lunging rear tackles at pace to trigger fouls (>= 0.72 severity), got {fouls}.");
        Assert.True(cleanRearWins <= 6, $"Clean ball-first snatches straight through a carrier's back should be rare, got {cleanRearWins}/60.");
        Assert.True(fouls + misses >= 45, $"Expected majority of rear lunges to foul or miss (fouls={fouls}, misses={misses}, wins={cleanRearWins}).");
    }

    [Fact]
    public void FrontOnDefender_CanStillTackleOrDispossessNormally()
    {
        int defenderWinsOrSpills = 0;

        for (ulong seed = 1; seed <= 40; seed++)
        {
            var carrier = MakePlayer(
                11, TeamId.Home, TacticalRole.Striker,
                position: new Vector3(20f, 0f, 0f),
                facing: new Vector2(1f, 0f),
                velocity: new Vector3(3.5f, 0f, 0f),
                attributes: new PlayerAttributes { Dribbling01 = 0.65f, Balance01 = 0.65f });
            carrier.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(1f, 0f),
                KickType = KickIntentType.Shot,
                KickAimDirectionXZ = new Vector3(1f, 0f, 0f),
                KickPower01 = 0.75f
            };

            var frontDefender = MakePlayer(
                26, TeamId.Away, TacticalRole.CenterBack,
                position: new Vector3(20.85f, 0f, 0f),
                facing: new Vector2(-1f, 0f),
                velocity: new Vector3(-2.5f, 0f, 0f),
                attributes: new PlayerAttributes { Tackling01 = 0.90f, Strength01 = 0.88f, Balance01 = 0.88f });
            frontDefender.LastCommand = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = new Vector2(-1f, 0f),
                DesiredFacingDirectionXZ = new Vector2(-1f, 0f),
                RequestTackle = true
            };

            var ball = new BallState
            {
                Position = new Vector3(20.42f, BallGeometry.DefaultRadius, 0f),
                Velocity = new Vector3(3.5f, 0f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = carrier.Id
            };

            var exec = new FootballerExecutionSystem(Pitch);
            exec.UpdateLocomotionAndContacts(
                new[] { carrier, frontDefender },
                ball,
                new SeededRandom(seed),
                Dt,
                tick: 1);

            if (frontDefender.LastExecutionDiagnostic is "TackleWonBall!" or "TackleSpill")
                defenderWinsOrSpills++;
        }

        Assert.True(defenderWinsOrSpills >= 15,
            $"A front-on defender stepping into the ball should still win/spill tackles cleanly (got {defenderWinsOrSpills}/40).");
    }

    [Fact]
    public void FastShot_OuterShellReach_ProducesMixOfBlocksDeflectionsAndPassThroughs_Deterministically()
    {
        int fullBlocks = 0;
        int glancingDeflections = 0;
        int passThroughs = 0;
        var diags = new HashSet<string>();

        for (ulong seed = 1; seed <= 120; seed++)
        {
            var defender = MakePlayer(
                22, TeamId.Away, TacticalRole.CenterBack,
                position: new Vector3(38f, 0f, 0.56f),
                facing: new Vector2(-1f, 0f),
                attributes: new PlayerAttributes { Tackling01 = 0.65f, AgilityTurnRate = 8.0f });
            defender.LastCommand = FootballerCommand.Idle with { DesiredFacingDirectionXZ = new Vector2(-1f, 0f) };

            var ball = new BallState
            {
                Position = new Vector3(38f, 0.35f, 0f),
                Velocity = new Vector3(24f, 0.5f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 9,
                LastPlay = new BallLastPlay(BallContactKind.Kick, KickIntentType.Shot, 9, TeamId.Home)
            };

            var exec = new FootballerExecutionSystem(Pitch);
            exec.UpdateLocomotionAndContacts(new[] { defender }, ball, new SeededRandom(seed), Dt, tick: 1);

            diags.Add(defender.LastExecutionDiagnostic ?? "<null>");
            if (defender.LastExecutionDiagnostic == "ReflexShotBlock")
                fullBlocks++;
            else if (defender.LastExecutionDiagnostic == "GlancingDeflection")
                glancingDeflections++;
            else if (ball.LastTouchedByPlayerId == 9 && ball.Velocity.X > 20f)
                passThroughs++;
        }

        Assert.True(fullBlocks > 10, $"Expected full reflex blocks across seeds, got {fullBlocks} (glancing={glancingDeflections}, passThrough={passThroughs}, diags={string.Join(",", diags)}).");
        Assert.True(glancingDeflections > 5, $"Expected glancing deflections across seeds, got {glancingDeflections}.");
        Assert.True(passThroughs > 5, $"Expected outer-shell pass-throughs across seeds, got {passThroughs}.");

        // Bit-for-bit determinism check for the same seed.
        BallState RunSingle(ulong s)
        {
            var def = MakePlayer(
                22, TeamId.Away, TacticalRole.CenterBack,
                position: new Vector3(38f, 0f, 0.56f),
                facing: new Vector2(-1f, 0f),
                attributes: new PlayerAttributes { Tackling01 = 0.65f, AgilityTurnRate = 8.0f });
            def.LastCommand = FootballerCommand.Idle with { DesiredFacingDirectionXZ = new Vector2(-1f, 0f) };
            var b = new BallState
            {
                Position = new Vector3(38f, 0.35f, 0f),
                Velocity = new Vector3(24f, 0.5f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 9,
                LastPlay = new BallLastPlay(BallContactKind.Kick, KickIntentType.Shot, 9, TeamId.Home)
            };
            new FootballerExecutionSystem(Pitch).UpdateLocomotionAndContacts(new[] { def }, b, new SeededRandom(s), Dt, tick: 1);
            return b;
        }

        BallState runA = RunSingle(42);
        BallState runB = RunSingle(42);
        Assert.Equal(runA.Velocity, runB.Velocity);
        Assert.Equal(runA.Position, runB.Position);
        Assert.Equal(runA.LastTouchedByPlayerId, runB.LastTouchedByPlayerId);
    }

    [Fact]
    public void Goalkeeper_OuterFingertipAndReflexParry_HaveSeededVarianceAndStaySafe()
    {
        int parries = 0;
        int fingertips = 0;
        int beaten = 0;
        var parryAngles = new HashSet<int>();

        for (ulong seed = 1; seed <= 120; seed++)
        {
            var gk = MakePlayer(
                1, TeamId.Away, TacticalRole.Goalkeeper,
                position: new Vector3(50.5f, 0f, 0f),
                facing: new Vector2(-1f, 0f),
                attributes: new PlayerAttributes { GoalkeepingReflex01 = 0.72f, ReachRadius = 0.78f });
            gk.IsDiving = true;
            gk.DribbleTouchTimer = 0.25f;

            float reach = BallContactRules.KeeperShotSaveReach(
                gk.Attributes.ReachRadius, gk.IsDiving, gk.Attributes.GoalkeepingReflex01, 24f, 0.9f, gk.Attributes.HeightMeters);

            // Place shot at 92% of keeper save reach.
            var ball = new BallState
            {
                Position = new Vector3(50.5f, 0.9f, reach * 0.92f),
                Velocity = new Vector3(24f, 0.2f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 9,
                LastPlay = new BallLastPlay(BallContactKind.Kick, KickIntentType.Shot, 9, TeamId.Home)
            };

            var exec = new FootballerExecutionSystem(Pitch);
            exec.UpdateLocomotionAndContacts(new[] { gk }, ball, new SeededRandom(seed), Dt, tick: 1);

            if (gk.LastExecutionDiagnostic == "GK:ReflexParry")
            {
                parries++;
                // F02 own-goal safety: parry must always move away from own goal (+52.5 => negative X).
                Assert.True(ball.Velocity.X < 0f, $"GK parry must stay outward away from own goal, got Vx={ball.Velocity.X:F2}.");
                parryAngles.Add((int)MathF.Round(MathF.Atan2(ball.Velocity.Z, ball.Velocity.X) * 180f / MathF.PI));
            }
            else if (gk.LastExecutionDiagnostic == "GK:FingertipDeflection")
            {
                fingertips++;
            }
            else if (ball.LastTouchedByPlayerId == 9)
            {
                beaten++;
            }
        }

        Assert.True(parries > 10, $"Expected clean reflex parries at outer reach, got {parries}.");
        Assert.True(fingertips > 5, $"Expected glancing fingertip deflections at outer reach, got {fingertips}.");
        Assert.True(beaten > 5, $"Expected keeper occasionally narrowly beaten at 92% reach, got {beaten}.");
        Assert.True(parryAngles.Count >= 4, $"Expected seeded angular variance on GK reflex parries, got only {parryAngles.Count} distinct degree buckets.");
    }

    [Theory]
    [InlineData(1f)]
    [InlineData(-1f)]
    public void Goalkeeper_FingertipDeflection_AlwaysBendsOutward_OnBothGoals(float shotDirX)
    {
        int fingertipsPositiveZ = 0;
        int fingertipsNegativeZ = 0;
        TeamId gkTeam = shotDirX > 0f ? TeamId.Away : TeamId.Home;
        TeamId shooterTeam = shotDirX > 0f ? TeamId.Home : TeamId.Away;
        float gkX = shotDirX > 0f ? 50.5f : -50.5f;

        foreach (float zSign in new[] { 1f, -1f })
        {
            for (ulong seed = 1; seed <= 120; seed++)
            {
                var gk = MakePlayer(
                    1, gkTeam, TacticalRole.Goalkeeper,
                    position: new Vector3(gkX, 0f, 0f),
                    facing: new Vector2(-shotDirX, 0f),
                    attributes: new PlayerAttributes { GoalkeepingReflex01 = 0.72f, ReachRadius = 0.78f });
                gk.IsDiving = true;
                gk.DribbleTouchTimer = 0.25f;

                float reach = BallContactRules.KeeperShotSaveReach(
                    gk.Attributes.ReachRadius, gk.IsDiving, gk.Attributes.GoalkeepingReflex01, 24f, 0.9f, gk.Attributes.HeightMeters);

                var ball = new BallState
                {
                    Position = new Vector3(gkX, 0.9f, zSign * reach * 0.92f),
                    Velocity = new Vector3(shotDirX * 24f, 0.2f, 0f),
                    LastTouchedByTeam = shooterTeam,
                    LastTouchedByPlayerId = 9,
                    LastPlay = new BallLastPlay(BallContactKind.Kick, KickIntentType.Shot, 9, shooterTeam)
                };

                var exec = new FootballerExecutionSystem(Pitch);
                exec.UpdateLocomotionAndContacts(new[] { gk }, ball, new SeededRandom(seed), Dt, tick: 1);

                if (gk.LastExecutionDiagnostic == "GK:FingertipDeflection")
                {
                    if (zSign > 0f)
                    {
                        fingertipsPositiveZ++;
                        Assert.True(ball.Velocity.Z > 0f, $"Fingertip deflection on +Z side (shotDirX={shotDirX}) must bend outward (+Z), got Vz={ball.Velocity.Z:F2}.");
                    }
                    else
                    {
                        fingertipsNegativeZ++;
                        Assert.True(ball.Velocity.Z < 0f, $"Fingertip deflection on -Z side (shotDirX={shotDirX}) must bend outward (-Z), got Vz={ball.Velocity.Z:F2}.");
                    }
                }
            }
        }

        Assert.True(fingertipsPositiveZ > 5, $"Expected outward fingertip deflections on +Z side (shotDirX={shotDirX}), got {fingertipsPositiveZ}.");
        Assert.True(fingertipsNegativeZ > 5, $"Expected outward fingertip deflections on -Z side (shotDirX={shotDirX}), got {fingertipsNegativeZ}.");
    }

    [Fact]
    public void PassSuccessModel_SoftensOuterEdgeCorridor_WhileKeepingCoreBlocksCapped()
    {
        var planner = new PassPlanner(Pitch);
        var model = new PassSuccessModel(planner);

        Vector2 from = new(0f, 0f);
        Vector2 to = new(16f, 0f);
        PassPlan plan = planner.PlanGroundPass(from, 2, to, Vector2.Zero, 8.2f);

        PerceivedEntity receiver = new(
            PlayerId: 2,
            Team: TeamId.Home,
            Role: TacticalRole.CentralMidfielder,
            EstimatedPosition: new Vector3(to.X, 0f, to.Y),
            EstimatedVelocity: Vector3.Zero,
            Confidence01: 1f);

        PerceivedEntity MakeOpponent(float zOffset) => new(
            PlayerId: 14,
            Team: TeamId.Away,
            Role: TacticalRole.CentralMidfielder,
            EstimatedPosition: new Vector3(8f, 0f, zOffset),
            EstimatedVelocity: Vector3.Zero,
            Confidence01: 1f);

        FootballerObservation MakeObs(PerceivedEntity opp) => new()
        {
            SelfId = 1,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.CentralMidfielder,
            SelfPosition = new Vector3(from.X, 0f, from.Y),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = Vector2.UnitX,
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 0.85f,
            PerceivedBallPosition = new Vector3(from.X, BallGeometry.DefaultRadius, from.Y),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = 1,
            TacticalAnchorPosition = new Vector3(from.X, 0f, from.Y),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 10f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            VisiblePlayers = new[] { receiver, opp },
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes()
        };

        // Core block (0.20 m off the line): remains strictly capped at BlockedLaneCompletionCap01 (0.05).
        PassSuccessTerms coreTerms = model.Estimate(MakeObs(MakeOpponent(0.20f)), receiver, plan, laneClearance01: 1f);
        Assert.True(coreTerms.LaneBlocked);
        Assert.True(coreTerms.CompletionProbability01 <= PassSuccessModel.BlockedLaneCompletionCap01 + 1e-4f,
            $"Core head-on block must stay capped at {PassSuccessModel.BlockedLaneCompletionCap01:F2}, got {coreTerms.CompletionProbability01:F3}.");

        // Outer-edge graze (1.12 m off the line, near the 1.22 m step-in edge): graded above 0.05, up to OuterEdgeBlockedLaneCap01.
        PassSuccessTerms edgeTerms = model.Estimate(MakeObs(MakeOpponent(1.12f)), receiver, plan, laneClearance01: 1f);
        Assert.True(edgeTerms.LaneBlocked);
        Assert.True(edgeTerms.CompletionProbability01 > PassSuccessModel.BlockedLaneCompletionCap01 + 0.02f,
            $"Outer-edge corridor graze should be graded above {PassSuccessModel.BlockedLaneCompletionCap01:F2}, got {edgeTerms.CompletionProbability01:F3}.");
        Assert.True(edgeTerms.CompletionProbability01 <= PassSuccessModel.OuterEdgeBlockedLaneCap01 + 1e-4f);
    }
}
