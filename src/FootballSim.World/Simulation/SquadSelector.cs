using System;
using System.Collections.Generic;
using FootballSim.World.Core;
using FootballSim.World.Players;
using FootballSim.World.World;

namespace FootballSim.World.Simulation;

/// <summary>One club's chosen team for one match.</summary>
/// <param name="ClubId">Club the lineup belongs to.</param>
/// <param name="Formation">Formation the manager lined the side up in.</param>
/// <param name="StartingXI">Exactly eleven player ids; index 0 is the goalkeeper slot.</param>
/// <param name="StartingRoles">Exactly eleven slot roles (<see cref="Formations.StartingRoles"/> order).</param>
/// <param name="Bench">Exactly seven substitutes, in <see cref="Formations.BenchRoles"/> order.</param>
/// <param name="BenchRoles">Exactly seven bench slot roles.</param>
public sealed record SelectedLineup(
    ClubId ClubId,
    FormationKind Formation,
    IReadOnlyList<PlayerId> StartingXI,
    IReadOnlyList<WorldRole> StartingRoles,
    IReadOnlyList<PlayerId> Bench,
    IReadOnlyList<WorldRole> BenchRoles);

/// <summary>The weighted selection score, exposed for transparent squad-status UI/tests.</summary>
/// <param name="RoleSuitability01">Role suitability, 0..1 (plan §5.4).</param>
/// <param name="Form01">Recent-form rating, 0..1 (0.5 with no appearances).</param>
/// <param name="Condition01">Freshness, 0..1.</param>
/// <param name="Sharpness01">Match sharpness, 0..1.</param>
/// <param name="ManagerTrust01">Manager trust, 0..1.</param>
/// <param name="Total">The weighted total the selector ranks on.</param>
public readonly record struct SelectionScoreBreakdown(
    float RoleSuitability01,
    float Form01,
    float Condition01,
    float Sharpness01,
    float ManagerTrust01,
    float Total);

/// <summary>
/// The manager's squad selector: scores every fit, unsuspended squad member for each slot and
/// assigns the starting XI jointly via optimal bipartite matching (Kuhn-Munkres), then fills the
/// seven-man bench with natural-keeper preference for the bench keeper slot.
///
/// <para>Selection score: <c>0.46 * RoleSuitability01 + 0.24 * RecentForm01 + 0.13 * Condition01 +
/// 0.09 * MatchSharpness01 + 0.08 * ManagerTrust01</c>. The goalkeeper slot enforces a natural-keeper
/// floor (suitability at least 50) whenever any fit natural keeper is available, falling back to any
/// remaining player only when none exists.</para>
///
/// <para>Every tie is broken deterministically by the lower <see cref="PlayerId"/> value, so two
/// selections over the same world produce the identical team regardless of squad registration order.</para>
/// </summary>
public static class SquadSelector
{
    /// <summary>Players required to field a starting XI.</summary>
    public const int SquadSizeRequired = 11;

    /// <summary>Lowest goalkeeper suitability that counts as a natural keeper for the keeper slot.</summary>
    private const float GoalkeeperSuitabilityFloor = 50f;

    /// <summary>Appearances averaged for recent form.</summary>
    private const int FormWindow = 8;

    /// <summary>Formula weights, prioritizing natural positional fit and match performance.</summary>
    private const float RoleSuitabilityWeight = 0.46f;
    private const float FormWeight = 0.24f;
    private const float ConditionWeight = 0.13f;
    private const float SharpnessWeight = 0.09f;
    private const float ManagerTrustWeight = 0.08f;

    /// <summary>Rank below which an available player is a key starter when the club cannot field a full XI.</summary>
    private const int KeyStarterRank = 11;

    private const string KeyStarterStatus = "Key Starter";
    private const string FirstTeamStatus = "First Team";
    private const string RotationStatus = "Rotation / Bench";
    private const string ReservesStatus = "Reserves";

    /// <summary>
    /// Picks the strongest available XI in the manager's formation plus a seven-player bench.
    /// </summary>
    /// <param name="world">The world whose player registry resolves the club's squad.</param>
    /// <param name="club">The club to select for.</param>
    /// <returns>The selected XI and bench, in slot order.</returns>
    /// <exception cref="InvalidOperationException">
    /// Fewer than <see cref="SquadSizeRequired"/> players are available, or fewer than
    /// <see cref="SquadSizeRequired"/> + <see cref="Formations.BenchSize"/> are available (an XI and a full
    /// bench are always returned).
    /// </exception>
    public static SelectedLineup Select(WorldState world, WorldClub club)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(club);

        FormationKind formation = ResolveFormation(world, club);
        IReadOnlyList<WorldRole> startingRoles = Formations.StartingRoles(formation);
        IReadOnlyList<PlayerPosition> startingPositions = Formations.StartingPositions(formation);
        IReadOnlyList<WorldRole> benchRoles = Formations.BenchRoles();
        IReadOnlyList<PlayerPosition> benchPositions = Formations.BenchPositions();

        int squadCount = club.Squad.Count;
        var players = new WorldPlayer[squadCount];
        var available = new bool[squadCount];
        int availableCount = 0;
        for (int i = 0; i < squadCount; i++)
        {
            WorldPlayer player = world.Players[club.Squad[i]];
            players[i] = player;
            bool canPlay = IsAvailable(player);
            available[i] = canPlay;
            if (canPlay) availableCount++;
        }

        if (availableCount < SquadSizeRequired)
        {
            throw new InvalidOperationException(
                $"Club '{club.Name}' has {availableCount} available players; a starting XI needs " +
                $"{SquadSizeRequired}.");
        }

        int matchdaySquadSize = SquadSizeRequired + Formations.BenchSize;
        if (availableCount < matchdaySquadSize)
        {
            throw new InvalidOperationException(
                $"Club '{club.Name}' has {availableCount} available players; an XI plus a " +
                $"{Formations.BenchSize}-player bench needs {matchdaySquadSize}.");
        }

        var selected = new bool[squadCount];
        var startingXI = new PlayerId[SquadSizeRequired];
        var resolvedStartingRoles = new WorldRole[SquadSizeRequired];

        // Slot 0 (GK) enforces the natural-goalkeeper floor whenever any fit natural keeper exists.
        int keeperPick = FindBest(
            players, available, selected, club, startingPositions[0],
            preferNaturalGoalkeeper: startingRoles[0] == WorldRole.Goalkeeper);
        if (keeperPick < 0 && startingRoles[0] == WorldRole.Goalkeeper)
        {
            keeperPick = FindBest(players, available, selected, club, startingPositions[0], preferNaturalGoalkeeper: false);
        }

        if (keeperPick < 0)
        {
            throw new InvalidOperationException(
                $"Club '{club.Name}' ran out of available players while filling the goalkeeper slot.");
        }

        selected[keeperPick] = true;
        startingXI[0] = players[keeperPick].Id;
        resolvedStartingRoles[0] = startingRoles[0];

        // Collect the remaining available candidates in ascending PlayerId order so tie-breaking
        // is completely deterministic and independent of squad registration order.
        int outfieldSlots = SquadSizeRequired - 1;
        int candidateCount = availableCount - 1;
        var candidateIndices = new int[candidateCount];
        int write = 0;
        for (int i = 0; i < squadCount; i++)
        {
            if (available[i] && !selected[i])
            {
                candidateIndices[write++] = i;
            }
        }

        Array.Sort(candidateIndices, (left, right) =>
            players[left].Id.Value.CompareTo(players[right].Id.Value));

        // Jointly assign the 10 outfield slots to maximize total team selection score.
        // Minimizing (-score + col * 1e-11 - row * col * 1e-14) breaks exact ties in favour of
        // lower PlayerId values without ever overriding a real float score difference.
        var cost = new double[outfieldSlots, candidateCount];
        for (int r = 0; r < outfieldSlots; r++)
        {
            PlayerPosition slotPos = startingPositions[r + 1];
            for (int c = 0; c < candidateCount; c++)
            {
                float score = SelectionScore(players[candidateIndices[c]], slotPos, club);
                cost[r, c] = -(double)score + c * 1e-11 - (double)(r * c) * 1e-14;
            }
        }

        int[] outfieldAssignment = SolveMinCostAssignment(cost, outfieldSlots, candidateCount);
        for (int r = 0; r < outfieldSlots; r++)
        {
            int squadIndex = candidateIndices[outfieldAssignment[r]];
            selected[squadIndex] = true;
            startingXI[r + 1] = players[squadIndex].Id;
            resolvedStartingRoles[r + 1] = startingRoles[r + 1];
        }

        // Preserve primary-position merit: if two starters share the same natural primary position
        // (e.g., two natural STs in 4-3-3 where one flexes to RW), ensure the stronger player for
        // that primary position holds the primary slot rather than being pushed out of position by a
        // weaker teammate.
        for (int a = 1; a < SquadSizeRequired; a++)
        {
            PlayerPosition slotPosA = startingPositions[a];
            WorldPlayer playerA = world.Players[startingXI[a]];
            if (playerA.PrimaryPosition != slotPosA) continue;

            for (int b = 1; b < SquadSizeRequired; b++)
            {
                if (a == b || startingPositions[b] == slotPosA) continue;
                WorldPlayer playerB = world.Players[startingXI[b]];
                if (playerB.PrimaryPosition != slotPosA) continue;

                float scoreA = SelectionScore(playerA, slotPosA, club);
                float scoreB = SelectionScore(playerB, slotPosA, club);
                if (scoreB > scoreA || (scoreB == scoreA && playerB.Id.Value < playerA.Id.Value))
                {
                    PlayerPosition slotPosB = startingPositions[b];
                    if (PositionGraph.CanRetrain(playerA.PrimaryPosition, slotPosB) ||
                        playerA.FamiliarityOf(slotPosB) >= 40f)
                    {
                        (startingXI[a], startingXI[b]) = (startingXI[b], startingXI[a]);
                        playerA = playerB;
                    }
                }
            }
        }

        // Order identical-position slots (e.g., two CBs, two CMs, or two STs in 4-4-2) by
        // descending slot score (tie-break: lower PlayerId) so the primary starter is listed first.
        for (int a = 1; a < SquadSizeRequired; a++)
        {
            for (int b = a + 1; b < SquadSizeRequired; b++)
            {
                if (startingPositions[a] != startingPositions[b]) continue;
                float scoreA = SelectionScore(world.Players[startingXI[a]], startingPositions[a], club);
                float scoreB = SelectionScore(world.Players[startingXI[b]], startingPositions[b], club);
                if (scoreB > scoreA || (scoreB == scoreA && startingXI[b].Value < startingXI[a].Value))
                {
                    (startingXI[a], startingXI[b]) = (startingXI[b], startingXI[a]);
                }
            }
        }

        var bench = new PlayerId[Formations.BenchSize];
        for (int slot = 0; slot < bench.Length; slot++)
        {
            bool preferGk = benchPositions[slot] == PlayerPosition.GK;
            int pick = FindBest(players, available, selected, club, benchPositions[slot], preferNaturalGoalkeeper: preferGk);
            if (pick < 0 && preferGk)
            {
                pick = FindBest(players, available, selected, club, benchPositions[slot], preferNaturalGoalkeeper: false);
            }

            if (pick < 0)
            {
                throw new InvalidOperationException(
                    $"Club '{club.Name}' ran out of available players while filling the bench.");
            }

            selected[pick] = true;
            bench[slot] = players[pick].Id;
        }

        return new SelectedLineup(club.Id, formation, startingXI, resolvedStartingRoles, bench, benchRoles);
    }

    /// <summary>The weighted selection score of one player for one slot role, 0..1.</summary>
    /// <param name="player">The player being scored.</param>
    /// <param name="role">The slot role to score him for.</param>
    /// <param name="club">His club (supplies manager trust).</param>
    public static float SelectionScore(WorldPlayer player, WorldRole role, WorldClub club) =>
        ScoreBreakdown(player, role, club).Total;

    /// <summary>The weighted selection score of one player for one concrete position slot, 0..1 (Stage C1).</summary>
    public static float SelectionScore(WorldPlayer player, PlayerPosition position, WorldClub club) =>
        ScoreBreakdown(player, position, club).Total;

    /// <summary>
    /// The full selection score breakdown for a concrete <see cref="PlayerPosition"/> slot, weighting
    /// role suitability by positional familiarity (Stage C1).
    /// </summary>
    public static SelectionScoreBreakdown ScoreBreakdown(WorldPlayer player, PlayerPosition position, WorldClub club)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(club);

        float roleSuitability01 = Math.Clamp(IdentityEvaluator.Suitability(player, position) / 100f, 0f, 1f);
        float form01 = player.Form.Form01(FormWindow);
        float condition01 = player.Condition01;
        float sharpness01 = player.MatchSharpness01;
        float managerTrust01 = club.ManagerTrustOf(player.Id);

        float total =
            RoleSuitabilityWeight * roleSuitability01 +
            FormWeight * form01 +
            ConditionWeight * condition01 +
            SharpnessWeight * sharpness01 +
            ManagerTrustWeight * managerTrust01;

        return new SelectionScoreBreakdown(
            roleSuitability01, form01, condition01, sharpness01, managerTrust01, total);
    }

    /// <summary>
    /// The full selection score breakdown, so a UI or a test can show exactly why a player was picked.
    /// </summary>
    /// <param name="player">The player being scored.</param>
    /// <param name="role">The slot role to score him for.</param>
    /// <param name="club">His club (supplies manager trust).</param>
    public static SelectionScoreBreakdown ScoreBreakdown(WorldPlayer player, WorldRole role, WorldClub club)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(club);

        float roleSuitability01 = Math.Clamp(IdentityEvaluator.Suitability(player, role) / 100f, 0f, 1f);
        float form01 = player.Form.Form01(FormWindow);
        float condition01 = player.Condition01;
        float sharpness01 = player.MatchSharpness01;
        float managerTrust01 = club.ManagerTrustOf(player.Id);

        float total =
            RoleSuitabilityWeight * roleSuitability01 +
            FormWeight * form01 +
            ConditionWeight * condition01 +
            SharpnessWeight * sharpness01 +
            ManagerTrustWeight * managerTrust01;

        return new SelectionScoreBreakdown(
            roleSuitability01, form01, condition01, sharpness01, managerTrust01, total);
    }

    /// <summary>True when the player can play at all (not retired, not injured, not suspended).</summary>
    public static bool IsAvailable(WorldPlayer player)
    {
        ArgumentNullException.ThrowIfNull(player);
        return player.IsAvailableForSelection;
    }

    /// <summary>
    /// The player's squad status, derived from the actual matchday selection: the starting XI are key
    /// starters, the bench is first-team cover, other available squad members are rotation/bench cover,
    /// and unavailable players (injured, suspended or retired) are reserves. When the club cannot field a
    /// full XI plus bench, the status falls back to the raw selection ranking (the first eleven available
    /// players are key starters). Players outside the club's squad are reserves.
    /// </summary>
    /// <param name="world">The world whose player registry resolves the club's squad.</param>
    /// <param name="club">The club to report on.</param>
    /// <param name="playerId">The player to report.</param>
    public static string SquadStatusOf(WorldState world, WorldClub club, PlayerId playerId)
    {
        ArgumentNullException.ThrowIfNull(world);
        ArgumentNullException.ThrowIfNull(club);
        if (!playerId.IsValid) throw new ArgumentOutOfRangeException(nameof(playerId), playerId, "A valid player id is required.");

        bool inSquad = false;
        foreach (PlayerId id in club.Squad)
        {
            if (id != playerId) continue;
            inSquad = true;
            break;
        }

        if (!inSquad) return ReservesStatus;

        WorldPlayer player = world.Players[playerId];
        if (!IsAvailable(player)) return ReservesStatus;

        FormationKind formation = ResolveFormation(world, club);
        int availableCount = CountAvailable(world, club);
        int matchdaySquadSize = SquadSizeRequired + Formations.BenchSize;
        if (availableCount >= matchdaySquadSize)
        {
            SelectedLineup lineup = Select(world, club);
            if (ContainsPlayer(lineup.StartingXI, playerId)) return KeyStarterStatus;
            if (ContainsPlayer(lineup.Bench, playerId)) return FirstTeamStatus;
            return RotationStatus;
        }

        // Degenerate squad: there is no full matchday selection, so rate every available player by his best
        // slot score and keep the top eleven as key starters.
        IReadOnlyList<WorldRole> roles = Formations.StartingRoles(formation);
        var ranked = new List<(PlayerId Id, float Score)>(availableCount);
        foreach (PlayerId id in club.Squad)
        {
            WorldPlayer candidate = world.Players[id];
            if (!IsAvailable(candidate)) continue;

            float best = float.NegativeInfinity;
            for (int slot = 0; slot < roles.Count; slot++)
            {
                float score = SelectionScore(candidate, roles[slot], club);
                if (score > best) best = score;
            }

            ranked.Add((id, best));
        }

        ranked.Sort(static (left, right) =>
        {
            int byScore = right.Score.CompareTo(left.Score);
            return byScore != 0 ? byScore : left.Id.Value.CompareTo(right.Id.Value);
        });

        for (int rank = 0; rank < ranked.Count; rank++)
        {
            if (ranked[rank].Id == playerId)
            {
                return rank < KeyStarterRank ? KeyStarterStatus : RotationStatus;
            }
        }

        return RotationStatus;
    }

    // ---------------------------------------------------------------------------------------------
    // Internals.
    // ---------------------------------------------------------------------------------------------

    /// <summary>The manager's formation, or the balanced 4-4-2 default when the club has no manager.</summary>
    private static FormationKind ResolveFormation(WorldState world, WorldClub club)
    {
        if (club.ManagerId.IsValid &&
            world.Managers.TryGet(club.ManagerId, out WorldManager? manager) &&
            manager is not null)
        {
            return manager.Formation;
        }

        return FormationKind.FourFourTwo;
    }

    /// <summary>Number of squad members who can play in this match.</summary>
    private static int CountAvailable(WorldState world, WorldClub club)
    {
        int count = 0;
        foreach (PlayerId id in club.Squad)
        {
            if (IsAvailable(world.Players[id])) count++;
        }

        return count;
    }

    /// <summary>True when the ordered id list contains the player (no allocation, unlike LINQ Contains).</summary>
    private static bool ContainsPlayer(IReadOnlyList<PlayerId> playerIds, PlayerId playerId)
    {
        for (int i = 0; i < playerIds.Count; i++)
        {
            if (playerIds[i] == playerId) return true;
        }

        return false;
    }

    /// <summary>
    /// Highest-scoring available, not-yet-selected player for one slot role. Ties break by the lower
    /// <see cref="PlayerId"/> value, which makes the result independent of hash or iteration order.
    /// </summary>
    private static int FindBest(
        WorldPlayer[] players,
        bool[] available,
        bool[] selected,
        WorldClub club,
        PlayerPosition position,
        bool preferNaturalGoalkeeper)
    {
        int best = -1;
        float bestScore = float.NegativeInfinity;
        PlayerId bestId = default;
        for (int i = 0; i < players.Length; i++)
        {
            if (!available[i] || selected[i]) continue;

            WorldPlayer player = players[i];
            if (preferNaturalGoalkeeper &&
                IdentityEvaluator.Suitability(player, WorldRole.Goalkeeper) < GoalkeeperSuitabilityFloor)
            {
                continue;
            }

            float score = SelectionScore(player, position, club);
            if (best < 0 || score > bestScore || (score == bestScore && player.Id.Value < bestId.Value))
            {
                best = i;
                bestScore = score;
                bestId = player.Id;
            }
        }

        return best;
    }

    /// <summary>
    /// Solves the rectangular minimum-cost assignment problem (<paramref name="rows"/> &lt;=
    /// <paramref name="cols"/>) using the Kuhn-Munkres (Hungarian) algorithm in O(rows^2 * cols) time.
    /// Returns an array of length <paramref name="rows"/> mapping each 0-based row to its assigned
    /// 0-based column.
    /// </summary>
    internal static int[] SolveMinCostAssignment(double[,] cost, int rows, int cols)
    {
        var u = new double[rows + 1];
        var v = new double[cols + 1];
        var p = new int[cols + 1];
        var way = new int[cols + 1];
        var minv = new double[cols + 1];
        var used = new bool[cols + 1];

        for (int i = 1; i <= rows; i++)
        {
            p[0] = i;
            int j0 = 0;
            Array.Fill(minv, double.PositiveInfinity);
            Array.Clear(used);

            do
            {
                used[j0] = true;
                int i0 = p[j0];
                double delta = double.PositiveInfinity;
                int j1 = 0;

                for (int j = 1; j <= cols; j++)
                {
                    if (used[j]) continue;
                    double cur = cost[i0 - 1, j - 1] - u[i0] - v[j];
                    if (cur < minv[j])
                    {
                        minv[j] = cur;
                        way[j] = j0;
                    }

                    if (minv[j] < delta)
                    {
                        delta = minv[j];
                        j1 = j;
                    }
                }

                for (int j = 0; j <= cols; j++)
                {
                    if (used[j])
                    {
                        u[p[j]] += delta;
                        v[j] -= delta;
                    }
                    else
                    {
                        minv[j] -= delta;
                    }
                }

                j0 = j1;
            }
            while (p[j0] != 0);

            do
            {
                int j1 = way[j0];
                p[j0] = p[j1];
                j0 = j1;
            }
            while (j0 != 0);
        }

        var assignment = new int[rows];
        for (int j = 1; j <= cols; j++)
        {
            if (p[j] > 0)
            {
                assignment[p[j] - 1] = j - 1;
            }
        }

        return assignment;
    }
}
