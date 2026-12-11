using WebullAnalytics.AI;
using WebullAnalytics.AI.Backtest;
using Xunit;

namespace WebullAnalytics.Tests.AI.Backtest;

public class ProposalReplayLoaderTests : IDisposable
{
	private readonly string _path = Path.Combine(Path.GetTempPath(), $"ai-proposals.SPY.TEST.{Guid.NewGuid():N}.jsonl");

	public void Dispose()
	{
		if (File.Exists(_path)) File.Delete(_path);
	}

	private static readonly DateTime Since = new(2026, 7, 13);
	private static readonly DateTime Until = new(2026, 7, 17);

	/// <summary>An open record shaped like OpenProposalSink.SerializeRecord output. <paramref name="ts"/> carries an
	/// explicit ET offset (-04:00) so the loader's ET conversion is machine-timezone-independent in tests.</summary>
	/// <summary>The decision instant a watch writing at <paramref name="ts"/> records: the minute boundary it decided at.</summary>
	private static string DecidedAt(string ts) => ts[..16] + ":00.0000000" + ts[27..];

	private static string OpenRecord(string ts, string structure = "LongCalendar", int qty = 2, decimal finalScore = 0.5m, string? informational = null, bool blocked = false, string mode = "watch", decimal? capitalAtRisk = 143m, int rank = 1,
		string legsJson = "[{\"action\":\"sell\",\"symbol\":\"SPY   260715C00620000\",\"qty\":2},{\"action\":\"buy\",\"symbol\":\"SPY   260814C00620000\",\"qty\":2}]",
		string quotesJson = "[{\"symbol\":\"SPY   260715C00620000\",\"bid\":0.90,\"ask\":0.92},{\"symbol\":\"SPY   260814C00620000\",\"bid\":2.33,\"ask\":2.34}]", string? rationale = null, bool legacy = false)
		=> $"{{\"type\":\"open\",\"ts\":\"{ts}\",{(legacy ? "" : $"\"asOf\":\"{DecidedAt(ts)}\",")}\"mode\":\"{mode}\",\"rank\":{rank},{(rationale != null ? $"\"rationale\":\"{rationale}\"," : "")}{(informational != null ? $"\"informational\":{informational}," : "")}\"ticker\":\"SPY\",\"strategy\":\"TEST\",\"structure\":\"{structure}\",\"legs\":{legsJson},\"qty\":{qty},{(capitalAtRisk.HasValue ? $"\"capitalAtRisk\":{capitalAtRisk.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}," : "")}\"finalScore\":{finalScore},\"cashReserveBlocked\":{(blocked ? "true" : "false")},\"diagnostic\":{{\"spotAtEvaluation\":620.5,\"probe\":{{\"legQuotes\":{quotesJson}}}}}}}";

	[Fact]
	public void ReturnsEachTicksTopPickAtOrAfter0930InTimeOrder()
	{
		File.WriteAllLines(_path, new[]
		{
			OpenRecord("2026-07-15T09:15:00.0000000-04:00", finalScore: 0.9m),            // pre-market — never placed
			OpenRecord("2026-07-15T09:31:02.0000000-04:00", capitalAtRisk: 150m),          // first RTH tick's top pick
			OpenRecord("2026-07-15T09:31:02.1000000-04:00", capitalAtRisk: 90m, rank: 2),  // the tick's runner-up — never placed
			OpenRecord("2026-07-15T09:32:02.0000000-04:00", capitalAtRisk: 170m),          // next tick: the fallback when the first cannot be sized
			OpenRecord("2026-07-16T10:05:00.0000000-04:00"),                               // next day — its own picks
		});
		var (opens, warnings) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m });
		Assert.Empty(warnings);
		Assert.Equal(new[] { (new DateTime(2026, 7, 15, 9, 31, 0), 150m), (new DateTime(2026, 7, 15, 9, 32, 0), 170m), (new DateTime(2026, 7, 16, 10, 5, 0), 143m) },
			opens.Select(o => (o.OpenEt, o.CapitalAtRiskPerContract!.Value)));
		Assert.Null(opens[0].Qty);   // sized from the replaying book, never at the real account's recorded qty
		Assert.All(opens[0].Legs, l => Assert.Equal(1, l.Qty));
	}

	[Fact]
	public void SkipsScanRecordsAndRecordsOutsideTheEntryWindow()
	{
		// 2026-10-08's shape: DC2 (latestEntryTimeEt 11:00) logged qualifying proposals at 13:04 that watch never submitted.
		File.WriteAllLines(_path, new[]
		{
			OpenRecord("2026-07-15T09:31:00.0000000-04:00", mode: "scan"),   // a manual `wa ai scan` look — never auto-placed
			OpenRecord("2026-07-15T13:04:52.0000000-04:00"),                 // past the 11:00 cutoff — display-only live
			OpenRecord("2026-07-16T10:59:00.0000000-04:00"),                 // inside the window — the day's pick
		});
		var (opens, _) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m, LatestEntryTimeEt = "11:00" });
		Assert.Equal(new DateTime(2026, 7, 16, 10, 59, 0), Assert.Single(opens).OpenEt);
	}

	[Fact]
	public void SkipsRecordsBeforeTheEarliestEntryTime()
	{
		File.WriteAllLines(_path, new[]
		{
			OpenRecord("2026-07-15T10:14:00.0000000-04:00"),
			OpenRecord("2026-07-15T10:15:00.0000000-04:00"),   // the window is inclusive at both ends
		});
		var (opens, _) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m, EarliestEntryTimeEt = "10:15" });
		Assert.Equal(new DateTime(2026, 7, 15, 10, 15, 0), Assert.Single(opens).OpenEt);
	}

	[Fact]
	public void SkipsInformationalAndBelowGateRecordsButNotOnesTheAccountCouldNotSize()
	{
		File.WriteAllLines(_path, new[]
		{
			OpenRecord("2026-07-15T09:31:00.0000000-04:00", informational: "true", finalScore: 0.9m),  // flagged informational
			OpenRecord("2026-07-15T09:31:01.0000000-04:00", finalScore: 0.05m),                        // legacy record (no flag) below gate
			OpenRecord("2026-07-15T09:31:02.0000000-04:00", blocked: true, qty: 0),                    // the real account could not size it: still a pick
			OpenRecord("2026-07-16T09:31:00.0000000-04:00", qty: 0),                                   // sized to 0 contracts: still a pick
		});
		var (opens, _) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m });
		Assert.Equal(new[] { new DateTime(2026, 7, 15, 9, 31, 0), new DateTime(2026, 7, 16, 9, 31, 0) }, opens.Select(o => o.OpenEt));
	}

	[Fact]
	public void APickWithNoCapitalAtRiskWarnsAndReplaysNothingThatDay()
	{
		File.WriteAllLines(_path, new[]
		{
			OpenRecord("2026-07-15T09:31:00.0000000-04:00", capitalAtRisk: null),
			OpenRecord("2026-07-15T09:32:00.0000000-04:00"),   // live would not have reached it: the day replays nothing after the bad pick
		});
		var (opens, warnings) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m });
		Assert.Empty(opens);
		Assert.Contains("capitalAtRisk", Assert.Single(warnings));
	}

	[Fact]
	public void PricesLegsAtStoredMidsWithComboTickRounding()
	{
		// Mids: buy 2.335, sell 0.91 → signed net -1.425; SPY 2-leg combo tick is $0.01 → limit 1.43
		// (away-from-zero). The half-cent delta lands on the highest-priced leg (the 2.335 buy → 2.34).
		File.WriteAllLines(_path, new[]
		{
			OpenRecord("2026-07-15T09:31:00.0000000-04:00",
				quotesJson: "[{\"symbol\":\"SPY   260715C00620000\",\"bid\":0.90,\"ask\":0.92},{\"symbol\":\"SPY   260814C00620000\",\"bid\":2.33,\"ask\":2.34}]"),
		});
		var (opens, _) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m });
		var open = Assert.Single(opens);
		var sell = open.Legs.Single(l => l.Action == "sell");
		var buy = open.Legs.Single(l => l.Action == "buy");
		Assert.Equal(0.91m, sell.PricePerShare);
		Assert.Equal(2.34m, buy.PricePerShare);
		Assert.Equal(sell.PricePerShare, sell.ExecutionPricePerShare);
		Assert.Equal(620.5m, open.Spot);
		Assert.Equal(OpenStructureKind.LongCalendar, open.StructureKind);
	}

	[Fact]
	public void UnpriceableDayPickWarnsAndReplaysNothingThatDay()
	{
		// The day's top pick has no stored quote for one leg: falling through to the later record would
		// replay a trade the live executor never chose, so the day must yield a warning and no trade.
		File.WriteAllLines(_path, new[]
		{
			OpenRecord("2026-07-15T09:31:00.0000000-04:00", quotesJson: "[{\"symbol\":\"SPY   260715C00620000\",\"bid\":0.90,\"ask\":0.92}]"),
			OpenRecord("2026-07-15T09:32:00.0000000-04:00"),
		});
		var (opens, warnings) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m });
		Assert.Empty(opens);
		Assert.Single(warnings);
		Assert.Contains("SPY   260814C00620000", warnings[0]);
	}

	[Fact]
	public void AnUnreplayableLaterPickEndsTheDaysPicksButKeepsEarlierOnes()
	{
		File.WriteAllLines(_path, new[]
		{
			OpenRecord("2026-07-15T09:31:00.0000000-04:00"),
			OpenRecord("2026-07-15T09:32:00.0000000-04:00", structure: "NoSuchStructure"),
			OpenRecord("2026-07-15T09:33:00.0000000-04:00"),
		});
		var (opens, warnings) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m });
		Assert.Equal(new DateTime(2026, 7, 15, 9, 31, 0), Assert.Single(opens).OpenEt);
		Assert.Contains("NoSuchStructure", Assert.Single(warnings));
	}

	[Fact]
	public void IgnoresManagementRecordsAndOutOfWindowDates()
	{
		File.WriteAllLines(_path, new[]
		{
			"{\"type\":\"management\",\"ts\":\"2026-07-15T10:00:00.0000000-04:00\",\"rule\":\"TakeProfitRule\",\"proposal\":{\"type\":\"close\",\"legs\":[]}}",
			OpenRecord("2026-07-10T09:31:00.0000000-04:00"),   // before --since
			OpenRecord("2026-07-20T09:31:00.0000000-04:00"),   // after --until
			OpenRecord("2026-07-15T09:31:00.0000000-04:00"),
		});
		var (opens, _) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m });
		var open = Assert.Single(opens);
		Assert.Equal(new DateTime(2026, 7, 15).Date, open.OpenEt.Date);
	}

	[Fact]
	public void ConvertsUtcTimestampsToEasternWallClock()
	{
		File.WriteAllLines(_path, new[] { OpenRecord("2026-07-15T13:31:02.0000000Z") });   // 09:31:02 ET during DST
		var (opens, _) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m });
		var open = Assert.Single(opens);
		Assert.Equal(new DateTime(2026, 7, 15, 9, 31, 0), open.OpenEt);
	}

	[Fact]
	public void EachCascadeSetupIsItsOwnEntryOfTheDay()
	{
		// SPXW 2026-12-04: the BEAR TRAP's credit vertical at 09:42 and the BEAR CASCADE's long put at 13:07 both traded live — each setup
		// trades once a day on its own, so the second must not be dropped as a later pick of the same day.
		File.WriteAllLines(_path, new[]
		{
			OpenRecord("2026-07-15T09:42:37.0000000-04:00", capitalAtRisk: 1820m, rationale: "cascade BEAR TRAP 70/100 — credit $180.00"),
			OpenRecord("2026-07-15T10:30:00.0000000-04:00", capitalAtRisk: 150m, rationale: "cascade NEUTRAL put 55/100 — debit $150.00"),
			OpenRecord("2026-07-15T13:07:20.0000000-04:00", capitalAtRisk: 895m, rationale: "cascade BEAR CASCADE 74/100 — debit $895.00"),
			OpenRecord("2026-07-15T13:08:19.0000000-04:00", capitalAtRisk: 755m, rationale: "cascade BEAR CASCADE 74/100 — debit $755.00"),
			OpenRecord("2026-07-15T14:00:00.0000000-04:00", capitalAtRisk: 300m, rationale: "cascade BEAR TRAP (lean 60) 60/100 — debit $300.00"),
		});
		var (opens, warnings) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m });
		Assert.Empty(warnings);
		Assert.Equal(new[] { ("cascade:BearTrap", 1820m), ("cascade:Neutral:put", 150m), ("cascade:BearCascade", 895m), ("cascade:BearCascade", 755m), ("cascade:BearTrap", 300m) },
			opens.Select(o => (o.Entry, o.CapitalAtRiskPerContract!.Value)));
	}

	[Fact]
	public void AnUnreplayableCascadePickEndsOnlyItsOwnSetupsPicks()
	{
		File.WriteAllLines(_path, new[]
		{
			OpenRecord("2026-07-15T09:42:00.0000000-04:00", rationale: "cascade BEAR TRAP 70/100 — x", quotesJson: "[]"),           // no leg quotes: the BEAR TRAP is done for the day
			OpenRecord("2026-07-15T09:43:00.0000000-04:00", rationale: "cascade BEAR TRAP 70/100 — x"),
			OpenRecord("2026-07-15T13:07:00.0000000-04:00", rationale: "cascade BEAR CASCADE 74/100 — x"),
			OpenRecord("2026-07-15T13:10:00.0000000-04:00"),                                                                         // the scored opener's pick
		});
		var (opens, warnings) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m });
		Assert.Contains("replays no cascade:BearTrap pick", Assert.Single(warnings));
		Assert.Equal(new[] { "cascade:BearCascade", ProposalReplayOpen.OpenerEntry }, opens.Select(o => o.Entry));
	}

	[Fact]
	public void ARecordWithoutAsOf_BooksAtTheDecisionInstantItsBuildImplies()
	{
		// A July build decided partway through 09:31 on the forming bar: the nearest decision instant is 09:32.
		File.WriteAllLines(_path, new[] { OpenRecord("2026-07-15T09:31:02.0000000-04:00", legacy: true) });
		var (opens, _) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m });
		Assert.Equal(new DateTime(2026, 7, 15, 9, 32, 0), Assert.Single(opens).OpenEt);
	}

	[Fact]
	public void TwoTicksDecidingAtTheSameInstant_ReplayTheFirstOnly()
	{
		File.WriteAllLines(_path, new[]
		{
			OpenRecord("2026-07-15T12:20:06.0000000-04:00", capitalAtRisk: 150m, legacy: true),
			OpenRecord("2026-07-15T12:20:58.0000000-04:00", capitalAtRisk: 170m, legacy: true),   // same minute: the same decision instant, 12:21
		});
		var (opens, _) = ProposalReplayLoader.Load(_path, Since, Until, new OpenerConfig { MinScoreToOpen = 0.1m });
		Assert.Equal(150m, Assert.Single(opens).CapitalAtRiskPerContract);
	}
}
