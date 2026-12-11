using WebullAnalytics.Pricing;
using Xunit;

namespace WebullAnalytics.Tests.Pricing;

public class DividendProjectionTests
{
	/// <summary>SPY's actual ex-dates through 2026-09-18 (06-18 is Thursday because 06-19 was Juneteenth).</summary>
	private static readonly IReadOnlyList<DividendEvent> SpyActuals =
	[
		new(new DateTime(2025, 9, 19), 1.831m), new(new DateTime(2025, 12, 19), 1.993m), new(new DateTime(2026, 3, 20), 1.797m),
		new(new DateTime(2026, 6, 18), 1.904m), new(new DateTime(2026, 9, 18), 1.889m),
	];

	[Fact]
	public void AfterTheLastActual_TheNextExDateIsProjectedAtTheMedianGap_AtTheLastAmount()
	{
		var schedule = DividendProjection.WithProjection(SpyActuals);

		Assert.Equal(SpyActuals.Count + DividendProjection.ProjectedPayments, schedule.Count);
		Assert.Equal(SpyActuals, schedule.Take(SpyActuals.Count));
		var next = schedule.First(d => d.ExDate > new DateTime(2026, 12, 10));
		Assert.Equal(new DateTime(2026, 12, 18), next.ExDate);   // 09-18 + 91 days: the third Friday SPY goes ex on
		Assert.Equal(1.889m, next.Amount);
	}

	[Fact]
	public void AProjectionOnAClosedDay_MovesBackToThePreviousSession()
	{
		// One known ex-date projects a quarter apart: 2026-09-25 + 91 = 2026-12-25, Christmas, so the ex-date is Thursday 12-24.
		var schedule = DividendProjection.WithProjection([new DividendEvent(new DateTime(2026, 9, 25), 1m)]);
		Assert.Equal(new DateTime(2026, 12, 24), schedule[1].ExDate);
	}

	[Fact]
	public void NoHistory_ProjectsNothing() => Assert.Empty(DividendProjection.WithProjection([]));
}
