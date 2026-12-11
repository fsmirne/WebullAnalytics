using WebullAnalytics.AI.Backtest;
using Xunit;

namespace WebullAnalytics.Tests.AI.Backtest;

// VIX at a decision instant is the close of the last bar that closed by then. Reading the open of the bar that starts at the instant
// (the previous rule) read a print made after the decision.
public class CausalVixTests
{
	private static MinuteBar Bar(int hour, int minute, decimal open, decimal close) =>
		new(WebullAnalytics.MarketTime.EtToInstant(new DateTime(2026, 12, 10, hour, minute, 0)), open, Math.Max(open, close), Math.Min(open, close), close, 0);

	private static readonly MinuteBar[] Tape = { Bar(9, 30, 20m, 21m), Bar(9, 31, 22m, 23m) };

	private static decimal? At(int hour, int minute, int second = 0)
	{
		var cursor = 0;
		return BacktestRunner.CausalVix(Tape, ref cursor, new DateTime(2026, 12, 10, hour, minute, second), fallback: 18m);
	}

	[Fact]
	public void BeforeAnyBarHasClosed_IsThePriorClose() => Assert.Equal(18m, At(9, 30, 59));

	[Fact]
	public void AtAnInstant_IsTheCloseOfTheBarThatEndedThere_NeverTheNextBarsOpen()
	{
		Assert.Equal(21m, At(9, 31));
		Assert.Equal(21m, At(9, 31, 59));
		Assert.Equal(23m, At(9, 32));
	}
}
