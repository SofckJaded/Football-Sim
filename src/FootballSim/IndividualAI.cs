using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Tactics;

namespace FootballSim.AI;

public readonly record struct UtilityCandidate(
    string ActionName,
    float UtilityScore,
    FootballerCommand Command
)
{
    /// <summary>
    /// Target point the action is trying to reach, when it has one. For movement candidates it is where the
    /// body was sent; for pass candidates it is the meeting point the planner actually aimed at (the lead or
    /// the announced run region, not necessarily the receiver's current position). Exposed so behaviour
    /// fields (discipline, freedom), tests and the read-only debug overlay can check where the AI is going
    /// and what it aimed at, not just which direction it faces (audit F18; debug overlay).
    /// </summary>
    public Vector3? TargetXZ { get; init; }

    /// <summary>
    /// Stable identity of this candidate: kind + target + variant (A1.1c). <see cref="ActionName"/> is a
    /// label for humans and may change; this is what commitment, tracing and deduplication compare.
    /// Defaults to <see cref="CandidateKey.None"/> for a candidate built without one.
    /// </summary>
    public CandidateKey Key { get; init; }

    /// <summary>Text form of <see cref="Key"/>, falling back to the action name when no key was set.</summary>
    public string Identity => Key.IsNone ? ActionName : Key.Describe();

    /// <summary>
    /// The four terms the score was built from (A4.6), so a trace or the inspector can explain the
    /// decision instead of only reporting its total. <see cref="ValueTerms.IsPresent"/> is false for a
    /// candidate built without one.
    /// </summary>
    public ValueTerms Terms { get; init; } = ValueTerms.None;
}


public sealed class TacticalUtilityAiController : IFootballerController, IAiStateResettable
{
    private readonly PitchDimensions _pitch;
    private readonly MatchCommunicationContext? _communication;
    private readonly CandidateGenerator _generator;
    private readonly AiRuntimeConfig _ai;
    private readonly AiScheduler _scheduler;
    private readonly IntentExecutor _executor = new();
    private readonly ulong _decisionSeed;
    private int _decisionsComputed;
    private string _committedActionName = "Idle";
    private CandidateKey _committedKey;
    private float _commitmentTimer;
    private float _timeOnBall;
    /// <summary>
    /// A9.3 part 2: a preformatted summary for the rare paths (no decision yet, a phase reset, a
    /// set-piece restart). Null on the ordinary path, where the getter formats the summary lazily from
    /// the three fields below instead of allocating a string on every decision.
    /// </summary>
    private string? _debugSummaryOverride = "Uninitialized";
    private string _debugActionName = "Idle";
    private TacticalJob _debugJob;
    private float _debugUtility;
    private UtilityCandidate _lastSelected = new("Idle", 0f, FootballerCommand.Idle) { Key = CandidateKey.None };
    private UtilityCandidate? _lastRunnerUp;
    private int _lastCandidateCount;
    public TacticalUtilityAiController(
        PitchDimensions pitch,
        MatchCommunicationContext? communication = null,
        AiRuntimeConfig? ai = null,
        ulong decisionSeed = 0UL)
    {
        _pitch = pitch;
        _communication = communication;
        _generator = new CandidateGenerator(pitch, communication, ai);
        _ai = ai ?? AiRuntimeConfig.Default;
        _scheduler = new AiScheduler(_ai);
        _decisionSeed = decisionSeed;
    }

    public ControllerSourceType SourceType => ControllerSourceType.AI;
    public IReadOnlyList<UtilityCandidate> LastCandidates => _generator.Candidates;

    /// <summary>
    /// The candidate this controller actually chose on its last decision, including the commitment
    /// bonus that was applied to it. Diagnostics read this instead of re-deriving the winner from
    /// <see cref="LastCandidates"/>, which would report the raw table and miss every committed holding.
    /// </summary>
    public UtilityCandidate LastSelected => _lastSelected;

    /// <summary>Best candidate that did not win, after the same bonus was applied.</summary>
    public UtilityCandidate? LastRunnerUp => _lastRunnerUp;

    /// <summary>
    /// A7.5: true when this decision's evaluation error changed which candidate scored highest — the player
    /// misread the value of what he was choosing between. Diagnostics for the trace and the cognitive probe;
    /// false whenever the error is zero (full stamina, reference composure, or the feature switched off).
    /// </summary>
    public bool LastEvaluationChangedChoice { get; private set; }

    /// <summary>A7.5: the action that would have scored highest with no evaluation error (diagnostics).</summary>
    public string LastRawBestActionName { get; private set; } = "none";

    /// <summary>
    /// A7.5: how many decisions this controller has made in which the evaluation error changed which
    /// candidate scored highest. A match-level diagnostic for the cognitive probe; the decision path never
    /// reads it.
    /// </summary>
    public int EvaluationChangedDecisions => _evaluationChangedDecisions;

    private int _evaluationChangedDecisions;

    /// <summary>Number of candidates generated on the last decision.</summary>
    public int LastCandidateCount => _lastCandidateCount;

    /// <summary>
    /// Candidates the last decision refused, with a reason (A4.6). Bounded, allocated once, and only read by
    /// the trace and the inspector — the decision path never consults it.
    /// </summary>
    public int RejectionCount => _generator.RejectionCount;

    /// <summary>One refused candidate from the last decision; <paramref name="index"/> below <see cref="RejectionCount"/>.</summary>
    public CandidateRejection GetRejection(int index) => _generator.GetRejection(index);

    /// <summary>
    /// A8.3: pass candidates in the last decision that carried a recognized switch preference. A match-level
    /// diagnostic for the <c>--switches</c> probe; the decision path never reads it.
    /// </summary>
    public int SwitchPreferencesApplied => _generator.SwitchPreferencesApplied;

    /// <summary>
    /// A8.3: the best switch opportunity the last decision recognized, or a default record. Diagnostics and
    /// tests; a decision that recognized nothing reports <see cref="SwitchOpportunity.IsRecognized"/> false.
    /// </summary>
    public SwitchOpportunity LastSwitchOpportunity => _generator.LastSwitchOpportunity;

    /// <summary>
    /// Seconds left on the current commitment window. Exposed so configuration can be proven to reach
    /// the decision path: immediately after a decision that changed action, this equals the configured
    /// job or reaction window exactly.
    /// </summary>
    public float CommitmentRemainingSeconds => _commitmentTimer;

    /// <summary>Name of the action currently held by commitment, or "Idle" before the first decision.</summary>
    public string CommittedActionName => _committedActionName;

    /// <summary>
    /// Stable identity currently held by commitment (A1.1c). <see cref="CommittedActionName"/> is its
    /// human-readable label; this is what the controller actually compares.
    /// </summary>
    public CandidateKey CommittedKey => _committedKey;

    public AiRuntimeConfig RuntimeConfig => _ai;

    /// <summary>
    /// The local pressure window this player last decided with (A2.4/A2.6). Diagnostics and the
    /// inspector overlays read it; nothing in the match consumes it.
    /// </summary>
    public LocalPressureField PressureField => _generator.PressureField;

    /// <summary>
    /// This player's off-ball path set and adopted run (A5.1/A5.2). Diagnostics and tests read it; A5.3
    /// publishes the adopted intent to the team's board.
    /// </summary>
    public RunCandidateGenerator Runs => _generator.Runs;

    /// <summary>
    /// A9.3 part 2: the one-line decision summary the inspector and the probes read. Formatted on demand —
    /// the decision path only stores the three values — so ~20 decisions per tick no longer allocate a
    /// string that nothing reads. The rare paths keep their preformatted text verbatim.
    /// </summary>
    public string GetDebugSummary() =>
        _debugSummaryOverride ?? $"{_debugActionName} [{_debugJob}] (U={_debugUtility:F2})";

    /// <summary>
    /// A9.3: cumulative candidate-generation work this controller has done (carrier and off-ball
    /// decisions, the generated/kept counts, shallow-search branches). Diagnostics only.
    /// </summary>
    public AiWorkStats CandidateWork => _generator.Work;

    /// <summary>
    /// A9.3: cumulative trajectory work this controller's reception planner has done. Diagnostics only.
    /// </summary>
    public AiWorkStats ReceptionWork => _generator.ReceptionWork;

    /// <summary>
    /// Drops the commitment and the time-on-ball accumulation (A1.5).
    ///
    /// A committed action is a guess that the situation will last; a restart is the authoritative
    /// statement that it did not. Keeping the commitment would make the first decision after a stoppage
    /// defend a position chosen for a passage of play that has ended.
    /// </summary>
    public void ResetForPhase(AiResetReason reason)
    {
        _committedActionName = "Idle";
        _committedKey = CandidateKey.None;
        _commitmentTimer = 0f;
        _timeOnBall = 0f;
        _lastSelected = new UtilityCandidate("Idle", 0f, FootballerCommand.Idle) { Key = CandidateKey.None };
        _lastRunnerUp = null;
        _lastCandidateCount = 0;
        // A7.3: a plan is about one arriving ball; a restart means that ball is history.
        LastReceptionPlan = ReceptionPlan.None;
        _generator.ResetForPhase(reason);
        _executor.Clear();
        _debugSummaryOverride = $"Reset ({reason})";
        LastResetReason = reason;
    }

    /// <summary>Remaining standing-tackle cooldown seconds owned by this controller's generator.</summary>
    public float TackleCooldown => _generator.TackleCooldown;

    /// <summary>
    /// Refunds the tackle cooldown when execution rejected a single-tick tackle request before a duel
    /// occurred (out of reach, facing away, ball too high, or in recovery). Real missed lunges
    /// (<see cref="ContactRejectionReason.TackleMissed"/>) and executed tackles keep the full cooldown.
    /// </summary>
    public void AcknowledgeContactAttempt(in BallContactAttempt attempt)
    {
        if (!attempt.WantedTackle || attempt.Executed) return;
        if (attempt.Reason is ContactRejectionReason.OutOfReach
            or ContactRejectionReason.FacingAway
            or ContactRejectionReason.BallTooHigh
            or ContactRejectionReason.InRecovery)
        {
            _generator.RefundTackleCooldown();
        }
    }

    /// <summary>
    /// Why this controller was last reset, or null if it never has been (A1.5). Diagnostics only: the
    /// engine re-decides on the very next tick, so a caller cannot infer a reset from the live state.
    /// </summary>
    public AiResetReason? LastResetReason { get; private set; }

    public FootballerCommand Decide(in FootballerObservation obs, float dt)
    {
        // Cadence is not a timer: the commitment window and the tackle cooldown advance on every live
        // tick, whether or not this tick re-scores candidates (A1.2).
        _commitmentTimer = MathF.Max(0f, _commitmentTimer - dt);
        _generator.TickTimers(dt);

        Vector3 oppGoalCenter = new(obs.AttackingDirectionX * _pitch.HalfLength, 0f, 0f);
        Vector3 ownGoalCenter = new(-obs.AttackingDirectionX * _pitch.HalfLength, 0f, 0f);

        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        Vector2 ballVelXZ = new(obs.PerceivedBallVelocity.X, obs.PerceivedBallVelocity.Z);
        float distToBall = Vector2.Distance(selfXZ, ballXZ);

        // A7.3: a ball above torso height is not "on the ball" — execution would refuse every kick for it
        // as BallTooHigh. Recognising the height here is what sends the receiver of a dropping pass into
        // the receiving branch (which plans the meeting) instead of asking for kicks it cannot execute.
        // The gate is the execution layer's own contact rule, not a second reach number.
        //
        // AUD-08: resolved before the restart branch because that branch stores an intent too, and the
        // on-ball state is what makes a cached intent ineligible once possession has changed.
        bool ballAtFeetHeight = BallContactRules.IsHeightReachable(
            obs.PerceivedBallPosition.Y, obs.SelfPosition.Y,
            BallContactRules.MaxContactHeight(
                keeperHandling: false, jumpingOrHeading: false, obs.SelfAttributes.HeightMeters));
        bool anotherControlsBall = obs.BallControlState is BallControlState.Controlled or BallControlState.KeeperHeld
                                   && obs.BallControllingPlayerId is int ballOwnerId
                                   && ballOwnerId != obs.SelfId;
        bool selfControlsBall = obs.BallControlState == BallControlState.Controlled
                                && obs.BallControllingPlayerId == obs.SelfId;
        bool onBall = !anotherControlsBall
                      && distToBall <= obs.SelfAttributes.ReachRadius * 1.35f
                      && obs.AvailableToKick
                      && ballAtFeetHeight;

        if (obs.IsSetPieceTaker && distToBall < 6.0f)
        {
            var restartCmd = EvaluateSetPieceRestart(obs, oppGoalCenter);
            _debugSummaryOverride = $"SetPieceRestart ({obs.CurrentMatchPhase})";
            // A restart taker has exactly one thing to do, but the trace still has to be able to name
            // it. Until the A4 pass audit this path left the *previous* decision — or, after a reset,
            // the zero value of the field — as LastSelected, so the recorder published a stale utility
            // (and a fabricated p = 0 decomposition) for the restart.
            _lastSelected = new UtilityCandidate("SetPieceRestart", 0f, restartCmd) { Key = CandidateKey.None };
            _lastRunnerUp = null;
            _lastCandidateCount = 0;
            StoreIntent(obs.Tick, CandidateKey.None, "SetPieceRestart", restartCmd, isJob: false,
                onBallAtDecision: onBall);
            // A restart is not the passage of play the run was chosen for: drop any adopted run.
            _generator.NoteDecision(obs, CandidateKey.None);
            return restartCmd;
        }

        // A teammate is genuinely carrying the ball (authoritative control, not mere proximity).
        // Audit F10: the old test was "a teammate is within 1.85 m and the ball is slow", which
        // also matched a defender standing next to a loose ball.
        bool teammateHasControl = obs.BallControlState is BallControlState.Controlled or BallControlState.KeeperHeld
                                  && obs.PossessingTeam == obs.SelfTeam
                                  && obs.BallControllingPlayerId is int controllingId
                                  && controllingId != obs.SelfId;

        // Only the receiving branch of the off-ball candidate set reads this (a press target comes from the
        // press model), so the defending fallback is the ball's own position and carries no lead.
        Vector2 myInterceptXZ = obs.PossessingTeam == obs.SelfTeam
            ? TimeToReachModel.ComputeBallInterceptTarget(ReachKinematics.FromObservation(obs), ballXZ, ballVelXZ, _pitch, out _)
            : ballXZ;

        // Audit F10: responder election is match-level (one per team, time-to-reach + hysteresis,
        // human not counted as a rival AI). The local estimate is only a fallback for a controller
        // built without a match (probes/tests).
        // When this player still holds authoritative Controlled possession (e.g. chasing a knock-on,
        // feint exit, or bouncy first touch between ReachRadius*1.35 and 3.0 m), BallResponderElection
        // elects nobody for the possessing team; the carrier must chase their own touch rather than
        // dropping into off-ball support runs.
        bool isPrimaryBallResponder = (selfControlsBall ||
                                       (obs.IsDesignatedBallResponder ?? ComputeLocalResponder(obs, ballXZ, ballVelXZ)))
                                      && !teammateHasControl;

        if (onBall || selfControlsBall || (obs.BallLastTouchedByPlayerId == obs.SelfId && distToBall < 1.8f))
            _timeOnBall += dt;
        else
            _timeOnBall = 0f;

        float offsideLineProjX = ComputeOffsideLineProjX(obs);
        _generator.TimeOnBall = _timeOnBall;

        // A1.2: re-emit the live intent instead of re-scoring. This path is unreachable unless scheduled
        // decisions are switched on, so the default build still decides every tick.
        //
        // AUD-08: the executor refuses to re-emit across a possession change (onBall differing from the
        // state stored with the intent), which forces this player to decide instead of carrying an off-ball
        // movement plan onto the ball or an on-ball plan past the touch. It also clears the one-shot
        // discrete actions from every re-emitted command (Architecture Rule 4), so a cadence skip can never
        // re-issue a kick or tackle that execution refused.
        if (!(selfControlsBall && !onBall) &&
            !_scheduler.ShouldRecompute(obs.Tick, obs.SelfId, onBall) &&
            _executor.TryGetLiveCommand(obs.Tick, onBall, out FootballerCommand liveCommand))
        {
            return liveCommand;
        }

        _generator.Clear();

        if (onBall)
        {
            _generator.GenerateOnBallCandidates(obs, oppGoalCenter, offsideLineProjX);
        }
        else
        {
            _generator.GenerateOffBallCandidates(obs, oppGoalCenter, ownGoalCenter, myInterceptXZ, isPrimaryBallResponder, offsideLineProjX);
        }

        UtilityCandidate best = default;
        UtilityCandidate? runnerUp = null;
        UtilityCandidate current = default;
        bool hasBest = false;
        bool hasCurrent = false;

        // A7.5: a fatigued or rattled player misreads the value of what he is choosing between. The error
        // is one deterministic hash per (player, tick, candidate) — never a random stream, whose
        // advancement would then depend on how many candidates were scored — and it is exactly zero at
        // full stamina with reference composure, so an unfatigued fixture decides as it always did.
        CognitiveState cognitive = _ai.EnableCognitiveError
            ? PlayerCognitiveState.Compute(obs.SelfAttributes, obs.Stamina01)
            : CognitiveState.Neutral(obs.SelfAttributes.ReactionDelaySeconds);
        float evaluationSpan = cognitive.EvaluationError01 * PlayerCognitiveState.EvaluationUtilitySpan;
        float totalBiasSpan = evaluationSpan + (_ai.EnableCognitiveError && _decisionSeed != 0UL ? _ai.DecisionVarietySpan : 0f);

        // The best raw candidate this decision, alongside the best one the player *believed* before
        // commitment was added — the pair is what makes "the misjudgement changed the choice" a measured
        // fact instead of an assumption. Comparing against the committed winner would confuse a commitment
        // hold with a misjudgement.
        UtilityCandidate rawBest = default;
        float rawBestScore = float.NegativeInfinity;
        CandidateKey cognitiveBestKey = CandidateKey.None;
        float cognitiveBestScore = float.NegativeInfinity;

        // ai79 1.5 / ai80 / Batch 3.2 / ai88: never strip commitment mid-1v1 Dribble (TakeOnDefender) or while
        // shielding a single trailing defender; still break Carry immediately on imminent contact and
        // break Shield immediately when under a double press (>= 2 pressers closing in).
        bool breakCarryHold = onBall &&
                              _generator.CarrierUnderImminentContact &&
                              (_committedKey.Kind == CandidateKind.Carry ||
                               (_committedKey.Kind == CandidateKind.Shield && _generator.CarrierUnderDoublePress));

        foreach (var cand in _generator.Candidates)
        {
            float score = cand.UtilityScore;
            if (score > rawBestScore)
            {
                rawBestScore = score;
                rawBest = cand;
            }

            if (totalBiasSpan > 0f)
            {
                float bias = PlayerCognitiveState.EvaluationBias(obs.SelfId, obs.Tick, cand.Key, _decisionSeed);
                if (evaluationSpan > 0f)
                {
                    float cognitiveScore = score + bias * evaluationSpan;
                    if (cognitiveScore > cognitiveBestScore)
                    {
                        cognitiveBestScore = cognitiveScore;
                        cognitiveBestKey = cand.Key;
                    }
                }
                score += bias * totalBiasSpan;
            }

            // Identity, not label: the same act against the same target keeps its commitment even if the
            // display name is reworded or the target point moves by centimetres.
            // A9.2: the bonus is part of the hold this switch owns. Off is the ablation — every decision is
            // taken on this tick's raw scores — so no bonus is added even if a window were somehow live.
            if (_ai.EnableCommitment && _commitmentTimer > 0f && cand.Key == _committedKey &&
                !(breakCarryHold && cand.Key.Kind is CandidateKind.Carry or CandidateKind.Shield))
                score += _ai.CommitmentBonus;

            UtilityCandidate scored = cand with { UtilityScore = score };
            if (!hasCurrent && scored.Key == _committedKey)
            {
                current = scored;
                hasCurrent = true;
            }

            if (!hasBest || scored.UtilityScore > best.UtilityScore)
            {
                if (hasBest) runnerUp = best;
                best = scored;
                hasBest = true;
            }
            else if (runnerUp is null || scored.UtilityScore > runnerUp.Value.UtilityScore)
            {
                runnerUp = scored;
            }
        }

        if (!hasBest)
            best = new UtilityCandidate("ActiveSupportMove", -999f, FootballerCommand.Idle);

        // A7.5's evidence hook: did the misjudgement change which candidate looked best? Recorded before the
        // switch rule, because the claim is about the ranking the error acted on, not about the final
        // committed action. Diagnostics only — nothing in the decision path reads it.
        LastEvaluationChangedChoice = evaluationSpan > 0f && hasBest && !cognitiveBestKey.Equals(rawBest.Key);
        LastRawBestActionName = hasBest ? rawBest.ActionName : "none";
        if (LastEvaluationChangedChoice) _evaluationChangedDecisions++;

        // A4.5: keep doing what we are doing unless the alternative is *clearly* better. This is the plan's
        // rule, on the absolute scale of the scores:
        //     switch only when best - current > absolute + relative * max(|current|, epsilon).
        // A5-style proportions (multiplying the utilities) invert the decision for negative scores, which
        // is why the magnitude is used instead. The current action is held only while it is still a valid
        // candidate this tick: an invalid action (the ball changed hands, the duty changed, a restart) is
        // not held, because there is nothing to re-evaluate.
        //
        // AUD-10: the commitment switch owns both halves of the hold — the live window/bonus above and this
        // switch hysteresis. With it off the "raw scores" ablation must really decide on this tick's raw
        // scores, so no current action is tracked or defended below; before the audit the ablation removed
        // the window and bonus but kept holding the chosen action against marginal challengers.
        bool commitmentEnabled = _ai.EnableCommitment;
        bool closeShotBypass = hasCurrent &&
                               best.Key.Kind == CandidateKind.Shot &&
                               current.Key.Kind is CandidateKind.Carry or CandidateKind.Shield or CandidateKind.Pass &&
                               Vector2.Distance(
                                   new Vector2(obs.SelfPosition.X, obs.SelfPosition.Z),
                                   new Vector2(_pitch.HalfLength * obs.AttackingDirectionX, 0f)) <= 16.5f;
        bool bypassSwitchHold = (breakCarryHold &&
                                 best.Key.Kind is CandidateKind.Pass or CandidateKind.Shot or CandidateKind.Clearance) ||
                                closeShotBypass;
        if (commitmentEnabled && !bypassSwitchHold && hasCurrent && hasBest && !best.Key.Equals(current.Key) &&
            !ShouldSwitch(best.UtilityScore, current.UtilityScore, _ai.SwitchAbsoluteMargin, _ai.SwitchRelativeMargin))
        {
            runnerUp = best;
            best = current;
        }

        // Expose the decision that was actually taken, including the commitment bonus and any held action.
        // The trace must report this, not the raw candidate table: the two differ exactly when commitment is
        // doing its job, and a trace that showed the raw winner would describe a decision nobody made.
        _lastSelected = best;
        _lastRunnerUp = runnerUp;
        _lastCandidateCount = _generator.CandidateCount;

        // AUD-10: with the switch off nothing is committed, so the diagnostics stay at "no hold" instead of
        // naming an action the ablation is not defending. Reporting a committed key here would also let a
        // later decision score a stale "current" action against the challenger.
        if (commitmentEnabled && best.Key != _committedKey)
        {
            _committedKey = best.Key;
            _committedActionName = best.ActionName;
            // A9.2: with the commitment switch off the window is never started, so a chosen action is
            // unprotected and CommitmentRemainingSeconds stays zero for the whole match.
            // A job target is a commitment, not a reflex: hold it longer than a reactive press. A run is
            // the same kind of promise (A5.2): the player has adopted a meeting region and holds it.
            _commitmentTimer = best.Key.Kind is CandidateKind.Job or CandidateKind.Run
                ? _ai.JobCommitmentSeconds
                : _ai.ReactionCommitmentSeconds;
        }

        // A5.2: tell the run generator what was chosen, so an adopted path is frozen for its window and
        // any other choice ends it. A5.3: the adopted run is announced to the team on the same call.
        _generator.NoteDecision(obs, best.Key, best.Command.RequestTackle);

        // A7.3: record the reception plan the candidate carried, if any (A7.4's seam). It is stored on
        // the intent rather than only on the observation so the decision about the first touch survives
        // the tick that made it — the ball may arrive ten ticks later.
        ReceptionPlan receptionPlan = _generator.TryGetReceptionPlan(best.Key, out ReceptionPlan planned)
            ? planned
            : ReceptionPlan.None;
        LastReceptionPlan = receptionPlan;

        // A9.3 part 2: store the three summary values; GetDebugSummary formats them only when read.
        _debugSummaryOverride = null;
        _debugActionName = best.ActionName;
        _debugJob = obs.TacticalJob;
        _debugUtility = best.UtilityScore;
        StoreIntent(obs.Tick, best.Key, best.ActionName, best.Command, best.Key.Kind == CandidateKind.Job,
            onBallAtDecision: onBall, reception: receptionPlan);
        return best.Command;
    }

    /// <summary>
    /// The A4.5 switch rule, pure and testable: is <paramref name="best"/> better than
    /// <paramref name="current"/> by more than the configured margin?
    ///
    /// <c>best − current &gt; absolute + relative × max(|current|, ε)</c>. The relative term scales with how
    /// much is at stake in the current action — a large positive score is stickier than a small one — and
    /// the magnitude keeps the rule correct when the current score is negative, where a proportional
    /// comparison (the report's multiplicative example) would make switching *easier* precisely when the
    /// player is doing something already known to be bad.
    /// </summary>
    public static bool ShouldSwitch(float bestScore, float currentScore, float absoluteMargin, float relativeMargin)
    {
        float current = float.IsFinite(currentScore) ? currentScore : 0f;
        float candidate = float.IsFinite(bestScore) ? bestScore : float.NegativeInfinity;
        float absolute = float.IsFinite(absoluteMargin) ? MathF.Max(0f, absoluteMargin) : 0f;
        float relative = float.IsFinite(relativeMargin) ? MathF.Max(0f, relativeMargin) : 0f;

        float required = absolute + relative * MathF.Max(MathF.Abs(current), SwitchEpsilon);
        return candidate - current > required;
    }

    /// <summary>Floor on the magnitude in the switch rule, so a zero-scoring action is not free to change.</summary>
    public const float SwitchEpsilon = 1e-3f;

    /// <summary>
    /// A7.3: the reception plan carried by the action this controller last chose, or
    /// <see cref="ReceptionPlan.None"/>. Diagnostics, the inspector and the <c>--receptions</c> probe read
    /// it; nothing in the decision path does. A7.4 publishes the same plan on the command boundary.
    /// </summary>
    public ReceptionPlan LastReceptionPlan { get; private set; } = ReceptionPlan.None;

    /// <summary>
    /// Publishes the chosen action as an intent (A1.2). Recorded even when scheduling is off, so the
    /// executor's state always describes the last real decision rather than lagging behind a feature
    /// switch.
    ///
    /// AUD-08: <paramref name="onBallAtDecision"/> is the possession side the decision was taken on. The
    /// executor compares it with the live state before re-emitting a cached command, so a possession
    /// change always forces a fresh decision.
    /// </summary>
    private void StoreIntent(
        int tick,
        CandidateKey key,
        string actionName,
        FootballerCommand command,
        bool isJob,
        bool onBallAtDecision,
        ReceptionPlan reception = default)
    {
        _decisionsComputed++;
        float seconds = isJob ? _ai.JobCommitmentSeconds : _ai.ReactionCommitmentSeconds;
        int ticks = Math.Max(1, (int)MathF.Round(seconds / SimConstants.FixedDeltaTime));

        // Ticks are absolute, so a suspended tick cannot extend an intent by accident.
        int start = Math.Max(0, tick);
        _executor.Set(new PlayerIntent(key, actionName, command, start, start + ticks)
        {
            Reception = reception,
            OnBallAtDecision = onBallAtDecision
        });
    }

    /// <summary>
    /// How many times this controller has generated and scored a candidate set. Cheap decisions (re-emitting
    /// a live intent) do not count, which is how a test proves the scheduler is doing anything.
    /// </summary>
    public int DecisionsComputed => _decisionsComputed;

    /// <summary>The intent currently held by the executor, if any (A1.2).</summary>
    public PlayerIntent? CurrentIntent => _executor.Current;

    /// <summary>
    /// Fallback used only when the observation carries no match-level election: the old
    /// "no closer teammate" estimate. It deliberately excludes the human from being the only
    /// consideration for a loose ball — the match path uses the central election instead.
    /// </summary>
    private bool ComputeLocalResponder(in FootballerObservation obs, Vector2 ballXZ, Vector2 ballVelXZ)
    {
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);

        if (obs.PossessingTeam == obs.SelfTeam)
        {
            foreach (var entity in obs.VisiblePlayers)
            {
                if (entity.Team != obs.SelfTeam) continue;
                float dToBall = Vector2.Distance(new Vector2(entity.EstimatedPosition.X, entity.EstimatedPosition.Z), ballXZ);
                if (dToBall < 1.85f && ballVelXZ.Length() < 9.5f)
                    return false;
            }
        }

        float myInterceptXZ = Vector2.Distance(selfXZ, obs.PossessingTeam == obs.SelfTeam
            ? TimeToReachModel.ComputeBallInterceptTarget(ReachKinematics.FromObservation(obs), ballXZ, ballVelXZ, _pitch, out _)
            : ballXZ + ballVelXZ * 0.12f);
        bool selfJustPassedBall = obs.BallLastTouchedByPlayerId == obs.SelfId && ballVelXZ.Length() > 9.5f;
        float myEffectiveDist = myInterceptXZ + (selfJustPassedBall ? 18.0f : 0f);

        foreach (var entity in obs.VisiblePlayers)
        {
            if (entity.Team != obs.SelfTeam || entity.Role == TacticalRole.Goalkeeper) continue;
            Vector2 mateXZ = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            Vector2 mateInterceptXZ = obs.PossessingTeam == obs.SelfTeam
                ? TimeToReachModel.ComputeBallInterceptTarget(ReachKinematics.FromEntity(entity), ballXZ, ballVelXZ, _pitch, out _)
                : ballXZ + ballVelXZ * 0.12f;

            float mateDistToBall = Vector2.Distance(mateXZ, ballXZ);
            bool mateJustPassed = obs.BallLastTouchedByPlayerId == entity.PlayerId && ballVelXZ.Length() > 9.5f && mateDistToBall > 1.2f;
            float mateEffectiveDist = Vector2.Distance(mateXZ, mateInterceptXZ) + (mateJustPassed ? 18.0f : 0f);

            if (mateEffectiveDist < myEffectiveDist - 0.10f ||
                (MathF.Abs(mateEffectiveDist - myEffectiveDist) <= 0.10f && entity.PlayerId < obs.SelfId))
            {
                return false;
            }
        }

        return true;
    }

    private static Vector2 ClampToPitch(Vector2 point, PitchDimensions pitch) => new(
        Math.Clamp(point.X, -pitch.HalfLength + 1f, pitch.HalfLength - 1f),
        Math.Clamp(point.Y, -pitch.HalfWidth + 1f, pitch.HalfWidth - 1f));

    /// <summary>
    /// The believed offside line, from this player's own picture of the opponents. A5.4's one margin is
    /// applied by the callers; the line itself is <see cref="OffsideTactics.BelievedLineProjX"/>, shared with
    /// the keeper's distribution since A6.B9 so the two cannot disagree about the same receiver.
    /// </summary>
    private float ComputeOffsideLineProjX(in FootballerObservation obs) =>
        OffsideTactics.BelievedLineProjX(obs, _pitch.HalfLength);

    private FootballerCommand EvaluateSetPieceRestart(in FootballerObservation obs, Vector3 oppGoalCenter)
    {
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);

        // AUD-13b: the restart trigger above fires up to 4.5 m from the ball, but every branch below returns
        // the pass/kick aim vector as the movement direction. A taker displaced 1.5-4.4 m from the ball was
        // therefore walking *away* from it while waiting to kick. Outside the execution layer's own reach the
        // taker closes the gap and emits no kick; inside it the aim vectors below are the real kick. The
        // reach is the same rule the execution layer applies to a deliberate kick (and the one
        // HumanInputController uses for the human's strike), so this cannot promise a contact execution would
        // refuse.
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        float distToBall = Vector2.Distance(selfXZ, ballXZ);
        bool receivingOrDribbling = BallContactRules.IsReceivingOrDribbling(
            obs.BallLastTouchedByTeam,
            obs.BallLastTouchedByPlayerId,
            obs.SelfTeam,
            obs.SelfId);
        float kickReach = BallContactRules.ReachRadius(
            obs.SelfAttributes.ReachRadius,
            keeperHandling: false,
            isDiving: false,
            requestingTackle: false,
            receivingOrDribbling);
        RestartContext restart = obs.TacticalContext.Restart;
        bool isOwnRestart = restart.IsFor(obs.SelfTeam);
        bool isThrowIn = isOwnRestart && restart.Kind == RestartKind.ThrowIn;
        bool readyThrowIn = isThrowIn && obs.StoppageSubPhase == StoppageSubPhase.Ready;
        bool isRunUpRestart = isOwnRestart &&
                              obs.StoppageSubPhase == StoppageSubPhase.Ready &&
                              restart.Kind is RestartKind.PenaltyKick or RestartKind.CornerKick
                                  or RestartKind.FreeKick or RestartKind.IndirectFreeKick;

        if (!readyThrowIn && !isRunUpRestart && distToBall > kickReach)
        {
            Vector2 toBall = distToBall > 1e-4f
                ? (ballXZ - selfXZ) / distToBall
                : new Vector2(obs.AttackingDirectionX, 0f);
            return new FootballerCommand(
                toBall, toBall, false, false, false, false, false, Vector3.Zero,
                KickIntentType.None, new Vector3(toBall.X, 0f, toBall.Y), 0f, 0f);
        }

        // Stage SP4: Penalty kick — deterministic corner & power selection scaled by composure/accuracy.
        if (isOwnRestart && restart.Kind == RestartKind.PenaltyKick)
        {
            return PlanPenaltyKickCommand(obs, selfXZ, oppGoalCenter);
        }

        // Stage SP5: Off-ball human CallForPass priority on attacking corners, throw-ins, and free kicks
        // when the lane/space is genuinely playable (still rejecting suicidal throws into a defender).
        if (isOwnRestart &&
            restart.Kind is RestartKind.ThrowIn or RestartKind.CornerKick or RestartKind.FreeKick or RestartKind.IndirectFreeKick &&
            TryPlanHumanCallForPassSetPieceDelivery(obs, selfXZ, ballXZ, restart.Kind, out FootballerCommand humanCallCmd))
        {
            return humanCallCmd;
        }

        // Stage SP4: Direct free-kick shot when elected by routine or in direct shooting range.
        if (isOwnRestart && restart.Kind == RestartKind.FreeKick &&
            TryPlanDirectFreeKickShot(obs, ballXZ, oppGoalCenter, out FootballerCommand directFkShot))
        {
            return directFkShot;
        }

        // Stage SP4: Corner kick whipped delivery (inswinger/outswinger) or short-corner routine.
        if (isOwnRestart && restart.Kind == RestartKind.CornerKick &&
            TryPlanCornerKickCommand(obs, ballXZ, oppGoalCenter, out FootballerCommand cornerCmd))
        {
            return cornerCmd;
        }

        // Stage SP4: Wide free kick whipped cross into onside box runners.
        if (isOwnRestart && restart.Kind is RestartKind.FreeKick or RestartKind.IndirectFreeKick &&
            TryPlanWideFreeKickCross(obs, ballXZ, oppGoalCenter, out FootballerCommand wideFkCross))
        {
            return wideFkCross;
        }

        // A8.5 / SP4: Play the live restart routine only when the delivery lane is genuinely open
        // (never discard laneOpen). For throw-ins, if the primary target became blocked during Ready,
        // wait up to 1.8 s for SetPieceThrowSupport separation checks before falling back to an open outlet.
        if (obs.Routine.IsTaker)
        {
            bool routineFound = TryPlanRestartRoutineDelivery(
                obs, obs.Routine, out FootballerCommand routineCommand, out bool routineLaneOpen);
            if (routineFound && routineLaneOpen)
                return routineCommand;

            if (isThrowIn &&
                obs.StoppageSubPhase == StoppageSubPhase.Ready &&
                obs.StoppageSubPhaseTimer < 1.8f)
            {
                float touchSign = obs.SelfPosition.Z >= 0f ? 1f : -1f;
                Vector2 lookDir = ThrowInLaunchModel.ClampInwardAim(
                    obs.Routine.ReceiverXZ - selfXZ, touchSign);
                return new FootballerCommand(
                    Vector2.Zero, lookDir, false, false, false, false, false, Vector3.Zero,
                    KickIntentType.None, new Vector3(lookDir.X, 0f, lookDir.Y), 0f, 0f);
            }
        }

        // Stage SP4: Dedicated throw-in fallback — strictly prefer open teammates (and safe backward
        // outlet over contested forward traffic), never gifting a throw straight into a marker.
        if (isThrowIn)
        {
            return PlanSafeThrowInFallback(obs, selfXZ, ballXZ);
        }

        PerceivedEntity? bestMate = null;
        float bestScore = -999f;
        float offsideLineProjX = RestartRules.ExemptsOffside(restart.Kind)
            ? float.PositiveInfinity
            : ComputeOffsideLineProjX(obs);
        foreach (var mate in obs.VisiblePlayers)
        {
            if (mate.Team != obs.SelfTeam) continue;
            float mateProj = mate.EstimatedPosition.X * obs.AttackingDirectionX;
            if (mateProj > offsideLineProjX - OffsideTactics.MarginMeters) continue;
            float d = Vector2.Distance(selfXZ, new Vector2(mate.EstimatedPosition.X, mate.EstimatedPosition.Z));
            if (d < 4.0f || d > 38.0f) continue;
            float score = mateProj - d * 0.35f;
            if (score > bestScore)
            {
                bestScore = score;
                bestMate = mate;
            }
        }

        Vector2 targetXZ = bestMate.HasValue
            ? new Vector2(bestMate.Value.EstimatedPosition.X, bestMate.Value.EstimatedPosition.Z)
            : new Vector2(obs.SelfPosition.X + obs.AttackingDirectionX * 15f, 0f);

        bool bestMatePlanned = false;
        FootballerCommand bestMateDelivery = default;
        FootballerCommand openDelivery = default;
        float openScore = float.NegativeInfinity;

        foreach (PerceivedEntity mate in obs.VisiblePlayers)
        {
            if (mate.Team != obs.SelfTeam) continue;
            float mateProj = mate.EstimatedPosition.X * obs.AttackingDirectionX;
            if (mateProj > offsideLineProjX - OffsideTactics.MarginMeters) continue;
            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            float mateDistance = Vector2.Distance(selfXZ, mateXZ);
            if (mateDistance < 4.0f || mateDistance > 38.0f) continue;

            bool planned = _generator.TryPlanSetPieceDelivery(
                obs, mate, out FootballerCommand delivery, out bool laneOpen);

            if (bestMate.HasValue && mate.PlayerId == bestMate.Value.PlayerId)
            {
                bestMatePlanned = planned;
                bestMateDelivery = delivery;
            }

            if (!planned || !laneOpen) continue;
            float score = mateProj - mateDistance * 0.35f;
            if (score > openScore)
            {
                openScore = score;
                openDelivery = delivery;
            }
        }

        if (openScore > float.NegativeInfinity) return openDelivery;
        if (bestMatePlanned) return bestMateDelivery;

        Vector2 dir = SimMath.SafeNormalize(targetXZ - selfXZ, new Vector2(obs.AttackingDirectionX, 0f));
        float dist = Vector2.Distance(selfXZ, targetXZ);

        KickIntentType kickType = dist > 22.0f
            ? KickIntentType.LoftedPass
            : KickIntentType.GroundPass;

        return new FootballerCommand(
            dir, dir, false, false, false, false, false, Vector3.Zero,
            kickType, new Vector3(dir.X, 0f, dir.Y), Math.Clamp(dist / 32.0f, 0.40f, 0.85f), 0f)
        {
            IntendedReceiverId = bestMate?.PlayerId
        };
    }

    private FootballerCommand PlanPenaltyKickCommand(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector3 oppGoalCenter)
    {
        float finishingAccuracy = obs.SelfAttributes.EffectiveFinishingAccuracy01;
        int hash = Math.Abs(
            obs.SelfId * 31 +
            (obs.Tick / 30) * 17 +
            (int)(obs.SelfAttributes.Composure01 * 100f) +
            (int)(finishingAccuracy * 53f));
        float sideSign = (hash & 1) == 0 ? 1f : -1f;
        float skill01 = 0.55f * obs.SelfAttributes.Composure01 + 0.45f * finishingAccuracy;
        float cornerOffsetZ = Math.Clamp(2.2f + skill01 * 1.0f, 2.2f, 3.2f);
        float power01 = Math.Clamp(0.68f + ((hash >> 2) % 10) / 10f * 0.14f + skill01 * 0.08f, 0.68f, 0.90f);

        bool useCurled = finishingAccuracy >= 0.72f && ((hash >> 1) & 1) == 0;
        KickIntentType kickType = useCurled ? KickIntentType.CurledShot : KickIntentType.Shot;
        float curveSpin = useCurled ? -sideSign * 0.45f : 0f;

        Vector2 goalTarget = new(oppGoalCenter.X, sideSign * cornerOffsetZ);
        Vector2 goalAim = SimMath.SafeNormalize(goalTarget - selfXZ, new Vector2(obs.AttackingDirectionX, 0f));
        return new FootballerCommand(
            goalAim, goalAim, false, false, false, false, false, Vector3.Zero,
            kickType, new Vector3(goalAim.X, 0f, goalAim.Y), power01, curveSpin);
    }

    private bool TryPlanDirectFreeKickShot(
        in FootballerObservation obs,
        Vector2 ballXZ,
        Vector3 oppGoalCenter,
        out FootballerCommand command)
    {
        command = default;
        Vector2 oppGoalXZ = new(oppGoalCenter.X, 0f);
        float distToGoal = Vector2.Distance(ballXZ, oppGoalXZ);
        if (distToGoal > RestartPolicy.DirectFreeKickMaxShotMeters || distToGoal < 14.0f)
            return false;
        if (MathF.Abs(ballXZ.Y) > 18.0f)
            return false;

        float finishingAccuracy = obs.SelfAttributes.EffectiveFinishingAccuracy01;
        bool routineAskedDirectShot = obs.Routine.IsTaker &&
                                      obs.Routine.DeliveryKind == RestartDeliveryKind.DirectShot;
        if (!routineAskedDirectShot)
        {
            if (obs.Routine.IsTaker && obs.Routine.Option == RestartOption.Short)
                return false;
            // Standalone / non-routine fallback: take the direct shot when within 25 m and reasonably accurate.
            if (distToGoal > 25.0f || finishingAccuracy < 0.62f)
                return false;
        }

        // Aim away from the opposing keeper's visible lateral stance (or top corner on the far side of the wall).
        float gkZ = 0f;
        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity e = obs.VisiblePlayers[i];
            if (e.Team == obs.SelfTeam || e.Role != TacticalRole.Goalkeeper) continue;
            gkZ = e.EstimatedPosition.Z;
            break;
        }

        float targetSideSign = MathF.Abs(gkZ) > 0.35f
            ? -MathF.Sign(gkZ)
            : (ballXZ.Y >= 0f ? -1f : 1f);
        float cornerZ = targetSideSign * Math.Clamp(2.35f + 0.65f * finishingAccuracy, 2.35f, 3.0f);
        Vector2 aimDir = SimMath.SafeNormalize(
            new Vector2(oppGoalXZ.X, cornerZ) - ballXZ,
            new Vector2(obs.AttackingDirectionX, 0f));

        bool curled = finishingAccuracy >= 0.65f;
        KickIntentType kickType = curled ? KickIntentType.CurledShot : KickIntentType.Shot;
        float footCurveSign = obs.SelfAttributes.PreferredFoot == Footedness.Left ? -1f : 1f;
        float curveSpin = curled ? footCurveSign * (0.55f + 0.30f * finishingAccuracy) : 0f;
        float power01 = Math.Clamp(0.62f + (distToGoal - 18f) * 0.020f, 0.60f, 0.86f);

        command = new FootballerCommand(
            aimDir, aimDir, false, false, false, false, false, Vector3.Zero,
            kickType, new Vector3(aimDir.X, 0f, aimDir.Y), power01, curveSpin);
        return true;
    }

    private bool TryPlanCornerKickCommand(
        in FootballerObservation obs,
        Vector2 ballXZ,
        Vector3 oppGoalCenter,
        out FootballerCommand command)
    {
        command = default;

        // Short-corner routine: crisp GroundPass to the short-option teammate if lane is open.
        if (obs.Routine.IsTaker &&
            (obs.Routine.Option == RestartOption.Short || obs.Routine.DeliveryKind == RestartDeliveryKind.Short))
        {
            if (TryPlanRestartRoutineDelivery(obs, obs.Routine, out command, out bool shortOpen) && shortOpen)
                return true;
        }

        // Whipped corner cross into the box (inswinger or outswinger by preferred foot).
        PerceivedEntity? chosenTarget = null;
        int routineTargetId = obs.Routine.IsTaker ? obs.Routine.TargetId : 0;
        float bestRank = float.NegativeInfinity;

        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity mate = obs.VisiblePlayers[i];
            if (mate.Team != obs.SelfTeam || mate.Role == TacticalRole.Goalkeeper) continue;

            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            float dist = Vector2.Distance(ballXZ, mateXZ);
            if (dist < 10.0f || dist > 38.0f) continue;

            float distFromGoalLine = _pitch.HalfLength - mateXZ.X * obs.AttackingDirectionX;
            if (distFromGoalLine > 22.0f) continue;

            float space01 = ComputeLocalSpace01(mateXZ, obs.VisiblePlayers, obs.SelfTeam);
            float boxBonus = distFromGoalLine <= 16.5f && MathF.Abs(mateXZ.Y) <= 16.0f ? 0.45f : 0.10f;
            float roleBonus = mate.Role is TacticalRole.CenterBack or TacticalRole.Striker ? 0.25f : 0f;
            float routineBonus = mate.PlayerId == routineTargetId ? 0.35f : 0f;
            float rank = boxBonus + roleBonus + routineBonus + 0.40f * space01;

            if (rank > bestRank)
            {
                bestRank = rank;
                chosenTarget = mate;
            }
        }

        Vector2 aimPointXZ;
        int? receiverId = null;
        if (chosenTarget is PerceivedEntity target)
        {
            Vector2 mateXZ = new(target.EstimatedPosition.X, target.EstimatedPosition.Z);
            Vector2 mateVelXZ = new(target.EstimatedVelocity.X, target.EstimatedVelocity.Z);
            float dist = Vector2.Distance(ballXZ, mateXZ);
            float flightSec = Math.Clamp(dist / 17.0f, 0.55f, 1.45f);
            float leadLen = MathF.Min(mateVelXZ.Length() * flightSec, 2.6f);
            aimPointXZ = mateXZ + (mateVelXZ.LengthSquared() > 1e-4f
                ? Vector2.Normalize(mateVelXZ) * leadLen
                : Vector2.Zero);
            receiverId = target.PlayerId;
        }
        else
        {
            // Default whipped delivery into the central 6-to-11 m danger zone.
            aimPointXZ = new Vector2(oppGoalCenter.X - obs.AttackingDirectionX * 9.5f, 0f);
        }

        aimPointXZ.X = Math.Clamp(aimPointXZ.X, -_pitch.HalfLength + 2.0f, _pitch.HalfLength - 2.0f);
        aimPointXZ.Y = Math.Clamp(aimPointXZ.Y, -_pitch.HalfWidth + 2.0f, _pitch.HalfWidth - 2.0f);

        Vector2 crossDir = SimMath.SafeNormalize(aimPointXZ - ballXZ, new Vector2(-obs.AttackingDirectionX, 0f));
        float crossDist = Vector2.Distance(ballXZ, aimPointXZ);
        float power01 = Math.Clamp((crossDist - 12.0f) / 26.0f, 0.38f, 0.92f);

        // Right foot curves left of travel (+spin), left foot curves right of travel (-spin),
        // producing authentic inswingers from the opposite flank and outswingers from the same flank.
        float footCurveSign = obs.SelfAttributes.PreferredFoot == Footedness.Left ? -1f : 1f;
        float curveSpin = footCurveSign * (0.68f + 0.24f * obs.SelfAttributes.FootAccuracy01);

        command = new FootballerCommand(
            crossDir, crossDir, false, false, false, false, false, Vector3.Zero,
            KickIntentType.Cross, new Vector3(crossDir.X, 0f, crossDir.Y), power01, curveSpin)
        {
            IntendedReceiverId = receiverId
        };
        return true;
    }

    private bool TryPlanWideFreeKickCross(
        in FootballerObservation obs,
        Vector2 ballXZ,
        Vector3 oppGoalCenter,
        out FootballerCommand command)
    {
        command = default;
        float distFromOppGoalLine = _pitch.HalfLength - ballXZ.X * obs.AttackingDirectionX;
        bool inWideDeliveryZone = distFromOppGoalLine <= 34.0f && MathF.Abs(ballXZ.Y) > 14.0f;
        bool routineWhipped = obs.Routine.IsTaker &&
                              obs.Routine.DeliveryKind is RestartDeliveryKind.WhippedNearPost
                                  or RestartDeliveryKind.WhippedCentral
                                  or RestartDeliveryKind.WhippedFarPost;
        if (!inWideDeliveryZone && !routineWhipped)
            return false;
        if (obs.Routine.IsTaker && obs.Routine.Option == RestartOption.Short)
            return false;

        float offsideLineProjX = ComputeOffsideLineProjX(obs);
        PerceivedEntity? chosenTarget = null;
        int routineTargetId = obs.Routine.IsTaker ? obs.Routine.TargetId : 0;
        float bestRank = float.NegativeInfinity;

        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity mate = obs.VisiblePlayers[i];
            if (mate.Team != obs.SelfTeam || mate.Role == TacticalRole.Goalkeeper) continue;

            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            float mateProj = mateXZ.X * obs.AttackingDirectionX;
            if (mateProj > offsideLineProjX - OffsideTactics.MarginMeters) continue;

            float dist = Vector2.Distance(ballXZ, mateXZ);
            if (dist < 12.0f || dist > 42.0f) continue;

            float mateDistFromGoal = _pitch.HalfLength - mateProj;
            if (mateDistFromGoal > 22.0f) continue;

            float space01 = ComputeLocalSpace01(mateXZ, obs.VisiblePlayers, obs.SelfTeam);
            float routineBonus = mate.PlayerId == routineTargetId ? 0.35f : 0f;
            float rank = (1f - mateDistFromGoal / 22.0f) * 0.50f + 0.40f * space01 + routineBonus;
            if (rank > bestRank)
            {
                bestRank = rank;
                chosenTarget = mate;
            }
        }

        if (chosenTarget is not PerceivedEntity target)
            return false;

        Vector2 targetXZ = new(target.EstimatedPosition.X, target.EstimatedPosition.Z);
        Vector2 crossDir = SimMath.SafeNormalize(targetXZ - ballXZ, new Vector2(obs.AttackingDirectionX, 0f));
        float crossDist = Vector2.Distance(ballXZ, targetXZ);
        float power01 = Math.Clamp((crossDist - 12.0f) / 28.0f, 0.40f, 0.94f);
        float footCurveSign = obs.SelfAttributes.PreferredFoot == Footedness.Left ? -1f : 1f;
        float curveSpin = footCurveSign * (0.60f + 0.25f * obs.SelfAttributes.FootAccuracy01);

        command = new FootballerCommand(
            crossDir, crossDir, false, false, false, false, false, Vector3.Zero,
            KickIntentType.Cross, new Vector3(crossDir.X, 0f, crossDir.Y), power01, curveSpin)
        {
            IntendedReceiverId = target.PlayerId
        };
        return true;
    }

    private FootballerCommand PlanSafeThrowInFallback(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 ballXZ)
    {
        float ballProj = ballXZ.X * obs.AttackingDirectionX;
        bool hasOpen = false;
        float bestOpenScore = float.NegativeInfinity;
        FootballerCommand bestOpenCmd = default;

        bool hasSafeBack = false;
        float bestSafeBackScore = float.NegativeInfinity;
        FootballerCommand bestSafeBackCmd = default;

        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity mate = obs.VisiblePlayers[i];
            if (mate.Team != obs.SelfTeam || mate.Role == TacticalRole.Goalkeeper) continue;

            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            float dist = Vector2.Distance(ballXZ, mateXZ);
            if (dist < 3.5f || dist > 26.0f) continue;

            if (!_generator.TryPlanSetPieceDelivery(obs, mate, out FootballerCommand delivery, out bool laneOpen))
                continue;

            float space01 = ComputeLocalSpace01(mateXZ, obs.VisiblePlayers, obs.SelfTeam);
            float mateProj = mateXZ.X * obs.AttackingDirectionX;

            if (laneOpen && space01 >= RestartPolicy.ThrowInMinOpenSpace01)
            {
                float score = space01 * 0.55f + (mateProj - ballProj) * 0.02f - dist * 0.015f;
                if (score > bestOpenScore)
                {
                    bestOpenScore = score;
                    bestOpenCmd = delivery;
                    hasOpen = true;
                }
            }
            else
            {
                // Safest fallback: strongly prefer backward outlets when forward lanes are congested.
                float backBonus = mateProj < ballProj ? 0.50f : 0f;
                float score = space01 + (laneOpen ? 0.30f : 0f) + backBonus - dist * 0.015f;
                if (score > bestSafeBackScore)
                {
                    bestSafeBackScore = score;
                    bestSafeBackCmd = delivery;
                    hasSafeBack = true;
                }
            }
        }

        if (hasOpen) return bestOpenCmd;
        if (hasSafeBack) return bestSafeBackCmd;

        // Ultimate fallback: throw safely back/inward into own-half space.
        float touchSign = obs.SelfPosition.Z >= 0f ? 1f : -1f;
        Vector2 safeDir = ThrowInLaunchModel.ClampInwardAim(
            new Vector2(-obs.AttackingDirectionX * 0.55f, -touchSign * 0.85f), touchSign);
        float power = ThrowInLaunchModel.SolvePowerForDistance(9.0f, obs.SelfAttributes.Strength01, obs.SelfAttributes.HeightMeters);
        return new FootballerCommand(
            safeDir, safeDir, false, false, false, false, false, Vector3.Zero,
            KickIntentType.ThrowIn, new Vector3(safeDir.X, 0f, safeDir.Y), power, 0f);
    }

    private static float ComputeLocalSpace01(
        Vector2 pointXZ,
        IReadOnlyList<PerceivedEntity> visiblePlayers,
        TeamId selfTeam)
    {
        float nearest = RestartPolicy.SpaceSpanMeters;
        for (int i = 0; i < visiblePlayers.Count; i++)
        {
            PerceivedEntity e = visiblePlayers[i];
            if (e.Team == selfTeam) continue;
            float d = Vector2.Distance(pointXZ, new Vector2(e.EstimatedPosition.X, e.EstimatedPosition.Z));
            if (d < nearest) nearest = d;
        }
        return Math.Clamp(nearest / RestartPolicy.SpaceSpanMeters, 0f, 1f);
    }

    /// <summary>
    /// Plays the restart options the team's routine named (A8.5 / SP4): the taker delivers to the receiver
    /// the chosen option is written for, reporting <paramref name="laneOpen"/> honestly so the caller never
    /// fires blindly into an intervening opponent.
    /// </summary>
    private bool TryPlanRestartRoutineDelivery(
        in FootballerObservation obs,
        in RestartRoutineContext routine,
        out FootballerCommand command,
        out bool laneOpen)
    {
        command = default;
        laneOpen = false;
        int receiverId = routine.ReceiverId;
        if (receiverId <= 0) return false;

        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity mate = visible[i];
            if (mate.PlayerId != receiverId || mate.Team != obs.SelfTeam) continue;

            return _generator.TryPlanSetPieceDelivery(obs, mate, out command, out laneOpen);
        }

        return false;
    }

    /// <summary>
    /// Stage SP5: honours an off-ball locked human's <see cref="MatchCommunicationContext.RaiseCallForPass"/>
    /// during an own-team throw-in, corner, or free kick when the delivery is genuinely playable.
    /// Rejects obstructed/suicidal throw-ins straight into an adjacent defender.
    /// </summary>
    private bool TryPlanHumanCallForPassSetPieceDelivery(
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 ballXZ,
        RestartKind restartKind,
        out FootballerCommand command)
    {
        command = default;
        if (_communication is null || !_communication.IsActiveCallFor(obs.SelfTeam))
            return false;
        if (_communication.HumanCallForPassPlayerId is not int callerId || callerId == obs.SelfId)
            return false;

        PerceivedEntity humanMate = default;
        bool foundHuman = false;
        var visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity e = visible[i];
            if (e.Team == obs.SelfTeam && e.PlayerId == callerId)
            {
                humanMate = e;
                foundHuman = true;
                break;
            }
        }
        if (!foundHuman)
            return false;

        Vector2 mateXZ = new(humanMate.EstimatedPosition.X, humanMate.EstimatedPosition.Z);
        float dist = Vector2.Distance(ballXZ, mateXZ);
        if (dist < 2.2f)
            return false;

        if (restartKind == RestartKind.ThrowIn)
        {
            if (dist > 24.0f) return false;
            if (!_generator.TryPlanSetPieceDelivery(obs, humanMate, out FootballerCommand throwCmd, out bool laneOpen) || !laneOpen)
                return false;

            // Reject suicidal throws when a defender is glued to the human receiver.
            float nearestOpp = float.PositiveInfinity;
            for (int i = 0; i < visible.Count; i++)
            {
                PerceivedEntity e = visible[i];
                if (e.Team == obs.SelfTeam) continue;
                float d = Vector2.Distance(mateXZ, new Vector2(e.EstimatedPosition.X, e.EstimatedPosition.Z));
                if (d < nearestOpp) nearestOpp = d;
            }
            if (nearestOpp < 2.2f)
                return false;

            command = throwCmd;
            return true;
        }

        if (restartKind == RestartKind.CornerKick)
        {
            if (dist <= 16.0f)
            {
                if (_generator.TryPlanSetPieceDelivery(obs, humanMate, out FootballerCommand shortCmd, out bool shortOpen) && shortOpen)
                {
                    command = shortCmd;
                    return true;
                }
                return false;
            }

            if (dist > 40.0f) return false;
            Vector2 leadXZ = mateXZ + new Vector2(humanMate.EstimatedVelocity.X, humanMate.EstimatedVelocity.Z) * 0.45f;
            Vector2 aimDir = SimMath.SafeNormalize(leadXZ - ballXZ, new Vector2(-obs.AttackingDirectionX, 0f));
            float crossDist = Vector2.Distance(ballXZ, leadXZ);
            float power01 = RaisedPassModel.Default.TryPowerForLanding(
                RaisedPassProfile.Cross, crossDist, out float solvedPower, out _, out _)
                ? Math.Clamp(solvedPower, 0.45f, 0.94f)
                : Math.Clamp(0.50f + crossDist * 0.015f, 0.50f, 0.94f);
            float cornerSignZ = ballXZ.Y >= 0f ? 1f : -1f;
            float inswingSign = -cornerSignZ * obs.AttackingDirectionX;
            bool preferInswing = (cornerSignZ > 0f && obs.SelfAttributes.PreferredFoot == Footedness.Left) ||
                                 (cornerSignZ < 0f && obs.SelfAttributes.PreferredFoot == Footedness.Right);
            float curveSpin = preferInswing ? inswingSign * 0.72f : -inswingSign * 0.52f;

            command = new FootballerCommand(
                aimDir, aimDir, false, false, false, false, false, Vector3.Zero,
                KickIntentType.Cross, new Vector3(aimDir.X, 0f, aimDir.Y), power01, curveSpin)
            {
                IntendedReceiverId = humanMate.PlayerId
            };
            return true;
        }

        // Direct / Indirect Free Kick: respect offside line and playable lane.
        float offsideLineProjX = RestartRules.ExemptsOffside(restartKind)
            ? float.PositiveInfinity
            : ComputeOffsideLineProjX(obs);
        if (mateXZ.X * obs.AttackingDirectionX > offsideLineProjX + 0.25f)
            return false;

        if (_communication.HumanCallKind == HumanPassCallKind.Lofted && dist >= 10.0f && dist <= 44.0f)
        {
            Vector2 leadXZ = mateXZ + new Vector2(humanMate.EstimatedVelocity.X, humanMate.EstimatedVelocity.Z) * 0.45f;
            leadXZ = new Vector2(
                Math.Clamp(leadXZ.X, -(_pitch.HalfLength - 1.5f), _pitch.HalfLength - 1.5f),
                Math.Clamp(leadXZ.Y, -(_pitch.HalfWidth - 1.5f), _pitch.HalfWidth - 1.5f));
            Vector2 aimDir = SimMath.SafeNormalize(leadXZ - ballXZ, new Vector2(obs.AttackingDirectionX, 0f));
            float loftDist = Vector2.Distance(ballXZ, leadXZ);
            float power01 = RaisedPassModel.Default.TryPowerForLanding(
                RaisedPassProfile.Lofted, loftDist, out float solvedPower, out _, out _)
                ? Math.Clamp(solvedPower, 0.35f, 0.94f)
                : Math.Clamp(0.40f + loftDist * 0.015f, 0.40f, 0.94f);
            command = new FootballerCommand(
                aimDir, aimDir, false, false, false, false, false, Vector3.Zero,
                KickIntentType.LoftedPass, new Vector3(aimDir.X, 0f, aimDir.Y), power01, 0f)
            {
                IntendedReceiverId = humanMate.PlayerId
            };
            return true;
        }

        if (_generator.TryPlanSetPieceDelivery(obs, humanMate, out FootballerCommand fkCmd, out bool fkOpen) && fkOpen)
        {
            command = fkCmd;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Lane clearance for a would-be receiver. Public and static because the goalkeeper controller and the
    /// audit probe score the same question; the implementation lives with the pass candidates that use it
    /// most.
    /// </summary>
    public static float EvaluateLaneClearance(
        Vector2 fromXZ,
        Vector2 toXZ,
        IReadOnlyList<PerceivedEntity> visiblePlayers,
        TeamId passerTeam) =>
        CandidateGenerator.EvaluateLaneClearance(fromXZ, toXZ, visiblePlayers, passerTeam);
}