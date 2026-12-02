# ABI Compliance

Downloads compiled RPM artifacts from CI workflow runs and compares shared library ABIs against baseline RPMs using `abipkgdiff`.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `workflow_run.completed` |
| Writes | labels, comments |
| Defaults | `Enabled=true` |
| Permissions | Issues: read & write, Pull requests: read, Actions: read |
<!-- docs:end at-a-glance -->

## Quick start

1. Ensure `abipkgdiff` (Libabigail) is installed on the host or container, or explicitly set `AllowManagedFallback: true` if running without native tools.
2. Set `StableRpmBaseUrl` in `appsettings.json` so baseline RPMs can be fetched for comparison.

```json
{
  "AbiCompliance": {
    "Enabled": true,
    "StableRpmBaseUrl": "https://mirror.openruyi.org/rolling/os/riscv64/Packages/",
    "AllowManagedFallback": false
  }
}
```

## What you will see

<!-- docs:begin labels -->
| Label | Mutex Group |
|---|---|
| `Impact: ABI` | Standalone |
| `Impact: Breaking Change` | Standalone |
| `Status: ABI Unverified` | Standalone |
<!-- docs:end labels -->

<!-- docs:begin examples -->
```text
> [!CAUTION]
> **ABI Breaking Change Detected**
> Binary comparison detected incompatible ABI modifications in shared libraries (for example, missing exported symbols or SONAME changes):
>
> ```
> 1 function with some indirect sub-type change:
>   [C] 'function int foo(int)' has some indirect sub-type changes
> ```
>
> Downstream packages depending on this library may encounter symbol resolution failures at runtime. Please confirm with maintainers whether this breaking ABI change is intended so downstream rebuilds can be coordinated.
```
<!-- docs:end examples -->

## Configuration

<!-- docs:begin configuration-basic -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `AbiCompliance:Enabled` | `bool` | `true` | — | Enables or disables binary ABI compliance checking. |
| `AbiCompliance:AbipkgdiffExecutablePath` | `string` | `"abipkgdiff"` | — | Executable name or absolute path for the Libabigail abipkgdiff binary. Empty/zero: the startup probe fails and the deployment gate decides whether startup continues. |
| `AbiCompliance:EnableFallback` | `bool` | `true` | — | Enables automatic fallback to the managed C# ELF/RPM symbol diff engine when native abipkgdiff is unavailable. |
| `AbiCompliance:AllowManagedFallback` | `bool` | `false` | — | Explicit deployment consent to use managed symbol-level ABI comparison when native abipkgdiff is unavailable. |
| `AbiCompliance:StrictEngine` | `bool` | `false` | — | Strict native-tool enforcement switch. |
| `AbiCompliance:WorkflowNames` | `string[]` | `["build","package","rpm"]` | — | Workflow name or path substrings authorized to trigger ABI analysis on workflow_run events. Empty/zero: built-in defaults build, package, and rpm are used. |
| `AbiCompliance:StableRpmBaseUrl` | `string` | `null` | — | Absolute base URL of the stable RPM repository root for baseline package lookups. Empty/zero: null disables baseline lookups so every check ends as Status: ABI Unverified. |
<!-- docs:end configuration-basic -->

See [internals/abi-compliance.md](../internals/abi-compliance.md) and [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for advanced options (`TempExtractionDirectory`, `TimeoutSeconds`, `MaxTotalPayloadBytes`).

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| Process aborts on startup | `abipkgdiff` missing and `AllowManagedFallback` is `false` | Install `libabigail` (Fedora) / `abigail-tools` (Debian/Ubuntu) or set `AllowManagedFallback: true` |
| `Status: ABI Unverified` added | `StableRpmBaseUrl` unset, baseline missing, or CI artifact expired | Verify `StableRpmBaseUrl` and workflow artifact retention |

## Internals

Tier 1/Tier 2 ABI engine selection, artifact extraction limits, and ELF diffing are documented in [internals/abi-compliance.md](../internals/abi-compliance.md).
