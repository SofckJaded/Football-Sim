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
    // The cross (A5.5): an airborne delivery to an announced box arrival.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// How wide the carrier must be for a cross to be the natural delivery, in metres from the centre.
    /// A cross from the middle of the pitch is a lofted pass; the wide lane is what makes it a cross.
    /// </summary>
    internal const float CrossMinLateralMeters = 15f;

    /// <summary>Candidate tag of the cross (A5.5). Interned: a candidate is built every tick.</summary>
    internal const string CrossPassTag = "Cross";

    /// <summary>
    /// A7.6: how much of the player's cross appetite becomes preference on the cross candidate, in scale
    /// units. The appetite is a 0..1 tendency with a neutral of 0.55, so a touchline winger (≈0.75, i.e.
    /// +0.20 above neutral) prices a cross ≈0.08 higher and an inside forward (≈0.40, −0.15) ≈0.06 lower —
    /// comparable with the A7.2 call preferences, and deliberately smaller than the gap between a delivery and
    /// a good carry, because an archetype is a lean, not an instruction.
    /// </summary>
    internal const float CrossPreferenceScale = 0.40f;

    /// <summary>Candidate tag of the driven delivery (A5.5b).</summary>
    internal const string DrivenPassTag = "Driven";

    /// <summary>Candidate tag of the cutback (A5.5b).</summary>
    internal const string CutbackPassTag = "Cutback";

    /// <summary>Candidate tag of the raised alternative to feet (A5.5).</summary>
    internal const string LoftedPassTag = "Lofted";

    /// <summary>
    /// How far into the attacking half the carrier must be before a cross is offered, in metres
    /// (attack-relative projection). Crossing from the halfway line is a hopeful punt; the box must be
    /// within reach of a delivery the model can actually time.
    ///
    /// A5.5b: this used to be 8 m, and the measured offers were long diagonals played from the halfway line
    /// towards a region 28 m from goal — a cross in name only, priced against a carry the carrier had every
    /// reason to keep making. A cross is the delivery of a carrier who has run out of pitch, so the carrier
    /// has to be in the final third.
    /// </summary>
    internal const float CrossMinProjX = RunCandidateGenerator.FinalThirdProjX;

    /// <summary>
    /// Attack-relative projection a box arrival must reach to be a cross target, in metres (A5.5b).
    ///
    /// 32 m is 20.5 m from the goal line: the penalty area and a stride beyond its edge. The bar the model
    /// needs is the one where a reception's <b>shooting chance</b> is real
    /// (<see cref="AI.ReceptionValueModel.ChanceShare"/> is only paid inside
    /// <see cref="ActionValueScale.ShotFarMeters"/> of the goal). It was 24 m in A5.5, which admitted a "box
    /// arrival" 28 m from goal where the chance term pays nothing — measured, every one of those crosses was
    /// priced against a carry it had no way to beat.
    /// </summary>
    internal const float CrossBoxProjX = 32f;

    /// <summary>
    /// Offers one <b>cross</b> into the box, aimed at a team-mate's announced arrival (A5.5).
    ///
    /// This is the delivery half of "cross targets are future meet points": the ball is planned to the
    /// region the runner has advertised — A5.3's meeting region — and its flight is the real airborne
    /// trajectory, so the price is comparable with the carry, the recycle and the ground pass on one scale.
    /// Without an announced box arrival there is no target: a cross into a crowd with nobody attacking it is
    /// exactly the ball the A4 audit measured as a turnover every time, so it is not offered.
    /// </summary>
    private void AddCrossCandidate(in FootballerObservation obs, Vector2 ballXZ, Vector2 selfXZ)
    {
        if (_communication is null) return;
        if (MathF.Abs(selfXZ.Y) < CrossMinLateralMeters) return;
        if (selfXZ.X * obs.AttackingDirectionX < CrossMinProjX) return;

        int bestMateId = 0;
        Vector2 bestRegion = default;
        float bestRank = float.NegativeInfinity;
        float onsideMax = OffsideTactics.MaxAttackingProjection(_currentOffsideLineProjX);

        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity mate = obs.VisiblePlayers[i];
            if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;
            if (mate.Role == TacticalRole.Goalkeeper) continue;

            if (!_communication.Runs.TryGetAdvertisement(
                    obs.SelfTeam, mate.PlayerId, obs.Tick, out RunAdvertisement advert))
            {
                continue;
            }

            // ai81 (Batch 2.3): accept InBehind and Pin box adverts alongside LateBoxArrival/BlindSideArrival.
            if (advert.Kind is not (RunKind.LateBoxArrival or RunKind.BlindSideArrival or RunKind.InBehind or RunKind.Pin))
                continue;
            if (advert.MeetTick <= obs.Tick) continue;

            float proj = advert.MeetXZ.X * obs.AttackingDirectionX;
            if (proj < CrossBoxProjX || MathF.Abs(advert.MeetXZ.Y) > 20f) continue;

            float mateProj = mate.EstimatedPosition.X * obs.AttackingDirectionX;
            if (mateProj > onsideMax)
            {
                Reject(mate.PlayerId, RejectionOffside);
                continue;
            }

            float space = EvaluateSpaceFreedom(advert.MeetXZ, obs.VisiblePlayers, obs.SelfTeam);
            float rank = proj * 0.05f + space;
            if (rank <= bestRank) continue;

            bestRank = rank;
            bestMateId = mate.PlayerId;
            bestRegion = advert.MeetXZ;
        }

        // ai81 (Batch 2.3): when no box arrival advertisement is active, still allow a cross to an onside
        // teammate already occupying the box who has NO contradicting non-box advertisement (so CheckShort
        // adverts are respected and _communication == null fixtures stay unchanged).
        if (bestMateId == 0)
        {
            for (int i = 0; i < obs.VisiblePlayers.Count; i++)
            {
                PerceivedEntity mate = obs.VisiblePlayers[i];
                if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;
                if (mate.Role == TacticalRole.Goalkeeper) continue;

                if (_communication.Runs.TryGetAdvertisement(obs.SelfTeam, mate.PlayerId, obs.Tick, out _))
                    continue;

                Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
                float mateProj = mateXZ.X * obs.AttackingDirectionX;
                if (mateProj < CrossBoxProjX || MathF.Abs(mateXZ.Y) > 18f) continue;
                if (mateProj > onsideMax)
                {
                    Reject(mate.PlayerId, RejectionOffside);
                    continue;
                }

                Vector2 targetPoint = LeadRaisedTarget(obs, mate, ballXZ, mateXZ);
                float space = EvaluateSpaceFreedom(targetPoint, obs.VisiblePlayers, obs.SelfTeam);
                if (space < 0.25f) continue;

                float rank = mateProj * 0.05f + space;
                if (rank <= bestRank) continue;

                bestRank = rank;
                bestMateId = mate.PlayerId;
                bestRegion = targetPoint;
            }
        }

        if (bestMateId == 0) return;
        if (!TryGetVisibleEntity(obs, bestMateId, out PerceivedEntity target)) return;

        float lane = EvaluateLaneClearance(ballXZ, bestRegion, obs.VisiblePlayers, obs.SelfTeam);
        LoftedPassTerms terms = _passSuccess.EstimateRaised(
            obs, target, bestRegion, RaisedPassProfile.Cross, lane);
        if (!terms.Feasible) return;

        if (terms.CompletionProbability01 < MinViableDeliveryCompletion01)
        {
            Reject(bestMateId, RejectionLowCompletion);
            return;
        }

        ReceptionValueTerms reception = _receptionValue.Evaluate(
            obs, bestMateId, terms.LandingXZ, terms.LandingPressure01);
        float loss = ActionValueScale.LossCost(obs.PerceivedBallPosition.X * obs.AttackingDirectionX);
        float crossForward = (bestRegion.X - obs.SelfPosition.X) * obs.AttackingDirectionX;
        // ai81: unblocked aerial crosses clear ground blockers, so use effective airborne lane clearance.
        float effectiveCrossLane = terms.LaneBlocked
            ? lane
            : 1f - PassSuccessModel.AirborneGroundLaneWeight * (1f - lane);
        float crossPreference = PassPreference(obs, crossForward, effectiveCrossLane)
            + (obs.SelfTendencies.CrossPreference01 - PlayerTendencyBaselines.CrossPreference)
            * CrossPreferenceScale;
        ValueTerms valueTerms = new(
            terms.CompletionProbability01, reception.Value, loss, crossPreference);

        Vector2 aim = SimMath.SafeNormalize(bestRegion - ballXZ, new Vector2(obs.AttackingDirectionX, 0f));
        var command = new FootballerCommand(
            aim, aim, false, false, false, false, false, Vector3.Zero,
            KickIntentType.Cross, new Vector3(aim.X, 0f, aim.Y), terms.Power01, 0f)
        {
            IntendedReceiverId = bestMateId
        };

        _lastCandidates.Add(new UtilityCandidate($"CrossTo#{bestMateId}", valueTerms.Value, command)
        {
            Key = new CandidateKey(CandidateKind.Pass, bestMateId, CrossPassTag),
            Terms = valueTerms,
            TargetXZ = new Vector3(terms.LandingXZ.X, 0f, terms.LandingXZ.Y)
        });
    }

    // ---------------------------------------------------------------------------------------------
    // The driven ball (A5.5b): a hard flat delivery to an announced arrival.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Shortest ball worth driving, in metres. Below this a rolled pass is already at the receiver almost as
    /// quickly, so the driven ball's only advantage (it gets there before a defender can) buys nothing.
    /// </summary>
    internal const float DrivenMinDistanceMeters = 12f;

    /// <summary>
    /// Offers at most one <b>driven</b> delivery: a flat, hard ball struck to be at a team-mate's announced
    /// meeting region <b>when he gets there</b> (A5.5b).
    ///
    /// This is the delivery the model could not see before. A driven ball first touches the ground inside ten
    /// metres and reaches a man twenty metres away by skipping and rolling, so the landing-based raised
    /// estimate could only ever offer it to somebody standing within reach of the first bounce. With arrival
    /// semantics (<see cref="RaisedPassModel.TryPowerForArrival"/>) the ball is timed to the promise, and its
    /// own profile prices the pace: it arrives sooner than a rolled ball, which is why it beats a defender,
    /// and it is harder to kill, which is what it pays. Like the cross it is a delivery to an announced
    /// arrival — the run board is the targeting, not a second channel.
    ///
    /// AIB-02f: the ball is aimed and measured from <paramref name="ballXZ"/>, the perceived ball position,
    /// not the player's centre. The old code planned from <c>selfXZ</c>, which put an angular offset on the
    /// aim whenever the ball sat 0.5–0.9 m off the carrier — the same origin defect the ground passes had
    /// already been fixed for (audit F01).
    /// </summary>
    private void AddDrivenCandidate(in FootballerObservation obs, Vector2 ballXZ)
    {
        if (_communication is null) return;

        int bestMateId = 0;
        Vector2 bestRegion = default;
        LoftedPassTerms bestTerms = default;
        ValueTerms bestValueTerms = default;
        float bestScore = float.NegativeInfinity;
        float loss = ActionValueScale.LossCost(obs.PerceivedBallPosition.X * obs.AttackingDirectionX);

        float onsideMax = OffsideTactics.MaxAttackingProjection(_currentOffsideLineProjX);
        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity mate = obs.VisiblePlayers[i];
            if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;
            if (mate.Role == TacticalRole.Goalkeeper) continue;

            Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            float mateProj = mateXZ.X * obs.AttackingDirectionX;
            if (mateProj > onsideMax)
            {
                Reject(mate.PlayerId, RejectionOffside);
                continue;
            }

            Vector2 drivenTarget;
            PassArrivalPromise promise;
            bool hasAdvert = _communication.Runs.TryGetAdvertisement(
                                 obs.SelfTeam, mate.PlayerId, obs.Tick, out RunAdvertisement advert) &&
                             advert.MeetTick > obs.Tick;
            if (hasAdvert)
            {
                drivenTarget = advert.MeetXZ;
                float distAdv = Vector2.Distance(ballXZ, drivenTarget);
                if (distAdv < DrivenMinDistanceMeters || distAdv > MaxPassDistanceMeters) continue;
                promise = new PassArrivalPromise(
                    drivenTarget,
                    advert.TicksUntilMeeting(obs.Tick) * SimConstants.FixedDeltaTime,
                    advert.MeetRadiusMeters,
                    advert.Promise01(obs.Tick));
            }
            else
            {
                // ai81 (Batch 2.3): allow fast driven passes to open switch/flank or forward outlets
                // (>= 16 m, clean flat corridor) when no advert is active.
                float distOpen = Vector2.Distance(ballXZ, mateXZ);
                if (distOpen < 16f || distOpen > MaxPassDistanceMeters) continue;

                float forwardOpen = (mateXZ.X - obs.SelfPosition.X) * obs.AttackingDirectionX;
                bool isWideSwitch = MathF.Abs(mateXZ.Y - ballXZ.Y) >= TeamCallPlanner.SwitchMinLateralMeters;
                if (!isWideSwitch && forwardOpen < 10f) continue;

                float openSpace = EvaluateSpaceFreedom(mateXZ, obs.VisiblePlayers, obs.SelfTeam);
                if (openSpace < 0.60f) continue;

                drivenTarget = mateXZ;
                float arrivalEst = Math.Clamp(distOpen / 19.0f, 0.70f, 2.0f);
                promise = new PassArrivalPromise(drivenTarget, arrivalEst, 3.5f, 0.90f);
            }

            Vector2 drivenAim = SimMath.SafeNormalize(drivenTarget - ballXZ, new Vector2(obs.AttackingDirectionX, 0f));
            float lane = EvaluateLaneClearance(ballXZ, drivenTarget, obs.VisiblePlayers, obs.SelfTeam);
            if (!hasAdvert && lane < 0.75f) continue;

            LoftedPassTerms terms = _passSuccess.EstimateRaised(
                obs, mate, drivenTarget, RaisedPassProfile.Driven, lane, promise);
            if (!terms.Feasible || terms.LaneBlocked) continue;
            if (terms.CompletionProbability01 < MinViableDeliveryCompletion01) continue;

            // ai81: prevent fast driven passes near touchlines from skipping straight out of play.
            float postDrivenDist = RaisedPassModel.Default.DistanceAtTime(
                RaisedPassProfile.Driven, terms.Power01, terms.FlightTimeSeconds + 0.45f);
            Vector2 postDrivenXZ = ballXZ + drivenAim * postDrivenDist;
            if (MathF.Abs(postDrivenXZ.X) > _pitch.HalfLength - 0.5f ||
                MathF.Abs(postDrivenXZ.Y) > _pitch.HalfWidth - 0.5f)
            {
                continue;
            }

            ReceptionValueTerms reception = _receptionValue.Evaluate(
                obs, mate.PlayerId, terms.LandingXZ, terms.LandingPressure01);
            float forward = (drivenTarget.X - obs.SelfPosition.X) * obs.AttackingDirectionX;
            float drivenPref = PassPreference(obs, forward, lane)
                               + ApplySwitchPreferences(obs, mate, terms.LandingXZ, terms.CompletionProbability01)
                               + LineBreakPreference(
                                   ballXZ, terms.LandingXZ, obs.AttackingDirectionX,
                                   obs.VisiblePlayers, obs.SelfTeam, lane,
                                   terms.CompletionProbability01);
            var valueTerms = new ValueTerms(
                terms.CompletionProbability01, reception.Value, loss, drivenPref);

            if (valueTerms.Value <= bestScore) continue;
            bestScore = valueTerms.Value;
            bestValueTerms = valueTerms;
            bestMateId = mate.PlayerId;
            bestRegion = drivenTarget;
            bestTerms = terms;
        }

        if (bestMateId == 0) return;

        // AIB-02f: aimed from the ball, matching the plan and the lane measurement above.
        Vector2 aim = SimMath.SafeNormalize(bestRegion - ballXZ, new Vector2(obs.AttackingDirectionX, 0f));
        var command = new FootballerCommand(
            aim, aim, false, false, false, false, false, Vector3.Zero,
            KickIntentType.DrivenPass, new Vector3(aim.X, 0f, aim.Y), bestTerms.Power01, 0f)
        {
            IntendedReceiverId = bestMateId
        };

        _lastCandidates.Add(new UtilityCandidate($"DrivenTo#{bestMateId}", bestScore, command)
        {
            Key = new CandidateKey(CandidateKind.Pass, bestMateId, DrivenPassTag),
            Terms = bestValueTerms,
            TargetXZ = new Vector3(bestTerms.LandingXZ.X, 0f, bestTerms.LandingXZ.Y)
        });
    }

    // ---------------------------------------------------------------------------------------------
    // The cutback (A5.5b): the ground delivery into the box from the byline.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Attack-relative projection the carrier must reach for a cutback, in metres (22.5 m out).
    ///
    /// The strict byline (46 m and beyond) was measured at zero offers in three matches: this side does not
    /// carry the ball into the corner often enough for a rule that only fires there to be evidence of
    /// anything. The wide final third is where the cutback's situation actually arises — a carrier who has
    /// run out of room wide, and a runner arriving in the box in front of him but behind the ball.
    /// </summary>
    internal const float CutbackCarrierMinProjX = 30f;

    /// <summary>How wide the carrier must be for a cutback, in metres from the centre.</summary>
    internal const float CutbackCarrierMinLateralMeters = 12f;

    /// <summary>
    /// How far behind the ball the announced region must be for the ball to be a cutback, in metres.
    ///
    /// Three metres, not a token margin: the standard box arrival sits 11 m from the goal line, so a carrier
    /// on the byline is only a few metres in front of it. The bar exists to tell a cutback from a ball played
    /// sideways into the same region, not to demand a long backward pass.
    /// </summary>
    internal const float CutbackMinBehindMeters = 3f;

    /// <summary>Attack-relative projection the announced region must still reach, in metres.</summary>
    internal const float CutbackMinRegionProjX = 24f;

    /// <summary>
    /// Offers a <b>cutback</b>: a ground ball pulled back from the byline into a team-mate's announced arrival
    /// (A5.5b).
    ///
    /// The cutback is the delivery that solves the situation the cross cannot: against a defence that sits
    /// behind the ball, no forward run can arrive inside the box legally — the run generator clamps a box
    /// arrival to the believed offside line (A5.4), so the announced region is at the edge of the box rather
    /// than in it. A carrier who has taken the ball to the byline can still play backwards into that region,
    /// because a ball played from beyond the receiver is onside by construction. Measured, that is exactly
    /// where the box arrivals are sitting: the cross is only ever offered when the defensive line is deep
    /// enough to leave the box itself onside, and the cutback covers the other case.
    ///
    /// It is a ground pass to a promised region and is planned and priced exactly like one
    /// (<see cref="PassPlanner.PlanGroundPassToRegion"/> plus the promise); what makes it its own candidate is
    /// that the generic run pass is pre-ranked by forward progress, and a region <b>behind</b> the carrier
    /// ranks last by construction — it would be pruned before it was ever planned.
    /// </summary>
    private void AddCutbackCandidate(in FootballerObservation obs, Vector2 ballXZ, Vector2 selfXZ)
    {
        if (_communication is null) return;

        float selfProj = selfXZ.X * obs.AttackingDirectionX;
        if (selfProj < CutbackCarrierMinProjX) return;
        if (MathF.Abs(selfXZ.Y) < CutbackCarrierMinLateralMeters) return;

        int bestMateId = 0;
        Vector2 bestRegion = default;
        RunAdvertisement bestAdvert = default;
        bool hasAdvert = false;
        float bestRank = float.NegativeInfinity;
        Vector2 oppGoalXZ = new(obs.AttackingDirectionX * _pitch.HalfLength, 0f);
        float carrierDistToGoal = Vector2.Distance(selfXZ, oppGoalXZ);

        for (int i = 0; i < obs.VisiblePlayers.Count; i++)
        {
            PerceivedEntity mate = obs.VisiblePlayers[i];
            if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;
            if (mate.Role == TacticalRole.Goalkeeper) continue;

            if (!_communication.Runs.TryGetAdvertisement(
                    obs.SelfTeam, mate.PlayerId, obs.Tick, out RunAdvertisement advert))
            {
                continue;
            }

            // ai85: accept Underlap/InBehind/Pin box adverts alongside LateBoxArrival/BlindSideArrival.
            if (advert.Kind is not (RunKind.LateBoxArrival or RunKind.BlindSideArrival or RunKind.Underlap or RunKind.InBehind or RunKind.Pin))
                continue;
            if (advert.MeetTick <= obs.Tick) continue;

            float regionProj = advert.MeetXZ.X * obs.AttackingDirectionX;
            if (regionProj < CutbackMinRegionProjX) continue;
            if (regionProj > selfProj - CutbackMinBehindMeters) continue;
            if (MathF.Abs(advert.MeetXZ.Y) > 18f) continue;

            float space = EvaluateSpaceFreedom(advert.MeetXZ, obs.VisiblePlayers, obs.SelfTeam);
            float rank = regionProj * 0.05f + space;
            if (rank <= bestRank) continue;

            bestRank = rank;
            bestMateId = mate.PlayerId;
            bestRegion = advert.MeetXZ;
            bestAdvert = advert;
            hasAdvert = true;
        }

        // ai85: when a wide final-third carrier reaches deep (selfProj >= CutbackCarrierMinProjX) and no
        // advertised arrival sits behind the ball, still offer a crisp pullback to an open teammate occupying
        // the central/edge-of-box cutback zone (24 m..selfProj - 2 m, |z| <= 14 m, meaningfully more central
        // than the wide carrier). Kept behind `_communication is not null` so no-comms unit fixtures stay intact.
        if (bestMateId == 0)
        {
            float carrierAbsZ = MathF.Abs(selfXZ.Y);
            for (int i = 0; i < obs.VisiblePlayers.Count; i++)
            {
                PerceivedEntity mate = obs.VisiblePlayers[i];
                if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;
                if (mate.Role == TacticalRole.Goalkeeper) continue;

                // Mirror AddCrossCandidate: do not play a feet cutback to a teammate actively advertising a run elsewhere.
                if (_communication.Runs.TryGetAdvertisement(obs.SelfTeam, mate.PlayerId, obs.Tick, out _))
                    continue;

                Vector2 mateXZ = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
                float mateProj = mateXZ.X * obs.AttackingDirectionX;
                if (mateProj < CutbackMinRegionProjX || mateProj > selfProj - 2.0f) continue;
                if (MathF.Abs(mateXZ.Y) > 14f || MathF.Abs(mateXZ.Y) >= carrierAbsZ - 4.0f) continue;

                float distToBall = Vector2.Distance(ballXZ, mateXZ);
                if (distToBall < MinPassDistanceMeters || distToBall > 26f) continue;

                float space = EvaluateSpaceFreedom(mateXZ, obs.VisiblePlayers, obs.SelfTeam);
                if (space < 0.20f) continue;

                float rank = mateProj * 0.05f + space;
                if (rank <= bestRank) continue;

                bestRank = rank;
                bestMateId = mate.PlayerId;
                bestRegion = mateXZ;
            }
        }

        if (bestMateId == 0) return;
        if (!TryGetVisibleEntity(obs, bestMateId, out PerceivedEntity target)) return;

        PassPlan plan;
        PassArrivalPromise promise = default;
        if (hasAdvert)
        {
            float arriveInSeconds = bestAdvert.TicksUntilMeeting(obs.Tick) * SimConstants.FixedDeltaTime;
            float reachHorizon = MathF.Max(TimeToReachModel.DefaultHorizonSeconds, arriveInSeconds + 0.25f);
            ReachEstimate liveReach = TimeToReachModel.ToPoint(
                ReachKinematics.FromEntity(target), bestRegion, reachHorizon);
            if (!liveReach.Reachable)
            {
                Reject(bestMateId, RejectionUnplannable);
                return;
            }

            float targetArrive = liveReach.Seconds;
            float dist = Vector2.Distance(ballXZ, bestRegion);
            float crispFloor = _passPlanner.MinCrispPower01(dist);
            bool hasCrispFlight = _passPlanner.TryGetFlightTime(crispFloor, dist, out float crispFlight);

            // ai85: use crisp-when-on-time / 6.0 m/s paced floor (matching TryBuildRunPassOption), clamping
            // plannedArrive >= crispFlight whenever crispFloor is active so an already-in-box target never
            // forces PlanGroundPassToRegion to bisect upward to Power01 = 1.00 or incur a mistiming penalty.
            ChoosePromisedRunPower(
                ballXZ, bestRegion, targetArrive, bestAdvert.MeetRadiusMeters,
                out float cutbackMinPower, out float cutbackMinArrivalSpeed);
            float plannedArrive = cutbackMinPower > 0f && hasCrispFlight
                ? MathF.Max(targetArrive, crispFlight)
                : MathF.Max(0.25f, targetArrive);
            plan = _passPlanner.PlanGroundPassToRegion(
                ballXZ, bestRegion, plannedArrive, cutbackMinPower, cutbackMinArrivalSpeed);
            if (!plan.Feasible)
            {
                plan = _passPlanner.PlanGroundPassToRegion(ballXZ, bestRegion, plannedArrive);
            }
            if (!plan.Feasible)
            {
                Reject(bestMateId, RejectionUnplannable);
                return;
            }

            promise = new PassArrivalPromise(
                bestRegion, plannedArrive, bestAdvert.MeetRadiusMeters, bestAdvert.Promise01(obs.Tick),
                ContestArrivalSeconds: MathF.Max(0.01f, targetArrive));
            if (RolledPastPromiseMeters(plan, ballXZ, promise) > EffectivePromiseCatchRadiusMeters(plan.DistanceMeters))
            {
                Reject(bestMateId, RejectionRolledPastPromise);
                return;
            }
        }
        else
        {
            Vector2 mateVelXZ = new(target.EstimatedVelocity.X, target.EstimatedVelocity.Z);
            float dist = Vector2.Distance(ballXZ, bestRegion);
            float crispFloor = _passPlanner.MinCrispPower01(dist);
            plan = _passPlanner.PlanGroundPass(
                ballXZ, bestMateId, bestRegion, mateVelXZ, MaxReceivableSpeed,
                extraLeadMeters: 0f, extraLeadDirection: Vector2.Zero,
                maxLeadMeters: FeetPassMaxLeadMeters, minPower01: crispFloor,
                receiverCommittedToRun: false);
            if (!plan.Feasible)
            {
                Reject(bestMateId, RejectionUnplannable);
                return;
            }
        }

        float lane = EvaluateLaneClearance(
            ballXZ, plan.TargetXZ, obs.VisiblePlayers, obs.SelfTeam, chargeUncertainty: true);
        PassSuccessTerms terms = _passSuccess.Estimate(obs, target, plan, lane, promise);

        if (terms.LaneBlocked)
        {
            Reject(bestMateId, RejectionLaneBlocked);
            return;
        }

        // AIB-02e: the cutback is a delivery to an announced arrival into the box — it keeps the delivery
        // floor, so raising the ordinary ground-pass floor cannot delete it.
        if (terms.CompletionProbability01 < MinViableDeliveryCompletion01)
        {
            Reject(bestMateId, RejectionLowCompletion);
            return;
        }

        ReceptionValueTerms reception = _receptionValue.Evaluate(
            obs, bestMateId, plan.TargetXZ, terms.DefenderPressure01);
        float loss = ActionValueScale.LossCost(obs.PerceivedBallPosition.X * obs.AttackingDirectionX);
        float forward = (plan.TargetXZ.X - obs.SelfPosition.X) * obs.AttackingDirectionX;
        // ai91 Phase 1.2: when the carrier is already inside the box with a good central/angled shot,
        // apply the same backward-pass guard as ToFeet/Recycle rather than rewarding a pullback to the D.
        float goalMouthAngle = GoalMouthAngleDegrees(selfXZ, new Vector3(oppGoalXZ.X, 0f, 0f));
        bool inBoxGoodShot = IsInOpponentPenaltyArea(obs) &&
                             carrierDistToGoal <= 16.5f &&
                             goalMouthAngle >= 16.0f &&
                             HasViableShotCandidate(InBoxViableShotMinUtility);
        float preference;
        if (inBoxGoodShot && forward < 0f)
        {
            preference = PassPreference(obs, forward, lane) - ActionValueScale.BackwardTerritoryCost * 2.0f;
        }
        else
        {
            // ai85: pulling the ball back from the byline into the penalty spot moves closer to goal rather
            // than retreating; score PassPreference on goal approach so a cutback is not taxed like a back-pass.
            float goalApproach = MathF.Max(forward, carrierDistToGoal - Vector2.Distance(plan.TargetXZ, oppGoalXZ));
            preference = PassPreference(obs, goalApproach, lane);
        }
        var valueTerms = new ValueTerms(
            terms.CompletionProbability01, reception.Value, loss, preference);

        var command = new FootballerCommand(
            plan.AimDirectionXZ, plan.AimDirectionXZ, false, false, false, false, false, Vector3.Zero,
            KickIntentType.GroundPass,
            new Vector3(plan.AimDirectionXZ.X, 0f, plan.AimDirectionXZ.Y), plan.Power01, 0f)
        {
            IntendedReceiverId = bestMateId
        };

        _lastCandidates.Add(new UtilityCandidate($"CutbackTo#{bestMateId}", valueTerms.Value, command)
        {
            Key = new CandidateKey(CandidateKind.Pass, bestMateId, CutbackPassTag),
            Terms = valueTerms,
            TargetXZ = new Vector3(plan.TargetXZ.X, 0f, plan.TargetXZ.Y)
        });
    }

    /// <summary>Slowest a receiver must be moving to be offered a ball into the space ahead of him.</summary>
    internal const float MinRunIntoSpaceSpeed = 1.5f;

    /// <summary>
    /// True when a pass into the space ahead of this teammate is a genuinely different option from a
    /// pass to his feet (A4.1). Three things make it real: he is actually running (a stationary player has
    /// no run to be played into, and the through lead then puts the ball five metres past a man who was
    /// never going anywhere), he is not running back toward the passer, and there is room in front of him
    /// to play into. A runner who is already sprinting forward usually ends up with the same target as a
    /// feet pass (the planner leads him by the flight time anyway), and the success model then rejects the
    /// doubled lead — which is the correct answer, not a gap.
    /// </summary>
    private bool RunsIntoSpace(in FootballerObservation obs, in PerceivedEntity mate, float offsideLineProjX)
    {
        Vector2 velocity = new(mate.EstimatedVelocity.X, mate.EstimatedVelocity.Z);
        if (velocity.Length() < MinRunIntoSpaceSpeed) return false;
        if (velocity.X * obs.AttackingDirectionX < -0.5f) return false;

        // Eligibility is judged where the runner is when the ball is played, not where the lead lands.
        float mateProjX = mate.EstimatedPosition.X * obs.AttackingDirectionX;
        if (mateProjX > offsideLineProjX - 1.75f) return false;

        Vector2 aheadXZ = new(
            mate.EstimatedPosition.X + obs.AttackingDirectionX * ThroughLeadMeters,
            mate.EstimatedPosition.Z);
        // A4.11: the room ahead was 5 m before the feet-pass lead was tightened. Refusing a feet pass to
        // a runner removed the AI's forward option in the final third, where the room ahead is rarely
        // 5 m, and the side stopped shooting in short matches; 3.6 m of room is enough for a ball into
        // the space ahead to be worth offering.
        return EvaluateSpaceFreedom(aheadXZ, obs.VisiblePlayers, obs.SelfTeam) > 0.40f;
    }

}
