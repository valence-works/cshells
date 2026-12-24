using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using CShells.AspNetCore.Configuration;
using CShells.AspNetCore.Extensions;
using CShells.AspNetCore.Features;
using CShells.DependencyInjection;
using CShells.Features;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CShells.Tests.Integration.AspNetCore;

/// <summary>
/// Host-level coverage for authentication inside the per-shell pipeline. Reproduces the
/// modular-host order used by Elsa: <c>MapShells()</c> runs before the host's
/// <c>UseAuthentication</c>/<c>UseAuthorization</c>, so shell feature middleware that
/// inspects <c>HttpContext.User</c> only sees an authenticated principal if CShells itself
/// composed those middleware at the head of the shell pipeline.
/// </summary>
public class ShellPipelineAuthenticationTests
{
    [Fact(DisplayName = "Authenticated request to a protected shell endpoint is served")]
    public async Task AuthenticatedRequest_ToProtectedShellEndpoint_IsServed()
    {
        await using var host = new ShellAuthHost();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/secured/resource");
        request.Headers.Add(TestHeaderAuthHandler.HeaderName, "alice");
        using var response = await host.Client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        Assert.Equal("alice", await response.Content.ReadAsStringAsync());
    }

    [Fact(DisplayName = "Anonymous request to a protected shell endpoint is 401")]
    public async Task AnonymousRequest_ToProtectedShellEndpoint_IsUnauthorized()
    {
        await using var host = new ShellAuthHost();

        using var response = await host.Client.GetAsync("/secured/resource");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact(DisplayName = "A shell without authentication configured serves anonymous requests")]
    public async Task ShellWithoutAuthentication_ServesAnonymousRequests()
    {
        await using var host = new ShellAuthHost();

        using var response = await host.Client.GetAsync("/open/resource");

        response.EnsureSuccessStatusCode();
        Assert.Equal("open", await response.Content.ReadAsStringAsync());
    }

    [Fact(DisplayName = "Injected UseAuthorization denies anonymous access when the host omits it")]
    public async Task AnonymousRequest_AuthorizedEndpoint_WithoutHostUseAuthorization_IsUnauthorized()
    {
        await using var host = new EndpointAuthHost();

        using var response = await host.Client.GetAsync("/api/secret");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact(DisplayName = "Injected UseAuthorization serves an authenticated request when the host omits it")]
    public async Task AuthenticatedRequest_AuthorizedEndpoint_WithoutHostUseAuthorization_IsServed()
    {
        await using var host = new EndpointAuthHost();

        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/secret");
        request.Headers.Add(TestHeaderAuthHandler.HeaderName, "bob");
        using var response = await host.Client.SendAsync(request);

        response.EnsureSuccessStatusCode();
        Assert.Equal("bob", await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// Modular host: <c>MapShells()</c> first, host authentication afterwards. Protected
    /// endpoints live in the <c>secured</c> shell; the <c>open</c> shell has no auth feature.
    /// </summary>
    private sealed class ShellAuthHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public ShellAuthHost()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseTestServer();
            builder.Services.AddAuthentication();
            builder.Services.AddAuthorization();
            builder.Services.AddCShellsAspNetCore(cshells => cshells
                .WithAuthenticationAndAuthorization()
                .WithAssemblyContaining<ProtectedShellFeature>()
                .AddShell("secured", shell => shell
                    .WithFeature<ProtectedShellFeature>()
                    .WithConfiguration("WebRouting:Path", "secured"))
                .AddShell("open", shell => shell
                    .WithFeature<AnonymousShellFeature>()
                    .WithConfiguration("WebRouting:Path", "open")));

            _app = builder.Build();
            _app.MapShells();
            // Same order as Elsa.ModularServer.Web: host auth is too late for shell middleware.
            _app.UseAuthentication();
            _app.UseAuthorization();
            _app.Start();

            Client = _app.GetTestClient();
        }

        public HttpClient Client { get; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    /// <summary>
    /// Shell with schemes and authorization but no middleware feature. The host does not
    /// call <c>UseAuthorization</c>, so a 401 on <c>RequireAuthorization</c> can only come
    /// from the pipeline CShells composed.
    /// </summary>
    private sealed class EndpointAuthHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        public EndpointAuthHost()
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseTestServer();
            builder.Services.AddAuthentication();
            builder.Services.AddAuthorization();
            builder.Services.AddCShellsAspNetCore(cshells => cshells
                .WithAuthenticationAndAuthorization()
                .WithAssemblyContaining<AuthorizedEndpointFeature>()
                .AddShell("api", shell => shell
                    .WithFeature<AuthorizedEndpointFeature>()
                    .WithConfiguration("WebRouting:Path", "api")));

            _app = builder.Build();
            _app.MapShells();
            _app.Start();

            Client = _app.GetTestClient();
        }

        public HttpClient Client { get; }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}

[ShellFeature("ProtectedShell")]
public sealed class ProtectedShellFeature : IWebShellFeature, IMiddlewareShellFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
        services
            .AddAuthentication(TestHeaderAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>(
                TestHeaderAuthHandler.SchemeName, _ => { });
        services.AddAuthorization();
    }

    public void UseMiddleware(IApplicationBuilder app, IHostEnvironment? environment)
    {
        // Mirrors Elsa HttpFeature/UseWorkflows: authorize from HttpContext.User inside
        // shell middleware, which runs at MapShells() — before host UseAuthentication.
        app.Use(async (context, next) =>
        {
            if (context.User.Identity?.IsAuthenticated != true)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await next();
        });
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints, IHostEnvironment? environment) =>
        endpoints.MapGet("/resource", (HttpContext context) =>
            Results.Text(context.User.Identity?.Name ?? "anon")).RequireAuthorization();
}

[ShellFeature("AuthorizedEndpoint")]
public sealed class AuthorizedEndpointFeature : IWebShellFeature
{
    public void ConfigureServices(IServiceCollection services)
    {
        services
            .AddAuthentication(TestHeaderAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>(
                TestHeaderAuthHandler.SchemeName, _ => { });
        services.AddAuthorization();
    }

    public void MapEndpoints(IEndpointRouteBuilder endpoints, IHostEnvironment? environment) =>
        endpoints.MapGet("/secret", (HttpContext context) =>
            Results.Text(context.User.Identity?.Name ?? "anon")).RequireAuthorization();
}

[ShellFeature("AnonymousShell")]
public sealed class AnonymousShellFeature : IWebShellFeature, IMiddlewareShellFeature
{
    public void ConfigureServices(IServiceCollection services) { }

    public void UseMiddleware(IApplicationBuilder app, IHostEnvironment? environment) =>
        app.Use(async (context, next) =>
        {
            // Serve inside the shell pipeline so the request never reaches the host's
            // UseAuthentication (registered after MapShells, as in Elsa.ModularServer.Web).
            // That host middleware resolves IAuthenticationHandlerProvider from the shell
            // scope, which has no IAuthenticationSchemeProvider when the shell never
            // called AddAuthentication.
            if (HttpMethods.IsGet(context.Request.Method)
                && context.Request.Path == "/resource")
            {
                context.Response.StatusCode = StatusCodes.Status200OK;
                await context.Response.WriteAsync("open");
                return;
            }

            await next();
        });

    public void MapEndpoints(IEndpointRouteBuilder endpoints, IHostEnvironment? environment) =>
        endpoints.MapGet("/resource", () => Results.Text("open"));
}

public sealed class TestHeaderAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "TestHeader";
    public const string HeaderName = "X-Test-User";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(HeaderName, out var values) || string.IsNullOrWhiteSpace(values))
            return Task.FromResult(AuthenticateResult.NoResult());

        var identity = new ClaimsIdentity(Scheme.Name);
        identity.AddClaim(new Claim(ClaimTypes.Name, values.ToString()!));
        return Task.FromResult(AuthenticateResult.Success(
            new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}
