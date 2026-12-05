using System.Globalization;
using Spectre.Console;
using WebullAnalytics.AI.Backtest;

namespace WebullAnalytics.AI;

/// <summary>
/// Console output of <c>wa ai compare</c>, in the backtest's style: one line per trading day that opened a trade on either path, then a
/// Metric | Live | Backtest | Δ summary. Money is dollars at each path's own size; Δ = Live − Backtest: how far live ran from the theoretical backtest.
/// </summary>
internal static class AICompareRenderer
{
	public static void Render(BacktestResult live, BacktestResult bt, IReadOnlyList<(DateTime OpenEt, string Entry, string Reason)> liveUnsized, IReadOnlyList<ProposalReplayOpen> livePicks, bool showFills)
	{
		AnsiConsole.WriteLine();
		if (showFills)
		{
			BacktestSummaryRenderer.RenderFillsTable(live, "Live picks — fill ledger");
			BacktestSummaryRenderer.RenderFillsTable(bt, "Backtest — fill ledger");
		}
		var liveTraded = Trades(live).ToList();
		// An entry's first live pick of a day the book could not size: a note on that entry's trade when a later pick of it booked, else a live row of its own.
		var entryAt = livePicks.ToDictionary(p => p.OpenEt, p => p.Entry);
		var notes = new Dictionary<DateTime, string>();
		var unsizedRows = new List<Trade>();
		foreach (var u in liveUnsized)
		{
			var booked = liveTraded.FirstOrDefault(t => t.OpenEt.Date == u.OpenEt.Date && entryAt.GetValueOrDefault(t.OpenEt) == u.Entry);
			if (booked != null)
			{
				notes[booked.OpenEt] = $"live {u.OpenEt:HH:mm} pick not sized ({u.Reason}); booked the {booked.OpenEt:HH:mm} pick";
				continue;
			}
			unsizedRows.Add(new Trade(u.OpenEt, livePicks.First(p => p.OpenEt == u.OpenEt).Legs.Select(l => (l.Action.ToLowerInvariant(), l.Symbol)).ToList(), 0, null, false));
			notes[u.OpenEt] = $"live not sized all day; first pick: {u.Reason}";
		}
		var liveTrades = liveTraded.Concat(unsizedRows).ToLookup(t => t.OpenEt.Date);
		RenderTrades(liveTrades, Trades(bt).ToLookup(t => t.OpenEt.Date), notes, live, bt);
		RenderSummary(live, bt, unsizedRows.Count);
	}

	/// <summary>A path's trade on a day: the lifecycle it opened, or (Pnl null, Qty 0) a day's live pick the live path's book could not size.</summary>
	private sealed record Trade(DateTime OpenEt, IReadOnlyList<(string Action, string Symbol)> Legs, int Qty, decimal? Pnl, bool OpenAtEnd);

	/// <param name="notes">A note on a live row, by its open instant: a pick the live path could not size.</param>
	private static void RenderTrades(ILookup<DateTime, Trade> liveTrades, ILookup<DateTime, Trade> btTrades, IReadOnlyDictionary<DateTime, string> notes, BacktestResult live, BacktestResult bt)
	{
		var days = liveTrades.Select(g => g.Key).Union(btTrades.Select(g => g.Key)).Order().ToList();
		if (days.Count == 0) { AnsiConsole.MarkupLine("[dim]Neither path opened a trade.[/]"); return; }

		var table = new Table().Border(TableBorder.Rounded).Title("[bold]Trades by entry day[/]").Expand();
		table.AddColumn(new TableColumn("Date").NoWrap());
		table.AddColumn(new TableColumn("Live").NoWrap());
		table.AddColumn(new TableColumn("Qty").RightAligned().NoWrap());
		table.AddColumn(new TableColumn("Live P&L").RightAligned().NoWrap());
		table.AddColumn(new TableColumn("Backtest").NoWrap());
		table.AddColumn(new TableColumn("Qty").RightAligned().NoWrap());
		table.AddColumn(new TableColumn("BT P&L").RightAligned().NoWrap());
		table.AddColumn(new TableColumn("Match").Centered().NoWrap());
		table.AddColumn(new TableColumn("Δ").RightAligned().NoWrap());
		// The note only ever names a live pick the live path could not size; without one the column would sit empty.
		var showNote = notes.Count > 0;
		if (showNote) table.AddColumn("Note");

		foreach (var day in days)
		{
			var l = liveTrades[day].OrderBy(t => t.OpenEt).ToList();
			var b = btTrades[day].OrderBy(t => t.OpenEt).ToList();
			for (var i = 0; i < Math.Max(l.Count, b.Count); i++)
			{
				var lt = i < l.Count ? l[i] : null;
				var btt = i < b.Count ? b[i] : null;
				var delta = lt?.Pnl is { } lp && btt?.Pnl is { } bp ? lp - bp : (decimal?)null;
				var cells = new List<string> {
					i == 0 ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "",
					lt != null ? Markup.Escape(TradeCell(lt)) : "[dim]—[/]",
					lt != null ? lt.Qty.ToString(CultureInfo.InvariantCulture) : "",
					PnlCell(lt),
					btt != null ? Markup.Escape(TradeCell(btt)) : "[dim]—[/]",
					btt != null ? btt.Qty.ToString(CultureInfo.InvariantCulture) : "",
					PnlCell(btt),
					lt != null && btt != null && SameLegs(lt, btt) ? "[green]✓[/]" : "[red]✗[/]",
					Money(delta) };
				if (showNote) cells.Add(lt != null && notes.TryGetValue(lt.OpenEt, out var note) ? Markup.Escape(note) : "");
				table.AddRow(cells.ToArray());
			}
		}
		AnsiConsole.Write(table);
		var windowEnd = new[] { live, bt }.SelectMany(r => r.EquityCurve).Select(p => p.Date).DefaultIfEmpty().Max();
		if (liveTrades.SelectMany(g => g).Concat(btTrades.SelectMany(g => g)).Any(t => t.OpenAtEnd))
			AnsiConsole.MarkupLine($"[dim]* still open at {windowEnd:yyyy-MM-dd}: P&L includes that session's closing mark.[/]");
		AnsiConsole.WriteLine();
	}

	private static void RenderSummary(BacktestResult live, BacktestResult bt, int liveUnsized)
	{
		var table = new Table().Border(TableBorder.Rounded).Title("[bold]Compare summary[/]");
		table.AddColumn(new TableColumn("Metric").NoWrap());
		table.AddColumn(new TableColumn("Live").RightAligned().NoWrap());
		table.AddColumn(new TableColumn("Backtest").RightAligned().NoWrap());
		table.AddColumn(new TableColumn("Δ Live − BT").RightAligned().NoWrap());

		table.AddRow("Starting cash", $"${live.StartingCash:N2}", $"${bt.StartingCash:N2}", "");
		AddMoneyRow(table, "Ending equity", live.EndingEquity, bt.EndingEquity, colorVs: live.StartingCash);
		table.AddRow("[bold]Total P&L[/]", PnlPct(live.TotalPnL, live.StartingCash), PnlPct(bt.TotalPnL, bt.StartingCash), Money(live.TotalPnL - bt.TotalPnL));
		AddMoneyRow(table, "Realized P&L (closed)", live.RealizedPnL, bt.RealizedPnL);
		AddMoneyRow(table, "Unrealized P&L (open)", live.UnrealizedPnL, bt.UnrealizedPnL);
		// Uncolored: a larger drawdown is worse, the opposite of the P&L rows' sign convention.
		table.AddRow("Max drawdown", Drawdown(live), Drawdown(bt), $"{(live.MaxDrawdown - bt.MaxDrawdown).ToString("+$#,0.00;-$#,0.00;$0.00", CultureInfo.InvariantCulture)} / {(live.MaxDrawdownPct - bt.MaxDrawdownPct) * 100m:+0.00;-0.00;0.00}pt");
		var liveTrades = live.Lifecycles().Count;
		var btTrades = bt.Lifecycles().Count;
		table.AddRow("Trades", $"{liveTrades}{(liveUnsized > 0 ? $" [yellow](+{liveUnsized} not sized)[/]" : "")}", btTrades.ToString(CultureInfo.InvariantCulture), $"{liveTrades - btTrades:+0;-0;0}");

		var ls = live.ClosedLifecycleStats();
		var bs = bt.ClosedLifecycleStats();
		table.AddRow("Win rate (closed)", WinRate(ls), WinRate(bs), ls != null && bs != null ? $"{ls.WinRatePct - bs.WinRatePct:+0.0;-0.0;0.0}pt" : "");
		table.AddRow("Avg win / loss", AvgWinLoss(ls), AvgWinLoss(bs), "");
		table.AddRow("Expectancy (per trade)", Money(ls?.Expectancy), Money(bs?.Expectancy), ls != null && bs != null ? Money(ls.Expectancy - bs.Expectancy) : "");
		table.AddRow("Profit factor", ls?.ProfitFactorDisplay ?? "—", bs?.ProfitFactorDisplay ?? "—", "");
		table.AddRow("Fees", $"${live.TotalFees:N2}", $"${bt.TotalFees:N2}", "");
		AnsiConsole.Write(table);
		AnsiConsole.WriteLine();
	}

	private static IEnumerable<Trade> Trades(BacktestResult result) =>
		result.Lifecycles().Select(l => new Trade(l.Open.Date, l.Open.Legs.Select(x => (x.Side == Side.Buy ? "buy" : "sell", x.Symbol)).ToList(), l.Qty, l.Pnl, l.OpenAtEnd));

	private static bool SameLegs(Trade a, Trade b) =>
		a.Legs.Select(l => $"{l.Action}:{l.Symbol}").Order(StringComparer.Ordinal).SequenceEqual(b.Legs.Select(l => $"{l.Action}:{l.Symbol}").Order(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);

	private static string TradeCell(Trade t) => $"{t.OpenEt:HH:mm} {BacktestSummaryRenderer.FormatLegDetail(t.Legs.Select(l => l.Symbol))}";

	private static string PnlCell(Trade? t) => t?.Pnl is not { } pnl ? "[dim]—[/]" : $"{Money(pnl)}{(t.OpenAtEnd ? "*" : "")}";

	private static void AddMoneyRow(Table table, string label, decimal live, decimal bt, decimal? colorVs = null) =>
		table.AddRow(label, Money(live, colorVs), Money(bt, colorVs), Money(live - bt));

	private static string PnlPct(decimal pnl, decimal startingCash) => $"{Money(pnl)} ({(startingCash > 0m ? pnl / startingCash * 100m : 0m):F2}%)";

	private static string Drawdown(BacktestResult r) => $"[red]${r.MaxDrawdown:N2} / {r.MaxDrawdownPct * 100m:F2}%[/]";

	private static string WinRate(LifecycleStats? s) => s == null ? "—" : $"{s.WinRatePct:F1}% ({s.Wins} W / {s.Losses} L)";

	private static string AvgWinLoss(LifecycleStats? s) => s == null ? "—" : $"[green]${s.AvgWin:N2}[/] / [red]${s.AvgLoss:N2}[/]";

	/// <summary>Signed dollars, green when at or above <paramref name="colorVs"/> (default 0), else red.</summary>
	private static string Money(decimal? value, decimal? colorVs = null)
	{
		if (!value.HasValue) return "[dim]—[/]";
		var color = value.Value >= (colorVs ?? 0m) ? "green" : "red";
		var text = colorVs.HasValue ? $"${value.Value:N2}" : value.Value >= 0m ? $"+${value.Value:N2}" : $"-${Math.Abs(value.Value):N2}";
		return $"[{color}]{text}[/]";
	}
}
