using System.Runtime.Loader;
using CShells.DependencyInjection;
using CShells.Features;
using Microsoft.Extensions.DependencyInjection;

namespace CShells.Tests.Unit.Features;

public class HostFeatureAssemblyProviderTests
{
    [Fact]
    public void LoadHostAssembly_IgnoresCollectibleContextualReflection()
    {
        var hostAssembly = typeof(CShellsBuilder).Assembly;
        var context = new AssemblyLoadContext("isolated dependency", isCollectible: true);
        try
        {
            context.LoadFromAssemblyPath(hostAssembly.Location);
            using var scope = context.EnterContextualReflection();

            // Exercise the fallback directly even if a previous test warmed the host lookup.
            var resolved = FeatureAssemblyResolver.LoadHostAssembly(hostAssembly.GetName());

            Assert.Same(hostAssembly, resolved);
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public async Task HostDiscoveryIgnoresCollectibleCopyWhileExplicitDiscoveryKeepsIt()
    {
        const string name = "CShells.DynamicFeatureFixture";
        var context = new AssemblyLoadContext("isolated feature", isCollectible: true);
        try
        {
            var plugin = context.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, name + ".dll"));
            var services = new ServiceCollection();
            using var provider = services.BuildServiceProvider();

            var host = new CShellsBuilder(services);
            var assemblies = await host.BuildFeatureAssembliesAsync(provider);
            var hostCopy = Assert.Single(assemblies, assembly => assembly.GetName().Name == name);
            Assert.Same(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(hostCopy));

            var configured = new CShellsBuilder(services).WithAssemblies(plugin);
            Assert.Same(plugin, Assert.Single(await configured.BuildFeatureAssembliesAsync(provider)));
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public async Task GetAssembliesAsync_MatchesSharedHostResolutionAlgorithm()
    {
        var provider = new HostFeatureAssemblyProvider();
        using var serviceProvider = new ServiceCollection().BuildServiceProvider();

        var expected = FeatureAssemblyResolver.ResolveHostAssemblies().Select(assembly => assembly.FullName).ToArray();
        var actual = (await provider.GetAssembliesAsync(serviceProvider)).Select(assembly => assembly.FullName).ToArray();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task ResolveAssembliesAsync_DeduplicatesRepeatedHostProviderContributions()
    {
        IFeatureAssemblyProvider[] providers = [new HostFeatureAssemblyProvider(), new HostFeatureAssemblyProvider()];
        using var serviceProvider = new ServiceCollection().BuildServiceProvider();

        var expected = (await new HostFeatureAssemblyProvider().GetAssembliesAsync(serviceProvider)).Select(assembly => assembly.FullName).Distinct().ToArray();
        var actual = (await FeatureAssemblyResolver.ResolveAssembliesAsync(providers, serviceProvider)).Select(assembly => assembly.FullName).ToArray();

        Assert.Equal(expected, actual);
    }
}
