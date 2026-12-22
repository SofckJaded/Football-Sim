using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;

namespace FootballSim.Tactics;

/// <summary>
/// A persistent off-ball job (audit F04). Before this, every non-responder generated exactly one
/// "support/hold" command from a formation anchor, so ~90 % of outfield AI decisions were the same
/// action with no situational alternative.
/// </summary>
public enum TacticalJob
{
    /// <summary>No special assignment: hold the formation anchor.</summary>
    Shape,
    /// <summary>Possession: the planned receiver of the pass in flight / nearest collector.</summary>
    BallResponder,
    /// <summary>Possession: short, safe outlet behind the ball.</summary>
    NearOutlet,
    /// <summary>Possession: diagonal third-player option on the opposite side.</summary>
    ThirdPlayerOption,
    /// <summary>Possession: hold the far-side touchline width.</summary>
    FarSideWidth,
    /// <summary>Possession: contextual run in behind, kept onside.</summary>
    DepthRun,
    /// <summary>Possession: full-back/winger overlap beyond a wide carrier.</summary>
    Overlap,
    /// <summary>Possession: cover behind the ball in case possession turns over.</summary>
    DefensiveCover,
    /// <summary>Out of possession: press the ball carrier / loose ball.</summary>
    Presser,
    /// <summary>Out of possession: cover behind the presser.</summary>
    CoverDefender,
    /// <summary>
    /// Out of possession: temporarily protect the region a line player vacated when he stepped out
    /// (A3.3). This is a *temporary responsibility*, not the owner's own duty: he holds it until
    /// handback is safe and then returns to his own job.
    /// </summary>
    ProtectGap,
    /// <summary>Out of possession: mark a dangerous attacker goal-side.</summary>
    Marker,
    /// <summary>Out of possession: hold the defensive line.</summary>
    DefensiveLine,
    /// <summary>Set piece (SP3): designated taker at the setup spot.</summary>
    SetPieceTaker,
    /// <summary>Set piece (SP3): attacking box runner / aerial target on corners and free kicks.</summary>
    SetPieceBoxAttack,
    /// <summary>Set piece (SP3): short-corner, layoff, or kickoff support option near the ball.</summary>
    SetPieceShortOption,
    /// <summary>Set piece (SP3): rest-defence cover behind the ball during attacking set pieces.</summary>
    SetPieceRestDefence,
    /// <summary>Set piece (SP3): defensive free-kick wall player at 9.15 m.</summary>
    SetPieceWall,
    /// <summary>Set piece (SP3): man-marker matched goal-side to an attacking set-piece runner.</summary>
    SetPieceBoxMark,
    /// <summary>Set piece (SP3): zonal box protector on corners and wide free kicks.</summary>
    SetPieceBoxZone,
    /// <summary>Set piece (SP3): throw-in receiving option (short feet, down-the-line, pivot, or safe backward outlet).</summary>
    SetPieceThrowSupport
}

/// <summary>An assigned job with the target point the player should work toward.</summary>
public readonly record struct TeamJobAssignment(
    TacticalJob Job,
    Vector3 Anchor,
    int? TargetPlayerId,
    string Reason)
{
    /// <summary>
    /// A3.3: the teammate whose vacated region this job protects, when the job is a temporary
    /// responsibility. Null for the player's own duty.
    /// </summary>
    public int? SourcePlayerId { get; init; }

    /// <summary>A3.3: true when the job is an exception layered on another player's region.</summary>
    public bool IsTemporary { get; init; }
}

/// <summary>
/// A6.3: one explicit transfer of marking responsibility. The threat crossed into another defender's zone,
/// so the job moved from one player to another on a stated tick, with both slots' distances recorded — a
/// handover that can be explained, rather than a silent re-selection when the hold happened to expire.
/// </summary>
public readonly record struct MarkingHandover(
    int Tick,
    int ThreatPlayerId,
    int FromPlayerId,
    int ToPlayerId,
    float FromSlotDistance,
    float ToSlotDistance)
{
    /// <summary>Compact text form for a probe or a failure message.</summary>
    public string Describe() =>
        $"tick {Tick}: #{ThreatPlayerId} from #{FromPlayerId} ({FromSlotDistance:F1} m slot)" +
        $" to #{ToPlayerId} ({ToSlotDistance:F1} m slot)";
}


/// <summary>
/// Assigns persistent, team-level off-ball jobs relative to the actual ball/carrier and keeps them
/// for a bounded period (audit F04). Jobs are recomputed every few ticks; a possession change
/// interrupts immediately. Formation anchors stay the constraint/fallback.
/// </summary>
public sealed partial class TeamJobCoordinator : IAiStateResettable
{
    /// <summary>
    /// AUD-12: live ticks between assignment passes for a coordinator built without a configuration. A
    /// configured match reads <see cref="AiRuntimeConfig.LocalCoordinationTicks"/> instead — the field the
    /// AI cadence documentation always said owned this interval but nothing read (AUD-12).
    /// </summary>
    private const int DefaultRecomputeIntervalTicks = 6;

    private const int MinimumHoldTicks = 42;

    /// <summary>A coverage request never outlives this window, whatever else happens (A3.5).</summary>
    private const int MaxCoverageHoldTicks = 720;

    /// <summary>
    /// How far out of the line a pressing defender must be before his slot counts as vacated, measured
    /// from the shape anchor he was given (metres). Below this the press has not really left a hole.
    /// </summary>
    private const float VacateDistanceMeters = 7f;

    /// <summary>The source is back in the region once he is this close to it, in metres.</summary>
    private const float HandbackDistanceMeters = 6f;

    /// <summary>A gap further than this from the ball is not in play and is not worth covering.</summary>
    private const float MaxVacancyDistanceMeters = 32f;

    /// <summary>The slot must be at least this far goal-side of the ball to be a gap, in metres.</summary>
    private const float SlotGoalSideMarginMeters = 4f;

    /// <summary>Largest distance a line player may travel to take a protection job.</summary>
    private const float MaxProtectorTravelMeters = 20f;

    /// <summary>
    /// AIB-3: attack-relative projection of the ball/carrier from which the final-third box duties are in
    /// play, in metres. The same threshold places the box-run target (the A9.6c/AUD-02 rule) and expands the
    /// depth-run cap from one runner to the near-post/far-post pair, so "two box runners" cannot quietly mean
    /// "two runners anywhere in the opposition half".
    /// </summary>
    public const float BoxRunReferenceProjX = 24f;

    /// <summary>
    /// Earlier box-run activation threshold when the ball/carrier is already in a wide crossing channel
    /// (|Z| >= 16 m), so strikers and far-side runners attack the penalty area before the winger reaches the byline.
    /// </summary>
    public const float BoxRunWideReferenceProjX = 22f;

    /// <summary>
    /// AIB-3: lateral lane of the second box runner's target, in metres. The first runner keeps his own lane
    /// (or the far half-space from the ball when he is central); the second attacks the opposite post, so the
    /// pair is a near-post/far-post split rather than two players attacking the same region.
    /// </summary>
    public const float BoxRunPostLaneMeters = 8f;

    /// <summary>
    /// How much better a refined job region has to score before the duty's nominal target is moved
    /// (A3.4). Without a margin the probe would follow the score's noise and the anchor would jitter.
    /// </summary>
    private const float RegionSwitchMargin = 0.05f;

    /// <summary>
    /// How much closer to the threat another defender's *slot* has to be before marking responsibility is
    /// handed over (A6.3), in metres. A threat drifting between two centre-backs must not change hands on
    /// every recompute, so the zone owner has to win by a real margin.
    /// </summary>
    private const float HandoverZoneMarginMeters = 3f;

    /// <summary>
    /// How close the new owner's slot must be to the threat for a handover to be worth making, in metres.
    /// Beyond this nobody owns him and the current marker keeps the job.
    /// </summary>
    private const float MaxZoneHandoverMeters = 14f;

    /// <summary>Handovers allowed per assignment pass. One, so the line can absorb it without cascading.</summary>
    private const int MaxHandoversPerPass = 1;

    /// <summary>
    /// AIB-3: how far behind the believed line a <see cref="TacticalJob.DepthRun"/>'s refined region may sit,
    /// in metres. A depth run's nominal target is already "the box, never behind the ball being delivered"
    /// (AUD-02); the local region search could still retreat it twelve metres into the space in front of the
    /// box when the box itself was crowded — the exact moment the box presence is needed — so the refinement
    /// gets this floor instead of leaving the duty as a midfield station.
    /// </summary>
    private const float DepthRunRefineLineMarginMeters = 6f;

    /// <summary>How many handover events the log keeps, so a match cannot grow it without limit.</summary>
    public const int MaxHandoverLogEntries = 128;

    private readonly PitchDimensions _pitch;
    private readonly Dictionary<int, TeamJobAssignment> _assignments = new();
    private readonly Dictionary<int, int> _assignedAtTick = new();
    /// <summary>One coverage request per team: reusing it is the cascade bound (A3.5).</summary>
    private readonly Dictionary<TeamId, CoverageRequest> _coverage = new();

    /// <summary>The defensive line band each team is currently standing in (A6.3).</summary>
    private readonly Dictionary<TeamId, DefensiveLineBand> _lineBands = new();

    /// <summary>Bounded log of explicit marking handovers (A6.3), oldest first.</summary>
    private readonly List<MarkingHandover> _handovers = new();

    /// <summary>
    /// Markers this profile allows in one pass (A6.3's zone/man mix). Set at the start of each team's pass
    /// so the keep loop and the assignment loop cannot disagree about the cap.
    /// </summary>
    private int _markerCap = 2;

    /// <summary>Handovers already made in this team's pass, against <see cref="MaxHandoversPerPass"/>.</summary>
    private int _handoversThisPass;

    /// <summary>
    /// The regions already handed out in this team's assignment pass (A3.4). Reused, because the
    /// staggering and channel terms need the teammates' targets and a per-pass list would allocate.
    /// </summary>
    private readonly List<AssignedRegion> _assignedRegions = new();

    /// <summary>
    /// A9.3 part 2: the working containers of one team's assignment pass — the duties already handed out,
    /// the players already taken, the players still available — reused across passes and cleared at the
    /// start of each, like <see cref="_assignedRegions"/>. Only <see cref="AssignTeam"/> and the helpers it
    /// calls touch them, and one team's pass completes before the next team's starts.
    /// </summary>
    private readonly Dictionary<TacticalJob, int> _jobCounts = new();
    private readonly HashSet<int> _takenPlayerIds = new();
    private readonly List<FootballerState> _availablePlayers = new();

    /// <summary>
    /// A9.3 part 2: the copy of <see cref="_availablePlayers"/> iterated while the line duty removes from
    /// the live list. A reused snapshot replaces <c>available.ToArray()</c> without changing the iteration:
    /// the copy is taken at the same point and in the same order.
    /// </summary>
    private readonly List<FootballerState> _availablePlayersSnapshot = new();

    /// <summary>
    /// A9.3 part 2: the marking pass's threat list, reused per recompute. Cleared and refilled before the
    /// sort, so its contents and order are exactly the ones the per-pass allocation produced.
    /// </summary>
    private readonly List<TeamBelief.Opponent> _threats = new();

    /// <summary>
    /// How wide the team currently being assigned wants to be (A3.4). Set at the start of its pass so the
    /// width and channel terms score regions against the profile rather than against the full pitch.
    /// </summary>
    private float _attackingWidth01 = 0.55f;

    /// <summary>
    /// AUD-01c diagnostics: the half-width target, in metres, the most recent assignment pass placed its
    /// width duties at. It is a pure function of the pitch and the profile's
    /// <see cref="TeamTacticalProfile.AttackingWidth01"/>, exposed so a test can pin the formula; no
    /// decision path reads it.
    /// </summary>
    private float _attackingWidthTargetMeters;

    /// <summary>
    /// AIB-3: the attacking context of the team pass currently being assigned — whether that team has the
    /// ball and where the reference point (carrier, or the ball) is in attack-relative projection. The duty
    /// caps are a function of these, so a final-third box-attacking mix is allowed without raising a global
    /// constant that would also spend the second runner during the build-up.
    /// </summary>
    private bool _assigningInPossession;
    private float _assigningReferenceProjX;
    private bool _assigningBoxRunPossible;
    private TeamFormation? _assigningFormation;
    private float _assigningAttackDirX = 1f;

    /// <summary>The rest-defence picture from each team's last in-possession pass (A3.6).</summary>
    private readonly Dictionary<TeamId, RestDefence> _security = new();

    /// <summary>The turnover response in force for each team (A6.4), with the tick it was chosen on.</summary>
    private readonly Dictionary<TeamId, TurnoverCommitment> _turnovers = new();

    private TeamId? _lastPossessionTeam;
    private int _lastRecomputeTick;

    /// <summary>AUD-12: live ticks between assignment passes, from the match's AI configuration.</summary>
    private readonly int _recomputeIntervalTicks;

    /// <summary>
    /// AUD-03: a phase reset drops every assignment, so the next live tick must recompute even when the
    /// turnover/cadence test would otherwise skip it. Set by <see cref="ResetForPhase"/>, consumed by the
    /// next <see cref="Update"/>.
    /// </summary>
    private bool _recomputePending = true;

    /// <summary>
    /// The last tick this coordinator was asked about, used as the closing tick when a phase reset closes
    /// an open coverage request (<see cref="ResetForPhase"/> has no tick of its own).
    /// </summary>
    private int _observedTick;

    /// <summary>
    /// A9.2: whether the defending side maintains A3.5's local coverage request. On unless a configuration
    /// says otherwise; standalone fixtures (no configuration) keep today's behaviour.
    /// </summary>
    private readonly bool _localCoverEnabled;

    /// <summary>
    /// A9.2: whether the allocator reasons about A3.6's rest-defence picture. On unless a configuration says
    /// otherwise; the ablation makes the picture read fully secure so it never withholds a forward duty.
    /// </summary>
    private readonly bool _restDefenceEnabled;

    /// <param name="pitch">The pitch the jobs are placed on.</param>
    /// <param name="ai">
    /// The match's validated AI configuration (A9.2). Null — standalone fixtures — keeps every ablation
    /// switch at its shipped default, which is what makes an unconfigured fixture behave exactly as before.
    /// </param>
    public TeamJobCoordinator(PitchDimensions pitch, AiRuntimeConfig? ai = null)
    {
        _pitch = pitch;
        _localCoverEnabled = ai?.EnableLocalCover != false;
        _restDefenceEnabled = ai?.EnableRestDefence != false;
        // AUD-12: the allocator's recompute cadence is the configured local-coordination cadence. With no
        // configuration the shipped literal (6) is used, so an unconfigured fixture is unchanged.
        _recomputeIntervalTicks = ai?.LocalCoordinationTicks ?? DefaultRecomputeIntervalTicks;
        _lastRecomputeTick = -_recomputeIntervalTicks;
        _coverage[TeamId.Home] = new CoverageRequest(TeamId.Home);
        _coverage[TeamId.Away] = new CoverageRequest(TeamId.Away);
    }

    public IReadOnlyDictionary<int, TeamJobAssignment> Assignments => _assignments;

    /// <summary>
    /// The team's coverage request (A3.5). There is exactly one per team and it is reused, so a caller
    /// reads <see cref="CoverageRequest.IsLive"/> and <see cref="CoverageRequest.State"/> rather than
    /// testing for null. Its bid table and close reason are the evidence for how it ended.
    /// </summary>
    public CoverageRequest CoverageOf(TeamId team) => _coverage[team];

    /// <summary>
    /// The rest-defence picture from <paramref name="team"/>'s most recent in-possession pass (A3.6).
    /// Diagnostics and tests read it to explain why a forward duty was or was not offered. With the A9.2
    /// rest-defence ablation active the picture is the neutral fully-secure one, whatever the pass evaluated,
    /// because that is what every consumer — the allocator's gates and the published observation — must see.
    /// </summary>
    public RestDefence SecurityOf(TeamId team) =>
        _restDefenceEnabled
            ? (_security.TryGetValue(team, out RestDefence security) ? security : default)
            : TransitionSecurityModel.FullySecure;

    /// <summary>
    /// The depth band <paramref name="team"/>'s defensive line is standing in (A6.3), or an invalid band
    /// while that team has the ball or has no line. The line's own job targets are placed from it, so this
    /// is the same fact the players' observations carry.
    /// </summary>
    public DefensiveLineBand LineBandOf(TeamId team) =>
        _lineBands.TryGetValue(team, out DefensiveLineBand band) ? band : DefensiveLineBand.None;

    /// <summary>
    /// The turnover response in force for <paramref name="team"/> (A6.4), with the four inputs it was
    /// compared on. The same object every player's observation carries, so a defender's press depth and the
    /// line's band are placed from one decision rather than two.
    /// </summary>
    public TurnoverSituation TurnoverOf(TeamId team) =>
        _turnovers.TryGetValue(team, out TurnoverCommitment? commitment)
            ? commitment.Situation
            : TurnoverSituation.None;

    /// <summary>Lifetime count of times <paramref name="team"/> chose <paramref name="response"/> (A6.4).</summary>
    public int TurnoverChoiceCount(TeamId team, TurnoverResponse response) =>
        _turnovers.TryGetValue(team, out TurnoverCommitment? commitment)
            ? commitment.CountOf(response)
            : 0;

    /// <summary>
    /// Explicit marking handovers this match has made, oldest first (A6.3), bounded to
    /// <see cref="MaxHandoverLogEntries"/>. Diagnostics and tests read it; no decision does.
    /// </summary>
    public IReadOnlyList<MarkingHandover> Handovers => _handovers;

    /// <summary>Lifetime count of marking handovers, including any dropped from the bounded log.</summary>
    public int HandoverCount { get; private set; }

    /// <summary>Lifetime count of coverage requests raised. Diagnostics and tests.</summary>
    public int CoverageRequestsOpened { get; private set; }

    /// <summary>Lifetime count of coverage requests closed, by any reason. Diagnostics and tests.</summary>
    public int CoverageRequestsClosed { get; private set; }

    /// <summary>
    /// AUD-03: number of authoritative phase resets this allocator has cleared its passage state for.
    /// Diagnostics and tests.
    /// </summary>
    public int PhaseResetCount { get; private set; }

    /// <summary>
    /// AUD-12: assignment passes actually run since construction. <see cref="WillRecompute"/> is the
    /// predicate the engine reads and <see cref="Update"/> is the pass itself, so a test can prove a
    /// configured cadence changes both. Diagnostics only — no decision path reads it.
    /// </summary>
    public int AssignmentPassCount { get; private set; }

    /// <summary>
    /// AUD-07 diagnostics: how many duties of <paramref name="job"/> the allocator counted in its most
    /// recent assignment pass. The counts are shared by both teams' passes and cleared at the start of
    /// each, so after an <see cref="Update"/> this is the second (away) team's tally — the one that
    /// survives. Tests read it to prove the counts describe the duties actually handed out; no decision
    /// path may read it.
    /// </summary>
    public int DutyCountOf(TacticalJob job) => _jobCounts.GetValueOrDefault(job);

    /// <summary>
    /// AUD-01c diagnostics: the half-width target the most recent assignment pass used for its width
    /// duties, in metres. Pure function of the pitch and the assigned team's
    /// <see cref="TeamTacticalProfile.AttackingWidth01"/>; a test pins the formula with it and no decision
    /// path reads it.
    /// </summary>
    public float AttackingWidthTargetMeters => _attackingWidthTargetMeters;

    /// <summary>
    /// AUD-03: drops the allocator's passage-of-play state at an authoritative discontinuity.
    ///
    /// The audit found the job coordinator was not on the engine's reset list, so an active coverage
    /// request (up to a 720-tick hold), its owner's temporary duty, every assignment, the line bands and
    /// the turnover commitments survived a restart into the next passage — and a quick restart where the
    /// same team kept the ball kept pre-stoppage anchors for up to <see cref="MinimumHoldTicks"/>. The
    /// next live tick is forced to recompute so no player starts the new passage with no duty.
    /// </summary>
    public void ResetForPhase(AiResetReason reason)
    {
        // Close through the one closing path, so the lifetime counters and the open request's stated
        // reason stay truthful (CloseCoverage also strips the owner's ProtectGap duty).
        CloseCoverage(TeamId.Home, CoverageRequestState.PassageEnded, _observedTick,
            $"phase reset ({reason})");
        CloseCoverage(TeamId.Away, CoverageRequestState.PassageEnded, _observedTick,
            $"phase reset ({reason})");

        _assignments.Clear();
        _assignedAtTick.Clear();
        _lineBands.Clear();
        _turnovers.Clear();
        _lastPossessionTeam = null;
        _recomputePending = true;
        PhaseResetCount++;
    }

    public TeamJobAssignment? Get(int playerId) =>
        _assignments.TryGetValue(playerId, out TeamJobAssignment assignment) ? assignment : null;

    /// <summary>
    /// True when this tick's call would actually recompute the assignments. The engine uses it to rebuild
    /// the teams' belief views on the cadence they are read (A2.6) instead of every tick.
    /// </summary>
    public bool WillRecompute(TeamId? possessingTeam, int tick) =>
        _recomputePending ||
        possessingTeam != _lastPossessionTeam ||
        tick - _lastRecomputeTick >= _recomputeIntervalTicks;

    public void Update(
        IReadOnlyList<FootballerState> players,
        BallState ball,
        BallPossessionSnapshot possession,
        TeamId? possessingTeam,
        int? homeResponderId,
        int? awayResponderId,
        float homeDirX,
        int tick,
        TeamTacticalProfile homeProfile,
        TeamTacticalProfile awayProfile,
        TeamBelief homeOpponents,
        TeamBelief awayOpponents,
        TeamFormation homeFormation,
        TeamFormation awayFormation,
        TeamContext? homeContext = null,
        TeamContext? awayContext = null,
        float homeLineCallShiftMeters = 0f,
        float awayLineCallShiftMeters = 0f,
        int? humanPlayerId = null,
        int? homeTrapScreenId = null,
        int? awayTrapScreenId = null,
        int? homeTrapCoverId = null,
        int? awayTrapCoverId = null)
    {
        _observedTick = tick;

        bool pending = _recomputePending;
        bool urgent = possessingTeam != _lastPossessionTeam;
        if (!pending && !urgent && tick - _lastRecomputeTick < _recomputeIntervalTicks)
            return;

        _recomputePending = false;
        _lastRecomputeTick = tick;
        _lastPossessionTeam = possessingTeam;
        AssignmentPassCount++;

        if (urgent)
        {
            _assignments.Clear();
            _assignedAtTick.Clear();
            // A turnover invalidates every coverage request: the region it protected belonged to the
            // passage that just ended (A3, exit gate "turnovers void duties").
            CloseCoverage(TeamId.Home, CoverageRequestState.PassageEnded, tick, "turnover");
            CloseCoverage(TeamId.Away, CoverageRequestState.PassageEnded, tick, "turnover");
        }

        AssignTeam(TeamId.Home, players, ball, possession, possessingTeam, homeResponderId, homeDirX, tick,
            homeProfile, homeOpponents, homeFormation, homeContext, homeLineCallShiftMeters, humanPlayerId, homeTrapScreenId, homeTrapCoverId);
        AssignTeam(TeamId.Away, players, ball, possession, possessingTeam, awayResponderId, -homeDirX, tick,
            awayProfile, awayOpponents, awayFormation, awayContext, awayLineCallShiftMeters, humanPlayerId, awayTrapScreenId, awayTrapCoverId);
    }

    private void AssignTeam(
        TeamId team,
        IReadOnlyList<FootballerState> players,
        BallState ball,
        BallPossessionSnapshot possession,
        TeamId? possessingTeam,
        int? responderId,
        float attackDirX,
        int tick,
        TeamTacticalProfile profile,
        TeamBelief opponents,
        TeamFormation formation,
        TeamContext? context,
        float lineCallShiftMeters = 0f,
        int? humanPlayerId = null,
        int? trapScreenId = null,
        int? trapCoverId = null)
    {
        Vector2 ballXZ = new(ball.Position.X, ball.Position.Z);

        // A3.4: each pass scores regions against the teammates already placed, so the list is cleared
        // per team and reused; the width the team wants is part of the score.
        _assignedRegions.Clear();
        _attackingWidth01 = profile.AttackingWidth01;

        // Width jobs must respect the team profile: a possession side stretches the pitch, a direct
        // side stays compact (the old constant touchline target erased the profile difference).
        // AUD-01c: the old multiplier reached 1.10 at AttackingWidth01 = 1, so the target (34.1 m) sat
        // outside the 34 m half-width and saturated against ClampToPitch from about 0.82 upwards. Capping
        // the profile term at 1.0 keeps the width strictly inside the pitch and monotonic in the profile.
        float wideZ = (_pitch.HalfWidth - 3f) *
                      (0.55f + 0.45f * Math.Clamp(profile.AttackingWidth01, 0f, 1f));
        _attackingWidthTargetMeters = wideZ;
        bool inPossession = possessingTeam == team;
        _assigningInPossession = inPossession;
        _assigningFormation = formation;
        _assigningAttackDirX = attackDirX;

        // A6.4: the team's answer to the turnover is decided before anything is placed from it, because the
        // line band and the marking mix are both consequences of that one answer.
        TurnoverSituation turnover = UpdateTurnover(
            team, players, ball, possession, opponents, profile, attackDirX, tick, context);

        // A6.3: one shared depth band for the line, from field position, passer pressure, credible runs and
        // the keeper's sweep cover. It is evaluated once per pass, before the keep loop can re-anchor a line
        // player, because a line that half-moved together is not a line.
        Vector2 ownGoalXZ = new(-attackDirX * _pitch.HalfLength, 0f);
        int boxMarkerBonus = 0;
        int midfieldOutletBonus = 0;
        if (!inPossession)
        {
            bool ballInOwnThird = ballXZ.X * attackDirX <= -(_pitch.HalfLength / 3f);
            int boxThreats = 0;
            int ballNearbyOpponents = 0;
            IReadOnlyList<TeamBelief.Opponent> believed = opponents.Opponents;
            for (int i = 0; i < believed.Count; i++)
            {
                TeamBelief.Opponent opp = believed[i];
                if (opp.Role == TacticalRole.Goalkeeper) continue;
                if (Vector2.Distance(opp.PositionXZ, ownGoalXZ) <= 24f) boxThreats++;
                if (Vector2.Distance(opp.PositionXZ, ballXZ) <= 22f) ballNearbyOpponents++;
            }

            boxMarkerBonus = boxThreats >= 2 ? 2 : (ballInOwnThird ? 1 : 0);
            midfieldOutletBonus = (ballNearbyOpponents >= 2 && profile.PressingIntensity01 >= 0.45f) ? 1 : 0;
        }

        _markerCap = Math.Clamp(
            DefensiveLineModel.MarkerCount(profile) + turnover.MarkerAdjustment + boxMarkerBonus + midfieldOutletBonus,
            1, MaxPerJob(TacticalJob.Marker));
        _handoversThisPass = 0;

        bool humanPressing = !inPossession &&
                             PressPolicy.IsHumanActivelyPressing(players, team, humanPlayerId, possession, ballXZ);
        int? effectiveCoverPresserId = humanPressing ? humanPlayerId : responderId;
        int? opponentCarrierId = !inPossession &&
                                 possession.State == BallControlState.Controlled &&
                                 possession.PossessionTeam != team
            ? possession.ControllingPlayerId
            : null;

        DefensiveLineBand previousBand = _lineBands.TryGetValue(team, out DefensiveLineBand existingBand)
            ? existingBand
            : DefensiveLineBand.None;
        DefensiveLineBand rawBand = inPossession
            ? DefensiveLineBand.None
            : DefensiveLineModel.Evaluate(team, players, ball, possession, opponents, profile, attackDirX, _pitch,
                turnover.LineShiftMeters, lineCallShiftMeters, effectiveCoverPresserId);
        float maxBandStepMeters = DefensiveLineModel.MaxSmoothStepSpeedMetersPerSecond * (_recomputeIntervalTicks / 60f);
        DefensiveLineBand band = inPossession
            ? DefensiveLineBand.None
            : DefensiveLineModel.SmoothBand(rawBand, previousBand, ballXZ.X * attackDirX, _pitch.HalfLength, turnover.Response, maxBandStepMeters);
        _lineBands[team] = band;

        FootballerState? coverPresser = inPossession ? null : Find(players, effectiveCoverPresserId ?? -1);
        Vector2 coverPressRef = coverPresser is null
            ? ballXZ
            : new Vector2(coverPresser.Position.X, coverPresser.Position.Z);
        Vector2 liveCoverAnchor = ClampToPitch(
            coverPressRef + SimMath.SafeNormalize(ownGoalXZ - coverPressRef, new Vector2(-attackDirX, 0f)) * 7f);

        FootballerState? carrier = null;
        if (possession.IsControlledBy(team) && possession.ControllingPlayerId is int carrierId)
            carrier = Find(players, carrierId);
        else if (possession.State == BallControlState.InFlightPass &&
                 possession.PossessionTeam == team &&
                 possession.IntendedReceiverId is int receiverId)
            carrier = Find(players, receiverId);

        Vector2 referenceXZ = carrier is null
            ? ballXZ
            : new Vector2(carrier.Position.X, carrier.Position.Z);
        _assigningReferenceProjX = referenceXZ.X * attackDirX;
        float referenceProj = _assigningReferenceProjX;
        bool boxRunPossible = inPossession &&
                              referenceProj >= (MathF.Abs(referenceXZ.Y) >= 16f ? BoxRunWideReferenceProjX : BoxRunReferenceProjX);
        _assigningBoxRunPossible = boxRunPossible;
        float boxArrivalReleaseMaxAnchorProj = (_pitch.HalfLength - 11f) - 12f;

        // Drop assignments for players who left the pitch.
        List<int>? stale = null;
        foreach (int id in _assignments.Keys)
        {
            FootballerState? player = Find(players, id);
            if (player is null || !player.IsActiveOnPitch)
                (stale ??= new List<int>()).Add(id);
        }
        if (stale is not null)
        {
            foreach (int id in stale)
            {
                _assignments.Remove(id);
                _assignedAtTick.Remove(id);
            }
        }

        // A9.3 part 2: reused working containers instead of three allocations per team per recompute.
        Dictionary<TacticalJob, int> counts = _jobCounts;
        HashSet<int> taken = _takenPlayerIds;
        List<FootballerState> available = _availablePlayers;
        counts.Clear();
        taken.Clear();
        available.Clear();

        // Keep incumbents on their job for a bounded period, unless the phase no longer fits.
        foreach (FootballerState player in players)
        {
            if (player.Team != team || !player.IsActiveOnPitch) continue;

            if (player.Role == TacticalRole.Goalkeeper)
            {
                Assign(player, TacticalJob.Shape, AnchorOf(player), null, "Goalkeeper", tick);
                taken.Add(player.Id);
                continue;
            }

            // The player on the ball (or the pass's intended receiver) is not an off-ball job.
            if (carrier is not null && player.Id == carrier.Id)
            {
                Assign(player, inPossession ? TacticalJob.BallResponder : TacticalJob.Shape,
                    AnchorOf(player), null, "On the ball", tick);
                taken.Add(player.Id);
                continue;
            }

            Vector2 liveDefensiveCoverAnchor = DefensiveCoverNominalAnchor(referenceXZ, attackDirX);
            if (inPossession)
            {
                foreach (KeyValuePair<int, TeamJobAssignment> kv in _assignments)
                {
                    if (kv.Value.Job == TacticalJob.DefensiveCover &&
                        Find(players, kv.Key) is { Team: var coverTeam, IsActiveOnPitch: true } &&
                        coverTeam == team)
                    {
                        liveDefensiveCoverAnchor = new Vector2(kv.Value.Anchor.X, kv.Value.Anchor.Z);
                        break;
                    }
                }
            }

            if (_assignments.TryGetValue(player.Id, out TeamJobAssignment existing) &&
                existing.Job != TacticalJob.Shape &&
                IsResponderJob(existing.Job) == false &&
                (tick - _assignedAtTick.GetValueOrDefault(player.Id, int.MinValue) < MinimumHoldTicks ||
                 (existing.Job == TacticalJob.CoverDefender && player.Id == trapCoverId)) &&
                JobMatchesPhase(existing.Job, inPossession) &&
                counts.GetValueOrDefault(existing.Job) < JobCapacity(existing.Job) &&
                Vector2.Distance(
                    new Vector2(player.Position.X, player.Position.Z),
                    new Vector2(existing.Anchor.X, existing.Anchor.Z)) <= MaxAssignmentTravel(existing.Job) + 6f &&
                !(inPossession &&
                  existing.Job == TacticalJob.NearOutlet &&
                  MathF.Min(
                      Vector2.Distance(DefensiveCoverNominalAnchor(referenceXZ, attackDirX), new Vector2(existing.Anchor.X, existing.Anchor.Z)),
                      Vector2.Distance(liveDefensiveCoverAnchor, new Vector2(existing.Anchor.X, existing.Anchor.Z))) < JobRegionScoring.MinRefinedSeparationMeters) &&
                !(boxRunPossible &&
                  existing.Job is TacticalJob.ThirdPlayerOption or TacticalJob.FarSideWidth &&
                  counts.GetValueOrDefault(TacticalJob.DepthRun) < JobCapacity(TacticalJob.DepthRun) &&
                  existing.Anchor.X * attackDirX < boxArrivalReleaseMaxAnchorProj &&
                  (player.Role is TacticalRole.Striker or TacticalRole.CentralMidfielder ||
                   (player.Role == TacticalRole.Winger &&
                    (formation.TryGet(player.Id, out NominalSlot heldSlot)
                        ? (heldSlot.NormZ * attackDirX) * referenceXZ.Y <= 0f
                        : player.Position.Z * referenceXZ.Y <= 0f)))))
            {
                // Phase 4 (D7): refresh held Marker and CoverDefender anchors every pass without resetting
                // MinimumHoldTicks, and release a held Marker immediately if his threat is no longer valid
                // or (AI76) if a CB/FB marker's threat dropped out of his back-line zone.
                if (existing.Job == TacticalJob.Marker)
                {
                    if (existing.TargetPlayerId is int markedId &&
                        TryFindThreat(opponents, markedId, out TeamBelief.Opponent threat) &&
                        threat.Role != TacticalRole.Goalkeeper)
                    {
                        float threatGoalDistKeep = Vector2.Distance(threat.PositionXZ, ownGoalXZ);
                        bool threatInScope = threatGoalDistKeep < 72f &&
                                             (threatGoalDistKeep < 45f || Vector2.Distance(threat.PositionXZ, ballXZ) <= 24f) &&
                                             IsMarkerEligible(player.Role, threat.PositionXZ, ballXZ, band, attackDirX);
                        if (threatInScope)
                        {
                            bool keepMarker = true;
                            // Never hold a second man-marker on the controlled ball carrier while another
                            // defender is already pressing him (except tiny 2-opponent synthetic fixtures).
                            if (opponentCarrierId is int carrierOppId &&
                                markedId == carrierOppId &&
                                effectiveCoverPresserId is int activePresserId &&
                                activePresserId != player.Id &&
                                opponents.Opponents.Count >= 3)
                            {
                                keepMarker = false;
                            }
                            float markerSlotZ = formation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 markerWorldSlot)
                                ? markerWorldSlot.Z
                                : AnchorOf(player).Z;
                            if (keepMarker && !RoleDefensiveContract.CanHoldJob(
                                    player.Role, TacticalJob.Marker, threat.PositionXZ, markerSlotZ, band, attackDirX, _pitch.HalfLength))
                            {
                                keepMarker = false;
                            }
                            else if (keepMarker &&
                                     player.Role == TacticalRole.Winger &&
                                     threatGoalDistKeep > DefensiveLineModel.OffsideLineOwnBoxEmergencyMeters &&
                                     MathF.Abs(threat.PositionXZ.Y - markerSlotZ) > 18.0f)
                            {
                                keepMarker = false;
                            }
                            else if (keepMarker &&
                                     player.Role is not (TacticalRole.CenterBack or TacticalRole.FullBack) &&
                                     threatGoalDistKeep > DefensiveLineModel.OffsideLineOwnBoxEmergencyMeters &&
                                     Vector2.Distance(new Vector2(player.Position.X, player.Position.Z), threat.PositionXZ) >
                                     RoleDefensiveContract.MaxMarkerHoldSeparation(player.Role))
                            {
                                keepMarker = false;
                            }
                            else if (keepMarker && player.Role is TacticalRole.CenterBack or TacticalRole.FullBack)
                            {
                                float threatGoalDist = threatGoalDistKeep;
                                if (threatGoalDist > DefensiveLineModel.OffsideLineOwnBoxEmergencyMeters)
                                {
                                    float threatProj = threat.PositionXZ.X * attackDirX;
                                    float depthCeiling = band.IsValid
                                        ? band.ProjX + DefensiveLineModel.BackLineMarkerReleaseAheadMeters
                                        : (player.Role == TacticalRole.CenterBack ? -12.5f : -8.5f);
                                    // Only release on depth overrun here; lateral crossings stay held until
                                    // AssignMarkers runs TryHandOverMarking first.
                                    if (threatProj > depthCeiling)
                                        keepMarker = false;
                                    // Release offside attacker standing deeper than both the back line and this
                                    // defender while the ball is still ahead of the line so a single defender
                                    // does not drop back to play him onside.
                                    else if (band.IsValid &&
                                             ballXZ.X * attackDirX > band.ProjX - 2.0f &&
                                             threatProj < band.ProjX - 4.0f &&
                                             threatProj < player.Position.X * attackDirX - 1.5f)
                                        keepMarker = false;
                                }
                            }

                            if (keepMarker)
                            {
                                Vector3 freshMarkerAnchor = MarkerAnchorFor(
                                    threat.PositionXZ, threat.VelocityXZ, ownGoalXZ, attackDirX, profile, player, band, ballXZ);
                                counts[existing.Job] = counts.GetValueOrDefault(existing.Job) + 1;
                                taken.Add(player.Id);
                                RefreshKeptAnchor(player.Id, existing, freshMarkerAnchor);
                                continue;
                            }
                        }
                    }

                    available.Add(player);
                    continue;
                }

                if (existing.Job == TacticalJob.CoverDefender)
                {
                    float coverSlotZ = formation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 coverWorldSlot)
                        ? coverWorldSlot.Z
                        : AnchorOf(player).Z;
                    if (!RoleDefensiveContract.CanHoldJob(
                            player.Role, TacticalJob.CoverDefender, liveCoverAnchor, coverSlotZ, band, attackDirX, _pitch.HalfLength))
                    {
                        available.Add(player);
                        continue;
                    }

                    counts[existing.Job] = counts.GetValueOrDefault(existing.Job) + 1;
                    taken.Add(player.Id);
                    RefreshKeptAnchor(player.Id, existing, new Vector3(liveCoverAnchor.X, 0f, liveCoverAnchor.Y));
                    continue;
                }

                counts[existing.Job] = counts.GetValueOrDefault(existing.Job) + 1;
                taken.Add(player.Id);

                // A6.3: a kept line duty still takes the band's depth. Keeping the old anchor would leave
                // one defender holding last pass's line while the rest moved, which is exactly the failure
                // the shared band exists to remove.
                if (existing.Job == TacticalJob.DefensiveLine && band.IsValid)
                {
                    float lineProj = DefensiveLineModel.ProjForPlayer(band, player, ballXZ);
                    float lineZ = DefensiveLineZ(player, AnchorOf(player).Z, ballXZ, attackDirX, formation);
                    Assign(player, existing.Job,
                        new Vector3(attackDirX * lineProj, 0f, lineZ),
                        existing.TargetPlayerId, existing.Reason, tick);
                    continue;
                }

                // A3.4: a kept assignment is still a region the later jobs have to work around.
                RecordRegion(player.Id, existing.Job, existing.Anchor);
                continue;
            }

            available.Add(player);
        }

        // The elected responder is authoritative: press (out of possession) or collect the pass.
        // AI77 (P0-3): when the locked human is actively pressing, do not assign an AI player as
        // TacticalJob.Presser — keep him in available so he can take CoverDefender, Marker, or Line.
        if (!humanPressing &&
            responderId is int responderIdValue &&
            Find(players, responderIdValue) is { } responder &&
            responder.Team == team && responder.IsActiveOnPitch &&
            responder.Role != TacticalRole.Goalkeeper)
        {
            TacticalJob responderJob = inPossession ? TacticalJob.BallResponder : TacticalJob.Presser;
            Vector2 responderTarget = inPossession ? referenceXZ : ballXZ;

            // The responder may be taking over a job the keep loop already counted (a marker elected
            // to press, or a presser re-elected). Re-assigning him must move the count from his old
            // duty to the new one, not add a second copy: the marker cap would otherwise think a
            // threat is still covered when the only man covering him has just stepped out to press.
            bool responderWasCounted = taken.Contains(responder.Id);
            TeamJobAssignment prior = default;
            bool responderMovedJob = responderWasCounted &&
                                     _assignments.TryGetValue(responder.Id, out prior) &&
                                     prior.Job != responderJob;
            if (responderMovedJob)
                counts[prior.Job] = Math.Max(0, counts.GetValueOrDefault(prior.Job) - 1);

            Assign(responder, responderJob, new Vector3(responderTarget.X, 0f, responderTarget.Y), null,
                inPossession ? "Collect the pass" : "Press the ball", tick);
            if (!responderWasCounted || responderMovedJob)
                counts[responderJob] = counts.GetValueOrDefault(responderJob) + 1;
            taken.Add(responder.Id);
            available.RemoveAll(p => p.Id == responder.Id);
        }

        // A3.3: if the press has pulled a line player out of his line, a teammate takes a temporary
        // responsibility for the slot he left and holds it until handback is safe. This runs before the
        // normal jobs so the responsibility can claim a player the incumbent pass kept on the line: the
        // line has to slide, and that is the point of the mechanism.
        MaintainCoverage(team, players, formation, ballXZ, attackDirX, tick, inPossession,
            effectiveCoverPresserId, counts, taken, available, trapScreenId, trapCoverId);

        float offsideLineProj = ComputeOffsideLineProj(opponents, ball, attackDirX);

        int teamOutfieldCount = 0;
        foreach (FootballerState p in players)
        {
            if (p.Team == team && p.IsActiveOnPitch && p.Role != TacticalRole.Goalkeeper)
                teamOutfieldCount++;
        }

        if (inPossession)
        {
            // A3.6: how exposed the side would be if the ball were lost here. One evaluation per pass;
            // the forward duties below are gated on it rather than on a fixed count behind the ball.
            // A9.2's rest-defence ablation substitutes the neutral fully-secure picture: nothing behind the
            // ball is a liability, so the forward-duty gate below never withholds a duty on this account.
            RestDefence security = _restDefenceEnabled
                ? TransitionSecurityModel.Evaluate(players, team, ball, opponents, attackDirX, _pitch)
                : TransitionSecurityModel.FullySecure;
            _security[team] = security;
            int forwardAllowance = security.ForwardAllowance;
            int forwardCommitted = 0;

            AssignUniqueJob(available, counts, taken, TacticalJob.DefensiveCover, opponents, referenceXZ, attackDirX, offsideLineProj, tick,
                player =>
                {
                    Vector2 target = DefensiveCoverNominalAnchor(referenceXZ, attackDirX);
                    if (player.Role == TacticalRole.CenterBack && teamOutfieldCount >= 5)
                    {
                        float maxProj = MathF.Min(target.X * attackDirX, -2.0f);
                        target = ClampToPitch(new Vector2(attackDirX * maxProj, Math.Clamp(target.Y, -14.0f, 14.0f)));
                    }
                    return target;
                });

            // A depth run (a box run) only makes sense when there is space behind the line to attack,
            // *and* the side can afford to send somebody: the transition picture decides that, not a
            // fixed count behind the ball (A3.6).
            //
            // A9.6c (rendered-review finding 3): the old gate was "space behind the line", which is false exactly
            // when the ball reaches the byline — the ball IS the deepest point — so the one duty that may run a
            // box arrival was withdrawn at the moment a delivery target was needed. A final-third ball now also
            // asks for the box run; the rest-defence allowance still decides whether the side can afford it.
            bool depthRunPossible = forwardCommitted < forwardAllowance &&
                                    (boxRunPossible ||
                                     (offsideLineProj - referenceProj > 4f && offsideLineProj > 10f));

            // AIB-3: one depth duty used to be the whole answer, so an attack had a single box presence and the
            // carrier had at most one announced arrival to deliver to. A final-third ball may now send two
            // runners — the pair attacks opposite posts (the second runner's lane is forced by the caller once
            // the first one's is known) — while the rest-defence allowance still pays for each of them.
            bool TryDepthRun(float postLaneZ, out Vector2 assignedAnchor) =>
                AssignUniqueJob(available, counts, taken, TacticalJob.DepthRun, opponents,
                    referenceXZ, attackDirX, offsideLineProj, tick, player =>
                    {
                        if (player.Role is not (TacticalRole.Striker or TacticalRole.Winger or TacticalRole.CentralMidfielder))
                            return null;

                        if (boxRunPossible)
                        {
                            // A9.6c: a box arrival, not a generic depth run — 11 m from the goal line (the
                            // penalty-spot area), in the player's own lane but pulled to the far half-space from
                            // the ball so a wide carrier has somebody to cross to.
                            //
                            // AUD-02: the nominal 11 m from the goal line is 41.5 m on a 105 m pitch, and the
                            // attack-target guard in AssignUniqueJob rejects a target more than 2 m beyond the
                            // believed line. A defensive line normally holds below 39.5 m once the ball is in the
                            // final third, so the box arrival was hard-rejected for every candidate and no
                            // DepthRun was assigned at all. Clamp the projection to the onside budget, and never
                            // deepen it behind the ball that is being delivered.
                            float boxLaneZ = player.TacticalAnchor == Vector3.Zero
                                ? player.Position.Z
                                : player.TacticalAnchor.Z;
                            float farSideSign = referenceXZ.Y >= 0f ? -1f : 1f;
                            float boxZ = float.IsNaN(postLaneZ)
                                ? MathF.Abs(boxLaneZ) > 4f ? boxLaneZ : farSideSign * 7f
                                : postLaneZ;
                            boxZ = Math.Clamp(boxZ, -_pitch.HalfWidth + 6f, _pitch.HalfWidth - 6f);
                            float boxProj = MathF.Max(referenceProj,
                                MathF.Min(_pitch.HalfLength - 11f, offsideLineProj - 1.5f));
                            return new Vector2(attackDirX * boxProj, boxZ);
                        }

                        float runProj = MathF.Max(2f, MathF.Min(offsideLineProj - 1.5f,
                            MathF.Max(referenceProj + 8f, offsideLineProj - 6f)));

                        // Run in the player's own lane (their formation anchor), not wherever they
                        // happen to have drifted: a winger must stay wide while running in behind.
                        float laneZ = player.TacticalAnchor == Vector3.Zero
                            ? player.Position.Z
                            : player.TacticalAnchor.Z;
                        float z = Math.Clamp(laneZ, -_pitch.HalfWidth + 6f, _pitch.HalfWidth - 6f);
                        return new Vector2(attackDirX * runProj, z);
                    }, baseScore: 0.05f, out assignedAnchor);

            // AUD-02 (recommendation): with the ball in the final third the box arrival is offered before
            // the support duties. An outlet or far-side width job is held for MinimumHoldTicks once
            // assigned, so handing those out first is what kept a forward locked away from the box.
            if (depthRunPossible && boxRunPossible && TryDepthRun(float.NaN, out Vector2 firstBoxAnchor))
            {
                forwardCommitted++;

                // AIB-3: the second runner is the near/far-post split, and the rest-defence allowance is
                // what buys him: with the side secure two runners go, with only marginal cover one does.
                if (forwardCommitted < forwardAllowance &&
                    TryDepthRun(OppositeBoxPostLaneMeters(firstBoxAnchor.Y), out _))
                {
                    forwardCommitted++;
                }
            }

            AssignUniqueJob(available, counts, taken, TacticalJob.NearOutlet, opponents, referenceXZ, attackDirX, offsideLineProj, tick,
                player =>
                {
                    float side = player.Position.Z - referenceXZ.Y;
                    side = MathF.Abs(side) > 2f ? MathF.Sign(side) : -MathF.Sign(referenceXZ.Y >= 0f ? 1f : -1f);
                    Vector2 target = ClampToPitch(referenceXZ + new Vector2(-attackDirX * 5f, side * 7f));
                    if (player.Role == TacticalRole.CenterBack && target.X * attackDirX > -5.0f)
                        return null;
                    if (player.Role is TacticalRole.FullBack or TacticalRole.Winger &&
                        formation.TryGet(player.Id, out NominalSlot slot) &&
                        (slot.NormZ * attackDirX) * target.Y < 0f &&
                        MathF.Abs(target.Y) >= 6.0f)
                    {
                        return null;
                    }
                    return target;
                });

            AssignUniqueJob(available, counts, taken, TacticalJob.ThirdPlayerOption, opponents, referenceXZ, attackDirX, offsideLineProj, tick,
                player =>
                {
                    if (player.Role == TacticalRole.CenterBack) return null;
                    float side = referenceXZ.Y >= 0f ? -1f : 1f;
                    Vector2 target = ClampToPitch(Onside(referenceXZ + new Vector2(attackDirX * 12f, side * 9f), offsideLineProj - 1.5f, attackDirX));
                    if (player.Role is TacticalRole.FullBack or TacticalRole.Winger &&
                        formation.TryGet(player.Id, out NominalSlot slot) &&
                        (slot.NormZ * attackDirX) * target.Y < 0f &&
                        MathF.Abs(target.Y) >= 5.0f)
                    {
                        return null;
                    }
                    return target;
                });

            AssignUniqueJob(available, counts, taken, TacticalJob.FarSideWidth, opponents, referenceXZ, attackDirX, offsideLineProj, tick,
                player =>
                {
                    if (player.Role is not (TacticalRole.FullBack or TacticalRole.Winger))
                        return null;
                    float side = referenceXZ.Y >= 0f ? -1f : 1f;
                    if (formation.TryGet(player.Id, out NominalSlot slot) &&
                        (slot.NormZ * attackDirX) * side <= 0f)
                    {
                        return null;
                    }
                    Vector2 target = new(referenceXZ.X + attackDirX * 6f, side * wideZ);
                    return ClampToPitch(Onside(target, offsideLineProj - 1.5f, attackDirX));
                });

            // Behind the line, a depth run is the answer only when the box arrival above did not apply:
            // the final third's first refusal is a box arrival (AUD-02).
            if (depthRunPossible && !boxRunPossible && TryDepthRun(float.NaN, out _))
                forwardCommitted++;

            if (forwardCommitted < forwardAllowance &&
                AssignUniqueJob(available, counts, taken, TacticalJob.Overlap, opponents, referenceXZ, attackDirX, offsideLineProj, tick,
                player =>
                {
                    if (MathF.Abs(referenceXZ.Y) < 8f) return null;
                    if (player.Role is not (TacticalRole.FullBack or TacticalRole.Winger))
                        return null;
                    if (formation.TryGet(player.Id, out NominalSlot slot) &&
                        (slot.NormZ * attackDirX) * referenceXZ.Y <= 0f)
                    {
                        return null;
                    }
                    if (player.Position.X * attackDirX > referenceProj - 1f) return null;
                    Vector2 target = new(
                        referenceXZ.X + attackDirX * 7f,
                        MathF.Sign(referenceXZ.Y) * wideZ);
                    return ClampToPitch(Onside(target, offsideLineProj - 1.5f, attackDirX));
                }))
            {
                forwardCommitted++;
            }
        }
        else
        {
            bool hasNonCbCoverCandidate = false;
            for (int i = 0; i < available.Count; i++)
            {
                if (available[i].Role is not (TacticalRole.CenterBack or TacticalRole.Goalkeeper) &&
                    Vector2.Distance(new Vector2(available[i].Position.X, available[i].Position.Z), liveCoverAnchor) <= MaxAssignmentTravel(TacticalJob.CoverDefender))
                {
                    hasNonCbCoverCandidate = true;
                    break;
                }
            }

            AssignUniqueJob(available, counts, taken, TacticalJob.CoverDefender, opponents, referenceXZ, attackDirX, offsideLineProj, tick,
                player =>
                {
                    if (player.Id == trapScreenId) return null;
                    float slotZ = formation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 coverWorldSlot)
                        ? coverWorldSlot.Z
                        : AnchorOf(player).Z;

                    if (player.Role == TacticalRole.CenterBack &&
                        !_localCoverEnabled && !hasNonCbCoverCandidate && band.IsValid)
                    {
                        // Explicit local-cover ablation escape hatch when no non-CB cover candidate exists.
                        return liveCoverAnchor;
                    }

                    if (!RoleDefensiveContract.CanHoldJob(
                            player.Role, TacticalJob.CoverDefender, liveCoverAnchor, slotZ, band, attackDirX, _pitch.HalfLength))
                    {
                        return null;
                    }

                    return liveCoverAnchor;
                }, baseScore: 0.05f);

            // A6.3: how many opponents this profile marks man-for-man is a style decision, not a constant.
            AssignMarkers(team, players, available, counts, taken, opponents, ballXZ, ownGoalXZ, attackDirX, tick,
                formation, profile, band, trapScreenId, opponentCarrierId, hasActivePresser: effectiveCoverPresserId.HasValue);

            // A6.3: the remaining defenders hold one shared depth band — the whole line steps together,
            // each man in his own lane, with the ball-side and far-side exceptions the band allows.
            // A9.3 part 2: the copy is taken before the loop, exactly where ToArray took it, because the
            // loop removes from the live list; a reused snapshot replaces the array allocation only.
            _availablePlayersSnapshot.Clear();
            _availablePlayersSnapshot.AddRange(available);
            for (int index = 0; index < _availablePlayersSnapshot.Count; index++)
            {
                FootballerState player = _availablePlayersSnapshot[index];
                if (player.Role is not (TacticalRole.CenterBack or TacticalRole.FullBack)) continue;

                Vector3 anchor = AnchorOf(player);
                if (band.IsValid)
                {
                    float lineProj = DefensiveLineModel.ProjForPlayer(band, player, ballXZ);
                    float lineZ = DefensiveLineZ(player, anchor.Z, ballXZ, attackDirX, formation);
                    anchor = new Vector3(attackDirX * lineProj, 0f, lineZ);
                }

                Assign(player, TacticalJob.DefensiveLine, anchor, null, "Hold the defensive line", tick);
                taken.Add(player.Id);
                available.Remove(player);
                counts[TacticalJob.DefensiveLine] = counts.GetValueOrDefault(TacticalJob.DefensiveLine) + 1;
            }

            EnforceCenterBackLineSeparation(players, team, formation, attackDirX);
        }

        (int advancedFbId, float vacatedFlankSign) = inPossession
            ? FindAdvancedFullBackFlank(players, team, possession, attackDirX)
            : (0, 0f);
        float? restCoverCbProj = null;
        if (inPossession && teamOutfieldCount >= 5)
        {
            for (int i = 0; i < players.Count; i++)
            {
                FootballerState mate = players[i];
                if (mate.Team == team && mate.IsActiveOnPitch && mate.Role == TacticalRole.CenterBack &&
                    _assignments.TryGetValue(mate.Id, out TeamJobAssignment duty) &&
                    duty.Job == TacticalJob.DefensiveCover)
                {
                    restCoverCbProj = duty.Anchor.X * attackDirX;
                    break;
                }
            }
        }
        foreach (FootballerState player in available)
        {
            Vector3 shapeAnchor = AnchorOf(player);
            if (restCoverCbProj.HasValue && player.Role == TacticalRole.CenterBack)
            {
                float desiredProj = MathF.Max(shapeAnchor.X * attackDirX, MathF.Min(restCoverCbProj.Value - 2.0f, -2.0f));
                shapeAnchor.X = Math.Clamp(attackDirX * desiredProj, -_pitch.HalfLength + 4.0f, _pitch.HalfLength - 4.0f);
            }
            if (vacatedFlankSign != 0f &&
                player.Id != advancedFbId &&
                player.Role is TacticalRole.CenterBack or TacticalRole.FullBack)
            {
                shapeAnchor = ApplyRestDefenceShift(player, shapeAnchor, vacatedFlankSign);
            }

            Assign(player, TacticalJob.Shape, shapeAnchor, null, "Team shape", tick);
        }

        // A3.3: slow structural reassignment. Disabled for standard 11v11 matches so temporary
        // displacement never permanently mutates positional roles across a 90-minute match.
        if (formation.Count < 9)
        {
            foreach (FootballerState player in players)
            {
                if (player.Team != team || !player.IsActiveOnPitch) continue;
                if (!_assignments.TryGetValue(player.Id, out TeamJobAssignment duty)) continue;

                bool onOwnDuty = !duty.IsTemporary &&
                                 duty.Job is TacticalJob.Shape or TacticalJob.DefensiveLine;
                formation.ReviewMismatch(player, attackDirX, tick, onOwnDuty);
            }
        }
    }
}
