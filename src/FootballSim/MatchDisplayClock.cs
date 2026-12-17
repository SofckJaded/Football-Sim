using System;

namespace FootballSim.Core;

/// <summary>
/// Read-only presentation projection of the accelerated 90-minute football broadcast clock.
/// Produced by <see cref="MatchDisplayClock"/> without mutating or feeding back into simulation state.
/// </summary>
public readonly record struct MatchDisplayClockSnapshot(
    string MainClock,
    string AddedTime,
    bool HasAddedTime,
    string HalfBadge,
    int RegulationSeconds,
    int AddedSeconds,
    float ScaledTotalSeconds,
    float RawClockSeconds);

/// <summary>
/// Pure, Godot-free, deterministic accelerated 90-minute football broadcast clock projection.
/// Maps exact simulation time (<c>0..halfDurationSeconds</c> per half) onto regulation football time
/// (<c>00:00..45:00</c> first half, <c>45:00..90:00</c> second half, plus stoppage time when exceeded).
/// </summary>
public static class MatchDisplayClock
{
    /// <summary>Regulation duration of one football half in seconds (45 minutes).</summary>
    public const float RegulationHalfSeconds = 45f * 60f;

    /// <summary>Regulation duration of a full football match in seconds (90 minutes).</summary>
    public const float RegulationFullSeconds = 90f * 60f;

    private const float StoppageEpsilonSeconds = 0.001f;

    /// <summary>
    /// Computes the raw integer clock components without allocating strings, enabling zero-allocation
    /// change detection in per-frame HUD rendering.
    /// </summary>
    public static void EvaluateNumeric(
        float rawClockSeconds,
        float halfDurationSeconds,
        MatchPeriod period,
        MatchPhase phase,
        out int regulationSeconds,
        out int addedSeconds,
        out bool hasAddedTime,
        out float scaledTotalSeconds,
        out string halfBadge)
    {
        float safeHalf = float.IsFinite(halfDurationSeconds) ? MathF.Max(1f, halfDurationSeconds) : 240f;
        float safeRaw = float.IsFinite(rawClockSeconds) ? MathF.Max(0f, rawClockSeconds) : 0f;
        float scale = RegulationHalfSeconds / safeHalf;

        if (phase == MatchPhase.FullTime)
        {
            regulationSeconds = (int)RegulationFullSeconds;
            addedSeconds = 0;
            hasAddedTime = false;
            scaledTotalSeconds = RegulationFullSeconds;
            halfBadge = "FT";
            return;
        }

        if (phase == MatchPhase.HalfTime)
        {
            regulationSeconds = (int)RegulationHalfSeconds;
            addedSeconds = 0;
            hasAddedTime = false;
            scaledTotalSeconds = RegulationHalfSeconds;
            halfBadge = "HT";
            return;
        }

        bool isSecondHalf = phase == MatchPhase.SecondHalf || period == MatchPeriod.SecondHalf;
        if (isSecondHalf)
        {
            float secondHalfRaw = MathF.Max(0f, safeRaw - safeHalf);
            float scaled = RegulationHalfSeconds + secondHalfRaw * scale;
            scaledTotalSeconds = scaled;
            halfBadge = "2ND";

            if (scaled <= RegulationFullSeconds + StoppageEpsilonSeconds)
            {
                regulationSeconds = Math.Clamp((int)MathF.Floor(scaled + StoppageEpsilonSeconds), (int)RegulationHalfSeconds, (int)RegulationFullSeconds);
                addedSeconds = 0;
                hasAddedTime = false;
            }
            else
            {
                regulationSeconds = (int)RegulationFullSeconds;
                addedSeconds = Math.Max(1, (int)MathF.Floor(scaled - RegulationFullSeconds));
                hasAddedTime = true;
            }
            return;
        }

        {
            float scaled = safeRaw * scale;
            scaledTotalSeconds = scaled;
            halfBadge = "1ST";

            if (scaled <= RegulationHalfSeconds + StoppageEpsilonSeconds)
            {
                regulationSeconds = Math.Clamp((int)MathF.Floor(scaled + StoppageEpsilonSeconds), 0, (int)RegulationHalfSeconds);
                addedSeconds = 0;
                hasAddedTime = false;
            }
            else
            {
                regulationSeconds = (int)RegulationHalfSeconds;
                addedSeconds = Math.Max(1, (int)MathF.Floor(scaled - RegulationHalfSeconds));
                hasAddedTime = true;
            }
        }
    }

    /// <summary>
    /// Evaluates the broadcast clock display snapshot for the given simulation clock, half length,
    /// tracked match period, and phase.
    /// </summary>
    public static MatchDisplayClockSnapshot Evaluate(
        float rawClockSeconds,
        float halfDurationSeconds,
        MatchPeriod period,
        MatchPhase phase)
    {
        float safeRaw = float.IsFinite(rawClockSeconds) ? MathF.Max(0f, rawClockSeconds) : 0f;
        EvaluateNumeric(
            safeRaw,
            halfDurationSeconds,
            period,
            phase,
            out int regulationSeconds,
            out int addedSeconds,
            out bool hasAddedTime,
            out float scaledTotalSeconds,
            out string halfBadge);

        string mainClock = FormatMmSs(regulationSeconds);
        string addedTime = hasAddedTime ? $"+{FormatMmSs(addedSeconds)}" : string.Empty;

        return new MatchDisplayClockSnapshot(
            MainClock: mainClock,
            AddedTime: addedTime,
            HasAddedTime: hasAddedTime,
            HalfBadge: halfBadge,
            RegulationSeconds: regulationSeconds,
            AddedSeconds: addedSeconds,
            ScaledTotalSeconds: scaledTotalSeconds,
            RawClockSeconds: safeRaw);
    }

    /// <summary>
    /// Convenience overload inferring <see cref="MatchPeriod"/> from <paramref name="phase"/>.
    /// Prefer the 4-argument overload whenever <see cref="MatchPeriod"/> is available so stoppages
    /// in the second half stay in the 45:00–90:00 range.
    /// </summary>
    public static MatchDisplayClockSnapshot Evaluate(
        float rawClockSeconds,
        float halfDurationSeconds,
        MatchPhase phase)
    {
        MatchPeriod inferredPeriod = phase is MatchPhase.SecondHalf or MatchPhase.FullTime
            ? MatchPeriod.SecondHalf
            : MatchPeriod.FirstHalf;
        return Evaluate(rawClockSeconds, halfDurationSeconds, inferredPeriod, phase);
    }

    /// <summary>
    /// Formats a broadcast match minute string such as <c>"23'"</c>, <c>"45+1'"</c>, <c>"78'"</c>,
    /// or <c>"90+2'"</c> for goal scorers, pause summaries, and substitution notifications.
    /// </summary>
    public static string FormatMatchMinute(
        float rawClockSeconds,
        float halfDurationSeconds,
        MatchPeriod period,
        MatchPhase phase = MatchPhase.FirstHalf)
    {
        if (phase == MatchPhase.HalfTime) return "45'";
        if (phase == MatchPhase.FullTime) return "90'";

        float safeHalf = float.IsFinite(halfDurationSeconds) ? MathF.Max(1f, halfDurationSeconds) : 240f;
        float safeRaw = float.IsFinite(rawClockSeconds) ? MathF.Max(0f, rawClockSeconds) : 0f;
        float scale = RegulationHalfSeconds / safeHalf;

        bool isSecondHalf = phase == MatchPhase.SecondHalf || period == MatchPeriod.SecondHalf;
        if (isSecondHalf)
        {
            float secondHalfRaw = MathF.Max(0f, safeRaw - safeHalf);
            float scaled = RegulationHalfSeconds + secondHalfRaw * scale;
            if (scaled > RegulationFullSeconds + StoppageEpsilonSeconds)
            {
                int addedMinutes = Math.Max(1, (int)MathF.Ceiling((scaled - RegulationFullSeconds) / 60f));
                return $"90+{addedMinutes}'";
            }

            if (scaled >= RegulationFullSeconds - StoppageEpsilonSeconds)
            {
                return "90'";
            }

            int minute = Math.Clamp((int)MathF.Floor(scaled / 60f) + 1, 46, 90);
            return $"{minute}'";
        }
        else
        {
            float scaled = safeRaw * scale;
            if (scaled > RegulationHalfSeconds + StoppageEpsilonSeconds)
            {
                int addedMinutes = Math.Max(1, (int)MathF.Ceiling((scaled - RegulationHalfSeconds) / 60f));
                return $"45+{addedMinutes}'";
            }

            if (scaled >= RegulationHalfSeconds - StoppageEpsilonSeconds)
            {
                return "45'";
            }

            int minute = Math.Clamp((int)MathF.Floor(scaled / 60f) + 1, 1, 45);
            return $"{minute}'";
        }
    }

    /// <summary>Formats raw simulation seconds as <c>MM:SS</c>.</summary>
    public static string FormatRawClock(float rawClockSeconds)
    {
        float safeRaw = float.IsFinite(rawClockSeconds) ? MathF.Max(0f, rawClockSeconds) : 0f;
        return FormatMmSs((int)MathF.Floor(safeRaw));
    }

    /// <summary>
    /// Formats both accelerated broadcast time and raw simulation seconds for developer overlays
    /// (e.g. <c>"22:30 (raw 02:00)"</c> or <c>"45:00+01:15 (raw 04:07)"</c>).
    /// </summary>
    public static string FormatClockWithRaw(
        float rawClockSeconds,
        float halfDurationSeconds,
        MatchPeriod period,
        MatchPhase phase)
    {
        MatchDisplayClockSnapshot snap = Evaluate(rawClockSeconds, halfDurationSeconds, period, phase);
        string raw = FormatRawClock(rawClockSeconds);
        return snap.HasAddedTime
            ? $"{snap.MainClock}{snap.AddedTime} (raw {raw})"
            : $"{snap.MainClock} (raw {raw})";
    }

    /// <summary>Formats non-negative whole seconds as <c>MM:SS</c>.</summary>
    public static string FormatMmSs(int totalSeconds)
    {
        int clamped = Math.Max(0, totalSeconds);
        int minutes = clamped / 60;
        int seconds = clamped % 60;
        return $"{minutes:D2}:{seconds:D2}";
    }
}
