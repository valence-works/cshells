using System.Text.Json;
using System.Text.Json.Serialization;

namespace CShells.Configuration;

/// <summary>
/// JSON converter for <see cref="List{FeatureEntry}"/> that handles both array and object-map feature collections.
/// </summary>
public class FeatureEntryListJsonConverter : JsonConverter<List<FeatureEntry>>
{
    private static readonly FeatureEntryJsonConverter ItemConverter = new();

    /// <inheritdoc/>
    public override List<FeatureEntry> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.StartArray => ReadArray(ref reader, options),
            JsonTokenType.StartObject => ReadObjectMap(ref reader),
            _ => throw new JsonException($"Expected array or object for Features, but found {reader.TokenType}")
        };
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, List<FeatureEntry> value, JsonSerializerOptions options)
    {
        // Prefer object-map output; duplicate names would lose data so we reject instead
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in value)
        {
            if (!names.Add(entry.Name))
            {
                throw new JsonException(
                    $"Cannot serialize Features: duplicate configured feature name '{entry.Name}'.");
            }
        }

        writer.WriteStartObject();

        foreach (var entry in value)
        {
            writer.WritePropertyName(entry.Name);

            if (!entry.IsEnabled)
            {
                writer.WriteBooleanValue(false);
            }
            else if (entry.ResetsSettings && entry.Settings.Count > 0)
            {
                throw new JsonException(
                    $"Cannot serialize feature '{entry.Name}' with both reset semantics and explicit settings.");
            }
            else if (entry.ResetsSettings && entry.Settings.Count == 0)
            {
                writer.WriteBooleanValue(true);
            }
            else
            {
                writer.WriteStartObject();

                foreach (var (key, settingValue) in entry.Settings)
                {
                    writer.WritePropertyName(key);
                    JsonSerializer.Serialize(writer, settingValue, options);
                }

                writer.WriteEndObject();
            }
        }

        writer.WriteEndObject();
    }

    private static List<FeatureEntry> ReadArray(ref Utf8JsonReader reader, JsonSerializerOptions options)
    {
        var entries = new List<FeatureEntry>();

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
                break;

            var entry = ItemConverter.Read(ref reader, typeof(FeatureEntry), options);
            entries.Add(entry);
        }

        return entries;
    }

    private static List<FeatureEntry> ReadObjectMap(ref Utf8JsonReader reader)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        var entries = new List<FeatureEntry>();

        foreach (var property in root.EnumerateObject())
        {
            var featureName = property.Name.Trim();

            if (string.IsNullOrWhiteSpace(featureName))
            {
                throw new JsonException(
                    "Feature name in object-map syntax must not be empty or whitespace.");
            }

            if (property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                entries.Add(property.Value.GetBoolean()
                    ? FeatureEntry.EnableDefaults(featureName)
                    : FeatureEntry.Disabled(featureName));
                continue;
            }

            if (property.Value.ValueKind == JsonValueKind.String)
            {
                var value = property.Value.GetString();
                if (bool.TryParse(value, out var enabled))
                {
                    entries.Add(enabled
                        ? FeatureEntry.EnableDefaults(featureName)
                        : FeatureEntry.Disabled(featureName));
                    continue;
                }
            }

            if (property.Value.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException(
                    $"Feature '{featureName}' in object-map syntax must be true, false, string 'true'/'false', or an object, but found {property.Value.ValueKind}.");
            }

            var entry = new FeatureEntry { Name = featureName };

            foreach (var setting in property.Value.EnumerateObject())
            {
                entry.Settings[setting.Name] = CloneJsonElement(setting.Value);
            }

            entries.Add(entry);
        }

        return entries;
    }

    internal static object? CloneJsonElement(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number when element.GetRawText() == "-0" => element.Clone(),
            JsonValueKind.Number when element.TryGetInt32(out var intValue) => intValue,
            JsonValueKind.Number when element.TryGetInt64(out var longValue) => longValue,
            // Preserve the existing CLR representation only when writing it back
            // reproduces the authored number. This also handles exponents outside Double.
            JsonValueKind.Number when element.TryGetDouble(out var number) && double.IsFinite(number)
                && JsonSerializer.Serialize(number) == element.GetRawText() => number,
            JsonValueKind.Number => element.Clone(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            _ => element.Clone()
        };
}
