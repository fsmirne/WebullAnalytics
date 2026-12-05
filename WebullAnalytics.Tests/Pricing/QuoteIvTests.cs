using WebullAnalytics.Pricing;
using Xunit;

namespace WebullAnalytics.Tests.Pricing;

/// <summary>Locks <see cref="OptionMath.MidImpliedVol"/> / <see cref="OptionMath.QuoteIv"/>, the one quote → IV path live and the backtest
/// both normalize through. Before it, seven copies each skipped a different subset of these checks: the GEX heatmap solved stale last
/// prints, the backtest solved a one-sided print's lone side and deep-ITM books whose bid sat under intrinsic, and the rules returned the
/// solver's 1% / 500% clamp as if it were a vol.</summary>
public class QuoteIvTests
{
	private const decimal Spot = 620m;
	private static readonly OptionTime Month = OptionTime.Calendar(30.0 / 365.0);
	private static readonly OptionParsed OtmPut = new("SPY", new DateTime(2026, 12, 18), "P", 600m);
	private static readonly OptionParsed ItmPut = new("SPY", new DateTime(2026, 12, 18), "P", 660m);

	private static OptionContractQuote Quote(decimal? bid, decimal? ask, decimal? iv = null) =>
		new(ContractSymbol: "SPY261218P00600000", LastPrice: null, Bid: bid, Ask: ask, Change: null, PercentChange: null, Volume: null, OpenInterest: null, ImpliedVolatility: iv);

	private static OptionContractQuote BookAt(OptionParsed p, decimal vol, decimal halfSpread)
	{
		var price = OptionMath.BlackScholes(Spot, p.Strike, Month, OptionMath.RiskFreeRate, vol, p.CallPut);
		return Quote(price - halfSpread, price + halfSpread);
	}

	[Fact]
	public void TwoSidedBook_SolvesItsMid()
	{
		var iv = OptionMath.MidImpliedVol(BookAt(OtmPut, 0.20m, 0.02m), OtmPut, Spot, Month);
		Assert.NotNull(iv);
		Assert.InRange(iv!.Value, 0.195m, 0.205m);
	}

	[Theory]
	[InlineData(null, 1.00)]   // no bid
	[InlineData(0.0, 1.00)]    // zero bid: a lone ask is not a mid
	[InlineData(0.90, null)]   // no ask
	[InlineData(1.10, 1.00)]   // crossed
	public void OneSidedOrCrossedBook_HasNoMidIv_AndIgnoresTheVendorIv(double? bid, double? ask)
	{
		var quote = Quote((decimal?)bid, (decimal?)ask, iv: 8.87m);
		Assert.Null(OptionMath.MidImpliedVol(quote, OtmPut, Spot, Month));
		Assert.Null(OptionMath.QuoteIv(quote, OtmPut, Spot, Month));
	}

	[Fact]
	public void BidAtOrUnderIntrinsic_IsNotSolved_TheTwoSidedVendorIvStands()
	{
		// Intrinsic 40.00; bid 39.90 under it: the mid's time value is inside the half-spread, so its solve would be noise.
		var quote = Quote(39.90m, 40.60m, iv: 0.22m);
		Assert.Null(OptionMath.MidImpliedVol(quote, ItmPut, Spot, Month));
		Assert.Equal(0.22m, OptionMath.QuoteIv(quote, ItmPut, Spot, Month));   // calendar clock: the vendor vol is unchanged
	}

	[Fact]
	public void MidOutsideTheModelRange_IsARejection_NotTheSolverClamp()
	{
		// A 30-day OTM put priced at $590 is beyond any vol ≤ 500%; ImpliedVol returns its 5.0 bound, which must not come back as a vol.
		Assert.Null(OptionMath.MidImpliedVol(Quote(589m, 591m), OtmPut, Spot, Month));
	}

	[Fact]
	public void ExpiredOrSpotless_HasNoMidIv()
	{
		var book = BookAt(OtmPut, 0.20m, 0.02m);
		Assert.Null(OptionMath.MidImpliedVol(book, OtmPut, Spot, OptionTime.Calendar(0)));
		Assert.Null(OptionMath.MidImpliedVol(book, OtmPut, 0m, Month));
	}

	[Fact]
	public void WithQuoteIv_KeepsTheVendorValue_AndIsIdempotent()
	{
		var solvable = BookAt(OtmPut, 0.20m, 0.02m) with { ImpliedVolatility = 0.31m };
		var once = OptionMath.WithQuoteIv(solvable, OtmPut, Spot, Month);
		var twice = OptionMath.WithQuoteIv(once, OtmPut, Spot, Month);
		Assert.Equal(0.31m, once.VendorImpliedVolatility);
		Assert.Equal(once, twice);

		// The vendor fallback reads the preserved vendor value, so a second pass can't double-convert it.
		var deepItm = Quote(39.90m, 40.60m, iv: 0.22m);
		var itmOnce = OptionMath.WithQuoteIv(deepItm, ItmPut, Spot, Month);
		Assert.Equal(itmOnce, OptionMath.WithQuoteIv(itmOnce, ItmPut, Spot, Month));
	}
}
