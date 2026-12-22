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
        TacticalJob.DepthRun => _assigningBoxRunPossible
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
        TacticalJob.DepthRun => 34f,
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
    /// Phase 2 (D2) / ai91: keeps line defenders aligned with the live shifted lateral lane and tucks the
    /// weak-side full-back inside the far post while pulling CBs toward the ball-side / central corridor
    /// whenever defending a wide ball (both in our own half and mid-block / opponent half up to +25 m,
    /// so the back four stays compact instead of remaining stretched across the full width).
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
        bool inCompactZone = ballProj <= 25.0f;
        bool hasNominalSlot = formation.TryGet(player.Id, out NominalSlot slot);
        float worldSlotNormZ = hasNominalSlot ? slot.NormZ * attackDirX : anchorZ;
        if (inCompactZone &&
            player.Role == TacticalRole.FullBack &&
            MathF.Abs(ballXZ.Y) >= 8f &&
            worldSlotNormZ * ballXZ.Y < 0f)
        {
            float maxZ = inOwnThird ? 11.5f : (inOwnHalf ? 15.0f : 16.5f);
            if (hasNominalSlot && MathF.Abs(worldSlotNormZ) > 0.05f)
            {
                return worldSlotNormZ > 0f
                    ? Math.Clamp(anchorZ, 4.0f, maxZ)
                    : Math.Clamp(anchorZ, -maxZ, -4.0f);
            }
            return Math.Clamp(anchorZ, -maxZ, maxZ);
        }

        if (inCompactZone &&
            player.Role == TacticalRole.CenterBack &&
            MathF.Abs(ballXZ.Y) >= 12.0f)
        {
            bool isBallSideCb = worldSlotNormZ * ballXZ.Y >= 0f;
            if (isBallSideCb)
            {
                float maxBallSideCbZ = inOwnHalf ? 10.0f : 12.0f;
                return Math.Clamp(anchorZ, -maxBallSideCbZ, maxBallSideCbZ);
            }

            float farLimit = inOwnHalf ? 6.0f : 8.0f;
            return ballXZ.Y > 0f
                ? Math.Clamp(anchorZ, -farLimit, 4.0f)
                : Math.Clamp(anchorZ, -4.0f, farLimit);
        }

        return anchorZ;
    }

    /// <summary>
    /// Enforces a minimum lateral separation and nominal left-to-right <c>worldSlotNormZ</c> ordering
    /// across active defending <see cref="TacticalRole.CenterBack"/>s so two CBs never stack vertically
    /// or invert sides when both shade toward a central striker.
    /// </summary>
    private void EnforceCenterBackLineSeparation(
        IReadOnlyList<FootballerState> players,
        TeamId team,
        TeamFormation formation,
        float attackDirX)
    {
        Span<int> cbIndices = stackalloc int[4];
        Span<float> cbSlotZ = stackalloc float[4];
        int cbCount = 0;

        for (int i = 0; i < players.Count && cbCount < cbIndices.Length; i++)
        {
            FootballerState p = players[i];
            if (p.Team != team || !p.IsActiveOnPitch || p.Role != TacticalRole.CenterBack) continue;
            if (!_assignments.TryGetValue(p.Id, out TeamJobAssignment assigned)) continue;
            if (assigned.Job is not (TacticalJob.DefensiveLine or TacticalJob.Marker or TacticalJob.ProtectGap or TacticalJob.CoverDefender)) continue;

            float slotZ = formation.TryGetWorldAnchor(p.Id, attackDirX, out Vector3 worldSlot)
                ? worldSlot.Z
                : AnchorOf(p).Z;
            cbIndices[cbCount] = i;
            cbSlotZ[cbCount] = slotZ;
            cbCount++;
        }

        if (cbCount < 2) return;

        // Deterministic insertion sort by nominal worldSlotZ ascending (left -> right).
        for (int i = 1; i < cbCount; i++)
        {
            int idx = cbIndices[i];
            float keyZ = cbSlotZ[i];
            int j = i - 1;
            while (j >= 0 && (cbSlotZ[j] > keyZ || (MathF.Abs(cbSlotZ[j] - keyZ) < 1e-4f && players[cbIndices[j]].Id > players[idx].Id)))
            {
                cbIndices[j + 1] = cbIndices[j];
                cbSlotZ[j + 1] = cbSlotZ[j];
                j--;
            }
            cbIndices[j + 1] = idx;
            cbSlotZ[j + 1] = keyZ;
        }

        float minPitchZ = -_pitch.HalfWidth + 2.5f;
        float maxPitchZ = _pitch.HalfWidth - 2.5f;

        for (int i = 0; i < cbCount - 1; i++)
        {
            FootballerState leftCb = players[cbIndices[i]];
            FootballerState rightCb = players[cbIndices[i + 1]];
            TeamJobAssignment leftAssign = _assignments[leftCb.Id];
            TeamJobAssignment rightAssign = _assignments[rightCb.Id];

            bool leftLine = leftAssign.Job == TacticalJob.DefensiveLine;
            bool rightLine = rightAssign.Job == TacticalJob.DefensiveLine;
            bool leftAdjustable = leftAssign.Job is TacticalJob.DefensiveLine or TacticalJob.ProtectGap or TacticalJob.CoverDefender;
            bool rightAdjustable = rightAssign.Job is TacticalJob.DefensiveLine or TacticalJob.ProtectGap or TacticalJob.CoverDefender;
            if (!leftAdjustable && !rightAdjustable) continue;

            // Use 5.05 m when both sit on the same DefensiveLine X (satisfying the 5 m target floor),
            // and 4.5 m when one CB is actively man-marking or covering so we prevent physical stacking
            // without pushing the line CB away from an imminent marking handover.
            float minSep = (leftLine && rightLine) ? 5.05f : 4.5f;
            float leftZ = leftAssign.Anchor.Z;
            float rightZ = rightAssign.Anchor.Z;
            if (rightZ - leftZ >= minSep || leftZ - rightZ > 10.0f) continue;

            if (leftLine && rightLine)
            {
                float mid = 0.5f * (leftZ + rightZ);
                float newLeftZ = Math.Clamp(mid - minSep * 0.5f, minPitchZ, maxPitchZ - minSep);
                float newRightZ = Math.Clamp(newLeftZ + minSep, minPitchZ + minSep, maxPitchZ);
                RefreshKeptAnchor(leftCb.Id, leftAssign, new Vector3(leftAssign.Anchor.X, 0f, newLeftZ));
                RefreshKeptAnchor(rightCb.Id, rightAssign, new Vector3(rightAssign.Anchor.X, 0f, newRightZ));
            }
            else if (leftAdjustable && !rightLine)
            {
                // Only separate when the partner CB (rightCb) has not crossed into leftCb's nominal zone
                // (if rightCb is already closer to leftCb's slot, a marking handover is imminent).
                if (MathF.Abs(rightZ - cbSlotZ[i + 1]) <= MathF.Abs(rightZ - cbSlotZ[i]) + 1.5f)
                {
                    float minAllowedLeftZ = MathF.Max(minPitchZ, MathF.Min(leftZ, cbSlotZ[i]) - 3.5f);
                    float clampedLeftZ = Math.Clamp(rightZ - minSep, minAllowedLeftZ, maxPitchZ);
                    if (MathF.Abs(clampedLeftZ - leftZ) > 0.05f)
                        RefreshKeptAnchor(leftCb.Id, leftAssign, new Vector3(leftAssign.Anchor.X, 0f, clampedLeftZ));
                }
            }
            else if (rightAdjustable)
            {
                if (MathF.Abs(leftZ - cbSlotZ[i]) <= MathF.Abs(leftZ - cbSlotZ[i + 1]) + 1.5f)
                {
                    float maxAllowedRightZ = MathF.Min(maxPitchZ, MathF.Max(rightZ, cbSlotZ[i + 1]) + 3.5f);
                    float clampedRightZ = Math.Clamp(leftZ + minSep, minPitchZ, maxAllowedRightZ);
                    if (MathF.Abs(clampedRightZ - rightZ) > 0.05f)
                        RefreshKeptAnchor(rightCb.Id, rightAssign, new Vector3(rightAssign.Anchor.X, 0f, clampedRightZ));
                }
            }
        }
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
