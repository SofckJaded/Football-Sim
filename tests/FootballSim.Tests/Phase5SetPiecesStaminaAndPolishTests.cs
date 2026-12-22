using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FootballSim;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Presentation;
using FootballSim.Rules;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Phase 5 unit tests for <c>MATCH_AI_AND_GAMEPLAY_AUDIT_PLAN.md</c> (<c>ai90-rs1</c> → <c>ai91-rs1</c>):
/// 10-yard clearance &amp; offside banner flag on indirect free kicks + goal-kick box clearance (5.1),
/// stamina drain/recovery curve balance (5.2), dynamic stoppage time + neutral-phase whistle + 2-pass
/// capsule separation (5.4), and goalkeeper kit clash guard against orange/amber outfield strips (5.5).
/// </summary>
public sealed class Phase5SetPiecesStaminaAndPolishTests
{
    private static readonly PitchDimensions Pitch = new();
    private const float Dt = SimConstants.FixedDeltaTime;

    // ---------------------------------------------------------------------------------------------
    // 5.1: Offside restart flag, 10-yard clearance on indirect FKs, goal-kick box routing
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void OffsideIndirectFreeKick_SetsActiveRestartIsOffside_AndClearsOnRestartKick()
    {
        var rules = new MatchRulesEngine(Pitch);
        var players = new List<FootballerState>
        {
            MakePlayer(8, TeamId.Home, 8, TacticalRole.CentralMidfielder, new Vector3(0f, 0f, 0f), 1f),
            MakePlayer(9, TeamId.Home, 9, TacticalRole.Striker, new Vector3(32f, 0f, 0f), 1f),
            MakePlayer(12, TeamId.Away, 1, TacticalRole.Goalkeeper, new Vector3(48f, 0f, 0f), -1f),
            MakePlayer(13, TeamId.Away, 4, TacticalRole.CenterBack, new Vector3(24f, 0f, 0f), -1f)
        };
        var ball = new BallState { Position = new Vector3(0f, 0.11f, 0f) };
        rules.StartScenario(60f, MatchPeriod.FirstHalf, 0, 0, "OffsideBannerFlag");

        Assert.False(rules.ActiveRestartIsOffside);

        var snapPass = new ContactGeometrySnapshot();
        snapPass.Capture(1, players, ball.Position);
        rules.StepRules(players, ball, 240f, Dt,
            [new BallContactEvent(1, BallContactKind.Kick, 8, TeamId.Home, ball.Position)], snapPass);

        ball.Position = new Vector3(32f, 0.11f, 0f);
        ball.LastTouchedByPlayerId = 9;
        var snapRecv = new ContactGeometrySnapshot();
        snapRecv.Capture(2, players, ball.Position);
        rules.StepRules(players, ball, 240f, Dt,
            [new BallContactEvent(2, BallContactKind.Collection, 9, TeamId.Home, ball.Position)], snapRecv);

        Assert.Equal(MatchPhase.FreeKick, rules.Phase);
        Assert.Equal(RestartKind.IndirectFreeKick, rules.ActiveRestart);
        Assert.True(rules.ActiveRestartIsOffside);

        // Once the restarting team plays the kick, the offside flag clears atomically with ActiveRestart.
        var restartKick = new List<BallContactEvent>
        {
            new(3, BallContactKind.Kick, rules.DesignatedSetPieceTakerId ?? 13, TeamId.Away, rules.RestartSpot)
        };
        rules.StampRestartOrigin(restartKick);
        Assert.Equal(RestartKind.None, rules.ActiveRestart);
        Assert.False(rules.ActiveRestartIsOffside);
    }

    [Fact]
    public void DeepIndirectFreeKickShape_PushesNearbyOpponentsGoalSideAtLeast9_25m()
    {
        var coordinator = new TeamJobCoordinator(Pitch);
        var players = CreateSquadWithNearbyOpponents(out int takerId);
        var spot = new Vector3(-16f, 0.11f, 4f);
        var takerSpot = new Vector3(-16.75f, 0f, 4f);
        var anchors = new Dictionary<int, Vector3>();

        coordinator.AssignSetPieceShape(
            players,
            RestartKind.IndirectFreeKick,
            awardedTeam: TeamId.Home,
            restartSpot: spot,
            designatedTakerId: takerId,
            takerSetupSpot: takerSpot,
            homeAttackDirX: 1f,
            homeProfile: TeamTacticalProfile.PossessionControl,
            awayProfile: TeamTacticalProfile.DirectCounterattack,
            tick: 100,
            outAnchors: anchors);

        foreach (FootballerState p in players)
        {
            if (p.Team != TeamId.Away || p.Role == TacticalRole.Goalkeeper) continue;
            Assert.True(anchors.TryGetValue(p.Id, out Vector3 anchor));
            float dist = Vector2.Distance(new Vector2(anchor.X, anchor.Z), new Vector2(spot.X, spot.Z));
            Assert.True(dist >= 9.15f,
                $"Defending player #{p.Id} anchor was only {dist:F2} m from indirect free kick spot (min 9.15 m).");
        }

        // Opponents who started 2-3 m from the spot must be pushed goal-side (+X for Away defending +X goal).
        Assert.True(anchors[109].X > spot.X + 7.5f,
            $"Nearby opponent #109 should retreat goal-side, got anchor X={anchors[109].X:F2} vs spot X={spot.X:F2}");
        Assert.True(anchors[110].X > spot.X + 7.5f,
            $"Nearby opponent #110 should retreat goal-side, got anchor X={anchors[110].X:F2} vs spot X={spot.X:F2}");
    }

    [Fact]
    public void GoalKickTransitionJog_SteersEncroachingOpponentOutOfPenaltyAreaAtSprint()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 515UL,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 240f,
            StoppageTransitionMode = StoppageTransitionMode.RealTimeSkippable
        });

        engine.Rules.StartScenario(60f, MatchPeriod.FirstHalf, 0, 0, "GoalKickBoxClearance");
        FootballerState awayStriker = engine.Players.First(p => p.Team == TeamId.Away && p.Role == TacticalRole.Striker);
        awayStriker.Position = new Vector3(-Pitch.HalfLength + 4.0f, 0f, 1.5f);
        awayStriker.PreviousPosition = awayStriker.Position;

        engine.Ball.PreviousPosition = new Vector3(-Pitch.HalfLength + 0.4f, 0.11f, 12f);
        engine.Ball.Position = new Vector3(-Pitch.HalfLength - 0.8f, 0.11f, 12f);
        engine.Ball.Velocity = new Vector3(-8f, 0f, 0f);
        engine.Ball.LastTouchedByTeam = TeamId.Away;
        engine.Ball.LastTouchedByPlayerId = awayStriker.Id;

        for (int i = 0; i < 10 && engine.Rules.ActiveRestart != RestartKind.GoalKick; i++)
            engine.StepTick();

        Assert.Equal(RestartKind.GoalKick, engine.Rules.ActiveRestart);

        // Advance through Aftermath into TransitionJog.
        bool sawEncroachingSprintOut = false;
        for (int i = 0; i < 60; i++)
        {
            engine.StepTick();
            if (engine.Rules.SubPhase == StoppageSubPhase.TransitionJog &&
                awayStriker.Position.X < -Pitch.HalfLength + Pitch.PenaltyAreaLength)
            {
                if (awayStriker.LastCommand.Sprint && awayStriker.LastCommand.DesiredMoveDirectionXZ.X > 0.5f)
                {
                    sawEncroachingSprintOut = true;
                    break;
                }
            }
        }

        Assert.True(sawEncroachingSprintOut,
            "Encroaching opponent inside penalty area during GoalKick TransitionJog must sprint outward.");
    }

    // ---------------------------------------------------------------------------------------------
    // 5.2: Stamina drain vs recovery curve
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void StaminaCurve_ActiveHalfDrainLandsInRealisticBand_AndPreservesCapacityScaling()
    {
        var execution = new FootballerExecutionSystem(Pitch);
        var ball = new BallState { Position = new Vector3(0f, 0.11f, 0f) };

        FootballerState standard = MakePlayer(1, TeamId.Home, 7, TacticalRole.Winger, new Vector3(-20f, 0f, 10f), 1f,
            new PlayerAttributes { StaminaCapacity = 1.0f });
        FootballerState lowCap = MakePlayer(2, TeamId.Away, 7, TacticalRole.Winger, new Vector3(20f, 0f, -10f), -1f,
            new PlayerAttributes { StaminaCapacity = 0.80f });
        var players = new List<FootballerState> { standard, lowCap };

        // Simulate a 240 s (45' broadcast) active half in 20 s cycles:
        // 7 s sprint (35%), 5 s fast jog (25%), 4.4 s light jog (22%), 3.6 s stand/walk (18%).
        int totalTicks = 240 * 60;
        int cycleTicks = 20 * 60;
        for (int tick = 0; tick < totalTicks; tick++)
        {
            int phase = tick % cycleTicks;
            float dirSign = (tick / 300) % 2 == 0 ? 1f : -1f;
            Vector2 dir = new(dirSign, 0f);

            FootballerCommand cmd;
            if (phase < 420) // 7 s sprint
                cmd = MoveCmd(dir, sprint: true);
            else if (phase < 720) // 5 s fast jog (> 4 m/s)
                cmd = MoveCmd(dir, sprint: false);
            else if (phase < 984) // 4.4 s light jog (~2.5 m/s)
                cmd = MoveCmd(dir * 0.45f, sprint: false);
            else // 3.6 s standing recovery
                cmd = FootballerCommand.Idle;

            standard.LastCommand = cmd;
            lowCap.LastCommand = cmd;
            execution.UpdateLocomotionOnly(players, ball, Dt);
        }

        Assert.InRange(standard.Stamina01, 0.58f, 0.80f);
        Assert.True(lowCap.Stamina01 < standard.Stamina01 - 0.02f,
            $"Lower StaminaCapacity (0.80) should drain more than 1.0: lowCap={lowCap.Stamina01:F3}, std={standard.Stamina01:F3}");
    }

    [Fact]
    public void StaminaCurve_ContinuousNonStopSprintingStillDrainsDeeply()
    {
        var execution = new FootballerExecutionSystem(Pitch);
        var ball = new BallState { Position = Vector3.Zero };
        FootballerState sprinter = MakePlayer(1, TeamId.Home, 9, TacticalRole.Striker, Vector3.Zero, 1f);
        var players = new List<FootballerState> { sprinter };

        for (int tick = 0; tick < 180 * 60; tick++)
        {
            float dirSign = (tick / 240) % 2 == 0 ? 1f : -1f;
            sprinter.LastCommand = MoveCmd(new Vector2(dirSign, 0f), sprint: true);
            execution.UpdateLocomotionOnly(players, ball, Dt);
        }

        Assert.True(sprinter.Stamina01 < 0.50f,
            $"Continuous 180 s sprint must drain deeply below 50%, got {sprinter.Stamina01:P1}");
    }

    [Fact]
    public void Stamina_FifaTwoTier_SprintToZeroRecoversOnlyToLoweredMaxCap()
    {
        var execution = new FootballerExecutionSystem(Pitch);
        var ball = new BallState { Position = Vector3.Zero };
        FootballerState player = MakePlayer(1, TeamId.Home, 9, TacticalRole.Striker, Vector3.Zero, 1f);
        var players = new List<FootballerState> { player };

        // Sprint nonstop for 60 seconds: short-term energy drains to ~0%, permanent cap erodes below 100%.
        for (int tick = 0; tick < 60 * 60; tick++)
        {
            float dirSign = (tick / 240) % 2 == 0 ? 1f : -1f;
            player.LastCommand = MoveCmd(new Vector2(dirSign, 0f), sprint: true);
            execution.UpdateLocomotionOnly(players, ball, Dt);
        }

        Assert.True(player.Stamina01 <= 0.05f,
            $"60 s nonstop sprint should drain short-term stamina to ~0%, got {player.Stamina01:P1}");
        float loweredCap = player.MaxStamina01;
        Assert.InRange(loweredCap, 0.70f, 0.92f);

        // Stand still for 25 seconds to recover: short-term stamina refills up to loweredCap, NEVER back to 100%.
        for (int tick = 0; tick < 25 * 60; tick++)
        {
            player.LastCommand = FootballerCommand.Idle;
            execution.UpdateLocomotionOnly(players, ball, Dt);
        }

        Assert.InRange(player.Stamina01, loweredCap - 0.01f, loweredCap + 0.0001f);
        Assert.True(player.Stamina01 < 0.93f,
            $"Recovered stamina must remain capped at permanent ceiling {loweredCap:P1}, got {player.Stamina01:P1}");
    }

    [Fact]
    public void Stamina_StartingFatiguedAt29Percent_NeverRecoversAboveStartingCapDuringMatch()
    {
        var execution = new FootballerExecutionSystem(Pitch);
        var ball = new BallState { Position = Vector3.Zero };
        FootballerState tired = MakePlayer(1, TeamId.Home, 9, TacticalRole.Striker, Vector3.Zero, 1f);
        tired.Stamina01 = 0.29f;
        tired.MaxStamina01 = 0.29f;
        var players = new List<FootballerState> { tired };

        // Rest / walk for 60 seconds: must never recover above the 29% pre-match starting cap.
        for (int tick = 0; tick < 60 * 60; tick++)
        {
            tired.LastCommand = FootballerCommand.Idle;
            execution.UpdateLocomotionOnly(players, ball, Dt);
        }

        Assert.True(tired.Stamina01 <= 0.2901f,
            $"Starting at 29% condition must never recover above 29% mid-match, got {tired.Stamina01:P1}");
        Assert.True(tired.MaxStamina01 <= 0.2901f);
    }

    // ---------------------------------------------------------------------------------------------
    // 5.4: Dynamic stoppage time, neutral-phase whistle, & 2-pass capsule separation
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void DynamicStoppageTime_ExtendsMatchHalfPastRegulation_AndNormalizesSecondHalfClock()
    {
        var rules = new MatchRulesEngine(Pitch, transitionMode: StoppageTransitionMode.InstantReady);
        var players = new List<FootballerState>
        {
            MakePlayer(8, TeamId.Home, 8, TacticalRole.CentralMidfielder, new Vector3(-5f, 0f, 0f), 1f),
            MakePlayer(9, TeamId.Home, 9, TacticalRole.Striker, new Vector3(0f, 0f, 0f), 1f),
            MakePlayer(12, TeamId.Away, 1, TacticalRole.Goalkeeper, new Vector3(45f, 0f, 0f), -1f),
            MakePlayer(13, TeamId.Away, 4, TacticalRole.CenterBack, new Vector3(15f, 0f, 0f), -1f)
        };
        var ball = new BallState { Position = Vector3.Zero };
        const float halfSeconds = 240f;

        // Start near the end of a 240 s half with a foul stoppage to accumulate added time.
        rules.StartScenario(238f, MatchPeriod.FirstHalf, 0, 0, "StoppageTimeCheck");
        Assert.True(rules.EvaluateTackleFoul(13, 9, new Vector3(5f, 0f, 0f), 0.85f, players, ball));

        // Clear the 0.25 s InstantReady pause and step past 240.0 s in midfield.
        ball.Position = Vector3.Zero;
        ball.Velocity = Vector3.Zero;
        bool sawAddedTimeBeforeWhistle = false;
        bool reachedHalfTime = false;
        for (int i = 0; i < 1200; i++)
        {
            rules.StepRules(players, ball, halfSeconds, Dt);
            if (rules.Phase == MatchPhase.FirstHalf && rules.MatchClockSeconds > halfSeconds + 0.5f)
            {
                MatchDisplayClockSnapshot snap = MatchDisplayClock.Evaluate(
                    rules.MatchClockSeconds, halfSeconds, rules.Period, rules.Phase);
                if (snap.HasAddedTime)
                    sawAddedTimeBeforeWhistle = true;
            }
            if (rules.Phase == MatchPhase.HalfTime)
            {
                reachedHalfTime = true;
                break;
            }
        }

        Assert.True(sawAddedTimeBeforeWhistle, "Expected MatchDisplayClock to show added time before HalfTime.");
        Assert.True(reachedHalfTime, "HalfTime whistle never blew after stoppage time.");

        // Step across HalfTime pause into SecondHalf and confirm clock normalizes cleanly to 240 s (45:00 2ND).
        for (int i = 0; i < 60 && rules.Phase != MatchPhase.SecondHalf; i++)
            rules.StepRules(players, ball, halfSeconds, Dt);

        Assert.Equal(MatchPhase.SecondHalf, rules.Phase);
        Assert.Equal(MatchPeriod.SecondHalf, rules.Period);
        Assert.InRange(rules.MatchClockSeconds, halfSeconds - 0.1f, halfSeconds + 0.2f);
        MatchDisplayClockSnapshot secondHalfOpen = MatchDisplayClock.Evaluate(
            rules.MatchClockSeconds, halfSeconds, rules.Period, rules.Phase);
        Assert.False(secondHalfOpen.HasAddedTime);
        Assert.Equal("2ND", secondHalfOpen.HalfBadge);
    }

    [Fact]
    public void NeutralPhaseWhistle_DelaysWhenBallIsInPenaltyBox_AndBlowsOnceClearedToMidfield()
    {
        var rules = new MatchRulesEngine(Pitch, transitionMode: StoppageTransitionMode.InstantReady);
        var players = new List<FootballerState>
        {
            MakePlayer(9, TeamId.Home, 9, TacticalRole.Striker, new Vector3(44f, 0f, 2f), 1f),
            MakePlayer(12, TeamId.Away, 1, TacticalRole.Goalkeeper, new Vector3(50f, 0f, 0f), -1f)
        };
        const float halfSeconds = 240f;
        // Start just past minimum added time (~5.28 s on a 240 s half) with the ball inside the box.
        rules.StartScenario(245.5f, MatchPeriod.FirstHalf, 0, 0, "NeutralWhistle");
        var ball = new BallState { Position = new Vector3(44f, 0.11f, 2f) };

        for (int i = 0; i < 30; i++)
            rules.StepRules(players, ball, halfSeconds, Dt);

        Assert.Equal(MatchPhase.FirstHalf, rules.Phase);

        // Move ball into neutral midfield -> whistle blows immediately.
        ball.Position = Vector3.Zero;
        rules.StepRules(players, ball, halfSeconds, Dt);
        Assert.Equal(MatchPhase.HalfTime, rules.Phase);
    }

    [Fact]
    public void ResolvePlayerCollisions_TwoPassRelaxation_SeparatesCrowdedBoxPile()
    {
        var execution = new FootballerExecutionSystem(Pitch);
        var ball = new BallState { Position = new Vector3(40f, 0.11f, 0f) };
        var players = new List<FootballerState>
        {
            MakePlayer(1, TeamId.Home, 9, TacticalRole.Striker, new Vector3(40.00f, 0f, 0.00f), 1f),
            MakePlayer(2, TeamId.Away, 4, TacticalRole.CenterBack, new Vector3(40.20f, 0f, 0.05f), -1f),
            MakePlayer(3, TeamId.Away, 5, TacticalRole.CenterBack, new Vector3(40.40f, 0f, -0.05f), -1f),
            MakePlayer(4, TeamId.Home, 10, TacticalRole.CentralMidfielder, new Vector3(40.10f, 0f, 0.25f), 1f)
        };

        for (int step = 0; step < 3; step++)
            execution.UpdateLocomotionOnly(players, ball, Dt);

        float minAllowed = FootballerState.CapsuleRadius * 2.0f - 0.04f;
        for (int i = 0; i < players.Count; i++)
        {
            for (int j = i + 1; j < players.Count; j++)
            {
                float dist = Vector2.Distance(
                    new Vector2(players[i].Position.X, players[i].Position.Z),
                    new Vector2(players[j].Position.X, players[j].Position.Z));
                Assert.True(dist >= minAllowed,
                    $"Players #{players[i].Id} and #{players[j].Id} overlapped in box pile: dist={dist:F3} m (min {minAllowed:F3} m)");
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // 5.5: GK kit contrast against orange / amber outfield kits
    // ---------------------------------------------------------------------------------------------

    [Fact]
    public void ClubKitGenerator_OrangeOutfieldKit_NeverReceivesClashingAmberOrOrangeGoalkeeperStrip()
    {
        var orange = new KitRgb(232, 108, 24);
        var white = new KitRgb(242, 244, 248);
        KitRgb[] awayColors =
        {
            new(24, 52, 128),   // Navy
            new(240, 242, 245), // White
            new(26, 138, 66),   // Green
            new(44, 178, 228),  // Sky
            new(204, 28, 38),   // Red
        };

        for (int clubId = 1; clubId <= 20; clubId++)
        {
            foreach (KitRgb awayPrimary in awayColors)
            {
                MatchKitAssignment kits = ClubKitGenerator.ResolveMatchKits(
                    homeClubId: clubId, homeName: $"Valence Orange {clubId}", homePrimary: orange, homeSecondary: white,
                    awayClubId: 100 + clubId, awayName: $"Opponent {clubId}", awayPrimary: awayPrimary, awaySecondary: new KitRgb(28, 32, 38));

                Assert.False(
                    ClubKitGenerator.IsKeeperColorClash(kits.HomeGoalkeeper.JerseyPrimary, kits.HomeOutfield.JerseyPrimary),
                    $"Home GK {kits.HomeGoalkeeper.JerseyPrimary} clashed with Home orange {kits.HomeOutfield.JerseyPrimary} (club {clubId}).");
                Assert.False(
                    ClubKitGenerator.IsKeeperColorClash(kits.HomeGoalkeeper.JerseyPrimary, kits.AwayOutfield.JerseyPrimary),
                    $"Home GK {kits.HomeGoalkeeper.JerseyPrimary} clashed with Away {kits.AwayOutfield.JerseyPrimary} (club {clubId}).");
                Assert.False(
                    ClubKitGenerator.IsKeeperColorClash(kits.AwayGoalkeeper.JerseyPrimary, kits.HomeOutfield.JerseyPrimary),
                    $"Away GK {kits.AwayGoalkeeper.JerseyPrimary} clashed with Home orange {kits.HomeOutfield.JerseyPrimary} (club {clubId}).");
                Assert.NotEqual(kits.HomeGoalkeeper.JerseyPrimary, kits.AwayGoalkeeper.JerseyPrimary);
            }
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------

    private static FootballerState MakePlayer(
        int id,
        TeamId team,
        int shirt,
        TacticalRole role,
        Vector3 position,
        float facingX,
        PlayerAttributes? attributes = null) => new()
    {
        Id = id,
        Team = team,
        ShirtNumber = shirt,
        Role = role,
        Position = position,
        PreviousPosition = position,
        Velocity = Vector3.Zero,
        FacingXZ = new Vector2(facingX, 0f),
        Attributes = attributes ?? new PlayerAttributes(),
        Tendencies = PlayerTendencyProfile.ForRole(role),
        LastCommand = FootballerCommand.Idle
    };

    private static FootballerCommand MoveCmd(Vector2 dir, bool sprint)
    {
        Vector2 face = dir.LengthSquared() > 1e-4f ? Vector2.Normalize(dir) : Vector2.UnitX;
        return new FootballerCommand(
            dir, face, sprint, false, false, false, false, Vector3.Zero,
            KickIntentType.None, Vector3.Zero, 0f, 0f);
    }

    private static List<FootballerState> CreateSquadWithNearbyOpponents(out int takerId)
    {
        var list = new List<FootballerState>();
        takerId = 4;
        list.Add(MakePlayer(1, TeamId.Home, 1, TacticalRole.Goalkeeper, new Vector3(-48f, 0f, 0f), 1f));
        list.Add(MakePlayer(4, TeamId.Home, 4, TacticalRole.CenterBack, new Vector3(-17f, 0f, 4f), 1f));
        list.Add(MakePlayer(6, TeamId.Home, 6, TacticalRole.DefensiveMidfielder, new Vector3(-10f, 0f, -2f), 1f));
        list.Add(MakePlayer(8, TeamId.Home, 8, TacticalRole.CentralMidfielder, new Vector3(0f, 0f, 6f), 1f));
        list.Add(MakePlayer(9, TeamId.Home, 9, TacticalRole.Striker, new Vector3(18f, 0f, 0f), 1f));

        list.Add(MakePlayer(101, TeamId.Away, 1, TacticalRole.Goalkeeper, new Vector3(48f, 0f, 0f), -1f));
        list.Add(MakePlayer(104, TeamId.Away, 4, TacticalRole.CenterBack, new Vector3(22f, 0f, -4f), -1f));
        list.Add(MakePlayer(106, TeamId.Away, 6, TacticalRole.DefensiveMidfielder, new Vector3(4f, 0f, 2f), -1f));
        // Two opponents hovering 2-3 m from the offside spot (one even slightly behind the spot in -X).
        list.Add(MakePlayer(109, TeamId.Away, 9, TacticalRole.Striker, new Vector3(-18.2f, 0f, 4.5f), -1f));
        list.Add(MakePlayer(110, TeamId.Away, 10, TacticalRole.Winger, new Vector3(-13.8f, 0f, 2.5f), -1f));
        return list;
    }
}
