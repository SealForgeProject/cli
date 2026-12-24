# Security policy

## Reporting a vulnerability

Report suspected vulnerabilities privately to
`security [at] getsealforge [dot] com`. Replace the bracketed words when
sending. Do not open a public issue for a security report.

Include:

* the affected commit or version
* reproduction steps
* expected and actual behavior
* impact assessment

Never include live PINs, private keys, API keys, recovery codes, production
data, or customer identifiers. Use redacted samples where necessary.

## What this repository expects

* The API key is stored only in Windows Credential Manager or in the file named
  by `SEALFORGE_API_KEY_FILE`. It is never accepted from command-line arguments,
  project files, MSBuild properties, tool manifests, or logs.
* Install the CLI only from a trusted NuGet source and use a dedicated,
  least-privileged API client for CI. Never bind production keys to pull-request
  builds.
* Release tags and package publication go through the `release` environment and
  NuGet trusted publishing; no long-lived NuGet API key is stored in the
  repository.

See [Configuration](docs/configuration.md), [Signing flow](docs/signing-flow.md),
and [Release process](docs/release.md).
