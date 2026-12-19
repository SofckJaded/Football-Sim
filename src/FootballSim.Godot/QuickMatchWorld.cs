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
    string TacticalStyle,
    RgbColor PrimaryColor = default,
    RgbColor SecondaryColor = default);

/// <summary>
/// Cached matchday summary for one Quick Match side (either a world club or the generic balanced team),
/// used by the Matchday Lobby to render XI OVR, tactical identity, cohesion, and kit colours instantly.
/// </summary>
public sealed record QuickMatchSideSummary(
    int ClubId,
    int Tier,
    string DivisionName,
    string Name,
    string ShortCode,
    float XiOverall,
    string TacticalName,
    float TacticalCohesion01,
    RgbColor PrimaryColor,
    RgbColor SecondaryColor,
    bool IsGeneric);

/// <summary>
/// Resolved teams handed from Quick Match Setup into <see cref="MatchClientNode"/>. Either side may be a
/// world club (explicit 11-player lineup + tier-scaled tactical profile) or the generic balanced side
/// (<c>Lineup == null</c>, standard default profile).
/// </summary>
public sealed class QuickMatchTeamSetup
{
    /// <summary>Default primary colour for the generic home side.</summary>
    public static readonly RgbColor DefaultHomePrimary = new(44, 102, 196);

    /// <summary>Default secondary colour for the generic home side.</summary>
    public static readonly RgbColor DefaultHomeSecondary = new(235, 240, 246);

    /// <summary>Default primary colour for the generic away side.</summary>
    public static readonly RgbColor DefaultAwayPrimary = new(206, 66, 78);

    /// <summary>Default secondary colour for the generic away side.</summary>
    public static readonly RgbColor DefaultAwaySecondary = new(235, 240, 246);

    /// <summary>Home world club id, or <see cref="QuickMatchWorld.GenericClubId"/> for the generic side.</summary>
    public int HomeClubId { get; init; } = QuickMatchWorld.GenericClubId;

    /// <summary>Away world club id, or <see cref="QuickMatchWorld.GenericClubId"/> for the generic side.</summary>
    public int AwayClubId { get; init; } = QuickMatchWorld.GenericClubId;

    /// <summary>Home scoreboard display name.</summary>
    public string HomeName { get; init; } = "HOME";

    /// <summary>Away scoreboard display name.</summary>
    public string AwayName { get; init; } = "AWAY";

    /// <summary>Home three-letter scoreboard code.</summary>
    public string HomeShortCode { get; init; } = "HOM";

    /// <summary>Away three-letter scoreboard code.</summary>
    public string AwayShortCode { get; init; } = "AWY";

    /// <summary>Home primary kit colour.</summary>
    public RgbColor HomePrimaryColor { get; init; } = DefaultHomePrimary;

    /// <summary>Home secondary/trim kit colour.</summary>
    public RgbColor HomeSecondaryColor { get; init; } = DefaultHomeSecondary;

    /// <summary>Away primary kit colour.</summary>
    public RgbColor AwayPrimaryColor { get; init; } = DefaultAwayPrimary;

    /// <summary>Away secondary/trim kit colour.</summary>
    public RgbColor AwaySecondaryColor { get; init; } = DefaultAwaySecondary;

    /// <summary>Home engine tactical profile.</summary>
    public TeamTacticalProfile HomeProfile { get; init; } = TeamTacticalProfile.PossessionControl;

    /// <summary>Away engine tactical profile.</summary>
    public TeamTacticalProfile AwayProfile { get; init; } = TeamTacticalProfile.DirectCounterattack;

    /// <summary>Explicit home starting XI, or null for the engine's generic balanced squad.</summary>
    public IReadOnlyList<MatchPlayerSpec>? HomeLineup { get; init; }

    /// <summary>Explicit away starting XI, or null for the engine's generic balanced squad.</summary>
    public IReadOnlyList<MatchPlayerSpec>? AwayLineup { get; init; }

    /// <summary>Optional engine-player-id to surname map for world clubs (1..11 home, 12..22 away).</summary>
    public IReadOnlyDictionary<int, string>? PlayerSurnames { get; init; }

    /// <summary>Optional engine-player-id to world PlayerId map for deterministic per-player appearance seeds.</summary>
    public IReadOnlyDictionary<int, int>? PlayerExternalIds { get; init; }

    /// <summary>Optional engine-player-id to world player age map for age-weighted appearance traits.</summary>
    public IReadOnlyDictionary<int, int>? PlayerAges { get; init; }

    /// <summary>Deterministic home captain engine player id (1..11), or null when generic.</summary>
    public int? HomeCaptainPlayerId { get; init; }

    /// <summary>Deterministic away captain engine player id (12..22), or null when generic.</summary>
    public int? AwayCaptainPlayerId { get; init; }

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
    private static IReadOnlyList<QuickMatchClubEntry> _allClubs = Array.Empty<QuickMatchClubEntry>();
    private static Dictionary<int, IReadOnlyList<QuickMatchClubEntry>> _clubsByTier = new();
    private static Dictionary<int, QuickMatchClubEntry> _clubsById = new();
    private static readonly Dictionary<int, QuickMatchSideSummary> _sideSummaries = new();

    /// <summary>Divisions ordered by tier (1..6), empty if the world pack could not be loaded.</summary>
    public static IReadOnlyList<QuickMatchDivisionEntry> Divisions => _divisions;

    /// <summary>All world clubs ordered by tier then pack order, empty if unavailable.</summary>
    public static IReadOnlyList<QuickMatchClubEntry> AllClubs => _allClubs;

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
                    style,
                    club.PrimaryColor,
                    club.SecondaryColor);

                byId[entry.ClubId] = entry;
                if (!byTier.TryGetValue(entry.Tier, out List<QuickMatchClubEntry>? tierList))
                {
                    tierList = new List<QuickMatchClubEntry>();
                    byTier[entry.Tier] = tierList;
                }

                tierList.Add(entry);
            }

            var frozenByTier = new Dictionary<int, IReadOnlyList<QuickMatchClubEntry>>(byTier.Count);
            var allClubs = new List<QuickMatchClubEntry>(byId.Count);
            for (int d = 0; d < divisions.Count; d++)
            {
                if (byTier.TryGetValue(divisions[d].Tier, out List<QuickMatchClubEntry>? list))
                {
                    frozenByTier[divisions[d].Tier] = list;
                    allClubs.AddRange(list);
                }
            }
            foreach (KeyValuePair<int, List<QuickMatchClubEntry>> pair in byTier)
            {
                if (!frozenByTier.ContainsKey(pair.Key))
                {
                    frozenByTier[pair.Key] = pair.Value;
                    allClubs.AddRange(pair.Value);
                }
            }

            _world = world;
            _divisions = divisions;
            _allClubs = allClubs;
            _clubsByTier = frozenByTier;
            _clubsById = byId;
            _sideSummaries.Clear();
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

    /// <summary>Returns the display name for <paramref name="tier"/>, or a concise fallback.</summary>
    public static string FindDivisionName(int tier)
    {
        for (int i = 0; i < _divisions.Count; i++)
        {
            if (_divisions[i].Tier == tier)
            {
                return _divisions[i].Name;
            }
        }

        return tier > 0 ? $"Division {tier}" : "Exhibition";
    }

    /// <summary>
    /// Returns a cached matchday summary (XI OVR, tactical style, cohesion, kit colours) for
    /// <paramref name="clubId"/> or for the generic balanced Home/Away side when <see cref="GenericClubId"/>.
    /// </summary>
    public static QuickMatchSideSummary GetSideSummary(int clubId, bool isHome)
    {
        if (_world is null || clubId <= GenericClubId || !_clubsById.TryGetValue(clubId, out QuickMatchClubEntry? entry))
        {
            TeamTacticalProfile fallback = isHome
                ? TeamTacticalProfile.PossessionControl
                : TeamTacticalProfile.DirectCounterattack;
            return new QuickMatchSideSummary(
                GenericClubId,
                0,
                "Exhibition · Balanced XI",
                isHome ? "Default Home" : "Default Away",
                isHome ? "HOM" : "AWY",
                70.0f,
                fallback.Name,
                fallback.TacticalCohesion01,
                isHome ? QuickMatchTeamSetup.DefaultHomePrimary : QuickMatchTeamSetup.DefaultAwayPrimary,
                isHome ? QuickMatchTeamSetup.DefaultHomeSecondary : QuickMatchTeamSetup.DefaultAwaySecondary,
                IsGeneric: true);
        }

        if (_sideSummaries.TryGetValue(clubId, out QuickMatchSideSummary? cached))
        {
            return cached;
        }

        WorldClubMatchSide side = WorldMatchBridge.PrepareClubSide(_world, new ClubId(clubId));
        float xiOverall = ComputeLineupOverall(_world, side.ShirtPlayers);
        string shortCode = !string.IsNullOrWhiteSpace(entry.ShortCode) ? entry.ShortCode : (isHome ? "HOM" : "AWY");
        var summary = new QuickMatchSideSummary(
            entry.ClubId,
            entry.Tier,
            FindDivisionName(entry.Tier),
            entry.Name,
            shortCode,
            xiOverall,
            side.Profile.Name,
            side.Profile.TacticalCohesion01,
            entry.PrimaryColor,
            entry.SecondaryColor,
            IsGeneric: false);
        _sideSummaries[clubId] = summary;
        return summary;
    }

    /// <summary>
    /// Formats a concise one-line summary for one side in Match Setup (tier, squad OVR, tactical style
    /// and club-derived tactical cohesion).
    /// </summary>
    public static string DescribeSide(string sideLabel, int clubId, bool isHome)
    {
        QuickMatchSideSummary summary = GetSideSummary(clubId, isHome);
        if (summary.IsGeneric)
        {
            return $"{sideLabel}: Default (Generic) · balanced attributes · {summary.TacticalName} (cohesion {summary.TacticalCohesion01:F2})";
        }

        return $"{sideLabel}: {summary.Name} · Div {summary.Tier} · XI OVR {summary.XiOverall:0.0} · " +
               $"{summary.TacticalName} (cohesion {summary.TacticalCohesion01:F2})";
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

        var surnames = new Dictionary<int, string>(22);
        var externalIds = new Dictionary<int, int>(22);
        var ages = new Dictionary<int, int>(22);
        int? homeCaptainId = null;
        int? awayCaptainId = null;

        if (homeSide is not null)
        {
            homeCaptainId = PopulateSideMetadata(_world, homeSide, baseEngineId: 1, surnames, externalIds, ages);
        }

        if (awaySide is not null)
        {
            awayCaptainId = PopulateSideMetadata(_world, awaySide, baseEngineId: 12, surnames, externalIds, ages);
        }

        return new QuickMatchTeamSetup
        {
            HomeClubId = homeSide?.ClubId.Value ?? GenericClubId,
            AwayClubId = awaySide?.ClubId.Value ?? GenericClubId,
            HomeName = homeSide?.ClubName ?? "HOME",
            AwayName = awaySide?.ClubName ?? "AWAY",
            HomeShortCode = homeSide is not null && !string.IsNullOrWhiteSpace(homeSide.ShortCode) ? homeSide.ShortCode : "HOM",
            AwayShortCode = awaySide is not null && !string.IsNullOrWhiteSpace(awaySide.ShortCode) ? awaySide.ShortCode : "AWY",
            HomePrimaryColor = homeSide?.PrimaryColor ?? QuickMatchTeamSetup.DefaultHomePrimary,
            HomeSecondaryColor = homeSide?.SecondaryColor ?? QuickMatchTeamSetup.DefaultHomeSecondary,
            AwayPrimaryColor = awaySide?.PrimaryColor ?? QuickMatchTeamSetup.DefaultAwayPrimary,
            AwaySecondaryColor = awaySide?.SecondaryColor ?? QuickMatchTeamSetup.DefaultAwaySecondary,
            HomeProfile = homeSide?.Profile ?? TeamTacticalProfile.PossessionControl,
            AwayProfile = awaySide?.Profile ?? TeamTacticalProfile.DirectCounterattack,
            HomeLineup = homeSide?.Lineup,
            AwayLineup = awaySide?.Lineup,
            PlayerSurnames = surnames.Count > 0 ? surnames : null,
            PlayerExternalIds = externalIds.Count > 0 ? externalIds : null,
            PlayerAges = ages.Count > 0 ? ages : null,
            HomeCaptainPlayerId = homeCaptainId,
            AwayCaptainPlayerId = awayCaptainId
        };
    }

    private static int? PopulateSideMetadata(
        WorldState world,
        WorldClubMatchSide side,
        int baseEngineId,
        Dictionary<int, string> surnames,
        Dictionary<int, int> externalIds,
        Dictionary<int, int> ages)
    {
        int? captainEngineId = null;
        int bestAge = -1;
        float bestOvr = -1f;
        int bestShirt = int.MaxValue;

        for (int i = 0; i < side.ShirtPlayers.Count; i++)
        {
            int engineId = baseEngineId + i;
            PlayerId worldId = side.ShirtPlayers[i];
            WorldPlayer wp = world.Players[worldId];

            surnames[engineId] = wp.LastName.ToUpperInvariant();
            externalIds[engineId] = worldId.Value;
            ages[engineId] = wp.Age;

            bool isKeeper = i < side.Lineup.Count
                ? side.Lineup[i].Role == TacticalRole.Goalkeeper
                : i == 0;
            if (isKeeper) continue;

            float ovr = wp.Attributes.MeanCurrent();
            int shirt = i < side.Lineup.Count ? (side.Lineup[i].ShirtNumber ?? (i + 1)) : i + 1;
            if (wp.Age > bestAge ||
                (wp.Age == bestAge && ovr > bestOvr + 1e-4f) ||
                (wp.Age == bestAge && MathF.Abs(ovr - bestOvr) <= 1e-4f && shirt < bestShirt))
            {
                bestAge = wp.Age;
                bestOvr = ovr;
                bestShirt = shirt;
                captainEngineId = engineId;
            }
        }

        return captainEngineId;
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
