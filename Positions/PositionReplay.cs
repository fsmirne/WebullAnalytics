	namespace WebullAnalytics.Positions;

using System;
using System.Collections.Generic;
using System.Linq;
using WebullAnalytics.Report;
using WebullAnalytics.Utils;

/// <summary>
/// Linear cash-flow replay that produces PositionRows directly from a trade stream.
/// Replaces StrategyGrouper's FIFO lot allocation + 5-branch adjusted-basis computation.
/// See docs/superpowers/specs/2026-04-23-position-replay-rewrite-design.md for rules.
/// </summary>
internal static class PositionReplay
{
	/// <summary>An active position being tracked during replay.</summary>
	internal sealed class Lineage
	{
		public int Id;
		public string Underlying = "";
		public Dictionary<string, (Side Side, int Qty)> OpenLegs = new(StringComparer.Ordinal);
		public Dictionary<string, (decimal InitPrice, decimal AdjPrice)> CarriedLegPrices = new(StringComparer.Ordinal);
		public int Multiplier;
		public decimal OpeningCash;
		public int OpeningQty;
		public decimal RunningCash;
		public int UnitQty;
		public decimal FirstEntryCash;
		public int FirstEntryQty;
		public DateTime FirstEntryTimestamp;
		public List<NetDebitTrade> TradeHistory = new();
		public Dictionary<string, int> StockShareCount = new(StringComparer.Ordinal); // share count for stock matchKeys; option legs absent
		// Last balanced state (every open leg at the same quantity), the reference ApplyPartialCloseBasis scales from.
		public string BalancedLegs = "";
		public int BalancedUnitQty;
		public decimal BalancedCash;
		public bool BalancedAdjusted;
		// Whether the basis carries cash from something other than opening or adding the open legs (see IsRollAdjusted): Adjusted for a leg
		// closed or expired with the rest still open (a balanced partial close is not one: ApplyPartialCloseBasis keeps the per-unit basis),
		// RolledLegs for a leg opened against a reduction of another (a roll), so a fan-out split flags only the rolled sub-position.
		public bool Adjusted;
		public HashSet<string> RolledLegs = new(StringComparer.Ordinal);
	}

	/// <summary>One state-machine input — either a strategy order (multiple trades sharing ParentStrategySeq) or a standalone trade.</summary>
	internal sealed class Event
	{
		public DateTime Timestamp;
		public int? ParentStrategySeq;
		public List<Trade> Trades = new();
		public bool IsStrategyOrder => ParentStrategySeq.HasValue;
	}

	/// <summary>
	/// Entry point. Same return shape as PositionTracker.BuildPositionRows so callers are unchanged.
	/// </summary>
	public static (List<PositionRow> rows, Dictionary<int, StrategyAdjustment> adjustments, Dictionary<string, List<NetDebitTrade>> singleLegStandalones)
		Execute(Dictionary<string, List<Lot>> positions, Dictionary<string, Trade> tradeIndex, List<Trade> allTrades, DateTime? asOf = null)
	{
		var eventsPerUnderlying = BuildEventsPerUnderlying(allTrades);

		var allLineages = new List<Lineage>();
		int lineageIdCounter = 0;
		var evaluationDate = asOf ?? EvaluationDate.Today;
		foreach (var (underlying, events) in eventsPerUnderlying)
		{
			var active = new List<Lineage>();
			foreach (var evt in events)
				ApplyEvent(active, evt, underlying, ref lineageIdCounter);
			ApplyExpiries(active, evaluationDate);
			SettleImbalances(active, ref lineageIdCounter);
			MergeCompatibleSingleLegOrphans(active);
			AssertInvariants(active, $"end of replay for {underlying}", enforceBalance: true);
			allLineages.AddRange(active);
		}

		return EmitRows(allLineages);
	}

	/// <summary>
	/// Ports AdjustForExpiredStrategyLegs semantics: any open leg whose expiry is past the evaluation date
	/// gets a synthetic terminal event. OTM → silent removal (no cash). ITM → synthetic assignment with
	/// intrinsic cash impact matching the legacy formula at StrategyGrouper.cs:652–743.
	///
	/// Exact ITM formula: the legacy code treats unknown-spot expiries as OTM. We inherit that limitation —
	/// we don't have intraday spot history for past expiries, so we can't compute intrinsic cash impact
	/// reliably. Future work: if we have end-of-day spot data, fork on it here.
	/// </summary>
	private static void ApplyExpiries(List<Lineage> active, DateTime evaluationDate)
	{
		foreach (var lin in active.ToList())
		{
			var expiredLegs = lin.OpenLegs
				.Where(kv =>
				{
					var parsed = MatchKeys.ParseOption(kv.Key);
					return parsed.HasValue && parsed.Value.parsed.ExpiryDate.Date < evaluationDate.Date;
				})
				.Select(kv => kv.Key)
				.ToList();
			foreach (var mk in expiredLegs)
			{
				// Legacy behavior: without spot-at-expiry data, treat as OTM and silently remove.
				lin.OpenLegs.Remove(mk);
				lin.TradeHistory.Add(new NetDebitTrade(evaluationDate, $"[expired OTM: {mk}]", Side.Sell, 0, 0m, 0m));
				lin.Adjusted = true;
			}

			if (lin.OpenLegs.Count == 0) continue;

			// Rebalance if expiry removed a leg asymmetrically.
			if (lin.OpenLegs.Count > 0 && lin.OpenLegs.Values.Select(v => v.Qty).Distinct().Count() > 1)
			{
				var minQty = lin.OpenLegs.Values.Min(v => v.Qty);
				lin.UnitQty = minQty;
				// Note: expiry-induced imbalance is atypical because expiries usually affect the short leg
				// (earlier expiry) of a diagonal/calendar. Per Option-A we don't proportionally split here —
				// we just reduce UnitQty to the surviving shared qty. The lineage becomes effectively single-leg.
			}
		}

		active.RemoveAll(lin => lin.OpenLegs.Count == 0);
	}

	/// <summary>Groups trades into Events (strategy orders share ParentStrategySeq; standalones are each their own event),
	/// keyed by underlying, sorted chronologically within each underlying.</summary>
	private static Dictionary<string, List<Event>> BuildEventsPerUnderlying(List<Trade> allTrades)
	{
		var byUnderlying = new Dictionary<string, List<Event>>(StringComparer.Ordinal);

		// Strategy orders: group option-leg trades by ParentStrategySeq. Skip the OptionStrategy parent trade row itself —
		// the parent's cash is derived from the legs. Also groups same-timestamp stock+option trades (covered calls etc.)
		// when they share a ParentStrategySeq.
		var legsByParentSeq = allTrades
			.Where(t => t.ParentStrategySeq.HasValue && t.Asset != Asset.OptionStrategy)
			.GroupBy(t => t.ParentStrategySeq!.Value);
		foreach (var group in legsByParentSeq)
		{
			var trades = group.OrderBy(t => t.Seq).ToList();
			var underlying = ExtractUnderlying(trades[0]);
			var evt = new Event { Timestamp = trades.Min(t => t.Timestamp), ParentStrategySeq = group.Key, Trades = trades };
			if (!byUnderlying.TryGetValue(underlying, out var list)) { list = new List<Event>(); byUnderlying[underlying] = list; }
			list.Add(evt);
		}

		// Standalones: trades without ParentStrategySeq, not strategy parents.
		foreach (var t in allTrades.Where(t => !t.ParentStrategySeq.HasValue && t.Asset != Asset.OptionStrategy))
		{
			var underlying = ExtractUnderlying(t);
			var evt = new Event { Timestamp = t.Timestamp, ParentStrategySeq = null, Trades = new List<Trade> { t } };
			if (!byUnderlying.TryGetValue(underlying, out var list)) { list = new List<Event>(); byUnderlying[underlying] = list; }
			list.Add(evt);
		}

		foreach (var (_, list) in byUnderlying)
			list.Sort((a, b) => a.Timestamp != b.Timestamp ? a.Timestamp.CompareTo(b.Timestamp) : a.Trades[0].Seq.CompareTo(b.Trades[0].Seq));

		return byUnderlying;
	}

	/// <summary>Extracts the underlying ticker from a trade (stock uses MatchKey; option uses the root of the OCC symbol).</summary>
	private static string ExtractUnderlying(Trade t)
	{
		if (t.Asset == Asset.Stock) return t.MatchKey;
		var parsed = MatchKeys.ParseOption(t.MatchKey);
		return parsed?.parsed.Root ?? t.MatchKey;
	}

	/// <summary>Called at the end of every event's state transition and at end of replay.
	/// Throws with diagnostic state dump if any invariant is violated — those indicate state-machine bugs,
	/// not valid runtime state.</summary>
	private static void AssertInvariants(IEnumerable<Lineage> active, string context, bool enforceBalance = false)
	{
		foreach (var lin in active)
		{
			if (lin.OpenLegs.Count == 0) continue;

			// Inv1: every open leg has positive qty.
			foreach (var (mk, leg) in lin.OpenLegs)
				if (leg.Qty <= 0)
					throw new InvalidOperationException($"Invariant: lineage {lin.Id} on {lin.Underlying} has open leg {mk} with non-positive qty {leg.Qty} (context: {context})");

			// Inv2: multi-leg lineages are balanced. Only enforced at end-of-replay (after SettleImbalances);
			// mid-replay imbalance is expected for partial-fill strategy orders.
			if (enforceBalance && lin.OpenLegs.Count > 1)
			{
				var qtys = lin.OpenLegs.Values.Select(v => v.Qty).Distinct().ToList();
				if ( qtys.Count > 1)
					throw new InvalidOperationException($"Invariant: lineage {lin.Id} on {lin.Underlying} is imbalanced: legs have qtys [{string.Join(",", qtys)}] (context: {context})");
			}

			// Inv3: UnitQty > 0 for active lineages.
			if (lin.UnitQty <= 0)
				throw new InvalidOperationException($"Invariant: lineage {lin.Id} on {lin.Underlying} has non-positive UnitQty {lin.UnitQty} (context: {context})");

			// Inv4: RunningCash is finite (guard against future refactoring that introduces double arithmetic).
			var cashAsDouble = (double)lin.RunningCash;
			if (double.IsNaN(cashAsDouble) || double.IsInfinity(cashAsDouble))
				throw new InvalidOperationException($"Invariant: lineage {lin.Id} on {lin.Underlying} has non-finite RunningCash {lin.RunningCash} (context: {context})");
		}
	}

	/// <summary>Applies one event to the active-lineage list.</summary>
	private static void ApplyEvent(List<Lineage> active, Event evt, string underlying, ref int lineageIdCounter)
	{
		if (evt.IsStrategyOrder) ApplyStrategyOrderEvent(active, evt, underlying, ref lineageIdCounter);
		else ApplyStandaloneEvent(active, evt, underlying, ref lineageIdCounter);

		// Deactivate any lineage whose open legs are all zero.
		active.RemoveAll(lin => lin.OpenLegs.Count == 0);

		// Per design (§"Imbalance invariant"): if an event leaves a 3+leg fan-out lineage imbalanced,
		// split it now so subsequent events route to the correct sub-lineage rather than averaging
		// across pairings. End-of-replay SettleImbalances still handles cases TrySplitSharedLegFanOut
		// rejects (proportional splits, 2-leg residual imbalance from unmatched partial fills).
		foreach (var lin in active.ToList())
		{
			if (lin.OpenLegs.Count < 3) continue;
			var minQty = lin.OpenLegs.Values.Min(v => v.Qty);
			var maxQty = lin.OpenLegs.Values.Max(v => v.Qty);
			if (minQty == maxQty) continue;
			TrySplitSharedLegFanOut(lin, active, ref lineageIdCounter, minQty);
		}

		foreach (var lin in active)
			RecordBalancedState(lin);

		AssertInvariants(active, $"after event at {evt.Timestamp}");
	}

	private static void ApplyStandaloneEvent(List<Lineage> active, Event evt, string underlying, ref int lineageIdCounter)
	{
		var t = evt.Trades[0];

		// Rule 1: reduce existing open leg (opposite direction).
		foreach (var lin in active)
		{
			if (!lin.OpenLegs.TryGetValue(t.MatchKey, out var existing)) continue;
			if (existing.Side != t.Side)
			{
				ApplyEventToLineage(lin, evt, isNewLineage: false, active, ref lineageIdCounter);
				return;
			}
		}

		// Rule 2: standalone add (same direction as an existing open leg) — always grow that leg.
		// For single-leg lineages, grow that leg in place. For multi-leg lineages, keep the existing
		// structure balanced and treat the add as a new standalone orphan that can later pair with a
		// compatible leg.
		foreach (var lin in active)
		{
			if (!lin.OpenLegs.TryGetValue(t.MatchKey, out var existing)) continue;
			if (existing.Side == t.Side)
			{
				if (lin.OpenLegs.Count == 1)
				{
					ApplyEventToLineage(lin, evt, isNewLineage: false, active, ref lineageIdCounter);
					return;
				}

				var spawnedLineage = new Lineage
				{
					Id = ++lineageIdCounter,
					Underlying = underlying,
					Multiplier = (int)t.Multiplier,
					FirstEntryTimestamp = evt.Timestamp
				};
				active.Add(spawnedLineage);
				ApplyEventToLineage(spawnedLineage, evt, isNewLineage: true, active, ref lineageIdCounter);
				return;
			}
		}

		// Rule 3: new-leg trade. Search orphans in the same bucket (underlying + call/put) with UnitQty == trade.Qty.
		var bucket = GetLegBucket(t);
		var orphansInBucket = active
			.Where(lin => lin.OpenLegs.Count == 1 && lin.UnitQty == t.Qty && LineageBucket(lin) == bucket)
			.ToList();

		if (orphansInBucket.Count == 1)
		{
			ApplyEventToLineage(orphansInBucket[0], evt, isNewLineage: false, active, ref lineageIdCounter);
			return;
		}

		// Zero or multiple orphans: spawn new standalone lineage.
		var newLineage = new Lineage
		{
			Id = ++lineageIdCounter,
			Underlying = underlying,
			Multiplier = (int)t.Multiplier,
			FirstEntryTimestamp = evt.Timestamp
		};
		active.Add(newLineage);
		ApplyEventToLineage(newLineage, evt, isNewLineage: true, active, ref lineageIdCounter);
	}

	/// <summary>Bucket key: stock vs per-call-put. Two standalone legs in different buckets cannot match as orphan.</summary>
	private static string GetLegBucket(Trade t)
	{
		if (t.Asset == Asset.Stock) return "stock";
		var parsed = MatchKeys.ParseOption(t.MatchKey);
		return parsed?.parsed.CallPut == "C" ? "call" : "put";
	}

	/// <summary>A lineage's bucket is the bucket of its first (and in single-leg lineages, only) open leg.</summary>
	private static string LineageBucket(Lineage lin)
	{
		if (lin.OpenLegs.Count == 0) return "stock"; // deactivated; bucket irrelevant
		var firstKey = lin.OpenLegs.Keys.First();
		if (firstKey.StartsWith("option:", StringComparison.Ordinal))
		{
			var parsed = MatchKeys.ParseOption(firstKey);
			return parsed?.parsed.CallPut == "C" ? "call" : "put";
		}
		return "stock";
	}

	private static void ApplyStrategyOrderEvent(List<Lineage> active, Event evt, string underlying, ref int lineageIdCounter)
	{
		// Determine which active lineages this event touches (any event leg matches an open leg).
		var touchedLineages = new HashSet<Lineage>();
		foreach (var t in evt.Trades)
		{
			foreach (var lin in active)
			{
				if (lin.OpenLegs.ContainsKey(t.MatchKey))
					touchedLineages.Add(lin);
			}
		}

		Lineage target;
		if (touchedLineages.Count == 0)
		{
			// Zero touched → new lineage with all event legs.
			target = new Lineage
			{
				Id = ++lineageIdCounter,
				Underlying = underlying,
				Multiplier = (int)evt.Trades[0].Multiplier,
				FirstEntryTimestamp = evt.Timestamp
			};
			active.Add(target);
		}
		else if (touchedLineages.Count == 1)
		{
			target = touchedLineages.First();
			if (ShouldSpawnSiblingLineageForStrategyAdd(target, evt))
			{
				SpawnSiblingLineage(active, evt, underlying, ref lineageIdCounter);
				return;
			}
		}
		else
		{
			// Multiple touched: prefer the lineage whose every open leg is in the event's matchKeys
			// AND every event leg is in its OpenLegs — the unique sub-lineage this event targets.
			// Arises after a fan-out split where sibling lineages share a leg's matchKey (e.g., a
			// shared short across two calendars). Falls back to merge-into-oldest when no unique
			// best fit exists.
			var eventKeys = evt.Trades.Select(t => t.MatchKey).ToHashSet(StringComparer.Ordinal);
			var fullyMatched = touchedLineages.Where(lin => lin.OpenLegs.Keys.All(k => eventKeys.Contains(k)) && evt.Trades.All(t => lin.OpenLegs.ContainsKey(t.MatchKey))).ToList();
			if (fullyMatched.Count == 1)
			{
				target = fullyMatched[0];
			}
			else if (touchedLineages.All(lin => ShouldSpawnSiblingLineageForStrategyAdd(lin, evt)))
			{
				// A new structure that only adds, same direction, to a leg several lineages already share (a third diagonal
				// on the same long, opened as its own order): its own lineage, exactly as with one touched lineage.
				SpawnSiblingLineage(active, evt, underlying, ref lineageIdCounter);
				return;
			}
			else
			{
				// Handles earlier routing that produced overlapping lineages spanning a shared leg.
				target = touchedLineages.OrderBy(l => l.FirstEntryTimestamp).First();
				foreach (var donor in touchedLineages.Where(l => l != target).ToList())
				{
					MergeLineageInto(target, donor);
					active.Remove(donor);
				}
			}
		}

		ApplyEventToLineage(target, evt, isNewLineage: touchedLineages.Count == 0, active, ref lineageIdCounter);
	}

	private static void SpawnSiblingLineage(List<Lineage> active, Event evt, string underlying, ref int lineageIdCounter)
	{
		var sibling = new Lineage
		{
			Id = ++lineageIdCounter,
			Underlying = underlying,
			Multiplier = (int)evt.Trades[0].Multiplier,
			FirstEntryTimestamp = evt.Timestamp
		};
		active.Add(sibling);
		ApplyEventToLineage(sibling, evt, isNewLineage: true, active, ref lineageIdCounter);
	}

	private static bool ShouldSpawnSiblingLineageForStrategyAdd(Lineage lin, Event evt)
	{
		if (lin.OpenLegs.Count < 2) return false;

		var hasNewLeg = false;
		var hasMatchedLeg = false;
		foreach (var trade in evt.Trades)
		{
			if (!lin.OpenLegs.TryGetValue(trade.MatchKey, out var existing))
			{
				hasNewLeg = true;
				continue;
			}

			hasMatchedLeg = true;
			if (existing.Side != trade.Side)
				return false;
		}

		return hasMatchedLeg && hasNewLeg;
	}

	/// <summary>
	/// Merges `donor` into `target`. Sums OpenLegs by matchKey (handling opposite-side cancellation),
	/// adds RunningCash + FirstEntryCash (target's first-entry history is preserved; donor's is absorbed).
	/// Appends donor's TradeHistory to target's. Donor StockShareCount sums into target's per matchKey.
	/// Recomputes target.UnitQty = min of leg qtys after merge.
	/// Caller is responsible for removing `donor` from the active list.
	/// </summary>
	private static void MergeLineageInto(Lineage target, Lineage donor)
	{
		foreach (var (mk, donorLeg) in donor.OpenLegs)
		{
			if (target.OpenLegs.TryGetValue(mk, out var existing))
			{
				var signedExisting = existing.Side == Side.Buy ? existing.Qty : -existing.Qty;
				var signedDonor = donorLeg.Side == Side.Buy ? donorLeg.Qty : -donorLeg.Qty;
				var newSigned = signedExisting + signedDonor;
				if (newSigned == 0)
				{
					target.OpenLegs.Remove(mk);
					target.CarriedLegPrices.Remove(mk);
				}
				else
					target.OpenLegs[mk] = (newSigned > 0 ? Side.Buy : Side.Sell, Math.Abs(newSigned));
			}
			else
			{
				target.OpenLegs[mk] = donorLeg;
			}
		}

		foreach (var (mk, prices) in donor.CarriedLegPrices)
			target.CarriedLegPrices[mk] = prices;

		foreach (var (mk, shares) in donor.StockShareCount)
			target.StockShareCount[mk] = target.StockShareCount.GetValueOrDefault(mk) + shares;

		target.RunningCash += donor.RunningCash;
		target.FirstEntryCash += donor.FirstEntryCash;
		target.Adjusted |= donor.Adjusted;
		target.RolledLegs.UnionWith(donor.RolledLegs);
		target.BalancedUnitQty = 0; // the merged lineage is a different position; its next balanced state starts a new record
		target.TradeHistory.AddRange(donor.TradeHistory);
		target.UnitQty = target.OpenLegs.Values.Count > 0 ? target.OpenLegs.Values.Min(v => v.Qty) : 0;
	}

	/// <summary>Updates a lineage's open legs and running cash for one event. For a new lineage, also sets FirstEntry*.</summary>
	private static void ApplyEventToLineage(Lineage lin, Event evt, bool isNewLineage, List<Lineage> active, ref int lineageIdCounter)
	{
		var preEventOpenLegs = lin.OpenLegs.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
		var preEventLegPrices = ResolveCarriedLegPrices(lin, ComputeLegEntryPrices(lin));
		var reductionPools = BuildReductionPools(evt, preEventOpenLegs, preEventLegPrices);

		// Compute event's total cash impact: Σ over legs of (side_sign × qty × price × multiplier), where side_sign = +1 for Buy, −1 for Sell.
		// This "positive = cash paid out" convention matches RunningCash semantics.
		decimal eventCash = 0m;
		int eventQty = 0;
		foreach (var t in evt.Trades)
		{
			var signedCash = (t.Side == Side.Buy ? 1m : -1m) * Math.Round(t.Qty * t.Price, 2) * t.Multiplier;
			eventCash += signedCash;
			eventQty = Math.Max(eventQty, t.Qty); // for strategy orders, all legs share qty
			lin.TradeHistory.Add(new NetDebitTrade(t.Timestamp, t.Instrument, t.Side, t.Qty, t.Price, signedCash));
		}

		lin.RunningCash += eventCash;

		if (isNewLineage)
		{
			lin.OpeningCash = eventCash;
			lin.OpeningQty = eventQty;
			lin.FirstEntryCash = eventCash;
			lin.FirstEntryQty = eventQty;
		}

		// Apply each leg: match existing open leg (reduce/add) or add as new leg.
		foreach (var t in evt.Trades)
		{
			// For stock legs, the multiplier difference matters: 100 shares = 1 option-equivalent qty.
			// Internally we track the option-equivalent qty in OpenLegs (so matching/balance work uniformly),
			// and the actual share count in StockShareCount for downstream display.
			int qtyInLineageUnits;
			if (t.Asset == Asset.Stock)
			{
				qtyInLineageUnits = t.Qty / 100; // assume 100-share lots align with option contract count
				lin.StockShareCount[t.MatchKey] = lin.StockShareCount.GetValueOrDefault(t.MatchKey) + (t.Side == Side.Buy ? t.Qty : -t.Qty);
			}
			else
			{
				qtyInLineageUnits = t.Qty;
			}
			var signedQty = t.Side == Side.Buy ? qtyInLineageUnits : -qtyInLineageUnits;

			if (lin.OpenLegs.TryGetValue(t.MatchKey, out var existing))
			{
				var newSigned = (existing.Side == Side.Buy ? existing.Qty : -existing.Qty) + signedQty;
				if (newSigned == 0)
				{
					lin.OpenLegs.Remove(t.MatchKey);
					lin.CarriedLegPrices.Remove(t.MatchKey);
				}
				else
				{
					lin.OpenLegs[t.MatchKey] = (newSigned > 0 ? Side.Buy : Side.Sell, Math.Abs(newSigned));
					if (existing.Side == t.Side)
					{
						var existingCarried = preEventLegPrices.GetValueOrDefault(t.MatchKey, (t.Price, t.Price));
						lin.CarriedLegPrices[t.MatchKey] = CombineCarriedLegPrice(existingCarried, existing.Qty, t.Price, qtyInLineageUnits);
					}
				}
			}
			else
			{
				lin.OpenLegs[t.MatchKey] = (t.Side, qtyInLineageUnits);
				var unmatchedPools = reductionPools.Count;
				lin.CarriedLegPrices[t.MatchKey] = ResolveNewLegCarriedPrice(t, reductionPools);
				if (reductionPools.Count < unmatchedPools) lin.RolledLegs.Add(t.MatchKey);
			}
		}

		// UnitQty = min of leg qtys across open legs (balanced after strategy orders in the common case).
		lin.UnitQty = lin.OpenLegs.Values.Count > 0 ? lin.OpenLegs.Values.Min(v => v.Qty) : 0;

		if (reductionPools.Count > 0) lin.Adjusted = true; // a reduction no new leg rolled into: a close
		ApplyPartialCloseBasis(lin);

		// Imbalance (if any) is deferred to end-of-replay settlement via SettleImbalances —
		// partial-fill strategy orders temporarily imbalance lineages mid-replay but usually
		// self-resolve before the replay ends.
	}

	/// <summary>The lineage's basis was changed by a roll or a close/expiry of some legs, not only by opening and adding its open legs.</summary>
	private static bool IsAdjusted(Lineage lin) => lin.Adjusted || lin.OpenLegs.Keys.Any(lin.RolledLegs.Contains);

	private static bool IsBalanced(Lineage lin) => lin.OpenLegs.Count > 0 && lin.OpenLegs.Values.Min(v => v.Qty) == lin.OpenLegs.Values.Max(v => v.Qty);

	private static string LegSignature(Lineage lin) => string.Join("|", lin.OpenLegs.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}:{kv.Value.Side}"));

	/// <summary>Remembers a balanced lineage's legs, unit quantity and running cash. An imbalanced lineage keeps its previous record.</summary>
	private static void RecordBalancedState(Lineage lin)
	{
		if (!IsBalanced(lin)) return;
		lin.BalancedLegs = LegSignature(lin);
		lin.BalancedUnitQty = lin.OpenLegs.Values.Min(v => v.Qty);
		lin.BalancedCash = lin.RunningCash;
		lin.BalancedAdjusted = lin.Adjusted;
	}

	/// <summary>
	/// A lineage that is balanced again on the same legs at a smaller quantity has had part of the whole position closed, in one combo order or leg by leg.
	/// The closed units' P&L is realized, so the surviving units keep their own per-unit basis: RunningCash becomes the last balanced cash scaled to the remaining quantity instead of carrying the closing proceeds.
	/// Opens, adds and rolls change the leg set or grow the quantity, so their cash stays netted into the basis.
	/// </summary>
	private static void ApplyPartialCloseBasis(Lineage lin)
	{
		if (!IsBalanced(lin)) return;
		var unitQty = lin.OpenLegs.Values.Min(v => v.Qty);
		if (unitQty >= lin.BalancedUnitQty || LegSignature(lin) != lin.BalancedLegs) return;
		lin.RunningCash = lin.BalancedCash * unitQty / lin.BalancedUnitQty;
		lin.Adjusted = lin.BalancedAdjusted;
	}

	private static Dictionary<string, ReductionPool> BuildReductionPools(Event evt, IReadOnlyDictionary<string, (Side Side, int Qty)> preEventOpenLegs, IReadOnlyDictionary<string, (decimal InitPrice, decimal AdjPrice)> preEventLegPrices)
	{
		var result = new Dictionary<string, ReductionPool>(StringComparer.Ordinal);
		foreach (var trade in evt.Trades)
		{
			if (!preEventOpenLegs.TryGetValue(trade.MatchKey, out var existing) || existing.Side == trade.Side)
				continue;

			if (!preEventLegPrices.TryGetValue(trade.MatchKey, out var carried))
				carried = (trade.Price, trade.Price);

			result[trade.MatchKey] = new ReductionPool(existing.Side, trade.Qty, trade.Price, carried.InitPrice, carried.AdjPrice, MatchKeys.ParseOption(trade.MatchKey)?.parsed);
		}

		return result;
	}

	private static (decimal InitPrice, decimal AdjPrice) CombineCarriedLegPrice((decimal InitPrice, decimal AdjPrice) existing, int existingQty, decimal addPrice, int addQty)
	{
		var totalQty = existingQty + addQty;
		if (totalQty <= 0)
			return existing;

		var init = ((existing.InitPrice * existingQty) + (addPrice * addQty)) / totalQty;
		var adj = ((existing.AdjPrice * existingQty) + (addPrice * addQty)) / totalQty;
		return (init, adj);
	}

	private static (decimal InitPrice, decimal AdjPrice) ResolveNewLegCarriedPrice(Trade trade, Dictionary<string, ReductionPool> reductionPools)
	{
		var parsed = MatchKeys.ParseOption(trade.MatchKey)?.parsed;
		var bestMatch = reductionPools
			.Where(kv => kv.Value.RemainingQty == trade.Qty && kv.Value.OpenSide == trade.Side)
			.Select(kv => new { kv.Key, Pool = kv.Value, Score = ScoreReductionPoolMatch(kv.Value.Parsed, parsed) })
			.Where(x => x.Score < int.MaxValue)
			.OrderBy(x => x.Score)
			.FirstOrDefault();

		if (bestMatch == null)
			return (trade.Price, trade.Price);

		var pool = bestMatch.Pool;
		var adj = trade.Side == Side.Buy ? pool.AdjPrice + trade.Price - pool.ClosePrice : pool.AdjPrice + pool.ClosePrice - trade.Price;
		reductionPools.Remove(bestMatch.Key);
		return (trade.Price, adj);
	}

	private static int ScoreReductionPoolMatch(OptionParsed? source, OptionParsed? target)
	{
		if (source == null || target == null)
			return int.MaxValue;
		if (!string.Equals(source.Root, target.Root, StringComparison.Ordinal) || !string.Equals(source.CallPut, target.CallPut, StringComparison.Ordinal))
			return int.MaxValue;

		return PairingPriority(source, target);
	}

	/// <summary>
	/// If `lin` has any open leg whose qty exceeds the minimum leg qty, split the excess into a new
	/// standalone lineage. Proportionally allocates cash: the split lineage gets (excess/origUnit) × cash.
	/// Original lineage's RunningCash and FirstEntryCash are scaled down by (min/origUnit).
	/// Called once per lineage at end of per-underlying replay (after all events, after ApplyExpiries).
	/// </summary>
	private static void SettleImbalance(Lineage lin, List<Lineage> active, ref int lineageIdCounter)
	{
		if (lin.OpenLegs.Count < 2) return;
		var minQty = lin.OpenLegs.Values.Min(v => v.Qty);
		var maxQty = lin.OpenLegs.Values.Max(v => v.Qty);
		if (minQty == maxQty) return; // balanced

		if (TrySplitSharedLegFanOut(lin, active, ref lineageIdCounter, minQty))
			return;

		var imbalancedKeys = lin.OpenLegs.Where(kv => kv.Value.Qty > minQty).Select(kv => kv.Key).ToList();
		var carriedLegPrices = ResolveCarriedLegPrices(lin, ComputeLegEntryPrices(lin));
		if (lin.OpenLegs.Count == 2 && imbalancedKeys.Count == 1)
		{
			var imbalancedKey = imbalancedKeys[0];
			var keepCash = 0m;
			foreach (var (mk, leg) in lin.OpenLegs)
			{
			   var keptCarried = carriedLegPrices.GetValueOrDefault(mk);
				keepCash += (leg.Side == Side.Buy ? 1m : -1m) * keptCarried.AdjPrice * minQty * lin.Multiplier;
			}

			var keepInitCash = 0m;
			foreach (var (mk, leg) in lin.OpenLegs)
			{
			   var keptCarried = carriedLegPrices.GetValueOrDefault(mk);
				keepInitCash += (leg.Side == Side.Buy ? 1m : -1m) * keptCarried.InitPrice * minQty * lin.Multiplier;
			}

			var (side, qty) = lin.OpenLegs[imbalancedKey];
			var excess = qty - minQty;
			var spawnCash = lin.RunningCash - keepCash;
			var spawnInitCash = lin.FirstEntryCash - keepInitCash;
			var splitTimestamp = lin.TradeHistory.Count > 0 ? lin.TradeHistory[^1].Timestamp : lin.FirstEntryTimestamp;
			var spawnedCarried = carriedLegPrices.GetValueOrDefault(imbalancedKey);
			var spawnAdj = excess > 0 ? Math.Abs(spawnCash / (excess * (decimal)lin.Multiplier)) : 0m;
			var spawn = new Lineage
			{
				Id = ++lineageIdCounter,
				Underlying = lin.Underlying,
				Multiplier = lin.Multiplier,
				OpeningCash = lin.OpeningCash,
				OpeningQty = lin.OpeningQty,
				FirstEntryTimestamp = lin.FirstEntryTimestamp,
				RunningCash = spawnCash,
				FirstEntryCash = spawnInitCash,
				FirstEntryQty = excess,
				UnitQty = excess,
				Adjusted = lin.Adjusted,
				RolledLegs = new HashSet<string>(lin.RolledLegs, StringComparer.Ordinal)
			};
			spawn.OpenLegs[imbalancedKey] = (side, excess);
			spawn.CarriedLegPrices[imbalancedKey] = (spawnedCarried.InitPrice, spawnAdj);
			spawn.TradeHistory.Add(new NetDebitTrade(splitTimestamp, $"[split from lineage {lin.Id} at end of replay]", Side.Buy, excess, 0m, spawn.RunningCash));
			active.Add(spawn);

			lin.OpenLegs[imbalancedKey] = (side, minQty);
			lin.RunningCash = keepCash;
			lin.FirstEntryCash = keepInitCash;
			lin.FirstEntryQty = minQty;
			lin.UnitQty = minQty;
			return;
		}
		var origUnit = maxQty;

		// Split-marker timestamp: use the lineage's most-recent trade timestamp (no causing Event at settlement).
		var markerTimestamp = lin.TradeHistory.Count > 0 ? lin.TradeHistory[^1].Timestamp : lin.FirstEntryTimestamp;

		foreach (var key in imbalancedKeys)
		{
			var (side, qty) = lin.OpenLegs[key];
			var excess = qty - minQty;
			var spawnRatio = (decimal)excess / origUnit;
			var spawn = new Lineage
			{
				Id = ++lineageIdCounter,
				Underlying = lin.Underlying,
				Multiplier = lin.Multiplier,
				OpeningCash = lin.OpeningCash,
				OpeningQty = lin.OpeningQty,
				FirstEntryTimestamp = lin.FirstEntryTimestamp,
				RunningCash = lin.RunningCash * spawnRatio,
				FirstEntryCash = lin.FirstEntryCash * spawnRatio,
				FirstEntryQty = excess,
				UnitQty = excess,
				Adjusted = lin.Adjusted,
				RolledLegs = new HashSet<string>(lin.RolledLegs, StringComparer.Ordinal)
			};
			spawn.OpenLegs[key] = (side, excess);
			spawn.TradeHistory.Add(new NetDebitTrade(markerTimestamp, $"[split from lineage {lin.Id} at end of replay]", Side.Buy, excess, 0m, spawn.RunningCash));
			var initPrice = spawn.FirstEntryQty > 0 ? Math.Abs(spawn.FirstEntryCash / (spawn.FirstEntryQty * (decimal)spawn.Multiplier)) : 0m;
			var adjPrice = spawn.UnitQty > 0 ? Math.Abs(spawn.RunningCash / (spawn.UnitQty * (decimal)spawn.Multiplier)) : 0m;
			spawn.CarriedLegPrices[key] = (initPrice, adjPrice);
			active.Add(spawn);
			lin.OpenLegs[key] = (side, minQty);
		}

		var keepRatio = (decimal)minQty / origUnit;
		lin.RunningCash *= keepRatio;
		lin.FirstEntryCash *= keepRatio;
		lin.FirstEntryQty = minQty;
		lin.UnitQty = minQty;
	}

	private static bool TrySplitSharedLegFanOut(Lineage lin, List<Lineage> active, ref int lineageIdCounter, int minQty)
	{
		if (lin.OpenLegs.Count < 3) return false;

		var legs = lin.OpenLegs
			.Select(kv => new OpenLegInfo(kv.Key, kv.Value.Side, kv.Value.Qty, MatchKeys.ParseOption(kv.Key)?.parsed))
			.ToList();
		if (legs.Any(l => l.Parsed == null)) return false;
		if (legs.Select(l => l.Parsed!.CallPut).Distinct().Count() != 1) return false;

		var buyLegs = legs.Where(l => l.Side == Side.Buy).ToList();
		var sellLegs = legs.Where(l => l.Side == Side.Sell).ToList();
		var (shared, companions) = buyLegs.Count == 1 && sellLegs.Count >= 2
			? (buyLegs[0], sellLegs)
			: sellLegs.Count == 1 && buyLegs.Count >= 2
				? (sellLegs[0], buyLegs)
				: default;
		if (shared == default || companions == null || companions.Count < 2) return false;
		if (shared.Qty != companions.Sum(l => l.Qty)) return false;

		var carriedLegPrices = ResolveCarriedLegPrices(lin, ComputeLegEntryPrices(lin));
		if (!carriedLegPrices.TryGetValue(shared.Key, out var sharedCarried)) return false;
		var orderedCompanions = companions
			.OrderBy(l => PairingPriority(shared.Parsed!, l.Parsed!))
			.ThenBy(l => l.Parsed!.ExpiryDate)
			.ThenBy(l => l.Parsed!.Strike)
			.ThenBy(l => l.Key, StringComparer.Ordinal)
			.ToList();

		var originalFirstEntryCash = lin.FirstEntryCash;
		var history = new List<NetDebitTrade>(lin.TradeHistory);

		for (int i = 0; i < orderedCompanions.Count; i++)
		{
			var companion = orderedCompanions[i];
			if (!carriedLegPrices.TryGetValue(companion.Key, out var companionCarried))
				return false;

			var companionShare = (decimal)companion.Qty / shared.Qty;
			var target = i == 0
				? lin
				: new Lineage
				{
					Id = ++lineageIdCounter,
					Underlying = lin.Underlying,
					Multiplier = lin.Multiplier,
					OpeningCash = lin.OpeningCash,
					OpeningQty = lin.OpeningQty,
					FirstEntryTimestamp = lin.FirstEntryTimestamp,
					TradeHistory = new List<NetDebitTrade>(history),
					Adjusted = lin.Adjusted,
					RolledLegs = new HashSet<string>(lin.RolledLegs, StringComparer.Ordinal)
				};

			if (i == 0)
			{
				target.OpeningCash = lin.OpeningCash;
				target.OpeningQty = lin.OpeningQty;
			}

			target.OpenLegs = new Dictionary<string, (Side Side, int Qty)>(StringComparer.Ordinal)
			{
				[shared.Key] = (shared.Side, companion.Qty),
				[companion.Key] = (companion.Side, companion.Qty)
			};
			target.CarriedLegPrices = new Dictionary<string, (decimal InitPrice, decimal AdjPrice)>(StringComparer.Ordinal)
			{
				[shared.Key] = sharedCarried,
				[companion.Key] = companionCarried
			};
			target.UnitQty = companion.Qty;
			target.FirstEntryQty = companion.Qty;
			target.FirstEntryCash = originalFirstEntryCash * companionShare;
			target.RunningCash = ((shared.Side == Side.Buy ? 1m : -1m) * sharedCarried.AdjPrice + (companion.Side == Side.Buy ? 1m : -1m) * companionCarried.AdjPrice) * companion.Qty * lin.Multiplier;

			if (i > 0)
				active.Add(target);
		}

		return true;
	}

	private static Dictionary<string, decimal> ComputeOpenLegCashTotals(Lineage lin)
	{
		var totals = new Dictionary<string, decimal>(StringComparer.Ordinal);
		foreach (var (mk, leg) in lin.OpenLegs)
			totals[mk] = lin.TradeHistory.Where(h => SameMatchKey(h, mk, leg.Side)).Sum(h => h.CashImpact);
		return totals;
	}

	private static int PairingPriority(OptionParsed shared, OptionParsed companion)
	{
		if (shared.Strike == companion.Strike && shared.ExpiryDate != companion.ExpiryDate) return 0;
		if (shared.Strike != companion.Strike && shared.ExpiryDate == companion.ExpiryDate) return 1;
		if (shared.Strike != companion.Strike && shared.ExpiryDate != companion.ExpiryDate) return 2;
		return 3;
	}

	private sealed record OpenLegInfo(string Key, Side Side, int Qty, OptionParsed? Parsed);

	private sealed record ReductionPool(Side OpenSide, int RemainingQty, decimal ClosePrice, decimal InitPrice, decimal AdjPrice, OptionParsed? Parsed);

	/// <summary>
	/// End-of-replay settlement: walks active lineages once, calling SettleImbalance on each.
	/// Any imbalance that survived the event loop (e.g., a deliberate partial close that wasn't
	/// rebalanced by subsequent trades) becomes a standalone orphan lineage at this point.
	/// Partial-fill strategy orders, by contrast, self-resolve during the event loop and produce
	/// no imbalance at settlement.
	/// </summary>
	private static void SettleImbalances(List<Lineage> active, ref int lineageIdCounter)
	{
		// Snapshot the current list; spawned lineages append to `active` but shouldn't be re-examined
		// (they're single-leg by construction and have nothing to settle).
		var snapshot = active.ToList();
		foreach (var lin in snapshot)
			SettleImbalance(lin, active, ref lineageIdCounter);
	}

	private static void MergeCompatibleSingleLegOrphans(List<Lineage> active)
	{
		var merged = true;
		while (merged)
		{
			merged = false;
			var singles = active
				.Where(IsMergeableSingleOptionLineage)
				.OrderBy(l => l.FirstEntryTimestamp)
				.ThenBy(l => l.Id)
				.ToList();

			foreach (var lin in singles)
			{
				if (!active.Contains(lin) || !TryGetSingleOptionLegInfo(lin, out var leg))
					continue;

				var candidates = active
					.Where(other => other != lin)
					.Select(other => new { Lineage = other, HasLeg = TryGetSingleOptionLegInfo(other, out var otherLeg), Leg = otherLeg })
					.Where(x => x.HasLeg && AreCompatibleSingleLegOrphans(leg, x.Leg))
					.Select(x => new { x.Lineage, x.Leg, Score = ScoreSingleLegOrphanPair(leg.Parsed, x.Leg.Parsed) })
					.Where(x => x.Score < int.MaxValue)
					.ToList();

				if (candidates.Count == 0)
					continue;

				var bestScore = candidates.Min(c => c.Score);
				var best = candidates.Where(c => c.Score == bestScore).ToList();
				if (best.Count != 1)
					continue;

				var match = best[0].Lineage;
				var target = lin.FirstEntryTimestamp <= match.FirstEntryTimestamp ? lin : match;
				var donor = ReferenceEquals(target, lin) ? match : lin;
				MergeLineageInto(target, donor);
				active.Remove(donor);
				merged = true;
				break;
			}
		}
	}

	private static bool IsMergeableSingleOptionLineage(Lineage lin) => TryGetSingleOptionLegInfo(lin, out _);

	private static bool TryGetSingleOptionLegInfo(Lineage lin, out SingleOptionLegInfo leg)
	{
		leg = default;
		if (lin.OpenLegs.Count != 1)
			return false;

		var (matchKey, openLeg) = lin.OpenLegs.First();
		var parsed = MatchKeys.ParseOption(matchKey)?.parsed;
		if (parsed == null)
			return false;
		if (lin.UnitQty != openLeg.Qty)
			return false;

		leg = new SingleOptionLegInfo(matchKey, openLeg.Side, openLeg.Qty, lin.UnitQty, parsed);
		return true;
	}

	private static bool AreCompatibleSingleLegOrphans(SingleOptionLegInfo left, SingleOptionLegInfo right)
	{
		if (left.MatchKey == right.MatchKey)
			return false;
		if (left.Side == right.Side)
			return false;
		if (left.LineageQty != right.LineageQty)
			return false;
		if (left.Qty != right.Qty)
			return false;
		if (left.Qty != left.LineageQty || right.Qty != right.LineageQty)
			return false;
		if (!string.Equals(left.Parsed.Root, right.Parsed.Root, StringComparison.Ordinal))
			return false;
		if (!string.Equals(left.Parsed.CallPut, right.Parsed.CallPut, StringComparison.Ordinal))
			return false;

		return ScoreSingleLegOrphanPair(left.Parsed, right.Parsed) < int.MaxValue;
	}

	private static int ScoreSingleLegOrphanPair(OptionParsed left, OptionParsed right)
	{
		var kind = ParsingHelpers.ClassifyStrategyKind(
			legCount: 2,
			distinctExpiries: left.ExpiryDate == right.ExpiryDate ? 1 : 2,
			distinctStrikes: left.Strike == right.Strike ? 1 : 2,
			distinctCallPut: 1);

		return kind switch
		{
			"Calendar" => 0,
			"Vertical" => 1,
			"Diagonal" => 2,
			_ => int.MaxValue
		};
	}

	private readonly record struct SingleOptionLegInfo(string MatchKey, Side Side, int Qty, int LineageQty, OptionParsed Parsed);

	private static (List<PositionRow> rows, Dictionary<int, StrategyAdjustment> adjustments, Dictionary<string, List<NetDebitTrade>> singleLegStandalones) EmitRows(List<Lineage> lineages)
	{
		var rows = new List<PositionRow>();
		var adjustments = new Dictionary<int, StrategyAdjustment>();
		var singleLegStandalones = new Dictionary<string, List<NetDebitTrade>>();

		foreach (var lin in lineages)
		{
			if (lin.OpenLegs.Count == 0) continue;

			var parentAdj = lin.UnitQty > 0 ? lin.RunningCash / (lin.UnitQty * (decimal)lin.Multiplier) : 0m;
			var parentInit = lin.FirstEntryQty > 0 ? lin.FirstEntryCash / (lin.FirstEntryQty * (decimal)lin.Multiplier) : 0m;

			// Single-leg lineage: emit one PositionRow, no parent.
			if (lin.OpenLegs.Count == 1)
			{
				var (matchKey, leg) = lin.OpenLegs.First();
				var (asset, optionKind, expiry, instrument) = ResolveLegMetadata(matchKey, lin);
				var singleLegEntryPrices = ComputeLegEntryPrices(lin);
				var singleCarriedLegPrices = ResolveCarriedLegPrices(lin, singleLegEntryPrices);
				var carried = singleCarriedLegPrices.GetValueOrDefault(matchKey);
				var openPrice = ResolveOpeningPrice(lin.OpeningCash, lin.OpeningQty, lin.Multiplier);
				var displayQty = asset == Asset.Stock && lin.StockShareCount.TryGetValue(matchKey, out var shares) ? Math.Abs(shares) : leg.Qty;
				// lin.UnitQty holds 100-share units for stock (qty/100 at ingest) while RunningCash is true
				// per-share cash, so the per-unit parentAdj overstates a stock leg's adjusted basis 100x —
				// divide by the real share count instead. LegMerger feeds this price to the combined
				// break-even panel, so it must be per-share.
				var adjustedAvg = asset == Asset.Stock && displayQty > 0 ? Math.Abs(lin.RunningCash / displayQty) : Math.Abs(parentAdj);
				rows.Add(new PositionRow(
					Instrument: instrument,
					Asset: asset,
					OptionKind: optionKind,
					Side: leg.Side,
					Qty: displayQty,
					AvgPrice: Math.Abs(carried.InitPrice),
					Expiry: expiry,
					IsStrategyLeg: false,
					InitialAvgPrice: Math.Abs(openPrice),
					AdjustedAvgPrice: adjustedAvg,
					MatchKey: matchKey,
					OpenQty: lin.OpeningQty,
					IsRollAdjusted: IsAdjusted(lin)
				));

				if (lin.TradeHistory.Count > 1)
					singleLegStandalones[matchKey] = lin.TradeHistory;
				continue;
			}

			// Multi-leg lineage: emit parent + one leg row per open leg.
			var strategyKind = ClassifyLineage(lin);
			var parentInstrument = BuildParentInstrument(lin);
			var longestExpiry = ResolveLongestExpiry(lin);

			// Per-leg rows: InitialAvgPrice = leg's own entry price (from trade history filtered by matchKey);
			// AdjustedAvgPrice = init + apportioned delta so signed sum equals parent's adj.
			var legEntryPrices = ComputeLegEntryPrices(lin);
			var carriedLegPrices = ResolveCarriedLegPrices(lin, legEntryPrices);
			var legOpenPrices = ComputeLegOpenPrices(lin);
			var legInitSum = 0m;
			foreach (var (mk, leg) in lin.OpenLegs)
			{
				var entryPrice = carriedLegPrices.GetValueOrDefault(mk).InitPrice;
				legInitSum += (leg.Side == Side.Buy ? 1m : -1m) * entryPrice;
			}
			var carriedAdjSum = 0m;
			foreach (var (mk, leg) in lin.OpenLegs)
			{
				var adjPrice = carriedLegPrices.GetValueOrDefault(mk).AdjPrice;
				carriedAdjSum += (leg.Side == Side.Buy ? 1m : -1m) * adjPrice;
			}
			var parentAvg = legInitSum;
			var parentOpen = ResolveOpeningPrice(lin.OpeningCash, lin.OpeningQty, lin.Multiplier);
			var parentSide = lin.RunningCash >= 0m ? Side.Buy : Side.Sell;

			rows.Add(new PositionRow(
				Instrument: parentInstrument,
				Asset: Asset.OptionStrategy,
				OptionKind: strategyKind,
				Side: parentSide,
				Qty: lin.UnitQty,
				// Cost fields keep their intrinsic sign (negative = net credit) so a position whose basis has
				// flipped to a credit isn't displayed as a positive debit. Side still conveys current direction;
				// consumers that need a magnitude (break-even math, AI net-debit) take Math.Abs at the call site.
				AvgPrice: parentAvg,
				Expiry: longestExpiry,
				IsStrategyLeg: false,
				InitialAvgPrice: parentOpen,
				AdjustedAvgPrice: parentAdj,
				OpenQty: lin.OpeningQty,
				IsRollAdjusted: IsAdjusted(lin)
			));

			var parentRowIndex = rows.Count - 1;
			var perLegAdjDelta = parentAdj - carriedAdjSum;

			// Allocate the entire delta to a single "target leg" so per-leg signed sum equals parent adj.
			// Convention: prefer the first Buy leg (matches legacy ReconcileLegPricesToParent); for
			// credit-only structures (e.g., short strangles) fall back to the first Sell leg.
			var longLegKey = lin.OpenLegs.FirstOrDefault(kv => kv.Value.Side == Side.Buy).Key
				?? lin.OpenLegs.First().Key;

			foreach (var (mk, leg) in lin.OpenLegs.OrderByDescending(kv => kv.Key))
			{
				var (asset, optionKind, expiry, instrument) = ResolveLegMetadata(mk, lin);
				var carried = carriedLegPrices.GetValueOrDefault(mk);
				var openPrice = legOpenPrices.GetValueOrDefault(mk, carried.InitPrice);
				var initPrice = carried.InitPrice;
				var adjPrice = (mk == longLegKey) ? carried.AdjPrice + perLegAdjDelta : carried.AdjPrice;
				rows.Add(new PositionRow(
					Instrument: instrument,
					Asset: asset,
					OptionKind: optionKind,
					Side: leg.Side,
					Qty: leg.Qty,
					AvgPrice: initPrice,
					Expiry: expiry,
					IsStrategyLeg: true,
					InitialAvgPrice: openPrice,
					AdjustedAvgPrice: adjPrice,
					MatchKey: mk,
					IsRollAdjusted: IsAdjusted(lin)
				));
			}

			adjustments[parentRowIndex] = new StrategyAdjustment(lin.TradeHistory, lin.RunningCash, null, lin.OpeningCash);
		}

		return (rows, adjustments, singleLegStandalones);
	}

	/// <summary>Classifies the lineage's open-leg shape into a strategy kind label (Diagonal, Calendar, etc.).</summary>
	private static string ClassifyLineage(Lineage lin)
	{
		var parsedLegs = lin.OpenLegs.Keys
			.Select(mk => MatchKeys.ParseOption(mk)?.parsed)
			.Where(p => p != null)
			.ToList();
		if (parsedLegs.Count == 0) return "Stock";
		var distinctExpiries = parsedLegs.Select(p => p!.ExpiryDate).Distinct().Count();
		var distinctStrikes = parsedLegs.Select(p => p!.Strike).Distinct().Count();
		var distinctCallPut = parsedLegs.Select(p => p!.CallPut).Distinct().Count();
		return ParsingHelpers.ClassifyStrategyKind(parsedLegs.Count, distinctExpiries, distinctStrikes, distinctCallPut);
	}

	private static DateTime ResolveLongestExpiry(Lineage lin)
	{
		return lin.OpenLegs.Keys
			.Select(mk => MatchKeys.ParseOption(mk)?.parsed.ExpiryDate)
			.Where(d => d.HasValue)
			.Select(d => d!.Value)
			.DefaultIfEmpty(DateTime.MinValue)
			.Max();
	}

	private static string BuildParentInstrument(Lineage lin)
	{
		var longestExpiry = ResolveLongestExpiry(lin);
		return $"{lin.Underlying} {Formatters.FormatOptionDate(longestExpiry)}";
	}

	private static (Asset asset, string optionKind, DateTime? expiry, string instrument) ResolveLegMetadata(string matchKey, Lineage lin)
	{
		if (matchKey.StartsWith("option:", StringComparison.Ordinal))
		{
			var parsed = MatchKeys.ParseOption(matchKey);
			if (parsed != null)
			{
				var p = parsed.Value.parsed;
				return (Asset.Option, ParsingHelpers.CallPutDisplayName(p.CallPut), p.ExpiryDate, Formatters.FormatOptionDisplay(p.Root, p.ExpiryDate, p.Strike));
			}
		}
		return (Asset.Stock, "-", null, MatchKeys.GetTicker(matchKey) ?? lin.Underlying);
	}

	private static Dictionary<string, decimal> ComputeLegEntryPrices(Lineage lin)
	{
		// For each open leg, compute its weighted-average entry price from the lineage's trade history.
		// Entry = trades whose matchKey is this leg's matchKey AND whose direction matches the leg's current side
		// (this excludes reducing / roll-close trades on the same matchKey that already left via Rule 1).
		var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
		foreach (var (mk, leg) in lin.OpenLegs)
		{
			var relevant = lin.TradeHistory.Where(h => h.Instrument != $"[split from lineage {lin.Id}]" && SameMatchKey(h, mk, leg.Side)).ToList();
			if (relevant.Count == 0) { result[mk] = 0m; continue; }
			var totalQty = relevant.Sum(h => h.Qty);
			var weighted = relevant.Sum(h => h.Price * h.Qty) / Math.Max(totalQty, 1);
			result[mk] = weighted;
		}
		return result;
	}

	private static Dictionary<string, decimal> ComputeLegOpenPrices(Lineage lin)
	{
		var result = new Dictionary<string, decimal>(StringComparer.Ordinal);
		foreach (var (mk, leg) in lin.OpenLegs)
		{
			var first = lin.TradeHistory.Where(h => h.Instrument != $"[split from lineage {lin.Id}]" && SameMatchKey(h, mk, leg.Side)).OrderBy(h => h.Timestamp).FirstOrDefault();
			if (first != null)
			{
				result[mk] = first.Price;
				continue;
			}

			if (lin.CarriedLegPrices.TryGetValue(mk, out var carried))
			{
				result[mk] = carried.InitPrice;
				continue;
			}

			result[mk] = 0m;
		}
		return result;
	}

	private static decimal ResolveOpeningPrice(decimal openingCash, int openingQty, int multiplier)
	{
		return openingQty > 0 ? openingCash / (openingQty * (decimal)multiplier) : 0m;
	}

	private static Dictionary<string, (decimal InitPrice, decimal AdjPrice)> ResolveCarriedLegPrices(Lineage lin, IReadOnlyDictionary<string, decimal> legEntryPrices)
	{
		var result = new Dictionary<string, (decimal InitPrice, decimal AdjPrice)>(StringComparer.Ordinal);
		foreach (var (mk, leg) in lin.OpenLegs)
		{
			var fallback = legEntryPrices.GetValueOrDefault(mk, 0m);
			result[mk] = lin.CarriedLegPrices.TryGetValue(mk, out var carried)
				? carried
				: (fallback, fallback);
		}
		return result;
	}

	private static bool SameMatchKey(NetDebitTrade t, string mk, Side openSide)
	{
		// NetDebitTrade doesn't carry matchKey directly; infer from Instrument. For option legs the instrument
		// includes ticker + expiry + strike; match against the lineage's open-leg matchKey.
		var parsed = MatchKeys.ParseOption(mk);
		if (parsed == null) return false;
		var expected = Formatters.FormatOptionDisplay(parsed.Value.parsed.Root, parsed.Value.parsed.ExpiryDate, parsed.Value.parsed.Strike);
		return t.Instrument == expected && t.Side == openSide;
	}
}
