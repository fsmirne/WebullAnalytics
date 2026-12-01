namespace WebullAnalytics.AI.Events;

/// <summary>Hard-veto rules for scheduled catalysts. Pure functions over (skeleton, asOf, events,
/// config). The opener (OpenCandidateEvaluator) calls <see cref="ShouldVeto"/> before scoring; a true return
/// drops the candidate, except under `wa ai scan --all`, which scores it anyway and shows it display-only with
/// the reason. The exact reason is returned via <paramref name="reason"/>.
///
/// Design: vetoes only fire on structures that sell premium exposed to the event. Long-premium structures
/// (LongCall/LongPut and the debit verticals) are never vetoed — they can benefit from earnings vol expansion
/// or gap moves, and the trader may explicitly want the catalyst.
/// Diagnostic surfacing of the event for non-vetoed trades lives in
/// <see cref="WebullAnalytics.AI.RiskDiagnostics.Rules.EarningsProximityRule"/>.</summary>
internal static class EventVeto
{
	/// <param name="vetoNow">The actual current date/time for "is this event still upcoming?" checks.
	/// Separate from <paramref name="asOf"/> because asOf is the quote anchor (ObservationInstant — the
	/// last session's close) while vetoNow is the real wall-clock date. Off-hours they differ: asOf=Friday,
	/// vetoNow=Sunday. Earnings on Friday are already past on Sunday so should not veto. When null, asOf
	/// is used for both purposes (backtest: asOf==ctx.Now anyway; tests: controlled fixed date).</param>
	public static bool ShouldVeto(CandidateSkeleton skel, DateTime asOf, TickerEvents? events, OpenerEventsConfig cfg, out string? reason, DateTime? vetoNow = null)
	{
		reason = null;
		if (!cfg.Enabled || events == null || !IsVetoable(skel.StructureKind)) return false;
		var vetoDate = (vetoNow ?? asOf).Date;

		if (EarningsWithin(events, vetoDate, skel.TargetExpiry, cfg.EarningsBlackoutDaysAfter) is DateTime earnings)
		{
			reason = $"earnings on {earnings:yyyy-MM-dd} ≤ target expiry {skel.TargetExpiry:yyyy-MM-dd}+{cfg.EarningsBlackoutDaysAfter}d";
			return true;
		}

		if (cfg.RejectShortCallsThroughExDiv && events.NextExDividendDate.HasValue)
		{
			var exDiv = events.NextExDividendDate.Value.Date;
			if (exDiv >= vetoDate)
			{
				foreach (var leg in skel.Legs)
				{
					if (leg.Action != "sell") continue;
					var parsed = ParsingHelpers.ParseOptionSymbol(leg.Symbol);
					if (parsed == null || parsed.CallPut != "C") continue;
					if (exDiv <= parsed.ExpiryDate.Date)
					{
						reason = $"ex-div {exDiv:yyyy-MM-dd} ≤ short-call expiry {parsed.ExpiryDate:yyyy-MM-dd} (early-assignment risk)";
						return true;
					}
				}
			}
		}

		return false;
	}

	/// <summary>The next earnings date when it falls on or after <paramref name="vetoDate"/> and no later than <paramref name="shortExpiry"/> +
	/// <paramref name="blackoutDaysAfter"/> — a short expiring then is exposed to the earnings move; null otherwise.</summary>
	internal static DateTime? EarningsWithin(TickerEvents? events, DateTime vetoDate, DateTime shortExpiry, int blackoutDaysAfter)
	{
		if (events?.NextEarningsDate is not DateTime next) return null;
		var earnings = next.Date;
		return earnings >= vetoDate.Date && earnings <= shortExpiry.Date.AddDays(Math.Max(0, blackoutDaysAfter)) ? earnings : null;
	}

	/// <summary>True when the structure sells premium exposed to a catalyst gap or early assignment. Long-premium
	/// structures return false: LongCall/LongPut have no short leg, and a debit vertical's short leg is the cap on a
	/// long-premium bet (ScoreLongVertical never applied the veto).</summary>
	internal static bool IsVetoable(OpenStructureKind kind) => kind switch
	{
		OpenStructureKind.LongCall or OpenStructureKind.LongPut or OpenStructureKind.LongCallVertical or OpenStructureKind.LongPutVertical => false,
		_ => true,
	};
}
