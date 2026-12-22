using CShells.Lifecycle;
using Microsoft.Extensions.DependencyInjection;

namespace CShells.Tests.Integration.Lifecycle;

public class ShellLifecycleDisposalTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Singleton_LivesUntilItsOwnGenerationDrains(bool asyncDisposal)
    {
        await using var host = BuildHost(services =>
        {
            // Keyed registrations are absent from the lifecycle sequence. A factory returning
            // a subtype also prevents the planner from recovering a bad index by type.
            services.AddKeyedTransient<IShellInitializer, SyncResource>("other");
            services.AddKeyedTransient<IShellTerminator, SyncResource>("other");
            services.AddSingleton<Resource>(_ => asyncDisposal ? new AsyncResource() : new SyncResource());
            services.AddShellInitializer<Resource>(LifecyclePhase.Prepare, 0);
            services.AddShellTerminator<Resource>(LifecyclePhase.Prepare, 0);
        });
        var registry = host.GetRequiredService<IShellRegistry>();
        var first = await registry.GetOrActivateAsync("test");
        var original = first.ServiceProvider.GetRequiredService<Resource>();
        Assert.Equal(["initialize"], original.Events);

        ReloadResult reload;
        await using (var scope = first.BeginScope())
        {
            reload = await registry.ReloadAsync("test");
            Assert.Null(reload.Error);
            Assert.Same(original, scope.ServiceProvider.GetRequiredService<Resource>());
            Assert.Equal(["initialize"], original.Events);
        }

        var drained = await reload.Drain!.WaitAsync().WaitAsync(Timeout);
        Assert.Equal(original.GetType().Name, Assert.Single(drained.TerminatorResults).TerminatorTypeName);
        Assert.Equal(["initialize", "terminate", "dispose"], original.Events);
        var replacement = reload.NewShell!.ServiceProvider.GetRequiredService<Resource>();
        Assert.NotSame(original, replacement);
        Assert.Equal(["initialize"], replacement.Events);
        await DrainAsync(registry, reload.NewShell);
        Assert.Equal(["initialize", "terminate", "dispose"], replacement.Events);
    }

    [Theory]
    [InlineData(ServiceLifetime.Scoped)]
    [InlineData(ServiceLifetime.Transient)]
    public async Task ShortLivedComponents_AreDisposedOnceByTheirOwnScope(ServiceLifetime lifetime)
    {
        var instances = new List<SyncResource>();
        await using var host = BuildHost(services =>
        {
            services.Add(ServiceDescriptor.Describe(typeof(SyncResource), _ =>
            {
                var resource = new SyncResource();
                instances.Add(resource);
                return resource;
            }, lifetime));
            services.AddShellInitializer<SyncResource>();
            services.AddShellTerminator<SyncResource>();
        });
        var registry = host.GetRequiredService<IShellRegistry>();
        var shell = await registry.GetOrActivateAsync("test");
        Assert.Equal(["initialize", "dispose"], Assert.Single(instances).Events);

        await DrainAsync(registry, shell);
        Assert.Collection(instances,
            first => Assert.Equal(["initialize", "dispose"], first.Events),
            second => Assert.Equal(["terminate", "dispose"], second.Events));
    }

    [Fact]
    public async Task ResolvingLifecycleInterfaces_LeavesCallerOwnedInstanceAlive()
    {
        using var resource = new SyncResource();
        var services = new ServiceCollection();
        services.AddSingleton(resource);
        services.AddShellInitializer<SyncResource>();
        services.AddShellTerminator<SyncResource>();

        await using (var provider = services.BuildServiceProvider())
        {
            await using var scope = provider.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IShellInitializer>().InitializeAsync();
            await scope.ServiceProvider.GetRequiredService<IShellTerminator>().TerminateAsync();
        }

        Assert.Equal(["initialize", "terminate"], resource.Events);
    }

    [Theory]
    [InlineData("initialize")]
    [InlineData("cancel")]
    [InlineData("commit")]
    public async Task UnsuccessfulReload_OnlyDisposesTheCandidate(string failure)
    {
        using var cancellation = new CancellationTokenSource();
        var original = new AsyncResource();
        var candidate = new AsyncResource();
        await using var host = BuildHost(services =>
        {
            services.AddSingleton(sp => sp.GetRequiredService<IShell>().Descriptor.Generation == 1
                ? original : candidate);
            services.AddShellInitializer<AsyncResource>();
            if (failure == "commit")
                services.AddSingleton<IShellGenerationActivationParticipant, FailSecondCommit>();
        });
        var registry = host.GetRequiredService<IShellRegistry>();
        var active = await registry.GetOrActivateAsync("test");
        candidate.OnInitialize = async token =>
        {
            await Task.Yield();
            if (failure == "initialize")
                throw new ApplicationException("Initialization failed");
            if (failure == "cancel")
            {
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
            }
        };

        var result = await registry.ReloadAsync("test", cancellation.Token);
        if (failure == "cancel")
            Assert.Equal(cancellation.Token, Assert.IsType<OperationCanceledException>(result.Error).CancellationToken);
        else if (failure == "commit")
        {
            var error = Assert.IsType<ShellGenerationActivationException>(result.Error);
            Assert.Equal("Commit failed", Assert.IsType<ApplicationException>(error.InnerException).Message);
        }
        else
            Assert.Equal("Initialization failed", Assert.IsType<ApplicationException>(result.Error).Message);
        Assert.Same(active, registry.GetActive("test"));
        Assert.Equal(["initialize", "dispose"], candidate.Events);
        Assert.Equal(["initialize"], original.Events);
        await DrainAsync(registry, active);
        Assert.Equal(["initialize", "dispose"], original.Events);
    }

    private static ServiceProvider BuildHost(Action<IServiceCollection> configure) =>
        ShellRegistryActivateTests.BuildHost(builder => builder.AddShell("test", _ => { }), configure);

    private static async Task DrainAsync(IShellRegistry registry, IShell shell)
    {
        var drain = await registry.DrainAsync(shell);
        await drain.WaitAsync().WaitAsync(Timeout);
    }

    private abstract class Resource : IShellInitializer, IShellTerminator
    {
        public List<string> Events { get; } = [];
        public Func<CancellationToken, Task>? OnInitialize { get; set; }

        public Task InitializeAsync(CancellationToken cancellationToken = default)
        {
            Events.Add("initialize");
            return OnInitialize?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }

        public Task TerminateAsync(CancellationToken cancellationToken = default)
        {
            Events.Add("terminate");
            return Task.CompletedTask;
        }
    }

    private sealed class SyncResource : Resource, IDisposable
    {
        public void Dispose() => Events.Add("dispose");
    }

    private sealed class AsyncResource : Resource, IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            Events.Add("dispose");
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FailSecondCommit : IShellGenerationActivationParticipant
    {
        public Task PrepareAsync(IShell shell, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Commit(IShell shell)
        {
            if (shell.Descriptor.Generation == 2)
                throw new ApplicationException("Commit failed");
        }
        public void Complete(IShell shell) { }
        public void Rollback(IShell shell) { }
    }
}
