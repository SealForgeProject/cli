# MSBuild integration

Use [samples/msbuild/Directory.Build.targets](../samples/msbuild/Directory.Build.targets) with a consumer project or import the command selection into the consumer's existing targets:

```xml
<PropertyGroup>
  <SealForgeCommand Condition="'$(SealForgeExe)' == ''">dotnet tool run sealforge</SealForgeCommand>
  <SealForgeCommand Condition="'$(SealForgeExe)' != ''">"$(SealForgeExe)"</SealForgeCommand>
</PropertyGroup>
```

`SealForgeCommand` defaults to the local tool. Setting `SealForgeExe` to a trusted full path selects the standalone EXE and quotes it. The target never switches to the other tool silently if the selected one is missing.

## Apply to an existing consumer target

Keep the consumer target's name, order, conditions, `BeforeTargets`/`AfterTargets`, dependencies, and file selection unchanged. Replace only the local signing command inside it with:

```xml
<Exec Command='$(SealForgeCommand) sign "$(TargetPath)" --in-place'
      WorkingDirectory="$(MSBuildProjectDirectory)" />
```

This direct `Exec` form continues to work with the CLI's Windows user profile as well as with the `SEALFORGE_*` environment variables. It does not require the stateful sample target or its cache.

Alternatively, let the shared sample target run before an existing packaging target by setting `SealForgeBeforeTargets` to that target's name and enabling signing:

```xml
<PropertyGroup>
  <SealForgeEnabled>true</SealForgeEnabled>
  <SealForgeBeforeTargets>PackageMyApp</SealForgeBeforeTargets>
</PropertyGroup>
```

When signing is enabled, a packaging target must have an explicit dependency on the signing step. [SampleConsumer](../samples/msbuild/SampleConsumer/SampleConsumer.csproj) does this with `DependsOnTargets="SealForgeSignArtifact"`, so a wrong `SealForgeBeforeTargets` value such as `Typo` cannot let an unsigned package through. Packaging does not copy the artifact until signing completes and the signed output and recorded signed copy have been verified. When signing is disabled, at design time, or in the outer build of a multi-target project, the signing and packaging conditions keep their existing behavior.

`SealForgePackageArtifact` in [SampleConsumer](../samples/msbuild/SampleConsumer/SampleConsumer.csproj) is only the sample consumer's packaging target; it is not present in consumer projects. The shared targets file does not depend on that target name or force the sample's cache onto a consumer that replaces its own `Exec` command.

After `SealForgeSignArtifact` succeeds, it leaves one expected SHA-256 value in `_SealForgeExpectedOutputHash`: the verified new output hash, or the recorded state output hash for an existing or restored signed copy. In the consumer's own packaging target, place the final check immediately before the `Copy` that packages the artifact:

```xml
<Target Name="PackageMyApp"
        AfterTargets="Build"
        DependsOnTargets="SealForgeSignArtifact">
  <MakeDir Directories="$(MyPackageDir)" />
  <GetFileHash Condition="'$(SealForgeEnabled)' == 'true' and Exists('$(TargetPath)')"
               Files="$(TargetPath)" Algorithm="SHA256">
    <Output TaskParameter="Hash" PropertyName="_SealForgePackagedHash" />
  </GetFileHash>
  <Error Condition="'$(SealForgeEnabled)' == 'true' and ('$(_SealForgeExpectedOutputHash)' == '' or !Exists('$(TargetPath)') or '$(_SealForgePackagedHash)' != '$(_SealForgeExpectedOutputHash)')"
         Text="The artifact changed after SealForge signing; refusing to package it." />
  <Copy SourceFiles="$(TargetPath)" DestinationFolder="$(MyPackageDir)" />
</Target>
```

If this check fails, do not package the artifact, update the signing state, or start another signing job; clean or rebuild the project instead. A project that calls `SealForgeCommand` directly with `Exec` does not need this sample cache or final hash-check pattern.

## Signing state and verification

When enabled, the sample target records:

- a hash of the unsigned input
- a hash of the signed output produced by the signer
- a hash of the effective signing context: normalized server URL and assignment ID
- a copy of the signed output in the intermediate directory

The API key is never written to state or context files. Signing state is keyed to the project intermediate directory and is checked by content hash, not timestamps.

The stateful sample target determines the signing context only from the same three environment variables used by the CLI: `SEALFORGE_URL`, `SEALFORGE_ASSIGNMENT_ID`, and `SEALFORGE_API_KEY_FILE`. All three must be set, and the URL and assignment ID must be valid. Manually supplied `SealForgeContextUrl` or `SealForgeContextAssignmentId` properties do not prove the Windows profile's effective permission ID, so they are not used. If the context cannot be determined reliably, the target fails explicitly without using an old record; it does not fall back to the Windows profile. Use the direct `Exec` form above when signing through the Windows profile.

Behavior:

- An unchanged input and verified context restore the recorded signed output without opening another job. The stored signed copy is hashed and must match the recorded output before it is copied or reused.
- A changed input signs the new clean build output.
- A changed context with a clean unsigned input signs it under the new context; a context change encountered while the output itself is still the previously signed bytes stops the build instead of blindly re-signing.
- Immediately before packaging, the sample consumer hashes `$(TargetPath)` again and requires it to match the expected signed output hash. A file changed after signing, including by an early `SealForgeBeforeTargets` hook such as `CopyFilesToOutputDirectory` overwritten before packaging, stops the build without copying it, updating state, or starting another job.
- A malformed state, a missing or corrupt signed copy, or a pending previous attempt stops the build before packaging.
- A definite pre-submission failure (CLI exit code 2) removes the pending marker and allows a retry after fixing the error.
- If a previous signing call may have reached the server, its pending state is never retried automatically just because the input is unchanged. The build reports any known `jobId` and tells you to check that job on the server before retrying. After resolving that job, clean the project outputs or delete `sealforge-sign.state` and rebuild to start a new job. Do not resubmit the unchanged input blindly.
- `SealForgeEnabled` is opt-in. Design-time builds and outer multi-target builds skip the sample target and packaging hook.
