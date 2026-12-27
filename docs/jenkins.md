# Jenkins CI

Two examples are provided:

- [Jenkinsfile.tool](../samples/jenkins/Jenkinsfile.tool) — installs/restores and runs the local .NET tool
- [Jenkinsfile.binary](../samples/jenkins/Jenkinsfile.binary) — runs the standalone binary on an isolated Windows agent with no `dotnet tool restore` step

Both examples are for a trusted Windows release job and an isolated release agent. Replace `Demo.sln`, the server URL, the assignment ID, the credential ID, and the agent tool path as needed.

## Safe release binding

- Use a dedicated CI API client with the least required scopes: `submit`, `status`, and `download`.
- Store the API key as a Jenkins Credentials Binding **Secret file**. Do not archive the credential file.
- Keep the `withEnv` values and the credential inside the credential block. Every build or packaging command that needs the signed file stays inside the block.
- Check all three required values and the credential file before signing. If all three are absent, the CLI would use a Windows profile; the pre-check prevents that accidental local-profile fallback on a CI agent.
- Do not run `configure` or create a personal profile on the agent.
- Never bind a production key in pull-request builds.
- Do not wrap the signing step in an unconditional retry loop. The client retries an ambiguous POST only when the server explicitly advertises idempotency support, with the same key and request content.

The pre-check verifies:

- `SEALFORGE_URL`
- `SEALFORGE_ASSIGNMENT_ID`
- `SEALFORGE_API_KEY_FILE`
- the credential path exists as a file and is non-empty

The CLI reads the key from that file and never prints it. If a packaging step needs a directory listing, open it inside the credential block with `dir`; do not move build or signing steps outside the credential scope.

## Standalone binary variant

On an agent that uses the standalone binary:

- Remove the `dotnet tool restore` step.
- Set `SealForgeBinary` to the trusted full path of the standalone binary on the agent.
- Keep the same credential binding and pre-check.
- If the consumer uses Visual Studio MSBuild.exe instead of the .NET SDK, invoke the existing MSBuild.exe path with the same properties and credential scope.
