using WebullAnalytics.AI.Sources;
using Xunit;

namespace WebullAnalytics.Tests.AI.Sources;

public class OvernightSessionTests
{
	// 2026-11-22 is a Sunday; ET is UTC-5 (EST).
	private static DateTimeOffset Et(int day, int hour, int minute) => new(2026, 11, day, hour, minute, 0, TimeSpan.FromHours(-5));

	[Theory]
	[InlineData(22, 20, 0, true)]   // overnight open
	[InlineData(22, 23, 59, true)]
	[InlineData(23, 0, 0, true)]
	[InlineData(23, 3, 59, true)]   // last overnight minute
	[InlineData(23, 4, 0, false)]   // pre-market open
	[InlineData(23, 9, 30, false)]  // RTH
	[InlineData(20, 19, 59, false)] // Friday's last post-market minute
	public void ClassifiesBarStartsByEtClock(int day, int hour, int minute, bool expected) =>
		Assert.Equal(expected, WebullIntradayBars.IsOvernightSession(Et(day, hour, minute)));

	[Fact]
	public void UsesEtNotTheInstantsOwnOffset() =>
		Assert.True(WebullIntradayBars.IsOvernightSession(new DateTimeOffset(2026, 11, 23, 2, 0, 0, TimeSpan.Zero))); // 21:00 ET Sunday

	[Fact]
	public void TapeGroupingDropsOvernightBarsAndKeepsThePrePostMarketDay()
	{
		static MinuteBar Bar(DateTimeOffset ts) => new(ts, 1m, 1m, 1m, 1m, 1);
		var bars = new[] { Bar(Et(22, 21, 0)), Bar(Et(23, 3, 59)), Bar(Et(23, 4, 0)), Bar(Et(23, 9, 30)), Bar(Et(23, 19, 59)), Bar(Et(23, 20, 0)), Bar(Et(23, 23, 0)) };
		var byDate = WebullIntradayBars.GroupTapeBarsByNyDate(bars);
		var day = Assert.Single(byDate);
		Assert.Equal(new DateTime(2026, 11, 23), day.Key);
		Assert.Equal(new[] { Et(23, 4, 0), Et(23, 9, 30), Et(23, 19, 59) }, day.Value.Select(b => b.Timestamp));
	}

	[Fact]
	public void OvernightVwap_VolumeWeightsTheLastFiveMinutesOfOvernightBars()
	{
		var bars = new[]
		{
			new MinuteBar(Et(22, 23, 54), 9m, 9m, 9m, 9m, 1000),      // outside the window
			new MinuteBar(Et(22, 23, 55), 10m, 10m, 10m, 10m, 100),
			new MinuteBar(Et(22, 23, 57), 12m, 12m, 12m, 12m, 300),   // 23:56 had no trades: no bar
			new MinuteBar(Et(22, 23, 59), 11m, 13m, 11m, 12m, 0),     // no reported volume: the window is a TWAP of typical prices
		};
		var spot = WebullIntradayBars.OvernightVwap(bars);
		Assert.NotNull(spot);
		Assert.Equal(Math.Round((10m + 12m + 12m) / 3m, 2), spot!.Value.Price);
		Assert.Equal(Et(22, 23, 55), spot.Value.From);
		Assert.Equal(Et(22, 23, 59), spot.Value.Through);

		var traded = bars[1..3];
		Assert.Equal(Math.Round((10m * 100 + 12m * 300) / 400m, 2), WebullIntradayBars.OvernightVwap(traded)!.Value.Price);
	}

	[Fact]
	public void OvernightVwap_SkipsPostMarketBarsInTheWindow()
	{
		var bars = new[] { new MinuteBar(Et(23, 19, 58), 50m, 50m, 50m, 50m, 1000), new MinuteBar(Et(23, 20, 1), 10m, 10m, 10m, 10m, 100) }; // a 20:00-era overnight open
		Assert.Equal(10m, WebullIntradayBars.OvernightVwap(bars)!.Value.Price);
	}

	[Fact]
	public void OvernightVwap_IsNullWhenTheLatestBarIsNotOvernight()
	{
		Assert.Null(WebullIntradayBars.OvernightVwap([new MinuteBar(Et(23, 7, 44), 10m, 10m, 10m, 10m, 100)]));  // pre-market
		Assert.Null(WebullIntradayBars.OvernightVwap([new MinuteBar(Et(20, 19, 59), 10m, 10m, 10m, 10m, 100)])); // Friday night: post-market is the latest
		Assert.Null(WebullIntradayBars.OvernightVwap([]));
	}
}
