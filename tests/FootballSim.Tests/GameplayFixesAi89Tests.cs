using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Unit tests for Gameplay &amp; AI Fixes Plan (<c>ai88-rs1</c> → <c>ai89-rs1</c>).
/// Phase 2: in-box finishing, open-goal rebounds, first-touch shots, and commitment bypass.
/// </summary>
public sealed class GameplayFixesAi89Tests
{
    private const int CarrierId = 9;
    private const int SupportMateId = 8;
    private const int DefenderId = 15;
    private const int KeeperId = 50;

    private static readonly PitchDimensions Pitch = new();
    private static readonly Vector3 GoalCentre = new(Pitch.HalfLength, 0f, 0f);
    private static readonly Vector3 OwnGoalCentre = new(-Pitch.HalfLength, 0f, 0f);
    private static readonly TeamCallContext ManOnCall = new(TeamCallKind.ManOn, SupportMateId, 0, TeamCallKind.None);

    /// <summary>
    /// Phase 2: GK displaced wide/forward after a parry, carrier at 8 m with a trailing defender and an open
    /// backward outlet + ManOn call must select ShootAtGoal over recycling backward.
    /// </summary>
    [Fact]
    public void ReboundWithDisplacedKeeper_InBox_AlwaysChoosesShotOverBackwardPass()
    {
        Vector2 carrierXZ = new(Pitch.HalfLength - 8f, 1.0f);
        // GK parried and is stranded forward/wide (not goal-side of shooter and wide of the posts).
        PerceivedEntity displacedKeeper = Opponent(KeeperId, TacticalRole.Goalkeeper, new Vector2(Pitch.HalfLength - 9.5f, 4.5f));
        // Trailing defender right behind/offset from the shooter.
        PerceivedEntity trailingDefender = Opponent(DefenderId, TacticalRole.CenterBack, new Vector2(carrierXZ.X - 1.2f, carrierXZ.Y + 0.6f));
        // Wide-open backward outlet just outside the box.
        PerceivedEntity openBackwardMate = Mate(SupportMateId, new Vector2(carrierXZ.X - 9.0f, 0f));

        FootballerObservation obs = Observation(
            carrierXZ,
            calls: ManOnCall,
            tendencies: new PlayerTendencies(),
            visible: new[] { displacedKeeper, trailingDefender, openBackwardMate });

        CandidateGenerator generator = GenerateOnBall(obs);
        UtilityCandidate best = BestCandidate(generator);

        Assert.Equal(CandidateKind.Shot, best.Key.Kind);
        Assert.Equal("ShootAtGoal", best.ActionName);
        Assert.Equal(KickIntentType.Shot, best.Command.KickType);

        // Verify ManOn bounce bonus was not granted to the backward pass inside the box when a shot exists.
        FootballerObservation noCallObs = Observation(
            carrierXZ,
            calls: default,
            tendencies: new PlayerTendencies(),
            visible: new[] { displacedKeeper, trailingDefender, openBackwardMate });
        CandidateGenerator noCallGen = GenerateOnBall(noCallObs);

        float withCallBackPass = BestPassScore(generator, SupportMateId);
        float noCallBackPass = BestPassScore(noCallGen, SupportMateId);
        Assert.Equal(noCallBackPass, withCallBackPass, precision: 3);
    }

    /// <summary>
    /// Phase 2: a low-ShootingAppetite01 non-striker (full-back / defensive midfielder) at 7 m inside the box
    /// must not be penalized out of finishing an open chance.
    /// </summary>
    [Fact]
    public void NonStriker_InSixYardBox_TakesOpenShot()
    {
        Vector2 carrierXZ = new(Pitch.HalfLength - 7f, 0.5f);
        PerceivedEntity keeper = Opponent(KeeperId, TacticalRole.Goalkeeper, new Vector2(Pitch.HalfLength - 2.0f, -1.5f));
        PerceivedEntity openBackwardMate = Mate(SupportMateId, new Vector2(carrierXZ.X - 10f, -2f));

        var lowAppetite = new PlayerTendencies { ShootingAppetite01 = 0.15f };
        FootballerObservation obs = Observation(
            carrierXZ,
            calls: default,
            tendencies: lowAppetite,
            role: TacticalRole.FullBack,
            visible: new[] { keeper, openBackwardMate });

        CandidateGenerator generator = GenerateOnBall(obs);
        UtilityCandidate best = BestCandidate(generator);
        UtilityCandidate shot = FindCandidate(generator, CandidateKind.Shot);

        Assert.Equal(CandidateKind.Shot, best.Key.Kind);
        Assert.Equal("ShootAtGoal", best.ActionName);
        Assert.True(shot.Terms.Preference >= 0f,
            $"inside 11.5 m, low ShootingAppetite01 must be clamped to >= 0 preference, got {shot.Terms.Preference:F3}");
    }

    /// <summary>
    /// Phase 2: long-range covered shots at 20 m must remain disciplined and lose to a clean forward/open pass.
    /// </summary>
    [Fact]
    public void CoveredLongShot_20m_StillLosesToBetterPass()
    {
        Vector2 carrierXZ = new(Pitch.HalfLength - 20f, 0f);
        PerceivedEntity keeper = Opponent(KeeperId, TacticalRole.Goalkeeper, new Vector2(Pitch.HalfLength - 2.5f, 0f));
        // Two defenders in front of the carrier blocking the central/half-space shooting lanes.
        PerceivedEntity blocker1 = Opponent(DefenderId, TacticalRole.CenterBack, new Vector2(Pitch.HalfLength - 15f, -0.8f));
        PerceivedEntity blocker2 = Opponent(DefenderId + 1, TacticalRole.CenterBack, new Vector2(Pitch.HalfLength - 15f, 0.8f));
        // Open teammate in space in the right half-space.
        PerceivedEntity openMate = Mate(SupportMateId, new Vector2(Pitch.HalfLength - 14f, 11f));

        FootballerObservation obs = Observation(
            carrierXZ,
            calls: default,
            tendencies: new PlayerTendencies(),
            visible: new[] { keeper, blocker1, blocker2, openMate });

        CandidateGenerator generator = GenerateOnBall(obs);
        UtilityCandidate shot = FindCandidate(generator, CandidateKind.Shot);
        float passScore = BestPassScore(generator, SupportMateId);

        Assert.True(passScore > shot.UtilityScore,
            $"covered 20 m shot ({shot.UtilityScore:F2}) must lose to an open pass ({passScore:F2})");
    }

    /// <summary>
    /// Phase 2: on a loose ball inside the box within immediate strike distance, AddReceptionCandidates emits
    /// a FirstTimeReboundShot with KickIntentType.Shot, and IntentExecutor strips KickType on re-emission.
    /// </summary>
    [Fact]
    public void FirstTimeReboundShot_EmitsShotOnce_AndExecutorStripsKickOnReEmission()
    {
        Vector2 playerXZ = new(Pitch.HalfLength - 8f, 0f);
        Vector2 ballXZ = new(Pitch.HalfLength - 7.3f, 0f);
        PerceivedEntity displacedKeeper = Opponent(KeeperId, TacticalRole.Goalkeeper, new Vector2(Pitch.HalfLength - 10f, 4f));

        FootballerObservation obs = new()
        {
            SelfId = CarrierId,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.Striker,
            SelfPosition = new Vector3(playerXZ.X, 0f, playerXZ.Y),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(ballXZ.X, 0.11f, ballXZ.Y),
            PerceivedBallVelocity = new Vector3(-2.0f, 0f, 0f),
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = KeeperId,
            BallLastTouchedByTeam = TeamId.Away,
            BallControlState = BallControlState.Loose,
            BallControllingPlayerId = null,
            TacticalAnchorPosition = new Vector3(playerXZ.X, 0f, playerXZ.Y),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 20f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 500,
            VisiblePlayers = new[] { displacedKeeper },
            TeamProfile = new TeamTacticalProfile(),
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes()
        };

        var generator = new CandidateGenerator(Pitch);
        generator.Clear();
        generator.GenerateOffBallCandidates(
            obs, GoalCentre, OwnGoalCentre, ballXZ, isPrimaryBallResponder: true, offsideLineProjX: Pitch.HalfLength - 5f);

        UtilityCandidate reboundShot = FindCandidate(generator, CandidateKind.Shot);
        Assert.Equal("FirstTimeReboundShot", reboundShot.ActionName);
        Assert.Equal(KickIntentType.Shot, reboundShot.Command.KickType);

        // Verify Architecture Invariant #4: IntentExecutor strips one-shot kick on cadence re-emission.
        var executor = new IntentExecutor();
        executor.Set(new PlayerIntent(reboundShot.Key, reboundShot.ActionName, reboundShot.Command, StartTick: 500, ExpiryTick: 510)
        {
            OnBallAtDecision = false
        });
        Assert.True(executor.TryGetLiveCommand(500, onBallAtDecision: false, out FootballerCommand firstTick));
        Assert.Equal(KickIntentType.Shot, firstTick.KickType);
        Assert.True(executor.TryGetLiveCommand(501, onBallAtDecision: false, out FootballerCommand reEmitted));
        Assert.Equal(KickIntentType.None, reEmitted.KickType);
    }

    /// <summary>
    /// Phase 2: inside 12 m, a rebound strike is permitted once half of ShotRecoverySeconds has elapsed,
    /// while a zero-tick double-strike is still blocked.
    /// </summary>
    [Fact]
    public void CloseRangeRebound_PermittedAfterHalfCooldown_BlockedAtZeroTick()
    {
        Vector2 carrierXZ = new(Pitch.HalfLength - 8f, 0f);
        PerceivedEntity displacedKeeper = Opponent(KeeperId, TacticalRole.Goalkeeper, new Vector2(Pitch.HalfLength - 9.5f, 4f));
        FootballerObservation obs = Observation(carrierXZ, default, new PlayerTendencies(), visible: new[] { displacedKeeper });

        var generator = new CandidateGenerator(Pitch) { TimeOnBall = 0.2f };
        generator.NoteDecision(obs, new CandidateKey(CandidateKind.Shot, TargetTag: "goal"));

        // Immediately after a shot: still blocked (no zero-tick double-strike).
        generator.Clear();
        generator.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: Pitch.HalfLength - 5f);
        Assert.False(HasCandidate(generator, CandidateKind.Shot));

        // After 0.30 s (> half of 0.55 s): rebound inside 12 m is allowed.
        generator.TickTimers(0.30f);
        generator.Clear();
        generator.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: Pitch.HalfLength - 5f);
        Assert.True(HasCandidate(generator, CandidateKind.Shot));
    }

    private static CandidateGenerator GenerateOnBall(in FootballerObservation obs)
    {
        var generator = new CandidateGenerator(Pitch) { TimeOnBall = 0.6f };
        generator.Clear();
        generator.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: Pitch.HalfLength - 5f);
        return generator;
    }

    private static FootballerObservation Observation(
        Vector2 carrierXZ,
        TeamCallContext calls,
        PlayerTendencies tendencies,
        TacticalRole role = TacticalRole.Striker,
        PerceivedEntity[]? visible = null) => new()
    {
        Calls = calls,
        SelfId = CarrierId,
        SelfTeam = TeamId.Home,
        SelfRole = role,
        SelfPosition = new Vector3(carrierXZ.X, 0f, carrierXZ.Y),
        SelfVelocity = Vector3.Zero,
        SelfFacingXZ = new Vector2(1f, 0f),
        Stamina01 = 1f,
        AvailableToKick = true,
        ControlQuality01 = 1f,
        PerceivedBallPosition = new Vector3(carrierXZ.X + 0.4f, 0.11f, carrierXZ.Y),
        PerceivedBallVelocity = Vector3.Zero,
        PossessingTeam = TeamId.Home,
        BallLastTouchedByPlayerId = CarrierId,
        BallLastTouchedByTeam = TeamId.Home,
        BallControlState = BallControlState.Controlled,
        BallControllingPlayerId = CarrierId,
        TacticalAnchorPosition = new Vector3(carrierXZ.X, 0f, carrierXZ.Y),
        AttackingDirectionX = 1f,
        MatchTimeSeconds = 20f,
        CurrentMatchPhase = MatchPhase.FirstHalf,
        IsSetPieceTaker = false,
        Tick = 500,
        VisiblePlayers = visible ?? Array.Empty<PerceivedEntity>(),
        TeamProfile = new TeamTacticalProfile(),
        SelfTendencies = tendencies,
        SelfAttributes = new PlayerAttributes()
    };

    private static PerceivedEntity Mate(int id, Vector2 position, Vector2 velocity = default) => new(
        id, TeamId.Home, TacticalRole.CentralMidfielder,
        new Vector3(position.X, 0f, position.Y),
        new Vector3(velocity.X, 0f, velocity.Y),
        1f)
    {
        Capability = CapabilityEstimate.Generic
    };

    private static PerceivedEntity Opponent(
        int id,
        TacticalRole role,
        Vector2 position,
        Vector2 velocity = default) => new(
        id, TeamId.Away, role,
        new Vector3(position.X, 0f, position.Y),
        new Vector3(velocity.X, 0f, velocity.Y),
        0.95f)
    {
        Capability = CapabilityEstimate.Generic
    };

    private static UtilityCandidate BestCandidate(CandidateGenerator generator)
    {
        Assert.True(generator.CandidateCount > 0);
        UtilityCandidate best = generator.Candidates[0];
        for (int i = 1; i < generator.CandidateCount; i++)
        {
            if (generator.Candidates[i].UtilityScore > best.UtilityScore)
                best = generator.Candidates[i];
        }
        return best;
    }

    private static bool HasCandidate(CandidateGenerator generator, CandidateKind kind)
    {
        for (int i = 0; i < generator.CandidateCount; i++)
        {
            if (generator.Candidates[i].Key.Kind == kind) return true;
        }
        return false;
    }

    private static UtilityCandidate FindCandidate(CandidateGenerator generator, CandidateKind kind)
    {
        for (int i = 0; i < generator.CandidateCount; i++)
        {
            if (generator.Candidates[i].Key.Kind == kind) return generator.Candidates[i];
        }
        throw new Xunit.Sdk.XunitException($"No {kind} candidate found in {Describe(generator)}");
    }

    private static float BestPassScore(CandidateGenerator generator, int targetPlayerId)
    {
        float best = float.NegativeInfinity;
        for (int i = 0; i < generator.CandidateCount; i++)
        {
            UtilityCandidate c = generator.Candidates[i];
            if (c.Key.Kind == CandidateKind.Pass && c.Key.TargetPlayerId == targetPlayerId && c.UtilityScore > best)
                best = c.UtilityScore;
        }
        Assert.True(float.IsFinite(best), $"No pass candidate to #{targetPlayerId} in {Describe(generator)}");
        return best;
    }

    /// <summary>
    /// Phase 4 (Part A): when a wide carrier enters the final third (projX = 23 m, |Z| >= 16 m — well before
    /// the byline), at least two attacking teammates release early from held support duties into box-arrival
    /// DepthRun jobs and sprint toward the box.
    /// </summary>
    [Fact]
    public void WideCarrierEntersFinalThird_TwoTeammatesSprintIntoBox()
    {
        var players = new List<FootballerState>
        {
            // Home (attacking +X): secure rest defence + wide RW carrier (#7) + ST (#9), LW (#11), CM (#8).
            MakePlayer(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-48f, 0f, 0f)),
            MakePlayer(2, TeamId.Home, TacticalRole.FullBack, new Vector3(4f, 0f, 20f)),
            MakePlayer(3, TeamId.Home, TacticalRole.FullBack, new Vector3(2f, 0f, -20f)),
            MakePlayer(4, TeamId.Home, TacticalRole.CenterBack, new Vector3(-2f, 0f, 7f)),
            MakePlayer(5, TeamId.Home, TacticalRole.CenterBack, new Vector3(-2f, 0f, -7f)),
            MakePlayer(6, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(8f, 0f, 0f)),
            MakePlayer(7, TeamId.Home, TacticalRole.Winger, new Vector3(14f, 0f, 20f)),   // wide carrier
            MakePlayer(8, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(14f, 0f, -4f)),
            MakePlayer(9, TeamId.Home, TacticalRole.Striker, new Vector3(21f, 0f, 0f)),
            MakePlayer(10, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(12f, 0f, 8f)),
            MakePlayer(11, TeamId.Home, TacticalRole.Winger, new Vector3(18f, 0f, -18f)),

            // Away defenders holding a line near x = 36 m.
            MakePlayer(101, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(49f, 0f, 0f)),
            MakePlayer(102, TeamId.Away, TacticalRole.FullBack, new Vector3(35f, 0f, 18f)),
            MakePlayer(103, TeamId.Away, TacticalRole.FullBack, new Vector3(36f, 0f, -18f)),
            MakePlayer(104, TeamId.Away, TacticalRole.CenterBack, new Vector3(36f, 0f, 6f)),
            MakePlayer(105, TeamId.Away, TacticalRole.CenterBack, new Vector3(36f, 0f, -6f)),
            MakePlayer(106, TeamId.Away, TacticalRole.DefensiveMidfielder, new Vector3(26f, 0f, 2f)),
            MakePlayer(107, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(22f, 0f, -8f)),
            MakePlayer(108, TeamId.Away, TacticalRole.Striker, new Vector3(4f, 0f, 0f))
        };

        var tactics = new TeamTacticalCoordinator(Pitch);
        tactics.AssignFormations(players, teamSize: 11, fromPositions: true, homeAttackDirX: 1f);

        var ball = new BallState
        {
            Position = new Vector3(14f, 0.11f, 20f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 7
        };
        tactics.SeedPossession(TeamId.Home, homeAttackDirX: 1f, ballX: ball.Position.X);
        tactics.UpdateTeamAnchors(players, ball, homeAttackDirX: 1f);

        var jobs = new TeamJobCoordinator(Pitch);
        // Pass 1 (tick 0): carrier at x = 14 m, so attackers pick up ThirdPlayerOption / FarSideWidth.
        jobs.Update(
            players, ball,
            new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Home, 7, null),
            possessingTeam: TeamId.Home,
            homeResponderId: null, awayResponderId: null,
            homeDirX: 1f, tick: 0,
            TeamTacticalProfile.PossessionControl, new TeamTacticalProfile(),
            TeamBelief.FromTruth(TeamId.Home, players), TeamBelief.FromTruth(TeamId.Away, players),
            tactics.HomeFormation, tactics.AwayFormation);

        // Pass 2 (tick 12, well inside MinimumHoldTicks = 42): wide carrier drives to x = 23 m (|Z| = 20 m).
        FootballerState carrier = players.Find(p => p.Id == 7)!;
        carrier.Position = new Vector3(23f, 0f, 20f);
        ball.Position = new Vector3(23f, 0.11f, 20f);
        tactics.UpdateTeamAnchors(players, ball, homeAttackDirX: 1f);

        jobs.Update(
            players, ball,
            new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Home, 7, null),
            possessingTeam: TeamId.Home,
            homeResponderId: null, awayResponderId: null,
            homeDirX: 1f, tick: 12,
            TeamTacticalProfile.PossessionControl, new TeamTacticalProfile(),
            TeamBelief.FromTruth(TeamId.Home, players), TeamBelief.FromTruth(TeamId.Away, players),
            tactics.HomeFormation, tactics.AwayFormation);

        var depthRunners = new List<(FootballerState Player, TeamJobAssignment Assignment)>();
        foreach (FootballerState p in players)
        {
            if (p.Team != TeamId.Home || p.Id == 7) continue;
            if (jobs.Assignments.TryGetValue(p.Id, out TeamJobAssignment a) && a.Job == TacticalJob.DepthRun)
                depthRunners.Add((p, a));
        }

        Assert.True(depthRunners.Count >= 2,
            $"expected at least 2 box-arrival DepthRun teammates when wide carrier reaches x=23 m, got {depthRunners.Count} " +
            $"(allowance={jobs.SecurityOf(TeamId.Home).ForwardAllowance}, jobs=" +
            string.Join(", ", players.FindAll(p => p.Team == TeamId.Home).ConvertAll(p =>
                $"#{p.Id}({p.Role})={jobs.Assignments[p.Id].Job}@{jobs.Assignments[p.Id].Anchor.X:F1},{jobs.Assignments[p.Id].Anchor.Z:F1}")) + ")");

        // Verify each DepthRun teammate generates a sprinting off-ball job candidate toward the box.
        foreach ((FootballerState runner, TeamJobAssignment assignment) in depthRunners)
        {
            var obs = new FootballerObservation
            {
                SelfId = runner.Id,
                SelfTeam = TeamId.Home,
                SelfRole = runner.Role,
                SelfPosition = runner.Position,
                SelfVelocity = Vector3.Zero,
                SelfFacingXZ = new Vector2(1f, 0f),
                Stamina01 = 1f,
                AvailableToKick = false,
                ControlQuality01 = 0f,
                PerceivedBallPosition = ball.Position,
                PerceivedBallVelocity = Vector3.Zero,
                PossessingTeam = TeamId.Home,
                BallLastTouchedByPlayerId = 7,
                BallControlState = BallControlState.Controlled,
                BallControllingPlayerId = 7,
                AttackingDirectionX = 1f,
                TacticalAnchorPosition = runner.TacticalAnchor,
                TacticalJob = assignment.Job,
                TacticalJobAnchor = assignment.Anchor,
                MatchTimeSeconds = 12f / 60f,
                CurrentMatchPhase = MatchPhase.FirstHalf,
                IsSetPieceTaker = false,
                Tick = 12,
                VisiblePlayers = new[] { Mate(7, new Vector2(carrier.Position.X, carrier.Position.Z)) },
                TeamProfile = TeamTacticalProfile.PossessionControl,
                SelfTendencies = new PlayerTendencies(),
                SelfAttributes = new PlayerAttributes()
            };

            var gen = new CandidateGenerator(Pitch);
            gen.Clear();
            gen.GenerateOffBallCandidates(
                obs, GoalCentre, OwnGoalCentre,
                new Vector2(ball.Position.X, ball.Position.Z),
                isPrimaryBallResponder: false,
                offsideLineProjX: 36f);

            bool foundSprintDepthRun = false;
            for (int i = 0; i < gen.CandidateCount; i++)
            {
                UtilityCandidate c = gen.Candidates[i];
                if (c.Key.Kind is CandidateKind.Job or CandidateKind.Run && c.Command.Sprint)
                {
                    foundSprintDepthRun = true;
                    break;
                }
            }

            Assert.True(foundSprintDepthRun,
                $"DepthRun runner #{runner.Id} ({runner.Role}) at {runner.Position.X:F1} m -> anchor {assignment.Anchor.X:F1} m should sprint into the box");
        }
    }

    /// <summary>
    /// Phase 4 (Part B): an offside striker standing ~6 m behind the defensive line while the ball is controlled
    /// in midfield must not drag a single CB behind band.ProjX (both in TeamJobCoordinator and ClampDefensiveJobDepth).
    /// </summary>
    [Fact]
    public void OffsideAttackerBehindLine_DoesNotDragSingleCbBehindBand()
    {
        var players = new List<FootballerState>
        {
            // Home defending (attacking +X, own goal at -52.5 m), back four holding around x = -18 m.
            MakePlayer(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-49f, 0f, 0f)),
            MakePlayer(2, TeamId.Home, TacticalRole.FullBack, new Vector3(-18f, 0f, 18f)),
            MakePlayer(3, TeamId.Home, TacticalRole.FullBack, new Vector3(-18f, 0f, -18f)),
            MakePlayer(4, TeamId.Home, TacticalRole.CenterBack, new Vector3(-18f, 0f, 6f)),
            MakePlayer(5, TeamId.Home, TacticalRole.CenterBack, new Vector3(-18f, 0f, -6f)),
            MakePlayer(6, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-8f, 0f, 0f)),
            MakePlayer(7, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-4f, 0f, 10f)),
            MakePlayer(8, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-4f, 0f, -10f)),
            MakePlayer(9, TeamId.Home, TacticalRole.Striker, new Vector3(4f, 0f, 0f)),

            // Away controlling the ball in midfield (x = 2 m), with an offside striker camping 8 m behind Home's line at x = -26 m.
            MakePlayer(101, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(49f, 0f, 0f)),
            MakePlayer(106, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(2f, 0f, 0f)),
            MakePlayer(109, TeamId.Away, TacticalRole.Striker, new Vector3(-26f, 0f, 5f))
        };

        var tactics = new TeamTacticalCoordinator(Pitch);
        tactics.AssignFormations(players, teamSize: 11, fromPositions: true, homeAttackDirX: 1f);

        var ball = new BallState
        {
            Position = new Vector3(2f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 106
        };
        tactics.SeedPossession(TeamId.Away, homeAttackDirX: 1f, ballX: ball.Position.X);
        tactics.UpdateTeamAnchors(players, ball, homeAttackDirX: 1f);

        var jobs = new TeamJobCoordinator(Pitch);
        jobs.Update(
            players, ball,
            new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, 106, null),
            possessingTeam: TeamId.Away,
            homeResponderId: 6, awayResponderId: null,
            homeDirX: 1f, tick: 0,
            new TeamTacticalProfile { PressingIntensity01 = 0.85f, DefensiveLineHeight01 = 0.70f, ManOrientation01 = 0.75f },
            new TeamTacticalProfile(),
            TeamBelief.FromTruth(TeamId.Home, players), TeamBelief.FromTruth(TeamId.Away, players),
            tactics.HomeFormation, tactics.AwayFormation);

        DefensiveLineBand band = jobs.LineBandOf(TeamId.Home);
        Assert.True(band.IsValid);

        float rearFloor = band.ProjX - DefensiveLineModel.BackLineMarkerMaxBehindBandMeters;
        foreach (FootballerState p in players)
        {
            if (p.Team != TeamId.Home || p.Role is not (TacticalRole.CenterBack or TacticalRole.FullBack))
                continue;
            Assert.True(jobs.Assignments.TryGetValue(p.Id, out TeamJobAssignment assignment));
            Assert.False(assignment.Job == TacticalJob.Marker && assignment.TargetPlayerId == 109,
                $"back-line defender #{p.Id} ({p.Role}) must not mark offside striker #109 behind band {band.ProjX:F1} m");
            Assert.True(assignment.Anchor.X >= rearFloor - 0.5f,
                $"back-line defender #{p.Id} anchor {assignment.Anchor.X:F1} m sagged behind rear floor {rearFloor:F1} m (band {band.ProjX:F1} m)");
        }

        // Also verify CandidateGenerator.ClampDefensiveJobDepth enforces the rear floor on Marker & CoverDefender.
        var syntheticBand = new DefensiveLineBand(
            IsValid: true, ProjX: -16f, MinProjX: -24f, MaxProjX: 0f,
            AnchorMeanProjX: -16f, FieldPosition01: 0.5f, PasserPressure01: 0.5f,
            RunThreat01: 0f, KeeperCoverage01: 0.5f,
            FieldShiftMeters: 0f, PressureShiftMeters: 0f, BallCapShiftMeters: 0f,
            RunShiftMeters: 0f, KeeperShiftMeters: 0f,
            DeepestRunnerId: 0, DeepestRunnerProjX: 0f, KeeperId: 1, KeeperReachMeters: 15f);

        foreach (TacticalJob job in new[] { TacticalJob.Marker, TacticalJob.CoverDefender })
        {
            var obs = new FootballerObservation
            {
                SelfId = 4,
                SelfTeam = TeamId.Home,
                SelfRole = TacticalRole.CenterBack,
                SelfPosition = new Vector3(-16f, 0f, 5f),
                SelfVelocity = Vector3.Zero,
                SelfFacingXZ = new Vector2(1f, 0f),
                Stamina01 = 1f,
                AvailableToKick = false,
                ControlQuality01 = 0f,
                PerceivedBallPosition = new Vector3(2f, 0.11f, 0f),
                PerceivedBallVelocity = Vector3.Zero,
                PossessingTeam = TeamId.Away,
                BallLastTouchedByPlayerId = 106,
                BallControlState = BallControlState.Controlled,
                BallControllingPlayerId = 106,
                AttackingDirectionX = 1f,
                TacticalAnchorPosition = new Vector3(-16f, 0f, 5f),
                TacticalJob = job,
                TacticalJobAnchor = new Vector3(-24f, 0f, 5f), // 8 m behind band.ProjX = -16 m
                JobTargetPlayerId = job == TacticalJob.Marker ? 109 : null,
                TeamLineBand = syntheticBand,
                MatchTimeSeconds = 100f / 60f,
                CurrentMatchPhase = MatchPhase.FirstHalf,
                IsSetPieceTaker = false,
                Tick = 100,
                VisiblePlayers = new[] { Opponent(109, TacticalRole.Striker, new Vector2(-24f, 5f)) },
                TeamProfile = new TeamTacticalProfile(),
                SelfTendencies = new PlayerTendencies(),
                SelfAttributes = new PlayerAttributes()
            };

            var gen = new CandidateGenerator(Pitch);
            gen.Clear();
            gen.GenerateOffBallCandidates(
                obs, GoalCentre, OwnGoalCentre,
                new Vector2(2f, 0f),
                isPrimaryBallResponder: false,
                offsideLineProjX: 30f);

            float expectedFloor = syntheticBand.ProjX - (job == TacticalJob.Marker
                ? DefensiveLineModel.BackLineMarkerMaxBehindBandMeters
                : DefensiveLineModel.BackLineCoverMaxBehindBandMeters);

            bool checkedJobCandidate = false;
            for (int i = 0; i < gen.CandidateCount; i++)
            {
                UtilityCandidate c = gen.Candidates[i];
                if (c.Key.Kind != CandidateKind.Job) continue;
                checkedJobCandidate = true;
                Assert.True(c.TargetXZ.HasValue && c.TargetXZ.Value.X >= expectedFloor - 0.01f,
                    $"{job} target X={c.TargetXZ?.X:F2} m sagged below rear floor {expectedFloor:F2} m");
            }
            Assert.True(checkedJobCandidate, $"expected a Job candidate for {job}");
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Phase 5: Progressive passing, carry direction & wide lobbed space passes
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Phase 5: a pressed full-back near the touchline with deep opposing CBs and open wing grass ahead
    /// of the winger must generate and score a <c>LobToSpace</c> (<c>LobbedThroughPass</c>) even though
    /// the landing spot is well short of the deep offside line.
    /// </summary>
    [Fact]
    public void PressedFullBack_WithOpenWideWingSpace_OffersLobToSpace()
    {
        const int wingerId = 11;
        Vector2 carrierXZ = new(-6f, -24f);
        PerceivedEntity winger = new(
            wingerId, TeamId.Home, TacticalRole.Winger,
            new Vector3(5f, 0f, -24f), new Vector3(3.5f, 0f, 0f), 0.95f)
        {
            Capability = CapabilityEstimate.Generic
        };
        // Pressing opposing wide midfielder / full-back blocking the ground corridor along the touchline
        // (far enough from the kicker for a lofted ball to rise over him, while sealing the ground lane).
        PerceivedEntity presser = Opponent(DefenderId, TacticalRole.FullBack, new Vector2(1.0f, -24.2f));
        // Deep opposing CBs setting the offside line at +28 m (far behind the wing space probe at ~+19 m).
        PerceivedEntity deepCb1 = Opponent(DefenderId + 1, TacticalRole.CenterBack, new Vector2(28f, -5f));
        PerceivedEntity deepCb2 = Opponent(DefenderId + 2, TacticalRole.CenterBack, new Vector2(28f, 5f));

        FootballerObservation obs = Observation(
            carrierXZ,
            calls: default,
            tendencies: new PlayerTendencies(),
            role: TacticalRole.FullBack,
            visible: new[] { winger, presser, deepCb1, deepCb2 });

        var generator = new CandidateGenerator(Pitch) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, GoalCentre, offsideLineProjX: 28f);

        bool foundLobToSpace = false;
        UtilityCandidate lobCandidate = default;
        for (int i = 0; i < generator.CandidateCount; i++)
        {
            UtilityCandidate c = generator.Candidates[i];
            if (c.Key.Kind == CandidateKind.Pass &&
                c.Key.TargetPlayerId == wingerId &&
                c.Command.KickType == KickIntentType.LobbedThroughPass &&
                string.Equals(c.Key.TargetTag, CandidateGenerator.LobbedSpacePassTag, StringComparison.Ordinal))
            {
                foundLobToSpace = true;
                lobCandidate = c;
                break;
            }
        }

        Assert.True(foundLobToSpace,
            $"expected LobToSpace to #{wingerId} into open wide wing space; got: {Describe(generator)}");
        Assert.True(lobCandidate.UtilityScore > 0.5f,
            $"LobToSpace should score cleanly, got {lobCandidate.UtilityScore:F2}");
        Assert.True(lobCandidate.TargetXZ.HasValue && lobCandidate.TargetXZ.Value.X - carrierXZ.X >= 10f,
            $"LobToSpace target should gain >= 10 m forward, got X={lobCandidate.TargetXZ?.X:F2}");
    }

    /// <summary>
    /// Phase 5: a carrier with open grass ahead and only a trailing chaser + ManOn call must advance
    /// forward (carry or forward pass) rather than defaulting to a backward ToFeet recycle.
    /// </summary>
    [Fact]
    public void CarrierWithOpenSpaceAhead_PrefersForwardCarryOrPassOverBackwardRecycle()
    {
        const int backwardMateId = 6;
        Vector2 carrierXZ = new(0f, 0f);
        PerceivedEntity trailingChaser = Opponent(DefenderId, TacticalRole.CentralMidfielder, new Vector2(-3.8f, 0.4f));
        PerceivedEntity backwardMate = Mate(backwardMateId, new Vector2(-10f, 1.5f));

        FootballerObservation obs = Observation(
            carrierXZ,
            calls: ManOnCall,
            tendencies: new PlayerTendencies(),
            role: TacticalRole.CentralMidfielder,
            visible: new[] { trailingChaser, backwardMate });

        CandidateGenerator generator = GenerateOnBall(obs);
        UtilityCandidate best = BestCandidate(generator);

        Assert.Equal(CandidateKind.Carry, best.Key.Kind);
        Assert.True(best.Command.DesiredMoveDirectionXZ.X > 0.5f,
            $"expected forward carry into open grass, got dir=({best.Command.DesiredMoveDirectionXZ.X:F2}, {best.Command.DesiredMoveDirectionXZ.Y:F2}); {Describe(generator)}");
    }

    /// <summary>
    /// Phase 5: a genuinely trapped carrier with no forward pass and blocked forward carry corridors
    /// must not be charged <see cref="ActionValueScale.BackwardTerritoryCost"/> on a safe backward outlet.
    /// </summary>
    [Fact]
    public void TrappedCarrier_WithNoForwardOption_StillRecyclesSafely()
    {
        const int backwardMateId = 6;
        Vector2 carrierXZ = new(0f, 0f);
        // Three defenders sealing every forward carry lane and putting the carrier under imminent contact.
        PerceivedEntity blockerCenter = Opponent(DefenderId, TacticalRole.CenterBack, new Vector2(1.9f, 0f));
        PerceivedEntity blockerLeft = Opponent(DefenderId + 1, TacticalRole.CentralMidfielder, new Vector2(1.8f, -1.7f));
        PerceivedEntity blockerRight = Opponent(DefenderId + 2, TacticalRole.CentralMidfielder, new Vector2(1.8f, 1.7f));
        PerceivedEntity backwardMate = Mate(backwardMateId, new Vector2(-10f, 2f));

        FootballerObservation obs = Observation(
            carrierXZ,
            calls: default,
            tendencies: new PlayerTendencies(),
            role: TacticalRole.CentralMidfielder,
            visible: new[] { blockerCenter, blockerLeft, blockerRight, backwardMate });

        CandidateGenerator generator = GenerateOnBall(obs);

        bool foundBackPass = false;
        UtilityCandidate backPass = default;
        for (int i = 0; i < generator.CandidateCount; i++)
        {
            UtilityCandidate c = generator.Candidates[i];
            if (c.Key.Kind == CandidateKind.Pass && c.Key.TargetPlayerId == backwardMateId)
            {
                foundBackPass = true;
                backPass = c;
                break;
            }
        }

        Assert.True(foundBackPass, $"expected safe backward pass to #{backwardMateId}; {Describe(generator)}");
        float expectedUnpenalizedPref = CandidateGenerator.PassPreference(obs, -10f, laneClearance01: 1f);
        Assert.True(backPass.Terms.Preference >= expectedUnpenalizedPref - 0.02f,
            $"trapped carrier backward pass must not pay BackwardTerritoryCost: pref={backPass.Terms.Preference:F3}, expected~={expectedUnpenalizedPref:F3}");

        UtilityCandidate best = BestCandidate(generator);
        Assert.Equal(CandidateKind.Pass, best.Key.Kind);
        Assert.Equal(backwardMateId, best.Key.TargetPlayerId);
    }

    private static FootballerState MakePlayer(int id, TeamId team, TacticalRole role, Vector3 position) => new()
    {
        Id = id,
        ShirtNumber = id % 100,
        Team = team,
        Role = role,
        Position = position,
        TacticalAnchor = position,
        FacingXZ = new Vector2(team == TeamId.Home ? 1f : -1f, 0f),
        Stamina01 = 1f,
        Attributes = new PlayerAttributes(),
        Tendencies = new PlayerTendencies()
    };

    private static string Describe(CandidateGenerator generator)
    {
        var list = new List<string>();
        for (int i = 0; i < generator.CandidateCount; i++)
            list.Add($"{generator.Candidates[i].ActionName}[{generator.Candidates[i].Key.Kind}]={generator.Candidates[i].UtilityScore:F2}");
        return string.Join(" | ", list);
    }
}
