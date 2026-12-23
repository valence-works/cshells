using CShells.Features;
using CShells.Lifecycle;

namespace CShells.Host;

// Readiness must also work on orchestrators that ignore Docker HEALTHCHECK.
// Run one check at a time. HTTP callers can only observe the last result.
internal sealed class ShellReadiness(IServiceScopeFactory scopes, IConfiguration configuration,
    IHostApplicationLifetime lifetime, ILogger<ShellReadiness> logger) : BackgroundService
{
    private volatile bool ready;
    public bool Ready => ready;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => started.TrySetResult());
        await started.Task.WaitAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        do
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var expired = timeout.Token.Register(() => ready = false);
            await CheckAsync(timeout.Token);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var registry = scope.ServiceProvider.GetRequiredService<IShellRegistry>();
            var catalog = scope.ServiceProvider.GetRequiredService<IRuntimeFeatureCatalog>();
            var names = configuration.GetSection("CShells:Shells").GetChildren().Select(shell => shell.Key);
            var snapshot = await catalog.GetSnapshotAsync(cancellationToken);
            var available = snapshot.FeatureDescriptors.Select(feature => feature.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var name in names)
            {
                var blueprint = await registry.GetBlueprintAsync(name, cancellationToken)
                    ?? throw new InvalidOperationException($"Shell '{name}' has no blueprint.");
                var settings = await blueprint.Blueprint.ComposeAsync(cancellationToken);
                var missing = settings.EnabledFeatures.Except(available, StringComparer.OrdinalIgnoreCase).ToArray();
                if (missing.Length > 0)
                    throw new InvalidOperationException($"Shell '{name}' has unavailable features: {string.Join(", ", missing)}.");
                await registry.GetOrActivateAsync(name, cancellationToken);
            }
            ready = !cancellationToken.IsCancellationRequested;
        }
        catch (Exception error)
        {
            ready = false;
            if (!cancellationToken.IsCancellationRequested)
                logger.LogError(error, "A configured shell could not be activated");
        }
    }
}
