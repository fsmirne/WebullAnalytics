using WebullAnalytics.AI;
using Xunit;

namespace WebullAnalytics.Tests.AI;

// The live loop ticks on the clock's slots, so the opener's minute-boundary decisions fall where the backtest's do.
public class WatchClockTests
{
	private static readonly DateTime Day = new(2026, 12, 4);

	[Theory]
	[InlineData("09:30:30.000", 15, "09:30:45.000")]
	[InlineData("09:30:44.990", 15, "09:30:45.000")]
	[InlineData("09:30:45.000", 15, "09:31:00.000")]   // strictly after: a tick on its slot schedules the next one
	[InlineData("09:30:59.200", 5, "09:31:00.000")]
	[InlineData("09:31:00.400", 60, "09:32:00.000")]  // a tick that ran late keeps the grid, it does not shift it
	[InlineData("09:59:10.000", 120, "10:00:00.000")]
	public void NextSlotIsTheNextMultipleOfTheIntervalFromMidnight(string now, int seconds, string expected)
	{
		Assert.Equal(Day + TimeSpan.Parse(expected), WatchClock.NextSlot(Day + TimeSpan.Parse(now), TimeSpan.FromSeconds(seconds)));
	}

	[Fact]
	public void SlotAtOrAfterKeepsAnInstantOnItsSlot()
	{
		Assert.Equal(Day.AddHours(10), WatchClock.SlotAtOrAfter(Day.AddHours(10), TimeSpan.FromMinutes(1)));
		Assert.Equal(Day.AddHours(10).AddMinutes(1), WatchClock.SlotAtOrAfter(Day.AddHours(10).AddMilliseconds(1), TimeSpan.FromMinutes(1)));
	}

	[Theory]
	[InlineData("09:31:00.000", 60, 60, "09:31:00.000", "09:31:00.000")]   // startTime on a minute: tick and opener both at it, not one slot later each
	[InlineData("09:31:00.000", 5, 60, "09:31:00.000", "09:31:00.000")]
	[InlineData("09:30:12.300", 5, 60, "09:30:15.000", "09:31:00.000")]   // launched mid-minute: first tick on the next management slot, opener on the next minute
	[InlineData("09:30:12.300", 60, 60, "09:31:00.000", "09:31:00.000")]
	public void FirstSlotsComeFromTheIntendedStart(string start, int manage, int opener, string tick, string openerAt)
	{
		var (firstTick, firstOpener) = WatchClock.FirstSlots(Day + TimeSpan.Parse(start), TimeSpan.FromSeconds(manage), TimeSpan.FromSeconds(opener));
		Assert.Equal(Day + TimeSpan.Parse(tick), firstTick);
		Assert.Equal(Day + TimeSpan.Parse(openerAt), firstOpener);
	}

	[Fact]
	public void MinuteOfIsTheBoundaryAtOrBefore()
	{
		Assert.Equal(Day.AddHours(10).AddMinutes(9), WatchClock.MinuteOf(Day.AddHours(10).AddMinutes(9).AddSeconds(35.5)));
		Assert.Equal(Day.AddHours(10), WatchClock.MinuteOf(Day.AddHours(10)));
	}

	[Theory]
	[InlineData("09:30:00", false)]
	[InlineData("09:30:59", false)]
	[InlineData("09:31:00", true)]
	public void TheSessionsFirstDecisionWaitsForTheFirstClosedBar(string etTime, bool expected) => Assert.Equal(expected, WatchClock.HasClosedSessionBar(TimeSpan.Parse(etTime)));

	[Theory]
	[InlineData(5, true)]
	[InlineData(15, true)]
	[InlineData(60, true)]
	[InlineData(120, true)]
	[InlineData(7, false)]
	[InlineData(45, false)]
	[InlineData(90, false)]
	public void LandsOnMinutesWhenItDividesAMinuteOrIsWholeMinutes(int seconds, bool expected) => Assert.Equal(expected, WatchClock.LandsOnMinutes(seconds));
}
