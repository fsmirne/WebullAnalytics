using WebullAnalytics.AI;
using Xunit;

namespace WebullAnalytics.Tests.AI.Open;

/// <summary>The <c>side</c> filter on every one-option-type opener structure: enumeration, validation, and the
/// <c>wa ai config init --structures name:side</c> parser.</summary>
public class StructureSideTests
{
	private static readonly DateTime AsOf = new(2026, 4, 20);

	/// <summary>Opener config with every structure disabled except <paramref name="key"/>, set to <paramref name="side"/>.</summary>
	private static OpenerConfig OnlyEnabled(string key, string side)
	{
		var s = new OpenerStructuresConfig
		{
			LongCalendar = new() { Enabled = false },
			DoubleCalendar = new() { Enabled = false },
			LongDiagonal = new() { Enabled = false },
			DoubleDiagonal = new() { Enabled = false },
			IronButterfly = new() { Enabled = false },
			IronCondor = new() { Enabled = false },
			Condor = new() { Enabled = false },
			ShortVertical = new() { Enabled = false },
			LongCallPut = new() { Enabled = false },
			LongVertical = new() { Enabled = false },
			DiagonalVertical = new() { Enabled = false },
			CalendarVertical = new() { Enabled = false },
			GravityFly = new() { Enabled = false },
		};
		switch (key)
		{
			case "longCalendar": s.LongCalendar = new() { Enabled = true, Side = side }; break;
			case "longDiagonal": s.LongDiagonal = new() { Enabled = true, Side = side }; break;
			case "condor": s.Condor = new() { Enabled = true, Side = side, ShortDeltaMax = 0.45m }; break;
			case "shortVertical": s.ShortVertical = new() { Enabled = true, Side = side }; break;
			case "longCallPut": s.LongCallPut = new() { Enabled = true, Side = side }; break;
			case "longVertical": s.LongVertical = new() { Enabled = true, Side = side, DteMin = 3, DteMax = 10 }; break;
			case "diagonalVertical": s.DiagonalVertical = new() { Enabled = true, Side = side }; break;
			case "calendarVertical": s.CalendarVertical = new() { Enabled = true, Side = side }; break;
			default: throw new ArgumentException(key);
		}
		return new OpenerConfig { Indicators = new() { IvDefaultPct = 0.4m, StrikeStep = 1.0m }, Structures = s };
	}

	private static List<string> OptionTypes(string key, string side) => CandidateEnumerator.Enumerate("SPY", spot: 50m, AsOf, OnlyEnabled(key, side))
		.SelectMany(sk => sk.Legs)
		.Select(l => ParsingHelpers.ParseOptionSymbol(l.Symbol)!.CallPut)
		.ToList();

	public static TheoryData<string> SidedKeys()
	{
		var data = new TheoryData<string>();
		foreach (var (key, _) in new OpenerStructuresConfig().Sided()) data.Add(key);
		return data;
	}

	[Theory]
	[MemberData(nameof(SidedKeys))]
	public void BothEnumeratesCallsAndPuts(string key)
	{
		var types = OptionTypes(key, StructureSide.Both);
		Assert.Contains("C", types);
		Assert.Contains("P", types);
	}

	[Theory]
	[MemberData(nameof(SidedKeys))]
	public void PutEnumeratesOnlyPuts(string key)
	{
		var types = OptionTypes(key, StructureSide.Put);
		Assert.NotEmpty(types);
		Assert.All(types, t => Assert.Equal("P", t));
	}

	[Theory]
	[MemberData(nameof(SidedKeys))]
	public void CallEnumeratesOnlyCalls(string key)
	{
		var types = OptionTypes(key, StructureSide.Call);
		Assert.NotEmpty(types);
		Assert.All(types, t => Assert.Equal("C", t));
	}

	[Fact]
	public void ValidationNamesTheStructureWithABadSide()
	{
		var cfg = new AIConfig { Ticker = "GME", Indicators = new IndicatorsConfig { IvDefaultPct = 0.4m, StrikeStep = 0.50m } };
		cfg.Opener.Indicators = cfg.Indicators;
		cfg.Opener.Structures.ShortVertical.Side = "Put";   // case-sensitive, as JSON values are elsewhere
		Assert.Equal("opener.structures.shortVertical.side: must be put, call, both, got 'Put'", AIConfigLoader.Validate(cfg));
	}

	[Fact]
	public void InitParsesSidesOnSidedStructures()
	{
		var (structures, error) = AIConfigInitStructures.Parse("condor:PUT, shortVertical:call,ironCondor");
		Assert.Null(error);
		Assert.Equal(new[] { new InitStructure("condor", "put"), new InitStructure("shortVertical", "call"), new InitStructure("ironCondor", null) }, structures);
	}

	[Theory]
	[InlineData("ironCondor:put", "takes no side")]
	[InlineData("condor:sideways", "side must be put, call, both")]
	[InlineData("condor,condor:put", "named more than once")]
	[InlineData("strangle", "no derivation for strangle")]
	public void InitRejectsBadEntries(string csv, string expected)
	{
		var (_, error) = AIConfigInitStructures.Parse(csv);
		Assert.Contains(expected, error);
	}
}
