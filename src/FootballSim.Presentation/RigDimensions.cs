using System.Numerics;

namespace FootballSim.Presentation;

/// <summary>
/// Neutral (rest pose) dimensions of the primitive footballer rig, in metres. One source of truth for
/// both the Godot mesh factory and the pose solver, so a mesh can never drift away from the numbers the
/// dynamics are tuned against.
///
/// The coordinate convention is the player-root frame verified against the pre-existing renderer
/// (<c>yaw = Atan2(-FacingXZ.Y, FacingXZ.X)</c>):
/// <list type="bullet">
/// <item><description><c>+X</c> = forward (facing direction)</description></item>
/// <item><description><c>+Y</c> = up</description></item>
/// <item><description><c>+Z</c> = the player's right side</description></item>
/// </list>
/// Right-handed rotations therefore mean: <c>+RotZ</c> leans BACKWARD, <c>+RotX</c> banks RIGHT,
/// <c>+RotY</c> twists LEFT.
/// </summary>
public static class RigDimensions
{
    // --- Pivots -------------------------------------------------------------------------------
    /// <summary>Waist height: the <c>TorsoPivot</c> hinge above the player root.</summary>
    public const float WaistHeight = 0.72f;

    /// <summary>Neck height relative to the torso pivot (world Y at rest = 1.68 m).</summary>
    public const float NeckHeight = 0.96f;

    /// <summary>Rest height of the ground shadow disc.</summary>
    public const float ShadowHeight = 0.015f;

    /// <summary>Rest height of the flat facing tick.</summary>
    public const float DirPointerHeight = 0.04f;

    /// <summary>Rest height of the locked-human ring.</summary>
    public const float HumanRingHeight = 0.02f;

    // --- Core body meshes ---------------------------------------------------------------------
    public const float ShortsCenterY = 0.36f;
    public const float ShortsTopRadius = 0.28f;
    public const float ShortsBottomRadius = 0.22f;
    public const float ShortsHeight = 0.72f;

    public const float TorsoCenterY = 1.05f;
    public const float TorsoRadius = 0.32f;
    public const float TorsoHeight = 0.92f;

    public const float HeadCenterY = 1.68f;
    public const float HeadRadius = 0.20f;
    public const float HeadHeight = 0.40f;

    // --- Upgraded athletic silhouette (Stage V2) ----------------------------------------------
    // Torso: elliptical V-tapered cross-section (Z = left/right width, X = chest/back depth).
    /// <summary>Half-width across the shoulders along ±Z.</summary>
    public const float ShoulderHalfWidth = 0.255f;

    /// <summary>Half-depth front-to-back across the chest along ±X.</summary>
    public const float ChestHalfDepth = 0.152f;

    /// <summary>Half-width across the waist hem along ±Z.</summary>
    public const float WaistHalfWidth = 0.185f;

    /// <summary>Half-depth front-to-back at the waist hem along ±X.</summary>
    public const float WaistHalfDepth = 0.128f;

    /// <summary>Bottom Y of the athletic torso mesh (overlaps shorts top slightly so leans never gap).</summary>
    public const float TorsoBottomY = 0.67f;

    /// <summary>Top of the athletic torso shoulder dome (below the neck collar stub).</summary>
    public const float TorsoTopY = 1.46f;

    /// <summary>Top Y of the short neck collar stub bridging into the head sphere.</summary>
    public const float NeckCollarTopY = 1.54f;

    /// <summary>Radius of the short neck collar stub.</summary>
    public const float NeckCollarRadius = 0.082f;

    // Shoulders, sleeves & upper-arm stubs (relative to player root; subtract WaistHeight for TorsoPivot).
    /// <summary>World-Y rest height of the shoulder socket pivot.</summary>
    public const float ShoulderSocketY = 1.335f;

    /// <summary>Sideways offset (±Z) of each shoulder socket from the torso centre line.</summary>
    public const float ShoulderSocketSideOffset = 0.215f;

    /// <summary>Upper radius of the jersey sleeve cap.</summary>
    public const float SleeveRadiusTop = 0.080f;

    /// <summary>Lower radius of the jersey sleeve cuff.</summary>
    public const float SleeveRadiusBottom = 0.066f;

    /// <summary>Short-sleeve length along the upper arm axis.</summary>
    public const float SleeveLengthShort = 0.21f;

    /// <summary>Long-sleeve length along the arm axis (used by V3 sleeve-length variety).</summary>
    public const float SleeveLengthLong = 0.42f;

    /// <summary>Radius of the exposed upper-arm skin stub below a short sleeve.</summary>
    public const float UpperArmRadius = 0.055f;

    /// <summary>Length of the exposed upper-arm skin stub reaching toward the hand.</summary>
    public const float UpperArmLength = 0.16f;

    // Fixed-length 2-bone arm IK dimensions (Stage V2 Option A: Shoulder -> Elbow -> Wrist/Hand).
    /// <summary>Fixed upper-arm bone length from shoulder socket to elbow joint.</summary>
    public const float UpperArmBoneLength = 0.245f;

    /// <summary>Fixed forearm bone length from elbow joint to wrist/hand centre.</summary>
    public const float ForearmBoneLength = 0.235f;

    /// <summary>Radius of the rounded elbow joint sphere bridging upper arm and forearm.</summary>
    public const float ElbowJointRadius = 0.050f;

    /// <summary>Top/bottom radii of the tapered forearm segment.</summary>
    public const float ForearmRadiusTop = 0.050f;
    public const float ForearmRadiusBottom = 0.040f;

    /// <summary>Natural relaxed left-hand target in <c>TorsoPivot</c> space for athletic 2-bone arm IK.</summary>
    public static readonly Vector3 AthleticLeftHandRest = new(0.07f, 0.175f, -0.265f);

    /// <summary>Natural relaxed right-hand target in <c>TorsoPivot</c> space for athletic 2-bone arm IK.</summary>
    public static readonly Vector3 AthleticRightHandRest = new(0.07f, 0.175f, 0.265f);

    // Split lower body: pelvis shorts block + articulated hip-pivoted legs (thigh cuff, knee, sock, boot).
    /// <summary>Top Y of the sculpted shorts pelvis block.</summary>
    public const float ShortsTopY = 0.74f;

    /// <summary>Bottom Y of the sculpted shorts pelvis block.</summary>
    public const float ShortsBottomY = 0.54f;

    /// <summary>World-Y height of the left/right hip pivot joints under <c>LowerPivot</c>.</summary>
    public const float HipPivotY = 0.58f;

    /// <summary>Sideways offset (±Z) of each hip pivot from the centre line.</summary>
    public const float HipSideOffset = 0.112f;

    /// <summary>Top Y of the team-colored sock cylinder (world rest Y, just below the knee).</summary>
    public const float SockTopY = 0.34f;

    /// <summary>Height of the contrasting sock turnover band at the top of the sock.</summary>
    public const float SockBandHeight = 0.045f;

    /// <summary>Bottom Y of the sock cylinder where it meets the boot collar.</summary>
    public const float SockBottomY = 0.10f;

    /// <summary>Length of the shorts thigh cuff hanging from each hip pivot.</summary>
    public const float ShortsThighLength = 0.16f;

    /// <summary>Radius of the shorts thigh cuff.</summary>
    public const float ShortsThighRadius = 0.106f;

    /// <summary>Radius of the exposed knee / lower-thigh skin segment.</summary>
    public const float LegSkinRadius = 0.074f;

    /// <summary>Top/bottom radii of the tapered sock cylinder.</summary>
    public const float SockTopRadius = 0.073f;
    public const float SockBottomRadius = 0.056f;

    /// <summary>Effective leg length from hip pivot to boot centre used to convert foot swing into hip angle.</summary>
    public const float LegSwingLength = HipPivotY - BootCenterY;

    // Fixed-length 2-bone leg IK dimensions (Stage V2 Option A: Hip -> Knee -> Ankle -> Boot).
    /// <summary>Fixed thigh bone length from hip socket to knee joint.</summary>
    public const float ThighBoneLength = 0.265f;

    /// <summary>Fixed shin bone length from knee joint to ankle pivot.</summary>
    public const float ShinBoneLength = 0.255f;

    /// <summary>Radius of the rounded knee joint sphere bridging thigh and shin.</summary>
    public const float KneeJointRadius = 0.072f;

    /// <summary>Rest height of the ankle pivot above the turf (gives a subtle athletic knee softness at rest).</summary>
    public const float AnkleRestY = 0.068f;

    // --- Optional micro-parts -----------------------------------------------------------------
    /// <summary>Boot centre height above the turf.</summary>
    public const float BootCenterY = 0.075f;

    /// <summary>Sideways offset of each boot from the centre line.</summary>
    public const float BootSideOffset = 0.15f;

    /// <summary>Forward offset of each boot (feet point forward).</summary>
    public const float BootForwardOffset = 0.06f;

    public const float BootLength = 0.24f;
    public const float BootWidth = 0.13f;
    public const float BootHeight = 0.11f;

    /// <summary>Rest sideways offset of a hand / glove from the torso centre line.</summary>
    public const float HandSideOffset = 0.38f;

    /// <summary>Rest height of a hand / glove above the torso pivot.</summary>
    public const float HandCenterY = 1.02f - WaistHeight;

    /// <summary>Rest forward offset of a hand / glove.</summary>
    public const float HandForwardOffset = 0.05f;

    public const float OutfielderHandRadius = 0.075f;
    public const float KeeperGloveRadius = 0.11f;

    /// <summary>Forward/down offset of the gaze cue (sleek brow/visor bar) on the head sphere.</summary>
    public const float GazeCueForwardOffset = 0.172f;
    public const float GazeCueRise = 0.032f;
    public const float GazeCueLength = 0.068f;
    public const float GazeCueWidth = 0.115f;
    public const float GazeCueHeight = 0.042f;

    /// <summary>Radius of the flat ground shadow disc at rest.</summary>
    public const float ShadowRadius = 0.42f;

    /// <summary>Outer radius of the locked-human ring.</summary>
    public const float HumanRingRadius = 0.68f;

    // --- Derived rest positions used by the solver --------------------------------------------
    /// <summary>Rest local position of the left boot relative to the lower pivot.</summary>
    public static readonly Vector3 LeftFootRest = new(BootForwardOffset, BootCenterY, -BootSideOffset);

    /// <summary>Rest local position of the right boot relative to the lower pivot.</summary>
    public static readonly Vector3 RightFootRest = new(BootForwardOffset, BootCenterY, BootSideOffset);

    /// <summary>Rest local position of the left hand relative to the torso pivot.</summary>
    public static readonly Vector3 LeftHandRest = new(HandForwardOffset, HandCenterY, -HandSideOffset);

    /// <summary>Rest local position of the right hand relative to the torso pivot.</summary>
    public static readonly Vector3 RightHandRest = new(HandForwardOffset, HandCenterY, HandSideOffset);

    /// <summary>Rest local position of the head mesh relative to the head pivot (centred).</summary>
    public static readonly Vector3 HeadRest = Vector3.Zero;
}
