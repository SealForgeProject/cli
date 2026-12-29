# Compatibility

SealForge CLI 1.x supports SealForge Server 1.x over the `/api/v1` API.

- Server patch and minor releases within 1.x stay compatible with the CLI 1.x line; minor and patch versions do not need to match (for example, CLI 1.1.0 works with Server 1.1.3).
- New CLI features introduced in a later 1.x release may require a newer server in the same 1.x line; those requirements are stated in the CLI help or release notes.
- Major versions match: CLI 2.x targets Server 2.x over the next API major version.
- The CLI fails closed when a required server response field or capability is missing.
