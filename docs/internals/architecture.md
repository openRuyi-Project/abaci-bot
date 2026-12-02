# System architecture

This maintainer reference describes the event ingestion pipeline, module priority order, durable
webhook inbox, and background services in `abaci-bot`.

## Event ingestion and locking

Incoming webhooks flow through Kestrel (`:3456`), HMAC-SHA256 verification (`Octokit.Webhooks`),
an in-memory delivery deduplication cache (10-minute TTL, max 4,096 `X-GitHub-Delivery` UUIDs),
the durable disk inbox (`<BotState:StateDirectory>/webhook-inbox/`), `WebhookDispatcher`, and
per-pull-request FIFO locking (`PullRequestLockManager`, keyed by `owner/repo#number`).

```mermaid
flowchart TD
    GH["GitHub webhook"] --> Kestrel["Kestrel (:3456)"]
    Kestrel --> Dedup["HMAC verify & delivery dedup"]
    Dedup --> Inbox["FileWebhookInboxStore &<br>WebhookDispatcher"]
    Inbox --> Lock["PullRequestLockManager<br>(per-PR FIFO)"]
    Lock --> Pipe["PullRequestPipeline<br>(priority order)"]
    Pipe --> Mutex["LabelMutexEngine"]
    Mutex --> Sync["GitHub reconciler<br>(labels -> milestone -> comments)"]
```

After acquiring the per-PR lock, `PullRequestPipeline` refreshes authoritative PR state via
`RefreshOutcome`. `404 Gone` exits cleanly as a no-op; transient errors retry inline up to two
times before propagating to `WebhookDispatcher` for backoff retry.

## Module priority order

Pipeline modules implement `IPullRequestModule` and execute in ascending `Priority` order.

| Priority | Module | Responsibility |
|---|---|---|
| **10** | `WorkflowStateModule` | Tracks review progression, WIP titles, draft state, and merge completion. |
| **12** | `StaleUnstaleModule` | Removes `Status: Stale` on human commits, comments, or reviews. |
| **15** | `ShinyNewPrModule` | Applies `Status: New` on open and removes it on first human response. |
| **20** | `UserContributionModule` | Classifies student and general community contributions by author email. |
| **22** | `WipDraftModule` | Reconciles single-comment `> [!TIP]` reminders between `WIP` titles and draft state. |
| **25** | `TargetClassificationModule` | Tags `Target: Rolling` or `Target: LTS` from target branch patterns. |
| **30** | `BuildSystemAnalysisModule` | Detects spec `BuildSystem:` headers and CI workflow changes. |
| **35** | `ChangeTypeClassificationModule` | Tags `Type: Packaging`, `Documentation`, `Infrastructure`, or `Frontend`. |
| **40** | `AiAssistanceModule` | Detects AI assistance disclosure checkboxes in PR descriptions. |
| **60** | `SpdxComplianceModule` | Validates spec `License:` expressions against canonical SPDX lists. |
| **70** | `VulnerabilityModule` | Scans PR text for CVE IDs, queries OSV and NVD, and sets severity and lifecycle labels. |
| **80** | `RebuildImpactModule` | Computes transitive reverse build dependencies via repodata and gates heavy PRs. |
| **85** | `AbiComplianceModule` | Runs Libabigail `abipkgdiff` (or managed fallback) on built RPM artifacts. |
| **90** | `MilestoneSyncModule` | Assigns merged PRs to monthly `YYYY.MM` milestones, creating missing milestones. |
| **95** | `ConversationGuardModule` | Handles `@<bot> lock`, `unlock`, `hide`, and `archive` moderation commands. |
| **96** | `BotControlPlaneModule` | Handles `@<bot> ignore`, `unignore`, `status`, and `lang` mention commands. |

## Background workers

`Program.cs` registers all `IHostedService` workers below.

### AbiEngineProbe

Probes `abipkgdiff` against embedded RPM fixtures at startup, infers RPM v4/v6 support, and
aborts startup when native tools are absent without an explicit managed fallback override.

### ConversationGuardPermissionProbe

Verifies collaborator permission endpoint access across `ConversationGuard:RepositoryAllowList`
and validates `PackageUpdate:BotPat` when `ArchiveEnabled` is `true`.

### WebhookDispatcher

Bounded background worker pool (`Options/WebhookDispatcherOptions.cs`) decoupling HTTP webhook
acknowledgement from pipeline execution. Persists deliveries atomically to `webhook-inbox/` before
returning HTTP `2xx`, returns HTTP `503` when hard inbox capacity is saturated, quarantines
corrupt entries under `webhook-inbox/quarantine/`, and enforces mode-aware comment ownership via
`BotCommitOwnership.IsOwnBotComment`.

### WebhookInboxReplayService

Replays unexpired persisted inbox entries on startup and as live capacity frees up, quarantines
entries older than `WebhookDispatcher:MaxReplayAgeHours` or with unparseable payloads, and
reserves `MaxConcurrency` slots for live traffic.

### PackageUpdatePermissionProbe

Verifies repository write/read permissions (and organization team-read permission when `BotPat`
and `GitHubApp:TeamName` are set) before `PackageUpdateService` runs live sweeps.

### StaleLifecycleService

Scans monitored repositories for inactive issues and pull requests, applies `Status: Stale` after
`StaleDays`, closes items after `CloseDays` (unless exempted), and throttles requests with
`RequestThrottleMilliseconds`.

### RebuildMetadataRefreshService

Periodically downloads repository `primary.xml.gz` repodata and refreshes in-memory reverse
dependency graphs for `RebuildImpactModule`.

### SpdxMetadataRefreshService

Periodically downloads canonical SPDX license and exception lists and updates the in-memory lookup
table used by `SpdxComplianceModule`.

### PackageUpdateService

Polls Lookout and crates.io for upstream releases, rewrites RPM specs, backfills checksums, opens
automated pull requests, and coordinates post-merge verification via `ObsPostMergeVerifier`.

### CveActiveWatchService

Periodically scans the package catalog against OSV.dev and NIST NVD and creates or updates
security tracking issues with severity labels and `Status: stale-exempt`.

### MilestoneBackfillSweepService

Scans historical merged pull requests within `BackfillDays` that lack a milestone and assigns the
matching `YYYY.MM` release milestone.

### LockSweepService

Scans closed pull requests older than `InactiveCloseDays` and locks inactive threads with reason
`TooHeated`.

### EphemeralReplyService

Tracks ephemeral bot replies (usage hints, permission denials, and author lock prompts) in
`bot-state.json` and deletes or minimizes them after their configured timeout.

## Related resources

- [Governance pipeline](../concepts/governance-pipeline.md) — user-facing pipeline overview.
- [Labels and mutex rules](../concepts/labels.md) — generated mutex groups and label list.
- [Testing and quality gates](testing.md) — contract tests enforcing this architecture.
