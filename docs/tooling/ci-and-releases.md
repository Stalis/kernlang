# CI and Releases

Build verification, NuGet packaging, NuGet.org publishing, and GitHub release creation are automated by [`.github/workflows/ci-release.yml`](../../.github/workflows/ci-release.yml) (`CI and release`).

> [!NOTE]
> Local and CI build outputs are written under `artifacts/` (such as `artifacts/packages/*.nupkg` and `artifacts/NuGet.Config`). The `/artifacts/` directory is gitignored in `.gitignore` and is **not** part of the committed repository state.

## Triggers

| Event | Filter | Jobs Run |
| --- | --- | --- |
| `push` | Branch `main` | `packages` only |
| `push` | Tag matching `v*` | `packages` -> `publish_nuget` -> `release` |
| `pull_request` | All PRs | `packages` only |
| `workflow_dispatch` | Manual dispatch | `packages` only |

Top-level workflow permissions default to `contents: read`. Elevated permissions are scoped per job.

## Workflow Diagram

```mermaid
flowchart TD
    T["Trigger: push (main / v*), pull_request, workflow_dispatch"] --> P["packages: Build and test packages (ubuntu-latest, 30 min)"]
    P --> P1["Checkout (fetch-depth: 0) & setup .NET 8.0.x"]
    P1 --> P2["Check package versions (Compiler == SDK, tag == vVersion)"]
    P2 --> P3["Verify release commit is on main (v* tag pushes only)"]
    P3 --> P4["Run Lexer & Parser tests (Release)"]
    P4 --> P5["Run HelloWorld end-to-end MSBuild tests"]
    P5 --> P6["Pack Kern.Compiler & Kern.Sdk into artifacts/packages"]
    P6 --> P7["Install Kern.Compiler tool & run tests/Cli/test_cli.py"]
    P7 --> P8["Run tests/Sdk/test_sdk.py & test_references.py"]
    P8 --> P9["Upload artifact kern-packages-SHA (14 days)"]
    P9 --> G{"push on refs/tags/v*?"}
    G -->|No| D["Done (CI only)"]
    G -->|Yes| N["publish_nuget: Publish to NuGet.org (15 min, id-token: write)"]
    N --> N1["Download kern-packages-SHA & verify .nupkg files"]
    N1 --> N2["Verify vars.NUGET_USER & NuGet/login@v1 (OIDC)"]
    N2 --> N3["Push Kern.Compiler & Kern.Sdk to api.nuget.org"]
    N3 --> R["release: Publish GitHub release (contents: write)"]
    R --> R1["Download kern-packages-SHA & generate SHA256SUMS.txt"]
    R1 --> R2["Create/update draft release with assets (refuse if published)"]
    R2 --> R3["Publish release (--draft=false)"]
```

## Jobs

### 1. `packages` — Build and test packages

- **Runner / timeout**: `ubuntu-latest`, `30` minutes
- **Permissions**: inherits `contents: read`
- **Steps**:
  1. `actions/checkout@v6` with `fetch-depth: 0` (full history required for the ancestor check on tag pushes) and `actions/setup-dotnet@v4` with `dotnet-version: '8.0.x'`.
  2. **Check package versions**: reads `<Version>` from both `src/Kern.Compiler/Kern.Compiler.csproj` and `src/Kern.Sdk/Kern.Sdk.csproj` via `dotnet msbuild -getProperty:Version`. Fails if they differ, or if a tag push does not equal `v<version>`. Exports `KERN_VERSION` to `$GITHUB_ENV`.
  3. **Verify release commit is on `main`** *(only on `push` to `refs/tags/v*`)*: fetches `origin/main` and runs `git merge-base --is-ancestor "$GITHUB_SHA" origin/main` so releases can only be tagged from `main`.
  4. **Test lexer and parser**: runs `Lexer.csproj` and `Parser.csproj` in `Release` configuration.
  5. **Test compiler end to end**: runs `dotnet msbuild tests/HelloWorld/HelloWorld.proj`.
  6. **Build tool and SDK packages**: packs `Kern.Compiler.csproj` and `Kern.Sdk.csproj` in `Release` configuration into `$GITHUB_WORKSPACE/artifacts/packages`. (Remember: `Kern.Sdk` bundles `Kern.Compiler` in `tools/` rather than referencing it as a NuGet dependency.)
  7. **Install and test packaged tool**: writes `$GITHUB_WORKSPACE/artifacts/NuGet.Config` pointing at `./packages`, installs `Kern.Compiler` version `$KERN_VERSION` to `$RUNNER_TEMP/kern-tool`, and runs `python3 tests/Cli/test_cli.py "$RUNNER_TEMP/kern-tool/kern"`.
  8. **Test packaged SDK and .NET interop**: runs `python3 tests/Sdk/test_sdk.py` and `python3 tests/Sdk/test_references.py` against `$GITHUB_WORKSPACE/artifacts/packages`.
  9. **Upload NuGet packages**: uploads `artifacts/packages/*.nupkg` as artifact `kern-packages-${{ github.sha }}` (`if-no-files-found: error`, `retention-days: 14`).

### 2. `publish_nuget` — Publish packages to NuGet.org

- **Needs**: `packages`
- **Condition**: `github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v')`
- **Runner / timeout**: `ubuntu-latest`, `15` minutes
- **Permissions**: `contents: read`, `id-token: write` (for NuGet trusted publishing via OIDC)
- **Concurrency**: group `kern-nuget-${{ github.ref }}`, `cancel-in-progress: false`
- **Steps**:
  1. Sets up `.NET 8.0.x` and downloads `kern-packages-${{ github.sha }}` into `packages/`.
  2. Confirms both `Kern.Compiler.<version>.nupkg` and `Kern.Sdk.<version>.nupkg` exist.
  3. Verifies repository variable `vars.NUGET_USER` is non-empty (must be the NuGet username that created the trusted publishing policy).
  4. Authenticates via `NuGet/login@v1` using `user: ${{ vars.NUGET_USER }}` to obtain a short-lived `NUGET_API_KEY`.
  5. Pushes both packages to `https://api.nuget.org/v3/index.json`.

### 3. `release` — Publish GitHub release

- **Needs**: `[packages, publish_nuget]`
- **Condition**: `github.event_name == 'push' && startsWith(github.ref, 'refs/tags/v')`
- **Runner**: `ubuntu-latest`
- **Permissions**: `contents: write`
- **Concurrency**: group `kern-release-${{ github.ref }}`, `cancel-in-progress: false`
- **Steps**:
  1. Downloads `kern-packages-${{ github.sha }}` into `packages/`.
  2. Verifies both `.nupkg` files exist and writes `packages/SHA256SUMS.txt` using `sha256sum`.
  3. Checks whether the release for `$RELEASE_TAG` already exists:
     - **Already published** (`isDraft != true`): fails and refuses to overwrite its assets.
     - **Existing draft**: replaces assets via `gh release upload ... --clobber`.
     - **Does not exist**: creates a draft release with `--verify-tag --title "Kern $version" --generate-notes` attaching both `.nupkg` files and `SHA256SUMS.txt`.
  4. Publishes the release with `gh release edit "$RELEASE_TAG" --draft=false`.

## Required Repository Configuration

| Name | Type | Used By | Purpose |
| --- | --- | --- | --- |
| `NUGET_USER` | Repository variable (`vars.NUGET_USER`) | `publish_nuget` | NuGet.org username owning the trusted publishing (OIDC) policy. |
| `GITHUB_TOKEN` | Built-in token (`github.token`) | `release` | Creates and publishes the GitHub release using `gh`. |

No long-lived NuGet API key secret is required.

## Release Checklist

1. Bump `<Version>` identically in both:
   - [`src/Kern.Compiler/Kern.Compiler.csproj`](../../src/Kern.Compiler/Kern.Compiler.csproj)
   - [`src/Kern.Sdk/Kern.Sdk.csproj`](../../src/Kern.Sdk/Kern.Sdk.csproj)
   (The version strings in `tests/Cli/test_cli.py`, `tests/Sdk/test_sdk.py`, and `tests/Sdk/test_references.py` also default to `0.2.0` when `KERN_VERSION` is unset; CI sets `KERN_VERSION` automatically.)
2. Merge the change to `main` and wait for the `packages` job to pass.
3. Tag the commit on `main` as `v<version>` (for example, `v0.2.0`) and push the tag.
4. Confirm `packages`, `publish_nuget`, and `release` all succeed, and verify the published packages and `SHA256SUMS.txt` on the GitHub release.

## Existing Tags

Tags in this repository (`git tag -l --sort=creatordate`):

| Tag | Notes |
| --- | --- |
| `v0.1.0` | Initial recorded project tag (`c183993`, 2026-12-21) |
| `push` | Non-`v*` tag (`3bf2c75`, 2026-12-21); does not match the `v*` release trigger |
| `v0.1.1` | `00a310a` (2026-12-21) |
| `v0.1.3` | `3800142` (2026-12-21) |
| `v0.1.5` | Historical tag (`5cb8c8c`, 2026-12-21). Current projects declare `0.2.0`. |

## See Also

- [Kern CLI](cli.md)
- [SDK and MSBuild Integration](sdk-and-msbuild.md)
- [Testing](testing.md)
- [Documentation Index](../README.md)
