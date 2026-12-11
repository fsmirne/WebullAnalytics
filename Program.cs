using Spectre.Console.Cli;
using System.Text.Json;
using WebullAnalytics.Analyze;
using WebullAnalytics.Fetch;
using WebullAnalytics.Report;
using WebullAnalytics.Sniff;
using WebullAnalytics.Trading;

namespace WebullAnalytics;

/// <summary>
/// Entry point for WebullAnalytics CLI.
/// </summary>
class Program
{
    /// <summary>
	/// Base directory for resolving relative paths. The repository has multiple copies of <c>data/</c>
	/// (source, bin/Debug, bin/Release, published exe), and only one of them is the user's "production"
	/// data — the one under <c>%LOCALAPPDATA%/WebullAnalytics</c> on Windows (or the OS equivalent of
	/// <see cref="Environment.SpecialFolder.LocalApplicationData"/> elsewhere). Reading from any of the
	/// build-output copies silently picked up stale configs whenever the user edited prod and didn't
	/// rebuild — most recently surfaced when a disabled-structure edit didn't take effect because the
	/// debug build was still reading its own copy.
	///
	/// Resolution order:
	///   1. If <c>WA_DATA_DIR</c> is set, it names the data directory itself (the convention the
	///      backfill scripts and daily_backfill already use — conventionally <c>.../WebullAnalytics/data</c>)
	///      and its parent becomes the base. Honored even when the directory doesn't exist yet: an
	///      explicit override that silently landed in the exe-dir fallback would be worse than
	///      creating the requested location.
	///   2. If <c>%LOCALAPPDATA%/WebullAnalytics/data</c> exists, use <c>%LOCALAPPDATA%/WebullAnalytics</c>
	///      as the base regardless of where the executable lives. This makes the prod data dir the
	///      single source of truth across every invocation path (published wa.exe, dotnet run from
	///      source, bin/Debug/wa.exe, etc).
	///   3. Otherwise fall back to the executable's directory — preserves the prior behavior for
	///      first-run setups where the user hasn't created an AppData dir yet, and for tests that
	///      rely on bin/.../data for fixtures.
	///
	/// Single-file published apps need <c>Environment.ProcessPath</c> rather than
	/// <c>AppContext.BaseDirectory</c> — the latter resolves to a temp extraction dir.
	/// </summary>
	internal static readonly string BaseDir = ResolveBaseDir();

	private static string ResolveBaseDir()
	{
		var exeDir = Path.GetDirectoryName(Environment.ProcessPath ?? AppContext.BaseDirectory)!;
		var dataDirOverride = Environment.GetEnvironmentVariable("WA_DATA_DIR");
		if (!string.IsNullOrEmpty(dataDirOverride))
			return Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirOverride))) ?? exeDir;
		var canonical = CanonicalBaseDir();
		if (canonical != null && Directory.Exists(Path.Combine(canonical, "data")))
			return canonical;
		return exeDir;
	}

	/// <summary>The OS-canonical prod base dir (<c>%LOCALAPPDATA%\WebullAnalytics</c> on Windows,
	/// <c>~/.local/share/WebullAnalytics</c> on Linux — the layout install.bat/install.sh create),
	/// independent of whether its <c>data/</c> subdir exists yet. Null when the platform can't supply
	/// a local-app-data folder (e.g. HOME unset under cron).</summary>
	internal static string? CanonicalBaseDir()
	{
		try
		{
			var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
			if (!string.IsNullOrEmpty(appData)) return Path.Combine(appData, "WebullAnalytics");
		}
		catch (PlatformNotSupportedException) { }
		catch (IOException) { }
		return null;
	}

	internal const string ApiConfigPath = "data/api-config.json";

	/// <summary>The vendor history store: ThetaData minute NBBO (<c>quotes</c>) and trade bars (<c>ohlcv</c>), written by <c>wa data backfill</c>. Never holds
	/// live-vendor books, which go to <c>data/live.db</c> (<see cref="AI.Sources.LiveBookStore"/>).</summary>
	internal static string HistoryDbPath => ResolvePath("data/history.db");
	internal const string OrdersPath = "data/orders.jsonl";
	internal const string CashRecordPath = "data/cashrecord.jsonl";
	internal const string AppConfigPath = "data/config.json";
	internal const string DerivativeIdsPath = "data/derivative-ids.json";

	/// <summary>
	/// Resolves a path relative to the executable's directory. Absolute paths are returned as-is.
	/// </summary>
	internal static string ResolvePath(string path) => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(BaseDir, path));

	/// <summary>Raw CLI args, used to detect which options were explicitly provided on the command line.</summary>
	internal static string[] RawArgs = [];

	static int Main(string[] args)
	{
		// Windows defaults to legacy code page (1252/437) for Console output; force UTF-8 so
		// Unicode characters in Spectre tables, markup, and rationales render correctly even
		// in terminals that support UTF-8.
		Console.OutputEncoding = System.Text.Encoding.UTF8;

		RawArgs = args;

		// Application-wide console verbosity. The optional top-level "log-level" in config.json sets it for
		// every command (report, fetch, analyze, …) so low-level progress chatter (e.g. the Webull client)
		// routes through Utils.Log and stays hidden below debug. AI commands further refine this from
		// ai-config in AIContext.ResolveConfig (ai-config wins for those runs). Default: information.
		Utils.Log.Level = Utils.Log.Parse(AppConfigLogLevel());

		var app = new CommandApp();
		app.Configure(config =>
		{
			config.SetApplicationName("WebullAnalytics");
			config.Settings.StrictParsing = true;
			config.SetInterceptor(new Utils.TerminalWidthInterceptor());
			if (Environment.GetEnvironmentVariable("WA_DEBUG") == "1") config.PropagateExceptions();   // full stack traces instead of Spectre's bare "Error: <message>"
			config.AddCommand<ReportCommand>("report");
			config.AddBranch("analyze", analyze =>
			{
				analyze.AddCommand<AnalyzeTradeCommand>("trade");
				analyze.AddCommand<AnalyzeRiskCommand>("risk");
				analyze.AddCommand<AnalyzeRollCommand>("roll");
				analyze.AddCommand<AnalyzePositionCommand>("position");
				analyze.AddCommand<AnalyzeGexCommand>("gex");
				analyze.AddCommand<AnalyzeCascadeCommand>("cascade");
				analyze.AddCommand<AnalyzeCascadeStudyCommand>("cascade-study").IsHidden();
				analyze.AddCommand<AnalyzeSentimentCommand>("sentiment");
				analyze.AddCommand<AnalyzeRegimeCommand>("regime");
				analyze.AddCommand<AnalyzeTopCommand>("top");
				analyze.AddCommand<AnalyzeSqueezeStudyCommand>("squeeze-study").IsHidden();
			});
			config.AddCommand<FetchCommand>("fetch");
			config.AddCommand<Ledger.LedgerCommand>("ledger");
			config.AddCommand<SniffCommand>("sniff");
			config.AddBranch("clipboard", clipboard =>
			{
				clipboard.SetDescription("Commands that read their input from the system clipboard.");
				clipboard.AddCommand<WebullAnalytics.Clipboard.ClipboardOrderCommand>("order");
			});
			config.AddBranch("trade", trade =>
			{
				trade.AddCommand<TradePlaceCommand>("place");
				trade.AddCommand<TradeCloseCommand>("close");
				trade.AddCommand<TradeCancelCommand>("cancel");
				trade.AddCommand<TradeReplaceCommand>("replace");
				trade.AddCommand<TradeStatusCommand>("status");
				trade.AddCommand<TradeListCommand>("list");
				trade.AddCommand<TradeHistoryCommand>("history");
				trade.AddCommand<TradeAccountsCommand>("accounts");
				trade.AddCommand<TradePositionsCommand>("positions");
				trade.AddBranch("token", token =>
				{
					token.AddCommand<TradeTokenCreateCommand>("create");
					token.AddCommand<TradeTokenCheckCommand>("check");
				});
			});
			config.AddBranch("ai", ai =>
			{
				ai.AddCommand<AI.AIScanCommand>("scan");
				ai.AddCommand<AI.AIWatchCommand>("watch");
				ai.AddCommand<AI.AIReplayCommand>("replay");
				ai.AddCommand<AI.AIBacktestCommand>("backtest");
				ai.AddCommand<AI.AIVerifyCommand>("verify");
				ai.AddCommand<AI.AICompareCommand>("compare");
				ai.AddCommand<AI.AIHistoryCommand>("history");
				ai.AddCommand<AI.Analysis.DipAnalysisCommand>("dip");
				ai.AddCommand<AI.Open.ZeroDte.AIGateCommand>("gate");
				ai.AddBranch("config", cfg =>
				{
					cfg.AddCommand<AI.AIConfigShowCommand>("show");
					cfg.AddCommand<AI.AIConfigInitCommand>("init");
					cfg.AddCommand<AI.AIConfigFormatCommand>("format");
					cfg.AddCommand<AI.AIConfigCheckCommand>("check");
				});
			});
			config.AddBranch("data", data =>
			{
				data.AddCommand<Data.DataBackupCommand>("backup");
				data.AddCommand<Data.DataRestoreCommand>("restore");
				data.AddCommand<Data.DataVacuumCommand>("vacuum");
				data.AddCommand<Data.DataOptimizeCommand>("optimize");
				data.AddCommand<Data.DataCheckCommand>("check");
				data.AddCommand<Data.DataStatsCommand>("stats");
				data.AddCommand<Data.DataVerifyCommand>("verify");
				data.AddCommand<Data.DataClockCommand>("clock");
				data.AddBranch("backfill", backfill =>
				{
					backfill.SetDescription("Pull ThetaData into the canonical stores: minute NBBO and trade bars into data/history.db, daily EOD + open interest into data/oi.");
					backfill.AddCommand<Data.Backfill.QuotesBackfillCommand>("quotes");
					backfill.AddCommand<Data.Backfill.OhlcvBackfillCommand>("ohlcv");
					backfill.AddCommand<Data.Backfill.OiBackfillCommand>("oi");
				});
				data.AddCommand<Data.DataThetaCommand>("theta").IsHidden();
			});
			config.AddBranch("schwab", schwab =>
			{
				schwab.AddCommand<Schwab.SchwabLoginCommand>("login");
				schwab.AddCommand<Schwab.SchwabStatusCommand>("status");
			});
		});
		return app.Run(args);
	}

	private static Dictionary<string, JsonElement>? _appConfigRoot;
	private static bool _appConfigLoaded;

	/// <summary>Loads and caches the root config.json dictionary. Returns null if the file doesn't exist or is invalid.</summary>
	internal static Dictionary<string, JsonElement>? LoadAppConfigRoot()
	{
		if (_appConfigLoaded) return _appConfigRoot;
		_appConfigLoaded = true;
		var path = ResolvePath(AppConfigPath);
		if (!File.Exists(path)) return null;
		try { _appConfigRoot = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(path)); }
		catch (JsonException ex) { Console.WriteLine($"Warning: Failed to parse config.json: {ex.Message}"); }
		return _appConfigRoot;
	}

	/// <summary>Returns a named section (e.g. "report", "fetch") from config.json, or null if missing.</summary>
	internal static Dictionary<string, JsonElement>? LoadAppConfig(string section)
	{
		var root = LoadAppConfigRoot();
		if (root != null && root.TryGetValue(section, out var sectionElement))
			return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(sectionElement.GetRawText());
		return null;
	}

	/// <summary>Returns true if the given CLI option name (e.g. "source", "yahoo") was explicitly passed on the command line.</summary>
	internal static bool HasCliOption(string optionName) => RawArgs.Any(a => a.Equals($"--{optionName}", StringComparison.OrdinalIgnoreCase));

	/// <summary>App-wide verbosity from the optional top-level "log-level" in config.json (error|information|debug),
	/// or null when unset (Utils.Log then keeps its information default). AI commands layer ai-config on top.</summary>
	private static string? AppConfigLogLevel()
	{
		var root = LoadAppConfigRoot();
		return root != null && root.TryGetValue("log-level", out var el) && el.ValueKind == JsonValueKind.String
			? el.GetString()
			: null;
	}
}
