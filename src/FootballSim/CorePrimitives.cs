using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Tactics;

namespace FootballSim.Core;

public static class SimConstants
{
    public const float FixedDeltaTime = 1.0f / 60.0f;
    public const int PhysicsSubsteps = 2;
    public const float Gravity = 9.81f;
}

/// <summary>
/// Small numeric helpers shared by controllers, locomotion and physics.
/// Audit F09: bare <see cref="Vector2.Normalize(Vector2)"/> / <see cref="Vector3.Normalize(Vector3)"/>
/// emit NaN for a zero-length vector, and nothing in the pipeline rejected non-finite components.
/// </summary>
public static class SimMath
{
    private const float NormalizeEpsilonSquared = 1e-12f;

    public static bool IsFinite(in Vector2 v) => float.IsFinite(v.X) && float.IsFinite(v.Y);

    public static bool IsFinite(in Vector3 v) =>
        float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

    /// <summary>Normalizes <paramref name="v"/>, returning <paramref name="fallback"/> for
    /// zero-length, near-zero or non-finite input instead of producing NaN.</summary>
    public static Vector2 SafeNormalize(in Vector2 v, in Vector2 fallback)
    {
        float lenSq = v.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq <= NormalizeEpsilonSquared) return fallback;
        Vector2 result = v * (1f / MathF.Sqrt(lenSq));
        return IsFinite(result) ? result : fallback;
    }

    /// <summary>3D counterpart of <see cref="SafeNormalize(in Vector2, in Vector2)"/>.</summary>
    public static Vector3 SafeNormalize(in Vector3 v, in Vector3 fallback)
    {
        float lenSq = v.LengthSquared();
        if (!float.IsFinite(lenSq) || lenSq <= NormalizeEpsilonSquared) return fallback;
        Vector3 result = v * (1f / MathF.Sqrt(lenSq));
        return IsFinite(result) ? result : fallback;
    }
}

public sealed class PitchDimensions
{
    public float Length { get; init; } = 105.0f;
    public float Width { get; init; } = 68.0f;
    public float GoalWidth { get; init; } = 7.32f;
    public float GoalHeight { get; init; } = 2.44f;
    public float GoalDepth { get; init; } = 2.0f;
    public float GoalPostRadius { get; init; } = 0.06f;
    public float PenaltyAreaLength { get; init; } = 16.5f;
    public float PenaltyAreaWidth { get; init; } = 40.32f;
    public float GoalAreaLength { get; init; } = 5.5f;
    public float GoalAreaWidth { get; init; } = 18.32f;
    public float PenaltySpotDistance { get; init; } = 11.0f;
    public float CenterCircleRadius { get; init; } = 9.15f;

    public float HalfLength => Length * 0.5f;
    public float HalfWidth => Width * 0.5f;
    public float HalfGoalWidth => GoalWidth * 0.5f;
}

public sealed class SeededRandom
{
    private ulong _state;

    public SeededRandom(ulong seed)
    {
        _state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
    }

    public ulong State => _state;

    public uint NextUInt()
    {
        ulong x = _state;
        x ^= x >> 12;
        x ^= x << 25;
        x ^= x >> 27;
        _state = x;
        return (uint)((x * 0x2545F4914F6CDD1DUL) >> 32);
    }

    public float NextFloat() => (NextUInt() & 0x00FFFFFF) / (float)0x01000000;

    public float NextRange(float min, float max) => min + (max - min) * NextFloat();

    public float NextGaussian(float mean = 0f, float stdDev = 1f)
    {
        float u1 = MathF.Max(1e-6f, NextFloat());
        float u2 = NextFloat();
        float mag = MathF.Sqrt(-2.0f * MathF.Log(u1));
        float z0 = mag * MathF.Cos(2.0f * MathF.PI * u2);
        return mean + z0 * stdDev;
    }
}

/// <summary>
/// Independent random consumers in one match. One shared <see cref="SeededRandom"/> used to mean that
/// adding a perception query (or a diagnostic probe that observed the ball) shifted every subsequent
/// physics sample: two features could never be developed without invalidating each other's replays.
/// </summary>
public enum RandomStream
{
    /// <summary>
    /// Physical execution: contact arbitration, first touch, tackles, keeper saves. This is the stream a
    /// command-only replay must reproduce, so nothing else may draw from it.
    /// </summary>
    Execution = 0,

    /// <summary>Perception: observation noise, later scanning uncertainty and attention jitter.</summary>
    Perception = 1,

    /// <summary>
    /// Decision uncertainty: reservation or intent-conversion noise. Reserved now so that the derived
    /// seeds of the existing streams never have to move when it starts being used.
    /// </summary>
    Decision = 2
}

/// <summary>
/// Derives a match-local random stream from the match seed.
///
/// The mixer is SplitMix64's finalizer over <c>seed + golden-ratio * (ordinate + 1)</c>. It only has to
/// satisfy two properties, and both are tested: the same (seed, ordinate) always yields the same value,
/// and different ordinates yield different streams. It is deliberately not cryptographic — a football
/// match's replay identity is versioned, not secret.
/// </summary>
public static class RandomStreams
{
    /// <summary>Golden-ratio increment used to separate stream ordinates before mixing.</summary>
    private const ulong OrdinateStride = 0x9E3779B97F4A7C15UL;

    /// <summary>Creates the stream for <paramref name="stream"/> under <paramref name="matchSeed"/>.</summary>
    public static SeededRandom Create(ulong matchSeed, RandomStream stream) =>
        new(Derive(matchSeed, stream));

    /// <summary>
    /// The seed <paramref name="stream"/> would start from. Exposed because diagnostics record it, and
    /// because a replay tool has to be able to rebuild one stream without rebuilding the match.
    /// </summary>
    public static ulong Derive(ulong matchSeed, RandomStream stream)
    {
        ulong z = matchSeed + OrdinateStride * ((ulong)stream + 1UL);
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        z ^= z >> 31;
        return z == 0UL ? OrdinateStride : z;
    }
}

public enum TeamId
{
    Home = 0,
    Away = 1
}

/// <summary>
/// Behavioural version of the simulation. Two builds with different values are not required to produce
/// identical trajectories, so every recorded artifact states it.
/// Full per-version changelog: <c>docs/AI_BEHAVIOUR_HISTORY.md</c>.
/// </summary>
public static class SimulationVersion
{
    /// <summary>Incremented when an AI/physics change makes trajectories differ from the previous version.</summary>
    public const int AiBehaviour = 87;

    /// <summary>Version of the <see cref="RandomStreams"/> derivation.</summary>
    public const int RandomStreamsDerivation = 1;

    /// <summary>Compact tag for artifacts, e.g. <c>ai2-rs1</c>.</summary>
    public static string Tag => $"ai{AiBehaviour}-rs{RandomStreamsDerivation}";
}
