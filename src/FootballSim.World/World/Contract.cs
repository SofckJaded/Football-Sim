using FootballSim.World.Core;

namespace FootballSim.World.World;

/// <summary>
/// Promised squad role agreed in a player's contract (Stage C4). Drives manager expectations,
/// playing-time leverage, and contract negotiation trade-offs.
/// </summary>
public enum SquadRolePromise
{
    /// <summary>Developing prospect; expected to feature in cups, off the bench, or go on loan.</summary>
    YouthProspect = 0,

    /// <summary>Squad rotation option; competes for starts and regular minutes.</summary>
    Rotation = 1,

    /// <summary>Regular starter expected to play most matches when fit.</summary>
    FirstTeam = 2,

    /// <summary>Star pillar of the XI; expects near-every match when fit and carries higher performance scrutiny.</summary>
    KeyPlayer = 3
}

/// <summary>Lifecycle status of an interactive contract negotiation (Stage C4).</summary>
public enum NegotiationStatus
{
    /// <summary>Talks are active and the player can submit a counter-offer or accept current terms.</summary>
    Open = 0,

    /// <summary>The club has tabled its final offer; another push will collapse talks.</summary>
    FinalOffer = 1,

    /// <summary>Both sides agreed terms and the contract was signed.</summary>
    Accepted = 2,

    /// <summary>Talks broke down and the club withdrew its offer.</summary>
    Collapsed = 3
}

/// <summary>Qualitative agent-intuition band for a prospective counter-offer before submission.</summary>
public enum ProposalTone
{
    /// <summary>At or very close to the club's comfort zone; likely accepted immediately.</summary>
    LikelyAccepted = 0,

    /// <summary>Reasonable bargaining room; expect a constructive counter-offer.</summary>
    FairCounter = 1,

    /// <summary>Ambitious ask; will test the club's patience unless offset by a trade-off.</summary>
    AmbitiousPush = 2,

    /// <summary>Far beyond club limits or pushing a final offer; high risk of immediate collapse.</summary>
    RiskyCollapse = 3
}

/// <summary>Zero-RNG live preview of how a proposed counter-offer will be received by the club.</summary>
/// <param name="Tone">Qualitative likelihood band.</param>
/// <param name="Label">Short badge text for UI.</param>
/// <param name="Hint">Actionable one-line bargaining hint.</param>
public sealed record ProposalPreview(ProposalTone Tone, string Label, string Hint);

/// <summary>
/// Serializable state of an interactive multi-round contract negotiation attached to a
/// transfer offer or contract renewal (Stage C4).
/// </summary>
public sealed class ContractNegotiationState
{
    /// <summary>Maximum number of negotiation rounds before talks must conclude.</summary>
    public const int MaxRounds = 4;

    /// <summary>Club's opening weekly wage offer.</summary>
    public long InitialWage { get; set; }

    /// <summary>Club's latest weekly wage offer on the table.</summary>
    public long CurrentClubWage { get; set; }

    /// <summary>Hidden maximum weekly wage the club is willing to pay (0 for amateur Tier 6 clubs).</summary>
    public long MaxClubWage { get; set; }

    /// <summary>Clean currency increment used by UI steppers and wage rounding.</summary>
    public long WageStep { get; set; } = 50L;

    /// <summary>Club's latest contract length offer in seasons.</summary>
    public int CurrentClubSeasons { get; set; } = 2;

    /// <summary>Shortest contract length (seasons) the club will accept.</summary>
    public int MinAcceptableSeasons { get; set; } = 1;

    /// <summary>Longest contract length (seasons) the club will accept.</summary>
    public int MaxAcceptableSeasons { get; set; } = 4;

    /// <summary>Lower bound of the club's preferred contract length (age-curve driven).</summary>
    public int PreferredMinSeasons { get; set; } = 2;

    /// <summary>Upper bound of the club's preferred contract length (age-curve driven).</summary>
    public int PreferredMaxSeasons { get; set; } = 3;

    /// <summary>Club's latest promised squad role on the table.</summary>
    public SquadRolePromise CurrentClubRole { get; set; } = SquadRolePromise.Rotation;

    /// <summary>Highest squad role the club is willing to promise.</summary>
    public SquadRolePromise MaxAcceptableRole { get; set; } = SquadRolePromise.Rotation;

    /// <summary>Remaining club patience (0..100). Reaching 0 collapses talks.</summary>
    public int Patience { get; set; } = 75;

    /// <summary>Current round (1..4).</summary>
    public int Round { get; set; } = 1;

    /// <summary>Current negotiation status.</summary>
    public NegotiationStatus Status { get; set; } = NegotiationStatus.Open;

    /// <summary>Short club-stance badge shown in the negotiation header (e.g. "Needs a Starter", "Tight Budget").</summary>
    public string ClubPriorityTag { get; set; } = string.Empty;

    /// <summary>Latest flavorful, actionable reply from the club's negotiator.</summary>
    public string LastClubReply { get; set; } = string.Empty;

    /// <summary>True when the club is an amateur side (Tier 6+) negotiating length and squad role only (wage = 0).</summary>
    public bool IsAmateur { get; set; }

    /// <summary>True while the player can still respond (Open or FinalOffer).</summary>
    public bool IsActive => Status is NegotiationStatus.Open or NegotiationStatus.FinalOffer;

    /// <summary>Human-readable label for a <see cref="SquadRolePromise"/>.</summary>
    public static string RoleLabel(SquadRolePromise role) => role switch
    {
        SquadRolePromise.YouthProspect => "Youth Prospect",
        SquadRolePromise.Rotation => "Rotation",
        SquadRolePromise.FirstTeam => "First Team",
        SquadRolePromise.KeyPlayer => "Key Player",
        _ => role.ToString()
    };
}

/// <summary>
/// A player's contract terms: the money and the expiry. The current employer is still
/// <see cref="Players.WorldPlayer.ClubId"/> (one authority for "who does he play for"); this type adds
/// what that relationship costs and when it ends, plus the loan link.
/// </summary>
public sealed class PlayerContract
{
    /// <summary>Season the current contract was signed in.</summary>
    public int SignedSeason { get; set; }

    /// <summary>Last season covered by the contract; it expires in the off-season after this one.</summary>
    public int EndSeason { get; set; }

    /// <summary>Weekly wage in whole currency units.</summary>
    public long WeeklyWage { get; set; }

    /// <summary>Promised squad role agreed when the contract was signed (Stage C4).</summary>
    public SquadRolePromise RolePromise { get; set; } = SquadRolePromise.Rotation;

    /// <summary>True while the player is on loan at his current club.</summary>
    public bool IsOnLoan { get; set; }

    /// <summary>The club that owns the player's registration while he is on loan, else <see cref="ClubId.None"/>.</summary>
    public ClubId ParentClubId { get; set; }

    /// <summary>Last season covered by the loan.</summary>
    public int LoanEndSeason { get; set; }

    /// <summary>Seasons of the contract still to run from <paramref name="currentSeason"/> (0 = expiring).</summary>
    public int SeasonsRemaining(int currentSeason) => Math.Max(0, EndSeason - currentSeason + 1);

    /// <summary>True when the contract expires in the off-season after <paramref name="season"/>.</summary>
    public bool ExpiresAfter(int season) => EndSeason <= season;

    /// <summary>True when the loan expires in the off-season after <paramref name="season"/>.</summary>
    public bool LoanExpiresAfter(int season) => IsOnLoan && LoanEndSeason <= season;

    /// <summary>A default amateur contract: no wage, one season, not a loan.</summary>
    public static PlayerContract Amateur(int season) => new()
    {
        SignedSeason = season,
        EndSeason = season,
        WeeklyWage = 0,
        RolePromise = SquadRolePromise.Rotation,
        IsOnLoan = false,
        ParentClubId = ClubId.None,
        LoanEndSeason = 0
    };
}

/// <summary>Why a player changed club (or left the game).</summary>
public enum TransferKind
{
    /// <summary>A permanent transfer for a fee.</summary>
    Permanent = 0,

    /// <summary>A permanent move with no fee (amateur/free movement or expired contract).</summary>
    Free = 1,

    /// <summary>A loan move; registration stays with the parent club.</summary>
    Loan = 2,

    /// <summary>A youth intake signing (new player to the world).</summary>
    YouthIntake = 3,

    /// <summary>A player released by his club and becoming a free agent.</summary>
    Released = 4,

    /// <summary>A player retired from football.</summary>
    Retirement = 5,

    /// <summary>A loan ending and the player returning to his parent club.</summary>
    LoanReturn = 6
}

/// <summary>
/// One entry in the world's transfer log. The log is the audit trail the soak test asserts on (volume,
/// determinism) and the career inbox/history reads from; it is append-only.
/// </summary>
/// <param name="Season">Season the move happened in.</param>
/// <param name="Week">Week the move happened in.</param>
/// <param name="PlayerId">The player who moved.</param>
/// <param name="FromClubId">Club he left, or <see cref="ClubId.None"/> for a youth intake/new player.</param>
/// <param name="ToClubId">Club he joined, or <see cref="ClubId.None"/> for retirement/release.</param>
/// <param name="Kind">Why the move happened.</param>
/// <param name="Fee">Transfer fee paid, in whole currency units (0 for loans and frees).</param>
public sealed record TransferRecord(
    int Season,
    int Week,
    PlayerId PlayerId,
    ClubId FromClubId,
    ClubId ToClubId,
    TransferKind Kind,
    long Fee)
{
    /// <summary>True for a move that changes the player's employer club.</summary>
    public bool ChangesClub => Kind is TransferKind.Permanent or TransferKind.Free;

    /// <summary>True for an incoming player (fee or free).</summary>
    public bool IsIncomingMove => ChangesClub;

    /// <inheritdoc />
    public override string ToString() =>
        $"S{Season}W{Week:00} {Kind}: {PlayerId} {FromClubId}->{ToClubId} fee {Fee}";
}
