# Stale Lifecycle

Monitors inactive issues and pull requests, applies `Status: Stale`, and closes abandoned items after a grace period.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `pull_request.synchronize`, `pull_request.reopened`, `pull_request_review.submitted`, `pull_request_review_comment.created`, `issue_comment.created`, `schedule (CheckIntervalHours)` |
| Writes | labels, comments, issues (close) |
| Defaults | `Enabled=false`, `DryRun=true` |
| Permissions | Issues: read & write, Pull requests: read & write |
<!-- docs:end at-a-glance -->

## Quick start

1. Enable `StaleLifecycle` in `appsettings.json` and list target repositories in `MonitoredRepositories`.
2. Keep `DryRun: true` first to preview stale candidates in logs before enabling live writes.

```json
{
  "StaleLifecycle": {
    "Enabled": true,
    "DryRun": true,
    "MonitoredRepositories": ["openRuyi-Project/openRuyi"],
    "StaleDays": 30,
    "CloseDays": 7
  }
}
```

## What you will see

<!-- docs:begin labels -->
| Label | Mutex Group |
|---|---|
| `Status: Stale` | Attention Freshness |
<!-- docs:end labels -->

Related state labels: `Status: stale-exempt` (honored as exempt; written by Package Update and Active CVE Watch).

```text
Inactive for 30 days -> adds Status: Stale + posts warning comment
Inactive 7 more days -> closes issue/PR + posts close notice
Human commit, reopen, review, or comment -> removes Status: Stale immediately (title/body edits and labeling do not un-stale)
```

## Configuration

<!-- docs:begin configuration-basic -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `StaleLifecycle:Enabled` | `bool` | `false` | — | Master toggle for the background stale management worker. |
| `StaleLifecycle:DryRun` | `bool` | `true` | — | Safety dry-run switch preventing live GitHub writes. |
| `StaleLifecycle:MonitoredRepositories` | `string[]` | `[]` | — | Repositories monitored for stale lifecycle sweeps. Empty/zero: no repository is scanned, so the worker is effectively idle. |
| `StaleLifecycle:ExcludedRepositories` | `string[]` | `[]` | — | Repositories explicitly excluded from stale management (takes precedence over MonitoredRepositories). Empty/zero: nothing is excluded; entries here win over MonitoredRepositories. |
| `StaleLifecycle:StaleDays` | `int` | `30` | 1..3650 days | Inactive days before an issue or PR is marked with Status: Stale (also used in dry-run candidate previews). Empty/zero: values outside 1..3650 are rejected by startup validation. |
| `StaleLifecycle:CloseDays` | `int` | `7` | 1..3650 days | Grace period in days after Status: Stale before automatic closure (anchored by the stale comment). Empty/zero: values outside 1..3650 are rejected by startup validation. |
| `StaleLifecycle:ExemptLabels` | `string[]` | `["Status: stale-exempt","Workflow: Blocked","Security","Epic"]` | — | Labels that exempt an issue or PR from stale marking and closure. Empty/zero: no label protects an item from stale processing. |
<!-- docs:end configuration-basic -->

See [internals/stale-lifecycle.md](../internals/stale-lifecycle.md) and [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for advanced tuning options (`CheckIntervalHours`, `MinRateLimitRemaining`, templates).

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| No items marked stale | `DryRun` is `true` or `MonitoredRepositories` is empty | Check `DryRun` and repository list in `appsettings.json` |
| Protected issue marked stale | Missing `Status: stale-exempt` or exempt label | Add `Status: stale-exempt` or update `ExemptLabels` |
| Sweep skipped | Remaining GitHub API rate limit below `MinRateLimitRemaining` | Wait for quota reset or adjust `MinRateLimitRemaining` |

## Internals

Sweep scheduling, rate-limit guards, and un-stale triggers are documented in [internals/stale-lifecycle.md](../internals/stale-lifecycle.md).
