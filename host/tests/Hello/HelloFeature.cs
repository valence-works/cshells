using CShells.AspNetCore.Features;
using CShells.Features;
using CShells.Lifecycle;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CShells.Host.Tests;

// A catch-all route must not hide package files. Razor's asp-append-version needs them in the web root.
[ShellFeature("CatchAll")]
public sealed class CatchAllFeature : IWebShellFeature
{
    public void ConfigureServices(IServiceCollection services) { }

    public void MapEndpoints(IEndpointRouteBuilder endpoints, IHostEnvironment? environment)
        => endpoints.MapGet("/{**path}", (IWebHostEnvironment host) =>
            $"hello.css in web root: {host.WebRootFileProvider.GetFileInfo("_content/CShells.Host.Tests.Hello/hello.css").Exists}");
}

[ShellFeature("Hello")]
public sealed class HelloFeature : IWebShellFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
        if (Environment.GetEnvironmentVariable("TEST_SLOW_SHELL") == "1")
            services.AddTransient<IShellInitializer, SlowInitializer>();
    }

    private sealed class SlowInitializer : IShellInitializer
    {
        public Task InitializeAsync(CancellationToken cancellationToken = default)
            => Task.Delay(TimeSpan.FromSeconds(11), cancellationToken);
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints, IHostEnvironment? environment)
        => endpoints.MapGet("/hello", () => "Hello from a NuGet feature.");
}
