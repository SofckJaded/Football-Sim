using System;
using FootballSim.Presentation;
using Godot;

namespace FootballSim.GodotClient.Visuals;

/// <summary>
/// Pure-C# procedural <see cref="ArrayMesh"/> builders for the Stage V2 athletic footballer silhouette.
/// All meshes are constructed once per <see cref="PlayerRigFactory"/> and shared across all rigs in a match
/// or training session — zero external 3D assets, zero per-frame allocations.
///
/// <para>
/// Coordinate convention (matches <see cref="RigDimensions"/>):
/// <c>+X</c> = forward (chest), <c>+Y</c> = up, <c>+Z</c> = player's right side.
/// Cylindrical UV convention (matches <see cref="KitTextureBaker"/>):
/// <c>U = 0.25</c> = center back (<c>-X</c>), <c>U = 0.75</c> = center front (<c>+X</c>),
/// <c>U = 0.822</c> = player's left chest (heart side, <c>-Z</c>), <c>V = 0.0</c> = collar, <c>V = 1.0</c> = waist hem.
/// </para>
/// </summary>
internal static class ProceduralPlayerMeshes
{
    private const int TorsoRadialSegments = 32;
    private const int PelvisRadialSegments = 24;

    private readonly record struct TorsoRing(float Y, float Rx, float Rz, float V);

    /// <summary>
    /// Builds the sculpted, V-tapered elliptical athletic torso mesh in <c>TorsoPivot</c>-local space
    /// (<c>Y = 0</c> corresponds to <see cref="RigDimensions.WaistHeight"/>).
    /// Includes a rounded shoulder dome and a short neck collar stub so head tilts never expose a gap,
    /// with seamless analytical normals across the <c>U = 0 / 1</c> side seam.
    /// </summary>
    public static ArrayMesh BuildTorsoMesh()
    {
        float yBottom = RigDimensions.TorsoBottomY - RigDimensions.WaistHeight;       // -0.05
        float yTop = RigDimensions.TorsoTopY - RigDimensions.WaistHeight;             // +0.74
        float yNeckTop = RigDimensions.NeckCollarTopY - RigDimensions.WaistHeight;    // +0.82

        float waistX = RigDimensions.WaistHalfDepth;       // 0.128
        float waistZ = RigDimensions.WaistHalfWidth;       // 0.185
        float chestX = RigDimensions.ChestHalfDepth;       // 0.152
        float shoulderZ = RigDimensions.ShoulderHalfWidth; // 0.255
        float neckR = RigDimensions.NeckCollarRadius;      // 0.082

        // Bottom-to-top ring profile (V runs 1.0 at hem down to 0.0 at neck collar).
        // Main jersey body spans V = 0.94..0.10 so KitTextureBaker's hem trim (>0.94),
        // chest crest (0.31), back surname (0.275), back number (0.575), and collar (<0.08)
        // align cleanly with zero polar pinching.
        TorsoRing[] rings =
        {
            // Bottom cap tuck (closes underside inside shorts pelvis)
            new(yBottom,          waistX * 0.65f,     waistZ * 0.65f,     1.00f),
            // Waist hem band
            new(yBottom + 0.01f,  waistX,             waistZ,             0.98f),
            new(yBottom + 0.055f, waistX * 1.01f,     waistZ * 1.02f,     0.93f),
            // Lower torso / obliques
            new(yBottom + 0.18f,  waistX * 1.06f,     waistZ * 1.09f,     0.78f),
            // Mid ribcage
            new(yBottom + 0.34f,  chestX * 0.96f,     waistZ * 1.22f,     0.58f),
            // Full chest / upper back
            new(yBottom + 0.50f,  chestX,             shoulderZ * 0.96f,  0.38f),
            // Broad shoulder line
            new(yBottom + 0.64f,  chestX * 0.95f,     shoulderZ,          0.20f),
            // Upper trapezius / shoulder slope
            new(yBottom + 0.72f,  chestX * 0.78f,     shoulderZ * 0.84f,  0.11f),
            // Shoulder dome into collar base
            new(yTop,             neckR * 1.25f,      neckR * 1.45f,      0.075f),
            // Neck collar ring
            new(yTop + 0.035f,    neckR * 1.02f,      neckR * 1.04f,      0.04f),
            // Neck collar top (tucked inside bottom of head sphere)
            new(yNeckTop,         neckR * 0.94f,      neckR * 0.94f,      0.00f),
        };

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // Precompute per-ring vertical slope for smooth analytical outward normals.
        int ringCount = rings.Length;
        float[] slopeX = new float[ringCount];
        float[] slopeZ = new float[ringCount];
        for (int r = 0; r < ringCount; r++)
        {
            int rPrev = Math.Max(0, r - 1);
            int rNext = Math.Min(ringCount - 1, r + 1);
            float dy = MathF.Max(1e-4f, rings[rNext].Y - rings[rPrev].Y);
            slopeX[r] = (rings[rNext].Rx - rings[rPrev].Rx) / dy;
            slopeZ[r] = (rings[rNext].Rz - rings[rPrev].Rz) / dy;
        }

        // Emit side quads between consecutive rings.
        for (int r = 0; r < ringCount - 1; r++)
        {
            TorsoRing a = rings[r];
            TorsoRing b = rings[r + 1];

            for (int i = 0; i < TorsoRadialSegments; i++)
            {
                float u0 = i / (float)TorsoRadialSegments;
                float u1 = (i + 1) / (float)TorsoRadialSegments;

                Vector3 p00 = EvalRingPoint(a, u0);
                Vector3 p01 = EvalRingPoint(a, u1);
                Vector3 p10 = EvalRingPoint(b, u0);
                Vector3 p11 = EvalRingPoint(b, u1);

                Vector3 n00 = EvalRingNormal(a, slopeX[r], slopeZ[r], u0);
                Vector3 n01 = EvalRingNormal(a, slopeX[r], slopeZ[r], u1);
                Vector3 n10 = EvalRingNormal(b, slopeX[r + 1], slopeZ[r + 1], u0);
                Vector3 n11 = EvalRingNormal(b, slopeX[r + 1], slopeZ[r + 1], u1);

                // Clockwise winding when viewed from outside (+X front: u0->u1 goes left-to-right).
                EmitVertex(st, p00, n00, new Vector2(u0, a.V));
                EmitVertex(st, p10, n10, new Vector2(u0, b.V));
                EmitVertex(st, p11, n11, new Vector2(u1, b.V));

                EmitVertex(st, p00, n00, new Vector2(u0, a.V));
                EmitVertex(st, p11, n11, new Vector2(u1, b.V));
                EmitVertex(st, p01, n01, new Vector2(u1, a.V));
            }
        }

        // Cap the neck top and bottom tuck so the mesh is watertight.
        TorsoRing topRing = rings[ringCount - 1];
        Vector3 topCenter = new(0f, topRing.Y, 0f);
        for (int i = 0; i < TorsoRadialSegments; i++)
        {
            float u0 = i / (float)TorsoRadialSegments;
            float u1 = (i + 1) / (float)TorsoRadialSegments;
            EmitVertex(st, EvalRingPoint(topRing, u0), Vector3.Up, new Vector2(u0, 0f));
            EmitVertex(st, topCenter, Vector3.Up, new Vector2(0.5f, 0f));
            EmitVertex(st, EvalRingPoint(topRing, u1), Vector3.Up, new Vector2(u1, 0f));
        }

        TorsoRing botRing = rings[0];
        Vector3 botCenter = new(0f, botRing.Y, 0f);
        for (int i = 0; i < TorsoRadialSegments; i++)
        {
            float u0 = i / (float)TorsoRadialSegments;
            float u1 = (i + 1) / (float)TorsoRadialSegments;
            EmitVertex(st, EvalRingPoint(botRing, u0), Vector3.Down, new Vector2(u0, 1f));
            EmitVertex(st, EvalRingPoint(botRing, u1), Vector3.Down, new Vector2(u1, 1f));
            EmitVertex(st, botCenter, Vector3.Down, new Vector2(0.5f, 1f));
        }

        return st.Commit();
    }

    /// <summary>
    /// Builds the elliptical shorts pelvis block in <c>LowerPivot</c>-local space, bridging cleanly
    /// from the torso waist down to the left/right hip sockets.
    /// </summary>
    public static ArrayMesh BuildShortsPelvisMesh()
    {
        float yTop = RigDimensions.ShortsTopY;       // 0.74
        float yBot = RigDimensions.ShortsBottomY;    // 0.54
        float waistX = RigDimensions.WaistHalfDepth * 1.04f;
        float waistZ = RigDimensions.WaistHalfWidth * 1.04f;
        float hipX = RigDimensions.WaistHalfDepth * 1.14f;
        float hipZ = RigDimensions.WaistHalfWidth * 1.15f;

        TorsoRing[] rings =
        {
            new(yBot,                    hipX * 0.92f, hipZ * 0.94f, 1.0f),
            new(yBot + 0.04f,            hipX,         hipZ,         0.75f),
            new((yTop + yBot) * 0.5f,    hipX * 0.99f, hipZ * 0.98f, 0.45f),
            new(yTop,                    waistX,       waistZ,       0.0f),
        };

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        for (int r = 0; r < rings.Length - 1; r++)
        {
            TorsoRing a = rings[r];
            TorsoRing b = rings[r + 1];
            for (int i = 0; i < PelvisRadialSegments; i++)
            {
                float u0 = i / (float)PelvisRadialSegments;
                float u1 = (i + 1) / (float)PelvisRadialSegments;

                Vector3 p00 = EvalRingPoint(a, u0);
                Vector3 p01 = EvalRingPoint(a, u1);
                Vector3 p10 = EvalRingPoint(b, u0);
                Vector3 p11 = EvalRingPoint(b, u1);

                Vector3 n00 = EvalRingNormal(a, 0f, 0f, u0);
                Vector3 n01 = EvalRingNormal(a, 0f, 0f, u1);
                Vector3 n10 = EvalRingNormal(b, 0f, 0f, u0);
                Vector3 n11 = EvalRingNormal(b, 0f, 0f, u1);

                EmitVertex(st, p00, n00, new Vector2(u0, a.V));
                EmitVertex(st, p10, n10, new Vector2(u0, b.V));
                EmitVertex(st, p11, n11, new Vector2(u1, b.V));

                EmitVertex(st, p00, n00, new Vector2(u0, a.V));
                EmitVertex(st, p11, n11, new Vector2(u1, b.V));
                EmitVertex(st, p01, n01, new Vector2(u1, a.V));
            }
        }

        // Top and bottom caps
        TorsoRing top = rings[^1];
        Vector3 topCenter = new(0f, top.Y, 0f);
        for (int i = 0; i < PelvisRadialSegments; i++)
        {
            float u0 = i / (float)PelvisRadialSegments;
            float u1 = (i + 1) / (float)PelvisRadialSegments;
            EmitVertex(st, EvalRingPoint(top, u0), Vector3.Up, new Vector2(u0, 0f));
            EmitVertex(st, topCenter, Vector3.Up, new Vector2(0.5f, 0f));
            EmitVertex(st, EvalRingPoint(top, u1), Vector3.Up, new Vector2(u1, 0f));
        }

        TorsoRing bot = rings[0];
        Vector3 botCenter = new(0f, bot.Y, 0f);
        for (int i = 0; i < PelvisRadialSegments; i++)
        {
            float u0 = i / (float)PelvisRadialSegments;
            float u1 = (i + 1) / (float)PelvisRadialSegments;
            EmitVertex(st, EvalRingPoint(bot, u0), Vector3.Down, new Vector2(u0, 1f));
            EmitVertex(st, EvalRingPoint(bot, u1), Vector3.Down, new Vector2(u1, 1f));
            EmitVertex(st, botCenter, Vector3.Down, new Vector2(0.5f, 1f));
        }

        return st.Commit();
    }

    /// <summary>
    /// Builds a sculpted, low-profile athletic football boot pointing along <c>+X</c> with a rounded
    /// toe box, tapered midfoot, and ankle collar. Centered around the foot rest origin.
    /// </summary>
    public static ArrayMesh BuildBootMesh()
    {
        // Build a 5-slice lofted boot along X from heel (-0.095) to rounded toe (+0.155).
        const int segs = 14;
        (float x, float yCenter, float ry, float rz)[] slices =
        {
            (-0.095f,  0.008f, 0.036f, 0.044f), // Heel back
            (-0.055f,  0.006f, 0.052f, 0.056f), // Heel / ankle cup
            ( 0.025f, -0.004f, 0.048f, 0.058f), // Midfoot / instep
            ( 0.105f, -0.012f, 0.036f, 0.054f), // Forefoot / toe box
            ( 0.155f, -0.018f, 0.020f, 0.032f), // Rounded toe tip
        };

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        for (int s = 0; s < slices.Length - 1; s++)
        {
            var a = slices[s];
            var b = slices[s + 1];
            for (int i = 0; i < segs; i++)
            {
                float t0 = (i / (float)segs) * MathF.Tau;
                float t1 = ((i + 1) / (float)segs) * MathF.Tau;

                Vector3 p00 = EvalBootPoint(a.x, a.yCenter, a.ry, a.rz, t0);
                Vector3 p01 = EvalBootPoint(a.x, a.yCenter, a.ry, a.rz, t1);
                Vector3 p10 = EvalBootPoint(b.x, b.yCenter, b.ry, b.rz, t0);
                Vector3 p11 = EvalBootPoint(b.x, b.yCenter, b.ry, b.rz, t1);

                // Clockwise when viewed from outside (+Z: +X is right, +Y is up).
                st.AddVertex(p00);
                st.AddVertex(p01);
                st.AddVertex(p11);

                st.AddVertex(p00);
                st.AddVertex(p11);
                st.AddVertex(p10);
            }
        }

        // Heel cap (-X, viewer looking +X: +Z is right, +Y is up => clockwise is t1 -> t0 -> center)
        var heel = slices[0];
        Vector3 heelCenter = new(heel.x - 0.010f, heel.yCenter, 0f);
        for (int i = 0; i < segs; i++)
        {
            float t0 = (i / (float)segs) * MathF.Tau;
            float t1 = ((i + 1) / (float)segs) * MathF.Tau;
            st.AddVertex(EvalBootPoint(heel.x, heel.yCenter, heel.ry, heel.rz, t1));
            st.AddVertex(EvalBootPoint(heel.x, heel.yCenter, heel.ry, heel.rz, t0));
            st.AddVertex(heelCenter);
        }

        // Toe cap (+X, viewer looking -X: +Z is left, +Y is up => clockwise is t0 -> t1 -> center)
        var toe = slices[^1];
        Vector3 toeCenter = new(toe.x + 0.012f, toe.yCenter, 0f);
        for (int i = 0; i < segs; i++)
        {
            float t0 = (i / (float)segs) * MathF.Tau;
            float t1 = ((i + 1) / (float)segs) * MathF.Tau;
            st.AddVertex(EvalBootPoint(toe.x, toe.yCenter, toe.ry, toe.rz, t0));
            st.AddVertex(EvalBootPoint(toe.x, toe.yCenter, toe.ry, toe.rz, t1));
            st.AddVertex(toeCenter);
        }

        st.GenerateNormals();
        return st.Commit();
    }

    /// <summary>
    /// Builds a clean, low-profile ground facing chevron pointing along <c>+X</c>, tucked right on the
    /// front edge of the human selection ring so the locked human player has an unmistakable facing cue
    /// without cluttering AI players with floor bars.
    /// </summary>
    public static ArrayMesh BuildFacingChevronMesh()
    {
        const float yBot = 0f;
        const float yTop = 0.028f;
        // Tip sits slightly forward of HumanRingRadius (0.68 m); base wings hug the ring edge.
        Vector3 tipTop = new(0.24f, yTop, 0f);
        Vector3 leftTop = new(-0.06f, yTop, -0.17f);
        Vector3 rightTop = new(-0.06f, yTop, 0.17f);
        Vector3 notchTop = new(0.03f, yTop, 0f);

        Vector3 tipBot = new(tipTop.X, yBot, tipTop.Z);
        Vector3 leftBot = new(leftTop.X, yBot, leftTop.Z);
        Vector3 rightBot = new(rightTop.X, yBot, rightTop.Z);
        Vector3 notchBot = new(notchTop.X, yBot, notchTop.Z);

        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);

        // Top face (clockwise when viewed from +Y above: tip -> right -> notch, tip -> notch -> left)
        EmitTri(st, tipTop, rightTop, notchTop, Vector3.Up);
        EmitTri(st, tipTop, notchTop, leftTop, Vector3.Up);

        // Outer side walls
        EmitQuad(st, leftBot, leftTop, tipTop, tipBot);
        EmitQuad(st, tipBot, tipTop, rightTop, rightBot);
        EmitQuad(st, rightBot, rightTop, notchTop, notchBot);
        EmitQuad(st, notchBot, notchTop, leftTop, leftBot);

        return st.Commit();
    }

    private static Vector3 EvalRingPoint(in TorsoRing ring, float u)
    {
        float angle = u * MathF.Tau;
        float x = -MathF.Sin(angle) * ring.Rx;
        float z = -MathF.Cos(angle) * ring.Rz;
        return new Vector3(x, ring.Y, z);
    }

    private static Vector3 EvalRingNormal(in TorsoRing ring, float slopeX, float slopeZ, float u)
    {
        float angle = u * MathF.Tau;
        float sin = MathF.Sin(angle);
        float cos = MathF.Cos(angle);

        // Outward normal of an ellipse (x/Rx)^2 + (z/Rz)^2 = 1 is proportional to (-sin/Rx, 0, -cos/Rz).
        float nx = -sin / MathF.Max(1e-4f, ring.Rx);
        float nz = -cos / MathF.Max(1e-4f, ring.Rz);
        float horizLen = MathF.Sqrt(nx * nx + nz * nz);
        float drDy = sin * sin * slopeX + cos * cos * slopeZ;
        float ny = -drDy * horizLen;

        Vector3 n = new(nx, ny, nz);
        float lenSq = n.LengthSquared();
        return lenSq > 1e-8f ? n / MathF.Sqrt(lenSq) : Vector3.Right;
    }

    private static Vector3 EvalBootPoint(float x, float yCenter, float ry, float rz, float theta)
    {
        // Flatten the sole slightly on the underside so the cleat sits planted on the turf.
        float sin = MathF.Sin(theta);
        float cos = MathF.Cos(theta);
        float y = yCenter + (sin < 0f ? sin * ry * 0.72f : sin * ry);
        float z = cos * rz;
        return new Vector3(x, y, z);
    }

    private static void EmitVertex(SurfaceTool st, Vector3 pos, Vector3 normal, Vector2 uv)
    {
        st.SetNormal(normal);
        st.SetUV(uv);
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

    private static void EmitQuad(SurfaceTool st, Vector3 b0, Vector3 t0, Vector3 t1, Vector3 b1)
    {
        // Outward normal for clockwise winding (b0 -> t0 -> t1): (t1 - b0) x (t0 - b0).
        Vector3 n = (t1 - b0).Cross(t0 - b0).Normalized();
        EmitTri(st, b0, t0, t1, n);
        EmitTri(st, b0, t1, b1, n);
    }
}
