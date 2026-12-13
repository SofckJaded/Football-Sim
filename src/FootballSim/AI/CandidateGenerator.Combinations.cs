using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Tactics;

namespace FootballSim.AI;

public sealed partial class CandidateGenerator
{
    // ---------------------------------------------------------------------------------------------
    // A8.1 — bounded combinations: the proposal behind a pass, the receiver's continuation and the
    // initiator's return run. A8.2 — the shallow search that chooses among a few continuations from the
    // carrier's own picture. The contract itself (delay, expiry, capacity, lifecycle) is owned by
    // CombinationCoordinator; this section only decides what is worth offering and what the options cost.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// A8.2: runs the shallow search over the decision's ranked pass targets and remembers one proposal per
    /// examined first action, in A8.1's own proposal shape. The search decides which continuation is worth a
    /// promise (see <see cref="ShallowActionSearch"/>); this method only moves its answer into the table the
    /// pass candidates read, so the carrier's choice stays the one A4 scorer it has always been.
    /// </summary>
    private void RunCombinationSearch(in FootballerObservation obs, Vector2 ballXZ, float offsideLineProjX)
    {
        _search.Search(
            obs,
            _passTargetIds.AsSpan(0, _passTargetCount),
            ballXZ,
            offsideLineProjX,
            _communication?.Runs);
        // A9.3: the A8.2 node budget (3 first actions × 3 continuations) measured at the one place the
        // search is called. The counters come from the search itself; this file only aggregates them.
        Work.RecordSearch(_search.FirstActionsEvaluated, _search.ContinuationsEvaluated);

        for (int index = 0; index < _search.ProposalCount; index++)
        {
            ShallowContinuation proposal = _search.ProposalAt(index);
            RememberCombinationProposal(new CombinationProposal(
                proposal.Kind,
                proposal.ReceiverId,
                proposal.ThirdPlayerId,
                proposal.RegionXZ,
                proposal.RegionRadiusMeters,
                proposal.ArrivalTick,
                proposal.Confidence01));
        }
    }


    /// <summary>
    /// Works out what combination — if any — a pass to <paramref name="mate"/> could start, from this
    /// carrier's own observation: a one-two out of local pressure, or a third-player move onto a team-mate's
    /// already-advertised run (A5.3). The better-supported of the two is offered, and the pass candidate
    /// carries a bounded preference for it.
    ///
    /// A proposal is not a contract: only a pass that actually wins the decision publishes one (see
    /// <see cref="NoteDecision"/>). That is what keeps "the carrier considered a combination" and "the team is
    /// committed to one" from being the same statement.
    /// </summary>
    private bool TryBuildCombinationProposal(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        Vector2 ballXZ,
        Vector2 selfXZ,
        float offsideLineProjX,
        float rawDistance,
        out CombinationProposal proposal)
    {
        proposal = default;
        if (rawDistance < OneTwoTightMinPassMeters || rawDistance > OneTwoMaxPassMeters) return false;

        bool hasProposal = false;
        float bestConfidence = 0f;

        if (TryBuildTightOneTwoProposal(obs, mate, ballXZ, selfXZ, offsideLineProjX, rawDistance, out CombinationProposal tightOneTwo))
        {
            proposal = tightOneTwo;
            bestConfidence = tightOneTwo.Confidence01;
            hasProposal = true;
        }

        if (rawDistance >= OneTwoMinPassMeters &&
            TryBuildOneTwoProposal(obs, mate, ballXZ, selfXZ, offsideLineProjX, out CombinationProposal oneTwo) &&
            oneTwo.Confidence01 > bestConfidence)
        {
            proposal = oneTwo;
            bestConfidence = oneTwo.Confidence01;
            hasProposal = true;
        }

        if (rawDistance >= OneTwoMinPassMeters &&
            TryBuildThirdPlayerProposal(obs, mate, out CombinationProposal thirdPlayer) &&
            thirdPlayer.Confidence01 > bestConfidence)
        {
            proposal = thirdPlayer;
            hasProposal = true;
        }

        return hasProposal;
    }

    /// <summary>
    /// Batch 4.1: lightweight 1-ply tight 1v1 wall-pass check (3.5–12.0 m) that runs even while
    /// <c>penetrativeOnly</c> is active. Rewards bait-and-release give-and-gos around a closing presser
    /// into open grass behind his committed line, scaling initiation preference by the presser's closing speed.
    /// </summary>
    private bool TryBuildTightOneTwoProposal(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        Vector2 ballXZ,
        Vector2 selfXZ,
        float offsideLineProjX,
        float rawDistance,
        out CombinationProposal proposal)
    {
        proposal = default;
        if (rawDistance < OneTwoTightMinPassMeters || rawDistance > OneTwoTightMaxPassMeters)
            return false;

        if (!TryFindNearestOpponentEntity(obs, selfXZ, out PerceivedEntity presser, out float presserDist))
            return false;
        if (presserDist < 1.5f || presserDist > OneTwoCarrierPressureMeters)
            return false;

        Vector2 presserXZ = new(presser.EstimatedPosition.X, presser.EstimatedPosition.Z);
        Vector2 presserVelXZ = new(presser.EstimatedVelocity.X, presser.EstimatedVelocity.Z);
        Vector2 toPresser = SimMath.SafeNormalize(presserXZ - selfXZ, new Vector2(obs.AttackingDirectionX, 0f));
        float closingSpeed = Vector2.Dot(presserVelXZ, -toPresser);
        if (closingSpeed < 1.5f && presserDist > 2.8f)
            return false;

        Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
        Vector2 toMate = SimMath.SafeNormalize(mateXZ - selfXZ, new Vector2(obs.AttackingDirectionX, 0f));
        float wallCos = Vector2.Dot(toPresser, toMate);
        // Wall angle 25..110 deg off carrier-to-presser axis (cos 110 = -0.342, cos 25 = 0.906).
        if (wallCos < -0.35f || wallCos > 0.91f)
            return false;

        float returnForward = Math.Clamp(presserDist + 5.2f, 6.0f, 9.5f);
        Vector2 region = ShallowActionSearch.SelectBestOneTwoRegion(
            selfXZ, mateXZ, obs.AttackingDirectionX, returnForward, OneTwoReturnLateralMeters,
            _pitch, obs.VisiblePlayers, obs.SelfTeam, chargeUncertainty: false,
            out float space, out float lane);

        float progression = (region.X - selfXZ.X) * obs.AttackingDirectionX;
        if (progression < 4.5f) return false;

        if (selfXZ.X * obs.AttackingDirectionX > OffsideTactics.MaxAttackingProjection(offsideLineProjX))
            return false;
        float maxReturnProj = ShallowActionSearch.MaxOneTwoReturnProjection(offsideLineProjX, _pitch.HalfLength);
        if (region.X * obs.AttackingDirectionX > maxReturnProj)
            return false;
        if (space < OneTwoMinSpace01 || lane < OneTwoMinLaneClearance01)
            return false;

        float travelSeconds = Vector2.Distance(selfXZ, region) / OneTwoRunnerSpeedMetersPerSecond;
        float passFlightSeconds = Vector2.Distance(ballXZ, mateXZ) /
                                  MathF.Max(1f, PassPlanner.GroundPassLaunchSpeed(0.45f));
        float returnFlightSeconds = Vector2.Distance(mateXZ, region) / OneTwoReturnPassSpeedMetersPerSecond;
        float arrivalSeconds = MathF.Max(travelSeconds, passFlightSeconds + 0.14f + returnFlightSeconds);
        if (!float.IsFinite(arrivalSeconds) || arrivalSeconds <= 0f || arrivalSeconds > OneTwoMaxArrivalSeconds)
            return false;

        float confidence = Math.Clamp(
            OneTwoConfidenceBase
            + OneTwoConfidenceLaneWeight * lane
            + OneTwoConfidenceSpaceWeight * space
            + OneTwoConfidenceProgressionWeight * Math.Clamp(progression / 9f, 0f, 1f),
            0f, 1f);
        if (confidence <= 0f) return false;

        float closing01 = Math.Clamp((closingSpeed - 1.5f) / 4.5f, 0f, 1f);
        float baitBonus = 0.12f + 0.10f * closing01;
        int arrivalTick = obs.Tick + Math.Max(6, (int)MathF.Round(arrivalSeconds * 60f));

        proposal = new CombinationProposal(
            CombinationKind.OneTwo,
            mate.PlayerId,
            ThirdPlayerId: 0,
            region,
            OneTwoReturnRadiusMeters,
            arrivalTick,
            confidence,
            IsTightWallPass: true,
            BaitBonus: baitBonus);
        return true;
    }

    /// <summary>
    /// A one-two out of pressure: the carrier is pressed (or the receiver is), and there is a return region
    /// ahead of the carrier that is inside the pitch, onside, in room, with an open lane from the receiver.
    /// The meeting tick is the later of the carrier's travel time and the receiver's realistic ready-and-
    /// return time, so the contract is a time both players can actually make.
    /// </summary>
    private bool TryBuildOneTwoProposal(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        Vector2 ballXZ,
        Vector2 selfXZ,
        float offsideLineProjX,
        out CombinationProposal proposal)
    {
        proposal = default;

        Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
        float carrierPressure = NearestOpponent(obs, selfXZ, out _);
        float receiverPressure = NearestOpponent(obs, mateXZ, out _);

        // A one-two is a way out of pressure. Without pressure on either end the ordinary pass and the
        // ordinary shape are already the right actions, and a contract would only add noise.
        if (carrierPressure > OneTwoCarrierPressureMeters && receiverPressure > OneTwoReceiverPressureMeters)
            return false;

        // A8.2: one region formula, shared with the shallow search — the search's deeper examination and this
        // heuristic must place the same promise in the same place, or the two would disagree about the move.
        Vector2 region = ShallowActionSearch.SelectBestOneTwoRegion(
            selfXZ, mateXZ, obs.AttackingDirectionX, OneTwoReturnForwardMeters, OneTwoReturnLateralMeters,
            _pitch, obs.VisiblePlayers, obs.SelfTeam, chargeUncertainty: false,
            out float space, out float lane);

        float progression = (region.X - selfXZ.X) * obs.AttackingDirectionX;
        if (progression < OneTwoMinProgressionMeters) return false;

        if (selfXZ.X * obs.AttackingDirectionX > OffsideTactics.MaxAttackingProjection(offsideLineProjX))
            return false;

        float maxReturnProj = ShallowActionSearch.MaxOneTwoReturnProjection(offsideLineProjX, _pitch.HalfLength);
        if (region.X * obs.AttackingDirectionX > maxReturnProj) return false;

        if (space < OneTwoMinSpace01) return false;

        if (lane < OneTwoMinLaneClearance01) return false;

        float travelSeconds = Vector2.Distance(selfXZ, region) / OneTwoRunnerSpeedMetersPerSecond;
        float passFlightSeconds = Vector2.Distance(ballXZ, mateXZ) /
                                  MathF.Max(1f, PassPlanner.GroundPassLaunchSpeed(0.5f));
        float returnFlightSeconds = Vector2.Distance(mateXZ, region) / OneTwoReturnPassSpeedMetersPerSecond;
        float arrivalSeconds = MathF.Max(
            travelSeconds, passFlightSeconds + OneTwoReceiverSetupSeconds + returnFlightSeconds);
        if (!float.IsFinite(arrivalSeconds) || arrivalSeconds <= 0f || arrivalSeconds > OneTwoMaxArrivalSeconds)
            return false;

        float confidence = Math.Clamp(
            OneTwoConfidenceBase
            + OneTwoConfidenceLaneWeight * lane
            + OneTwoConfidenceSpaceWeight * space
            + OneTwoConfidenceProgressionWeight * Math.Clamp(progression / 10f, 0f, 1f),
            0f, 1f);
        if (confidence <= 0f) return false;

        int arrivalTick = obs.Tick + Math.Max(6, (int)MathF.Round(arrivalSeconds * 60f));
        proposal = new CombinationProposal(
            CombinationKind.OneTwo,
            mate.PlayerId,
            ThirdPlayerId: 0,
            region,
            OneTwoReturnRadiusMeters,
            arrivalTick,
            confidence);
        return true;
    }

    /// <summary>
    /// A third-player move: the receiver is close enough to a team-mate's advertised run to lay the ball off
    /// to it. The run itself is A5.3's — nothing here adds a run — and the contract only says "the first pass
    /// goes to you because the layoff to him is on". The layoff's lane is judged from this carrier's own
    /// picture, and the confidence is the runner's own promise scaled by how open the lane is.
    /// </summary>
    private bool TryBuildThirdPlayerProposal(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        out CombinationProposal proposal)
    {
        proposal = default;
        if (_communication is null) return false;

        Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        float mateProj = mateXZ.X * obs.AttackingDirectionX;
        float passFlightSeconds = Vector2.Distance(ballXZ, mateXZ) /
                                  MathF.Max(1f, PassPlanner.GroundPassLaunchSpeed(0.5f));
        int advertCount = _communication.Runs.VisibleCount(obs.SelfTeam, obs.Tick);
        if (advertCount == 0) return false;

        float bestConfidence = 0f;
        for (int i = 0; i < advertCount; i++)
        {
            if (!_communication.Runs.TryGetVisibleAt(obs.SelfTeam, i, obs.Tick, out RunAdvertisement advert)) continue;
            if (advert.PlayerId == obs.SelfId || advert.PlayerId == mate.PlayerId) continue;
            if (advert.MeetTick <= obs.Tick + ThirdPlayerMinLeadTicks) continue;

            Vector2 region = advert.MeetXZ;
            float layoffMeters = Vector2.Distance(mateXZ, region);
            if (layoffMeters < ThirdPlayerMinLayoffMeters || layoffMeters > ThirdPlayerMaxLayoffMeters) continue;

            // The layoff must go forward of the first receiver; a third man arriving behind him is not a
            // continuation, it is a second outlet.
            if (region.X * obs.AttackingDirectionX <= mateProj - 2f) continue;

            // The advertised meeting tick assumed a *direct* pass from the initiator. The third-player
            // continuation is the second pass, so the contract names when that ball can actually arrive —
            // the first pass's flight, the receiver's control, then the layoff's flight — and only accepts a
            // run whose advertised hold window still contains it. A ball later than the window is a ball to
            // where the runner has stopped holding.
            float layoffFlight = layoffMeters / ThirdPlayerLayoffSpeedMetersPerSecond;
            float arrivalSeconds = passFlightSeconds + OneTwoReceiverSetupSeconds + layoffFlight;
            if (!float.IsFinite(arrivalSeconds) || arrivalSeconds <= 0f || arrivalSeconds > OneTwoMaxArrivalSeconds)
                continue;

            int arrivalTick = obs.Tick + Math.Max(ThirdPlayerMinLeadTicks,
                (int)MathF.Round(arrivalSeconds * 60f));
            if (arrivalTick > advert.ExpiresTick) continue;
            if (arrivalTick < advert.MeetTick - ThirdPlayerEarlyArrivalTicks) continue;

            float lateness = Math.Clamp(
                (arrivalTick - advert.MeetTick) /
                (float)Math.Max(1, advert.ExpiresTick - advert.MeetTick), 0f, 1f);

            float lane = EvaluateLaneClearance(mateXZ, region, obs.VisiblePlayers, obs.SelfTeam);
            if (lane < ThirdPlayerMinLaneClearance01) continue;

            float promise = advert.Promise01(obs.Tick);
            if (promise <= 0f) continue;

            // The runner's own confidence in his advertised region is the main term; the layoff lane and the
            // room at the region are what the first receiver will actually find when he looks up. A layoff
            // later than the runner's advertised meeting is still on if he is holding, but it is worth less.
            float confidence = Math.Clamp(
                ThirdPlayerConfidenceBase * promise
                + 0.45f * lane
                + 0.15f * EvaluateSpaceFreedom(region, obs.VisiblePlayers, obs.SelfTeam)
                - 0.25f * lateness,
                0f, 1f);
            if (confidence <= bestConfidence) continue;

            bestConfidence = confidence;
            proposal = new CombinationProposal(
                CombinationKind.ThirdPlayer,
                mate.PlayerId,
                advert.PlayerId,
                region,
                Math.Clamp(advert.MeetRadiusMeters,
                    CombinationCoordinator.MinReturnRadiusMeters,
                    CombinationCoordinator.MaxReturnRadiusMeters),
                arrivalTick,
                confidence);
        }

        return bestConfidence > 0f;
    }

    /// <summary>Remembers the best combination offer for a receiver in this decision's bounded proposal table.</summary>
    private void RememberCombinationProposal(in CombinationProposal proposal)
    {
        for (int i = 0; i < _combinationProposalCount; i++)
        {
            if (_combinationMateIds[i] != proposal.ReceiverId) continue;
            if (_combinationProposals[i].Confidence01 >= proposal.Confidence01) return;
            _combinationProposals[i] = proposal;
            return;
        }

        if (_combinationProposalCount >= _combinationProposals.Length) return;
        _combinationMateIds[_combinationProposalCount] = proposal.ReceiverId;
        _combinationProposals[_combinationProposalCount] = proposal;
        _combinationProposalCount++;
    }

    /// <summary>The combination proposal the last decision made for this receiver, if any.</summary>
    private bool TryGetCombinationProposal(int receiverId, out CombinationProposal proposal)
    {
        for (int i = 0; i < _combinationProposalCount; i++)
        {
            if (_combinationMateIds[i] != receiverId) continue;
            proposal = _combinationProposals[i];
            return true;
        }

        proposal = default;
        return false;
    }

    /// <summary>
    /// A8.1's receiver-side closure. The contract ends when its <b>lane</b> is gone, not when the ball cannot
    /// be timed to it yet: the promise names a meeting tick in the future, so the continuation pass may be
    /// legitimately mistimed on the first tick the receiver is ready — it becomes playable as that tick
    /// approaches. A blocked lane or a lost target is different: the receiver then abandons the contract so
    /// the initiator stops running for a ball nobody will play (the exit gate's "a blocked return aborts
    /// cleanly"). A third-player contract also ends if the third man's advertised run has gone — there is then
    /// nothing left to lay the ball off to.
    /// </summary>
    private void CheckCombinationContinuation(in FootballerObservation obs, float offsideLineProjX)
    {
        if (!_ai.EnableCombinations || !obs.Combination.IsReceiver) return;

        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);

        if (obs.Combination.Kind == CombinationKind.ThirdPlayer)
        {
            if (_communication is null ||
                !_communication.Runs.TryGetAdvertisement(obs.SelfTeam, obs.Combination.ThirdPlayerId, obs.Tick, out _) ||
                !TryGetVisibleEntity(obs, obs.Combination.ThirdPlayerId, out _))
            {
                AbandonCombination(obs, CombinationEndReason.AbandonedByThirdRunner);
                return;
            }

            if (EvaluateLaneClearance(ballXZ, obs.Combination.ReturnXZ, obs.VisiblePlayers, obs.SelfTeam) <
                ThirdPlayerMinLaneClearance01)
            {
                AbandonCombination(obs, CombinationEndReason.AbandonedByReceiver);
            }

            return;
        }

        // A one-two: the initiator must still be a legal pass target and the return lane must still exist.
        if (!TryGetVisibleEntity(obs, obs.Combination.InitiatorId, out PerceivedEntity initiator) ||
            !IsPassTargetEligible(obs, initiator, ballXZ, offsideLineProjX, humanCalled: false, out _, out _))
        {
            AbandonCombination(obs, CombinationEndReason.AbandonedByReceiver);
            return;
        }

        Vector2 laneTargetXZ = obs.Combination.DynamicReturnLead
            ? ComputeDynamicOneTwoReturnTarget(obs, initiator, ballXZ, offsideLineProjX)
            : obs.Combination.ReturnXZ;
        if (EvaluateLaneClearance(ballXZ, laneTargetXZ, obs.VisiblePlayers, obs.SelfTeam) <
            OneTwoMinLaneClearance01)
        {
            AbandonCombination(obs, CombinationEndReason.AbandonedByReceiver);
        }
    }

    private Vector2 ComputeDynamicOneTwoReturnTarget(
        in FootballerObservation obs,
        in PerceivedEntity mate,
        Vector2 ballXZ,
        float offsideLineProjX)
    {
        Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
        Vector2 mateVelXZ = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);
        float mateSpeed = mateVelXZ.Length();
        if (mateSpeed <= 1.2f) return obs.Combination.ReturnXZ;

        float distToMate = Vector2.Distance(ballXZ, mateXZ);
        float estFlight = Math.Clamp(distToMate / OneTwoReturnPassSpeedMetersPerSecond, 0.25f, 1.0f);
        Vector2 leadDir = mateVelXZ / mateSpeed;
        float leadDist = Math.Clamp(mateSpeed * (estFlight + 0.12f), 2.5f, 9.0f);
        Vector2 dynamicPoint = mateXZ + leadDir * leadDist;
        float maxReturnProj = ShallowActionSearch.MaxOneTwoReturnProjection(offsideLineProjX, _pitch.HalfLength);
        if (dynamicPoint.X * obs.AttackingDirectionX > maxReturnProj)
            dynamicPoint.X = obs.AttackingDirectionX * maxReturnProj;
        return new Vector2(
            Math.Clamp(dynamicPoint.X, -_pitch.HalfLength + 2.5f, _pitch.HalfLength - 2.5f),
            Math.Clamp(dynamicPoint.Y, -_pitch.HalfWidth + 2.0f, _pitch.HalfWidth - 2.0f));
    }

    private void AbandonCombination(in FootballerObservation obs, CombinationEndReason reason)
    {
        if (!obs.Combination.IsActive) return;

        _communication?.Combinations.Abandon(obs.Combination.ContractId, obs.SelfId, reason, obs.Tick);
    }

    /// <summary>
    /// A8.1's off-ball half. A one-two initiator runs into the frozen return region (the contract's region and
    /// meeting tick, never a moving point), and any participant whose contract has been overtaken by the ball
    /// abandons it. The run is a normal movement candidate with a stable identity, so commitment and the
    /// switch rule work exactly as they do for every other off-ball action.
    /// </summary>
    private void AddCombinationCandidates(in FootballerObservation obs, float offsideLineProjX)
    {
        CombinationContext combination = obs.Combination;
        if (!combination.IsActive) return;

        // The ball has moved to somebody who is not part of the contract's plan: the move it was made for
        // has gone. A ball in flight is not controlled, so a return on its way to the region never hits this.
        if (obs.PossessingTeam == obs.SelfTeam && obs.BallControlState == BallControlState.Controlled &&
            obs.BallControllingPlayerId is int carrierId)
        {
            if (combination.Role == CombinationRole.Receiver &&
                carrierId != obs.SelfId && carrierId != combination.InitiatorId)
            {
                AbandonCombination(obs, CombinationEndReason.AbandonedByReceiver);
                return;
            }

            if (combination.Role == CombinationRole.Initiator &&
                carrierId != obs.SelfId && carrierId != combination.ReceiverId)
            {
                AbandonCombination(obs, CombinationEndReason.AbandonedByInitiator);
                return;
            }
        }

        if (!combination.IsReturnRunner) return;

        Vector2 region = combination.ReturnXZ;
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);

        // "Any participant may abandon an invalid lane": the return region was chosen from this player's
        // picture when he made the pass. If the return region exceeds the bounded behind-the-line depth,
        // has slid off the pitch or a defender has taken the room, the lane is no longer valid and he stops
        // running it. Before release, his actual run target holds onside at MaxAttackingProjection so he is
        // not caught offside before the return pass is kicked (Law 11).
        float maxOnsideProj = OffsideTactics.MaxAttackingProjection(offsideLineProjX);
        float maxReturnProj = ShallowActionSearch.MaxOneTwoReturnProjection(offsideLineProjX, _pitch.HalfLength);
        bool insidePitch = MathF.Abs(region.X) <= _pitch.HalfLength - 3f &&
                           MathF.Abs(region.Y) <= _pitch.HalfWidth - 2f;
        bool released = OffsideTactics.IsReleased(obs);
        bool validDepth = released || region.X * obs.AttackingDirectionX <= maxReturnProj;
        float space = EvaluateSpaceFreedom(region, obs.VisiblePlayers, obs.SelfTeam);
        if (!insidePitch || !validDepth || space < CombinationReturnRunMinSpace01)
        {
            AbandonCombination(obs, CombinationEndReason.AbandonedByInitiator);
            return;
        }

        Vector2 runTarget = region;
        if (!released && runTarget.X * obs.AttackingDirectionX > maxOnsideProj)
            runTarget.X = obs.AttackingDirectionX * maxOnsideProj;

        Vector2 toRegion = runTarget - selfXZ;
        float distance = toRegion.Length();
        Vector2 moveDir = distance > 0.4f
            ? (toRegion / distance) * Math.Clamp(distance / 3.5f, 0.35f, 1.0f)
            : Vector2.Zero;
        Vector2 faceDir = SimMath.SafeNormalize(ballXZ - selfXZ, obs.SelfFacingXZ);
        float utility = CombinationReturnRunBaseUtility
                        + CombinationReturnRunConfidenceWeight * combination.Promise01(obs.Tick)
                        + CombinationReturnRunSpaceWeight * space;

        var command = new FootballerCommand(
            moveDir, faceDir, distance > 1.8f, false, false, false, false, Vector3.Zero,
            KickIntentType.None, Vector3.UnitX, 0f, 0f);

        _lastCandidates.Add(new UtilityCandidate(CombinationReturnActionName, utility, command)
        {
            TargetXZ = new Vector3(runTarget.X, 0f, runTarget.Y),
            Key = new CandidateKey(CandidateKind.Run, TargetTag: CombinationReturnTag)
        });
    }

}
