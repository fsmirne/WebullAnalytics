using WebullAnalytics.AI.Replay;
using WebullAnalytics.Api;
using Xunit;

namespace WebullAnalytics.Tests.AI.Replay;

public class IntradayBarCacheTests
{

	// 2026-05-18 is a Monday. Use 14:30 UTC = 10:30 ET for the test "now".
	private static DateTimeOffset NyTime(int hour, int minute) =>
		new DateTimeOffset(new DateTime(2026, 5, 18, hour, minute, 0, DateTimeKind.Unspecified), MarketTime.Zone.GetUtcOffset(new DateTime(2026, 5, 18, hour, minute, 0)));

	private static MinuteBar Bar(DateTimeOffset ts, decimal close = 100m, long volume = 100) =>
		new MinuteBar(ts.ToUniversalTime(), close, close + 0.5m, close - 0.5m, close, volume);

	[Fact]
	public async Task ColdStart_FetchesAndWritesDiskFile()
	{
		var dir = Path.Combine(Path.GetTempPath(), $"IntradayCacheTests_{Guid.NewGuid():N}");
		try
		{
			var now = NyTime(10, 30);
			var calls = 0;
			var fetcher = new IntradayBarFetcher((_, _, _, _, _) =>
			{
				calls++;
				return Task.FromResult<IReadOnlyList<MinuteBar>>(new[]
				{
					Bar(NyTime(9, 30)),
					Bar(NyTime(9, 31)),
					Bar(NyTime(10, 29)),
				});
			});
			var cache = new IntradayBarCache(fetcher, dir, freshnessThreshold: TimeSpan.FromSeconds(70), utcNow: () => now);

			var bars = await cache.GetBarsAsync("SPX", NyTime(9, 30), NyTime(10, 30), BarInterval.M1, includeExtended: false, CancellationToken.None);

			Assert.Equal(3, bars.Count);
			Assert.Equal(1, calls);
			var filePath = Path.Combine(dir, "SPX", "2026-05-18.csv");
			Assert.True(File.Exists(filePath));
			var lines = await File.ReadAllLinesAsync(filePath, TestContext.Current.CancellationToken);
			Assert.Equal("timestamp_utc,open,high,low,close,volume", lines[0]);
			Assert.Equal(4, lines.Length); // header + 3 bars
		}
		finally
		{
			if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
		}
	}

	[Fact]
	public async Task WarmRead_WithinFreshness_DoesNotRefetch()
	{
		var dir = Path.Combine(Path.GetTempPath(), $"IntradayCacheTests_{Guid.NewGuid():N}");
		try
		{
			var now = NyTime(10, 30);
			var calls = 0;
			var fetcher = new IntradayBarFetcher((_, _, _, _, _) =>
			{
				calls++;
				return Task.FromResult<IReadOnlyList<MinuteBar>>(new[]
				{
					Bar(NyTime(9, 30)),
					Bar(now.AddSeconds(-30)), // bar within freshness window
				});
			});
			var cache = new IntradayBarCache(fetcher, dir, freshnessThreshold: TimeSpan.FromSeconds(70), utcNow: () => now);

			// First call: cold start, fetcher runs once.
			await cache.GetBarsAsync("SPX", NyTime(9, 30), now, BarInterval.M1, false, CancellationToken.None);
			Assert.Equal(1, calls);

			// Second call same moment: in-memory hit, fresh, no fetch.
			await cache.GetBarsAsync("SPX", NyTime(9, 30), now, BarInterval.M1, false, CancellationToken.None);
			Assert.Equal(1, calls);
		}
		finally
		{
			if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
		}
	}

	// A read at 10:10:02 of the bars that closed by 10:10 must not get the 10:09 bar a fetch took at 10:09:35, 35 s into its minute: the
	// freshness window alone would serve it. The cache refetches until the source has started 10:10, which makes 10:09 final.
	[Fact]
	public async Task ClosedMinuteRequest_RefetchesUntilTheNextBarHasStarted()
	{
		var dir = Path.Combine(Path.GetTempPath(), $"IntradayCacheTests_{Guid.NewGuid():N}");
		try
		{
			var now = NyTime(10, 9).AddSeconds(35);
			var fetches = new Queue<MinuteBar[]>(new[]
			{
				new[] { Bar(NyTime(10, 8)), Bar(NyTime(10, 9), close: 101m) },                               // 10:09:35, forming
				new[] { Bar(NyTime(10, 8)), Bar(NyTime(10, 9), close: 102m) },                               // 10:10:02, not rolled over yet
				new[] { Bar(NyTime(10, 9), close: 103m), Bar(NyTime(10, 10), close: 104m) },                // rolled over: 10:09 final
			});
			var calls = 0;
			var delays = 0;
			var fetcher = new IntradayBarFetcher((_, _, _, _, _) => { calls++; return Task.FromResult<IReadOnlyList<MinuteBar>>(fetches.Dequeue()); });
			var cache = new IntradayBarCache(fetcher, dir, utcNow: () => now, delay: (_, _) => { delays++; return Task.CompletedTask; });

			await cache.GetBarsAsync("SPX", NyTime(9, 30), now, BarInterval.M1, false, CancellationToken.None);   // the forming minute: served as fetched
			Assert.Equal(1, calls);

			now = NyTime(10, 10).AddSeconds(2);
			var bars = await cache.GetBarsAsync("SPX", NyTime(9, 30), NyTime(10, 10).AddTicks(-1), BarInterval.M1, false, CancellationToken.None);
			Assert.Equal(3, calls);
			Assert.Equal(1, delays);
			Assert.Equal(103m, bars[^1].Close);
			Assert.Equal(NyTime(10, 9).ToUniversalTime(), bars[^1].Timestamp);

			await cache.GetBarsAsync("SPX", NyTime(9, 30), NyTime(10, 10).AddTicks(-1), BarInterval.M1, false, CancellationToken.None);   // final now: no refetch
			Assert.Equal(3, calls);
		}
		finally
		{
			if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
		}
	}

	[Fact]
	public async Task ClosedMinuteRequest_GivesUpAfterTheRetriesWhenTheSourceNeverRollsOver()
	{
		var dir = Path.Combine(Path.GetTempPath(), $"IntradayCacheTests_{Guid.NewGuid():N}");
		try
		{
			var now = NyTime(10, 10).AddSeconds(2);
			var calls = 0;
			var fetcher = new IntradayBarFetcher((_, _, _, _, _) => { calls++; return Task.FromResult<IReadOnlyList<MinuteBar>>(new[] { Bar(NyTime(10, 9)) }); });
			var cache = new IntradayBarCache(fetcher, dir, utcNow: () => now, delay: (_, _) => Task.CompletedTask);

			var bars = await cache.GetBarsAsync("SPX", NyTime(9, 30), NyTime(10, 10).AddTicks(-1), BarInterval.M1, false, CancellationToken.None);
			Assert.Equal(4, calls);
			Assert.Single(bars);
		}
		finally
		{
			if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
		}
	}

	[Fact]
	public async Task PastDayWithExistingFile_NeverRefetched()
	{
		var dir = Path.Combine(Path.GetTempPath(), $"IntradayCacheTests_{Guid.NewGuid():N}");
		try
		{
			// Pre-seed yesterday's file.
			Directory.CreateDirectory(Path.Combine(dir, "SPX"));
			var yesterdayPath = Path.Combine(dir, "SPX", "2026-05-15.csv");
			await File.WriteAllTextAsync(yesterdayPath, "timestamp_utc,open,high,low,close,volume\n2026-05-15T13:30:00Z,5125.00,5125.50,5124.50,5125.25,1000\n", TestContext.Current.CancellationToken);

			var calls = 0;
			var fetcher = new IntradayBarFetcher((_, _, _, _, _) => { calls++; return Task.FromResult<IReadOnlyList<MinuteBar>>(Array.Empty<MinuteBar>()); });
			var cache = new IntradayBarCache(fetcher, dir, utcNow: () => NyTime(10, 30));

			// Both bounds within Friday's NY-local session date so the cache only enumerates one date.
			var fridayOpen = new DateTimeOffset(2026, 5, 15, 9, 30, 0, MarketTime.Zone.GetUtcOffset(new DateTime(2026, 5, 15)));
			var fridayClose = new DateTimeOffset(2026, 5, 15, 16, 0, 0, MarketTime.Zone.GetUtcOffset(new DateTime(2026, 5, 15)));
			var bars = await cache.GetBarsAsync("SPX", fridayOpen, fridayClose, BarInterval.M1, false, CancellationToken.None);

			Assert.Single(bars);
			Assert.Equal(0, calls);
		}
		finally
		{
			if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
		}
	}

	[Fact]
	public async Task CrossDayFetch_WritesTodayOnly_PastDayServedFromMemory()
	{
		// A cold-start fetch reaches back into the previous evening. Those bars must not become the past day's file: the
		// backfill owns it, and a file holding only the evening tail would look like the day's tape.
		var dir = Path.Combine(Path.GetTempPath(), $"IntradayCacheTests_{Guid.NewGuid():N}");
		try
		{
			var now = NyTime(10, 30); // Monday 2026-05-18 10:30 ET
			var fridayBar = Bar(new DateTimeOffset(2026, 5, 15, 23, 59, 0, TimeSpan.Zero)); // Friday 19:59 ET
			var mondayBar = Bar(NyTime(9, 31));
			var calls = 0;
			var fetcher = new IntradayBarFetcher((_, _, _, _, _) =>
			{
				calls++;
				return Task.FromResult<IReadOnlyList<MinuteBar>>(new[] { fridayBar, mondayBar });
			});
			var cache = new IntradayBarCache(fetcher, dir, utcNow: () => now);

			await cache.GetBarsAsync("SPY", NyTime(9, 30), now, BarInterval.M1, true, CancellationToken.None);

			Assert.False(File.Exists(Path.Combine(dir, "SPY", "2026-05-15.csv")));
			Assert.True(File.Exists(Path.Combine(dir, "SPY", "2026-05-18.csv")));

			var friday = await cache.GetBarsAsync("SPY", fridayBar.Timestamp, fridayBar.Timestamp, BarInterval.M1, true, CancellationToken.None);
			Assert.Single(friday);
			Assert.Equal(1, calls);
		}
		finally
		{
			if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
		}
	}

	[Fact]
	public async Task CrossDayFetch_LeavesAnExistingPastDayFileUntouched()
	{
		var dir = Path.Combine(Path.GetTempPath(), $"IntradayCacheTests_{Guid.NewGuid():N}");
		try
		{
			Directory.CreateDirectory(Path.Combine(dir, "SPY"));
			var fridayPath = Path.Combine(dir, "SPY", "2026-05-15.csv");
			const string fridayCsv = "timestamp_utc,open,high,low,close,volume\n2026-05-15T23:59:00Z,500.123,500.5,500,500.25,1000\n";
			await File.WriteAllTextAsync(fridayPath, fridayCsv, TestContext.Current.CancellationToken);

			var now = NyTime(10, 30);
			var fridayBar = Bar(new DateTimeOffset(2026, 5, 15, 23, 59, 0, TimeSpan.Zero), close: 499m);
			var fetcher = new IntradayBarFetcher((_, _, _, _, _) => Task.FromResult<IReadOnlyList<MinuteBar>>(new[] { fridayBar, Bar(NyTime(9, 31)) }));
			var cache = new IntradayBarCache(fetcher, dir, utcNow: () => now);

			await cache.GetBarsAsync("SPY", NyTime(9, 30), now, BarInterval.M1, true, CancellationToken.None);

			Assert.Equal(fridayCsv, await File.ReadAllTextAsync(fridayPath, TestContext.Current.CancellationToken));
			var friday = await cache.GetBarsAsync("SPY", fridayBar.Timestamp, fridayBar.Timestamp, BarInterval.M1, true, CancellationToken.None);
			Assert.Equal(500.25m, Assert.Single(friday).Close);
		}
		finally
		{
			if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
		}
	}

	[Fact]
	public void Merge_IncomingWinsOnConflict()
	{
		var ts = new DateTimeOffset(2026, 5, 18, 13, 30, 0, TimeSpan.Zero);
		var existing = new[] { new MinuteBar(ts, 100m, 100.5m, 99.5m, 100.25m, 50) };
		var incoming = new[] { new MinuteBar(ts, 100m, 101m, 99.5m, 100.75m, 200) };

		var merged = IntradayBarCache.Merge(existing, incoming);

		Assert.Single(merged);
		Assert.Equal(200, merged[0].Volume);
		Assert.Equal(100.75m, merged[0].Close);
	}

	[Fact]
	public void Merge_DisjointInputs_UnionedAndSorted()
	{
		var b1 = new MinuteBar(new DateTimeOffset(2026, 5, 18, 13, 31, 0, TimeSpan.Zero), 100m, 100.5m, 99.5m, 100.25m, 50);
		var b2 = new MinuteBar(new DateTimeOffset(2026, 5, 18, 13, 30, 0, TimeSpan.Zero), 100m, 100.5m, 99.5m, 100.25m, 50);
		var b3 = new MinuteBar(new DateTimeOffset(2026, 5, 18, 13, 32, 0, TimeSpan.Zero), 100m, 100.5m, 99.5m, 100.25m, 50);

		var merged = IntradayBarCache.Merge(new[] { b1 }, new[] { b2, b3 });

		Assert.Equal(3, merged.Count);
		Assert.Equal(b2.Timestamp, merged[0].Timestamp);
		Assert.Equal(b1.Timestamp, merged[1].Timestamp);
		Assert.Equal(b3.Timestamp, merged[2].Timestamp);
	}
}
