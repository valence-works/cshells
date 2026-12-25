# CShells Host

Use the non-root .NET 10 image `ghcr.io/valence-works/cshells-host:0.0.36` on Linux ARM64 or AMD64. Pin its index digest when building a distribution. The host listens on port 8080. Docker health runs `--health-probe` against `/health/ready`, which reports the last background check. The host checks feature discovery and activates configured shells independently of Docker. Health requests never list or activate shells. A routed application request can activate a cold shell. `/health/live` only checks the process.

## Build a profile

Copy shell settings to `/app/profile/shells.json`. To include packages, put the original archives in `/app/profile/packages` alongside a Nuplane desired manifest and lock at `/app/profile/profile-desired.json` and `/app/profile/nuplane.lock.json`. The directory feed is named `baked`. Startup is offline by default and enforces the locked archive hashes.

The `io.valenceworks.image-profile` image labels describe the base. Contract `2` uses `tfm` and `deps` for the target framework and published dependency file. Only the comma-separated NuGet IDs in `provided` are guaranteed to extensions. Read their versions from the file's package libraries. The host shares those assemblies with Nuplane even when an extension carries its own copies.

## CSS, JavaScript and images in packages

Put these files in the `wwwroot` folder of a project that uses `Microsoft.NET.Sdk.Razor`, then pack it. The host serves them at `/_content/<PackageId>/`, the address the .NET SDK also uses:

```html
<link rel="stylesheet" href="~/_content/Example.Reports/css/site.css" asp-append-version="true" />
<link rel="stylesheet" href="~/_content/Example.Reports/Example.Reports.bundle.scp.css" />
```

The second line loads the package's scoped CSS (`.cshtml.css` and `.razor.css` files). Packages packed with an SDK older than .NET 9 only offer it under the fingerprinted file name inside the package.

The address is the same for every shell and does not include a shell's path. Anyone who can reach the host can read these files, without signing in and even when no shell enables the package's features.

## Optional startup packages

An explicit `/app/profile/startup.json` enables additional packages. Include the baked manifest and lock even when their package lists are empty. This example requests one package from an approved HTTPS feed.

```json
{
  "feeds": [
    {
      "id": "23456789-0000-0000-0000-000000000001",
      "serviceIndex": "https://packages.example.org/v3/index.json",
      "credentialVariable": "EXTENSIONS_FEED"
    }
  ],
  "packages": [
    {
      "sourceId": "23456789-0000-0000-0000-000000000001",
      "id": "Example.Reports",
      "version": "1.2.3"
    }
  ]
}
```

Omit `credentialVariable` for a public feed. Supply private credentials through the named deployment environment variable. Use `username:password` for feeds requiring both fields. A bare token uses a placeholder username. Startup requires feed connectivity and a writable `/app/.nuplane` dedicated to one replica. The host holds an exclusive startup lease until exit. Nuplane resolves additions under the baked pins, then the host checks versions, sources and hashes before loading from a combined strict lock. It refuses to replace a baked package.

Only enable feeds you trust to supply executable code. The startup lock records the bytes resolved on that launch. For reproducible deployments across fresh replicas, use a feed that enforces immutable versions or bake the extensions into the image.

## Verify and publish

Run `bash host/tests/check.sh` with Docker Buildx, .NET 10, Skopeo, OpenSSL and jq, with outbound access to package and image registries. The test uses a complete feature dependency graph and checks an offline route, duplicate operator settings and both rejected and successful startup policies through an isolated HTTPS feed. The Stock host workflow runs on both architectures. Dispatch it from main to publish a new immutable version. Each native job tests the exact OCI layout it hands to the publisher. Only the publishing job can write to GHCR. It checks the platform and revision, uploads both manifests by digest and assembles the release index. The CShells repository needs Actions write access to the existing GHCR package. Update the workflow version and the package references and locks together for a runtime upgrade.

The host and startup package code derive from [Nuplane Image Builder](https://github.com/valence-works/nuplane-image-builder/tree/db86fadd92aea38d9d0711acade0e4205cb73fc2) and [Rivetline](https://github.com/valence-works/rivetline/tree/76e8859). See the [MIT notice](LICENSE).
