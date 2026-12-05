using System.Text.Json;
using System.Text.Json.Nodes;

namespace WebullAnalytics.AI;

/// <summary>
/// Layered ai-config loading: base <c>ai-config.json</c> plus optional ticker-scoped overrides
/// at <c>ai-config.<TICKER>.json</c>. The override file is merged on top of the base via a
/// deep merge — JSON objects merge key-by-key (recursively); arrays and scalar leaves are
/// replaced wholesale by the override. This matches user expectations for tuning knobs
/// (override the value, don't accumulate) while still letting the base provide structure.
///
/// Either file alone is a valid config — when only one exists, that file is the config. When
/// both exist, the override wins on every overlapping key. Returns null with a stderr message
/// if no file exists, or any is unparseable or carries an unknown option.
/// </summary>
internal static class AIConfigMerge
{
	/// <summary>Folds an ordered list of config layers (base → ticker → strategy), deep-merging each
	/// onto the accumulated result so the last (most specific) layer wins. Null/non-existent paths are
	/// skipped. Each layer is checked on its own before merging (<see cref="ConfigSchema"/>): a layer that is
	/// not valid JSON or carries a key <see cref="AIConfig"/> does not read fails the whole load, naming the
	/// file and key, rather than running without it. Returns null on that, or when none of the layers exist.</summary>
	public static AIConfig? LoadMerged(params string?[] paths)
	{
		JsonNode? acc = null;
		foreach (var path in paths)
		{
			if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) continue;
			if (ConfigSchema.CheckFile(path, typeof(AIConfig)) is { } error) { Console.Error.WriteLine($"Error: {path}: {error}"); return null; }
			acc = DeepMerge(acc, JsonNode.Parse(File.ReadAllText(path)));
		}
		if (acc == null) return null;
		try
		{
			return JsonSerializer.Deserialize<AIConfig>(acc.ToJsonString());
		}
		catch (JsonException ex)
		{
			Console.Error.WriteLine($"Error: failed to deserialize merged ai-config: {ex.Message}");
			return null;
		}
	}

	/// <summary>Recursively merges <paramref name="overrideNode"/> onto <paramref name="baseNode"/>.
	/// Object-vs-object: union keys, recursing on overlaps. Anything else: override replaces base.</summary>
	internal static JsonNode? DeepMerge(JsonNode? baseNode, JsonNode? overrideNode)
	{
		if (overrideNode == null) return baseNode?.DeepClone();
		if (baseNode == null) return overrideNode.DeepClone();

		if (baseNode is JsonObject baseObj && overrideNode is JsonObject overrideObj)
		{
			var merged = new JsonObject();
			foreach (var kvp in baseObj)
				merged[kvp.Key] = kvp.Value?.DeepClone();
			foreach (var kvp in overrideObj)
			{
				if (merged.TryGetPropertyValue(kvp.Key, out var existing))
				{
					merged.Remove(kvp.Key);
					merged[kvp.Key] = DeepMerge(existing, kvp.Value);
				}
				else
				{
					merged[kvp.Key] = kvp.Value?.DeepClone();
				}
			}
			return merged;
		}

		// Arrays and scalars: the override replaces the base outright. (Merging arrays is rarely
		// what the user means for tuning knobs — e.g. "tickers", "structures.ironCondor.widthSteps".)
		return overrideNode.DeepClone();
	}
}
