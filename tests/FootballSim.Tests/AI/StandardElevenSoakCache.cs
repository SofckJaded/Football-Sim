using System;
using System.Numerics;
using System.Threading;
using FootballSim;
using FootballSim.AI;
using FootballSim.Core;
using FootballSim.Locomotion;
using FootballSim.Tactics;

namespace FootballSim.Tests.AI;

/// <summary>
/// Shared, read-only metrics from the canonical 10-minute (36,000-tick) 11v11 soak
/// (<c>Seed = 20260818UL</c>, default <see cref="PreMatchConfig"/>). Five regression gates
/// inspect different invariants of this exact deterministic simulation; computing it once per
/// test process eliminates 126,000 redundant ticks without altering any assertion or engine state.
/// Computed lazily so fast-filtered runs (<c>Category!=Slow</c>) pay zero cost.
/// </summary>
internal static class StandardElevenSoakCache
{
    public const ulong CanonicalSeed = 20260818UL;

    private static readonly PitchDimensions Pitch = new();

    private static readonly Lazy<StandardElevenSoakMetrics> Cached =
        new(RunSoak, LazyThreadSafetyMode.ExecutionAndPublication);

    public static StandardElevenSoakMetrics Get() => Cached.Value;

    private static StandardElevenSoakMetrics RunSoak()
    {
        var engine = new MatchSimulationEngine(new PreMatchConfig
        {
            Seed = CanonicalSeed,
            PlayersPerTeam = 11
        });

        // Stamina metrics (every 60 ticks, 1..36_000).
        float minWideStamina = 1.0f;

        // Compactness, body-vs-band gap, markers, and CB overrun metrics (every 30 ticks, 1..36_000).
        double spanSum = 0.0;
        int spanSamples = 0;
        double gapSum = 0.0;
        float worstGap = 0f;
        int gapSamples = 0;
        int markerTotal = 0;
        int markerSamples = 0;
        double overrunSum = 0.0;
        int cbSamples = 0;
        int severeOverrunSamples = 0;

        // Flat offside-line metrics (every 15 ticks, 1..18_000).
        float worstTargetSpread = 0f;
        double bodySpreadSum = 0.0;
        double cbPairSpreadSum = 0.0;
        int lineGroupSamples = 0;
        int cbPairSamples = 0;

        // Corridor retention metrics (every 30 ticks, 1..36_000).
        int wideSamples = 0;
        int wrongFlankSamples = 0;

        for (int tick = 1; tick <= 36_000; tick++)
        {
            engine.StepTick();

            if (tick <= 18_000 && tick % 15 == 0)
            {
                float homeDirX = engine.Rules.GetHomeAttackDirectionX();
                SampleLine(TeamId.Home, homeDirX);
                SampleLine(TeamId.Away, -homeDirX);
            }

            if (tick % 30 == 0)
            {
                float homeDirX = engine.Rules.GetHomeAttackDirectionX();
                SampleTeam(TeamId.Home, homeDirX);
                SampleTeam(TeamId.Away, -homeDirX);
                SampleCorridors(TeamId.Home, homeDirX);
                SampleCorridors(TeamId.Away, -homeDirX);
            }

            if (tick % 60 == 0)
            {
                foreach (FootballerState p in engine.Players)
                {
                    if (!p.IsActiveOnPitch) continue;
                    if (p.Role is TacticalRole.FullBack or TacticalRole.Winger)
                        minWideStamina = MathF.Min(minWideStamina, p.MaxStamina01);
                }
            }
        }

        return new StandardElevenSoakMetrics(
            MinWideStamina: minWideStamina,
            MeanSpan: spanSum / spanSamples,
            MeanGap: gapSum / gapSamples,
            WorstGap: worstGap,
            MeanMarkers: (double)markerTotal / markerSamples,
            CbSamples: cbSamples,
            MeanOverrun: overrunSum / cbSamples,
            SevereOverrunRate: (double)severeOverrunSamples / cbSamples,
            LineGroupSamples: lineGroupSamples,
            CbPairSamples: cbPairSamples,
            WorstTargetSpread: worstTargetSpread,
            MeanBodySpread: bodySpreadSum / lineGroupSamples,
            MeanCbPairSpread: cbPairSpreadSum / cbPairSamples,
            HomeFormationReassignments: engine.Tactics.HomeFormation.Reassignments,
            AwayFormationReassignments: engine.Tactics.AwayFormation.Reassignments,
            WideSamples: wideSamples,
            WrongFlankSamples: wrongFlankSamples);

        void SampleTeam(TeamId team, float attackDirX)
        {
            DefensiveLineBand band = engine.TeamJobs.LineBandOf(team);
            if (!band.IsValid) return;

            float minProj = float.MaxValue;
            float maxProj = float.MinValue;
            int markers = 0;
            Vector2 ballXZ = new(engine.Ball.Position.X, engine.Ball.Position.Z);
            float ballProj = engine.Ball.Position.X * attackDirX;

            foreach (FootballerState p in engine.Players)
            {
                if (p.Team != team || !p.IsActiveOnPitch || p.Role == TacticalRole.Goalkeeper) continue;
                float proj = p.Position.X * attackDirX;
                minProj = MathF.Min(minProj, proj);
                maxProj = MathF.Max(maxProj, proj);

                TeamJobAssignment? duty = engine.TeamJobs.Get(p.Id);
                if (duty is { Job: TacticalJob.Marker }) markers++;

                if (p.Role is TacticalRole.CenterBack or TacticalRole.FullBack &&
                    duty is { Job: TacticalJob.DefensiveLine })
                {
                    float targetProj = DefensiveLineModel.ProjForPlayer(band, p, ballXZ);
                    float gap = MathF.Abs(proj - targetProj);
                    gapSum += gap;
                    gapSamples++;
                    if (gap > worstGap) worstGap = gap;
                }

                if (p.Role == TacticalRole.CenterBack && ballProj > -Pitch.HalfLength + 18.0f)
                {
                    float overrun = MathF.Max(0f, proj - band.MaxProjX);
                    overrunSum += overrun;
                    cbSamples++;
                    if (overrun > 8.0f) severeOverrunSamples++;
                }
            }

            spanSum += maxProj - minProj;
            spanSamples++;
            markerTotal += markers;
            markerSamples++;
        }

        void SampleLine(TeamId team, float attackDirX)
        {
            DefensiveLineBand band = engine.TeamJobs.LineBandOf(team);
            if (!band.IsValid) return;

            float ballProj = engine.Ball.Position.X * attackDirX;
            if (ballProj <= -Pitch.HalfLength + 18.0f) return;

            float minTarget = float.MaxValue;
            float maxTarget = float.MinValue;
            float bodyOffsetSum = 0f;
            float minCbBody = float.MaxValue;
            float maxCbBody = float.MinValue;
            int cbCount = 0;
            int count = 0;

            foreach (FootballerState p in engine.Players)
            {
                if (p.Team != team || !p.IsActiveOnPitch) continue;
                TeamJobAssignment? duty = engine.TeamJobs.Get(p.Id);
                if (duty is not { Job: TacticalJob.DefensiveLine }) continue;

                float bodyProj = p.Position.X * attackDirX;
                float targetProj = duty.Value.Anchor.X * attackDirX;
                minTarget = MathF.Min(minTarget, targetProj);
                maxTarget = MathF.Max(maxTarget, targetProj);
                bodyOffsetSum += MathF.Abs(bodyProj - band.ProjX);
                if (p.Role == TacticalRole.CenterBack)
                {
                    minCbBody = MathF.Min(minCbBody, bodyProj);
                    maxCbBody = MathF.Max(maxCbBody, bodyProj);
                    cbCount++;
                }
                count++;
            }

            if (count >= 2)
            {
                worstTargetSpread = MathF.Max(worstTargetSpread, maxTarget - minTarget);
                bodySpreadSum += bodyOffsetSum / count;
                lineGroupSamples++;
            }
            if (cbCount >= 2)
            {
                cbPairSpreadSum += maxCbBody - minCbBody;
                cbPairSamples++;
            }
        }

        void SampleCorridors(TeamId team, float attackDirX)
        {
            TeamFormation formation = engine.Tactics.FormationFor(team);
            foreach (FootballerState p in engine.Players)
            {
                if (p.Team != team || !p.IsActiveOnPitch) continue;
                if (p.Role is not (TacticalRole.FullBack or TacticalRole.Winger or TacticalRole.CenterBack)) continue;
                if (!formation.TryGet(p.Id, out NominalSlot slot)) continue;
                if (MathF.Abs(slot.NormZ) <= 0.1f) continue;

                wideSamples++;
                if ((slot.NormZ * attackDirX) * p.Position.Z < 0f && MathF.Abs(p.Position.Z) > 4.0f)
                    wrongFlankSamples++;
            }
        }
    }
}

internal readonly record struct StandardElevenSoakMetrics(
    float MinWideStamina,
    double MeanSpan,
    double MeanGap,
    float WorstGap,
    double MeanMarkers,
    int CbSamples,
    double MeanOverrun,
    double SevereOverrunRate,
    int LineGroupSamples,
    int CbPairSamples,
    float WorstTargetSpread,
    double MeanBodySpread,
    double MeanCbPairSpread,
    int HomeFormationReassignments,
    int AwayFormationReassignments,
    int WideSamples,
    int WrongFlankSamples);
