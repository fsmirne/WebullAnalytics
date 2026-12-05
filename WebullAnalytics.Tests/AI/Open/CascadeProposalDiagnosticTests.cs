using WebullAnalytics.AI;
using WebullAnalytics.AI.Backtest;
using WebullAnalytics.AI.Replay;
using WebullAnalytics.AI.Sources;
using WebullAnalytics.Api;
using Xunit;

namespace WebullAnalytics.Tests.AI.Open;

// A cascade proposal is priced outside candidate enumeration, so it reaches the proposal log only with the diagnostic the evaluator attaches to it.
// Without that diagnostic, `wa ai backtest --replay` had no leg quotes to price the recorded pick from and replayed no pick that day (SPXW 2026-12-04).
public class CascadeProposalDiagnosticTests : IDisposable
{
	private const string Short = "SPXW261204P07295000";
	private const string Long = "SPXW261204P07275000";
	private readonly string _dir = Path.Combine(Path.GetTempPath(), $"cascade-diag-{Guid.NewGuid():N}");

	public void Dispose()
	{
		if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
	}

	private sealed class NoQuotes : IQuoteSource
	{
		public Task<QuoteSnapshot> GetQuotesAsync(DateTime asOf, IReadOnlySet<string> optionSymbols, IReadOnlySet<string> tickers, CancellationToken cancellation, QuoteOverrides overrides = default) =>
			throw new InvalidOperationException("annotating a cascade proposal must not fetch quotes: it is priced from the reading's chain");
	}

	private static OptionContractQuote Quote(string symbol, decimal bid, decimal ask) => new(symbol, null, bid, ask, null, null, 100, 1000, 0.20m);

	private static OpenProposal ShortPutVertical() => new(
		Ticker: "SPXW", StructureKind: OpenStructureKind.ShortPutVertical,
		Legs: new[] { new ProposalLeg("sell", Short, 1), new ProposalLeg("buy", Long, 1) },
		Qty: 0, DebitOrCreditPerContract: 180m, MaxProfitPerContract: 180m, MaxLossPerContract: -1820m, CapitalAtRiskPerContract: 1820m,
		Breakevens: new[] { 7293.2m }, ProbabilityOfProfit: 0.85m, ExpectedValuePerContract: -55m, DaysToTarget: 1,
		RawScore: -0.03m, BiasAdjustedScore: -0.03m, DirectionalFit: 1, Rationale: "cascade BEAR TRAP 70/100", Fingerprint: "fp");

	[Fact]
	public async Task AnnotatedCascadeProposal_ReplaysAtItsLegQuoteMids()
	{
		var config = new AIConfig { Ticker = "SPXW", Indicators = new IndicatorsConfig { IvDefaultPct = 0.18m, StrikeStep = 5m }, Opener = new OpenerConfig() };
		config.Opener.Indicators = config.Indicators;
		var priceCache = new HistoricalPriceCache(_dir, (_, _, _, _) => Task.FromResult(new Dictionary<DateTime, YahooOptionsClient.HistoricalBar>()));
		var evaluator = new OpenCandidateEvaluator(config, new NoQuotes(), priceCache: priceCache, backtestMode: true);
		var now = new DateTime(2026, 12, 4, 9, 42, 37);
		var ctx = new EvaluationContext(now, new Dictionary<string, OpenPosition>(), new Dictionary<string, decimal>(), new Dictionary<string, OptionContractQuote>(), 100_000m, 100_000m, new Dictionary<string, TechnicalBias>(),
			HistoricalVolByTicker: new Dictionary<string, decimal> { ["SPXW"] = 0.316m });
		var chain = new Dictionary<string, OptionContractQuote>(StringComparer.OrdinalIgnoreCase) { [Short] = Quote(Short, 5.10m, 5.30m), [Long] = Quote(Long, 3.30m, 3.50m) };

		var annotated = Assert.Single(await evaluator.AnnotateAsync(new[] { ShortPutVertical() }, ctx, chain, 7359.98m, TestContext.Current.CancellationToken));

		Assert.Equal(7359.98m, annotated.Diagnostic!.SpotAtEvaluation);
		Assert.Equal(new[] { (Short, 5.10m, 5.30m), (Long, 3.30m, 3.50m) }, annotated.Diagnostic.Probe!.LegQuotes.Select(q => (q.Symbol, q.Bid!.Value, q.Ask!.Value)));

		Directory.CreateDirectory(_dir);
		var log = Path.Combine(_dir, "ai-proposals.SPXW.CASCADE.jsonl");
		// The sink stamps the wall clock; restamp it at the pick's ET instant.
		var record = System.Text.RegularExpressions.Regex.Replace(WebullAnalytics.AI.Output.OpenProposalSink.SerializeRecord(annotated, "watch", "CASCADE", rank: 1), "\"ts\":\"[^\"]*\"", "\"ts\":\"2026-12-04T09:42:37.0000000-05:00\"");
		File.WriteAllText(log, record + Environment.NewLine);
		var (opens, warnings) = ProposalReplayLoader.Load(log, now.Date, now.Date, config.Opener);
		Assert.Empty(warnings);
		Assert.Equal(new[] { ("sell", 5.20m), ("buy", 3.40m) }, Assert.Single(opens).Legs.Select(l => (l.Action, l.PricePerShare!.Value)));
	}
}
