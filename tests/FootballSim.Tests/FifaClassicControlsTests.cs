using System;
using System.Linq;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Physics;
using FootballSim.Scenarios;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

public sealed class FifaClassicControlsTests
{
    private const float Dt = SimConstants.FixedDeltaTime;

    private static FootballerObservation BuildBallAtFeetObservation(
        int selfId = 10,
        Vector3? selfPos = null,
        params PerceivedEntity[] visible) =>
        BuildObservation(selfId, selfPos ?? new Vector3(15f, 0f, 0f), visible: visible);

    private static FootballerObservation BuildObservation(
        int selfId,
        Vector3 selfPos,
        int tick = 100,
        Vector3? ballPos = null,
        TeamId? possessingTeam = TeamId.Home,
        int? controllingPlayerId = null,
        int? lastTouchedByPlayerId = null,
        TeamId? lastTouchedByTeam = TeamId.Home,
        PerceivedEntity[]? visible = null)
    {
        return new FootballerObservation
        {
            Tick = tick,
            SelfId = selfId,
            SelfTeam = TeamId.Home,
            SelfRole = TacticalRole.CentralMidfielder,
            SelfPosition = selfPos,
            SelfVelocity = Vector3.Zero,
            SelfFacingXZ = new Vector2(1f, 0f),
            Stamina01 = 1f,
            AvailableToKick = true,
            ControlQuality01 = 1f,
            PerceivedBallPosition = ballPos ?? (selfPos + new Vector3(0.45f, BallGeometry.DefaultRadius, 0f)),
            PerceivedBallVelocity = Vector3.Zero,
            BallControlState = BallControlState.Controlled,
            BallControllingPlayerId = controllingPlayerId ?? selfId,
            BallLastTouchedByPlayerId = lastTouchedByPlayerId ?? selfId,
            BallLastTouchedByTeam = lastTouchedByTeam,
            PossessingTeam = possessingTeam,
            TacticalAnchorPosition = selfPos,
            AttackingDirectionX = 1f,
            MatchTimeSeconds = 10f,
            CurrentMatchPhase = MatchPhase.FirstHalf,
            IsSetPieceTaker = false,
            VisiblePlayers = visible ?? Array.Empty<PerceivedEntity>(),
            TeamProfile = TeamTacticalProfile.PossessionControl,
            SelfTendencies = new PlayerTendencies(),
            SelfAttributes = new PlayerAttributes()
        };
    }

    [Fact]
    public void FifaClassic_PassModifiers_ResolveGroundDrivenAndGiveAndGo()
    {
        var comm = new MatchCommunicationContext();
        var mate = new PerceivedEntity(9, TeamId.Home, TacticalRole.Striker, new Vector3(27f, 0f, 2f), Vector3.Zero, 1f);
        var obs = BuildBallAtFeetObservation(10, new Vector3(15f, 0f, 0f), mate);
        var human = new HumanInputController(10, communication: comm) { MoveStickXZ = new Vector2(1f, 0.15f) };

        // Plain A = GroundPass (no OneTwo)
        human.ReleaseChargedKick(KickIntentType.GroundPass, 0.35f);
        FootballerCommand plain = human.Decide(obs, Dt);
        Assert.Equal(KickIntentType.GroundPass, plain.KickType);
        Assert.False(comm.Combinations.TryGetInitiatorContract(TeamId.Home, 10, obs.Tick, out _));

        // RB + A = Driven Ground Pass
        human.FinesseModifierHeld = true;
        human.ReleaseChargedKick(KickIntentType.GroundPass, 0.45f);
        FootballerCommand driven = human.Decide(obs, Dt);
        Assert.Equal(KickIntentType.DrivenPass, driven.KickType);
        Assert.Equal(9, driven.IntendedReceiverId);
        human.FinesseModifierHeld = false;

        // LB + A = Ground Pass + Give-and-Go (OneTwo contract)
        human.TriggerModifierHeld = true;
        human.ReleaseChargedKick(KickIntentType.GroundPass, 0.35f);
        FootballerCommand oneTwo = human.Decide(obs, Dt);
        Assert.Equal(KickIntentType.GroundPass, oneTwo.KickType);
        Assert.True(comm.Combinations.TryGetInitiatorContract(TeamId.Home, 10, obs.Tick, out CombinationContract contract));
        Assert.Equal(CombinationKind.OneTwo, contract.Kind);
        Assert.Equal(9, contract.ReceiverId);
    }

    [Fact]
    public void FifaClassic_ThroughPassModifiers_ResolvePlainLobbedAndThreaded()
    {
        var runner = new PerceivedEntity(9, TeamId.Home, TacticalRole.Striker, new Vector3(26f, 0f, 1f), new Vector3(4f, 0f, 0f), 1f);
        var obs = BuildBallAtFeetObservation(10, new Vector3(12f, 0f, 0f), runner);
        var human = new HumanInputController(10) { MoveStickXZ = new Vector2(1f, 0.05f) };

        // Plain Y = ThroughPass
        human.ReleaseChargedKick(KickIntentType.ThroughPass, 0.40f);
        FootballerCommand plain = human.Decide(obs, Dt);
        Assert.Equal(KickIntentType.ThroughPass, plain.KickType);

        // LB + Y = LobbedThroughPass
        human.TriggerModifierHeld = true;
        human.ReleaseChargedKick(KickIntentType.ThroughPass, 0.45f);
        FootballerCommand lobbed = human.Decide(obs, Dt);
        Assert.Equal(KickIntentType.LobbedThroughPass, lobbed.KickType);
        human.TriggerModifierHeld = false;

        // RB + Y = Threaded ThroughPass (higher pace/power than plain through pass)
        human.FinesseModifierHeld = true;
        human.ReleaseChargedKick(KickIntentType.ThroughPass, 0.40f);
        FootballerCommand threaded = human.Decide(obs, Dt);
        Assert.Equal(KickIntentType.ThroughPass, threaded.KickType);
        Assert.True(threaded.KickPower01 > plain.KickPower01 + 0.10f,
            $"Threaded through pass power {threaded.KickPower01:F2} should exceed plain {plain.KickPower01:F2}");
    }

    [Fact]
    public void FifaClassic_CrossModifiers_ResolveWhippedLowDrivenAndLofted()
    {
        var boxMate = new PerceivedEntity(9, TeamId.Home, TacticalRole.Striker, new Vector3(44f, 0f, 2f), Vector3.Zero, 1f);
        var obs = BuildBallAtFeetObservation(7, new Vector3(38f, 0f, -24f), boxMate);
        var human = new HumanInputController(7) { MoveStickXZ = new Vector2(0.25f, 1f) };

        // Plain X = Cross
        human.ReleaseChargedKick(KickIntentType.Cross, 0.55f);
        Assert.Equal(KickIntentType.Cross, human.Decide(obs, Dt).KickType);

        // RB + X = Low Driven Cross (DrivenPass aimed into box)
        human.FinesseModifierHeld = true;
        human.ReleaseChargedKick(KickIntentType.Cross, 0.55f);
        FootballerCommand lowCross = human.Decide(obs, Dt);
        Assert.Equal(KickIntentType.DrivenPass, lowCross.KickType);
        Assert.Equal(9, lowCross.IntendedReceiverId);
        human.FinesseModifierHeld = false;

        // LB + X = Early / High Lofted Cross (LoftedPass aimed into box)
        human.TriggerModifierHeld = true;
        human.ReleaseChargedKick(KickIntentType.Cross, 0.55f);
        FootballerCommand loftedCross = human.Decide(obs, Dt);
        Assert.Equal(KickIntentType.LoftedPass, loftedCross.KickType);
        Assert.Equal(9, loftedCross.IntendedReceiverId);
    }

    [Fact]
    public void FifaClassic_RBFinesseModifier_DrivesCloseControlDribble()
    {
        var obs = BuildBallAtFeetObservation(10, new Vector3(10f, 0f, 0f));
        var human = new HumanInputController(10)
        {
            MoveStickXZ = new Vector2(1f, 0f),
            FinesseModifierHeld = true
        };

        FootballerCommand cmd = human.Decide(obs, Dt);
        Assert.Equal(DribbleKind.CloseControl, cmd.DribbleIntent.Kind);
    }

    [Fact]
    public void FifaClassic_SendRunAndCallShortDirectives_DriveTargetedAiTeammate()
    {
        var scenario = new MatchScenario
        {
            Name = "fifa-classic-teammate-directives",
            Seed = 42UL,
            BallPosition = new Vector3(0.45f, BallGeometry.DefaultRadius, 0f),
            BallSetup = ScenarioBallSetup.Controlled,
            BallOwnerPlayerId = 10,
            HumanPlayerId = 10
        };
        scenario.Add(MatchScenario.Player(10, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(0f, 0f, 0f), 10));
        scenario.Add(MatchScenario.Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(14f, 0f, 2f), 9));
        scenario.Add(MatchScenario.Player(14, TeamId.Away, TacticalRole.CenterBack, new Vector3(36f, 0f, 0f), 4));
        scenario.Add(MatchScenario.Player(12, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(50f, 0f, 0f), 1));
        scenario.Add(MatchScenario.Player(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-50f, 0f, 0f), 1));

        var engine = new MatchSimulationEngine(scenario);
        var human = Assert.IsType<HumanInputController>(engine.GetController(10));
        var striker = engine.Players.First(p => p.Id == 9);
        float startX = striker.Position.X;

        // LB tap: Send Run toward #9 -> #9 must sprint forward (+X).
        human.MoveStickXZ = Vector2.Normalize(new Vector2(14f, 2f));
        human.RequestTeammateRun();
        engine.StepTick();
        human.MoveStickXZ = Vector2.Zero;

        Assert.True(engine.Communication.HasActiveDirectiveFor(TeamId.Home, 9, out HumanTeammateDirectiveKind kind));
        Assert.Equal(HumanTeammateDirectiveKind.SendRun, kind);

        for (int i = 0; i < 65; i++) engine.StepTick();
        Assert.True(striker.Position.X > startX + 2.5f,
            $"SendRun directive should drive #9 forward (+X): started {startX:F2}, now {striker.Position.X:F2}");

        // RB tap: Call Short toward #9 -> #9 must check back toward carrier (-X).
        float beforeShortX = striker.Position.X;
        var carrier = engine.Players.First(p => p.Id == 10);
        human.MoveStickXZ = Vector2.Normalize(new Vector2(
            striker.Position.X - carrier.Position.X,
            striker.Position.Z - carrier.Position.Z));
        human.RequestTeammateShort();
        engine.StepTick();
        human.MoveStickXZ = Vector2.Zero;

        Assert.True(engine.Communication.HasActiveDirectiveFor(TeamId.Home, 9, out kind));
        Assert.Equal(HumanTeammateDirectiveKind.CallShort, kind);

        for (int i = 0; i < 120; i++) engine.StepTick();
        var ai9 = Assert.IsType<TacticalUtilityAiController>(engine.GetController(9));
        Assert.Equal("HumanDirective:CallShort", ai9.LastSelected.ActionName);
        Assert.True(striker.Position.X < beforeShortX - 1.5f,
            $"CallShort directive should pull #9 back toward carrier (-X): before {beforeShortX:F2}, now {striker.Position.X:F2}");
    }

    [Fact]
    public void FifaClassic_BufferedModifiers_SurviveEarlyModifierReleaseBeforeBallContact()
    {
        var comm = new MatchCommunicationContext();
        var mate = new PerceivedEntity(9, TeamId.Home, TacticalRole.Striker, new Vector3(27f, 0f, 1f), Vector3.Zero, 1f);
        var human = new HumanInputController(10, communication: comm) { MoveStickXZ = new Vector2(1f, 0f) };

        // Start slightly out of strike reach so the kick stays buffered for a tick, then arrive in range.
        var approachingObs = BuildObservation(
            selfId: 10,
            selfPos: new Vector3(15f, 0f, 0f),
            tick: 100,
            ballPos: new Vector3(17.2f, BallGeometry.DefaultRadius, 0f),
            visible: new[] { mate });
        var contactObs = BuildObservation(
            selfId: 10,
            selfPos: new Vector3(16.75f, 0f, 0f),
            tick: 101,
            ballPos: new Vector3(17.2f, BallGeometry.DefaultRadius, 0f),
            visible: new[] { mate });

        // 1. LB + A Give-and-Go: release LB before ball contact -> OneTwo contract must still publish.
        human.TriggerModifierHeld = true;
        human.ReleaseChargedKick(KickIntentType.GroundPass, 0.35f);
        human.TriggerModifierHeld = false;
        Assert.Equal(KickIntentType.None, human.Decide(approachingObs, Dt).KickType);
        FootballerCommand passCmd = human.Decide(contactObs, Dt);
        Assert.Equal(KickIntentType.GroundPass, passCmd.KickType);
        Assert.True(comm.Combinations.TryGetInitiatorContract(TeamId.Home, 10, contactObs.Tick, out CombinationContract contract));
        Assert.Equal(CombinationKind.OneTwo, contract.Kind);

        // 2. Shot modifiers (Chip, Finesse, Trivela): release modifier before contact -> must not downgrade to plain Shot.
        var cases = new (Action<HumanInputController> Enable, Action<HumanInputController> Disable, KickIntentType Expected)[]
        {
            (h => h.TriggerModifierHeld = true, h => h.TriggerModifierHeld = false, KickIntentType.ChipShot),
            (h => h.FinesseModifierHeld = true, h => h.FinesseModifierHeld = false, KickIntentType.CurledShot),
            (h => h.ShieldHeld = true, h => h.ShieldHeld = false, KickIntentType.TrivelaShot)
        };

        foreach (var (enable, disable, expected) in cases)
        {
            human.ClearBufferedActions();
            enable(human);
            human.ReleaseChargedKick(KickIntentType.Shot, 0.55f);
            disable(human);

            Assert.Equal(KickIntentType.None, human.Decide(approachingObs, Dt).KickType);
            FootballerCommand shotCmd = human.Decide(contactObs, Dt);
            Assert.Equal(expected, shotCmd.KickType);
        }
    }

    [Fact]
    public void FifaClassic_TeammateDirective_ClearsOnTurnoverAndIgnoresOffBallRequests()
    {
        var comm = new MatchCommunicationContext();
        var mate = new PerceivedEntity(9, TeamId.Home, TacticalRole.Striker, new Vector3(28f, 0f, 0f), Vector3.Zero, 1f);
        var human = new HumanInputController(10, communication: comm) { MoveStickXZ = new Vector2(1f, 0f) };

        // Off-ball (teammate #9 is carrying, human is far away): directive request must be ignored.
        var offBallObs = BuildObservation(
            selfId: 10,
            selfPos: new Vector3(10f, 0f, 0f),
            ballPos: new Vector3(28.4f, BallGeometry.DefaultRadius, 0f),
            controllingPlayerId: 9,
            lastTouchedByPlayerId: 9,
            visible: new[] { mate });
        human.RequestTeammateRun();
        human.Decide(offBallObs, Dt);
        Assert.False(comm.HasActiveDirectiveFor(TeamId.Home, 9, out _));

        // On-ball: directive activates for #9.
        var onBallObs = BuildBallAtFeetObservation(10, new Vector3(15f, 0f, 0f), mate);
        human.RequestTeammateRun();
        human.Decide(onBallObs, Dt);
        Assert.True(comm.HasActiveDirectiveFor(TeamId.Home, 9, out HumanTeammateDirectiveKind kind));
        Assert.Equal(HumanTeammateDirectiveKind.SendRun, kind);

        // Possession flips to Away: directive must clear immediately.
        var turnoverObs = BuildObservation(
            selfId: 10,
            selfPos: new Vector3(15f, 0f, 0f),
            tick: 101,
            possessingTeam: TeamId.Away,
            controllingPlayerId: 14,
            lastTouchedByPlayerId: 14,
            lastTouchedByTeam: TeamId.Away,
            visible: new[] { mate });
        human.Decide(turnoverObs, Dt);
        Assert.False(comm.HasActiveDirectiveFor(TeamId.Home, 9, out _));
        Assert.Equal(HumanTeammateDirectiveKind.None, comm.HumanDirectiveKind);
    }

    [Fact]
    public void FifaClassic_OffBallCrossVariant_TriggersLoftedCallForPass()
    {
        var comm = new MatchCommunicationContext();
        var carrier = new PerceivedEntity(8, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(5f, 0f, 0f), Vector3.Zero, 1f);
        var offBallObs = BuildObservation(
            selfId: 10,
            selfPos: new Vector3(25f, 0f, 0f),
            ballPos: new Vector3(5.4f, BallGeometry.DefaultRadius, 0f),
            controllingPlayerId: 8,
            lastTouchedByPlayerId: 8,
            visible: new[] { carrier });
        var human = new HumanInputController(10, communication: comm) { MoveStickXZ = new Vector2(1f, 0f) };

        // Plain Cross off-ball while teammate has possession raises a Lofted pass call.
        human.ReleaseChargedKick(KickIntentType.Cross, 0.50f);
        human.Decide(offBallObs, Dt);
        Assert.Equal(10, comm.HumanCallForPassPlayerId);
        Assert.Equal(HumanPassCallKind.Lofted, comm.HumanCallKind);
        Assert.True(human.TeamHasPossession);
        Assert.False(human.HasBallAtFeet);

        // LB + Cross (LoftedPass cross variant) off-ball also raises Lofted CallForPass.
        comm.ClearCallForPass();
        human.ClearBufferedActions();
        human.TriggerModifierHeld = true;
        human.ReleaseChargedKick(KickIntentType.Cross, 0.50f);
        human.Decide(offBallObs, Dt);
        Assert.Equal(10, comm.HumanCallForPassPlayerId);
        Assert.Equal(HumanPassCallKind.Lofted, comm.HumanCallKind);

        // Out of possession: TeamHasPossession is false (so gamepad X falls through to Tackle) and no call is raised.
        comm.ClearCallForPass();
        human.ClearBufferedActions();
        human.TriggerModifierHeld = false;
        var outOfPossessionObs = BuildObservation(
            selfId: 10,
            selfPos: new Vector3(25f, 0f, 0f),
            ballPos: new Vector3(5.4f, BallGeometry.DefaultRadius, 0f),
            possessingTeam: TeamId.Away,
            controllingPlayerId: 21,
            lastTouchedByPlayerId: 21,
            lastTouchedByTeam: TeamId.Away,
            visible: new[] { carrier });
        human.ReleaseChargedKick(KickIntentType.Cross, 0.50f);
        human.Decide(outOfPossessionObs, Dt);
        Assert.False(human.TeamHasPossession);
        Assert.Null(comm.HumanCallForPassPlayerId);
    }

    [Fact]
    public void HumanCross_InOwnHalf_AimsInStickDirectionAndTargetsTeammateNotOpposingBox()
    {
        // Carrier in own half at (-25, 0, -15), aiming across/back-side toward teammate at (-20, 0, 12)
        // rather than toward the opposing penalty box at (+41.5, 0, 0).
        var switchMate = new PerceivedEntity(7, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-20f, 0f, 12f), Vector3.Zero, 1f);
        var boxMate = new PerceivedEntity(9, TeamId.Home, TacticalRole.Striker, new Vector3(38f, 0f, 0f), Vector3.Zero, 1f);
        var obs = BuildBallAtFeetObservation(10, new Vector3(-25f, 0f, -15f), switchMate, boxMate);
        var human = new HumanInputController(10) { MoveStickXZ = Vector2.Normalize(new Vector2(0.18f, 1.0f)) };

        human.UpdateButtonCharge(KickIntentType.Cross, 0.30f);
        human.ReleaseChargedKick(KickIntentType.Cross, 0.65f);
        FootballerCommand cmd = human.Decide(obs, Dt);

        Assert.Equal(KickIntentType.LoftedPass, cmd.KickType);
        Assert.Equal(7, cmd.IntendedReceiverId);
        Assert.True(cmd.KickAimDirectionXZ.Z > 0.85f,
            $"Own-half Cross should aim laterally toward switch teammate (+Z), got ({cmd.KickAimDirectionXZ.X:F2}, {cmd.KickAimDirectionXZ.Z:F2})");
    }

    [Fact]
    public void HumanCross_OffBallWithTeamPossession_AiPlaysLoftedPassToHumanCaller()
    {
        var comm = new MatchCommunicationContext();
        // Human calls for a lofted pass 37m away (beyond ground MaxPassDistanceMeters = 32m, within aerial 46m).
        comm.RaiseCallForPass(TeamId.Home, 10, 2.5f, HumanPassCallKind.Lofted);

        var humanCaller = new PerceivedEntity(10, TeamId.Home, TacticalRole.Striker, new Vector3(26f, 0f, 12f), new Vector3(2f, 0f, 0f), 1f);
        var closerMate = new PerceivedEntity(7, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-2f, 0f, -10f), Vector3.Zero, 1f);
        var carrierObs = BuildObservation(
            selfId: 8,
            selfPos: new Vector3(-10f, 0f, 0f),
            ballPos: new Vector3(-9.5f, BallGeometry.DefaultRadius, 0f),
            controllingPlayerId: 8,
            lastTouchedByPlayerId: 8,
            visible: new[] { humanCaller, closerMate });

        var generator = new CandidateGenerator(new PitchDimensions(), comm);
        generator.GenerateOnBallCandidates(carrierObs, new Vector3(52.5f, 0f, 0f), 1.0f);

        UtilityCandidate best = generator.Candidates
            .Take(generator.CandidateCount)
            .OrderByDescending(c => c.UtilityScore)
            .First();
        Assert.Equal(KickIntentType.LoftedPass, best.Command.KickType);
        Assert.Equal(10, best.Command.IntendedReceiverId);
    }

    [Fact]
    public void HumanThroughPass_DiagonalRunnerAt40Degrees_LeadsAlongVelocityAndSolvesSpeed()
    {
        // Runner is ~40 degrees off-axis from user's straight-forward aim, sprinting diagonally (+X, +Z).
        Vector3 runnerPos = new(16f, 0f, 9f);
        Vector3 runnerVel = new(4.5f, 0f, 4.5f);
        var runner = new PerceivedEntity(9, TeamId.Home, TacticalRole.Striker, runnerPos, runnerVel, 1f);
        var oppCb = new PerceivedEntity(24, TeamId.Away, TacticalRole.CenterBack, new Vector3(22f, 0f, 2f), Vector3.Zero, 1f);
        var oppGk = new PerceivedEntity(21, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(48f, 0f, 0f), Vector3.Zero, 1f);
        var obs = BuildBallAtFeetObservation(10, new Vector3(0f, 0f, 0f), runner, oppCb, oppGk);
        var human = new HumanInputController(10) { MoveStickXZ = new Vector2(1f, 0f) };

        human.UpdateButtonCharge(KickIntentType.ThroughPass, 0.30f);
        human.ReleaseChargedKick(KickIntentType.ThroughPass, 0.50f);
        FootballerCommand cmd = human.Decide(obs, Dt);

        Assert.Equal(KickIntentType.ThroughPass, cmd.KickType);
        Assert.Equal(9, cmd.IntendedReceiverId);
        // Aim should bend decisively toward the diagonal runner (+Z) rather than staying near 0.
        Assert.True(cmd.KickAimDirectionXZ.Z > 0.30f,
            $"Semi-assisted Y should lead diagonal runner in +Z, got ({cmd.KickAimDirectionXZ.X:F2}, {cmd.KickAimDirectionXZ.Z:F2})");
        Assert.InRange(cmd.KickPower01, 0.35f, 0.99f);
    }
}
