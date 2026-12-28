# Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io),
certificate by [SignPath Foundation](https://signpath.org).

## Roles

- **Committers and reviewers:** [SealForgeProject owners](https://github.com/orgs/SealForgeProject/people?query=role%3Aowner) ([@semihkiroglu](https://github.com/semihkiroglu))
- **Approvers:** [SealForgeProject owners](https://github.com/orgs/SealForgeProject/people?query=role%3Aowner) ([@semihkiroglu](https://github.com/semihkiroglu))

## Privacy policy

The SealForge CLI is a signing client for a SealForge server that you operate
or select. It sends signing requests and downloads signed artifacts only to
the server URL configured in the local signing profile or in the `SEALFORGE_*`
environment variables, keeps its profile locally, and collects no telemetry.

This program will not transfer any information to other networked systems
unless specifically requested by the user or the person installing or
operating it.

## Scope

This policy applies to the artifacts published by this repository's releases
(standalone `sealforge` builds, the Windows executable, and the `sealforge`
NuGet package). SignPath Foundation may pause or terminate signing and revoke
the certificate if this policy or the SignPath Foundation terms are violated.
