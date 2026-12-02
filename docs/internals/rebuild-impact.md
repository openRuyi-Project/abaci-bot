# Rebuild Impact Analysis Module

Analyzes RPM repository metadata (`repodata/primary.xml.gz`) to compute transitive reverse build dependency chains, tags the impact tier, and blocks pull requests when impact exceeds thresholds.

---

## 1. Purpose and Trigger Events

Upgrading foundational packages (e.g. `glibc`, `openssl`, `python`) may require hundreds or thousands of dependent packages to be rebuilt. This module calculates the downstream blast radius and gates merge workflows.

### Trigger Events
- `pull_request` (`opened`, `synchronize`, `reopened`, `ready_for_review`, `edited`)

---

## 2. Evaluation Logic and Workflow

```mermaid
flowchart TD
    Spec["Changed Spec Package Name"] --> Repodata["Query In-Memory Reverse Dependency Graph"]
    Repodata --> Calc["Compute Transitive Reverse Dependencies"]
    Calc --> Tier["Assign Rebuild: Tier (0 to 5001+)"]
    Tier --> TargetCheck{"Target is Rolling AND Count >= BlockThreshold?"}
    TargetCheck -- Yes --> Orchestrator["IRebuildVerificationOrchestrator<br>(Interim: Maintainer-Coordinated Verification Hold + Workflow: Blocked)"]
    TargetCheck -- No --> Pass["Maintain Existing Workflow State"]
```

`RebuildImpactModule` delegates gate enforcement and verification workflows through `IRebuildVerificationOrchestrator` (defaulting to `ManualGuideRebuildVerificationOrchestrator`), which returns a `RebuildVerificationResult` carrying a lifecycle `RebuildVerificationState` (`ManualVerificationRequired`, `Pending`, `Passed`, or `Failed`) and an optional `TrackingUrl`. This keeps `IObsBuildService` read-only while leaving a clean extension seam for future bot-driven OBS reverse-dependency automation.

---

## 3. Managed Labels and Mutex Group

### Rebuild Tiers (Single-Choice Mutex)
- `Rebuild: 0`
- `Rebuild: 1-10`
- `Rebuild: 11-100`
- `Rebuild: 101-500`
- `Rebuild: 501-1000`
- `Rebuild: 1001-2500`
- `Rebuild: 2501-5000`
- `Rebuild: 5001+`

### Gating Labels
- `Workflow: Blocked`: Added if dependent package count `>= RebuildImpact:BlockThreshold` (default `1001`) on `Target: Rolling` (or configured `TargetBranchToBlock`).

---

## 4. Configuration Options

See [../advanced/obs-verification.md](../advanced/obs-verification.md) for the generated full option reference.

---

## 5. Failure Handling and Fallback Semantics

- **Missing Repodata**: If the repository primary metadata is not configured or unavailable, the module logs a warning and leaves all `Rebuild:` labels unchanged. It does not assume `Rebuild: 0`.
- **Cycle Detection**: The transitive traversal algorithm maintains visited sets to prevent infinite loops in cyclic dependencies.
- **Invalid Configuration Fail-Fast**: `RebuildImpactOptionsValidator` rejects non-positive intervals, negative block thresholds, invalid `CalculationMode` values, and malformed `DocumentationLinks` entries (more than 5 links, blank/multiline/overlong titles, empty URLs, or duplicate URLs) at startup.
- **Trusted Maintainer Configuration**: `DocumentationLinks` comes from maintainer-owned `appsettings.json` (trusted configuration); configured URLs are passed through verbatim into GitHub comments and tracking issues (URL encoding, if needed, is the maintainer's responsibility, and credentials should not be embedded for public repositories).
- **Automated OBS Boundary & State Contract**: `RebuildImpactModule` is stateless; persistence, TTLs, and manual overrides belong to `IRebuildVerificationOrchestrator`.
- **Count-Aware Gate Suppression**: Under `ManualVerificationRequired`, `RebuildImpactModule` inspects the latest own-bot `<!-- abaci-bot:rebuild-gate -->` (or legacy heading) comment and suppresses duplicates when the affected count matches (or when no count is present in a legacy comment); if the count changes, it emits a refreshed advisory as a new consolidated comment (preserving any prior CVE/SPDX/ABI findings).
- **Fail-Closed Retention**: Transient gate comment failures throw `CommentPostingTransientException` after one attempt; non-retriable 4xx errors retain `Workflow: Blocked`, log `LogError`, and record into `RuntimeHealthState`. Only a non-blocking verification outcome (`!outcome.ShouldBlockMerge`, such as `RebuildVerificationState.Passed`) or dropping below `BlockThreshold` / leaving a rolling target clears `Workflow: Blocked`.
- **Production Repodata Endpoint Note**: Production deployments using `RebuildImpact:PrimaryXmlUrl` should point to the active openRuyi repodata mirror (such as `https://boat.openruyi.cn/...`) rather than decommissioned external URLs.

---

## 6. Minimal Configuration Example

```json
{
  "RebuildImpact": {
    "Enabled": true,
    "BlockThreshold": 1001,
    "TargetBranchToBlock": "Rolling",
    "CalculationMode": "Transitive",
    "DocumentationLinks": []
  }
}
```

---

## 7. Relevant Test Suites

- `tests/abaci-bot.Tests/RebuildImpactModuleTests.cs`
- `tests/abaci-bot.Tests/RebuildMetadataRefreshServiceTests.cs`
- `tests/abaci-bot.Tests/RebuildImpactOptionsValidatorTests.cs`
