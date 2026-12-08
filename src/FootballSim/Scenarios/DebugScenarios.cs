using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;

namespace FootballSim.Scenarios;

/// <summary>
/// Interactive and headless debug scenarios built for inspecting specific AI mechanics in isolation.
/// Kept separate from <see cref="ScenarioLibrary.All"/> so the ten-fixture contract suite stays fixed.
/// </summary>
public static class DebugScenarios
{
    public const string OneTwoTightSpaceKey = "one-two-tight-space";

    public const int OneTwoCarrierId = 107;
    public const int OneTwoPartnerId = 108;
    public const int OneTwoStaticDefenderId = 206;

    /// <summary>One named tight-space layout variation for the 2v1 one-two / into-space drill.</summary>
    public sealed record VariantInfo(int Index, string Code, string Description);

    /// <summary>Tight-space 2v1 geometries where both teammates start level on X with a static opponent ahead-inside.</summary>
    public static readonly IReadOnlyList<VariantInfo> OneTwoVariants = new VariantInfo[]
    {
        new(0, "space-sprint", "Same-line 2v1: bottom (#7) passes immediately to static top (#8) and sprints forward (+X); top plays the AI's space pass."),
        new(1, "one-two-contract", "Same-line 2v1 with active OneTwo contract published on Pass 1 to test OneTwo ToRun return calculation."),
        new(2, "space-tight-opp", "Tighter corridor: static opponent closer to the diagonal return channel (-5.2, 16.6) while bottom sprints forward."),
        new(3, "space-jogging", "Same-line 2v1 with bottom player jogging forward (no sprint) after Pass 1 to stress pass weight / overrun.")
    };

    /// <summary>Metadata entry so CLI and UI menus share the same scenario keys and descriptions.</summary>
    public sealed record Definition(
        string Key,
        string Intent,
        int VariantCount,
        Func<int, MatchScenario> Build,
        Func<int, MatchSimulationEngine> CreateEngine);

    public static readonly IReadOnlyList<Definition> All = new Definition[]
    {
        new(
            OneTwoTightSpaceKey,
            "2v1 tight-space one-two & into-space debug drill (bottom passes & runs, top static plays AI space pass, 1 static opponent).",
            OneTwoVariants.Count,
            OneTwoTightSpace,
            CreateOneTwoEngine)
    };

    /// <summary>Looks up a debug scenario definition by key (case-insensitive).</summary>
    public static Definition? Find(string key)
    {
        for (int i = 0; i < All.Count; i++)
        {
            if (All[i].Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                return All[i];
        }
        return null;
    }

    /// <summary>Returns the clamped variant metadata for <see cref="OneTwoTightSpace"/>.</summary>
    public static VariantInfo GetOneTwoVariantInfo(int variant)
    {
        int count = OneTwoVariants.Count;
        int normalized = ((variant % count) + count) % count;
        return OneTwoVariants[normalized];
    }

    /// <summary>
    /// Creates a ready-to-step <see cref="MatchSimulationEngine"/> for <see cref="OneTwoTightSpace"/> with
    /// the scripted-initiator + static-wall-AI-passer drill controllers installed.
    /// </summary>
    public static MatchSimulationEngine CreateOneTwoEngine(int variant = 0)
    {
        VariantInfo info = GetOneTwoVariantInfo(variant);
        MatchScenario scenario = OneTwoTightSpace(info.Index);
        var engine = new MatchSimulationEngine(scenario);

        bool sprintRun = info.Index != 3;
        bool publishOneTwo = info.Index == 1;
        // Straight along the bottom runner's forward lane (Z = 19.4, X = +2.5) so the return stays on his
        // running line and clears #6 cleanly instead of pulling him inward toward the defender.
        Vector2 returnXZ = new(2.5f, 19.4f);

        engine.OverrideController(
            OneTwoCarrierId,
            new OneTwoInitiatorDrillController(
                partnerId: OneTwoPartnerId,
                pitch: engine.Pitch,
                communication: engine.Communication,
                ai: engine.Config.Ai,
                runDirectionXZ: new Vector2(1f, 0f),
                sprintRun: sprintRun,
                publishOneTwoContract: publishOneTwo,
                oneTwoReturnXZ: returnXZ));

        engine.OverrideController(
            OneTwoPartnerId,
            new OneTwoWallPasserDrillController(
                runnerId: OneTwoCarrierId,
                pitch: engine.Pitch,
                communication: engine.Communication,
                ai: engine.Config.Ai));

        return engine;
    }

    /// <summary>
    /// 3-player tight-space one-two / into-space scenario:
    /// both Home teammates start on the same X line — the ball carrier (<see cref="OneTwoCarrierId"/>)
    /// below and the static wall passer (<see cref="OneTwoPartnerId"/>) directly above — with one static
    /// Away opponent (<see cref="OneTwoStaticDefenderId"/>) positioned ahead-inside between them.
    /// </summary>
    public static MatchScenario OneTwoTightSpace(int variant = 0)
    {
        VariantInfo info = GetOneTwoVariantInfo(variant);

        Vector3 carrierPos;
        Vector2 carrierFacing = new(0f, -1f); // Facing up toward static top teammate for immediate pass 1

        Vector3 partnerPos;
        Vector2 partnerFacing = new(0f, 1f); // Facing down toward bottom passer to trap cleanly

        Vector3 oppPos;
        Vector2 oppFacing = Vector2.Normalize(new Vector2(-0.85f, 0.52f));

        switch (info.Index)
        {
            case 2:
                // Tighter corridor: opponent slightly closer to the diagonal return line.
                carrierPos = new Vector3(-8.0f, 0f, 18.8f);
                partnerPos = new Vector3(-8.0f, 0f, 14.0f);
                oppPos = new Vector3(-5.2f, 0f, 16.6f);
                break;

            default:
                // Variants 0, 1, 3:
                // Both Home teammates on X = -8.0:
                //   Bottom (#7 RW) at (-8.0, 19.4) with the ball
                //   Top (#8 RCM) at (-8.0, 14.0) directly above on the same line (5.4 m gap)
                //   Static Away opponent (#6 RDM) ahead-inside at (-5.0, 17.2)
                carrierPos = new Vector3(-8.0f, 0f, 19.4f);
                partnerPos = new Vector3(-8.0f, 0f, 14.0f);
                oppPos = new Vector3(-5.0f, 0f, 17.2f);
                break;
        }

        // Place ball slightly toward the top teammate so Pass 1 fires immediately without a 90° turn delay.
        Vector3 ballPos = new(carrierPos.X, 0.11f, carrierPos.Z - 0.50f);

        var scenario = new MatchScenario
        {
            Name = $"one-two debug ({info.Code})",
            Seed = 20261206UL + (ulong)info.Index * 101UL,
            Ai = new AiRuntimeConfig { EnableCombinations = true },
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack,
            HalfDurationSeconds = 3600f,
            BallPosition = ballPos,
            BallSetup = ScenarioBallSetup.Controlled,
            BallOwnerPlayerId = OneTwoCarrierId,
            BallLastTouchedByTeam = TeamId.Home
        };

        scenario.Add(new ScenarioPlayer
        {
            Id = OneTwoCarrierId,
            Team = TeamId.Home,
            Role = TacticalRole.Winger,
            ShirtNumber = 7,
            Position = carrierPos,
            Velocity = Vector3.Zero,
            FacingXZ = carrierFacing
        });

        scenario.Add(new ScenarioPlayer
        {
            Id = OneTwoPartnerId,
            Team = TeamId.Home,
            Role = TacticalRole.CentralMidfielder,
            ShirtNumber = 8,
            Position = partnerPos,
            Velocity = Vector3.Zero,
            FacingXZ = partnerFacing
        });

        scenario.Add(new ScenarioPlayer
        {
            Id = OneTwoStaticDefenderId,
            Team = TeamId.Away,
            Role = TacticalRole.DefensiveMidfielder,
            ShirtNumber = 6,
            Position = oppPos,
            Velocity = Vector3.Zero,
            FacingXZ = oppFacing,
            Controller = new FixedCommandController(
                ScenarioCommands.Hold(oppFacing),
                "static opponent")
        });

        return scenario;
    }
}
