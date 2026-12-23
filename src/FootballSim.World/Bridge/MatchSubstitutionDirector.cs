using System;
using System.Collections.Generic;
using FootballSim;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Rules;
using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.Simulation;
using FootballSim.World.World;

namespace FootballSim.World.Bridge;

/// <summary>
/// Deterministic Stage C5 bridge-side substitution manager operating on both teams' real
/// <see cref="SelectedLineup.Bench"/>. Driven identically by headless simulation
/// (<see cref="WorldMatchBridge.SimulateHeadless"/>) and live Godot matches (<c>MatchClientNode</c>).
///
/// <para>Evaluates at fixed canonical match-clock windows (<c>45', 55', 60', 65', 70', 75', 80', 85'</c>)
/// and queues substitutions through <see cref="MatchSimulationEngine.QueueSubstitution"/>, which executes
/// them safely on the next dead-ball stoppage.</para>
/// </summary>
public sealed class MatchSubstitutionDirector
{
    private static readonly int[] EvaluationWindows = { 45, 55, 60, 65, 70, 75, 80, 85 };

    private readonly WorldState _world;
    private readonly WorldMatchSetup _setup;
    private readonly bool[] _homeBenchUsed;
    private readonly bool[] _awayBenchUsed;
    private readonly HashSet<int> _pendingOrReplacedHomeShirts = new();
    private readonly HashSet<int> _pendingOrReplacedAwayShirts = new();
    private readonly Dictionary<int, PlayerId> _engineIdToWorldId = new();
    private int _nextWindowIndex;

    /// <summary>True once a substitution for the human player has been queued on the engine.</summary>
    public bool IsHumanSubOutQueued { get; private set; }

    public MatchSubstitutionDirector(WorldState world, WorldMatchSetup setup)
    {
        _world = world ?? throw new ArgumentNullException(nameof(world));
        _setup = setup ?? throw new ArgumentNullException(nameof(setup));

        _homeBenchUsed = new bool[setup.HomeBenchPlayers.Count];
        _awayBenchUsed = new bool[setup.AwayBenchPlayers.Count];

        for (int i = 0; i < setup.HomeShirtPlayers.Count; i++)
            _engineIdToWorldId[i + 1] = setup.HomeShirtPlayers[i];
        for (int i = 0; i < setup.AwayShirtPlayers.Count; i++)
            _engineIdToWorldId[WorldMatchBridge.PlayersPerTeam + i + 1] = setup.AwayShirtPlayers[i];
    }

    /// <summary>
    /// Evaluates whether either team should queue substitutions at the current match clock.
    /// Call once per tick (or after each tick batch) while the match is in progress.
    /// </summary>
    public void Evaluate(MatchSimulationEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (engine.Rules.Phase == MatchPhase.FullTime) return;
        if (_nextWindowIndex >= EvaluationWindows.Length) return;
        if (_setup.IsTrialMatch) return; // Short trial scrimmages use fixed squads.

        float canonicalMinute = CanonicalMinuteOf(engine);
        int windowMinute = EvaluationWindows[_nextWindowIndex];

        // Half-time window triggers as soon as Phase == HalfTime or clock crosses 45'.
        bool ready = windowMinute == 45
            ? engine.Rules.Phase == MatchPhase.HalfTime || canonicalMinute >= 45f
            : canonicalMinute >= windowMinute;
        if (!ready) return;

        while (_nextWindowIndex < EvaluationWindows.Length &&
               (EvaluationWindows[_nextWindowIndex] == 45
                   ? (engine.Rules.Phase == MatchPhase.HalfTime || canonicalMinute >= 45f)
                   : canonicalMinute >= EvaluationWindows[_nextWindowIndex]))
        {
            int evalMinute = EvaluationWindows[_nextWindowIndex++];
            EvaluateTeam(engine, TeamId.Home, evalMinute);
            EvaluateTeam(engine, TeamId.Away, evalMinute);
        }
    }

    /// <summary>Converts the engine's match clock into canonical 0..90 match minutes.</summary>
    public float CanonicalMinuteOf(MatchSimulationEngine engine)
    {
        float fullDurationSeconds = MathF.Max(1f, 2f * _setup.Config.HalfDurationSeconds);
        return Math.Clamp((engine.Rules.MatchClockSeconds / fullDurationSeconds) * 90f, 0f, 95f);
    }

    /// <summary>
    /// Checks whether the human player can currently request to be substituted off at the next stoppage.
    /// </summary>
    public bool CanRequestHumanSubOut(MatchSimulationEngine engine, out string? disabledReason)
    {
        ArgumentNullException.ThrowIfNull(engine);

        if (_setup.IsTrialMatch)
        {
            disabledReason = "Unavailable in Trial Matches";
            return false;
        }

        if (engine.Rules.Phase == MatchPhase.FullTime)
        {
            disabledReason = "Match Ended";
            return false;
        }

        if (IsHumanSubOutQueued)
        {
            disabledReason = "Sub Queued (Next Stoppage)";
            return false;
        }

        FootballerState? human = FindActiveHumanPlayer(engine);
        if (human is null)
        {
            disabledReason = "Not On Pitch";
            return false;
        }

        if (human.Role == TacticalRole.Goalkeeper)
        {
            disabledReason = "Goalkeeper Cannot Sub Out";
            return false;
        }

        TeamId humanTeam = human.Team;
        HashSet<int> replacedShirts = humanTeam == TeamId.Home
            ? _pendingOrReplacedHomeShirts
            : _pendingOrReplacedAwayShirts;

        if (replacedShirts.Contains(human.ShirtNumber))
        {
            disabledReason = "Sub Queued (Next Stoppage)";
            return false;
        }

        int usedOrPending = Math.Max(engine.SubstitutionsUsed(humanTeam), replacedShirts.Count);
        if (usedOrPending >= MatchSimulationEngine.MaxSubstitutionsPerTeam)
        {
            disabledReason = "No Substitutions Remaining";
            return false;
        }

        if (!HasUnusedOutfieldBenchPlayer(humanTeam))
        {
            disabledReason = "No Outfield Substitutes Available";
            return false;
        }

        disabledReason = null;
        return true;
    }

    /// <summary>
    /// Queues an immediate substitution for the active human player on the next dead-ball stoppage.
    /// </summary>
    public bool TryRequestHumanSubOut(MatchSimulationEngine engine, out string statusMessage)
    {
        ArgumentNullException.ThrowIfNull(engine);

        if (!CanRequestHumanSubOut(engine, out string? disabledReason))
        {
            statusMessage = disabledReason ?? "Cannot request substitution.";
            return false;
        }

        FootballerState? human = FindActiveHumanPlayer(engine);
        if (human is null)
        {
            statusMessage = "Not On Pitch";
            return false;
        }

        TeamId humanTeam = human.Team;
        IReadOnlyList<PlayerId> benchPlayers = humanTeam == TeamId.Home ? _setup.HomeBenchPlayers : _setup.AwayBenchPlayers;
        IReadOnlyList<MatchPlayerSpec> benchSpecs = humanTeam == TeamId.Home ? _setup.HomeBenchSpecs : _setup.AwayBenchSpecs;
        bool[] benchUsed = humanTeam == TeamId.Home ? _homeBenchUsed : _awayBenchUsed;
        HashSet<int> replacedShirts = humanTeam == TeamId.Home ? _pendingOrReplacedHomeShirts : _pendingOrReplacedAwayShirts;

        ClubId clubId = humanTeam == TeamId.Home ? _setup.HomeClubId : _setup.AwayClubId;
        if (!_world.Clubs.TryGet(clubId, out WorldClub? club) || club is null)
        {
            statusMessage = "Club Data Unavailable";
            return false;
        }

        int canonicalMinute = (int)MathF.Floor(CanonicalMinuteOf(engine));
        int bestBenchIdx = PickBenchReplacement(
            club,
            benchPlayers,
            benchUsed,
            human.Role,
            canonicalMinute,
            chasingAttackSwap: false,
            subOutUrgency: 1.0f);

        // Relaxed fallback: if every remaining outfield bench player had fit < 0.30f, still honor
        // the user's explicit request by picking the highest-fit unused outfield substitute.
        if (bestBenchIdx < 0)
        {
            bestBenchIdx = PickFallbackOutfieldBenchReplacement(club, benchPlayers, benchSpecs.Count, benchUsed, human.Role);
        }

        if (bestBenchIdx < 0 || bestBenchIdx >= benchSpecs.Count)
        {
            statusMessage = "No Outfield Substitutes Available";
            return false;
        }

        if (!engine.QueueSubstitution(humanTeam, human.ShirtNumber, benchSpecs[bestBenchIdx]))
        {
            statusMessage = "No Substitutions Remaining";
            return false;
        }

        benchUsed[bestBenchIdx] = true;
        replacedShirts.Add(human.ShirtNumber);
        IsHumanSubOutQueued = true;
        statusMessage = "SUB REQUESTED — NEXT STOPPAGE";
        return true;
    }

    private static FootballerState? FindActiveHumanPlayer(MatchSimulationEngine engine)
    {
        if (engine.ActiveHumanPlayerId is not int humanId) return null;
        IReadOnlyList<FootballerState> players = engine.Players;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (p.Id == humanId && p.IsActiveOnPitch) return p;
        }
        return null;
    }

    private bool HasUnusedOutfieldBenchPlayer(TeamId team)
    {
        IReadOnlyList<PlayerId> benchPlayers = team == TeamId.Home ? _setup.HomeBenchPlayers : _setup.AwayBenchPlayers;
        IReadOnlyList<MatchPlayerSpec> benchSpecs = team == TeamId.Home ? _setup.HomeBenchSpecs : _setup.AwayBenchSpecs;
        bool[] benchUsed = team == TeamId.Home ? _homeBenchUsed : _awayBenchUsed;
        int limit = Math.Min(benchPlayers.Count, benchSpecs.Count);

        for (int i = 0; i < limit; i++)
        {
            if (benchUsed[i]) continue;
            if (!_world.Players.TryGet(benchPlayers[i], out WorldPlayer? candidate) || candidate is null) continue;
            if (candidate.PrimaryPosition == PlayerPosition.GK) continue;
            return true;
        }

        return false;
    }

    private int PickFallbackOutfieldBenchReplacement(
        WorldClub club,
        IReadOnlyList<PlayerId> benchPlayers,
        int specCount,
        bool[] benchUsed,
        TacticalRole outgoingRole)
    {
        PlayerPosition targetPos = DefaultPositionForRole(outgoingRole);
        int limit = Math.Min(benchPlayers.Count, specCount);
        int bestIdx = -1;
        float bestScore = float.NegativeInfinity;

        for (int i = 0; i < limit; i++)
        {
            if (benchUsed[i]) continue;
            if (!_world.Players.TryGet(benchPlayers[i], out WorldPlayer? candidate) || candidate is null) continue;
            if (candidate.PrimaryPosition == PlayerPosition.GK) continue;

            float fit = PositionFitScore(candidate, outgoingRole, targetPos);
            float selection = SquadSelector.SelectionScore(candidate, targetPos, club);
            float score = fit * 0.65f + selection * 0.35f;
            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    private void EvaluateTeam(MatchSimulationEngine engine, TeamId team, int canonicalMinute)
    {
        IReadOnlyList<PlayerId> benchPlayers = team == TeamId.Home ? _setup.HomeBenchPlayers : _setup.AwayBenchPlayers;
        IReadOnlyList<MatchPlayerSpec> benchSpecs = team == TeamId.Home ? _setup.HomeBenchSpecs : _setup.AwayBenchSpecs;
        bool[] benchUsed = team == TeamId.Home ? _homeBenchUsed : _awayBenchUsed;
        HashSet<int> replacedShirts = team == TeamId.Home ? _pendingOrReplacedHomeShirts : _pendingOrReplacedAwayShirts;

        if (benchPlayers.Count == 0 || benchSpecs.Count == 0) return;

        int subsAlready = Math.Max(engine.SubstitutionsUsed(team), replacedShirts.Count);
        if (subsAlready >= MatchSimulationEngine.MaxSubstitutionsPerTeam) return;

        ClubId clubId = team == TeamId.Home ? _setup.HomeClubId : _setup.AwayClubId;
        if (!_world.Clubs.TryGet(clubId, out WorldClub? club) || club is null) return;

        int teamGoals = team == TeamId.Home ? engine.Rules.HomeScore : engine.Rules.AwayScore;
        int oppGoals = team == TeamId.Home ? engine.Rules.AwayScore : engine.Rules.HomeScore;
        int goalDiff = teamGoals - oppGoals;
        float possessionShare = team == TeamId.Home
            ? engine.Analytics.HomePossessionShare
            : 1f - engine.Analytics.HomePossessionShare;

        // At most 1 sub per evaluation window (up to 2 at 70'+ when trailing), keeping pacing realistic.
        int maxSubsThisWindow = canonicalMinute >= 70 && goalDiff < 0 ? 2 : 1;
        int queuedThisWindow = 0;

        while (queuedThisWindow < maxSubsThisWindow &&
               subsAlready + queuedThisWindow < MatchSimulationEngine.MaxSubstitutionsPerTeam)
        {
            // Find the strongest sub-out candidate among active outfield starters on this team.
            FootballerState? bestOutgoing = null;
            float bestSubOutUrgency = 0f;
            bool chasingAttackSwap = false;

            IReadOnlyList<FootballerState> players = engine.Players;
            for (int i = 0; i < players.Count; i++)
            {
                FootballerState p = players[i];
                if (p.Team != team || !p.IsActiveOnPitch) continue;
                if (p.Role == TacticalRole.Goalkeeper) continue; // Never sub a healthy GK.
                if (replacedShirts.Contains(p.ShirtNumber)) continue;

                float urgency = ScoreSubOutUrgency(
                    engine, p, canonicalMinute, teamGoals, oppGoals, possessionShare, out bool wantsAttacker);
                if (urgency > bestSubOutUrgency)
                {
                    bestSubOutUrgency = urgency;
                    bestOutgoing = p;
                    chasingAttackSwap = wantsAttacker;
                }
            }

            if (bestOutgoing is null || bestSubOutUrgency < 0.45f) break;

            // Find the best available bench replacement for this slot.
            int bestBenchIdx = PickBenchReplacement(
                club,
                benchPlayers,
                benchUsed,
                bestOutgoing.Role,
                canonicalMinute,
                chasingAttackSwap,
                bestSubOutUrgency);

            if (bestBenchIdx < 0) break;

            MatchPlayerSpec incomingSpec = chasingAttackSwap
                ? benchSpecs[bestBenchIdx] with { Role = TacticalRole.Striker }
                : benchSpecs[bestBenchIdx];
            if (engine.QueueSubstitution(team, bestOutgoing.ShirtNumber, incomingSpec))
            {
                benchUsed[bestBenchIdx] = true;
                replacedShirts.Add(bestOutgoing.ShirtNumber);
                if (engine.ActiveHumanPlayerId == bestOutgoing.Id)
                {
                    IsHumanSubOutQueued = true;
                }
                queuedThisWindow++;
            }
            else
            {
                break;
            }
        }
    }

    private float ScoreSubOutUrgency(
        MatchSimulationEngine engine,
        FootballerState player,
        int canonicalMinute,
        int teamGoals,
        int oppGoals,
        float possessionShare,
        out bool wantsAttacker)
    {
        wantsAttacker = false;
        MatchPlayerPerformance? perf = engine.PlayerStats.Get(player.Id);

        // Compute effective stamina: in scaled-time matches (HalfDurationSeconds < 2400), blend real
        // engine stamina with canonical elapsed fatigue so fatigue subs fire identically in short matches.
        float effectiveStamina = EffectiveStaminaOf(player, perf, canonicalMinute);

        float urgency = 0f;

        // 1. Fatigue trigger: < 0.35 after 55', or < 0.25 anytime.
        if (effectiveStamina < 0.25f)
        {
            urgency = MathF.Max(urgency, 0.90f + (0.25f - effectiveStamina));
        }
        else if (canonicalMinute >= 55 && effectiveStamina < 0.35f)
        {
            urgency = MathF.Max(urgency, 0.55f + (0.35f - effectiveStamina) * 2.2f);
        }
        else if (canonicalMinute >= 65 && effectiveStamina < 0.48f)
        {
            urgency = MathF.Max(urgency, 0.46f + (0.48f - effectiveStamina) * 1.1f);
        }

        // 2. Performance trigger: live rating < 5.6 after 62'.
        if (canonicalMinute >= 62 && perf is not null)
        {
            float liveRating = MatchRatingCalculator.Rate(
                perf, player.Team == TeamId.Home, teamGoals, oppGoals, perf.Role, possessionShare);
            if (liveRating < 5.6f)
            {
                urgency = MathF.Max(urgency, 0.62f + (5.6f - liveRating) * 0.35f);
            }
        }

        // 3. Discipline trigger: yellow card on defender/DM while leading after 68'.
        int goalDiff = teamGoals - oppGoals;
        if (canonicalMinute >= 68 && goalDiff > 0 && perf is not null && perf.YellowCards > 0 &&
            player.Role is TacticalRole.CenterBack or TacticalRole.FullBack or TacticalRole.DefensiveMidfielder)
        {
            urgency = MathF.Max(urgency, 0.72f);
        }

        // 4. Tactical chase trigger: trailing after 70' -> swap DM/CM for an attacker.
        if (canonicalMinute >= 70 && goalDiff < 0 &&
            player.Role is TacticalRole.DefensiveMidfielder or TacticalRole.CentralMidfielder)
        {
            urgency = MathF.Max(urgency, 0.64f);
            wantsAttacker = true;
        }

        // 5. Fresh legs late-game rotation (60'+) so realistic 2-4 subs occur in normal matches.
        if (canonicalMinute >= 60 && effectiveStamina < 0.62f)
        {
            float lateFactor = (canonicalMinute - 55) / 35f; // 0.14 at 60', 0.86 at 85'
            float freshLegsScore = 0.28f + lateFactor * 0.34f + (0.62f - effectiveStamina) * 0.65f;
            urgency = MathF.Max(urgency, freshLegsScore);
        }

        return urgency;
    }

    private float EffectiveStaminaOf(FootballerState player, MatchPlayerPerformance? perf, int canonicalMinute)
    {
        float raw = player.Stamina01;
        if (_setup.Config.HalfDurationSeconds >= 2400f) return raw;

        float startStamina = perf?.StartingStamina01 ?? 1f;
        float staminaAttr = 60f;
        if (_engineIdToWorldId.TryGetValue(player.Id, out PlayerId pid) &&
            _world.Players.TryGet(pid, out WorldPlayer? wp) && wp is not null)
        {
            staminaAttr = wp.Attributes.Current(AttributeId.Stamina);
        }

        float expectedDrain = (canonicalMinute / 90f) * 0.58f * (1.15f - 0.30f * (staminaAttr / 100f));
        float projected = Math.Clamp(startStamina - expectedDrain, 0.05f, 1f);
        return MathF.Min(raw, projected);
    }

    private int PickBenchReplacement(
        WorldClub club,
        IReadOnlyList<PlayerId> benchPlayers,
        bool[] benchUsed,
        TacticalRole outgoingRole,
        int canonicalMinute,
        bool chasingAttackSwap,
        float subOutUrgency)
    {
        PlayerPosition targetPos = chasingAttackSwap
            ? PlayerPosition.ST
            : DefaultPositionForRole(outgoingRole);

        int bestIdx = -1;
        float bestScore = float.NegativeInfinity;

        for (int i = 0; i < benchPlayers.Count; i++)
        {
            if (benchUsed[i]) continue;
            PlayerId pid = benchPlayers[i];
            if (!_world.Players.TryGet(pid, out WorldPlayer? candidate) || candidate is null) continue;
            if (candidate.PrimaryPosition == PlayerPosition.GK) continue; // Don't bring a GK on outfield.

            float fit = PositionFitScore(candidate, outgoingRole, targetPos);
            if (fit < 0.30f) continue;

            float selection = SquadSelector.SelectionScore(candidate, targetPos, club);
            float score = fit * 0.65f + selection * 0.35f;

            // Realistic human sub-in window (55'-78'): when the human is on the bench and fits the
            // outgoing slot's position group, give a modest deterministic boost without guaranteeing 100%.
            bool isHumanCandidate = _setup.HumanStartsOnBench &&
                                    _setup.HumanPlayerId.HasValue &&
                                    _setup.HumanPlayerId.Value == pid;
            if (isHumanCandidate && canonicalMinute is >= 55 and <= 78 && fit >= 0.55f)
            {
                float trust = club.ManagerTrustOf(pid);
                // Deterministic per-match variance from MatchSeed so unused sub remains a valid outcome.
                ulong h = (_setup.MatchSeed ^ ((ulong)pid.Value * 0x9E3779B97F4A7C15UL)) % 100UL;
                float matchRoll = h / 100f; // 0.00..0.99
                if (subOutUrgency >= 0.50f && (trust >= 0.42f || matchRoll >= 0.25f))
                {
                    score += 0.22f + trust * 0.12f;
                }
            }

            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    private static float PositionFitScore(WorldPlayer candidate, TacticalRole outgoingRole, PlayerPosition targetPos)
    {
        float familiarity01 = candidate.FamiliarityOf(targetPos) / 100f;
        TacticalRole candRole = PositionGraph.ToTacticalRole(candidate.PrimaryPosition);

        if (candRole == outgoingRole) return MathF.Max(0.85f, 0.70f + 0.30f * familiarity01);
        if (SameLineGroup(candRole, outgoingRole)) return MathF.Max(0.62f, 0.45f + 0.40f * familiarity01);
        if (familiarity01 >= 0.40f) return 0.45f + 0.40f * familiarity01;
        return 0.20f + 0.30f * familiarity01;
    }

    private static bool SameLineGroup(TacticalRole a, TacticalRole b)
    {
        bool aDef = a is TacticalRole.CenterBack or TacticalRole.FullBack;
        bool bDef = b is TacticalRole.CenterBack or TacticalRole.FullBack;
        if (aDef && bDef) return true;

        bool aMid = a is TacticalRole.DefensiveMidfielder or TacticalRole.CentralMidfielder;
        bool bMid = b is TacticalRole.DefensiveMidfielder or TacticalRole.CentralMidfielder;
        if (aMid && bMid) return true;

        bool aAtt = a is TacticalRole.Winger or TacticalRole.Striker;
        bool bAtt = b is TacticalRole.Winger or TacticalRole.Striker;
        return aAtt && bAtt;
    }

    private static PlayerPosition DefaultPositionForRole(TacticalRole role) => role switch
    {
        TacticalRole.Goalkeeper => PlayerPosition.GK,
        TacticalRole.CenterBack => PlayerPosition.CB,
        TacticalRole.FullBack => PlayerPosition.LB,
        TacticalRole.DefensiveMidfielder => PlayerPosition.CDM,
        TacticalRole.CentralMidfielder => PlayerPosition.CM,
        TacticalRole.Winger => PlayerPosition.LW,
        _ => PlayerPosition.ST
    };
}
