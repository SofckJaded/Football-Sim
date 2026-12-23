using System;
using System.Collections.Generic;
using FootballSim.Core;
using FootballSim.World.Career;
using FootballSim.World.Core;
using FootballSim.World.Data;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;

namespace FootballSim.World.Bridge;

/// <summary>
/// One world club packaged as a match-engine side (display identity, tier-scaled tactical profile,
/// shirt-ordered player ids and engine player specs). Shared by exhibition matches and quick-match
/// club selection so a club plays identically outside Career Mode.
/// </summary>
public sealed class WorldClubMatchSide
{
    /// <summary>The club's world id.</summary>
    public ClubId ClubId { get; init; }

    /// <summary>Club display name.</summary>
    public string ClubName { get; init; } = string.Empty;

    /// <summary>Three-character short code from the world pack.</summary>
    public string ShortCode { get; init; } = string.Empty;

    /// <summary>Primary kit colour from the world pack.</summary>
    public RgbColor PrimaryColor { get; init; } = new(44, 102, 196);

    /// <summary>Secondary/trim kit colour from the world pack.</summary>
    public RgbColor SecondaryColor { get; init; } = new(235, 240, 246);

    /// <summary>Division tier (1 = top flight .. 6 = amateur).</summary>
    public int Tier { get; init; }

    /// <summary>The manager's engine tactical profile with club-derived tactical cohesion.</summary>
    public TeamTacticalProfile Profile { get; init; } = null!;

    /// <summary>
    /// World players assigned to engine shirts, index 0 = shirt 1 (goalkeeper). Length is
    /// <see cref="WorldMatchBridge.PlayersPerTeam"/>.
    /// </summary>
    public IReadOnlyList<PlayerId> ShirtPlayers { get; init; } = Array.Empty<PlayerId>();

    /// <summary>Shirt-ordered engine player specs ready for <see cref="PreMatchConfig"/>.</summary>
    public IReadOnlyList<MatchPlayerSpec> Lineup { get; init; } = Array.Empty<MatchPlayerSpec>();
}

/// <summary>
/// One prepared live match (stage W5): the engine configuration, the two world lineups, the engine-shirt to
/// world-player mapping and the human lock. It is the handoff object between
/// <see cref="Career.CareerSession.PrepareHumanLiveMatch"/> (which decides the fixture and lineups) and the
/// live-match frontend (W6/W7), which runs a <see cref="MatchSimulationEngine"/> from <see cref="Config"/> and
/// returns <see cref="WorldMatchBridge.BuildLiveMatchReport"/> to the career.
/// </summary>
public sealed class WorldMatchSetup
{
    /// <summary>The fixture being played.</summary>
    public MatchId FixtureId { get; init; }

    /// <summary>The match engine configuration built from the two world squads.</summary>
    public PreMatchConfig Config { get; init; } = null!;

    /// <summary>Home club.</summary>
    public ClubId HomeClubId { get; init; }

    /// <summary>Away club.</summary>
    public ClubId AwayClubId { get; init; }

    /// <summary>The home manager's engine tactical profile (the one put on <see cref="Config"/>).</summary>
    public TeamTacticalProfile HomeProfile { get; init; } = null!;

    /// <summary>The away manager's engine tactical profile (the one put on <see cref="Config"/>).</summary>
    public TeamTacticalProfile AwayProfile { get; init; } = null!;

    /// <summary>Home club display name.</summary>
    public string HomeClubName { get; init; } = string.Empty;

    /// <summary>Away club display name.</summary>
    public string AwayClubName { get; init; } = string.Empty;

    /// <summary>Home club three-character short code.</summary>
    public string HomeShortCode { get; init; } = string.Empty;

    /// <summary>Away club three-character short code.</summary>
    public string AwayShortCode { get; init; } = string.Empty;

    /// <summary>Home club primary kit colour.</summary>
    public RgbColor HomePrimaryColor { get; init; } = new(44, 102, 196);

    /// <summary>Home club secondary/trim kit colour.</summary>
    public RgbColor HomeSecondaryColor { get; init; } = new(235, 240, 246);

    /// <summary>Away club primary kit colour.</summary>
    public RgbColor AwayPrimaryColor { get; init; } = new(206, 66, 78);

    /// <summary>Away club secondary/trim kit colour.</summary>
    public RgbColor AwaySecondaryColor { get; init; } = new(235, 240, 246);

    /// <summary>
    /// World players assigned to the home engine shirts, index 0 = shirt 1 (the goalkeeper). Length is
    /// <see cref="PreMatchConfig.PlayersPerTeam"/>.
    /// </summary>
    public IReadOnlyList<PlayerId> HomeShirtPlayers { get; init; } = Array.Empty<PlayerId>();

    /// <summary>World players assigned to the away engine shirts, index 0 = shirt 1.</summary>
    public IReadOnlyList<PlayerId> AwayShirtPlayers { get; init; } = Array.Empty<PlayerId>();

    /// <summary>World players on the home substitutes' bench (Stage C5).</summary>
    public IReadOnlyList<PlayerId> HomeBenchPlayers { get; init; } = Array.Empty<PlayerId>();

    /// <summary>World players on the away substitutes' bench (Stage C5).</summary>
    public IReadOnlyList<PlayerId> AwayBenchPlayers { get; init; } = Array.Empty<PlayerId>();

    /// <summary>Pre-built engine player specs corresponding 1-to-1 with <see cref="HomeBenchPlayers"/> (Stage C5).</summary>
    public IReadOnlyList<MatchPlayerSpec> HomeBenchSpecs { get; init; } = Array.Empty<MatchPlayerSpec>();

    /// <summary>Pre-built engine player specs corresponding 1-to-1 with <see cref="AwayBenchPlayers"/> (Stage C5).</summary>
    public IReadOnlyList<MatchPlayerSpec> AwayBenchSpecs { get; init; } = Array.Empty<MatchPlayerSpec>();

    /// <summary>The career player's world id, when he is in the starting XI or on the bench.</summary>
    public PlayerId? HumanPlayerId { get; init; }

    /// <summary>The career player's engine id (home 1..11, away 12..22), or null when he is not starting.</summary>
    public int? HumanEnginePlayerId { get; init; }

    /// <summary>True when the career player starts the match on the substitutes' bench (Stage C5).</summary>
    public bool HumanStartsOnBench { get; init; }

    /// <summary>True when the career player's club is the home side.</summary>
    public bool HumanIsHome { get; init; }

    /// <summary>The match seed the engine's random streams derive from.</summary>
    public ulong MatchSeed { get; init; }

    /// <summary>True when the match is a domestic cup tie.</summary>
    public bool IsCupTie { get; init; }

    /// <summary>True when the match is a non-competitive free-agent trial scrimmage (Stage C3).</summary>
    public bool IsTrialMatch { get; init; }

    /// <summary>Host club id for a trial scrimmage, or <see cref="ClubId.None"/> for normal matches.</summary>
    public ClubId TrialClubId { get; init; }

    /// <summary>Canonical 90-minute scale reported to the career/growth systems for full-match participants.</summary>
    public int ReportedMatchMinutes { get; init; } = 90;
}

/// <summary>
/// The match bridge (stage W5): converts two world squads into a real <see cref="MatchSimulationEngine"/> match
/// and reads the finished match back into the living world's <see cref="LiveMatchReport"/>.
///
/// <para><b>Mapping.</b> The engine always lines up in its own eleven-a-side shirt formation, so the bridge
/// assigns the world manager's chosen XI to engine shirts by role suitability (keeper first, then shirts in
/// order of the engine formation), with ties broken by the lower <see cref="PlayerId"/>. Attributes and
/// tendencies come from <see cref="AttributeMapper"/>; the club manager's <see cref="TeamTacticalProfile"/> is
/// passed straight through, because the world and the engine share that vocabulary.</para>
///
/// <para><b>Determinism.</b> The match seed is a pure function of the world seed and the fixture id, so the
/// same fixture always plays the same live match when the same lineups are fielded. The bridge itself consumes
/// no world random stream and mutates no world state: the career layer commits the returned report through the
/// same applier a quick-simulated fixture uses.</para>
///
/// <para><b>v1 limitations (documented).</b> The engine has no substitutions or in-match injuries, so only the
/// starting XI takes the field and <see cref="LiveMatchReport.Injuries"/> is always empty; a level cup tie is
/// settled by a deterministic shoot-out simulated here (the engine itself has no shoot-out phase). Team
/// statistics the engine does not count (corners, fouls, offsides) are reported as zero.</para>
/// </summary>
public static class WorldMatchBridge
{
    /// <summary>Engine players per team the bridge builds (the world's formations are eleven-a-side).</summary>
    public const int PlayersPerTeam = 11;

    /// <summary>Fork ordinal of the deterministic shoot-out stream (kept clear of engine streams).</summary>
    private const ulong ShootoutForkOrdinal = 6_100_000UL;

    /// <summary>Shoot-out kicks per side in the first five-round series.</summary>
    private const int ShootoutRegulationKicks = 5;

    /// <summary>Hard cap on shoot-out rounds so a pathological tie can never loop.</summary>
    private const int ShootoutMaximumRounds = 40;

    /// <summary>Builds the setup for the human's match from the two selected lineups.</summary>
    /// <param name="world">The world the fixture belongs to.</param>
    /// <param name="fixture">The fixture to play.</param>
    /// <param name="homeLineup">The home club's selected XI and bench.</param>
    /// <param name="awayLineup">The away club's selected XI and bench.</param>
    /// <param name="humanPlayerId">The career player to lock (starter or bench sub), or null for a fully AI match.</param>
    /// <param name="halfDurationSeconds">Simulated seconds per half (2700 = a real 45-minute half).</param>
    /// <param name="matchSeed">Optional explicit engine seed (default: derived from the world seed and fixture).</param>
    /// <param name="reportedMatchMinutes">Canonical match minutes for a full game (default 90).</param>
    /// <returns>The prepared match.</returns>
    /// <exception cref="ArgumentNullException">Any reference argument is null.</exception>
    /// <exception cref="ArgumentException">
    /// The lineups do not belong to the fixture's clubs, or a lineup has the wrong size.
    /// </exception>
    /// <exception cref="InvalidOperationException">A club has no manager or a squad is too small.</exception>
    public static WorldMatchSetup PrepareMatch(
        WorldState world,
        WorldFixture fixture,
        SelectedLineup homeLineup,
        SelectedLineup awayLineup,
        PlayerId? humanPlayerId = null,
        float halfDurationSeconds = 2700f,
        ulong? matchSeed = null,
        int reportedMatchMinutes = 90)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(homeLineup);
        ArgumentNullException.ThrowIfNull(awayLineup);
        if (reportedMatchMinutes is < 1 or > 120)
        {
            throw new ArgumentOutOfRangeException(
                nameof(reportedMatchMinutes), reportedMatchMinutes, "Reported match minutes must be in 1..120.");
        }

        if (homeLineup.ClubId != fixture.HomeClubId || awayLineup.ClubId != fixture.AwayClubId)
        {
            throw new ArgumentException(
                $"The lineups ({homeLineup.ClubId} v {awayLineup.ClubId}) do not match fixture {fixture.Id} " +
                $"({fixture.HomeClubId} v {fixture.AwayClubId}).");
        }

        if (homeLineup.StartingXI.Count != PlayersPerTeam || awayLineup.StartingXI.Count != PlayersPerTeam)
        {
            throw new ArgumentException("Both lineups must field exactly eleven starting players.");
        }

        WorldClub home = world.Clubs[fixture.HomeClubId];
        WorldClub away = world.Clubs[fixture.AwayClubId];
        TeamTacticalProfile homeProfile = ManagerProfileOf(world, home);
        TeamTacticalProfile awayProfile = ManagerProfileOf(world, away);

        PlayerId[] homeShirts = AssignShirts(world, homeLineup);
        PlayerId[] awayShirts = AssignShirts(world, awayLineup);

        var homeSpecs = new MatchPlayerSpec[PlayersPerTeam];
        var awaySpecs = new MatchPlayerSpec[PlayersPerTeam];
        for (int shirt = 1; shirt <= PlayersPerTeam; shirt++)
        {
            homeSpecs[shirt - 1] = BuildSpec(world, homeShirts[shirt - 1], ResolveShirtRole(homeLineup, homeShirts[shirt - 1], shirt));
            awaySpecs[shirt - 1] = BuildSpec(world, awayShirts[shirt - 1], ResolveShirtRole(awayLineup, awayShirts[shirt - 1], shirt));
        }

        PlayerId[] homeBench = CopyPlayers(homeLineup.Bench);
        PlayerId[] awayBench = CopyPlayers(awayLineup.Bench);
        MatchPlayerSpec[] homeBenchSpecs = BuildBenchSpecs(world, homeBench, humanPlayerId);
        MatchPlayerSpec[] awayBenchSpecs = BuildBenchSpecs(world, awayBench, humanPlayerId);

        ulong seed = matchSeed ?? DeriveMatchSeed(world, fixture);
        int? humanEngineId = null;
        bool humanIsHome = false;
        bool humanStartsOnBench = false;
        bool humanInSquad = false;

        if (humanPlayerId is { IsValid: true } human)
        {
            for (int index = 0; index < homeShirts.Length; index++)
            {
                if (homeShirts[index] != human) continue;
                humanEngineId = index + 1;
                humanIsHome = true;
                humanInSquad = true;
                break;
            }

            if (!humanInSquad)
            {
                for (int index = 0; index < awayShirts.Length; index++)
                {
                    if (awayShirts[index] != human) continue;
                    humanEngineId = PlayersPerTeam + index + 1;
                    humanInSquad = true;
                    break;
                }
            }

            if (!humanInSquad)
            {
                if (ContainsShirt(homeBench, human))
                {
                    humanIsHome = true;
                    humanStartsOnBench = true;
                    humanInSquad = true;
                }
                else if (ContainsShirt(awayBench, human))
                {
                    humanIsHome = false;
                    humanStartsOnBench = true;
                    humanInSquad = true;
                }
            }
        }

        var config = new PreMatchConfig
        {
            Seed = seed,
            PlayersPerTeam = PlayersPerTeam,
            HalfDurationSeconds = halfDurationSeconds,
            DesignatedHumanPlayerId = humanEngineId,
            HomeProfile = homeProfile,
            AwayProfile = awayProfile,
            HomeLineup = homeSpecs,
            AwayLineup = awaySpecs
        };

        return new WorldMatchSetup
        {
            FixtureId = fixture.Id,
            Config = config,
            HomeClubId = home.Id,
            AwayClubId = away.Id,
            HomeProfile = homeProfile,
            AwayProfile = awayProfile,
            HomeClubName = home.Name,
            AwayClubName = away.Name,
            HomeShortCode = home.ShortCode,
            AwayShortCode = away.ShortCode,
            HomePrimaryColor = home.PrimaryColor,
            HomeSecondaryColor = home.SecondaryColor,
            AwayPrimaryColor = away.PrimaryColor,
            AwaySecondaryColor = away.SecondaryColor,
            HomeShirtPlayers = homeShirts,
            AwayShirtPlayers = awayShirts,
            HomeBenchPlayers = homeBench,
            AwayBenchPlayers = awayBench,
            HomeBenchSpecs = homeBenchSpecs,
            AwayBenchSpecs = awayBenchSpecs,
            HumanPlayerId = humanInSquad ? humanPlayerId : null,
            HumanEnginePlayerId = humanEngineId,
            HumanStartsOnBench = humanStartsOnBench,
            HumanIsHome = humanIsHome,
            MatchSeed = seed,
            IsCupTie = fixture.IsCupTie,
            ReportedMatchMinutes = reportedMatchMinutes
        };
    }

    /// <summary>Builds a prepared match for a fixture with both managers selecting their own strongest XI.</summary>
    /// <param name="world">The world the fixture belongs to.</param>
    /// <param name="fixture">The fixture to play.</param>
    /// <param name="humanPlayerId">The career player to lock, or null.</param>
    /// <param name="halfDurationSeconds">Simulated seconds per half.</param>
    /// <returns>The prepared match.</returns>
    public static WorldMatchSetup PrepareMatch(
        WorldState world,
        WorldFixture fixture,
        PlayerId? humanPlayerId = null,
        float halfDurationSeconds = 2700f)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(fixture);

        SelectedLineup home = SquadSelector.Select(world, world.Clubs[fixture.HomeClubId]);
        SelectedLineup away = SquadSelector.Select(world, world.Clubs[fixture.AwayClubId]);
        return PrepareMatch(world, fixture, home, away, humanPlayerId, halfDurationSeconds);
    }

    /// <summary>
    /// Packages one world club as a match-engine side using its manager's strongest XI, role-matched
    /// shirts, mapped attributes/tendencies and tier-scaled tactical cohesion.
    /// </summary>
    /// <param name="world">The world containing the club.</param>
    /// <param name="clubId">The club to prepare.</param>
    /// <returns>A complete, engine-ready club side.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="world"/> is null.</exception>
    /// <exception cref="KeyNotFoundException"><paramref name="clubId"/> does not exist in <paramref name="world"/>.</exception>
    public static WorldClubMatchSide PrepareClubSide(WorldState world, ClubId clubId)
    {
        ArgumentNullException.ThrowIfNull(world);

        WorldClub club = world.Clubs[clubId];
        SelectedLineup selected = SquadSelector.Select(world, club);
        if (selected.StartingXI.Count != PlayersPerTeam)
        {
            throw new InvalidOperationException(
                $"Club '{club.Name}' selected {selected.StartingXI.Count} starters; expected {PlayersPerTeam}.");
        }

        PlayerId[] shirts = AssignShirts(world, selected);
        var specs = new MatchPlayerSpec[PlayersPerTeam];
        for (int shirt = 1; shirt <= PlayersPerTeam; shirt++)
        {
            specs[shirt - 1] = BuildSpec(world, shirts[shirt - 1], ResolveShirtRole(selected, shirts[shirt - 1], shirt));
        }

        return new WorldClubMatchSide
        {
            ClubId = club.Id,
            ClubName = club.Name,
            ShortCode = club.ShortCode,
            PrimaryColor = club.PrimaryColor,
            SecondaryColor = club.SecondaryColor,
            Tier = club.Tier,
            Profile = ManagerProfileOf(world, club),
            ShirtPlayers = shirts,
            Lineup = specs
        };
    }

    /// <summary>
    /// Builds a standalone exhibition match between any two clubs in <paramref name="world"/> (including
    /// cross-division matchups or mirror matches) without requiring a scheduled <see cref="WorldFixture"/>
    /// or an active career. Both sides use the exact same squad selection, attribute mapping and
    /// tier-scaled tactical cohesion as career matches.
    /// </summary>
    /// <param name="world">The world containing both clubs.</param>
    /// <param name="homeClubId">The home club.</param>
    /// <param name="awayClubId">The away club (may equal <paramref name="homeClubId"/> for a mirror match).</param>
    /// <param name="humanEnginePlayerId">Optional locked human engine id (1..11 home, 12..22 away), or null for full AI.</param>
    /// <param name="halfDurationSeconds">Simulated seconds per half.</param>
    /// <param name="matchSeed">Optional explicit engine seed (default: derived deterministically from the world seed and club ids).</param>
    /// <returns>The prepared exhibition match.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="world"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="humanEnginePlayerId"/> is outside 1..22 or <paramref name="halfDurationSeconds"/> is non-positive.
    /// </exception>
    public static WorldMatchSetup PrepareExhibitionMatch(
        WorldState world,
        ClubId homeClubId,
        ClubId awayClubId,
        int? humanEnginePlayerId = null,
        float halfDurationSeconds = 2700f,
        ulong? matchSeed = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (!float.IsFinite(halfDurationSeconds) || halfDurationSeconds <= 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(halfDurationSeconds), halfDurationSeconds, "Half duration must be finite and positive.");
        }

        int maxEnginePlayerId = PlayersPerTeam * 2;
        if (humanEnginePlayerId is int lockedId && (lockedId < 1 || lockedId > maxEnginePlayerId))
        {
            throw new ArgumentOutOfRangeException(
                nameof(humanEnginePlayerId), lockedId,
                $"Human engine player id must be between 1 and {maxEnginePlayerId}.");
        }

        WorldClubMatchSide home = PrepareClubSide(world, homeClubId);
        WorldClubMatchSide away = PrepareClubSide(world, awayClubId);

        ulong seed = matchSeed ?? DeriveExhibitionSeed(world, homeClubId, awayClubId);

        PlayerId? humanWorldPlayerId = null;
        bool humanIsHome = false;
        if (humanEnginePlayerId is int engineId)
        {
            if (engineId <= PlayersPerTeam)
            {
                humanWorldPlayerId = home.ShirtPlayers[engineId - 1];
                humanIsHome = true;
            }
            else
            {
                humanWorldPlayerId = away.ShirtPlayers[engineId - PlayersPerTeam - 1];
            }
        }

        var config = new PreMatchConfig
        {
            Seed = seed,
            PlayersPerTeam = PlayersPerTeam,
            HalfDurationSeconds = halfDurationSeconds,
            DesignatedHumanPlayerId = humanEnginePlayerId,
            HomeProfile = home.Profile,
            AwayProfile = away.Profile,
            HomeLineup = home.Lineup,
            AwayLineup = away.Lineup
        };

        return new WorldMatchSetup
        {
            FixtureId = MatchId.None,
            Config = config,
            HomeClubId = home.ClubId,
            AwayClubId = away.ClubId,
            HomeProfile = home.Profile,
            AwayProfile = away.Profile,
            HomeClubName = home.ClubName,
            AwayClubName = away.ClubName,
            HomeShortCode = home.ShortCode,
            AwayShortCode = away.ShortCode,
            HomePrimaryColor = home.PrimaryColor,
            HomeSecondaryColor = home.SecondaryColor,
            AwayPrimaryColor = away.PrimaryColor,
            AwaySecondaryColor = away.SecondaryColor,
            HomeShirtPlayers = home.ShirtPlayers,
            AwayShirtPlayers = away.ShirtPlayers,
            HumanPlayerId = humanWorldPlayerId,
            HumanEnginePlayerId = humanEnginePlayerId,
            HumanIsHome = humanIsHome,
            MatchSeed = seed,
            IsCupTie = false
        };
    }

    /// <summary>
    /// Prepares a playable/simmable free-agent trial scrimmage (Stage C3): Home = host club's First-Team/Youth XI
    /// with the human locked into their <see cref="WorldPlayer.PrimaryPosition"/>, Away = host club's Reserves/Trialists XI
    /// (padded from local club players if needed). Defaults to a shortened 2×20 min equivalent half duration.
    /// </summary>
    public static WorldMatchSetup PrepareTrialMatch(
        WorldState world,
        ClubId clubId,
        PlayerId humanPlayerId,
        float halfDurationSeconds = 1200f,
        ulong? matchSeed = null)
    {
        ArgumentNullException.ThrowIfNull(world);
        if (!world.Clubs.TryGet(clubId, out WorldClub? club) || club is null)
        {
            throw new ArgumentException($"Trial club {clubId} does not exist in the world.", nameof(clubId));
        }
        if (!world.Players.TryGet(humanPlayerId, out WorldPlayer? human) || human is null)
        {
            throw new ArgumentException($"Human player {humanPlayerId} does not exist in the world.", nameof(humanPlayerId));
        }
        if (!float.IsFinite(halfDurationSeconds) || halfDurationSeconds <= 0f)
        {
            throw new ArgumentOutOfRangeException(
                nameof(halfDurationSeconds), halfDurationSeconds, "Half duration must be finite and positive.");
        }

        // Home side: club's best XI with the human triallist placed in the shirt closest to PrimaryPosition.
        SelectedLineup clubLineup = SquadSelector.Select(world, club);
        PlayerId[] homeShirts = AssignShirts(world, clubLineup);

        int humanShirtIndex = PreferredShirtIndexForPosition(human.PrimaryPosition);
        // Ensure we don't duplicate the human if somehow already in the club's squad.
        int existingIndex = Array.IndexOf(homeShirts, humanPlayerId);
        if (existingIndex >= 0 && existingIndex != humanShirtIndex)
        {
            homeShirts[existingIndex] = homeShirts[humanShirtIndex];
        }
        homeShirts[humanShirtIndex] = humanPlayerId;

        // Away side: club's remaining squad players (reserves/bench), topped up from another club in the same tier
        // so both sides always field 11 distinct players.
        var awayPool = new List<PlayerId>(PlayersPerTeam);
        for (int i = 0; i < club.Squad.Count && awayPool.Count < PlayersPerTeam; i++)
        {
            PlayerId pid = club.Squad[i];
            if (pid == humanPlayerId || ContainsShirt(homeShirts, pid)) continue;
            awayPool.Add(pid);
        }

        if (awayPool.Count < PlayersPerTeam)
        {
            IReadOnlyList<WorldClub> peers = world.Clubs.InTier(club.Tier);
            for (int c = 0; c < peers.Count && awayPool.Count < PlayersPerTeam; c++)
            {
                WorldClub peer = peers[c];
                if (peer.Id == club.Id) continue;
                for (int s = 0; s < peer.Squad.Count && awayPool.Count < PlayersPerTeam; s++)
                {
                    PlayerId pid = peer.Squad[s];
                    if (pid == humanPlayerId || ContainsShirt(homeShirts, pid) || awayPool.Contains(pid)) continue;
                    awayPool.Add(pid);
                }
            }
        }

        PlayerId[] awayShirts = AssignShirts(world, awayPool);

        var homeLineup = new MatchPlayerSpec[PlayersPerTeam];
        var awayLineup = new MatchPlayerSpec[PlayersPerTeam];
        for (int i = 0; i < PlayersPerTeam; i++)
        {
            TacticalRole role = FormationRoleOf(i + 1);
            homeLineup[i] = BuildSpec(world, homeShirts[i], role);
            awayLineup[i] = BuildSpec(world, awayShirts[i], role);
        }

        TeamTacticalProfile homeProfile = ManagerProfileOf(world, club);
        TeamTacticalProfile awayProfile = ManagerProfileOf(world, club);

        ulong seed = matchSeed ?? DeriveTrialSeed(world, clubId, humanPlayerId);
        int humanEngineId = humanShirtIndex + 1;

        var config = new PreMatchConfig
        {
            Seed = seed,
            PlayersPerTeam = PlayersPerTeam,
            HalfDurationSeconds = halfDurationSeconds,
            DesignatedHumanPlayerId = humanEngineId,
            HomeProfile = homeProfile,
            AwayProfile = awayProfile,
            HomeLineup = homeLineup,
            AwayLineup = awayLineup
        };

        return new WorldMatchSetup
        {
            FixtureId = MatchId.None,
            Config = config,
            HomeClubId = club.Id,
            AwayClubId = club.Id,
            HomeProfile = homeProfile,
            AwayProfile = awayProfile,
            HomeClubName = $"{club.Name} XI",
            AwayClubName = $"{club.Name} Reserves",
            HomeShortCode = club.ShortCode,
            AwayShortCode = "RES",
            HomePrimaryColor = club.PrimaryColor,
            HomeSecondaryColor = club.SecondaryColor,
            AwayPrimaryColor = club.SecondaryColor,
            AwaySecondaryColor = club.PrimaryColor,
            HomeShirtPlayers = homeShirts,
            AwayShirtPlayers = awayShirts,
            HumanPlayerId = humanPlayerId,
            HumanEnginePlayerId = humanEngineId,
            HumanIsHome = true,
            MatchSeed = seed,
            IsCupTie = false,
            IsTrialMatch = true,
            TrialClubId = club.Id,
            ReportedMatchMinutes = Math.Clamp((int)MathF.Round(halfDurationSeconds * 2f / 60f), 20, 90)
        };
    }

    private static int PreferredShirtIndexForPosition(PlayerPosition position)
    {
        for (int i = 0; i < PlayersPerTeam; i++)
        {
            if (FormationPositionOf(i + 1) == position) return i;
        }

        // Fall back by broad role group if the 4-3-3/4-4-2 default shirt map doesn't have the exact slot.
        return position switch
        {
            PlayerPosition.GK => 0,
            PlayerPosition.LB => 1,
            PlayerPosition.CB => 2,
            PlayerPosition.RB => 4,
            PlayerPosition.CDM => 5,
            PlayerPosition.CM => 6,
            PlayerPosition.CAM => 7,
            PlayerPosition.LW => 8,
            PlayerPosition.RW => 10,
            PlayerPosition.CF => 9,
            PlayerPosition.ST => 9,
            _ => 9
        };
    }

    private static ulong DeriveTrialSeed(WorldState world, ClubId clubId, PlayerId humanPlayerId) =>
        WorldRng.For(world.Seed, WorldRandomStream.Trials)
            .Fork((ulong)world.Season * 100_000UL + (ulong)world.Week * 1_000UL + (ulong)clubId.Value * 31UL + (ulong)humanPlayerId.Value)
            .Seed;

    /// <summary>Creates the engine for a prepared match.</summary>
    /// <param name="setup">The prepared match.</param>
    /// <returns>A match engine positioned at kick-off.</returns>
    public static MatchSimulationEngine CreateEngine(WorldMatchSetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        return new MatchSimulationEngine(setup.Config);
    }

    /// <summary>
    /// Steps the engine until full time. The loop is bounded by the configured half lengths plus a generous
    /// stoppage allowance, so a broken fixture throws instead of hanging.
    /// </summary>
    /// <param name="engine">The engine to advance.</param>
    /// <exception cref="ArgumentNullException"><paramref name="engine"/> is null.</exception>
    /// <exception cref="InvalidOperationException">The match did not reach full time within the bound.</exception>
    public static void RunToFullTime(MatchSimulationEngine engine, MatchSubstitutionDirector? substitutionDirector = null)
    {
        ArgumentNullException.ThrowIfNull(engine);

        int maximumTicks = (int)(2f * engine.Config.HalfDurationSeconds / SimConstants.FixedDeltaTime) + 20_000;
        int guard = 0;
        while (engine.Rules.Phase != MatchPhase.FullTime)
        {
            engine.StepTick();
            substitutionDirector?.Evaluate(engine);
            if (++guard > maximumTicks)
            {
                throw new InvalidOperationException(
                    $"The match did not reach full time within {maximumTicks} ticks (phase {engine.Rules.Phase}).");
            }
        }
    }

    /// <summary>Simulates a prepared match headlessly and returns the career-facing report.</summary>
    /// <param name="world">The world the fixture belongs to (players are resolved from it).</param>
    /// <param name="setup">The prepared match.</param>
    /// <returns>The finished match report.</returns>
    public static LiveMatchReport SimulateHeadless(WorldState world, WorldMatchSetup setup)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(setup);

        MatchSimulationEngine engine = CreateEngine(setup);
        MatchSubstitutionDirector? director =
            setup.HomeBenchPlayers.Count > 0 || setup.AwayBenchPlayers.Count > 0
                ? new MatchSubstitutionDirector(world, setup)
                : null;
        RunToFullTime(engine, director);
        return BuildLiveMatchReport(world, setup, engine);
    }

    /// <summary>
    /// Reads a finished engine match back into the living world's report: the scoreline, one
    /// <see cref="PlayerMatchLine"/> per player who took the field, cards, team statistics and — for a level
    /// cup tie — a deterministic shoot-out.
    /// </summary>
    /// <param name="world">The world the fixture belongs to (players are resolved from it).</param>
    /// <param name="setup">The prepared match the engine was created from.</param>
    /// <param name="engine">The finished match engine.</param>
    /// <returns>The report to hand to the career layer.</returns>
    /// <exception cref="ArgumentNullException">Any argument is null.</exception>
    /// <exception cref="InvalidOperationException">The engine has not reached full time.</exception>
    public static LiveMatchReport BuildLiveMatchReport(
        WorldState world, WorldMatchSetup setup, MatchSimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(engine);

        if (engine.Rules.Phase != MatchPhase.FullTime)
        {
            throw new InvalidOperationException(
                $"The match is at phase {engine.Rules.Phase}; the bridge only reports a finished match.");
        }

        int homeGoals = engine.Rules.HomeScore;
        int awayGoals = engine.Rules.AwayScore;
        float homePossession01 = engine.Analytics.HomePossessionShare;

        List<PlayerMatchLine> homeLines = BuildLines(
            world, setup, engine, TeamId.Home, homeGoals, awayGoals, homePossession01);
        List<PlayerMatchLine> awayLines = BuildLines(
            world, setup, engine, TeamId.Away, awayGoals, homeGoals, 1f - homePossession01);

        bool wentToPenalties = false;
        int homePenaltyGoals = 0;
        int awayPenaltyGoals = 0;
        if (setup.IsCupTie && homeGoals == awayGoals)
        {
            wentToPenalties = true;
            ResolveShootout(world, setup, out homePenaltyGoals, out awayPenaltyGoals);
        }

        List<SubstitutionEvent> substitutions = BuildSubstitutions(setup, engine);

        return new LiveMatchReport
        {
            FixtureId = setup.FixtureId,
            HomeGoals = homeGoals,
            AwayGoals = awayGoals,
            WentToPenalties = wentToPenalties,
            HomePenaltyGoals = homePenaltyGoals,
            AwayPenaltyGoals = awayPenaltyGoals,
            HomePlayers = homeLines.AsReadOnly(),
            AwayPlayers = awayLines.AsReadOnly(),
            Injuries = Array.Empty<InjuryEvent>(),
            Cards = Array.Empty<CardEvent>(),
            Substitutions = substitutions.AsReadOnly(),
            HomeStats = BuildTeamStats(homeLines, homeGoals, homePossession01),
            AwayStats = BuildTeamStats(awayLines, awayGoals, 1f - homePossession01)
        };
    }

    /// <summary>
    /// The engine's formation role for a shirt number, used to validate that a bridge lineup is shirt-ordered
    /// the way the engine expects.
    /// </summary>
    /// <param name="shirtNumber">Shirt 1..11.</param>
    public static TacticalRole FormationRoleOf(int shirtNumber) =>
        FootballSim.Tactics.TeamTacticalCoordinator.GetFormationRoleAndSlot(shirtNumber, PlayersPerTeam).Role;

    private static TacticalRole ResolveShirtRole(SelectedLineup lineup, PlayerId playerId, int shirtNumber)
    {
        TacticalRole defaultRole = FormationRoleOf(shirtNumber);
        if (lineup.Formation == FormationKind.FourFourTwo && defaultRole == TacticalRole.CentralMidfielder)
        {
            IReadOnlyList<PlayerPosition> selectedPositions = Formations.StartingPositions(lineup.Formation);
            for (int i = 0; i < lineup.StartingXI.Count && i < selectedPositions.Count; i++)
            {
                if (lineup.StartingXI[i] == playerId &&
                    selectedPositions[i] is PlayerPosition.ST or PlayerPosition.CF)
                {
                    return TacticalRole.Striker;
                }
            }
        }

        return defaultRole;
    }

    // ---------------------------------------------------------------------------------------------
    // Lineup assignment.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Assigns a world starting XI to the engine's shirts by role suitability: shirt 1 is the goalkeeper, and
    /// each later shirt takes the best remaining player for that engine role (ties by lower player id).
    /// Deterministic and total, because a squad always has eleven players and each is used once.
    /// </summary>
    /// <summary>
    /// Maps a <see cref="SelectedLineup"/> onto engine formation shirts (1..11), preserving each
    /// player's selected formation slot (<see cref="Formations.StartingPositions"/>) directly onto the
    /// matching engine shirt (<see cref="FormationPositionOf"/>) and using optimal bipartite matching
    /// only to absorb any formation-shape delta (such as 4-4-2's second striker against the 11-shirt
    /// engine template).
    /// </summary>
    internal static PlayerId[] AssignShirts(WorldState world, SelectedLineup lineup)
    {
        IReadOnlyList<PlayerId> startingXI = lineup.StartingXI;
        int count = startingXI.Count;
        if (count != PlayersPerTeam)
        {
            return AssignShirts(world, startingXI);
        }

        IReadOnlyList<PlayerPosition> selectedPositions = Formations.StartingPositions(lineup.Formation);
        var assigned = new PlayerId[count];

        // Slot 0 is always the goalkeeper chosen by SquadSelector; preserve it on shirt #1 directly.
        assigned[0] = startingXI[0];

        int outfieldCount = count - 1;
        var cost = new double[outfieldCount, outfieldCount];
        for (int r = 0; r < outfieldCount; r++)
        {
            PlayerPosition shirtPos = FormationPositionOf(r + 2);
            WorldRole shirtRole = PositionGraph.ToWorldRole(shirtPos);

            for (int c = 0; c < outfieldCount; c++)
            {
                PlayerPosition selectedPos = selectedPositions[c + 1];
                WorldPlayer player = world.Players[startingXI[c + 1]];

                double affinity = ComputeShirtAffinity(selectedPos, shirtPos, shirtRole);
                double suitability = IdentityEvaluator.Suitability(player, shirtPos) * 0.1;

                // SquadSelector orders identical-position slots (e.g., two STs in 4-4-2) by
                // descending SelectionScore; reward earlier selected slots on exact-position shirts
                // so the primary striker always claims shirt #9.
                double slotPriority = selectedPos == shirtPos ? (outfieldCount - c) * 1.5 : 0.0;
                double idTieBreak = player.Id.Value * 1e-11;

                cost[r, c] = -(affinity + suitability + slotPriority) + idTieBreak;
            }
        }

        int[] assignment = SquadSelector.SolveMinCostAssignment(cost, outfieldCount, outfieldCount);
        for (int r = 0; r < outfieldCount; r++)
        {
            assigned[r + 1] = startingXI[assignment[r] + 1];
        }

        return assigned;
    }

    private static double ComputeShirtAffinity(
        PlayerPosition selectedPos, PlayerPosition shirtPos, WorldRole shirtRole)
    {
        if (selectedPos == shirtPos) return 200.0;

        bool sameRole = PositionGraph.ToWorldRole(selectedPos) == shirtRole;
        bool adjacent = PositionGraph.CanRetrain(selectedPos, shirtPos);
        if (sameRole && adjacent) return 160.0;
        if (sameRole) return 140.0;
        if (adjacent) return 120.0;

        // Allow a 1-line shift (e.g. second striker into attacking CM) over a deep 2-line shift (ST -> CDM/CB).
        if ((selectedPos is PlayerPosition.ST or PlayerPosition.CF) && shirtPos == PlayerPosition.CM)
        {
            return 40.0;
        }

        return -200.0;
    }

    private static PlayerId[] AssignShirts(WorldState world, IReadOnlyList<PlayerId> startingXI)
    {
        int count = startingXI.Count;
        var assigned = new PlayerId[count];
        var used = new bool[count];

        // The keeper first so an outfielder who happens to score highly for the keeper role can never take
        // the gloves while the natural keeper is still available.
        int keeperSlot = FindBest(world, startingXI, used, FormationPositionOf(1));
        assigned[0] = startingXI[keeperSlot];
        used[keeperSlot] = true;

        for (int shirt = 2; shirt <= count; shirt++)
        {
            int slot = FindBest(world, startingXI, used, FormationPositionOf(shirt));
            assigned[shirt - 1] = startingXI[slot];
            used[slot] = true;
        }

        return assigned;
    }

    /// <summary>
    /// Maps an engine shirt number (1..11) to its concrete <see cref="PlayerPosition"/> (including left/right
    /// flank alignment for fullbacks and wingers).
    /// </summary>
    private static PlayerPosition FormationPositionOf(int shirtNumber)
    {
        (TacticalRole role, float _, float normZ) =
            FootballSim.Tactics.TeamTacticalCoordinator.GetFormationRoleAndSlot(shirtNumber, PlayersPerTeam);
        return role switch
        {
            TacticalRole.Goalkeeper => PlayerPosition.GK,
            TacticalRole.CenterBack => PlayerPosition.CB,
            TacticalRole.FullBack => normZ < 0f ? PlayerPosition.LB : PlayerPosition.RB,
            TacticalRole.DefensiveMidfielder => PlayerPosition.CDM,
            TacticalRole.CentralMidfielder => PlayerPosition.CM,
            TacticalRole.Winger => normZ < 0f ? PlayerPosition.LW : PlayerPosition.RW,
            TacticalRole.Striker => PlayerPosition.ST,
            _ => PlayerPosition.CM
        };
    }

    /// <summary>Best unused player for an engine position slot; ties break on the lower player id.</summary>
    private static int FindBest(
        WorldState world, IReadOnlyList<PlayerId> candidates, bool[] used, PlayerPosition slotPosition)
    {
        WorldRole worldRole = PositionGraph.ToWorldRole(slotPosition);
        int best = -1;
        float bestScore = float.NegativeInfinity;
        PlayerId bestId = PlayerId.None;

        for (int index = 0; index < candidates.Count; index++)
        {
            if (used[index]) continue;

            WorldPlayer player = world.Players[candidates[index]];
            float score = IdentityEvaluator.Suitability(player, slotPosition);
            if (player.PrimaryPosition == slotPosition) score += 12f;
            else if (IdentityEvaluator.Evaluate(player).PrimaryRole == worldRole) score += 6f;

            if (best < 0 || score > bestScore || (score == bestScore && player.Id.Value < bestId.Value))
            {
                best = index;
                bestScore = score;
                bestId = player.Id;
            }
        }

        if (best < 0)
        {
            throw new InvalidOperationException("The lineup ran out of players while assigning engine shirts.");
        }

        return best;
    }

    /// <summary>The world role vocabulary value that corresponds to an engine role.</summary>
    private static WorldRole WorldRoleFor(TacticalRole role) => role switch
    {
        TacticalRole.Goalkeeper => WorldRole.Goalkeeper,
        TacticalRole.CenterBack => WorldRole.CenterBack,
        TacticalRole.FullBack => WorldRole.FullBack,
        TacticalRole.DefensiveMidfielder => WorldRole.DefensiveMidfielder,
        TacticalRole.CentralMidfielder => WorldRole.CentralMidfielder,
        TacticalRole.Winger => WorldRole.Winger,
        TacticalRole.Striker => WorldRole.Striker,
        _ => WorldRole.CentralMidfielder
    };

    /// <summary>True when a world player is already assigned to one of the engine shirts.</summary>
    private static bool ContainsShirt(IReadOnlyList<PlayerId> shirts, PlayerId playerId)
    {
        for (int index = 0; index < shirts.Count; index++)
        {
            if (shirts[index] == playerId) return true;
        }

        return false;
    }

    /// <summary>Builds one engine player spec from a world player.</summary>
    private static MatchPlayerSpec BuildSpec(WorldState world, PlayerId playerId, TacticalRole role)
    {
        WorldPlayer player = world.Players[playerId];
        EmergentIdentity identity = IdentityEvaluator.Evaluate(player);
        float stamina = Math.Clamp(player.Condition01, 0f, 1f);

        return AttributeMapper.ToMatchPlayerSpec(
            player, role, identity.Archetype, stamina) with { ExternalId = playerId.Value };
    }

    private static PlayerId[] CopyPlayers(IReadOnlyList<PlayerId> source)
    {
        if (source.Count == 0) return Array.Empty<PlayerId>();
        var copy = new PlayerId[source.Count];
        for (int i = 0; i < source.Count; i++) copy[i] = source[i];
        return copy;
    }

    private static MatchPlayerSpec[] BuildBenchSpecs(
        WorldState world,
        IReadOnlyList<PlayerId> benchPlayers,
        PlayerId? humanPlayerId)
    {
        if (benchPlayers.Count == 0) return Array.Empty<MatchPlayerSpec>();
        var specs = new MatchPlayerSpec[benchPlayers.Count];
        for (int i = 0; i < benchPlayers.Count; i++)
        {
            PlayerId pid = benchPlayers[i];
            WorldPlayer player = world.Players[pid];
            TacticalRole naturalRole = PositionGraph.ToTacticalRole(player.PrimaryPosition);
            bool isHuman = humanPlayerId is { IsValid: true } h && h == pid;
            specs[i] = BuildSpec(world, pid, naturalRole) with
            {
                Role = null, // Inherit the outgoing starter's tactical slot role when subbed on.
                IsHuman = isHuman,
                ExternalId = pid.Value
            };
        }
        return specs;
    }

    /// <summary>The manager's engine tactical profile with club-derived tactical cohesion.</summary>
    private static TeamTacticalProfile ManagerProfileOf(WorldState world, WorldClub club)
    {
        WorldManager? manager = null;
        if (club.ManagerId.IsValid && world.Managers.TryGet(club.ManagerId, out WorldManager? found))
        {
            manager = found;
        }

        TeamTacticalProfile baseProfile = manager?.TacticalProfile ?? new TeamTacticalProfile();
        float tierBase = club.Tier switch
        {
            1 => 0.92f,
            2 => 0.82f,
            3 => 0.72f,
            4 => 0.60f,
            5 => 0.45f,
            _ => 0.32f
        };
        int reputation = manager?.Reputation ?? 50;
        float repDelta = ((reputation - 50f) / 50f) * 0.08f;
        float cohesion = Math.Clamp(tierBase + repDelta, 0.20f, 1.00f);
        return baseProfile.WithTacticalCohesion(cohesion);
    }

    /// <summary>Match seed derived from the world seed and the fixture id (a pure function of both).</summary>
    private static ulong DeriveMatchSeed(WorldState world, WorldFixture fixture) =>
        WorldRng.For(world.Seed, WorldRandomStream.QuickSim).Fork((ulong)fixture.Id.Value).Seed;

    /// <summary>Exhibition seed derived deterministically from the world seed and both club ids.</summary>
    private static ulong DeriveExhibitionSeed(WorldState world, ClubId homeClubId, ClubId awayClubId)
    {
        ulong pairKey = ((ulong)(uint)homeClubId.Value << 32) | (uint)awayClubId.Value;
        return WorldRng.For(world.Seed, WorldRandomStream.QuickSim).Fork(pairKey ^ 0x517CC1B727220A95UL).Seed;
    }

    // ---------------------------------------------------------------------------------------------
    // Report building.
    // ---------------------------------------------------------------------------------------------

    private static List<PlayerMatchLine> BuildLines(
        WorldState world,
        WorldMatchSetup setup,
        MatchSimulationEngine engine,
        TeamId team,
        int teamGoals,
        int opponentGoals,
        float possessionShare01)
    {
        IReadOnlyList<PlayerId> shirts = team == TeamId.Home ? setup.HomeShirtPlayers : setup.AwayShirtPlayers;
        bool isHome = team == TeamId.Home;
        float fullMatchMinutes = (2f * setup.Config.HalfDurationSeconds) / 60f;
        var lines = new List<PlayerMatchLine>(PlayersPerTeam);

        IReadOnlyList<MatchPlayerPerformance> performances = engine.PlayerStats.Players;
        for (int index = 0; index < performances.Count; index++)
        {
            MatchPlayerPerformance performance = performances[index];
            if (performance.Team != team) continue;

            int shirt = performance.ShirtNumber;
            if (shirt < 1 || shirt > shirts.Count) continue;

            PlayerId worldPlayerId = performance.ExternalId is int extId
                ? new PlayerId(extId)
                : shirts[shirt - 1];
            int targetMinutes = setup.ReportedMatchMinutes;
            int minutes;
            if (performance.MinutesPlayed <= 0f)
            {
                minutes = 0;
            }
            else
            {
                float fractionPlayed = fullMatchMinutes > 0.0001f
                    ? Math.Clamp(performance.MinutesPlayed / fullMatchMinutes, 0f, 1f)
                    : 1f;
                minutes = Math.Clamp(
                    (int)MathF.Round(targetMinutes * fractionPlayed, MidpointRounding.AwayFromZero),
                    1,
                    120);
            }

            // Scaled-time live halves (e.g. 270 s or 60 s cameo) drain less engine stamina than 45-min halves;
            // blend up to at least the canonical quick-sim fatigue cost for the reported minutes so live matches
            // carry the same physical recovery cost as quick-simmed ones.
            float rawCost = Math.Clamp(performance.StartingStamina01 - performance.EndingStamina01, 0f, 1f);
            float conditionCost;
            if (setup.Config.HalfDurationSeconds >= 2400f)
            {
                conditionCost = rawCost;
            }
            else
            {
                WorldPlayer worldPlayer = world.Players[worldPlayerId];
                float staminaAttr = worldPlayer.Attributes.Current(AttributeId.Stamina);
                float baselineCost = (minutes / 90f) * 0.55f * (1.15f - 0.30f * (staminaAttr / 100f));
                if (performance.Role == TacticalRole.Goalkeeper) baselineCost *= 0.55f;
                conditionCost = MathF.Min(0.85f, MathF.Max(rawCost, baselineCost));
            }

            float endingStamina = Math.Clamp(performance.StartingStamina01 - conditionCost, 0.02f, 1f);
            conditionCost = Math.Clamp(performance.StartingStamina01 - endingStamina, 0f, 1f);

            float rating = MatchRatingCalculator.Rate(
                performance, isHome, teamGoals, opponentGoals, performance.Role, possessionShare01);

            bool isSubstitute = worldPlayerId != shirts[shirt - 1];
            PlayerPosition? playedPosition = isSubstitute
                ? UnambiguousPositionForRole(performance.Role)
                : null;

            lines.Add(new PlayerMatchLine(
                worldPlayerId,
                Minutes: minutes,
                Goals: performance.Goals,
                Assists: performance.Assists,
                Shots: performance.Shots,
                ShotsOnTarget: performance.ShotsOnTarget,
                PassesAttempted: performance.PassesAttempted,
                PassesCompleted: performance.PassesCompleted,
                Tackles: performance.Tackles,
                Saves: performance.Saves,
                YellowCards: performance.YellowCards,
                RedCards: performance.RedCards,
                Rating: rating,
                EndingStamina01: endingStamina,
                ConditionCost01: conditionCost,
                PlayedPosition: playedPosition));
        }

        return lines;
    }

    private static PlayerPosition? UnambiguousPositionForRole(TacticalRole role) => role switch
    {
        TacticalRole.Goalkeeper => PlayerPosition.GK,
        TacticalRole.CenterBack => PlayerPosition.CB,
        TacticalRole.DefensiveMidfielder => PlayerPosition.CDM,
        TacticalRole.Striker => PlayerPosition.ST,
        _ => null,
    };

    private static List<SubstitutionEvent> BuildSubstitutions(
        WorldMatchSetup setup,
        MatchSimulationEngine engine)
    {
        IReadOnlyList<MatchSubstitutionEvent> executed = engine.ExecutedSubstitutions;
        if (executed.Count == 0) return new List<SubstitutionEvent>(0);

        float fullMatchMinutes = MathF.Max(0.001f, (2f * setup.Config.HalfDurationSeconds) / 60f);
        var byEngineId = new Dictionary<int, PlayerId>(setup.HomeShirtPlayers.Count + setup.AwayShirtPlayers.Count + executed.Count);
        for (int i = 0; i < setup.HomeShirtPlayers.Count; i++)
            byEngineId[i + 1] = setup.HomeShirtPlayers[i];
        for (int i = 0; i < setup.AwayShirtPlayers.Count; i++)
            byEngineId[PlayersPerTeam + i + 1] = setup.AwayShirtPlayers[i];

        var result = new List<SubstitutionEvent>(executed.Count);
        for (int i = 0; i < executed.Count; i++)
        {
            MatchSubstitutionEvent ev = executed[i];
            if (!ev.IncomingExternalId.HasValue) continue;
            PlayerId onId = new(ev.IncomingExternalId.Value);
            byEngineId[ev.IncomingPlayerId] = onId;

            if (!byEngineId.TryGetValue(ev.OutgoingPlayerId, out PlayerId offId))
            {
                IReadOnlyList<PlayerId> shirts = ev.Team == TeamId.Home ? setup.HomeShirtPlayers : setup.AwayShirtPlayers;
                offId = ev.ShirtNumber >= 1 && ev.ShirtNumber <= shirts.Count ? shirts[ev.ShirtNumber - 1] : PlayerId.None;
            }

            int canonicalMinute = Math.Clamp(
                (int)MathF.Round((ev.MatchMinute / fullMatchMinutes) * setup.ReportedMatchMinutes, MidpointRounding.AwayFromZero),
                1,
                120);
            result.Add(new SubstitutionEvent(canonicalMinute, ev.Team == TeamId.Home, offId, onId));
        }

        return result;
    }

    private static QuickSimTeamStats BuildTeamStats(
        IReadOnlyList<PlayerMatchLine> lines, int goals, float possessionShare01)
    {
        int shots = 0;
        int onTarget = 0;
        for (int index = 0; index < lines.Count; index++)
        {
            shots += lines[index].Shots;
            onTarget += lines[index].ShotsOnTarget;
        }

        int possession = (int)MathF.Round(Math.Clamp(possessionShare01, 0f, 1f) * 100f);
        return new QuickSimTeamStats(
            PossessionPercent: possession,
            Shots: shots,
            ShotsOnTarget: Math.Max(onTarget, goals),
            Corners: 0,
            Fouls: 0,
            Offsides: 0);
    }

    // ---------------------------------------------------------------------------------------------
    // Cup-tie shoot-out.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Settles a level cup tie with a deterministic shoot-out. The engine has no shoot-out phase, so the
    /// bridge simulates one from the real XI (kickers by finishing, keeper by goalkeeping) on a stream derived
    /// purely from the match seed — the same tie always produces the same shoot-out, and no world stream is
    /// consumed.
    /// </summary>
    private static void ResolveShootout(
        WorldState world, WorldMatchSetup setup, out int homeGoals, out int awayGoals)
    {
        WorldRng rng = WorldRng.For(setup.MatchSeed, WorldRandomStream.QuickSim).Fork(ShootoutForkOrdinal);

        List<PlayerId> homeKickers = ShootoutKickersOf(world, setup, TeamId.Home);
        List<PlayerId> awayKickers = ShootoutKickersOf(world, setup, TeamId.Away);
        WorldPlayer homeKeeper = ShootoutKeeperOf(world, setup, TeamId.Home);
        WorldPlayer awayKeeper = ShootoutKeeperOf(world, setup, TeamId.Away);

        homeGoals = 0;
        awayGoals = 0;

        for (int round = 0; round < ShootoutRegulationKicks; round++)
        {
            homeGoals += TakeKick(world, homeKickers, round, awayKeeper, rng);
            awayGoals += TakeKick(world, awayKickers, round, homeKeeper, rng);
        }

        int extraRound = 0;
        while (homeGoals == awayGoals && extraRound < ShootoutMaximumRounds)
        {
            homeGoals += TakeKick(world, homeKickers, ShootoutRegulationKicks + extraRound, awayKeeper, rng);
            awayGoals += TakeKick(world, awayKickers, ShootoutRegulationKicks + extraRound, homeKeeper, rng);
            extraRound++;
        }

        if (homeGoals == awayGoals)
        {
            // Pathological cap: a coin flip on the same deterministic stream still settles the tie.
            if (rng.NextBool(0.5f)) homeGoals++;
            else awayGoals++;
        }
    }

    /// <summary>
    /// One penalty: a finishing-weighted conversion against a goalkeeping-weighted keeper. The calculation is
    /// deliberately attribute-driven rather than a flat probability, so a stronger squad wins more shoot-outs.
    /// </summary>
    private static int TakeKick(
        WorldState world,
        IReadOnlyList<PlayerId> kickers,
        int kickIndex,
        WorldPlayer keeper,
        WorldRng rng)
    {
        PlayerId kickerId = kickers[kickIndex % kickers.Count];
        WorldPlayer kicker = world.Players[kickerId];
        float finishing = kicker.Attributes.Current(AttributeId.Finishing);
        float composure = kicker.Attributes.Current(AttributeId.Composure);
        float goalkeeping = keeper.Attributes.Current(AttributeId.Goalkeeping);

        float chance = 0.62f
            + (finishing - 60f) * 0.004f
            + (composure - 60f) * 0.002f
            - (goalkeeping - 60f) * 0.004f;
        chance = Math.Clamp(chance, 0.45f, 0.94f);
        return rng.NextFloat() < chance ? 1 : 0;
    }

    /// <summary>The shoot-out order: best finishers first, ties by lower player id.</summary>
    private static List<PlayerId> ShootoutKickersOf(WorldState world, WorldMatchSetup setup, TeamId team)
    {
        IReadOnlyList<PlayerId> shirts = team == TeamId.Home ? setup.HomeShirtPlayers : setup.AwayShirtPlayers;
        var kickers = new List<PlayerId>(PlayersPerTeam);
        for (int index = 0; index < shirts.Count; index++)
        {
            kickers.Add(shirts[index]);
        }

        kickers.Sort((left, right) =>
        {
            WorldPlayer firstPlayer = world.Players[left];
            WorldPlayer secondPlayer = world.Players[right];
            int byFinishing = secondPlayer.Attributes.Current(AttributeId.Finishing)
                .CompareTo(firstPlayer.Attributes.Current(AttributeId.Finishing));
            return byFinishing != 0 ? byFinishing : left.Value.CompareTo(right.Value);
        });
        return kickers;
    }

    /// <summary>The keeper (engine shirt 1 of that side).</summary>
    private static WorldPlayer ShootoutKeeperOf(WorldState world, WorldMatchSetup setup, TeamId team)
    {
        IReadOnlyList<PlayerId> shirts = team == TeamId.Home ? setup.HomeShirtPlayers : setup.AwayShirtPlayers;
        return world.Players[shirts[0]];
    }
}
