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
    /// A8.3 evidence: <b>the switch / overload-to-isolate recognition</b>, measured as a same-seed A/B between
    /// the default build and the build with <see cref="AiRuntimeConfig.EnableSwitchRecognition"/> off.
    ///
    /// The off run is the version-48 build exactly, so every difference the columns show is the recognition and
    /// nothing else: both builds offer the same passes, plan them with the same <see cref="PassPlanner"/>, price
    /// them with the same <see cref="PassSuccessModel"/> and execute them through the same contact layer. The on
    /// build adds one bounded preference on a pass that already exists (and the ordinary pre-rank rescue that
    /// keeps its far-side target inside the pass-target budget).
    ///
    /// What the columns are, and the consumer each one proves is live:
    /// <list type="bullet">
    /// <item><b>carrier decisions</b> - carrier-ticks on which a player decided with the ball (the denominator);</item>
    /// <item><b>decisions that recognized a switch</b> - from the controller's own
    /// <see cref="TacticalUtilityAiController.SwitchPreferencesApplied"/>: the carrier's picture supported a
    /// far-side opportunity. Zero in the off build by construction, which is the switch's neutrality proof;</item>
    /// <item><b>switch passes chosen</b> - the carrier's chosen action was a pass whose receiver stands at least
    /// A7.2's far-side distance across from the ball, classified from the decision's own observation;</item>
    /// <item><b>switch passes executed</b> - the execution layer actually played a pass whose intended receiver
    /// was that far across, classified from the executed contact (a decision that never reached the ball does
    /// not count);</item>
    /// <item><b>passes, shots, ticks</b> - the aggregate match the switches ran in, so the two worlds are
    /// compared rather than only their switch tables.</item>
    /// </list>
    ///
    /// The verdict does not require the aggregate match numbers to be "better" (A9 owns tuning); it requires
    /// both builds to complete every seed, the recognition to be live in the on build, the switch to be neutral
    /// in the off build (no recognition, no preference) and the on build to execute more switch passes than the
    /// off build across the seed set — single-fixture inversions are expected, as with every A8 probe.
    /// </summary>
    private static bool RunSwitchEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 3;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 600f;

        Console.WriteLine($"=== A8.3 switch-recognition evidence: same-seed A/B, {seedCount} seeds x " +
                          $"{halfSeconds * 2f:F0} s -- recognition on vs off ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine("Recognition model  : the carrier recognizes a switch from his own picture - local pressure");
        Console.WriteLine("                     on him, the far side's lateral distance and room, the receiver's matchup");
        Console.WriteLine("                     (an isolated one-v-one, scouted pace band), the pass model's completion");
        Console.WriteLine("                     for the ball, and a rest defence as good as the allocator's forward-");
        Console.WriteLine("                     commitment threshold. One bounded preference on an existing pass, plus the");
        Console.WriteLine("                     ordinary pre-rank rescue; no candidate, sight, reach or contact is added.");
        Console.WriteLine("                     There is no pass counter and no clock input: nothing forces a switch after N passes.");
        Console.WriteLine($"Recognition ON     : {new AiRuntimeConfig { EnableSwitchRecognition = true }.Describe()}");
        Console.WriteLine($"Recognition OFF    : {new AiRuntimeConfig { EnableSwitchRecognition = false }.Describe()}");
        Console.WriteLine();

        var on = new SwitchEvidenceTotals();
        var off = new SwitchEvidenceTotals();
        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            bool completedOn = RunSwitchMatch(seed, halfSeconds, recognize: true, on, out string onLine);
            bool completedOff = RunSwitchMatch(seed, halfSeconds, recognize: false, off, out string offLine);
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

        Console.WriteLine($"{"metric",-34}{"ON",12}{"OFF",12}{"DELTA",12}");
        Console.WriteLine($"{"completed matches",-34}{on.Matches,12}{off.Matches,12}{on.Matches - off.Matches,12}");
        Console.WriteLine($"{"live ticks",-34}{on.Ticks,12}{off.Ticks,12}{on.Ticks - off.Ticks,12}");
        Console.WriteLine($"{"passes attempted",-34}{on.PassesAttempted,12}{off.PassesAttempted,12}{on.PassesAttempted - off.PassesAttempted,12}");
        Console.WriteLine($"{"passes completed",-34}{on.PassesCompleted,12}{off.PassesCompleted,12}{on.PassesCompleted - off.PassesCompleted,12}");
        Console.WriteLine($"{"shots",-34}{on.Shots,12}{off.Shots,12}{on.Shots - off.Shots,12}");
        Console.WriteLine($"{"carrier decisions",-34}{on.CarrierDecisions,12}{off.CarrierDecisions,12}{on.CarrierDecisions - off.CarrierDecisions,12}");
        Console.WriteLine($"{"decisions recognizing a switch",-34}{on.RecognizedDecisions,12}{off.RecognizedDecisions,12}{on.RecognizedDecisions - off.RecognizedDecisions,12}");
        Console.WriteLine($"{"switch passes chosen",-34}{on.ChosenSwitchPasses,12}{off.ChosenSwitchPasses,12}{on.ChosenSwitchPasses - off.ChosenSwitchPasses,12}");
        Console.WriteLine($"{"switch passes executed",-34}{on.ExecutedSwitchPasses,12}{off.ExecutedSwitchPasses,12}{on.ExecutedSwitchPasses - off.ExecutedSwitchPasses,12}");
        Console.WriteLine($"{"chosen while recognized",-34}{on.ChosenWhileRecognized,12}{off.ChosenWhileRecognized,12}{on.ChosenWhileRecognized - off.ChosenWhileRecognized,12}");

        bool completeBoth = on.Matches == seedCount && off.Matches == seedCount;
        bool recognitionLive = on.RecognizedDecisions > 0 && on.ExecutedSwitchPasses > 0;
        bool switchNeutral = off.RecognizedDecisions == 0 && off.ChosenWhileRecognized == 0;
        bool moreSwitches = on.ExecutedSwitchPasses > off.ExecutedSwitchPasses;
        bool ok = completeBoth && recognitionLive && switchNeutral && moreSwitches;

        Console.WriteLine();
        Console.WriteLine(ok
            ? "RESULT: PASS -- the recognition build recognizes far-side opportunities and executes more switch" +
              " passes than the version-48 build, which recognizes none; both finished every seed"
            : "RESULT: FAIL -- incomplete matches, no live recognition, the switch did not neutralize, or the" +
              " recognition build did not execute more switch passes than the build with it off");
        return ok;
    }

    /// <summary>One A8.3 probe variant's accumulators.</summary>
    private sealed class SwitchEvidenceTotals
    {
        public int Matches;
        public long Ticks;
        public long PassesAttempted;
        public long PassesCompleted;
        public long Shots;
        public long CarrierDecisions;
        public long RecognizedDecisions;
        public long ChosenSwitchPasses;
        public long ExecutedSwitchPasses;
        public long ChosenWhileRecognized;
    }

    /// <summary>Runs one A8.3 probe match and folds it into <paramref name="totals"/>.</summary>
    private static bool RunSwitchMatch(
        ulong seed,
        float halfSeconds,
        bool recognize,
        SwitchEvidenceTotals totals,
        out string line)
    {
        var ai = new AiRuntimeConfig { EnableSwitchRecognition = recognize };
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

        long seedCarrierDecisions = 0;
        long seedRecognized = 0;
        long seedChosen = 0;
        long seedExecuted = 0;

        while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
        {
            engine.StepTick();

            // The carrier's decision this tick: the observation he decided on and the action he chose. A
            // switch is a pass whose intended receiver stands at least A7.2's far-side distance across.
            foreach (FootballerState player in engine.Players)
            {
                if (!player.IsActiveOnPitch) continue;
                if (engine.GetController(player.Id) is not TacticalUtilityAiController controller) continue;
                FootballerObservation? observation = engine.GetLastObservation(player.Id);
                if (observation is null) continue;
                if (observation.BallControllingPlayerId != player.Id ||
                    observation.PossessingTeam != player.Team)
                {
                    continue;
                }

                seedCarrierDecisions++;
                bool recognized = controller.SwitchPreferencesApplied > 0;
                if (recognized) seedRecognized++;

                UtilityCandidate chosen = controller.LastSelected;
                if (chosen.Key.Kind != CandidateKind.Pass) continue;
                if (chosen.Key.TargetPlayerId <= 0) continue;
                if (!TryFindVisible(observation, chosen.Key.TargetPlayerId, out PerceivedEntity receiver))
                    continue;
                float lateral = MathF.Abs(receiver.EstimatedPosition.Z - observation.PerceivedBallPosition.Z);
                if (lateral < TeamCallPlanner.SwitchMinLateralMeters) continue;

                seedChosen++;
                if (recognized) totals.ChosenWhileRecognized++;
            }

            // Executed switch passes, from the execution layer's own contacts: a decision that never reached
            // the ball is not a switch that was played. The bounded log is read from its tail for this tick, so
            // no per-tick scan of the whole match is paid.
            IReadOnlyList<BallContactEvent> log = engine.ContactLog;
            for (int index = log.Count - 1; index >= 0; index--)
            {
                BallContactEvent contact = log[index];
                if (contact.Tick != engine.CurrentTick) break;
                if (contact.Kind != BallContactKind.Kick) continue;
                if (!KickIntents.IsPass(contact.Intent)) continue;
                if (contact.IntendedReceiverId is not int receiverId) continue;
                if (!TryFindPlayer(engine, receiverId, out FootballerState? receiver) || receiver is null) continue;
                if (MathF.Abs(receiver.Position.Z - contact.BallPosition.Z) < TeamCallPlanner.SwitchMinLateralMeters)
                    continue;
                seedExecuted++;
            }
        }

        var analytics = engine.Analytics;
        totals.Ticks += engine.CurrentTick;
        totals.PassesAttempted += analytics.HomePassesAttempted + analytics.AwayPassesAttempted;
        totals.PassesCompleted += analytics.HomePassesCompleted + analytics.AwayPassesCompleted;
        totals.Shots += analytics.HomeShots + analytics.AwayShots;
        totals.CarrierDecisions += seedCarrierDecisions;
        totals.RecognizedDecisions += seedRecognized;
        totals.ChosenSwitchPasses += seedChosen;
        totals.ExecutedSwitchPasses += seedExecuted;

        bool completed = engine.Rules.Phase == MatchPhase.FullTime;
        if (completed) totals.Matches++;

        line = $"{engine.CurrentTick} ticks, score {analytics.HomeGoals}-{analytics.AwayGoals}, passes " +
               $"{analytics.HomePassesAttempted}/{analytics.AwayPassesAttempted} attempted, shots " +
               $"{analytics.HomeShots}/{analytics.AwayShots}, carrier decisions {seedCarrierDecisions}, " +
               $"recognized {seedRecognized}, switch passes chosen {seedChosen} / executed {seedExecuted}";
        return completed;
    }

    /// <summary>The believed entity for one player id in an observation, or false when he is not in the picture.</summary>
    private static bool TryFindVisible(
        FootballerObservation observation,
        int playerId,
        out PerceivedEntity entity)
    {
        for (int index = 0; index < observation.VisiblePlayers.Count; index++)
        {
            if (observation.VisiblePlayers[index].PlayerId != playerId) continue;
            entity = observation.VisiblePlayers[index];
            return true;
        }

        entity = default;
        return false;
    }

    /// <summary>The authoritative player state for one id, or false when the match has no such player.</summary>
    private static bool TryFindPlayer(MatchSimulationEngine engine, int playerId, out FootballerState? player)
    {
        IReadOnlyList<FootballerState> players = engine.Players;
        for (int index = 0; index < players.Count; index++)
        {
            if (players[index].Id != playerId) continue;
            player = players[index];
            return true;
        }

        player = null;
        return false;
    }

    /// <summary>
    /// A8.4 evidence: <b>short trap contracts</b>, measured as a same-seed A/B between the default build and the
    /// build with <see cref="AiRuntimeConfig.EnableTrapContracts"/> off.
    ///
    /// The off run is the version-49 build exactly, so every difference the columns show is the trap mechanism
    /// and nothing else: both builds offer the same candidates, price them with the same models and execute them
    /// through the same contact layer. The on build names a presser, a screener and the allocator's cover in a
    /// short contract, gives the screener one bounded preference on the same screen act and gives the presser
    /// A6.2's angled point — no candidate, reach, sight or contact is added.
    ///
    /// What the columns are, and the consumer each one proves is live:
    /// <list type="bullet">
    /// <item><b>traps raised</b> - live contracts accepted on the board: zero in the off build by construction,
    /// which is the trap's neutrality proof;</item>
    /// <item><b>trap ticks</b> - decision ticks a trap was live (the exposure the mechanism actually had);</item>
    /// <item><b>won / escaped / loose / expired</b> - the lifecycle endings, from the board's own counters:
    /// the exit gate needs a trap that can be escaped, and the recovery counter proves the side re-forms after
    /// a failed one;</item>
    /// <item><b>screener/presser/cover decisions</b> - participant decisions made with the trap's role, and how
    /// many of the screener's were the Screen act: the exit gate's "pressure, screening, cover" reaching the
    /// live controllers;</item>
    /// <item><b>passes, shots, ticks</b> - the aggregate match the traps ran in, so the two worlds are compared
    /// rather than only their trap tables.</item>
    /// </list>
    ///
    /// The verdict does not require the aggregate match to be "better" (A9 owns tuning); it requires both
    /// builds to complete every seed, the on build to run traps with both a win and an escape, the screener to
    /// actually screen, and the off build to raise none — single-fixture inversions are expected, as with every
    /// A8 probe.
    /// </summary>
    private static bool RunTrapEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 3;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 600f;

        Console.WriteLine($"=== A8.4 short-trap evidence: same-seed A/B, {seedCount} seeds x " +
                          $"{halfSeconds * 2f:F0} s -- traps on vs off ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine("Trap model         : from the defending team's shared picture (own exact positions, its");
        Console.WriteLine("                     belief of the carrier, the elected presser/second man and the allocator's");
        Console.WriteLine("                     cover), a carrier pinned to a touchline is trapped for 1.5 s by three named");
        Console.WriteLine("                     players: the presser takes A6.2's angled point, the screener (a shape-duty");
        Console.WriteLine("                     man) gets one bounded preference on the existing Screen act, and the");
        Console.WriteLine("                     allocator's cover stays behind the press. A trap ends once - won, escaped,");
        Console.WriteLine("                     loose, expired, presser/cover lost, participant removed or reset - and a");
        Console.WriteLine("                     failed trap puts the side into a 0.5 s recovery before it re-commits.");
        Console.WriteLine($"Traps ON           : {new AiRuntimeConfig { EnableTrapContracts = true }.Describe()}");
        Console.WriteLine($"Traps OFF          : {new AiRuntimeConfig { EnableTrapContracts = false }.Describe()}");
        Console.WriteLine();

        var on = new TrapEvidenceTotals();
        var off = new TrapEvidenceTotals();
        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            bool completedOn = RunTrapMatch(seed, halfSeconds, traps: true, on, out string onLine);
            bool completedOff = RunTrapMatch(seed, halfSeconds, traps: false, off, out string offLine);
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

        Console.WriteLine($"{"metric",-34}{"ON",12}{"OFF",12}{"DELTA",12}");
        Console.WriteLine($"{"completed matches",-34}{on.Matches,12}{off.Matches,12}{on.Matches - off.Matches,12}");
        Console.WriteLine($"{"live ticks",-34}{on.Ticks,12}{off.Ticks,12}{on.Ticks - off.Ticks,12}");
        Console.WriteLine($"{"passes attempted",-34}{on.PassesAttempted,12}{off.PassesAttempted,12}{on.PassesAttempted - off.PassesAttempted,12}");
        Console.WriteLine($"{"passes completed",-34}{on.PassesCompleted,12}{off.PassesCompleted,12}{on.PassesCompleted - off.PassesCompleted,12}");
        Console.WriteLine($"{"shots",-34}{on.Shots,12}{off.Shots,12}{on.Shots - off.Shots,12}");
        Console.WriteLine($"{"traps raised",-34}{on.Raised,12}{off.Raised,12}{on.Raised - off.Raised,12}");
        Console.WriteLine($"{"trap ticks",-34}{on.TrapTicks,12}{off.TrapTicks,12}{on.TrapTicks - off.TrapTicks,12}");
        Console.WriteLine($"{"traps won",-34}{on.Won,12}{off.Won,12}{on.Won - off.Won,12}");
        Console.WriteLine($"{"traps escaped",-34}{on.Escaped,12}{off.Escaped,12}{on.Escaped - off.Escaped,12}");
        Console.WriteLine($"{"traps loose",-34}{on.Loose,12}{off.Loose,12}{on.Loose - off.Loose,12}");
        Console.WriteLine($"{"traps expired",-34}{on.Expired,12}{off.Expired,12}{on.Expired - off.Expired,12}");
        Console.WriteLine($"{"traps presser-lost",-34}{on.PresserLost,12}{off.PresserLost,12}{on.PresserLost - off.PresserLost,12}");
        Console.WriteLine($"{"traps cover-lost",-34}{on.CoverLost,12}{off.CoverLost,12}{on.CoverLost - off.CoverLost,12}");
        Console.WriteLine($"{"recovery-blocked raises",-34}{on.RecoveryBlocked,12}{off.RecoveryBlocked,12}{on.RecoveryBlocked - off.RecoveryBlocked,12}");
        Console.WriteLine($"{"screener decisions",-34}{on.ScreenerDecisions,12}{off.ScreenerDecisions,12}{on.ScreenerDecisions - off.ScreenerDecisions,12}");
        Console.WriteLine($"{"screener chose Screen",-34}{on.ScreenChosen,12}{off.ScreenChosen,12}{on.ScreenChosen - off.ScreenChosen,12}");
        Console.WriteLine($"{"presser decisions",-34}{on.PresserDecisions,12}{off.PresserDecisions,12}{on.PresserDecisions - off.PresserDecisions,12}");
        Console.WriteLine($"{"cover decisions",-34}{on.CoverDecisions,12}{off.CoverDecisions,12}{on.CoverDecisions - off.CoverDecisions,12}");

        bool completeBoth = on.Matches == seedCount && off.Matches == seedCount;
        bool trapsLive = on.Raised > 0 && on.TrapTicks > 0;
        bool rolesReach = on.ScreenerDecisions > 0 && on.ScreenChosen > 0 && on.PresserDecisions > 0 &&
                          on.CoverDecisions > 0;
        bool bothOutcomes = on.Won > 0 && on.Escaped > 0;
        bool neutralOff = off.Raised == 0 && off.TrapTicks == 0 && off.ScreenerDecisions == 0 &&
                          off.PresserDecisions == 0 && off.CoverDecisions == 0;
        bool ok = completeBoth && trapsLive && rolesReach && bothOutcomes && neutralOff;

        Console.WriteLine();
        Console.WriteLine(ok
            ? "RESULT: PASS -- the trap build raises traps that are won and escaped, the named roles reach the" +
              " controllers, and the version-49 build raises none; both finished every seed"
            : "RESULT: FAIL -- incomplete matches, no live trap, a role that never reached a controller, no" +
              " won-and-escaped trap pair, or the trap did not neutralize with the feature off");
        return ok;
    }

    /// <summary>One A8.4 probe variant's accumulators.</summary>
    private sealed class TrapEvidenceTotals
    {
        public int Matches;
        public long Ticks;
        public long PassesAttempted;
        public long PassesCompleted;
        public long Shots;
        public long Raised;
        public long TrapTicks;
        public long Won;
        public long Escaped;
        public long Loose;
        public long Expired;
        public long PresserLost;
        public long CoverLost;
        public long RecoveryBlocked;
        public long ScreenerDecisions;
        public long ScreenChosen;
        public long PresserDecisions;
        public long CoverDecisions;
    }

    /// <summary>Runs one A8.4 probe match and folds it into <paramref name="totals"/>.</summary>
    private static bool RunTrapMatch(
        ulong seed,
        float halfSeconds,
        bool traps,
        TrapEvidenceTotals totals,
        out string line)
    {
        var ai = new AiRuntimeConfig { EnableTrapContracts = traps };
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

        long seedTrapTicks = 0;
        long seedScreener = 0;
        long seedScreenChosen = 0;
        long seedPresser = 0;
        long seedCover = 0;

        while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
        {
            engine.StepTick();

            if (engine.Communication.Traps.LiveCount(engine.CurrentTick) > 0) seedTrapTicks++;

            // The participants' decisions this tick, from their own observations: the role they were given and
            // the action they chose. This is what proves the contract reached the live controllers.
            foreach (FootballerState player in engine.Players)
            {
                if (!player.IsActiveOnPitch) continue;
                FootballerObservation? observation = engine.GetLastObservation(player.Id);
                if (observation is null || !observation.Trap.IsActive) continue;
                if (engine.GetController(player.Id) is not TacticalUtilityAiController controller) continue;

                if (observation.Trap.IsScreener)
                {
                    seedScreener++;
                    if (controller.LastSelected.ActionName == "ScreenThePass") seedScreenChosen++;
                }
                else if (observation.Trap.IsPresser)
                {
                    seedPresser++;
                }
                else if (observation.Trap.IsCover)
                {
                    seedCover++;
                }
            }
        }

        TrapCoordinator board = engine.Communication.Traps;
        var analytics = engine.Analytics;
        totals.Ticks += engine.CurrentTick;
        totals.PassesAttempted += analytics.HomePassesAttempted + analytics.AwayPassesAttempted;
        totals.PassesCompleted += analytics.HomePassesCompleted + analytics.AwayPassesCompleted;
        totals.Shots += analytics.HomeShots + analytics.AwayShots;
        totals.Raised += board.RaisedCount;
        totals.TrapTicks += seedTrapTicks;
        totals.Won += board.CountOfEnd(TrapEndReason.Won);
        totals.Escaped += board.CountOfEnd(TrapEndReason.Escaped);
        totals.Loose += board.CountOfEnd(TrapEndReason.Loose);
        totals.Expired += board.CountOfEnd(TrapEndReason.Expired);
        totals.PresserLost += board.CountOfEnd(TrapEndReason.PresserLost);
        totals.CoverLost += board.CountOfEnd(TrapEndReason.CoverLost);
        totals.RecoveryBlocked += board.RecoveryBlockedCount;
        totals.ScreenerDecisions += seedScreener;
        totals.ScreenChosen += seedScreenChosen;
        totals.PresserDecisions += seedPresser;
        totals.CoverDecisions += seedCover;

        bool completed = engine.Rules.Phase == MatchPhase.FullTime;
        if (completed) totals.Matches++;

        line = $"{engine.CurrentTick} ticks, score {analytics.HomeGoals}-{analytics.AwayGoals}, passes " +
               $"{analytics.HomePassesAttempted}/{analytics.AwayPassesAttempted} attempted, shots " +
               $"{analytics.HomeShots}/{analytics.AwayShots}, traps raised {board.RaisedCount} " +
               $"(won {board.CountOfEnd(TrapEndReason.Won)}, escaped {board.CountOfEnd(TrapEndReason.Escaped)}, " +
               $"loose {board.CountOfEnd(TrapEndReason.Loose)}, expired {board.CountOfEnd(TrapEndReason.Expired)}, " +
               $"presser-lost {board.CountOfEnd(TrapEndReason.PresserLost)}, " +
               $"cover-lost {board.CountOfEnd(TrapEndReason.CoverLost)}), trap ticks {seedTrapTicks}, " +
               $"roles S{seedScreener}/P{seedPresser}/C{seedCover}, screens chosen {seedScreenChosen}";
        return completed;
    }

    // ---------------------------------------------------------------------------------------------
    // A8.5 -- the small library of legal restart routines.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Same-seed A/B evidence for A8.5's restart routines: every restart the match awards is played by the
    /// routine the restarting team elected (short to the support, or delivered to the target) in the ON build, and
    /// by the taker's own pre-A8.5 heuristic in the OFF build. The probe reports the routine census (kind, option,
    /// ending), how often the taker actually played the named receiver, the restarts awarded, and the ordinary
    /// match totals so the effect is readable rather than asserted.
    /// </summary>
    private static bool RunRestartEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 3;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 600f;

        Console.WriteLine($"=== A8.5 restart-routine evidence: same-seed A/B, {seedCount} seeds x " +
                          $"{halfSeconds * 2f:F0} s -- routines on vs off ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine("Routine model      : while the rules engine has a restart armed, the restarting team");
        Console.WriteLine("                     elects one routine from a two-option lawful menu - the SHORT option to");
        Console.WriteLine("                     the support player's feet, or DELIVER to a target further up - with the");
        Console.WriteLine("                     support and the target named as roles. The choice is a bounded weight");
        Console.WriteLine("                     (space, shortness, progression) plus the profile's own directness (A6.5b's");
        Console.WriteLine("                     short-distribution preference for a goal kick). Law 11 is the gate: for the");
        Console.WriteLine("                     restarts that are not offside-exempt (kick-off, free kick, indirect free");
        Console.WriteLine("                     kick) a receiver must be onside by the believed line every pass keeps.");
        Console.WriteLine("                     The rules engine keeps placement, taker and restart state; the taker still");
        Console.WriteLine("                     plans the delivery (A4.9) and falls back to his own heuristic if the named");
        Console.WriteLine("                     receiver cannot be delivered to. The routine ends once - taken, stolen,");
        Console.WriteLine("                     replaced, expired, taker/participant lost or reset - so it never survives");
        Console.WriteLine("                     into unrelated possession.");
        Console.WriteLine($"Routines ON        : {new AiRuntimeConfig { EnableRestartRoutines = true }.Describe()}");
        Console.WriteLine($"Routines OFF       : {new AiRuntimeConfig { EnableRestartRoutines = false }.Describe()}");
        Console.WriteLine();

        var on = new RestartEvidenceTotals();
        var off = new RestartEvidenceTotals();
        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            bool completedOn = RunRestartMatch(seed, halfSeconds, routines: true, on, out string onLine);
            bool completedOff = RunRestartMatch(seed, halfSeconds, routines: false, off, out string offLine);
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

        Console.WriteLine($"{"metric",-34}{"ON",12}{"OFF",12}{"DELTA",12}");
        Console.WriteLine($"{"completed matches",-34}{on.Matches,12}{off.Matches,12}{on.Matches - off.Matches,12}");
        Console.WriteLine($"{"live ticks",-34}{on.Ticks,12}{off.Ticks,12}{on.Ticks - off.Ticks,12}");
        Console.WriteLine($"{"restart events logged",-34}{on.Restarts,12}{off.Restarts,12}{on.Restarts - off.Restarts,12}");
        Console.WriteLine($"{"routines raised",-34}{on.Raised,12}{off.Raised,12}{on.Raised - off.Raised,12}");
        Console.WriteLine($"{"routine ticks",-34}{on.RoutineTicks,12}{off.RoutineTicks,12}{on.RoutineTicks - off.RoutineTicks,12}");
        Console.WriteLine($"{"  kickoff",-34}{on.Kickoff,12}{off.Kickoff,12}{on.Kickoff - off.Kickoff,12}");
        Console.WriteLine($"{"  throw-in",-34}{on.ThrowIn,12}{off.ThrowIn,12}{on.ThrowIn - off.ThrowIn,12}");
        Console.WriteLine($"{"  goal kick",-34}{on.GoalKick,12}{off.GoalKick,12}{on.GoalKick - off.GoalKick,12}");
        Console.WriteLine($"{"  corner",-34}{on.Corner,12}{off.Corner,12}{on.Corner - off.Corner,12}");
        Console.WriteLine($"{"  free kick",-34}{on.FreeKick,12}{off.FreeKick,12}{on.FreeKick - off.FreeKick,12}");
        Console.WriteLine($"{"  indirect free kick",-34}{on.IndirectFreeKick,12}{off.IndirectFreeKick,12}{on.IndirectFreeKick - off.IndirectFreeKick,12}");
        Console.WriteLine($"{"  option Short",-34}{on.Short,12}{off.Short,12}{on.Short - off.Short,12}");
        Console.WriteLine($"{"  option Deliver",-34}{on.Deliver,12}{off.Deliver,12}{on.Deliver - off.Deliver,12}");
        Console.WriteLine($"{"routines taken",-34}{on.Taken,12}{off.Taken,12}{on.Taken - off.Taken,12}");
        Console.WriteLine($"{"routines stolen",-34}{on.Stolen,12}{off.Stolen,12}{on.Stolen - off.Stolen,12}");
        Console.WriteLine($"{"routines replaced",-34}{on.Replaced,12}{off.Replaced,12}{on.Replaced - off.Replaced,12}");
        Console.WriteLine($"{"routines expired",-34}{on.Expired,12}{off.Expired,12}{on.Expired - off.Expired,12}");
        Console.WriteLine($"{"taker decisions",-34}{on.TakerDecisions,12}{off.TakerDecisions,12}{on.TakerDecisions - off.TakerDecisions,12}");
        Console.WriteLine($"{"taker played the receiver",-34}{on.TakerApplied,12}{off.TakerApplied,12}{on.TakerApplied - off.TakerApplied,12}");
        Console.WriteLine($"{"goal-kick keeper decisions",-34}{on.GoalKickDecisions,12}{off.GoalKickDecisions,12}{on.GoalKickDecisions - off.GoalKickDecisions,12}");
        Console.WriteLine($"{"goal-kick keeper played it",-34}{on.GoalKickApplied,12}{off.GoalKickApplied,12}{on.GoalKickApplied - off.GoalKickApplied,12}");
        Console.WriteLine($"{"passes attempted",-34}{on.PassesAttempted,12}{off.PassesAttempted,12}{on.PassesAttempted - off.PassesAttempted,12}");
        Console.WriteLine($"{"passes completed",-34}{on.PassesCompleted,12}{off.PassesCompleted,12}{on.PassesCompleted - off.PassesCompleted,12}");
        Console.WriteLine($"{"shots",-34}{on.Shots,12}{off.Shots,12}{on.Shots - off.Shots,12}");
        Console.WriteLine($"{"offside offences",-34}{on.Offside,12}{off.Offside,12}{on.Offside - off.Offside,12}");

        bool completeBoth = on.Matches == seedCount && off.Matches == seedCount;
        bool routinesLive = on.Raised > 0 && on.Taken > 0 && on.RoutineTicks > 0;
        bool takerReached = on.TakerDecisions > 0 && on.TakerApplied > 0;
        bool neutralOff = off.Raised == 0 && off.RoutineTicks == 0 && off.TakerDecisions == 0 &&
                          off.GoalKickDecisions == 0;
        bool ok = completeBoth && routinesLive && takerReached && neutralOff;

        Console.WriteLine();
        Console.WriteLine(ok
            ? "RESULT: PASS -- the routine build raises and takes routines for every restart the match awards," +
              " the taker plays the receiver the routine named, and the version-50 build raises none; both" +
              " finished every seed"
            : "RESULT: FAIL -- incomplete matches, no routine raised or taken, a taker that never played the" +
              " routine's receiver, or the routine did not neutralize with the feature off");
        return ok;
    }

    /// <summary>One A8.5 probe variant's accumulators.</summary>
    private sealed class RestartEvidenceTotals
    {
        public int Matches;
        public long Ticks;
        public long Restarts;
        public long Raised;
        public long RoutineTicks;
        public long Kickoff;
        public long ThrowIn;
        public long GoalKick;
        public long Corner;
        public long FreeKick;
        public long IndirectFreeKick;
        public long Short;
        public long Deliver;
        public long Taken;
        public long Stolen;
        public long Replaced;
        public long Expired;
        public long TakerDecisions;
        public long TakerApplied;
        public long GoalKickDecisions;
        public long GoalKickApplied;
        public long PassesAttempted;
        public long PassesCompleted;
        public long Shots;
        public long Offside;
    }

    /// <summary>Runs one A8.5 probe match and folds it into <paramref name="totals"/>.</summary>
    private static bool RunRestartMatch(
        ulong seed,
        float halfSeconds,
        bool routines,
        RestartEvidenceTotals totals,
        out string line)
    {
        var ai = new AiRuntimeConfig { EnableRestartRoutines = routines };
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

        long seedRoutineTicks = 0;
        long seedKickoff = 0;
        long seedThrowIn = 0;
        long seedGoalKick = 0;
        long seedCorner = 0;
        long seedFreeKick = 0;
        long seedIndirectFreeKick = 0;
        long seedShort = 0;
        long seedDeliver = 0;
        long seedTakerDecisions = 0;
        long seedTakerApplied = 0;
        long seedGoalKickDecisions = 0;
        long seedGoalKickApplied = 0;
        int lastRoutineId = 0;

        while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
        {
            engine.StepTick();

            RestartCoordinator board = engine.Communication.Restarts;
            if (board.TryGetLive(engine.CurrentTick, out RestartRoutine routine))
            {
                seedRoutineTicks++;

                // Count each routine once, by the kind and option it was raised with.
                if (routine.RoutineId != lastRoutineId)
                {
                    lastRoutineId = routine.RoutineId;
                    switch (routine.Kind)
                    {
                        case RestartKind.Kickoff: seedKickoff++; break;
                        case RestartKind.ThrowIn: seedThrowIn++; break;
                        case RestartKind.GoalKick: seedGoalKick++; break;
                        case RestartKind.CornerKick: seedCorner++; break;
                        case RestartKind.FreeKick: seedFreeKick++; break;
                        case RestartKind.IndirectFreeKick: seedIndirectFreeKick++; break;
                    }

                    if (routine.Option == RestartOption.Short) seedShort++;
                    else if (routine.Option == RestartOption.Deliver) seedDeliver++;
                }
            }

            // Did the participant actually play what the routine asked? Read from the observation the decision
            // used and the command it produced, so this cannot be a board-only claim.
            foreach (FootballerState player in engine.Players)
            {
                if (!player.IsActiveOnPitch) continue;
                FootballerObservation? observation = engine.GetLastObservation(player.Id);
                if (observation is null || !observation.Routine.IsTaker) continue;

                if (engine.GetController(player.Id) is TacticalUtilityAiController controller)
                {
                    seedTakerDecisions++;
                    if (player.LastCommand.IntendedReceiverId == observation.Routine.ReceiverId)
                        seedTakerApplied++;
                }
                else if (engine.GetController(player.Id) is GoalkeeperController keeper)
                {
                    seedGoalKickDecisions++;
                    if (keeper.LastDistribution.Kind != GoalkeeperDistributionKind.None &&
                        keeper.LastDistribution.ReceiverId == observation.Routine.ReceiverId)
                    {
                        seedGoalKickApplied++;
                    }
                }
            }
        }

        RestartCoordinator routinesBoard = engine.Communication.Restarts;
        var analytics = engine.Analytics;
        totals.Ticks += engine.CurrentTick;
        totals.Restarts += engine.Rules.Events.Count(e => IsRestartEvent(e.EventType));
        totals.Raised += routinesBoard.RaisedCount;
        totals.RoutineTicks += seedRoutineTicks;
        totals.Kickoff += seedKickoff;
        totals.ThrowIn += seedThrowIn;
        totals.GoalKick += seedGoalKick;
        totals.Corner += seedCorner;
        totals.FreeKick += seedFreeKick;
        totals.IndirectFreeKick += seedIndirectFreeKick;
        totals.Short += seedShort;
        totals.Deliver += seedDeliver;
        totals.Taken += routinesBoard.CountOfEnd(RestartEndReason.Taken);
        totals.Stolen += routinesBoard.CountOfEnd(RestartEndReason.Stolen);
        totals.Replaced += routinesBoard.CountOfEnd(RestartEndReason.Replaced);
        totals.Expired += routinesBoard.CountOfEnd(RestartEndReason.Expired);
        totals.TakerDecisions += seedTakerDecisions;
        totals.TakerApplied += seedTakerApplied;
        totals.GoalKickDecisions += seedGoalKickDecisions;
        totals.GoalKickApplied += seedGoalKickApplied;
        totals.PassesAttempted += analytics.HomePassesAttempted + analytics.AwayPassesAttempted;
        totals.PassesCompleted += analytics.HomePassesCompleted + analytics.AwayPassesCompleted;
        totals.Shots += analytics.HomeShots + analytics.AwayShots;
        totals.Offside += engine.Rules.Events.Count(e => e.Details.Contains("Offside against"));

        bool completed = engine.Rules.Phase == MatchPhase.FullTime;
        if (completed) totals.Matches++;

        line = $"{engine.CurrentTick} ticks, score {analytics.HomeGoals}-{analytics.AwayGoals}, passes " +
               $"{analytics.HomePassesAttempted}/{analytics.AwayPassesAttempted} attempted, shots " +
               $"{analytics.HomeShots}/{analytics.AwayShots}, " +
               $"restart events {engine.Rules.Events.Count(e => IsRestartEvent(e.EventType))}, " +
               $"routines {routinesBoard.RaisedCount} " +
               $"(K{seedKickoff}/T{seedThrowIn}/G{seedGoalKick}/C{seedCorner}/F{seedFreeKick}/I{seedIndirectFreeKick}," +
               $" short {seedShort}/deliver {seedDeliver}, taken {routinesBoard.CountOfEnd(RestartEndReason.Taken)}, " +
               $"stolen {routinesBoard.CountOfEnd(RestartEndReason.Stolen)}, " +
               $"replaced {routinesBoard.CountOfEnd(RestartEndReason.Replaced)}), taker played the receiver " +
               $"{seedTakerApplied}/{seedTakerDecisions}, goal-kick keeper played it {seedGoalKickApplied}/{seedGoalKickDecisions}";
        return completed;
    }

    /// <summary>True for the rules events that award one of the restarts A8.5 has a routine for.</summary>
    private static bool IsRestartEvent(string eventType) => eventType is
        "Kickoff" or "ThrowIn" or "GoalKick" or "CornerKick" or "FreeKick";
}
