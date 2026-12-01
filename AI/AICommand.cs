using Spectre.Console;
using Spectre.Console.Cli;
using System.ComponentModel;
using WebullAnalytics.AI.Output;
using WebullAnalytics.Api;
using WebullAnalytics.IO;
using WebullAnalytics.AI.Sources;
using WebullAnalytics.Report;
using WebullAnalytics.Trading;
using WebullAnalytics.Utils;

namespace WebullAnalytics.AI;

internal abstract class AISubcommandSettings : CommandSettings
{
	private static readonly string[] ValidLogLevels = ["debug", "information", "error"];
	private static readonly string[] ValidProposalModes = ["all", "open", "management"];
	private static readonly string[] ValidPricingModes = [SuggestionPricing.Mid, SuggestionPricing.BidAsk];

	[CommandOption("--strategy <TOKEN>")]
	[Description("Strategy layer to load: ai-config.<TICKER>.<STRATEGY>.json. Overrides the config's defaultStrategy. Required when no defaultStrategy is set.")]
	public string? Strategy { get; set; }

	[CommandOption("--output <FORMAT>")]
	[Description("Output format: console or text. Default: console.")]
	public string Output { get; set; } = "console";

	[CommandOption("--output-path <PATH>")]
	[Description("Path for --output text.")]
	public string? OutputPath { get; set; }

	[CommandOption("--log-level <LEVEL>")]
	[Description("debug | information | error. Overrides config.")]
	public string? LogLevel { get; set; }

	[CommandOption("--proposals <MODE>")]
	[Description("Which proposal sets to emit: all | open | management. Default: all.")]
	public string Proposals { get; set; } = "all";

	[CommandOption("--pricing <MODE>")]
	[Description("Price basis for AI suggestion output and pricing math: mid | bidask. Default: mid.")]
	public string Pricing { get; set; } = SuggestionPricing.Mid;

	public override ValidationResult Validate()
	{
		if (Output != "console" && Output != "text") return ValidationResult.Error($"--output: must be 'console' or 'text', got '{Output}'");
		if (LogLevel != null && !ValidLogLevels.Contains(LogLevel, StringComparer.OrdinalIgnoreCase))
			return ValidationResult.Error($"--log-level: must be debug|information|error, got '{LogLevel}'");
		if (!ValidProposalModes.Contains(Proposals, StringComparer.OrdinalIgnoreCase))
			return ValidationResult.Error($"--proposals: must be all|open|management, got '{Proposals}'");
		if (!ValidPricingModes.Contains(Pricing, StringComparer.OrdinalIgnoreCase))
			return ValidationResult.Error($"--pricing: must be mid|bidask, got '{Pricing}'");
		return ValidationResult.Success();
	}

	internal bool UseTextOutput => string.Equals(Output, "text", StringComparison.OrdinalIgnoreCase);

	internal string ResolveTextOutputPath(string stem, DateTime? now = null)
	{
		var dateStr = (now ?? DateTime.Now).ToString("yyyyMMdd");
		var path = OutputPath ?? $"WebullAnalytics_{stem}_{dateStr}.txt";
		return Path.GetFullPath(path);
	}

	internal bool EmitManagementProposals => !string.Equals(Proposals, "open", StringComparison.OrdinalIgnoreCase);
	internal bool EmitOpenProposals => !string.Equals(Proposals, "management", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Base for AI subcommands that operate on a single ticker (scan, watch, replay, backtest).
/// The ticker is the first positional argument; the loader merges <c>ai-config.json</c> with the
/// per-ticker override file <c>ai-config.<TICKER>.json</c> if it exists.</summary>
internal abstract class AISingleTickerSubcommandSettings : AISubcommandSettings
{
	[CommandArgument(0, "<ticker>")]
	[Description("Ticker to scan. Loads ai-config.json + ai-config.<TICKER>.json (deep-merged); the per-ticker file holds overrides and may be absent.")]
	public string Ticker { get; set; } = "";
}

/// <summary>Base for the live-fetch single-ticker subcommands (scan, watch): adds the chain-vendor selector
/// and the raw-response dump switch. Replay/backtest don't fetch a live chain, so they stay on the plain
/// <see cref="AISingleTickerSubcommandSettings"/> and never expose these.</summary>
internal abstract class AILiveTickerSubcommandSettings : AISingleTickerSubcommandSettings
{
	private static readonly string[] ValidVendors = ["webull", "schwab"];

	[CommandOption("--vendor <VENDOR>")]
	[Description("Live option-chain vendor: webull (sniffed-session chain) or schwab (chains API NBBO; needs `wa schwab login`). Overrides config.json's top-level `vendor` for this run; when omitted, the config value (default webull) applies. IV is re-based to the NBBO mid for both vendors, so the scorer sees the same basis — use schwab to cross-check when Webull's API quotes look off vs the platform.")]
	public string? Vendor { get; set; }

	[CommandOption("--dump")]
	[Description("Diagnostic: dump the first few raw Webull chain/queryBatch HTTP responses to data/quote-dumps/ (with an index.tsv timing log) so the payload can be inspected — e.g. whether it carries a quote timestamp that lags the wall clock. Webull source only; capped per run.")]
	public bool Dump { get; set; }

	public override ValidationResult Validate()
	{
		var baseResult = base.Validate();
		if (!baseResult.Successful) return baseResult;
		if (Vendor != null && !ValidVendors.Contains(Vendor, StringComparer.OrdinalIgnoreCase))
			return ValidationResult.Error($"--vendor: expected webull or schwab, got '{Vendor}'");
		return ValidationResult.Success();
	}
}

internal static class AITextOutput
{
	internal static Task<int> RunAsync(AISubcommandSettings settings, string stem, Func<Task<int>> action)
		=> settings.UseTextOutput ? TextFileExporter.CaptureToFileAsync(settings.ResolveTextOutputPath(stem), "Text AI output exported to", action) : action();
}

internal static class AIContext
{
	/// <summary>Loads the merged ai-config for a run: base <c>ai-config.json</c> ? per-ticker
	/// <c>ai-config.<TICKER>.json</c> ? per-strategy <c>ai-config.<TICKER>.<STRATEGY>.json</c>,
	/// deep-merged most-specific-wins. Strategy is <c>--strategy</c>, else the base+ticker
	/// <c>defaultStrategy</c>; with neither set this is an error (no fallback). Returns null on failure.</summary>
	internal static AIConfig? ResolveConfig(AISubcommandSettings settings)
	{
		var layers = ResolveLayers(settings, out var ticker, out var strategy);
		if (layers == null) return null;

		var config = AIConfigMerge.LoadMerged(layers.Select(l => l.AbsPath).ToArray());
		if (config == null) { Console.Error.WriteLine("Error: ai-config is empty or unparseable."); return null; }

		config.Ticker = ticker;
		config.Strategy = strategy;
		if (!string.IsNullOrWhiteSpace(settings.LogLevel)) config.LogLevel = settings.LogLevel;
		config.Opener.Indicators = config.Indicators;        // shared indicators reachable from cfg-only helpers
		AIConfigLoader.PopulateRealizedEv(config);           // copy rules.stopLoss/takeProfit + execution into the scorer's EV bundle

		var err = AIConfigLoader.Validate(config);
		if (err != null) { Console.Error.WriteLine($"Error: ai-config: {err}"); return null; }

		// Drive the process-wide console verbosity gate from the resolved log level so low-level progress
		// chatter (e.g. the Webull client) is suppressed below debug. ai-config (incl. the --log-level flag,
		// already merged into config.LogLevel above) wins over the app-wide default set in Program.Main.
		WebullAnalytics.Utils.Log.Level = WebullAnalytics.Utils.Log.Parse(config.LogLevel);

		// Scorer R/R-weighting knob (opener.balanceRrExponent), applied process-wide for this run so the merged
		// ticker/strategy value governs both live scoring and the backtest.
		CandidateScorer.RrExponent = config.Opener.BalanceRrExponent;

		return config;
	}

	/// <summary>One labeled config layer: the human label ("base", "SPY", "SPY.DC") and its absolute path.</summary>
	internal readonly record struct ConfigLayer(string Label, string AbsPath);

	/// <summary>Resolves the ordered list of existing config-layer files for a run (base ? ticker ? strategy),
	/// the same way <see cref="ResolveConfig"/> loads them — so the inspector reflects exactly what runs.
	/// Returns null (with a stderr message) when the ticker, a base/ticker file, or the strategy is missing.</summary>
	internal static List<ConfigLayer>? ResolveLayers(AISubcommandSettings settings, out string ticker, out string strategy)
	{
		ticker = ""; strategy = "";
		var baseRel = AIConfigLoader.ConfigPath;                  // data/ai-config.json
		var dir = Path.GetDirectoryName(baseRel) ?? string.Empty;
		var stem = Path.GetFileNameWithoutExtension(baseRel);     // ai-config
		var ext = Path.GetExtension(baseRel);                     // .json

		if (settings is not AISingleTickerSubcommandSettings single || string.IsNullOrWhiteSpace(single.Ticker))
		{
			Console.Error.WriteLine("Error: a ticker is required.");
			return null;
		}
		ticker = single.Ticker.Trim().ToUpperInvariant();

		var absBase = Program.ResolvePath(baseRel);
		var tickerRel = Path.Combine(dir, $"{stem}.{ticker}{ext}");
		var absTicker = Program.ResolvePath(tickerRel);
		if (!File.Exists(absBase) && !File.Exists(absTicker))
		{
			Console.Error.WriteLine($"Error: no ai-config found at '{baseRel}' or '{tickerRel}'.");
			Console.Error.WriteLine($"  Run: cp ai-config.example.json {baseRel} and edit.");
			return null;
		}

		// Layers base ? ticker resolve the strategy via defaultStrategy.
		var core = AIConfigMerge.LoadMerged(File.Exists(absBase) ? absBase : null, File.Exists(absTicker) ? absTicker : null);
		if (core == null) { Console.Error.WriteLine("Error: ai-config is empty or unparseable."); return null; }

		strategy = (!string.IsNullOrWhiteSpace(settings.Strategy) ? settings.Strategy! : core.DefaultStrategy).Trim();
		if (string.IsNullOrWhiteSpace(strategy))
		{
			Console.Error.WriteLine($"Error: no strategy selected for {ticker}. Pass --strategy <TOKEN> or set \"defaultStrategy\" in {tickerRel} (or {baseRel}).");
			return null;
		}

		// Layer 3 (per-strategy) must exist — no fallback.
		var stratRel = Path.Combine(dir, $"{stem}.{ticker}.{strategy}{ext}");
		var absStrat = Program.ResolvePath(stratRel);
		if (!File.Exists(absStrat))
		{
			Console.Error.WriteLine($"Error: strategy '{strategy}' for {ticker} not found at '{stratRel}'.");
			return null;
		}

		var layers = new List<ConfigLayer>();
		if (File.Exists(absBase)) layers.Add(new ConfigLayer("base", absBase));
		if (File.Exists(absTicker)) layers.Add(new ConfigLayer(ticker, absTicker));
		layers.Add(new ConfigLayer($"{ticker}.{strategy}", absStrat));
		return layers;
	}

	internal static IPositionSource BuildLivePositionSource(AIConfig config, string? accountOverride = null)
	{
		var account = ResolveTradeAccount(config, accountOverride);
		// Load local trade history so PositionReplay can supply roll-adjusted cost basis to rule
		// evaluators. Webull's holdings endpoint reports current-leg cost only and ignores roll
		// credits/debits, so without this enrichment a stop-loss check on a rolled position uses
		// the wrong break-even (see `wa report` for the authoritative adjusted basis).
		var (trades, feeLookup, err) = ReportCommand.LoadTrades(new ReportSettings());
		if (err != 0)
		{
			Console.Error.WriteLine("[warn] ai: trade history unavailable; rules will use broker-reported cost basis only (rolls won't be reflected).");
			return new LivePositionSource(account);
		}
		return new LivePositionSource(account, trades, feeLookup);
	}

	internal static IQuoteSource BuildLiveQuoteSource(QuoteVendor vendor) =>
		new LiveQuoteSource(vendor);

	/// <summary>Arms (or disarms) the Webull client's one-shot raw-response dump for this run. Routed through
	/// here so the only dependency on <c>WebullAnalytics.Api</c> stays in this file.</summary>
	internal static void ConfigureRawQuoteDump(bool enabled) =>
		WebullAnalytics.Api.WebullOptionsClient.RawDumpDir = enabled ? Program.ResolvePath("data/quote-dumps") : null;

	/// <summary>Resolves the broker account from api-config.json. <paramref name="accountOverride"/>
	/// mirrors `wa trade place --account`: when non-null, it wins; when null, falls back to
	/// `api-config.defaultAccount`. Single source of truth for the AI pipeline — used by both the
	/// live position source (read) and the auto-executors (write), so the account that the AI evaluates
	/// against is always the same account it trades into.</summary>
	internal static TradeAccount ResolveTradeAccount(AIConfig config, string? accountOverride = null)
	{
		var tradeConfig = TradeConfig.Load() ?? throw new InvalidOperationException("api-config.json with accounts[] required for live ai");
		var resolved = TradeConfig.Resolve(tradeConfig, accountOverride);
		if (resolved == null)
		{
			var key = accountOverride ?? tradeConfig.Webull.DefaultAccount ?? "<unset>";
			throw new InvalidOperationException($"account '{key}' not found in api-config.json");
		}
		return resolved;
	}

	/// <summary>Resolves the trade account once and constructs the two auto-executors gated by
	/// <c>autoExecute.management.enabled</c> / <c>autoExecute.opener.enabled</c>. Used by both the
	/// <c>wa ai watch</c> loop (every tick) and the <c>wa ai scan</c> one-shot. Either executor may
	/// be null when its <c>enabled</c> flag is off; when account resolution fails (e.g. api-config
	/// missing) both executors are still instantiated but with a null account, so they degrade to
	/// dry-run logging — same fallback the watch loop has always used. The <see cref="OrderRepricer"/> is shared by both
	/// executors (they register the live orders they place) and is null without an account or when disabled; only the
	/// watch loop drives it, and through its persisted store it also steps orders a scan placed.</summary>
	internal static (ManagementAutoExecutor? Management, OpenerAutoExecutor? Opener, OrderRepricer? Repricer, BrokerStopManager? Stops) BuildAutoExecutors(AIConfig config, string? accountOverride = null)
	{
		TradeAccount? account = null;
		if (config.AutoExecute.Management.Enabled || config.AutoExecute.Opener.Enabled)
		{
			try { account = ResolveTradeAccount(config, accountOverride); }
			catch (Exception ex) { AnsiConsole.MarkupLine($"[yellow]auto-execute disabled (account resolution failed): {Markup.Escape(ex.Message)}[/]"); }
		}
		var brokerState = account != null ? new BrokerStateService(account, LocalOrderLedger.Default()) : null;
		var repricer = account != null && config.AutoExecute.Reprice.Enabled ? new OrderRepricer(config.AutoExecute.Reprice, new WebullOrderGateway(account), RepriceStore.Default(), account.AccountId) : null;
		// The live trailing stop is a stop order at the broker, owned by the management side: it exists when trailingStop is on and management may act on it.
		var mgmtConfig = config.AutoExecute.Management;
		var stops = account != null && brokerState != null && BrokerStopManager.ConfigFor(config) is { } trailing
			? new BrokerStopManager(trailing, Rules.TrailingStopStore.Default(), BrokerStopStore.Default(), new WebullOrderGateway(account), brokerState, account.AccountId, mgmtConfig.Submit)
			: null;
		var mgmt = mgmtConfig.Enabled ? new ManagementAutoExecutor(mgmtConfig, account, brokerState, repricer, stops: stops) : null;
		var opener = config.AutoExecute.Opener.Enabled ? new OpenerAutoExecutor(config.AutoExecute.Opener, account, brokerState, repricer, stops) : null;
		return (mgmt, opener, repricer, stops);
	}

	/// <summary>The cascade opener (<c>opener.cascade</c>) reading the regime from <paramref name="vendorName"/>'s chain at the `analyze cascade` panel's
	/// default scope, or null when it is off. Call after any --submit override: whether orders go live picks which ledger entries count.</summary>
	internal static Open.Cascade.CascadeOpener? BuildCascadeOpener(AIConfig config, string vendorName)
	{
		if (!config.Opener.Enabled || !config.Opener.Cascade.Enabled) return null;
		var request = new Analyze.CascadeLiveReader.Request(config.Ticker, vendorName, Analyze.CascadeScreener.DefaultDte, Analyze.CascadeScreener.DefaultStrikeRangePct, Analyze.CascadeScreener.DefaultMaxStrikes, Analyze.CascadeScreener.DefaultTriggerScore);
		var live = config.AutoExecute.Opener is { Enabled: true, Submit: true };
		return new Open.Cascade.CascadeOpener(config, live, Open.Cascade.CascadeSignalLedger.Default(), (nowEt, ct) => Analyze.CascadeLiveReader.ReadAsync(request, nowEt, ct));
	}

	/// <summary>Warns when --submit was requested but the matching executor is disabled via
	/// <c>autoExecute.{opener,management}.enabled=false</c>. In that state the flag is inert:
	/// <c>enabled</c> gates whether the executor is even constructed (see BuildAutoExecutors), while
	/// <c>submit</c> only picks live-vs-dry-run for an already-enabled executor. So proposals still
	/// print but no order — not even a dry-run line — is ever produced. Call after applying --submit.</summary>
	internal static void WarnIfSubmitInert(AIConfig config)
	{
		if (config.AutoExecute.Opener.Submit && !config.AutoExecute.Opener.Enabled) WarnExecutorInert("opener");
		if (config.AutoExecute.Management.Submit && !config.AutoExecute.Management.Enabled) WarnExecutorInert("management");
	}

	private static void WarnExecutorInert(string executor)
	{
		AnsiConsole.MarkupLine($"[yellow]warning:[/] --submit has no effect on {executor} proposals while autoExecute.{executor}.enabled=false — they print but are not placed (not even dry-run). Set it to true to auto-execute them.");
	}
}

/// <summary>`ai scan` — one evaluation pass, print proposals, exit.</summary>
internal sealed class AIScanSettings : AILiveTickerSubcommandSettings
{
	[CommandOption("--top <N>")]
	[Description("Override opener.topNPerTicker from ai-config.json.")]
	public int? Top { get; set; }

	[CommandOption("--theoretical")]
	[Description("Bypass the live chain and price via Black-Scholes against an explicit spot. Use for pre-market / weekend planning. Requires --spot; --date defaults to the next business day.")]
	public bool Theoretical { get; set; }

	[CommandOption("--premarket")]
	[Description("Live chain but underlying spot is back-solved from put-call parity on the ATM straddle. Use when the chain is active but the underlying quote hasn't ticked yet (e.g., SPXW before 09:30 ET). Per-ticker --spot overrides win.")]
	public bool Premarket { get; set; }

	[CommandOption("--date <DATE>")]
	[Description("With --theoretical: asOf date (YYYY-MM-DD). Defaults to the next business day.")]
	public string? Date { get; set; }

	[CommandOption("--spot <SPEC>")]
	[Description("Underlying spot override(s). Format: TICKER:PRICE (e.g., SPXW:7450). Comma-separated for multiple tickers. Required with --theoretical; optional in live mode (overrides the chain's reported spot).")]
	public string? Spot { get; set; }

	[CommandOption("--starting-cash <AMOUNT>")]
	[Description("With --theoretical: override account balance for sizing. Default: pulled from your live broker account.")]
	public decimal? StartingCash { get; set; }

	[CommandOption("--account <ALIAS>")]
	[Description("Account alias or ID from api-config.json. Mirrors `wa trade place --account`: overrides defaultAccount for this run. Affects both the live-position read and any auto-executed orders.")]
	public string? Account { get; set; }

	[CommandOption("--submit")]
	[Description("Override autoExecute.{management,opener}.submit=true for this run. Mirrors `wa trade place --submit`: keep config safe at dry-run, flip live from the CLI when ready.")]
	public bool Submit { get; set; }

	[CommandOption("--tif <VALUE>")]
	[Description("Override autoExecute.{management,opener}.timeInForce for this run. Mirrors `wa trade place --tif`: DAY (in-session only) or GTC (queues across sessions, accepted off-hours). Default: whatever config says, which itself defaults to DAY.")]
	public string? Tif { get; set; }

	[CommandOption("--submit-override")]
	[Description("Like --submit, but additionally ignores the per-day opening cap (today's broker order count) for this ONE run — the deliberate \"place one more trade today\" escape hatch. With --all it also lets an event-vetoed proposal (earnings through the short, ex-div through a short call) be placed; those still rank after every non-vetoed one. The run itself is still bounded to maxOrdersPerDay submission(s), and every other guard (held-position dedup, broker dedup, cash gating) stays active. Deliberately scan-only — watch re-evaluates every tick, so an uncapped watch would re-fire all day.")]
	public bool SubmitOverride { get; set; }

	[CommandOption("--all")]
	[Description("Ignore opener.minScoreToOpen for this run: emit the full top-N ranked proposals even when their FinalScore is at or below the threshold that would normally suppress them. This is a real gate override, not a display filter — combined with --submit it will place the top pick even if it scored below the threshold. Candidates the event veto drops (earnings through the short, ex-div through a short call) are also shown, after the rest and flagged with the reason; only --submit-override places them. Every other guard (liquidity, held-position/broker dedup, cash gating, per-day cap) stays active.")]
	public bool All { get; set; }

	public override ValidationResult Validate()
	{
		var baseResult = base.Validate();
		if (!baseResult.Successful) return baseResult;
		if (Top.HasValue && Top.Value < 1) return ValidationResult.Error($"--top: must be = 1, got {Top.Value}");
		if (SubmitOverride && Submit) return ValidationResult.Error("--submit and --submit-override are mutually exclusive (--submit-override already submits).");
		if (Tif != null && !string.Equals(Tif, "day", StringComparison.OrdinalIgnoreCase) && !string.Equals(Tif, "gtc", StringComparison.OrdinalIgnoreCase))
			return ValidationResult.Error($"--tif: must be 'day' or 'gtc', got '{Tif}'");

		if (Spot != null)
		{
			foreach (var pair in Spot.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			{
				var parts = pair.Split(':', 2);
				if (parts.Length != 2 || !decimal.TryParse(parts[1].Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var price) || price <= 0m)
					return ValidationResult.Error($"--spot: invalid entry '{pair}'. Expected TICKER:PRICE with PRICE > 0.");
			}
		}

		if (Theoretical)
		{
			if (Premarket) return ValidationResult.Error("--premarket and --theoretical are mutually exclusive (theoretical needs no chain; premarket back-solves spot from one).");
			if (string.IsNullOrWhiteSpace(Spot))
				return ValidationResult.Error("--theoretical requires --spot TICKER:PRICE (no live chain to fall back to).");
			if (Date != null && !DateTime.TryParseExact(Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
				return ValidationResult.Error($"--date: expected YYYY-MM-DD, got '{Date}'");
			if (StartingCash.HasValue && StartingCash.Value <= 0m)
				return ValidationResult.Error($"--starting-cash: must be > 0, got {StartingCash.Value}");
		}
		else
		{
			if (Date != null) return ValidationResult.Error("--date only applies with --theoretical.");
			if (StartingCash.HasValue) return ValidationResult.Error("--starting-cash only applies with --theoretical.");
		}

		return ValidationResult.Success();
	}

	internal Dictionary<string, decimal> ParseSpotOverrides()
	{
		var result = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
		if (string.IsNullOrWhiteSpace(Spot)) return result;
		foreach (var pair in Spot.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			var parts = pair.Split(':', 2);
			result[parts[0].Trim()] = decimal.Parse(parts[1].Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture);
		}
		return result;
	}

	internal DateTime ResolveAsOf()
	{
		var date = Date != null
			? DateTime.ParseExact(Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture).Date
			: MarketCalendar.NextOpenAfter(DateTime.Today);
		// Stamp at 09:30 ET to match the backtest's per-step convention (the first RTH minute under
		// our normalized start-of-bar convention; see BacktestRunner.MarketOpenTime). HV/VIX lookups
		// only use .Date so the time component is cosmetic for those, but option-chart cache lookups
		// walk forward from this minute, and starting at 09:30 picks up the auction-cleared open
		// print directly.
		return date.Add(new TimeSpan(9, 30, 0));
	}

}

internal sealed class AIScanCommand : AsyncCommand<AIScanSettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, AIScanSettings settings, CancellationToken cancellation)
		=> await AITextOutput.RunAsync(settings, "AIScan", async () =>
	{
		var config = AIContext.ResolveConfig(settings);
		if (config == null) return 1;
		if (settings.Top.HasValue) config.Opener.TopNPerTicker = settings.Top.Value;
		if (settings.Submit || settings.SubmitOverride) { config.AutoExecute.Management.Submit = true; config.AutoExecute.Opener.Submit = true; AIContext.WarnIfSubmitInert(config); }
		if (settings.Tif != null) { config.AutoExecute.Management.TimeInForce = settings.Tif.ToUpperInvariant(); config.AutoExecute.Opener.TimeInForce = settings.Tif.ToUpperInvariant(); }

		if (string.Equals(config.LogLevel, "debug", StringComparison.OrdinalIgnoreCase))
			Console.Error.WriteLine($"[debug] wa ai scan: log-level=debug baseDir='{Program.BaseDir}' ticker={config.Ticker} proposals={settings.Proposals} theoretical={settings.Theoretical} submit={settings.Submit} submitOverride={settings.SubmitOverride}");


		return settings.Theoretical
			? await RunTheoreticalAsync(settings, config, cancellation)
			: await RunLiveAsync(settings, config, cancellation);
	});

	private static async Task<int> RunLiveAsync(AIScanSettings settings, AIConfig config, CancellationToken cancellation)
	{
		AIContext.ConfigureRawQuoteDump(settings.Dump);
		var vendor = LiveQuoteSource.ResolveVendor(settings.Vendor);
		var positions = AIContext.BuildLivePositionSource(config, settings.Account);
		var quotes = AIContext.BuildLiveQuoteSource(vendor);
		AnsiConsole.MarkupLine($"[dim]quote source: {LiveQuoteSource.VendorName(vendor)}[/]");

			var now = DateTime.Now;
			var priceCache = new Replay.HistoricalPriceCache();
			// Apply the live 13-week T-bill risk-free rate before pricing (opener IV back-solve + BS read
			// OptionMath.RiskFreeRate); keeps scan, watch and analyze-risk consistent.
			YahooOptionsClient.ApplyToOptionMath(await Backtest.HistoricalRateCache.FetchLiveOrLatestAsync(cancellation));

			var (mgmtExecutor, openerExecutor, _, brokerStops) = AIContext.BuildAutoExecutors(config, settings.Account);
			var evaluator = new RuleEvaluator(RuleEvaluator.BuildRules(config, trailingStops: Rules.TrailingStopStore.Default(), brokerProtected: brokerStops != null ? brokerStops.IsProtected : null), config);
			ProposalSink? mgmtSink = settings.EmitManagementProposals
				? new ProposalSink(config.LogLevel, config.Ticker, config.Strategy, mode: "scan", suggestPricing: settings.Pricing, ascii: settings.UseTextOutput)
				: null;
			OpenProposalSink? openSink = null;
			OpenCandidateEvaluator? openEvaluator = null;
			if (config.Opener.Enabled && settings.EmitOpenProposals)
			{
				openSink = new OpenProposalSink(config.LogLevel, config.Ticker, config.Strategy, mode: "scan", suggestPricing: settings.Pricing, ascii: settings.UseTextOutput);
				openEvaluator = new OpenCandidateEvaluator(config, quotes, settings.Pricing, priceCache, enableChainSnapshot: true, showAllScores: settings.All, placeEventVetoed: settings.SubmitOverride);
			}

			// Scan = one live tick. The only scan-specific behaviour is --spot/--premarket (nonsensical in a watch
			// loop) and --submit-override bypassing the opener's daily cap; everything else matches watch exactly.
			var deps = new LiveTickDeps(positions, quotes, priceCache, evaluator, mgmtExecutor, openEvaluator, mgmtSink, openSink, openerExecutor,
				config, LiveQuoteSource.VendorName(vendor), settings.EmitManagementProposals, BypassOpenerDailyCap: settings.SubmitOverride, Stops: brokerStops,
				CascadeOpener: openEvaluator != null ? AIContext.BuildCascadeOpener(config, LiveQuoteSource.VendorName(vendor)) : null);
			var result = await LiveTick.EvaluateAsync(now, deps, new LiveTickState(),
				snapshot => ApplySpotOverridesAsync(settings, config, snapshot, quotes, now, cancellation), cancellation);
			if (result.Aborted) return 1;

			var managementCount = settings.EmitManagementProposals ? result.MgmtCount : 0;
			AnsiConsole.MarkupLine($"[dim]Tick complete: {result.PositionCount} position(s), {managementCount} mgmt proposal(s), {result.OpenCount} open proposal(s) emitted[/]");
			return 0;
	}

	/// <summary>Applies --spot and --premarket overrides to the live quote snapshot's Underlyings map.
	/// --spot wins per ticker; --premarket back-solves remaining tickers via put-call parity on the nearest-expiry
	/// ATM straddle in the fetched chain. Returns the merged snapshot, or null if --premarket failed to derive
	/// a spot for a configured ticker (no viable straddle in the chain — usually a chain-fetch problem).
	/// When --premarket runs and the snapshot has no contracts for a configured ticker (no open positions, so
	/// FetchQuotesWithHypotheticals short-circuited), this method bootstraps a chain fetch using one placeholder
	/// OCC symbol per ticker — same trick OpenCandidateEvaluator uses — so parity has data to work with.</summary>
	private static async Task<QuoteSnapshot?> ApplySpotOverridesAsync(AIScanSettings settings, AIConfig config, QuoteSnapshot snapshot, IQuoteSource quotes, DateTime now, CancellationToken cancellation)
	{
		var explicitOverrides = settings.ParseSpotOverrides();
		if (explicitOverrides.Count == 0 && !settings.Premarket) return snapshot;

		var merged = new Dictionary<string, decimal>(snapshot.Underlyings, StringComparer.OrdinalIgnoreCase);
		var options = snapshot.Options;
		var sources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		foreach (var (ticker, spot) in explicitOverrides)
		{
			merged[ticker] = spot;
			sources[ticker] = "--spot";
		}

		if (settings.Premarket)
		{
			var debug = string.Equals(config.LogLevel, "debug", StringComparison.OrdinalIgnoreCase);
			var needsParity = explicitOverrides.ContainsKey(config.Ticker) ? new List<string>() : new List<string> { config.Ticker };
			if (needsParity.Count > 0)
			{
				// Ensure the snapshot has contracts for every ticker we need parity on. Webull's live source
				// returns the full chain for any single OCC symbol, so one placeholder per ticker suffices.
				var tickersWithoutContracts = needsParity.Where(t => !options.Any(kv => ParsingHelpers.ParseOptionSymbol(kv.Key) is { } p && (string.Equals(p.Root, t, StringComparison.OrdinalIgnoreCase) || (ParsingHelpers.IsIndexMonthlyFragmentedRoot(p.Root) && ParsingHelpers.IsIndexMonthlyFragmentedRoot(t))))).ToList();
				if (tickersWithoutContracts.Count > 0)
				{
					var placeholders = new HashSet<string>(tickersWithoutContracts.Select(t => MatchKeys.OccSymbol(t, now.Date.AddDays(7), 1m, "C")), StringComparer.OrdinalIgnoreCase);
					var tickerSet = config.TickerSet();
					if (debug) Console.Error.WriteLine($"[debug] --premarket: bootstrap-fetching chain for {string.Join(",", tickersWithoutContracts)}.");
					var boot = await quotes.GetQuotesAsync(now, placeholders, tickerSet, cancellation);
					if (boot.Options.Count > 0)
					{
						var combined = new Dictionary<string, OptionContractQuote>(options, StringComparer.OrdinalIgnoreCase);
						foreach (var (k, v) in boot.Options) combined[k] = v;
						options = combined;
					}
				}
			}

			foreach (var ticker in needsParity)
			{
				var diagLines = new List<string>();
				var derived = PremarketSpotOverride.DeriveSpotFromParity(ticker, options, riskFreeRate: Pricing.OptionMath.RiskFreeRate, now, diag: line => diagLines.Add(line));
				if (derived == null)
				{
					Console.Error.WriteLine($"Error: --premarket: could not back-solve spot for {ticker} (no expiry had a strike with both call+put bid/ask or last-price).");
					foreach (var l in diagLines) Console.Error.WriteLine(l);
					Console.Error.WriteLine($"  Pass --spot {ticker}:PRICE to bypass.");
					return null;
				}
				if (debug) foreach (var l in diagLines) Console.Error.WriteLine($"[debug] {l}");
				merged[ticker] = derived.Value.Spot;
				sources[ticker] = $"parity K={derived.Value.AtmStrike:N0}, {derived.Value.Dte}d";
			}
		}

		var banner = string.Join(", ", sources.Keys
			.OrderBy(k => k)
			.Select(k => $"{Markup.Escape(k)} @ ${merged[k]:N2} ({sources[k]})"));
		if (banner.Length > 0) AnsiConsole.MarkupLine($"[bold yellow]Spot overrides:[/] {banner}");

		return new QuoteSnapshot(options, merged);
	}

	/// <summary>Theoretical scan: same opener pipeline as the live path, but the live quote source is
	/// replaced with the backtest's Black-Scholes pricer fed by an explicit spot override. Used to preview
	/// what the opener would propose at a given (asOf, spot) without needing a live chain — e.g. Sunday
	/// evening before a Monday open, or a "what if SPX gaps to 7500" stress check. No live positions or
	/// account state are pulled; the user supplies <c>--starting-cash</c> for proposal sizing.</summary>
	private static async Task<int> RunTheoreticalAsync(AIScanSettings settings, AIConfig config, CancellationToken cancellation)
	{
		var spotOverrides = settings.ParseSpotOverrides();
		var missing = spotOverrides.ContainsKey(config.Ticker) ? new List<string>() : new List<string> { config.Ticker };
		if (missing.Count > 0)
		{
			Console.Error.WriteLine($"Error: --spot must cover every configured ticker. Missing: {string.Join(", ", missing)}.");
			return 1;
		}

		var asOf = settings.ResolveAsOf();
		var tickerSet = config.TickerSet();

		var riskFreeTask = Backtest.HistoricalRateCache.FetchLiveOrLatestAsync(cancellation);
		var bars = new Backtest.HistoricalBarCache(offline: true);
		var smile = new Backtest.SmileIndexCache(offline: true);
		var ivProvider = new Backtest.BacktestIVProvider(bars, smile: smile);
		var dividendsByRoot = await new Backtest.HistoricalDividendCache(offline: true).BuildScheduleMapAsync(tickerSet, cancellation);
		var liveRate = await riskFreeTask;
		YahooOptionsClient.ApplyToOptionMath(liveRate);
		var quotes = new Backtest.BacktestQuoteSource(bars, ivProvider, riskFreeRate: liveRate, spotOverrides: spotOverrides, dividendsByRoot: dividendsByRoot);
		var priceCache = new Replay.HistoricalPriceCache(bars);

		// Cash sizing: prefer the live broker balance so proposals reflect what the user could actually
		// trade tomorrow. --starting-cash is an explicit override (e.g. "what if I had $50k instead?")
		// or a fallback when the broker is unreachable.
		decimal cash, accountValue;
		string cashSource;
		if (settings.StartingCash.HasValue)
		{
			cash = settings.StartingCash.Value;
			accountValue = settings.StartingCash.Value;
			cashSource = "override";
		}
		else
		{
			try
			{
				var account = AIContext.ResolveTradeAccount(config, settings.Account);
				var livePositions = new LivePositionSource(account);
				(cash, accountValue) = await livePositions.GetAccountStateAsync(asOf, cancellation);
				cashSource = "live broker";
			}
			catch (Exception ex)
			{
				Console.Error.WriteLine($"Error: could not fetch live account state ({ex.Message}). Pass --starting-cash <AMOUNT> to bypass the broker.");
				return 1;
			}
		}

		var spotLine = string.Join(", ", spotOverrides.OrderBy(kv => kv.Key).Select(kv => $"{Markup.Escape(kv.Key)} @ ${kv.Value:N2}"));
		AnsiConsole.MarkupLine($"[bold yellow]Theoretical scan[/]: {spotLine} | asOf {asOf:yyyy-MM-dd HH:mm} ET | cash ${cash:N2} ({cashSource})");
		AnsiConsole.MarkupLine("[dim]Black-Scholes pricing; VIX/HV from most recent settled data; no live chain. For planning only.[/]");
		AnsiConsole.WriteLine();

		// No live positions in theoretical mode — we score from a clean book regardless of any real
		// holdings the broker reports.
		var openPositions = new Dictionary<string, OpenPosition>(StringComparer.OrdinalIgnoreCase);

		var quoteSnapshot = await AIPipelineHelper.FetchQuotesWithHypotheticals(openPositions, tickerSet, asOf, quotes, config, cancellation);
		var technicalSignals = await AIPipelineHelper.ComputeTechnicalSignalsAsync(
			tickerSet, priceCache, config.Indicators.TechnicalFilter, asOf, cancellation);

		var ctx = new EvaluationContext(asOf, openPositions, quoteSnapshot.Underlyings, quoteSnapshot.Options, cash, accountValue, technicalSignals);
		var (_, openerExecutor, _, _) = AIContext.BuildAutoExecutors(config, settings.Account);

		var openCount = 0;
		var openerOrdersThisRun = 0;
		if (config.Opener.Enabled && settings.EmitOpenProposals)
		{
			var openSink = new OpenProposalSink(config.LogLevel, config.Ticker, config.Strategy, mode: "scan", suggestPricing: settings.Pricing, ascii: settings.UseTextOutput);
			var openEvaluator = new OpenCandidateEvaluator(config, quotes, settings.Pricing, priceCache, backtestMode: true, dividendsByRoot: dividendsByRoot, showAllScores: settings.All, placeEventVetoed: settings.SubmitOverride);
			var openResults = await openEvaluator.EvaluateAsync(ctx, cancellation);
			for (var i = 0; i < openResults.Count; i++) openSink.Emit(openResults[i], rank: i + 1);
			openCount = openResults.Count;
			// Theoretical mode bypasses the management executor — no live positions in scope, so the
			// rule engine had nothing to react to. Opener executor still fires so the user can validate
			// open-order placement off-hours against a sandbox account.
			if (openerExecutor != null)
				openerOrdersThisRun = await openerExecutor.HandleAsync(openResults, openPositions, asOf, cancellation, bypassDailyCap: settings.SubmitOverride, log: openSink);
		}

		var execSuffix = openerExecutor != null ? $" | opener auto-execute: {openerOrdersThisRun} order(s) acted on" : "";
		AnsiConsole.MarkupLine($"[dim]Theoretical tick complete: {openCount} open proposal(s) emitted{execSuffix}[/]");
		return 0;
	}
}

/// <summary>`ai replay` — historical replay against orders.jsonl with agreement analysis.</summary>
internal sealed class AIReplaySettings : AISingleTickerSubcommandSettings
{
	[CommandOption("--since <DATE>")]
	[Description("Start date YYYY-MM-DD. Default: earliest fill.")]
	public string? Since { get; set; }

	[CommandOption("--until <DATE>")]
	[Description("End date YYYY-MM-DD. Default: latest fill.")]
	public string? Until { get; set; }

	[CommandOption("--granularity <LEVEL>")]
	[Description("daily or hourly. Default: daily.")]
	public string Granularity { get; set; } = "daily";

	public override ValidationResult Validate()
	{
		var baseResult = base.Validate();
		if (!baseResult.Successful) return baseResult;

		if (Since != null && !DateTime.TryParseExact(Since, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
			return ValidationResult.Error($"--since: must be YYYY-MM-DD, got '{Since}'");
		if (Until != null && !DateTime.TryParseExact(Until, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
			return ValidationResult.Error($"--until: must be YYYY-MM-DD, got '{Until}'");
		if (Granularity != "daily" && Granularity != "hourly")
			return ValidationResult.Error($"--granularity: must be 'daily' or 'hourly', got '{Granularity}'");
		return ValidationResult.Success();
	}
}

internal sealed class AIReplayCommand : AsyncCommand<AIReplaySettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, AIReplaySettings settings, CancellationToken cancellation)
		=> await AITextOutput.RunAsync(settings, "AIReplay", async () =>
	{
		var config = AIContext.ResolveConfig(settings);
		if (config == null) return 1;


		// Load all historical trades using the existing pipeline.
		var reportSettings = new ReportSettings();
		var (trades, feeLookup, err) = ReportCommand.LoadTrades(reportSettings);
		if (err != 0) return err;

		var since = settings.Since != null
			? DateTime.ParseExact(settings.Since, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
			: trades.Count > 0 ? trades.Min(t => t.Timestamp).Date : DateTime.Today;
		var until = settings.Until != null
			? DateTime.ParseExact(settings.Until, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
			: trades.Count > 0 ? trades.Max(t => t.Timestamp).Date : DateTime.Today;

		// Build historical price cache and IV back-solver seeded with user's option fills.
		var priceCache = new Replay.HistoricalPriceCache();
		var ivSolver = new Replay.IVBackSolver();
		foreach (var t in trades.Where(t => t.Asset == Asset.Option))
		{
			var occ = t.MatchKey.StartsWith("option:") ? t.MatchKey[7..] : t.MatchKey;
			var parsed = ParsingHelpers.ParseOptionSymbol(occ);
			if (parsed == null) continue;
			var spot = await priceCache.GetCloseAsync(parsed.Root, t.Timestamp.Date, cancellation);
			if (!spot.HasValue) continue;
			ivSolver.RegisterFill(occ, t.Timestamp, t.Price, spot.Value);
		}

		var positions = new Sources.ReplayPositionSource(trades, feeLookup);
		var quotes = new Sources.ReplayQuoteSource(priceCache, ivSolver, riskFreeRate: Pricing.OptionMath.RiskFreeRate);

		var runner = new Replay.ReplayRunner(config, positions, quotes, trades, priceCache);
		return await runner.RunAsync(since, until, settings.Granularity, cancellation);
	});
}

/// <summary>`ai backtest` — simulate opening/managing positions from scratch over a historical window
/// using the AI rules + opener. No real fills involved; produces simulated P&L for rule tuning.</summary>
internal sealed class AIBacktestSettings : AISingleTickerSubcommandSettings
{
	[CommandOption("--since <DATE>")]
	[Description("Start date YYYY-MM-DD. Default: Jan 1 of current year.")]
	public string? Since { get; set; }

	[CommandOption("--until <DATE>")]
	[Description("End date YYYY-MM-DD. Default: today.")]
	public string? Until { get; set; }

	[CommandOption("--starting-cash <AMOUNT>")]
	[Description("Starting cash balance. Default: 10000.")]
	public decimal StartingCash { get; set; } = 10000m;

	[CommandOption("--quote-db <PATH>")]
	[Description("Override the SQLite quote-store path (default data/quotes.db). For ad-hoc runs against an alternate store; the canonical DB is built/kept current by scripts/import_quotes_sqlite.py + the daily backfill.")]
	public string? QuoteDb { get; set; }

	[CommandOption("--fee-per-contract <AMOUNT>")]
	[Description("Per-leg-contract commission. Defaults from ticker: $1.14 for SPX/SPXW (and other cash-settled indexes), $0.55 for XSP, $1.30 for NDX, $0.05 for everything else (Webull ETFs/equities incl. IWM).")]
	public decimal? FeePerContract { get; set; }

	[CommandOption("--scan-stride <N>")]
	[Description("Open-scan minute stride: evaluate every Nth minute for entries. Default 1 (every minute), matching live watch's per-tick cadence — coarser strides alias past the minutes where a marginal score crosses minScoreToOpen and silently under-count opens vs reality. Raise N to speed up multi-year sweeps (~Nx fewer candidate enumerations) at the cost of missing single-minute threshold crossings.")]
	public int ScanStride { get; set; } = 1;

	[CommandOption("--cadence <MINUTES>")]
	[Description("Cascade strategies (opener.cascade) only: minutes between cascade readings, from the opener's earliest entry time to its latest. Default 1 (every minute, as live reads). A coarser grid is faster but a setup confirms only at the first grid instant it shows at, so it misses confirmations that last less than the cadence and enters later than live.")]
	public int Cadence { get; set; } = 1;

	[CommandOption("--recache")]
	[Description("Cascade strategies only: ignore the stored cascade readings (data/cascade-cache) and replay every session again. Needed only after re-backfilling past sessions in the quote store; a new build or changed chain/tape files are detected on their own.")]
	public bool Recache { get; set; }


	[CommandOption("--iv-hv-premium <RATIO>")]
	[Description("IV/HV multiplier for non-SPY tickers (SPY uses real VIX). Default: 1.15.")]
	public decimal IvHvPremium { get; set; } = 1.15m;

	[CommandOption("--smile <MODE>")]
	[Description("Volatility smile model: 'off' (flat IV across strikes) or 'static' (quadratic skew + curvature, ticker-class defaults). Default: static.")]
	public string Smile { get; set; } = "static";

	[CommandOption("--top-per-step <N>")]
	[Description("Maximum new opens per trading day. Default: 1.")]
	public int TopPerStep { get; set; } = 1;

	[CommandOption("--show-fills")]
	[Description("Print per-fill ledger in addition to the summary.")]
	public bool ShowFills { get; set; }

	[CommandOption("--fills-jsonl <PATH>")]
	[Description("Also write each fill as a JSON line to the given path. Useful for parameter-sweep scripts that need structure mix / per-trade P&L without scraping the Spectre table (which wraps under piped stdout). Independent of --show-fills.")]
	public string? FillsJsonlPath { get; set; }

	[CommandOption("--book-cmd")]
	[Description("After the run, print a ready-to-paste `wa report --source none --trade` command reconstructing the whole window's book from the fill ledger — every fill becomes a ';'-separated leg group priced at its executed fill. With no real trade history loaded, open positions mark to current quotes while closed lineages' offsetting legs net to realized P&L, so the combined book equals the backtest's total P&L. Independent of --show-fills.")]
	public bool BookCmd { get; set; }

	[CommandOption("--replay")]
	[Description("Replay mode: skip the opener and seed the book from the live proposal log (data/ai-proposals.<TICKER>.<strategy>.jsonl). Per trading day, the first non-informational open proposal recorded at/after 09:30 ET books at its recorded qty and vendor-quote submit price (tick-rounded like the auto-executor's limit; no entry slippage or re-pricing) — then the management rules, intraday triggers, and expiry settlement run as normal. Reconstructs what the live/simulated opener actually proposed over [[--since, --until]]; combine with --book-cmd for the matching `wa report` line.")]
	public bool Replay { get; set; }

	[CommandOption("--opens <FILLS>")]
	[Description("Skip the opener and book a prior backtest's opens from its --fills-jsonl ledger: same minute, legs, qty and booked prices (slippage re-applied), then this run's management rules, triggers and settlement run as normal. For exit-rule sweeps: the opener (most of the run time) is paid once by the source run. Exact only while the opens don't depend on the exits — held-position gates still read the book — so check a new exit rule once against a full run.")]
	public string? OpensPath { get; set; }

	[CommandOption("--split")]
	[Description("Book split structures (DoubleCalendar/DoubleDiagonal/DiagonalVertical/CalendarVertical) as their TWO combo orders — independent positions managed against their own debits, exactly how Webull holds them live. Default off books each structure whole, so take-profit/stop-loss see the combined mark. A/B knob for split-half vs whole-structure exit policy; friction and fees are identical across modes.")]
	public bool Split { get; set; }

	[CommandOption("--oracle")]
	[Description("Research mode (by-design lookahead): the minute loop evaluates every minute of the trading day, forward-simulates each proposal to expiry using known daily close intrinsic, and opens the minute whose proposal yields the highest realized P&L. Produces an upper bound on strategy performance with perfect timing. Not realistic — use to size the gap between the current realistic scan and a theoretical ceiling.")]
	public bool Oracle { get; set; }

	[CommandOption("--profile")]
	[Description("Print a per-step timing breakdown (rules, settle, opener minute loop, intraday triggers, MTM) at the end of the run. Useful when a recent change made the backtest noticeably slower.")]
	public bool Profile { get; set; }

	[CommandOption("--bias-drift <VALUE>")]
	[Description("Override opener.weights.biasDrift for this run (after the per-ticker config merge). Useful for ad-hoc parameter exploration without copying the config file. Range typically 1.0–1.5 for SPXW.")]
	public decimal? BiasDriftOverride { get; set; }

	[CommandOption("--min-score-to-open <VALUE>")]
	[Description("Override opener.minScoreToOpen for this run (after the per-ticker config merge). Lowering opens more days; raising fires only on high-conviction setups. Range typically 0.0–0.20.")]
	public decimal? MinScoreToOpenOverride { get; set; }

	[CommandOption("--intraday-tape-weight <VALUE>")]
	[Description("Override opener.weights.intradayTape for this run. 0.0 = pure macro bias; 1.0 = pure intraday tape. Must be between 0 and 1 inclusive.")]
	public decimal? IntradayTapeWeightOverride { get; set; }

	[CommandOption("--gex-bias-pull <VALUE>")]
	[Description("Override opener.weights.gexBiasPull for this run (the GEX magnet's grid-shift strength; 0 disables). Sweep knob for validating the GEX signal: e.g. 0, 0.25, 0.5, 1.0. Must be = 0.")]
	public decimal? GexBiasPullOverride { get; set; }

	[CommandOption("--gamma-regime <VALUE>")]
	[Description("Override opener.weights.gammaRegime for this run (net-gamma regime tilt: boosts long-vol structures in negative gamma, short-vol in positive; 0 disables). Sweep knob for the GEX regime signal alongside --gex-bias-pull.")]
	public decimal? GammaRegimeOverride { get; set; }

	[CommandOption("--max-pain <VALUE>")]
	[Description("Override opener.weights.maxPainBiasPull for this run (max-pain magnet grid-shift strength, sibling of --gex-bias-pull; 0 disables).")]
	public decimal? MaxPainBiasPullOverride { get; set; }

	[CommandOption("--intraday-w0 <VALUE>")]
	[Description("Enable the DTE-aware intraday-tape curve and set its 0DTE blend weight (opener.intradayTapeDteCurve.weightAt0Dte). 1.0 = a 0DTE trade reads direction purely from the live tape; 0.0 = pure macro. Must be 0 to 1 inclusive. Sweep knob for the 0DTE flat-day fix.")]
	public decimal? IntradayW0Override { get; set; }

	[CommandOption("--long-conviction <VALUE>")]
	[Description("Set opener.longConvictionGate.weight: penalty depth for low-conviction long-premium trades (long call/put, debit verticals). 0 = off (no de-rating); 0.8 = a zero-conviction long scores 0.2x. De-rates flat-day directional coin-flips. Must be 0 to 1 inclusive.")]
	public decimal? LongConvictionOverride { get; set; }

	[CommandOption("--open-after <HH:mm>")]
	[Description("Set opener.earliestEntryTimeEt: withhold opens until this ET time (\"HH:mm\", e.g. 10:00) so the intraday tape forms and blends into the bias before the directional read commits. Empty/omitted = 09:30 open. Sweep knob for delayed-entry research.")]
	public string? OpenAfterOverride { get; set; }

	[CommandOption("--open-before <HH:mm>")]
	[Description("Set opener.latestEntryTimeEt: suppress opens AFTER this ET time (\"HH:mm\", e.g. 09:40) — the tail-of-session mirror of --open-after (the diagonal entry edge decays after ~09:40). Enforced by the backtest and the `wa ai watch` loop; `wa ai scan --submit` deliberately ignores it. Empty/omitted = no cutoff.")]
	public string? OpenBeforeOverride { get; set; }

	[CommandOption("--enable-structure <NAME>")]
	[Description("Force-enable a structure for this run (repeatable). Names: longCalendar, doubleCalendar, longDiagonal, doubleDiagonal, ironButterfly, ironCondor, shortVertical, longCallPut, longVertical. Sets the structure's Enabled=true on top of the merged config; doesn't disable other enabled structures.")]
	public string[] EnableStructures { get; set; } = Array.Empty<string>();

	[CommandOption("--tp-pct <VALUE>")]
	[Description("Override rules.takeProfit.profitTargetPctOfPremium for this run: close on any day once mark profit reaches this fraction of the entry premium (debit paid or credit received; e.g. 0.20 = +20%). 0 = take-profit off. Sweep knob for the take-profit %. Must be = 0.")]
	public decimal? TpPctOverride { get; set; }

	[CommandOption("--lots <N>")]
	[Description("Fixed contracts per trade (sizing-neutral). Every open trades exactly N contracts and the cash/reserve gates are bypassed, so terminal P&L is the additive sum of per-trade results instead of a compounding curve — use this to measure per-trade edge (expectancy, profit factor) without the position-sizing feedback loop. Also OVERRIDES the recorded quantity under --replay (which otherwise opens at the live proposal's size), so a replay run can be compared per-lot / at a fixed size against a normal backtest. Omit for normal equity-scaled sizing (or, under --replay, the live-recorded size).")]
	public int? Lots { get; set; }

	[CommandOption("--cross <FRACTION>")]
	[Description("Fill model between mid and bid/ask: each leg fills this fraction of its half-spread away from mid (0 = mid, 1 = bid/ask; e.g. 0.25 for a combo limit that usually fills a little past mid). Requires --pricing mid. Every same-expiry multi-leg fill is also held strictly inside the structure's expiry-payoff range in all modes, so a credit can never reach the wing width. Range 0..1.")]
	public decimal? Cross { get; set; }

	[CommandOption("--sl <VALUE>")]
	[Description("Override rules.stopLoss.pctOfMaxLoss for this run. 1.0 = SL effectively off (ride to expiry/settlement); 0.5 = cut at half of max loss. Range 0..1.")]
	public decimal? SlOverride { get; set; }

	[CommandOption("--exhaust <VALUE>")]
	[Description("Override rules.stopLoss.thetaExhaustShortMid for this run: close an underwater cross-expiry position once every early short leg's mid has decayed to ≤ this per-share floor with ≥ 1 day to short expiry (theta capture exhausted — the structure can no longer earn its way back). 0 = off. Sweep knob for the theta-exhaustion stop; independent of --sl and of opener scoring.")]
	public decimal? ExhaustOverride { get; set; }

	public override ValidationResult Validate()
	{
		var baseResult = base.Validate();
		if (!baseResult.Successful) return baseResult;
		if (Cross is < 0m or > 1m)
			return ValidationResult.Error($"--cross: must be in [0, 1], got {Cross}");
		if (Cadence < 1 || Cadence > 390)
			return ValidationResult.Error($"--cadence: must be in [1, 390] minutes, got {Cadence}");
		if (Cross.HasValue && SuggestionPricing.Normalize(Pricing) != SuggestionPricing.Mid)
			return ValidationResult.Error("--cross: requires --pricing mid (bidask already crosses the full spread)");
		if (TpPctOverride.HasValue && TpPctOverride.Value < 0m)
			return ValidationResult.Error($"--tp-pct: must be ≥ 0, got {TpPctOverride}");
		if (SlOverride.HasValue && (SlOverride.Value <= 0m || SlOverride.Value > 1m))
			return ValidationResult.Error($"--sl: must be in (0, 1], got {SlOverride}");
		if (ExhaustOverride.HasValue && ExhaustOverride.Value < 0m)
			return ValidationResult.Error($"--exhaust: must be ≥ 0, got {ExhaustOverride}");
		if (Lots.HasValue && Lots.Value < 1)
			return ValidationResult.Error($"--lots: must be = 1, got {Lots}");
		if (Since != null && !DateTime.TryParseExact(Since, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
			return ValidationResult.Error($"--since: must be YYYY-MM-DD, got '{Since}'");
		if (Until != null && !DateTime.TryParseExact(Until, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
			return ValidationResult.Error($"--until: must be YYYY-MM-DD, got '{Until}'");
		if (StartingCash <= 0m) return ValidationResult.Error($"--starting-cash: must be > 0, got {StartingCash}");
		if (FeePerContract.HasValue && FeePerContract.Value < 0m) return ValidationResult.Error($"--fee-per-contract: must be = 0, got {FeePerContract}");
		if (IvHvPremium <= 0m) return ValidationResult.Error($"--iv-hv-premium: must be > 0, got {IvHvPremium}");
		if (Smile != "off" && Smile != "static")
			return ValidationResult.Error($"--smile: must be 'off' or 'static', got '{Smile}'");
		if (TopPerStep < 1) return ValidationResult.Error($"--top-per-step: must be = 1, got {TopPerStep}");
		if (BiasDriftOverride.HasValue && BiasDriftOverride.Value < 0m)
			return ValidationResult.Error($"--bias-drift: must be = 0, got {BiasDriftOverride}");
		if (IntradayTapeWeightOverride.HasValue && (IntradayTapeWeightOverride.Value < 0m || IntradayTapeWeightOverride.Value > 1m))
			return ValidationResult.Error($"--intraday-tape-weight: must be in [0, 1], got {IntradayTapeWeightOverride}");
		if (GexBiasPullOverride.HasValue && GexBiasPullOverride.Value < 0m)
			return ValidationResult.Error($"--gex-bias-pull: must be = 0, got {GexBiasPullOverride}");
		if (GammaRegimeOverride.HasValue && GammaRegimeOverride.Value < 0m)
			return ValidationResult.Error($"--gamma-regime: must be = 0, got {GammaRegimeOverride}");
		if (MaxPainBiasPullOverride.HasValue && MaxPainBiasPullOverride.Value < 0m)
			return ValidationResult.Error($"--max-pain: must be = 0, got {MaxPainBiasPullOverride}");
		if (IntradayW0Override.HasValue && (IntradayW0Override.Value < 0m || IntradayW0Override.Value > 1m))
			return ValidationResult.Error($"--intraday-w0: must be in [0, 1], got {IntradayW0Override}");
		if (LongConvictionOverride.HasValue && (LongConvictionOverride.Value < 0m || LongConvictionOverride.Value > 1m))
			return ValidationResult.Error($"--long-conviction: must be in [0, 1], got {LongConvictionOverride}");
		if (!string.IsNullOrWhiteSpace(OpenAfterOverride) && !ParsingHelpers.TryParseClockTime(OpenAfterOverride, out _))
			return ValidationResult.Error($"--open-after: must be HH:mm, got '{OpenAfterOverride}'");
		if (!string.IsNullOrWhiteSpace(OpenBeforeOverride) && !ParsingHelpers.TryParseClockTime(OpenBeforeOverride, out _))
			return ValidationResult.Error($"--open-before: must be HH:mm, got '{OpenBeforeOverride}'");
		if (Replay && Oracle)
			return ValidationResult.Error("--replay: incompatible with --oracle (replay books the recorded opens; oracle searches for its own)");
		if (OpensPath != null && (Replay || Oracle))
			return ValidationResult.Error("--opens: incompatible with --replay and --oracle (each supplies its own opens)");
		return ValidationResult.Success();
	}
}

internal sealed class AIBacktestCommand : AsyncCommand<AIBacktestSettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, AIBacktestSettings settings, CancellationToken cancellation)
		=> await AITextOutput.RunAsync(settings, "AIBacktest", async () =>
	{
		var config = AIContext.ResolveConfig(settings);
		if (config == null) return 1;

		config.Ticker = settings.Ticker.ToUpperInvariant();

		// Apply per-run CLI overrides on top of the merged config. Used by parameter sweeps
		// to vary one knob at a time without maintaining N config-file copies (the per-ticker
		// override file only contains diffs, so a copy-and-tweak approach loses the base config's
		// scoring weights at load time — these flags sidestep that by mutating the already-merged
		// in-memory config).
		if (settings.BiasDriftOverride.HasValue) config.Opener.Weights.BiasDrift = settings.BiasDriftOverride.Value;
		if (settings.MinScoreToOpenOverride.HasValue) config.Opener.MinScoreToOpen = settings.MinScoreToOpenOverride.Value;
		if (settings.IntradayTapeWeightOverride.HasValue) config.Opener.Weights.IntradayTape = settings.IntradayTapeWeightOverride.Value;
		if (settings.GexBiasPullOverride.HasValue) config.Opener.Weights.GexBiasPull = settings.GexBiasPullOverride.Value;
		if (settings.GammaRegimeOverride.HasValue) config.Opener.Weights.GammaRegime = settings.GammaRegimeOverride.Value;
		if (settings.MaxPainBiasPullOverride.HasValue) config.Opener.Weights.MaxPainBiasPull = settings.MaxPainBiasPullOverride.Value;
		if (settings.IntradayW0Override.HasValue)
		{
			config.Opener.IntradayTapeDteCurve.Enabled = true;
			config.Opener.IntradayTapeDteCurve.WeightAt0Dte = settings.IntradayW0Override.Value;
		}
		if (settings.LongConvictionOverride.HasValue) config.Opener.LongConvictionGate.Weight = settings.LongConvictionOverride.Value;
		if (!string.IsNullOrWhiteSpace(settings.OpenAfterOverride)) config.Opener.EarliestEntryTimeEt = settings.OpenAfterOverride;
		if (!string.IsNullOrWhiteSpace(settings.OpenBeforeOverride)) config.Opener.LatestEntryTimeEt = settings.OpenBeforeOverride;
		if (settings.TpPctOverride.HasValue)
		{
			config.Rules.TakeProfit.ProfitTargetPctOfPremium = settings.TpPctOverride.Value;
			// Also ARM the rule. Setting the percentage alone was a silent no-op on any config with
			// rules.takeProfit.enabled=false: the run came back byte-identical to the baseline and looked
			// like "take-profit makes no difference" when in fact take-profit never ran. A sweep flag that
			// can silently do nothing is worse than no flag. Pass --tp-pct 0 to disable instead.
			config.Rules.TakeProfit.Enabled = settings.TpPctOverride.Value > 0m;
		}
		if (settings.SlOverride.HasValue)
		{
			// Three writes, not one. The flag's own description says it overrides rules.stopLoss.pctOfMaxLoss,
			// but it only ever wrote the opener's realized-EV copy — so on a config with stopLoss disabled it
			// silently re-ranked candidates without ever arming an exit, and the sweep came back with
			// "Closes (rules) 0" and a P&L that moved only because the SCORER's EV model had changed. Same
			// class of silent no-op as --tp-pct above. --sl 1.0 still means "no stop" (ride to settlement).
			config.Opener.RealizedExpectancy.StopLossPctOfMaxLoss = settings.SlOverride.Value;
			config.Rules.StopLoss.PctOfMaxLoss = settings.SlOverride.Value;
			config.Rules.StopLoss.Enabled = settings.SlOverride.Value < 1m;
		}
		if (settings.ExhaustOverride.HasValue) config.Rules.StopLoss.ThetaExhaustShortMid = settings.ExhaustOverride.Value;
		foreach (var name in settings.EnableStructures)
		{
			switch (name.ToLowerInvariant())
			{
				case "longcalendar": config.Opener.Structures.LongCalendar.Enabled = true; break;
				case "doublecalendar": config.Opener.Structures.DoubleCalendar.Enabled = true; break;
				case "longdiagonal": config.Opener.Structures.LongDiagonal.Enabled = true; break;
				case "doublediagonal": config.Opener.Structures.DoubleDiagonal.Enabled = true; break;
				case "ironbutterfly": config.Opener.Structures.IronButterfly.Enabled = true; break;
				case "ironcondor": config.Opener.Structures.IronCondor.Enabled = true; break;
				case "condor": config.Opener.Structures.Condor.Enabled = true; break;
				case "shortvertical": config.Opener.Structures.ShortVertical.Enabled = true; break;
				case "longcallput": config.Opener.Structures.LongCallPut.Enabled = true; break;
				case "longvertical": config.Opener.Structures.LongVertical.Enabled = true; break;
				default:
					Console.Error.WriteLine($"Warning: --enable-structure '{name}' is not a recognized structure name; ignoring.");
					break;
			}
		}


		var since = settings.Since != null
			? DateTime.ParseExact(settings.Since, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
			: new DateTime(DateTime.Today.Year, 1, 1);
		var until = settings.Until != null
			? DateTime.ParseExact(settings.Until, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
			: DateTime.Today;

		// Proposal-replay mode: load the window's live-recorded opens up front — MinScoreToOpen must be the
		// post-override value (the informational fallback for pre-`informational`-field records compares against it).
		IReadOnlyList<Backtest.ProposalReplayOpen>? replayOpens = null;
		if (settings.Replay)
		{
			var proposalPath = ProposalLog.ResolvedPath(config.Ticker, config.Strategy);
			if (!File.Exists(proposalPath))
			{
				Console.Error.WriteLine($"Error: proposal log not found at '{proposalPath}'. Replay mode reads the log `wa ai watch`/`wa ai scan` writes for this ticker+strategy.");
				return 1;
			}
			var (loadedOpens, loadWarnings) = Backtest.ProposalReplayLoader.Load(proposalPath, since, until, config.Opener);
			foreach (var w in loadWarnings) Console.Error.WriteLine($"Warning: {w}");
			if (loadedOpens.Count == 0)
			{
				Console.Error.WriteLine($"Error: no qualifying open proposals in [{since:yyyy-MM-dd} → {until:yyyy-MM-dd}] in '{proposalPath}'.");
				return 1;
			}
			replayOpens = loadedOpens;
			AnsiConsole.MarkupLine($"[cyan]Proposal replay:[/] {loadedOpens.Count} open(s) from {Markup.Escape(proposalPath)} — opener disabled, entries at recorded submit prices.");
		}
		else if (settings.OpensPath != null)
		{
			var opensPath = Path.GetFullPath(settings.OpensPath);
			if (!File.Exists(opensPath))
			{
				Console.Error.WriteLine($"Error: --opens: fills ledger not found at '{opensPath}'.");
				return 1;
			}
			var (loadedOpens, loadWarnings) = Backtest.FillsReplayLoader.Load(opensPath, since, until);
			foreach (var w in loadWarnings) Console.Error.WriteLine($"Warning: {w}");
			replayOpens = loadedOpens;
			AnsiConsole.MarkupLine($"[cyan]Opens replay:[/] {loadedOpens.Count} open(s) from {Markup.Escape(opensPath)} — opener disabled, entries at booked prices.");
		}

		// Backtest is offline — the caches MUST already cover [since, until]. Run `wa ai history <ticker>` first.
		var bars = new Backtest.HistoricalBarCache(offline: true);

		if (!await bars.HasCoverageAsync(config.Ticker, since, until, cancellation))
		{
			Console.Error.WriteLine($"Error: missing bar history for {config.Ticker} in [{since:yyyy-MM-dd} → {until:yyyy-MM-dd}]. Run: wa ai history {config.Ticker}");
			return 1;
		}
		// VIX-driven tickers (SPX family) need a VIX bar history for ATM IV and a CBOE SMILE history
		// for per-day smile scaling. VIX1D (=1 DTE) and VIX9D (=9 DTE) anchor short-dated ATM IV at
		// the appropriate term. All ride along with the strategy ticker's history command
		// (wa ai history SPXW/SPX/XSP/SPY pulls VIX, VIX1D, VIX9D, and SMILE).
		var vixDriven = new[] { "SPY", "SPX", "SPXW", "XSP" };
		var smile = new Backtest.SmileIndexCache(offline: true);
		if (vixDriven.Contains(config.Ticker, StringComparer.OrdinalIgnoreCase))
		{
			if (!await bars.HasCoverageAsync("VIX", since, until, cancellation))
			{
				Console.Error.WriteLine($"Error: missing VIX history in [{since:yyyy-MM-dd} → {until:yyyy-MM-dd}]. Run: wa ai history {settings.Ticker}");
				return 1;
			}
			if (!await bars.HasCoverageAsync("VIX9D", since, until, cancellation))
			{
				Console.Error.WriteLine($"Error: missing VIX9D history in [{since:yyyy-MM-dd} → {until:yyyy-MM-dd}]. Run: wa ai history {settings.Ticker}");
				return 1;
			}
			// VIX1D launched 2023-04-24. For windows that start before that date, partial coverage is
			// expected — the IV provider falls back to VIX9D / VIX for missing dates. Warn loudly so
			// the user knows their pre-launch backtest is using a longer-term anchor than ideal, but
			// don't fail the run. Inside the launch window, treat missing data as a cache problem.
			var vix1DLaunch = new DateTime(2023, 4, 24);
			var vix1DWindowStart = since < vix1DLaunch ? vix1DLaunch : since;
			if (vix1DWindowStart <= until && !await bars.HasCoverageAsync("VIX1D", vix1DWindowStart, until, cancellation))
			{
				Console.Error.WriteLine($"Warning: missing VIX1D history in [{vix1DWindowStart:yyyy-MM-dd} → {until:yyyy-MM-dd}]. 0DTE pricing will fall back to VIX9D. Run: wa ai history {settings.Ticker}");
			}
			if (!await smile.HasCoverageAsync(since, until, cancellation))
			{
				Console.Error.WriteLine($"Error: missing CBOE SMILE history in [{since:yyyy-MM-dd} → {until:yyyy-MM-dd}]. Run: wa ai history {settings.Ticker}");
				return 1;
			}
		}

		var closes = new Replay.HistoricalPriceCache(bars);
		var ivProvider = new Backtest.BacktestIVProvider(bars, ivHvPremium: settings.IvHvPremium, smileEnabled: settings.Smile == "static", smile: smile);
		// Historical dividend schedules (data/dividends/<TICKER>.csv, populated by `wa ai history`) make the
		// parametric reprice dividend-aware, matching the live feed. Offline read; absent files
		// (non-payers, index roots) leave that root unadjusted. Built over the full ticker set so any
		// hypothetical/secondary root the opener touches is covered.
		var dividends = new Backtest.HistoricalDividendCache(offline: true);
		var dividendsByRoot = await dividends.BuildScheduleMapAsync(config.TickerSet(), cancellation);
		// Historical ^IRX closes (data/rates/IRX.csv, populated by `wa ai history`) — the runner pins
		// OptionMath.RiskFreeRate to the prior close per trading day, so IV back-solves and scorer BS
		// price at the rate that actually prevailed instead of a hardcoded constant.
		var rateHistory = await new Backtest.HistoricalRateCache(offline: true).GetAsync(cancellation);
		if (rateHistory.Count == 0)
			Console.Error.WriteLine("Warning: no historical risk-free rates at data/rates/IRX.csv (run `wa ai history` to populate) — the whole window prices at the compile-time default rate.");
		// Per-day full-chain OI (data/oi) — makes the GEX / max-pain factors computable in the backtest.
		var oiCache = new Backtest.ChainSnapshotOiCache();
		// Price foundation = real minute NBBO (data/quotes). The parametric source (BS + IV + smile, NO
		// captured-bar overlay) answers ONLY the counterfactual reprices real NBBO can't — intraday SL/TP
		// brackets and the profit projector price legs at a hypothetical spot. It is never a price foundation.
		var parametric = new Backtest.BacktestQuoteSource(bars, ivProvider, dividendsByRoot: dividendsByRoot, oiCache: oiCache);
		// A strictly-0DTE strategy only ever queries same-day-expiry quotes, so the store can skip parsing
		// the 45DTE?1DTE tail that shares each expiry file (a big cold-load win for SPY, whose files carry
		// the QuickDC/DC chain). Safe only when every enabled structure is 0DTE AND no roll-to-future rule
		// is active (a roll could otherwise query a later expiry the filter would have dropped).
		var sameDayExpiryOnly = config.Opener.Structures.MaxDteAcrossEnabled() == 0
			&& !config.Rules.DefensiveRoll.Enabled
			&& !config.Rules.RollShortOnExpiry.Enabled
			&& !(config.Rules.CloseBeforeShortExpiry.Enabled && config.Rules.CloseBeforeShortExpiry.RollPastBreakEven);
		// Replayed legs come from the log, not the enabled-structure config — the filter is only safe when
		// every replayed leg actually expires on its own open date.
		if (replayOpens != null)
			sameDayExpiryOnly = sameDayExpiryOnly && replayOpens.All(o => o.Legs.All(l => ParsingHelpers.ParseOptionSymbol(l.Symbol)?.ExpiryDate.Date == o.OpenEt.Date));
		// SQLite is the only quote store. --quote-db overrides the path; otherwise the canonical data/quotes.db.
		var quoteDbPath = settings.QuoteDb ?? Program.ResolvePath("data/quotes.db");
		if (!File.Exists(quoteDbPath))
		{
			Console.Error.WriteLine($"Error: SQLite quote store not found at '{quoteDbPath}'. Build it with scripts/import_quotes_sqlite.py; the daily backfill (scripts/daily_backfill.sh) keeps it current.");
			return 1;
		}
		var quoteStore = new Backtest.QuoteStoreCache(quoteDbPath, since: since, until: until, sameDayExpiryOnly: sameDayExpiryOnly);
		// Real minute NBBO is the only fill foundation (parametric covers counterfactuals only), so an empty
		// window prices nothing and silently reports no fills — indistinguishable from "the strategy declined
		// to trade". Warn explicitly: the usual cause is running --since <today> before the evening backfill
		// (scripts/daily_backfill.sh, ~19:00 ET) has landed the day's quotes.
		if (!quoteStore.HasAnyQuoteInWindow(config.Ticker, since, until))
			Console.Error.WriteLine($"Warning: no real NBBO quotes for {config.Ticker} in [{since:yyyy-MM-dd} → {until:yyyy-MM-dd}] (data/quotes) — the backtest will price nothing and report no fills. The evening backfill (scripts/daily_backfill.sh) lands the current day's quotes after ~19:00 ET; re-run once it has completed.");
		// One disk-only minute-bar cache shared by the runner (tape, minute walks) and the quote source (its default
		// spot at the book instant), so both read the same bars.
		var intradayBars = new Replay.IntradayBarCache(Backtest.BacktestRunner.NoopIntradayFetcher);
		Backtest.IBacktestQuoteSource quotes = new Backtest.QuotesQuoteSource(
			bars, quoteStore, parametric, dividendsByRoot: dividendsByRoot, oiCache: oiCache,
			openerConfig: config.Opener, defaultIv: config.Indicators.IvDefaultPct, strikeStep: config.Indicators.StrikeStep, intradayBars: intradayBars);

		var feePerContract = settings.FeePerContract ?? Backtest.SimulatedBook.DefaultFeePerContractFor(settings.Ticker);
		var book = new Backtest.SimulatedBook(settings.StartingCash, feePerContract, config.Opener.RealizedExpectancy);
		var positions = new Backtest.BacktestPositionSource(book, quotes);
		var runner = new Backtest.BacktestRunner(config, book, positions, quotes, bars, closes, settings.TopPerStep, oracle: settings.Oracle, profile: settings.Profile, fixedContracts: settings.Lots, pricingMode: settings.Pricing, cross: settings.Cross, scanStride: settings.ScanStride, cascadeCadenceMinutes: settings.Cadence, cascadeRecache: settings.Recache, dividendsByRoot: dividendsByRoot, splitStructures: settings.Split, replayOpens: replayOpens, rateHistory: rateHistory, intradayBars: intradayBars);

		AnsiConsole.MarkupLine($"[bold]Backtest:[/] {since:yyyy-MM-dd} → {until:yyyy-MM-dd} | ticker {Markup.Escape(config.Ticker)} | start ${settings.StartingCash:N0} | fee ${feePerContract}/contract | smile={settings.Smile} | fills={(settings.Cross.HasValue ? $"mid+{settings.Cross:0.##}×half-spread" : SuggestionPricing.Normalize(settings.Pricing))}{(settings.Replay ? " | [yellow]PROPOSAL REPLAY (opener off)[/]" : "")}{(settings.Oracle ? " | [yellow]ORACLE (lookahead)[/]" : "")}{(settings.Lots.HasValue ? $" | [yellow]FIXED {settings.Lots} lot(s) — no compounding[/]" : "")}");
		AnsiConsole.WriteLine();

		// Wall-clock stamps for the run itself (the summary table has no time axis otherwise — piped/
		// redirected runs were unmeasurable without --profile). Local time, printed after the summary.
		var runStartedAt = DateTime.Now;
		var runStopwatch = System.Diagnostics.Stopwatch.StartNew();

		Backtest.BacktestResult result;
		if (settings.Profile)
		{
			// --profile prints its own per-section timing inside the run; skip the bar so it isn't clobbered.
			result = await runner.RunAsync(since, until, cancellation);
		}
		else
		{
			Backtest.BacktestResult? captured = null;
			// The runner warns per position-day about quote-store gaps from deep inside the day loop; those
			// writes would land mid-repaint and shred the bar. Buffer everything but the bar itself, and let
			// it replay below once the bar has cleared and before the summary renders.
			using (var deferral = ConsoleDeferral.Begin())
			{
				await deferral.Live.Progress()
					.AutoClear(true)            // remove the bar once done; the summary table prints below
					.HideCompleted(true)
					.Columns(new SpinnerColumn(), new TaskDescriptionColumn(), new ProgressBarColumn(),
							 new PercentageColumn(), new ElapsedTimeColumn())
					.StartAsync(async ctx =>
					{
						var task = ctx.AddTask($"[green]Backtesting {Markup.Escape(config.Ticker)}[/]");
						captured = await runner.RunAsync(since, until, cancellation, (doneDays, totalDays, day) =>
						{
							task.MaxValue = totalDays;
							task.Value = doneDays;
							task.Description = $"[green]Backtesting {Markup.Escape(config.Ticker)}[/] [grey]{day:yyyy-MM-dd}[/]";
						});
					});
			}
			result = captured!;
		}
		runStopwatch.Stop();
		// Persist the fills BEFORE rendering: the run can take hours, and a summary-rendering failure used to throw away
		// the whole ledger (both full-history DC2 runs on 2026-10-08 died in the summary after ~3 h and wrote nothing).
		if (!string.IsNullOrWhiteSpace(settings.FillsJsonlPath))
			WriteFillsJsonl(Path.IsPathRooted(settings.FillsJsonlPath) ? settings.FillsJsonlPath : Path.GetFullPath(settings.FillsJsonlPath), result.Fills);
		Backtest.BacktestSummaryRenderer.Render(result, settings.ShowFills, settings.BookCmd);
		foreach (var line in runner.CascadeSummary()) AnsiConsole.MarkupLine($"[dim]{Markup.Escape(line)}[/]");
		AnsiConsole.MarkupLine($"[dim]Wall time: {runStopwatch.Elapsed.TotalMinutes:F1} min ({runStartedAt:HH:mm:ss} → {DateTime.Now:HH:mm:ss})[/]");

		return 0;
	});

	/// <summary>--fills-jsonl: one JSON line per fill (see the option's description for the schema).</summary>
	private static void WriteFillsJsonl(string path, IEnumerable<Backtest.BacktestFill> fills)
	{
		using var w = new StreamWriter(path);
		static string Num(decimal? v) => v.HasValue ? v.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : "null";
		foreach (var f in fills)
		{
			var legs = string.Join(",", f.Legs.Select(l => $"{{\"sym\":\"{l.Symbol}\",\"side\":\"{l.Side}\",\"qty\":{l.Qty},\"price\":{l.PricePerShare.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}"));
			w.WriteLine($"{{\"ts\":\"{f.Date:yyyy-MM-ddTHH:mm:ss}\",\"ticker\":\"{f.Ticker}\",\"key\":\"{f.PositionKey}\",\"kind\":\"{f.Kind}\",\"strategy\":\"{f.StrategyKind}\",\"spot\":{f.Spot.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"qty\":{f.Qty},\"net\":{f.NetCashFlow.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"fees\":{f.Fees.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"rawScore\":{Num(f.RawScore)},\"finalScore\":{Num(f.FinalScore)},\"iv\":{Num(f.RepIv)},\"rule\":{(f.RuleName == null ? "null" : $"\"{f.RuleName}\"")},\"lineage\":{f.LineageId},\"breakevens\":{JsonDecimals(f.Breakevens)},\"legs\":[{legs}]}}");
		}
	}

	private static string JsonDecimals(IReadOnlyList<decimal>? values) =>
		values == null ? "null" : "[" + string.Join(",", values.Select(v => v.ToString(System.Globalization.CultureInfo.InvariantCulture))) + "]";
}
