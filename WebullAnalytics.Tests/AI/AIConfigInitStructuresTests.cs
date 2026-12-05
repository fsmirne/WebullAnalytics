using WebullAnalytics.AI;
using Xunit;

namespace WebullAnalytics.Tests.AI;

public class AIConfigInitStructuresTests
{
	/// <summary>Spot 100, IV 30%, one expiry ~3 weeks out: puts listed every $1 from 50 to 100, calls every $5
	/// from 100 to 150, so the two sides' ladders differ.</summary>
	private static (InitChain Chain, DateTime Today) Chain()
	{
		var today = DateTime.Today;
		var expiry = today.AddDays(21);
		while (!MarketCalendar.IsOpen(expiry)) expiry = expiry.AddDays(1);
		var contracts = new List<(OptionParsed, OptionContractQuote)>();
		for (var k = 50m; k <= 100m; k += 1m) contracts.Add(Contract(expiry, "P", k));
		for (var k = 100m; k <= 150m; k += 5m) contracts.Add(Contract(expiry, "C", k));
		return (new InitChain(100m, 1m, contracts), today);
	}

	private static (OptionParsed, OptionContractQuote) Contract(DateTime expiry, string type, decimal strike) =>
		(new OptionParsed("XYZ", expiry, type, strike), new OptionContractQuote(MatchKeys.OccSymbol("XYZ", expiry, strike, type), null, null, null, null, null, null, null, 0.30m));

	/// <summary>σ ≈ $7.2 here, so 0.5σ ≈ $3.6 beyond each anchor: 4 steps on the $1 put ladder, 1 on the $5 call ladder.</summary>
	[Theory]
	[InlineData("put", new[] { 4 })]
	[InlineData("call", new[] { 1 })]
	[InlineData("both", new[] { 1, 4 })]
	public void ShortBandStepsAreCountedOnTheSidesOwnLadder(string side, int[] expected)
	{
		var (chain, today) = Chain();
		var body = AIConfigInitStructures.LadderSteps(chain, 100m, today, 0, 60, side, AIConfigInitStructures.WidthAnchor.ShortBand, 0.15m, 0.35m, sigma: 7.2m, fractions: [0.5m]);
		Assert.Equal(expected, body);
	}

	[Fact]
	public void NullWhenNoAnchorIsInTheBand()
	{
		var (chain, today) = Chain();
		Assert.Null(AIConfigInitStructures.LadderSteps(chain, 100m, today, 0, 60, "put", AIConfigInitStructures.WidthAnchor.ShortBand, 0.60m, 0.70m, sigma: 7.2m, fractions: [0.5m]));
	}

	/// <summary>The ATM body is the listed strike nearest spot on each side's ladder (100 on both): 0.5σ ≈ $3.6 is
	/// 4 of the $1 put strikes below it and 1 of the $5 call strikes above it.</summary>
	[Fact]
	public void AtmStepsRunOutwardFromTheBodyOnEachSidesLadder()
	{
		var (chain, today) = Chain();
		Assert.Equal(new[] { 1, 4 }, AIConfigInitStructures.LadderSteps(chain, 100m, today, 0, 60, "both", AIConfigInitStructures.WidthAnchor.Atm, 0m, 0m, sigma: 7.2m, fractions: [0.5m]));
	}

	/// <summary>A long-band anchor is not limited to out-of-the-money strikes: the 0.40-0.55 put band holds the ATM
	/// put at 100, which the OTM-only short band excludes. The step count still runs away from spot.</summary>
	[Fact]
	public void LongBandStepsCountFromTheLongLeg()
	{
		var (chain, today) = Chain();
		Assert.Equal(new[] { 4 }, AIConfigInitStructures.LadderSteps(chain, 100m, today, 0, 60, "put", AIConfigInitStructures.WidthAnchor.LongBand, 0.40m, 0.55m, sigma: 7.2m, fractions: [0.5m]));
	}
}
