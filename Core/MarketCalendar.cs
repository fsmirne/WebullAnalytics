using System.Collections.Concurrent;

namespace WebullAnalytics;

/// <summary>
/// US equity market open/close status for NYSE/CBOE-listed options.
/// Accounts for weekends and the standard NYSE holiday schedule.
/// </summary>
internal static class MarketCalendar
{
	internal static readonly TimeSpan RegularOpenEt = new(9, 30, 0);
	private static readonly TimeSpan RegularCloseEt = new(16, 0, 0);
	private static readonly TimeSpan EarlyCloseEt = new(13, 0, 0);

	/// <summary>Returns true if US options markets are open for regular trading on the given date.</summary>
	internal static bool IsOpen(DateTime date)
	{
		if (date.DayOfWeek == DayOfWeek.Saturday || date.DayOfWeek == DayOfWeek.Sunday)
			return false;
		return !IsHoliday(date);
	}

	/// <summary>True when <paramref name="now"/> falls inside NYSE regular trading hours — 09:30–16:00 ET on a
	/// trading day (13:00 on an early-close half-day). Gates RTH-only live logic such as the quote-staleness
	/// guard, which is meaningless off-hours (after the close every quote is legitimately minutes-to-hours old).</summary>
	internal static bool IsRegularHours(DateTimeOffset now)
	{
		var et = MarketTime.ToEt(now);
		if (!IsOpen(et.Date)) return false;
		var t = et.TimeOfDay;
		return t >= RegularOpenEt && t <= CloseTimeEt(et.Date);
	}

	/// <summary>True once <paramref name="et"/>'s regular session has opened (09:30 ET on a trading day), including after its close.</summary>
	internal static bool HasSessionStarted(DateTime et) => IsOpen(et.Date) && et.TimeOfDay >= RegularOpenEt;

	/// <summary>The regular-session close (ET time of day) on <paramref name="date"/>: 13:00 on an early-close half-day, else 16:00.</summary>
	internal static TimeSpan CloseTimeEt(DateTime date) => IsEarlyClose(date) ? EarlyCloseEt : RegularCloseEt;

	/// <summary>The given date if it's a trading day, else the nearest open day before it. Used to map a
	/// nominal Friday expiry that lands on a holiday (e.g. Good Friday) to the day the contract actually
	/// expires (the preceding Thursday) — both the computed expiry helpers and the chain-date filter rely
	/// on this so we never enumerate a contract on a closed session.</summary>
	internal static DateTime PreviousOpenOnOrBefore(DateTime date)
	{
		var d = date.Date;
		while (!IsOpen(d)) d = d.AddDays(-1);
		return d;
	}

	/// <summary>The given date if it's a trading day, else the nearest open day after it — the forward mirror of
	/// <see cref="PreviousOpenOnOrBefore"/>. Use this to snap a nominal date onto a session that actually trades
	/// (a settlement cutoff landing on a Saturday, a projected eval date, the next daily expiry).</summary>
	internal static DateTime NextOpenOnOrAfter(DateTime date)
	{
		var d = date.Date;
		while (!IsOpen(d)) d = d.AddDays(1);
		return d;
	}

	/// <summary>The first trading day strictly after <paramref name="date"/>. Used by the roll-past-BE
	/// variant of CloseBeforeShortExpiryRule to target the next listed daily expiry (SPY/QQQ have
	/// Mon–Fri dailies, so the next open day is always a listed expiry for those roots).</summary>
	internal static DateTime NextOpenAfter(DateTime date) => NextOpenOnOrAfter(date.Date.AddDays(1));

	/// <summary>The first Friday strictly after <paramref name="date"/>: the next weekly expiry date, NOT moved off a holiday
	/// (Good Friday, a New Year's Day Friday) — callers price or fetch that date as is.</summary>
	internal static DateTime NextFridayAfter(DateTime date)
	{
		var d = date.AddDays(1);
		while (d.DayOfWeek != DayOfWeek.Friday) d = d.AddDays(1);
		return d;
	}

	/// <summary>True if <paramref name="date"/> is an NYSE/CBOE early-close (1:00pm ET) half-day: the Friday
	/// after Thanksgiving, July 3 (day before Independence Day), and December 24 (Christmas Eve) — each only
	/// when it is itself a regular trading day AND the adjacent full holiday falls on its own weekday, so a
	/// shifted observance (holiday landing on a weekend) doesn't turn the half-day into a full closure or a
	/// normal session. The rarer holiday-on-weekend early-close variants aren't modeled; add them if a
	/// window needs one. Note: index feeds (VIX) may keep printing ~15 min past the 13:00 equity close.</summary>
	internal static bool IsEarlyClose(DateTime date) => ForYear(date.Year).EarlyCloses.Contains(date.Date);

	// Ad-hoc US market closures outside the recurring NYSE holiday calendar. Add new entries as they
	// happen — the backtest's 2-year lookback only sees recent dates, so the historical 9/11, Hurricane
	// Sandy, and Bush 41 closures aren't tracked here.
	private static readonly HashSet<DateTime> AdHocClosures = new()
	{
		new DateTime(2025, 1, 9), // National Day of Mourning for President Jimmy Carter
	};

	private static bool IsHoliday(DateTime date) => ForYear(date.Year).Holidays.Contains(date.Date);

	// Holidays and half-days per year, computed once: the realized-vol model walks the calendar day by day inside the
	// scorer's inner loop, and recomputing every holiday rule (Easter included) per call was ~5% of backtest scoring CPU.
	private sealed record YearCalendar(HashSet<DateTime> Holidays, HashSet<DateTime> EarlyCloses);

	private static readonly ConcurrentDictionary<int, YearCalendar> Years = new();

	private static YearCalendar ForYear(int year) => Years.GetOrAdd(year, BuildYear);

	private static YearCalendar BuildYear(int y)
	{
		var holidays = new HashSet<DateTime>
		{
			Observed(new DateTime(y, 1, 1)),                // New Year's Day
			NthWeekday(y, 1, DayOfWeek.Monday, 3),          // Martin Luther King Jr. Day
			NthWeekday(y, 2, DayOfWeek.Monday, 3),          // Presidents' Day
			GoodFriday(y),                                  // Good Friday
			LastWeekday(y, 5, DayOfWeek.Monday),            // Memorial Day
			Observed(new DateTime(y, 7, 4)),                // Independence Day
			NthWeekday(y, 9, DayOfWeek.Monday, 1),          // Labor Day
			NthWeekday(y, 11, DayOfWeek.Thursday, 4),       // Thanksgiving
			Observed(new DateTime(y, 12, 25)),              // Christmas
		};
		if (y >= 2022) holidays.Add(Observed(new DateTime(y, 6, 19)));   // Juneteenth (since 2022)
		holidays.UnionWith(AdHocClosures.Where(d => d.Year == y));

		var earlyCloses = new HashSet<DateTime> { NthWeekday(y, 11, DayOfWeek.Thursday, 4).AddDays(1) };   // Fri after Thanksgiving
		if (Observed(new DateTime(y, 7, 4)) == new DateTime(y, 7, 4)) earlyCloses.Add(new DateTime(y, 7, 3));        // July 3
		if (Observed(new DateTime(y, 12, 25)) == new DateTime(y, 12, 25)) earlyCloses.Add(new DateTime(y, 12, 24));  // Christmas Eve
		earlyCloses.RemoveWhere(d => d.DayOfWeek == DayOfWeek.Saturday || d.DayOfWeek == DayOfWeek.Sunday || holidays.Contains(d));
		return new YearCalendar(holidays, earlyCloses);
	}

	// If a fixed holiday falls on Saturday, observe on the preceding Friday.
	// If it falls on Sunday, observe on the following Monday.
	private static DateTime Observed(DateTime holiday)
	{
		if (holiday.DayOfWeek == DayOfWeek.Saturday) return holiday.AddDays(-1);
		if (holiday.DayOfWeek == DayOfWeek.Sunday) return holiday.AddDays(1);
		return holiday;
	}

	// nth occurrence of a given weekday in a month (e.g. 3rd Monday of January).
	private static DateTime NthWeekday(int year, int month, DayOfWeek dow, int n)
	{
		var first = new DateTime(year, month, 1);
		int offset = ((int)dow - (int)first.DayOfWeek + 7) % 7;
		return first.AddDays(offset + (n - 1) * 7);
	}

	// Last occurrence of a given weekday in a month (e.g. last Monday of May).
	private static DateTime LastWeekday(int year, int month, DayOfWeek dow)
	{
		var last = new DateTime(year, month, DateTime.DaysInMonth(year, month));
		int offset = ((int)last.DayOfWeek - (int)dow + 7) % 7;
		return last.AddDays(-offset);
	}

	// Good Friday = Easter Sunday minus 2 days. Uses the Anonymous Gregorian algorithm.
	private static DateTime GoodFriday(int year)
	{
		int a = year % 19;
		int b = year / 100, c = year % 100;
		int d = b / 4, e = b % 4;
		int f = (b + 8) / 25;
		int g = (b - f + 1) / 3;
		int h = (19 * a + b - d - g + 15) % 30;
		int i = c / 4, k = c % 4;
		int l = (32 + 2 * e + 2 * i - h - k) % 7;
		int m = (a + 11 * h + 22 * l) / 451;
		int month = (h + l - 7 * m + 114) / 31;
		int day = (h + l - 7 * m + 114) % 31 + 1;
		return new DateTime(year, month, day).AddDays(-2);
	}
}
