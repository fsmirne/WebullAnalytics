using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WebullAnalytics.AI;
using Xunit;

namespace WebullAnalytics.Tests.Core;

public class ConfigSchemaTests
{
	public sealed class Inner
	{
		[JsonPropertyName("width")] public int Width { get; set; }
	}

	public sealed class Root
	{
		[JsonPropertyName("enabled")] public bool Enabled { get; set; }
		[JsonPropertyName("inner")] public Inner Inner { get; set; } = new();
		[JsonPropertyName("items")] public List<Inner> Items { get; set; } = new();
		[JsonPropertyName("byName")] public Dictionary<string, Inner> ByName { get; set; } = new();
		[JsonPropertyName("tags")] public List<string> Tags { get; set; } = new();
		[JsonIgnore] public string Runtime { get; set; } = "";
		[JsonPropertyName("computed")] public int Computed => 1;
	}

	private static List<string> Unknown(string json) => ConfigSchema.UnknownKeys(JsonNode.Parse(json), typeof(Root));

	[Fact]
	public void ValidDocumentHasNoUnknownKeys() =>
		Assert.Empty(Unknown("""{ "enabled": true, "inner": { "width": 2 }, "items": [{ "width": 1 }], "byName": { "anything": { "width": 3 } }, "tags": ["a"] }"""));

	[Fact]
	public void ReportsUnknownKeysAtEveryDepthWithTheirPaths() =>
		Assert.Equal(new[] { "$.inner.widht", "$.items[1].extra", "$.byName.x.nope", "$.stale" },
			Unknown("""{ "inner": { "widht": 2 }, "items": [{ "width": 1 }, { "extra": 0 }], "byName": { "x": { "nope": 1 } }, "stale": false }"""));

	[Fact]
	public void KeysAreCaseSensitiveLikeTheSerializer() => Assert.Equal(new[] { "$.Enabled" }, Unknown("""{ "Enabled": true }"""));

	[Fact]
	public void IgnoredAndGetterOnlyPropertiesAreNotOptions() => Assert.Equal(new[] { "$.Runtime", "$.computed" }, Unknown("""{ "Runtime": "x", "computed": 2 }"""));

	[Fact]
	public void TheExampleAiConfigIsValid()
	{
		var path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "ai-config.example.json");
		var error = ConfigSchema.CheckFile(path, typeof(AIConfig));
		Assert.True(error == null, error);
	}

	[Fact]
	public void AnUnknownKeyInAnyLayerFailsTheMergedLoad()
	{
		var dir = Directory.CreateTempSubdirectory().FullName;
		try
		{
			var good = Path.Combine(dir, "ai-config.json");
			var bad = Path.Combine(dir, "ai-config.X.S.json");
			File.WriteAllText(good, """{ "opener": { "structures": { "condor": { "enabled": true } } } }""");
			File.WriteAllText(bad, """{ "opener": { "structures": { "diagonalVertical": { "enabled": false } } } }""");
			Assert.NotNull(AIConfigMerge.LoadMerged(good));
			Assert.Null(AIConfigMerge.LoadMerged(good, bad));
			Assert.Equal("unknown option $.opener.structures.diagonalVertical", ConfigSchema.CheckFile(bad, typeof(AIConfig)));
		}
		finally { Directory.Delete(dir, recursive: true); }
	}
}
