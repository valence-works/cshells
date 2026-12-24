using System.Collections.Concurrent;
using CShells.AspNetCore.Authentication;
using CShells.AspNetCore.Features;
using CShells.AspNetCore.Middleware;
using CShells.AspNetCore.Routing;
using Microsoft.AspNetCore.Http;
using CShells.Features;
using CShells.Lifecycle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CShells.AspNetCore.Notifications;

/// <summary>
/// Reacts to shell lifecycle transitions by (re-)registering or removing endpoints in the
/// dynamic endpoint data source and per-shell middleware pipelines in the
/// <see cref="ShellMiddlewarePipelineRegistry"/>. Subscribed to the registry via
/// <see cref="IShellLifecycleSubscriber"/>.
/// </summary>
public sealed class ShellEndpointRegistrationHandler :
    IShellLifecycleSubscriber,
    IShellGenerationActivationParticipant
{
    private readonly ConcurrentDictionary<(ShellId ShellId, int Generation), PreparedShellRegistration> _prepared = new();
    private readonly DynamicShellEndpointDataSource _endpointDataSource;
    private readonly EndpointRouteBuilderAccessor _endpointRouteBuilderAccessor;
    private readonly ApplicationBuilderAccessor _applicationBuilderAccessor;
    private readonly ShellMiddlewarePipelineRegistry _pipelineRegistry;
    private readonly IShellFeatureFactory _featureFactory;
    private readonly IHostEnvironment? _environment;
    private readonly ILogger<ShellEndpointRegistrationHandler> _logger;

    public ShellEndpointRegistrationHandler(
        DynamicShellEndpointDataSource endpointDataSource,
        IShellFeatureFactory featureFactory,
        EndpointRouteBuilderAccessor endpointRouteBuilderAccessor,
        ApplicationBuilderAccessor applicationBuilderAccessor,
        ShellMiddlewarePipelineRegistry pipelineRegistry,
        IHostEnvironment? environment = null,
        ILogger<ShellEndpointRegistrationHandler>? logger = null)
    {
        _endpointDataSource = Guard.Against.Null(endpointDataSource);
        _endpointRouteBuilderAccessor = Guard.Against.Null(endpointRouteBuilderAccessor);
        _applicationBuilderAccessor = Guard.Against.Null(applicationBuilderAccessor);
        _pipelineRegistry = Guard.Against.Null(pipelineRegistry);
        _featureFactory = Guard.Against.Null(featureFactory);
        _environment = environment;
        _logger = logger ?? NullLogger<ShellEndpointRegistrationHandler>.Instance;
    }

    /// <inheritdoc />
    public Task PrepareAsync(IShell shell, CancellationToken cancellationToken = default)
    {
        Guard.Against.Null(shell);
        if (_endpointRouteBuilderAccessor.EndpointRouteBuilder is null)
        {
            _logger.LogWarning(
                "Cannot prepare endpoints or middleware for shell '{Shell}': MapShells() has not run yet. " +
                "Registration is replayed when MapShells() captures the routing infrastructure.",
                shell.Descriptor);
            return Task.CompletedTask;
        }

        var key = GetGenerationKey(shell);
        try
        {
            var registration = PrepareShellRegistration(shell);
            if (!_prepared.TryAdd(key, registration))
            {
                registration.Publication.Dispose();
                throw new InvalidOperationException(
                    $"Shell endpoint generation '{shell.Descriptor}' already has a prepared publication.");
            }
        }
        catch (Exception ex) when (ex is not ShellGenerationActivationException)
        {
            throw new ShellGenerationActivationException(shell.Descriptor, ex);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public void Commit(IShell shell)
    {
        Guard.Against.Null(shell);
        var key = GetGenerationKey(shell);
        if (!_prepared.TryGetValue(key, out var registration))
            return;

        try
        {
            // Pipeline publication precedes the endpoint swap. The endpoint data source change
            // notification is the first point routing can observe this generation.
            if (registration.Pipeline is not null)
            {
                _pipelineRegistry.Set(
                    key.ShellId,
                    key.Generation,
                    registration.Pipeline.Pipeline,
                    registration.Pipeline.Continuation);
            }

            RefreshHostEndpoints();
            registration.Publication.Commit();
        }
        catch
        {
            _pipelineRegistry.Remove(key.ShellId, key.Generation);
            throw;
        }
    }

    /// <inheritdoc />
    public void Complete(IShell shell)
    {
        Guard.Against.Null(shell);
        var key = GetGenerationKey(shell);
        if (!_prepared.TryRemove(key, out var registration))
            return;

        registration.Publication.Complete();
        registration.Publication.Dispose();
    }

    /// <inheritdoc />
    public void Rollback(IShell shell)
    {
        Guard.Against.Null(shell);
        var key = GetGenerationKey(shell);
        if (_prepared.TryRemove(key, out var registration))
        {
            registration.Publication.Rollback();
            registration.Publication.Dispose();
        }
        _pipelineRegistry.Remove(key.ShellId, key.Generation);
    }

    /// <inheritdoc />
    public Task OnStateChangedAsync(IShell shell, ShellLifecycleState previous, ShellLifecycleState current, CancellationToken cancellationToken = default)
    {
        // Activation publication is coordinated through IShellGenerationActivationParticipant.
        // Lifecycle notifications only own teardown.
        if (previous == ShellLifecycleState.Initializing && current == ShellLifecycleState.Active)
            return Task.CompletedTask;

        if (current == ShellLifecycleState.Deactivating || current == ShellLifecycleState.Draining)
        {
            _logger.LogInformation("Removing endpoints for shell '{Shell}' generation {Generation} ({State})",
                shell.Descriptor, shell.Descriptor.Generation, current);
            _endpointDataSource.RetireGeneration(new ShellId(shell.Descriptor.Name), shell.Descriptor.Generation);
        }

        if (current == ShellLifecycleState.Disposed)
        {
            Rollback(shell);
            _endpointDataSource.RemoveEndpoints(new ShellId(shell.Descriptor.Name), shell.Descriptor.Generation);

            // The middleware pipeline is removed only on disposal: unlike endpoints (which must
            // stop matching as soon as the generation deactivates), the pipeline is only looked
            // up by requests that already hold this generation's scope — and drain's scope-wait
            // keeps the generation from reaching Disposed while any such request is in flight.
            _pipelineRegistry.Remove(new ShellId(shell.Descriptor.Name), shell.Descriptor.Generation);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Registers endpoints and the middleware pipeline for an active shell. Invoked on the
    /// Initializing → Active transition, and replayed by <c>MapShells()</c> for shells that
    /// activated before the routing infrastructure was captured.
    /// </summary>
    public void RegisterActiveShell(IShell shell)
    {
        Guard.Against.Null(shell);
        _logger.LogInformation("Registering endpoints for active shell '{Shell}'", shell.Descriptor);
        try
        {
            PrepareAsync(shell).GetAwaiter().GetResult();
            Commit(shell);
            Complete(shell);
        }
        catch
        {
            Rollback(shell);
            throw;
        }
    }

    private PreparedShellRegistration PrepareShellRegistration(IShell shell)
    {
        var endpointRouteBuilder = _endpointRouteBuilderAccessor.EndpointRouteBuilder;
        if (endpointRouteBuilder is null)
            throw new InvalidOperationException("Endpoint routing infrastructure is not available.");

        RefreshHostEndpoints();

        var settings = shell.ServiceProvider.GetRequiredService<ShellSettings>();
        _logger.LogDebug("Registering endpoints for shell '{Shell}' ({FeatureCount} config entries)",
            shell.Descriptor, settings.ConfigurationData.Count);

        var shellPathPrefix = GetPathPrefix(settings);
        var routePrefix = GetRoutePrefix(settings);
        var combinedPrefix = CombinePrefixes(shellPathPrefix, routePrefix);

        _logger.LogInformation("Shell '{Shell}' path prefix: '{PathPrefix}', route prefix: '{RoutePrefix}', combined: '{Combined}'",
            shell.Descriptor,
            shellPathPrefix ?? "(none)",
            routePrefix ?? "(none)",
            combinedPrefix ?? "(none)");

        var shellEndpointBuilder = new ShellEndpointRouteBuilder(
            endpointRouteBuilder,
            settings.Id,
            shell.Descriptor.Generation,
            settings,
            shell.ServiceProvider,
            combinedPrefix);

        var allFeatureDescriptors = shell.ServiceProvider.GetRequiredService<IEnumerable<ShellFeatureDescriptor>>().ToList();
        var featureContext = new ShellFeatureContext(settings, allFeatureDescriptors.AsReadOnly());

        var pipelineRegistration = (PipelineRegistration?)null;
        try
        {
            pipelineRegistration = RegisterShellMiddleware(settings, shell, allFeatureDescriptors, featureContext, shellPathPrefix);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to compose the middleware pipeline for shell '{Shell}' generation {Generation}; " +
                "rejecting the candidate generation.",
                shell.Descriptor, shell.Descriptor.Generation);
            throw;
        }

        var webFeatures = DiscoverWebFeatures(settings, allFeatureDescriptors);
        foreach (var (featureId, featureType) in webFeatures)
        {
            try
            {
                var feature = _featureFactory.CreateFeature<IWebShellFeature>(featureType, settings, featureContext);
                var beforeMapping = shellEndpointBuilder.GetRawEndpoints().ToHashSet();
                feature.MapEndpoints(shellEndpointBuilder, _environment);
                var mappedEndpoints = shellEndpointBuilder.GetRawEndpoints()
                    .Where(endpoint => !beforeMapping.Contains(endpoint))
                    .ToList();
                shellEndpointBuilder.AssignFeature(featureId, mappedEndpoints);

                _logger.LogDebug("Mapped endpoints for feature '{FeatureId}' in shell '{Shell}'",
                    featureId, shell.Descriptor);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to map endpoints for feature '{FeatureId}' in shell '{Shell}'",
                    featureId, shell.Descriptor);
                throw;
            }
        }

        var shellEndpoints = shellEndpointBuilder.GetEndpoints().ToList();

        foreach (var endpoint in shellEndpoints)
        {
            if (endpoint is RouteEndpoint routeEndpoint)
            {
                _logger.LogInformation("Registering endpoint for shell '{Shell}': {RoutePattern}",
                    shell.Descriptor, routeEndpoint.RoutePattern.RawText);
            }
        }

        var publication = _endpointDataSource.PrepareGeneration(
            settings.Id,
            shell.Descriptor.Generation,
            shellEndpoints);
        return new PreparedShellRegistration(publication, pipelineRegistration);
    }

    private static IEnumerable<(string FeatureId, Type FeatureType)> DiscoverWebFeatures(
        ShellSettings settings,
        IEnumerable<ShellFeatureDescriptor> allFeatureDescriptors)
    {
        var enabled = new HashSet<string>(settings.EnabledFeatures, StringComparer.OrdinalIgnoreCase);

        return allFeatureDescriptors
            .Where(d => d.StartupType is not null &&
                        typeof(IWebShellFeature).IsAssignableFrom(d.StartupType) &&
                        enabled.Contains(d.Id))
            .Select(d => (d.Id, d.StartupType!));
    }

    private static IEnumerable<(string FeatureId, Type FeatureType)> DiscoverMiddlewareFeatures(
        ShellSettings settings,
        IEnumerable<ShellFeatureDescriptor> allFeatureDescriptors)
    {
        var enabled = new HashSet<string>(settings.EnabledFeatures, StringComparer.OrdinalIgnoreCase);

        return allFeatureDescriptors
            .Where(d => d.StartupType is not null &&
                        typeof(IMiddlewareShellFeature).IsAssignableFrom(d.StartupType) &&
                        enabled.Contains(d.Id))
            .Select(d => (d.Id, d.StartupType!));
    }

    private PipelineRegistration? RegisterShellMiddleware(
        ShellSettings settings,
        IShell shell,
        IReadOnlyCollection<ShellFeatureDescriptor> allFeatureDescriptors,
        ShellFeatureContext featureContext,
        string? shellPathPrefix)
    {
        var appBuilder = _applicationBuilderAccessor.ApplicationBuilder;
        if (appBuilder is null)
        {
            _logger.LogDebug("IApplicationBuilder not available, skipping middleware registration for shell '{Shell}'", shell.Descriptor);
            return null;
        }

        var middlewareFeatures = new List<(string FeatureId, IMiddlewareShellFeature Feature)>();
        foreach (var (featureId, featureType) in DiscoverMiddlewareFeatures(settings, allFeatureDescriptors))
        {
            try
            {
                middlewareFeatures.Add((featureId, _featureFactory.CreateFeature<IMiddlewareShellFeature>(featureType, settings, featureContext)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to create middleware feature '{FeatureId}' for shell '{Shell}'", featureId, shell.Descriptor);
                throw;
            }
        }

        var applyAuthentication = ShellPipelineAuthentication.IsConfigured(shell.ServiceProvider);
        if (middlewareFeatures.Count == 0 && !applyAuthentication)
            return null;

        if (middlewareFeatures.Count > 0)
        {
            _logger.LogInformation("Registering middleware for {Count} feature(s) in shell '{Shell}'",
                middlewareFeatures.Count, shell.Descriptor);
        }

        if (applyAuthentication)
        {
            _logger.LogInformation(
                "Adding authentication and authorization at the head of the pipeline for shell '{Shell}'",
                shell.Descriptor);
        }

        // Stable sort: equal Order preserves feature-dependency (discovery) order.
        var orderedFeatures = middlewareFeatures.OrderBy(f => f.Feature.Order).ToList();

        // Compose a per-shell pipeline on a clone of the builder captured at MapShells() time.
        // Cloning keeps ServerFeatures available while leaving the built root pipeline untouched;
        // the shell's own provider becomes ApplicationServices so build-time middleware
        // construction resolves against the shell container.
        var builder = appBuilder.New();
        builder.ApplicationServices = shell.ServiceProvider;

        // The terminal rejoins the host pipeline through the continuation bound by the registry
        // on first Get. It must not blanket-reset the request path: deliberate Path rewrites made
        // by feature middleware belong to the request and flow downstream, exactly as they would
        // for middleware in the host pipeline.
        var continuation = new ShellPipelineContinuation();

        void ApplyPipeline(IApplicationBuilder target)
        {
            if (applyAuthentication)
                ShellPipelineAuthentication.Add(target);

            foreach (var (featureId, feature) in orderedFeatures)
            {
                try
                {
                    feature.UseMiddleware(target, _environment);
                    _logger.LogDebug("Registered middleware for feature '{FeatureId}' in shell '{Shell}'", featureId, shell.Descriptor);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Failed to register middleware for feature '{FeatureId}' in shell '{Shell}'", featureId, shell.Descriptor);
                    throw;
                }
            }
        }

        if (!string.IsNullOrEmpty(shellPathPrefix))
        {
            builder.Map(shellPathPrefix, branch =>
            {
                ApplyPipeline(branch);

                // Undo exactly what Map stripped — re-apply the matched prefix segment (in its
                // original request casing) — while preserving any Path rewrite feature middleware
                // made inside the branch. Downstream host middleware then sees the full path.
                branch.Run(context =>
                {
                    var pathBase = context.Request.PathBase.Value ?? string.Empty;
                    if (pathBase.EndsWith(shellPathPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        var matchedSegment = pathBase[^shellPathPrefix.Length..];
                        context.Request.PathBase = new PathString(pathBase[..^shellPathPrefix.Length]);
                        context.Request.Path = new PathString(matchedSegment + context.Request.Path.Value);
                    }
                    return continuation.Next(context);
                });
            });
            builder.Run(context => continuation.Next(context)); // requests outside the prefix skip the features and rejoin
        }
        else
        {
            ApplyPipeline(builder);
            builder.Run(context => continuation.Next(context));
        }

        return new PipelineRegistration(builder.Build(), continuation);
    }

    private void RefreshHostEndpoints()
    {
        var endpointRouteBuilder = _endpointRouteBuilderAccessor.EndpointRouteBuilder;
        if (endpointRouteBuilder is null)
            return;

        _endpointDataSource.SetHostEndpoints(
            endpointRouteBuilder.DataSources
                .SelectMany(dataSource => dataSource.Endpoints)
                .Where(endpoint => endpoint.Metadata.GetMetadata<ShellEndpointMetadata>() is null));
    }

    private static (ShellId ShellId, int Generation) GetGenerationKey(IShell shell) =>
        (new ShellId(shell.Descriptor.Name), shell.Descriptor.Generation);

    private sealed record PreparedShellRegistration(
        DynamicShellEndpointDataSource.ShellEndpointGenerationPublication Publication,
        PipelineRegistration? Pipeline);

    private sealed record PipelineRegistration(RequestDelegate Pipeline, ShellPipelineContinuation Continuation);

    private static string? GetPathPrefix(ShellSettings settings)
    {
        var path = settings.GetConfiguration("WebRouting:Path");
        if (path is null)
            return null;
        if (path == string.Empty)
            return null;

        var trimmedPath = path.Trim();
        if (!trimmedPath.StartsWith('/')) trimmedPath = "/" + trimmedPath;
        if (trimmedPath.EndsWith('/') && trimmedPath.Length > 1) trimmedPath = trimmedPath.TrimEnd('/');

        // "/" means root-mounted, i.e. no prefix scoping — and ASP.NET's Map rejects any
        // pathMatch ending in '/', so passing it through would throw during activation.
        return trimmedPath == "/" ? null : trimmedPath;
    }

    private static string? GetRoutePrefix(ShellSettings settings)
    {
        const string routePrefixKey = "WebRouting:RoutePrefix";
        if (settings.ConfigurationData.TryGetValue(routePrefixKey, out var prefix) && prefix is not null)
        {
            var prefixStr = prefix.ToString();
            if (string.IsNullOrWhiteSpace(prefixStr))
                return null;

            var trimmedPrefix = prefixStr.Trim();
            if (trimmedPrefix.StartsWith('/')) trimmedPrefix = trimmedPrefix.TrimStart('/');
            if (trimmedPrefix.EndsWith('/')) trimmedPrefix = trimmedPrefix.TrimEnd('/');
            return trimmedPrefix;
        }
        return null;
    }

    private static string? CombinePrefixes(string? shellPathPrefix, string? routePrefix)
    {
        if (string.IsNullOrWhiteSpace(shellPathPrefix) && string.IsNullOrWhiteSpace(routePrefix))
            return null;
        if (string.IsNullOrWhiteSpace(shellPathPrefix))
            return "/" + routePrefix;
        if (string.IsNullOrWhiteSpace(routePrefix))
            return shellPathPrefix;
        return $"{shellPathPrefix}/{routePrefix}";
    }
}
