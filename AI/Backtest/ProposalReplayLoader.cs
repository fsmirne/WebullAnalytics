using System.Globalization;
using System.Text.Json;

namespace WebullAnalytics.AI.Backtest;

/// <summary>One open the backtest books in place of its opener: a live-recorded proposal (<see cref="ProposalReplayLoader"/>) or a
/// prior backtest's open (<see cref="FillsReplayLoader"/>). For a live proposal, leg <c>PricePerShare</c> is the recorded vendor-quote
/// mid with the executor's per-order tick rounding re-applied, i.e. the limit price the order would have been submitted (and assumed
/// filled) at — <c>ExecutionPricePerShare</c> is set to the same value so the backtest's <c>--pricing</c> mode cannot re-price the entry.
/// <para><see cref="Qty"/> null = a candidate for the day's live pick, sized from the book it opens into by the opener's sizing rule on
/// <see cref="CapitalAtRiskPerContract"/> (its recorded qty was sized from the real account, a different amount of money than the book's).
/// A day books at most one candidate per <see cref="Entry"/>: the first the book can size, as the live watch places the first top pick its
/// account can size. Set = book exactly that many contracts (a prior backtest's open; every one books). <c>--lots N</c> overrides both.</para>
/// <para><see cref="Entry"/> is what places at most one trade a day live: the scored opener's top pick (<see cref="OpenerEntry"/>), or one
/// cascade setup — each setup, and each neutral side, trades once a day on its own (<see cref="Open.Cascade.CascadeOpener"/>).</para></summary>
internal sealed record ProposalReplayOpen(DateTime OpenEt, string Ticker, OpenStructureKind StructureKind, int? Qty, IReadOnlyList<ProposalLeg> Legs, decimal Spot, decimal? RawScore, decimal? FinalScore, decimal? RepIv = null, bool ApplySlippage = false, decimal? CapitalAtRiskPerContract = null, string Entry = ProposalReplayOpen.OpenerEntry)
{
	/// <summary>The <see cref="Entry"/> of a scored-opener pick.</summary>
	public const string OpenerEntry = "opener";

	/// <summary>The <see cref="Entry"/> of a record: its cascade setup (and neutral side) when its rationale names one, else the scored opener.</summary>
	public static string EntryOf(string? rationale) =>
		Open.Cascade.CascadeRationale.Parse(rationale) is { } c ? (c.Side == null ? $"cascade:{c.Setup}" : $"cascade:{c.Setup}:{c.Side}") : OpenerEntry;
}

/// <summary>
/// Reads an <c>ai-proposals.&lt;TICKER&gt;.&lt;strategy&gt;.jsonl</c> log and returns, per trading day, the live opener's picks in time
/// order: each watch tick's top-ranked <c>type=open</c> record (rank 1) at/after 09:30 ET, written by `wa ai watch` (a `wa ai scan` record
/// is a manual look, never an auto-placed order), inside the strategy's entry window (watch submits nothing outside it —
/// <see cref="OpenerConfig.IsWithinEntryWindow"/>; checked directly so records logged before watch marked out-of-window
/// proposals informational are judged correctly), and not informational (below <c>minScoreToOpen</c>). Whether the real
/// account could size a pick (cash-reserve-blocked, 0 contracts) does not matter: the opener picks before it sizes. The replay
/// sizes each pick from its own book (<see cref="ProposalReplayOpen.Qty"/> null) and books the first it can size — so the day's
/// first pick, unless that book cannot afford it, in which case the next tick's pick, as the live watch would have placed it — per entry
/// (<see cref="ProposalReplayOpen.Entry"/>): the scored opener and each cascade setup place their own trade of the day.
/// The backtest opener does the same: an unaffordable top pick is skipped and the next minute's considered. Entry prices come from the
/// stored <c>diagnostic.probe.legQuotes</c> bid/ask mids — the same numbers the scorer priced the fill from —
/// with <see cref="OptionPriceRounding"/> applied per order group exactly as <c>OpenerAutoExecutor</c> rounds
/// its submit limit. A pick that cannot be replayed (missing leg quotes, unknown structure, no capital at risk)
/// yields a warning and ends that day's picks of its entry there — falling through to a later pick would replay a trade the
/// live executor would not have reached.
/// </summary>
internal static class ProposalReplayLoader
{
	private static readonly TimeSpan MarketOpen = new(9, 30, 0);
	private static readonly TimeSpan MarketClose = new(16, 0, 0);

	public static (IReadOnlyList<ProposalReplayOpen> Opens, IReadOnlyList<string> Warnings) Load(string path, DateTime since, DateTime until, OpenerConfig opener)
	{
		var opens = new List<ProposalReplayOpen>();
		var warnings = new List<string>();
		var closed = new HashSet<(DateTime Date, string Entry)>();
		// One pick per entry per decision instant: a pre-boundary watch could tick twice inside one wall-clock minute (2026-11-18 12:20:06 and
		// 12:20:58), and both of those records decided at the same instant; the first is the one the executor saw.
		var decided = new HashSet<(DateTime Instant, string Entry)>();
		var file = Path.GetFileName(path);
		var lineNo = 0;

		foreach (var line in WebullAnalytics.IO.SharedFileReader.ReadLines(path))
		{
			lineNo++;
			if (string.IsNullOrWhiteSpace(line)) continue;

			JsonDocument doc;
			try { doc = JsonDocument.Parse(line); }
			catch (JsonException) { warnings.Add($"{file}:{lineNo}: unparseable JSON — skipped"); continue; }

			using (doc)
			{
				var root = doc.RootElement;
				if (!string.Equals(Str(root, "type") ?? "open", "open", StringComparison.OrdinalIgnoreCase)) continue;

				var tsEt = ParseEasternTs(Str(root, "ts"));
				// The pick books at its decision instant, the instant the backtest decides it at.
				var openEt = tsEt is { } written ? LiveRecordClock.DecisionInstant(root, written) : (DateTime?)null;
				if (openEt == null || openEt.Value.Date < since.Date || openEt.Value.Date > until.Date) continue;
				if (openEt.Value.TimeOfDay <= MarketOpen || openEt.Value.TimeOfDay > MarketClose) continue;   // decision instants run 09:31..16:00
				if (string.Equals(Str(root, "mode"), "scan", StringComparison.OrdinalIgnoreCase)) continue;
				// A tick's lower-ranked records: the executor places only the top pick of a tick.
				if (Dec(root, "rank") is { } rank && rank != 1m) continue;
				if (!opener.IsWithinEntryWindow(openEt.Value.TimeOfDay)) continue;

				// The opener's score gate. `informational` is authoritative on records new enough to carry it; the
				// score-vs-gate comparison covers older logs (exact for an unchanged config).
				if (root.TryGetProperty("informational", out var inf) ? inf.ValueKind == JsonValueKind.True : (Dec(root, "finalScore") ?? 0m) < opener.MinScoreToOpen) continue;

				var entry = ProposalReplayOpen.EntryOf(Str(root, "rationale"));
				if (closed.Contains((openEt.Value.Date, entry)) || !decided.Add((openEt.Value, entry))) continue;
				if (Build(root, openEt.Value, entry, $"{file}:{lineNo}", warnings) is { } open)
					opens.Add(open);
				else
					closed.Add((openEt.Value.Date, entry));
			}
		}
		return (opens, warnings);
	}

	/// <summary>The replay open for a day's chosen record, or null with a warning when it cannot be replayed (unknown structure, no capital at
	/// risk to size it by, no legs, a leg without a stored quote) — never a fall-through to another record, which would replay a trade the live
	/// opener never picked.</summary>
	private static ProposalReplayOpen? Build(JsonElement root, DateTime openEt, string entry, string where, List<string> warnings)
	{
		var structureName = Str(root, "structure");
		if (!Enum.TryParse<OpenStructureKind>(structureName, ignoreCase: true, out var kind))
		{
			warnings.Add($"{where}: unknown structure '{structureName}' — {openEt:yyyy-MM-dd} replays no {entry} pick from here on");
			return null;
		}
		if (Dec(root, "capitalAtRisk") is not { } capitalAtRisk)
		{
			warnings.Add($"{where}: record has no capitalAtRisk to size it by — {openEt:yyyy-MM-dd} replays no {entry} pick from here on");
			return null;
		}

		var legQuotes = new Dictionary<string, (decimal? Bid, decimal? Ask)>(StringComparer.OrdinalIgnoreCase);
		if (root.TryGetProperty("diagnostic", out var diag) && diag.ValueKind == JsonValueKind.Object && diag.TryGetProperty("probe", out var probe) && probe.ValueKind == JsonValueKind.Object && probe.TryGetProperty("legQuotes", out var lq) && lq.ValueKind == JsonValueKind.Array)
			foreach (var q in lq.EnumerateArray())
				if (Str(q, "symbol") is string sym)
					legQuotes[sym] = (Dec(q, "bid"), Dec(q, "ask"));

		if (!root.TryGetProperty("legs", out var legsEl) || legsEl.ValueKind != JsonValueKind.Array)
		{
			warnings.Add($"{where}: record has no legs — {openEt:yyyy-MM-dd} replays no {entry} pick from here on");
			return null;
		}

		var legs = new List<ProposalLeg>();
		string? unpriced = null;
		foreach (var l in legsEl.EnumerateArray())
		{
			var symbol = Str(l, "symbol");
			var action = Str(l, "action");
			if (symbol == null || action == null) { unpriced = "leg missing symbol/action"; break; }
			if (!legQuotes.TryGetValue(symbol, out var quote) || (quote.Bid ?? quote.Ask) == null) { unpriced = $"no stored quote for leg {symbol}"; break; }
			var mid = quote.Bid.HasValue && quote.Ask.HasValue ? (quote.Bid.Value + quote.Ask.Value) / 2m : (quote.Bid ?? quote.Ask)!.Value;
			// One contract per leg: the book sizes the pick, so the record's per-leg qty (scaled to the real account's size) does not apply.
			legs.Add(new ProposalLeg(action, symbol, 1, mid, mid));
		}
		if (unpriced != null || legs.Count == 0)
		{
			warnings.Add($"{where}: {unpriced ?? "record has no legs"} — {openEt:yyyy-MM-dd} replays no {entry} pick from here on");
			return null;
		}

		var ticker = Str(root, "ticker") ?? ParsingHelpers.ParseOptionSymbol(legs[0].Symbol)?.Root ?? "";
		RoundGroupsToTick(legs, kind, ticker);
		var spot = root.TryGetProperty("diagnostic", out var d2) && d2.ValueKind == JsonValueKind.Object ? Dec(d2, "spotAtEvaluation") ?? 0m : 0m;
		return new ProposalReplayOpen(openEt, ticker, kind, Qty: null, legs, spot, Dec(root, "rawScore"), Dec(root, "finalScore"), CapitalAtRiskPerContract: capitalAtRisk, Entry: entry);
	}

	/// <summary>Re-applies the executor's submit rounding: per order group (see <see cref="StructureOrderSplit"/>),
	/// the signed net of the leg mids is rounded to the exchange tick, and the (at most half-tick) delta is
	/// absorbed into the group's highest-priced leg so the leg-fill sum equals the submitted combo limit exactly.</summary>
	private static void RoundGroupsToTick(List<ProposalLeg> legs, OpenStructureKind kind, string ticker)
	{
		foreach (var (_, groupLegs) in StructureOrderSplit.Split(kind, legs))
		{
			decimal rawNet = 0m;
			foreach (var l in groupLegs) rawNet += string.Equals(l.Action, "buy", StringComparison.OrdinalIgnoreCase) ? -l.PricePerShare!.Value : l.PricePerShare!.Value;
			var limitAbs = OptionPriceRounding.RoundToTick(Math.Abs(rawNet), groupLegs.Count, ticker);
			var delta = (rawNet >= 0m ? limitAbs : -limitAbs) - rawNet;
			if (delta == 0m) continue;
			var target = groupLegs.OrderByDescending(l => l.PricePerShare!.Value).First();
			var dp = string.Equals(target.Action, "buy", StringComparison.OrdinalIgnoreCase) ? -delta : delta;
			var adjusted = Math.Max(0m, target.PricePerShare!.Value + dp);
			legs[legs.IndexOf(target)] = target with { PricePerShare = adjusted, ExecutionPricePerShare = adjusted };
		}
	}

	/// <summary>The sink stamps <c>ts</c> with <c>DateTime.Now.ToString("o")</c>, which carries the machine's
	/// UTC offset — convert to ET wall clock to match the simulator's convention.</summary>
	private static DateTime? ParseEasternTs(string? ts)
	{
		if (string.IsNullOrWhiteSpace(ts)) return null;
		return DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto) ? MarketTime.ToEt(dto).DateTime : null;
	}

	private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
	private static decimal? Dec(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
}
