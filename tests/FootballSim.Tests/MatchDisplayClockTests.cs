using FootballSim.Core;
using Xunit;

namespace FootballSim.Tests;

public sealed class MatchDisplayClockTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(15)]
    [InlineData(45)]
    public void FirstHalf_MidpointAndEnd_ScaleAccuratelyAcrossHalfLengths(int halfMinutes)
    {
        float halfSeconds = halfMinutes * 60f;

        MatchDisplayClockSnapshot kickoff = MatchDisplayClock.Evaluate(0f, halfSeconds, MatchPeriod.FirstHalf, MatchPhase.FirstHalf);
        Assert.Equal("00:00", kickoff.MainClock);
        Assert.False(kickoff.HasAddedTime);
        Assert.Equal("1ST", kickoff.HalfBadge);

        MatchDisplayClockSnapshot mid = MatchDisplayClock.Evaluate(halfSeconds * 0.5f, halfSeconds, MatchPeriod.FirstHalf, MatchPhase.FirstHalf);
        Assert.Equal("22:30", mid.MainClock);
        Assert.False(mid.HasAddedTime);
        Assert.Equal("1ST", mid.HalfBadge);
        Assert.Equal("23'", MatchDisplayClock.FormatMatchMinute(halfSeconds * 0.5f, halfSeconds, MatchPeriod.FirstHalf, MatchPhase.FirstHalf));

        MatchDisplayClockSnapshot end = MatchDisplayClock.Evaluate(halfSeconds, halfSeconds, MatchPeriod.FirstHalf, MatchPhase.FirstHalf);
        Assert.Equal("45:00", end.MainClock);
        Assert.False(end.HasAddedTime);
        Assert.Equal("1ST", end.HalfBadge);
        Assert.Equal("45'", MatchDisplayClock.FormatMatchMinute(halfSeconds, halfSeconds, MatchPeriod.FirstHalf, MatchPhase.FirstHalf));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(8)]
    [InlineData(15)]
    [InlineData(45)]
    public void SecondHalf_StartMidpointAndEnd_ProgressFrom45To90(int halfMinutes)
    {
        float halfSeconds = halfMinutes * 60f;

        MatchDisplayClockSnapshot start = MatchDisplayClock.Evaluate(halfSeconds, halfSeconds, MatchPeriod.SecondHalf, MatchPhase.SecondHalf);
        Assert.Equal("45:00", start.MainClock);
        Assert.False(start.HasAddedTime);
        Assert.Equal("2ND", start.HalfBadge);

        MatchDisplayClockSnapshot mid = MatchDisplayClock.Evaluate(halfSeconds * 1.5f, halfSeconds, MatchPeriod.SecondHalf, MatchPhase.SecondHalf);
        Assert.Equal("67:30", mid.MainClock);
        Assert.False(mid.HasAddedTime);
        Assert.Equal("2ND", mid.HalfBadge);
        Assert.Equal("68'", MatchDisplayClock.FormatMatchMinute(halfSeconds * 1.5f, halfSeconds, MatchPeriod.SecondHalf, MatchPhase.SecondHalf));

        MatchDisplayClockSnapshot end = MatchDisplayClock.Evaluate(halfSeconds * 2f, halfSeconds, MatchPeriod.SecondHalf, MatchPhase.SecondHalf);
        Assert.Equal("90:00", end.MainClock);
        Assert.False(end.HasAddedTime);
        Assert.Equal("2ND", end.HalfBadge);
        Assert.Equal("90'", MatchDisplayClock.FormatMatchMinute(halfSeconds * 2f, halfSeconds, MatchPeriod.SecondHalf, MatchPhase.SecondHalf));
    }

    [Fact]
    public void HalfTimeAndFullTime_DisplayFixedRegulationBoundariesAndBadges()
    {
        MatchDisplayClockSnapshot ht = MatchDisplayClock.Evaluate(245f, 240f, MatchPeriod.FirstHalf, MatchPhase.HalfTime);
        Assert.Equal("45:00", ht.MainClock);
        Assert.False(ht.HasAddedTime);
        Assert.Equal(string.Empty, ht.AddedTime);
        Assert.Equal("HT", ht.HalfBadge);
        Assert.Equal("45'", MatchDisplayClock.FormatMatchMinute(245f, 240f, MatchPeriod.FirstHalf, MatchPhase.HalfTime));

        MatchDisplayClockSnapshot ft = MatchDisplayClock.Evaluate(490f, 240f, MatchPeriod.SecondHalf, MatchPhase.FullTime);
        Assert.Equal("90:00", ft.MainClock);
        Assert.False(ft.HasAddedTime);
        Assert.Equal(string.Empty, ft.AddedTime);
        Assert.Equal("FT", ft.HalfBadge);
        Assert.Equal("90'", MatchDisplayClock.FormatMatchMinute(490f, 240f, MatchPeriod.SecondHalf, MatchPhase.FullTime));
    }

    [Fact]
    public void StoppageTime_HoldsRegulationClockAndFormatsAddedTimePillAndMinute()
    {
        // 45-min half (1:1 real time): 45:00 + 75s = +01:15 (45+2')
        MatchDisplayClockSnapshot firstHalfAdded = MatchDisplayClock.Evaluate(2775f, 2700f, MatchPeriod.FirstHalf, MatchPhase.FirstHalf);
        Assert.Equal("45:00", firstHalfAdded.MainClock);
        Assert.True(firstHalfAdded.HasAddedTime);
        Assert.Equal("+01:15", firstHalfAdded.AddedTime);
        Assert.Equal("1ST", firstHalfAdded.HalfBadge);
        Assert.Equal("45+2'", MatchDisplayClock.FormatMatchMinute(2775f, 2700f, MatchPeriod.FirstHalf, MatchPhase.FirstHalf));

        // 4-min half (scale = 11.25x): 4s past 4:00 = +45s (+00:45, 45+1')
        MatchDisplayClockSnapshot shortHalfAdded = MatchDisplayClock.Evaluate(244f, 240f, MatchPeriod.FirstHalf, MatchPhase.FirstHalf);
        Assert.Equal("45:00", shortHalfAdded.MainClock);
        Assert.True(shortHalfAdded.HasAddedTime);
        Assert.Equal("+00:45", shortHalfAdded.AddedTime);
        Assert.Equal("45+1'", MatchDisplayClock.FormatMatchMinute(244f, 240f, MatchPeriod.FirstHalf, MatchPhase.FirstHalf));

        // Second half stoppage on 45-min half: 90:00 + 125s = +02:05 (90+3')
        MatchDisplayClockSnapshot secondHalfAdded = MatchDisplayClock.Evaluate(5525f, 2700f, MatchPeriod.SecondHalf, MatchPhase.SecondHalf);
        Assert.Equal("90:00", secondHalfAdded.MainClock);
        Assert.True(secondHalfAdded.HasAddedTime);
        Assert.Equal("+02:05", secondHalfAdded.AddedTime);
        Assert.Equal("2ND", secondHalfAdded.HalfBadge);
        Assert.Equal("90+3'", MatchDisplayClock.FormatMatchMinute(5525f, 2700f, MatchPeriod.SecondHalf, MatchPhase.SecondHalf));
    }

    [Fact]
    public void StoppagesDuringSecondHalf_PreserveSecondHalfClock()
    {
        // Corner kick in second half at 6:00 of an 8-min match (4-min halves) -> 67:30, 2ND
        MatchDisplayClockSnapshot snap = MatchDisplayClock.Evaluate(360f, 240f, MatchPeriod.SecondHalf, MatchPhase.CornerKick);
        Assert.Equal("67:30", snap.MainClock);
        Assert.Equal("2ND", snap.HalfBadge);
        Assert.Equal("68'", MatchDisplayClock.FormatMatchMinute(360f, 240f, MatchPeriod.SecondHalf, MatchPhase.CornerKick));
    }

    [Fact]
    public void FortyFiveMinuteHalf_RunsOneToOneRealTime()
    {
        MatchDisplayClockSnapshot first = MatchDisplayClock.Evaluate(1234f, 2700f, MatchPeriod.FirstHalf, MatchPhase.FirstHalf);
        Assert.Equal("20:34", first.MainClock);
        Assert.Equal("21'", MatchDisplayClock.FormatMatchMinute(1234f, 2700f, MatchPeriod.FirstHalf, MatchPhase.FirstHalf));

        MatchDisplayClockSnapshot second = MatchDisplayClock.Evaluate(4650f, 2700f, MatchPeriod.SecondHalf, MatchPhase.SecondHalf);
        Assert.Equal("77:30", second.MainClock);
        Assert.Equal("78'", MatchDisplayClock.FormatMatchMinute(4650f, 2700f, MatchPeriod.SecondHalf, MatchPhase.SecondHalf));
    }

    [Fact]
    public void FormatClockWithRaw_IncludesBothBroadcastAndRawTime()
    {
        string text = MatchDisplayClock.FormatClockWithRaw(120f, 240f, MatchPeriod.FirstHalf, MatchPhase.FirstHalf);
        Assert.Equal("22:30 (raw 02:00)", text);
    }

    [Fact]
    public void ClampsInvalidInputsSafely()
    {
        MatchDisplayClockSnapshot neg = MatchDisplayClock.Evaluate(-10f, 0f, MatchPeriod.FirstHalf, MatchPhase.PreKickoff);
        Assert.Equal("00:00", neg.MainClock);
        Assert.Equal("1ST", neg.HalfBadge);
        Assert.False(neg.HasAddedTime);
    }
}
