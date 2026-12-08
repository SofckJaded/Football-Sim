using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Input;
using FootballSim.Locomotion;
using FootballSim.Physics;

namespace FootballSim.Scenarios;

/// <summary>
/// Read-only diagnostic surface implemented by scenario drill wrappers that delegate decision generation
/// to a real <see cref="TacticalUtilityAiController"/>. Allows <see cref="OneTwoDebugRecorder"/> and
/// Godot's debug overlay to inspect the real candidate table, rejections, and chosen pass without
/// modifying production AI.
/// </summary>
public interface IDiagnosticAiController
{
    TacticalUtilityAiController InnerAi { get; }
    UtilityCandidate EffectiveSelected { get; }
}

/// <summary>
/// Bottom blue player in the 2v1 one-two / into-space debug drill:
/// <list type="number">
/// <item>Immediately plays a calibrated ground pass to the static wall teammate at scenario start
/// (optionally publishing a real <see cref="CombinationKind.OneTwo"/> contract).</item>
/// <item>Runs straight forward (+X) after releasing the ball so the wall passer has a clean forward-running
/// target to calculate a <c>ToSpace</c> / <c>ToRun</c> return pass for.</item>
/// <item>Once the wall passer kicks the return ball (<c>InFlightPass</c> aimed at this player), delegates
/// to the real <see cref="TacticalUtilityAiController"/> to chase and receive the pass naturally.</item>
/// </list>
/// </summary>
public sealed class OneTwoInitiatorDrillController : IFootballerController, IDiagnosticAiController
{
    private readonly int _partnerId;
    private readonly Vector2 _runDirectionXZ;
    private readonly bool _sprintRun;
    private readonly bool _publishOneTwoContract;
    private readonly Vector2 _oneTwoReturnXZ;
    private readonly PassPlanner _planner;
    private readonly MatchCommunicationContext _communication;
    private readonly TacticalUtilityAiController _innerAi;

    private bool _initialPassReleased;
    private bool _contractPublished;
    private UtilityCandidate _effectiveSelected;

    public OneTwoInitiatorDrillController(
        int partnerId,
        PitchDimensions pitch,
        MatchCommunicationContext communication,
        AiRuntimeConfig ai,
        Vector2 runDirectionXZ,
        bool sprintRun = true,
        bool publishOneTwoContract = false,
        Vector2 oneTwoReturnXZ = default)
    {
        _partnerId = partnerId;
        _runDirectionXZ = runDirectionXZ.LengthSquared() > 1e-4f
            ? Vector2.Normalize(runDirectionXZ)
            : new Vector2(1f, 0f);
        _sprintRun = sprintRun;
        _publishOneTwoContract = publishOneTwoContract;
        _oneTwoReturnXZ = oneTwoReturnXZ;
        _planner = new PassPlanner(pitch);
        _communication = communication;
        _innerAi = new TacticalUtilityAiController(pitch, communication, ai);
        _effectiveSelected = new UtilityCandidate("DrillInitPass", 1f, FootballerCommand.Idle) { Key = CandidateKey.None };
    }

    public ControllerSourceType SourceType => ControllerSourceType.Scripted;
    public TacticalUtilityAiController InnerAi => _innerAi;
    public UtilityCandidate EffectiveSelected => _effectiveSelected;

    public FootballerCommand Decide(in FootballerObservation obs, float dt)
    {
        // Once the initial pass has been released and the return pass is travelling to us (or we already
        // collected the return pass), hand over to the real AI so reception/trapping is 100% authentic.
        if (_initialPassReleased &&
            ((obs.BallControlState == BallControlState.InFlightPass && obs.IntendedReceiverId == obs.SelfId) ||
             (obs.BallControlState == BallControlState.Controlled && obs.BallControllingPlayerId == obs.SelfId)))
        {
            FootballerCommand realCmd = _innerAi.Decide(in obs, dt);
            _effectiveSelected = _innerAi.LastSelected;
            return realCmd;
        }

        // Detect when the initial pass has left our feet.
        if (!_initialPassReleased &&
            (obs.BallControllingPlayerId != obs.SelfId || obs.BallControlState == BallControlState.InFlightPass))
        {
            _initialPassReleased = true;
        }

        // Phase 1: immediately play the wall pass to the static partner.
        if (!_initialPassReleased)
        {
            Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
            Vector2 targetXZ = FindPartnerPosition(obs, out bool found)
                ? found ? _cachedPartnerPos : ballXZ + new Vector2(0f, -5.4f)
                : ballXZ + new Vector2(0f, -5.4f);

            PassPlan plan = _planner.PlanGroundPass(
                ballXZ,
                _partnerId,
                targetXZ,
                Vector2.Zero,
                CandidateGenerator.MaxReceivableSpeed,
                extraLeadMeters: 0f,
                extraLeadDirection: default,
                maxLeadMeters: 0.5f,
                minPower01: 0.28f);

            Vector2 toTarget = targetXZ - ballXZ;
            Vector2 aim2 = toTarget.LengthSquared() > 1e-4f
                ? Vector2.Normalize(toTarget)
                : new Vector2(0f, -1f);
            float power = plan.Feasible ? Math.Clamp(plan.Power01, 0.28f, 0.48f) : 0.34f;

            if (_publishOneTwoContract && !_contractPublished)
            {
                _contractPublished = true;
                int arrivalTick = obs.Tick + 105; // ~1.75 s meeting window
                _communication.Combinations.Publish(
                    CombinationKind.OneTwo,
                    obs.SelfTeam,
                    obs.SelfId,
                    _partnerId,
                    thirdPlayerId: 0,
                    _oneTwoReturnXZ,
                    CandidateGenerator.OneTwoReturnRadiusMeters,
                    arrivalTick,
                    confidence01: 0.88f,
                    tick: obs.Tick);
            }

            FootballerCommand passCmd = FootballerCommand.Idle with
            {
                DesiredMoveDirectionXZ = _runDirectionXZ,
                DesiredFacingDirectionXZ = aim2,
                Sprint = _sprintRun,
                KickType = KickIntentType.GroundPass,
                KickAimDirectionXZ = new Vector3(aim2.X, 0f, aim2.Y),
                KickPower01 = power,
                IntendedReceiverId = _partnerId
            };

            _effectiveSelected = new UtilityCandidate("Pass(GroundPass)ToPartner", 1f, passCmd)
            {
                Key = new CandidateKey(CandidateKind.Pass, _partnerId, "ToFeet"),
                TargetXZ = new Vector3(targetXZ.X, 0f, targetXZ.Y)
            };
            return passCmd;
        }

        // Phase 2: run straight forward into space while waiting for the return pass.
        FootballerCommand runCmd = FootballerCommand.Idle with
        {
            DesiredMoveDirectionXZ = _runDirectionXZ,
            DesiredFacingDirectionXZ = _runDirectionXZ,
            Sprint = _sprintRun
        };
        _effectiveSelected = new UtilityCandidate("DrillForwardRun", 1f, runCmd)
        {
            Key = CandidateKey.None,
            TargetXZ = new Vector3(
                obs.SelfPosition.X + _runDirectionXZ.X * 10f,
                0f,
                obs.SelfPosition.Z + _runDirectionXZ.Y * 10f)
        };
        return runCmd;
    }

    private Vector2 _cachedPartnerPos;

    private bool FindPartnerPosition(in FootballerObservation obs, out bool found)
    {
        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            if (visible[i].PlayerId == _partnerId)
            {
                _cachedPartnerPos = new Vector2(visible[i].EstimatedPosition.X, visible[i].EstimatedPosition.Z);
                found = true;
                return true;
            }
        }
        found = false;
        return false;
    }

    public string GetDebugSummary() =>
        _initialPassReleased ? "DrillInitiator (forward run / receive)" : "DrillInitiator (initial pass)";
}

/// <summary>
/// Top blue player in the 2v1 one-two / into-space debug drill:
/// <list type="number">
/// <item>Stays completely static on his starting mark while waiting for and trapping the initial pass
/// (never drifts backward to <c>DefensiveCover</c>).</item>
/// <item>Once he has the ball, runs the real <see cref="TacticalUtilityAiController"/> to evaluate all
/// passing candidates and executes the real AI's best <b>into-space pass</b> (<c>ToSpace</c>, <c>ToRun</c>,
/// <c>LobToSpace</c>, or <c>ThroughPass</c>) instead of dribbling forward.</item>
/// <item>After releasing the return pass, stays static so the flight and reception can be inspected cleanly.</item>
/// </list>
/// </summary>
public sealed class OneTwoWallPasserDrillController : IFootballerController, IDiagnosticAiController
{
    private const int FallbackToAnyPassAfterHoldTicks = 45; // 0.75 s waiting for a space/run pass before falling back

    private readonly int _runnerId;
    private readonly TacticalUtilityAiController _innerAi;

    private bool _returnPassReleased;
    private int _holdOnBallTicks;
    private UtilityCandidate _effectiveSelected;

    public OneTwoWallPasserDrillController(
        int runnerId,
        PitchDimensions pitch,
        MatchCommunicationContext communication,
        AiRuntimeConfig ai)
    {
        _runnerId = runnerId;
        _innerAi = new TacticalUtilityAiController(pitch, communication, ai);
        _effectiveSelected = new UtilityCandidate("StaticWait", 0f, FootballerCommand.Idle) { Key = CandidateKey.None };
    }

    public ControllerSourceType SourceType => ControllerSourceType.AI;
    public TacticalUtilityAiController InnerAi => _innerAi;
    public UtilityCandidate EffectiveSelected => _effectiveSelected;

    public FootballerCommand Decide(in FootballerObservation obs, float dt)
    {
        Vector2 selfXZ = new(obs.SelfPosition.X, obs.SelfPosition.Z);
        Vector2 ballXZ = new(obs.PerceivedBallPosition.X, obs.PerceivedBallPosition.Z);
        Vector2 toBall = ballXZ - selfXZ;
        Vector2 faceBall = toBall.LengthSquared() > 1e-4f
            ? Vector2.Normalize(toBall)
            : new Vector2(0f, 1f);

        bool controlsBall = obs.BallControlState == BallControlState.Controlled &&
                            obs.BallControllingPlayerId == obs.SelfId;
        bool incomingToMe = obs.BallControlState == BallControlState.InFlightPass &&
                            obs.IntendedReceiverId == obs.SelfId;

        if (_returnPassReleased && !controlsBall)
        {
            return StaticHold(faceBall, "StaticAfterReturn");
        }

        // Wait completely static on our mark while Pass 1 travels to us; face the incoming ball to kill/trap cleanly.
        if (!controlsBall)
        {
            _holdOnBallTicks = 0;
            FootballerCommand holdCmd = FootballerCommand.Idle with
            {
                DesiredFacingDirectionXZ = faceBall,
                ReceptionIntent = incomingToMe
                    ? new ReceptionIntent(ReceptionTouchKind.Kill) { MeetingPointXZ = selfXZ }
                    : ReceptionIntent.None
            };
            _effectiveSelected = new UtilityCandidate(incomingToMe ? "StaticTrap" : "StaticWait", 0f, holdCmd)
            {
                Key = CandidateKey.None
            };
            return holdCmd;
        }

        // We control the ball! Run the REAL AI candidate generator & evaluator.
        _holdOnBallTicks++;
        _innerAi.Decide(in obs, dt);

        // Pick the best into-space pass candidate generated by the real AI (ignoring DriveWithBall/Carry).
        if (TryFindBestPassCandidate(_innerAi.LastCandidates, spaceOnly: true, out UtilityCandidate spacePass))
        {
            _effectiveSelected = spacePass;
            if (spacePass.Command.KickType != KickIntentType.None)
                _returnPassReleased = true;
            return spacePass.Command with { DesiredMoveDirectionXZ = Vector2.Zero };
        }

        // If the real AI hasn't generated a space/run pass yet after waiting, fall back to its best pass of any kind.
        if (_holdOnBallTicks >= FallbackToAnyPassAfterHoldTicks &&
            TryFindBestPassCandidate(_innerAi.LastCandidates, spaceOnly: false, out UtilityCandidate anyPass))
        {
            _effectiveSelected = anyPass;
            if (anyPass.Command.KickType != KickIntentType.None)
                _returnPassReleased = true;
            return anyPass.Command with { DesiredMoveDirectionXZ = Vector2.Zero };
        }

        // Hold completely static facing the runner while waiting for a space pass candidate to become valid.
        Vector2 faceRunner = FindRunnerDirection(obs, selfXZ, faceBall);
        return StaticHold(faceRunner, "WaitSpacePass");
    }

    private FootballerCommand StaticHold(Vector2 facing, string label)
    {
        FootballerCommand cmd = FootballerCommand.Idle with
        {
            DesiredFacingDirectionXZ = facing
        };
        _effectiveSelected = new UtilityCandidate(label, 0f, cmd) { Key = CandidateKey.None };
        return cmd;
    }

    private bool TryFindBestPassCandidate(
        IReadOnlyList<UtilityCandidate> candidates,
        bool spaceOnly,
        out UtilityCandidate best)
    {
        best = default;
        bool found = false;

        for (int i = 0; i < candidates.Count; i++)
        {
            UtilityCandidate c = candidates[i];
            if (c.Key.Kind != CandidateKind.Pass) continue;
            if (c.Key.TargetPlayerId != _runnerId) continue;
            if (c.Command.KickType == KickIntentType.None) continue;

            if (spaceOnly && !IsSpaceOrRunPass(c)) continue;

            if (!found || c.UtilityScore > best.UtilityScore)
            {
                best = c;
                found = true;
            }
        }

        return found;
    }

    private static bool IsSpaceOrRunPass(in UtilityCandidate candidate)
    {
        string tag = candidate.Key.TargetTag;
        if (tag is CandidateGenerator.SpacePassTag or CandidateGenerator.RunPassTag or CandidateGenerator.LobbedSpacePassTag)
            return true;

        return candidate.Command.KickType is KickIntentType.ThroughPass or KickIntentType.LobbedThroughPass;
    }

    private Vector2 FindRunnerDirection(in FootballerObservation obs, Vector2 selfXZ, Vector2 fallback)
    {
        IReadOnlyList<PerceivedEntity> visible = obs.VisiblePlayers;
        for (int i = 0; i < visible.Count; i++)
        {
            if (visible[i].PlayerId != _runnerId) continue;
            Vector2 delta = new Vector2(visible[i].EstimatedPosition.X, visible[i].EstimatedPosition.Z) - selfXZ;
            if (delta.LengthSquared() > 1e-4f) return Vector2.Normalize(delta);
        }
        return fallback;
    }

    public string GetDebugSummary() =>
        $"DrillWallPasser (hold={_holdOnBallTicks}t, sel={_effectiveSelected.ActionName}, ai={_innerAi.GetDebugSummary()})";
}
