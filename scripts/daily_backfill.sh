#!/usr/bin/env bash
# Daily ThetaData refresh of the canonical data stores:
#   0. wa ai history             -> data/... (daily closes + intraday tape) for SPY/SPXW, run FIRST
#   1. wa data backfill quotes   -> data/quotes.db (SQLite)            (minute NBBO, ±10% strike band — written directly)
#   2. wa data backfill ohlcv    -> data/quotes.db `ohlcv` table       (minute trade OHLCV, same band/DTE, own seals)
#   3. wa data backfill oi       -> data/oi/<TICKER>/<date>.jsonl      (EOD open interest + back-solved IV)
#   4. wa data verify            (SQL coverage + crossed-quote scan of quotes.db; no network)
#   5. wa data clock             -> data/clock/<TICKER>/            (close/09:45 calibration books, then refit the trading-time clock)
#
# Quotes are written straight into the canonical SQLite store (no CSV staging) — per-expiry DELETE+INSERT,
# WAL so the scraper/backtest can touch it concurrently; quote sealing lives in the DB `sealed` table. The
# OI store stays as data/oi/<TICKER>/<date>.jsonl with its own sealed.json.
#
# Tickers: SPY at 60 DTE (covers the longCalendar/diagonal longDteMax=60 long legs),
# SPXW at 0 DTE (quotes/ohlcv). The OI step is separately scoped (OI_TICKERS, bare names — OI is a
#   daily full-chain snapshot, not DTE-windowed, so per-ticker :DTE is meaningless there) and additionally
#   pulls SPX (legacy AM-settled root, untraded): on a standard-monthly (3rd Friday) expiry real open
#   interest splits across SPX and SPXW, and ComputeGex needs SPX's OI/IV too or it only sees half that
#   date's book; no minute-NBBO pull for SPX since nothing trades it.
# QQQ is OPT-IN (dropped from every default 2026-10-08: no live strategy trades it, and its 60-DTE quote+ohlcv
#   pull pushed the morning run past the open). Pull it on demand at 60 DTE — the QQQ.DC long leg is 30-45 DTE,
#   and a narrower :30 pull truncated it at exactly the long leg, crippling the QQQ backtest:
#     BACKFILL_TICKERS="QQQ:60" BACKFILL_OI_TICKERS="QQQ" BACKFILL_VERIFY="QQQ" BACKFILL_HISTORY_TICKERS="QQQ" bash daily_backfill.sh
#   No gap accrues while it is off: the pull floor is `wa data backfill`'s default --start and sealed data is
#   skipped, so the next run that names QQQ fills everything since its last pull.
# XSP is OPT-IN too (dropped from every default 2026-11-09: SPXW is the 0DTE data source). Its ohlcv rows were
#   deleted from the store; quotes and OI were kept and resume from their last pull when named:
#     BACKFILL_TICKERS="XSP:0" BACKFILL_OI_TICKERS="XSP" BACKFILL_VERIFY="XSP" BACKFILL_HISTORY_TICKERS="XSP" BACKFILL_STEPS="history,quotes,oi,verify" bash daily_backfill.sh
# ThetaData allows ONE session per account, so the pulls run STRICTLY
# SEQUENTIALLY — never in parallel — each with --concurrency 2 (the Value-tier request limit).
#
# Re-run safe & incremental: --quotes skips sealed (expired) expirations; --run (OI) skips sealed
# (settled, past) days via oi/<ticker>/sealed.json. Only the live frontier (new days / unsealed
# expirations) is re-pulled each run — no full-history re-pull. All date gates run on the ET clock
# (the trading calendar), not local time, so runs from any timezone behave identically: ThetaData
# finalizes a session at ~17:15 ET, so past 19:00 ET the pull captures ET-today; earlier it stops
# at ET-yesterday.
# Each pull also tees its own timestamped log to data/logs/backfill_*.log.
#
# Overrides (env): BACKFILL_END=YYYY-MM-DD (last day); BACKFILL_START=YYYY-MM-DD (extend the quotes+OI
# floor back for a one-time history fill — sealed data is still skipped); BACKFILL_TICKERS / BACKFILL_OI_TICKERS
# / BACKFILL_VERIFY / BACKFILL_HISTORY_TICKERS / BACKFILL_CLOCK_TICKERS (scope the roots). E.g. a one-off 4-year SPY fill (no 0DTE roots dragged in):
#   BACKFILL_START=2022-07-18 BACKFILL_TICKERS="SPY:60" BACKFILL_VERIFY="SPY" BACKFILL_HISTORY_TICKERS="SPY" bash daily_backfill.sh
#
# NOTE: re-pulling an unsealed expiration REPLACES its rows (staged, then promoted in one transaction),
# including any rows the Schwab scraper captured live that day — snapshot them first if needed
# (scripts/snapshot_schwab_day.py).
#
# Self-contained: install.sh publishes this script into the install dir alongside the wa executable, so it
# runs identically from there or from the repo's scripts/ dir. Nothing depends on the working directory —
# wa is resolved from this script's own location (else PATH), and the data store from WA_DATA_DIR
# (exported below).
#
# Data dir: the prod data folder (the LocalApplicationData dir Program.cs treats as the single source
# of truth: $XDG_DATA_HOME/WebullAnalytics/data on Linux, ~/Library/Application Support/... on macOS).
# Creds: set THETADATA_CREDENTIALS_FILE to override, else the pull reads creds.txt from that folder.
#
# Exit status: 0 if all three steps succeed, 1 if any failed (the others still run).

set -uo pipefail

# CLI flags (take precedence over the matching BACKFILL_* env vars):
#   --start YYYY-MM-DD      extend the quotes+OI pull floor back (one-off history fill)
#   --end YYYY-MM-DD        last day to pull
#   --tickers 'SPY:60 ...'  scope the quotes/ohlcv roots (per-ticker DTE)
#   --oi-tickers 'SPY ...'  scope the OI roots (bare names, no DTE — see the OI_TICKERS comment below for
#                           why). Default: the traded roots plus SPX, the untraded legacy monthly root
#                           whose OI/IV is needed to fix SPXW GEX on monthly expiries. GME is in the OI,
#                           history and clock defaults but not --tickers: a live GME position needs its daily
#                           data and trading-time clock current, not minute NBBO
#   --verify 'SPY ...'      scope the verify roots
#   --history-tickers 'SPY ...'   scope the `wa ai history` step roots
#   --clock-tickers 'SPY ...'     scope the `wa data clock` step roots (default SPXW SPY GME; other roots already in
#                                 the clock store, e.g. a one-off AAPL seed, are left alone)
#   --steps history,quotes,oi,verify   which steps to run (comma/space list; default all four). Kept
#                                       byte-identical to daily_backfill.ps1 -Steps.
CLI_START=""; CLI_END=""; CLI_TICKERS=""; CLI_OI_TICKERS=""; CLI_HISTORY=""; CLI_VERIFY=""; CLI_STEPS=""; CLI_CLOCK=""
while [ $# -gt 0 ]; do
  case "$1" in
    --start)           CLI_START="${2:?--start needs a date}"; shift 2 ;;
    --end)             CLI_END="${2:?--end needs a date}"; shift 2 ;;
    --tickers)         CLI_TICKERS="${2:?--tickers needs a value}"; shift 2 ;;
    --oi-tickers)      CLI_OI_TICKERS="${2:?--oi-tickers needs a value}"; shift 2 ;;
    --history-tickers) CLI_HISTORY="${2:?--history-tickers needs a value}"; shift 2 ;;
    --clock-tickers)   CLI_CLOCK="${2:?--clock-tickers needs a value}"; shift 2 ;;
    --steps)           CLI_STEPS="${2:?--steps needs a value}"; shift 2 ;;
    --verify)          CLI_VERIFY="${2:?--verify needs a value}"; shift 2 ;;
    -h|--help)         echo "usage: daily_backfill.sh [--start YYYY-MM-DD] [--end YYYY-MM-DD] [--tickers 'SPY:60 ...'] [--oi-tickers 'SPY ...'] [--history-tickers 'SPY ...'] [--clock-tickers 'SPY ...'] [--steps history,quotes,ohlcv,oi,verify,clock] [--verify 'SPY ...']"; exit 0 ;;
    *)                 echo "[daily_backfill] unknown argument: $1 (see --help)" >&2; exit 2 ;;
  esac
done

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

# Prod data folder (LocalApplicationData), matching Program.cs's BaseDir resolution.
# On WSL the wa executable is a WINDOWS process, so its LocalApplicationData is the Windows
# %LOCALAPPDATA% — from WSL that's /mnt/c/Users/<you>/AppData/Local/... — NOT the Linux XDG
# path. Detect WSL (uname reports Linux there) and scan /mnt/c/Users like resolve_data_dir().
if [ "$(uname)" = "Darwin" ]; then
  PROD_DATA="$HOME/Library/Application Support/WebullAnalytics/data"
elif grep -qi microsoft /proc/version 2>/dev/null; then
  PROD_DATA=""
  for d in /mnt/c/Users/*/AppData/Local/WebullAnalytics/data; do
    [ -d "$d" ] && PROD_DATA="$d" && break
  done
  [ -n "$PROD_DATA" ] || echo "[$(date '+%Y-%m-%d %H:%M:%S')] [WARN] no WebullAnalytics/data under /mnt/c/Users/*/AppData/Local — set WA_DATA_DIR"
else
  PROD_DATA="${XDG_DATA_HOME:-$HOME/.local/share}/WebullAnalytics/data"
fi

# Point wa at the canonical store explicitly (it honors WA_DATA_DIR ahead of its own LocalApplicationData lookup).
export WA_DATA_DIR="${WA_DATA_DIR:-$PROD_DATA}"

# Point ThetaData auth at creds.txt in the data folder unless THETADATA_CREDENTIALS_FILE overrides it.
if [ -z "${THETADATA_CREDENTIALS_FILE:-}" ]; then
  export THETADATA_CREDENTIALS_FILE="$WA_DATA_DIR/creds.txt"
  [ -f "$THETADATA_CREDENTIALS_FILE" ] || echo "[$(date '+%Y-%m-%d %H:%M:%S')] [WARN] creds not found at $THETADATA_CREDENTIALS_FILE"
fi

# Ticker sets are env-overridable so a one-off historical fill can be scoped to a single root (e.g. a
# 4-year SPY pull) without dragging the 0DTE index roots into a multi-year pull. Defaults = the daily set.
TICKERS="${CLI_TICKERS:-${BACKFILL_TICKERS:-SPXW:0 SPY:60}}"   # quotes + ohlcv (per-ticker DTE)
VERIFY="${CLI_VERIFY:-${BACKFILL_VERIFY:-SPXW SPY}}"                 # verify (bare names, no DTE)
# Clock roots are named explicitly: a bare `wa data clock` refreshes EVERY root in the clock store, which would
# keep re-seeding/refitting any root seeded once by hand (e.g. AAPL).
CLOCK_TICKERS="${CLI_CLOCK:-${BACKFILL_CLOCK_TICKERS:-SPXW SPY GME}}"    # clock (bare names, no DTE)
# OI is a daily-snapshot instrument (one full-chain capture/day, not a DTE-windowed pull like quotes/ohlcv):
# `wa data backfill oi` takes bare names and one global --dte across every ticker passed.
# SPX (legacy AM-settled root) is included but untraded: on a standard-monthly (3rd Friday) expiry real open
# interest splits across SPX and SPXW (see ParsingHelpers.AggregationRoots) — without SPX's OI backfilled
# too, GEX/max-pain/strike-ladder factors only ever see half that date's book. No minute-NBBO quotes/ohlcv
# pull for it — OI (+ the EOD-solved IV alongside it) is all ComputeGex needs.
OI_TICKERS="${CLI_OI_TICKERS:-${BACKFILL_OI_TICKERS:-SPXW SPY SPX GME}}"   # bare names, no DTE
CONC=2

# Resolve the wa executable — install.sh/.bat publish it alongside this script in the install dir
# (wa on Linux/macOS, wa.exe on Windows/WSL); fall back to PATH when run from the repo checkout.
if [ -x "$SCRIPT_DIR/wa" ]; then WA="$SCRIPT_DIR/wa"
elif [ -x "$SCRIPT_DIR/wa.exe" ]; then WA="$SCRIPT_DIR/wa.exe"
else WA="wa"; fi

# Which of the four steps to run (default all). Kept identical to daily_backfill.ps1 -Steps: a step runs
# iff it appears in STEPS. Commas or spaces both work. `has_step NAME` is the single guard both scripts mirror.
STEPS="${CLI_STEPS:-${BACKFILL_STEPS:-history,quotes,ohlcv,oi,verify,clock}}"
STEPS="${STEPS//,/ }"
has_step() { case " $STEPS " in *" $1 "*) return 0 ;; *) return 1 ;; esac; }

# Daily/close price + intraday-tape history refresh for the strategy tickers. Runs BEFORE the
# ThetaData pull so downstream stores have fresh underlying history to lean on. Scope roots with
# --history-tickers / BACKFILL_HISTORY_TICKERS; drop the step via --steps (omit 'history' from the list).
if has_step history; then
  HISTORY_TICKERS="${CLI_HISTORY:-${BACKFILL_HISTORY_TICKERS:-SPY SPXW GME}}"
else
  HISTORY_TICKERS=""
fi

# Stop at the last COMPLETE day, judged on the ET clock — sessions are ET-dated, so local time is
# irrelevant (an 8pm-Hawaii run is 2am ET: ET-yesterday IS the just-finished session). ThetaData
# finalizes a session's data at ~17:15 ET, so past 19:00 ET (comfortably beyond that) the pull may
# include ET-today; earlier it stops at ET-yesterday — their docs and our own error ("Current day
# requests must have a start time less than current time") show intraday same-day minute requests
# aren't reliable. On a Mon morning this resolves to Sun and the pull simply ends at the prior Fri.
# Override with --end / BACKFILL_END=YYYY-MM-DD.
# Resolved FRESH at each step's own invocation (see resolve_end/resolve_end_oi below), not once up
# front: history/quotes/ohlcv can run for hours, so a run started at 08:50 ET reaching the oi step at
# 10:15 ET must see 10:15's gate, not 08:50's — a stale snapshot silently pulled OI two days behind.
[ -n "$CLI_END" ] && BACKFILL_END="$CLI_END"
resolve_end() {
  if [ -n "${BACKFILL_END:-}" ]; then echo "$BACKFILL_END"; return; fi
  read -r now_today now_hour < <(TZ=America/New_York date '+%F %H')
  if [ "$now_hour" -ge 19 ]; then echo "$now_today"; else date -d "$now_today - 1 day" +%F; fi
}

# Historical backfill floor for the quotes + OI pulls. Unset => `wa data backfill`'s own default
# (2025-01-01), i.e. the daily frontier only — normal daily runs are unchanged. Set --start (or
# BACKFILL_START) to extend the pull back for a one-time history fill; sealed expirations/days are still
# skipped, so it only fetches the genuinely-missing older data. Does NOT affect the `wa ai history` step
# (that uses its own lookback). Example one-off SPY option fill scoped to SPY, skipping history:
#   bash daily_backfill.sh --start 2024-05-20 --tickers "SPY:60" --verify SPY --steps quotes,oi,verify
START_VALUE="${CLI_START:-${BACKFILL_START:-}}"
START_OPT=()
[ -n "$START_VALUE" ] && START_OPT=(--start "$START_VALUE")

ts() { date '+%Y-%m-%d %H:%M:%S'; }
rc=0

step() {  # "label" command args...
  local label=$1; shift
  echo "[$(ts)] $label"
  "$@"
  local ec=$?
  if [ "$ec" -ne 0 ]; then echo "[$(ts)] [FAIL] $label (exit $ec)"; rc=1; fi
}

# OI lags one session behind the evening gate: OCC publishes a session's open interest the NEXT
# morning (ET), and ThetaData's wildcard-expiration EOD/OI requests reject the current day outright
# ("Cannot fetch current-day data without specifying an expiration"). So ET-yesterday's OI is only
# safe to pull once that ET morning has passed (>= 08:00 ET); before that (e.g. a post-midnight-ET
# run) stop one day earlier — pulling it too soon would seal pre-publication OI. A session's OI
# lands on the run after its publication; quotes still capture ET-today on evening runs.
# Verified 2026-09-02: ThetaData's OI ingest batch lands 06:30:00-06:30:37 ET with zero variance
# across 10 sampled sessions (08-19..09-01) — 08:00 keeps ~90min of buffer past that batch.
resolve_end_oi() {
  if [ -n "${BACKFILL_END:-}" ]; then echo "$BACKFILL_END"; return; fi
  read -r now_today now_hour < <(TZ=America/New_York date '+%F %H')
  if [ "$now_hour" -ge 8 ]; then date -d "$now_today - 1 day" +%F; else date -d "$now_today - 2 days" +%F; fi
}

echo "[$(ts)] === daily data update: ai history ($HISTORY_TICKERS), quotes+ohlcv ${START_VALUE:+from $START_VALUE }through $(resolve_end) (as of now; re-resolved per step), oi through $(resolve_end_oi) (as of now; re-resolved per step), verify, clock ==="

for t in $HISTORY_TICKERS; do
  step "(1/6) ai history $t"                        "$WA" ai history "$t"
done
has_step quotes && step "(2/6) minute-NBBO quotes -> data/quotes.db"  "$WA" data backfill quotes --tickers "${TICKERS// /,}" --end "$(resolve_end)"       ${START_OPT[@]+"${START_OPT[@]}"} --concurrency "$CONC"
has_step ohlcv  && step "(3/6) minute trade OHLCV -> data/quotes.db"  "$WA" data backfill ohlcv  --tickers "${TICKERS// /,}" --end "$(resolve_end)"       ${START_OPT[@]+"${START_OPT[@]}"} --concurrency "$CONC"
has_step oi     && step "(4/6) EOD open interest -> data/oi"          "$WA" data backfill oi     --tickers "${OI_TICKERS// /,}" --end "$(resolve_end_oi)" ${START_OPT[@]+"${START_OPT[@]}"}
has_step verify && step "(5/6) quote-store coverage + integrity"      "$WA" data verify --roots "${VERIFY// /,}"
has_step clock  && step "(6/6) trading-time clock calibration"        "$WA" data clock $CLOCK_TICKERS

if [ "$rc" -eq 0 ]; then
  echo "[$(ts)] === ALL OK ==="
else
  echo "[$(ts)] === COMPLETED WITH FAILURES (see above) ==="
fi
exit "$rc"
