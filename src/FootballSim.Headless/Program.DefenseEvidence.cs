using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Physics;
using FootballSim.Rules;
using FootballSim.Scenarios;
using FootballSim.Tactics;

namespace FootballSim.Headless;

public static partial class Program
{
    /// <summary>
    /// Phase 0 diagnostic probe: measures tackles (requested/executed/refused reasons), opponent pass
    /// interceptions & completion %, shot blocks, goals conceded by range & type, beaten-presser ticks,
    /// unmarked box attackers, and defending team compactness across full matches. Zero behaviour change.
    /// </summary>
    private static bool RunDefenseEvidence(string[] args)
    {
        int seedCount = args.Length > 1 && int.TryParse(args[1], out int requestedSeeds) && requestedSeeds > 0
            ? requestedSeeds
            : 4;
        float halfSeconds = args.Length > 2 && float.TryParse(args[2], out float requestedHalf) && requestedHalf > 0f
            ? requestedHalf
            : 900f;

        var homeProfile = TeamTacticalProfile.PossessionControl;
        var awayProfile = TeamTacticalProfile.DirectCounterattack;
        var pitch = new PitchDimensions();

        Console.WriteLine($"=== Defense overhaul diagnostic probe: {seedCount} seeds x {halfSeconds * 2f:F0} s ===");
        Console.WriteLine($"Simulation version : {SimulationVersion.Tag}");
        Console.WriteLine($"Profiles           : home {homeProfile.Name} | away {awayProfile.Name}");

        int matchesPlayed = 0;
        long totalTacklesRequested = 0;
        long totalTacklesExecuted = 0;
        long totalRefusedOutOfReach = 0;
        long totalRefusedLostArbitration = 0;
        long totalRefusedFacingAway = 0;
        long totalRefusedInRecovery = 0;
        long totalRefusedOther = 0;

        long totalPassesAttempted = 0;
        long totalPassesCompleted = 0;
        long totalPassInterceptions = 0;
        long totalShots = 0;
        long totalShotBlocks = 0;
        long totalGkSaves = 0;

        int totalGoals = 0;
        int goalsUnder8m = 0, goals8to16m = 0, goalsOver16m = 0;
        int goalsOpenPlay1v1 = 0, goalsCutbackBoxPass = 0, goalsRebound = 0, goalsSetPiece = 0;

        long totalControlledDefendingTicks = 0;
        long totalBeatenPresserTicks = 0;
        long totalDefendingSamples = 0;
        long totalUnmarkedBoxAttackers = 0;
        double totalXSpanSum = 0d;
        double totalZSpanSum = 0d;

        var tickContacts = new List<BallContactEvent>(8);

        for (int seedIndex = 0; seedIndex < seedCount; seedIndex++)
        {
            ulong seed = 20260818UL + (ulong)seedIndex * 7919UL;
            var config = new PreMatchConfig
            {
                Seed = seed,
                PlayersPerTeam = 11,
                HalfDurationSeconds = halfSeconds,
                HomeProfile = homeProfile,
                AwayProfile = awayProfile
            };

            var engine = new MatchSimulationEngine(config);
            int maxTicks = (int)(halfSeconds * 2.25f * 60f) + 1200;

            long seedTacklesReq = 0, seedTacklesExec = 0;
            long seedOutOfReach = 0, seedLostArb = 0, seedFacingAway = 0, seedInRecovery = 0, seedOther = 0;
            long seedInterceptions = 0, seedShotBlocks = 0, seedGkSaves = 0;
            long seedControlledTicks = 0, seedBeatenTicks = 0;
            long seedDefSamples = 0, seedUnmarkedBox = 0;
            double seedXSpanSum = 0d, seedZSpanSum = 0d;
            int seedGoals = 0;

            int ruleEventCursor = 0;
            TeamId? passInFlightTeam = null;
            int passInFlightTick = -1;
            TeamId? lastPassTeam = null;
            Vector3 lastPassOrigin = Vector3.Zero;
            int lastPassTick = -1;
            RestartKind lastPassRestart = RestartKind.None;
            int lastParryTick = -1;

            TeamId? activeShotTeam = null;
            Vector3 activeShotOrigin = Vector3.Zero;
            int activeShotTick = -1;
            bool activeShotSetPiece = false;
            bool activeShotRebound = false;
            bool activeShotBoxPass = false;

            for (int tick = 0; tick < maxTicks; tick++)
            {
                engine.StepTick();
                int currentTick = engine.CurrentTick;

                if (engine.Rules.IsPlaySuspended)
                {
                    passInFlightTeam = null;
                    activeShotTeam = null;
                }
                else
                {
                    // 1. Tackle attempts & outcomes on this tick.
                    IReadOnlyList<BallContactAttempt> attempts = engine.LastContactAttempts;
                    for (int i = 0; i < attempts.Count; i++)
                    {
                        BallContactAttempt attempt = attempts[i];
                        if (attempt.Tick != currentTick || !attempt.WantedTackle) continue;

                        seedTacklesReq++;
                        if (attempt.Executed)
                        {
                            seedTacklesExec++;
                        }
                        else
                        {
                            switch (attempt.Reason)
                            {
                                case ContactRejectionReason.OutOfReach: seedOutOfReach++; break;
                                case ContactRejectionReason.LostArbitration: seedLostArb++; break;
                                case ContactRejectionReason.FacingAway: seedFacingAway++; break;
                                case ContactRejectionReason.InRecovery: seedInRecovery++; break;
                                default: seedOther++; break;
                            }
                        }
                    }

                    // 2. Contacts executed on this tick (scan from tail of bounded ContactLog).
                    tickContacts.Clear();
                    IReadOnlyList<BallContactEvent> log = engine.ContactLog;
                    for (int i = log.Count - 1; i >= 0; i--)
                    {
                        BallContactEvent ev = log[i];
                        if (ev.Tick < currentTick) break;
                        if (ev.Tick == currentTick) tickContacts.Add(ev);
                    }
                    for (int i = tickContacts.Count - 1; i >= 0; i--)
                    {
                        BallContactEvent c = tickContacts[i];

                        if (passInFlightTeam is TeamId pt && c.Team != pt)
                            seedInterceptions++;

                        if (activeShotTeam is TeamId st && c.Team != st)
                        {
                            FootballerState? actor = FindPlayerById(engine.Players, c.PlayerId);
                            if (actor is not null && actor.Role != TacticalRole.Goalkeeper && c.Kind != BallContactKind.Save)
                            {
                                seedShotBlocks++;
                                activeShotTeam = null;
                            }
                            else if (c.Kind == BallContactKind.Save)
                            {
                                seedGkSaves++;
                                activeShotTeam = null;
                            }
                        }

                        if (c.Kind == BallContactKind.Kick)
                        {
                            if (KickIntents.IsPass(c.Intent))
                            {
                                passInFlightTeam = c.Team;
                                passInFlightTick = currentTick;
                                lastPassTeam = c.Team;
                                lastPassOrigin = c.BallPosition;
                                lastPassTick = currentTick;
                                lastPassRestart = c.RestartOrigin;
                                activeShotTeam = null;
                            }
                            else if (KickIntents.IsShot(c.Intent))
                            {
                                bool isSetPiece = c.RestartOrigin != RestartKind.None ||
                                    (lastPassTeam == c.Team && lastPassRestart != RestartKind.None && currentTick - lastPassTick <= 180);
                                bool isRebound = lastParryTick >= 0 && currentTick - lastParryTick <= 180 &&
                                    (lastPassTick < lastParryTick || lastPassTeam != c.Team);
                                bool isBoxPass = !isSetPiece && !isRebound &&
                                    lastPassTeam == c.Team && currentTick - lastPassTick <= 180 &&
                                    (MathF.Abs(lastPassOrigin.Z) > 9f || MathF.Abs(c.BallPosition.X) > pitch.HalfLength - 18f);

                                activeShotTeam = c.Team;
                                activeShotOrigin = c.BallPosition;
                                activeShotTick = currentTick;
                                activeShotSetPiece = isSetPiece;
                                activeShotRebound = isRebound;
                                activeShotBoxPass = isBoxPass;
                                passInFlightTeam = null;
                            }
                            else
                            {
                                passInFlightTeam = null;
                                activeShotTeam = null;
                            }
                        }
                        else if (c.Kind is BallContactKind.Collection or BallContactKind.Tackle)
                        {
                            passInFlightTeam = null;
                            if (c.Team == activeShotTeam) activeShotTeam = null;
                        }
                        else if (c.Kind == BallContactKind.Save)
                        {
                            passInFlightTeam = null;
                            if (c.IsParry) lastParryTick = currentTick;
                        }
                    }

                    if (passInFlightTeam.HasValue && currentTick - passInFlightTick > 360)
                        passInFlightTeam = null;
                    if (activeShotTeam.HasValue && currentTick - activeShotTick > 180)
                        activeShotTeam = null;

                    // 3. Beaten-presser ticks while defending a controlled carrier.
                    BallPossessionSnapshot poss = engine.Possession;
                    if (poss.State == BallControlState.Controlled &&
                        poss.PossessionTeam is TeamId carrierTeam &&
                        poss.ControllingPlayerId is int carrierId)
                    {
                        FootballerState? carrier = FindPlayerById(engine.Players, carrierId);
                        if (carrier is not null && carrier.IsActiveOnPitch)
                        {
                            TeamId defTeam = carrierTeam == TeamId.Home ? TeamId.Away : TeamId.Home;
                            seedControlledTicks++;

                            if (engine.GetBallResponder(defTeam) is int presserId)
                            {
                                FootballerState? presser = FindPlayerById(engine.Players, presserId);
                                if (presser is not null && presser.IsActiveOnPitch && presser.Team == defTeam)
                                {
                                    float homeDirX = engine.Rules.GetHomeAttackDirectionX();
                                    float defDirX = defTeam == TeamId.Home ? homeDirX : -homeDirX;
                                    Vector2 carrierXZ = new(carrier.Position.X, carrier.Position.Z);
                                    Vector2 ownGoalXZ = new(-defDirX * pitch.HalfLength, 0f);
                                    Vector2 toOwnGoal = SimMath.SafeNormalize(ownGoalXZ - carrierXZ, new Vector2(-defDirX, 0f));

                                    Vector2 presserXZ = new(presser.Position.X, presser.Position.Z);
                                    if (Vector2.Dot(presserXZ - carrierXZ, toOwnGoal) < -0.6f)
                                    {
                                        bool hasGoalSideTeammate = false;
                                        for (int pIdx = 0; pIdx < engine.Players.Count; pIdx++)
                                        {
                                            FootballerState mate = engine.Players[pIdx];
                                            if (mate.Team != defTeam || !mate.IsActiveOnPitch) continue;
                                            if (mate.Id == presserId || mate.Role == TacticalRole.Goalkeeper) continue;

                                            Vector2 mateXZ = new(mate.Position.X, mate.Position.Z);
                                            if (Vector2.Dot(mateXZ - carrierXZ, toOwnGoal) > 0f &&
                                                Vector2.Distance(mateXZ, carrierXZ) <= 6.0f)
                                            {
                                                hasGoalSideTeammate = true;
                                                break;
                                            }
                                        }

                                        if (hasGoalSideTeammate) seedBeatenTicks++;
                                    }
                                }
                            }
                        }
                    }

                    // 4. Sample unmarked box attackers and team compactness every 6 ticks.
                    if (currentTick % LineSampleInterval == 0 &&
                        engine.Tactics.ConfirmedPossessingTeam is TeamId possTeam)
                    {
                        TeamId defTeam = possTeam == TeamId.Home ? TeamId.Away : TeamId.Home;
                        float homeDirX = engine.Rules.GetHomeAttackDirectionX();
                        float defDirX = defTeam == TeamId.Home ? homeDirX : -homeDirX;
                        float ownGoalX = -defDirX * pitch.HalfLength;

                        int unmarkedInBox = 0;
                        float minX = float.MaxValue, maxX = float.MinValue;
                        float minZ = float.MaxValue, maxZ = float.MinValue;
                        int defOutfieldCount = 0;

                        for (int i = 0; i < engine.Players.Count; i++)
                        {
                            FootballerState p = engine.Players[i];
                            if (!p.IsActiveOnPitch || p.Role == TacticalRole.Goalkeeper) continue;

                            if (p.Team == defTeam)
                            {
                                defOutfieldCount++;
                                if (p.Position.X < minX) minX = p.Position.X;
                                if (p.Position.X > maxX) maxX = p.Position.X;
                                if (p.Position.Z < minZ) minZ = p.Position.Z;
                                if (p.Position.Z > maxZ) maxZ = p.Position.Z;
                            }
                            else
                            {
                                float depthFromGoal = (p.Position.X - ownGoalX) * defDirX;
                                if (depthFromGoal >= 0f && depthFromGoal <= pitch.PenaltyAreaLength &&
                                    MathF.Abs(p.Position.Z) <= pitch.PenaltyAreaWidth * 0.5f)
                                {
                                    float nearestDef = float.MaxValue;
                                    for (int j = 0; j < engine.Players.Count; j++)
                                    {
                                        FootballerState d = engine.Players[j];
                                        if (d.Team != defTeam || !d.IsActiveOnPitch || d.Role == TacticalRole.Goalkeeper) continue;
                                        float dist = Vector2.Distance(
                                            new Vector2(p.Position.X, p.Position.Z),
                                            new Vector2(d.Position.X, d.Position.Z));
                                        if (dist < nearestDef) nearestDef = dist;
                                    }

                                    if (nearestDef > 3.5f) unmarkedInBox++;
                                }
                            }
                        }

                        if (defOutfieldCount > 0)
                        {
                            seedDefSamples++;
                            seedUnmarkedBox += unmarkedInBox;
                            seedXSpanSum += (maxX - minX);
                            seedZSpanSum += (maxZ - minZ);
                        }
                    }
                }

                // 5. Rule events (goals conceded by range & type).
                IReadOnlyList<MatchRuleEvent> ruleEvents = engine.Rules.Events;
                while (ruleEventCursor < ruleEvents.Count)
                {
                    MatchRuleEvent ruleEv = ruleEvents[ruleEventCursor++];
                    if (ruleEv.EventType == "Goal")
                    {
                        seedGoals++;
                        totalGoals++;
                        TeamId scoringTeam = ruleEv.Team;
                        TeamId concedingTeam = scoringTeam == TeamId.Home ? TeamId.Away : TeamId.Home;
                        float homeDirX = engine.Rules.GetHomeAttackDirectionX();
                        float concedingDirX = concedingTeam == TeamId.Home ? homeDirX : -homeDirX;
                        float ownGoalX = -concedingDirX * pitch.HalfLength;

                        Vector3 shotOrigin = activeShotTeam == scoringTeam ? activeShotOrigin : ruleEv.Location;
                        float distToGoal = Vector2.Distance(new Vector2(shotOrigin.X, shotOrigin.Z), new Vector2(ownGoalX, 0f));
                        if (distToGoal < 8f) goalsUnder8m++;
                        else if (distToGoal <= 16f) goals8to16m++;
                        else goalsOver16m++;

                        if (activeShotTeam == scoringTeam)
                        {
                            if (activeShotSetPiece) goalsSetPiece++;
                            else if (activeShotRebound) goalsRebound++;
                            else if (activeShotBoxPass) goalsCutbackBoxPass++;
                            else goalsOpenPlay1v1++;
                        }
                        else
                        {
                            goalsOpenPlay1v1++;
                        }

                        activeShotTeam = null;
                        passInFlightTeam = null;
                    }
                }

                if (engine.Rules.Phase == MatchPhase.FullTime) break;
            }

            bool completed = engine.Rules.Phase == MatchPhase.FullTime;
            if (completed) matchesPlayed++;

            int seedPassesAtt = engine.Analytics.HomePassesAttempted + engine.Analytics.AwayPassesAttempted;
            int seedPassesComp = engine.Analytics.HomePassesCompleted + engine.Analytics.AwayPassesCompleted;
            int seedShots = engine.Analytics.HomeShots + engine.Analytics.AwayShots;

            totalTacklesRequested += seedTacklesReq;
            totalTacklesExecuted += seedTacklesExec;
            totalRefusedOutOfReach += seedOutOfReach;
            totalRefusedLostArbitration += seedLostArb;
            totalRefusedFacingAway += seedFacingAway;
            totalRefusedInRecovery += seedInRecovery;
            totalRefusedOther += seedOther;

            totalPassesAttempted += seedPassesAtt;
            totalPassesCompleted += seedPassesComp;
            totalPassInterceptions += seedInterceptions;
            totalShots += seedShots;
            totalShotBlocks += seedShotBlocks;
            totalGkSaves += seedGkSaves;

            totalControlledDefendingTicks += seedControlledTicks;
            totalBeatenPresserTicks += seedBeatenTicks;
            totalDefendingSamples += seedDefSamples;
            totalUnmarkedBoxAttackers += seedUnmarkedBox;
            totalXSpanSum += seedXSpanSum;
            totalZSpanSum += seedZSpanSum;

            double seedPassPct = seedPassesAtt > 0 ? 100.0 * seedPassesComp / seedPassesAtt : 0d;
            double seedUnmarkedMean = seedDefSamples > 0 ? (double)seedUnmarkedBox / seedDefSamples : 0d;
            double seedXSpan = seedDefSamples > 0 ? seedXSpanSum / seedDefSamples : 0d;
            double seedZSpan = seedDefSamples > 0 ? seedZSpanSum / seedDefSamples : 0d;

            Console.WriteLine();
            Console.WriteLine($"Seed {seed}: {(completed ? "FT" : "INCOMPLETE")} in {engine.CurrentTick} ticks | " +
                              $"score {engine.Analytics.HomeGoals}-{engine.Analytics.AwayGoals} ({seedGoals} goals) | " +
                              $"shots {seedShots}, blocks {seedShotBlocks}, saves {seedGkSaves}");
            Console.WriteLine($"  tackles : req {seedTacklesReq} exec {seedTacklesExec} | " +
                              $"refused OOR {seedOutOfReach}, LostArb {seedLostArb}, FacingAway {seedFacingAway}, InRec {seedInRecovery}");
            Console.WriteLine($"  passes  : {seedPassesComp}/{seedPassesAtt} ({seedPassPct:F1}%) | interceptions {seedInterceptions} | " +
                              $"beaten-presser {seedBeatenTicks}/{seedControlledTicks}");
            Console.WriteLine($"  shape   : unmarked-in-box {seedUnmarkedMean:F2}/sample | " +
                              $"compactness X {seedXSpan:F1} m, Z {seedZSpan:F1} m");
        }

        Console.WriteLine();
        Console.WriteLine($"=== Totals over {seedCount} seeds ({matchesPlayed} completed) ===");
        if (matchesPlayed == 0)
        {
            Console.WriteLine("No completed match to measure.");
            return false;
        }

        double tackleSuccessPct = totalTacklesRequested > 0 ? 100.0 * totalTacklesExecuted / totalTacklesRequested : 0d;
        double passCompletionPct = totalPassesAttempted > 0 ? 100.0 * totalPassesCompleted / totalPassesAttempted : 0d;
        double beatenPresserPct = totalControlledDefendingTicks > 0
            ? 100.0 * totalBeatenPresserTicks / totalControlledDefendingTicks
            : 0d;
        double unmarkedMean = totalDefendingSamples > 0 ? (double)totalUnmarkedBoxAttackers / totalDefendingSamples : 0d;
        double xSpanMean = totalDefendingSamples > 0 ? totalXSpanSum / totalDefendingSamples : 0d;
        double zSpanMean = totalDefendingSamples > 0 ? totalZSpanSum / totalDefendingSamples : 0d;

        Console.WriteLine($"Tackles requested  : {totalTacklesRequested} | executed {totalTacklesExecuted} ({tackleSuccessPct:F1}%)");
        Console.WriteLine($"Tackles refused    : OutOfReach {totalRefusedOutOfReach}, LostArbitration {totalRefusedLostArbitration}, " +
                          $"FacingAway {totalRefusedFacingAway}, InRecovery {totalRefusedInRecovery}, Other {totalRefusedOther}");
        Console.WriteLine($"Pass completion    : {totalPassesCompleted}/{totalPassesAttempted} ({passCompletionPct:F1}%) | " +
                          $"interceptions {totalPassInterceptions}");
        long totalMissedOrOther = Math.Max(0, totalShots - totalShotBlocks - totalGkSaves - totalGoals);
        Console.WriteLine($"Shots & blocks     : {totalShots} shots | {totalShotBlocks} outfield blocks | {totalGkSaves} GK saves | {totalGoals} goals | {totalMissedOrOther} wide/other");
        Console.WriteLine($"Goals by range     : <8m {goalsUnder8m} | 8-16m {goals8to16m} | >16m {goalsOver16m}");
        Console.WriteLine($"Goals by type      : 1v1 {goalsOpenPlay1v1} | cutback/box {goalsCutbackBoxPass} | " +
                          $"rebound {goalsRebound} | set-piece {goalsSetPiece}");
        Console.WriteLine($"Beaten-presser     : {totalBeatenPresserTicks}/{totalControlledDefendingTicks} ticks ({beatenPresserPct:F2}%)");
        Console.WriteLine($"Unmarked box atk   : {unmarkedMean:F2} mean/sample (over {totalDefendingSamples} samples)");
        Console.WriteLine($"Defending span     : X {xSpanMean:F1} m | Z {zSpanMean:F1} m");

        bool ok = matchesPlayed == seedCount;
        Console.WriteLine(ok ? "RESULT: PASS -- defense diagnostic complete" : "RESULT: FAIL -- incomplete matches");
        return ok;
    }
}
