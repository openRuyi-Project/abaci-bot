# Safety and failure modes

`abaci-bot` favors failing fast at startup and failing closed on security checks over silent
degradation. This page explains its safety switches, permission boundaries, ABI startup gate, and
failure behavior.

## Dry-run mode

High-impact automation modules ship disabled or in dry-run mode by default so a fresh deployment
never mutates branches, closes issues, or locks conversations unexpectedly.

- `PackageUpdate:DryRun`, `StaleLifecycle:DryRun`, `CveActiveWatch:DryRun`, and
  `ConversationGuard:DryRun` log planned mutations without writing to GitHub.
- Review `GET /health?verbose=true` after startup to confirm which modules are enabled and whether
  each module is in dry-run mode.

## Repository permissions and startup probes

Startup probes verify required GitHub permissions before webhook processing or background sweeps
begin:

- **`PackageUpdatePermissionProbe`**: When `PackageUpdate:Enabled` is `true` and `DryRun` is
  `false`, verifies `Contents: Read and write`, `Pull requests: Read and write`,
  `Issues: Read and write`, and `Actions: Read-only`. When `PackageUpdate:BotPat` and
  `GitHubApp:TeamName` are configured, it also verifies organization team-read access.
- **`ConversationGuardPermissionProbe`**: When `ConversationGuard:Enabled` is `true`, verifies
  collaborator permission queries across `ConversationGuard:RepositoryAllowList` and checks that
  `ArchiveEnabled: true` has a compliant `PackageUpdate:BotPat`.

If a required permission is missing, startup aborts with a clear error message.

## ABI engine tiers and fallback gate

`AbiComplianceModule` compares compiled RPM packages to detect binary breaking changes.
`AbiEngineProbe` validates tool availability at startup across two active tiers:

| Tier | Engine | Capabilities | Startup requirement |
|---|---|---|---|
| **Tier 1 (Native)** | Libabigail `abipkgdiff` | Full binary comparison including DWARF type layouts, struct offsets, and RPM v4/v6 extraction. | Default production requirement. |
| **Tier 3 (Managed fallback)** | Pure C# `ManagedElfDiffRunner` | Symbol-level comparison (`.dynsym` exported symbols and `SONAME`) only; no DWARF layout verification. | Requires explicit operator override. |

If native `abipkgdiff` is missing or lacks RPM support, `AbiEngineProbe` **aborts startup** unless
`AbiCompliance:StrictEngine` is `false` and you explicitly opt into Tier 3 fallback using one of
these overrides:

- Set `AbiCompliance:AllowManagedFallback` to `true` in configuration.
- Set the environment variable `ABACI_ALLOW_MANAGED_FALLBACK=1` (or `true`).
- Create the marker file `/etc/abaci-bot/ALLOW_MANAGED_SURFACE_ABIGATE` on Linux.

## Mention command confirmation

Moderation commands in `ConversationGuard` require explicit permission checks and two-step
confirmation for destructive actions:

- Pull request authors requesting a self-lock must confirm with `@<bot> lock yes` within
  `ConversationGuard:AuthorLockConfirmTimeoutMinutes`.
- Archiving a pull request (when `ConversationGuard:ArchiveEnabled` is `true`) is available to the
  pull request author and to repository maintainers with `triage` or higher access. Maintainers
  archive immediately with `@<bot> archive`; a pull request author who is not a maintainer must
  confirm with `@<bot> archive confirm`.
- Ephemeral prompts and permission denials are automatically cleaned up by `EphemeralReplyService`.

## Failure modes and fail-safe posture

- **Missing labels**: Applying an unprovisioned label fails the pipeline write for that event.
- **OSV and NVD outages**: `VulnerabilityModule` fails safe by applying `Vulnerability: Detected`
  so potential security issues are never silently downgraded. `Vulnerability: Resolved` and
  `Vulnerability: Dismissed` still outrank transient query failures.
- **High rebuild impact**: When downstream reverse dependencies exceed the configured threshold,
  `RebuildImpactModule` applies `Workflow: Blocked` and posts manual rebuild verification guidance.
- **GitHub rate limits**: `StaleLifecycleService` and `CveActiveWatchService` throttle requests and
  skip sweeps rather than exhausting the organization's API quota.

## Related resources

- [Troubleshoot common issues](../guides/troubleshoot.md) — recovery steps for startup aborts and
  blocked updates.
- [Configuration reference](../reference/options.md) — exact safety switch defaults and bounds.
