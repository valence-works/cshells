using CShells.Features;
using CShells.Lifecycle.Providers;
using Microsoft.Extensions.Configuration;

namespace CShells.Configuration;

/// <summary>Inspects one shell without starting a host, discovering assemblies or invoking feature code.</summary>
public static class ShellConfigurationInspector
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    /// <summary>Preview settings using the same shell inputs and feature metadata as the target host.</summary>
    /// <param name="shell">The builder before Build. ShellConfig represents the authored tree. Provider-specific transformations such as legacy FluentStorage stringification are outside this preview.</param>
    /// <param name="catalog">Known feature descriptors. Only names and dependencies are read.</param>
    /// <param name="catalogIsComplete">Set to true only when the catalog describes all available features.</param>
    /// <param name="hostConfiguration">Optional fallback. Feature names can select host sections even in preliminary inspection. Supply only sections the preview recipient may read.</param>
    /// <param name="defaults">Optional shell defaults, as supplied to ConfigureAllShells.</param>
    public static ShellConfigurationInspection Inspect(ShellBuilder shell, IEnumerable<ShellFeatureDescriptor>? catalog = null,
        bool catalogIsComplete = false, IConfiguration? hostConfiguration = null, ShellBuilder? defaults = null)
    {
        Guard.Against.Null(shell);
        if (catalogIsComplete)
            Guard.Against.Null(catalog);

        var hostToken = hostConfiguration?.GetReloadToken();
        var input = defaults is not null
            ? ConfiguredShellBlueprintProvider.MergeLayers(defaults, shell)
            : shell.References.Enabled ? shell.References.Snapshot(shell.Settings) : shell;
        var settings = input.Settings;
        var descriptors = (catalog ?? []).ToDictionary(feature => feature.Id, Names);
        var requested = settings.EnabledFeatures;
        var unknown = requested.Where(name => !descriptors.ContainsKey(name)).ToArray();
        var diagnostics = new List<ShellInspectionDiagnostic>();
        var conditional = catalogIsComplete ? new HashSet<string>(Names) : unknown.ToHashSet(Names);
        var enabled = ResolveFeatures(requested, descriptors, catalogIsComplete, conditional, diagnostics);
        var available = enabled.ToHashSet(Names);

        var entries = new Dictionary<string, InspectedSetting>(Names);
        foreach (var (path, scalar) in settings.ConfigurationData)
        {
            var owner = input.References.FeatureOwner(path);
            var tentative = owner is not null && conditional.Contains(owner);
            var resolve = owner is null || available.Contains(owner) || tentative;
            var value = input.References.ResolveValue(scalar, out var alias);
            if (resolve && alias is not null && value is null)
                diagnostics.Add(new("MissingValue", path, alias, tentative));

            entries.Add(path, new InspectedSetting(
                owner is null ? ShellSettingSource.Configuration : ShellSettingSource.Feature,
                scalar?.ToString(), (resolve ? value : scalar)?.ToString(), alias, tentative));
        }

        var preview = PreviewBinding(settings, entries, enabled, conditional, hostConfiguration);
        if (hostToken?.HasChanged == true)
            throw new InvalidOperationException("Host configuration changed during inspection. Retry with a consistent snapshot.");

        return new ShellConfigurationInspection
        {
            ShellName = settings.Id.Name,
            CatalogIsComplete = catalogIsComplete,
            HostConfigurationSupplied = hostConfiguration is not null,
            RequestedFeatures = Array.AsReadOnly(requested.ToArray()),
            DisabledFeatures = Array.AsReadOnly(settings.DisabledFeatures.ToArray()),
            EnabledFeatures = enabled.AsReadOnly(),
            ImplicitFeatures = Array.AsReadOnly(enabled.Except(requested, Names).ToArray()),
            UnknownFeatures = Array.AsReadOnly(unknown),
            Settings = entries.AsReadOnly(),
            BindingPreview = preview.AsReadOnly(),
            Diagnostics = diagnostics.AsReadOnly()
        };
    }

    private static List<string> ResolveFeatures(IReadOnlyList<string> requested,
        IReadOnlyDictionary<string, ShellFeatureDescriptor> catalog, bool complete, HashSet<string> conditional,
        List<ShellInspectionDiagnostic> diagnostics)
    {
        // Resolve each known root independently so one broken dependency does not hide unrelated settings.
        var ordered = new List<string>();
        var seen = new HashSet<string>(Names);
        var confirmed = new HashSet<string>(Names);
        var missing = new HashSet<ShellInspectionDiagnostic>();
        foreach (var root in requested.Where(catalog.ContainsKey))
        {
            try
            {
                // Publish missing edges only for acyclic branches so a cycle takes precedence
                // regardless of the declaration order of its siblings.
                List<ShellInspectionDiagnostic>? gaps = null;
                var branch = FeatureDependencyResolver.OrderFeatures([root], catalog, (parent, dependency) =>
                    (gaps ??= []).Add(new("MissingDependency", parent, dependency, !complete)));
                if (gaps is not null)
                {
                    missing.UnionWith(gaps);
                    if (complete)
                        continue;
                    conditional.UnionWith(branch);
                }
                else
                    confirmed.UnionWith(branch);

                foreach (var feature in branch)
                    if (seen.Add(feature))
                        ordered.Add(feature);
            }
            catch (InvalidOperationException)
            {
                diagnostics.Add(new("DependencyCycle", root, null, false));
            }
        }
        diagnostics.AddRange(missing);
        // A known dependency is provisional only if every path to it is provisional.
        conditional.ExceptWith(confirmed);
        return ordered;
    }

    private static Dictionary<string, InspectedSetting> PreviewBinding(ShellSettings settings,
        Dictionary<string, InspectedSetting> entries, IEnumerable<string> enabled, HashSet<string> conditional,
        IConfiguration? host)
    {
        // GetConfigurationRoot caches by settings identity. Keep that cache off the caller's mutable builder.
        var snapshot = new ShellSettings(settings.Id) { ConfigurationData = settings.ConfigurationData };
        IConfiguration configuration = host is null ? snapshot.GetConfigurationRoot() : new ShellConfiguration(snapshot, host);
        var preview = new Dictionary<string, InspectedSetting>(Names);
        foreach (var feature in enabled.Union(conditional, Names))
        {
            // Use the binder's whole-section lookup, never a per-key fallback or a scan of all host settings.
            var section = configuration.GetSection(feature);
            var tentative = conditional.Contains(feature);
            if (section.Value is { } scalar)
                Add(feature, scalar);
            foreach (var (path, value) in section.AsEnumerable(makePathsRelative: true))
                if (value is not null)
                    Add($"{feature}:{path}", value);

            void Add(string path, string value)
            {
                preview[path] = entries.TryGetValue(path, out var entry)
                    ? entry.ForBinding(tentative)
                    : new(ShellSettingSource.Host, value, value, isConditional: tentative);
            }
        }
        return preview;
    }
}
