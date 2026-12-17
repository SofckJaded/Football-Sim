using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Rules;
using FootballSim.Tactics;
using FootballSim.World.Bridge;
using FootballSim.World.Core;
using FootballSim.World.Data;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;

namespace FootballSim.Headless;

/// <summary>
/// Phase 0 coupled two-sided AI scorecard (<c>--ai-scorecard [seeds=8] [halfSeconds=240]</c>).
/// Runs a fixed deterministic multi-style matrix plus a dedicated VAL vs AUR world-roster check
/// on seed <c>2818831092090984837</c>. Pure observation on top of <see cref="MatchSimulationEngine"/>;
/// mutates nothing in the simulation and consumes zero RNG.
/// </summary>
internal static class AiScorecard
{
    private const ulong ValVsAurSeed = 2818831092090984837UL;
    private const ulong WorldGenSeed = 20261127UL;
    private const int CompactnessSampleInterval = 6;
    private const int BandHistoryTicks = 24; // 0.40 s (4 recomputes at 60 Hz)

    private sealed class ScorecardAccumulator
    {
        public int Matches;
        public int CompletedMatches;
        public double TotalLiveMinutes;

        // Group 1: Pass Progression vs Safety
        public long PassesAttempted;
        public long PassesCompleted;
        public long PassInterceptions;
        public long ForwardPasses;
        public long BackwardPasses;
        public long ProgressivePasses;

        // Group 2: Open-Space Carry vs Tackle Safety
        public long CarrierSpells;
        public double CarryForwardMetersSum;
        public long OpenCorridorSpells;
        public long OpenCorridorForwardCarries;
        public long CarryDispossessions;
        public long TacklesOnCarrier;
        public long TacklesOnCarrierFromFront;
        public long UnpromptedControlDrops;

        // Group 3: Defensive Line vs Role Discipline
        public long BackLineSamples;
        public double BackLineXSpreadSum;
        public long SingleDefenderLagOver2_5m;
        public long BandSnapsOver3m;

        public long StrikerCoverDefenderTicks;
        public long StrikerDefTicks;
        public double StrikerDefProjXSum;
        public long FarSideWingerDefTicks;
        public long FarSideWingerOppositeFlankTicks;
        public long MarkingTicks;
        public long LongMarkerTetherOver18mTicks;
        public long CbOverlapUnder2mTicks;

        // Group 4: Overall Match Health
        public long Shots;
        public long Goals;
        public double HomePossessionShareSum;
        public long ControlledDefendingTicks;
        public long BeatenPresserTicks;
        public long UnmarkedBoxAttackerSamples;
        public long CompactnessSamples;
        public double TeamWidthSum;
    }

    private sealed class BandTracker
    {
        private readonly float[] _ring = new float[BandHistoryTicks];
        private readonly bool[] _valid = new bool[BandHistoryTicks];
        private int _cursor;
        private int _cooldown;

        public void Reset()
        {
            Array.Clear(_ring, 0, _ring.Length);
            Array.Clear(_valid, 0, _valid.Length);
            _cursor = 0;
            _cooldown = 0;
        }

        public bool RecordAndCheckSnap(
            in DefensiveLineBand band,
            TurnoverResponse turnoverResponse,
            float ballProj,
            float pitchHalfLength)
        {
            if (_cooldown > 0) _cooldown--;

            bool waived = !band.IsValid ||
                          turnoverResponse == TurnoverResponse.Retreat ||
                          band.BypassDropShiftMeters < -0.5f ||
                          ballProj <= -pitchHalfLength + DefensiveLineModel.OffsideLineOwnBoxEmergencyMeters;
            if (waived)
            {
                Reset();
                return false;
            }

            int oldestIndex = _cursor;
            bool snapped = false;

            if (_cooldown == 0 && _valid[oldestIndex])
            {
                float delta = MathF.Abs(band.ProjX - _ring[oldestIndex]);
                if (delta > 3.0f)
                {
                    snapped = true;
                    _cooldown = BandHistoryTicks;
                }
            }

            _ring[_cursor] = band.ProjX;
            _valid[_cursor] = true;
            _cursor = (_cursor + 1) % BandHistoryTicks;
            return snapped;
        }
    }

    public static bool Run(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;

        int seedCount = args.Length > 1 && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int reqSeeds) && reqSeeds > 0
            ? Math.Clamp(reqSeeds, 1, 32)
            : 8;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float reqHalf) && reqHalf > 0f
            ? reqHalf
            : 240f;

        (TeamTacticalProfile Home, TeamTacticalProfile Away)[] stylePairs =
        {
            (TeamTacticalProfile.HighPressGegenpress, TeamTacticalProfile.PossessionControl),
            (TeamTacticalProfile.PossessionControl, TeamTacticalProfile.DirectCounterattack),
            (TeamTacticalProfile.DirectCounterattack, TeamTacticalProfile.HighPressGegenpress),
            (TeamTacticalProfile.PossessionControl, TeamTacticalProfile.HighPressGegenpress),
            (TeamTacticalProfile.DirectCounterattack, TeamTacticalProfile.PossessionControl),
            (TeamTacticalProfile.HighPressGegenpress, TeamTacticalProfile.DirectCounterattack)
        };

        Console.WriteLine($"=== Coupled AI Scorecard: {seedCount} seeds x {halfSeconds * 2f:F0} s ===");
        Console.WriteLine($"SimulationVersion : {SimulationVersion.Tag}");
        Console.WriteLine();

        var matrixAcc = new ScorecardAccumulator();

        for (int i = 0; i < seedCount; i++)
        {
            ulong seed = 20260901UL + (ulong)i * 7919UL;
            (TeamTacticalProfile home, TeamTacticalProfile away) = stylePairs[i % stylePairs.Length];

            var config = new PreMatchConfig
            {
                Seed = seed,
                PlayersPerTeam = 11,
                HalfDurationSeconds = halfSeconds,
                HomeProfile = home,
                AwayProfile = away
            };

            var engine = new MatchSimulationEngine(config);
            var perSeed = new ScorecardAccumulator();
            SimulateAndObserve(engine, halfSeconds, perSeed);
            Merge(matrixAcc, perSeed);

            Console.WriteLine(
                $"  Seed {i + 1}/{seedCount} ({seed}) | {home.Name} vs {away.Name} | " +
                $"{engine.Rules.HomeScore}-{engine.Rules.AwayScore} | " +
                $"PassComp={Pct(perSeed.PassesCompleted, perSeed.PassesAttempted):F1}% | " +
                $"OpenCarry={Pct(perSeed.OpenCorridorForwardCarries, perSeed.OpenCorridorSpells):F1}% | " +
                $"StCov={perSeed.StrikerCoverDefenderTicks} | " +
                $"WngOpp={Pct(perSeed.FarSideWingerOppositeFlankTicks, perSeed.FarSideWingerDefTicks):F1}% | " +
                $"CbOv={perSeed.CbOverlapUnder2mTicks}");
        }

        Console.WriteLine();
        PrintScorecardTable($"MULTI-STYLE MATRIX ({seedCount} seeds x {halfSeconds * 2f:F0} s)", matrixAcc);

        // Dedicated VAL vs AUR world-roster check on seed 2818831092090984837
        var valAurAcc = new ScorecardAccumulator();
        string valAurLabel = RunValVsAurCheck(halfSeconds, valAurAcc);
        Console.WriteLine();
        PrintScorecardTable(valAurLabel, valAurAcc);

        return matrixAcc.CompletedMatches == matrixAcc.Matches && valAurAcc.CompletedMatches == valAurAcc.Matches;
    }

    private static string RunValVsAurCheck(float halfSeconds, ScorecardAccumulator acc)
    {
        WorldPack pack = WorldPackLoader.Load(WorldPackPaths.ResolveDefaultPack());
        WorldState world = WorldGenerator.Generate(pack, new WorldGenerationOptions { Seed = WorldGenSeed });
        new WorldEcosystem(world).EnsureInitialized();

        WorldClub? home = world.Clubs.All.FirstOrDefault(c => string.Equals(c.ShortCode, "VAL", StringComparison.OrdinalIgnoreCase));
        WorldClub? away = world.Clubs.All.FirstOrDefault(c => string.Equals(c.ShortCode, "AUR", StringComparison.OrdinalIgnoreCase));
        if (home is null || away is null)
        {
            List<WorldClub> t1 = world.Clubs.All.Where(c => c.Tier == 1).Take(2).ToList();
            home ??= t1[0];
            away ??= t1[1];
        }

        SelectedLineup homeXi = SquadSelector.Select(world, home);
        SelectedLineup awayXi = SquadSelector.Select(world, away);
        var fixture = new WorldFixture(
            new MatchId(990_001), world.Season, 12, CompetitionKind.Cup,
            LeagueId.None, 0, (CupRound)1, home.Id, away.Id);

        WorldMatchSetup setup = WorldMatchBridge.PrepareMatch(
            world, fixture, homeXi, awayXi, humanPlayerId: null,
            halfDurationSeconds: halfSeconds, matchSeed: ValVsAurSeed);

        MatchSimulationEngine engine = WorldMatchBridge.CreateEngine(setup);
        SimulateAndObserve(engine, halfSeconds, acc);

        return $"WORLD CHECK: {home.ShortCode} ({setup.HomeProfile.Name}) vs {away.ShortCode} ({setup.AwayProfile.Name}) | seed={ValVsAurSeed} | {engine.Rules.HomeScore}-{engine.Rules.AwayScore}";
    }

    private static void SimulateAndObserve(MatchSimulationEngine engine, float halfSeconds, ScorecardAccumulator acc)
    {
        PitchDimensions pitch = engine.Pitch;
        int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;
        var tickContacts = new List<BallContactEvent>(8);

        // Pass tracking
        TeamId? passInFlightTeam = null;
        int passInFlightTick = -1;

        // Carrier spell tracking
        int? activeCarrierId = null;
        TeamId activeCarrierTeam = TeamId.Home;
        Vector2 spellStartXZ = Vector2.Zero;
        float spellAttackDirX = 1f;
        float spellMaxForwardMeters = 0f;
        bool spellHadOpenCorridor = false;
        int spellTicks = 0;

        var homeBandTracker = new BandTracker();
        var awayBandTracker = new BandTracker();
        TeamId? lastDefTeam = null;
        int liveTicks = 0;

        float[] backLineProjX = new float[8];

        for (int tick = 0; tick < maxTicks; tick++)
        {
            engine.StepTick();
            int currentTick = engine.CurrentTick;

            if (engine.Rules.Phase == MatchPhase.FullTime)
                break;

            if (engine.Rules.IsPlaySuspended)
            {
                passInFlightTeam = null;
                activeCarrierId = null;
                lastDefTeam = null;
                homeBandTracker.Reset();
                awayBandTracker.Reset();
                continue;
            }

            liveTicks++;
            float homeDirX = engine.Rules.GetHomeAttackDirectionX();

            // 1. Scan contacts on this tick
            tickContacts.Clear();
            IReadOnlyList<BallContactEvent> log = engine.ContactLog;
            for (int i = log.Count - 1; i >= 0; i--)
            {
                BallContactEvent ev = log[i];
                if (ev.Tick < currentTick) break;
                if (ev.Tick == currentTick) tickContacts.Add(ev);
            }

            bool tickHadKick = false;
            bool tickHadTackle = false;
            bool tickHadSave = false;
            int tackleActorId = -1;

            for (int i = tickContacts.Count - 1; i >= 0; i--)
            {
                BallContactEvent c = tickContacts[i];

                if (passInFlightTeam is TeamId pt && c.Team != pt)
                {
                    acc.PassInterceptions++;
                    passInFlightTeam = null;
                }

                if (c.Kind == BallContactKind.Kick)
                {
                    tickHadKick = true;
                    if (KickIntents.IsPass(c.Intent))
                    {
                        passInFlightTeam = c.Team;
                        passInFlightTick = currentTick;

                        float attDirX = c.Team == TeamId.Home ? homeDirX : -homeDirX;
                        float forwardGain = EstimatePassForwardGain(engine, c, attDirX);
                        if (forwardGain >= 2.0f) acc.ForwardPasses++;
                        else if (forwardGain <= -2.0f) acc.BackwardPasses++;

                        float originProjX = c.BallPosition.X * attDirX;
                        float destProjX = originProjX + forwardGain;
                        bool progressive = forwardGain >= 10.0f ||
                                           (destProjX >= pitch.HalfLength * 0.33f && forwardGain >= 5.0f);
                        if (progressive) acc.ProgressivePasses++;
                    }
                    else
                    {
                        passInFlightTeam = null;
                    }
                }
                else if (c.Kind == BallContactKind.Tackle)
                {
                    tickHadTackle = true;
                    tackleActorId = c.PlayerId;
                    passInFlightTeam = null;
                }
                else if (c.Kind == BallContactKind.Save)
                {
                    tickHadSave = true;
                    passInFlightTeam = null;
                }
                else if (c.Kind == BallContactKind.Collection)
                {
                    passInFlightTeam = null;
                }
            }

            if (passInFlightTeam.HasValue && currentTick - passInFlightTick > 360)
                passInFlightTeam = null;

            // 2. Carrier spell & open-corridor carry tracking
            BallPossessionSnapshot poss = engine.Possession;
            int? currentCarrierId = poss.State == BallControlState.Controlled ? poss.ControllingPlayerId : null;

            if (activeCarrierId.HasValue && currentCarrierId != activeCarrierId)
            {
                // Close previous carrier spell
                FootballerState? prevCarrier = FindPlayer(engine.Players, activeCarrierId.Value);
                if (prevCarrier is not null && prevCarrier.Role != TacticalRole.Goalkeeper)
                {
                    Vector2 endXZ = new(prevCarrier.Position.X, prevCarrier.Position.Z);
                    float netForward = (endXZ.X - spellStartXZ.X) * spellAttackDirX;
                    acc.CarrierSpells++;
                    acc.CarryForwardMetersSum += MathF.Max(0f, netForward);

                    if (spellHadOpenCorridor)
                    {
                        acc.OpenCorridorSpells++;
                        if (spellMaxForwardMeters >= 2.5f)
                            acc.OpenCorridorForwardCarries++;
                    }

                    if (tickHadTackle)
                    {
                        acc.CarryDispossessions++;
                        acc.TacklesOnCarrier++;
                        FootballerState? tackler = FindPlayer(engine.Players, tackleActorId);
                        if (tackler is not null)
                        {
                            Vector2 toTackler = new Vector2(tackler.Position.X - prevCarrier.Position.X, tackler.Position.Z - prevCarrier.Position.Z);
                            float dist = toTackler.Length();
                            if (dist > 0.01f)
                            {
                                float dot = Math.Clamp(Vector2.Dot(prevCarrier.FacingXZ, toTackler / dist), -1f, 1f);
                                float angleDeg = MathF.Acos(dot) * (180f / MathF.PI);
                                if (angleDeg <= 60f)
                                    acc.TacklesOnCarrierFromFront++;
                            }
                        }
                    }
                    else if (!tickHadKick && !tickHadSave && poss.State == BallControlState.Loose)
                    {
                        acc.UnpromptedControlDrops++;
                    }
                }

                activeCarrierId = null;
            }

            if (currentCarrierId.HasValue)
            {
                FootballerState? carrier = FindPlayer(engine.Players, currentCarrierId.Value);
                if (carrier is not null && carrier.IsActiveOnPitch)
                {
                    if (activeCarrierId != currentCarrierId)
                    {
                        activeCarrierId = currentCarrierId;
                        activeCarrierTeam = carrier.Team;
                        spellStartXZ = new Vector2(carrier.Position.X, carrier.Position.Z);
                        spellAttackDirX = carrier.Team == TeamId.Home ? homeDirX : -homeDirX;
                        spellMaxForwardMeters = 0f;
                        spellTicks = 0;
                        spellHadOpenCorridor = carrier.Role != TacticalRole.Goalkeeper &&
                                               HasOpenForwardCorridor(engine.Players, carrier, spellAttackDirX, pitch);
                    }
                    else
                    {
                        spellTicks++;
                        float progress = (carrier.Position.X - spellStartXZ.X) * spellAttackDirX;
                        if (progress > spellMaxForwardMeters) spellMaxForwardMeters = progress;
                        if (!spellHadOpenCorridor && spellTicks <= 15 && carrier.Role != TacticalRole.Goalkeeper)
                        {
                            spellHadOpenCorridor = HasOpenForwardCorridor(engine.Players, carrier, spellAttackDirX, pitch);
                        }
                    }

                    // Beaten presser check
                    TeamId defTeam = carrier.Team == TeamId.Home ? TeamId.Away : TeamId.Home;
                    acc.ControlledDefendingTicks++;
                    if (engine.GetBallResponder(defTeam) is int presserId)
                    {
                        FootballerState? presser = FindPlayer(engine.Players, presserId);
                        if (presser is not null && presser.IsActiveOnPitch && presser.Team == defTeam)
                        {
                            float defDirX = defTeam == TeamId.Home ? homeDirX : -homeDirX;
                            Vector2 carrierXZ = new(carrier.Position.X, carrier.Position.Z);
                            Vector2 ownGoalXZ = new(-defDirX * pitch.HalfLength, 0f);
                            Vector2 toOwnGoal = SimMath.SafeNormalize(ownGoalXZ - carrierXZ, new Vector2(-defDirX, 0f));
                            Vector2 presserXZ = new(presser.Position.X, presser.Position.Z);

                            if (Vector2.Dot(presserXZ - carrierXZ, toOwnGoal) < -0.6f)
                            {
                                for (int pIdx = 0; pIdx < engine.Players.Count; pIdx++)
                                {
                                    FootballerState mate = engine.Players[pIdx];
                                    if (mate.Team != defTeam || !mate.IsActiveOnPitch) continue;
                                    if (mate.Id == presserId || mate.Role == TacticalRole.Goalkeeper) continue;
                                    Vector2 mateXZ = new(mate.Position.X, mate.Position.Z);
                                    if (Vector2.Dot(mateXZ - carrierXZ, toOwnGoal) > 0f &&
                                        Vector2.Distance(mateXZ, carrierXZ) <= 6.0f)
                                    {
                                        acc.BeatenPresserTicks++;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            // 3. Defensive Line & Role Discipline (every live tick while a team is defending)
            if (engine.Tactics.ConfirmedPossessingTeam is TeamId possTeam)
            {
                TeamId defTeam = possTeam == TeamId.Home ? TeamId.Away : TeamId.Home;
                float defDirX = defTeam == TeamId.Home ? homeDirX : -homeDirX;
                float ownGoalX = -defDirX * pitch.HalfLength;
                TeamFormation defFormation = engine.Tactics.FormationFor(defTeam);
                IReadOnlyDictionary<int, TeamJobAssignment> assignments = engine.TeamJobs.Assignments;

                // Band snap tracker (reset on defending-team transition so stale prior-spell history is never compared)
                if (lastDefTeam != defTeam)
                {
                    homeBandTracker.Reset();
                    awayBandTracker.Reset();
                    lastDefTeam = defTeam;
                }

                DefensiveLineBand band = engine.TeamJobs.LineBandOf(defTeam);
                TurnoverResponse turnoverResp = engine.TeamJobs.TurnoverOf(defTeam).Response;
                BandTracker tracker = defTeam == TeamId.Home ? homeBandTracker : awayBandTracker;
                if (tracker.RecordAndCheckSnap(band, turnoverResp, engine.Ball.Position.X * defDirX, pitch.HalfLength))
                    acc.BandSnapsOver3m++;

                int backLineCount = 0;
                Vector2 ballXZ = new(engine.Ball.Position.X, engine.Ball.Position.Z);
                bool ballInSixYardScramble = MathF.Abs(engine.Ball.Position.X - ownGoalX) <= 6.5f &&
                                             MathF.Abs(engine.Ball.Position.Z) <= 10.0f;

                int cb1Idx = -1;

                for (int i = 0; i < engine.Players.Count; i++)
                {
                    FootballerState p = engine.Players[i];
                    if (p.Team != defTeam || !p.IsActiveOnPitch || p.Role == TacticalRole.Goalkeeper) continue;

                    bool hasJob = assignments.TryGetValue(p.Id, out TeamJobAssignment job);

                    // Striker discipline
                    if (p.Role == TacticalRole.Striker)
                    {
                        acc.StrikerDefTicks++;
                        acc.StrikerDefProjXSum += p.Position.X * defDirX;
                        if (hasJob && job.Job == TacticalJob.CoverDefender)
                            acc.StrikerCoverDefenderTicks++;
                    }

                    // Far-side winger opposite-flank check
                    if (p.Role == TacticalRole.Winger &&
                        defFormation.TryGetWorldAnchor(p.Id, defDirX, out Vector3 slotAnchor) &&
                        MathF.Abs(slotAnchor.Z) >= 5.0f &&
                        MathF.Abs(ballXZ.Y) >= 5.0f &&
                        MathF.Sign(ballXZ.Y) != MathF.Sign(slotAnchor.Z))
                    {
                        acc.FarSideWingerDefTicks++;
                        if (MathF.Sign(p.Position.Z) == MathF.Sign(ballXZ.Y) && MathF.Abs(p.Position.Z) >= 4.0f)
                            acc.FarSideWingerOppositeFlankTicks++;
                    }

                    // Long marker tether check
                    if (hasJob && job.Job == TacticalJob.Marker && job.TargetPlayerId is int markedId)
                    {
                        acc.MarkingTicks++;
                        FootballerState? opp = FindPlayer(engine.Players, markedId);
                        if (opp is not null)
                        {
                            float tetherDist = Vector2.Distance(
                                new Vector2(p.Position.X, p.Position.Z),
                                new Vector2(opp.Position.X, opp.Position.Z));
                            if (tetherDist > 18.0f)
                                acc.LongMarkerTetherOver18mTicks++;
                        }
                    }

                    // Back-line spread & CB overlap
                    if (p.Role is TacticalRole.CenterBack or TacticalRole.FullBack)
                    {
                        if (backLineCount < backLineProjX.Length)
                            backLineProjX[backLineCount++] = p.Position.X * defDirX;

                        if (p.Role == TacticalRole.CenterBack && !ballInSixYardScramble)
                        {
                            if (cb1Idx < 0)
                            {
                                cb1Idx = i;
                            }
                            else
                            {
                                FootballerState cb1 = engine.Players[cb1Idx];
                                float cbDist = Vector2.Distance(
                                    new Vector2(cb1.Position.X, cb1.Position.Z),
                                    new Vector2(p.Position.X, p.Position.Z));
                                if (cbDist < 2.0f)
                                    acc.CbOverlapUnder2mTicks++;
                            }
                        }
                    }
                }

                if (backLineCount >= 3)
                {
                    float min1 = float.MaxValue;
                    float min2 = float.MaxValue;
                    float max1 = float.MinValue;
                    for (int k = 0; k < backLineCount; k++)
                    {
                        float x = backLineProjX[k];
                        if (x > max1) max1 = x;
                        if (x < min1)
                        {
                            min2 = min1;
                            min1 = x;
                        }
                        else if (x < min2)
                        {
                            min2 = x;
                        }
                    }

                    acc.BackLineSamples++;
                    acc.BackLineXSpreadSum += max1 - min1;
                    if (min2 - min1 > 2.5f)
                        acc.SingleDefenderLagOver2_5m++;
                }

                // 4. Compactness & Unmarked box attackers (every 6 ticks)
                if (currentTick % CompactnessSampleInterval == 0)
                {
                    float minZ = float.MaxValue;
                    float maxZ = float.MinValue;
                    int defOutfield = 0;
                    int unmarkedBox = 0;

                    for (int i = 0; i < engine.Players.Count; i++)
                    {
                        FootballerState p = engine.Players[i];
                        if (!p.IsActiveOnPitch || p.Role == TacticalRole.Goalkeeper) continue;

                        if (p.Team == defTeam)
                        {
                            defOutfield++;
                            if (p.Position.Z < minZ) minZ = p.Position.Z;
                            if (p.Position.Z > maxZ) maxZ = p.Position.Z;
                        }
                        else
                        {
                            float depthFromGoal = (p.Position.X - ownGoalX) * defDirX;
                            if (depthFromGoal >= 0f && depthFromGoal <= pitch.PenaltyAreaLength &&
                                MathF.Abs(p.Position.Z) <= pitch.PenaltyAreaWidth * 0.5f)
                            {
                                float nearestDef = float.MaxValue;
                                for (int j = 0; j < engine.Players.Count; j++)
                                {
                                    FootballerState d = engine.Players[j];
                                    if (d.Team != defTeam || !d.IsActiveOnPitch || d.Role == TacticalRole.Goalkeeper) continue;
                                    float dist = Vector2.Distance(
                                        new Vector2(p.Position.X, p.Position.Z),
                                        new Vector2(d.Position.X, d.Position.Z));
                                    if (dist < nearestDef) nearestDef = dist;
                                }

                                if (nearestDef > 4.0f) unmarkedBox++;
                            }
                        }
                    }

                    if (defOutfield >= 4)
                    {
                        acc.CompactnessSamples++;
                        acc.TeamWidthSum += maxZ - minZ;
                        acc.UnmarkedBoxAttackerSamples += unmarkedBox;
                    }
                }
            }
            else if (lastDefTeam.HasValue)
            {
                homeBandTracker.Reset();
                awayBandTracker.Reset();
                lastDefTeam = null;
            }
        }

        acc.Matches++;
        if (engine.Rules.Phase == MatchPhase.FullTime) acc.CompletedMatches++;
        acc.TotalLiveMinutes += liveTicks / 3600.0;

        MatchAnalyticsSummary a = engine.Analytics;
        acc.PassesAttempted += a.HomePassesAttempted + a.AwayPassesAttempted;
        acc.PassesCompleted += a.HomePassesCompleted + a.AwayPassesCompleted;
        acc.Shots += a.HomeShots + a.AwayShots;
        acc.Goals += engine.Rules.HomeScore + engine.Rules.AwayScore;
        acc.HomePossessionShareSum += a.HomePossessionShare;
    }

    private static float EstimatePassForwardGain(MatchSimulationEngine engine, in BallContactEvent c, float attDirX)
    {
        if (c.IntendedReceiverId is int recvId)
        {
            FootballerState? recv = FindPlayer(engine.Players, recvId);
            if (recv is not null)
                return (recv.Position.X - c.BallPosition.X) * attDirX;
        }

        // Fallback: use ball velocity direction scaled by ~12 m nominal pass distance
        Vector2 velXZ = new(engine.Ball.Velocity.X, engine.Ball.Velocity.Z);
        float speed = velXZ.Length();
        if (speed > 0.5f)
            return (velXZ.X / speed) * attDirX * 12.0f;

        return 0f;
    }

    private static bool HasOpenForwardCorridor(
        IReadOnlyList<FootballerState> players,
        FootballerState carrier,
        float attDirX,
        PitchDimensions pitch)
    {
        // Exclude carriers already inside the last 10 m of the opponent's box
        float distToOppGoalLine = pitch.HalfLength - carrier.Position.X * attDirX;
        if (distToOppGoalLine < 10.0f) return false;

        Vector2 selfXZ = new(carrier.Position.X, carrier.Position.Z);
        Vector2 forwardDir = new(attDirX, 0f);
        const float minOpenDist = 8.0f;
        const float cosHalfAngle = 0.9063f; // cos(25 deg)

        for (int i = 0; i < players.Count; i++)
        {
            FootballerState opp = players[i];
            if (opp.Team == carrier.Team || !opp.IsActiveOnPitch || opp.Role == TacticalRole.Goalkeeper) continue;

            Vector2 toOpp = new(opp.Position.X - selfXZ.X, opp.Position.Z - selfXZ.Y);
            float dist = toOpp.Length();
            if (dist < 0.01f || dist >= minOpenDist) continue;

            float align = Vector2.Dot(toOpp / dist, forwardDir);
            if (align >= cosHalfAngle)
                return false;
        }

        return true;
    }

    private static FootballerState? FindPlayer(IReadOnlyList<FootballerState> players, int id)
    {
        for (int i = 0; i < players.Count; i++)
        {
            if (players[i].Id == id) return players[i];
        }
        return null;
    }

    private static void Merge(ScorecardAccumulator dst, ScorecardAccumulator src)
    {
        dst.Matches += src.Matches;
        dst.CompletedMatches += src.CompletedMatches;
        dst.TotalLiveMinutes += src.TotalLiveMinutes;

        dst.PassesAttempted += src.PassesAttempted;
        dst.PassesCompleted += src.PassesCompleted;
        dst.PassInterceptions += src.PassInterceptions;
        dst.ForwardPasses += src.ForwardPasses;
        dst.BackwardPasses += src.BackwardPasses;
        dst.ProgressivePasses += src.ProgressivePasses;

        dst.CarrierSpells += src.CarrierSpells;
        dst.CarryForwardMetersSum += src.CarryForwardMetersSum;
        dst.OpenCorridorSpells += src.OpenCorridorSpells;
        dst.OpenCorridorForwardCarries += src.OpenCorridorForwardCarries;
        dst.CarryDispossessions += src.CarryDispossessions;
        dst.TacklesOnCarrier += src.TacklesOnCarrier;
        dst.TacklesOnCarrierFromFront += src.TacklesOnCarrierFromFront;
        dst.UnpromptedControlDrops += src.UnpromptedControlDrops;

        dst.BackLineSamples += src.BackLineSamples;
        dst.BackLineXSpreadSum += src.BackLineXSpreadSum;
        dst.SingleDefenderLagOver2_5m += src.SingleDefenderLagOver2_5m;
        dst.BandSnapsOver3m += src.BandSnapsOver3m;

        dst.StrikerCoverDefenderTicks += src.StrikerCoverDefenderTicks;
        dst.StrikerDefTicks += src.StrikerDefTicks;
        dst.StrikerDefProjXSum += src.StrikerDefProjXSum;
        dst.FarSideWingerDefTicks += src.FarSideWingerDefTicks;
        dst.FarSideWingerOppositeFlankTicks += src.FarSideWingerOppositeFlankTicks;
        dst.MarkingTicks += src.MarkingTicks;
        dst.LongMarkerTetherOver18mTicks += src.LongMarkerTetherOver18mTicks;
        dst.CbOverlapUnder2mTicks += src.CbOverlapUnder2mTicks;

        dst.Shots += src.Shots;
        dst.Goals += src.Goals;
        dst.HomePossessionShareSum += src.HomePossessionShareSum;
        dst.ControlledDefendingTicks += src.ControlledDefendingTicks;
        dst.BeatenPresserTicks += src.BeatenPresserTicks;
        dst.UnmarkedBoxAttackerSamples += src.UnmarkedBoxAttackerSamples;
        dst.CompactnessSamples += src.CompactnessSamples;
        dst.TeamWidthSum += src.TeamWidthSum;
    }

    private static void PrintScorecardTable(string title, ScorecardAccumulator a)
    {
        double m = Math.Max(1, a.Matches);
        double mins = Math.Max(0.01, a.TotalLiveMinutes);

        Console.WriteLine($"--- {title} ---");
        Console.WriteLine($"Completed: {a.CompletedMatches}/{a.Matches} | LiveMinutes: {a.TotalLiveMinutes:F1}");
        Console.WriteLine();
        Console.WriteLine("[1. Pass Progression vs Safety]");
        Console.WriteLine($"  Side A | ForwardPassShare%            : {Pct(a.ForwardPasses, a.PassesAttempted):F1}% ({a.ForwardPasses}/{a.PassesAttempted})");
        Console.WriteLine($"  Side A | BackwardPassShare%           : {Pct(a.BackwardPasses, a.PassesAttempted):F1}% ({a.BackwardPasses}/{a.PassesAttempted})");
        Console.WriteLine($"  Side A | ProgressivePassesPerMatch    : {a.ProgressivePasses / m:F1}");
        Console.WriteLine($"  Side B | OverallPassCompletion%       : {Pct(a.PassesCompleted, a.PassesAttempted):F1}% ({a.PassesCompleted}/{a.PassesAttempted})");
        Console.WriteLine($"  Side B | PassInterceptionRate%        : {Pct(a.PassInterceptions, a.PassesAttempted):F1}% ({a.PassInterceptions})");
        Console.WriteLine();
        Console.WriteLine("[2. Open-Space Carry vs Tackle Safety]");
        Console.WriteLine($"  Side A | OpenCorridorForwardCarryRate%: {Pct(a.OpenCorridorForwardCarries, a.OpenCorridorSpells):F1}% ({a.OpenCorridorForwardCarries}/{a.OpenCorridorSpells})");
        Console.WriteLine($"  Side A | CarryForwardMetersPerPoss    : {SafeDiv(a.CarryForwardMetersSum, a.CarrierSpells):F2} m");
        Console.WriteLine($"  Side B | CarryDispossessionRate%      : {Pct(a.CarryDispossessions, a.CarrierSpells):F1}% ({a.CarryDispossessions}/{a.CarrierSpells})");
        Console.WriteLine($"  Side B | TackleOnCarryFromFront%      : {Pct(a.TacklesOnCarrierFromFront, a.TacklesOnCarrier):F1}% ({a.TacklesOnCarrierFromFront}/{a.TacklesOnCarrier})");
        Console.WriteLine($"  Side B | UnpromptedControlDrops       : {a.UnpromptedControlDrops} ({a.UnpromptedControlDrops / m:F1}/match)");
        Console.WriteLine();
        Console.WriteLine("[3. Defensive Line vs Role Discipline]");
        Console.WriteLine($"  Side A | BackLineXSpreadMeters        : {SafeDiv(a.BackLineXSpreadSum, a.BackLineSamples):F2} m");
        Console.WriteLine($"  Side A | SingleDefenderLagOver2_5m%   : {Pct(a.SingleDefenderLagOver2_5m, a.BackLineSamples):F1}%");
        Console.WriteLine($"  Side A | BandSnapOver3mPerMin         : {a.BandSnapsOver3m / mins:F2} /min ({a.BandSnapsOver3m} snaps)");
        Console.WriteLine($"  Side B | StrikerCoverDefenderTicks    : {a.StrikerCoverDefenderTicks}");
        Console.WriteLine($"  Side B | StrikerMeanDefProjX          : {SafeDiv(a.StrikerDefProjXSum, a.StrikerDefTicks):F2} m");
        Console.WriteLine($"  Side B | FarSideWingerOppositeFlank   : {Pct(a.FarSideWingerOppositeFlankTicks, a.FarSideWingerDefTicks):F2}% ({a.FarSideWingerOppositeFlankTicks}/{a.FarSideWingerDefTicks} ticks)");
        Console.WriteLine($"  Side B | LongMarkerTetherOver18m      : {Pct(a.LongMarkerTetherOver18mTicks, a.MarkingTicks):F2}% ({a.LongMarkerTetherOver18mTicks}/{a.MarkingTicks} ticks)");
        Console.WriteLine($"  Side B | CbOverlapUnder2mTicks        : {a.CbOverlapUnder2mTicks}");
        Console.WriteLine();
        Console.WriteLine("[4. Overall Match Health]");
        Console.WriteLine($"  Side A | ShotsPerMatch                : {a.Shots / m:F1}");
        Console.WriteLine($"  Side A | GoalsPerMatch                : {a.Goals / m:F2}");
        Console.WriteLine($"  Side A | PossessionBalance (Home%)    : {(a.HomePossessionShareSum / m) * 100.0:F1}%");
        Console.WriteLine($"  Side B | BeatenPresserRate%           : {Pct(a.BeatenPresserTicks, a.ControlledDefendingTicks):F2}%");
        Console.WriteLine($"  Side B | AvgUnmarkedBoxAttackers      : {(a.UnmarkedBoxAttackerSamples * (CompactnessSampleInterval / 3600.0)) / mins:F2}");
        Console.WriteLine($"  Side B | AvgTeamWidthMeters           : {SafeDiv(a.TeamWidthSum, a.CompactnessSamples):F1} m");
    }

    private static double Pct(long num, long den) => den > 0 ? (num * 100.0) / den : 0.0;
    private static double SafeDiv(double num, long den) => den > 0 ? num / den : 0.0;
}
