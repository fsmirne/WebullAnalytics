using Spectre.Console.Cli;
using Spectre.Console;
using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using WebullAnalytics.Utils;

namespace WebullAnalytics.Analyze;

/// <summary>
/// Lean base for analyze subcommands that don't pipe through the full report renderer.
/// <c>analyze risk</c>, <c>analyze position</c>, and <c>analyze roll</c> inherit from this; they
/// only need a small slice of the broader report options. <c>analyze trade</c> is the exception —
/// it renders the report's time-decay grid and inherits <see cref="WebullAnalytics.Report.GridSettings"/> instead.
///
/// Subcommands that need additional report options (e.g., <c>--range</c>/<c>--view</c>/<c>--levels</c>
/// for the grid in <c>analyze roll</c>) declare them locally rather than inheriting the entire
/// report option set. An option only some subcommands read lives on an intermediate base
/// (<see cref="AnalyzeIvOverrideSettings"/>) so the others reject it instead of silently ignoring it.
/// </summary>
internal abstract class AnalyzeBaseSettings : CommandSettings
{
	[CommandOption("--date")]
	[Description(AsOf.Help)]
	public string? Date { get; set; }

	[CommandOption("--spot")]
	[Description("Override underlying spot price(s). Format: TICKER:PRICE (e.g., GME:24.88). Comma-separated for multiple tickers (e.g., GME:24.88,SPY:580.50)")]
	public string? Spot { get; set; }

	[CommandOption("--extended")]
	[DefaultValue(false)]
	[Description("Project at the latest extended-hours (pre/post-market) underlying spot while keeping IV calibration at the regular-session close. Explicit --spot entries win per ticker.")]
	public bool Extended { get; set; }

	[CommandOption("--overnight")]
	[DefaultValue(false)]
	[Description("Project at the latest overnight-session (20:00–04:00 ET) underlying price from Webull's tape (SPY-scaled for the SPX family) while keeping IV calibration at the regular-session close. In-memory only; a ticker with no overnight print keeps its regular spot. Explicit --spot entries win per ticker.")]
	public bool Overnight { get; set; }

	/// <summary>The live session --extended / --overnight select (validated mutually exclusive).</summary>
	internal SpotSession SpotSession => SpotSessionOptions.From(Extended, Overnight).Session;

	[CommandOption("--vendor <VENDOR>")]
	[Description("Live option-chain quote vendor: 'webull' (sniffed-session chain) or 'schwab' (chains-API NBBO; needs `wa schwab login`). When omitted, the top-level `vendor` in config.json applies (default webull). Overrides it for this run.")]
	public string? Vendor { get; set; }

	[CommandOption("--output")]
	[DefaultValue("console")]
	[Description("Output format: 'console' (default) or 'text' (writes to a default .txt file when --output-path is omitted)")]
	public string OutputFormat { get; set; } = "console";

	[CommandOption("--output-path")]
	[Description("Path for output file (used with --output text)")]
	public string? OutputPath { get; set; }

	/// <summary>Runs a subcommand body under <c>--output text</c> when requested: everything it writes to the console is
	/// captured into <c>--output-path</c> (default WebullAnalytics_<paramref name="label"/>_yyyyMMdd.txt) instead.</summary>
	internal Task<int> RunWithOutputAsync(string label, Func<Task<int>> action)
		=> OutputFormat.Equals("text", StringComparison.OrdinalIgnoreCase) ? WebullAnalytics.IO.TextFileExporter.CaptureToFileAsync(OutputPath ?? AnalyzeCommon.DefaultTextOutputName(label), "Text output exported to", action) : action();

	/// <summary>The parsed --date (<see cref="AsOf.Now"/> when omitted).</summary>
	internal AsOf DateSpec => AsOf.Parse(Date);

	/// <summary>The instant --date pins, or null for now (and for fill, resolved once the fill is picked).</summary>
	internal DateTime? PinnedInstant => DateSpec.Instant;

	/// <summary>The --fill / --proposal a subcommand is analyzing, the only places --date fill / proposal mean something.</summary>
	protected virtual AsOfKind? SourceInstant => null;

	/// <summary>Resolved live quote vendor: <c>--vendor</c> flag, else config.json's top-level <c>vendor</c>, else Webull.</summary>
	internal WebullAnalytics.AI.Sources.QuoteVendor ResolvedVendor => WebullAnalytics.AI.Sources.LiveQuoteSource.ResolveVendor(Vendor);

	/// <summary>Canonical lowercase name of the <see cref="ResolvedVendor"/> (for logging / source-tagging).</summary>
	internal string VendorName => WebullAnalytics.AI.Sources.LiveQuoteSource.VendorName(ResolvedVendor);

	/// <summary>Reads the same `report` config block as <see cref="WebullAnalytics.Report.ReportSettings.ApplyConfig"/>,
	/// but only applies keys whose corresponding options live on this lean base. Unrecognized
	/// report-only keys (e.g., <c>source</c>, <c>since</c>, <c>view</c>) are ignored without warning
	/// — they belong to the report renderer, which these subcommands don't invoke.</summary>
	internal virtual void ApplyConfig(Dictionary<string, JsonElement> cfg)
	{
		if (!Program.HasCliOption("output") && cfg.TryGetString("output", out var output)) OutputFormat = output;
		if (!Program.HasCliOption("output-path") && cfg.TryGetString("outputPath", out var outputPath)) OutputPath = outputPath;
		if (!Program.HasCliOption("spot") && cfg.TryGetString("spot", out var spot)) Spot = spot;
		if (!Program.HasCliOption("extended") && cfg.TryGetBool("extended", out var extended)) Extended = extended;
	}

	public override ValidationResult Validate()
	{
		if (SpotSessionOptions.From(Extended, Overnight).Error is { } sessionError)
			return ValidationResult.Error(sessionError);
		if (AsOf.Validate(Date, SourceInstant, Spot, SpotSession) is { } dateError)
			return ValidationResult.Error(dateError);

		var format = OutputFormat.ToLowerInvariant();
		if (format is not ("console" or "text"))
			return ValidationResult.Error("--output must be 'console' or 'text'");

		if (Vendor != null && Vendor.Trim().ToLowerInvariant() is not ("webull" or "schwab"))
			return ValidationResult.Error($"--vendor: expected webull or schwab, got '{Vendor}'");

		if (Spot != null)
		{
			foreach (var pair in Spot.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
			{
				var parts = pair.Split(':', 2);
				if (parts.Length != 2 || !decimal.TryParse(parts[1].Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out _))
					return ValidationResult.Error($"--spot: invalid entry '{pair}'. Expected format: TICKER:PRICE (e.g., GME:24.88)");
			}
		}

		return ValidationResult.Success();
	}
}

/// <summary>Base for the analyze subcommands that honour a per-leg <c>--iv</c> override
/// (<c>analyze position</c>, <c>analyze roll</c>). The other subcommands (gex, cascade, risk, sentiment) never read one
/// and do not inherit it.</summary>
internal abstract class AnalyzeIvOverrideSettings : AnalyzeBaseSettings
{
	[CommandOption("--iv")]
	[Description("Override implied volatility per option leg. Format: SYMBOL:IV% (e.g., GME260213C00025000:50). Comma-separated for multiple legs.")]
	public string? IvOverrides { get; set; }

	internal override void ApplyConfig(Dictionary<string, JsonElement> cfg)
	{
		base.ApplyConfig(cfg);
		if (!Program.HasCliOption("iv") && cfg.TryGetString("iv", out var iv)) IvOverrides = iv;
	}
}
