using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NuGet.Versioning;
using Nuplane;
using Nuplane.Abstractions;
using Nuplane.Sources.Directory.Configuration;

namespace CShells.Host;

internal static class StartupPackages
{
    private static readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);

    internal static async Task<ConfigurationManager> ConfigureAsync(string contentRoot, string profile)
    {
        var policy = await ReadAsync<StartupProfile>(Path.Combine(profile, "startup.json"));
        Validate(policy);
        var bakedPath = Path.Combine(profile, "nuplane.lock.json");
        var baked = await ReadAsync<PackageLockFile>(bakedPath);
        var bakedIds = baked.Packages.Select(entry => entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var store = Directory.CreateDirectory(Path.Combine(contentRoot, ".nuplane")).FullName;
        var manifestPath = Path.Combine(store, "startup-desired.json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(profile, "profile-desired.json")))!.AsObject();

        if (policy.Packages.Any(package => bakedIds.Contains(package.Id)))
            throw new InvalidOperationException("Startup packages cannot change a baked package.");

        foreach (var package in policy.Packages)
            manifest["packages"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
            {
                package.Id,
                package.Version,
                sourceHint = SourceName(package.SourceId)
            }, json));
        WriteAtomically(manifestPath, manifest);

        var settings = new Dictionary<string, string?>
        {
            ["Nuplane:Setup:Feeds:baked:DirectoryPath"] = Path.Combine(profile, "packages"),
            ["Nuplane:Setup:Feeds:baked:Directory:Role"] = "Cache",
            ["Nuplane:Setup:Feeds:baked:Directory:Watch"] = "false",
            ["Nuplane:FeedResolution:OfflineMode"] = "false",
            ["Nuplane:Convergence:Manifest:Enabled"] = "true",
            ["Nuplane:Convergence:Manifest:Path"] = manifestPath,
            ["Nuplane:LockFile:Mode"] = "Enforce",
            ["Nuplane:LockFile:Path"] = bakedPath,
            ["Nuplane:LockFile:FailOnHashMismatch"] = "true",
            ["Nuplane:Reconciliation:EnableAutomaticReconciliation"] = "false",
            ["Nuplane:Reconciliation:StartupFailurePolicy"] = "FailHost",
            ["Nuplane:Loading:Enabled"] = "true",
            ["Nuplane:Loading:DefaultLoadMode"] = "HostIntegrated"
        };
        foreach (var feed in policy.Feeds)
        {
            var key = $"Nuplane:Setup:Feeds:{SourceName(feed.Id)}";
            settings[key + ":ServiceIndex"] = feed.ServiceIndex;
            if (feed.CredentialVariable is { } variable)
            {
                if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(variable)))
                    throw new InvalidOperationException($"Supply the deployment credential variable {variable} before starting the host.");
                settings[key + ":Credentials"] = "secrets://env/" + variable;
            }
        }

        // Resolve with the baked pins enforced before loading packages into the host.
        using var preflight = new ConfigurationManager();
        preflight.AddInMemoryCollection(settings);
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var result = await NuplaneRestore.RestoreAsync(preflight, new NuplaneRestoreOptions
        {
            BasePath = contentRoot,
            RequirePinnedVersions = true,
            ConfigureBuilder = static (builder, configuration) => builder.AddDirectoryFeedsFromConfiguration(configuration)
        }, deadline.Token);
        if (result.Skipped)
            throw new InvalidOperationException($"Nuplane skipped the startup package restore ({result.SkipReason}).");
        if (result.IsDegraded || result.CredentialRefusedFeeds.Count != 0)
            throw new InvalidOperationException("Nuplane could not restore the startup package graph. " +
                $"Check the deployment credentials, feeds and package versions. Failed packages: {string.Join(", ", result.FailedPackages)}.");

        var now = DateTimeOffset.UtcNow;
        var active = result.ActivePackages.Select(package =>
        {
            if (package.FeedName is null || !IsArchiveHash(package.ArchiveHash))
                throw new InvalidOperationException($"Nuplane did not record archive provenance for '{package.PackageId}'.");
            return new PackageLockEntry(package.PackageId, package.Version, package.FeedName, package.ArchiveHash!, now);
        }).ToDictionary(package => package.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var entry in baked.Packages)
        {
            if (!active.TryGetValue(entry.Id, out var actual) ||
                !actual.Version.Equals(entry.Version, StringComparison.OrdinalIgnoreCase) || actual.Feed != entry.Feed || actual.Hash != entry.Hash)
                throw new InvalidOperationException($"The startup graph changed baked package '{entry.Id}'.");
            active[entry.Id] = entry;
        }

        foreach (var package in policy.Packages)
        {
            if (!active.TryGetValue(package.Id, out var actual) ||
                !actual.Version.Equals(package.Version, StringComparison.OrdinalIgnoreCase) || actual.Feed != SourceName(package.SourceId))
                throw new InvalidOperationException($"The startup graph did not resolve '{package.Id}' from its selected feed.");
        }

        var startupLock = Path.Combine(store, "startup.lock.json");
        WriteAtomically(startupLock, new PackageLockFile("2.0", now,
            active.Values.OrderBy(package => package.Id, StringComparer.OrdinalIgnoreCase).ToArray()));
        settings["Nuplane:LockFile:Path"] = startupLock;
        settings["Nuplane:LockFile:Mode"] = "Strict";
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(settings);
        return configuration;
    }

    private static void Validate(StartupProfile profile)
    {
        if (profile.Feeds is not { Length: > 0 } || profile.Packages is not { Length: > 0 })
            throw new InvalidOperationException("Startup requires named feeds and exact package versions.");

        var feeds = new HashSet<Guid>();
        foreach (var feed in profile.Feeds)
        {
            if (feed is null || feed.Id == Guid.Empty || !feeds.Add(feed.Id) ||
                !Uri.TryCreate(feed.ServiceIndex, UriKind.Absolute, out var url) ||
                url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length != 0 ||
                url.Query.Length != 0 || url.Fragment.Length != 0 ||
                (feed.CredentialVariable is { } variable &&
                 !System.Text.RegularExpressions.Regex.IsMatch(variable, @"\A[A-Za-z_][A-Za-z0-9_]*\z")))
                throw new InvalidOperationException("Use unique HTTPS feeds and deployment credential names.");
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in profile.Packages)
        {
            if (package is null || !feeds.Contains(package.SourceId) || string.IsNullOrWhiteSpace(package.Id) ||
                !ids.Add(package.Id) || !NuGetVersion.TryParse(package.Version, out _))
                throw new InvalidOperationException("Use unique startup packages with known feeds and exact versions.");
        }
    }

    private static bool IsArchiveHash(string? value)
    {
        Span<byte> digest = stackalloc byte[SHA512.HashSizeInBytes];
        return value is not null && value.StartsWith("sha512:", StringComparison.Ordinal)
            && Convert.TryFromBase64String(value[7..], digest, out var length) && length == digest.Length;
    }

    private static string SourceName(Guid id) => $"runtime-{id:N}";

    private static async Task<T> ReadAsync<T>(string path) =>
        JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(path), json)
        ?? throw new InvalidOperationException("The startup profile could not be read.");

    private static void WriteAtomically<T>(string path, T value)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(value, json));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private sealed record StartupProfile(StartupFeed[] Feeds, StartupPackage[] Packages);
    private sealed record StartupFeed(Guid Id, string ServiceIndex, string? CredentialVariable);
    private sealed record StartupPackage(Guid SourceId, string Id, string Version);
}
