using System.Text.Json;
using WebullAnalytics.Api;
using WebullAnalytics.Pricing;
using WebullAnalytics.Utils;

namespace WebullAnalytics.AI.Sources;

/// <summary>Live option-chain vendor backing <see cref="LiveQuoteSource"/>. Webull is the default (sniffed
/// session). Schwab pulls the chains API's real NBBO — a cross-check for when Webull's API quotes diverge
/// from its own platform.</summary>
internal enum QuoteVendor { Webull, Schwab }

/// <summary>Live option-chain quote source. Webull is the default backing vendor (Yahoo's chain endpoint omits
/// the historical-vol and 5-day IV fields the scorer relies on and exhibits throttling / gaps the AI pipeline
/// can't tolerate); Schwab is selectable via <c>--vendor schwab</c> to cross-check Webull's feed. Either vendor
/// returns the full chain for the requested expiry window, so the opener can enumerate the strike ladder.
/// Webull requires <c>api-config.json</c> populated by <c>wa sniff</c>; Schwab requires <c>wa schwab login</c>.</summary>
internal sealed class LiveQuoteSource : IQuoteSource
{
	private readonly QuoteVendor _vendor;
	private readonly LiveBookStore? _recorder;
	private readonly LiveBookStore? _replay;

	/// <param name="recorder">When set, every Schwab chain fetched is recorded there for the decision instant it was fetched for (the watch and scan).</param>
	public LiveQuoteSource(QuoteVendor vendor = QuoteVendor.Webull, LiveBookStore? recorder = null) : this(vendor, recorder, null) { }

	private LiveQuoteSource(QuoteVendor vendor, LiveBookStore? recorder, LiveBookStore? replay)
	{
		_vendor = vendor;
		_recorder = recorder;
		_replay = replay;
	}

	/// <summary>The Schwab source serving the chains recorded in <paramref name="store"/> for each decision instant instead of fetching: every step
	/// after the fetch (the quote-time anchor, the IV normalization, the spot filter) is the live code itself. A window with no recording returns no chain.</summary>
	internal static LiveQuoteSource Replaying(LiveBookStore store) => new(QuoteVendor.Schwab, null, store);

	/// <summary>The single seam every live-quote command resolves its vendor through so scan/watch/analyze/
	/// report/gex/regime all choose identically. Precedence: an explicit <c>--vendor</c> flag
	/// (<paramref name="cliVendor"/>) wins; otherwise the top-level <c>"vendor"</c> in config.json; otherwise
	/// Webull. ai-config's old <c>quoteSource</c> is no longer consulted — config.json is the single source of truth.</summary>
	internal static QuoteVendor ResolveVendor(string? cliVendor)
	{
		var s = cliVendor;
		if (string.IsNullOrWhiteSpace(s))
		{
			var root = Program.LoadAppConfigRoot();
			if (root != null && root.TryGetString("vendor", out var cfg)) s = cfg;
		}
		return ParseVendor(s);
	}

	/// <summary>Maps a vendor string to <see cref="QuoteVendor"/> (schwab → Schwab, anything else → Webull).</summary>
	internal static QuoteVendor ParseVendor(string? s) =>
		string.Equals(s?.Trim(), "schwab", StringComparison.OrdinalIgnoreCase) ? QuoteVendor.Schwab : QuoteVendor.Webull;

	/// <summary>Canonical lowercase name for a vendor, for logging / source-tagging.</summary>
	internal static string VendorName(QuoteVendor v) => v == QuoteVendor.Schwab ? "schwab" : "webull";

	public async Task<QuoteSnapshot> GetQuotesAsync(
		DateTime asOf, IReadOnlySet<string> optionSymbols, IReadOnlySet<string> tickers,
		CancellationToken cancellation, QuoteOverrides overrides = default)
	{
		var (options, spots, fetchedAtEt) = _vendor == QuoteVendor.Schwab
			? await FetchSchwabAsync(asOf, optionSymbols, tickers, cancellation)
			: await FetchWebullAsync(optionSymbols, cancellation);

		// Back-solve IV from the NBBO mid for every two-sided book — the SAME basis the backtest's
		// QuotesQuoteSource uses (OptionMath.ImpliedVol on the mid). Live previously trusted the vendor's
		// reported ImpliedVolatility field, which the 2026-06-15 cross-vendor audit showed diverges from the
		// mid-implied IV by 10–50 vol points at 0DTE (a vendor IV convention, not a Webull-specific bug). That
		// made the live 0DTE scorer — and EM / PoP / the exit projectors, which all read q.ImpliedVolatility —
		// select different strikes/structures than the NBBO-back-solved backtest the 0DTE settings were tuned
		// on. Re-basing here (the single seam both the opener and WatchLoop fetch through) makes live IV ≡
		// backtest IV, and crucially makes the Webull and Schwab vendors comparable (both scored off the mid,
		// not each vendor's own model IV). Both run the same OptionMath.WithQuoteIv: a two-sided book's vendor IV is the fallback only when
		// the mid can't be inverted (deep ITM); a one-sided book gets no IV at all, since its vendor IV is anchored to no tradeable price.
		// Record when this book was struck BEFORE the back-solve: ObservationInstant() reads it to tell a live premarket
		// book (anchor today's open) from a prior session's leftover book (anchor last close). Schwab stamps every quote
		// (quoteTimeInLong); Webull's QuoteTime is a last-trade time, so it clears the stamp and the clock rule applies.
		OptionMath.LiveQuotesStruckAt = _vendor == QuoteVendor.Schwab
			? QuoteSanity.FreshestLiveQuoteTimeForAnchor(options, fetchedAtEt)
			: (WebullOptionsClient.LastFetchHadLivePremarketBook ? MarketTime.EtToInstant(MarketTime.NowEt()) : null);
		var rebased = NormalizeIvs(options, spots);

		// Filter spots to the tickers requested.
		var filteredSpots = spots.Where(kv => tickers.Contains(kv.Key))
			.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);

		return new QuoteSnapshot(rebased, filteredSpots);
	}

	/// <summary>Webull strategy/list chain + queryBatch fallback. Returns the full chain for each requested
	/// root plus the underlying spot, regardless of which symbols were asked for (one placeholder per root
	/// suffices to trigger the chain fetch).</summary>
	private static async Task<(IReadOnlyDictionary<string, OptionContractQuote> Options, IReadOnlyDictionary<string, decimal> Spots, DateTime FetchedAtEt)> FetchWebullAsync(
		IReadOnlySet<string> optionSymbols, CancellationToken cancellation)
	{
		// Build minimal PositionRow stubs for each option symbol so the fetcher can be reused.
		var rows = optionSymbols.Select(sym => new PositionRow(
			Instrument: sym,
			Asset: Asset.Option,
			OptionKind: "Call",          // placeholder; the fetcher parses the OCC symbol itself
			Side: Side.Buy,
			Qty: 1,
			AvgPrice: 0m,
			Expiry: null,
			MatchKey: MatchKeys.Option(sym)
		)).ToList();

		var config = LoadApiConfig();
		if (config.Webull.Headers.Count == 0) throw new InvalidOperationException("api-config.json has no headers. Run 'sniff' first.");

		var (options, spots) = await WebullOptionsClient.FetchOptionQuotesAsync(config, rows, cancellation);
		return (options, spots, MarketTime.NowEt());
	}

	/// <summary>Schwab chains-API source. Fetches one full strike ladder (<c>range=ALL</c>) per underlying root
	/// over the [min,max] expiry window the requested symbols span — the same full-chain shape the Webull path
	/// returns, so the opener's strike enumeration is unaffected. Roots requested only for a spot (no option
	/// legs) fetch the current day's chain purely to surface the underlying price. Requires <c>wa schwab login</c>.</summary>
	private async Task<(IReadOnlyDictionary<string, OptionContractQuote> Options, IReadOnlyDictionary<string, decimal> Spots, DateTime FetchedAtEt)> FetchSchwabAsync(
		DateTime asOf, IReadOnlySet<string> optionSymbols, IReadOnlySet<string> tickers, CancellationToken cancellation)
	{
		var token = _replay == null ? await SchwabTokenAsync(cancellation) : null;

		// Group the requested expiries by root so each underlying is fetched once over exactly the window it
		// needs. Roots that appear only in `tickers` (spot lookup, no legs) get today's chain for the spot.
		var today = DateOnly.FromDateTime(asOf);
		var windows = new Dictionary<string, (DateOnly Min, DateOnly Max)>(StringComparer.OrdinalIgnoreCase);
		foreach (var sym in optionSymbols)
		{
			var p = ParsingHelpers.ParseOptionSymbol(sym);
			if (p is null) continue;
			var exp = DateOnly.FromDateTime(p.ExpiryDate);
			windows[p.Root] = windows.TryGetValue(p.Root, out var w)
				? (exp < w.Min ? exp : w.Min, exp > w.Max ? exp : w.Max)
				: (exp, exp);
		}
		foreach (var t in tickers)
			if (!windows.ContainsKey(t)) windows[t] = (today, today);

		var options = new Dictionary<string, OptionContractQuote>(StringComparer.OrdinalIgnoreCase);
		var spots = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
		var fetchedAt = DateTime.MinValue;
		foreach (var (root, window) in windows)
		{
			var chain = token != null
				? await FetchSchwabChainAsync(token, asOf, root, window.Min, window.Max, cancellation)
				: _replay!.Load(asOf, VendorName(QuoteVendor.Schwab), root, window.Min, window.Max);
			if (chain == null) continue;
			if (chain.Spot is > 0m) spots[root] = chain.Spot.Value;
			foreach (var q in chain.Quotes) options[q.ContractSymbol] = q;
			if (chain.FetchedAtEt > fetchedAt) fetchedAt = chain.FetchedAtEt;
		}
		return (options, spots, fetchedAt == DateTime.MinValue ? asOf : fetchedAt);
	}

	private static async Task<string> SchwabTokenAsync(CancellationToken cancellation)
	{
		var config = LoadApiConfig();
		if (config.Schwab is null || string.IsNullOrEmpty(config.Schwab.RefreshToken))
			throw new InvalidOperationException("schwab vendor needs Schwab credentials in api-config.json. Run 'wa schwab login' first.");
		return await SchwabAuthClient.GetAccessTokenAsync(config.Schwab, Program.ResolvePath(Program.ApiConfigPath), cancellation);
	}

	/// <summary>One live Schwab chain over <paramref name="root"/>'s window, stamped when it returned, and queued to the recorder (when set) under
	/// the decision instant <paramref name="asOf"/> it was fetched for. Only minute-boundary instants are recorded: a replay decides on the
	/// backtest's minute grid, so a 5 s management slot's books could never be replayed and would multiply the store twelvefold.</summary>
	private async Task<RecordedChain> FetchSchwabChainAsync(string token, DateTime asOf, string root, DateOnly from, DateOnly to, CancellationToken cancellation)
	{
		var (spot, quotes) = await SchwabOptionsClient.FetchChainAsync(token, root, from, to, cancellation, strikeCount: 0);
		var chain = new RecordedChain(MarketTime.NowEt(), spot, quotes);
		if (asOf.TimeOfDay.Ticks % TimeSpan.TicksPerMinute == 0)
			_recorder?.Enqueue(asOf, VendorName(QuoteVendor.Schwab), root, from, to, chain);
		return chain;
	}

	private static ApiConfig LoadApiConfig()
	{
		var configPath = Program.ResolvePath(Program.ApiConfigPath);
		if (!File.Exists(configPath)) throw new InvalidOperationException("api-config.json not found. Run 'sniff' first.");
		return JsonSerializer.Deserialize<ApiConfig>(File.ReadAllText(configPath))
			?? throw new InvalidOperationException("api-config.json is empty.");
	}

	/// <summary>Re-solves ImpliedVolatility from the NBBO mid for every quote whose root is <paramref name="root"/>
	/// (or its SPX/SPXW sibling, which shares the same spot — see <see cref="ParsingHelpers.TryResolveForRoot"/>),
	/// against <paramref name="spot"/> instead of the spot the chain fetch reported. Used by the premarket spot
	/// override: the fetch-time back-solve above ran against the chain's stale prior-session close, so a corrected
	/// spot has to re-base the IVs too or the smile stays skewed by the overnight move. Other roots pass through.</summary>
	internal static IReadOnlyDictionary<string, OptionContractQuote> RebaseIvForSpot(IReadOnlyDictionary<string, OptionContractQuote> options, string root, decimal spot, DateTime asOf)
	{
		var spots = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase) { [root] = spot };
		var rebased = new Dictionary<string, OptionContractQuote>(options.Count, StringComparer.OrdinalIgnoreCase);
		foreach (var (sym, q) in options) rebased[sym] = BackSolveIvFromMid(sym, q, spots);
		return rebased;
	}

	/// <summary>Every quote's IV on the trading-time clock (<see cref="BackSolveIvFromMid"/>) — the single normalization every live chain
	/// fetch goes through (this source, the Webull-direct analyze path, analyze gex), so no consumer ever sees a vendor's calendar-clock IV.</summary>
	internal static Dictionary<string, OptionContractQuote> NormalizeIvs(IReadOnlyDictionary<string, OptionContractQuote> options, IReadOnlyDictionary<string, decimal> spots)
	{
		var normalized = new Dictionary<string, OptionContractQuote>(options.Count, StringComparer.OrdinalIgnoreCase);
		foreach (var (sym, q) in options) normalized[sym] = BackSolveIvFromMid(sym, q, spots);
		return normalized;
	}

	/// <summary>Returns <paramref name="q"/> with its IV from <see cref="OptionMath.WithQuoteIv"/> — the same normalization the backtest's
	/// QuotesQuoteSource applies — with time measured from when the book was struck: ObservationInstant() is now during RTH and the previous
	/// session's close off-hours, the anchor TryMarketImpliedIv's callers use too, so scan and analyze agree on a frozen quote. A root with no
	/// spot can't be solved (spot 0), so its quotes keep only a two-sided vendor IV.</summary>
	private static OptionContractQuote BackSolveIvFromMid(string sym, OptionContractQuote q, IReadOnlyDictionary<string, decimal> spots)
	{
		var p = ParsingHelpers.ParseOptionSymbol(sym);
		if (p is null || p.CallPut is not ("C" or "P")) return q;
		var spot = ParsingHelpers.TryResolveForRoot(spots, p.Root, out var s) ? s : 0m;
		return OptionMath.WithQuoteIv(q, p, spot, MarketClock.Between(p.Root, OptionMath.ObservationInstant(), p.ExpiryDate.Date + OptionMath.MarketClose));
	}
}
