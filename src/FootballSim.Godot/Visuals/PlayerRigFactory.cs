using System;
using Godot;
using FootballSim.Core;
using FootballSim.GodotClient.Ui;
using FootballSim.Locomotion;
using FootballSim.Presentation;
using FootballSim.Tactics;
using NVector3 = System.Numerics.Vector3;

namespace FootballSim.GodotClient.Visuals;

/// <summary>
/// Resolves concise tactical position abbreviations (<c>GK</c>, <c>RB</c>, <c>RCB</c>, <c>LCB</c>, <c>LB</c>,
/// <c>CDM</c>, <c>RCM</c>, <c>LCM</c>, <c>CAM</c>, <c>RW</c>, <c>LW</c>, <c>ST</c>) from a player's role and
/// normalized formation slot so every model and debug readout uses the same vocabulary.
/// </summary>
public static class PlayerPositionCodes
{
    public static string ForPlayer(FootballerState player, TeamFormation? formation = null, int teamSize = 11)
    {
        if (player.Role == TacticalRole.Goalkeeper) return "GK";

        float normX;
        float normZ;
        if (formation is not null && formation.TryGet(player.Id, out NominalSlot slot))
        {
            normX = slot.NormX;
            normZ = slot.NormZ;
        }
        else
        {
            (_, normX, normZ) = TeamTacticalCoordinator.GetFormationRoleAndSlot(player.ShirtNumber, teamSize);
        }

        return FromRoleAndSlot(player.Role, normX, normZ, player.ShirtNumber);
    }

    public static string FromRoleAndSlot(TacticalRole role, float normX, float normZ, int shirtNumber = 0)
    {
        return role switch
        {
            TacticalRole.Goalkeeper => "GK",
            TacticalRole.CenterBack => normZ > 0.05f ? "RCB" : normZ < -0.05f ? "LCB" : "CB",
            TacticalRole.FullBack => normZ > 0.05f ? "RB" : normZ < -0.05f ? "LB" : "FB",
            TacticalRole.DefensiveMidfielder => normZ > 0.12f ? "RDM" : normZ < -0.12f ? "LDM" : "CDM",
            TacticalRole.CentralMidfielder => shirtNumber == 10 || normX >= 0.18f
                ? "CAM"
                : normZ > 0.08f ? "RCM" : normZ < -0.08f ? "LCM" : "CM",
            TacticalRole.Winger => normZ > 0.05f ? "RW" : normZ < -0.05f ? "LW" : "W",
            TacticalRole.Striker => normZ > 0.12f ? "RS" : normZ < -0.12f ? "LS" : "ST",
            _ => role.ToString().ToUpperInvariant()
        };
    }
}

/// <summary>
/// Builds <see cref="PlayerVisualRig"/> instances and owns the resources they share.
///
/// <para>
/// WHY a factory: the match scene and free training each used to carry their own copy of the flat four-mesh
/// player builder, so a silhouette tweak had to be made twice and the neutral dimensions could drift apart.
/// This type is the one place where a rig is assembled. Materials and meshes that carry no per-player state
/// are built once in the constructor and shared by every rig; only the ground-shadow material is duplicated
/// per rig because its alpha is animated independently by the pose.
/// </para>
/// </summary>
public sealed class PlayerRigFactory
{
    // Wall-clock/GPU state is built once per factory, not once per player: 22 players share the same
    // material and mesh resources, so the renderer allocates a handful of resources per match rather than
    // a couple of hundred, and one factory instance is cheap to create in both scenes.

    // Stage V4 broadcast-readable height scaling constants (relative to 1.82 m neutral baseline).
    public const float HeightVisualExaggeration = 1.35f;
    public const float HeightVisualScaleMin = 0.84f;
    public const float HeightVisualScaleMax = 1.22f;
    public const float HeightVisualXzRetention = 0.35f;

    // --- Shared non-kit colours ------------------------------------------------------------------------
    private static readonly Color DirPointerColor = new(0.95f, 0.95f, 0.95f);
    private static readonly Color KeeperGloveColor = new(0.98f, 0.85f, 0.15f);
    private static readonly Color HumanRingColor = new(0.0f, 0.95f, 1.0f);
    private static readonly Color HumanRingEmissionColor = new(0.0f, 0.85f, 1.0f);
    private static readonly Color GazeCueColor = new(0.10f, 0.08f, 0.07f);
    private static readonly Color HomeBadgeColor = new(0.56f, 0.84f, 1.00f);
    private static readonly Color AwayBadgeColor = new(1.00f, 0.62f, 0.58f);
    private static readonly Color CaptainArmbandColor = new(0.98f, 0.88f, 0.12f);

    // Stage V3 lighting-calibrated shared palettes (pre-built once per factory)
    private static readonly Color[] SkinPaletteColors =
    {
        new(0.93f, 0.80f, 0.70f), // 0: Light porcelain
        new(0.89f, 0.73f, 0.60f), // 1: Fair warm
        new(0.82f, 0.65f, 0.50f), // 2: Olive / Mediterranean
        new(0.73f, 0.54f, 0.39f), // 3: Warm tan
        new(0.58f, 0.40f, 0.27f), // 4: Medium brown
        new(0.43f, 0.28f, 0.19f), // 5: Rich brown
        new(0.30f, 0.20f, 0.14f)  // 6: Deep ebony (calibrated above shadow crush)
    };

    private static readonly Color[] HairPaletteColors =
    {
        new(0.10f, 0.10f, 0.12f), // 0: Jet black
        new(0.21f, 0.14f, 0.09f), // 1: Dark brown
        new(0.38f, 0.23f, 0.13f), // 2: Chestnut brown
        new(0.54f, 0.39f, 0.24f), // 3: Light brown
        new(0.82f, 0.69f, 0.40f), // 4: Blonde
        new(0.68f, 0.30f, 0.14f), // 5: Ginger / auburn
        new(0.64f, 0.65f, 0.68f)  // 6: Grey / salt-and-pepper
    };

    private static readonly Color[] BootPaletteColors =
    {
        new(0.09f, 0.09f, 0.11f), // 0: Classic black
        new(0.93f, 0.94f, 0.96f), // 1: Crisp white
        new(0.84f, 0.14f, 0.18f), // 2: Crimson red
        new(0.78f, 0.94f, 0.14f), // 3: Volt yellow-green
        new(0.12f, 0.78f, 0.95f), // 4: Electric cyan
        new(0.96f, 0.42f, 0.08f)  // 5: Royal orange
    };

    /// <summary>
    /// Resting alpha of the ground shadow. The pose's <c>ShadowAlpha</c> is a 0..1 multiplier on top of it,
    /// so a planted player shows the same 0.55 disc as the pre-existing ball shadow and only lifting off
    /// the turf fades it out.
    /// </summary>
    private const float ShadowRestAlpha = 0.55f;

    // Decoration dimensions that the body-dimension source of truth deliberately does not own: the facing
    // tick and the ring are pre-existing marker art, not anatomy.
    private const float ShadowDiscThickness = 0.01f;
    private const float HumanRingThickness = 0.03f;
    private const float DirPointerForwardOffset = 0.42f;
    private const float DirPointerLength = 0.45f;
    private const float DirPointerThickness = 0.04f;
    private const float DirPointerWidth = 0.14f;

    private readonly struct TeamStripMaterials
    {
        public StandardMaterial3D Shorts { get; init; }
        public StandardMaterial3D Sleeve { get; init; }
        public StandardMaterial3D Trim { get; init; }
        public StandardMaterial3D Socks { get; init; }
        public StandardMaterial3D SocksTurnover { get; init; }
        public StandardMaterial3D HeadbandPrimary { get; init; }
        public StandardMaterial3D HeadbandSecondary { get; init; }
    }

    private readonly MatchKitAssignment _kits;
    private readonly byte[] _homeOutfieldBasePixels;
    private readonly byte[] _awayOutfieldBasePixels;
    private readonly byte[] _homeKeeperBasePixels;
    private readonly byte[] _awayKeeperBasePixels;

    private readonly TeamStripMaterials _homeOutfieldMaterials;
    private readonly TeamStripMaterials _awayOutfieldMaterials;
    private readonly TeamStripMaterials _homeKeeperMaterials;
    private readonly TeamStripMaterials _awayKeeperMaterials;
    private readonly StandardMaterial3D _dirPointerMaterial;
    private readonly StandardMaterial3D _humanChevronMaterial;
    private readonly StandardMaterial3D[] _skinMaterials;
    private readonly StandardMaterial3D[] _hairMaterials;
    private readonly StandardMaterial3D[] _bootMaterials;
    private readonly StandardMaterial3D _headbandWhiteMaterial;
    private readonly StandardMaterial3D _headbandBlackMaterial;
    private readonly StandardMaterial3D _captainArmbandMaterial;
    private readonly StandardMaterial3D _keeperGloves;
    private readonly StandardMaterial3D _humanRing;
    private readonly StandardMaterial3D _gazeCue;
    private readonly StandardMaterial3D _shadowBase;

    // Shared legacy 4-piece meshes (kept for StrictFourPiece / A-B comparisons)
    private readonly CylinderMesh _shadowMesh;
    private readonly CylinderMesh _humanRingMesh;
    private readonly BoxMesh _dirPointerMesh;
    private readonly CylinderMesh _shortsMesh;
    private readonly BoxMesh _bootMesh;
    private readonly CapsuleMesh _torsoMesh;
    private readonly SphereMesh _outfielderHandMesh;
    private readonly SphereMesh _keeperGloveMesh;
    private readonly SphereMesh _headMesh;
    private readonly BoxMesh _gazeCueMesh;

    // Shared Stage V2 athletic silhouette meshes (built once per factory)
    private readonly ArrayMesh _athleticTorsoMesh;
    private readonly ArrayMesh _shortsPelvisMesh;
    private readonly ArrayMesh _athleticBootMesh;
    private readonly ArrayMesh _facingChevronMesh;
    private readonly SphereMesh _hipCapMesh;
    private readonly CylinderMesh _shortsThighMesh;
    private readonly CylinderMesh _kneeSkinMesh;
    private readonly SphereMesh _kneeJointMesh;
    private readonly CylinderMesh _sockBandMesh;
    private readonly CylinderMesh _sockMesh;
    private readonly SphereMesh _shoulderCapMesh;
    private readonly CylinderMesh _sleeveShortMesh;
    private readonly CylinderMesh _sleeveCuffMesh;
    private readonly CylinderMesh _upperArmMesh;
    private readonly SphereMesh _elbowJointMesh;
    private readonly CylinderMesh _forearmMesh;

    // Shared Stage V3 sculpted hairstyle, facial-hair, headband & long-sleeve meshes (built once per factory)
    private readonly ArrayMesh?[] _hairMeshes;
    private readonly ArrayMesh?[] _facialHairMeshes;
    private readonly ArrayMesh _hairTieMesh;
    private readonly ArrayMesh _headbandMesh;
    private readonly CylinderMesh _sleeveLongUpperMesh;
    private readonly CylinderMesh _sleeveLongForearmMesh;
    private readonly CylinderMesh _wristCuffMesh;
    private readonly CylinderMesh _captainArmbandMesh;

    /// <summary>Resolved clash-free outfield and goalkeeper kits for the active match or training session.</summary>
    public MatchKitAssignment Kits => _kits;

    /// <summary>
    /// Pre-builds every shared material, mesh, and team crest image. Called once per scene (the
    /// <c>PlayerVisualManager</c> owns one factory) and again only when a scene reloads, never per player.
    /// </summary>
    public PlayerRigFactory(MatchClubIdentity? clubIdentity = null)
    {
        MatchClubIdentity identity = clubIdentity ?? MatchClubIdentity.Generic();
        bool homeIsGeneric = identity.HomeClubId == QuickMatchWorld.GenericClubId;
        bool awayIsGeneric = identity.AwayClubId == QuickMatchWorld.GenericClubId;

        _kits = ClubKitGenerator.ResolveMatchKits(
            homeClubId: homeIsGeneric ? -1 : identity.HomeClubId,
            homeName: identity.HomeName,
            homePrimary: KitTextureBaker.FromGodotColor(identity.HomePrimary),
            homeSecondary: KitTextureBaker.FromGodotColor(identity.HomeSecondary),
            awayClubId: awayIsGeneric ? -2 : identity.AwayClubId,
            awayName: identity.AwayName,
            awayPrimary: KitTextureBaker.FromGodotColor(identity.AwayPrimary),
            awaySecondary: KitTextureBaker.FromGodotColor(identity.AwaySecondary),
            homeChoice: identity.HomeKitMode,
            awayChoice: identity.AwayKitMode);

        Image? homeCrestImage = LoadCrestImage(
            homeIsGeneric, isAway: false,
            identity.HomeClubId, identity.HomeName, identity.HomeShortCode,
            identity.HomePrimary, identity.HomeSecondary);
        Image? awayCrestImage = LoadCrestImage(
            awayIsGeneric, isAway: true,
            identity.AwayClubId, identity.AwayName, identity.AwayShortCode,
            identity.AwayPrimary, identity.AwaySecondary);

        // Pre-bake shared 1024x512 team base layers once per match (pattern + trim + 256px area-filtered
        // crest + back panel), so per-player baking only copies the buffer and stamps surname + number.
        _homeOutfieldBasePixels = KitTextureBaker.BakeTeamBasePixels(_kits.HomeOutfield, homeCrestImage);
        _awayOutfieldBasePixels = KitTextureBaker.BakeTeamBasePixels(_kits.AwayOutfield, awayCrestImage);
        _homeKeeperBasePixels = KitTextureBaker.BakeTeamBasePixels(_kits.HomeGoalkeeper, homeCrestImage);
        _awayKeeperBasePixels = KitTextureBaker.BakeTeamBasePixels(_kits.AwayGoalkeeper, awayCrestImage);

        _homeOutfieldMaterials = CreateStripMaterials(_kits.HomeOutfield);
        _awayOutfieldMaterials = CreateStripMaterials(_kits.AwayOutfield);
        _homeKeeperMaterials = CreateStripMaterials(_kits.HomeGoalkeeper);
        _awayKeeperMaterials = CreateStripMaterials(_kits.AwayGoalkeeper);
        _dirPointerMaterial = CreateSolidMaterial(DirPointerColor);
        _humanChevronMaterial = new StandardMaterial3D
        {
            AlbedoColor = new Color(0.82f, 0.98f, 1.0f),
            EmissionEnabled = true,
            Emission = HumanRingEmissionColor,
            EmissionEnergyMultiplier = 1.15f
        };
        _skinMaterials = new StandardMaterial3D[SkinPaletteColors.Length];
        for (int i = 0; i < SkinPaletteColors.Length; i++)
            _skinMaterials[i] = CreateSolidMaterial(SkinPaletteColors[i], roughness: 0.72f);

        _hairMaterials = new StandardMaterial3D[HairPaletteColors.Length];
        for (int i = 0; i < HairPaletteColors.Length; i++)
            _hairMaterials[i] = CreateSolidMaterial(HairPaletteColors[i], roughness: 0.86f);

        _bootMaterials = new StandardMaterial3D[BootPaletteColors.Length];
        for (int i = 0; i < BootPaletteColors.Length; i++)
            _bootMaterials[i] = CreateSolidMaterial(BootPaletteColors[i], roughness: 0.38f);

        _headbandWhiteMaterial = CreateSolidMaterial(new Color(0.94f, 0.95f, 0.97f), roughness: 0.80f);
        _headbandBlackMaterial = CreateSolidMaterial(new Color(0.11f, 0.12f, 0.14f), roughness: 0.80f);
        _captainArmbandMaterial = new StandardMaterial3D
        {
            AlbedoColor = CaptainArmbandColor,
            Roughness = 0.65f,
            EmissionEnabled = true,
            Emission = CaptainArmbandColor,
            EmissionEnergyMultiplier = 0.18f
        };
        _gazeCue = CreateSolidMaterial(GazeCueColor, roughness: 0.65f);

        // Bright gloves are the keeper's main readability cue from the broadcast height, so they glow a
        // little rather than relying on albedo alone under the pitch lighting.
        _keeperGloves = new StandardMaterial3D
        {
            AlbedoColor = KeeperGloveColor,
            EmissionEnabled = true,
            Emission = KeeperGloveColor,
            EmissionEnergyMultiplier = 0.35f
        };

        _humanRing = new StandardMaterial3D
        {
            AlbedoColor = HumanRingColor,
            EmissionEnabled = true,
            Emission = HumanRingEmissionColor,
            EmissionEnergyMultiplier = 1.5f
        };

        // One shared definition; each rig duplicates it because only the alpha is per-player animated.
        _shadowBase = new StandardMaterial3D
        {
            AlbedoColor = new Color(0f, 0f, 0f, ShadowRestAlpha),
            Transparency = BaseMaterial3D.TransparencyEnum.Alpha
        };

        _shadowMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.ShadowRadius,
            BottomRadius = RigDimensions.ShadowRadius,
            Height = ShadowDiscThickness
        };
        _humanRingMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.HumanRingRadius,
            BottomRadius = RigDimensions.HumanRingRadius,
            Height = HumanRingThickness
        };
        _dirPointerMesh = new BoxMesh
        {
            Size = new Vector3(DirPointerLength, DirPointerThickness, DirPointerWidth)
        };
        _shortsMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.ShortsTopRadius,
            BottomRadius = RigDimensions.ShortsBottomRadius,
            Height = RigDimensions.ShortsHeight
        };
        _bootMesh = new BoxMesh
        {
            Size = new Vector3(RigDimensions.BootLength, RigDimensions.BootHeight, RigDimensions.BootWidth)
        };
        _torsoMesh = new CapsuleMesh
        {
            Radius = RigDimensions.TorsoRadius,
            Height = RigDimensions.TorsoHeight
        };
        _outfielderHandMesh = new SphereMesh
        {
            Radius = RigDimensions.OutfielderHandRadius,
            Height = RigDimensions.OutfielderHandRadius * 2f
        };
        _keeperGloveMesh = new SphereMesh
        {
            Radius = RigDimensions.KeeperGloveRadius,
            Height = RigDimensions.KeeperGloveRadius * 2f
        };
        _headMesh = new SphereMesh
        {
            Radius = RigDimensions.HeadRadius,
            Height = RigDimensions.HeadHeight,
            RadialSegments = 24,
            Rings = 14
        };
        _gazeCueMesh = new BoxMesh
        {
            Size = new Vector3(RigDimensions.GazeCueLength, RigDimensions.GazeCueHeight, RigDimensions.GazeCueWidth)
        };

        // --- Stage V2 athletic procedural meshes (shared across all rigs) ------------------------------
        _athleticTorsoMesh = ProceduralPlayerMeshes.BuildTorsoMesh();
        _shortsPelvisMesh = ProceduralPlayerMeshes.BuildShortsPelvisMesh();
        _athleticBootMesh = ProceduralPlayerMeshes.BuildBootMesh();
        _facingChevronMesh = ProceduralPlayerMeshes.BuildFacingChevronMesh();

        _hipCapMesh = new SphereMesh
        {
            Radius = RigDimensions.ShortsThighRadius * 0.99f,
            Height = RigDimensions.ShortsThighRadius * 1.98f,
            RadialSegments = 14,
            Rings = 8
        };
        _shortsThighMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.ShortsThighRadius,
            BottomRadius = RigDimensions.ShortsThighRadius * 0.90f,
            Height = 0.165f,
            RadialSegments = 16
        };
        _kneeSkinMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.LegSkinRadius * 1.06f,
            BottomRadius = RigDimensions.KneeJointRadius,
            Height = 0.125f,
            RadialSegments = 14
        };
        _kneeJointMesh = new SphereMesh
        {
            Radius = RigDimensions.KneeJointRadius,
            Height = RigDimensions.KneeJointRadius * 2f,
            RadialSegments = 14,
            Rings = 8
        };
        _sockBandMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.SockTopRadius + 0.004f,
            BottomRadius = RigDimensions.SockTopRadius + 0.002f,
            Height = RigDimensions.SockBandHeight,
            RadialSegments = 14
        };
        _sockMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.SockTopRadius,
            BottomRadius = RigDimensions.SockBottomRadius,
            Height = 0.205f,
            RadialSegments = 14
        };
        _shoulderCapMesh = new SphereMesh
        {
            Radius = RigDimensions.SleeveRadiusTop,
            Height = RigDimensions.SleeveRadiusTop * 2f,
            RadialSegments = 14,
            Rings = 8
        };
        _sleeveShortMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.SleeveRadiusTop,
            BottomRadius = RigDimensions.SleeveRadiusBottom,
            Height = 0.170f,
            RadialSegments = 14
        };
        _sleeveCuffMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.SleeveRadiusBottom + 0.003f,
            BottomRadius = RigDimensions.SleeveRadiusBottom + 0.003f,
            Height = 0.024f,
            RadialSegments = 14
        };
        _upperArmMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.UpperArmRadius * 1.04f,
            BottomRadius = RigDimensions.ElbowJointRadius,
            Height = 0.098f,
            RadialSegments = 12
        };
        _elbowJointMesh = new SphereMesh
        {
            Radius = RigDimensions.ElbowJointRadius,
            Height = RigDimensions.ElbowJointRadius * 2f,
            RadialSegments = 12,
            Rings = 8
        };
        _forearmMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.ForearmRadiusTop,
            BottomRadius = RigDimensions.ForearmRadiusBottom,
            Height = RigDimensions.ForearmBoneLength,
            RadialSegments = 12
        };

        // --- Stage V3 sculpted ArrayMesh hairstyles, facial hair, headband & long sleeves --------------
        _hairMeshes = new ArrayMesh?[PlayerAppearanceProfile.HairstyleCount];
        for (int i = 0; i < PlayerAppearanceProfile.HairstyleCount; i++)
        {
            _hairMeshes[i] = ProceduralHairMeshes.BuildHairMesh((Hairstyle)i);
        }

        _facialHairMeshes = new ArrayMesh?[PlayerAppearanceProfile.FacialHairStyleCount];
        for (int i = 0; i < PlayerAppearanceProfile.FacialHairStyleCount; i++)
        {
            _facialHairMeshes[i] = ProceduralHairMeshes.BuildFacialHairMesh((FacialHairStyle)i);
        }

        _hairTieMesh = ProceduralHairMeshes.BuildHairTieMesh();
        _headbandMesh = ProceduralHairMeshes.BuildHeadbandMesh();
        _sleeveLongUpperMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.SleeveRadiusTop,
            BottomRadius = RigDimensions.ElbowJointRadius + 0.004f,
            Height = RigDimensions.UpperArmBoneLength,
            RadialSegments = 14
        };
        _sleeveLongForearmMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.ForearmRadiusTop + 0.004f,
            BottomRadius = RigDimensions.ForearmRadiusBottom + 0.004f,
            Height = RigDimensions.ForearmBoneLength - 0.025f,
            RadialSegments = 12
        };
        _wristCuffMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.ForearmRadiusBottom + 0.006f,
            BottomRadius = RigDimensions.ForearmRadiusBottom + 0.006f,
            Height = 0.024f,
            RadialSegments = 12
        };
        _captainArmbandMesh = new CylinderMesh
        {
            TopRadius = RigDimensions.SleeveRadiusBottom + 0.006f,
            BottomRadius = RigDimensions.SleeveRadiusBottom + 0.006f,
            Height = 0.042f,
            RadialSegments = 14
        };
    }

    /// <summary>
    /// Builds one fully parented rig for a participant. The style is baked in: a part that is toggled off is
    /// simply not created, and <see cref="PlayerVisualRig.ApplyPose"/> null-guards it for the rig's lifetime.
    /// </summary>
    /// <param name="player">The simulated footballer whose team, role and id decide the kit and rig name.</param>
    /// <param name="isHuman">True for the locked human player, who gets the ground ring when the style allows it.</param>
    /// <param name="style">Which optional micro-parts to build.</param>
    public PlayerVisualRig Create(
        FootballerState player,
        bool isHuman,
        PlayerVisualStyle style,
        PlayerVisualDescriptor? descriptor = null)
    {
        bool isKeeper = player.Role == TacticalRole.Goalkeeper;
        bool isHome = player.Team == TeamId.Home;
        PlayerVisualDescriptor desc = descriptor ?? PlayerVisualDescriptor.FromState(player);
        PlayerAppearanceProfile appearance = desc.AppearanceOverride ?? PlayerAppearanceProfile.FromSeed(
            seed: desc.VisualSeed,
            age: desc.Age,
            strength01: desc.Strength01,
            agility01: desc.Agility01,
            isKeeper: isKeeper,
            isCaptain: desc.IsCaptain);

        StandardMaterial3D skinMaterial = _skinMaterials[Math.Clamp(appearance.SkinToneIndex, 0, _skinMaterials.Length - 1)];
        StandardMaterial3D hairMaterial = _hairMaterials[Math.Clamp(appearance.HairColorIndex, 0, _hairMaterials.Length - 1)];
        StandardMaterial3D bootMaterial = _bootMaterials[Math.Clamp(appearance.BootColorIndex, 0, _bootMaterials.Length - 1)];
        float buildWidth = style.UseAthleticSilhouette ? appearance.BuildWidthScale : 1f;
        float limbThickness = 1f + (buildWidth - 1f) * 0.5f;
        float hipSideZ = RigDimensions.HipSideOffset * buildWidth;
        float shoulderSideZ = RigDimensions.ShoulderSocketSideOffset * buildWidth;
        float shoulderLocalY = RigDimensions.ShoulderSocketY - RigDimensions.WaistHeight;

        ClubKitRecipe kitRecipe = isHome
            ? (isKeeper ? _kits.HomeGoalkeeper : _kits.HomeOutfield)
            : (isKeeper ? _kits.AwayGoalkeeper : _kits.AwayOutfield);
        byte[] basePixels = isHome
            ? (isKeeper ? _homeKeeperBasePixels : _homeOutfieldBasePixels)
            : (isKeeper ? _awayKeeperBasePixels : _awayOutfieldBasePixels);

        ImageTexture jerseyTexture = KitTextureBaker.BakeJerseyTextureFromBase(
            basePixels,
            kitRecipe,
            desc.ShirtNumber,
            desc.Surname);
        StandardMaterial3D jerseyMaterial = new()
        {
            AlbedoTexture = jerseyTexture,
            Roughness = 0.82f,
            TextureFilter = BaseMaterial3D.TextureFilterEnum.LinearWithMipmapsAnisotropic
        };

        TeamStripMaterials strip = isHome
            ? (isKeeper ? _homeKeeperMaterials : _homeOutfieldMaterials)
            : (isKeeper ? _awayKeeperMaterials : _awayOutfieldMaterials);
        StandardMaterial3D shortsMaterial = strip.Shorts;
        StandardMaterial3D handMaterial = isKeeper && style.ShowKeeperGloves ? _keeperGloves : skinMaterial;
        Mesh handMesh = isKeeper && style.ShowKeeperGloves ? _keeperGloveMesh : _outfielderHandMesh;

        // --- Stage V4 broadcast-readable height scale --------------------------------------------------
        float heightMeters = desc.HeightMeters > 0.5f ? desc.HeightMeters : FootballerState.PlayerHeight;
        float rawHeightRatio = heightMeters / FootballerState.PlayerHeight;
        float visualHeightScale = Math.Clamp(
            1.0f + (rawHeightRatio - 1.0f) * HeightVisualExaggeration,
            HeightVisualScaleMin,
            HeightVisualScaleMax);
        float heightXzScale = 1.0f + (visualHeightScale - 1.0f) * HeightVisualXzRetention;
        Vector3 baseRigScale = new(heightXzScale, visualHeightScale, heightXzScale);

        // --- Body pivot chain --------------------------------------------------------------------------
        Node3D bodyPivot = new() { Name = "BodyPivot" };
        Node3D lowerPivot = new() { Name = "LowerPivot" };

        Node3D? leftLegPivot = null;
        Node3D? rightLegPivot = null;
        Node3D? leftKneePivot = null;
        Node3D? rightKneePivot = null;
        Node3D? leftAnklePivot = null;
        Node3D? rightAnklePivot = null;
        MeshInstance3D? leftBoot = null;
        MeshInstance3D? rightBoot = null;

        if (style.UseAthleticSilhouette)
        {
            if (style.ShowLegs)
            {
                MeshInstance3D pelvisMesh = new()
                {
                    Name = "ShortsPelvisMesh",
                    Mesh = _shortsPelvisMesh,
                    Position = Vector3.Zero,
                    Scale = new Vector3(buildWidth, 1f, buildWidth),
                    MaterialOverride = shortsMaterial
                };
                lowerPivot.AddChild(pelvisMesh);

                leftLegPivot = BuildArticulatedLeg("LeftLegPivot", -hipSideZ, limbThickness, strip, skinMaterial, bootMaterial, out leftKneePivot, out leftAnklePivot);
                rightLegPivot = BuildArticulatedLeg("RightLegPivot", hipSideZ, limbThickness, strip, skinMaterial, bootMaterial, out rightKneePivot, out rightAnklePivot);
                lowerPivot.AddChild(leftLegPivot);
                lowerPivot.AddChild(rightLegPivot);
            }
            else if (style.ShowBoots)
            {
                leftBoot = CreatePart("LeftBoot", _athleticBootMesh, bootMaterial, ToGodot(RigDimensions.LeftFootRest));
                rightBoot = CreatePart("RightBoot", _athleticBootMesh, bootMaterial, ToGodot(RigDimensions.RightFootRest));
                lowerPivot.AddChild(leftBoot);
                lowerPivot.AddChild(rightBoot);
            }
        }
        else
        {
            // Legacy 4-piece silhouette kept intact for StrictFourPiece / A-B visual comparisons.
            if (style.ShowLegs)
            {
                MeshInstance3D shortsMesh = new()
                {
                    Name = "ShortsMesh",
                    Mesh = _shortsMesh,
                    Position = new Vector3(0f, RigDimensions.ShortsCenterY, 0f),
                    MaterialOverride = shortsMaterial
                };
                lowerPivot.AddChild(shortsMesh);
            }

            if (style.ShowBoots)
            {
                leftBoot = CreatePart("LeftBoot", _bootMesh, bootMaterial, ToGodot(RigDimensions.LeftFootRest));
                rightBoot = CreatePart("RightBoot", _bootMesh, bootMaterial, ToGodot(RigDimensions.RightFootRest));
                lowerPivot.AddChild(leftBoot);
                lowerPivot.AddChild(rightBoot);
            }
        }

        Node3D torsoPivot = new()
        {
            Name = "TorsoPivot",
            Position = new Vector3(0f, RigDimensions.WaistHeight, 0f)
        };

        MeshInstance3D torsoMesh = new()
        {
            Name = "TorsoMesh",
            Mesh = style.UseAthleticSilhouette ? _athleticTorsoMesh : _torsoMesh,
            Position = style.UseAthleticSilhouette
                ? Vector3.Zero
                : new Vector3(0f, RigDimensions.TorsoCenterY - RigDimensions.WaistHeight, 0f),
            Scale = style.UseAthleticSilhouette ? new Vector3(buildWidth, 1f, buildWidth) : Vector3.One,
            MaterialOverride = jerseyMaterial
        };
        torsoPivot.AddChild(torsoMesh);

        Node3D? leftShoulderPivot = null;
        Node3D? rightShoulderPivot = null;
        Node3D? leftElbowPivot = null;
        Node3D? rightElbowPivot = null;
        MeshInstance3D? leftHand = null;
        MeshInstance3D? rightHand = null;
        if (style.UseAthleticSilhouette)
        {
            // Fixed-length 2-bone articulated arms: hand/glove is parented directly at the wrist of the
            // elbow pivot so arms never stretch or shrink across ready stances, sprints, or keeper dives.
            bool longSleeves = appearance.SleeveLength == SleeveLength.Long;
            leftShoulderPivot = BuildArticulatedArm(
                "LeftShoulderPivot",
                isLeft: true,
                shoulderSideZ: -shoulderSideZ,
                limbThickness: limbThickness,
                strip: strip,
                skinMaterial: skinMaterial,
                longSleeves: longSleeves,
                hasCaptainArmband: appearance.HasCaptainArmband,
                handMesh: style.ShowHands ? handMesh : null,
                handMaterial: handMaterial,
                out leftElbowPivot);
            rightShoulderPivot = BuildArticulatedArm(
                "RightShoulderPivot",
                isLeft: false,
                shoulderSideZ: shoulderSideZ,
                limbThickness: limbThickness,
                strip: strip,
                skinMaterial: skinMaterial,
                longSleeves: longSleeves,
                hasCaptainArmband: false,
                handMesh: style.ShowHands ? handMesh : null,
                handMaterial: handMaterial,
                out rightElbowPivot);
            torsoPivot.AddChild(leftShoulderPivot);
            torsoPivot.AddChild(rightShoulderPivot);
        }
        else if (style.ShowHands)
        {
            leftHand = CreatePart("LeftHand", handMesh, handMaterial, ToGodot(RigDimensions.LeftHandRest));
            rightHand = CreatePart("RightHand", handMesh, handMaterial, ToGodot(RigDimensions.RightHandRest));
            torsoPivot.AddChild(leftHand);
            torsoPivot.AddChild(rightHand);
        }

        Node3D headPivot = new()
        {
            Name = "HeadPivot",
            Position = new Vector3(0f, RigDimensions.NeckHeight, 0f)
        };
        MeshInstance3D headMesh = new()
        {
            Name = "HeadMesh",
            Mesh = _headMesh,
            Position = new Vector3(RigDimensions.HeadRest.X, RigDimensions.HeadRest.Y, RigDimensions.HeadRest.Z),
            MaterialOverride = skinMaterial
        };
        headPivot.AddChild(headMesh);

        if (style.UseAthleticSilhouette)
        {
            AttachHeadAppearance(headPivot, appearance, hairMaterial, strip);
        }

        if (style.ShowGazeCue)
        {
            MeshInstance3D gazeCue = new()
            {
                Name = "GazeCue",
                Mesh = _gazeCueMesh,
                Position = new Vector3(
                    RigDimensions.GazeCueForwardOffset,
                    RigDimensions.GazeCueRise,
                    0f),
                MaterialOverride = _gazeCue
            };
            headPivot.AddChild(gazeCue);
        }

        torsoPivot.AddChild(headPivot);
        bodyPivot.AddChild(lowerPivot);
        bodyPivot.AddChild(torsoPivot);

        // --- Root-level decals (flat on the turf, never inherit the body chain) -------------------------
        MeshInstance3D? groundShadow = null;
        StandardMaterial3D? shadowMaterial = null;
        if (style.ShowShadow)
        {
            // Duplicated per rig because ApplyPose animates the alpha from the solver's height fade.
            shadowMaterial = (StandardMaterial3D)_shadowBase.Duplicate();
            groundShadow = new MeshInstance3D
            {
                Name = "GroundShadow",
                Mesh = _shadowMesh,
                Position = new Vector3(0f, RigDimensions.ShadowHeight, 0f),
                MaterialOverride = shadowMaterial,
                // A shadow disc must not cast a shadow of its own: it is a height read-out, not geometry.
                CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
            };
        }

        MeshInstance3D? humanRing = null;
        if (isHuman && style.ShowHumanRing)
        {
            humanRing = new MeshInstance3D
            {
                Name = "HumanRing",
                Mesh = _humanRingMesh,
                Position = new Vector3(0f, RigDimensions.HumanRingHeight, 0f),
                MaterialOverride = _humanRing
            };
        }

        MeshInstance3D? dirPointer = null;
        if (style.ShowDirPointer)
        {
            if (style.UseAthleticSilhouette)
            {
                if (isHuman)
                {
                    dirPointer = CreatePart(
                        "DirPointer",
                        _facingChevronMesh,
                        _humanChevronMaterial,
                        new Vector3(RigDimensions.HumanRingRadius + 0.02f, RigDimensions.HumanRingHeight, 0f));
                    dirPointer.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
                }
                else if (style.ShowDirPointerOnAi)
                {
                    dirPointer = CreatePart(
                        "DirPointer",
                        _facingChevronMesh,
                        _dirPointerMaterial,
                        new Vector3(RigDimensions.ShadowRadius + 0.04f, RigDimensions.ShadowHeight + 0.005f, 0f));
                    dirPointer.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
                }
            }
            else
            {
                dirPointer = CreatePart(
                    "DirPointer",
                    _dirPointerMesh,
                    _dirPointerMaterial,
                    new Vector3(DirPointerForwardOffset, RigDimensions.DirPointerHeight, 0f));
            }
        }

        string posCode = PlayerPositionCodes.ForPlayer(player);
        var positionBadge = new Label3D
        {
            Name = "PositionBadge",
            Text = $"#{player.ShirtNumber} {posCode}",
            Position = new Vector3(0f, 2.08f * visualHeightScale, 0f),
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            FixedSize = true,
            NoDepthTest = true,
            PixelSize = 0.00075f,
            FontSize = 14,
            OutlineSize = 3,
            Modulate = player.Team == TeamId.Home ? HomeBadgeColor : AwayBadgeColor,
            OutlineModulate = new Color(0.03f, 0.05f, 0.08f, 0.94f),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Visible = false
        };

        PlayerRigParts parts = new()
        {
            IsGoalkeeper = isKeeper,
            GroundShadow = groundShadow,
            ShadowMaterial = shadowMaterial,
            HumanRing = humanRing,
            DirPointer = dirPointer,
            BodyPivot = bodyPivot,
            TorsoPivot = torsoPivot,
            HeadPivot = headPivot,
            LeftLegPivot = leftLegPivot,
            RightLegPivot = rightLegPivot,
            LeftKneePivot = leftKneePivot,
            RightKneePivot = rightKneePivot,
            LeftAnklePivot = leftAnklePivot,
            RightAnklePivot = rightAnklePivot,
            LeftShoulderPivot = leftShoulderPivot,
            RightShoulderPivot = rightShoulderPivot,
            LeftElbowPivot = leftElbowPivot,
            RightElbowPivot = rightElbowPivot,
            LeftBoot = leftBoot,
            RightBoot = rightBoot,
            LeftHand = leftHand,
            RightHand = rightHand,
            PositionBadge = positionBadge,
            LeftShoulderSocket = new NVector3(0f, shoulderLocalY, -shoulderSideZ),
            RightShoulderSocket = new NVector3(0f, shoulderLocalY, shoulderSideZ),
            LeftHipSocket = new NVector3(0f, RigDimensions.HipPivotY, -hipSideZ),
            RightHipSocket = new NVector3(0f, RigDimensions.HipPivotY, hipSideZ),
            BaseRigScale = baseRigScale
        };

        PlayerVisualRig rig = new(in parts) { Name = $"Player{player.Id}" };
        return rig;
    }

    private void AttachHeadAppearance(
        Node3D headPivot,
        in PlayerAppearanceProfile appearance,
        StandardMaterial3D hairMaterial,
        in TeamStripMaterials strip)
    {
        // Every hairstyle, headband, and facial-hair mesh is a single sculpted ArrayMesh with tucked
        // inner rims that clear GazeCue (+X = 0.172, Y in [0.011, 0.053]) with zero sphere-intersection zig-zag.
        int hairIdx = (int)appearance.Hairstyle;
        if (hairIdx >= 0 && hairIdx < _hairMeshes.Length && _hairMeshes[hairIdx] is { } hairMesh)
        {
            headPivot.AddChild(CreatePart($"Hair_{appearance.Hairstyle}", hairMesh, hairMaterial, Vector3.Zero));
        }

        if (appearance.Hairstyle == Hairstyle.Ponytail)
        {
            MeshInstance3D tie = CreatePart("HairTie", _hairTieMesh, strip.HeadbandSecondary, new Vector3(-0.215f, 0.060f, 0f));
            tie.Rotation = new Vector3(0f, 0f, 1.35f);
            headPivot.AddChild(tie);
        }
        else if (appearance.Hairstyle == Hairstyle.TopBun)
        {
            MeshInstance3D tie = CreatePart("HairTie", _hairTieMesh, strip.HeadbandSecondary, new Vector3(-0.088f, 0.194f, 0f));
            tie.Rotation = new Vector3(0f, 0f, 0.36f);
            tie.Scale = new Vector3(1.18f, 1f, 1.18f);
            headPivot.AddChild(tie);
        }

        if (appearance.HasHeadband)
        {
            StandardMaterial3D bandMaterial = appearance.HeadbandPalette switch
            {
                HeadbandPalette.White => _headbandWhiteMaterial,
                HeadbandPalette.Black => _headbandBlackMaterial,
                HeadbandPalette.ClubPrimary => strip.HeadbandPrimary,
                _ => strip.HeadbandSecondary
            };
            headPivot.AddChild(CreatePart("Headband", _headbandMesh, bandMaterial, Vector3.Zero));
        }

        int facialIdx = (int)appearance.FacialHair;
        if (facialIdx > 0 && facialIdx < _facialHairMeshes.Length && _facialHairMeshes[facialIdx] is { } facialMesh)
        {
            headPivot.AddChild(CreatePart($"Facial_{appearance.FacialHair}", facialMesh, hairMaterial, Vector3.Zero));
        }
    }

    private Node3D BuildArticulatedLeg(
        string name,
        float hipSideZ,
        float limbThickness,
        in TeamStripMaterials strip,
        StandardMaterial3D skinMaterial,
        StandardMaterial3D bootMaterial,
        out Node3D kneePivot,
        out Node3D anklePivot)
    {
        Vector3 thicknessScale = new(limbThickness, 1f, limbThickness);
        Node3D hipPivot = new()
        {
            Name = name,
            Position = new Vector3(0f, RigDimensions.HipPivotY, hipSideZ)
        };

        // Rounded hip cap tucked inside pelvis so deep forward kicks never expose a gap.
        hipPivot.AddChild(CreatePart("HipCap", _hipCapMesh, strip.Shorts, Vector3.Zero, thicknessScale));

        // Shorts thigh cuff
        hipPivot.AddChild(CreatePart(
            "ShortsThigh",
            _shortsThighMesh,
            strip.Shorts,
            new Vector3(0f, -0.075f, 0f),
            thicknessScale));

        // Exposed lower thigh leading into the knee joint
        hipPivot.AddChild(CreatePart(
            "ThighSkin",
            _kneeSkinMesh,
            skinMaterial,
            new Vector3(0f, -0.205f, 0f),
            thicknessScale));

        // Smooth knee joint sphere bridging thigh and shin across 0..120 deg bends
        hipPivot.AddChild(CreatePart(
            "KneeJoint",
            _kneeJointMesh,
            skinMaterial,
            new Vector3(0f, -RigDimensions.ThighBoneLength, 0f)));

        // Lower leg pivot (hinges cleanly about local -Z)
        kneePivot = new Node3D
        {
            Name = $"{name}_Knee",
            Position = new Vector3(0f, -RigDimensions.ThighBoneLength, 0f)
        };

        // Contrasting sock top turnover band just below the exposed knee
        kneePivot.AddChild(CreatePart(
            "SockBand",
            _sockBandMesh,
            strip.SocksTurnover,
            new Vector3(0f, -0.042f, 0f),
            thicknessScale));

        // Team-colored sock down to the ankle
        kneePivot.AddChild(CreatePart(
            "Sock",
            _sockMesh,
            strip.Socks,
            new Vector3(0f, -0.155f, 0f),
            thicknessScale));

        // Ankle pivot so planted boots rest flat on turf while airborne boots point along the stride/kick
        anklePivot = new Node3D
        {
            Name = $"{name}_Ankle",
            Position = new Vector3(0f, -RigDimensions.ShinBoneLength, 0f)
        };
        anklePivot.AddChild(CreatePart(
            "Boot",
            _athleticBootMesh,
            bootMaterial,
            new Vector3(0.025f, 0f, 0f)));

        kneePivot.AddChild(anklePivot);
        hipPivot.AddChild(kneePivot);
        return hipPivot;
    }

    private Node3D BuildArticulatedArm(
        string name,
        bool isLeft,
        float shoulderSideZ,
        float limbThickness,
        in TeamStripMaterials strip,
        StandardMaterial3D skinMaterial,
        bool longSleeves,
        bool hasCaptainArmband,
        Mesh? handMesh,
        Material handMaterial,
        out Node3D elbowPivot)
    {
        Vector3 thicknessScale = new(limbThickness, 1f, limbThickness);
        Node3D shoulderPivot = new()
        {
            Name = name,
            Position = new Vector3(0f, RigDimensions.ShoulderSocketY - RigDimensions.WaistHeight, shoulderSideZ)
        };

        shoulderPivot.AddChild(CreatePart("ShoulderCap", _shoulderCapMesh, strip.Sleeve, Vector3.Zero));

        if (longSleeves)
        {
            // 2-piece long sleeve split across ShoulderPivot -> ElbowPivot so elbows bend with zero clipping.
            shoulderPivot.AddChild(CreatePart(
                "SleeveUpper",
                _sleeveLongUpperMesh,
                strip.Sleeve,
                new Vector3(0f, -RigDimensions.UpperArmBoneLength * 0.5f, 0f),
                thicknessScale));
            shoulderPivot.AddChild(CreatePart(
                "ElbowJoint",
                _elbowJointMesh,
                strip.Sleeve,
                new Vector3(0f, -RigDimensions.UpperArmBoneLength, 0f)));
        }
        else
        {
            shoulderPivot.AddChild(CreatePart(
                "Sleeve",
                _sleeveShortMesh,
                strip.Sleeve,
                new Vector3(0f, -0.085f, 0f),
                thicknessScale));
            shoulderPivot.AddChild(CreatePart(
                "SleeveCuff",
                _sleeveCuffMesh,
                strip.Trim,
                new Vector3(0f, -0.165f, 0f),
                thicknessScale));
            shoulderPivot.AddChild(CreatePart(
                "UpperArm",
                _upperArmMesh,
                skinMaterial,
                new Vector3(0f, -0.198f, 0f),
                thicknessScale));
            shoulderPivot.AddChild(CreatePart(
                "ElbowJoint",
                _elbowJointMesh,
                skinMaterial,
                new Vector3(0f, -RigDimensions.UpperArmBoneLength, 0f)));
        }

        if (hasCaptainArmband && isLeft)
        {
            shoulderPivot.AddChild(CreatePart(
                "CaptainArmband",
                _captainArmbandMesh,
                _captainArmbandMaterial,
                new Vector3(0f, -0.115f, 0f),
                thicknessScale));
        }

        // Forearm + wrist-mounted hand/glove pivot (fixed bone length — never scales or detaches)
        elbowPivot = new Node3D
        {
            Name = $"{name}_Elbow",
            Position = new Vector3(0f, -RigDimensions.UpperArmBoneLength, 0f)
        };

        if (longSleeves)
        {
            elbowPivot.AddChild(CreatePart(
                "SleeveForearm",
                _sleeveLongForearmMesh,
                strip.Sleeve,
                new Vector3(0f, -(RigDimensions.ForearmBoneLength - 0.025f) * 0.5f, 0f),
                thicknessScale));
            elbowPivot.AddChild(CreatePart(
                "WristCuff",
                _wristCuffMesh,
                strip.Trim,
                new Vector3(0f, -(RigDimensions.ForearmBoneLength - 0.020f), 0f),
                thicknessScale));
        }
        else
        {
            elbowPivot.AddChild(CreatePart(
                "Forearm",
                _forearmMesh,
                skinMaterial,
                new Vector3(0f, -RigDimensions.ForearmBoneLength * 0.5f, 0f),
                thicknessScale));
        }

        if (handMesh is not null)
        {
            elbowPivot.AddChild(CreatePart(
                isLeft ? "LeftHand" : "RightHand",
                handMesh,
                handMaterial,
                new Vector3(0f, -RigDimensions.ForearmBoneLength, 0f)));
        }

        shoulderPivot.AddChild(elbowPivot);
        return shoulderPivot;
    }

    private static TeamStripMaterials CreateStripMaterials(ClubKitRecipe recipe)
    {
        KitRgb sleeveRgb = recipe.Pattern == KitPattern.YokeAndSleeves
            ? recipe.JerseySecondary
            : recipe.JerseyPrimary;

        return new TeamStripMaterials
        {
            Shorts = CreateSolidMaterial(KitTextureBaker.ToGodotColor(recipe.ShortsColor), roughness: 0.84f),
            Sleeve = CreateSolidMaterial(KitTextureBaker.ToGodotColor(sleeveRgb), roughness: 0.82f),
            Trim = CreateSolidMaterial(KitTextureBaker.ToGodotColor(recipe.Trim), roughness: 0.80f),
            Socks = CreateSolidMaterial(KitTextureBaker.ToGodotColor(recipe.SocksColor), roughness: 0.86f),
            SocksTurnover = CreateSolidMaterial(KitTextureBaker.ToGodotColor(recipe.SocksTurnoverColor), roughness: 0.84f),
            HeadbandPrimary = CreateSolidMaterial(KitTextureBaker.ToGodotColor(recipe.JerseyPrimary), roughness: 0.80f),
            HeadbandSecondary = CreateSolidMaterial(KitTextureBaker.ToGodotColor(recipe.JerseySecondary), roughness: 0.80f)
        };
    }

    private static MeshInstance3D CreatePart(string name, Mesh mesh, Material material, Vector3 position) => new()
    {
        Name = name,
        Mesh = mesh,
        Position = position,
        MaterialOverride = material
    };

    private static MeshInstance3D CreatePart(string name, Mesh mesh, Material material, Vector3 position, Vector3 scale) => new()
    {
        Name = name,
        Mesh = mesh,
        Position = position,
        Scale = scale,
        MaterialOverride = material
    };

    private static StandardMaterial3D CreateSolidMaterial(Color color, float roughness = 0.82f) => new()
    {
        AlbedoColor = color,
        Roughness = roughness
    };

    private static Image? LoadCrestImage(
        bool isGeneric,
        bool isAway,
        int clubId,
        string name,
        string shortCode,
        Color primary,
        Color secondary)
    {
        ImageTexture crestTex = isGeneric
            ? ClubCrestGenerator.GetGenericCrest(isAway, requestedSize: 256)
            : ClubCrestGenerator.GetCrest(clubId, name, shortCode, primary, secondary, requestedSize: 256);
        return crestTex.GetImage();
    }

    /// <summary>Converts the pure-C# presentation vector into Godot's vector. The axes are identical.</summary>
    private static Vector3 ToGodot(NVector3 value) => new(value.X, value.Y, value.Z);
}

/// <summary>
/// The handles <see cref="PlayerVisualRig"/> keeps from the hierarchy the factory built. Optional members are
/// null when the <see cref="PlayerVisualStyle"/> disabled that part, which is exactly the null-guard contract
/// <see cref="PlayerVisualRig.ApplyPose"/> follows.
///
/// <para>
/// Internal to the assembly: the factory is the only producer and the rig the only consumer, so the scene code
/// cannot construct a rig out of arbitrary nodes.
/// </para>
/// </summary>
internal readonly struct PlayerRigParts
{
    public bool IsGoalkeeper { get; init; }
    public MeshInstance3D? GroundShadow { get; init; }
    public StandardMaterial3D? ShadowMaterial { get; init; }
    public MeshInstance3D? HumanRing { get; init; }
    public MeshInstance3D? DirPointer { get; init; }
    public Node3D BodyPivot { get; init; }
    public Node3D TorsoPivot { get; init; }
    public Node3D HeadPivot { get; init; }
    public Node3D? LeftLegPivot { get; init; }
    public Node3D? RightLegPivot { get; init; }
    public Node3D? LeftKneePivot { get; init; }
    public Node3D? RightKneePivot { get; init; }
    public Node3D? LeftAnklePivot { get; init; }
    public Node3D? RightAnklePivot { get; init; }
    public Node3D? LeftShoulderPivot { get; init; }
    public Node3D? RightShoulderPivot { get; init; }
    public Node3D? LeftElbowPivot { get; init; }
    public Node3D? RightElbowPivot { get; init; }
    public MeshInstance3D? LeftBoot { get; init; }
    public MeshInstance3D? RightBoot { get; init; }
    public MeshInstance3D? LeftHand { get; init; }
    public MeshInstance3D? RightHand { get; init; }
    public Label3D? PositionBadge { get; init; }
    public NVector3 LeftShoulderSocket { get; init; }
    public NVector3 RightShoulderSocket { get; init; }
    public NVector3 LeftHipSocket { get; init; }
    public NVector3 RightHipSocket { get; init; }
    public Vector3 BaseRigScale { get; init; }
}
