# VSTO / ClickOnce

SealForge signs a VSTO add-in's ClickOnce manifests as one `.vsto.zip` bundle. The CLI is a transport client: it uploads the bundle unchanged, waits for the job, checks `outputSha256`, and writes the verified bundle to the chosen destination (`--in-place` replaces the input; `--output <path>` writes a separate file). The server worker signs and verifies the manifests.

```powershell
sealforge sign "AddIn.vsto.zip" --in-place
```

## Requirements

- The selected signing permission must use an RSA certificate. The server rejects a `.vsto.zip` submission with HTTP 400 before creating a job when the permission's certificate is not RSA (for example ECDSA); the CLI reports the server error, exits with code 4, and leaves the input file unchanged.
- The submission uses the same `POST /api/v1/jobs` multipart form as other artifacts (`artifact=<name>.vsto.zip`, `assignmentId`). Inner-signing options apply only to `.nupkg`.

## Prepare the bundle

1. **Sign payload binaries first.** Sign the add-in's `.dll`/`.exe` payload files with normal SealForge jobs or `sealforge sign ... --in-place`. The VSTO job does not change payload bytes; it recomputes manifest sizes and SHA-256 hashes from the final files in the bundle.
2. **Produce one VSTO layout.**
   - Local/WiX install layout: `AddIn.vsto`, `AddIn.dll.manifest`, and the payload files in one directory tree.
   - ClickOnce publish layout: a root `.vsto` referencing the application manifest under `Application Files/...` (including `mapFileExtensions` physical `.deploy` files).
   The bundle must contain one active deployment manifest, its referenced application manifest, and the locally referenced payload files. Unreferenced files are preserved byte-for-byte.
3. **Pack a `.vsto.zip` with forward-slash entry names.** The server rejects backslash entry names; Windows PowerShell 5.1 `Compress-Archive` can produce them. Use the included script:

```powershell
powershell -NoProfile -File .\samples\vsto\pack-vsto.ps1 `
  -SourceDir .\sf-outlook-publish -OutFile .\artifacts\MyAddIn.vsto.zip
```

The script writes forward-slash ZIP entry names and refuses an output file inside `SourceDir`. On other hosts, use `pwsh` with the same arguments.

### MSBuild publish note

VSTO projects require `SignManifests=true` for publish; the VSTO targets fail otherwise. Use a throwaway build certificate for that publish step: SealForge removes the temporary manifest signatures and replaces them with the token certificate, so never deploy the build certificate. A consumer target can pack and sign after publish:

```xml
<Target Name="SealForgeVstoBundle" AfterTargets="Publish" Condition="'$(SealForgeEnabled)' == 'true'">
  <Exec Command='pwsh -NoProfile -File "$(MSBuildProjectDirectory)\samples\vsto\pack-vsto.ps1" -SourceDir "$(PublishDir)" -OutFile "$(MSBuildProjectDirectory)\artifacts\$(MSBuildProjectName).vsto.zip"' />
  <Exec Command='$(SealForgeCommand) sign "$(MSBuildProjectDirectory)\artifacts\$(MSBuildProjectName).vsto.zip" --in-place' />
</Target>
```

Adjust the script path, `$(PublishDir)`, and output path to the consumer project. `SealForgeEnabled` and `SealForgeCommand` are defined by the [minimal MSBuild integration](msbuild.md).

## Verification and trust

The server worker verifies both manifest signatures, RFC 3161 timestamps, payload sizes/hashes, publisher identity fields, and the deployment manifest dependency before the job becomes `ReadyForDownload`; the CLI verifies the downloaded bundle against `outputSha256` before writing the destination (`--in-place` replaces the input; `--output <path>` leaves the input unchanged). Exit codes and file-safety behavior are the same as [Signing flow](signing-flow.md).

For a manual Windows compatibility check, run `mage.exe -Verify` on the extracted manifests and assert its output text: `mage` exits with 0 for both valid and invalid signatures. `mage -Verify` does not check payload hashes, license hashes, or the certificate chain, so it is not a substitute for the server verification.

Office trust is separate from signing: the token certificate chain must be trusted by Windows on target clients (a public CA root is automatic; for a private/self-signed token deploy the root and add the signer certificate to Trusted Publishers or use enterprise policy). For local WiX installs use `file:///...AddIn.vsto|vstolocal` under Program Files; for ClickOnce use a trusted deployment location. Never deploy a temporary Visual Studio build certificate.
