using System.Text.Json;
using System.Text.Json.Serialization;

namespace CShells.Configuration;

/// <summary>
/// JSON converter for <see cref="FeatureEntry"/> that supports legacy array item formats.
/// </summary>
/// <remarks>
/// <para>
/// This converter supports legacy feature arrays where each element can be either:
/// </para>
/// <list type="bullet">
///   <item><description>A simple string: <c>"FeatureName"</c></description></item>
///   <item><description>An object with <c>Name</c> and direct settings: <c>{ "Name": "FeatureName", "Setting1": "Value1" }</c></description></item>
/// </list>
/// <para>
/// In the object format, all properties except <c>Name</c> are treated as feature settings.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// {
///   "Features": [
///     "Core",
///     { "Name": "FraudDetection", "Threshold": 0.85, "MaxTransactionAmount": 5000 },
///     "EmailNotification"
///   ]
/// }
/// </code>
/// </example>
public class FeatureEntryJsonConverter : JsonConverter<FeatureEntry>
{
    private const string NameProperty = "Name";

    /// <inheritdoc/>
    public override FeatureEntry Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.String => ReadFromString(ref reader),
            JsonTokenType.StartObject => ReadFromObject(ref reader),
            _ => throw new JsonException($"Feature entry must be a string or object, but found {reader.TokenType}")
        };
    }

    /// <inheritdoc/>
    public override void Write(Utf8JsonWriter writer, FeatureEntry value, JsonSerializerOptions options)
    {
        if (value.Settings.Count == 0)
        {
            // Write as simple string when no settings
            writer.WriteStringValue(value.Name);
        }
        else
        {
            // Write as object with Name and settings
            writer.WriteStartObject();
            writer.WriteString(NameProperty, value.Name);

            foreach (var (key, settingValue) in value.Settings)
            {
                writer.WritePropertyName(key);
                JsonSerializer.Serialize(writer, settingValue, options);
            }

            writer.WriteEndObject();
        }
    }

    private static FeatureEntry ReadFromString(ref Utf8JsonReader reader)
    {
        var name = reader.GetString();

        if (string.IsNullOrWhiteSpace(name))
            throw new JsonException("Feature name cannot be null or empty");

        return FeatureEntry.FromName(name.Trim());
    }

    private static FeatureEntry ReadFromObject(ref Utf8JsonReader reader)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;

        if (!root.TryGetProperty(NameProperty, out var nameElement) &&
            !root.TryGetProperty("name", out nameElement))
        {
            throw new JsonException($"Feature object must have a '{NameProperty}' property");
        }

        var name = nameElement.GetString();

        if (string.IsNullOrWhiteSpace(name))
            throw new JsonException("Feature name cannot be null or empty");

        var entry = new FeatureEntry { Name = name.Trim() };
        var settingsWrapper = root.EnumerateObject()
            .FirstOrDefault(property => property.Name.Equals("Settings", StringComparison.OrdinalIgnoreCase));
        var hasSettingsWrapper = settingsWrapper.Value.ValueKind != JsonValueKind.Undefined;
        var directSettings = root.EnumerateObject()
            .Where(property => !property.Name.Equals(NameProperty, StringComparison.OrdinalIgnoreCase))
            .Where(property => !property.Name.Equals("Settings", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (hasSettingsWrapper)
        {
            if (settingsWrapper.Value.ValueKind != JsonValueKind.Object)
                throw new JsonException(
                    $"Feature '{entry.Name}' uses a 'Settings' wrapper that must contain an object value.");

            if (directSettings.Count > 0)
                throw new JsonException(
                    $"Feature '{entry.Name}' mixes the 'Settings' wrapper with direct settings. Use one feature settings style.");

            foreach (var property in settingsWrapper.Value.EnumerateObject())
                entry.Settings[property.Name] = FeatureEntryListJsonConverter.CloneJsonElement(property.Value);

            return entry;
        }

        // All other properties are settings
        foreach (var property in directSettings)
            entry.Settings[property.Name] = FeatureEntryListJsonConverter.CloneJsonElement(property.Value);

        return entry;
    }
}
