# Binary ABI Compliance Module

Compares compiled RPM packages against baseline stable builds using Libabigail (`abipkgdiff`) to detect binary shared library incompatibilities and breaking changes.

---

## 1. Purpose and Trigger Events

Prevents binary application interface (ABI) breakages from breaking downstream packages at runtime. Runs upon completion of CI build workflows.

### Trigger Events
- `workflow_run` (`completed`)

---

## 2. Evaluation Logic and Two-Phase Architecture

The ABI subsystem operates in two distinct phases:

### Phase A: Startup Deployment Gate (`AbiEngineProbe`)
Before serving webhooks, `AbiEngineProbe` runs as a hosted startup service:
- Runs `abipkgdiff --version` and a dry-run against embedded v4/v6 fixture RPMs. RPM support and v6 capability are inferred from exit codes and stderr; `rpm2cpio` and `cpio` are not probed directly.
- **Native Available**: Starts daemon in Tier 1 (Native Libabigail).
- **Native Missing**:
  - If `AllowManagedFallback == true`: logs warning and starts daemon with Tier 3 managed fallback workaround.
  - If `AllowManagedFallback == false`: **aborts startup immediately** with `InvalidOperationException` directing operators to documentation.

```mermaid
flowchart TD
    Start["Daemon Startup"] --> Probe{"abipkgdiff with RPM support?"}
    Probe -- Yes --> Native["Start Daemon in Tier 1 (Native Libabigail)"]
    Probe -- No --> FallbackCheck{"AllowManagedFallback == true?"}
    FallbackCheck -- Yes --> Managed["Start Daemon in Tier 3 (Managed Workaround)"]
    FallbackCheck -- No --> Abort["Abort Startup (InvalidOperationException)"]
```

### Phase B: Per-Workflow-Run Comparison (`AbiComplianceModule`)
When a CI build finishes, `AbiComplianceModule` executes the package diff. If GitHub omits the `workflow_run.pull_requests` array for cross-repository fork PRs, `GitHubWebhookProcessor` resolves matching open fork PRs by `head_owner:head_branch` and `head_sha` via `IOpenPullRequestInventoryGateway.FindOpenPullRequestsByHeadShaAsync` (falling back to GitHub Search filtered by open state and exact `head_sha`) before evaluating staleness; unexpected exceptions during baseline/comparison setup also resolve to `AbiDiffResult.NotPerformed` (applying `Status: ABI Unverified`) and record into `RuntimeHealthState` rather than silently skipping the module:

```mermaid
flowchart TD
    Run["CI Workflow Run Completed"] --> Match{"Workflow name in WorkflowNames?"}
    Match -- No --> Skip["Ignore Run"]
    Match -- Yes --> Download["Download Built RPM Artifacts"]
    Download --> Baseline["Fetch Baseline Stable RPMs"]
    Baseline --> HasBoth{"Both Artifact & Baseline Available?"}
    HasBoth -- No --> Unverified["Tag Status: ABI Unverified<br>Post Diagnostic Notice"]
    HasBoth -- Yes --> Diff["Execute Package Comparison (Active Engine)"]
    Diff -- Tool / Extraction Failure --> Unverified
    Diff -- Clean / Identical --> Clean["Remove Existing Impact Labels"]
    Diff -- Compatible Changes --> TagAbi["Tag Impact: ABI"]
    Diff -- Incompatible / SONAME Bump --> TagBreak["Tag Impact: ABI + Impact: Breaking Change<br>Post Detailed Report"]
```

---

## 3. Managed Labels and Mutex Rules

### Impact Labels
- `Impact: ABI`: Binary interface changes detected (applied to all ABI changes, accompanying `Impact: Breaking Change` on incompatible changes).
- `Impact: Breaking Change`: Incompatible binary changes detected (e.g. SONAME changed, exported functions removed or altered).
- `Status: ABI Unverified`: Comparison could not be completed (RPM artifact missing, baseline unavailable, or tool extraction failure). Replaces legacy `Impact: ABI Check Failed`.

---

## 4. Configuration Options

<!-- docs:begin configuration-full:AbiCompliance -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `AbiCompliance:Enabled` | `bool` | `true` | — | Enables or disables binary ABI compliance checking. |
| `AbiCompliance:AbipkgdiffExecutablePath` | `string` | `"abipkgdiff"` | — | Executable name or absolute path for the Libabigail abipkgdiff binary. Empty/zero: the startup probe fails and the deployment gate decides whether startup continues. |
| `AbiCompliance:EnableFallback` | `bool` | `true` | — | Enables automatic fallback to the managed C# ELF/RPM symbol diff engine when native abipkgdiff is unavailable. |
| `AbiCompliance:AllowManagedFallback` | `bool` | `false` | — | Explicit deployment consent to use managed symbol-level ABI comparison when native abipkgdiff is unavailable. |
| `AbiCompliance:StrictEngine` | `bool` | `false` | — | Strict native-tool enforcement switch. |
| `AbiCompliance:WorkflowNames` | `string[]` | `["build","package","rpm"]` | — | Workflow name or path substrings authorized to trigger ABI analysis on workflow_run events. Empty/zero: built-in defaults build, package, and rpm are used. |
| `AbiCompliance:StableRpmBaseUrl` | `string` | `null` | — | Absolute base URL of the stable RPM repository root for baseline package lookups. Empty/zero: null disables baseline lookups so every check ends as Status: ABI Unverified. |
| `AbiCompliance:TempExtractionDirectory` | `string` | `null` | — | Working directory used for temporary RPM extraction during ABI comparison. Empty/zero: null uses the system temporary directory. |
| `AbiCompliance:TimeoutSeconds` | `int` | `300` | > 0 seconds | Process timeout applied to a single abipkgdiff invocation. |
| `AbiCompliance:MaxTotalPayloadBytes` | `long` | `1073741824` | > 0 bytes | Maximum uncompressed payload processed by the managed engine (exceeding it fails the check instead of exhausting memory). |
| `AbiCompliance:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended to the consolidated PR review footer when AbiCompliance posts an ABI breaking-change or unverified notice. Empty/zero: no ABI-specific documentation links are appended. |
<!-- docs:end configuration-full:AbiCompliance -->

---

## 5. ABI Engine Tiers and Operational Guidelines

| Tier | Engine | Capabilities | Supported Environment |
|---|---|---|---|
| **Tier 1 (Native)** | Libabigail `abipkgdiff` with `rpm` (`rpm2cpio`), `cpio`, `libicu` | Full DWARF type layout comparison, struct padding, enum sizes, symbol versioning, SONAME checks. | Fedora 45+ OCI container or host with native Libabigail and RPM v4/v6 tools. |
| **Tier 3 (Managed Workaround)** | Pure C# ELF header parser | Symbol-level export/import table comparison and SONAME checking. **No DWARF type validation**. | Pure managed environments where `AllowManagedFallback = true` is explicitly configured. |

`ProcessAbiDiffRunner` runs each native `abipkgdiff` invocation in an isolated per-attempt writable working directory (`abaci-abi-<guid>` under `TempExtractionDirectory` or the system temp directory, also exported as `TMPDIR`), wraps execution with `/usr/bin/env --default-signal=PIPE` on Linux when supported (restoring default `SIGPIPE` handling for nested `rpm2cpio | cpio` pipelines), retries once in a fresh working directory on transient archive write errors (`Error writing archive` / `Write error`), and on persistent failure logs full execution/RPM diagnostics while retaining up to 5 recent self-contained failure snapshots capped at 512 MiB total (`diagnostic.err` plus copied input RPMs) for post-mortem reproduction.

---

## 6. Minimal Configuration Example

```json
{
  "AbiCompliance": {
    "Enabled": true,
    "AbipkgdiffExecutablePath": "abipkgdiff",
    "AllowManagedFallback": false,
    "WorkflowNames": [ "build", "package", "rpm" ],
    "StableRpmBaseUrl": "https://repo.openruyi.cn/raw/rolling/"
  }
}
```

---

## 7. Relevant Test Suites

- `tests/abaci-bot.Tests/AbiComplianceModuleTests.cs`
- `tests/abaci-bot.Tests/AbiDiffServiceTests.cs`
- `tests/abaci-bot.Tests/GitHubWebhookProcessorTests.cs`
