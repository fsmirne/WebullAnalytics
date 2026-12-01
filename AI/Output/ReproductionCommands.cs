using System.Globalization;

namespace WebullAnalytics.AI.Output;

/// <summary>
/// Builds the copy-pasteable command lines that reproduce an open proposal: one or two
/// <c>wa trade place</c> lines (split structures — DiagonalVertical / CalendarVertical /
/// DoubleCalendar / DoubleDiagonal — emit two, since Webull rejects a single 4-leg cross-expiry
/// ticket) followed by a single <c>wa analyze trade</c> line covering the whole structure, and optionally a <c>wa analyze risk</c>
/// line for proposals whose panel does not carry the risk diagnostic itself.
///
/// <para>Shared by the live proposal panel (<see cref="OpenProposalSink"/>) and the <c>--log-level debug</c>
/// best-candidate trace in the opener, so the two render identically and can never drift. The caller
/// owns presentation (Spectre markup + ↪ lead-in for proposals; plain arrowed stderr lines for debug).</para>
/// </summary>
internal static class ReproductionCommands
{
	/// <summary>Builds the same two command lines for legs recovered outside the opener (e.g. `wa clipboard
	/// order`'s OCR path): the net limit is the caller's own (the ticket's), analyze legs use the MID keyword,
	/// and the place line can be suppressed (<paramref name="emitPlace"/> false) when the caller's validation
	/// failed — an analyze line on suspect legs is harmless, an order line is not. Renders through the same
	/// private line-builders as the proposal overload, so the two can never drift.</summary>
	public static IReadOnlyList<string> Build(IReadOnlyList<ProposalLeg> legs, decimal? netLimitPerShare, string tif, bool emitPlace = true)
	{
		var lines = new List<string>();
		if (emitPlace && netLimitPerShare.HasValue)
			lines.Add(PlaceLine(legs, netLimitPerShare.Value, string.Equals(tif, "gtc", StringComparison.OrdinalIgnoreCase) ? " --tif gtc" : ""));
		lines.Add(AnalyzeLine(legs, _ => "MID"));
		return lines;
	}


	/// <summary>The OCR path's place line: the ticket's own limit, as the broker showed it (already on the tick).</summary>
	private static string PlaceLine(IEnumerable<ProposalLeg> legs, decimal limitPerShare, string suffix = "") =>
		$"wa trade place \"{TradesArg(legs)}\" --limit {limitPerShare.ToString("F2", CultureInfo.InvariantCulture)}{suffix}";

	/// <summary>A <c>wa trade place</c> line for <paramref name="tradesArg"/> at the signed per-share net (credit positive, debit negative). A combo
	/// names its --side from that sign rather than leaving it to the leg-structure inferrer, which can't tell: an inverted diagonal or a roll is
	/// a debit or a credit depending on the prices (the inferrer reads every diagonal as a debit). A single leg's side is its own action.
	/// On a coarse-tick root (<see cref="OptionPriceRounding.CoarseTickTickers"/>) the limit is rounded to that root's tick, as the auto-executors
	/// submit it: an unrounded SPXW vertical mid (2.025, printed as --limit 2.03) was copied, placed, and cancelled by Webull, since SPXW
	/// combos trade in $0.05. Other roots keep the price to the cent.</summary>
	internal static string FormatPlace(string tradesArg, int legCount, decimal signedNetPerShare, string suffix = "")
	{
		var side = legCount > 1 ? $" --side {(signedNetPerShare >= 0m ? "sell" : "buy")}" : "";
		var limit = RootOf(tradesArg) is { } root && OptionPriceRounding.CoarseTickTickers.Contains(root)
			? OptionPriceRounding.RoundToTick(Math.Abs(signedNetPerShare), legCount, root)
			: Math.Abs(signedNetPerShare);
		return $"wa trade place \"{tradesArg}\"{side} --limit {limit.ToString("F2", CultureInfo.InvariantCulture)}{suffix}";
	}

	/// <summary>The option root of the first leg of a <c>action:SYMBOL:qty</c> list; null when it names no option.</summary>
	private static string? RootOf(string tradesArg)
	{
		var parts = tradesArg.Split(',')[0].Split(':');
		return parts.Length >= 2 ? ParsingHelpers.ParseOptionSymbol(parts[1])?.Root : null;
	}

	private static string SignedPlaceLine(IReadOnlyList<ProposalLeg> legs, decimal signedNetPerShare, string suffix = "") =>
		FormatPlace(TradesArg(legs), legs.Count, signedNetPerShare, suffix);

	private static string RiskLine(IEnumerable<ProposalLeg> legs) => $"wa analyze risk \"{TradesArg(legs)}\"";

	private static string TradesArg(IEnumerable<ProposalLeg> legs) => string.Join(",", legs.Select(l => $"{l.Action}:{l.Symbol}:{l.Qty}"));

	private static string AnalyzeLine(IEnumerable<ProposalLeg> legs, Func<ProposalLeg, string> priceOf) =>
		$"wa analyze trade \"{string.Join(",", legs.Select(l => $"{l.Action}:{l.Symbol}:{l.Qty}@{priceOf(l)}"))}\"";

	/// <param name="explicitAnalyzePrices">When true, the analyze legs are rendered at their concrete
	/// per-share prices (the debug "exactly what the scorer saw, replayable offline" path) instead of the
	/// MID/BID/ASK placeholder keywords the live panel uses (which re-fetch the current market on run).</param>
	/// <param name="includeRisk">Append a <c>wa analyze risk</c> line (live quotes) after the analyze line.</param>
	/// <param name="emitPlace">False leaves out the <c>wa trade place</c> line(s): a what-if that is not to be placed.</param>
	public static IReadOnlyList<string> Build(OpenProposal p, string suggestPricing, bool explicitAnalyzePrices = false, bool includeRisk = false, bool emitPlace = true)
	{
		var lines = new List<string>();

		if (emitPlace) lines.AddRange(PlaceLines(p, suggestPricing));

		lines.Add(AnalyzeLine(p.Legs, l => explicitAnalyzePrices && l.PricePerShare.HasValue
			? l.PricePerShare.Value.ToString("F2", CultureInfo.InvariantCulture)
			: SuggestionPricing.AnalyzeKeywordFor(l, suggestPricing)));
		if (includeRisk) lines.Add(RiskLine(p.Legs));

		return lines;
	}

	/// <summary>The <c>wa trade place</c> line(s) for <paramref name="p"/>: one per order its structure splits into.</summary>
	private static IEnumerable<string> PlaceLines(OpenProposal p, string suggestPricing)
	{
		var groups = StructureOrderSplit.Split(p.StructureKind, p.Legs);
		if (groups.Count > 1)
			return groups.Select(g => SignedPlaceLine(g.Legs, SuggestionPricing.TryGetSignedNetPerShare(g.Legs, suggestPricing) ?? 0m, $"  # {g.Label}"));
		return new[] { SignedPlaceLine(p.Legs, SuggestionPricing.TryGetSignedNetPerShare(p.Legs, suggestPricing) ?? p.DebitOrCreditPerContract / 100m) };
	}

}
