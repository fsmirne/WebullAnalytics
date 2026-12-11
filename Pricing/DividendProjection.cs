namespace WebullAnalytics.Pricing;

/// <summary>The one rule for dividends that have not gone ex yet, live and in the backtest: each next ex-date is the last actual one plus a
/// multiple of the median gap between actual ex-dates (a quarter when only one is known), moved back to the previous open session, at the
/// last actual amount. An actual history holds only ex-dates that have passed, so without this every day between two ex-dates priced the
/// next, already expected, dividend as zero: SPY's history ended at 2026-09-18, and from 09-19 the backtest priced every long leg past the
/// December ex-date on an undiscounted forward, reading the market's put premiums as higher IV (2026-12-10: its 713P/722P diagonal showed a
/// phantom second break-even and lost the pick live made with the dividend in).</summary>
internal static class DividendProjection
{
	/// <summary>Gap assumed when the history holds a single ex-date.</summary>
	private const int DefaultGapDays = 91;

	/// <summary>Payments projected past the last actual one: a year of a quarterly payer, past the life of any leg the engine prices off a history
	/// refreshed daily.</summary>
	internal const int ProjectedPayments = 4;

	/// <summary><paramref name="actuals"/> (oldest first) followed by <see cref="ProjectedPayments"/> projected payments. Empty stays empty.</summary>
	internal static IReadOnlyList<DividendEvent> WithProjection(IReadOnlyList<DividendEvent> actuals)
	{
		if (actuals.Count == 0) return actuals;
		var gap = MedianGapDays(actuals);
		var last = actuals[^1];
		var schedule = actuals.ToList();
		for (var k = 1; k <= ProjectedPayments; k++)
			schedule.Add(new DividendEvent(MarketCalendar.PreviousOpenOnOrBefore(last.ExDate.Date.AddDays(gap * k)), last.Amount));
		return schedule;
	}

	/// <summary>Median gap in days between consecutive ex-dates, the upper middle one for an even count.</summary>
	private static int MedianGapDays(IReadOnlyList<DividendEvent> actuals)
	{
		if (actuals.Count < 2) return DefaultGapDays;
		var gaps = actuals.Zip(actuals.Skip(1), (a, b) => (int)(b.ExDate.Date - a.ExDate.Date).TotalDays).Order().ToList();
		return Math.Max(1, gaps[gaps.Count / 2]);
	}
}
