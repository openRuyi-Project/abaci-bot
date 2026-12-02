# Package Update Service Internals

Autonomous `IHostedService` that polls upstream releases, evaluates admission rules, rewrites `.spec` files, backfills CI checksums, publishes PRs, and verifies post-merge OBS builds.

---

## 1. Trigger & Permission Prerequisites

- **Schedule**: Periodic background timer controlled by `PackageUpdate:CheckIntervalHours` (default `12h`).
- **GitHub App permissions (`Enabled=true && DryRun=false`)**: `Contents: Read & write`, `Pull requests: Read & write`, `Issues: Read & write`, `Actions: Read-only`, and `Metadata: Read-only` (required for every GitHub App; `Organization -> Members: Read-only` is used by `WorkflowStateModule` captain lookups and the PAT team probe).
- **PAT mode (`PackageUpdate:BotPat`)**: Switches all API calls globally to the PAT user; requires `push+` and the same scopes above.
- **Startup probe**: `PackageUpdatePermissionProbe` verifies App permissions or PAT `push+` + read probes and reports `capabilities.packageUpdatePermission` (`verified` vs `partial` for fine-grained PATs) under `/health?verbose=true`.

---

## 2. Evaluation Workflow

```mermaid
flowchart TD
    Start["Scheduled Sweep Timer"] --> QuotaCheck{"Core Rate Limit >= MinRateLimitRemaining?"}
    QuotaCheck -- No --> Defer["Log Warning & Defer Sweep"]
    QuotaCheck -- Yes --> CleanPrs["Clean Stale Failed PRs (FailedPrTtlDays)"]
    CleanPrs --> Discover["Discover Candidates (Lookout & crates.io)"]
    Discover --> Prioritize["Prioritize Candidates (Security Advisories First)"]
    Prioritize --> Loop{"Candidate Evaluation Loop"}
    Loop -- Concurrency Limit Reached --> PostTasks["Run Post-Sweep OBS Verification"]
    Loop -- Candidate Admitted --> RewriteSpec["Rewrite SPEC (Plain or Rust)"]
    RewriteSpec --> PublishPr["Create Branch & Publish Pull Request"]
    PublishPr --> Loop
    PostTasks --> Done["End Sweep"]
```

### Spec Catalog & Two-Phase Cursors
- `GitHubSpecCatalog` streams the repository tarball once per 6h window (`MaxArchiveBytes` default 100 MiB, 4 MiB per-spec / 256 MiB total decompressed caps).
- On archive fallback, `RustCrateVersionSource` slices `MaxCratesPerSweep` sorted `rust-*` names before fetching `.spec` contents, resuming from `Cursors["rust-crates:<owner>/<repo>"]` in `bot-state.json`.
- Cursors stage in memory and commit only after `CompleteSweep` in live mode (`DryRun=false`); `DryRun=true` never mutates `bot-state.json`.

### Fair Scheduling (`CandidateScheduler`)
- Schedules security advisories first (capped at `MaxCandidatesPerSweep - 1` when routine updates exist), then routine candidates by `CandidateOrigin` using round-robin rotation. Open-PR concurrency caps failed PR slots at `MaxConcurrentPullRequests - 1` and enforces a `MaxConcurrentPullRequests * 2` hard cap (plus `+5` security slots).
- Lookout upstream polling paginates up to `maxPages = 50` before truncating; scheduler origin rotates across live sweeps via `Cursors["candidate-scheduler-origin:<owner>/<repo>"]`; skipped candidates never consume a turn.
- Deferred Rust candidates rewind the cursor without penalty; attempted candidates that throw during publish (`FailedPackageNames`) accrue up to 3 consecutive rewinds before advancing past poison failures.

### Admission, Rewriters & Ownership
- `UpdateAdmission.TryExtractCurrentVersion` reads the authoritative version from `main` SPEC for PR titles and cross-major checks (`AllowCrossMajorVersion=false` fails closed on epoch, SemVer, CalVer, or opaque version mismatches; `SkipPackagesWithPatches=true` skips patched specs).
- `PlainSpecVersionRewriter` updates unique `Version:`; `RustCrateSpecRewriter` updates unique `Version:` and `%global full_version`.
- `GitHubPackageUpdatePublisher` re-verifies live `main` SPEC at pinned `baseSha`, uses CAS (`expectedBlobSha`) via `IOptimisticFileContentGateway`, and steps aside if human/external commits exist on `autoupdate/<pkg>`.

### RemoteAsset Checksum Backfill
- `WorkflowGateLocator.FindRemoteAssetRun` selects the `remoteasset` workflow run for the PR head SHA; `PackageUpdateService` then verifies the run failed and the branch is bot-owned (`CanBackfillBotBranchAsync`) before `RemoteAssetBackfiller` backfills `#!RemoteAsset` checksums into the PR branch.

### Post-Merge OBS Closed Loop
- `ObsPostMergeVerifier` runs in a guaranteed `finally` block across merged bot PRs (`SearchMergedPullRequestsAsync`, up to 300 PRs).
- Matches `_service` revision against `MergeCommitSha` (exact or `>= 7` hex prefix), rejects `dirty` `_result` entries, and validates `Succeeded`/`Failed` via `_jobhistory` vs `Unresolvable`/`Broken` via source completion timestamps (`>= mergedAt - 2m`).
- When `RequireObsSuccessAfterMerge=true`, verified failures apply `Auto-Update: Blocked` and idempotently file `[Auto-Update: Blocked] Post-merge OBS build failure on package <pkg>` (or record `ObsBlockedUntil` fallback cooldown).

---

## 3. Configuration & Labels

- Full options: [../advanced/package-update-tuning.md](../advanced/package-update-tuning.md) and [../advanced/obs-verification.md](../advanced/obs-verification.md).
- Managed labels: `Auto-Update`, `Auto-Update: Rust`, `Auto-Update: Blocked`, `Status: stale-exempt`.

---

## 4. Failure Handling & Recovery

- **Quota starvation**: Defers sweep when remaining Core quota < `MinRateLimitRemaining`.
- **Fail-closed gate loading**: If querying open `Auto-Update: Blocked` issues or open `Auto-Update` PRs fails, candidate discovery and publishing defer to the next sweep.
- **Orthogonal cooldowns**: `PackageFailureEntry` tracks CI failures (`ConsecutiveFailures`, `CooldownUntil`, decaying after `GiveUpIssueCooldownDays`) independently from `ObsBlockedUntil`.
- **Cooldown reset**: Closing the GitHub tracking issue or updating the SPEC on `main` resets CI cooldown; unstructured comments do not.
- **Merged branch reclamation**: Deletes `autoupdate/<pkg>` after `Succeeded` OBS verification or `FailedPrTtlDays` expiration, gated by strict `BotCommitOwnership` checks.

---

## 5. Relevant Test Suites

- `tests/abaci-bot.Tests/PackageUpdateServiceTests.cs`
- `tests/abaci-bot.Tests/ObsPostMergeVerifierTests.cs`
- `tests/abaci-bot.Tests/CandidateSchedulerTests.cs`
- `tests/abaci-bot.Tests/UpdateAdmissionTests.cs`
