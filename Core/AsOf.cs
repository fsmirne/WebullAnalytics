using System.Globalization;
using WebullAnalytics.Pricing;

namespace WebullAnalytics;

internal enum AsOfKind { Now, Fill, Proposal, Instant }

/// <summary>
/// The value of --date: the instant (ET) a command evaluates at. <c>now</c> is the live market; <c>fill</c> / <c>proposal</c> is the instant
/// of the --fill / --proposal being analyzed; <c>YYYY-MM-DD</c> is that session at <see cref="DefaultTime"/>; <c>YYYY-MM-DDTHH:MM</c> (or a quoted
/// <c>"YYYY-MM-DD HH:MM"</c>) is that exact minute. A date alone always means 10:00 ET — a fixed, deterministic minute past the opening
/// auction's noise, inside every session including half-days. The time of an instant must fall inside that day's regular session.
/// </summary>
internal readonly record struct AsOf(AsOfKind Kind, DateTime Et)
{
	internal static readonly TimeSpan DefaultTime = new(10, 0, 0);

	internal const string Help = "Evaluation instant (ET): 'now' (default), 'fill' / 'proposal' (the --fill's / --proposal's own instant), YYYY-MM-DD (that session at 10:00 ET), or YYYY-MM-DDTHH:MM (that minute, inside the regular session). A past instant reads the market from the quote store / ThetaData at exactly that minute; a future one projects the live market forward to it.";

	internal static readonly AsOf Now = new(AsOfKind.Now, default);

	private static readonly string[] InstantFormats = ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd HH:mm"];

	/// <summary>The pinned instant, or null for <c>now</c>, <c>fill</c> and <c>proposal</c> (their instant is known only once the fill or proposal is loaded).</summary>
	internal DateTime? Instant => Kind == AsOfKind.Instant ? Et : null;

	internal bool IsPast => Kind is AsOfKind.Fill or AsOfKind.Proposal || (Kind == AsOfKind.Instant && Et < MarketTime.NowEt());

	internal static bool TryParse(string? text, out AsOf value, out string? error)
	{
		value = Now;
		error = null;
		var s = text?.Trim() ?? "";
		if (s.Length == 0 || s.Equals("now", StringComparison.OrdinalIgnoreCase)) return true;
		if (s.Equals("fill", StringComparison.OrdinalIgnoreCase)) { value = new(AsOfKind.Fill, default); return true; }
		if (s.Equals("proposal", StringComparison.OrdinalIgnoreCase)) { value = new(AsOfKind.Proposal, default); return true; }

		DateTime et;
		if (DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) et = date + DefaultTime;
		else if (!DateTime.TryParseExact(s, InstantFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out et))
		{
			error = $"--date: expected now, fill, proposal, YYYY-MM-DD or YYYY-MM-DDTHH:MM, got '{text}'";
			return false;
		}
		var close = MarketCalendar.CloseTimeEt(et.Date);
		if (et.TimeOfDay < OptionMath.MarketOpen || et.TimeOfDay > close)
		{
			error = $"--date: {et:HH:mm} is outside the {et:yyyy-MM-dd} regular session (09:30–{close:hh\\:mm} ET)";
			return false;
		}
		value = new(AsOfKind.Instant, et);
		return true;
	}

	/// <summary>Validates a --date value for a command: <c>fill</c> / <c>proposal</c> only where that is the <paramref name="source"/> being
	/// analyzed, and no --spot/--extended/--overnight at a past instant (its spot is the stored market's). Null when valid.</summary>
	internal static string? Validate(string? text, AsOfKind? source, string? spot, SpotSession session = SpotSession.Regular)
	{
		if (!TryParse(text, out var value, out var error)) return error;
		if (value.Kind is AsOfKind.Fill or AsOfKind.Proposal && value.Kind != source) return $"--date {value} needs --{value}";
		if (value.IsPast && !string.IsNullOrEmpty(spot)) return "--spot doesn't apply at a past --date: the spot is the stored market's at that instant";
		if (value.IsPast && session.Flag() is { } flag) return $"{flag} doesn't apply at a past --date: the spot is the stored market's at that instant";
		return null;
	}

	/// <summary>The kind of source a command analyzes, whose own instant --date fill / proposal names: --fill, else --proposal, else none.</summary>
	internal static AsOfKind? SourceOf(bool fill, bool proposal) => fill ? AsOfKind.Fill : proposal ? AsOfKind.Proposal : null;

	/// <summary>Parses a value that already passed <see cref="Validate"/>.</summary>
	internal static AsOf Parse(string? text) => TryParse(text, out var value, out var error) ? value : throw new FormatException(error);

	public override string ToString() => Kind switch { AsOfKind.Now => "now", AsOfKind.Fill => "fill", AsOfKind.Proposal => "proposal", _ => Et.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " ET" };
}
