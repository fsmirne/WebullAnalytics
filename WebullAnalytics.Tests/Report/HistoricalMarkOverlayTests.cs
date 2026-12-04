using WebullAnalytics.Report;
using Xunit;

namespace WebullAnalytics.Tests.Report;

public class HistoricalMarkOverlayTests
{
	private static OptionContractQuote Quote(string symbol, decimal? last, decimal bid, decimal ask, decimal? hv) =>
		new(symbol, LastPrice: last, Bid: bid, Ask: ask, Change: null, PercentChange: null, Volume: null, OpenInterest: null, ImpliedVolatility: null, HistoricalVolatility: hv, BidSize: null, AskSize: null);

	[Fact]
	public void OverLive_AsOfBooksReplaceTodaysQuotesKeepingOnlyTheLiveHv()
	{
		// analyze trade --date 2026-12-03 11:03: the 747C's 11:03 book must not be displaced by today's chain (3.39 last, 2.90/3.22).
		var asOf = new Dictionary<string, OptionContractQuote> { ["SPY261224C00747000"] = Quote("SPY261224C00747000", null, 6.02m, 6.26m, null) };
		var live = new Dictionary<string, OptionContractQuote>
		{
			["SPY261224C00747000"] = Quote("SPY261224C00747000", 3.39m, 2.90m, 3.22m, 0.322m),
			["SPY261224C00760000"] = Quote("SPY261224C00760000", 0.50m, 0.48m, 0.52m, 0.322m),
		};

		var merged = HistoricalMarkOverlay.OverLive(asOf, live);

		var leg = merged["SPY261224C00747000"];
		Assert.Equal((null, 6.02m, 6.26m, 0.322m), (leg.LastPrice, leg.Bid, leg.Ask, leg.HistoricalVolatility));
		Assert.Equal(0.48m, merged["SPY261224C00760000"].Bid);   // a leg the books don't cover passes through
	}
}
