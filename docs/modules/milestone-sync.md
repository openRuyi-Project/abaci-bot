# Milestone Automation

Automatically assigns a monthly `YYYY.MM` milestone when a pull request merges and backfills missed merged PRs on a schedule.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `pull_request.closed (merged)`, `schedule (SweepIntervalHours)` |
| Writes | milestones |
| Defaults | `Enabled=false`, `DryRun=true` |
| Permissions | Issues: read & write, Pull requests: read |
<!-- docs:end at-a-glance -->

## Quick start

1. Enable `MilestoneSync` in `appsettings.json` and list target repositories in `RepositoryAllowList`.
2. Keep `DryRun: true` first to verify milestone names in logs, then set `DryRun: false`.

```json
{
  "MilestoneSync": {
    "Enabled": true,
    "DryRun": true,
    "RepositoryAllowList": ["openRuyi-Project/openRuyi"],
    "TimeZoneId": "Asia/Shanghai"
  }
}
```

## What you will see

```text
PR merged in 2026-11 (Asia/Shanghai) -> assigns milestone "2026.11"
Milestone missing + CreationEnabled  -> creates "2026.11" (due 25th) and assigns
PR already has a milestone           -> preserved untouched
```

## Configuration

<!-- docs:begin configuration-basic -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `MilestoneSync:Enabled` | `bool` | `false` | — | Enables or disables automated monthly milestone synchronization on merged pull requests. |
| `MilestoneSync:DryRun` | `bool` | `true` | — | Safety dry-run switch for milestone synchronization. |
| `MilestoneSync:RepositoryAllowList` | `string[]` | `[]` | — | Repository whitelist eligible for automated milestone assignment and backfill. Empty/zero: milestone synchronization is disabled globally across all repositories. |
| `MilestoneSync:CreationEnabled` | `bool` | `false` | — | Permits automatic creation of missing monthly milestones (YYYY.MM). |
| `MilestoneSync:DueDayOfMonth` | `int` | `25` | 1..28 day of month | Target due day of the month configured when creating a new monthly milestone. |
| `MilestoneSync:BackfillDays` | `int` | `30` | 1..365 days | Historical time window for backfilling merged pull requests lacking a milestone. |
| `MilestoneSync:SweepIntervalHours` | `int` | `24` | 1..168 hours | Execution interval for the background milestone backfill sweep service. |
| `MilestoneSync:TimeZoneId` | `string` | `"Asia/Shanghai"` | — | IANA or system timezone identifier used when determining the YYYY.MM release milestone month (handles UTC offsets and DST). Empty/zero: empty or unrecognized timezone IDs fail startup validation fast. |
<!-- docs:end configuration-basic -->

See [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for the complete reference with defaults and bounds.

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| Process aborts on startup | Invalid `TimeZoneId` configured | Use a valid IANA or Windows timezone ID such as `Asia/Shanghai` or `UTC` |
| Merged PR has no milestone | `DryRun: true`, repo not in `RepositoryAllowList`, or transient PATCH error | Check `DryRun` and wait for the next backfill sweep |

## Internals

Post-label milestone isolation, 10s timeout bounds, 422 self-healing, and backfill sweep details are documented in [internals/milestone-sync.md](../internals/milestone-sync.md).
