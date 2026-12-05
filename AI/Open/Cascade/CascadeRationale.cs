using System.Globalization;
using System.Text.RegularExpressions;
using WebullAnalytics.Analyze;

namespace WebullAnalytics.AI.Open.Cascade;

/// <summary>The header a cascade proposal's rationale starts with, naming the setup that opened it: <c>cascade BEAR TRAP 70/100</c>, a neutral
/// side <c>cascade NEUTRAL put 55/100</c>, a lean <c>cascade BEAR TRAP (lean 58) 58/100</c>. The proposal log has no other field saying which setup
/// a record belongs to, so the readers of the log (<c>wa ai verify</c>, <c>wa ai backtest --replay</c>) parse it back from here.</summary>
internal static class CascadeRationale
{
	private static readonly Regex HeaderRegex = new(@"^cascade (BULL TRAP|BEAR TRAP|BULL CASCADE|BEAR CASCADE|NEUTRAL)(?: (put|call))?(?: \(lean \d+\))? (\d+)/100", RegexOptions.Compiled);

	/// <summary>The header for the trade a setup opens: <paramref name="label"/> is the setup's label, with the neutral side or the lean.</summary>
	internal static string Header(string label, int score) => $"cascade {label} {score}/100";

	/// <summary>The setup, neutral side (null for the other setups) and score a cascade proposal's rationale names; null for any other proposal.</summary>
	internal static (CascadeRegime Setup, string? Side, int Score)? Parse(string? rationale)
	{
		if (rationale == null || HeaderRegex.Match(rationale) is not { Success: true } m) return null;
		var setup = m.Groups[1].Value switch
		{
			"BULL TRAP" => CascadeRegime.BullTrap,
			"BEAR TRAP" => CascadeRegime.BearTrap,
			"BULL CASCADE" => CascadeRegime.BullCascade,
			"BEAR CASCADE" => CascadeRegime.BearCascade,
			_ => CascadeRegime.Neutral,
		};
		return (setup, m.Groups[2].Success ? m.Groups[2].Value : null, int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
	}
}
