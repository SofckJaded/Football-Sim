using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FootballSim.Core;
using FootballSim.World.Bridge;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.World;
using Xunit;

namespace FootballSim.World.Tests.Players;

/// <summary>
/// Stage V4 world verification suite: position-shaped height generation, physical trade-offs respecting
/// hidden ceilings, match-bridge mapping, save round-trip, and pre-V4 legacy save migration.
/// </summary>
public sealed class PlayerHeightWorldTests
{
    [Fact]
    public void PlayerGenerator_PositionDistributions_GksAndCbsSignificantlyTallerThanWingers()
    {
        const int sampleCount = 200;
        double gkSum = 0;
        double cbSum = 0;
        double stSum = 0;
        double wingSum = 0;
        double fbSum = 0;

        for (int i = 0; i < sampleCount; i++)
        {
            ulong seed = 900_000UL + (ulong)i * 37UL;
            WorldPlayer gk = PlayerGenerator.GenerateNpcForTier(seed, tier: 2, age: 24, TacticalRole.Goalkeeper);
            WorldPlayer cb = PlayerGenerator.GenerateNpcForTier(seed + 1, tier: 2, age: 24, TacticalRole.CenterBack);
            WorldPlayer st = PlayerGenerator.GenerateNpcForTier(seed + 2, tier: 2, age: 24, TacticalRole.Striker);
            WorldPlayer wing = PlayerGenerator.GenerateNpcForTier(seed + 3, tier: 2, age: 24, TacticalRole.Winger);
            WorldPlayer fb = PlayerGenerator.GenerateNpcForTier(seed + 4, tier: 2, age: 24, TacticalRole.FullBack);

            Assert.InRange(gk.HeightCm, WorldPlayer.MinimumHeightCm, WorldPlayer.MaximumHeightCm);
            Assert.InRange(cb.HeightCm, WorldPlayer.MinimumHeightCm, WorldPlayer.MaximumHeightCm);
            Assert.InRange(st.HeightCm, WorldPlayer.MinimumHeightCm, WorldPlayer.MaximumHeightCm);
            Assert.InRange(wing.HeightCm, WorldPlayer.MinimumHeightCm, WorldPlayer.MaximumHeightCm);
            Assert.InRange(fb.HeightCm, WorldPlayer.MinimumHeightCm, WorldPlayer.MaximumHeightCm);

            gkSum += gk.HeightCm;
            cbSum += cb.HeightCm;
            stSum += st.HeightCm;
            wingSum += wing.HeightCm;
            fbSum += fb.HeightCm;
        }

        double gkMean = gkSum / sampleCount;
        double cbMean = cbSum / sampleCount;
        double stMean = stSum / sampleCount;
        double wingMean = wingSum / sampleCount;
        double fbMean = fbSum / sampleCount;

        Assert.True(gkMean > cbMean, $"Expected GK mean ({gkMean:0.0}) > CB mean ({cbMean:0.0})");
        Assert.True(cbMean > stMean, $"Expected CB mean ({cbMean:0.0}) > ST mean ({stMean:0.0})");
        Assert.True(cbMean - wingMean >= 8.0, $"Expected CB mean ({cbMean:0.0}) >= 8 cm taller than Winger ({wingMean:0.0})");
        Assert.True(gkMean - fbMean >= 10.0, $"Expected GK mean ({gkMean:0.0}) >= 10 cm taller than FullBack ({fbMean:0.0})");
    }

    [Fact]
    public void PlayerGenerator_HeightTradeOff_AppliesCorrelatedNudgeWithoutBreakingCeilings()
    {
        var aptitudes = new LatentAptitudes(65f, 65f, 65f, 20f);
        WorldPlayer tall = PlayerGenerator.GenerateCustom(
            seed: 424242UL,
            age: 18,
            aptitudes,
            BackstoryKind.RegionalAcademy,
            startingPosition: PlayerPosition.ST,
            heightCmOverride: 198);
        WorldPlayer compact = PlayerGenerator.GenerateCustom(
            seed: 424242UL,
            age: 18,
            aptitudes,
            BackstoryKind.RegionalAcademy,
            startingPosition: PlayerPosition.ST,
            heightCmOverride: 168);

        Assert.Equal(198, tall.HeightCm);
        Assert.Equal(168, compact.HeightCm);

        // Ceilings remain strictly identical and respected.
        foreach (AttributeDefinition def in AttributeMetadata.AllDefinitions)
        {
            Assert.Equal(tall.Attributes.Ceiling(def.Id), compact.Attributes.Ceiling(def.Id));
            Assert.True(tall.Attributes.Current(def.Id) <= tall.Attributes.Ceiling(def.Id));
            Assert.True(compact.Attributes.Current(def.Id) <= compact.Attributes.Ceiling(def.Id));
        }

        Assert.True(tall.Attributes.Current(AttributeId.NaturalReach) > compact.Attributes.Current(AttributeId.NaturalReach));
        Assert.True(compact.Attributes.Current(AttributeId.Agility) > tall.Attributes.Current(AttributeId.Agility));
        Assert.True(compact.Attributes.Current(AttributeId.Balance) > tall.Attributes.Current(AttributeId.Balance));
    }

    [Fact]
    public void AttributeMapper_MapsWorldHeightToMatchAttributes()
    {
        WorldPlayer player = PlayerGenerator.GenerateAuthentic(
            seed: 777UL,
            age: 21,
            BackstoryKind.LocalClubYouth,
            startingPosition: PlayerPosition.CB,
            heightCmOverride: 195);

        PlayerAttributes mapped = AttributeMapper.ToAttributes(player);
        Assert.Equal(1.95f, mapped.HeightMeters, precision: 4);
    }

    [Fact]
    public void SaveManager_RoundTripsHeightCm_AndMigratesLegacySavesDeterministically()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"geminiball_v4_height_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string savePath = Path.Combine(tempDir, "career.json");
        string legacyPath = Path.Combine(tempDir, "legacy_career.json");

        try
        {
            var config = new CareerConfig
            {
                WorldSeed = 20260404UL,
                Mode = CareerCreationMode.Authentic,
                FirstName = "Peter",
                LastName = "Crouch",
                StartingAge = 18,
                StartingPosition = PlayerPosition.ST,
                HeightCm = 201,
                Backstory = BackstoryKind.RegionalAcademy
            };

            CareerSession session = CareerSession.StartNewCareer(config);
            Assert.Equal(201, session.HumanPlayer.HeightCm);

            int[] originalHeights = session.World.Players.All.Select(p => p.HeightCm).ToArray();
            SaveManager.Save(session, savePath);

            // 1. Exact round-trip.
            CareerSession reloaded = SaveManager.Load(savePath);
            Assert.Equal(201, reloaded.HumanPlayer.HeightCm);
            Assert.Equal(201, reloaded.Config.HeightCm);
            Assert.Equal(originalHeights, reloaded.World.Players.All.Select(p => p.HeightCm).ToArray());

            // 2. Legacy save migration: strip all HeightCm properties from JSON and reload.
            string json = File.ReadAllText(savePath);
            string stripped = Regex.Replace(
                json,
                "\"[Hh]eightCm\"\\s*:\\s*(?:null|\\d+)\\s*,?",
                string.Empty);
            File.WriteAllText(legacyPath, stripped);

            CareerSession migrated = SaveManager.Load(legacyPath);
            Assert.Equal(session.World.Players.Count, migrated.World.Players.Count);
            foreach (WorldPlayer p in migrated.World.Players.All)
            {
                int expected = WorldPlayer.DeriveHeightCmFromReach(p.Attributes.Current(AttributeId.NaturalReach));
                Assert.Equal(expected, p.HeightCm);
                Assert.InRange(p.HeightCm, WorldPlayer.MinimumHeightCm, 202);
            }

            // 3. Corrupted negative HeightCm must be rejected rather than silently migrated.
            string corruptPath = Path.Combine(tempDir, "corrupt_height.json");
            string corrupted = Regex.Replace(
                json,
                "\"([Hh]eightCm)\"\\s*:\\s*201",
                "\"$1\": -15",
                RegexOptions.None,
                TimeSpan.FromSeconds(1));
            File.WriteAllText(corruptPath, corrupted);
            Assert.ThrowsAny<Exception>(() => SaveManager.Load(corruptPath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}
