# Milestone Synchronization Module

Automates the assignment of merged pull requests to monthly release milestones (`YYYY.MM`) and provisions missing milestones.

---

## 1. Purpose and Trigger Events

Packages merged into rolling or LTS development branches belong to monthly release cycles. `MilestoneSyncModule` (Priority: 90) automatically maps merged pull requests to release milestones matching their merge timestamp under the configured IANA or system timezone `TimeZoneId` (default: `"Asia/Shanghai"`; format: `YYYY.MM`, e.g. `2026.11`). A background worker (`MilestoneBackfillSweepService`) periodically sweeps historical merged pull requests to backfill any unassigned items.

### Trigger Events
- `pull_request` (`closed`) — evaluated only when the pull request is merged
- Periodic background timer (`MilestoneBackfillSweepService`, default every 24 hours)

---

## 2. Evaluation Logic and Workflow

```mermaid
flowchart TD
    Closed["Pull Request Closed"] --> CheckMerged{"Is merged == true?"}
    CheckMerged -- No --> Ignore["Ignore (not merged)"]
    CheckMerged -- Yes --> HasMs{"Already has milestone?"}
    HasMs -- Yes --> KeepMs["Keep existing milestone (no overwrite)"]
    HasMs -- No --> InAllowList{"Repo in strict 'owner/repo' AllowList?"}
    InAllowList -- No --> SkipRepo["Skip (not in allow list)"]
    InAllowList -- Yes --> DryRun{"DryRun enabled?"}
    DryRun -- Yes --> LogDryRun["Log simulated milestone assignment"]
    DryRun -- No --> ResolveMs["Resolve milestone using TimeZoneId (YYYY.MM)"]
    ResolveMs --> MsFound{"Milestone exists?"}
    MsFound -- Yes --> AssignMs["Stage TargetMilestone for assignment"]
    MsFound -- No --> CanCreate{"CreationEnabled == true?"}
    CanCreate -- Yes --> CreateMs["Create milestone (with 422 cache-refresh self-heal)"]
    CreateMs --> AssignMs
    CanCreate -- No --> WarnNoCreate["Log warning; skip assignment"]
    AssignMs --> MilestoneStage["Pipeline stage: SetIssueMilestoneAsync"]
```

### Post-Label Execution Isolation
- **Execution order and timeout**: `SetIssueMilestoneAsync` runs after label sync and label recovery (`labels -> recovery -> milestone -> comments -> notices`), bounded by `DefaultMilestoneTimeout` (10s) so a stalled `PATCH` cannot hold the per-PR lock or delay comments/notices.
- **Early resolution fail-fast**: `MilestoneSyncModule.ProcessAsync` / `MilestoneResolver.ResolveMilestoneAsync` runs earlier in module evaluation (before label writes) without this 10s per-call timeout and fails fast, relying on webhook retry or backfill.
- **Non-cancellation error isolation and backfill**: Non-cancellation errors on `SetIssueMilestoneAsync` (including uncancelled HTTP/10s timeouts, permission errors, or API validation failures) log a warning, record `runtime.lastError` in `RuntimeHealthState` (`/health?verbose=true`; non-verbose `/health` unaffected), and continue comments/notices without rolling back labels.
- **Backfill recovery**: Because a swallowed `SetIssueMilestoneAsync` error is not re-thrown, recovery relies on `MilestoneBackfillSweepService` (`SweepIntervalHours` default 24h; runs when `Enabled=true` and `RepositoryAllowList` is non-empty; `DryRun=true` searches and logs `"Would assign ..."` without writing, while `DryRun=false` writes for PRs merged within `BackfillDays`, default 30) unless a subsequent transient comment/notice flush triggers webhook retry.
- **Genuine cancellation**: `OperationCanceledException` with a cancelled pipeline `CancellationToken` propagates immediately; comment/notice delivery is deferred to webhook inbox replay only when the delivery was durably persisted.

---

## 3. Managed Attributes

This module does not manage pull request labels; it directly manages GitHub Milestones.
- Matches format: `^\d{4}\.\d{2}$` (e.g. `2026.11`).
- Ignores special or long-term buckets such as `Future` or `Backlog`.
- Serializes creation per repository using an in-memory lock (`SemaphoreSlim`) and self-heals cached entries upon HTTP 422 duplicate milestone conflicts.

---

## 4. Configuration Options

See [milestone-sync.md](../modules/milestone-sync.md) and [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for configuration options.

---

## 5. Failure Handling and Fallback Semantics

- **Preserve Existing Milestones**: Pull requests that already carry a milestone (whether manually set or pre-assigned) are never overwritten.
- **Fail-Safe Milestone Stage**: Non-cancellation errors on the final `SetIssueMilestoneAsync` write never roll back labels or abort comment/notice delivery; they record `runtime.lastError` and rely on `MilestoneBackfillSweepService` (or incidental webhook retry). See [Post-Label Execution Isolation](#post-label-execution-isolation) for full timeout, `DryRun`, and cancellation semantics.
- **422 Self-Healing**: If a maintainer manually creates a monthly milestone before the 5-minute cache expires and `CreateMilestoneAsync` hits HTTP 422, `MilestoneResolver` automatically refreshes remote milestones and returns the matching number.
- **Timezone Calibration & Due Dates**: Month attribution applies `TimeZoneInfo.ConvertTime` using `TimeZoneId` (default `"Asia/Shanghai"` for `openRuyi`; override e.g. to `"UTC"` for other distributions). Missing or invalid `TimeZoneId` values fail fast on startup via `MilestoneSyncOptionsValidator` to prevent silent month-boundary misattribution, and created due dates normalize to 23:59:59 UTC on `DueDayOfMonth`.
- **Search Pagination Awareness**: Backfill sweeps paginate up to 500 PRs per sweep and emit an explicit truncation warning if additional unassigned PRs remain for subsequent sweeps.

---

## 6. Minimal Configuration Example

```json
{
  "MilestoneSync": {
    "Enabled": true,
    "DryRun": false,
    "RepositoryAllowList": [
      "5teve2NT/openRuyi"
    ],
    "CreationEnabled": true,
    "DueDayOfMonth": 25,
    "BackfillDays": 30,
    "SweepIntervalHours": 24,
    "TimeZoneId": "Asia/Shanghai"
  }
}
```

---

## 7. Relevant Test Suites

- `tests/abaci-bot.Tests/MilestoneSyncOptionsValidatorTests.cs`
- `tests/abaci-bot.Tests/MilestoneResolverTests.cs`
- `tests/abaci-bot.Tests/MilestoneSyncModuleTests.cs`
- `tests/abaci-bot.Tests/MilestoneBackfillSweepServiceTests.cs`
- `tests/abaci-bot.Tests/RepositoryAllowListTests.cs`
