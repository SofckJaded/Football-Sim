using System;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;

namespace FootballSim.Presentation;

/// <summary>
/// Upper-body stage: the head (scan, ball gaze, vestibulo-ocular stabilisation) and the stoppage
/// micro-reactions (goal celebration / slump, whistle settle). Split from the locomotion stage because
/// the head must stabilise *against* the body the other stages chose.
/// </summary>
public sealed partial class PlayerDynamicsSolver
{
    /// <summary>Eye height above the player root, used for the ball-bearing gaze.</summary>
    private const float EyeHeight = 1.55f;

    /// <summary>Comfortable neck yaw limit for ball tracking; scans may exceed it because they are deliberate.</summary>
    private static readonly float MaxTrackedYaw = SpringMath.DegToRad(42f);

    /// <summary>Neck look-up limit; a high ball inside 25 m tilts the head up to this.</summary>
    private static readonly float MaxTrackedPitch = SpringMath.DegToRad(30f);

    private const float GoalReactionSeconds = 1.4f;

    private MatchPhase _previousPhase = MatchPhase.PreKickoff;
    private float _stoppageReactionTimer;
    private float _goalAftermathElapsed;

    /// <summary>
    /// Clears the phase-edge tracker and any running stoppage reaction. Called from the core's single
    /// teleport/reset path: a celebration or whistle settle from the previous phase must not continue across a
    /// kickoff/restart snap, and re-syncing the phase prevents a spurious "goal just scored" edge afterwards.
    /// </summary>
    private void ResetUpperBodyState(in PlayerDynamicsInput input)
    {
        _previousPhase = input.Phase;
        _stoppageReactionTimer = 0f;
        _goalAftermathElapsed = 0f;
    }

    /// <summary>
    /// A7.1: while the player's attention is on a scan, the head is driven by the sim's own head yaw so the
    /// shoulder-check the AI decided is the shoulder-check the viewer sees. Otherwise the head tracks the
    /// ball within a comfortable neck range, and the last part of the body's pitch/roll is cancelled so the
    /// head stays level while the torso works.
    /// </summary>
    private void AccumulateUpperBody(in PlayerDynamicsInput input, ref ChannelTargets targets)
    {
        ScanStatus scan = input.Scan;
        bool scanning = scan.Attention != ScanAttentionKind.None || MathF.Abs(scan.HeadYawDegrees) > 1f;

        if (scanning)
        {
            // Positive ScanStatus.HeadYawDegrees points toward the player's right (+Z); a positive rig
            // rotation about +Y turns left, hence the sign flip (verified in the plan, section 2).
            targets.HeadYaw = -SpringMath.DegToRad(scan.HeadYawDegrees);
        }
        else
        {
            TrackBall(in input, ref targets);
        }

        // When hips align forward along an off-ball run while the sim's tactical facing (typically toward
        // the ball) is off to the side, open the shoulders modestly toward it so the player watches the play
        // over their shoulder instead of running stiffly blind.
        if (_alignToVelocity)
        {
            ToLocalAxes(_simFacing, out float simForward, out float simRight);
            float openAngle = MathF.Atan2(simRight, simForward);
            float sprintTaper = 1f - 0.35f * SpringMath.Clamp01((_speedXZ - 4.0f) / 4.0f);
            float maxShoulderOpen = SpringMath.DegToRad(22f) * sprintTaper;
            targets.TorsoYaw += SpringMath.Clamp(-openAngle * 0.45f, -maxShoulderOpen, maxShoulderOpen);
        }

        // Vestibulo-ocular stabilisation: cancel ~45% of the body's pitch/roll on the neck so the head
        // stays readable (and the gaze cue stays level) while the torso leans and banks.
        targets.HeadPitch -= 0.45f * targets.LeanPitch;
        targets.HeadRoll -= 0.45f * targets.LeanRoll;

        AccumulateStoppageReaction(in input, ref targets);
    }

    /// <summary>Subtle ball tracking used when the player is not deliberately scanning.</summary>
    private void TrackBall(in PlayerDynamicsInput input, ref ChannelTargets targets)
    {
        Vector3 eye = input.VisualPosition + new Vector3(0f, EyeHeight, 0f);
        Vector3 toBall = input.BallPosition - eye;
        Vector2 ballXZ = new(toBall.X, toBall.Z);
        float horizontalDistance = ballXZ.Length();
        if (horizontalDistance < 0.2f) return;

        ToLocalAxes(ballXZ, out float forward, out float right);
        // Behind the player there is nothing to look at without a scan; during an off-ball run aligned to
        // velocity, allow a wider over-the-shoulder glance toward the ball.
        float minForward = _alignToVelocity ? -0.45f * horizontalDistance : 0.1f;
        if (forward < minForward) return;

        float bearing = MathF.Atan2(right, forward);
        float maxYaw = _alignToVelocity ? SpringMath.DegToRad(58f) : MaxTrackedYaw;
        targets.HeadYaw = SpringMath.Clamp(-bearing, -maxYaw, maxYaw);

        if (horizontalDistance <= 25f)
        {
            float elevation = MathF.Atan2(toBall.Y, horizontalDistance);
            // ADD, never overwrite: the actions/keeper stages may already have asked for a head pitch in this
            // frame (airborne look-up, header nod, keeper stance), and the gaze is meant to compose with them.
            targets.HeadPitch += SpringMath.Clamp(elevation * 0.75f, -SpringMath.DegToRad(18f), MaxTrackedPitch);
        }
    }

    /// <summary>
    /// Match-phase micro-reactions. A goal is the only moment the presentation may read the scoreboard:
    /// a short bounce for the scoring team (stronger on the scorer) and a shoulder slump for the conceding
    /// keeper, then the pose settles back on its own springs.
    /// </summary>
    private void AccumulateStoppageReaction(in PlayerDynamicsInput input, ref ChannelTargets targets)
    {
        bool goalJustScored = input.Phase == MatchPhase.GoalScored && _previousPhase != MatchPhase.GoalScored;
        bool stoppageJustStarted = input.Phase != _previousPhase &&
                                   input.Phase is MatchPhase.FreeKick or MatchPhase.PenaltyKick or MatchPhase.HalfTime
                                       or MatchPhase.FullTime;
        _previousPhase = input.Phase;

        if (goalJustScored)
        {
            _stoppageReactionTimer = GoalReactionSeconds;
            _goalAftermathElapsed = 0f;
            bool celebrating = input.ScoringTeam.HasValue && input.ScoringTeam.Value == input.Player.Team;
            if (celebrating)
            {
                bool isScorer = input.ScorerPlayerId == PlayerId;
                SnapBodyOffsetY(isScorer ? 0.06f : 0.045f);
                SnapSquash(isScorer ? 0.05f : 0.035f);
                SnapTorsoPitch(SpringMath.DegToRad(isScorer ? 18f : 12f));
                SnapHandReach(new Vector3(0.02f, isScorer ? 0.10f : 0.06f, isScorer ? 0.08f : 0.05f));
            }
        }
        else if (stoppageJustStarted && _stoppageReactionTimer <= 0f)
        {
            // Whistle: a brief upright settle, nothing theatrical.
            _stoppageReactionTimer = 0.5f;
            SnapTorsoPitch(SpringMath.DegToRad(-8f));
        }

        // Extended goal celebration & conceding slump throughout GoalScored Aftermath (SP6).
        bool inGoalAftermath = input.Phase == MatchPhase.GoalScored
            && input.StoppageSubPhase == StoppageSubPhase.Aftermath;
        if (inGoalAftermath)
        {
            _goalAftermathElapsed += _dt;
            bool scored = input.ScoringTeam.HasValue && input.ScoringTeam.Value == input.Player.Team;
            if (scored)
            {
                bool isScorer = input.ScorerPlayerId == PlayerId;
                float pulse = 0.72f + 0.28f * MathF.Abs(MathF.Sin(_goalAftermathElapsed * MathF.PI * 2.4f));
                targets.TorsoPitch += SpringMath.DegToRad(isScorer ? 11f : 7f) * pulse;
                targets.HeadPitch += SpringMath.DegToRad(isScorer ? 15f : 10f);
                targets.HandReach += new Vector3(0.06f, isScorer ? 0.34f : 0.24f, isScorer ? 0.18f : 0.12f);
                if (isScorer)
                    targets.BodyOffsetY += 0.055f * MathF.Abs(MathF.Sin(_goalAftermathElapsed * MathF.PI * 3.2f));
            }
            else
            {
                // Conceding players slump shoulders and drop head; keeper slump is slightly deeper.
                float slumpScale = IsGoalkeeper ? 1.0f : 0.65f;
                targets.TorsoPitch -= SpringMath.DegToRad(12f) * slumpScale;
                targets.HeadPitch -= SpringMath.DegToRad(18f) * slumpScale;
                targets.BodyOffsetY -= 0.045f * slumpScale;
            }

            if (_stoppageReactionTimer > 0f)
                _stoppageReactionTimer = MathF.Max(0f, _stoppageReactionTimer - _dt);
            return;
        }

        _goalAftermathElapsed = 0f;
        if (_stoppageReactionTimer <= 0f) return;
        _stoppageReactionTimer = MathF.Max(0f, _stoppageReactionTimer - _dt);
        float progress = 1f - _stoppageReactionTimer / GoalReactionSeconds;

        if (input.Phase != MatchPhase.GoalScored) return;
        bool scoredFallback = input.ScoringTeam.HasValue && input.ScoringTeam.Value == input.Player.Team;
        if (scoredFallback)
        {
            // Chest open, arms up, and a small bounce while the celebration runs.
            float fade = 1f - SpringMath.Clamp01(progress);
            targets.TorsoPitch += SpringMath.DegToRad(9f) * fade;
            targets.HeadPitch += SpringMath.DegToRad(14f) * fade;
            targets.HandReach += new Vector3(0.05f, 0.26f, 0.12f) * fade;
            if (input.ScorerPlayerId == PlayerId)
                targets.BodyOffsetY += 0.06f * MathF.Abs(MathF.Sin(progress * MathF.PI * 3f)) * fade;
        }
        else if (IsGoalkeeper)
        {
            // The conceding keeper drops his head and shoulders.
            float fade = 1f - SpringMath.Clamp01(progress);
            targets.TorsoPitch -= SpringMath.DegToRad(12f) * fade;
            targets.HeadPitch -= SpringMath.DegToRad(18f) * fade;
            targets.BodyOffsetY -= 0.05f * fade;
        }
    }
}
