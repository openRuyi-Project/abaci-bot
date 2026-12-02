# Open Build Service (OBS) & Rebuild Verification

Configure post-merge OBS build verification for automated package updates and threshold gating for high-impact rebuilds.

## When to change these settings

- You run an Open Build Service instance and want `abaci-bot` to verify merged auto-update PRs against your project, repository, and architecture.
- You want to require a passing OBS build (`RequireObsSuccessAfterMerge`) before closing or unblocking follow-up update work.
- You need to adjust the downstream rebuild threshold (`BlockThreshold`) or target stream (`TargetBranchToBlock`) for your distribution.

## OBS post-merge verification options

<!-- docs:begin configuration-full:PackageUpdate:Obs -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `PackageUpdate:Obs:BaseUrl` | `string` | `"https://build.openruyi.cn"` | — | Base URL of the Open Build Service (OBS) instance for post-merge verification. Empty/zero: OBS verification is disabled. |
| `PackageUpdate:Obs:Project` | `string` | `"openruyi"` | — | OBS project name containing the monitored packages. Empty/zero: invalid when OBS verification is enabled. |
| `PackageUpdate:Obs:TargetRepository` | `string` | `"riscv64"` | — | OBS repository name (not an architecture). Empty/zero: empty string matches any repository in _result and uses the matched value for freshness checks; if still empty, freshness returns null (treated as unverified). |
| `PackageUpdate:Obs:TargetArch` | `string` | `"riscv64"` | — | Target OBS build architecture filter. Empty/zero: empty string matches any architecture in _result and uses the matched value for freshness checks; if still empty, freshness returns null (treated as unverified). |
| `PackageUpdate:Obs:RequireObsSuccessAfterMerge` | `bool` | `false` | — | Controls whether OBS post-merge failures apply Auto-Update: Blocked. |
<!-- docs:end configuration-full:PackageUpdate:Obs -->

## Rebuild impact gating options

<!-- docs:begin configuration-full:RebuildImpact -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `RebuildImpact:Enabled` | `bool` | `true` | — | Enables or disables downstream RPM rebuild impact analysis and merge gating. |
| `RebuildImpact:PrimaryXmlUrl` | `string` | `null` | — | Remote URL to repomd.xml or a primary.xml(.gz/.zst) file. Empty/zero: null falls back to the repository derived from AbiCompliance:StableRpmBaseUrl; if neither is set, no dependency graph is loaded and no Rebuild label is applied. |
| `RebuildImpact:LocalCachePath` | `string` | `null` | — | Path to a local primary metadata FILE (.xml or .xml.gz), not a directory. Empty/zero: null means no local snapshot is read. |
| `RebuildImpact:RefreshIntervalHours` | `double` | `6` | > 0 hours | Polling interval for refreshing repository repodata (must be finite and <= 8760; values below 0.1 are clamped to 0.1). |
| `RebuildImpact:CalculationMode` | `string` | `"Transitive"` | "Transitive" (full reverse closure) or "Direct" (immediate dependents) | Dependency graph traversal mode. |
| `RebuildImpact:MaxDepth` | `int` | `null` | >= 1 or null dependency hops | Maximum recursive traversal depth for transitive closure calculation. Empty/zero: null enables unlimited traversal depth. |
| `RebuildImpact:BlockThreshold` | `int` | `1001` | >= 0 affected packages | Affected package threshold triggering Workflow: Blocked on TargetBranchToBlock (0 blocks every change). |
| `RebuildImpact:TargetBranchToBlock` | `string` | `"Rolling"` | — | Target release branch subject to rebuild impact merge blocking. Empty/zero: falls back to "Rolling" when omitted. |
| `RebuildImpact:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended dynamically to the consolidated PR review footer when RebuildImpact triggers a blocked rebuild gate (deduplicated against inline body URLs and BotState:GeneralDocumentationLinks). Empty/zero: no rebuild-specific documentation links are appended. |
<!-- docs:end configuration-full:RebuildImpact -->

## Related pages

- [Package Updates](../modules/package-update.md)
- [Rebuild Impact](../modules/rebuild-impact.md)
- [Rebuild Impact Internals](../internals/rebuild-impact.md)
