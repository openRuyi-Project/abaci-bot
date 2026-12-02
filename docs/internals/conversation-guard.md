# Conversation Guard & Moderation Internals

Handles `@<bot>` moderation commands (`lock`, `unlock`, `hide`, `archive`) on pull requests and periodic locking of inactive closed PRs (`LockSweepService`).

---

## 1. Trigger & Authorization Model

- **Webhook trigger**: `issue_comment.created` on pull requests when the body starts with `@` (`ConversationGuardModule`, Priority `95`).
- **Scheduled trigger**: `LockSweepService` runs every `SweepIntervalHours` (default `12h`).
- **Permission model**: Uses `IRepositoryPermissionService` (`triage`, `write`, `maintain`, `admin`), requiring **`Metadata: Read-only`** on GitHub App installations.
- **Archive constraint (`ArchiveEnabled=true`)**: GitHub's `archivePullRequest` GraphQL mutation rejects GitHub App installation tokens even with `Administration: Read & write`; requires `PackageUpdate:BotPat` with `push+` and full PAT scopes.
- **Startup probe**: `ConversationGuardOptionsValidator` (`ValidateOnStart`) and `ConversationGuardPermissionProbe` fail fast on startup if `BotPat` is missing or lacks required permissions when enabled.

---

## 2. Moderation Workflow

```mermaid
flowchart TD
    Comment["PR Issue Comment Created"] --> MatchCmd{"Matches @bot mention command?"}
    MatchCmd -- No --> Ignore["Ignore comment"]
    MatchCmd -- "@bot lock" --> CheckAuthLock{"Sender permission?"}
    CheckAuthLock -- "Collaborator (triage+)" --> LockImmediate["Lock conversation immediately<br/>(Reason: TooHeated)"]
    CheckAuthLock -- "PR Author" --> CheckConfirm{"Active '@bot lock confirm' within timeout?"}
    CheckConfirm -- Yes --> LockImmediate
    CheckConfirm -- No --> PromptConfirm["Post prompt: reply '@bot lock confirm'<br/>within AuthorLockConfirmTimeoutMinutes"]
    CheckAuthLock -- "Other User" --> RejectLock["Post permission warning"]

    MatchCmd -- "@bot unlock" --> CheckAuthUnlock{"Has triage+?"}
    CheckAuthUnlock -- Yes --> UnlockPr["Unlock conversation via REST"]
    CheckAuthUnlock -- No --> RejectUnlock["Post permission warning"]

    MatchCmd -- "@bot hide @user" --> CheckAuthHide{"Has triage+?"}
    CheckAuthHide -- Yes --> HideComments["Minimize target comments (SPAM)<br/>Skip triage+ users & report actual count"]
    CheckAuthHide -- No --> RejectHide["Post permission warning"]

    MatchCmd -- "@bot archive" --> CheckAuthArchive{"triage+ or confirmed Author<br/>& ArchiveEnabled?"}
    CheckAuthArchive -- Yes --> PostExitAndArchive["1. Verify PR & post exit comment<br/>2. GraphQL archivePullRequest<br/>3. On failure, update/compensate comment"]
    CheckAuthArchive -- No --> RejectArchive["Post permission / confirmation / disabled notice"]
```

### Command Mechanics
- **`@<bot> lock` / `lock confirm`**: Collaborators (`triage`+) lock immediately (`TooHeated`); PR authors confirm via `PendingConfirmationStore` (in-memory, 4096 cap, `AuthorLockConfirmTimeoutMinutes` TTL). Announcement comment (`<!-- abaci-bot:guard-lock:... -->`) is posted **before** locking because locked PRs reject App comments with HTTP 403.
- **`@<bot> unlock`**: Checks `IsIssueLockedAsync`, unlocks via REST `UnlockIssueAsync`, and posts an HTTP 403-resilient reply.
- **`@<bot> hide @user`**: Matches exact login first, then one-way `@username[bot]` fallback (never strips `[bot]`). Minimizes comments via GraphQL `minimizeComment(classifier: SPAM)` while protecting `triage`+ users (tri-state `CheckTargetProtectionAsync` fails closed on API error).
- **`@<bot> archive`**: Posts a tracked exit comment first, invokes `archivePullRequest`, and updates the exit comment in-place on failure (or posts a compensation comment). Archived PRs are strictly read-only until unarchived out-of-band.

---

## 3. Inactive Closed PR Sweep (`LockSweepService`)

- Searches `is:pr is:closed is:unlocked closed:<{date}` (up to 500 results per repository: 5 pages x 100).
- Locks up to `MaxLocksPerSweep` (default `50`) PRs per repository per cycle with reason `TooHeated`, deferring remaining items to subsequent sweeps.

---

## 4. Configuration

<!-- docs:begin configuration-full:ConversationGuard -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `ConversationGuard:Enabled` | `bool` | `false` | — | Enables or disables conversation guard mention commands and closed PR locking. |
| `ConversationGuard:DryRun` | `bool` | `true` | — | Safety dry-run switch for conversation moderation actions. |
| `ConversationGuard:RepositoryAllowList` | `string[]` | `[]` | — | Repository whitelist eligible for conversation guard moderation and inactive lock sweeps. Empty/zero: conversation moderation is disabled globally across all repositories. |
| `ConversationGuard:ArchiveEnabled` | `bool` | `false` | — | Independent safety switch enabling pull request archiving via GraphQL (@<bot> archive; strictly read-only until unarchived out-of-band). |
| `ConversationGuard:InactiveCloseDays` | `int` | `60` | 7..365 days | Threshold based on closed_at after which inactive closed PRs are automatically locked. |
| `ConversationGuard:SweepIntervalHours` | `int` | `12` | 1..72 hours | Execution interval for the background closed PR lock sweep service. |
| `ConversationGuard:AuthorLockConfirmTimeoutMinutes` | `int` | `15` | 1..60 minutes | Time window for the PR author to reply with @<bot> lock confirm (or archive confirm) before expiry. |
| `ConversationGuard:MaxLocksPerSweep` | `int` | `50` | 1..500 pull requests per repository per sweep | Maximum inactive closed PRs locked per repository per sweep (500 is the search transport cap; remaining PRs defer to the next sweep). |
| `ConversationGuard:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended to persistent ConversationGuard announcements and replies (omitted on ephemeral replies and dry-run logs). Empty/zero: no documentation links are appended to ConversationGuard comments. |
<!-- docs:end configuration-full:ConversationGuard -->

---

## 5. Failure Handling & Fallback Semantics

- **Fail-closed authorization**: Permission lookup errors deny privileged commands and abort `@<bot> hide` without calling `MinimizeCommentAsync`.
- **HTTP 403 resilience**: Reply failures on locked or archived PRs are logged safely without failing the webhook pipeline.
- **Strict DryRun**: `DryRun=true` suppresses all GitHub writes, including confirmation prompts and warning replies.
- **Cross-module 403 isolation**: Sweep workers (`MilestoneBackfillSweepService`, `LockSweepService`, `ObsPostMergeVerifier`) isolate per-item 403 errors on archived PRs.

---

## 6. Relevant Test Suites

- `tests/abaci-bot.Tests/ConversationGuardServiceTests.cs`
- `tests/abaci-bot.Tests/ConversationGuardModuleTests.cs`
- `tests/abaci-bot.Tests/ConversationGuardOptionsValidatorTests.cs`
- `tests/abaci-bot.Tests/ConversationGuardPermissionProbeTests.cs`
- `tests/abaci-bot.Tests/PendingConfirmationStoreTests.cs`
- `tests/abaci-bot.Tests/RepositoryAllowListTests.cs`
- `tests/abaci-bot.Tests/LockSweepServiceTests.cs`
