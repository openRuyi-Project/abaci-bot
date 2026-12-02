# SPDX Compliance

Validates that `License:` headers in modified `.spec` files conform to canonical SPDX expressions.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.ready_for_review` |
| Writes | labels, comments |
| Defaults | `Enabled=true` |
| Permissions | Issues: read & write, Pull requests: read, Contents: read |
<!-- docs:end at-a-glance -->

## Quick start

1. SPDX validation is enabled by default under `SpdxCompliance` in `appsettings.json`.
2. Ensure `Compliance: License Issue` exists in the repository before enabling.

```json
{
  "SpdxCompliance": {
    "Enabled": true,
    "AllowLegacyAliases": false
  }
}
```

## What you will see

<!-- docs:begin labels -->
| Label | Mutex Group |
|---|---|
| `Compliance: License Issue` | Standalone |
<!-- docs:end labels -->

<!-- docs:begin examples -->
```text
> [!TIP]
> **SPDX License Tag Update Suggested**
> To help keep package metadata compliant, please update the `License:` field(s) below to use standard SPDX identifiers:
> - `SPECS/example/example.spec`: declared `GPLv3+` (Unknown or deprecated SPDX identifier; use GPL-3.0-or-later.).
>
> You can look up standard identifiers in the [SPDX License List](https://spdx.org/licenses/) and push an update whenever you're ready.
```
<!-- docs:end examples -->

## Configuration

<!-- docs:begin configuration-basic -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `SpdxCompliance:Enabled` | `bool` | `true` | — | Enables or disables the SPDX license compliance scanning module. |
| `SpdxCompliance:UpdateRemoteUrl` | `string` | `"https://spdx.org/licenses/licenses.json"` | — | Remote URL of the official SPDX licenses JSON index. Empty/zero: the embedded license list is used and no remote refresh is attempted. |
| `SpdxCompliance:UpdateExceptionsRemoteUrl` | `string` | `"https://spdx.org/licenses/exceptions.json"` | — | Remote URL of the official SPDX exceptions JSON index. Empty/zero: the embedded exception list is used and no remote refresh is attempted. |
| `SpdxCompliance:AutoUpdateIntervalHours` | `double` | `24` | 0..8760 hours | Periodic background update interval for SPDX data. Empty/zero: 0 disables periodic refresh; the last loaded list remains in memory. |
| `SpdxCompliance:AllowLegacyAliases` | `bool` | `true` | — | Whether known RPM legacy license aliases (GPLv2+, ASL 2.0, etc.) are accepted. |
| `SpdxCompliance:MaxDegreeOfParallelism` | `int` | `8` | >= 1 concurrent workers | Maximum concurrency used for parallel spec evaluation. Empty/zero: values < 1 fail startup validation. |
| `SpdxCompliance:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended to the consolidated PR review footer when SpdxCompliance triggers a license compliance notice. Empty/zero: no SPDX-specific documentation links are appended. |
<!-- docs:end configuration-basic -->

See [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for the complete reference with defaults and bounds.

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| Valid legacy license flagged | `AllowLegacyAliases` is `false` (strict SPDX 3.x mode) | Update `.spec` `License:` to canonical SPDX or set `AllowLegacyAliases: true` |
| No check runs on `.spec` | File was deleted in the PR or `Enabled` is `false` | Check `SpdxCompliance:Enabled` |

## Internals

SPDX expression parsing, catalog refresh, and macro handling are documented in [internals/spdx-compliance.md](../internals/spdx-compliance.md).
