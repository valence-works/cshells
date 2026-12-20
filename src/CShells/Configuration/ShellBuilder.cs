using System.Reflection;
using CShells.Features;
using Microsoft.Extensions.Configuration;

namespace CShells.Configuration;

/// <summary>
/// Fluent API for building shell configurations.
/// </summary>
public class ShellBuilder
{
    internal ShellSettings Settings { get; }
    internal ShellValueReferences References { get; } = new();

    internal void Set(string key, object value, string? feature = null)
    {
        Settings.ConfigurationData[key] = value;
        References.Track(key, feature);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ShellBuilder"/> class.
    /// </summary>
    /// <param name="id">The shell identifier.</param>
    public ShellBuilder(ShellId id)
    {
        Settings = new ShellSettings(id);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ShellBuilder"/> class.
    /// </summary>
    /// <param name="id">The shell identifier as a string.</param>
    public ShellBuilder(string id) : this(new ShellId(id))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ShellBuilder"/> class that wraps an existing <see cref="ShellSettings"/>.
    /// Mutations via the builder are applied directly to the provided settings instance.
    /// </summary>
    internal ShellBuilder(ShellSettings settings)
    {
        Settings = Guard.Against.Null(settings);
    }

    /// <summary>
    /// Adds features to the shell by string identifier.
    /// </summary>
    public ShellBuilder WithFeatures(params string[] featureIds)
    {
        Guard.Against.Null(featureIds);
        foreach (var id in featureIds)
            ConfigurationHelper.AddEnabledFeature(Settings, id);
        return this;
    }

    /// <summary>
    /// Adds features to the shell from a mixed array.
    /// Each element may be:
    /// <list type="bullet">
    ///   <item>A <see cref="string"/> — used directly as the feature identifier.</item>
    ///   <item>A <see cref="Type"/> implementing <see cref="IShellFeature"/> — the feature name is resolved from
    ///         <see cref="ShellFeatureAttribute"/> or the class name.</item>
    ///   <item>A <see cref="FeatureEntry"/> — enables the named feature and applies its settings.</item>
    /// </list>
    /// </summary>
    /// <example>
    /// <code>
    /// shell.WithFeatures(
    ///     "AdminUser",
    ///     typeof(IdentityFeature),
    ///     new FeatureEntry { Name = "FastEndpoints", Settings = { ["EndpointRoutePrefix"] = "elsa/api" } });
    /// </code>
    /// </example>
    public ShellBuilder WithFeatures(params object[] features)
    {
        Guard.Against.Null(features);
        foreach (var feature in features)
        {
            switch (feature)
            {
                case string featureId:
                    WithFeature(featureId);
                    break;
                case Type featureType:
                    WithFeature(featureType);
                    break;
                case FeatureEntry featureEntry:
                    WithFeature(featureEntry);
                    break;
                case null:
                    throw new ArgumentException("Feature array must not contain null elements.");
                default:
                    throw new ArgumentException(
                        $"Unsupported feature descriptor type '{feature.GetType().FullName}'. " +
                        "Each element must be a string, Type, or FeatureEntry.");
            }
        }
        return this;
    }

    /// <summary>
    /// Adds a single feature to the shell by string identifier.
    /// </summary>
    public ShellBuilder WithFeature(string featureId)
    {
        Guard.Against.Null(featureId);
        ConfigurationHelper.AddEnabledFeature(Settings, featureId);
        return this;
    }

    /// <summary>
    /// Adds a feature to the shell by its type.
    /// The feature name is resolved from <see cref="ShellFeatureAttribute"/> or derived from the class name.
    /// </summary>
    public ShellBuilder WithFeature<TFeature>() where TFeature : IShellFeature
        => WithFeature(typeof(TFeature));

    /// <summary>
    /// Adds a feature to the shell by its type, with a strongly-typed configure action that is
    /// applied to the live feature instance at shell-build time — after config binding but before
    /// <c>ConfigureServices</c> is called, so code-first values always win over appsettings.
    /// </summary>
    /// <example>
    /// <code>
    /// shell.WithFeature&lt;QuartzFeature&gt;(feature =>
    /// {
    ///     feature.WaitForJobsToComplete = false;
    /// });
    /// </code>
    /// </example>
    public ShellBuilder WithFeature<TFeature>(Action<TFeature> configure) where TFeature : IShellFeature
    {
        Guard.Against.Null(configure);
        var featureId = ResolveFeatureName(typeof(TFeature));

        // Enable the feature
        WithFeature(featureId);

        // Wrap the typed delegate as Action<IShellFeature> and store it.
        // If the same feature is configured multiple times, compose the delegates so all run.
        Action<IShellFeature> untyped = feature =>
        {
            if (feature is TFeature typed)
                configure(typed);
            else
                throw new InvalidOperationException(
                    $"Feature configurator for '{featureId}' expected an instance of '{typeof(TFeature).Name}' " +
                    $"but received '{feature.GetType().Name}'.");
        };

        if (Settings.FeatureConfigurators.TryGetValue(featureId, out var existing))
            Settings.FeatureConfigurators[featureId] = existing + untyped;
        else
            Settings.FeatureConfigurators[featureId] = untyped;

        return this;
    }

    /// <summary>
    /// Adds a feature to the shell by its type.
    /// The feature name is resolved from <see cref="ShellFeatureAttribute"/> or derived from the class name.
    /// </summary>
    public ShellBuilder WithFeature(Type featureType)
    {
        Guard.Against.Null(featureType);
        return WithFeature(ResolveFeatureName(featureType));
    }

    /// <summary>
    /// Adds a feature to the shell by its type, with settings configured via a <see cref="FeatureSettingsBuilder"/>.
    /// The feature name is resolved from <see cref="ShellFeatureAttribute"/> or derived from the class name.
    /// </summary>
    public ShellBuilder WithFeature(Type featureType, Action<FeatureSettingsBuilder> configure)
    {
        Guard.Against.Null(featureType);
        Guard.Against.Null(configure);
        return WithFeature(ResolveFeatureName(featureType), configure);
    }

    /// <summary>
    /// Adds a feature with settings to the shell.
    /// </summary>
    /// <param name="featureId">The feature identifier.</param>
    /// <param name="configure">Action to configure the feature settings.</param>
    /// <returns>This builder for method chaining.</returns>
    public ShellBuilder WithFeature(string featureId, Action<FeatureSettingsBuilder> configure)
    {
        Guard.Against.Null(featureId);
        Guard.Against.Null(configure);

        ConfigurationHelper.AddEnabledFeature(Settings, featureId);

        var settingsBuilder = new FeatureSettingsBuilder(featureId);
        configure(settingsBuilder);
        settingsBuilder.ApplyTo(this);

        return this;
    }

    /// <summary>
    /// Adds a feature entry (with optional settings) to the shell.
    /// </summary>
    public ShellBuilder WithFeature(FeatureEntry feature)
    {
        Guard.Against.Null(feature);

        ConfigurationHelper.ApplyFeatureEntries([feature], this);

        return this;
    }

    /// <summary>
    /// Resolves the feature name from a feature type, using the same logic as <see cref="FeatureDiscovery"/>.
    /// </summary>
    public static string ResolveFeatureName(Type featureType)
    {
        Guard.Against.Null(featureType);

        if (!typeof(IShellFeature).IsAssignableFrom(featureType))
            throw new ArgumentException($"Type '{featureType.FullName}' does not implement {nameof(IShellFeature)}.", nameof(featureType));

        var attribute = featureType.GetCustomAttribute<ShellFeatureAttribute>();
        return attribute?.Name ?? StripSuffixes(featureType.Name, "ShellFeature", "Feature");
    }

    private static string StripSuffixes(string source, params string[] suffixes)
    {
        foreach (var suffix in suffixes)
        {
            if (!string.IsNullOrEmpty(suffix) &&
                source.EndsWith(suffix, StringComparison.Ordinal) &&
                source.Length > suffix.Length)
                return source[..^suffix.Length];
        }
        return source;
    }

    /// <summary>
    /// Declares a shell-local string, number or boolean. References use the entire setting value <c>$value:Alias</c>.
    /// </summary>
    public ShellBuilder WithValue(string alias, object value)
    {
        References.Add(Settings.Id.Name, alias, value);
        return this;
    }

    /// <summary>
    /// Adds a configuration entry to the shell settings.
    /// Configuration data is used to populate the shell-scoped IConfiguration.
    /// </summary>
    public ShellBuilder WithConfiguration(string key, object value)
    {
        Guard.Against.Null(key);
        Guard.Against.Null(value);
        Set(key, value);
        return this;
    }

    /// <summary>
    /// Adds multiple configuration entries to the shell settings.
    /// Configuration data is used to populate the shell-scoped IConfiguration.
    /// </summary>
    public ShellBuilder WithConfiguration(IDictionary<string, object> configuration)
    {
        Guard.Against.Null(configuration);
        foreach (var (key, value) in configuration)
            Set(key, value);
        return this;
    }

    /// <summary>
    /// Loads configuration from an <see cref="IConfigurationSection"/> and merges it with existing settings.
    /// Configuration is loaded first, then feature declarations are applied so disable/reset declarations win.
    /// </summary>
    /// <param name="section">The configuration section representing a shell.</param>
    /// <returns>The builder for method chaining.</returns>
    public ShellBuilder FromConfiguration(IConfigurationSection section) => Load(Guard.Against.Null(section));

    internal ShellBuilder Load(IConfiguration section)
    {
        // Exists() alone cannot distinguish an empty JSON object from an absent section.
        var values = section.GetChildren().FirstOrDefault(child => child.Key.Equals("Values", StringComparison.OrdinalIgnoreCase));
        if (values is not null)
        {
            if (values.Value is not null)
                throw new InvalidOperationException($"Shell '{Settings.Id.Name}' requires a Values object.");
            References.Declare();
            foreach (var child in values.GetChildren())
            {
                if (child.GetChildren().Any())
                    throw new InvalidOperationException($"Shell '{Settings.Id.Name}' requires a scalar for named value '{child.Key}'.");
                References.Add(Settings.Id.Name, child.Key, child.Value);
            }
        }

        ConfigurationHelper.LoadConfigurationFromSection(section.GetSection("Configuration"), (key, value) => Set(key, value));
        var features = ConfigurationHelper.ParseFeaturesFromConfiguration(section.GetSection("Features"), Settings.Id.Name);
        ConfigurationHelper.ApplyFeatureEntries(features, this);
        return this;
    }

    /// <summary>
    /// Loads configuration from a <see cref="ShellConfig"/> and merges it with existing settings.
    /// Configuration is loaded first, then feature declarations are applied so disable/reset declarations win.
    /// </summary>
    /// <param name="config">The shell configuration.</param>
    /// <returns>The builder for method chaining.</returns>
    public ShellBuilder FromConfiguration(ShellConfig config)
    {
        Guard.Against.Null(config);

        if (config.Values is not null)
        {
            References.Declare();
            foreach (var (alias, value) in config.Values)
                References.Add(Settings.Id.Name, alias, value);
        }

        ConfigurationHelper.FlattenSettings(config.Configuration, "", (key, value) => Set(key, value));
        ConfigurationHelper.ApplyFeatureEntries(config.Features, this);

        return this;
    }

    /// <summary>
    /// Builds the shell settings.
    /// </summary>
    public ShellSettings Build()
    {
        if (!References.Enabled)
            return Settings;

        var snapshot = References.Snapshot(Settings);
        return snapshot.References.Compose(snapshot.Settings);
    }

    /// <summary>
    /// Implicitly converts a builder to shell settings.
    /// </summary>
    public static implicit operator ShellSettings(ShellBuilder builder) => builder.Build();
}

/// <summary>
/// Builder for feature-specific settings.
/// </summary>
public class FeatureSettingsBuilder
{
    private readonly string _featureName;
    private readonly Dictionary<string, object> _settings = new();

    internal FeatureSettingsBuilder(string featureName)
    {
        _featureName = featureName;
    }

    /// <summary>
    /// Adds a setting for the feature.
    /// </summary>
    public FeatureSettingsBuilder WithSetting(string key, object value)
    {
        Guard.Against.Null(key);
        Guard.Against.Null(value);
        _settings[key] = value;
        return this;
    }

    /// <summary>
    /// Adds multiple settings for the feature.
    /// </summary>
    public FeatureSettingsBuilder WithSettings(IDictionary<string, object> settings)
    {
        Guard.Against.Null(settings);
        foreach (var (key, value) in settings)
            _settings[key] = value;
        return this;
    }

    internal void ApplyTo(ShellBuilder builder)
    {
        foreach (var (key, value) in _settings)
        {
            builder.Set($"{_featureName}:{key}", value, _featureName);
        }
    }
}
