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
    private const string AssetFolderInMap = @"$(MSBuildThisFileDirectory)..\staticwebassets\";
    private volatile Dictionary<string, FileInfo> files = [];

    // Runs after Nuplane has installed the packages and before the server accepts requests.
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        var snapshot = await catalog.GetActivePackagesAsync(cancellationToken);
        foreach (var package in snapshot.Packages)
        foreach (var (address, file) in Read(package))
        {
            if (!file.Exists)
                logger.LogWarning("Package {Package} lists {Address}, but does not contain {File}", package.PackageId, address, file.FullName);
            else if (!found.TryAdd(address, file))
                logger.LogWarning("Package {Package} cannot serve {Address}: another file already uses that address", package.PackageId, address);
        }
        files = found;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public IFileInfo GetFileInfo(string subpath) => files.TryGetValue(subpath.TrimStart('/'), out var file)
        ? new PhysicalFileInfo(file)
        : new NotFoundFileInfo(subpath);

    public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

    public IChangeToken Watch(string filter) => NullChangeToken.Singleton;

    private static IEnumerable<(string Address, FileInfo File)> Read(ActivePackage package)
    {
        var folder = Path.Combine(package.InstallPath, AssetFolder);
        if (!Directory.Exists(folder))
            return [];

        // SDKs since .NET 9 record every address, including the plain name of a file packed under a fingerprinted one.
        var map = Path.Combine(package.InstallPath, "build", "Microsoft.AspNetCore.StaticWebAssetEndpoints.props");
        if (File.Exists(map))
            return
            [
                .. from endpoint in XDocument.Load(map).Descendants("StaticWebAssetEndpoint")
                   // Endpoints with selectors are alternatives, such as a compressed copy, for the same address.
                   where endpoint.Element("Selectors")?.Value is null or "" or "[]"
                   select (endpoint.Attribute("Include")!.Value, new FileInfo(Path.Combine(folder, AssetPath(endpoint))))
            ];

        return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => ($"_content/{package.PackageId}/{Path.GetRelativePath(folder, path).Replace('\\', '/')}", new FileInfo(path)));
    }

    // The map holds an MSBuild expression: $([System.IO.Path]::GetFullPath('$(MSBuildThisFileDirectory)..\staticwebassets\css\site.css'))
    private static string AssetPath(XElement endpoint)
    {
        var expression = endpoint.Element("AssetFile")?.Value ?? "";
        var start = expression.IndexOf(AssetFolderInMap, StringComparison.OrdinalIgnoreCase);
        var end = expression.LastIndexOf("'))", StringComparison.Ordinal);
        if (start < 0 || end < start)
            throw new InvalidOperationException($"The static asset map has an unknown file expression: '{expression}'.");
        return expression[(start + AssetFolderInMap.Length)..end].Replace('\\', '/');
    }
}
