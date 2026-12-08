# recon-players.md — exact API contract, Player layer + World Core

Read-only recon for the agent building `Career/CareerConfig.cs`, `Career/CareerSession.cs`,
`Career/SaveManager.cs`. Every signature below was read from source, not inferred. Line numbers are
`file:line` in the current working tree.

**Tree snapshot: 2026-11-27 ~17:55 (Europe/Volgograd).** The W1 player layer is committed and gate-tested.
The working tree additionally contains **uncommitted W4 work-in-progress that was landing while this report
was written** — six modified files plus the new `src/FootballSim.World/Career/` directory (with
`CareerConfig.cs` already present). Those additions are collected in **§1.12** and marked
"in flight/uncommitted"; `git diff` before relying on their exact lines. Nothing in this report was
modified by me except this file.

Sources (all in namespace `FootballSim.World.*` unless noted):

| file | namespace |
| :--- | :--- |
| `src/FootballSim.World/Players/PlayerProfile.cs` | `FootballSim.World.Players` |
| `src/FootballSim.World/Players/PlayerGenerator.cs` | `FootballSim.World.Players` |
| `src/FootballSim.World/Players/GrowthEngine.cs` | `FootballSim.World.Players` |
| `src/FootballSim.World/Players/CoachReportGenerator.cs` | `FootballSim.World.Players` |
| `src/FootballSim.World/Players/IdentityEvaluator.cs` | `FootballSim.World.Players` |
| `src/FootballSim.World/Players/AttributeDefinitions.cs` | `FootballSim.World.Players` |
| `src/FootballSim.World/Core/WorldIds.cs` | `FootballSim.World.Core` |
| `src/FootballSim.World/Core/WorldRng.cs` | `FootballSim.World.Core` |
| `src/FootballSim.World/Core/WorldCalendar.cs` | `FootballSim.World.Core` |
| adjacent (needed by `WorldPlayer`): `World/Contract.cs`, `World/WorldState.cs`, `World/Club.cs` | `FootballSim.World.World` |
| match-engine types the bridges use: `src/FootballSim/CorePrimitives.cs` | `FootballSim.Core` |

There is no `CareerSession`/`SaveManager` yet (only the uncommitted `Career/CareerConfig.cs`); the W4 types
in `docs/WORLD_CAREER_PLAN.md` are the target. The player-layer APIs in §1.1–§1.11 are committed and
gate-tested (W1 done); §1.12 lists what exists in the working tree but is not committed yet.

---

## 1. Exact type contracts

### 1.1 `Players/AttributeDefinitions.cs`

```csharp
public enum AttributeId : int              // AttributeDefinitions.cs:11 — ordinals ARE the save format
{
    TopSpeed = 0, Acceleration = 1, NaturalReach = 2,            // Innate (3)
    Strength = 3, Stamina = 4, Agility = 5, Balance = 6,         // BodyTrainable (4)
    Passing = 7, Finishing = 8, ShotPower = 9, FirstTouch = 10,
    Dribbling = 11, Tackling = 12, Vision = 13, Composure = 14,
    Positioning = 15, OffTheBall = 16, Goalkeeping = 17          // SkillAndMind (11, incl. GK)
}

public enum AttributeCategory : int        // AttributeDefinitions.cs:56
{ Innate = 0, BodyTrainable = 1, SkillAndMind = 2 }

public readonly record struct LatentWeights(   // AttributeDefinitions.cs:74
    float Athleticism, float Technical, float Mental, float Goalkeeping)
{
    public static LatentWeights Of(float athleticism, float technical, float mental, float goalkeeping = 0f);
    public float Sum { get; }                                    // = all four weights
    public float Blend(in LatentAptitudes aptitudes);            // CSV of the 4 x weights
}

public sealed record AttributeDefinition(      // AttributeDefinitions.cs:110 — positional, all { get; init; }
    AttributeId Id, string Label, string ShortLabel, AttributeCategory Category,
    float PlasticityMin, float PlasticityMax, int PeakAgeMin, int PeakAgeMax,
    int DeclineOnsetAge, LatentWeights Weights, float CeilingNoiseStdDev)
{
    public bool IsBodyFrameRoll { get; }      // == (Id == AttributeId.NaturalReach)
    public float PlasticityMid { get; }       // (PlasticityMin + PlasticityMax) * 0.5f
}

public static class AttributeMetadata          // AttributeDefinitions.cs:140
{
    public const int   Count = 18;                                  // :143
    public const float MinimumValue = 1f;                           // :155 hard floor of Current AND Ceiling
    public const float MinimumCeiling = 20f;                        // :158 floor of a *rolled* ceiling
    public const float MaximumCeiling = 99f;                        // :161
    public const float MinimumPlasticity = 0.05f;                   // :164
    public const float MaximumPlasticity = 1.00f;                   // :167
    public const float NaturalReachPopulationMean = 58f;            // :146
    public const float NaturalReachPopulationStdDev = 11.6f;        // :149
    public const float NaturalReachAthleticismWeight = 0.25f;       // :152

    public static IReadOnlyList<AttributeId> All { get; }           // :210 roster order, 18
    public static IReadOnlyList<AttributeDefinition> AllDefinitions { get; }  // :234 roster order, 18
    public static IReadOnlyList<AttributeId> OfCategory(AttributeCategory category);  // :220 roster order
    public static AttributeDefinition Get(AttributeId id);          // :231 definitions[(int)id]
    public static bool IsValidValue(float value);                   // :238 value in [1,100]
}
```

Per-attribute table (used to derive ceilings; `AttributeDefinition` rows at `AttributeDefinitions.cs:169-207`):
`TopSpeed 0.85A+0.15M σ6`, `Acceleration 0.85A+0.15M σ6`, `NaturalReach` body-frame roll (special-cased),
`Strength/Stamina/Agility/Balance 0.70A+0.15T+0.15M σ6`, `ShotPower 0.50T+0.50A σ6`,
`Tackling 0.20A+0.45T+0.35M σ6`, `Passing/Finishing/FirstTouch/Dribbling 0.75T+0.25M σ6`,
`Vision/Composure/Positioning/OffTheBall 0.75M+0.25T σ6`, `Goalkeeping 0.80GK+0.20M σ6`.
Plasticity bands per row are public (`PlasticityMin`/`Max`).

### 1.2 `Players/PlayerProfile.cs`

```csharp
public struct PlayerAttributeState           // PlayerProfile.cs:15 — mutable struct, PRIVATE fields
{
    public PlayerAttributeState(float current, float ceiling, float plasticity);  // :22
    public float Current { get; set; }       // :33  clamps to [MinimumValue, max(MinimumValue, ceiling)]
    public float Ceiling { get; set; }       // :41  clamps to [MinimumValue, MaximumCeiling=99]; pulls Current down
    public float Plasticity { get; set; }    // :52  clamps to [0.05, 1.00]
    public float Gap { get; }                // :60  ceiling - current (may be negative after age/injury cap cut)
    public bool  IsValid { get; }            // :63  current in [1,100], ceiling in [1,99], plasticity in [.05,1]
    public override string ToString();       // :68  "62.0/78.0 (p0.12)"
}
// WARNING: default(PlayerAttributeState) has Current=Ceiling=Plasticity=0 and IsValid==false.
// Only the ctor / property setters enforce the invariants; PlayerAttributeSet's indexer setter does NOT.

public sealed class PlayerAttributeSet       // PlayerProfile.cs:75
{
    public PlayerAttributeSet();                                    // :80  all 18 at (1, 1, 0.05)
    public PlayerAttributeSet(PlayerAttributeState[] states);       // :93  throws if states.Length != 18; clones
    public PlayerAttributeState this[AttributeId id] { get; set; }  // :106 no clamping on set
    public float Current(AttributeId id);                           // :113
    public float Ceiling(AttributeId id);                           // :116
    public float Plasticity(AttributeId id);                        // :119
    public float Gap(AttributeId id);                               // :122
    public void  SetCurrent(AttributeId id, float value);           // :125 clamped via state setter
    public float AdjustCurrent(AttributeId id, float delta);        // :128 returns actual applied delta
    public void  SetCeiling(AttributeId id, float value);           // :137 clamped; Current follows down
    public float AdjustCeiling(AttributeId id, float delta);        // :140 returns actual applied delta
    public float MeanCurrent();                                     // :149
    public float MeanCurrent(AttributeCategory category);           // :157
    public float MeanGap(AttributeCategory category);               // :171
    public void  CopyFrom(PlayerAttributeSet other);                // :185 throws on null
    public PlayerAttributeSet Clone();                              // :192 deep copy (new array)
    public bool  IsValid();                                         // :195 every state valid
    public float[] CurrentValues();                                 // :205 new float[18], indexed by AttributeId
}

public readonly record struct LatentAptitudes(   // PlayerProfile.cs:217
    float Athleticism, float Technical, float Mental, float Goalkeeping)
{
    public static LatentAptitudes Neutral { get; }   // new(50,50,50,50)
    public LatentAptitudes Clamped();                // each clamped [0,100]
    public float OutfieldMean { get; }               // (Athleticism+Technical+Mental)/3f
}

public readonly record struct PersonalityTraits( // PlayerProfile.cs:241
    float Resilience, float WorkEthic, float Creativity, float Discipline)
{
    public static PersonalityTraits Neutral { get; } // new(50,50,50,50)
    public PersonalityTraits Clamped();              // each clamped [0,100]
}

public enum BackstoryKind : int              // PlayerProfile.cs:262
{
    EliteAcademy = 0,        // +2% innate/+3% body/+10% skill realization, visibility x1.45,
                             // Personality: Res -15, Work +5, Crea +3, Disc +8,
                             // Current tilts: Passing/Finishing/FirstTouch/Dribbling +5, Positioning +3
    RegionalAcademy = 1,     // +1%/+2%/+5%, vis x1.15, Res+3 Work+3,
                             // tilts: Passing/Finishing/FirstTouch/Dribbling/Vision/Composure/Positioning/OffTheBall +2
    LocalClubYouth = 2,      // 0/0/0, vis x0.75, Res+5 Work+8, tilt: Stamina +2
    StreetFootball = 3,      // 0/-2%/-3%, vis x0.60, Res+18 Crea+15 Disc-12,
                             // tilts: Dribbling +5, FirstTouch +5, Positioning -5
    MultisportLateStarter = 4// +1%/+4%/-6%, vis x0.70, Res+10 Work+14,
                             // tilts: Stamina +4, Strength +4, Passing -6, FirstTouch -6
}   // backstory NEVER changes a ceiling or a plasticity (gate-tested)

public enum InjuryKind : int                 // PlayerProfile.cs:281
{ None = 0, HamstringTear = 1, KneeLigament = 2, AnkleLigament = 3, GroinStrain = 4,
  CalfStrain = 5, Concussion = 6, FootFracture = 7, BackInjury = 8, Illness = 9 }

public enum InjurySeverity : int             // PlayerProfile.cs:296
{ None = 0, Knock = 1, Minor = 2, Moderate = 3, Severe = 4, SeasonEnding = 5, CareerThreatening = 6 }

public sealed class InjuryState               // PlayerProfile.cs:311 — NO public setters, only methods
{
    public InjuryKind     Kind { get; private set; }              // :314
    public InjurySeverity Severity { get; private set; }          // :317
    public int  WeeksOutRemaining { get; private set; }           // :320
    public int  TotalWeeksOut { get; private set; }               // :323
    public int  PermanentDamageApplied { get; private set; }      // :326
    public bool IsInjured { get; }                                // :329 WeeksOutRemaining > 0
    public void Begin(InjuryKind kind, InjurySeverity severity, int weeksOut); // :332 throws (see §3)
    public bool AdvanceWeek();                                    // :347 one-week countdown, Clear() at 0, returns !IsInjured
    public void MarkPermanentDamageApplied();                     // :355 ledger++, caller-guarded one-shot
    public void Clear();                                          // :358 resets all five to None/0
    // W4 save/load (uncommitted, in flight — §1.12): the only way to restore a partially served injury.
    public void Restore(InjuryKind kind, InjurySeverity severity, int weeksOutRemaining,
                        int totalWeeksOut, int permanentDamageApplied); // :378 validates first (see §3)
}

public enum TrainingFocus : int               // PlayerProfile.cs:410 (GrowthEngine.FocusMultiplier at GrowthEngine.cs:591)
{
    Balanced = 0,                 // all x1.00
    StrengthAndPower = 1,         // Strength 1.60, Balance 1.20; if Strength>72 Agility -0.04/wk; if Strength>78 TopSpeed ceiling -0.015/wk
    EnduranceAndEngine = 2,       // Stamina 1.60, Strength 0.70
    AgilityAndQuickness = 3,      // Agility 1.60, Balance 1.20; if Strength>70 Strength -0.03/wk
    FinishingAndShooting = 4,     // Finishing 1.60, ShotPower 1.20
    PassingAndVision = 5,         // Passing 1.60, Vision 1.20
    BallControlAndDribbling = 6,  // Dribbling 1.60, FirstTouch 1.20
    DefendingAndPositioning = 7,  // Tackling 1.60, Positioning 1.20
    Goalkeeping = 8,              // Goalkeeping 1.60, Positioning 1.10, Composure 1.10
    RecoveryAndLight = 9          // all x0.20; condition +0.10, sharpness +0.03
}

public readonly record struct MatchAppearance(   // PlayerProfile.cs:448
    int Season, int Week, int Minutes, float Rating);   // Rating claimed 4.0..10.0 (not validated here)

public sealed class RecentForm                 // PlayerProfile.cs:454
{
    public const int MaxAppearances = 20;      // :457
    public IReadOnlyList<MatchAppearance> Appearances { get; }     // :462 oldest first
    public void Record(in MatchAppearance appearance);             // :465 appends, drops oldest past 20
    public float AverageRating(int lastN = 8);                     // :472 0 when empty; lastN<=0 throws
    public int   TotalMinutes(int lastN = 8);                      // :484 lastN<=0 throws
    public bool  HasSustainedMinutes(int lastN = 8, int minimumMinutes = 60); // :494 false if fewer than lastN
    public float Form01(int lastN = 8);                            // :506 (avgRating-4)/6 clamped 0..1; 0.5 when no data
    public void  Clear();                                          // :513
}

public sealed class PlayerTrendHistory          // PlayerProfile.cs:521
{
    public const int WindowWeeks = 12;         // :524
    public int Count { get; }                                       // :529 snapshots retained (max 13)
    public IReadOnlyList<float[]> Snapshots { get; }                // :532 oldest first; each = 18 Current values, AttributeId order
    public void Record(PlayerAttributeSet attributes);              // :535 appends CurrentValues(); keeps <= 13
    public float Delta(AttributeId id, int weeks = WindowWeeks, PlayerAttributeSet? current = null); // :546
    public void Clear();                                            // :560
    // W4 save/load (uncommitted, in flight — §1.12): bulk replace, clones, keeps newest 13.
    public void Restore(IReadOnlyList<float[]> snapshots);          // :570 throws on null/bad-length snapshot
}

public sealed class PlayerSeasonStats           // PlayerProfile.cs:597 — all mutable { get; set; }
{
    public int Season { get; set; }
    public int Appearances { get; set; }
    public int Starts { get; set; }
    public int SubstituteAppearances { get; set; }
    public int MinutesPlayed { get; set; }
    public int Goals { get; set; }
    public int Assists { get; set; }
    public int Shots { get; set; }
    public int PassesAttempted { get; set; }
    public int PassesCompleted { get; set; }
    public int Tackles { get; set; }
    public int Saves { get; set; }
    public int YellowCards { get; set; }
    public int RedCards { get; set; }
    public float RatingSum { get; set; }
    public float AverageRating { get; }                             // :620 RatingSum/Appearances, 0 when none
    public void Reset(int season);                                  // :623 sets Season, zeroes all counters
}

public sealed class WorldPlayer                 // PlayerProfile.cs:651 — THE single mutable player entity
{
    public const int   MinimumAge = 14;                             // :654
    public const int   MaximumAge = 45;                             // :657
    public const float MaxCareerCeilingNudge = 8f;                  // :660 lifetime cap per attribute

    public WorldPlayer(                                             // :666 throws, see §3
        PlayerId id, string firstName, string lastName, int age, int birthWeek,
        Footedness preferredFoot, float weakFoot01, PlayerAttributeSet attributes,
        LatentAptitudes latent, PersonalityTraits personality, BackstoryKind backstory);

    // ---- immutable identity (get only, no init) ----
    public PlayerId    Id { get; }                                   // :702
    public string      FirstName { get; }                            // :705
    public string      LastName { get; }                             // :708
    public string      DisplayName { get; }                          // :711 "First Last" / last / first
    public int         BirthWeek { get; }                            // :722 validated 1..52 at ctor
    public Footedness  PreferredFoot { get; }                        // :725
    public float       WeakFoot01 { get; }                           // :728 clamped 0..1 at ctor
    public PlayerAttributeSet Attributes { get; }                    // :731 mutable object (18 states)
    public BackstoryKind Backstory { get; }                          // :740

    // ---- mutable state ----
    public int Age { get; set; }                                     // :715 clamps [14,45]
    public LatentAptitudes   Latent { get; set; }                    // :734 NO clamping after ctor
    public PersonalityTraits Personality { get; set; }               // :737 NO clamping after ctor
    public InjuryState  Injury { get; }                              // :743 same instance for lifetime
    public PlayerContract Contract { get; }                          // :750 same instance for lifetime
    public ClubId ClubId { get; set; }                               // :753 None = free agent
    public int SuspensionWeeksRemaining { get; set; }                // :756 no clamp
    public float Condition01  { get; set; }                          // :759 clamps 0..1, default 1f
    public float MatchSharpness01 { get; set; }                      // :768 clamps 0..1, default 0.6f
    public float Form01 { get; set; }                                // :777 clamps 0..1, default 0.5f
    public float Visibility01 { get; set; }                          // :786 clamps 0..1, default 0.3f
    public TrainingFocus TrainingFocus { get; set; } = TrainingFocus.Balanced;  // :795 NOT enum-validated
    public RecentForm Form { get; }                                  // :798
    public PlayerTrendHistory Trends { get; }                        // :801
    public PlayerSeasonStats CurrentSeason { get; }                  // :804
    public List<PlayerSeasonStats> SeasonHistory { get; } = new();    // :807 public mutable List, oldest first
    public bool IsRetired { get; set; }                              // :810

    // ---- computed ----
    public bool IsFreeAgent { get; }                                 // :813 !ClubId.IsValid
    public bool IsAvailableForSelection { get; }                     // :816 !IsRetired && !Injury.IsInjured && Suspension==0
    public float CeilingNudgeApplied(AttributeId id);                // :820 lifetime nudge ledger (private float[18])
    public float AvailableCeilingNudge(AttributeId id);              // :826 max(0, 8 - applied)
    public void  RecordCeilingNudge(AttributeId id, float amount);   // :830 adds min(amount, available); ignores <=0
    public bool  HasPlayedThisWeek(int minimumMinutes = 1);          // :837 Form.Appearances.Count>0 && last.Minutes>=
    public override string ToString();                               // :841 "Name (#17, 19)"
}
```

`WorldPlayer`'s only mutable state with no property setter is `float[] _ceilingNudges` (:662): only
`RecordCeilingNudge` writes it. `int _age` (:663) is exposed by the clamped `Age` setter.

### 1.3 `Players/PlayerGenerator.cs` — `public static class PlayerGenerator` (:29)

```csharp
public static WorldPlayer GenerateAuthentic(               // PlayerGenerator.cs:141
    ulong seed, int age, BackstoryKind backstory,
    bool preferGoalkeeper = false, PlayerId id = default,
    string firstName = "", string lastName = "",
    Footedness? preferredFootOverride = null);             // :149 — in-flight W4 (§1.12); foot is still rolled first
// age must be 15..38; backstory must be Enum.IsDefined; seed only source of randomness.

public static WorldPlayer GenerateCustom(                  // :184
    ulong seed, int age, LatentAptitudes customAptitudes, BackstoryKind backstory,
    bool preferGoalkeeper = false, PlayerId id = default,
    string firstName = "", string lastName = "",
    Footedness? preferredFootOverride = null);             // :193 — in-flight W4 (§1.12)
// identical pipeline but zero draws before the ceilings: ceilings = f(customAptitudes.Clamped(), seed).

public static WorldPlayer GenerateNpcForTier(              // :222
    ulong seed, int tier, int age, TacticalRole targetRole,
    PlayerId id = default, string firstName = "", string lastName = "");
// tier 1..6; age 15..38; only TacticalRole.Goalkeeper changes the latents; backstory auto-picked.
// NPC generation does NOT expose preferredFootOverride (passes null; :245).
```

No public constants, no other public members. Behaviour contract (doc comments near the top of the file):

- **Draw order is the save format**: `WorldRng.For(seed, WorldRandomStream.Talent)`, then
  (Authentic/NPC only) talent anchor, latent aptitudes; then 18 ceilings in `AttributeId` order; 18
  plasticities in `AttributeId` order; footedness/weak foot/birth week; personality (4 Gaussians); match
  sharpness. Custom skips the first two steps and consumes no draws for them. The W4 foot override is
  applied **after** the foot roll, so it changes no other generated value.
- Authentic anchor mixture (`RollAuthenticTalentAnchor`, :256): 55% N(48,8), 30% N(65,7), 12% N(78,6),
  3% N(89,4), clamp [25,97].
- NPC anchor (`RollNpcTalentAnchor`, :273): N(tierAnchor,7) with tier anchors `{1:80,2:70,3:62,4:54,5:46,6:38}`,
  +7% gem (+10..20), +7% bust (-8..15), clamp [25,97].
- Latents (`RollLatentAptitudes`, :295): anchor + N(0,9) per outfield aptitude, keeper GK aptitude N(0,6);
  outfield GK aptitude N(30,10) clamped [5,60]; all others clamped [20,98].
- Ceilings (`RollAttributes`, :386): `Weights.Blend(aptitudes) + N(0, definition.CeilingNoiseStdDev)`,
  clamp [20,99]; `NaturalReach` special-cased. Plasticities: `NextRange(PlasticityMin, PlasticityMax)`.
- Starting current (`ApplyStartingCurrent`, :437): `r(age)+backstoryOffset` (Innate 0.86@16→0.97@21, Body
  0.58@16→0.84@22, Skill 0.48@16→0.78@22; clamp 0.30..0.98), `current = ceiling*ratio + tilt`, keeper +4
  Goalkeeping and +2 Positioning, clamp [15, ceiling].
- Post-construction defaults written by `BuildPlayer` (:325): `Visibility01 = clamp(0.30*mult)`,
  `Condition01 = 1f`, `MatchSharpness01 = 0.55 + NextRange(0,0.15)` (so `[0.55,0.70)`), `Form01 = 0.5f`,
  `TrainingFocus = Balanced`, `ClubId = ClubId.None`, `CurrentSeason.Reset(0)` → **starting season is 0**.
- Generator does **not** allocate ids, pick names, assign a club, or set contract terms; the caller does
  (see §2). NPC backstory comes from a *separate* stream
  `WorldRng.For(seed, WorldRandomStream.WorldGeneration)` (private `PickNpcBackstory`) so it consumes zero
  Talent draws.

### 1.4 `Players/GrowthEngine.cs`

```csharp
public readonly record struct TrainingEnvironment(     // GrowthEngine.cs:15
    int Tier, float CoachingQuality01, int WeeklySessions)
{
    public static TrainingEnvironment ForTier(int tier);   // :23  tier1:(1,1.00,5) 2:(2,1.00,5) 3:(3,1.00,4)
                                                           //      4:(4,1.00,3) 5:(5,1.00,2) 6:(6,1.00,1)
                                                           //      else throws ArgumentOutOfRangeException
}

public readonly record struct GrowthWeekResult(        // GrowthEngine.cs:50
    float TrainingGain, float DeclineApplied, int AttributesImproved,
    int CeilingNudgesApplied, float ConditionDelta, float SharpnessDelta);

public static class GrowthEngine                       // GrowthEngine.cs:77
{
    public const float SkillAndMindBaseGain = 0.10f;    // :88
    public const float BodyTrainableBaseGain = 0.09f;   // :91
    public const float InnateBaseGain = 0.02f;          // :94

    public static GrowthWeekResult AdvanceWeek(         // :216
        WorldPlayer player,
        in TrainingEnvironment environment,
        TrainingFocus focus,
        int matchMinutesThisWeek,          // 0..180
        float averageMatchRatingThisWeek,  // 0..10; 0 allowed only when minutes == 0; must be >= 4 when minutes > 0
        WorldRng rng);                     // world code passes world.Stream(WorldRandomStream.Growth)

    public static void ApplyPermanentInjuryDamage(WorldPlayer player, InjuryKind kind, WorldRng rng); // :450

    public static float AgeCurveMultiplier(int age, AttributeCategory category);  // :507
    public static float SoftCeilingFactor(float gap);                             // :522 gap<=0→0 else clamp(gap/18, .08, 1)
    public static float WeeklyDeclinePerWeek(int age, AttributeId attribute);     // :536 points/week, >= 0
}
```

`AdvanceWeek` mutation contract (read from `:216-437`; doc `:72-75`):
1. Training gain per attribute in `AttributeId` order (skips capped / no-age-band attributes, so the jitter
   draw is conditional on player state), multiplier chain
   `BaseGain * SoftCeilingFactor(gap) * AgeCurve * FocusMultiplier * (TierTrainingFactors[Tier]*CoachingQuality01)
   * (0.80 + WorkEthic/250) * matchMinutesMultiplier(SkillAndMind only) * jitter[0.85,1.15)`,
   ×0.85 if poor rating (≤5.5 with minutes), ×0.25 if injured.
   `TierTrainingFactors = {0, 1.10, 1.00, 0.90, 0.75, 0.60, 0.45}` (`:187`). **`WeeklySessions` is validated
   but never used in the gain formula.**
2. Body trade-off drags (only `StrengthAndPower` / `AgilityAndQuickness`).
3. Age decline (`WeeklyDeclinePerWeek`).
4. Physical ceiling aging: past 29, every non-SkillAndMind ceiling −min(0.004+0.002*(age−29), 0.03)/wk.
5. Performance burst: minutes≥60 and rating≥7.5 → skill current += 0.05*(rating−7.5)*N-range[0.7,1.2);
   else if poor, resilience check `rng.NextFloat() < 1 - Resilience/100` → condition −0.05, form −0.02.
6. Skill ceiling nudges: if `Form.AverageRating(8) >= 7.6` and `HasSustainedMinutes(8,60)`, up to 2 nudges
   (+0.3..1.0) on SkillAndMind attributes within 4 points of their ceiling, capped by `AvailableCeilingNudge`.
7. Condition: injured +0.10; else +0.18 − 0.30*(minutes/90); RecoveryAndLight +0.10.
8. Sharpness: 0 min −0.06; ≤14 −0.03; ≤59 +0.04; else +0.10; RecoveryAndLight +0.03.
9. `player.Trends.Record(attributes)` — exactly one snapshot per call.
10. If `player.Form.Appearances.Count > 0`: `player.Form01 = player.Form.Form01(8)`.
11. Returns measured deltas; `AttributesImproved` is a net end-of-week count.

It never records an appearance and never ticks an injury: those are the caller's job (`Form.Record`,
`Injury.AdvanceWeek`). It also does **not** read `player.TrainingFocus` — the `focus` argument is authoritative.

`ApplyPermanentInjuryDamage` (`:450-496`): no-op for `None/Concussion/Illness/GroinStrain/CalfStrain`; no-op
if `player.Injury.PermanentDamageApplied > 0`; otherwise shaves ceilings (KneeLigament: TopSpeed 3–6,
Acceleration 2.5–5, Agility 2–4; HamstringTear: TopSpeed 1.5–3.5, Acceleration 1.5–3; AnkleLigament:
Agility 1.5–3.5, Balance 1–2.5; FootFracture: Acceleration 1.5–3, Agility 1–2.5; BackInjury: Balance 1–2.5,
Strength 1–2) then `MarkPermanentDamageApplied()`. **Call `Injury.Begin()` first** (it resets the ledger).

### 1.5 `Players/IdentityEvaluator.cs` — result types

```csharp
public enum WorldRole : int                  // IdentityEvaluator.cs:16 ordinals stable / tie-break order
{ Goalkeeper = 0, CenterBack = 1, FullBack = 2, DefensiveMidfielder = 3,
  CentralMidfielder = 4, AttackingMidfielder = 5, Winger = 6, Striker = 7 }

public readonly record struct RoleSuitability(WorldRole Role, float Score);   // :46 Score 0..100

public sealed record EmergentIdentity(       // :64 positional: get/init
    WorldRole PrimaryRole,
    IReadOnlyList<WorldRole> SecondaryRoles,          // descending score order
    IReadOnlyList<RoleSuitability> RoleSuitabilities, // all 8, descending score, ties by role ordinal
    IReadOnlyList<string> StyleTags,                  // 1..2, fixed rule order
    TacticalRole TacticalRole,                        // bridge
    PlayerArchetype Archetype,                        // bridge
    PlayerTendencies Tendencies)                      // bridge (9 floats, 0.02..0.98)
{
    public float PrimaryScore { get; }                // :74
    public bool  SuitedTo(WorldRole role, float within = 6f);  // :93
    public bool  Equals(EmergentIdentity? other);     // :113 structural over lists + 9 tendencies
    public override int GetHashCode();                // :146
}

public static class RoleSuitabilityWeights    // IdentityEvaluator.cs:199 — public transparent table
{
    public static IReadOnlyList<(WorldRole Role, IReadOnlyDictionary<AttributeId, float> Weights)> All { get; } // :208 role order
    public static IReadOnlyDictionary<AttributeId, float> For(WorldRole role);   // :213 throws on undefined role
    // internal static float[] Row(WorldRole role);   // :219 roster-order array (not public)
}

public static class IdentityEvaluator         // IdentityEvaluator.cs:374 — all pure/deterministic, no RNG
{
    public const float SecondaryWithinPoints = 6f;    // :377
    public const float SecondaryFraction = 0.85f;     // :380

    public static EmergentIdentity Evaluate(WorldPlayer player);                       // :444
    public static float Suitability(WorldPlayer player, WorldRole role);               // :489
    public static TacticalRole ToTacticalRole(WorldRole role);                         // :507 AM→CentralMidfielder
    public static PlayerArchetype ToArchetype(WorldRole primaryRole, IReadOnlyList<string> styleTags);            // :530
    public static PlayerArchetype ToArchetype(WorldRole primaryRole, IReadOnlyList<string> styleTags, WorldPlayer player); // :543
    public static PlayerTendencies BuildTendencies(WorldPlayer player, WorldRole primaryRole, PlayerArchetype archetype);  // :558
    public static IReadOnlyList<string> StyleTagsOf(WorldPlayer player);               // :597
}
```

Style-tag vocabulary (display strings, `:388-399`): `Speed Demon`, `Deep-Lying Playmaker`, `Poacher`,
`Box-to-Box Engine`, `Target Forward`, `Technical Dribbler`, `Ball-Winning Destroyer`,
`Composed Ball-Playing CB`, `Sweeper Keeper`, `Raw Amateur Prospect`, fallback `Balanced Profile` /
`Physical Presence`. Suitability = weighted mean of live currents (rows sum 1.00) + small personality tilt
(±0.03*(trait−50)), clamped 0..100. Bridge mapping to `TacticalRole`/`PlayerArchetype`/`PlayerTendencies`
is deterministic and clamped so `SimulationConfigValidation.ValidateTendencies` always passes.

### 1.6 `Players/CoachReportGenerator.cs` — report + Authentic fog-of-war view

```csharp
public sealed record CoachReport(              // CoachReportGenerator.cs:20 positional: get/init
    IReadOnlyList<string> Sentences,           // 3..5
    string Summary,                            // one fixed label
    float InnateGapEstimate,                   // noisy, clamped -20..100
    float BodyGapEstimate,
    float SkillGapEstimate,
    float ObservationNoise)                    // 9.0 - 6.5 * judgingAbility01
{
    public string Text { get; }                // :29 string.Join(" ", Sentences)
}

public static class CoachReportGenerator       // CoachReportGenerator.cs:44 — never prints a digit
{
    public const int   MinimumSentences = 3;                  // :47
    public const int   MaximumSentences = 5;                  // :50
    public const float MaximumObservationNoise = 9.0f;        // :56
    public const float MinimumObservationNoise = 2.5f;        // :62

    public static CoachReport Generate(WorldPlayer player, float judgingAbility01, WorldRng rng);  // :192
}
```

Draw order (`:40-42`): one Gaussian per category (Innate, BodyTrainable, SkillAndMind), then one template
pick per sentence (4 or 5 picks). `Summary` values: `Close to his peak`, `High-upside prospect`,
`Rough diamond`, `Long-term project`, `Limited upside`, `Steady squad option` (`:362-372`).

```csharp
public sealed record PublicAttributeView(      // CoachReportGenerator.cs:410
    AttributeId Id, string Label, AttributeCategory Category,
    int Current,          // rounded away-from-zero, clamped 1..99
    float Trend,          // 12-week trend from Trends.Delta
    string TrendArrow);   // "^" (> +0.4), "-", "v" (< -0.4)

public sealed record PublicAttributeGroup(     // :424
    AttributeCategory Category, string Label, IReadOnlyList<PublicAttributeView> Attributes);

public sealed record PlayerPublicView(         // :447 — THE fog-of-war DTO; no ceiling/plasticity/latent member anywhere
    PlayerId Id, string DisplayName, int Age, Footedness PreferredFoot,
    WorldRole PrimaryRole,
    IReadOnlyList<WorldRole> SecondaryRoles,
    IReadOnlyList<string> StyleTags,
    IReadOnlyList<RoleSuitability> RoleSuitabilities,
    IReadOnlyList<PublicAttributeGroup> AttributeGroups,   // 3 groups: Innate, Body-Trainable, Skill & Mind
    CoachReport CoachReport,
    float Condition01, float Form01, float Visibility01);

public static class PlayerPublicViewBuilder    // CoachReportGenerator.cs:467
{
    public const string InnateGroupLabel = "Innate";               // :470
    public const string BodyTrainableGroupLabel = "Body-Trainable";// :473
    public const string SkillAndMindGroupLabel = "Skill & Mind";   // :476
    public const float  RisingTrendThreshold = 0.4f;               // :479
    public const float  FallingTrendThreshold = -0.4f;             // :482

    public static PlayerPublicView Build(WorldPlayer player, float judgingAbility01, WorldRng rng); // :494
}
```

`Build` calls `CoachReportGenerator.Generate` first (consumes RNG: 3 Gaussians + 4/5 picks), then the
RNG-free `IdentityEvaluator.Evaluate`, then the 3 groups in roster order.

### 1.7 `Core/WorldIds.cs` — five identical one-based id record structs

```csharp
public readonly record struct PlayerId(int Value) : IComparable<PlayerId>    // WorldIds.cs:11
{
    public static PlayerId None { get; }        // == default (Value 0), never valid
    public bool IsValid { get; }                // Value > 0
    public int CompareTo(PlayerId other);       // Value order
    public override string ToString();          // "P17"
}
public readonly record struct ClubId(int Value) : IComparable<ClubId>        // :31  "C42"
public readonly record struct ManagerId(int Value) : IComparable<ManagerId>  // :51  "M3"
public readonly record struct LeagueId(int Value) : IComparable<LeagueId>    // :71  "L2"
public readonly record struct MatchId(int Value) : IComparable<MatchId>      // :92  "X2026"; + IsFixture => IsValid
```

Equality: compiler-generated record-struct equality over `Value` only (plus `IComparable<T>`).
`default(PlayerId)` == `PlayerId.None`; ids are never reused within a world (allocation lives on
`WorldState.AllocatePlayerId()`, `WorldState.cs:290`).

### 1.8 `Core/WorldRng.cs` — SplitMix64, 15 named streams, **no** Capture/Restore methods

```csharp
public enum WorldRandomStream : int          // WorldRng.cs:12
{
    Master = 0, WorldGeneration = 1, Talent = 2, Fixtures = 3, QuickSim = 4, Growth = 5,
    Scouting = 6, Transfers = 7, Contracts = 8, Injuries = 9, Regens = 10,
    Managers = 11, Cup = 12, Career = 13, Diagnostics = 14
}

public sealed class WorldRng                 // WorldRng.cs:75
{
    public WorldRng(ulong seed);             // :89  Seed = NonZero(seed) (0 → 0x9E3779B97F4A7C15)
    public ulong Seed { get; }               // :96  ctor seed; FORKS DERIVE FROM THIS
    public ulong State { get; set; }         // :103 current 64-bit state; setter maps 0 → golden-ratio constant
    public static ulong Derive(ulong rootSeed, WorldRandomStream stream);     // :113
    public static WorldRng For(ulong rootSeed, WorldRandomStream stream);     // :120
    public WorldRng Fork(ulong ordinal);                                      // :128 parent Seed only, state untouched
    public WorldRng Fork(WorldRandomStream stream, ulong ordinal);            // :140
    public uint NextUInt();                                                   // :147
    public int  NextInt(int minInclusive, int maxExclusive);                  // :160 rejection sampled; throws max<=min
    public float NextFloat();                                                 // :177 [0,1) 24-bit
    public double NextDouble();                                               // :180 [0,1) 53-bit
    public float NextRange(float min, float max);                             // :188 [min,max)
    public float NextGaussian(float mean = 0f, float stdDev = 1f);            // :195 Box-Muller, clamped ±8σ
    public bool NextBool(float probability = 0.5f);                           // :210 probability clamped [0,1]
    public int  NextIndex(int count);                                         // :218 throws count<=0
    public void Shuffle<T>(IList<T> list);                                    // :229 Fisher-Yates
    public T    Pick<T>(IReadOnlyList<T> list);                               // :243 throws on empty
}
```

**There is no `CaptureState`/`RestoreState` method.** Persistence is the `ulong State` property plus
`WorldState.CaptureRngStates()` / `RestoreRngStates()` (`WorldState.cs:259-286`) — see the seed gotcha in §6.

### 1.9 `Core/WorldCalendar.cs`

```csharp
public readonly record struct WorldDate : IComparable<WorldDate>   // WorldCalendar.cs:10
{
    public WorldDate(int season, int week);  // :16 throws: season<1, week outside 1..52
    public int Season { get; }               // :29 (get only — NOT init/set)
    public int Week { get; }                 // :32
    public bool IsValid { get; }             // :38 Season>=1 && Week in 1..52 (default(WorldDate) is S0W0 invalid)
    public int AbsoluteWeek { get; }         // :41 (Season-1)*52 + (Week-1)
    public static WorldDate Start { get; }   // :44 new(1,1)
    public int CompareTo(WorldDate other);   // :47 AbsoluteWeek order
    public override string ToString();       // :50 "S3 W07"
}

public enum SeasonPhase : int                // WorldCalendar.cs:58
{ PreSeason = 0, FirstHalfLeague = 1, WinterBreak = 2, SecondHalfLeague = 3, Playoffs = 4, OffSeason = 5 }

public static class WorldCalendar            // WorldCalendar.cs:83
{
    public const int WeeksPerSeason = 52;                 // :86
    public const int LeagueMatchdaysPerSeason = 34;       // :89
    public const int PreSeasonFirstWeek = 1;              // :92
    public const int PreSeasonLastWeek = 4;               // :95
    public const int LeagueFirstHalfFirstWeek = 5;        // :98
    public const int LeagueFirstHalfLastWeek = 21;        // :101
    public const int WinterBreakFirstWeek = 22;           // :104
    public const int WinterBreakLastWeek = 25;            // :107
    public const int LeagueSecondHalfFirstWeek = 26;      // :110
    public const int LeagueSecondHalfLastWeek = 42;       // :113
    public const int PlayoffFirstWeek = 43;               // :116
    public const int PlayoffLastWeek = 45;                // :119
    public const int OffSeasonFirstWeek = 46;             // :122
    public const int OffSeasonLastWeek = 52;              // :125

    public static SeasonPhase PhaseForWeek(int week);          // :129 throws outside 1..52
    public static bool IsTransferWindowOpen(int week);         // :146 weeks 1-4 and 22-25; no validation
    public static bool IsLeagueMatchWeek(int week);            // :151 weeks 5-21 and 26-42; no validation
    public static int  LeagueMatchdayForWeek(int week);        // :159 1..34 or 0; no validation
    public static WorldDate AddWeeks(WorldDate date, int weeks);// :174 rolls seasons; throws if before S1W1
    public static WorldDate NextWeek(WorldDate date);          // :187
    public static int WeeksBetween(WorldDate from, WorldDate to); // :192 signed
    public static int WeeksUntilSeasonEnd(WorldDate date);     // :195 52 - Week
}
```

### 1.10 Adjacent mutable types on the `WorldPlayer` graph (must be serialized too)

```csharp
public sealed class PlayerContract             // src/FootballSim.World/World/Contract.cs:10
{
    public int SignedSeason { get; set; }
    public int EndSeason { get; set; }
    public long WeeklyWage { get; set; }
    public bool IsOnLoan { get; set; }
    public ClubId ParentClubId { get; set; }
    public int LoanEndSeason { get; set; }
    public int  SeasonsRemaining(int currentSeason);  // :31 max(0, EndSeason-currentSeason+1)
    public bool ExpiresAfter(int season);            // :34 EndSeason <= season
    public bool LoanExpiresAfter(int season);        // :37 IsOnLoan && LoanEndSeason <= season
    public static PlayerContract Amateur(int season); // :40 all-zero wage, one season
}
// WorldPlayer.Contract is get-only but its six fields are public settable: mutate in place, never replace.
// A freshly constructed WorldPlayer gets `new PlayerContract()` = all zeros (EndSeason 0!).

public sealed record TransferRecord(             // World/Contract.cs:87
    int Season, int Week, PlayerId PlayerId, ClubId FromClubId, ClubId ToClubId,
    TransferKind Kind, long Fee)
{
    public bool ChangesClub { get; }             // :97  Kind is Permanent or Free
    public bool IsIncomingMove { get; }          // :100 == ChangesClub
}
public enum TransferKind : int                   // World/Contract.cs:52
{ Permanent=0, Free=1, Loan=2, YouthIntake=3, Released=4, Retirement=5, LoanReturn=6 }
```

```csharp
// World/WorldState.cs — registries + save-adjacent world state (relevant to CareerSession)
public sealed class PlayerRegistry             // :11
{
    public IReadOnlyList<WorldPlayer> All { get; }            // :17 stable registration order
    public int Count { get; }                                 // :20
    public WorldPlayer this[PlayerId id] { get; }             // :23 throws KeyNotFoundException
    public void Add(WorldPlayer player);                      // :29 throws: null, !Id.IsValid, duplicate id
    public bool TryGet(PlayerId id, out WorldPlayer? player); // :40
    public bool Contains(PlayerId id);                        // :43
    public IEnumerable<WorldPlayer> SquadOf(WorldClub club);  // :46
}
public sealed class ClubRegistry               // :57 — All (:63), Count (:66), indexer (:69), Add (:75),
                                               //       TryGet (:84), InTier(int) (:87)
public sealed class ManagerRegistry            // :99 — All, Count, indexer, Add, TryGet
public sealed class WorldState                 // :137
{
    public WorldState(WorldPack pack, ulong seed, WorldDate startDate);   // :147
    public WorldPack Pack { get; }        public CountryDef Country { get; }   // :159 / :162
    public ulong Seed { get; }            // :165 immutable, get-only
    public WorldDate Date { get; set; }   // :168
    public int Season { get; }  public int Week { get; }                // :171 / :174
    public PlayerRegistry Players { get; }  public ClubRegistry Clubs { get; }  public ManagerRegistry Managers { get; }
    public IReadOnlyList<WorldLeague> Leagues { get; }   public WorldCup Cup { get; }
    public IReadOnlyList<TransferRecord> TransferLog { get; }          // :196 append-only
    public void RecordTransfer(TransferRecord record);                 // :199
    public int  CountTransfers(TransferKind kind);                     // :206
    // ---- in-flight W4 (§1.12) ----
    public ISet<PlayerId> ExternallyManagedPlayers { get; } = new HashSet<PlayerId>(); // :223 NOT saved
    public bool IsExternallyManaged(PlayerId playerId);                // :227
    // ----
    public void AddLeague(WorldLeague league);                         // :231 ascending tier
    public WorldLeague LeagueForTier(int tier);                        // :240 throws KeyNotFoundException
    public WorldRng Stream(WorldRandomStream stream);                  // :250 created on first use from Seed
    public IReadOnlyDictionary<WorldRandomStream, ulong> CaptureRngStates();   // :259
    public void RestoreRngStates(IReadOnlyDictionary<WorldRandomStream, ulong> states); // :278 — LOSES Seed (§6)
    public PlayerId AllocatePlayerId();  public MatchId AllocateMatchId();  public ManagerId AllocateManagerId(); // :290/:293/:296
    public void RestoreIdCounters(int lastPlayerId, int lastMatchId, int lastManagerId);  // :299 keeps the max
    // ---- in-flight W4 (§1.12) ----
    public (int LastPlayerId, int LastMatchId, int LastManagerId) CaptureIdCounters();    // :312
    public void RestoreIdCountersExact(int lastPlayerId, int lastMatchId, int lastManagerId); // :324 throws if negative
}
```

`WorldClub` (`World/Club.cs`): `public int Tier { get; set; }` (:203), `IReadOnlyList<PlayerId> Squad`
(:218), `AddPlayer(PlayerId)` (:225), `SetManagerTrust(PlayerId,float)` (:239),
`public TrainingEnvironment TrainingEnvironment => new(Tier, Facilities.CoachingQuality01, Facilities.WeeklyTrainingSessions);`
(:221-222). So the Career layer gets a player's weekly environment directly from his club.

### 1.11 Match-engine types the W5 bridge will need (`FootballSim.Core`)

```csharp
public enum Footedness { Right, Left }                          // CorePrimitives.cs:1559 (no explicit values)
public enum TacticalRole { Goalkeeper, CenterBack, FullBack, DefensiveMidfielder,
    CentralMidfielder, Winger, Striker }                        // :829
public enum PlayerArchetype { None=0, Playmaker, BallWinner, InvertedFullBack,
    TouchlineWinger, InsideForward, TargetForward, SweeperKeeper }   // :851
public sealed class PlayerTendencies                            // :1612 — 9 get/init floats (0..1)
{ RiskTolerance01, DirectPassPreference01, ShootingAppetite01, DribblePreference01,
  PositionalDiscipline01, PressingAggression01, CrossPreference01, ScanAppetite01, SweepAggression01 }
public static class PlayerTendencyProfile                       // :1655
{ public static PlayerTendencies ForRole(TacticalRole role); public static PlayerTendencies For(TacticalRole, PlayerArchetype); }
public sealed class PreMatchConfig                               // :1917
{ public ulong Seed { get; init; } = 20260818UL; public int PlayersPerTeam { get; init; } = 11;
  public int? DesignatedHumanPlayerId { get; init; } = null;   // :1922 — match slot 1..2*PlayersPerTeam, NOT World PlayerId
  ... }
public static class SimulationConfigValidation                   // SimulationConfigValidation.cs
{ public static void ValidateTendencies(PlayerTendencies tendencies, string name = "tendencies"); } // :164
```

The world layer does **not** reference Godot; `FootballSim.World` references `FootballSim`.

### 1.12 In-flight W4 additions (**uncommitted** in the working tree at the snapshot — re-check `git diff`)

Another agent was landing the career/save layer while this report was written: these members exist in the
working tree but not in `HEAD`, so line numbers may move. They are the hooks `CareerSession`/`SaveManager`
should use instead of hand-rolling workarounds. At the snapshot `src/FootballSim.World/Career/` already
holds uncommitted `CareerConfig.cs`, `CareerHistory.cs`, `CareerInbox.cs`, `CareerMatchday.cs`,
`TrainingPlanner.cs` (no `CareerSession.cs`/`SaveManager.cs` yet); `CareerConfig` already drives the
Authentic/Custom split through `Mode`, `ResolveAptitudes()` and `PreferredFoot`.

```csharp
// Players/PlayerProfile.cs (uncommitted)
public void InjuryState.Restore(InjuryKind kind, InjurySeverity severity,
    int weeksOutRemaining, int totalWeeksOut, int permanentDamageApplied);   // :378
public void PlayerTrendHistory.Restore(IReadOnlyList<float[]> snapshots);     // :570

// Players/PlayerGenerator.cs (uncommitted): trailing optional parameter on the two career factories ONLY
public static WorldPlayer GenerateAuthentic(..., Footedness? preferredFootOverride = null); // :141
public static WorldPlayer GenerateCustom(..., Footedness? preferredFootOverride = null);    // :184

// World/WorldState.cs (uncommitted)
public ISet<PlayerId> ExternallyManagedPlayers { get; }        // :223 derivative career state, NOT in the world snapshot
public bool IsExternallyManaged(PlayerId playerId);            // :227
public (int LastPlayerId, int LastMatchId, int LastManagerId) CaptureIdCounters();  // :312
public void RestoreIdCountersExact(int lastPlayerId, int lastMatchId, int lastManagerId); // :324 throws if negative

// Simulation/WorldSeasonRunner.cs (uncommitted)
public sealed record ExternalMatchResult(MatchId FixtureId, QuickSimResult Result,
    SelectedLineup HomeLineup, SelectedLineup AwayLineup);      // :98
public sealed record WorldSeasonRunnerState(int FocusSeason,
    IReadOnlyList<PlayerId> TrainingFocusSetThisSeason,
    int InjuriesThisSeason, int YellowCardsThisSeason, int RedCardsThisSeason); // :113
public void QueueExternalResult(ExternalMatchResult external);  // :206 throws (see §3)
public bool HasExternalResult(MatchId fixtureId);               // :241
public int  ExternalResultCount => _externalResults.Count;    // :244
public void ClearExternalResults();                             // :247
public void MarkTrainingFocusManual(PlayerId playerId);         // :255 throws on !IsValid
public bool IsTrainingFocusManual(PlayerId playerId);           // :263
public WorldSeasonRunnerState CaptureState();                   // :266 focus ids sorted by Value
public void RestoreState(WorldSeasonRunnerState state);         // :286 clears week loads + queued external results

// Simulation/WorldEcosystem.cs (uncommitted)
public readonly record struct WorldEcosystemState(bool Initialized, int TransferLogCursor,
    int InjuriesRecoveredSinceRollover, int EmergencySequence);  // :82
public WorldEcosystemState CaptureState();                      // :234
public void RestoreState(WorldEcosystemState state);            // :241

// Simulation/SquadSelector.cs + Simulation/WorldQuickSim.cs (committed; quoted for ExternalMatchResult)
public sealed record SelectedLineup(ClubId ClubId, FormationKind Formation,
    IReadOnlyList<PlayerId> StartingXI, IReadOnlyList<WorldRole> StartingRoles,
    IReadOnlyList<PlayerId> Bench, IReadOnlyList<WorldRole> BenchRoles);   // SquadSelector.cs:16
public sealed record PlayerMatchLine(PlayerId PlayerId, int Minutes, int Goals, int Assists, int Shots,
    int ShotsOnTarget, int PassesAttempted, int PassesCompleted, int Tackles, int Saves,
    int YellowCards, int RedCards, float Rating, float EndingStamina01, float ConditionCost01); // WorldQuickSim.cs:50
```

Runner integration: `QueueExternalResult` validates the fixture (exists in the current season, unplayed) and
the clubs/lineups; `AdvanceWeek()` consumes the queued result in the fixture's normal week slot
(`WorldSeasonRunner.cs:385`/`:411`), so form/season stats/condition/suspensions/injuries/growth apply exactly
like a quick-sim result. The queue is **not** persisted (`RestoreState` clears it).

Deliberately **not** part of any save (derived career state): `WorldState.ExternallyManagedPlayers`, the
runner's manual-focus set, the queued external results. Re-register the human after load
(`world.ExternallyManagedPlayers.Add(humanId)`, `runner.MarkTrainingFocusManual(humanId)` when the human's
focus is frontend-owned).

`QuickSimResult` (`WorldQuickSim.cs:86-148`) is the payload `ExternalMatchResult` carries: `HomeClubId`,
`AwayClubId`, `HomeGoals`, `AwayGoals`, `WentToPenalties`, `HomePenaltyGoals`, `AwayPenaltyGoals`,
`Goals`/`Cards`/`Injuries`/`Substitutions` event lists, `HomePlayers`/`AwayPlayers` (`PlayerMatchLine`),
`HomeStats`/`AwayStats` (`QuickSimTeamStats`), `WinnerClubId`, `LineOf(PlayerId)`. It also exposes
`WorldQuickSim.Simulate(WorldState world, WorldClub home, WorldClub away, SelectedLineup homeLineup,
SelectedLineup awayLineup, WorldRng rng, bool knockout = false)`
(`WorldQuickSim.cs:298-305`) and `Simulate(WorldState, WorldFixture)` (`:466`) plus `EvaluateTeam` (`:491`).

---

## 2. Fresh-player creation end-to-end, and persistence

### 2.1 Canonical creation sequence (as used by world generation, `World/WorldGenerator.cs:361-396`)

1. `WorldState state = WorldGenerator.Generate(WorldPack pack, ulong seed)` or
   `Generate(WorldPack, WorldGenerationOptions)` (`WorldGenerator.cs:143`, `:157`; options:
   `Seed`, `StartingSeason`, `StartingWeek`, `PlayersPerClub`).
   Worldgen draws player seeds as `clubRng.Fork((ulong)slot).Seed` — a **seed**, not stream state — so each
   player's appearance is a pure function of that seed and the generation arguments.
2. `PlayerId id = state.AllocatePlayerId();` (one-based, never reused).
3. `WorldPlayer player = PlayerGenerator.GenerateNpcForTier(seed, tier, age, tacticalRole, id, first, last);`
   — for the *human career player* use
   `GenerateAuthentic(seed, age, backstory, preferGoalkeeper, id, first, last, preferredFootOverride)`
   (Authentic mode) or
   `GenerateCustom(seed, age, customAptitudes, backstory, preferGoalkeeper, id, first, last, preferredFootOverride)`
   (Custom mode; `preferredFootOverride` is the in-flight W4 parameter, §1.12 — pass `CareerConfig.PreferredFoot`).
   Both return a fully formed `WorldPlayer` (attributes/latents/personality/injury/form/trends/season
   stats/contract instance all present).
4. `player.ClubId = club.Id;` (or leave `ClubId.None` for a free-agent start).
5. `player.TrainingFocus = <focus>` (generator always sets `Balanced`).
6. Fill the fresh `player.Contract` fields (`= new PlayerContract()` is all zeros); helper:
   `PlayerContract.Amateur(season)` gives one season, zero wage. Mutate the existing instance, don't try to
   assign a new one (property is get-only).
7. `club.AddPlayer(player.Id);` → `world.Players.Add(player);` (registry order = iteration order) →
   `club.SetManagerTrust(player.Id, trust01)`.
8. Optional/visibility: `player.Visibility01` already set by backstory (`0.30 * multiplier`).
9. To make the career player's identity join a *pre-generated* world: do steps 2–7 after
   `WorldGenerator.Generate`; ids continue above the generated maximum because the counter is world-owned.

### 2.2 Every mutable field that must be serialized to reconstruct a `WorldPlayer` exactly

| group | state | restore path |
| :--- | :--- | :--- |
| identity (immutable) | `Id.Value:int`, `FirstName`, `LastName`, `BirthWeek:int`, `PreferredFoot:Footedness`, `WeakFoot01:float`, `Backstory:BackstoryKind` | ctor args |
| age | `Age:int` | ctor arg (clamped 14..45) |
| attributes | 18 × (`Current`, `Ceiling`, `Plasticity`) floats | ctor via `PlayerAttributeState[]` |
| hidden traits | `Latent` (4 floats), `Personality` (4 floats) | ctor args (clamped) |
| ceiling ledger | 18 × float `_ceilingNudges` | `player.RecordCeilingNudge(id, value)` per id (values ≤ 8 restore exactly) |
| injury | `Kind`, `Severity`, `WeeksOutRemaining`, `TotalWeeksOut`, `PermanentDamageApplied` | **`Injury.Restore(...)`** (§1.12, uncommitted) — or, on HEAD only: `Begin(total)` + `AdvanceWeek()` × (Total−Remaining) + `MarkPermanentDamageApplied()` × ledger |
| contract | `SignedSeason`, `EndSeason`, `WeeklyWage(long)`, `IsOnLoan`, `ParentClubId`, `LoanEndSeason` | field-by-field copy |
| club | `ClubId:ClubId` | setter |
| availability | `SuspensionWeeksRemaining:int`, `IsRetired:bool` | setters |
| weekly scalars | `Condition01`, `MatchSharpness01`, `Form01`, `Visibility01` : float | setters (clamped) |
| training | `TrainingFocus:TrainingFocus` | setter |
| form window | up to 20 × `MatchAppearance(int Season,int Week,int Minutes,float Rating)` | `Form.Record(...)` oldest→newest |
| trend window | up to 13 × `float[18]` (Current values only) | **`Trends.Restore(snapshots)`** (§1.12, uncommitted) — or per snapshot a temp `PlayerAttributeSet` + `Trends.Record(set)` |
| current season | `Season` + 13 int counters + `RatingSum:float` | `Reset(season)` then set fields |
| season history | list of `PlayerSeasonStats` (same 15 fields each) | add new objects, copy fields |
| club-side | `WorldClub.Squad` membership, `WorldClub` manager-trust value | `club.AddPlayer` / `SetManagerTrust` |

World-level state the Career layer also has to carry: `WorldState.Date`, `WorldState.Seed` (immutable),
the id counters (`CaptureIdCounters()` / `RestoreIdCountersExact(...)`, §1.12 — exact, because ids may have
been allocated for discarded entities; the HEAD `RestoreIdCounters` only raises the counters), per-stream
`WorldRng.State` map, `TransferLog`, plus the club/league/fixture/cup graph (out of scope here but
`WorldState` cannot be rebuilt without its `WorldPack` + `Seed`). Also capture/restore the systems' private
per-season state: `WorldSeasonRunner.CaptureState()`/`RestoreState()` and
`WorldEcosystem.CaptureState()`/`RestoreState()` (§1.12). Derived career state that is **not** saved and must
be re-registered after load: `WorldState.ExternallyManagedPlayers`, `runner.MarkTrainingFocusManual(id)`,
queued `ExternalMatchResult`s. A fresh world also needs `WorldEcosystem.EnsureInitialized()` once before its
first tick (opening contracts).

Restore order that survives all guards: build the attribute set → `new WorldPlayer(...)` → overwrite
post-ctor state (defaults after ctor: `Condition01=1`, `MatchSharpness01=0.6`, `Form01=0.5`,
`Visibility01=0.3`, `TrainingFocus=Balanced`, `ClubId=None`, injury clean, contract all zeros,
`CurrentSeason` all zero, `Form`/`Trends`/`SeasonHistory` empty) → injury → contract → scalars → form →
trends → season stats → nudges → register → restore world date/ids/rng → restore runner/ecosystem state →
re-register derived career state.

Float exactness matters: existing tests compare `BitConverter.SingleToInt32Bits(...)` for generated
players (`World/WorldGeneratorTests.cs:697-715`). `System.Text.Json`'s default float formatting is
shortest-round-trippable, so JSON save/load preserves the bits; do not round-trip through `decimal`/strings
with a fixed format.

---

## 3. Validation guards / clamping / exceptions the Career layer must respect

**Clamping (silent, no exception)**
- `PlayerAttributeState.Current` ∈ [1, max(1, ceiling)]; `.Ceiling` ∈ [1, 99] and pulls `Current` down;
  `.Plasticity` ∈ [0.05, 1.00].
- `WorldPlayer.Age` ∈ [14, 45]; `WeakFoot01` ∈ [0,1] (ctor only); `Condition01`/`MatchSharpness01`/`Form01`/
  `Visibility01` ∈ [0,1] on every set.
- `WorldPlayer` ctor clamps `Latent`/`Personality` via `.Clamped()`; after construction `Latent`/`Personality`
  setters do **not** clamp — clamp before assigning.
- `WorldRng.NextBool` clamps probability; `NextGaussian` clamps to mean ± 8σ; `WorldRng.State = 0` maps to the
  golden-ratio constant; `WorldRng(0)` likewise.

**Exceptions**
- `WorldPlayer` ctor: null attributes → `ArgumentNullException`; `!attributes.IsValid()` → `ArgumentException`;
  `birthWeek` outside 1..52 → `ArgumentOutOfRangeException`.
- `PlayerAttributeSet`: `ArgumentNullException` on null array / `CopyFrom(null)`; `ArgumentException` when
  `states.Length != 18`.
- `PlayerGenerator`: age outside 15..38 → `ArgumentOutOfRangeException`; tier outside 1..6 →
  `ArgumentOutOfRangeException`; undefined `BackstoryKind` (`Enum.IsDefined`) → `ArgumentOutOfRangeException`.
- `InjuryState.Begin`: `Kind==None`, `Severity==None`, `weeksOut<=0` → `ArgumentOutOfRangeException`;
  already injured → `InvalidOperationException`.
- `InjuryState.Restore` (§1.12): any of weeks/total/damage negative, or `weeksOutRemaining > totalWeeksOut` →
  `ArgumentOutOfRangeException`; with `weeksOutRemaining > 0` it also requires a real kind and severity
  (else `ArgumentOutOfRangeException`); `weeksOutRemaining == 0` restores a fit player and ignores kind.
- `PlayerTrendHistory.Restore` (§1.12): null list → `ArgumentNullException`; a null snapshot or one whose
  length ≠ `AttributeMetadata.Count` → `ArgumentException` (validated before mutating).
- `RecentForm.AverageRating/TotalMinutes/HasSustainedMinutes`: `lastN<=0` → `ArgumentOutOfRangeException`.
- `PlayerTrendHistory.Record(null)` → `ArgumentNullException`; `Delta(weeks<=0)` → `ArgumentOutOfRangeException`.
- `TrainingEnvironment.ForTier`: tier outside 1..6 → `ArgumentOutOfRangeException`.
- `GrowthEngine.AdvanceWeek`: null player/rng; environment invalid per `ForTier` + sessions 0..14 (else
  `ArgumentOutOfRangeException`) + `CoachingQuality01` finite and 0.70..1.30; undefined focus; minutes 0..180;
  rating finite 0..10; **minutes > 0 ⇒ rating ≥ 4.0**.
- `GrowthEngine.ApplyPermanentInjuryDamage`: null; undefined kind → `ArgumentOutOfRangeException`; repeats
  silently no-op.
- `GrowthEngine.AgeCurveMultiplier`/`WeeklyDeclinePerWeek`: undefined category/attribute →
  `ArgumentOutOfRangeException`.
- `IdentityEvaluator`: null player/tags; `ToTacticalRole`/`ToArchetype`/`Suitability`/`RoleSuitabilityWeights.For`
  reject undefined roles (`ArgumentOutOfRangeException`).
- `CoachReportGenerator.Generate`: null player/rng; `judgingAbility01` outside [0,1] or NaN →
  `ArgumentOutOfRangeException`. Report text and summary are digit-free by construction and test-asserted.
- `PlayerPublicViewBuilder.Build`: null player; judging range/rng validated through `Generate`.
- `WorldRng.NextInt(max<=min)`, `NextIndex(count<=0)` → `ArgumentOutOfRangeException`; `Pick(empty)` →
  `InvalidOperationException`; `Shuffle(null)`/`Pick(null)` → `ArgumentNullException`.
- `WorldDate` ctor: season<1, week outside 1..52 → `ArgumentOutOfRangeException`; `default(WorldDate)` exists
  but is invalid.
- `WorldCalendar.PhaseForWeek` outside 1..52 → `ArgumentOutOfRangeException`; `AddWeeks` before S1W1 →
  `ArgumentOutOfRangeException`. `IsTransferWindowOpen`/`IsLeagueMatchWeek`/`LeagueMatchdayForWeek` never
  throw (return false/0).
- `WorldState`: `PlayerRegistry.Add` throws on null/invalid id/duplicate id; `this[PlayerId]` throws
  `KeyNotFoundException`; `AddLeague` enforces ascending tier; `LeagueForTier` throws
  `KeyNotFoundException`.
- Save-file enum guards: the codebase uses `Enum.IsDefined` everywhere an enum could come from a save file —
  the Career layer should keep the same discipline for `BackstoryKind`, `TrainingFocus`, `InjuryKind`,
  `InjurySeverity`, `AttributeId`, `WorldRole`, `WorldRandomStream` (`WorldRandomStream` itself is not
  guarded by `WorldState.Stream`, which derives any value).
- W4 runner/harness additions (§1.12, uncommitted): `WorldSeasonRunner.QueueExternalResult` throws
  `InvalidOperationException` when the fixture is not in the current season or is already played, and
  `ArgumentException` when the result clubs or lineups do not match the fixture;
  `MarkTrainingFocusManual` throws `ArgumentOutOfRangeException` for an invalid id;
  `WorldState.RestoreIdCountersExact` throws `ArgumentOutOfRangeException` for any negative counter;
  `WorldSeasonRunner.RestoreState`/`WorldEcosystem.RestoreState` throw `ArgumentNullException` on null.

**Consistency rules that are not enforced but the Career layer must maintain**
- `PlayerTrendHistory.Snapshots` values are *Current* only — never try to restore ceilings from them.
- `RecentForm.Appearances` must be chronological; `HasSustainedMinutes` and `Delta` assume oldest-first.
- `GrowthEngine` expects this week's `MatchAppearance` already recorded (so its ceiling-nudge check sees the
  current week); it then rebuilds `Form01`.
- Injury recovery is the caller's: call `player.Injury.AdvanceWeek()` once per week (the season runner does
  it before fixtures, `WorldSeasonRunner.AdvancePlayerTicks`, :617), and `GrowthEngine` adds rehab-only
  training while injured.

---

## 4. Dictionaries / unordered collections and whether order matters

- `WorldState._streams` is `Dictionary<WorldRandomStream, WorldRng>` (`WorldState.cs:139`), but
  `CaptureRngStates()` returns a `Dictionary` used as a map: **enumeration order of the captured map is
  irrelevant** as long as serialisation is keyed by the stream. The *set of keys* matters (only streams
  already used appear; a missing stream restores at its derived seed position).
- `RoleSuitabilityWeights.For(role)` returns `IReadOnlyDictionary<AttributeId,float>` (backed by
  `ReadOnlyDictionary`). Do not depend on enumeration order; the evaluator deliberately uses the internal
  roster-order `float[]` and the coach report iterates `AttributeMetadata.All` with `TryGetValue`.
  `RoleSuitabilityWeights.All` is a plain array in `WorldRole` order (deterministic).
- No other `Dictionary`/`HashSet` is exposed by the player layer. Everything else is list/array and
  **order-significant**:
  `PlayerAttributeSet._states` (AttributeId order), `RecentForm.Appearances` (oldest→newest, ≤20),
  `PlayerTrendHistory.Snapshots` (oldest→newest, ≤13), `WorldPlayer.SeasonHistory` (oldest season first),
  `EmergentIdentity.SecondaryRoles` (descending score), `RoleSuitabilities` (descending score, ties by role
  ordinal), `StyleTags` (fixed rule order), `PlayerRegistry.All` (registration order — the growth loop and
  the soak test depend on it), `WorldState.TransferLog` (append-only).
- Determinism is therefore dependent on **call order and RNG draw order**, not just state: the generator's
  documented draw order (`PlayerGenerator.cs:10-15`), `GrowthEngine`'s draw order
  (`GrowthEngine.cs:66-70`), and the coach report's draw order (`CoachReportGenerator.cs:40-42`) are all
  effectively part of the save format. One shared `WorldRandomStream.Growth` stream is consumed in
  `Players.All` order (`WorldSeasonRunner.RunGrowthTick`, :653-678), so the Career layer must invoke growth
  for every player, in registry order, exactly once per week to stay byte-identical to the season runner.

---

## 5. Player-layer tests and naming convention

Project: `tests/FootballSim.World.Tests/FootballSim.World.Tests.csproj` — `net8.0`, xUnit `2.9.2`,
`Microsoft.NET.Test.Sdk 17.11.1`, `ImplicitUsings`+`Nullable` enabled, `LangVersion 12`, RootNamespace
`FootballSim.World.Tests`.

Convention: file `tests/FootballSim.World.Tests/<Folder>/<TypeName>Tests.cs`; class
`public sealed class <TypeName>Tests` with an XML `<summary>`; namespace mirrors the folder
(`FootballSim.World.Tests` for `Core/` tests at the project root, `.Players`, `.World`, `.Simulation`,
`.Data`); `[Fact]` / `[Theory]` + `[InlineData]`; method names `Subject_ExpectedBehaviour` in PascalCase
with underscores (e.g. `SameArguments_ProduceBitIdenticalPlayers`, `AdvanceWeek_KeepsGainsInsideTheCeiling`);
`// =====...` banner comments group sections; private static helpers at the bottom (`MakePlayer`,
`AssertSamePlayer`).

Files covering the player layer directly:

| file | xUnit attrs | coverage |
| :--- | :--- | :--- |
| `Players/PlayerGeneratorTests.cs` (711 lines) | 18 `[Fact]` | determinism/bit-identity, Authentic vs Custom, ceiling independence from backstory, age runway, keeper handling, population pyramid, NPC tier targeting/gems, name/id independence, range clamping, arg guards |
| `Players/GrowthEngineTests.cs` (994 lines) | 22 `[Fact]` | age-curve + soft-ceiling tables pinned, 4-season category dynamics, body trade-offs, match-minute effects, ceiling nudges, permanent injury damage table, `GrowthWeekResult` bookkeeping, determinism, validation |
| `Players/IdentityEvaluatorTests.cs` (671 lines) | 21 `[Fact]` | weight rows, suitability arithmetic, primary/secondary rules, style tags, role/archetype/tendency bridges, structural equality, determinism, null/enum guards |
| `Players/CoachReportTests.cs` (497 lines) | 13 `[Fact]` | sentence count, no digits/ceiling/plasticity words, noise mapping 9→2.5, estimate bias, public-view groups/arrows/rounding, reflection test that the view graph has no hidden-potential member, determinism, arg guards |
| `World/WorldGeneratorTests.cs` (762 lines) | 21 `[Fact]` | generated squad/player invariants, bit-exact `AssertSamePlayer` determinism, performance, options |
| `World/WorldSoakTests.cs` | 2 `[Fact]` | 20-season population/age/tier/determinism soak |
| `Simulation/LifecycleSystemTests.cs` | 10 `[Fact]` | injury start/recovery, retirement, youth intake via `GenerateNpcForTier` |
| `Simulation/SquadSelectorTests.cs` (10), `ScoutingSystemTests.cs` (6), `ContractAndFinanceSystemTests.cs` (8), `WorldSeasonRunnerTests.cs` (13), `WorldEcosystemTests.cs` (9) | `[Fact]` | consume player state indirectly (selection, visibility, wages, weekly growth loop) |

Core primitives: `WorldIdsTests.cs` (6 `[Fact]` + 1 `[Theory]`/4 `[InlineData]`), `WorldRngTests.cs`
(22 `[Fact]`), `WorldCalendarTests.cs` (14 `[Fact]` + 3 `[Theory]`/20 `[InlineData]`).

A new `Career/` test suite would conventionally be `tests/FootballSim.World.Tests/Career/<TypeName>Tests.cs`,
namespace `FootballSim.World.Tests.Career`, class `public sealed class <TypeName>Tests` (no `Career/` test
files exist yet at the snapshot, while the W4 source files are already landing — §1.12).

---

## 6. Gotchas the CareerSession implementer must not miss

1. **Human identity** is a `PlayerId` (one-based `int` struct, `PlayerId.None == default`). There is no
   "is human" flag on `WorldPlayer`; `CareerSession` must hold `PlayerId HumanPlayerId` itself. The match
   engine's human lock is a different, unrelated `int? DesignatedHumanPlayerId` — a match slot in
   `1..2*PlayersPerTeam` (default `1..22`, `SimulationConfigValidation.cs:64-74`, declared
   `CorePrimitives.cs:1922`); mapping `PlayerId` → match slot is W5 bridge work that does not exist yet.
2. **Authentic vs Custom**: `GenerateAuthentic(seed, age, backstory, preferGoalkeeper, id, first, last,
   preferredFootOverride)` rolls the talent anchor + latents from the *population pyramid*;
   `GenerateCustom(seed, age, customAptitudes, backstory, ...)` consumes **no** anchor/aptitude draws, so the
   hidden ceilings are a pure function of the supplied aptitudes plus the per-seed ceiling noise. Both return
   identical-type `WorldPlayer` and run the same grow/identity/report code. Both validate age 15..38 and a
   defined `BackstoryKind`. (`preferredFootOverride` is the in-flight W4 parameter, §1.12; it is applied after
   the foot roll, so it moves no other value.) The already-present `Career/CareerConfig.cs` drives exactly
   this split through `Mode`, `ResolveAptitudes()` and `PreferredFoot`.
3. **Generation is a pure function of `seed` + arguments** (no shared stream state, no id/name influence):
   storing the generation seed lets you regenerate the pristine player, but you must still persist the full
   mutable state because growth/injury/form mutate it.
4. **One-week growth invocation** (copy `WorldSeasonRunner.RunGrowthTick`, :653-678):
   `GrowthEngine.AdvanceWeek(player, club.TrainingEnvironment, player.TrainingFocus, minutesThisWeek,
   avgRatingThisWeek, world.Stream(WorldRandomStream.Growth))` — after recording the week's appearance with
   `player.Form.Record(new MatchAppearance(season, week, minutes, rating))`. `player.TrainingFocus` is *not*
   read by the engine; the `focus` argument wins (keep them in sync). `TrainingEnvironment.WeeklySessions`
   is validated only — it has no effect on gain. For the human's live match, queue the result with
   `runner.QueueExternalResult(...)` (§1.12) instead of simulating and applying it by hand.
5. **Coach report / public view fog-of-war**:
   `PlayerPublicViewBuilder.Build(player, judgingAbility01, rng)` → `PlayerPublicView`, whose type graph
   structurally contains no ceiling/plasticity/latent member (reflection-tested). If you only need the
   verdict, call `CoachReportGenerator.Generate(player, judgingAbility01, rng)` directly. `judgingAbility01`
   = 0 (Tier-6 amateur, ±9 pts) .. 1 (Tier-1, ±2.5 pts); pass `club.Tier` mapped to 0..1.
6. **Public view consumes RNG**: `Build`/`Generate` advance the supplied `WorldRng` (3 Gaussians + 4–5
   picks). Never pass the shared `Growth` stream from UI/report code — use a dedicated
   `WorldRandomStream.Career` stream, a `Fork`, or a per-call `new WorldRng(f(seed, playerId, week))`, or the
   weekly growth draws shift and save/load determinism breaks.
7. **RNG save/load seed trap**: `WorldState.RestoreRngStates` does `new WorldRng(savedState)`
   (`WorldState.cs:278-286`), which makes `Seed == savedState`. Because `Fork()` derives from `Seed`
   (`WorldRng.cs:128-144`) and world systems fork streams after load (`WorldQuickSim` forks per fixture id,
   `LifecycleSystem` forks player-generation seeds), a save/load round trip through `RestoreRngStates` will
   **not** reproduce a reference run. Correct restore: `world.Stream(stream).State = savedState;` for every
   used stream — that keeps the derived `Seed` and only moves the state cursor. (Persist `WorldState.Seed`
   separately; it is immutable.)
8. **Injury round-trip** is now a single call: `player.Injury.Restore(kind, severity, weeksOutRemaining,
   totalWeeksOut, permanentDamageApplied)` (§1.12, uncommitted; it validates then clears first). On HEAD
   without that method the equivalent is `Begin(kind, severity, TotalWeeksOut)` + `AdvanceWeek()` ×
   (Total−Remaining) + `MarkPermanentDamageApplied()` × ledger. Never call `ApplyPermanentInjuryDamage`
   before `Begin`/`Restore` (the ledger reset could double-apply); a severity ≥ `Severe` injury is expected
   to apply it once (`LifecycleSystem.ApplyInjury`, `LifecycleSystem.cs:243-276`).
9. **Ceiling-nudge round-trip** is `RecordCeilingNudge(id, savedValue)` per attribute (no setter); values
   ≤ 8 restore bit-exactly, and it ignores non-positive amounts.
10. **Windows are lossy and bounded**: `RecentForm` keeps only 20 appearances, `PlayerTrendHistory` only 13
    weekly snapshots of *Current* values. Serialize exactly what is retained; `Trends.Delta` needs ≥ the
    requested number of snapshots or returns a short-window/flat value. Restore the trend window with
    `Trends.Restore(float[][])` (§1.12) — it clones and re-applies the 13-snapshot cap.
11. **Fresh-player defaults from the generator**, not the ctor: `CurrentSeason.Season = 0`, all counters 0,
    `Condition01 = 1`, `MatchSharpness01 ∈ [0.55, 0.70)`, `Form01 = 0.5`,
    `Visibility01 = 0.30 * backstoryVisibilityMultiplier`, `TrainingFocus = Balanced`, `ClubId = None`,
    empty `Form`/`Trends`/`SeasonHistory`, all-zero `PlayerContract`.
12. **Determinism contract for any advance loop**: iterate `world.Players.All` (registration order), call the
    tick systems in the same order as `WorldSeasonRunner.AdvanceWeek` (player ticks → fixtures/results →
    growth → condition restore → calendar `NextWeek`), and never insert an extra RNG consumer (scouting,
    report, UI) into a stream used by simulation. `IWorldWeekSystem.OnWeekStart/OnWeekEnd`
    (`Simulation/IWorldWeekSystem.cs:14-24`) is the sanctioned hook if the Career layer wants to run inside
    the existing runner.
13. **Derived career state is not in the world snapshot**: `WorldState.ExternallyManagedPlayers` (the human,
    so `TransferMarket` never moves him — `TransferMarket.cs:511`/`:547`/`:593`), the runner's manual-focus
    set and any queued `ExternalMatchResult` must be re-established by `CareerSession` after loading
    (`world.ExternallyManagedPlayers.Add(humanId)`, `runner.MarkTrainingFocusManual(humanId)`). Saving them in
    the career JSON is still correct because that is career state, not world state.
14. **The working tree is a moving target (at the snapshot)**: `Career/CareerConfig.cs` already exists
    uncommitted, and the W4 save hooks in §1.12 were still being written during this recon. Re-read the
    relevant files / `git diff` immediately before coding against them, and never assume a line number here
    survived the sibling agent's next edit.
