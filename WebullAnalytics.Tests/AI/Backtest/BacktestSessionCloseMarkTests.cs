using WebullAnalytics.AI.Backtest;
using Xunit;

namespace WebullAnalytics.Tests.AI.Backtest;

// Open positions are marked at the session's closing book, not at the step's first decision instant. Marking at the step valued a
// position opened at the session's first decision at its own fill: a 702C/701C diagonal opened 2026-11-25 at SPY 702.63 (close 716.70)
// carried a window-end unrealized of only −$18.90 (fees), and every day's equity point missed that day's move.
public class BacktestSessionCloseMarkTests
{
	[Fact]
	public void RegularSessionMarksAtTheClose() => Assert.Equal(new DateTime(2026, 11, 25, 16, 0, 0), BacktestRunner.SessionCloseEt(new DateTime(2026, 11, 25, 9, 31, 0)));

	[Fact]
	public void HalfDayMarksAtTheEarlyClose() => Assert.Equal(new DateTime(2026, 11, 27, 13, 0, 0), BacktestRunner.SessionCloseEt(new DateTime(2026, 11, 27, 9, 31, 0)));
}
