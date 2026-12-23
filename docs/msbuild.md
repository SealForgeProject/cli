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

Alternatively, let the shared sample target run before an existing packaging target by setting `SealForgeBeforeTargets` to that target's name and enabling signing:

```xml
<PropertyGroup>
  <SealForgeEnabled>true</SealForgeEnabled>
  <SealForgeBeforeTargets>PackageMyApp</SealForgeBeforeTargets>
</PropertyGroup>
```

`SealForgePackageArtifact` in [SampleConsumer](../samples/msbuild/SampleConsumer/SampleConsumer.csproj) is only the sample consumer's packaging target; it is not present in consumer projects. The shared targets file does not depend on that target name.

## Signing state and verification

When enabled, the sample target records:

- a hash of the unsigned input
- a hash of the signed output produced by the signer
- a hash of the effective signing context: server URL and assignment ID
- a copy of the signed output in the intermediate directory

The API key is never written to state or context files. Signing state is keyed to the project intermediate directory and is checked by content hash, not timestamps.

Behavior:

- An unchanged input/context restores the recorded signed output without opening another job.
- A changed input signs the new clean build output.
- A changed context with a clean unsigned input signs it under the new context; a context change encountered while the output itself is still the previously signed bytes stops the build instead of blindly re-signing.
- A malformed state, a missing or corrupt signed copy, or an incomplete previous attempt stops the build before packaging.
- A signing failure leaves a pending state, not a success record, and MSBuild does not run the packaging target. A retry from the unchanged failed output is allowed.
- `SealForgeEnabled` is opt-in. Design-time builds and outer multi-target builds skip the sample target and packaging hook.

The signing context is read from `SEALFORGE_URL` and `SEALFORGE_ASSIGNMENT_ID`, or from explicit `SealForgeContextUrl` and `SealForgeContextAssignmentId` properties. If the context cannot be determined, enable signing only after setting it; the target fails explicitly rather than packaging an unverified output.
