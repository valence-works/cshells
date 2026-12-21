using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace CShells.Configuration;

/// <summary>
/// Tracks the origin of each winning reference while shell and feature keys share one flat map.
/// A missing Values section is distinct from an explicitly empty one.
/// </summary>
internal sealed class ShellValueReferences
{
    private const string Prefix = "$value:";
    private static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;
    // This state follows the exact composed snapshot, including when a blueprint returns it more than once.
    private static readonly ConditionalWeakTable<ShellSettings, ShellValueReferences> Snapshots = new();
    private static readonly ShellValueReferences Prepared = new();
    private Dictionary<string, object>? values;
    private Dictionary<string, string>? featureOwners;

    internal bool Enabled => values is not null;
    internal void Declare() => values ??= new(Comparer);

    internal static bool IsMaterialized(ShellSettings settings) => Snapshots.TryGetValue(settings, out _);

    internal void Add(string shell, string alias, object? value)
    {
        if (string.IsNullOrWhiteSpace(alias) || alias.Contains(':'))
            throw new InvalidOperationException($"Shell '{shell}' requires non-empty value names without ':'.");

        // Preserve the exact token supplied by JSON. Both configuration projections
        // ultimately use strings, so fractional CLR values also need invariant text.
        var scalar = value switch
        {
            JsonElement { ValueKind: JsonValueKind.Number } number => number.GetRawText(),
            JsonElement { ValueKind: JsonValueKind.String } text => text.GetString()!,
            JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False } flag => flag.GetBoolean(),
            decimal amount => amount.ToString(CultureInfo.InvariantCulture),
            double number when double.IsFinite(number) => number.ToString(CultureInfo.InvariantCulture),
            float number when float.IsFinite(number) => number.ToString(CultureInfo.InvariantCulture),
            string or bool or byte or sbyte or short or ushort or int or uint or long or ulong => value,
            _ => throw new InvalidOperationException($"Shell '{shell}' requires a string, number or boolean for named value '{alias}'.")
        };

        (values ??= new(Comparer))[alias] = scalar;
    }

    internal void Track(string key, string? feature)
    {
        if (feature is null)
            featureOwners?.Remove(key);
        else
            (featureOwners ??= new(Comparer))[key] = feature;
    }

    internal void Overlay(ShellValueReferences source, IEnumerable<string> keys)
    {
        if (source.values is not null)
        {
            Declare();
            foreach (var (alias, value) in source.values)
                values![alias] = value;
        }

        foreach (var key in keys)
            Track(key, source.featureOwners?.GetValueOrDefault(key));
    }

    // Code-first setters can supply a whole array or dictionary. Flatten them on a private
    // layer before merging so a shell can replace a single leaf of a default collection.
    internal ShellBuilder Snapshot(ShellSettings source)
    {
        var builder = new ShellBuilder(Lifecycle.ShellConfigurationGeneration.Clone(source));
        builder.References.Overlay(this, source.ConfigurationData.Keys);
        foreach (var (key, value) in source.ConfigurationData)
        {
            if (value is not (IList or IDictionary or JsonElement))
                continue;

            var owner = featureOwners?.GetValueOrDefault(key);
            var element = value is JsonElement json ? json : JsonSerializer.SerializeToElement(value);
            builder.Settings.ConfigurationData.Remove(key);
            ConfigurationHelper.FlattenJsonElement(element, key, (path, leaf) =>
            {
                // A separately authored leaf already carries its own winning owner.
                if (!source.ConfigurationData.ContainsKey(path) || Comparer.Equals(path, key))
                    builder.Set(path, leaf, owner);
            });
        }
        return builder;
    }

    internal ShellSettings Compose(ShellSettings settings, IDictionary<string, object>? alreadyComposed = null)
    {
        if (values is not null)
        {
            Resolve(settings, null, alreadyComposed);
            Snapshots.Add(settings, this);
        }
        return settings;
    }

    internal static void CopyFromComposed(ShellSettings source, ShellValueReferences target)
    {
        if (Snapshots.TryGetValue(source, out var references))
            target.Overlay(references, source.ConfigurationData.Keys);
    }

    internal static void ResolveFeatures(ShellSettings source, ShellSettings generation)
    {
        if (!Snapshots.TryGetValue(source, out var references) || references == Prepared)
            return;

        references.Resolve(generation, generation.EnabledFeatures.ToHashSet(Comparer));
        // A runtime patch cannot be reverse engineered into an authored edit. Do not retain
        // the alias map on a live generation.
        Snapshots.Add(generation, Prepared);
    }

    internal string? FeatureOwner(string key) => featureOwners?.GetValueOrDefault(key);

    // Both inspection and activation apply exactly one substitution to the winning scalar.
    internal object? ResolveValue(object? value, out string? alias)
    {
        alias = null;
        if (values is null || value is not string token)
            return value;
        if (token.StartsWith("$" + Prefix, StringComparison.Ordinal))
            return token[1..];
        if (!token.StartsWith(Prefix, StringComparison.Ordinal))
            return token;

        alias = token[Prefix.Length..];
        return values.GetValueOrDefault(alias);
    }

    private void Resolve(ShellSettings settings, HashSet<string>? effectiveFeatures, IDictionary<string, object>? alreadyComposed = null)
    {
        List<string>? errors = null;
        foreach (var (key, value) in settings.ConfigurationData)
        {
            if (value is not string token)
                continue;
            var owner = FeatureOwner(key);
            if (owner is null)
            {
                if (effectiveFeatures is not null || alreadyComposed?.ContainsKey(key) == true)
                    continue;
            }
            else if (effectiveFeatures?.Contains(owner) != true)
                continue;

            var replacement = ResolveValue(token, out var alias);
            if (replacement is null)
                (errors ??= []).Add($"  {key} → {alias}");
            else if (!ReferenceEquals(token, replacement))
                settings.ConfigurationData[key] = replacement;
        }

        if (errors is not null)
            throw new InvalidOperationException(
                $"Shell '{settings.Id.Name}' has {errors.Count} unresolved value reference(s).{Environment.NewLine}" +
                string.Join(Environment.NewLine, errors));
    }
}
