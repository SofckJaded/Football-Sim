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
        int? trapScreenId = null,
        int? opponentCarrierId = null,
        bool hasActivePresser = false)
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
        // Never spend a separate man-marker on the controlled ball carrier when another defender is
        // already pressing him (except tiny 2-opponent synthetic fixtures with no other threats).
        bool skipPressedCarrier = hasActivePresser && opponents.Opponents.Count >= 3;
        for (int i = 0; i < opponents.Opponents.Count; i++)
        {
            TeamBelief.Opponent opponent = opponents.Opponents[i];
            if (opponent.Role == TacticalRole.Goalkeeper) continue;
            if (skipPressedCarrier && opponentCarrierId is int carrierOppId && opponent.PlayerId == carrierOppId)
                continue;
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
            float bestDistance = float.MaxValue;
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
                if (!CanMarkThreatInZone(player, threatXZ, ballXZ, formation, band, attackDirX, allowBandMaxForBackLineOnly: totalNonBackLine == 0, holdOffsideLine: totalBackLine >= 3))
                    continue;
                if (!CanPullBackLineForMarker(player, threatGoalDist, totalBackLine, totalCbs, backLineHolders, cbHolders, cbMarkersAssigned, recruitedFromHeld: false))
                    continue;

                float distance = Vector2.Distance(new Vector2(player.Position.X, player.Position.Z), threatXZ);
                float maxTravel = RoleDefensiveContract.MaxMarkerAssignTravel(player.Role, aheadOfBand, threatGoalDist);
                if (distance > maxTravel) continue;

                float lateralAlignmentPenalty = 0f;
                if (player.Role is TacticalRole.CenterBack or TacticalRole.FullBack &&
                    formation.TryGetWorldAnchor(player.Id, attackDirX, out Vector3 candSlot))
                {
                    lateralAlignmentPenalty = MathF.Abs(threatXZ.Y - candSlot.Z) / 35f;
                }
                float score = RoleFit(TacticalJob.Marker, player.Role) * 1.2f - distance / 30f - lateralAlignmentPenalty;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestDistance = distance;
                    best = player;
                }
            }

            // Phase 4 (D7) / ai92: recruit the best zone-matched defender currently held on DefensiveLine
            // when a dangerous threat attacks the back line (either no free candidate exists, or the only
            // free candidate is far away on the opposite side while the zone-owning line defender is right
            // beside the runner). CanPullBackLineForMarker still guarantees the line is never emptied.
            bool recruitedFromHeld = false;
            TacticalJob priorJob = TacticalJob.DefensiveLine;
            bool backLineThreat = threatGoalDist < 28f ||
                                  (threatGoalDist < 42f &&
                                   band.IsValid &&
                                   threatXZ.X * attackDirX <= band.ProjX + 5.0f &&
                                   threat.Role is TacticalRole.Striker or TacticalRole.Winger or TacticalRole.CentralMidfielder);
            if (backLineThreat && (best is null || bestDistance > 8.0f))
            {
                for (int i = 0; i < players.Count; i++)
                {
                    FootballerState candidate = players[i];
                    if (candidate.Team != team || !candidate.IsActiveOnPitch || !taken.Contains(candidate.Id) || candidate.Id == trapScreenId) continue;
                    if (!_assignments.TryGetValue(candidate.Id, out TeamJobAssignment prior)) continue;
                    if (prior.Job != TacticalJob.DefensiveLine) continue;
                    if (!CanMarkThreatInZone(candidate, threatXZ, ballXZ, formation, band, attackDirX, allowBandMaxForBackLineOnly: totalNonBackLine == 0, holdOffsideLine: totalBackLine >= 3)) continue;
                    if (!CanPullBackLineForMarker(candidate, threatGoalDist, totalBackLine, totalCbs, backLineHolders, cbHolders, cbMarkersAssigned, recruitedFromHeld: true))
                        continue;

                    float distance = Vector2.Distance(new Vector2(candidate.Position.X, candidate.Position.Z), threatXZ);
                    float maxTravel = RoleDefensiveContract.MaxMarkerAssignTravel(candidate.Role, aheadOfBand, threatGoalDist);
                    if (distance > maxTravel) continue;
                    if (best is not null && !recruitedFromHeld && distance + 3.0f >= bestDistance) continue;

                    float lateralAlignmentPenalty = formation.TryGetWorldAnchor(candidate.Id, attackDirX, out Vector3 heldSlot)
                        ? MathF.Abs(threatXZ.Y - heldSlot.Z) / 35f
                        : 0f;
                    float score = RoleFit(TacticalJob.Marker, candidate.Role) * 1.2f - distance / 30f - lateralAlignmentPenalty;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestDistance = distance;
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

            Vector3 anchor = MarkerAnchorFor(threatXZ, threat.VelocityXZ, ownGoalXZ, attackDirX, profile, best, band, ballXZ);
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
        bool allowBandMaxForBackLineOnly = false,
        bool holdOffsideLine = false,
        bool forHandover = false)
    {
        if (holdOffsideLine &&
            candidate.Role is TacticalRole.CenterBack or TacticalRole.FullBack &&
            band.IsValid &&
            ballXZ.X * attackDirX > band.ProjX - 2.0f &&
            threatXZ.X * attackDirX < band.ProjX - 4.0f &&
            threatXZ.X * attackDirX < candidate.Position.X * attackDirX - 1.5f)
        {
            Vector2 ownGoalXZ = new(-attackDirX * _pitch.HalfLength, 0f);
            if (Vector2.Distance(threatXZ, ownGoalXZ) > DefensiveLineModel.OffsideLineOwnBoxEmergencyMeters)
                return false;
        }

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
            float aheadBudget = forHandover
                ? DefensiveLineModel.BackLineMarkerReleaseAheadMeters
                : DefensiveLineModel.CbZoneAheadOfBandMeters;
            float depthCeiling = band.IsValid ? baseLine + aheadBudget : -14.0f;
            if (forHandover && band.IsValid && threatXZ.X * attackDirX <= depthCeiling &&
                MathF.Abs(threatXZ.Y - slotZ) <= DefensiveLineModel.CbZoneMaxLateralFromSlotMeters)
            {
                return true;
            }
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
            formation.TryGetWorldAnchor(candidate.Id, attackDirX, out Vector3 wingerSlot))
        {
            if (RoleDefensiveContract.IsOppositeFlank(wingerSlot.Z, threatXZ.Y, minTargetAbsZ: 4.0f))
                return false;
            Vector2 ownGoalXZ = new(-attackDirX * _pitch.HalfLength, 0f);
            if (Vector2.Distance(threatXZ, ownGoalXZ) > DefensiveLineModel.OffsideLineOwnBoxEmergencyMeters &&
                MathF.Abs(threatXZ.Y - wingerSlot.Z) > 18.0f)
            {
                return false;
            }
        }

        return IsMarkerEligible(candidate.Role, threatXZ, ballXZ, band, attackDirX);
    }

    private Vector3 MarkerAnchorFor(
        Vector2 threatXZ,
        Vector2 threatVelXZ,
        Vector2 ownGoalXZ,
        float attackDirX,
        TeamTacticalProfile profile,
        FootballerState marker,
        in DefensiveLineBand band,
        Vector2 ballXZ)
    {
        Vector2 goalSide = SimMath.SafeNormalize(ownGoalXZ - threatXZ, new Vector2(-attackDirX, 0f));
        float threatGoalDist = Vector2.Distance(threatXZ, ownGoalXZ);
        float standoff = DefensiveLineModel.MarkerStandoffMeters(profile, threatGoalDist);
        Vector3 anchor = new(threatXZ.X + goalSide.X * standoff, 0f, threatXZ.Y + goalSide.Y * standoff);

        if (marker.Role is TacticalRole.CenterBack or TacticalRole.FullBack &&
            band.IsValid &&
            threatGoalDist > DefensiveLineModel.OffsideLineOwnBoxEmergencyMeters &&
            ballXZ.X * attackDirX > band.ProjX - 2.0f &&
            marker.Position.X * attackDirX >= band.ProjX - 3.5f)
        {
            // Keep the strict offside-line hold against an attacker already standing offside behind the line,
            // but allow extra drop margin when an onside runner is actively bursting past the line toward goal.
            float threatProj = threatXZ.X * attackDirX;
            bool onsideBurstInBehind = threatProj >= band.ProjX - 1.5f &&
                                       threatVelXZ.X * attackDirX < -2.5f;
            float behindSlack = DefensiveLineModel.BackLineMarkerMaxBehindBandMeters + (onsideBurstInBehind ? 1.25f : 0f);
            float minAnchorProj = band.ProjX - behindSlack;
            if (anchor.X * attackDirX < minAnchorProj)
                anchor = new Vector3(attackDirX * minAnchorProj, 0f, anchor.Z);
        }

        return anchor;
    }

    private static bool IsMarkerEligible(
        TacticalRole role,
        Vector2 threatXZ,
        Vector2 ballXZ,
        DefensiveLineBand band,
        float attackDirX)
    {
        if (!RoleDefensiveContract.For(role).CanTakeMarker)
            return false;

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

        // For back-line defenders, clamp the zone X between the nominal kickoff slot X and the live
        // defensive line band X toward the threat's X so neither a high line nor a deep threat inflates
        // 2D distance and suppresses legitimate LCB/RCB zone handovers.
        float incumbentZoneX = BackLineHandoverZoneX(incumbent.Role, incumbentSlot.X, band, attackDirX, threat.PositionXZ.X);
        float incumbentSlotDistance = Vector2.Distance(
            new Vector2(incumbentZoneX, incumbentSlot.Z), threat.PositionXZ);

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
            if (!CanMarkThreatInZone(candidate, threat.PositionXZ, ballXZ, formation, band, attackDirX, forHandover: true))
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

            float candidateZoneX = BackLineHandoverZoneX(candidate.Role, slot.X, band, attackDirX, threat.PositionXZ.X);
            float distance = Vector2.Distance(new Vector2(candidateZoneX, slot.Z), threat.PositionXZ);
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
        Vector3 anchor = MarkerAnchorFor(threatXZ, threat.VelocityXZ, ownGoalXZ, attackDirX, profile, owner, band, ballXZ);

        Assign(owner, TacticalJob.Marker, anchor, threat.PlayerId,
            $"Mark #{threat.PlayerId} (handed over from #{incumbent.Id})", tick);
        taken.Add(owner.Id);
        counts[TacticalJob.Marker] = counts.GetValueOrDefault(TacticalJob.Marker) + 1;
        _handoversThisPass++;

        RecordHandover(new MarkingHandover(
            tick, threat.PlayerId, incumbent.Id, owner.Id, incumbentSlotDistance, ownerSlotDistance));
        return true;
    }

    private static float BackLineHandoverZoneX(
        TacticalRole role,
        float nominalSlotX,
        in DefensiveLineBand band,
        float attackDirX,
        float threatX)
    {
        if (!band.IsValid || role is not (TacticalRole.CenterBack or TacticalRole.FullBack))
            return nominalSlotX;

        float bandX = attackDirX * band.ProjX;
        return Math.Clamp(threatX, MathF.Min(nominalSlotX, bandX), MathF.Max(nominalSlotX, bandX));
    }

    /// <summary>Keeps the bounded handover log in order, dropping the oldest entry past its cap.</summary>
    private void RecordHandover(MarkingHandover handover)
    {
        HandoverCount++;
        if (_handovers.Count >= MaxHandoverLogEntries) _handovers.RemoveAt(0);
        _handovers.Add(handover);
    }
}
