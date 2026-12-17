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
    public static int Main(string[] args)
    {
        string mode = args.Length > 0 ? args[0].ToLowerInvariant() : "--help";

        switch (mode)
        {
            case "--physics-lab":
                RunPhysicsLab();
                return 0;

            case "--match-5v5":
            {
                AiRuntimeConfig ai = ParseMatchAiConfig(args, allowRestartRoutinesOff: false, out string aiLabel);
                return RunHeadlessMatch(5, 300f, 101UL, ai, aiLabel) ? 0 : 1;
            }

            case "--match-11v11":
            {
                AiRuntimeConfig ai = ParseMatchAiConfig(args, allowRestartRoutinesOff: true, out string aiLabel);
                return RunHeadlessMatch(11, 2700f, 20260818UL, ai, aiLabel) ? 0 : 1;
            }

            case "--tactical-batch":
                return RunTacticalComparisonBatch() ? 0 : 1;

            case "--scenario":
                return RunScenarioCommand(args);

            case "--perf":
                return RunPerformanceSample(args) ? 0 : 1;

            case "--tracing":
                return RunTracingCostSample(args) ? 0 : 1;

            case "--deliveries":
                return RunDeliveryEvidence(args) ? 0 : 1;

            case "--lines":
                return RunLineEvidence(args) ? 0 : 1;

            case "--defense":
                return RunDefenseEvidence(args) ? 0 : 1;

            case "--pass-tackle-audit":
                return PassTackleAudit.Run(args) ? 0 : 1;

            case "--ai-scorecard":
                return AiScorecard.Run(args) ? 0 : 1;

            case "--turnovers":
                return RunTurnoverEvidence(args) ? 0 : 1;

            case "--keepers":
                return RunKeeperEvidence(args) ? 0 : 1;

            case "--scans":
                return RunScanEvidence(args) ? 0 : 1;

            case "--calls":
                return RunTeamCallEvidence(args) ? 0 : 1;

            case "--receptions":
                return RunReceptionEvidence(args) ? 0 : 1;

            case "--firsttouch":
                return RunFirstTouchEvidence(args) ? 0 : 1;

            case "--cognitive":
                return RunCognitiveErrorEvidence(args) ? 0 : 1;

            case "--archetypes":
                return RunArchetypeEvidence(args) ? 0 : 1;

            case "--combinations":
                return RunCombinationEvidence(args) ? 0 : 1;

            case "--search":
                return RunShallowSearchEvidence(args) ? 0 : 1;

            case "--switches":
                return RunSwitchEvidence(args) ? 0 : 1;

            case "--traps":
                return RunTrapEvidence(args) ? 0 : 1;

            case "--routines":
                return RunRestartEvidence(args) ? 0 : 1;

            case "--setpieces":
                return RunSetPiecesProbe(args) ? 0 : 1;

            case "--styles":
                return RunStyleEvidence(args) ? 0 : 1;

            case "--ablations":
                return RunAblationEvidence(args) ? 0 : 1;

            case "--world-soak":
                return WorldCommands.RunSoak(args);

            case "--world-career-sim":
                return WorldCommands.RunCareerSim(args);

            case "--tier-diff":
                return WorldCommands.RunTierDiff(args);

            default:
                Console.WriteLine("FootballSim.Headless CLI Runner");                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --physics-lab");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --match-5v5 [on|legacy]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --match-11v11 [on|off|legacy]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --tactical-batch");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --scenario list");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --scenario build-up-3v2 [ticks]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --perf [ticks]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --tracing [ticks]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --deliveries [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --lines [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --defense [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --ai-scorecard [seeds=8] [halfSeconds=240]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --turnovers [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --keepers [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --scans [seeds] [halfSeconds] [on|off]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --calls [seeds] [halfSeconds] [on|off]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --receptions [seeds] [halfSeconds] [on|off]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --firsttouch [seeds] [halfSeconds] [on|off]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --cognitive [seeds] [halfSeconds] [on|off]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --archetypes [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --combinations [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --search [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --switches [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --traps [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --routines [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --setpieces [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --styles [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --ablations [seeds] [halfSeconds]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --world-soak [seasons=20] [seed=20261127]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --world-career-sim [seasons=10] [authentic|custom] [elite|regional|local|street|multisport] [potential]");
                Console.WriteLine("  dotnet run --project src/FootballSim.Headless -- --tier-diff [seeds=5] [halfSeconds=240]");
                Console.WriteLine();
                Console.WriteLine("Every match mode exits non-zero when the match did not actually reach full time");
                Console.WriteLine("(audit F23: hitting the tick cap is no longer reported as a completed match).");
                Console.WriteLine();
                Console.WriteLine("AI build argument (match modes): nothing or 'on' = the shipped AI configuration;");
                Console.WriteLine("'legacy' = A9.5's comparison build, every switchable advanced-AI mechanism off;");
                Console.WriteLine("'off' (11v11 only) = A8.5's restart routines off, kept to reproduce the recorded");
                Console.WriteLine("version-50 restart-routine equivalence.");

                // L47: an unknown mode used to print this help and exit 0, so a typo'd or stale documented
                // command looked successful while running nothing. Only an explicit help request is success.
                if (mode is "--help" or "-h" or "/?") return 0;

                Console.Error.WriteLine($"unknown mode '{mode}' — use one of the modes above");
                return 1;
        }
    }

    /// <summary>
    /// A9.5: the AI build a match mode runs. No argument (or <c>on</c>) is the shipped configuration;
    /// <c>legacy</c> is <see cref="AiRuntimeConfig.Legacy"/>, the comparison build with every switchable
    /// advanced-AI mechanism off; <c>off</c> keeps A8.5's single-switch history (<c>--match-11v11</c> only:
    /// restart routines off), so the recorded version-50 equivalence stays reproducible. <paramref name="buildLabel"/>
    /// is the artifact line that names which of the three builds ran, so a capture cannot be misread later.
    /// </summary>
    private static AiRuntimeConfig ParseMatchAiConfig(string[] args, bool allowRestartRoutinesOff, out string buildLabel)
    {
        buildLabel = "shipped default (A9 release build)";
        if (args.Length < 2) return AiRuntimeConfig.Default;
        if (args[1].Equals("legacy", StringComparison.OrdinalIgnoreCase))
        {
            buildLabel = "LEGACY comparison (every switchable advanced-AI mechanism off)";
            return AiRuntimeConfig.Legacy;
        }
        if (allowRestartRoutinesOff && args[1].Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            buildLabel = "A8.5 restart-routines-off build (historical ablation)";
            return new AiRuntimeConfig { EnableRestartRoutines = false };
        }
        return AiRuntimeConfig.Default;
    }

    /// <summary>
    /// Runs one advanced-AI scenario fixture. This exists so a behaviour can be reproduced from the
    /// command line without writing a test â€” the same <see cref="ScenarioLibrary"/> the suite uses.
    /// </summary>
    private static int RunScenarioCommand(string[] args)
    {
        if (args.Length < 2 || args[1].Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine("Available scenarios:");
            foreach (ScenarioLibrary.Definition listed in ScenarioLibrary.All)
                Console.WriteLine($"  {listed.Key,-26} {listed.Intent}");
            Console.WriteLine("Debug scenarios:");
            foreach (DebugScenarios.Definition listed in DebugScenarios.All)
                Console.WriteLine($"  {listed.Key,-26} {listed.Intent} (variants: 0..{listed.VariantCount - 1} or 'all')");
            return 0;
        }

        string key = args[1];
        if (DebugScenarios.Find(key) is { } debugDef)
            return RunDebugScenarioCommand(debugDef, args);

        ScenarioLibrary.Definition? definition =
            ScenarioLibrary.All.FirstOrDefault(d => d.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (definition is null)
        {
            Console.WriteLine($"Unknown scenario '{key}'. Run --scenario list.");
            return 1;
        }

        int ticks = args.Length > 2 && int.TryParse(args[2], out int requestedTicks) && requestedTicks > 0
            ? requestedTicks
            : 600;

        ScenarioRunResult result = ScenarioRunner.Run(definition.Build(), ticks, traceDecisions: true);

        Console.WriteLine($"=== Scenario '{definition.Key}' â€” {ticks} tick budget ===");
        Console.WriteLine($"Intent            : {definition.Intent}");
        Console.WriteLine(result.Describe());
        Console.WriteLine($"Possession        : {result.Possession.State} | team {result.Possession.PossessionTeam} " +
                          $"| carrier {result.Possession.ControllingPlayerId} | receiver {result.Possession.IntendedReceiverId}");
        Console.WriteLine($"Contacts          : {result.Contacts.Count} executed, {result.ContactAttempts.Count} requested");
        foreach (MatchRuleEvent ruleEvent in result.RuleEvents)
            Console.WriteLine($"  rule @{ruleEvent.MatchTimeSeconds:F1}s {ruleEvent.EventType}: {ruleEvent.Details}");

        Console.WriteLine("Decisions (last 8):");
        int shown = 0;
        for (int i = result.Decisions.Count - 1; i >= 0 && shown < 8; i--, shown++)
            Console.WriteLine($"  {result.Decisions[i].Describe()}");

        return result.ReachedFullTime || result.TicksRun == ticks ? 0 : 1;
    }

    private static int RunDebugScenarioCommand(DebugScenarios.Definition definition, string[] args)
    {
        int ticks = args.Length > 2 && int.TryParse(args[2], out int requestedTicks) && requestedTicks > 0
            ? requestedTicks
            : 600;

        bool runAll = args.Length <= 3 || args[3].Equals("all", StringComparison.OrdinalIgnoreCase);
        int singleVariant = 0;
        if (!runAll && !int.TryParse(args[3], out singleVariant))
            runAll = true;

        int startVariant = runAll ? 0 : singleVariant;
        int endVariant = runAll ? definition.VariantCount - 1 : singleVariant;

        var combined = new System.Text.StringBuilder(8192);
        for (int variant = startVariant; variant <= endVariant; variant++)
        {
            MatchSimulationEngine engine = definition.CreateEngine(variant);
            var recorder = new OneTwoDebugRecorder(engine, engine.Scenario?.Name ?? definition.Key);

            for (int t = 0; t < ticks && engine.Rules.Phase != MatchPhase.FullTime; t++)
            {
                engine.StepTick();
                recorder.AfterTick();
            }

            string report = recorder.BuildReport();
            Console.WriteLine(report);
            combined.AppendLine(report);
        }

        string outPath = System.IO.Path.Combine("artifacts", "advanced-ai", "one-two-debug.txt");
        if (System.IO.Directory.Exists("artifacts"))
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(outPath)!);
            System.IO.File.WriteAllText(outPath, combined.ToString(), new System.Text.UTF8Encoding(false));
            Console.WriteLine($"[Wrote UTF-8 report to {outPath}]");
        }

        return 0;
    }

    /// <summary>
    /// Same-machine performance sample for the advanced-AI work (A0.5 / A9.3).
    ///
    /// Per-tick wall time is reported as percentiles because an average hides the spike that actually
    /// breaks the 16.67 ms fixed step. Allocation is reported per tick from the thread's allocation
    /// counter, so a regression that allocates per player shows up immediately.
    /// </summary>
    private static bool RunPerformanceSample(string[] args)
    {
        int measureTicks = args.Length > 1 && int.TryParse(args[1], out int requested) && requested > 0
            ? requested
            : 20_000;
        const int warmupTicks = 2_000;

        var config = new PreMatchConfig
        {
            Seed = 20260818UL,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 3600f,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack
        };

        var engine = new MatchSimulationEngine(config);
        for (int i = 0; i < warmupTicks; i++) engine.StepTick();

        // A9.3: the work counters are cumulative, so the measured window is the delta after warm-up.
        AiWorkStats workBefore = engine.GetAiWorkStats();

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);

        var samples = new double[measureTicks];
        var stopwatch = new System.Diagnostics.Stopwatch();
        for (int i = 0; i < measureTicks; i++)
        {
            stopwatch.Restart();
            engine.StepTick();
            stopwatch.Stop();
            samples[i] = stopwatch.Elapsed.TotalMilliseconds;
        }

        long allocatedAfter = GC.GetAllocatedBytesForCurrentThread();
        int gen0After = GC.CollectionCount(0);
        int gen1After = GC.CollectionCount(1);
        int gen2After = GC.CollectionCount(2);

        Array.Sort(samples);
        static double Percentile(double[] sorted, double fraction) =>
            sorted[Math.Clamp((int)(fraction * (sorted.Length - 1)), 0, sorted.Length - 1)];

        double mean = 0d;
        for (int i = 0; i < samples.Length; i++) mean += samples[i];
        mean /= samples.Length;

        double total = 0d;
        for (int i = 0; i < samples.Length; i++) total += samples[i];

        double allocatedPerTick = (double)(allocatedAfter - allocatedBefore) / measureTicks;

        AiWorkStats work = engine.GetAiWorkStats().Minus(workBefore);
        double measuredTicks = measureTicks;
        double carrierPerTick = work.CarrierDecisions / measuredTicks;
        double offBallPerTick = work.OffBallDecisions / measuredTicks;
        double decisionsPerTick = work.Decisions / measuredTicks;
        double carrierMean = work.CarrierDecisions > 0
            ? (double)work.CarrierCandidatesKept / work.CarrierDecisions
            : 0d;
        double offBallMean = work.OffBallDecisions > 0
            ? (double)work.OffBallCandidatesKept / work.OffBallDecisions
            : 0d;
        double searchFirstMean = work.CarrierDecisions > 0
            ? (double)work.SearchFirstActions / work.CarrierDecisions
            : 0d;
        double searchContinuationMean = work.CarrierDecisions > 0
            ? (double)work.SearchContinuations / work.CarrierDecisions
            : 0d;
        double trajectoryMean = work.TrajectoryBuilds > 0
            ? (double)work.TrajectorySamples / work.TrajectoryBuilds
            : 0d;

        Console.WriteLine("=== Advanced-AI performance sample (11v11, 22 active players) ===");
        Console.WriteLine($"Simulation version     : {SimulationVersion.Tag}");
        Console.WriteLine($"AI configuration       : {config.Ai.Describe()}");
        Console.WriteLine($"Runtime                : {Environment.Version} | {Environment.OSVersion}");
        Console.WriteLine($"Machine                : {Environment.MachineName} | {Environment.ProcessorCount} logical cores");
        Console.WriteLine($"CPU                    : {Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")}");
        Console.WriteLine($"Ticks                  : {warmupTicks} warm-up + {measureTicks} measured");
        Console.WriteLine($"Per-tick mean          : {mean * 1000d:F1} us");
        Console.WriteLine($"Per-tick p50 / p95     : {Percentile(samples, 0.50) * 1000d:F1} / {Percentile(samples, 0.95) * 1000d:F1} us");
        Console.WriteLine($"Per-tick p99 / max     : {Percentile(samples, 0.99) * 1000d:F1} / {samples[^1] * 1000d:F1} us");
        Console.WriteLine($"Fixed-step budget      : 16666.7 us (60 Hz)");
        Console.WriteLine($"Total simulated        : {total:F1} ms for {measureTicks} ticks");
        Console.WriteLine($"Allocated per tick     : {allocatedPerTick:F1} bytes");
        Console.WriteLine($"GC collections (0/1/2) : {gen0After - gen0Before}/{gen1After - gen1Before}/{gen2After - gen2Before}");

        // A9.3: the measured work, beside the measured time. A bound the artifact cannot show is a comment:
        // these lines say how many candidates, search branches and trajectory samples the reference sample
        // actually generated, and what the configured caps are.
        Console.WriteLine();
        Console.WriteLine("=== AI work budget (A9.3) ===");
        Console.WriteLine($"Decisions per tick      : {decisionsPerTick:F2} " +
                          $"(carrier {carrierPerTick:F2}, off-ball {offBallPerTick:F2})");
        Console.WriteLine($"Carrier candidates      : {carrierMean:F1}/decision, max generated {work.MaxCarrierCandidatesGenerated}, " +
                          $"cap {config.Ai.MaxCarrierCandidates}, trims {work.CarrierCapTrims}");
        Console.WriteLine($"Off-ball candidates     : {offBallMean:F1}/decision, max generated {work.MaxOffBallCandidatesGenerated}, " +
                          $"cap {config.Ai.MaxOffBallCandidates}, trims {work.OffBallCapTrims}");
        Console.WriteLine($"Shallow search          : {searchFirstMean:F2} first actions / {searchContinuationMean:F2} continuations " +
                          $"per carrier decision, max {work.MaxSearchContinuationsPerDecision} " +
                          $"(budget {ShallowActionSearch.MaxContinuationsEvaluated})");
        Console.WriteLine($"Trajectory estimates    : {work.TrajectoryBuilds / measuredTicks:F3}/tick, " +
                          $"{trajectoryMean:F1} samples each, max {work.MaxTrajectorySamples} " +
                          $"(bound {BallTrajectoryEstimate.MaxSamples})");
        Console.WriteLine($"Belief map rebuilds     : {work.BeliefRebuilds / measuredTicks:F2}/tick " +
                          "(job-recompute cadence, every 6 live ticks)");

        bool withinBudget = Percentile(samples, 0.99) * 1000d <= 16666.7d;
        Console.WriteLine(withinBudget ? "BUDGET: 60 Hz step holds at p99" : "BUDGET: p99 exceeds the 60 Hz step");
        return withinBudget;
    }

    /// <summary>
    /// A9.3: what decision tracing costs, and why tracing off is negligible.
    ///
    /// Two engines with the same configuration and seed are stepped: the shipped path (trace buffer
    /// disabled) and a build with recording on. Recording is a read of the decision, never an input to it,
    /// so the two worlds must be identical — that identity is checked, not asserted. The disabled path
    /// costs one boolean test per player per tick (<see cref="DecisionTraceBuffer.IsEnabled"/> is read by
    /// the engine before an entry is built); the measured delta between the two runs is the trace's own
    /// cost, and the allocation delta is what an enabled trace adds per tick.
    ///
    /// The gate is mechanical: the tracing-off run must be within the 60 Hz budget, record nothing, and
    /// leave the world identical to the recording run. The delta is printed, never gated — a noisy
    /// comparison is a measurement, not a claim.
    /// </summary>
    private static bool RunTracingCostSample(string[] args)
    {
        int measureTicks = args.Length > 1 && int.TryParse(args[1], out int requested) && requested > 0
            ? requested
            : 20_000;
        const int warmupTicks = 2_000;

        var config = new PreMatchConfig
        {
            Seed = 20260818UL,
            PlayersPerTeam = 11,
            HalfDurationSeconds = 3600f,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack
        };

        var offEngine = new MatchSimulationEngine(config);
        (double offMean, double offP50, double offP99, double offAlloc) =
            MeasureEngineTicks(offEngine, warmupTicks, measureTicks);

        var onEngine = new MatchSimulationEngine(config);
        onEngine.DecisionTrace.IsEnabled = true;
        (double onMean, double onP50, double onP99, double onAlloc) =
            MeasureEngineTicks(onEngine, warmupTicks, measureTicks);

        bool identical =
            offEngine.Ball.Position == onEngine.Ball.Position &&
            offEngine.CurrentTick == onEngine.CurrentTick &&
            offEngine.Analytics.HomePassesAttempted == onEngine.Analytics.HomePassesAttempted &&
            offEngine.Analytics.AwayPassesAttempted == onEngine.Analytics.AwayPassesAttempted;

        Console.WriteLine("=== Decision-trace cost sample (A9.3) ===");
        Console.WriteLine($"Simulation version     : {SimulationVersion.Tag}");
        Console.WriteLine($"AI configuration       : {config.Ai.Describe()}");
        Console.WriteLine($"Runtime                : {Environment.Version} | {Environment.OSVersion}");
        Console.WriteLine($"Machine                : {Environment.MachineName} | {Environment.ProcessorCount} logical cores");
        Console.WriteLine($"CPU                    : {Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")}");
        Console.WriteLine($"Ticks                  : {warmupTicks} warm-up + {measureTicks} measured, both runs");
        Console.WriteLine($"Trace off              : mean {offMean:F1} us, p50 {offP50:F1}, p99 {offP99:F1}, " +
                          $"{offAlloc:F1} B/tick, entries {offEngine.DecisionTrace.Count}");
        Console.WriteLine($"Trace on               : mean {onMean:F1} us, p50 {onP50:F1}, p99 {onP99:F1}, " +
                          $"{onAlloc:F1} B/tick, entries {onEngine.DecisionTrace.Count} " +
                          $"(buffer {onEngine.DecisionTrace.Capacity})");
        Console.WriteLine($"Trace cost             : {onMean - offMean:+0.0;-0.0} us/tick mean, " +
                          $"{onAlloc - offAlloc:+0.0;-0.0} B/tick allocated by recording");
        Console.WriteLine($"World identical        : {(identical ? "yes" : "NO")}");
        Console.WriteLine("Tracing-off path        : one IsEnabled test per player per tick, no entry, no string, no allocation");

        bool withinBudget = offP99 <= 16666.7d;
        bool pass = withinBudget && identical &&
                    offEngine.DecisionTrace.Count == 0 &&
                    onEngine.DecisionTrace.Count > 0;
        Console.WriteLine(pass
            ? "TRACING: PASS — tracing off records nothing and leaves the world unchanged, inside the 60 Hz budget"
            : "TRACING: FAIL — see the identity, entry-count or budget line above");
        return pass;
    }

    /// <summary>
    /// A9.3: one measured run over an already-built engine. Warm-up is not measured, so JIT and first-pass
    /// lazy initialisation stay out of the sample.
    /// </summary>
    private static (double Mean, double P50, double P99, double AllocatedPerTick) MeasureEngineTicks(
        MatchSimulationEngine engine, int warmupTicks, int measureTicks)
    {
        for (int i = 0; i < warmupTicks; i++) engine.StepTick();

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var samples = new double[measureTicks];
        var stopwatch = new System.Diagnostics.Stopwatch();
        for (int i = 0; i < measureTicks; i++)
        {
            stopwatch.Restart();
            engine.StepTick();
            stopwatch.Stop();
            samples[i] = stopwatch.Elapsed.TotalMilliseconds;
        }
        long allocatedAfter = GC.GetAllocatedBytesForCurrentThread();

        Array.Sort(samples);
        double mean = 0d;
        for (int i = 0; i < samples.Length; i++) mean += samples[i];
        mean /= samples.Length;

        static double Percentile(double[] sorted, double fraction) =>
            sorted[Math.Clamp((int)(fraction * (sorted.Length - 1)), 0, sorted.Length - 1)];

        double allocatedPerTick = (double)(allocatedAfter - allocatedBefore) / measureTicks;
        return (mean * 1000d, Percentile(samples, 0.50) * 1000d, Percentile(samples, 0.99) * 1000d, allocatedPerTick);
    }

    private static void RunPhysicsLab()
    {
        Directory.CreateDirectory("artifacts");
        // Free-kick style curled shot: 26 m/s launch speed, 65 rad/s sidespin
        string csv = BallPhysicsSolver.RunTrajectoryLabCsv(
            initialPosition: new Vector3(0f, 0.11f, 0f),
            initialVelocity: new Vector3(24.0f, 6.8f, 0f),
            initialSpinRadPerSec: new Vector3(0f, 65.0f, -20.0f),
            durationSeconds: 3.5f);

        string outPath = Path.Combine("artifacts", "ball_curled_freekick_trace.csv");
        File.WriteAllText(outPath, csv);
        Console.WriteLine($"[Phase 1 Physics Lab] Wrote trajectory trace to {outPath}");
    }

    /// <summary>
    /// Runs one headless match and reports whether it genuinely completed.
    ///
    /// Audit F23: this used to print "Match Complete" whenever the tick cap was reached, so a match
    /// that stalled short of full time looked identical to a finished one. The phase is now asserted
    /// and the process exit code reflects it.
    /// </summary>
    private static bool RunHeadlessMatch(
        int playersPerTeam,
        float halfDurationSeconds,
        ulong seed,
        AiRuntimeConfig? ai = null,
        string aiBuildLabel = "shipped default (A9 release build)")
    {
        ai ??= AiRuntimeConfig.Default;
        var config = new PreMatchConfig
        {
            Seed = seed,
            PlayersPerTeam = playersPerTeam,
            HalfDurationSeconds = halfDurationSeconds,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack,
            // No argument is the shipped configuration. `legacy` is A9.5's named comparison build (every
            // switchable advanced-AI mechanism off); `off` keeps A8.5's one-switch history so the recorded
            // version-50 restart-routine equivalence stays reproducible.
            Ai = ai
        };

        var engine = new MatchSimulationEngine(config);
        // Generous cap: restarts and goals pause the clock while ticks keep running.
        int maxTicks = (int)(halfDurationSeconds * 2.25f * 60f) + 1200;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        int requestedKicks = 0;
        int executedKicks = 0;
        int lastAttemptTick = -1;
        var refusalReasons = new Dictionary<string, int>();

        // A5.5 evidence: how often the airline deliveries are actually chosen and struck. Counted from the
        // execution layer's contacts (a lost arbitration is not a cross), so a jump here cannot be a
        // decision that never reached the ball.
        int crosses = 0;
        int lofted = 0;
        int lobbedThrough = 0;
        int driven = 0;
        int groundPasses = 0;
        int throughPasses = 0;

        while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
        {
            engine.StepTick();

            IReadOnlyList<BallContactAttempt> attempts = engine.LastContactAttempts;
            if (attempts.Count == 0 || attempts[0].Tick == lastAttemptTick) continue;
            lastAttemptTick = attempts[0].Tick;
            foreach (BallContactAttempt attempt in attempts)
            {
                if (!attempt.WantedKick) continue;
                requestedKicks++;
                if (attempt.Executed)
                {
                    executedKicks++;
                    switch (attempt.Intent)
                    {
                        case KickIntentType.GroundPass: groundPasses++; break;
                        case KickIntentType.ThroughPass: throughPasses++; break;
                        case KickIntentType.Cross: crosses++; break;
                        case KickIntentType.LoftedPass: lofted++; break;
                        case KickIntentType.LobbedThroughPass: lobbedThrough++; break;
                        case KickIntentType.DrivenPass: driven++; break;
                    }
                }
                else refusalReasons[attempt.Reason.ToString()] = refusalReasons.GetValueOrDefault(attempt.Reason.ToString()) + 1;
            }
        }
        sw.Stop();

        bool completed = engine.Rules.Phase == MatchPhase.FullTime;
        var a = engine.Analytics;

        Console.WriteLine($"=== {playersPerTeam}v{playersPerTeam} Headless Match in {sw.ElapsedMilliseconds} ms ===");
        Console.WriteLine($"Simulation version: {SimulationVersion.Tag} (seed {seed})");
        Console.WriteLine($"AI build          : {aiBuildLabel}");
        Console.WriteLine($"AI configuration  : {config.Ai.Describe()}");
        Console.WriteLine($"Status            : {(completed ? "FULL TIME" : $"INCOMPLETE â€” tick cap {maxTicks} reached")}" +
                          $" | phase {engine.Rules.Phase} | period {engine.Rules.Period}");
        Console.WriteLine($"Tick / Clock      : tick {engine.CurrentTick} | clock {engine.Rules.MatchClockSeconds:F1}s of {halfDurationSeconds * 2f:F0}s");
        Console.WriteLine($"Final Score       : Home ({config.HomeProfile.Name}) {a.HomeGoals} - {a.AwayGoals} Away ({config.AwayProfile.Name})");
        Console.WriteLine($"Possession Share  : Home {a.HomePossessionShare * 100f:F1}% | Away {(1f - a.HomePossessionShare) * 100f:F1}%");
        Console.WriteLine($"Controlled Ball   : Home {a.HomeControlledPossessionShare * 100f:F1}% | Away {(1f - a.HomeControlledPossessionShare) * 100f:F1}%");
        Console.WriteLine($"Passes Attempted  : Home {a.HomePassesAttempted} | Away {a.AwayPassesAttempted}");
        Console.WriteLine($"Passes Completed  : Home {a.HomePassesCompleted} ({a.HomePassCompletionShare * 100f:F0}%) | Away {a.AwayPassesCompleted} ({a.AwayPassCompletionShare * 100f:F0}%)");
        Console.WriteLine($"Shots Attempted   : Home {a.HomeShots} | Away {a.AwayShots}");
        Console.WriteLine($"Mean Team Width   : Home {a.HomeAverageTeamWidthMeters:F1}m | Away {a.AwayAverageTeamWidthMeters:F1}m");
        Console.WriteLine($"Kicks (execution) : {executedKicks} executed / {requestedKicks} requested | refused "
                          + (refusalReasons.Count == 0 ? "none" : string.Join(", ", refusalReasons)));
        Console.WriteLine($"Run adverts (A5.3): {engine.Communication.Runs.PublishedCount} published | "
                          + $"{engine.Communication.Runs.WithdrawnCount} withdrawn | "
                          + $"{engine.Communication.Runs.ClaimedCount} claims by a carrier");
        var callCounts = new int[Enum.GetValues(typeof(TeamCallKind)).Length];
        for (int kind = 1; kind < callCounts.Length; kind++)
            callCounts[kind] = engine.Communication.Calls.CountOf((TeamCallKind)kind);
        Console.WriteLine($"Team calls (A7.2) : {engine.Communication.Calls.PublishedCount} published | "
                          + $"{engine.Communication.Calls.SuppressedCount} suppressed | "
                          + $"{engine.Communication.Calls.ExpiredCount} expired | "
                          + $"{DescribeKindCounts(callCounts)}");
        Console.WriteLine($"Airborne (A5.5)   : {crosses} crosses | {lofted + lobbedThrough} lofted ({lofted} loft + {lobbedThrough} lob-through) | {driven} driven executed");
        Console.WriteLine($"Pass intents      : Ground {groundPasses} | Through {throughPasses} | Lofted {lofted} | LobThrough {lobbedThrough} | Driven {driven} | Cross {crosses}");
        RestartCoordinator restarts = engine.Communication.Restarts;
        Console.WriteLine($"Restart routines  : {restarts.RaisedCount} raised | "
                          + $"taken {restarts.CountOfEnd(RestartEndReason.Taken)} | "
                          + $"stolen {restarts.CountOfEnd(RestartEndReason.Stolen)} | "
                          + $"replaced {restarts.CountOfEnd(RestartEndReason.Replaced)} | "
                          + $"expired {restarts.CountOfEnd(RestartEndReason.Expired)}");
        Console.WriteLine($"Events Logged     : {engine.Rules.Events.Count}");

        return completed;
    }

    /// <summary>
    /// Multi-seed tactical report and gate (audit F23).
    ///
    /// The report is an assertion: every seed must complete, and the possession profile must be the
    /// wider shape across the seed set (mean difference, majority of seeds). A single chaotic match is
    /// allowed to invert, which the report shows per seed.
    ///
    /// The comparison uses the possession-scoped span (A4): the profile's width is a statement about the
    /// shape a team holds *with the ball*, and the unconditional span mostly reported who was attacking.
    /// Both numbers are printed, so the effect can be read either way.
    /// </summary>
    private static bool RunTacticalComparisonBatch()
    {
        Console.WriteLine("=== Phase 6 & 9 Multi-Seed Tactical Differentiation Batch (Possession vs Direct Counter) ===");
        // AGENTS Â§2.2: every recorded artifact states the simulation version, and only same-version numbers
        // are comparable. The match and perf modes already do; the gate artifact did not until A6.1.
        Console.WriteLine($"Simulation version: {SimulationVersion.Tag}");
        // A9.5: the gate artifact states the AI configuration it measured, not only the model version.
        Console.WriteLine($"AI configuration  : {AiRuntimeConfig.Default.Describe()}");
        const float halfSeconds = 120f;
        bool allPassed = true;
        float widthDifferenceSum = 0f;
        int widerSeeds = 0;
        const int seedCount = 5;

        for (ulong index = 1; index <= seedCount; index++)
        {
            var engine = new MatchSimulationEngine(new PreMatchConfig
            {
                Seed = 5000UL + index,
                PlayersPerTeam = 11,
                HalfDurationSeconds = halfSeconds,
                HomeProfile = TeamTacticalProfile.PossessionControl,
                AwayProfile = TeamTacticalProfile.DirectCounterattack
            });

            int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;
            while (engine.Rules.Phase != MatchPhase.FullTime && engine.CurrentTick < maxTicks)
                engine.StepTick();

            var a = engine.Analytics;
            bool completed = engine.Rules.Phase == MatchPhase.FullTime;
            bool played = a.HomePassesAttempted > 0 && a.AwayPassesAttempted > 0;
            bool wider = a.HomeAttackingWidthMeters > a.AwayAttackingWidthMeters;
            widthDifferenceSum += a.HomeAttackingWidthMeters - a.AwayAttackingWidthMeters;
            if (wider) widerSeeds++;
            allPassed &= completed && played;

            Console.WriteLine(
                $"Seed {5000UL + index}: {(completed ? "FT" : "INCOMPLETE")} " +
                $"clock {engine.Rules.MatchClockSeconds:F0}s | Score {a.HomeGoals}-{a.AwayGoals} | " +
                $"Passes {a.HomePassesAttempted} vs {a.AwayPassesAttempted} " +
                $"(completed {a.HomePassesCompleted} vs {a.AwayPassesCompleted}) | " +
                $"Shots {a.HomeShots} vs {a.AwayShots} | " +
                $"Width {a.HomeAttackingWidthMeters:F1}m vs {a.AwayAttackingWidthMeters:F1}m " +
                $"({(wider ? "wider" : "narrower")}; all-tick {a.HomeAverageTeamWidthMeters:F1} vs " +
                $"{a.AwayAverageTeamWidthMeters:F1}) | " +
                $"Possession {a.HomePossessionShare * 100f:F1}% | Played={(played ? "yes" : "no")}");
        }

        float meanWidthDifference = widthDifferenceSum / seedCount;
        bool separationPassed = widerSeeds >= seedCount - 1 && meanWidthDifference > 0.5f;
        allPassed &= separationPassed;

        Console.WriteLine(
            $"Width separation : mean {meanWidthDifference:F2} m (with the ball), wider on {widerSeeds}/{seedCount} seeds " +
            // L46: the criterion is 4 of 5, i.e. a supermajority, and must not be described as a majority.
            $"(gate: at least {seedCount - 1}/{seedCount} and mean > 0.5 m)");
        Console.WriteLine(allPassed ? "GATE: PASS" : "GATE: FAIL");
        return allPassed;
    }

    private static FootballerState? FindPlayerById(IReadOnlyList<FootballerState> players, int id)
    {
        for (int i = 0; i < players.Count; i++)
        {
            if (players[i].Id == id) return players[i];
        }
        return null;
    }
}
