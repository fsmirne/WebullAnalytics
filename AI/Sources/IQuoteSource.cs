using WebullAnalytics.Pricing;
namespace WebullAnalytics.AI.Sources;

/// <summary>
/// Provides option quotes and underlying spot prices.
/// Implementations: LiveQuoteSource (Webull) and ReplayQuoteSource (Black-Scholes + IV back-solve).
/// </summary>
internal interface IQuoteSource
{
	/// <summary>Fetches quotes for all OCC option symbols in the set, plus the spot price for each unique ticker root.</summary>
	/// <param name="asOf">The decision instant (ET) the books are struck at. Live implementations ignore it (their books are struck when fetched); stored sources read the books struck at it.</param>
	/// <param name="optionSymbols">OCC option symbols.</param>
	/// <param name="tickers">Underlying tickers for spot-price lookup.</param>
	/// <param name="overrides">Per-call overrides for spot prices and 0DTE TTE. Default is empty
	/// (use the implementation's natural values). Backtest's intraday minute loop populates these
	/// per minute so the same BacktestQuoteSource instance can be queried concurrently without
	/// shared mutable state. Live/replay impls accept and ignore.</param>
	Task<QuoteSnapshot> GetQuotesAsync(DateTime asOf, IReadOnlySet<string> optionSymbols, IReadOnlySet<string> tickers, CancellationToken cancellation, QuoteOverrides overrides = default);
}

/// <summary>Bundle of per-leg quotes and per-ticker spots returned by IQuoteSource. <c>ReportedUnderlyings</c> holds the
/// vendor-reported spots when <see cref="ParitySpotGuard"/> replaced any of them with the book's parity spot (null = the
/// Underlyings are as reported) — the frozen-book quote guard must check the book against the vendor's spot, not against
/// a spot derived from that same book.</summary>
internal sealed record QuoteSnapshot(
	IReadOnlyDictionary<string, OptionContractQuote> Options,
	IReadOnlyDictionary<string, decimal> Underlyings,
	IReadOnlyDictionary<string, decimal>? ReportedUnderlyings = null
);

/// <summary>Per-call quote-source overrides. <c>Spots</c> replaces the implementation's natural
/// spot lookup per ticker; <c>ZeroDteWindow</c> (ET book instant → session close) replaces the 0DTE time-to-expiry
/// assumption — an interval, not a duration, so each root's time is measured on its own clock.
/// Defaults to all-null (use natural values) so callers that don't need overrides can pass
/// <c>default</c>. Used by BacktestRunner's per-minute opener scan to inject the minute's spot +
/// remaining-session TTE without mutating BacktestQuoteSource shared state.</summary>
internal readonly record struct QuoteOverrides(
	IReadOnlyDictionary<string, decimal>? Spots = null,
	(DateTime From, DateTime To)? ZeroDteWindow = null
);
