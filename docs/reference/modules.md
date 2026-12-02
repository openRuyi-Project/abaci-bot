# Modules reference

This reference lists all 16 pull-request pipeline modules and the 2 user-facing scheduled background
services annotated with `[ModuleDoc]`.

For the full list of all 13 registered `IHostedService` workers (including startup probes, webhook
dispatcher and replay services, stale sweeps, and metadata refreshers), see
[System architecture](../internals/architecture.md#background-workers).

<!-- docs:begin modules-reference -->
## Pipeline modules

| Module | Priority | Summary | Triggers | Writes | Options |
|---|---|---|---|---|---|
| **Workflow State** | `10` | Tracks review progression, WIP titles, draft states, and merge completion. | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.edited`, `pull_request.converted_to_draft`, `pull_request.ready_for_review`, `pull_request.closed`, `pull_request.labeled`, `pull_request.unlabeled`, `pull_request_review.submitted`, `issue_comment.created` | labels | — |
| **Stale Lifecycle** | `12` | Monitors inactivity, marks `Status: Stale`, and closes abandoned items. | `pull_request.synchronize`, `pull_request.reopened`, `pull_request_review.submitted`, `pull_request_review_comment.created`, `issue_comment.created`, `schedule (CheckIntervalHours)` | labels, comments, issues (close) | [`StaleLifecycle`](options.md#stalelifecycle) |
| **New PR Triage** | `15` | Tags newly opened PRs with `Status: New`; removes upon first human response. | `pull_request.opened`, `pull_request_review.submitted`, `pull_request_review_comment.created`, `issue_comment.created` | labels | — |
| **Contributor Classification** | `20` | Classifies student and external community contributions by commit author email. | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.converted_to_draft`, `pull_request.ready_for_review` | labels | — |
| **WIP Draft Guidance** | `22` | Posts and reconciles single-comment `> [!TIP]` reminders between `WIP` titles and draft state. | `pull_request.opened`, `pull_request.reopened`, `pull_request.edited`, `pull_request.synchronize`, `pull_request.converted_to_draft`, `pull_request.ready_for_review`, `pull_request.closed` | comments | [`WipDraft`](options.md#wipdraft) |
| **Target Stream** | `25` | Classifies release branches into `Target: Rolling` vs `Target: LTS`. | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.ready_for_review`, `pull_request.converted_to_draft`, `pull_request.edited` | labels | [`TargetClassification`](options.md#targetclassification) |
| **Build System** | `30` | Detects build tools in specs (`autotools`, `cmake`, `meson`, `rust`, etc.) and tags `CI`. | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.converted_to_draft`, `pull_request.ready_for_review` | labels | — |
| **Change Type** | `35` | Classifies changes as `Type: Packaging`, `Documentation`, `Infrastructure`, `Frontend`. | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.ready_for_review`, `pull_request.converted_to_draft` | labels | [`ChangeTypeClassification`](options.md#changetypeclassification) |
| **AI Assistance** | `40` | Detects author disclosures regarding AI assistance in pull request descriptions. | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.converted_to_draft`, `pull_request.ready_for_review`, `pull_request.edited` | labels | — |
| **SPDX Compliance** | `60` | Validates that spec `License:` headers conform to canonical SPDX identifiers. | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.ready_for_review` | labels, comments | [`SpdxCompliance`](options.md#spdxcompliance) |
| **CVE Security** | `70` | Scans PRs for CVE mentions, queries OSV/NVD, and manages severity and lifecycle. | `pull_request.opened`, `pull_request.edited`, `pull_request.synchronize`, `pull_request.ready_for_review`, `pull_request.reopened`, `pull_request.closed` | labels, comments | [`CveSecurity`](options.md#cvesecurity) |
| **Rebuild Impact** | `80` | Computes transitive reverse build dependencies via RPM repodata; gates heavy PRs. | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.ready_for_review`, `pull_request.edited` | labels, comments | [`RebuildImpact`](options.md#rebuildimpact) |
| **ABI Compliance** | `85` | Compares compiled RPMs using Libabigail `abipkgdiff` to detect binary breaking changes. | `workflow_run.completed` | labels, comments | [`AbiCompliance`](options.md#abicompliance) |
| **Milestone Automation** | `90` | Automatically tags merged PRs with release milestone `YYYY.MM`; creates missing milestones. | `pull_request.closed (merged)`, `schedule (SweepIntervalHours)` | milestones | [`MilestoneSync`](options.md#milestonesync) |
| **Conversation Guard** | `95` | Moderates PR discussions via `@<bot> lock`, `unlock`, `hide @user`, `archive` and locks inactive closed PRs. | `issue_comment.created (@mention)`, `schedule (SweepIntervalHours)` | comments, conversation locks | [`ConversationGuard`](options.md#conversationguard) |
| **Bot Control Plane** | `96` | Handles `@<bot> ignore`, `unignore`, `status`, and `lang` mention commands with persistent state. | `issue_comment.created` | comments, bot-state.json | [`BotState`](options.md#botstate) |

## Background services

| Service | Summary | Triggers | Writes | Permissions | Options |
|---|---|---|---|---|---|
| **Package Updates** | Periodically checks upstream releases, rewrites specs, publishes PRs, and verifies post-merge OBS builds. | `schedule (CheckIntervalHours)` | branches, pull requests, issues, comments, labels | Contents: read & write, Pull requests: read & write, Issues: read & write, Actions: read | [`PackageUpdate`](options.md#packageupdate) |
| **Active CVE Watch** | Periodically scans package catalog against OSV and NVD to file and update security tracking issues. | `schedule (CheckIntervalHours)` | issues, comments, labels | Issues: read & write, Contents: read | [`CveActiveWatch`](options.md#cveactivewatch) |
<!-- docs:end modules-reference -->
