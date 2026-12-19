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
    /// <summary>
    /// A5.5b evidence: <b>offered versus chosen</b> for every delivery the carrier can consider, over a seed set.
    ///
    /// A5.5 knew how many deliveries were *executed* (the match report prints that), and that number is why
    /// the milestone was not ticked: zero crosses in a full match cannot distinguish "the cross is never
    /// offered" from "the cross is offered and always loses". This probe exists to tell those two apart. It
    /// reads the carrier's own candidate table after each decision â€” no simulation state, no extra behaviour â€”
    /// and reports, per delivery family:
    ///
    /// <list type="bullet">
    /// <item><b>offered</b> â€” live decision ticks where the family appeared in the carrier's action set;</item>
    /// <item><b>chosen</b> â€” how many separate selections the family won (a new choice, not a held one);</item>
    /// <item><b>executed</b> â€” balls the execution layer actually struck, from its own contacts;</item>
    /// <item><b>margin</b> â€” how far the family's best score was from the best <i>other</i> family's best
    ///   score on the same tick (positive = the delivery lost by that much). Carry and recycle are in that
    ///   comparison set, because they are the baselines a delivery has to beat (M10);</item>
    /// <item><b>p / gain / loss</b> â€” the family's best candidate's own value terms (one candidate, not an
    ///   average over every record-breaker, which mixed several actions into one row — L42).</item>
    /// </list>
    ///
    /// The counts are ticks, not events: a carrier who holds the same action for forty ticks counts forty
    /// times. That is the right denominator for "was it on the table", and the chosen/executed columns are
    /// what carry the decision evidence. Rejections are the one exception: a refusal belongs to a decision,
    /// so it is counted once per computed decision, not once per tick (M11).
    /// </summary>
    private static bool RunDeliveryEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 4;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 900f;

        // The families the plan asks to be compared (A5.5). Carry and recycle are the baseline the
        // deliveries have to beat; the four delivery types are the ones A5.5b must make win when they should.
        string[] familyNames = { "cross", "lofted", "driven", "cutback", "ground-run", "carry", "recycle" };
        const int FamilyCount = 7;

        Console.WriteLine($"=== A5.5b delivery evidence: offered vs chosen, {seedCount} seeds x {halfSeconds * 2f:F0} s ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine("Units              : offered/chosen are live carrier decision ticks (a held action counts every");
        Console.WriteLine("                     tick it is held); executed is from the execution layer's own contacts;");
        Console.WriteLine("                     margin = best score of any other family - this family's best (>0 = it lost).");
        Console.WriteLine("                     Rejections are counted once per computed decision.");

        var offered = new int[FamilyCount];
        var chosen = new int[FamilyCount];
        var executed = new int[FamilyCount];
        var marginSum = new float[FamilyCount];
        var marginWorst = new float[FamilyCount];
        var marginTicks = new int[FamilyCount];
        var probabilitySum = new float[FamilyCount];
        var gainSum = new float[FamilyCount];
        var lossSum = new float[FamilyCount];
        var termsTicks = new int[FamilyCount];
        var rejections = new Dictionary<string, int>(StringComparer.Ordinal);
        int matchesPlayed = 0;
        int decoyTicksTotal = 0;
        int decoyAdoptionsTotal = 0;

        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 7100UL + (ulong)(seedIndex + 1);
            var engine = new MatchSimulationEngine(new PreMatchConfig
            {
                Seed = seed,
                PlayersPerTeam = 11,
                HalfDurationSeconds = halfSeconds,
                HomeProfile = TeamTacticalProfile.PossessionControl,
                AwayProfile = TeamTacticalProfile.DirectCounterattack
            });

            var seedOffered = new int[FamilyCount];
            var seedChosen = new int[FamilyCount];
            var seedExecuted = new int[FamilyCount];
            var seedMarginSum = new float[FamilyCount];
            var seedMarginWorst = new float[FamilyCount];
            var seedMarginTicks = new int[FamilyCount];
            var seedProbability = new float[FamilyCount];
            var seedGain = new float[FamilyCount];
            var seedLoss = new float[FamilyCount];
            var seedTermsTicks = new int[FamilyCount];

            IReadOnlyList<FootballerState> players = engine.Players;
            var previousFamily = new int[players.Count];
            Array.Fill(previousFamily, -2);   // -2 = nothing selected yet, so the first choice counts
            var previousDecisions = new int[players.Count];
            int decoyTicks = 0;
            int decoyAdoptions = 0;
            var previousDecoy = new bool[players.Count];

            var familyBest = new float[FamilyCount];
            var familyBestIndex = new int[FamilyCount];
            int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;
            int lastAttemptTick = -1;

            while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
            {
                engine.StepTick();

                for (int index = 0; index < players.Count; index++)
                {
                    FootballerState player = players[index];
                    if (!player.IsActiveOnPitch) continue;
                    if (engine.GetController(player.Id) is not TacticalUtilityAiController ai) continue;

                    // A refusal belongs to a decision (M11): the generator's rejection buffer is reset by
                    // every decision, so reading it once after the match counted the final tick only.
                    // Compare the controller's decision counter instead of sampling per tick, or a held
                    // decision would be counted once per tick it is held.
                    if (ai.DecisionsComputed != previousDecisions[index])
                    {
                        previousDecisions[index] = ai.DecisionsComputed;
                        for (int r = 0; r < ai.RejectionCount; r++)
                        {
                            string refusal = ai.GetRejection(r).Reason;
                            rejections[refusal] = rejections.GetValueOrDefault(refusal) + 1;
                        }
                    }

                    Array.Fill(familyBest, float.NegativeInfinity);
                    Array.Fill(familyBestIndex, -1);
                    IReadOnlyList<UtilityCandidate> candidates = ai.LastCandidates;

                    // The family's best candidate, and only that candidate's terms (L42): accumulating
                    // over every record-breaking candidate averaged several different actions' p/gain/loss
                    // into one row that described none of them.
                    for (int c = 0; c < candidates.Count; c++)
                    {
                        UtilityCandidate candidate = candidates[c];
                        int family = FamilyOf(candidate.Key);
                        if (family < 0) continue;
                        if (candidate.UtilityScore <= familyBest[family]) continue;
                        familyBest[family] = candidate.UtilityScore;
                        familyBestIndex[family] = c;
                    }

                    for (int family = 0; family < FamilyCount; family++)
                    {
                        int winnerIndex = familyBestIndex[family];
                        if (winnerIndex < 0) continue;

                        seedOffered[family]++;

                        UtilityCandidate winner = candidates[winnerIndex];
                        if (winner.Terms.IsPresent)
                        {
                            seedProbability[family] += winner.Terms.Probability01;
                            seedGain[family] += winner.Terms.Gain;
                            seedLoss[family] += winner.Terms.Loss;
                            seedTermsTicks[family]++;
                        }

                        // M10: the comparison set is every *other* family's best, which includes the carry
                        // and the recycle. Excluding them made the delivery-vs-carry gap the plan is about
                        // invisible: the recorded cross margin was 0.46 while the carry row was -0.35.
                        float bestOther = float.NegativeInfinity;
                        for (int other = 0; other < FamilyCount; other++)
                        {
                            if (other == family) continue;
                            if (familyBest[other] > bestOther) bestOther = familyBest[other];
                        }

                        if (float.IsNegativeInfinity(bestOther)) continue;

                        float margin = bestOther - familyBest[family];
                        seedMarginSum[family] += margin;
                        seedMarginTicks[family]++;
                        if (margin > seedMarginWorst[family]) seedMarginWorst[family] = margin;
                    }

                    int selectedFamily = FamilyOf(ai.LastSelected.Key);
                    if (selectedFamily != previousFamily[index])
                    {
                        previousFamily[index] = selectedFamily;
                        if (selectedFamily >= 0) seedChosen[selectedFamily]++;
                    }

                    // A5.6: the decoy is a run, not a delivery, so it is counted separately: how many ticks
                    // an AI player is holding a decoy intent, and how many separate adoptions that took.
                    bool decoyHeld = ai.Runs.Intent?.Kind == RunKind.Decoy;
                    if (decoyHeld)
                    {
                        decoyTicks++;
                        if (!previousDecoy[index]) decoyAdoptions++;
                    }

                    previousDecoy[index] = decoyHeld;
                }

                IReadOnlyList<BallContactAttempt> attempts = engine.LastContactAttempts;
                if (attempts.Count > 0 && attempts[0].Tick != lastAttemptTick)
                {
                    lastAttemptTick = attempts[0].Tick;
                    for (int a = 0; a < attempts.Count; a++)
                    {
                        if (!attempts[a].WantedKick || !attempts[a].Executed) continue;
                        int family = FamilyOfIntent(attempts[a].Intent);
                        if (family >= 0) seedExecuted[family]++;
                    }
                }
            }

            bool completed = engine.Rules.Phase == MatchPhase.FullTime;
            if (completed) matchesPlayed++;
            decoyTicksTotal += decoyTicks;
            decoyAdoptionsTotal += decoyAdoptions;
            var analytics = engine.Analytics;

            Console.WriteLine();
            Console.WriteLine($"Seed {seed}: {(completed ? "FT" : "INCOMPLETE")} in {engine.CurrentTick} ticks | " +
                              $"score {analytics.HomeGoals}-{analytics.AwayGoals} | " +
                              $"passes {analytics.HomePassesAttempted}/{analytics.AwayPassesAttempted} " +
                              $"({analytics.HomePassCompletionShare * 100f:F0}%/{analytics.AwayPassCompletionShare * 100f:F0}%) | " +
                              $"shots {analytics.HomeShots}/{analytics.AwayShots}");

            for (int family = 0; family < FamilyCount; family++)
            {
                Accumulate(offered, chosen, executed, marginSum, marginWorst, marginTicks,
                    probabilitySum, gainSum, lossSum, termsTicks,
                    family, seedOffered, seedChosen, seedExecuted, seedMarginSum, seedMarginWorst,
                    seedMarginTicks, seedProbability, seedGain, seedLoss, seedTermsTicks);

                string margin = seedMarginTicks[family] > 0
                    ? $"{seedMarginSum[family] / seedMarginTicks[family]:F2} (worst {seedMarginWorst[family]:F2})"
                    : "n/a";
                string terms = seedTermsTicks[family] > 0
                    ? $"p {seedProbability[family] / seedTermsTicks[family]:F2} " +
                      $"gain {seedGain[family] / seedTermsTicks[family]:F2} " +
                      $"loss {seedLoss[family] / seedTermsTicks[family]:F2}"
                    : "no terms";
                Console.WriteLine($"  {familyNames[family],-11}: offered {seedOffered[family],6} | chosen {seedChosen[family],4} | " +
                                  $"executed {seedExecuted[family],4} | margin {margin} | {terms}");
            }

            Console.WriteLine($"  decoy runs : held {decoyTicks,8} ticks | adopted {decoyAdoptions,5} times");
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ({matchesPlayed} completed) ===");
        for (int family = 0; family < FamilyCount; family++)
        {
            string margin = marginTicks[family] > 0
                ? $"{marginSum[family] / marginTicks[family]:F2} (worst {marginWorst[family]:F2})"
                : "n/a";
            string terms = termsTicks[family] > 0
                ? $"p {probabilitySum[family] / termsTicks[family]:F2} " +
                  $"gain {gainSum[family] / termsTicks[family]:F2} " +
                  $"loss {lossSum[family] / termsTicks[family]:F2}"
                : "no terms";
            Console.WriteLine($"  {familyNames[family],-11}: offered {offered[family],7} | chosen {chosen[family],5} | " +
                              $"executed {executed[family],5} | margin {margin} | {terms}");
        }

        Console.WriteLine("Rejections        : " + (rejections.Count == 0
            ? "none"
            : string.Join(", ", rejections.Select(pair => $"[{pair.Key}, {pair.Value}]"))));
        Console.WriteLine($"Decoy runs (A5.6) : held {decoyTicksTotal} ticks | adopted {decoyAdoptionsTotal} times");

        return matchesPlayed == seedCount;
    }

    /// <summary>
    /// A6.3 evidence: the defensive line's shared depth band, measured against the shape it replaced.
    ///
    /// The milestone's claim is not "the line is a number" but "the line is one number the whole line holds,
    /// and four picture facts move it". This probe measures each half of that on live matches:
    /// <list type="bullet">
    /// <item><b>spread</b> â€” mean and maximum distance of a line player's <i>assigned target depth</i> from
    ///   the band's, per defending sample. A shared band is only shared if this is small; the body's own lag
    ///   behind its target is reported separately as the body-vs-band gap.</item>
    /// <item><b>shift from the anchors</b> â€” band depth minus the line's mean formation-anchor depth, which is
    ///   the depth the same players would have held before this milestone. It quantifies the behaviour change
    ///   instead of leaving it to the scoreline.</item>
    /// <item><b>terms</b> â€” how often each input (field position, passer pressure, a credible run, keeper
    ///   coverage) moved the band and by how much, so a lever that is inert in real play is visible here.</item>
    /// <item><b>style</b> â€” the markers each profile's zone/man mix asks for, and the handovers it made.</item>
    /// </list>
    ///
    /// Denominators: a sample is one live tick of one team defending with a valid band, taken every
    /// <see cref="LineSampleInterval"/>. Usual speed, sprints and restarts are all included; the band itself is
    /// only recomputed on the allocator's cadence, so a sample repeats the last band.
    /// </summary>
    private static bool RunLineEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 4;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 900f;

        var homeProfile = TeamTacticalProfile.PossessionControl;
        var awayProfile = TeamTacticalProfile.DirectCounterattack;

        Console.WriteLine($"=== A6.3 defensive line evidence: {seedCount} seeds x {halfSeconds * 2f:F0} s ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine($"Profiles           : home {homeProfile.Name} (marks {DefensiveLineModel.MarkerCount(homeProfile)}," +
                          $" man-share {DefensiveLineModel.ManShare01(homeProfile):F2})" +
                          $" | away {awayProfile.Name} (marks {DefensiveLineModel.MarkerCount(awayProfile)}," +
                          $" man-share {DefensiveLineModel.ManShare01(awayProfile):F2})");
        Console.WriteLine("Units              : metres, attack-relative (own goal line = -52, opponent's = +52).");
        Console.WriteLine("                     spread = |assigned line target - band depth| over the players told to hold the");
        Console.WriteLine("                     line (the shared-band claim); body lag is reported separately as body-vs-band gap;");
        Console.WriteLine("                     shift  = band depth - the line's mean formation-anchor depth.");

        int samples = 0;
        int matchesPlayed = 0;
        double spreadSum = 0d, spreadCount = 0d;
        double lagSum = 0d, lagCount = 0d, maxLineGap = 0d;
        double keeperReachSum = 0d, keeperProjSum = 0d;
        int lineAtBand = 0, lineAhead = 0, lineTucked = 0, lineClamped = 0;
        double shiftSum = 0d, shiftAbsSum = 0d;
        double bandSum = 0d, ballSum = 0d, anchorSum = 0d;
        double fieldSum = 0d, pressureSum = 0d, ballCapSum = 0d, runSum = 0d, keeperSum = 0d;
        double pressure01Sum = 0d;
        int fieldMoved = 0, pressureMoved = 0, ballCapped = 0, runCapped = 0, keeperCapped = 0;
        int observationMismatches = 0;
        int handovers = 0;
        double handoverFromSlot = 0d, handoverToSlot = 0d;
        double markersSum = 0d;
        int linePlayerSamples = 0;
        int widestSpreadTick = 0;
        double widestSpread = 0d;

        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            var config = new PreMatchConfig
            {
                Seed = seed,
                PlayersPerTeam = 11,
                HalfDurationSeconds = halfSeconds,
                HomeProfile = homeProfile,
                AwayProfile = awayProfile
            };

            var engine = new MatchSimulationEngine(config);
            int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;
            MatchPeriod period = engine.Rules.Period;
            int periodChangedAt = 0;

            for (int tick = 0; tick < maxTicks; tick++)
            {
                engine.StepTick();
                if (engine.Rules.Phase == MatchPhase.FullTime) break;

                // The interval reverses the attacking frame: anchors written before it are in the old frame,
                // so the two are not comparable for the tick or two it takes the shape to be rewritten. Not a
                // behaviour, a measurement artifact â€” skip those samples rather than report them as a spread.
                if (engine.Rules.Period != period)
                {
                    period = engine.Rules.Period;
                    periodChangedAt = tick;
                }

                if (tick - periodChangedAt < 2 * LineSampleInterval) continue;
                if (tick % LineSampleInterval != 0) continue;

                foreach (TeamId team in new[] { TeamId.Home, TeamId.Away })
                {
                    DefensiveLineBand band = engine.TeamJobs.LineBandOf(team);
                    if (!band.IsValid) continue;

                    float attackDirX = team == TeamId.Home ? engine.Rules.GetHomeAttackDirectionX() : -engine.Rules.GetHomeAttackDirectionX();
                    float ballProj = engine.Ball.Position.X * attackDirX;

                    samples++;
                    bandSum += band.ProjX;
                    ballSum += ballProj;
                    anchorSum += band.AnchorMeanProjX;
                    fieldSum += band.FieldShiftMeters;
                    pressureSum += band.PressureShiftMeters;
                    ballCapSum += band.BallCapShiftMeters;
                    runSum += band.RunShiftMeters;
                    keeperSum += band.KeeperShiftMeters;
                    pressure01Sum += band.PasserPressure01;
                    if (MathF.Abs(band.FieldShiftMeters) > 0.5f) fieldMoved++;
                    if (MathF.Abs(band.PressureShiftMeters) > 0.5f) pressureMoved++;
                    if (band.BallCapShiftMeters < -0.5f) ballCapped++;
                    if (band.RunShiftMeters < -0.5f) runCapped++;
                    if (band.KeeperShiftMeters < -0.5f) keeperCapped++;

                    float shift = band.ProjX - band.AnchorMeanProjX;
                    shiftSum += shift;
                    shiftAbsSum += MathF.Abs(shift);

                    int markers = 0;
                    int linePlayers = 0;
                    float spreadThisSample = 0f;
                    foreach (var player in engine.Players)
                    {
                        if (player.Team != team || !player.IsActiveOnPitch) continue;
                        TeamJobAssignment? duty = engine.TeamJobs.Get(player.Id);
                        if (duty is null) continue;

                        if (duty.Value.Job == TacticalJob.Marker) markers++;
                        if (duty.Value.Job != TacticalJob.DefensiveLine) continue;

                        linePlayers++;
                        float actual = player.Position.X * attackDirX;

                        // What the band actually placed: every line duty's own target. This is the shared-band
                        // claim. Where the body is lags the target by however long the run takes, so it is
                        // reported separately rather than folded in.
                        float target = duty.Value.Anchor.X * attackDirX;
                        float targetDistance = MathF.Abs(target - band.ProjX);
                        spreadSum += targetDistance;
                        spreadCount += 1d;
                        if (targetDistance > spreadThisSample) spreadThisSample = targetDistance;

                        if (targetDistance <= 1e-3f) lineAtBand++;
                        else if (MathF.Abs(target - (band.ProjX + DefensiveLineModel.BallSideAdvanceMeters)) <= 1e-3f) lineAhead++;
                        else if (MathF.Abs(target - (band.ProjX - DefensiveLineModel.FarSideTuckMeters)) <= 1e-3f) lineTucked++;
                        else lineClamped++;

                        lagSum += MathF.Abs(actual - target);
                        lagCount += 1d;
                        maxLineGap = Math.Max(maxLineGap, Math.Abs(actual - band.ProjX));

                        // The band must be the one the player was told about, not a second estimate.
                        DefensiveLineBand seen = engine.GetLastObservation(player.Id)?.TeamLineBand ?? default;
                        if (!seen.IsValid || MathF.Abs(seen.ProjX - band.ProjX) > 1e-3f) observationMismatches++;
                    }

                    keeperReachSum += band.KeeperReachMeters;
                    keeperProjSum += band.KeeperId > 0
                        ? engine.Players.First(p => p.Id == band.KeeperId).Position.X * attackDirX
                        : 0f;

                    if (linePlayers > 0) linePlayerSamples++;
                    markersSum += markers;
                    if (spreadThisSample > widestSpread)
                    {
                        widestSpread = spreadThisSample;
                        widestSpreadTick = tick;
                    }
                }
            }

            handovers += engine.TeamJobs.HandoverCount;
            foreach (MarkingHandover handover in engine.TeamJobs.Handovers)
            {
                handoverFromSlot += handover.FromSlotDistance;
                handoverToSlot += handover.ToSlotDistance;
            }

            bool completed = engine.Rules.Phase == MatchPhase.FullTime;
            if (completed) matchesPlayed++;

            Console.WriteLine();
            Console.WriteLine($"Seed {seed}: {(completed ? "FT" : "INCOMPLETE")} in {engine.CurrentTick} ticks | " +
                              $"score {engine.Analytics.HomeGoals}-{engine.Analytics.AwayGoals} | " +
                              $"handovers {engine.TeamJobs.HandoverCount}");
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ({matchesPlayed} completed, {samples} defending samples) ===");
        if (samples == 0)
        {
            Console.WriteLine("No defending sample produced a band â€” nothing to measure.");
            return false;
        }

        Console.WriteLine($"Band depth         : mean {bandSum / samples:F1} m | mean ball {ballSum / samples:F1} m" +
                          $" | mean anchors {anchorSum / samples:F1} m");
        Console.WriteLine($"Shift from anchors : mean {shiftSum / samples:+0.0;-0.0} m | mean absolute {shiftAbsSum / samples:F1} m" +
                          $" (the depth the same players would have held before A6.3)");
        Console.WriteLine($"Line target spread : mean {spreadSum / Math.Max(1d, spreadCount):F2} m" +
                          $" | worst player sample {widestSpread:F2} m @ tick {widestSpreadTick}" +
                          $" | {linePlayerSamples} samples with a line");
        Console.WriteLine($"Local exceptions   : {lineAtBand} at the band | {lineAhead} ball-side (+" +
                          $"{DefensiveLineModel.BallSideAdvanceMeters:F0} m) | {lineTucked} far-side (-" +
                          $"{DefensiveLineModel.FarSideTuckMeters:F0} m) | {lineClamped} clamped by the band's range");
        Console.WriteLine($"Body-vs-band gap   : mean {lagSum / Math.Max(1d, lagCount):F2} m | worst {maxLineGap:F2} m" +
                          " (physical lag: the target moves before the player can arrive)");
        Console.WriteLine($"Keeper context     : mean reach {keeperReachSum / samples:F1} m from mean depth {keeperProjSum / samples:F1} m");
        Console.WriteLine($"Field position     : mean shift {fieldSum / samples:+0.0;-0.0} m | moved >0.5 m in {fieldMoved * 100.0 / samples:F1}% of samples");
        Console.WriteLine($"Passer pressure    : mean {pressure01Sum / samples:F2} | mean shift {pressureSum / samples:+0.0;-0.0} m" +
                          $" | moved >0.5 m in {pressureMoved * 100.0 / samples:F1}%");
        Console.WriteLine($"Ball cap           : pulled the line back in {ballCapped * 100.0 / samples:F1}% of samples" +
                          $" | mean shift {ballCapSum / samples:+0.00;-0.00} m");
        Console.WriteLine($"Credible runs      : capped the line in {runCapped * 100.0 / samples:F1}% of samples" +
                          $" | mean shift {runSum / samples:+0.00;-0.00} m");
        Console.WriteLine($"Keeper coverage    : capped the line in {keeperCapped * 100.0 / samples:F1}% of samples" +
                          $" | mean shift {keeperSum / samples:+0.00;-0.00} m");
        Console.WriteLine($"Markers            : mean {markersSum / samples:F2} per defending sample" +
                          $" (style caps {DefensiveLineModel.MarkerCount(homeProfile)}/{DefensiveLineModel.MarkerCount(awayProfile)})");
        Console.WriteLine($"Handovers          : {handovers} total" +
                          (handovers > 0
                              ? $" | mean slots {handoverFromSlot / handovers:F1} m -> {handoverToSlot / handovers:F1} m"
                              : string.Empty));
        Console.WriteLine($"Observation match  : {(observationMismatches == 0 ? "every line player saw the placed band" : $"{observationMismatches} MISMATCHES")}");

        bool ok = matchesPlayed == seedCount && observationMismatches == 0;
        Console.WriteLine(ok ? "RESULT: bands placed, shared and observed" : "RESULT: incomplete or inconsistent");
        return ok;
    }

    /// <summary>How often the line probe samples a defending team, in ticks (0.1 s).</summary>
    private const int LineSampleInterval = 6;

    /// <summary>
    /// A6.4 evidence: how often each tournament answer is in force, what the four inputs looked like when it
    /// was, and what it did to the line and the marking mix.
    ///
    /// Denominator: one live tick of one team, sampled every <see cref="TurnoverSampleInterval"/> ticks. A
    /// sample is "in a transition" when the team has a turnover answer at all â€” the first
    /// <see cref="TurnoverResponseModel.ResponseWindowSeconds"/> seconds after the ball was lost â€” and the
    /// answer in force is the one that tick. The aggregates are the same fact the players' observations carry,
    /// not a re-derived guess. Choice counts are episodes: a new count every time the published answer
    /// changes, so "the side never counter-pressed" is distinguishable from "it counter-pressed and gave it
    /// up".
    /// </summary>
    private static bool RunTurnoverEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 4;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 900f;

        var homeProfile = TeamTacticalProfile.PossessionControl;
        var awayProfile = TeamTacticalProfile.DirectCounterattack;

        Console.WriteLine($"=== A6.4 turnover response evidence: {seedCount} seeds x {halfSeconds * 2f:F0} s ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine($"Profiles           : home {homeProfile.Name} (pressing {homeProfile.PressingIntensity01:F2}," +
                          $" window {homeProfile.CounterPressDurationSeconds:F1} s)" +
                          $" | away {awayProfile.Name} (pressing {awayProfile.PressingIntensity01:F2}," +
                          $" window {awayProfile.CounterPressDurationSeconds:F1} s)");
        Console.WriteLine($"Response window    : {TurnoverResponseModel.ResponseWindowSeconds:F1} s after the loss," +
                          $" held for {TurnoverResponseModel.MinimumHoldTicks} ticks");

        int answers = 4;
        var samples = new int[answers];
        var localSum = new double[answers];
        var securitySum = new double[answers];
        var constraintSum = new double[answers];
        var escapeSum = new double[answers];
        var shiftSum = new double[answers];
        var shiftCount = new int[answers];
        var markerSum = new double[answers];
        int windowSamples = 0;
        int totalSamples = 0;
        int matchesPlayed = 0;
        int samplesInTransition = 0;

        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            var config = new PreMatchConfig
            {
                Seed = seed,
                PlayersPerTeam = 11,
                HalfDurationSeconds = halfSeconds,
                HomeProfile = homeProfile,
                AwayProfile = awayProfile
            };

            var engine = new MatchSimulationEngine(config);
            int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;

            for (int tick = 0; tick < maxTicks; tick++)
            {
                engine.StepTick();
                if (engine.Rules.Phase == MatchPhase.FullTime) break;
                if (tick % TurnoverSampleInterval != 0) continue;

                totalSamples += 2;
                if (engine.TeamJobs.TurnoverOf(TeamId.Home).CounterPressWindowOpen) windowSamples++;

                foreach (TeamId team in new[] { TeamId.Home, TeamId.Away })
                {
                    TurnoverSituation situation = engine.TeamJobs.TurnoverOf(team);
                    int answer = (int)situation.Response;
                    if (answer < 0 || answer >= answers) continue;

                    samples[answer]++;
                    if (!situation.Responds) continue;
                    samplesInTransition++;

                    localSum[answer] += situation.LocalNumbers01;
                    securitySum[answer] += situation.CentralSecurity01;
                    constraintSum[answer] += situation.CarrierConstraint01;
                    escapeSum[answer] += situation.EscapeRoute01;

                    DefensiveLineBand band = engine.TeamJobs.LineBandOf(team);
                    if (band.IsValid)
                    {
                        shiftSum[answer] += band.TurnoverShiftMeters;
                        shiftCount[answer]++;
                    }

                    int markers = 0;
                    foreach (FootballerState player in engine.Players)
                    {
                        if (player.Team != team || !player.IsActiveOnPitch) continue;
                        if (engine.TeamJobs.Get(player.Id)?.Job == TacticalJob.Marker) markers++;
                    }

                    markerSum[answer] += markers;
                }
            }

            bool completed = engine.Rules.Phase == MatchPhase.FullTime;
            if (completed) matchesPlayed++;

            Console.WriteLine();
            Console.WriteLine($"Seed {seed}: {(completed ? "FT" : "INCOMPLETE")} in {engine.CurrentTick} ticks | " +
                              $"score {engine.Analytics.HomeGoals}-{engine.Analytics.AwayGoals}");
            foreach (TeamId team in new[] { TeamId.Home, TeamId.Away })
            {
                Console.WriteLine($"  {team,-5} choices: counter-press {engine.TeamJobs.TurnoverChoiceCount(team, TurnoverResponse.CounterPress),3}" +
                                  $" | delay/recover {engine.TeamJobs.TurnoverChoiceCount(team, TurnoverResponse.DelayRecover),3}" +
                                  $" | retreat {engine.TeamJobs.TurnoverChoiceCount(team, TurnoverResponse.Retreat),3}");
            }
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ({matchesPlayed} completed, {totalSamples} team-samples) ===");
        if (matchesPlayed == 0 || totalSamples == 0)
        {
            Console.WriteLine("No completed match to measure.");
            return false;
        }

        Console.WriteLine($"Transition samples : {samplesInTransition}/{totalSamples} " +
                          $"({100.0 * samplesInTransition / totalSamples:F1} % of live ticks carried a turnover answer)");
        Console.WriteLine($"Counter-press window: open on {100.0 * windowSamples / Math.Max(1, totalSamples / 2):F1} % of sampled ticks");

        string[] names =
        {
            "no transition", "counter-press", "delay/recover", "retreat"
        };

        for (int i = 0; i < answers; i++)
        {
            int count = samples[i];
            if (count == 0)
            {
                Console.WriteLine($"{names[i],-14}: never chosen");
                continue;
            }

            int responded = i == 0 ? 0 : count;
            string inputs = responded == 0
                ? string.Empty
                : $" | local {localSum[i] / responded:F2} security {securitySum[i] / responded:F2}" +
                  $" constraint {constraintSum[i] / responded:F2} escape {escapeSum[i] / responded:F2}";
            string body = shiftCount[i] == 0
                ? string.Empty
                : $" | line shift {(shiftSum[i] / shiftCount[i]):+0.00;-0.00} m, {markerSum[i] / responded:F2} markers";

            Console.WriteLine($"{names[i],-14}: {100.0 * count / totalSamples,5:F1} % of samples" +
                              $" ({count} ticks){inputs}{body}");
        }

        bool ok = matchesPlayed == seedCount && samplesInTransition > 0;
        Console.WriteLine(ok
            ? "RESULT: turnovers answered, inputs and consequences measured"
            : "RESULT: incomplete, or no turnover was ever answered");
        return ok;
    }

    /// <summary>How often the turnover probe samples each team, in ticks (0.2 s).</summary>
    private const int TurnoverSampleInterval = 12;

    /// <summary>
    /// A6.5 evidence: what the keepers did with the ball's real trajectory.
    ///
    /// Denominator: one live tick of one team's keeper, sampled every <see cref="KeeperSampleInterval"/> ticks. A
    /// <b>sweep episode</b> is counted when the sweep race's verdict changes (a new answer, not a repeated tick),
    /// so the numbers are decisions rather than durations; a <b>shot</b> is counted when a new shot on target is
    /// first seen and when the keeper first decides about it. The reasons come from the model itself
    /// (<see cref="GoalkeeperRaceReason"/>), so the artifact cannot drift from the decision.
    /// </summary>
    private static bool RunKeeperEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 4;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 900f;

        var homeProfile = TeamTacticalProfile.PossessionControl;
        var awayProfile = TeamTacticalProfile.DirectCounterattack;
        var pitch = new PitchDimensions();
        Console.WriteLine($"=== A6.5b goalkeeper decisions evidence: {seedCount} seeds x" +
                          $" {halfSeconds * 2f:F0} s ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine($"Trajectory         : horizon {GoalkeeperDecisionModel.TrajectoryHorizonSeconds:F1} s," +
                          $" {BallTrajectoryEstimate.MaxSamples} samples every" +
                          $" {1f / BallTrajectoryEstimate.SampleStepSeconds:F0} per second, real solver," +
                          $" built within {GoalkeeperDecisionModel.TrajectoryBuildRangeMeters:F0} m of the goal line");
        Console.WriteLine($"Sweep race         : margin {GoalkeeperDecisionModel.SweepRaceMarginSeconds:F2} s," +
                          $" commit range {GoalkeeperDecisionModel.SweepCommitRangeMeters:F1} m," +
                          $" handling height {GoalkeeperDecisionModel.HandlingHeightMeters:F2} m," +
                          " gates at the meeting point (own penalty area, Law 12)");
        Console.WriteLine($"Claim/punch        : airborne above {GoalkeeperDecisionModel.ClaimAirborneHeightMeters:F2} m," +
                          $" commit range {GoalkeeperDecisionModel.ClaimCommitRangeMeters:F1} m," +
                          $" hold limit {BallContactRules.KeeperCatchSpeedLimit:F1} m/s x reflex");
        Console.WriteLine($"Shot decision      : horizon {GoalkeeperDecisionModel.ShotHorizonSeconds:F2} s," +
                          $" mouth slack {GoalkeeperDecisionModel.GoalMouthSlackMeters:F1} m");
        Console.WriteLine($"Handling law       : own penalty area {pitch.PenaltyAreaLength:F1} m x" +
                          $" {pitch.PenaltyAreaWidth:F2} m (Law 12: no deliberate team-mate kick, no second" +
                          " handling after release)");
        Console.WriteLine($"Support duty       : {GoalkeeperSupportModel.SupportDepthShare:P0} of the goal-to-ball" +
                          $" distance in possession, {GoalkeeperSupportModel.MinSupportDepthMeters:F1}" +
                          $"-{GoalkeeperSupportModel.MaxSupportDepthMeters:F0} m; defending" +
                          $" {GoalkeeperSupportModel.DefensiveDepthShare:P0}," +
                          $" {GoalkeeperSupportModel.MinDefensiveDepthMeters:F1}" +
                          $"-{GoalkeeperSupportModel.MaxDefensiveDepthMeters:F1} m");

        int answers = Enum.GetValues(typeof(GoalkeeperRaceReason)).Length;
        var raceEpisodes = new int[answers];
        var raceKeeperSeconds = new double[answers];
        var raceOpponentSeconds = new double[answers];
        var raceCounts = new int[answers];
        int handlingReasons = Enum.GetValues(typeof(GoalkeeperHandlingReason)).Length;
        var handlingSamples = new int[handlingReasons];
        int shotsSeen = 0;
        int shotsDived = 0;
        int shotsDeclined = 0;
        int shotsBlockedByLaw = 0;
        double interceptSecondsSum = 0d;

        // A6.5b: deliveries claimed, punched and left alone, and what the keeper did with the ball in his hands.
        int claimReasons = Enum.GetValues(typeof(GoalkeeperClaimReason)).Length;
        var claimReasonEpisodes = new int[claimReasons];
        int claimsAttacked = 0;
        int claimsGathered = 0;
        int claimsPunched = 0;
        int claimsDeclined = 0;
        double claimKeeperSecondsSum = 0d;
        double claimAttackerSecondsSum = 0d;
        double claimArrivalSpeedSum = 0d;
        int claimDecisionCount = 0;
        int distributionCounts = Enum.GetValues(typeof(GoalkeeperDistributionKind)).Length;
        var distributionKinds = new int[distributionCounts];
        double distributionCompletionSum = 0d;
        double distributionDistanceSum = 0d;
        int distributionPriced = 0;
        var lineSamples = new int[2];
        var standoffSum = new double[2];
        var standoffMax = new float[2];

        int matchesPlayed = 0;
        int samples = 0;

        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            // L44: the per-seed line reports this match's own samples, not the running total.
            int seedSamples = 0;
            var config = new PreMatchConfig
            {
                Seed = seed,
                PlayersPerTeam = 11,
                HalfDurationSeconds = halfSeconds,
                HomeProfile = homeProfile,
                AwayProfile = awayProfile
            };

            var engine = new MatchSimulationEngine(config);
            int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;

            var previousReason = new Dictionary<int, GoalkeeperRaceReason>();
            var previousShot = new Dictionary<int, bool>();
            var previousClaim = new Dictionary<int, (GoalkeeperClaimReason Reason, GoalkeeperClaimMode Mode)>();
            var previousDistribution = new Dictionary<int, GoalkeeperDistributionKind>();

            for (int tick = 0; tick < maxTicks; tick++)
            {
                engine.StepTick();
                if (engine.Rules.Phase == MatchPhase.FullTime) break;

                // The sample gate is for the standing counters (verdicts, hands, standoff). A distribution is a
                // one-tick decision, so it is counted on every tick — otherwise a 0.2 s sampling interval misses
                // almost all of them, which is exactly what the first run of this probe did.
                bool sampled = tick % KeeperSampleInterval == 0;

                foreach (FootballerState player in engine.Players)
                {
                    if (player.Role != TacticalRole.Goalkeeper || !player.IsActiveOnPitch) continue;
                    if (engine.GetController(player.Id) is not GoalkeeperController keeper) continue;
                    int playerId = player.Id;

                    // Distribution is counted on every tick (it is a one-tick decision); everything below it is
                    // a standing state that the 0.2 s sample describes well.
                    GoalkeeperDistribution distribution = keeper.LastDistribution;
                    bool distributing = distribution.Kind != GoalkeeperDistributionKind.None;
                    bool wasDistributing = previousDistribution.TryGetValue(playerId, out GoalkeeperDistributionKind was)
                                           && was != GoalkeeperDistributionKind.None;
                    previousDistribution[playerId] = distribution.Kind;
                    if (distributing && !wasDistributing)
                    {
                        int kind = (int)distribution.Kind;
                        if (kind >= 0 && kind < distributionCounts) distributionKinds[kind]++;
                        if (distribution.Kind != GoalkeeperDistributionKind.SafeBall)
                        {
                            distributionPriced++;
                            distributionCompletionSum += distribution.Completion01;
                            distributionDistanceSum += distribution.DistanceMeters;
                        }
                    }

                    if (!sampled) continue;
                    samples++;
                    seedSamples++;

                    int handlingIndex = (int)keeper.LastHandling.Reason;
                    if (handlingIndex >= 0 && handlingIndex < handlingReasons)
                        handlingSamples[handlingIndex]++;

                    // A6.5b support duty: how far off his own line he actually stands, split by whose ball it is
                    // (the possession snapshot's own answer, not a second possession model).
                    float ownGoalX = player.Position.X < 0f ? -pitch.HalfLength : pitch.HalfLength;
                    float standoff = MathF.Abs(player.Position.X - ownGoalX);
                    TeamId? possessor = engine.Possession.PossessionTeam;
                    int standoffBucket = possessor == player.Team ? 1 : 0;
                    lineSamples[standoffBucket]++;
                    standoffSum[standoffBucket] += standoff;
                    if (standoff > standoffMax[standoffBucket]) standoffMax[standoffBucket] = standoff;

                    GoalkeeperRace race = keeper.LastSweep;
                    GoalkeeperRaceReason reason = keeper.SweepEvaluated
                        ? race.Reason
                        : GoalkeeperRaceReason.NoTrajectory;
                    bool evaluated = keeper.SweepEvaluated;
                    if (evaluated &&
                        (!previousReason.TryGetValue(playerId, out GoalkeeperRaceReason seen) || seen != reason))
                    {
                        previousReason[playerId] = reason;
                        int index = (int)reason;
                        if (index >= 0 && index < answers)
                        {
                            raceEpisodes[index]++;
                            if (race.Reason is GoalkeeperRaceReason.KeeperFirst or GoalkeeperRaceReason.Contested
                                or GoalkeeperRaceReason.OpponentFirst)
                            {
                                raceKeeperSeconds[index] += race.KeeperSeconds;
                                raceOpponentSeconds[index] += race.OpponentSeconds;
                                raceCounts[index]++;
                            }
                        }
                    }

                    if (keeper.ClaimEvaluated)
                    {
                        GoalkeeperClaim claim = keeper.LastClaim;
                        var state = (claim.Reason, claim.Mode);
                        if (!previousClaim.TryGetValue(playerId, out (GoalkeeperClaimReason Reason,
                                GoalkeeperClaimMode Mode) seenClaim) || seenClaim != state)
                        {
                            previousClaim[playerId] = state;
                            int index = (int)claim.Reason;
                            if (index >= 0 && index < claimReasons) claimReasonEpisodes[index]++;
                            if (claim.ShouldAttack)
                            {
                                claimsAttacked++;
                                if (claim.WillHold) claimsGathered++;
                                else claimsPunched++;
                                claimKeeperSecondsSum += claim.KeeperSeconds;
                                claimAttackerSecondsSum += claim.AttackerSeconds < float.MaxValue
                                    ? claim.AttackerSeconds
                                    : claim.KeeperSeconds;
                                claimArrivalSpeedSum += claim.ArrivalSpeedMps;
                                claimDecisionCount++;
                            }
                            else if (claim.Reason == GoalkeeperClaimReason.OpponentFirst)
                            {
                                claimsDeclined++;
                            }
                        }
                    }

                    GoalkeeperShot shot = keeper.LastShot;
                    bool onTarget = keeper.ShotEvaluated && shot.IsOnTarget;
                    if (!previousShot.TryGetValue(playerId, out bool wasOnTarget) || wasOnTarget != onTarget)
                    {
                        previousShot[playerId] = onTarget;
                        if (onTarget)
                        {
                            shotsSeen++;
                            if (shot.CanSave)
                            {
                                shotsDived++;
                                interceptSecondsSum += shot.InterceptSeconds;
                            }
                            else if (shot.CanIntercept)
                            {
                                shotsBlockedByLaw++;
                            }
                            else
                            {
                                shotsDeclined++;
                            }
                        }
                    }
                }
            }

            bool completed = engine.Rules.Phase == MatchPhase.FullTime;
            if (completed) matchesPlayed++;

            Console.WriteLine();
            Console.WriteLine($"Seed {seed}: {(completed ? "FT" : "INCOMPLETE")} in {engine.CurrentTick} ticks | " +
                              $"score {engine.Analytics.HomeGoals}-{engine.Analytics.AwayGoals} | {seedSamples} keeper samples");
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ({matchesPlayed} completed, {samples} keeper samples) ===");
        if (matchesPlayed == 0 || samples == 0)
        {
            Console.WriteLine("No completed match to measure.");
            return false;
        }

        int sweepEpisodes = 0;
        int sweepsTaken = 0;
        int sweepsDeclined = 0;

        foreach (GoalkeeperRaceReason reason in Enum.GetValues(typeof(GoalkeeperRaceReason)))
        {
            int index = (int)reason;
            int count = raceEpisodes[index];
            if (count == 0) continue;

            sweepEpisodes += count;
            if (reason is GoalkeeperRaceReason.KeeperFirst or GoalkeeperRaceReason.Contested) sweepsTaken += count;
            if (reason is GoalkeeperRaceReason.OpponentFirst or GoalkeeperRaceReason.OutOfRange
                or GoalkeeperRaceReason.OutsideArea or GoalkeeperRaceReason.NotTheOpponentsBall
                or GoalkeeperRaceReason.KeeperCannotReach or GoalkeeperRaceReason.DefenderCovered)
            {
                sweepsDeclined += count;
            }

            string times = raceCounts[index] == 0
                ? string.Empty
                : $" | keeper {DescribeKeeperSeconds(raceKeeperSeconds[index] / raceCounts[index])}" +
                  $" vs opponent {DescribeKeeperSeconds(raceOpponentSeconds[index] / raceCounts[index])}";
            Console.WriteLine($"  {reason,-20}: {count,5} episodes{times}");
        }

        Console.WriteLine($"Sweep verdicts     : {sweepEpisodes} episodes, {sweepsTaken} taken, {sweepsDeclined} declined");

        int handsBarred = 0;
        var barredByReason = new List<string>();
        foreach (GoalkeeperHandlingReason reason in Enum.GetValues(typeof(GoalkeeperHandlingReason)))
        {
            int count = handlingSamples[(int)reason];
            if (count == 0) continue;
            if (reason != GoalkeeperHandlingReason.Allowed) handsBarred += count;
            barredByReason.Add($"{reason} {count}");
        }

        Console.WriteLine($"Handling law       : {handsBarred} of {samples} keeper samples barred from the hands" +
                          $" ({100.0 * handsBarred / Math.Max(1, samples):F1} %) | {string.Join(", ", barredByReason)}");
        Console.WriteLine($"Shots on target    : {shotsSeen} | dived for {shotsDived} (mean intercept" +
                          $" {(shotsDived == 0 ? 0d : interceptSecondsSum / shotsDived):F2} s) | declined as out of reach" +
                          $" {shotsDeclined} | declined as unhandleable {shotsBlockedByLaw}");

        // A6.5b: the delivery decision.
        var claimLines = new List<string>();
        int claimEpisodes = 0;
        foreach (GoalkeeperClaimReason reason in Enum.GetValues(typeof(GoalkeeperClaimReason)))
        {
            int count = claimReasonEpisodes[(int)reason];
            if (count == 0) continue;
            claimEpisodes += count;
            claimLines.Add($"{reason} {count}");
        }

        Console.WriteLine($"Deliveries         : {claimEpisodes} episodes | attacked {claimsAttacked}" +
                          $" (gather {claimsGathered}, punch {claimsPunched}) | declined {claimsDeclined}" +
                          (claimDecisionCount == 0
                              ? string.Empty
                              : $" | mean keeper {claimKeeperSecondsSum / claimDecisionCount:F2} s vs attacker" +
                                $" {claimAttackerSecondsSum / claimDecisionCount:F2} s, ball" +
                                $" {claimArrivalSpeedSum / claimDecisionCount:F1} m/s"));
        if (claimLines.Count > 0) Console.WriteLine($"  by reason        : {string.Join(", ", claimLines)}");

        // A6.5b: the distribution.
        int ground = distributionKinds[(int)GoalkeeperDistributionKind.Ground];
        int raised = distributionKinds[(int)GoalkeeperDistributionKind.Raised];
        int safe = distributionKinds[(int)GoalkeeperDistributionKind.SafeBall];
        Console.WriteLine($"Distribution       : {ground} ground, {raised} raised, {safe} safe-ball (last resort)" +
                          (distributionPriced == 0
                              ? string.Empty
                              : $" | priced at p {distributionCompletionSum / distributionPriced:F2} over" +
                                $" {distributionDistanceSum / distributionPriced:F1} m mean"));

        Console.WriteLine($"Keeper standoff    : in possession {StandoffReport(standoffSum[1], lineSamples[1], standoffMax[1])}" +
                          $" | defending {StandoffReport(standoffSum[0], lineSamples[0], standoffMax[0])}");

        bool ok = matchesPlayed == seedCount && sweepEpisodes > 0;
        Console.WriteLine(ok
            ? "RESULT: races, dives, deliveries and distribution decided on the ball's real trajectory"
            : "RESULT: incomplete, or no keeper decision was ever evaluated");
        return ok;
    }
}
