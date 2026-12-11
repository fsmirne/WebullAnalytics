namespace WebullAnalytics.AI;

/// <summary>
/// The live loop's clock, on the backtest's grid. The backtest decides at minute boundaries: an entry at minute M reads the book, spot,
/// tape and VIX as they stood at the boundary that closed M, the minute bars that closed by then and no part of the next one. A live
/// loop ticking at a fixed rate from whenever it started decided 12–36 s into each minute instead, on a forming bar the backtest never
/// sees, and its confirmations landed on different minutes and strikes than the backtest's (SPXW 2026-12-04, SPY.DC2 2026-11). So ticks
/// fall on wall-clock slots — multiples of the interval counted from midnight, which for an interval that divides a minute include every
/// minute boundary — and the opener runs on minute boundaries only, reading its bar inputs as of that boundary (<see cref="MinuteOf"/>).
/// </summary>
internal static class WatchClock
{
	/// <summary>The first slot strictly after <paramref name="now"/>: a multiple of <paramref name="interval"/> counted from <paramref name="now"/>'s midnight.</summary>
	internal static DateTime NextSlot(DateTime now, TimeSpan interval)
	{
		var sinceMidnight = (now - now.Date).Ticks;
		return now.Date.AddTicks((sinceMidnight / interval.Ticks + 1) * interval.Ticks);
	}

	/// <summary>The last slot at or before <paramref name="now"/>: the decision instant of a tick that woke at or after its slot.</summary>
	internal static DateTime SlotOf(DateTime now, TimeSpan interval) => now.Date.AddTicks((now - now.Date).Ticks / interval.Ticks * interval.Ticks);

	/// <summary>The first slot at or after <paramref name="now"/>.</summary>
	internal static DateTime SlotAtOrAfter(DateTime now, TimeSpan interval) => (now - now.Date).Ticks % interval.Ticks == 0 ? now : NextSlot(now, interval);

	/// <summary>The loop's first tick and first opener run, from the instant the loop means to start at (its startTime, or launch): the first management
	/// slot at or after it, and the first opener slot at or after that. Both come from that intended instant, never from the clock read after a wait: a
	/// wait wakes a few ms past its target, and a slot taken at or after that instant is the next one (startTime 09:31:00 first ticked at 09:32:00 and
	/// first ran the opener at 09:33:00, 2026-12-07).</summary>
	internal static (DateTime Tick, DateTime Opener) FirstSlots(DateTime start, TimeSpan managementInterval, TimeSpan openerInterval)
	{
		var tick = SlotAtOrAfter(start, managementInterval);
		return (tick, SlotAtOrAfter(tick, openerInterval));
	}

	/// <summary>The minute boundary at or before <paramref name="t"/>: the instant an aligned decision at <paramref name="t"/> reads its bar inputs as of.</summary>
	internal static DateTime MinuteOf(DateTime t) => new(t.Ticks - t.Ticks % TimeSpan.TicksPerMinute, t.Kind);

	/// <summary>The first instant of the session (ET time of day) with a closed regular-hours bar, 09:31: the 09:30 bar closes then. The backtest's first
	/// decision of a session (the minute labelled 09:30) reads the book and bars as of it, so a live decision earlier than this has no backtest counterpart.</summary>
	internal static readonly TimeSpan FirstDecisionEt = MarketCalendar.RegularOpenEt + TimeSpan.FromMinutes(1);

	/// <summary>True once the session has a closed regular-hours bar to decide on (<see cref="FirstDecisionEt"/>).</summary>
	internal static bool HasClosedSessionBar(TimeSpan etTimeOfDay) => etTimeOfDay >= FirstDecisionEt;

	/// <summary>True when slots of <paramref name="seconds"/> land on every minute boundary: the interval divides a minute or is whole minutes.</summary>
	internal static bool LandsOnMinutes(int seconds) => seconds > 0 && (60 % seconds == 0 || seconds % 60 == 0);
}
