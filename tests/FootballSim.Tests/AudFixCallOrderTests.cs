using System;
using System.Globalization;
using System.Numerics;
using System.Text;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Scenarios;
using Xunit;

namespace FootballSim.Tests;

/// <summary>
/// Regressions for AUD-13c of docs/Bug_Audit_2026-11-22.md: <c>MatchEngine.StepTick</c> used to publish a
/// player's team call inside the same per-player pass that built the observations. At the zero-delay
/// ablation (<c>TeamCallCommunicationDelayTicks = 0</c>) a shout was therefore audible inside its own tick
/// to every player registered after its caller, but only on the next tick to players registered before
/// him — a reception order that depended on player id/registration order rather than on the game.
///
/// The fix builds every observation for the tick first and publishes the tick's calls only afterwards, so a
/// call published on tick T is first heard on tick T+1 by every team-mate, whichever id direction it
/// travels. The shipped default (<c>TeamCallCommunicationDelayTicks = 18</c>) is guarded separately and
/// deliberately at full-match scale: moving the publication out of the loop must not change a match that
/// uses the shipped delay.
///
/// Every test states why the pre-fix code fails it, and why it passes after the fix.
/// </summary>
public sealed class AudFixCallOrderTests
{
    /// <summary>The carrier's id sits after the ids that shout "turn" at him, so the pre-fix loop built his
    /// observation after their publications and made the shout audible on its own publish tick.</summary>
    private const int TurnProbeCarrierId = 105;

    /// <summary>The away probe's carrier is registered before its shouters, i.e. the id direction the
    /// pre-fix loop already delivered a tick late; both directions must now behave alike.</summary>
    private const int TurnProbeAwayCarrierId = 201;

    /// <summary>
    /// AUD-13c: at delay 0 a call published on tick T must not be audible to any tick-T observation and
    /// must be heard on tick T+1. This is asserted through the shipped <see cref="TeamCallPlanner"/>, in both
    /// id directions, with the shouters registered before and after their target.
    ///
    /// Pre-fix failure (home direction): the loop built the shouters' observations and published their
    /// "turn" shouts before it built the carrier's observation, so player #105's tick-1 observation carried
    /// a Turn call. The away direction (caller registered after the target) already waited for tick 2; the
    /// point of running both is that after the fix they are equal.
    /// </summary>
    [Fact]
    public void ZeroDelayShoutsArriveOnTheNextTickInBothIdDirections()
    {
        AssertShoutArrivesOnTheNextTick(TurnShoutScenario(), TeamId.Home, TurnProbeCarrierId, 101);
        AssertShoutArrivesOnTheNextTick(AwayTurnShoutScenario(), TeamId.Away, TurnProbeAwayCarrierId, 202);
    }

    /// <summary>
    /// AUD-13c property over a short live passage: with the shipped call planner and delay 0, no call the
    /// board accepts on tick T may be present in any observation built on tick T.
    ///
    /// Pre-fix failure: at tick 1 the team-mates registered before the carrier shout "turn" at him and the
    /// old loop published those shouts before the carrier's observation was built, so his observation
    /// carried one on its publish tick. The assertion is over every player and every tick, so it also
    /// catches any other same-tick call leak.
    /// </summary>
    [Fact]
    public void ZeroDelayTeamCallIsNeverAudibleOnItsPublishTick()
    {
        var engine = new MatchSimulationEngine(TurnShoutScenario());
        TeamCallBoard board = engine.Communication.Calls;
        bool sawPublishedCall = false;

        for (int tick = 0; tick < 60; tick++)
        {
            engine.StepTick();

            for (int index = 0; index < engine.Players.Count; index++)
            {
                FootballerState player = engine.Players[index];
                if (!player.IsActiveOnPitch) continue;

                FootballerObservation? observation = engine.GetLastObservation(player.Id);

                // A suspended tick builds no new observation; nothing was decided (or published) on it.
                if (observation is null || observation.Tick != engine.CurrentTick) continue;

                if (!board.TryGetPlayerCall(player.Team, player.Id, engine.CurrentTick, out TeamCall addressed))
                    continue;
                if (addressed.PublishedTick != engine.CurrentTick) continue;

                sawPublishedCall = true;

                // A board accepts at most one live call of one shape (team, kind, caller, target), so an
                // observation that shows this kind from this caller can only be hearing this call.
                bool heardOnPublishTick = observation.Calls.HasPlayerCall &&
                                          observation.Calls.Kind == addressed.Kind &&
                                          observation.Calls.CallerId == addressed.CallerId;
                Assert.False(
                    heardOnPublishTick,
                    $"tick {engine.CurrentTick}: player #{player.Id} heard #{addressed.CallerId}'s " +
                    $"{addressed.Kind} in the observation built on the call's publish tick (AUD-13c)");
            }
        }

        Assert.True(
            sawPublishedCall,
            "fixture produced no team call within 60 ticks at delay 0; the assertion above would be vacuous");
    }

    /// <summary>
    /// AUD-13c guard for the shipped default: moving the team-call publication out of the observation pass
    /// must not change a match that uses the shipped 18-tick communication delay. At a delay of at least one
    /// tick a same-tick call was never usable, so the whole shipped match must be bit-for-bit unchanged.
    ///
    /// The fixture is deliberately the shipped eleven-a-side pre-match configuration rather than a small
    /// fragment: it runs long enough for a decision to end a live combination contract (the first
    /// <see cref="CombinationEndReason.AbandonedByReceiver"/> event in this fixture happens at tick 1213),
    /// which is the one cross-player board mutation whose same-tick visibility an "observations first,
    /// decisions second" restructuring would change. This test is the guard that caught exactly that
    /// regression while the fix was under review; the fingerprint covers positions, analytics, and the call
    /// and combination board counters, including contract-end reasons.
    ///
    /// Pre-fix failure: none — this is the "did not change" guard, deliberately capturing the state the fix
    /// must preserve. It fails if the shipped-delay path ever starts behaving differently.
    ///
    /// <para><b>ai55 re-capture:</b> the AIB-01..AIB-06 behaviour fixes (carrier pressure, pass lanes and
    /// leads, box support, central penetration, shot valuation, backward passes) legitimately move the shipped
    /// default match, so the fingerprint was re-captured at <c>ai55-rs1</c>. The AUD-13c property is still
    /// guarded by the zero-delay tests above; this test remains a drift guard for the shipped path, not a claim
    /// that AI changes never move a match.</para>
    /// </summary>
    [Fact]
    public void ShippedDefaultDelayKeepsTheFixedScenarioUnchanged()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = 20260818UL,
            PlayersPerTeam = 11
        });

        for (int tick = 0; tick < 1500; tick++)
            engine.StepTick();

        string fingerprint = Fingerprint(engine);
        Assert.Equal(ExpectedDefaultScenarioFingerprint, fingerprint);
    }

    private static void AssertShoutArrivesOnTheNextTick(
        MatchScenario scenario, TeamId shoutingTeam, int carrierId, int expectedCallerId)
    {
        var engine = new MatchSimulationEngine(scenario);
        TeamCallBoard board = engine.Communication.Calls;

        engine.StepTick();

        // The shipped planner accepted at least one Turn shout aimed at the carrier on tick 1 and, at delay
        // 0, the board says it is usable on tick 1 — but the observation built on tick 1 must not carry it.
        Assert.True(board.TryGetPlayerCall(shoutingTeam, carrierId, engine.CurrentTick, out TeamCall published));
        Assert.Equal(1, published.PublishedTick);
        Assert.Equal(TeamCallKind.Turn, published.Kind);
        Assert.Equal(carrierId, published.TargetPlayerId);
        Assert.False(Observation(engine, carrierId).Calls.HasPlayerCall);

        engine.StepTick();

        // Exactly one tick later it arrives, and the board's answer is the same lowest-slot shout in both
        // registration directions.
        TeamCallContext heard = Observation(engine, carrierId).Calls;
        Assert.True(heard.HasPlayerCall);
        Assert.Equal(TeamCallKind.Turn, heard.Kind);
        Assert.Equal(expectedCallerId, heard.CallerId);
    }

    /// <summary>
    /// A home carrier (id 105, registered after his shouters) with the ball and no opponent inside the
    /// 5.5 m "turn" free radius, so his earlier-registered team-mates shout "turn" at him on tick 1. Every
    /// player is AI-controlled: this fixture exercises the engine's own publication, not a probe.
    /// </summary>
    private static MatchScenario TurnShoutScenario()
    {
        var scenario = new MatchScenario
        {
            Name = "aud13c turn-shout probe (low-id caller)",
            Seed = 20261122UL,
            Ai = new AiRuntimeConfig { TeamCallCommunicationDelayTicks = 0 },
            BallPosition = Vector3.Zero,
            BallSetup = ScenarioBallSetup.Controlled,
            BallOwnerPlayerId = TurnProbeCarrierId
        };

        scenario.Add(MatchScenario.Player(
            101, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-8f, 0f, 0f), 8));
        scenario.Add(MatchScenario.Player(
            102, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-8f, 0f, 6f), 10));
        scenario.Add(MatchScenario.Player(
            103, TeamId.Home, TacticalRole.CenterBack, new Vector3(-14f, 0f, -6f), 4));
        scenario.Add(MatchScenario.Player(
            104, TeamId.Home, TacticalRole.Striker, new Vector3(-4f, 0f, 14f), 9));
        scenario.Add(MatchScenario.Player(
            TurnProbeCarrierId, TeamId.Home, TacticalRole.CentralMidfielder, Vector3.Zero, 6));
        scenario.Add(MatchScenario.Player(
            205, TeamId.Away, TacticalRole.CenterBack, new Vector3(30f, 0f, 0f), 4));
        scenario.Add(MatchScenario.Player(
            206, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(32f, 0f, -10f), 8));
        return scenario;
    }

    /// <summary>
    /// The mirror image: an away carrier registered before his shouters, so the shout travels from a higher
    /// registration index to a lower one. His team-mates are the ones inside the "turn" sight range; the
    /// home players stay far away so nobody presses the carrier.
    /// </summary>
    private static MatchScenario AwayTurnShoutScenario()
    {
        var scenario = new MatchScenario
        {
            Name = "aud13c turn-shout probe (high-id caller)",
            Seed = 20261123UL,
            Ai = new AiRuntimeConfig { TeamCallCommunicationDelayTicks = 0 },
            BallPosition = Vector3.Zero,
            BallSetup = ScenarioBallSetup.Controlled,
            BallOwnerPlayerId = TurnProbeAwayCarrierId
        };

        scenario.Add(MatchScenario.Player(
            TurnProbeAwayCarrierId, TeamId.Away, TacticalRole.CentralMidfielder, Vector3.Zero, 8));
        scenario.Add(MatchScenario.Player(
            202, TeamId.Away, TacticalRole.CentralMidfielder, new Vector3(8f, 0f, 0f), 10));
        scenario.Add(MatchScenario.Player(
            203, TeamId.Away, TacticalRole.CenterBack, new Vector3(14f, 0f, -6f), 4));
        scenario.Add(MatchScenario.Player(
            101, TeamId.Home, TacticalRole.CenterBack, new Vector3(-30f, 0f, 0f), 4));
        scenario.Add(MatchScenario.Player(
            102, TeamId.Home, TacticalRole.CentralMidfielder, new Vector3(-32f, 0f, 10f), 8));
        return scenario;
    }

    private static FootballerObservation Observation(MatchSimulationEngine engine, int playerId) =>
        engine.GetLastObservation(playerId)
        ?? throw new InvalidOperationException($"No observation was built for player #{playerId}.");

    /// <summary>
    /// Round-trips every state value that the publication move could affect: authoritative positions, the
    /// analytics the execution layer recorded, and the call/combination board counters (including how
    /// combination contracts ended). Floats use the round-trip format so an equality failure is a real
    /// behavioural difference, not a formatting artefact.
    /// </summary>
    private static string Fingerprint(MatchSimulationEngine engine)
    {
        var text = new StringBuilder();
        text.Append("tick=").Append(engine.CurrentTick);
        text.Append("|ball=").Append(Float(engine.Ball.Position.X)).Append(',')
            .Append(Float(engine.Ball.Position.Z));

        text.Append("|players=");
        for (int index = 0; index < engine.Players.Count; index++)
        {
            FootballerState player = engine.Players[index];
            text.Append(player.Id).Append(':')
                .Append(Float(player.Position.X)).Append(',')
                .Append(Float(player.Position.Z)).Append(';');
        }

        MatchAnalyticsSummary analytics = engine.Analytics;
        text.Append("|analytics=")
            .Append(analytics.HomePossessionTicks).Append(',')
            .Append(analytics.AwayPossessionTicks).Append(',')
            .Append(analytics.HomeControlledPossessionTicks).Append(',')
            .Append(analytics.AwayControlledPossessionTicks).Append(',')
            .Append(analytics.HomePassesAttempted).Append(',')
            .Append(analytics.AwayPassesAttempted).Append(',')
            .Append(analytics.HomePassesCompleted).Append(',')
            .Append(analytics.AwayPassesCompleted).Append(',')
            .Append(analytics.HomeShots).Append(',')
            .Append(analytics.AwayShots).Append(',')
            .Append(analytics.HomeGoals).Append(',')
            .Append(analytics.AwayGoals);

        TeamCallBoard calls = engine.Communication.Calls;
        text.Append("|calls=")
            .Append(calls.PublishedCount).Append(',')
            .Append(calls.SuppressedCount).Append(',')
            .Append(calls.ExpiredCount).Append(',')
            .Append(calls.EvictedCount);

        CombinationCoordinator combinations = engine.Communication.Combinations;
        text.Append("|combinations=")
            .Append(combinations.PublishedCount).Append(',')
            .Append(combinations.ContinuedCount).Append(',')
            .Append(combinations.SuppressedCount).Append(',')
            .Append(combinations.EvictedCount).Append(',')
            .Append(combinations.CountOfEnd(CombinationEndReason.AbandonedByReceiver)).Append(',')
            .Append(combinations.CountOfEnd(CombinationEndReason.Replaced)).Append(',')
            .Append(combinations.CountOfEnd(CombinationEndReason.PossessionEnded));

        return text.ToString();
    }

    private static string Float(float value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>
    /// Captured on the pre-fix engine (commit 4ed6aab, before the AUD-13c publication move) at <c>ai53</c>,
    /// re-captured at <c>ai55-rs1</c> after the AIB-01..AIB-06 behaviour fixes, at <c>ai56-rs1</c> after the
    /// 2026-11-23 passing/space audit fixes (AUD-P1..AUD-P7) and again at <c>ai57-rs1</c> after the AUD-P7
    /// review correction (the near-line power cap replaced by a priced boundary-exit risk). The shipped 18-tick
    /// delay means no same-tick call was ever usable, so the fix must reproduce the same path *for the same
    /// AI*; the fingerprint is a drift guard over positions, analytics and the call/combination counters.
    ///
    /// <para><b>AIB-07..AIB-12 re-capture (the whole 2026-11-23 ai57-review batch):</b> six behaviour groups
    /// move the shipped path in this match, so the constant is re-captured once at <c>ai58-rs1</c> rather than
    /// exempted. (1) Defensive duties no longer take the attacking space/lane reward or a stepped-out variant;
    /// they score goal-side position and lane screening, are clamped at the live line band's ceiling, and the
    /// vacated-gap depth is clamped to the same band. (2) The lane test sees a moving defender at his real
    /// intercept reach plus bounded doubt, with lookahead step-in points and a reduced reaction once he is
    /// already closing in, and the corridor metric prices his projected position. (3) A space promise is refused
    /// when the planner's calibrated roll leaves the promised region before the receiver arrives, and
    /// promised/timed receptions price defenders against <c>max(flight, receiverArrival)</c>. (4) Every
    /// advertised <c>ToRun</c> ball carries the crisp power floor. (5) The finish aims away from the perceived
    /// keeper instead of always at the -Z corner, an open carry gains the shot-value improvement of the ground
    /// ahead, the early-carry bonus is 0.10 over 0.35 s instead of 0.25 over 0.70 s, and the carrier's sprint
    /// follows the path ahead rather than the nearest body. The AUD-13c property this constant guards is still
    /// pinned by the zero-delay tests above; this remains a bit-for-bit tripwire for the shipped path. The
    /// fix report is <c>docs/Bug_Fixes_2026-11-23_AI57Review.md</c>.</para>
    ///
    /// <para><b>2026-11-24 pass-interception re-capture (<c>ai60-rs1</c>):</b> the proposal-layer lane and
    /// completion fixes of <c>docs/task-pass-interception-fixes.md</c> move the shipped path in this match —
    /// a defender sprinting back into the corridor from past the receiver is now sampled, the step-in test
    /// asks down-lane points, the passer's turn lead-in is charged to a close presser, and a clean lane no
    /// longer rescues a decisively lost arrival race — so the constant is re-captured once at
    /// <c>ai60-rs1</c>. The AUD-13c property is still pinned by the zero-delay tests above; this remains a
    /// bit-for-bit drift tripwire, not a claim that AI changes never move a match. The fix report is
    /// <c>docs/Bug_Fixes_2026-11-24_PassInterception.md</c>.</para>
    ///
    /// <para><b>2026-11-24 reach-model re-capture (<c>ai62-rs1</c>):</b> the
    /// <see cref="AI.TimeToReachModel"/> fix of <c>docs/task-reach-and-carrier-perception-fixes.md</c> — a
    /// body with sideways momentum is now reachable and steers onto the target instead of being declared
    /// unreachable — moves every lane, arrival race, space race and ball-responder election in this match, so
    /// the constant is re-captured once at <c>ai62-rs1</c>. This re-capture is a documented drift step, not a
    /// new equivalence claim: the 1500-tick window contains 886/598 possession ticks, 464/189 controlled
    /// possession ticks and 9/7 attempted, 7/5 completed passes on this tree. The AUD-13c property is still
    /// pinned by the zero-delay tests above. The fix report is
    /// <c>docs/Bug_Fixes_2026-11-24_ReachAndPerception.md</c>.</para>
    ///
    /// <para><b>2026-11-24 playtest &amp; ai62-review re-capture (<c>ai63-rs1</c>):</b> the Law 11
    /// through-ball target fix (<c>ToSpace</c> and 1-2 return regions), receiver sprint promotion +
    /// distance-scaled short-pass roll-out bound, past-target up-lane <c>IsLaneBlocked</c> lookahead,
    /// boxed-in midfield escape clearance, and <see cref="AI.TimeToReachModel"/> lead-intercept / steering
    /// fixes move this match (1062/408 possession ticks, 678/157 controlled ticks, 7/4 attempted, 6/2
    /// completed passes, 1/0 shots/goals), so the constant is re-captured at <c>ai63-rs1</c>. The AUD-13c
    /// property is still pinned by the zero-delay tests above.</para>
    ///
    /// <para><b>2026-11-25 passing &amp; reception re-capture (<c>ai64-rs1</c>):</b> up-lane sprinter
    /// crossing sample and <c>EvaluateLaneClearance</c> past-target sprinter scoring, velocity-matched
    /// arrival braking in <c>AddReceptionCandidates</c>, Reception Assist throttle preservation, unstoppable
    /// fly-by rejection in <see cref="AI.BallTrajectoryEstimate.TryMeet"/>, and
    /// <see cref="AI.ReceptionPlanner"/> pre-kick dribble guard, pressure-gated escape bonus, and delayed
    /// <c>ShieldBall</c> slowdown move this match (784/684 possession ticks, 315/356 controlled ticks,
    /// 5/7 attempted, 4/6 completed passes, 0/0 shots/goals), so the constant is re-captured at
    /// <c>ai64-rs1</c>. The AUD-13c property is still pinned by the zero-delay tests above.</para>
    ///
    /// <para><b>2026-11-25 playtest &amp; clearance re-capture (<c>ai65-rs1</c>):</b> tightened touchline
    /// escape clearance, 1v1 central breakaway switch suppression, covered/degraded-corridor lofted pass
    /// evaluation, dynamic <c>ToSpace</c> race horizon, live-reach pacing on one-two/advertised run
    /// returns, and the 9.0 m/s cap on <see cref="AI.ReceptionPlanner"/>'s pre-kick dribble guard move this
    /// match (1068/402 possession ticks, 796/153 controlled ticks, 2/4 attempted, 2/3 completed passes,
    /// 3/0 shots/goals), so the constant is re-captured at <c>ai65-rs1</c>. The AUD-13c property is still
    /// pinned by the zero-delay tests above.</para>
    ///
    /// <para><b>2026-11-25 clearance &amp; passing re-capture (<c>ai66-rs1</c>):</b>
    /// <c>ClearanceBoxedInMaxProjX</c> zone gate and 0.45 lofted channel launch for <c>boxedInEscape</c>,
    /// in-segment up-lane crossing/lookahead and close-cone sighting uncertainty in <c>IsLaneBlocked</c>,
    /// forward-ray convergence fallback in <c>ComputeBallInterceptTarget</c>, crossing-angle
    /// <c>ToSpace</c> catch radius, and removal of the ground-blocker preference double penalty in
    /// <c>AddLoftedPass</c> move this match (1068/402 possession ticks, 796/229 controlled ticks, 2/4
    /// attempted, 2/4 completed passes, 3/0 shots/goals), so the constant is re-captured at <c>ai66-rs1</c>.
    /// The AUD-13c property is still pinned by the zero-delay tests above.</para>
    ///
    /// <para><b>2026-11-25 tackle arbitration, parry &amp; one-two re-capture (<c>ai67-rs1</c>):</b>
    /// defending <c>onBall</c> ownership guard in <c>IndividualAI</c>, moving-carry shield stance scaling and
    /// <c>ShieldTacklePenaltyFactor</c> (0.20), inside-reach <c>tackleTriggerMultiplier</c>, angled
    /// <c>GK:ReflexParry</c> flank deflection, and <c>OneTwo</c> <c>ToRun</c> protection move this match
    /// (1249/251 possession ticks, 660/121 controlled ticks, 11/2 attempted, 10/2 completed passes, 0/0
    /// shots/goals, 7/2 published/continued combinations), so the constant is re-captured at <c>ai67-rs1</c>.
    /// The AUD-13c property is still pinned by the zero-delay tests above.</para>
    ///
    /// <para><b>2026-11-26 pass-weight, intercept &amp; pre-kick momentum re-capture (<c>ai68-rs1</c>):</b>
    /// moving-runner <c>ToSpace</c> pacing/reaction delay and <c>crispFlight</c> clamp, 16-step decelerating-ray
    /// intercept scan, live-reach paced <c>OneTwo</c> return weight, and pre-kick forward-run momentum
    /// preservation move this match (962/538 possession ticks, 656/251 controlled ticks, 5/4 attempted, 5/2
    /// completed passes, 0/0 shots/goals, 3/1 published/continued combinations), so the constant is
    /// re-captured at <c>ai68-rs1</c>. The AUD-13c property is still pinned by the zero-delay tests above.</para>
    ///
    /// <para><b>2026-11-28 Defense Overhaul Phase 1 re-capture (<c>ai69-rs1</c>):</b>
    /// inside-reach <c>PressStandoffMeters</c> (0.85 m) and <c>SupportStandoffMeters</c> (1.05 m), lateral
    /// <c>HasTeammateBehind</c> corridor (11 m), goal-side-aware <c>BallResponderElection</c> handoff,
    /// defensive sprint thresholds, and universal dribble speed factors (0.96 / 0.91) move this match
    /// (965/505 possession ticks, 496/217 controlled ticks, 9/3 attempted, 8/2 completed passes,
    /// 1/0 shots, 1/0 goals, 4/2 published/continued combinations), so the constant is re-captured at
    /// <c>ai69-rs1</c>. The AUD-13c property is still pinned by the zero-delay tests above.</para>
    /// <para><b>2026-11-28 Defense Overhaul Phase 2 re-capture (<c>ai70-rs1</c>):</b>
    /// symmetric defending <c>ownThirdCollapse</c>, ball-side lateral shifting and tighter defending
    /// <c>widthScale</c>, live <c>Anchor.Z</c> refresh with weak-side FB tuck, and scoping 8.5 m repulsion
    /// to team possession move this match (1154/346 possession ticks, 470/171 controlled ticks, 11/2 attempted,
    /// 9/2 completed passes, 0/0 shots/goals, 4/0 published/continued combinations), so the constant is
    /// re-captured at <c>ai70-rs1</c>. The AUD-13c property is still pinned by the zero-delay tests above.</para>
    /// <para><b>2026-11-28 Defense Overhaul Phase 3 re-capture (<c>ai71-rs1</c>):</b>
    /// shared decelerating-ray intercept solver, defending responder decelerating intercept, non-responder
    /// <c>PressAction.Intercept</c>, <c>PressAction.BlockShot</c> + <c>ReflexShotBlock</c> body deflection,
    /// and expanded <c>PressPolicy</c> support/screen roles move this match (593/907 possession ticks,
    /// 318/379 controlled ticks, 5/13 attempted, 5/11 completed passes, 0/0 shots/goals, 8/3
    /// published/continued combinations), so the constant is re-captured at <c>ai71-rs1</c>. The AUD-13c
    /// property is still pinned by the zero-delay tests above.</para>
    /// <para><b>2026-11-28 Defense Overhaul Phase 4 re-capture (<c>ai72-rs1</c>):</b>
    /// <c>RefineJobRegion</c> separation gradient unblocking AIB-09 scoping of <c>ClampDefensiveJobDepth</c>,
    /// dynamic own-third/box marking cap (up to 4), recruiting from held <c>DefensiveLine</c>/<c>Shape</c>,
    /// CM/Winger marking outside the back line, live kept <c>Marker</c>/<c>CoverDefender</c> anchor refresh,
    /// and box-tightened <c>MarkerStandoffMeters</c> move this match (982/518 possession ticks, 460/239
    /// controlled ticks, 8/5 attempted, 6/3 completed passes, 0/0 shots/goals, 7/0 published/continued
    /// combinations), so the constant is re-captured at <c>ai72-rs1</c>. The AUD-13c property is still pinned
    /// by the zero-delay tests above.</para>
    /// <para><b>2026-11-28 Defense Overhaul Phase 5 re-capture (<c>ai73-rs1</c>):</b>
    /// fixing <c>OutletExposure</c> target/sign (furthest outfielder toward own goal within +3 m of ball,
    /// excluding keeper and &lt; 2 m from ball; 1 = open, 0 = blocked), lowering <c>CounterPressThreshold</c>
    /// to 0.50 with opponent-half <c>BehindBall</c> floor 1, calibrating <c>RetreatThreshold</c> to 0.58,
    /// forced ball-side midfield/defender sprint on <c>Retreat</c>, <c>TryFindScreener</c> fallback to ball-side
    /// FB / non-box Marker, and presser transfer/grace in <c>TrapCoordinator</c> move this match (727/773
    /// possession ticks, 403/238 controlled ticks, 4/2 attempted, 4/2 completed passes, 0/0 shots/goals,
    /// 0/0 published/continued combinations), so the constant is re-captured at <c>ai73-rs1</c>. The AUD-13c
    /// property is still pinned by the zero-delay tests above.</para>
    /// <para><b>2026-11-28 Defense Overhaul Phase 6 re-capture (<c>ai74-rs1</c>):</b>
    /// radial closing-speed shot gate and stranded-keeper recovery sprint in <c>GoalkeeperController</c>,
    /// dive launch speed (8.6 m/s), centerline catch limit (19.5 m/s within 0.85 m) and faster
    /// <c>GK:ReflexParry</c> recovery (0.35 s) in <c>BallContactRules</c>, extended shot horizon (1.15 s) /
    /// claim height (0.65 m) / build range (36 m), and security-scaled support / 1v1 closing depth in
    /// <c>GoalkeeperSupportModel</c> move this match (787/697 possession ticks, 326/315 controlled ticks, 5/5
    /// attempted, 4/5 completed passes, 0/0 shots/goals, 1/1 published/continued combinations), so the constant
    /// is re-captured at <c>ai74-rs1</c>. The AUD-13c property is still pinned by the zero-delay tests above.</para>
    /// <para><b>2026-11-28 Defense Hotfix re-capture (<c>ai75-rs1</c>):</b>
    /// velocity-matched 1v1 containment (flank sprint / isolated pace, &gt; 22 m from goal) and flank
    /// <c>CoverDefender</c> override in <c>PressPolicy</c>/<c>CandidateGenerator</c>, finer decelerating
    /// ball-intercept sampling with defensive anti-run-away guard in <c>TimeToReachModel</c>, and back-line
    /// centre-back/full-back positional leash (10 m non-CB press check) in <c>BallResponderElection</c> move
    /// this match (1195/289 possession ticks, 500/102 controlled ticks, 11/2 attempted, 10/1 completed passes,
    /// 0/0 shots/goals, 4/0 published/continued combinations), so the constant is re-captured at
    /// <c>ai75-rs1</c>. The AUD-13c property is still pinned by the zero-delay tests above.</para>
    /// <para><b>2026-11-29 Defense Line Discipline &amp; Zonal Responsibility re-capture (<c>ai76-rs1</c>):</b>
    /// shared back-line zone contract in <c>DefensiveLineModel</c>, CB/FB zonal gating and release across
    /// <c>ElectSupportPresser</c>, <c>CoverDefender</c>, <c>AssignMarkers</c>/<c>PressAction.Track</c>,
    /// <c>TryFindIntercept</c>, <c>TryFindShotBlock</c>, and hardened <c>BallResponderElection</c> CB/FB leash
    /// move this match (1008/492 possession ticks, 571/167 controlled ticks, 9/4 attempted, 9/4 completed
    /// passes, 0/0 shots/goals, 9/0 published/continued combinations), so the constant is re-captured at
    /// <c>ai76-rs1</c>. The AUD-13c property is still pinned by the zero-delay tests above.</para>
    /// <para><b>2026-12-01 AI Defense Compactness, Midfield Pressing &amp; Stamina re-capture (<c>ai77-rs1</c>):</b>
    /// ball-relative block depth &amp; defending role offsets, attacking rest-defence step-up, <c>Shape</c>
    /// incumbency release, weak-side/CB corridor balance, FullBack flank-ownership &amp; opposite-flank leash,
    /// midfield outlet marking &amp; multi-lane <c>Screen</c> splitting, goal-side leash filter, human press
    /// coordination, and sprint/stamina calibration move this match (757/743 possession ticks, 376/313
    /// controlled ticks, 9/7 attempted, 8/6 completed passes, 0/0 shots/goals, 6/0 published/continued
    /// combinations), so the constant is re-captured at <c>ai77-rs1</c>. The AUD-13c property is still pinned
    /// by the zero-delay tests above.</para>
    /// <para><b>2026-12-02 AI Positioning, Defensive Line &amp; Offside Discipline re-capture (<c>ai78-rs1</c>):</b>
    /// <c>band.ProjX</c>/<c>LineCeilingProjX</c> back-line leashes, immediate turnover anchor &amp; band refresh,
    /// flattened offside line (<c>BallSideAdvanceMeters = 0.75 m</c>, <c>FarSideTuckMeters = 0.25 m</c>),
    /// shared bypass drop in <c>DefensiveLineModel</c>, tighter line recovery sprint/ramp, CB
    /// <c>ProtectGap</c>/<c>NearOutlet</c>/<c>DefensiveCover</c> bounds, <c>NominalSlot</c>-tethered job
    /// selection &amp; refinement, clamped defending lateral shifts, removal of <c>phaseWave</c>, and disabled
    /// 11v11 <c>ReviewMismatch</c> move this match (1218/282 possession ticks, 701/146 controlled ticks,
    /// 9/5 attempted, 9/4 completed passes, 0/0 shots/goals, 6/1 published/continued combinations), so the
    /// constant is re-captured at <c>ai78-rs1</c>. The AUD-13c property is still pinned by the zero-delay tests
    /// above.</para>
    /// <para><b>2026-12-02 AI Passing Accuracy, Reception Stability &amp; Carrier Awareness re-capture (<c>ai79-rs1</c>):</b>
    /// direct touchline-safe <c>EstimateNearestOpponentArrival</c>, near-path carry corridor clearance &amp;
    /// lateral evasion cuts, recalibrated contact risk with front-cone static floor &amp; imminent-contact
    /// commitment break, pressured flank/overlap outlet ranking, paced <c>ToSpace</c> &amp; overrun defender
    /// guard with near/far probe comparison, mid-lane quarter-point step-in &amp; distance-scaled clearance
    /// horizon, pre-kick reception glide guard, downstream <c>TryMeet</c> check, and decelerating upstream
    /// <c>ComputeBallInterceptTarget</c> move this match (785/715 possession ticks, 335/504 controlled ticks,
    /// 7/3 attempted, 7/3 completed passes, 0/1 shots/goals, 3/0 published/continued combinations), so the
    /// constant is re-captured at <c>ai79-rs1</c>. The AUD-13c property is still pinned by the zero-delay
    /// tests above.</para>
    /// <para><b>2026-12-04 AI Aerial Passing &amp; Through-Ball / Space Delivery re-capture (<c>ai81-rs1</c>):</b>
    /// extended lofted launch range above 0.85 power &amp; 56 m calibration, ball-origin <c>EstimateRaised</c>
    /// with pressure-sensitive uncontested airborne control (0.74 vs 0.68) and reduced unblocked ground-corridor
    /// tax (<c>AirborneGroundLaneWeight = 0.18</c>), aerial switch parity &amp; 32–46 m switch admission,
    /// <c>LobbedThroughPass</c> (<c>LobToSpace</c>) over blocked ground corridors, non-<c>OneTwo</c> advertised
    /// <c>ToRun</c> paced overrun rescue, multi-geometry <c>ToSpace</c> probing, and bounded
    /// <c>SpacePenetrationPreference</c> move this match (1196/288 possession ticks, 431/100 controlled ticks,
    /// 11/1 attempted, 10/1 completed passes, 0/0 shots/goals, 3/2 published/continued combinations), so the
    /// constant is re-captured at <c>ai81-rs1</c>. The AUD-13c property is still pinned by the zero-delay
    /// tests above.</para>
    /// <para><b>2026-12-08 AI Skill Differentiation &amp; Match Opening Variety re-capture (<c>ai82-rs1</c>):</b>
    /// seeded <c>EvaluationBias</c> (<c>RandomStream.Decision</c>) with fresh-player <c>DecisionVarietySpan</c>,
    /// non-linear execution scatter &amp; pass-weight scatter, <c>TacticalIQ01</c> / <c>Tackling01</c> /
    /// <c>Dribbling01</c> wiring, scan cadence scaling, and per-player / per-team tactical gating move this match
    /// (1002/482 possession ticks, 372/186 controlled ticks, 9/3 attempted, 7/2 completed passes, 0/0 shots/goals,
    /// 4/1 published/continued combinations), so the constant is re-captured at <c>ai82-rs1</c>. The AUD-13c
    /// property is still pinned by the zero-delay tests above.</para>
    /// <para><b>2026-12-11 Shooting/GK, Combination Flow &amp; Final-Third Box Valuation re-capture (<c>ai85-rs1</c>):</b>
    /// ballistic GK dives &amp; shot-block rebalance (<c>ai83</c>), combination flow / solo-carry taper / IQ+cohesion gating (<c>ai84</c>),
    /// and goalkeeper-excluded box <c>ShootingChance01</c> + cutback delivery upgrades (<c>ai85</c>) move this match
    /// (888/596 possession ticks, 322/227 controlled ticks, 8/2 attempted, 6/2 completed passes, 0/2 shots, 0/0 goals,
    /// 2/0 published/continued combinations), so the constant is re-captured at <c>ai85-rs1</c>. The AUD-13c property is
    /// still pinned by the zero-delay tests above.</para>
    /// <para><b>2026-12-12 1v1 Dribble Duels, Physical Feints &amp; Tight Wall Passes re-capture (<c>ai86-rs1</c>):</b>
    /// 3-outcome standing-tackle duel (CleanWin / Spill / MissedLunge), rear-shielding leverage, off-ball defensive
    /// jockeying, belief-only scouted <c>Tackling01</c>/<c>Dribbling01</c> bands, physical <c>DribbleKind</c>
    /// moves (<c>CloseControl</c>, <c>BodyFeint</c>, <c>CutBack</c>, <c>KnockOn</c>) with carrier-chase retention
    /// (<c>ChaseOwnTouch</c>) and velocity-capped move touches, EV-priced <c>TakeOnDefender</c> with validated
    /// touchline cut-backs, <c>PressPolicy.ShouldCommitTackle</c> patience, and tight 3.5–12 m pressured
    /// <c>OneTwo</c> wall passes move this match (699/801 possession ticks, 316/362 controlled ticks, 8/9
    /// attempted, 6/8 completed passes, 0/0 shots, 0/0 goals, 9/1 published/continued combinations), so the constant
    /// is re-captured at <c>ai86-rs1</c>. The AUD-13c property is still pinned by the zero-delay tests above.</para>
    /// <para><b>2026-12-13 post-ai86-rs1 Feint, Knock-On &amp; Rear-Shielding Feel Polish re-capture:</b>
    /// true coasting <c>BodyFeint</c> Sell (skip carrier contact + extended Sell claim + 0.62/0.38 lean and
    /// 0.70x speed cap) with stronger <c>BodyFeintExit</c> burst (1.95x accel, +2.6/+1.0 push, no backward spring
    /// pull), stronger <c>KnockOn</c> lead (+3.40/+1.10, 1.32x cap, 0.28 s timer, no backward pull during burst),
    /// and softened rear tackle approach penalty (0.17 -> 0.12) / rear directional shield (0.22 -> 0.13, side
    /// 0.08 -> 0.07) move this match (713/787 possession ticks, 332/451 controlled ticks, 9/7 attempted, 8/6
    /// completed passes, 0/0 shots, 0/0 goals, 5/1 published/continued combinations). The AUD-13c property is
    /// still pinned by the zero-delay tests above.</para>
    /// <para><b>ai87-rs1 re-capture (Stage SP3):</b> specialist taker selection, kickoff support positioning,
    /// and dedicated set-piece tactical shapes in <see cref="Tactics.TeamJobCoordinator"/> legitimately move
    /// the shipped 11v11 match from tick 0 kickoff onward (1491/9 possession ticks, 723/0 controlled ticks,
    /// 15/0 attempted, 14/0 completed passes, 5/4 published/continued combinations). The AUD-13c property is
    /// still pinned by the zero-delay tests above.</para>
    /// <para><b>ai88-rs1 re-capture:</b> lane-aware <c>ToSpace</c> probing (inward half-space &amp; diagonal
    /// splitting channels), calibrated space-promise confidence and <c>SpacePenetrationPreference</c>, and
    /// double-press <c>ShieldBall</c> rebalancing under <see cref="TeamCallKind.ManOn"/> legitimately move the
    /// shipped 11v11 match (1491/9 possession ticks, 805/0 controlled ticks, 13/0 attempted, 13/0 completed
    /// passes, 4/3 published/continued combinations). The AUD-13c property is still pinned by the zero-delay
    /// tests above.</para>
    /// <para><b>Phase 1 (ai89-rs1 prep) re-capture:</b> mirroring <c>NormZ</c> by <c>attackDirX</c> so
    /// <c>-X</c>-attacking teams play on their true left/right flanks legitimately moves the shipped 11v11
    /// match (651/849 possession ticks, 402/338 controlled ticks, 5/9 attempted, 4/9 completed passes,
    /// 5/2 published/continued combinations). The AUD-13c property is still pinned by the zero-delay tests
    /// above.</para>
    /// <para><b>Phase 4 (ai89-rs1 prep) re-capture:</b> faster attacking box arrivals (earlier
    /// <c>FinalThirdNormX</c>, wider/earlier <c>BoxRunReferenceProjX</c>, early hold release into <c>DepthRun</c>,
    /// tighter attacking sprint thresholds) and defensive offside-line rear-floor discipline legitimately move
    /// the shipped 11v11 match (549/951 possession ticks, 418/273 controlled ticks, 3/11 attempted, 2/10 completed
    /// passes, 8/2 published/continued combinations). The AUD-13c property is still pinned by the zero-delay tests
    /// above.</para>
    /// <para><b>Phase 5 (ai89-rs1 prep) re-capture:</b> wider <c>LobToSpace</c> and first-touch aerial switch
    /// eligibility, higher <c>ProgressBonus</c> and <c>BackwardTerritoryCost</c> (extended to backward
    /// <c>ToFeet</c> passes when a forward option exists), open-ahead <c>ManOn</c> carry scaling, and backward
    /// carry-pivot discipline legitimately move the shipped 11v11 match (1157/141 possession ticks, 576/19
    /// controlled ticks, 8/2 attempted, 6/1 completed passes, 4/3 published/continued combinations). The AUD-13c
    /// property is still pinned by the zero-delay tests above.</para>
    /// <para><b>ai89-rs1 re-capture:</b> pass-reliability calibration (requiring reliable forward options before
    /// taxing backward passes, scoping first-touch aerials to switches, tightening non-behind-the-line
    /// <c>LobToSpace</c> confidence/completion floors, balancing <c>ProgressBonus</c>/<c>BackwardTerritoryCost</c>,
    /// and calibrating back-line offside-marker release to 4.0 m) plus kickable/height-checked first-time
    /// rebound shots legitimately move the shipped 11v11 match (857/643 possession ticks, 499/205 controlled
    /// ticks, 9/7 attempted, 8/4 completed passes, 8/3 published/continued combinations). The AUD-13c property
    /// is still pinned by the zero-delay tests above.</para>
    /// <para><b>ai90-rs1 re-capture:</b> unified <see cref="RoleDefensiveContract"/> (striker/winger/FB
    /// contracts, CB separation, bounded defensive-line smoothing) plus directional carry exit-corridor
    /// contest and forward-space <see cref="ReceptionTouchKind.StrideTouch"/> legitimately move the shipped
    /// 11v11 match (918/582 possession ticks, 415/309 controlled ticks, 7/3 attempted, 6/3 completed passes,
    /// 4/0 published/continued combinations). The AUD-13c property is still pinned by the zero-delay tests
    /// above.</para>
    /// <para><b>Surgical recovery (ai90-rs1 baseline + clean Phase 1/2/4 wins) re-capture:</b> keeping the
    /// narrow live-shot cone (<c>EvaluateShotLaneClearance</c>), in-box backward/cutback shot guard, firm
    /// close-range strike velocity, decoupled pass/finish accuracy, recalibrated pass scatter, smooth IQ
    /// scaling with 5-target floor, defender carry taper, pitch-side GK line clamp &amp; angle bisection,
    /// defender-covered 1v1 Block gate, scoped slow-loose-ball smother (&lt; 6.5 m/s), and dead-drop net
    /// containment while reverting the regressive Phase 3 / early-recycle / launch-offside / aggressive GK
    /// contact changes moves the shipped 11v11 match to (659/841 possession ticks, 238/465 controlled ticks,
    /// 5/7 attempted, 4/7 completed passes, 3/0 published/continued combinations). The AUD-13c property is
    /// still pinned by the zero-delay tests above.</para>
    /// <para><b>Phase 5 (set pieces, stamina curve, tackle fouls/spills, stoppage time &amp; 2-pass capsule separation) re-capture:</b>
    /// goal-side 9.25 m deep free-kick clearance and encroachment sprint-out during <c>TransitionJog</c>,
    /// rebalanced freshness-scaled sprint drain / moderated recovery stamina curve, late beaten standing-tackle
    /// foul evaluation and touchline/wide-block spill pacing, emergency touchline clearances, dynamic stoppage
    /// time with neutral-phase whistle, and 2-pass capsule separation move the shipped 11v11 match to
    /// (1025/361 possession ticks, 467/75 controlled ticks, 8/4 attempted, 7/3 completed passes, 5/1
    /// published/continued combinations). The AUD-13c property is still pinned by the zero-delay tests above.</para>
    /// <para><b>ai91 (defence positioning, 1v1 breakaway carry &amp; GK hold/release safety) re-capture:</b>
    /// compact weak-side full-back/CB shifting past halfway, goal-side cover anchor when the presser is
    /// beaten, CB breakaway leash waiver when non-CBs are beaten, 1v1 breakaway carry sprinting without
    /// trailing-defender <c>TakeOnDefender</c> or <c>ShieldBall</c> slowdowns, and Law 12 respect plus
    /// unobstructed/punt GK release move the shipped 11v11 match to (792/420 possession ticks, 328/124
    /// controlled ticks, 10/4 attempted, 9/3 completed passes, 8/1 published/continued combinations).
    /// The AUD-13c property is still pinned by the zero-delay tests above.</para>
    /// <para><b>ai92 (anti-swarming defence, active striker box runs, open-carry vs diagonal, 2v1 dribble guard &amp; high-line CB handover) re-capture:</b>
    /// excluding already-pressed carriers from duplicate man-marking, keeping covered support in shape instead
    /// of swarming Delay, keeping wingers out of central striker marking, retiring arrived midfield runs and
    /// peeling around goal-side markers, discounting unforced long diagonals when open forward grass exists,
    /// pricing 2v1 + exit-lane cover on take-ons, aligning high-line CB handover zones/depth, and tightening
    /// the striker defending offset move the shipped 11v11 match to (1120/380 possession ticks, 496/113
    /// controlled ticks, 14/6 attempted, 13/5 completed passes, 10/3 published/continued combinations). The
    /// AUD-13c property is still pinned by the zero-delay tests above.</para>
    /// <para><b>ai93 (attacking-half open-runway carry drive, trailing-chaser corridor contest, switch/ManOn guard) re-capture:</b>
    /// adding bounded open-forward-runway preference outside <see cref="ActionValueScale.ShotRangeMeters"/> in the
    /// attacking half (5..12 m ramp), attenuating prolonged solo-carry taper on clear open runways, relaxing the
    /// trailing-chaser exit-corridor space gate (0.65 -&gt; 0.45) so retreating defenders 10 m ahead do not force
    /// full trailing contact risk, suppressing <see cref="SwitchRecognition"/> when no front/abreast presser blocks
    /// an open forward lane, and scoping <see cref="ActionValueScale.CallBouncePassBonus"/> off long (&gt; 14 m)
    /// lateral passes move the shipped 11v11 match to (928/572 possession ticks, 385/278 controlled ticks, 12/4
    /// attempted, 11/4 completed passes, 7/3 published/continued combinations). The AUD-13c property is still pinned
    /// by the zero-delay tests above.</para>
    /// <para><b>ai94 (pass arrival race ramp, clean-corridor floor, reception control penalty &amp; completion-scaled pass bonuses) re-capture:</b>
    /// tightening <see cref="PassSuccessModel.DecisiveRaceMarginSeconds"/> / <see cref="PassSuccessModel.DecisiveRaceRampSeconds"/>
    /// to 0.10 s / 0.10 s (0 s to −0.10 s ramp so a clean lane cannot rescue a lost race), raising the unpromised
    /// clean-corridor floor to <see cref="CandidateGenerator.MinViableCleanCorridorCompletion01"/> (0.40) while keeping
    /// 0.30 for promised runs, adding ball arrival speed, scouted first-touch skill, and reception pressure to the
    /// control penalty (cap raised 0.18 -&gt; 0.30), and scaling positive tactical pass preference by completion
    /// probability move the shipped 11v11 match to (1412/88 possession ticks, 733/45 controlled ticks, 12/1 attempted,
    /// 12/0 completed passes, 6/3 published/continued combinations). The AUD-13c property is still pinned by the
    /// zero-delay tests above.</para>
    /// <para><b>ai95 (timed GK dive launch window, controlled-dribble shot guard &amp; post-dive get-up cooldown) re-capture:</b>
    /// gating goalkeeper dive launches on <see cref="GoalkeeperDecisionModel.ShouldLaunchDive"/> (bounded by
    /// <see cref="BallContactRules.KeeperDiveSeconds"/> and reflex-scaled ballistic dive travel time), excluding
    /// <see cref="BallControlState.Controlled"/> dribbles from the in-flight shot gate, and enforcing
    /// <see cref="BallContactRules.KeeperDiveRecoverySeconds"/> after a dive ends slightly shift late-tick
    /// keeper/ball coordinates while preserving all analytics, call and combination totals
    /// (1412/88 possession ticks, 733/45 controlled ticks, 12/1 attempted, 12/0 completed passes,
    /// 6/3 published/continued combinations). The AUD-13c property is still pinned by the zero-delay tests above.</para>
    /// <para><b>FIFA two-tier stamina re-capture:</b> splitting <see cref="FootballerState.Stamina01"/> (short-term
    /// sprint energy) from <see cref="FootballerState.MaxStamina01"/> (permanent match fatigue ceiling) legitimately
    /// changes sprint-speed fatigue over the 1500-tick passage. The AUD-13c property is still pinned by the
    /// zero-delay tests above.</para>
    /// <para><b>ai96 (defensive press standoff, containment handoff, Running Jockey, goal-side cover engagement,
    /// tackle-duel non-stacking &amp; pre-duel cooldown refund) re-capture:</b> shrinking <see cref="PressPolicy.PressStandoffFor"/>
    /// inside own-box danger / covered <c>DelayRecover</c> / touchline squeezes, widening <see cref="PressPolicy.ShouldContainCarrier"/>
    /// close-range handoff with dampened lateral feint velocity mirroring, switching goal-ward jockeying to
    /// Running Jockey, letting directly attacked <see cref="TacticalJob.CoverDefender"/> close with <c>SupportPress</c> /
    /// <c>WantsTackle</c>, adding the <c>BallPossession</c> goal-side CB direct-confrontation waiver, guarding
    /// <c>closeControlBonus</c> against <c>FeintPhase.Exit</c> stacking, gating <c>ShouldCommitTackle</c> Trigger 3
    /// on facing/availability, and capping refunded tackle cooldown on pre-duel rejections move the shipped 11v11
    /// match to (904/596 possession ticks, 485/412 controlled ticks, 6/3 attempted, 6/3 completed passes, 3/0
    /// published/continued combinations). The AUD-13c property is still pinned by the zero-delay tests above.</para>
    /// <para><b>ai97-rs1 re-capture:</b> rear-tackle body-occlusion guard, carrier kick-release arbitration priority,
    /// outer-shell ball-line pass-through / glancing deflection variance, GK fingertip / reflex-parry seeded jitter,
    /// and graded outer-edge lane risk in <see cref="PassSuccessModel"/> legitimately move the shipped 11v11
    /// match to (787/245 possession ticks, 422/32 controlled ticks, 6/3 attempted, 6/2 completed passes, 1/0
    /// published/continued combinations). The AUD-13c property is still pinned by the zero-delay tests above.</para>
    /// </summary>
    private const string ExpectedDefaultScenarioFingerprint =
        "tick=1500|ball=23.712288,0.108449444|players=1:-48.25394,-0.0500053;2:13.585127,21.120468;" +
        "3:-9.5037365,-13.07132;4:8.488037,7.674978;5:2.657162,-2.7172062;6:24.106081,0.057874117;" +
        "7:12.391538,11.890635;8:36.089798,-3.3272269;9:29.707624,4.098693;10:9.6047535,-3.880621;" +
        "11:8.32089,-16.512817;12:44.731087,-0.89157945;13:39.2726,-21.272081;14:24.942562,16.6982;" +
        "15:42.946613,-5.5150957;16:31.872042,1.7495426;17:43.0714,-7.3407197;18:7.9332585,-20.04267;" +
        "19:31.402695,-2.7810352;20:23.268871,-3.0377767;21:31.245676,12.544395;22:34.325348,11.404433;|" +
        "analytics=787,245,422,32,6,3,6,2,0,0,0,0|calls=107,2051,73,0|" +
        "combinations=1,0,0,0,1,0,0";
}
