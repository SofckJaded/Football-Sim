# AGENTS.md — operating instructions for AI sessions

Standing contract for agents working in this repository. Keep sessions small, targeted, and verified.

## 1. Project overview

Deterministic 60 Hz football (soccer) match simulation in C# 12 / .NET 8, rendered by Godot 4.7.2 (.NET).
All 11 players per team use utility AI; if a human is locked to a player pre-match, AI must never take them over.

- **Authority:** physics + match laws decide outcomes; AI only proposes `FootballerCommand`.
- **Determinism:** same seed + config + commands => identical state. No wall-clock time, frame-rate dependence, or unordered collection iteration in decision paths.
- **Godot independence:** `src/FootballSim`, `src/FootballSim.Presentation`, and `src/FootballSim.World` must never reference `Godot`. Godot-specific code lives in `src/FootballSim.Godot`.

## 2. Token & session discipline

This repository has 170k+ lines of C# and several large files. Follow these rules strictly:

1. **Scope sessions to cache sweet spots.** Keep tightly coupled tasks on the same files in one session while context stays under ~120k tokens; reset/start a fresh session when switching subsystems, crossing ~120k–150k (well below the 200k long-context tier), or after a pause that expires prompt cache.
2. **Never read whole files over ~400 lines.** Search for the target symbol first, then read only the needed 50–150 line slice.
3. **Skip `artifacts/` and `docs/` by default.** Do not search or read them unless the user explicitly asks.
4. **Minimize command output.** Always pass `-v q --nologo` on `dotnet build`/`test`. During iteration, run a single test class via `--filter "FullyQualifiedName~<Name>"`; run the full Release suite once before finishing.
5. **Verify exact filenames before reading.** Do not hunt for `RESUME.md`, `TASKS.md`, or missing plans.

## 3. Toolchain and commands

Toolchain: `.NET 8.0` SDK (`global.json`), Godot `4.7.2-stable` mono. Always use **`-c Release`** (Debug slows 60 Hz soak loops 5–10×).

| Purpose | Command |
| :--- | :--- |
| Build (Release) | `dotnet build FootballSimulation.sln -c Release -v q --nologo` |
| Targeted test | `dotnet test tests\FootballSim.Tests\FootballSim.Tests.csproj -c Release --filter "FullyQualifiedName~<Name>" -v q --nologo` |
| Fast inner loop | `start.bat test-fast` (`Category!=Slow`, ~5–8 s) |
| Filtered wrapper | `start.bat test-filter <Pattern>` |
| Full check | `start.bat check` (Release build + all tests) |
| Headless 11v11 / 5v5 | `start.bat match` / `start.bat 5v5` |
| Full verify + probe | `start.bat verify` |

**Evidence & git scope:**
- Captured artifacts under `artifacts/advanced-ai/` must be UTF-8 (`Out-File -Encoding utf8`, not `Tee-Object`). Bump `SimulationVersion.AiBehaviour` on behaviour changes.
- `README.md` and `docs/` are `.gitignore`d (code-only repo). Never `git add -f` them unless asked.

## 4. Architecture invariants (do not violate)

1. **One world:** `MatchSimulationEngine` owns `FootballerState`, `BallState`, and laws. No second mutable world model.
2. **Knowledge boundaries:** decision scorers may only use perception and permitted comms—never live opponent position/velocity/intent from truth or a shared cache.
3. **One allocator:** extend `TeamJobCoordinator`; do not add a competing job allocator.
4. **Discrete actions are not cached commands:** emit kick/tackle/call once and confirm via contact feedback; never re-issue every tick from a stale utility cache.
5. **Cadence ≠ timers:** reaction latency, commitment expiry, and call timers tick every live tick regardless of AI cadence.
6. **No duplicate penalties:** do not re-apply execution fatigue/error penalties inside scorers.
7. **Determinism:** match-local seeded RNG streams only; diagnostics/tracing must consume zero RNG; elapsed live ticks are the clock.
8. **Extend, do not fork:** extend `TeamTacticalProfile`, `PlayerTendencies`, `PlayerAttributes`, `FootballerObservation` (with defaulted members), and `MatchCommunicationContext`.

## 5. Change discipline & style

- Small, reversible commits; separate behaviour-preserving refactors from behaviour changes.
- Run tests before committing `src/`. Never weaken a regression test's expectation without documented evidence.
- Do not reformat unrelated files. New config fields require validation, a neutral default, and a test.
- File-scoped namespaces, `sealed` by default, `readonly` fields, XML docs on public/non-obvious types.
- No `LINQ` or per-candidate heap allocations in per-tick hot paths. Comments explain *why*, not *what*.
- Only add newly discovered limitations to `docs/KNOWN_ISSUES.md` if relevant; keep entries brief.

## 6. Codebase map

```
src/FootballSim/
  CorePrimitives.cs            SimConstants, SimMath, PitchDimensions, RNG, TeamId, SimulationVersion (~180 L)
  MatchTypes.cs                enums & records: roles, archetypes, kicks, contacts, dribbles, commands (~560 L)
  FootballerObservation.cs     FootballerObservation & IFootballerController (~240 L)
  PlayerAndTeamConfig.cs       Footedness, PlayerAttributes, PlayerTendencies, TeamTacticalProfile, PreMatchConfig (~455 L)
  MatchEngine.cs               fixed tick, scheduling, controllers, analytics (1.3k L)
  FootballerState.cs / BallContactRules.cs   player state & physical reach/height/facing rules
  FootballerLocomotion*.cs     FootballerExecutionSystem split into .cs (movement/dribble), .Contacts.cs, .BallExecution.cs
  BallPhysics.cs / BallPossession.cs   ball flight, control/loose/in-flight/keeper-held model
  IndividualAI.cs              TacticalUtilityAiController: candidates, utility, commitment
  PassPlanner.cs / RaisedPassModel.cs / ReceptionTouchModel.cs
  TacticsAndTeamAI.cs          tactical coordinator, formation slots, anchors, possession hysteresis
  TeamJobs*.cs                 persistent team jobs split into TeamJobs.cs, .Coverage.cs, .Marking.cs, .Placement.cs
  RulesAndGoalkeeper.cs / GoalkeeperLaws.cs   laws, offside, restarts, GK controller & handling law
  HumanInputController.cs      locked-human input, FIFA controls, call-for-pass
  SimulationConfigValidation.cs / MatchSetup.cs / MatchStatistics.cs / Scenarios/ / Training/
src/FootballSim/AI/
  CandidateGenerator*.cs       split by domain: .cs (core/shots), .Constants.cs, .Passing.cs, .SpacePassing.cs,
                               .PassScoring.cs, .Combinations.cs, .Deliveries.cs, .CarryAndDuels.cs,
                               .SafetyAndHelpers.cs, .OffBall.cs, .Geometry.cs
  PassSuccessModel.cs / PressPolicy.cs / ReceptionPlanner.cs / RunCandidateGenerator.cs
  TimeToReachModel.cs / DefensiveLineModel.cs / GoalkeeperDecisionModel.cs / CombinationCoordinator.cs
  ShallowActionSearch.cs / PerceptionSystem.cs / AiRuntimeConfig.cs / TransitionSecurityModel.cs
src/FootballSim.Presentation/  Godot-free procedural pose solver (PlayerDynamicsSolver.*.cs)
src/FootballSim.World/         career, seasons, persistence, quick-sim, match bridge
src/FootballSim.Headless/      CLI entry (Program.cs ~730 L) + partial probe files (Program.*.cs, PassTackleAudit.cs, WorldCommands.cs)
src/FootballSim.Godot/         rendering, camera, HUD, MatchDebugView.cs, menus, Pitch/
tests/FootballSim.Tests/       simulation & AI xUnit suites (AuditRegressionTests.*.cs split by subsystem)
tests/FootballSim.World.Tests/ career & world ecosystem xUnit suites
tools/FootballSim.AuditProbe/  standalone diagnostics probe
```
