using Microsoft.Data.Sqlite;
using WebullAnalytics.AI.Backtest;
using WebullAnalytics.AI.Replay;
using WebullAnalytics.Api;
using Xunit;

namespace WebullAnalytics.Tests.AI.Backtest;

/// <summary>Stored sources are asked by decision instant B: the books struck at B (the store's row labeled B−1:00, ThetaData's end-of-minute
/// stamp shifted at ingest) and the underlying's price at B, the close of the bar that ended at B — not that bar's open or the day's open.
/// Without minute bars the spot falls back to the day's open.</summary>
public class QuotesQuoteSourceDecisionInstantTests : IDisposable
{
	private readonly string _tmpDir;

	public QuotesQuoteSourceDecisionInstantTests()
	{
		_tmpDir = Path.Combine(Path.GetTempPath(), "wa-qqs-decision-instant-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_tmpDir);
	}

	public void Dispose()
	{
		try { Directory.Delete(_tmpDir, recursive: true); } catch { }
	}

	private static readonly DateTime Day = new(2026, 10, 16);
	private static readonly DateTime DecisionEt = new(2026, 10, 16, 11, 1, 0, DateTimeKind.Unspecified);
	private const decimal DailyOpen = 7700m;

	[Fact]
	public void NbboAt_ReadsTheBookStruckAtTheInstant_NeverOneStruckAfterIt()
	{
		// ThetaData's 11:01:00 book is stored on the row labeled 11:00.
		var store = new QuoteStoreCache(WriteStoreRow(new DateTime(2026, 10, 16, 11, 0, 0)));
		Assert.Equal(1.20m, store.NbboAt(Contract, DecisionEt)!.Value.Bid);
		Assert.Null(store.NbboAt(Contract, DecisionEt.AddMinutes(-1)));
	}

	[Fact]
	public async Task DefaultSpot_IsTheCloseOfTheBarThatEndedAtTheInstant()
	{
		// Bars 10:59, 11:00, 11:01 ET (14:59Z/15:00Z/15:01Z on an EDT day). Instant 11:01:00 → the 11:00 bar's close.
		WriteMinuteBars("SPXW", ("2026-10-16T14:59:00Z", 7710m, 7711m), ("2026-10-16T15:00:00Z", 7711m, 7712m), ("2026-10-16T15:01:00Z", 7712m, 7713m));
		var source = BuildSource(withMinuteBars: true);

		var snap = await source.GetQuotesAsync(DecisionEt, new HashSet<string>(), new HashSet<string>(new[] { "SPXW" }, StringComparer.OrdinalIgnoreCase), CancellationToken.None);

		Assert.Equal(7712m, snap.Underlyings["SPXW"]);
	}

	[Fact]
	public async Task DefaultSpot_FallsBackToTheDaysOpen_WithoutMinuteBars()
	{
		var source = BuildSource(withMinuteBars: false);

		var snap = await source.GetQuotesAsync(DecisionEt, new HashSet<string>(), new HashSet<string>(new[] { "SPXW" }, StringComparer.OrdinalIgnoreCase), CancellationToken.None);

		Assert.Equal(DailyOpen, snap.Underlyings["SPXW"]);
	}

	private QuotesQuoteSource BuildSource(bool withMinuteBars)
	{
		var data = new Dictionary<string, Dictionary<DateTime, YahooOptionsClient.HistoricalBar>>(StringComparer.OrdinalIgnoreCase)
		{
			["SPXW"] = new() { [Day] = new YahooOptionsClient.HistoricalBar(Day, DailyOpen, DailyOpen, DailyOpen, DailyOpen, DailyOpen, null) },
		};
		var barsDir = Path.Combine(_tmpDir, "bars");
		Directory.CreateDirectory(barsDir);
		var bars = new HistoricalBarCache(barsDir,
			(ticker, from, to, ct) => Task.FromResult(data.TryGetValue(ticker, out var map) ? map : new Dictionary<DateTime, YahooOptionsClient.HistoricalBar>()),
			utcNow: () => Day.AddDays(1).AddHours(18));
		var store = new QuoteStoreCache(WriteEmptyStore());
		var parametric = new BacktestQuoteSource(bars, new BacktestIVProvider(bars));
		var minuteBars = withMinuteBars ? new IntradayBarCache(BacktestRunner.NoopIntradayFetcher, Path.Combine(_tmpDir, "intraday")) : null;
		return new QuotesQuoteSource(bars, store, parametric, intradayBars: minuteBars);
	}

	private void WriteMinuteBars(string ticker, params (string TimestampUtc, decimal Open, decimal Close)[] rows)
	{
		var dir = Path.Combine(_tmpDir, "intraday", ticker);
		Directory.CreateDirectory(dir);
		var lines = rows.Select(r => $"{r.TimestampUtc},{r.Open},{Math.Max(r.Open, r.Close)},{Math.Min(r.Open, r.Close)},{r.Close},100");
		File.WriteAllText(Path.Combine(dir, $"{Day:yyyy-MM-dd}.csv"), "timestamp_utc,open,high,low,close,volume\n" + string.Join("\n", lines) + "\n");
	}

	private const string Contract = "SPXW261016C07700000";

	/// <summary>A store holding one <see cref="Contract"/> row (1.20/1.30) labeled <paramref name="labelEt"/>.</summary>
	private string WriteStoreRow(DateTime labelEt)
	{
		var dbPath = WriteEmptyStore();
		using var conn = new SqliteConnection($"Data Source={dbPath}");
		conn.Open();
		using var cmd = conn.CreateCommand();
		cmd.CommandText = $"INSERT INTO quotes VALUES ('SPXW',20261016,20261016,{(int)labelEt.TimeOfDay.TotalSeconds},7700000,'C',12000,13000,10,10)";
		cmd.ExecuteNonQuery();
		return dbPath;
	}

	private string WriteEmptyStore()
	{
		var dbPath = Path.Combine(_tmpDir, "history.db");
		using var conn = new SqliteConnection($"Data Source={dbPath}");
		conn.Open();
		using var schema = conn.CreateCommand();
		schema.CommandText = "CREATE TABLE IF NOT EXISTS quotes (root TEXT, expiry INTEGER, date INTEGER, time_sec INTEGER, strike_milli INTEGER, right TEXT, bid INTEGER, ask INTEGER, bid_size INTEGER, ask_size INTEGER, PRIMARY KEY (root, expiry, date, strike_milli, right, time_sec)) WITHOUT ROWID";
		schema.ExecuteNonQuery();
		return dbPath;
	}
}
