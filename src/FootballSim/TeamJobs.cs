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
    DefensiveLine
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
public sealed class TeamJobCoordinator : IAiStateResettable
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
    public const float BoxRunReferenceProjX = 30f;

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

        DefensiveLineBand band = inPossession
            ? DefensiveLineBand.None
            : DefensiveLineModel.Evaluate(team, players, ball, possession, opponents, profile, attackDirX, _pitch,
                turnover.LineShiftMeters, lineCallShiftMeters, effectiveCoverPresserId);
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
                      Vector2.Distance(liveDefensiveCoverAnchor, new Vector2(existing.Anchor.X, existing.Anchor.Z))) < JobRegionScoring.MinRefinedSeparationMeters))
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
                            if (player.Role is TacticalRole.CenterBack or TacticalRole.FullBack)
                            {
                                float threatGoalDist = threatGoalDistKeep;
                                if (threatGoalDist > 18.0f)
                                {
                                    float threatProj = threat.PositionXZ.X * attackDirX;
                                    float depthCeiling = band.IsValid
                                        ? band.ProjX + DefensiveLineModel.BackLineMarkerReleaseAheadMeters
                                        : (player.Role == TacticalRole.CenterBack ? -12.5f : -8.5f);
                                    // Only release on depth overrun here; lateral crossings stay held until
                                    // AssignMarkers runs TryHandOverMarking first.
                                    if (threatProj > depthCeiling)
                                        keepMarker = false;
                                }
                            }

                            if (keepMarker)
                            {
                                Vector3 freshMarkerAnchor = MarkerAnchorFor(threat.PositionXZ, ownGoalXZ, attackDirX, profile);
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
                    if (player.Role is TacticalRole.CenterBack or TacticalRole.FullBack)
                    {
                        float coverProj = liveCoverAnchor.X * attackDirX;
                        bool outOfDepth = band.IsValid
                            ? coverProj > band.ProjX + (player.Role == TacticalRole.CenterBack ? 3.0f : 4.5f)
                            : coverProj > -14.0f;
                        float slotZ = formation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 coverWorldSlot)
                            ? coverWorldSlot.Z
                            : AnchorOf(player).Z;
                        bool fbOutOfFlank = player.Role == TacticalRole.FullBack &&
                                            (MathF.Abs(liveCoverAnchor.Y - slotZ) > 13.0f ||
                                             (slotZ * liveCoverAnchor.Y < 0f && MathF.Abs(liveCoverAnchor.Y) >= 5.0f));
                        if (outOfDepth || fbOutOfFlank)
                        {
                            available.Add(player);
                            continue;
                        }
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
        float referenceProj = referenceXZ.X * attackDirX;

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
            bool boxRunPossible = referenceProj >= BoxRunReferenceProjX;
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
                        slot.NormZ * target.Y < 0f &&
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
                        slot.NormZ * target.Y < 0f &&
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
                        slot.NormZ * side <= 0f)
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
                        slot.NormZ * referenceXZ.Y <= 0f)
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
                    if (player.Role == TacticalRole.CenterBack)
                    {
                        // A CB only takes CoverDefender when the cover point sits AT the back line (own-third/box
                        // defense), never to step 10-18 m forward behind a midfield presser (unless local cover
                        // is ablated and no non-CB cover candidate is in range).
                        if (band.IsValid && liveCoverAnchor.X * attackDirX > band.ProjX + 3.0f &&
                            (_localCoverEnabled || hasNonCbCoverCandidate))
                            return null;
                        if (!band.IsValid && liveCoverAnchor.X * attackDirX > -16.0f)
                            return null;
                    }
                    else if (player.Role == TacticalRole.FullBack)
                    {
                        if (band.IsValid && liveCoverAnchor.X * attackDirX > band.ProjX + 4.5f)
                            return null;
                        if (!band.IsValid && liveCoverAnchor.X * attackDirX > -12.0f)
                            return null;
                        float slotZ = formation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 coverWorldSlot)
                            ? coverWorldSlot.Z
                            : AnchorOf(player).Z;
                        if (MathF.Abs(liveCoverAnchor.Y - slotZ) > 12.0f ||
                            (slotZ * liveCoverAnchor.Y < 0f && MathF.Abs(liveCoverAnchor.Y) >= 5.0f))
                            return null;
                    }

                    return liveCoverAnchor;
                }, baseScore: 0.05f);

            // A6.3: how many opponents this profile marks man-for-man is a style decision, not a constant.
            AssignMarkers(team, players, available, counts, taken, opponents, ballXZ, ownGoalXZ, attackDirX, tick, formation, profile, band, trapScreenId);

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

    /// <summary>
    /// A6.4: decides this team's answer to its own turnover and holds it for the model's commitment window.
    ///
    /// The answer is a commitment, not a per-pass vote: <see cref="TurnoverResponseModel.Hold"/> keeps it
    /// until it expires or the episode changes (a different carrier, the counter-press window closing, the
    /// transition ending). The *inputs* published with it are always the fresh ones, so a trace can say what
    /// the picture is now and why the answer was or was not changed.
    /// </summary>
    private TurnoverSituation UpdateTurnover(
        TeamId team,
        IReadOnlyList<FootballerState> players,
        BallState ball,
        BallPossessionSnapshot possession,
        TeamBelief opponents,
        TeamTacticalProfile profile,
        float attackDirX,
        int tick,
        TeamContext? context)
    {
        if (!_turnovers.TryGetValue(team, out TurnoverCommitment? commitment))
        {
            commitment = new TurnoverCommitment { ChosenAtTick = tick };
            _turnovers[team] = commitment;
        }

        // A caller with no team context behind it (a standalone allocator, a probe) has no transition clock
        // and no transition mode: the model must not invent one from a default context.
        if (context is not TeamContext teamContext)
        {
            commitment.Situation = TurnoverSituation.None;
            commitment.CarrierId = 0;
            commitment.ChosenAtTick = tick;
            return commitment.Situation;
        }

        TurnoverSituation fresh = TurnoverResponseModel.Evaluate(
            team, players, ball, possession, opponents, profile, attackDirX, _pitch,
            teamContext.TransitionSeconds,
            teamContext.Transition == TransitionMode.CounterPress,
            _restDefenceEnabled);

        bool carrierChanged = fresh.HasCarrier && commitment.CarrierId != 0 &&
                              fresh.CarrierId != commitment.CarrierId;

        TurnoverSituation next = TurnoverResponseModel.Hold(
            commitment.Situation, fresh, tick - commitment.ChosenAtTick, carrierChanged);

        if (next.Response != commitment.Situation.Response)
        {
            commitment.ChosenAtTick = tick;
            if (next.Responds) commitment.Count(next.Response);
        }

        commitment.CarrierId = fresh.HasCarrier ? fresh.CarrierId : 0;
        commitment.Situation = next;
        return next;
    }

    /// <summary>
    /// A3.5: creates, maintains, hands back or expires the team's coverage request.
    ///
    /// A line player pulled more than <see cref="VacateDistanceMeters"/> out of the shape he was given,
    /// by the press job, leaves a gap behind him: the slot he owns, provided that slot is goal-side of
    /// the ball and inside play range. Nearby line players bid for it, the deterministic winner accepts,
    /// and the request stays live until it ends with a stated reason — the source is back in his line
    /// (handback), the press ended, the ball left the area, the hold expired, the owner left the pitch,
    /// or the passage turned over. One request per team is the cascade bound.
    /// </summary>
    private void MaintainCoverage(
        TeamId team,
        IReadOnlyList<FootballerState> players,
        TeamFormation formation,
        Vector2 ballXZ,
        float attackDirX,
        int tick,
        bool inPossession,
        int? responderId,
        Dictionary<TacticalJob, int> counts,
        HashSet<int> taken,
        List<FootballerState> available,
        int? trapScreenId = null,
        int? trapCoverId = null)
    {
        CoverageRequest request = _coverage[team];

        // A9.2: with local cover ablated the mechanism is removed, not retuned — no region is offered, no
        // bid is collected and no teammate inherits the source's job, so a committing defender keeps his own
        // job. A request still open from before the switch (a fixture world; the flag is fixed at
        // construction for a match) is closed with the stated reason instead of being paid out, and
        // CloseCoverage strips the owner's ProtectGap duty.
        if (!_localCoverEnabled)
        {
            CloseCoverage(team, CoverageRequestState.PassageEnded, tick, "local cover ablated (A9.2)");
            return;
        }

        if (inPossession)
        {
            // We have the ball again: nothing about the old passage's gap is a duty any more.
            CloseCoverage(team, CoverageRequestState.PassageEnded, tick, "we have the ball again");
            return;
        }

        if (request.IsLive)
        {
            FootballerState? source = Find(players, request.SourcePlayerId);
            FootballerState? owner = Find(players, request.OwnerPlayerId);

            if (source is not { IsActiveOnPitch: true })
            {
                CloseCoverage(team, CoverageRequestState.PassageEnded, tick,
                    $"source #{request.SourcePlayerId} left the pitch");
            }
            else if (owner is not { IsActiveOnPitch: true })
            {
                CloseCoverage(team, CoverageRequestState.OwnerRemoved, tick,
                    $"owner #{request.OwnerPlayerId} left the pitch");
            }
            else if (responderId == owner.Id)
            {
                // M3: the responder block above is authoritative — the elected man presses the ball, and
                // the same precedence already holds in possession, where CloseCoverage only strips a duty
                // that is still ProtectGap. Re-assigning him here would overwrite the freshly written
                // Presser duty with ProtectGap, leave counts[Presser] incremented and leave the side with
                // nobody pressing while every observation still names him as the responder.
                CloseCoverage(team, CoverageRequestState.PassageEnded, tick,
                    $"#{owner.Id} has been elected to the ball");
            }
            else if (!PressesStill(source.Id))
            {
                CloseCoverage(team, CoverageRequestState.PassageEnded, tick, "the press ended");
            }
            else if (tick - request.CreatedTick > MaxCoverageHoldTicks)
            {
                CloseCoverage(team, CoverageRequestState.Expired, tick, "the hold expired");
            }
            else if (PlanarDistance(new Vector2(source.Position.X, source.Position.Z), AnchorXZ(source)) <=
                     HandbackDistanceMeters)
            {
                CloseCoverage(team, CoverageRequestState.HandedBack, tick, $"#{source.Id} is back in his line");
            }
            else if (Vector2.Distance(ballXZ, new Vector2(request.Region.X, request.Region.Z)) >
                     MaxVacancyDistanceMeters)
            {
                CloseCoverage(team, CoverageRequestState.PassageEnded, tick, "the ball left the area");
            }
            else
            {
                // Sticky: the same owner keeps the same region while it is still vacated. The gap is the
                // slot he owns, and a slot does not move, so nothing jitters while he is away.
                Assign(owner, TacticalJob.ProtectGap, ProtectGapAnchorFor(owner, request.Region), null,
                    request.Reason, tick, sourcePlayerId: request.SourcePlayerId, temporary: true);
                taken.Add(owner.Id);
                available.RemoveAll(p => p.Id == owner.Id);
                return;
            }
        }

        Vacancy? vacancy = FindVacancy(team, players, formation, ballXZ, attackDirX);
        if (vacancy is not Vacancy gap) return;

        // Nearby bids, then the deterministic winner (best score, ties by lower player id).
        request.Open(gap.SourcePlayerId, gap.Region, tick, $"Protect #{gap.SourcePlayerId}'s vacated gap");
        CoverageRequestsOpened++;
        CollectBids(team, players, formation, gap, attackDirX, responderId, request, trapScreenId, trapCoverId);

        int winner = request.SelectWinner();
        FootballerState? protector = winner > 0 ? Find(players, winner) : null;
        if (protector is null || !protector.IsActiveOnPitch)
        {
            CloseCoverage(team, CoverageRequestState.NoBid, tick, "no eligible teammate could take the region");
            return;
        }

        request.Accept(winner, tick, request.Reason);

        // AUD-07: a bidder already held on DefensiveLine or Shape was counted in this pass's keep loop,
        // and the temporary responsibility overwrites that duty. Move the count with the duty; a stale
        // assignment from an earlier pass was never counted this pass and must not be decremented, so the
        // decrement is conditional on the player being in `taken`. Only the two duties the bid list
        // admits on purpose are moved: a contextual duty is not the mechanism's to rearrange.
        if (taken.Contains(protector.Id) &&
            _assignments.TryGetValue(protector.Id, out TeamJobAssignment prior) &&
            prior.Job is TacticalJob.DefensiveLine or TacticalJob.Shape)
        {
            counts[prior.Job] = Math.Max(0, counts.GetValueOrDefault(prior.Job) - 1);
        }

        Assign(protector, TacticalJob.ProtectGap, ProtectGapAnchorFor(protector, gap.Region), null,
            request.Reason, tick, sourcePlayerId: gap.SourcePlayerId, temporary: true);
        taken.Add(protector.Id);
        available.RemoveAll(p => p.Id == protector.Id);
    }

    private static Vector3 ProtectGapAnchorFor(FootballerState protector, Vector3 region)
    {
        if (protector.Role == TacticalRole.CenterBack)
            region.Z = Math.Clamp(region.Z, -12.0f, 12.0f);
        return region;
    }

    /// <summary>Closes the team's request if it is open or live, counting only real closures.</summary>
    private void CloseCoverage(TeamId team, CoverageRequestState state, int tick, string reason)
    {
        CoverageRequest request = _coverage[team];
        if (!request.Close(state, tick, reason)) return;

        CoverageRequestsClosed++;

        // The owner's ProtectGap duty ends with the request. Leaving it in `_assignments` would bar him
        // from bidding for the next request in the same pass (a stale contextual duty, not a real one).
        if (_assignments.TryGetValue(request.OwnerPlayerId, out TeamJobAssignment duty) &&
            duty.Job == TacticalJob.ProtectGap)
        {
            _assignments.Remove(request.OwnerPlayerId);
            _assignedAtTick.Remove(request.OwnerPlayerId);
        }
    }

    private bool PressesStill(int playerId) =>
        _assignments.TryGetValue(playerId, out TeamJobAssignment assignment) &&
        assignment.Job == TacticalJob.Presser;

    /// <summary>
    /// The most consequential vacated gap: the nearest one to the ball, ties by player id.
    ///
    /// The two references are deliberately different. *Is he out of the line* is measured against the
    /// shape anchor he was given, because that anchor already carries the line height and the ball
    /// terms the side is playing with — a high line is not a vacancy. *What must be protected* is the
    /// slot he owns, because that is the region of the formation that is now empty and it does not move
    /// while the ball does.
    ///
    /// AIB-09: the protected region's <b>depth</b> is not the static slot's, though — see
    /// <see cref="ClampVacancyDepth"/>. The slot is a formation coordinate, so with the ball deep in this
    /// team's half a kickoff-relative slot can sit well forward of the line the side is actually
    /// defending, and the teammate sent to protect it would then stand in front of the attacker instead of
    /// goal-side of him. Selection, ordering and tie-breaks are unchanged: the clamp applies only to the
    /// region of the gap that was already chosen.
    /// </summary>
    private Vacancy? FindVacancy(
        TeamId team,
        IReadOnlyList<FootballerState> players,
        TeamFormation formation,
        Vector2 ballXZ,
        float attackDirX)
    {
        Vacancy? best = null;
        float bestSlotToBall = float.MaxValue;

        foreach (FootballerState player in players)
        {
            if (player.Team != team || !player.IsActiveOnPitch) continue;
            if (player.Role is not (TacticalRole.CenterBack or TacticalRole.FullBack or TacticalRole.DefensiveMidfielder))
                continue;
            if (!PressesStill(player.Id)) continue;
            if (!formation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 region)) continue;

            float slotToBall = Vector2.Distance(ballXZ, new Vector2(region.X, region.Z));
            if (slotToBall > MaxVacancyDistanceMeters) continue;

            // The slot must be goal-side of the ball, or there is no gap behind the press to cover.
            if (region.X * attackDirX >= ballXZ.X * attackDirX - SlotGoalSideMarginMeters) continue;

            Vector2 posXZ = new(player.Position.X, player.Position.Z);
            if (player.Role == TacticalRole.FullBack &&
                PlanarDistance(posXZ, new Vector2(region.X, region.Z)) < VacateDistanceMeters)
            {
                continue;
            }
            float displaced = PlanarDistance(posXZ, AnchorXZ(player));
            if (displaced < VacateDistanceMeters) continue;

            if (slotToBall >= bestSlotToBall) continue;
            bestSlotToBall = slotToBall;
            best = new Vacancy(player.Id, ClampVacancyDepth(team, region, attackDirX));
        }

        return best;
    }

    /// <summary>
    /// AIB-09: bounds a vacated slot's depth at the live defensive line's ceiling, in attack-relative
    /// projection.
    ///
    /// <see cref="TeamFormation.TryGetWorldAnchor"/> answers with the team's nominal slot — a kickoff-relative
    /// coordinate that does not know where the side is actually defending. That slot is also what the next
    /// teammate is sent to protect as a <see cref="TacticalJob.ProtectGap"/> duty, so protecting it
    /// unclamped sent the protector in front of the team's last line and therefore in front of the
    /// attacker he was supposed to be goal-side of: the audit's <c>COVER_GAP</c> running past
    /// <c>THIRD_OPTION</c>. <see cref="DefensiveLineBand.MaxProjX"/> already carries the ball cap, the
    /// credible-runner cap and the keeper cap, so clamping to it inherits all three and does not add a
    /// second depth model. Only the depth changes; the slot's lateral position is untouched, because its
    /// lane is not what was wrong with it.
    ///
    /// The band is written by <see cref="AssignTeam"/> earlier in the same pass, so this reads the live
    /// band rather than last pass's. With no valid band (a passage in which the team has no line at all,
    /// or a fixture that never evaluated one) the slot is returned exactly as before: an allocator must not
    /// invent a depth it was not given.
    /// </summary>
    private Vector3 ClampVacancyDepth(TeamId team, Vector3 region, float attackDirX)
    {
        DefensiveLineBand band = LineBandOf(team);
        if (!band.IsValid) return region;
        if (region.X * attackDirX <= band.ProjX) return region;

        region.X = attackDirX * band.ProjX;
        return region;
    }

    /// <summary>
    /// A3.5: collects the bids for a vacated region — every eligible line player who could slide across,
    /// with the score, the travel, the role fit and how near his own slot is. The request keeps them, so
    /// the accepted owner can be explained after the fact.
    /// </summary>
    private void CollectBids(
        TeamId team,
        IReadOnlyList<FootballerState> players,
        TeamFormation formation,
        Vacancy gap,
        float attackDirX,
        int? responderId,
        CoverageRequest request,
        int? trapScreenId = null,
        int? trapCoverId = null)
    {
        Vector2 regionXZ = new(gap.Region.X, gap.Region.Z);
        bool isWideVacancy = MathF.Abs(regionXZ.Y) > 12.0f;
        DefensiveLineBand band = LineBandOf(team);

        foreach (FootballerState player in players)
        {
            if (player.Team != team || !player.IsActiveOnPitch) continue;
            if (player.Id == gap.SourcePlayerId || player.Id == responderId) continue;
            if (player.Id == trapCoverId || player.Id == trapScreenId) continue;

            if (player.Role is not (TacticalRole.CenterBack or TacticalRole.FullBack or TacticalRole.DefensiveMidfielder))
                continue;

            // A player holding a contextual duty of his own does not bid: a marker is on his man, a
            // receiver is collecting, and the current owner of a coverage request is already covering.
            // A line or shape duty *is* what the mechanism is allowed to rearrange. (The responder is
            // excluded by id and the keeper by role.)
            if (_assignments.TryGetValue(player.Id, out TeamJobAssignment committed) &&
                committed.Job is TacticalJob.Marker or TacticalJob.BallResponder or TacticalJob.ProtectGap)
            {
                continue;
            }

            if (player.Role == TacticalRole.CenterBack &&
                HasAnotherCenterBackOffLine(team, players, player.Id, isWideVacancy ? 0 : gap.SourcePlayerId, responderId, band, attackDirX))
            {
                continue;
            }

            Vector3 effectiveRegion = ProtectGapAnchorFor(player, gap.Region);
            Vector2 targetXZ = new(effectiveRegion.X, effectiveRegion.Z);
            Vector2 playerXZ = new(player.Position.X, player.Position.Z);
            float travel = Vector2.Distance(playerXZ, targetXZ);
            if (travel > MaxProtectorTravelMeters) continue;

            float roleFit = isWideVacancy
                ? (player.Role == TacticalRole.DefensiveMidfielder ? 1.0f
                    : player.Role == TacticalRole.CenterBack ? 0.65f
                    : RoleFit(TacticalJob.ProtectGap, player.Role))
                : RoleFit(TacticalJob.ProtectGap, player.Role);
            float ownRegionDistance = 0f;
            if (formation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 ownSlot))
            {
                if (player.Role == TacticalRole.FullBack &&
                    ownSlot.Z * regionXZ.Y < 0f &&
                    MathF.Abs(regionXZ.Y) >= 5.0f)
                {
                    continue;
                }

                ownRegionDistance = Vector2.Distance(new Vector2(ownSlot.X, ownSlot.Z), targetXZ);
            }

            // A line player whose own slot is near the gap slides along the line instead of abandoning
            // the far side of it, so proximity of his *slot* is worth as much as proximity of his body.
            float score = roleFit * 1.25f +
                          (1f - travel / MaxProtectorTravelMeters) * 0.8f +
                          Math.Clamp(1f - ownRegionDistance / 25f, 0f, 1f) * 0.5f;

            request.AddBid(new CoverageBid(player.Id, score, travel, roleFit, ownRegionDistance));
        }
    }

    private bool HasAnotherCenterBackOffLine(
        TeamId team,
        IReadOnlyList<FootballerState> players,
        int candidateId,
        int allowedSourceId,
        int? responderId,
        in DefensiveLineBand band,
        float attackDirX)
    {
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState mate = players[i];
            if (mate.Team != team || !mate.IsActiveOnPitch || mate.Role != TacticalRole.CenterBack)
                continue;
            if (mate.Id == candidateId || mate.Id == allowedSourceId)
                continue;

            if (mate.Id == responderId) return true;
            if (_assignments.TryGetValue(mate.Id, out TeamJobAssignment duty) &&
                duty.Job is TacticalJob.Presser or TacticalJob.ProtectGap or TacticalJob.Marker or TacticalJob.CoverDefender)
            {
                return true;
            }
            if (band.IsValid && mate.Position.X * attackDirX > band.ProjX + 3.0f)
                return true;
        }
        return false;
    }

    private void AssignMarkers(
        TeamId team,
        IReadOnlyList<FootballerState> players,
        List<FootballerState> available,
        Dictionary<TacticalJob, int> counts,
        HashSet<int> taken,
        TeamBelief opponents,
        Vector2 ballXZ,
        Vector2 ownGoalXZ,
        float attackDirX,
        int tick,
        TeamFormation formation,
        TeamTacticalProfile profile,
        DefensiveLineBand band,
        int? trapScreenId = null)
    {
        // AI76: track how many back-line defenders remain on DefensiveLine/ProtectGap so marking
        // never empties the back line or pulls both CBs off the line outside own-box emergencies.
        int totalBackLine = 0;
        int totalNonBackLine = 0;
        int totalCbs = 0;
        int backLineHolders = 0;
        int cbHolders = 0;
        int cbMarkersAssigned = 0;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (p.Team != team || !p.IsActiveOnPitch || p.Role == TacticalRole.Goalkeeper) continue;
            bool isBackLine = p.Role is TacticalRole.CenterBack or TacticalRole.FullBack;
            if (!isBackLine)
            {
                totalNonBackLine++;
                continue;
            }

            totalBackLine++;
            if (p.Role == TacticalRole.CenterBack) totalCbs++;

            if (!taken.Contains(p.Id))
            {
                backLineHolders++;
                if (p.Role == TacticalRole.CenterBack) cbHolders++;
            }
            else if (_assignments.TryGetValue(p.Id, out TeamJobAssignment duty))
            {
                if (duty.Job is TacticalJob.DefensiveLine or TacticalJob.ProtectGap)
                {
                    backLineHolders++;
                    if (p.Role == TacticalRole.CenterBack) cbHolders++;
                }
                else if (duty.Job == TacticalJob.Marker && p.Role == TacticalRole.CenterBack)
                {
                    cbMarkersAssigned++;
                }
            }
        }

        // A2.6: markers are picked from what the team believes, so an opponent nobody has seen cannot
        // pull a defender out of shape. A9.3 part 2: the threat list is reused, cleared first, so the
        // contents and order match the per-pass list it replaces.
        List<TeamBelief.Opponent> threats = _threats;
        threats.Clear();
        float threatLimit = players.Count >= 18 ? 72f : 45f;
        for (int i = 0; i < opponents.Opponents.Count; i++)
        {
            TeamBelief.Opponent opponent = opponents.Opponents[i];
            // A keeper is never a marking job: he stays in his own half and marking him would pull a
            // defender out of the line for nobody.
            if (opponent.Role == TacticalRole.Goalkeeper) continue;
            float distToGoal = Vector2.Distance(opponent.PositionXZ, ownGoalXZ);
            if (distToGoal < threatLimit &&
                (distToGoal < 45f || Vector2.Distance(opponent.PositionXZ, ballXZ) <= 24f))
            {
                threats.Add(opponent);
            }
        }

        threats.Sort((a, b) =>
        {
            bool aOwn = a.PositionXZ.X * attackDirX <= 0f;
            bool bOwn = b.PositionXZ.X * attackDirX <= 0f;
            if (aOwn != bOwn) return aOwn ? -1 : 1;
            if (aOwn)
            {
                return Vector2.Distance(a.PositionXZ, ownGoalXZ)
                    .CompareTo(Vector2.Distance(b.PositionXZ, ownGoalXZ));
            }

            return Vector2.Distance(a.PositionXZ, ballXZ)
                .CompareTo(Vector2.Distance(b.PositionXZ, ballXZ));
        });

        int freeMidfielders = 0;
        for (int i = 0; i < available.Count; i++)
        {
            if (available[i].Role is TacticalRole.CentralMidfielder or TacticalRole.DefensiveMidfielder)
                freeMidfielders++;
        }

        foreach (TeamBelief.Opponent threat in threats)
        {
            Vector2 threatXZ = threat.PositionXZ;
            float threatGoalDist = Vector2.Distance(threatXZ, ownGoalXZ);

            // A handover transfers an existing responsibility, so a full marking budget must not hide
            // it: check the held marker before the cap that only governs *new* marking assignments.
            if (TryFindHeldMarker(threat.PlayerId, players, taken, out FootballerState? incumbent))
            {
                bool handedOver = TryHandOverMarking(threat, incumbent!, players, available, counts, taken,
                    formation, ballXZ, ownGoalXZ, attackDirX, tick, profile, band);
                if (!handedOver &&
                    incumbent!.Role is TacticalRole.CenterBack or TacticalRole.FullBack &&
                    threatGoalDist > 18f)
                {
                    float slotZ = formation.TryGetWorldAnchor(incumbent.Id, attackDirX, out Vector3 incSlot)
                        ? incSlot.Z
                        : AnchorOf(incumbent).Z;
                    float slotMaxLateral = incumbent.Role == TacticalRole.CenterBack
                        ? DefensiveLineModel.CbZoneMaxLateralFromSlotMeters
                        : DefensiveLineModel.FbZoneMaxLateralFromSlotMeters;
                    if (MathF.Abs(threatXZ.Y - slotZ) > slotMaxLateral + 2.0f &&
                        MathF.Abs(threatXZ.Y) > 12.0f)
                    {
                        counts[TacticalJob.Marker] = Math.Max(0, counts.GetValueOrDefault(TacticalJob.Marker) - 1);
                        _assignments.Remove(incumbent.Id);
                        _assignedAtTick.Remove(incumbent.Id);
                        taken.Remove(incumbent.Id);
                        available.Add(incumbent);
                        backLineHolders++;
                        if (incumbent.Role == TacticalRole.CenterBack)
                        {
                            cbHolders++;
                            cbMarkersAssigned = Math.Max(0, cbMarkersAssigned - 1);
                        }
                    }
                }
                continue;
            }

            if (counts.GetValueOrDefault(TacticalJob.Marker) >= _markerCap) continue;

            FootballerState? best = null;
            float bestScore = float.MinValue;
            Vector3 anchor = MarkerAnchorFor(threatXZ, ownGoalXZ, attackDirX, profile);
            bool aheadOfBand = band.IsValid && threatXZ.X * attackDirX > (totalNonBackLine == 0 ? band.MaxProjX : band.ProjX);

            foreach (FootballerState player in available)
            {
                if (taken.Contains(player.Id) || player.Id == trapScreenId) continue;
                if (threatGoalDist >= 62f &&
                    ((player.Role == TacticalRole.CentralMidfielder && freeMidfielders <= 1) ||
                     (player.Role == TacticalRole.CentralMidfielder && PressPolicy.Touchline01(ballXZ, _pitch) >= TrapPolicy.TrapTouchline01Gate)))
                {
                    continue;
                }
                if (!CanMarkThreatInZone(player, threatXZ, ballXZ, formation, band, attackDirX, allowBandMaxForBackLineOnly: totalNonBackLine == 0))
                    continue;
                if (!CanPullBackLineForMarker(player, threatGoalDist, totalBackLine, totalCbs, backLineHolders, cbHolders, cbMarkersAssigned, recruitedFromHeld: false))
                    continue;

                float distance = Vector2.Distance(new Vector2(player.Position.X, player.Position.Z), threatXZ);
                float maxTravel = (player.Role is TacticalRole.CenterBack or TacticalRole.FullBack && threatGoalDist > 18f && aheadOfBand)
                    ? 10.0f
                    : (player.Role is TacticalRole.DefensiveMidfielder or TacticalRole.CentralMidfielder
                        ? 24.0f
                        : (player.Role == TacticalRole.Winger ? 24.0f : MaxAssignmentTravel(TacticalJob.Marker)));
                if (distance > maxTravel) continue;

                float score = RoleFit(TacticalJob.Marker, player.Role) * 1.2f - distance / 30f;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = player;
                }
            }

            // Phase 4 (D7): if no unheld player is available for a dangerous threat (< 28 m from own goal),
            // recruit the best zone-matched defender currently held on DefensiveLine, moving _jobCounts.
            bool recruitedFromHeld = false;
            TacticalJob priorJob = TacticalJob.DefensiveLine;
            if (best is null && threatGoalDist < 28f)
            {
                for (int i = 0; i < players.Count; i++)
                {
                    FootballerState candidate = players[i];
                    if (candidate.Team != team || !candidate.IsActiveOnPitch || !taken.Contains(candidate.Id) || candidate.Id == trapScreenId) continue;
                    if (!_assignments.TryGetValue(candidate.Id, out TeamJobAssignment prior)) continue;
                    if (prior.Job != TacticalJob.DefensiveLine) continue;
                    if (!CanMarkThreatInZone(candidate, threatXZ, ballXZ, formation, band, attackDirX, allowBandMaxForBackLineOnly: totalNonBackLine == 0)) continue;
                    if (!CanPullBackLineForMarker(candidate, threatGoalDist, totalBackLine, totalCbs, backLineHolders, cbHolders, cbMarkersAssigned, recruitedFromHeld: true))
                        continue;

                    float distance = Vector2.Distance(new Vector2(candidate.Position.X, candidate.Position.Z), threatXZ);
                    float maxTravel = (candidate.Role is TacticalRole.CenterBack or TacticalRole.FullBack && threatGoalDist > 18f && aheadOfBand)
                        ? 10.0f
                        : MaxAssignmentTravel(TacticalJob.Marker);
                    if (distance > maxTravel) continue;

                    float score = RoleFit(TacticalJob.Marker, candidate.Role) * 1.2f - distance / 30f;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = candidate;
                        priorJob = prior.Job;
                        recruitedFromHeld = true;
                    }
                }
            }

            if (best is null) continue;

            if (recruitedFromHeld)
            {
                counts[priorJob] = Math.Max(0, counts.GetValueOrDefault(priorJob) - 1);
                _assignments.Remove(best.Id);
                _assignedAtTick.Remove(best.Id);
                taken.Remove(best.Id);
            }
            else
            {
                available.Remove(best);
                if (best.Role is TacticalRole.CentralMidfielder or TacticalRole.DefensiveMidfielder)
                    freeMidfielders = Math.Max(0, freeMidfielders - 1);
            }

            if (best.Role is TacticalRole.CenterBack or TacticalRole.FullBack)
            {
                backLineHolders = Math.Max(0, backLineHolders - 1);
                if (best.Role == TacticalRole.CenterBack)
                {
                    cbHolders = Math.Max(0, cbHolders - 1);
                    cbMarkersAssigned++;
                }
            }

            Assign(best, TacticalJob.Marker, anchor, threat.PlayerId, $"Mark #{threat.PlayerId}", tick);
            taken.Add(best.Id);
            counts[TacticalJob.Marker] = counts.GetValueOrDefault(TacticalJob.Marker) + 1;
        }
    }

    private static bool CanPullBackLineForMarker(
        FootballerState candidate,
        float threatGoalDist,
        int totalBackLine,
        int totalCbs,
        int backLineHolders,
        int cbHolders,
        int cbMarkersAssigned,
        bool recruitedFromHeld)
    {
        if (threatGoalDist <= 18.0f) return true;
        if (candidate.Role is not (TacticalRole.CenterBack or TacticalRole.FullBack)) return true;
        if (candidate.Role == TacticalRole.CenterBack && totalCbs >= 2 &&
            ((cbHolders <= 1 && cbMarkersAssigned > 0) || cbHolders == 0))
            return false;
        if (recruitedFromHeld && totalBackLine >= 3 && backLineHolders <= 2)
            return false;
        return true;
    }

    private bool CanMarkThreatInZone(
        FootballerState candidate,
        Vector2 threatXZ,
        Vector2 ballXZ,
        TeamFormation formation,
        in DefensiveLineBand band,
        float attackDirX,
        bool allowBandMaxForBackLineOnly = false)
    {
        if (candidate.Role == TacticalRole.CenterBack)
        {
            float slotZ = formation.TryGetWorldAnchor(candidate.Id, attackDirX, out Vector3 worldAnchor)
                ? worldAnchor.Z
                : AnchorOf(candidate).Z;
            // A CB marks ~1.5-1.9 m goal-side of his man, so allow threats up to 1.5 m ahead of the
            // CB zone ceiling as long as the resulting goal-side mark remains within band.ProjX + 3.0 m.
            Vector2 goalSideMarkXZ = new(threatXZ.X - attackDirX * 1.5f, threatXZ.Y);
            if (DefensiveLineModel.IsInsideBackLineZone(
                    TacticalRole.CenterBack, threatXZ, slotZ, band, attackDirX, _pitch.HalfLength) ||
                DefensiveLineModel.IsInsideBackLineZone(
                    TacticalRole.CenterBack, goalSideMarkXZ, slotZ, band, attackDirX, _pitch.HalfLength))
            {
                return true;
            }

            // Central-corridor allowance (|Z| <= 12 m) when the goal-side mark stays inside depth ceiling:
            // lets a CB pick up a central striker even if the partner CB is occupied, while refusing
            // midfield or wide touchline drags.
            float markProj = threatXZ.X * attackDirX - 1.5f;
            float baseLine = allowBandMaxForBackLineOnly && band.IsValid ? band.MaxProjX : band.ProjX;
            float depthCeiling = band.IsValid ? baseLine + DefensiveLineModel.CbZoneAheadOfBandMeters : -14.0f;
            return markProj <= depthCeiling && MathF.Abs(threatXZ.Y) <= 12.0f;
        }

        if (candidate.Role == TacticalRole.FullBack)
        {
            float slotZ = formation.TryGetWorldAnchor(candidate.Id, attackDirX, out Vector3 worldAnchor)
                ? worldAnchor.Z
                : AnchorOf(candidate).Z;
            return DefensiveLineModel.IsInsideBackLineZone(
                TacticalRole.FullBack, threatXZ, slotZ, band, attackDirX, _pitch.HalfLength);
        }

        if (candidate.Role == TacticalRole.Winger &&
            formation.TryGetWorldAnchor(candidate.Id, attackDirX, out Vector3 wingerSlot) &&
            MathF.Abs(wingerSlot.Z) > 5.0f &&
            wingerSlot.Z * threatXZ.Y < 0f &&
            MathF.Abs(threatXZ.Y) > 4.0f)
        {
            return false;
        }

        return IsMarkerEligible(candidate.Role, threatXZ, ballXZ, band, attackDirX);
    }

    private Vector3 MarkerAnchorFor(
        Vector2 threatXZ,
        Vector2 ownGoalXZ,
        float attackDirX,
        TeamTacticalProfile profile)
    {
        Vector2 goalSide = SimMath.SafeNormalize(ownGoalXZ - threatXZ, new Vector2(-attackDirX, 0f));
        float threatGoalDist = Vector2.Distance(threatXZ, ownGoalXZ);
        float standoff = DefensiveLineModel.MarkerStandoffMeters(profile, threatGoalDist);
        return new Vector3(threatXZ.X + goalSide.X * standoff, 0f, threatXZ.Y + goalSide.Y * standoff);
    }

    private static bool IsMarkerEligible(
        TacticalRole role,
        Vector2 threatXZ,
        Vector2 ballXZ,
        DefensiveLineBand band,
        float attackDirX)
    {
        if (role is TacticalRole.CenterBack or TacticalRole.FullBack or TacticalRole.DefensiveMidfielder)
            return true;

        if (role is TacticalRole.CentralMidfielder or TacticalRole.Winger)
        {
            float threatProj = threatXZ.X * attackDirX;
            float ballProj = ballXZ.X * attackDirX;
            bool inOwnHalf = threatProj <= 0f;
            bool activeBallOutlet = Vector2.Distance(threatXZ, ballXZ) <= 24f &&
                                    threatProj <= ballProj + 24f;
            bool outsideBackLine = !band.IsValid || threatProj > band.ProjX + 1.0f;
            return (inOwnHalf || activeBallOutlet) && outsideBackLine;
        }

        return false;
    }

    private static bool TryFindThreat(
        TeamBelief opponents,
        int playerId,
        out TeamBelief.Opponent threat)
    {
        IReadOnlyList<TeamBelief.Opponent> believed = opponents.Opponents;
        for (int i = 0; i < believed.Count; i++)
        {
            if (believed[i].PlayerId != playerId) continue;
            threat = believed[i];
            return true;
        }

        threat = default;
        return false;
    }

    private void RefreshKeptAnchor(int playerId, in TeamJobAssignment existing, Vector3 newAnchor)
    {
        _assignments[playerId] = existing with { Anchor = newAnchor };
        RecordRegion(playerId, existing.Job, newAnchor);
    }

    /// <summary>
    /// The held marker of one threat, found in player order so the scan cannot depend on hash order. Only a
    /// player still in <paramref name="taken"/> holds a job in this pass; anyone else is being re-selected.
    /// </summary>
    private bool TryFindHeldMarker(
        int threatPlayerId,
        IReadOnlyList<FootballerState> players,
        HashSet<int> taken,
        out FootballerState? holder)
    {
        holder = null;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState state = players[i];
            if (!state.IsActiveOnPitch || !taken.Contains(state.Id)) continue;
            if (!_assignments.TryGetValue(state.Id, out TeamJobAssignment duty)) continue;
            if (duty.Job != TacticalJob.Marker || duty.TargetPlayerId != threatPlayerId) continue;

            holder = state;
            return true;
        }

        return false;
    }

    /// <summary>
    /// A6.3: hands a threat over from his held marker to the defender whose *zone* now owns him.
    ///
    /// A held marker runs with the man he picked up, so the two stay close and a distance test would never
    /// move the job — but responsibility for a threat belongs to the defender whose place in the formation is
    /// nearest to him, not to whoever happened to pick him up first. When the threat crosses far enough into
    /// another slot — by <see cref="HandoverZoneMarginMeters"/> and within <see cref="MaxZoneHandoverMeters"/>
    /// — the responsibility is transferred explicitly: the new owner is assigned the marking job, the old
    /// marker is released back into the shape on the same pass, and the event is recorded with both slots'
    /// distances so the handover can be explained after the fact. At most
    /// <see cref="MaxHandoversPerPass"/> per pass, so the line absorbs one change at a time.
    /// </summary>
    private bool TryHandOverMarking(
        TeamBelief.Opponent threat,
        FootballerState incumbent,
        IReadOnlyList<FootballerState> players,
        List<FootballerState> available,
        Dictionary<TacticalJob, int> counts,
        HashSet<int> taken,
        TeamFormation formation,
        Vector2 ballXZ,
        Vector2 ownGoalXZ,
        float attackDirX,
        int tick,
        TeamTacticalProfile profile,
        in DefensiveLineBand band)
    {
        if (_handoversThisPass >= MaxHandoversPerPass) return false;
        if (!formation.TryGetWorldAnchor(incumbent.Id, attackDirX, out Vector3 incumbentSlot)) return false;

        float incumbentSlotDistance = Vector2.Distance(
            new Vector2(incumbentSlot.X, incumbentSlot.Z), threat.PositionXZ);

        // The zone owner is normally a defender *on the line* — held this pass, so not in `available`. The
        // handover is allowed to take him off the line, which is what "pick him up" means; anyone with a
        // contextual duty of his own is not a candidate. L17: the released marker does *not* always take his
        // place — a defensive midfielder cannot join the line (the line loop admits CB/FB only), so when he
        // is the one released the side is a man short there until the next pass re-forms it.
        //
        // AUD-07: a held candidate may be on DefensiveLine *or* on Shape — a shape duty is not a line slot,
        // so the duty he actually held is recorded and the release moves that count, not the line's.
        FootballerState? owner = null;
        bool ownerWasHeld = false;
        TacticalJob ownerPriorJob = TacticalJob.Shape;
        float ownerSlotDistance = float.MaxValue;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState candidate = players[i];
            if (!candidate.IsActiveOnPitch || candidate.Id == incumbent.Id) continue;
            if (candidate.Role is not (TacticalRole.CenterBack or TacticalRole.FullBack or TacticalRole.DefensiveMidfielder))
                continue;
            if (!CanMarkThreatInZone(candidate, threat.PositionXZ, ballXZ, formation, band, attackDirX))
                continue;

            bool held = false;
            TacticalJob priorJob = TacticalJob.Shape;
            bool free = available.Contains(candidate);
            if (!free)
            {
                if (!taken.Contains(candidate.Id)) continue;
                if (!_assignments.TryGetValue(candidate.Id, out TeamJobAssignment duty)) continue;
                if (duty.Job is not (TacticalJob.DefensiveLine or TacticalJob.Shape)) continue;
                priorJob = duty.Job;
                held = true;
            }

            if (!formation.TryGetWorldAnchor(candidate.Id, attackDirX, out Vector3 slot)) continue;

            float distance = Vector2.Distance(new Vector2(slot.X, slot.Z), threat.PositionXZ);
            if (distance > MaxZoneHandoverMeters) continue;
            if (distance >= ownerSlotDistance - 0.05f) continue;

            ownerSlotDistance = distance;
            owner = candidate;
            ownerWasHeld = held;
            ownerPriorJob = priorJob;
        }

        if (owner is null) return false;
        if (ownerSlotDistance + HandoverZoneMarginMeters >= incumbentSlotDistance) return false;

        // The old marker goes back into the shape this pass; the new owner takes the man. Move the
        // duty counts with the jobs: the old marker's slot is released and the owner leaves the duty
        // he was counted on, so neither may keep a count that was already spent this pass.
        counts[TacticalJob.Marker] = Math.Max(0, counts.GetValueOrDefault(TacticalJob.Marker) - 1);
        _assignments.Remove(incumbent.Id);
        _assignedAtTick.Remove(incumbent.Id);
        taken.Remove(incumbent.Id);
        available.Add(incumbent);

        if (ownerWasHeld)
        {
            counts[ownerPriorJob] = Math.Max(0, counts.GetValueOrDefault(ownerPriorJob) - 1);
            _assignments.Remove(owner.Id);
            _assignedAtTick.Remove(owner.Id);
            taken.Remove(owner.Id);
        }
        else
        {
            available.Remove(owner);
        }

        Vector2 threatXZ = threat.PositionXZ;
        Vector2 goalSide = SimMath.SafeNormalize(ownGoalXZ - threatXZ, new Vector2(-attackDirX, 0f));
        // A9.1: a handed-over marking job holds the same profile standoff as a fresh one.
        float standoff = DefensiveLineModel.MarkerStandoffMeters(profile);
        Vector3 anchor = new(threatXZ.X + goalSide.X * standoff, 0f, threatXZ.Y + goalSide.Y * standoff);

        Assign(owner, TacticalJob.Marker, anchor, threat.PlayerId,
            $"Mark #{threat.PlayerId} (handed over from #{incumbent.Id})", tick);
        taken.Add(owner.Id);
        counts[TacticalJob.Marker] = counts.GetValueOrDefault(TacticalJob.Marker) + 1;
        _handoversThisPass++;

        RecordHandover(new MarkingHandover(
            tick, threat.PlayerId, incumbent.Id, owner.Id, incumbentSlotDistance, ownerSlotDistance));
        return true;
    }

    /// <summary>Keeps the bounded handover log in order, dropping the oldest entry past its cap.</summary>
    private void RecordHandover(MarkingHandover handover)
    {
        HandoverCount++;
        if (_handovers.Count >= MaxHandoverLogEntries) _handovers.RemoveAt(0);
        _handovers.Add(handover);
    }

    private bool AssignUniqueJob(
        List<FootballerState> available,
        Dictionary<TacticalJob, int> counts,
        HashSet<int> taken,
        TacticalJob job,
        TeamBelief opponents,
        Vector2 referenceXZ,
        float attackDirX,
        float offsideLineProj,
        int tick,
        Func<FootballerState, Vector2?> anchorFactory,
        float baseScore = 0f) =>
        AssignUniqueJob(available, counts, taken, job, opponents, referenceXZ, attackDirX, offsideLineProj,
            tick, anchorFactory, baseScore, out _);

    /// <summary>
    /// The same duty assignment, also reporting the refined anchor it was given. AIB-3 needs it for the
    /// near/far-post split: the second box runner's target is derived from the first runner's lane, so the
    /// allocator has to know where the first one was actually placed rather than where it asked him to go.
    /// </summary>
    private bool AssignUniqueJob(
        List<FootballerState> available,
        Dictionary<TacticalJob, int> counts,
        HashSet<int> taken,
        TacticalJob job,
        TeamBelief opponents,
        Vector2 referenceXZ,
        float attackDirX,
        float offsideLineProj,
        int tick,
        Func<FootballerState, Vector2?> anchorFactory,
        float baseScore,
        out Vector2 assignedAnchor)
    {
        assignedAnchor = default;
        if (counts.GetValueOrDefault(job) >= MaxPerJob(job)) return false;

        bool attackingJob = IsAttackingJob(job);
        FootballerState? best = null;
        Vector2 bestAnchor = default;
        float bestScore = float.MinValue;

        foreach (FootballerState player in available)
        {
            if (taken.Contains(player.Id)) continue;
            Vector2? maybeAnchor = anchorFactory(player);
            if (maybeAnchor is not Vector2 anchorXZ) continue;

            // Hard guard: a job target must never be clearly beyond the offside line.
            if (attackingJob && anchorXZ.X * attackDirX > offsideLineProj + 2f)
                continue;

            float travel = Vector2.Distance(new Vector2(player.Position.X, player.Position.Z), anchorXZ);

            // A job more than ~20 m away would drag the player across the pitch and leave a hole in
            // the shape (an overlap assigned to a full-back 50 m behind, a far-side width run from
            // the wrong flank). Leave the player on his shape instead.
            if (travel > MaxAssignmentTravel(job)) continue;

            // Anchor selection to NominalSlot as well as body position so a temporarily displaced player
            // does not snowball into wrong-corridor jobs instead of returning to his own lane.
            float slotPenalty = 0f;
            if (_assigningFormation is not null &&
                _assigningFormation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 worldSlot))
            {
                float slotLateralDrift = MathF.Abs(anchorXZ.Y - worldSlot.Z);
                float maxSlotLateral = MaxSlotLateralDrift(job, player.Role);
                if (slotLateralDrift > maxSlotLateral) continue;

                float slotAnchorDist = Vector2.Distance(new Vector2(AnchorOf(player).X, worldSlot.Z), anchorXZ);
                slotPenalty = slotLateralDrift / 26f + slotAnchorDist / 50f;
            }

            // A3.4: the duty's target is a region, and the region is scored against the ball, the
            // teammates already placed, the opponents the team believes in and the space around it.
            float score = baseScore
                        + RoleFit(job, player.Role) * 1.25f
                        + ScoreJobRegion(job, anchorXZ, referenceXZ, player.Id, opponents, attackDirX, _attackingWidth01)
                        - travel / 40f
                        - slotPenalty;

            if (score > bestScore)
            {
                bestScore = score;
                best = player;
                bestAnchor = anchorXZ;
            }
        }

        if (best is null) return false;

        // Then slide the chosen target inside a bounded neighbourhood of where the duty wants it. The
        // probe is deliberately small: a job target can be refined by metres, not re-invented, and it
        // only moves when it scores better by a margin.
        Vector2 anchor = RefineJobRegion(job, bestAnchor, referenceXZ, best, opponents, attackDirX, offsideLineProj, _attackingWidth01);

        Assign(best, job, new Vector3(anchor.X, 0f, anchor.Y), null, JobReason(job), tick);
        taken.Add(best.Id);
        available.Remove(best);
        counts[job] = counts.GetValueOrDefault(job) + 1;
        assignedAnchor = anchor;
        return true;
    }

    /// <summary>
    /// A3.4: one region's structure score, with the teammates placed so far in this pass. Pure and
    /// allocation-free; the terms live in <see cref="JobRegionScoring"/> so they can be tested alone.
    /// </summary>
    private float ScoreJobRegion(
        TacticalJob job,
        Vector2 centre,
        Vector2 referenceXZ,
        int playerId,
        TeamBelief opponents,
        float attackDirX,
        float attackingWidth01)
    {
        var region = new JobRegion(new Vector3(centre.X, 0f, centre.Y), JobRegionScoring.RadiusOf(job));
        return JobRegionScoring.Score(
            region, job, referenceXZ, _assignedRegions, playerId, opponents, attackDirX, _pitch,
            attackingWidth01);
    }

    /// <summary>
    /// A3.4: bounded local search for a better region around the duty's nominal target — two rings of
    /// lateral and depth probes, clamped to the pitch (and to the offside line when the duty is an
    /// attacking one). Two rings are deliberate: the scoring penalises stacking on a teammate, and a
    /// single ring cannot always pay the separation back, so the search has to be able to reach the
    /// next channel. Fixed probe order and a required margin keep it deterministic and stable.
    ///
    /// AIB-09: a defensive duty is <b>not</b> refined. The probe is scored with the attacking region score
    /// (<see cref="JobRegionScoring"/>'s space, connection and staggering terms), which can slide a cover or
    /// marker target into empty grass: in the A4 build-up fixture the in-possession
    /// <see cref="TacticalJob.DefensiveCover"/> target was moved eight metres wide of the ball-to-goal lane,
    /// where the defensive candidate scoring (AIB-09) correctly refuses to pay for it — and the player then
    /// oscillates between the duty and his shape by the travel cost alone. The nominal defensive point is
    /// the one the duty actually wants (behind the press, behind the ball); it is the candidate score's job
    /// to judge that position, not a space-driven probe's.
    /// </summary>
    private Vector2 RefineJobRegion(
        TacticalJob job,
        Vector2 nominal,
        Vector2 referenceXZ,
        FootballerState assignee,
        TeamBelief opponents,
        float attackDirX,
        float offsideLineProj,
        float attackingWidth01)
    {
        int playerId = assignee.Id;
        // AIB-09: one classification for all of these decisions; see the method's doc comment for why a
        // defensive target is never slid around by an attacking region score.
        if (CandidateGenerator.IsDefensiveJob(job)) return nominal;

        bool attackingJob = IsAttackingJob(job);
        float lateral = job is TacticalJob.FarSideWidth or TacticalJob.Overlap ? 6f : 4f;
        float depth = job is TacticalJob.DepthRun or TacticalJob.Overlap ? 6f : 4f;

        Vector3 worldSlot = default;
        bool hasSlot = _assigningFormation is not null &&
                       _assigningFormation.TryGetWorldAnchor(playerId, _assigningAttackDirX, out worldSlot);
        bool wideRole = assignee.Role is TacticalRole.FullBack or TacticalRole.Winger;

        Vector2 best = nominal;
        float bestScore = ScoreJobRegion(job, nominal, referenceXZ, playerId, opponents, attackDirX, attackingWidth01);
        float nominalSeparation = JobRegionScoring.NearestTeammateDistance(nominal, _assignedRegions, playerId);

        for (int probe = 0; probe < 8; probe++)
        {
            float ring = probe < 4 ? 1f : 2f;
            Vector2 candidate = nominal;
            switch (probe % 4)
            {
                case 0: candidate.Y += lateral * ring; break;
                case 1: candidate.Y -= lateral * ring; break;
                case 2: candidate.X += attackDirX * depth * ring; break;
                default: candidate.X -= attackDirX * depth * ring; break;
            }

            candidate = ClampToPitch(candidate);
            if (attackingJob) candidate = Onside(candidate, offsideLineProj - 1.5f, attackDirX);

            // Keep refined probes inside the player's lateral corridor and wide flank.
            if (hasSlot)
            {
                if (wideRole && MathF.Abs(worldSlot.Z) > 5.0f && worldSlot.Z * candidate.Y < -2.0f)
                    continue;
                if (MathF.Abs(candidate.Y - worldSlot.Z) > MaxSlotLateralDrift(job, assignee.Role))
                    continue;
            }

            // AIB-3: a depth run's region is the attack's box presence. The probes may widen it or take it
            // closer to the line, but they may not retreat it behind the ball and away from the last line: with
            // a crowded box the space term alone moved the runner twelve metres back out of it, which is the
            // fear of the box this task removes.
            if (job == TacticalJob.DepthRun)
            {
                float floorProj = MathF.Max(referenceXZ.X * attackDirX,
                    offsideLineProj - DepthRunRefineLineMarginMeters);
                candidate.X = attackDirX * MathF.Max(candidate.X * attackDirX, floorProj);
            }

            // A probe may move the target, but it may not slide it onto a teammate's target: below this
            // floor the staggering term alone can lose to connection and lane openness, and the duty is
            // then no longer a position of its own. When nominalSeparation is already below
            // MinRefinedSeparationMeters, keep nominalSeparation as the floor so refinement can widen
            // or hold separation rather than collapsing two adjacent duties further (e.g. 5.5 m -> 3.7 m).
            float probeSeparation = JobRegionScoring.NearestTeammateDistance(candidate, _assignedRegions, playerId);
            float separationFloor = MathF.Min(nominalSeparation, JobRegionScoring.MinRefinedSeparationMeters);
            if (probeSeparation < separationFloor)
            {
                continue;
            }

            float score = ScoreJobRegion(job, candidate, referenceXZ, playerId, opponents, attackDirX, attackingWidth01);
            if (nominalSeparation < JobRegionScoring.MinRefinedSeparationMeters)
                score += 0.35f * Math.Clamp((probeSeparation - nominalSeparation) / 2f, 0f, 1f);
            if (score <= bestScore + RegionSwitchMargin) continue;

            bestScore = score;
            best = candidate;
        }

        return best;
    }

    private static bool IsAttackingJob(TacticalJob job) => job is TacticalJob.NearOutlet
        or TacticalJob.ThirdPlayerOption or TacticalJob.FarSideWidth or TacticalJob.DepthRun
        or TacticalJob.Overlap;

    private void Assign(
        FootballerState player,
        TacticalJob job,
        Vector3 anchor,
        int? targetPlayerId,
        string reason,
        int tick,
        int? sourcePlayerId = null,
        bool temporary = false)
    {
        _assignments[player.Id] = new TeamJobAssignment(job, anchor, targetPlayerId, reason)
        {
            SourcePlayerId = sourcePlayerId,
            IsTemporary = temporary
        };
        _assignedAtTick[player.Id] = tick;
        RecordRegion(player.Id, job, anchor);
    }

    /// <summary>Keeps the pass's region list in step with the assignments (A3.4).</summary>
    private void RecordRegion(int playerId, TacticalJob job, Vector3 anchor)
    {
        var region = new JobRegion(anchor, JobRegionScoring.RadiusOf(job));
        for (int i = 0; i < _assignedRegions.Count; i++)
        {
            if (_assignedRegions[i].PlayerId != playerId) continue;
            _assignedRegions[i] = new AssignedRegion(playerId, region);
            return;
        }

        _assignedRegions.Add(new AssignedRegion(playerId, region));
    }

    /// <summary>
    /// How many players may hold a job in this pass, before the per-pass marker cap is applied. Every duty is
    /// one player except the line (a back four) and the context-aware depth-run cap: <see cref="TacticalJob.DepthRun"/>
    /// doubles in the final third (AIB-3) so the attack can split the posts, and it goes back to one the moment
    /// the ball leaves the final third or the team loses it. The cap is still spent against the rest-defence
    /// forward allowance where the duties are handed out, so a raise here cannot strip the cover behind the ball.
    /// </summary>
    private int MaxPerJob(TacticalJob job) => job switch
    {
        TacticalJob.Shape => 64,
        TacticalJob.DefensiveLine => 4,
        TacticalJob.Marker => 4,
        TacticalJob.DepthRun => _assigningInPossession && _assigningReferenceProjX >= BoxRunReferenceProjX
            ? 2
            : 1,
        _ => 1
    };

    /// <summary>
    /// AIB-3: the lateral lane of the second box runner's target, given the first runner's lane, in metres.
    /// The pair attacks opposite posts, so the two announced arrivals are complementary rather than a crowd:
    /// a first runner on the far post or down the middle sends the second to the near post and vice versa.
    /// Pure, so the split rule is checkable without running the allocator.
    /// </summary>
    public static float OppositeBoxPostLaneMeters(float firstPostZ) =>
        (firstPostZ >= 0f ? -1f : 1f) * BoxRunPostLaneMeters;

    /// <summary>
    /// How many players may hold a job in this pass. Markers are the one duty whose number is a style
    /// choice (A6.3): the profile's zone/man mix sets it at the start of the pass, and the structural
    /// maximum in <see cref="MaxPerJob"/> is only the ceiling that mix can reach.
    /// </summary>
    private int JobCapacity(TacticalJob job) =>
        job == TacticalJob.Marker ? _markerCap : MaxPerJob(job);

    /// <summary>
    /// Largest distance a player may travel to take up a job. Contextual jobs are worth offering
    /// when the player is already near them; beyond that they are just a reason to leave formation.
    /// </summary>
    private static float MaxSlotLateralDrift(TacticalJob job, TacticalRole role) => job switch
    {
        TacticalJob.FarSideWidth or TacticalJob.Overlap => 14.0f,
        TacticalJob.DepthRun => role == TacticalRole.Striker ? 14.0f : 16.0f,
        TacticalJob.CoverDefender or TacticalJob.DefensiveCover => 18.0f,
        _ => role is TacticalRole.FullBack or TacticalRole.Winger ? 16.0f : 18.0f
    };

    private static float MaxAssignmentTravel(TacticalJob job) => job switch
    {
        TacticalJob.Overlap => 24f,
        TacticalJob.FarSideWidth => 26f,
        TacticalJob.DepthRun => 26f,
        TacticalJob.ThirdPlayerOption => 22f,
        TacticalJob.NearOutlet => 20f,
        TacticalJob.DefensiveCover => 28f,
        TacticalJob.CoverDefender => 18f,
        TacticalJob.Marker => 18f,
        TacticalJob.ProtectGap => MaxProtectorTravelMeters,
        _ => 30f
    };

    /// <summary>
    /// Jobs that follow the ball and must never be kept by incumbency: the responder jobs, and a
    /// temporary responsibility, whose life is owned by <see cref="MaintainCoverage"/> and must
    /// end with the handback rather than outlive it (A3.3).
    /// </summary>
    private static bool IsResponderJob(TacticalJob job) =>
        job is TacticalJob.BallResponder or TacticalJob.Presser or TacticalJob.ProtectGap;

    private static bool JobMatchesPhase(TacticalJob job, bool inPossession) =>
        inPossession
            ? job is TacticalJob.BallResponder or TacticalJob.NearOutlet or TacticalJob.ThirdPlayerOption
                or TacticalJob.FarSideWidth or TacticalJob.DepthRun or TacticalJob.Overlap
                or TacticalJob.DefensiveCover or TacticalJob.Shape
            : job is TacticalJob.Presser or TacticalJob.CoverDefender or TacticalJob.Marker
                or TacticalJob.DefensiveLine or TacticalJob.ProtectGap or TacticalJob.Shape;

    private static float RoleFit(TacticalJob job, TacticalRole role) => job switch
    {
        TacticalJob.DefensiveCover => role is TacticalRole.CenterBack ? 1.0f
            : role is TacticalRole.DefensiveMidfielder ? 0.9f
            : role is TacticalRole.FullBack ? 0.6f : 0.2f,
        TacticalJob.NearOutlet => role is TacticalRole.DefensiveMidfielder or TacticalRole.CentralMidfielder ? 1.0f
            : role is TacticalRole.FullBack ? 0.7f
            : role is TacticalRole.Winger ? 0.55f
            : role is TacticalRole.CenterBack ? 0.25f : 0.4f,
        TacticalJob.ThirdPlayerOption => role is TacticalRole.CentralMidfielder ? 1.0f
            : role is TacticalRole.DefensiveMidfielder ? 0.7f
            : role is TacticalRole.Winger ? 0.65f : 0.4f,
        TacticalJob.FarSideWidth => role is TacticalRole.Winger ? 1.0f
            : role is TacticalRole.FullBack ? 0.55f
            : role is TacticalRole.CentralMidfielder ? 0.5f : 0.3f,
        TacticalJob.DepthRun => role is TacticalRole.Striker ? 1.0f
            : role is TacticalRole.Winger ? 0.85f
            : role is TacticalRole.CentralMidfielder ? 0.5f : 0.2f,
        TacticalJob.Overlap => role is TacticalRole.FullBack ? 0.95f
            : role is TacticalRole.Winger ? 0.7f : 0.2f,
        TacticalJob.CoverDefender => role is TacticalRole.DefensiveMidfielder ? 1.0f
            : role is TacticalRole.CentralMidfielder ? 0.95f
            : role is TacticalRole.FullBack ? 0.65f
            : role is TacticalRole.CenterBack ? 0.55f
            : role is TacticalRole.Winger ? 0.45f : 0.2f,
        TacticalJob.ProtectGap => role is TacticalRole.CenterBack ? 1.0f
            : role is TacticalRole.DefensiveMidfielder ? 0.9f
            : role is TacticalRole.FullBack ? 0.75f : 0.2f,
        TacticalJob.Marker => role is TacticalRole.CenterBack or TacticalRole.FullBack or TacticalRole.DefensiveMidfielder ? 1.0f
            : role is TacticalRole.CentralMidfielder ? 0.75f
            : role is TacticalRole.Winger ? 0.65f : 0.4f,
        TacticalJob.DefensiveLine => role is TacticalRole.CenterBack or TacticalRole.FullBack ? 1.0f : 0.3f,
        _ => 0.3f
    };

    private static string JobReason(TacticalJob job) => job switch
    {
        TacticalJob.NearOutlet => "Offer a short outlet",
        TacticalJob.ThirdPlayerOption => "Offer a diagonal third-player option",
        TacticalJob.FarSideWidth => "Hold far-side width",
        TacticalJob.DepthRun => "Run in behind",
        TacticalJob.Overlap => "Overlap the wide carrier",
        TacticalJob.DefensiveCover => "Cover behind the ball",
        TacticalJob.CoverDefender => "Cover behind the presser",
        TacticalJob.ProtectGap => "Protect a vacated gap",
        TacticalJob.Presser => "Press the ball",
        TacticalJob.BallResponder => "Collect the pass",
        TacticalJob.Marker => "Mark an attacker",
        TacticalJob.DefensiveLine => "Hold the defensive line",
        _ => "Team shape"
    };

    /// <summary>
    /// Offside line from what the team believes (A2.6). Fewer than two known opponents is not enough to
    /// draw a line, so the conservative fallback is the halfway line rather than an invented defender.
    ///
    /// AUD-05: this used to return the opponent goal line (<c>_pitch.HalfLength</c>) on the fallback, which
    /// told every attacking duty the whole opponent half was onside. It also duplicated the line formula.
    /// It now delegates to the one team-belief implementation in <see cref="OffsideTactics"/>, and the
    /// documented halfway line is the fallback projection of 0 m.
    /// </summary>
    private float ComputeOffsideLineProj(TeamBelief opponents, BallState ball, float attackDirX)
    {
        float ballProj = ball.Position.X * attackDirX;
        return OffsideTactics.BelievedLineProjX(opponents, attackDirX, ballProj, fallbackProjX: 0f);
    }

    private static Vector3 AnchorOf(FootballerState player) =>
        player.TacticalAnchor == Vector3.Zero ? player.Position : player.TacticalAnchor;

    /// <summary>A part of the shape a teammate had to leave, and the world region that stands in for it.</summary>
    private readonly record struct Vacancy(int SourcePlayerId, Vector3 Region);

    /// <summary>
    /// One team's turnover commitment (A6.4): the answer in force, when it was chosen, which opponent's
    /// possession it was chosen against, and how often each answer has been chosen over the match — the
    /// choice counts are how a probe distinguishes "the side never counter-pressed" from "it counter-pressed
    /// and gave it up".
    /// </summary>
    private sealed class TurnoverCommitment
    {
        private readonly int[] _choices = new int[4];

        public TurnoverSituation Situation;
        public int ChosenAtTick;
        public int CarrierId;

        public int CountOf(TurnoverResponse response) =>
            (int)response is >= 0 and < 4 ? _choices[(int)response] : 0;

        public void Count(TurnoverResponse response)
        {
            if ((int)response is >= 0 and < 4) _choices[(int)response]++;
        }
    }

    /// <summary>The point the shape wants this player at, for "is he out of the line" tests.</summary>
    private static Vector2 AnchorXZ(FootballerState player) =>
        new(player.TacticalAnchor.X, player.TacticalAnchor.Z);

    private static float PlanarDistance(Vector2 a, Vector2 b)
    {
        float dx = a.X - b.X;
        float dy = a.Y - b.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private Vector2 Onside(Vector2 target, float maxProj, float attackDirX)
    {
        if (target.X * attackDirX > maxProj)
            target.X = attackDirX * MathF.Max(0f, maxProj);
        return target;
    }

    private Vector2 DefensiveCoverNominalAnchor(Vector2 referenceXZ, float attackDirX)
    {
        Vector2 ownGoalXZ = new(-attackDirX * _pitch.HalfLength, 0f);
        return ClampToPitch(referenceXZ + SimMath.SafeNormalize(ownGoalXZ - referenceXZ, new Vector2(-attackDirX, 0f)) * 11f);
    }

    private Vector2 ClampToPitch(Vector2 point) => new(
        Math.Clamp(point.X, -_pitch.HalfLength + 3f, _pitch.HalfLength - 3f),
        Math.Clamp(point.Y, -_pitch.HalfWidth + 3f, _pitch.HalfWidth - 3f));

    /// <summary>
    /// Phase 2 (D2): keeps line defenders aligned with the live shifted lateral lane and tucks the
    /// weak-side full-back inside the far post when defending in our own half/third, while pulling
    /// CBs toward the central corridor when the ball is wide.
    /// </summary>
    private float DefensiveLineZ(
        FootballerState player,
        float anchorZ,
        Vector2 ballXZ,
        float attackDirX,
        TeamFormation formation)
    {
        float ballProj = ballXZ.X * attackDirX;
        bool inOwnHalf = ballProj <= 0f;
        bool inOwnThird = ballProj <= -(_pitch.HalfLength / 3f);
        bool hasNominalSlot = formation.TryGet(player.Id, out NominalSlot slot);
        float slotNormZ = hasNominalSlot ? slot.NormZ : anchorZ;
        if (inOwnHalf &&
            player.Role == TacticalRole.FullBack &&
            MathF.Abs(ballXZ.Y) >= 8f &&
            slotNormZ * ballXZ.Y < 0f)
        {
            float maxZ = inOwnThird ? 11.5f : 15.0f;
            if (hasNominalSlot && MathF.Abs(slot.NormZ) > 0.05f)
            {
                return slot.NormZ > 0f
                    ? Math.Clamp(anchorZ, 4.0f, maxZ)
                    : Math.Clamp(anchorZ, -maxZ, -4.0f);
            }
            return Math.Clamp(anchorZ, -maxZ, maxZ);
        }

        if (inOwnHalf &&
            player.Role == TacticalRole.CenterBack &&
            MathF.Abs(ballXZ.Y) >= 14.0f)
        {
            bool isBallSideCb = slotNormZ * ballXZ.Y >= 0f;
            if (isBallSideCb)
                return Math.Clamp(anchorZ, -10.0f, 10.0f);

            return ballXZ.Y > 0f
                ? Math.Clamp(anchorZ, -6.0f, 4.0f)
                : Math.Clamp(anchorZ, -4.0f, 6.0f);
        }

        return anchorZ;
    }

    private (int AdvancedFbId, float VacatedFlankSign) FindAdvancedFullBackFlank(
        IReadOnlyList<FootballerState> players,
        TeamId team,
        BallPossessionSnapshot possession,
        float attackDirX)
    {
        FootballerState? advancedFb = null;
        float bestProj = float.NegativeInfinity;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState candidate = players[i];
            if (candidate.Team != team || !candidate.IsActiveOnPitch || candidate.Role != TacticalRole.FullBack)
                continue;

            float proj = candidate.Position.X * attackDirX;
            bool isCarryingOrOverlapping = proj > 0f &&
                (possession.ControllingPlayerId == candidate.Id ||
                 (_assignments.TryGetValue(candidate.Id, out TeamJobAssignment duty) && duty.Job == TacticalJob.Overlap));
            if ((proj > 12.0f || isCarryingOrOverlapping) && proj > bestProj)
            {
                bestProj = proj;
                advancedFb = candidate;
            }
        }

        if (advancedFb is null)
            return (0, 0f);

        float fbRefZ = AnchorOf(advancedFb).Z;
        if (MathF.Abs(fbRefZ) < 1.0f) fbRefZ = advancedFb.Position.Z;
        return (advancedFb.Id, MathF.Sign(fbRefZ));
    }

    private Vector3 ApplyRestDefenceShift(
        FootballerState player,
        Vector3 anchor,
        float vacatedFlankSign)
    {
        float z = anchor.Z;
        if (player.Role == TacticalRole.FullBack && anchor.Z * vacatedFlankSign < 0f)
        {
            z = anchor.Z * 0.55f;
        }
        else if (player.Role == TacticalRole.CenterBack)
        {
            z = anchor.Z + 0.25f * vacatedFlankSign * 10.0f;
        }

        z = Math.Clamp(z, -_pitch.HalfWidth + 2.5f, _pitch.HalfWidth - 2.5f);
        return new Vector3(anchor.X, anchor.Y, z);
    }

    private static FootballerState? Find(IReadOnlyList<FootballerState> players, int playerId)
    {
        foreach (FootballerState player in players)
            if (player.Id == playerId) return player;
        return null;
    }
}
