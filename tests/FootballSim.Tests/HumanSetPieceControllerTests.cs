using System;
using System.Linq;
using System.Numerics;
using FootballSim;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Stage SP5 unit & integration tests covering <see cref="HumanInputController"/> across all 6 restart
/// kinds (Kickoff, ThrowIn, CornerKick, FreeKick, GoalKick, PenaltyKick), stoppage skip/take-set-piece
/// handoff requests, inward throw-in aim clamping, curve/power propagation, dead-ball dribble prevention,
/// and off-ball <see cref="MatchCommunicationContext.RaiseCallForPass"/> priority during AI set pieces.
/// </summary>
public sealed class HumanSetPieceControllerTests
{
    private static MatchSimulationEngine CreateEngineWithHuman(
        int humanPlayerId,
        HumanSetPiecePreference pref = HumanSetPiecePreference.AlwaysTakeTeamSetPieces,
        StoppageTransitionMode transitionMode = StoppageTransitionMode.RealTimeSkippable,
        ulong seed = 505UL,
        int playersPerTeam = 11)
    {
        return new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = seed,
            PlayersPerTeam = playersPerTeam,
            HalfDurationSeconds = 600f,
            StoppageTransitionMode = transitionMode,
            DesignatedHumanPlayerId = humanPlayerId,
            HumanSetPiecePreference = pref
        });
    }

    private static void TriggerOutOfPlayAndSkipToReady(
        MatchSimulationEngine engine,
        Vector3 prevPos,
        Vector3 outPos,
        Vector3 vel,
        TeamId lastTouchedTeam,
        int lastTouchedId,
        RestartKind expectedKind)
    {
        engine.Rules.StartScenario(120f, MatchPeriod.FirstHalf, 0, 0, $"SP5_{expectedKind}");
        engine.Ball.PreviousPosition = prevPos;
        engine.Ball.Position = outPos;
        engine.Ball.Velocity = vel;
        engine.Ball.LastTouchedByTeam = lastTouchedTeam;
        engine.Ball.LastTouchedByPlayerId = lastTouchedId;

        // Step until the stoppage registers.
        for (int i = 0; i < 10 && engine.Rules.ActiveRestart != expectedKind; i++)
            engine.StepTick();

        Assert.Equal(expectedKind, engine.Rules.ActiveRestart);
        if (engine.Rules.CanSkipCurrentStoppage)
            Assert.True(engine.RequestSkipStoppage());

        Assert.Equal(StoppageSubPhase.Ready, engine.Rules.SubPhase);
    }

    private static void TriggerFoulAndSkipToReady(
        MatchSimulationEngine engine,
        Vector3 foulLocation,
        RestartKind expectedKind)
    {
        engine.Rules.StartScenario(120f, MatchPeriod.FirstHalf, 0, 0, $"SP5_{expectedKind}");
        int awayTacklerId = engine.Players.First(p => p.Team == TeamId.Away && p.Role != TacticalRole.Goalkeeper).Id;
        int homeVictimId = engine.Players.First(p => p.Team == TeamId.Home && p.Role != TacticalRole.Goalkeeper).Id;

        Assert.True(engine.Rules.EvaluateTackleFoul(
            awayTacklerId, homeVictimId, foulLocation, 0.90f, engine.Players, engine.Ball));
        Assert.Equal(expectedKind, engine.Rules.ActiveRestart);

        if (engine.Rules.CanSkipCurrentStoppage)
            Assert.True(engine.RequestSkipStoppage());

        Assert.Equal(StoppageSubPhase.Ready, engine.Rules.SubPhase);
    }

    [Fact]
    public void HumanTaker_ThrowIn_ClampsOutwardAimInward_AndExecutesOverheadThrow()
    {
        var engine = CreateEngineWithHuman(humanPlayerId: 2, HumanSetPiecePreference.AlwaysTakeTeamSetPieces);
        HumanInputController human = engine.LockedHumanController!;
        int awayId = engine.Players.First(p => p.Team == TeamId.Away && p.Role != TacticalRole.Goalkeeper).Id;

        TriggerOutOfPlayAndSkipToReady(
            engine,
            prevPos: new Vector3(10f, 0.11f, engine.Pitch.HalfWidth - 0.5f),
            outPos: new Vector3(10f, 0.11f, engine.Pitch.HalfWidth + 0.8f),
            vel: new Vector3(0f, 0f, 4f),
            lastTouchedTeam: TeamId.Away,
            lastTouchedId: awayId,
            expectedKind: RestartKind.ThrowIn);

        Assert.Equal(2, engine.Rules.DesignatedSetPieceTakerId);

        // Aim outward off the +Z touchline — must be clamped strictly inward (-Z).
        human.MoveStickXZ = new Vector2(0.1f, 1.0f);
        engine.StepTick();

        Assert.True(human.IsInSetPieceControlMode);
        Assert.True(human.SetPieceAimDirectionXZ.Y <= -0.17f,
            $"Throw-in aim was not clamped inward: {human.SetPieceAimDirectionXZ}");

        // Release Pass to execute overhead ThrowIn.
        human.ReleaseChargedKick(KickIntentType.GroundPass, 0.55f);

        bool resumed = false;
        for (int i = 0; i < 20; i++)
        {
            engine.StepTick();
            if (engine.Rules.SubPhase == StoppageSubPhase.None)
            {
                resumed = true;
                break;
            }
        }

        Assert.True(resumed, "Human throw-in did not resume live play.");
        Assert.True(engine.Ball.Velocity.Z < -0.5f,
            $"Ball did not launch inward onto the pitch: vel={engine.Ball.Velocity}");
        Assert.Equal(RestartKind.ThrowIn, engine.Rules.LastStampedRestartOrigin);
    }

    [Fact]
    public void HumanTaker_CornerKick_NeverDribblesOnMovement_AndExecutesWhippedCrossWithCurve()
    {
        var engine = CreateEngineWithHuman(humanPlayerId: 7, HumanSetPiecePreference.AlwaysTakeTeamSetPieces);
        HumanInputController human = engine.LockedHumanController!;
        int awayId = engine.Players.First(p => p.Team == TeamId.Away && p.Role != TacticalRole.Goalkeeper).Id;

        TriggerOutOfPlayAndSkipToReady(
            engine,
            prevPos: new Vector3(engine.Pitch.HalfLength - 0.5f, 0.11f, 18f),
            outPos: new Vector3(engine.Pitch.HalfLength + 0.8f, 0.11f, 18f),
            vel: new Vector3(4f, 0f, 0f),
            lastTouchedTeam: TeamId.Away,
            lastTouchedId: awayId,
            expectedKind: RestartKind.CornerKick);

        Assert.Equal(7, engine.Rules.DesignatedSetPieceTakerId);

        // Holding movement alone must NEVER dribble the dead ball off the corner flag.
        human.MoveStickXZ = new Vector2(-1f, -1f);
        for (int i = 0; i < 15; i++)
            engine.StepTick();

        Assert.Equal(StoppageSubPhase.Ready, engine.Rules.SubPhase);
        Assert.True(human.IsInSetPieceControlMode);
        Assert.True(human.SetPieceTargetPointXZ.HasValue);

        // Set explicit manual curve and release Cross -> should commit RunUp and strike whipped cross.
        human.MoveStickXZ = Vector2.Zero;
        human.SetPieceCurve01 = 0.85f;
        human.ReleaseChargedKick(KickIntentType.Cross, 0.72f);

        bool sawRunUp = false;
        bool resumed = false;
        Vector3 launchSpin = Vector3.Zero;
        for (int i = 0; i < 90; i++)
        {
            engine.StepTick();
            if (engine.Rules.SubPhase == StoppageSubPhase.RunUp)
                sawRunUp = true;
            if (engine.Rules.SubPhase == StoppageSubPhase.None)
            {
                resumed = true;
                launchSpin = engine.Ball.AngularVelocity;
                break;
            }
        }

        Assert.True(resumed, "Human corner cross did not execute and resume play.");
        Assert.True(sawRunUp || engine.Ball.Velocity.Length() > 5f);
        Assert.True(MathF.Abs(launchSpin.Y) > 0.5f, $"Corner cross had no Magnus spin: {launchSpin}");
        Assert.True(engine.Ball.Velocity.Length() > 8f, $"Corner cross launch too weak: {engine.Ball.Velocity}");
    }

    [Fact]
    public void HumanTaker_FreeKick_DirectCurledShot_RunsUpAndStrikesWithCurve()
    {
        var engine = CreateEngineWithHuman(humanPlayerId: 10, HumanSetPiecePreference.AlwaysTakeTeamSetPieces);
        HumanInputController human = engine.LockedHumanController!;
        Vector3 spot = new(engine.Pitch.HalfLength - 22f, 0f, 3.0f);

        TriggerFoulAndSkipToReady(engine, spot, RestartKind.FreeKick);
        Assert.Equal(10, engine.Rules.DesignatedSetPieceTakerId);

        human.AimPointXZ = new Vector2(engine.Pitch.HalfLength, -2.5f);
        human.SetPieceCurve01 = 0.75f;
        human.FinesseModifierHeld = true;
        engine.StepTick();

        Assert.True(human.IsInSetPieceControlMode);
        human.ReleaseChargedKick(KickIntentType.Shot, 0.78f);

        bool resumed = false;
        Vector3 launchVel = Vector3.Zero;
        Vector3 launchSpin = Vector3.Zero;
        for (int i = 0; i < 90; i++)
        {
            engine.StepTick();
            if (engine.Rules.SubPhase == StoppageSubPhase.None)
            {
                resumed = true;
                launchVel = engine.Ball.Velocity;
                launchSpin = engine.Ball.AngularVelocity;
                break;
            }
        }

        Assert.True(resumed, "Human direct free kick did not execute.");
        Assert.True(launchVel.X > 10f, $"Direct free kick did not travel toward goal: {launchVel}");
        Assert.True(MathF.Abs(launchSpin.Y) > 0.5f, $"Curled free kick had no spin: {launchSpin}");
    }

    [Fact]
    public void HumanTaker_PenaltyKick_ClampsGoalTarget_RunsUpAndStrikes()
    {
        var engine = CreateEngineWithHuman(humanPlayerId: 9, HumanSetPiecePreference.AlwaysTakeTeamSetPieces);
        HumanInputController human = engine.LockedHumanController!;
        Vector3 foulInBox = new(engine.Pitch.HalfLength - 10.0f, 0f, 2.0f);

        TriggerFoulAndSkipToReady(engine, foulInBox, RestartKind.PenaltyKick);
        Assert.Equal(9, engine.Rules.DesignatedSetPieceTakerId);

        // Aim far wide with mouse — penalty target Z must stay clamped to reasonable goal-frame bounds.
        human.AimPointXZ = new Vector2(engine.Pitch.HalfLength, 15.0f);
        engine.StepTick();

        Assert.True(human.IsInSetPieceControlMode);
        Assert.True(human.SetPieceTargetPointXZ.HasValue);
        Assert.InRange(human.SetPieceTargetPointXZ!.Value.Y, -4.3f, 4.3f);

        // Aim cleanly inside the right corner and strike.
        human.AimPointXZ = new Vector2(engine.Pitch.HalfLength, 2.4f);
        human.ReleaseChargedKick(KickIntentType.Shot, 0.75f);

        bool sawRunUp = false;
        bool resumed = false;
        Vector3 strikeVel = Vector3.Zero;
        for (int i = 0; i < 90; i++)
        {
            engine.StepTick();
            if (engine.Rules.SubPhase == StoppageSubPhase.RunUp)
                sawRunUp = true;
            if (engine.Rules.SubPhase == StoppageSubPhase.None)
            {
                resumed = true;
                strikeVel = engine.Ball.Velocity;
                break;
            }
        }

        Assert.True(sawRunUp, "Penalty kick should execute a RunUp from behind the spot.");
        Assert.True(resumed, "Human penalty kick did not strike and resume play.");
        Assert.True(strikeVel.X > 12f, $"Penalty strike velocity too low: {strikeVel}");
        Assert.True(strikeVel.Z > 1.0f, $"Penalty strike did not aim toward +Z corner: {strikeVel}");
    }

    [Fact]
    public void HumanTaker_GoalKick_AsGoalkeeper_ExecutesLoftedDistribution()
    {
        var engine = CreateEngineWithHuman(humanPlayerId: 1, HumanSetPiecePreference.AlwaysTakeTeamSetPieces);
        HumanInputController human = engine.LockedHumanController!;
        int awayId = engine.Players.First(p => p.Team == TeamId.Away && p.Role != TacticalRole.Goalkeeper).Id;

        // Ball crosses Home's own goal line (-X) last touched by Away -> Home Goal Kick.
        TriggerOutOfPlayAndSkipToReady(
            engine,
            prevPos: new Vector3(-engine.Pitch.HalfLength + 0.5f, 0.11f, 16f),
            outPos: new Vector3(-engine.Pitch.HalfLength - 0.8f, 0.11f, 16f),
            vel: new Vector3(-4f, 0f, 0f),
            lastTouchedTeam: TeamId.Away,
            lastTouchedId: awayId,
            expectedKind: RestartKind.GoalKick);

        Assert.Equal(1, engine.Rules.DesignatedSetPieceTakerId);

        human.MoveStickXZ = new Vector2(1f, -0.2f);
        engine.StepTick();
        Assert.True(human.IsInSetPieceControlMode);

        human.ReleaseChargedKick(KickIntentType.Cross, 0.80f);

        bool resumed = false;
        for (int i = 0; i < 45; i++)
        {
            engine.StepTick();
            if (engine.Rules.SubPhase == StoppageSubPhase.None)
            {
                resumed = true;
                break;
            }
        }

        Assert.True(resumed, "Human GK goal kick did not execute.");
        Assert.True(engine.Ball.Velocity.X > 8f, $"Goal kick did not travel upfield: {engine.Ball.Velocity}");
        Assert.True(engine.Ball.Velocity.Y > 3f, $"Lofted goal kick had no upward loft: {engine.Ball.Velocity}");
    }

    [Fact]
    public void HumanTaker_Kickoff_MovementNeverDribbles_PassResumesPlay()
    {
        var engine = CreateEngineWithHuman(
            humanPlayerId: 9,
            HumanSetPiecePreference.AlwaysTakeTeamSetPieces,
            StoppageTransitionMode.InstantReady);
        HumanInputController human = engine.LockedHumanController!;

        Assert.Equal(RestartKind.Kickoff, engine.Rules.ActiveRestart);
        Assert.Equal(StoppageSubPhase.Ready, engine.Rules.SubPhase);
        Assert.Equal(9, engine.Rules.DesignatedSetPieceTakerId);

        // Moving the stick alone must never dribble the kickoff off the centre spot.
        human.MoveStickXZ = new Vector2(1f, 0f);
        for (int i = 0; i < 20; i++)
            engine.StepTick();

        Assert.Equal(StoppageSubPhase.Ready, engine.Rules.SubPhase);
        Assert.True(Vector2.Distance(new Vector2(engine.Ball.Position.X, engine.Ball.Position.Z), Vector2.Zero) < 0.25f);

        // Pressing Pass executes a lawful kickoff pass.
        human.MoveStickXZ = new Vector2(-1f, 0f);
        human.ReleaseChargedKick(KickIntentType.GroundPass, 0.50f);

        bool resumed = false;
        for (int i = 0; i < 20; i++)
        {
            engine.StepTick();
            if (engine.Rules.SubPhase == StoppageSubPhase.None)
            {
                resumed = true;
                break;
            }
        }

        Assert.True(resumed, "Human kickoff pass did not resume play.");
        Assert.True(engine.Ball.Velocity.Length() > 4f);
    }

    [Fact]
    public void HumanStoppageRequests_TakeSetPieceAndSkip_WorkDeterministicallyViaController()
    {
        var engine = CreateEngineWithHuman(humanPlayerId: 5, HumanSetPiecePreference.NeverAutoTake);
        HumanInputController human = engine.LockedHumanController!;
        int awayId = engine.Players.First(p => p.Team == TeamId.Away && p.Role != TacticalRole.Goalkeeper).Id;

        engine.Rules.StartScenario(120f, MatchPeriod.FirstHalf, 0, 0, "SP5_TakeAndSkip");
        engine.Ball.PreviousPosition = new Vector3(engine.Pitch.HalfLength - 0.5f, 0.11f, 18f);
        engine.Ball.Position = new Vector3(engine.Pitch.HalfLength + 0.8f, 0.11f, 18f);
        engine.Ball.Velocity = new Vector3(4f, 0f, 0f);
        engine.Ball.LastTouchedByTeam = TeamId.Away;
        engine.Ball.LastTouchedByPlayerId = awayId;

        for (int i = 0; i < 10 && engine.Rules.ActiveRestart != RestartKind.CornerKick; i++)
            engine.StepTick();

        Assert.Equal(RestartKind.CornerKick, engine.Rules.ActiveRestart);
        Assert.NotEqual(5, engine.Rules.DesignatedSetPieceTakerId);

        // Step one tick during Aftermath so human controller observes stoppage flags.
        engine.StepTick();
        Assert.True(human.LastCanSkipStoppage);
        Assert.True(human.LastCanTakeSetPiece);
        Assert.False(human.IsInSetPieceControlMode);

        int initialCutCount = engine.Rules.StoppageTransitionCutCount;

        // Opt in as taker and skip directly to Ready in one deterministic handoff.
        human.RequestTakeSetPiece();
        human.RequestSkipStoppage();
        engine.StepTick();

        Assert.Equal(5, engine.Rules.DesignatedSetPieceTakerId);
        Assert.Equal(StoppageSubPhase.Ready, engine.Rules.SubPhase);
        Assert.Equal(initialCutCount + 1, engine.Rules.StoppageTransitionCutCount);
        Assert.True(human.IsInSetPieceControlMode);
    }

    [Fact]
    public void OffBallHuman_CallForPass_DuringAiThrowIn_DeliveredWhenOpen_RejectedWhenTightlyMarked()
    {
        // Case 1: Human is wide open in-field during an AI throw-in -> AI honours CallForPass.
        var openEngine = CreateEngineWithHuman(
            humanPlayerId: 8,
            HumanSetPiecePreference.NeverAutoTake,
            StoppageTransitionMode.RealTimeSkippable,
            seed: 701UL);
        HumanInputController openHuman = openEngine.LockedHumanController!;
        int awayId = openEngine.Players.First(p => p.Team == TeamId.Away && p.Role != TacticalRole.Goalkeeper).Id;

        TriggerOutOfPlayAndSkipToReady(
            openEngine,
            prevPos: new Vector3(5f, 0.11f, openEngine.Pitch.HalfWidth - 0.5f),
            outPos: new Vector3(5f, 0.11f, openEngine.Pitch.HalfWidth + 0.8f),
            vel: new Vector3(0f, 0f, 4f),
            lastTouchedTeam: TeamId.Away,
            lastTouchedId: awayId,
            expectedKind: RestartKind.ThrowIn);

        Assert.NotEqual(8, openEngine.Rules.DesignatedSetPieceTakerId);
        Vector3 spot = openEngine.Rules.RestartSpot;

        FootballerState humanState = openEngine.Players.First(p => p.Id == 8);
        humanState.Position = new Vector3(11f, 0f, openEngine.Pitch.HalfWidth - 8.0f);
        humanState.Velocity = Vector3.Zero;

        foreach (var p in openEngine.Players)
        {
            if (p.Team == TeamId.Away)
                p.Position = new Vector3(-25f, 0f, -15f);
        }

        // Off-ball human raises CallForPass before the AI thrower executes.
        openHuman.Communication.RaiseCallForPass(TeamId.Home, 8, 2.5f, throughBall: false);
        Assert.Equal(8, openHuman.Communication.HumanCallForPassPlayerId);

        bool deliveredToHuman = false;
        for (int i = 0; i < 60; i++)
        {
            openEngine.StepTick();
            if (openEngine.Rules.SubPhase == StoppageSubPhase.None)
            {
                Vector2 throwDir = SimMath.SafeNormalize(
                    new Vector2(openEngine.Ball.Velocity.X, openEngine.Ball.Velocity.Z), Vector2.Zero);
                Vector2 toHuman = SimMath.SafeNormalize(
                    new Vector2(humanState.Position.X - spot.X, humanState.Position.Z - spot.Z), Vector2.Zero);
                deliveredToHuman = Vector2.Dot(throwDir, toHuman) > 0.85f;
                break;
            }
        }

        Assert.True(deliveredToHuman, "AI throw-in taker did not deliver to wide-open calling human.");

        // Also verify HumanInputController itself raises CallForPass on Pass press during an own-team
        // Ready stoppage even though PossessingTeam is null on a dead ball.
        var callEngine = CreateEngineWithHuman(
            humanPlayerId: 8,
            HumanSetPiecePreference.NeverAutoTake,
            StoppageTransitionMode.RealTimeSkippable,
            seed: 703UL);
        HumanInputController callHuman = callEngine.LockedHumanController!;
        int awayId3 = callEngine.Players.First(p => p.Team == TeamId.Away && p.Role != TacticalRole.Goalkeeper).Id;
        TriggerOutOfPlayAndSkipToReady(
            callEngine,
            prevPos: new Vector3(5f, 0.11f, callEngine.Pitch.HalfWidth - 0.5f),
            outPos: new Vector3(5f, 0.11f, callEngine.Pitch.HalfWidth + 0.8f),
            vel: new Vector3(0f, 0f, 4f),
            lastTouchedTeam: TeamId.Away,
            lastTouchedId: awayId3,
            expectedKind: RestartKind.ThrowIn);
        callHuman.ReleaseChargedKick(KickIntentType.GroundPass, 0.50f);
        callEngine.StepTick();
        Assert.Equal(8, callHuman.Communication.HumanCallForPassPlayerId);

        // Case 2: Defender glued directly onto the human -> AI must reject suicidal throw into the marker.
        var markedEngine = CreateEngineWithHuman(
            humanPlayerId: 8,
            HumanSetPiecePreference.NeverAutoTake,
            StoppageTransitionMode.RealTimeSkippable,
            seed: 702UL);
        HumanInputController markedHuman = markedEngine.LockedHumanController!;
        int awayId2 = markedEngine.Players.First(p => p.Team == TeamId.Away && p.Role != TacticalRole.Goalkeeper).Id;

        TriggerOutOfPlayAndSkipToReady(
            markedEngine,
            prevPos: new Vector3(5f, 0.11f, markedEngine.Pitch.HalfWidth - 0.5f),
            outPos: new Vector3(5f, 0.11f, markedEngine.Pitch.HalfWidth + 0.8f),
            vel: new Vector3(0f, 0f, 4f),
            lastTouchedTeam: TeamId.Away,
            lastTouchedId: awayId2,
            expectedKind: RestartKind.ThrowIn);

        int takerId = markedEngine.Rules.DesignatedSetPieceTakerId!.Value;
        Assert.NotEqual(8, takerId);
        Vector3 spot2 = markedEngine.Rules.RestartSpot;

        FootballerState markedHumanState = markedEngine.Players.First(p => p.Id == 8);
        markedHumanState.Position = new Vector3(13f, 0f, markedEngine.Pitch.HalfWidth - 6.0f);
        markedHumanState.Velocity = Vector3.Zero;

        // Place an Away defender directly on top of the human.
        FootballerState marker = markedEngine.Players.First(p => p.Team == TeamId.Away && p.Role != TacticalRole.Goalkeeper);
        marker.Position = new Vector3(12.2f, 0f, markedEngine.Pitch.HalfWidth - 5.4f);
        marker.Velocity = Vector3.Zero;

        // Place a safe open backward Home teammate so the AI has a lawful alternative.
        FootballerState safeMate = markedEngine.Players.First(p => p.Team == TeamId.Home && p.Id != takerId && p.Id != 8 && p.Role != TacticalRole.Goalkeeper);
        safeMate.Position = new Vector3(-5f, 0f, markedEngine.Pitch.HalfWidth - 8.5f);
        safeMate.Velocity = Vector3.Zero;

        foreach (var p in markedEngine.Players)
        {
            if (p.Team == TeamId.Away && p.Id != marker.Id)
                p.Position = new Vector3(-30f, 0f, -20f);
        }

        markedHuman.ReleaseChargedKick(KickIntentType.GroundPass, 0.50f);
        bool resumed = false;
        bool threwIntoMarkedHuman = false;
        for (int i = 0; i < 150; i++)
        {
            markedEngine.StepTick();
            if (markedEngine.Rules.SubPhase == StoppageSubPhase.None)
            {
                resumed = true;
                Vector2 throwDir = SimMath.SafeNormalize(
                    new Vector2(markedEngine.Ball.Velocity.X, markedEngine.Ball.Velocity.Z), Vector2.Zero);
                Vector2 toMarked = SimMath.SafeNormalize(
                    new Vector2(markedHumanState.Position.X - spot2.X, markedHumanState.Position.Z - spot2.Z), Vector2.Zero);
                threwIntoMarkedHuman = Vector2.Dot(throwDir, toMarked) > 0.92f;
                break;
            }
        }

        Assert.True(resumed, "AI throw-in did not execute fallback.");
        Assert.False(threwIntoMarkedHuman, "AI throw-in threw directly into a tightly marked calling human instead of safe outlet.");
    }
}
