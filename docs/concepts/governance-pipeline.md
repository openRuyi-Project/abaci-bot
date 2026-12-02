# Governance pipeline

This page explains how `abaci-bot` turns incoming GitHub webhook events into reconciled labels,
milestones, and consolidated review comments.

## Background

A single pull request event often affects multiple governance domains at once, such as workflow
state, license compliance, CVE scanning, and rebuild impact. If each check called the GitHub API
independently, rapid updates would cause race conditions, contradictory labels, and noisy comment
spam.

`abaci-bot` avoids those problems by separating **decision modules** from **GitHub writes**.

## Event flow

Incoming webhooks pass through signature verification, deduplication, durable disk queuing,
per-pull-request locking, and the priority-ordered module pipeline before the reconciler writes to
GitHub.

```mermaid
flowchart LR
    Webhook["GitHub webhook"] --> Verify["HMAC verify & dedup"]
    Verify --> Inbox["Durable inbox &<br>WebhookDispatcher"]
    Inbox --> Lock["Per-PR FIFO lock"]
    Lock --> Modules["IPullRequestModule<br>priority pipeline"]
    Modules --> Mutex["LabelMutexEngine"]
    Mutex --> Write["Batched GitHub write"]
```

1. **Verification and deduplication**: `GitHubWebhookProcessor` verifies the HMAC-SHA256 signature
   and drops duplicate `X-GitHub-Delivery` UUIDs within a 10-minute window.
2. **Durable queuing**: Accepted deliveries persist to `<BotState:StateDirectory>/webhook-inbox/`
   before the HTTP handler returns `2xx`. `WebhookDispatcher` processes deliveries asynchronously.
3. **Per-PR serialization**: `PullRequestLockManager` acquires a keyed FIFO lock for
   `owner/repo#number` so concurrent pushes or reviews never interleave.
4. **Bot classification**: Accounts with GitHub's `Bot` type, a `[bot]` username suffix, or a
   login listed in `BotDetection:Whitelist` are classified as bots. Bot events are excluded from
   human-only transitions such as clearing `Status: New` or removing `Status: Stale`.

## Review modules and command modules

Every pipeline module implements `IPullRequestModule` and runs in ascending `Priority` order.
Modules fall into two categories with different write models:

- **Review and triage modules** (priorities `10` through `90`) never call the GitHub API to mutate
  labels or post comments directly. Instead, they record intent on `PullRequestContext` (labels to
  add or remove, pending review comment sections or single-comment notices, and milestone
  assignments). After all matching modules finish, `LabelMutexEngine` strips conflicting labels
  within each single-choice group, and `PullRequestPipeline` performs the batched GitHub API writes
  in a fixed order: labels, then milestone, then comments and notices.
- **Mention-command modules** (`ConversationGuardModule` at priority `95` and
  `BotControlPlaneModule` at priority `96`) delegate `@<bot>` comment commands to their domain
  services: `ConversationGuardService` executes immediate GitHub API moderation operations
  (locking, unlocking, hiding, archiving, and tracking pending author confirmations in memory), and
  `BotControlPlaneService` executes immediate command replies while persisting state updates to
  `bot-state.json`.

## Consolidated comments and localization

To keep pull request timelines readable, `PullRequestPipeline` merges findings from SPDX, CVE, ABI,
and rebuild-impact modules into one consolidated review comment per commit SHA and event scope.

- Each consolidated comment includes a single opener, all triggered finding sections, and a
  deduplicated "See also" footer combining triggered module links with
  `BotState:GeneralDocumentationLinks`.
- Contributors can set their preferred reply language (`en` or `zh`) with `@<bot> lang`.
- Non-review operational replies (moderation locks, stale closures, and tracking issues) remain
  separate from consolidated review comments.

## Related resources

- [Labels and mutex rules](labels.md) — complete label list and mutex groups.
- [Modules reference](../reference/modules.md) — triggers, priorities, and writes for every module.
- [System architecture](../internals/architecture.md) — detailed worker and inbox mechanics.
