# MSBuild samples

- `SealForge.Incremental.targets` — optional stateful reference targets. Copy this
  file manually only if you need incremental behavior; most consumers use the
  minimal targets instead.
- `Directory.Build.targets` — sample-only glue. It imports the incremental
  reference for `SampleConsumer` and is not a consumer template.
- `SampleConsumer/` — sample consumer project with an example packaging target.

The minimal targets file is not kept in this folder: `sealforge msbuild init`
writes it into your repository from the template embedded in the CLI
(`src/SealForge.Cli/Templates/SealForge.Sign.targets`).

Never import `SealForge.Incremental.targets` together with the generated
`SealForge.Sign.targets` (or `build/SealForge.targets`): both hook
`SealForgeBeforeTargets` and the build fails with an explicit error when both
are imported.
