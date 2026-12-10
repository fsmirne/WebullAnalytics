using System.Collections.Concurrent;
using WebullAnalytics.AI.Replay;
using WebullAnalytics.Api;

namespace WebullAnalytics.AI.Sources;

/// <summary>Bridges <see cref="IntradayBarCache"/> to Webull's chart endpoint. Resolves the ticker
/// symbol to a Webull tickerId on first use (cached in-process for the daemon's lifetime), then
/// delegates to <see cref="WebullChartsClient.FetchIntradayBarsAsync"/>.
///
/// Special handling for the SPX index family (SPXW, SPX): the cash index has no extended-hours
/// quotes, so a request for SPXW pre/post-market would return nothing useful. To close the gap, the
/// fetcher transparently merges SPX RTH bars with SPY extended-hours bars (multiplied by the
/// SPX/SPY ratio derived from the prior session's closes). The merged series is in SPX scale
/// throughout — the indicator and the cache never know SPY was involved. No separate SPY folder is
/// created; the resulting bars land in <c>data/intraday/SPXW/</c> alongside RTH SPX data.</summary>
internal static class WebullIntradayBars
{

	// SPX family — tickers whose underlying is the S&P 500 cash index (or a fixed fraction of it),
	// which Webull serves with no extended-hours coverage. These transparently merge SPY pre/post-
	// market bars (converted to the family ticker's price scale via the RTH overlap ratio) with the
	// ticker's RTH bars. XSP is the Mini-SPX index (= SPX/10), same cash-settled, no-ext-hours profile.
	internal static readonly HashSet<string> SpxFamilyTickers = new(StringComparer.OrdinalIgnoreCase) { "SPXW", "SPX", "XSP" };

	// SPX cash-index chart tickerId (verified via Webull's getQuote endpoint — the option-chain
	// namespace value 913324359 is actually SPXC stock, not the S&P 500 index). Fallback only; the
	// RTH chart id is resolved per-ticker via ResolveRthChartTickerId so XSP fetches its own ~758 tape.
	private const long SpxChartTickerId = 913354362L;

	// Resolves the RTH chart tickerId for an SPX-family symbol: SPX/SPXW → S&P 500 cash index
	// (913354362), XSP → Mini-SPX index (925377660). The SPY ext-hours merge then scales to this
	// ticker's price level via the RTH overlap ratio, so XSP lands at ~1/10 SPX scale automatically.
	private static long ResolveRthChartTickerId(string ticker) =>
		WebullChartsClient.TryResolveKnownChartTickerId(ticker, out var id) ? id : SpxChartTickerId;

	// Hard-coded internal fetch counts for the hybrid path. Webull's chart endpoint has an
	// undocumented max-count cap somewhere above ~600 — requests with very large counts silently
	// degrade to a single-bar response. 500 is conservative and proven to return full historical
	// bars (RTH series). For SPY ext-hours, 800 bars at m1 covers ~13 hours = today's pre-market +
	// RTH + AH, enough to overlap with SPX RTH for ratio derivation.
	private const int SpxRthFetchCount = 500;
	private const int SpyExtFetchCount = 800;

	public static IntradayBarFetcher CreateFetcher(ApiConfig apiConfig)
	{
		var tickerIds = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);

		return async (ticker, interval, count, includeExtended, cancellation) =>
		{
			if (SpxFamilyTickers.Contains(ticker))
				return await FetchSpxWithSpyExtendedAsync(apiConfig, ticker, tickerIds, interval, includeOvernight: false, cancellation);

			var tickerId = await ResolveChartTickerIdAsync(ticker, tickerIds, cancellation);
			if (tickerId == null)
			{
				Console.WriteLine($"Webull intraday: could not resolve tickerId for '{ticker}'; intraday signal disabled for this ticker.");
				return Array.Empty<MinuteBar>();
			}
			return await WebullChartsClient.FetchIntradayBarsAsync(apiConfig, tickerId.Value, interval, count, includeExtended, cancellation);
		};
	}

	/// <summary>The VWAP of <paramref name="ticker"/>'s overnight-session tape over the <see cref="OvernightVwapWindow"/> ending at its latest bar, or null
	/// when its latest bar is not an overnight one (the session is closed, or the symbol doesn't trade in it). The SPX family reads SPY's overnight
	/// tape scaled into index units, the same splice as its pre/post-market. Nothing is cached or written: this only feeds an in-memory spot override
	/// (<c>--extended</c> while the overnight session trades).</summary>
	internal static async Task<OvernightSpot?> FetchOvernightSpotAsync(ApiConfig apiConfig, string ticker, CancellationToken cancellation)
	{
		var tickerIds = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);
		if (SpxFamilyTickers.Contains(ticker))
			return OvernightVwap(await FetchSpxWithSpyExtendedAsync(apiConfig, ticker, tickerIds, BarInterval.M1, includeOvernight: true, cancellation));
		if (await ResolveChartTickerIdAsync(ticker, tickerIds, cancellation) is long tickerId)
			return OvernightVwap(await WebullChartsClient.FetchIntradayBarsAsync(apiConfig, tickerId, BarInterval.M1, count: OvernightFetchCount, includeExtended: true, cancellation, includeOvernight: true));
		return null;
	}

	/// <summary>The overnight price of a tape (oldest-first): the <see cref="SessionVwap"/> of its overnight bars that start within <see cref="OvernightVwapWindow"/>
	/// of its latest bar, or null when the latest bar is not an overnight one. Overnight volume is a fraction of a percent of the day's, so one minute's close
	/// is one or two prints; the window's VWAP is the price that traded. Bars with no volume (the SPX family's SPY-scaled splice) make it the window's TWAP.</summary>
	internal static OvernightSpot? OvernightVwap(IReadOnlyList<MinuteBar> bars)
	{
		if (bars.Count == 0 || bars[^1].Close <= 0m || !IsOvernightSession(bars[^1].Timestamp)) return null;
		var latest = bars[^1].Timestamp;
		var window = bars.Where(b => b.Timestamp > latest - OvernightVwapWindow && b.Close > 0m && IsOvernightSession(b.Timestamp)).ToList();
		var vwap = new SessionVwap();
		foreach (var bar in window) vwap.Add(bar);
		return new OvernightSpot(Math.Round(vwap.Value, 2), window[0].Timestamp, latest);
	}

	/// <summary>An overnight-session spot: the VWAP of the minute bars starting <paramref name="From"/> through <paramref name="Through"/>.</summary>
	internal readonly record struct OvernightSpot(decimal Price, DateTimeOffset From, DateTimeOffset Through);

	internal static readonly TimeSpan OvernightVwapWindow = TimeSpan.FromMinutes(5);
	private const int OvernightFetchCount = 15;

	/// <summary>True when a bar stamped <paramref name="barStart"/> falls outside the 04:00–20:00 ET pre/post-market day: the overnight session.
	/// Webull's chart tape carries overnight bars from the 20:00 ET post-market close (still so after 23/5 began on 2026-12-06, when exchanges and the
	/// SIP joined at 21:00), and so does the historical query-mini tape (always overnight=1), so the boundary is the post-market close.</summary>
	internal static bool IsOvernightSession(DateTimeOffset barStart)
	{
		var timeEt = MarketTime.ToEt(barStart).TimeOfDay;
		return timeEt >= OvernightOpenEt || timeEt < PreMarketOpenEt;
	}

	private static readonly TimeSpan OvernightOpenEt = new(20, 0, 0);
	private static readonly TimeSpan PreMarketOpenEt = new(4, 0, 0);

	/// <summary>Chart-endpoint tickerId for a non-SPX-family <paramref name="ticker"/>, memoized in <paramref name="tickerIds"/>; null when unresolvable.
	/// Chart-namespace overrides come FIRST: the option-chain endpoint and the chart endpoint use different tickerId namespaces
	/// for cash indexes, and ResolveTickerIdsAsync returns chain-namespace IDs from KnownTickerIds, which produce nonsense data on
	/// the chart endpoint. Tradable securities (SPY, QQQ, etc.) share the same ID across both endpoints and fall through to the search resolver.</summary>
	private static async Task<long?> ResolveChartTickerIdAsync(string ticker, ConcurrentDictionary<string, long> tickerIds, CancellationToken cancellation)
	{
		if (tickerIds.TryGetValue(ticker, out var tickerId)) return tickerId;
		if (!WebullChartsClient.TryResolveKnownChartTickerId(ticker, out tickerId))
		{
			var resolved = await WebullOptionsClient.ResolveTickerIdsAsync(new[] { ticker }, cancellation);
			if (!resolved.TryGetValue(ticker, out tickerId)) return null;
		}
		tickerIds.TryAdd(ticker, tickerId);
		return tickerId;
	}

	/// <summary>Fetches SPX RTH bars and SPY extended-hours bars (plus SPY's overnight session when <paramref name="includeOvernight"/>)
	/// in parallel and splices them via <see cref="SpxFamilyTape.Merge"/> (SPX wins on overlap, SPY scaled into index units, volume 0).
	/// Falls back to SPX-only on SPY resolution failure or insufficient data to compute the ratio.</summary>
	private static async Task<IReadOnlyList<MinuteBar>> FetchSpxWithSpyExtendedAsync(
		ApiConfig apiConfig,
		string ticker,
		ConcurrentDictionary<string, long> tickerIds,
		BarInterval interval,
		bool includeOvernight,
		CancellationToken cancellation)
	{
		var spxTask = WebullChartsClient.FetchIntradayBarsAsync(apiConfig, ResolveRthChartTickerId(ticker), interval, SpxRthFetchCount, includeExtended: false, cancellation);

		if (await ResolveChartTickerIdAsync("SPY", tickerIds, cancellation) is not long spyId)
		{
			Console.WriteLine("Webull intraday: could not resolve SPY tickerId for pre-market proxy; using SPX RTH only.");
			return SpxFamilyTape.Merge(await spxTask, Array.Empty<MinuteBar>());
		}

		var spyTask = WebullChartsClient.FetchIntradayBarsAsync(apiConfig, spyId, interval, SpyExtFetchCount, includeExtended: true, cancellation, includeOvernight);

		var spxBars = await spxTask;
		var spyBars = await spyTask;

		// Ratio = SPX / SPY at an overlapping timestamp during today's RTH. Picking a common minute
		// is more reliable than yesterday's close (which would require Webull to return historical
		// bars going back across the overnight gap — often capped to the recent session only). The
		// SPX/SPY ratio drifts very little intraday; one overlap is sufficient for converting the
		// pre/post-market SPY bars into SPX scale.
		return SpxFamilyTape.Merge(spxBars, spyBars);
	}

	/// <summary>Range-based historical fetch that paginates Webull's <c>query-mini</c> from
	/// <paramref name="endNyDate"/> backward through <paramref name="startNyDate"/> rather than
	/// anchoring one call per day. Per-day anchoring silently truncates to 1 bar on ~34% of deep
	/// past dates; paginating from "now" backward — the way Webull's web app does it — sidesteps
	/// that. For SPX-family input we paginate SPX RTH and SPY ext-hours separately, then merge
	/// per NY date using the same SPX-wins/SPY-scaled logic the live capture uses. Returns one
	/// list of bars per NY date in the range that had at least one usable bar; days with neither
	/// SPX nor SPY coverage are absent from the dictionary.</summary>
	public static async Task<Dictionary<DateTime, List<MinuteBar>>> FetchHistoricalRangeAsync(
		ApiConfig apiConfig,
		string ticker,
		DateTime startNyDate,
		DateTime endNyDate,
		TimeSpan delayBetweenPages,
		Action<string>? log,
		CancellationToken cancellation)
	{
		// Cover full ext-hours envelope on both sides. SPY pre-market starts 04:00 ET; SPY post-market
		// runs to 20:00 ET. The pagination anchor is end-side; we walk backward to the start-side.
		var startEt = new DateTime(startNyDate.Year, startNyDate.Month, startNyDate.Day, 4, 0, 0, DateTimeKind.Unspecified);
		var endEt = new DateTime(endNyDate.Year, endNyDate.Month, endNyDate.Day, 20, 0, 0, DateTimeKind.Unspecified);
		var startUnix = MarketTime.EtToInstant(startEt).ToUnixTimeSeconds();
		var endUnix = MarketTime.EtToInstant(endEt).ToUnixTimeSeconds();

		IReadOnlyList<MinuteBar> primaryBars;
		IReadOnlyList<MinuteBar> spyBars = Array.Empty<MinuteBar>();

		var isSpxFamily = SpxFamilyTickers.Contains(ticker);
		if (isSpxFamily)
		{
			log?.Invoke($"paginating {ticker} RTH bars…");
			primaryBars = await WebullChartsClient.FetchPaginatedHistoricalMinuteBarsAsync(
				apiConfig, ResolveRthChartTickerId(ticker), startUnix, endUnix, includeExtended: false,
				countPerPage: 800, delayBetweenPages,
				onPageProgress: (page, oldestSec, totalBars) =>
					log?.Invoke($"  {ticker} page {page}: back to {DateTimeOffset.FromUnixTimeSeconds(oldestSec).UtcDateTime:yyyy-MM-dd HH:mm} UTC, {totalBars} unique bars so far"),
				cancellation);

			var resolved = await WebullOptionsClient.ResolveTickerIdsAsync(new[] { "SPY" }, cancellation);
			if (!resolved.TryGetValue("SPY", out var spyId))
			{
				log?.Invoke("SPY tickerId unresolved; using SPX RTH only (no pre/post-market in output)");
			}
			else
			{
				log?.Invoke("paginating SPY ext-hours bars…");
				spyBars = await WebullChartsClient.FetchPaginatedHistoricalMinuteBarsAsync(
					apiConfig, spyId, startUnix, endUnix, includeExtended: true,
					countPerPage: 800, delayBetweenPages,
					onPageProgress: (page, oldestSec, totalBars) =>
						log?.Invoke($"  SPY page {page}: back to {DateTimeOffset.FromUnixTimeSeconds(oldestSec).UtcDateTime:yyyy-MM-dd HH:mm} UTC, {totalBars} unique bars so far"),
					cancellation);
			}
		}
		else
		{
			if (!WebullChartsClient.TryResolveKnownChartTickerId(ticker, out var tickerId))
			{
				var resolved = await WebullOptionsClient.ResolveTickerIdsAsync(new[] { ticker }, cancellation);
				if (!resolved.TryGetValue(ticker, out tickerId))
				{
					log?.Invoke($"could not resolve tickerId for '{ticker}'");
					return new Dictionary<DateTime, List<MinuteBar>>();
				}
			}
			log?.Invoke($"paginating {ticker} bars (incl. ext-hours)…");
			primaryBars = await WebullChartsClient.FetchPaginatedHistoricalMinuteBarsAsync(
				apiConfig, tickerId, startUnix, endUnix, includeExtended: true,
				countPerPage: 800, delayBetweenPages,
				onPageProgress: (page, oldestSec, totalBars) =>
					log?.Invoke($"  {ticker} page {page}: back to {DateTimeOffset.FromUnixTimeSeconds(oldestSec).UtcDateTime:yyyy-MM-dd HH:mm} UTC, {totalBars} unique bars so far"),
				cancellation);
		}

		// Group both series by NY date, then merge per date.
		var primaryByDate = GroupTapeBarsByNyDate(primaryBars);
		var spyByDate = GroupTapeBarsByNyDate(spyBars);
		var result = new Dictionary<DateTime, List<MinuteBar>>();
		var allDates = new SortedSet<DateTime>(primaryByDate.Keys);
		foreach (var d in spyByDate.Keys) allDates.Add(d);
		foreach (var d in allDates)
		{
			primaryByDate.TryGetValue(d, out var primary);
			spyByDate.TryGetValue(d, out var spy);
			// Non-SPX tickers have no SPY splice: primary already carries their own ext-hours bars and real volume.
			var merged = isSpxFamily ? SpxFamilyTape.Merge(primary ?? new List<MinuteBar>(), spy ?? new List<MinuteBar>()) : primary ?? new List<MinuteBar>();
			if (merged.Count > 0) result[d] = merged;
		}
		return result;
	}

	/// <summary>Groups tape bars by ET date, dropping overnight-session bars (<see cref="IsOvernightSession"/>): the stored intraday tape is the
	/// 04:00–20:00 ET pre/regular/post-market day. Webull's query-mini always serves the overnight session, and from the 23/5 launch the SIP (massive)
	/// does too; an overnight bar stamped 20:00–23:59 belongs to the NEXT trade date, so filing it by calendar date would put it in the wrong day.</summary>
	internal static Dictionary<DateTime, List<MinuteBar>> GroupTapeBarsByNyDate(IReadOnlyList<MinuteBar> bars)
	{
		var byDate = new Dictionary<DateTime, List<MinuteBar>>();
		foreach (var b in bars)
		{
			if (IsOvernightSession(b.Timestamp)) continue;
			var d = MarketTime.ToEt(b.Timestamp).Date;
			if (!byDate.TryGetValue(d, out var list)) byDate[d] = list = new List<MinuteBar>();
			list.Add(b);
		}
		foreach (var list in byDate.Values) list.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
		return byDate;
	}
}
