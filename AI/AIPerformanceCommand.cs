using System.ComponentModel;
using System.Globalization;
using Spectre.Console;
using Spectre.Console.Cli;
using WebullAnalytics.AI.Backtest;

namespace WebullAnalytics.AI;

internal sealed class AIPerformanceSettings : AISingleTickerSubcommandSettings
{
	[CommandOption("--since <DATE>")]
	[Description("Start date YYYY-MM-DD. Default: the first day the proposal log has a live pick. A start before that day moves to it, since the live path has nothing to trade until then.")]
	public string? Since { get; set; }

	[CommandOption("--until <DATE>")]
	[Description("End date YYYY-MM-DD. Default: the most recent session the evening backfill has landed (today from 19:00 ET).")]
	public string? Until { get; set; }

	[CommandOption("--starting-cash <AMOUNT>")]
	[Description("Starting cash of BOTH paths. Each sizes its trades from its own equity by the opener's sizing rule, so sizes compound with each path's results. Default: 10000.")]
	public decimal StartingCash { get; set; } = 10000m;

	[CommandOption("--lots <N>")]
	[Description("Fixed contracts per trade on both paths: no compounding and no cash gates, so each total is the sum of per-trade results. Omit for equity-scaled sizing from --starting-cash.")]
	public int? Lots { get; set; }

	[CommandOption("--fee-per-contract <AMOUNT>")]
	[Description("Per-leg-contract commission. Defaults from ticker, as in `wa ai backtest`.")]
	public decimal? FeePerContract { get; set; }

	[CommandOption("--quote-db <PATH>")]
	[Description("Override the SQLite quote-store path (default data/quotes.db).")]
	public string? QuoteDb { get; set; }

	[CommandOption("--show-fills")]
	[Description("Also print each path's fill ledger.")]
	public bool ShowFills { get; set; }

	public override ValidationResult Validate()
	{
		var baseResult = base.Validate();
		if (!baseResult.Successful) return baseResult;
		if (Since != null && !DateTime.TryParseExact(Since, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
			return ValidationResult.Error($"--since: must be YYYY-MM-DD, got '{Since}'");
		if (Until != null && !DateTime.TryParseExact(Until, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
			return ValidationResult.Error($"--until: must be YYYY-MM-DD, got '{Until}'");
		if (StartingCash <= 0m) return ValidationResult.Error($"--starting-cash: must be > 0, got {StartingCash}");
		if (Lots is < 1) return ValidationResult.Error($"--lots: must be ≥ 1, got {Lots}");
		if (FeePerContract is < 0m) return ValidationResult.Error($"--fee-per-contract: must be ≥ 0, got {FeePerContract}");
		return ValidationResult.Success();
	}
}

/// <summary>
/// <c>wa ai performance</c> — live vs backtest PERFORMANCE: what the live opener's picks earned against what the backtest's own picks earned,
/// from the same starting cash, through the same engine, quotes, sizing rule and exit rules. Two runs over one window:
/// <list type="bullet">
/// <item>Live path: each day's live pick from the proposal log, booked at the time live picked it and its live submit price
/// (<see cref="ProposalReplayLoader"/>, the backtest's <c>--replay</c>), sized from this path's own equity — never at the size the real account
/// proposed, which was a different amount of money.</item>
/// <item>Backtest path: a plain backtest. It opens whenever its own opener opens; it is not pinned to live's minute (a live watch that started
/// late is a data failure, not something to compensate for).</item>
/// </list>
/// Whether the two paths picked the same trade at the same moment is <c>wa ai verify</c>'s question. Scored strategies only.
/// </summary>
internal sealed class AIPerformanceCommand : AsyncCommand<AIPerformanceSettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, AIPerformanceSettings settings, CancellationToken cancellation)
		=> await AITextOutput.RunAsync(settings, "AIPerformance", () => RunAsync(settings, cancellation));

	private static async Task<int> RunAsync(AIPerformanceSettings settings, CancellationToken cancellation)
	{
		var config = AIContext.ResolveConfig(settings);
		if (config == null) return 1;
		config.Ticker = settings.Ticker.ToUpperInvariant();
		if (config.Opener.Cascade.Enabled)
		{
			Console.Error.WriteLine("Error: wa ai performance supports scored strategies only; cascade strategies are not replayed from the proposal log yet.");
			return 1;
		}

		var until = settings.Until != null ? ParseDate(settings.Until) : BacktestEnvironment.LastBackfilledSession();
		var requestedSince = settings.Since != null ? ParseDate(settings.Since) : DateTime.MinValue;
		var proposalPath = ProposalLog.ResolvedPath(config.Ticker, config.Strategy);
		if (!File.Exists(proposalPath))
		{
			Console.Error.WriteLine($"Error: proposal log not found at '{proposalPath}'. It is written by `wa ai watch` for this ticker+strategy.");
			return 1;
		}
		var (livePicks, loadWarnings) = ProposalReplayLoader.Load(proposalPath, requestedSince, until, config.Opener);
		foreach (var w in loadWarnings) Console.Error.WriteLine($"Warning: {w}");
		if (livePicks.Count == 0)
		{
			Console.Error.WriteLine($"Error: no live picks in '{proposalPath}' through {until:yyyy-MM-dd}{(settings.Since != null ? $" since {requestedSince:yyyy-MM-dd}" : "")}.");
			return 1;
		}
		// Before the first live pick the live path has nothing to trade, so the backtest path would compare its trades against idle cash.
		var since = livePicks[0].OpenEt.Date;
		if (settings.Since != null && since > requestedSince)
			AnsiConsole.MarkupLine($"[yellow]The proposal log's first live pick is on {since:yyyy-MM-dd}: the window starts there instead of {requestedSince:yyyy-MM-dd}.[/]");

		var env = await BacktestEnvironment.LoadAsync(config, since, until, settings.QuoteDb, BacktestEnvironment.DefaultIvHvPremium, smileEnabled: true, BacktestEnvironment.SameDayExpiryOnly(config, livePicks), cancellation);
		if (env == null) return 1;
		var feePerContract = settings.FeePerContract ?? SimulatedBook.DefaultFeePerContractFor(config.Ticker);
		var sizing = settings.Lots.HasValue ? $"[yellow]FIXED {settings.Lots} lot(s) — no compounding[/]" : $"start ${settings.StartingCash:N0} each, sized from each path's equity";
		AnsiConsole.MarkupLine($"[bold]Performance:[/] {Markup.Escape(config.Ticker)}.{Markup.Escape(config.Strategy)} {since:yyyy-MM-dd} → {until:yyyy-MM-dd} | {sizing} | fee ${feePerContract}/contract | fills={Output.SuggestionPricing.Normalize(settings.Pricing)}");
		AnsiConsole.WriteLine();

		var liveRunner = env.NewRunner(config, settings.StartingCash, feePerContract, topNPerStep: 1, settings.Lots, pricingMode: settings.Pricing, replayOpens: livePicks);
		var live = await BacktestProgress.RunAsync(liveRunner, "[green]Live picks[/]", since, until, cancellation);
		var btRunner = env.NewRunner(config, settings.StartingCash, feePerContract, topNPerStep: 1, settings.Lots, pricingMode: settings.Pricing);
		var bt = await BacktestProgress.RunAsync(btRunner, "[green]Backtest[/]", since, until, cancellation);

		foreach (var warning in AIContext.ConfigDriftWarnings(settings, since))
			AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(warning)}[/]");
		AIPerformanceRenderer.Render(live, bt, liveRunner.ReplayUnsized, livePicks, settings.ShowFills);
		return 0;
	}

	private static DateTime ParseDate(string value) => DateTime.ParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
