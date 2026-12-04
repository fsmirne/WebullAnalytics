using WebullAnalytics.AI;
using Xunit;

namespace WebullAnalytics.Tests.AI.Open;

/// <summary>The opener's sizing rule, shared by the opener and the backtest's proposal replay (a live pick sized from the replaying book).</summary>
public class OpenSizingTests
{
	private static readonly OpenerConfig Cfg = new() { MaxQtyPerProposal = 500, MaxRiskPctPerProposal = 0.20m, MaxDollarRiskPerProposal = 100_000m };

	[Fact]
	public void SizesToTheTighterOfFreeCashAndTheRiskBudget()
	{
		// $10k account, 20% risk budget = $2,000 → 2 contracts at $894 each; free cash ($9,000) would allow 10.
		Assert.Equal((2, (string?)null), OpenCandidateEvaluator.SizeQty(894m, freeCash: 9_000m, accountValue: 10_000m, Cfg));
		// Free cash binds when it is the smaller cap: $1,500 free → 1 contract.
		Assert.Equal(1, OpenCandidateEvaluator.SizeQty(894m, freeCash: 1_500m, accountValue: 10_000m, Cfg).Qty);
	}

	[Fact]
	public void ZeroContractsCarriesTheBindingReason()
	{
		var (qty, reason) = OpenCandidateEvaluator.SizeQty(894m, freeCash: 9_000m, accountValue: 4_000m, Cfg);   // 20% of $4,000 = $800 < $894
		Assert.Equal(0, qty);
		Assert.Equal("risk budget $800 (20% of $4000) below $894 per contract", reason?.Replace(" %", "%"));

		var (cashQty, cashReason) = OpenCandidateEvaluator.SizeQty(894m, freeCash: 500m, accountValue: 50_000m, Cfg);
		Assert.Equal(0, cashQty);
		Assert.Equal("free $500, requires $894 per contract", cashReason);
	}

	[Fact]
	public void SizingScalarShrinksButNeverZeroesAnAllowedLot()
	{
		Assert.Equal(7, OpenCandidateEvaluator.SizeQty(100m, freeCash: 100_000m, accountValue: 5_000m, Cfg, sizingScalar: 0.75m).Qty);   // 10 → 7
		Assert.Equal(1, OpenCandidateEvaluator.SizeQty(900m, freeCash: 100_000m, accountValue: 5_000m, Cfg, sizingScalar: 0.5m).Qty);    // 1 → floored at 1
	}
}
