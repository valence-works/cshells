namespace CShells.Configuration;

/// <summary>A detached view of one shell before host preparation, binding and feature code.</summary>
public sealed class ShellConfigurationInspection
{
    internal ShellConfigurationInspection() { }

    /// <summary>The inspected shell's name.</summary>
    public string ShellName { get; internal init; } = "";

    /// <summary>Whether the caller supplied the full target catalog. A partial catalog can only give a preliminary result.</summary>
    public bool CatalogIsComplete { get; internal init; }

    /// <summary>False when the preview cannot determine what the host would supply for absent sections.</summary>
    public bool HostConfigurationSupplied { get; internal init; }

    /// <summary>Enabled declarations before catalog lookup.</summary>
    public IReadOnlyList<string> RequestedFeatures { get; internal init; } = [];

    /// <summary>Explicitly disabled declarations.</summary>
    public IReadOnlyList<string> DisabledFeatures { get; internal init; } = [];

    /// <summary>Features with a known dependency order, including implicit dependencies.</summary>
    public IReadOnlyList<string> EnabledFeatures { get; internal init; } = [];

    /// <summary>Enabled features added by dependency expansion.</summary>
    public IReadOnlyList<string> ImplicitFeatures { get; internal init; } = [];

    /// <summary>Requested names absent from the supplied catalog. Only a complete catalog establishes unavailability.</summary>
    public IReadOnlyList<string> UnknownFeatures { get; internal init; } = [];

    /// <summary>Winning shell settings keyed by colon-separated path, before host preparation or fallback.</summary>
    public IReadOnlyDictionary<string, InspectedSetting> Settings { get; internal init; } = null!;

    /// <summary>Feature sections with whole-section host fallback. Excludes unavailable features and any runtime patches.</summary>
    public IReadOnlyDictionary<string, InspectedSetting> BindingPreview { get; internal init; } = null!;

    /// <summary>Resolution problems. Successful inspection cannot guarantee activation or type conversion.</summary>
    public IReadOnlyList<ShellInspectionDiagnostic> Diagnostics { get; internal init; } = [];

    /// <summary>Find winning references by alias, including references retained for unavailable features.</summary>
    public IEnumerable<string> GetConsumers(string alias)
    {
        Guard.Against.NullOrWhiteSpace(alias);
        return Settings.Where(pair => string.Equals(pair.Value.Reference, alias, StringComparison.OrdinalIgnoreCase))
            .Select(pair => pair.Key);
    }
}

/// <summary>The logical source of the winning setting.</summary>
public enum ShellSettingSource
{
    /// <summary>The shell's Configuration section.</summary>
    Configuration,
    /// <summary>A setting in Features.</summary>
    Feature,
    /// <summary>A host section used for binding fallback.</summary>
    Host
}

/// <summary>A setting whose potentially sensitive contents require deliberate access.</summary>
public sealed class InspectedSetting
{
    private readonly string? authored;
    private readonly string? value;

    internal InspectedSetting(ShellSettingSource source, string? authored, string? value, string? reference = null,
        bool isConditional = false)
    {
        Source = source;
        this.authored = authored;
        this.value = value;
        Reference = reference;
        IsConditional = isConditional;
    }

    internal InspectedSetting ForBinding(bool conditional) => conditional && !IsConditional
        ? new(Source, authored, value, Reference, true)
        : this;

    /// <summary>Where the setting was supplied.</summary>
    public ShellSettingSource Source { get; }

    /// <summary>The named value used by the setting, or null for a literal.</summary>
    public string? Reference { get; }

    /// <summary>True when the feature's availability or dependencies have yet to be confirmed.</summary>
    public bool IsConditional { get; }

    /// <summary>Read the original scalar text, including any reference or escape. May contain secrets.</summary>
    public string? GetAuthoredValue() => authored;

    /// <summary>Read the projected scalar text. Missing references yield null. Unavailable features retain their tokens. May contain secrets.</summary>
    public string? GetValue() => value;
}

/// <summary>A resolution finding with names only. Path identifies a setting or feature. RelatedName identifies the missing alias or dependency.</summary>
public sealed record ShellInspectionDiagnostic(string Code, string Path, string? RelatedName, bool IsConditional);
