using WebullAnalytics.Positions;

namespace WebullAnalytics.Pricing;

/// <summary>
/// Pure math and pricing utilities for options: Black-Scholes, intrinsic value, P&L,
/// implied volatility lookup, and price ladder/chart construction.
/// </summary>
internal static class OptionMath
{
	private const double InvSqrt2 = 0.70710678118654752440084436210485; // 1.0 / Math.Sqrt(2.0)
	private const double InvSqrt2Pi = 0.39894228040143267793994605993438; // 1.0 / Math.Sqrt(2.0 * Math.PI)

	private static double _riskFreeRate = 0.043; // default; updated at runtime from ^IRX when available
	private static readonly AsyncLocal<double?> ScopedRiskFreeRate = new();

	/// <summary>The rate every pricing call uses: the process-wide value, unless the current async flow has pinned its own
	/// (<see cref="PinRiskFreeRate"/>). Assigning sets the process-wide value.</summary>
	internal static double RiskFreeRate
	{
		get => ScopedRiskFreeRate.Value ?? _riskFreeRate;
		set => _riskFreeRate = value;
	}

	/// <summary>Pins the rate for the current async flow — the code awaited from here on, and nothing running beside it — until disposed.
	/// For work that prices a different day than the process (a backtest's sessions replayed ahead of its day loop, which re-sets the
	/// process-wide rate every simulated day).</summary>
	internal static IDisposable PinRiskFreeRate(double rate)
	{
		var prior = ScopedRiskFreeRate.Value;
		ScopedRiskFreeRate.Value = rate;
		return new Restore(() => ScopedRiskFreeRate.Value = prior);
	}

	private sealed class Restore(Action undo) : IDisposable
	{
		public void Dispose() => undo();
	}
	internal static readonly TimeSpan MarketOpen = new(9, 30, 0);
	// 16:00 ET — equity options cease trading and PM-settled index options settle on the 4:00 close print.
	internal static readonly TimeSpan MarketClose = new(16, 0, 0);

	/// <summary>The instant a mid→IV back-solve (and the time-decay grid's leftmost "current value" column)
	/// should anchor on: the moment the loaded quotes were actually struck. Inverting Black-Scholes at this
	/// instant recovers the IV consistent with how the mid was priced.
	/// <list type="bullet">
	/// <item>Live during RTH → wall-clock now.</item>
	/// <item>Live after today's close → today's 16:00 (the day's last quotes; no further decay was priced).</item>
	/// <item>Live pre-open on a trading day with a book the vendor stamped TODAY (<see cref="LiveQuotesStruckAt"/>) →
	/// today's 09:30 open. Market makers' premarket quotes price the session about to open: the weekend/overnight
	/// decay is already out of them (verified 2026-11-02: Schwab premarket SPY quotes stamped that morning tracked
	/// spot with the weekend priced in). Anchoring them at the prior close instead made the grid decay the weekend
	/// a SECOND time (+$0.70 phantom on a 3-DTE short diagonal).</item>
	/// <item>Live pre-open (book from a prior session or unstamped) / weekend / holiday → the most recent trading
	/// session's 16:00 close (the last real quotes — e.g. Friday's close when run on a Saturday), so an off-hours
	/// report shows the position's value as of the last close rather than a phantom value decayed against a dead clock.</item>
	/// <item>A pinned instant in the past (--date, a fill, a replay) → that instant, or the minute its books were actually struck
	/// (<see cref="HistoricalQuotesStruckAt"/>) when a loader read them at a neighbouring boundary.</item>
	/// </list></summary>
	internal static DateTime ObservationInstant() => ObservationInstant(DateTime.Now, LiveQuotesStruckAt);

	/// <summary>Freshest vendor timestamp on the most recent live chain fetch's two-sided quotes, or null when the
	/// vendor doesn't stamp quotes (Webull's QuoteTime is a last-TRADE time, so it is never recorded here). Set by
	/// <see cref="AI.Sources.LiveQuoteSource"/> on every fetch, before its IV back-solve, so the solve and the grid
	/// anchor agree on when the book was struck.</summary>
	internal static DateTimeOffset? LiveQuotesStruckAt { get; set; }

	/// <summary>The ET instant a past run's quotes were actually struck, when the command loaded an as-of market at a known minute
	/// boundary (a fill reads the boundary nearest it). Overrides the pinned instant in <see cref="ObservationInstant(DateTime, DateTimeOffset?)"/>,
	/// so the IV back-solve, the grid's evaluation instant and every leg mark price on the clock the books came from. Ignored unless it
	/// falls on the pinned evaluation date.</summary>
	internal static DateTime? HistoricalQuotesStruckAt { get; set; }

	/// <summary><see cref="ObservationInstant()"/> with the clock (<paramref name="now"/>, machine-local = ET) and the
	/// book's timestamp injected, so the branch logic is testable.</summary>
	internal static DateTime ObservationInstant(DateTime now, DateTimeOffset? quotesStruckAt)
	{
		// A pinned instant in the PAST (--date, a fill, report --until, a proposal-snapshot replay) is when those quotes were struck. A
		// FUTURE pin uses live quotes struck NOW, so it falls through to the real observation moment; pricing TO the future instant is
		// EvaluationInstant's job, but the quote anchor itself is always "now".
		if (EvaluationDate.Instant is { } pin && pin < now)
			return HistoricalQuotesStruckAt is { } struckAt && struckAt.Date == pin.Date ? struckAt : pin;
		var todayTrades = MarketCalendar.IsOpen(now.Date);
		if (todayTrades && now >= now.Date + MarketOpen && now <= now.Date + MarketClose) return now;   // live RTH
		if (todayTrades && now > now.Date + MarketClose) return now.Date + MarketClose;                  // after today's close
		if (todayTrades && quotesStruckAt is { } struck && MarketTime.ToEt(struck).Date == now.Date) return now.Date + MarketOpen; // live premarket book
		return MarketCalendar.PreviousOpenOnOrBefore(now.Date.AddDays(-1)) + MarketClose;                // pre-open / weekend / holiday
	}

	/// <summary>The instant a mark is evaluated TO — distinct from <see cref="ObservationInstant"/>, which is where the quotes were STRUCK.
	/// A pinned instant still ahead of <paramref name="now"/> (a future --date) is that instant: the live market projected forward to it.
	/// Everything else (no pin, a past pin) is the observation instant, so the headline and the grid's eval column reconcile.
	/// Takes <paramref name="now"/> explicitly so the branch logic is testable without touching the wall clock.</summary>
	internal static DateTime EvaluationInstant(DateTime now) =>
		EvaluationDate.Instant is { } pin && pin >= now ? pin : ObservationInstant(now, LiveQuotesStruckAt);

	// --- Black-Scholes ---

	/// <summary>
	/// Computes the Black-Scholes theoretical price for a European option.
	/// </summary>
	internal static decimal BlackScholes(decimal spot, decimal strike, OptionTime time, double riskFreeRate, decimal iv, string callPut)
	{
		if (time.IsExpired)
			return Intrinsic(spot, strike, callPut);
		return (decimal)BlackScholesValue((double)spot, (double)strike, time, riskFreeRate, (double)iv, callPut == "C");
	}

	/// <summary><see cref="BlackScholes"/> in doubles, for hot loops that price many spots (time not expired).</summary>
	internal static double BlackScholesValue(double s, double k, OptionTime time, double r, double sigma, bool isCall)
		=> BlackScholesValue(s, k, isCall, BlackScholesTerms.Of(k, time, r, sigma));

	/// <summary>σ re-expressed on calendar time: the clock's total variance σ²·T_var written as σc²·T_cal, so every
	/// formula here runs on the one calendar T that also carries r (discounting). Exactly σ on a calendar clock, which
	/// keeps calendar pricing bit-identical to the single-T formulas. <paramref name="time"/> must not be expired.</summary>
	internal static double CalendarSigma(double sigma, OptionTime time) =>
		time.VarianceYears == time.CalendarYears ? sigma : sigma * Math.Sqrt(time.VarianceYears / time.CalendarYears);

	/// <summary>A vol quoted on calendar time (a vendor's IV, an EOD snapshot's calendar back-solve) re-expressed on the clock of
	/// <paramref name="time"/>: the same total variance over the remaining life (σc²·T_cal = σ²·T_var). Inverse of
	/// <see cref="CalendarSigma"/>; identity on a calendar clock or an expired time.</summary>
	internal static decimal ClockSigma(decimal calendarSigma, OptionTime time) =>
		time.IsExpired || time.VarianceYears == time.CalendarYears ? calendarSigma : calendarSigma * (decimal)Math.Sqrt(time.CalendarYears / time.VarianceYears);

	/// <summary>The spot-independent parts of a Black-Scholes value: (r + σc²/2)·t, σc·√t and the discounted strike, on
	/// calendar t with the clock-rescaled σc (<see cref="CalendarSigma"/>). Computed once per leg and time, they let a
	/// caller pricing one leg at many spots (the path lattice) skip the repeated sqrt/exp with bit-identical results.</summary>
	internal readonly record struct BlackScholesTerms(double DriftT, double SigmaSqrtT, double DiscountedStrike)
	{
		internal static BlackScholesTerms Of(double k, OptionTime time, double r, double sigma)
		{
			var t = time.CalendarYears;
			var sc = CalendarSigma(sigma, time);
			return new((r + sc * sc / 2.0) * t, sc * Math.Sqrt(t), k * Math.Exp(-r * t));
		}
	}

	internal static double BlackScholesValue(double s, double k, bool isCall, BlackScholesTerms terms)
	{
		double d1 = (Math.Log(s / k) + terms.DriftT) / terms.SigmaSqrtT;
		double d2 = d1 - terms.SigmaSqrtT;

		double price = isCall
			? s * NormalCdf(d1) - terms.DiscountedStrike * NormalCdf(d2)
			: terms.DiscountedStrike * NormalCdf(-d2) - s * NormalCdf(-d1);

		return Math.Max(0, price);
	}

	/// <summary>
	/// Escrowed-dividend adjustment to spot for pricing a leg that may trade through an ex-dividend date.
	/// Subtracts the present value of every cash dividend whose ex-date falls in (<paramref name="evalDate"/>,
	/// <paramref name="expiry"/>] from <paramref name="spot"/>. Pricing the leg on this adjusted spot lowers
	/// the Black-Scholes forward by FV(divs) — the correct treatment for, e.g., the long leg of a calendar
	/// straddling an ex-date (the short leg, expiring before the ex-date, has nothing in its window and is
	/// unchanged). Returns <paramref name="spot"/> unchanged when no dividends fall in the window, so
	/// non-payers and missing data behave exactly as before. A future ex-date already drops out of the
	/// window once <paramref name="evalDate"/> passes it, so the same call is correct for both current-spot
	/// and future-dated scenario pricing.
	/// </summary>
	internal static decimal DividendAdjustedSpot(decimal spot, IReadOnlyList<DividendEvent>? dividends, DateTime evalDate, DateTime expiry, double riskFreeRate)
		=> SpotLessDividends(spot, DividendPresentValue(dividends, evalDate, expiry, riskFreeRate));

	/// <summary><paramref name="spot"/> less an already-computed dividend present value. Guards against pathological
	/// over-subtraction (divs ≥ spot): a non-positive spot would blow up log(S/K) in Black-Scholes. Such inputs are
	/// non-physical, so it falls back to the unadjusted spot.</summary>
	internal static decimal SpotLessDividends(decimal spot, decimal dividendPv)
	{
		var adjusted = spot - dividendPv;
		return adjusted > 0m ? adjusted : spot;
	}

	/// <summary>Present value at <paramref name="evalDate"/> of the cash dividends going ex in (<paramref name="evalDate"/>,
	/// <paramref name="expiry"/>] — the amount <see cref="DividendAdjustedSpot"/> subtracts.</summary>
	internal static decimal DividendPresentValue(IReadOnlyList<DividendEvent>? dividends, DateTime evalDate, DateTime expiry, double riskFreeRate)
	{
		if (dividends == null || dividends.Count == 0) return 0m;
		decimal pv = 0m;
		foreach (var d in dividends)
		{
			if (d.Amount <= 0m || d.ExDate <= evalDate || d.ExDate > expiry) continue;
			var years = (d.ExDate - evalDate).TotalDays / 365.0;
			pv += d.Amount * (decimal)Math.Exp(-riskFreeRate * years);
		}
		return pv;
	}

	/// <summary>Risk-neutral forward of the underlying at <paramref name="horizon"/>: the escrowed-dividend spot
	/// (<see cref="DividendAdjustedSpot"/>) grown at <paramref name="riskFreeRate"/> over <paramref name="years"/>.
	/// This is the drift Black-Scholes prices every leg with, so a scenario distribution centered on it is neutral
	/// relative to the option prices; centering on raw spot instead implies the underlying underperforms T-bills.</summary>
	internal static decimal ForwardPrice(decimal spot, IReadOnlyList<DividendEvent>? dividends, DateTime evalDate, DateTime horizon, double years, double riskFreeRate)
		=> DividendAdjustedSpot(spot, dividends, evalDate, horizon, riskFreeRate) * (decimal)Math.Exp(riskFreeRate * Math.Max(0.0, years));

	/// <summary>Computes the Black-Scholes delta for a European option. Returns signed delta: positive for calls, negative for puts.</summary>
	internal static decimal Delta(decimal spot, decimal strike, OptionTime time, double riskFreeRate, decimal iv, string callPut)
	{
		if (time.IsExpired)
			return callPut == "C" ? (spot > strike ? 1m : 0m) : (spot < strike ? -1m : 0m);
		double s = (double)spot, k = (double)strike, sigma = CalendarSigma((double)iv, time), t = time.CalendarYears, r = riskFreeRate;
		double d1 = (Math.Log(s / k) + (r + sigma * sigma / 2.0) * t) / (sigma * Math.Sqrt(t));
		return callPut == "C" ? (decimal)NormalCdf(d1) : (decimal)(NormalCdf(d1) - 1.0);
	}

	/// <summary>
	/// Computes the Black-Scholes strike corresponding to a target absolute delta in (0, 1).
	/// </summary>
	internal static decimal DeltaToStrike(decimal spot, OptionTime time, double riskFreeRate, decimal iv, decimal delta, string callPut)
	{
		if (time.IsExpired || spot <= 0m || iv <= 0m || delta <= 0m || delta >= 1m)
			return spot;

		double s = (double)spot, sigma = CalendarSigma((double)iv, time), t = time.CalendarYears, r = riskFreeRate;
		double d1 = string.Equals(callPut, "C", StringComparison.OrdinalIgnoreCase)
			? NormalInv((double)delta)
			: NormalInv(1.0 - (double)delta);

		double k = s * Math.Exp(-d1 * sigma * Math.Sqrt(t) + (r + 0.5 * sigma * sigma) * t);
		return (decimal)Math.Max(0.01, k);
	}

	/// <summary>
	/// Inverse cumulative distribution function of the standard normal distribution (quantile function).
	/// Uses Peter J. Acklam's rational approximation (relative error < 1.15e-9).
	/// </summary>
	internal static double NormalInv(double p)
	{
		if (p <= 0.0) return -8.0;
		if (p >= 1.0) return 8.0;
		if (p == 0.5) return 0.0;

		// Coefficients in rational approximations
		const double a1 = -3.969683028665376e+01, a2 = 2.209460984245205e+02, a3 = -2.759285104469687e+02,
			a4 = 1.383577518672690e+02, a5 = -3.066479806614716e+01, a6 = 2.506628277459239e+00;
		const double b1 = -5.447609879822406e+01, b2 = 1.615858368580409e+02, b3 = -1.556989798598866e+02,
			b4 = 6.680131188771972e+01, b5 = -1.328068155288572e+01;
		const double c1 = -7.784894002430293e-03, c2 = -3.223964580411365e-01, c3 = -2.400758277161838e+00,
			c4 = -2.549732539343734e+00, c5 = 4.374664141464968e+00, c6 = 2.938163982698783e+00;
		const double d1_coeff = 7.784695709041462e-03, d2 = 3.224671290700398e-01, d3 = 2.445134137142996e+00,
			d4 = 3.754408661907416e+00;

		const double pLow = 0.02425, pHigh = 1.0 - pLow;

		if (p < pLow)
		{
			// Rational approximation for lower region
			double q = Math.Sqrt(-2.0 * Math.Log(p));
			return (((((c1 * q + c2) * q + c3) * q + c4) * q + c5) * q + c6) /
				((((d1_coeff * q + d2) * q + d3) * q + d4) * q + 1.0);
		}
		if (p > pHigh)
		{
			// Rational approximation for upper region
			double q = Math.Sqrt(-2.0 * Math.Log(1.0 - p));
			return -(((((c1 * q + c2) * q + c3) * q + c4) * q + c5) * q + c6) /
				((((d1_coeff * q + d2) * q + d3) * q + d4) * q + 1.0);
		}

		// Rational approximation for central region
		double qCentral = p - 0.5;
		double r = qCentral * qCentral;
		return (((((a1 * r + a2) * r + a3) * r + a4) * r + a5) * r + a6) * qCentral /
			(((((b1 * r + b2) * r + b3) * r + b4) * r + b5) * r + 1.0);
	}

	/// <summary>Probability density function of the standard normal distribution.</summary>
	internal static double NormalPdf(double x) => Math.Exp(-0.5 * x * x) * InvSqrt2Pi;

	/// <summary>
	/// Cumulative distribution function of the standard normal distribution.
	/// Uses the Abramowitz & Stegun approximation (accuracy ~1.5e-7).
	/// </summary>
	internal static double NormalCdf(double x)
	{
		const double a1 = 0.254829592, a2 = -0.284496736, a3 = 1.421413741, a4 = -1.453152027, a5 = 1.061405429, p = 0.3275911;
		int sign = x < 0 ? -1 : 1;
		x = Math.Abs(x) * InvSqrt2;
		double t = 1.0 / (1.0 + p * x);
		double y = 1.0 - (((((a5 * t + a4) * t) + a3) * t + a2) * t + a1) * t * Math.Exp(-x * x);
		return 0.5 * (1.0 + sign * y);
	}

	/// <summary>Per-share mark of a HELD leg — what exit thresholds (take-profit, stop) and mark-to-market read. A two-sided book
	/// marks at mid. A one-sided book (one side genuinely 0 — the far-OTM/expiry-day norm) has no mid; it marks at the side
	/// closing the leg would trade: a long leg at its bid (a bid-0 wing is worth $0 to sell), a short leg at its ask (falling back
	/// to the bid when nobody offers). Neither the plain average (ask/2) nor the live side (the ask) is a price the position could
	/// close at — both overvalue an unbid long wing, so a take-profit could fire on profit the close then fails to realize.</summary>
	internal static decimal HeldLegMark(decimal bid, decimal ask, bool isLong) =>
		bid > 0m && ask > 0m ? (bid + ask) / 2m : isLong ? bid : (ask > 0m ? ask : bid);

	/// <summary>Computes intrinsic value of an option at a given underlying price.</summary>
	internal static decimal Intrinsic(decimal underlyingPrice, decimal strike, string callPut) =>
		callPut == "C" ? Math.Max(0, underlyingPrice - strike) : Math.Max(0, strike - underlyingPrice);

	/// <summary>A two-sided quote's spread as a fraction of the value it actually prices: its extrinsic (mid − intrinsic at
	/// <paramref name="spot"/>), floored at the smaller of the mid and $1. Intrinsic is known from spot, so a deep-ITM mid carries only
	/// the extrinsic as information; measured against the whole mid, a spread wider than the extrinsic reads as tight (2026-11-23 pre-open:
	/// the 12-11 SPY 660C at 65.67/75.70, spot $722.73 — 14% of mid, 126% of its $7.96 extrinsic). Out of the money the extrinsic is the
	/// mid, so the fraction is spread / mid as before; the $1 floor keeps a European deep-ITM quote (mid below intrinsic) or a nearly
	/// all-intrinsic one finite. Spread / mid when <paramref name="parsed"/> or a positive <paramref name="spot"/> is unknown.</summary>
	internal static decimal QuoteSpreadFraction(decimal bid, decimal ask, OptionParsed? parsed, decimal? spot)
	{
		var mid = (bid + ask) / 2m;
		var intrinsic = parsed != null && spot is > 0m ? Intrinsic(spot.Value, parsed.Strike, parsed.CallPut) : 0m;
		return (ask - bid) / Math.Max(mid - intrinsic, Math.Min(mid, 1.00m));
	}

	// --- P&L ---

	/// <summary>Calculates P&L for a single option leg at expiration (intrinsic only).</summary>
	internal static decimal OptionPnLAtExpiration(decimal underlyingPrice, decimal strike, string callPut, Side side, int qty, decimal premium)
	{
		var pnlPerContract = side == Side.Buy ? Intrinsic(underlyingPrice, strike, callPut) - premium : premium - Intrinsic(underlyingPrice, strike, callPut);
		return pnlPerContract * qty * 100;
	}

	/// <summary>
	/// Computes P&L for a single leg. Uses Black-Scholes if the leg has time remaining
	/// past the evaluation date; otherwise uses intrinsic value.
	/// </summary>
	internal static decimal LegPnLWithBs(decimal underlyingPrice, OptionParsed parsed, string symbol, Side side, int qty, decimal premium, DateTime evaluationDate, AnalysisOptions opts)
	{
		var legValue = LegContractValueWithBs(underlyingPrice, parsed, symbol, side, evaluationDate, opts);
		var pnlPerContract = side == Side.Buy ? legValue - premium : premium - legValue;
		return pnlPerContract * qty * 100;
	}

	/// <summary>
	/// Canonical per-leg contract value at underlying <paramref name="spot"/> and <paramref name="evalDate"/>:
	/// Black-Scholes when the leg still has time past the eval date and an IV is known, intrinsic otherwise.
	/// Dividend-adjusts the spot for any ex-dates the leg trades through (see <see cref="DividendAdjustedSpot"/>).
	/// This is the SINGLE per-leg pricer shared by the position analyzer (report / analyze break-evens and the
	/// time-decay grid) and the opener scorer (calendar/diagonal long-leg value, multi-leg terminal value), so
	/// both engines price an identical leg to the same number.
	/// </summary>
	internal static decimal LegValueAt(decimal spot, DateTime evalDate, OptionParsed parsed, decimal? iv, IReadOnlyList<DividendEvent>? dividends)
		=> LegValueAt(spot, evalDate, parsed, iv, DividendPresentValue(dividends, evalDate, parsed.ExpiryDate.Date + MarketClose, RiskFreeRate));

	/// <summary><see cref="LegValueAt(decimal, DateTime, OptionParsed, decimal?, IReadOnlyList{DividendEvent}?)"/> with the
	/// dividend present value over (<paramref name="evalDate"/>, expiry] already computed — for a caller valuing one leg at
	/// one instant across many spots, where that PV is the same every time.</summary>
	internal static decimal LegValueAt(decimal spot, DateTime evalDate, OptionParsed parsed, decimal? iv, decimal dividendPv)
	{
		var expirationTime = parsed.ExpiryDate.Date + MarketClose;
		if (!iv.HasValue || evalDate >= expirationTime)
			return Intrinsic(spot, parsed.Strike, parsed.CallPut);
		return BlackScholes(SpotLessDividends(spot, dividendPv), parsed.Strike, MarketClock.Between(parsed.Root, evalDate, expirationTime), RiskFreeRate, iv.Value, parsed.CallPut);
	}

	/// <summary>
	/// Per-share contract value for a position leg, resolving IV (override / calibrated / broker) and the
	/// leg's dividend schedule from <paramref name="opts"/>, then delegating to <see cref="LegValueAt"/>.
	/// </summary>
	internal static decimal LegContractValueWithBs(decimal underlyingPrice, OptionParsed parsed, string symbol, Side side, DateTime evaluationDate, AnalysisOptions opts)
		=> LegValueAt(underlyingPrice, evaluationDate, parsed, GetLegIv(side, symbol, opts), GetLegDividends(parsed.Root, opts));

	/// <summary>The single authoritative "what is this leg worth right now / at the eval point" per-share
	/// mark, shared by the open-positions aggregate (report/analyze summary) and each position's break-even
	/// panel so a per-position "Current P&L" and the portfolio total always reconcile to the same math.
	/// Returns null when the leg can't be priced (no resolvable spot in theoretical mode; no two-sided quote
	/// otherwise). Modes:
	/// <list type="bullet">
	/// <item><b>Theoretical</b> — pure model at the (override-or-market) spot and the current eval instant.</item>
	/// <item><b>Default</b> — the observed bid/ask mid; with a --spot override, shifted by the model's value
	/// change from the market spot to the override. For a FUTURE eval date the market-spot reference is taken
	/// at <see cref="ObservationInstant"/> (when the mid was struck) so the shift carries elapsed theta, not
	/// just the spot move; same-day/past keep the plain `now` reference (byte-identical).</item>
	/// </list></summary>
	internal static decimal? LegMarkPerShare(OptionParsed parsed, string symbol, Side side, AnalysisOptions opts)
	{
		// Price TO the eval instant the grid's eval column uses, so the headline and grid reconcile (a future --date → that instant; else
		// the observation instant — see EvaluationInstant). refInstant (where the mid was struck) is always the observation instant, so an
		// override delta carries both the spot move and the elapsed theta.
		var evalInstant = EvaluationInstant(DateTime.Now);
		var refInstant = ObservationInstant();
		if (opts.Theoretical)
		{
			var spot = opts.UnderlyingPriceOverrides != null && opts.UnderlyingPriceOverrides.TryGetValue(parsed.Root, out var op) ? op
					 : opts.UnderlyingPrices != null && opts.UnderlyingPrices.TryGetValue(parsed.Root, out var up) ? up : (decimal?)null;
			if (!spot.HasValue) return null;
			return LegContractValueWithBs(spot.Value, parsed, symbol, side, evalInstant, opts);
		}

		if (opts.OptionQuotes == null || !opts.OptionQuotes.TryGetValue(symbol, out var quote) || !quote.Bid.HasValue || !quote.Ask.HasValue)
			return null;
		var mark = (quote.Bid.Value + quote.Ask.Value) / 2m;
		// A --spot or --iv scenario shifts the mid by the model's change from the market state (real spot, market IV, when the mid was
		// struck) to the scenario. The reference must be the market's IV: priced with the override on both sides, an IV scenario's own
		// effect cancels out and the mark stays at the mid.
		var spotOverride = opts.UnderlyingPriceOverrides != null && opts.UnderlyingPriceOverrides.TryGetValue(parsed.Root, out var ovSpot) ? ovSpot : (decimal?)null;
		var ivOverride = opts.IvOverrides != null && opts.IvOverrides.ContainsKey(symbol);
		if ((spotOverride.HasValue || ivOverride) && opts.UnderlyingPrices != null && opts.UnderlyingPrices.TryGetValue(parsed.Root, out var mktSpot))
		{
			mark += LegContractValueWithBs(spotOverride ?? mktSpot, parsed, symbol, side, evalInstant, opts)
				  - LegContractValueWithBs(mktSpot, parsed, symbol, side, refInstant, MarketState(opts));
		}
		return mark;
	}

	/// <summary><paramref name="opts"/> without its --iv scenario: legs price on the market's IV (calibrated, else vendor). The reference
	/// a scenario is measured from — the market-anchored grid's basis and the headline mark's shift.</summary>
	internal static AnalysisOptions MarketState(AnalysisOptions opts) => opts.IvOverrides == null ? opts : opts with { IvOverrides = null };

	/// <summary>Computes total P&L at expiration for all legs (intrinsic value only).</summary>
	internal static decimal StrategyPnLAtExpiration(decimal underlyingPrice, List<(PositionRow row, OptionParsed parsed, string symbol)> legs, int qty) =>
		legs.Sum(l => OptionPnLAtExpiration(underlyingPrice, l.parsed.Strike, l.parsed.CallPut, l.row.Side, qty, GetPremium(l.row)));

	/// <summary>Computes total P&L using Black-Scholes for legs with remaining time.</summary>
	internal static decimal StrategyPnLWithBs(decimal underlyingPrice, List<(PositionRow row, OptionParsed parsed, string symbol)> legs, int qty, DateTime evaluationDate, AnalysisOptions opts) =>
		legs.Sum(l => LegPnLWithBs(underlyingPrice, l.parsed, l.symbol, l.row.Side, qty, GetPremium(l.row), evaluationDate, opts));

	/// <summary>
	/// Computes total P&L across merged legs where each leg has its own net qty.
	/// Used by the combined break-even analyzer. Unlike <see cref="StrategyPnLWithBs"/>,
	/// this does not assume a uniform per-leg quantity.
	/// </summary>
	internal static decimal StrategyPnLWithBsMixed(decimal underlyingPrice, List<MergedLeg> legs, DateTime evaluationDate, AnalysisOptions opts)
	{
		decimal total = 0m;
		foreach (var leg in legs)
		{
			if (leg.IsStock) continue;
			total += LegPnLWithBs(underlyingPrice, leg.Parsed!, leg.Symbol, leg.Side, leg.Qty, leg.Price, evaluationDate, opts);
		}
		return total;
	}

	// --- IV Lookup ---

	internal static decimal? GetLegIv(Side side, string symbol, AnalysisOptions opts)
	{
		if (opts.IvOverrides != null && opts.IvOverrides.TryGetValue(symbol, out var perLegIv))
			return perLegIv;
		// Calibrated IV (back-solved from the leg's live mid) takes precedence over the broker's reported
		// IV so the today column reproduces market mid and future columns decay on the same, mid-consistent
		// surface. A user --iv override still wins; legs that couldn't be calibrated fall through to broker IV.
		if (opts.CalibratedIv != null && opts.CalibratedIv.TryGetValue(symbol, out var calibrated))
			return calibrated;
		if (opts.OptionQuotes != null && opts.OptionQuotes.TryGetValue(symbol, out var quote))
		{
			// Such legs fall back to the quote's HV as the sanest available surface; with no HV either they
			// return null and price at intrinsic. See TrustedVendorIv for why the book has to be two-sided.
			if (TrustedVendorIv(quote) is { } vendorIv) return vendorIv;
			if (quote.HistoricalVolatility is > 0m)
				return quote.HistoricalVolatility.Value;
		}
		return null;
	}

	/// <summary>The quote's vendor-reported IV, but only when it carries a live TWO-SIDED book (bid &gt; 0 AND
	/// ask &gt; 0); null otherwise so callers fall through to their own surface. A one-sided or empty book —
	/// off-hours residue, a dead or just-expired contract — reports an IV anchored to no tradeable price at all:
	/// a no-bid/0.01-ask SPY 745P carried Schwab IV 145% and repriced a 1-DTE leg to a multiple of its real
	/// value, and a no-bid/0.01-ask SPCX 110P carried IV 887%, which collapsed that strike's dollar gamma from
	/// $13.4M to $1.0M and rearranged the whole GEX heatmap. A crossed book (ask under bid) is a feed anomaly, not a market, and is
	/// refused the same way. Every consumer of a vendor IV must go through here.</summary>
	internal static decimal? TrustedVendorIv(OptionContractQuote quote)
		=> quote.ImpliedVolatility is > 0m && quote.Bid is > 0m && quote.Ask is { } ask && ask >= quote.Bid.Value ? quote.ImpliedVolatility : null;

	/// <summary>The one back-solve of an option quote's IV from its NBBO mid: every caller that turns a quote into an IV goes
	/// through here (or <see cref="QuoteIv"/>), live and backtest alike, so the checks below can't drift between copies. Null when:
	/// <list type="bullet">
	/// <item>the contract isn't a call/put or has expired at <paramref name="time"/>;</item>
	/// <item>the book isn't two-sided and uncrossed (bid &gt; 0, ask ≥ bid) — a one-sided book has no mid, and a lone side or a stale
	/// last print is not one;</item>
	/// <item>the bid doesn't exceed intrinsic at <paramref name="spot"/>: the mid's time value is then smaller than the half-spread, so the
	/// solved vol is quote noise (deep-ITM legs in a wide or off-hours book collapse to a near-zero IV that craters POP, expected move and
	/// gamma downstream);</item>
	/// <item>the solve lands on the solver's clamp (≤ 1.1% or ≥ 499%): <see cref="ImpliedVol"/> returns its bound when the mid sits
	/// outside the model's range, which is a rejection, not a vol.</item>
	/// </list>
	/// <paramref name="spot"/> is the basis the IV will be paired with: the raw spot for quote-level IVs (the strike picker, rules and GEX
	/// pair them with the raw spot), the dividend-adjusted spot where the caller prices dividend-aware (<see cref="TryMarketImpliedIv"/>).</summary>
	internal static decimal? MidImpliedVol(OptionContractQuote quote, OptionParsed parsed, decimal spot, OptionTime time, double? riskFreeRate = null)
	{
		if (parsed.CallPut is not ("C" or "P") || time.IsExpired || spot <= 0m) return null;
		if (quote.Bid is not > 0m || quote.Ask is not { } ask || ask < quote.Bid.Value) return null;
		var bid = quote.Bid.Value;
		if (bid <= Intrinsic(spot, parsed.Strike, parsed.CallPut)) return null;
		try
		{
			var iv = ImpliedVol(spot, parsed.Strike, time, riskFreeRate ?? RiskFreeRate, (bid + ask) / 2m, parsed.CallPut);
			return iv > 0.011m && iv < 4.99m ? iv : null;
		}
		catch (ArithmeticException) { return null; }
	}

	/// <summary>A quote's IV: the mid back-solve (<see cref="MidImpliedVol"/>), else the vendor's reported IV on the root's trading clock
	/// when the book is two-sided (<see cref="TrustedVendorIv"/>; the deep-ITM case, where the mid can't be inverted but the vendor's model
	/// can), else null. The vendor value is read from <see cref="OptionContractQuote.VendorImpliedVolatility"/> when a previous pass already
	/// replaced ImpliedVolatility, so resolving twice gives the same answer. A historical quote has no vendor IV, which is the only way the
	/// backtest's answer can differ from live's for the same book.</summary>
	internal static decimal? QuoteIv(OptionContractQuote quote, OptionParsed parsed, decimal spot, OptionTime time, double? riskFreeRate = null)
	{
		if (MidImpliedVol(quote, parsed, spot, time, riskFreeRate) is { } solved) return solved;
		var vendor = TrustedVendorIv(quote with { ImpliedVolatility = quote.VendorImpliedVolatility ?? quote.ImpliedVolatility });
		return vendor is { } v && !time.IsExpired ? ClockSigma(v, time) : null;
	}

	/// <summary><paramref name="quote"/> with ImpliedVolatility set to <see cref="QuoteIv"/> (null when none) and the vendor's own value kept in
	/// VendorImpliedVolatility. The single quote normalization live (<see cref="WebullAnalytics.AI.Sources.LiveQuoteSource"/>) and the
	/// backtest (<see cref="WebullAnalytics.AI.Backtest.QuotesQuoteSource"/>) both apply to every option quote they hand out.</summary>
	internal static OptionContractQuote WithQuoteIv(OptionContractQuote quote, OptionParsed parsed, decimal spot, OptionTime time, double? riskFreeRate = null)
		=> quote with { ImpliedVolatility = QuoteIv(quote, parsed, spot, time, riskFreeRate), VendorImpliedVolatility = quote.VendorImpliedVolatility ?? quote.ImpliedVolatility };

	/// <summary><see cref="MidImpliedVol"/> for <paramref name="symbol"/>'s quote with the time measured from <paramref name="asOf"/> to the
	/// expiry close. Pass the dividend-adjusted spot when the IV feeds a dividend-aware price (<see cref="LegContractValueWithBs"/>), so the
	/// dividend isn't counted twice. Null when the quote is missing or fails MidImpliedVol's checks; callers fall back to the quote's own IV.</summary>
	internal static decimal? TryMarketImpliedIv(string symbol, OptionParsed parsed, decimal spot, DateTime asOf, IReadOnlyDictionary<string, OptionContractQuote> quotes)
		=> quotes.TryGetValue(symbol, out var q) ? MidImpliedVol(q, parsed, spot, MarketClock.Between(parsed.Root, asOf, parsed.ExpiryDate.Date + MarketClose)) : null;

	/// <summary>IV for a leg whose book is ask-only (ask &gt; 0, bid missing or zero), where <see cref="TryMarketImpliedIv"/> has no mid to
	/// invert. The ask is still a tradeable price, so the leg is worth at most the ask: the IV is the quote's HV capped at the ask-implied IV
	/// (the ask-implied IV alone without an HV). Without the cap a one-sided book at the open priced on HV alone: on 2026-12-01 09:31 the
	/// SPY 757C 12-08 (no bid, ask 0.60) priced at HV 32.1% to $5.90, ten times its ask, and marked a 751/757 diagonal at -112% of its debit.
	/// Returns null when the book has a positive bid (a two-sided book is <see cref="TryMarketImpliedIv"/>'s), no ask, an ask at or below
	/// intrinsic, or the leg has expired.</summary>
	internal static decimal? TryAskBoundedIv(string symbol, OptionParsed parsed, decimal spot, DateTime asOf, IReadOnlyDictionary<string, OptionContractQuote> quotes)
	{
		if (!quotes.TryGetValue(symbol, out var q)) return null;
		if (q.Bid is > 0m || q.Ask is not > 0m) return null;
		if (q.Ask.Value <= Intrinsic(spot, parsed.Strike, parsed.CallPut)) return null;
		var t = MarketClock.Between(parsed.Root, asOf, parsed.ExpiryDate.Date + MarketClose);
		if (t.IsExpired) return null;
		var askIv = ImpliedVol(spot, parsed.Strike, t, RiskFreeRate, q.Ask.Value, parsed.CallPut);
		return q.HistoricalVolatility is > 0m ? Math.Min(q.HistoricalVolatility.Value, askIv) : askIv;
	}

	/// <summary>Dividend schedule for a leg's underlying root, or null when none is known (no adjustment).</summary>
	internal static IReadOnlyList<DividendEvent>? GetLegDividends(string root, AnalysisOptions opts) =>
		opts.Dividends != null && opts.Dividends.TryGetValue(root, out var divs) ? divs : null;

	// --- Shared helpers ---

	internal static decimal GetPremium(PositionRow row) => row.AdjustedAvgPrice ?? row.AvgPrice;

	// --- Price Ladder / Chart ---

	internal static decimal GetPriceStep(decimal referencePrice) => referencePrice switch
	{
		< 10m => 0.50m,
		< 25m => 1m,
		< 100m => 2.50m,
		< 250m => 5m,
		_ => 10m
	};

	/// <summary>Generates a price ladder of ~10 price points centered around notable prices.</summary>
	internal static List<PricePnL> BuildPriceLadder(List<decimal> notablePrices, decimal step, Func<decimal, decimal> pnlAt, Func<decimal, decimal, decimal?> valueAt)
	{
		ComputePriceRange(notablePrices, step, out var min, out var max);

		const int maxExtensions = 50;
		for (int i = 0; i < maxExtensions && Math.Round(pnlAt(max), 2) > 0; i++)
			max += step;
		for (int i = 0; i < maxExtensions && min > 0 && Math.Round(pnlAt(min), 2) > 0; i++)
			min = Math.Max(0, min - step);

		var prices = new SortedSet<decimal>();
		for (var p = min; p <= max + step / 2; p += step)
			prices.Add(Math.Round(p, 2));
		prices.Add(Math.Round(max, 2));
		foreach (var p in notablePrices.Where(np => np >= 0))
			prices.Add(Math.Round(p, 2));

		return prices.Select(p =>
		{
			var pnl = Math.Round(pnlAt(p), 2);
			return new PricePnL(p, pnl, valueAt(p, pnl));
		}).ToList();
	}

	/// <summary>Computes the price range [min, max] for a price ladder or chart.</summary>
	internal static void ComputePriceRange(List<decimal> notablePrices, decimal step, out decimal min, out decimal max)
	{
		min = notablePrices.Min() - 2 * step;
		max = notablePrices.Max() + 2 * step;
		if (min < 0) min = 0;
		while ((max - min) / step + 1 < 8)
		{
			min = Math.Max(0, min - step);
			max += step;
		}
	}

	/// <summary>Generates ~100 evenly-spaced data points for smooth chart rendering.</summary>
	internal static List<PricePnL> BuildChartData(List<decimal> notablePrices, decimal step, Func<decimal, decimal> pnlAt, Func<decimal, decimal, decimal?> valueAt)
	{
		ComputePriceRange(notablePrices, step, out var min, out var max);
		const int pointCount = 100;
		var chartStep = (max - min) / (pointCount - 1);
		var points = new List<PricePnL>(pointCount);
		for (int i = 0; i < pointCount; i++)
		{
			var price = Math.Round(min + chartStep * i, 4);
			var pnl = Math.Round(pnlAt(price), 2);
			points.Add(new PricePnL(price, pnl, valueAt(price, pnl)));
		}
		return points;
	}

	/// <summary>Finds all prices where P&L crosses zero using linear interpolation.</summary>
	/// <summary>
	/// Returns the ladder price whose P&L equals <paramref name="targetPnL"/>. When the target is reached
	/// across a flat plateau (e.g., max profit at every S ≥ strike), prefers boundary points where the
	/// adjacent ladder price is not at the target, then breaks ties by closeness to <paramref name="spot"/>.
	/// </summary>
	internal static decimal? FindPriceAtPnL(List<PricePnL> ladder, decimal targetPnL, decimal? spot)
	{
		if (ladder == null || ladder.Count == 0) return null;
		const decimal tolerance = 0.01m;

		var sorted = ladder.OrderBy(p => p.UnderlyingPrice).ToList();
		bool IsTarget(int i) => Math.Abs(sorted[i].PnL - targetPnL) <= tolerance;

		var boundaries = new List<decimal>();
		for (int i = 0; i < sorted.Count; i++)
		{
			if (!IsTarget(i)) continue;
			var leftEdge = i == 0 || !IsTarget(i - 1);
			var rightEdge = i == sorted.Count - 1 || !IsTarget(i + 1);
			if (leftEdge || rightEdge) boundaries.Add(sorted[i].UnderlyingPrice);
		}

		var candidates = boundaries.Count > 0 ? boundaries : sorted.Where((_, i) => IsTarget(i)).Select(p => p.UnderlyingPrice).ToList();
		if (candidates.Count == 0) return null;
		if (spot.HasValue) return candidates.OrderBy(p => Math.Abs(p - spot.Value)).First();
		return candidates.First();
	}

	internal static List<decimal> FindBreakEvensNumerically(List<PricePnL> ladder, Func<decimal, decimal>? pnlFunc = null)
	{
		var results = new List<decimal>();
		for (var i = 0; i < ladder.Count - 1; i++)
		{
			var curr = ladder[i];
			var next = ladder[i + 1];
			if (curr.PnL == 0)
			{
				results.Add(curr.UnderlyingPrice);
				continue;
			}
			// When a continuous pnlFunc is available, use it directly for sign-change detection so
			// that 2-decimal rounding in the ladder (from BuildPriceLadder) does not shift the bracket
			// and produce a different break-even than CandidateScorer, which scans the unrounded curve.
			var pCurr = pnlFunc != null ? pnlFunc(curr.UnderlyingPrice) : curr.PnL;
			var pNext = pnlFunc != null ? pnlFunc(next.UnderlyingPrice) : next.PnL;
			if ((pCurr > 0 && pNext < 0) || (pCurr < 0 && pNext > 0))
			{
				if (pnlFunc != null)
				{
					var (nA, nB) = NarrowBracket(pnlFunc, curr.UnderlyingPrice, next.UnderlyingPrice);
					var beVal = BisectBreakEven(pnlFunc, nA, nB);
					results.Add(beVal);
				}
				else
				{
					var fraction = Math.Abs(pCurr) / (Math.Abs(pCurr) + Math.Abs(pNext));
					results.Add(Math.Round(curr.UnderlyingPrice + fraction * (next.UnderlyingPrice - curr.UnderlyingPrice), 2));
				}
			}
		}
		if (ladder.Count > 0 && ladder[^1].PnL == 0 && (results.Count == 0 || results[^1] != ladder[^1].UnderlyingPrice))
			results.Add(ladder[^1].UnderlyingPrice);
		return results;
	}

	/// <summary>Canonical breakeven bisection on a continuous P&L curve known to have a single sign change in
	/// [<paramref name="a"/>, <paramref name="b"/>] (with <paramref name="a"/> < <paramref name="b"/>). Stops when
	/// the interval is ≤ 0.005 (sub-cent on a $25 underlying), capped at 60 iterations. Returns the unrounded
	/// midpoint — callers round only at display time. Shared by the opener scorer's breakeven search and the
	/// analyzer/rule numerical break-even finders so both engines agree to the same precision.</summary>
	internal static decimal BisectBreakEven(Func<decimal, decimal> pnl, decimal a, decimal b)
	{
		var fa = pnl(a);
		for (var i = 0; i < 60; i++)
		{
			var mid = (a + b) / 2m;
			if (b - a <= 0.0001m) return mid;
			var fm = pnl(mid);
			if ((fa < 0m && fm < 0m) || (fa >= 0m && fm >= 0m)) { a = mid; fa = fm; }
			else { b = mid; }
		}
		return (a + b) / 2m;
	}

	/// <summary>Narrows a coarse bracket [a, b] to the ≤$0.01 interval of the $0.01 grid a, a + 0.01, …, b that holds
	/// the sign change, so that both break-even engines start bisection from the same bracket and produce an identical
	/// display value. Without this, the scorer (120-step ±60% scan) and the analyzer (strike-step ladder) find different
	/// coarse brackets; bisecting from different brackets on the same continuous curve gives results that differ by
	/// ~$0.0001–$0.0002 — invisible in absolute terms but enough to straddle a $0.005 display boundary and show
	/// $22.21 vs $22.22. The grid interval is found by bisecting over grid indices (a coarse bracket holds a single
	/// crossing), not by walking every cent. Returns (a, b) unchanged when the bracket is already ≤$0.01 or its
	/// ends do not have strictly opposite signs.</summary>
	internal static (decimal a, decimal b) NarrowBracket(Func<decimal, decimal> fn, decimal a, decimal b)
	{
		if (b - a <= 0.01m) return (a, b);
		var pA = fn(a);
		var pB = fn(b);
		if (!((pA > 0m && pB < 0m) || (pA < 0m && pB > 0m))) return (a, b);
		var n = (int)Math.Ceiling((b - a) / 0.01m);
		int lo = 0, hi = n;
		while (hi - lo > 1)
		{
			var mid = (lo + hi) / 2;
			var pM = fn(CentGridPoint(a, b, n, mid));
			if (pM != 0m && (pM > 0m) == (pA > 0m)) lo = mid;
			else hi = mid;
		}
		return (CentGridPoint(a, b, n, lo), CentGridPoint(a, b, n, hi));
	}

	private static decimal CentGridPoint(decimal a, decimal b, int n, int i) => i >= n ? b : a + 0.01m * i;

	// --- Implied Volatility ---

	/// <summary>Back-solves implied volatility on the BlackScholes pricing function. Returns a vol in
	/// [0.01, 5.0]. Newton-Raphson is the fast path; for deep OTM/ITM legs where Newton overshoots or
	/// stalls (tiny vega), falls back to bisection on the monotone price→vol curve. Converges to within
	/// $0.005 of marketPrice or returns the nearest bound when the price is outside the [0.01, 5.0] range.</summary>
	internal static decimal ImpliedVol(decimal spot, decimal strike, OptionTime time, double riskFreeRate, decimal marketPrice, string callPut)
	{
		decimal vol = 0.3m;
		for (var i = 0; i < 50; i++)
		{
			var price = BlackScholes(spot, strike, time, riskFreeRate, vol, callPut);
			var vega = Vega(spot, strike, time, riskFreeRate, vol);
			var diff = price - marketPrice;
			if (Math.Abs(diff) < 0.005m) return vol;
			// Vega is non-negative; for a deep OTM/ITM leg it's tiny-but-nonzero, where the price is
			// effectively vol-insensitive and Newton overshoots (a single `diff / vega` step jumps the
			// vol past the [0.01, 5.0] range) or divides by ~1e-30 and overflows the decimal range. In
			// either case Newton can't be trusted here — hand off to bisection, which is robust because
			// the BlackScholes price is monotone increasing in vol.
			if (vega <= 1e-8m) break;
			vol -= diff / vega;
			if (vol <= 0.01m || vol >= 5m) break;
		}

		// Bisection fallback. The price is monotone in vol, so f(vol) = price(vol) - marketPrice has at
		// most one sign change in [0.01, 5.0]; clamp to the bound when the market price sits outside it.
		decimal Excess(decimal v) => BlackScholes(spot, strike, time, riskFreeRate, v, callPut) - marketPrice;
		if (Excess(0.01m) >= 0m) return 0.01m;
		if (Excess(5m) <= 0m) return 5m;
		return BisectBreakEven(Excess, 0.01m, 5m);
	}

	/// <summary>Vega of a European option under Black-Scholes: partial derivative of price w.r.t. the clock's vol σ
	/// (∂/∂σc · ∂σc/∂σ = S·φ(d1)·√T_cal · √(T_var/T_cal) = S·φ(d1)·√T_var).</summary>
	internal static decimal Vega(decimal spot, decimal strike, OptionTime time, double riskFreeRate, decimal iv)
	{
		if (time.IsExpired) return 0m;
		var S = (double)spot;
		var K = (double)strike;
		var T = time.CalendarYears;
		var r = riskFreeRate;
		if ((double)iv <= 0) return 0m;
		var sigma = CalendarSigma((double)iv, time);
		var sqrtT = Math.Sqrt(T);
		var d1 = (Math.Log(S / K) + (r + 0.5 * sigma * sigma) * T) / (sigma * sqrtT);
		var pdf = NormalPdf(d1);
		return (decimal)(S * pdf * Math.Sqrt(time.VarianceYears));
	}

	/// <summary>Gamma of a European option under Black-Scholes: second derivative of price w.r.t. spot. Same formula for calls and puts.</summary>
	internal static decimal Gamma(decimal spot, decimal strike, OptionTime time, double riskFreeRate, decimal iv)
	{
		if (time.IsExpired || iv <= 0m) return 0m;
		double s = (double)spot, k = (double)strike, sigma = CalendarSigma((double)iv, time), t = time.CalendarYears, r = riskFreeRate;
		var sqrtT = Math.Sqrt(t);
		var d1 = (Math.Log(s / k) + (r + 0.5 * sigma * sigma) * t) / (sigma * sqrtT);
		var pdf = NormalPdf(d1);
		return (decimal)(pdf / (s * sigma * sqrtT));
	}

	/// <summary>Vanna of a European option under Black-Scholes — the cross-derivative ∂²V/∂S∂σ, equivalently ∂Δ/∂σ:
	/// how much an option's delta moves per 1.00 (= 100 vol points) change in implied vol. Same formula for calls and
	/// puts (both share d1/d2), so the dealer long-call / short-put sign convention is applied by the caller exactly as
	/// it is for gamma.
	///
	/// <para>Unlike gamma this is SIGNED and flips at d2 = 0 (just below the money): strikes BELOW that point have
	/// negative vanna (K &lt; S ⇒ d2 &gt; 0), strikes above it positive. It is also ~0 at the money and peaks around
	/// d2 = ±1, so the biggest contributors sit off the money, not on it. That sign flip is the whole point — it is why
	/// an IV move produces a directional hedging flow rather than a symmetric one, and why a "max |vanna| strike" is not
	/// a price magnet the way a gamma pile is.</para></summary>
	internal static decimal Vanna(decimal spot, decimal strike, OptionTime time, double riskFreeRate, decimal iv)
	{
		if (time.IsExpired || iv <= 0m) return 0m;
		// ∂Δ/∂σ = −φ(d1)·d2/σc · ∂σc/∂σ = −φ(d1)·d2/σ (σc = clock σ rescaled to calendar time).
		double s = (double)spot, k = (double)strike, sigma = CalendarSigma((double)iv, time), t = time.CalendarYears, r = riskFreeRate;
		var sqrtT = Math.Sqrt(t);
		var d1 = (Math.Log(s / k) + (r + 0.5 * sigma * sigma) * t) / (sigma * sqrtT);
		var d2 = d1 - sigma * sqrtT;
		var pdf = NormalPdf(d1);
		return (decimal)(-pdf * d2 / (double)iv);
	}
}
