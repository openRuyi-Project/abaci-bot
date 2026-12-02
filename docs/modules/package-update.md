# Package Updates

Periodically polls upstream package releases, rewrites `.spec` files, opens update pull requests, and verifies post-merge OBS builds.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `schedule (CheckIntervalHours)` |
| Writes | branches, pull requests, issues, comments, labels |
| Defaults | `Enabled=false`, `DryRun=true` |
| Permissions | Contents: read & write, Pull requests: read & write, Issues: read & write, Actions: read |
| Advanced guide | [package-update-tuning.md](../advanced/package-update-tuning.md) |
<!-- docs:end at-a-glance -->

## Quick start

1. Enable `PackageUpdate` in `appsettings.json` with `DryRun: true` first to verify candidate detection in logs.
2. When ready for live PRs, set `DryRun: false` and grant all four permissions listed in At a glance: `Contents: Read & write`, `Pull requests: Read & write`, `Issues: Read & write`, and `Actions: Read-only`. Startup fails in live mode if a required GitHub App or classic PAT scope is missing, while fine-grained PATs run four read-only probes returning `partial` (see [internals/package-update.md](../internals/package-update.md)).

```json
{
  "PackageUpdate": {
    "Enabled": true,
    "DryRun": true,
    "TargetRepository": "openRuyi-Project/openRuyi",
    "CheckIntervalHours": 12
  }
}
```

## What you will see

<!-- docs:begin labels -->
| Label | Mutex Group |
|---|---|
| `Auto-Update` | Standalone |
| `Auto-Update: Rust` | Standalone |
| `Auto-Update: Blocked` | Standalone |
| `Status: stale-exempt` | Standalone |
<!-- docs:end labels -->

<!-- docs:begin examples -->
```text
OBS Blocked Issue Title: [Auto-Update: Blocked] Post-merge OBS build failure on package curl
```
<!-- docs:end examples -->

## Opting out

- Add `#!NoAutoUpdate: <reason>` in a `.spec` file to permanently opt a package out of automated updates.
- Mention `@<bot> ignore <package> [reason]` in a PR comment to pause updates for `<package>` at runtime without editing the spec.

## Remote asset checksums

- `#!RemoteAsset` is a remote-archive checksum directive (not an opt-out); automatic CI checksum backfill triggers only when the `remoteasset` workflow fails on a bot-owned update branch. See [internals/package-update.md#remoteasset-checksum-backfill](../internals/package-update.md#remoteasset-checksum-backfill) for backfill details.

## Configuration

<!-- docs:begin configuration-basic -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `PackageUpdate:Enabled` | `bool` | `false` | — | Master toggle for the automated upstream package update background worker. |
| `PackageUpdate:DryRun` | `bool` | `true` | — | Safety dry-run switch for package updates. |
| `PackageUpdate:TargetRepository` | `string` | `"openRuyi-Project/openRuyi"` | — | Target repository managed by automated package update sweeps. Empty/zero: empty or non-"owner/repo" values fail startup validation. |
| `PackageUpdate:BotLogin` | `string` | `"aqua-rium"` | — | Fallback GitHub login used only in BotPat mode when live IBotIdentityProvider lookup fails. Empty/zero: allowed at startup; ownership and bot-triage checks fail closed if live identity resolution also fails. |
| `PackageUpdate:BranchPrefix` | `string` | `"autoupdate/"` | — | Branch name prefix applied to automated package update branches. Empty/zero: falls back to "autoupdate/". |
| `PackageUpdate:CheckIntervalHours` | `int` | `12` | 1..8760 hours | Interval between automated package update sweeps. |
| `PackageUpdate:MaxCandidatesPerSweep` | `int` | `5` | >= 1 candidates | Maximum candidate updates evaluated per sweep cycle. |
| `PackageUpdate:MaxConcurrentPullRequests` | `int` | `5` | >= 1 pull requests | Maximum open automated update pull requests allowed concurrently (security advisories may use up to +5 additional slots). |
<!-- docs:end configuration-basic -->

See [package-update-tuning.md](../advanced/package-update-tuning.md), [obs-verification.md](../advanced/obs-verification.md), and [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for full and advanced options (`RustCratePoller`, `CooldownHours`, `MaxConsecutiveFailures`, `IssueOnGivingUp`, `GiveUpIssueLabel`, `RequestThrottleMilliseconds`, `DocumentationLinks`).

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| No update PRs opened | `DryRun: true`, `MaxConcurrentPullRequests` reached, or package in cooldown | Check logs and open `Auto-Update` PR count |
| Package skipped with cooldown | 3 consecutive CI failures recorded | Fix the spec or close the give-up tracking issue to reset |
| OBS comment missing after merge | `PackageUpdate:Obs:BaseUrl` unreachable or OBS revision mismatch | Check `/health?verbose=true` and [obs-verification.md](../advanced/obs-verification.md) |

## Internals

Candidate scheduling, CAS admission, spec rewriting, branch reclamation, and OBS verification internals are documented in [internals/package-update.md](../internals/package-update.md).
