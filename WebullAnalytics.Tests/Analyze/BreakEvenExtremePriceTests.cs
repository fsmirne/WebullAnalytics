using WebullAnalytics;
using WebullAnalytics.Analyze;
using WebullAnalytics.Pricing;
using Xunit;

namespace WebullAnalytics.Tests.Analyze;

/// <summary>The price printed beside Max Profit / Max Loss is where the price ladder reaches the value reported, so an analytic extreme the
/// ladder never reaches (an inverted diagonal's assignment loss) carries no price instead of the ladder's own, unrelated, extreme.</summary>
public class BreakEvenExtremePriceTests
{
	private static AnalysisOptions Opts(decimal spot, params (string Sym, decimal Bid, decimal Ask)[] quotes) => new(
		OptionQuotes: quotes.ToDictionary(q => q.Sym, q => TestQuote.Q(q.Bid, q.Ask, 0.50m)),
		UnderlyingPrices: new Dictionary<string, decimal> { ["GME"] = spot },
		Theoretical: true);

	[Fact]
	public void InvertedDiagonal_AssignmentMaxLoss_HasNoPrice()
	{
		// Long the 2027 25C at 5.75, short next week's 24C at 0.30: max loss = (5.45 debit + 1.00 strike gap) × 30 × 100 on assignment.
		var shortExp = new DateTime(2026, 12, 18);
		var longExp = new DateTime(2027, 12, 17);
		var shortSym = MatchKeys.OccSymbol("GME", shortExp, 24m, "C");
		var longSym = MatchKeys.OccSymbol("GME", longExp, 25m, "C");
		var parent = new PositionRow("GME Diagonal", Asset.OptionStrategy, "Diagonal", Side.Buy, 30, 5.45m, shortExp, IsStrategyLeg: false);
		var legShort = new PositionRow(shortSym, Asset.Option, "Call", Side.Sell, 30, 0.30m, shortExp, IsStrategyLeg: true, MatchKey: MatchKeys.Option(shortSym));
		var legLong = new PositionRow(longSym, Asset.Option, "Call", Side.Buy, 30, 5.75m, longExp, IsStrategyLeg: true, MatchKey: MatchKeys.Option(longSym));

		var r = Assert.Single(BreakEvenAnalyzer.Analyze([parent, legShort, legLong], Opts(22.57m, (shortSym, 0.25m, 0.28m), (longSym, 3.80m, 4.25m))));

		Assert.Equal(19_350m, r.MaxLoss);
		Assert.Null(r.MaxLossPrice);
	}

	[Fact]
	public void Vertical_AnalyticMaxLoss_KeepsThePriceWhereItIsReached()
	{
		// Long 22C / short 24C for 0.80: max loss 0.80 × 100 at or below the long strike, which the ladder reaches.
		var exp = new DateTime(2026, 12, 18);
		var longSym = MatchKeys.OccSymbol("GME", exp, 22m, "C");
		var shortSym = MatchKeys.OccSymbol("GME", exp, 24m, "C");
		var parent = new PositionRow("GME Vertical", Asset.OptionStrategy, "Vertical", Side.Buy, 1, 0.80m, exp, IsStrategyLeg: false);
		var legLong = new PositionRow(longSym, Asset.Option, "Call", Side.Buy, 1, 1.10m, exp, IsStrategyLeg: true, MatchKey: MatchKeys.Option(longSym));
		var legShort = new PositionRow(shortSym, Asset.Option, "Call", Side.Sell, 1, 0.30m, exp, IsStrategyLeg: true, MatchKey: MatchKeys.Option(shortSym));

		var r = Assert.Single(BreakEvenAnalyzer.Analyze([parent, legLong, legShort], Opts(22.57m, (longSym, 1.05m, 1.15m), (shortSym, 0.25m, 0.35m))));

		Assert.Equal(80m, r.MaxLoss);
		Assert.NotNull(r.MaxLossPrice);
		Assert.True(r.MaxLossPrice <= 22m, $"max loss price {r.MaxLossPrice} should be at or below the long strike");
	}
}
