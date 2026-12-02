# Rebuild Impact

Computes downstream RPM rebuild counts from repository metadata and blocks high-impact PRs on `Rolling` until verified.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.ready_for_review`, `pull_request.edited` |
| Writes | labels, comments |
| Defaults | `Enabled=true` |
| Permissions | Issues: read & write, Pull requests: read |
| Advanced guide | [obs-verification.md](../advanced/obs-verification.md) |
<!-- docs:end at-a-glance -->

## Quick start

1. Configure `RebuildImpact:PrimaryXmlUrl` in `appsettings.json` pointing to your `primary.xml` repodata.
2. Adjust `BlockThreshold` (default `1001`) if your release stream requires a stricter or looser gate.

```json
{
  "RebuildImpact": {
    "Enabled": true,
    "PrimaryXmlUrl": "https://mirror.openruyi.org/rolling/repodata/primary.xml.zst",
    "BlockThreshold": 1001
  }
}
```

## What you will see

<!-- docs:begin labels -->
| Label | Mutex Group |
|---|---|
| `Rebuild: 0` | Rebuild |
| `Rebuild: 1-10` | Rebuild |
| `Rebuild: 11-100` | Rebuild |
| `Rebuild: 101-500` | Rebuild |
| `Rebuild: 501-1000` | Rebuild |
| `Rebuild: 1001-2500` | Rebuild |
| `Rebuild: 2501-5000` | Rebuild |
| `Rebuild: 5001+` | Rebuild |
| `Workflow: Blocked` | Workflow |
<!-- docs:end labels -->

<!-- docs:begin examples -->
```text
> [!IMPORTANT]
> **Rebuild Impact Hold**
> Because changes to base packages (`glibc`) trigger a cascading rebuild of **16540** downstream packages in the reverse dependency graph (hold threshold: 1001),
>
> we place merges to `Rolling` on hold (`Workflow: Blocked`) while maintainers verify downstream compatibility.
> **Next Steps**: Maintainers will coordinate isolated downstream rebuild verification and lift the hold once checks pass—no extra setup is required from external contributors.
<!-- abaci-bot:rebuild-gate -->
<!-- abaci-bot:rebuild-gate:count=16540 -->
```
<!-- docs:end examples -->

## Configuration

<!-- docs:begin configuration-basic -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `RebuildImpact:Enabled` | `bool` | `true` | — | Enables or disables downstream RPM rebuild impact analysis and merge gating. |
| `RebuildImpact:PrimaryXmlUrl` | `string` | `null` | — | Remote URL to repomd.xml or a primary.xml(.gz/.zst) file. Empty/zero: null falls back to the repository derived from AbiCompliance:StableRpmBaseUrl; if neither is set, no dependency graph is loaded and no Rebuild label is applied. |
| `RebuildImpact:LocalCachePath` | `string` | `null` | — | Path to a local primary metadata FILE (.xml or .xml.gz), not a directory. Empty/zero: null means no local snapshot is read. |
| `RebuildImpact:CalculationMode` | `string` | `"Transitive"` | "Transitive" (full reverse closure) or "Direct" (immediate dependents) | Dependency graph traversal mode. |
| `RebuildImpact:BlockThreshold` | `int` | `1001` | >= 0 affected packages | Affected package threshold triggering Workflow: Blocked on TargetBranchToBlock (0 blocks every change). |
| `RebuildImpact:TargetBranchToBlock` | `string` | `"Rolling"` | — | Target release branch subject to rebuild impact merge blocking. Empty/zero: falls back to "Rolling" when omitted. |
<!-- docs:end configuration-basic -->

See [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for the complete reference with defaults, bounds, and advanced options (`RefreshIntervalHours`, `MaxDepth`, `DocumentationLinks`).

See [obs-verification.md](../advanced/obs-verification.md) for full rebuild gating and OBS verification options.

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| No `Rebuild:*` label assigned | Repodata failed to load or PR has no `.spec` changes | Check `/health?verbose=true` and `PrimaryXmlUrl` |
| PR blocked on `Rolling` | Downstream affected count >= `BlockThreshold` | Complete maintainer downstream verification before merging |

## Internals

Dependency DAG construction, fail-safe metadata gating, and comment suppression are documented in [internals/rebuild-impact.md](../internals/rebuild-impact.md).
