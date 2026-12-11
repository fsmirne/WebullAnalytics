using System.Globalization;
using System.Text.Json;

namespace WebullAnalytics.AI;

/// <summary>The decision instant of a live JSONL record (open, tick, management): the minute boundary it was decided at, which is the instant
/// the backtest decides the same pick at. Records carry it as <c>asOf</c>; <c>ts</c> is only when the line was written.</summary>
internal static class LiveRecordClock
{
	/// <summary>First session of live builds that decide on minute boundaries from closed bars: from then a record written in minute M was
	/// decided at M. Earlier builds decided partway through minute M on the forming bar; the nearest decision instant is M+1.</summary>
	private static readonly DateTime BoundaryDecisionCutover = new(2026, 12, 7);

	/// <summary>A decision instant as a record's <c>asOf</c>: ISO 8601 in ET with its offset. A local or UTC <paramref name="asOf"/> (live's clock)
	/// is converted; an unspecified one is already ET (the backtest's clock).</summary>
	internal static string Format(DateTime asOf) =>
		MarketTime.ToEt(asOf.Kind == DateTimeKind.Unspecified ? MarketTime.EtToInstant(asOf) : new DateTimeOffset(asOf)).ToString("o", CultureInfo.InvariantCulture);

	/// <summary>The record's decision instant (ET): its <c>asOf</c>, or for a record written before records carried one, the instant inferred
	/// from its write time <paramref name="tsEt"/> (<see cref="LegacyDecisionInstant"/>).</summary>
	internal static DateTime DecisionInstant(JsonElement record, DateTime tsEt) =>
		record.TryGetProperty("asOf", out var v) && v.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(v.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var asOf)
			? MarketTime.ToEt(asOf).DateTime
			: LegacyDecisionInstant(tsEt);

	/// <summary>TEMPORARY: the decision instant of a record without <c>asOf</c>, inferred from the build that wrote it. Delete once no
	/// record without <c>asOf</c> is still compared or replayed.</summary>
	internal static DateTime LegacyDecisionInstant(DateTime tsEt)
	{
		var minute = WatchClock.MinuteOf(tsEt);
		return tsEt.Date >= BoundaryDecisionCutover ? minute : minute.AddMinutes(1);
	}
}
