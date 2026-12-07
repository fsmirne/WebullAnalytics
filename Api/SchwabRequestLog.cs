using System.Text.Json;

namespace WebullAnalytics.Api;

/// <summary>One line per Schwab chains attempt, retries included, in a daily file every process appends to (data/logs/schwab-requests-yyyyMMdd.jsonl):
/// when it was sent (ET, after its rate-gate wait), which process sent it, the request, the gate wait, the HTTP status or transport error, and the latency.
/// Schwab's chains 429s carry no limit or Retry-After, and the gate file keeps only its last reservation, so without this there is no telling whether a
/// 429 follows a burst of our own requests (the watches' minute-boundary ticks since 9c4fb60) or arrives at random (2026-12-07: three in 47 s across the
/// SPXW and SPY watches, after about three a week in November).</summary>
internal static class SchwabRequestLog
{
	private static readonly string Process = $"{Environment.ProcessId} {string.Join(' ', Environment.GetCommandLineArgs().Skip(1).Take(3))}";

	/// <summary>Records one attempt. <paramref name="status"/> is the HTTP status code, or null for a transport error (<paramref name="error"/>). Never throws: the log is diagnostic and must not fail a fetch.</summary>
	internal static void Record(DateTime sentUtc, string label, int attempt, TimeSpan gateWait, int? status, TimeSpan latency, string? error = null)
	{
		try
		{
			var sentEt = MarketTime.UtcToEt(sentUtc);
			var line = JsonSerializer.Serialize(new { ts = sentEt.ToString("yyyy-MM-ddTHH:mm:ss.fff"), proc = Process, label, attempt, gateMs = (int)gateWait.TotalMilliseconds, status, ms = (int)latency.TotalMilliseconds, error });
			var path = Program.ResolvePath($"data/logs/schwab-requests-{sentEt:yyyyMMdd}.jsonl");
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			IO.SharedFileAppender.AppendLine(path, line);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
		}
	}
}
