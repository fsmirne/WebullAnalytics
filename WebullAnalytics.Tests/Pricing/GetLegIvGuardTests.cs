using WebullAnalytics.Pricing;
using Xunit;

namespace WebullAnalytics.Tests.Pricing;

/// <summary>Locks the vendor-IV trust guard in <see cref="OptionMath.GetLegIv"/>: a vendor-reported IV is only
/// consumed when the quote carries a live two-sided book. The regression this prevents: an after-hours residue
/// book (ask 0.01, no bid) on an expiring contract reported IV 145%, and the --date reprice turned a ~$0.01
/// leg into a $15.74 liability — printing a P&L nearly 3x beyond the position's own max loss.</summary>
public class GetLegIvGuardTests
{
	private const string Symbol = "SPY260806P00745000";

	private static AnalysisOptions Opts(OptionContractQuote quote) =>
		new(OptionQuotes: new Dictionary<string, OptionContractQuote> { [Symbol] = quote });

	private static OptionContractQuote Quote(decimal? bid, decimal? ask, decimal? iv, decimal? hv = null) =>
		new(ContractSymbol: Symbol, LastPrice: null, Bid: bid, Ask: ask, Change: null, PercentChange: null,
			Volume: null, OpenInterest: null, ImpliedVolatility: iv, HistoricalVolatility: hv);

	[Fact]
	public void TwoSidedBook_TrustsVendorIv()
	{
		var iv = OptionMath.GetLegIv(Side.Sell, Symbol, Opts(Quote(bid: 3.25m, ask: 3.29m, iv: 0.145m, hv: 0.20m)));
		Assert.Equal(0.145m, iv);
	}

	[Theory]
	[InlineData(null, 0.01)]  // no bid at all — the after-hours dead-residue book
	[InlineData(0.0, 0.01)]   // zero bid — one-sided
	[InlineData(0.01, null)]  // no ask
	public void OneSidedBook_FallsBackToHv(double? bid, double? ask)
	{
		var quote = Quote(bid: (decimal?)bid, ask: (decimal?)ask, iv: 1.453m, hv: 0.145m);
		var iv = OptionMath.GetLegIv(Side.Sell, Symbol, Opts(quote));
		Assert.Equal(0.145m, iv);
	}

	[Fact]
	public void OneSidedBook_NoHv_ReturnsNull_SoLegPricesAtIntrinsic()
	{
		var iv = OptionMath.GetLegIv(Side.Sell, Symbol, Opts(Quote(bid: null, ask: 0.01m, iv: 1.453m)));
		Assert.Null(iv);
	}

	[Fact]
	public void CalibratedIv_WinsRegardlessOfBook()
	{
		var opts = Opts(Quote(bid: null, ask: 0.01m, iv: 1.453m)) with
		{
			CalibratedIv = new Dictionary<string, decimal> { [Symbol] = 0.18m }
		};
		Assert.Equal(0.18m, OptionMath.GetLegIv(Side.Sell, Symbol, opts));
	}
}

/// <summary>Locks <see cref="OptionMath.TryAskBoundedIv"/>: an ask-only book caps the leg's IV at the ask-implied IV. The regression:
/// SPY 757C 12-08 at the 2026-12-01 open, no bid / ask 0.60, priced on HV 32.1% to $5.90 and marked a 751/757 diagonal at -112%.</summary>
public class AskBoundedIvTests
{
	private const string Symbol = "SPY261208C00757000";
	private static readonly OptionParsed Parsed = ParsingHelpers.ParseOptionSymbol(Symbol)!;
	private static readonly DateTime AsOf = new(2026, 12, 1, 9, 31, 0);
	private const decimal Spot = 735.22m;

	private static Dictionary<string, OptionContractQuote> Quotes(decimal? bid, decimal? ask, decimal? hv) => new()
	{
		[Symbol] = new(ContractSymbol: Symbol, LastPrice: 0.66m, Bid: bid, Ask: ask, Change: null, PercentChange: null, Volume: null, OpenInterest: null, ImpliedVolatility: 0.122m, HistoricalVolatility: hv)
	};

	private static decimal ValueAt(decimal iv) => OptionMath.LegValueAt(Spot, AsOf, Parsed, iv, dividendPv: 0m);

	[Fact]
	public void AskOnlyBook_CapsHvAtAskImpliedIv()
	{
		var iv = OptionMath.TryAskBoundedIv(Symbol, Parsed, Spot, AsOf, Quotes(bid: null, ask: 0.60m, hv: 0.321m));
		Assert.NotNull(iv);
		Assert.True(iv!.Value < 0.321m);
		Assert.InRange(ValueAt(iv.Value), 0.595m, 0.605m);
	}

	[Fact]
	public void AskOnlyBook_HvBelowAskIv_KeepsHv()
	{
		var iv = OptionMath.TryAskBoundedIv(Symbol, Parsed, Spot, AsOf, Quotes(bid: 0m, ask: 0.60m, hv: 0.05m));
		Assert.Equal(0.05m, iv);
	}

	[Fact]
	public void AskOnlyBook_NoHv_UsesAskIv()
	{
		var iv = OptionMath.TryAskBoundedIv(Symbol, Parsed, Spot, AsOf, Quotes(bid: null, ask: 0.60m, hv: null));
		Assert.NotNull(iv);
		Assert.InRange(ValueAt(iv!.Value), 0.595m, 0.605m);
	}

	[Theory]
	[InlineData(0.55, 0.60)] // two-sided: TryMarketImpliedIv's book
	[InlineData(null, null)] // no ask
	[InlineData(null, 0.0)]  // zero ask
	public void NotAskOnly_ReturnsNull(double? bid, double? ask)
	{
		Assert.Null(OptionMath.TryAskBoundedIv(Symbol, Parsed, Spot, AsOf, Quotes(bid: (decimal?)bid, ask: (decimal?)ask, hv: 0.321m)));
	}
}
