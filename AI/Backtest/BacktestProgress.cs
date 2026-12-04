using Spectre.Console;
using WebullAnalytics.Utils;

namespace WebullAnalytics.AI.Backtest;

/// <summary>Runs a backtest under an inline progress bar (one tick per trading day).</summary>
internal static class BacktestProgress
{
	/// <summary>Runs <paramref name="runner"/> over [<paramref name="since"/>, <paramref name="until"/>] under a progress bar labelled
	/// <paramref name="label"/> (markup), one tick per trading day.</summary>
	public static Task<BacktestResult> RunAsync(BacktestRunner runner, string label, DateTime since, DateTime until, CancellationToken cancellation) =>
		RunAsync(label, onStep => runner.RunAsync(since, until, cancellation, onStep));

	/// <summary>Runs <paramref name="work"/> under a progress bar labelled <paramref name="label"/> (markup); the work reports progress through
	/// the callback it is handed (steps done, total steps, the day being worked). Runners warn per position-day about quote-store gaps from
	/// deep inside their day loop; those writes would land mid-repaint and shred the bar, so everything but the bar is buffered and replays
	/// once the bar has cleared.</summary>
	public static async Task<T> RunAsync<T>(string label, Func<Action<int, int, DateTime>, Task<T>> work)
	{
		T result = default!;
		using (var deferral = ConsoleDeferral.Begin())
		{
			await deferral.Live.Progress()
				.AutoClear(true)
				.HideCompleted(true)
				.Columns(new SpinnerColumn(), new TaskDescriptionColumn(), new ProgressBarColumn(), new PercentageColumn(), new ElapsedTimeColumn())
				.StartAsync(async ctx =>
				{
					var task = ctx.AddTask(label);
					result = await work((done, total, day) =>
					{
						task.MaxValue = total;
						task.Value = done;
						task.Description = $"{label} [grey]{day:yyyy-MM-dd}[/]";
					});
				});
		}
		return result;
	}
}
