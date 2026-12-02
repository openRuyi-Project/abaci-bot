# Conversation Guard

Moderates pull request discussions via maintainer mention commands (`lock`, `unlock`, `hide`, `archive`) and locks inactive closed PRs.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `issue_comment.created (@mention)`, `schedule (SweepIntervalHours)` |
| Writes | comments, conversation locks |
| Defaults | `Enabled=false`, `DryRun=true` |
| Permissions | Issues: read & write, Pull requests: read & write, Metadata: read |
<!-- docs:end at-a-glance -->

## Quick start

1. Enable `ConversationGuard` in `appsettings.json` and list repositories in `RepositoryAllowList`.
2. Ensure `/health?verbose=true` reports `conversationGuardPermission: verified` before setting `DryRun: false`.

```json
{
  "ConversationGuard": {
    "Enabled": true,
    "DryRun": true,
    "RepositoryAllowList": ["openRuyi-Project/openRuyi"],
    "InactiveCloseDays": 60
  }
}
```

## Everyday tasks

- `@<bot> lock` — lock the PR conversation (`lock confirm` or `lock yes` when requested by PR author).
- `@<bot> unlock` — unlock the PR conversation (maintainers only).
- `@<bot> hide @user` — minimize all issue comments by `@user` in the PR thread.
- `@<bot> archive` — post an archive announcement and archive the PR via GraphQL (`archive confirm` when requested by PR author; requires `ArchiveEnabled: true` and PAT mode; reversible only out-of-band via GitHub UI `Unarchive pull request` or `gh api graphql`).

## What you will see

```text
@abaci-bot lock    -> Conversation locked (maintainers can still comment)
@abaci-bot unlock  -> Conversation unlocked
Inactive closed PR -> Locked automatically after InactiveCloseDays
```

## Configuration

<!-- docs:begin configuration-basic -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `ConversationGuard:Enabled` | `bool` | `false` | — | Enables or disables conversation guard mention commands and closed PR locking. |
| `ConversationGuard:DryRun` | `bool` | `true` | — | Safety dry-run switch for conversation moderation actions. |
| `ConversationGuard:RepositoryAllowList` | `string[]` | `[]` | — | Repository whitelist eligible for conversation guard moderation and inactive lock sweeps. Empty/zero: conversation moderation is disabled globally across all repositories. |
| `ConversationGuard:ArchiveEnabled` | `bool` | `false` | — | Independent safety switch enabling pull request archiving via GraphQL (@<bot> archive; strictly read-only until unarchived out-of-band). |
| `ConversationGuard:InactiveCloseDays` | `int` | `60` | 7..365 days | Threshold based on closed_at after which inactive closed PRs are automatically locked. |
| `ConversationGuard:SweepIntervalHours` | `int` | `12` | 1..72 hours | Execution interval for the background closed PR lock sweep service. |
| `ConversationGuard:AuthorLockConfirmTimeoutMinutes` | `int` | `15` | 1..60 minutes | Time window for the PR author to reply with @<bot> lock confirm (or archive confirm) before expiry. |
<!-- docs:end configuration-basic -->

See [internals/conversation-guard.md](../internals/conversation-guard.md) and [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for all options (`MaxLocksPerSweep`, `DocumentationLinks`).

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| `archive` rejected at startup | `ArchiveEnabled: true` without PAT mode (`PackageUpdate:BotPat`) | Provide `PackageUpdate:BotPat` or set `ArchiveEnabled: false` |
| Mention command ignored | Repo not in `RepositoryAllowList` or sender lacks repo `triage`+ | Verify allow-list, collaborator/team `triage`+ role, and `Metadata: Read-only` |

## Internals

Permission probing, GraphQL node ID minimization, ephemeral replies, and compensation comments are documented in [internals/conversation-guard.md](../internals/conversation-guard.md).
