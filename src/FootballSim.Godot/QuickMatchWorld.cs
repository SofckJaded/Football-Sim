using System;
using System.Collections.Generic;
using System.IO;
using FootballSim.Core;
using FootballSim.World.Bridge;
using FootballSim.World.Core;
using FootballSim.World.Data;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;

namespace FootballSim.GodotClient;

/// <summary>Metadata for one division shown in the Quick Match club picker.</summary>
public sealed record QuickMatchDivisionEntry(int Tier, string Name, string ShortName);

/// <summary>Metadata for one club shown in the Quick Match club picker.</summary>
public sealed record QuickMatchClubEntry(
    int ClubId,
    int Tier,
    string Name,
    string ShortCode,
    float SquadOverall,
    string TacticalStyle);

/// <summary>
/// Resolved teams handed from Quick Match Setup into <see cref="MatchClientNode"/>. Either side may be a
/// world club (explicit 11-player lineup + tier-scaled tactical profile) or the generic balanced side
/// (<c>Lineup == null</c>, standard default profile).
/// </summary>
public sealed class QuickMatchTeamSetup
{
    /// <summary>Home scoreboard display name.</summary>
    public string HomeName { get; init; } = "HOME";

    /// <summary>Away scoreboard display name.</summary>
    public string AwayName { get; init; } = "AWAY";

    /// <summary>Home engine tactical profile.</summary>
    public TeamTacticalProfile HomeProfile { get; init; } = TeamTacticalProfile.PossessionControl;

    /// <summary>Away engine tactical profile.</summary>
    public TeamTacticalProfile AwayProfile { get; init; } = TeamTacticalProfile.DirectCounterattack;

    /// <summary>Explicit home starting XI, or null for the engine's generic balanced squad.</summary>
    public IReadOnlyList<MatchPlayerSpec>? HomeLineup { get; init; }

    /// <summary>Explicit away starting XI, or null for the engine's generic balanced squad.</summary>
    public IReadOnlyList<MatchPlayerSpec>? AwayLineup { get; init; }

    /// <summary>True when at least one side is a real world club (so the HUD should display club names).</summary>
    public bool HasWorldClubs => HomeLineup is not null || AwayLineup is not null;
}

/// <summary>
/// Lazily-loaded, cached snapshot of the canonical 108-club living world (seed <see cref="CanonicalSeed"/>)
/// used by Quick Match so any two clubs across Tiers 1–6 can play each other directly outside Career Mode
/// with the exact same player ratings, squad selection and tier-scaled AI cohesion that Career Mode uses.
/// </summary>
public static class QuickMatchWorld
{
    /// <summary>Sentinel club id meaning "Default (Generic balanced team)".</summary>
    public const int GenericClubId = 0;

    /// <summary>Canonical world seed shared with <see cref="WorldGenerationOptions"/> and headless benchmarks.</summary>
    public const ulong CanonicalSeed = 20261127UL;

    private static WorldState? _world;
    private static string? _loadError;
    private static IReadOnlyList<QuickMatchDivisionEntry> _divisions = Array.Empty<QuickMatchDivisionEntry>();
    private static Dictionary<int, IReadOnlyList<QuickMatchClubEntry>> _clubsByTier = new();
    private static Dictionary<int, QuickMatchClubEntry> _clubsById = new();

    /// <summary>Divisions ordered by tier (1..6), empty if the world pack could not be loaded.</summary>
    public static IReadOnlyList<QuickMatchDivisionEntry> Divisions => _divisions;

    /// <summary>
    /// Ensures the cached world is loaded. Returns false (with a human-readable error) if the data pack
    /// cannot be found or validated, allowing Match Setup to fall back cleanly to generic teams.
    /// </summary>
    public static bool TryEnsureLoaded(out string error)
    {
        if (_world is not null)
        {
            error = string.Empty;
            return true;
        }

        if (_loadError is not null)
        {
            error = _loadError;
            return false;
        }

        try
        {
            WorldPack pack = WorldPackLoader.Load(WorldPackPaths.ResolveDefaultPack());
            WorldState world = WorldGenerator.Generate(pack, new WorldGenerationOptions { Seed = CanonicalSeed });
            new WorldEcosystem(world).EnsureInitialized();

            var divisions = new List<QuickMatchDivisionEntry>(pack.Divisions.Count);
            foreach (DivisionDef division in pack.Divisions)
            {
                divisions.Add(new QuickMatchDivisionEntry(
                    division.Tier,
                    division.Name,
                    division.ShortName ?? division.Name));
            }

            var byTier = new Dictionary<int, List<QuickMatchClubEntry>>();
            var byId = new Dictionary<int, QuickMatchClubEntry>(world.Clubs.Count);
            foreach (WorldClub club in world.Clubs.All)
            {
                string style = club.ManagerId.IsValid && world.Managers.TryGet(club.ManagerId, out WorldManager? manager) && manager is not null
                    ? manager.TacticalProfile.Name
                    : "Balanced";

                var entry = new QuickMatchClubEntry(
                    club.Id.Value,
                    club.Tier,
                    club.Name,
                    club.ShortCode,
                    ComputeSquadOverall(world, club),
                    style);

                byId[entry.ClubId] = entry;
                if (!byTier.TryGetValue(entry.Tier, out List<QuickMatchClubEntry>? tierList))
                {
                    tierList = new List<QuickMatchClubEntry>();
                    byTier[entry.Tier] = tierList;
                }

                tierList.Add(entry);
            }

            var frozenByTier = new Dictionary<int, IReadOnlyList<QuickMatchClubEntry>>(byTier.Count);
            foreach (KeyValuePair<int, List<QuickMatchClubEntry>> pair in byTier)
            {
                frozenByTier[pair.Key] = pair.Value;
            }

            _world = world;
            _divisions = divisions;
            _clubsByTier = frozenByTier;
            _clubsById = byId;
            error = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is IOException or WorldPackException or InvalidOperationException or ArgumentException)
        {
            _loadError = exception.Message;
            error = _loadError;
            return false;
        }
    }

    /// <summary>Clubs in a division tier (1..6), in pack order.</summary>
    public static IReadOnlyList<QuickMatchClubEntry> ClubsInTier(int tier) =>
        _clubsByTier.TryGetValue(tier, out IReadOnlyList<QuickMatchClubEntry>? clubs)
            ? clubs
            : Array.Empty<QuickMatchClubEntry>();

    /// <summary>Looks up a club entry by id, or null for <see cref="GenericClubId"/> / unknown ids.</summary>
    public static QuickMatchClubEntry? FindClub(int clubId) =>
        clubId > GenericClubId && _clubsById.TryGetValue(clubId, out QuickMatchClubEntry? entry)
            ? entry
            : null;

    /// <summary>
    /// Formats a concise one-line summary for one side in Match Setup (tier, squad OVR, tactical style
    /// and club-derived tactical cohesion).
    /// </summary>
    public static string DescribeSide(string sideLabel, int clubId, bool isHome)
    {
        if (_world is null || clubId <= GenericClubId || !_clubsById.TryGetValue(clubId, out QuickMatchClubEntry? entry))
        {
            TeamTacticalProfile fallback = isHome
                ? TeamTacticalProfile.PossessionControl
                : TeamTacticalProfile.DirectCounterattack;
            return $"{sideLabel}: Default (Generic) · balanced attributes · {fallback.Name} (cohesion {fallback.TacticalCohesion01:F2})";
        }

        WorldClubMatchSide side = WorldMatchBridge.PrepareClubSide(_world, new ClubId(clubId));
        float xiOverall = ComputeLineupOverall(_world, side.ShirtPlayers);
        return $"{sideLabel}: {entry.Name} · Div {entry.Tier} · XI OVR {xiOverall:0.0} · " +
               $"{side.Profile.Name} (cohesion {side.Profile.TacticalCohesion01:F2})";
    }

    /// <summary>
    /// Builds the match team setup for the chosen home and away club ids. Returns null when both sides are
    /// <see cref="GenericClubId"/> (or if the world failed to load), preserving the untouched generic match path.
    /// </summary>
    public static QuickMatchTeamSetup? BuildTeamSetup(int homeClubId, int awayClubId)
    {
        if (homeClubId <= GenericClubId && awayClubId <= GenericClubId) return null;
        if (!TryEnsureLoaded(out _) || _world is null) return null;

        WorldClubMatchSide? homeSide = homeClubId > GenericClubId && _clubsById.ContainsKey(homeClubId)
            ? WorldMatchBridge.PrepareClubSide(_world, new ClubId(homeClubId))
            : null;
        WorldClubMatchSide? awaySide = awayClubId > GenericClubId && _clubsById.ContainsKey(awayClubId)
            ? WorldMatchBridge.PrepareClubSide(_world, new ClubId(awayClubId))
            : null;

        if (homeSide is null && awaySide is null) return null;

        return new QuickMatchTeamSetup
        {
            HomeName = homeSide?.ClubName ?? "HOME",
            AwayName = awaySide?.ClubName ?? "AWAY",
            HomeProfile = homeSide?.Profile ?? TeamTacticalProfile.PossessionControl,
            AwayProfile = awaySide?.Profile ?? TeamTacticalProfile.DirectCounterattack,
            HomeLineup = homeSide?.Lineup,
            AwayLineup = awaySide?.Lineup
        };
    }

    private static float ComputeSquadOverall(WorldState world, WorldClub club)
    {
        if (club.Squad.Count == 0) return 0f;

        float sum = 0f;
        int count = 0;
        for (int index = 0; index < club.Squad.Count; index++)
        {
            WorldPlayer player = world.Players[club.Squad[index]];
            if (player.IsRetired) continue;
            sum += player.Attributes.MeanCurrent();
            count++;
        }

        return count == 0 ? 0f : sum / count;
    }

    private static float ComputeLineupOverall(WorldState world, IReadOnlyList<PlayerId> shirts)
    {
        if (shirts.Count == 0) return 0f;

        float sum = 0f;
        for (int index = 0; index < shirts.Count; index++)
        {
            sum += world.Players[shirts[index]].Attributes.MeanCurrent();
        }

        return sum / shirts.Count;
    }
}
