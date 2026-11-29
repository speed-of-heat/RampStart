using System.Text.Json;
using System.Text.Json.Serialization;

namespace RampStart.Core.Config;

/// <summary>
/// Reads objects whose concrete class is chosen by a "type" property that may appear anywhere
/// in the object (System.Text.Json's built-in polymorphism in .NET 8 requires it to be first,
/// which is an easy mistake in a hand-edited file).
/// </summary>
public sealed class PolymorphicConverter<TBase>(Func<IReadOnlyDictionary<string, Type>> types, string kind)
    : JsonConverter<TBase> where TBase : class
{
    public override TBase? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return null;
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException($"Expected an object for {kind}.");

        string? typeName = null;
        foreach (var p in root.EnumerateObject())
        {
            if (string.Equals(p.Name, "type", StringComparison.OrdinalIgnoreCase))
            {
                typeName = p.Value.GetString();
                break;
            }
        }
        if (string.IsNullOrWhiteSpace(typeName))
            throw new JsonException($"A {kind} is missing its \"type\" property.");

        var map = types();
        if (!map.TryGetValue(typeName, out var concrete))
            throw new JsonException(
                $"Unknown {kind} type \"{typeName}\". Known types: {string.Join(", ", map.Keys.Order())}.");

        return (TBase?)root.Deserialize(concrete, options);
    }

    public override void Write(Utf8JsonWriter writer, TBase value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value, value.GetType(), options);
}
