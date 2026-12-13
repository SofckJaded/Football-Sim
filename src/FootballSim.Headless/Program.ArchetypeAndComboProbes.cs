using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using FootballSim.Scenarios;
using FootballSim.Tactics;

namespace FootballSim.Headless;

public static partial class Program
{
    // ---------------------------------------------------------------------------------------------
    // A7.6 -- archetypes as preferences on one pipeline.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Player archetypes, for the A7.6 probe's census and breakdown tables.</summary>
    private static readonly int ArchetypeCount = Enum.GetValues(typeof(PlayerArchetype)).Length;

    /// <summary>Candidate kinds, for the A7.6 probe's chosen-action table.</summary>
    private static readonly int CandidateKindCount = Enum.GetValues(typeof(CandidateKind)).Length;

    /// <summary>Run kinds, for the A7.6 probe's off-ball table.</summary>
    private static readonly int RunKindCount = Enum.GetValues(typeof(RunKind)).Length;

    /// <summary>How often (ticks) the A7.6 probe samples a player's chosen action and adopted run.</summary>
    private const int ArchetypeSampleInterval = 6;

    /// <summary>One A7.6 probe variant's accumulators. Two exist: archetypes on, and the uniform squad.</summary>
    private sealed class ArchetypeEvidenceTotals
    {
        public int Matches;
        public long Ticks;
        public long PassesAttempted;
        public long PassesCompleted;
        public long Shots;
        public long Crosses;
        public long Lofted;
        public long Driven;
        public long TeamCalls;
        public long RunAdoptions;
        public long SweepCommitments;
        public long KeeperSupportSamples;
        public double KeeperSupportDepthSum;
        public long ScanStarts;
        public long ScanTicks;
        public long ObserverTicks;
        public long ActionSamples;
        public int ArchetypePlayers;
        public readonly int[] Census = new int[ArchetypeCount];
        public readonly long[] CrossesByArchetype = new long[ArchetypeCount];
        public readonly long[,] RunAdoptionsByArchetype = new long[ArchetypeCount, RunKindCount];
        public readonly long[,] ActionSamplesByArchetype = new long[ArchetypeCount, CandidateKindCount];

        public double KeeperSupportDepthMean =>
            KeeperSupportSamples <= 0 ? 0d : KeeperSupportDepthSum / KeeperSupportSamples;
    }

    /// <summary>
    /// A7.6 evidence: <b>archetypes are preferences on one decision pipeline</b>, measured as a same-seed
    /// A/B between the default squad and the uniform pre-A7.6 squad.
    ///
    /// The same seed is simulated twice: once with <see cref="AiRuntimeConfig.EnableArchetypes"/> on (the
    /// default XI fields all seven archetypes once each) and once off (every player is
    /// <see cref="PlayerArchetype.None"/>). Both runs are reported side by side, so the differences are the
    /// archetype preference and not a different world.
    ///
    /// What the columns are, and the consumer each one proves is live:
    /// <list type="bullet">
    /// <item><b>squad census</b> - which archetypes the two builds actually field;</item>
    /// <item><b>keeper support depth</b> - the mean distance off his goal line while his own team has the
    /// ball: the sweeper keeper's support-depth preference (<see cref="GoalkeeperSupportModel"/>) reaching
    /// positioning;</item>
    /// <item><b>sweep commitments</b> - transitions into a "GK:Rush1v1Sweep"/"GK:Block1v1" command, i.e. the
    /// sweeper keeper's wider commit window reaching a decision;</item>
    /// <item><b>run adoptions by archetype and kind</b> - off-ball paths actually adopted from the run
    /// generator: the run-kind preference reaching the scorer (a touchline winger holding width, an inverted
    /// fullback underlapping);</item>
    /// <item><b>chosen player-ticks by archetype and action kind</b> - which actions each archetype spends
    /// its decisions on: the tendency deltas reaching the carrier's candidate scores.</item>
    /// </list>
    ///
    /// The verdict does not require the aggregate match numbers to be "better" (there is nothing to be better
    /// at yet - A9 owns tuning); it requires the features to be <b>live and distinct</b>: both builds complete
    /// every seed, the default squad fields all seven archetypes while the uniform squad fields none, the
    /// sweeper keeper stands measurably deeper in possession, and the preferred run kinds are actually
    /// adopted. The controlled single-choice evidence is <c>PlayerArchetypeTests</c>.
    /// </summary>
    private static bool RunArchetypeEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 3;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 600f;

        Console.WriteLine($"=== A7.6 archetype evidence: same-seed A/B, {seedCount} seeds x {halfSeconds * 2f:F0} s" +
                          " -- default squad vs the uniform pre-A7.6 squad ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine("Preference model   : role tendencies +/- archetype deltas (clamped 0..1); run-kind preference");
        Console.WriteLine($"                     x{PlayerArchetypeProfile.RunPreferenceWeight:F2} on the run score; scan refresh" +
                          " x(1.35 - 0.70*appetite); keeper contest");
        Console.WriteLine("                     margin x(0.60 + 0.80*aggression) and support depth x(0.50 + 1.00*aggression).");
        Console.WriteLine("                     No candidate set, sight cone, reach or contact rule differs - only weights and attention.");
        Console.WriteLine($"Archetypes ON      : {DescribeArchetypeSquad(archetypes: true)}");
        Console.WriteLine($"Archetypes OFF     : {DescribeArchetypeSquad(archetypes: false)}");
        Console.WriteLine();

        var on = new ArchetypeEvidenceTotals();
        var off = new ArchetypeEvidenceTotals();
        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            bool completedOn = RunArchetypeMatch(seed, halfSeconds, archetypes: true, on, out string onLine);
            bool completedOff = RunArchetypeMatch(seed, halfSeconds, archetypes: false, off, out string offLine);
            Console.WriteLine($"Seed {seed}:");
            Console.WriteLine($"  ON  : {(completedOn ? "FT       " : "INCOMPLETE")} | {onLine}");
            Console.WriteLine($"  OFF : {(completedOff ? "FT       " : "INCOMPLETE")} | {offLine}");
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ===");
        if (on.Matches == 0 || off.Matches == 0)
        {
            Console.WriteLine("No completed match to measure.");
            return false;
        }

        Console.WriteLine($"{"metric",-26}{"ON",12}{"OFF",12}");
        Console.WriteLine($"{"completed matches",-26}{on.Matches,12}{off.Matches,12}");
        Console.WriteLine($"{"live ticks",-26}{on.Ticks,12}{off.Ticks,12}");
        Console.WriteLine($"{"passes attempted",-26}{on.PassesAttempted,12}{off.PassesAttempted,12}");
        Console.WriteLine($"{"passes completed",-26}{on.PassesCompleted,12}{off.PassesCompleted,12}");
        Console.WriteLine($"{"shots",-26}{on.Shots,12}{off.Shots,12}");
        Console.WriteLine($"{"crosses executed",-26}{on.Crosses,12}{off.Crosses,12}");
        Console.WriteLine($"{"lofted executed",-26}{on.Lofted,12}{off.Lofted,12}");
        Console.WriteLine($"{"driven executed",-26}{on.Driven,12}{off.Driven,12}");
        Console.WriteLine($"{"team calls",-26}{on.TeamCalls,12}{off.TeamCalls,12}");
        Console.WriteLine($"{"run adoptions",-26}{on.RunAdoptions,12}{off.RunAdoptions,12}");
        Console.WriteLine($"{"sweep commitments",-26}{on.SweepCommitments,12}{off.SweepCommitments,12}");
        Console.WriteLine($"{"keeper support depth m",-26}{on.KeeperSupportDepthMean,12:F2}{off.KeeperSupportDepthMean,12:F2}");
        Console.WriteLine($"{"scan starts",-26}{on.ScanStarts,12}{off.ScanStarts,12}");
        Console.WriteLine($"{"scan tick share",-26}{(on.ObserverTicks == 0 ? 0d : (double)on.ScanTicks / on.ObserverTicks),12:F4}" +
                          $"{(off.ObserverTicks == 0 ? 0d : (double)off.ScanTicks / off.ObserverTicks),12:F4}");

        int distinctArchetypes = CountArchetypes(on);
        long preferredRunAdoptions = CountPreferredRunAdoptions(on);
        Console.WriteLine();
        Console.WriteLine($"Archetypes fielded : {distinctArchetypes} distinct, {on.ArchetypePlayers} players (on) |" +
                          $" {off.ArchetypePlayers} players (off)");
        Console.WriteLine($"Preferred runs     : {preferredRunAdoptions} of {on.RunAdoptions} adoptions were a kind the" +
                          " player's archetype prefers (positive run preference)");

        Console.WriteLine();
        Console.WriteLine("Run adoptions by archetype (ON; kind count):");
        WriteArchetypeRunAdoptionTable(on);
        Console.WriteLine();
        Console.WriteLine("Chosen player-ticks by archetype (ON; action kind share):");
        WriteArchetypeActionTable(on);
        Console.WriteLine();
        Console.WriteLine($"Crosses by kicker archetype (ON): {DescribeArchetypeCounts(on.CrossesByArchetype)}");

        bool completeBoth = on.Matches == seedCount && off.Matches == seedCount;
        bool assignment = distinctArchetypes == 7 && off.ArchetypePlayers == 0;
        bool keeperDeeper = on.KeeperSupportDepthMean > off.KeeperSupportDepthMean + 0.1d;
        bool preferencesLive = preferredRunAdoptions > 0 && on.ActionSamples > 0;
        bool ok = completeBoth && assignment && keeperDeeper && preferencesLive;

        Console.WriteLine();
        Console.WriteLine(ok
            ? "RESULT: PASS -- the default squad fields all seven archetypes as preferences and the uniform squad" +
              " none; the sweeper keeper stands deeper in possession, and the preferred run kinds and actions are" +
              " live without a candidate, sight or limit changing"
            : "RESULT: FAIL -- incomplete match, archetype assignment, preferred runs/actions or the sweeper" +
              " keeper's support depth failed to separate the two builds");
        return ok;
    }

    /// <summary>
    /// Runs one A7.6 probe match and folds it into <paramref name="totals"/>. Returns whether the match reached
    /// full time and a one-line summary for the per-seed report.
    /// </summary>
    private static bool RunArchetypeMatch(
        ulong seed,
        float halfSeconds,
        bool archetypes,
        ArchetypeEvidenceTotals totals,
        out string line)
    {
        var ai = new AiRuntimeConfig { EnableArchetypes = archetypes };
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = seed,
            PlayersPerTeam = 11,
            HalfDurationSeconds = halfSeconds,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack,
            Ai = ai
        });
        int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;

        foreach (FootballerState player in engine.Players)
        {
            totals.Census[(int)player.Archetype]++;
            if (player.Archetype != PlayerArchetype.None) totals.ArchetypePlayers++;
        }

        var lastAdoptedTick = new Dictionary<int, int>();
        var lastKeeperSummary = new Dictionary<int, string>();
        long seedCrosses = 0;
        long seedLofted = 0;
        long seedDriven = 0;

        while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
        {
            engine.StepTick();
            if (engine.Rules.Phase == MatchPhase.FullTime) break;

            // Executed deliveries, by the kicker's archetype: the touchline winger's cross appetite reaching
            // a struck ball, not only a candidate score.
            IReadOnlyList<BallContactAttempt> attempts = engine.LastContactAttempts;
            if (attempts.Count > 0 && attempts[0].Tick == engine.CurrentTick)
            {
                foreach (BallContactAttempt attempt in attempts)
                {
                    if (!attempt.WantedKick || !attempt.Executed) continue;
                    switch (attempt.Intent)
                    {
                        case KickIntentType.Cross:
                            seedCrosses++;
                            break;
                        case KickIntentType.LoftedPass:
                        case KickIntentType.LobbedThroughPass:
                            seedLofted++;
                            break;
                        case KickIntentType.DrivenPass:
                            seedDriven++;
                            break;
                    }

                    if (attempt.Intent == KickIntentType.Cross)
                    {
                        foreach (FootballerState player in engine.Players)
                        {
                            if (player.Id != attempt.PlayerId) continue;
                            totals.CrossesByArchetype[(int)player.Archetype]++;
                            break;
                        }
                    }
                }
            }

            // A sweep is a decision, not a tick: count the transition into a sweep/block command.
            foreach (FootballerState player in engine.Players)
            {
                if (!player.IsActiveOnPitch || player.Role != TacticalRole.Goalkeeper) continue;
                string summary = engine.GetController(player.Id).GetDebugSummary();
                lastKeeperSummary.TryGetValue(player.Id, out string? previous);
                bool sweeping = IsSweepSummary(summary);
                if (sweeping && previous is not null && !IsSweepSummary(previous)) totals.SweepCommitments++;
                lastKeeperSummary[player.Id] = summary;
            }

            if (engine.CurrentTick % ArchetypeSampleInterval != 0) continue;

            TeamId? possessing = engine.Possession.PossessionTeam;
            float homeDir = engine.Rules.GetHomeAttackDirectionX();
            float halfLength = engine.Pitch.HalfLength;
            foreach (FootballerState player in engine.Players)
            {
                if (!player.IsActiveOnPitch) continue;

                // The sweeper keeper's support-depth preference: how far off his own line he stands while his
                // team has the ball (A7.6's one goalkeeper positioning preference).
                if (player.Role == TacticalRole.Goalkeeper && possessing == player.Team)
                {
                    float attackDir = player.Team == TeamId.Home ? homeDir : -homeDir;
                    float ownGoalX = -attackDir * halfLength;
                    float depth = (player.Position.X - ownGoalX) * attackDir;
                    totals.KeeperSupportSamples++;
                    totals.KeeperSupportDepthSum += MathF.Max(0f, depth);
                    continue;
                }

                if (engine.GetController(player.Id) is not TacticalUtilityAiController controller) continue;

                if (!controller.LastSelected.Key.IsNone)
                {
                    totals.ActionSamples++;
                    totals.ActionSamplesByArchetype[(int)player.Archetype, (int)controller.LastSelected.Key.Kind]++;
                }

                // A run adoption is the generator's own event: the intent's identity (its adoption tick)
                // changes, so a held run is not counted twice.
                if (controller.Runs.Intent is RunIntent intent &&
                    (!lastAdoptedTick.TryGetValue(player.Id, out int adopted) || adopted != intent.AdoptedTick))
                {
                    lastAdoptedTick[player.Id] = intent.AdoptedTick;
                    totals.RunAdoptions++;
                    totals.RunAdoptionsByArchetype[(int)player.Archetype, (int)intent.Kind]++;
                }
            }
        }

        var analytics = engine.Analytics;
        totals.Ticks += engine.CurrentTick;
        totals.PassesAttempted += analytics.HomePassesAttempted + analytics.AwayPassesAttempted;
        totals.PassesCompleted += analytics.HomePassesCompleted + analytics.AwayPassesCompleted;
        totals.Shots += analytics.HomeShots + analytics.AwayShots;
        totals.Crosses += seedCrosses;
        totals.Lofted += seedLofted;
        totals.Driven += seedDriven;
        totals.TeamCalls += engine.Communication.Calls.PublishedCount;
        ScanTelemetry scan = engine.ScanStats;
        totals.ScanStarts += scan.ScanStarts;
        totals.ScanTicks += scan.ScanTicks;
        totals.ObserverTicks += scan.ObserverTicks;

        bool completed = engine.Rules.Phase == MatchPhase.FullTime;
        if (completed) totals.Matches++;

        line = $"{engine.CurrentTick} ticks, score {analytics.HomeGoals}-{analytics.AwayGoals}, passes " +
               $"{analytics.HomePassesAttempted}/{analytics.AwayPassesAttempted} attempted " +
               $"({analytics.HomePassesCompleted}/{analytics.AwayPassesCompleted} completed), shots " +
               $"{analytics.HomeShots}/{analytics.AwayShots}, crosses {seedCrosses}";
        return completed;
    }

    /// <summary>A keeper debug summary that means he committed to a sweep or a 1v1 block.</summary>
    private static bool IsSweepSummary(string summary) =>
        summary.StartsWith("GK:Rush1v1Sweep", StringComparison.Ordinal) ||
        summary.StartsWith("GK:Block1v1", StringComparison.Ordinal);

    /// <summary>The 11v11 default squad's archetype assignment, as the A7.6 probe prints it.</summary>
    private static string DescribeArchetypeSquad(bool archetypes)
    {
        var parts = new List<string>();
        for (int shirt = 1; shirt <= 11; shirt++)
        {
            var (role, _, _) = TeamTacticalCoordinator.GetFormationRoleAndSlot(shirt, 11);
            PlayerArchetype archetype = archetypes
                ? PlayerArchetypeProfile.ForShirt(role, shirt, 11)
                : PlayerArchetype.None;
            if (archetype == PlayerArchetype.None) continue;
            parts.Add($"{shirt}:{archetype}");
        }

        return parts.Count == 0 ? "none (uniform role squad)" : $"{parts.Count} fielded -- {string.Join(", ", parts)}";
    }

    private static int CountArchetypes(ArchetypeEvidenceTotals totals)
    {
        int count = 0;
        for (int archetype = 1; archetype < ArchetypeCount; archetype++)
            if (totals.Census[archetype] > 0) count++;
        return count;
    }

    private static long CountPreferredRunAdoptions(ArchetypeEvidenceTotals totals)
    {
        long count = 0;
        for (int archetype = 1; archetype < ArchetypeCount; archetype++)
        for (int kind = 0; kind < RunKindCount; kind++)
        {
            if (totals.RunAdoptionsByArchetype[archetype, kind] <= 0) continue;
            if (PlayerArchetypeProfile.RunPreference((RunKind)kind, (PlayerArchetype)archetype) > 0f)
                count += totals.RunAdoptionsByArchetype[archetype, kind];
        }

        return count;
    }

    private static void WriteArchetypeRunAdoptionTable(ArchetypeEvidenceTotals totals)
    {
        for (int archetype = 1; archetype < ArchetypeCount; archetype++)
        {
            var parts = new List<string>();
            for (int kind = 0; kind < RunKindCount; kind++)
            {
                long count = totals.RunAdoptionsByArchetype[archetype, kind];
                if (count > 0) parts.Add($"{(RunKind)kind} {count}");
            }

            if (parts.Count > 0)
                Console.WriteLine($"  {((PlayerArchetype)archetype),-16}: {string.Join(", ", parts)}");
        }
    }

    private static void WriteArchetypeActionTable(ArchetypeEvidenceTotals totals)
    {
        for (int archetype = 1; archetype < ArchetypeCount; archetype++)
        {
            long total = 0;
            for (int kind = 0; kind < CandidateKindCount; kind++) total += totals.ActionSamplesByArchetype[archetype, kind];
            if (total <= 0) continue;

            var parts = new List<string>();
            for (int kind = 0; kind < CandidateKindCount; kind++)
            {
                long count = totals.ActionSamplesByArchetype[archetype, kind];
                if (count <= 0) continue;
                parts.Add($"{(CandidateKind)kind} {count} ({100.0 * count / total:F0} %)");
            }

            Console.WriteLine($"  {((PlayerArchetype)archetype),-16}: {string.Join(", ", parts)}");
        }
    }

    private static string DescribeArchetypeCounts(long[] counts)
    {
        var parts = new List<string>();
        for (int archetype = 1; archetype < ArchetypeCount; archetype++)
        {
            if (counts[archetype] <= 0) continue;
            parts.Add($"{((PlayerArchetype)archetype)} {counts[archetype]}");
        }

        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    /// <summary>
    /// A8.1 evidence: <b>bounded combinations</b>, measured as a same-seed A/B between the default build and
    /// the build with <see cref="AiRuntimeConfig.EnableCombinations"/> off.
    ///
    /// The same seed is simulated twice: once with one-two and third-player contracts enabled, once with the
    /// mechanism off. The off run is the version-46 build exactly, so the difference the columns show is the
    /// contracts and nothing else.
    ///
    /// What the columns are, and the consumer each one proves is live:
    /// <list type="bullet">
    /// <item><b>contracts published</b> - proposals the carrier actually committed to (a pass won the
    /// decision while a returnable partner or an advertised run made it a combination);</item>
    /// <item><b>continuations executed</b> - the first receiver played the continuation ball while the
    /// contract was live, attributed from the executed kick contact;</item>
    /// <item><b>endings by reason</b> - why contracts died: expired, possession ended, replaced, or abandoned
    /// by a participant. This is the evidence that the lifecycle is real rather than a counter that only
    /// grows;</item>
    /// <item><b>passes, shots, ticks</b> - the aggregate match the contracts ran in, so the two worlds can be
    /// compared rather than only their contract tables.</item>
    /// </list>
    ///
    /// The verdict does not require the aggregate match numbers to be "better" (A9 owns tuning); it requires
    /// the feature to be <b>live and bounded</b>: both builds complete every seed, the build with combinations
    /// on creates and actually completes continuations, and the build with them off creates none — which is
    /// also the neutrality proof for the switch.
    /// </summary>
    private static bool RunCombinationEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 3;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 600f;

        Console.WriteLine($"=== A8.1 combination evidence: same-seed A/B, {seedCount} seeds x {halfSeconds * 2f:F0} s" +
                          " -- one-two/third-player contracts on vs off ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine("Contract model     : initiator's pass commits a return region, meeting tick and confidence;");
        Console.WriteLine("                     participants hear it after the communication delay; a one-two's initiator");
        Console.WriteLine("                     runs the frozen region and the continuation pass is timed to it; a third-player");
        Console.WriteLine("                     contract values the layoff to the runner's advertised run. No candidate, reach,");
        Console.WriteLine("                     sight or contact rule is added - only bounded preferences and the contract itself.");
        Console.WriteLine($"Combinations ON    : {new AiRuntimeConfig { EnableCombinations = true }.Describe()}");
        Console.WriteLine($"Combinations OFF   : {new AiRuntimeConfig { EnableCombinations = false }.Describe()}");
        Console.WriteLine();

        var on = new CombinationEvidenceTotals();
        var off = new CombinationEvidenceTotals();
        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            bool completedOn = RunCombinationMatch(seed, halfSeconds, enabled: true, on, out string onLine);
            bool completedOff = RunCombinationMatch(seed, halfSeconds, enabled: false, off, out string offLine);
            Console.WriteLine($"Seed {seed}:");
            Console.WriteLine($"  ON  : {(completedOn ? "FT       " : "INCOMPLETE")} | {onLine}");
            Console.WriteLine($"  OFF : {(completedOff ? "FT       " : "INCOMPLETE")} | {offLine}");
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ===");
        if (on.Matches == 0 || off.Matches == 0)
        {
            Console.WriteLine("No completed match to measure.");
            return false;
        }

        Console.WriteLine($"{"metric",-28}{"ON",12}{"OFF",12}");
        Console.WriteLine($"{"completed matches",-28}{on.Matches,12}{off.Matches,12}");
        Console.WriteLine($"{"live ticks",-28}{on.Ticks,12}{off.Ticks,12}");
        Console.WriteLine($"{"passes attempted",-28}{on.PassesAttempted,12}{off.PassesAttempted,12}");
        Console.WriteLine($"{"passes completed",-28}{on.PassesCompleted,12}{off.PassesCompleted,12}");
        Console.WriteLine($"{"shots",-28}{on.Shots,12}{off.Shots,12}");
        Console.WriteLine($"{"contracts published",-28}{on.Published,12}{off.Published,12}");
        Console.WriteLine($"{"continuations executed",-28}{on.Continued,12}{off.Continued,12}");
        Console.WriteLine($"{"duplicate proposals suppressed",-28}{on.Suppressed,12}{off.Suppressed,12}");
        Console.WriteLine($"{"live at full time",-28}{on.LiveAtEnd,12}{off.LiveAtEnd,12}");

        Console.WriteLine();
        Console.WriteLine("Published by kind:");
        for (int kind = 1; kind < CombinationKindCount; kind++)
            Console.WriteLine($"  {((CombinationKind)kind),-22}{on.PublishedByKind[kind],12}{off.PublishedByKind[kind],12}");

        Console.WriteLine("Continuations by kind:");
        for (int kind = 1; kind < CombinationKindCount; kind++)
            Console.WriteLine($"  {((CombinationKind)kind),-22}{on.ContinuedByKind[kind],12}{off.ContinuedByKind[kind],12}");

        Console.WriteLine("Endings by reason (ON):");
        for (int reason = 1; reason < CombinationEndReasonCount; reason++)
        {
            long count = on.EndedByReason[reason];
            if (count > 0) Console.WriteLine($"  {((CombinationEndReason)reason),-22}{count,12}");
        }

        bool completeBoth = on.Matches == seedCount && off.Matches == seedCount;
        bool contractsLive = on.Published > 0 && on.Continued > 0;
        bool switchNeutral = off.Published == 0 && off.Continued == 0;
        bool ok = completeBoth && contractsLive && switchNeutral;

        Console.WriteLine();
        Console.WriteLine(ok
            ? "RESULT: PASS -- the build with combinations on creates one-two/third-player contracts and executes" +
              " continuations while the build with them off creates none; both finished every seed"
            : "RESULT: FAIL -- incomplete matches, no live contract/continuation, or the switch did not neutralize");
        return ok;
    }

    /// <summary>Runs one A8.1 probe match and folds it into <paramref name="totals"/>.</summary>
    private static bool RunCombinationMatch(
        ulong seed,
        float halfSeconds,
        bool enabled,
        CombinationEvidenceTotals totals,
        out string line,
        bool search = true)
    {
        var ai = new AiRuntimeConfig { EnableCombinations = enabled, EnableShallowSearch = search };
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = seed,
            PlayersPerTeam = 11,
            HalfDurationSeconds = halfSeconds,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack,
            Ai = ai
        });
        int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;

        while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
            engine.StepTick();

        CombinationCoordinator contracts = engine.Communication.Combinations;
        var analytics = engine.Analytics;
        totals.Ticks += engine.CurrentTick;
        totals.PassesAttempted += analytics.HomePassesAttempted + analytics.AwayPassesAttempted;
        totals.PassesCompleted += analytics.HomePassesCompleted + analytics.AwayPassesCompleted;
        totals.Shots += analytics.HomeShots + analytics.AwayShots;
        totals.Published += contracts.PublishedCount;
        totals.Continued += contracts.ContinuedCount;
        totals.Suppressed += contracts.SuppressedCount;
        totals.Evicted += contracts.EvictedCount;
        for (int kind = 1; kind < CombinationKindCount; kind++)
        {
            totals.PublishedByKind[kind] += contracts.CountOfPublished((CombinationKind)kind);
            totals.ContinuedByKind[kind] += contracts.CountOfContinued((CombinationKind)kind);
        }

        for (int reason = 1; reason < CombinationEndReasonCount; reason++)
            totals.EndedByReason[reason] += contracts.CountOfEnd((CombinationEndReason)reason);

        int tick = engine.CurrentTick;
        totals.LiveAtEnd += contracts.LiveCount(TeamId.Home, tick) + contracts.LiveCount(TeamId.Away, tick);

        bool completed = engine.Rules.Phase == MatchPhase.FullTime;
        if (completed) totals.Matches++;

        line = $"{engine.CurrentTick} ticks, score {analytics.HomeGoals}-{analytics.AwayGoals}, passes " +
               $"{analytics.HomePassesAttempted}/{analytics.AwayPassesAttempted} attempted, shots " +
               $"{analytics.HomeShots}/{analytics.AwayShots}, contracts {contracts.PublishedCount} published " +
               $"/ {contracts.ContinuedCount} continued";
        return completed;
    }

    /// <summary>
    /// A8.2 evidence: <b>the shallow continuation search</b>, measured as a same-seed A/B inside the
    /// combination build (combinations on in both runs), between the default build and the build with
    /// <see cref="AiRuntimeConfig.EnableShallowSearch"/> off.
    ///
    /// The off run is the version-47 build exactly, so the difference the columns show is the search and
    /// nothing else: both builds form one-two and third-player contracts from A8.1's heuristic, and the on
    /// build additionally examines the best three first actions with at most three continuations each before
    /// choosing the promise.
    ///
    /// What the columns are, and the consumer each one proves is live:
    /// <list type="bullet">
    /// <item><b>contracts published</b> - promises the carrier actually committed to;</item>
    /// <item><b>continuations executed</b> - the first receiver played the continuation ball while the
    /// contract was live, attributed from the executed kick contact. This is the exit gate's "useful
    /// continuations", and the A/B's claim is that the search increases them;</item>
    /// <item><b>endings by reason</b> - why contracts died, so the search's promises are shown to be live
    /// promises that end, not a counter that only grows;</item>
    /// <item><b>passes, shots, ticks</b> - the aggregate match the contracts ran in.</item>
    /// </list>
    ///
    /// The verdict does not require the aggregate match numbers to be "better" (A9 owns tuning); it requires
    /// both builds to complete every seed, the search build to create and actually execute continuations, and
    /// the search build to execute <b>more</b> of them than the build with it off.
    /// </summary>
    private static bool RunShallowSearchEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 3;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 600f;

        Console.WriteLine($"=== A8.2 shallow continuation search: same-seed A/B, {seedCount} seeds x " +
                          $"{halfSeconds * 2f:F0} s -- search on vs search off (combinations on in both) ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine("Search model       : the carrier examines the best three eligible pass receivers and, from");
        Console.WriteLine("                     its own observation, at most three continuations each -- two one-two");
        Console.WriteLine("                     return regions (deep and short) and the best advertised layoff -- to depth");
        Console.WriteLine("                     two. Defender sighting uncertainty widens the second ball's lane; there is");
        Console.WriteLine("                     no truth-state rollout. The heuristic still covers receivers outside the");
        Console.WriteLine("                     bounded search, so the switch adds a choice rather than replacing play.");
        Console.WriteLine($"Search ON          : {new AiRuntimeConfig { EnableCombinations = true, EnableShallowSearch = true }.Describe()}");
        Console.WriteLine($"Search OFF         : {new AiRuntimeConfig { EnableCombinations = true, EnableShallowSearch = false }.Describe()}");
        Console.WriteLine();

        var on = new CombinationEvidenceTotals();
        var off = new CombinationEvidenceTotals();
        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            bool completedOn = RunCombinationMatch(seed, halfSeconds, enabled: true, on, out string onLine,
                search: true);
            bool completedOff = RunCombinationMatch(seed, halfSeconds, enabled: true, off, out string offLine,
                search: false);
            Console.WriteLine($"Seed {seed}:");
            Console.WriteLine($"  ON  : {(completedOn ? "FT       " : "INCOMPLETE")} | {onLine}");
            Console.WriteLine($"  OFF : {(completedOff ? "FT       " : "INCOMPLETE")} | {offLine}");
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ===");
        if (on.Matches == 0 || off.Matches == 0)
        {
            Console.WriteLine("No completed match to measure.");
            return false;
        }

        Console.WriteLine($"{"metric",-28}{"ON",12}{"OFF",12}{"DELTA",12}");
        Console.WriteLine($"{"completed matches",-28}{on.Matches,12}{off.Matches,12}{on.Matches - off.Matches,12}");
        Console.WriteLine($"{"live ticks",-28}{on.Ticks,12}{off.Ticks,12}{on.Ticks - off.Ticks,12}");
        Console.WriteLine($"{"passes attempted",-28}{on.PassesAttempted,12}{off.PassesAttempted,12}{on.PassesAttempted - off.PassesAttempted,12}");
        Console.WriteLine($"{"passes completed",-28}{on.PassesCompleted,12}{off.PassesCompleted,12}{on.PassesCompleted - off.PassesCompleted,12}");
        Console.WriteLine($"{"shots",-28}{on.Shots,12}{off.Shots,12}{on.Shots - off.Shots,12}");
        Console.WriteLine($"{"contracts published",-28}{on.Published,12}{off.Published,12}{on.Published - off.Published,12}");
        Console.WriteLine($"{"continuations executed",-28}{on.Continued,12}{off.Continued,12}{on.Continued - off.Continued,12}");
        Console.WriteLine($"{"duplicate proposals suppressed",-28}{on.Suppressed,12}{off.Suppressed,12}{on.Suppressed - off.Suppressed,12}");
        Console.WriteLine($"{"live at full time",-28}{on.LiveAtEnd,12}{off.LiveAtEnd,12}{on.LiveAtEnd - off.LiveAtEnd,12}");

        Console.WriteLine();
        Console.WriteLine("Published by kind:");
        for (int kind = 1; kind < CombinationKindCount; kind++)
        {
            long delta = on.PublishedByKind[kind] - off.PublishedByKind[kind];
            Console.WriteLine($"  {((CombinationKind)kind),-22}{on.PublishedByKind[kind],12}{off.PublishedByKind[kind],12}{delta,12}");
        }

        Console.WriteLine("Continuations by kind:");
        for (int kind = 1; kind < CombinationKindCount; kind++)
        {
            long delta = on.ContinuedByKind[kind] - off.ContinuedByKind[kind];
            Console.WriteLine($"  {((CombinationKind)kind),-22}{on.ContinuedByKind[kind],12}{off.ContinuedByKind[kind],12}{delta,12}");
        }

        Console.WriteLine("Endings by reason (ON / OFF):");
        for (int reason = 1; reason < CombinationEndReasonCount; reason++)
        {
            if (on.EndedByReason[reason] == 0 && off.EndedByReason[reason] == 0) continue;
            Console.WriteLine($"  {((CombinationEndReason)reason),-22}{on.EndedByReason[reason],12}{off.EndedByReason[reason],12}");
        }

        bool completeBoth = on.Matches == seedCount && off.Matches == seedCount;
        bool searchLive = on.Published > 0 && on.Continued > 0;
        bool moreContinuations = on.Continued > off.Continued;
        bool ok = completeBoth && searchLive && moreContinuations;

        Console.WriteLine();
        Console.WriteLine(ok
            ? "RESULT: PASS -- the search build creates and executes more continuations than the build with the" +
              " search off, and both finished every seed"
            : "RESULT: FAIL -- incomplete matches, no live continuation in the search build, or the search build" +
              " did not execute more continuations than the build with it off");
        return ok;
    }

    private sealed class CombinationEvidenceTotals
    {
        public int Matches;
        public long Ticks;
        public long PassesAttempted;
        public long PassesCompleted;
        public long Shots;
        public long Published;
        public long Continued;
        public long Suppressed;
        public long Evicted;
        public long LiveAtEnd;
        public readonly long[] PublishedByKind = new long[CombinationKindCount];
        public readonly long[] ContinuedByKind = new long[CombinationKindCount];
        public readonly long[] EndedByReason = new long[CombinationEndReasonCount];
    }

    private static readonly int CombinationKindCount = Enum.GetValues(typeof(CombinationKind)).Length;
    private static readonly int CombinationEndReasonCount = Enum.GetValues(typeof(CombinationEndReason)).Length;
}
