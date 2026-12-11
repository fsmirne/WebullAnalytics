using WebullAnalytics.AI.Sources;
using WebullAnalytics.Pricing;
using Xunit;

namespace WebullAnalytics.Tests.AI.Sources;

/// <summary>Recording live chains and replaying them through the live quote source. Sets OptionMath.LiveQuotesStruckAt, as the live source does.</summary>
[Collection("EvaluationDate")]
public class LiveBookStoreTests : IDisposable
{
	private static readonly DateTime Instant = new(2026, 12, 8, 9, 31, 0);
	private static readonly DateOnly From = new(2026, 12, 15), To = new(2026, 12, 31);
	private readonly string _path = Path.Combine(Path.GetTempPath(), $"wa-live-{Guid.NewGuid():N}.db");
	private readonly DateTimeOffset? _savedStruckAt = OptionMath.LiveQuotesStruckAt;

	public void Dispose()
	{
		OptionMath.LiveQuotesStruckAt = _savedStruckAt;
		Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
		foreach (var f in new[] { _path, _path + "-wal", _path + "-shm" }) try { File.Delete(f); } catch { }
	}

	/// <summary>SPY.DC2 2026-12-08 09:31: the two legs of live's pick as Schwab quoted them.</summary>
	private static RecordedChain Chain(DateTime fetchedAt, decimal longBid = 15.07m) => new(fetchedAt, 722.19m,
	[
		new("SPY261215P00715000", 5.70m, 5.63m, 5.72m, null, null, 1200, 30_000, 0.21m, BidSize: 73, AskSize: 72, QuoteTime: new DateTimeOffset(2026, 12, 8, 14, 31, 6, TimeSpan.Zero)),
		new("SPY261231P00729000", null, longBid, 17.12m, null, null, null, 781, 0.19m, BidSize: 5, AskSize: 5),
	]);

	private async Task Record(params (DateOnly From, DateOnly To, RecordedChain Chain)[] fetches)
	{
		await using var store = new LiveBookStore(_path);
		foreach (var f in fetches) store.Enqueue(Instant, "schwab", "SPY", f.From, f.To, f.Chain);
	}

	[Theory]
	[InlineData("2026-12-11 09:31:00", true)]    // the first closed regular-hours bar
	[InlineData("2026-12-11 16:00:00", true)]    // the close
	[InlineData("2026-12-11 09:30:00", false)]   // no closed session bar yet
	[InlineData("2026-12-11 16:01:00", false)]   // after the close
	[InlineData("2026-12-11 23:30:00", false)]   // overnight
	[InlineData("2026-12-11 10:15:05", false)]   // a 5 s management slot
	[InlineData("2026-12-12 10:15:00", false)]   // Saturday
	[InlineData("2026-12-24 13:00:00", true)]    // a half-day's close
	[InlineData("2026-12-24 13:01:00", false)]   // after a half-day's close
	public void OnlyInstantsAReplayDecidesAt_AreRecorded(string instantEt, bool recorded)
		=> Assert.Equal(recorded, LiveBookStore.Replayable(DateTime.Parse(instantEt, System.Globalization.CultureInfo.InvariantCulture)));

	[Fact]
	public async Task ARecordedChain_ReadsBackAsFetched()
	{
		var fetchedAt = Instant.AddSeconds(7.25);
		await Record((From, To, Chain(fetchedAt)));

		var chain = new LiveBookStore(_path).Load(Instant, "schwab", "SPY", From, To)!;

		Assert.Equal(fetchedAt, chain.FetchedAtEt);
		Assert.Equal(722.19m, chain.Spot);
		var shortLeg = chain.Quotes.Single(q => q.ContractSymbol == "SPY261215P00715000");
		Assert.Equal((5.63m, 5.72m, 5.70m, 73L, 72L, 1200L, 30_000L, 0.21m), (shortLeg.Bid!.Value, shortLeg.Ask!.Value, shortLeg.LastPrice!.Value, shortLeg.BidSize!.Value, shortLeg.AskSize!.Value, shortLeg.Volume!.Value, shortLeg.OpenInterest!.Value, shortLeg.ImpliedVolatility!.Value));
		Assert.Equal(new DateTimeOffset(2026, 12, 8, 14, 31, 6, TimeSpan.Zero), shortLeg.QuoteTime);
		var longLeg = chain.Quotes.Single(q => q.ContractSymbol == "SPY261231P00729000");
		Assert.Null(longLeg.LastPrice);
		Assert.Null(longLeg.Volume);
	}

	[Fact]
	public async Task AnExactWindowWins_ElseTheFirstCoveringFetch_ElseNothing()
	{
		await Record((From, To, Chain(Instant.AddSeconds(2), longBid: 14m)), (From, new DateOnly(2026, 12, 18), Chain(Instant.AddSeconds(5), longBid: 15m)), (From, To, Chain(Instant.AddSeconds(8), longBid: 16m)));
		var store = new LiveBookStore(_path);
		decimal LongBid(RecordedChain? c) => c!.Quotes.Single(q => q.ContractSymbol == "SPY261231P00729000").Bid!.Value;

		Assert.Equal(15m, LongBid(store.Load(Instant, "schwab", "SPY", From, new DateOnly(2026, 12, 18))));   // the fetch made for that window
		Assert.Equal(14m, LongBid(store.Load(Instant, "schwab", "SPY", From, To)));                            // two exact fetches: the first
		Assert.Equal(14m, LongBid(store.Load(Instant, "schwab", "SPY", From, new DateOnly(2026, 12, 16))));   // covered: the first covering fetch
		Assert.Null(store.Load(Instant, "schwab", "SPY", From, new DateOnly(2027, 1, 8)));                     // not covered
		Assert.Null(store.Load(Instant.AddMinutes(1), "schwab", "SPY", From, To));                            // another instant
	}

	[Fact]
	public async Task Replaying_ServesTheRecordedBooksThroughTheLiveCode()
	{
		await Record((From, To, Chain(Instant.AddSeconds(7))));
		var symbols = new HashSet<string> { "SPY261215P00715000", "SPY261231P00729000" };

		var snapshot = await LiveQuoteSource.Replaying(new LiveBookStore(_path)).GetQuotesAsync(Instant, symbols, new HashSet<string> { "SPY" }, CancellationToken.None);

		Assert.Equal(722.19m, snapshot.Underlyings["SPY"]);
		Assert.Equal((15.07m, 17.12m), (snapshot.Options["SPY261231P00729000"].Bid!.Value, snapshot.Options["SPY261231P00729000"].Ask!.Value));
		// The live normalization ran: IV is the mid's back-solve, the vendor's kept beside it.
		Assert.Equal(0.21m, snapshot.Options["SPY261215P00715000"].VendorImpliedVolatility);
		Assert.NotEqual(0.21m, snapshot.Options["SPY261215P00715000"].ImpliedVolatility);
	}
}
