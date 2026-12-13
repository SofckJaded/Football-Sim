using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;

namespace FootballSim.Tactics;

public sealed partial class TeamJobCoordinator
{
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
}
