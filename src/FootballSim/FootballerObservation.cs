using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Tactics;

namespace FootballSim.Core;

public sealed class FootballerObservation
{
    public required int SelfId { get; init; }
    public required TeamId SelfTeam { get; init; }
    public required TacticalRole SelfRole { get; init; }

    /// <summary>
    /// A7.6: this player's archetype — a preference, never a capability. Default <see cref="PlayerArchetype.None"/>
    /// so an observation built by a fixture that predates A7.6 behaves exactly as it did (no path preference,
    /// no attention change, no keeper change). The archetype's tendency deltas are already folded into
    /// <see cref="SelfTendencies"/> by the match that built the player; this field is what a preference that
    /// has no tendency slot (the run-kind preference) reads.
    /// </summary>
    public PlayerArchetype SelfArchetype { get; init; } = PlayerArchetype.None;

    public required Vector3 SelfPosition { get; init; }
    public required Vector3 SelfVelocity { get; init; }
    public required Vector2 SelfFacingXZ { get; init; }

    /// <summary>
    /// A7.1: this player's head/gaze state — where the head points relative to the body, what attention
    /// turned it, and whether it is holding a completed fix. The default is the neutral state (head not
    /// turned), so an observation built by a fixture that knows nothing about scanning behaves exactly as
    /// it did before A7.1 and a standalone controller never gets a gaze it was not given.
    /// </summary>
    public AI.ScanStatus Scan { get; init; } = AI.ScanStatus.None;

    /// <summary>
    /// Where the head/eyes point in the XZ plane (A7.1). With a neutral <see cref="Scan"/> this is exactly
    /// <see cref="SelfFacingXZ"/> — the pre-A7.1 sight direction — which is what makes scanning an explicit
    /// difference between two otherwise identical observations.
    /// </summary>
    public Vector2 EffectiveGazeXZ => Scan.GazeFrom(SelfFacingXZ);

    /// <summary>
    /// A7.2: what this player hears from his own team this tick — at most one call addressed to him and at
    /// most one team-wide defensive instruction. The default is neutral, so an observation built by a
    /// fixture or a standalone controller behaves exactly as it did before A7.2; the calls arrive here
    /// (rather than being read from the match object inside a scorer) so the knowledge boundary stays in
    /// one place and two observations can differ by exactly one call in a test.
    /// </summary>
    public AI.TeamCallContext Calls { get; init; } = AI.TeamCallContext.None;

    /// <summary>
    /// A8.1: this player's part in a live team combination — a one-two or a third-player move — as he is
    /// entitled to know it. The default is neutral, so a fixture or standalone controller that knows nothing
    /// about combinations behaves exactly as it did before A8.1. Like <see cref="Calls"/> it is carried on
    /// the observation (rather than read from the match object inside a scorer) so the knowledge boundary
    /// stays in one place and two observations can differ by exactly one contract in a test.
    /// </summary>
    public AI.CombinationContext Combination { get; init; } = AI.CombinationContext.None;

    /// <summary>
    /// A8.4: this player's part in a live short trap — a defending contract naming the presser, the screener and
    /// the cover — as he is entitled to know it. The default is neutral, so a fixture or standalone controller
    /// that knows nothing about traps behaves exactly as it did before A8.4. Like <see cref="Calls"/> and
    /// <see cref="Combination"/> it is carried on the observation rather than read from the match object inside a
    /// scorer, so the knowledge boundary stays in one place and two observations can differ by exactly one trap
    /// in a test.
    /// </summary>
    public AI.TrapContext Trap { get; init; } = AI.TrapContext.None;

    /// <summary>
    /// A8.5: this player's part in the live restart routine — the taker, the short support or the longer target
    /// — as he is entitled to know it. The default is neutral, so a fixture or standalone controller that knows
    /// nothing about restart routines behaves exactly as it did before A8.5. Like <see cref="Calls"/>,
    /// <see cref="Combination"/> and <see cref="Trap"/> it is carried on the observation rather than read from the
    /// match object inside a scorer, so the knowledge boundary stays in one place and two observations can differ
    /// by exactly one routine in a test.
    /// </summary>
    public AI.RestartRoutineContext Routine { get; init; } = AI.RestartRoutineContext.None;

    public required float Stamina01 { get; init; }
    /// <summary>Long-term match stamina ceiling (0..1); defaults to 1 for callers that do not set it.</summary>
    public float MaxStamina01 { get; init; } = 1f;
    public required bool AvailableToKick { get; init; }
    public required float ControlQuality01 { get; init; }

    /// <summary>
    /// How balanced this player currently is (A2.1). Execution scales acceleration by it after a
    /// tackle or a stumble, so a reach estimate that assumed a balanced player would claim a recovery
    /// time the body cannot produce. Defaults to 1 (balanced) for callers that do not set it.
    /// </summary>
    public float SelfBalance01 { get; init; } = 1f;
    public required Vector3 PerceivedBallPosition { get; init; }
    public required Vector3 PerceivedBallVelocity { get; init; }
    public required TeamId? PossessingTeam { get; init; }
    public required int? BallLastTouchedByPlayerId { get; init; }

    /// <summary>
    /// Team of the last touch. This is a physical fact (the execution layer's reach rule depends on
    /// it), not the possession model — use <see cref="BallControlState"/> for "who has the ball".
    /// </summary>
    public TeamId? BallLastTouchedByTeam { get; init; }

    /// <summary>
    /// How the ball was last put into play (A6.6), when the engine knows. It lets a controller answer a
    /// law question the ownership model cannot: a keeper may not handle a ball a team-mate deliberately
    /// kicked to him, but may handle one that merely deflected off him. It is public play information,
    /// like <see cref="BallLastTouchedByTeam"/>, and never an opponent's intent or a live attribute.
    /// </summary>
    public BallLastPlay BallLastPlay { get; init; } = BallLastPlay.None;
    public required Vector3 TacticalAnchorPosition { get; init; }
    /// <summary>
    /// World-space Z coordinate of this player's nominal formation slot (unshifted by ball-side tuck or
    /// anchor separation), or <c>null</c> in standalone fixtures without a formation table.
    /// </summary>
    public float? NominalSlotWorldZ { get; init; }
    public required float AttackingDirectionX { get; init; }
    public required float MatchTimeSeconds { get; init; }
    public required MatchPhase CurrentMatchPhase { get; init; }
    public required bool IsSetPieceTaker { get; init; }

    /// <summary>
    /// Stage SP4/SP5: active stoppage sub-phase (<see cref="StoppageSubPhase.None"/> during live play or in
    /// standalone fixtures that do not set it).
    /// </summary>
    public StoppageSubPhase StoppageSubPhase { get; init; } = StoppageSubPhase.None;

    /// <summary>
    /// Stage SP4: elapsed seconds in the current <see cref="StoppageSubPhase"/> (0 during live play or in
    /// standalone fixtures).
    /// </summary>
    public float StoppageSubPhaseTimer { get; init; } = 0f;

    /// <summary>
    /// Stage SP5: authoritative spot of the active restart (<see cref="Vector3.Zero"/> during live play
    /// or in standalone fixtures that do not set it).
    /// </summary>
    public Vector3 RestartSpot { get; init; } = Vector3.Zero;

    /// <summary>
    /// Stage SP5: true when the active stoppage is in a skippable sub-phase
    /// (<see cref="StoppageSubPhase.Aftermath"/> or <see cref="StoppageSubPhase.TransitionJog"/>).
    /// </summary>
    public bool CanSkipStoppage { get; init; } = false;

    /// <summary>
    /// Engine tick this observation was built on, or 0 for a controller built without a match (probes,
    /// unit tests). The AI scheduler needs an absolute, monotonic tick so a cadence can never be extended by
    /// a paused or suspended tick; zero means "unknown", which always forces a fresh decision.
    /// </summary>
    public int Tick { get; init; }
    public required IReadOnlyList<PerceivedEntity> VisiblePlayers { get; init; }
    public required TeamTacticalProfile TeamProfile { get; init; }
    public required PlayerTendencies SelfTendencies { get; init; }
    public required PlayerAttributes SelfAttributes { get; init; }

    /// <summary>Authoritative control state of the ball (audit F10).</summary>
    public BallControlState BallControlState { get; init; } = BallControlState.Loose;

    /// <summary>The player currently controlling the ball, when there is one.</summary>
    public int? BallControllingPlayerId { get; init; }

    /// <summary>Receiver of the pass currently in flight, when the play was a planned pass.</summary>
    public int? IntendedReceiverId { get; init; }

    /// <summary>
    /// Seconds left before this player may release a ball they are holding in their hands
    /// (goalkeeper catch, audit F03). Zero for every other player/tick.
    /// </summary>
    public float BallHoldRemainingSeconds { get; init; }

    /// <summary>Persistent team-level off-ball job (audit F04).</summary>
    public TacticalJob TacticalJob { get; init; } = TacticalJob.Shape;

    /// <summary>Target point the assigned job wants this player to occupy/work toward.</summary>
    public Vector3? TacticalJobAnchor { get; init; }

    /// <summary>Opponent to mark, for <see cref="TacticalJob.Marker"/>.</summary>
    public int? JobTargetPlayerId { get; init; }

    /// <summary>Human-readable job reason for debug HUDs/probes.</summary>
    public string JobReason { get; init; } = string.Empty;

    /// <summary>
    /// A3.3: true when the assigned job is a *temporary responsibility* for a region a teammate had to
    /// leave (the CB step-out case), not this player's own duty. Execution is unchanged — the job
    /// anchor is the movement target — but a temporary duty is an exception that ends on handback.
    /// </summary>
    public bool IsTemporaryResponsibility { get; init; }

    /// <summary>A3.3: the teammate whose vacated region this player protects, when the duty is temporary.</summary>
    public int? ResponsibilitySourcePlayerId { get; init; }

    /// <summary>
    /// True when the match-level election has made this player their team's ball responder.
    /// Null means the controller was built without a match (standalone probes/tests); controllers
    /// then fall back to their local nearest-teammate estimate.
    /// </summary>
    public bool? IsDesignatedBallResponder { get; init; }

    /// <summary>
    /// The team-mate the match elected as the ball responder this tick (A6.1), or null when there is no
    /// match-level election behind this controller (standalone probes and fixtures).
    ///
    /// The team's own press is a plan its players can see: knowing who is closing the carrier down is what
    /// lets a second defender avoid committing to the same space independently. It is a team fact, not a
    /// read of any opponent, so it crosses no knowledge boundary (unlike an opponent's intent).
    /// </summary>
    public int? BallResponderPlayerId { get; init; }

    /// <summary>
    /// The team-mate the match elected as the <b>second man</b> beside the ball responder this tick (A6.1),
    /// or null when there is no match-level election behind this controller (standalone probes and
    /// fixtures). Zero means the match looked and found no eligible second man.
    ///
    /// Resolving this independently from each defender's own picture is not safe: every observation carries
    /// its own noise, so two equidistant centre-backs can each conclude that he is the nearest one. The
    /// second man is a team commitment — exactly one player may step in — so it is elected once and
    /// published like <see cref="BallResponderPlayerId"/>.
    /// </summary>
    public int? SupportPresserPlayerId { get; init; }

    /// <summary>
    /// Oldest age, in ticks, among the opponent estimates in <see cref="VisiblePlayers"/> (A2.2), or 0
    /// when every opponent in the picture was seen this tick. This is the staleness the trace records as
    /// knowledge age (A0.4) and the first honest answer that field has had.
    /// </summary>
    public int KnowledgeAgeTicks { get; init; }

    /// <summary>
    /// This player's team context for the current tick (A3.1): possession stability, attack/defence
    /// phase, zone, transition window and any armed restart. Default is the neutral context (no claim,
    /// defending, own third, no transition, no restart), which is what a lookup with no match behind it
    /// should look like — a standalone controller never sees "attacking" it was not told about.
    /// </summary>
    public TeamContext TacticalContext { get; init; }

    /// <summary>
    /// The team's rest-defence picture from its last in-possession pass (A3.6), for scorers that must know
    /// what a forward commitment costs if the ball is lost here. Default is "no picture"
    /// (<see cref="AI.RestDefence.Security01"/> = 0), which a scorer must treat as unknown — not as
    /// "fully exposed" — so a standalone controller is not punished for knowledge it was never given.
    /// </summary>
    public AI.RestDefence TeamSecurity { get; init; }

    /// <summary>
    /// The depth band this team's defensive line is standing in (A6.3), or an invalid band while the team is
    /// in possession or has no line at all. It is the same object the allocator placed the <c>DefensiveLine</c>
    /// job targets from, so a line player's movement target and his own picture of the line cannot disagree.
    /// Default is "no band", which a controller must treat as unknown rather than as depth zero.
    /// </summary>
    public AI.DefensiveLineBand TeamLineBand { get; init; }

    /// <summary>
    /// The team's answer to its own most recent turnover (A6.4): counter-press, hold the carrier up while the
    /// side recovers, or retreat — with the four inputs the answer was compared on. It is a team fact built by
    /// the allocator from the team's belief and its own players, published like
    /// <see cref="TeamLineBand"/> so a defender's press depth and the second man's licence cannot disagree
    /// with the decision the rest of the team made. Default is "no transition": a standalone controller, or a
    /// team that has the ball or has already reorganised.
    /// </summary>
    public AI.TurnoverSituation TeamTurnover { get; init; }
}

public interface IFootballerController
{
    ControllerSourceType SourceType { get; }
    FootballerCommand Decide(in FootballerObservation observation, float dt);
    string GetDebugSummary();
}
