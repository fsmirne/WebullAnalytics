using System.Globalization;
using System.Text.Json;
using WebullAnalytics.AI;
using WebullAnalytics.AI.RiskDiagnostics;
using WebullAnalytics.Trading;

namespace WebullAnalytics.Analyze;

/// <summary>
/// Rehydrates a single proposal line from an <c>ai-proposals.&lt;TICKER&gt;.&lt;strategy&gt;.jsonl</c> log into the
/// inputs the analyze commands render from — legs, spot, evaluation instant, per-leg cost basis and the stored
/// <see cref="RiskDiagnostic"/>. <c>analyze risk --proposal</c> replays the stored diagnostic exactly as it
/// stood when the opener/manager emitted it; <c>analyze position|trade --proposal</c> take only the legs and
/// entry cost basis from here and re-evaluate them against the live market now.
/// Handles both <c>type=open</c> (opener) and <c>type=management</c> (manage) records; the two differ only in
/// where the leg list lives (<c>legs</c> vs <c>proposal.legs</c>).
/// </summary>
internal sealed class ProposalSnapshot
{
	internal sealed record SnapshotLeg(LegAction Action, string Symbol, int Qty, OptionParsed Parsed);

	public string Ticker { get; private init; } = "";
	public string Strategy { get; private init; } = "";
	public string StructureLabel { get; private init; } = "";
	/// <summary>When the record was emitted, ET.</summary>
	public DateTime AsOf { get; private init; }
	public decimal Spot { get; private init; }
	public IReadOnlyList<SnapshotLeg> Legs { get; private init; } = Array.Empty<SnapshotLeg>();
	public RiskDiagnostic? Diagnostic { get; private init; }
	public string SourcePath { get; private init; } = "";
	public int LineNumber { get; private init; }
	/// <summary>The record's <c>type</c> (open | management) and <c>mode</c> (watch | scan | once; null on lines that predate it).</summary>
	public string Type { get; private init; } = "open";
	public string? Mode { get; private init; }
	public int? Rank { get; private init; }
	/// <summary>How the line was chosen when it wasn't named by number, e.g. "#1 of 251 management proposals on 2026-12-03".</summary>
	public string? Selection { get; private init; }

	private IReadOnlyDictionary<string, RiskDiagnosticLegQuote> _legQuotes = new Dictionary<string, RiskDiagnosticLegQuote>(StringComparer.OrdinalIgnoreCase);

	/// <summary>Per-leg cost basis: the bid/ask mid captured at proposal time (how the opener priced the fill).
	/// Falls back to whichever side is quoted, then 0 when neither is.</summary>
	public decimal CostBasis(string symbol)
	{
		if (!_legQuotes.TryGetValue(symbol, out var q)) return 0m;
		if (q.Bid.HasValue && q.Ask.HasValue) return (q.Bid.Value + q.Ask.Value) / 2m;
		return q.Bid ?? q.Ask ?? 0m;
	}

	/// <summary>The legs as an analyze <c>&lt;spec&gt;</c> at their entry cost basis.</summary>
	public string ToSpec() => string.Join(",", Legs.Select(l => $"{(l.Action == LegAction.Buy ? "buy" : "sell")}:{l.Symbol}:{l.Qty}@{CostBasis(l.Symbol).ToString(CultureInfo.InvariantCulture)}"));

	/// <summary>The one-line "which record is this" header every --proposal consumer prints.</summary>
	public string Describe()
	{
		var what = string.Join(" ", new[] { Mode, Type, Rank is { } r ? $"rank {r}" : null }.Where(x => x != null));
		return $"{Path.GetFileName(SourcePath)} line {LineNumber}, emitted {AsOf:yyyy-MM-dd HH:mm:ss} ({what}){(Selection != null ? $", {Selection}" : "")}";
	}

	/// <summary>--proposal's format, shared by every command that takes it.</summary>
	internal const string SpecHelp = "Format: FILE[[:LINE]] or FILE@DATE[[#N]]. FILE is a path, a data/ filename (ai-proposals.SPY.0DTE.jsonl), or the TICKER.strategy shorthand (SPY.0DTE). LINE is a 1-based file line. DATE is today or YYYY-MM-DD (ET) and N the 1-based proposal of that day, negative from the end (-1 = the day's last), default 1. Bare FILE is the file's last proposal.";

	internal const string KindHelp = "With --proposal, count only proposals of this kind: open|management (record type) or watch|scan (the mode that wrote it). Applies to FILE@DATE[[#N]] and bare FILE; not to FILE:LINE, which names one record.";

	private static readonly string[] Kinds = ["open", "management", "watch", "scan"];

	/// <summary>Validates --kind against --proposal. Null when valid.</summary>
	internal static string? ValidateKind(string? proposal, string? kind)
	{
		if (kind == null) return null;
		if (proposal == null) return "--kind needs --proposal";
		if (!Kinds.Contains(kind, StringComparer.OrdinalIgnoreCase)) return $"--kind: must be open|management|watch|scan, got '{kind}'";
		if (TrySplitLine(proposal.Trim(), out _, out _)) return "--kind doesn't apply to FILE:LINE, which names one record";
		return null;
	}

	private sealed record ProposalHeader(int Line, string Type, string? Mode, DateTime DayEt);

	/// <summary>Loads and parses one proposal line. <paramref name="spec"/> is <see cref="SpecHelp"/>'s format; <paramref name="kind"/>
	/// (open | management | watch | scan) narrows which proposals FILE@DATE#N and bare FILE count. Returns a clean error string
	/// (never throws) so callers can surface it and exit.</summary>
	public static (ProposalSnapshot? Snapshot, string? Error) TryLoad(string spec, string? kind = null)
	{
		if (string.IsNullOrWhiteSpace(spec)) return (null, "--proposal: empty spec");
		var raw = spec.Trim();

		var file = raw;
		var lineNumber = -1;
		DateTime? day = null;
		var nth = 1;
		if (TrySplitLine(raw, out var lineFile, out var parsedLine)) { file = lineFile; lineNumber = parsedLine; }
		else if (TrySplitDay(raw, out var dayFile, out var selector))
		{
			if (ParseDaySelector(selector) is not { } parsed) return (null, $"--proposal: '@{selector}' is not DATE[#N] (DATE today or YYYY-MM-DD, N a nonzero integer)");
			(file, day, nth) = (dayFile, parsed.Day, parsed.Nth);
		}

		var resolved = ResolveFile(file);
		if (resolved == null)
			return (null, $"--proposal: no proposal file found for '{file}'. Pass a path, a data/ filename (ai-proposals.SPY.0DTE.jsonl), or the TICKER.strategy shorthand (SPY.0DTE).");

		string[] lines;
		try { lines = WebullAnalytics.IO.SharedFileReader.ReadAllLines(resolved); }
		catch (Exception ex) { return (null, $"--proposal: failed to read '{resolved}': {ex.Message}"); }

		int chosenLine;
		string? selection = null;
		if (lineNumber > 0)
		{
			if (lineNumber > lines.Length) return (null, $"--proposal: line {lineNumber} is out of range ({resolved} has {lines.Length} lines)");
			chosenLine = lineNumber;
		}
		else
		{
			// watch interleaves type:"tick" heartbeats and type:"autoexec" outcomes, so only open/management records count. A line the
			// watch is still writing doesn't parse and is skipped, so a running watch yields its last complete proposal.
			var kindLabel = kind != null ? $"{kind.ToLowerInvariant()} " : "";
			var matches = ReadHeaders(lines).Where(h => MatchesKind(h, kind) && (day == null || h.DayEt == day)).ToList();
			if (day == null)
			{
				if (matches.Count == 0) return (null, $"--proposal: '{resolved}' has no {kindLabel}proposal lines");
				chosenLine = matches[^1].Line;
				if (kind != null) selection = $"last {kindLabel}proposal";
			}
			else
			{
				if (matches.Count == 0) return (null, $"--proposal: no {kindLabel}proposals on {day:yyyy-MM-dd} in {Path.GetFileName(resolved)}");
				var index = nth > 0 ? nth - 1 : matches.Count + nth;
				if (index < 0 || index >= matches.Count) return (null, $"--proposal: #{nth} is out of range: {matches.Count} {kindLabel}proposal(s) on {day:yyyy-MM-dd} in {Path.GetFileName(resolved)}");
				chosenLine = matches[index].Line;
				selection = $"#{index + 1} of {matches.Count} {kindLabel}proposals on {day:yyyy-MM-dd}";
			}
		}

		var lineText = lines[chosenLine - 1];
		if (string.IsNullOrWhiteSpace(lineText)) return (null, $"--proposal: line {chosenLine} of '{resolved}' is empty");

		try { return (Parse(lineText, resolved, chosenLine, selection), null); }
		catch (Exception ex) { return (null, $"--proposal: line {chosenLine} of '{resolved}' is not a valid proposal: {ex.Message}"); }
	}

	/// <summary>Splits a trailing ":LINE" only when the suffix is a positive integer, so Windows drive letters and filenames with colons stay intact.</summary>
	private static bool TrySplitLine(string raw, out string file, out int line)
	{
		(file, line) = (raw, -1);
		var colon = raw.LastIndexOf(':');
		if (colon <= 0 || !int.TryParse(raw[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) || parsed <= 0) return false;
		(file, line) = (raw[..colon], parsed);
		return true;
	}

	/// <summary>Splits "FILE@SELECTOR" at the last '@' when the selector carries no path separator or dot, so a path or filename containing '@' stays a file.</summary>
	private static bool TrySplitDay(string raw, out string file, out string selector)
	{
		(file, selector) = (raw, "");
		var at = raw.LastIndexOf('@');
		if (at <= 0 || raw[(at + 1)..].IndexOfAny(['/', '\\', '.']) >= 0) return false;
		(file, selector) = (raw[..at], raw[(at + 1)..]);
		return true;
	}

	/// <summary>Parses DATE[#N]: DATE is <c>today</c> (ET) or YYYY-MM-DD; N a nonzero integer, default 1. Null when malformed.</summary>
	internal static (DateTime Day, int Nth)? ParseDaySelector(string selector)
	{
		var hash = selector.IndexOf('#');
		var dateText = hash < 0 ? selector : selector[..hash];
		var nth = 1;
		if (hash >= 0 && (!int.TryParse(selector[(hash + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out nth) || nth == 0)) return null;
		if (dateText.Equals("today", StringComparison.OrdinalIgnoreCase)) return (MarketTime.TodayEt(), nth);
		return DateTime.TryParseExact(dateText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? (day, nth) : null;
	}

	private static bool MatchesKind(ProposalHeader h, string? kind) => kind?.ToLowerInvariant() switch
	{
		null => true,
		"open" or "management" => h.Type.Equals(kind, StringComparison.OrdinalIgnoreCase),
		_ => string.Equals(h.Mode, kind, StringComparison.OrdinalIgnoreCase),
	};

	/// <summary>The open/management records of a proposal log, in file order, with their ET day. Unparseable lines are skipped.</summary>
	private static IEnumerable<ProposalHeader> ReadHeaders(string[] lines)
	{
		for (var i = 0; i < lines.Length; i++)
			if (TryReadHeader(lines[i], i + 1) is { } h) yield return h;
	}

	private static ProposalHeader? TryReadHeader(string line, int lineNumber)
	{
		if (string.IsNullOrWhiteSpace(line)) return null;
		try
		{
			using var doc = JsonDocument.Parse(line);
			var root = doc.RootElement;
			var type = Str(root, "type") ?? "open";
			if (!type.Equals("open", StringComparison.OrdinalIgnoreCase) && !type.Equals("management", StringComparison.OrdinalIgnoreCase)) return null;
			var dayEt = DateTimeOffset.TryParse(Str(root, "ts"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var ts) ? MarketTime.ToEt(ts).Date : default;
			return new ProposalHeader(lineNumber, type.ToLowerInvariant(), Str(root, "mode")?.ToLowerInvariant(), dayEt);
		}
		catch (JsonException) { return null; }
	}

	/// <summary>True for an <c>open</c> / <c>management</c> record (or a legacy line with no <c>type</c>, which predates the field and is always an open). Unparseable lines are skipped.</summary>
	internal static bool IsProposalLine(string line) => TryReadHeader(line, 0) != null;

	private static string? ResolveFile(string file)
	{
		var candidates = new List<string> { file, Program.ResolvePath(file), Program.ResolvePath(Path.Combine("data", file)) };
		if (!file.Contains('/') && !file.Contains('\\') && !file.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
		{
			var dot = file.IndexOf('.');
			if (dot > 0 && dot < file.Length - 1)
				candidates.Add(ProposalLog.ResolvedPath(file[..dot], file[(dot + 1)..]));
		}
		return candidates.FirstOrDefault(File.Exists);
	}

	private static ProposalSnapshot Parse(string lineText, string sourcePath, int lineNumber, string? selection)
	{
		using var doc = JsonDocument.Parse(lineText);
		var root = doc.RootElement;
		var type = Str(root, "type") ?? "open";

		var legsEl = type.Equals("management", StringComparison.OrdinalIgnoreCase)
			? root.GetProperty("proposal").GetProperty("legs")
			: root.GetProperty("legs");

		var legs = new List<SnapshotLeg>();
		foreach (var l in legsEl.EnumerateArray())
		{
			var symbol = Str(l, "symbol") ?? throw new FormatException("leg is missing 'symbol'");
			var parsed = ParsingHelpers.ParseOptionSymbol(symbol) ?? throw new FormatException($"leg '{symbol}' is not an OCC option symbol");
			var action = string.Equals(Str(l, "action"), "buy", StringComparison.OrdinalIgnoreCase) ? LegAction.Buy : LegAction.Sell;
			var qty = l.TryGetProperty("qty", out var qtyEl) && qtyEl.ValueKind == JsonValueKind.Number ? qtyEl.GetInt32() : 1;
			legs.Add(new SnapshotLeg(action, symbol, qty, parsed));
		}
		if (legs.Count == 0) throw new FormatException("proposal has no legs");

		var diagnostic = root.TryGetProperty("diagnostic", out var diagEl) && diagEl.ValueKind == JsonValueKind.Object
			? ParseDiagnostic(diagEl)
			: null;

		var spot = diagnostic?.SpotAtEvaluation ?? 0m;
		var asOf = DateTimeOffset.TryParse(Str(root, "ts"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var ts) ? MarketTime.ToEt(ts).DateTime : MarketTime.NowEt();

		var structureLabel = Str(root, "structure") ?? diagnostic?.StructureLabel ?? "Unknown";

		var legQuotes = diagnostic?.Probe?.LegQuotes?.ToDictionary(q => q.Symbol, q => q, StringComparer.OrdinalIgnoreCase)
			?? new Dictionary<string, RiskDiagnosticLegQuote>(StringComparer.OrdinalIgnoreCase);

		return new ProposalSnapshot
		{
			Ticker = Str(root, "ticker") ?? legs[0].Parsed.Root,
			Strategy = Str(root, "strategy") ?? "",
			StructureLabel = structureLabel,
			AsOf = asOf,
			Spot = spot,
			Legs = legs,
			Diagnostic = diagnostic,
			SourcePath = sourcePath,
			LineNumber = lineNumber,
			Type = type.ToLowerInvariant(),
			Mode = Str(root, "mode")?.ToLowerInvariant(),
			Rank = IntN(root, "rank"),
			Selection = selection,
			_legQuotes = legQuotes,
		};
	}

	// ─── RiskDiagnostic rehydration (inverse of AnalyzePositionCommand.SerializeDiagnostic) ──────────

	private static RiskDiagnostic ParseDiagnostic(JsonElement d) => new(
		StructureLabel: Str(d, "structureLabel") ?? "",
		DirectionalBias: Str(d, "directionalBias") ?? "",
		NetDelta: Dec(d, "netDelta"),
		NetThetaPerDay: Dec(d, "netThetaPerDay"),
		NetVega: Dec(d, "netVega"),
		ShortLegDteMin: Int(d, "shortLegDteMin"),
		LongLegDteMax: Int(d, "longLegDteMax"),
		DteGapDays: Int(d, "dteGapDays"),
		LongPremiumPaid: Dec(d, "longPremiumPaid"),
		ShortPremiumReceived: Dec(d, "shortPremiumReceived"),
		NetCashPerShare: Dec(d, "netCashPerShare"),
		PremiumRatio: DecN(d, "premiumRatio"),
		SpotAtEvaluation: Dec(d, "spotAtEvaluation"),
		BreakevenDistancePct: null,
		ShortLegOtm: Bool(d, "shortLegOtm"),
		ShortLegExtrinsic: Dec(d, "shortLegExtrinsic"),
		Trend: d.TryGetProperty("trend", out var t) && t.ValueKind == JsonValueKind.Object ? ParseTrend(t) : null,
		CostBasisPerShare: DecN(d, "costBasisPerShare"),
		CurrentValuePerShare: DecN(d, "currentValuePerShare"),
		UnrealizedPnlPerShare: DecN(d, "unrealizedPnlPerShare"),
		Rules: d.TryGetProperty("rules", out var r) && r.ValueKind == JsonValueKind.Array ? ParseRules(r) : Array.Empty<RiskRuleHit>(),
		Probe: d.TryGetProperty("probe", out var p) && p.ValueKind == JsonValueKind.Object ? ParseProbe(p) : null,
		NetMidPerShare: DecN(d, "netMidPerShare"),
		TheoreticalValuePerShare: DecN(d, "theoreticalValuePerShare"),
		MarketLongPremiumPaid: DecN(d, "marketLongPremiumPaid"),
		MarketShortPremiumReceived: DecN(d, "marketShortPremiumReceived"),
		MarketNetPremiumPerShare: DecN(d, "marketNetPremiumPerShare"),
		MarketPremiumRatio: DecN(d, "marketPremiumRatio"),
		TheoreticalLongPremiumPaid: DecN(d, "theoreticalLongPremiumPaid"),
		TheoreticalShortPremiumReceived: DecN(d, "theoreticalShortPremiumReceived"),
		TheoreticalNetPremiumPerShare: DecN(d, "theoreticalNetPremiumPerShare"),
		TheoreticalPremiumRatio: DecN(d, "theoreticalPremiumRatio"),
		MarketSentimentScore: DecN(d, "marketSentimentScore"),
		MarketSentimentRating: Str(d, "marketSentimentRating"),
		MarketSentimentDelta1Week: DecN(d, "marketSentimentDelta1Week"));

	private static TrendSnapshot ParseTrend(JsonElement t) => new(
		ChangePctIntraday: DecN(t, "changePctIntraday"),
		ChangePct5Day: Dec(t, "changePct5Day"),
		ChangePct20Day: Dec(t, "changePct20Day"),
		Atr14Pct: Dec(t, "atr14Pct"),
		AsOf: t.TryGetProperty("asOf", out var a) && a.ValueKind == JsonValueKind.String && DateTime.TryParse(a.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var asOf) ? asOf : default);

	private static RiskDiagnosticProbe ParseProbe(JsonElement p)
	{
		var legQuotes = new List<RiskDiagnosticLegQuote>();
		if (p.TryGetProperty("legQuotes", out var lq) && lq.ValueKind == JsonValueKind.Array)
			foreach (var q in lq.EnumerateArray())
				legQuotes.Add(new RiskDiagnosticLegQuote(
					Label: Str(q, "label") ?? "",
					Symbol: Str(q, "symbol") ?? "",
					Bid: DecN(q, "bid"),
					Ask: DecN(q, "ask"),
					ImpliedVolatility: DecN(q, "impliedVolatility"),
					HistoricalVolatility: DecN(q, "historicalVolatility"),
					OpenInterest: LongN(q, "openInterest"),
					Volume: LongN(q, "volume")));

		RiskDiagnosticOpenerScore? opener = null;
		if (p.TryGetProperty("openerScore", out var o) && o.ValueKind == JsonValueKind.Object)
			opener = new RiskDiagnosticOpenerScore(
				Structure: Str(o, "structure") ?? "",
				Qty: Int(o, "qty"),
				DebitOrCreditPerContract: DecN(o, "debitOrCreditPerContract"),
				MaxProfitPerContract: DecN(o, "maxProfitPerContract"),
				MaxLossPerContract: DecN(o, "maxLossPerContract"),
				CapitalAtRiskPerContract: DecN(o, "capitalAtRiskPerContract"),
				ProbabilityOfProfit: DecN(o, "probabilityOfProfit"),
				ExpectedValuePerContract: DecN(o, "expectedValuePerContract"),
				DaysToTarget: IntN(o, "daysToTarget"),
				RawScore: DecN(o, "rawScore"),
				BiasAdjustedScore: DecN(o, "biasAdjustedScore"),
				Rationale: Str(o, "rationale"));

		return new RiskDiagnosticProbe(
			EnumDelta: DecN(p, "enumDelta"),
			EnumDeltaMin: DecN(p, "enumDeltaMin"),
			EnumDeltaMax: DecN(p, "enumDeltaMax"),
			EnumDeltaPass: p.TryGetProperty("enumDeltaPass", out var ep) && ep.ValueKind == JsonValueKind.True ? true : p.TryGetProperty("enumDeltaPass", out var ef) && ef.ValueKind == JsonValueKind.False ? false : (bool?)null,
			LegQuotes: legQuotes,
			OpenerScore: opener);
	}

	private static IReadOnlyList<RiskRuleHit> ParseRules(JsonElement r)
	{
		var rules = new List<RiskRuleHit>();
		foreach (var rule in r.EnumerateArray())
		{
			var inputs = new Dictionary<string, decimal>();
			if (rule.TryGetProperty("inputs", out var inp) && inp.ValueKind == JsonValueKind.Object)
				foreach (var kv in inp.EnumerateObject())
					if (kv.Value.ValueKind == JsonValueKind.Number) inputs[kv.Name] = kv.Value.GetDecimal();
			rules.Add(new RiskRuleHit(Str(rule, "id") ?? "", Str(rule, "message") ?? "", inputs));
		}
		return rules;
	}

	// ─── JsonElement accessors ──────────────────────────────────────────────────────────────────────

	private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
	private static decimal Dec(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0m;
	private static decimal? DecN(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
	private static int Int(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
	private static int? IntN(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;
	private static long? LongN(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;
	private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
