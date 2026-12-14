using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;

namespace FootballSim.World.Career;

public sealed partial class CareerSession
{
    private readonly LiveStintAccumulator _currentStint = new();

    /// <summary>
    /// Returns an immutable snapshot of the human player's live, in-progress stint for the current season.
    /// Useful for the Career History UI's pinned "Current Season (Live)" row and live career-total rollups.
    /// </summary>
    public CareerStintRecord CurrentStintSnapshot()
    {
        WorldClub? club = HumanClub;
        if (_currentStint.Season != _world.Season)
        {
            InitializeCurrentStint();
        }
        else if (club is not null && !_currentStint.ClubId.IsValid)
        {
            _currentStint.ClubId = club.Id;
            _currentStint.ClubName = club.Name;
            _currentStint.Tier = club.Tier;
            _currentStint.PrimaryPosition = HumanPlayer.PrimaryPosition;
        }
        else if (club is not null && _currentStint.ClubId == club.Id)
        {
            _currentStint.PrimaryPosition = HumanPlayer.PrimaryPosition;
        }

        return _currentStint.ToRecord(Array.Empty<string>(), string.Empty);
    }

    /// <summary>Initializes (or resets) the live stint accumulator for the start of a season.</summary>
    private void InitializeCurrentStint()
    {
        WorldClub? club = HumanClub;
        _currentStint.Reset(
            season: _world.Season,
            stintIndex: _history.NextStintIndexForSeason(_world.Season),
            clubId: club?.Id ?? ClubId.None,
            clubName: club?.Name ?? "Free agent",
            tier: club?.Tier ?? _seasonStartClubTier,
            primaryPosition: HumanPlayer.PrimaryPosition);
    }

    /// <summary>
    /// Observer callback invoked by <see cref="WorldSeasonRunner"/> whenever a match line for the human
    /// player is applied (league, cup, play-off, quick-simmed or played live in 3D).
    /// </summary>
    private void OnHumanMatchLineApplied(
        PlayerMatchLine line, bool started, int goalsConceded, CompetitionKind competition)
    {
        if (_currentStint.Season != _world.Season)
        {
            InitializeCurrentStint();
        }

        WorldClub? club = HumanClub;
        if (club is not null && !_currentStint.ClubId.IsValid)
        {
            _currentStint.ClubId = club.Id;
            _currentStint.ClubName = club.Name;
            _currentStint.Tier = club.Tier;
        }

        _currentStint.PrimaryPosition = HumanPlayer.PrimaryPosition;

        CompetitionBucket bucket = competition == CompetitionKind.Cup
            ? CompetitionBucket.DomesticCup
            : CompetitionBucket.League;
        _currentStint.Accumulate(bucket, line, started, goalsConceded);
        EvaluateRolePromiseAfterMatch(line);
    }

    /// <summary>
    /// Handles a mid-season club change (transfer, loan, or free-agent signing): archives the completed stint
    /// at <paramref name="previousClubId"/> into <see cref="CareerHistory"/> and opens a fresh stint for the
    /// new club without resetting <see cref="WorldPlayer.CurrentSeason"/> (preserving season-level award
    /// eligibility and <see cref="WorldPlayer.SeasonHistory"/> parity).
    /// </summary>
    private void OnHumanClubChanged(ClubId previousClubId)
    {
        WorldClub? newClub = HumanClub;
        ClubId newClubId = newClub?.Id ?? ClubId.None;
        if (previousClubId == newClubId) return;

        ClearMobilityFlagsOnClubChange();
        ResetNegotiationsOnClubChange();
        _inbox.ResolveAll(CareerInboxKind.ContractRenewal);
        _renewalOfferCreated = false;

        if (_currentStint.Season != _world.Season)
        {
            InitializeCurrentStint();
            return;
        }

        // If the player was contracted at a club (or somehow logged appearances while unattached),
        // archive that stint before starting the new club's stint.
        if (previousClubId.IsValid || _currentStint.TotalAppearances > 0)
        {
            CareerStintRecord closed = _currentStint.ToRecord(Array.Empty<string>(), string.Empty);
            _history.AddStint(closed);

            _currentStint.Reset(
                season: _world.Season,
                stintIndex: _history.NextStintIndexForSeason(_world.Season),
                clubId: newClubId,
                clubName: newClub?.Name ?? "Free agent",
                tier: newClub?.Tier ?? _seasonStartClubTier,
                primaryPosition: HumanPlayer.PrimaryPosition);
        }
        else
        {
            // Unattached with 0 appearances: update the open stint in-place rather than archiving an empty row.
            _currentStint.ClubId = newClubId;
            _currentStint.ClubName = newClub?.Name ?? "Free agent";
            _currentStint.Tier = newClub?.Tier ?? _seasonStartClubTier;
            _currentStint.PrimaryPosition = HumanPlayer.PrimaryPosition;
        }
    }

    /// <summary>Closes the final stint of <paramref name="finishedSeason"/> with honours and movement.</summary>
    private void ArchiveClosingSeasonStint(
        int finishedSeason,
        WorldClub? club,
        int seasonEndTier,
        IReadOnlyList<string> honours,
        string divisionMovement)
    {
        if (_currentStint.Season != finishedSeason)
        {
            InitializeCurrentStint();
        }

        _currentStint.ClubId = club?.Id ?? _currentStint.ClubId;
        _currentStint.ClubName = club?.Name ?? (_currentStint.ClubName.Length > 0 ? _currentStint.ClubName : "Free agent");
        _currentStint.Tier = seasonEndTier;
        _currentStint.PrimaryPosition = HumanPlayer.PrimaryPosition;

        _history.AddStint(_currentStint.ToRecord(honours, divisionMovement));
    }

    /// <summary>Serializes the stint ledger, legacy season summaries, and live stint into <paramref name="data"/>.</summary>
    private void CaptureHistoryToSave(CareerSaveData data)
    {
        for (int index = 0; index < _history.Seasons.Count; index++)
        {
            CareerSeasonRecord season = _history.Seasons[index];
            data.Seasons.Add(new CareerSeasonSave
            {
                Season = season.Season,
                ClubId = season.ClubId.Value,
                ClubName = season.ClubName,
                Tier = season.Tier,
                PrimaryPosition = (int)season.PrimaryPosition,
                Appearances = season.Appearances,
                Starts = season.Starts,
                SubstituteAppearances = season.SubstituteAppearances,
                MinutesPlayed = season.MinutesPlayed,
                Goals = season.Goals,
                Assists = season.Assists,
                Shots = season.Shots,
                ShotsOnTarget = season.ShotsOnTarget,
                PassesAttempted = season.PassesAttempted,
                PassesCompleted = season.PassesCompleted,
                Tackles = season.Tackles,
                Saves = season.Saves,
                CleanSheets = season.CleanSheets,
                YellowCards = season.YellowCards,
                RedCards = season.RedCards,
                RatingSum = season.RatingSum,
                AverageRating = season.AverageRating,
                Honours = ToArray(season.Honours),
                DivisionMovement = season.DivisionMovement
            });
        }

        for (int index = 0; index < _history.Stints.Count; index++)
        {
            data.Stints.Add(ToSave(_history.Stints[index]));
        }

        data.CurrentStint = ToSave(CurrentStintSnapshot());
    }

    /// <summary>Restores the stint ledger (or migrates v1/v2 season records) and live stint from <paramref name="data"/>.</summary>
    private void RestoreHistoryFromSave(CareerSaveData data)
    {
        if (data.Stints.Count > 0)
        {
            for (int index = 0; index < data.Stints.Count; index++)
            {
                _history.AddStint(FromSave(data.Stints[index]));
            }
        }
        else
        {
            for (int index = 0; index < data.Seasons.Count; index++)
            {
                CareerSeasonSave saved = data.Seasons[index];
                PlayerPosition position = Enum.IsDefined((PlayerPosition)saved.PrimaryPosition)
                    ? (PlayerPosition)saved.PrimaryPosition
                    : HumanPlayer.PrimaryPosition;

                _history.AddSeason(new CareerSeasonRecord
                {
                    Season = saved.Season,
                    ClubId = new ClubId(saved.ClubId),
                    ClubName = saved.ClubName ?? string.Empty,
                    Tier = saved.Tier,
                    PrimaryPosition = position,
                    Appearances = saved.Appearances,
                    Starts = saved.Starts,
                    SubstituteAppearances = saved.SubstituteAppearances,
                    MinutesPlayed = saved.MinutesPlayed,
                    Goals = saved.Goals,
                    Assists = saved.Assists,
                    Shots = saved.Shots,
                    ShotsOnTarget = saved.ShotsOnTarget,
                    PassesAttempted = saved.PassesAttempted,
                    PassesCompleted = saved.PassesCompleted,
                    Tackles = saved.Tackles,
                    Saves = saved.Saves,
                    CleanSheets = saved.CleanSheets,
                    YellowCards = saved.YellowCards,
                    RedCards = saved.RedCards,
                    RatingSum = saved.RatingSum,
                    AverageRating = saved.AverageRating,
                    Honours = saved.Honours ?? Array.Empty<string>(),
                    DivisionMovement = saved.DivisionMovement ?? string.Empty
                });
            }
        }

        if (data.CurrentStint is not null)
        {
            CareerStintRecord live = FromSave(data.CurrentStint);
            _currentStint.RestoreFrom(live);
        }
        else
        {
            // v1/v2 save without a live stint snapshot: seed from HumanPlayer.CurrentSeason.
            WorldClub? club = HumanClub;
            _currentStint.Reset(
                season: _world.Season,
                stintIndex: _history.NextStintIndexForSeason(_world.Season),
                clubId: club?.Id ?? ClubId.None,
                clubName: club?.Name ?? "Free agent",
                tier: club?.Tier ?? _seasonStartClubTier,
                primaryPosition: HumanPlayer.PrimaryPosition);

            if (HumanPlayer.CurrentSeason.Season == _world.Season && HumanPlayer.CurrentSeason.Appearances > 0)
            {
                _currentStint.SeedLeagueFromSeasonStats(HumanPlayer.CurrentSeason);
            }
        }
    }

    private static CareerStintSave ToSave(CareerStintRecord stint) => new()
    {
        Season = stint.Season,
        StintIndex = stint.StintIndex,
        ClubId = stint.ClubId.Value,
        ClubName = stint.ClubName,
        Tier = stint.Tier,
        PrimaryPosition = (int)stint.PrimaryPosition,
        League = ToSave(stint.League),
        DomesticCup = ToSave(stint.DomesticCup),
        International = ToSave(stint.International),
        Honours = ToArray(stint.Honours),
        DivisionMovement = stint.DivisionMovement
    };

    private static CareerStintRecord FromSave(CareerStintSave saved)
    {
        PlayerPosition position = Enum.IsDefined((PlayerPosition)saved.PrimaryPosition)
            ? (PlayerPosition)saved.PrimaryPosition
            : PlayerPosition.ST;

        return new CareerStintRecord
        {
            Season = Math.Max(1, saved.Season),
            StintIndex = Math.Max(1, saved.StintIndex),
            ClubId = new ClubId(saved.ClubId),
            ClubName = saved.ClubName ?? string.Empty,
            Tier = saved.Tier,
            PrimaryPosition = position,
            League = FromSave(saved.League),
            DomesticCup = FromSave(saved.DomesticCup),
            International = FromSave(saved.International),
            Honours = saved.Honours ?? Array.Empty<string>(),
            DivisionMovement = saved.DivisionMovement ?? string.Empty
        };
    }

    private static CompetitionStatLineSave ToSave(CompetitionStatLine line) => new()
    {
        Appearances = line.Appearances,
        Starts = line.Starts,
        SubstituteAppearances = line.SubstituteAppearances,
        MinutesPlayed = line.MinutesPlayed,
        Goals = line.Goals,
        Assists = line.Assists,
        Shots = line.Shots,
        ShotsOnTarget = line.ShotsOnTarget,
        PassesAttempted = line.PassesAttempted,
        PassesCompleted = line.PassesCompleted,
        Tackles = line.Tackles,
        Saves = line.Saves,
        CleanSheets = line.CleanSheets,
        YellowCards = line.YellowCards,
        RedCards = line.RedCards,
        RatingSum = line.RatingSum
    };

    private static CompetitionStatLine FromSave(CompetitionStatLineSave? saved)
    {
        if (saved is null) return CompetitionStatLine.Empty;

        return new CompetitionStatLine
        {
            Appearances = saved.Appearances,
            Starts = saved.Starts,
            SubstituteAppearances = saved.SubstituteAppearances,
            MinutesPlayed = saved.MinutesPlayed,
            Goals = saved.Goals,
            Assists = saved.Assists,
            Shots = saved.Shots,
            ShotsOnTarget = saved.ShotsOnTarget,
            PassesAttempted = saved.PassesAttempted,
            PassesCompleted = saved.PassesCompleted,
            Tackles = saved.Tackles,
            Saves = saved.Saves,
            CleanSheets = saved.CleanSheets,
            YellowCards = saved.YellowCards,
            RedCards = saved.RedCards,
            RatingSum = saved.RatingSum
        };
    }

    /// <summary>Mutable per-stint accumulator kept in lockstep with <see cref="WorldSeasonRunner"/>.</summary>
    private sealed class LiveStintAccumulator
    {
        private readonly MutableStatBucket _league = new();
        private readonly MutableStatBucket _domesticCup = new();
        private readonly MutableStatBucket _international = new();

        public int Season { get; private set; }
        public int StintIndex { get; private set; } = 1;
        public ClubId ClubId { get; set; }
        public string ClubName { get; set; } = string.Empty;
        public int Tier { get; set; }
        public PlayerPosition PrimaryPosition { get; set; } = PlayerPosition.ST;

        public int TotalAppearances => _league.Appearances + _domesticCup.Appearances + _international.Appearances;

        public void Reset(
            int season,
            int stintIndex,
            ClubId clubId,
            string clubName,
            int tier,
            PlayerPosition primaryPosition)
        {
            Season = season;
            StintIndex = stintIndex;
            ClubId = clubId;
            ClubName = clubName;
            Tier = tier;
            PrimaryPosition = primaryPosition;
            _league.Clear();
            _domesticCup.Clear();
            _international.Clear();
        }

        public void Accumulate(CompetitionBucket bucket, PlayerMatchLine line, bool started, int goalsConceded)
        {
            MutableStatBucket target = bucket switch
            {
                CompetitionBucket.DomesticCup => _domesticCup,
                CompetitionBucket.International => _international,
                _ => _league
            };

            target.Add(line, started, goalsConceded);
        }

        public void SeedLeagueFromSeasonStats(PlayerSeasonStats stats)
        {
            _league.SeedFrom(CompetitionStatLine.FromSeasonStats(stats));
        }

        public void RestoreFrom(CareerStintRecord record)
        {
            Season = record.Season;
            StintIndex = record.StintIndex;
            ClubId = record.ClubId;
            ClubName = record.ClubName;
            Tier = record.Tier;
            PrimaryPosition = record.PrimaryPosition;
            _league.SeedFrom(record.League);
            _domesticCup.SeedFrom(record.DomesticCup);
            _international.SeedFrom(record.International);
        }

        public CareerStintRecord ToRecord(IReadOnlyList<string> honours, string divisionMovement) => new()
        {
            Season = Math.Max(1, Season),
            StintIndex = Math.Max(1, StintIndex),
            ClubId = ClubId,
            ClubName = ClubName,
            Tier = Tier,
            PrimaryPosition = PrimaryPosition,
            League = _league.ToImmutable(),
            DomesticCup = _domesticCup.ToImmutable(),
            International = _international.ToImmutable(),
            Honours = honours,
            DivisionMovement = divisionMovement
        };
    }

    private sealed class MutableStatBucket
    {
        public int Appearances;
        public int Starts;
        public int SubstituteAppearances;
        public int MinutesPlayed;
        public int Goals;
        public int Assists;
        public int Shots;
        public int ShotsOnTarget;
        public int PassesAttempted;
        public int PassesCompleted;
        public int Tackles;
        public int Saves;
        public int CleanSheets;
        public int YellowCards;
        public int RedCards;
        public float RatingSum;

        public void Clear()
        {
            Appearances = 0;
            Starts = 0;
            SubstituteAppearances = 0;
            MinutesPlayed = 0;
            Goals = 0;
            Assists = 0;
            Shots = 0;
            ShotsOnTarget = 0;
            PassesAttempted = 0;
            PassesCompleted = 0;
            Tackles = 0;
            Saves = 0;
            CleanSheets = 0;
            YellowCards = 0;
            RedCards = 0;
            RatingSum = 0f;
        }

        public void Add(PlayerMatchLine line, bool started, int goalsConceded)
        {
            if (line.Minutes > 0) Appearances++;
            if (started) Starts++;
            else if (line.Minutes > 0) SubstituteAppearances++;
            MinutesPlayed += line.Minutes;
            Goals += line.Goals;
            Assists += line.Assists;
            Shots += line.Shots;
            ShotsOnTarget += line.ShotsOnTarget;
            PassesAttempted += line.PassesAttempted;
            PassesCompleted += line.PassesCompleted;
            Tackles += line.Tackles;
            Saves += line.Saves;
            if (line.Minutes >= 60 && goalsConceded == 0) CleanSheets++;
            YellowCards += line.YellowCards;
            RedCards += line.RedCards;
            RatingSum += line.Rating;
        }

        public void SeedFrom(CompetitionStatLine line)
        {
            Appearances = line.Appearances;
            Starts = line.Starts;
            SubstituteAppearances = line.SubstituteAppearances;
            MinutesPlayed = line.MinutesPlayed;
            Goals = line.Goals;
            Assists = line.Assists;
            Shots = line.Shots;
            ShotsOnTarget = line.ShotsOnTarget;
            PassesAttempted = line.PassesAttempted;
            PassesCompleted = line.PassesCompleted;
            Tackles = line.Tackles;
            Saves = line.Saves;
            CleanSheets = line.CleanSheets;
            YellowCards = line.YellowCards;
            RedCards = line.RedCards;
            RatingSum = line.RatingSum;
        }

        public CompetitionStatLine ToImmutable() => new()
        {
            Appearances = Appearances,
            Starts = Starts,
            SubstituteAppearances = SubstituteAppearances,
            MinutesPlayed = MinutesPlayed,
            Goals = Goals,
            Assists = Assists,
            Shots = Shots,
            ShotsOnTarget = ShotsOnTarget,
            PassesAttempted = PassesAttempted,
            PassesCompleted = PassesCompleted,
            Tackles = Tackles,
            Saves = Saves,
            CleanSheets = CleanSheets,
            YellowCards = YellowCards,
            RedCards = RedCards,
            RatingSum = RatingSum
        };
    }
}
