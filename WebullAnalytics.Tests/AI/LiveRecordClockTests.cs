using System.Text.Json;
using WebullAnalytics.AI;
using Xunit;

namespace WebullAnalytics.Tests.AI;

public class LiveRecordClockTests
{
	private static DateTime Decide(string json, DateTime tsEt)
	{
		using var doc = JsonDocument.Parse(json);
		return LiveRecordClock.DecisionInstant(doc.RootElement, tsEt);
	}

	[Fact]
	public void ARecordDecidesAtItsAsOf_NotWhenItWasWritten()
	{
		var asOf = LiveRecordClock.Format(new DateTime(2026, 12, 11, 9, 31, 0));   // unspecified kind = ET (the backtest's clock)
		Assert.Equal("2026-12-11T09:31:00.0000000-05:00", asOf);
		Assert.Equal(new DateTime(2026, 12, 11, 9, 31, 0), Decide($"{{\"asOf\":\"{asOf}\"}}", new DateTime(2026, 12, 11, 9, 31, 9)));
	}

	[Fact]
	public void ARecordWithoutAsOf_IsInferredFromTheBuildThatWroteIt()
	{
		// 2026-12-08 09:31:07: a boundary-aligned build decided at 09:31 on the closed 09:30 bar.
		Assert.Equal(new DateTime(2026, 12, 8, 9, 31, 0), Decide("{}", new DateTime(2026, 12, 8, 9, 31, 7)));
		// 2026-12-04 09:30:41: an earlier build decided partway through 09:30 on the forming bar; the nearest decision instant is 09:31.
		Assert.Equal(new DateTime(2026, 12, 4, 9, 31, 0), Decide("{}", new DateTime(2026, 12, 4, 9, 30, 41)));
	}
}
