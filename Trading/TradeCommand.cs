using Spectre.Console;
using Spectre.Console.Cli;
using Spectre.Console.Rendering;
using System.ComponentModel;
using System.Globalization;
using WebullAnalytics.AI;
using WebullAnalytics.Api;
using WebullAnalytics.Positions;

namespace WebullAnalytics.Trading;

// ─── Branch & shared settings ─────────────────────────────────────────────────

internal abstract class TradeSubcommandSettings : CommandSettings
{
	[CommandOption("--account <VALUE>")]
	[Description("Account alias or ID from api-config.json (defaults to defaultAccount).")]
	public string? Account { get; set; }
}

internal static class TradeContext
{
	/// <summary>Loads config, resolves the account, prints the environment banner. Returns null on any failure.</summary>
	internal static TradeAccount? ResolveOrExit(string? accountFlag, bool quietBanner = false)
	{
		var config = TradeConfig.Load();
		if (config == null) return null;
		var account = TradeConfig.Resolve(config, accountFlag);
		if (account == null) return null;

		if (!quietBanner)
			PrintBanner(account);
		return account;
	}

	internal static void PrintBanner(TradeAccount account)
	{
		var tag = account.Sandbox ? "[green][[SANDBOX]][/]" : "[red bold][[PRODUCTION]][/]";
		var redact = string.IsNullOrEmpty(account.AppKey) ? "?" : account.AppKey[..Math.Min(4, account.AppKey.Length)] + "…";
		AnsiConsole.MarkupLine($"{tag}  alias: [bold]{Markup.Escape(account.Alias)}[/]  account: [bold]{Markup.Escape(account.AccountId)}[/]  app-key: {redact}");
	}

	/// <summary>Prompts the user for yes/no. Returns false on EOF or anything other than y/yes (case-insensitive).</summary>
	internal static bool Confirm(string prompt)
	{
		AnsiConsole.Markup($"{prompt} [[y/N]] ");
		var input = Console.ReadLine();
		if (input == null) { AnsiConsole.WriteLine(); return false; }
		var t = input.Trim().ToLowerInvariant();
		return t == "y" || t == "yes";
	}

	/// <summary>Formats an API-returned decimal-string as USD currency. Returns "-" if null/empty, returns the raw string if not a decimal.</summary>
	internal static string FormatCurrency(string? raw)
	{
		if (string.IsNullOrEmpty(raw)) return "-";
		if (!decimal.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d)) return raw;
		var sign = d < 0m ? "-" : "";
		return $"{sign}${Math.Abs(d).ToString("N2", System.Globalization.CultureInfo.InvariantCulture)}";
	}

	/// <summary>Formats an API-returned decimal-string as a quantity with no trailing zeros. Returns "-" if null/empty, returns the raw string if not a decimal.</summary>
	internal static string FormatQty(string? raw)
	{
		if (string.IsNullOrEmpty(raw)) return "-";
		if (!decimal.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d)) return raw;
		return d.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
	}

	internal static string FormatPercent(string? raw)
	{
		if (string.IsNullOrEmpty(raw)) return "-";
		if (!decimal.TryParse(raw, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d)) return raw;
		var pct = Math.Abs(d) <= 1m ? d * 100m : d;
		return $"{pct.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}%";
	}

	internal static List<Panel> BuildPositionPanels(List<WebullOpenApiClient.AccountHolding> holdings)
	{
		var panels = new List<Panel>(holdings.Count);
		foreach (var holding in holdings)
			panels.Add(BuildPositionPanel(holding));
		return panels;
	}

	internal static Panel BuildPositionPanel(WebullOpenApiClient.AccountHolding holding)
	{
		var symbol = string.IsNullOrWhiteSpace(holding.Symbol) ? "-" : holding.Symbol;
		var instrumentType = string.IsNullOrWhiteSpace(holding.InstrumentType) ? "-" : holding.InstrumentType;
		var title = $"{symbol} ({instrumentType} {FormatQty(holding.Quantity)}x)";
		var items = new List<IRenderable>();

		var summary = new List<string>();
		if (!string.IsNullOrWhiteSpace(holding.OptionStrategy)) summary.Add($"Strategy: {holding.OptionStrategy}");
		if (!string.IsNullOrWhiteSpace(holding.PositionId)) summary.Add($"Position ID: {holding.PositionId}");
		if (!string.IsNullOrWhiteSpace(holding.Currency)) summary.Add($"Currency: {holding.Currency}");
		if (!string.IsNullOrWhiteSpace(holding.Proportion)) summary.Add($"Weight: {FormatPercent(holding.Proportion)}");
		if (summary.Count > 0)
			items.Add(new Text(string.Join(" │ ", summary)));

		items.Add(new Text($"Cost Price: {FormatCurrency(holding.CostPrice)} │ Last Price: {FormatCurrency(holding.LastPrice)} │ Cost: {FormatCurrency(holding.Cost)} │ Market Value: {FormatCurrency(holding.MarketValue)}"));
		items.Add(new Text($"Unrealized P/L: {FormatCurrency(holding.UnrealizedProfitLoss)} ({FormatPercent(holding.UnrealizedProfitLossRate)}) │ Day P/L: {FormatCurrency(holding.DayProfitLoss)} │ Day Realized P/L: {FormatCurrency(holding.DayRealizedProfitLoss)}"));

		if (holding.Legs is { Count: > 0 })
		{
			items.Add(new Text(""));
			items.Add(new Markup("[bold]Legs:[/]"));
			foreach (var leg in holding.Legs)
			{
				var legParts = new List<string> { string.IsNullOrWhiteSpace(leg.Symbol) ? "-" : leg.Symbol };
				if (!string.IsNullOrWhiteSpace(leg.InstrumentType)) legParts.Add($"[{leg.InstrumentType}]");
				if (!string.IsNullOrWhiteSpace(leg.OptionType)) legParts.Add(leg.OptionType);
				if (!string.IsNullOrWhiteSpace(leg.OptionExercisePrice)) legParts.Add($"strike={FormatCurrency(leg.OptionExercisePrice)}");
				if (!string.IsNullOrWhiteSpace(leg.OptionExpireDate)) legParts.Add($"exp={leg.OptionExpireDate}");
				if (!string.IsNullOrWhiteSpace(leg.LastPrice)) legParts.Add($"last={FormatCurrency(leg.LastPrice)}");
				if (!string.IsNullOrWhiteSpace(leg.Cost)) legParts.Add($"cost={FormatCurrency(leg.Cost)}");
				if (!string.IsNullOrWhiteSpace(leg.UnrealizedProfitLoss)) legParts.Add($"uPnL={FormatCurrency(leg.UnrealizedProfitLoss)}");
				if (!string.IsNullOrWhiteSpace(leg.Proportion)) legParts.Add($"weight={FormatPercent(leg.Proportion)}");
				items.Add(new Text($"- {string.Join(" ", legParts)}"));
			}
		}

		return new Panel(new Rows(items))
		{
			Header = new PanelHeader(title),
			Expand = true,
			Border = BoxBorder.Rounded,
		};
	}

	internal static List<string> FormatPositions(List<WebullOpenApiClient.AccountHolding> holdings)
	{
		if (holdings.Count == 0)
			return ["No positions."];

		var lines = new List<string> { $"{holdings.Count} position(s):" };

		for (var i = 0; i < holdings.Count; i++)
		{
			var holding = holdings[i];
			var instrumentType = string.IsNullOrWhiteSpace(holding.InstrumentType) ? "-" : holding.InstrumentType;
			var symbol = string.IsNullOrWhiteSpace(holding.Symbol) ? "-" : holding.Symbol;
			var header = $"{symbol} [{instrumentType}] qty={FormatQty(holding.Quantity)}";
			if (!string.IsNullOrWhiteSpace(holding.OptionStrategy))
				header += $" strategy={holding.OptionStrategy}";
			lines.Add(header);
			lines.Add($"  Cost Price: {FormatCurrency(holding.CostPrice)}  Last Price: {FormatCurrency(holding.LastPrice)}  Cost: {FormatCurrency(holding.Cost)}  Market Value: {FormatCurrency(holding.MarketValue)}");
			lines.Add($"  Unrealized P/L: {FormatCurrency(holding.UnrealizedProfitLoss)} ({FormatPercent(holding.UnrealizedProfitLossRate)})  Day P/L: {FormatCurrency(holding.DayProfitLoss)}  Day Realized P/L: {FormatCurrency(holding.DayRealizedProfitLoss)}");

			var metadata = new List<string>();
			if (!string.IsNullOrWhiteSpace(holding.PositionId)) metadata.Add($"Position ID: {holding.PositionId}");
			if (!string.IsNullOrWhiteSpace(holding.Currency)) metadata.Add($"Currency: {holding.Currency}");
			if (!string.IsNullOrWhiteSpace(holding.Proportion)) metadata.Add($"Proportion: {FormatPercent(holding.Proportion)}");
			if (metadata.Count > 0)
				lines.Add($"  {string.Join("  ", metadata)}");

			if (holding.Legs is { Count: > 0 })
			{
				lines.Add("  Legs:");
				foreach (var leg in holding.Legs)
				{
					var legParts = new List<string> { string.IsNullOrWhiteSpace(leg.Symbol) ? "-" : leg.Symbol };
					if (!string.IsNullOrWhiteSpace(leg.InstrumentType)) legParts.Add($"[{leg.InstrumentType}]");
					if (!string.IsNullOrWhiteSpace(leg.OptionType)) legParts.Add(leg.OptionType);
					if (!string.IsNullOrWhiteSpace(leg.OptionExercisePrice)) legParts.Add($"strike={FormatCurrency(leg.OptionExercisePrice)}");
					if (!string.IsNullOrWhiteSpace(leg.OptionExpireDate)) legParts.Add($"exp={leg.OptionExpireDate}");
					if (!string.IsNullOrWhiteSpace(leg.LastPrice)) legParts.Add($"last={FormatCurrency(leg.LastPrice)}");
					if (!string.IsNullOrWhiteSpace(leg.Cost)) legParts.Add($"cost={FormatCurrency(leg.Cost)}");
					if (!string.IsNullOrWhiteSpace(leg.UnrealizedProfitLoss)) legParts.Add($"uPnL={FormatCurrency(leg.UnrealizedProfitLoss)}");
					if (!string.IsNullOrWhiteSpace(leg.Proportion)) legParts.Add($"weight={FormatPercent(leg.Proportion)}");
					lines.Add($"    - {string.Join(" ", legParts)}");
				}
			}

			if (i < holdings.Count - 1)
				lines.Add(string.Empty);
		}

		return lines;
	}

	/// <summary>Synthesizes an OCC option symbol from leg fields. Returns null if any required field is missing/malformed.</summary>
	/// <summary>Extracts the order's placement epoch (ms) for sorting. Prefers numeric place_time;
	/// falls back to parsing ISO place_time_at; returns 0 when both are absent.</summary>
	internal static long GetPlaceEpochMs(WebullOpenApiClient.OpenOrder co)
	{
		var o = co.Orders?.FirstOrDefault();
		if (o == null) return 0;
		if (!string.IsNullOrEmpty(o.PlaceTime) && long.TryParse(o.PlaceTime, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var ms)) return ms;
		if (!string.IsNullOrEmpty(o.PlaceTimeAt) && System.DateTime.TryParse(o.PlaceTimeAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dt))
			return new System.DateTimeOffset(dt, System.TimeSpan.Zero).ToUnixTimeMilliseconds();
		return 0;
	}

	internal static string? BuildOccSymbol(WebullOpenApiClient.OrderDetailLeg leg)
	{
		if (string.IsNullOrEmpty(leg.Symbol) || string.IsNullOrEmpty(leg.OptionType) || string.IsNullOrEmpty(leg.OptionExpireDate) || string.IsNullOrEmpty(leg.StrikePrice))
			return null;
		if (!System.DateTime.TryParseExact(leg.OptionExpireDate, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var expiry))
			return null;
		if (!decimal.TryParse(leg.StrikePrice, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var strike))
			return null;
		var cp = leg.OptionType == "CALL" ? "C" : leg.OptionType == "PUT" ? "P" : null;
		if (cp == null) return null;
		return $"{leg.Symbol}{expiry:yyMMdd}{MatchKeys.OccSuffix(strike, cp)}";
	}
}

// ─── `trade place` ────────────────────────────────────────────────────────────

internal sealed class TradePlaceSettings : TradeSubcommandSettings
{
	[CommandArgument(0, "<trade>")]
	[Description("Comma-separated legs in ACTION:SYMBOL:QTY format. Example: \"buy:GME260501C00023000:1,sell:GME260501C00024000:1\"")]
	public string Trades { get; set; } = "";

	[CommandOption("--limit <VALUE>")]
	[Description("Absolute per-share net limit price (always positive). Required for --type limit.")]
	public string? Limit { get; set; }

	[CommandOption("--side <VALUE>")]
	[Description("Combo direction override: buy (net-debit, pay to open) or sell (net-credit, receive to open). Auto-inferred from the leg structure; only pass this for unusual constructions the inferrer gets wrong.")]
	public string? Side { get; set; }

	[CommandOption("--type <VALUE>")]
	[Description("Order type: limit|market|stop_loss|stop_loss_limit|trailing_stop_loss. Default: limit. Market is rejected for multi-leg orders.")]
	public string Type { get; set; } = "limit";

	[CommandOption("--stop <VALUE>")]
	[Description("Stop trigger price (per share) for --type stop_loss|stop_loss_limit.")]
	public string? Stop { get; set; }

	[CommandOption("--protect <VALUE>")]
	[Description("Attach a GTC stop-loss at this per-share trigger price, which Webull activates once the order fills.")]
	public string? Protect { get; set; }

	[CommandOption("--protect-limit <VALUE>")]
	[Description("With --protect: make the attached stop a stop-limit with this per-share limit price.")]
	public string? ProtectLimit { get; set; }

	[CommandOption("--trail <VALUE>")]
	[Description("Trail distance for --type trailing_stop_loss, in --trail-type units.")]
	public string? Trail { get; set; }

	[CommandOption("--trail-type <VALUE>")]
	[Description("percentage|amount. Default: percentage.")]
	public string TrailType { get; set; } = "percentage";

	[CommandOption("--tif <VALUE>")]
	[Description("Time-in-force: day|gtc. Default: day.")]
	public string Tif { get; set; } = "day";

	/// <summary>Webull's support_trading_session values, lower-cased as the CLI takes them.</summary>
	internal static readonly string[] Sessions = ["core", "all", "night", "all_day"];

	/// <summary>Webull's order_type values, lower-cased as the CLI takes them.</summary>
	internal static readonly string[] OrderTypes = ["limit", "market", "stop_loss", "stop_loss_limit", "trailing_stop_loss"];

	[CommandOption("--session <VALUE>")]
	[Description("Trading sessions the order may work in: core (09:30-16:00 ET, default), all (04:00-20:00 ET, extended hours), night (20:00-04:00 ET) or all_day.")]
	public string Session { get; set; } = "core";

	[CommandOption("--strategy <VALUE>")]
	[Description("Override auto-detected strategy. Values: single|stock|vertical|calendar|diagonal|iron_condor|iron_butterfly|butterfly|condor|straddle|strangle|covered_call|protective_put|collar.")]
	public string? Strategy { get; set; }

	[CommandOption("--intent <VALUE>")]
	[Description("Option position_intent applied to order + every option leg: buy_to_open|sell_to_open|buy_to_close|sell_to_close. Omit to send no intent (legacy behavior).")]
	public string? Intent { get; set; }

	[CommandOption("--submit")]
	[Description("Actually place the order. Without this, runs preview only.")]
	public bool Submit { get; set; }

	[CommandOption("--debug")]
	[Description("Print the raw JSON payload that will be sent to the Webull API.")]
	public bool Debug { get; set; }
}

internal sealed class TradePlaceCommand : AsyncCommand<TradePlaceSettings>
{
	private static bool TryParsePositive(string text, string flag, out decimal? value)
	{
		value = null;
		if (!decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) || v <= 0m) { AnsiConsole.MarkupLine($"[red]Error:[/] {flag} '{Markup.Escape(text)}' must be a positive decimal."); return false; }
		value = v;
		return true;
	}

	protected override async Task<int> ExecuteAsync(CommandContext context, TradePlaceSettings s, CancellationToken cancellationToken)
	{
		var account = TradeContext.ResolveOrExit(s.Account);
		if (account == null) return 2;

		// 1. Parse legs.
		List<ParsedLeg> legs;
		try { legs = TradeLegParser.Parse(s.Trades); }
		catch (FormatException ex) { AnsiConsole.MarkupLine($"[red]Error parsing trade legs:[/] {Markup.Escape(ex.Message)}"); return 2; }

		if (legs.Any(l => l.Price != null || l.PriceKeyword != null))
		{
			AnsiConsole.MarkupLine("[red]Error:[/] per-leg @PRICE is not allowed in trade. Use --limit for the combo net price.");
			return 2;
		}

		// 2. Validate --type and the price fields it needs.
		var type = s.Type.ToLowerInvariant();
		if (!TradePlaceSettings.OrderTypes.Contains(type)) { AnsiConsole.MarkupLine($"[red]Error:[/] --type must be one of {string.Join(", ", TradePlaceSettings.OrderTypes)}."); return 2; }
		var needsLimit = type is "limit" or "stop_loss_limit";
		var needsStop = type is "stop_loss" or "stop_loss_limit";
		var needsTrail = type == "trailing_stop_loss";
		if (needsLimit != !string.IsNullOrEmpty(s.Limit)) { AnsiConsole.MarkupLine(needsLimit ? $"[red]Error:[/] --limit is required with --type {type}." : $"[red]Error:[/] --limit is not allowed with --type {type}."); return 2; }
		if (needsStop != !string.IsNullOrEmpty(s.Stop)) { AnsiConsole.MarkupLine(needsStop ? $"[red]Error:[/] --stop is required with --type {type}." : $"[red]Error:[/] --stop is only for stop_loss|stop_loss_limit."); return 2; }
		if (needsTrail != !string.IsNullOrEmpty(s.Trail)) { AnsiConsole.MarkupLine(needsTrail ? "[red]Error:[/] --trail is required with --type trailing_stop_loss." : "[red]Error:[/] --trail is only for trailing_stop_loss."); return 2; }
		if (type == "market" && legs.Count > 1) { AnsiConsole.MarkupLine("[red]Error:[/] multi-leg combo orders must be limit."); return 2; }
		var trailType = s.TrailType.ToLowerInvariant();
		if (trailType != "percentage" && trailType != "amount") { AnsiConsole.MarkupLine("[red]Error:[/] --trail-type must be 'percentage' or 'amount'."); return 2; }
		decimal? stop = null, trail = null, protect = null, protectLimit = null;
		if (!string.IsNullOrEmpty(s.Protect) && !TryParsePositive(s.Protect, "--protect", out protect)) return 2;
		if (!string.IsNullOrEmpty(s.ProtectLimit) && (protect == null || !TryParsePositive(s.ProtectLimit, "--protect-limit", out protectLimit))) { if (protect == null) AnsiConsole.MarkupLine("[red]Error:[/] --protect-limit needs --protect."); return 2; }
		if (needsStop && !TryParsePositive(s.Stop!, "--stop", out stop)) return 2;
		if (needsTrail && !TryParsePositive(s.Trail!, "--trail", out trail)) return 2;

		// 2b. Validate --tif.
		var tifLower = s.Tif.ToLowerInvariant();
		if (tifLower != "day" && tifLower != "gtc") { AnsiConsole.MarkupLine("[red]Error:[/] --tif must be 'day' or 'gtc'."); return 2; }
		if (!TradePlaceSettings.Sessions.Contains(s.Session.ToLowerInvariant())) { AnsiConsole.MarkupLine($"[red]Error:[/] --session must be one of {string.Join(", ", TradePlaceSettings.Sessions)}."); return 2; }

		decimal? limit = null;
		if (needsLimit)
		{
			if (!decimal.TryParse(s.Limit, NumberStyles.Any, CultureInfo.InvariantCulture, out var parsedLimit))
			{ AnsiConsole.MarkupLine($"[red]Error:[/] --limit '{Markup.Escape(s.Limit!)}' is not a valid decimal."); return 2; }
			if (parsedLimit < 0m)
			{ AnsiConsole.MarkupLine($"[red]Error:[/] --limit must be a positive absolute value. Use --side buy for net-debit orders, --side sell for net-credit orders."); return 2; }
			limit = parsedLimit;
		}

		// 3. Resolve strategy.
		string? strategy;
		try { strategy = s.Strategy != null ? NormalizeStrategyFlag(s.Strategy) : StrategyClassifier.Classify(legs); }
		catch (ArgumentException ex) { AnsiConsole.MarkupLine($"[red]Error:[/] {Markup.Escape(ex.Message)}"); return 2; }
		if (strategy == null)
		{ AnsiConsole.MarkupLine("[red]Error:[/] could not classify legs; pass --strategy explicitly."); return 2; }

		// 3a. Cross-expiry 4-leg structures aren't a single Webull combo ticket — the opener splits each into
		// two separate vertical orders (DiagonalVertical/CalendarVertical by expiry; DoubleCalendar/
		// DoubleDiagonal by call/put side). Placing all four legs as one order can't infer a single side and
		// would fail-closed later; instruct the user to place the two split orders instead.
		if (strategy is "DiagonalVertical" or "CalendarVertical" or "DoubleCalendar" or "DoubleDiagonal")
		{ AnsiConsole.MarkupLine($"[red]Error:[/] '{strategy}' must be placed as two separate orders — Webull rejects it as one 4-leg ticket. Use the two `wa trade place` lines from the proposal; each is a single vertical."); return 2; }

		// 3b. Validate leg count matches the declared/inferred strategy.
		var stockCount = legs.Count(l => l.Option == null);
		var optionCount = legs.Count(l => l.Option != null);
		string? legCountError = strategy switch
		{
			"Stock" => (stockCount == 1 && optionCount == 0) ? null : "Stock requires 1 equity leg, 0 option legs.",
			"Single" => (stockCount == 0 && optionCount == 1) ? null : "Single requires 0 equity legs, 1 option leg.",
			"Vertical" or "Calendar" or "Diagonal" or "Straddle" or "Strangle" => (stockCount == 0 && optionCount == 2) ? null : $"{strategy} requires 0 equity legs, 2 option legs.",
			"Butterfly" or "Condor" => (stockCount == 0 && optionCount == 3) ? null : $"{strategy} requires 0 equity legs, 3 option legs.",
			"IronButterfly" or "IronCondor" => (stockCount == 0 && optionCount == 4) ? null : $"{strategy} requires 0 equity legs, 4 option legs.",
			"CoveredCall" or "ProtectivePut" => (stockCount == 1 && optionCount == 1) ? null : $"{strategy} requires 1 equity leg, 1 option leg.",
			"Collar" => (stockCount == 1 && optionCount == 2) ? null : "Collar requires 1 equity leg, 2 option legs.",
			_ => null
		};
		if (legCountError != null)
		{ AnsiConsole.MarkupLine($"[red]Error:[/] {Markup.Escape(legCountError)}"); return 2; }

		// 4. Cross-underlying / single-root check for multi-leg.
		var optionRoots = legs.Where(l => l.Option != null).Select(l => l.Option!.Root).Distinct().ToList();
		if (optionRoots.Count > 1)
		{ AnsiConsole.MarkupLine("[red]Error:[/] combo order legs must share one underlying symbol."); return 2; }

		// 4a. A coarse-tick root's prices must sit on its tick (OptionPriceRounding.CoarseTickTickers): Webull took an SPXW vertical at 2.03
		// (SPXW combos trade in $0.05) and cancelled it, so refuse it here. Other roots are not checked.
		if (optionRoots.Count == 1 && OptionPriceRounding.CoarseTickTickers.Contains(optionRoots[0]))
		{
			foreach (var (price, flag) in new[] { (limit, "--limit"), (stop, "--stop") })
			{
				if (price is not decimal px) continue;
				var tick = OptionPriceRounding.Tick(px, optionCount, optionRoots[0]);
				if (px % tick == 0m) continue;
				AnsiConsole.MarkupLine($"[red]Error:[/] {flag} {px.ToString(CultureInfo.InvariantCulture)} is not on the {optionRoots[0]} tick for a {optionCount}-leg order (${tick.ToString("F2", CultureInfo.InvariantCulture)}); nearest is {OptionPriceRounding.RoundToTick(px, optionCount, optionRoots[0]).ToString("F2", CultureInfo.InvariantCulture)}.");
				return 2;
			}
		}

		// 5. Resolve combo side (explicit --side or inferred from leg structure).
		string? side;
		if (!string.IsNullOrEmpty(s.Side))
		{
			var normalized = s.Side.ToLowerInvariant();
			if (normalized != "buy" && normalized != "sell")
			{ AnsiConsole.MarkupLine("[red]Error:[/] --side must be 'buy' or 'sell'."); return 2; }
			side = normalized.ToUpperInvariant();
		}
		else
		{
			side = SideInferrer.Infer(legs, strategy);
			if (side == null)
			{ AnsiConsole.MarkupLine($"[red]Error:[/] cannot infer --side for strategy '{strategy}'. Pass --side buy (net-debit) or --side sell (net-credit) explicitly."); return 2; }
		}

		// 6. Build order.
		var positionIntent = string.IsNullOrWhiteSpace(s.Intent) ? OrderRequestBuilder.DeriveOptionIntent(side, opening: true) : s.Intent.ToUpperInvariant();
		var body = OrderRequestBuilder.Build(new OrderRequestBuilder.BuildParams(
			AccountId: account.AccountId,
			Legs: legs,
			Strategy: strategy,
			Side: side,
			OrderType: type.ToUpperInvariant(),
			LimitPrice: limit,
			TimeInForce: s.Tif.ToUpperInvariant(),
			// `trade place` opens positions, so default to {side}_TO_OPEN; --intent overrides (e.g. a manual
			// buy_to_close). Ignored by the builder for pure-stock orders (position_intent is option-only).
			PositionIntent: positionIntent,
			TradingSession: s.Session.ToUpperInvariant(),
			StopPrice: stop,
			TrailingType: needsTrail ? trailType.ToUpperInvariant() : null,
			TrailingStep: trail,
			ProtectiveStop: protect,
			ProtectiveLimit: protectLimit
		));

		AnsiConsole.MarkupLine($"[dim]Client order ID:[/] [bold]{Markup.Escape(body.NewOrders[0].ClientOrderId)}[/]  [dim]Strategy:[/] {Markup.Escape(strategy)}  [dim]Side:[/] {Markup.Escape(side)}  [dim]Type:[/] {type.ToUpperInvariant()}  [dim]TIF:[/] {s.Tif.ToUpperInvariant()}  [dim]Session:[/] {s.Session.ToUpperInvariant()}");
		if (s.Debug)
			AnsiConsole.MarkupLine($"[dim]Payload:[/] {Markup.Escape(OrderRequestBuilder.Serialize(body))}");

		// Pre-flight broker-truth check: warn (don't block) when a matching order is already pending.
		// Trade place is the manual path — the user invoked it explicitly, so we trust intent and
		// just surface the duplicate's details (client_order_id, side, qty, limit) so they can
		// abort at the Y/N prompt (no --submit) or knowingly proceed with --submit.
		var brokerState = new AI.BrokerStateService(account, AI.LocalOrderLedger.Default());
		var legsForFp = legs.Select(l => (l.Symbol, l.Action == LegAction.Buy ? "buy" : "sell")).ToList();
		try
		{
			await brokerState.RefreshAsync(cancellationToken);
			var matches = brokerState.FindPendingMatching(legsForFp);
			if (matches.Count > 0)
			{
				AnsiConsole.MarkupLine($"[yellow]warning:[/] {matches.Count} matching pending order(s) already at broker:");
				foreach (var m in matches)
				{
					var qty = m.TotalQuantity ?? "?";
					var price = m.LimitPrice ?? "MKT";
					AnsiConsole.MarkupLine($"  [yellow]•[/] client_order_id={Markup.Escape(m.ClientOrderId ?? "-")}  side={Markup.Escape(m.Side ?? "?")}  qty={Markup.Escape(qty)}  limit=${Markup.Escape(price)}  status={Markup.Escape(m.Status ?? "?")}");
				}
			}
		}
		catch (Exception ex)
		{
			AnsiConsole.MarkupLine($"[dim](could not check broker pending orders: {Markup.Escape(ex.Message)})[/]");
		}

		// 7. Preview.
		using var client = new WebullOpenApiClient(account);
		WebullOpenApiClient.PreviewResponse previewResponse;
		try
		{
			previewResponse = s.Debug
				? await client.PreviewOrderWithRawAsync(body)
				: new WebullOpenApiClient.PreviewResponse(await client.PreviewOrderAsync(body), "");
		}
		catch (WebullOpenApiException ex) { AnsiConsole.MarkupLine($"[red]Preview failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]"); return 3; }
		catch (HttpRequestException ex) { AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}"); return 3; }
		var preview = previewResponse.Result;
		var marginSummary = preview.TryGetMarginSummary();
		var marginText = string.IsNullOrEmpty(marginSummary) ? "" : $"  {Markup.Escape(marginSummary)}";
		// Webull's preview returns `estimated_cost` as an unsigned notional (qty * 100 * net price). Disambiguate by side:
		// BUY = debit (you pay), SELL = credit (you receive). Fees are returned for some previews (BUY) but omitted for
		// others (SELL credits); when absent, say so explicitly so the reader doesn't read silence as "$0 fees".
		var costLabel = side == "BUY" ? "debit" : "credit";
		var feesText = string.IsNullOrEmpty(preview.EstimatedTransactionFee) ? "(not provided)" : TradeContext.FormatCurrency(preview.EstimatedTransactionFee);
		AnsiConsole.MarkupLine($"[bold]Preview:[/] {costLabel}={TradeContext.FormatCurrency(preview.EstimatedCost)}  fees={Markup.Escape(feesText)}{marginText}");
		if (s.Debug)
			AnsiConsole.MarkupLine($"[dim]Preview response:[/] {Markup.Escape(previewResponse.RawJson)}");

		// Two paths to placement:
		//   - --submit present: explicit "I mean it" gate — auto-place, no Y/N prompt. Matches
		//     `wa ai scan --submit` / `wa ai watch --submit` so all three commands share one opt-in.
		//   - --submit absent: preview-only by default, but offer an interactive Y/N (default N) as
		//     a recovery path for "I previewed, looks good, place it" without re-running the command.
		//     Defaulting N prevents accidental submission from a stray Enter.
		if (!s.Submit && !TradeContext.Confirm("Submit anyway?")) { AnsiConsole.MarkupLine("[dim]Preview only. Exiting.[/]"); return 0; }

		try
		{
			// Sent through the shared local-order ledger, exactly as the auto-executors do: Webull's order history can lag a fill by
			// 10+ minutes, and until then a running `wa ai watch --submit` would not see this order — so a manual open would not
			// count toward the opener's daily cap, and the opener could stack its own open (or add to this position) in that window.
			var root = ParsingHelpers.ParseOptionSymbol(legs[0].Symbol)?.Root ?? legs[0].Symbol;
			var placed = await AI.OrderPlacement.PlaceAsync(ct => client.PlaceOrderAsync(body, ct), body, brokerState, root, legsForFp, isOpen: !positionIntent.EndsWith("_TO_CLOSE", StringComparison.Ordinal), CancellationToken.None);
			AnsiConsole.MarkupLine($"[green]Placed.[/] order_id={Markup.Escape(placed.OrderId ?? "-")}  client_order_id={Markup.Escape(placed.ClientOrderId ?? body.NewOrders[0].ClientOrderId)}");
			AnsiConsole.MarkupLine($"[dim]Check status with:[/] wa trade status {Markup.Escape(placed.ClientOrderId ?? body.NewOrders[0].ClientOrderId)}");
			return 0;
		}
		catch (AI.OrderOutcomeUnknownException ex)
		{
			AnsiConsole.MarkupLine($"[red bold]Outcome unknown:[/] {Markup.Escape(ex.Message)}");
			AnsiConsole.MarkupLine("[dim](Do not re-submit until `wa trade status` shows whether it was placed.)[/]");
			return 3;
		}
		catch (WebullOpenApiException ex)
		{
			AnsiConsole.MarkupLine($"[red]Place failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]");
			AnsiConsole.MarkupLine("[dim](Preview succeeded but place was rejected.)[/]");
			return 3;
		}
		catch (HttpRequestException ex)
		{
			AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}");
			AnsiConsole.MarkupLine("[dim](Preview succeeded but place could not be sent.)[/]");
			return 3;
		}
	}

	private static string NormalizeStrategyFlag(string flag) => flag.ToLowerInvariant() switch
	{
		"single" => "Single",
		"stock" => "Stock",
		"vertical" => "Vertical",
		"calendar" => "Calendar",
		"diagonal" => "Diagonal",
		"iron_condor" or "ironcondor" => "IronCondor",
		"iron_butterfly" or "ironbutterfly" => "IronButterfly",
		"butterfly" => "Butterfly",
		"condor" => "Condor",
		"straddle" => "Straddle",
		"strangle" => "Strangle",
		"covered_call" or "coveredcall" => "CoveredCall",
		"protective_put" or "protectiveput" => "ProtectivePut",
		"collar" => "Collar",
		_ => throw new ArgumentException($"Unknown --strategy value '{flag}'")
	};
}

// ─── `trade cancel` ───────────────────────────────────────────────────────────

internal sealed class TradeCancelSettings : TradeSubcommandSettings
{
	[CommandArgument(0, "[clientOrderId]")]
	[Description("Client order ID to cancel. Omit when using --all.")]
	public string? ClientOrderId { get; set; }

	[CommandOption("--all")]
	[Description("Cancel every open order for the account.")]
	public bool All { get; set; }
}

internal sealed class TradeCancelCommand : AsyncCommand<TradeCancelSettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, TradeCancelSettings s, CancellationToken cancellation)
	{
		var account = TradeContext.ResolveOrExit(s.Account);
		if (account == null) return 2;

		if (s.All && !string.IsNullOrEmpty(s.ClientOrderId))
		{ AnsiConsole.MarkupLine("[red]Error:[/] pass either <clientOrderId> or --all, not both."); return 2; }
		if (!s.All && string.IsNullOrEmpty(s.ClientOrderId))
		{ AnsiConsole.MarkupLine("[red]Error:[/] pass a client order ID, or --all."); return 2; }

		using var client = new WebullOpenApiClient(account);

		if (s.All)
		{
			List<WebullOpenApiClient.OpenOrder> orders;
			try { orders = await client.ListOpenOrdersAsync(cancellation); }
			catch (WebullOpenApiException ex) { AnsiConsole.MarkupLine($"[red]List failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]"); return 3; }
			catch (HttpRequestException ex) { AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}"); return 3; }

			if (orders.Count == 0) { AnsiConsole.MarkupLine("[dim]No open orders.[/]"); return 0; }

			AnsiConsole.MarkupLine($"[bold]{orders.Count} open order(s):[/]");
			foreach (var o in orders)
			{
				var inner = o.Orders?.FirstOrDefault();
				AnsiConsole.MarkupLine($"  {Markup.Escape(o.ClientOrderId ?? "?"),-22} {Markup.Escape(inner?.Symbol ?? "?"),-8} {Markup.Escape(inner?.Side ?? "?"),-5} {Markup.Escape(inner?.FilledQuantity ?? "0")}/{Markup.Escape(inner?.TotalQuantity ?? "?")} {Markup.Escape(inner?.Status ?? "?")}");
			}

			if (!TradeContext.Confirm($"Cancel all {orders.Count} open orders?")) { AnsiConsole.MarkupLine("[dim]Aborted.[/]"); return 0; }

			int succeeded = 0, failed = 0;
			foreach (var o in orders)
			{
				if (string.IsNullOrEmpty(o.ClientOrderId)) { AnsiConsole.MarkupLine("[yellow]Skipped:[/] missing client_order_id."); failed++; continue; }
				try
				{
					await client.CancelOrderAsync(o.ClientOrderId, cancellation);
					AnsiConsole.MarkupLine($"  [green]cancelled[/] {Markup.Escape(o.ClientOrderId)}");
					succeeded++;
				}
				catch (WebullOpenApiException ex)
				{
					AnsiConsole.MarkupLine($"  [red]failed[/] {Markup.Escape(o.ClientOrderId)} [[{Markup.Escape(ex.ErrorCode ?? "?")}]] {Markup.Escape(ex.Message)}");
					failed++;
				}
				catch (HttpRequestException ex)
				{
					AnsiConsole.MarkupLine($"  [red]failed[/] {Markup.Escape(o.ClientOrderId)} (network) {Markup.Escape(ex.Message)}");
					failed++;
				}
			}
			AnsiConsole.MarkupLine($"[bold]Summary:[/] cancelled {succeeded} of {orders.Count}. Failed: {failed}.");
			return failed == 0 ? 0 : 3;
		}

		// Single cancel.
		if (!TradeContext.Confirm($"Cancel order {s.ClientOrderId}?")) { AnsiConsole.MarkupLine("[dim]Aborted.[/]"); return 0; }
		try
		{
			var result = await client.CancelOrderAsync(s.ClientOrderId!, cancellation);
			AnsiConsole.MarkupLine($"[green]Cancelled.[/] order_id={Markup.Escape(result.OrderId ?? "-")}  client_order_id={Markup.Escape(result.ClientOrderId ?? s.ClientOrderId!)}");
			return 0;
		}
		catch (WebullOpenApiException ex)
		{
			AnsiConsole.MarkupLine($"[red]Cancel failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]");
			return 3;
		}
		catch (HttpRequestException ex)
		{
			AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}");
			return 3;
		}
	}
}

// ─── `trade replace` ──────────────────────────────────────────────────────────

internal sealed class TradeReplaceSettings : TradeSubcommandSettings
{
	[CommandArgument(0, "<clientOrderId>")]
	[Description("Client order ID of the working order to change.")]
	public string ClientOrderId { get; set; } = "";

	[CommandOption("--limit <PRICE>")]
	[Description("New absolute limit price (per share; combo net).")]
	public decimal? Limit { get; set; }

	[CommandOption("--stop <PRICE>")]
	[Description("New stop trigger price (per share) of a stop_loss / stop_loss_limit order.")]
	public decimal? Stop { get; set; }

	[CommandOption("--qty <N>")]
	[Description("New quantity. Defaults to the order's current quantity.")]
	public int? Qty { get; set; }
}

/// <summary>Changes a working order's limit (and optionally quantity) in place. Reads the order's legs from the broker,
/// since an option replace must list every leg by id.</summary>
internal sealed class TradeReplaceCommand : AsyncCommand<TradeReplaceSettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, TradeReplaceSettings s, CancellationToken cancellation)
	{
		var account = TradeContext.ResolveOrExit(s.Account);
		if (account == null) return 2;
		if (s.Limit == null && s.Stop == null) { AnsiConsole.MarkupLine("[red]Error:[/] pass --limit and/or --stop."); return 2; }
		if (s.Limit <= 0m || s.Stop <= 0m) { AnsiConsole.MarkupLine("[red]Error:[/] --limit and --stop must be positive."); return 2; }

		using var client = new WebullOpenApiClient(account);
		try
		{
			var order = (await client.GetOrderAsync(s.ClientOrderId, cancellation)).Orders?.FirstOrDefault();
			if (order == null || !int.TryParse(order.TotalQuantity?.Split('.')[0], out var currentQty) || currentQty <= 0)
			{ AnsiConsole.MarkupLine("[red]Error:[/] could not read the order from the broker."); return 3; }
			var qty = s.Qty ?? currentQty;
			var legs = order.Legs?.Where(l => !string.IsNullOrEmpty(l.Id))
				.Select(l => (l.Id!, (int.TryParse(l.Quantity?.Split('.')[0], out var lq) ? lq : currentQty) * qty / currentQty))
				.ToList();
			if (!TradeContext.Confirm($"Replace order {s.ClientOrderId} → qty {qty}{(s.Limit != null ? $" limit {s.Limit}" : "")}{(s.Stop != null ? $" stop {s.Stop}" : "")}?")) { AnsiConsole.MarkupLine("[dim]Aborted.[/]"); return 0; }
			var result = await client.ReplaceOrderAsync(s.ClientOrderId, qty, s.Limit, legs is { Count: > 0 } ? legs : null, s.Stop, cancellation);
			AnsiConsole.MarkupLine($"[green]Replaced.[/] order_id={Markup.Escape(result.OrderId ?? "-")}  client_order_id={Markup.Escape(result.ClientOrderId ?? s.ClientOrderId)}");
			return 0;
		}
		catch (WebullOpenApiException ex)
		{
			AnsiConsole.MarkupLine($"[red]Replace failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]");
			if (!string.IsNullOrWhiteSpace(ex.RawBody)) AnsiConsole.MarkupLine($"  [grey50]{Markup.Escape(ex.RawBody)}[/]");
			return 3;
		}
		catch (HttpRequestException ex)
		{
			AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}");
			return 3;
		}
	}
}

// ─── `trade status` ───────────────────────────────────────────────────────────

internal sealed class TradeStatusSettings : TradeSubcommandSettings
{
	[CommandArgument(0, "<clientOrderId>")]
	[Description("Client order ID to look up.")]
	public string ClientOrderId { get; set; } = "";
}

internal sealed class TradeStatusCommand : AsyncCommand<TradeStatusSettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, TradeStatusSettings s, CancellationToken cancellation)
	{
		var account = TradeContext.ResolveOrExit(s.Account, quietBanner: false);
		if (account == null) return 2;

		using var client = new WebullOpenApiClient(account);
		WebullOpenApiClient.OrderDetail detail;
		try { detail = await client.GetOrderAsync(s.ClientOrderId, cancellation); }
		catch (WebullOpenApiException ex) { AnsiConsole.MarkupLine($"[red]Lookup failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]"); return 3; }
		catch (HttpRequestException ex) { AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}"); return 3; }

		AnsiConsole.MarkupLine($"[bold]Combo type:[/] {Markup.Escape(detail.ComboType ?? "-")}  [bold]Combo order ID:[/] {Markup.Escape(detail.ComboOrderId ?? "-")}");
		if (detail.Orders == null || detail.Orders.Count == 0)
		{ AnsiConsole.MarkupLine("[dim]No orders returned.[/]"); return 0; }

		foreach (var o in detail.Orders)
		{
			AnsiConsole.MarkupLine($"[bold]Order[/] {Markup.Escape(o.ClientOrderId ?? "-")}  [dim]id[/]={Markup.Escape(o.OrderId ?? "-")}  [dim]status[/]={Markup.Escape(o.Status ?? "-")}");
			var occ = o.Legs != null && o.Legs.Count == 1 ? TradeContext.BuildOccSymbol(o.Legs[0]) : null;
			var occSuffix = occ != null ? $" {Markup.Escape(occ)}" : "";
			AnsiConsole.MarkupLine($"  {Markup.Escape(o.Symbol ?? "-")} {Markup.Escape(o.Side ?? "-")} {Markup.Escape(TradeContext.FormatQty(o.TotalQuantity))}{occSuffix} @ {Markup.Escape(TradeContext.FormatCurrency(o.LimitPrice))}");
			var hasFill = decimal.TryParse(o.FilledQuantity, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var fq) && fq > 0m;
			var fillPriceSuffix = hasFill && !string.IsNullOrEmpty(o.FilledPrice) ? $" @ {TradeContext.FormatCurrency(o.FilledPrice)}" : "";
			AnsiConsole.MarkupLine($"  [dim]placed:[/] {Markup.Escape(o.PlaceTimeAt ?? o.PlaceTime ?? "-")}  [dim]filled:[/] {Markup.Escape(TradeContext.FormatQty(o.FilledQuantity))}/{Markup.Escape(TradeContext.FormatQty(o.TotalQuantity))}{Markup.Escape(fillPriceSuffix)}  [dim]intent:[/] {Markup.Escape(o.PositionIntent ?? "-")}");
			if (o.Legs != null)
				foreach (var leg in o.Legs)
					AnsiConsole.MarkupLine($"  └─ {Markup.Escape(leg.Symbol ?? "-")} {Markup.Escape(leg.Side ?? "-")} {Markup.Escape(TradeContext.FormatQty(leg.Quantity))} {Markup.Escape(leg.OptionType ?? "")} strike={Markup.Escape(leg.StrikePrice ?? "-")} exp={Markup.Escape(leg.OptionExpireDate ?? "-")}");
		}
		return 0;
	}
}

// ─── `trade list` ─────────────────────────────────────────────────────────────

internal sealed class TradeListSettings : TradeSubcommandSettings
{
	[CommandOption("--debug")]
	[Description("Print the raw JSON response from /openapi/trade/order/open instead of the formatted table.")]
	public bool Debug { get; set; }
}

/// <summary>Lists currently-open (working) orders. Used both interactively and as the data source
/// shape behind the dedup logic in `wa ai watch/scan --submit` (which calls the same underlying
/// <see cref="WebullOpenApiClient.ListOpenOrdersAsync"/> via <see cref="AI.BrokerStateService"/>).
/// For FILLED order history, see `wa trade history`.</summary>
internal sealed class TradeListCommand : AsyncCommand<TradeListSettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, TradeListSettings s, CancellationToken cancellation)
	{
		var account = TradeContext.ResolveOrExit(s.Account);
		if (account == null) return 2;

		using var client = new WebullOpenApiClient(account);

		if (s.Debug)
		{
			try
			{
				var raw = await client.ListOpenOrdersRawAsync(cancellation);
				try { using var doc = System.Text.Json.JsonDocument.Parse(raw); AnsiConsole.WriteLine(System.Text.Json.JsonSerializer.Serialize(doc.RootElement, JsonDefaults.Indented)); }
				catch { AnsiConsole.WriteLine(raw); }
				return 0;
			}
			catch (WebullOpenApiException ex) { AnsiConsole.MarkupLine($"[red]List failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]"); return 3; }
			catch (System.Net.Http.HttpRequestException ex) { AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}"); return 3; }
		}

		List<WebullOpenApiClient.OpenOrder> orders;
		try { orders = await client.ListOpenOrdersAsync(cancellation); }
		catch (WebullOpenApiException ex) { AnsiConsole.MarkupLine($"[red]List failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]"); return 3; }
		catch (System.Net.Http.HttpRequestException ex) { AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}"); return 3; }

		if (orders.Count == 0) { AnsiConsole.MarkupLine("[dim]No open order(s).[/]"); return 0; }

		orders = orders.OrderBy(TradeContext.GetPlaceEpochMs).ToList();

		AnsiConsole.MarkupLine($"[bold]{orders.Count} open order(s):[/]");
		foreach (var o in orders)
		{
			var inner = o.Orders?.FirstOrDefault();
			AnsiConsole.MarkupLine($"  {Markup.Escape(o.ClientOrderId ?? "?"),-22} {Markup.Escape(inner?.Symbol ?? "?"),-8} {Markup.Escape(inner?.Side ?? "?"),-5} {Markup.Escape(inner?.FilledQuantity ?? "0")}/{Markup.Escape(inner?.TotalQuantity ?? "?")} {Markup.Escape(inner?.Status ?? "?")}");
		}
		return 0;
	}
}

// ─── `trade history` ──────────────────────────────────────────────────────────

internal sealed class TradeHistorySettings : TradeSubcommandSettings
{
	[CommandOption("--debug")]
	[Description("Print the raw JSON response from /openapi/trade/order/history instead of the formatted table. Bypasses the FILLED filter.")]
	public bool Debug { get; set; }

	[CommandOption("--start-date <YYYY-MM-DD>")]
	[Description("Start date (yyyy-MM-dd). Defaults to today (ET). Max 2-year look-back.")]
	public string? StartDate { get; set; }

	[CommandOption("--end-date <YYYY-MM-DD>")]
	[Description("End date (yyyy-MM-dd). Defaults to start-date + 1 (the API requires end > start, so 'today' means [[today, tomorrow)).")]
	public string? EndDate { get; set; }

	[CommandOption("--all")]
	[Description("Include CANCELLED/REJECTED/WORKING orders. Default is FILLED-only.")]
	public bool All { get; set; }
}

/// <summary>Lists historical FILLED orders for a given period via /openapi/trade/order/history.
/// Defaults to today (ET) when no dates are provided. Use --all-statuses to see cancellations etc.
/// This is a read-only diagnostic; it does NOT feed the daily-cap or dedup logic in `wa ai watch/scan`
/// (those use <see cref="WebullOpenApiClient.ListTodayOrdersAsync"/> directly).</summary>
internal sealed class TradeHistoryCommand : AsyncCommand<TradeHistorySettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, TradeHistorySettings s, CancellationToken cancellation)
	{
		var account = TradeContext.ResolveOrExit(s.Account);
		if (account == null) return 2;

		using var client = new WebullOpenApiClient(account);

		// The endpoint requires end_date > start_date (rejects same-day). Defaults:
		//   neither flag → [today, today+1)
		//   only --start-date X → [X, X+1)? no — extend through today+1 so "from X to now" works
		//   only --end-date Y → [Y-1, Y) — single-day window ending at Y
		var todayEt = MarketTime.TodayEt();
		var dateFmt = "yyyy-MM-dd";
		var ci = System.Globalization.CultureInfo.InvariantCulture;
		string startDate, endDate;
		if (!string.IsNullOrEmpty(s.StartDate) && !string.IsNullOrEmpty(s.EndDate))
		{
			startDate = s.StartDate;
			endDate = s.EndDate;
		}
		else if (!string.IsNullOrEmpty(s.StartDate))
		{
			startDate = s.StartDate;
			var parsed = DateTime.ParseExact(s.StartDate, dateFmt, ci);
			endDate = (todayEt > parsed ? todayEt : parsed).AddDays(1).ToString(dateFmt, ci);
		}
		else if (!string.IsNullOrEmpty(s.EndDate))
		{
			endDate = s.EndDate;
			startDate = DateTime.ParseExact(s.EndDate, dateFmt, ci).AddDays(-1).ToString(dateFmt, ci);
		}
		else
		{
			startDate = todayEt.ToString(dateFmt, ci);
			endDate = todayEt.AddDays(1).ToString(dateFmt, ci);
		}

		if (s.Debug)
		{
			try
			{
				var raw = await client.ListOrderHistoryRawAsync(startDate, endDate, cancellation);
				try { using var doc = System.Text.Json.JsonDocument.Parse(raw); AnsiConsole.WriteLine(System.Text.Json.JsonSerializer.Serialize(doc.RootElement, JsonDefaults.Indented)); }
				catch { AnsiConsole.WriteLine(raw); }
				return 0;
			}
			catch (WebullOpenApiException ex) { AnsiConsole.MarkupLine($"[red]History failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]"); return 3; }
			catch (System.Net.Http.HttpRequestException ex) { AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}"); return 3; }
		}

		List<WebullOpenApiClient.OpenOrder> orders;
		try { orders = await client.ListOrderHistoryAsync(startDate, endDate, cancellation); }
		catch (WebullOpenApiException ex) { AnsiConsole.MarkupLine($"[red]History failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]"); return 3; }
		catch (System.Net.Http.HttpRequestException ex) { AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}"); return 3; }

		if (!s.All)
			orders = orders.Where(co => co.Orders != null && co.Orders.Any(o => string.Equals(o.Status, "FILLED", StringComparison.OrdinalIgnoreCase))).ToList();

		var label = $"{(s.All ? "" : "filled ")}order(s) {startDate}…{endDate}";
		if (orders.Count == 0) { AnsiConsole.MarkupLine($"[dim]No {label}.[/]"); return 0; }

		orders = orders.OrderBy(TradeContext.GetPlaceEpochMs).ToList();

		AnsiConsole.MarkupLine($"[bold]{orders.Count} {label}:[/]");
		foreach (var combo in orders)
		{
			var o = combo.Orders?.FirstOrDefault();
			if (o == null) continue;
			RenderHistoryOrder(combo, o);
		}
		return 0;
	}

	private static void RenderHistoryOrder(WebullOpenApiClient.OpenOrder combo, WebullOpenApiClient.OrderDetailOrder o)
	{
		var when = FormatEtTimestamp(o.FilledTimeAt ?? o.PlaceTimeAt);
		var intent = AbbrevPositionIntent(o.PositionIntent) ?? (o.Side ?? "?");
		var priceSuffix = !string.IsNullOrEmpty(o.FilledPrice) ? $" @ {Markup.Escape(o.FilledPrice!)}" : "";
		var qty = $"{Markup.Escape(o.FilledQuantity ?? "0")}/{Markup.Escape(o.TotalQuantity ?? "?")}";
		var shortId = ShortenOrderId(combo.ClientOrderId);
		var legCount = o.Legs?.Count ?? 0;

		string contract;
		if (legCount == 1)
		{
			contract = FormatLegInline(o.Legs![0]) ?? Markup.Escape(o.Symbol ?? "?");
		}
		else if (legCount > 1)
		{
			contract = $"{Markup.Escape(o.Symbol ?? "?")} [dim]({legCount}-leg {Markup.Escape(o.OptionStrategy ?? "?")})[/]";
		}
		else
		{
			contract = Markup.Escape(o.Symbol ?? "?");
		}

		AnsiConsole.MarkupLine($"  [dim]{Markup.Escape(when)}[/]  {contract}  [bold]{Markup.Escape(intent)}[/] {qty}{priceSuffix}  [dim]{Markup.Escape(o.Status ?? "?")}[/]  [dim]{Markup.Escape(shortId)}[/]");

		if (legCount > 1 && o.Legs != null)
			foreach (var leg in o.Legs)
				AnsiConsole.MarkupLine($"    [dim]└─[/] {Markup.Escape(leg.Side ?? "?"),-4} {Markup.Escape(TradeContext.FormatQty(leg.Quantity))}× {FormatLegInline(leg) ?? Markup.Escape(leg.Symbol ?? "?")}");
	}

	private static string? FormatLegInline(WebullOpenApiClient.OrderDetailLeg leg)
	{
		if (string.IsNullOrEmpty(leg.Symbol) || string.IsNullOrEmpty(leg.OptionType) || string.IsNullOrEmpty(leg.StrikePrice) || string.IsNullOrEmpty(leg.OptionExpireDate)) return null;
		var cp = leg.OptionType.Equals("CALL", StringComparison.OrdinalIgnoreCase) ? "C" : leg.OptionType.Equals("PUT", StringComparison.OrdinalIgnoreCase) ? "P" : "?";
		var strike = decimal.TryParse(leg.StrikePrice, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var sd) ? sd.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : leg.StrikePrice;
		return $"{Markup.Escape(leg.Symbol)} {Markup.Escape(strike)}{cp} [dim]{Markup.Escape(leg.OptionExpireDate)}[/]";
	}

	private static string? AbbrevPositionIntent(string? intent) => intent switch
	{
		"BUY_TO_OPEN" => "BTO",
		"SELL_TO_OPEN" => "STO",
		"BUY_TO_CLOSE" => "BTC",
		"SELL_TO_CLOSE" => "STC",
		_ => null
	};

	private static string FormatEtTimestamp(string? iso)
	{
		if (string.IsNullOrEmpty(iso)) return "-";
		if (!DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var utc)) return iso;
		return MarketTime.UtcToEt(utc).ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " ET";
	}

	private static string ShortenOrderId(string? id) => string.IsNullOrEmpty(id) ? "?" : id.Length <= 10 ? id : id[..8];
}

// ─── `trade positions` (diagnostic) ───────────────────────────────────────────

internal sealed class TradePositionsSettings : TradeSubcommandSettings
{
	[CommandOption("--debug")]
	[Description("Print the raw JSON response from Webull instead of formatted position text.")]
	public bool Debug { get; set; }
}

internal sealed class TradePositionsCommand : AsyncCommand<TradePositionsSettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, TradePositionsSettings s, CancellationToken cancellation)
	{
		var account = TradeContext.ResolveOrExit(s.Account);
		if (account == null) return 2;

		using var client = new WebullOpenApiClient(account);
		try
		{
			if (s.Debug)
			{
				var raw = await client.FetchAccountPositionsRawAsync(cancellation);
				AnsiConsole.WriteLine(raw);
				return 0;
			}

			var holdings = await client.FetchAccountPositionsAsync(cancellation);
			if (holdings.Count == 0)
			{
				AnsiConsole.MarkupLine("[dim]No positions.[/]");
				return 0;
			}

			AnsiConsole.MarkupLine($"[bold]{holdings.Count} position(s):[/]");
			var panels = TradeContext.BuildPositionPanels(holdings);
			for (var i = 0; i < panels.Count; i++)
			{
				AnsiConsole.Write(panels[i]);
				if (i < panels.Count - 1)
					AnsiConsole.WriteLine();
			}
			return 0;
		}
		catch (WebullOpenApiException ex) { AnsiConsole.MarkupLine($"[red]Positions lookup failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]"); return 3; }
		catch (System.Net.Http.HttpRequestException ex) { AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}"); return 3; }
	}
}

// ─── `trade token create` / `trade token check` ──────────────────────────────

internal sealed class TradeTokenCreateSettings : TradeSubcommandSettings { }

internal sealed class TradeTokenCreateCommand : AsyncCommand<TradeTokenCreateSettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, TradeTokenCreateSettings s, CancellationToken cancellation)
	{
		var account = TradeContext.ResolveOrExit(s.Account);
		if (account == null) return 2;

		using var client = new WebullOpenApiClient(account);
		WebullOpenApiClient.TokenCreateResult result;
		try { result = await client.CreateTokenAsync(cancellation); }
		catch (WebullOpenApiException ex) { AnsiConsole.MarkupLine($"[red]Create failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]"); return 3; }
		catch (System.Net.Http.HttpRequestException ex) { AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}"); return 3; }

		if (string.IsNullOrEmpty(result.Token)) { AnsiConsole.MarkupLine("[red]No token in response.[/]"); return 3; }

		TokenStore.Save(account.Alias, result.Token, result.Expires ?? 0, result.Status ?? "");
		AnsiConsole.MarkupLine($"[bold]Token created:[/] status=[yellow]{Markup.Escape(result.Status ?? "?")}[/]");
		AnsiConsole.MarkupLine($"  [dim]token:[/]   {Markup.Escape(result.Token)}");
		AnsiConsole.MarkupLine($"  [dim]expires:[/] {result.Expires}");
		AnsiConsole.MarkupLine($"  [dim]saved to:[/] {TokenStore.StorePath}");
		if (result.Status == "PENDING")
		{
			AnsiConsole.WriteLine();
			AnsiConsole.MarkupLine("[bold yellow]Approve within 5 minutes:[/]");
			AnsiConsole.MarkupLine("  1. Open the Webull mobile app");
			AnsiConsole.MarkupLine("  2. Menu → Messages → OpenAPI Notifications");
			AnsiConsole.MarkupLine("  3. Tap the latest verification message → Check Now");
			AnsiConsole.MarkupLine("  4. Enter the SMS code → Confirm");
			AnsiConsole.MarkupLine($"  5. Run: [bold]WebullAnalytics trade token check --account {Markup.Escape(account.Alias)}[/]");
		}
		return 0;
	}
}

internal sealed class TradeTokenCheckSettings : TradeSubcommandSettings { }

internal sealed class TradeTokenCheckCommand : AsyncCommand<TradeTokenCheckSettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, TradeTokenCheckSettings s, CancellationToken cancellation)
	{
		var account = TradeContext.ResolveOrExit(s.Account);
		if (account == null) return 2;

		var cached = TokenStore.Load(account.Alias);
		if (cached == null)
		{
			AnsiConsole.MarkupLine($"[yellow]No cached token for '{Markup.Escape(account.Alias)}'.[/]");
			AnsiConsole.MarkupLine($"  [dim]Tokens are only required for API keys created with 2FA enabled. If your key was created without 2FA,[/]");
			AnsiConsole.MarkupLine($"  [dim]request signing alone authenticates every call and you can ignore this. To create a token anyway:[/]");
			AnsiConsole.MarkupLine($"  [dim]  wa trade token create --account {Markup.Escape(account.Alias)}[/]");
			return 0;
		}

		using var client = new WebullOpenApiClient(account);
		WebullOpenApiClient.TokenCheckResult result;
		try { result = await client.CheckTokenAsync(cached.Token, cancellation); }
		catch (WebullOpenApiException ex) { AnsiConsole.MarkupLine($"[red]Check failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]"); return 3; }
		catch (System.Net.Http.HttpRequestException ex) { AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}"); return 3; }

		TokenStore.Save(account.Alias, cached.Token, result.Expires ?? cached.Expires, result.Status ?? "");
		var color = result.Status switch { "NORMAL" => "green", "PENDING" => "yellow", _ => "red" };
		AnsiConsole.MarkupLine($"[bold]Token status:[/] [{color}]{Markup.Escape(result.Status ?? "?")}[/]");
		AnsiConsole.MarkupLine($"  [dim]expires:[/] {result.Expires}");
		if (result.Status == "NORMAL")
			AnsiConsole.MarkupLine("[green]Ready — other trade/ai commands will authenticate with this token.[/]");
		return 0;
	}
}

// ─── `trade accounts` ─────────────────────────────────────────────────────────

internal sealed class TradeAccountsSettings : TradeSubcommandSettings { }

internal sealed class TradeAccountsCommand : AsyncCommand<TradeAccountsSettings>
{
	protected override async Task<int> ExecuteAsync(CommandContext context, TradeAccountsSettings s, CancellationToken cancellation)
	{
		var account = TradeContext.ResolveOrExit(s.Account);
		if (account == null) return 2;

		using var client = new WebullOpenApiClient(account);
		List<WebullOpenApiClient.AppSubscription> subs;
		try { subs = await client.ListAppSubscriptionsAsync(cancellation); }
		catch (WebullOpenApiException ex) { AnsiConsole.MarkupLine($"[red]List failed [[{Markup.Escape(ex.ErrorCode ?? "?")}]]: {Markup.Escape(ex.Message)}[/]"); return 3; }
		catch (System.Net.Http.HttpRequestException ex) { AnsiConsole.MarkupLine($"[red]Network error:[/] {Markup.Escape(ex.Message)}"); return 3; }

		if (subs.Count == 0) { AnsiConsole.MarkupLine("[dim]No account subscriptions.[/]"); return 0; }

		AnsiConsole.MarkupLine($"[bold]{subs.Count} account subscription(s):[/]");
		AnsiConsole.MarkupLine("  [dim]Copy [bold]account_id[/] (not account_number) into your api-config.json as 'accountId'.[/]");
		AnsiConsole.WriteLine();
		foreach (var sub in subs)
		{
			AnsiConsole.MarkupLine($"  [bold]account_id:[/]       {Markup.Escape(sub.AccountId ?? "?")}");
			AnsiConsole.MarkupLine($"  [dim]account_number:[/]   {Markup.Escape(sub.AccountNumber ?? "?")}");
			AnsiConsole.MarkupLine($"  [dim]subscription_id:[/]  {Markup.Escape(sub.SubscriptionId ?? "?")}");
			AnsiConsole.MarkupLine($"  [dim]user_id:[/]          {Markup.Escape(sub.UserId ?? "?")}");
			AnsiConsole.WriteLine();
		}
		return 0;
	}
}
