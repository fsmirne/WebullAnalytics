using System.Text.Json.Serialization;
using WebullAnalytics.Pricing;
using WebullAnalytics.AI.Open.ZeroDte;

namespace WebullAnalytics.AI;

internal sealed class OpenerConfig
{
	/// <summary>Back-reference to <see cref="AIConfig.Indicators"/>, wired up at load time by
	/// <see cref="AIContext.ResolveConfig"/>. Lets helper methods that only receive <c>OpenerConfig</c>
	/// reach into the shared indicators block (ivDefaultPct, strikeStep, technicalFilter, intradayTape,
	/// events) without threading <see cref="IndicatorsConfig"/> through every signature. Not serialized.</summary>
	[JsonIgnore] public IndicatorsConfig Indicators { get; set; } = new();

	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
	[JsonPropertyName("topNPerTicker")] public int TopNPerTicker { get; set; } = 5;
	[JsonPropertyName("maxCandidatesPerStructurePerTicker")] public int MaxCandidatesPerStructurePerTicker { get; set; } = 8;

	// Calendar/diagonal enumeration density (per short×long expiry pair). Defaults are effectively
	// exhaustive over the delta band — right for the one-tick live scan. For backtests (per-minute × many
	// days), a lighter setting (e.g. 10 / 5 / 3) is ~3-4× faster and validated near-equivalent; set it in
	// a backtest --config to keep the live scan exhaustive.
	[JsonPropertyName("maxLongAnchors")] public int MaxLongAnchors { get; set; } = 40;
	[JsonPropertyName("maxShortAnchors")] public int MaxShortAnchors { get; set; } = 30;
	/// <summary>Diagonal-only: in addition to the shortDelta-band shorts, emit shorts at 1..N strikes on
	/// either side of the long anchor (covered side OTM-of-long; the reverse side is dropped unless
	/// <c>allowInverted</c>). This SUPPLEMENTS — and is NOT clamped by — the shortDelta band, so it can
	/// (by design) place near-anchor shorts well outside [shortDeltaMin, shortDeltaMax]. It exists because
	/// the coarse delta spanning can never land an adjacent-strike pairing, and the balanced near-ATM
	/// covered diagonals the scorer rates highest need those tight pairings to exist. Consequence: the
	/// shortDelta band is NOT a hard moneyness bound on the short while this is > 0. Set to 0 to enforce a
	/// band-only (true-OTM) short — required for a poor-man's-covered-call, where a deep-ITM long plus a
	/// non-zero value here would otherwise leak near-ATM/near-ITM shorts.</summary>
	[JsonPropertyName("maxTightGapStrikes")] public int MaxTightGapStrikes { get; set; } = 6;
	[JsonPropertyName("maxQtyPerProposal")] public int MaxQtyPerProposal { get; set; } = 10;

	/// <summary>Hard cap on per-trade risk as a fraction of account value. Enforced alongside
	/// <see cref="MaxQtyPerProposal"/> in <c>OpenCandidateEvaluator.ApplyCashSizing</c>: the proposed
	/// qty is reduced so that <c>qty × CapitalAtRiskPerContract ≤ MaxRiskPctPerProposal × AccountValue</c>.
	/// Default 0.10 (10% of equity per trade) prevents a single position from dominating account
	/// drawdowns. Set to 1.0 to disable; 0 disables the proposal entirely.</summary>
	[JsonPropertyName("maxRiskPctPerProposal")] public decimal MaxRiskPctPerProposal { get; set; } = 0.10m;

	/// <summary>Absolute dollar cap on per-trade risk, applied alongside <see cref="MaxRiskPctPerProposal"/>.
	/// Effective risk budget is <c>min(MaxRiskPctPerProposal × accountValue, MaxDollarRiskPerProposal)</c>.
	/// Critical for compounding-aggressive strategies: a 30% pct-cap on a $10M paper-gained account
	/// would size single trades to $3M, far past what any human trader would tolerate. The dollar cap
	/// clamps absolute position size as equity grows, so the strategy plays the same size at $1M of
	/// equity as at $1B. Default 0 disables (pct-cap only). Set to a dollar amount you'd be willing
	/// to lose on one trade.</summary>
	[JsonPropertyName("maxDollarRiskPerProposal")] public decimal MaxDollarRiskPerProposal { get; set; } = 0m;

	/// <summary>Minimum FinalScore a candidate must clear to actually open. Default 0 preserves legacy
	/// behavior (any positive-EV trade opens). Raise (e.g. 0.02) to require higher conviction — the
	/// engine sits out marginal days, fewer trades but fewer whipsaw losses.</summary>
	[JsonPropertyName("minScoreToOpen")] public decimal MinScoreToOpen { get; set; } = 0m;

	/// <summary>Earliest wall-clock time (ET, "HH:mm") at which an open may fire. Null/empty = no delay
	/// (the 09:30 RTH open). Delaying entry lets the intraday tape form and blend into the bias (via
	/// <see cref="OpenerWeightsConfig.IntradayTape"/>) before the directional read is committed, instead
	/// of trading on the stale overnight macro bias at 09:30 — the dominant long-premium misfire. The
	/// backtest skips minutes before this time and decides at the first qualifying minute at/after it;
	/// `wa ai watch` likewise withholds submitting opens until this time (see <see cref="IsWithinEntryWindow"/>).</summary>
	[JsonPropertyName("earliestEntryTimeEt")] public string? EarliestEntryTimeEt { get; set; } = null;

	/// <summary>Latest wall-clock time (ET, "HH:mm") at which an open may fire; opens are suppressed AFTER it.
	/// The mirror of <see cref="EarliestEntryTimeEt"/> for the tail of the session: backtests show the
	/// diagonal/calendar entry edge is strongest at the 09:30 open and decays after ~09:40, so a late entry
	/// carries degraded expectancy — and nothing else stops the all-day watch retry loop from taking one.
	/// Enforced by the backtest (skips minutes after this time) and the `wa ai watch` loop (stops SUBMITTING
	/// opens past it — proposals still render, logged as informational, and position management still runs). Deliberately NOT honored by
	/// `wa ai scan --submit`: a manual scan is an explicit decision to open now, so it is never time-gated.
	/// Null/empty = no cutoff (opens allowed until close). Must be later than <see cref="EarliestEntryTimeEt"/>.</summary>
	[JsonPropertyName("latestEntryTimeEt")] public string? LatestEntryTimeEt { get; set; } = null;

	/// <summary>True when an ET time of day lies inside [<see cref="EarliestEntryTimeEt"/>, <see cref="LatestEntryTimeEt"/>], both
	/// ends inclusive and each optional — the same window the backtest scans. `wa ai watch` submits opens only inside it, and the
	/// proposal-replay loader only replays proposals logged inside it. Malformed values are rejected at config validation.</summary>
	internal bool IsWithinEntryWindow(TimeSpan etTimeOfDay) =>
		(!ParsingHelpers.TryParseClockTime(EarliestEntryTimeEt, out var earliest) || etTimeOfDay >= earliest)
		&& (!ParsingHelpers.TryParseClockTime(LatestEntryTimeEt, out var latest) || etTimeOfDay <= latest);

	/// <summary>Restrict which expiry types are eligible for the SHORT and LONG legs of calendar/diagonal
	/// structures independently. Dailies are Mon–Thu expirations (SPX/SPXW/SPY daily chains). Weeklies are
	/// non-monthly Fridays. Monthlies are the holiday-adjusted 3rd-Friday of each month. All six default to
	/// true. Typical uses: set allowShortDailies=false to restrict short legs to Fridays only (equivalent to
	/// the old weeklyMonthlyExpiriesOnly flag); set allowLongWeeklies=false for underlyings like GME where
	/// far-dated weeklies have no usable bid/ask, limiting the long leg to the liquid monthly cycle.</summary>
	[JsonPropertyName("allowShortDailies")] public bool AllowShortDailies { get; set; } = true;
	[JsonPropertyName("allowShortWeeklies")] public bool AllowShortWeeklies { get; set; } = true;
	[JsonPropertyName("allowShortMonthlies")] public bool AllowShortMonthlies { get; set; } = true;
	[JsonPropertyName("allowLongDailies")] public bool AllowLongDailies { get; set; } = true;
	[JsonPropertyName("allowLongWeeklies")] public bool AllowLongWeeklies { get; set; } = true;
	[JsonPropertyName("allowLongMonthlies")] public bool AllowLongMonthlies { get; set; } = true;

	/// <summary>How the Fear & Greed sentiment overlay reads the score: <c>"contrarian"</c> (default — extreme
	/// fear favors bullish structures, greed favors bearish; the legacy hardcoded behaviour) or <c>"momentum"</c>
	/// (fear favors bearish, greed bullish — trade WITH the crowd). Momentum suits intraday trend/0DTE plays where
	/// a fear regime confirms a down move rather than signalling a contrarian bounce. Anything other than
	/// "momentum" is treated as contrarian.</summary>
	[JsonPropertyName("sentimentMode")] public string SentimentMode { get; set; } = "contrarian";

	/// <summary>Multiplicative-factor weights applied to the candidate score chain. All twelve signals
	/// live here in one sub-block so the user can see the full set of scoring knobs at a glance.</summary>
	[JsonPropertyName("weights")] public OpenerWeightsConfig Weights { get; set; } = new();

	/// <summary>Look-back window (trading days) for grading the bias signal's recent accuracy. If the
	/// bias direction has disagreed with the underlying's actual N-day move, the live bias gets
	/// dampened proportionally (down to floor of 0.2× of its raw value); if they've agreed it's left
	/// unchanged. The calibration affects BOTH the scenario-grid shift (biasDrift) and the BiasAdjust
	/// factor at once because it scales <c>bias</c> at the source. Default 0 disables. Recommended
	/// 5 trading days — short enough to be responsive, long enough to be meaningful.</summary>
	[JsonPropertyName("biasCalibrationLookbackDays")] public int BiasCalibrationLookbackDays { get; set; } = 0;

	[JsonPropertyName("profitBandPct")] public decimal ProfitBandPct { get; set; } = 0.05m;

	[JsonPropertyName("volatilityLookbackDays")] public int VolatilityLookbackDays { get; set; } = 20;

	[JsonPropertyName("liquidity")] public OpenerLiquidityConfig Liquidity { get; set; } = new();

	/// <summary>LIVE-only quote-integrity guards (staleness + torn-NBBO). Never consulted in the backtest,
	/// which prices from a clean historical store. Defaults on. See <see cref="OpenerQuoteGuardConfig"/>.</summary>
	[JsonPropertyName("quoteGuard")] public OpenerQuoteGuardConfig QuoteGuard { get; set; } = new();

	/// <summary>Entry noise gate: the structure's |net entry per share| (at mid) must be at least this
	/// multiple of the summed per-leg half-spreads, else the candidate is rejected before scoring. When a
	/// structure's value is small relative to its legs' quote widths, the mid-priced "debit" is dominated
	/// by quote noise rather than economics — e.g. a deep-ITM put calendar quoted $0.02 at mid-of-mids whose
	/// front leg alone is $2.34 wide marks ±$0.30 overnight on nothing but spread wobble. Legs without a
	/// real two-sided quote contribute zero width (synthetic-priced legs are not penalized). 0 disables.</summary>
	[JsonPropertyName("minEntryToNoiseRatio")] public decimal MinEntryToNoiseRatio { get; set; } = 0.5m;

	/// <summary>Calendar/diagonal short-leg time-value gate: the short leg's extrinsic value (mid −
	/// intrinsic) must be at least this multiple of the leg's own half-spread. The structure's thesis is
	/// harvesting the short leg's time decay; a deep-ITM short with ~zero extrinsic has no theta to sell —
	/// any apparent edge is quote noise. A moneyness cap can't draw this line (a legitimate delta-0.7 ITM
	/// call anchor sits at the same %-distance as a junk deep-ITM put), extrinsic-vs-noise can. 0 disables.</summary>
	[JsonPropertyName("minShortExtrinsicToNoiseRatio")] public decimal MinShortExtrinsicToNoiseRatio { get; set; } = 1.0m;

	/// <summary>Master switch for realized-expectancy scoring: when true the scorer ranks candidates on
	/// managed-exit EV + round-trip friction; when false it falls back to theoretical hold-to-expiry EV.
	/// The exit thresholds and cost model it uses live in their canonical homes (<c>rules.stopLoss</c>,
	/// <c>rules.takeProfit</c>, top-level <c>execution</c>); this flag only toggles the model. Default true.</summary>
	[JsonPropertyName("realizedEvScoring")] public bool RealizedEvScoring { get; set; } = true;

	/// <summary>Calibrates the scoring distribution's realized-vol forecast against VIX1D (the rest of today) and VIX9D (later sessions)
	/// — see <see cref="ImpliedVolForecast"/>. Changes the EV/POP every candidate is ranked on, so contract selection, for DC2 and 0DTE
	/// alike. Default false (the trailing EWMA alone), deliberately, although it is the more accurate forecast: walk-forward QLIKE on SPY
	/// improves 31-42% a year on the next five sessions and 22-61% on the rest of today, yet the EWMA picks better DC2 trades. SPY DC2
	/// 2023-09-01..2026-11-10 at 1 lot: EWMA $16,171 PF 1.55 max DD $2,192; calibrated, with minScoreToOpen re-swept (0.0005-0.003), at
	/// best $10,430 PF 1.36 max DD $3,684 (0.001), flat to negative in 2023-2025 at every gate. Why accuracy hurts selection is unknown
	/// (one guess: DC2 profits from the EWMA's lag after a vol spike) — find out before turning it on for DC2. For 0DTE it is better
	/// (SPY -$9,762 PF 0.64 → -$5,973 PF 0.80) but no 0DTE configuration tested is profitable.</summary>
	[JsonPropertyName("impliedVolForecast")] public bool ImpliedVolForecast { get; set; } = false;

	/// <summary>Runtime-only bundle of the resolved realized-EV inputs the scorer reads (it receives only
	/// <see cref="OpenerConfig"/>). Populated by AIConfigLoader.PopulateRealizedEv at load from the flag
	/// above plus rules.stopLoss/takeProfit and execution — never deserialized directly, hence [JsonIgnore].</summary>
	[JsonIgnore] public OpenerRealizedExpectancyConfig RealizedExpectancy { get; set; } = new();

	/// <summary>Exponent on the risk/reward component of the scorer's BalanceFactor. 0.0 (default) neutralizes
	/// the R/R term entirely (the premium-ratio cushion penalty remains); 0.5 = sqrt softening; 1.0 = linear;
	/// >1 penalizes sub-1 R/R progressively harder. The exponent's historical job — de-ranking inverted
	/// diagonals — is now done directly by <see cref="OpenerCalendarLikeConfig.AllowInverted"/> (default
	/// false), and the gated covered-only re-sweep (2025-01..2026-06, noise gates on, fills audited) peaks
	/// at 0.0: PF 2.45 / 16.6% DD vs PF 1.19 / 65% DD at 1.0 — with inverted shapes excluded, an R/R
	/// penalty mostly suppresses good covered diagonals and pushes the opener into losing calendars. The
	/// prior 1.0 default came from a pre-gate sweep contaminated by quote-noise phantom trades. Tunable per
	/// ticker/strategy; applied process-wide via CandidateScorer.RrExponent.</summary>
	[JsonPropertyName("balanceRrExponent")] public double BalanceRrExponent { get; set; } = 0.0;

	[JsonPropertyName("structures")] public OpenerStructuresConfig Structures { get; set; } = new();

	/// <summary>Computes the required chain expansion fraction for an expiry based on enabled structures.</summary>
	public decimal ComputeRequiredExpansionPct(decimal spot, OptionTime timeYears, decimal iv, decimal strikeStep, double riskFreeRate)
		=> Structures.ComputeRequiredExpansionPct(spot, timeYears, iv, strikeStep, riskFreeRate);

	/// <summary>DTE-aware shaping of the intraday-tape blend weight. When disabled (default) the blend
	/// uses the flat <see cref="OpenerWeightsConfig.IntradayTape"/> at every DTE — exactly the legacy
	/// behavior. When enabled, the effective intraday weight ramps from <c>weightAt0Dte</c> at same-day
	/// expiry down to <c>weightAtFarDte</c> at <c>farDte</c> and beyond, so a 0DTE trade can lean fully
	/// on the tape while a swing trade stays anchored to the multi-day macro bias. This implements the
	/// "DTE-weighted mix in the consumer" documented on <see cref="IntradayBias"/>.</summary>
	[JsonPropertyName("intradayTapeDteCurve")] public OpenerIntradayTapeDteCurveConfig IntradayTapeDteCurve { get; set; } = new();

	/// <summary>Directional-conviction gate on long-premium structures (long call/put, debit verticals).
	/// Long premium only pays when the underlying actually follows through directionally; on flat/choppy
	/// days it bleeds theta — the dominant loss source in 0DTE backtests (long calls/puts are ~69% of
	/// gross losses). This de-rates long-premium scores when the directional conviction (aligned bias) is
	/// weak, so credit/neutral structures cover the marginal days, while strong-conviction longs keep
	/// full strength. Disabled by default (<c>weight = 0</c>), leaving long scoring bit-identical.</summary>
	[JsonPropertyName("longConvictionGate")] public OpenerLongConvictionGateConfig LongConvictionGate { get; set; } = new();

	/// <summary>Layer-1 GEX terrain veto on SHORT-leg strike placement (campaign: gex_layers). A short
	/// strike whose ±window net dollar-gamma at ITS OWN expiry is put-dominated (negative) is rejected at
	/// scoring, pushing the opener to the next-ranked candidate — a left-tail filter, not an alpha signal.
	/// Off by default; "nearSpot" mode is the campaign's distance-matched placebo.</summary>
	[JsonPropertyName("placementVeto")] public OpenerPlacementVetoConfig PlacementVeto { get; set; } = new();

	/// <summary>Same-day-expiry entry CONDITION gate, modelled on the GEXOptionsTrading Academy framework:
	/// a session state machine (gap / VWAP confirmation / established range) that must positively endorse an
	/// entry, and a short-strike placement rule that requires a protective level between spot and the short.
	/// The one thing <see cref="MinScoreToOpen"/> cannot express: it can withhold entry for a whole session
	/// and end the day flat. Off by default; enabling it only ever REMOVES candidates.</summary>
	[JsonPropertyName("zeroDteGate")] public ZeroDteGateConfig ZeroDteGate { get; set; } = new();

	/// <summary>Layer-3 VEX sizing scalar (campaign: gex_layers). Scales the opener's final qty by
	/// clamp(1 + weight × netVexFraction(short expiry) × sign(netVega), min, max) — front-book vanna as a
	/// crush-tailwind proxy for freshly opened positive-vega structures. Never raises hard caps, never
	/// zeroes a 1-lot. Off by default (weight 0).</summary>
	[JsonPropertyName("vexSizing")] public OpenerVexSizingConfig VexSizing { get; set; } = new();

	/// <summary>Signal-driven 0DTE entries from the live `analyze cascade` regime read (<see cref="Open.Cascade.CascadeOpener"/>). They bypass
	/// candidate enumeration and ranking: a confirmed setup places its one fixed trade. Off by default.</summary>
	[JsonPropertyName("cascade")] public OpenerCascadeConfig Cascade { get; set; } = new();

}

internal sealed class OpenerCascadeConfig
{
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = false;
	/// <summary>Seconds between cascade reads. Each read fetches the whole chain out to 30 DTE, so it runs on its own clock, not on every watch tick.</summary>
	[JsonPropertyName("readSeconds")] public int ReadSeconds { get; set; } = 60;
	/// <summary>How long after a setup's first confirmation its trade may still be proposed when the auto-executor has not acted on it yet (quote
	/// guard, broker refresh failure, cash) and the setup is still confirmed. 0 = the first confirmation's tick only.</summary>
	[JsonPropertyName("retrySeconds")] public int RetrySeconds { get; set; } = 180;
	/// <summary>A confirmed setup whose trade cannot be built or priced on a read (a credit under <c>minCredit</c>, no two-sided quote, no wall out of the money,
	/// a strike not listed) is tried again on the next read instead of being recorded as the day's final "no trade": while the setup is still the primary
	/// regime and its entry conditions pass, the first read that yields a trade places it, and only a placed trade uses up the day. False = the first
	/// confirmation is the day's only entry, so a skip on it is final (the behavior before this knob, which the backtest can A/B).</summary>
	[JsonPropertyName("retrySkipped")] public bool RetrySkipped { get; set; } = true;
	/// <summary>False (default) = only the primary regime (the highest-scoring confirmed setup) trades on a read. True = every enabled setup
	/// that is confirmed trades, each once a day, whether or not it leads (the backtest can A/B this).</summary>
	[JsonPropertyName("tradeAllConfirmed")] public bool TradeAllConfirmed { get; set; } = false;
	[JsonPropertyName("bullTrap")] public CascadeSetupConfig BullTrap { get; set; } = new();
	[JsonPropertyName("bearTrap")] public CascadeSetupConfig BearTrap { get; set; } = new();
	[JsonPropertyName("bullCascade")] public CascadeSetupConfig BullCascade { get; set; } = new();
	[JsonPropertyName("bearCascade")] public CascadeSetupConfig BearCascade { get; set; } = new();
	[JsonPropertyName("neutral")] public CascadeNeutralConfig Neutral { get; set; } = new();

	/// <summary>The setup block of a confirmed regime; null for Neutral.</summary>
	public CascadeSetupConfig? For(Analyze.CascadeRegime regime) => regime switch
	{
		Analyze.CascadeRegime.BullTrap => BullTrap,
		Analyze.CascadeRegime.BearTrap => BearTrap,
		Analyze.CascadeRegime.BullCascade => BullCascade,
		Analyze.CascadeRegime.BearCascade => BearCascade,
		_ => null,
	};

	/// <summary>Every trade block a config can name, by its config path under opener.cascade: the four setups, then the neutral setup's two sides.</summary>
	[JsonIgnore] public IEnumerable<(string Name, CascadeSetupConfig Setup)> TradeBlocks => Setups.Concat(new[] { ("neutral.call", Neutral.Call), ("neutral.put", Neutral.Put) });

	/// <summary>The four setups by config name, in the order they are documented.</summary>
	[JsonIgnore] public IEnumerable<(string Name, CascadeSetupConfig Setup)> Setups => new[] { ("bullTrap", BullTrap), ("bearTrap", BearTrap), ("bullCascade", BullCascade), ("bearCascade", BearCascade) };
}

/// <summary>
/// The neutral setup: on a day no regime has confirmed by <see cref="AfterTimeEt"/>, sell premium on both sides of the range the session
/// has already tested — by default a call spread at the call wall the high ran into and a put spread at the put wall the low ran into.
/// The two sides are separate trades (two 2-leg orders and positions, which the live loop and the backtest both manage), each named by its
/// own block and each trading at most once a day. A confirmation earlier in the day, of any regime and whether or not its setup is
/// enabled, rules the day out. Off by default.
/// </summary>
internal sealed class CascadeNeutralConfig
{
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = false;
	/// <summary>ET time from which the setup may trade (HH:mm): the first reading at or after it on a day nothing has confirmed.</summary>
	[JsonPropertyName("afterTimeEt")] public string AfterTimeEt { get; set; } = "12:00";
	[JsonPropertyName("call")] public CascadeSetupConfig Call { get; set; } = new() { Enabled = true, Structure = "ShortCallVertical", Anchor = CascadeSetupConfig.AnchorCallWallAtHigh, WidthSteps = 4, MinCredit = 0.30m };
	[JsonPropertyName("put")] public CascadeSetupConfig Put { get; set; } = new() { Enabled = true, Structure = "ShortPutVertical", Anchor = CascadeSetupConfig.AnchorPutWallAtLow, WidthSteps = 4, MinCredit = 0.30m };

	/// <summary>The enabled sides, by ledger side name.</summary>
	[JsonIgnore] public IEnumerable<(string Side, CascadeSetupConfig Trade)> EnabledSides => new[] { ("call", Call), ("put", Put) }.Where(x => x.Item2.Enabled);
}

/// <summary>
/// The one 0DTE trade a confirmed cascade setup opens. Unlike <see cref="OpenerStructuresConfig"/>, whose entries are DTE and delta
/// bands the enumerator searches and the scorer ranks, this names a single trade outright: a structure, the strike its first leg
/// sits at, and for a vertical the width. Every setup is off until its block enables it and names a structure.
/// </summary>
internal sealed class CascadeSetupConfig
{
	/// <summary>The structures a setup may open: single long options and two-leg verticals, all expiring today.</summary>
	internal static readonly IReadOnlyList<OpenStructureKind> Structures = new[] { OpenStructureKind.LongCall, OpenStructureKind.LongPut, OpenStructureKind.ShortCallVertical, OpenStructureKind.ShortPutVertical, OpenStructureKind.LongCallVertical, OpenStructureKind.LongPutVertical };
	internal const string AnchorAtm = "atm";
	internal const string AnchorCallWallAtHigh = "callWallAtHigh";
	internal const string AnchorPutWallAtLow = "putWallAtLow";
	/// <summary>The session's own extremes: the first listed strike at or above the high (calls) / at or below the low (puts).</summary>
	internal const string AnchorSessionHigh = "sessionHigh";
	internal const string AnchorSessionLow = "sessionLow";
	internal const string AnchorCallWall = "callWall";
	internal const string AnchorPutWall = "putWall";
	internal static readonly IReadOnlyList<string> Anchors = new[] { AnchorAtm, AnchorCallWallAtHigh, AnchorPutWallAtLow, AnchorCallWall, AnchorPutWall, AnchorSessionHigh, AnchorSessionLow };

	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = false;
	/// <summary>One of <see cref="Structures"/> by name: LongCall, LongPut, ShortCallVertical, ShortPutVertical, LongCallVertical, LongPutVertical.</summary>
	[JsonPropertyName("structure")] public string Structure { get; set; } = "";
	/// <summary>The strike of the first leg — the long option, a debit vertical's long leg, a credit vertical's short leg:
	/// <c>atm</c> (the first strike at or beyond spot: at or above for a call, at or below for a put), <c>callWallAtHigh</c> / <c>putWallAtLow</c>
	/// (the 0DTE call wall the session high ran into / the 0DTE put wall the session low ran into), <c>callWall</c> / <c>putWall</c> (the 0DTE
	/// call wall above spot / put wall below it), <c>sessionHigh</c> / <c>sessionLow</c> (the first strike at or above the session's high / at
	/// or below its low). A wall or session anchor takes a structure on its own side (calls for a call wall or the high, puts for a put wall or
	/// the low), and one that is not out of the money yields no trade.</summary>
	[JsonPropertyName("anchor")] public string Anchor { get; set; } = AnchorAtm;
	/// <summary>Shifts the anchor strike this many <c>indicators.strikeStep</c> steps further out of the money (up for a call, down for a put); negative shifts it toward the money.</summary>
	[JsonPropertyName("offsetSteps")] public int OffsetSteps { get; set; } = 0;
	/// <summary>A vertical's width in strike steps (2 = $10 wide on SPXW's $5 grid): its second leg sits this far further out of the money. Unused by a single option.</summary>
	[JsonPropertyName("widthSteps")] public int WidthSteps { get; set; } = 2;
	/// <summary>Credit verticals only: no trade when the spread's mid credit per share is below this.</summary>
	[JsonPropertyName("minCredit")] public decimal MinCredit { get; set; } = 0m;

	// Entry conditions on the confirming reading. A reading that fails one is not an entry: the setup stays open for a later reading of
	// the day that passes, so these narrow WHEN a setup trades, never which first confirmation counts. Each is off at its default.
	/// <summary>Minimum setup score (0–100) of the confirming reading; 0 = the confirmation threshold alone (opener.cascade's regime trigger, 65).</summary>
	[JsonPropertyName("minScore")] public int MinScore { get; set; } = 0;
	/// <summary>Also trade on a reading that did not confirm but LEANS this way — "NEUTRAL · LEAN BULL TRAP": the setup is the reading's
	/// leading one with at least this score, below the trigger or with a confirmation condition unmet. 0 = confirmed readings only. A lean
	/// entry is the setup's one entry of the day (a later confirmation does not trade again), and it is not a confirmation: the neutral
	/// setup still sees a day of leans as a day nothing confirmed.</summary>
	[JsonPropertyName("minLeanScore")] public int MinLeanScore { get; set; } = 0;
	/// <summary>VIX level band at the reading (index points, e.g. 20). Null = no bound.</summary>
	[JsonPropertyName("minVix")] public decimal? MinVix { get; set; }
	[JsonPropertyName("maxVix")] public decimal? MaxVix { get; set; }
	/// <summary>Band on VIX's change since the prior session's close, as a fraction (0.05 = up 5%, −0.03 = down 3%). Null = no bound. A
	/// reading with no intraday VIX fails a set bound.</summary>
	[JsonPropertyName("minVixChange")] public decimal? MinVixChange { get; set; }
	[JsonPropertyName("maxVixChange")] public decimal? MaxVixChange { get; set; }

	/// <summary>The configured structure, or null when <see cref="Structure"/> names none a setup may open.</summary>
	[JsonIgnore] public OpenStructureKind? Kind => Enum.TryParse<OpenStructureKind>(Structure, ignoreCase: true, out var kind) && Structures.Contains(kind) ? kind : null;
	/// <summary>"C" or "P": the option right every leg of <see cref="Kind"/> shares.</summary>
	[JsonIgnore] public string Right => Kind is OpenStructureKind.LongPut or OpenStructureKind.ShortPutVertical or OpenStructureKind.LongPutVertical ? "P" : "C";
	[JsonIgnore] public bool IsVertical => Kind is not (OpenStructureKind.LongCall or OpenStructureKind.LongPut);
	/// <summary>The first leg is sold (a credit vertical); otherwise it is bought.</summary>
	[JsonIgnore] public bool IsCredit => Kind is OpenStructureKind.ShortCallVertical or OpenStructureKind.ShortPutVertical;
	/// <summary>Null when <paramref name="reading"/> meets every entry condition; otherwise the first one it fails.</summary>
	/// <param name="score">The score of the setup being traded; the leading setup's when null.</param>
	public string? EntryConditionFailure(Analyze.CascadeReading reading, int? score = null)
	{
		var s = score ?? reading.LeadingSetup.Score;
		if (MinScore > 0 && s < MinScore) return $"score {s} < minScore {MinScore}";
		var vix = reading.Inputs.VixNow;
		if (MinVix is decimal lo && !(vix >= lo)) return vix is decimal v1 ? $"VIX {v1:F2} < minVix {lo:F2}" : "no intraday VIX for minVix";
		if (MaxVix is decimal hi && !(vix <= hi)) return vix is decimal v2 ? $"VIX {v2:F2} > maxVix {hi:F2}" : "no intraday VIX for maxVix";
		var change = reading.Inputs.VixChangeFromClosePct / 100m;
		if (MinVixChange is decimal clo && !(change >= clo)) return change is decimal c1 ? $"VIX change {c1:+0.0%;-0.0%} < minVixChange {clo:+0.0%;-0.0%}" : "no intraday VIX for minVixChange";
		if (MaxVixChange is decimal chi && !(change <= chi)) return change is decimal c2 ? $"VIX change {c2:+0.0%;-0.0%} > maxVixChange {chi:+0.0%;-0.0%}" : "no intraday VIX for maxVixChange";
		return null;
	}

	/// <summary><see cref="Anchor"/> in its canonical spelling, or null when it names no anchor.</summary>
	[JsonIgnore] public string? AnchorName => Anchors.FirstOrDefault(a => string.Equals(a, Anchor, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Layer-1 short-strike placement veto — see the property doc on <see cref="OpenerConfig.PlacementVeto"/>.</summary>
internal sealed class OpenerPlacementVetoConfig
{
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = false;

	/// <summary>"terrain" (default) vetoes by the ±window net-GEX sign at the short leg's expiry;
	/// "nearSpot" is the pre-registered placebo that vetoes by strike distance from spot alone.</summary>
	[JsonPropertyName("mode")] public string Mode { get; set; } = "terrain";

	/// <summary>Listed-strike neighbors summed on each side of the short strike when reading the net —
	/// smooths single-strike OI noise. 1 = strike ± one listed neighbor. Range [0, 5].</summary>
	[JsonPropertyName("windowStrikes")] public int WindowStrikes { get; set; } = 1;

	/// <summary>Veto when the ±window net dollar-gamma is below this (default 0 = any put-dominated window).
	/// Negative values tolerate mild put dominance; positive values demand call-dominated terrain.</summary>
	[JsonPropertyName("minWindowNetGex")] public decimal MinWindowNetGex { get; set; } = 0m;

	/// <summary>Placebo mode only: veto shorts within this fraction of spot (e.g. 0.005 = 0.5%). Calibrated
	/// after the terrain A-run so the placebo rejects a matched share of entries.</summary>
	[JsonPropertyName("nearSpotMaxDistancePct")] public decimal NearSpotMaxDistancePct { get; set; } = 0.005m;
}

/// <summary>Layer-3 VEX sizing scalar — see the property doc on <see cref="OpenerConfig.VexSizing"/>.</summary>
internal sealed class OpenerVexSizingConfig
{
	/// <summary>Scalar strength; 0 disables (scalar pinned to 1.0).</summary>
	[JsonPropertyName("weight")] public decimal Weight { get; set; } = 0m;

	/// <summary>Lower clamp on the qty multiplier. Range (0, 1].</summary>
	[JsonPropertyName("min")] public decimal Min { get; set; } = 0.75m;

	/// <summary>Upper clamp on the qty multiplier. Never overrides maxQtyPerProposal or the cash/risk caps.</summary>
	[JsonPropertyName("max")] public decimal Max { get; set; } = 1.25m;

	/// <summary>Qty multiplier for a proposal whose short-expiry net-VEX fraction is <paramref name="netVexFraction"/>
	/// and whose net vega sign is <paramref name="vegaSign"/> (+1 long vega / −1 short vega). Clamped to [Min, Max].</summary>
	public decimal Scalar(decimal netVexFraction, int vegaSign)
	{
		if (Weight <= 0m) return 1m;
		return Math.Clamp(1m + Weight * netVexFraction * vegaSign, Min, Max);
	}
}

/// <summary>Multiplicative-factor weights applied to the opener candidate score chain. Each field is
/// a dimensionless weight that controls how much one signal contributes to the final score; 0 disables
/// the signal cleanly. Defaults preserve the legacy per-weight defaults from the previous flat layout.</summary>
internal sealed class OpenerWeightsConfig
{
	/// <summary>Strength of the technical-bias adjustment on the per-structure score (the post-hoc tilt
	/// for bullish vs bearish setups). Combine with <see cref="BiasDrift"/> to also shift the scenario grid.</summary>
	[JsonPropertyName("directionalFit")] public decimal DirectionalFit { get; set; } = 0.5m;

	/// <summary>Shifts the scenario-grid center by <c>bias × biasDrift × sigma</c> when computing realized
	/// EV. Critical for long-premium structures whose negative raw EV can never be flipped positive by
	/// the sign-symmetric DirectionalFit factor. 0 disables; 1.0 shifts by a full sigma at extreme bias.</summary>
	[JsonPropertyName("biasDrift")] public decimal BiasDrift { get; set; } = 0m;

	/// <summary>Whipsaw-vol penalty on credit structures (ShortVertical / IronCondor / IronButterfly).
	/// Factor = <c>1 − weight × max(0, hv3/hv30 − 1.5)</c>. 0 disables; 0.5–1.0 penalizes meaningfully.</summary>
	[JsonPropertyName("whipsaw")] public decimal Whipsaw { get; set; } = 0m;

	/// <summary>Net dealer-gamma REGIME tilt (the volatility, not directional, half of the old GEX factor):
	/// <c>max(0.10, 1 + weight × clamp(NetGexFraction × volFitSign, −1, 1))</c>. Negative net gamma (put-gamma
	/// dominant, amplifying regime) favors long-vol/long-premium structures; positive net gamma (suppressive)
	/// favors short-vol. This is purely a structure-shape tilt — the DIRECTIONAL gravity pin that used to be
	/// blended in here now lives entirely in <see cref="GexBiasPull"/> (the magnet). 0 disables.</summary>
	[JsonPropertyName("gammaRegime")] public decimal GammaRegime { get; set; } = 0m;

	/// <summary>GEX gravity as a true MAGNET: shifts the scenario-grid center toward the gravity strike by
	/// <c>weight × clamp((gravity − spot) / expectedMove, −1, 1) × sigma</c>, exactly like <see cref="BiasDrift"/>
	/// does for the technical bias. This is the directional half of dealer-gamma positioning. Unlike a
	/// multiplicative factor — which can re-rank near-zero-base structures but can never flip a
	/// structurally-negative long-premium score positive (the sign-symmetric ApplyFactor caps a boost at "bring
	/// to zero", and beyond that produces a sign-flip artifact) — this moves the expected-price distribution
	/// itself, so a gravity below spot raises a long put's realized EV honestly and picks a sensible strike.
	/// 0 disables (live unchanged).</summary>
	[JsonPropertyName("gexBiasPull")] public decimal GexBiasPull { get; set; } = 0m;

	/// <summary>Max-pain as a true MAGNET — identical channel to <see cref="GexBiasPull"/> but pulling the
	/// scenario-grid center toward the max-pain strike instead of GEX gravity. Replaces the old multiplicative
	/// max-pain factor (removed: it was the same directional pin signal applied the strictly-worse way).
	/// 0 disables (live unchanged).</summary>
	[JsonPropertyName("maxPainBiasPull")] public decimal MaxPainBiasPull { get; set; } = 0m;

	[JsonPropertyName("statArb")] public decimal StatArb { get; set; } = 0.30m;

	/// <summary>Contrarian Fear & Greed regime overlay. Factor is <c>max(0.10, 1 + weight × ((50 − score) / 50) × directionalFit)</c>:
	/// extreme fear boosts bullish structures; extreme greed inverts. Neutral fits (calendars / condors)
	/// ignore the signal entirely. Default 0.15 caps the swing at ±15%.</summary>
	[JsonPropertyName("sentiment")] public decimal Sentiment { get; set; } = 0.15m;

	/// <summary>EM-vs-short-strike credit-trade safety factor. Ramps from −1 (≤0.5σ cushion) to +1
	/// (≥1.5σ cushion). Credit trades only.</summary>
	[JsonPropertyName("expectedMoveCredit")] public decimal ExpectedMoveCredit { get; set; } = 0.20m;

	/// <summary>Blend weight for the VIX term-structure regime signal on top of the daily-close technical
	/// bias. Layered between macroBias and intradayBias. Default 0 disables. Recommended 0.15–0.30.</summary>
	[JsonPropertyName("vixTermStructure")] public decimal VixTermStructure { get; set; } = 0m;

	/// <summary>Blend weight for the intraday tape signal. Final bias is
	/// <c>(1 − intradayTape) · macroBias + intradayTape · intradayBias</c>. 0DTE wants 0.5–0.8;
	/// swing wants 0.0–0.2.</summary>
	[JsonPropertyName("intradayTape")] public decimal IntradayTape { get; set; } = 0m;
}

/// <summary>DTE-aware curve for the intraday-tape blend weight. Linearly interpolates the effective
/// intraday weight from <see cref="WeightAt0Dte"/> at 0 DTE to <see cref="WeightAtFarDte"/> at
/// <see cref="FarDte"/> (and flat beyond). Disabled by default, in which case the consumer uses the
/// flat <see cref="OpenerWeightsConfig.IntradayTape"/> at every DTE (legacy behavior).</summary>
internal sealed class OpenerIntradayTapeDteCurveConfig
{
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = false;

	/// <summary>Effective intraday-tape blend weight at same-day (0 DTE) expiry. A 0DTE trade's
	/// directional read should come almost entirely from the live tape, so this defaults to 1.0
	/// (full intraday lean) when the curve is enabled.</summary>
	[JsonPropertyName("weightAt0Dte")] public decimal WeightAt0Dte { get; set; } = 1.0m;

	/// <summary>Effective intraday-tape blend weight at/beyond <see cref="FarDte"/>. A multi-day swing
	/// trade should lean on the macro bias, so this defaults to 0.0 (pure macro at the far end).</summary>
	[JsonPropertyName("weightAtFarDte")] public decimal WeightAtFarDte { get; set; } = 0.0m;

	/// <summary>DTE at/above which the weight is pinned to <see cref="WeightAtFarDte"/>. Between 0 and
	/// this the weight interpolates linearly. Default 21 (≈ one expiry cycle).</summary>
	[JsonPropertyName("farDte")] public int FarDte { get; set; } = 21;

	/// <summary>Effective intraday-tape blend weight for a candidate at <paramref name="dte"/> calendar
	/// days to its target expiry. When the curve is disabled this returns <paramref name="staticWeight"/>
	/// unchanged so the blend is bit-identical to the legacy flat-weight path.</summary>
	public decimal WeightForDte(int dte, decimal staticWeight)
	{
		if (!Enabled) return Math.Clamp(staticWeight, 0m, 1m);
		if (dte <= 0) return Math.Clamp(WeightAt0Dte, 0m, 1m);
		if (FarDte <= 0 || dte >= FarDte) return Math.Clamp(WeightAtFarDte, 0m, 1m);
		var t = (decimal)dte / FarDte;
		var w = WeightAt0Dte + (WeightAtFarDte - WeightAt0Dte) * t;
		return Math.Clamp(w, 0m, 1m);
	}
}

/// <summary>Directional-conviction gate for long-premium structures. The score is multiplied by a
/// factor that is 1.0 when the trade-aligned bias is at or above <see cref="Reference"/> (strong
/// conviction — keep the trade at full strength) and falls to <c>1 − Weight</c> as aligned conviction
/// goes to zero or turns against the trade (weak/contrary signal — de-rate the coin-flip). Disabled
/// when <see cref="Weight"/> = 0 (factor always 1.0).</summary>
internal sealed class OpenerLongConvictionGateConfig
{
	/// <summary>Penalty depth for a zero-conviction long. 0 disables the gate; 0.8 means a long with no
	/// directional edge is scored at 0.2× (and so rarely clears <c>minScoreToOpen</c>). Range [0, 1].</summary>
	[JsonPropertyName("weight")] public decimal Weight { get; set; } = 0m;

	/// <summary>Aligned-bias level at which a long is considered full-conviction (factor = 1.0). Below
	/// this the factor ramps linearly down to <c>1 − Weight</c>. Default 0.35.</summary>
	[JsonPropertyName("reference")] public decimal Reference { get; set; } = 0.35m;

	/// <summary>Multiplicative score factor for a long-premium candidate whose trade-aligned bias is
	/// <paramref name="alignedBias"/> (= bias × directionalFit; positive means the bias points the trade's
	/// way). 1.0 when disabled or at/above full conviction; floored at <c>1 − Weight</c>.</summary>
	public decimal Factor(decimal alignedBias)
	{
		if (Weight <= 0m || Reference <= 0m) return 1m;
		var conviction = Math.Clamp(alignedBias / Reference, 0m, 1m);
		return 1m - Weight * (1m - conviction);
	}
}

/// <summary>Common surface for an opener structure's config so the DTE horizon/band logic has a single
/// source of truth (see <see cref="OpenerStructuresConfig.All"/>). Each structure reports the DTE window(s)
/// it prices into — one range for single-expiry structures, two (short + long) for calendar/diagonal
/// families. Adding a structure means implementing this once, not editing three separate DTE if-chains.</summary>
internal interface IOpenerStructure
{
	bool Enabled { get; }
	IEnumerable<(int Min, int Max)> DteRanges();
}

/// <summary>A structure whose every candidate is built from one option type (all calls or all puts), so the
/// enumerator can be limited to one side. <see cref="Side"/> is <c>put</c>, <c>call</c> or <c>both</c>
/// (default; enumerate each and let scoring choose). Structures that need both types in one candidate
/// (iron condor/butterfly, gravity fly, double calendar/diagonal) do not implement it.</summary>
internal interface ISidedStructure
{
	string Side { get; }
}

/// <summary>Maps an <see cref="ISidedStructure.Side"/> value to the option types (<c>"C"</c>/<c>"P"</c>) to enumerate.</summary>
internal static class StructureSide
{
	public const string Put = "put";
	public const string Call = "call";
	public const string Both = "both";

	public static readonly string[] Values = { Put, Call, Both };

	public static bool IsValid(string side) => Values.Contains(side);

	/// <summary>True when <paramref name="side"/> enumerates option type <paramref name="callPut"/> ("C" or "P").</summary>
	public static bool Includes(string side, string callPut) => side == Both || side == (callPut == "P" ? Put : Call);

	/// <summary>The option types <paramref name="side"/> enumerates, calls first.</summary>
	public static string[] Types(string side) => new[] { "C", "P" }.Where(t => Includes(side, t)).ToArray();
}

internal sealed class OpenerStructuresConfig
{
	[JsonPropertyName("longCalendar")] public OpenerCalendarLikeConfig LongCalendar { get; set; } = new();
	[JsonPropertyName("doubleCalendar")] public OpenerDoubleCalendarConfig DoubleCalendar { get; set; } = new();
	[JsonPropertyName("longDiagonal")] public OpenerCalendarLikeConfig LongDiagonal { get; set; } = new();
	[JsonPropertyName("doubleDiagonal")] public OpenerDoubleDiagonalConfig DoubleDiagonal { get; set; } = new();
	[JsonPropertyName("ironButterfly")] public OpenerIronButterflyConfig IronButterfly { get; set; } = new();
	[JsonPropertyName("ironCondor")] public OpenerIronCondorConfig IronCondor { get; set; } = new();
	[JsonPropertyName("condor")] public OpenerCondorConfig Condor { get; set; } = new();
	[JsonPropertyName("shortVertical")] public OpenerShortVerticalConfig ShortVertical { get; set; } = new();
	[JsonPropertyName("longCallPut")] public OpenerLongCallPutConfig LongCallPut { get; set; } = new();
	[JsonPropertyName("longVertical")] public OpenerLongVerticalConfig LongVertical { get; set; } = new();
	[JsonPropertyName("diagonalVertical")] public OpenerDiagonalVerticalConfig DiagonalVertical { get; set; } = new();
	[JsonPropertyName("calendarVertical")] public OpenerCalendarVerticalConfig CalendarVertical { get; set; } = new();
	[JsonPropertyName("gravityFly")] public OpenerGravityFlyConfig GravityFly { get; set; } = new();

	/// <summary>Every structure config, in one place — the single registry the DTE-range helpers iterate so
	/// none of them carries its own per-structure list. Adding a structure = add its property here (and
	/// implement <see cref="IOpenerStructure"/> on the config).</summary>
	public IEnumerable<IOpenerStructure> All() => new IOpenerStructure[]
	{
		LongCalendar, DoubleCalendar, LongDiagonal, DoubleDiagonal, IronButterfly, IronCondor,
		Condor, ShortVertical, LongCallPut, LongVertical, DiagonalVertical, CalendarVertical, GravityFly
	};

	/// <summary>Every one-option-type structure with its JSON key, for validating <c>side</c> in one place.</summary>
	public IEnumerable<(string Key, ISidedStructure Structure)> Sided() => new (string, ISidedStructure)[]
	{
		("longCalendar", LongCalendar), ("longDiagonal", LongDiagonal), ("condor", Condor), ("shortVertical", ShortVertical),
		("longCallPut", LongCallPut), ("longVertical", LongVertical), ("diagonalVertical", DiagonalVertical), ("calendarVertical", CalendarVertical)
	};

	/// <summary>The DTE windows the enabled structures price into — one range per single-expiry structure,
	/// two (short + long) per calendar/diagonal. Drives both the live bootstrap probe / snapshot sweep and
	/// the backtest quote-store horizon so they can never disagree about which expiries a strategy needs.</summary>
	public IEnumerable<(int Min, int Max)> EnabledDteRanges() => All().Where(s => s.Enabled).SelectMany(s => s.DteRanges());

	/// <summary>Furthest DTE any ENABLED structure can reach — the max expiry horizon the opener will
	/// query. 0 means every enabled structure is same-day (0DTE). Used by the backtest quote store to skip
	/// parsing the longer-dated tail of each expiry file when the whole strategy is 0DTE.</summary>
	public int MaxDteAcrossEnabled() => EnabledDteRanges().Select(r => r.Max).DefaultIfEmpty(0).Max();

	/// <summary>Minimum delta across all enabled structures (defaults to 0.15m if none configured/enabled).</summary>
	public decimal MinDeltaAcrossEnabled()
	{
		var deltas = new List<decimal>();
		if (ShortVertical.Enabled) deltas.Add(ShortVertical.ShortDeltaMin);
		if (LongVertical.Enabled) deltas.Add(LongVertical.LongDeltaMin);
		if (IronCondor.Enabled) deltas.Add(IronCondor.ShortDeltaMin);
		if (Condor.Enabled) deltas.Add(Condor.ShortDeltaMin);
		if (LongCalendar.Enabled && LongCalendar.DeltaMax > 0m) deltas.Add(LongCalendar.DeltaMin);
		if (LongDiagonal.Enabled)
		{
			deltas.Add(LongDiagonal.ShortDeltaMin);
			if (LongDiagonal.DeltaMax > 0m) deltas.Add(LongDiagonal.DeltaMin);
		}
		if (DiagonalVertical.Enabled)
		{
			deltas.Add(DiagonalVertical.ShortDeltaMin);
			deltas.Add(DiagonalVertical.LongDeltaMin);
		}
		if (CalendarVertical.Enabled) deltas.Add(CalendarVertical.DeltaMin);
		if (LongCallPut.Enabled) deltas.Add(LongCallPut.DeltaMin);
		return deltas.Count > 0 ? deltas.Where(d => d > 0m && d < 1m).DefaultIfEmpty(0.15m).Min() : 0.15m;
	}

	/// <summary>Maximum width or wing steps across all enabled structures (defaults to 2 if none).</summary>
	public int MaxWingStepsAcrossEnabled()
	{
		var steps = new List<int>();
		if (ShortVertical.Enabled && ShortVertical.WidthSteps.Count > 0) steps.Add(ShortVertical.WidthSteps.Max());
		if (LongVertical.Enabled && LongVertical.WidthSteps.Count > 0) steps.Add(LongVertical.WidthSteps.Max());
		if (IronCondor.Enabled) steps.Add((IronCondor.WidthSteps.Count > 0 ? IronCondor.WidthSteps.Max() : 0) + (IronCondor.BodyWidthSteps.Count > 0 ? IronCondor.BodyWidthSteps.Max() : 0));
		if (Condor.Enabled) steps.Add((Condor.WidthSteps.Count > 0 ? Condor.WidthSteps.Max() : 0) + (Condor.BodyWidthSteps.Count > 0 ? Condor.BodyWidthSteps.Max() : 0));
		if (IronButterfly.Enabled && IronButterfly.WingSteps.Count > 0) steps.Add(IronButterfly.WingSteps.Max());
		if (GravityFly.Enabled && GravityFly.WingSteps.Count > 0) steps.Add(GravityFly.WingSteps.Max());
		if (DoubleCalendar.Enabled && DoubleCalendar.WidthSteps.Count > 0) steps.Add(DoubleCalendar.WidthSteps.Max());
		if (DoubleDiagonal.Enabled) steps.Add((DoubleDiagonal.WidthSteps.Count > 0 ? DoubleDiagonal.WidthSteps.Max() : 0) + (DoubleDiagonal.LongWingSteps.Count > 0 ? DoubleDiagonal.LongWingSteps.Max() : 0));
		if (DiagonalVertical.Enabled && DiagonalVertical.WidthSteps.Count > 0) steps.Add(DiagonalVertical.WidthSteps.Max());
		if (CalendarVertical.Enabled && CalendarVertical.WidthSteps.Count > 0) steps.Add(CalendarVertical.WidthSteps.Max());
		return steps.Count > 0 ? Math.Max(2, steps.Max()) : 2;
	}

	/// <summary>Computes the fraction of spot needed to expand the chain around spot for an expiry at
	/// <paramref name="timeYears"/> to ensure all candidate strikes and wings fit on the ladder.</summary>
	public decimal ComputeRequiredExpansionPct(decimal spot, OptionTime timeYears, decimal iv, decimal strikeStep, double riskFreeRate)
	{
		if (spot <= 0m) return 0.20m;
		var minDelta = MinDeltaAcrossEnabled();
		var maxWingSteps = MaxWingStepsAcrossEnabled();
		var effectiveIv = iv > 0.01m ? iv : 0.25m;
		var effectiveStep = strikeStep > 0m ? strikeStep : (spot >= 100m ? 5m : (spot >= 25m ? 1m : 0.5m));
		var effectiveTimeYears = timeYears.IsExpired ? MarketClock.CalendarYears(6.5 / 24.0 / 365.0) : timeYears;

		var putStrike = Pricing.OptionMath.DeltaToStrike(spot, effectiveTimeYears, riskFreeRate, effectiveIv, minDelta, "P");
		var callStrike = Pricing.OptionMath.DeltaToStrike(spot, effectiveTimeYears, riskFreeRate, effectiveIv, minDelta, "C");

		var wingDist = maxWingSteps * effectiveStep;
		var loStrike = Math.Max(0.01m, putStrike - wingDist);
		var hiStrike = callStrike + wingDist;

		var loPct = (spot - loStrike) / spot;
		var hiPct = (hiStrike - spot) / spot;
		var rawPct = Math.Max(loPct, hiPct);

		// Add 25% safety margin, with 5% floor and 80% ceiling
		var finalPct = rawPct * 1.25m;
		return Math.Max(0.05m, Math.Min(0.80m, finalPct));
	}
}

/// <summary>Diagonal-from-verticals: a near-dated SHORT vertical (credit) + a far-dated LONG vertical
/// (debit) on one side. The long-vertical's long leg sits in <see cref="LongDeltaMin"/>–<see cref="LongDeltaMax"/>
/// (the directional anchor); the short-vertical's short leg sits in <see cref="ShortDeltaMin"/>–<see cref="ShortDeltaMax"/>
/// (further OTM, theta financing). WidthSteps × strike step sizes the near short vertical; the far long
/// vertical's protective wing is pinned to the near vertical's protective wing so the far leg hedges the near
/// vertical's whole loss zone (a diagonal tent, not a zigzag with an unhedged downside cliff). Disabled by default.</summary>
internal sealed class OpenerDiagonalVerticalConfig : IOpenerStructure, ISidedStructure
{
	public IEnumerable<(int Min, int Max)> DteRanges() => new[] { (ShortDteMin, ShortDteMax), (LongDteMin, LongDteMax) };
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = false;
	[JsonPropertyName("shortDteMin")] public int ShortDteMin { get; set; } = 3;
	[JsonPropertyName("shortDteMax")] public int ShortDteMax { get; set; } = 10;
	[JsonPropertyName("longDteMin")] public int LongDteMin { get; set; } = 21;
	[JsonPropertyName("longDteMax")] public int LongDteMax { get; set; } = 45;
	[JsonPropertyName("longDeltaMin")] public decimal LongDeltaMin { get; set; } = 0.40m;
	[JsonPropertyName("longDeltaMax")] public decimal LongDeltaMax { get; set; } = 0.55m;
	[JsonPropertyName("shortDeltaMin")] public decimal ShortDeltaMin { get; set; } = 0.20m;
	[JsonPropertyName("shortDeltaMax")] public decimal ShortDeltaMax { get; set; } = 0.35m;
	[JsonPropertyName("widthSteps")] public List<int> WidthSteps { get; set; } = new() { 2, 4 };
	[JsonPropertyName("side")] public string Side { get; set; } = StructureSide.Both;
}

/// <summary>Calendar-from-verticals: a near-dated SHORT vertical (credit) + a far-dated LONG vertical
/// (debit) on one side that SHARE one anchor strike across both expiries (the calendar leg). The anchor
/// sits in <see cref="DeltaMin"/>–<see cref="DeltaMax"/> (typically near-ATM, where calendar theta/vega is
/// richest); each vertical's wing is <see cref="WidthSteps"/> × strike step further OTM, the same on both
/// expiries. Net = long calendar at the anchor capped by a short calendar at the wing. Disabled by default.</summary>
internal sealed class OpenerCalendarVerticalConfig : IOpenerStructure, ISidedStructure
{
	public IEnumerable<(int Min, int Max)> DteRanges() => new[] { (ShortDteMin, ShortDteMax), (LongDteMin, LongDteMax) };
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = false;
	[JsonPropertyName("shortDteMin")] public int ShortDteMin { get; set; } = 3;
	[JsonPropertyName("shortDteMax")] public int ShortDteMax { get; set; } = 10;
	[JsonPropertyName("longDteMin")] public int LongDteMin { get; set; } = 21;
	[JsonPropertyName("longDteMax")] public int LongDteMax { get; set; } = 45;
	[JsonPropertyName("deltaMin")] public decimal DeltaMin { get; set; } = 0.40m;
	[JsonPropertyName("deltaMax")] public decimal DeltaMax { get; set; } = 0.55m;
	[JsonPropertyName("widthSteps")] public List<int> WidthSteps { get; set; } = new() { 2, 4 };
	[JsonPropertyName("side")] public string Side { get; set; } = StructureSide.Both;
}

/// <summary>LongCalendar / LongDiagonal config. Strike placement: when <see cref="DeltaMax"/> > 0 strikes
/// are picked by delta band (the anchor / long-leg lands in <see cref="DeltaMin"/>–<see cref="DeltaMax"/>;
/// for a diagonal the near short leg is drawn from <see cref="ShortDeltaMin"/>–<see cref="ShortDeltaMax"/>,
/// further OTM — mirrors DiagonalVertical / CalendarVertical). NOTE: the short band is not the sole source —
/// <see cref="OpenerConfig.MaxTightGapStrikes"/> also emits shorts adjacent to the long anchor that bypass this
/// band (so with it > 0 the band is not a hard moneyness bound on the short; set it to 0 for a band-only short).
/// When DeltaMax is 0 (default) it falls back to the legacy ATM-centered strike grid (diagonal long leg one
/// strike off the short), preserving prior behavior.</summary>
internal sealed class OpenerCalendarLikeConfig : IOpenerStructure, ISidedStructure
{
	public IEnumerable<(int Min, int Max)> DteRanges() => new[] { (ShortDteMin, ShortDteMax), (LongDteMin, LongDteMax) };
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
	[JsonPropertyName("shortDteMin")] public int ShortDteMin { get; set; } = 3;
	[JsonPropertyName("shortDteMax")] public int ShortDteMax { get; set; } = 10;
	[JsonPropertyName("longDteMin")] public int LongDteMin { get; set; } = 21;
	[JsonPropertyName("longDteMax")] public int LongDteMax { get; set; } = 60;
	// Delta-band strike placement (0 = legacy ATM grid). Anchor = calendar's shared strike / diagonal's long leg.
	[JsonPropertyName("deltaMin")] public decimal DeltaMin { get; set; } = 0m;
	[JsonPropertyName("deltaMax")] public decimal DeltaMax { get; set; } = 0m;
	// Diagonal-only: the near short leg's delta band (further OTM than the long anchor). Defaults span if unset.
	[JsonPropertyName("shortDeltaMin")] public decimal ShortDeltaMin { get; set; } = 0.20m;
	[JsonPropertyName("shortDeltaMax")] public decimal ShortDeltaMax { get; set; } = 0.35m;

	/// <summary>Diagonal-only: permit inverted-strike (reverse) diagonals — short ITM-of-long, i.e. the
	/// strike gap sits on the loss side. Their max loss is priced (debit + gap) and they size accordingly,
	/// but the ITM American short carries early-assignment risk the backtest does not model ("Assignment /
	/// early exercise not modeled"), so backtested reverse-diagonal P&amp;L is structurally optimistic.
	/// Default false = covered-only (the scorer rejects any diagonal with a positive strike-side loss):
	/// the covered-only re-sweep beat inverted-allowed at every R/R exponent except 1.0, so exclusion
	/// costs no edge while removing the unmodeled risk. If re-enabled, pair with an assignment-aware
	/// simulator before trusting backtest results. Couples with <see cref="OpenerConfig.BalanceRrExponent"/>:
	/// covered-only with exponent 1.0 was the worst cell of the grid (PF 1.19 / 65% DD) — keep 0.0.</summary>
	[JsonPropertyName("allowInverted")] public bool AllowInverted { get; set; } = false;
	[JsonPropertyName("side")] public string Side { get; set; } = StructureSide.Both;
}

internal sealed class OpenerDoubleCalendarConfig : IOpenerStructure
{
	public IEnumerable<(int Min, int Max)> DteRanges() => new[] { (ShortDteMin, ShortDteMax), (LongDteMin, LongDteMax) };
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
	[JsonPropertyName("shortDteMin")] public int ShortDteMin { get; set; } = 3;
	[JsonPropertyName("shortDteMax")] public int ShortDteMax { get; set; } = 10;
	[JsonPropertyName("longDteMin")] public int LongDteMin { get; set; } = 21;
	[JsonPropertyName("longDteMax")] public int LongDteMax { get; set; } = 60;
	[JsonPropertyName("widthSteps")] public List<int> WidthSteps { get; set; } = new() { 2, 4 };
}

internal sealed class OpenerDoubleDiagonalConfig : IOpenerStructure
{
	public IEnumerable<(int Min, int Max)> DteRanges() => new[] { (ShortDteMin, ShortDteMax), (LongDteMin, LongDteMax) };
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
	[JsonPropertyName("shortDteMin")] public int ShortDteMin { get; set; } = 3;
	[JsonPropertyName("shortDteMax")] public int ShortDteMax { get; set; } = 10;
	[JsonPropertyName("longDteMin")] public int LongDteMin { get; set; } = 21;
	[JsonPropertyName("longDteMax")] public int LongDteMax { get; set; } = 60;
	[JsonPropertyName("widthSteps")] public List<int> WidthSteps { get; set; } = new() { 2, 4 };
	[JsonPropertyName("longWingSteps")] public List<int> LongWingSteps { get; set; } = new() { 1 };
}

internal sealed class OpenerIronButterflyConfig : IOpenerStructure
{
	public IEnumerable<(int Min, int Max)> DteRanges() => new[] { (DteMin, DteMax) };
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
	[JsonPropertyName("dteMin")] public int DteMin { get; set; } = 3;
	[JsonPropertyName("dteMax")] public int DteMax { get; set; } = 10;
	[JsonPropertyName("wingSteps")] public List<int> WingSteps { get; set; } = new() { 1, 2, 3, 4 };
}

/// <summary>Layer-4 pin-day fly pilot (campaign: gex_layers). An IronButterfly whose BODY is centered on
/// the expiry's GEX gravity strike (snapped to the listed ladder) instead of spot — only emitted when
/// gravity sits within maxGravityDistancePct of spot (the pin-day precondition; the concentration gate is
/// applied by the campaign's entry-time/score config, not here). Skeletons carry the IronButterfly
/// structure kind, so scoring/management are the stock multi-leg paths. Disabled by default.</summary>
internal sealed class OpenerGravityFlyConfig : IOpenerStructure
{
	public IEnumerable<(int Min, int Max)> DteRanges() => new[] { (DteMin, DteMax) };
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = false;
	[JsonPropertyName("dteMin")] public int DteMin { get; set; } = 0;
	[JsonPropertyName("dteMax")] public int DteMax { get; set; } = 0;
	[JsonPropertyName("wingSteps")] public List<int> WingSteps { get; set; } = new() { 2, 3, 4 };
	/// <summary>Max |gravity − spot| / spot for a fly to be emitted (pin precondition). Default 0.003.</summary>
	[JsonPropertyName("maxGravityDistancePct")] public decimal MaxGravityDistancePct { get; set; } = 0.003m;
}

internal sealed class OpenerIronCondorConfig : IOpenerStructure
{
	public IEnumerable<(int Min, int Max)> DteRanges() => new[] { (DteMin, DteMax) };
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
	[JsonPropertyName("dteMin")] public int DteMin { get; set; } = 3;
	[JsonPropertyName("dteMax")] public int DteMax { get; set; } = 10;
	[JsonPropertyName("widthSteps")] public List<int> WidthSteps { get; set; } = new() { 1, 2, 3, 4 };
	[JsonPropertyName("bodyWidthSteps")] public List<int> BodyWidthSteps { get; set; } = new() { 1, 2, 3, 4 };
	[JsonPropertyName("shortDeltaMin")] public decimal ShortDeltaMin { get; set; } = 0.15m;
	[JsonPropertyName("shortDeltaMax")] public decimal ShortDeltaMax { get; set; } = 0.35m;
}

/// <summary>Single-sided (all-put OR all-call) LONG condor: buy the two outer-wing strikes, sell the two
/// inner body strikes, a net DEBIT with a two-break-even payoff placed to ONE side of spot so all four legs
/// are OTM. The inner short nearest spot (the anchor) sits in the <c>shortDelta</c> band; the far inner
/// short is <c>bodyWidthSteps</c> listed strikes further from spot; each long wing is <c>widthSteps</c>
/// strikes outside its short. Puts below spot = bearish profit zone, calls above = bullish.
/// <see cref="Side"/> selects the leg type.</summary>
internal sealed class OpenerCondorConfig : IOpenerStructure, ISidedStructure
{
	public IEnumerable<(int Min, int Max)> DteRanges() => new[] { (DteMin, DteMax) };
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = false;
	[JsonPropertyName("dteMin")] public int DteMin { get; set; } = 3;
	[JsonPropertyName("dteMax")] public int DteMax { get; set; } = 10;
	[JsonPropertyName("widthSteps")] public List<int> WidthSteps { get; set; } = new() { 1, 2, 3, 4 };
	[JsonPropertyName("bodyWidthSteps")] public List<int> BodyWidthSteps { get; set; } = new() { 1, 2, 3, 4 };
	[JsonPropertyName("shortDeltaMin")] public decimal ShortDeltaMin { get; set; } = 0.15m;
	[JsonPropertyName("shortDeltaMax")] public decimal ShortDeltaMax { get; set; } = 0.35m;
	[JsonPropertyName("side")] public string Side { get; set; } = StructureSide.Both;
}

internal sealed class OpenerShortVerticalConfig : IOpenerStructure, ISidedStructure
{
	public IEnumerable<(int Min, int Max)> DteRanges() => new[] { (DteMin, DteMax) };
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
	[JsonPropertyName("dteMin")] public int DteMin { get; set; } = 3;
	[JsonPropertyName("dteMax")] public int DteMax { get; set; } = 10;
	[JsonPropertyName("widthSteps")] public List<int> WidthSteps { get; set; } = new() { 1, 2 };
	[JsonPropertyName("shortDeltaMin")] public decimal ShortDeltaMin { get; set; } = 0.15m;
	[JsonPropertyName("shortDeltaMax")] public decimal ShortDeltaMax { get; set; } = 0.30m;
	[JsonPropertyName("side")] public string Side { get; set; } = StructureSide.Both;
}

internal sealed class OpenerLongCallPutConfig : IOpenerStructure, ISidedStructure
{
	public IEnumerable<(int Min, int Max)> DteRanges() => new[] { (DteMin, DteMax) };
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;
	[JsonPropertyName("dteMin")] public int DteMin { get; set; } = 21;
	[JsonPropertyName("dteMax")] public int DteMax { get; set; } = 60;
	[JsonPropertyName("deltaMin")] public decimal DeltaMin { get; set; } = 0.30m;
	[JsonPropertyName("deltaMax")] public decimal DeltaMax { get; set; } = 0.60m;
	[JsonPropertyName("side")] public string Side { get; set; } = StructureSide.Both;
}

/// <summary>Long (debit) vertical: long leg near/ATM at <c>longDelta∈[longDeltaMin,longDeltaMax]</c>,
/// short leg <c>width</c> strikes further OTM. Defined-risk directional bet with capped upside and
/// capped downside — pays less than a naked long, gives up extreme tail upside, but has explicit
/// max-loss = debit-paid bounds. WidthSteps are in strike-grid increments (so width=2 with $5 step
/// SPX = $10 wide).</summary>
internal sealed class OpenerLongVerticalConfig : IOpenerStructure, ISidedStructure
{
	public IEnumerable<(int Min, int Max)> DteRanges() => new[] { (DteMin, DteMax) };
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = false;
	[JsonPropertyName("dteMin")] public int DteMin { get; set; } = 0;
	[JsonPropertyName("dteMax")] public int DteMax { get; set; } = 0;
	[JsonPropertyName("widthSteps")] public List<int> WidthSteps { get; set; } = new() { 2, 4, 8 };
	[JsonPropertyName("longDeltaMin")] public decimal LongDeltaMin { get; set; } = 0.30m;
	[JsonPropertyName("longDeltaMax")] public decimal LongDeltaMax { get; set; } = 0.55m;
	[JsonPropertyName("side")] public string Side { get; set; } = StructureSide.Both;
}

/// <summary>
/// Three-layer liquidity controls for the opener pipeline. The hard filter rejects candidates outright;
/// the score factor penalizes survivors on a continuous curve; the risk rules surface concerns in the
/// diagnostic regardless of score. Skipping the hard filter (set thresholds to extreme values) leaves
/// the score factor and rules in place.
/// </summary>
internal sealed class OpenerLiquidityConfig
{
	/// <summary>Reject any candidate whose worst leg has open interest strictly less than this. Default
	/// 5 contracts; below that, exits routinely walk multiple levels of the book. Set to 0 to disable
	/// the OI gate.</summary>
	[JsonPropertyName("minOpenInterest")] public long MinOpenInterest { get; set; } = 5;

	/// <summary>Reject any candidate whose worst leg's OI is below this fraction of the maximum OI
	/// among same-expiry near-spot strikes AND whose absolute OI is below
	/// <see cref="MinAbsoluteOpenInterest"/>. Catches "sub-grid" strikes — e.g., the $0.50 strikes on a
	/// chain whose far-dated expiries cluster volume on $1.00 strikes. Default 0.25 = 25%. The
	/// absolute escape hatch prevents the relative gate from over-rejecting decently-liquid strikes on
	/// meme-stock chains where one strike dwarfs all others. Set to 0 to disable the relative gate.</summary>
	[JsonPropertyName("minRelativeOpenInterest")] public decimal MinRelativeOpenInterest { get; set; } = 0.25m;

	/// <summary>Absolute open-interest floor for the relative-OI gate. A leg with OI (or volume) at or
	/// above this value passes the relative-OI check even if its share of nearby-strike liquidity is
	/// below <see cref="MinRelativeOpenInterest"/>. Default 100; 100+ contracts is plenty of liquidity
	/// in absolute terms regardless of how it compares to a max-OI neighbor — meme-stock chains
	/// regularly have one strike with 10k+ OI which makes every other active strike look "relatively
	/// thin" under the 25% relative gate. Set to a very high number to disable the escape hatch.</summary>
	[JsonPropertyName("minAbsoluteOpenInterest")] public long MinAbsoluteOpenInterest { get; set; } = 100;

	/// <summary>Hard reject: a leg's spread as a fraction of its extrinsic value (its mid out of the money —
	/// see <see cref="OptionMath.QuoteSpreadFraction"/>), ABOVE which the market is too wide to trust its mid as an achievable price — see <see cref="CandidateScorer.PassesFillSpreadGate"/>
	/// for the trade that motivated this (SPY's own 09:30:00 open quote, 15-19% of mid, wasn't torn/garbage
	/// data, it just hadn't settled yet). Only rejects when the leg ALSO clears
	/// <see cref="MinAbsFillSpreadDollars"/> — a cheap, thin, genuinely-wide-in-% far-OTM leg is normal and
	/// must not trip this. Default 0.12 (12%): a ~3x cushion over SPY's observed settled baseline
	/// (2.6-4.2%) while decisively catching the observed 15.4%/19.4% unsettled-open case. Distinct from,
	/// and much tighter than, <see cref="OpenerQuoteGuardConfig.MaxSpreadPctOfExtrinsic"/> (default 50%), which
	/// detects torn/garbage NBBO — a different, much rarer failure mode. 0 disables.</summary>
	[JsonPropertyName("maxFillSpreadPctOfExtrinsic")] public decimal MaxFillSpreadPctOfExtrinsic { get; set; } = 0.12m;

	/// <summary>Absolute-dollar floor paired with <see cref="MaxFillSpreadPctOfExtrinsic"/> (AND, not OR) — a
	/// leg only fails when its spread clears BOTH. Default $0.50: SPY's incident legs were $1.67-1.91
	/// wide, comfortably above this; a $0.20 option with a nickel-wide $0.05 market (25% of mid) stays
	/// well under it and is correctly left alone.</summary>
	[JsonPropertyName("minAbsFillSpreadDollars")] public decimal MinAbsFillSpreadDollars { get; set; } = 0.50m;

	/// <summary>Strength of the multiplicative liquidity factor on the score chain. The factor maps
	/// worst-leg spread + min-OI to a value in [0.30, 1.00]. Higher weight = sharper penalty for
	/// borderline-liquidity candidates among those that survived the hard filter. Default 0.50.</summary>
	[JsonPropertyName("weight")] public decimal Weight { get; set; } = 0.50m;
}

/// <summary>LIVE-only quote-integrity guards. A logged-off/degraded vendor feed can return quotes that are
/// stale (delayed by minutes) or torn (a bid and ask stitched from different moments, e.g. bid 10.36 / ask
/// 20.36). Either corrupts the mid the opener prices and the <c>--limit</c> it proposes. These guards detect
/// both and surface a loud warning; the backtest (clean historical NBBO) never runs them.</summary>
internal sealed class OpenerQuoteGuardConfig
{
	/// <summary>Master switch. Default true. False disables both the staleness and torn-NBBO checks.</summary>
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;

	/// <summary>Feed is flagged stale when even the FRESHEST two-sided quote in the fetched book is older than
	/// this many seconds vs wall-clock now — the signature of a lagging/logged-off session. Uses the freshest
	/// (not per-strike) age so an individually quiet strike doesn't false-trip. Only vendors that stamp a quote
	/// time (Schwab quoteTimeInLong) can be assessed; a vendor with no timestamp is reported as "unverifiable".
	/// Default 120s. 0 disables the staleness check.</summary>
	[JsonPropertyName("maxQuoteAgeSeconds")] public int MaxQuoteAgeSeconds { get; set; } = 120;

	/// <summary>A leg's two-sided quote is "torn" when its spread exceeds BOTH this fraction of its extrinsic value (its mid out of the
	/// money — see <see cref="OptionMath.QuoteSpreadFraction"/>) AND
	/// <see cref="MinAbsSpreadDollars"/> — the AND keeps genuinely cheap options (wide in % but pennies in
	/// absolute terms) from tripping it. A crossed quote (bid ≥ ask) is always torn regardless. Default 0.50
	/// (50%). 0 disables the wide-spread check (crossed is still caught).</summary>
	[JsonPropertyName("maxSpreadPctOfExtrinsic")] public decimal MaxSpreadPctOfExtrinsic { get; set; } = 0.50m;

	/// <summary>Absolute spread floor (dollars/share) for the torn-NBBO check; a leg trips only when its
	/// spread clears this AND <see cref="MaxSpreadPctOfExtrinsic"/>. Default $1.00.</summary>
	[JsonPropertyName("minAbsSpreadDollars")] public decimal MinAbsSpreadDollars { get; set; } = 1.00m;
}

/// <summary>Scheduled-catalyst gates: earnings and ex-dividend filtering. Defaults reject short-leg
/// structures whose short-leg expiry spans the next earnings date, and short call legs whose expiry
/// is after the next ex-dividend (early-assignment risk). Set <see cref="Enabled"/> to false to skip
/// all event-driven filtering entirely; the data is still surfaced in the risk diagnostic for
/// transparency.</summary>
internal sealed class OpenerEventsConfig
{
	/// <summary>Master switch. False bypasses both veto rules and the diagnostic rule. Default true.</summary>
	[JsonPropertyName("enabled")] public bool Enabled { get; set; } = true;

	/// <summary>Veto any short-leg structure whose target expiry falls within
	/// <c>[asOf, earningsDate + earningsBlackoutDaysAfter]</c>. Long-only structures (long call/put)
	/// are never vetoed — they typically benefit from earnings vol. Default 0 days = veto only when
	/// earnings ≤ expiry. Set to a positive value to also reject expiries the day after earnings
	/// (rarely useful: the position is already closed).</summary>
	[JsonPropertyName("earningsBlackoutDaysAfter")] public int EarningsBlackoutDaysAfter { get; set; } = 0;

	/// <summary>Veto any structure containing a short call leg whose expiry is on or after the next
	/// ex-dividend date. Early-exercise to capture the dividend is rational on ITM short calls; even
	/// near-the-money positions can get assigned over a meaningful div. Default true.</summary>
	[JsonPropertyName("rejectShortCallsThroughExDiv")] public bool RejectShortCallsThroughExDiv { get; set; } = true;

	/// <summary>Path to a JSON override file that supplements (and overrides) Yahoo-sourced events.
	/// Format: <c>{"AAPL":{"earnings":"2026-08-01","earningsTime":"AMC","exDividend":"2026-08-09","dividendAmount":0.24}}</c>.
	/// Useful when Yahoo's calendar lags, for non-US tickers, or for known events Yahoo misses. Relative
	/// paths resolve against the project root. Null disables the override. Default null.</summary>
	[JsonPropertyName("overrideFilePath")] public string? OverrideFilePath { get; set; } = null;

	/// <summary>Per-ticker annual dividend yield (e.g. 0.012 = 1.2%/yr) used to size a per-payment cash
	/// dividend for the Black-Scholes forward adjustment ONLY when a Yahoo/override ex-dividend date is
	/// known but its cash amount is not. Amount ≈ <c>spot × dividendYield / dividendFrequency</c>. 0
	/// disables the fallback (the leg prices with no dividend). Default 0.</summary>
	[JsonPropertyName("dividendYield")] public decimal DividendYield { get; set; } = 0m;

	/// <summary>Dividend payments per year, used with <see cref="DividendYield"/> to derive the
	/// per-payment cash amount. Default 4 (quarterly), the norm for liquid US optionable payers.</summary>
	[JsonPropertyName("dividendFrequency")] public int DividendFrequency { get; set; } = 4;
}

/// <summary>Realized-expectancy scoring: replaces the theoretical "hold to expiry" assumption with the managed exits
/// (take-profit / stop applied along the price path, <see cref="PathExitModel"/>) plus round-trip friction; the
/// theoretical numbers are preserved on the proposal so users can audit the gap.
/// These are the realized-EV parameters the candidate scorer prices against. The scorer receives only
/// <see cref="OpenerConfig"/>, so this is the load-time aggregation point: <see cref="Enabled"/> is the
/// only field read from JSON (the EV master switch); the exit thresholds and cost model are sourced from
/// their real homes — <c>rules.stopLoss.pctOfMaxLoss</c> and the top-level <c>execution</c> block — and
/// copied in by AIConfigLoader.PopulateRealizedEv at load. Marked
/// [JsonIgnore] here so they live in one canonical JSON home (not duplicated in the opener block).</summary>
internal sealed class OpenerRealizedExpectancyConfig
{
	/// <summary>Master switch. False bypasses the realized adjustment entirely and the scorer runs
	/// on theoretical EV. Populated from opener.realizedEvScoring at load. Default true.</summary>
	[JsonIgnore] public bool Enabled { get; set; } = true;

	/// <summary>Stop-loss as a fraction of theoretical max loss. Populated from rules.stopLoss.pctOfMaxLoss.</summary>
	[JsonIgnore] public decimal StopLossPctOfMaxLoss { get; set; } = 0.50m;

	/// <summary>Independent stop-loss as a fraction of theoretical max profit. Populated from
	/// rules.stopLoss.pctOfMaxProfit. 0 disables (default).</summary>
	[JsonIgnore] public decimal StopLossPctOfMaxProfit { get; set; } = 0m;

	/// <summary>Take-profit as a fraction of entry premium. Populated from rules.takeProfit.profitTargetPctOfPremium (0 when
	/// the rule is disabled or the target is unset).</summary>
	[JsonIgnore] public decimal TakeProfitPctOfPremium { get; set; } = 0m;

	/// <summary>Per-share friction per broker order (×RoundTrips for exit). Populated from execution.slippagePerSharePerOrder.</summary>
	[JsonIgnore] public decimal SlippagePerSharePerOrder { get; set; } = 0m;

	/// <summary>Bid/ask crossings the friction represents (2 = open+close). Populated from execution.roundTrips.</summary>
	[JsonIgnore] public int RoundTrips { get; set; } = 2;
}

/// <summary>Per-component configuration for the intraday tape signal derived from minute bars.
/// The overall blend weight lives in <see cref="OpenerConfig.IntradayTapeWeight"/>; this block
/// shapes how the intraday signal itself is computed from the underlying bar series.</summary>
internal sealed class OpenerIntradayTapeConfig
{
	/// <summary>Bar interval as Webull's chart-endpoint type code (<c>m1</c>, <c>m5</c>, <c>m15</c>,
	/// <c>m30</c>, <c>h1</c>, <c>d1</c>). Default <c>m1</c> for 0DTE-grade responsiveness; coarser
	/// intervals are useful for multi-day-horizon strategies.</summary>
	[JsonPropertyName("barIntervalCode")] public string BarIntervalCode { get; set; } = "m1";

	/// <summary>Lookback in minutes for the bar range request. Must span the prior trading session so
	/// the indicator can derive prev-close from its own bars (keeps the gap component on the same
	/// price scale as today's bars). 7200 = 5 calendar days, which always reaches back to the prior
	/// session even across weekends and short holiday breaks. Below ~4320 (3 days), Monday scans
	/// can't see Friday's close.</summary>
	[JsonPropertyName("lookbackMinutes")] public int LookbackMinutes { get; set; } = 7200;

	/// <summary>Minimum bars on today's session before the intraday signal is allowed to contribute.
	/// Below this threshold the indicator returns null and the bias collapses to macro-only.
	/// Default 5 maps to ~5 minutes after open on m1, where the opening range starts to stabilize.</summary>
	[JsonPropertyName("minBars")] public int MinBars { get; set; } = 5;

	[JsonPropertyName("gapWeight")] public decimal GapWeight { get; set; } = 1.0m;
	[JsonPropertyName("openToNowWeight")] public decimal OpenToNowWeight { get; set; } = 2.0m;
	[JsonPropertyName("vwapDeviationWeight")] public decimal VwapDeviationWeight { get; set; } = 1.0m;

	/// <summary>Include pre/post-market bars when fetching. Cash indexes (SPX, NDX) ignore this and
	/// return RTH only regardless; ETFs and single names honor it. Default false keeps the signal
	/// tightly scoped to the RTH session.</summary>
	[JsonPropertyName("includeExtended")] public bool IncludeExtended { get; set; } = false;
}
