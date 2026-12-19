using System;
using System.Numerics;
using FootballSim.Core;

namespace FootballSim.Physics;

/// <summary>Launch velocity and spin of one struck ball.</summary>
public readonly record struct KickLaunch(Vector3 Velocity, Vector3 Spin);

/// <summary>
/// The execution layer's launch parameters for a pass-shaped kick, in one place (A5.5).
///
/// These six numbers per intent used to live inside <c>FootballerExecutionSystem</c> while two AI models
/// duplicated them: <see cref="PassPlanner"/> re-declared the ground-pass speed with a "mirrors the kick
/// model" comment, and <see cref="AI.PassSuccessModel"/> re-declared the raised band and then applied a flat
/// 15 % shortfall because it could not reproduce the drag and spin. The duplication is exactly the drift
/// risk the A5.5 instruction warns about ("do not assess an airborne delivery using ground-pass flight
/// times"), so the AI's airborne prediction is now calibrated from this type, and the execution calls it.
///
/// The band values, the clamps and the spin axes are moved verbatim from the execution switch; the kick
/// recovery timers stay there because they are body state, not launch geometry.
/// </summary>
public static class KickLaunchModel
{
    /// <summary>Power the execution layer actually strikes at (the command's power is clamped to this band).</summary>
    public const float MinPower = 0.15f;

    /// <summary>Highest power the execution layer strikes at.</summary>
    public const float MaxPower = 1.0f;

    /// <summary>Ball height at a kick: the resting centre height is the radius.</summary>
    public const float LaunchHeight = 0.11f;

    /// <summary>
    /// Speed of a ground pass at <paramref name="power01"/>; exposed because the planner shares it. The power
    /// is clamped to [<see cref="MinPower"/>, 1], so the real band is 9.725–19.5 m/s — the 8.0 m/s floor is
    /// unreachable and exists only as the lower clamp (L30).
    /// </summary>
    public static float GroundPassSpeed(float power01) =>
        Math.Clamp(8.0f + Math.Clamp(power01, MinPower, MaxPower) * 11.5f, 8.0f, 19.5f);

    /// <summary>
    /// Launch of one pass-shaped kick. <paramref name="directionXZ"/> is the horizontal aim, normalized here;
    /// <paramref name="curveSpin"/> is the command's requested side spin (the AI passes zero).
    ///
    /// Only the five pass-shaped intents are covered — <see cref="KickIntentType.GroundPass"/> and
    /// <see cref="KickIntentType.ThroughPass"/> share a launch, as do
    /// <see cref="KickIntentType.LoftedPass"/> and <see cref="KickIntentType.LobbedThroughPass"/>. A shot's
    /// launch is solved from the goal geometry and deliberately does not live here; asking for anything else
    /// returns a zero launch, which the execution never does.
    /// </summary>
    public static KickLaunch For(KickIntentType intent, float power01, Vector2 directionXZ, float curveSpin = 0f)
    {
        float power = float.IsFinite(power01) ? Math.Clamp(power01, MinPower, MaxPower) : MinPower;
        float spin = float.IsFinite(curveSpin) ? curveSpin : 0f;

        Vector2 dir = directionXZ.LengthSquared() > 1e-6f && SimMath.IsFinite(directionXZ)
            ? Vector2.Normalize(directionXZ)
            : new Vector2(1f, 0f);

        switch (intent)
        {
            case KickIntentType.GroundPass:
            case KickIntentType.ThroughPass:
            {
                // Controlled, easy-to-receive pass speed (8.5 to 19.5 m/s), rolling on the deck.
                float speed = GroundPassSpeed(power);
                return new KickLaunch(
                    new Vector3(dir.X * speed, 0.05f, dir.Y * speed),
                    new Vector3(0f, spin * 8.0f, 0f));
            }

            case KickIntentType.DrivenPass:
            {
                // A fast, flat ball: it skips off the surface rather than rolling to its target.
                float speed = Math.Clamp(14.0f + power * 9.0f, 13.5f, 23.0f);
                return new KickLaunch(
                    new Vector3(dir.X * speed, 0.9f + power * 0.9f, dir.Y * speed),
                    new Vector3(-dir.Y * 18.0f, spin * 14.0f, dir.X * 18.0f));
            }

            case KickIntentType.LoftedPass:
            case KickIntentType.LobbedThroughPass:
            {
                // ai81: keep power <= 0.85 identical (10–30.3 m lofted trajectories) and smoothly extend
                // the top power band (0.85..1.00) so full-power lofted switches reach 44–48 m crossfield.
                float longSwitchBoost = MathF.Max(0f, (power - 0.85f) / 0.15f);
                float horizSpeed = Math.Clamp(9.5f + power * 11.5f + longSwitchBoost * 4.5f, 9.0f, 25.5f);
                float vertSpeed = Math.Clamp(5.2f + power * 4.5f + longSwitchBoost * 1.1f, 5.0f, 10.9f);
                return new KickLaunch(
                    new Vector3(dir.X * horizSpeed, vertSpeed, dir.Y * horizSpeed),
                    new Vector3(-dir.Y * 16.0f, spin * 22.0f, dir.X * 16.0f));
            }

            case KickIntentType.Cross:
            {
                // Whipped: a higher horizontal band than the lofted pass, with the spin axis reversed so the
                // ball bends towards the goal mouth rather than away from it.
                float horizSpeed = Math.Clamp(12.5f + power * 11.5f, 12.0f, 24.0f);
                float vertSpeed = Math.Clamp(5.5f + power * 4.0f, 5.2f, 9.5f);
                return new KickLaunch(
                    new Vector3(dir.X * horizSpeed, vertSpeed, dir.Y * horizSpeed),
                    new Vector3(dir.Y * 22.0f, spin * 40.0f, -dir.X * 22.0f));
            }

            default:
                return default;
        }
    }

    /// <summary>
    /// Stage SP2 whipped delivery for corners and wide free kicks: clears the near-post defender
    /// (peak ~3.2–5.0 m) and dips into the attacking box at playable header speed (14–20 m/s) with
    /// true inswinger/outswinger Magnus side-spin.
    /// </summary>
    public static KickLaunch ForSetPieceCross(float power01, Vector2 directionXZ, float curveSpin)
    {
        float power = float.IsFinite(power01) ? Math.Clamp(power01, MinPower, MaxPower) : 0.60f;
        float spin = float.IsFinite(curveSpin) ? Math.Clamp(curveSpin, -1f, 1f) : 0f;

        Vector2 dir = directionXZ.LengthSquared() > 1e-6f && SimMath.IsFinite(directionXZ)
            ? Vector2.Normalize(directionXZ)
            : new Vector2(1f, 0f);

        float horizSpeed = Math.Clamp(14.0f + power * 6.0f, 14.0f, 20.0f);
        float vertSpeed = Math.Clamp(7.8f + power * 3.0f, 7.8f, 10.8f);

        return new KickLaunch(
            new Vector3(dir.X * horizSpeed, vertSpeed, dir.Y * horizSpeed),
            new Vector3(dir.Y * 18.0f, spin * 52.0f, -dir.X * 18.0f));
    }
}

/// <summary>
/// Stage SP2 deterministic overhead throw-in launch model shared between execution and AI planning
/// so predicted throw flight matches physics identically.
/// </summary>
public static class ThrowInLaunchModel
{
    /// <summary>Overhead two-handed release height in metres (1.82 m baseline).</summary>
    public const float ReleaseHeight = 1.95f;

    /// <summary>Overhead two-handed release height scaled to a specific thrower's height.</summary>
    public static float ReleaseHeightFor(float heightMeters) =>
        heightMeters == FootballSim.Locomotion.FootballerState.PlayerHeight
            ? ReleaseHeight
            : heightMeters + 0.13f;

    /// <summary>Minimum inward Z component relative to the touchline normal so throws always enter the pitch.</summary>
    public const float MinInwardPitchComponent = 0.18f;

    /// <summary>Minimum throw power.</summary>
    public const float MinPower = 0.10f;

    /// <summary>Maximum throw power.</summary>
    public const float MaxPower = 1.0f;

    /// <summary>
    /// Clamps <paramref name="rawAimXZ"/> so the throw always has at least
    /// <see cref="MinInwardPitchComponent"/> directed inward from the touchline.
    /// </summary>
    public static Vector2 ClampInwardAim(Vector2 rawAimXZ, float touchlineSignZ)
    {
        float inwardZ = touchlineSignZ >= 0f ? -1f : 1f;
        Vector2 dir = rawAimXZ.LengthSquared() > 1e-6f && SimMath.IsFinite(rawAimXZ)
            ? Vector2.Normalize(rawAimXZ)
            : new Vector2(0f, inwardZ);

        if (dir.Y * inwardZ >= MinInwardPitchComponent)
            return dir;

        float clampedY = inwardZ * MinInwardPitchComponent;
        float maxAbsX = MathF.Sqrt(MathF.Max(0f, 1f - MinInwardPitchComponent * MinInwardPitchComponent));
        float clampedX = MathF.Abs(dir.X) > 1e-4f ? MathF.Sign(dir.X) * maxAbsX : 0f;
        Vector2 clamped = new(clampedX, clampedY);
        return SimMath.SafeNormalize(clamped, new Vector2(0f, inwardZ));
    }

    /// <summary>
    /// Computes the overhead throw-in launch velocity and gentle spin for a given power and strength.
    /// Horizontal speed spans 6.5–17.5 m/s with a gentle arc (vy = 2.2 + 4.8 * power) and zero side-curve.
    /// </summary>
    public static KickLaunch ComputeLaunch(
        float power01,
        Vector2 rawAimXZ,
        float touchlineSignZ,
        float strength01 = 0.70f)
    {
        float power = float.IsFinite(power01) ? Math.Clamp(power01, MinPower, MaxPower) : 0.45f;
        float strength = float.IsFinite(strength01) ? Math.Clamp(strength01, 0.25f, 1.0f) : 0.70f;
        Vector2 dir = ClampInwardAim(rawAimXZ, touchlineSignZ);

        float strengthScale = 0.82f + 0.26f * strength;
        float horizSpeed = Math.Clamp((6.5f + power * 10.2f) * strengthScale, 6.5f, 17.5f);
        float vertSpeed = 2.2f + 4.8f * power;

        return new KickLaunch(
            new Vector3(dir.X * horizSpeed, vertSpeed, dir.Y * horizSpeed),
            new Vector3(-dir.Y * 4.0f, 0f, dir.X * 4.0f));
    }

    /// <summary>
    /// Estimates horizontal landing distance (to chest/foot height ~0.85 m) for a given power, strength, and thrower height.
    /// </summary>
    public static float EstimateRangeMeters(
        float power01,
        float strength01 = 0.70f,
        float heightMeters = FootballSim.Locomotion.FootballerState.PlayerHeight)
    {
        float power = Math.Clamp(power01, MinPower, MaxPower);
        float strength = Math.Clamp(strength01, 0.25f, 1.0f);
        float strengthScale = 0.82f + 0.26f * strength;
        float horizSpeed = Math.Clamp((6.5f + power * 10.2f) * strengthScale, 6.5f, 17.5f);
        float vertSpeed = 2.2f + 4.8f * power;
        float dropHeight = ReleaseHeightFor(heightMeters) - 0.85f;
        float flightTime = (vertSpeed + MathF.Sqrt(vertSpeed * vertSpeed + 2f * SimConstants.Gravity * dropHeight)) / SimConstants.Gravity;
        return horizSpeed * flightTime * 0.90f;
    }

    /// <summary>
    /// Solves the deterministic throw power in [<see cref="MinPower"/>, <see cref="MaxPower"/>]
    /// whose arc lands at <paramref name="distanceMeters"/>.
    /// </summary>
    public static float SolvePowerForDistance(
        float distanceMeters,
        float strength01 = 0.70f,
        float heightMeters = FootballSim.Locomotion.FootballerState.PlayerHeight)
    {
        if (!float.IsFinite(distanceMeters) || distanceMeters <= 0f)
            return MinPower;

        float lo = MinPower;
        float hi = MaxPower;
        for (int i = 0; i < 12; i++)
        {
            float mid = 0.5f * (lo + hi);
            if (EstimateRangeMeters(mid, strength01, heightMeters) < distanceMeters)
                lo = mid;
            else
                hi = mid;
        }
        return 0.5f * (lo + hi);
    }
}
