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
    // ---------------------------------------------------------------------
    // Batch 9 — F10 (ownership model + central responder), F11 (scoped reception assist)
    // ---------------------------------------------------------------------

    private static (
        BallPossessionTracker Tracker,
        TeamTacticalCoordinator Coordinator,
        FootballerState[] Players,
        BallState Ball) PossessionScenario()
    {
        var players = new[]
        {
            Player(8, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-0.4f, 0f, 0f)),
            Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(14f, 0f, 3f)),
            Player(12, TeamId.Away, TacticalRole.Goalkeeper, new Vector3(0f, 0f, 2f)),
            Player(13, TeamId.Away, TacticalRole.CenterBack, new Vector3(4f, 0f, 0f))
        };
        var ball = new BallState
        {
            Position = new Vector3(0f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 8
        };

        return (new BallPossessionTracker(), new TeamTacticalCoordinator(new PitchDimensions()), players, ball);
    }

    /// <summary>
    /// Audit F10: the model must distinguish a controlled ball, a pass in flight, a deflection and a
    /// keeper's held ball instead of treating "last touch" as all four at once.
    /// </summary>
    [Fact]
    public void F10_OwnershipModel_SeparatesControlStates()
    {
        var (tracker, _, players, ball) = PossessionScenario();

        tracker.Update(players, ball,
            new[] { new BallContactEvent(1, BallContactKind.Collection, 8, TeamId.Home, ball.Position) }, Dt);
        Assert.Equal(BallControlState.Controlled, tracker.Current.State);
        Assert.Equal(TeamId.Home, tracker.Current.PossessionTeam);
        Assert.Equal(8, tracker.Current.ControllingPlayerId);

        ball.Velocity = new Vector3(10f, 0f, 0f);
        tracker.Update(players, ball,
            new[]
            {
                new BallContactEvent(2, BallContactKind.Kick, 8, TeamId.Home, ball.Position)
                {
                    Intent = KickIntentType.GroundPass,
                    IntendedReceiverId = 9
                }
            }, Dt);
        Assert.Equal(BallControlState.InFlightPass, tracker.Current.State);
        Assert.Equal(TeamId.Home, tracker.Current.PossessionTeam);
        Assert.Equal(9, tracker.Current.IntendedReceiverId);
        Assert.Null(tracker.Current.ControllingPlayerId);

        // A parry is a deflection: the ball is loose and the keeper's team does not gain possession.
        ball.Velocity = new Vector3(-5f, 0f, 1f);
        tracker.Update(players, ball,
            new[] { new BallContactEvent(3, BallContactKind.Save, 12, TeamId.Away, ball.Position) { IsParry = true } }, Dt);
        Assert.Equal(BallControlState.Loose, tracker.Current.State);
        Assert.Equal(TeamId.Home, tracker.Current.PossessionTeam);

        // A clean catch is an authoritatively held ball.
        ball.Velocity = Vector3.Zero;
        tracker.Update(players, ball,
            new[] { new BallContactEvent(4, BallContactKind.Save, 12, TeamId.Away, ball.Position) }, Dt);
        Assert.Equal(BallControlState.KeeperHeld, tracker.Current.State);
        Assert.Equal(TeamId.Away, tracker.Current.PossessionTeam);
        Assert.Equal(12, tracker.Current.ControllingPlayerId);
    }

    /// <summary>
    /// Audit F10: a deflection used to flip team possession to the defending team after 0.45 s of
    /// unchanged last touch, even though nobody controlled the ball.
    /// </summary>
    [Fact]
    public void F10_Deflection_DoesNotHandPossessionToTheDefendingTeam()
    {
        var (tracker, coordinator, players, ball) = PossessionScenario();

        tracker.Update(players, ball,
            new[] { new BallContactEvent(1, BallContactKind.Collection, 8, TeamId.Home, ball.Position) }, Dt);
        coordinator.ObservePossession(tracker.Current, ball, 1f, Dt);
        Assert.Equal(TeamId.Home, coordinator.ConfirmedPossessingTeam);

        // Away keeper parries the shot away; last touch is now Away, but the ball is loose.
        ball.LastTouchedByTeam = TeamId.Away;
        ball.LastTouchedByPlayerId = 12;
        ball.Velocity = new Vector3(-5f, 0f, 1f);
        tracker.Update(players, ball,
            new[] { new BallContactEvent(2, BallContactKind.Save, 12, TeamId.Away, ball.Position) { IsParry = true } }, Dt);

        for (int i = 0; i < 60; i++)
            coordinator.ObservePossession(tracker.Current, ball, 1f, Dt);

        Assert.Equal(BallControlState.Loose, tracker.Current.State);
        Assert.Equal(TeamId.Home, coordinator.ConfirmedPossessingTeam);
    }

    /// <summary>
    /// A clearance is a deliberate play, so it is a real change of team possession — unlike a
    /// deflection. This keeps the match flowing after clearances instead of freezing shape.
    /// </summary>
    [Fact]
    public void F10_DeliberateClearance_ChangesPossessionImmediately()
    {
        var (tracker, coordinator, players, ball) = PossessionScenario();

        tracker.Update(players, ball,
            new[] { new BallContactEvent(1, BallContactKind.Collection, 8, TeamId.Home, ball.Position) }, Dt);
        coordinator.ObservePossession(tracker.Current, ball, 1f, Dt);

        ball.LastTouchedByTeam = TeamId.Away;
        ball.LastTouchedByPlayerId = 13;
        tracker.Update(players, ball,
            new[]
            {
                new BallContactEvent(2, BallContactKind.Kick, 13, TeamId.Away, ball.Position)
                {
                    Intent = KickIntentType.Clearance
                }
            }, Dt);
        coordinator.ObservePossession(tracker.Current, ball, 1f, Dt);

        Assert.Equal(BallControlState.Loose, tracker.Current.State);
        Assert.Equal(TeamId.Away, coordinator.ConfirmedPossessingTeam);
    }

    /// <summary>
    /// Audit F10: authoritative control must switch team possession on that very tick, not after the
    /// old 0.45 s last-touch confirmation window.
    /// </summary>
    [Fact]
    public void F10_ControlChange_IsAppliedImmediately()
    {
        var (tracker, coordinator, players, ball) = PossessionScenario();
        tracker.Update(players, ball,
            new[] { new BallContactEvent(1, BallContactKind.Collection, 8, TeamId.Home, ball.Position) }, Dt);
        coordinator.ObservePossession(tracker.Current, ball, 1f, Dt);
        Assert.Equal(TeamId.Home, coordinator.ConfirmedPossessingTeam);

        // Away #13 takes the ball off him.
        var away = players.Single(p => p.Id == 13);
        away.Position = ball.Position + new Vector3(0.3f, 0f, 0f);
        tracker.Update(players, ball,
            new[] { new BallContactEvent(2, BallContactKind.Tackle, 13, TeamId.Away, ball.Position) }, Dt);
        coordinator.ObservePossession(tracker.Current, ball, 1f, Dt);

        Assert.Equal(BallControlState.Controlled, tracker.Current.State);
        Assert.Equal(TeamId.Away, coordinator.ConfirmedPossessingTeam);
    }

    /// <summary>
    /// Audit F10: an idle human standing nearest a loose ball used to suppress every AI team-mate
    /// (the human counted as the "closest team-mate"). The central election must pick an AI that
    /// can actually reach the ball, and the elected player must get a responder action.
    /// </summary>
    [Fact]
    public void F10_IdleHumanNearest_DoesNotSuppressTheAiResponder()
    {
        var pitch = new PitchDimensions();
        var human = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(1.0f, 0f, 0.4f));
        var mate = Player(10, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(6f, 0f, -3f));
        var ball = new BallState { Position = new Vector3(0f, 0.11f, 0f), LastTouchedByTeam = TeamId.Home };
        var players = new[] { human, mate };

        var election = new BallResponderElection(pitch);
        election.Update(players, ball, BallPossessionSnapshot.Loose, human.Id);

        Assert.Equal(10, election.GetResponder(TeamId.Home));
        Assert.False(election.IsResponder(TeamId.Home, human.Id),
            "The human was elected as the AI responder");

        var observation = new PerceptionSystem().BuildObservation(
            mate, players, ball, TeamId.Home, MatchPhase.FirstHalf, 10f, 1f, false,
            TeamTacticalProfile.PossessionControl, new SeededRandom(42),
            BallPossessionSnapshot.Loose, isDesignatedBallResponder: true);

        var ai = new TacticalUtilityAiController(pitch);
        for (int i = 0; i < 12; i++) ai.Decide(observation, Dt);

        Assert.Contains(ai.LastCandidates, c => c.ActionName is "InterceptPassRay" or "CloseDownCarrier" or "ExecuteTackle");

        // Without the election flag the same player must not chase (this is the old suppression).
        var passive = new PerceptionSystem().BuildObservation(
            mate, players, ball, TeamId.Home, MatchPhase.FirstHalf, 10f, 1f, false,
            TeamTacticalProfile.PossessionControl, new SeededRandom(42),
            BallPossessionSnapshot.Loose, isDesignatedBallResponder: false);
        var idleAi = new TacticalUtilityAiController(pitch);
        for (int i = 0; i < 12; i++) idleAi.Decide(passive, Dt);
        Assert.DoesNotContain(idleAi.LastCandidates,
            c => c.ActionName is "InterceptPassRay" or "CloseDownCarrier" or "ExecuteTackle");
    }

    /// <summary>
    /// Audit F10: the AI must not crowd a human who was the planned receiver of a pass; an AI
    /// intended receiver, on the other hand, is elected directly.
    /// </summary>
    [Fact]
    public void F10_IntendedHumanReceiver_IsLeftAloneButAnAiReceiverIsElected()
    {
        var pitch = new PitchDimensions();
        var human = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(10f, 0f, 0f));
        var mate = Player(10, TeamId.Home, TacticalRole.Winger, new Vector3(14f, 0f, 3f));
        var ball = new BallState
        {
            Position = new Vector3(6f, 0.11f, 0f),
            Velocity = new Vector3(10f, 0f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 8
        };
        var players = new[] { human, mate };

        var toHuman = new BallPossessionSnapshot(BallControlState.InFlightPass, TeamId.Home, null, 9);
        var election = new BallResponderElection(pitch);
        election.Update(players, ball, toHuman, human.Id);
        Assert.Null(election.GetResponder(TeamId.Home));

        var toAi = toHuman with { IntendedReceiverId = 10 };
        election.Update(players, ball, toAi, human.Id);
        Assert.Equal(10, election.GetResponder(TeamId.Home));
    }

    /// <summary>
    /// Audit F10: the election must not flicker between two team-mates when their distances are
    /// nearly equal, but must hand over once the incumbent is clearly beaten.
    /// </summary>
    [Fact]
    public void F10_ResponderElection_KeepsTheIncumbentUntilClearlyBeaten()
    {
        var pitch = new PitchDimensions();
        var first = Player(10, TeamId.Home, TacticalRole.CenterBack, new Vector3(10f, 0f, 0f));
        var rival = Player(11, TeamId.Home, TacticalRole.CenterBack, new Vector3(12f, 0f, 0f));
        var ball = new BallState { Position = Vector3.Zero };
        var players = new[] { first, rival };

        var election = new BallResponderElection(pitch);
        election.Update(players, ball, BallPossessionSnapshot.Loose, null);
        Assert.Equal(10, election.GetResponder(TeamId.Home));

        // Marginally closer: the incumbent keeps the job.
        rival.Position = new Vector3(10.5f, 0f, 0f);
        election.Update(players, ball, BallPossessionSnapshot.Loose, null);
        Assert.Equal(10, election.GetResponder(TeamId.Home));

        // Clearly closer: the job moves.
        rival.Position = new Vector3(2f, 0f, 0f);
        election.Update(players, ball, BallPossessionSnapshot.Loose, null);
        Assert.Equal(11, election.GetResponder(TeamId.Home));
    }

    /// <summary>
    /// A planned pass must publish who it was for, so reception and possession do not have to guess
    /// the receiver from proximity.
    /// </summary>
    [Fact]
    public void F10_PlannedPass_PublishesItsIntendedReceiver()
    {
        var pitch = new PitchDimensions();
        var passer = Player(8, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-0.4f, 0f, 0f));
        var mate = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(18f, 0f, 0f));
        var ball = new BallState
        {
            Position = new Vector3(0.1f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 8
        };

        var ai = new TacticalUtilityAiController(pitch);
        var observation = Observe(passer, new[] { passer, mate }, ball);
        for (int i = 0; i < 40; i++) ai.Decide(observation, Dt);

        var candidate = ai.LastCandidates.FirstOrDefault(c => c.ActionName.Contains("To#9"));
        Assert.True(candidate.ActionName is not null, "No pass to #9 was offered");

        passer.LastCommand = candidate.Command;
        var execution = new FootballerExecutionSystem(pitch);
        execution.UpdateLocomotionAndContacts(new[] { passer }, ball, new SeededRandom(1), Dt);

        var contact = Assert.Single(execution.ContactEvents);
        Assert.Equal(BallContactKind.Kick, contact.Kind);
        Assert.Equal(KickIntentType.GroundPass, contact.Intent);
        Assert.Equal(9, contact.IntendedReceiverId);

        var tracker = new BallPossessionTracker();
        tracker.Update(new[] { passer, mate }, ball, execution.ContactEvents, Dt);
        Assert.Equal(BallControlState.InFlightPass, tracker.Current.State);
        Assert.Equal(9, tracker.Current.IntendedReceiverId);
    }

    // ---- F11: reception assistance is scoped to a designated receiver ----

    private static (Vector2 Intended, Vector2 Bystander) RunReceptionAssist(
        ReceptionAssistContext? context,
        Vector2? intendedMove = null)
    {
        var pitch = new PitchDimensions();

        FootballerState Receiver(int id, Vector3 position, Vector2 move)
        {
            var player = Player(id, TeamId.Home, TacticalRole.Striker, position);
            player.LastCommand = new FootballerCommand(
                move, move, false, false, false, false, false,
                Vector3.Zero, KickIntentType.None, Vector3.UnitX, 0f, 0f);
            return player;
        }

        var intended = Receiver(9, new Vector3(4f, 0f, 1.2f), intendedMove ?? new Vector2(0f, 1f));
        var bystander = Receiver(10, new Vector3(3f, 0f, 2.2f), new Vector2(0f, 1f));
        var ball = context is null
            ? new BallState { Position = new Vector3(0f, 0.11f, 0f), LastTouchedByTeam = TeamId.Home, LastTouchedByPlayerId = 8 }
            : new BallState
            {
                Position = new Vector3(0f, 0.11f, 0f),
                Velocity = new Vector3(10f, 0f, 0f),
                LastTouchedByTeam = TeamId.Home,
                LastTouchedByPlayerId = 8
            };

        var execution = new FootballerExecutionSystem(pitch);
        for (int i = 0; i < 20; i++)
        {
            execution.UpdateLocomotionAndContacts(
                new[] { intended, bystander }, ball, new SeededRandom(1), Dt,
                receptionAssist: context);
        }

        return (new Vector2(intended.Position.X, intended.Position.Z),
                new Vector2(bystander.Position.X, bystander.Position.Z));
    }

    /// <summary>
    /// Audit F11: only the pass's designated receiver may be steered; a second nearby team-mate must
    /// move exactly as they would with no pass at all.
    /// </summary>
    [Fact]
    public void F11_ReceptionAssist_OnlyMovesTheDesignatedReceiver()
    {
        var baseline = RunReceptionAssist(null);
        var assisted = RunReceptionAssist(
            new ReceptionAssistContext(BallControlState.InFlightPass, 9, HumanPlayerId: null));

        Assert.Equal(baseline.Bystander, assisted.Bystander);
        Assert.NotEqual(baseline.Intended, assisted.Intended);
        // The assist pulls the receiver toward the pass line (Z ≈ 0), so they gain less ground away.
        Assert.True(assisted.Intended.Y < baseline.Intended.Y - 0.05f,
            $"Designated receiver was not steered onto the pass line ({baseline.Intended.Y:F2} -> {assisted.Intended.Y:F2})");
    }

    /// <summary>
    /// Audit F11: assistance used to fire for any moving friendly ball, including a team-mate's
    /// controlled dribble. It must now require an actual pass in flight.
    /// </summary>
    [Fact]
    public void F11_ReceptionAssist_DoesNotActivateForAControlledDribble()
    {
        var baseline = RunReceptionAssist(null);
        var dribble = RunReceptionAssist(
            new ReceptionAssistContext(BallControlState.Controlled, 9, HumanPlayerId: null));

        Assert.Equal(baseline, dribble);
    }

    /// <summary>
    /// Audit F11: a human deliberately running away from an incoming pass must keep their input.
    /// </summary>
    [Fact]
    public void F11_ReceptionAssist_HumanRunningAway_KeepsTheirInput()
    {
        var baseline = RunReceptionAssist(null);
        var declining = RunReceptionAssist(
            new ReceptionAssistContext(BallControlState.InFlightPass, 9, HumanPlayerId: 9));

        Assert.Equal(baseline, declining);
        Assert.True(declining.Intended.Y > 1.2f, "The human did not move in the commanded direction");
    }

    /// <summary>
    /// Audit F11: the human's pass assist must also publish the receiver it selected, so a
    /// subsequent reception is scoped to that player.
    /// </summary>
    [Fact]
    public void F11_AssistedHumanPass_CarriesItsIntendedReceiver()
    {
        var human = new HumanInputController(9);
        var self = Player(9, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero);
        var mate = Player(10, TeamId.Home, TacticalRole.Striker, new Vector3(12f, 0f, 0f));
        var ball = new BallState
        {
            Position = new Vector3(0.45f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 9
        };

        var observation = Observe(self, new[] { self, mate }, ball);
        human.ReleaseChargedKick(KickIntentType.GroundPass, 0.5f);
        var command = human.Decide(observation, Dt);

        Assert.Equal(KickIntentType.GroundPass, command.KickType);
        Assert.Equal(10, command.IntendedReceiverId);
    }

    [Fact]
    public void ReceptionAssist_PreservesBrakingThrottleMagnitude_InsteadOfRenormalizingToFullSpeed()
    {
        var pitch = new PitchDimensions();
        var intended = Player(9, TeamId.Home, TacticalRole.Striker, new Vector3(4f, 0f, 1.2f));
        intended.Velocity = new Vector3(0f, 0f, -7.2f);
        intended.FacingXZ = new Vector2(0f, -1f);
        intended.LastCommand = new FootballerCommand(
            new Vector2(0f, -0.25f), new Vector2(0f, -1f), true, false, false, false, false,
            Vector3.Zero, KickIntentType.None, Vector3.UnitX, 0f, 0f);

        var ball = new BallState
        {
            Position = new Vector3(0f, 0.11f, 0f),
            Velocity = new Vector3(10f, 0f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 8
        };

        var execution = new FootballerExecutionSystem(pitch);
        float initialSpeed = intended.Velocity.Length();
        execution.UpdateLocomotionAndContacts(
            new[] { intended }, ball, new SeededRandom(1), Dt,
            receptionAssist: new ReceptionAssistContext(BallControlState.InFlightPass, 9, HumanPlayerId: null));

        float afterSpeed = intended.Velocity.Length();
        Assert.True(afterSpeed < initialSpeed,
            $"Reception Assist must preserve braking throttle instead of re-normalizing to full sprint ({initialSpeed:F2} -> {afterSpeed:F2} m/s)");
    }

    // ---------------------------------------------------------------------
    // Batch 10 — F03 (authoritative keeper hold and single release)
    // ---------------------------------------------------------------------

    /// <summary>
    /// Sets up a keeper saving a goalward shot from 0.5 m away, which the save branch turns into a
    /// clean catch. <paramref name="facingX"/> is the keeper's pre-catch body direction.
    /// </summary>
    private static (FootballerState Keeper, BallState Ball, FootballerExecutionSystem Execution) KeeperCatch(
        TeamId keeperTeam = TeamId.Home,
        float facingX = 1f)
    {
        var pitch = new PitchDimensions();
        bool home = keeperTeam == TeamId.Home;
        float keeperX = home ? -51.9f : 51.9f;

        var keeper = Player(1, keeperTeam, TacticalRole.Goalkeeper, new Vector3(keeperX, 0f, 0f));
        keeper.FacingXZ = new Vector2(facingX, 0f);
        keeper.LastCommand = FootballerCommand.Idle with { DesiredFacingDirectionXZ = keeper.FacingXZ };

        var ball = new BallState
        {
            Position = new Vector3(keeperX + (home ? 0.5f : -0.5f), 0.11f, 0f),
            Velocity = new Vector3(home ? -12f : 12f, 0f, 0f),
            LastTouchedByTeam = home ? TeamId.Away : TeamId.Home,
            LastTouchedByPlayerId = home ? 12 : 8
        };

        var execution = new FootballerExecutionSystem(pitch);
        execution.UpdateLocomotionAndContacts(new[] { keeper }, ball, new SeededRandom(1), Dt);
        return (keeper, ball, execution);
    }

    /// <summary>
    /// Audit F03: a "clean catch" used to place a loose ball 0.42 m in front with 1 m/s. It must be
    /// authoritatively held instead, and a held ball must be invisible to ball physics.
    /// </summary>
    [Fact]
    public void F03_CleanCatch_IsHeldAndExcludedFromBallPhysics()
    {
        var (keeper, ball, _) = KeeperCatch();

        Assert.Equal("GK:CleanCatch", keeper.LastExecutionDiagnostic);
        Assert.Equal(keeper.Id, ball.HeldByPlayerId);
        Assert.True(ball.HeldReleaseDelaySeconds > 0f, "No hold delay was applied");
        Assert.Equal(Vector3.Zero, ball.Velocity);
        Assert.Equal(Vector3.Zero, ball.AngularVelocity);

        Vector3 heldPosition = ball.Position;
        new BallPhysicsSolver().Step(ball, Dt);

        Assert.Equal(heldPosition, ball.Position);
        Assert.Equal(keeper.Id, ball.HeldByPlayerId);
    }

    /// <summary>
    /// Audit F03: with the keeper at its own goal line, facing either toward or away from its goal,
    /// the old catch→rush→tackle sequence crossed the own goal line in 31 / 82 ticks.
    /// </summary>
    [Theory]
    [InlineData(-1f)]
    [InlineData(1f)]
    public void F03_CleanCatch_FacingEitherWay_DoesNotProduceAnOwnGoal(float facingX)
    {
        var pitch = new PitchDimensions();
        var (keeper, ball, execution) = KeeperCatch(facingX: facingX);
        var controller = new GoalkeeperController(pitch);
        var solver = new BallPhysicsSolver();

        bool ownGoal = false;
        for (int tick = 1; tick <= 150; tick++)
        {
            var players = new[] { keeper };
            keeper.LastCommand = controller.Decide(Observe(keeper, players, ball), Dt);
            execution.UpdateLocomotionAndContacts(players, ball, new SeededRandom((ulong)tick), Dt);
            solver.Step(ball, Dt);

            if (ball.Position.X < -pitch.HalfLength - 0.11f &&
                MathF.Abs(ball.Position.Z) < pitch.HalfGoalWidth)
            {
                ownGoal = true;
            }
        }

        Assert.False(ownGoal, "A keeper catch still ended up in its own goal");
        Assert.True(ball.Position.X > -pitch.HalfLength,
            $"Ball finished behind its own goal line at {ball.Position}");
    }

    /// <summary>
    /// Save at both goal lines: the hold must belong to the saving keeper's team, not be inferred
    /// from a hard-coded side of the pitch.
    /// </summary>
    [Theory]
    [InlineData(TeamId.Home)]
    [InlineData(TeamId.Away)]
    public void F03_CleanCatch_HoldsAtBothGoalLines(TeamId keeperTeam)
    {
        var (keeper, ball, execution) = KeeperCatch(keeperTeam);
        var tracker = new BallPossessionTracker();
        tracker.Update(new[] { keeper }, ball, execution.ContactEvents, Dt);

        Assert.Equal(keeper.Id, ball.HeldByPlayerId);
        Assert.Equal(keeperTeam, ball.LastTouchedByTeam);
        Assert.Equal(BallControlState.KeeperHeld, tracker.Current.State);
        Assert.Equal(keeperTeam, tracker.Current.PossessionTeam);
        Assert.Equal(keeper.Id, tracker.Current.ControllingPlayerId);
    }

    /// <summary>
    /// Audit F03: an opponent could tackle the keeper while it held the ball, sending it goalward.
    /// A held ball may only be released by its holder.
    /// </summary>
    [Fact]
    public void F03_HeldBall_CannotBeTackledByAnOpponent()
    {
        var (keeper, ball, execution) = KeeperCatch();
        var opponent = Player(12, TeamId.Away, TacticalRole.Striker, keeper.Position + new Vector3(0.45f, 0f, 0f));
        opponent.LastCommand = FootballerCommand.Idle with
        {
            RequestTackle = true,
            DesiredMoveDirectionXZ = new Vector2(-1f, 0f)
        };

        var players = new[] { keeper, opponent };
        for (int tick = 0; tick < 20; tick++)
        {
            keeper.LastCommand = FootballerCommand.Idle;
            execution.UpdateLocomotionAndContacts(players, ball, new SeededRandom(2), Dt);
        }

        Assert.Equal(keeper.Id, ball.HeldByPlayerId);
        Assert.Equal(keeper.Id, ball.LastTouchedByPlayerId);
    }

    /// <summary>
    /// Audit F03: the keeper must release the ball exactly once, after the hold delay, and never
    /// toward its own goal.
    /// </summary>
    [Fact]
    public void F03_HeldKeeper_ReleasesExactlyOnceAwayFromItsOwnGoal()
    {
        var pitch = new PitchDimensions();
        var (keeper, ball, execution) = KeeperCatch();
        var mate = Player(6, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-33f, 0f, -7f));
        var controller = new GoalkeeperController(pitch);
        var solver = new BallPhysicsSolver();

        int keeperKicks = 0;
        int releaseTick = 0;
        bool sawHolding = false;

        for (int tick = 1; tick <= 150; tick++)
        {
            var players = new[] { keeper, mate };
            keeper.LastCommand = controller.Decide(Observe(keeper, players, ball), Dt);
            if (controller.State == GoalkeeperState.HoldingBall)
                sawHolding = true;

            execution.UpdateLocomotionAndContacts(players, ball, new SeededRandom((ulong)tick), Dt);
            foreach (var contact in execution.ContactEvents)
            {
                if (contact.Kind != BallContactKind.Kick || contact.PlayerId != keeper.Id) continue;
                keeperKicks++;
                if (releaseTick == 0) releaseTick = tick;
            }

            solver.Step(ball, Dt);
        }

        Assert.True(sawHolding, "The keeper never entered the HoldingBall state");
        Assert.Equal(1, keeperKicks);
        Assert.Null(ball.HeldByPlayerId);
        Assert.True(releaseTick > 20, $"Keeper released before the hold delay (tick {releaseTick})");
        Assert.True(ball.Velocity.X > 0f || ball.Position.X > keeper.Position.X,
            $"Distribution went toward its own goal (balX={ball.Position.X:F1}, velX={ball.Velocity.X:F1})");
    }

    /// <summary>
    /// Audit F03: a friendly back-pass must be handled with the feet, never caught as a save.
    /// A6.6: the fixture now states that the ball came from a team-mate's deliberate kick, so what stops
    /// the catch is the law (Law 12) and not merely a ball too slow to reach the save branch.
    /// </summary>
    [Fact]
    public void F03_BackPass_IsNotCaughtAndIsDistributedWithTheFeet()
    {
        var pitch = new PitchDimensions();
        var keeper = Player(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-51.9f, 0f, 0f));
        keeper.LastCommand = FootballerCommand.Idle;
        var mate = Player(6, TeamId.Home, TacticalRole.DefensiveMidfielder, new Vector3(-35f, 0f, -6f));
        var ball = new BallState
        {
            Position = new Vector3(-51.4f, 0.11f, 0f),
            Velocity = new Vector3(-3f, 0f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 5,
            LastPlay = new BallLastPlay(BallContactKind.Kick, KickIntentType.GroundPass, 5, TeamId.Home)
        };

        new FootballerExecutionSystem(pitch).UpdateLocomotionAndContacts(
            new[] { keeper }, ball, new SeededRandom(1), Dt);

        Assert.Null(ball.HeldByPlayerId);
        Assert.DoesNotContain("Catch", keeper.LastExecutionDiagnostic);
        Assert.DoesNotContain("Save", keeper.LastExecutionDiagnostic);

        var controller = new GoalkeeperController(pitch);
        var command = controller.Decide(Observe(keeper, new[] { keeper, mate }, ball), Dt);

        Assert.NotEqual(KickIntentType.None, command.KickType);
        Assert.Equal(GoalkeeperState.Distribution, controller.State);
    }

    /// <summary>
    /// Audit F03: the keeper must not charge down its own team's loose ball (a back-pass or its own
    /// parry) — only an opponent's ball may be swept.
    /// </summary>
    [Fact]
    public void F03_Keeper_DoesNotRushItsOwnLooseBall()
    {
        var pitch = new PitchDimensions();
        var keeper = Player(1, TeamId.Home, TacticalRole.Goalkeeper, new Vector3(-51.9f, 0f, 0f));
        keeper.LastCommand = FootballerCommand.Idle;
        var ball = new BallState
        {
            Position = new Vector3(-47f, 0.11f, 0f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 5
        };

        var controller = new GoalkeeperController(pitch);
        controller.Decide(Observe(keeper, new[] { keeper }, ball), Dt);

        Assert.DoesNotContain("Rush", controller.GetDebugSummary());
    }

    /// <summary>
    /// Audit F03: a keeper removed from the pitch while holding must not leave the ball stuck in
    /// its hands forever.
    /// </summary>
    [Fact]
    public void F03_KeeperRemovedWhileHolding_ReleasesTheBall()
    {
        var (keeper, ball, execution) = KeeperCatch();
        keeper.IsSentOff = true;

        execution.UpdateLocomotionAndContacts(Array.Empty<FootballerState>(), ball, new SeededRandom(3), Dt);

        Assert.Null(ball.HeldByPlayerId);
        Assert.Equal(0f, ball.HeldReleaseDelaySeconds);
        Assert.Equal(0.11f, ball.Position.Y, 3);
    }

    // ---------------------------------------------------------------------
    // Batch 11 — F04 (persistent off-ball jobs, situational targets)
    // ---------------------------------------------------------------------

    /// <summary>Home (attacking +X) with a carrier at (0,10) and a back line; Away in a high block.</summary>
    private static (List<FootballerState> Players, BallState Ball) JobScenario()
    {
        var players = new List<FootballerState>();

        void AddPlayer(int id, TeamId team, TacticalRole role, float x, float z)
        {
            var player = Player(id, team, role, new Vector3(x, 0f, z), id);
            player.TacticalAnchor = new Vector3(x, 0f, z);
            players.Add(player);
        }

        AddPlayer(1, TeamId.Home, TacticalRole.Goalkeeper, -50f, 0f);
        AddPlayer(2, TeamId.Home, TacticalRole.FullBack, -8f, 18f);
        AddPlayer(3, TeamId.Home, TacticalRole.FullBack, -8f, -18f);
        AddPlayer(4, TeamId.Home, TacticalRole.CenterBack, -20f, 6f);
        AddPlayer(5, TeamId.Home, TacticalRole.CenterBack, -20f, -6f);
        AddPlayer(6, TeamId.Home, TacticalRole.DefensiveMidfielder, -6f, 2f);
        AddPlayer(7, TeamId.Home, TacticalRole.Winger, 10f, 26f);
        AddPlayer(8, TeamId.Home, TacticalRole.CentralMidfielder, 0f, 10f); // carrier
        AddPlayer(9, TeamId.Home, TacticalRole.Striker, 18f, 0f);
        AddPlayer(10, TeamId.Home, TacticalRole.CentralMidfielder, 6f, -12f);
        AddPlayer(11, TeamId.Home, TacticalRole.Winger, 10f, -26f);

        AddPlayer(12, TeamId.Away, TacticalRole.Goalkeeper, 50f, 0f);
        AddPlayer(13, TeamId.Away, TacticalRole.CenterBack, 16f, 6f);
        AddPlayer(14, TeamId.Away, TacticalRole.CenterBack, 20f, -6f);
        AddPlayer(15, TeamId.Away, TacticalRole.DefensiveMidfielder, 12f, 8f);
        AddPlayer(16, TeamId.Away, TacticalRole.FullBack, 26f, 20f);
        AddPlayer(17, TeamId.Away, TacticalRole.FullBack, 26f, -20f);
        AddPlayer(18, TeamId.Away, TacticalRole.CentralMidfielder, 14f, -4f);
        AddPlayer(19, TeamId.Away, TacticalRole.Winger, 30f, 18f);
        AddPlayer(20, TeamId.Away, TacticalRole.Winger, 30f, -18f);
        AddPlayer(21, TeamId.Away, TacticalRole.Striker, 34f, 0f);
        AddPlayer(22, TeamId.Away, TacticalRole.CentralMidfielder, 22f, 0f);

        var ball = new BallState
        {
            Position = new Vector3(0f, 0.11f, 10f),
            LastTouchedByTeam = TeamId.Home,
            LastTouchedByPlayerId = 8
        };
        return (players, ball);
    }

    private static BallPossessionSnapshot HomePossession() =>
        new(BallControlState.Controlled, TeamId.Home, 8, null);

    private static List<TeamJobAssignment> AssignedJobs(
        TeamJobCoordinator jobs, IReadOnlyList<FootballerState> players, TeamId team)
    {
        var result = new List<TeamJobAssignment>();
        foreach (var player in players)
        {
            if (player.Team != team || player.Role == TacticalRole.Goalkeeper) continue;
            TeamJobAssignment? job = jobs.Get(player.Id);
            if (job.HasValue) result.Add(job.Value);
        }
        return result;
    }

    /// <summary>
    /// Audit F04: in possession the team must assign coordinated jobs (outlet, third-player option,
    /// width, depth, overlap, cover), not one support command per player.
    /// </summary>
    [Fact]
    public void F04_InPossession_AssignsCoordinatedOffBallJobs()
    {
        var pitch = new PitchDimensions();
        var (players, ball) = JobScenario();
        var jobs = new TeamJobCoordinator(pitch);

        jobs.Update(players, ball, HomePossession(), TeamId.Home,
            homeResponderId: null, awayResponderId: 15, homeDirX: 1f, tick: 0,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack,
            TruthBelief(players, TeamId.Home), TruthBelief(players, TeamId.Away),
            new TeamFormation(TeamId.Home, pitch), new TeamFormation(TeamId.Away, pitch));

        List<TeamJobAssignment> homeJobs = AssignedJobs(jobs, players, TeamId.Home);
        Assert.True(jobs.Assignments.Count > 0,
            $"No assignments at all (players={players.Count}, count={jobs.Assignments.Count}, " +
            $"raw={string.Join(",", jobs.Assignments.Select(kv => $"{kv.Key}:{kv.Value.Job}"))})");

        foreach (TacticalJob expected in new[]
                 {
                     TacticalJob.NearOutlet, TacticalJob.ThirdPlayerOption, TacticalJob.FarSideWidth,
                     TacticalJob.DepthRun, TacticalJob.Overlap, TacticalJob.DefensiveCover
                 })
        {
            Assert.True(homeJobs.Any(j => j.Job == expected),
                $"{expected} missing; assigned: {string.Join(", ", homeJobs.Select(j => j.Job))}; " +
                $"raw={string.Join(",", jobs.Assignments.Select(kv => $"{kv.Key}:{kv.Value.Job}"))}");
            Assert.Equal(1, homeJobs.Count(j => j.Job == expected));
        }

        // Every outfield Home player has an assignment, and no job anchor is offside or off-pitch.
        foreach (var player in players.Where(p => p.Team == TeamId.Home && p.Role != TacticalRole.Goalkeeper))
            Assert.NotNull(jobs.Get(player.Id));

        float offsideLineProj = 34f; // second-last Away defender/forward in the scenario
        foreach (var job in homeJobs.Where(j => j.Job is TacticalJob.NearOutlet or TacticalJob.ThirdPlayerOption
                     or TacticalJob.FarSideWidth or TacticalJob.DepthRun or TacticalJob.Overlap))
        {
            Assert.True(job.Anchor.X * 1f <= offsideLineProj - 1f,
                $"{job.Job} target is offside at X={job.Anchor.X:F1}");
            Assert.InRange(job.Anchor.X, -pitch.HalfLength + 3f, pitch.HalfLength - 3f);
            Assert.InRange(job.Anchor.Z, -pitch.HalfWidth + 2f, pitch.HalfWidth - 2f);
        }

        TeamJobAssignment third = homeJobs.Single(j => j.Job == TacticalJob.ThirdPlayerOption);
        TeamJobAssignment width = homeJobs.Single(j => j.Job == TacticalJob.FarSideWidth);
        TeamJobAssignment depth = homeJobs.Single(j => j.Job == TacticalJob.DepthRun);
        TeamJobAssignment cover = homeJobs.Single(j => j.Job == TacticalJob.DefensiveCover);

        Assert.True(third.Anchor.Z < ball.Position.Z - 4f,
            "Third-player option did not switch to the opposite side of the carrier");
        Assert.True(MathF.Abs(width.Anchor.Z) > 15f, "Far-side width target is not wide");
        Assert.True(depth.Anchor.X > 8f, "Depth run is not ahead of the carrier");
        Assert.True(cover.Anchor.X < ball.Position.X, "Defensive cover is not goal-side of the ball");

        // The "small set of reachable options" the stationary carrier can actually use.
        var carrier = players.Single(p => p.Id == 8);
        Vector2 carrierXZ = new(carrier.Position.X, carrier.Position.Z);
        FootballerObservation carrierObs = Observe(carrier, players, ball, HomePossession());

        int openOptions = 0;
        foreach (var job in homeJobs)
        {
            Vector2 targetXZ = new(job.Anchor.X, job.Anchor.Z);
            float distance = Vector2.Distance(carrierXZ, targetXZ);
            if (distance is < 5f or > 35f) continue;
            if (TacticalUtilityAiController.EvaluateLaneClearance(carrierXZ, targetXZ, carrierObs.VisiblePlayers, TeamId.Home) < 0.5f)
                continue;
            openOptions++;
        }

        Assert.True(openOptions >= 3, $"Only {openOptions} open passing options were created");
    }

    /// <summary>
    /// Audit F04: a turnover must interrupt the jobs immediately and give the defending team a
    /// presser plus a covering defender goal-side of the ball, while the new carrier's team gets
    /// attacking options.
    /// </summary>
    [Fact]
    public void F04_Turnover_AssignsPresserAndCoverImmediately()
    {
        var pitch = new PitchDimensions();
        var (players, ball) = JobScenario();
        var jobs = new TeamJobCoordinator(pitch);

        jobs.Update(players, ball, HomePossession(), TeamId.Home, null, 15, 1f, 0,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack,
            TruthBelief(players, TeamId.Home), TruthBelief(players, TeamId.Away),
            new TeamFormation(TeamId.Home, pitch), new TeamFormation(TeamId.Away, pitch));

        // Away #15 wins the ball at (4,8); Home #6 is the elected presser.
        var awayCarrier = players.Single(p => p.Id == 15);
        awayCarrier.Position = new Vector3(4f, 0f, 8f);
        var turnoverBall = new BallState
        {
            Position = new Vector3(4f, 0.11f, 8f),
            LastTouchedByTeam = TeamId.Away,
            LastTouchedByPlayerId = 15
        };
        var possessionAway = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, 15, null);

        jobs.Update(players, turnoverBall, possessionAway, TeamId.Away, homeResponderId: 6, awayResponderId: null, 1f, 60,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack,
            TruthBelief(players, TeamId.Home), TruthBelief(players, TeamId.Away),
            new TeamFormation(TeamId.Home, pitch), new TeamFormation(TeamId.Away, pitch));

        Assert.True(jobs.Get(6)?.Job == TacticalJob.Presser,
            $"#6 job = {jobs.Get(6)?.Job}; Home jobs: {string.Join(", ", AssignedJobs(jobs, players, TeamId.Home).Select(j => j.Job))}");

        List<TeamJobAssignment> homeJobs = AssignedJobs(jobs, players, TeamId.Home);
        foreach (var job in homeJobs)
        {
            Assert.Contains(job.Job, new[]
            {
                TacticalJob.Presser, TacticalJob.CoverDefender, TacticalJob.Marker,
                TacticalJob.DefensiveLine, TacticalJob.Shape
            });
        }

        TeamJobAssignment cover = homeJobs.Single(j => j.Job == TacticalJob.CoverDefender);
        Assert.True(cover.Anchor.X < jobs.Get(6)!.Value.Anchor.X,
            $"Cover defender at X={cover.Anchor.X:F1} is not goal-side of the presser");

        List<TeamJobAssignment> awayJobs = AssignedJobs(jobs, players, TeamId.Away);
        Assert.Contains(awayJobs, j => j.Job is TacticalJob.NearOutlet or TacticalJob.ThirdPlayerOption
            or TacticalJob.FarSideWidth or TacticalJob.DepthRun or TacticalJob.Overlap or TacticalJob.DefensiveCover);
    }

    /// <summary>
    /// Audit F04: jobs are commitments. They must survive small ball movement inside the hold window
    /// and only be interrupted by a real possession change.
    /// </summary>
    [Fact]
    public void F04_JobsPersistAndOnlyPossessionInterruptsThem()
    {
        var pitch = new PitchDimensions();
        var (players, ball) = JobScenario();
        var jobs = new TeamJobCoordinator(pitch);

        jobs.Update(players, ball, HomePossession(), TeamId.Home, null, 15, 1f, 0,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack,
            TruthBelief(players, TeamId.Home), TruthBelief(players, TeamId.Away),
            new TeamFormation(TeamId.Home, pitch), new TeamFormation(TeamId.Away, pitch));

        var initialJobs = new Dictionary<int, TacticalJob>();
        foreach (var player in players.Where(p => p.Team == TeamId.Home && p.Role != TacticalRole.Goalkeeper))
            initialJobs[player.Id] = jobs.Get(player.Id)!.Value.Job;

        // The carrier drifts a few metres; jobs stay put for the hold window.
        ball.Position = new Vector3(4f, 0.11f, 12f);
        jobs.Update(players, ball, HomePossession(), TeamId.Home, null, 15, 1f, 10,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack,
            TruthBelief(players, TeamId.Home), TruthBelief(players, TeamId.Away),
            new TeamFormation(TeamId.Home, pitch), new TeamFormation(TeamId.Away, pitch));
        jobs.Update(players, ball, HomePossession(), TeamId.Home, null, 15, 1f, 20,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack,
            TruthBelief(players, TeamId.Home), TruthBelief(players, TeamId.Away),
            new TeamFormation(TeamId.Home, pitch), new TeamFormation(TeamId.Away, pitch));

        foreach (var (playerId, job) in initialJobs)
            Assert.Equal(job, jobs.Get(playerId)!.Value.Job);

        // A turnover is urgent: the attacking jobs are gone on the same update.
        var possessionAway = new BallPossessionSnapshot(BallControlState.Controlled, TeamId.Away, 15, null);
        jobs.Update(players, ball, possessionAway, TeamId.Away, 6, null, 1f, 24,
            TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack,
            TruthBelief(players, TeamId.Home), TruthBelief(players, TeamId.Away),
            new TeamFormation(TeamId.Home, pitch), new TeamFormation(TeamId.Away, pitch));

        var homeJobs = AssignedJobs(jobs, players, TeamId.Home);
        Assert.DoesNotContain(homeJobs, j => j.Job is TacticalJob.NearOutlet or TacticalJob.ThirdPlayerOption
            or TacticalJob.FarSideWidth or TacticalJob.DepthRun or TacticalJob.Overlap or TacticalJob.DefensiveCover);
    }

}
