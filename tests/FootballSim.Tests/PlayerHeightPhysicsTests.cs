using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using FootballSim.Tactics;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Stage V4 verification suite: player height validation, height-scaled contact ceilings (torso, header,
/// keeper handling, throw-in release), aerial contest arbitration, scouting quantization, and set-piece
/// aerial box priority.
/// </summary>
public sealed class PlayerHeightPhysicsTests
{
    [Fact]
    public void DefaultHeight_PreservesExactContactBaselines()
    {
        var defaults = new PlayerAttributes();
        Assert.Equal(FootballerState.PlayerHeight, defaults.HeightMeters);
        Assert.Equal(BallContactRules.TorsoContactHeight, BallContactRules.TorsoContactHeightFor(defaults.HeightMeters));
        Assert.Equal(BallContactRules.HeaderContactHeight, BallContactRules.HeaderContactHeightFor(defaults.HeightMeters));
        Assert.Equal(BallContactRules.KeeperContactHeight, BallContactRules.KeeperContactHeightFor(defaults.HeightMeters));
        Assert.Equal(
            BallContactRules.TorsoContactHeight,
            BallContactRules.MaxContactHeight(keeperHandling: false, jumpingOrHeading: false, defaults.HeightMeters));
        Assert.Equal(
            BallContactRules.HeaderContactHeight,
            BallContactRules.MaxContactHeight(keeperHandling: false, jumpingOrHeading: true, defaults.HeightMeters));
        Assert.Equal(
            BallContactRules.KeeperContactHeight,
            BallContactRules.MaxContactHeight(keeperHandling: true, jumpingOrHeading: false, defaults.HeightMeters));
        Assert.Equal(ThrowInLaunchModel.ReleaseHeight, ThrowInLaunchModel.ReleaseHeightFor(defaults.HeightMeters));
    }

    [Theory]
    [InlineData(1.59f)]
    [InlineData(2.11f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    public void HeightValidation_RejectsOutOfRangeValues(float invalidHeight)
    {
        var attrs = new PlayerAttributes { HeightMeters = invalidHeight };
        Assert.Throws<ArgumentOutOfRangeException>(() => SimulationConfigValidation.ValidatePlayerAttributes(attrs));
    }

    [Fact]
    public void TallJumper_ReachesAirborneBallAt238cm_ThatShortPlayerCannot()
    {
        const float ballHeight = 2.38f;

        float tallMax = BallContactRules.MaxContactHeight(keeperHandling: false, jumpingOrHeading: true, 1.98f);
        float shortMax = BallContactRules.MaxContactHeight(keeperHandling: false, jumpingOrHeading: true, 1.70f);

        Assert.True(BallContactRules.IsHeightReachable(ballHeight, 0f, tallMax));
        Assert.False(BallContactRules.IsHeightReachable(ballHeight, 0f, shortMax));

        // Live execution arbitration: place both jumpers under the 2.38 m ball requesting a header.
        var pitch = new PitchDimensions();
        var exec = new FootballerExecutionSystem(pitch);
        var rng = new SeededRandom(12345UL);

        var shortPlayer = new FootballerState
        {
            Id = 1,
            Team = TeamId.Home,
            ShirtNumber = 7,
            Role = TacticalRole.Winger,
            Attributes = new PlayerAttributes { HeightMeters = 1.70f, Strength01 = 0.80f },
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Winger),
            Position = new Vector3(0f, 0f, -0.35f),
            FacingXZ = new Vector2(0f, 1f),
            IsJumping = true
        };
        var tallPlayer = new FootballerState
        {
            Id = 2,
            Team = TeamId.Away,
            ShirtNumber = 4,
            Role = TacticalRole.CenterBack,
            Attributes = new PlayerAttributes { HeightMeters = 1.98f, Strength01 = 0.80f },
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack),
            Position = new Vector3(0f, 0f, 0.35f),
            FacingXZ = new Vector2(0f, -1f),
            IsJumping = true
        };

        shortPlayer.LastCommand = new FootballerCommand(
            DesiredMoveDirectionXZ: Vector2.Zero,
            DesiredFacingDirectionXZ: new Vector2(0f, 1f),
            Sprint: false,
            ShieldBall: false,
            RequestTackle: false,
            RequestJumpHeader: true,
            RequestKeeperDive: false,
            KeeperDiveDirection: Vector3.Zero,
            KickType: KickIntentType.Header,
            KickAimDirectionXZ: new Vector3(1f, 0f, 0f),
            KickPower01: 0.7f,
            RequestedCurveSpin: 0f);
        tallPlayer.LastCommand = new FootballerCommand(
            DesiredMoveDirectionXZ: Vector2.Zero,
            DesiredFacingDirectionXZ: new Vector2(0f, -1f),
            Sprint: false,
            ShieldBall: false,
            RequestTackle: false,
            RequestJumpHeader: true,
            RequestKeeperDive: false,
            KeeperDiveDirection: Vector3.Zero,
            KickType: KickIntentType.Header,
            KickAimDirectionXZ: new Vector3(-1f, 0f, 0f),
            KickPower01: 0.7f,
            RequestedCurveSpin: 0f);

        var ball = new BallState
        {
            Position = new Vector3(0f, ballHeight, 0f),
            PreviousPosition = new Vector3(0f, ballHeight, 0f),
            Velocity = new Vector3(0f, -0.5f, 0f)
        };

        exec.UpdateLocomotionAndContacts(
            new[] { shortPlayer, tallPlayer },
            ball,
            rng,
            SimConstants.FixedDeltaTime,
            homeAttackDirX: 1f);

        Assert.Equal(tallPlayer.Id, ball.LastTouchedByPlayerId);
    }

    [Fact]
    public void KeeperHandlingHeight_ScalesWithHeight()
    {
        float tallKeeper = BallContactRules.KeeperContactHeightFor(1.98f);
        float shortKeeper = BallContactRules.KeeperContactHeightFor(1.75f);

        Assert.True(tallKeeper > shortKeeper + 0.20f);
        Assert.True(BallContactRules.IsHeightReachable(2.50f, 0f, tallKeeper));
        Assert.False(BallContactRules.IsHeightReachable(2.50f, 0f, shortKeeper));
    }

    [Fact]
    public void SetPieceAerialPriority_AssignsTallTeammateAheadOfShortEqualStrengthTeammate()
    {
        var pitch = new PitchDimensions();
        var players = new List<FootballerState>(22);
        int id = 1;
        for (int teamIdx = 0; teamIdx < 2; teamIdx++)
        {
            TeamId team = teamIdx == 0 ? TeamId.Home : TeamId.Away;
            float side = team == TeamId.Home ? -1f : 1f;
            for (int shirt = 1; shirt <= 11; shirt++)
            {
                var (role, normX, normZ) = TeamTacticalCoordinator.GetFormationRoleAndSlot(shirt, 11);
                float height = 1.82f;
                // Two center-backs on Home with identical strength/balance, differing only in height:
                // shirt 4 is short (1.72 m), shirt 5 is tall (1.96 m).
                if (team == TeamId.Home && shirt == 4)
                {
                    role = TacticalRole.CenterBack;
                    height = 1.72f;
                }
                else if (team == TeamId.Home && shirt == 5)
                {
                    role = TacticalRole.CenterBack;
                    height = 1.96f;
                }

                players.Add(new FootballerState
                {
                    Id = id++,
                    Team = team,
                    ShirtNumber = shirt,
                    Role = role,
                    Attributes = new PlayerAttributes
                    {
                        Strength01 = 0.80f,
                        Balance01 = 0.80f,
                        HeightMeters = height
                    },
                    Tendencies = PlayerTendencyProfile.ForRole(role),
                    Position = new Vector3(side * (10f + (1f - normX) * 18f), 0f, normZ * (pitch.HalfWidth * 0.7f)),
                    FacingXZ = new Vector2(-side, 0f)
                });
            }
        }

        var coordinator = new TeamJobCoordinator(pitch);
        var anchors = new Dictionary<int, Vector3>(22);
        Vector3 cornerSpot = new(pitch.HalfLength - 0.35f, 0.11f, pitch.HalfWidth - 0.35f);
        Vector3 takerSpot = new(pitch.HalfLength + 0.35f, 0f, pitch.HalfWidth + 0.35f);

        // Winger (shirt 7, id 7) takes the corner; CBs #4 (1.72 m) and #5 (1.96 m) compete for the #1 near-post slot.
        coordinator.AssignSetPieceShape(
            players,
            RestartKind.CornerKick,
            TeamId.Home,
            cornerSpot,
            designatedTakerId: 7,
            takerSetupSpot: takerSpot,
            homeAttackDirX: 1f,
            TeamTacticalProfile.PossessionControl,
            TeamTacticalProfile.DirectCounterattack,
            tick: 10,
            anchors);

        Vector3 expectedNearPost = new(pitch.HalfLength - 6.5f, 0f, 5.2f);
        Assert.Equal(TacticalJob.SetPieceBoxAttack, coordinator.Get(5)?.Job);
        Assert.True(
            Vector3.Distance(anchors[5], expectedNearPost) < 0.05f,
            $"Expected tall CB #5 at near-post slot {expectedNearPost}, got {anchors[5]}");
        Assert.True(
            Vector3.Distance(anchors[4], expectedNearPost) > 1.0f,
            $"Expected short CB #4 not to take the #1 near-post slot, got {anchors[4]}");
    }

    [Fact]
    public void ScoutingReport_QuantisesHeightAndPreservesDefaultParity()
    {
        var defaultPlayer = new FootballerState
        {
            Id = 1,
            Team = TeamId.Home,
            ShirtNumber = 9,
            Role = TacticalRole.Striker,
            Attributes = new PlayerAttributes(),
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Striker)
        };
        var tallPlayer = new FootballerState
        {
            Id = 2,
            Team = TeamId.Away,
            ShirtNumber = 4,
            Role = TacticalRole.CenterBack,
            Attributes = new PlayerAttributes { HeightMeters = 1.97f },
            Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack)
        };

        ScoutingReport report = ScoutingReport.FromSquad(new[] { defaultPlayer, tallPlayer });
        Assert.Equal(FootballerState.PlayerHeight, report.Get(1).HeightMeters);
        Assert.InRange(report.Get(2).HeightMeters, 1.95f, 1.99f);
    }

    [Fact]
    public void ContestedHeaderWithinSharedReach_FavorsTallerPlayer()
    {
        // Both jumpers (1.70 m max 2.15 m, 1.98 m max 2.43 m) can physically reach a 2.05 m ball,
        // and stand symmetrically with identical strength/first-touch/balance.
        const float ballHeight = 2.05f;
        var pitch = new PitchDimensions();
        int tallWins = 0;

        for (int trial = 0; trial < 20; trial++)
        {
            var exec = new FootballerExecutionSystem(pitch);
            var rng = new SeededRandom(5000UL + (ulong)trial);

            var shortPlayer = new FootballerState
            {
                Id = 1,
                Team = TeamId.Home,
                ShirtNumber = 7,
                Role = TacticalRole.Winger,
                Attributes = new PlayerAttributes { HeightMeters = 1.70f, Strength01 = 0.80f, FirstTouch01 = 0.80f, Balance01 = 0.80f },
                Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.Winger),
                Position = new Vector3(0f, 0f, -0.35f),
                FacingXZ = new Vector2(0f, 1f),
                IsJumping = true
            };
            var tallPlayer = new FootballerState
            {
                Id = 2,
                Team = TeamId.Away,
                ShirtNumber = 4,
                Role = TacticalRole.CenterBack,
                Attributes = new PlayerAttributes { HeightMeters = 1.98f, Strength01 = 0.80f, FirstTouch01 = 0.80f, Balance01 = 0.80f },
                Tendencies = PlayerTendencyProfile.ForRole(TacticalRole.CenterBack),
                Position = new Vector3(0f, 0f, 0.35f),
                FacingXZ = new Vector2(0f, -1f),
                IsJumping = true
            };

            shortPlayer.LastCommand = FootballerCommand.Idle with
            {
                DesiredFacingDirectionXZ = new Vector2(0f, 1f),
                RequestJumpHeader = true,
                KickType = KickIntentType.Header,
                KickAimDirectionXZ = new Vector3(1f, 0f, 0f),
                KickPower01 = 0.7f
            };
            tallPlayer.LastCommand = FootballerCommand.Idle with
            {
                DesiredFacingDirectionXZ = new Vector2(0f, -1f),
                RequestJumpHeader = true,
                KickType = KickIntentType.Header,
                KickAimDirectionXZ = new Vector3(-1f, 0f, 0f),
                KickPower01 = 0.7f
            };

            var ball = new BallState
            {
                Position = new Vector3(0f, ballHeight, 0f),
                PreviousPosition = new Vector3(0f, ballHeight, 0f),
                Velocity = new Vector3(0f, -0.5f, 0f)
            };

            exec.UpdateLocomotionAndContacts(new[] { shortPlayer, tallPlayer }, ball, rng, SimConstants.FixedDeltaTime, homeAttackDirX: 1f);
            if (ball.LastTouchedByPlayerId == tallPlayer.Id) tallWins++;
        }

        Assert.Equal(20, tallWins);
    }

    [Fact]
    public void GoalkeeperController_HeightGating_UsesActualKeeperHeight()
    {
        var pitch = new PitchDimensions();

        // 1. Friendly back-pass at Y = 1.50 m inside the box (hands barred -> falls through EvaluateClaim to
        //    the ballWithinHandlingReach gate using TorsoContactHeightFor(heightMeters)):
        //    - 1.70 m keeper: TorsoContactHeightFor(1.70) ≈ 1.35 m -> must NOT enter Distribution.
        //    - 1.98 m keeper: TorsoContactHeightFor(1.98) ≈ 1.58 m -> enters Distribution.
        GoalkeeperState RunBackPassGate(float heightMeters)
        {
            var attrs = new PlayerAttributes { HeightMeters = heightMeters };
            var controller = new GoalkeeperController(pitch);
            var obs = new FootballerObservation
            {
                SelfId = 1,
                SelfTeam = TeamId.Home,
                SelfRole = TacticalRole.Goalkeeper,
                SelfPosition = new Vector3(-48f, 0f, 0f),
                SelfVelocity = Vector3.Zero,
                SelfFacingXZ = new Vector2(1f, 0f),
                Stamina01 = 1f,
                AvailableToKick = true,
                ControlQuality01 = 0f,
                IsSetPieceTaker = false,
                PerceivedBallPosition = new Vector3(-47.6f, 1.50f, 0f),
                PerceivedBallVelocity = new Vector3(0f, 0.1f, 0f),
                PossessingTeam = TeamId.Home,
                BallLastTouchedByTeam = TeamId.Home,
                BallLastTouchedByPlayerId = 4,
                BallLastPlay = new BallLastPlay(BallContactKind.Kick, KickIntentType.GroundPass, 4, TeamId.Home),
                BallControlState = BallControlState.Loose,
                BallControllingPlayerId = null,
                BallHoldRemainingSeconds = 0f,
                TacticalAnchorPosition = new Vector3(-48f, 0f, 0f),
                TacticalJob = TacticalJob.Shape,
                AttackingDirectionX = 1f,
                MatchTimeSeconds = 30f,
                CurrentMatchPhase = MatchPhase.FirstHalf,
                Tick = 900,
                VisiblePlayers = Array.Empty<PerceivedEntity>(),
                TeamProfile = TeamTacticalProfile.PossessionControl,
                SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.Goalkeeper),
                SelfAttributes = attrs
            };
            controller.Decide(in obs, SimConstants.FixedDeltaTime);
            return controller.State;
        }

        Assert.NotEqual(GoalkeeperState.Distribution, RunBackPassGate(1.70f));
        Assert.Equal(GoalkeeperState.Distribution, RunBackPassGate(1.98f));

        // 2. High ball at Y = 2.46 m near the edge of the penalty area (X = -36.0) moving outward at 8 m/s
        //    with slight upward loft (Y ≈ 2.50 m at first sample t = 0.067 s inside box, exits box by t = 0.133 s
        //    before dropping below 2.32 m):
        //    - 1.72 m keeper: KeeperContactHeightFor(1.72) = 2.32 m -> cannot legally claim inside box.
        //    - 1.98 m keeper: KeeperContactHeightFor(1.98) = 2.58 m -> claims at t = 0.067 s inside box.
        GoalkeeperState RunHighClaimGate(float heightMeters)
        {
            var attrs = new PlayerAttributes { HeightMeters = heightMeters };
            var controller = new GoalkeeperController(pitch);
            var obs = new FootballerObservation
            {
                SelfId = 1,
                SelfTeam = TeamId.Home,
                SelfRole = TacticalRole.Goalkeeper,
                SelfPosition = new Vector3(-37.0f, 0f, 0f),
                SelfVelocity = Vector3.Zero,
                SelfFacingXZ = new Vector2(1f, 0f),
                Stamina01 = 1f,
                AvailableToKick = true,
                ControlQuality01 = 0f,
                IsSetPieceTaker = false,
                PerceivedBallPosition = new Vector3(-37.0f, 2.46f, 0f),
                PerceivedBallVelocity = new Vector3(8.0f, 1.0f, 0f),
                PossessingTeam = TeamId.Away,
                BallLastTouchedByTeam = TeamId.Away,
                BallLastTouchedByPlayerId = 15,
                BallLastPlay = new BallLastPlay(BallContactKind.Kick, KickIntentType.Cross, 15, TeamId.Away),
                BallControlState = BallControlState.Loose,
                BallControllingPlayerId = null,
                BallHoldRemainingSeconds = 0f,
                TacticalAnchorPosition = new Vector3(-48f, 0f, 0f),
                TacticalJob = TacticalJob.Shape,
                AttackingDirectionX = 1f,
                MatchTimeSeconds = 30f,
                CurrentMatchPhase = MatchPhase.FirstHalf,
                Tick = 900,
                VisiblePlayers = Array.Empty<PerceivedEntity>(),
                TeamProfile = TeamTacticalProfile.PossessionControl,
                SelfTendencies = PlayerTendencyProfile.ForRole(TacticalRole.Goalkeeper),
                SelfAttributes = attrs
            };
            controller.Decide(in obs, SimConstants.FixedDeltaTime);
            return controller.State;
        }

        Assert.NotEqual(GoalkeeperState.Claiming, RunHighClaimGate(1.72f));
        Assert.Equal(GoalkeeperState.Claiming, RunHighClaimGate(1.98f));
    }

    [Fact]
    public void ThrowInRangeModel_ScalesWithThrowerHeight()
    {
        float shortRange = ThrowInLaunchModel.EstimateRangeMeters(0.55f, 0.75f, 1.68f);
        float baseRange = ThrowInLaunchModel.EstimateRangeMeters(0.55f, 0.75f, FootballerState.PlayerHeight);
        float tallRange = ThrowInLaunchModel.EstimateRangeMeters(0.55f, 0.75f, 2.02f);

        Assert.Equal(ThrowInLaunchModel.EstimateRangeMeters(0.55f, 0.75f), baseRange);
        Assert.True(tallRange > baseRange && baseRange > shortRange);

        float shortPower = ThrowInLaunchModel.SolvePowerForDistance(14f, 0.75f, 1.68f);
        float tallPower = ThrowInLaunchModel.SolvePowerForDistance(14f, 0.75f, 2.02f);
        Assert.True(tallPower < shortPower);
    }
}
