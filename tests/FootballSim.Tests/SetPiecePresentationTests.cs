using System;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Presentation;
using FootballSim.Rules;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// SP6 verification for procedural set-piece poses in <see cref="PlayerDynamicsSolver"/>:
/// overhead throw-in hold &amp; release (zero leg swing), defensive wall stance &amp; strike hop,
/// set-piece run-up coil, and extended goal-celebration / conceding slump across Aftermath.
/// </summary>
public sealed class SetPiecePresentationTests
{
    private const float Tick = 1f / 60f;

    private static FootballerState MakeOutfielder(int id, TeamId team, Vector3 pos) => new()
    {
        Id = id,
        Team = team,
        ShirtNumber = id,
        Role = TacticalRole.CentralMidfielder,
        Attributes = new PlayerAttributes(),
        Tendencies = new PlayerTendencies(),
        Position = pos,
        PreviousPosition = pos,
        FacingXZ = team == TeamId.Home ? Vector2.UnitX : -Vector2.UnitX
    };

    [Fact]
    public void ThrowIn_OverheadHoldAndRelease_HasOverheadHandsAndZeroLegSwing()
    {
        FootballerState player = MakeOutfielder(7, TeamId.Home, new Vector3(10f, 0f, -34.6f));
        player.FacingXZ = new Vector2(0f, 1f);
        var solver = new PlayerDynamicsSolver(player.Id, isGoalkeeper: false, new PlayerDynamicsSettings());

        // Step while holding the ball overhead with charge building.
        for (int i = 0; i < 30; i++)
        {
            var holdInput = new PlayerDynamicsInput
            {
                Player = player,
                VisualPosition = player.Position,
                BallPosition = player.Position + new Vector3(0f, 1.95f, 0f),
                IsHumanControlled = true,
                ChargedPower01 = 0.85f,
                Phase = MatchPhase.ThrowIn,
                StoppageSubPhase = StoppageSubPhase.Ready,
                ActiveRestart = RestartKind.ThrowIn,
                IsSetPieceTaker = true,
                HoldsThrowInBall = true
            };
            solver.Step(in holdInput, Tick);
        }

        PlayerPose holdPose = solver.Pose;
        Assert.True(holdPose.LeftHandLocal.Y > RigDimensions.LeftHandRest.Y + 0.30f,
            $"Expected left hand overhead during throw-in hold, got Y={holdPose.LeftHandLocal.Y:F3}");
        Assert.True(holdPose.RightHandLocal.Y > RigDimensions.RightHandRest.Y + 0.30f,
            $"Expected right hand overhead during throw-in hold, got Y={holdPose.RightHandLocal.Y:F3}");
        Assert.True(holdPose.TorsoRotation.Z > 0.15f,
            $"Expected torso backward lean during charged throw-in hold, got Z={holdPose.TorsoRotation.Z:F3}");

        // Trigger ThrowIn release contact and step forward through follow-through.
        player.LastCommand = FootballerCommand.Idle with
        {
            KickType = KickIntentType.ThrowIn,
            KickAimDirectionXZ = new Vector3(0f, 0.35f, 1f),
            KickPower01 = 0.85f
        };
        solver.NotifyContact(new BallContactEvent(
            1, BallContactKind.Kick, player.Id, player.Team,
            player.Position + new Vector3(0f, 1.95f, 0f))
        {
            Intent = KickIntentType.ThrowIn
        });

        float maxFootDisplacement = 0f;
        float minTorsoPitch = float.MaxValue;
        float maxHandForward = float.MinValue;
        for (int i = 0; i < 20; i++)
        {
            var releaseInput = new PlayerDynamicsInput
            {
                Player = player,
                VisualPosition = player.Position,
                BallPosition = player.Position + new Vector3(0f, 1.8f, 3f),
                IsHumanControlled = true,
                ChargedPower01 = 0f,
                Phase = MatchPhase.FirstHalf,
                StoppageSubPhase = StoppageSubPhase.None,
                ActiveRestart = RestartKind.None,
                IsSetPieceTaker = false,
                HoldsThrowInBall = false
            };
            solver.Step(in releaseInput, Tick);
            PlayerPose pose = solver.Pose;
            maxFootDisplacement = MathF.Max(maxFootDisplacement,
                MathF.Max(
                    Vector3.Distance(pose.LeftFootLocal, RigDimensions.LeftFootRest),
                    Vector3.Distance(pose.RightFootLocal, RigDimensions.RightFootRest)));
            minTorsoPitch = MathF.Min(minTorsoPitch, pose.TorsoRotation.Z);
            maxHandForward = MathF.Max(maxHandForward, pose.RightHandLocal.X);
        }

        Assert.True(maxFootDisplacement < 0.02f,
            $"Throw-in release must have zero leg kick swing, got foot displacement={maxFootDisplacement:F3}m");
        Assert.True(minTorsoPitch < -0.10f,
            $"Expected forward torso snap on throw-in release, got minTorsoPitch={minTorsoPitch:F3}");
        Assert.True(maxHandForward > RigDimensions.RightHandRest.X + 0.18f,
            $"Expected forward arm follow-through on throw-in release, got maxHandForward={maxHandForward:F3}");
    }

    [Fact]
    public void DefensiveWall_HoldsBracedStanceAndHopsOnStrike()
    {
        FootballerState defender = MakeOutfielder(15, TeamId.Away, new Vector3(28f, 0f, 2f));
        var solver = new PlayerDynamicsSolver(defender.Id, isGoalkeeper: false, new PlayerDynamicsSettings());

        // Hold defensive wall stance.
        for (int i = 0; i < 30; i++)
        {
            var wallInput = new PlayerDynamicsInput
            {
                Player = defender,
                VisualPosition = defender.Position,
                BallPosition = new Vector3(19f, 0.11f, 2f),
                Phase = MatchPhase.FreeKick,
                StoppageSubPhase = StoppageSubPhase.Ready,
                ActiveRestart = RestartKind.FreeKick,
                IsInDefensiveWall = true
            };
            solver.Step(in wallInput, Tick);
        }

        PlayerPose stance = solver.Pose;
        Assert.True(stance.BodyOffset.Y < -0.015f,
            $"Expected crouched wall stance, got BodyOffset.Y={stance.BodyOffset.Y:F3}");
        Assert.True(stance.RightHandLocal.X > RigDimensions.RightHandRest.X + 0.10f,
            $"Expected hands braced forward in wall, got RightHandLocal.X={stance.RightHandLocal.X:F3}");
        Assert.True(stance.RightHandLocal.Z < RigDimensions.RightHandRest.Z - 0.05f,
            $"Expected hands tucked inward across torso in wall, got RightHandLocal.Z={stance.RightHandLocal.Z:F3}");

        // Free kick is struck -> wall flag clears and play enters None.
        float peakHopY = float.MinValue;
        for (int i = 0; i < 18; i++)
        {
            var struckInput = new PlayerDynamicsInput
            {
                Player = defender,
                VisualPosition = defender.Position,
                BallPosition = new Vector3(26f, 2.0f, 2f),
                Phase = MatchPhase.FirstHalf,
                StoppageSubPhase = StoppageSubPhase.None,
                ActiveRestart = RestartKind.None,
                IsInDefensiveWall = false
            };
            solver.Step(in struckInput, Tick);
            peakHopY = MathF.Max(peakHopY, solver.Pose.BodyOffset.Y);
        }

        Assert.True(peakHopY > 0.06f,
            $"Expected vertical hop when free kick is struck, got peakHopY={peakHopY:F3}");
    }

    [Fact]
    public void SetPieceRunUp_CoilsTorsoAndPullsKickingFootBeforeContact()
    {
        FootballerState taker = MakeOutfielder(9, TeamId.Home, new Vector3(38f, 0f, 0f));
        taker.LastCommand = FootballerCommand.Idle with
        {
            DesiredMoveDirectionXZ = Vector2.UnitX,
            KickType = KickIntentType.Shot,
            KickAimDirectionXZ = Vector3.UnitX,
            KickPower01 = 0.82f
        };
        var solver = new PlayerDynamicsSolver(taker.Id, isGoalkeeper: false, new PlayerDynamicsSettings());

        // Step during RunUp even while >2 m away from the penalty spot.
        for (int i = 0; i < 24; i++)
        {
            var runUpInput = new PlayerDynamicsInput
            {
                Player = taker,
                VisualPosition = taker.Position,
                BallPosition = new Vector3(41.5f, 0.11f, 0f),
                Phase = MatchPhase.PenaltyKick,
                StoppageSubPhase = StoppageSubPhase.RunUp,
                ActiveRestart = RestartKind.PenaltyKick,
                IsSetPieceTaker = true
            };
            solver.Step(in runUpInput, Tick);
        }

        PlayerPose pose = solver.Pose;
        Assert.True(MathF.Abs(pose.TorsoRotation.Y) > 0.18f,
            $"Expected distinct run-up torso coil, got TorsoRotation.Y={pose.TorsoRotation.Y:F3}");
        Assert.True(pose.RightFootLocal.X < RigDimensions.RightFootRest.X - 0.10f,
            $"Expected kicking foot pulled back during set-piece run-up, got RightFootLocal.X={pose.RightFootLocal.X:F3}");
    }

    [Fact]
    public void GoalAftermath_SustainsScorerCelebrationAndConcedingSlumpBeyondTwoSeconds()
    {
        FootballerState scorer = MakeOutfielder(9, TeamId.Home, new Vector3(45f, 0f, 3f));
        FootballerState conceder = MakeOutfielder(15, TeamId.Away, new Vector3(42f, 0f, -2f));
        var scorerSolver = new PlayerDynamicsSolver(scorer.Id, isGoalkeeper: false, new PlayerDynamicsSettings());
        var concederSolver = new PlayerDynamicsSolver(conceder.Id, isGoalkeeper: false, new PlayerDynamicsSettings());

        // Step 2.2 seconds into GoalScored Aftermath (well past the legacy 1.4 s timer).
        for (int i = 0; i < 132; i++)
        {
            var scorerInput = new PlayerDynamicsInput
            {
                Player = scorer,
                VisualPosition = scorer.Position,
                BallPosition = new Vector3(53f, 0.11f, 0f),
                Phase = MatchPhase.GoalScored,
                StoppageSubPhase = StoppageSubPhase.Aftermath,
                ScoringTeam = TeamId.Home,
                ScorerPlayerId = scorer.Id
            };
            var concederInput = new PlayerDynamicsInput
            {
                Player = conceder,
                VisualPosition = conceder.Position,
                BallPosition = new Vector3(53f, 0.11f, 0f),
                Phase = MatchPhase.GoalScored,
                StoppageSubPhase = StoppageSubPhase.Aftermath,
                ScoringTeam = TeamId.Home,
                ScorerPlayerId = scorer.Id
            };
            scorerSolver.Step(in scorerInput, Tick);
            concederSolver.Step(in concederInput, Tick);
        }

        Assert.True(scorerSolver.Pose.LeftHandLocal.Y > RigDimensions.LeftHandRest.Y + 0.22f,
            $"Expected scorer arms still raised at 2.2 s of Aftermath, got Y={scorerSolver.Pose.LeftHandLocal.Y:F3}");
        Assert.True(concederSolver.Pose.TorsoRotation.Z < -0.06f,
            $"Expected conceding outfielder slumped at 2.2 s of Aftermath, got TorsoRotation.Z={concederSolver.Pose.TorsoRotation.Z:F3}");
        Assert.True(concederSolver.Pose.HeadRotation.Z < -0.10f,
            $"Expected conceding outfielder head lowered at 2.2 s of Aftermath, got HeadRotation.Z={concederSolver.Pose.HeadRotation.Z:F3}");
    }
}
