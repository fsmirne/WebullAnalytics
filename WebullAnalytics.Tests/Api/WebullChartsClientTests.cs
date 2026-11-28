using WebullAnalytics.Api;
using Xunit;

namespace WebullAnalytics.Tests.Api;

public class WebullChartsClientTests
{
	// A live SPY row from charts/query (2026-11-28 probe): ts,open,close,high,low,prevClose,volume,vwap.
	private const string LiveSpyRow = "1795816740,731.06,731.25,731.27,731.01,731.00,812,728.43";

	[Fact]
	public void TryParseChartRow_LiveRow_ReadsVolumeFromColumnSix()
	{
		Assert.Equal(WebullChartsClient.ChartRowStatus.Ok, WebullChartsClient.TryParseChartRow(LiveSpyRow, out var row));
		Assert.Equal(731.06m, row.Open);
		Assert.Equal(731.25m, row.Close);
		Assert.Equal(731.27m, row.High);
		Assert.Equal(731.01m, row.Low);
		// Column 5 is the previous bar's close (731.00) — the old parser stored it as volume.
		Assert.Equal(812, row.Volume);
		Assert.Equal(728.43m, row.Last);
	}

	[Fact]
	public void ToMinuteBar_ShiftsToStartOfBar()
	{
		// Webull stamps the end of the bar; the parser normalizes to start-of-bar (see WebullBarShift).
		WebullChartsClient.TryParseChartRow(LiveSpyRow, out var row);
		Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1795816740 - 60), WebullChartsClient.ToMinuteBar(row).Timestamp);
	}

	[Theory]
	[InlineData("1795816740,731.06,731.25,731.27,731.01,812")]                          // old 6-column layout
	[InlineData("1795816740,731.06,731.25,731.27,731.01,731.00,812")]                   // a column dropped
	[InlineData("1795816740,731.06,731.25,731.27,731.01,731.00,812,728.43,1")]          // a column added
	[InlineData("1795816740,731.06,731.25,731.27,731.01,812,731.00,728.43")]            // a price in the volume column
	[InlineData("1795816740,731.06,731.25,731.27,731.01,731.00,-1,728.43")]             // negative volume
	[InlineData("notatime,731.06,731.25,731.27,731.01,731.00,812,728.43")]
	public void TryParseChartRow_LayoutChange_IsMalformed(string row) =>
		Assert.Equal(WebullChartsClient.ChartRowStatus.Malformed, WebullChartsClient.TryParseChartRow(row, out _));

	[Fact]
	public void TryParseChartRow_IndexNullVolume_IsZero()
	{
		Assert.Equal(WebullChartsClient.ChartRowStatus.Ok, WebullChartsClient.TryParseChartRow("1747837800,5125.50,5128.25,5131.00,5123.75,5125.00,null,null", out var row));
		Assert.Equal(0, row.Volume);
		Assert.Null(row.Last);
	}

	[Fact]
	public void TryParseChartRow_HighBelowClose_IsInconsistent() =>
		Assert.Equal(WebullChartsClient.ChartRowStatus.Inconsistent, WebullChartsClient.TryParseChartRow("1779806220,22.70,22.80,22.50,22.60,22.60,76,15.75", out _));

	[Fact]
	public void ParseOptionChartResponse_LastColumnIsIv()
	{
		var bars = WebullChartsClient.ParseOptionChartResponse("""[{"data": ["1779806220,22.70,22.80,23.91,22.60,22.60,76,15.75"]}]""", 1);
		Assert.Single(bars);
		Assert.Equal(76, bars[0].Volume);
		Assert.Equal(15.75m, bars[0].ImpliedVolatility);
	}

	[Fact]
	public void ParseChartsResponse_EmptyArray_ReturnsEmpty()
	{
		var bars = WebullChartsClient.ParseChartsResponse("[]", 913324359);
		Assert.Empty(bars);
	}

	[Fact]
	public void ParseChartsResponse_SingleEnvelope_ReturnsBarsOldestFirst()
	{
		const string json = """
		[
			{
				"tickerId": 913324359,
				"data": [
					"1747837920,5128.25,5129.10,5130.50,5127.80,5126.00,8500,5128.90",
					"1747837860,5126.00,5128.25,5129.00,5125.50,5126.00,9200,5127.40",
					"1747837800,5125.50,5126.00,5127.00,5124.75,5125.00,7100,5125.80"
				]
			}
		]
		""";

		var bars = WebullChartsClient.ParseChartsResponse(json, 913324359);

		Assert.Equal(3, bars.Count);
		// Oldest-first.
		Assert.True(bars[0].Timestamp < bars[1].Timestamp);
		Assert.True(bars[1].Timestamp < bars[2].Timestamp);
		Assert.Equal(5125.50m, bars[0].Open);
		Assert.Equal(5128.25m, bars[2].Open);
	}

	[Fact]
	public void ParseChartsResponse_BatchResponse_PicksMatchingTickerId()
	{
		const string json = """
		[
			{"tickerId": 913354088, "data": ["1747837800,17500,17502,17505,17498,17499,1000,17501"]},
			{"tickerId": 913324359, "data": ["1747837800,5125.50,5128.25,5131.00,5123.75,5125.00,12345,5127.10"]}
		]
		""";

		var bars = WebullChartsClient.ParseChartsResponse(json, 913324359);

		Assert.Single(bars);
		Assert.Equal(5125.50m, bars[0].Open);
	}

	[Fact]
	public void ParseChartsResponse_UnparseableJson_ReturnsEmpty()
	{
		var bars = WebullChartsClient.ParseChartsResponse("not json", 913324359);
		Assert.Empty(bars);
	}

	[Fact]
	public void ParseChartsResponse_LayoutChange_DiscardsTheWholeResponse()
	{
		// One row in the old 6-column layout means the format moved: nothing from the response may be used.
		const string json = """
		[{"tickerId": 913243251, "data": ["1795816740,731.06,731.25,731.27,731.01,731.00,812,728.43", "1795816680,730.57,731.00,731.07,730.41,1111"]}]
		""";
		Assert.Empty(WebullChartsClient.ParseChartsResponse(json, 913243251));
	}

	[Fact]
	public void ParseChartsResponse_OneBadPrint_IsDroppedNotFatal()
	{
		const string json = """
		[{"tickerId": 913243251, "data": ["1795816740,731.06,731.25,731.27,731.01,731.00,812,728.43", "1795816680,730.57,731.00,730.10,730.41,730.59,1111,728.43", "1795816620,730.50,730.59,730.59,730.42,730.40,513,728.42"]}]
		""";
		Assert.Equal(2, WebullChartsClient.ParseChartsResponse(json, 913243251).Count);
	}

	[Fact]
	public void ParseChartsResponse_MostRowsInconsistent_DiscardsTheWholeResponse()
	{
		// Prices reordered to open,high,low,close: every row fails the high/low bound, which reads as a layout change.
		const string json = """
		[{"tickerId": 913243251, "data": ["1795816740,731.06,731.27,731.01,731.25,731.00,812,728.43", "1795816680,730.57,731.07,730.41,731.00,730.59,1111,728.43"]}]
		""";
		Assert.Empty(WebullChartsClient.ParseChartsResponse(json, 913243251));
	}
}
