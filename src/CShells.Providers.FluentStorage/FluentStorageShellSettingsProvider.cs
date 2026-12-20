using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CShells.Configuration;
using CShells.Lifecycle;
using CShells.Lifecycle.Blueprints;
using FluentStorage.Blobs;

namespace CShells.Providers.FluentStorage;

/// <summary>
/// A <see cref="IShellBlueprint"/> backed by a single JSON blob in <see cref="IBlobStorage"/>.
/// Re-opens, reads, and deserializes the blob on every <see cref="ComposeAsync"/> call so
/// updates between reloads are observed.
/// </summary>
public sealed class FluentStorageShellBlueprint : IShellBlueprint, IShellBuilderSource
{
    private readonly IBlobStorage _blobStorage;
    private readonly string _blobFullPath;
    private readonly JsonSerializerOptions _jsonOptions;

    public FluentStorageShellBlueprint(
        string name,
        IBlobStorage blobStorage,
        string blobFullPath,
        JsonSerializerOptions jsonOptions,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        Name = Guard.Against.NullOrWhiteSpace(name);
        _blobStorage = Guard.Against.Null(blobStorage);
        _blobFullPath = Guard.Against.NullOrWhiteSpace(blobFullPath);
        _jsonOptions = Guard.Against.Null(jsonOptions);
        Metadata = metadata is null
            ? ImmutableDictionary<string, string>.Empty
            : ImmutableDictionary.CreateRange(metadata);
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> Metadata { get; }

    /// <inheritdoc />
    public async Task<ShellSettings> ComposeAsync(CancellationToken cancellationToken = default)
    {
        var builder = await CreateBuilderAsync(false, cancellationToken).ConfigureAwait(false);
        return builder.Build();
    }

    Task<ShellBuilder> IShellBuilderSource.CreateBuilderAsync(bool hasDefaultValues, CancellationToken cancellationToken)
        => CreateBuilderAsync(hasDefaultValues, cancellationToken);

    private async Task<ShellBuilder> CreateBuilderAsync(bool hasDefaultValues, CancellationToken cancellationToken)
    {
        var config = await ReadConfigAsync(cancellationToken).ConfigureAwait(false);
        var builder = new ShellBuilder(Name);
        // Existing blobs expose stringified settings. Preserve that contract unless the shell
        // opts into named values, which require the original nested feature and array leaves.
        if (config.Values is null && !hasDefaultValues)
        {
            // The read is detached. Convert only settings so false/true declarations
            // survive exactly as they do on the named-value path.
            Stringify(config.Configuration);
            foreach (var feature in config.Features)
                Stringify(feature.Settings);
        }

        ConfigurationHelper.ValidateNoDuplicateFeatures(config.Features, Name);
        return builder.FromConfiguration(config);
    }

    internal async Task<ShellConfig> ReadConfigAsync(CancellationToken cancellationToken)
    {
        await using var stream = await _blobStorage.OpenReadAsync(_blobFullPath, cancellationToken).ConfigureAwait(false);
        var shellConfig = await JsonSerializer.DeserializeAsync<ShellConfig>(stream, _jsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Failed to deserialize shell configuration from blob '{_blobFullPath}'.");

        if (!string.Equals(shellConfig.Name, Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Blob '{_blobFullPath}' declares shell '{shellConfig.Name}' but this blueprint is registered under name '{Name}'.");
        }

        return shellConfig;
    }

    private static void Stringify(Dictionary<string, object?> settings)
    {
        foreach (var (key, value) in settings)
            settings[key] = value?.ToString();
    }
}

/// <summary>
/// FluentStorage-backed blueprint catalogue. Implements both <see cref="IShellBlueprintProvider"/>
/// (read) and <see cref="IShellBlueprintManager"/> (write) since the underlying blob container
/// accepts mutation.
/// </summary>
/// <remarks>
/// <para>
/// Blueprint names map 1:1 to blob filenames — <c>{name}.json</c> under the configured folder.
/// This convention keeps <see cref="GetAsync"/> O(1) (no full-catalogue scan required) and
/// makes <see cref="CreateAsync"/> / <see cref="DeleteAsync"/> a single blob operation.
/// </para>
/// <para>
/// All I/O is async end-to-end — no <c>GetAwaiter().GetResult()</c> anywhere in this provider
/// or its DI registration.
/// </para>
/// </remarks>
public sealed class FluentStorageShellBlueprintProvider : IShellBlueprintProvider, IShellBlueprintManager, IShellConfigStore
{
    private readonly IBlobStorage _blobStorage;
    // IBlobStorage has no portable compare-and-swap. Coordinate check and write
    // across managers sharing the same storage instance, including legacy callers.
    private static readonly ConditionalWeakTable<IBlobStorage, SemaphoreSlim> MutationGates = new();
    private readonly SemaphoreSlim mutationGate;
    private readonly string _path;
    private readonly JsonSerializerOptions _jsonOptions;

    /// <summary>Stable identifier emitted as <see cref="BlueprintSummary.SourceId"/>.</summary>
    public const string SourceIdValue = nameof(FluentStorageShellBlueprintProvider);

    public FluentStorageShellBlueprintProvider(
        IBlobStorage blobStorage,
        string? path = null,
        JsonSerializerOptions? jsonOptions = null)
    {
        _blobStorage = Guard.Against.Null(blobStorage);
        mutationGate = MutationGates.GetValue(_blobStorage, static _ => new SemaphoreSlim(1, 1));
        _path = path ?? string.Empty;
        _jsonOptions = jsonOptions ?? new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new FeatureEntryListJsonConverter() },
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// This implementation returns <c>true</c> unconditionally — the blob-backed source claims
    /// any syntactically valid name. Callers MUST NOT rely on <c>Owns</c> to disambiguate between
    /// multiple <see cref="FluentStorageShellBlueprintProvider"/> instances pointed at different
    /// containers or paths; use <see cref="ExistsAsync"/> or the owning <see cref="ProvidedBlueprint.Manager"/>
    /// reference attached by <see cref="GetAsync"/> for routing decisions instead.
    /// </remarks>
    public bool Owns(string name)
    {
        Guard.Against.NullOrWhiteSpace(name);
        return true;
    }

    /// <inheritdoc />
    public async Task<ProvidedBlueprint?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(name);

        var fullPath = ResolveBlobPath(name);
        if (!await _blobStorage.ExistsAsync(fullPath, cancellationToken).ConfigureAwait(false))
            return null;

        var blueprint = new FluentStorageShellBlueprint(name, _blobStorage, fullPath, _jsonOptions);
        return new ProvidedBlueprint(blueprint, Manager: this);
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string name, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(name);
        return await _blobStorage.ExistsAsync(ResolveBlobPath(name), cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Known limitation: FluentStorage's <see cref="IBlobStorage.ListAsync"/> abstraction does
    /// not uniformly expose a server-side cursor or limit across its adapters, so this
    /// implementation lists the entire folder from the backing store on every call and then
    /// filters + paginates in-memory. Per-call cost is therefore O(N) in catalogue size
    /// regardless of <see cref="BlueprintListQuery.Limit"/>.
    /// </para>
    /// <para>
    /// Cursor and <c>NamePrefix</c> filters are honored for correctness (the returned
    /// <see cref="BlueprintPage"/> respects them) but do not reduce the underlying blob-list
    /// fetch. Deployments at >10k blueprints should prefer a provider with native cursor
    /// support (SQL, DynamoDB, etc.) for listing-heavy admin flows.
    /// </para>
    /// </remarks>
    public async Task<BlueprintPage> ListAsync(BlueprintListQuery query, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(query);
        query.EnsureValid();

        var blobs = await _blobStorage.ListAsync(
            new()
            {
                FolderPath = string.IsNullOrEmpty(_path) ? null : _path,
                Recurse = false,
                FilePrefix = null,
            },
            cancellationToken).ConfigureAwait(false);

        // Deterministic ordering for stable pagination: sort by blob name, case-insensitive.
        // Apply cursor + prefix filters before taking the page.
        var ordered = (blobs ?? [])
            .Where(b => b.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Select(b => BlobNameToShellName(b.Name))
            .Where(name => query.NamePrefix is null ||
                           name.StartsWith(query.NamePrefix, StringComparison.OrdinalIgnoreCase))
            .Where(name => query.Cursor is null ||
                           string.Compare(name, query.Cursor, StringComparison.OrdinalIgnoreCase) > 0)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Take(query.Limit + 1)
            .ToList();

        var hasMore = ordered.Count > query.Limit;
        var items = ordered.Take(query.Limit)
            .Select(name => new BlueprintSummary(
                name,
                SourceIdValue,
                Mutable: true,
                Metadata: ImmutableDictionary<string, string>.Empty))
            .ToList();

        var nextCursor = hasMore && items.Count > 0 ? items[^1].Name : null;
        return new BlueprintPage(items, nextCursor);
    }

    /// <inheritdoc />
    public Task CreateAsync(ShellSettings settings, CancellationToken cancellationToken = default)
        => CreateConfigAsync(ToShellConfig(Guard.Against.Null(settings)), cancellationToken);

    /// <inheritdoc />
    public Task UpdateAsync(ShellSettings settings, CancellationToken cancellationToken = default)
        => WriteConfigAsync(ToShellConfig(Guard.Against.Null(settings)), true, cancellationToken, legacyUpdate: true);

    /// <inheritdoc />
    public async Task<ShellConfig?> ReadConfigAsync(string name, CancellationToken cancellationToken = default)
    {
        var provided = await GetAsync(name, cancellationToken).ConfigureAwait(false);
        if (provided is null)
            return null;

        return await ((FluentStorageShellBlueprint)provided.Blueprint).ReadConfigAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task CreateConfigAsync(ShellConfig config, CancellationToken cancellationToken = default)
        => WriteConfigAsync(config, false, cancellationToken);

    /// <inheritdoc />
    public Task UpdateConfigAsync(ShellConfig config, CancellationToken cancellationToken = default)
        => WriteConfigAsync(config, true, cancellationToken);

    /// <inheritdoc />
    public async Task DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        Guard.Against.NullOrWhiteSpace(name);

        var fullPath = ResolveBlobPath(name);
        await mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await _blobStorage.ExistsAsync(fullPath, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException($"No blueprint exists for '{name}' at '{fullPath}'.");

            await _blobStorage.DeleteAsync(fullPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private string ResolveBlobPath(string name) =>
        string.IsNullOrEmpty(_path) ? $"{name}.json" : $"{_path.TrimEnd('/')}/{name}.json";

    private static string BlobNameToShellName(string blobName) =>
        blobName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? blobName[..^".json".Length]
            : blobName;

    private async Task WriteConfigAsync(ShellConfig config, bool replace, CancellationToken cancellationToken,
        bool legacyUpdate = false)
    {
        Guard.Against.Null(config);
        var name = Guard.Against.NullOrWhiteSpace(config.Name);
        var fullPath = ResolveBlobPath(name);
        // Check local declarations without resolving references that may require host defaults.
        ConfigurationHelper.ValidateNoDuplicateFeatures(config.Features, name);
        _ = new ShellBuilder(name).FromConfiguration(config);
        var payload = JsonSerializer.SerializeToUtf8Bytes(config, _jsonOptions);

        await mutationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var exists = await _blobStorage.ExistsAsync(fullPath, cancellationToken).ConfigureAwait(false);
            if (exists != replace)
                throw new InvalidOperationException(exists
                    ? $"A blueprint for '{name}' already exists at '{fullPath}'. Use update to replace it."
                    : $"No blueprint exists for '{name}' at '{fullPath}'. Use create to add one.");

            if (legacyUpdate)
            {
                var blueprint = new FluentStorageShellBlueprint(name, _blobStorage, fullPath, _jsonOptions);
                var stored = await blueprint.ReadConfigAsync(cancellationToken).ConfigureAwait(false);
                if (stored.Values is not null)
                    throw NamedValueWriteError();
            }

            using var stream = new MemoryStream(payload);
            await _blobStorage.WriteAsync(fullPath, stream, append: false, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            mutationGate.Release();
        }
    }

    private static InvalidOperationException NamedValueWriteError() =>
        new("Use IShellConfigStore to edit the authored definition of a shell with named values.");

    private static ShellConfig ToShellConfig(ShellSettings settings)
    {
        if (ShellValueReferences.IsMaterialized(settings))
            throw NamedValueWriteError();

        var features = settings.EnabledFeatures
            .Select(name => new FeatureEntry { Name = name })
            .ToList();

        var config = new Dictionary<string, object?>();
        foreach (var kv in settings.ConfigurationData)
            config[kv.Key] = kv.Value;

        return new ShellConfig
        {
            Name = settings.Id.Name,
            Features = features,
            Configuration = config,
        };
    }
}
