using Spectre.Console;
using Spectre.Console.Rendering;
using System.Text.Json;
using WebullAnalytics.AI.RiskDiagnostics;
using WebullAnalytics.Analyze;

namespace WebullAnalytics.AI.Output;

/// <summary>
/// Writes open proposals to JSONL and console. Every Emit writes both — the score-delta-based
/// console suppression that used to live here hid the top-ranked panel whenever its fingerprint
/// re-appeared with a similar score, which left the auto-executor's "opener auto-execute"
/// line referring to a proposal the user couldn't see on the same tick. Watch-mode dedup is
/// now exclusively the auto-executor's job (and only for live submits).
/// </summary>
internal sealed class OpenProposalSink
{
	private readonly string _path;
	private readonly string _consoleVerbosity;
	private readonly string _mode;
	private readonly string _suggestPricing;
	private readonly bool _ascii;
	private readonly string _cmdPrefix;
	private readonly string _strategy;
	private readonly string _ticker;

	public OpenProposalSink(string consoleVerbosity, string ticker, string strategy, string mode, string suggestPricing = SuggestionPricing.Mid, bool ascii = false)
	{
		_consoleVerbosity = consoleVerbosity;
		_mode = mode;
		_strategy = strategy;
		_ticker = ticker;
		_suggestPricing = SuggestionPricing.Normalize(suggestPricing);
		_ascii = ascii;
		_cmdPrefix = WebullAnalytics.IO.TextFileExporter.ReproductionLeadIn(ascii);
		_path = ProposalLog.ResolvedPath(ticker, strategy);
		Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
	}

	/// <param name="console">False logs the proposal without its console panel: a cascade trade is shown inside the cascade panel.</param>
	/// <param name="asOf">The decision instant the proposal was scored at (<see cref="EvaluationContext.Now"/>).</param>
	public void Emit(OpenProposal p, DateTime asOf, int? rank = null, bool console = true)
	{
		WriteJsonl(p, asOf, rank);
		if (console && _consoleVerbosity != "error") WriteConsole(p, rank);
	}

	/// <summary>Writes one lean <c>type:"tick"</c> heartbeat line per watch tick (JSONL only, no console — the watch's own per-tick pulse covers the terminal). Records that the loop RAN and what the
	/// opener's best pre-gate candidate scored, so a day suppressed by MinScoreToOpen is distinguishable from a dead watch after the fact (2026-08-03: watch ran all day, emitted nothing, and the log
	/// couldn't prove it). Every replay/harness consumer filters <c>type=="open"</c>, so these lines are invisible to them by construction.</summary>
	public void EmitTick(DateTime asOf, decimal? spot, int openCount, int mgmtCount, OpenProposal? topCandidate, decimal minScoreToOpen, CascadeReading? cascade = null, decimal? cascadeSpot = null) => WebullAnalytics.IO.SharedFileAppender.AppendLine(_path, SerializeTickRecord(_mode, _ticker, _strategy, asOf, spot, openCount, mgmtCount, topCandidate, minScoreToOpen, cascade, cascadeSpot));

	/// <summary>Serializes one heartbeat line. Pure (no I/O) so it's unit-testable, mirroring <see cref="SerializeRecord"/>. <paramref name="topCandidate"/> is the best-ranked candidate BEFORE the
	/// MinScoreToOpen gate — on a suppressed tick (openCount 0) its finalScore vs <paramref name="minScoreToOpen"/> is the diagnosis; null means the opener enumerated or priced nothing at all.
	/// <paramref name="cascade"/> is the cascade regime reading taken on this tick (null when the tick took none): primary regime, trigger, and every setup's score, gate state and
	/// factor points, at <paramref name="cascadeSpot"/>.</summary>
	internal static string SerializeTickRecord(string mode, string ticker, string strategy, DateTime asOf, decimal? spot, int openCount, int mgmtCount, OpenProposal? topCandidate, decimal minScoreToOpen, CascadeReading? cascade = null, decimal? cascadeSpot = null)
	{
		var record = new
		{
			type = "tick",
			ts = DateTime.Now.ToString("o"),
			asOf = LiveRecordClock.Format(asOf),   // the decision instant the record was decided at; ts is when it was written
			mode = mode,
			ticker = ticker,
			strategy = strategy,
			spot = spot,
			openCount = openCount,
			mgmtCount = mgmtCount,
			minScoreToOpen = minScoreToOpen,
			top = topCandidate is null ? null : new
			{
				structure = topCandidate.StructureKind.ToString(),
				finalScore = topCandidate.FinalScore,
				rawScore = topCandidate.RawScore,
				legs = topCandidate.Legs.Select(l => new { action = l.Action, symbol = l.Symbol, qty = l.Qty }),
			},
			cascade = cascade is null ? null : new
			{
				spot = cascadeSpot,
				primary = cascade.PrimaryRegime.ToString(),
				trigger = cascade.TriggerScore,
				setups = cascade.Setups.Values.Select(s => new
				{
					setup = s.Regime.ToString(),
					score = s.Score,
					gates = s.Complete,
					factors = s.Factors.Select(f => new { name = f.Name, points = f.Points }),
				}),
			},
		};
		return JsonSerializer.Serialize(record);
	}

	/// <summary>Writes one <c>type:"autoexec"</c> line recording what the opener auto-executor did with a proposal (JSONL only — the executor prints its own console line). Skip reasons were
	/// console-only, so a day with a gate-clearing proposal but no order could only be diagnosed from the terminal scrollback (2026-10-08). <paramref name="outcome"/> is one of
	/// <c>skipped</c> / <c>dry-run</c> / <c>placed</c> / <c>failed</c>; <paramref name="reason"/> is a stable category, <paramref name="detail"/> the free-text specifics. Joins its
	/// <c>type:"open"</c> record by fingerprint.</summary>
	public void EmitAutoExecute(OpenProposal p, string outcome, string? reason, string? detail = null, string? orderId = null) => WebullAnalytics.IO.SharedFileAppender.AppendLine(_path, SerializeAutoExecuteRecord(p, _mode, _strategy, outcome, reason, detail, orderId));

	/// <summary>Serializes one auto-execute outcome line. Pure (no I/O) so it's unit-testable, mirroring <see cref="SerializeRecord"/>.</summary>
	internal static string SerializeAutoExecuteRecord(OpenProposal p, string mode, string strategy, string outcome, string? reason, string? detail, string? orderId)
	{
		var record = new
		{
			type = "autoexec",
			ts = DateTime.Now.ToString("o"),
			mode = mode,
			ticker = p.Ticker,
			strategy = strategy,
			outcome = outcome,
			reason = reason,
			detail = detail,
			orderId = orderId,
			structure = p.StructureKind.ToString(),
			qty = p.Qty,
			finalScore = p.FinalScore,
			fingerprint = p.Fingerprint,
			legs = p.Legs.Select(l => new { action = l.Action, symbol = l.Symbol, qty = l.Qty }),
		};
		return JsonSerializer.Serialize(record);
	}

	private void WriteJsonl(OpenProposal p, DateTime asOf, int? rank) => WebullAnalytics.IO.SharedFileAppender.AppendLine(_path, SerializeRecord(p, asOf, _mode, _strategy, rank));

	/// <summary>Serializes one open proposal to its JSONL line. Pure (no I/O) so it's unit-testable
	/// without touching the filesystem; the sink wraps it with the append writer.</summary>
	internal static string SerializeRecord(OpenProposal p, DateTime asOf, string mode, string strategy = "", int? rank = null)
	{
		var record = new
		{
			type = "open",
			ts = DateTime.Now.ToString("o"),
			asOf = LiveRecordClock.Format(asOf),   // the decision instant the record was decided at; ts is when it was written
			mode = mode,
			rank = rank,
			informational = p.Informational,
			eventVeto = p.EventVetoReason,
			ticker = p.Ticker,
			strategy = strategy,
			structure = p.StructureKind.ToString(),
			legs = p.Legs.Select(l => new { action = l.Action, symbol = l.Symbol, qty = l.Qty }),
			qty = p.Qty,
			cashImpactPerContract = p.DebitOrCreditPerContract,
			maxProfit = p.MaxProfitPerContract,
			maxLoss = p.MaxLossPerContract,
			capitalAtRisk = p.CapitalAtRiskPerContract,
			pop = p.ProbabilityOfProfit,
			ev = p.ExpectedValuePerContract,
			daysToTarget = p.DaysToTarget,
			rawScore = p.RawScore,
			biasAdjustedScore = p.BiasAdjustedScore,
			finalScore = p.FinalScore,
			directionalFit = p.DirectionalFit,
			breakevens = p.Breakevens,
			rationale = p.Rationale,
			fingerprint = p.Fingerprint,
			cashReserveBlocked = p.CashReserveBlocked,
			cashReserveDetail = p.CashReserveDetail,
			pricingWarning = p.PricingWarning,
			thetaPerDayPerContract = p.ThetaPerDayPerContract,
			diagnostic = p.Diagnostic is null ? null : AnalyzePositionCommand.SerializeDiagnostic(p.Diagnostic),
		};
		return JsonSerializer.Serialize(record);
	}

	private void WriteConsole(OpenProposal p, int? rank)
	{
		var color = p.StructureKind switch
		{
			OpenStructureKind.ShortPutVertical or OpenStructureKind.ShortCallVertical or OpenStructureKind.IronButterfly or OpenStructureKind.IronCondor => "green",
			OpenStructureKind.LongCall or OpenStructureKind.LongPut => "cyan",
			OpenStructureKind.LongCalendar or OpenStructureKind.DoubleCalendar or OpenStructureKind.LongDiagonal or OpenStructureKind.DoubleDiagonal => "magenta",
			_ => "white"
		};

		var rows = new List<IRenderable>();
		if (p.StructureKind is OpenStructureKind.DoubleCalendar or OpenStructureKind.DoubleDiagonal)
		{
			// Both halves of the double share a single panel so the user can place either side
			// independently or both as one 4-leg order. Group by P/C; print put side first.
			var grouped = p.Legs
				.Select(l => (Leg: l, Parsed: ParsingHelpers.ParseOptionSymbol(l.Symbol)))
				.Where(x => x.Parsed != null)
				.GroupBy(x => x.Parsed!.CallPut, StringComparer.Ordinal)
				.OrderBy(g => g.Key == "P" ? 0 : 1)
				.ToList();
			if (grouped.Count == 2 && grouped.All(g => g.Count() == 2))
			{
				foreach (var group in grouped)
				{
					var label = group.Key == "P" ? "Put side: " : "Call side:";
					var sideText = string.Join(", ", group.Select(x => $"{x.Leg.Action.ToUpperInvariant()} {x.Leg.Symbol} x{x.Leg.Qty}"));
					rows.Add(new Markup($"[bold]{label}[/] {Markup.Escape(sideText)}"));
				}
			}
			else
			{
				var legsTextFallback = p.Legs.Describe();
				rows.Add(new Markup($"[bold]{Markup.Escape(legsTextFallback)}[/]"));
			}
		}
		else
		{
			var legsText = p.Legs.Describe();
			rows.Add(new Markup($"[bold]{Markup.Escape(legsText)}[/]"));
		}
        if (!string.IsNullOrWhiteSpace(p.PricingWarning))
			rows.Add(new Markup($"[yellow]{Markup.Escape(p.PricingWarning)}[/]"));
		if (p.CashReserveBlocked && p.CashReserveDetail != null)
			rows.Add(new Markup($"[yellow]{Markup.Escape(p.CashReserveDetail)}[/]"));
		// Blocked proposals keep qty=1 on their legs (the enumerator's initial sizing) since ApplyCashSizing
		// only scales legs when sizing succeeds. Emit the commands anyway so the user can review the
		// structure's parameters even though they can't afford to place it as sized.
		if (p.Qty > 0 || p.CashReserveBlocked)
			AppendReproductionCommands(rows, p, _suggestPricing);
		if (p.Diagnostic is not null)
			rows.Add(RiskDiagnosticRenderer.Build(p.Diagnostic, ascii: _ascii));

		var blocked = p.CashReserveBlocked ? " [yellow]⚠ blocked[/]" : "";
		// Path-aware EV is the model's verdict that includes the StopLossRule firing intra-period.
		// When it's non-positive the candidate is the "least bad" of what was enumerated, not an
		// endorsed setup — flag it loudly in the header so it doesn't read as "#1 = best."
		var negativeEv = p.RealizedExpectedValuePerContract is decimal ev && ev <= 0m
			? " [red]⚠ negative EV[/]"
			: "";
		// Informational proposals are the best candidate of an enabled structure that didn't clear the
		// top-N / MinScoreToOpen bar — surfaced for visibility, never auto-executed. Flag them so they
		// don't read as actionable ranked picks.
		// An event-vetoed proposal (`--all` only) names the veto. It is display-only because of the catalyst, not its score,
		// unless `--submit-override` made it placeable (then it carries a rank like any other pick).
		var informational = p.EventVetoReason != null
			? $" [yellow]⚠ {Markup.Escape(p.EventVetoReason)}[/]{(p.Informational ? " [grey]ⓘ not auto-executed (event veto; --submit-override places it)[/]" : "")}"
			: p.Informational ? " [grey]ⓘ informational — not auto-executed (below threshold or outside the entry window)[/]" : "";
		var rankPrefix = p.Informational ? "[grey]·[/] " : (rank is int n ? $"[grey]#{n}[/] " : "");
		var header = $"{rankPrefix}[bold {color}]{p.StructureKind}[/] [grey]{p.Ticker}[/] x{p.Qty}{blocked}{negativeEv}{informational}";
		var panel = new Panel(new Rows(rows))
			.Header(header)
			.Expand()
			.Border(_ascii ? BoxBorder.Ascii : BoxBorder.Rounded)
			.BorderColor(SpectreColor(color));
		AnsiConsole.Write(panel);
		AnsiConsole.WriteLine();
	}

	/// <summary>Appends copy-pasteable `wa trade place` and `wa analyze trade` lines as Markup rows.
	/// trade place uses the selected price basis (mid by default, bid/ask when explicitly requested).
	/// analyze trade uses the matching placeholder keywords for the same basis. DoubleCalendar/DoubleDiagonal
	/// emit two trade place lines (Webull rejects 4-leg double-calendar tickets) but a single analyze trade
	/// covering all four legs since the analyzer scores the whole structure.</summary>
	private void AppendReproductionCommands(List<IRenderable> rows, OpenProposal p, string suggestPricing)
	{
		// Split-aware `wa trade place` line(s) + a single `wa analyze trade` line, shared with the opener's
		// debug best-candidate trace via ReproductionCommands so the two can't drift. The panel uses the
		// live MID/BID/ASK keyword pricing (re-fetched on run); the ↪ lead-in matches the rest of the report.
		foreach (var line in ReproductionCommands.Build(p, suggestPricing))
			rows.Add(new Markup($"[dim]{_cmdPrefix} {Markup.Escape(line)}[/]"));
	}

	private static Color SpectreColor(string name) => name switch
	{
		"green" => Color.Green,
		"cyan" => Color.Cyan1,
		"magenta" => Color.Magenta1,
		_ => Color.White
	};
}
