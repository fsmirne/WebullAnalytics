using WebullAnalytics.AI.Output;
using Xunit;

namespace WebullAnalytics.Tests.AI.Output;

public class FormatPlaceTests
{
	[Fact]
	public void CreditDiagonalSells_DebitDiagonalBuys()
	{
		// Leg structure alone reads every diagonal as a debit (SideInferrer: buy the back month → BUY); a credit inverted diagonal is a SELL.
		const string diagonal = "sell:SPY261127C00700000:1,buy:SPY261211C00731000:1";
		Assert.Equal($"wa trade place \"{diagonal}\" --side sell --limit 5.00", ReproductionCommands.FormatPlace(diagonal, 2, 5.00m));
		Assert.Equal($"wa trade place \"{diagonal}\" --side buy --limit 1.25", ReproductionCommands.FormatPlace(diagonal, 2, -1.25m));
	}

	[Fact]
	public void SingleLegCarriesNoSide() =>
		Assert.Equal("wa trade place \"sell:SPY261211C00700000:5\" --limit 17.91", ReproductionCommands.FormatPlace("sell:SPY261211C00700000:5", 1, 17.91m));

	[Theory]
	[InlineData("sell:SPXW261201P07335000:2,buy:SPXW261201P07315000:2", 2, 2.025, "--side sell --limit 2.05")]   // the cancelled 2026-12-01 order: SPXW combos trade in $0.05
	[InlineData("buy:SPXW261201C07400000:1", 1, 3.07, "--limit 3.10")]                                        // SPXW single leg at/above $3: $0.10
	[InlineData("buy:GME261218C00025000:1", 1, 0.07, "--limit 0.07")]                                          // other roots keep the cent
	[InlineData("sell:SPY261201P00700000:2,buy:SPY261201P00698000:2", 2, 1.27, "--side sell --limit 1.27")]
	public void ACoarseTickRootsLimitIsRoundedToItsTick_OthersAreNot(string legs, int legCount, decimal net, string expectedTail) =>
		Assert.Equal($"wa trade place \"{legs}\" {expectedTail}", ReproductionCommands.FormatPlace(legs, legCount, net));
}
