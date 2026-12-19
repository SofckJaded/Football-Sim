using System;
using FootballSim.Presentation;
using Godot;

namespace FootballSim.GodotClient.Visuals;

/// <summary>
/// Pure-C# sculpted <see cref="ArrayMesh"/> builders for all Stage V3 hairstyles, facial hair variants,
/// hair ties, and athletic headbands.
///
/// <para>
/// Every hair cap and facial-hair shell is generated as a continuous spherical-coordinate sculpted surface
/// with a tucked inner bevel rim beneath <see cref="RigDimensions.HeadRadius"/>, eliminating the shallow
/// grazing intersections (zig-zag forehead edges) and glued-on primitive look of raw spheres/capsules/prisms.
/// All meshes are built once per <see cref="PlayerRigFactory"/> and shared across all rigs.
/// </para>
///
/// <para>
/// Head coordinate convention (<c>HeadPivot</c> local space):
/// <c>+X</c> = forward (face; <c>GazeCue</c> sits at <c>+X = 0.172, Y ∈ [0.011, 0.053]</c>),
/// <c>+Y</c> = up (crown at <c>Y = 0.20</c>), <c>+Z</c> = player's right side.
/// </para>
/// </summary>
internal static class ProceduralHairMeshes
{
    private const float HeadR = RigDimensions.HeadRadius; // 0.20 m

    // =========================================================================================
    // Public Factory Entry Points
    // =========================================================================================

    /// <summary>Builds the single sculpted <see cref="ArrayMesh"/> for <paramref name="style"/>, or null for bald.</summary>
    public static ArrayMesh? BuildHairMesh(Hairstyle style) => style switch
    {
        Hairstyle.BuzzCut => BuildBuzzCutMesh(),
        Hairstyle.ShortClassic => BuildShortClassicMesh(),
        Hairstyle.FadeHighTop => BuildFadeHighTopMesh(),
        Hairstyle.SpikyMessy => BuildSpikyMessyMesh(),
        Hairstyle.AfroVolume => BuildAfroVolumeMesh(),
        Hairstyle.Ponytail => BuildPonytailMesh(),
        Hairstyle.TopBun => BuildTopBunMesh(),
        Hairstyle.Mohawk => BuildMohawkMesh(),
        Hairstyle.CurlyTopFade => BuildCurlyTopFadeMesh(),
        Hairstyle.LongSwept => BuildLongSweptMesh(),
        Hairstyle.DreadsBraids => BuildDreadsBraidsMesh(),
        Hairstyle.BaldShaved => null,
        _ => null
    };

    /// <summary>Builds the sculpted lower-face <see cref="ArrayMesh"/> for <paramref name="style"/>, or null for clean-shaven.</summary>
    public static ArrayMesh? BuildFacialHairMesh(FacialHairStyle style) => style switch
    {
        FacialHairStyle.StubbleJaw => BuildFacialPatchMesh(
            maxPhi: 1.12f,
            topThetaCenter: -0.18f,
            topThetaSideDrop: 0.12f,
            botThetaCenter: -0.82f,
            botThetaSideRise: 0.24f,
            thicknessBase: 0.008f,
            chinProtrusion: 0.005f,
            chinDrop: 0.004f),

        FacialHairStyle.Goatee => BuildFacialPatchMesh(
            maxPhi: 0.44f,
            topThetaCenter: -0.19f,
            topThetaSideDrop: 0.10f,
            botThetaCenter: -0.96f,
            botThetaSideRise: 0.18f,
            thicknessBase: 0.013f,
            chinProtrusion: 0.012f,
            chinDrop: 0.010f),

        FacialHairStyle.FullBeard => BuildFacialPatchMesh(
            maxPhi: 1.24f,
            topThetaCenter: -0.15f,
            topThetaSideDrop: 0.06f,
            botThetaCenter: -1.16f,
            botThetaSideRise: 0.34f,
            thicknessBase: 0.014f,
            chinProtrusion: 0.022f,
            chinDrop: 0.024f),

        _ => null
    };

    /// <summary>Builds a crisp athletic fabric headband ribbon clearing <c>GazeCue</c> cleanly above the brow.</summary>
    public static ArrayMesh BuildHeadbandMesh()
    {
        const int segs = 36;
        const float outerR = HeadR + 0.018f;
        const float innerR = HeadR - 0.004f;
        const float halfBandH = 0.019f;
        const float tiltZ = 0.36f; // front higher (Y ~ 0.115 above GazeCue), back lower around rear skull
        const float centerY = 0.062f;

        float cosT = MathF.Cos(tiltZ);
        float sinT = MathF.Sin(tiltZ);

        // 4-point cross section per angle: bottom-inner, bottom-outer, top-outer, top-inner
        Vector3[,] ring = new Vector3[segs, 4];
        Vector3[,] norm = new Vector3[segs, 4];

        for (int i = 0; i < segs; i++)
        {
            float phi = (i / (float)segs) * MathF.Tau;
            float cosP = MathF.Cos(phi);
            float sinP = MathF.Sin(phi);

            Vector3 radialLocal = new(cosP, 0f, sinP);
            Vector3 upLocal = Vector3.Up;

            Vector3 TransformPoint(float r, float yOff)
            {
                float lx = cosP * r;
                float ly = yOff;
                float lz = sinP * r;
                // Rotate about Z by tiltZ, then translate up to centerY.
                float rx = lx * cosT - ly * sinT;
                float ry = lx * sinT + ly * cosT + centerY;
                return new Vector3(rx, ry, lz);
            }

            Vector3 TransformDir(Vector3 d) =>
                new Vector3(d.X * cosT - d.Y * sinT, d.X * sinT + d.Y * cosT, d.Z).Normalized();

            ring[i, 0] = TransformPoint(innerR, -halfBandH);
            ring[i, 1] = TransformPoint(outerR, -halfBandH);
            ring[i, 2] = TransformPoint(outerR, halfBandH);
            ring[i, 3] = TransformPoint(innerR, halfBandH);

            norm[i, 0] = TransformDir(-upLocal);
            norm[i, 1] = TransformDir((radialLocal - upLocal * 0.25f).Normalized());
            norm[i, 2] = TransformDir((radialLocal + upLocal * 0.25f).Normalized());
            norm[i, 3] = TransformDir(upLocal);
        }

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        for (int i = 0; i < segs; i++)
        {
            int next = (i + 1) % segs;
            // Emit bottom bevel (0->1), outer face (1->2), and top bevel (2->3).
            for (int k = 0; k < 3; k++)
            {
                Vector3 p00 = ring[i, k];
                Vector3 p01 = ring[next, k];
                Vector3 p10 = ring[i, k + 1];
                Vector3 p11 = ring[next, k + 1];

                Vector3 n00 = norm[i, k];
                Vector3 n01 = norm[next, k];
                Vector3 n10 = norm[i, k + 1];
                Vector3 n11 = norm[next, k + 1];

                EmitSmoothQuad(st, p00, p01, p11, p10, n00, n01, n11, n10);
            }
        }

        return st.Commit();
    }

    /// <summary>Builds a small contoured hair-tie collar ring for <see cref="Hairstyle.Ponytail"/> and <see cref="Hairstyle.TopBun"/>.</summary>
    public static ArrayMesh BuildHairTieMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        AddTorusBand(st, majorRadius: 0.044f, minorRadius: 0.011f, majorSegs: 16, minorSegs: 8);
        return st.Commit();
    }

    // =========================================================================================
    // Individual Sculpted Hairstyle Builders
    // =========================================================================================

    private static ArrayMesh BuildBuzzCutMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        AddSculptedCap(
            st,
            radialSegs: 32,
            rings: 10,
            hairlineTheta: phi => StandardHairlineTheta(phi, frontMin: 0.48f, templeHeight: 0.42f, earHeight: 0.22f, napeMin: -0.18f),
            radiusAt: (phi, theta, t) =>
            {
                float topFull = SmoothStep(0.35f, 1.15f, theta) * 0.005f;
                return HeadR + 0.009f + topFull;
            });

        return st.Commit();
    }

    private static ArrayMesh BuildShortClassicMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // Single continuous sculpted haircut: clean tapered sides flowing smoothly into an asymmetric
        // swept front quiff and side-part crown — zero separate capsule primitives.
        AddSculptedCap(
            st,
            radialSegs: 36,
            rings: 16,
            hairlineTheta: phi => StandardHairlineTheta(phi, frontMin: 0.45f, templeHeight: 0.36f, earHeight: 0.14f, napeMin: -0.24f),
            radiusAt: (phi, theta, t) =>
            {
                float cosP = MathF.Cos(phi); // +1 front, -1 back
                float sinP = MathF.Sin(phi); // +1 right, -1 left

                // Smoothly taper from clean sides into fuller crown.
                float crownLift = SmoothStep(0.32f, 1.08f, theta);
                float frontSweep = SmoothStep(-0.25f, 0.92f, cosP);

                // Side-part asymmetry: fuller wave swept toward the player's right (+Z), tighter on left part.
                float partWave = 0.68f + 0.32f * SmoothStep(-0.55f, 0.45f, sinP);
                float partGroove = -0.007f * MathF.Exp(-MathF.Pow((sinP + 0.42f) * 3.8f, 2f)) * crownLift;

                // Forward quiff crest near upper forehead (theta ~ 0.65..1.15, front).
                float quiffBell = MathF.Exp(-MathF.Pow((theta - 0.88f) * 2.5f, 2f)) * frontSweep;

                // Subtle directional combed hair ridges.
                float combedGrain = 0.0022f * MathF.Sin(phi * 8f - theta * 3.5f) * crownLift;

                return HeadR
                    + 0.011f
                    + crownLift * (0.016f + 0.020f * frontSweep) * partWave
                    + quiffBell * 0.022f * partWave
                    + partGroove
                    + combedGrain;
            },
            offsetAt: (phi, theta, t) =>
            {
                // Subtle forward/upward lean on the front quiff for an athletic swept silhouette.
                float cosP = MathF.Cos(phi);
                float sinP = MathF.Sin(phi);
                float quiffMask = SmoothStep(0.45f, 1.05f, theta) * SmoothStep(0.10f, 0.95f, cosP);
                return new Vector3(
                    quiffMask * 0.018f,
                    quiffMask * 0.012f,
                    quiffMask * 0.010f * SmoothStep(-0.3f, 0.6f, sinP));
            });

        return st.Commit();
    }

    private static ArrayMesh BuildFadeHighTopMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // Clean skin-fade high-top built as a dedicated lofted crown: crisp fade line around upper temples,
        // slightly flared vertical walls, rounded top bevel, and subtle organic top texture.
        const int segs = 32;
        const int rows = 10;
        Vector3[,] grid = new Vector3[segs, rows];

        for (int i = 0; i < segs; i++)
        {
            float phi = (i / (float)segs) * MathF.Tau;
            float cosP = MathF.Cos(phi);
            float sinP = MathF.Sin(phi);

            // Slightly elongated front-to-back oval footprint for a natural skull-fitted flat-top.
            float ovalX = 1.05f;
            float ovalZ = 0.94f;
            float baseTheta = 0.62f - 0.06f * cosP; // slightly lower in back, higher above forehead
            float baseR = MathF.Cos(baseTheta) * HeadR;
            float baseY = MathF.Sin(baseTheta) * HeadR;

            float wallBottomR = baseR * 0.98f;
            float wallTopR = baseR * 1.07f;
            const float topY = 0.278f;

            // 10 rows: [0] tucked inside skull -> [1..5] crisp fade wall -> [6..7] top bevel -> [8..9] flat crown
            (float r, float y)[] profile =
            {
                (wallBottomR * 0.86f, baseY + 0.005f),
                (wallBottomR,         baseY),
                (Mathf.Lerp(wallBottomR, wallTopR, 0.30f), Mathf.Lerp(baseY, topY - 0.016f, 0.30f)),
                (Mathf.Lerp(wallBottomR, wallTopR, 0.65f), Mathf.Lerp(baseY, topY - 0.016f, 0.65f)),
                (wallTopR,            topY - 0.018f),
                (wallTopR * 0.97f,    topY - 0.006f),
                (wallTopR * 0.86f,    topY + 0.002f),
                (wallTopR * 0.62f,    topY + 0.005f),
                (wallTopR * 0.32f,    topY + 0.007f),
                (0.001f,              topY + 0.008f)
            };

            for (int j = 0; j < rows; j++)
            {
                float ripple = j is >= 4 and <= 8
                    ? 0.0025f * MathF.Sin(phi * 9f + j * 1.3f) * MathF.Cos(phi * 5f)
                    : 0f;
                float r = profile[j].r + ripple;
                float y = profile[j].y + (j >= 6 ? ripple * 0.8f : 0f);
                grid[i, j] = new Vector3(cosP * r * ovalX, y, sinP * r * ovalZ);
            }
        }

        EmitClosedGrid(st, grid, segs, rows);
        return st.Commit();
    }

    private static ArrayMesh BuildSpikyMessyMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // 1. Clean short sculpted base cap (zero jagged forehead seam).
        AddSculptedCap(
            st,
            radialSegs: 32,
            rings: 10,
            hairlineTheta: phi => StandardHairlineTheta(phi, frontMin: 0.46f, templeHeight: 0.38f, earHeight: 0.16f, napeMin: -0.22f),
            radiusAt: (phi, theta, t) =>
            {
                float crownLift = SmoothStep(0.40f, 1.15f, theta);
                return HeadR + 0.010f + crownLift * 0.012f;
            });

        // 2. 11 sculpted curved, tapered hair spikes emerging organically across the crown (no prism blocks!).
        // Each spike is a 5-ring curved tapered cone-blade pointing upward/forward/outward.
        AddSpikeStrand(st, rootDir: Dir(0.00f, 0.78f), tipOffset: new Vector3(0.055f, 0.095f, 0.000f), bend: new Vector3(0.022f, 0.012f, 0.000f), baseR: 0.036f);
        AddSpikeStrand(st, rootDir: Dir(0.45f, 0.80f), tipOffset: new Vector3(0.048f, 0.088f, 0.038f), bend: new Vector3(0.018f, 0.010f, 0.012f), baseR: 0.033f);
        AddSpikeStrand(st, rootDir: Dir(-0.45f, 0.80f), tipOffset: new Vector3(0.048f, 0.088f, -0.038f), bend: new Vector3(0.018f, 0.010f, -0.012f), baseR: 0.033f);

        AddSpikeStrand(st, rootDir: Dir(0.18f, 1.14f), tipOffset: new Vector3(0.038f, 0.108f, 0.018f), bend: new Vector3(0.016f, 0.008f, 0.008f), baseR: 0.040f);
        AddSpikeStrand(st, rootDir: Dir(-0.22f, 1.16f), tipOffset: new Vector3(0.032f, 0.104f, -0.022f), bend: new Vector3(0.014f, 0.008f, -0.008f), baseR: 0.038f);
        AddSpikeStrand(st, rootDir: Dir(1.05f, 0.98f), tipOffset: new Vector3(0.018f, 0.090f, 0.056f), bend: new Vector3(0.008f, 0.010f, 0.014f), baseR: 0.033f);
        AddSpikeStrand(st, rootDir: Dir(-1.05f, 0.98f), tipOffset: new Vector3(0.018f, 0.090f, -0.056f), bend: new Vector3(0.008f, 0.010f, -0.014f), baseR: 0.033f);

        AddSpikeStrand(st, rootDir: Dir(3.14f, 1.24f), tipOffset: new Vector3(-0.022f, 0.102f, 0.006f), bend: new Vector3(-0.008f, 0.010f, 0.000f), baseR: 0.038f);
        AddSpikeStrand(st, rootDir: Dir(2.45f, 0.95f), tipOffset: new Vector3(-0.045f, 0.080f, 0.042f), bend: new Vector3(-0.014f, 0.010f, 0.010f), baseR: 0.032f);
        AddSpikeStrand(st, rootDir: Dir(-2.45f, 0.95f), tipOffset: new Vector3(-0.045f, 0.080f, -0.042f), bend: new Vector3(-0.014f, 0.010f, -0.010f), baseR: 0.032f);
        AddSpikeStrand(st, rootDir: Dir(3.14f, 0.80f), tipOffset: new Vector3(-0.062f, 0.068f, 0.000f), bend: new Vector3(-0.016f, 0.012f, 0.000f), baseR: 0.032f);

        return st.Commit();
    }

    private static ArrayMesh BuildAfroVolumeMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // Full organic rounded afro with clean face/nape framing and soft multi-harmonic curl texture.
        AddSculptedCap(
            st,
            radialSegs: 40,
            rings: 18,
            hairlineTheta: phi => StandardHairlineTheta(phi, frontMin: 0.44f, templeHeight: 0.28f, earHeight: 0.04f, napeMin: -0.34f),
            radiusAt: (phi, theta, t) =>
            {
                // Swells rapidly off the hairline into a full, balanced halo volume.
                float puff = SmoothStep(0.0f, 0.28f, t);
                float cosP = MathF.Cos(phi);
                // Slightly fuller in back/top than directly over the forehead so the face stays open.
                float backWeight = 0.88f + 0.14f * (1f - cosP) * 0.5f;
                float curlTex =
                    0.0075f * MathF.Sin(phi * 7f + theta * 5f) * MathF.Cos(phi * 4f - theta * 6f) +
                    0.0045f * MathF.Sin(phi * 13f - theta * 9f);
                return HeadR + 0.012f + puff * (0.068f * backWeight + curlTex);
            },
            offsetAt: (phi, theta, t) =>
            {
                float puff = SmoothStep(0.0f, 0.35f, t);
                return new Vector3(-0.022f * puff, 0.032f * puff, 0f);
            });

        return st.Commit();
    }

    private static ArrayMesh BuildPonytailMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // 1. Sleek pulled-back cap with subtle combed channels converging toward the rear tie.
        AddSculptedCap(
            st,
            radialSegs: 36,
            rings: 12,
            hairlineTheta: phi => StandardHairlineTheta(phi, frontMin: 0.46f, templeHeight: 0.36f, earHeight: 0.16f, napeMin: -0.20f),
            radiusAt: (phi, theta, t) =>
            {
                float pullBack = SmoothStep(0.20f, 0.90f, -MathF.Cos(phi)) * MathF.Exp(-MathF.Pow((theta - 0.25f) * 2.5f, 2f));
                float combGrooves = 0.0018f * MathF.Cos(phi * 14f) * SmoothStep(0.05f, 0.35f, t);
                return HeadR + 0.012f + pullBack * 0.014f + combGrooves;
            });

        // 2. Sculpted curved ponytail plume flaring out from the hair-tie at (-0.21, 0.06, 0) and tapering cleanly.
        Vector3[] spine =
        {
            new(-0.185f,  0.065f, 0f),
            new(-0.220f,  0.058f, 0f),
            new(-0.268f,  0.025f, 0f),
            new(-0.295f, -0.042f, 0f),
            new(-0.292f, -0.125f, 0f),
            new(-0.265f, -0.195f, 0f)
        };
        float[] radii = { 0.034f, 0.032f, 0.062f, 0.066f, 0.046f, 0.006f };
        AddCurvedTaperedStrand(st, spine, radii, sides: 14, fluteAmp: 0.08f, fluteCount: 6);

        return st.Commit();
    }

    private static ArrayMesh BuildTopBunMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // 1. Sleek pulled-back undercut cap.
        AddSculptedCap(
            st,
            radialSegs: 36,
            rings: 12,
            hairlineTheta: phi => StandardHairlineTheta(phi, frontMin: 0.47f, templeHeight: 0.40f, earHeight: 0.22f, napeMin: -0.14f),
            radiusAt: (phi, theta, t) =>
            {
                float combGrooves = 0.0018f * MathF.Cos(phi * 12f) * SmoothStep(0.05f, 0.35f, t);
                return HeadR + 0.011f + combGrooves;
            });

        // 2. Sculpted swirled top-knot bun seated cleanly on the upper-rear crown.
        AddSculptedBun(st, center: new Vector3(-0.088f, 0.238f, 0f), radiusXZ: 0.082f, radiusY: 0.064f);

        return st.Commit();
    }

    private static ArrayMesh BuildMohawkMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // Continuous sculpted swept-back mohawk crest arching from forehead to nape (zero stacked boxes!).
        const int archSteps = 26;
        const int profilePts = 11; // left base -> left cheek -> ridge peak -> right cheek -> right base
        Vector3[,] grid = new Vector3[archSteps, profilePts];

        // Arch runs from front theta = 0.62 rad (phi=0) over crown (theta=pi/2) to nape theta = -0.10 rad (phi=pi).
        // Parameterize angle alpha along the sagittal semicircle: alpha=0 is +X, pi/2 is +Y, pi is -X.
        const float alphaStart = 0.62f;
        const float alphaEnd = MathF.PI + 0.12f;

        for (int s = 0; s < archSteps; s++)
        {
            float u = s / (float)(archSteps - 1);
            float alpha = Mathf.Lerp(alphaStart, alphaEnd, u);

            Vector3 radial = new(MathF.Cos(alpha), MathF.Sin(alpha), 0f);
            Vector3 right = Vector3.Back; // +Z

            // Smooth tapered height envelope along the arch + subtle stylized tuft peaks along the ridge.
            float endTaper = SmoothStep(0f, 0.14f, u) * SmoothStep(1f, 0.84f, u);
            float frontEmphasis = 1.0f + 0.18f * SmoothStep(0.55f, 0.15f, u);
            float tuftRipple = 1.0f + 0.09f * MathF.Sin(u * MathF.Tau * 4.5f);
            float crestHeight = 0.084f * endTaper * frontEmphasis * tuftRipple;
            float baseHalfWidth = 0.044f * (0.35f + 0.65f * endTaper);
            float ridgeHalfWidth = 0.011f * endTaper;

            // Slight forward sweep on the crest tips.
            Vector3 forwardTangent = new(-MathF.Sin(alpha), MathF.Cos(alpha), 0f);
            float sweepOffset = -0.012f * endTaper; // sweeps slightly back along the arch

            for (int p = 0; p < profilePts; p++)
            {
                // v in [-1, +1]: -1 = left skull base, 0 = ridge peak, +1 = right skull base.
                float v = (p / (float)(profilePts - 1)) * 2f - 1f;
                float av = MathF.Abs(v);

                float h;
                float zW;
                if (av > 0.92f)
                {
                    // Tucked base rim slightly inside skull so zero floating edge.
                    h = -0.012f;
                    zW = baseHalfWidth * 0.90f;
                }
                else
                {
                    // Smooth bell/fin cross-section tapering from baseHalfWidth to narrow ridgeHalfWidth.
                    float normH = MathF.Pow(1f - av / 0.92f, 0.72f);
                    h = crestHeight * normH;
                    zW = Mathf.Lerp(ridgeHalfWidth, baseHalfWidth, MathF.Pow(av / 0.92f, 0.65f));
                }

                float signedZ = MathF.Sign(v) * zW;
                Vector3 pos = radial * (HeadR + h)
                            + right * signedZ
                            + forwardTangent * (sweepOffset * MathF.Max(0f, h / 0.084f));
                grid[s, p] = pos;
            }
        }

        EmitOpenGrid(st, grid, archSteps, profilePts, flipWinding: true);
        return st.Commit();
    }

    private static ArrayMesh BuildCurlyTopFadeMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // Clean high skin-fade perimeter opening into an organically sculpted multi-lobed curly crown dome.
        AddSculptedCap(
            st,
            radialSegs: 42,
            rings: 18,
            hairlineTheta: phi =>
            {
                float cosP = MathF.Cos(phi);
                // High fade above ears/temples, slightly lower at crown-back.
                return 0.56f - 0.08f * (1f - cosP) * 0.5f + 0.04f * MathF.Sin(phi * 5f) * 0.25f;
            },
            radiusAt: (phi, theta, t) =>
            {
                float puff = SmoothStep(0.0f, 0.30f, t);
                // Multi-frequency curly bulge clusters integrated seamlessly into one watertight shell.
                float curls =
                    0.016f * MathF.Pow(0.5f + 0.5f * MathF.Sin(phi * 5f + theta * 4.5f), 1.4f) +
                    0.012f * MathF.Pow(0.5f + 0.5f * MathF.Cos(phi * 8f - theta * 7.0f), 1.4f) +
                    0.007f * MathF.Sin(phi * 11f + theta * 9.0f);
                return HeadR + 0.008f + puff * (0.044f + curls);
            },
            offsetAt: (phi, theta, t) =>
            {
                float puff = SmoothStep(0.0f, 0.35f, t);
                return new Vector3(0.006f * puff, 0.028f * puff, 0f);
            });

        return st.Commit();
    }

    private static ArrayMesh BuildLongSweptMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // Single continuous medium-long swept footballer hair: parted forehead flowing smoothly back over the
        // ears and draping down past the nape in softly fluted layered locks.
        AddSculptedCap(
            st,
            radialSegs: 40,
            rings: 20,
            hairlineTheta: phi =>
            {
                float cosP = MathF.Cos(phi); // +1 front, -1 back
                float backMask = SmoothStep(0.45f, -0.55f, cosP);
                // Front clears GazeCue cleanly (0.46 rad), sides sweep past ears (-0.30), back drapes to collar (-0.64)
                // with soft layered lock scallops along the bottom hem.
                float hemScallop = 0.055f * MathF.Sin(phi * 7f) * backMask;
                return Mathf.Lerp(0.46f, -0.62f, backMask) + hemScallop;
            },
            radiusAt: (phi, theta, t) =>
            {
                float cosP = MathF.Cos(phi);
                float backMask = SmoothStep(0.35f, -0.45f, cosP);
                float lowerDrape = SmoothStep(0.45f, 0.04f, t) * backMask;

                // Soft vertical fluted lock ridges flowing down the sides and back.
                float locks = 0.0075f * MathF.Cos(phi * 9f) * SmoothStep(0.0f, 0.25f, t) * (0.35f + 0.65f * backMask);
                float crownFull = SmoothStep(0.35f, 1.05f, theta) * 0.020f;
                float flareOut = lowerDrape * 0.032f;

                return HeadR + 0.015f + crownFull + flareOut + locks;
            },
            offsetAt: (phi, theta, t) =>
            {
                float cosP = MathF.Cos(phi);
                float backMask = SmoothStep(0.30f, -0.50f, cosP);
                float lowerDrape = SmoothStep(0.40f, 0.02f, t) * backMask;
                // Gentle backward flow so the draped hem clears the neck collar cleanly.
                return new Vector3(-0.024f * lowerDrape, 0.008f * SmoothStep(0.4f, 1.0f, t), 0f);
            });

        return st.Commit();
    }

    private static ArrayMesh BuildDreadsBraidsMesh()
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // 1. Tight sculpted braided crown cap with subtle braided ridges.
        AddSculptedCap(
            st,
            radialSegs: 36,
            rings: 12,
            hairlineTheta: phi => StandardHairlineTheta(phi, frontMin: 0.48f, templeHeight: 0.40f, earHeight: 0.20f, napeMin: -0.18f),
            radiusAt: (phi, theta, t) =>
            {
                float braidRidge = 0.0045f * MathF.Cos(phi * 10f) * SmoothStep(0.10f, 0.45f, t);
                return HeadR + 0.012f + braidRidge;
            });

        // 2. 10 sculpted curved, draping dreadlocks fanning gracefully from the crown around sides and back.
        float[] azimuths =
        {
            -1.35f, -1.68f, -2.05f, -2.42f, -2.82f,
             1.35f,  1.68f,  2.05f,  2.42f,  2.82f
        };

        for (int d = 0; d < azimuths.Length; d++)
        {
            float phi = azimuths[d];
            float cosP = MathF.Cos(phi);
            float sinP = MathF.Sin(phi);
            float sideSpread = 1f - MathF.Abs(cosP); // higher on sides, lower in back
            float lengthScale = 0.92f + 0.14f * ((d % 3) * 0.5f);

            Vector3 radial = new(cosP, 0f, sinP);
            Vector3[] spine =
            {
                radial * 0.065f + new Vector3(-0.015f, 0.208f, 0f),
                radial * 0.165f + new Vector3(-0.010f, 0.165f, 0f),
                radial * 0.228f + new Vector3( 0.000f, 0.070f, 0f),
                radial * (0.242f + 0.014f * sideSpread) + new Vector3(-0.012f, -0.045f * lengthScale, 0f),
                radial * (0.236f + 0.018f * sideSpread) + new Vector3(-0.022f, -0.145f * lengthScale, 0f),
                radial * (0.224f + 0.014f * sideSpread) + new Vector3(-0.026f, -0.200f * lengthScale, 0f)
            };
            float[] radii = { 0.022f, 0.027f, 0.026f, 0.025f, 0.022f, 0.010f };
            AddCurvedTaperedStrand(st, spine, radii, sides: 8, fluteAmp: 0.06f, fluteCount: 3);
        }

        return st.Commit();
    }

    // =========================================================================================
    // Core Sculpted Surface Primitives (Guaranteed Outward Winding + Smooth Normals)
    // =========================================================================================

    private static float StandardHairlineTheta(
        float phi,
        float frontMin,
        float templeHeight,
        float earHeight,
        float napeMin)
    {
        float ap = MathF.Abs(WrapPi(phi)); // 0 = front, pi/2 = ear, pi = nape
        if (ap < 0.72f)
        {
            // Forehead -> subtle temple contour
            float u = ap / 0.72f;
            float rec = 0.035f * MathF.Sin(u * MathF.PI); // subtle natural temple curve
            return Mathf.Lerp(frontMin, templeHeight, SmoothStep(0f, 1f, u)) + rec;
        }
        if (ap < 1.65f)
        {
            // Temple -> above/behind ear
            float u = (ap - 0.72f) / (1.65f - 0.72f);
            return Mathf.Lerp(templeHeight, earHeight, SmoothStep(0f, 1f, u));
        }
        else
        {
            // Behind ear -> nape of the neck
            float u = (ap - 1.65f) / (MathF.PI - 1.65f);
            return Mathf.Lerp(earHeight, napeMin, SmoothStep(0f, 1f, u));
        }
    }

    /// <summary>
    /// Generates a watertight sculpted spherical-coordinate hair cap shell with a tucked inner bevel rim
    /// beneath <see cref="HeadR"/> so the hair-to-skin hairline is always razor-clean with zero zig-zag.
    /// </summary>
    private static void AddSculptedCap(
        SurfaceTool st,
        int radialSegs,
        int rings,
        Func<float, float> hairlineTheta,
        Func<float, float, float, float> radiusAt,
        Func<float, float, float, Vector3>? offsetAt = null)
    {
        // Row 0 = tucked inner rim inside skull; Row 1 = rounded hairline edge; Rows 2..rings-1 = sculpted shell to crown.
        int totalRows = rings + 2;
        Vector3[,] grid = new Vector3[radialSegs, totalRows];

        for (int i = 0; i < radialSegs; i++)
        {
            float phi = (i / (float)radialSegs) * MathF.Tau;
            float thMin = hairlineTheta(phi);
            float thMax = MathF.PI * 0.5f - 0.01f;

            // Row 0: tucked cleanly inside the head sphere right at the hairline curve.
            grid[i, 0] = Dir(phi, thMin + 0.025f) * (HeadR - 0.015f);

            // Row 1: rounded bevel lip emerging just outside the skull.
            float rEdge = radiusAt(phi, thMin, 0f);
            Vector3 offEdge = offsetAt is not null ? offsetAt(phi, thMin, 0f) : Vector3.Zero;
            grid[i, 1] = Dir(phi, thMin) * Mathf.Lerp(HeadR + 0.002f, rEdge, 0.65f) + offEdge * 0.35f;

            // Rows 2..totalRows-1: main sculpted outer hair shell up to crown pole.
            for (int r = 0; r < rings; r++)
            {
                float t = (r + 1) / (float)rings; // (0..1]
                // Ease slightly denser rings near hairline and crown.
                float theta = Mathf.Lerp(thMin + 0.03f, thMax, t);
                float rad = radiusAt(phi, theta, t);
                Vector3 off = offsetAt is not null ? offsetAt(phi, theta, t) : Vector3.Zero;
                grid[i, r + 2] = Dir(phi, theta) * rad + off;
            }
        }

        // Snap the very top row to a single shared crown apex so there is never a pinhole.
        Vector3 apex = Vector3.Zero;
        for (int i = 0; i < radialSegs; i++) apex += grid[i, totalRows - 1];
        apex /= radialSegs;
        for (int i = 0; i < radialSegs; i++) grid[i, totalRows - 1] = apex;

        EmitClosedGrid(st, grid, radialSegs, totalRows);
    }

    /// <summary>
    /// Builds a sculpted lower-face facial-hair shell (stubble, goatee, or full beard) with tucked beveled
    /// rims on all four borders so it sits smoothly against the skin with zero polygon zig-zag.
    /// </summary>
    private static ArrayMesh BuildFacialPatchMesh(
        float maxPhi,
        float topThetaCenter,
        float topThetaSideDrop,
        float botThetaCenter,
        float botThetaSideRise,
        float thicknessBase,
        float chinProtrusion,
        float chinDrop)
    {
        const int uSegs = 22;
        const int vSegs = 12;
        int cols = uSegs + 2; // col 0 and cols-1 are tucked left/right edges
        int rows = vSegs + 2; // row 0 and rows-1 are tucked bottom/top edges

        Vector3[,] grid = new Vector3[cols, rows];

        for (int c = 0; c < cols; c++)
        {
            bool edgeLeft = c == 0;
            bool edgeRight = c == cols - 1;
            float u = edgeLeft ? 0f : (edgeRight ? 1f : (c - 1) / (float)(uSegs - 1));
            float signedU = u * 2f - 1f; // -1..+1
            float absU = MathF.Abs(signedU);
            float phi = signedU * maxPhi;

            float thTop = topThetaCenter - topThetaSideDrop * absU * absU;
            float thBot = botThetaCenter + botThetaSideRise * absU * absU;

            for (int r = 0; r < rows; r++)
            {
                bool edgeBot = r == 0;
                bool edgeTop = r == rows - 1;
                float v = edgeBot ? 0f : (edgeTop ? 1f : (r - 1) / (float)(vSegs - 1));

                float theta = Mathf.Lerp(thBot, thTop, v);
                bool isBorder = edgeLeft || edgeRight || edgeBot || edgeTop;

                float rad;
                Vector3 extra = Vector3.Zero;
                if (isBorder)
                {
                    rad = HeadR - 0.012f;
                }
                else
                {
                    // Soft beveled rise away from all 4 borders.
                    float edgeFadeU = SmoothStep(0f, 0.18f, u) * SmoothStep(1f, 0.82f, u);
                    float edgeFadeV = SmoothStep(0f, 0.18f, v) * SmoothStep(1f, 0.82f, v);
                    float mask = MathF.Sqrt(edgeFadeU * edgeFadeV);

                    float centerBias = 1f - absU * absU;
                    float lowerBias = 1f - v;
                    rad = HeadR + 0.004f + (thicknessBase + chinProtrusion * 0.35f * centerBias * lowerBias) * mask;
                    extra = new Vector3(
                        chinProtrusion * centerBias * lowerBias * mask,
                        -chinDrop * centerBias * lowerBias * mask,
                        0f);
                }

                grid[c, r] = Dir(phi, theta) * rad + extra;
            }
        }

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        EmitOpenGrid(st, grid, cols, rows, flipWinding: false);
        return st.Commit();
    }

    private static void AddSpikeStrand(
        SurfaceTool st,
        Vector3 rootDir,
        Vector3 tipOffset,
        Vector3 bend,
        float baseR)
    {
        Vector3 p0 = rootDir * (HeadR - 0.008f);
        Vector3 pEnd = rootDir * (HeadR + 0.012f) + tipOffset;
        Vector3 pMid = (p0 + pEnd) * 0.5f + bend;

        Vector3[] spine = new Vector3[5];
        float[] radii = { baseR * 1.05f, baseR * 0.92f, baseR * 0.66f, baseR * 0.34f, 0.003f };
        for (int k = 0; k < 5; k++)
        {
            float t = k / 4f;
            float inv = 1f - t;
            // Quadratic Bezier curve for an organic gelled hair sweep.
            spine[k] = inv * inv * p0 + 2f * inv * t * pMid + t * t * pEnd;
        }

        AddCurvedTaperedStrand(st, spine, radii, sides: 8, fluteAmp: 0f, fluteCount: 0);
    }

    /// <summary>
    /// Lofts a smooth, curved, tapered 3D tube along <paramref name="spine"/> using parallel-transport
    /// frames so curved spikes, ponytails, and dreadlocks have zero twist kinks and outward-facing normals.
    /// </summary>
    private static void AddCurvedTaperedStrand(
        SurfaceTool st,
        Vector3[] spine,
        float[] radii,
        int sides,
        float fluteAmp,
        int fluteCount)
    {
        int count = spine.Length;
        Vector3[,] ring = new Vector3[sides, count];

        Vector3 prevTangent = (spine[1] - spine[0]).Normalized();
        Vector3 refUp = MathF.Abs(prevTangent.Y) < 0.9f ? Vector3.Up : Vector3.Right;
        Vector3 frameN = prevTangent.Cross(refUp).Normalized();
        Vector3 frameB = prevTangent.Cross(frameN).Normalized();

        for (int k = 0; k < count; k++)
        {
            Vector3 tangent = k == 0
                ? (spine[1] - spine[0]).Normalized()
                : k == count - 1
                    ? (spine[count - 1] - spine[count - 2]).Normalized()
                    : (spine[k + 1] - spine[k - 1]).Normalized();

            if (k > 0)
            {
                // Parallel-transport frameN along tangent change to prevent twist artifacts.
                frameN = (frameN - tangent * frameN.Dot(tangent));
                if (frameN.LengthSquared() < 1e-6f)
                    frameN = tangent.Cross(MathF.Abs(tangent.Y) < 0.9f ? Vector3.Up : Vector3.Right);
                frameN = frameN.Normalized();
                frameB = tangent.Cross(frameN).Normalized();
            }

            float rBase = radii[k];
            for (int i = 0; i < sides; i++)
            {
                float ang = (i / (float)sides) * MathF.Tau;
                float flute = fluteCount > 0 ? 1f + fluteAmp * MathF.Cos(ang * fluteCount) : 1f;
                float r = rBase * flute;
                Vector3 radial = frameN * MathF.Cos(ang) + frameB * MathF.Sin(ang);
                ring[i, k] = spine[k] + radial * r;
            }
        }

        // Verify winding sign against outward radial direction of first ring.
        Vector3 sampleOut = (ring[0, 1] - spine[1]).Normalized();
        Vector3 sampleN = (ring[1, 1] - ring[0, 0]).Cross(ring[1, 0] - ring[0, 0]);
        bool flip = sampleN.Dot(sampleOut) < 0f;

        EmitClosedGrid(st, ring, sides, count, flipWinding: flip);

        // Cap tip cleanly.
        Vector3 tip = spine[count - 1];
        Vector3 tipDir = (spine[count - 1] - spine[count - 2]).Normalized();
        for (int i = 0; i < sides; i++)
        {
            int next = (i + 1) % sides;
            Vector3 a = ring[i, count - 1];
            Vector3 b = ring[next, count - 1];
            Vector3 triN = (tip - a).Cross(b - a);
            if (triN.Dot(tipDir) >= 0f)
                EmitTri(st, a, b, tip, tipDir);
            else
                EmitTri(st, a, tip, b, tipDir);
        }
    }

    private static void AddSculptedBun(SurfaceTool st, Vector3 center, float radiusXZ, float radiusY)
    {
        const int segs = 20;
        const int rings = 11;
        Vector3[,] grid = new Vector3[segs, rings];

        for (int i = 0; i < segs; i++)
        {
            float phi = (i / (float)segs) * MathF.Tau;
            float cosP = MathF.Cos(phi);
            float sinP = MathF.Sin(phi);

            for (int j = 0; j < rings; j++)
            {
                float v = j / (float)(rings - 1);
                float theta = Mathf.Lerp(-MathF.PI * 0.44f, MathF.PI * 0.49f, v);
                float cosT = MathF.Cos(theta);
                float sinT = MathF.Sin(theta);

                // Soft twisted-knot swirl ribbing.
                float swirl = 1f + 0.065f * MathF.Sin(phi * 5f + theta * 3.5f) * cosT;
                grid[i, j] = center + new Vector3(
                    cosP * cosT * radiusXZ * swirl,
                    sinT * radiusY * swirl,
                    sinP * cosT * radiusXZ * swirl);
            }
        }

        // Collapse top pole cleanly.
        Vector3 topPole = center + new Vector3(0f, radiusY, 0f);
        for (int i = 0; i < segs; i++) grid[i, rings - 1] = topPole;

        EmitClosedGrid(st, grid, segs, rings);
    }

    private static void AddTorusBand(SurfaceTool st, float majorRadius, float minorRadius, int majorSegs, int minorSegs)
    {
        Vector3[,] grid = new Vector3[majorSegs, minorSegs + 1];
        for (int i = 0; i < majorSegs; i++)
        {
            float u = (i / (float)majorSegs) * MathF.Tau;
            float cosU = MathF.Cos(u);
            float sinU = MathF.Sin(u);
            for (int j = 0; j <= minorSegs; j++)
            {
                float v = (j / (float)minorSegs) * MathF.Tau;
                float r = majorRadius + minorRadius * MathF.Cos(v);
                grid[i, j] = new Vector3(cosU * r, minorRadius * MathF.Sin(v), sinU * r);
            }
        }

        EmitClosedGrid(st, grid, majorSegs, minorSegs + 1, flipWinding: false);
    }

    // =========================================================================================
    // Structured Grid Emission with Seamless Analytical Smooth Normals
    // =========================================================================================

    private static void EmitClosedGrid(SurfaceTool st, Vector3[,] grid, int radialSegs, int rows, bool flipWinding = false)
    {
        Vector3[,] normals = ComputeGridNormals(grid, radialSegs, rows, wrapCols: true, flipWinding);

        for (int j = 0; j < rows - 1; j++)
        {
            for (int i = 0; i < radialSegs; i++)
            {
                int next = (i + 1) % radialSegs;
                EmitSmoothQuad(
                    st,
                    grid[i, j], grid[next, j], grid[next, j + 1], grid[i, j + 1],
                    normals[i, j], normals[next, j], normals[next, j + 1], normals[i, j + 1],
                    flipWinding);
            }
        }
    }

    private static void EmitOpenGrid(SurfaceTool st, Vector3[,] grid, int cols, int rows, bool flipWinding = false)
    {
        Vector3[,] normals = ComputeGridNormals(grid, cols, rows, wrapCols: false, flipWinding);

        for (int j = 0; j < rows - 1; j++)
        {
            for (int i = 0; i < cols - 1; i++)
            {
                EmitSmoothQuad(
                    st,
                    grid[i, j], grid[i + 1, j], grid[i + 1, j + 1], grid[i, j + 1],
                    normals[i, j], normals[i + 1, j], normals[i + 1, j + 1], normals[i, j + 1],
                    flipWinding);
            }
        }
    }

    private static Vector3[,] ComputeGridNormals(
        Vector3[,] grid,
        int cols,
        int rows,
        bool wrapCols,
        bool flipWinding)
    {
        Vector3[,] normals = new Vector3[cols, rows];
        float sign = flipWinding ? -1f : 1f;

        for (int i = 0; i < cols; i++)
        {
            int iPrev = wrapCols ? (i - 1 + cols) % cols : Math.Max(0, i - 1);
            int iNext = wrapCols ? (i + 1) % cols : Math.Min(cols - 1, i + 1);

            for (int j = 0; j < rows; j++)
            {
                int jPrev = Math.Max(0, j - 1);
                int jNext = Math.Min(rows - 1, j + 1);

                Vector3 dCol = grid[iNext, j] - grid[iPrev, j];
                Vector3 dRow = grid[i, jNext] - grid[i, jPrev];
                Vector3 n = dRow.Cross(dCol) * sign;

                float lenSq = n.LengthSquared();
                if (lenSq > 1e-10f)
                {
                    normals[i, j] = n / MathF.Sqrt(lenSq);
                }
                else
                {
                    // Pole/degenerate vertex fallback: point radially outward from origin.
                    Vector3 fallback = grid[i, j];
                    normals[i, j] = fallback.LengthSquared() > 1e-8f ? fallback.Normalized() : Vector3.Up;
                }
            }
        }

        // Smooth pole ring normal cleanly if top row collapsed to a single apex.
        if (wrapCols && rows >= 2 && grid[0, rows - 1].DistanceSquaredTo(grid[cols / 2, rows - 1]) < 1e-7f)
        {
            Vector3 avg = Vector3.Zero;
            for (int i = 0; i < cols; i++) avg += normals[i, rows - 2];
            Vector3 apexNormal = avg.LengthSquared() > 1e-8f ? avg.Normalized() : Vector3.Up;
            for (int i = 0; i < cols; i++) normals[i, rows - 1] = apexNormal;
        }

        return normals;
    }

    private static void EmitSmoothQuad(
        SurfaceTool st,
        Vector3 p00, Vector3 p01, Vector3 p11, Vector3 p10,
        Vector3 n00, Vector3 n01, Vector3 n11, Vector3 n10,
        bool flipWinding = false)
    {
        if (!flipWinding)
        {
            EmitV(st, p00, n00);
            EmitV(st, p01, n01);
            EmitV(st, p11, n11);

            EmitV(st, p00, n00);
            EmitV(st, p11, n11);
            EmitV(st, p10, n10);
        }
        else
        {
            EmitV(st, p00, n00);
            EmitV(st, p11, n11);
            EmitV(st, p01, n01);

            EmitV(st, p00, n00);
            EmitV(st, p10, n10);
            EmitV(st, p11, n11);
        }
    }

    private static void EmitV(SurfaceTool st, Vector3 pos, Vector3 normal)
    {
        st.SetNormal(normal);
        st.AddVertex(pos);
    }

    private static void EmitTri(SurfaceTool st, Vector3 a, Vector3 b, Vector3 c, Vector3 normal)
    {
        st.SetNormal(normal);
        st.AddVertex(a);
        st.SetNormal(normal);
        st.AddVertex(b);
        st.SetNormal(normal);
        st.AddVertex(c);
    }

    // =========================================================================================
    // Math Helpers
    // =========================================================================================

    private static Vector3 Dir(float phi, float theta)
    {
        float cosT = MathF.Cos(theta);
        return new Vector3(cosT * MathF.Cos(phi), MathF.Sin(theta), cosT * MathF.Sin(phi));
    }

    private static float SmoothStep(float edge0, float edge1, float x)
    {
        float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float WrapPi(float angle)
    {
        angle %= MathF.Tau;
        if (angle > MathF.PI) angle -= MathF.Tau;
        if (angle < -MathF.PI) angle += MathF.Tau;
        return angle;
    }
}
