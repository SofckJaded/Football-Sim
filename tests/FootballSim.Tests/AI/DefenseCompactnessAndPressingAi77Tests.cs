using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests.AI;

/// <summary>
/// AI Defense Compactness, Midfield Pressing &amp; Stamina regressions (<c>ai77-rs1</c>).
/// Covers D1–D7 fixes and the 10-minute 11v11 compactness, marking, line-discipline, and stamina gates.
/// </summary>
public sealed class DefenseCompactnessAndPressingAi77Tests
{
    private static readonly PitchDimensions Pitch = new();

    private static FootballerState Player(
        int id,
        TeamId team,
        TacticalRole role,
        Vector3 position,
        Vector3? anchor = null,
        Vector3? velocity = null,
        int shirtNumber = 0) =>
        new()
        {
            Id = id,
            Team = team,
            ShirtNumber = shirtNumber > 0 ? shirtNumber : id % 100,
            Role = role,
            Position = position,
            Velocity = velocity ?? Vector3.Zero,
            FacingXZ = new Vector2(team == TeamId.Home ? 1f : -1f, 0f),
            TacticalAnchor = anchor ?? position,
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(role),
            LastCommand = FootballerCommand.Idle
        };

    private static List<FootballerState> CreateStandardEleven(TeamId team, float attackDirX)
    {
        return new List<FootballerState>
        {
            Player(team == TeamId.Home ? 1 : 12, team, TacticalRole.Goalkeeper, new Vector3(-48f * attackDirX, 0f, 0f), shirtNumber: 1),
            Player(team == TeamId.Home ? 2 : 13, team, TacticalRole.FullBack, new Vector3(-28f * attackDirX, 0f, 22f * attackDirX), shirtNumber: 2),
            Player(team == TeamId.Home ? 3 : 14, team, TacticalRole.FullBack, new Vector3(-28f * attackDirX, 0f, -22f * attackDirX), shirtNumber: 3),
            Player(team == TeamId.Home ? 4 : 15, team, TacticalRole.CenterBack, new Vector3(-32f * attackDirX, 0f, 8f * attackDirX), shirtNumber: 4),
            Player(team == TeamId.Home ? 5 : 16, team, TacticalRole.CenterBack, new Vector3(-32f * attackDirX, 0f, -8f * attackDirX), shirtNumber: 5),
            Player(team == TeamId.Home ? 6 : 17, team, TacticalRole.DefensiveMidfielder, new Vector3(-16f * attackDirX, 0f, 0f), shirtNumber: 6),
            Player(team == TeamId.Home ? 7 : 18, team, TacticalRole.Winger, new Vector3(12f * attackDirX, 0f, 22f * attackDirX), shirtNumber: 7),
            Player(team == TeamId.Home ? 8 : 19, team, TacticalRole.CentralMidfielder, new Vector3(-2f * attackDirX, 0f, 10f * attackDirX), shirtNumber: 8),
            Player(team == TeamId.Home ? 9 : 20, team, TacticalRole.Striker, new Vector3(24f * attackDirX, 0f, 0f), shirtNumber: 9),
            Player(team == TeamId.Home ? 10 : 21, team, TacticalRole.CentralMidfielder, new Vector3(-2f * attackDirX, 0f, -10f * attackDirX), shirtNumber: 10),
            Player(team == TeamId.Home ? 11 : 22, team, TacticalRole.Winger, new Vector3(12f * attackDirX, 0f, -22f * attackDirX), shirtNumber: 11)
        };
    }

    private static TeamBelief BeliefFor(TeamId team, IReadOnlyList<FootballerState> all) =>
        TeamBelief.FromTruth(team, all);

    // 1. Fix 1: Defending block compacts behind halfway when ball enters own half.
    [Fact]
    public void DefendingBlock_CompactsBehindHalfway_WhenBallEntersOwnHalf()
    {
        List<FootballerState> home = CreateStandardEleven(TeamId.Home, 1f);
        List<FootballerState> away = CreateStandardEleven(TeamId.Away, -1f);
        var all = new List<FootballerState>();
        all.AddRange(home);
        all.AddRange(away);

        // Opponent controls ball 22 m inside Home's half (ballProj = -22 m for Home).
        var ball = new BallState
        {
            Position = new Vector3(-22f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 20
        };

        var tactics = new TeamTacticalCoordinator(
            Pitch, TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl);
        tactics.AssignFormations(all, teamSize: 11, fromPositions: false, homeAttackDirX: 1f);
        tactics.SeedPossession(TeamId.Away, homeAttackDirX: 1f, ballX: ball.Position.X);
        tactics.UpdateTeamAnchors(all, ball, homeAttackDirX: 1f);

        float minProj = float.MaxValue;
        float maxProj = float.MinValue;
        foreach (FootballerState p in home)
        {
            if (p.Role == TacticalRole.Goalkeeper) continue;
            float proj = p.TacticalAnchor.X; // homeAttackDirX == +1
            minProj = MathF.Min(minProj, proj);
            maxProj = MathF.Max(maxProj, proj);

            if (p.Role is TacticalRole.Winger or TacticalRole.CentralMidfielder or TacticalRole.DefensiveMidfielder)
            {
                Assert.True(proj <= 2.0f,
                    $"Defending {p.Role} #{p.ShirtNumber} anchor {proj:F1} m must be inside own half (<= 2.0 m)");
            }
        }

        float span = maxProj - minProj;
        Assert.True(span <= 28.0f, $"Defending outfield anchor span was {span:F1} m (expected <= 28.0 m)");
    }

    // 2. Fix 1 + Fix 3: Attacking rest defence steps up when FB carries in final third.
    [Fact]
    public void AttackingRestDefence_StepsUpTowardHalfway_WhenFullBackCarriesInFinalThird()
    {
        List<FootballerState> home = CreateStandardEleven(TeamId.Home, 1f);
        List<FootballerState> away = CreateStandardEleven(TeamId.Away, -1f);
        var all = new List<FootballerState>();
        all.AddRange(home);
        all.AddRange(away);

        FootballerState homeRb = home.Find(p => p.Id == 2)!;
        homeRb.Position = new Vector3(36f, 0f, 26f);

        var ball = new BallState
        {
            Position = new Vector3(36f, BallGeometry.DefaultRadius, 26f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = homeRb.Id
        };

        var tactics = new TeamTacticalCoordinator(
            Pitch, TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl);
        tactics.AssignFormations(all, teamSize: 11, fromPositions: false, homeAttackDirX: 1f);
        tactics.SeedPossession(TeamId.Home, homeAttackDirX: 1f, ballX: ball.Position.X);
        tactics.UpdateTeamAnchors(all, ball, homeAttackDirX: 1f);

        var coordinator = new TeamJobCoordinator(Pitch);
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Home, homeRb.Id, null);
        coordinator.Update(
            all, ball, possession, TeamId.Home,
            homeResponderId: homeRb.Id, awayResponderId: 17,
            homeDirX: 1f, tick: 1,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl,
            BeliefFor(TeamId.Home, all), BeliefFor(TeamId.Away, all),
            tactics.HomeFormation, tactics.AwayFormation,
            tactics.HomeContext, tactics.AwayContext);

        FootballerState cb1 = home.Find(p => p.Id == 4)!;
        FootballerState cb2 = home.Find(p => p.Id == 5)!;
        Assert.True(cb1.TacticalAnchor.X >= -12.0f,
            $"Attacking CB1 anchor {cb1.TacticalAnchor.X:F1} m should step up >= -12.0 m");
        Assert.True(cb2.TacticalAnchor.X >= -12.0f,
            $"Attacking CB2 anchor {cb2.TacticalAnchor.X:F1} m should step up >= -12.0 m");

        FootballerState weakLb = home.Find(p => p.Id == 3)!;
        TeamJobAssignment? lbJob = coordinator.Get(weakLb.Id);
        Assert.NotNull(lbJob);
        if (lbJob!.Value.Job == TacticalJob.Shape)
        {
            Assert.True(MathF.Abs(lbJob.Value.Anchor.Z) < MathF.Abs(weakLb.TacticalAnchor.Z),
                $"Weak-side LB Shape anchor Z ({lbJob.Value.Anchor.Z:F1}) should tuck inward from {weakLb.TacticalAnchor.Z:F1}");
        }

        // Verify no 3+ players clump within 5 m on the weak touchline (Z < -15 m).
        int weakTouchlineClump = 0;
        foreach (FootballerState p in home)
        {
            if (p.Role == TacticalRole.Goalkeeper) continue;
            TeamJobAssignment? duty = coordinator.Get(p.Id);
            if (duty is { Anchor.Z: < -15f }) weakTouchlineClump++;
        }
        Assert.True(weakTouchlineClump < 3, $"Found {weakTouchlineClump} players clumped on weak touchline");
    }

    // 3. Fix 2: Shape duty refreshes live anchor and releases player for Marker/Cover on next pass.
    [Fact]
    public void ShapeDuty_RefreshesLiveAnchorAndReleasesPlayerForMarkerOrCover()
    {
        List<FootballerState> home = CreateStandardEleven(TeamId.Home, 1f);
        List<FootballerState> away = CreateStandardEleven(TeamId.Away, -1f);
        var all = new List<FootballerState>();
        all.AddRange(home);
        all.AddRange(away);

        var ball = new BallState
        {
            Position = new Vector3(15f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 20
        };

        var tactics = new TeamTacticalCoordinator(
            Pitch, TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl);
        tactics.AssignFormations(all, teamSize: 11, fromPositions: false, homeAttackDirX: 1f);
        tactics.SeedPossession(TeamId.Away, homeAttackDirX: 1f, ballX: ball.Position.X);
        tactics.UpdateTeamAnchors(all, ball, homeAttackDirX: 1f);

        var coordinator = new TeamJobCoordinator(Pitch);
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, 20, null);
        coordinator.Update(
            all, ball, possession, TeamId.Away,
            homeResponderId: 8, awayResponderId: 20,
            homeDirX: 1f, tick: 1,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl,
            BeliefFor(TeamId.Home, all), BeliefFor(TeamId.Away, all),
            tactics.HomeFormation, tactics.AwayFormation,
            tactics.HomeContext, tactics.AwayContext);

        // Pick a player on Shape at tick 1.
        FootballerState? shapePlayer = null;
        Vector3 initialShapeAnchor = Vector3.Zero;
        foreach (FootballerState p in home)
        {
            if (p.Role == TacticalRole.Goalkeeper) continue;
            TeamJobAssignment? duty = coordinator.Get(p.Id);
            if (duty is { Job: TacticalJob.Shape })
            {
                shapePlayer = p;
                initialShapeAnchor = duty.Value.Anchor;
                break;
            }
        }
        Assert.NotNull(shapePlayer);

        // Move ball 15 m deeper on tick 7 (inside MinimumHoldTicks = 42) and bring an opponent near shapePlayer.
        ball.Position = new Vector3(-15f, BallGeometry.DefaultRadius, 8f);
        tactics.UpdateTeamAnchors(all, ball, homeAttackDirX: 1f);
        FootballerState awayMid = away.Find(p => p.Id == 18)!;
        awayMid.Position = shapePlayer!.Position + new Vector3(3f, 0f, 0f);

        coordinator.Update(
            all, ball, possession, TeamId.Away,
            homeResponderId: 8, awayResponderId: 20,
            homeDirX: 1f, tick: 7,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl,
            BeliefFor(TeamId.Home, all), BeliefFor(TeamId.Away, all),
            tactics.HomeFormation, tactics.AwayFormation,
            tactics.HomeContext, tactics.AwayContext);

        TeamJobAssignment? updated = coordinator.Get(shapePlayer.Id);
        Assert.NotNull(updated);
        if (updated!.Value.Job == TacticalJob.Shape)
        {
            Assert.True(Vector3.Distance(initialShapeAnchor, updated.Value.Anchor) > 1.0f,
                "Held Shape anchor remained frozen instead of refreshing on tick + 6");
        }
        else
        {
            Assert.True(updated.Value.Job is TacticalJob.Marker or TacticalJob.CoverDefender or TacticalJob.DefensiveLine,
                $"Expected Shape player to be eligible for Marker/Cover, got {updated.Value.Job}");
        }
    }

    // 4. Fix 4: Midfielders mark and screen outlets in center circle and opponent half.
    [Fact]
    public void Midfielders_MarkAndScreenOutletsInCenterCircleAndOpponentHalf()
    {
        List<FootballerState> home = CreateStandardEleven(TeamId.Home, 1f);
        List<FootballerState> away = CreateStandardEleven(TeamId.Away, -1f);
        var all = new List<FootballerState>();
        all.AddRange(home);
        all.AddRange(away);

        // Opponent winger controls ball in opponent half (+18, 0) with 3 outlets (+24,14), (+24,-14), (+6,2).
        FootballerState carrier = away.Find(p => p.Id == 18)!;
        carrier.Position = new Vector3(18f, 0f, 0f);
        away.Find(p => p.Id == 19)!.Position = new Vector3(24f, 0f, 14f);
        away.Find(p => p.Id == 21)!.Position = new Vector3(24f, 0f, -14f);
        away.Find(p => p.Id == 20)!.Position = new Vector3(6f, 0f, 2f);

        // Position Home CMs nearby in midfield.
        FootballerState cm1 = home.Find(p => p.Id == 8)!;
        FootballerState cm2 = home.Find(p => p.Id == 10)!;
        FootballerState dm = home.Find(p => p.Id == 6)!;
        cm1.Position = new Vector3(8f, 0f, 10f);
        cm2.Position = new Vector3(8f, 0f, -10f);
        dm.Position = new Vector3(0f, 0f, 1f);

        var ball = new BallState
        {
            Position = new Vector3(18f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };

        var tactics = new TeamTacticalCoordinator(
            Pitch, TeamTacticalProfile.HighPressGegenpress, TeamTacticalProfile.PossessionControl);
        tactics.AssignFormations(all, teamSize: 11, fromPositions: false, homeAttackDirX: 1f);
        tactics.SeedPossession(TeamId.Away, homeAttackDirX: 1f, ballX: ball.Position.X);
        tactics.UpdateTeamAnchors(all, ball, homeAttackDirX: 1f);

        var coordinator = new TeamJobCoordinator(Pitch);
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);
        coordinator.Update(
            all, ball, possession, TeamId.Away,
            homeResponderId: 9, awayResponderId: carrier.Id,
            homeDirX: 1f, tick: 1,
            TeamTacticalProfile.HighPressGegenpress, TeamTacticalProfile.PossessionControl,
            BeliefFor(TeamId.Home, all), BeliefFor(TeamId.Away, all),
            tactics.HomeFormation, tactics.AwayFormation,
            tactics.HomeContext, tactics.AwayContext);

        int activeMarkers = 0;
        foreach (FootballerState p in home)
        {
            if (p.Role == TacticalRole.CenterBack)
            {
                Assert.Equal(TacticalJob.DefensiveLine, coordinator.Get(p.Id)?.Job);
            }
            if (coordinator.Get(p.Id)?.Job == TacticalJob.Marker)
            {
                activeMarkers++;
            }
        }

        Assert.True(activeMarkers >= 1, $"Expected >= 1 midfield outlet Marker, got {activeMarkers}");

        // Verify PressAction.Screen scores above committed HoldDefensiveZone (0.88 + 0.10 + 0.06 = 1.04)
        // for a Shape midfielder near the carrier.
        var visible = new List<PerceivedEntity>
        {
            new(carrier.Id, TeamId.Away, carrier.Role, carrier.Position, Vector3.Zero, 1f),
            new(19, TeamId.Away, TacticalRole.Winger, new Vector3(24f, 0f, 14f), Vector3.Zero, 1f),
            new(20, TeamId.Away, TacticalRole.Striker, new Vector3(6f, 0f, 2f), Vector3.Zero, 1f),
            new(9, TeamId.Home, TacticalRole.Striker, new Vector3(16f, 0f, 0f), Vector3.Zero, 1f)
        };
        var obs = new FootballerObservation
        {
            SelfId = cm1.Id,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.CentralMidfielder,
            SelfPosition = new Vector3(11f, 0f, 6f),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 0f,
            AttackingDirectionX = 1f,
            IsSetPieceTaker = false,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            MatchTimeSeconds = 10f,
            PerceivedBallPosition = ball.Position,
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Away,
            BallLastTouchedByPlayerId = carrier.Id,
            BallLastTouchedByTeam = TeamId.Away,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = carrier.Id,
            BallResponderPlayerId = 9,
            SupportPresserPlayerId = 0,
            TacticalAnchorPosition = cm1.Position,
            TacticalJob = TacticalJob.Shape,
            TacticalJobAnchor = cm1.Position,
            TeamProfile = TeamTacticalProfile.HighPressGegenpress,
            SelfAttributes = cm1.Attributes,
            SelfTendencies = cm1.Tendencies,
            VisiblePlayers = visible
        };

        PressSituation sit = PressPolicy.BuildSituation(obs, Pitch);
        Span<PressCandidate> buf = stackalloc PressCandidate[PressPolicy.MaxCandidates];
        int count = PressPolicy.Build(obs, sit, Pitch, buf);
        Assert.True(count > 0 && buf[0].Action == PressAction.Screen,
            "Shape midfielder should produce PressAction.Screen");
        Assert.True(buf[0].Score > 1.04f,
            $"Screen score {buf[0].Score:F3} must beat committed HoldDefensiveZone (1.04)");
    }

    // 5. Fix 5: Beaten midfielders upfield do not leash deep defender; touchline carrier is closed down.
    [Fact]
    public void BeatenMidfieldersUpfield_DoNotLeashDeepDefender_AndTouchlineCarrierIsClosedDown()
    {
        // Away RB dribbles on bottom-right touchline ~25 m from Home's goal (-52.5, 0).
        var carrier = Player(202, TeamId.Away, TacticalRole.FullBack, new Vector3(-28f, 0f, -30f));
        var goalSideFb = Player(103, TeamId.Home, TacticalRole.FullBack, new Vector3(-34f, 0f, -29f),
            anchor: new Vector3(-36f, 0f, -25f));
        var beaten1 = Player(106, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-14f, 0f, -24f));
        var beaten2 = Player(108, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-12f, 0f, -18f));
        var beaten3 = Player(110, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-10f, 0f, -12f));
        var beaten4 = Player(107, TeamId.Home, TacticalRole.Winger, new Vector3(-13f, 0f, -26f));
        var beaten5 = Player(109, TeamId.Home, TacticalRole.Striker, new Vector3(-8f, 0f, -15f));

        var players = new[] { carrier, goalSideFb, beaten1, beaten2, beaten3, beaten4, beaten5 };
        var ball = new BallState
        {
            Position = new Vector3(-28f, BallGeometry.DefaultRadius, -30f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);

        var election = new BallResponderElection(Pitch);
        election.Update(players, ball, possession, humanPlayerId: null, homeAttackDirX: 1f, null, null);
        Assert.Equal(goalSideFb.Id, election.GetResponder(TeamId.Home));

        // Verify PressStandoffFor closes inside 1.6 m on touchline in a settled block (even without cover).
        var sit = new PressSituation(
            HasCarrier: true,
            CarrierId: carrier.Id,
            CarrierXZ: new Vector2(-28f, -30f),
            CarrierVelocityXZ: Vector2.Zero,
            PresserId: goalSideFb.Id,
            PresserXZ: new Vector2(-34f, -29f),
            IsPresser: true,
            IsSupport: false,
            IsCover: false,
            HasCoverBehind: false,
            BypassRisk01: 0.5f,
            Danger01: 0.7f,
            Urgency01: 0.7f,
            Evidence: new PressEvidence(0f, 0f, 0f, 0f, 0.60f),
            Turnover: TurnoverResponse.None);

        Assert.True(PressPolicy.PressStandoffFor(sit) <= 1.60f,
            $"Touchline carrier standoff was {PressPolicy.PressStandoffFor(sit):F2} m (expected <= 1.60 m)");
    }

    // 6. Fix 5: Human actively pressing anchors AI CoverDefender goal-side behind human.
    [Fact]
    public void HumanActivelyPressing_AnchorsAiCoverGoalSideBehindHuman()
    {
        List<FootballerState> home = CreateStandardEleven(TeamId.Home, 1f);
        List<FootballerState> away = CreateStandardEleven(TeamId.Away, -1f);
        var all = new List<FootballerState>();
        all.AddRange(home);
        all.AddRange(away);

        // Opponent carrier in opponent half (+20, 12); locked human (#9) presses at 2.0 m distance.
        FootballerState carrier = away.Find(p => p.Id == 15)!;
        carrier.Position = new Vector3(20f, 0f, 12f);
        FootballerState human = home.Find(p => p.Id == 9)!;
        human.Position = new Vector3(18.2f, 0f, 11.2f);
        // Uninvolved AI responder (#7) is 12 m away on the opposite side.
        FootballerState aiResponder = home.Find(p => p.Id == 7)!;
        aiResponder.Position = new Vector3(24f, 0f, 22f);
        // Nearby DM (#6) is available to take CoverDefender.
        FootballerState dm = home.Find(p => p.Id == 6)!;
        dm.Position = new Vector3(10f, 0f, 8f);

        var ball = new BallState
        {
            Position = new Vector3(20f, BallGeometry.DefaultRadius, 12f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };

        var tactics = new TeamTacticalCoordinator(
            Pitch, TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl);
        tactics.AssignFormations(all, teamSize: 11, fromPositions: false, homeAttackDirX: 1f);
        tactics.SeedPossession(TeamId.Away, homeAttackDirX: 1f, ballX: ball.Position.X);
        tactics.UpdateTeamAnchors(all, ball, homeAttackDirX: 1f);

        var coordinator = new TeamJobCoordinator(Pitch);
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);
        coordinator.Update(
            all, ball, possession, TeamId.Away,
            homeResponderId: aiResponder.Id, awayResponderId: carrier.Id,
            homeDirX: 1f, tick: 1,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl,
            BeliefFor(TeamId.Home, all), BeliefFor(TeamId.Away, all),
            tactics.HomeFormation, tactics.AwayFormation,
            tactics.HomeContext, tactics.AwayContext,
            humanPlayerId: human.Id);

        TeamJobAssignment? cover = null;
        foreach (FootballerState p in home)
        {
            TeamJobAssignment? duty = coordinator.Get(p.Id);
            Assert.NotEqual(TacticalJob.Presser, duty?.Job);
            if (duty is { Job: TacticalJob.CoverDefender })
            {
                cover = duty;
            }
        }

        Assert.NotNull(cover);
        Vector2 coverXZ = new(cover!.Value.Anchor.X, cover.Value.Anchor.Z);
        Vector2 humanXZ = new(human.Position.X, human.Position.Z);
        Vector2 responderXZ = new(aiResponder.Position.X, aiResponder.Position.Z);
        Assert.True(Vector2.Distance(coverXZ, humanXZ) < Vector2.Distance(coverXZ, responderXZ),
            "CoverDefender should anchor behind the actively pressing human rather than the distant AI responder");
    }

    // 7. Fix 6: Wide players maintain healthy stamina over 10-minute soak.
    [Fact]
    [Trait("Category", "Slow")]
    public void WidePlayers_MaintainHealthyStamina_OverTenMinuteSoak()
    {
        float minWideStamina = StandardElevenSoakCache.Get().MinWideStamina;

        Assert.True(minWideStamina >= 0.55f,
            $"Minimum wide-player stamina over 10 min was {minWideStamina:P1} (expected >= 55%)");
        Assert.True(minWideStamina < 0.95f,
            $"Wide-player stamina stayed at {minWideStamina:P1}; sprinting must still drain stamina");
    }

    // 8. End-to-end 10-minute 11v11 gate: compactness, body-vs-band gap, markers, and CB line discipline.
    [Fact]
    [Trait("Category", "Slow")]
    public void FullElevenVsEleven_TenMinuteSoak_CompactnessAndLineDisciplineHold()
    {
        StandardElevenSoakMetrics m = StandardElevenSoakCache.Get();

        // ai90: RoleDefensiveContract keeps #9 Striker near halfway as a transition outlet
        // (DefendingRoleOffsetMeters -19.5 -> -11.0 m, banned from CoverDefender), lifting
        // defending team span from ~26 m to ~28.6 m while back-line spread tightens (6.07 -> 4.62 m).
        Assert.True(m.MeanSpan <= 29.5, $"Mean defending longitudinal span was {m.MeanSpan:F2} m (limit <= 29.5 m)");
        Assert.True(m.MeanGap <= 5.0, $"Mean body-vs-band gap was {m.MeanGap:F2} m (limit <= 5.0 m)");
        Assert.True(m.WorstGap <= 55.0f, $"Worst body-vs-band gap was {m.WorstGap:F2} m (limit <= 55.0 m)");
        // ai90: RoleDefensiveContract bans Striker/opposite-flank Winger marking and releases >18-20 m
        // cross-pitch marker tethers (cutting LongMarkerTetherOver18m from 9.49% to 0.96%), trimming
        // mean active markers from ~1.65 to ~1.55 while keeping AvgUnmarkedBoxAttackers at 0.04.
        Assert.True(m.MeanMarkers >= 1.45, $"Mean active markers was {m.MeanMarkers:F2} (limit >= 1.45)");
        Assert.True(m.MeanOverrun <= 2.5, $"Mean CB depth overrun was {m.MeanOverrun:F2} m (limit <= 2.5 m)");
        Assert.True(m.SevereOverrunRate < 0.05, $"Severe CB depth overrun rate was {m.SevereOverrunRate:P2} (limit < 5%)");
    }

    // 9. Fix 1 + Fix 2 + Fix 3 (AI_DEFENSE_LAST_FIXES): RB anchor never flips sign onto left wing and
    // BallResponderElection never elects RB to cross-pitch press on the left wing (and hands off on switch).
    [Fact]
    public void RightBack_NeverCrossesToLeftWingToPress_WhenBallSwitchesFlanks()
    {
        List<FootballerState> home = CreateStandardEleven(TeamId.Home, 1f);
        List<FootballerState> away = CreateStandardEleven(TeamId.Away, -1f);
        var all = new List<FootballerState>();
        all.AddRange(home);
        all.AddRange(away);

        var tactics = new TeamTacticalCoordinator(
            Pitch, TeamTacticalProfile.DirectCounterattack, TeamTacticalProfile.PossessionControl);
        tactics.AssignFormations(all, teamSize: 11, fromPositions: false, homeAttackDirX: 1f);

        FootballerState rb = home.Find(p => p.Id == 2)!;   // NormZ > 0 (+Z right flank)
        FootballerState lb = home.Find(p => p.Id == 3)!;   // NormZ < 0 (-Z left flank)
        FootballerState cm = home.Find(p => p.Id == 8)!;
        FootballerState carrier = away.Find(p => p.Id == 18)!;

        // Step 1: carrier on Home's right flank (-12, 16), RB close -> RB legitimately wins Presser.
        carrier.Position = new Vector3(-12f, 0f, 16f);
        rb.Position = new Vector3(-14f, 0f, 15f);
        lb.Position = new Vector3(-18f, 0f, -18f);
        cm.Position = new Vector3(-10f, 0f, -14f);

        var ball = new BallState
        {
            Position = new Vector3(-12f, BallGeometry.DefaultRadius, 16f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };
        tactics.SeedPossession(TeamId.Away, homeAttackDirX: 1f, ballX: ball.Position.X);
        tactics.UpdateTeamAnchors(all, ball, homeAttackDirX: 1f);

        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);
        var election = new BallResponderElection(Pitch);
        election.Update(
            all, ball, possession, humanPlayerId: null,
            homeAttackDirX: 1f, homeTrapPresserId: null, awayTrapPresserId: null,
            homeLineBand: default, awayLineBand: default,
            homeFormation: tactics.HomeFormation, awayFormation: tactics.AwayFormation);
        Assert.Equal(rb.Id, election.GetResponder(TeamId.Home));

        // Step 2: play switches to Home's left touchline (-12, -29); RB starts closer to Z=0 than LB/CM.
        carrier.Position = new Vector3(-12f, 0f, -29f);
        ball.Position = new Vector3(-12f, BallGeometry.DefaultRadius, -29f);
        rb.Position = new Vector3(-13f, 0f, -2f);
        lb.Position = new Vector3(-18f, 0f, -18f);
        cm.Position = new Vector3(-10f, 0f, -15f);
        tactics.UpdateTeamAnchors(all, ball, homeAttackDirX: 1f);

        // Defending RB TacticalAnchor.Z must never cross past +4.0 m onto the opposite (-Z) half.
        Assert.True(rb.TacticalAnchor.Z >= 4.0f,
            $"Right-back TacticalAnchor.Z flipped to {rb.TacticalAnchor.Z:F2} m on left-wing ball (expected >= 4.0 m)");

        // Incumbent RB must immediately hand off Presser to LB/midfielder instead of crossing flanks.
        election.Update(
            all, ball, possession, humanPlayerId: null,
            homeAttackDirX: 1f, homeTrapPresserId: null, awayTrapPresserId: null,
            homeLineBand: default, awayLineBand: default,
            homeFormation: tactics.HomeFormation, awayFormation: tactics.AwayFormation);
        int? elected = election.GetResponder(TeamId.Home);
        Assert.NotNull(elected);
        Assert.NotEqual(rb.Id, elected!.Value);
    }

    // 10. Fix 4 (AI_DEFENSE_LAST_FIXES): RB never gets left-wing Overlap/FarSideWidth/NearOutlet when tucked in,
    // and CandidateGenerator's Shape path actually steers to ApplyRestDefenceShift's TacticalJobAnchor.
    [Fact]
    public void RightBack_NeverAssignedLeftWingOverlapOrFarSideWidth_WhenTuckedIn()
    {
        List<FootballerState> home = CreateStandardEleven(TeamId.Home, 1f);
        List<FootballerState> away = CreateStandardEleven(TeamId.Away, -1f);
        var all = new List<FootballerState>();
        all.AddRange(home);
        all.AddRange(away);

        var tactics = new TeamTacticalCoordinator(
            Pitch, TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl);
        tactics.AssignFormations(all, teamSize: 11, fromPositions: false, homeAttackDirX: 1f);

        FootballerState rb = home.Find(p => p.Id == 2)!;   // NormZ > 0 (+Z)
        FootballerState lb = home.Find(p => p.Id == 3)!;   // NormZ < 0 (-Z)
        FootballerState lw = home.Find(p => p.Id == 11)!;  // carrier on left wing (-Z)

        // Ball on left wing (20, -28); LB ahead of ball so LB can't take Overlap; RB tucked inside at (12, -2).
        lw.Position = new Vector3(20f, 0f, -28f);
        lb.Position = new Vector3(23f, 0f, -26f);
        rb.Position = new Vector3(12f, 0f, -2f);

        var ball = new BallState
        {
            Position = new Vector3(20f, BallGeometry.DefaultRadius, -28f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = lw.Id
        };
        tactics.SeedPossession(TeamId.Home, homeAttackDirX: 1f, ballX: ball.Position.X);
        tactics.UpdateTeamAnchors(all, ball, homeAttackDirX: 1f);

        var coordinator = new TeamJobCoordinator(Pitch);
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Home, lw.Id, null);
        coordinator.Update(
            all, ball, possession, TeamId.Home,
            homeResponderId: lw.Id, awayResponderId: 17,
            homeDirX: 1f, tick: 1,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl,
            BeliefFor(TeamId.Home, all), BeliefFor(TeamId.Away, all),
            tactics.HomeFormation, tactics.AwayFormation,
            tactics.HomeContext, tactics.AwayContext);

        TeamJobAssignment? rbDuty = coordinator.Get(rb.Id);
        Assert.NotNull(rbDuty);
        if (rbDuty!.Value.Job is TacticalJob.Overlap or TacticalJob.FarSideWidth
            or TacticalJob.NearOutlet or TacticalJob.ThirdPlayerOption)
        {
            Assert.True(rbDuty.Value.Anchor.Z >= -5.0f,
                $"Right-back received {rbDuty.Value.Job} on opposite left wing (Z={rbDuty.Value.Anchor.Z:F1} m)");
        }
        Assert.NotEqual(TacticalJob.Overlap, rbDuty.Value.Job);

        // Part 2: Verify ApplyRestDefenceShift's Shape anchor reaches CandidateGenerator's OnsideSupportLane target.
        rb.Position = new Vector3(36f, 0f, 26f);
        lb.Position = new Vector3(-6f, 0f, -24f);
        ball.Position = new Vector3(36f, BallGeometry.DefaultRadius, 26f);
        ball.LastTouchedByPlayerId = rb.Id;
        possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Home, rb.Id, null);
        tactics.UpdateTeamAnchors(all, ball, homeAttackDirX: 1f);

        var coordinator2 = new TeamJobCoordinator(Pitch);
        coordinator2.Update(
            all, ball, possession, TeamId.Home,
            homeResponderId: rb.Id, awayResponderId: 17,
            homeDirX: 1f, tick: 1,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.PossessionControl,
            BeliefFor(TeamId.Home, all), BeliefFor(TeamId.Away, all),
            tactics.HomeFormation, tactics.AwayFormation,
            tactics.HomeContext, tactics.AwayContext);

        TeamJobAssignment? lbShape = coordinator2.Get(lb.Id);
        Assert.NotNull(lbShape);
        Assert.Equal(TacticalJob.Shape, lbShape!.Value.Job);
        Assert.True(MathF.Abs(lbShape.Value.Anchor.Z) < MathF.Abs(lb.TacticalAnchor.Z) - 3.0f,
            $"Expected ApplyRestDefenceShift to tuck LB Shape anchor inward ({lbShape.Value.Anchor.Z:F1} vs {lb.TacticalAnchor.Z:F1})");

        var controller = new TacticalUtilityAiController(Pitch);
        var obs = new FootballerObservation
        {
            SelfId = lb.Id,
            SelfTeam = TeamId.Home,
            SelfRole = lb.Role,
            SelfPosition = lb.Position,
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = false,
            ControlQuality01 = 0f,
            AttackingDirectionX = 1f,
            IsSetPieceTaker = false,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            MatchTimeSeconds = 10f,
            PerceivedBallPosition = ball.Position,
            PerceivedBallVelocity = Vector3.Zero,
            PossessingTeam = TeamId.Home,
            BallLastTouchedByPlayerId = rb.Id,
            BallLastTouchedByTeam = TeamId.Home,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = rb.Id,
            BallResponderPlayerId = rb.Id,
            TacticalAnchorPosition = lb.TacticalAnchor,
            TacticalJob = lbShape.Value.Job,
            TacticalJobAnchor = lbShape.Value.Anchor,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfAttributes = lb.Attributes,
            SelfTendencies = lb.Tendencies,
            VisiblePlayers = Array.Empty<PerceivedEntity>()
        };
        controller.Decide(obs, 1f / 60f);
        Assert.True(controller.LastSelected.TargetXZ is Vector3 target &&
                    MathF.Abs(target.Z - lbShape.Value.Anchor.Z) < 1.0f,
            $"CandidateGenerator Shape target Z ({controller.LastSelected.TargetXZ?.Z:F1}) ignored shifted TacticalJobAnchor Z ({lbShape.Value.Anchor.Z:F1})");
    }
}
