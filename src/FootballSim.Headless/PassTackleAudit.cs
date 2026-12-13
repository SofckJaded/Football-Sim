using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;

namespace FootballSim.Headless;

/// <summary>
/// Diagnostic audit (<c>--pass-tackle-audit [halfSeconds=150] [seed=20260818]</c>) that breaks down every
/// executed pass (by tag, forward progression, and failure mode) and every executed tackle (by carrier action,
/// hold duration, available pass alternatives, perception sighting error, and tackler angle).
/// Pure observation on top of <see cref="MatchSimulationEngine"/>; mutates nothing in the simulation.
/// </summary>
internal static class PassTackleAudit
{
    private sealed class ActivePass
    {
        public int Tick;
        public TeamId Team;
        public int PasserId;
        public int? IntendedReceiverId;
        public KickIntentType Intent;
        public string Tag = "Other";
        public float PredictedProb01;
        public float SelectedScore;
        public Vector2 OriginXZ;
        public Vector2 TargetXZ;
        public Vector2 AimDirXZ;
        public float PlannedDist;
        public float ForwardGain;
        public float LaunchSpeed;
        public bool IsRestart;
        public Vector2 ReceiverStartXZ;
        public float ReceiverStartDistToTarget;
        public float MinBallToRecvDist = float.MaxValue;
        public string RecvLastAction = "";
        public string RecvLastRefusal = "";
    }

    private sealed class PassBucket
    {
        public int Attempted;
        public int CompletedIntended;
        public int CompletedOther;
        public int FailCloseLaunch;
        public int FailMidLane;
        public int FailArrival;
        public int FailRollPast;
        public int FailKeeper;
        public int FailOutOrExpire;
        public int FailUnknown;

        public int Completed => CompletedIntended + CompletedOther;
        public int Failed => Attempted - Completed;
    }

    public static bool Run(string[] args)
    {
        float halfSeconds = args.Length > 1 && float.TryParse(args[1], out float reqHalf) && reqHalf > 0f
            ? reqHalf
            : 150f;
        ulong seed = args.Length > 2 && ulong.TryParse(args[2], out ulong reqSeed)
            ? reqSeed
            : 20260818UL;

        var pitch = new PitchDimensions();
        var config = new PreMatchConfig
        {
            Seed = seed,
            PlayersPerTeam = 11,
            HalfDurationSeconds = halfSeconds,
            HomeProfile = TeamTacticalProfile.PossessionControl,
            AwayProfile = TeamTacticalProfile.DirectCounterattack
        };

        var engine = new MatchSimulationEngine(config);
        int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;

        var byTag = new Dictionary<string, PassBucket>(StringComparer.Ordinal);
        var progressiveBucket = new PassBucket();
        var allBucket = new PassBucket();
        var failedSamples = new List<string>(64);
        var receiverAwayWarnings = 0;

        ActivePass? activePass = null;
        int passFlightTicks = 0;
        float minReceiverDistToTarget = float.MaxValue;
        bool receiverMovedAway = false;

        // Tackle diagnostics
        int totalTacklesOnCarrier = 0;
        int tacklesOnLooseOrPass = 0;
        int tackleCleanWinsOnCarrier = 0;
        int tackleSpillsOnCarrier = 0;
        int tackleMissedLungesOnCarrier = 0;
        int rearShieldTackleAttempts = 0;
        int rearShieldCleanDispossessions = 0;
        var tackleByAction = new Dictionary<string, int>(StringComparer.Ordinal);
        int holdInstant0to5 = 0, holdEarly6to20 = 0, holdMid21to45 = 0, holdLong46Plus = 0;
        int hadAnyPassCandidate = 0, hadGoodPassOver040 = 0, hadSafePassOver030 = 0, noPassCandidate = 0;
        int tacklerFromFront = 0, tacklerFromSide = 0, tacklerFromBehind = 0;
        int tacklerUnseenOrStale = 0, tacklerPosErrOver1m = 0;
        int carryTurnOver60Deg = 0;
        int carryScoreBeatBestPass = 0;
        var tackleSamples = new List<string>(64);

        // Batch 5.1: Dribble-move, role hold-time, and OneTwo diagnostics
        int closeControlTicks = 0;
        int bodyFeintAttempts = 0;
        int cutBackAttempts = 0;
        int knockOnAttempts = 0;
        int takeOnBeats = 0;
        int unpromptedControlDrops = 0;
        int carrierOffBallAbandonTicks = 0;
        var unpromptedDropSamples = new List<string>(25);
        var dribbleMovesByRole = new Dictionary<TacticalRole, int>();
        var roleHoldTicksSum = new Dictionary<TacticalRole, long>();
        var roleHoldSpells = new Dictionary<TacticalRole, int>();
        int prevFeintOwnerId = -1;
        DribbleKind prevFeintKind = DribbleKind.None;
        bool activeTakeOnSpell = false;
        int activeTakeOnStartTick = -1;
        TeamId activeTakeOnTeam = default;

        int prevCarrierId = -1;
        TacticalRole prevCarrierRole = default;
        int carrierHoldTicks = 0;
        string prevCarrierAction = "None";
        string prevCarrierExecDiag = "None";
        float prevCarrierCommitRem = 0f;

        var tickContacts = new List<BallContactEvent>(8);

        PassBucket Bucket(string tag)
        {
            if (!byTag.TryGetValue(tag, out PassBucket? b))
            {
                b = new PassBucket();
                byTag[tag] = b;
            }
            return b;
        }

        void RecordPassFailure(ActivePass pass, string reason, string detail)
        {
            PassBucket tagB = Bucket(pass.Tag);
            bool prog = pass.ForwardGain >= 4.0f;

            void Apply(PassBucket b)
            {
                switch (reason)
                {
                    case "CloseLaunch": b.FailCloseLaunch++; break;
                    case "MidLane": b.FailMidLane++; break;
                    case "Arrival": b.FailArrival++; break;
                    case "RollPast": b.FailRollPast++; break;
                    case "Keeper": b.FailKeeper++; break;
                    case "Out/Exp": b.FailOutOrExpire++; break;
                    default: b.FailUnknown++; break;
                }
            }

            Apply(tagB);
            Apply(allBucket);
            if (prog) Apply(progressiveBucket);

            if (failedSamples.Count < 25 && (!pass.IsRestart || prog))
            {
                string awayFlag = receiverMovedAway ? " [RECV_MOVED_AWAY]" : "";
                failedSamples.Add(
                    $"  t={pass.Tick,5} {pass.Team,-4} {pass.Tag,-9} {pass.Intent,-11} #{pass.PasserId,2}->#{pass.IntendedReceiverId ?? 0,2} " +
                    $"dist={pass.PlannedDist,4:F1}m fwd={pass.ForwardGain,+5:F1}m spd={pass.LaunchSpeed,4:F1}m/s P={pass.PredictedProb01 * 100f,3:F0}% " +
                    $"rStartD={pass.ReceiverStartDistToTarget:F1}m minBallR={pass.MinBallToRecvDist:F1}m rAct={pass.RecvLastAction} rRef={pass.RecvLastRefusal} " +
                    $"FAIL={reason,-11} {detail}{awayFlag}");
            }
        }

        void RecordPassComplete(ActivePass pass, int collectorId)
        {
            bool intended = pass.IntendedReceiverId.HasValue && collectorId == pass.IntendedReceiverId.Value;
            PassBucket tagB = Bucket(pass.Tag);
            bool prog = pass.ForwardGain >= 4.0f;

            void Apply(PassBucket b)
            {
                if (intended) b.CompletedIntended++;
                else b.CompletedOther++;
            }

            Apply(tagB);
            Apply(allBucket);
            if (prog) Apply(progressiveBucket);
        }

        void CloseCarrierHoldSpell()
        {
            if (prevCarrierId > 0 && carrierHoldTicks > 0)
            {
                roleHoldTicksSum[prevCarrierRole] = roleHoldTicksSum.GetValueOrDefault(prevCarrierRole) + carrierHoldTicks;
                roleHoldSpells[prevCarrierRole] = roleHoldSpells.GetValueOrDefault(prevCarrierRole) + 1;
            }
        }

        for (int t = 0; t < maxTicks; t++)
        {
            BallPossessionSnapshot prePoss = engine.Possession;
            if (prePoss.State == BallControlState.Controlled && prePoss.ControllingPlayerId is int cid)
            {
                if (cid == prevCarrierId)
                {
                    carrierHoldTicks++;
                }
                else
                {
                    CloseCarrierHoldSpell();
                    prevCarrierId = cid;
                    FootballerState? newCarrier = FindPlayer(engine.Players, cid);
                    prevCarrierRole = newCarrier?.Role ?? default;
                    carrierHoldTicks = 1;
                }

                if (engine.GetController(cid) is TacticalUtilityAiController prevAi)
                {
                    prevCarrierAction = prevAi.LastSelected.ActionName;
                    prevCarrierCommitRem = prevAi.CommitmentRemainingSeconds;
                    if (prevAi.LastSelected.Key.Kind is CandidateKind.Run or CandidateKind.Job or CandidateKind.Shape)
                        carrierOffBallAbandonTicks++;
                }
                else
                {
                    prevCarrierAction = "NonAI";
                    prevCarrierCommitRem = 0f;
                }
                FootballerState? preCarrier = FindPlayer(engine.Players, cid);
                prevCarrierExecDiag = preCarrier?.LastExecutionDiagnostic ?? "None";
            }
            else
            {
                CloseCarrierHoldSpell();
                prevCarrierId = -1;
                carrierHoldTicks = 0;
                prevCarrierAction = "None";
                prevCarrierExecDiag = "None";
                prevCarrierCommitRem = 0f;
            }

            engine.StepTick();
            int tick = engine.CurrentTick;

            if (engine.Rules.Phase == MatchPhase.FullTime) break;

            if (engine.Rules.IsPlaySuspended)
            {
                if (activePass is not null)
                {
                    RecordPassFailure(activePass, "Out/Exp", $"phase={engine.Rules.Phase} after {passFlightTicks / 60f:F2}s");
                    activePass = null;
                }
                activeTakeOnSpell = false;
                continue;
            }

            // Batch 5.1: track physical dribble moves & successful 1v1 take-on beats.
            BallPossessionSnapshot postPoss = engine.Possession;
            if (postPoss.State == BallControlState.Controlled && postPoss.ControllingPlayerId is int liveCid)
            {
                FootballerState? liveCarrier = FindPlayer(engine.Players, liveCid);
                if (liveCarrier is not null)
                {
                    if (liveCarrier.ActiveDribbleMove == DribbleKind.CloseControl)
                        closeControlTicks++;

                    bool isOneShot = liveCarrier.ActiveDribbleMove is DribbleKind.BodyFeintLeft
                        or DribbleKind.BodyFeintRight
                        or DribbleKind.CutBack
                        or DribbleKind.KnockOn;
                    if (isOneShot && (liveCid != prevFeintOwnerId || liveCarrier.ActiveDribbleMove != prevFeintKind))
                    {
                        if (liveCarrier.ActiveDribbleMove is DribbleKind.BodyFeintLeft or DribbleKind.BodyFeintRight)
                            bodyFeintAttempts++;
                        else if (liveCarrier.ActiveDribbleMove == DribbleKind.CutBack)
                            cutBackAttempts++;
                        else if (liveCarrier.ActiveDribbleMove == DribbleKind.KnockOn)
                            knockOnAttempts++;

                        dribbleMovesByRole[liveCarrier.Role] = dribbleMovesByRole.GetValueOrDefault(liveCarrier.Role) + 1;
                        prevFeintOwnerId = liveCid;
                        prevFeintKind = liveCarrier.ActiveDribbleMove;
                        activeTakeOnSpell = true;
                        activeTakeOnStartTick = tick;
                        activeTakeOnTeam = liveCarrier.Team;
                    }
                    else if (!isOneShot && liveCid == prevFeintOwnerId)
                    {
                        prevFeintKind = DribbleKind.None;
                    }
                }
            }
            else
            {
                prevFeintOwnerId = -1;
                prevFeintKind = DribbleKind.None;
            }

            if (activeTakeOnSpell)
            {
                if (postPoss.PossessionTeam != activeTakeOnTeam)
                {
                    activeTakeOnSpell = false;
                }
                else if (tick - activeTakeOnStartTick >= 35)
                {
                    // Retained team possession cleanly >= 0.58 s after executing a 1v1 move without losing the ball.
                    if (postPoss.PossessionTeam == activeTakeOnTeam)
                        takeOnBeats++;
                    activeTakeOnSpell = false;
                }
            }

            // Batch 5.1: count missed standing tackle lunges against controlled carriers (including rear-shield resists).
            IReadOnlyList<BallContactAttempt> attempts = engine.LastContactAttempts;
            for (int ai = 0; ai < attempts.Count; ai++)
            {
                BallContactAttempt att = attempts[ai];
                if (att.Tick != tick || !att.WantedTackle || att.Reason != ContactRejectionReason.TackleMissed)
                    continue;
                if (prePoss.State == BallControlState.Controlled &&
                    prePoss.ControllingPlayerId is int missVictimId &&
                    prePoss.PossessionTeam != att.Team)
                {
                    tackleMissedLungesOnCarrier++;
                    FootballerState? missVictim = FindPlayer(engine.Players, missVictimId);
                    FootballerState? missTackler = FindPlayer(engine.Players, att.PlayerId);
                    if (missVictim is not null && missTackler is not null && missVictim.LastCommand.ShieldBall)
                    {
                        Vector2 toT = new(missTackler.Position.X - missVictim.Position.X, missTackler.Position.Z - missVictim.Position.Z);
                        float d = toT.Length();
                        if (d > 1e-4f)
                        {
                            float dot = Math.Clamp(Vector2.Dot(missVictim.FacingXZ, toT / d), -1f, 1f);
                            if (MathF.Acos(dot) * (180f / MathF.PI) > 120f)
                                rearShieldTackleAttempts++;
                        }
                    }
                }
            }

            if (activePass is not null)
            {
                passFlightTicks++;
                if (activePass.IntendedReceiverId is int rid)
                {
                    FootballerState? recv = FindPlayer(engine.Players, rid);
                    if (recv is not null)
                    {
                        Vector2 rXZ = new(recv.Position.X, recv.Position.Z);
                        Vector2 bXZ = new(engine.Ball.Position.X, engine.Ball.Position.Z);
                        float dBall = Vector2.Distance(rXZ, bXZ);
                        if (dBall < activePass.MinBallToRecvDist) activePass.MinBallToRecvDist = dBall;
                        if (engine.GetController(rid) is TacticalUtilityAiController rAi)
                            activePass.RecvLastAction = rAi.LastSelected.ActionName;
                        IReadOnlyList<BallContactAttempt> rAttempts = engine.LastContactAttempts;
                        for (int ri = 0; ri < rAttempts.Count; ri++)
                        {
                            if (rAttempts[ri].PlayerId == rid && !rAttempts[ri].Executed)
                                activePass.RecvLastRefusal = rAttempts[ri].Reason.ToString();
                        }
                        float dTarget = Vector2.Distance(rXZ, activePass.TargetXZ);
                        if (dTarget < minReceiverDistToTarget) minReceiverDistToTarget = dTarget;
                        if (passFlightTicks >= 12 && dTarget > activePass.ReceiverStartDistToTarget + 2.5f && dTarget > 4.0f)
                        {
                            if (!receiverMovedAway) receiverAwayWarnings++;
                            receiverMovedAway = true;
                        }
                    }
                }
            }

            tickContacts.Clear();
            IReadOnlyList<BallContactEvent> log = engine.ContactLog;
            for (int i = log.Count - 1; i >= 0; i--)
            {
                BallContactEvent ev = log[i];
                if (ev.Tick < tick) break;
                if (ev.Tick == tick) tickContacts.Add(ev);
            }

            if (prePoss.State == BallControlState.Controlled &&
                prePoss.ControllingPlayerId is int droppedCarrierId &&
                postPoss.State == BallControlState.Loose)
            {
                bool hadKickTackleOrSave = false;
                for (int ci = 0; ci < tickContacts.Count; ci++)
                {
                    if (tickContacts[ci].Kind is BallContactKind.Kick or BallContactKind.Tackle or BallContactKind.Save)
                    {
                        hadKickTackleOrSave = true;
                        break;
                    }
                }
                if (!hadKickTackleOrSave)
                {
                    unpromptedControlDrops++;
                    if (unpromptedDropSamples.Count < 25)
                    {
                        FootballerState? dropper = FindPlayer(engine.Players, droppedCarrierId);
                        float dist = dropper is not null
                            ? Vector2.Distance(new Vector2(dropper.Position.X, dropper.Position.Z),
                                new Vector2(engine.Ball.Position.X, engine.Ball.Position.Z))
                            : -1f;
                        float ballSpd = new Vector2(engine.Ball.Velocity.X, engine.Ball.Velocity.Z).Length();
                        string liveAct = engine.GetController(droppedCarrierId) is TacticalUtilityAiController dAi
                            ? dAi.LastSelected.ActionName
                            : "NonAI";
                        unpromptedDropSamples.Add(
                            $"  t={tick,5} #{droppedCarrierId,2}({dropper?.Role,-10}) hold={carrierHoldTicks,2}t " +
                            $"dist={dist:F2}m ballSpd={ballSpd:F1}m/s prevExec={prevCarrierExecDiag,-22} " +
                            $"prevAct={prevCarrierAction,-18} liveAct={liveAct,-18} move={dropper?.ActiveDribbleMove}/{dropper?.FeintPhase}");
                    }
                }
            }

            for (int i = tickContacts.Count - 1; i >= 0; i--)
            {
                BallContactEvent c = tickContacts[i];

                // 1. Evaluate active pass resolution
                if (activePass is not null)
                {
                    if (c.Team == activePass.Team && c.PlayerId != activePass.PasserId)
                    {
                        RecordPassComplete(activePass, c.PlayerId);
                        activePass = null;
                    }
                    else if (c.Team != activePass.Team)
                    {
                        Vector2 hitXZ = new(c.BallPosition.X, c.BallPosition.Z);
                        float along = Vector2.Dot(hitXZ - activePass.OriginXZ, activePass.AimDirXZ);
                        float distFromTarget = Vector2.Distance(hitXZ, activePass.TargetXZ);
                        float pastTarget = along - activePass.PlannedDist;
                        FootballerState? actor = FindPlayer(engine.Players, c.PlayerId);
                        FootballerState? recv = activePass.IntendedReceiverId is int rid ? FindPlayer(engine.Players, rid) : null;
                        float recvDistAtHit = recv is not null
                            ? Vector2.Distance(new Vector2(recv.Position.X, recv.Position.Z), hitXZ)
                            : -1f;

                        string reason;
                        if (actor?.Role == TacticalRole.Goalkeeper || c.Kind == BallContactKind.Save)
                            reason = "Keeper";
                        else if (along <= 3.5f)
                            reason = "CloseLaunch";
                        else if (pastTarget >= 2.0f)
                            reason = "RollPast";
                        else if (distFromTarget <= 3.5f)
                            reason = "Arrival";
                        else
                            reason = "MidLane";

                        string detail = $"by #{c.PlayerId}({actor?.Role}) at {passFlightTicks / 60f:F2}s along={along:F1}m past={pastTarget:+0.0;-0.0}m recvD={recvDistAtHit:F1}m";
                        RecordPassFailure(activePass, reason, detail);
                        activePass = null;
                    }
                    else if (c.PlayerId == activePass.PasserId && c.Kind != BallContactKind.Kick)
                    {
                        RecordPassFailure(activePass, "CloseLaunch", "passer re-touched own ball");
                        activePass = null;
                    }
                }

                // 2. Start tracking new pass
                if (c.Kind == BallContactKind.Kick && KickIntents.IsPass(c.Intent))
                {
                    FootballerState? passer = FindPlayer(engine.Players, c.PlayerId);
                    FootballerState? recv = c.IntendedReceiverId is int rid ? FindPlayer(engine.Players, rid) : null;
                    float attackDirX = (c.Team == TeamId.Home ? 1f : -1f) * (engine.Rules.Phase == MatchPhase.SecondHalf ? -1f : 1f);

                    string tag = c.RestartOrigin != RestartKind.None ? $"Restart:{c.RestartOrigin}" : "Other";
                    float prob = 0f;
                    float score = 0f;
                    Vector2 originXZ = new(c.BallPosition.X, c.BallPosition.Z);
                    Vector2 targetXZ = recv is not null ? new Vector2(recv.Position.X, recv.Position.Z) : originXZ + new Vector2(attackDirX * 10f, 0f);

                    if (passer?.Role == TacticalRole.Goalkeeper)
                    {
                        tag = "GKDist";
                    }
                    else if (c.RestartOrigin == RestartKind.None &&
                             engine.GetController(c.PlayerId) is TacticalUtilityAiController passerAi)
                    {
                        UtilityCandidate sel = passerAi.LastSelected;
                        tag = sel.Key.TargetTag ?? sel.ActionName;
                        prob = sel.Terms.IsPresent ? sel.Terms.Probability01 : 0f;
                        score = sel.UtilityScore;
                        if (sel.TargetXZ is Vector3 txz)
                            targetXZ = new Vector2(txz.X, txz.Z);
                    }

                    Vector2 seg = targetXZ - originXZ;
                    float dist = seg.Length();
                    Vector2 aimDir = dist > 1e-4f ? seg / dist : new Vector2(attackDirX, 0f);
                    Vector2 ballVelXZ = new(engine.Ball.Velocity.X, engine.Ball.Velocity.Z);
                    Vector2 recvStartXZ = recv is not null ? new Vector2(recv.Position.X, recv.Position.Z) : targetXZ;

                    activePass = new ActivePass
                    {
                        Tick = tick,
                        Team = c.Team,
                        PasserId = c.PlayerId,
                        IntendedReceiverId = c.IntendedReceiverId,
                        Intent = c.Intent,
                        Tag = tag,
                        PredictedProb01 = prob,
                        SelectedScore = score,
                        OriginXZ = originXZ,
                        TargetXZ = targetXZ,
                        AimDirXZ = aimDir,
                        PlannedDist = dist,
                        ForwardGain = (targetXZ.X - originXZ.X) * attackDirX,
                        LaunchSpeed = ballVelXZ.Length(),
                        IsRestart = c.RestartOrigin != RestartKind.None,
                        ReceiverStartXZ = recvStartXZ,
                        ReceiverStartDistToTarget = Vector2.Distance(recvStartXZ, targetXZ)
                    };
                    passFlightTicks = 0;
                    minReceiverDistToTarget = activePass.ReceiverStartDistToTarget;
                    receiverMovedAway = false;

                    Bucket(tag).Attempted++;
                    allBucket.Attempted++;
                    if (activePass.ForwardGain >= 4.0f) progressiveBucket.Attempted++;
                }

                // 3. Audit executed tackles
                if (c.Kind == BallContactKind.Tackle)
                {
                    if (prePoss.State == BallControlState.Controlled &&
                        prePoss.ControllingPlayerId is int victimId &&
                        prePoss.PossessionTeam != c.Team)
                    {
                        totalTacklesOnCarrier++;
                        if (c.IsSpill) tackleSpillsOnCarrier++;
                        else tackleCleanWinsOnCarrier++;
                        FootballerState? victim = FindPlayer(engine.Players, victimId);
                        FootballerState? tackler = FindPlayer(engine.Players, c.PlayerId);

                        if (carrierHoldTicks <= 5) holdInstant0to5++;
                        else if (carrierHoldTicks <= 20) holdEarly6to20++;
                        else if (carrierHoldTicks <= 45) holdMid21to45++;
                        else holdLong46Plus++;

                        string action = prevCarrierAction;
                        float carryScore = float.NegativeInfinity;
                        float bestPassScore = float.NegativeInfinity;
                        string bestPassTag = "none";
                        string rejSummary = "";
                        Vector2? chosenCarryDir = null;

                        if (engine.GetController(victimId) is TacticalUtilityAiController victimAi)
                        {
                            action = victimAi.LastSelected.ActionName;
                            for (int k = 0; k < victimAi.LastCandidates.Count; k++)
                            {
                                UtilityCandidate cand = victimAi.LastCandidates[k];
                                if (cand.Key.Kind == CandidateKind.Carry)
                                {
                                    carryScore = cand.UtilityScore;
                                    chosenCarryDir = cand.Command.DesiredMoveDirectionXZ;
                                }
                                if (cand.Key.Kind == CandidateKind.Pass && cand.UtilityScore > bestPassScore)
                                {
                                    bestPassScore = cand.UtilityScore;
                                    bestPassTag = $"{cand.Key.TargetTag}#{cand.Key.TargetPlayerId}";
                                }
                            }

                            if (bestPassScore <= float.NegativeInfinity && victimAi.RejectionCount > 0)
                            {
                                int take = Math.Min(3, victimAi.RejectionCount);
                                var parts = new string[take];
                                for (int r = 0; r < take; r++)
                                {
                                    CandidateRejection rej = victimAi.GetRejection(r);
                                    parts[r] = $"#{rej.TargetPlayerId}:{rej.Reason}";
                                }
                                rejSummary = string.Join(",", parts);
                            }
                        }

                        tackleByAction[action] = tackleByAction.GetValueOrDefault(action) + 1;
                        if (bestPassScore > float.NegativeInfinity)
                        {
                            hadAnyPassCandidate++;
                            if (bestPassScore >= 0.30f) hadSafePassOver030++;
                            if (bestPassScore >= 0.40f) hadGoodPassOver040++;
                            if (carryScore > bestPassScore) carryScoreBeatBestPass++;
                        }
                        else
                        {
                            noPassCandidate++;
                        }

                        float tacklerDist = -1f;
                        float angleDeg = -1f;
                        int sightAge = -1;
                        float posErr = -1f;
                        float estArrival = -1f;
                        float turnDeg = 0f;

                        if (victim is not null && tackler is not null)
                        {
                            Vector2 vXZ = new(victim.Position.X, victim.Position.Z);
                            Vector2 tXZ = new(tackler.Position.X, tackler.Position.Z);
                            Vector2 toT = tXZ - vXZ;
                            tacklerDist = toT.Length();
                            if (tacklerDist > 1e-4f)
                            {
                                float dot = Math.Clamp(Vector2.Dot(victim.FacingXZ, toT / tacklerDist), -1f, 1f);
                                angleDeg = MathF.Acos(dot) * (180f / MathF.PI);
                                if (angleDeg <= 60f) tacklerFromFront++;
                                else if (angleDeg <= 120f) tacklerFromSide++;
                                else
                                {
                                    tacklerFromBehind++;
                                    if (victim.LastCommand.ShieldBall)
                                    {
                                        rearShieldTackleAttempts++;
                                        if (!c.IsSpill) rearShieldCleanDispossessions++;
                                    }
                                }
                            }

                            if (chosenCarryDir is Vector2 cd && cd.LengthSquared() > 1e-4f)
                            {
                                Vector2 velXZ = new(victim.Velocity.X, victim.Velocity.Z);
                                Vector2 refDir = velXZ.LengthSquared() > 0.25f ? Vector2.Normalize(velXZ) : victim.FacingXZ;
                                float tdot = Math.Clamp(Vector2.Dot(refDir, Vector2.Normalize(cd)), -1f, 1f);
                                turnDeg = MathF.Acos(tdot) * (180f / MathF.PI);
                                if (turnDeg >= 60f) carryTurnOver60Deg++;
                            }

                            if (engine.GetLastObservation(victimId) is FootballerObservation vObs)
                            {
                                estArrival = LocalPressureField.EstimateNearestOpponentArrival(vObs, vXZ);
                                bool found = false;
                                for (int vi = 0; vi < vObs.VisiblePlayers.Count; vi++)
                                {
                                    PerceivedEntity pe = vObs.VisiblePlayers[vi];
                                    if (pe.PlayerId != tackler.Id) continue;
                                    found = true;
                                    sightAge = pe.ObservedAgeTicks;
                                    posErr = Vector2.Distance(new Vector2(pe.EstimatedPosition.X, pe.EstimatedPosition.Z), tXZ);
                                    if (sightAge > 4) tacklerUnseenOrStale++;
                                    if (posErr > 1.0f) tacklerPosErrOver1m++;
                                    break;
                                }
                                if (!found) tacklerUnseenOrStale++;
                            }
                        }

                        if (tackleSamples.Count < 25)
                        {
                            string passStr = bestPassScore > float.NegativeInfinity
                                ? $"{bestPassTag}={bestPassScore:F2}"
                                : $"NONE({rejSummary})";
                            string carryStr = carryScore > float.NegativeInfinity ? $"{carryScore:F2}" : "n/a";
                            tackleSamples.Add(
                                $"  t={tick,5} victim=#{victimId,2}({victim?.Role,-10}) hold={carrierHoldTicks,2}t act={action,-16} " +
                                $"carry={carryStr} bestPass={passStr,-18} oppD={tacklerDist:F2}m arr={estArrival:F2}s " +
                                $"ang={angleDeg,3:F0}deg turn={turnDeg,3:F0}deg age={sightAge}t err={posErr:F2}m cRem={prevCarrierCommitRem:F2}s");
                        }
                    }
                    else
                    {
                        tacklesOnLooseOrPass++;
                    }
                }
            }

            if (activePass is not null && passFlightTicks > 360)
            {
                RecordPassFailure(activePass, "Out/Exp", "expired > 6s");
                activePass = null;
            }
        }

        CloseCarrierHoldSpell();

        float totalMinutes = MathF.Max(0.1f, (halfSeconds * 2f) / 60f);
        float passesPerMin = allBucket.Attempted / totalMinutes;
        int totalCarrierTackleDuels = tackleCleanWinsOnCarrier + tackleSpillsOnCarrier + tackleMissedLungesOnCarrier;
        float cleanWinPct = totalCarrierTackleDuels > 0 ? 100f * tackleCleanWinsOnCarrier / totalCarrierTackleDuels : 0f;
        float spillPct = totalCarrierTackleDuels > 0 ? 100f * tackleSpillsOnCarrier / totalCarrierTackleDuels : 0f;
        float missedPct = totalCarrierTackleDuels > 0 ? 100f * tackleMissedLungesOnCarrier / totalCarrierTackleDuels : 0f;
        float rearShieldDispossessPct = rearShieldTackleAttempts > 0 ? 100f * rearShieldCleanDispossessions / rearShieldTackleAttempts : 0f;

        Console.WriteLine($"=== Pass & Tackle Diagnostic Audit ({halfSeconds * 2f:F0}s, seed {seed}, {SimulationVersion.Tag}) ===");
        Console.WriteLine();
        Console.WriteLine("--- PASS BREAKDOWN ---");
        PrintPassRow("ALL PASSES", allBucket);
        PrintPassRow("PROGRESSIVE (>=4m)", progressiveBucket);
        Console.WriteLine($"Tempo: {passesPerMin:F1} passes/min | OneTwo: published={engine.Communication.Combinations.CountOfPublished(CombinationKind.OneTwo)}, continued={engine.Communication.Combinations.CountOfContinued(CombinationKind.OneTwo)}");
        Console.WriteLine();
        Console.WriteLine($"{"Tag",-18} {"Att",4} {"Comp",4} {"Pct",6} | {"Close",5} {"MidLn",5} {"Arriv",5} {"RollP",5} {"GK",4} {"Out",4}");
        foreach (KeyValuePair<string, PassBucket> kv in byTag.OrderByDescending(k => k.Value.Attempted))
        {
            PassBucket b = kv.Value;
            float pct = b.Attempted > 0 ? 100f * b.Completed / b.Attempted : 0f;
            Console.WriteLine(
                $"{kv.Key,-18} {b.Attempted,4} {b.Completed,4} {pct,5:F1}% | " +
                $"{b.FailCloseLaunch,5} {b.FailMidLane,5} {b.FailArrival,5} {b.FailRollPast,5} {b.FailKeeper,4} {b.FailOutOrExpire,4}");
        }
        Console.WriteLine($"Receiver moved away (>2.5m) during pass flight: {receiverAwayWarnings}");
        Console.WriteLine();
        Console.WriteLine("Sample failed passes:");
        foreach (string s in failedSamples) Console.WriteLine(s);

        Console.WriteLine();
        Console.WriteLine("--- TACKLE & DUEL BREAKDOWN ---");
        Console.WriteLine($"Carrier tackle duels   : total={totalCarrierTackleDuels} | CleanWin={tackleCleanWinsOnCarrier} ({cleanWinPct:F1}%) | Spill={tackleSpillsOnCarrier} ({spillPct:F1}%) | MissedLunge={tackleMissedLungesOnCarrier} ({missedPct:F1}%)");
        Console.WriteLine($"Rear (>120d) on Shield : cleanDispossessions={rearShieldCleanDispossessions}/{rearShieldTackleAttempts} ({rearShieldDispossessPct:F1}%)");
        Console.WriteLine($"Executed tackles on controlled carrier: {totalTacklesOnCarrier} (plus {tacklesOnLooseOrPass} on loose/in-flight balls)");
        Console.WriteLine($"Hold duration at tackle: 0-5t={holdInstant0to5} | 6-20t={holdEarly6to20} | 21-45t={holdMid21to45} | 46+t={holdLong46Plus}");
        Console.WriteLine($"Pass availability      : anyPass={hadAnyPassCandidate} (>=0.30={hadSafePassOver030}, >=0.40={hadGoodPassOver040}) | NO pass={noPassCandidate} | Carry>BestPass={carryScoreBeatBestPass}");
        Console.WriteLine($"Tackler approach angle : front(<=60d)={tacklerFromFront} | side(60-120d)={tacklerFromSide} | behind(>120d)={tacklerFromBehind}");
        Console.WriteLine($"Perception / Turning   : stale(>4t/unseen)={tacklerUnseenOrStale} | posErr(>1m)={tacklerPosErrOver1m} | carryTurn>=60d={carryTurnOver60Deg}");
        Console.WriteLine("Victim action at tackle:");
        foreach (KeyValuePair<string, int> kv in tackleByAction.OrderByDescending(k => k.Value))
            Console.WriteLine($"  {kv.Key,-22}: {kv.Value}");

        Console.WriteLine();
        Console.WriteLine("--- DRIBBLE MOVES & ROLE HOLD TIME ---");
        Console.WriteLine($"Moves: BodyFeint={bodyFeintAttempts} | CutBack={cutBackAttempts} | KnockOn={knockOnAttempts} | CloseControlTicks={closeControlTicks} | TakeOnBeats={takeOnBeats}");
        Console.WriteLine($"Control integrity: unpromptedDrops={unpromptedControlDrops} | carrierOffBallTicks={carrierOffBallAbandonTicks}");
        if (unpromptedDropSamples.Count > 0)
        {
            Console.WriteLine("Sample unprompted control drops (Controlled -> Loose without kick/tackle/save):");
            foreach (string s in unpromptedDropSamples) Console.WriteLine(s);
        }
        if (dribbleMovesByRole.Count > 0)
        {
            Console.WriteLine("1v1 Moves by role: " + string.Join(", ",
                dribbleMovesByRole.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value}")));
        }
        if (roleHoldSpells.Count > 0)
        {
            Console.WriteLine("Mean hold duration by role:");
            foreach (KeyValuePair<TacticalRole, int> kv in roleHoldSpells.OrderByDescending(k => roleHoldTicksSum[k.Key] / (float)k.Value))
            {
                float avgSec = (roleHoldTicksSum[kv.Key] / (float)kv.Value) / 60f;
                Console.WriteLine($"  {kv.Key,-22}: {avgSec:F2}s avg ({kv.Value} spells)");
            }
        }
        Console.WriteLine();
        Console.WriteLine("Sample tackles on carrier:");
        foreach (string s in tackleSamples) Console.WriteLine(s);

        return true;
    }

    private static void PrintPassRow(string label, PassBucket b)
    {
        float pct = b.Attempted > 0 ? 100f * b.Completed / b.Attempted : 0f;
        Console.WriteLine(
            $"{label,-20}: {b.Completed}/{b.Attempted} ({pct:F1}%) [intended={b.CompletedIntended}, otherMate={b.CompletedOther}] | " +
            $"FAILS={b.Failed} (Close={b.FailCloseLaunch}, MidLane={b.FailMidLane}, Arrival={b.FailArrival}, RollPast={b.FailRollPast}, GK={b.FailKeeper}, Out={b.FailOutOrExpire})");
    }

    private static FootballerState? FindPlayer(IReadOnlyList<FootballerState> players, int id)
    {
        for (int i = 0; i < players.Count; i++)
            if (players[i].Id == id) return players[i];
        return null;
    }
}
