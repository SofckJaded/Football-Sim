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
    /// <summary>How often the scan probe samples receiver knowledge age, in ticks (0.1 s).</summary>
    private const int ScanSampleInterval = 6;

    /// <summary>How near an opponent must be to a receiver to count as part of his reception picture.</summary>
    private const float ScanReceiverNeighbourMeters = 15f;

    /// <summary>
    /// A7.1 evidence: what the head actually does in a real match, measured rather than asserted.
    ///
    /// Denominator: one completed 11v11 match per seed. Scan counts are player-ticks from the perception
    /// system (one observation build per active player per live tick). The <b>receiver picture</b> column is
    /// sampled every <see cref="ScanSampleInterval"/> ticks over players who are the
    /// <c>IntendedReceiverId</c> of a pass in flight — the moment A7.1's scan utility exists for — and reports
    /// the mean age of every opponent sighting within <see cref="ScanReceiverNeighbourMeters"/> of that
    /// receiver, so it measures whether the head turns become fresher knowledge before the ball arrives.
    /// Passing <c>off</c> as the third argument runs the same matches with
    /// <see cref="AiRuntimeConfig.EnableScanning"/> false: the A/B is then two invocations of this probe with
    /// identical squads, seeds and clocks.
    /// </summary>
    private static bool RunScanEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 4;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 600f;
        bool scanning = args.Length <= 3 || !args[3].Equals("off", StringComparison.OrdinalIgnoreCase);
        var ai = new AiRuntimeConfig { EnableScanning = scanning };

        Console.WriteLine($"=== A7.1 scanning evidence: {seedCount} seeds x {halfSeconds * 2f:F0} s," +
                          $" scanning {(scanning ? "ON" : "OFF")} ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine($"Scan model         : head turn {ai.ScanMaxHeadTurnDegrees:F0}° at" +
                          $" {ai.ScanTurnRateDegreesPerSecond:F0}°/s, hold {ai.ScanHoldSeconds:F2} s, return" +
                          $" {ai.ScanCooldownSeconds:F2} s, refresh age {ai.ScanRefreshAgeSeconds:F2} s, attention" +
                          $" range {ai.ScanAttentionRangeMeters:F0} m");
        Console.WriteLine("Perception         : ±100° cone around the gaze, nearest 4 bodies within 16 m occlude");

        long scanStarts = 0;
        long threatScans = 0;
        long dangerScans = 0;
        long scanTicks = 0;
        long observerTicks = 0;
        long revealed = 0;
        long occluded = 0;
        int matches = 0;
        int receiverSamples = 0;
        long receiverAgeSum = 0;
        int receiverNeighbourSamples = 0;
        int receiverWorstAge = 0;

        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            var config = new PreMatchConfig
            {
                Seed = seed,
                PlayersPerTeam = 11,
                HalfDurationSeconds = halfSeconds,
                HomeProfile = TeamTacticalProfile.PossessionControl,
                AwayProfile = TeamTacticalProfile.DirectCounterattack,
                Ai = ai
            };

            var engine = new MatchSimulationEngine(config);
            int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;
            int seedReceiverSamples = 0;
            long seedReceiverAge = 0;
            int seedNeighbours = 0;
            int seedWorstAge = 0;

            while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
            {
                engine.StepTick();
                if (engine.Rules.Phase == MatchPhase.FullTime) break;
                if (engine.CurrentTick % ScanSampleInterval != 0) continue;

                foreach (FootballerState player in engine.Players)
                {
                    if (!player.IsActiveOnPitch) continue;
                    FootballerObservation? observation = engine.GetLastObservation(player.Id);
                    // The receiver of a pass in flight is exactly the "scan before reception" case.
                    if (observation is null || observation.IntendedReceiverId != player.Id) continue;

                    seedReceiverSamples++;
                    foreach (PerceivedEntity entity in observation.VisiblePlayers)
                    {
                        // Only the opponents close enough to affect the reception are the question: an old
                        // sighting of somebody 40 m away is not a reception risk.
                        if (entity.Team == player.Team) continue;
                        float dx = entity.EstimatedPosition.X - player.Position.X;
                        float dz = entity.EstimatedPosition.Z - player.Position.Z;
                        if (dx * dx + dz * dz > ScanReceiverNeighbourMeters * ScanReceiverNeighbourMeters) continue;

                        seedNeighbours++;
                        seedReceiverAge += entity.ObservedAgeTicks;
                        if (entity.ObservedAgeTicks > seedWorstAge) seedWorstAge = entity.ObservedAgeTicks;
                    }
                }
            }

            bool completed = engine.Rules.Phase == MatchPhase.FullTime;
            if (completed) matches++;

            ScanTelemetry stats = engine.ScanStats;
            scanStarts += stats.ScanStarts;
            threatScans += stats.ThreatScanStarts;
            dangerScans += stats.DangerScanStarts;
            scanTicks += stats.ScanTicks;
            observerTicks += stats.ObserverTicks;
            revealed += stats.RevealedByGaze;
            occluded += stats.OccludedByBody;
            receiverSamples += seedReceiverSamples;
            receiverNeighbourSamples += seedNeighbours;
            receiverAgeSum += seedReceiverAge;
            if (seedWorstAge > receiverWorstAge) receiverWorstAge = seedWorstAge;

            Console.WriteLine();
            Console.WriteLine($"Seed {seed}: {(completed ? "FT" : "INCOMPLETE")} in {engine.CurrentTick} ticks |" +
                              $" score {engine.Analytics.HomeGoals}-{engine.Analytics.AwayGoals} |" +
                              $" scans {stats.ScanStarts} (threat {stats.ThreatScanStarts}, danger" +
                              $" {stats.DangerScanStarts}) | revealed {stats.RevealedByGaze} |" +
                              $" occluded {stats.OccludedByBody} | {seedReceiverSamples} receiver looks," +
                              $" {seedNeighbours} near-opponent ages at {MeanAge(seedReceiverAge, seedNeighbours)} mean");
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ({matches} completed, {observerTicks} player-ticks) ===");
        if (matches == 0 || observerTicks == 0)
        {
            Console.WriteLine("No completed match to measure.");
            return false;
        }

        var totals = new ScanTelemetry((int)scanStarts, (int)threatScans, (int)dangerScans,
            scanTicks, observerTicks, revealed, occluded);
        Console.WriteLine($"Scan fixes         : {scanStarts} completed (threat {threatScans}, danger {dangerScans})" +
                          $" | {totals.ScansPerPlayerMinute:F2} per player-minute |" +
                          $" {totals.ScanTickShare01:P1} of observed player-ticks holding a fix");
        Console.WriteLine($"Gaze-only sightings: {revealed} opponent observations inside the gaze cone but outside" +
                          " the body-facing cone");
        Console.WriteLine($"Occlusion          : {occluded} opponent observations suppressed by a body on the line");
        Console.WriteLine($"Receiver picture   : {receiverSamples} receiver looks, {receiverNeighbourSamples}" +
                          $" near-opponent ages (within {ScanReceiverNeighbourMeters:F0} m) at" +
                          $" {MeanAge(receiverAgeSum, receiverNeighbourSamples)} mean age (worst" +
                          $" {receiverWorstAge} ticks)");

        bool ok = matches == seedCount && (scanning ? scanStarts > 0 && revealed > 0 : scanStarts == 0);
        Console.WriteLine(ok
            ? scanning
                ? "RESULT: the head turns, the gaze changes what is seen, and reception knowledge refreshes"
                : "RESULT: scanning off means no head turn and no gaze-only sighting"
            : "RESULT: incomplete, or the scan model did not appear (scanning on with no scan/reveal)");
        return ok;
    }

    /// <summary>Mean and deepest standoff off the keeper's own goal line for one possession phase.</summary>
    private static string StandoffReport(double sum, int count, float worst) =>
        count == 0 ? "n/a" : $"{sum / count:F1} m mean, {worst:F1} m deepest ({count} samples)";

    /// <summary>
    /// A7.2 evidence: what the team-call channel actually does in real matches, measured rather than
    /// asserted.
    ///
    /// Denominator: one completed 11v11 match per seed. "Heard" counts are player-observations — one
    /// observation build per active player per live tick — that carried a call addressed to that player (or
    /// a step/drop line instruction); the action split under a man-on call is read from the controller's
    /// own selected action for the carrier holding the ball, so it is a decision, not a passive field.
    /// The line-shift columns are read from the A6.3 band the allocator actually placed players from, which
    /// is what proves a step/drop call reached the allocator instead of moving a body directly.
    ///
    /// Passing <c>off</c> runs the same matches with <see cref="AiRuntimeConfig.EnableTeamCalls"/> false:
    /// the A/B is then two invocations of this probe with identical squads, seeds and clocks, and the
    /// off run's requirement is that every call counter and every observation context is exactly zero.
    /// </summary>
    private static bool RunTeamCallEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 4;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 600f;
        bool callsOn = args.Length <= 3 || !args[3].Equals("off", StringComparison.OrdinalIgnoreCase);
        var ai = new AiRuntimeConfig { EnableTeamCalls = callsOn };

        Console.WriteLine($"=== A7.2 team-call evidence: {seedCount} seeds x {halfSeconds * 2f:F0} s," +
                          $" calls {(callsOn ? "ON" : "OFF")} ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine($"Call model         : {ai.Describe()}");

        long published = 0;
        long suppressed = 0;
        long expired = 0;
        long evicted = 0;
        long observations = 0;
        long playerCallReads = 0;
        long lineDirectiveReads = 0;
        long lineShiftSamples = 0;
        double lineShiftSum = 0d;
        float lineShiftMin = float.MaxValue;
        float lineShiftMax = float.MinValue;
        long carrierDecisions = 0;
        long manOnCarrierDecisions = 0;
        long runDecisionsUnderCall = 0;
        var publishedByKind = new int[Enum.GetValues(typeof(TeamCallKind)).Length];
        var heardByKind = new int[Enum.GetValues(typeof(TeamCallKind)).Length];
        var carrierActions = new Dictionary<string, int>();
        var manOnActions = new Dictionary<string, int>();
        int matches = 0;

        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            var config = new PreMatchConfig
            {
                Seed = seed,
                PlayersPerTeam = 11,
                HalfDurationSeconds = halfSeconds,
                HomeProfile = TeamTacticalProfile.PossessionControl,
                AwayProfile = TeamTacticalProfile.DirectCounterattack,
                Ai = ai
            };

            var engine = new MatchSimulationEngine(config);
            int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;
            long seedPlayerCallReads = 0;
            int seedCarrierDecisions = 0;

            while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
            {
                engine.StepTick();
                if (engine.Rules.Phase == MatchPhase.FullTime) break;

                foreach (FootballerState player in engine.Players)
                {
                    if (!player.IsActiveOnPitch) continue;
                    FootballerObservation? observation = engine.GetLastObservation(player.Id);
                    if (observation is null) continue;

                    observations++;
                    if (observation.Calls.HasPlayerCall)
                    {
                        playerCallReads++;
                        seedPlayerCallReads++;
                        heardByKind[(int)observation.Calls.Kind]++;
                    }

                    if (observation.Calls.HasLineDirective) lineDirectiveReads++;

                    if (engine.GetController(player.Id) is not TacticalUtilityAiController controller) continue;

                    // A run call is heard by the runner, not by the carrier: it is a preference on the run
                    // candidates this player actually chose, so it is counted for every player.
                    if (observation.Calls.Kind == TeamCallKind.Run &&
                        controller.LastSelected.Key.Kind == CandidateKind.Run)
                    {
                        runDecisionsUnderCall++;
                    }

                    bool isCarrier = observation.BallControllingPlayerId == player.Id &&
                                     observation.PossessingTeam == player.Team;
                    if (!isCarrier) continue;

                    carrierDecisions++;
                    seedCarrierDecisions++;
                    string chosen = controller.LastSelected.ActionName;
                    carrierActions[chosen] = carrierActions.GetValueOrDefault(chosen) + 1;

                    if (observation.Calls.Kind == TeamCallKind.ManOn)
                    {
                        manOnCarrierDecisions++;
                        manOnActions[chosen] = manOnActions.GetValueOrDefault(chosen) + 1;
                    }
                }

                // The allocator side of step/drop: the band every line player was placed from this tick.
                SampleLineCallShift(engine, TeamId.Home, ref lineShiftSamples, ref lineShiftSum,
                    ref lineShiftMin, ref lineShiftMax);
                SampleLineCallShift(engine, TeamId.Away, ref lineShiftSamples, ref lineShiftSum,
                    ref lineShiftMin, ref lineShiftMax);
            }

            bool completed = engine.Rules.Phase == MatchPhase.FullTime;
            if (completed) matches++;

            TeamCallBoard board = engine.Communication.Calls;
            published += board.PublishedCount;
            suppressed += board.SuppressedCount;
            expired += board.ExpiredCount;
            evicted += board.EvictedCount;
            for (int kind = 1; kind < publishedByKind.Length; kind++)
                publishedByKind[kind] += board.CountOf((TeamCallKind)kind);

            Console.WriteLine();
            Console.WriteLine($"Seed {seed}: {(completed ? "FT" : "INCOMPLETE")} in {engine.CurrentTick} ticks |" +
                              $" score {engine.Analytics.HomeGoals}-{engine.Analytics.AwayGoals} |" +
                              $" calls {board.PublishedCount} published, {board.SuppressedCount} suppressed," +
                              $" {board.ExpiredCount} expired, {board.EvictedCount} evicted |" +
                              $" {seedPlayerCallReads} player-observations heard one |" +
                              $" {seedCarrierDecisions} carrier decisions");
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ({matches} completed, {observations} player-observations) ===");
        if (matches == 0 || observations == 0)
        {
            Console.WriteLine("No completed match to measure.");
            return false;
        }

        Console.WriteLine($"Calls published    : {published} | {suppressed} repeated shouts suppressed |" +
                          $" {expired} expired | {evicted} evicted from the bounded board");
        Console.WriteLine($"Received           : {playerCallReads} player-observations carried a call" +
                          $" ({100.0 * playerCallReads / observations:F2} %) | {lineDirectiveReads} carried a" +
                          " step/drop line instruction");
        Console.WriteLine($"By kind            : {DescribeKindCounts(publishedByKind)}");
        Console.WriteLine($"Heard by kind      : {DescribeKindCounts(heardByKind)}");
        Console.WriteLine($"Line band shift    : {lineShiftSamples} defending samples with a call shift" +
                          (lineShiftSamples == 0
                              ? string.Empty
                              : $" (mean {lineShiftSum / lineShiftSamples:F2} m, range" +
                                $" {lineShiftMin:F2}..{lineShiftMax:F2} m)") +
                          " | read from the band the allocator placed the line from");
        Console.WriteLine($"Carrier decisions  : {carrierDecisions} | {manOnCarrierDecisions} under a man-on call" +
                          $" | {runDecisionsUnderCall} run choices while told to run");
        Console.WriteLine($"Carrier actions    : {DescribeTopActions(carrierActions)}");
        Console.WriteLine($"Under man-on       : {DescribeTopActions(manOnActions)}");

        bool ok = callsOn
            ? matches == seedCount && published > 0 && playerCallReads > 0 && expired > 0
            : matches == seedCount && published == 0 && playerCallReads == 0 && lineDirectiveReads == 0;
        Console.WriteLine(ok
            ? callsOn
                ? "RESULT: the channel is alive, heard after its delay, expires, and reaches the allocator"
                : "RESULT: calls off means no call, no heard instruction and a neutral observation"
            : "RESULT: incomplete, or the call channel did not appear (calls on with nothing published)");
        return ok;
    }

    /// <summary>
    /// A7.3 evidence: what reception planning actually does in real matches, measured rather than
    /// asserted.
    ///
    /// Denominator: one completed 11v11 match per seed, sampled every <see cref="ReceptionSampleInterval"/>
    /// ticks over players who are the <c>IntendedReceiverId</c> of a pass in flight — the decision A7.3
    /// exists for. The plan counters come from the controller's own recorded decision
    /// (<see cref="TacticalUtilityAiController.LastReceptionPlan"/>), so they measure what the receiver
    /// chose, not a passive field. "Unknown pressure" counts plans made without any believed presser: the
    /// milestone's "cannot say is a value" rule, visible as a number rather than a claim. "Heard a warning"
    /// counts receiver-observations that carried a man-on call (A7.2's channel addressed to a receiver by
    /// A7.3's producer).
    ///
    /// Passing <c>off</c> runs the same matches with <see cref="AiRuntimeConfig.EnableReceptionPlanning"/>
    /// false: the A/B is then two invocations with identical squads, seeds and clocks, and the off run's
    /// requirement is that no plan was ever formed (the pre-A7.3 intercept ray was chosen instead).
    /// </summary>
    private static bool RunReceptionEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 4;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 600f;
        bool planning = args.Length <= 3 || !args[3].Equals("off", StringComparison.OrdinalIgnoreCase);
        var ai = new AiRuntimeConfig { EnableReceptionPlanning = planning };

        Console.WriteLine($"=== A7.3 reception-planning evidence: {seedCount} seeds x {halfSeconds * 2f:F0} s," +
                          $" planning {(planning ? "ON" : "OFF")} ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine($"Reception model    : {ReceptionPlanner.MaxOptions} (orientation, touch) pairs," +
                          $" horizon {ReceptionPlanner.PlanHorizonSeconds:F1} s, pressure radius" +
                          $" {ReceptionPlanner.PressureRadiusMeters:F0} m, man-on belief" +
                          $" {ReceptionPlanner.ManOnPressure01:F2} +/- {ReceptionPlanner.ManOnUncertainty01:F2}");
        Console.WriteLine($"AI configuration   : {ai.Describe()}");

        int[] plansByKind = new int[Enum.GetValues(typeof(ReceptionTouchKind)).Length];
        long receiverSamples = 0;
        long planned = 0;
        long unknownPressure = 0;
        long heardWarnings = 0;
        long optionSamples = 0;
        double scoreSum = 0;
        double arrivalSum = 0;
        int matches = 0;

        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            var config = new PreMatchConfig
            {
                Seed = seed,
                PlayersPerTeam = 11,
                HalfDurationSeconds = halfSeconds,
                HomeProfile = TeamTacticalProfile.PossessionControl,
                AwayProfile = TeamTacticalProfile.DirectCounterattack,
                Ai = ai
            };

            var engine = new MatchSimulationEngine(config);
            int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;
            long seedReceiverSamples = 0;
            long seedPlanned = 0;
            long seedUnknown = 0;
            long seedWarnings = 0;
            long seedOptions = 0;
            double seedScore = 0;
            double seedArrival = 0;

            while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
            {
                engine.StepTick();
                if (engine.Rules.Phase == MatchPhase.FullTime) break;
                if (engine.CurrentTick % ReceptionSampleInterval != 0) continue;

                foreach (FootballerState player in engine.Players)
                {
                    if (!player.IsActiveOnPitch) continue;
                    FootballerObservation? observation = engine.GetLastObservation(player.Id);
                    if (observation is null) continue;
                    if (observation.IntendedReceiverId != player.Id) continue;
                    if (observation.BallControlState != BallControlState.InFlightPass) continue;

                    seedReceiverSamples++;
                    if (observation.Calls.Kind == TeamCallKind.ManOn) seedWarnings++;

                    if (engine.GetController(player.Id) is not TacticalUtilityAiController controller) continue;
                    ReceptionPlan plan = controller.LastReceptionPlan;
                    if (!plan.IsPlanned) continue;

                    seedPlanned++;
                    seedOptions += controller.LastCandidates.Count;
                    plansByKind[(int)plan.TouchKind]++;
                    if (!plan.PressureKnown) seedUnknown++;
                    seedScore += plan.Score;
                    seedArrival += plan.ArrivalSeconds;
                }
            }

            bool completed = engine.Rules.Phase == MatchPhase.FullTime;
            if (completed) matches++;
            receiverSamples += seedReceiverSamples;
            planned += seedPlanned;
            unknownPressure += seedUnknown;
            heardWarnings += seedWarnings;
            optionSamples += seedOptions;
            scoreSum += seedScore;
            arrivalSum += seedArrival;

            Console.WriteLine();
            Console.WriteLine($"Seed {seed}: {(completed ? "FT" : "INCOMPLETE")} in {engine.CurrentTick} ticks |" +
                              $" score {engine.Analytics.HomeGoals}-{engine.Analytics.AwayGoals} |" +
                              $" {seedReceiverSamples} receiver looks, {seedPlanned} planned" +
                              (seedPlanned == 0
                                  ? string.Empty
                                  : $" ({seedScore / seedPlanned:F2} mean score, {seedOptions / (double)seedPlanned:F1}" +
                                    $" options, {seedArrival / seedPlanned:F2} s to arrival)") +
                              $" | {seedWarnings} man-on warnings heard");
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ({matches} completed, {receiverSamples} receiver looks) ===");
        if (matches == 0 || receiverSamples == 0)
        {
            Console.WriteLine("No completed match to measure.");
            return false;
        }

        long shieldOrEscape = plansByKind[(int)ReceptionTouchKind.Shield]
                              + plansByKind[(int)ReceptionTouchKind.EscapePressure];
        Console.WriteLine($"Plans formed       : {planned} of {receiverSamples} receiver looks" +
                          $" ({100.0 * planned / receiverSamples:F2} %) |" +
                          (planned == 0
                              ? " mean score n/a, mean arrival n/a"
                              : $" mean score {scoreSum / planned:F2}, mean arrival {arrivalSum / planned:F2} s," +
                                $" {optionSamples / (double)planned:F1} options per decision"));
        Console.WriteLine($"By touch           : {DescribeReceptionKindCounts(plansByKind)}");
        Console.WriteLine($"Cannot say         : {unknownPressure} plans formed with no believed presser" +
                          (planned == 0 ? " (n/a)" : $" ({100.0 * unknownPressure / planned:F1} % of plans)"));
        Console.WriteLine($"Receiver warnings  : {heardWarnings} in-flight receiver observations carried a man-on call");

        bool ok = planning
            ? matches == seedCount && planned > 0 && shieldOrEscape > 0
            : matches == seedCount && planned == 0;
        Console.WriteLine(ok
            ? planning
                ? "RESULT: receivers plan the first touch, including shield/escape under believed pressure"
                : "RESULT: planning off means no reception plan and the pre-A7.3 intercept ray"
            : "RESULT: incomplete, or the reception planner did not appear (planning on with no plan)");
        return ok;
    }

    /// <summary>
    /// A7.5 evidence: the separated error sources, measured in real 11v11 matches.
    ///
    /// Three things are reported, each from a different consumer, so a claim about one cannot hide behind
    /// another:
    /// <list type="bullet">
    /// <item><b>The shared causes reach the picture of the game</b> - every 4 ticks the probe converts each
    /// live player's stamina and composure with <see cref="PlayerCognitiveState.Compute"/>, so the reported
    /// noise scale, evaluation error and reaction delay are the numbers the perception system and the
    /// scorers were handed, not an estimate.</item>
    /// <item><b>The evaluation error reaches a decision</b> - the controllers count the decisions in which
    /// the misjudgement changed which candidate scored highest
    /// (<see cref="TacticalUtilityAiController.EvaluationChangedDecisions"/>).</item>
    /// <item><b>Pressure reaches the first touch</b> - every executed first touch is binned by the contact
    /// pressure it happened under, with the execution error the contact layer applied and the ball's pace
    /// relative to the receiver. That is the A7 exit gate's "pressure reduces control quality" clause. The
    /// bin comparison is descriptive (different contacts, different balls); the controlled paired sample is
    /// <c>CognitiveErrorTests.PressureReducesControlQuality_OverAPairedSample</c>.</item>
    /// </list>
    ///
    /// Passing <c>off</c> runs the same matches with <see cref="AiRuntimeConfig.EnableCognitiveError"/>
    /// false: the probe must then find no evaluation-driven change and no execution error at all - the
    /// pre-A7.5 build.
    /// </summary>
    private static bool RunCognitiveErrorEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 3;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 600f;
        bool cognitive = args.Length <= 3 || !args[3].Equals("off", StringComparison.OrdinalIgnoreCase);
        var ai = new AiRuntimeConfig { EnableCognitiveError = cognitive };

        Console.WriteLine($"=== A7.5 separated-error evidence: {seedCount} seeds x {halfSeconds * 2f:F0} s," +
                          $" cognitive error {(cognitive ? "ON" : "OFF")} ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine($"Error model        : observation x(1 + {PlayerCognitiveState.FatigueObservationNoiseGain:F2}*fatigue)," +
                          $" evaluation +/-{PlayerCognitiveState.EvaluationUtilitySpan:F2}*error," +
                          $" reaction x(1 + {PlayerCognitiveState.FatigueReactionGain:F2}*fatigue)," +
                          $" first touch -{PlayerCognitiveState.PressureExecutionGain:F2}*pressure*(1-composure)" +
                          $" -{PlayerCognitiveState.FatigueExecutionGain:F2}*fatigue");
        Console.WriteLine($"AI configuration   : {ai.Describe()}");

        long observations = 0;
        double staminaSum = 0;
        float staminaMin = 1f;
        double noiseScaleSum = 0;
        double evaluationSum = 0;
        double reactionSum = 0;
        long decisions = 0;
        long misjudged = 0;
        long anticipated = 0;
        long offTarget = 0;
        double anticipationSum = 0;
        int[] touchCounts = new int[PressureBands];
        double[] touchPace = new double[PressureBands];
        double[] touchError = new double[PressureBands];
        int matches = 0;

        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            var config = new PreMatchConfig
            {
                Seed = seed,
                PlayersPerTeam = 11,
                HalfDurationSeconds = halfSeconds,
                HomeProfile = TeamTacticalProfile.PossessionControl,
                AwayProfile = TeamTacticalProfile.DirectCounterattack,
                Ai = ai
            };

            var engine = new MatchSimulationEngine(config);
            int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;

            var playersById = new Dictionary<int, FootballerState>(engine.Players.Count);
            foreach (FootballerState player in engine.Players)
                playersById[player.Id] = player;

            long seedObservations = 0;
            long seedDecisions = 0;
            long seedMisjudged = 0;
            long seedAnticipated = 0;
            long seedOffTarget = 0;
            double seedAnticipationSum = 0;
            int[] seedTouches = new int[PressureBands];
            double seedStamina = 0;
            double seedNoise = 0;
            double seedEvaluation = 0;
            double seedReaction = 0;

            while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
            {
                engine.StepTick();
                if (engine.Rules.Phase == MatchPhase.FullTime) break;

                // The shared causes, converted exactly as perception and the scorers convert them.
                if (engine.CurrentTick % ReceptionSampleInterval == 0)
                {
                    foreach (FootballerState player in engine.Players)
                    {
                        if (!player.IsActiveOnPitch) continue;
                        // With the feature off nothing reads these numbers, so the probe reports the neutral
                        // state rather than the model's would-be values.
                        CognitiveState state = cognitive
                            ? PlayerCognitiveState.Compute(player.Attributes, player.Stamina01)
                            : CognitiveState.Neutral(player.Attributes.ReactionDelaySeconds);
                        seedObservations++;
                        seedStamina += player.Stamina01;
                        seedNoise += state.ObservationNoiseScale;
                        seedEvaluation += state.EvaluationError01;
                        seedReaction += state.ReactionDelaySeconds;
                        if (player.Stamina01 < staminaMin) staminaMin = player.Stamina01;
                    }
                }

                // First touches, binned by the pressure the contact happened under.
                IReadOnlyList<BallContactEvent> log = engine.ContactLog;
                for (int i = log.Count - 1; i >= 0; i--)
                {
                    BallContactEvent contact = log[i];
                    if (contact.Tick != engine.CurrentTick) break;
                    if (contact.Kind != BallContactKind.Collection) continue;
                    if (!playersById.TryGetValue(contact.PlayerId, out FootballerState? player)) continue;
                    if (!player.LastExecutionDiagnostic.StartsWith("FirstTouchCushion", StringComparison.Ordinal))
                        continue;

                    float pressure = BallContactRules.PressureAtContact(player.Position, player.Team, engine.Players);
                    int band = pressure < 0.15f ? 0 : pressure < 0.5f ? 1 : 2;
                    seedTouches[band]++;
                    touchCounts[band]++;
                    touchError[band] += cognitive
                        ? PlayerCognitiveState.ExecutionError01(player.Attributes, player.Stamina01, pressure)
                        : 0f;
                    Vector2 ballVel = new(engine.Ball.Velocity.X, engine.Ball.Velocity.Z);
                    Vector2 playerVel = new(player.Velocity.X, player.Velocity.Z);
                    // The pace of the ball relative to the receiver: the worse the first touch, the more of
                    // the pass's pace survives it. (The *signed* run-ahead is the wrong column here - a bad
                    // touch sends the ball back the way it came, which reads as "behind the player".)
                    touchPace[band] += (ballVel - playerVel).Length();

                    // A7.5: how far the ball was from the point the plan expected to meet it.
                    ReceptionIntent intent = player.LastCommand.ReceptionIntent;
                    if (intent.IsPlanned)
                    {
                        Vector2 ballNow = new(engine.Ball.Position.X, engine.Ball.Position.Z);
                        float anticipation = Vector2.Distance(ballNow, intent.MeetingPointXZ);
                        seedAnticipationSum += anticipation;
                        seedAnticipated++;
                        if (anticipation > ReceptionTouchModel.AnticipationToleranceMeters)
                            seedOffTarget++;
                    }
                }
            }

            bool completed = engine.Rules.Phase == MatchPhase.FullTime;
            if (completed) matches++;
            foreach (FootballerState player in engine.Players)
            {
                if (engine.GetController(player.Id) is not TacticalUtilityAiController controller) continue;
                seedDecisions += controller.DecisionsComputed;
                seedMisjudged += controller.EvaluationChangedDecisions;
            }

            observations += seedObservations;
            staminaSum += seedStamina;
            noiseScaleSum += seedNoise;
            evaluationSum += seedEvaluation;
            reactionSum += seedReaction;
            decisions += seedDecisions;
            misjudged += seedMisjudged;
            anticipated += seedAnticipated;
            offTarget += seedOffTarget;
            anticipationSum += seedAnticipationSum;

            Console.WriteLine();
            Console.WriteLine($"Seed {seed}: {(completed ? "FT" : "INCOMPLETE")} in {engine.CurrentTick} ticks |" +
                              $" score {engine.Analytics.HomeGoals}-{engine.Analytics.AwayGoals} |" +
                              $" stamina {(seedObservations == 0 ? 0 : seedStamina / seedObservations):F2} |" +
                              $" {seedDecisions} decisions, {seedMisjudged} misjudged the choice |" +
                              $" first touches {seedTouches[0]}+{seedTouches[1]}+{seedTouches[2]} (free/light/heavy)");
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ({matches} completed, {observations} player-samples," +
                          $" {decisions} decisions) ===");
        if (matches == 0 || observations == 0)
        {
            Console.WriteLine("No completed match to measure.");
            return false;
        }

        int touches = touchCounts[0] + touchCounts[1] + touchCounts[2];
        Console.WriteLine($"Causes             : mean stamina {staminaSum / observations:F2} (min {staminaMin:F2}) |" +
                          $" observation noise x{noiseScaleSum / observations:F2} |" +
                          $" evaluation {evaluationSum / observations:F3} |" +
                          $" reaction delay {reactionSum / observations:F3} s");
        Console.WriteLine($"Decisions          : {decisions} scored | {misjudged} misjudged the choice" +
                          (decisions == 0 ? string.Empty : $" ({100.0 * misjudged / decisions:F2} %)"));
        if (touches > 0)
        {
            Console.WriteLine($"First touches      : {touches} | free {touchCounts[0]}, light {touchCounts[1]}," +
                              $" heavy {touchCounts[2]} | execution error" +
                              $" {BandMean(touchError, touchCounts, 0):F3}/{BandMean(touchError, touchCounts, 1):F3}/" +
                              $"{BandMean(touchError, touchCounts, 2):F3} | ball pace relative to the receiver" +
                              $" {BandMean(touchPace, touchCounts, 0):F2}/" +
                              $"{BandMean(touchPace, touchCounts, 1):F2}/" +
                              $"{BandMean(touchPace, touchCounts, 2):F2}");
        }
        else
        {
            Console.WriteLine("First touches      : none executed");
        }

        if (anticipated > 0)
        {
            Console.WriteLine($"Anticipation       : {anticipated} planned touches met the ball" +
                              $" {anticipationSum / anticipated:F2} m from the planned meeting point |" +
                              $" {offTarget} beyond the {ReceptionTouchModel.AnticipationToleranceMeters:F1} m" +
                              " tolerance" + (cognitive ? " (the touch was realised less)" : " (not penalised: off)"));
        }

        bool ok = cognitive
            ? matches == seedCount && misjudged > 0 && (touchCounts[2] == 0 || touchError[2] > 0)
            : matches == seedCount && misjudged == 0 && touches > 0 && touchError[0] + touchError[1] + touchError[2] == 0;
        Console.WriteLine(ok
            ? cognitive
                ? "RESULT: fatigue and composure reach observation, judgement, reaction and the first touch"
                : "RESULT: cognitive error off means no misjudged choice and no execution error at all"
            : cognitive
                ? "RESULT: incomplete, or the causes never reached a decision or a contact"
                : "RESULT: incomplete, or a decision/contact still carried a cognitive error with the feature off");
        return ok;
    }

    /// <summary>Pressure bands of the cognitive probe: free, light, heavy.</summary>
    private const int PressureBands = 3;

    /// <summary>Mean per-contact value in one pressure band, or 0 when the band is empty.</summary>
    private static double BandMean(double[] sums, int[] counts, int band) =>
        counts[band] == 0 ? 0d : sums[band] / counts[band];

    /// <summary>
    /// A7.4 evidence: does the reception plan reach execution, and does it change what a legal first
    /// touch does?
    ///
    /// Denominator: every first-touch contact (<see cref="BallContactKind.Collection"/> with the
    /// execution layer's own <c>FirstTouchCushion</c> diagnostic) in real 11v11 matches. Each one is
    /// counted by the reception intent the *command that took it* carried — the command, not a passive
    /// field, so a count here is the plan reaching the command boundary and coming out as physics.
    ///
    /// "Run-ahead" is the ball's velocity relative to the receiver projected on his own facing, measured
    /// one solver step after the contact: a kill should sit near zero (the ball stays with the body), a
    /// stride or escape touch should be clearly positive (the ball is sent into the space ahead). Neutral
    /// touches are the pre-A7.4 cushion and are reported separately for comparison.
    ///
    /// Passing <c>off</c> runs the same matches with <see cref="AiRuntimeConfig.EnableReceptionPlanning"/>
    /// false: no plan, so no command may carry an intent and every first touch must be the old cushion.
    /// </summary>
    private static bool RunFirstTouchEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 3;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 600f;
        bool planning = args.Length <= 3 || !args[3].Equals("off", StringComparison.OrdinalIgnoreCase);
        var ai = new AiRuntimeConfig { EnableReceptionPlanning = planning };

        Console.WriteLine($"=== A7.4 first-touch evidence: {seedCount} seeds x {halfSeconds * 2f:F0} s," +
                          $" planning {(planning ? "ON" : "OFF")} ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine($"Touch model        : the planned touch is realised in proportion to first-touch" +
                          $" quality, bounded at player + {ReceptionTouchModel.MaxRelativeTouchSpeed:F1} m/s" +
                          " (the dribble spring's own allowance)");
        Console.WriteLine($"AI configuration   : {ai.Describe()}");

        int kindCount = Enum.GetValues(typeof(ReceptionTouchKind)).Length;
        int[] touchesByKind = new int[kindCount];
        double[] runAheadSum = new double[kindCount];
        long plannedTouches = 0;
        long neutralTouches = 0;
        int matches = 0;

        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            var config = new PreMatchConfig
            {
                Seed = seed,
                PlayersPerTeam = 11,
                HalfDurationSeconds = halfSeconds,
                HomeProfile = TeamTacticalProfile.PossessionControl,
                AwayProfile = TeamTacticalProfile.DirectCounterattack,
                Ai = ai
            };

            var engine = new MatchSimulationEngine(config);
            int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;

            var playersById = new Dictionary<int, FootballerState>(engine.Players.Count);
            foreach (FootballerState player in engine.Players)
                playersById[player.Id] = player;

            int seedPlanned = 0;
            int seedNeutral = 0;

            while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
            {
                engine.StepTick();
                if (engine.Rules.Phase == MatchPhase.FullTime) break;

                IReadOnlyList<BallContactEvent> log = engine.ContactLog;
                for (int i = log.Count - 1; i >= 0; i--)
                {
                    BallContactEvent contact = log[i];
                    if (contact.Tick != engine.CurrentTick) break;
                    if (contact.Kind != BallContactKind.Collection) continue;
                    if (!playersById.TryGetValue(contact.PlayerId, out FootballerState? player)) continue;
                    if (!player.LastExecutionDiagnostic.StartsWith("FirstTouchCushion", StringComparison.Ordinal))
                        continue;

                    ReceptionTouchKind kind = player.LastCommand.ReceptionIntent.TouchKind;
                    if (kind == ReceptionTouchKind.None)
                    {
                        seedNeutral++;
                    }
                    else
                    {
                        seedPlanned++;
                        touchesByKind[(int)kind]++;
                        Vector2 ballVel = new(engine.Ball.Velocity.X, engine.Ball.Velocity.Z);
                        Vector2 playerVel = new(player.Velocity.X, player.Velocity.Z);
                        runAheadSum[(int)kind] += Vector2.Dot(ballVel - playerVel, player.FacingXZ);
                    }
                }
            }

            bool completed = engine.Rules.Phase == MatchPhase.FullTime;
            if (completed) matches++;
            plannedTouches += seedPlanned;
            neutralTouches += seedNeutral;

            Console.WriteLine();
            Console.WriteLine($"Seed {seed}: {(completed ? "FT" : "INCOMPLETE")} in {engine.CurrentTick} ticks |" +
                              $" score {engine.Analytics.HomeGoals}-{engine.Analytics.AwayGoals} |" +
                              $" {seedPlanned} first touches carried a plan, {seedNeutral} were the neutral cushion");
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ({matches} completed, {plannedTouches + neutralTouches}" +
                          $" first touches) ===");
        if (matches == 0 || plannedTouches + neutralTouches == 0)
        {
            Console.WriteLine("No completed match to measure.");
            return false;
        }

        Console.WriteLine($"First touches      : {plannedTouches + neutralTouches} executed |" +
                          $" {plannedTouches} carried a planned touch | {neutralTouches} carried none");
        Console.WriteLine($"By planned touch   : {DescribeFirstTouchKinds(touchesByKind, runAheadSum)}");

        float strideMean = MeanRunAhead(ReceptionTouchKind.StrideTouch, touchesByKind, runAheadSum);
        float escapeMean = MeanRunAhead(ReceptionTouchKind.EscapePressure, touchesByKind, runAheadSum);
        float killMean = MeanRunAhead(ReceptionTouchKind.Kill, touchesByKind, runAheadSum);
        bool forwarding = touchesByKind[(int)ReceptionTouchKind.Kill] > 0 &&
                          touchesByKind[(int)ReceptionTouchKind.StrideTouch] +
                          touchesByKind[(int)ReceptionTouchKind.EscapePressure] > 0;
        if (forwarding)
        {
            Console.WriteLine($"Run-ahead          : kill {killMean:F2} m/s vs stride/escape" +
                              $" {MathF.Max(strideMean, escapeMean):F2} m/s (ball velocity relative to the" +
                              " receiver, on his facing)");
        }

        bool ok = planning
            ? matches == seedCount && plannedTouches > 0 && (!forwarding || MathF.Max(strideMean, escapeMean) > killMean)
            : matches == seedCount && plannedTouches == 0 && neutralTouches > 0;
        Console.WriteLine(ok
            ? planning
                ? "RESULT: planned touches reach execution, and the forward touches send the ball ahead of the kill"
                : "RESULT: planning off means no command carried an intent and every first touch was the old cushion"
            : planning
                ? "RESULT: incomplete, or no planned touch reached execution (or the forward touches do not outrun the kill)"
                : "RESULT: incomplete, or a command carried a reception intent with planning off");
        return ok;
    }

    /// <summary>Mean run-ahead in m/s for one touch kind, or NaN when it never happened.</summary>
    private static float MeanRunAhead(ReceptionTouchKind kind, int[] counts, double[] sums) =>
        counts[(int)kind] == 0 ? float.NaN : (float)(sums[(int)kind] / counts[(int)kind]);

    /// <summary>"Kill 12 (+0.10 m/s), Stride 40 (+0.83 m/s), ..." for the planned touches that occurred.</summary>
    private static string DescribeFirstTouchKinds(int[] counts, double[] runAheadSum)
    {
        var parts = new List<string>();
        for (int kind = 1; kind < counts.Length; kind++)
        {
            if (counts[kind] == 0) continue;
            parts.Add($"{((ReceptionTouchKind)kind)} {counts[kind]}" +
                      $" ({runAheadSum[kind] / counts[kind]:+0.00;-0.00} m/s run-ahead)");
        }

        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    /// <summary>"Kill 120, OpenBody 88, ..." for the touch kinds that occurred, in enum order.</summary>
    private static string DescribeReceptionKindCounts(int[] counts)    {
        var parts = new List<string>();
        for (int kind = 1; kind < counts.Length; kind++)
        {
            if (counts[kind] == 0) continue;
            parts.Add($"{((ReceptionTouchKind)kind)} {counts[kind]}");
        }

        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    /// <summary>How often the reception probe samples receivers, in ticks (15 Hz).</summary>
    private const int ReceptionSampleInterval = 4;

    /// <summary>Adds one team's current line band call shift to the probe's sample, if it has one.</summary>
    private static void SampleLineCallShift(
        MatchSimulationEngine engine,
        TeamId team,
        ref long samples,
        ref double sum,
        ref float min,
        ref float max)
    {
        DefensiveLineBand band = engine.TeamJobs.LineBandOf(team);
        if (!band.IsValid || MathF.Abs(band.CallShiftMeters) < 1e-4f) return;

        samples++;
        sum += band.CallShiftMeters;
        if (band.CallShiftMeters < min) min = band.CallShiftMeters;
        if (band.CallShiftMeters > max) max = band.CallShiftMeters;
    }

    /// <summary>"ManOn 120, Turn 88, ..." for the call kinds that occurred, in enum order.</summary>
    private static string DescribeKindCounts(int[] counts)
    {
        var parts = new List<string>();
        for (int kind = 1; kind < counts.Length; kind++)
        {
            if (counts[kind] == 0) continue;
            parts.Add($"{((TeamCallKind)kind)} {counts[kind]}");
        }

        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    /// <summary>The three most frequent chosen actions, name and count.</summary>
    private static string DescribeTopActions(Dictionary<string, int> actions)
    {
        if (actions.Count == 0) return "none";

        var parts = new List<string>();
        foreach (KeyValuePair<string, int> pair in actions
                     .OrderByDescending(pair => pair.Value)
                     .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                     .Take(3))
        {
            parts.Add($"{pair.Key} {pair.Value}");
        }

        return string.Join(", ", parts);
    }

    /// <summary>Mean knowledge age in ticks, or "n/a" when nothing was sampled.</summary>
    private static string MeanAge(long sum, int count) => count == 0 ? "n/a" : $"{sum / (double)count:F1}";

    /// <summary>How often the keeper probe samples each keeper, in ticks (0.2 s).</summary>
    private const int KeeperSampleInterval = 12;

    /// <summary>A race time, or "unreachable" for the model's "nobody can get there" value.</summary>
    private static string DescribeKeeperSeconds(double seconds) =>
        seconds >= float.MaxValue * 0.5d ? "unreachable" : $"{seconds:F2} s";

    private static void Accumulate(
        int[] offered, int[] chosen, int[] executed, float[] marginSum, float[] marginWorst, int[] marginTicks,
        float[] probabilitySum, float[] gainSum, float[] lossSum, int[] termsTicks,
        int family,
        int[] seedOffered, int[] seedChosen, int[] seedExecuted, float[] seedMarginSum, float[] seedMarginWorst,
        int[] seedMarginTicks, float[] seedProbability, float[] seedGain, float[] seedLoss, int[] seedTermsTicks)
    {
        offered[family] += seedOffered[family];
        chosen[family] += seedChosen[family];
        executed[family] += seedExecuted[family];
        marginSum[family] += seedMarginSum[family];
        marginTicks[family] += seedMarginTicks[family];
        if (seedMarginWorst[family] > marginWorst[family]) marginWorst[family] = seedMarginWorst[family];
        probabilitySum[family] += seedProbability[family];
        gainSum[family] += seedGain[family];
        lossSum[family] += seedLoss[family];
        termsTicks[family] += seedTermsTicks[family];
    }

    /// <summary>
    /// Which delivery family a carrier candidate belongs to, or -1 when it is not a delivery. The tags are
    /// the ones the generator puts in the candidate key, so this cannot drift from what was offered.
    /// </summary>
    private static int FamilyOf(in CandidateKey key)
    {
        if (key.Kind == CandidateKind.Carry) return 5;
        if (key.Kind != CandidateKind.Pass) return -1;

        if (string.Equals(key.TargetTag, "Cross", StringComparison.Ordinal)) return 0;
        if (string.Equals(key.TargetTag, "Lofted", StringComparison.Ordinal)) return 1;
        if (string.Equals(key.TargetTag, "Driven", StringComparison.Ordinal)) return 2;
        if (string.Equals(key.TargetTag, "Cutback", StringComparison.Ordinal)) return 3;
        if (string.Equals(key.TargetTag, CandidateGenerator.RunPassTag, StringComparison.Ordinal)) return 4;
        if (string.Equals(key.TargetTag, "Recycle", StringComparison.Ordinal)) return 6;
        return -1;
    }

    /// <summary>The family of an executed kick's own intent (the delivery half of the table).</summary>
    private static int FamilyOfIntent(KickIntentType intent) => intent switch
    {
        KickIntentType.Cross => 0,
        KickIntentType.LoftedPass => 1,
        KickIntentType.LobbedThroughPass => 1,
        KickIntentType.DrivenPass => 2,
        // L43: the ground run is a ThroughPass. Without this mapping the "ground-run" row's executed
        // column was structurally 0 whenever the intent was the ground form.
        KickIntentType.ThroughPass => 4,
        _ => -1
    };
}
