using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using FootballSim;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Rules;
using FootballSim.Tactics;

namespace FootballSim.Headless;

public static partial class Program
{
    /// <summary>
    /// Stage SP7 headless audit probe (--setpieces [seeds=1] [halfSeconds=2700]):
    /// runs 11v11 matches in <see cref="StoppageTransitionMode.RealTimeSkippable"/> and reports
    /// throw-in accuracy/interceptions, corner delivery mix &amp; dribble violations, free-kick wall
    /// formation &amp; direct shots, goal-kick short/long split, and TransitionJog / deadlock health.
    /// </summary>
    private static bool RunSetPiecesProbe(string[] args)
    {
        int seeds = args.Length > 1 && int.TryParse(args[1], out int s) && s > 0 ? s : 3;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float h) && h >= 60f ? h : 300f;

        Console.WriteLine($"=== SP7 Set-Pieces Audit Probe ({SimulationVersion.Tag}) ===");
        Console.WriteLine($"Matches: {seeds} x 11v11, HalfDuration: {halfSeconds:0}s (full {halfSeconds * 2f / 60f:0.0} min), Mode: RealTimeSkippable");

        int totalThrowIns = 0;
        int throwInLegalThrows = 0;
        int throwInCompleted = 0;
        int throwInImmediateOppIntercept = 0;

        int totalCorners = 0;
        int cornerCrosses = 0;
        int cornerShortPasses = 0;
        int cornerDribbleViolations = 0;

        int totalFreeKicks = 0;
        int shootingRangeFreeKicks = 0;
        int shootingRangeWithWall = 0;
        int freeKickDirectShots = 0;

        int totalGoalKicks = 0;
        int goalKickShort = 0;
        int goalKickLong = 0;

        int totalPenalties = 0;
        int totalGoals = 0;
        int transitionJogCount = 0;
        double transitionJogTotalSeconds = 0.0;
        int totalTimeoutCuts = 0;
        int completedMatches = 0;

        var sw = Stopwatch.StartNew();

        for (int seedIndex = 0; seedIndex < seeds; seedIndex++)
        {
            ulong seed = 7001UL + (ulong)(seedIndex * 97);
            var config = new PreMatchConfig
            {
                Seed = seed,
                HalfDurationSeconds = halfSeconds,
                StoppageTransitionMode = StoppageTransitionMode.RealTimeSkippable
            };

            MatchSimulationEngine engine = new(config);

            // Allow generous wall-clock budget for real-time stoppage jogs.
            int maxTicks = (int)MathF.Ceiling(halfSeconds * 2.8f / SimConstants.FixedDeltaTime) + 18000;

            StoppageSubPhase prevSubPhase = engine.Rules.SubPhase;
            RestartKind prevRestart = engine.Rules.ActiveRestart;
            TeamId prevRestartTeam = engine.Rules.RestartTeam;
            Vector3 prevRestartSpot = engine.Rules.RestartSpot;
            int? prevTakerId = engine.Rules.DesignatedSetPieceTakerId;
            int prevCutCount = engine.Rules.StoppageTransitionCutCount;

            int jogStartTick = -1;
            bool wallObservedThisRestart = false;

            // Track pending throw-in outcome (within 5 seconds of release).
            bool trackingThrowOutcome = false;
            TeamId throwTeam = TeamId.Home;
            int throwTakerId = -1;
            int throwReleaseTick = -1;

            int ticks = 0;
            while (engine.Rules.Phase != MatchPhase.FullTime && ticks < maxTicks)
            {
                engine.StepTick();
                ticks++;

                MatchRulesEngine rules = engine.Rules;
                StoppageSubPhase subPhase = rules.SubPhase;
                RestartKind activeRestart = rules.ActiveRestart;

                if (rules.StoppageTransitionCutCount > prevCutCount)
                {
                    totalTimeoutCuts += rules.StoppageTransitionCutCount - prevCutCount;
                    prevCutCount = rules.StoppageTransitionCutCount;
                }

                // Track TransitionJog entry/exit duration.
                if (subPhase == StoppageSubPhase.TransitionJog && prevSubPhase != StoppageSubPhase.TransitionJog)
                {
                    jogStartTick = ticks;
                }
                else if (subPhase != StoppageSubPhase.TransitionJog && prevSubPhase == StoppageSubPhase.TransitionJog && jogStartTick >= 0)
                {
                    transitionJogCount++;
                    transitionJogTotalSeconds += (ticks - jogStartTick) * SimConstants.FixedDeltaTime;
                    jogStartTick = -1;
                }

                // Track defensive wall presence during shooting-range free kicks.
                if (subPhase is StoppageSubPhase.Ready or StoppageSubPhase.RunUp
                    && activeRestart is RestartKind.FreeKick or RestartKind.IndirectFreeKick
                    && !wallObservedThisRestart)
                {
                    for (int i = 0; i < engine.Players.Count; i++)
                    {
                        FootballerObservation? obs = engine.GetLastObservation(engine.Players[i].Id);
                        if (obs is { TacticalJob: TacticalJob.SetPieceWall })
                        {
                            wallObservedThisRestart = true;
                            break;
                        }
                    }
                }

                // Detect restart execution edge: Ready/RunUp -> None.
                if (prevSubPhase is StoppageSubPhase.Ready or StoppageSubPhase.RunUp
                    && subPhase == StoppageSubPhase.None
                    && prevRestart != RestartKind.None)
                {
                    BallContactEvent? execContact = FindExecutionContact(engine.ContactLog, engine.CurrentTick, prevTakerId);
                    KickIntentType intent = execContact?.Intent ?? KickIntentType.None;

                    switch (prevRestart)
                    {
                        case RestartKind.ThrowIn:
                            totalThrowIns++;
                            if (intent == KickIntentType.ThrowIn) throwInLegalThrows++;
                            trackingThrowOutcome = true;
                            throwTeam = prevRestartTeam;
                            throwTakerId = prevTakerId ?? -1;
                            throwReleaseTick = ticks;
                            break;

                        case RestartKind.CornerKick:
                            totalCorners++;
                            if (execContact is null || intent == KickIntentType.None)
                                cornerDribbleViolations++;
                            else if (intent is KickIntentType.Cross or KickIntentType.LoftedPass or KickIntentType.LobbedThroughPass)
                                cornerCrosses++;
                            else if (intent is KickIntentType.GroundPass or KickIntentType.DrivenPass or KickIntentType.ThroughPass)
                                cornerShortPasses++;
                            break;

                        case RestartKind.FreeKick:
                        case RestartKind.IndirectFreeKick:
                            totalFreeKicks++;
                            float homeDirX = rules.GetHomeAttackDirectionX();
                            float fkAttackDirX = prevRestartTeam == TeamId.Home ? homeDirX : -homeDirX;
                            float oppGoalX = fkAttackDirX * engine.Pitch.HalfLength;
                            float distToGoal = MathF.Sqrt(
                                (oppGoalX - prevRestartSpot.X) * (oppGoalX - prevRestartSpot.X)
                                + prevRestartSpot.Z * prevRestartSpot.Z);
                            if (distToGoal <= 30f)
                            {
                                shootingRangeFreeKicks++;
                                if (wallObservedThisRestart) shootingRangeWithWall++;
                            }
                            if (intent is KickIntentType.Shot or KickIntentType.CurledShot or KickIntentType.ChipShot or KickIntentType.TrivelaShot)
                                freeKickDirectShots++;
                            break;

                        case RestartKind.GoalKick:
                            totalGoalKicks++;
                            if (intent is KickIntentType.GroundPass or KickIntentType.DrivenPass)
                                goalKickShort++;
                            else
                                goalKickLong++;
                            break;

                        case RestartKind.PenaltyKick:
                            totalPenalties++;
                            break;
                    }

                    wallObservedThisRestart = false;
                }

                // Resolve pending throw-in reception / immediate interception.
                if (trackingThrowOutcome)
                {
                    int elapsed = ticks - throwReleaseTick;
                    if (elapsed > 300 || subPhase != StoppageSubPhase.None)
                    {
                        trackingThrowOutcome = false;
                    }
                    else
                    {
                        IReadOnlyList<BallContactEvent> contacts = engine.ContactLog;
                        int currentTick = engine.CurrentTick;
                        for (int i = contacts.Count - 1; i >= 0; i--)
                        {
                            BallContactEvent c = contacts[i];
                            if (c.Tick < currentTick) break;
                            if (c.Tick != currentTick || c.PlayerId == throwTakerId) continue;
                            if (c.Team == throwTeam)
                            {
                                throwInCompleted++;
                            }
                            else if (elapsed <= 120)
                            {
                                throwInImmediateOppIntercept++;
                            }
                            trackingThrowOutcome = false;
                            break;
                        }
                    }
                }

                prevSubPhase = subPhase;
                prevRestart = activeRestart;
                prevRestartTeam = rules.RestartTeam;
                prevRestartSpot = rules.RestartSpot;
                prevTakerId = rules.DesignatedSetPieceTakerId;
            }

            bool finished = engine.Rules.Phase == MatchPhase.FullTime;
            if (finished) completedMatches++;
            totalGoals += engine.Rules.HomeScore + engine.Rules.AwayScore;
            Console.WriteLine(
                $"  Seed {seed}: {(finished ? "FULL-TIME" : "STALLED")} " +
                $"score={engine.Rules.HomeScore}-{engine.Rules.AwayScore} ticks={ticks}");
        }

        sw.Stop();

        double throwLegalPct = totalThrowIns > 0 ? 100.0 * throwInLegalThrows / totalThrowIns : 100.0;
        double throwCompPct = totalThrowIns > 0 ? 100.0 * throwInCompleted / totalThrowIns : 100.0;
        double throwOppErrPct = totalThrowIns > 0 ? 100.0 * throwInImmediateOppIntercept / totalThrowIns : 0.0;

        double cornerCrossPct = totalCorners > 0 ? 100.0 * cornerCrosses / totalCorners : 0.0;
        double cornerShortPct = totalCorners > 0 ? 100.0 * cornerShortPasses / totalCorners : 0.0;

        double wallPct = shootingRangeFreeKicks > 0 ? 100.0 * shootingRangeWithWall / shootingRangeFreeKicks : 100.0;
        double gkShortPct = totalGoalKicks > 0 ? 100.0 * goalKickShort / totalGoalKicks : 0.0;
        double avgJogSec = transitionJogCount > 0 ? transitionJogTotalSeconds / transitionJogCount : 0.0;

        Console.WriteLine();
        Console.WriteLine($"Completed matches:         {completedMatches}/{seeds} (goals={totalGoals}, elapsed={sw.Elapsed.TotalSeconds:F2}s)");
        Console.WriteLine($"Throw-ins:                 {totalThrowIns} | overhead-throw={throwLegalPct:F1}% | completed={throwCompPct:F1}% | immediate-opp-int={throwOppErrPct:F1}%");
        Console.WriteLine($"Corners:                   {totalCorners} | cross={cornerCrossPct:F1}% | short={cornerShortPct:F1}% | dribble-violations={cornerDribbleViolations}");
        Console.WriteLine($"Free kicks:                {totalFreeKicks} | <=30m={shootingRangeFreeKicks} | wall-formed={wallPct:F1}% | direct-shots={freeKickDirectShots}");
        Console.WriteLine($"Goal kicks:                {totalGoalKicks} | short={goalKickShort} ({gkShortPct:F1}%) | long={goalKickLong}");
        Console.WriteLine($"Penalties:                 {totalPenalties}");
        Console.WriteLine($"TransitionJog:             {transitionJogCount} jogs | avg={avgJogSec:F2}s | timeout/skip-cuts={totalTimeoutCuts}");

        bool ok = completedMatches == seeds && cornerDribbleViolations == 0;
        Console.WriteLine(ok ? "SET-PIECES PROBE: PASS" : "SET-PIECES PROBE: FAIL");
        return ok;
    }

    private static BallContactEvent? FindExecutionContact(
        IReadOnlyList<BallContactEvent> contactLog,
        int currentTick,
        int? takerId)
    {
        BallContactEvent? fallback = null;
        for (int i = contactLog.Count - 1; i >= 0; i--)
        {
            BallContactEvent c = contactLog[i];
            if (c.Tick < currentTick) break;
            if (c.Tick != currentTick) continue;
            if (takerId.HasValue && c.PlayerId == takerId.Value)
                return c;
            fallback ??= c;
        }
        return fallback;
    }
}
