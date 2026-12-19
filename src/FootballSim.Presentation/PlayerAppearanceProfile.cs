using System;

namespace FootballSim.Presentation;

/// <summary>Pure-code procedural hairstyles mounted on <c>HeadPivot</c>.</summary>
public enum Hairstyle
{
    BuzzCut = 0,
    ShortClassic = 1,
    FadeHighTop = 2,
    SpikyMessy = 3,
    AfroVolume = 4,
    Ponytail = 5,
    TopBun = 6,
    BaldShaved = 7,
    Mohawk = 8,
    CurlyTopFade = 9,
    LongSwept = 10,
    DreadsBraids = 11
}

/// <summary>Facial hair variants mounted below the eye-line on <c>HeadPivot</c>.</summary>
public enum FacialHairStyle
{
    None = 0,
    StubbleJaw = 1,
    Goatee = 2,
    FullBeard = 3
}

/// <summary>Sleeve coverage for articulated 2-bone arms.</summary>
public enum SleeveLength
{
    Short = 0,
    Long = 1
}

/// <summary>Headband palette source for outfielders with a headband.</summary>
public enum HeadbandPalette
{
    White = 0,
    Black = 1,
    ClubPrimary = 2,
    ClubSecondary = 3
}

/// <summary>
/// Deterministic, Godot-free per-player visual appearance profile (Stage V3).
/// Derived solely via <c>SplitMix64</c> from presentation metadata and never touches simulation RNG.
/// </summary>
public readonly record struct PlayerAppearanceProfile(
    int SkinToneIndex,
    int HairColorIndex,
    Hairstyle Hairstyle,
    int BootColorIndex,
    SleeveLength SleeveLength,
    bool HasHeadband,
    HeadbandPalette HeadbandPalette,
    FacialHairStyle FacialHair,
    bool HasCaptainArmband,
    float BuildWidthScale)
{
    /// <summary>Number of calibrated skin tone materials in the factory palette.</summary>
    public const int SkinToneCount = 7;

    /// <summary>Number of hair colour materials in the factory palette (0..5 natural, 6 = grey/salt-and-pepper).</summary>
    public const int HairColorCount = 7;

    /// <summary>Palette index reserved for grey / salt-and-pepper hair.</summary>
    public const int GreyHairColorIndex = 6;

    /// <summary>Number of boot colour materials in the factory palette.</summary>
    public const int BootColorCount = 6;

    /// <summary>Number of supported procedural hairstyles.</summary>
    public const int HairstyleCount = 12;

    /// <summary>Number of facial hair style enum values (including <see cref="FacialHairStyle.None"/>).</summary>
    public const int FacialHairStyleCount = 4;

    /// <summary>Minimum horizontal build width multiplier (lean winger).</summary>
    public const float MinBuildWidthScale = 0.90f;

    /// <summary>Maximum horizontal build width multiplier (broad centre-back).</summary>
    public const float MaxBuildWidthScale = 1.12f;

    /// <summary>Age at which grey hair probability begins to rise smoothly.</summary>
    public const int GreyHairMinAge = 31;

    /// <summary>Minimum age for deterministic facial hair.</summary>
    public const int FacialHairMinAge = 20;

    /// <summary>True when the player has any facial hair variant.</summary>
    public bool HasFacialHair => FacialHair != FacialHairStyle.None;

    /// <summary>
    /// Computes the bounded horizontal body build factor from physical strength and agility.
    /// </summary>
    public static float ComputeBuildWidthScale(float strength01, float agility01)
    {
        float s = Math.Clamp(strength01, 0f, 1f);
        float a = Math.Clamp(agility01, 0f, 1f);
        float raw = 1.0f + (s - 0.72f) * 0.32f - (a - 0.72f) * 0.14f;
        return Math.Clamp(raw, MinBuildWidthScale, MaxBuildWidthScale);
    }

    /// <summary>
    /// Computes the age-weighted probability of grey/salt-and-pepper hair (0 below age 31, rising smoothly
    /// across veteran ages).
    /// </summary>
    public static float ComputeGreyHairProbability(int age)
    {
        if (age < GreyHairMinAge) return 0f;
        // 31 -> 0.10, 35 -> 0.42, 40 -> 0.82 (clamped at 0.85)
        float prob = 0.10f + (age - GreyHairMinAge) * 0.08f;
        return Math.Clamp(prob, 0f, 0.85f);
    }

    /// <summary>
    /// Deterministically derives a complete appearance profile from a player's visual seed, age, physical
    /// attributes, role, and captaincy.
    /// </summary>
    public static PlayerAppearanceProfile FromSeed(
        int seed,
        int age,
        float strength01,
        float agility01,
        bool isKeeper,
        bool isCaptain)
    {
        // Mix seed with a domain constant so appearance bits are decorrelated from kit hashes.
        ulong state = unchecked((ulong)(uint)seed) ^ 0xA3C59AC3D1E4F7B5UL;

        ulong hSkin = Next(ref state);
        ulong hHairColor = Next(ref state);
        ulong hGreyRoll = Next(ref state);
        ulong hHairstyle = Next(ref state);
        ulong hBoot = Next(ref state);
        ulong hSleeve = Next(ref state);
        ulong hHeadband = Next(ref state);
        ulong hHeadbandColor = Next(ref state);
        ulong hFacialHair = Next(ref state);
        ulong hFacialHairStyle = Next(ref state);

        int skinToneIndex = PickWeighted(ToUnit01(hSkin), SkinToneWeights);
        int hairColorIndex = PickWeighted(ToUnit01(hHairColor), NaturalHairColorWeights);

        float greyProb = ComputeGreyHairProbability(age);
        if (greyProb > 0f && ToUnit01(hGreyRoll) < greyProb)
        {
            hairColorIndex = GreyHairColorIndex;
        }

        Hairstyle hairstyle = (Hairstyle)PickWeighted(ToUnit01(hHairstyle), HairstyleWeights);
        int bootColorIndex = PickWeighted(ToUnit01(hBoot), BootColorWeights);

        float longSleeveProb = isKeeper ? 0.65f : 0.25f;
        SleeveLength sleeveLength = ToUnit01(hSleeve) < longSleeveProb
            ? SleeveLength.Long
            : SleeveLength.Short;

        // ~9% of outfielders wear a headband (skip styles where the band would clash with the silhouette).
        bool headbandCompatible = hairstyle is not (
            Hairstyle.AfroVolume or
            Hairstyle.Mohawk or
            Hairstyle.FadeHighTop or
            Hairstyle.BaldShaved);
        bool hasHeadband = !isKeeper &&
                           headbandCompatible &&
                           ToUnit01(hHeadband) < 0.09f;
        HeadbandPalette headbandPalette = (HeadbandPalette)(hHeadbandColor % 4UL);

        FacialHairStyle facialHair = FacialHairStyle.None;
        if (age >= FacialHairMinAge && ToUnit01(hFacialHair) < 0.30f)
        {
            facialHair = (FacialHairStyle)(1 + PickWeighted(ToUnit01(hFacialHairStyle), FacialHairVariantWeights));
        }

        float buildWidthScale = ComputeBuildWidthScale(strength01, agility01);

        return new PlayerAppearanceProfile(
            SkinToneIndex: skinToneIndex,
            HairColorIndex: hairColorIndex,
            Hairstyle: hairstyle,
            BootColorIndex: bootColorIndex,
            SleeveLength: sleeveLength,
            HasHeadband: hasHeadband,
            HeadbandPalette: headbandPalette,
            FacialHair: facialHair,
            HasCaptainArmband: isCaptain,
            BuildWidthScale: buildWidthScale);
    }

    // 7 skin tones (light porcelain -> warm tan -> olive -> medium brown -> rich brown -> deep ebony)
    private static readonly float[] SkinToneWeights = { 0.12f, 0.18f, 0.18f, 0.16f, 0.14f, 0.12f, 0.10f };

    // 6 natural hair colours (JetBlack, DarkBrown, ChestnutBrown, LightBrown, Blonde, GingerAuburn)
    private static readonly float[] NaturalHairColorWeights = { 0.28f, 0.26f, 0.18f, 0.12f, 0.10f, 0.06f };

    // 12 hairstyles — flattened weights (max 11%) so every match/showcase displays rich silhouette variety:
    // BuzzCut, ShortClassic, FadeHighTop, SpikyMessy, AfroVolume, Ponytail, TopBun, BaldShaved,
    // Mohawk, CurlyTopFade, LongSwept, DreadsBraids
    private static readonly float[] HairstyleWeights =
    {
        0.10f, 0.11f, 0.09f, 0.10f,
        0.07f, 0.07f, 0.07f, 0.07f,
        0.07f, 0.10f, 0.08f, 0.07f
    };

    // 3 facial hair variants when facial hair rolls true: StubbleJaw (42%), Goatee (28%), FullBeard (30%)
    private static readonly float[] FacialHairVariantWeights = { 0.42f, 0.28f, 0.30f };

    // 6 boot colours (Classic Black ~35%, Crisp White ~20%, Crimson, Volt, Electric Cyan, Royal Orange)
    private static readonly float[] BootColorWeights = { 0.35f, 0.20f, 0.12f, 0.12f, 0.11f, 0.10f };

    private static int PickWeighted(float u01, float[] weights)
    {
        float acc = 0f;
        for (int i = 0; i < weights.Length; i++)
        {
            acc += weights[i];
            if (u01 < acc) return i;
        }
        return weights.Length - 1;
    }

    private static float ToUnit01(ulong bits) =>
        (bits >> 40) * (1f / 16777216f); // exact 24-bit mantissa in [0, 1)

    private static ulong Next(ref ulong state)
    {
        state += 0x9E3779B97F4A7C15UL;
        ulong z = state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
