using WebullAnalytics.AI.Replay;
using WebullAnalytics.Api;
using Xunit;

namespace WebullAnalytics.Tests.AI.Replay;

public class IntradayTapeBackfillTests
{

	private static DateTime EtToUtc(int y, int mo, int d, int h, int mi) => MarketTime.EtToUtc(new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Unspecified));

	private static MinuteBar Bar(DateTime utc) => new(new DateTimeOffset(utc, TimeSpan.Zero), 100m, 100m, 100m, 100m, 0);

	// RTH bars 09:30 through lastHh:lastMm ET on 2026-10-20 (a Tuesday, regular session).
	private static List<MinuteBar> SessionThrough(int lastHh, int lastMm)
	{
		var bars = new List<MinuteBar>();
		for (var t = new DateTime(2026, 10, 20, 9, 30, 0); t <= new DateTime(2026, 10, 20, lastHh, lastMm, 0); t = t.AddMinutes(1))
			bars.Add(Bar(MarketTime.EtToUtc(t)));
		return bars;
	}

	[Fact]
	public void FrozenMidSession_IsBehind()
	{
		// The 2026-10-20 case: the file stopped at 12:23 and nothing wrote it after.
		Assert.True(IntradayTapeBackfill.IsBehind(SessionThrough(12, 23), EtToUtc(2026, 10, 20, 13, 30)));
	}

	[Fact]
	public void LiveWithinOneMinuteGrace_IsNotBehind()
	{
		// At 13:30 the newest published bar is 13:29; 13:28 is within the one-minute publish grace.
		Assert.False(IntradayTapeBackfill.IsBehind(SessionThrough(13, 28), EtToUtc(2026, 10, 20, 13, 30)));
		Assert.True(IntradayTapeBackfill.IsBehind(SessionThrough(13, 27), EtToUtc(2026, 10, 20, 13, 30)));
	}

	[Fact]
	public void AfterTheClose_NeedsTheFinalBar()
	{
		Assert.False(IntradayTapeBackfill.IsBehind(SessionThrough(15, 59), EtToUtc(2026, 10, 20, 18, 0)));
		Assert.True(IntradayTapeBackfill.IsBehind(SessionThrough(15, 30), EtToUtc(2026, 10, 20, 18, 0)));
	}

	[Fact]
	public void BeforeTheFirstBar_NeverBehind()
	{
		Assert.False(IntradayTapeBackfill.IsBehind(new List<MinuteBar>(), EtToUtc(2026, 10, 20, 9, 30)));
		Assert.True(IntradayTapeBackfill.IsBehind(new List<MinuteBar>(), EtToUtc(2026, 10, 20, 9, 45)));
	}

	[Fact]
	public void PreMarketBarsDoNotCount()
	{
		var bars = new List<MinuteBar> { Bar(EtToUtc(2026, 10, 20, 8, 0)), Bar(EtToUtc(2026, 10, 20, 9, 29)) };
		Assert.True(IntradayTapeBackfill.IsBehind(bars, EtToUtc(2026, 10, 20, 10, 0)));
	}

	[Fact]
	public void NonTradingDay_NeverBehind() => Assert.False(IntradayTapeBackfill.IsBehind(new List<MinuteBar>(), EtToUtc(2026, 10, 18, 12, 0)));

	[Fact]
	public void EarlyClose_EndsAt1259()
	{
		// 2026-11-27, day after Thanksgiving, closes 13:00.
		var bars = new List<MinuteBar>();
		for (var t = new DateTime(2026, 11, 27, 9, 30, 0); t <= new DateTime(2026, 11, 27, 12, 59, 0); t = t.AddMinutes(1))
			bars.Add(Bar(MarketTime.EtToUtc(t)));
		Assert.False(IntradayTapeBackfill.IsBehind(bars, EtToUtc(2026, 11, 27, 15, 0)));
	}

	// A full 2026-10-20 session (09:30-15:59 ET, 390 bars) with volume 1000 except on the first zeroBars bars.
	private static List<MinuteBar> FullSession(int zeroBars)
	{
		var bars = new List<MinuteBar>();
		var i = 0;
		for (var t = new DateTime(2026, 10, 20, 9, 30, 0); t <= new DateTime(2026, 10, 20, 15, 59, 0); t = t.AddMinutes(1), i++)
			bars.Add(new MinuteBar(new DateTimeOffset(MarketTime.EtToUtc(t), TimeSpan.Zero), 100m, 100m, 100m, 100m, i < zeroBars ? 0 : 1000));
		return bars;
	}

	[Fact]
	public void SessionVolume_OneQuietMinute_Passes() => Assert.True(IntradayTapeBackfill.HasSessionVolume(FullSession(zeroBars: 1), "SPY", earlyClose: false));

	[Fact]
	public void SessionVolume_MisreadVolumeColumn_Fails() => Assert.False(IntradayTapeBackfill.HasSessionVolume(FullSession(zeroBars: 383), "SPY", earlyClose: false));

	[Fact]
	public void SessionVolume_JustOverOnePercent_Fails() => Assert.False(IntradayTapeBackfill.HasSessionVolume(FullSession(zeroBars: 4), "SPY", earlyClose: false));

	[Theory]
	[InlineData("SPXW")]
	[InlineData("XSP")]
	[InlineData("VIX")]
	[InlineData("NDX")]
	[InlineData("VXN")]
	public void SessionVolume_IndexTapes_AreExempt(string ticker) => Assert.True(IntradayTapeBackfill.HasSessionVolume(FullSession(zeroBars: 390), ticker, earlyClose: false));

	[Fact]
	public void SessionVolume_HalfDay_IgnoresBarsAfterTheOneOClockClose()
	{
		// 2026-11-27: 210 session bars with volume, then 13:00-15:59 post-close bars at zero.
		var bars = new List<MinuteBar>();
		for (var t = new DateTime(2026, 11, 27, 9, 30, 0); t <= new DateTime(2026, 11, 27, 15, 59, 0); t = t.AddMinutes(1))
			bars.Add(new MinuteBar(new DateTimeOffset(MarketTime.EtToUtc(t), TimeSpan.Zero), 100m, 100m, 100m, 100m, t.Hour < 13 ? 1000 : 0));
		Assert.True(IntradayTapeBackfill.HasSessionVolume(bars, "SPY", earlyClose: true));
	}

	[Fact]
	public void LooksComplete_FullSessionWithoutVolume_IsNotComplete()
	{
		var dir = Path.Combine(Path.GetTempPath(), $"IntradayTapeBackfillTests_{Guid.NewGuid():N}", "SPY");
		try
		{
			var good = Path.Combine(dir, "2026-10-20.csv");
			IntradayTapeBackfill.WriteIntradayCsv(good, FullSession(zeroBars: 0));
			Assert.True(IntradayTapeBackfill.LooksComplete(good));

			IntradayTapeBackfill.WriteIntradayCsv(good, FullSession(zeroBars: 383));
			Assert.False(IntradayTapeBackfill.LooksComplete(good));
		}
		finally
		{
			Directory.Delete(Path.GetDirectoryName(dir)!, recursive: true);
		}
	}

	[Fact]
	public void Audit_UnsealedCompleteLookingFile_IsPartialAndStaysUnsealed()
	{
		// A live capture through 15:59 passes LooksComplete but was never pulled from the deep-history source: the audit must
		// leave it for the backfill to merge and seal, not seal it as the day's tape.
		var dir = Path.Combine(Path.GetTempPath(), $"IntradayTapeBackfillTests_{Guid.NewGuid():N}", "SPY");
		try
		{
			IntradayTapeBackfill.WriteIntradayCsv(Path.Combine(dir, "2026-10-20.csv"), FullSession(zeroBars: 0));
			Assert.True(IntradayTapeBackfill.LooksComplete(Path.Combine(dir, "2026-10-20.csv")));

			var audit = IntradayTapeBackfill.AuditIntradayDir(dir, new DateTime(2026, 10, 20), new DateTime(2026, 10, 21));

			Assert.Equal(new[] { new DateTime(2026, 10, 20) }, audit.Partial);
			Assert.Empty(audit.Complete);
			Assert.Empty(IntradayTapeBackfill.LoadSealedManifest(Path.Combine(dir, "sealed.json")));
		}
		finally
		{
			Directory.Delete(Path.GetDirectoryName(dir)!, recursive: true);
		}
	}

	[Fact]
	public void Audit_SealedFile_IsComplete()
	{
		var dir = Path.Combine(Path.GetTempPath(), $"IntradayTapeBackfillTests_{Guid.NewGuid():N}", "SPY");
		try
		{
			IntradayTapeBackfill.WriteIntradayCsv(Path.Combine(dir, "2026-10-20.csv"), FullSession(zeroBars: 0));
			IntradayTapeBackfill.SaveSealedManifest(Path.Combine(dir, "sealed.json"), new HashSet<DateTime> { new(2026, 10, 20) });

			var audit = IntradayTapeBackfill.AuditIntradayDir(dir, new DateTime(2026, 10, 20), new DateTime(2026, 10, 21));

			Assert.Equal(new[] { new DateTime(2026, 10, 20) }, audit.Complete);
			Assert.Empty(audit.Partial);
		}
		finally
		{
			Directory.Delete(Path.GetDirectoryName(dir)!, recursive: true);
		}
	}
}
