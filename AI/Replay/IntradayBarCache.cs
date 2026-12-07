using System.Globalization;
using System.Text;
using WebullAnalytics.Api;
using WebullAnalytics.IO;

namespace WebullAnalytics.AI.Replay;

/// <summary>Fetcher delegate decoupling the cache from the underlying transport. Production wires
/// this to <see cref="WebullChartsClient.FetchIntradayBarsAsync"/> with a tickerId resolver; tests
/// substitute an in-memory fake.</summary>
internal delegate Task<IReadOnlyList<MinuteBar>> IntradayBarFetcher(string ticker, BarInterval interval, int count, bool includeExtended, CancellationToken cancellation);

/// <summary>Disk-backed cache of intraday OHLCV bars at <c>data/intraday/<TICKER>/<yyyy-mm-dd>.csv</c>.
/// One file per NY-local session date. The cache writes today's file only: it grows during the session, and the
/// nightly backfill (<see cref="IntradayTapeBackfill"/>) completes and seals it once the day is past. A past day is
/// read from disk and never written here. The fetcher is called only when the in-memory snapshot for
/// the requested date is stale (current bar older than <see cref="_freshnessThreshold"/>) or absent
/// entirely. Webull's m1 endpoint only serves ~5 trading days, so historical backfill beyond that
/// window is a no-op.
///
/// A request that ends in a closed minute of today's session needs that minute's bar final, not the snapshot of it a fetch took while it
/// was forming (a fetch 35 s into 10:09 caches a 10:09 bar holding 35 s of trading, and the 130 s freshness window serves it as is to a
/// read at 10:10:02). A bar is final once the source has started the next one, so such a request refetches until the cache holds a bar
/// starting at or after the requested minute's end, retrying briefly while the source has not rolled over yet.
///
/// Bars within a single fetch can span multiple NY dates — the cache splits the result by date. A past date's
/// bars stay in memory, and only when that date has no file on disk. Writing them would put a partial live
/// capture into a past day's file: a cold-start fetch counts back 500 bars, which reaches only into the previous
/// evening (09:30 → 04:00 is 330 bars, the other 170 cover 17:10–19:59), and the file then looked complete through
/// the regular session, so the backfill sealed it without the 16:00–17:09 post-market it never fetched.</summary>
internal sealed class IntradayBarCache
{
	private const int ColdStartCount = 500;
	private const int WarmGapCount = 30;
	/// <summary>Refetches while the source has not yet started the bar after a requested closed minute, <see cref="RollRetryDelay"/> apart.</summary>
	private const int RollRetries = 3;
	private static readonly TimeSpan RollRetryDelay = TimeSpan.FromSeconds(1);

	private readonly string _cacheDir;
	private readonly IntradayBarFetcher _fetcher;
	private readonly Func<DateTimeOffset> _utcNow;
	private readonly Func<TimeSpan, CancellationToken, Task> _delay;
	private readonly TimeSpan _freshnessThreshold;
	private readonly Dictionary<(string Ticker, DateTime NyDate), IReadOnlyList<MinuteBar>> _memory = new();
	private readonly object _memoryLock = new();
	// Past dates already probed by the fetcher in this process and confirmed to have no data
	// (weekend, holiday, outside Webull's m1 window). Prevents redundant per-date fetches when
	// GetBarsAsync enumerates a multi-day window: one fetch's response can populate several dates,
	// but enumeration would otherwise re-fetch for each date the response didn't cover.
	private readonly HashSet<(string Ticker, DateTime NyDate)> _knownEmptyPastDates = new();

	public IntradayBarCache(IntradayBarFetcher fetcher, string? cacheDir = null, TimeSpan? freshnessThreshold = null, Func<DateTimeOffset>? utcNow = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
	{
		_fetcher = fetcher;
		_cacheDir = cacheDir ?? Program.ResolvePath("data/intraday");
		// Default 130s instead of 70s: under the start-of-bar convention the latest bar's timestamp
		// is one minute behind the wall clock by definition (the bar at T covers T → T+60s, so when
		// the minute ends at wall-clock T+60s the freshly-written bar reads stamp T). 70s was sized
		// for Webull's native end-of-bar convention where stamp ≈ wall-clock. We shift Webull -60s
		// at parse, so add 60s to the freshness allowance to preserve the same staleness semantic.
		_freshnessThreshold = freshnessThreshold ?? TimeSpan.FromSeconds(130);
		_utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
		_delay = delay ?? Task.Delay;
		Directory.CreateDirectory(_cacheDir);
	}

	/// <summary>Returns bars in <c>[fromUtc, toUtc]</c> for the requested ticker, loading from disk and
	/// invoking the fetcher only when necessary. Result is oldest-first. Empty when no bars exist for
	/// the range (e.g. weekend, holiday, pre-open with cash index ticker).</summary>
	public async Task<IReadOnlyList<MinuteBar>> GetBarsAsync(string ticker, DateTimeOffset fromUtc, DateTimeOffset toUtc, BarInterval interval, bool includeExtended, CancellationToken cancellation)
	{
		if (fromUtc > toUtc) return Array.Empty<MinuteBar>();

		var result = new List<MinuteBar>();
		var finalFrom = FinalBarRequirement(toUtc);
		foreach (var nyDate in EnumerateNyDates(fromUtc, toUtc))
		{
			var bars = await LoadOrFetchAsync(ticker, nyDate, interval, includeExtended, nyDate == TodayNyDate() ? finalFrom : null, cancellation);
			foreach (var b in bars)
			{
				if (b.Timestamp >= fromUtc && b.Timestamp <= toUtc) result.Add(b);
			}
		}
		return result;
	}

	/// <summary>For a request ending in a closed minute of today's session, the end of that minute: the cache must hold a bar starting at or after
	/// it (the source has rolled over, so the requested minute's bar is final). Null when the request ends in the forming minute, on another
	/// day, or in the session's last minute (no session bar follows it).</summary>
	private DateTimeOffset? FinalBarRequirement(DateTimeOffset toUtc)
	{
		var now = _utcNow();
		var toEt = MarketTime.ToEt(toUtc).DateTime;
		var minuteEnd = toEt.AddTicks(-(toEt.Ticks % TimeSpan.TicksPerMinute)).AddMinutes(1);
		if (toEt.Date != TodayNyDate() || minuteEnd > MarketTime.ToEt(now).DateTime) return null;
		if (minuteEnd.TimeOfDay <= MarketCalendar.RegularOpenEt || minuteEnd.TimeOfDay >= MarketCalendar.CloseTimeEt(toEt.Date)) return null;
		return MarketTime.EtToInstant(minuteEnd);
	}

	private static bool HoldsBarFrom(IReadOnlyList<MinuteBar> bars, DateTimeOffset? from) => from is not { } f || (bars.Count > 0 && bars[^1].Timestamp >= f);

	private async Task<IReadOnlyList<MinuteBar>> LoadOrFetchAsync(string ticker, DateTime nyDate, BarInterval interval, bool includeExtended, DateTimeOffset? finalFrom, CancellationToken cancellation)
	{
		var key = (ticker, nyDate);
		IReadOnlyList<MinuteBar>? cached;
		lock (_memoryLock) { _memory.TryGetValue(key, out cached); }

		// In-memory hit and fresh for the day: serve as-is.
		if (cached != null && IsFresh(cached, nyDate) && HoldsBarFrom(cached, finalFrom)) return cached;

		// Fall back to disk if memory missed.
		var bars = cached ?? ReadDiskFile(ticker, nyDate);

		// Decide whether to fetch:
		//   - today's date: refetch when stale (cached bars older than freshness threshold)
		//   - past date with no file: best-effort fetch within Webull's ~5-day m1 window, held in memory only
		//   - past date with file present: sealed, never refetched
		//   - past date already confirmed empty in this process: skip (avoids re-fetching weekends
		//     and holidays for every enumerated day in the lookback window)
		//   - future date: skip (data doesn't exist)
		var todayNy = TodayNyDate();
		bool isKnownEmpty;
		lock (_memoryLock) { isKnownEmpty = _knownEmptyPastDates.Contains(key); }
		var needFetch =
			(nyDate == todayNy && (!IsFresh(bars, nyDate) || !HoldsBarFrom(bars, finalFrom)))
			|| (nyDate < todayNy && bars.Count == 0 && nyDate >= todayNy.AddDays(-5) && !isKnownEmpty);

		for (var attempt = 0; needFetch; attempt++)
		{
			bars = await FetchAndMergeAsync(ticker, nyDate, interval, includeExtended, bars, cancellation);
			needFetch = nyDate == todayNy && !HoldsBarFrom(bars, finalFrom) && attempt < RollRetries;
			if (needFetch) await _delay(RollRetryDelay, cancellation);
			else if (!HoldsBarFrom(bars, finalFrom))
				Console.Error.WriteLine($"Intraday cache: {ticker}'s {MarketTime.ToEt(finalFrom!.Value).AddMinutes(-1):HH:mm} bar may not be final: the source has not started the next minute after {RollRetries + 1} fetches.");
		}

		lock (_memoryLock) { _memory[key] = bars; }
		return bars;
	}

	/// <summary>One fetch merged into <paramref name="bars"/> (the date's cached bars), every NY date the response covers: today's merged
	/// bars are written to disk; a past date's are held in memory, and only when that date has no file (the file is authoritative).</summary>
	private async Task<IReadOnlyList<MinuteBar>> FetchAndMergeAsync(string ticker, DateTime nyDate, BarInterval interval, bool includeExtended, IReadOnlyList<MinuteBar> bars, CancellationToken cancellation)
	{
		var todayNy = TodayNyDate();
		var key = (ticker, nyDate);
		var count = bars.Count == 0 ? ColdStartCount : WarmGapCount;
		IReadOnlyList<MinuteBar> fetched;
		try
		{
			fetched = await _fetcher(ticker, interval, count, includeExtended, cancellation);
		}
		catch (Exception ex) when (!cancellation.IsCancellationRequested)
		{
			Console.WriteLine($"Intraday cache: fetcher threw for {ticker} {nyDate:yyyy-MM-dd}: {ex.Message}");
			fetched = Array.Empty<MinuteBar>();
		}

		if (fetched.Count > 0)
		{
			var byDate = fetched.GroupBy(b => NyDateOf(b.Timestamp)).ToList();
			var datesWithData = new HashSet<DateTime>();
			foreach (var group in byDate)
			{
				datesWithData.Add(group.Key);
				var isToday = group.Key == todayNy;
				if (!isToday && File.Exists(FilePath(ticker, group.Key))) continue;
				var existing = group.Key == nyDate ? bars : ReadFromMemoryOrDisk(ticker, group.Key);
				var merged = Merge(existing, group.ToList());
				if (isToday) WriteDiskFile(ticker, group.Key, merged);
				lock (_memoryLock) { _memory[(ticker, group.Key)] = merged; }
				if (group.Key == nyDate) bars = merged;
			}

			// Mark every past date in the backfill window that wasn't covered by this fetch as
			// known-empty so the next enumeration of the same lookback skips them.
			lock (_memoryLock)
			{
				for (var d = todayNy.AddDays(-5); d < todayNy; d = d.AddDays(1))
				{
					if (!datesWithData.Contains(d) && ReadDiskFile(ticker, d).Count == 0)
						_knownEmptyPastDates.Add((ticker, d));
				}
			}
		}
		else if (nyDate < todayNy)
		{
			// Fetch returned nothing and we were asking for a past date: confirm it as empty
			// so subsequent enumeration calls in this process don't keep trying.
			lock (_memoryLock) { _knownEmptyPastDates.Add(key); }
		}
		return bars;
	}

	private IReadOnlyList<MinuteBar> ReadFromMemoryOrDisk(string ticker, DateTime nyDate)
	{
		lock (_memoryLock)
		{
			if (_memory.TryGetValue((ticker, nyDate), out var m)) return m;
		}
		return ReadDiskFile(ticker, nyDate);
	}

	private bool IsFresh(IReadOnlyList<MinuteBar> bars, DateTime nyDate)
	{
		if (bars.Count == 0) return false;
		var todayNy = TodayNyDate();
		// Past days are immutable; any data is fresh.
		if (nyDate < todayNy) return true;
		// Future days: nothing can be fresh.
		if (nyDate > todayNy) return true;
		// Today: last bar must be within the freshness window.
		var lastBar = bars[^1];
		return _utcNow() - lastBar.Timestamp < _freshnessThreshold;
	}

	private DateTime TodayNyDate() => MarketTime.ToEt(_utcNow()).Date;

	private static DateTime NyDateOf(DateTimeOffset ts) => MarketTime.ToEt(ts).Date;

	private static IEnumerable<DateTime> EnumerateNyDates(DateTimeOffset fromUtc, DateTimeOffset toUtc)
	{
		var from = NyDateOf(fromUtc);
		var to = NyDateOf(toUtc);
		for (var d = from; d <= to; d = d.AddDays(1)) yield return d;
	}

	internal static IReadOnlyList<MinuteBar> Merge(IReadOnlyList<MinuteBar> existing, IReadOnlyList<MinuteBar> incoming)
	{
		// Incoming wins on conflict — handles the case where the last bar of the previous fetch was
		// the in-progress minute, now finalized in the new fetch.
		var map = new SortedDictionary<long, MinuteBar>();
		foreach (var b in existing) map[b.Timestamp.ToUnixTimeSeconds()] = b;
		foreach (var b in incoming) map[b.Timestamp.ToUnixTimeSeconds()] = b;
		return map.Values.ToList();
	}

	private string FilePath(string ticker, DateTime nyDate) =>
		Path.Combine(_cacheDir, ticker.ToUpperInvariant(), nyDate.ToString("yyyy-MM-dd") + ".csv");

	private IReadOnlyList<MinuteBar> ReadDiskFile(string ticker, DateTime nyDate)
	{
		var path = FilePath(ticker, nyDate);
		if (!File.Exists(path)) return Array.Empty<MinuteBar>();
		var bars = new List<MinuteBar>();
		foreach (var line in File.ReadAllLines(path).Skip(1))
		{
			if (string.IsNullOrWhiteSpace(line)) continue;
			var parts = line.Split(',');
			if (parts.Length < 6) continue;
			if (!DateTimeOffset.TryParse(parts[0], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var ts)) continue;
			if (!decimal.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var open)) continue;
			if (!decimal.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out var high)) continue;
			if (!decimal.TryParse(parts[3], NumberStyles.Any, CultureInfo.InvariantCulture, out var low)) continue;
			if (!decimal.TryParse(parts[4], NumberStyles.Any, CultureInfo.InvariantCulture, out var close)) continue;
			long.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var volume);
			bars.Add(new MinuteBar(ts, open, high, low, close, volume));
		}
		bars.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
		return bars;
	}

	private void WriteDiskFile(string ticker, DateTime nyDate, IReadOnlyList<MinuteBar> bars)
	{
		var path = FilePath(ticker, nyDate);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);

		var sb = new StringBuilder("timestamp_utc,open,high,low,close,volume\n");
		foreach (var b in bars)
		{
			sb.Append(b.Timestamp.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)).Append(',');
			sb.Append(b.Open.ToString(CultureInfo.InvariantCulture)).Append(',');
			sb.Append(b.High.ToString(CultureInfo.InvariantCulture)).Append(',');
			sb.Append(b.Low.ToString(CultureInfo.InvariantCulture)).Append(',');
			sb.Append(b.Close.ToString(CultureInfo.InvariantCulture)).Append(',');
			sb.Append(b.Volume.ToString(CultureInfo.InvariantCulture)).Append('\n');
		}

		// Atomic write: temp + replace, so a crash mid-write never leaves a truncated file.
		var tmp = path + ".tmp";
		File.WriteAllText(tmp, sb.ToString());
		AtomicFile.Replace(tmp, path);
	}
}
