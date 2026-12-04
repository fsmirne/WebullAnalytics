using WebullAnalytics.AI.Output;
using WebullAnalytics.AI.Replay;
using WebullAnalytics.Utils;

namespace WebullAnalytics.AI.Backtest;

/// <summary>The offline market a backtest runs against: daily bars and closes, dividend schedules, risk-free rates, the minute-NBBO quote
/// store and the quote source built on them. Loaded once per command and shared by every <see cref="BacktestRunner"/> it starts, so two runs
/// over the same window (e.g. <c>wa ai performance</c>'s live and backtest paths) read the same quotes.</summary>
internal sealed record BacktestEnvironment(
	HistoricalBarCache Bars,
	HistoricalPriceCache Closes,
	IReadOnlyDictionary<string, IReadOnlyList<DividendEvent>> DividendsByRoot,
	IReadOnlyList<(DateTime Date, double Rate)> RateHistory,
	QuoteStoreCache QuoteStore,
	IntradayBarCache IntradayBars,
	IBacktestQuoteSource Quotes)
{
	/// <summary>Default IV/HV multiplier for non-SPY tickers (SPY uses real VIX).</summary>
	public const decimal DefaultIvHvPremium = 1.15m;

	/// <summary>Loads the environment for [<paramref name="since"/>, <paramref name="until"/>], or null after printing why it cannot run (missing
	/// bar, VIX or SMILE history, or no quote store). The caches MUST already cover the window: a backtest is offline.</summary>
	public static async Task<BacktestEnvironment?> LoadAsync(AIConfig config, DateTime since, DateTime until, string? quoteDbOverride, decimal ivHvPremium, bool smileEnabled, bool sameDayExpiryOnly, CancellationToken cancellation)
	{
		var ticker = config.Ticker;
		var bars = new HistoricalBarCache(offline: true);
		if (!await bars.HasCoverageAsync(ticker, since, until, cancellation))
		{
			Console.Error.WriteLine($"Error: missing bar history for {ticker} in [{since:yyyy-MM-dd} → {until:yyyy-MM-dd}]. Run: wa ai history {ticker}");
			return null;
		}
		// VIX-driven tickers (SPX family) need a VIX bar history for ATM IV and a CBOE SMILE history
		// for per-day smile scaling. VIX1D (=1 DTE) and VIX9D (=9 DTE) anchor short-dated ATM IV at
		// the appropriate term. All ride along with the strategy ticker's history command
		// (wa ai history SPXW/SPX/XSP/SPY pulls VIX, VIX1D, VIX9D, and SMILE).
		var smile = new SmileIndexCache(offline: true);
		if (VixDriven.Contains(ticker, StringComparer.OrdinalIgnoreCase))
		{
			if (!await bars.HasCoverageAsync("VIX", since, until, cancellation))
			{
				Console.Error.WriteLine($"Error: missing VIX history in [{since:yyyy-MM-dd} → {until:yyyy-MM-dd}]. Run: wa ai history {ticker}");
				return null;
			}
			if (!await bars.HasCoverageAsync("VIX9D", since, until, cancellation))
			{
				Console.Error.WriteLine($"Error: missing VIX9D history in [{since:yyyy-MM-dd} → {until:yyyy-MM-dd}]. Run: wa ai history {ticker}");
				return null;
			}
			// VIX1D launched 2023-04-24. For windows that start before that date, partial coverage is
			// expected — the IV provider falls back to VIX9D / VIX for missing dates. Warn loudly so
			// the user knows their pre-launch backtest is using a longer-term anchor than ideal, but
			// don't fail the run. Inside the launch window, treat missing data as a cache problem.
			var vix1DWindowStart = since < Vix1DLaunch ? Vix1DLaunch : since;
			if (vix1DWindowStart <= until && !await bars.HasCoverageAsync("VIX1D", vix1DWindowStart, until, cancellation))
				Console.Error.WriteLine($"Warning: missing VIX1D history in [{vix1DWindowStart:yyyy-MM-dd} → {until:yyyy-MM-dd}]. 0DTE pricing will fall back to VIX9D. Run: wa ai history {ticker}");
			if (!await smile.HasCoverageAsync(since, until, cancellation))
			{
				Console.Error.WriteLine($"Error: missing CBOE SMILE history in [{since:yyyy-MM-dd} → {until:yyyy-MM-dd}]. Run: wa ai history {ticker}");
				return null;
			}
		}

		// SQLite is the only quote store. --quote-db overrides the path; otherwise the canonical data/quotes.db.
		var quoteDbPath = quoteDbOverride ?? Program.ResolvePath("data/quotes.db");
		if (!File.Exists(quoteDbPath))
		{
			Console.Error.WriteLine($"Error: SQLite quote store not found at '{quoteDbPath}'. Build it with scripts/import_quotes_sqlite.py; the daily backfill (scripts/daily_backfill.sh) keeps it current.");
			return null;
		}

		var closes = new HistoricalPriceCache(bars);
		var ivProvider = new BacktestIVProvider(bars, ivHvPremium: ivHvPremium, smileEnabled: smileEnabled, smile: smile);
		// Historical dividend schedules (data/dividends/<TICKER>.csv, populated by `wa ai history`) make the
		// parametric reprice dividend-aware, matching the live feed. Offline read; absent files
		// (non-payers, index roots) leave that root unadjusted. Built over the full ticker set so any
		// hypothetical/secondary root the opener touches is covered.
		var dividendsByRoot = await new HistoricalDividendCache(offline: true).BuildScheduleMapAsync(config.TickerSet(), cancellation);
		// Historical ^IRX closes (data/rates/IRX.csv, populated by `wa ai history`) — the runner pins
		// OptionMath.RiskFreeRate to the prior close per trading day, so IV back-solves and scorer BS
		// price at the rate that actually prevailed instead of a hardcoded constant.
		var rateHistory = await new HistoricalRateCache(offline: true).GetAsync(cancellation);
		if (rateHistory.Count == 0)
			Console.Error.WriteLine("Warning: no historical risk-free rates at data/rates/IRX.csv (run `wa ai history` to populate) — the whole window prices at the compile-time default rate.");
		// Per-day full-chain OI (data/oi) — makes the GEX / max-pain factors computable in the backtest.
		var oiCache = new ChainSnapshotOiCache();
		// Price foundation = real minute NBBO (data/quotes). The parametric source (BS + IV + smile, NO
		// captured-bar overlay) answers ONLY the counterfactual reprices real NBBO can't — intraday SL/TP
		// brackets and the profit projector price legs at a hypothetical spot. It is never a price foundation.
		var parametric = new BacktestQuoteSource(bars, ivProvider, dividendsByRoot: dividendsByRoot, oiCache: oiCache);
		var quoteStore = new QuoteStoreCache(quoteDbPath, since: since, until: until, sameDayExpiryOnly: sameDayExpiryOnly);
		// Real minute NBBO is the only fill foundation (parametric covers counterfactuals only), so an empty
		// window prices nothing and silently reports no fills — indistinguishable from "the strategy declined
		// to trade". Warn explicitly: the usual cause is running --since <today> before the evening backfill
		// (scripts/daily_backfill.sh, ~19:00 ET) has landed the day's quotes.
		if (!quoteStore.HasAnyQuoteInWindow(ticker, since, until))
			Console.Error.WriteLine($"Warning: no real NBBO quotes for {ticker} in [{since:yyyy-MM-dd} → {until:yyyy-MM-dd}] (data/quotes) — the backtest will price nothing and report no fills. The evening backfill (scripts/daily_backfill.sh) lands the current day's quotes after ~19:00 ET; re-run once it has completed.");
		// One disk-only minute-bar cache shared by the runner (tape, minute walks) and the quote source (its default
		// spot at the book instant), so both read the same bars.
		var intradayBars = new IntradayBarCache(BacktestRunner.NoopIntradayFetcher);
		var quotes = new QuotesQuoteSource(
			bars, quoteStore, parametric, dividendsByRoot: dividendsByRoot, oiCache: oiCache,
			openerConfig: config.Opener, defaultIv: config.Indicators.IvDefaultPct, strikeStep: config.Indicators.StrikeStep, intradayBars: intradayBars);
		return new BacktestEnvironment(bars, closes, dividendsByRoot, rateHistory, quoteStore, intradayBars, quotes);
	}

	/// <summary>A strictly-0DTE strategy only ever queries same-day-expiry quotes, so the store can skip parsing the 45DTE→1DTE tail that
	/// shares each expiry file (a big cold-load win for SPY, whose files carry the QuickDC/DC chain). Safe only when every enabled structure is
	/// 0DTE AND no roll-to-future rule is active (a roll could otherwise query a later expiry the filter would have dropped), and — since
	/// replayed legs come from a log, not the enabled-structure config — every replayed leg expires on its own open date.</summary>
	public static bool SameDayExpiryOnly(AIConfig config, IReadOnlyList<ProposalReplayOpen>? replayOpens) =>
		config.Opener.Structures.MaxDteAcrossEnabled() == 0
		&& !config.Rules.DefensiveRoll.Enabled
		&& !config.Rules.RollShortOnExpiry.Enabled
		&& !(config.Rules.CloseBeforeShortExpiry.Enabled && config.Rules.CloseBeforeShortExpiry.RollPastBreakEven)
		&& (replayOpens == null || replayOpens.All(o => o.Legs.All(l => ParsingHelpers.ParseOptionSymbol(l.Symbol)?.ExpiryDate.Date == o.OpenEt.Date)));

	/// <summary>A runner on a fresh book over this environment. Every caller passes the run-shaping knobs it has; the rest keep the runner's defaults.</summary>
	public BacktestRunner NewRunner(AIConfig config, decimal startingCash, decimal feePerContract, int topNPerStep, int? fixedContracts, string pricingMode = SuggestionPricing.Mid, decimal? cross = null, int scanStride = 1, int cascadeCadenceMinutes = 1, bool cascadeRecache = false, bool splitStructures = false, IReadOnlyList<ProposalReplayOpen>? replayOpens = null, bool oracle = false, bool profile = false)
	{
		var book = new SimulatedBook(startingCash, feePerContract, config.Opener.RealizedExpectancy);
		var positions = new BacktestPositionSource(book, Quotes);
		return new BacktestRunner(config, book, positions, Quotes, Bars, Closes, topNPerStep, oracle: oracle, profile: profile, fixedContracts: fixedContracts, pricingMode: pricingMode, cross: cross, scanStride: scanStride, cascadeCadenceMinutes: cascadeCadenceMinutes, cascadeRecache: cascadeRecache, dividendsByRoot: DividendsByRoot, splitStructures: splitStructures, replayOpens: replayOpens, rateHistory: RateHistory, intradayBars: IntradayBars);
	}

	/// <summary>The most recent completed trading session whose quotes the store should hold: today from 19:00 ET (after the evening backfill),
	/// else the previous session.</summary>
	public static DateTime LastBackfilledSession()
	{
		var nowEt = MarketTime.NowEt();
		return nowEt.TimeOfDay >= new TimeSpan(19, 0, 0) && MarketCalendar.IsOpen(nowEt.Date)
			? nowEt.Date
			: MarketCalendar.PreviousOpenOnOrBefore(nowEt.Date.AddDays(-1));
	}

	private static readonly string[] VixDriven = ["SPY", "SPX", "SPXW", "XSP"];
	private static readonly DateTime Vix1DLaunch = new(2023, 4, 24);
}
