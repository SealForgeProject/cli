# Release and CI

The repository builds one version value into a NuGet tool package and four
self-contained single-file binaries (see
[Build and distribution](build-and-release.md) for the local commands).

## Continuous integration

`.github/workflows/ci.yml` runs on pushes to `main`, on pull requests, and as a
called workflow from the release pipeline:

- `dotnet restore SealForge.sln`
- `dotnet build SealForge.sln -c Release --no-restore`
- `dotnet test SealForge.sln -c Release --no-build`

The matrix runs on `ubuntu-latest` and `windows-latest` with the SDK pinned in
`global.json`. CI holds no secrets and never publishes.

## Tag-triggered release

`.github/workflows/release.yml` runs when a tag matching `v*` is pushed:

1. `test` calls the CI workflow.
2. `build` validates the tag (strict `vMAJOR.MINOR.PATCH` with an optional
   prerelease suffix, must match the version in `Directory.Build.props`, and
   the tagged commit must be reachable from `main`), runs
   `pwsh ./scripts/build-release.ps1`, and uploads `artifacts/` (tool package,
   four executables, `SHA256SUMS.txt`).
3. `publish-nuget` uses the `release` environment and exchanges a GitHub OIDC
   token for a short-lived NuGet API key through `NuGet/login@v1`, then pushes
   `sealforge.<version>.nupkg` to nuget.org with `--skip-duplicate`.
4. `publish-release` stages the artifacts under unique flat names
   (`sealforge.<version>.nupkg`, `sealforge-win-x64.exe`, `sealforge-linux-x64`,
   `sealforge-linux-arm64`, `sealforge-osx-arm64`), writes a `SHA256SUMS.txt`
   covering those names, attests the staged assets with build provenance, and
   creates or updates the GitHub Release for the tag. Release assets share one
   flat namespace, so the three executables need platform-suffixed names.

The release workflows only run in `SealForgeProject/cli`. Re-running a
failed job is safe: an already published NuGet version is skipped instead of
overwritten (NuGet versions are immutable once published), and an already
published GitHub Release is left unchanged (immutable releases lock its assets
and tag). A release that needs changes gets a new version.

Release with a tag matching the version in `Directory.Build.props`:

```bash
git tag "v<version>"
git push origin "v<version>"
```

`<version>` comes from `<VersionPrefix>` in `Directory.Build.props`; the release
workflow rejects a tag that does not match it.

## Verifying a release

Release assets are immutable and carry build provenance attestations. Download
the assets into one directory, check the checksums, then verify the release and
its files with GitHub CLI:

```bash
tag="v<version>"
sha256sum -c SHA256SUMS.txt
gh release verify "$tag" --repo SealForgeProject/cli
gh release verify-asset "$tag" sealforge-linux-x64 --repo SealForgeProject/cli
gh attestation verify sealforge-linux-x64 --repo SealForgeProject/cli
```

`gh release verify` confirms the release is immutable, `gh release verify-asset`
confirms a file matches the published release, and `gh attestation verify`
checks the build provenance issued by the release workflow.

## NuGet trusted publishing policy

Create the policy once on nuget.org under the `SealForgeProject` account
(Trusted Publishing → Add policy):

- Repository owner: `SealForgeProject`
- Repository: `cli`
- Workflow file: `release.yml`
- Environment: `release`

No NuGet API key is stored in the repository. A new policy stays provisional
for about seven days until the first successful publish binds it to the
repository. The temporary key returned by `NuGet/login` expires in about an hour
and is valid for one exchange only, so it must be requested immediately before
`dotnet nuget push`.

## GitHub settings

The public repository mirrors the settings of `SealForgeProject/sealforge`:

- Dependabot alerts and security updates are enabled; `.github/dependabot.yml`
  covers `nuget` and `github-actions` on a weekly schedule.
- `.github/rulesets/protect-main.json` and
  `.github/rulesets/protect-release-tags.json` define the branch and tag
  rulesets applied on the repository. `main` requires a pull request and the
  `dotnet test (ubuntu-latest)` / `dotnet test (windows-latest)` status checks;
  `v*` tags are protected against update and deletion.
- The `release` environment is limited to tags matching `v*`; there is no
  manual approval gate.
- Immutable releases are enabled: published release assets and tags are locked.
- Secret scanning, secret scanning push protection, CodeQL default setup, and
  private vulnerability reporting are enabled.
- Actions are limited to GitHub-owned and verified marketplace actions with SHA
  pinning required; the default `GITHUB_TOKEN` permission is read-only.
- The repository description, homepage (`https://getsealforge.com`), and topics
  are set in the repository settings. The Rev. 12 social preview
  (`assets/brand/social-card.png` in the `site` repository) is uploaded by hand;
  GitHub has no API for it.

Re-create a deleted ruleset from its definition:

```bash
gh api -X POST repos/SealForgeProject/cli/rulesets \
  --input .github/rulesets/protect-main.json
gh api -X POST repos/SealForgeProject/cli/rulesets \
  --input .github/rulesets/protect-release-tags.json
```

Never store a NuGet API key, signing key, or SealForge API key as a repository
secret.

## Artifacts and platform notes

- `artifacts/tool/sealforge.<version>.nupkg` — tool package (requires the
  .NET 10 runtime).
- `artifacts/win-x64/sealforge.exe`, `artifacts/linux-x64/sealforge`,
  `artifacts/linux-arm64/sealforge`, `artifacts/osx-arm64/sealforge` —
  self-contained single-file binaries with no runtime prerequisite.
- `artifacts/SHA256SUMS.txt` — SHA-256 checksums with paths relative to
  `artifacts/`; verify with `sha256sum -c SHA256SUMS.txt` on Linux/macOS or
  `Get-FileHash` on Windows.
- GitHub Release assets use flat names (`sealforge.<version>.nupkg`,
  `sealforge-win-x64.exe`, `sealforge-linux-x64`, `sealforge-linux-arm64`,
  `sealforge-osx-arm64`) with a matching `SHA256SUMS.txt` (no directory
  prefixes): download all assets into one directory and run
  `sha256sum -c SHA256SUMS.txt`.

The current distributions are unsigned: Windows shows SmartScreen prompts for
unsigned downloads, and macOS quarantines downloaded binaries until the
quarantine attribute is removed (`xattr -d com.apple.quarantine ./sealforge`).
`configure` remains Windows-only everywhere; on Linux and macOS use the three
`SEALFORGE_*` environment variables described in [Configuration](configuration.md).
