using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;

namespace FootballSim.Scenarios;

/// <summary>
/// Pure read-only observer for tight-space one-two / into-space passing diagnostics.
///
/// Captures every combination contract event, every pass decision (chosen variant, score, P/G/L,
/// power, runner-ups, refusals), the exact physics-simulated Ball ETA vs Receiver ETA and resting point
/// at kick time, and the actual flight outcome — without mutating simulation state or consuming RNG.
/// </summary>
public sealed class OneTwoDebugRecorder
{
    private const float FlightStepSeconds = 1f / 60f;
    private const int FlightMaxSteps = 600; // 10 s
    private const int MaxPassTimeoutTicks = 240; // 4 s

    /// <summary>One completed or in-flight pass forensic record.</summary>
    public sealed class PassRecord
    {
        public int SequenceNumber;
        public int KickTick;
        public int ResolvedTick;
        public int PasserId;
        public int PasserShirt;
        public int? ReceiverId;
        public int ReceiverShirt;
        public KickIntentType Intent;
        public string CandidateAction = string.Empty;
        public string VariantTag = string.Empty;
        public float UtilityScore;
        public ValueTerms Terms;
        public float KickPower01;
        public float LaunchSpeedMps;
        public bool WasOneTwoContractLive;
        public string ContractSummary = "none";

        public Vector2 BallOriginXZ;
        public Vector2 PlannedTargetXZ;
        public Vector2 PasserPosXZ;
        public Vector2 ReceiverStartXZ;
        public Vector2 ReceiverStartVelXZ;
        public Vector2 StaticOppXZ;

        public float PlannedDistanceMeters;
        public float ReceiverStartDistToTargetMeters;
        public float BallEtaSeconds = -1f;
        public float BallClosestApproachToTargetMeters = -1f;
        public float ReceiverEtaSeconds = -1f;
        public float DeltaEtaSeconds = float.NaN; // BallEta - RecvEta (< 0 means ball arrives BEFORE receiver)
        public Vector2 RestingPointXZ;
        public float OverrunPastTargetMeters;
        public bool WouldLeavePitch;

        public readonly List<string> RunnerUps = new();
        public readonly List<string> Refusals = new();

        public bool Resolved;
        public string Outcome = "IN_FLIGHT";
        public string OutcomeDetail = string.Empty;
        public float MinBallToReceiverMeters = float.MaxValue;
        public float ReceiverDistToTargetAtResolveMeters = -1f;
        public string ReceiverLastAction = string.Empty;
        public string ReceiverLastRefusal = string.Empty;
        public int FlightTicks;
    }

    private readonly MatchSimulationEngine _engine;
    private readonly BallPhysicsSolver _ballSolver;
    private readonly string _scenarioLabel;
    private readonly List<PassRecord> _passes = new();
    private readonly List<string> _timeline = new();
    private readonly List<string> _snapshots = new();
    private readonly HashSet<int> _seenContractIds = new();

    private PassRecord? _activePass;
    private int _lastContactTick = -1;
    private int _lastContinuedCount;
    private int _lastPublishedCount;
    private readonly int[] _lastEndCounts;

    public OneTwoDebugRecorder(MatchSimulationEngine engine, string? scenarioLabel = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _ballSolver = new BallPhysicsSolver(null, engine.Pitch);
        _scenarioLabel = string.IsNullOrWhiteSpace(scenarioLabel)
            ? engine.Scenario?.Name ?? "match"
            : scenarioLabel;
        _lastEndCounts = new int[Enum.GetValues(typeof(CombinationEndReason)).Length];
    }

    public IReadOnlyList<PassRecord> Passes => _passes;
    public IReadOnlyList<string> Timeline => _timeline;
    public PassRecord? ActivePass => _activePass;
    public int TotalPasses => _passes.Count;

    /// <summary>Count of passes where the ball's physics ETA to target was >0.15 s faster than the receiver's sprint ETA.</summary>
    public int EarlyBallPasses
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _passes.Count; i++)
            {
                float d = _passes[i].DeltaEtaSeconds;
                if (float.IsFinite(d) && d < -0.15f) count++;
            }
            return count;
        }
    }

    /// <summary>Count of resolved passes completed by the intended teammate.</summary>
    public int CompletedPasses
    {
        get
        {
            int count = 0;
            for (int i = 0; i < _passes.Count; i++)
            {
                if (_passes[i].Outcome == "COMPLETED") count++;
            }
            return count;
        }
    }

    /// <summary>Call once immediately after each <see cref="MatchSimulationEngine.StepTick"/>.</summary>
    public void AfterTick()
    {
        int tick = _engine.CurrentTick;

        ObserveCombinations(tick);
        ObserveActivePassFlight(tick);
        ObserveContacts(tick);
        if (tick == 1 || (tick <= 300 && tick % 20 == 0))
            ObservePeriodicSnapshot(tick);

        if (_activePass is not null && !_activePass.Resolved)
        {
            if (_engine.Rules.IsPlaySuspended)
            {
                ResolveActivePass(tick, "OUT_OR_STOP", $"phase={_engine.Rules.Phase}");
            }
            else if (_activePass.FlightTicks >= MaxPassTimeoutTicks)
            {
                ResolveActivePass(tick, "EXPIRED", $"timeout after {_activePass.FlightTicks / 60f:F2}s");
            }
            else if (_activePass.FlightTicks >= 20)
            {
                float speed = new Vector2(_engine.Ball.Velocity.X, _engine.Ball.Velocity.Z).Length();
                if (speed < 0.25f && _engine.Ball.ContactState == BallContactSurface.RollingOrSlidingGround)
                {
                    float ballDistToTarget = Vector2.Distance(
                        new Vector2(_engine.Ball.Position.X, _engine.Ball.Position.Z),
                        _activePass.PlannedTargetXZ);
                    ResolveActivePass(tick, "STOPPED_LOOSE", $"ball stopped {ballDistToTarget:F1}m from target");
                }
            }
        }
    }

    private void ObserveCombinations(int tick)
    {
        CombinationCoordinator board = _engine.Communication.Combinations;

        int liveHome = board.LiveCount(TeamId.Home, tick);
        for (int i = 0; i < liveHome; i++)
        {
            if (!board.TryGetLiveAt(TeamId.Home, i, tick, out CombinationContract c)) continue;
            if (!_seenContractIds.Add(c.ContractId)) continue;

            FootballerState? init = FindPlayer(c.InitiatorId);
            FootballerState? recv = FindPlayer(c.ReceiverId);
            string initPos = init is null ? "?" : $"({init.Position.X:F1},{init.Position.Z:F1})";
            string recvPos = recv is null ? "?" : $"({recv.Position.X:F1},{recv.Position.Z:F1})";
            _timeline.Add(
                $"t={tick,5} CONTRACT_PUB  #{c.ContractId} {c.Kind} init=#{c.InitiatorId}{initPos} -> recv=#{c.ReceiverId}{recvPos} " +
                $"return=({c.ReturnXZ.X:F1},{c.ReturnXZ.Y:F1}) r={c.ReturnRadiusMeters:F1}m meet=t{c.ExpectedArrivalTick} (+{(c.ExpectedArrivalTick - tick) / 60f:F2}s) " +
                $"heard=t{c.VisibleTick} conf={c.Confidence01:F2}");
        }

        if (board.ContinuedCount > _lastContinuedCount)
        {
            _lastContinuedCount = board.ContinuedCount;
            _timeline.Add($"t={tick,5} CONTRACT_CONT totalContinued={board.ContinuedCount} (OneTwo={board.CountOfContinued(CombinationKind.OneTwo)})");
        }

        for (int r = 1; r < _lastEndCounts.Length; r++)
        {
            var reason = (CombinationEndReason)r;
            int current = board.CountOfEnd(reason);
            if (current > _lastEndCounts[r])
            {
                _lastEndCounts[r] = current;
                _timeline.Add($"t={tick,5} CONTRACT_END  reason={reason} total={current}");
            }
        }

        _lastPublishedCount = board.PublishedCount;
    }

    private void ObserveActivePassFlight(int tick)
    {
        if (_activePass is null || _activePass.Resolved) return;

        _activePass.FlightTicks++;
        if (_activePass.ReceiverId is not int rid) return;

        FootballerState? recv = FindPlayer(rid);
        if (recv is null) return;

        var recvXZ = new Vector2(recv.Position.X, recv.Position.Z);
        var ballXZ = new Vector2(_engine.Ball.Position.X, _engine.Ball.Position.Z);
        float dBall = Vector2.Distance(recvXZ, ballXZ);
        if (dBall < _activePass.MinBallToReceiverMeters)
            _activePass.MinBallToReceiverMeters = dBall;

        if (TryGetDiagnosticAi(rid, out _, out UtilityCandidate recvSel))
            _activePass.ReceiverLastAction = recvSel.ActionName;

        IReadOnlyList<BallContactAttempt> attempts = _engine.LastContactAttempts;
        for (int i = 0; i < attempts.Count; i++)
        {
            BallContactAttempt a = attempts[i];
            if (a.Tick == tick && a.PlayerId == rid && !a.Executed)
                _activePass.ReceiverLastRefusal = a.Reason.ToString();
        }
    }

    private void ObserveContacts(int tick)
    {
        IReadOnlyList<BallContactEvent> log = _engine.ContactLog;
        if (log.Count == 0) return;

        int highest = _lastContactTick;
        for (int i = 0; i < log.Count; i++)
        {
            BallContactEvent contact = log[i];
            if (contact.Tick <= _lastContactTick) continue;
            if (contact.Tick > highest) highest = contact.Tick;
            HandleContact(contact);
        }

        _lastContactTick = highest;
    }

    private void HandleContact(in BallContactEvent contact)
    {
        if (_activePass is not null && !_activePass.Resolved)
        {
            if (contact.PlayerId != _activePass.PasserId)
            {
                FootballerState? toucher = FindPlayer(contact.PlayerId);
                string outcome = toucher is not null && toucher.Team == TeamId.Home
                    ? (_activePass.ReceiverId == contact.PlayerId ? "COMPLETED" : "COMPLETED_OTHER")
                    : "INTERCEPTED_OPP";
                var hitXZ = new Vector2(contact.BallPosition.X, contact.BallPosition.Z);
                float distToTarget = Vector2.Distance(hitXZ, _activePass.PlannedTargetXZ);
                ResolveActivePass(
                    contact.Tick,
                    outcome,
                    $"by #{contact.PlayerId}({contact.Kind}) at ({hitXZ.X:F1},{hitXZ.Y:F1}) dTarget={distToTarget:F1}m");
            }
            else if (contact.Kind != BallContactKind.Kick)
            {
                ResolveActivePass(contact.Tick, "PASSER_RETOUCH", $"kind={contact.Kind}");
            }
        }

        if (contact.Kind == BallContactKind.Kick &&
            (KickIntents.IsPass(contact.Intent) || contact.IntendedReceiverId.HasValue))
        {
            StartPassRecord(contact);
        }
    }

    private void StartPassRecord(in BallContactEvent contact)
    {
        FootballerState? passer = FindPlayer(contact.PlayerId);
        if (passer is null) return;

        int? recvId = contact.IntendedReceiverId;
        FootballerState? receiver = recvId is int id ? FindPlayer(id) : null;
        FootballerState? opponent = FindFirstOpponent(passer.Team);

        var originXZ = new Vector2(contact.BallPosition.X, contact.BallPosition.Z);
        Vector2 targetXZ = receiver is not null
            ? new Vector2(receiver.Position.X, receiver.Position.Z)
            : originXZ + new Vector2(10f, 0f);

        string actionName = contact.Intent.ToString();
        string variantTag = contact.Intent.ToString();
        float utilityScore = 0f;
        ValueTerms terms = default;
        float kickPower01 = passer.LastCommand.KickPower01;
        var runnerUps = new List<string>(4);
        var refusals = new List<string>(4);

        if (TryGetDiagnosticAi(passer.Id, out TacticalUtilityAiController? ai, out UtilityCandidate sel) && ai is not null)
        {
            actionName = sel.ActionName;
            variantTag = string.IsNullOrEmpty(sel.Key.TargetTag) ? sel.ActionName : sel.Key.TargetTag;
            utilityScore = sel.UtilityScore;
            terms = sel.Terms;
            if (sel.Command.KickPower01 > 0f) kickPower01 = sel.Command.KickPower01;
            if (sel.TargetXZ is Vector3 txz) targetXZ = new Vector2(txz.X, txz.Z);

            // Top 4 runner-up candidates for comparison (Pass / Carry / Dribble).
            var others = new List<UtilityCandidate>(ai.LastCandidates.Count);
            for (int i = 0; i < ai.LastCandidates.Count; i++)
            {
                UtilityCandidate c = ai.LastCandidates[i];
                if (c.Key == sel.Key) continue;
                others.Add(c);
            }
            others.Sort((a, b) => b.UtilityScore.CompareTo(a.UtilityScore));
            int take = Math.Min(4, others.Count);
            for (int i = 0; i < take; i++)
            {
                UtilityCandidate c = others[i];
                string tag = string.IsNullOrEmpty(c.Key.TargetTag) ? c.ActionName : $"{c.ActionName}:{c.Key.TargetTag}";
                string tStr = c.Terms.IsPresent
                    ? $"P={c.Terms.Probability01:F2} G={c.Terms.Gain:F2} L={c.Terms.Loss:F2} Pr={c.Terms.Preference:+0.00;-0.00}"
                    : "heur";
                runnerUps.Add($"{tag}(#{c.Key.TargetPlayerId})={c.UtilityScore:F2} [{tStr}]");
            }

            int rejTake = Math.Min(6, ai.RejectionCount);
            for (int i = 0; i < rejTake; i++)
            {
                CandidateRejection r = ai.GetRejection(i);
                refusals.Add($"#{r.TargetPlayerId}:{r.Reason}");
            }
        }

        var launchVelXZ = new Vector2(_engine.Ball.Velocity.X, _engine.Ball.Velocity.Z);
        float launchSpeed = launchVelXZ.Length();

        bool contractLive = false;
        string contractSummary = "none";
        if (_engine.Communication.Combinations.TryGetReceiverContract(passer.Team, passer.Id, contact.Tick, out CombinationContract recvC))
        {
            contractLive = true;
            contractSummary = $"AS_RECV {recvC.Describe()}";
        }
        else if (_engine.Communication.Combinations.TryGetInitiatorContract(passer.Team, passer.Id, contact.Tick, out CombinationContract initC))
        {
            contractLive = true;
            contractSummary = $"AS_INIT {initC.Describe()}";
        }

        // Simulate ball physics forward from the exact post-kick state to measure Ball ETA & resting point.
        SimulateBallFlight(
            targetXZ,
            originXZ,
            out float ballEta,
            out float closestApproach,
            out Vector2 restingXZ,
            out float overrunMeters,
            out bool wouldLeavePitch);

        float recvEta = -1f;
        Vector2 recvStartXZ = targetXZ;
        Vector2 recvStartVelXZ = Vector2.Zero;
        float recvStartDist = 0f;
        if (receiver is not null)
        {
            recvStartXZ = new Vector2(receiver.Position.X, receiver.Position.Z);
            recvStartVelXZ = new Vector2(receiver.Velocity.X, receiver.Velocity.Z);
            recvStartDist = Vector2.Distance(recvStartXZ, targetXZ);
            ReachEstimate est = TimeToReachModel.ToPoint(
                ReachKinematics.From(receiver), targetXZ, horizonSeconds: 8f, sprint: true);
            recvEta = est.Reachable ? est.Seconds : -1f;
        }

        float deltaEta = ballEta >= 0f && recvEta >= 0f ? ballEta - recvEta : float.NaN;

        var record = new PassRecord
        {
            SequenceNumber = _passes.Count + 1,
            KickTick = contact.Tick,
            PasserId = passer.Id,
            PasserShirt = passer.ShirtNumber,
            ReceiverId = recvId,
            ReceiverShirt = receiver?.ShirtNumber ?? 0,
            Intent = contact.Intent,
            CandidateAction = actionName,
            VariantTag = variantTag,
            UtilityScore = utilityScore,
            Terms = terms,
            KickPower01 = kickPower01,
            LaunchSpeedMps = launchSpeed,
            WasOneTwoContractLive = contractLive,
            ContractSummary = contractSummary,
            BallOriginXZ = originXZ,
            PlannedTargetXZ = targetXZ,
            PasserPosXZ = new Vector2(passer.Position.X, passer.Position.Z),
            ReceiverStartXZ = recvStartXZ,
            ReceiverStartVelXZ = recvStartVelXZ,
            StaticOppXZ = opponent is not null ? new Vector2(opponent.Position.X, opponent.Position.Z) : Vector2.Zero,
            PlannedDistanceMeters = Vector2.Distance(originXZ, targetXZ),
            ReceiverStartDistToTargetMeters = recvStartDist,
            BallEtaSeconds = ballEta,
            BallClosestApproachToTargetMeters = closestApproach,
            ReceiverEtaSeconds = recvEta,
            DeltaEtaSeconds = deltaEta,
            RestingPointXZ = restingXZ,
            OverrunPastTargetMeters = overrunMeters,
            WouldLeavePitch = wouldLeavePitch
        };
        record.RunnerUps.AddRange(runnerUps);
        record.Refusals.AddRange(refusals);

        _passes.Add(record);
        _activePass = record;

        string deltaStr = float.IsFinite(deltaEta) ? $"{deltaEta:+0.00;-0.00}s" : "n/a";
        string earlyFlag = float.IsFinite(deltaEta) && deltaEta < -0.15f ? " [BALL_EARLY!]" : "";
        _timeline.Add(
            $"t={contact.Tick,5} PASS #{record.SequenceNumber,-2} #{passer.ShirtNumber}->#{record.ReceiverShirt} " +
            $"tag={variantTag} intent={contact.Intent} pwr={kickPower01:F2} spd={launchSpeed:F1}m/s " +
            $"dist={record.PlannedDistanceMeters:F1}m ballEta={FormatSec(ballEta)} recvEta={FormatSec(recvEta)} dEta={deltaStr} " +
            $"overrun={overrunMeters:+0.0;-0.0}m{(wouldLeavePitch ? "(OUT)" : "")}{earlyFlag}");
    }

    private void ResolveActivePass(int tick, string outcome, string detail)
    {
        if (_activePass is null || _activePass.Resolved) return;

        _activePass.Resolved = true;
        _activePass.ResolvedTick = tick;
        _activePass.Outcome = outcome;
        _activePass.OutcomeDetail = detail;

        if (_activePass.ReceiverId is int rid && FindPlayer(rid) is FootballerState recv)
        {
            _activePass.ReceiverDistToTargetAtResolveMeters = Vector2.Distance(
                new Vector2(recv.Position.X, recv.Position.Z),
                _activePass.PlannedTargetXZ);
        }

        _timeline.Add(
            $"t={tick,5} PASS #{_activePass.SequenceNumber,-2} RESULT={outcome} ({detail}) " +
            $"minBallToRecv={(_activePass.MinBallToReceiverMeters < 100f ? $"{_activePass.MinBallToReceiverMeters:F2}m" : "n/a")} " +
            $"recvAct={_activePass.ReceiverLastAction} recvRef={_activePass.ReceiverLastRefusal}");
        _activePass = null;
    }

    private void SimulateBallFlight(
        Vector2 targetXZ,
        Vector2 originXZ,
        out float ballEtaSeconds,
        out float closestApproachMeters,
        out Vector2 restingXZ,
        out float overrunPastTargetMeters,
        out bool wouldLeavePitch)
    {
        ballEtaSeconds = -1f;
        closestApproachMeters = float.MaxValue;
        restingXZ = originXZ;
        overrunPastTargetMeters = 0f;
        wouldLeavePitch = false;

        BallState clone = _engine.Ball.Clone();
        clone.HeldByPlayerId = null;

        float goalPlane = _engine.Pitch.HalfLength + _ballSolver.Parameters.Radius;
        float touchPlane = _engine.Pitch.HalfWidth + _ballSolver.Parameters.Radius;
        float restingHeight = _ballSolver.Parameters.Radius + 0.01f;

        for (int step = 0; step <= FlightMaxSteps; step++)
        {
            if (step > 0) _ballSolver.Step(clone, FlightStepSeconds);

            float t = step * FlightStepSeconds;
            var posXZ = new Vector2(clone.Position.X, clone.Position.Z);
            float dist = Vector2.Distance(posXZ, targetXZ);
            if (dist < closestApproachMeters)
            {
                closestApproachMeters = dist;
                ballEtaSeconds = t;
            }

            if (!float.IsFinite(clone.Position.X) || !float.IsFinite(clone.Velocity.X))
                break;

            if (MathF.Abs(clone.Position.X) > goalPlane || MathF.Abs(clone.Position.Z) > touchPlane)
            {
                restingXZ = new Vector2(
                    Math.Clamp(clone.Position.X, -_engine.Pitch.HalfLength, _engine.Pitch.HalfLength),
                    Math.Clamp(clone.Position.Z, -_engine.Pitch.HalfWidth, _engine.Pitch.HalfWidth));
                wouldLeavePitch = true;
                break;
            }

            float speed = new Vector2(clone.Velocity.X, clone.Velocity.Z).Length();
            bool grounded = clone.Position.Y <= restingHeight && MathF.Abs(clone.Velocity.Y) <= 0.05f;
            if (grounded && speed <= _ballSolver.Parameters.StopVelocityEpsilon)
            {
                restingXZ = posXZ;
                break;
            }

            restingXZ = posXZ;
        }

        if (closestApproachMeters > 3.5f) ballEtaSeconds = -1f;

        Vector2 passSeg = targetXZ - originXZ;
        float passLen = passSeg.Length();
        overrunPastTargetMeters = passLen > 1e-3f
            ? Vector2.Dot(restingXZ - targetXZ, passSeg / passLen)
            : Vector2.Distance(restingXZ, targetXZ);
    }

    private FootballerState? FindPlayer(int id)
    {
        IReadOnlyList<FootballerState> players = _engine.Players;
        for (int i = 0; i < players.Count; i++)
            if (players[i].Id == id) return players[i];
        return null;
    }

    private FootballerState? FindFirstOpponent(TeamId team)
    {
        IReadOnlyList<FootballerState> players = _engine.Players;
        for (int i = 0; i < players.Count; i++)
            if (players[i].Team != team && players[i].IsActiveOnPitch) return players[i];
        return null;
    }

    /// <summary>Formats a concise, machine- and human-readable UTF-8 diagnostic report.</summary>
    public string BuildReport()
    {
        var sb = new StringBuilder(4096);
        CombinationCoordinator combos = _engine.Communication.Combinations;

        sb.AppendLine($"=== One-Two / Tight-Space Debug Report ({SimulationVersion.Tag}) ===");
        sb.AppendLine($"Scenario     : {_scenarioLabel}");
        sb.AppendLine($"Ticks run    : {_engine.CurrentTick} ({_engine.CurrentTick / 60f:F2}s)");
        sb.AppendLine($"Combinations : published={combos.PublishedCount} (OneTwo={combos.CountOfPublished(CombinationKind.OneTwo)}), " +
                      $"continued={combos.ContinuedCount} (OneTwo={combos.CountOfContinued(CombinationKind.OneTwo)}), " +
                      $"expired={combos.CountOfEnd(CombinationEndReason.Expired)}, " +
                      $"abandonedInit={combos.CountOfEnd(CombinationEndReason.AbandonedByInitiator)}, " +
                      $"abandonedRecv={combos.CountOfEnd(CombinationEndReason.AbandonedByReceiver)}, " +
                      $"possEnded={combos.CountOfEnd(CombinationEndReason.PossessionEnded)}");
        sb.AppendLine($"Passes       : total={_passes.Count}, completed={CompletedPasses}, ballEarly(dEta<-0.15s)={EarlyBallPasses}");
        sb.AppendLine();

        sb.AppendLine("--- PASS TABLE ---");
        sb.AppendLine("No  Tick  Pass      Tag         Pwr  Spd   Dist  BallETA RecvETA dETA   Overrun Outcome");
        for (int i = 0; i < _passes.Count; i++)
        {
            PassRecord p = _passes[i];
            string dEta = float.IsFinite(p.DeltaEtaSeconds)
                ? p.DeltaEtaSeconds.ToString("+0.00;-0.00", CultureInfo.InvariantCulture)
                : "  n/a";
            string over = $"{p.OverrunPastTargetMeters:+0.0;-0.0}m{(p.WouldLeavePitch ? "*" : "")}";
            sb.AppendLine(
                $"#{p.SequenceNumber,-2} {p.KickTick,5} #{p.PasserShirt,2}->#{p.ReceiverShirt,-2}  " +
                $"{p.VariantTag,-11} {p.KickPower01,4:F2} {p.LaunchSpeedMps,5:F1} {p.PlannedDistanceMeters,5:F1} " +
                $"{FormatSec(p.BallEtaSeconds),7} {FormatSec(p.ReceiverEtaSeconds),7} {dEta,6} {over,7} {p.Outcome}");
        }

        sb.AppendLine();
        sb.AppendLine("--- PASS FORENSICS ---");
        for (int i = 0; i < _passes.Count; i++)
        {
            PassRecord p = _passes[i];
            string termsStr = p.Terms.IsPresent
                ? $"P={p.Terms.Probability01:F2} G={p.Terms.Gain:F2} L={p.Terms.Loss:F2} Pref={p.Terms.Preference:+0.00;-0.00}"
                : "heuristic";
            sb.AppendLine(
                $"Pass #{p.SequenceNumber} @ t={p.KickTick} ({p.KickTick / 60f:F2}s): " +
                $"#{p.PasserShirt}(id {p.PasserId}) -> #{p.ReceiverShirt}(id {p.ReceiverId ?? 0}) " +
                $"action={p.CandidateAction} tag={p.VariantTag} intent={p.Intent} score={p.UtilityScore:F2} [{termsStr}]");
            sb.AppendLine(
                $"  Geom     : passer=({p.PasserPosXZ.X:F1},{p.PasserPosXZ.Y:F1}) origin=({p.BallOriginXZ.X:F1},{p.BallOriginXZ.Y:F1}) " +
                $"target=({p.PlannedTargetXZ.X:F1},{p.PlannedTargetXZ.Y:F1}) recv=({p.ReceiverStartXZ.X:F1},{p.ReceiverStartXZ.Y:F1}) " +
                $"recvVel=({p.ReceiverStartVelXZ.X:F1},{p.ReceiverStartVelXZ.Y:F1}) opp=({p.StaticOppXZ.X:F1},{p.StaticOppXZ.Y:F1})");
            sb.AppendLine(
                $"  Timing   : pwr={p.KickPower01:F2} spd={p.LaunchSpeedMps:F1}m/s dist={p.PlannedDistanceMeters:F1}m recvStartToTgt={p.ReceiverStartDistToTargetMeters:F1}m " +
                $"ballETA={FormatSec(p.BallEtaSeconds)}(closest={p.BallClosestApproachToTargetMeters:F2}m) recvETA={FormatSec(p.ReceiverEtaSeconds)} " +
                $"dETA={(float.IsFinite(p.DeltaEtaSeconds) ? $"{p.DeltaEtaSeconds:+0.00;-0.00}s" : "n/a")} " +
                $"rest=({p.RestingPointXZ.X:F1},{p.RestingPointXZ.Y:F1}) overrun={p.OverrunPastTargetMeters:+0.0;-0.0}m{(p.WouldLeavePitch ? " [OUT]" : "")}");
            sb.AppendLine($"  Contract : {p.ContractSummary}");
            sb.AppendLine(
                $"  Outcome  : {p.Outcome} ({p.OutcomeDetail}) | minBallToRecv={(p.MinBallToReceiverMeters < 100f ? $"{p.MinBallToReceiverMeters:F2}m" : "n/a")} " +
                $"recvDistToTgtAtEnd={p.ReceiverDistToTargetAtResolveMeters:F2}m recvAct={p.ReceiverLastAction} recvRef={p.ReceiverLastRefusal}");
            if (p.RunnerUps.Count > 0)
                sb.AppendLine($"  RunnerUp : {string.Join(" | ", p.RunnerUps)}");
            if (p.Refusals.Count > 0)
                sb.AppendLine($"  Refused  : {string.Join(", ", p.Refusals)}");
        }

        sb.AppendLine();
        sb.AppendLine("--- EVENT TIMELINE ---");
        for (int i = 0; i < _timeline.Count; i++)
            sb.AppendLine("  " + _timeline[i]);

        if (_snapshots.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("--- PERIODIC AI SNAPSHOTS ---");
            for (int i = 0; i < _snapshots.Count; i++)
                sb.AppendLine("  " + _snapshots[i]);
        }

        return sb.ToString();
    }

    private void ObservePeriodicSnapshot(int tick)
    {
        var line = new StringBuilder(256);
        line.Append($"t={tick,4} ball=({_engine.Ball.Position.X:F1},{_engine.Ball.Position.Z:F1}) poss={_engine.Possession.State}(#{_engine.Possession.ControllingPlayerId ?? 0})");

        IReadOnlyList<FootballerState> players = _engine.Players;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState p = players[i];
            if (p.Team != TeamId.Home) continue;

            string act = "?";
            string extra = string.Empty;
            if (TryGetDiagnosticAi(p.Id, out TacticalUtilityAiController? ai, out UtilityCandidate sel) && ai is not null)
            {
                string tag = string.IsNullOrEmpty(sel.Key.TargetTag) ? sel.ActionName : $"{sel.ActionName}:{sel.Key.TargetTag}";
                act = $"{tag}={sel.UtilityScore:F2}";
                if (_engine.Possession.ControllingPlayerId == p.Id)
                {
                    float bestPass = float.NegativeInfinity;
                    string bestPassTag = "none";
                    for (int c = 0; c < ai.LastCandidates.Count; c++)
                    {
                        UtilityCandidate cand = ai.LastCandidates[c];
                        if (cand.Key.Kind == CandidateKind.Pass && cand.UtilityScore > bestPass)
                        {
                            bestPass = cand.UtilityScore;
                            bestPassTag = $"{cand.Key.TargetTag}({cand.UtilityScore:F2})";
                        }
                    }

                    string rej = string.Empty;
                    if (ai.RejectionCount > 0)
                    {
                        var rList = new List<string>(ai.RejectionCount);
                        for (int r = 0; r < Math.Min(3, ai.RejectionCount); r++)
                            rList.Add(ai.GetRejection(r).Reason);
                        rej = " rej=" + string.Join(",", rList);
                    }
                    extra = $" bestPass={bestPassTag}{rej}";
                }
            }

            line.Append($" | #{p.ShirtNumber}@({p.Position.X:F1},{p.Position.Z:F1})[{act}{extra}]");
        }

        _snapshots.Add(line.ToString());
    }

    private bool TryGetDiagnosticAi(
        int playerId,
        out TacticalUtilityAiController? ai,
        out UtilityCandidate selected)
    {
        IFootballerController ctrl = _engine.GetController(playerId);
        if (ctrl is TacticalUtilityAiController direct)
        {
            ai = direct;
            selected = direct.LastSelected;
            return true;
        }
        if (ctrl is IDiagnosticAiController wrapped)
        {
            ai = wrapped.InnerAi;
            selected = wrapped.EffectiveSelected;
            return true;
        }
        ai = null;
        selected = default;
        return false;
    }

    /// <summary>Writes <see cref="BuildReport"/> to a UTF-8 file, creating parent directories if needed.</summary>
    public void WriteReportToFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        string? directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.WriteAllText(filePath, BuildReport(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static string FormatSec(float seconds) =>
        float.IsFinite(seconds) && seconds >= 0f
            ? string.Format(CultureInfo.InvariantCulture, "{0:F2}s", seconds)
            : "n/a";
}
