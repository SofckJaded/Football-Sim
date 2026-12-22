using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Scenarios;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Deterministic regressions for defensive press, containment, jockey, responder handoff,
/// tackle-duel non-stacking, and pre-duel tackle cooldown refund fixes (ai96-rs1).
/// </summary>
public sealed class DefensivePressAndTackleAi96Tests
{
    private static readonly PitchDimensions Pitch = new();

    [Fact]
    public void PressStandoff_InsideOwnBoxAndCoveredDelayRecover_ClosesWithinTackleReach()
    {
        PressSituation coveredDelayRecover = MakeSituation(
            hasCoverBehind: true, bypassRisk01: 0.45f, danger01: 0.45f,
            turnover: TurnoverResponse.DelayRecover);
        PressSituation uncoveredDelayRecover = MakeSituation(
            hasCoverBehind: false, bypassRisk01: 0.45f, danger01: 0.45f,
            turnover: TurnoverResponse.DelayRecover);
        PressSituation coveredOwnBox = MakeSituation(
            hasCoverBehind: true, bypassRisk01: 0.60f, danger01: 0.80f,
            turnover: TurnoverResponse.None);
        PressSituation uncoveredBoxEdge = MakeSituation(
            hasCoverBehind: false, bypassRisk01: 0.60f, danger01: 0.81f,
            turnover: TurnoverResponse.None);
        PressSituation uncoveredInsideBox = MakeSituation(
            hasCoverBehind: false, bypassRisk01: 0.60f, danger01: 0.85f,
            turnover: TurnoverResponse.DelayRecover);
        PressSituation retreatInsideBox = MakeSituation(
            hasCoverBehind: false, bypassRisk01: 0.60f, danger01: 0.85f,
            turnover: TurnoverResponse.Retreat);
        PressSituation coveredTouchline = MakeSituation(
            hasCoverBehind: true, bypassRisk01: 0.60f, danger01: 0.40f,
            touchline01: 0.65f, turnover: TurnoverResponse.Retreat);
        PressSituation uncoveredTouchline = MakeSituation(
            hasCoverBehind: false, bypassRisk01: 0.60f, danger01: 0.40f,
            touchline01: 0.65f, turnover: TurnoverResponse.None);

        Assert.True(PressPolicy.PressStandoffFor(coveredDelayRecover) <= 1.05f,
            $"Covered DelayRecover should close inside tackle range, got {PressPolicy.PressStandoffFor(coveredDelayRecover):F2} m");
        Assert.Equal(PressPolicy.DelayStandoffMeters, PressPolicy.PressStandoffFor(uncoveredDelayRecover), 2);
        Assert.Equal(PressPolicy.PressStandoffMeters, PressPolicy.PressStandoffFor(coveredOwnBox), 2);
        Assert.Equal(PressPolicy.DelayStandoffMeters, PressPolicy.PressStandoffFor(uncoveredBoxEdge), 2);
        Assert.True(PressPolicy.PressStandoffFor(uncoveredInsideBox) <= 0.95f + 1e-4f,
            $"Uncovered inside-own-box presser should close <= 0.95 m, got {PressPolicy.PressStandoffFor(uncoveredInsideBox):F2} m");
        Assert.Equal(1.85f, PressPolicy.PressStandoffFor(retreatInsideBox), 2);
        Assert.Equal(1.05f, PressPolicy.PressStandoffFor(coveredTouchline), 2);
        Assert.Equal(1.35f, PressPolicy.PressStandoffFor(uncoveredTouchline), 2);
    }

    [Fact]
    public void Containment_HandsOffToPress_WhenCarrierClosesInsideRangeOrSlows()
    {
        // Home attacks +X; own goal is at X = -52.5. Carrier at X = -10 is 42.5 m from own goal (> 22 m).
        Vector2 carrierXZ = new(-10f, 16f);
        Vector2 fastGoalwardVel = new(-5.5f, 0f);
        Vector2 slowVel = new(-1.2f, 0f);

        FootballerObservation farObs = MakeObservation(
            selfId: 2, selfPos: new Vector3(-14.5f, 0f, 16f),
            ballPos: new Vector3(carrierXZ.X, 0.11f, carrierXZ.Y),
            carrierPos: new Vector3(carrierXZ.X, 0f, carrierXZ.Y),
            carrierVel: new Vector3(fastGoalwardVel.X, 0f, fastGoalwardVel.Y),
            isPrimaryResponder: true);
        PressSituation coveredFast = MakeSituation(
            hasCoverBehind: true, bypassRisk01: 0.4f, danger01: 0.5f,
            carrierXZ: carrierXZ, carrierVelXZ: fastGoalwardVel);

        Assert.True(PressPolicy.ShouldContainCarrier(farObs, coveredFast, new Vector2(-14.5f, 16f), Pitch));

        // Carrier closes inside 1.75 m (covered) -> hand off to press/tackle.
        Vector2 closeCoveredSelf = new(carrierXZ.X - 1.70f, carrierXZ.Y);
        Assert.False(PressPolicy.ShouldContainCarrier(farObs, coveredFast, closeCoveredSelf, Pitch));

        // Uncovered closes inside ReachRadius * 1.90 (~1.425 m) -> hand off to press/tackle.
        PressSituation uncoveredFast = MakeSituation(
            hasCoverBehind: false, bypassRisk01: 0.6f, danger01: 0.5f,
            carrierXZ: carrierXZ, carrierVelXZ: fastGoalwardVel);
        Vector2 closeUncoveredSelf = new(carrierXZ.X - 1.35f, carrierXZ.Y);
        Assert.False(PressPolicy.ShouldContainCarrier(farObs, uncoveredFast, closeUncoveredSelf, Pitch));

        // Carrier slows / checks speed -> exits containment.
        PressSituation slowing = MakeSituation(
            hasCoverBehind: false, bypassRisk01: 0.6f, danger01: 0.5f,
            carrierXZ: carrierXZ, carrierVelXZ: slowVel);
        Assert.False(PressPolicy.ShouldContainCarrier(farObs, slowing, new Vector2(-13.0f, 16f), Pitch));

        // Lateral feint velocity is dampened in ComputeContainment while goal-ward lead is preserved.
        Vector2 centralCarrier = new(-10f, 0f);
        Vector2 feintVel = new(-5.0f, 4.0f); // 5 m/s toward own goal (-X), 4 m/s lateral (+Z)
        PressSituation feintSit = MakeSituation(
            hasCoverBehind: false, bypassRisk01: 0.5f, danger01: 0.5f,
            carrierXZ: centralCarrier, carrierVelXZ: feintVel);
        FootballerObservation centralObs = MakeObservation(
            selfId: 4, selfPos: new Vector3(-14.0f, 0f, 0f),
            ballPos: new Vector3(centralCarrier.X, 0.11f, centralCarrier.Y),
            carrierPos: new Vector3(centralCarrier.X, 0f, centralCarrier.Y),
            carrierVel: new Vector3(feintVel.X, 0f, feintVel.Y),
            isPrimaryResponder: true);

        PressPolicy.ComputeContainment(
            centralObs, feintSit, new Vector2(-14.0f, 0f), Pitch,
            out Vector2 containPointXZ, out _, out _);

        // Undamped lateral lead would be 4.0 * 0.35 = 1.40 m; dampened (0.78x) is 1.092 m.
        Assert.InRange(containPointXZ.Y, 1.02f, 1.16f);
        // Goal-ward lead stays full: -10 + (-5.0 * 0.35) + (-1 * 2.55) = -14.30 m.
        Assert.InRange(containPointXZ.X, -14.40f, -14.20f);
    }

    [Fact]
    public void OffBallJockey_UsesRunningJockey_WhenCarrierAcceleratesOrGapRemains()
    {
        var generator = new CandidateGenerator(Pitch);
        Vector3 oppGoal = new(Pitch.HalfLength, 0f, 0f);
        Vector3 ownGoal = new(-Pitch.HalfLength, 0f, 0f);

        // 1) Carrier driving toward own goal at 3.2 m/s, defender 2.2 m goal-side (outside tackle reach, inside 3.0 m jockey band).
        FootballerObservation burstObs = MakeObservation(
            selfId: 4, selfPos: new Vector3(-12.2f, 0f, 0f),
            ballPos: new Vector3(-10.0f, 0.11f, 0f),
            carrierPos: new Vector3(-10.0f, 0f, 0f),
            carrierVel: new Vector3(-3.2f, 0f, 0f),
            isPrimaryResponder: true,
            includeCoverTeammate: true);

        generator.Clear();
        generator.GenerateOffBallCandidates(
            burstObs, oppGoal, ownGoal, new Vector2(-10.5f, 0f),
            isPrimaryBallResponder: true, offsideLineProjX: 0f);

        UtilityCandidate burstPress = Assert.Single(generator.Candidates);
        Assert.Equal("CloseDownCarrier", burstPress.ActionName);
        Assert.True(burstPress.Command.ShieldBall, "Primary presser within 3.0 m goal-side should remain in jockey stance.");
        Assert.True(burstPress.Command.Sprint, "Primary presser matching a 3.2 m/s carrier drive should use Running Jockey (Sprint + ShieldBall).");

        // 1b) Diagonal goal-ward carrier drive (2.84 m/s, 2.2 m/s advancing at ~39 deg) -> still uses Running Jockey.
        FootballerObservation diagObs = MakeObservation(
            selfId: 4, selfPos: new Vector3(-11.4f, 0f, 0f),
            ballPos: new Vector3(-10.0f, 0.11f, 0f),
            carrierPos: new Vector3(-10.0f, 0f, 0f),
            carrierVel: new Vector3(-2.2f, 0f, 1.8f),
            isPrimaryResponder: true,
            includeCoverTeammate: true);

        generator.Clear();
        generator.GenerateOffBallCandidates(
            diagObs, oppGoal, ownGoal, new Vector2(-10.5f, 0f),
            isPrimaryBallResponder: true, offsideLineProjX: 0f);

        UtilityCandidate diagPress = Assert.Single(generator.Candidates);
        Assert.Equal("CloseDownCarrier", diagPress.ActionName);
        Assert.True(diagPress.Command.ShieldBall, "Diagonal drive within 3.0 m should stay in jockey stance.");
        Assert.True(diagPress.Command.Sprint, "Diagonal goal-ward drive >= 2.2 m/s should use Running Jockey instead of 0.51x static jockey.");

        // 2) Near-stationary carrier (0.4 m/s) with defender already at his standoff chase point (~0.9 m goal-side).
        // Put tackle on cooldown or position just outside tackle reach (~1.45 m) with DelayRecover uncovered so chasePoint is at ~2.8 m?
        // Easier: place defender at -11.35 m (1.35 m from carrier at -10, outside 1.09 m tackle reach, 0.50 m from 0.85 m standoff chasePoint).
        FootballerObservation staticObs = MakeObservation(
            selfId: 4, selfPos: new Vector3(-11.35f, 0f, 0f),
            ballPos: new Vector3(-10.0f, 0.11f, 0f),
            carrierPos: new Vector3(-10.0f, 0f, 0f),
            carrierVel: new Vector3(-0.4f, 0f, 0f),
            isPrimaryResponder: true,
            includeCoverTeammate: true);

        generator.Clear();
        generator.GenerateOffBallCandidates(
            staticObs, oppGoal, ownGoal, new Vector2(-10.0f, 0f),
            isPrimaryBallResponder: true, offsideLineProjX: 0f);

        UtilityCandidate staticPress = Assert.Single(generator.Candidates);
        Assert.Equal("CloseDownCarrier", staticPress.ActionName);
        Assert.True(staticPress.Command.ShieldBall, "Near-stationary standoff should use jockey stance.");
        Assert.False(staticPress.Command.Sprint, "Near-stationary standoff within 0.75 m of chase point should stay in static jockey.");
    }

    [Fact]
    public void BallResponderElection_BeatenMidfielderAndDirectlyAttackedCover_EngageGoalSide()
    {
        // Part A: beaten midfielder in defending half (-15 m) hands off immediately to an unobstructed
        // goal-side CB within 6.5 m instead of chasing from behind.
        var carrier = new FootballerState
        {
            Id = 209, Team = TeamId.Away, ShirtNumber = 9, Role = TacticalRole.Striker,
            Position = new Vector3(-15f, 0f, 0f), Velocity = new Vector3(-4.0f, 0f, 0f),
            FacingXZ = new Vector2(-1f, 0f), Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Striker)
        };
        var beatenCm = new FootballerState
        {
            Id = 108, Team = TeamId.Home, ShirtNumber = 8, Role = TacticalRole.CentralMidfielder,
            Position = new Vector3(-11.5f, 0f, 0f), Velocity = Vector3.Zero,
            FacingXZ = new Vector2(-1f, 0f), Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CentralMidfielder)
        };
        var goalSideCb = new FootballerState
        {
            Id = 104, Team = TeamId.Home, ShirtNumber = 4, Role = TacticalRole.CenterBack,
            Position = new Vector3(-20.5f, 0f, 0.5f), Velocity = Vector3.Zero,
            FacingXZ = new Vector2(1f, 0f), TacticalAnchor = new Vector3(-24f, 0f, 0f),
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack)
        };
        var ball = new BallState
        {
            Position = new Vector3(-15f, BallGeometry.DefaultRadius, 0f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = carrier.Id
        };
        var players = new[] { carrier, beatenCm, goalSideCb };
        var possession = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, carrier.Id, null);
        var election = new BallResponderElection(Pitch);
        var lineBand = new DefensiveLineBand(
            IsValid: true,
            ProjX: -24f,
            MinProjX: -Pitch.HalfLength + 5f,
            MaxProjX: -18f,
            AnchorMeanProjX: -24f,
            FieldPosition01: 0.5f,
            PasserPressure01: 0.5f,
            RunThreat01: 0f,
            KeeperCoverage01: 0.5f,
            FieldShiftMeters: 0f,
            PressureShiftMeters: 0f,
            BallCapShiftMeters: 0f,
            RunShiftMeters: 0f,
            KeeperShiftMeters: 0f,
            DeepestRunnerId: 0,
            DeepestRunnerProjX: 0f,
            KeeperId: 0,
            KeeperReachMeters: 0f);

        election.Update(players, ball, possession, humanPlayerId: null,
            homeAttackDirX: 1f, homeTrapPresserId: null, awayTrapPresserId: null,
            homeLineBand: lineBand, awayLineBand: default);

        Assert.Equal(goalSideCb.Id, election.GetResponder(TeamId.Home));

        // Part A2: incumbent midfielder beaten ball-side in the defending half (-15 m) waives retention
        // immediately for an unobstructed goal-side CB at 6.2 m (exercising the 6.5 m handoff range).
        var corridorElection = new BallResponderElection(Pitch);
        carrier.Position = new Vector3(-15f, 0f, 0f);
        ball.Position = new Vector3(-15f, BallGeometry.DefaultRadius, 0f);
        beatenCm.Position = new Vector3(-16.0f, 0f, 0f); // initially goal-side so CM wins incumbency
        goalSideCb.Position = new Vector3(-21.2f, 0f, 0f); // 6.2 m goal-side
        corridorElection.Update(players, ball, possession, humanPlayerId: null,
            homeAttackDirX: 1f, homeTrapPresserId: null, awayTrapPresserId: null,
            homeLineBand: lineBand, awayLineBand: default);
        Assert.Equal(beatenCm.Id, corridorElection.GetResponder(TeamId.Home));

        // Carrier dribbles past CM so CM is now beaten ball-side (-12.5 vs -15.0); CB at 6.2 m goal-side takes over immediately.
        beatenCm.Position = new Vector3(-12.5f, 0f, 0f);
        corridorElection.Update(players, ball, possession, humanPlayerId: null,
            homeAttackDirX: 1f, homeTrapPresserId: null, awayTrapPresserId: null,
            homeLineBand: lineBand, awayLineBand: default);
        Assert.Equal(goalSideCb.Id, corridorElection.GetResponder(TeamId.Home));

        // Part B: CoverDefender directly attacked (within 7 m, goal-side, closer than distant presser by >1.5 m)
        // outside containment emits SupportPress (with WantsTackle when inside tackle reach), not passive Delay.
        var visible = new List<PerceivedEntity>
        {
            new(101, TeamId.Away, TacticalRole.Striker, new Vector3(-34f, 0f, 0f), new Vector3(-1.5f, 0f, 0f), 1f),
            new(8, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-27f, 0f, 1f), Vector3.Zero, 1f)
        };
        var coverObs = new FootballerObservation
        {
            SelfId = 4,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.CenterBack,
            SelfPosition = new Vector3(-34.9f, 0f, 0f),
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = Vector2.UnitX,
            Stamina01 = 0.95f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            SelfAttributes = new PlayerAttributes { MaxSprintSpeed = 8.5f, ReachRadius = 0.75f },
            SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack),
            TacticalAnchorPosition = new Vector3(-36f, 0f, 0f),
            PerceivedBallPosition = new Vector3(-34.1f, 0.11f, 0f),
            PerceivedBallVelocity = new Vector3(-1.5f, 0f, 0f),
            BallControlState = BallControlState.Controlled,
            PossessingTeam = TeamId.Away,
            BallControllingPlayerId = 101,
            BallLastTouchedByTeam = TeamId.Away,
            BallLastTouchedByPlayerId = 101,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            AttackingDirectionX = 1f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            MatchTimeSeconds = 60f,
            Tick = 3600,
            IsSetPieceTaker = false,
            TacticalJob = TacticalJob.CoverDefender,
            IsDesignatedBallResponder = false,
            BallResponderPlayerId = 8
        };

        PressSituation coverSit = PressPolicy.BuildSituation(coverObs, Pitch);
        Assert.True(coverSit.IsCover);
        Span<PressCandidate> buf = stackalloc PressCandidate[PressPolicy.MaxCandidates];
        int count = PressPolicy.Build(coverObs, coverSit, Pitch, buf);

        Assert.Equal(1, count);
        Assert.Equal(PressAction.SupportPress, buf[0].Action);
        Assert.True(buf[0].WantsTackle, "Directly attacked CoverDefender inside tackle reach should commit to a tackle.");
    }

    [Fact]
    public void TackleDuel_CloseControlHeldDuringFeintExit_DoesNotStackBonuses()
    {
        // With equal attributes and CloseControl held during FeintPhase.Exit, closeControlBonus must be 0
        // (matching FootballerLocomotion.cs:310) so both variants produce identical duel outcomes across seeds
        // and clean wins remain possible.
        int RunBatch(bool holdCloseControl)
        {
            int cleanWins = 0;
            for (ulong seed = 1; seed <= 40; seed++)
            {
                var attrs = new PlayerAttributes
                {
                    Tackling01 = 0.78f,
                    Dribbling01 = 0.78f,
                    FirstTouch01 = 0.78f,
                    Balance01 = 0.78f,
                    Strength01 = 0.78f,
                    AgilityTurnRate = 9.0f,
                    ReachRadius = 0.75f
                };
                var carrier = new FootballerState
                {
                    Id = 10, Team = TeamId.Home, ShirtNumber = 10, Role = TacticalRole.Winger,
                    Position = new Vector3(0f, 0f, 0f),
                    Velocity = new Vector3(3.0f, 0f, -1.5f),
                    FacingXZ = Vector2.Normalize(new Vector2(1f, -0.5f)),
                    Attributes = attrs,
                    Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Winger),
                    FeintPhase = DribbleFeintPhase.Exit,
                    FeintPhaseTimer = 0.20f,
                    ActiveDribbleMove = DribbleKind.BodyFeintRight,
                    FeintSellDirXZ = Vector2.Normalize(new Vector2(0.5f, 0.86f)),
                    FeintExitDirXZ = Vector2.Normalize(new Vector2(0.86f, -0.5f)),
                    LastCommand = FootballerCommand.Idle with
                    {
                        DesiredMoveDirectionXZ = new Vector2(1f, 0f),
                        DesiredFacingDirectionXZ = new Vector2(1f, 0f),
                        DribbleIntent = holdCloseControl
                            ? new DribbleIntent(DribbleKind.CloseControl, new Vector2(1f, 0f))
                            : DribbleIntent.None
                    }
                };
                var tackler = new FootballerState
                {
                    Id = 20, Team = TeamId.Away, ShirtNumber = 4, Role = TacticalRole.CenterBack,
                    Position = new Vector3(0.85f, 0f, 0f),
                    Velocity = new Vector3(-0.5f, 0f, 2.0f), // moving slightly into FeintSellDirXZ
                    FacingXZ = new Vector2(-1f, 0f),
                    Attributes = attrs,
                    Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack),
                    LastCommand = FootballerCommand.Idle with
                    {
                        DesiredMoveDirectionXZ = new Vector2(-1f, 0f),
                        DesiredFacingDirectionXZ = new Vector2(-1f, 0f),
                        RequestTackle = true
                    }
                };
                var ball = new BallState
                {
                    Position = new Vector3(0.35f, BallGeometry.DefaultRadius, 0f),
                    Velocity = new Vector3(1.0f, 0f, 0f),
                    LastTouchedByTeam = TeamId.Home,
                    LastTouchedByPlayerId = carrier.Id
                };

                var exec = new FootballerExecutionSystem(Pitch);
                exec.UpdateLocomotionAndContacts(
                    new[] { carrier, tackler }, ball, new SeededRandom(seed * 7919UL),
                    SimConstants.FixedDeltaTime, tick: 10);

                if (tackler.LastExecutionDiagnostic == "TackleWonBall!")
                    cleanWins++;
            }

            return cleanWins;
        }

        int winsWithoutCloseControl = RunBatch(holdCloseControl: false);
        int winsWithCloseControl = RunBatch(holdCloseControl: true);

        Assert.Equal(winsWithoutCloseControl, winsWithCloseControl);
        Assert.True(winsWithCloseControl > 0,
            "Without CloseControl+Feint stacking, an equal-attribute tackler must still be able to win cleanly.");
    }

    [Fact]
    public void TackleCooldown_PreDuelOutOfReachOrFacingAway_RefundsWhileMissedLungeKeepsCooldown()
    {
        // 1) ShouldCommitTackle Trigger 3 rejects facing away (facingDot <= 0.15) and !AvailableToKick.
        FootballerObservation ownBoxObs = MakeObservation(
            selfId: 4, selfPos: new Vector3(-40.8f, 0f, 0f),
            ballPos: new Vector3(-40.0f, 0.11f, 0f),
            carrierPos: new Vector3(-40.0f, 0f, 0f),
            carrierVel: new Vector3(-1.0f, 0f, 0f),
            isPrimaryResponder: true);
        PressSituation ownBoxSit = PressPolicy.BuildSituation(ownBoxObs, Pitch);
        Vector2 selfXZ = new(ownBoxObs.SelfPosition.X, ownBoxObs.SelfPosition.Z);
        Vector2 ballXZ = new(ownBoxObs.PerceivedBallPosition.X, ownBoxObs.PerceivedBallPosition.Z);
        float dist = Vector2.Distance(selfXZ, ballXZ);

        Assert.True(PressPolicy.ShouldCommitTackle(ownBoxObs, ownBoxSit, selfXZ, ballXZ, dist, Pitch));

        FootballerObservation facingAwayObs = MakeObservation(
            selfId: 4, selfPos: new Vector3(-40.8f, 0f, 0f),
            ballPos: new Vector3(-40.0f, 0.11f, 0f),
            carrierPos: new Vector3(-40.0f, 0f, 0f),
            carrierVel: new Vector3(-1.0f, 0f, 0f),
            isPrimaryResponder: true,
            selfFacingXZ: new Vector2(-1f, 0f));
        Assert.False(PressPolicy.ShouldCommitTackle(facingAwayObs, ownBoxSit, selfXZ, ballXZ, dist, Pitch));

        FootballerObservation recoveringObs = MakeObservation(
            selfId: 4, selfPos: new Vector3(-40.8f, 0f, 0f),
            ballPos: new Vector3(-40.0f, 0.11f, 0f),
            carrierPos: new Vector3(-40.0f, 0f, 0f),
            carrierVel: new Vector3(-1.0f, 0f, 0f),
            isPrimaryResponder: true,
            availableToKick: false);
        Assert.False(PressPolicy.ShouldCommitTackle(recoveringObs, ownBoxSit, selfXZ, ballXZ, dist, Pitch));

        // 2) Controller commits a tackle -> full 0.55 s cooldown armed.
        const float expectedTackleCooldown = 0.55f;
        var ai = new TacticalUtilityAiController(Pitch, decisionSeed: 1234UL);
        FootballerCommand cmd = ai.Decide(ownBoxObs, SimConstants.FixedDeltaTime);
        Assert.True(cmd.RequestTackle);
        Assert.Equal(expectedTackleCooldown, ai.TackleCooldown, 3);

        // Non-tackle kick rejection must NOT refund tackle cooldown.
        ai.AcknowledgeContactAttempt(new BallContactAttempt(
            Tick: 3600, PlayerId: 4, Team: TeamId.Home,
            Intent: KickIntentType.GroundPass, WantedTackle: false,
            Executed: false, Reason: ContactRejectionReason.OutOfReach));
        Assert.Equal(expectedTackleCooldown, ai.TackleCooldown, 3);

        // Real missed lunge keeps the full 0.55 s cooldown.
        ai.AcknowledgeContactAttempt(new BallContactAttempt(
            Tick: 3600, PlayerId: 4, Team: TeamId.Home,
            Intent: KickIntentType.None, WantedTackle: true,
            Executed: false, Reason: ContactRejectionReason.TackleMissed));
        Assert.Equal(expectedTackleCooldown, ai.TackleCooldown, 3);

        // Pre-duel OutOfReach / FacingAway rejection refunds cooldown down to <= 0.12 s.
        ai.AcknowledgeContactAttempt(new BallContactAttempt(
            Tick: 3600, PlayerId: 4, Team: TeamId.Home,
            Intent: KickIntentType.None, WantedTackle: true,
            Executed: false, Reason: ContactRejectionReason.OutOfReach));
        Assert.InRange(ai.TackleCooldown, 0f, 0.121f);
    }

    private static PressSituation MakeSituation(
        bool hasCoverBehind,
        float bypassRisk01,
        float danger01,
        float touchline01 = 0f,
        TurnoverResponse turnover = TurnoverResponse.None,
        Vector2? carrierXZ = null,
        Vector2? carrierVelXZ = null) =>
        new(
            HasCarrier: true,
            CarrierId: 101,
            CarrierXZ: carrierXZ ?? new Vector2(-10f, 0f),
            CarrierVelocityXZ: carrierVelXZ ?? Vector2.Zero,
            PresserId: 4,
            PresserXZ: (carrierXZ ?? new Vector2(-10f, 0f)) + new Vector2(-2f, 0f),
            IsPresser: true,
            IsSupport: false,
            IsCover: false,
            HasCoverBehind: hasCoverBehind,
            BypassRisk01: bypassRisk01,
            Danger01: danger01,
            Urgency01: 0.6f,
            Evidence: new PressEvidence(0f, 0f, 0f, 0f, touchline01),
            Turnover: turnover);

    private static FootballerObservation MakeObservation(
        int selfId,
        Vector3 selfPos,
        Vector3 ballPos,
        Vector3 carrierPos,
        Vector3 carrierVel,
        bool isPrimaryResponder,
        bool includeCoverTeammate = false,
        Vector2? selfFacingXZ = null,
        bool availableToKick = true)
    {
        var visible = new List<PerceivedEntity>
        {
            new(101, TeamId.Away, TacticalRole.Winger, carrierPos, carrierVel, 1f)
        };
        if (includeCoverTeammate)
        {
            visible.Add(new PerceivedEntity(
                5, TeamId.Home, TacticalRole.CenterBack,
                selfPos + new Vector3(-6f, 0f, 0f), Vector3.Zero, 1f));
        }

        return new FootballerObservation
        {
            SelfId = selfId,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.CenterBack,
            SelfPosition = selfPos,
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = selfFacingXZ ?? Vector2.UnitX,
            Stamina01 = 0.95f,
            AvailableToKick = availableToKick,
            ControlQuality01 = 1f,
            SelfAttributes = new PlayerAttributes { MaxSprintSpeed = 8.5f, ReachRadius = 0.75f },
            SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack),
            TacticalAnchorPosition = selfPos,
            PerceivedBallPosition = ballPos,
            PerceivedBallVelocity = carrierVel,
            BallControlState = BallControlState.Controlled,
            PossessingTeam = TeamId.Away,
            BallControllingPlayerId = 101,
            BallLastTouchedByTeam = TeamId.Away,
            BallLastTouchedByPlayerId = 101,
            VisiblePlayers = visible,
            TeamProfile = TeamTacticalProfile.PossessionControl,
            AttackingDirectionX = 1f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            MatchTimeSeconds = 60f,
            Tick = 3600,
            IsSetPieceTaker = false,
            TacticalJob = TacticalJob.Shape,
            IsDesignatedBallResponder = isPrimaryResponder
        };
    }
}
