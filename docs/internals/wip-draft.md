# WIP Draft Guidance Module

Maintains a single idempotent GitHub `> [!TIP]` reminder comment helping contributors keep `WIP` pull request titles and GitHub draft state aligned without altering manual drafts.

---

## 1. Purpose and Trigger Events

`WipDraftModule` (Priority: **22**) inspects the pull request title (via shared token matcher `WipTitleHelper.IsWip`, matching prefix or bracketed tokens such as `WIP:`, `WIP-`, `WIP.`, `WIP,`, `WIP：`, `[WIP]`, `(WIP)`, while ignoring words like `SWIPE`), current draft status, terminal state, and any existing bot-owned TIP comment (`<!-- abaci-bot:wip-tip:draft -->` or `<!-- abaci-bot:wip-tip:ready -->`) to maintain at most one reminder comment per pull request.

### Trigger Events
- `pull_request` (`opened`, `reopened`, `edited`, `synchronize`, `converted_to_draft`, `ready_for_review`, `closed`)

---

## 2. State Reconciliation Table

| PR State | Title Has WIP | Is Draft | Existing Bot TIP | Action |
|---|---|---|---|---|
| Closed / Merged / Complete | Any | Any | Any | Delete existing TIP(s) |
| Open | Yes | No | None / Draft / Ready | Create or update single `draft` TIP (and delete duplicates) |
| Open | Yes | Yes | Draft / Ready | Delete existing TIP(s) |
| Open | No | Yes | Draft (or `None` when `edited` just removed WIP via `Changes.Title.From`) | Create or update single `ready` TIP (and delete duplicates) |
| Open | No | Yes | Ready | Keep existing `ready` TIP (and delete duplicates; otherwise no-op) |
| Open | No | Yes | None (and not just renamed from WIP) | Do nothing (respect manual draft) |
| Open | No | No | Any | Delete existing TIP(s) |

The comment frames the pure GitHub Flavored Markdown tip (`> [!TIP]` + `[Open the pull request](https://github.com/openRuyi-Project/openRuyi/pull/1)`) inside the standard contributor thank-you opener and `## <bot> Review Notes` heading, appends a dynamic bottom footer combining `WipDraft:DocumentationLinks` with `BotState:GeneralDocumentationLinks`, uses no embedded HTML `<button>` elements, requires no GraphQL mutations, and does not write any labels.

---

## 3. Configuration Options

See [wip-draft.md](../modules/wip-draft.md) and [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for configuration options.

---

## 4. Failure Handling and Fallback Semantics

- **Comment Inspection Errors**: If reading existing comments fails transiently, `WipDraftModule` logs a warning, records the error in `RuntimeHealthState`, and skips reconciliation for that delivery without blocking other modules or label updates.
- **Notice Deduplication & Idempotent 404 Handling**: When `PullRequestPipeline.FlushPendingNoticesAsync` flushes `PendingNotices`, it pre-checks remote own-bot comments once per flush by `intent.Marker` before creating a new notice, falls back to `CreateCommentAsync` if an in-place `UpdateCommentAsync` hits `NotFoundException`, and removes each completed notice intent immediately so partial transient retries never duplicate earlier notices. Concurrent deletion (`NotFoundException`) on explicit update or delete intents is ignored idempotently without aborting label synchronization.
- **Transient / Non-Retriable Comment Errors**: Non-retriable API errors log into `RuntimeHealthState` without reverting labels; transient rate-limit/network failures bubble through `CommentPostingTransientException` for `WebhookDispatcher` retry.
- **DryRun Mode**: Set `WipDraft:DryRun` to `true` for initial rollout observation before allowing live comment writes.

---

## 5. Relevant Test Suites

- `tests/abaci-bot.Tests/WipDraftModuleTests.cs`
- `tests/abaci-bot.Tests/PullRequestPipelineCommentTests.cs`
