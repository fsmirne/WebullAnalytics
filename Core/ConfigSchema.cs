using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WebullAnalytics;

/// <summary>Finds the keys of a JSON config document that its target type never reads. System.Text.Json skips an
/// unknown key without a word, so a typo or a removed option leaves a config that looks set and does nothing.
/// The walk mirrors how the serializer binds (default options): an object key must be the <see cref="JsonPropertyNameAttribute"/>
/// name (else the C# name), matched case-sensitively, of a public settable property not marked <see cref="JsonIgnoreAttribute"/>.
/// It descends into nested config objects, list elements and dictionary values; dictionary keys, JSON-typed and
/// custom-converted values are free-form and not checked.</summary>
internal static class ConfigSchema
{
	/// <summary>The JSON paths (<c>$.opener.structures.foo</c>) of every key in <paramref name="node"/> that <paramref name="type"/> does not read.</summary>
	public static List<string> UnknownKeys(JsonNode? node, Type type)
	{
		var found = new List<string>();
		Walk(node, type, "$", found);
		return found;
	}

	/// <summary>Parses <paramref name="path"/> and checks it against <paramref name="type"/>. Returns null when the file is
	/// valid, else one message listing every unknown key (or the parse error); the caller names the file.</summary>
	public static string? CheckFile(string path, Type type)
	{
		JsonNode? node;
		try { node = JsonNode.Parse(File.ReadAllText(path)); }
		catch (JsonException ex) { return $"not valid JSON: {ex.Message}"; }
		var unknown = UnknownKeys(node, type);
		return unknown.Count == 0 ? null : $"unknown option{(unknown.Count == 1 ? "" : "s")} {string.Join(", ", unknown)}";
	}

	private static void Walk(JsonNode? node, Type type, string path, List<string> found)
	{
		type = Nullable.GetUnderlyingType(type) ?? type;
		if (IsFreeForm(type)) return;
		if (DictionaryValueType(type) is { } valueType)
		{
			if (node is JsonObject dict)
				foreach (var (key, value) in dict) Walk(value, valueType, $"{path}.{key}", found);
			return;
		}
		if (ElementType(type) is { } elementType)
		{
			if (node is JsonArray array)
				for (var i = 0; i < array.Count; i++) Walk(array[i], elementType, $"{path}[{i}]", found);
			return;
		}
		if (node is not JsonObject obj || !type.IsClass) return;
		var properties = Properties(type);
		foreach (var (key, value) in obj)
		{
			if (!properties.TryGetValue(key, out var property)) found.Add($"{path}.{key}");
			else if (property.GetCustomAttribute<JsonConverterAttribute>() == null) Walk(value, property.PropertyType, $"{path}.{key}", found);
		}
	}

	/// <summary>The properties the serializer binds on <paramref name="type"/>, by JSON name.</summary>
	private static Dictionary<string, PropertyInfo> Properties(Type type) => type
		.GetProperties(BindingFlags.Public | BindingFlags.Instance)
		.Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() == null && p.SetMethod is { IsPublic: true })
		.ToDictionary(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name, StringComparer.Ordinal);

	private static bool IsFreeForm(Type type) =>
		type == typeof(string) || type == typeof(object) || type == typeof(JsonElement) || typeof(JsonNode).IsAssignableFrom(type) || type.IsPrimitive || type.IsEnum || type.GetCustomAttribute<JsonConverterAttribute>() != null;

	private static Type? DictionaryValueType(Type type) => (GenericArgsOf(type, typeof(IDictionary<,>)) ?? GenericArgsOf(type, typeof(IReadOnlyDictionary<,>)))?[1];

	private static Type? ElementType(Type type) => type.IsArray ? type.GetElementType() : GenericArgsOf(type, typeof(IEnumerable<>))?[0];

	private static Type[]? GenericArgsOf(Type type, Type openInterface) =>
		(type.IsGenericType && type.GetGenericTypeDefinition() == openInterface ? type : type.GetInterfaces().FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == openInterface))?.GetGenericArguments();
}
