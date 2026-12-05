using Spectre.Console;
using Spectre.Console.Cli;
using WebullAnalytics.Api;

namespace WebullAnalytics.AI;

internal sealed class AIConfigCheckSettings : CommandSettings
{
}

/// <summary>`wa ai config check` — audits every config file in the data folder. Each <c>ai-config*.json</c> and
/// <c>api-config.json</c> is checked on its own for keys its type does not read (<see cref="ConfigSchema"/>); then
/// every strategy layer <c>ai-config.&lt;TICKER&gt;.&lt;STRATEGY&gt;.json</c> is merged with its base and ticker layers
/// and validated exactly as a run loads it (<see cref="AIConfigLoader.Prepare"/>). Exit code 1 when anything fails.</summary>
internal sealed class AIConfigCheckCommand : AsyncCommand<AIConfigCheckSettings>
{
	protected override Task<int> ExecuteAsync(CommandContext context, AIConfigCheckSettings settings, CancellationToken cancellationToken)
	{
		var basePath = Program.ResolvePath(AIConfigLoader.ConfigPath);
		var dir = Path.GetDirectoryName(basePath)!;
		var stem = Path.GetFileNameWithoutExtension(basePath);
		var aiFiles = Directory.GetFiles(dir, $"{stem}*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
		var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		AnsiConsole.MarkupLine($"[bold]Options[/] ({Markup.Escape(dir)})");
		foreach (var file in aiFiles) Report(Path.GetFileName(file), ConfigSchema.CheckFile(file, typeof(AIConfig)), file, failed);
		var apiPath = Program.ResolvePath(Program.ApiConfigPath);
		if (File.Exists(apiPath)) Report(Path.GetFileName(apiPath), ConfigSchema.CheckFile(apiPath, typeof(ApiConfig)), apiPath, failed);

		AnsiConsole.WriteLine();
		AnsiConsole.MarkupLine("[bold]Strategies[/] (base + ticker + strategy, as a run loads them)");
		foreach (var stratPath in aiFiles.Where(f => LayerParts(f, stem).Length == 2))
		{
			var parts = LayerParts(stratPath, stem);
			var tickerPath = Path.Combine(dir, $"{stem}.{parts[0]}.json");
			var layers = new[] { basePath, tickerPath, stratPath }.Where(File.Exists).ToList();
			var label = $"{parts[0]}.{parts[1]}";
			if (layers.FirstOrDefault(failed.Contains) is { } bad) { Report(label, $"not checked: {Path.GetFileName(bad)} has unknown options", stratPath, failed); continue; }
			var config = AIConfigMerge.LoadMerged(layers.ToArray());
			if (config == null) { Report(label, "failed to load", stratPath, failed); continue; }
			config.Ticker = parts[0];
			config.Strategy = parts[1];
			Report(label, AIConfigLoader.Prepare(config), stratPath, failed);
		}

		AnsiConsole.WriteLine();
		AnsiConsole.MarkupLine(failed.Count == 0 ? "[green]All configs valid.[/]" : $"[red]{failed.Count} file(s) invalid.[/]");
		return Task.FromResult(failed.Count == 0 ? 0 : 1);
	}

	/// <summary>The dot-separated parts between the stem and <c>.json</c>: none for the base, [TICKER], or [TICKER, STRATEGY].</summary>
	private static string[] LayerParts(string path, string stem) =>
		Path.GetFileNameWithoutExtension(path)[stem.Length..].Split('.', StringSplitOptions.RemoveEmptyEntries);

	private static void Report(string label, string? error, string path, HashSet<string> failed)
	{
		if (error == null) { AnsiConsole.MarkupLine($"  [green]OK[/]   {Markup.Escape(label)}"); return; }
		failed.Add(path);
		AnsiConsole.MarkupLine($"  [red]FAIL[/] {Markup.Escape(label)}: {Markup.Escape(error)}");
	}
}
