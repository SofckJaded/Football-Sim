using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using FootballSim.Scenarios;
using FootballSim.Tactics;

namespace FootballSim;

public sealed class MatchAnalyticsSummary
{
    public int TotalTicks { get; set; }
    public int HomePossessionTicks { get; set; }
    public int AwayPossessionTicks { get; set; }
    public int HomePassesAttempted { get; set; }
    public int AwayPassesAttempted { get; set; }

    /// <summary>Passes a team-mate actually controlled next (audit F17: separate from attempts).</summary>
    public int HomePassesCompleted { get; set; }
    public int AwayPassesCompleted { get; set; }

    public int HomeShots { get; set; }
    public int AwayShots { get; set; }
    public int HomeGoals { get; set; }
    public int AwayGoals { get; set; }

    /// <summary>
    /// Ticks on which the team had live control of the ball (ownership model), as opposed to
    /// <see cref="HomePossessionTicks"/>, which also counts a deliberate play that is still
    /// travelling/loose. Neither is last touch (audit F17).
    /// </summary>
    public int HomeControlledPossessionTicks { get; set; }
    public int AwayControlledPossessionTicks { get; set; }

    public float HomeAverageBallTerritoryX { get; set; }
    public float AwayAverageBallTerritoryX { get; set; }
    public float HomeAverageTeamWidthMeters { get; set; }
    public float AwayAverageTeamWidthMeters { get; set; }

    /// <summary>
    /// Mean lateral span, in metres, of the team's outfield players while that team actually has the ball
    /// (ownership model). Numerator: sum of the z-span of every active outfield player at each 30-tick
    /// sample taken in that team's possession. Denominator: those samples only. Source: authoritative
    /// positions in <see cref="MatchSimulationEngine"/>, live play only.
    ///
    /// This is separate from <see cref="HomeAverageTeamWidthMeters"/>, which samples regardless of who has
    /// the ball and therefore mostly reports the run of play: on the tactical gate it correlated with
    /// possession share rather than with the width profile. The profile's width is a statement about the
    /// *attacking* shape, so the comparison between profiles is made on this measure (A4 evidence).
    /// </summary>
    public float HomeAttackingWidthMeters { get; set; }

    /// <summary>Possession-scoped lateral span for the away team; see <see cref="HomeAttackingWidthMeters"/>.</summary>
    public float AwayAttackingWidthMeters { get; set; }

    public float HomePossessionShare => (HomePossessionTicks + AwayPossessionTicks) > 0
        ? (float)HomePossessionTicks / (HomePossessionTicks + AwayPossessionTicks)
        : 0.5f;

    public float HomeControlledPossessionShare => (HomeControlledPossessionTicks + AwayControlledPossessionTicks) > 0
        ? (float)HomeControlledPossessionTicks / (HomeControlledPossessionTicks + AwayControlledPossessionTicks)
        : 0.5f;

    public float HomePassCompletionShare => HomePassesAttempted > 0
        ? (float)HomePassesCompleted / HomePassesAttempted
        : 0f;

    public float AwayPassCompletionShare => AwayPassesAttempted > 0
        ? (float)AwayPassesCompleted / AwayPassesAttempted
        : 0f;
}

/// <summary>
/// Authoritative record of a completed in-match substitution (Stage C5).
/// </summary>
public readonly record struct MatchSubstitutionEvent(
    int Tick,
    float MatchMinute,
    TeamId Team,
    int ShirtNumber,
    int OutgoingPlayerId,
    int IncomingPlayerId,
    string IncomingName,
    TacticalRole IncomingRole,
    bool IncomingIsHuman,
    int? IncomingExternalId = null);

public sealed class MatchSimulationEngine
{
    /// <summary>Maximum substitutions permitted per team in a match (Stage C5).</summary>
    public const int MaxSubstitutionsPerTeam = 5;

    private readonly record struct PendingSubstitution(
        TeamId Team,
        int OutgoingShirtNumber,
        MatchPlayerSpec IncomingSpec);
    private readonly PreMatchConfig _config;
    private readonly PitchDimensions _pitch;

    /// <summary>
    /// AUD-12: live ticks between formation-anchor refreshes, from the validated AI configuration. The
    /// field <see cref="AiRuntimeConfig.PerceptionRefreshTicks"/> was documented as this cadence but no code
    /// read it; the default (4) is exactly the literal this loop used to hard-code.
    /// </summary>
    private readonly int _anchorRefreshTicks;
    private readonly SeededRandom _executionRng;
    private readonly SeededRandom _perceptionRng;
    private readonly ulong _decisionSeed;
    private readonly BallPhysicsSolver _ballSolver;
    private readonly FootballerExecutionSystem _executionSystem;
    private readonly PerceptionSystem _perceptionSystem;
    private readonly TeamTacticalCoordinator _tacticalCoordinator;
    private readonly MatchRulesEngine _rulesEngine;
    private readonly BallPossessionTracker _possessionTracker = new();
    private readonly MatchStatisticsTracker _statistics;
    private readonly BallResponderElection _ballResponderElection;
    private readonly TeamJobCoordinator _teamJobs;
    private readonly List<FootballerState> _players = new();
    private readonly Dictionary<int, IFootballerController> _controllers = new();
    private readonly Dictionary<int, FootballerObservation> _latestObservations = new();

    /// <summary>
    /// A9.3 part 2: one reusable visible-entity list per observer, owned here and refilled by
    /// <see cref="PerceptionSystem.BuildObservation"/> on every observation. The observation object is
    /// still fresh each tick; only the list it publishes is reused, so a list is valid until that
    /// observer's next observation is built. Each observer has its own buffer, so two players' views in
    /// the same tick never alias.
    /// </summary>
    private readonly Dictionary<int, List<PerceivedEntity>> _observationVisibleBuffers = new();

    /// <summary>
    /// A9.3 part 2: the tackle-foul verdict the execution layer asks for on contact, cached once in the
    /// constructor. The equivalent capturing lambda allocated a closure every tick.
    /// </summary>
    private readonly Func<int, int, Vector3, float, bool> _tackleFoulCallback;
    // A9.2: the communication context owns the run-advertisement board, whose channel is one of the
    // ablation switches, so it is built from the validated configuration rather than field-initialised.
    private readonly MatchCommunicationContext _communication;
    private readonly List<BallContactEvent> _contactLog = new();
    private readonly ContactGeometrySnapshot _contactGeometry = new();
    private readonly HashSet<int> _inactivePlayerIds = new();
    private readonly List<PendingSubstitution> _pendingSubstitutions = new();
    private readonly List<MatchSubstitutionEvent> _executedSubstitutions = new();
    private int _nextPlayerId = 1;
    private int _homeSubstitutionsUsed;
    private int _awaySubstitutionsUsed;
    private TeamBelief _homeBelief = new(TeamId.Home);
    private TeamBelief _awayBelief = new(TeamId.Away);
    private MatchPhase _lastPhase = MatchPhase.PreKickoff;

    private double _homeTerritoryAccum;
    private double _awayTerritoryAccum;
    private double _homeWidthAccum;
    private double _awayWidthAccum;
    private int _sampleCount;

    // A4 evidence: the same span, but only sampled while that team has the ball (see
    // MatchAnalyticsSummary.HomeAttackingWidthMeters).
    private double _homeAttackingWidthAccum;
    private double _awayAttackingWidthAccum;
    private int _homeAttackingWidthSamples;
    private int _awayAttackingWidthSamples;

    /// <summary>A9.3: team-belief map rebuilds, for the perf probe. Diagnostics only.</summary>
    private int _beliefRebuildCount;

    public MatchSimulationEngine(PreMatchConfig? config = null, PitchDimensions? pitch = null)
        : this(config ?? new PreMatchConfig(), pitch ?? new PitchDimensions(), scenario: null)
    {
    }

    /// <summary>
    /// Starts the match from an explicit world instead of a generated squad. See
    /// <see cref="MatchScenario"/>: the fixture supplies positions, velocities, attributes, ball state
    /// and phase, so a tactical assertion has a fixed, reproducible subject.
    /// </summary>
    public MatchSimulationEngine(MatchScenario scenario)
        : this(scenario?.BuildConfig() ?? throw new ArgumentNullException(nameof(scenario)),
               scenario.Pitch, scenario)
    {
        Scenario = scenario;
    }

    private MatchSimulationEngine(PreMatchConfig config, PitchDimensions pitch, MatchScenario? scenario)
    {
        _config = config;
        _pitch = pitch;
        _anchorRefreshTicks = config.Ai.PerceptionRefreshTicks;

        if (scenario is null)
        {
            // Audit F22: reject a degenerate configuration before it is used to build squads. A negative
            // half length, a human id that is not in the match or a goal wider than the pitch used to be
            // accepted and only surfaced later as an out-of-range index or a divided-by-zero clock.
            SimulationConfigValidation.Validate(_config, _pitch);
        }
        else
        {
            // An explicit world is validated as the pieces it supplies. The even-team-count rule only
            // describes a generated squad, and a fixture such as 3v2 is deliberately unbalanced.
            scenario.Validate();
            SimulationConfigValidation.ValidatePitch(_pitch);
            SimulationConfigValidation.ValidateTacticalProfile(_config.HomeProfile, "Home profile");
            SimulationConfigValidation.ValidateTacticalProfile(_config.AwayProfile, "Away profile");
            AiRuntimeConfigValidation.Validate(_config.Ai, "AI runtime configuration");
        }

        // A1.3: one stream per consumer. Perception no longer advances the stream that decides whether
        // a pass is controlled, so a perception change cannot silently rewrite every later physics
        // exchange — and a command-only replay sees the same execution stream whether or not the AI ran.
        _executionRng = RandomStreams.Create(_config.Seed, RandomStream.Execution);
        _perceptionRng = RandomStreams.Create(_config.Seed, RandomStream.Perception);
        _decisionSeed = RandomStreams.Derive(_config.Seed, RandomStream.Decision);
        _ballSolver = new BallPhysicsSolver(null, _pitch);
        _executionSystem = new FootballerExecutionSystem(_pitch, _config.Ai.EnableCognitiveError);
        // A3.1: the coordinator resolves each team's context from the profiles (the transition windows
        // depend on directness and pressing intensity), so it needs them from the start.
        _tacticalCoordinator = new TeamTacticalCoordinator(_pitch, _config.HomeProfile, _config.AwayProfile);
        _ballResponderElection = new BallResponderElection(_pitch);
        _communication = new MatchCommunicationContext(_config.Ai);
        _teamJobs = new TeamJobCoordinator(_pitch, _config.Ai);
        _rulesEngine = new MatchRulesEngine(_pitch, _ballSolver.Parameters.Radius, _config.StoppageTransitionMode);
        _rulesEngine.ConfigureSetPieceContext(
            _teamJobs, _config.HomeProfile, _config.AwayProfile,
            _config.DesignatedHumanPlayerId, _config.HumanSetPiecePreference);
        // A9.3 part 2: one delegate for the match instead of a fresh capturing lambda per tick.
        _tackleFoulCallback = EvaluateTackleFoulForContact;
        Analytics = new MatchAnalyticsSummary();
        _statistics = new MatchStatisticsTracker(Analytics);

        if (scenario is null)
        {
            Ball = new BallState
            {
                Position = new Vector3(0f, BallGeometry.RestingCentreHeight(_ballSolver.Parameters.Radius), 0f),
                PreviousPosition = new Vector3(0f, BallGeometry.RestingCentreHeight(_ballSolver.Parameters.Radius), 0f)
            };

            InitializeSquads();
            _rulesEngine.ConfigureSetPieceContext(
                _teamJobs, _config.HomeProfile, _config.AwayProfile,
                LockedHumanController?.LockedPlayerId ?? _config.DesignatedHumanPlayerId,
                _config.HumanSetPiecePreference);
            _rulesEngine.StartMatch(_players, Ball);
            _tacticalCoordinator.AssignFormations(
                _players, _config.PlayersPerTeam, fromPositions: false,
                _rulesEngine.GetHomeAttackDirectionX());
        }
        else
        {
            Ball = scenario.CreateBallState(_ballSolver.Parameters.Radius);
            InitializeScenarioSquads(scenario);
            _rulesEngine.ConfigureSetPieceContext(
                _teamJobs, _config.HomeProfile, _config.AwayProfile,
                LockedHumanController?.LockedPlayerId ?? _config.DesignatedHumanPlayerId,
                _config.HumanSetPiecePreference);
            _rulesEngine.StartScenario(
                scenario.MatchClockSeconds, scenario.Period, scenario.HomeScore, scenario.AwayScore,
                $"Scenario '{scenario.Name}'");

            // A3.3: a fragment owns the formation it describes. Assigning it from the fixture's layout
            // is also what lets an unbalanced side (3v2, 4v3) hold a shape of its own size instead of
            // inheriting shirts 1..N of the eleven-a-side table.
            _tacticalCoordinator.AssignFormations(
                _players, _config.PlayersPerTeam, fromPositions: true,
                _rulesEngine.GetHomeAttackDirectionX());

            BallPossessionSnapshot seeded = scenario.CreatePossessionSnapshot();
            _possessionTracker.Seed(seeded);
            // AUD-13a (audit 2026-11-22): a seeded passage is classified from the ball's real position in
            // the scenario's own period. Hard-coding (1f, 0f) here left a second-half fixture or a ball in
            // the zone deadband misclassified as MiddleThird on tick 1.
            _tacticalCoordinator.SeedPossession(
                seeded.PossessionTeam, _rulesEngine.GetHomeAttackDirectionX(), Ball.Position.X);

            if (scenario.BallSetup == ScenarioBallSetup.KeeperHeld)
            {
                // A keeper holding the ball is the same state a catch produces, so the physics step is
                // skipped and the release delay applies exactly as it would after one. The delay is the
                // catch's own constant (L2): seeding zero let a fixture's keeper distribute on tick 1.
                Ball.HeldByPlayerId = seeded.ControllingPlayerId;
                Ball.HeldReleaseDelaySeconds = BallContactRules.KeeperHoldSeconds;
            }
        }

        // A2.3: scouting knowledge is built once, from the squad as it is at kickoff, and never
        // refreshed. A scorer therefore receives an estimate with a confidence band instead of a live
        // read of an opponent's attributes. A7.1: the same validated configuration owns the scan model,
        // so a fixture's `Ai` block decides whether its players turn their heads.
        _perceptionSystem = new PerceptionSystem(ScoutingReport.FromSquad(_players), _config.Ai);

        // W5: the per-player observer is built from the finished squads (both construction paths above have
        // populated them) and consumes the start-of-match rules events without attributing anything.
        PlayerStats = new MatchPlayerPerformanceTracker(_players);
        PlayerStats.ApplyRuleEvents(_rulesEngine.Events, 0);

        int highestId = 0;
        for (int index = 0; index < _players.Count; index++)
        {
            if (_players[index].Id > highestId) highestId = _players[index].Id;
        }
        _nextPlayerId = highestId + 1;
        ActiveHumanPlayerId = LockedHumanController?.LockedPlayerId;
    }

    public int CurrentTick { get; private set; }
    public PitchDimensions Pitch => _pitch;

    /// <summary>
    /// The authoritative ball radius used by physics, contacts and the boundary rules. Presentation
    /// draws the ball from this value instead of its own constant (audit F22).
    /// </summary>
    public float BallRadius => _ballSolver.Parameters.Radius;

    public PreMatchConfig Config => _config;
    public BallState Ball { get; }
    public IReadOnlyList<FootballerState> Players => _players;

    /// <summary>
    /// W5 additive observer: per-player goals/assists/shots/passes/tackles/saves/cards/stamina and match
    /// minutes, derived from the authoritative contacts and rules events the engine already produces. It is
    /// pure observation — no decision path reads it and it consumes no randomness — so a match whose caller
    /// ignores it is bit-for-bit the same match.
    /// </summary>
    public MatchPlayerPerformanceTracker PlayerStats { get; private set; } = null!;

    public MatchRulesEngine Rules => _rulesEngine;
    public TeamTacticalCoordinator Tactics => _tacticalCoordinator;

    /// <summary>
    /// The match's shared communication state: the human's call for the pass and the team run advertisement
    /// board (A5.3). Exposed read-only for diagnostics, the inspector and tests; decisions reach it through
    /// the controllers, so nothing can write it from outside.
    /// </summary>
    public MatchCommunicationContext Communication => _communication;

    /// <summary>Authoritative ball-ownership snapshot for the current tick (audit F10).</summary>
    public BallPossessionSnapshot Possession => _possessionTracker.Current;

    /// <summary>
    /// The ball contacts players requested on the most recent live tick, with the ones execution
    /// refused and why (audit F17). Diagnostics/tests read this instead of inferring from commands.
    /// </summary>
    public IReadOnlyList<BallContactAttempt> LastContactAttempts => _executionSystem.ContactAttempts;

    /// <summary>
    /// Executed contacts, oldest first, bounded to <see cref="MaxContactLogEntries"/>. This exists
    /// because the execution layer's per-tick event list is consumed and cleared by the rules engine
    /// and statistics on the same tick, so nothing outside the engine could observe what actually
    /// happened without replaying the tick.
    ///
    /// It is diagnostics only: no decision reads it. Keeping it bounded means a long match cannot grow
    /// the log without limit, and the oldest entries are dropped first.
    /// </summary>
    public IReadOnlyList<BallContactEvent> ContactLog => _contactLog;

    public const int MaxContactLogEntries = 4096;

    /// <summary>
    /// Bounded log of controller decisions. Off by default; enable it from a test or a diagnostic tool
    /// before stepping. Recording allocates nothing beyond the entry itself and never consumes
    /// simulation randomness.
    /// </summary>
    public DecisionTraceBuffer DecisionTrace { get; } = new();

    /// <summary>Most recent discontinuity the AI was told about (A1.5), or null before the first one.</summary>
    public AiResetReason? LastAiResetReason { get; private set; }

    /// <summary>Tick at which <see cref="LastAiResetReason"/> was raised.</summary>
    public int LastAiResetTick { get; private set; }

    /// <summary>
    /// AUD-12 diagnostics: how many times the tactical coordinator has refreshed the formation anchors.
    /// The cadence is <see cref="AiRuntimeConfig.PerceptionRefreshTicks"/>, so a test can prove a
    /// non-default configuration changes it. No decision path reads this.
    /// </summary>
    public int AnchorRefreshCount { get; private set; }

    /// <summary>Statistics tracker fed by the execution contacts (audit F17).</summary>
    public MatchStatisticsTracker Statistics => _statistics;

    /// <summary>Player currently elected as the ball responder for a team, if any.</summary>
    public int? GetBallResponder(TeamId team) => _ballResponderElection.GetResponder(team);

    /// <summary>
    /// A7.1 scanning evidence: completed head turns, how much of the picture only the gaze revealed, and
    /// how often a body blocked a sight line. Diagnostics only — nothing in a decision path reads it.
    /// </summary>
    public ScanTelemetry ScanStats => _perceptionSystem.ScanStats;

    /// <summary>Team-level off-ball job assignments for the current tick (audit F04).</summary>
    public TeamJobCoordinator TeamJobs => _teamJobs;

    /// <summary>
    /// What <paramref name="team"/> currently believes about its opponents (A2.6), rebuilt each live tick
    /// from that team's own observations. Diagnostics and the inspector overlays read it; the tactical
    /// consumers receive it directly.
    /// </summary>
    public TeamBelief TeamBeliefOf(TeamId team) => team == TeamId.Home ? _homeBelief : _awayBelief;

    /// <summary>
    /// A truth view of the opponents for validation overlays (A2.6). Labelled by construction: nothing
    /// in a decision path may read this, and the type is distinct from what tactics receive.
    /// </summary>
    public TeamBelief TruthViewOf(TeamId team) => TeamBelief.FromTruth(team, _players);
    public MatchAnalyticsSummary Analytics { get; }
    public HumanInputController? LockedHumanController { get; private set; }

    /// <summary>
    /// Mutable runtime id of the currently active human-controlled player on the pitch, or null when no human
    /// is currently on the pitch (e.g. starting on the bench or after being substituted off; Stage C5).
    /// </summary>
    public int? ActiveHumanPlayerId { get; private set; }

    /// <summary>Completed substitutions in chronological order (Stage C5).</summary>
    public IReadOnlyList<MatchSubstitutionEvent> ExecutedSubstitutions => _executedSubstitutions;

    /// <summary>Number of substitutions currently queued awaiting the next dead-ball stoppage.</summary>
    public int PendingSubstitutionsCount => _pendingSubstitutions.Count;

    /// <summary>Number of executed substitutions already used by <paramref name="team"/>.</summary>
    public int SubstitutionsUsed(TeamId team) => team == TeamId.Home ? _homeSubstitutionsUsed : _awaySubstitutionsUsed;

    public bool IsSpectatorFastForwardActive => LockedHumanController?.IsSpectatorMode ?? false;

    /// <summary>
    /// The explicit world this engine was started from, or null for a normal match built from
    /// <see cref="PreMatchConfig"/>. Diagnostics use it to say which fixture a run belongs to.
    /// </summary>
    public MatchScenario? Scenario { get; }

    private void InitializeSquads()
    {
        int idCounter = 1;
        foreach (TeamId team in new[] { TeamId.Home, TeamId.Away })
        {
            // W5 additive hook: a stated lineup replaces the generated identities shirt by shirt. When it is
            // null the loop below is the pre-W5 code path unchanged (same roles, archetypes, tendencies and
            // feet), so an ordinary match is bit-for-bit the same match it always was.
            IReadOnlyList<MatchPlayerSpec>? lineup =
                team == TeamId.Home ? _config.HomeLineup : _config.AwayLineup;

            for (int shirt = 1; shirt <= _config.PlayersPerTeam; shirt++)
            {
                int playerId = idCounter++;
                var (formationRole, _, _) = TeamTacticalCoordinator.GetFormationRoleAndSlot(shirt, _config.PlayersPerTeam);
                MatchPlayerSpec? spec = lineup is null ? null : lineup[shirt - 1];

                TacticalRole role = spec?.Role ?? formationRole;
                PlayerArchetype archetype = spec is null
                    ? (_config.Ai.EnableArchetypes
                        ? PlayerArchetypeProfile.ForShirt(role, shirt, _config.PlayersPerTeam)
                        : PlayerArchetype.None)
                    : spec.Archetype;

                PlayerAttributes attributes = spec?.Attributes ?? new PlayerAttributes
                {
                    // Deterministic footedness per shirt so the same seed/replay is identical.
                    PreferredFoot = shirt is 3 or 7 or 11 ? Footedness.Left : Footedness.Right
                };
                if (spec?.PreferredFoot is { } foot && attributes.PreferredFoot != foot)
                {
                    attributes = WithPreferredFoot(attributes, foot);
                }

                float initStamina = Math.Clamp(spec?.InitialStamina01 ?? 1.0f, 0.05f, 1.0f);
                var player = new FootballerState
                {
                    Id = playerId,
                    Team = team,
                    ShirtNumber = shirt,
                    Role = role,
                    Archetype = archetype,
                    Attributes = attributes,
                    Tendencies = spec?.Tendencies ?? PlayerTendencyProfile.For(role, archetype),
                    Stamina01 = initStamina,
                    MaxStamina01 = initStamina
                };

                // Audit F22: the squad is public state, so its attributes are validated once here
                // rather than letting a NaN speed reach the AI one frame later.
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
                {
                    _controllers[playerId] = new GoalkeeperController(_pitch, _config.Ai);
                }
                else
                {
                    _controllers[playerId] = new TacticalUtilityAiController(_pitch, _communication, _config.Ai, _decisionSeed);
                }
            }
        }
    }

    /// <summary>Copies an attribute set with a different strong foot (the spec's foot override).</summary>
    private static PlayerAttributes WithPreferredFoot(PlayerAttributes source, Footedness foot) => new()
    {
        PreferredFoot = foot,
        MaxSprintSpeed = source.MaxSprintSpeed,
        Acceleration = source.Acceleration,
        AgilityTurnRate = source.AgilityTurnRate,
        StaminaCapacity = source.StaminaCapacity,
        FootAccuracy01 = source.FootAccuracy01,
        FinishingAccuracy01 = source.FinishingAccuracy01,
        ShotPowerMax = source.ShotPowerMax,
        FirstTouch01 = source.FirstTouch01,
        Balance01 = source.Balance01,
        Strength01 = source.Strength01,
        ReachRadius = source.ReachRadius,
        HeightMeters = source.HeightMeters,
        ReactionDelaySeconds = source.ReactionDelaySeconds,
        Composure01 = source.Composure01,
        GoalkeepingReflex01 = source.GoalkeepingReflex01,
        TacticalIQ01 = source.TacticalIQ01,
        Tackling01 = source.Tackling01,
        Dribbling01 = source.Dribbling01
    };

    /// <summary>
    /// Builds the squads from the scenario's explicit player specs.
    ///
    /// Unlike <see cref="InitializeSquads"/> nothing is inferred from a formation table: role, shirt,
    /// attributes and tendency are whatever the fixture stated, and a spec may install its own
    /// controller (a scripted opponent). The human lock behaves exactly as in a normal match.
    /// </summary>
    private void InitializeScenarioSquads(MatchScenario scenario)
    {
        IReadOnlyList<ScenarioPlayer> specs = scenario.ResolveShirtNumbers();
        int? humanId = scenario.HumanPlayerId;
        int? ballOwnerId = scenario.BallSetup == ScenarioBallSetup.Loose
            ? null
            : scenario.BallOwnerPlayerId;

        foreach (ScenarioPlayer spec in specs)
        {
            // A7.6: a fixture may state an archetype explicitly; otherwise the match fields the role's default
            // one when archetypes are enabled. The archetype's deltas are folded into the tendencies the same
            // way, whether the fixture stated them or not (explicit tendencies are the fixture's statement of
            // the player, and the archetype is a preference on top of it).
            PlayerArchetype archetype = spec.Archetype ??
                (_config.Ai.EnableArchetypes ? PlayerArchetypeProfile.DefaultFor(spec.Role) : PlayerArchetype.None);

            var player = new FootballerState
            {
                Id = spec.Id,
                Team = spec.Team,
                ShirtNumber = spec.ShirtNumber,
                Role = spec.Role,
                Archetype = archetype,
                Attributes = spec.Attributes,
                Tendencies = PlayerArchetypeProfile.Apply(
                    spec.Tendencies ?? PlayerTendencyProfile.ForRole(spec.Role), archetype),
                Position = spec.Position,
                PreviousPosition = spec.Position,
                Velocity = spec.Velocity,
                FacingXZ = spec.FacingXZ,
                Stamina01 = spec.Stamina01,
                MaxStamina01 = Math.Clamp(spec.Stamina01, 0.05f, 1.0f),
                TacticalAnchor = spec.Position,
                IsSubstitutedOrInjured = !spec.IsActiveOnPitch,

                // A fixture that hands this player the ball at kick-off is starting with the ball
                // under control, not with a first touch still to be won.
                ControlQuality01 = spec.Id == ballOwnerId ? 1.0f : 0f
            };

            _players.Add(player);

            IFootballerController controller;
            if (spec.Controller is not null)
            {
                controller = spec.Controller;
            }
            else if (humanId == spec.Id)
            {
                var human = new HumanInputController(spec.Id, _communication);
                LockedHumanController = human;
                controller = human;
            }
            else if (spec.Role == TacticalRole.Goalkeeper)
            {
                controller = new GoalkeeperController(_pitch, _config.Ai);
            }
            else
            {
                controller = new TacticalUtilityAiController(_pitch, _communication, _config.Ai, _decisionSeed);
            }

            _controllers[spec.Id] = controller;
        }
    }

    /// <summary>
    /// Replaces a footballer's controller.
    ///
    /// Audit F21: the pre-match human lock is an invariant of the match, not of the optional initial
    /// config, and the engine's authoritative <see cref="LockedHumanController"/> reference must always
    /// describe the controller that is actually installed:
    /// <list type="bullet">
    /// <item>the id must belong to this match (no accidental new players in the dictionary);</item>
    /// <item>a <see cref="HumanInputController"/> may only drive the player it is locked to;</item>
    /// <item>after kickoff a human controller may only be installed for the player that was locked at
    /// construction — a match created without a human can never gain one mid-match;</item>
    /// <item>after kickoff the locked human player cannot be handed to a non-human controller, so live
    /// input, the responder election and spectator fast-forward keep pointing at a real object.</item>
    /// </list>
    /// Pre-match (before the first tick) any controller may be installed, including a labelled
    /// <see cref="ControllerSourceType.HumanPreMatchLocked"/> replay used by determinism tests.
    /// </summary>
    public void OverrideController(int playerId, IFootballerController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);

        bool knownPlayer = false;
        foreach (var player in _players)
        {
            if (player.Id != playerId) continue;
            knownPlayer = true;
            break;
        }
        if (!knownPlayer)
            throw new ArgumentOutOfRangeException(nameof(playerId), playerId,
                $"No footballer with id {playerId} is part of this match.");

        if (controller is HumanInputController human && human.LockedPlayerId != playerId)
        {
            throw new InvalidOperationException(
                $"Pre-match lock violation: a HumanInputController locked to Player #{human.LockedPlayerId} " +
                $"cannot control Player #{playerId}.");
        }

        bool isLockedHumanPlayer = _config.DesignatedHumanPlayerId == playerId ||
                                   LockedHumanController?.LockedPlayerId == playerId;

        if (CurrentTick > 0)
        {
            if (controller.SourceType == ControllerSourceType.HumanPreMatchLocked && !isLockedHumanPlayer)
            {
                throw new InvalidOperationException(
                    "Cannot switch human control to another footballer during an active match.");
            }

            if (isLockedHumanPlayer && controller is not HumanInputController)
            {
                throw new InvalidOperationException(
                    $"Cannot hand the locked human player (#{playerId}) to a non-human controller during an " +
                    "active match; the human lock is chosen before kickoff.");
            }
        }

        _controllers[playerId] = controller;

        // A replacement is a discontinuity for the new controller: whatever it inherits from its own
        // construction must not be mixed with the previous controller's passage of play (A1.5).
        if (controller is IAiStateResettable resettable)
        {
            resettable.ResetForPhase(AiResetReason.ControllerReplaced);
            LastAiResetReason = AiResetReason.ControllerReplaced;
            LastAiResetTick = CurrentTick;
        }

        // Keep the authoritative human reference consistent with the installed controller.
        if (controller is HumanInputController installedHuman)
        {
            LockedHumanController = installedHuman;
            ActiveHumanPlayerId = installedHuman.LockedPlayerId;
        }
        else if (isLockedHumanPlayer)
        {
            LockedHumanController = null;
            ActiveHumanPlayerId = null;
        }
    }

    /// <summary>
    /// Queues a deterministic substitution for <paramref name="team"/> to be executed at the next dead-ball
    /// stoppage (throw-in, corner, goal kick, free kick, penalty, goal scored, pre-kickoff, or half-time).
    /// Returns <c>false</c> if the team has reached <see cref="MaxSubstitutionsPerTeam"/>, the outgoing shirt
    /// is not active on the pitch, or a substitution for that shirt is already pending.
    /// </summary>
    public bool QueueSubstitution(TeamId team, int outgoingShirtNumber, MatchPlayerSpec incomingSpec)
    {
        ArgumentNullException.ThrowIfNull(incomingSpec);
        if (_rulesEngine.Phase == MatchPhase.FullTime) return false;
        if (outgoingShirtNumber < 1 || outgoingShirtNumber > _config.PlayersPerTeam) return false;

        int pendingForTeam = 0;
        for (int i = 0; i < _pendingSubstitutions.Count; i++)
        {
            PendingSubstitution p = _pendingSubstitutions[i];
            if (p.Team != team) continue;
            pendingForTeam++;
            if (p.OutgoingShirtNumber == outgoingShirtNumber) return false;
        }

        if (SubstitutionsUsed(team) + pendingForTeam >= MaxSubstitutionsPerTeam) return false;

        FootballerState? outgoing = FindActivePlayerByShirt(team, outgoingShirtNumber);
        if (outgoing is null) return false;

        if (incomingSpec.Attributes is not null)
            SimulationConfigValidation.ValidatePlayerAttributes(incomingSpec.Attributes, "Substitute");
        if (incomingSpec.Tendencies is not null)
            SimulationConfigValidation.ValidateTendencies(incomingSpec.Tendencies, "Substitute");

        _pendingSubstitutions.Add(new PendingSubstitution(team, outgoingShirtNumber, incomingSpec));
        return true;
    }

    public IFootballerController GetController(int playerId) => _controllers[playerId];
    public FootballerObservation? GetLastObservation(int playerId) =>
        _latestObservations.TryGetValue(playerId, out var obs) ? obs : null;

    /// <summary>
    /// A9.3: cumulative AI work for the whole match, merged from the controllers that generated it plus
    /// the team-level refreshes this engine drives. A probe calls this once at the end: the per-tick
    /// decision path never aggregates anything, so the counters cannot become a hot path.
    /// </summary>
    public AiWorkStats GetAiWorkStats()
    {
        var total = new AiWorkStats();
        foreach (IFootballerController controller in _controllers.Values)
        {
            switch (controller)
            {
                case TacticalUtilityAiController utility:
                    total.Add(utility.CandidateWork);
                    total.Add(utility.ReceptionWork);
                    break;
                case GoalkeeperController keeper:
                    total.Add(keeper.Work);
                    break;
            }
        }

        total.RecordBeliefRebuilds(_beliefRebuildCount);
        return total;
    }

    /// <summary>
    /// Returns the execution layer's accepted/refused contact outcomes to the controllers that
    /// buffer input, so a refused human kick is retried instead of silently lost (audit F17).
    /// </summary>
    private void ApplyContactFeedback()
    {
        IReadOnlyList<BallContactAttempt> attempts = _executionSystem.ContactAttempts;
        for (int i = 0; i < attempts.Count; i++)
        {
            BallContactAttempt attempt = attempts[i];
            if (attempt.Executed || !attempt.WantedContact) continue;
            if (_controllers.TryGetValue(attempt.PlayerId, out IFootballerController? controller))
            {
                if (controller is HumanInputController human)
                {
                    human.AcknowledgeContactAttempt(attempt);
                }
                else if (controller is TacticalUtilityAiController ai)
                {
                    ai.AcknowledgeContactAttempt(attempt);
                }
            }
        }
    }

    public void StepTick()
    {
        float dt = SimConstants.FixedDeltaTime;

        // Audit F06: full time ends authoritative gameplay. The Godot node keeps calling StepTick,
        // so returning here must leave the match bit-for-bit unchanged.
        if (_rulesEngine.Phase == MatchPhase.FullTime) return;

        CurrentTick++;

        if (LockedHumanController != null && !LockedHumanController.IsSpectatorMode)
        {
            // L4: no LINQ in the per-tick path; the id is known and the loop is bounded by the squad.
            FootballerState? humanPlayer = null;
            for (int index = 0; index < _players.Count; index++)
            {
                if (_players[index].Id != LockedHumanController.LockedPlayerId) continue;
                humanPlayer = _players[index];
                break;
            }
            if (humanPlayer is not null && !humanPlayer.IsActiveOnPitch)
                LockedHumanController.NotifyPlayerUnavailableForMatch();

            // Stage SP5: poll one-shot human stoppage requests deterministically at the start of the tick.
            if (!LockedHumanController.IsSpectatorMode)
            {
                if (LockedHumanController.ConsumePendingTakeSetPieceRequest())
                    RequestTakeSetPiece();
                if (LockedHumanController.ConsumePendingSkipStoppage())
                    RequestSkipStoppage();
            }
        }

        if (_communication.TryConsumeTakeSetPieceRequest(out int pendingTakePlayerId))
            _rulesEngine.RequestTakeSetPiece(pendingTakePlayerId, _players, Ball);

        float homeDirX = _rulesEngine.GetHomeAttackDirectionX();

        int claimsBefore = _tacticalCoordinator.ClaimChanges;

        // A3.1: the rules engine owns the restart; the tactical context mirrors what it has armed. Read
        // before any decision so what a player sees this tick is the restart in force this tick — an
        // armed restart is an exclusive claim on the ball, even though ownership is reset by the stoppage.
        _tacticalCoordinator.ObserveRestart(
            _rulesEngine.ActiveRestart, _rulesEngine.RestartTeam, Ball, homeDirX);

        // Audit F06 / SP1: distinguish open/ready play from live stoppage sub-phases
        // (Aftermath and TransitionJog) and legacy InstantReady pause windows.
        StoppageSubPhase subPhase = _rulesEngine.SubPhase;
        bool livePlay = !_rulesEngine.IsPlaySuspended;
        RestartExecutionContext restartCtx = _rulesEngine.BuildExecutionContext();

        if (livePlay)
        {
            // Audit F10: possession comes from the ownership model (control or a deliberate play),
            // not from a bare last touch, and is confirmed every tick so a change is immediate.
            // A3.1/A3.2: the same read splits the claim from the ball's stability, and a turnover
            // re-resolves the phase and both zones on this tick instead of waiting out a dwell.
            _tacticalCoordinator.ObservePossession(_possessionTracker.Current, Ball, homeDirX, dt);
            bool turnover = _tacticalCoordinator.ClaimChanges != claimsBefore;

            // AUD-12 + turnover ordering: refresh anchors on configured perception cadence AND immediately
            // on any turnover before evaluating line bands or electing the ball responder so defending
            // CBs never inherit stale attacking anchors on tick 1 of an opponent counter-attack.
            if (turnover || CurrentTick % _anchorRefreshTicks == 1 % _anchorRefreshTicks)
            {
                _tacticalCoordinator.UpdateTeamAnchors(_players, Ball, homeDirX);
                AnchorRefreshCount++;
            }

            // Audit F04: persistent team-level jobs relative to the actual carrier/loose ball.
            // A2.6: the job coordinator reads the teams' *beliefs*, not the authoritative positions, so
            // an opponent nobody has seen cannot pull a defender out of shape. The belief views are
            // rebuilt on the cadence the jobs are actually recomputed, not every tick.
            TeamId? possessingTeam = _tacticalCoordinator.ConfirmedPossessingTeam;
            if (_teamJobs.WillRecompute(possessingTeam, CurrentTick))
                UpdateTeamBeliefs();

            // A7.2: the team-wide defensive instruction currently in force reaches the one allocator as a
            // bounded preference on the A6.3 line band — never as an immediate move of a player. A step/drop
            // call is read before the jobs update so this tick's band already includes it; the board's own
            // delay and expiry are what keep the instruction from being a per-tick reflex.
            float homeLineCallShift = LineCallShiftFor(TeamId.Home);
            float awayLineCallShift = LineCallShiftFor(TeamId.Away);

            BallPossessionSnapshot possession = _possessionTracker.Current;
            int? humanPlayerId = LockedHumanController?.LockedPlayerId;
            Vector2 ballXZ = new(Ball.Position.X, Ball.Position.Z);
            bool homeHumanPressing = PressPolicy.IsHumanActivelyPressing(
                _players, TeamId.Home, humanPlayerId, possession, ballXZ);
            bool awayHumanPressing = PressPolicy.IsHumanActivelyPressing(
                _players, TeamId.Away, humanPlayerId, possession, ballXZ);

            DefensiveLineBand homeBand = _teamJobs.LineBandOf(TeamId.Home);
            DefensiveLineBand awayBand = _teamJobs.LineBandOf(TeamId.Away);
            if (turnover || (!homeBand.IsValid && possessingTeam != TeamId.Home))
            {
                float homeTurnoverShift = turnover ? 0f : _teamJobs.TurnoverOf(TeamId.Home).LineShiftMeters;
                homeBand = possessingTeam == TeamId.Home
                    ? DefensiveLineBand.None
                    : DefensiveLineModel.Evaluate(
                        TeamId.Home, _players, Ball, possession, _homeBelief,
                        _config.HomeProfile, homeDirX, _pitch,
                        homeTurnoverShift, homeLineCallShift,
                        homeHumanPressing ? humanPlayerId : null);
            }
            if (turnover || (!awayBand.IsValid && possessingTeam != TeamId.Away))
            {
                float awayTurnoverShift = turnover ? 0f : _teamJobs.TurnoverOf(TeamId.Away).LineShiftMeters;
                awayBand = possessingTeam == TeamId.Away
                    ? DefensiveLineBand.None
                    : DefensiveLineModel.Evaluate(
                        TeamId.Away, _players, Ball, possession, _awayBelief,
                        _config.AwayProfile, -homeDirX, _pitch,
                        awayTurnoverShift, awayLineCallShift,
                        awayHumanPressing ? humanPlayerId : null);
            }

            // One centrally elected ball responder per team, using real time-to-reach. The human is
            // never elected as an AI responder, so an idle human cannot switch the AI off the ball.
            int? homeTrapPresser = _communication.Traps.TryGetLive(TeamId.Home, CurrentTick, out TrapContract homeTrap)
                ? homeTrap.PresserId
                : null;
            int? awayTrapPresser = _communication.Traps.TryGetLive(TeamId.Away, CurrentTick, out TrapContract awayTrap)
                ? awayTrap.PresserId
                : null;
            _ballResponderElection.Update(
                _players, Ball, possession, humanPlayerId,
                homeDirX, homeTrapPresser, awayTrapPresser,
                homeBand, awayBand,
                _tacticalCoordinator.HomeFormation, _tacticalCoordinator.AwayFormation);

            int? homeTrapScreenId = null;
            int? homeTrapCoverId = null;
            if (_communication.Traps.TryGetLive(TeamId.Home, CurrentTick, out TrapContract liveHomeTrap))
            {
                homeTrapScreenId = liveHomeTrap.ScreenId;
                homeTrapCoverId = liveHomeTrap.CoverId;
            }
            int? awayTrapScreenId = null;
            int? awayTrapCoverId = null;
            if (_communication.Traps.TryGetLive(TeamId.Away, CurrentTick, out TrapContract liveAwayTrap))
            {
                awayTrapScreenId = liveAwayTrap.ScreenId;
                awayTrapCoverId = liveAwayTrap.CoverId;
            }

            bool activeSetPieceSetup = _rulesEngine.ActiveRestart != RestartKind.None &&
                                       _rulesEngine.SubPhase is StoppageSubPhase.Ready or StoppageSubPhase.RunUp;
            if (activeSetPieceSetup)
            {
                if (_rulesEngine.DesignatedSetPieceTakerId is int spTakerId &&
                    _teamJobs.Get(spTakerId)?.Job != TacticalJob.SetPieceTaker)
                {
                    _rulesEngine.RefreshSetPieceShape(_players, CurrentTick);
                }
            }
            else
            {
                _teamJobs.Update(
                    _players, Ball, possession, possessingTeam,
                    _ballResponderElection.GetResponder(TeamId.Home),
                    _ballResponderElection.GetResponder(TeamId.Away),
                    homeDirX, CurrentTick, _config.HomeProfile, _config.AwayProfile,
                    _homeBelief, _awayBelief,
                    _tacticalCoordinator.HomeFormation, _tacticalCoordinator.AwayFormation,
                    _tacticalCoordinator.HomeContext, _tacticalCoordinator.AwayContext,
                    homeLineCallShift, awayLineCallShift, humanPlayerId,
                    homeTrapScreenId, awayTrapScreenId,
                    homeTrapCoverId, awayTrapCoverId);
            }

            int? homeEffectivePresser = homeHumanPressing ? humanPlayerId : _ballResponderElection.GetResponder(TeamId.Home);
            int? awayEffectivePresser = awayHumanPressing ? humanPlayerId : _ballResponderElection.GetResponder(TeamId.Away);

            // A6.1: one second man per team, elected once from the team's shared inputs. Resolving it
            // independently in each defender's noisy observation let two equidistant centre-backs both
            // decide they were the nearest eligible player and step in together.
            int? homeSupportPresser = ElectSupportPresser(TeamId.Home, possession, humanPlayerId, homeEffectivePresser);
            int? awaySupportPresser = ElectSupportPresser(TeamId.Away, possession, humanPlayerId, awayEffectivePresser);

            // A8.4: one short trap contract per team, elected once from the same shared inputs (own exact
            // positions, the team belief, the presser, the second man and the allocator's assignments). The trap
            // is kept or ended here, so every player's observation this tick sees the same contract.
            _communication.Traps.Update(
                TeamId.Home, _players, _homeBelief, possession,
                _ballResponderElection.GetResponder(TeamId.Home), homeSupportPresser, _teamJobs,
                humanPlayerId, homeDirX, _config.HomeProfile.Compactness01, _pitch, CurrentTick,
                _config.Ai.EnableTrapContracts && _config.HomeProfile.TacticalCohesion01 >= 0.55f);
            _communication.Traps.Update(
                TeamId.Away, _players, _awayBelief, possession,
                _ballResponderElection.GetResponder(TeamId.Away), awaySupportPresser, _teamJobs,
                humanPlayerId, -homeDirX, _config.AwayProfile.Compactness01, _pitch, CurrentTick,
                _config.Ai.EnableTrapContracts && _config.AwayProfile.TacticalCohesion01 >= 0.55f);

            // A8.5: one restart routine, elected once while the rules engine has a restart armed. Read after the
            // rules engine has armed (or consumed) this tick's restart and before any observation is built, so
            // every participant sees the same routine and the designated taker can play it on this tick. The
            // election uses the restarting team's own exact positions, its shared belief of the opponents and the
            // rules engine's own restart state — the rules engine keeps the placement, the taker and the phase.
            TeamId restartTeam = _rulesEngine.RestartTeam;
            _communication.Restarts.Update(
                restartTeam, _rulesEngine.ActiveRestart,
                new Vector2(Ball.Position.X, Ball.Position.Z),
                _rulesEngine.DesignatedSetPieceTakerId, _players,
                restartTeam == TeamId.Home ? _homeBelief : _awayBelief,
                restartTeam == TeamId.Home ? _config.HomeProfile : _config.AwayProfile,
                humanPlayerId, restartTeam == TeamId.Home ? homeDirX : -homeDirX, _pitch,
                Ball.LastTouchedByPlayerId, Ball.LastTouchedByTeam, CurrentTick,
                _config.Ai.EnableRestartRoutines && (restartTeam == TeamId.Home ? _config.HomeProfile : _config.AwayProfile).TacticalCohesion01 >= 0.48f);

            foreach (var p in _players)
            {
                if (!p.IsActiveOnPitch) continue;
                var profile = p.Team == TeamId.Home ? _config.HomeProfile : _config.AwayProfile;
                float attackDirX = p.Team == TeamId.Home ? homeDirX : -homeDirX;
                bool isTaker = _rulesEngine.DesignatedSetPieceTakerId == p.Id;

                // A9.3 part 2: the observation's entity list is reused per observer. It is valid until this
                // player's next observation (next tick); everything that reads a published observation does
                // so between ticks, and nothing may hold one across that player's rebuild.
                if (!_observationVisibleBuffers.TryGetValue(p.Id, out List<PerceivedEntity>? visibleBuffer))
                {
                    visibleBuffer = new List<PerceivedEntity>(_players.Count - 1);
                    _observationVisibleBuffers[p.Id] = visibleBuffer;
                }

                bool isHumanPressing = p.Team == TeamId.Home ? homeHumanPressing : awayHumanPressing;
                int? effectiveTeamPresser = p.Team == TeamId.Home ? homeEffectivePresser : awayEffectivePresser;
                float? nominalSlotWorldZ = _tacticalCoordinator.FormationFor(p.Team).TryGetWorldAnchor(p.Id, attackDirX, out Vector3 worldSlotAnchor)
                    ? worldSlotAnchor.Z
                    : null;
                var obs = _perceptionSystem.BuildObservation(
                    p, _players, Ball, _tacticalCoordinator.ConfirmedPossessingTeam,
                    _rulesEngine.Phase, _rulesEngine.MatchClockSeconds,
                    attackDirX, isTaker, profile, _perceptionRng,
                    possession, isHumanPressing ? false : _ballResponderElection.IsResponder(p.Team, p.Id), _teamJobs.Get(p.Id), CurrentTick,
                    _tacticalCoordinator.ContextFor(p.Team), _teamJobs.SecurityOf(p.Team),
                    effectiveTeamPresser, _teamJobs.LineBandOf(p.Team),
                    p.Team == TeamId.Home ? homeSupportPresser : awaySupportPresser,
                    _teamJobs.TurnoverOf(p.Team),
                    // A7.2: what this player's own team has already said, through the communication delay.
                    _communication.Calls.BuildContext(p.Team, p.Id, CurrentTick),
                    // A8.1: the bounded combination this player is part of, if any. Read here (once, from
                    // the match's own board) so every decision the player makes this tick sees the same
                    // contract and no scorer reads the board directly.
                    _communication.Combinations.TryGetContext(p.Team, p.Id, CurrentTick,
                        out CombinationContext combination)
                        ? combination
                        : CombinationContext.None,
                    // A8.4: the short trap this player is part of, if any. Read once here from the match's own
                    // board, like the combination above, so every decision sees the same contract and no scorer
                    // reads the board directly.
                    _communication.Traps.ContextFor(p.Team, p.Id, CurrentTick),
                    // A8.5: the restart routine this player is part of, if any. Read once here from the match's own
                    // board for the same reason: the taker's delivery and the keeper's goal-kick distribution both
                    // read the routine from the observation, never from the board.
                    _communication.Restarts.ContextFor(p.Team, p.Id, CurrentTick),
                    visibleBuffer,
                    subPhase,
                    _rulesEngine.SubPhaseTimer,
                    _rulesEngine.RestartSpot,
                    _rulesEngine.CanSkipCurrentStoppage,
                    nominalSlotWorldZ);
                _latestObservations[p.Id] = obs;

                // AUD-13c: the player's own shout is published after the whole observation pass, never here.
                // Publishing inside this loop made a tick-T call audible on tick T to every player whose
                // observation was still to be built — i.e. to every player registered after its caller — but
                // not to players registered before him, so zero-delay reception depended on player id.
                // The publication loop below keeps the same per-player order and tick stamp.

                var cmd = _controllers[p.Id].Decide(obs, dt);

                // Stage SP4/SP5: when a designated taker (AI or human) in Ready emits a kick from their
                // run-up mark behind the ball (penalty, corner, or free kick), commit a deterministic RunUp
                // so they sprint into the ball and strike on impact reach.
                if (subPhase == StoppageSubPhase.Ready &&
                    _rulesEngine.DesignatedSetPieceTakerId == p.Id &&
                    cmd.KickType != KickIntentType.None &&
                    _rulesEngine.ActiveRestart is RestartKind.PenaltyKick or RestartKind.CornerKick
                        or RestartKind.FreeKick or RestartKind.IndirectFreeKick or RestartKind.GoalKick)
                {
                    Vector2 toSpot = new(_rulesEngine.RestartSpot.X - p.Position.X, _rulesEngine.RestartSpot.Z - p.Position.Z);
                    float distToSpot = toSpot.Length();
                    float kickReach = BallContactRules.ReachRadius(
                        p.Attributes.ReachRadius, keeperHandling: false, isDiving: false,
                        requestingTackle: false, receivingOrDribbling: false);
                    if (distToSpot > kickReach)
                    {
                        float runUpDuration = _rulesEngine.ActiveRestart == RestartKind.PenaltyKick ? 1.45f : 0.95f;
                        if (_rulesEngine.CommitRunUp(p.Id, cmd, runUpDuration))
                        {
                            subPhase = _rulesEngine.SubPhase;
                            restartCtx = _rulesEngine.BuildExecutionContext();
                        }
                    }
                }

                // SP1 RunUp: when the designated taker has committed a run-up kick, accelerate
                // along the run-up vector and fire the committed command strictly inside kickReach.
                if (subPhase == StoppageSubPhase.RunUp &&
                    _rulesEngine.DesignatedSetPieceTakerId == p.Id &&
                    _rulesEngine.CommittedRunUpCommand is FootballerCommand committed)
                {
                    Vector2 toSpot = new(_rulesEngine.RestartSpot.X - p.Position.X, _rulesEngine.RestartSpot.Z - p.Position.Z);
                    float distToSpot = toSpot.Length();
                    float kickReach = BallContactRules.ReachRadius(
                        p.Attributes.ReachRadius, keeperHandling: false, isDiving: false,
                        requestingTackle: false, receivingOrDribbling: false);
                    float strikeTriggerDist = MathF.Max(0.45f, kickReach - 0.08f);
                    Vector2 approachDir = distToSpot > 1e-4f
                        ? toSpot / distToSpot
                        : SimMath.SafeNormalize(p.FacingXZ, Vector2.UnitX);

                    if (distToSpot <= strikeTriggerDist || _rulesEngine.SubPhaseTimer >= _rulesEngine.SubPhaseMaxDuration)
                    {
                        // Keep advancing into the ball while striking so a marginal-reach taker never brakes short.
                        cmd = committed with
                        {
                            DesiredMoveDirectionXZ = approachDir,
                            Sprint = true
                        };
                    }
                    else
                    {
                        cmd = new FootballerCommand(
                            approachDir, approachDir, true, false, false, false, false, Vector3.Zero,
                            KickIntentType.None, Vector3.Zero, 0f, 0f);
                    }
                }

                p.LastCommand = cmd;

                if (DecisionTrace.IsEnabled)
                    RecordDecisionTrace(p, obs);
            }

            // AUD-13c: publish every AI player's team call only now that all observations for this tick
            // exist. The order, the tick stamp, the board state each Publish sees, and therefore every
            // counter/suppression/eviction outcome are unchanged; only the observation build is no longer
            // interleaved with them. A call published on tick T is first heard on tick T+1 by every
            // team-mate, whichever id direction it travels; at the shipped 18-tick delay a same-tick call
            // was never usable, so the shipped path is bit-for-bit unchanged (AudFixCallOrderTests pins
            // both properties, the default one on a full eleven-a-side passage).
            foreach (var p in _players)
            {
                if (!p.IsActiveOnPitch) continue;
                if (_controllers[p.Id].SourceType != ControllerSourceType.AI) continue;
                TeamCallPlanner.Publish(_latestObservations[p.Id], _communication.Calls, _config.Ai);
            }

            _executionSystem.UpdateLocomotionAndContacts(
                _players, Ball, _executionRng, dt,
                _tackleFoulCallback,
                CurrentTick,
                new ReceptionAssistContext(possession.State, possession.IntendedReceiverId, humanPlayerId),
                homeDirX,
                restartCtx);

            // Audit F14: the first touch after a restart IS the restart's play. Stamp it with the
            // restart kind so the rules engine can apply the Law 11 exemptions (no offside from a
            // throw-in/goal kick/corner) and the no-direct-goal rule for indirect restarts.
            _rulesEngine.StampRestartOrigin(_executionSystem.ContactEvents);

            // A1.4: freeze the world as it was when these contacts were made. The rules engine runs
            // after the physics step below, so a laws decision read from the live ball would be
            // decided by where the ball is heading rather than where it was played.
            _contactGeometry.Capture(CurrentTick, _players, Ball.Position);

            // Audit F17: statistics come from the contacts execution actually made, never from the
            // commands above. A kick that lost the tick's arbitration is not a pass attempt.
            _statistics.ApplyContacts(_executionSystem.ContactEvents, CurrentTick);

            // W5 additive observer: the same authoritative contacts feed the per-player lines. Observation
            // only — it consumes no randomness and mutates nothing but its own counters.
            PlayerStats.ApplyContacts(_executionSystem.ContactEvents, CurrentTick);

            // A8.1: a contract's continuation is the kick it actually became. Applied from the same
            // contact events the rules engine and the statistics consume, so a combination is attributed
            // to a play — never to two players happening to stand near each other.
            _communication.Combinations.ApplyContacts(_executionSystem.ContactEvents, CurrentTick);
            AppendContactLog(_executionSystem.ContactEvents);
            ApplyContactFeedback();

            // Consume this tick's plays so the next tick's decisions see the new ownership.
            _possessionTracker.Update(_players, Ball, _executionSystem.ContactEvents, dt);

            // A8.1: a contract belongs to the possession it was made in (the exit gate's "no contract
            // outlives its possession"). Read after the ownership model has consumed this tick, so a team
            // that has just lost the ball ends its contracts before its next decisions.
            _communication.Combinations.ObservePossession(_possessionTracker.Current.PossessionTeam, CurrentTick);

            _ballSolver.Step(Ball, dt);
        }
        else
        {
            // A restart/pause is not open play: ownership and pass chains cannot survive it.
            _possessionTracker.Reset();
            _statistics.ResetPassPhase();
            PlayerStats.ResetPassPhase(CurrentTick);

            if (subPhase == StoppageSubPhase.Aftermath)
            {
                StepAftermathLocomotionAndBall(dt, homeDirX, restartCtx);
            }
            else if (subPhase == StoppageSubPhase.TransitionJog)
            {
                StepTransitionJogLocomotion(dt, restartCtx);
            }
        }

        // Stage SP3: process any queued human take-set-piece opt-in before stepping stoppages/rules.
        if (_communication.TryConsumeTakeSetPieceRequest(out int requestedTakerId))
            _rulesEngine.RequestTakeSetPiece(requestedTakerId, _players, Ball);

        // Audit F08: hand this tick's plays to the rules engine, then drain them so a restart
        // triggered by an offside offence cannot be re-evaluated twice.
        _rulesEngine.StepRules(
            _players, Ball, _config.HalfDurationSeconds, dt,
            livePlay ? _executionSystem.ContactEvents : null,
            livePlay ? _contactGeometry : null);

        // W5: goals, cards and the final whistle feed the per-player lines; full time freezes them.
        PlayerStats.ApplyRuleEvents(_rulesEngine.Events, CurrentTick);
        if (_rulesEngine.Phase == MatchPhase.FullTime && !PlayerStats.HasCapturedEnd)
        {
            PlayerStats.CaptureEnd(_players, _rulesEngine.MatchClockSeconds);
        }

        ApplyResetHooks();

        if (_pendingSubstitutions.Count > 0 && IsDeadBallStoppage(_rulesEngine.Phase))
            ProcessPendingSubstitutions();

        if (livePlay)
            _executionSystem.ContactEvents.Clear();

        RecordTickAnalytics(homeDirX, livePlay);
    }

    /// <summary>
    /// Deterministic skip trigger (Stage SP1): while the active stoppage is in
    /// <see cref="StoppageSubPhase.Aftermath"/> or <see cref="StoppageSubPhase.TransitionJog"/>,
    /// snaps all players cleanly to their legal <see cref="StoppageSubPhase.Ready"/> positions,
    /// spots the ball, clears residual velocity, and increments
    /// <see cref="MatchRulesEngine.StoppageTransitionCutCount"/>.
    /// </summary>
    public bool RequestSkipStoppage() => _rulesEngine.RequestSkipStoppage(_players, Ball);

    /// <summary>
    /// Stage SP3 in-match opt-in: designates the locked human player as the active set-piece taker
    /// during <see cref="StoppageSubPhase.Aftermath"/> or <see cref="StoppageSubPhase.TransitionJog"/>
    /// when they are an eligible active player on the restarting team (never overriding GK goal kicks
    /// unless the locked human is the goalkeeper).
    /// </summary>
    public bool RequestTakeSetPiece()
    {
        if (LockedHumanController?.LockedPlayerId is not int humanId)
            return false;

        return _rulesEngine.RequestTakeSetPiece(humanId, _players, Ball);
    }

    private void StepAftermathLocomotionAndBall(float dt, float homeDirX, in RestartExecutionContext restartCtx)
    {
        int? humanId = LockedHumanController?.LockedPlayerId;
        bool isGoal = _rulesEngine.Phase == MatchPhase.GoalScored;
        TeamId? scoringTeam = _rulesEngine.LastGoalScoringTeam;
        int? scorerId = _rulesEngine.LastGoalScorerId;

        Vector3? scorerPos = null;
        if (isGoal && scorerId is int sid)
        {
            for (int i = 0; i < _players.Count; i++)
            {
                if (_players[i].Id == sid && _players[i].IsActiveOnPitch)
                {
                    scorerPos = _players[i].Position;
                    break;
                }
            }
        }

        for (int i = 0; i < _players.Count; i++)
        {
            FootballerState p = _players[i];
            if (!p.IsActiveOnPitch) continue;

            // Pre-match human lock invariant: AI never writes commands for the locked human player.
            if (humanId == p.Id && LockedHumanController is not null)
            {
                p.LastCommand = LockedHumanController.DecideStoppageJog(
                    p, _rulesEngine.SubPhase, _rulesEngine.ActiveRestart, _rulesEngine.RestartTeam,
                    _rulesEngine.RestartSpot, _rulesEngine.CanSkipCurrentStoppage,
                    _rulesEngine.DesignatedSetPieceTakerId == p.Id, dt);
                continue;
            }

            if (isGoal && scoringTeam.HasValue && p.Team == scoringTeam.Value)
            {
                Vector2 targetXZ;
                if (p.Id == scorerId)
                {
                    // Scorer peels off toward the near corner flag in celebration.
                    float cornerSignZ = p.Position.Z >= 0f ? 1f : -1f;
                    float attackDirX = p.Team == TeamId.Home ? homeDirX : -homeDirX;
                    targetXZ = new Vector2(attackDirX * (_pitch.HalfLength - 4.0f), cornerSignZ * (_pitch.HalfWidth - 4.0f));
                }
                else if (scorerPos.HasValue)
                {
                    targetXZ = new Vector2(scorerPos.Value.X, scorerPos.Value.Z);
                }
                else
                {
                    targetXZ = new Vector2(p.Position.X, p.Position.Z);
                }

                Vector2 toTarget = targetXZ - new Vector2(p.Position.X, p.Position.Z);
                float dist = toTarget.Length();
                Vector2 dir = dist > 2.0f ? toTarget / dist : Vector2.Zero;
                Vector2 facing = dist > 1e-4f ? toTarget / dist : p.FacingXZ;
                p.LastCommand = new FootballerCommand(
                    dir * 0.70f, facing, false, false, false, false, false, Vector3.Zero,
                    KickIntentType.None, Vector3.Zero, 0f, 0f);
            }
            else
            {
                // Decelerate smoothly while turning toward the ball / centre.
                Vector2 toBall = new(Ball.Position.X - p.Position.X, Ball.Position.Z - p.Position.Z);
                Vector2 facing = toBall.LengthSquared() > 1e-4f ? Vector2.Normalize(toBall) : p.FacingXZ;
                p.LastCommand = new FootballerCommand(
                    Vector2.Zero, facing, false, false, false, false, false, Vector3.Zero,
                    KickIntentType.None, Vector3.Zero, 0f, 0f);
            }
        }

        _executionSystem.UpdateLocomotionOnly(_players, Ball, dt, restartCtx);
        _ballSolver.Step(Ball, dt);
    }

    private void StepTransitionJogLocomotion(float dt, in RestartExecutionContext restartCtx)
    {
        int? humanId = LockedHumanController?.LockedPlayerId;
        float homeDirX = _rulesEngine.GetHomeAttackDirectionX();
        RestartKind activeRestart = _rulesEngine.ActiveRestart;
        TeamId restartTeam = _rulesEngine.RestartTeam;
        Vector3 restartSpot = _rulesEngine.RestartSpot;

        for (int i = 0; i < _players.Count; i++)
        {
            FootballerState p = _players[i];
            if (!p.IsActiveOnPitch) continue;

            // Pre-match human lock invariant: never overwrite locked human movement with AI.
            if (humanId == p.Id && LockedHumanController is not null)
            {
                p.LastCommand = LockedHumanController.DecideStoppageJog(
                    p, _rulesEngine.SubPhase, activeRestart, restartTeam,
                    restartSpot, _rulesEngine.CanSkipCurrentStoppage,
                    _rulesEngine.DesignatedSetPieceTakerId == p.Id, dt);
                continue;
            }

            if (_rulesEngine.TryGetStoppageAnchor(p.Id, out Vector3 anchor))
            {
                bool isTaker = _rulesEngine.DesignatedSetPieceTakerId == p.Id;
                bool isOpponent = p.Team != restartTeam;
                bool encroaching = isOpponent &&
                                   !isTaker &&
                                   MatchRulesEngine.IsPlayerEncroaching(
                                       p, activeRestart, restartTeam, restartSpot,
                                       _rulesEngine.DesignatedSetPieceTakerId, homeDirX, _pitch);

                Vector2 steerTargetXZ = new(anchor.X, anchor.Z);
                if (encroaching)
                {
                    // Push encroaching opponents straight out of the illegal zone (9.15 m circle on
                    // free kicks/corners, or penalty area on goal kicks) at sprint speed so they never
                    // linger 2-4 m from the ball or cut across the 6-yard box during setup.
                    Vector3 legalExit = MatchRulesEngine.ClampToLegalStoppagePosition(
                        p.Position, p.Team, p.Role, p.Id,
                        activeRestart, restartTeam, restartSpot,
                        _rulesEngine.DesignatedSetPieceTakerId, homeDirX, _pitch);
                    if (activeRestart == RestartKind.GoalKick)
                    {
                        steerTargetXZ = new Vector2(legalExit.X, legalExit.Z);
                    }
                    else
                    {
                        Vector2 exitDir = SimMath.SafeNormalize(
                            new Vector2(legalExit.X - p.Position.X, legalExit.Z - p.Position.Z),
                            new Vector2(anchor.X - p.Position.X, anchor.Z - p.Position.Z));
                        Vector2 anchorDir = SimMath.SafeNormalize(
                            new Vector2(anchor.X - p.Position.X, anchor.Z - p.Position.Z),
                            exitDir);
                        Vector2 blend = SimMath.SafeNormalize(exitDir * 0.72f + anchorDir * 0.28f, exitDir);
                        steerTargetXZ = new Vector2(p.Position.X + blend.X * 6.0f, p.Position.Z + blend.Y * 6.0f);
                    }
                }
                else if (isOpponent && activeRestart == RestartKind.GoalKick)
                {
                    // Prevent an opponent outside the box from cutting through the 6-yard/penalty box
                    // when their anchor lies across the opposite side of the restarting goal area.
                    float restartOwnGoalX = restartTeam == TeamId.Home
                        ? -homeDirX * _pitch.HalfLength
                        : homeDirX * _pitch.HalfLength;
                    float outwardSign = restartOwnGoalX >= 0f ? -1f : 1f;
                    float boxFrontX = restartOwnGoalX + outwardSign * (_pitch.PenaltyAreaLength + 1.0f);
                    float halfBoxW = _pitch.PenaltyAreaWidth * 0.5f + 0.8f;
                    float midX = 0.5f * (p.Position.X + anchor.X);
                    float midZ = 0.5f * (p.Position.Z + anchor.Z);
                    if (MathF.Abs(midX - restartOwnGoalX) < _pitch.PenaltyAreaLength + 0.5f &&
                        MathF.Abs(midZ) < halfBoxW)
                    {
                        steerTargetXZ = new Vector2(boxFrontX, anchor.Z);
                    }
                }

                Vector2 toTarget = new(steerTargetXZ.X - p.Position.X, steerTargetXZ.Y - p.Position.Z);
                float dist = toTarget.Length();

                if (dist > 0.25f)
                {
                    Vector2 moveDir = toTarget / dist;
                    float throttle = encroaching || dist > 2.0f ? 1.0f : Math.Clamp(dist / 2.0f, 0.30f, 1.0f);
                    bool sprint = encroaching || (isTaker && dist > 3.0f) || dist > 8.0f;
                    p.LastCommand = new FootballerCommand(
                        moveDir * throttle, moveDir, sprint, false, false, false, false, Vector3.Zero,
                        KickIntentType.None, Vector3.Zero, 0f, 0f);
                }
                else
                {
                    Vector2 facing = isTaker
                        ? _rulesEngine.TakerSetupFacingXZ
                        : SimMath.SafeNormalize(
                            new Vector2(restartSpot.X - p.Position.X, restartSpot.Z - p.Position.Z),
                            p.FacingXZ);
                    p.LastCommand = new FootballerCommand(
                        Vector2.Zero, facing, false, false, false, false, false, Vector3.Zero,
                        KickIntentType.None, Vector3.Zero, 0f, 0f);
                }
            }
            else
            {
                p.LastCommand = new FootballerCommand(
                    Vector2.Zero, p.FacingXZ, false, false, false, false, false, Vector3.Zero,
                    KickIntentType.None, Vector3.Zero, 0f, 0f);
            }
        }

        _executionSystem.UpdateLocomotionOnly(_players, Ball, dt, restartCtx);
    }

    private static bool IsDeadBallStoppage(MatchPhase phase) => phase is
        MatchPhase.PreKickoff or
        MatchPhase.HalfTime or
        MatchPhase.GoalScored or
        MatchPhase.ThrowIn or
        MatchPhase.GoalKick or
        MatchPhase.CornerKick or
        MatchPhase.FreeKick or
        MatchPhase.PenaltyKick;

    private FootballerState? FindActivePlayerByShirt(TeamId team, int shirtNumber)
    {
        for (int i = 0; i < _players.Count; i++)
        {
            FootballerState p = _players[i];
            if (p.Team == team && p.ShirtNumber == shirtNumber && p.IsActiveOnPitch)
                return p;
        }
        return null;
    }

    private void ProcessPendingSubstitutions()
    {
        bool anyExecuted = false;
        float matchMinute = MathF.Max(0f, _rulesEngine.MatchClockSeconds) / 60f;

        for (int i = 0; i < _pendingSubstitutions.Count; i++)
        {
            PendingSubstitution pending = _pendingSubstitutions[i];
            if (SubstitutionsUsed(pending.Team) >= MaxSubstitutionsPerTeam) continue;

            FootballerState? outgoing = FindActivePlayerByShirt(pending.Team, pending.OutgoingShirtNumber);
            if (outgoing is null) continue;

            MatchPlayerSpec spec = pending.IncomingSpec;
            TacticalRole incomingRole = spec.Role ?? outgoing.Role;
            PlayerArchetype archetype = spec.Archetype != PlayerArchetype.None
                ? spec.Archetype
                : (_config.Ai.EnableArchetypes
                    ? PlayerArchetypeProfile.ForShirt(incomingRole, outgoing.ShirtNumber, _config.PlayersPerTeam)
                    : PlayerArchetype.None);

            PlayerAttributes attributes = spec.Attributes ?? new PlayerAttributes
            {
                PreferredFoot = outgoing.ShirtNumber is 3 or 7 or 11 ? Footedness.Left : Footedness.Right
            };
            if (spec.PreferredFoot is { } foot && attributes.PreferredFoot != foot)
            {
                attributes = WithPreferredFoot(attributes, foot);
            }

            PlayerTendencies tendencies = spec.Tendencies ?? PlayerTendencyProfile.For(incomingRole, archetype);

            // 1. Deactivate outgoing player and record their exit minute/stamina.
            outgoing.IsSubstitutedOrInjured = true;
            outgoing.Velocity = Vector3.Zero;
            outgoing.ControlQuality01 = 0f;
            _inactivePlayerIds.Add(outgoing.Id);
            PlayerStats.MarkSubstitutedOut(outgoing.Id, outgoing.MaxStamina01, matchMinute);

            if (_controllers.TryGetValue(outgoing.Id, out IFootballerController? outgoingCtrl) &&
                outgoingCtrl is IAiStateResettable outgoingReset)
            {
                outgoingReset.ResetForPhase(AiResetReason.PlayerRemoved);
            }
            _perceptionSystem.Forget(outgoing.Id);
            _communication.Combinations.ReleasePlayer(outgoing.Id, CurrentTick);
            _communication.Traps.ReleasePlayer(outgoing.Id, CurrentTick);
            _communication.Restarts.ReleasePlayer(outgoing.Id, CurrentTick);
            _latestObservations.Remove(outgoing.Id);

            if (ActiveHumanPlayerId == outgoing.Id)
            {
                ActiveHumanPlayerId = null;
                LockedHumanController?.NotifyPlayerUnavailableForMatch();
            }

            // 2. Spawn incoming substitute in the outgoing player's tactical slot.
            int incomingId = _nextPlayerId++;
            var incoming = new FootballerState
            {
                Id = incomingId,
                Team = outgoing.Team,
                ShirtNumber = outgoing.ShirtNumber,
                Role = incomingRole,
                Archetype = archetype,
                Attributes = attributes,
                Tendencies = tendencies,
                Position = outgoing.Position,
                PreviousPosition = outgoing.Position,
                Velocity = Vector3.Zero,
                FacingXZ = outgoing.FacingXZ,
                TacticalAnchor = outgoing.TacticalAnchor,
                Stamina01 = Math.Clamp(spec.InitialStamina01, 0.05f, 1.0f),
                MaxStamina01 = Math.Clamp(spec.InitialStamina01, 0.05f, 1.0f)
            };

            _players.Add(incoming);
            PlayerStats.RegisterSubstitute(incoming, spec.Name, matchMinute, spec.ExternalId);
            _tacticalCoordinator.TransferFormationSlot(outgoing.Team, outgoing.Id, incoming.Id, incoming.Role);

            if (spec.IsHuman)
            {
                var humanCtrl = new HumanInputController(incoming.Id, _communication);
                LockedHumanController = humanCtrl;
                ActiveHumanPlayerId = incoming.Id;
                _controllers[incoming.Id] = humanCtrl;
            }
            else if (incomingRole == TacticalRole.Goalkeeper)
            {
                _controllers[incoming.Id] = new GoalkeeperController(_pitch, _config.Ai);
            }
            else
            {
                _controllers[incoming.Id] = new TacticalUtilityAiController(_pitch, _communication, _config.Ai, _decisionSeed);
            }

            if (pending.Team == TeamId.Home) _homeSubstitutionsUsed++;
            else _awaySubstitutionsUsed++;

            _executedSubstitutions.Add(new MatchSubstitutionEvent(
                CurrentTick,
                matchMinute,
                pending.Team,
                outgoing.ShirtNumber,
                outgoing.Id,
                incoming.Id,
                spec.Name ?? string.Empty,
                incomingRole,
                spec.IsHuman,
                spec.ExternalId));

            anyExecuted = true;
        }

        _pendingSubstitutions.Clear();

        if (anyExecuted)
        {
            ResetAiState(AiResetReason.MatchRestart);
        }
    }

    /// <summary>
    /// Rebuilds each team's picture of its opponents from the observations the players built last tick
    /// (A2.6).
    ///
    /// One tick of lag is deliberate: a team acts on what it saw, not on what is true now. The very
    /// first tick has no observations at all, so the views are seeded once from the world — the same
    /// "first look" rule perception uses, so a squad does not start blind at kickoff.
    /// </summary>
    private void UpdateTeamBeliefs()
    {
        _beliefRebuildCount++;

        if (!_homeBelief.HasBeenBuilt)
        {
            // AUD-03: the first look after kickoff *or* after a phase reset that dropped the observations
            // (see ResetAiState). Seeding here is what makes the first tick after the reset safe: rebuilding
            // from observations at this point would publish an empty or previous-passage belief, so the
            // observation rebuild resumes on the first rebuild that has second-half sightings.
            _homeBelief = TeamBelief.FromTruth(TeamId.Home, _players);
            _awayBelief = TeamBelief.FromTruth(TeamId.Away, _players);
            return;
        }

        _homeBelief.RebuildFromObservations(_players, _latestObservations);
        _awayBelief.RebuildFromObservations(_players, _latestObservations);
    }

    /// <summary>
    /// Elects the team's second presser from its shared belief and its own exact player positions, or
    /// returns null when the team is not defending against a controlled carrier. The value is published in
    /// every player's observation so all of them resolve the same man (A6.1: exactly one second man).
    /// </summary>
    private int? ElectSupportPresser(
        TeamId team,
        BallPossessionSnapshot possession,
        int? humanPlayerId,
        int? effectivePresserId)
    {
        if (possession.State != BallControlState.Controlled ||
            possession.PossessionTeam == team ||
            possession.ControllingPlayerId is not int carrierId)
        {
            return null;
        }

        float homeDirX = _rulesEngine.GetHomeAttackDirectionX();
        float attackDirX = team == TeamId.Home ? homeDirX : -homeDirX;
        TeamBelief belief = team == TeamId.Home ? _homeBelief : _awayBelief;
        int elected = PressPolicy.ElectSupportPresser(
            team, _players, belief,
            effectivePresserId, carrierId, humanPlayerId, _pitch,
            _teamJobs.LineBandOf(team), attackDirX,
            _tacticalCoordinator.FormationFor(team));

        // Zero is a real answer ("nobody may step in"): publish it so the observation does not fall back
        // to each defender's noisy independent resolution.
        return elected;
    }

    /// <summary>
    /// A7.2: the line-band shift this team's live step/drop call asks for, or zero. Drop outranks step
    /// inside the board; the value is re-clamped by <see cref="DefensiveLineModel"/> so it can bias the
    /// band but never defeat the ball, run or keeper caps.
    /// </summary>
    private float LineCallShiftFor(TeamId team) =>
        _communication.Calls.TryGetLineDirective(team, CurrentTick, out TeamCall directive)
            ? TeamCallPlanner.LineShiftMeters(directive.Kind)
            : 0f;

    /// <summary>
    /// A9.3 part 2: the tackle-foul verdict the execution layer asks for on contact. Kept as a method so
    /// the delegate can be created once in the constructor instead of as a closure per tick; it reads the
    /// same rules engine, players and ball the lambda did.
    /// </summary>
    private bool EvaluateTackleFoulForContact(int tacklerId, int victimId, Vector3 position, float severity) =>
        _rulesEngine.EvaluateTackleFoul(tacklerId, victimId, position, severity, _players, Ball);

    /// <summary>
    /// Records what the installed controller chose. A utility AI exposes its scored candidates, so the
    /// trace can name the runner-up and the margin; any other controller (keeper, human, scripted) is
    /// recorded by its debug summary with no candidate set, which is the truth about it.
    /// </summary>
    private void RecordDecisionTrace(FootballerState player, in FootballerObservation observation)
    {
        if (_controllers.TryGetValue(player.Id, out IFootballerController? controller) &&
            controller is TacticalUtilityAiController ai)
        {
            // The controller owns the selection (it is the only place that knows the commitment
            // bonus), so the trace reports its decision rather than re-deriving one from the raw table.
            UtilityCandidate selected = ai.LastSelected;
            UtilityCandidate? runnerUp = ai.LastRunnerUp;

            DecisionTrace.Record(
                CurrentTick, observation, selected.ActionName, selected.UtilityScore,
                runnerUp?.ActionName, runnerUp?.UtilityScore ?? 0f, ai.LastCandidateCount,
                target: selected.TargetXZ,
                targetPlayerId: player.LastCommand.IntendedReceiverId,
                candidateKey: selected.Key.IsNone ? null : selected.Key.Describe(),
                terms: selected.Terms,
                // A4.6: the refusal reasons the action set recorded. Copied only while tracing, so the
                // decision path itself never allocates for diagnostics.
                rejections: CopyRejections(ai));
            return;
        }

        DecisionTrace.Record(
            CurrentTick, observation, controller?.GetDebugSummary() ?? "Uncontrolled", 0f,
            null, 0f, 0, targetPlayerId: player.LastCommand.IntendedReceiverId);
    }

    /// <summary>
    /// Copies the action set's refusal reasons for one trace entry (A4.6), or null when there are none. Only
    /// called while tracing is on, so the allocation belongs to diagnostics rather than to a decision.
    /// </summary>
    private static IReadOnlyList<CandidateRejection>? CopyRejections(TacticalUtilityAiController ai)
    {
        int count = ai.RejectionCount;
        if (count == 0) return null;

        var copy = new CandidateRejection[count];
        for (int index = 0; index < count; index++) copy[index] = ai.GetRejection(index);
        return copy;
    }

    /// <summary>
    /// Drops AI state that belongs to a passage of play whenever the authoritative world says the passage
    /// ended (A1.5): a restart, the interval, full time, a player leaving the pitch.
    ///
    /// This is deliberately driven from the engine's phase and availability, not from the AI's own idea
    /// of what happened. A controller that decided for itself that a restart occurred would be another
    /// place for the two views to diverge.
    /// </summary>
    private void ApplyResetHooks()
    {
        MatchPhase phase = _rulesEngine.Phase;
        if (phase != _lastPhase)
        {
            AiResetReason? reason = phase switch
            {
                MatchPhase.HalfTime => AiResetReason.HalfTime,
                MatchPhase.FullTime => AiResetReason.FullTime,
                MatchPhase.ThrowIn or MatchPhase.GoalKick or MatchPhase.CornerKick or MatchPhase.FreeKick
                    or MatchPhase.PenaltyKick or MatchPhase.GoalScored => AiResetReason.MatchRestart,
                _ => null
            };

            _lastPhase = phase;
            if (reason is AiResetReason resetReason)
            {
                ResetAiState(resetReason);
                LastAiResetReason = resetReason;
                LastAiResetTick = CurrentTick;
            }
        }

        foreach (FootballerState player in _players)
        {
            bool active = player.IsActiveOnPitch;
            bool wasActive = !_inactivePlayerIds.Contains(player.Id);
            if (active || !wasActive) continue;

            _inactivePlayerIds.Add(player.Id);
            if (_controllers.TryGetValue(player.Id, out IFootballerController? controller) &&
                controller is IAiStateResettable resettable)
            {
                resettable.ResetForPhase(AiResetReason.PlayerRemoved);
            }
            // A3.3: a player who left the pitch cannot own a place in the formation. The players who
            // remain keep their own slots, which is what keeps the shape plausible with ten men.
            _tacticalCoordinator.FormationFor(player.Team).Remove(player.Id);
            _perceptionSystem.Forget(player.Id);
            // A8.1: a contract he was part of ends with him — an inactive player must not keep owning a
            // contract or a return region.
            _communication.Combinations.ReleasePlayer(player.Id, CurrentTick);
            // A8.4: the same rule for a trap role: an inactive player must not keep owning the press, the
            // screen or the cover inside a live contract.
            _communication.Traps.ReleasePlayer(player.Id, CurrentTick);
            // A8.5: and for a restart routine: an inactive player must not keep owning the taker, support or
            // target role inside a routine.
            _communication.Restarts.ReleasePlayer(player.Id, CurrentTick);
            LastAiResetReason = AiResetReason.PlayerRemoved;
            LastAiResetTick = CurrentTick;
        }
    }

    /// <summary>Notifies every controller and perception that a discontinuity occurred.</summary>
    private void ResetAiState(AiResetReason reason)
    {
        foreach (FootballerState player in _players)
        {
            if (!_controllers.TryGetValue(player.Id, out IFootballerController? controller)) continue;
            if (controller is IAiStateResettable resettable)
                resettable.ResetForPhase(reason);
        }

        // Ball-reaction history describes how the ball has been moving *for this player*. It is dropped
        // only when the world is genuinely reset — the interval and full time, where direction reverses and
        // every position is re-placed. A restart is ordinary play: the ball is placed within a few metres of
        // where it left, and `ObservedBallState` already ignores a teleport, so wiping the history for a
        // throw-in would make the first look after every stoppage blind for no reason.
        if (reason is AiResetReason.HalfTime or AiResetReason.FullTime)
        {
            _perceptionSystem.Clear();

            // AUD-03: the observations and the team beliefs built from them describe the first half's world
            // — opposite attacking directions, pre-kickoff positions. Live play is off across the interval,
            // so nothing would refill the observations before the second half's first live tick, where
            // UpdateTeamBeliefs() runs before the perception loop: the first-half beliefs would be rebuilt
            // from the stale snapshots and fed to the jobs, the support-presser election, the traps and the
            // restart routine. Dropping both makes the first live tick take the same first-look seed the
            // kickoff takes (see UpdateTeamBeliefs), and the rebuild from observations resumes once the
            // perception loop has published second-half observations.
            _latestObservations.Clear();
            _homeBelief = new TeamBelief(TeamId.Home);
            _awayBelief = new TeamBelief(TeamId.Away);
        }

        // A7.2: a shout belongs to the passage it was made in, and every call lifetime is under two
        // seconds anyway — but a restart also moves the ball and re-places the teams, so a call about the
        // old picture must not survive it. The board is empty by construction at half time; clearing on
        // every reset is the honest statement rather than an assumption about timing.
        _communication.Calls.ClearAll();
        _communication.ClearTeammateDirective();
        _communication.ClearTakeSetPieceRequest();

        // A8.1: a contract is a promise about a passage of play; a restart or an interval ends it. Clearing
        // on every reset is the honest statement rather than an assumption about how long the promise would
        // have lasted — the same rule A7.2's calls follow (and for the same reason: the ball is re-placed).
        _communication.Combinations.ClearAll(CurrentTick);

        // A8.4: a trap is a commitment about one picture of one passage; the restart re-places the ball and the
        // teams, so no trap survives it. Clearing also clears the recovery windows: a new passage is a new
        // chance to trap.
        _communication.Traps.ClearAll(CurrentTick);

        // A8.5: a restart routine belongs to the restart it was elected for, so a reset ends it. When the reset is
        // a different restart already armed under it, the honest ending is "replaced"; otherwise the world was
        // simply reset.
        _communication.Restarts.ClearAll(_rulesEngine.ActiveRestart);

        // AUD-03: the allocator's assignments, coverage requests, line bands and turnover commitments are
        // passage-of-play state too. Without this reset a quick restart kept the pre-stoppage anchors for
        // up to MinimumHoldTicks, and an open coverage request (720-tick bound) could outlive the passage
        // it protected. The coordinator forces its next live pass, so nobody starts the new passage idle.
        _teamJobs.ResetForPhase(reason);

        // AUD-03: a run advertisement is a promise about the passage it was published in. The board relied
        // on each runner withdrawing his own shout; a discontinuity must not depend on that, so both teams'
        // promises are dropped here (the same rule A7.2's calls and A8.1's contracts follow).
        _communication.Runs.Clear(TeamId.Home);
        _communication.Runs.Clear(TeamId.Away);
    }

    private void AppendContactLog(IReadOnlyList<BallContactEvent> events)
    {
        if (events.Count == 0) return;

        int overflow = _contactLog.Count + events.Count - MaxContactLogEntries;
        if (overflow > 0)
        {
            if (overflow >= _contactLog.Count) _contactLog.Clear();
            else _contactLog.RemoveRange(0, overflow);
        }

        for (int i = 0; i < events.Count; i++)
            _contactLog.Add(events[i]);
    }

    private void RecordTickAnalytics(float homeDirX, bool livePlay)
    {
        Analytics.TotalTicks = CurrentTick;
        Analytics.HomeGoals = _rulesEngine.HomeScore;
        Analytics.AwayGoals = _rulesEngine.AwayScore;

        if (!livePlay) return;

        // Audit F17: possession must come from the ownership model (control or a deliberate play),
        // not from Ball.LastTouchedByTeam — a save/parry changes the last touch without handing the
        // ball to the keeper's team, and a stopped phase is not possession for anybody.
        BallPossessionSnapshot possession = _possessionTracker.Current;

        if (possession.PossessionTeam == TeamId.Home)
        {
            Analytics.HomePossessionTicks++;
            _homeTerritoryAccum += Ball.Position.X * homeDirX;
        }
        else if (possession.PossessionTeam == TeamId.Away)
        {
            Analytics.AwayPossessionTicks++;
            _awayTerritoryAccum += Ball.Position.X * (-homeDirX);
        }

        if (possession.IsControlledBy(TeamId.Home)) Analytics.HomeControlledPossessionTicks++;
        else if (possession.IsControlledBy(TeamId.Away)) Analytics.AwayControlledPossessionTicks++;

        if (CurrentTick % 30 == 0)
        {
            _sampleCount++;
            float homeSpan = ComputeTeamSpanZ(TeamId.Home);
            float awaySpan = ComputeTeamSpanZ(TeamId.Away);
            _homeWidthAccum += homeSpan;
            _awayWidthAccum += awaySpan;

            // A4: the shape the *profile* is about is the one a team holds while it has the ball. The
            // possession-scoped sample is kept beside the unconditional one rather than replacing it, so
            // the older number stays comparable within this version.
            if (possession.PossessionTeam == TeamId.Home)
            {
                _homeAttackingWidthAccum += homeSpan;
                _homeAttackingWidthSamples++;
            }
            else if (possession.PossessionTeam == TeamId.Away)
            {
                _awayAttackingWidthAccum += awaySpan;
                _awayAttackingWidthSamples++;
            }

            Analytics.HomeAverageBallTerritoryX = Analytics.HomePossessionTicks > 0
                ? (float)(_homeTerritoryAccum / Analytics.HomePossessionTicks)
                : 0f;
            Analytics.AwayAverageBallTerritoryX = Analytics.AwayPossessionTicks > 0
                ? (float)(_awayTerritoryAccum / Analytics.AwayPossessionTicks)
                : 0f;
            Analytics.HomeAverageTeamWidthMeters = (float)(_homeWidthAccum / _sampleCount);
            Analytics.AwayAverageTeamWidthMeters = (float)(_awayWidthAccum / _sampleCount);
            Analytics.HomeAttackingWidthMeters = _homeAttackingWidthSamples > 0
                ? (float)(_homeAttackingWidthAccum / _homeAttackingWidthSamples)
                : 0f;
            Analytics.AwayAttackingWidthMeters = _awayAttackingWidthSamples > 0
                ? (float)(_awayAttackingWidthAccum / _awayAttackingWidthSamples)
                : 0f;
        }
    }

    private float ComputeTeamSpanZ(TeamId team)
    {
        float minZ = float.MaxValue;
        float maxZ = float.MinValue;
        foreach (var p in _players)
        {
            if (!p.IsActiveOnPitch || p.Role == TacticalRole.Goalkeeper || p.Team != team) continue;
            if (p.Position.Z < minZ) minZ = p.Position.Z;
            if (p.Position.Z > maxZ) maxZ = p.Position.Z;
        }
        return maxZ > minZ ? maxZ - minZ : 0f;
    }
}
