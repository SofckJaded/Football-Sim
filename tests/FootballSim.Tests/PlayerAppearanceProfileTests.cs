using System;
using FootballSim.Presentation;
using Xunit;

namespace FootballSim.Tests;

public sealed class PlayerAppearanceProfileTests
{
    [Fact]
    public void FromSeed_IsStrictlyDeterministic()
    {
        for (int seed = -50; seed < 150; seed++)
        {
            PlayerAppearanceProfile a = PlayerAppearanceProfile.FromSeed(
                seed, age: 27, strength01: 0.78f, agility01: 0.65f, isKeeper: seed % 11 == 0, isCaptain: seed % 11 == 4);
            PlayerAppearanceProfile b = PlayerAppearanceProfile.FromSeed(
                seed, age: 27, strength01: 0.78f, agility01: 0.65f, isKeeper: seed % 11 == 0, isCaptain: seed % 11 == 4);

            Assert.Equal(a, b);
        }
    }

    [Fact]
    public void FromSeed_ProducesValidBoundsAndFullCoverageAcross10000Seeds()
    {
        int[] skinCounts = new int[PlayerAppearanceProfile.SkinToneCount];
        int[] hairColorCounts = new int[PlayerAppearanceProfile.HairColorCount];
        int[] hairstyleCounts = new int[PlayerAppearanceProfile.HairstyleCount];
        int[] bootCounts = new int[PlayerAppearanceProfile.BootColorCount];
        int[] facialHairCounts = new int[PlayerAppearanceProfile.FacialHairStyleCount];
        int longSleeveOutfield = 0;
        int longSleeveKeeper = 0;
        int headbandOutfield = 0;
        int headbandKeeper = 0;
        int facialHairAdult = 0;
        int facialHairTeen = 0;

        const int total = 10_000;
        for (int i = 0; i < total; i++)
        {
            bool isKeeper = (i % 10) == 0;
            bool isCaptain = (i % 11) == 0;
            int age = 18 + (i % 22); // 18..39
            float strength = (i % 100) / 99f;
            float agility = ((i * 7) % 100) / 99f;

            PlayerAppearanceProfile p = PlayerAppearanceProfile.FromSeed(
                seed: i * 31 + 17,
                age: age,
                strength01: strength,
                agility01: agility,
                isKeeper: isKeeper,
                isCaptain: isCaptain);

            Assert.InRange(p.SkinToneIndex, 0, PlayerAppearanceProfile.SkinToneCount - 1);
            Assert.InRange(p.HairColorIndex, 0, PlayerAppearanceProfile.HairColorCount - 1);
            Assert.InRange((int)p.Hairstyle, 0, PlayerAppearanceProfile.HairstyleCount - 1);
            Assert.InRange(p.BootColorIndex, 0, PlayerAppearanceProfile.BootColorCount - 1);
            Assert.InRange((int)p.HeadbandPalette, 0, 3);
            Assert.InRange((int)p.FacialHair, 0, PlayerAppearanceProfile.FacialHairStyleCount - 1);
            Assert.Equal(p.FacialHair != FacialHairStyle.None, p.HasFacialHair);
            Assert.InRange(p.BuildWidthScale, PlayerAppearanceProfile.MinBuildWidthScale, PlayerAppearanceProfile.MaxBuildWidthScale);
            Assert.Equal(isCaptain, p.HasCaptainArmband);

            if (p.HasHeadband)
            {
                Assert.False(p.Hairstyle is Hairstyle.AfroVolume or Hairstyle.Mohawk or Hairstyle.FadeHighTop or Hairstyle.BaldShaved);
            }

            skinCounts[p.SkinToneIndex]++;
            hairColorCounts[p.HairColorIndex]++;
            hairstyleCounts[(int)p.Hairstyle]++;
            bootCounts[p.BootColorIndex]++;
            facialHairCounts[(int)p.FacialHair]++;

            if (isKeeper)
            {
                if (p.SleeveLength == SleeveLength.Long) longSleeveKeeper++;
                if (p.HasHeadband) headbandKeeper++;
            }
            else
            {
                if (p.SleeveLength == SleeveLength.Long) longSleeveOutfield++;
                if (p.HasHeadband) headbandOutfield++;
            }

            if (age >= PlayerAppearanceProfile.FacialHairMinAge)
            {
                if (p.HasFacialHair) facialHairAdult++;
            }
            else
            {
                if (p.HasFacialHair) facialHairTeen++;
            }
        }

        // Every palette slot, hairstyle (12), and facial hair variant (3 + None) must appear cleanly in 10,000 samples.
        for (int i = 0; i < skinCounts.Length; i++) Assert.True(skinCounts[i] > 500, $"Skin tone {i} underrepresented: {skinCounts[i]}");
        for (int i = 0; i < hairColorCounts.Length; i++) Assert.True(hairColorCounts[i] > 200, $"Hair colour {i} underrepresented: {hairColorCounts[i]}");
        for (int i = 0; i < hairstyleCounts.Length; i++) Assert.True(hairstyleCounts[i] > 450, $"Hairstyle {(Hairstyle)i} underrepresented: {hairstyleCounts[i]}");
        for (int i = 0; i < bootCounts.Length; i++) Assert.True(bootCounts[i] > 600, $"Boot colour {i} underrepresented: {bootCounts[i]}");
        for (int i = 1; i < facialHairCounts.Length; i++) Assert.True(facialHairCounts[i] > 450, $"Facial hair {(FacialHairStyle)i} underrepresented: {facialHairCounts[i]}");

        // Keepers wear long sleeves much more often than outfielders (~65% vs ~25%).
        float keeperLongRate = longSleeveKeeper / 1000f;
        float outfieldLongRate = longSleeveOutfield / 9000f;
        Assert.InRange(keeperLongRate, 0.55f, 0.75f);
        Assert.InRange(outfieldLongRate, 0.20f, 0.30f);

        // Headbands: ~9% of headband-compatible outfielders, 0% of keepers.
        Assert.Equal(0, headbandKeeper);
        float outfieldHeadbandRate = headbandOutfield / 9000f;
        Assert.InRange(outfieldHeadbandRate, 0.04f, 0.11f);

        // Facial hair: 0% under age 20, ~30% for 20+.
        Assert.Equal(0, facialHairTeen);
        Assert.True(facialHairAdult > 2000);
    }

    [Fact]
    public void GreyHairProbability_IsZeroUnder31_AndRisesMonotonicallyWithAge()
    {
        for (int age = 16; age < PlayerAppearanceProfile.GreyHairMinAge; age++)
        {
            Assert.Equal(0f, PlayerAppearanceProfile.ComputeGreyHairProbability(age));
        }

        float prev = 0f;
        for (int age = PlayerAppearanceProfile.GreyHairMinAge; age <= 42; age++)
        {
            float prob = PlayerAppearanceProfile.ComputeGreyHairProbability(age);
            Assert.True(prob >= prev, $"Expected monotonic grey hair curve at age {age}");
            prev = prob;
        }

        // Empirical check across 2,000 seeds: 0 grey at age 25, noticeable at 32, high at 38.
        int grey25 = 0;
        int grey32 = 0;
        int grey38 = 0;
        for (int s = 1; s <= 2000; s++)
        {
            if (PlayerAppearanceProfile.FromSeed(s, 25, 0.7f, 0.7f, false, false).HairColorIndex == PlayerAppearanceProfile.GreyHairColorIndex) grey25++;
            if (PlayerAppearanceProfile.FromSeed(s, 32, 0.7f, 0.7f, false, false).HairColorIndex == PlayerAppearanceProfile.GreyHairColorIndex) grey32++;
            if (PlayerAppearanceProfile.FromSeed(s, 38, 0.7f, 0.7f, false, false).HairColorIndex == PlayerAppearanceProfile.GreyHairColorIndex) grey38++;
        }

        Assert.Equal(0, grey25);
        Assert.True(grey32 > 150 && grey32 < 600, $"Expected ~18% grey at 32, got {grey32}/2000");
        Assert.True(grey38 > 1100, $"Expected >55% grey at 38, got {grey38}/2000");
    }

    [Fact]
    public void BuildWidthScale_IsMonotonicAndClamped()
    {
        float lean = PlayerAppearanceProfile.ComputeBuildWidthScale(strength01: 0.25f, agility01: 0.98f);
        float balanced = PlayerAppearanceProfile.ComputeBuildWidthScale(strength01: 0.72f, agility01: 0.72f);
        float broad = PlayerAppearanceProfile.ComputeBuildWidthScale(strength01: 0.98f, agility01: 0.35f);

        Assert.Equal(1.0f, balanced, precision: 5);
        Assert.True(lean < balanced);
        Assert.True(broad > balanced);
        Assert.InRange(lean, PlayerAppearanceProfile.MinBuildWidthScale, PlayerAppearanceProfile.MaxBuildWidthScale);
        Assert.InRange(broad, PlayerAppearanceProfile.MinBuildWidthScale, PlayerAppearanceProfile.MaxBuildWidthScale);

        // Extreme inputs clamp cleanly.
        Assert.Equal(PlayerAppearanceProfile.MinBuildWidthScale, PlayerAppearanceProfile.ComputeBuildWidthScale(0f, 1f), precision: 5);
        Assert.Equal(PlayerAppearanceProfile.MaxBuildWidthScale, PlayerAppearanceProfile.ComputeBuildWidthScale(1f, 0f), precision: 5);
    }
}
