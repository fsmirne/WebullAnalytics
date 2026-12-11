using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Spectre.Console;
using Spectre.Console.Cli;
using WebullAnalytics.AI.Backtest;
using WebullAnalytics.AI.Open.Cascade;
using WebullAnalytics.AI.Output;
using WebullAnalytics.AI.Replay;
using WebullAnalytics.Analyze;
using WebullAnalytics.IO;
using WebullAnalytics.Utils;

namespace WebullAnalytics.AI;

internal sealed class AIVerifySettings : CommandSettings
{
	[CommandArgument(0, "<ticker>")]
	[Description("Ticker to verify (e.g. SPY, SPXW).")]
	public string Ticker { get; set; } = "";

	[CommandOption("--strategy <TOKEN>")]
	[Description("Strategy token to verify (e.g. DC2, CASCADE). Loads ai-config.<TICKER>.<STRATEGY>.json and its proposal log. Defaults to the ticker's defaultStrategy; an error when neither is set.")]
	public string? Strategy { get; set; }

	[CommandOption("--date <YYYY-MM-DD>")]
	[Description("Single trading date to verify (shorthand for --since D --until D). Defaults to the most recent completed trading session.")]
	public string? Date { get; set; }

	[CommandOption("--since <YYYY-MM-DD>")]
	[Description("Start of verification window (inclusive).")]
	public string? Since { get; set; }

	[CommandOption("--until <YYYY-MM-DD>")]
	[Description("End of verification window (inclusive). Defaults to --since (or most recent completed trading session).")]
	public string? Until { get; set; }

	[CommandOption("--cadence <MINUTES>")]
	[Description("Cascade strategies only: backtest grid cadence in minutes. Default: 1 (every minute, as live reads; matching `wa ai backtest`).")]
	public int Cadence { get; set; } = 1;

	[CommandOption("--history-db <PATH>")]
	[Description("Override the SQLite quote-store path (default data/history.db).")]
	public string? HistoryDb { get; set; }

	[CommandOption("--detail")]
	[Description("Scored strategies: after the summary, a pick ledger — live and backtest rows per day (time, legs, leg mids, spot, net, score, rep IV, live POP/EV), each backtest cell with its Δ vs live, plus the unpinned backtest on early-open days.")]
	public bool Detail { get; set; }

	[CommandOption("--output <FORMAT>")]
	[Description("Output format: console or text. Default: console.")]
	public string Output { get; set; } = "console";

	[CommandOption("--output-path <PATH>")]
	[Description("Path for --output text.")]
	public string? OutputPath { get; set; }

	public override ValidationResult Validate()
	{
		if (string.IsNullOrWhiteSpace(Ticker))
			return ValidationResult.Error("<ticker> is required (e.g. SPY, SPXW)");
		if (Date != null && (Since != null || Until != null))
			return ValidationResult.Error("--date cannot be combined with --since/--until");
		if (Date != null && !DateTime.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
			return ValidationResult.Error($"--date: must be YYYY-MM-DD, got '{Date}'");
		DateTime sinceDt = default, untilDt = default;
		if (Since != null && !DateTime.TryParseExact(Since, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out sinceDt))
			return ValidationResult.Error($"--since: must be YYYY-MM-DD, got '{Since}'");
		if (Until != null && !DateTime.TryParseExact(Until, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out untilDt))
			return ValidationResult.Error($"--until: must be YYYY-MM-DD, got '{Until}'");
		if (Since != null && Until != null && sinceDt > untilDt)
			return ValidationResult.Error($"--since ({Since}) must be <= --until ({Until})");
		if (Cadence < 1 || Cadence > 390)
			return ValidationResult.Error($"--cadence: must be in [1, 390], got {Cadence}");
		var outFmt = Output.ToLowerInvariant();
		if (outFmt is not ("console" or "text"))
			return ValidationResult.Error($"--output: must be console or text, got '{Output}'");
		return ValidationResult.Success();
	}
}

/// <summary>Verdict comparing a live watch proposal/fill against the same-day backtest, declared in increasing severity. Verdicts are
/// findings in the report, not process failures: the exit code only says whether the verify could run.</summary>
internal enum VerifyVerdict
{
	/// <summary>Same structure and identical legs (or both sides declined to open), or different legs whose P&L curves agree within
	/// <see cref="AIVerifyCommand.CurveMatchTolerance"/>: the same trade on its own moneyness.</summary>
	Match,
	/// <summary>A match whose strikes moved with the entry-spot difference between the two feeds: same leg shape, every strike shifted in
	/// the spot's direction by no more than the spot gap rounded up to the strike grid, and P&L curves within the match tolerance.</summary>
	SpotShift,
	/// <summary>A score tie the two quote feeds broke differently (opposite-side ATM, adjacent long strike, adjacent long or short expiry). Not a pass, not a defect.</summary>
	NearTie,
	/// <summary>Cascade only: the same setup confirmed on a different minute of the backtest's cadence grid.</summary>
	CadenceOffset,
	/// <summary>A shift or leg flip on a day the two vendors priced live's pick apart: at the decision instant, its net entry from the backtest's
	/// book differs from live's by more than either book's noise floor (<see cref="CandidateScorer.NoiseFloor"/>), so the scorer ranked
	/// different prices, not different logic. Typical of a wide opening-minute book on one leg (SPY.DC2 2026-12-08: the 729P at 15.07/17.12
	/// live vs 16.80/18.55 in the store, net $10.42 vs $12.02). Not a pass, not a defect: comparing like for like needs live's own books.</summary>
	Book,
	/// <summary>Same structure, sides and call/put on every leg; strikes differ beyond the tie tolerance and/or a leg's expiry is the neighboring
	/// listing (short within <see cref="AIVerifyCommand.ShortExpiryBandDays"/>, long within <see cref="AIVerifyCommand.LongExpiryBandDays"/>), and
	/// the P&L curves differ by more than the match tolerance.</summary>
	Shift,
	/// <summary>Same structure and expiries, but a leg changed call/put or buy/sell.</summary>
	LegFlip,
	/// <summary>The day has no quotes in the store yet, so there is no backtest side to compare.</summary>
	NoBackfill,
	/// <summary>Structure divergence, an expiry beyond the neighboring listing, an open on one side only, or an early backtest open.</summary>
	Mismatch
}

internal sealed record LiveLegQuote(decimal? Bid, decimal? Ask)
{
	public decimal? Mid => Bid.HasValue && Ask.HasValue ? (Bid.Value + Ask.Value) / 2m : Bid ?? Ask;
}

/// <param name="TimestampEt">When the watch wrote the record (wall clock, after scoring).</param>
/// <param name="DecisionEt">The minute boundary B the watch decided on: the instant its inputs were read as of, and the instant the backtest's decision
/// for the same minute is stamped at.</param>
internal sealed record LiveWatchProposal(
	DateTime TimestampEt,
	DateTime DecisionEt,
	string Structure,
	IReadOnlyList<VerifyLeg> Legs,
	decimal Spot,
	decimal NetPerShare,
	decimal? RawScore,
	decimal? FinalScore,
	decimal? RepIv,
	CascadeRegime? CascadeSetup,
	int? CascadeScore,
	IReadOnlyList<decimal> Breakevens,
	IReadOnlyDictionary<string, LiveLegQuote> LegQuotes,
	decimal? Pop = null,
	decimal? Ev = null);

internal sealed record VerifyLeg(string Action, string Symbol, decimal? PricePerShare);

/// <summary>One day of watch activity for the verified strategy: the live opens that count as picks, and every minute
/// the watch evaluated (any record type) — the latter gates the early-open check, since a minute the watch never saw
/// cannot be a divergence.</summary>
internal sealed record WatchDay(List<LiveWatchProposal> Proposals, SortedSet<TimeSpan> EvalMinutes);

internal sealed record VerifyRow(
	DateOnly Date,
	string? SetupLabel,
	LiveWatchProposal? LiveProposal,
	BacktestFill? BacktestOpen,
	VerifyVerdict Verdict,
	string Note,
	BacktestFill? BacktestEarlyOpen = null);

/// <summary>Runs the single-day, one-lot backtest whose pick the verifier compares against. Holds the shared offline environment so each day
/// (and each pinned/unpinned variant of a day) is one call.</summary>
internal sealed class VerifyBacktestHarness(AIConfig config, BacktestEnvironment env, int cascadeCadenceMinutes)
{
	// Fixed one-lot sizing ignores cash, so the book's starting cash only has to be positive.
	private const decimal BookCash = 50_000m;

	/// <summary>Backtests <paramref name="day"/>. <paramref name="openAfter"/>, when set, withholds opens until that ET
	/// minute (the backtest's <c>--open-after</c>) so the backtest evaluates the same bar live first opened on.</summary>
	public async Task<BacktestResult> RunDayAsync(DateTime day, TimeSpan? openAfter, CancellationToken cancellation)
	{
		var savedEarliest = config.Opener.EarliestEntryTimeEt;
		if (openAfter.HasValue) config.Opener.EarliestEntryTimeEt = openAfter.Value.ToString(@"hh\:mm", CultureInfo.InvariantCulture);
		try
		{
			var runner = env.NewRunner(config, BookCash, SimulatedBook.DefaultFeePerContractFor(config.Ticker), topNPerStep: 1, fixedContracts: 1, cascadeCadenceMinutes: cascadeCadenceMinutes);
			return await runner.RunAsync(day, day, cancellation);
		}
		finally
		{
			config.Opener.EarliestEntryTimeEt = savedEarliest;
		}
	}
}

/// <summary>
/// <c>wa ai verify</c> — pick fidelity: does the backtest make the same PICK the live watch made at the same moment, for scored strategies
/// (e.g. <c>SPY.DC2</c>) and cascade strategies (e.g. <c>SPXW.CASCADE</c>) — entry/strike/expiry alignment and cascade cadence offsets.
/// It computes no P&L and reads no account state: what the picks went on to earn, at what size, is <c>wa ai compare</c>'s question.
/// The live pick is what the opener picked, whether or not the real account could size it (the opener picks before it sizes). For scored
/// strategies the backtest is pinned to live's first-open minute; on a late-entry day an unpinned run also checks whether the backtest
/// would have opened earlier (EARLY OPEN = mismatch).
/// Exit code: 0 when the verify ran, whatever its verdicts; 1 when it could not run (no config, no watch activity, no quote store or history).
/// </summary>
internal sealed class AIVerifyCommand : AsyncCommand<AIVerifySettings>
{
	private static readonly Regex RepIvRegex = new(@"rep IV\s+([0-9.]+)%", RegexOptions.IgnoreCase | RegexOptions.Compiled);

	/// <summary>Two finalScores within this fraction of the larger are a tie. Relative only: scores scale with the strategy (DC2's gate is
	/// 0.0007), so an absolute floor would make every comparison a tie. Feed noise alone moves the score of the SAME trade ~8% between
	/// the live vendor and ThetaData (SPY.DC2 2026-11-12: 0.00076 live vs 0.00070 bt on identical legs).</summary>
	private const decimal ScoreTieTolerance = 0.25m;
	/// <summary>Calendar days within which two long expiries count as neighboring listings (monthly-vs-EOM listings can sit 10 days apart).</summary>
	internal const int LongExpiryBandDays = 14;
	/// <summary>Calendar days within which two short expiries count as neighboring listings (SPY's M/W/F weeklies sit 1-3 days apart).</summary>
	internal const int ShortExpiryBandDays = 3;

	/// <summary>Two picks whose P&L curves (<see cref="CurveGap"/>) differ by at most this fraction of the curves' scale are the same trade.</summary>
	internal const double CurveMatchTolerance = 0.10;

	internal const int ExitCouldNotRun = 1;

	protected override async Task<int> ExecuteAsync(CommandContext context, AIVerifySettings settings, CancellationToken cancellation)
	{
		if (string.Equals(settings.Output, "text", StringComparison.OrdinalIgnoreCase))
		{
			var path = Path.GetFullPath(settings.OutputPath ?? $"WebullAnalytics_AIVerify_{DateTime.Now:yyyyMMdd}.txt");
			return await TextFileExporter.CaptureToFileAsync(path, "AI verify output exported to", () => RunAsync(settings, cancellation));
		}
		return await RunAsync(settings, cancellation);
	}

	private static async Task<int> RunAsync(AIVerifySettings settings, CancellationToken cancellation)
	{
		var (since, until) = ResolveDateWindow(settings);
		var ticker = settings.Ticker.Trim().ToUpperInvariant();

		// 1. Load merged config for the requested ticker + strategy (--strategy, else the ticker's defaultStrategy).
		var config = LoadMergedConfig(ticker, settings.Strategy);
		if (config == null)
			return ExitCouldNotRun;
		var strategy = config.Strategy;

		// 2. Load watch proposal activity for this strategy in [since, until].
		var propPath = ProposalLog.ResolvedPath(ticker, strategy);
		var watchDays = LoadWatchActivity(propPath, since, until, config.Opener);
		if (watchDays.Count == 0)
		{
			AnsiConsole.MarkupLine($"[yellow]No watch proposal activity found for {Markup.Escape(ticker)}.{Markup.Escape(strategy)} in {since:yyyy-MM-dd} → {until:yyyy-MM-dd} ({Markup.Escape(propPath)}).[/]");
			return ExitCouldNotRun;
		}

		// 3. Shared offline environment.
		var env = await BacktestEnvironment.LoadAsync(config, since, until, settings.HistoryDb, BacktestEnvironment.DefaultIvHvPremium, smileEnabled: true, BacktestEnvironment.SameDayExpiryOnly(config, null), cancellation);
		if (env == null)
			return ExitCouldNotRun;
		var harness = new VerifyBacktestHarness(config, env, settings.Cadence);

		var allRows = await BacktestProgress.RunAsync($"[green]Verifying {Markup.Escape(ticker)}.{Markup.Escape(strategy)}[/]",
			onDay => VerifyDaysAsync(watchDays, ticker, config, env, harness, onDay, cancellation));

		foreach (var warning in AIContext.ConfigDriftWarnings(new VerifySingleTickerShim { Ticker = ticker, Strategy = settings.Strategy }, since))
			AnsiConsole.MarkupLine($"[yellow]⚠ {Markup.Escape(warning)}[/]");
		AIVerifyRenderer.Render(since, until, ticker, strategy, allRows, settings.Detail);

		return 0;
	}

	/// <summary>Compares every watch day with its backtest, reporting each day to <paramref name="onDay"/> (days done, total, day) as it starts.</summary>
	private static async Task<List<VerifyRow>> VerifyDaysAsync(Dictionary<DateOnly, WatchDay> watchDays, string ticker, AIConfig config, BacktestEnvironment env, VerifyBacktestHarness harness, Action<int, int, DateTime> onDay, CancellationToken cancellation)
	{
		var isCascade = config.Opener.Cascade.Enabled;
		var allRows = new List<VerifyRow>();
		var days = watchDays.OrderBy(kv => kv.Key).ToList();
		for (var i = 0; i < days.Count; i++)
		{
			var (date, watchDay) = days[i];
			var dayDt = date.ToDateTime(TimeOnly.MinValue);
			onDay(i, days.Count, dayDt);
			var dayProposals = watchDay.Proposals;

			if (!env.QuoteStore.HasAnyQuoteInWindow(ticker, dayDt, dayDt))
			{
				var firstProp = dayProposals.FirstOrDefault();
				allRows.Add(new VerifyRow(date, firstProp?.CascadeSetup?.ToString(), firstProp, null, VerifyVerdict.NoBackfill, "no quotes yet (evening backfill)"));
				continue;
			}

			if (isCascade)
			{
				var btResult = await harness.RunDayAsync(dayDt, null, cancellation);
				allRows.AddRange(await CompareCascadeDayAsync(date, ticker, config.Opener.Cascade, dayProposals, btResult, env.RateHistory, cancellation));
				continue;
			}

			// Scored: pin the backtest to live's first-open minute so both sides evaluate the same bar. The pin can only push the
			// backtest later, so on a late-entry day also run it unpinned to catch a backtest that would have opened earlier.
			var live = dayProposals.FirstOrDefault();
			var liveMinute = live != null ? MinuteOf(live.DecisionEt) : (TimeSpan?)null;
			var pinned = await harness.RunDayAsync(dayDt, liveMinute, cancellation);
			var unpinned = liveMinute > FirstEntryMinute(config.Opener) ? await harness.RunDayAsync(dayDt, null, cancellation) : null;
			allRows.Add(CompareScoredDay(date, live, watchDay.EvalMinutes, FirstEntryMinute(config.Opener), pinned, unpinned, config.Indicators.StrikeStep, RateOn(env.RateHistory, dayDt), (occ, instant) => env.QuoteStore.NbboAt(occ, instant) is { } q ? (q.Bid, q.Ask) : null));
		}
		onDay(days.Count, days.Count, days[^1].Key.ToDateTime(TimeOnly.MinValue));
		return allRows;
	}

	private static (DateTime Since, DateTime Until) ResolveDateWindow(AIVerifySettings settings)
	{
		if (settings.Date != null)
		{
			var d = DateTime.ParseExact(settings.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture);
			return (d, d);
		}
		if (settings.Since != null)
		{
			var s = DateTime.ParseExact(settings.Since, "yyyy-MM-dd", CultureInfo.InvariantCulture);
			var u = settings.Until != null
				? DateTime.ParseExact(settings.Until, "yyyy-MM-dd", CultureInfo.InvariantCulture)
				: s;
			return (s, u);
		}
		var defaultDay = BacktestEnvironment.LastBackfilledSession();
		return (defaultDay, defaultDay);
	}

	private sealed class VerifySingleTickerShim : AISingleTickerSubcommandSettings { }

	private static AIConfig? LoadMergedConfig(string ticker, string? strategy)
	{
		var shim = new VerifySingleTickerShim { Ticker = ticker, Strategy = strategy };
		return AIContext.ResolveConfig(shim);
	}

	private static TimeSpan MinuteOf(DateTime t) => new(t.Hour, t.Minute, 0);

	/// <summary>The first decision instant the strategy may open at: the first closed regular-hours bar (09:31), or the entry window's start when later.</summary>
	private static TimeSpan FirstEntryMinute(OpenerConfig opener) =>
		ParsingHelpers.TryParseClockTime(opener.EarliestEntryTimeEt, out var earliest) && earliest > WatchClock.FirstDecisionEt ? earliest : WatchClock.FirstDecisionEt;

	private static Dictionary<DateOnly, WatchDay> LoadWatchActivity(string path, DateTime since, DateTime until, OpenerConfig opener)
	{
		var days = new Dictionary<DateOnly, WatchDay>();
		if (!File.Exists(path)) return days;

		var isCascade = opener.Cascade.Enabled;
		foreach (var line in SharedFileReader.ReadLines(path))
		{
			if (string.IsNullOrWhiteSpace(line)) continue;
			JsonDocument doc;
			try { doc = JsonDocument.Parse(line); }
			catch (JsonException) { continue; }

			using (doc)
			{
				var root = doc.RootElement;
				// `wa ai scan` writes to the same log; only watch records reflect what live did.
				if (!string.Equals(Str(root, "mode"), "watch", StringComparison.OrdinalIgnoreCase)) continue;
				var tsEt = ParseEasternTs(Str(root, "ts"));
				if (tsEt == null || tsEt.Value.Date < since.Date || tsEt.Value.Date > until.Date) continue;

				var d = DateOnly.FromDateTime(tsEt.Value);
				if (!days.TryGetValue(d, out var day))
					days[d] = day = new WatchDay([], []);
				day.EvalMinutes.Add(MinuteOf(LiveRecordClock.DecisionInstant(root, tsEt.Value)));

				var proposal = ParseLiveOpen(root, tsEt.Value, opener);
				if (proposal == null) continue;

				// Cascade: keep the first open proposal per cascade setup per day.
				if (isCascade && day.Proposals.Any(p => p.CascadeSetup == proposal.CascadeSetup)) continue;
				day.Proposals.Add(proposal);
			}
		}

		// Scored: the live pick is the top-finalScore open at the first evaluation minute (what the opener submits).
		if (!isCascade)
			foreach (var day in days.Values)
				if (PickScoredLive(day.Proposals) is { } pick)
				{
					day.Proposals.Clear();
					day.Proposals.Add(pick);
				}

		return days;
	}

	/// <summary>The day's live pick: the top-finalScore open at the first minute with an open, whether or not the account could size it.</summary>
	internal static LiveWatchProposal? PickScoredLive(IReadOnlyList<LiveWatchProposal> opens)
	{
		if (opens.Count == 0) return null;
		var firstMinute = opens.Min(p => p.DecisionEt);
		return opens.Where(p => p.DecisionEt == firstMinute).MaxBy(p => p.FinalScore ?? decimal.MinValue);
	}

	/// <summary>Parses one watch record into a live open, or null when it is not one the opener picked: not an open, outside RTH or the
	/// entry window, informational, or legless. Whether the real account could size it does not matter.</summary>
	private static LiveWatchProposal? ParseLiveOpen(JsonElement root, DateTime tsEt, OpenerConfig opener)
	{
		var type = Str(root, "type") ?? "open";
		if (!string.Equals(type, "open", StringComparison.OrdinalIgnoreCase)) return null;
		var decision = LiveRecordClock.DecisionInstant(root, tsEt);
		if (decision.TimeOfDay <= Pricing.OptionMath.MarketOpen || decision.TimeOfDay > Pricing.OptionMath.MarketClose) return null;
		if (!opener.IsWithinEntryWindow(decision.TimeOfDay)) return null;
		if (root.TryGetProperty("informational", out var inf) && inf.ValueKind == JsonValueKind.True) return null;

		var legQuotes = ParseLegQuotes(root);
		var legs = ParseProposalLegs(root, legQuotes);
		if (legs.Count == 0) return null;

		var netPerShare = (Dec(root, "cashImpactPerContract") ?? 0m) / 100m; // signed: -debit, +credit
		var spot = root.TryGetProperty("diagnostic", out var diag) && diag.ValueKind == JsonValueKind.Object ? Dec(diag, "spotAtEvaluation") ?? 0m : 0m;
		var rationale = Str(root, "rationale") ?? "";
		decimal? repIv = null;
		var ivMatch = RepIvRegex.Match(rationale);
		if (ivMatch.Success && decimal.TryParse(ivMatch.Groups[1].Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var ivPct))
			repIv = ivPct / 100m;

		var cascade = CascadeRationale.Parse(rationale);
		CascadeRegime? cascadeSetup = cascade?.Setup;
		int? cascadeScore = cascade?.Score;

		return new LiveWatchProposal(
			tsEt, decision, Str(root, "structure") ?? "", legs, spot, netPerShare, Dec(root, "rawScore"), Dec(root, "finalScore"), repIv,
			cascadeSetup, cascadeScore, ParseBreakevens(root), legQuotes, Dec(root, "pop"), Dec(root, "ev"));
	}

	private static BacktestFill? FirstOpen(BacktestResult result) => result.Fills.FirstOrDefault(f => f.Kind == BacktestFillKind.Open);

	private static VerifyRow CompareScoredDay(
		DateOnly date, LiveWatchProposal? live, SortedSet<TimeSpan> evalMinutes, TimeSpan firstEntryMinute,
		BacktestResult pinned, BacktestResult? unpinned, decimal strikeStep, double riskFreeRate, Func<string, DateTime, (decimal Bid, decimal Ask)?> storeBook)
	{
		var btOpen = FirstOpen(pinned);
		var early = FindEarlyOpen(live, unpinned != null ? FirstOpen(unpinned) : null, evalMinutes);

		var (verdict, detail) = (live, btOpen) switch
		{
			(null, null) => (VerifyVerdict.Match, "no trade either side"),
			(null, _) => (VerifyVerdict.Mismatch, $"bt only {btOpen!.Date:HH:mm}"),
			(_, null) => (VerifyVerdict.Mismatch, $"live only {live.DecisionEt:HH:mm}"),
			_ => ClassifyScoredComparison(live!, btOpen!, strikeStep, riskFreeRate)
		};
		if (verdict is VerifyVerdict.Shift or VerifyVerdict.LegFlip && BookGapNote(live!, occ => storeBook(occ, live!.DecisionEt)) is { } bookNote)
			(verdict, detail) = (VerifyVerdict.Book, JoinNote(bookNote, detail));

		// The pinned comparison only holds from live's entry minute on; a backtest that would have opened earlier traded a different day,
		// unless what it opened is the same trade as live's (a match on its own entry spot), merely minutes sooner.
		if (early != null)
		{
			var (earlyVerdict, earlyDetail) = ClassifyScoredComparison(live!, early, strikeStep, riskFreeRate);
			(verdict, detail) = IsPass(earlyVerdict)
				? (earlyVerdict, JoinNote($"early bt {early.Date:HH:mm}", earlyDetail))
				: (VerifyVerdict.Mismatch, $"early: bt {early.Date:HH:mm} {(earlyDetail == "" ? "" : $"({earlyDetail})")}, pinned {(IsPass(verdict) ? "match" : detail)}");
		}

		if (LateWatchNote(evalMinutes, firstEntryMinute, unpinned != null ? FirstOpen(unpinned) : null) is { } late)
			detail = JoinNote(late, detail);
		return new VerifyRow(date, null, live, btOpen, verdict, detail, early);
	}

	/// <summary>"books net L / B" when live's pick, priced from the backtest's book at the decision instant (<paramref name="storeBook"/>), nets more
	/// than both books' noise floors away from live's own price; else null, as it is when a leg lacks a two-sided book on either side. Legs count
	/// one contract each, as every scored structure's legs do.</summary>
	internal static string? BookGapNote(LiveWatchProposal live, Func<string, (decimal Bid, decimal Ask)?> storeBook)
	{
		decimal liveNet = 0m, storeNet = 0m;
		var liveBooks = new List<(decimal Bid, decimal Ask)?>();
		var storeBooks = new List<(decimal Bid, decimal Ask)?>();
		foreach (var leg in live.Legs)
		{
			if (live.LegQuotes.GetValueOrDefault(leg.Symbol) is not { Bid: > 0m, Ask: > 0m } lq || storeBook(leg.Symbol) is not { Bid: > 0m, Ask: > 0m } sb) return null;
			var sign = string.Equals(leg.Action, "buy", StringComparison.OrdinalIgnoreCase) ? 1m : -1m;
			liveNet += sign * lq.Mid!.Value;
			storeNet += sign * (sb.Bid + sb.Ask) / 2m;
			liveBooks.Add((lq.Bid.Value, lq.Ask.Value));
			storeBooks.Add(sb);
		}
		var gap = Math.Abs(storeNet - liveNet);
		return gap > CandidateScorer.NoiseFloor(liveBooks) && gap > CandidateScorer.NoiseFloor(storeBooks) ? $"books net {liveNet:0.00} / {storeNet:0.00}" : null;
	}

	/// <summary>The watch tolerates missing the first tick or so of the entry window (it ticks about once a minute); beyond this it was not running.</summary>
	private static readonly TimeSpan LateWatchGrace = TimeSpan.FromMinutes(2);

	/// <summary>"watch started HH:mm" when the day's first watch evaluation came more than <see cref="LateWatchGrace"/> after the entry window
	/// opened, naming the unpinned backtest's earlier open the watch never saw. That open is not a divergence (the pinned comparison stands),
	/// but the outage is a data failure the row must not hide (SPY.DC2 2026-12-02: first record 09:53:38, backtest open 09:30). Null otherwise.</summary>
	internal static string? LateWatchNote(SortedSet<TimeSpan> evalMinutes, TimeSpan firstEntryMinute, BacktestFill? unpinnedOpen)
	{
		if (evalMinutes.Count == 0 || evalMinutes.Min - firstEntryMinute <= LateWatchGrace) return null;
		var unseen = unpinnedOpen != null && MinuteOf(unpinnedOpen.Date) < evalMinutes.Min ? $", bt opened {unpinnedOpen.Date:HH:mm} unseen" : "";
		return $"watch started {evalMinutes.Min:hh\\:mm}{unseen}";
	}

	/// <summary>The unpinned backtest's open when it fired before live's first open AND the live watch evaluated some minute in
	/// between (a watch that started after the backtest's open minute never saw it, which is not a divergence); else null.</summary>
	internal static BacktestFill? FindEarlyOpen(LiveWatchProposal? live, BacktestFill? unpinnedOpen, SortedSet<TimeSpan> evalMinutes)
	{
		if (live == null || unpinnedOpen is not { } open) return null;
		var btMinute = MinuteOf(open.Date);
		var liveMinute = MinuteOf(live.DecisionEt);
		return btMinute < liveMinute && evalMinutes.Any(m => m >= btMinute && m < liveMinute) ? open : null;
	}

	/// <summary>The latest recorded risk-free rate on or before <paramref name="day"/>, else the default rate.</summary>
	private static double RateOn(IReadOnlyList<(DateTime Date, double Rate)> rateHistory, DateTime day) =>
		rateHistory.Where(r => r.Date.Date <= day).Select(r => (double?)r.Rate).LastOrDefault() ?? Pricing.OptionMath.RiskFreeRate;

	internal static bool IsPass(VerifyVerdict verdict) => verdict is VerifyVerdict.Match or VerifyVerdict.SpotShift;

	private static string JoinNote(string a, string b) => a == "" ? b : b == "" ? a : $"{a} · {b}";

	private static async Task<List<VerifyRow>> CompareCascadeDayAsync(
		DateOnly date, string ticker, OpenerCascadeConfig cascade,
		List<LiveWatchProposal> dayProposals,
		BacktestResult btResult, IReadOnlyList<(DateTime Date, double Rate)> rateHistory,
		CancellationToken cancellation)
	{
		var rows = new List<VerifyRow>();
		var btOpens = btResult.Fills.Where(f => f.Kind == BacktestFillKind.Open).OrderBy(f => f.Date).ToList();

		if (dayProposals.Count == 0 && btOpens.Count == 0)
		{
			rows.Add(new VerifyRow(date, "—", null, null, VerifyVerdict.Match, "no trigger either side"));
			return rows;
		}

		// Pair live proposals and backtest opens by inferred setup / structure kind.
		var matchedBt = new HashSet<long>();
		var dayDt = date.ToDateTime(TimeOnly.MinValue);
		double? dayRate = rateHistory.Where(r => r.Date.Date <= dayDt).Select(r => (double?)r.Rate).LastOrDefault();
		CascadeReplaySession? replaySession = null;

		foreach (var live in dayProposals)
		{
			var btOpen = btOpens.FirstOrDefault(b => !matchedBt.Contains(b.LineageId) && string.Equals(b.StrategyKind, live.Structure, StringComparison.OrdinalIgnoreCase));
			if (btOpen != null) matchedBt.Add(btOpen.LineageId);

			if (btOpen != null)
			{
				var sameLegs = SameLegSet(live.Legs, btOpen.Legs);
				var minuteDiff = Math.Abs((btOpen.Date - live.DecisionEt).TotalMinutes);
				VerifyVerdict verdict;
				string detail;
				if (sameLegs && minuteDiff <= 2.0)
				{
					verdict = VerifyVerdict.Match;
					detail = "";
				}
				else if (minuteDiff <= 15.0)
				{
					// Check exact minute via offline CascadeReplaySession to see if the signal itself confirmed at live's minute.
					var exactNote = await CheckExactMinuteCascadeAsync(ticker, cascade, dayDt, live, dayRate, () => replaySession, s => replaySession = s, cancellation);
					verdict = VerifyVerdict.CadenceOffset;
					detail = $"grid {(live.DecisionEt - btOpen.Date).TotalMinutes:+0;-0}m{exactNote}";
				}
				else
				{
					// Beyond one cadence step plus slack the signal confirmed at a genuinely different time: a timing divergence, not a leg flip.
					verdict = VerifyVerdict.Mismatch;
					detail = $"{Math.Round(minuteDiff)}m apart";
				}

				rows.Add(new VerifyRow(date, live.CascadeSetup?.ToString() ?? live.Structure, live, btOpen, verdict, detail));
			}
			else
			{
				var exactNote = await CheckExactMinuteCascadeAsync(ticker, cascade, dayDt, live, dayRate, () => replaySession, s => replaySession = s, cancellation);
				rows.Add(new VerifyRow(date, live.CascadeSetup?.ToString() ?? live.Structure, live, null, VerifyVerdict.Mismatch, $"live only {live.DecisionEt:HH:mm}{exactNote}"));
			}
		}

		// Any backtest opens not matched to a live proposal.
		foreach (var btOpen in btOpens.Where(b => !matchedBt.Contains(b.LineageId)))
			rows.Add(new VerifyRow(date, btOpen.StrategyKind, null, btOpen, VerifyVerdict.Mismatch, $"bt only {btOpen.Date:HH:mm}"));

		return rows;
	}

	private static async Task<string> CheckExactMinuteCascadeAsync(
		string ticker, OpenerCascadeConfig cascade, DateTime dayDt, LiveWatchProposal live, double? dayRate,
		Func<CascadeReplaySession?> getSession, Action<CascadeReplaySession?> setSession, CancellationToken ct)
	{
		if (live.CascadeSetup == null) return "";
		try
		{
			var session = getSession();
			if (session == null)
			{
				var cache = new CascadeReplayCache(new());
				var (opened, _) = await CascadeReplaySession.OpenAsync(ticker, dayDt, cache, dayRate, ct);
				session = opened;
				setSession(session);
			}
			if (session == null) return "";
			var read = await session.ReadAsync(MinuteOf(live.DecisionEt), ct);
			if (read == null) return "";
			// Confirmed as the config confirms it (each setup at its own trigger), not at the reading's default trigger.
			var confirmed = cascade.Confirmed(read.Reading);
			var mine = confirmed.FirstOrDefault(s => s.Regime == live.CascadeSetup.Value);
			return mine != null ? $", offline confirms {mine.Score}" : $", offline {(confirmed.Count > 0 ? confirmed[0].Regime : CascadeRegime.Neutral)}";
		}
		catch
		{
			return "";
		}
	}

	/// <summary>A structure's legs split by direction: option types present, and the (expiry, strike) of each short and
	/// long leg, each list sorted so the two sides pair leg-for-leg.</summary>
	private sealed record LegSkeleton(HashSet<string> Types, List<(DateTime Expiry, decimal Strike)> Shorts, List<(DateTime Expiry, decimal Strike)> Longs)
	{
		public IEnumerable<DateTime> Expiries => Shorts.Concat(Longs).Select(l => l.Expiry).OrderBy(e => e);
	}

	private static LegSkeleton SkeletonOf(IEnumerable<(string Action, string Symbol)> legs)
	{
		var types = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var shorts = new List<(DateTime, decimal)>();
		var longs = new List<(DateTime, decimal)>();
		foreach (var (action, symbol) in legs)
		{
			var opt = ParsingHelpers.ParseOptionSymbol(symbol);
			if (opt == null) continue;
			types.Add(opt.CallPut);
			(action.Equals("sell", StringComparison.OrdinalIgnoreCase) ? shorts : longs).Add((opt.ExpiryDate.Date, opt.Strike));
		}
		shorts.Sort();
		longs.Sort();
		return new LegSkeleton(types, shorts, longs);
	}

	/// <summary>Every pair is within <paramref name="maxDays"/> calendar days and one strike step (both lists already sorted).</summary>
	private static bool Adjacent(List<(DateTime Expiry, decimal Strike)> a, List<(DateTime Expiry, decimal Strike)> b, int maxDays, decimal step) =>
		a.Count == b.Count && a.Zip(b).All(p => Math.Abs((p.First.Expiry - p.Second.Expiry).Days) <= maxDays && Math.Abs(p.First.Strike - p.Second.Strike) <= step);

	internal static bool ScoresTie(decimal? live, decimal? bt) =>
		live.HasValue && bt.HasValue && Math.Abs(bt.Value - live.Value) <= ScoreTieTolerance * Math.Max(Math.Abs(live.Value), Math.Abs(bt.Value));

	/// <summary>Names the score tie the two quote feeds broke differently, or null. Each requires the same structure (checked
	/// by the caller) and finalScores within the tie tolerance:
	/// (a) opposite-side ATM tie — opposite call/put, same short strike(s)+expiry and long expiry, spot within one step of every short strike;
	/// (b) adjacent long-strike tie — same side and short leg(s), long leg same expiry within one strike;
	/// (c) adjacent long-expiry tie — same side and short leg(s), long leg a neighboring listed expiry within one strike;
	/// (d) adjacent short-expiry tie — same side, short leg a neighboring listed expiry within one strike, long leg equal or within (c).</summary>
	private static string? ClassifyTie(LegSkeleton live, LegSkeleton bt, decimal? spot, decimal step, bool scoresTie)
	{
		if (!scoresTie || live.Types.Count == 0) return null;
		var sameShort = live.Shorts.SequenceEqual(bt.Shorts);
		var sameSide = live.Types.SetEquals(bt.Types);

		var opposite = !live.Types.Overlaps(bt.Types);
		var sameLongExpiries = live.Longs.Select(l => l.Expiry).SequenceEqual(bt.Longs.Select(l => l.Expiry));
		var nearAtm = spot.HasValue && live.Shorts.Concat(bt.Shorts).All(s => Math.Abs(spot.Value - s.Strike) <= step);
		if (opposite && sameShort && sameLongExpiries && nearAtm)
			return "ATM side tie";

		if (!sameSide) return null;
		if (sameShort && Adjacent(live.Longs, bt.Longs, 0, step))
			return "adj. long strike";
		if (sameShort && Adjacent(live.Longs, bt.Longs, LongExpiryBandDays, step))
			return "adj. long expiry";
		var shortExpiryDiffers = !live.Shorts.Select(s => s.Expiry).SequenceEqual(bt.Shorts.Select(s => s.Expiry));
		if (shortExpiryDiffers && Adjacent(live.Shorts, bt.Shorts, ShortExpiryBandDays, step) && Adjacent(live.Longs, bt.Longs, LongExpiryBandDays, step))
			return "adj. short expiry";
		return null;
	}

	/// <summary>The verdict and a short note naming the divergence (empty for an identical-legs match). Different legs whose P&L curves
	/// agree within <see cref="CurveMatchTolerance"/> are the same trade: a <see cref="VerifyVerdict.SpotShift"/> when the strikes moved
	/// with the entry-spot gap, else a <see cref="VerifyVerdict.Match"/>. Score and spot deltas are not in the note: the <c>--detail</c>
	/// ledger shows them in their own columns.</summary>
	internal static (VerifyVerdict Verdict, string Note) ClassifyScoredComparison(LiveWatchProposal live, BacktestFill btOpen, decimal strikeStep, double riskFreeRate)
	{
		if (!string.Equals(live.Structure, btOpen.StrategyKind, StringComparison.OrdinalIgnoreCase))
			return (VerifyVerdict.Mismatch, $"bt {btOpen.StrategyKind}");

		if (SameLegSet(live.Legs, btOpen.Legs))
			return (VerifyVerdict.Match, "");

		var step = strikeStep > 0m ? strikeStep : 1m;
		var liveLegs = live.Legs.Select(l => (l.Action, l.Symbol)).ToList();
		var btLegs = btOpen.Legs.Select(l => (Action: l.Side == Side.Buy ? "buy" : "sell", l.Symbol)).ToList();
		var (verdict, note) = ClassifyLegDivergence(live, btOpen, liveLegs, btLegs, step);

		if (CurveGap(live, btOpen, riskFreeRate) is not { } gap)
			return (verdict, note);
		var curveNote = $"curve Δ {gap * 100:F0}%";
		if (gap > CurveMatchTolerance)
			return (verdict, JoinNote(note, curveNote));
		var spotDelta = btOpen.Spot - live.Spot;
		// Notes read Live − Backtest, as wa ai compare's Δ does: how live's pick sat relative to the backtest's.
		// A spot shift is strikes following spot on the same listings; a moved expiry is not something spot explains.
		if (verdict == VerifyVerdict.Shift && SameLegShape(ParsePaired(liveLegs), ParsePaired(btLegs)) && IsSpotDriven(ParsePaired(liveLegs), ParsePaired(btLegs), spotDelta, step))
			return (VerifyVerdict.SpotShift, JoinNote($"spot {-spotDelta:+0.00;-0.00} → {note}", curveNote));
		return (VerifyVerdict.Match, JoinNote(note, curveNote));
	}

	/// <summary>The strict leg-level verdict for two different leg sets of the same structure: a named score tie, an expiry mismatch, a
	/// leg flip, or a shift (strikes and/or neighboring-listing expiries).</summary>
	private static (VerifyVerdict Verdict, string Note) ClassifyLegDivergence(
		LiveWatchProposal live, BacktestFill btOpen, List<(string Action, string Symbol)> liveLegs, List<(string Action, string Symbol)> btLegs, decimal step)
	{
		var liveSkeleton = SkeletonOf(liveLegs);
		var btSkeleton = SkeletonOf(btLegs);
		var tie = ClassifyTie(liveSkeleton, btSkeleton, live.Spot > 0m ? live.Spot : btOpen.Spot, step, ScoresTie(live.FinalScore, btOpen.FinalScore));
		if (tie != null)
			return (VerifyVerdict.NearTie, tie);

		var liveParsed = ParsePaired(liveLegs);
		var btParsed = ParsePaired(btLegs);
		string? expiryNote = null;
		if (!liveSkeleton.Expiries.SequenceEqual(btSkeleton.Expiries))
		{
			// The same trade on the neighboring weekly or monthly listing is a shift of that leg, not a different trade.
			if (!NeighborListings(liveParsed, btParsed))
				return (VerifyVerdict.Mismatch, "expiries differ");
			expiryNote = string.Join(", ", liveParsed.Zip(btParsed).Where(p => p.First.Opt.ExpiryDate.Date != p.Second.Opt.ExpiryDate.Date)
				.Select(p => $"{p.First.Action} exp {p.First.Opt.ExpiryDate:MM/dd}→{p.Second.Opt.ExpiryDate:MM/dd}"));
		}
		// Same expiries. When every paired leg keeps its action, expiry and call/put, only strikes moved: a shift, not a leg flip (a flip
		// changes a leg's type or side).
		else if (!SameLegShape(liveParsed, btParsed))
			return (VerifyVerdict.LegFlip, !liveSkeleton.Types.Overlaps(btSkeleton.Types) ? $"{TypeName(liveSkeleton.Types)}→{TypeName(btSkeleton.Types)}" : "side flip");

		var shifts = StrikeShifts(liveParsed, btParsed);
		var strikeNote = shifts.All(s => s.Shift == 0m) ? ""
			: shifts.Select(s => s.Shift).Distinct().Count() == 1 ? $"strike {-shifts[0].Shift:+0.##;-0.##;0}"
			: string.Join(", ", shifts.Select(s => $"{s.Action} {-s.Shift:+0.##;-0.##;0}"));
		return (VerifyVerdict.Shift, JoinNote(expiryNote ?? "", strikeNote));
	}

	/// <summary>Both leg sets (from <see cref="ParsePaired"/>) pair leg-for-leg on action and call/put, and each paired leg's expiry is the same
	/// or its neighboring listing: within <see cref="ShortExpiryBandDays"/> for a short, <see cref="LongExpiryBandDays"/> for a long.</summary>
	private static bool NeighborListings(List<(string Action, OptionParsed Opt)> live, List<(string Action, OptionParsed Opt)> bt) =>
		live.Count == bt.Count && live.Zip(bt).All(p =>
			p.First.Action == p.Second.Action &&
			string.Equals(p.First.Opt.CallPut, p.Second.Opt.CallPut, StringComparison.OrdinalIgnoreCase) &&
			Math.Abs((p.First.Opt.ExpiryDate.Date - p.Second.Opt.ExpiryDate.Date).Days) <= (p.First.Action == "sell" ? ShortExpiryBandDays : LongExpiryBandDays));

	private static List<(string Action, decimal Shift)> StrikeShifts(List<(string Action, OptionParsed Opt)> live, List<(string Action, OptionParsed Opt)> bt) =>
		live.Zip(bt, (a, b) => (a.Action, Shift: b.Opt.Strike - a.Opt.Strike)).ToList();

	/// <summary>Every strike moved in the direction of <paramref name="spotDelta"/> (or stayed), at least one moved, and none moved further
	/// than the spot gap rounded up to the strike grid. Legs must already pair leg-for-leg (<see cref="SameLegShape"/>).</summary>
	internal static bool IsSpotDriven(List<(string Action, OptionParsed Opt)> live, List<(string Action, OptionParsed Opt)> bt, decimal spotDelta, decimal step)
	{
		var shifts = StrikeShifts(live, bt).Select(s => s.Shift).ToList();
		var bound = Math.Ceiling(Math.Abs(spotDelta) / step) * step;
		return spotDelta != 0m && shifts.Any(s => s != 0m) && shifts.All(s => s == 0m || (Math.Sign(s) == Math.Sign(spotDelta) && Math.Abs(s) <= bound));
	}

	/// <summary>The largest gap between the two picks' P&L-per-share curves (<see cref="PayoffCurve"/>, each from its own entry spot and
	/// instant to its own earliest expiry: the date its structure is built around and its break-evens are quoted at), as a fraction of the
	/// larger |P&L| either curve reaches on the grid. The grid spans the live pick's rep IV move to live's horizon. Valuing both at the
	/// earlier of two different short expiries would price one short at intrinsic and the other with a day's time value left, a gap
	/// that is the horizon's, not the trades' (SPY.DC2 2026-11-24: 25% at the shared 11/30 horizon, 16.7% each at its own). Null when a
	/// leg price, a spot or the rep IV is missing.</summary>
	internal static double? CurveGap(LiveWatchProposal live, BacktestFill btOpen, double riskFreeRate)
	{
		var liveLegs = live.Legs.Select(l => ToCurveLeg(l.Action, l.Symbol, l.PricePerShare)).ToList();
		var btLegs = btOpen.Legs.Select(l => ToCurveLeg(l.Side == Side.Buy ? "buy" : "sell", l.Symbol, l.PricePerShare)).ToList();
		if (liveLegs.Any(l => l == null) || btLegs.Any(l => l == null) || live.Spot <= 0m || btOpen.Spot <= 0m || (live.RepIv ?? btOpen.RepIv) is not { } repIv)
			return null;

		var liveHorizon = liveLegs.Min(l => PayoffCurve.ExpiryClose(l!.Opt));
		var btHorizon = btLegs.Min(l => PayoffCurve.ExpiryClose(l!.Opt));
		var moves = PayoffCurve.MoveGrid((double)repIv, Pricing.MarketClock.Between(Pricing.ClockWeights.Calendar, live.TimestampEt, liveHorizon).CalendarYears);
		var liveCurve = PayoffCurve.PnlAt(liveLegs!, live.Spot, live.TimestampEt, liveHorizon, moves, riskFreeRate);
		var btCurve = PayoffCurve.PnlAt(btLegs!, btOpen.Spot, btOpen.Date, btHorizon, moves, riskFreeRate);
		var scale = liveCurve.Concat(btCurve).Max(Math.Abs);
		return scale > 0.0 ? liveCurve.Zip(btCurve, (a, b) => Math.Abs(a - b)).Max() / scale : null;
	}

	private static CurveLeg? ToCurveLeg(string action, string symbol, decimal? price) =>
		ParsingHelpers.ParseOptionSymbol(symbol) is { } opt && price is { } p ? new CurveLeg(action.Equals("sell", StringComparison.OrdinalIgnoreCase) ? -1 : 1, opt, p) : null;

	private static string TypeName(IReadOnlySet<string> types) => types.Count != 1 ? "mixed" : types.Contains("C") ? "call" : "put";

	/// <summary>Legs parsed and sorted by action, expiry, call/put, then strike, so two leg sets pair leg-for-leg.</summary>
	private static List<(string Action, OptionParsed Opt)> ParsePaired(IEnumerable<(string Action, string Symbol)> legs) =>
		legs.Select(l => (Action: l.Action.ToLowerInvariant(), Opt: ParsingHelpers.ParseOptionSymbol(l.Symbol)))
			.Where(x => x.Opt != null)
			.Select(x => (x.Action, Opt: x.Opt!))
			.OrderBy(x => x.Action, StringComparer.Ordinal)
			.ThenBy(x => x.Opt.ExpiryDate.Date)
			.ThenBy(x => x.Opt.CallPut, StringComparer.OrdinalIgnoreCase)
			.ThenBy(x => x.Opt.Strike)
			.ToList();

	/// <summary>Both leg sets (from <see cref="ParsePaired"/>) pair leg-for-leg on action, expiry and call/put; strikes may differ.</summary>
	private static bool SameLegShape(List<(string Action, OptionParsed Opt)> a, List<(string Action, OptionParsed Opt)> b) =>
		a.Count == b.Count && a.Zip(b).All(p =>
			p.First.Action == p.Second.Action &&
			p.First.Opt.ExpiryDate.Date == p.Second.Opt.ExpiryDate.Date &&
			string.Equals(p.First.Opt.CallPut, p.Second.Opt.CallPut, StringComparison.OrdinalIgnoreCase));

	internal static bool SameLegSet(IReadOnlyList<VerifyLeg> a, IReadOnlyList<BacktestLegFill> b)
	{
		if (a.Count != b.Count) return false;
		var setA = a.Select(l => $"{l.Action.ToLowerInvariant()}:{l.Symbol.ToUpperInvariant()}").OrderBy(s => s, StringComparer.Ordinal).ToList();
		var setB = b.Select(l => $"{(l.Side == Side.Buy ? "buy" : "sell")}:{l.Symbol.ToUpperInvariant()}").OrderBy(s => s, StringComparer.Ordinal).ToList();
		return setA.SequenceEqual(setB);
	}

	/// <summary>The opener's captured per-leg NBBO (<c>diagnostic.probe.legQuotes</c>), keyed by OCC symbol.</summary>
	private static Dictionary<string, LiveLegQuote> ParseLegQuotes(JsonElement root)
	{
		var quotes = new Dictionary<string, LiveLegQuote>(StringComparer.OrdinalIgnoreCase);
		if (root.TryGetProperty("diagnostic", out var diag) && diag.ValueKind == JsonValueKind.Object
			&& diag.TryGetProperty("probe", out var probe) && probe.ValueKind == JsonValueKind.Object
			&& probe.TryGetProperty("legQuotes", out var lq) && lq.ValueKind == JsonValueKind.Array)
		{
			foreach (var q in lq.EnumerateArray())
			{
				var sym = Str(q, "symbol");
				if (sym == null) continue;
				quotes[sym] = new LiveLegQuote(Dec(q, "bid"), Dec(q, "ask"));
			}
		}
		return quotes;
	}

	private static List<VerifyLeg> ParseProposalLegs(JsonElement root, IReadOnlyDictionary<string, LiveLegQuote> legQuotes)
	{
		var legs = new List<VerifyLeg>();
		if (!root.TryGetProperty("legs", out var legsEl) || legsEl.ValueKind != JsonValueKind.Array)
			return legs;

		foreach (var l in legsEl.EnumerateArray())
		{
			var sym = Str(l, "symbol");
			var act = Str(l, "action");
			if (sym == null || act == null) continue;
			var mid = legQuotes.GetValueOrDefault(sym)?.Mid;
			legs.Add(new VerifyLeg(act, sym, mid > 0m ? mid : null));
		}
		return legs;
	}

	private static List<decimal> ParseBreakevens(JsonElement root)
	{
		var bes = new List<decimal>();
		if (root.TryGetProperty("breakevens", out var el) && el.ValueKind == JsonValueKind.Array)
			foreach (var b in el.EnumerateArray())
				if (b.ValueKind == JsonValueKind.Number)
					bes.Add(b.GetDecimal());
		bes.Sort();
		return bes;
	}

	private static DateTime? ParseEasternTs(string? ts) =>
		!string.IsNullOrWhiteSpace(ts) && DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dto)
			? MarketTime.ToEt(dto).DateTime
			: null;

	private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
	private static decimal? Dec(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
}
