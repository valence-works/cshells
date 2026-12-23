using CShells.Host;
using CShells.AspNetCore.Configuration;
using CShells.AspNetCore.Extensions;
using CShells.AspNetCore.Features;
using CShells.DependencyInjection;
using CShells.Features;
using CShells.Lifecycle;
using CShells.Nuplane;
using Nuplane;
using Nuplane.Loading;
using Nuplane.Loading.Hosting.Builder;
using Nuplane.Sources.Directory.Configuration;

if (args is ["--health-probe"])
{
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
    try
    {
        using var response = await client.GetAsync("http://127.0.0.1:8080/health/ready");
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
    {
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);
var profile = Path.Combine(builder.Environment.ContentRootPath, "profile");
var manifest = Path.Combine(profile, "profile-desired.json");
builder.Configuration.AddJsonFile(Path.Combine(profile, "shells.json"), optional: true)
    .AddEnvironmentVariables().AddCommandLine(args);
var allowStartup = File.Exists(Path.Combine(profile, "startup.json"));
// Keep the preflight manifest and strict lock under one launch's ownership for
// the entire runtime. A second replica needs its own writable store.
using var startupLease = allowStartup
    ? new FileStream(Path.Combine(Directory.CreateDirectory(Path.Combine(builder.Environment.ContentRootPath, ".nuplane")).FullName,
        "startup.lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
    : null;
using var packages = allowStartup
    ? await StartupPackages.ConfigureAsync(builder.Environment.ContentRootPath, profile)
    : new ConfigurationManager();
if (!allowStartup)
{
    packages.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Nuplane:FeedResolution:OfflineMode"] = "true",
        ["Nuplane:Reconciliation:EnableAutomaticReconciliation"] = "false",
        ["Nuplane:Reconciliation:StartupFailurePolicy"] = "FailHost",
        ["Nuplane:Loading:Enabled"] = "true",
        ["Nuplane:Loading:DefaultLoadMode"] = "HostIntegrated"
    });
    if (File.Exists(manifest))
    {
        packages.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Nuplane:Setup:Feeds:baked:DirectoryPath"] = Path.Combine(profile, "packages"),
            ["Nuplane:Setup:Feeds:baked:Directory:Role"] = "Cache",
            ["Nuplane:Setup:Feeds:baked:Directory:Watch"] = "false",
            ["Nuplane:Convergence:Manifest:Enabled"] = "true",
            ["Nuplane:Convergence:Manifest:Path"] = manifest,
            ["Nuplane:LockFile:Mode"] = "Strict",
            ["Nuplane:LockFile:Path"] = Path.Combine(profile, "nuplane.lock.json"),
            ["Nuplane:LockFile:FailOnHashMismatch"] = "true"
        });
    }
}
var nuplane = packages.GetSection("Nuplane");
builder.Services.AddNuplane(nuplane, options =>
{
    options.UseBasePath(builder.Environment.ContentRootPath);
    options.AddDirectoryFeedsFromConfiguration(nuplane);
    options.AutoloadPackages(nuplane.GetSection("Loading"));
});
builder.Services.Configure<LoadingOptions>(loading =>
{
    builder.Configuration.GetSection("Nuplane:Loading:SharedAssemblies").Bind(loading.SharedAssemblies);
    // Feature discovery and routing must see the host's contract types even when
    // a package brings its own copies. Keep any additional operator bindings.
    foreach (var contract in new[] { typeof(ShellFeatureAttribute), typeof(IWebShellFeature) })
    {
        var assembly = contract.Assembly.GetName();
        var token = Convert.ToHexString(assembly.GetPublicKeyToken() ?? []);
        var major = assembly.Version!.Major;
        if (!loading.SharedAssemblies.Any(entry =>
                string.Equals(entry.Name, assembly.Name, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entry.PublicKeyToken ?? "", token, StringComparison.OrdinalIgnoreCase) &&
                entry.MajorVersion == major))
            loading.SharedAssemblies.Add(new(assembly.Name!, token, major));
    }
});
builder.Services.AddCShellsAspNetCore(shells => shells
    .WithNuplaneFeatureDiscovery()
    .WithConfigurationProvider(builder.Configuration)
    .WithWebRouting(routing =>
    {
        routing.EnablePathRouting = true;
        routing.ExcludePaths = ["/health/live", "/health/ready"];
    }));

var app = builder.Build();
app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
var ready = false;
app.MapGet("/health/ready", async (HttpContext context, IShellRegistry registry, IRuntimeFeatureCatalog catalog,
    CancellationToken cancellationToken) =>
{
    // Only the container probe may trigger instance-wide activation. Other
    // callers see its last result without learning the shell inventory.
    if (context.Connection.RemoteIpAddress is not { } address || !System.Net.IPAddress.IsLoopback(address))
        return Volatile.Read(ref ready) ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503);
    var names = app.Configuration.GetSection("CShells:Shells").GetChildren().Select(shell => shell.Key).ToArray();
    try
    {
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
        Volatile.Write(ref ready, true);
        return Results.Ok(new { status = "ready" });
    }
    catch (Exception error) when (!cancellationToken.IsCancellationRequested)
    {
        Volatile.Write(ref ready, false);
        app.Logger.LogError(error, "A configured shell could not be activated");
        return Results.Json(new { status = "not-ready" }, statusCode: 503);
    }
});
app.MapShells();
await app.RunAsync();
return 0;
