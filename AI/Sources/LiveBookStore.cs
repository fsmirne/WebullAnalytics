using System.Globalization;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using WebullAnalytics.Utils;

namespace WebullAnalytics.AI.Sources;

/// <summary>One option chain as the live vendor returned it: the books a live decision was scored on.</summary>
/// <param name="FetchedAtEt">When the fetch returned (ET wall clock): the instant the quote-time anchor was taken at.</param>
internal sealed record RecordedChain(DateTime FetchedAtEt, decimal? Spot, IReadOnlyList<OptionContractQuote> Quotes);

/// <summary>
/// The live vendor's option chains, recorded as the watch fetches them, keyed by the decision instant they were fetched for
/// (<c>data/live.db</c>). History comes from ThetaData, whose books can differ from the live vendor's on the same instant (a wide
/// opening-minute book: SPY 729P 15.07/17.12 at Schwab vs 16.80/18.55 in history.db on 2026-12-08 09:31), so a backtest can never show
/// what live saw. These recordings can: replayed through <see cref="LiveQuoteSource"/> they give the engine live's exact inputs.
/// A separate file from quotes.db, so the two vendors never mix.
///
/// <para>Raw vendor books are stored (before <see cref="LiveQuoteSource.NormalizeIvs"/>): the replay runs the same normalization code.
/// Prices are ten-thousandths and IV millionths, as integers. Change/percent change are not kept (no engine path reads them).
/// Writes go through a background queue so the live decision never waits on disk; a failed write is a warning, never a trading error.</para>
/// </summary>
internal sealed class LiveBookStore : IAsyncDisposable
{
	private const string Schema = """
		CREATE TABLE IF NOT EXISTS fetches(id INTEGER PRIMARY KEY, instant TEXT NOT NULL, vendor TEXT NOT NULL, root TEXT NOT NULL, from_exp INTEGER NOT NULL, to_exp INTEGER NOT NULL, fetched_at TEXT NOT NULL, spot_e4 INTEGER);
		CREATE INDEX IF NOT EXISTS fetches_instant ON fetches(instant, root);
		CREATE TABLE IF NOT EXISTS books(fetch_id INTEGER NOT NULL, root TEXT NOT NULL, expiry INTEGER NOT NULL, strike_milli INTEGER NOT NULL, right TEXT NOT NULL,
			bid_e4 INTEGER, ask_e4 INTEGER, last_e4 INTEGER, bid_size INTEGER, ask_size INTEGER, volume INTEGER, oi INTEGER, iv_e6 INTEGER, quote_time_ms INTEGER,
			PRIMARY KEY(fetch_id, root, expiry, strike_milli, right)) WITHOUT ROWID;
		""";

	private const string InstantFormat = "yyyy-MM-dd HH:mm:ss";
	private const string FetchedFormat = "yyyy-MM-dd HH:mm:ss.fff";

	private sealed record Pending(DateTime InstantEt, string Vendor, string Root, DateOnly From, DateOnly To, RecordedChain Chain);

	private readonly string _path;
	private readonly Channel<Pending> _queue = Channel.CreateUnbounded<Pending>(new UnboundedChannelOptions { SingleReader = true });
	private Task? _writer;

	internal LiveBookStore(string path) => _path = path;

	/// <summary>The store at <c>data/live.db</c>.</summary>
	internal static LiveBookStore Default() => new(Program.ResolvePath("data/live.db"));

	/// <summary>True for a decision instant a replay can decide at: a minute boundary of an open session's decision window, from the first closed
	/// regular-hours bar (<see cref="WatchClock.FirstDecisionEt"/>, 09:31) to the close (13:00 on a half-day). Books fetched at any other instant (a 5 s
	/// management slot, a pre-market or overnight tick) are never read back, so they are not recorded.</summary>
	internal static bool Replayable(DateTime instantEt)
	{
		var time = instantEt.TimeOfDay;
		return time.Ticks % TimeSpan.TicksPerMinute == 0 && MarketCalendar.IsOpen(instantEt.Date) && time >= WatchClock.FirstDecisionEt && time <= MarketCalendar.CloseTimeEt(instantEt.Date);
	}

	/// <summary>Queues a fetched chain for writing and returns at once.</summary>
	internal void Enqueue(DateTime instantEt, string vendor, string root, DateOnly from, DateOnly to, RecordedChain chain)
	{
		_writer ??= Task.Run(WriteLoopAsync);
		_queue.Writer.TryWrite(new Pending(instantEt, vendor, root.ToUpperInvariant(), from, to, chain));
	}

	/// <summary>The chain fetched for <paramref name="instantEt"/> over <paramref name="root"/>'s window [<paramref name="from"/>, <paramref name="to"/>]: the fetch
	/// over exactly that window (the one live made for that request; the first when it made several), else the first fetch covering it. Null when none.</summary>
	internal RecordedChain? Load(DateTime instantEt, string vendor, string root, DateOnly from, DateOnly to)
	{
		if (!File.Exists(_path)) return null;
		using var conn = Open(readOnly: true);
		using var find = conn.CreateCommand();
		find.CommandText = """
			SELECT id, fetched_at, spot_e4 FROM fetches WHERE instant = $i AND vendor = $v AND root = $r AND from_exp <= $f AND to_exp >= $t
			ORDER BY (from_exp = $f AND to_exp = $t) DESC, fetched_at LIMIT 1
			""";
		find.Parameters.AddWithValue("$i", instantEt.ToString(InstantFormat, CultureInfo.InvariantCulture));
		find.Parameters.AddWithValue("$v", vendor);
		find.Parameters.AddWithValue("$r", root.ToUpperInvariant());
		find.Parameters.AddWithValue("$f", Ymd(from));
		find.Parameters.AddWithValue("$t", Ymd(to));
		long id;
		DateTime fetchedAt;
		decimal? spot;
		using (var r = find.ExecuteReader())
		{
			if (!r.Read()) return null;
			id = r.GetInt64(0);
			fetchedAt = DateTime.ParseExact(r.GetString(1), FetchedFormat, CultureInfo.InvariantCulture);
			spot = r.IsDBNull(2) ? null : r.GetInt64(2) / 10_000m;
		}

		using var rows = conn.CreateCommand();
		rows.CommandText = "SELECT root, expiry, strike_milli, right, bid_e4, ask_e4, last_e4, bid_size, ask_size, volume, oi, iv_e6, quote_time_ms FROM books WHERE fetch_id = $id";
		rows.Parameters.AddWithValue("$id", id);
		var quotes = new List<OptionContractQuote>();
		using (var r = rows.ExecuteReader())
			while (r.Read())
			{
				var expiry = DateTime.ParseExact(r.GetInt32(1).ToString(CultureInfo.InvariantCulture), "yyyyMMdd", CultureInfo.InvariantCulture);
				quotes.Add(new OptionContractQuote(
					ContractSymbol: MatchKeys.OccSymbol(r.GetString(0), expiry, r.GetInt64(2) / 1000m, r.GetString(3)),
					LastPrice: E4(r, 6), Bid: E4(r, 4), Ask: E4(r, 5), Change: null, PercentChange: null,
					Volume: Long(r, 9), OpenInterest: Long(r, 10), ImpliedVolatility: r.IsDBNull(11) ? null : r.GetInt64(11) / 1_000_000m,
					BidSize: Long(r, 7), AskSize: Long(r, 8), QuoteTime: r.IsDBNull(12) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(12))));
			}
		return new RecordedChain(fetchedAt, spot, quotes);
	}

	/// <summary>Writes every queued chain still pending, then stops.</summary>
	public async ValueTask DisposeAsync()
	{
		_queue.Writer.TryComplete();
		if (_writer != null) await _writer;
	}

	private async Task WriteLoopAsync()
	{
		SqliteConnection? conn = null;
		try
		{
			await foreach (var p in _queue.Reader.ReadAllAsync())
			{
				try
				{
					conn ??= OpenForWrite();
					Write(conn, p);
				}
				catch (Exception ex)
				{
					Console.Error.WriteLine($"Warning: live books for {p.Root} at {p.InstantEt:HH:mm} not recorded: {ex.Message}");
				}
			}
		}
		finally
		{
			conn?.Dispose();
		}
	}

	private SqliteConnection OpenForWrite()
	{
		Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
		var conn = Open(readOnly: false);
		using var cmd = conn.CreateCommand();
		cmd.CommandText = "PRAGMA journal_mode=WAL;" + Schema;
		cmd.ExecuteNonQuery();
		return conn;
	}

	private SqliteConnection Open(bool readOnly)
	{
		var conn = new SqliteConnection($"Data Source={_path}{(readOnly ? ";Mode=ReadOnly" : "")}");
		conn.Open();
		using var cmd = conn.CreateCommand();
		cmd.CommandText = "PRAGMA busy_timeout=60000";   // several watches write the same file
		cmd.ExecuteNonQuery();
		return conn;
	}

	private static void Write(SqliteConnection conn, Pending p)
	{
		using var tx = conn.BeginTransaction();
		using var fetch = conn.CreateCommand();
		fetch.CommandText = "INSERT INTO fetches(instant, vendor, root, from_exp, to_exp, fetched_at, spot_e4) VALUES($i, $v, $r, $f, $t, $at, $s); SELECT last_insert_rowid();";
		fetch.Parameters.AddWithValue("$i", p.InstantEt.ToString(InstantFormat, CultureInfo.InvariantCulture));
		fetch.Parameters.AddWithValue("$v", p.Vendor);
		fetch.Parameters.AddWithValue("$r", p.Root);
		fetch.Parameters.AddWithValue("$f", Ymd(p.From));
		fetch.Parameters.AddWithValue("$t", Ymd(p.To));
		fetch.Parameters.AddWithValue("$at", p.Chain.FetchedAtEt.ToString(FetchedFormat, CultureInfo.InvariantCulture));
		fetch.Parameters.AddWithValue("$s", (object?)ToE4(p.Chain.Spot) ?? DBNull.Value);
		var id = (long)fetch.ExecuteScalar()!;

		using var row = conn.CreateCommand();
		row.CommandText = """
			INSERT OR IGNORE INTO books(fetch_id, root, expiry, strike_milli, right, bid_e4, ask_e4, last_e4, bid_size, ask_size, volume, oi, iv_e6, quote_time_ms)
			VALUES($id, $root, $exp, $k, $cp, $bid, $ask, $last, $bs, $as, $vol, $oi, $iv, $qt)
			""";
		var prm = new[] { "$root", "$exp", "$k", "$cp", "$bid", "$ask", "$last", "$bs", "$as", "$vol", "$oi", "$iv", "$qt" }.ToDictionary(n => n, n => row.Parameters.Add(n, SqliteType.Integer));
		prm["$root"].SqliteType = SqliteType.Text;
		prm["$cp"].SqliteType = SqliteType.Text;
		row.Parameters.AddWithValue("$id", id);
		foreach (var q in p.Chain.Quotes)
		{
			var o = ParsingHelpers.ParseOptionSymbol(q.ContractSymbol);
			if (o?.CallPut == null) continue;
			prm["$root"].Value = o.Root;
			prm["$exp"].Value = int.Parse(o.ExpiryDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
			prm["$k"].Value = (long)Math.Round(o.Strike * 1000m);
			prm["$cp"].Value = o.CallPut[..1];
			prm["$bid"].Value = (object?)ToE4(q.Bid) ?? DBNull.Value;
			prm["$ask"].Value = (object?)ToE4(q.Ask) ?? DBNull.Value;
			prm["$last"].Value = (object?)ToE4(q.LastPrice) ?? DBNull.Value;
			prm["$bs"].Value = (object?)q.BidSize ?? DBNull.Value;
			prm["$as"].Value = (object?)q.AskSize ?? DBNull.Value;
			prm["$vol"].Value = (object?)q.Volume ?? DBNull.Value;
			prm["$oi"].Value = (object?)q.OpenInterest ?? DBNull.Value;
			prm["$iv"].Value = q.ImpliedVolatility is decimal iv ? (long)Math.Round(iv * 1_000_000m) : DBNull.Value;
			prm["$qt"].Value = q.QuoteTime is { } t ? t.ToUnixTimeMilliseconds() : DBNull.Value;
			row.ExecuteNonQuery();
		}
		tx.Commit();
	}

	private static int Ymd(DateOnly d) => d.Year * 10000 + d.Month * 100 + d.Day;
	private static long? ToE4(decimal? v) => v is decimal d ? (long)Math.Round(d * 10_000m) : null;
	private static decimal? E4(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i) / 10_000m;
	private static long? Long(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
}
