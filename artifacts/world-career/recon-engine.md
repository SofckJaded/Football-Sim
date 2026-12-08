# Recon: `src/FootballSim` contract for the W5 match bridge

Read-only recon by `recon-engine`. Scope: the **actual** headless match engine (`src/FootballSim`) plus the
W5 touchpoints. No source or test file was modified. Every signature/line below was read from the working
tree; nothing here is guessed.

**Snapshot (important).** Recon started at HEAD `beb7925` ("W4: career session facade ...") and ran while a
parallel W5 implementation was landing in the working tree. Line references are marked:

- `HEAD` = committed line in `beb7925`. Use these for pre-W5 code; they are stable.
- `WT<hh:mm>` = uncommitted working-tree line as it stood at the stated local time on 2026-11-27. These
  move while the W5 implementation is edited; trust the quoted code, re-locate by symbol if a line differs.

Uncommitted W5 files at the end of recon (all authored by the parallel implementer, not by me):

```
M src/FootballSim/CorePrimitives.cs            (+43: MatchPlayerSpec, HomeLineup/AwayLineup)
M src/FootballSim/SimulationConfigValidation.cs (+77: ValidateLineups/ValidateLineup)
M src/FootballSim/MatchEngine.cs               (+85/-13: lineup hook, PlayerStats hook, WithPreferredFoot)
M src/FootballSim.World/Career/CareerSession.cs (+86: PrepareHumanLiveMatchSetup / CommitHumanLiveMatchEngine / SimulateHumanLiveMatch)
?? src/FootballSim/MatchPlayerPerformance.cs   (new: MatchPlayerPerformance + MatchPlayerPerformanceTracker)
?? src/FootballSim.World/Bridge/               (new: WorldMatchBridge.cs 624 ln, AttributeMapper.cs, MatchRatingCalculator.cs)
?? tests/FootballSim.World.Tests/Bridge/       (new: WorldMatchBridgeTests.cs 243 ln)
```

At snapshot time I did **not** run a build or the suites (a build could race the in-flight edits). The
verification checklist is in §8. Baseline test numbers in §6 come from `WORLD_PROGRESS.md:138` plus an
independent arithmetic recount over the test sources.

---

## 0. One-paragraph mental model

`MatchSimulationEngine` owns one authoritative world: `List<FootballerState> Players` (home ids `1..N`, away
ids `N+1..2N`, `N = PlayersPerTeam`), `BallState Ball`, the `MatchRulesEngine` (clock/phase/score/events),
and a set of controllers (AI utility, goalkeeper, or the locked `HumanInputController`). Construction
validates `PreMatchConfig`, creates two match-local `SeededRandom` streams from `Config.Seed`, builds the
squads, places them at the kickoff, and assigns formation ownership. One `StepTick()` is one 1/60 s tick:
possession -> anchor/jobs/beliefs -> one `FootballerObservation` per active player -> one
`FootballerCommand` per player -> locomotion/contacts -> rules -> analytics. `StepTick()` is a no-op once
`Rules.Phase == MatchPhase.FullTime`. There is no public `Run()`, no `Reset()`, and no substitution
mechanism; full time is exactly `Rules.MatchClockSeconds >= 2 * Config.HalfDurationSeconds`.

---

## 1. Exact declarations

### 1.1 `PreMatchConfig` — `src/FootballSim/CorePrimitives.cs:1917` (HEAD `:1917`)

```csharp
public sealed class PreMatchConfig
{
    public ulong Seed { get; init; } = 20260818UL;                    // CorePrimitives.cs:1919
    public int PlayersPerTeam { get; init; } = 11;                    // :1920
    public float HalfDurationSeconds { get; init; } = 2700.0f;        // :1921  <- PER HALF, not per match
    public int? DesignatedHumanPlayerId { get; init; } = null;        // :1922
    public TeamTacticalProfile HomeProfile { get; init; } = TeamTacticalProfile.PossessionControl;    // :1923
    public TeamTacticalProfile AwayProfile { get; init; } = TeamTacticalProfile.DirectCounterattack;  // :1924
    public AiRuntimeConfig Ai { get; init; } = AiRuntimeConfig.Default; // WT:1942 (HEAD :1930)

    // W5 additive hook (WT only; default null = pre-W5 code path):
    public IReadOnlyList<MatchPlayerSpec>? HomeLineup { get; init; } = null; // WT:1933
    public IReadOnlyList<MatchPlayerSpec>? AwayLineup { get; init; } = null; // WT:1936
}
```

All members are `init`-only (immutable after construction), all have defaults, no parameterized ctor.
**There is no formation field, no club name, no kit colour and no team display name in the config.**
Formation is derived from `PlayersPerTeam` + shirt number (§2.3); team identity is only `TeamId.Home/.Away`.
`HalfDurationSeconds = 2700` therefore already means a real 90-minute match (45 + 45), not a 45-minute one;
the Godot setup page overrides it with 4-minute halves (`MatchSetupOptions.DefaultHalfDurationSeconds = 240`,
`src/FootballSim/MatchSetup.cs:120`).

### 1.2 `MatchPlayerSpec` (W5 WT) — `src/FootballSim/CorePrimitives.cs:1966` (class doc `:1945`)

```csharp
public sealed record MatchPlayerSpec(
    string Name = "",
    int? ShirtNumber = null,
    TacticalRole? Role = null,
    PlayerArchetype Archetype = PlayerArchetype.None,
    PlayerAttributes? Attributes = null,
    PlayerTendencies? Tendencies = null,
    float InitialStamina01 = 1.0f,
    Footedness? PreferredFoot = null);
```

Semantics as implemented in the WT hook (§3): `null` optional members fall back to the engine's generated
values; `InitialStamina01` is copied straight into `FootballerState.Stamina01`; **`Name` is currently not
consumed by the engine at all** (`FootballerState` has no name field; `MatchPlayerPerformance.Name` is always
`""`); `ShirtNumber`, when stated, is only validated against the list position and is not read by the engine
(the loop shirt number wins).

### 1.3 `PlayerAttributes` — `src/FootballSim/CorePrimitives.cs:1565` (HEAD `:1565`)

All `init`-only; the class is a reference type and is shared, never mutated by the engine.

```csharp
public sealed class PlayerAttributes
{
    public Footedness PreferredFoot { get; init; } = Footedness.Right;   // :1571
    public float MaxSprintSpeed { get; init; } = 8.4f;                   // :1573
    public float Acceleration { get; init; } = 6.8f;                     // :1574
    public float AgilityTurnRate { get; init; } = 9.5f;                  // :1575
    public float StaminaCapacity { get; init; } = 1.0f;                  // :1576
    public float FootAccuracy01 { get; init; } = 0.82f;                  // :1577
    public float ShotPowerMax { get; init; } = 31.0f;                    // :1578
    public float FirstTouch01 { get; init; } = 0.82f;                    // :1579
    public float Balance01 { get; init; } = 0.80f;                       // :1580
    public float Strength01 { get; init; } = 0.78f;                      // :1581
    public float ReachRadius { get; init; } = 0.75f;                     // :1582
    public float ReactionDelaySeconds { get; init; } = 0.08f;            // :1583
    public float Composure01 { get; init; } = 0.80f;                     // :1584
    public float GoalkeepingReflex01 { get; init; } = 0.82f;             // :1585
}
```

**There is no 1..99 attribute here and no attribute-change API.** The 1..99 values live in
`src/FootballSim.World/Players/PlayerProfile.cs` (`PlayerAttributeState.Current`, hard range
`AttributeMetadata.MinimumValue = 1` .. `MaximumCeiling = 99`, `AttributeDefinitions.cs:154-167`). The bridge
maps them (plan §4.2 table; `AttributeMapper.cs` WT clamps every field into the ranges in §1.12/§3.2).

### 1.4 `PlayerTendencies` + baselines — `CorePrimitives.cs:1612`, baselines `:1593`

All nine axes are `init`-only floats, valid range 0..1, neutral values are the baselines so a default set
behaves exactly as pre-A7.6:

| property (`init`) | default = baseline (`:1595-1609`) |
| --- | --- |
| `RiskTolerance01` | 0.55 |
| `DirectPassPreference01` | 0.55 |
| `ShootingAppetite01` | 0.60 |
| `DribblePreference01` | 0.50 |
| `PositionalDiscipline01` | 0.70 |
| `PressingAggression01` | 0.60 |
| `CrossPreference01` | 0.55 (A7.6) |
| `ScanAppetite01` | 0.50 (A7.6) |
| `SweepAggression01` | 0.50 (A7.6) |

`PlayerTendencyProfile.ForRole(TacticalRole)` (`:1658`) and `For(TacticalRole, PlayerArchetype)` (`:1664`)
produce role presets; `For(..., PlayerArchetype.None)` is exactly `ForRole`.

### 1.5 Enums

```csharp
public enum TacticalRole { Goalkeeper, CenterBack, FullBack, DefensiveMidfielder,
                           CentralMidfielder, Winger, Striker }             // CorePrimitives.cs:829

public enum PlayerArchetype { None = 0, Playmaker, BallWinner, InvertedFullBack,
                              TouchlineWinger, InsideForward, TargetForward, SweeperKeeper } // :851

public enum Footedness { Right, Left }                                       // :1559
public enum MatchPhase { PreKickoff, FirstHalf, HalfTime, SecondHalf, GoalScored, ThrowIn,
                         GoalKick, CornerKick, FreeKick, PenaltyKick, FullTime } // :1299
public enum MatchPeriod { FirstHalf, SecondHalf }                            // :1320
public enum TeamId { Home = 0, Away = 1 }                                    // :159
public enum KickIntentType { None = 0, GroundPass, LoftedPass, ThroughPass, LobbedThroughPass,
                             DrivenPass, Cross, Shot, CurledShot, ChipShot, TrivelaShot,
                             Header, Clearance }                             // :878
public enum BallContactKind { Kick, Tackle, Collection, Save }               // :928
public enum RestartKind { None = 0, Kickoff, ThrowIn, GoalKick, CornerKick, FreeKick,
                          IndirectFreeKick, PenaltyKick }                    // :946
```

`KickIntents.IsPass(KickIntentType)` (`:903`) covers `GroundPass, LoftedPass, ThroughPass,
LobbedThroughPass, DrivenPass, Cross`; `IsShot` (`:911`) covers `Shot, CurledShot, ChipShot, TrivelaShot`.
**A header is neither a pass nor a shot** for every existing counter.

### 1.6 `FootballerState` — `src/FootballSim/FootballerLocomotion.cs:10`

```csharp
public sealed class FootballerState
{
    public required int Id { get; init; }                                 // :12
    public required TeamId Team { get; init; }                            // :13
    public required int ShirtNumber { get; init; }                        // :14
    public required TacticalRole Role { get; set; }                       // :15  <- mutable
    public required PlayerAttributes Attributes { get; init; }            // :16
    public required PlayerTendencies Tendencies { get; init; }            // :17
    public PlayerArchetype Archetype { get; init; } = PlayerArchetype.None; // :25
    public Vector3 Position { get; set; }                                 // :27
    public Vector3 PreviousPosition { get; set; }                         // :28
    public Vector3 Velocity { get; set; }                                 // :29
    public Vector2 FacingXZ { get; set; } = new(1f, 0f);                  // :30
    public float Stamina01 { get; set; } = 1.0f;                          // :31  <- only "condition" field
    public float Balance01 { get; set; } = 1.0f;                          // :32
    public float ControlQuality01 { get; set; } = 0.0f;                   // :33
    public float KickRecoveryTimer { get; set; } = 0.0f;                  // :34
    public float DribbleTouchTimer { get; set; } = 0.0f;                  // :35
    public float TackleRecoveryTimer { get; set; } = 0.0f;                // :36
    public bool IsJumping { get; set; }                                   // :37
    public bool IsDiving { get; set; }                                    // :38
    public int YellowCards { get; set; }                                  // :39
    public bool IsSentOff { get; set; }                                   // :40
    public bool IsSubstitutedOrInjured { get; set; }                      // :41
    public Vector3 TacticalAnchor { get; set; }                           // :42
    public FootballerCommand LastCommand { get; set; } = FootballerCommand.Idle; // :43
    public string LastExecutionDiagnostic { get; set; } = "Idle";         // :44
    public const float CapsuleRadius = 0.36f;                             // :46
    public const float PlayerHeight = 1.82f;                              // :47
    public bool IsActiveOnPitch => !IsSentOff && !IsSubstitutedOrInjured; // :49
    public bool AvailableToKick => IsActiveOnPitch && KickRecoveryTimer <= 0f
                                                  && TackleRecoveryTimer <= 0f; // :51
}
```

There is **no `Name`, no world-id, and no separate condition/strength field**. Initialisation-relevant
fields for a spec-driven player: `Id`, `Team`, `ShirtNumber`, `Role`, `Archetype`, `Attributes`,
`Tendencies`, `Stamina01` (and `PreferredFoot`, folded into `Attributes`). Everything else starts at its
default and is authoritative runtime state.

### 1.7 `BallContactEvent`, `BallContactAttempt`, `FootballerCommand`

`BallContactEvent` — `CorePrimitives.cs:987`:

```csharp
public readonly record struct BallContactEvent(int Tick, BallContactKind Kind, int PlayerId,
                                               TeamId Team, Vector3 BallPosition)
{
    public KickIntentType Intent { get; init; } = KickIntentType.None;   // :996
    public int? IntendedReceiverId { get; init; }                        // :1002
    public bool IsParry { get; init; }                                   // :1008
    public RestartKind RestartOrigin { get; init; } = RestartKind.None;  // :1016
    public bool IsDeliberatePlay => Kind is Kick or Tackle or Collection; // :1023
    public bool IsSaveOrDeflection => Kind == BallContactKind.Save;      // :1028
}
```

`BallContactAttempt` — `:1115`: `(int Tick, int PlayerId, TeamId Team, KickIntentType Intent,
bool WantedTackle, bool Executed, ContactRejectionReason Reason)` + `WantedKick`, `WantedContact`
(`ContactRejectionReason` at `:1089`). It exists only for *requested* kicks/tackles; a plain first touch is
not an attempt.

`FootballerCommand` — `:1195`: record struct `(Vector2 DesiredMoveDirectionXZ, Vector2
DesiredFacingDirectionXZ, bool Sprint, bool ShieldBall, bool RequestTackle, bool RequestJumpHeader,
bool RequestKeeperDive, Vector3 KeeperDiveDirection, KickIntentType KickType, Vector3 KickAimDirectionXZ,
float KickPower01, float RequestedCurveSpin)` + `int? IntendedReceiverId` (`:1215`) + `ReceptionIntent`
(`:1222`); `FootballerCommand.Idle` at `:1224`.

### 1.8 `MatchSimulationEngine` — `src/FootballSim/MatchEngine.cs`

Constructors:

| signature | HEAD line | notes |
| --- | --- | --- |
| `public MatchSimulationEngine(PreMatchConfig? config = null, PitchDimensions? pitch = null)` | `:145` | normal match; validates config when scenario is null |
| `public MatchSimulationEngine(MatchScenario scenario)` | `:155` | explicit-world fixture; validates the scenario, not the squad config |
| `private MatchSimulationEngine(PreMatchConfig config, PitchDimensions pitch, MatchScenario? scenario)` | `:162` | the real body |

Public properties (all getters unless stated; HEAD lines):

| member | type | line |
| --- | --- | --- |
| `CurrentTick` | `int { get; private set; }` | `:259` |
| `Pitch` | `PitchDimensions` | `:260` |
| `BallRadius` | `float` | `:266` |
| `Config` | `PreMatchConfig` | `:268` |
| `Ball` | `BallState` | `:269` |
| `Players` | `IReadOnlyList<FootballerState>` (backed by `List`) | `:270` |
| `PlayerStats` | `MatchPlayerPerformanceTracker { get; private set; }` | WT:283 only |
| `Rules` | `MatchRulesEngine` | `:271` |
| `Tactics` | `TeamTacticalCoordinator` | `:272` |
| `Communication` | `MatchCommunicationContext` | `:279` |
| `Possession` | `BallPossessionSnapshot` | `:282` |
| `LastContactAttempts` | `IReadOnlyList<BallContactAttempt>` (current tick only) | `:288` |
| `ContactLog` | `IReadOnlyList<BallContactEvent>` (bounded, `MaxContactLogEntries = 4096` `:301`) | `:299` |
| `DecisionTrace` | `DecisionTraceBuffer` | `:308` |
| `LastAiResetReason` | `AiResetReason?` | `:311` |
| `LastAiResetTick` | `int { get; private set; }` | `:314` |
| `AnchorRefreshCount` | `int { get; private set; }` | `:321` |
| `Statistics` | `MatchStatisticsTracker` (team-level) | `:324` |
| `ScanStats` | `ScanTelemetry` | `:333` |
| `TeamJobs` | `TeamJobCoordinator` | `:336` |
| `Analytics` | `MatchAnalyticsSummary` | `:350` |
| `LockedHumanController` | `HumanInputController? { get; private set; }` | `:351` |
| `IsSpectatorFastForwardActive` | `bool` | `:352` |
| `Scenario` | `MatchScenario?` | `:358` |

Public methods:

| signature | HEAD line |
| --- | --- |
| `public void StepTick()` | `:614` |
| `public void OverrideController(int playerId, IFootballerController controller)` | `:506` |
| `public IFootballerController GetController(int playerId)` | `:565` |
| `public FootballerObservation? GetLastObservation(int playerId)` | `:566` |
| `public AiWorkStats GetAiWorkStats()` | `:575` |
| `public int? GetBallResponder(TeamId team)` | `:327` |
| `public TeamBelief TeamBeliefOf(TeamId team)` | `:343` |
| `public TeamBelief TruthViewOf(TeamId team)` | `:349` |

**There is no `Reset()`, no `RunToFullTime()`, no `Substitute()`, no `AddPlayer()`, and no score/clock
setter.** A "restart" means constructing a new engine (or a `MatchScenario`, §2.5).

Per-tick order inside `StepTick()` (HEAD; the authoritative contract for any observer):

```
:620  if Rules.Phase == FullTime -> return (no tick, no clock, no events)
:622  CurrentTick++
:624-636 mark locked human unavailable if sent off/substituted (notify spectator mode)
:643  Tactics.ObserveRestart(...)                       // before any decision
:648  livePlay = !Rules.IsPlaySuspended
:650-843  if livePlay:
   :656  Tactics.ObservePossession(Possession, Ball, homeDirX, dt)
   :660-661 BallResponderElection.Update(players, ball, possession, humanPlayerId)
   :668  every PerceptionRefreshTicks: Tactics.UpdateTeamAnchors(...)
   :679-680 TeamJobCoordinator.WillRecompute -> UpdateTeamBeliefs()
   :686  line-call shifts; :689 TeamJobs.Update(...)
   :702  ElectSupportPresser(home/away)
   :708  Communication.Traps.Update(...) x2
   :725  Communication.Restarts.Update(...)
   :735-791 for each active player: build FootballerObservation, store, Decide(obs, dt), LastCommand
   :800-805 publish team calls (SourceType == AI only)
   :807-811 ExecutionSystem.UpdateLocomotionAndContacts(players, Ball, _executionRng, dt, ...)
   :816  Rules.StampRestartOrigin(ContactEvents)
   :821  ContactGeometry.Capture(tick, players, ball.Position)
   :825  Statistics.ApplyContacts(ContactEvents, CurrentTick)          // team totals
   :830  Communication.Combinations.ApplyContacts
   :831  AppendContactLog(ContactEvents)                                // bounded 4096
   :832  ApplyContactFeedback()
   :835  PossessionTracker.Update(players, Ball, ContactEvents, dt)
   :840  Communication.Combinations.ObservePossession(...)
   :842  BallPhysicsSolver.Step(Ball, dt)
:847-849 else (not live): PossessionTracker.Reset(); Statistics.ResetPassPhase()
:853-856 Rules.StepRules(players, Ball, Config.HalfDurationSeconds, dt,
                         livePlay ? ContactEvents : null, livePlay ? contactGeometry : null)
:858  ApplyResetHooks()                                  // phase-change AI resets / player-removed hooks
:860-861 if livePlay: ContactEvents.Clear()
:863  RecordTickAnalytics(homeDirX, livePlay)
```

### 1.9 `MatchRulesEngine` events — `src/FootballSim/RulesAndGoalkeeper.cs`

`MatchRuleEvent` (`:619`):

```csharp
public readonly record struct MatchRuleEvent(float MatchTimeSeconds, string EventType, TeamId Team,
                                             int? PlayerId, Vector3 Location, string Details)
{
    public int? ScorerPlayerId { get; init; }      // :633  attacking scorer, null for own goal/missing
    public int? OwnGoalPlayerId { get; init; }     // :636
    public bool IsOwnGoal => OwnGoalPlayerId.HasValue; // :639
}
```

`MatchRulesEngine.Events` is `public List<MatchRuleEvent> Events { get; } = new();` (`:758`) — a **cumulative,
mutable list** the engine appends to; it is cleared only by `StartScenario` (`:871`). Event types actually
emitted (all `Events.Add(new MatchRuleEvent(...))` sites):

| EventType | line | fields that matter |
| --- | --- | --- |
| `"Kickoff"` | `:831` | clock 0 |
| `"ScenarioStart"` | `:872` | clock = scenario clock |
| `"HalfTime"` | `:905` | clock ~halfDuration; `Team` = Away (restart team) |
| `"FullTime"` | `:911` | clock ~2*halfDuration |
| `"Goal"` | `:990` | `Team` = scoring team, `PlayerId` = physical last toucher, `ScorerPlayerId`, `OwnGoalPlayerId`, `Location` |
| `"YellowCard"` | `:1123` | `PlayerId` = carded tackler |
| `"RedCard"` | `:1119` | `PlayerId` = sent-off tackler |
| `"ThrowIn" / "GoalKick" / "CornerKick" / "FreeKick" / "PenaltyKick"` | `:1425` | `Team` = team awarded; `PlayerId` = designated taker; `EventType = restartPhase.ToString()` (`MatchPhase` names) |

Goal recording order: score increments `:979-980`, `AttributeGoal(ball, scoringTeam, out scorerId, out
ownGoalId)` `:984`, goal event `:990-995`, `Phase = MatchPhase.GoalScored`, `PhasePauseTimer = 0.5f`
(`:997-999`). There is **no assist field and no assist event anywhere in `src/FootballSim`**. Own-goal
attribution: a ball last touched by the scoring team's own player is the scorer; a save-deflected shot stays
the shooter's; anything else last touched by a defender is `OwnGoalPlayerId` (`:1063-1082`).

Other public rules surface used by the bridge/report: `Phase` `:746`, `Period` `:749`,
`MatchClockSeconds` `:751`, `HomeScore` `:752`, `AwayScore` `:753`, `RestartTeam` `:754`,
`RestartSpot` `:755`, `DesignatedSetPieceTakerId` `:756`, `PhasePauseTimer` `:757`,
`ActiveRestart` `:765`, `LastStampedRestartOrigin` `:772`, `AwaitingSecondTouchForGoal` `:778`,
`IsPlaySuspended` `:784`, `RestartAwaitingKick` `:790`, `GetHomeAttackDirectionX()` `:820`,
`StartMatch(players, ball)` `:822`, `StartScenario(clockSeconds, period, homeScore, awayScore, label)`
`:843` (forces `Phase = FirstHalf` at `:856`), `StepRules(...)` `:876`,
`EvaluateTackleFoul(tacklerId, victimId, contactLocation, severity, players, ball)` `:1089`,
`SetupKickoffPositions(players, ball, kickoffTeam, homeAttackDirX)` `:1500`.

### 1.10 Statistics (team-level today)

`MatchAnalyticsSummary` — `src/FootballSim/MatchEngine.cs:16` (all public `{ get; set; }`):
`TotalTicks`, `HomePossessionTicks`, `AwayPossessionTicks`, `HomePassesAttempted`, `AwayPassesAttempted`,
`HomePassesCompleted`, `AwayPassesCompleted`, `HomeShots`, `AwayShots`, `HomeGoals`, `AwayGoals`,
`HomeControlledPossessionTicks`, `AwayControlledPossessionTicks`, `HomeAverageBallTerritoryX`,
`AwayAverageBallTerritoryX`, `HomeAverageTeamWidthMeters`, `AwayAverageTeamWidthMeters`,
`HomeAttackingWidthMeters`, `AwayAttackingWidthMeters`; derived `HomePossessionShare`,
`HomeControlledPossessionShare`, `HomePassCompletionShare`, `AwayPassCompletionShare` (`:62-76`).

`MatchStatisticsTracker` — `src/FootballSim/MatchStatistics.cs:23`:

```csharp
public MatchStatisticsTracker(MatchAnalyticsSummary summary)                 // :35
public bool HasPassInFlight { get; }                                         // :41
public TeamId? PassInFlightTeam { get; }                                     // :44
public int? PassInFlightReceiverId { get; }                                  // :47
public void ResetPassPhase()                                                 // :53
public void ApplyContacts(IReadOnlyList<BallContactEvent>? contacts, int currentTick) // :59
public const float MaxPassCompletionSeconds = 6.0f;                          // :26
```

Counting rules (the exact model a per-player observer must mirror): a kick with a pass intent increments
`*PassesAttempted`; a pass completes when the **next control contact** (`Collection`/`Tackle`/`Save`) is by a
team-mate other than the passer, or when a team-mate kicks it on; a kick resets the flight; expiry after
6 s / 360 ticks. `IsShot` kicks increment `*Shots`. Nothing here is per-player.

### 1.11 `SimulationConfigValidation` — `src/FootballSim/SimulationConfigValidation.cs`

| signature | HEAD line | bounds enforced |
| --- | --- | --- |
| `public static void Validate(PreMatchConfig config, PitchDimensions pitch)` | `:33` | nulls; calls `ValidateMatchConfig`, `ValidatePitch` |
| `public static void ValidateMatchConfig(PreMatchConfig config)` | `:45` | `PlayersPerTeam` in `[1, 11]` (`MinPlayersPerTeam/MaxPlayersPerTeam`, `:22/:27`); `HalfDurationSeconds` finite, `> 0`, `<= 21600` (`MaxHalfDurationSeconds = 6h`, `:30`); `DesignatedHumanPlayerId` (when set) in `[1, 2*PlayersPerTeam]`; both `TeamTacticalProfile`s; `AiRuntimeConfig` |
| `public static void ValidatePitch(PitchDimensions pitch)` | `:85` | every dimension positive/finite; derived half-values finite; goal narrower than pitch; posts fit; penalty area inside half; goal area inside penalty area; penalty spot inside area and pitch; centre circle fits |
| `public static void ValidatePlayerAttributes(PlayerAttributes attributes, string name = "attributes")` | `:137` | `PreferredFoot` defined; `MaxSprintSpeed > 0`; `Acceleration >= 0` finite; `AgilityTurnRate > 0`; `StaminaCapacity > 0`; `FootAccuracy01/FirstTouch01/Balance01/Strength01/Composure01/GoalkeepingReflex01` in `[0,1]` finite; `ShotPowerMax > 0`; `ReachRadius > 0`; `ReactionDelaySeconds >= 0` finite |
| `public static void ValidateTendencies(PlayerTendencies tendencies, string name = "tendencies")` | `:164` | all nine `*01` fields in `[0,1]` finite |
| `public static void ValidateTacticalProfile(TeamTacticalProfile profile, string name = "profile")` | `:181` | nine `*01` fields in `[0,1]`; `CounterPressDurationSeconds` finite `>= 0` |
| `public static void ValidateBallPhysics(BallPhysicsParameters parameters)` | `:208` | positive mass/radius/density/critical speed, non-negative drag/magnus/spin/rolling/stop epsilon, restitution fields in `[0,1]` |
| `public static void ValidateLineups(PreMatchConfig config)` (WT) | WT:90 | see §3.2 |
| `private static void ValidateLineup(...)` (WT) | WT:98 | see §3.2 |

Helper semantics: `RequirePositive` = finite and `> 0`; `Require01` = finite and `[0,1]`;
`RequireFinite`; everything throws `ArgumentOutOfRangeException` with the field name (`:230-255`).

`AiRuntimeConfigValidation.Validate` (`src/FootballSim/AI/AiRuntimeConfig.cs:555`) adds its own range checks
(commitment/margins/ticks/candidates/scan fields); the bridge should pass `AiRuntimeConfig.Default` and not
touch it.

### 1.12 `MatchSetup.cs` — the UI option model, **not** a factory

`src/FootballSim/MatchSetup.cs` contains no match construction. It is:

```csharp
public sealed record MatchPositionOption(string Label, string ShirtNumber, int? PlayerId) // :11
{ public string DisplayLabel => ...; }                                                   // :13
public static class MatchPositions {                                                     // :20
    public static readonly IReadOnlyList<MatchPositionOption> All;   // :22 (12 entries: "None", GK #1 ... LW #11)
    public const int DefaultPlayerId = 9;                            // :39
    public static MatchPositionOption Default { get; }               // :41
    public static MatchPositionOption Find(int? playerId);           // :44
    public static int IndexOf(int? playerId);                        // :50
    public static int ResolveInspectedPlayerId(int? humanPlayerId, int playerCount); // :68
}
public static class MatchPresets {                                                     // :86
    public const int DefaultHalfLengthMinutes = 4;                    // :88
    public static readonly IReadOnlyList<int> HalfLengthMinuteOptions; // :90
    public static int ClampHalfLengthMinutes(int minutes);            // :95
    public static string DescribeHalfLength(int minutes);             // :111
}
public sealed class MatchSetupOptions {                                                // :118
    public const float DefaultHalfDurationSeconds = 240f;             // :120
    public int? HumanPlayerId { get; init; } = MatchPositions.DefaultPlayerId; // :122
    public float HalfDurationSeconds { get; init; } = 240f;           // :123
    public bool DebugMode { get; init; }                              // :129
    public bool IsSpectatorMatch => HumanPlayerId is null;            // :131
    public MatchPositionOption Position => MatchPositions.Find(HumanPlayerId); // :133
    public int HalfLengthMinutes => ...;                              // :135
}
```

The real match factories are `MatchSimulationEngine`'s two public ctors, `MatchScenario` +
`ScenarioRunner.Run/RunUntil` (`src/FootballSim/Scenarios/ScenarioRunner.cs:72/:93`) and, for the world,
`WorldMatchBridge.PrepareMatch/CreateEngine/RunToFullTime/SimulateHeadless/BuildLiveMatchReport`
(WT `src/FootballSim.World/Bridge/WorldMatchBridge.cs:118/:223/:240/:253/:274/:295`).

`MatchScenario` (the existing full-replacement precedent, important for `MatchPlayerSpec` design) —
`src/FootballSim/Scenarios/MatchScenario.cs`:

```csharp
public sealed class ScenarioPlayer {                       // :37
    public required int Id { get; init; }                  // :39
    public required TeamId Team { get; init; }             // :40
    public required TacticalRole Role { get; init; }       // :41
    public int ShirtNumber { get; init; }                  // :47
    public Vector3 Position { get; init; }                 // :49
    public Vector3 Velocity { get; init; }                 // :50
    public Vector2 FacingXZ { get; init; } = new(1f, 0f);  // :51
    public float Stamina01 { get; init; } = 1f;            // :52
    public PlayerAttributes Attributes { get; init; } = new();        // :55
    public PlayerTendencies? Tendencies { get; init; }     // :58
    public PlayerArchetype? Archetype { get; init; }       // :66
    public bool IsActiveOnPitch { get; init; } = true;     // :68
    public IFootballerController? Controller { get; init; }// :75
    // WithAttributes / WithTendencies / WithArchetype / WithShirt / WithController / MovedTo / MovingAt :77-125
}
public sealed class MatchScenario {                        // :139
    public string Name; public ulong Seed; public PitchDimensions Pitch;
    public TeamTacticalProfile HomeProfile/AwayProfile; public AiRuntimeConfig Ai;
    public float HalfDurationSeconds { get; init; } = 3600f;   // :160
    public float MatchClockSeconds; public MatchPeriod Period; public int HomeScore/AwayScore;
    public int? HumanPlayerId; public Vector3 BallPosition/BallVelocity/BallAngularVelocity;
    public ScenarioBallSetup BallSetup; public int? BallOwnerPlayerId; public int? IntendedReceiverId;
    public TeamId? BallLastTouchedByTeam; public BallContactKind BallLastPlayKind;
    public KickIntentType BallLastPlayIntent; public int? BallLastPlayPlayerId;
    public List<ScenarioPlayer> Players { get; } = new();      // :202
    public MatchScenario Add(ScenarioPlayer p);                // :208
    public MatchScenario WithPlayer(ScenarioPlayer p);         // :216
    public MatchScenario AddRange(IEnumerable<ScenarioPlayer>); // :230
    public static ScenarioPlayer Player(int id, TeamId team, TacticalRole role, Vector3 position,
                                        int shirtNumber = 0);  // :237
    public PreMatchConfig BuildConfig();                       // :247 (carries Seed, PlayersPerTeam=clamp(max counts),
                                                               //        HalfDurationSeconds, DesignatedHumanPlayerId, profiles, Ai)
    public BallState CreateBallState(float ballRadius);        // :259
    public BallPossessionSnapshot CreatePossessionSnapshot();  // :313
    public void Validate();                                    // :341
    internal IReadOnlyList<ScenarioPlayer> ResolveShirtNumbers(); // :506
}
```

### 1.13 W5 types currently in the working tree

`MatchPlayerPerformance` / `MatchPlayerPerformanceTracker` — WT `src/FootballSim/MatchPlayerPerformance.cs`
(363 ln). Per-player line is a `sealed class` with public getters and `internal` setters:
`PlayerId`, `Team`, `ShirtNumber`, `Role`, `Name` (always `""` today), `Goals`, `Assists`, `Shots`,
`ShotsOnTarget`, `PassesAttempted`, `PassesCompleted`, `Tackles`, `Saves`, `YellowCards`, `RedCards`,
`StartingStamina01`, `EndingStamina01`, `MinutesPlayed`. Tracker API:

```csharp
public MatchPlayerPerformanceTracker(IReadOnlyList<FootballerState> players)     // :127
public IReadOnlyList<MatchPlayerPerformance> Players { get; }                    // :150
public MatchPlayerPerformance? Get(int playerId)                                 // :154
public void ApplyContacts(IReadOnlyList<BallContactEvent>? contacts, int currentTick) // :163
public void ApplyRuleEvents(IReadOnlyList<MatchRuleEvent>? events, int currentTick)   // :179
public void ResetPassPhase(int currentTick)                                      // :242
public void CaptureEnd(IReadOnlyList<FootballerState> players, float matchClockSeconds) // :257
public bool HasCapturedEnd { get; }                                              // :275
public const int AssistWindowTicks = 600;                                        // :106
```

`WorldMatchSetup` / `WorldMatchBridge` — WT `src/FootballSim.World/Bridge/WorldMatchBridge.cs`:
`WorldMatchSetup` public init props `FixtureId, Config, HomeClubId, AwayClubId, HomeProfile, AwayProfile,
HomeClubName, AwayClubName, HomeShirtPlayers, AwayShirtPlayers, HumanPlayerId, HumanEnginePlayerId,
HumanIsHome, MatchSeed, IsCupTie`. Static bridge: `PlayersPerTeam = 11` `:93`,
`PrepareMatch(WorldState, WorldFixture, SelectedLineup home, SelectedLineup away, PlayerId? humanPlayerId =
null, float halfDurationSeconds = 2700f, ulong? matchSeed = null)` `:118`,
`PrepareMatch(WorldState, WorldFixture, PlayerId? humanPlayerId = null, float halfDurationSeconds = 2700f)`
`:223`, `CreateEngine(WorldMatchSetup)` `:240`, `RunToFullTime(MatchSimulationEngine)` `:253`,
`SimulateHeadless(WorldState, WorldMatchSetup)` `:274`,
`BuildLiveMatchReport(WorldState, WorldMatchSetup, MatchSimulationEngine)` `:295`,
`FormationRoleOf(int shirtNumber)` `:349`.

`AttributeMapper` — WT `src/FootballSim.World/Bridge/AttributeMapper.cs`:
`ToAttributes(WorldPlayer)` `:100`, `ToTendencies(WorldPlayer, TacticalRole, PlayerArchetype)` `:145`,
`ToMatchPlayerSpec(WorldPlayer, TacticalRole, PlayerArchetype, float initialStamina01)` `:225`.
Engine-range constants `:34-92` match the plan §4.2 mapping table (e.g. sprint 6.6..9.6, reach 0.68..0.84,
strength 0.45..0.96, shot power 24..35.5, first touch 0.48..0.96, composure 0.45..0.96, GK reflex
0.45..0.96, reaction delay 0.04..0.16). All mapping is linear over the world 1..99 current value and every
output is clamped, so `SimulationConfigValidation` cannot throw.

`MatchRatingCalculator` — WT `src/FootballSim.World/Bridge/MatchRatingCalculator.cs`:
`MatchRatingInput` record struct `:31`, `Rate(...)` `:123`, `Rate(in MatchRatingInput)` `:159`,
`RateTeam(...)` `:243`, constants `MinimumRating = 4.0f :72`, `MaximumRating = 10.0f :75`,
`NotPlayedRating = 0f :69`. Rating uses base 6.4 + result swing + goals/assists/SoT/tackles/saves + pass
ratio + possession + clean-sheet/conceded penalties + role shot penalties, clamped 4..10.

---

## 2. Canonical headless match loop

### 2.1 The loop every existing test uses

```csharp
// 1. Config: everything the engine needs. HalfDurationSeconds is PER HALF.
var config = new PreMatchConfig
{
    Seed = 20260818UL,
    PlayersPerTeam = 11,
    HalfDurationSeconds = 240f,               // 240 s halves; 5400 = 90 min
    DesignatedHumanPlayerId = null,           // spectator = all AI
    HomeProfile = TeamTacticalProfile.PossessionControl,
    AwayProfile = TeamTacticalProfile.DirectCounterattack,
    // W5: HomeLineup = IReadOnlyList<MatchPlayerSpec> (11), AwayLineup = ...
};

// 2. Construct: validates, builds squads, places kickoff, assigns formations.
var engine = new MatchSimulationEngine(config);          // MatchEngine.cs:145

// 3. Step to full time. Always bound the loop; there is no engine-owned run loop.
int guard = 0;
while (engine.Rules.Phase != MatchPhase.FullTime && guard++ < 30000)
    engine.StepTick();

// 4. Assert / read.
Assert.Equal(MatchPhase.FullTime, engine.Rules.Phase);
Assert.InRange(engine.Rules.MatchClockSeconds, 480f, 481f);   // ~2 * HalfDurationSeconds
var score = (engine.Rules.HomeScore, engine.Rules.AwayScore);
var events = engine.Rules.Events;                              // cumulative: Kickoff/Goal/HT/FT/restarts/cards
var teamStats = engine.Analytics;                              // possession/passes/shots (team level)
var players = engine.Players;                                  // final stamina, cards, IsSentOff, ...
var perPlayer = engine.PlayerStats.Players;                    // W5: per-player lines
```

Concrete citations for this shape:
`tests/FootballSim.Tests/MatchSetupTests.cs:30-36` (5 s halves, loop guarded 900, asserts `HalfTime` and
clock 4.9-5.1); `tests/FootballSim.Tests/ReplayAndCoverageTests.cs:156-220` (12 s halves through `HalfTime`
-> `SecondHalf` -> `FullTime`, asserts exactly one HT and one FT event, asserts full time is terminal:
30 further `StepTick()` calls change nothing); `tests/FootballSim.Tests/AuditRegressionTests.cs:439-442`;
`tests/FootballSim.Tests/AI/A9AblationTests.cs:128-134` (`RunToFullTime` helper with max ticks
`(int)(HalfSeconds * 2.25f * 60f) + 1200`); `tests/FootballSim.Tests/AI/CombinationScenarioTests.cs:163-168`;
`tests/FootballSim.Tests/Scenarios/ScenarioSetupTests.cs:385-388`.

### 2.2 Squads as built today (`InitializeSquads`, HEAD `MatchEngine.cs:360-414`)

```csharp
int idCounter = 1;
foreach (TeamId team in new[] { TeamId.Home, TeamId.Away })
{
    for (int shirt = 1; shirt <= _config.PlayersPerTeam; shirt++)
    {
        int playerId = idCounter++;                                     // home 1..N, away N+1..2N
        var (role, _, _) = TeamTacticalCoordinator.GetFormationRoleAndSlot(shirt, _config.PlayersPerTeam);

        PlayerArchetype archetype = _config.Ai.EnableArchetypes
            ? PlayerArchetypeProfile.ForShirt(role, shirt, _config.PlayersPerTeam)
            : PlayerArchetype.None;

        var player = new FootballerState
        {
            Id = playerId, Team = team, ShirtNumber = shirt, Role = role, Archetype = archetype,
            Attributes = new PlayerAttributes {
                // deterministic footedness per shirt
                PreferredFoot = shirt is 3 or 7 or 11 ? Footedness.Left : Footedness.Right
            },
            Tendencies = PlayerTendencyProfile.For(role, archetype)
        };

        SimulationConfigValidation.ValidatePlayerAttributes(player.Attributes, $"Player #{playerId}");
        SimulationConfigValidation.ValidateTendencies(player.Tendencies, $"Player #{playerId}");
        _players.Add(player);

        if (_config.DesignatedHumanPlayerId == playerId)
        {
            var humanCtrl = new HumanInputController(playerId, _communication);
            LockedHumanController = humanCtrl;
            _controllers[playerId] = humanCtrl;
        }
        else if (role == TacticalRole.Goalkeeper)
            _controllers[playerId] = new GoalkeeperController(_pitch, _config.Ai);
        else
            _controllers[playerId] = new TacticalUtilityAiController(_pitch, _communication, _config.Ai);
    }
}
```

What it reads / what the config does **not** carry:

- **Names:** none. `FootballerState` has no name; the engine has no display-name concept.
- **Ids/shirts:** ids are assigned by loop order, not by anything in the config: home ids `1..N`, away ids
  `N+1..2N` (11v11: home 1-11, away 12-22 — confirmed by
  `tests/FootballSim.Tests/PresentationAndConfigTests.cs:220-230`: id 23 rejected, id 22 accepted,
  5-a-side human id 10 is an away id). Shirt numbers are `1..N` **per team**.
- **Roles/formation:** `TeamTacticalCoordinator.GetFormationRoleAndSlot(shirt, teamSize)`
  (`src/FootballSim/TacticsAndTeamAI.cs:629-658`) is the one table: shirt 1 = Goalkeeper; shirts 2/3 =
  FullBack; 4/5 = CenterBack; 6 = DefensiveMidfielder; 7/11 = Winger; 8/10 = CentralMidfielder; 9 = Striker
  (5v5 has a reduced table). There is no formation selector in `PreMatchConfig`.
- **Formation ownership:** after `StartMatch`, the ctor calls
  `_tacticalCoordinator.AssignFormations(_players, _config.PlayersPerTeam, fromPositions: false, ...)`
  (HEAD `:215-217`) -> `TeamFormation.AssignFromShirts(players, teamSize)`
  (`src/FootballSim/TacticsAndTeamAI.cs:120-131`, `src/FootballSim/NominalFormation.cs:103-114`), which uses
  `player.ShirtNumber` for the slot coordinates and `player.Role` for the slot role, skipping keepers.
- **Attributes:** defaults only (`new PlayerAttributes { PreferredFoot = ... }`), unless a W5 lineup supplies
  them.
- **Tendencies:** `PlayerTendencyProfile.For(role, archetype)`; archetype per shirt from
  `PlayerArchetypeProfile.ForShirt(role, shirt, N)` when `AiRuntimeConfig.EnableArchetypes` is on.
- **Footedness:** deterministic by shirt (`3,7,11 => Left`, else Right) unless the W5 spec overrides it.
- **Tactics:** `Config.HomeProfile`/`AwayProfile` are passed to `TeamTacticalCoordinator` and read every tick
  by team AI; `HomeProfile`/`AwayProfile` default to `PossessionControl`/`DirectCounterattack`. Their `Name`
  is a tactical-style label, not a club name.
- **Team identity/colour:** absent. Only `TeamId.Home/Away`. Club names, colours and fixtures are
  `FootballSim.World` concepts (`CareerMatchContext` has `HomeClubName/AwayClubName`; WT `WorldMatchSetup`
  repeats them; kit colours live on `WorldClub` in the world pack).

### 2.3 Kickoff placement and its shirt-number dependencies

`MatchRulesEngine.StartMatch` (`RulesAndGoalkeeper.cs:822-832`) calls
`SetupKickoffPositions(players, ball, TeamId.Home, homeAttackDirX)` (`:1500-1564`):

```csharp
ball.Position = (0, _ballRadius, 0); ...
ActiveRestart = RestartKind.Kickoff;
int teamSize = players.Count / 2;                                       // :1527  <- total/2
foreach (var p in players) {
    if (!p.IsActiveOnPitch) continue;
    float sideDir = p.Team == TeamId.Home ? -homeAttackDirX : homeAttackDirX;
    var (_, normX, normZ) = TeamTacticalCoordinator.GetFormationRoleAndSlot(p.ShirtNumber, teamSize);
    ...
    bool isKickoffCandidate = teamSize >= 8 ? p.ShirtNumber == 8 : p.ShirtNumber == 4; // :1541
    if (p.Team == kickoffTeam && isKickoffCandidate && !assignedKickoffTaker) { ... DesignatedSetPieceTakerId = p.Id; }
}
```

So the kickoff taker in 11v11 is **shirt 8** (a CentralMidfielder in the formation table). A lineup that
does not use `ShirtNumber = 1..N` per team would produce nonsense kickoff positions/taker; a lineup whose
counts are not exactly `N` per team makes `teamSize = players.Count / 2` disagree with the
`_config.PlayersPerTeam` passed to `AssignFormations`.

Half time: `StepRules` sets `Phase = HalfTime`, `PhasePauseTimer = 0.5f`, `RestartTeam = Away`
(`:900-907`); on resume `ResumePlayFromRestart` (`:1482-1498`) sets `Period = SecondHalf`, `Phase =
SecondHalf`, and calls `SetupKickoffPositions` again for the away kickoff. Full time: `Phase = FullTime` and a
`"FullTime"` event (`:908-913`); `StepTick` then returns immediately for ever (HEAD `:620`).

### 2.4 Match-end detection for the post-match report

```csharp
bool finished = engine.Rules.Phase == MatchPhase.FullTime;     // terminal; further StepTick() is a no-op
float clock  = engine.Rules.MatchClockSeconds;                 // ~2 * Config.HalfDurationSeconds
int home     = engine.Rules.HomeScore, away = engine.Rules.AwayScore;
var ft      = engine.Rules.Events[^1];                         // a "FullTime" MatchRuleEvent is appended
```

`StepTick` is idempotent after full time: `ReplayAndCoverageTests.cs:205-214` asserts tick, event count and
clock are unchanged after 30 further steps. The W5 observer captures ending stamina exactly at the tick full
time is raised (`MatchEngine.cs` WT:911-915: `ApplyRuleEvents(...)` then `CaptureEnd(...)` if
`Phase == FullTime && !HasCapturedEnd`), so a caller may keep stepping without moving the report.

### 2.5 The scenario runner loop (alternative construction)

`src/FootballSim/Scenarios/ScenarioRunner.cs:93-152`:

```csharp
ScenarioRunResult result = ScenarioRunner.RunUntil(
    scenario,
    stopCondition: engine => false,
    maxTicks: 20000,
    engine: null,               // or an existing engine
    traceDecisions: false);
// result.Engine, result.TicksRun, result.ReachedFullTime, result.ContactAttempts,
// result.Contacts (copy of ContactLog), result.RuleEvents (copy of Rules.Events), result.Decisions
```

`Run(scenario, ticks, engine?, traceDecisions?)` `:72` is the fixed-budget wrapper. It stops at full time
and never throws on budget exhaustion (only negative budgets throw).

### 2.6 Runtime cost (why bridge tests must use short halves)

Recorded evidence for the shipped 11v11 build (`artifacts/advanced-ai/ai68-11v11.txt:1-7`): a **90-minute**
match (clock 5400 s) is **326,656 ticks** and took **96,596 ms** (~97 s) on this machine, with a per-tick
mean of 320.8 us (`artifacts/advanced-ai/ai68-perf-1.txt:8-12`). The extra ~2,656 ticks over 324,000 are
paused restart/half-time ticks (pauses do not advance the clock). Therefore:

- A bridge unit test must pass a small `halfDurationSeconds` (the W5 test file uses
  `ShortHalfSeconds = 120f` for the full-match test and 30-90 s elsewhere:
  `tests/FootballSim.World.Tests/Bridge/WorldMatchBridgeTests.cs:23,84,122,150,186,215`).
- The production path may use the real 2700 s default, but a career live match then costs ~1.6 min of CPU per
  match in Release on this machine. Do not put a 2700 s match in the W5 gate.

---

## 3. The W5 additive hook: exactly where it lands

### 3.1 Insertion points (as implemented in the WT; verify, do not re-invent)

Three files change in `src/FootballSim`; nothing else should.

**(A) Types — `CorePrimitives.cs`.** `PreMatchConfig.HomeLineup/AwayLineup` (WT `:1933/:1936`) and the new
`MatchPlayerSpec` record (WT `:1966`). Default `null` = pre-W5 behaviour. Both properties are `init`-only.

**(B) Validation — `SimulationConfigValidation.cs`.** `ValidateMatchConfig` calls `ValidateLineups(config)`
(WT `:78`), and the private per-lineup body is WT `:90-163`:

```csharp
public static void ValidateLineups(PreMatchConfig config)
{
    ArgumentNullException.ThrowIfNull(config);
    ValidateLineup(config.HomeLineup, config.PlayersPerTeam, nameof(config.HomeLineup));
    ValidateLineup(config.AwayLineup, config.PlayersPerTeam, nameof(config.AwayLineup));
}

private static void ValidateLineup(IReadOnlyList<MatchPlayerSpec>? lineup, int playersPerTeam, string name)
{
    if (lineup is null) return;
    if (lineup.Count != playersPerTeam)
        throw new ArgumentOutOfRangeException(name, lineup.Count,
            $"{name} must state exactly {playersPerTeam} players for a {playersPerTeam}-a-side match.");
    for (int index = 0; index < lineup.Count; index++)
    {
        MatchPlayerSpec spec = lineup[index] ?? throw new ArgumentOutOfRangeException(name, index, $"{name}[{index}] is null.");
        if (spec.ShirtNumber is int shirt && shirt != index + 1)
            throw new ArgumentOutOfRangeException(name, shirt,
                $"{name}[{index}] states shirt {shirt}; a lineup is ordered by shirt 1..{playersPerTeam}.");
        if (spec.Role is { } role && !Enum.IsDefined(role)) throw ...;
        if (!Enum.IsDefined(spec.Archetype)) throw ...;
        if (!float.IsFinite(spec.InitialStamina01) || spec.InitialStamina01 < 0f || spec.InitialStamina01 > 1f) throw ...;
        if (spec.Attributes is { } attributes) ValidatePlayerAttributes(attributes, $"{name}[{index}].Attributes");
        if (spec.Tendencies is { } tendencies) ValidateTendencies(tendencies, $"{name}[{index}].Tendencies");
        if (spec.PreferredFoot is { } foot && !Enum.IsDefined(foot)) throw ...;
    }
}
```

`Validate` is called from the private engine ctor **only when `scenario is null`** (HEAD `:168-174`); the
scenario ctor path validates the scenario instead. Consequence: lineups supplied together with a
`MatchScenario` are **ignored silently** (the scenario path never reads them, and `ValidateLineups` never
runs). Do not mix the two construction paths.

**(C) Squad construction — `MatchEngine.cs`, `InitializeSquads()`** (HEAD `:360-414`, WT `:374-442`). The WT
implementation:

```csharp
IReadOnlyList<MatchPlayerSpec>? lineup = team == TeamId.Home ? _config.HomeLineup : _config.AwayLineup;
for (int shirt = 1; shirt <= _config.PlayersPerTeam; shirt++)
{
    int playerId = idCounter++;
    var (formationRole, _, _) = TeamTacticalCoordinator.GetFormationRoleAndSlot(shirt, _config.PlayersPerTeam);
    MatchPlayerSpec? spec = lineup is null ? null : lineup[shirt - 1];

    TacticalRole role = spec?.Role ?? formationRole;
    PlayerArchetype archetype = spec is null
        ? (_config.Ai.EnableArchetypes ? PlayerArchetypeProfile.ForShirt(role, shirt, _config.PlayersPerTeam)
                                       : PlayerArchetype.None)
        : spec.Archetype;
    PlayerAttributes attributes = spec?.Attributes ?? new PlayerAttributes { PreferredFoot = ... };
    if (spec?.PreferredFoot is { } foot && attributes.PreferredFoot != foot)
        attributes = WithPreferredFoot(attributes, foot);

    var player = new FootballerState {
        Id = playerId, Team = team, ShirtNumber = shirt, Role = role, Archetype = archetype,
        Attributes = attributes,
        Tendencies = spec?.Tendencies ?? PlayerTendencyProfile.For(role, archetype),
        Stamina01 = spec?.InitialStamina01 ?? 1.0f
    };
    SimulationConfigValidation.ValidatePlayerAttributes(player.Attributes, $"Player #{playerId}");
    SimulationConfigValidation.ValidateTendencies(player.Tendencies, $"Player #{playerId}");
    _players.Add(player);
    // human lock / keeper / AI controller selection unchanged
}
```

Byte-identical-when-null argument: every `spec?.X ?? generatedX` fallback resolves to exactly the pre-W5
expression; `Stamina01 = 1.0f` equals `FootballerState`'s default; `WithPreferredFoot` only runs when a spec
states a different foot; no RNG is touched; ids/shirts/controller selection are unchanged. (Still must be
proved by the existing 1423 tests — §8.)

**(D) Observer — `MatchPlayerPerformanceTracker`** (new file) constructed at the end of the engine ctor
after the squads exist (WT `MatchEngine.cs:260-261`), exposed as `PlayerStats` (WT `:283`), fed once per live
tick from the same contacts as `Statistics` (WT `:876`), reset on non-live ticks (WT `:900`), fed the new
rules events after `StepRules` (WT `:911`), and closing the lines at full time (WT `:914`). Details in §4.

**Ordering constraints:** the tracker must be built after `InitializeSquads`/`InitializeScenarioSquads` and
after `StartMatch`/`StartScenario` (it consumes the start-of-match events), and its per-tick contact feed must
be **before** `_executionSystem.ContactEvents.Clear()` (HEAD `:861`, WT `:920`).

### 3.2 What a `MatchPlayerSpec` needs to fully replace a generated squad member

| `FootballerState` field | spec source | fallback when null | notes |
| --- | --- | --- | --- |
| `Id` | — | loop `idCounter` | not spec-controlled; ids must stay home 1..N, away N+1..2N |
| `Team` | — | loop team | not spec-controlled |
| `ShirtNumber` | `ShirtNumber` (validated only) | loop shirt | engine uses the loop shirt, not the spec value |
| `Role` | `Role` | `GetFormationRoleAndSlot(shirt, N).Role` | drives keeper-controller choice and formation slot role |
| `Archetype` | `Archetype` | `ForShirt` if `EnableArchetypes`, else `None` | folded into tendencies only when `Tendencies` is null |
| `Attributes` | `Attributes` | `new PlayerAttributes { PreferredFoot = shirt rule }` | validated by `ValidatePlayerAttributes` |
| `Tendencies` | `Tendencies` | `PlayerTendencyProfile.For(role, archetype)` | validated by `ValidateTendencies` |
| `Stamina01` | `InitialStamina01` | `1.0f` | in-match model clamps to `[0.15, 1]` on drain, `<= 1` on recovery |
| `PreferredFoot` | `PreferredFoot` | shirt rule (`3,7,11 => Left`) | folded into `Attributes` by copy helper |
| display name | `Name` | — | **not stored anywhere in the match model** (see trap T2) |
| position/facing/velocity | — | kickoff placement | `SetupKickoffPositions` runs regardless |
| controller | — | human lock, keeper, or utility AI | not spec-controlled |

A lineup is a **complete squad replacement**, not a patch: lengths must be exactly `PlayersPerTeam` for each
team, ordered shirt 1..N; the `null` list means "generate that side". A side may be generated while the other
is supplied (independent properties), so a partially external match is legal.

### 3.3 Invariants that `InitializeSquads` / validation / kickoff assume

1. `N = PlayersPerTeam` in `[1, 11]` (`SimulationConfigValidation:22,27,49`).
2. Each lineup, when non-null, has exactly `N` non-null items, index `i` = shirt `i+1`
   (`ValidateLineup`; engine indexes `lineup[shirt-1]` with no bounds check).
3. Ids are allocated by loop order, not from specs: home `1..N`, away `N+1..2N`. `DesignatedHumanPlayerId`
   must be one of those (`ValidateMatchConfig:64-74`) and is what the engine compares against the generated
   id (`MatchEngine.cs` HEAD `:398`, WT `:426`).
4. Shirt numbers are `1..N` per team. Kickoff placement and formation ownership both call
   `GetFormationRoleAndSlot(shirt, N)`; the kickoff taker is shirt 8 in 8+ a-side (`RulesAndGoalkeeper.cs:1541`),
   and kickoff placement derives `teamSize` from `players.Count / 2` (`:1527`).
5. Shirt 1 is the goalkeeper slot in the formation table (`TacticsAndTeamAI.cs:631`). If a spec overrides
   `Role` away from the formation role, the formation slot role and the shirt slot coordinates disagree; if
   no active player has `Role == Goalkeeper`, no `GoalkeeperController` is installed (`MatchEngine.cs` HEAD
   `:404-407`) and `TriggerSetPiece` goal-kick taker search finds no keeper (`RulesAndGoalkeeper.cs:1372-1386`).
   The bridge should pass `Role = FormationRoleOf(shirt)` (the WT bridge does exactly this:
   `WorldMatchBridge.cs:156-158,430-438`).
6. `PlayerAttributes` must satisfy §1.11 (validated twice for a supplied lineup: once in `ValidateLineups`,
   once in `InitializeSquads`). Mapper/patch code must clamp, never assume.
7. Tendencies must be nine finite `[0,1]` values.
8. Names are never validated or used: no invariant.
9. Attributes/tendencies objects are **not copied** by the engine; `FootballerState` holds the spec's
   instance. `PlayerAttributes`/`PlayerTendencies` are immutable (`init`), so sharing is safe; the lists
   themselves are only read during construction, so mutating a list afterwards cannot affect a constructed
   engine.
10. The human lock is independent of lineups: it is the **engine id**, not a world id. It may point into
    either xI (home 1..N or away N+1..2N).
11. `HalfDurationSeconds` is finite, `> 0`, `<= 21600`; the bridge should use a small value in tests and 2700
    in production.
12. Team profiles are validated 0..1 fields; the world manager's `TeamTacticalProfile` is the same type, so
    it is passed straight through (WT bridge does this).

---

## 4. Observer surface for `MatchPlayerPerformanceTracker`

### 4.1 Where each outcome exists today

| outcome | produced where | carries player id? | available to an observer? |
| --- | --- | --- | --- |
| goal (scorer) | `RulesAndGoalkeeper.cs:979-1001`; `AttributeGoal :1063-1082`; event `:990-995` | `MatchRuleEvent.ScorerPlayerId` (and `PlayerId` = physical last toucher; `OwnGoalPlayerId` for OGs) | yes, via `Rules.Events` (cumulative) |
| assist | **nowhere** — zero assist fields/events in `src/FootballSim` | — | **no**: derive from the contact stream |
| shot attempt | executed `Kick` contact with `KickIntents.IsShot`; `MatchStatistics.cs:95-98` counts team shots | `BallContactEvent.PlayerId` | yes, per tick via contacts |
| pass attempt / completion | `MatchStatistics.cs:68-115` (team totals only, by the same rules) | `BallContactEvent.PlayerId` | yes, per tick, but must mirror the completion rule |
| tackle (successful) | `BallContactKind.Tackle` emitted only when the standing tackle wins the ball (`FootballerLocomotion.cs:1265`) | `BallContactEvent.PlayerId` | yes |
| tackle attempts / refused | `BallContactAttempt` list (`FootballerLocomotion.cs:901-952`) exposed as `LastContactAttempts` (HEAD `MatchEngine.cs:288`) | `BallContactAttempt.PlayerId` | **only for the current tick** — must be consumed online |
| save | `BallContactKind.Save` emitted at `FootballerLocomotion.cs:1012` (clean catch), `:1037` (parry), `:1074` (aerial claim), `:1094` (punch); `IsParry` set for deflections | `BallContactEvent.PlayerId` | yes; **includes catches/claims of crosses**, not just shot saves |
| cards | `MatchRuleEvent` `YellowCard`/`RedCard` (`RulesAndGoalkeeper.cs:1119/:1123`); also `FootballerState.YellowCards/IsSentOff` (`:1115-1118`) | yes | yes |
| stamina (ending) | `FootballerState.Stamina01`; drain/recover each live tick (`FootballerLocomotion.cs:368-372`, floor 0.15, fatigue factor `:397`) | per player object | yes at full time |
| minutes | no substitution model; everyone active plays the whole match; `MatchClockSeconds` at FT | via player list | yes, with the red-card caveat |
| corners/fouls/offsides | not in `Analytics`; only restart events: `"CornerKick"`, `"FreeKick"`, `"PenaltyKick"` (`RulesAndGoalkeeper.cs:1425`) | event `Team`, taker id | derivable (count event types), but **fouls vs offside free kicks need the `Details` text** ("Free Kick" vs "Offside against Player #x") |
| shots on target | **no state anywhere**; only a goal tells you a shot was on target | — | **no**: approximate (goal off the player's last shot), or omit |
| shots blocked / deflected / off target | no distinct events; any next touch looks like a collection/kick | — | no |
| own goals | `Goal` event with `OwnGoalPlayerId`, scorer null | yes | yes (must decide attribution) |
| injuries | the engine models no injuries at all | — | no (empty list is correct) |
| substitutions | no mechanism; `IsSubstitutedOrInjured` is set only by the scenario path (`MatchEngine.cs` HEAD `:503`) | — | no (empty list is correct) |
| penalty shoot-out | engine has no shoot-out phase; a level cup tie is unresolved by the engine | — | must be synthesized by the bridge (WT does) |

### 4.2 What an observer sees each tick

Inside `StepTick`, before the contacts are cleared:

```csharp
_executionSystem.ContactEvents   // List<BallContactEvent>: executed plays of THIS tick (cleared :282 each update)
_executionSystem.ContactAttempts // List<BallContactAttempt>: requested kicks/tackles of this tick
_contactGeometry                 // ContactGeometrySnapshot: positions/ball at the play (A1.4)
_rulesEngine.Events              // List<MatchRuleEvent>: cumulative, NEVER cleared by normal play
_players / Ball / _possessionTracker.Current / Analytics
```

Public read-only equivalents: `engine.ContactLog` (last <=4096 contacts, oldest dropped — **cannot** be used
to reconstruct a whole 90-minute match), `engine.LastContactAttempts` (current tick only),
`engine.Rules.Events`, `engine.Players`, `engine.Possession`, `engine.Analytics`.

### 4.3 Least invasive observation points (the WT implementation)

A tracker must be engine-owned to see per-tick contacts before they are cleared. Implement exactly at:

1. **Constructor**, after `_perceptionSystem` is built: `PlayerStats = new MatchPlayerPerformanceTracker(_players);`
   then `PlayerStats.ApplyRuleEvents(_rulesEngine.Events, 0);` to consume `Kickoff`/`ScenarioStart`
   (WT `MatchEngine.cs:260-261`).
2. **Contact feed**, in the live branch right after the team statistics (WT `:876`, HEAD `:825`):
   `PlayerStats.ApplyContacts(_executionSystem.ContactEvents, CurrentTick);`
3. **Suspension reset**, in the `!livePlay` branch (WT `:900`, HEAD `:848`): `PlayerStats.ResetPassPhase(CurrentTick);`
4. **Rules events**, immediately after `_rulesEngine.StepRules(...)` and before `ApplyResetHooks()`
   (WT `:911-915`): `PlayerStats.ApplyRuleEvents(_rulesEngine.Events, CurrentTick);` then, if
   `Phase == MatchPhase.FullTime && !HasCapturedEnd`, `PlayerStats.CaptureEnd(_players, Rules.MatchClockSeconds);`
5. Nothing else. No decision path may read it; no controller/observation/game logic may change; no
   `SeededRandom` call.

The tracker's pass/completion rule must be an exact mirror of `MatchStatisticsTracker.ApplyContacts`
(`MatchStatistics.cs:68-115`): team-mate control completes the pending pass; a team-mate's kick-on completes
it; any other play ends it; 6 s expiry; reset on whistle/restart. The WT tracker implements this
(`MatchPlayerPerformance.cs:277-354`) and additionally credits an assist when the goal's scorer was the
receiver of the last completed pass within `AssistWindowTicks = 600` (10 s).

### 4.4 Current WT tracker gaps / risks (for the implementer to fix or accept explicitly)

1. **`Name` is never populated.** `MatchPlayerSpec.Name` (set by `AttributeMapper.ToMatchPlayerSpec` from
   `WorldPlayer.DisplayName`) is dropped by the engine because `FootballerState` has no name field; the
   tracker builds rows with `string.Empty` (`MatchPlayerPerformance.cs:143`). The bridge does not need it
   (it maps shirt -> world `PlayerId`), but W6/W7 HUD name display must use the bridge's
   `HomeShirtPlayers`/`AwayShirtPlayers`, not `PlayerStats`. Either document that or add an additive
   engine-side name list; do not invent a name field on `FootballerState` (it is authoritative mutable state).
2. **`MinutesPlayed` is wrong for a sent-off player.** `CaptureEnd` sets `minutes` when
   `player.IsActiveOnPitch` at full time, else `0` (`MatchPlayerPerformance.cs:263-271`). A starter sent off
   at minute 30 gets 0 minutes; a player with `IsSubstitutedOrInjured` also gets 0. `MatchRuleEvent` already
   carries `MatchTimeSeconds` on the `RedCard` event, so track the card time per player. The W5 test
   `WorldMatchBridgeTests.cs:100` asserts `line.Minutes > 0` for every starter, so a red card makes it flaky.
3. **Assists can outlive their passage.** `ResetPassPhase` clears only the pending pass, not
   `_lastCompletedPasserId/_lastCompletedReceiverId/_lastCompletionTick`
   (`MatchPlayerPerformance.cs:242-248`); an intervening opponent possession does not clear the link, so a
   goal within 10 s after the team wins the ball back can credit a stale assist. Clear the link on any
   control contact by the other team (or narrow the window).
4. **`ShotsOnTarget` is a lower bound only** (incremented only when a goal is scored off the player's most
   recent shot, `:198-203`); non-scoring shots on target are invisible. Team stats compensate with
   `Math.Max(onTarget, goals)` (`WorldMatchBridge.cs:521`) but per-player SoT and the rating's SoT term are
   understated. Document or omit the rating SoT term.
5. **Saves count keeper claims/punches** (any `BallContactKind.Save`), so cross claims inflate `Saves` and
   `MatchRatingCalculator`'s save bonus. Acceptable if documented; a "shot save" cannot be distinguished
   without a behaviour change.
6. **Own goals are skipped for scoring** (`:190`: `if (ruleEvent.IsOwnGoal) break;`), so per-player goal sums
   can be less than `Rules.HomeScore/AwayScore`. Consumers must not assume equality (the W5 test asserts
   `<=`, `WorldMatchBridgeTests.cs:105-108`).
7. **A public `Rules.StartScenario()` after construction would desync the event cursor**:
   `ApplyRuleEvents` early-returns when `events.Count <= _appliedEventCount` (`:181`), and `StartScenario`
   calls `Events.Clear()` (`RulesAndGoalkeeper.cs:871`). No current caller does this after construction, but
   a cameo-with-carried-score path that tries it would silently stop receiving goals/cards.
8. **Tracker allocation is by highest player id** (`_byId = new MatchPlayerPerformance?[highestId + 1]`,
   `:131-137`). Engine squads are 1..2N so this is 23 slots; the scenario path allows arbitrary positive ids
   (a fixture using id 1,000,000 would allocate an 8 MB array of nulls). Fine today; note for scenario-heavy
   tooling.

Anything else needs a behaviour change and is out of bounds for W5: assists as first-class engine output,
shots-on-target state, substitutions, injuries, extra time/shoot-outs inside the engine, foul/offside
attribution per player, and per-player pass target inference beyond `IntendedReceiverId`.

---

## 5. Determinism rules for the bridge

### 5.1 What randomness the engine consumes and where the seed comes from

- Two `SeededRandom` streams, both derived from `Config.Seed`:
  `_executionRng = RandomStreams.Create(_config.Seed, RandomStream.Execution)` and
  `_perceptionRng = RandomStreams.Create(_config.Seed, RandomStream.Perception)`
  (`MatchEngine.cs` HEAD `:189-190`). `RandomStream.Decision` is reserved and unused
  (`CorePrimitives.cs:110-126`). Derivation is SplitMix64-finalizer over `seed + goldenRatio * (ordinate+1)`
  (`CorePrimitives.cs:136-157`).
- Consumers: execution RNG -> contact arbitration / first touch / tackles / keeper saves
  (`FootballerExecutionSystem.UpdateLocomotionAndContacts`, `FootballerLocomotion.cs:272-318`); perception
  RNG -> observation noise/scan (`PerceptionSystem.BuildObservation`, called per active player each live tick,
  `MatchEngine.cs` HEAD `:751-777`).
- No wall clock, no frame-rate dependence: `SimConstants.FixedDeltaTime = 1.0f / 60.0f`
  (`CorePrimitives.cs:9-14`); elapsed live ticks are the only clock; `FrameTiming.cs` is not referenced by the
  engine (0 grep hits).
- AI decisions are deterministic functions of the observation: `IFootballerController.Decide(in
  FootballerObservation, float dt)` has no RNG argument (`CorePrimitives.cs:1551-1556`); the human controller
  also draws no RNG (0 grep hits for `Random`/`SeededRandom` in `HumanInputController.cs`).
- The same config + same commands => bit-identical match. Proven by the recorded-command replay test:
  `ReplayAndCoverageTests.cs:94-145` records every `FootballerState.LastCommand` per tick and replays it into
  two independently constructed engines stepped interleaved, asserting every tick's ball position/velocity,
  every player position/velocity, score, phase and clock; and by the "same config twice" pattern in
  `tests/FootballSim.Tests/AI/A9AblationTests.cs:104-112,141-169`.
- The only engine input besides the config is the human command stream
  (`HumanInputController` properties) and `OverrideController` installations. A bridge that never wires input
  and never overrides controllers gets a deterministic match from `Seed` alone.

### 5.2 How the bridge gets its seed (WT)

`WorldMatchBridge.DeriveMatchSeed` = `WorldRng.For(world.Seed, WorldRandomStream.QuickSim)
.Fork((ulong)fixture.Id.Value).Seed` (`WorldMatchBridge.cs:453-455`). `WorldRng.For`/`Fork` are pure
functions of `(rootSeed, stream, ordinal)` and **fork does not advance the parent**
(`src/FootballSim.World/Core/WorldRng.cs:113-131`), so the bridge consumes no world stream. Same fixture +
same lineups => same live match; different fixture => different seed. The shoot-out uses a separate fork
(`WorldMatchBridge.cs:96,540`).

### 5.3 The human lock and what "no commands" means

- `PreMatchConfig.DesignatedHumanPlayerId` is validated to `[1, 2*N]` (`SimulationConfigValidation.cs:64-74`)
  and used in exactly two places:
  1. `InitializeSquads`: `if (_config.DesignatedHumanPlayerId == playerId)` installs a
     `HumanInputController(playerId, _communication)` instead of the AI keeper/utility controller
     (`MatchEngine.cs` HEAD `:398-403`, WT `:426-431`).
  2. `OverrideController`: the mid-match lock guards (`MatchEngine.cs` HEAD `:528-545`).
- `HumanInputController.Decide` (`HumanInputController.cs:366-573`) reads only its own properties and the
  observation. With no input it emits `DesiredMoveDirectionXZ = 0`, `DesiredFacingDirectionXZ =
  SelfFacingXZ`, `Sprint/Shield/RequestTackle/RequestJumpHeader/RequestKeeperDive = false`,
  `KickType = None`. **The AI does not take the locked player over** — an idle human stands still. That is
  the rule `AGENTS.md` states ("the AI must never take that player over").
- Implications for a bridge:
  - Locking a player is a **behaviour change** even with zero input: the player idles instead of playing, and
    he is excluded from the ball-responder election (`MatchEngine.cs` HEAD `:660-661`,
    `_ballResponderElection.Update(..., humanPlayerId)`); `ApplyContactFeedback` addresses only the human.
  - To have the AI play that shirt, either (a) set `DesignatedHumanPlayerId = null` (spectator), or (b) after
    constructing the engine with a lock, call `OverrideController(humanId, new TacticalUtilityAiController(
    engine.Pitch, engine.Communication, engine.Config.Ai))` **before the first tick**. Pre-match
    (`CurrentTick == 0`) any controller may be installed; from tick 1 the guards forbid handing the locked
    player to a non-human controller. Option (b) also clears `LockedHumanController` (`MatchEngine.cs` HEAD
    `:559-562`). This is the mechanism for "lock the slot for the report, let AI play him".
  - Human id mapping for a `1..N` home / `N+1..2N` away engine: home starting-slot `i` (0-based) -> id `i+1`;
    away starting-slot `i` -> id `N+i+1` (11v11: 12..22). Do **not** confuse this with the world's
    "matchday shirt number 1..18" (`CareerMatchContext.HumanShirtNumber`, `CareerMatchContext.cs:114-115`);
    that is 1..11 starters / 12..18 bench in world terms.
  - A locked human who is sent off: `StepTick` calls `LockedHumanController.NotifyPlayerUnavailableForMatch()`
    (`MatchEngine.cs` HEAD `:624-636`), which sets `IsSpectatorMode`; `IsSpectatorFastForwardActive` then
    reports true. Deterministic, but the player is still the installed controller.
  - A human on the bench has **no engine id** (only `1..N` per team exist) and cannot be locked; a full live
    match cannot contain him. That is why the plan defers mid-match substitution injection.
- Two identical configs (same `Seed`, same lineups, same human id and no input) produce identical matches.
  Two configs differing only in the human id do **not**: one player idles instead of playing, and the
  responder election changes — this is a deterministic but real behavioural difference, so a "spectator vs
  locked human" A/B is not a byte-identical comparison.

### 5.4 Determinism of the lineup path

Lineup order is fixed (index = shirt), ids are assigned by loop order, no RNG is used to build the squads,
and each `MatchPlayerSpec` is immutable. Two engines constructed from the same `PreMatchConfig` instance (or
two equal instances) have the same squad data and the same commands => the same match. A lineup list mutated
after construction cannot affect an engine (values were copied into `FootballerState`; the list is not
retained). The generated path and the lineup-null path are the same code with the same fallbacks (§3.1C).

---

## 6. Test map and conventions

### 6.1 `tests/FootballSim.Tests` — the match suite (must stay at 1423 green)

Counted from source: **119 `.cs` files**, **51,578 lines**, **1,262 `[Fact]`**, **35 `[Theory]`**, **108
`[InlineData]` rows**, plus `[MemberData]` rows: `A9AblationTests.AblationConfigs` 9 rows x 2 theories (18),
`ScenarioLibraryTests.ScenarioKeys` 10 rows x 3 theories (30), `RunPathSetTests.ReceivingDuties` 5 rows (5)
= 53. Total = 1262 + 108 + 53 = **1423**. Recorded baseline run: `WORLD_PROGRESS.md:138`
("**1423/1423 passed**, 1m24s"); the sprint guardrail repeats it at `WORLD_TASKS.md:92`,
`WORLD_RESUME.md:13-14,41,114`. (`AGENTS.md:34`'s 1121 and the plan's 1350 are stale.)

Root files (28): `Aib2CandidateSpaceTests 890`, `Aib2PassPhysicsTests 595`, `Aib2ReceptionPlanTests 369`,
`Aib2RunAndSpaceValueTests 426`, `Aib3CarryShotTests 693`, `Aib3JobTests 719`, `Aib3PassPhysicsTests 1514`,
`AibBoxSupportTests 723`, `AibCandidateScoringTests 678`, `AibCarrierShotRecycleTests 547`,
`AibPassSuccessTests 693`, `AibReceptionValueTests 513`, `AudFixCallOrderTests 401`, `AudFixIntentTests 516`,
`AudFixJobsEngineTests 759`, `AudFixModelsTests 418`, `AudFixScoringTests 343`, `AuditRegressionTests 4461`,
`BallPossessionTests 56`, `GameplayFeelTests 671`, `MatchSetupTests 77`, `PlayerDynamicsBehaviourTests 665`,
`PlayerDynamicsTests 401`, `PresentationAndConfigTests 329`, `ReplayAndCoverageTests 340`,
`SimulationPhaseGatesTests 392`, `TrainingDrillsTests 153`, `TrainingSessionTests 254`.

`AI/` (83): `A9AblationTests 173`, `A9BufferReuseTests 212`, `A9DefenceAblationTests 415`,
`A9IndividualAblationTests 710`, `A9PerceptionAblationTests 355`, `A9ReleaseConfigTests 185`,
`A9RenderedReviewFixTests 208`, `A9RunAblationTests 311`, `A9StylePresetTests 458`, `A9WorkLimitTests 223`,
`ActionValueScaleTests 98`, `AiResetTests 307`, `AiRuntimeConfigTests 547`, `BallTrajectoryTests 199`,
`BoxArrivalTests 230`, `CandidateGeneratorTests 520`, `CandidateKeyTests 225`, `CarrierDecisionGateTests 215`,
`CognitiveErrorTests 365`, `CombinationCoordinatorTests 1123`, `CombinationScenarioTests 204`,
`CoordinatedDefenceTests 268`, `CoverageRequestTests 366`, `DecisionExplanationTests 236`,
`DecoyValueTests 311`, `DefensiveLineModelTests 585`, `DeliveryChoiceTests 296`, `GoalkeeperClaimTests 483`,
`GoalkeeperDecisionTests 433`, `JobRegionScoringTests 164`, `JobTargetStructureTests 190`,
`LineDepthTests 346`, `NominalFormationTests 212`, `OffsideTacticsTests 501`, `OnBallActionSetTests 414`,
`PassInterceptionBlindSpotTests 1346`, `PassPowerSearchTests 189`, `PassSuccessModelTests 439`,
`PlayerArchetypeTests 887`, `PlayerCognitiveStateTests 151`, `PlayerMemoryTests 304`, `PressPolicyTests 815`,
`PressureFieldTests 319`, `RaisedDeliveryTests 456`, `RandomStreamTests 178`,
`ReceptionIntentExecutionTests 292`, `ReceptionPlannerTests 919`, `ReceptionScenarioTests 422`,
`ReceptionTouchModelTests 160`, `ReceptionValueModelTests 294`, `RestartCoordinatorTests 256`,
`RestartPolicyTests 348`, `RestartScenarioTests 292`, `RestartTestWorld 133` (helper, no tests),
`RunAdvertisementTests 904`, `RunPathSetTests 469`, `RunScoringTests 480`, `ScanPerceptionTests 277`,
`ScanPlannerTests 313`, `ScheduledDecisionTests 288`, `ScoutingTests 164`, `SetPieceDeliveryTests 158`,
`ShallowActionSearchTests 451`, `ShallowSearchScenarioTests 283`, `SwitchMarginTests 156`,
`SwitchRecognitionTests 504`, `SwitchScenarioTests 497`, `TeamBeliefTests 261`, `TeamCallBoardTests 255`,
`TeamCallPlannerTests 657`, `TeamCallPreferenceTests 468`, `TeamCallScenarioTests 421`,
`TeamContextTests 330`, `TeamJobCoordinatorTests 182`, `TeamShapeMetricsTests 307`,
`TimeToReachModelTests 598`, `TransitionSecurityTests 342`, `TrapCoordinatorTests 270`,
`TrapPolicyTests 303`, `TrapScenarioTests 400`, `TrapTestWorld 209` (helper), `TurnoverResponseModelTests 395`,
`TurnoverResponseTests 391`.

`Rules/` (3): `ContactTimeOffsideTests 197`, `GoalkeeperLawTests 432`, `GoalKickDistributionTests 114`.
`Scenarios/` (5): `CentreBackStepsOutTests 88`, `DecisionTraceTests 196`, `RunScenarioTests 324`,
`ScenarioLibraryTests 196`, `ScenarioSetupTests 414`.

Coverage read for this report (not the whole suite): `MatchSetupTests` (canonical short-half loop),
`ReplayAndCoverageTests` (full-time terminality + recorded-command replay), `AuditRegressionTests` (helpers,
engine construction, human lock), `A9AblationTests` (full-time helper, same-config determinism),
`PresentationAndConfigTests` (config/human-id validation, attribute validation), `ScenarioLibraryTests` and
`RunPathSetTests` (MemberData counts), `MatchScenario`/`ScenarioRunner`/`MatchSetup` sources.

### 6.2 `tests/FootballSim.World.Tests` — the world suite (W4 baseline 408/408)

30 `.cs` files, 14,550 lines, 339 `[Fact]` + 17 `[Theory]` with 69 `[InlineData]` rows = **408**. Verified
baseline: `WORLD_RESUME.md:9` ("408/408 green, ~29 s"). The project already references both
`FootballSim.World` and `FootballSim` (`tests/FootballSim.World.Tests/FootballSim.World.Tests.csproj:15-18`),
so bridge tests can construct the engine directly.

Files: `Career/CareerConfigTests 249`, `Career/CareerInboxTests 250`, `Career/CareerSessionTests 392`,
`Career/CareerTestHarness 593` (helper), `Career/SaveManagerTests 431`, `Career/TrainingPlannerTests 185`,
`Data/DefaultWorldPackTests 163`, `Data/TestWorldPacks 117` (helper), `Data/WorldPackLoaderTests 342`,
`Data/WorldPackPathsTests 63`, `Players/CoachReportTests 497`, `Players/GrowthEngineTests 994`,
`Players/IdentityEvaluatorTests 671`, `Players/PlayerGeneratorTests 711`,
`Simulation/ContractAndFinanceSystemTests 564`, `Simulation/LifecycleSystemTests 672`,
`Simulation/ManagerCarouselTests 443`, `Simulation/ScoutingSystemTests 360`,
`Simulation/SquadSelectorTests 434`, `Simulation/TransferMarketTests 547`,
`Simulation/WorldEcosystemTests 1113`, `Simulation/WorldQuickSimTests 653`,
`Simulation/WorldSeasonRunnerTests 885`, `World/CupSchedulerTests 478`, `World/ScheduleGeneratorTests 403`,
`World/WorldGeneratorTests 762`, `World/WorldSoakTests 800`, `WorldCalendarTests 250`,
`WorldIdsTests 136`, `WorldRngTests 392`.

**New W5 test file (WT, 243 lines):** `tests/FootballSim.World.Tests/Bridge/WorldMatchBridgeTests.cs`
(namespace `FootballSim.World.Tests.Bridge`, sealed class, helpers `CreateWorld`,
`FirstLeagueFixture`). It covers: lineup/human-lock construction and validation (`:25-61`), manager
profiles (`:63-77`), a full headless match report (`:79-113`, `ShortHalfSeconds = 120`), determinism
(`:115-142`, 90 s halves, bit-exact ratings/stamina), level cup tie shoot-out (`:144-173`, 30 s halves),
career commit/standings (`:175-206`, `CareerSession.SimulateHumanLiveMatch(halfDurationSeconds: 60f)`), and
discard-without-mutation with the career fingerprint (`:208-222`, 30 s halves). Note it asserts
`line.Minutes > 0` for every starter (`:100`) — see tracker risk 2.

### 6.3 Conventions for new bridge tests

- Location/namespace: `tests/FootballSim.World.Tests/Bridge/` -> `namespace FootballSim.World.Tests.Bridge;`;
  existing convention is folder = namespace (`FootballSim.World.Tests.Simulation`, `.Career`, `.Players`,
  `.World`, `.Data`).
- xUnit 2.9.2; `public sealed class <Feature>Tests`; `[Fact]` for single cases, `[Theory]` + `[InlineData]`
  for tables; static private helpers at the bottom of the file (see `SquadSelectorTests.cs:352-434`,
  `WorldQuickSimTests.cs:589-653`); shared helpers in `internal static` classes
  (`CareerTestHarness.cs:23`, `TestWorldPacks.cs:11`).
- Build worlds by loading the shipped pack (`WorldPackLoader.Load(WorldPackPaths.ResolveDefaultPack())` +
  `WorldGenerator.Generate(pack, new WorldGenerationOptions { Seed = ... })` +
  `new WorldEcosystem(world).EnsureInitialized()`), as the new bridge tests do
  (`WorldMatchBridgeTests.cs:224-230`); career tests use `CareerTestHarness.CreateCareer()`
  (`CareerTestHarness.cs:29-52`) and `CareerTestHarness.AdvanceUntil(...)` (`:72`); the world fingerprint
  helper is `CareerTestHarness.Fingerprint(session)` (`:221`).
- **Always pass a short `halfDurationSeconds` to the bridge in tests** (§2.6). The W5 gate's "real headless
  engine ... completes full time" does not require a 90-minute clock; 120 s halves are already 14k+ ticks.
- Keep `tests/FootballSim.Tests` untouched so the 1423 baseline stays measurable; put all new tests in
  `FootballSim.World.Tests`.
- Assertions worth adding beyond the WT file: (a) generated path vs explicit-null lineups produce identical
  tick streams (A/B determinism); (b) two engines from the same lineups are tick-identical, not merely
  score-identical; (c) `AttributeMapper` extreme world players (all attributes 1 / all 99) validate and stay
  inside the plan ranges; (d) `MatchPlayerSpec.Name` behaviour (documented gap) or no assertion; (e) red-card
  minutes if risk 2 is fixed.

---

## 7. Traps

### T1. Mutable statics
`src/FootballSim` contains **no mutable simulation static state**. Static fields are `static readonly`
tables/singletons: `AiRuntimeConfig.Default/Legacy` (`AI/AiRuntimeConfig.cs:22,39`),
`CandidateGenerator` name tables (`AI/CandidateGenerator.cs:5482-5484`), `MatchPositions.All`,
`MatchPresets.HalfLengthMinuteOptions`, `ScenarioLibrary.All`, and two process-wide deterministic
`Lazy<T>` calibrations (`PassPlanner.SharedCalibration`, `src/FootballSim/PassPlanner.cs:129`;
`RaisedPassModel.Shared`, `src/FootballSim/RaisedPassModel.cs:85`). `TrainingDrillRegistry.Drills` is a
`private static readonly List<TrainingDrill>` exposed as `IReadOnlyList` (`Training/TrainingDrill.cs:265-278`)
— treat as read-only. No static call-for-pass state (that was audit F19; it is per-match
`MatchCommunicationContext`, `HumanInputController.cs:15`). The bridge's `MatchSeed` derivation must remain a
pure function; do not cache a world `WorldRng` stream.

### T2. Names do not exist in the match model
`FootballerState` has no name; `PreMatchConfig` has no team name; `MatchPlayerSpec.Name` is currently
ignored; `MatchPlayerPerformance.Name` is always `""`. The bridge must keep its own `engine shirt -> world
PlayerId -> WorldPlayer.DisplayName` mapping (`WorldMatchSetup.HomeShirtPlayers/AwayShirtPlayers` already
does). Do not add a mutable name field to `FootballerState`; if the engine must expose names, add an additive
read-only list populated from the specs.

### T3. Order dependence
- `_players` order is home 1..N then away N+1..2N; ids are the loop counter. Tests index by id
  (`engine.Players.Single(p => p.Id == 9)`), and `Players[i]` order is used by replay comparisons.
- A lineup list is positional: index = shirt. `ValidateLineup` requires `spec.ShirtNumber == index+1` when
  stated.
- `Rules.Events` is append-ordered; an observer must consume it with a cursor (WT tracker) and must never
  clear it.
- `ContactEvents`/`ContactAttempts` are per-tick lists cleared at the start of every
  `UpdateLocomotionAndContacts` (`FootballerLocomotion.cs:282-283`) and the engine clears `ContactEvents`
  again after the rules pass (HEAD `:861`); anything that reads them later in the frame sees only the current
  tick.
- Engine dictionaries used in the tick path are keyed and iterated in ordered ways (e.g. `_controllers`
  lookups by id, not enumeration for decisions); do not introduce `Dictionary` enumeration into the new
  observer.

### T4. External squads break these assumptions
- lineup count != `PlayersPerTeam` -> `lineup[shirt-1]` IndexOutOfRange in `InitializeSquads` if validation is
  bypassed (validation catches it first on the normal path).
- shirt/role mismatch -> `TeamFormation` slot role vs slot coordinates disagree; no keeper ->
  no `GoalkeeperController` and goal-kick taker fallback; a non-GK at shirt 1 breaks the keeper branch.
- kickoff taker expects shirt 8 (11v11) and `teamSize = players.Count/2`; keep counts and shirts canonical.
- ids must remain `1..2N`; `DesignatedHumanPlayerId`, `OverrideController`, `MatchPositions`, and the HUD all
  assume that. A bridge must never re-map engine ids.
- attribute/tendency values must pass `ValidatePlayerAttributes`/`ValidateTendencies` or the engine ctor
  throws during `InitializeSquads` (`"Player #<id>"` in the message).
- team profiles must be valid 0..1 profiles; `TeamTacticalProfile` objects are immutable (`init`) so sharing
  one across two teams is safe.
- `HomeLineup`/`AwayLineup` are ignored on the `MatchScenario` construction path (no validation, no use).
- Passing `MatchPlayerSpec` lists with null elements is caught by `ValidateLineup` but would NRE without it.

### T5. Validation throw sites the bridge must respect
- `MatchSimulationEngine` ctor, normal path: `SimulationConfigValidation.Validate(config, pitch)` —
  players-per-team, half duration, human id range, both profiles, `AiRuntimeConfig`, lineups
  (`ValidateMatchConfig` order: players -> half -> human -> profiles -> lineups -> AI).
- `InitializeSquads`: `ValidatePlayerAttributes`/`ValidateTendencies` per generated player.
- `MatchRulesEngine` ctor: `ValidatePitch`, ball radius finite/positive.
- `OverrideController`: unknown player id, human-lock violations after kickoff.
- World side: `CareerSession.CommitHumanLiveMatchResult` rejects negative goals, a level cup tie without a
  decisive shoot-out, and any participant line whose player is not in that side's matchday squad
  (`CareerSession.cs:612-668,709-722`); `WorldSeasonRunner.QueueExternalResult` rejects wrong clubs/lineups
  (`WorldSeasonRunner.cs:206-237`); `ApplyTeamLines` indexes `_world.Players[line.PlayerId]` (KeyNotFound on an
  unknown id) and does not range-check rating/minutes (`:781-826`).

### T6. Match end / half time / full time detection
Use `Rules.Phase`, not event string matching: `HalfTime` is a phase with a 0.5 s pause followed by
`SecondHalf`; `FullTime` is terminal and `StepTick` no-ops (HEAD `:620`; test
`ReplayAndCoverageTests.cs:205-214`). `Rules.MatchClockSeconds` reaches ~`2*HalfDurationSeconds` (pauses do not
advance the clock, so the tick count exceeds 2*Half*60 by the pause frames). `Rules.Events` will contain exactly
one `"HalfTime"` and one `"FullTime"` per match. Reading score after full time is safe; reading
`Analytics.TotalTicks` yields the tick at full time. There is no extra time and no shoot-out in the engine.

### T7. World-commit traps (for `WorldMatchBridge` / `CareerSession`)
- The engine has no substitutions and no injuries: report `Injuries`/`Substitutions` empty; only the starting
  XI can appear in `PlayerMatchLine`s. A human on the bench has no engine id — do not attempt to lock him.
- A level cup tie must be resolved by the bridge (engine cannot); `CommitHumanLiveMatchResult` rejects a level
  tie without a decisive shoot-out.
- `ApplyTeamLines` sets `WorldPlayer.Condition01 = line.EndingStamina01` and adds minutes/rating/stats; it
  trusts the bridge. `ConditionCost01` is informational (`WorldSeasonRunner.cs:817-824`).
- `QuickSimTeamStats` documents possession summing to 100 (`WorldQuickSim.cs:68`); rounding the two shares
  independently can give 99..101 (the WT test allows that range). Shots on target is at best a lower bound
  (`Math.Max(onTarget, goals)`).
- `CareerSession.CanSave` is false while `_liveContext` or `_liveSetup` exists or a result is queued
  (`CareerSession.cs:318`); prepare APIs are mutually exclusive (`PrepareHumanLiveMatch` throws if one is
  already prepared), so pick one path per frontend.
- The W4 `LiveMatchReport` type lives in `Career/CareerMatchday.cs:129-169`; `PlayerMatchLine`,
  `QuickSimTeamStats`, `CardEvent`, `InjuryEvent`, `SubstitutionEvent` live in
  `Simulation/WorldQuickSim.cs:22-80`.

### T8. Runtime and suite budget
A 90-minute match is ~326,656 ticks / ~97 s (`artifacts/advanced-ai/ai68-11v11.txt:1-7`). The existing matches
suite takes ~84 s for 1423 tests; the world suite ~29 s. Any test that calls
`WorldMatchBridge.SimulateHeadless` with the default 2700 s half, or
`CareerSession.SimulateHumanLiveMatch()` without an explicit short half, will add ~1.5-2 minutes. Use 30-120 s
halves in tests; keep the 2700 s default for the product path only.

### T9. In-flight W5 implementation state (snapshot 18:44)
At the end of recon the additive hook, the observer, the world bridge (`WorldMatchBridge.cs`,
`AttributeMapper.cs`, `MatchRatingCalculator.cs`), the `CareerSession` live-match entry points and a bridge
test file were all present in the working tree but uncommitted and (as far as I know) not yet built. I did not
run `dotnet build`/`dotnet test`; do not quote me as evidence that it compiles. Known review points:
`MatchPlayerPerformance.Name` empty; red-card minutes; stale-assist window; SoT lower bound; `StartScenario`
cursor hazard; `MatchPlayerSpec.Name` unused; `WithPreferredFoot` copy helper silently drops any future
`PlayerAttributes` field (review if the type grows).

---

## 8. Verification checklist for the W5 implementer / reviewer

1. `dotnet build FootballSimulation.sln -c Debug` -> 0 errors / 0 warnings.
2. `dotnet test tests\FootballSim.Tests\FootballSim.Tests.csproj --nologo` -> **1423/1423**, i.e. the
   additive hook changed no generated match. (Runtime ~1m24s; note `AGENTS.md`'s 1121/65 s figures are stale.)
3. `dotnet test tests\FootballSim.World.Tests\FootballSim.World.Tests.csproj --nologo` -> **408 + new W5
   tests** green, ~30 s + bridge tests. Expected runtime if all bridge tests use <=120 s halves: a few
   seconds of match simulation plus ~2 career sessions.
4. Determinism evidence beyond scores: construct two engines from the same `PreMatchConfig`
   (generated squads and explicit lineups separately) and assert every `CurrentTick` ball/player state is
   equal for >=600 ticks (copy the pattern `A9AblationTests.cs:141-169`). Scores alone are too weak.
5. Reference equivalence: a config with `HomeLineup = null, AwayLineup = null` must produce the same match as
   the same config without the properties; this is implied by test 2 but a direct A/B is cheap.
6. Lineup validation rejection tests: wrong length, null element, stated shirt mismatch, NaN attributes,
   tendency > 1, stamina outside 0..1, undefined role/archetype/foot -> `ArgumentOutOfRangeException` from
   the engine ctor (not a later index error). Use `SimulationConfigValidation.ValidateLineups` directly for
   fast tests.
7. AttributeMapper extremes: world player at all-1 and all-99 attributes produces attributes that
   `ValidatePlayerAttributes` accepts and that stay inside the plan §4.2 ranges; tendencies validate; NaN
   inputs map to the floor, never throw.
8. Observer semantics: a short match with a goal must show `Rules.HomeScore/AwayScore` equal to the goal
   events; per-player goal sum <= score (own goals); a goal from a shot gives that shooter `Shots >= 1`;
   `Saves` only on the keeper team; `PassesCompleted <= PassesAttempted`; ending stamina in `[0.15,1]`
   (drain floor) and equal to `Players[i].Stamina01`; `MinutesPlayed` = clock/60 for non-sent-off players.
9. Post-match: `engine.Rules.Phase == FullTime`, `Rules.Events` contains exactly one `"FullTime"`, and a
   further 30 `StepTick()` calls do not change tick/events/clock (idempotence gate).
10. Record the same-version evidence (`SimulationVersion.Tag` is `ai68-rs1`,
    `CorePrimitives.cs:818-828`; the additive change must **not** bump `AiBehaviour`). Any captured headless
    bridge artifact goes under `artifacts/world-career/` as UTF-8.
