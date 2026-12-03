using WebullAnalytics.Analyze;
using Xunit;

namespace WebullAnalytics.Tests.Analyze;

/// <summary>--proposal FILE@DATE[#N] and --kind: which record of a proposal log a spec resolves to.</summary>
public class ProposalSnapshotSelectionTests : IDisposable
{
	private readonly string _path = Path.Combine(Path.GetTempPath(), $"ai-proposals.selection-test.{Guid.NewGuid():N}.jsonl");

	public void Dispose()
	{
		if (File.Exists(_path)) File.Delete(_path);
	}

	private static string Open(string ts, string mode, int rank, string symbol) => $"{{\"type\":\"open\",\"ts\":\"{ts}\",\"mode\":\"{mode}\",\"rank\":{rank},\"ticker\":\"SPY\",\"strategy\":\"DC2\",\"structure\":\"LongCall\",\"legs\":[{{\"action\":\"buy\",\"symbol\":\"{symbol}\",\"qty\":1}}]}}";

	private static string Management(string ts, string mode, string symbol) => $"{{\"type\":\"management\",\"ts\":\"{ts}\",\"mode\":\"{mode}\",\"rule\":\"TakeProfitRule\",\"ticker\":\"SPY\",\"strategy\":\"DC2\",\"proposal\":{{\"type\":\"close\",\"legs\":[{{\"action\":\"sell\",\"symbol\":\"{symbol}\",\"qty\":1}}]}}}}";

	private static string Tick(string ts) => $"{{\"type\":\"tick\",\"ts\":\"{ts}\",\"mode\":\"watch\"}}";

	private static string Autoexec(string ts) => $"{{\"type\":\"autoexec\",\"ts\":\"{ts}\",\"mode\":\"watch\",\"outcome\":\"placed\"}}";

	/// <summary>Two days. 12-02: one watch open. 12-03: a pre-market scan open, then the watch's opens/management interleaved with
	/// tick and autoexec records, an open stamped in UTC that is still 12-03 in ET, and a trailing line the watch is still writing.</summary>
	private void WriteLog()
	{
		File.WriteAllLines(_path,
		[
			Open("2026-12-02T09:31:00-05:00", "watch", 1, "SPY261218C00700000"),       // 1
			Tick("2026-12-02T09:31:00-05:00"),                                          // 2
			Open("2026-12-03T08:45:00-05:00", "scan", 1, "SPY261218C00701000"),        // 3
			Open("2026-12-03T09:30:39-05:00", "watch", 1, "SPY261218C00702000"),       // 4
			Autoexec("2026-12-03T09:30:39-05:00"),                                      // 5
			Tick("2026-12-03T09:30:39-05:00"),                                          // 6
			Management("2026-12-03T09:41:50-05:00", "watch", "SPY261218C00702000"),    // 7
			Open("2026-12-03T09:42:00-05:00", "watch", 1, "SPY261218C00703000"),       // 8
			Management("2026-12-03T11:00:00-05:00", "watch", "SPY261218C00703000"),    // 9
			Open("2026-12-04T01:00:00Z", "watch", 1, "SPY261218C00704000"),            // 10: 2026-12-03 20:00 ET
			"{\"type\":\"open\",\"ts\":\"2026-12-03T20:01:00-05:00\",\"legs\":[{\"act",   // 11: partial write
		]);
	}

	private int LineOf(string spec, string? kind = null)
	{
		var (snap, error) = ProposalSnapshot.TryLoad(spec, kind);
		Assert.True(snap != null, error);
		return snap!.LineNumber;
	}

	private string ErrorOf(string spec, string? kind = null)
	{
		var (snap, error) = ProposalSnapshot.TryLoad(spec, kind);
		Assert.Null(snap);
		return error!;
	}

	[Fact]
	public void DayOrdinalCountsOnlyThatEtDaysProposals()
	{
		WriteLog();
		Assert.Equal(3, LineOf($"{_path}@2026-12-03"));
		Assert.Equal(3, LineOf($"{_path}@2026-12-03#1"));
		Assert.Equal(4, LineOf($"{_path}@2026-12-03#2"));
		Assert.Equal(7, LineOf($"{_path}@2026-12-03#3"));
		Assert.Equal(10, LineOf($"{_path}@2026-12-03#-1"));
		Assert.Equal(1, LineOf($"{_path}@2026-12-02#-1"));
	}

	[Fact]
	public void KindFiltersBeforeCounting()
	{
		WriteLog();
		Assert.Equal(7, LineOf($"{_path}@2026-12-03", "management"));
		Assert.Equal(9, LineOf($"{_path}@2026-12-03#2", "management"));
		Assert.Equal(3, LineOf($"{_path}@2026-12-03", "scan"));
		Assert.Equal(4, LineOf($"{_path}@2026-12-03", "watch"));
		Assert.Equal(8, LineOf($"{_path}@2026-12-03#3", "OPEN"));
		Assert.Equal(9, LineOf(_path, "management"));
	}

	[Fact]
	public void BareFileAndLineKeepTheirMeaning()
	{
		WriteLog();
		Assert.Equal(10, LineOf(_path));
		Assert.Equal(4, LineOf($"{_path}:4"));
	}

	[Fact]
	public void SnapshotDescribesTheSelection()
	{
		WriteLog();
		var (snap, _) = ProposalSnapshot.TryLoad($"{_path}@2026-12-03#2", "management");
		Assert.Equal("management", snap!.Type);
		Assert.Equal("watch", snap.Mode);
		Assert.Null(snap.Rank);
		Assert.Contains("line 9", snap.Describe());
		Assert.Contains("(watch management)", snap.Describe());
		Assert.EndsWith("#2 of 2 management proposals on 2026-12-03", snap.Describe());

		var (open, _) = ProposalSnapshot.TryLoad($"{_path}@2026-12-03");
		Assert.Contains("(scan open rank 1), #1 of 6 proposals on 2026-12-03", open!.Describe());
	}

	[Fact]
	public void OutOfRangeAndMalformedSelectorsAreErrors()
	{
		WriteLog();
		Assert.Contains("#7 is out of range: 6 proposal(s) on 2026-12-03", ErrorOf($"{_path}@2026-12-03#7"));
		Assert.Contains("#-3 is out of range: 2 management proposal(s)", ErrorOf($"{_path}@2026-12-03#-3", "management"));
		Assert.Contains("no scan proposals on 2026-12-02", ErrorOf($"{_path}@2026-12-02", "scan"));
		Assert.Contains("is not DATE[#N]", ErrorOf($"{_path}@2026-12-03#0"));
		Assert.Contains("is not DATE[#N]", ErrorOf($"{_path}@12-03"));
	}

	[Fact]
	public void ParseDaySelectorAcceptsTodayAndSignedOrdinals()
	{
		Assert.Equal((new DateTime(2026, 12, 3), 1), ProposalSnapshot.ParseDaySelector("2026-12-03"));
		Assert.Equal((new DateTime(2026, 12, 3), -1), ProposalSnapshot.ParseDaySelector("2026-12-03#-1"));
		Assert.Equal(MarketTime.TodayEt(), ProposalSnapshot.ParseDaySelector("today#4")!.Value.Day);
		Assert.Null(ProposalSnapshot.ParseDaySelector("2026-12-03#x"));
	}

	[Theory]
	[InlineData("SPY.DC2", null, null)]
	[InlineData("SPY.DC2@today", "scan", null)]
	[InlineData("SPY.DC2", "management", null)]
	[InlineData(null, "scan", "--kind needs --proposal")]
	[InlineData("SPY.DC2@today", "placed", "--kind: must be open|management|watch|scan, got 'placed'")]
	[InlineData("SPY.DC2:15355", "watch", "--kind doesn't apply to FILE:LINE, which names one record")]
	public void ValidateKind(string? proposal, string? kind, string? expected) => Assert.Equal(expected, ProposalSnapshot.ValidateKind(proposal, kind));
}
