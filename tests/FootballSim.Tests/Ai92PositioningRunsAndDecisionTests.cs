using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Targeted regression tests for <c>ai92-rs1</c> addressing five live-match AI defects:
/// 1. Ball-carrier swarming (man-marking the already-pressed carrier, covered support piling into Delay,
///    and wingers leaving their flank to mark central strikers).
/// 2. Forwards standing frozen after arriving at an earlier run target, stalling outside the box when the
///    carrier is already in crossing range, or getting chest-blocked by a goal-side marker.
/// 3. Wide carrier with open forward space launching an unforced 38 m diagonal lofted switch instead of carrying.
/// 4. Receiver doubled up by 2 pressers + exit-lane cover dribbling suicidally into the opponents.
/// 5. High-line centre-back marking handover & back-line striker coverage when the defensive line steps up.
/// </summary>
public sealed class Ai92PositioningRunsAndDecisionTests
{
    private static readonly PitchDimensions Pitch = new();
    private static readonly Vector3 OpponentGoal = new(Pitch.HalfLength, 0f, 0f);

    [Fact]
    public void DefendingTeam_DoesNotAssignSecondMarkerOntoAlreadyPressedCarrier_OrPullWingerToCentralStriker()
    {
        var players = new List<FootballerState>
        {
            // Defending Home team (attacking +X, defending -X goal).
            Player(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-48f, 0f, 0f)),
            Player(2, TeamId.Home, TacticalRole.FullBack, new Vector3(-18f, 0f, 18f)),
            Player(3, TeamId.Home, TacticalRole.FullBack, new Vector3(-18f, 0f, -18f)),
            Player(4, TeamId.Home, TacticalRole.CenterBack, new Vector3(-20f, 0f, 7f)),
            Player(5, TeamId.Home, TacticalRole.CenterBack, new Vector3(-20f, 0f, -7f)),
            Player(6, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-4f, 0f, 20f)), // elected presser
            Player(7, TeamId.Home, TacticalRole.Winger, new Vector3(-10f, 0f, 22f)),
            Player(8, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-6f, 0f, 16f)),
            Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(12f, 0f, 0f)),
            Player(10, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-8f, 0f, 4f)),
            Player(11, TeamId.Home, TacticalRole.Winger, new Vector3(-10f, 0f, -22f)),

            // Attacking Away team (attacking -X, #107 RW is ball carrier on the wide flank).
            Player(101, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(48f, 0f, 0f)),
            Player(102, TeamId.Away, TacticalRole.FullBack, new Vector3(20f, 0f, -18f)),
            Player(103, TeamId.Away, TacticalRole.FullBack, new Vector3(20f, 0f, 18f)),
            Player(104, TeamId.Away, TacticalRole.CenterBack, new Vector3(24f, 0f, -7f)),
            Player(105, TeamId.Away, TacticalRole.CenterBack, new Vector3(24f, 0f, 7f)),
            Player(106, TeamId.Away, TacticalRole.DefensiveMidfielder, new Vector3(8f, 0f, 0f)),
            Player(107, TeamId.Away, TacticalRole.Winger, new Vector3(-2f, 0f, 24f)), // carrier
            Player(108, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(-5f, 0f, 14f)),
            Player(109, TeamId.Away, TacticalRole.Striker, new Vector3(-15f, 0f, 0f)), // central striker
            Player(110, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(-6f, 0f, -6f)),
            Player(111, TeamId.Away, TacticalRole.Winger, new Vector3(-10f, 0f, -20f)),
        };

        var homeFormation = new TeamFormation(TeamId.Home, Pitch);
        homeFormation.AssignFromShirts(players, 11);
        var awayFormation = new TeamFormation(TeamId.Away, Pitch);
        awayFormation.AssignFromShirts(players, 11);

        var coordinator = new TeamJobCoordinator(Pitch);
        var ball = new BallState
        {
            Position = new Vector3(-2f, 0.11f, 24f),
            PreviousPosition = new Vector3(-2f, 0.11f, 24f),
            Velocity = Vector3.Zero
        };
        var possession = new BallPossessionSnapshot(
            BallControlState.Controlled, TeamId.Away, 107, null);

        coordinator.Update(
            players, ball, possession, possessingTeam: TeamId.Away,
            homeResponderId: 6, awayResponderId: null, homeDirX: 1f, tick: 60,
            homeProfile: TeamTacticalProfile.PossessionControl,
            awayProfile: TeamTacticalProfile.PossessionControl,
            homeOpponents: TeamBelief.FromTruth(TeamId.Home, players),
            awayOpponents: TeamBelief.FromTruth(TeamId.Away, players),
            homeFormation: homeFormation, awayFormation: awayFormation);

        Assert.Equal(TacticalJob.Presser, coordinator.Get(6)?.Job);

        // No second Home defender may hold TacticalJob.Marker on the already-pressed carrier #107.
        foreach (FootballerState homePlayer in players.Where(p => p.Team == TeamId.Home))
        {
            TeamJobAssignment? job = coordinator.Get(homePlayer.Id);
            Assert.False(
                job is { Job: TacticalJob.Marker, TargetPlayerId: 107 },
                $"Home #{homePlayer.Id} ({homePlayer.Role}) swarmed the pressed carrier #107 with Marker.");
        }

        // Neither winger may leave their flank (> 18 m laterally) to mark the central striker #109.
        foreach (int wingerId in new[] { 7, 11 })
        {
            TeamJobAssignment? job = coordinator.Get(wingerId);
            Assert.False(
                job is { Job: TacticalJob.Marker, TargetPlayerId: 109 },
                $"Winger #{wingerId} abandoned his wing to mark central striker #109.");
        }
    }

    [Fact]
    public void CoveredSupportDefender_WhenPresserAlreadyEngagedAndNotUrgent_HoldsShapeInsteadOfSwarmingDelay()
    {
        // Carrier near halfway (0, 22), presser tightly goal-side at (-2.5, 20.5), cover behind at (-8, 17).
        var visible = new List<PerceivedEntity>
        {
            Opponent(207, TacticalRole.Winger, new Vector2(0f, 22f)),
            Mate(106, TacticalRole.DefensiveMidfielder, new Vector2(-2.5f, 20.5f)),
            Mate(110, TacticalRole.CentralMidfielder, new Vector2(-8f, 17f))
        };

        var obs = new FootballerObservation
        {
            SelfId = 111,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.Winger,
            SelfPosition = new Vector3(-4f, 0f, 17f),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(0f, 0f, 22f),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Away,
            BallLastTouchedByPlayerId = 207,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = 207,
            TacticalAnchorPosition = new Vector3(-10f, 0f, 14f),
            TacticalJob = TacticalJob.Shape,
            TacticalJobAnchor = new Vector3(-10f, 0f, 14f),
            SupportPresserPlayerId = 111,
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 2f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 120,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.DirectCounterattack,
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes()
        };

        PressSituation situation = PressPolicy.BuildSituation(obs, Pitch);
        Assert.True(situation.HasCoverBehind);
        Assert.True(situation.IsSupport);

        Span<PressCandidate> buffer = stackalloc PressCandidate[PressPolicy.MaxCandidates];
        int count = PressPolicy.Build(obs, situation, Pitch, buffer);

        Assert.Equal(1, count);
        Assert.Equal(PressAction.Hold, buffer[0].Action);
    }

    [Fact]
    public void StrikerDepthRun_RetiresCompletedMidfieldRun_AttacksBoxImmediately_AndPeelsAroundGoalSideMarker()
    {
        var generator = new RunCandidateGenerator(Pitch);

        // Step 1: striker adopts InBehind from x = 8 toward x = 20 while line is at x = 36.
        FootballerObservation earlyObs = StrikerOffBallObs(
            selfXZ: new Vector2(8f, 0f),
            ballXZ: new Vector2(26f, 20f),
            tick: 100);
        int count1 = generator.Generate(earlyObs, offsideLineProjX: 38f, tick: 100, maxPaths: 4);
        Assert.True(count1 > 0);
        generator.NoteSelected(earlyObs, RunTags.KeyOf(RunKind.InBehind));
        Assert.NotNull(generator.Intent);
        Vector2 firstMeet = generator.Intent!.Value.Path.MeetXZ;

        // Step 2: once the striker arrives at that earlier MeetXZ (~20 m) with the ball in the final third
        // and 16 m of open space ahead, the arrived intent must retire instead of freezing him for 60 ticks.
        FootballerObservation arrivedObs = StrikerOffBallObs(
            selfXZ: firstMeet,
            ballXZ: new Vector2(30f, 20f),
            tick: 140);
        int count2 = generator.Generate(arrivedObs, offsideLineProjX: 38f, tick: 140, maxPaths: 4);
        Assert.True(count2 > 0);
        Assert.Null(generator.Intent);

        // Step 3: LateBoxArrival / BlindSideArrival when carrier is already in the crossing zone (x = 30)
        // must release immediately without pausing outside the box (HoldUntilTick == tick).
        bool foundImmediateBoxRun = false;
        for (int i = 0; i < count2; i++)
        {
            RunPath path = generator.PathAt(i);
            if (path.Kind is RunKind.LateBoxArrival or RunKind.BlindSideArrival)
            {
                Assert.False(path.IsHolding(140),
                    $"Striker {path.Kind} paused outside the box while carrier was already at x = 30.");
                Assert.True(path.MeetXZ.X >= Pitch.HalfLength - Pitch.PenaltyAreaLength,
                    $"Striker {path.Kind} target ({path.MeetXZ.X:F1}) did not enter the penalty box.");
                foundImmediateBoxRun = true;
            }
        }
        Assert.True(foundImmediateBoxRun, "Expected a box arrival candidate for the striker in the final third.");

        // Step 4: when a goal-side marker stands directly on the straight line to the box target,
        // the runner steers laterally around the marker's shoulder instead of driving straight into him.
        FootballerObservation blockedObs = StrikerOffBallObs(
            selfXZ: new Vector2(22f, 0f),
            ballXZ: new Vector2(32f, 20f),
            tick: 200,
            extraOpponents: new[] { Opponent(206, TacticalRole.DefensiveMidfielder, new Vector2(23.2f, 0.1f)) });
        var candGen = new CandidateGenerator(Pitch);
        candGen.GenerateOffBallCandidates(
            blockedObs, OpponentGoal, new Vector3(-Pitch.HalfLength, 0f, 0f),
            new Vector2(32f, 20f), isPrimaryBallResponder: false, offsideLineProjX: 42f);

        UtilityCandidate inBehind = candGen.Candidates.First(c => c.Key.Equals(RunTags.KeyOf(RunKind.InBehind)));
        Vector2 straightDir = Vector2.Normalize(
            new Vector2(inBehind.TargetXZ!.Value.X - 22f, inBehind.TargetXZ.Value.Z));
        Vector2 moveDir = Vector2.Normalize(inBehind.Command.DesiredMoveDirectionXZ);
        float lateralPeel = MathF.Abs(straightDir.X * moveDir.Y - straightDir.Y * moveDir.X);
        Assert.True(lateralPeel > 0.25f,
            $"Runner drove straight into chest of goal-side marker instead of peeling around (lateral sin={lateralPeel:F2}).");
    }

    [Fact]
    public void WideCarrierWithOpenForwardGrass_CarriesForwardInsteadOfUnforcedLongDiagonalSwitch()
    {
        // Carrier on top wing (2, -24) with wide-open grass straight ahead; nearest opponent is 7 m away.
        // Far-side LW sits 40 m across on the bottom wing (12, 18).
        Vector2 selfXZ = new(2f, -24f);
        Vector2 ballXZ = new(2.4f, -24f);
        var visible = new List<PerceivedEntity>
        {
            Mate(11, TacticalRole.Winger, new Vector2(12f, 18f)),
            Mate(8, TacticalRole.CentralMidfielder, new Vector2(4f, -10f)),
            Opponent(103, TacticalRole.FullBack, new Vector2(10f, -25f)),
            Opponent(110, TacticalRole.CentralMidfielder, new Vector2(6f, -15f)),
            Opponent(104, TacticalRole.CenterBack, new Vector2(24f, -6f)),
            Opponent(105, TacticalRole.CenterBack, new Vector2(24f, 6f)),
        };

        var obs = new FootballerObservation
        {
            SelfId = 7,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.Winger,
            SelfPosition = new Vector3(selfXZ.X, 0f, selfXZ.Y),
            SelfVelocity = new Vector3(4.0f, 0f, 0f),
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 0.85f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(ballXZ.X, 0f, ballXZ.Y),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = 7,
            BallLastTouchedByTeam = TeamId.Home,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = 7,
            TacticalAnchorPosition = new Vector3(14f, 0f, -22f),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 8f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 500,
            VisiblePlayers = visible,
            TeamSecurity = new RestDefence(4, 1.2f, 0.2f, 0.2f, 0.1f, 0.80f),
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes()
        };

        var ai = new AiRuntimeConfig
        {
            EnableCombinations = false,
            EnableShallowSearch = false,
            EnableSwitchRecognition = true
        };
        var generator = new CandidateGenerator(Pitch, communication: null, ai) { TimeOnBall = 0.8f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 35f);

        UtilityCandidate carry = Assert.Single(generator.Candidates, c => c.Key.Kind == CandidateKind.Carry);
        UtilityCandidate? longDiagonal = generator.Candidates.FirstOrDefault(
            c => c.Key.Kind == CandidateKind.Pass &&
                 c.Key.TargetPlayerId == 11 &&
                 c.Command.KickType == KickIntentType.LoftedPass);

        if (longDiagonal is { ActionName: not null } diag)
        {
            Assert.True(carry.UtilityScore > diag.UtilityScore,
                $"Open-space carry ({carry.UtilityScore:F2}) must beat unforced 42 m diagonal switch ({diag.UtilityScore:F2}).");
        }
    }

    [Fact]
    public void ReceiverDoubledUpByTwoPressersAndCoverDefender_DoesNotSuicideDribbleIntoThem()
    {
        // Reproduces Image 5: #11 LW on the attacking wing (26, 20) sandwiched by #102 RB (1.4 m ahead, closing),
        // #107 RW (1.6 m behind/beside as 2nd presser), and #104 RCB (6.0 m ahead in the exit lane).
        Vector2 selfXZ = new(26f, 20f);
        Vector2 ballXZ = new(26.3f, 20f);
        var visible = new List<PerceivedEntity>
        {
            Mate(10, TacticalRole.CentralMidfielder, new Vector2(10f, 16f)),
            Opponent(102, TacticalRole.FullBack, new Vector2(27.4f, 19.6f), new Vector2(-5.0f, 1.0f)),
            Opponent(107, TacticalRole.Winger, new Vector2(24.5f, 19.3f), new Vector2(4.0f, 0.8f)),
            Opponent(104, TacticalRole.CenterBack, new Vector2(31.5f, 17.0f), Vector2.Zero),
        };

        var obs = new FootballerObservation
        {
            SelfId = 11,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.Winger,
            SelfPosition = new Vector3(selfXZ.X, 0f, selfXZ.Y),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, -0.3f),
            Stamina01 = 0.70f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(ballXZ.X, 0f, ballXZ.Y),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = 11,
            BallLastTouchedByTeam = TeamId.Home,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = 11,
            TacticalAnchorPosition = new Vector3(34f, 0f, 22f),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 10f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = 600,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = new PlayerTendencies { DribblePreference01 = 0.75f },
            SelfAttributes = new PlayerAttributes { Dribbling01 = 0.78f, MaxSprintSpeed = 8.4f }
        };

        var generator = new CandidateGenerator(Pitch) { TimeOnBall = 0.25f };
        generator.GenerateOnBallCandidates(obs, OpponentGoal, offsideLineProjX: 38f);

        UtilityCandidate best = generator.Candidates.OrderByDescending(c => c.UtilityScore).First();
        Assert.NotEqual(CandidateKind.Dribble, best.Key.Kind);

        UtilityCandidate? dribble = generator.Candidates.FirstOrDefault(c => c.Key.Kind == CandidateKind.Dribble);
        if (dribble is { ActionName: not null } takeOn)
        {
            Assert.True(takeOn.Terms.Probability01 <= 0.45f,
                $"Doubled-up TakeOnDefender pBeat ({takeOn.Terms.Probability01:F2}) must reflect 2v1 + exit cover.");
        }
    }

    [Fact]
    public void HighDefensiveLine_HandsOverStrikerAcrossCenterBacks_InsteadOfLeavingHimUncovered()
    {
        // Reproduces st_not_covered.png: Home defends -X with a high line pushed up near x = -10 (13+ m ahead
        // of nominal kickoff slot x ≈ -23.1). Away #209 ST starts on #5 LCB's side (z = -7), then moves across
        // into #4 RCB's side (z = +7) right next to #4 RCB. #5 LCB must hand #209 ST over to #4 RCB.
        var homeGk = Player(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-46f, 0f, 0f));
        var homeRb = Player(2, TeamId.Home, TacticalRole.FullBack, new Vector3(-10f, 0f, 18f));
        var homeLb = Player(3, TeamId.Home, TacticalRole.FullBack, new Vector3(-10f, 0f, -18f));
        var homeRcb = Player(4, TeamId.Home, TacticalRole.CenterBack, new Vector3(-10f, 0f, 7f));
        var homeLcb = Player(5, TeamId.Home, TacticalRole.CenterBack, new Vector3(-10f, 0f, -7f));
        var homeDm = Player(6, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(4f, 0f, 18f));

        var awayCarrier = Player(207, TeamId.Away, TacticalRole.Winger, new Vector3(12f, 0f, 24f));
        var awaySt = Player(209, TeamId.Away, TacticalRole.Striker, new Vector3(-10f, 0f, -7f));
        var awayCm = Player(208, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(16f, 0f, -4f));
        var awayGk = Player(201, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(48f, 0f, 0f));

        var players = new List<FootballerState>
        {
            homeGk, homeRb, homeLb, homeRcb, homeLcb, homeDm,
            awayCarrier, awaySt, awayCm, awayGk
        };

        var homeFormation = new TeamFormation(TeamId.Home, Pitch);
        homeFormation.AssignFromShirts(players, 11);
        var awayFormation = new TeamFormation(TeamId.Away, Pitch);
        awayFormation.AssignFromShirts(players, 11);

        var coordinator = new TeamJobCoordinator(Pitch);
        var ball = new BallState
        {
            Position = new Vector3(12f, 0.11f, 24f),
            PreviousPosition = new Vector3(12f, 0.11f, 24f),
            Velocity = Vector3.Zero
        };
        var possession = new BallPossessionSnapshot(
            BallControlState.Controlled, TeamId.Away, awayCarrier.Id, null);

        var highLineProfile = new TeamTacticalProfile
        {
            DefensiveLineHeight01 = 0.85f,
            PressingIntensity01 = 0.75f,
            Compactness01 = 0.65f
        };

        // Pass 1: #5 LCB picks up #209 ST on the -Z side while #4 RCB holds DefensiveLine on the +Z side.
        coordinator.Update(
            players, ball, possession, possessingTeam: TeamId.Away,
            homeResponderId: homeDm.Id, awayResponderId: null, homeDirX: 1f, tick: 1,
            homeProfile: highLineProfile,
            awayProfile: TeamTacticalProfile.PossessionControl,
            homeOpponents: TeamBelief.FromTruth(TeamId.Home, players),
            awayOpponents: TeamBelief.FromTruth(TeamId.Away, players),
            homeFormation: homeFormation, awayFormation: awayFormation);

        Assert.Equal(TacticalJob.Marker, coordinator.Get(homeLcb.Id)?.Job);
        Assert.Equal(awaySt.Id, coordinator.Get(homeLcb.Id)?.TargetPlayerId);
        Assert.Equal(TacticalJob.DefensiveLine, coordinator.Get(homeRcb.Id)?.Job);

        // Pass 2: #209 ST crosses into #4 RCB's zone (z = +7) right beside #4 RCB on the high line.
        awaySt.Position = new Vector3(-10f, 0f, 7f);
        awaySt.Velocity = new Vector3(-4.0f, 0f, 0f);
        coordinator.Update(
            players, ball, possession, possessingTeam: TeamId.Away,
            homeResponderId: homeDm.Id, awayResponderId: null, homeDirX: 1f, tick: 7,
            homeProfile: highLineProfile,
            awayProfile: TeamTacticalProfile.PossessionControl,
            homeOpponents: TeamBelief.FromTruth(TeamId.Home, players),
            awayOpponents: TeamBelief.FromTruth(TeamId.Away, players),
            homeFormation: homeFormation, awayFormation: awayFormation);

        Assert.True(coordinator.HandoverCount >= 1,
            $"High-line centre-backs must hand over a striker crossing from LCB's zone into RCB's zone. " +
            $"band={coordinator.LineBandOf(TeamId.Home).Describe()} " +
            $"rcb={coordinator.Get(homeRcb.Id)?.Job}/{coordinator.Get(homeRcb.Id)?.TargetPlayerId} " +
            $"lcb={coordinator.Get(homeLcb.Id)?.Job}/{coordinator.Get(homeLcb.Id)?.TargetPlayerId}");
        Assert.Equal(TacticalJob.Marker, coordinator.Get(homeRcb.Id)?.Job);
        Assert.Equal(awaySt.Id, coordinator.Get(homeRcb.Id)?.TargetPlayerId);
        Assert.NotEqual(TacticalJob.Marker, coordinator.Get(homeLcb.Id)?.Job);
    }

    private static FootballerState Player(int id, TeamId team, TacticalRole role, Vector3 pos) => new()
    {
        Id = id,
        ShirtNumber = id > 100 ? id - 100 : id,
        Team = team,
        Role = role,
        Position = pos,
        TacticalAnchor = pos,
        FacingXZ = team == TeamId.Home ? Vector2.UnitX : -Vector2.UnitX,
        Attributes = new PlayerAttributes(),
        Tendencies = new PlayerTendencies()
    };

    private static PerceivedEntity Mate(int id, TacticalRole role, Vector2 pos, Vector2 vel = default) => new()
    {
        PlayerId = id,
        Team = TeamId.Home,
        Role = role,
        EstimatedPosition = new Vector3(pos.X, 0f, pos.Y),
        EstimatedVelocity = new Vector3(vel.X, 0f, vel.Y),
        Confidence01 = 1f,
        Capability = CapabilityEstimate.Generic
    };

    private static PerceivedEntity Opponent(int id, TacticalRole role, Vector2 pos, Vector2 vel = default) => new()
    {
        PlayerId = id,
        Team = TeamId.Away,
        Role = role,
        EstimatedPosition = new Vector3(pos.X, 0f, pos.Y),
        EstimatedVelocity = new Vector3(vel.X, 0f, vel.Y),
        Confidence01 = 1f,
        Capability = CapabilityEstimate.Generic
    };

    private static FootballerObservation StrikerOffBallObs(
        Vector2 selfXZ,
        Vector2 ballXZ,
        int tick,
        PerceivedEntity[]? extraOpponents = null)
    {
        var visible = new List<PerceivedEntity>
        {
            Mate(7, TacticalRole.Winger, ballXZ),
            Opponent(204, TacticalRole.CenterBack, new Vector2(38f, -5f)),
            Opponent(205, TacticalRole.CenterBack, new Vector2(38f, 5f)),
            Opponent(202, TacticalRole.FullBack, new Vector2(37f, -15f)),
        };
        if (extraOpponents is not null)
            visible.AddRange(extraOpponents);

        return new FootballerObservation
        {
            SelfId = 9,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.Striker,
            SelfPosition = new Vector3(selfXZ.X, 0f, selfXZ.Y),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = Vector2.UnitX,
            Stamina01 = 0.85f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = new Vector3(ballXZ.X, 0f, ballXZ.Y),
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = 7,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = 7,
            TacticalAnchorPosition = new Vector3(40f, 0f, 0f),
            TacticalJob = TacticalJob.DepthRun,
            TacticalJobAnchor = new Vector3(40f, 0f, 0f),
            AttackingDirectionX = 1f,
            MatchTimeSeconds = tick / 60f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            Tick = tick,
            VisiblePlayers = visible,
            TeamSecurity = new RestDefence(4, 1.2f, 0.2f, 0.2f, 0.1f, 0.85f),
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes()
        };
    }
}
