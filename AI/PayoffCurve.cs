using WebullAnalytics.Pricing;

namespace WebullAnalytics.AI;

/// <summary>One leg of a priced structure: +1 long / -1 short, the parsed contract, and the per-share price it was entered at.</summary>
internal sealed record CurveLeg(int Sign, OptionParsed Opt, decimal EntryPrice);

/// <summary>A structure's P&L per share at a horizon instant across a grid of underlying moves measured from its own entry spot. Legs that
/// expire at or before the horizon settle at intrinsic; later legs are Black-Scholes priced at the IV their entry price implies (entry
/// spot, entry instant, calendar clock). Two structures opened at different spots compare on their own moneyness, so a strike offset
/// that only tracks the spot difference yields the same curve.</summary>
internal static class PayoffCurve
{
	/// <summary>Grid points per curve (odd, so the zero move is on the grid).</summary>
	internal const int GridPoints = 41;
	/// <summary>Grid half-width in standard deviations of the move to the horizon.</summary>
	private const double SigmaSpan = 2.0;
	/// <summary>Floor on the grid half-width, as a fraction of spot, for horizons too close for the σ-span to cover a meaningful range.</summary>
	private const double MinHalfWidth = 0.01;

	/// <summary>Relative moves in [-w, +w], w = max(<see cref="SigmaSpan"/>·iv·√years, <see cref="MinHalfWidth"/>).</summary>
	internal static double[] MoveGrid(double iv, double years)
	{
		var halfWidth = Math.Max(SigmaSpan * iv * Math.Sqrt(Math.Max(years, 0.0)), MinHalfWidth);
		return Enumerable.Range(0, GridPoints).Select(i => -halfWidth + 2.0 * halfWidth * i / (GridPoints - 1)).ToArray();
	}

	/// <summary>The structure's P&L per share at <paramref name="horizonEt"/> for each move in <paramref name="moves"/> (spot = entrySpot·(1+move)).</summary>
	internal static double[] PnlAt(IReadOnlyList<CurveLeg> legs, decimal entrySpot, DateTime entryEt, DateTime horizonEt, IReadOnlyList<double> moves, double riskFreeRate)
	{
		var priced = legs.Select(l => (Leg: l, Iv: EntryIv(l, entrySpot, entryEt, riskFreeRate), Remaining: MarketClock.Between(ClockWeights.Calendar, horizonEt, ExpiryClose(l.Opt)))).ToList();
		var curve = new double[moves.Count];
		for (var i = 0; i < moves.Count; i++)
		{
			var spot = entrySpot * (decimal)(1.0 + moves[i]);
			decimal pnl = 0m;
			foreach (var (leg, iv, remaining) in priced)
				pnl += leg.Sign * (OptionMath.BlackScholes(spot, leg.Opt.Strike, remaining, riskFreeRate, iv, leg.Opt.CallPut) - leg.EntryPrice);
			curve[i] = (double)pnl;
		}
		return curve;
	}

	/// <summary>The 16:00 ET close of the leg's expiry date.</summary>
	internal static DateTime ExpiryClose(OptionParsed opt) => opt.ExpiryDate.Date + OptionMath.MarketClose;

	private static decimal EntryIv(CurveLeg leg, decimal entrySpot, DateTime entryEt, double riskFreeRate)
	{
		var time = MarketClock.Between(ClockWeights.Calendar, entryEt, ExpiryClose(leg.Opt));
		return time.IsExpired ? 0m : OptionMath.ImpliedVol(entrySpot, leg.Opt.Strike, time, riskFreeRate, leg.EntryPrice, leg.Opt.CallPut);
	}
}
