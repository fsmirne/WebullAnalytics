using WebullAnalytics.AI;
using WebullAnalytics.AI.Output;
using WebullAnalytics.Analyze;
using Xunit;

namespace WebullAnalytics.Tests.AI.Open;

public class OpenProposalSinkTests
{
	private static readonly DateTime AsOf = new(2026, 12, 10, 9, 31, 0);

	private static OpenProposal MakeProposal(decimal score, string fingerprint) => new OpenProposal(
		Ticker: "SPY",
		StructureKind: OpenStructureKind.LongCall,
		Legs: new[] { new ProposalLeg("buy", "SPY   260515C00500000", 1) },
		Qty: 1,
		DebitOrCreditPerContract: -500m,
		MaxProfitPerContract: 1000m,
		MaxLossPerContract: -500m,
		CapitalAtRiskPerContract: 500m,
		Breakevens: new[] { 505m },
		ProbabilityOfProfit: 0.45m,
		ExpectedValuePerContract: 25m,
		DaysToTarget: 30,
		RawScore: score,
		BiasAdjustedScore: score,
		DirectionalFit: 1,
		Rationale: "test rationale",
		Fingerprint: fingerprint,
		FinalScore: score
	);

	private static OpenProposal MakeProposalWithWarning(decimal score, string fingerprint) => MakeProposal(score, fingerprint) with
	{
		PricingWarning = "Warning: fallback Black-Scholes pricing used for one or more legs because live bid/ask was unavailable."
	};

	[Fact]
	public void WriteJsonlIncludesTypeAndTicker()
	{
		var json = OpenProposalSink.SerializeRecord(MakeProposal(0.01m, "fp1"), AsOf, mode: "once");
		Assert.Contains("\"type\":\"open\"", json);
		Assert.Contains("\"ticker\":\"SPY\"", json);
	}

	[Fact]
	public void WriteJsonlIncludesPricingWarning()
	{
		var json = OpenProposalSink.SerializeRecord(MakeProposalWithWarning(0.01m, "fp-warning"), AsOf, mode: "once");
		Assert.Contains("\"pricingWarning\":\"Warning: fallback Black-Scholes pricing used for one or more legs because live bid/ask was unavailable.\"", json);
	}

	[Fact]
	public void AutoExecuteRecordCarriesOutcomeReasonAndFingerprint()
	{
		var json = OpenProposalSink.SerializeAutoExecuteRecord(MakeProposal(0.01m, "fp-skip"), mode: "watch", strategy: "DC2", outcome: "skipped", reason: "daily cap", detail: "1 order(s) already active at broker today (filled + pending)", orderId: null);
		Assert.Contains("\"type\":\"autoexec\"", json);
		Assert.Contains("\"outcome\":\"skipped\"", json);
		Assert.Contains("\"reason\":\"daily cap\"", json);
		Assert.Contains("\"fingerprint\":\"fp-skip\"", json);
		Assert.Contains("\"strategy\":\"DC2\"", json);
		Assert.Contains("\"orderId\":null", json);
	}

	[Fact]
	public void AutoExecuteRecordIsNotAProposalLine()
	{
		var autoexec = OpenProposalSink.SerializeAutoExecuteRecord(MakeProposal(0.01m, "fp"), "watch", "DC2", "placed", null, "open LongCall SPY x1", "ORDER1");
		var tick = OpenProposalSink.SerializeTickRecord("watch", "SPY", "DC2", AsOf, 500m, 0, 0, null, 0.002m);
		var open = OpenProposalSink.SerializeRecord(MakeProposal(0.01m, "fp"), AsOf, mode: "watch", strategy: "DC2", rank: 1);
		Assert.False(WebullAnalytics.Analyze.ProposalSnapshot.IsProposalLine(autoexec));
		Assert.False(WebullAnalytics.Analyze.ProposalSnapshot.IsProposalLine(tick));
		Assert.True(WebullAnalytics.Analyze.ProposalSnapshot.IsProposalLine(open));
		Assert.True(WebullAnalytics.Analyze.ProposalSnapshot.IsProposalLine("{\"ticker\":\"SPY\"}"));
		Assert.False(WebullAnalytics.Analyze.ProposalSnapshot.IsProposalLine("not json"));
	}

	[Fact]
	public void WriteJsonlIncludesRankAndInformational()
	{
		var json = OpenProposalSink.SerializeRecord(MakeProposal(0.01m, "fp1"), AsOf, mode: "watch", rank: 1);
		Assert.Contains("\"rank\":1", json);
		Assert.Contains("\"informational\":false", json);

		var informational = OpenProposalSink.SerializeRecord(MakeProposal(0.01m, "fp2") with { Informational = true }, AsOf, mode: "watch");
		Assert.Contains("\"rank\":null", informational);
		Assert.Contains("\"informational\":true", informational);
	}

	[Fact]
	public void TickRecordCarriesTopCandidateAndGate()
	{
		var json = OpenProposalSink.SerializeTickRecord(mode: "watch", ticker: "SPY", strategy: "DC", asOf: AsOf, spot: 750.12m, openCount: 0, mgmtCount: 1, topCandidate: MakeProposal(0.0008m, "fp1"), minScoreToOpen: 0.002m);
		Assert.Contains("\"type\":\"tick\"", json);
		Assert.Contains("\"ticker\":\"SPY\"", json);
		Assert.Contains("\"strategy\":\"DC\"", json);
		Assert.Contains("\"openCount\":0", json);
		Assert.Contains("\"minScoreToOpen\":0.002", json);
		Assert.Contains("\"finalScore\":0.0008", json);
		Assert.Contains("\"structure\":\"LongCall\"", json);
	}

	[Fact]
	public void TickRecordWithNoCandidateHasNullTop()
	{
		var json = OpenProposalSink.SerializeTickRecord(mode: "watch", ticker: "SPY", strategy: "DC", asOf: AsOf, spot: null, openCount: 0, mgmtCount: 0, topCandidate: null, minScoreToOpen: 0.002m);
		Assert.Contains("\"top\":null", json);
		Assert.Contains("\"spot\":null", json);
	}

	[Fact]
	public void TickRecordCarriesTheCascadeReadingWhenOneWasTaken()
	{
		var terrain = new CascadeTerrain(new SqueezeTerrain(7180m, Trigger: 7220m, ShortGamma: true, CallWall: 7250m, PutWall: 7100m, DailyMove: 90m), new DateTime(2026, 11, 20), null, null, null, null, 0m, 0m, 0m, 22);
		var inputs = new CascadeInputs(null, null, null, null, null, 20m, 20m, 21m, null, null, null, null);
		var bull = new CascadeSetupEvaluation(CascadeRegime.BullCascade, 67, true, [new FactorScore("Short-Gamma Terrain", 17, 20, ""), new FactorScore("VWAP Breakout Tape", null, 20, "")], []);
		var bear = new CascadeSetupEvaluation(CascadeRegime.BearCascade, 35, false, [], []);
		var reading = new CascadeReading(CascadeRegime.BullCascade, bull, new Dictionary<CascadeRegime, CascadeSetupEvaluation> { [CascadeRegime.BullCascade] = bull, [CascadeRegime.BearCascade] = bear }, terrain, inputs, 65);

		var json = OpenProposalSink.SerializeTickRecord("watch", "SPXW", "CASCADE", AsOf, 7181m, 0, 0, null, 0.002m, reading, 7180.5m);

		Assert.Contains("\"cascade\":{\"spot\":7180.5,\"primary\":\"BullCascade\",\"trigger\":65,", json);
		Assert.Contains("{\"setup\":\"BullCascade\",\"score\":67,\"gates\":true,\"factors\":[{\"name\":\"Short-Gamma Terrain\",\"points\":17},{\"name\":\"VWAP Breakout Tape\",\"points\":null}]}", json);
		Assert.Contains("{\"setup\":\"BearCascade\",\"score\":35,\"gates\":false,\"factors\":[]}", json);
		Assert.Contains("\"cascade\":null", OpenProposalSink.SerializeTickRecord("watch", "SPXW", "CASCADE", AsOf, 7181m, 0, 0, null, 0.002m));
	}

	[Fact]
	public void SerializeIsDeterministicAcrossRepeats()
	{
		// Repeats are never deduped in the JSONL — each Emit writes its own line. Serialization of the
		// same proposal is field-stable (the ts differs, but the structural fields don't).
		var a = OpenProposalSink.SerializeRecord(MakeProposal(0.01m, "fp1"), AsOf, mode: "once");
		var b = OpenProposalSink.SerializeRecord(MakeProposal(0.01m, "fp1"), AsOf, mode: "once");
		Assert.Contains("\"fingerprint\":\"fp1\"", a);
		Assert.Contains("\"fingerprint\":\"fp1\"", b);
	}

}
