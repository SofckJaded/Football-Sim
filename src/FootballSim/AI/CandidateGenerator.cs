using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Tactics;

namespace FootballSim.AI;

/// <summary>
/// Builds the utility candidate set for one decision: passes, carries, shots, presses, interceptions,
/// shape and job movements, each carrying a stable <see cref="CandidateKey"/>.
///
/// Split out of <c>TacticalUtilityAiController</c> in A1.1d.2 so candidate generation and the
/// selection/commitment policy can change independently. Candidate bodies are moved verbatim; the only
/// additions are the state this object now owns and the accessors the controller reads.
///
/// It owns the candidate buffer and the tackle cooldown because those are the only mutable state the
/// generation code touches. Everything else it needs (pitch, pass planner, communication) is supplied
/// once at construction. Selection, commitment and debug reporting stay with the controller.
/// </summary>
public sealed partial class CandidateGenerator : IAiStateResettable
{
    private readonly PitchDimensions _pitch;
    private readonly MatchCommunicationContext? _communication;
    private readonly PassPlanner _passPlanner;
    private readonly PassSuccessModel _passSuccess;
    // A8.2: the shallow continuation search. Owned here because it is the carrier's own examination of its
    // own pass options; it reads the same pass planner and success model the decision prices with.
    private readonly ShallowActionSearch _search;
    private readonly ReceptionValueModel _receptionValue;
    private readonly ReceptionPlanner _receptionPlanner;
    private readonly RunCandidateGenerator _runs;
    private readonly AiRuntimeConfig _ai;
    private readonly LocalPressureField _pressure = new();
    private readonly List<UtilityCandidate> _lastCandidates = new();

    // A7.3 reception plans of the most recent decision, indexed the same way the reception candidates
    // were added. Reused: a decision that is not a reception leaves the count at zero.
    private readonly CandidateKey[] _receptionKeys = new CandidateKey[ReceptionPlanner.MaxOptions];
    private readonly ReceptionPlan[] _receptionPlans = new ReceptionPlan[ReceptionPlanner.MaxOptions];
    private int _receptionPlanCount;

    // Pass-target pre-rank buffer (A4.1 bound): ids in descending rank order, plus their ranks. Reused
    // so a decision allocates nothing.
    private readonly int[] _passTargetIds = new int[PassTargetCapacity];
    private readonly float[] _passTargetRank = new float[PassTargetCapacity];
    private int _passTargetCount;

    // Refused candidates and why (A4.6). Reused, so a decision allocates nothing to explain itself.
    private readonly CandidateRejection[] _rejections = new CandidateRejection[MaxRejections];
    private int _rejectionCount;

    // A8.3: the switch opportunities the most recent decision recognized. Reused like the other buffers: a
    // decision with no far-side opportunity leaves the count at zero.
    private int _switchPreferencesApplied;
    private SwitchOpportunity _lastSwitchOpportunity;

    // A6.1: the defensive policy's answer for this decision. Reused like the other buffers.
    private readonly PressCandidate[] _defenceBuffer = new PressCandidate[PressPolicy.MaxCandidates];

    /// <summary>
    /// A8.1: one bounding contract the carrier was offering on a pass, before the decision is made. The
    /// proposal is remembered per receiver so the chosen candidate can publish exactly the contract it was
    /// priced with — the pass that won is the commitment, not every pass that was considered.
    /// </summary>
    private readonly record struct CombinationProposal(
        CombinationKind Kind,
        int ReceiverId,
        int ThirdPlayerId,
        Vector2 ReturnXZ,
        float ReturnRadiusMeters,
        int ExpectedArrivalTick,
        float Confidence01,
        bool IsTightWallPass = false,
        float BaitBonus = 0f);

    // A8.1: the combination proposals of the most recent decision, indexed by receiver id. Reused: a
    // decision with no combination offer leaves the count at zero.
    private readonly int[] _combinationMateIds = new int[PassTargetCapacity];
    private readonly CombinationProposal[] _combinationProposals = new CombinationProposal[PassTargetCapacity];
    private int _combinationProposalCount;

    private Vector2 _lastCarryDirection;
    private bool _hasLastCarryDirection;
    private float _tackleCooldown;
    private float _shotCooldown;
    private float _timeOnBall;
    private float _currentOffsideLineProjX;
    private bool _carrierUnderHeavyPressure;

    public CandidateGenerator(
        PitchDimensions pitch,
        MatchCommunicationContext? communication = null,
        AiRuntimeConfig? ai = null)
    {
        _pitch = pitch;
        _communication = communication;
        _ai = ai ?? AiRuntimeConfig.Default;
        _passPlanner = new PassPlanner(pitch);
        _passSuccess = new PassSuccessModel(_passPlanner);
        _search = new ShallowActionSearch(pitch, _passPlanner, _passSuccess);
        _receptionValue = new ReceptionValueModel(pitch);
        _receptionPlanner = new ReceptionPlanner(pitch);
        // A5.3: the runs this player adopts are announced on the match's own communication board (null
        // when there is no match communication: a probe or a unit test built without one).
        _runs = new RunCandidateGenerator(pitch, communication?.Runs);
    }

    /// <summary>
    /// The off-ball path set for the most recent decision (A5.1/A5.2), including the run this player has
    /// adopted. Diagnostics, tests and the A5.3 advertisement read it; nothing in the decision path does.
    /// </summary>
    public RunCandidateGenerator Runs => _runs;

    /// <summary>Candidates generated by the most recent call.</summary>
    public IReadOnlyList<UtilityCandidate> Candidates => _lastCandidates;

    /// <summary>Number of candidates generated by the most recent call.</summary>
    public int CandidateCount => _lastCandidates.Count;

    /// <summary>
    /// A9.3: cumulative generation work this player's decisions have done. Diagnostics and the perf
    /// evidence probe read it; nothing in the decision path does.
    /// </summary>
    public AiWorkStats Work { get; } = new();

    /// <summary>
    /// A9.3: cumulative trajectory work done by this player's reception planner (one estimate per planned
    /// first touch). Merged with <see cref="Work"/> by the engine for the match-level picture.
    /// </summary>
    public AiWorkStats ReceptionWork => _receptionPlanner.Work;

    /// <summary>
    /// A9.3: how many off-ball candidates the last decision's cap removed (0 when the configured
    /// <see cref="AiRuntimeConfig.MaxOffBallCandidates"/> did not bind). Diagnostics only.
    /// </summary>
    public int OffBallCandidatesTrimmed { get; private set; }

    /// <summary>
    /// How many candidates the most recent decision refused, with a reason (A4.6). Bounded by
    /// <see cref="MaxRejections"/>; a decision that refused nothing reports zero.
    /// </summary>
    public int RejectionCount => _rejectionCount;

    /// <summary>One refused candidate and why. <paramref name="index"/> must be below <see cref="RejectionCount"/>.</summary>
    public CandidateRejection GetRejection(int index) => _rejections[index];

    /// <summary>
    /// A8.3: pass candidates in the most recent decision that carried a recognized switch preference. This is
    /// the count of opportunities the carrier's own picture supported, not of passes chosen; diagnostics read it
    /// (the <c>--switches</c> probe), the decision path never does.
    /// </summary>
    public int SwitchPreferencesApplied => _switchPreferencesApplied;

    /// <summary>
    /// A8.3: the best recognized switch opportunity of the most recent decision (the one with the largest
    /// preference), or a default record when nothing was recognized. Diagnostics and tests only.
    /// </summary>
    public SwitchOpportunity LastSwitchOpportunity => _lastSwitchOpportunity;

    /// <summary>
    /// Local pressure window around this player's last on-ball decision (A2.4). Exposed so diagnostics
    /// and tests can see what the carry choice was actually reading.
    /// </summary>
    public LocalPressureField PressureField => _pressure;

    /// <summary>
    /// True during on-ball candidate generation when an opponent is within immediate tackle reach (2.4 m)
    /// or estimated to arrive within 0.45 s (ai79 1.5). Used to break stale carry commitment holds.
    /// </summary>
    public bool CarrierUnderImminentContact { get; private set; }

    /// <summary>
    /// True when at least two opponents crowd inside 2.6 m of the carrier (Batch 3): surrounded carriers
    /// drop hold-up/shield commitment immediately, whereas a lone trailing defender does not abort a shield.
    /// </summary>
    public bool CarrierSurrounded { get; private set; }

    /// <summary>
    /// ai88: true when the carrier is surrounded, or under imminent contact with a second visible opponent
    /// within 4.0 m who is already within 3.6 m or closing within 0.85 s. Rebalances <c>ShieldBall</c>
    /// hold-up and breaks shield commitment against open release passes without changing single-defender
    /// <c>ManOn</c> behavior.
    /// </summary>
    public bool CarrierUnderDoublePress { get; private set; }

    /// <summary>Seconds the current player has been on the ball; set by the controller each decision.</summary>
    public float TimeOnBall { set => _timeOnBall = value; }

    /// <summary>Seconds remaining before this player may request another tackle.</summary>
    public float TackleCooldown => _tackleCooldown;

    /// <summary>Drops the previous decision candidate set. Called once per decision.</summary>
    /// <remarks>
    /// The pass-target pre-rank is dropped with it (M1): <see cref="WasOfferedAsPassTarget"/> answers a
    /// question about *this* decision, so a decision that built no pass set — the carrier is not yet
    /// ready to release the ball — must not inherit the previous passage's buffer and filter the recycle
    /// options with it. Reset here rather than only in the ranking pass, which the early-possession path
    /// skips.
    /// </remarks>
    public void Clear()
    {
        _lastCandidates.Clear();
        _rejectionCount = 0;
        _passTargetCount = 0;
        _receptionPlanCount = 0;
        _combinationProposalCount = 0;
        _switchPreferencesApplied = 0;
        _lastSwitchOpportunity = default;
        CarrierUnderImminentContact = false;
        CarrierSurrounded = false;
        CarrierUnderDoublePress = false;
        _carrierUnderHeavyPressure = false;
    }

    /// <summary>
    /// Advances the timers this object owns. Called once per live tick, not once per decision (L7): the
    /// tackle cooldown is a reaction timer, and slowing the utility cadence must not slow it down.
    /// </summary>
    public void TickTimers(float dt)
    {
        _tackleCooldown = MathF.Max(0f, _tackleCooldown - dt);
        // A9.6d: the shot recovery is a reaction timer too (L7: it ticks every live tick, not per decision).
        _shotCooldown = MathF.Max(0f, _shotCooldown - dt);
    }

    /// <summary>
    /// Refunds the tackle cooldown when execution rejected a single-tick tackle request before a duel
    /// occurred (out of reach, facing away, ball too high, or in recovery).
    /// </summary>
    public void RefundTackleCooldown()
    {
        _tackleCooldown = MathF.Min(_tackleCooldown, 0.12f);
    }

    /// <summary>
    /// Drops the candidate set and the tackle cooldown (A1.5). The cooldown is passage-of-play state: a
    /// player who had just tackled may challenge again from a restart, and a cooldown that leaked across
    /// a stoppage would make a defender passive for a reason nobody could see in the log.
    /// </summary>
    public void ResetForPhase(AiResetReason reason)
    {
        _lastCandidates.Clear();
        _passTargetCount = 0;
        _receptionPlanCount = 0;
        _combinationProposalCount = 0;
        _switchPreferencesApplied = 0;
        _lastSwitchOpportunity = default;
        _tackleCooldown = 0f;
        _shotCooldown = 0f;
        _timeOnBall = 0f;
        _hasLastCarryDirection = false;
        _lastCarryDirection = Vector2.Zero;
        CarrierUnderImminentContact = false;
        CarrierSurrounded = false;
        CarrierUnderDoublePress = false;
        _carrierUnderHeavyPressure = false;
        // A run chosen before a restart attacks a passage of play that has ended (A1.5/A5.2).
        _runs.Reset();
    }

    /// <summary>
    /// Tells the run generator what this decision actually chose (A5.2), and raises the claim that keeps a
    /// promised runner committed (A5.3).
    /// </summary>
    public void NoteDecision(in FootballerObservation obs, in CandidateKey key, bool requestedTackle = false)
    {
        // Arm tackle cooldown only when the selected command actually requested a tackle.
        if (requestedTackle)
            _tackleCooldown = TackleCooldownSeconds;

        // A9.6d: a shot is a one-off act, and the body needs a moment before the next strike — otherwise the
        // rebound of a parry (which comes straight back at the shooter) was shot again from a worse angle.
        if (key.Kind == CandidateKind.Shot)
            _shotCooldown = ShotRecoverySeconds;

        _runs.NoteSelected(obs, key);

        // A pass into an advertised region is a promise in the other direction: the runner has announced
        // he will be there, the carrier has played the ball to that region, and the runner holds it until
        // the ball has had time to arrive. Raised once per selection from the region's own meeting tick, so
        // it is a statement about a ball rather than a per-tick re-issue.
        //
        // Every delivery aimed at an announced region claims it (A5.5b), not just the ground pass: a cross,
        // a driven ball and a cutback are all promises to a runner, and a runner who dropped his run because
        // only the ground variant could claim would not be there for the ball that was actually played.
        if (key.Kind == CandidateKind.Pass && key.TargetPlayerId > 0 &&
            IsDeliveredToRun(key.TargetTag) &&
            _communication is not null &&
            _communication.Runs.TryGetAdvertisement(obs.SelfTeam, key.TargetPlayerId, obs.Tick, out RunAdvertisement advert))
        {
            _communication.Runs.Claim(obs.SelfTeam, key.TargetPlayerId, obs.SelfId, advert.MeetTick, obs.Tick);
        }

        // A8.1: the pass the carrier actually chose is the contract he commits to. Only a winning
        // combination pass publishes — a pass that merely carried the initiation preference does not, and a
        // re-decided identical pass is suppressed by the board rather than restarting its delay.
        if (!_ai.EnableCombinations) return;

        // AUD-P3: a ToSpace ball is delivered into grass ahead of the receiver, not to the feet/region the
        // contract's return was timed from — the receiver cannot meet a one-two's return moment from a
        // sprint onto a ball he has not reached yet. The space candidate therefore never publishes a
        // contract, even when a proposal was formed for the same receiver by the fullest pass set. (The
        // receiver-side abandonment below still runs: choosing the space ball over the contract ends it.)
        bool publishesContract = !string.Equals(key.TargetTag, SpacePassTag, StringComparison.Ordinal) &&
                                 !string.Equals(key.TargetTag, LobbedSpacePassTag, StringComparison.Ordinal);
        if (publishesContract && key.Kind == CandidateKind.Pass && key.TargetPlayerId > 0 &&
            TryGetCombinationProposal(key.TargetPlayerId, out CombinationProposal proposal) &&
            _communication is not null)
        {
            _communication.Combinations.Publish(
                proposal.Kind, obs.SelfTeam, obs.SelfId, proposal.ReceiverId, proposal.ThirdPlayerId,
                proposal.ReturnXZ, proposal.ReturnRadiusMeters, proposal.ExpectedArrivalTick,
                proposal.Confidence01, obs.Tick,
                tightWallPass: proposal.IsTightWallPass);
        }

        // A8.1 receiver-side: the chosen action either honours the contract or visibly ends it. The
        // continuation itself is attributed by the execution contacts (CombinationCoordinator.ApplyContacts);
        // this only abandons a move the receiver has declined by playing the ball elsewhere.
        if (obs.Combination.IsReceiver && key.Kind == CandidateKind.Pass &&
            key.TargetPlayerId != obs.Combination.ContinuationTargetId)
        {
            AbandonCombination(obs, CombinationEndReason.AbandonedByReceiver);
        }
    }

    /// <summary>True when this candidate tag names a ball played into a team-mate's announced region.</summary>
    /// <remarks>
    /// The raised alternative belongs here (M2). It is aimed at the advertisement's meeting point when the
    /// team has heard one — the same promise a cross or a driven ball makes — and it has the longest flight
    /// of any delivery, so leaving it out meant a lofted ball could land in a region whose announcement had
    /// already been withdrawn because nothing had claimed it.
    /// </remarks>
    private static bool IsDeliveredToRun(string? tag) =>
        string.Equals(tag, RunPassTag, StringComparison.Ordinal) ||
        string.Equals(tag, CrossPassTag, StringComparison.Ordinal) ||
        string.Equals(tag, DrivenPassTag, StringComparison.Ordinal) ||
        string.Equals(tag, CutbackPassTag, StringComparison.Ordinal) ||
        string.Equals(tag, LoftedPassTag, StringComparison.Ordinal);

    /// <summary>
    /// Generates the carrier's candidate set for one decision (A4.1).
    ///
    /// The set is an explicit list of named actions — shot, passes to feet, passes into a run region,
    /// raised alternatives where the ground lane is physically blocked, recycle/keeper support, carry,
    /// take-on, shield and clearance — appended by one builder each. Every candidate carries a stable
    /// <see cref="CandidateKey"/> so commitment and tracing can tell them apart, and the finished set is
    /// bounded by configuration rather than by how many teammates happen to be visible.
    /// </summary>
    public void GenerateOnBallCandidates(in FootballerObservation obs, Vector3 oppGoalCenter, float offsideLineProjX)
    {
        _currentOffsideLineProjX = offsideLineProjX;
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 goalXZ = new(oppGoalCenter.X, oppGoalCenter.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        float distToGoal = Vector2.Distance(selfXZ, goalXZ);
        float myAttackProjX = obs.SelfPosition.X * obs.AttackingDirectionX;
        bool inFinalThird = myAttackProjX > CarryFinalThirdProjX;

        float nearestOppDist = NearestOpponent(obs, selfXZ, out Vector2 nearestOppXZ);

        // AIB-01 / ai79 1.1: build the local pressure window once per decision, and read opponent arrival at
        // selfXZ directly via EstimateNearestOpponentArrival so a carrier near a touchline never reads -1f
        // from a snapped boundary cell.
        _pressure.TryBuild(obs, selfXZ, _pitch);
        float opponentArrivalSeconds = LocalPressureField.EstimateNearestOpponentArrival(obs, selfXZ);
        // The static ring stays as the "a body is on him" floor; the arrival clause is the fix: a presser
        // closing from 5 m is an emergency 0.4 s before the old ring would ever see him.
        bool underHeavyPressure = nearestOppDist < EmergencyPassStaticMeters ||
                                  (opponentArrivalSeconds >= 0f &&
                                   opponentArrivalSeconds < EmergencyPassArrivalSeconds);
        _carrierUnderHeavyPressure = underHeavyPressure;
        CarrierUnderImminentContact = nearestOppDist <= 2.25f ||
                                      (opponentArrivalSeconds >= 0f && opponentArrivalSeconds <= 0.45f);
        CarrierSurrounded = CountOpponentsWithin(obs, selfXZ, 2.6f) >= 2;
        CarrierUnderDoublePress = CarrierSurrounded ||
                                  (CarrierUnderImminentContact && IsCarrierUnderDoublePress(obs, selfXZ));

        AddShotCandidate(obs, distToGoal, oppGoalCenter);
        AddPassCandidates(obs, ballXZ, selfXZ, offsideLineProjX, underHeavyPressure);
        AddCrossCandidate(obs, ballXZ, selfXZ);
        AddCutbackCandidate(obs, ballXZ, selfXZ);
        AddDrivenCandidate(obs, ballXZ);
        AddRecycleCandidates(obs, ballXZ, myAttackProjX);
        CarryChoice carry = ChooseCarry(
            obs, selfXZ, ballXZ, goalXZ, oppGoalCenter, inFinalThird, nearestOppDist, opponentArrivalSeconds);
        AddCarryCandidate(carry, nearestOppDist);
        AddDribbleCandidate(obs, selfXZ, goalXZ, carry, nearestOppXZ, nearestOppDist, opponentArrivalSeconds);
        AddShieldCandidate(obs, selfXZ, nearestOppXZ, nearestOppDist);
        AddClearanceCandidate(obs, selfXZ, myAttackProjX, nearestOppXZ, nearestOppDist);
        // A8.1: the receiver's continuation is judged against the full priced action set, before the carrier
        // cap trims it — a continuation that was priced but lost the cap is still a promise the team holds.
        CheckCombinationContinuation(obs, offsideLineProjX);
        TrimToCarrierCap();
    }

    /// <summary>
    /// Action: strike at the opponent goal, on the same value scale as a pass (A4.4):
    /// <c>conversion × GoalValue − (1 − conversion) × ShotMissCost</c>, with the conversion curve documented
    /// in <see cref="ActionValueScale.ShotConversion"/>. The old guaranteed close-range bonus is gone: a
    /// shot now has to beat a team-mate in a better position, which is the A4.4 condition for removing it.
    ///
    /// AIB-05: the finish is chosen from three goal targets (near post, centre, far post) and the keeper is
    /// not an outfield lane blocker — the old code charged the keeper's body against the lane on top of the
    /// chance the conversion curve already prices, so an open central goal was worth less than a covered
    /// corner and a clear in-box chance lost to a 96 % backward recycle.
    ///
    /// AIB-07a (audit 2026-11-23, finding 1): keeping the keeper out of the <i>outfield lane</i> left the
    /// three targets scoring exactly the same whenever that lane was equally clear, so strict <c>&gt;</c>
    /// always kept index 0 = <c>-cornerZ</c> and the shot went straight at the side the keeper was covering
    /// (audit images 1–2). Each target now also pays one keeper-coverage term — the share of the target the
    /// keeper's believed lateral reach covers over the ball's flight (<see
    /// cref="ActionValueScale.KeeperCoveragePenalty"/>). It is a single term, not a second save model, and it
    /// is an expected-value reduction: it lands inside <c>bestShotValue</c>, i.e. the candidate's
    /// <see cref="ValueTerms.Gain"/>, so the trace still satisfies <c>utility = gain + preference</c> exactly
    /// (probability 1, loss 0). The keeper is read from perception only — believed position, its uncertainty
    /// and the scouted sprint band; his velocity is deliberately not read as a dive intent.
    /// </summary>
    private void AddShotCandidate(in FootballerObservation obs, float distToGoal, Vector3 oppGoalCenter)
    {
        if (distToGoal >= ActionValueScale.ShotRangeMeters) return;
        // A9.6d / ai89 Phase 2 / ai91 Phase 1.3: allow quick close-range rebound strikes inside 12 m
        // (~0.15 s lockout) so 6-yard scrambles don't stall on cooldown while still preventing zero-tick double-strikes.
        float effectiveShotCooldown = distToGoal <= 12.0f
            ? _shotCooldown - ShotRecoverySeconds * 0.72f
            : _shotCooldown;
        if (effectiveShotCooldown > 0f) return;

        PlayerTendencies tendencies = obs.SelfTendencies;
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);

        EvaluateBestShotTarget(obs, selfXZ, distToGoal, oppGoalCenter, out Vector3 shotTarget, out float bestShotValue);

        // L9: SafeNormalize, not a raw Normalize — a shooter standing exactly on the aim point would otherwise
        // put a NaN direction into the command (measure-zero, but every other aim in this file is guarded).
        Vector2 shotDir2D = SimMath.SafeNormalize(
            new Vector2(shotTarget.X - obs.SelfPosition.X, shotTarget.Z - obs.SelfPosition.Z),
            new Vector2(obs.AttackingDirectionX, 0f));

        // Shooting appetite: a striker (0.85) pulls the trigger where a defender (0.20) lays it off.
        float shotPreference = (tendencies.ShootingAppetite01 - PlayerTendencyBaselines.ShootingAppetite) * 0.40f;
        // ai89 Phase 2: inside 11.5 m of goal, never penalise low-appetite roles for finishing high-percentage
        // chances or open-net rebounds.
        if (distToGoal <= 11.5f && shotPreference < 0f)
            shotPreference = 0f;
        // Risk tolerance: the more risk-tolerant player takes on the low-percentage shot from range.
        if (distToGoal > 17.0f)
            shotPreference += (tendencies.RiskTolerance01 - PlayerTendencyBaselines.RiskTolerance) * 0.30f;
        float shotUtility = bestShotValue + shotPreference;

        var shotCmd = new FootballerCommand(
            shotDir2D, shotDir2D, false, false, false, false, false, Vector3.Zero,
            KickIntentType.Shot,
            new Vector3(shotDir2D.X, 0f, shotDir2D.Y),
            // A9.6d: a placed shot band that stays under the bar. Execution's ShotTargetHeight puts the old
            // 0.80-0.90 band at 2.69-3.10 m against a 2.44 m bar, so every AI shot was at the top edge or over.
            ActionValueScale.ShotPowerForDistance(distToGoal),
            0f);

        _lastCandidates.Add(new UtilityCandidate("ShootAtGoal", shotUtility, shotCmd)
        {
            TargetXZ = shotTarget,
            Key = new CandidateKey(CandidateKind.Shot, TargetTag: "goal"),
            // AIB-07a: the keeper-coverage reduction is inside the gain (it is an expected-value reduction),
            // so the trace stays utility = gain + preference exactly.
            Terms = new ValueTerms(1f, bestShotValue, 0f, shotPreference)
        });
    }

    /// <summary>
    /// Evaluates the three goal targets (far post, centre, near post) from <paramref name="shooterXZ"/> with
    /// outfield-only lane clearance and perception-only goalkeeper depth/lateral coverage (AIB-07a, ai89 Phase 2).
    /// Shared by <see cref="AddShotCandidate"/> and first-time rebound shots in <see cref="AddReceptionCandidates"/>.
    /// </summary>
    private void EvaluateBestShotTarget(
        in FootballerObservation obs,
        Vector2 shooterXZ,
        float distToGoal,
        Vector3 oppGoalCenter,
        out Vector3 shotTarget,
        out float bestShotValue)
    {
        float goalMouthAngle = GoalMouthAngleDegrees(shooterXZ, oppGoalCenter);

        // AIB-07a / ai89 Phase 2: find the one perceived goalkeeper nearest to the goal centre (lowest player id
        // on tie). Only treat the keeper as covering the goal if he is goal-side of the shooter and within 9 m
        // of the goal centre; if a perceived keeper is clearly stranded out of position, grant open-goal value.
        bool anyKeeperSeen = false;
        bool keeperCoveringGoal = false;
        int keeperId = int.MaxValue;
        float keeperZ = 0f;
        float keeperReach = 0f;
        float nearestKeeperGoalDistance = float.PositiveInfinity;
        Vector2 goalCentreXZ = new(oppGoalCenter.X, oppGoalCenter.Z);
        float shooterGoalDepth = (oppGoalCenter.X - shooterXZ.X) * obs.AttackingDirectionX;

        for (int index = 0; index < obs.VisiblePlayers.Count; index++)
        {
            PerceivedEntity entity = obs.VisiblePlayers[index];
            if (entity.Team == obs.SelfTeam) continue;
            if (entity.Role != TacticalRole.Goalkeeper) continue;

            Vector2 keeperXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            float goalDistance = Vector2.Distance(keeperXZ, goalCentreXZ);
            if (anyKeeperSeen && (goalDistance > nearestKeeperGoalDistance ||
                                  (goalDistance == nearestKeeperGoalDistance && entity.PlayerId > keeperId)))
            {
                continue;
            }

            anyKeeperSeen = true;
            keeperId = entity.PlayerId;
            nearestKeeperGoalDistance = goalDistance;
            keeperZ = keeperXZ.Y;

            float keeperGoalDepth = (oppGoalCenter.X - keeperXZ.X) * obs.AttackingDirectionX;
            bool isGoalSide = keeperGoalDepth <= shooterGoalDepth + 1.0f;
            keeperCoveringGoal = isGoalSide && goalDistance <= 9.0f;

            float flightSeconds = distToGoal / ActionValueScale.KeeperShotTravelMetersPerSecond;
            float lateralReach = MathF.Min(
                entity.Capability.MaxSprintSpeed * ActionValueScale.KeeperLateralDiveShare * flightSeconds,
                ActionValueScale.KeeperLateralDiveMaxMeters);
            float uncertainty = MathF.Max(0f, entity.PositionUncertaintyMeters);
            keeperReach = lateralReach + MathF.Min(uncertainty, ActionValueScale.KeeperUncertaintyCapMeters);
        }

        bool keeperStrandedWide = anyKeeperSeen && MathF.Abs(keeperZ) > _pitch.HalfGoalWidth + 4.5f;

        float cornerZ = _pitch.HalfGoalWidth - ShotCornerInsetMeters;
        float farPostZ = shooterXZ.Y >= 0f ? -cornerZ : cornerZ;
        bestShotValue = float.NegativeInfinity;
        shotTarget = new Vector3(oppGoalCenter.X, 1.0f, 0f);
        for (int index = 0; index < 3; index++)
        {
            float targetZ = index switch { 0 => farPostZ, 1 => 0f, _ => -farPostZ };
            Vector3 target = new(oppGoalCenter.X, 1.0f, targetZ);
            float laneClearance = EvaluateShotLaneClearance(
                shooterXZ, new Vector2(target.X, target.Z), obs.VisiblePlayers, obs.SelfTeam);

            float coverage = keeperCoveringGoal ? KeeperCoverage01(targetZ, keeperZ, keeperReach) : 0f;
            bool openGoal = anyKeeperSeen && (!keeperCoveringGoal || (keeperStrandedWide && coverage <= 0f));

            float value = openGoal
                ? ActionValueScale.OpenGoalShotValue(distToGoal, laneClearance, goalMouthAngle)
                : ActionValueScale.ShotValue(distToGoal, laneClearance, goalMouthAngle);
            if (!openGoal && keeperCoveringGoal)
                value -= ActionValueScale.KeeperCoveragePenalty * coverage;

            if (value > bestShotValue)
            {
                bestShotValue = value;
                shotTarget = target;
            }
        }
    }

    /// <summary>
    /// AIB-07a: share of one goal target the keeper's believed reach covers, 0–1. A target inside the reach
    /// is fully covered (1); outside it coverage falls linearly to 0 over
    /// <see cref="ActionValueScale.KeeperCoverageFalloffMeters"/>. Deterministic, allocation-free, and used
    /// only to order the three goal targets in <see cref="AddShotCandidate"/>.
    /// </summary>
    private static float KeeperCoverage01(float targetZ, float keeperZ, float keeperReach)
    {
        float gap = MathF.Abs(targetZ - keeperZ) - keeperReach;
        if (gap <= 0f) return 1f;
        return Math.Clamp(1f - gap / ActionValueScale.KeeperCoverageFalloffMeters, 0f, 1f);
    }

    /// <summary>
    /// A9.6d: the angle the goal mouth subtends at the shooter, in degrees. Uses the pitch's real goal width,
    /// so a sliver of goal from the byline is the same number the physics and the rules see.
    /// </summary>
    private float GoalMouthAngleDegrees(Vector2 selfXZ, Vector3 oppGoalCenter)
    {
        Vector2 toNearPost = new Vector2(oppGoalCenter.X, _pitch.HalfGoalWidth) - selfXZ;
        Vector2 toFarPost = new Vector2(oppGoalCenter.X, -_pitch.HalfGoalWidth) - selfXZ;
        if (toNearPost.LengthSquared() < 1e-6f || toFarPost.LengthSquared() < 1e-6f) return 180f;

        float cosine = Math.Clamp(
            Vector2.Dot(Vector2.Normalize(toNearPost), Vector2.Normalize(toFarPost)), -1f, 1f);
        return MathF.Acos(cosine) * (180f / MathF.PI);
    }

}
