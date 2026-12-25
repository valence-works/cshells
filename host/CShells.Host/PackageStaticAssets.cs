using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;
using Microsoft.Extensions.Primitives;
using Nuplane.Abstractions;

namespace CShells.Host;

// The .NET SDK gives a package's wwwroot files their addresses when an application is built.
// This host receives packages after that, so it reads the same information from each package.
internal sealed class PackageStaticAssets(IActivePackageCatalog catalog, ILogger<PackageStaticAssets> logger)
    : IHostedService, IFileProvider
{
    private const string AssetFolder = "staticwebassets";
    private volatile Dictionary<string, FileInfo> files = [];

    // Runs after Nuplane has installed the packages and before the server accepts requests.
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        var snapshot = await catalog.GetActivePackagesAsync(cancellationToken);
        foreach (var package in snapshot.Packages)
        {
            if (!Directory.Exists(Path.Combine(package.InstallPath, AssetFolder)))
                continue;
            (string Address, FileInfo File)[] assets;
            try
            {
                assets = Read(package);
            }
            catch (Exception error)
            {
                // The package's features can still work, so do not stop the host.
                logger.LogError(error, "The static files of package {Package} are not served because their addresses could not be read", package.PackageId);
                continue;
            }
            foreach (var (address, file) in assets)
            {
                if (!file.Exists)
                    logger.LogWarning("Package {Package} lists {Address}, but does not contain {File}", package.PackageId, address, file.FullName);
                else if (!found.TryAdd(address, file))
                    logger.LogWarning("Package {Package} cannot serve {Address}: another file already uses that address", package.PackageId, address);
            }
        }
        files = found;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public IFileInfo GetFileInfo(string subpath) => files.TryGetValue(subpath.TrimStart('/'), out var file)
        ? new PhysicalFileInfo(file)
        : new NotFoundFileInfo(subpath);

    public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

    public IChangeToken Watch(string filter) => NullChangeToken.Singleton;

    // The SDK version and the target framework decide which of these maps a package contains.
    private static (string Address, FileInfo File)[] Read(ActivePackage package)
    {
        var build = Path.Combine(package.InstallPath, "build");

        // .NET 11
        var manifest = Directory.Exists(build) ? Directory.EnumerateFiles(build, "*.PackageAssets.json").FirstOrDefault() : null;
        if (manifest is not null)
        {
            using var json = File.OpenRead(manifest);
            return JsonSerializer.Deserialize<AssetManifest>(json)!.Endpoints
                .Where(endpoint => endpoint.Selectors is not { Length: > 0 })
                .Select(endpoint => (endpoint.Route, FileIn(package, endpoint.AssetFile)))
                .ToArray();
        }

        // .NET 9 and 10. A file packed under a fingerprinted name has its plain address only here.
        var endpoints = Path.Combine(build, "Microsoft.AspNetCore.StaticWebAssetEndpoints.props");
        if (File.Exists(endpoints))
            return XDocument.Load(endpoints).Descendants("StaticWebAssetEndpoint")
                .Where(endpoint => endpoint.Element("Selectors")?.Value is null or "" or "[]")
                .Select(endpoint => (endpoint.Attribute("Include")!.Value, FileIn(package, PathInPackage(endpoint.Element("AssetFile")?.Value))))
                .ToArray();

        // .NET 8 and earlier. Files keep their own names here, and older SDKs may list them as a wildcard.
        var assets = Path.Combine(build, "Microsoft.AspNetCore.StaticWebAssets.props");
        if (File.Exists(assets) && XDocument.Load(assets).Descendants("BasePath").FirstOrDefault() is { } basePath)
        {
            var folder = Path.Combine(package.InstallPath, AssetFolder);
            return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Select(path => ($"{basePath.Value.Trim('/')}/{Path.GetRelativePath(folder, path).Replace('\\', '/')}".TrimStart('/'),
                    new FileInfo(path)))
                .ToArray();
        }

        throw new InvalidOperationException("The package has no static file map in a format that this host knows.");
    }

    private static FileInfo FileIn(ActivePackage package, string path) =>
        new(Path.Combine(package.InstallPath, path.Replace('\\', '/')));

    // The endpoint map names a file by an MSBuild expression:
    // $([System.IO.Path]::GetFullPath('$(MSBuildThisFileDirectory)..\staticwebassets\css\site.css'))
    private static string PathInPackage(string? expression)
    {
        const string prefix = @"$([System.IO.Path]::GetFullPath('$(MSBuildThisFileDirectory)..\";
        const string suffix = "'))";
        return expression is not null && expression.StartsWith(prefix, StringComparison.Ordinal) && expression.EndsWith(suffix, StringComparison.Ordinal)
            ? expression[prefix.Length..^suffix.Length]
            : throw new InvalidOperationException($"The static file map has an unknown file expression: '{expression}'.");
    }

    // Endpoints with selectors are alternatives for the same address, such as a compressed copy.
    private sealed record AssetManifest(AssetEndpoint[] Endpoints);
    private sealed record AssetEndpoint(string Route, string AssetFile, JsonElement[]? Selectors);
}
