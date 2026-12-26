# Configuration

Configuration has two sources and a fixed priority. There is no fallback from one source to the other.

1. Environment variables
2. Windows user profile created by `sealforge configure`

If an environment check fails, signing exits with code 2 without reading the profile. If `configure` fails before the profile is saved, the previous profile and credential remain in place unless the error reports that rollback failed or that the new configuration was already saved.

## Environment variables

Only these three names are checked for presence:

| Variable | Value |
|---|---|
| `SEALFORGE_URL` | HTTPS server root, for example `https://sealforge.example.com`. Do not append `/api/v1`; the client adds it once. |
| `SEALFORGE_ASSIGNMENT_ID` | Non-zero UUID of the signing permission assigned to this API client. |
| `SEALFORGE_API_KEY_FILE` | Path to a readable file containing only the Bearer API key. |

If any of the three names is defined, even with an empty value, the environment is selected and the profile is not read. All three must be valid:

- The URL must be an absolute HTTPS root without credentials, query, fragment, or an existing `/api/v1` suffix.
- The assignment ID must be a non-zero UUID.
- The key file must contain one non-empty key. One trailing line ending is removed; additional or embedded line breaks, whitespace, and empty values are rejected.

Errors identify the setting name without printing its value, the key, or the key file path. Use the environment variables for headless and non-Windows hosts.

In CI, check all three values and the credential file before invoking the build. Do not rely on a personal Windows profile on a build agent.

## Windows user profile

`sealforge configure` is available on Windows when secure credential storage is present:

1. It asks for an HTTPS server root.
2. It asks for the API key without echoing it.
3. It lists the API key's available signing permissions with name, certificate information, and whether VSTO signing is available for that permission.
4. It requires an explicit selection.
5. It verifies the permission list before storing anything.

The profile stores only the normalized server URL and assignment ID in `%LOCALAPPDATA%\SealForge\config.json`. The API key is stored in Windows Credential Manager under the current user, bound to the normalized server address. An empty permission list, invalid input, a rejected API key, or a cancelled prompt leaves the existing profile and credential unchanged.

If the profile cannot be saved, the newly written credential is rolled back to its previous value (or removed when there was none). If that rollback also fails, the command reports that the previous configuration could not be restored instead of claiming the old settings were preserved.

If the profile and credential were saved but writing the confirmation message then fails to the console, the new configuration remains stored. The command reports that configuration was saved but confirmation failed; it does not claim the old settings were preserved.

Changing the server URL uses the new server's credential target. The previous server's key is not sent to the new address.

## Security rules

- TLS validation stays enabled. Automatic redirects are disabled for requests carrying credentials.
- The API key is never accepted as a command-line argument, MSBuild property, project value, tool manifest value, or log line.
- Request URLs are built from the validated server root. Server-provided file names are never used as local target paths.
- The API key is sent as `Authorization: Bearer` to `/api/v1` endpoints only for the selected server.
- A failed sign does not retry with a different configuration source.
