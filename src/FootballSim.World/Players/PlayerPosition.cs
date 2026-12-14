using System;
using System.Collections.Generic;
using FootballSim.Core;

namespace FootballSim.World.Players;

/// <summary>
/// Granular football positions used for starting career selection, squad slot matching,
/// positional familiarity, and adjacent position retraining (Stage C1).
/// </summary>
public enum PlayerPosition
{
    GK = 0,
    CB = 1,
    LB = 2,
    RB = 3,
    CDM = 4,
    CM = 5,
    CAM = 6,
    LW = 7,
    RW = 8,
    CF = 9,
    ST = 10
}

/// <summary>Lateral flank preference of a <see cref="PlayerPosition"/>.</summary>
public enum FlankPreference
{
    Central = 0,
    Left = 1,
    Right = 2
}

/// <summary>
/// Deterministic adjacency graph and role/flank mappings for <see cref="PlayerPosition"/>.
/// Retraining is only allowed between directly adjacent positions; goalkeepers are completely isolated.
/// </summary>
public static class PositionGraph
{
    private static readonly PlayerPosition[] AllPositions =
    {
        PlayerPosition.GK,
        PlayerPosition.CB,
        PlayerPosition.LB,
        PlayerPosition.RB,
        PlayerPosition.CDM,
        PlayerPosition.CM,
        PlayerPosition.CAM,
        PlayerPosition.LW,
        PlayerPosition.RW,
        PlayerPosition.CF,
        PlayerPosition.ST
    };

    private static readonly PlayerPosition[][] Adjacency =
    {
        // GK (0): isolated; keepers cannot convert to outfield and vice versa.
        Array.Empty<PlayerPosition>(),
        // CB (1)
        new[] { PlayerPosition.LB, PlayerPosition.RB, PlayerPosition.CDM },
        // LB (2)
        new[] { PlayerPosition.CB, PlayerPosition.CDM, PlayerPosition.LW, PlayerPosition.RB },
        // RB (3)
        new[] { PlayerPosition.CB, PlayerPosition.CDM, PlayerPosition.RW, PlayerPosition.LB },
        // CDM (4)
        new[] { PlayerPosition.CM, PlayerPosition.CB, PlayerPosition.LB, PlayerPosition.RB },
        // CM (5)
        new[] { PlayerPosition.CAM, PlayerPosition.CDM, PlayerPosition.LW, PlayerPosition.RW },
        // CAM (6)
        new[] { PlayerPosition.CF, PlayerPosition.CM, PlayerPosition.LW, PlayerPosition.RW },
        // LW (7)
        new[] { PlayerPosition.ST, PlayerPosition.CF, PlayerPosition.CAM, PlayerPosition.CM, PlayerPosition.RW, PlayerPosition.LB },
        // RW (8)
        new[] { PlayerPosition.ST, PlayerPosition.CF, PlayerPosition.CAM, PlayerPosition.CM, PlayerPosition.LW, PlayerPosition.RB },
        // CF (9)
        new[] { PlayerPosition.ST, PlayerPosition.CAM, PlayerPosition.LW, PlayerPosition.RW },
        // ST (10)
        new[] { PlayerPosition.CF, PlayerPosition.LW, PlayerPosition.RW }
    };

    /// <summary>All eleven positions in enum ordinal order.</summary>
    public static IReadOnlyList<PlayerPosition> All => AllPositions;

    /// <summary>Returns the deterministic list of adjacent positions that a player may retrain into.</summary>
    public static IReadOnlyList<PlayerPosition> AdjacentOf(PlayerPosition position)
    {
        int index = (int)position;
        if ((uint)index >= (uint)Adjacency.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(position), position, "Unknown player position.");
        }

        return Adjacency[index];
    }

    /// <summary>True iff <paramref name="to"/> is directly adjacent to <paramref name="from"/>.</summary>
    public static bool CanRetrain(PlayerPosition from, PlayerPosition to)
    {
        if (!Enum.IsDefined(from) || !Enum.IsDefined(to) || from == to) return false;
        PlayerPosition[] neighbors = Adjacency[(int)from];
        for (int i = 0; i < neighbors.Length; i++)
        {
            if (neighbors[i] == to) return true;
        }

        return false;
    }

    /// <summary>Maps a granular position to its functional <see cref="WorldRole"/>.</summary>
    public static WorldRole ToWorldRole(PlayerPosition position) => position switch
    {
        PlayerPosition.GK => WorldRole.Goalkeeper,
        PlayerPosition.CB => WorldRole.CenterBack,
        PlayerPosition.LB or PlayerPosition.RB => WorldRole.FullBack,
        PlayerPosition.CDM => WorldRole.DefensiveMidfielder,
        PlayerPosition.CM => WorldRole.CentralMidfielder,
        PlayerPosition.CAM => WorldRole.AttackingMidfielder,
        PlayerPosition.LW or PlayerPosition.RW => WorldRole.Winger,
        PlayerPosition.CF or PlayerPosition.ST => WorldRole.Striker,
        _ => throw new ArgumentOutOfRangeException(nameof(position), position, "Unknown player position.")
    };

    /// <summary>Maps a granular position to the match engine's <see cref="TacticalRole"/>.</summary>
    public static TacticalRole ToTacticalRole(PlayerPosition position) => position switch
    {
        PlayerPosition.GK => TacticalRole.Goalkeeper,
        PlayerPosition.CB => TacticalRole.CenterBack,
        PlayerPosition.LB or PlayerPosition.RB => TacticalRole.FullBack,
        PlayerPosition.CDM => TacticalRole.DefensiveMidfielder,
        PlayerPosition.CM or PlayerPosition.CAM => TacticalRole.CentralMidfielder,
        PlayerPosition.LW or PlayerPosition.RW => TacticalRole.Winger,
        PlayerPosition.CF or PlayerPosition.ST => TacticalRole.Striker,
        _ => throw new ArgumentOutOfRangeException(nameof(position), position, "Unknown player position.")
    };

    /// <summary>Returns the lateral flank preference of a position.</summary>
    public static FlankPreference FlankOf(PlayerPosition position) => position switch
    {
        PlayerPosition.LB or PlayerPosition.LW => FlankPreference.Left,
        PlayerPosition.RB or PlayerPosition.RW => FlankPreference.Right,
        PlayerPosition.GK or PlayerPosition.CB or PlayerPosition.CDM or PlayerPosition.CM or
            PlayerPosition.CAM or PlayerPosition.CF or PlayerPosition.ST => FlankPreference.Central,
        _ => throw new ArgumentOutOfRangeException(nameof(position), position, "Unknown player position.")
    };

    /// <summary>Human-readable full name with abbreviation, e.g. "Striker (ST)".</summary>
    public static string DisplayName(PlayerPosition position) => position switch
    {
        PlayerPosition.GK => "Goalkeeper (GK)",
        PlayerPosition.CB => "Centre-Back (CB)",
        PlayerPosition.LB => "Left-Back (LB)",
        PlayerPosition.RB => "Right-Back (RB)",
        PlayerPosition.CDM => "Defensive Midfielder (CDM)",
        PlayerPosition.CM => "Central Midfielder (CM)",
        PlayerPosition.CAM => "Attacking Midfielder (CAM)",
        PlayerPosition.LW => "Left Winger (LW)",
        PlayerPosition.RW => "Right Winger (RW)",
        PlayerPosition.CF => "Centre-Forward (CF)",
        PlayerPosition.ST => "Striker (ST)",
        _ => position.ToString()
    };

    /// <summary>Concise one-line role summary for creation and retraining UI.</summary>
    public static string RoleSummary(PlayerPosition position) => position switch
    {
        PlayerPosition.GK => "Shot-stopper and penalty-box organizer. Isolated position (cannot retrain to outfield).",
        PlayerPosition.CB => "Central defender built on tackling, strength, aerial reach, and positional discipline.",
        PlayerPosition.LB => "Left-sided defender combining tackling, pace, and stamina to patrol the flank.",
        PlayerPosition.RB => "Right-sided defender combining tackling, pace, and stamina to patrol the flank.",
        PlayerPosition.CDM => "Holding midfielder who shields the back line, wins duels, and recycles possession.",
        PlayerPosition.CM => "All-action central midfielder linking defence and attack with passing, vision, and engine.",
        PlayerPosition.CAM => "Creative playmaker operating between the lines with vision, touch, and final passes.",
        PlayerPosition.LW => "Left-flank attacker threatening defenders with pace, dribbling, and delivery.",
        PlayerPosition.RW => "Right-flank attacker threatening defenders with pace, dribbling, and delivery.",
        PlayerPosition.CF => "Link-up forward dropping into pockets to combine, create, and finish.",
        PlayerPosition.ST => "Spearhead striker focused on box movement, off-the-ball runs, and clinical finishing.",
        _ => string.Empty
    };

    /// <summary>
    /// Deterministically derives a granular <see cref="PlayerPosition"/> from a player's functional
    /// <see cref="WorldRole"/>, strong foot, and attributes (used for AI players and legacy save migration).
    /// </summary>
    public static PlayerPosition DerivePrimaryPosition(
        WorldRole role,
        Footedness preferredFoot,
        PlayerAttributeSet attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);

        return role switch
        {
            WorldRole.Goalkeeper => PlayerPosition.GK,
            WorldRole.CenterBack => PlayerPosition.CB,
            WorldRole.FullBack => preferredFoot == Footedness.Left ? PlayerPosition.LB : PlayerPosition.RB,
            WorldRole.DefensiveMidfielder => PlayerPosition.CDM,
            WorldRole.CentralMidfielder => PlayerPosition.CM,
            WorldRole.AttackingMidfielder => PlayerPosition.CAM,
            WorldRole.Winger => DeriveWingerFlank(preferredFoot, attributes),
            WorldRole.Striker => DeriveForwardVariant(attributes),
            _ => PlayerPosition.CM
        };
    }

    /// <summary>
    /// Deterministically derives a granular <see cref="PlayerPosition"/> from a <see cref="TacticalRole"/>
    /// (used when generating tier NPCs for a squad slot).
    /// </summary>
    public static PlayerPosition DerivePrimaryPosition(
        TacticalRole role,
        Footedness preferredFoot,
        PlayerAttributeSet attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);

        return role switch
        {
            TacticalRole.Goalkeeper => PlayerPosition.GK,
            TacticalRole.CenterBack => PlayerPosition.CB,
            TacticalRole.FullBack => preferredFoot == Footedness.Left ? PlayerPosition.LB : PlayerPosition.RB,
            TacticalRole.DefensiveMidfielder => PlayerPosition.CDM,
            TacticalRole.CentralMidfielder =>
                attributes.Current(AttributeId.Vision) + attributes.Current(AttributeId.Dribbling) >
                attributes.Current(AttributeId.Tackling) + attributes.Current(AttributeId.Stamina) + 12f
                    ? PlayerPosition.CAM
                    : PlayerPosition.CM,
            TacticalRole.Winger => DeriveWingerFlank(preferredFoot, attributes),
            TacticalRole.Striker => DeriveForwardVariant(attributes),
            _ => PlayerPosition.CM
        };
    }

    /// <summary>
    /// Populates initial positional familiarity: <paramref name="primary"/> starts at 100, and each
    /// directly adjacent position starts in 25..55 based on attributes and footedness.
    /// </summary>
    public static Dictionary<PlayerPosition, float> BuildInitialFamiliarity(
        PlayerPosition primary,
        Footedness preferredFoot,
        float weakFoot01,
        PlayerAttributeSet attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);

        var map = new Dictionary<PlayerPosition, float>
        {
            [primary] = 100f
        };

        IReadOnlyList<PlayerPosition> neighbors = AdjacentOf(primary);
        for (int i = 0; i < neighbors.Count; i++)
        {
            PlayerPosition neighbor = neighbors[i];
            float score = ComputeInitialNeighborFamiliarity(primary, neighbor, preferredFoot, weakFoot01, attributes);
            map[neighbor] = Math.Clamp(score, 25f, 55f);
        }

        return map;
    }

    private static PlayerPosition DeriveWingerFlank(Footedness preferredFoot, PlayerAttributeSet attributes)
    {
        // Inverted wingers lean toward shooting/finishing; touchline wingers stay on their strong side.
        bool prefersInverted = attributes.Current(AttributeId.Finishing) > attributes.Current(AttributeId.Passing) + 4f;
        if (preferredFoot == Footedness.Left)
        {
            return prefersInverted ? PlayerPosition.RW : PlayerPosition.LW;
        }

        return prefersInverted ? PlayerPosition.LW : PlayerPosition.RW;
    }

    private static PlayerPosition DeriveForwardVariant(PlayerAttributeSet attributes)
    {
        float linkUp = (attributes.Current(AttributeId.Passing) + attributes.Current(AttributeId.Vision) +
                        attributes.Current(AttributeId.FirstTouch)) / 3f;
        float poacher = (attributes.Current(AttributeId.Finishing) + attributes.Current(AttributeId.OffTheBall) +
                         attributes.Current(AttributeId.ShotPower)) / 3f;
        return linkUp >= poacher + 3f ? PlayerPosition.CF : PlayerPosition.ST;
    }

    private static float ComputeInitialNeighborFamiliarity(
        PlayerPosition primary,
        PlayerPosition neighbor,
        Footedness preferredFoot,
        float weakFoot01,
        PlayerAttributeSet attributes)
    {
        // Base starts at 32 and moves up/down with relevant attribute affinity and foot compatibility.
        float attrAffinity = NeighborAttributeAffinity01(neighbor, attributes);
        float familiarity = 28f + attrAffinity * 20f;

        FlankPreference primaryFlank = FlankOf(primary);
        FlankPreference neighborFlank = FlankOf(neighbor);
        if (neighborFlank != FlankPreference.Central)
        {
            bool naturalSide =
                (neighborFlank == FlankPreference.Left && preferredFoot == Footedness.Left) ||
                (neighborFlank == FlankPreference.Right && preferredFoot == Footedness.Right);
            if (naturalSide)
            {
                familiarity += 6f;
            }
            else if (primaryFlank != FlankPreference.Central && primaryFlank != neighborFlank)
            {
                // Opposite-flank conversion depends on weak-foot comfort.
                familiarity += (weakFoot01 - 0.5f) * 14f;
            }
            else
            {
                familiarity += (weakFoot01 - 0.5f) * 8f;
            }
        }
        else if (primaryFlank == FlankPreference.Central)
        {
            // Central-to-central neighbor (e.g., ST<->CF, CM<->CAM, CM<->CDM) is naturally closer.
            familiarity += 5f;
        }

        return Math.Clamp(familiarity, 25f, 55f);
    }

    private static float NeighborAttributeAffinity01(PlayerPosition position, PlayerAttributeSet attributes)
    {
        float average = position switch
        {
            PlayerPosition.CB => (attributes.Current(AttributeId.Tackling) + attributes.Current(AttributeId.Positioning) + attributes.Current(AttributeId.Strength)) / 3f,
            PlayerPosition.LB or PlayerPosition.RB => (attributes.Current(AttributeId.Tackling) + attributes.Current(AttributeId.Stamina) + attributes.Current(AttributeId.TopSpeed)) / 3f,
            PlayerPosition.CDM => (attributes.Current(AttributeId.Tackling) + attributes.Current(AttributeId.Positioning) + attributes.Current(AttributeId.Passing)) / 3f,
            PlayerPosition.CM => (attributes.Current(AttributeId.Passing) + attributes.Current(AttributeId.Vision) + attributes.Current(AttributeId.Stamina)) / 3f,
            PlayerPosition.CAM => (attributes.Current(AttributeId.Vision) + attributes.Current(AttributeId.Passing) + attributes.Current(AttributeId.FirstTouch)) / 3f,
            PlayerPosition.LW or PlayerPosition.RW => (attributes.Current(AttributeId.TopSpeed) + attributes.Current(AttributeId.Dribbling) + attributes.Current(AttributeId.Acceleration)) / 3f,
            PlayerPosition.CF => (attributes.Current(AttributeId.FirstTouch) + attributes.Current(AttributeId.Passing) + attributes.Current(AttributeId.Finishing)) / 3f,
            PlayerPosition.ST => (attributes.Current(AttributeId.Finishing) + attributes.Current(AttributeId.OffTheBall) + attributes.Current(AttributeId.ShotPower)) / 3f,
            _ => 50f
        };

        return Math.Clamp((average - 25f) / 60f, 0f, 1f);
    }
}
