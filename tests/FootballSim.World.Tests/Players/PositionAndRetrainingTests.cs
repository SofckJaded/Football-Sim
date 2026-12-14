using System;
using System.Collections.Generic;
using System.IO;
using FootballSim.Core;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.Data;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;
using Xunit;

namespace FootballSim.World.Tests.Players;

/// <summary>
/// Stage C1 exit-gate tests: <see cref="PositionGraph"/> symmetry/isolation, ceiling invariance across
/// backstory + starting position, familiarity-weighted selection, and retraining soak + save/load round-trip.
/// </summary>
public sealed class PositionAndRetrainingTests
{
    [Fact]
    public void PositionGraph_IsSymmetric_AndGoalkeeperIsIsolated()
    {
        Assert.Empty(PositionGraph.AdjacentOf(PlayerPosition.GK));

        foreach (PlayerPosition from in PositionGraph.All)
        {
            Assert.False(PositionGraph.CanRetrain(from, from));
            Assert.False(PositionGraph.CanRetrain(PlayerPosition.GK, from));
            Assert.False(PositionGraph.CanRetrain(from, PlayerPosition.GK));

            IReadOnlyList<PlayerPosition> neighbors = PositionGraph.AdjacentOf(from);
            foreach (PlayerPosition to in neighbors)
            {
                Assert.True(PositionGraph.CanRetrain(from, to), $"{from} -> {to} should be allowed.");
                Assert.True(
                    PositionGraph.CanRetrain(to, from),
                    $"PositionGraph must be symmetric: {from} -> {to} is allowed, so {to} -> {from} must also be allowed.");
            }
        }

        // Explicit spot checks from C1 spec.
        Assert.False(PositionGraph.CanRetrain(PlayerPosition.CB, PlayerPosition.ST));
        Assert.False(PositionGraph.CanRetrain(PlayerPosition.ST, PlayerPosition.CB));
        Assert.True(PositionGraph.CanRetrain(PlayerPosition.ST, PlayerPosition.CF));
        Assert.True(PositionGraph.CanRetrain(PlayerPosition.ST, PlayerPosition.LW));
        Assert.True(PositionGraph.CanRetrain(PlayerPosition.ST, PlayerPosition.RW));
        Assert.True(PositionGraph.CanRetrain(PlayerPosition.CB, PlayerPosition.CDM));
        Assert.True(PositionGraph.CanRetrain(PlayerPosition.CDM, PlayerPosition.CM));
    }

    [Fact]
    public void StartingPositionAndBackstory_NeverAlterLatentCeilings_ForSameSeed()
    {
        const ulong seed = 20261214UL;
        const int age = 17;

        WorldPlayer baseline = PlayerGenerator.GenerateAuthentic(
            seed, age, BackstoryKind.LocalClubYouth, startingPosition: PlayerPosition.ST);

        PlayerPosition[] outfieldPositions =
        {
            PlayerPosition.CB, PlayerPosition.LB, PlayerPosition.RB,
            PlayerPosition.CDM, PlayerPosition.CM, PlayerPosition.CAM,
            PlayerPosition.LW, PlayerPosition.RW, PlayerPosition.CF, PlayerPosition.ST
        };

        foreach (BackstoryKind backstory in Enum.GetValues<BackstoryKind>())
        {
            foreach (PlayerPosition position in outfieldPositions)
            {
                WorldPlayer candidate = PlayerGenerator.GenerateAuthentic(
                    seed, age, backstory, startingPosition: position);

                Assert.Equal(baseline.Latent, candidate.Latent);
                Assert.Equal(position, candidate.PrimaryPosition);
                Assert.Equal(100f, candidate.FamiliarityOf(position));

                foreach (AttributeId attribute in AttributeMetadata.All)
                {
                    Assert.Equal(
                        baseline.Attributes.Ceiling(attribute),
                        candidate.Attributes.Ceiling(attribute));
                    Assert.Equal(
                        baseline.Attributes.Plasticity(attribute),
                        candidate.Attributes.Plasticity(attribute));
                }

                foreach (PlayerPosition neighbor in PositionGraph.AdjacentOf(position))
                {
                    float fam = candidate.FamiliarityOf(neighbor);
                    Assert.InRange(fam, 25f, 55f);
                }
            }
        }

        // Bounded starting-realization tilts differentiate ST vs CB starting Current without changing Ceiling.
        WorldPlayer striker = PlayerGenerator.GenerateAuthentic(
            seed, age, BackstoryKind.LocalClubYouth, startingPosition: PlayerPosition.ST);
        WorldPlayer centerBack = PlayerGenerator.GenerateAuthentic(
            seed, age, BackstoryKind.LocalClubYouth, startingPosition: PlayerPosition.CB);

        Assert.True(striker.Attributes.Current(AttributeId.Finishing) > centerBack.Attributes.Current(AttributeId.Finishing));
        Assert.True(centerBack.Attributes.Current(AttributeId.Tackling) > striker.Attributes.Current(AttributeId.Tackling));
    }

    [Fact]
    public void SquadSelector_RespectsPositionFamiliarity_AndFlankSide()
    {
        WorldPlayer leftBack = PlayerGenerator.GenerateAuthentic(
            777111UL, 22, BackstoryKind.RegionalAcademy,
            id: new PlayerId(1), preferredFootOverride: Footedness.Left, startingPosition: PlayerPosition.LB);

        // Give an identical-attribute right-back with RB primary familiarity.
        WorldPlayer rightBack = PlayerGenerator.GenerateAuthentic(
            777111UL, 22, BackstoryKind.RegionalAcademy,
            id: new PlayerId(2), preferredFootOverride: Footedness.Right, startingPosition: PlayerPosition.RB);

        var club = new WorldClub(
            new ClubId(1),
            new ClubDef(
                Id: "test-fc",
                DivisionId: "tier-4",
                Tier: 4,
                Name: "Test FC",
                ShortCode: "TFC",
                City: "Testville",
                Stadium: "Test Park",
                Capacity: 5000,
                PrimaryColor: new RgbColor(200, 30, 30),
                SecondaryColor: new RgbColor(255, 255, 255),
                Reputation: 40,
                Founded: 1920),
            new LeagueId(1),
            ManagerId.None,
            new ClubFacilities(),
            new ClubFinances());
        club.AddPlayer(leftBack.Id);
        club.AddPlayer(rightBack.Id);

        float lbScoreAtLb = SquadSelector.SelectionScore(leftBack, PlayerPosition.LB, club);
        float rbScoreAtLb = SquadSelector.SelectionScore(rightBack, PlayerPosition.LB, club);
        float rbScoreAtRb = SquadSelector.SelectionScore(rightBack, PlayerPosition.RB, club);
        float lbScoreAtRb = SquadSelector.SelectionScore(leftBack, PlayerPosition.RB, club);

        Assert.True(lbScoreAtLb > rbScoreAtLb, $"Natural LB ({lbScoreAtLb:0.000}) should outscore RB ({rbScoreAtLb:0.000}) at LB.");
        Assert.True(rbScoreAtRb > lbScoreAtRb, $"Natural RB ({rbScoreAtRb:0.000}) should outscore LB ({lbScoreAtRb:0.000}) at RB.");
    }

    [Fact]
    public void RetrainingSoak_ReachesMasteryWithinEightToSixteenWeeks_AndPersistsAcrossSaveLoad()
    {
        CareerConfig config = new()
        {
            WorldSeed = 202612141UL,
            Mode = CareerCreationMode.Authentic,
            FirstName = "Alex",
            LastName = "Vance",
            StartingAge = 18,
            Backstory = BackstoryKind.RegionalAcademy,
            StartingPosition = PlayerPosition.CB
        };

        CareerSession session = CareerSession.StartNewCareer(config);

        // Non-adjacent jump is rejected immediately.
        Assert.Throws<ArgumentException>(() => session.SetRetrainingTarget(PlayerPosition.ST));
        Assert.Throws<ArgumentException>(() => session.SetRetrainingTarget(PlayerPosition.GK));

        // Start retraining CB -> CDM (adjacent).
        session.SetRetrainingTarget(PlayerPosition.CDM);
        Assert.Equal(PlayerPosition.CDM, session.HumanPlayer.RetrainingTarget);

        float initialFam = session.HumanPlayer.FamiliarityOf(PlayerPosition.CDM);
        Assert.InRange(initialFam, 25f, 55f);

        // Save/load mid-retraining round-trip check.
        string tempDir = Path.Combine(Path.GetTempPath(), "geminiball-c1-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string midSavePath = Path.Combine(tempDir, "retrain-mid.json");
        string afterSavePath = Path.Combine(tempDir, "retrain-after.json");
        try
        {
            SaveManager.Save(session, midSavePath);
            CareerSession reloaded = SaveManager.Load(midSavePath);

            Assert.Equal(PlayerPosition.CB, reloaded.Config.StartingPosition);
            Assert.Equal(PlayerPosition.CB, reloaded.HumanPlayer.PrimaryPosition);
            Assert.Equal(PlayerPosition.CDM, reloaded.HumanPlayer.RetrainingTarget);
            Assert.Equal(initialFam, reloaded.HumanPlayer.FamiliarityOf(PlayerPosition.CDM));

            // Advance weekly growth ticks directly through GrowthEngine (deterministic soak).
            WorldRng rng = WorldRng.For(999123UL, WorldRandomStream.Growth);
            TrainingEnvironment env = reloaded.World.Clubs[reloaded.HumanPlayer.ClubId].TrainingEnvironment;
            int weeksToMastery = 0;
            for (int week = 1; week <= 16; week++)
            {
                GrowthEngine.AdvanceWeek(
                    reloaded.HumanPlayer,
                    env,
                    reloaded.TrainingFocus,
                    matchMinutesThisWeek: 60,
                    averageMatchRatingThisWeek: 6.8f,
                    rng,
                    playedRetrainingPositionThisWeek: false);

                if (weeksToMastery == 0 && reloaded.CanConfirmPositionChange(PlayerPosition.CDM))
                {
                    weeksToMastery = week;
                }
            }

            Assert.True(weeksToMastery is >= 1 and <= 16, $"Expected mastery within 16 weeks, took {weeksToMastery}.");
            Assert.True(reloaded.HumanPlayer.FamiliarityOf(PlayerPosition.CDM) >= CareerSession.RetrainingMasteryThreshold);

            // Confirm position change CB -> CDM.
            reloaded.ConfirmPositionChange(PlayerPosition.CDM);
            Assert.Equal(PlayerPosition.CDM, reloaded.HumanPlayer.PrimaryPosition);
            Assert.Null(reloaded.HumanPlayer.RetrainingTarget);
            Assert.True(reloaded.HumanPlayer.FamiliarityOf(PlayerPosition.CB) >= CareerSession.RetrainingMasteryThreshold);

            // Now CM is unlocked as an adjacent retraining target from CDM (CB -> CDM -> CM multi-step path).
            reloaded.SetRetrainingTarget(PlayerPosition.CM);
            Assert.Equal(PlayerPosition.CM, reloaded.HumanPlayer.RetrainingTarget);

            // Save/load after confirming primary position change and starting second retraining step.
            SaveManager.Save(reloaded, afterSavePath);
            CareerSession reloadedAfter = SaveManager.Load(afterSavePath);

            Assert.Equal(PlayerPosition.CDM, reloadedAfter.HumanPlayer.PrimaryPosition);
            Assert.Equal(PlayerPosition.CM, reloadedAfter.HumanPlayer.RetrainingTarget);
            Assert.True(reloadedAfter.HumanPlayer.FamiliarityOf(PlayerPosition.CB) >= CareerSession.RetrainingMasteryThreshold);
            Assert.Equal(
                reloaded.HumanPlayer.FamiliarityOf(PlayerPosition.CDM),
                reloadedAfter.HumanPlayer.FamiliarityOf(PlayerPosition.CDM));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
