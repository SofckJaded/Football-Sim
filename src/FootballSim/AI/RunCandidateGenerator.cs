using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Tactics;

namespace FootballSim.AI;

/// <summary>
/// A5.1/A5.2: generates the bounded set of off-ball paths one player may run from his assigned duty, and
/// scores them.
///
/// <b>Why paths and not an anchor.</b> The team allocator (<see cref="TeamJobCoordinator"/>) decides
/// <i>who</i> does what — one player per duty, one allocator, unchanged. This object decides <i>where that
/// duty goes and when</i>: a depth runner against a high line has an in-behind path, a pin path and a box
/// arrival, and which one is worth running is a question about space, timing and the pass that could find
/// him. Before A5 the answer was always "walk to the anchor", so a run was a shape and a shape never
/// arrived anywhere.
///
/// <b>Bounded, twice.</b> The vocabulary per duty is a fixed short list (never more than four kinds), and
/// the set is truncated to <see cref="AiRuntimeConfig.MaxRunCandidates"/> in the order the kinds are
/// listed — support and depth before speculation. Decoys are declared but not generated; see
/// <see cref="RunKind.Decoy"/>.
///
/// <b>Adoption.</b> The path the player chooses is frozen for its window (<see cref="RunIntent"/>): the
/// meeting region stops moving, so a run is a run and not a target that chases the ball. The frozen path
/// is re-scored every tick against the live picture and competes with the fresh ones, which is what lets a
/// collapsing space end it early — but it does not re-time itself, so committing to a run cannot be
/// silently extended by a favourable tick.
///
/// <b>Announcement.</b> An adopted run is published to the team's <see cref="RunAdvertisementBoard"/>
/// (A5.3): where the runner means to meet the ball, when, and how sure he is, after the board's
/// communication delay. That is what lets the carrier play to the region instead of guessing a lead, and
/// what lets a claim extend this run's window to the ball's own arrival rather than expiring underneath
/// the pass.
///
/// <b>Ablation (A9.2).</b> Announcing is the A5.3 team channel and <see cref="RunAdvertisementBoard.Enabled"/>
/// is its switch. With the channel disabled nothing is published or heard, so a claim can never extend the
/// run and there are no team-mate arrivals to complement: the runner's own run — the generated path set, the
/// frozen intent and its release by its own window — is exactly as it was. Only the team channel goes.
///
/// This object owns per-player state (the adopted intent) and is reset with the controller (A1.5): a run
/// chosen before a restart is a run into a passage of play that ended.
/// </summary>
public sealed class RunCandidateGenerator
{

    /// <summary>
    /// Most paths one duty can offer before configuration truncation. Four kinds is the widest duty
    /// (a depth runner: in behind, pin, late box arrival, blind-side arrival).
    /// </summary>
    public const int MaxKindsPerDuty = 4;

    /// <summary>Fixed capacity of the emitted-path buffer; covers every kind plus the adopted one.</summary>
    public const int PathCapacity = 8;

    /// <summary>
    /// Gap kept between an attacking meeting point and the offside line, in metres (A5.4). The value is
    /// owned by <see cref="OffsideTactics.MarginMeters"/> — one tactical margin for the pass gate, the run
    /// region and the job target — and this alias exists because the run generator is where the margin was
    /// first named.
    /// </summary>
    public const float OnsideMarginMeters = OffsideTactics.MarginMeters;

    /// <summary>
    /// Slack on the onside test for an <i>adopted</i> run, in metres. The defensive line moves by a few
    /// tenths most ticks; without this the meeting region would be re-clamped and the intent re-adopted
    /// every second, and a run that restarts is not a run. Standing marginally beyond the line is not an
    /// offence — the ball cannot be played to him there, which the pass model already refuses — so the
    /// intent survives until the line has moved a real distance. A5.4 adds the sharper rule: once the ball
    /// has actually been played to him, the line stops mattering altogether
    /// (<see cref="OffsideTactics.IsReleased"/>).
    /// </summary>
    public const float OnsideToleranceMeters = OffsideTactics.AdoptionToleranceMeters;

    /// <summary>A path must gain at least this much ground to be a run rather than a shuffle.</summary>
    public const float MinRunGainMeters = 2.5f;

    /// <summary>How far into the space behind the line an in-behind run reaches, in metres.</summary>
    public const float InBehindRunMeters = 12f;

    /// <summary>Radius of the region a depth run means to meet the ball in, in metres.</summary>
    public const float DepthMeetRadiusMeters = 5f;

    /// <summary>Radius of a box arrival's meeting region, in metres.</summary>
    public const float BoxMeetRadiusMeters = 4.5f;

    /// <summary>Distance from the carrier at which a checking run offers itself, in metres.</summary>
    public const float CheckShortDistanceMeters = 14f;

    /// <summary>
    /// Inside this distance the player is short of the ball already and there is nothing to check: a
    /// "checking run" from twelve metres out is a shuffle, not a run. The floor sits above the meeting
    /// distance so the path always means moving toward the ball.
    /// </summary>
    public const float CheckShortMinDistanceMeters = CheckShortDistanceMeters + 3f;

    /// <summary>How far beyond the carrier an overlap aims, in metres.</summary>
    public const float OverlapAheadMeters = 7f;

    /// <summary>How far inside the carrier an underlap aims, in metres.</summary>
    public const float UnderlapAheadMeters = 5f;

    /// <summary>
    /// How far inside the <b>carrier's own lane</b> an underlap arrives, in metres. Measured from the
    /// carrier rather than from the touchline: an underlap is the run between him and the middle of the
    /// pitch, so the target has to be inside him by this much. The old `Max(12, |z| - 12)` floor got this
    /// wrong: for a carrier 8-12 m from the centre it placed the "inside" run at |z| = 12, i.e. outside him
    /// (A6.B10).
    /// </summary>
    public const float UnderlapInsideMeters = 12f;

    /// <summary>
    /// How close to the centre line an underlap may arrive, in metres. The inside offset is measured from
    /// the carrier, but it is not allowed to run him through the middle: a carrier only nine metres wide
    /// would otherwise be underlapped 9 m inside, dead centre, and that turned the reference match into a
    /// 13-7 with the keeper beaten out of position (measured at `ai37` while restating this geometry).
    /// Three metres is a stated floor, not a derived number: it keeps the run a lane inside him rather
    /// than a second central midfielder.
    /// </summary>
    public const float UnderlapMinInsideMeters = 3f;

    /// <summary>How far goal-side of the ball a recycle support falls back, in metres.</summary>
    public const float RecycleDropMeters = 8f;

    /// <summary>Nearest-defender radius inside which a pin path exists, in metres.</summary>
    public const float PinRadiusMeters = 18f;

    /// <summary>How far behind the line a pin holds its man, in metres.</summary>
    public const float PinBehindLineMeters = 0.4f;

    /// <summary>
    /// How far goal-side of his marker a decoy runs, in metres (A5.6). Small on purpose: the run is not a
    /// sprint into space, it is a step into the space the marker is responsible for, just far enough that he
    /// has to decide whether to go with it.
    /// </summary>
    public const float DecoyDrawMeters = 4f;

    /// <summary>Shortest decoy move that is a run at all, in metres. Standing still pulls nobody.</summary>
    public const float DecoyMinRunMeters = 6f;

    /// <summary>
    /// How close a team-mate's nearest opponent must be for that team-mate to be worth decoying for, in
    /// metres. He has to be marked for a decoy to free him.
    /// </summary>
    public const float DecoyMarkedMeters = 10f;

    /// <summary>Attack-relative projection from which a box arrival is worth offering, in metres.</summary>
    public const float FinalThirdProjX = 20f;

    /// <summary>How far from the goal line a box arrival meets the ball, in metres.</summary>
    public const float BoxMeetFromGoalMeters = 11f;

    /// <summary>Lateral lane of a box arrival, in metres.</summary>
    public const float BoxLaneMeters = 6f;

    /// <summary>How far goal-side of the box a timed arrival holds, in metres.</summary>
    public const float BoxHoldFromGoalMeters = 25f;

    /// <summary>Ticks a late box arrival holds before attacking the region (0.4 s).</summary>
    public const int LateArrivalHoldTicks = 24;

    /// <summary>Grace after the planned arrival during which the region is still a place to meet a ball.</summary>
    public const int ArrivalGraceTicks = 60;

    /// <summary>Below this the team is not in a state to run into space at all.</summary>
    private const float MinLaneMeters = 4f;

    /// <summary>
    /// AIB-3: effective travel weight for a <see cref="RunKind.BlindSideArrival"/> in the final third, where
    /// <see cref="RunScoring.TravelWeight"/> would otherwise price the run out of the duty.
    ///
    /// A blind-side arrival is by definition the long diagonal from the far touchline into the box: 25 m of
    /// ground, -0.22 at the full weight, against a <see cref="RunKind.HoldWidth"/> that stands still and pays
    /// nothing. Measured, that is why a far-side winger almost never advertised a far-post arrival — the duty
    /// always re-chose "hold width", and the carrier had no box target to deliver to. The approach is still
    /// paid; it is charged at this weight once the ball is in the final third, where the run is the duty's
    /// purpose rather than a speculative extra.
    /// </summary>
    public const float BlindSideFinalThirdTravelWeight = 0.05f;

    /// <summary>
    /// AIB-3: how far goalward an in-box player's live box-presence target reaches, in metres. A player on
    /// the penalty spot cannot gain <see cref="MinRunGainMeters"/> going forward without leaving the box, so
    /// his live target is a presence (or a peel-off) around his own depth, not a run into space.
    /// </summary>
    public const float BoxPresenceReachMeters = 2f;

    /// <summary>
    /// AIB-3: shortest lead between the decision and an in-box presence target's meeting tick, in ticks
    /// (2.0 s). A promise is only audible after <see cref="RunAdvertisementBoard.CommunicationDelayTicks"/>,
    /// and a delivery into the box takes about this long to arrive, so a presence advert that met sooner
    /// could never be played to: it would be stale before any carrier could hear it.
    /// </summary>
    public const int BoxPresenceMinLeadTicks = 120;

    private readonly PitchDimensions _pitch;
    private readonly RunAdvertisementBoard? _board;
    private readonly RunPath[] _paths = new RunPath[PathCapacity];
    private readonly RunScoreTerms[] _terms = new RunScoreTerms[PathCapacity];
    private int _count;
    private RunIntent? _intent;
    private int _publishedPlayerId;
    private TeamId _publishedTeam;

    /// <param name="board">
    /// The team's advertisement board (A5.3). Null when the caller has no match communication (a probe or a
    /// unit test built without one): runs then stay local to the runner, exactly as they did before A5.3.
    /// A board built with <c>enabled: false</c> is the A9.2 ablation: same local run, and nothing announced.
    /// </param>
    public RunCandidateGenerator(PitchDimensions pitch, RunAdvertisementBoard? board = null)
    {
        _pitch = pitch;
        _board = board;
    }

    /// <summary>Paths emitted by the last <see cref="Generate"/> call.</summary>
    public int Count => _count;

    /// <summary>One emitted path. <paramref name="index"/> must be below <see cref="Count"/>.</summary>
    public RunPath PathAt(int index) => _paths[index];

    /// <summary>One emitted path's score terms. <paramref name="index"/> must be below <see cref="Count"/>.</summary>
    public RunScoreTerms TermsAt(int index) => _terms[index];

    /// <summary>The run this player has adopted, if any. Published to the team board (A5.3).</summary>
    public RunIntent? Intent => _intent;

    /// <summary>
    /// Builds this decision's path set. Returns the number of paths emitted (0 when the player is not part
    /// of a possession that could use one).
    /// </summary>
    /// <param name="offsideLineProjX">The offside line from what the player can see (attack-relative projection).</param>
    /// <param name="tick">Absolute engine tick.</param>
    /// <param name="maxPaths">Bound on emitted paths (<see cref="AiRuntimeConfig.MaxRunCandidates"/>).</param>
    public int Generate(in FootballerObservation obs, float offsideLineProjX, int tick, int maxPaths)
    {
        _count = 0;

        // A run is an attacking act: it only exists while this team has the ball.
        if (obs.PossessingTeam != obs.SelfTeam) return 0;
        if (obs.SelfRole == TacticalRole.Goalkeeper) return 0;

        Vector2? anchorOrNull = obs.TacticalJobAnchor is Vector3 anchor
            ? new Vector2(anchor.X, anchor.Z)
            : null;
        if (anchorOrNull is not Vector2 dutyAnchor) return 0;

        Span<RunKind> kinds = stackalloc RunKind[MaxKindsPerDuty];
        int kindCount = KindsFor(obs.TacticalJob, kinds);
        if (kindCount == 0) return 0;

        FootballerObservation obsRef = obs;
        Vector2 selfXZ = new(obsRef.SelfPosition.X, obsRef.SelfPosition.Z);
        Vector2 ballXZ = new(obsRef.PerceivedBallPosition.X, obsRef.PerceivedBallPosition.Z);
        Vector2 carrierXZ = CarrierXZ(obsRef, ballXZ);
        float attackDirX = obsRef.AttackingDirectionX;

        // A5.5: the box arrivals the team has already announced, so this player's arrival can complement
        // them instead of crowding one of them. Built once per decision from the A5.3 board.
        TeamBoxArrivals teamBoxArrivals = CollectTeamBoxArrivals(obsRef, tick);

        // The adopted run survives only while it is still a legal, live intention under this duty.
        if (_intent is RunIntent claimed) _intent = ApplyClaim(claimed, obsRef, tick);

        if (_intent is RunIntent live &&
            !IsIntentValid(live, obsRef, offsideLineProjX, tick, _pitch.HalfLength, _pitch.PenaltyAreaLength,
                receivingBall: IsClaimLive(obsRef, tick) || OffsideTactics.IsReleased(obsRef)))
            _intent = null;

        // A5.3: once a team-mate has played the ball into the region, the frozen path is the only run on
        // offer. Re-selecting another kind is how a runner abandons a near-post run two ticks before the
        // ball lands in it; the other duties still compete (shape, press, the pass interception).
        //
        // A5.4 extends the same rule to any pass already travelling to this player, not only an announced
        // one: while the ball is on its way he may keep running — and run beyond the line — to meet it, so
        // there is nothing to re-select and no reason to clamp him.
        bool receivingBall = IsClaimLive(obsRef, tick) || OffsideTactics.IsReleased(obsRef);
        if (_intent is RunIntent receiving && receivingBall)
        {
            RunScoreTerms receivingTerms = ScorePath(receiving.Path, obsRef, carrierXZ, teamBoxArrivals);
            EmitAndRefreshConfidence(receiving, receivingTerms);
            return _count;
        }

        int budget = maxPaths < 1 ? 1 : maxPaths;
        for (int i = 0; i < kindCount && _count < budget; i++)
        {
            RunKind kind = kinds[i];

            if (_intent is RunIntent adopted && adopted.Kind == kind)
            {
                // Re-offer the frozen geometry: the meeting region, its window and the adoption tick do not
                // move, but the score — and with it the confidence the team hears — is measured again.
                RunScoreTerms adoptedTerms = ScorePath(adopted.Path, obsRef, carrierXZ, teamBoxArrivals);
                EmitAndRefreshConfidence(adopted, adoptedTerms);
                continue;
            }

            if (!TryBuild(kind, obsRef, selfXZ, ballXZ, carrierXZ, dutyAnchor, attackDirX, offsideLineProjX,
                    tick, out RunPath path))
            {
                continue;
            }

            RunScoreTerms terms = ScorePath(path, obsRef, carrierXZ, teamBoxArrivals);
            path = path with { Confidence01 = ConfidenceFrom(terms) };
            Emit(path, terms);
        }

        return _count;
    }

    /// <summary>
    /// Records what the controller actually chose. A chosen run path becomes the adopted intent with its
    /// geometry frozen; anything else ends the previous run, because a player cannot both hold a run and do
    /// something else.
    ///
    /// The adopted run is published to the team board (A5.3) on the same call: the runner tells his team
    /// where and when he will be, and the board applies the communication delay. A run that ends is
    /// withdrawn, so a carrier never plays to a region the runner has already left.
    /// </summary>
    public void NoteSelected(in FootballerObservation obs, in CandidateKey key)
    {
        if (key.Kind != CandidateKind.Run)
        {
            EndIntent();
            return;
        }

        for (int i = 0; i < _count; i++)
        {
            if (!RunTags.KeyOf(_paths[i].Kind).Equals(key)) continue;

            RunPath path = _paths[i];
            if (_intent is RunIntent existing &&
                existing.Kind == path.Kind &&
                existing.Duty == obs.TacticalJob &&
                Vector2.DistanceSquared(existing.Path.MeetXZ, path.MeetXZ) < 1e-4f)
            {
                // Same run, re-chosen: keep the adoption tick so the window does not slide every tick. It is
                // still published, because a claim may have lengthened the window since it was last heard.
                Publish(obs, existing);
                return;
            }

            var adopted = new RunIntent(path, obs.TacticalJob, obs.Tick);
            _intent = adopted;
            Publish(obs, adopted);
            return;
        }

        EndIntent();
    }

    /// <summary>Drops the path set and the adopted run, and withdraws its advertisement (A1.5/A5.3).</summary>
    public void Reset()
    {
        _count = 0;
        EndIntent();
    }

    /// <summary>
    /// Announces the adopted run to the team (A5.3). A9.2: an ablated channel (a disabled board) is never
    /// touched, so no publication state is recorded either — <see cref="EndIntent"/> has nothing to withdraw.
    /// </summary>
    private void Publish(in FootballerObservation obs, in RunIntent intent)
    {
        if (_board is null || !_board.Enabled) return;

        _board.Publish(obs.SelfTeam, obs.SelfId, intent, obs.Tick);
        _publishedPlayerId = obs.SelfId;
        _publishedTeam = obs.SelfTeam;
    }

    private void EndIntent()
    {
        // Only a run that was actually announced needs withdrawing; a player whose run was never heard (or
        // who is not the player this generator was publishing for) has nothing to retract. A9.2: with the
        // channel ablated no publication was ever recorded, so this stays a no-op.
        if (_board is { Enabled: true } && _publishedPlayerId > 0)
            _board.Withdraw(_publishedTeam, _publishedPlayerId);

        _intent = null;
        _publishedPlayerId = 0;
    }

    /// <summary>
    /// The kinds a duty may run, in the order they are offered. Support and depth come before
    /// speculation, exactly as A5.1 asks.
    /// </summary>
    public static int KindsFor(TacticalJob duty, Span<RunKind> buffer)
    {
        switch (duty)
        {
            case TacticalJob.DepthRun:
                buffer[0] = RunKind.InBehind;
                buffer[1] = RunKind.Pin;
                buffer[2] = RunKind.LateBoxArrival;
                buffer[3] = RunKind.BlindSideArrival;
                return 4;

            case TacticalJob.Overlap:
                buffer[0] = RunKind.Overlap;
                buffer[1] = RunKind.Underlap;
                buffer[2] = RunKind.CheckShort;
                return 3;

            case TacticalJob.FarSideWidth:
                buffer[0] = RunKind.HoldWidth;
                buffer[1] = RunKind.InBehind;
                // A9.6c: the far-side winger attacks the far post off a wide carrier, so a delivery has a second
                // announced target beside the depth duty's box arrival. The hold-width and decoy kinds stay.
                buffer[2] = RunKind.BlindSideArrival;
                buffer[3] = RunKind.Decoy;
                return 4;

            case TacticalJob.ThirdPlayerOption:
                // AIB-3: the #8/#10 is the late box arrival. The duty used to offer only support and depth
                // (check short, underlap, in behind, decoy), so the one attacker whose run is *designed* to
                // arrive behind the striker could never be the target of a cross. Underlap is dropped from
                // this duty's list rather than added beside: the overlap duty still owns it, and the
                // third-player option's own target is diagonal, not a lane inside a wide carrier.
                buffer[0] = RunKind.CheckShort;
                buffer[1] = RunKind.InBehind;
                buffer[2] = RunKind.LateBoxArrival;
                buffer[3] = RunKind.Decoy;
                return 4;

            case TacticalJob.NearOutlet:
                buffer[0] = RunKind.CheckShort;
                buffer[1] = RunKind.RecycleSupport;
                return 2;

            default:
                return 0;
        }
    }

    /// <summary>
    /// Geometry, timing and the arrival window for one kind. Returns false when the situation simply does
    /// not contain that path (no space behind the line, a defender nobody is pinning, too far from the
    /// box), which is how the set stays honest instead of offering every kind at every moment.
    /// </summary>
    private bool TryBuild(
        RunKind kind,
        in FootballerObservation obs,
        Vector2 selfXZ,
        Vector2 ballXZ,
        Vector2 carrierXZ,
        Vector2 dutyAnchor,
        float attackDirX,
        float offsideLineProjX,
        int tick,
        out RunPath path)
    {
        path = default;

        float halfLength = _pitch.HalfLength;
        float halfWidth = _pitch.HalfWidth;
        float selfProj = selfXZ.X * attackDirX;
        float carrierProj = carrierXZ.X * attackDirX;
        float maxAttackingProj = offsideLineProjX - OnsideMarginMeters;

        float laneZ = MathF.Abs(dutyAnchor.Y) > 1f ? dutyAnchor.Y : selfXZ.Y;
        float width01 = obs.TeamProfile.AttackingWidth01;
        float wideZ = (halfWidth - 3f) * (0.55f + 0.45f * Math.Clamp(width01, 0f, 1f));

        Vector2 meet;
        float meetRadius;
        int holdUntilTick = tick;
        Vector2 holdXZ = selfXZ;
        bool presenceMeetTick = false;

        switch (kind)
        {
            case RunKind.HoldWidth:
            {
                float side = MathF.Abs(laneZ) > 1f ? MathF.Sign(laneZ) : MathF.Sign(selfXZ.Y >= 0f ? 1f : -1f);
                float proj = MathF.Min(selfProj + 2f, maxAttackingProj);
                meet = new Vector2(attackDirX * proj, side * wideZ);
                meetRadius = 6f;
                break;
            }

            case RunKind.CheckShort:
            {
                float distanceToBall = Vector2.Distance(selfXZ, ballXZ);
                if (distanceToBall < CheckShortMinDistanceMeters) return false;

                Vector2 awayFromBall = SimMath.SafeNormalize(selfXZ - ballXZ, new Vector2(-attackDirX, 0f));
                meet = ballXZ + awayFromBall * CheckShortDistanceMeters;
                if (MathF.Abs(laneZ) > 1f)
                    meet.Y = Math.Clamp(meet.Y, laneZ - 8f, laneZ + 8f);
                meetRadius = 5f;
                break;
            }

            case RunKind.InBehind:
            {
                if (offsideLineProjX <= 10f) return false;
                if (maxAttackingProj <= selfProj + MinRunGainMeters) return false;

                float runProj = MathF.Min(maxAttackingProj, selfProj + InBehindRunMeters);
                meet = new Vector2(attackDirX * runProj, laneZ);
                meetRadius = DepthMeetRadiusMeters;
                break;
            }

            case RunKind.Overlap:
            {
                if (MathF.Abs(carrierXZ.Y) < 8f) return false;   // not a wide situation: nothing to overlap
                if (selfProj > carrierProj + 1f) return false;   // already beyond him: the overlap is done

                float side = MathF.Sign(carrierXZ.Y >= 0f ? 1f : -1f);
                float runProj = MathF.Min(maxAttackingProj, carrierProj + OverlapAheadMeters);
                meet = new Vector2(attackDirX * runProj, side * wideZ);
                meetRadius = 5f;
                break;
            }

            case RunKind.Underlap:
            {
                if (MathF.Abs(carrierXZ.Y) < 8f) return false;

                float side = MathF.Sign(carrierXZ.Y >= 0f ? 1f : -1f);
                // The meeting point is inside the carrier by up to the offset, floored so it stays a lane
                // in beside him instead of a central run. The old `Max(12, |z| - 12)` floor could put the
                // "inside" point outside a carrier who was only 8-12 m wide (A6.B10).
                float insideZ = MathF.Max(MathF.Abs(carrierXZ.Y) - UnderlapInsideMeters, UnderlapMinInsideMeters);
                insideZ = MathF.Min(insideZ, halfWidth - 6f) * side;
                float runProj = MathF.Min(maxAttackingProj, carrierProj + UnderlapAheadMeters);
                meet = new Vector2(attackDirX * runProj, insideZ);
                meetRadius = 5f;
                break;
            }

            case RunKind.RecycleSupport:
            {
                float z = Math.Clamp(laneZ, -halfWidth + 4f, halfWidth - 4f);
                meet = new Vector2(ballXZ.X - attackDirX * RecycleDropMeters, z);
                meetRadius = 5f;
                break;
            }

            case RunKind.Pin:
            {
                if (offsideLineProjX <= 10f) return false;
                if (maxAttackingProj - PinBehindLineMeters <= selfProj + MinRunGainMeters) return false;
                if (!TryNearestOpponent(obs, selfXZ, PinRadiusMeters, out Vector2 pinned)) return false;

                float pinZ = Math.Clamp(pinned.Y, -halfWidth + 5f, halfWidth - 5f);
                if (MathF.Abs(laneZ) > 1f)
                    pinZ = Math.Clamp(pinZ, laneZ - 8f, laneZ + 8f);
                meet = new Vector2(
                    attackDirX * (maxAttackingProj - PinBehindLineMeters),
                    pinZ);
                meetRadius = 4f;
                break;
            }

            case RunKind.Decoy:
            {
                // A5.6: run into the space the marker is responsible for, so that he has to decide between
                // covering it and staying with the man he is marking. The man worth pulling is the marker of
                // the most tightly marked team-mate; the space worth running into is the ground goal-side of
                // that marker, which is where he must follow to. Both bodies are the runner's own belief; the
                // run's value — whether the marker really follows and how much room that frees — is priced by
                // RunScoring.ScoreDecoy, not here. The region is clamped to the last line like every forward
                // run: a decoy standing offside is one a defender can ignore.
                if (!TryFindMostMarkedMate(obs, selfXZ, out Vector2 mateXZ, out Vector2 markerXZ)) return false;

                Vector2 draw = SimMath.SafeNormalize(markerXZ - mateXZ, new Vector2(attackDirX, 0f));
                meet = markerXZ + draw * DecoyDrawMeters;
                float decoyZ = meet.Y;
                if (MathF.Abs(laneZ) > 1f)
                    decoyZ = Math.Clamp(decoyZ, laneZ - 8f, laneZ + 8f);
                if (obs.SelfRole is TacticalRole.Winger or TacticalRole.FullBack &&
                    MathF.Abs(laneZ) > 2f &&
                    laneZ * decoyZ < 0f)
                {
                    decoyZ = MathF.Sign(laneZ) * 2f;
                }
                meet = new Vector2(
                    attackDirX * MathF.Min(meet.X * attackDirX, maxAttackingProj), decoyZ);
                meetRadius = 5f;
                if (Vector2.Distance(meet, selfXZ) < DecoyMinRunMeters) return false;
                break;
            }

            case RunKind.LateBoxArrival:
            case RunKind.BlindSideArrival:
            {
                if (kind == RunKind.LateBoxArrival)
                {
                    if (MathF.Max(carrierProj, selfProj) < FinalThirdProjX) return false;
                }
                else if (MathF.Max(carrierProj, selfProj) < FinalThirdProjX - 6f)
                {
                    return false;
                }

                float boxProj = halfLength - BoxMeetFromGoalMeters;
                float runProj = MathF.Min(boxProj, maxAttackingProj);
                bool inBoxPresence = false;

                if (runProj <= selfProj + MinRunGainMeters)
                {
                    // AIB-3: this guard is a rule about runs into space, and a striker standing in the box is
                    // not running into space — he *is* the space. Rejecting him made him invisible to the
                    // delivery model: AddCrossCandidate/AddCutbackCandidate only target announced box
                    // arrivals, so an open man on the penalty spot could never be crossed or cut back to.
                    // From the edge of the penalty area a player may instead offer a live box presence: a
                    // target at his own depth (peel-off) or just ahead of it, clamped to the offside line, so
                    // the region is still a legal place to meet a delivery. Below the box the old rule stands:
                    // a short shuffle is not a run.
                    if (selfProj < halfLength - _pitch.PenaltyAreaLength) return false;

                    inBoxPresence = true;
                    runProj = MathF.Min(maxAttackingProj, selfProj + BoxPresenceReachMeters);
                }

                float side = kind == RunKind.LateBoxArrival
                    ? (MathF.Abs(laneZ) > 1f ? MathF.Sign(laneZ) : MathF.Sign(selfXZ.Y >= 0f ? 1f : -1f))
                    : BlindSideSign(obs, attackDirX);

                meet = new Vector2(attackDirX * runProj, side * BoxLaneMeters);
                meetRadius = BoxMeetRadiusMeters;

                // A late arrival is timed, not chased: hold at the edge of the box until the window opens —
                // unless the carrier is already in the crossing zone (or a striker is attacking a final-third
                // ball), where pausing outside the box wastes the delivery window.
                bool immediateBoxAttack = carrierProj >= halfLength - 22f ||
                                          (obs.SelfRole == TacticalRole.Striker && carrierProj >= 24f);
                float holdProj = MathF.Min(maxAttackingProj, halfLength - BoxHoldFromGoalMeters);
                if (!immediateBoxAttack && holdProj > selfProj + MinRunGainMeters)
                {
                    holdXZ = new Vector2(attackDirX * holdProj, side * BoxLaneMeters);
                    holdUntilTick = tick + LateArrivalHoldTicks;
                }

                presenceMeetTick = inBoxPresence;
                break;
            }

            default:
                return false;   // no other kind has a geometry; every run kind is built here
        }

        meet = ClampToPitch(meet);
        if (!IsFinite(meet)) return false;

        ReachEstimate reach = TimeToReachModel.ToPoint(
            ReachKinematics.FromObservation(obs), meet, RunScoring.ArrivalHorizonSeconds);
        if (!reach.Reachable) return false;

        int travelTicks = (int)MathF.Ceiling(reach.Seconds / SimConstants.FixedDeltaTime);
        int holdTicks = holdUntilTick > tick ? holdUntilTick - tick : 0;
        int meetTick = tick + holdTicks + travelTicks;

        // AIB-3: a presence target can be level with the player, so the reach time alone would put the meeting
        // in the next tick or two. The advert is only audible after the communication delay and a delivery
        // needs a real flight, so the promise has to name a moment that is still ahead when it is heard.
        if (presenceMeetTick && meetTick < tick + BoxPresenceMinLeadTicks)
            meetTick = tick + BoxPresenceMinLeadTicks;

        path = new RunPath(
            kind,
            selfXZ,
            meet,
            meetRadius,
            tick,
            meetTick,
            meetTick + ArrivalGraceTicks,
            holdUntilTick,
            holdXZ,
            0f);
        return true;
    }

    /// <summary>
    /// Which side of the marker a blind-side arrival comes in on: the far post relative to the man in the
    /// box. Falls back to the player's own side when nobody is marking the space.
    /// </summary>
    private float BlindSideSign(in FootballerObservation obs, float attackDirX)
    {
        Vector2 boxCentre = new(attackDirX * (_pitch.HalfLength - BoxMeetFromGoalMeters - 4f), 0f);
        float best = float.MaxValue;
        float side = 0f;

        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity entity = visible[i];
            if (entity.Team == obs.SelfTeam) continue;
            if (entity.Role == TacticalRole.Goalkeeper) continue;

            Vector2 position = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            if (!SimMath.IsFinite(position)) continue;

            float distance = Vector2.Distance(position, boxCentre);
            if (distance >= best) continue;
            best = distance;
            side = position.Y;
        }

        if (best > 18f || MathF.Abs(side) < 1f)
            return MathF.Sign(obs.SelfPosition.Z >= 0f ? 1f : -1f);

        return side >= 0f ? -1f : 1f;
    }

    /// <summary>
    /// The most tightly marked team-mate and the man marking him (A5.6). "Marked" means his nearest believed
    /// opponent is inside <see cref="DecoyMarkedMeters"/>; a team-mate nobody is watching is not worth
    /// decoying for, because pulling a defender off him frees nothing.
    ///
    /// Returns false when nobody is marked — including when the runner himself is the most marked man, since
    /// the ball would then be the answer rather than a decoy run away from it.
    /// </summary>
    private bool TryFindMostMarkedMate(
        in FootballerObservation obs,
        Vector2 selfXZ,
        out Vector2 mateXZ,
        out Vector2 markerXZ)
    {
        float tightest = DecoyMarkedMeters;
        mateXZ = default;
        markerXZ = default;
        bool found = false;

        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity mate = visible[i];
            if (mate.Team != obs.SelfTeam || mate.PlayerId == obs.SelfId) continue;
            if (mate.Role == TacticalRole.Goalkeeper) continue;

            Vector2 matePosition = new(mate.EstimatedPosition.X, mate.EstimatedPosition.Z);
            if (!SimMath.IsFinite(matePosition)) continue;

            // Room freed at a defender or at a team-mate in his own half is not an attacking opportunity.
            if (mate.Role == TacticalRole.CenterBack) continue;
            if (matePosition.X * obs.AttackingDirectionX < 0f) continue;

            if (!TryNearestOpponent(obs, matePosition, tightest, out Vector2 marker)) continue;
            float distance = Vector2.Distance(matePosition, marker);
            if (distance >= tightest) continue;

            tightest = distance;
            mateXZ = matePosition;
            markerXZ = marker;
            found = true;
        }

        return found;
    }

    private static bool TryNearestOpponent(
        in FootballerObservation obs,
        Vector2 pointXZ,
        float radiusMeters,
        out Vector2 positionXZ)
    {
        float best = radiusMeters;
        positionXZ = default;
        bool found = false;

        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            PerceivedEntity entity = visible[i];
            if (entity.Team == obs.SelfTeam) continue;

            Vector2 position = new(entity.EstimatedPosition.X, entity.EstimatedPosition.Z);
            if (!SimMath.IsFinite(position)) continue;

            float distance = Vector2.Distance(position, pointXZ);
            if (distance >= best) continue;
            best = distance;
            positionXZ = position;
            found = true;
        }

        return found;
    }

    /// <summary>
    /// The carrier's position as this player knows it: the controlling player when there is one, the ball
    /// otherwise. Not a truth read — it comes out of the observation's own entities.
    /// </summary>
    private static Vector2 CarrierXZ(in FootballerObservation obs, Vector2 ballXZ)
    {
        if (obs.BallControllingPlayerId is int carrierId)
        {
            IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
            for (int i = 0; i < visible.Count; i++)
            {
                if (visible[i].PlayerId != carrierId) continue;
                Vector2 position = new(visible[i].EstimatedPosition.X, visible[i].EstimatedPosition.Z);
                if (SimMath.IsFinite(position)) return position;
            }
        }

        return ballXZ;
    }

    /// <summary>
    /// The whole intent is still a live, legal intention: inside its window, under the same duty, with the
    /// ball still ours, and (for a forward run) still legally receivable with a margin.
    /// </summary>
    private static bool IsIntentValid(
        in RunIntent intent,
        in FootballerObservation obs,
        float offsideLineProjX,
        int tick,
        float pitchHalfLength,
        float penaltyAreaLength,
        bool receivingBall)
    {
        if (obs.PossessingTeam != obs.SelfTeam) return false;
        if (intent.Duty != obs.TacticalJob) return false;
        if (tick > intent.Path.ExpiresTick) return false;

        if (!IsForwardRun(intent.Kind)) return true;

        // A5.4: the ball has already been played to this player, so the law has judged him — at the
        // contact. A line that stepped up since then cannot turn his run into an offence, and re-clamping
        // him here would end a run exactly when it is being delivered to.
        if (OffsideTactics.IsReleased(obs)) return true;

        float meetProj = intent.Path.MeetXZ.X * obs.AttackingDirectionX;
        if (meetProj > offsideLineProjX - OnsideMarginMeters + OnsideToleranceMeters)
            return false;

        // ai92: once a runner has already arrived at a completed forward-run MeetXZ without a pass
        // claimed or released to him, do not hold him frozen at 0 m/s through ArrivalGraceTicks when
        // open space or a box arrival still lies ahead (prevents forwards standing still outside the box).
        if (!receivingBall &&
            !intent.Path.IsHolding(tick) &&
            tick >= intent.AdoptedTick + 18 &&
            intent.Kind is RunKind.InBehind or RunKind.Overlap or RunKind.Underlap
                or RunKind.LateBoxArrival or RunKind.BlindSideArrival)
        {
            Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
            if (Vector2.Distance(selfXZ, intent.Path.MeetXZ) <= 1.5f)
            {
                float selfProj = selfXZ.X * obs.AttackingDirectionX;
                float ballProj = obs.PerceivedBallPosition.X * obs.AttackingDirectionX;
                float boxEdgeProj = pitchHalfLength - penaltyAreaLength;
                bool outsideBoxInFinalThird = ballProj >= FinalThirdProjX && selfProj < boxEdgeProj;
                bool moreSpaceAhead = offsideLineProjX - OnsideMarginMeters > selfProj + MinRunGainMeters + 1.5f;
                if (intent.Kind is RunKind.InBehind or RunKind.Overlap or RunKind.Underlap)
                {
                    if (outsideBoxInFinalThird || moreSpaceAhead)
                        return false;
                }
                else if (outsideBoxInFinalThird && moreSpaceAhead)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// A5.3: a team-mate has played the ball into this region. The window is extended to the ball's arrival
    /// (plus the claim's grace) and any timed hold is released, so the run is received rather than timed: a
    /// late box arrival must not stay at the edge of the box while the pass is landing behind him.
    /// </summary>
    private RunIntent ApplyClaim(in RunIntent intent, in FootballerObservation obs, int tick)
    {
        if (!IsClaimLive(obs, tick, out RunClaim claim)) return intent;

        int expires = Math.Max(intent.Path.ExpiresTick, claim.ArriveTick + RunAdvertisementBoard.ClaimGraceTicks);
        int holdUntil = Math.Min(intent.Path.HoldUntilTick, tick);
        if (expires == intent.Path.ExpiresTick && holdUntil == intent.Path.HoldUntilTick) return intent;

        return intent with
        {
            Path = intent.Path with { ExpiresTick = expires, HoldUntilTick = holdUntil }
        };
    }

    private bool IsClaimLive(in FootballerObservation obs, int tick) => IsClaimLive(obs, tick, out _);

    /// <summary>
    /// A5.3: is there a live claim on this runner's advertised run? A9.2: an ablated channel has no claims,
    /// so a team-mate's ball can never extend the run on an off board.
    /// </summary>
    private bool IsClaimLive(in FootballerObservation obs, int tick, out RunClaim claim)
    {
        claim = default;
        return _board is { Enabled: true } && _board.TryGetClaim(obs.SelfTeam, obs.SelfId, tick, out claim);
    }

    /// <summary>
    /// A5.5: reads the team's announced box arrivals off the A5.3 board — at most
    /// <see cref="MaxTeamBoxArrivals"/> of them, so the per-path score stays bounded and allocation-free.
    /// Only promises the player can actually hear (visible and live) and only box kinds count; a team-mate's
    /// checking run is a complementary option, not a competing arrival.
    ///
    /// A9.2: an ablated channel advertises no box arrivals, so the score sees none — the lone-runner world.
    /// </summary>
    private TeamBoxArrivals CollectTeamBoxArrivals(in FootballerObservation obs, int tick)
    {
        if (_board is null || !_board.Enabled) return TeamBoxArrivals.None;

        Vector2 first = default, second = default, third = default;
        int firstTick = 0, secondTick = 0, thirdTick = 0;
        int count = 0;

        int audible = _board.VisibleCount(obs.SelfTeam, tick);
        for (int i = 0; i < audible && count < MaxTeamBoxArrivals; i++)
        {
            if (!_board.TryGetVisibleAt(obs.SelfTeam, i, tick, out RunAdvertisement advert)) continue;
            if (advert.PlayerId == obs.SelfId) continue;
            if (!RunScoring.IsBoxArrival(advert.Kind)) continue;
            if (advert.MeetTick <= tick) continue;

            switch (count)
            {
                case 0: first = advert.MeetXZ; firstTick = advert.MeetTick; break;
                case 1: second = advert.MeetXZ; secondTick = advert.MeetTick; break;
                default: third = advert.MeetXZ; thirdTick = advert.MeetTick; break;
            }

            count++;
        }

        return new TeamBoxArrivals(first, firstTick, second, secondTick, third, thirdTick, count);
    }

    /// <summary>Box arrivals one runner considers when deciding whether his own is complementary (A5.5).</summary>
    public const int MaxTeamBoxArrivals = 3;

    /// <summary>Kinds whose meeting region must stay legally receivable before the ball is released.</summary>
    public static bool IsForwardRun(RunKind kind) => kind is RunKind.InBehind or RunKind.Overlap
        or RunKind.Underlap or RunKind.LateBoxArrival or RunKind.BlindSideArrival or RunKind.Pin;

    /// <summary>
    /// One path's score as this generator prices it: <see cref="RunScoring.Score"/> plus the AIB-3 final-third
    /// travel adjustment for a blind-side box arrival.
    ///
    /// The adjustment exists because the shared scorer charges one travel weight for every kind, and that is
    /// right for a hold or a short check but wrong for the one run whose whole geometry is a long diagonal
    /// across the box. It is applied here, on the terms, rather than in the scorer because only the run
    /// generator knows which duty is buying the run: the carrier's own value model must not change.
    /// </summary>
    private static RunScoreTerms ScorePath(
        in RunPath path,
        in FootballerObservation obs,
        Vector2 carrierXZ,
        in TeamBoxArrivals teamBoxArrivals)
    {
        RunScoreTerms terms = RunScoring.Score(path, obs, carrierXZ, obs.TeamSecurity, teamBoxArrivals);
        if (!float.IsFinite(terms.Score)) return terms;
        if (path.Kind != RunKind.BlindSideArrival) return terms;

        // Only once the ball is in the final third: before that the far-side run is a speculative extra, and
        // the full travel cost is what keeps a winger holding his width for the switch.
        float ballProj = obs.PerceivedBallPosition.X * obs.AttackingDirectionX;
        if (ballProj < FinalThirdProjX) return terms;

        float travelFraction = MathF.Min(terms.TravelMeters, 40f) / 40f;
        float rebate = (RunScoring.TravelWeight - BlindSideFinalThirdTravelWeight) * travelFraction;
        return terms with { Score = terms.Score + rebate };
    }

    /// <summary>How sure of the run the arrival race and the pass into it make the runner (A5.3 advertises it).</summary>
    private static float ConfidenceFrom(in RunScoreTerms terms)
    {
        float confidence = 0.20f + 0.55f * terms.ArrivalAdvantage01 + 0.25f * terms.PassAvailability01;
        return confidence < 0f ? 0f : confidence > 1f ? 1f : confidence;
    }

    private void Emit(in RunPath path, in RunScoreTerms terms)
    {
        if (_count >= PathCapacity) return;
        _paths[_count] = path;
        _terms[_count] = terms;
        _count++;
    }

    /// <summary>
    /// Re-offers an adopted path with its <b>live</b> confidence (A5.3). The geometry — meeting region,
    /// window, hold point, adoption tick — is frozen, but the confidence the team hears is not: a promise
    /// that keeps claiming 0.8 while the space closes is worse than no promise, because the carrier prices
    /// the ball with it. Refreshing only the confidence keeps the commitment intact and the advertisement
    /// honest.
    /// </summary>
    private void EmitAndRefreshConfidence(in RunIntent intent, in RunScoreTerms terms)
    {
        RunPath refreshed = intent.Path with { Confidence01 = ConfidenceFrom(terms) };
        if (refreshed.Confidence01 != intent.Path.Confidence01)
            _intent = intent with { Path = refreshed };

        Emit(refreshed, terms);
    }

    private Vector2 ClampToPitch(Vector2 point) => new(
        Math.Clamp(point.X, -_pitch.HalfLength + 3f, _pitch.HalfLength - 3f),
        Math.Clamp(point.Y, -_pitch.HalfWidth + 2.5f, _pitch.HalfWidth - 2.5f));

    private static bool IsFinite(Vector2 value) => float.IsFinite(value.X) && float.IsFinite(value.Y);
}
