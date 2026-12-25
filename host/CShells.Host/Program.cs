using CShells.Host;
using CShells.AspNetCore.Configuration;
using CShells.AspNetCore.Extensions;
using CShells.AspNetCore.Features;
using CShells.DependencyInjection;
using CShells.Features;
using CShells.Nuplane;
using Microsoft.Extensions.FileProviders;
using Nuplane;
using Nuplane.Loading;
using Nuplane.Loading.Hosting.Builder;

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
var lockPath = Path.Combine(profile, "nuplane.lock.json");
var archives = Path.Combine(profile, "packages");
var hasManifest = File.Exists(manifest);
if (hasManifest != File.Exists(lockPath) || (!hasManifest && (allowStartup || Directory.Exists(archives))))
    throw new InvalidOperationException("A package profile requires both profile-desired.json and nuplane.lock.json.");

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
    if (hasManifest)
    {
        packages.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Nuplane:Setup:Feeds:baked:Trust"] = "Trusted",
            ["Nuplane:Setup:Feeds:baked:DirectoryPath"] = archives,
            ["Nuplane:Setup:Feeds:baked:Directory:Role"] = "Cache",
            ["Nuplane:Setup:Feeds:baked:Directory:Watch"] = "false",
            ["Nuplane:DesiredState:Manifest:Enabled"] = "true",
            ["Nuplane:DesiredState:Manifest:Path"] = manifest,
            ["Nuplane:LockFile:Mode"] = "Strict",
            ["Nuplane:LockFile:Path"] = lockPath,
            ["Nuplane:LockFile:FailOnHashMismatch"] = "true"
        });
    }
}
var nuplane = packages.GetSection("Nuplane");
builder.Services.AddNuplane(nuplane, options =>
{
    options.UseBasePath(builder.Environment.ContentRootPath);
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

builder.Services.AddSingleton<PackageStaticAssets>();
builder.Services.AddHostedService(services => services.GetRequiredService<PackageStaticAssets>());
builder.Services.AddSingleton<ShellReadiness>();
builder.Services.AddHostedService(services => services.GetRequiredService<ShellReadiness>());
var app = builder.Build();
var packageAssets = app.Services.GetRequiredService<PackageStaticAssets>();
// asp-append-version looks files up in the web root.
app.Environment.WebRootFileProvider = new CompositeFileProvider(app.Environment.WebRootFileProvider, packageAssets);
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = packageAssets,
    // The package author chose to publish these files, so serve every type.
    ServeUnknownFileTypes = true,
    DefaultContentType = "application/octet-stream"
});
// Match routes after static files. Otherwise a feature's catch-all route hides them.
app.UseRouting();
app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", (ShellReadiness check) =>
    check.Ready ? Results.Ok(new { status = "ready" }) : Results.StatusCode(503));
app.MapShells();
await app.RunAsync();
return 0;
