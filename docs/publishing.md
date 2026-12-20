# Publishing CShells packages

The [Packages workflow](../.github/workflows/publish.yml) builds, tests and packs the same set of packages for both feeds.

| Trigger | Version | Destination |
| --- | --- | --- |
| Push to `main` or manual run with no input | Base version plus `-preview.<run number>` | Feedz |
| Publish a GitHub release | Release tag with any leading `v` removed | Feedz and NuGet.org |
| Manual run from `main` with `nuget_retry_run_id` | Original release artifacts | NuGet.org only |

## NuGet trusted publishing

The `nuget` GitHub environment allows the `main` branch and tags matching `*.*.*`. Set its `NUGET_USER` variable to the personal NuGet profile name that created the [trusted publishing policy](https://www.nuget.org/account/TrustedPublishing). If an organization owns the packages, select it as the policy owner.

| NuGet policy field | Value |
| --- | --- |
| Repository owner | `valence-works` |
| Repository | `cshells` |
| Workflow file | `publish.yml` |
| Environment | `nuget` |
| Package scope | New versions of existing packages matching `CShells*` |

Only the NuGet deployment job can request a GitHub OIDC token. [NuGet/login](https://github.com/NuGet/login) exchanges that token for a temporary key used by the push step. Feedz continues to use its own credential.

## Retry a failed NuGet deployment

From [Actions → Packages](https://github.com/valence-works/cshells/actions/workflows/publish.yml), choose **Run workflow**, select `main` and enter the numeric ID of the original failed release run in `nuget_retry_run_id`. The ID is the number following `/actions/runs/` in the run URL.

The workflow checks the original NuGet job failure and verifies that the published tag still resolves to the same commit. It downloads the original `nuget-packages` artifact, retained for seven days, and skips package versions already published. A retry leaves the release tag and Feedz packages untouched. Confirm all package versions are available on NuGet.org after indexing.
