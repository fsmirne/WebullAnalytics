using System.Globalization;

namespace WebullAnalytics;

/// <summary>Single owner of the per-day vendor-chain CSV archive <c>data/iv/&lt;TICKER&gt;/&lt;ET date&gt;.csv</c>
/// (header <c>date,time,source,expiry,strike,right,bid,ask,iv,oi,spot,volume</c>): the per-strike vendor inputs —
/// bid/ask, vendor IV, OI, cumulative day volume — behind a live fetch, which exist nowhere on disk after the fact.
/// Writers: `analyze gex --dump`, the running-day `analyze gex --intraday` chain capture, every live `analyze cascade`
/// run (older files also hold the retired wa-scraper's per-minute captures); readers: the running-day --intraday heatmap's capture slices and its volume tape (per-bucket
/// Δvolume = the difference of consecutive captures' cumulative counts). Source-tagged so interleaved webull/schwab
/// rows land in one day file and join on (time, expiry, strike, right); null vendor fields dump as empty (a vendor
/// null is itself data); the time column is the actual ET fetch time, not a bar label. The volume column was added
/// 2026-08-18 — older files (and rows appended before a writer restart) carry 11 fields; readers must treat a
/// missing 12th field as volume-null, never as zero. Callers pre-filter the contracts to their own window — this
/// writer only drops symbols that fail to parse to the requested root.</summary>
internal static class IvDumpStore
{
	/// <summary>Appends one row per parseable contract, creating the day file (with header) on first write.
	/// Returns the number of rows written.</summary>
	internal static int Append(string ticker, string source, DateTime nowEt, decimal spot, IEnumerable<OptionContractQuote> contracts)
	{
		var sb = new System.Text.StringBuilder();
		var rows = 0;
		foreach (var q in contracts.OrderBy(c => c.ContractSymbol, StringComparer.Ordinal))
		{
			var parsed = ParsingHelpers.ParseOptionSymbol(q.ContractSymbol);
			if (parsed == null || !string.Equals(parsed.Root, ticker, StringComparison.OrdinalIgnoreCase)) continue;
			string D(decimal? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "";
			sb.Append(nowEt.ToString("yyyy-MM-dd,HH:mm:ss", CultureInfo.InvariantCulture)).Append(',').Append(source).Append(',')
				.Append(parsed.ExpiryDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(',')
				.Append(parsed.Strike.ToString(CultureInfo.InvariantCulture)).Append(',').Append(parsed.CallPut).Append(',')
				.Append(D(q.Bid)).Append(',').Append(D(q.Ask)).Append(',').Append(D(q.VendorImpliedVolatility ?? q.ImpliedVolatility)).Append(',')
				.Append(q.OpenInterest?.ToString(CultureInfo.InvariantCulture) ?? "").Append(',')
				.Append(spot.ToString(CultureInfo.InvariantCulture)).Append(',')
				.Append(q.Volume?.ToString(CultureInfo.InvariantCulture) ?? "").Append('\n');
			rows++;
		}
		if (rows == 0) return 0;
		var path = PathFor(ticker, nowEt);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		// The watch loop's cascade reads and `analyze gex` all append to the same day file.
		IO.SharedFileAppender.Append(path, sb.ToString(), headerIfNew: "date,time,source,expiry,strike,right,bid,ask,iv,oi,spot,volume\n");
		return rows;
	}

	/// <summary>Per-capture cumulative day volume for one ET date and source: capture time → (expiry, strike, right) → volume,
	/// keeping only rows <paramref name="include"/> accepts (by expiry and strike). Rows without a volume field (pre-2026-08-18
	/// layout) are skipped rather than read as zero. Empty when the day file does not exist.</summary>
	internal static SortedDictionary<TimeSpan, Dictionary<(DateTime Expiry, decimal Strike, string Right), long>> LoadVolumeSeries(string ticker, DateTime date, string source, Func<DateTime, decimal, bool> include)
	{
		var series = new SortedDictionary<TimeSpan, Dictionary<(DateTime, decimal, string), long>>();
		var path = PathFor(ticker, date);
		if (!File.Exists(path)) return series;
		foreach (var line in IO.SharedFileReader.ReadLines(path).Skip(1))
			AddVolumeRow(line, source, include, series);
		return series;
	}

	/// <summary>The day file's path for <paramref name="ticker"/> on <paramref name="date"/>.</summary>
	internal static string PathFor(string ticker, DateTime date) => Program.ResolvePath($"data/iv/{ticker}/{date:yyyy-MM-dd}.csv");

	/// <summary>Adds one CSV row's volume to <paramref name="series"/> when it is a <paramref name="source"/> row <paramref name="include"/> accepts and
	/// carries a volume. Anything else — the header, another vendor's row, a pre-volume row, a malformed line — is skipped.</summary>
	internal static void AddVolumeRow(string line, string source, Func<DateTime, decimal, bool> include, SortedDictionary<TimeSpan, Dictionary<(DateTime Expiry, decimal Strike, string Right), long>> series)
	{
		var f = line.Split(',');
		if (f.Length < 12 || !string.Equals(f[2], source, StringComparison.OrdinalIgnoreCase)) return;
		if (!TimeSpan.TryParseExact(f[1], @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var ts)) return;
		if (!DateTime.TryParseExact(f[3], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry)) return;
		if (!decimal.TryParse(f[4], NumberStyles.Any, CultureInfo.InvariantCulture, out var strike) || !include(expiry, strike)) return;
		if (!long.TryParse(f[11], NumberStyles.Integer, CultureInfo.InvariantCulture, out var volume)) return;
		if (!series.TryGetValue(ts, out var capture)) series[ts] = capture = new Dictionary<(DateTime, decimal, string), long>();
		capture[(expiry, strike, f[5])] = volume;
	}
}
