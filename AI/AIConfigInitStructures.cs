using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using WebullAnalytics.Pricing;

namespace WebullAnalytics.AI;

/// <summary>One <c>--structures</c> entry: the structure key and the side it was given (null = keep the default).</summary>
internal sealed record InitStructure(string Key, string? Side);

/// <summary>Live chain read once by <c>wa ai config init &lt;TICKER&gt;</c>: spot, the listed strike increment,
/// and every contract (parsed symbol + quote) inside the bootstrap window. Expiries are snapped to the day
/// they actually trade (holiday Fridays → the prior session), matching the opener's enumerator.</summary>
internal sealed record InitChain(decimal? Spot, decimal StrikeStep, IReadOnlyList<(OptionParsed P, OptionContractQuote Q)> Contracts)
{
	public IReadOnlyList<DateTime> Expiries { get; } = Contracts.Select(c => MarketCalendar.PreviousOpenOnOrBefore(c.P.ExpiryDate)).Distinct().OrderBy(d => d).ToList();
}

/// <summary>Builds the <c>opener.structures</c> block of a scaffolded strategy layer: the chosen structures
/// enabled with chain-derived values, every other structure <c>enabled: false</c>. Only the ticker-dependent
/// knobs are derived — delta bands and other structure settings come from the code defaults, which are already
/// moneyness-relative and so transfer across tickers:
/// <list type="bullet">
/// <item>DTE window — a per-structure horizon, widened to the nearest listed expiry when none falls inside it.</item>
/// <item>Widths — a step count means wildly different things per ticker (2 steps = 0.3% of spot on SPY, 3.8% on
/// PBR), so widths are set as fractions of the 1σ expected move at the window's reference expiry
/// (spot × ATM IV × √T on the ticker's market clock). The dollars are converted to steps on the chain itself:
/// from each strike the enumerator measures the wing from (see <see cref="WidthAnchor"/>), outward, along that
/// expiry's listed strikes of that option type, the median per side and fraction. Dividing by one strike
/// increment instead overshoots wherever far-dated or far-OTM strikes are listed wider apart.</item>
/// <item>Iron condor body — <c>bodyWidthSteps</c> is a filter on the distance between the two delta-band
/// shorts, so it is read off the chain: the ladder-step distances the band actually produces, ±1 step.</item>
/// <item>Condor body — one-sided: the far inner short sits <c>bodyWidthSteps</c> listed strikes beyond the
/// delta-band anchor, away from spot; σ fractions counted on the chain the same way as widths.</item>
/// </list>
/// A structure that implements <see cref="ISidedStructure"/> takes a side in <c>--structures</c>
/// (<c>condor:put</c>), written to its <c>side</c> and applied to the chain reads above.
/// The σ fractions are first-principles starting points, not backtested values.</summary>
internal static class AIConfigInitStructures
{
	/// <summary>Structures a <c>--structures</c> list may name, with their derivation recipe. <c>WidthKey</c> is the
	/// structure's wing-width list; <c>Fallback*</c> are used when the chain is unavailable.</summary>
	private sealed record Template(int DteMin, int DteMax, string? WidthKey, decimal[] WidthSigmas, int[] FallbackWidths, WidthAnchor Anchor, BodyRule Body, decimal[] BodySigmas, int[] FallbackBody);

	/// <summary>How <c>bodyWidthSteps</c> is derived: not at all, from the put/call delta-band pair (iron condor),
	/// or as σ fractions measured from the one-sided delta-band anchor away from spot (condor).</summary>
	private enum BodyRule { None, DeltaBandPair, FromAnchor }

	/// <summary>The strike the enumerator measures a structure's wing from, so a width counts listed strikes from
	/// the same place: an out-of-the-money short in the <c>shortDelta</c> band (short vertical, iron condor,
	/// condor), a long in the <c>longDelta</c> band on either side of spot (long vertical), or the listed strike
	/// nearest spot (iron butterfly body). The wing runs away from spot: up for calls, down for puts.</summary>
	internal enum WidthAnchor { None, ShortBand, LongBand, Atm }
	private static readonly Dictionary<string, Template> Templates = new(StringComparer.Ordinal)
	{
		["longCallPut"] = new(21, 60, null, [], [], WidthAnchor.None, BodyRule.None, [], []),
		["longVertical"] = new(21, 60, "widthSteps", [0.25m, 0.5m, 1.0m], [2, 4, 8], WidthAnchor.LongBand, BodyRule.None, [], []),
		["shortVertical"] = new(7, 30, "widthSteps", [0.25m, 0.5m, 0.75m], [2, 4, 6], WidthAnchor.ShortBand, BodyRule.None, [], []),
		["ironCondor"] = new(7, 30, "widthSteps", [0.25m, 0.5m, 0.75m], [2, 4, 6], WidthAnchor.ShortBand, BodyRule.DeltaBandPair, [], [4, 6, 10]),
		["condor"] = new(7, 30, "widthSteps", [0.25m, 0.5m, 0.75m], [2, 4], WidthAnchor.ShortBand, BodyRule.FromAnchor, [0.25m, 0.5m, 0.75m], [2, 4]),
		["ironButterfly"] = new(7, 30, "wingSteps", [0.5m, 0.75m, 1.0m], [4, 6, 10], WidthAnchor.Atm, BodyRule.None, [], []),
	};

	/// <summary>The structures scaffolded when <c>--structures</c> is omitted: defined-risk, range-bound credit.</summary>
	public static readonly string[] DefaultStructures = { "ironCondor", "ironButterfly", "shortVertical" };

	/// <summary>Furthest DTE any of <paramref name="structures"/> starts out reaching — sizes the bootstrap fetch.</summary>
	public static int MaxDte(IEnumerable<InitStructure> structures) => structures.Select(s => Templates[s.Key].DteMax).DefaultIfEmpty(0).Max();

	/// <summary>Parses a comma-separated <c>--structures</c> value of <c>name</c> or <c>name:side</c> entries
	/// (case-insensitive) into known template keys. A side (put, call, both) is accepted only on a structure
	/// that implements <see cref="ISidedStructure"/>. Returns an error message on an unknown name, an invalid
	/// side, a side on a two-sided structure, or a structure named twice.</summary>
	public static (IReadOnlyList<InitStructure> Structures, string? Error) Parse(string? csv)
	{
		if (string.IsNullOrWhiteSpace(csv)) return (DefaultStructures.Select(k => new InitStructure(k, null)).ToList(), null);
		var known = Templates.Keys.ToDictionary(k => k, k => k, StringComparer.OrdinalIgnoreCase);
		var sided = new OpenerStructuresConfig().Sided().Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
		var result = new List<InitStructure>();
		foreach (var token in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			var parts = token.Split(':', 2, StringSplitOptions.TrimEntries);
			if (!known.TryGetValue(parts[0], out var key)) return (Array.Empty<InitStructure>(), $"--structures: no derivation for {parts[0]}. Supported: {string.Join(", ", Templates.Keys)}. Enable other structures by hand in the strategy layer.");
			if (result.Any(r => r.Key == key)) return (Array.Empty<InitStructure>(), $"--structures: {key} is named more than once.");
			string? side = null;
			if (parts.Length == 2)
			{
				side = parts[1].ToLowerInvariant();
				if (!sided.Contains(key)) return (Array.Empty<InitStructure>(), $"--structures: {key} uses both calls and puts in every candidate, so it takes no side. Sided: {string.Join(", ", Templates.Keys.Where(sided.Contains))}.");
				if (!StructureSide.IsValid(side)) return (Array.Empty<InitStructure>(), $"--structures: {key}:{parts[1]} — side must be {string.Join(", ", StructureSide.Values)}.");
			}
			result.Add(new InitStructure(key, side));
		}
		return (result, null);
	}

	/// <summary>Builds the full <c>structures</c> object (every structure the config defines) and a one-line note
	/// per enabled structure describing what was derived. <paramref name="chain"/> null = no live chain: the
	/// fallback widths are used and the DTE windows are left unsnapped.</summary>
	public static (JsonObject Structures, List<string> Notes) Build(IReadOnlyList<InitStructure> enabled, InitChain? chain, DateTime today)
	{
		var defaults = JsonSerializer.SerializeToNode(new OpenerStructuresConfig())!.AsObject();
		var structures = new JsonObject();
		var notes = new List<string>();
		foreach (var (key, _) in defaults)
		{
			if (enabled.FirstOrDefault(e => e.Key == key) is not { } entry) { structures[key] = new JsonObject { ["enabled"] = false }; continue; }
			var (node, note) = BuildOne(entry, Templates[key], defaults[key]!.DeepClone().AsObject(), chain, today);
			structures[key] = node;
			notes.Add(note);
		}
		return (structures, notes);
	}

	private static (JsonObject Node, string Note) BuildOne(InitStructure entry, Template t, JsonObject node, InitChain? chain, DateTime today)
	{
		var key = entry.Key;
		node["enabled"] = true;
		if (entry.Side != null) node["side"] = entry.Side;
		var side = node["side"]?.GetValue<string>() ?? StructureSide.Both;
		var listedDtes = chain?.Expiries.Select(e => (e - today).Days).ToList() ?? new List<int>();
		var (dteMin, dteMax) = SnapWindow(t.DteMin, t.DteMax, listedDtes);
		node["dteMin"] = dteMin;
		node["dteMax"] = dteMax;
		var note = $"{key}: DTE {dteMin}-{dteMax}{(dteMin != t.DteMin || dteMax != t.DteMax ? $" (widened from {t.DteMin}-{t.DteMax} to reach a listed expiry)" : "")}";

		var sigma = chain is { Spot: { } spot } ? ReferenceSigma(chain, spot, today, dteMin, dteMax) : null;
		if (t.WidthKey != null)
		{
			var (deltaMin, deltaMax) = AnchorBand(node, t.Anchor);
			var widths = (chain, sigma) is ({ Spot: { } sp }, { } s) ? LadderSteps(chain, sp, today, dteMin, dteMax, side, t.Anchor, deltaMin, deltaMax, s.Sigma, t.WidthSigmas) : null;
			node[t.WidthKey] = ToArray(widths ?? t.FallbackWidths);
			note += (widths, sigma) is ({ }, { } r)
				? $" · {t.WidthKey} {Format(widths)} = {Fractions(t.WidthSigmas)}σ of ${r.Sigma:0.00} (1σ to {r.Expiry:yyyy-MM-dd}, IV {r.Iv:0%}) in listed strikes from the {AnchorName(t.Anchor)}"
				: $" · {t.WidthKey} {Format(t.FallbackWidths)} (fallback — {(chain == null ? "no live chain" : "no anchor on the chain")})";
		}
		if (t.Body != BodyRule.None)
		{
			var (deltaMin, deltaMax) = AnchorBand(node, WidthAnchor.ShortBand);
			var body = (t.Body, chain, sigma) switch
			{
				(BodyRule.DeltaBandPair, { Spot: { } sp }, _) => PairBodySteps(chain, sp, today, dteMin, dteMax, deltaMin, deltaMax),
				(BodyRule.FromAnchor, { Spot: { } sp }, { } r) => LadderSteps(chain, sp, today, dteMin, dteMax, side, WidthAnchor.ShortBand, deltaMin, deltaMax, r.Sigma, t.BodySigmas),
				_ => null,
			};
			var how = t.Body == BodyRule.DeltaBandPair ? "delta-band shorts on the chain, ±1" : $"{Fractions(t.BodySigmas)}σ in listed strikes beyond the {AnchorName(WidthAnchor.ShortBand)}";
			node["bodyWidthSteps"] = ToArray(body ?? t.FallbackBody);
			note += $" · bodyWidthSteps {Format(body ?? t.FallbackBody)}{(body == null ? " (fallback)" : $" ({how})")}";
		}
		if (entry.Side != null) note += $" · side {entry.Side}";
		return (node, note);
	}

	/// <summary>Leaves the window as-is when a listed expiry falls inside it; otherwise widens the far edge out to
	/// the next listed expiry, or (none further out) the near edge in to the last one before it.</summary>
	private static (int Min, int Max) SnapWindow(int min, int max, IReadOnlyList<int> listedDtes)
	{
		if (listedDtes.Count == 0 || listedDtes.Any(d => d >= min && d <= max)) return (min, max);
		var next = listedDtes.Where(d => d > max).DefaultIfEmpty(-1).Min();
		if (next >= 0) return (min, next);
		var prior = listedDtes.Where(d => d < min && d >= 0).DefaultIfEmpty(-1).Max();
		return prior >= 0 ? (prior, max) : (min, max);
	}

	/// <summary>1σ expected move (dollars) to the listed expiry nearest the window's midpoint, from that expiry's
	/// ATM implied vol. Null when no expiry in the window has a usable ATM IV.</summary>
	private static (decimal Sigma, DateTime Expiry, decimal Iv)? ReferenceSigma(InitChain chain, decimal spot, DateTime today, int dteMin, int dteMax)
	{
		var mid = (dteMin + dteMax) / 2.0;
		foreach (var exp in chain.Expiries.Where(e => (e - today).Days >= dteMin && (e - today).Days <= dteMax).OrderBy(e => Math.Abs((e - today).Days - mid)))
		{
			if (AtmIv(chain, exp, spot) is not { } iv) continue;
			var sigma = spot * iv * (decimal)Math.Sqrt(MarketClock.CloseToClose(chain.Contracts[0].P.Root, today, exp).VarianceYears);
			return (sigma, exp, iv);
		}
		return null;
	}

	/// <summary>ATM implied vol (0-1 fraction) at the strike nearest spot on <paramref name="expiry"/>; null when none is positive.</summary>
	public static decimal? AtmIv(InitChain chain, DateTime expiry, decimal spot) => chain.Contracts
		.Where(c => MarketCalendar.PreviousOpenOnOrBefore(c.P.ExpiryDate) == expiry && c.Q.ImpliedVolatility is > 0m)
		.OrderBy(c => Math.Abs(c.P.Strike - spot))
		.Select(c => c.Q.ImpliedVolatility)
		.FirstOrDefault() is { } v ? Math.Round(v, 4) : null;

	/// <summary>The ladder-step distances between a put short and a call short both inside the short-delta band,
	/// over every listed expiry in the window, as a contiguous range widened by one step each side (spot drifts
	/// between scaffold and scan). Null when the band holds no put/call short pair.</summary>
	private static int[]? PairBodySteps(InitChain chain, decimal spot, DateTime today, int dteMin, int dteMax, decimal deltaMin, decimal deltaMax)
	{
		var bodies = new List<int>();
		foreach (var (legs, years) in ExpiriesInWindow(chain, today, dteMin, dteMax))
		{
			var ladder = legs.Select(c => c.P.Strike).Distinct().OrderBy(k => k).ToList();
			var inBand = InDeltaBand(legs, spot, years, deltaMin, deltaMax, otmOnly: true);
			foreach (var put in inBand.Where(c => c.P.CallPut == "P"))
				foreach (var call in inBand.Where(c => c.P.CallPut == "C"))
					bodies.Add(ladder.IndexOf(call.P.Strike) - ladder.IndexOf(put.P.Strike));
		}
		if (bodies.Count == 0) return null;
		var lo = Math.Max(1, bodies.Min() - 1);
		return Enumerable.Range(lo, bodies.Max() + 1 - lo + 1).ToArray();
	}

	/// <summary>Converts dollar distances (<paramref name="fractions"/> × <paramref name="sigma"/>) into listed-strike
	/// steps. For every expiry in the window and every option type <paramref name="side"/> enumerates, on that
	/// expiry's ladder of that type: from each <paramref name="anchor"/> strike, the step count to the listed strike
	/// nearest <c>anchor ± fraction × σ</c>, away from spot (up for calls, down for puts). One value per side and
	/// fraction, the median over that side's anchors, unioned across sides; a fraction whose target never clears its
	/// anchor by a full step is dropped. Null when the chain holds no anchor with a strike beyond it.</summary>
	internal static int[]? LadderSteps(InitChain chain, decimal spot, DateTime today, int dteMin, int dteMax, string side, WidthAnchor anchor, decimal deltaMin, decimal deltaMax, decimal sigma, decimal[] fractions)
	{
		var types = StructureSide.Types(side);
		var perFraction = types.ToDictionary(t => t, _ => fractions.Select(_ => new List<int>()).ToArray());
		foreach (var (legs, years) in ExpiriesInWindow(chain, today, dteMin, dteMax))
			foreach (var type in types)
			{
				var ofType = legs.Where(c => c.P.CallPut == type).ToList();
				var ladder = ofType.Select(c => c.P.Strike).Distinct().OrderBy(k => k).ToList();
				if (ladder.Count == 0) continue;
				var dir = type == "P" ? -1 : 1;
				foreach (var from in Anchors(ofType, ladder, spot, years, anchor, deltaMin, deltaMax).Select(k => ladder.IndexOf(k)))
					for (var i = 0; i < fractions.Length; i++)
					{
						var target = ladder[from] + dir * fractions[i] * sigma;
						var to = Enumerable.Range(0, ladder.Count).MinBy(j => Math.Abs(ladder[j] - target));
						var steps = (to - from) * dir;
						if (steps >= 1) perFraction[type][i].Add(steps);
					}
			}
		var result = perFraction.Values.SelectMany(f => f).Where(l => l.Count > 0).Select(Median).Distinct().OrderBy(w => w).ToArray();
		return result.Length > 0 ? result : null;
	}

	/// <summary>The strikes of one expiry and option type a width is measured from, per <see cref="WidthAnchor"/>.</summary>
	private static IEnumerable<decimal> Anchors(List<(OptionParsed P, OptionContractQuote Q)> ofType, List<decimal> ladder, decimal spot, OptionTime years, WidthAnchor anchor, decimal deltaMin, decimal deltaMax) => anchor switch
	{
		WidthAnchor.Atm => [ladder.MinBy(k => Math.Abs(k - spot))],
		WidthAnchor.ShortBand or WidthAnchor.LongBand => InDeltaBand(ofType, spot, years, deltaMin, deltaMax, otmOnly: anchor == WidthAnchor.ShortBand).Select(c => c.P.Strike).Distinct(),
		_ => [],
	};

	/// <summary>The delta band a width anchor is drawn from: the structure's <c>shortDelta</c> or <c>longDelta</c> keys (none for ATM).</summary>
	private static (decimal Min, decimal Max) AnchorBand(JsonObject node, WidthAnchor anchor) => anchor switch
	{
		WidthAnchor.ShortBand => (node["shortDeltaMin"]!.GetValue<decimal>(), node["shortDeltaMax"]!.GetValue<decimal>()),
		WidthAnchor.LongBand => (node["longDeltaMin"]!.GetValue<decimal>(), node["longDeltaMax"]!.GetValue<decimal>()),
		_ => (0m, 0m),
	};

	private static string AnchorName(WidthAnchor anchor) => anchor switch
	{
		WidthAnchor.ShortBand => "delta-band short",
		WidthAnchor.LongBand => "delta-band long",
		WidthAnchor.Atm => "ATM body",
		_ => "",
	};

	private static string Fractions(decimal[] fractions) => string.Join("/", fractions.Select(f => f.ToString("0.##", CultureInfo.InvariantCulture)));

	/// <summary>Lower median of a non-empty list.</summary>
	private static int Median(List<int> values) => values.OrderBy(v => v).ElementAt((values.Count - 1) / 2);

	/// <summary>Per listed expiry in the window that has not expired: its contracts and its time to expiry.</summary>
	private static IEnumerable<(List<(OptionParsed P, OptionContractQuote Q)> Legs, OptionTime Years)> ExpiriesInWindow(InitChain chain, DateTime today, int dteMin, int dteMax)
	{
		var now = OptionMath.ObservationInstant();
		foreach (var exp in chain.Expiries.Where(e => (e - today).Days >= dteMin && (e - today).Days <= dteMax))
		{
			var legs = chain.Contracts.Where(c => MarketCalendar.PreviousOpenOnOrBefore(c.P.ExpiryDate) == exp).ToList();
			if (legs.Count == 0) continue;
			var years = MarketClock.Between(legs[0].P.Root, now, exp.Date + OptionMath.MarketClose);
			if (!years.IsExpired) yield return (legs, years);
		}
	}

	/// <summary>The contracts whose |delta| falls in [<paramref name="deltaMin"/>, <paramref name="deltaMax"/>], each on
	/// its own chain IV as the enumerator does; <paramref name="otmOnly"/> keeps only out-of-the-money strikes.</summary>
	private static List<(OptionParsed P, OptionContractQuote Q)> InDeltaBand(IEnumerable<(OptionParsed P, OptionContractQuote Q)> legs, decimal spot, OptionTime years, decimal deltaMin, decimal deltaMax, bool otmOnly) => legs
		.Where(c => c.Q.ImpliedVolatility is > 0m && (!otmOnly || (c.P.CallPut == "P" ? c.P.Strike < spot : c.P.Strike > spot)))
		.Where(c => Math.Abs(OptionMath.Delta(spot, c.P.Strike, years, OptionMath.RiskFreeRate, c.Q.ImpliedVolatility!.Value, c.P.CallPut)) is var d && d >= deltaMin && d <= deltaMax)
		.ToList();

	private static JsonArray ToArray(IEnumerable<int> values) => new(values.Select(v => (JsonNode)v).ToArray());

	private static string Format(IEnumerable<int> values) => $"[{string.Join(", ", values)}]";
}
