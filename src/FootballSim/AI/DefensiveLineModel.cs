using System;
using System.Numerics;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;

namespace FootballSim.AI;

/// <summary>
/// The defensive line's shared depth for the current picture (A6.3).
///
/// Before this each defender's depth came from his own formation anchor and nothing else: the four of them
/// stood wherever the anchor model happened to put them, so the line was only a line by accident, and no
/// picture-level fact (is the passer being pressed? is somebody running in behind? can the keeper cover
/// the space behind?) moved it. A6.3 asks for one band the whole line stands in, derived from those facts,
/// with a bounded range so a local exception can still be a local exception.
///
/// All projections are attack-relative metres (<c>proj = x · attackDirX</c>): the team's own goal line is
/// at <c>-halfLength</c> and its opponent's at <c>+halfLength</c>, so a *smaller* projection is deeper.
/// </summary>
public readonly record struct DefensiveLineBand(
    bool IsValid,
    float ProjX,
    float MinProjX,
    float MaxProjX,
    float AnchorMeanProjX,
    float FieldPosition01,
    float PasserPressure01,
    float RunThreat01,
    float KeeperCoverage01,
    float FieldShiftMeters,
    float PressureShiftMeters,
    float BallCapShiftMeters,
    float RunShiftMeters,
    float KeeperShiftMeters,
    int DeepestRunnerId,
    float DeepestRunnerProjX,
    int KeeperId,
    float KeeperReachMeters,
    float TurnoverShiftMeters = 0f,
    float CallShiftMeters = 0f,
    float BypassDropShiftMeters = 0f)
{
    /// <summary>No usable band: the team is not defending, or it has no line to place.</summary>
    public static DefensiveLineBand None => default;

    /// <summary>
    /// True line-relative depth ceiling used by back-line leashes and defensive-duty clamps.
    /// <see cref="MaxProjX"/> is the pitch/law upper cap (often just ahead of the ball), whereas
    /// <see cref="ProjX"/> is the actual defensive line depth; this keeps the leash within 2 m of the line.
    /// </summary>
    public float LineCeilingProjX => MathF.Min(MaxProjX, ProjX + 2.0f);

    /// <summary>
    /// True when the picture contains a credible run in behind, i.e. the runner cap — not a shift term —
    /// decided the band's ceiling. Diagnostics use it to explain a line that did not step up.
    /// </summary>
    public bool HasCredibleRunner => DeepestRunnerId > 0;

    /// <summary>Compact text form for a probe or a failure message.</summary>
    public string Describe() => !IsValid
        ? "no band"
        : $"line {ProjX:F1} m in [{MinProjX:F1}, {MaxProjX:F1}] from anchors {AnchorMeanProjX:F1}" +
          $" · field {FieldShiftMeters:+0.0;-0.0} · pressure {PasserPressure01:F2} ({PressureShiftMeters:+0.0;-0.0})" +
          $" · turnover {TurnoverShiftMeters:+0.0;-0.0}" +
          $" · call {CallShiftMeters:+0.0;-0.0}" +
          $" · ball cap {BallCapShiftMeters:+0.0;-0.0}" +
          $" · run {(HasCredibleRunner ? $"#{DeepestRunnerId} at {DeepestRunnerProjX:F1} ({RunShiftMeters:+0.0;-0.0})" : "none")}" +
          $" · keeper #{KeeperId} reach {KeeperReachMeters:F1} m ({KeeperShiftMeters:+0.0;-0.0})";
}

/// <summary>
/// A6.3: one defensive line depth for the whole team, from four facts the team can actually observe, plus
/// the stylistic mix of zone and man responsibility.
///
/// The four inputs, each with one stated job:
/// <list type="bullet">
/// <item><b>field position</b> — the ball's own depth moves the line. The formation anchor already carries a
///   weak version of this (a line tied to the halfway line rather than to the ball); the band completes it,
///   so the side drops when the ball comes into its own third and squeezes up when it goes upfield.</item>
/// <item><b>passer pressure</b> — a pressured carrier is likely to play backwards or lose it, so the line
///   steps up; a carrier with time can play the ball in behind, so the line holds or drops. The pressure
///   itself is the reach model's answer for the best-placed presser (<see cref="TimeToReachModel"/>), not a
///   distance threshold: that keeps A6's one arrival estimate the only one.</item>
/// <item><b>credible runs</b> — the deepest believed opponent who is actually running at this goal caps how
///   high the line may stand, through <see cref="LineToRunnerMeters"/>. It is a cap and not a shift because
///   "somebody is running in behind" is a hard ceiling, not a preference. Age and confidence decide
///   credibility: a memory of a run from a second ago is still a run.</item>
/// <item><b>keeper sweep coverage</b> — a line may only be as high as the space behind it allows. The
///   keeper's own reach over <see cref="SweepBudgetSeconds"/> sets a second cap, which is what makes a high
///   line a property of the keeper rather than of a profile field alone.</item>
/// </list>
///
/// A6.4 adds one overlay on top of those four, not a fifth fact: the team's own turnover response
/// (<see cref="TurnoverSituation.LineShiftMeters"/>) squeezes the line up after a decision to counter-press
/// and asks it back after a decision to retreat, bounded by <see cref="MaxTurnoverShiftMeters"/> and by every
/// cap above — the turn is a reason to move the line, never a licence to leave the block.
///
/// <b>Knowledge boundary.</b> The band is a team-level fact built the way the allocator already works:
/// opponents come only from <see cref="TeamBelief"/> (what this team has seen), the team's own players are
/// its own state, and the keeper is read from his own body because he is on the same side. No opponent
/// intent, hidden attribute or live position is used, and nothing here reads another controller.
/// </summary>
public static class DefensiveLineModel
{
    // ---------------------------------------------------------------------------------------------
    // Field position.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// How far the line follows the ball, as a fraction of the ball's own projection. The formation anchor
    /// already follows it at about 0.22; this is the rest of the way to a ball-relative line.
    /// </summary>
    public const float FieldSlope = 0.24f;

    /// <summary>Largest depth the field-position term may move the line, in metres.</summary>
    public const float FieldShiftMaxMeters = 9f;

    /// <summary>
    /// How far ahead of the ball the line may ever stand, in metres. Level with the ball is a compact block;
    /// in front of it while it is near this team's own goal line is not defending at all.
    /// </summary>
    public const float AheadOfBallToleranceMeters = 2f;

    // ---------------------------------------------------------------------------------------------
    // Passer pressure.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Time-to-reach below which a carrier counts as fully pressed, in seconds.</summary>
    public const float PressedSeconds = 0.45f;

    /// <summary>Time-to-reach above which a carrier counts as completely free, in seconds.</summary>
    public const float FreeSeconds = 1.40f;

    /// <summary>
    /// How far the pressure term may move the line either way, in metres. A free passer drops it by this
    /// much and a pressed one raises it by the same, because both are bets on what the next ball is.
    /// </summary>
    public const float PressurePushMeters = 4f;

    /// <summary>Own players further than this from the believed carrier are not candidates to press him.</summary>
    private const float PressureCandidateRangeMeters = 26f;

    // ---------------------------------------------------------------------------------------------
    // Credible runs.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Age beyond which a remembered run stops being credible, in ticks (one second).</summary>
    public const int CredibleRunnerAgeTicks = 60;

    /// <summary>Speed at which an opponent counts as running at this goal, in metres per second.</summary>
    public const float MinRunSpeedMeters = 1.5f;

    /// <summary>Speed at which the threat of a run saturates, in metres per second.</summary>
    public const float RunSpeedSaturationMeters = 6f;

    /// <summary>Credibility a believed runner must reach before he caps the line.</summary>
    public const float MinRunCredibility = 0.20f;

    /// <summary>
    /// How far goal-side of the deepest runner the line stays, in metres. The line must not step up level
    /// with a man already running at the goal: that is the ball in behind that the offside trap loses.
    /// </summary>
    public const float LineToRunnerMeters = 2.5f;

    /// <summary>
    /// How far behind the shape's own opinion a runner may stand and still count as a threat to the line,
    /// in metres. An opponent already clearly behind the line is offside and cannot be played through; only
    /// the man between the line and the ball is the through-ball threat.
    /// </summary>
    public const float RunnerBehindToleranceMeters = 6f;

    /// <summary>
    /// How much of the ball's own line a runner may be ahead of and still be a through-ball threat, in
    /// metres. A man ahead of the ball cannot be played in behind: a pass to him travels away from this goal.
    /// </summary>
    public const float RunnerAheadOfBallToleranceMeters = 1f;

    // ---------------------------------------------------------------------------------------------
    // The turnover response (A6.4).
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Largest amount the team's turnover response may move the band, in metres. It is a squeeze or a drop,
    /// not a repositioning, and the four inputs above still own the depth: a counter-press can ask the line
    /// up and a retreat can ask it back, and the caps decide what either actually gets.
    /// </summary>
    public const float MaxTurnoverShiftMeters = 6f;

    /// <summary>
    /// Largest amount a step/drop team call (A7.2) may move the band, in metres. Smaller than the turnover
    /// response on purpose: a call is one player's delayed opinion about the picture, a preference layered
    /// on the band — not a second depth model, and never a bypass of the caps below it.
    /// </summary>
    public const float MaxCallShiftMeters = 3f;

    // ---------------------------------------------------------------------------------------------
    // Keeper coverage.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Time the keeper is assumed to have to reach a ball played behind the line, in seconds.</summary>
    public const float SweepBudgetSeconds = 3f;

    /// <summary>Metres between keeper-reach probes; the scan stops at the first unreachable probe.</summary>
    private const float KeeperProbeStepMeters = 6f;

    /// <summary>Number of probes in the keeper's reach scan (36 m ahead of where he stands).</summary>
    private const int KeeperProbeCount = 6;

    /// <summary>
    /// Metres of slack between the keeper's measured sweep reach and the line he may stand behind. A
    /// defender still has his own recovery run and the crossbar behind him; the keeper is the last resort,
    /// not the only cover. The number is measured, not chosen in the abstract: a keeper covers 17.5 m in the
    /// 3 s budget from a mean depth of -49 m, so at 16 m of slack the term bound on 42 % of defending samples
    /// and pulled the line 3.8 m deeper than the shape it replaced — a goalkeeper deciding the block rather
    /// than covering it. At 24 m it binds only for a deliberately high line, which is the property the plan
    /// asks for (a high line needs a sweeper keeper), while leaving ordinary defending to the other three
    /// inputs.
    /// </summary>
    public const float KeeperSlackMeters = 24f;

    /// <summary>Reach at which the keeper's coverage reads as complete, in metres. Diagnostics only.</summary>
    public const float KeeperReferenceMeters = 30f;

    // ---------------------------------------------------------------------------------------------
    // Bounds and local exceptions.
    // ---------------------------------------------------------------------------------------------

    /// <summary>How close to his own goal line the band's floor sits, in metres.</summary>
    public const float OwnGoalSafetyMeters = 5f;

    /// <summary>How far a line player on the ball's side of the pitch may step ahead of the band, in metres.</summary>
    public const float BallSideAdvanceMeters = 0.75f;

    /// <summary>Lateral distance from the ball inside which a line player counts as ball-side, in metres.</summary>
    public const float BallSideLaneMeters = 12f;

    /// <summary>How far a line player on the far side of the pitch tucks behind the band, in metres.</summary>
    public const float FarSideTuckMeters = 0.25f;

    /// <summary>Lateral distance from the ball beyond which a line player counts as far-side, in metres.</summary>
    public const float FarSideLaneMeters = 26f;

    /// <summary>Shared bypass-risk drop applied to the whole line when the press is beaten, in metres.</summary>
    public const float BypassDropMeters = 2.5f;

    /// <summary>Bypass risk at which the shared defensive line drops toward its own goal.</summary>
    public const float DropBypassRisk = 0.45f;

    /// <summary>How far a line player's own lateral lane may drift from his slot, in metres.</summary>
    private const float MaxLateralDriftMeters = 6f;

    /// <summary>How far ahead of band.ProjX a CenterBack may step while still inside his defensive zone.</summary>
    public const float CbZoneAheadOfBandMeters = 3.0f;

    /// <summary>Maximum lateral drift from his slot Z a CenterBack may make to mark/challenge outside emergency box play.</summary>
    public const float CbZoneMaxLateralFromSlotMeters = 9.0f;

    /// <summary>How far ahead of band.ProjX a FullBack may step to engage in his own wide channel.</summary>
    public const float FbZoneAheadOfBandMeters = 4.5f;

    /// <summary>Maximum lateral drift from his slot Z a FullBack may make to mark/challenge.</summary>
    public const float FbZoneMaxLateralFromSlotMeters = 11.0f;

    /// <summary>How far ahead of band.ProjX a held CB/FB marker may stay before releasing his man to midfield.</summary>
    public const float BackLineMarkerReleaseAheadMeters = 5.0f;

    /// <summary>Maximum metres a CB/FB marker may drop behind <see cref="DefensiveLineBand.ProjX"/> outside own-box emergency.</summary>
    public const float BackLineMarkerMaxBehindBandMeters = 2.0f;

    /// <summary>Maximum metres a CB/FB cover defender may drop behind <see cref="DefensiveLineBand.ProjX"/> outside own-box emergency.</summary>
    public const float BackLineCoverMaxBehindBandMeters = 2.5f;

    /// <summary>Distance from own goal line inside which tracking runners goal-side takes precedence over holding an offside line.</summary>
    public const float OffsideLineOwnBoxEmergencyMeters = 18.0f;

    /// <summary>
    /// Shared AI76 back-line zone contract: returns whether <paramref name="targetXZ"/> lies inside a
    /// back-line defender's own depth and lateral channel (with own-box emergency override). Non-back-line
    /// roles are unbound and always return <c>true</c>.
    /// </summary>
    public static bool IsInsideBackLineZone(
        TacticalRole role,
        Vector2 targetXZ,
        float slotZ,
        in DefensiveLineBand band,
        float attackDirX,
        float pitchHalfLength)
    {
        if (role is not (TacticalRole.CenterBack or TacticalRole.FullBack))
            return true;

        float targetProj = targetXZ.X * attackDirX;
        bool inOwnBoxEmergency = targetProj <= -pitchHalfLength + 18.0f;
        if (inOwnBoxEmergency)
            return true;

        if (role == TacticalRole.CenterBack)
        {
            float depthCeiling = band.IsValid ? band.ProjX + CbZoneAheadOfBandMeters : -14.0f;
            return targetProj <= depthCeiling &&
                   MathF.Abs(targetXZ.Y - slotZ) <= CbZoneMaxLateralFromSlotMeters;
        }

        float fbDepthCeiling = band.IsValid ? band.ProjX + FbZoneAheadOfBandMeters : -10.0f;
        return targetProj <= fbDepthCeiling &&
               MathF.Abs(targetXZ.Y - slotZ) <= FbZoneMaxLateralFromSlotMeters;
    }

    // ---------------------------------------------------------------------------------------------
    // Style: the zone/man mix.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// How man-oriented this profile is, in 0–1. Pressing intensity is the main derived term — a side that
    /// presses has to pick up runners — and compactness is the second: a compact side can afford to mark
    /// because the space it leaves behind is small. A deep, non-pressing side stays zonal. A9.1 adds the
    /// profile's own <see cref="TeamTacticalProfile.ManOrientation01"/> as the third term, because "press
    /// hard" and "pick up a man" are different statements: at the same pressing and compactness a side can
    /// choose to stay zonal or to mark. The term is a bias around the neutral 0.50, so a profile that does
    /// not name a style gets exactly the share it got before A9.1.
    /// </summary>
    public static float ManShare01(in TeamTacticalProfile profile) => Clamp01(
        0.35f +
        0.90f * (Clamp01(profile.PressingIntensity01) - 0.5f) +
        0.50f * (Clamp01(profile.Compactness01) - 0.5f) +
        ManOrientationShareWeight * (Clamp01(profile.ManOrientation01) - 0.5f));

    /// <summary>
    /// How much a fully man-oriented profile (<see cref="TeamTacticalProfile.ManOrientation01"/> 1) adds to
    /// the derived share, in 0–1. Chosen so the explicit axis is a real but subordinate term: at the neutral
    /// pressing and compactness alone it spans ±0.275 of share, enough to cross one marker threshold, and it
    /// cannot on its own turn a passive side into a three-man-marking side.
    /// </summary>
    public const float ManOrientationShareWeight = 0.55f;

    /// <summary>
    /// How many opponents this profile marks man-for-man, 1–3. Two thresholds rather than a rounding, so the
    /// shipped presets land on distinct numbers: direct counterattack 1 (zonal), possession 2, gegenpress 3.
    /// </summary>
    public static int MarkerCount(in TeamTacticalProfile profile)
    {
        float share = ManShare01(profile);
        return 1 + (share >= 0.50f ? 1 : 0) + (share >= 0.85f ? 1 : 0);
    }

    /// <summary>
    /// The goal-side standoff a marker holds from the man he picked up, in metres. It was the constant 1.9 m
    /// before A9.1; the profile's <see cref="TeamTacticalProfile.ManOrientation01"/> now tightens it (to
    /// 1.45 m at 1) or loosens it (2.35 m at 0), so a man-oriented side stands closer to its man than a zonal
    /// side of the same pressing intensity would. Exactly 1.9 m at the neutral 0.5.
    /// </summary>
    public static float MarkerStandoffMeters(in TeamTacticalProfile profile) =>
        MarkerStandoffBaseMeters - MarkerStandoffManSwingMeters * (Clamp01(profile.ManOrientation01) - 0.5f);

    /// <summary>
    /// Phase 4 (D7): tightens marker standoff linearly by up to 0.55 m inside 22 m of own goal so
    /// attackers cannot receive and turn freely on the penalty spot.
    /// </summary>
    public static float MarkerStandoffMeters(in TeamTacticalProfile profile, float distanceToOwnGoalMeters)
    {
        float baseStandoff = MarkerStandoffMeters(profile);
        float boxTightening01 = Clamp01((22f - distanceToOwnGoalMeters) / 22f);
        return MathF.Max(0.95f, baseStandoff - 0.55f * boxTightening01);
    }

    /// <summary>The pre-A9.1 marker standoff, in metres — the neutral value of <see cref="MarkerStandoffMeters"/>.</summary>
    public const float MarkerStandoffBaseMeters = 1.9f;

    /// <summary>How much a fully man-oriented profile tightens the marker standoff, in metres.</summary>
    public const float MarkerStandoffManSwingMeters = 0.9f;

    // ---------------------------------------------------------------------------------------------
    // The band.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// Evaluates the band for one team. Returns <see cref="DefensiveLineBand.None"/> when the team has no
    /// outfield line player at all (a fragment, an eleven of strikers): there is nothing to give a depth to.
    /// </summary>
    public static DefensiveLineBand Evaluate(
        TeamId team,
        IReadOnlyList<FootballerState> players,
        BallState ball,
        BallPossessionSnapshot possession,
        TeamBelief opponents,
        TeamTacticalProfile profile,
        float attackDirX,
        PitchDimensions pitch,
        float turnoverShiftMeters = 0f,
        float callShiftMeters = 0f,
        int? effectivePresserId = null)
    {
        float anchorSum = 0f;
        int lineCount = 0;
        FootballerState? keeper = null;

        for (int i = 0; i < players.Count; i++)
        {
            FootballerState player = players[i];
            if (player.Team != team || !player.IsActiveOnPitch) continue;

            if (player.Role == TacticalRole.Goalkeeper)
            {
                keeper = player;
                continue;
            }

            if (!HoldsLineSlot(player.Role)) continue;

            Vector3 anchor = player.TacticalAnchor == Vector3.Zero ? player.Position : player.TacticalAnchor;
            anchorSum += anchor.X * attackDirX;
            lineCount++;
        }

        if (lineCount == 0) return DefensiveLineBand.None;

        float anchorMean = anchorSum / lineCount;
        float ballProj = ball.Position.X * attackDirX;
        float minProj = -pitch.HalfLength + OwnGoalSafetyMeters;

        // Field position: drops decisively when play enters our half (up to FieldShiftMaxMeters = 9 m)
        // while keeping opponent-half push bounded (+6 m) so direct counters cannot easily get behind.
        float fieldShift = ballProj < 0f
            ? Math.Clamp(FieldSlope * ballProj, -FieldShiftMaxMeters, 0f)
            : Math.Clamp(0.16f * ballProj, 0f, 6f);

        // Passer pressure: the one arrival estimate, asked about the best-placed presser.
        float pressure01 = PasserPressure01(players, team, possession, opponents, attackDirX);
        float pressureShift = PressurePushMeters * (pressure01 - 0.5f) * 2f;

        // A6.4: the team's own answer to the turnover squeezes the line up or asks it back. It is bounded
        // here as well as by the caller, because it must never become a fifth depth model.
        float turnoverShift = float.IsFinite(turnoverShiftMeters)
            ? Math.Clamp(turnoverShiftMeters, -MaxTurnoverShiftMeters, MaxTurnoverShiftMeters)
            : 0f;

        // A7.2: the line caller's delayed step/drop preference. Bounded here as well as by the caller,
        // because it must never become a fifth depth model; the caps below are applied after it and still
        // bind.
        float callShift = float.IsFinite(callShiftMeters)
            ? Math.Clamp(callShiftMeters, -MaxCallShiftMeters, MaxCallShiftMeters)
            : 0f;

        // Shared bypass drop: when the team's press has been bypassed (carrier goal-side of the effective
        // presser with no goal-side cover near the ball, or an attacker threatening in behind while pressure is low),
        // the whole line drops together on the same tick instead of individual sight-cone Drop overrides splitting the line.
        float bypassDropShift = ComputeBypassDropShift(
            players, team, possession, opponents, attackDirX, pitch, anchorMean, pressure01, effectivePresserId);

        float target = anchorMean + fieldShift + pressureShift + turnoverShift + callShift + bypassDropShift;

        // Credible runs cap the line before anything else does.
        float runThreat01 = 0f;
        int runnerId = 0;
        float runnerProj = 0f;
        float maxProj = ballProj + AheadOfBallToleranceMeters;
        if (TryDeepestRunner(opponents, attackDirX, ballProj, anchorMean, out runnerId, out runnerProj, out runThreat01))
        {
            float runCap = runnerProj - LineToRunnerMeters;
            if (runCap < maxProj) maxProj = runCap;
        }

        float beforeRun = MathF.Min(target, ballProj + AheadOfBallToleranceMeters);
        float ballCapShift = beforeRun - target;
        float afterRun = MathF.Min(beforeRun, maxProj);
        float runShift = afterRun - beforeRun;

        // Keeper coverage caps what the space behind the line can be. No keeper in the fixture is not a
        // keeper who cannot sweep: the cap simply does not apply.
        float keeperReach = KeeperReach(keeper, attackDirX);
        float keeperProj = 0f;
        float beforeKeeper = afterRun;
        float afterKeeper = afterRun;
        if (keeper is { IsActiveOnPitch: true })
        {
            keeperProj = keeper.Position.X * attackDirX;
            float keeperCap = keeperProj + keeperReach + KeeperSlackMeters;
            if (keeperCap < maxProj) maxProj = keeperCap;
            afterKeeper = MathF.Min(beforeKeeper, keeperCap);
        }

        float keeperShift = afterKeeper - beforeKeeper;

        // The ball cap and the own-goal safety floor can contradict each other when the ball is inside
        // the safety band: a ball 1.5 m from the goal line caps the line at -49 m, while the floor would
        // put it at -47.5 m, i.e. 3.5 m ahead of the ball. The cap is the hard rule (a defender must not
        // stand upfield of a ball on his own byline); the floor is a shape preference. Drop the floor to
        // the cap in that case, but never let any cap place a body behind the goal line.
        if (maxProj < -pitch.HalfLength) maxProj = -pitch.HalfLength;
        if (maxProj < minProj) minProj = maxProj;

        float proj = Math.Clamp(afterKeeper, minProj, maxProj);
        float field01 = Clamp01(0.5f + ballProj / (2f * pitch.HalfLength));
        float keeperCoverage01 = Clamp01(keeperReach / KeeperReferenceMeters);

        return new DefensiveLineBand(
            IsValid: true,
            ProjX: proj,
            MinProjX: minProj,
            MaxProjX: maxProj,
            AnchorMeanProjX: anchorMean,
            FieldPosition01: field01,
            PasserPressure01: pressure01,
            RunThreat01: runThreat01,
            KeeperCoverage01: keeperCoverage01,
            FieldShiftMeters: fieldShift,
            PressureShiftMeters: pressureShift,
            BallCapShiftMeters: ballCapShift,
            RunShiftMeters: runShift,
            KeeperShiftMeters: keeperShift,
            DeepestRunnerId: runnerId,
            DeepestRunnerProjX: runnerProj,
            KeeperId: keeper?.Id ?? 0,
            KeeperReachMeters: keeperReach,
            TurnoverShiftMeters: turnoverShift,
            CallShiftMeters: callShift,
            BypassDropShiftMeters: bypassDropShift);
    }

    /// <summary>
    /// Maximum smooth defensive-line shift speed (metres per second) outside own-box emergencies,
    /// shared bypass drops, or turnover retreats. Scaled by the coordinator's recompute interval
    /// (~0.65 m per 6-tick / 0.10 s recompute) so single-tick pressure noise cannot snap the line.
    /// </summary>
    public const float MaxSmoothStepSpeedMetersPerSecond = 6.5f;

    /// <summary>
    /// Bounded per-recompute step cap on <see cref="DefensiveLineBand.ProjX"/> so a single-tick
    /// pressure-reading fluctuation cannot snap the whole defensive line several metres in one second.
    /// Waived during own-box emergencies, shared bypass drops, or turnover retreats, and always
    /// respects the raw band's hard <c>[MinProjX, MaxProjX]</c> safety/ball/run/keeper caps.
    /// </summary>
    public static DefensiveLineBand SmoothBand(
        in DefensiveLineBand raw,
        in DefensiveLineBand previous,
        float ballProj,
        float pitchHalfLength,
        TurnoverResponse turnoverResponse,
        float maxStepMeters = 0.65f)
    {
        if (!raw.IsValid || !previous.IsValid)
            return raw;

        bool ownBoxEmergency = ballProj <= -pitchHalfLength + OffsideLineOwnBoxEmergencyMeters;
        bool bypassOrRetreat = raw.BypassDropShiftMeters < -0.5f || turnoverResponse == TurnoverResponse.Retreat;
        if (ownBoxEmergency || bypassOrRetreat)
            return raw;

        float delta = raw.ProjX - previous.ProjX;
        if (MathF.Abs(delta) <= maxStepMeters)
            return raw;

        float smoothedProj = previous.ProjX + MathF.Sign(delta) * maxStepMeters;
        smoothedProj = Math.Clamp(smoothedProj, raw.MinProjX, raw.MaxProjX);
        return raw with { ProjX = smoothedProj };
    }

    /// <summary>
    /// The depth one line player stands at inside the band. The band is shared; the exceptions are local and
    /// bounded: the ball-side defender may step up to <see cref="BallSideAdvanceMeters"/> to meet the ball,
    /// the far-side one tucks in by <see cref="FarSideTuckMeters"/>, and neither may leave the band's own
    /// range — so a local exception can never defeat the credible-run or keeper cap that set the range.
    /// </summary>
    public static float ProjFor(in DefensiveLineBand band, float playerZ, float ballZ)
    {
        if (!band.IsValid) return 0f;

        float lateral = MathF.Abs(playerZ - ballZ);
        float proj = band.ProjX;
        if (lateral <= BallSideLaneMeters) proj += BallSideAdvanceMeters;
        else if (lateral >= FarSideLaneMeters) proj -= FarSideTuckMeters;

        return Math.Clamp(proj, band.MinProjX, band.MaxProjX);
    }

    /// <summary>
    /// Where a line player's own slot sits laterally, allowing for the few metres the shape may drift, so a
    /// defender who has stepped across does not flip his local exception every recompute.
    /// </summary>
    public static float ProjForPlayer(in DefensiveLineBand band, FootballerState player, Vector2 ballXZ)
    {
        Vector3 anchor = player.TacticalAnchor == Vector3.Zero ? player.Position : player.TacticalAnchor;
        float drift = MathF.Abs(player.Position.Z - anchor.Z);
        float anchorZ = anchor.Z;
        if (drift > MaxLateralDriftMeters)
        {
            // He is genuinely playing elsewhere (a pulled-across full-back): his body is the honest lane.
            anchorZ = player.Position.Z;
        }

        float ballZ = ballXZ.Y;
        return ProjFor(band, anchorZ, ballZ);
    }

    /// <summary>
    /// Roles the band's depth is averaged from. The same roles the line assignment places on the band (M7):
    /// a defensive midfielder holds a vacancy slot of his own (the coverage request's job), not a place on
    /// the back line, so averaging his anchor into the band pulled the back four 1.6–2.6 m upfield on every
    /// defending pass while he himself never stood there.
    /// </summary>
    public static bool HoldsLineSlot(TacticalRole role) =>
        role is TacticalRole.CenterBack or TacticalRole.FullBack;

    // ---------------------------------------------------------------------------------------------
    // Inputs.
    // ---------------------------------------------------------------------------------------------

    /// <summary>
    /// How hard the ball carrier is being pressed right now, 0–1, from the best-placed of this team's own
    /// players. 0.5 is "cannot say" (no carrier, or one nobody on this team has seen), which is the value
    /// that leaves the line where the anchors put it.
    /// </summary>
    /// <remarks>
    /// M6: an <i>unseen</i> carrier answers "cannot say" (0.5), not 0.35. The old value was a guess dressed
    /// as a measurement and it moved the whole line 1.2 m for a player this team knows nothing about, which is
    /// the opposite of what the paragraph above promises. The unpressed case is different and stays at 0.25:
    /// seeing a carrier nobody can close down <i>is</i> a fact — nobody is pressing him — so the line drops.
    /// </remarks>
    private static float PasserPressure01(
        IReadOnlyList<FootballerState> players,
        TeamId team,
        BallPossessionSnapshot possession,
        TeamBelief opponents,
        float attackDirX)
    {
        if (possession.State != BallControlState.Controlled ||
            possession.PossessionTeam == team ||
            possession.ControllingPlayerId is not int carrierId)
        {
            return 0.5f;
        }

        if (!TryBelieved(opponents, carrierId, out TeamBelief.Opponent carrier)) return 0.5f;

        float best = float.MaxValue;
        for (int i = 0; i < players.Count; i++)
        {
            FootballerState player = players[i];
            if (player.Team != team || !player.IsActiveOnPitch) continue;
            if (player.Role == TacticalRole.Goalkeeper) continue;

            Vector2 selfXZ = new(player.Position.X, player.Position.Z);
            if (Vector2.Distance(selfXZ, carrier.PositionXZ) > PressureCandidateRangeMeters) continue;

            ReachEstimate estimate = TimeToReachModel.ToMovingPoint(
                ReachKinematics.From(player), carrier.PositionXZ, carrier.VelocityXZ,
                horizonSeconds: FreeSeconds);

            if (estimate.Seconds < best) best = estimate.Seconds;
        }

        if (best == float.MaxValue) return 0.25f;

        return Clamp01((FreeSeconds - best) / (FreeSeconds - PressedSeconds));
    }

    private static float ComputeBypassDropShift(
        IReadOnlyList<FootballerState> players,
        TeamId team,
        BallPossessionSnapshot possession,
        TeamBelief opponents,
        float attackDirX,
        PitchDimensions pitch,
        float anchorMean,
        float pressure01,
        int? effectivePresserId)
    {
        if (possession.State != BallControlState.Controlled ||
            possession.PossessionTeam == team ||
            possession.ControllingPlayerId is not int carrierId)
        {
            return 0f;
        }

        if (!TryBelieved(opponents, carrierId, out TeamBelief.Opponent carrier))
            return 0f;

        Vector2 ownGoalXZ = new(-attackDirX * pitch.HalfLength, 0f);
        Vector2 goalSide = SimMath.SafeNormalize(ownGoalXZ - carrier.PositionXZ, new Vector2(-attackDirX, 0f));

        // Prefer the elected effective presser when available; otherwise fall back to the physically nearest
        // active outfield defender. If any outfield teammate is cleanly goal-side within 6 m of the carrier,
        // the press is not beaten even when a bypassed attacker/winger happens to stand closer behind the ball.
        FootballerState? presser = null;
        FootballerState? nearestOutfield = null;
        float bestDistSq = float.MaxValue;
        bool hasGoalSideCoverNearCarrier = false;
        const float goalSideCoverRadiusSq = 6.0f * 6.0f;

        for (int i = 0; i < players.Count; i++)
        {
            FootballerState player = players[i];
            if (player.Team != team || !player.IsActiveOnPitch || player.Role == TacticalRole.Goalkeeper)
                continue;

            Vector2 pXZ = new(player.Position.X, player.Position.Z);
            float distSq = Vector2.DistanceSquared(pXZ, carrier.PositionXZ);
            if (effectivePresserId.HasValue && player.Id == effectivePresserId.Value)
                presser = player;

            if (distSq < bestDistSq)
            {
                bestDistSq = distSq;
                nearestOutfield = player;
            }

            if (distSq <= goalSideCoverRadiusSq &&
                Vector2.Dot(pXZ - carrier.PositionXZ, goalSide) > 0f)
            {
                hasGoalSideCoverNearCarrier = true;
            }
        }

        presser ??= nearestOutfield;
        if (presser is null) return 0f;

        Vector2 presserXZ = new(presser.Position.X, presser.Position.Z);
        bool carrierBypassed = !hasGoalSideCoverNearCarrier &&
                               Vector2.Dot(carrier.PositionXZ - presserXZ, goalSide) > 0f;
        float risk = carrierBypassed ? 0.5f : 0f;

        IReadOnlyList<TeamBelief.Opponent> believed = opponents.Opponents;
        for (int i = 0; i < believed.Count; i++)
        {
            TeamBelief.Opponent opp = believed[i];
            if (opp.Role == TacticalRole.Goalkeeper || opp.PlayerId == carrierId) continue;
            if (opp.AgeTicks > CredibleRunnerAgeTicks) continue;

            float beyond = Vector2.Dot(opp.PositionXZ - presserXZ, goalSide);
            if (beyond <= 0f) continue;

            // Only treat an opponent near/beyond the line as a bypass threat when the carrier himself
            // already bypassed the presser, or the opponent is actively running toward our goal under low pressure.
            float oppProj = opp.PositionXZ.X * attackDirX;
            bool runningGoalward = opp.VelocityXZ.X * -attackDirX >= 1.0f;
            if (!carrierBypassed && (!runningGoalward || pressure01 >= 0.65f || oppProj > anchorMean + 8f))
                continue;

            float centrality = 1f - 0.35f * Clamp01(MathF.Abs(opp.PositionXZ.Y) / pitch.HalfWidth);
            risk = MathF.Max(risk, Clamp01(beyond / 25f) * centrality);
        }

        return risk >= DropBypassRisk ? -BypassDropMeters : 0f;
    }

    /// <summary>
    /// The deepest believed opponent who is a through-ball threat: between this team's line and the ball,
    /// running at this goal, and credibly seen. Also reports how strong that threat is (speed and the
    /// confidence of the sighting).
    ///
    /// A man ahead of the ball cannot be played in behind — a pass to him travels away from this goal — and
    /// a man already clearly behind the line is offside and cannot be played either. Both are excluded, so
    /// the cap only ever reacts to the striker on the last shoulder, which is the player the line is for.
    /// </summary>
    private static bool TryDeepestRunner(
        TeamBelief opponents,
        float attackDirX,
        float ballProj,
        float lineReferenceProj,
        out int runnerId,
        out float runnerProj,
        out float threat01)
    {
        runnerId = 0;
        runnerProj = 0f;
        threat01 = 0f;

        bool found = false;
        float deepest = float.MaxValue;
        float strongest = 0f;
        float behindFloor = lineReferenceProj - RunnerBehindToleranceMeters;
        float aheadCeiling = ballProj + RunnerAheadOfBallToleranceMeters;

        IReadOnlyList<TeamBelief.Opponent> believed = opponents.Opponents;
        for (int i = 0; i < believed.Count; i++)
        {
            TeamBelief.Opponent opponent = believed[i];
            if (opponent.Role == TacticalRole.Goalkeeper) continue;
            if (opponent.AgeTicks > CredibleRunnerAgeTicks) continue;

            // The opponent attacks the other way, so his progress toward this goal is his velocity along
            // this team's attacking direction, negated.
            float runSpeed = opponent.VelocityXZ.X * -attackDirX;
            if (runSpeed < MinRunSpeedMeters) continue;

            float proj = opponent.PositionXZ.X * attackDirX;
            if (proj > aheadCeiling) continue;
            if (proj < behindFloor) continue;

            float credibility = Clamp01(runSpeed / RunSpeedSaturationMeters) *
                                Clamp01(opponent.Confidence01);
            if (credibility < MinRunCredibility) continue;

            found = true;
            if (credibility > strongest) strongest = credibility;
            if (proj < deepest)
            {
                deepest = proj;
                runnerId = opponent.PlayerId;
                runnerProj = proj;
            }
        }

        threat01 = strongest;
        return found;
    }

    /// <summary>
    /// How far in front of where he stands the keeper can arrive within <see cref="SweepBudgetSeconds"/>,
    /// straight up the pitch, through the one reach model. Zero when there is no keeper in the picture.
    /// </summary>
    private static float KeeperReach(FootballerState? keeper, float attackDirX)
    {
        if (keeper is not { IsActiveOnPitch: true }) return 0f;

        ReachKinematics kinematics = ReachKinematics.From(keeper);
        float keeperProj = keeper.Position.X * attackDirX;
        float best = 0f;

        for (int probe = 1; probe <= KeeperProbeCount; probe++)
        {
            float distance = probe * KeeperProbeStepMeters;
            Vector2 target = new(attackDirX * (keeperProj + distance), 0f);
            ReachEstimate estimate = TimeToReachModel.ToPoint(
                kinematics, target, horizonSeconds: SweepBudgetSeconds);
            if (!estimate.Reachable) break;
            best = distance;
        }

        return best;
    }

    private static bool TryBelieved(TeamBelief belief, int playerId, out TeamBelief.Opponent opponent)
    {
        IReadOnlyList<TeamBelief.Opponent> believed = belief.Opponents;
        for (int i = 0; i < believed.Count; i++)
        {
            if (believed[i].PlayerId != playerId) continue;
            opponent = believed[i];
            return true;
        }

        opponent = default;
        return false;
    }

    private static float Clamp01(float value) =>
        !float.IsFinite(value) ? 0f : value < 0f ? 0f : value > 1f ? 1f : value;
}
