using System;
using System.Collections.Generic;
using System.Numerics;
using FootballSim.AI;
using FootballSim.Tactics;

namespace FootballSim.Core;

/// <summary>Kicking foot, used for the inside/outside-foot strike choice (audit follow-up).</summary>
public enum Footedness
{
    Right,
    Left
}

public sealed class PlayerAttributes
{
    /// <summary>
    /// Strong foot. Shooting across the body to the opposite side forces an outside-foot strike
    /// (or the weak foot), which is less accurate and curves the other way.
    /// </summary>
    public Footedness PreferredFoot { get; init; } = Footedness.Right;

    public float MaxSprintSpeed { get; init; } = 8.4f;
    public float Acceleration { get; init; } = 6.8f;
    public float AgilityTurnRate { get; init; } = 9.5f;
    public float StaminaCapacity { get; init; } = 1.0f;
    public float FootAccuracy01 { get; init; } = 0.82f;

    /// <summary>
    /// Optional shot-specific accuracy (0..1). When <see langword="null"/>, shots fall back to
    /// <see cref="FootAccuracy01"/> so existing configs and fixtures stay backwards-compatible.
    /// </summary>
    public float? FinishingAccuracy01 { get; init; }

    /// <summary>Effective accuracy used for shot intents (<see cref="FinishingAccuracy01"/> or <see cref="FootAccuracy01"/>).</summary>
    public float EffectiveFinishingAccuracy01 => FinishingAccuracy01 ?? FootAccuracy01;

    public float ShotPowerMax { get; init; } = 31.0f;
    public float FirstTouch01 { get; init; } = 0.82f;
    public float Balance01 { get; init; } = 0.80f;
    public float Strength01 { get; init; } = 0.78f;
    public float ReachRadius { get; init; } = 0.75f;

    /// <summary>Standing height in metres (valid range 1.60..2.10; default 1.82 m neutral baseline).</summary>
    public float HeightMeters { get; init; } = FootballSim.Locomotion.FootballerState.PlayerHeight;

    public float ReactionDelaySeconds { get; init; } = 0.08f;
    public float Composure01 { get; init; } = 0.80f;
    public float GoalkeepingReflex01 { get; init; } = 0.82f;
    public float TacticalIQ01 { get; init; } = 0.80f;
    public float Tackling01 { get; init; } = 0.80f;
    public float Dribbling01 { get; init; } = 0.80f;
}

/// <summary>
/// Neutral values for <see cref="PlayerTendencies"/>. Behaviour code applies deltas around these
/// baselines, so the default tendencies (and every place that constructs a default) keep the exact
/// pre-F18 behaviour while a configured tendency has a measurable effect (audit F18).
/// </summary>
public static class PlayerTendencyBaselines
{
    public const float RiskTolerance = 0.55f;
    public const float DirectPassPreference = 0.55f;
    public const float ShootingAppetite = 0.60f;
    public const float DribblePreference = 0.50f;
    public const float PositionalDiscipline = 0.70f;
    public const float PressingAggression = 0.60f;

    /// <summary>A7.6: appetite for a wide delivery (the cross). The cross's own preference term reads it.</summary>
    public const float CrossPreference = 0.55f;

    /// <summary>A7.6: how eager the player is to refresh a stale sighting (the scan attention policy).</summary>
    public const float ScanAppetite = 0.50f;

    /// <summary>A7.6: how boldly the keeper leaves his line to sweep and how deep he supports in possession.</summary>
    public const float SweepAggression = 0.50f;
}

public sealed class PlayerTendencies
{
    public float RiskTolerance01 { get; init; } = PlayerTendencyBaselines.RiskTolerance;
    public float DirectPassPreference01 { get; init; } = PlayerTendencyBaselines.DirectPassPreference;
    public float ShootingAppetite01 { get; init; } = PlayerTendencyBaselines.ShootingAppetite;
    public float DribblePreference01 { get; init; } = PlayerTendencyBaselines.DribblePreference;
    public float PositionalDiscipline01 { get; init; } = PlayerTendencyBaselines.PositionalDiscipline;
    public float PressingAggression01 { get; init; } = PlayerTendencyBaselines.PressingAggression;

    /// <summary>
    /// A7.6: appetite for a wide delivery. Read by the cross candidate's preference term. The neutral value
    /// is <see cref="PlayerTendencyBaselines.CrossPreference"/>, so a default player prices a cross exactly
    /// as he did before A7.6.
    /// </summary>
    public float CrossPreference01 { get; init; } = PlayerTendencyBaselines.CrossPreference;

    /// <summary>
    /// A7.6: how eager the player is to refresh a stale sighting — the scan attention policy's one player
    /// input (<see cref="AI.ScanPlanner.RefreshAgeTicksFor"/>). Read by perception, not by a scorer, and the
    /// neutral value reproduces the pre-A7.6 attention exactly.
    /// </summary>
    public float ScanAppetite01 { get; init; } = PlayerTendencyBaselines.ScanAppetite;

    /// <summary>
    /// A7.6: how boldly the keeper leaves his line — the support depth in possession and the sweep/claim
    /// race window. Read only by the goalkeeper's decision (<see cref="AI.GoalkeeperDecisionModel"/>); the
    /// physical reach and the law are untouched, so this is a preference for leaving the line, not a longer
    /// arm. Neutral reproduces the pre-A7.6 keeper.
    /// </summary>
    public float SweepAggression01 { get; init; } = PlayerTendencyBaselines.SweepAggression;
}

/// <summary>
/// Deterministic tendency presets per role, so a match expresses individual players instead of every
/// footballer being identical. Audit F18: these fields used to be stored and exposed but never read,
/// so no preset could have mattered. Values stay near the neutral baselines — the role differences
/// are what the AI responds to.
///
/// A7.6: <see cref="ForRole"/> is the role alone (the pre-A7.6 player). <see cref="For"/> composes the role
/// with an <see cref="PlayerArchetype"/>'s bounded affinity deltas
/// (<see cref="AI.PlayerArchetypeProfile"/>), which is how one player in a role can lean toward one way of
/// playing without a second candidate or a second scorer.
/// </summary>
public static class PlayerTendencyProfile
{
    /// <summary>The role's own tendency preset, with no archetype deltas (the pre-A7.6 player).</summary>
    public static PlayerTendencies ForRole(TacticalRole role) => RoleTendencies(role);

    /// <summary>
    /// A7.6: the role's preset with <paramref name="archetype"/>'s affinity deltas applied and clamped to
    /// 0..1. <see cref="PlayerArchetype.None"/> returns <see cref="ForRole"/> exactly.
    /// </summary>
    public static PlayerTendencies For(TacticalRole role, PlayerArchetype archetype) =>
        AI.PlayerArchetypeProfile.Apply(RoleTendencies(role), archetype);

    private static PlayerTendencies RoleTendencies(TacticalRole role) => role switch
    {
        TacticalRole.Striker => new PlayerTendencies
        {
            ShootingAppetite01 = 0.80f,
            DirectPassPreference01 = 0.65f,
            RiskTolerance01 = 0.62f,
            DribblePreference01 = 0.55f,
            PositionalDiscipline01 = 0.62f,
            PressingAggression01 = 0.55f
        },
        TacticalRole.Winger => new PlayerTendencies
        {
            ShootingAppetite01 = 0.68f,
            DirectPassPreference01 = 0.60f,
            RiskTolerance01 = 0.62f,
            DribblePreference01 = 0.72f,
            PositionalDiscipline01 = 0.55f,
            PressingAggression01 = 0.52f
        },
        TacticalRole.CentralMidfielder => new PlayerTendencies
        {
            ShootingAppetite01 = 0.55f,
            DirectPassPreference01 = 0.62f,
            RiskTolerance01 = 0.60f,
            DribblePreference01 = 0.52f,
            PositionalDiscipline01 = 0.72f,
            PressingAggression01 = 0.62f
        },
        TacticalRole.DefensiveMidfielder => new PlayerTendencies
        {
            ShootingAppetite01 = 0.40f,
            DirectPassPreference01 = 0.45f,
            RiskTolerance01 = 0.42f,
            DribblePreference01 = 0.45f,
            PositionalDiscipline01 = 0.80f,
            PressingAggression01 = 0.70f
        },
        TacticalRole.FullBack => new PlayerTendencies
        {
            ShootingAppetite01 = 0.30f,
            DirectPassPreference01 = 0.50f,
            RiskTolerance01 = 0.40f,
            DribblePreference01 = 0.45f,
            PositionalDiscipline01 = 0.78f,
            PressingAggression01 = 0.72f
        },
        TacticalRole.CenterBack => new PlayerTendencies
        {
            ShootingAppetite01 = 0.25f,
            DirectPassPreference01 = 0.40f,
            RiskTolerance01 = 0.35f,
            DribblePreference01 = 0.30f,
            PositionalDiscipline01 = 0.86f,
            PressingAggression01 = 0.65f
        },
        _ => new PlayerTendencies()
    };
}

/// <summary>
/// A team's style: a set of stated <b>preferences</b> on the one decision pipeline, never a second tactical
/// model, a candidate set or a capability. Every field is read by an existing scorer or shape rule — the
/// presets below only choose the numbers, so a new style is a configuration and not a behaviour module.
///
/// A9.1 vocabulary (one preset for each configuration the plan names):
/// <list type="bullet">
/// <item><see cref="PossessionControl"/> — positional possession.</item>
/// <item><see cref="Direct"/> — direct play from a mid-block.</item>
/// <item><see cref="DirectCounterattack"/> — counter-attacking from a deep block.</item>
/// <item><see cref="HighPressGegenpress"/> — high press / gegenpressing.</item>
/// <item><see cref="LowBlock"/> — low block (deep, compact, minimal pressing).</item>
/// <item><see cref="ManOriented"/> — man-oriented pressing (the explicit marking axis).</item>
/// </list>
/// The neutral profile (<see cref="Name"/> "Balanced", every field at its default) is not a style preset: it
/// is the control a style is compared against, and it is the profile a fixture that mentions none gets.
/// </summary>
public sealed class TeamTacticalProfile
{
    public string Name { get; init; } = "Balanced";

    /// <summary>
    /// How directly the team wants to attack, in 0–1. It gates the counter-attack transition (A3.2) and,
    /// since A9.1, contributes the same forward-pass preference A4.4 already gives a player's own
    /// direct-pass tendency — weighted around the neutral 0.50, so a balanced profile adds nothing.
    /// </summary>
    public float Directness01 { get; init; } = 0.50f;

    /// <summary>How quickly the team releases the ball after receiving it (A4.2 pass trigger).</summary>
    public float Tempo01 { get; init; } = 0.55f;

    /// <summary>How wide the attacking shape is: width jobs, the anchor's width scale, run lanes.</summary>
    public float AttackingWidth01 { get; init; } = 0.65f;

    /// <summary>How high the back line sits (A6.3 band, keeper sweep line, shape anchors).</summary>
    public float DefensiveLineHeight01 { get; init; } = 0.50f;

    /// <summary>How tightly the out-of-possession shape compresses toward the ball and the goal.</summary>
    public float Compactness01 { get; init; } = 0.60f;

    /// <summary>How hard the side presses (A6.1/A6.2 press policy, turnover response, counter-press gate).</summary>
    public float PressingIntensity01 { get; init; } = 0.55f;

    /// <summary>How much risk the side tolerates in a pass lane (A4.4) and in the shot/carry split.</summary>
    public float RiskTolerance01 { get; init; } = 0.50f;

    /// <summary>How long after a turnover the side keeps counter-pressing (A3.2, a maximum window).</summary>
    public float CounterPressDurationSeconds { get; init; } = 3.5f;

    /// <summary>How far a player may stray from his formation anchor when taking up a support spot (F18).</summary>
    public float PositionalFreedom01 { get; init; } = 0.55f;

    /// <summary>Whether the keeper looks short first (A6.5b) or always goes long.</summary>
    public bool ShortGoalkeeperDistribution { get; init; } = true;

    /// <summary>
    /// A9.1: how man-oriented the marking is, in 0–1. It is the explicit third term of A6.3's zone/man mix
    /// (<see cref="AI.DefensiveLineModel.ManShare01"/>) and the standoff a marker holds from his man
    /// (<see cref="AI.DefensiveLineModel.MarkerStandoffMeters"/>). It exists because "press hard" and
    /// "pick up a man" are different statements: a pressing side can stay zonal, and a moderately pressing
    /// side can mark aggressively. The default 0.50 is the neutral value of a bias — it adds exactly zero
    /// to the share and leaves the 1.9 m standoff untouched, so every pre-A9.1 profile keeps its behaviour.
    /// </summary>
    public float ManOrientation01 { get; init; } = 0.50f;

    /// <summary>
    /// Collective tactical coaching &amp; discipline in 0–1. Gates team-level coordination (pressing traps,
    /// restart routines, and team-call communication delay) per team so amateur sides play looser than
    /// top-flight clubs without affecting mixed-tier cup ties. Default 0.85 leaves standard matches at full cohesion.
    /// </summary>
    public float TacticalCohesion01 { get; init; } = 0.85f;

    /// <summary>Returns a copy of this profile with an updated <see cref="TacticalCohesion01"/>.</summary>
    public TeamTacticalProfile WithTacticalCohesion(float cohesion01) => new()
    {
        Name = Name,
        Directness01 = Directness01,
        Tempo01 = Tempo01,
        AttackingWidth01 = AttackingWidth01,
        DefensiveLineHeight01 = DefensiveLineHeight01,
        Compactness01 = Compactness01,
        PressingIntensity01 = PressingIntensity01,
        RiskTolerance01 = RiskTolerance01,
        CounterPressDurationSeconds = CounterPressDurationSeconds,
        PositionalFreedom01 = PositionalFreedom01,
        ShortGoalkeeperDistribution = ShortGoalkeeperDistribution,
        ManOrientation01 = ManOrientation01,
        TacticalCohesion01 = Math.Clamp(cohesion01, 0f, 1f)
    };

    /// <summary>
    /// Positional possession: stretch the pitch, keep the ball, squeeze up behind it. The pre-A9.1 default.
    /// </summary>
    public static TeamTacticalProfile PossessionControl => new()
    {
        Name = "Possession / Positional Play",
        Directness01 = 0.25f,
        Tempo01 = 0.55f,
        AttackingWidth01 = 0.82f,
        DefensiveLineHeight01 = 0.68f,
        Compactness01 = 0.75f,
        PressingIntensity01 = 0.70f,
        RiskTolerance01 = 0.40f,
        CounterPressDurationSeconds = 4.5f,
        PositionalFreedom01 = 0.65f,
        ShortGoalkeeperDistribution = true
    };

    /// <summary>
    /// Direct play: go long and early from a mid-block, with no short build-up. Distinct from
    /// <see cref="DirectCounterattack"/> by <i>where</i> it wins the ball and how compact it stays, not by
    /// how directly it plays — a direct side defends in a mid-block, a counter-attacking side defends deep.
    /// </summary>
    public static TeamTacticalProfile Direct => new()
    {
        Name = "Direct",
        Directness01 = 0.92f,
        Tempo01 = 0.82f,
        AttackingWidth01 = 0.50f,
        DefensiveLineHeight01 = 0.58f,
        Compactness01 = 0.55f,
        PressingIntensity01 = 0.55f,
        RiskTolerance01 = 0.66f,
        CounterPressDurationSeconds = 2.5f,
        PositionalFreedom01 = 0.45f,
        ShortGoalkeeperDistribution = false,
        ManOrientation01 = 0.45f
    };

    /// <summary>
    /// Counter-attacking from a deep block: defend deep and compact, concede the ball, then break quickly.
    /// The pre-A9.1 away default of the tactical gate; its numbers are unchanged.
    /// </summary>
    public static TeamTacticalProfile DirectCounterattack => new()
    {
        Name = "Direct Counterattack",
        Directness01 = 0.85f,
        Tempo01 = 0.85f,
        AttackingWidth01 = 0.52f,
        DefensiveLineHeight01 = 0.28f,
        Compactness01 = 0.85f,
        PressingIntensity01 = 0.35f,
        RiskTolerance01 = 0.75f,
        CounterPressDurationSeconds = 2.0f,
        PositionalFreedom01 = 0.40f,
        ShortGoalkeeperDistribution = false
    };

    /// <summary>
    /// High press / gegenpressing: squeeze high, press hard, counter-press for a long window. The pre-A9.1
    /// third preset. Its marking stays the pressing-driven mix (A6.3's derived share), not man-oriented.
    /// </summary>
    public static TeamTacticalProfile HighPressGegenpress => new()
    {
        Name = "High-Press Gegenpressing",
        Directness01 = 0.65f,
        Tempo01 = 0.90f,
        AttackingWidth01 = 0.60f,
        DefensiveLineHeight01 = 0.82f,
        Compactness01 = 0.88f,
        PressingIntensity01 = 0.92f,
        RiskTolerance01 = 0.68f,
        CounterPressDurationSeconds = 5.5f,
        PositionalFreedom01 = 0.60f,
        ShortGoalkeeperDistribution = true
    };

    /// <summary>
    /// Low block: sit deep and very compact, hardly press, take no risks, and clear the ball long when it
    /// arrives. It is the mirror of <see cref="HighPressGegenpress"/> on every defensive axis, and it is
    /// deliberately deeper and more passive than <see cref="DirectCounterattack"/> (12 % line height against
    /// 28 %, minimal press and counter-press windows, lowest risk tolerance): a low block defends its box,
    /// a counter-attacking side defends the middle third and breaks. Its directness stays below the
    /// counter-attack transition threshold, so winning the ball settles the side into its shape rather than
    /// launching a counter — it still clears long (a forward ball is worth slightly more). The standoff is
    /// looser than neutral: a deep block defends space, not men.
    /// </summary>
    public static TeamTacticalProfile LowBlock => new()
    {
        Name = "Low Block",
        Directness01 = 0.60f,
        Tempo01 = 0.38f,
        AttackingWidth01 = 0.42f,
        DefensiveLineHeight01 = 0.12f,
        Compactness01 = 0.95f,
        PressingIntensity01 = 0.15f,
        RiskTolerance01 = 0.22f,
        CounterPressDurationSeconds = 0.8f,
        PositionalFreedom01 = 0.28f,
        ShortGoalkeeperDistribution = false,
        ManOrientation01 = 0.35f
    };

    /// <summary>
    /// Man-oriented press: press hard <i>and</i> pick up opponents man-for-man, which the derived zone/man
    /// mix cannot express — at this pressing and compactness a zonal side marks two, this side marks three
    /// and stands 0.36 m tighter to each of them (A9.1's <see cref="ManOrientation01"/>).
    /// </summary>
    public static TeamTacticalProfile ManOriented => new()
    {
        Name = "Man-Oriented Press",
        Directness01 = 0.55f,
        Tempo01 = 0.62f,
        AttackingWidth01 = 0.58f,
        DefensiveLineHeight01 = 0.62f,
        Compactness01 = 0.68f,
        PressingIntensity01 = 0.85f,
        RiskTolerance01 = 0.55f,
        CounterPressDurationSeconds = 4.5f,
        PositionalFreedom01 = 0.45f,
        ShortGoalkeeperDistribution = true,
        ManOrientation01 = 0.90f
    };
}

public sealed class PreMatchConfig
{
    public ulong Seed { get; init; } = 20260818UL;
    public int PlayersPerTeam { get; init; } = 11;
    public float HalfDurationSeconds { get; init; } = 2700.0f;
    public int? DesignatedHumanPlayerId { get; init; } = null;
    public TeamTacticalProfile HomeProfile { get; init; } = TeamTacticalProfile.PossessionControl;
    public TeamTacticalProfile AwayProfile { get; init; } = TeamTacticalProfile.DirectCounterattack;

    /// <summary>
    /// W5 additive hook: an explicit home lineup supplied by an external world (the living-world career
    /// bridge). When <c>null</c> the engine generates its squad exactly as it always has. When set it must
    /// hold exactly <see cref="PlayersPerTeam"/> specs, one per shirt 1..PlayersPerTeam; the engine still
    /// derives the formation slot from the shirt number, so positions and duties are unchanged and only the
    /// player identities (attributes, tendencies, archetype, starting stamina) differ.
    /// </summary>
    public IReadOnlyList<MatchPlayerSpec>? HomeLineup { get; init; } = null;

    /// <summary>W5 additive hook: the explicit away lineup; see <see cref="HomeLineup"/>.</summary>
    public IReadOnlyList<MatchPlayerSpec>? AwayLineup { get; init; } = null;

    /// <summary>
    /// AI runtime settings for this match. The default reproduces the behaviour that preceded the
    /// settings object, so an existing caller that does not mention it keeps its exact behaviour.
    /// </summary>
    public AiRuntimeConfig Ai { get; init; } = AiRuntimeConfig.Default;

    /// <summary>
    /// Controls whether stoppages and goals play out real-time aftermath and jog-to-position phases
    /// (<see cref="StoppageTransitionMode.RealTimeSkippable"/>, default) or snap straight into
    /// <see cref="StoppageSubPhase.Ready"/> (<see cref="StoppageTransitionMode.InstantReady"/>) for
    /// unit tests and high-speed headless soak sweeps (Stage SP1).
    /// </summary>
    public StoppageTransitionMode StoppageTransitionMode { get; init; } = StoppageTransitionMode.RealTimeSkippable;

    /// <summary>
    /// Controls automatic set-piece taker designation for a locked human player (Stage SP3).
    /// Neutral default (<see cref="HumanSetPiecePreference.RoleAppropriate"/>) uses normal specialist selection.
    /// </summary>
    public HumanSetPiecePreference HumanSetPiecePreference { get; init; } = HumanSetPiecePreference.RoleAppropriate;
}

/// <summary>
/// W5 additive hook: one externally supplied player identity for a match squad (the living-world career
/// bridge). Every member is optional and neutral by default, so a spec that only states attributes keeps the
/// engine's own role, archetype, tendency and stamina behaviour for that shirt.
///
/// <para><b>Why a separate type instead of extending FootballerState.</b> <c>FootballerState</c> is mutable
/// authoritative match state; a spec is a request. The engine validates every spec with
/// <see cref="SimulationConfigValidation"/> before building the squad, and a run whose config has no lineups
/// never constructs a spec at all — the pre-W5 code path is bit-for-bit unchanged.</para>
/// </summary>
/// <param name="Name">Display name for the bridge/HUD (the engine itself has no name field; may be empty).</param>
/// <param name="ShirtNumber">Optional shirt number 1..PlayersPerTeam; must match the spec's list position when stated.</param>
/// <param name="Role">Optional role; when null the engine keeps the formation role for the shirt.</param>
/// <param name="Archetype">Optional archetype preference (None = neutral).</param>
/// <param name="Attributes">Optional attributes; when null the engine's generated attributes are kept.</param>
/// <param name="Tendencies">
/// Optional tendencies. When null the engine derives them from the role and archetype exactly as it does for
/// a generated squad (so a bridge only has to supply tendencies when it has a better statement than the role).
/// </param>
/// <param name="InitialStamina01">Starting stamina/freshness, 0..1 (default fully fresh).</param>
/// <param name="PreferredFoot">Optional strong foot; when null the generated foot is kept.</param>
/// <param name="IsHuman">True when this player spec should bind the locked human controller upon entering the pitch (Stage C5).</param>
/// <param name="ExternalId">Optional external world player id carried through to <see cref="MatchPlayerPerformance"/> and <see cref="MatchSubstitutionEvent"/>.</param>
public sealed record MatchPlayerSpec(
    string Name = "",
    int? ShirtNumber = null,
    TacticalRole? Role = null,
    PlayerArchetype Archetype = PlayerArchetype.None,
    PlayerAttributes? Attributes = null,
    PlayerTendencies? Tendencies = null,
    float InitialStamina01 = 1.0f,
    Footedness? PreferredFoot = null,
    bool IsHuman = false,
    int? ExternalId = null);

public readonly record struct RecordedTickCommands(int Tick, Dictionary<int, FootballerCommand> CommandsByPlayer);
