# Bot Control Plane

Handles `@<bot>` control commands (`ignore`, `unignore`, `status`, `lang`) with persistent state in `bot-state.json`.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `issue_comment.created` |
| Writes | comments, bot-state.json |
| Defaults | Section `BotState` |
| Permissions | Issues: read & write, Metadata: read |
<!-- docs:end at-a-glance -->

## Quick start

1. Configure `BotState:StateDirectory` in `appsettings.json` pointing to a writable persistent directory (`uid 1654` in Docker).
2. Mention `@<bot> status` on any PR to verify command recognition and state readout (permission enforcement applies to `ignore`/`unignore` commands).

```json
{
  "BotState": {
    "StateDirectory": "/state",
    "DefaultLocale": "en"
  }
}
```

## Everyday tasks

- `@<bot> ignore <package> [reason]` — pause automated package updates for `<package>` (collaborators `triage`+).
- `@<bot> unignore <package>` — resume automated package updates for `<package>` (collaborators `triage`+).
- `@<bot> status [package]` — report runtime ignore status, `#!NoAutoUpdate`, cooldowns, and open `Auto-Update: Blocked` issues.
- `@<bot> lang <en|zh|reset>` — set or clear your personal reply language preference.

## What you will see

```text
@abaci-bot ignore curl pinned for ABI freeze -> @maintainer Package `curl` is now ignored for automated updates (reason: pinned for ABI freeze). Reply with `@abaci-bot unignore curl` to resume.
@abaci-bot status curl                       -> @maintainer Auto-update status for `curl`:
                                                - **Runtime ignore**: Yes (set by @maintainer at <time>, reason: pinned for ABI freeze)
                                                - **SPEC `#!NoAutoUpdate`**: No
                                                - **Failure cooldown**: None
```

## Configuration

<!-- docs:begin configuration-basic -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `BotState:StateDirectory` | `string` | `""` | — | Absolute local directory path for persisting bot-state.json and default lookout-first-seen.json (relative paths fail startup validation). Empty/zero: resolves LocalApplicationData/abaci-bot -> $XDG_DATA_HOME/abaci-bot -> $HOME/.local/share/abaci-bot (skipped when HOME="/") -> <temp>/abaci-bot-state (with warning). |
| `BotState:LocaleRetentionDays` | `int` | `180` | 1..3650 days | Retention period for user language preferences before inactive entries are pruned. |
| `BotState:DefaultLocale` | `string` | `"en"` | "en", "zh", and "en-*" / "zh-*" locale tags (normalized on validation) | Global fallback locale used when neither repository policy nor user preference is set. Empty/zero: empty or unrecognized values fail startup validation. |
| `BotState:RepositoryForcedLocales` | `map` | `{}` | map values: "en", "zh", or "en-*" / "zh-*" locale tag | Per-repository forced locales disabling user language overrides for matched repositories. Empty/zero: no repositories force a global language; users may select their preferred language. |
| `BotState:RepositoryDefaultLocales` | `map` | `{}` | map values: "en", "zh", or "en-*" / "zh-*" locale tag | Per-repository default locales applied when a user has no personal preference. Empty/zero: repositories fall back to DefaultLocale. |
| `BotState:EphemeralReplyDeleteMinutes` | `int` | `5` | 0..1440 minutes | Delay before ephemeral bot usage and rejection replies are cleaned up. Empty/zero: 0 disables automatic cleanup of ephemeral replies. |
| `BotState:EphemeralReplyAction` | `enum` | `Delete` | "Delete" (deletes via REST API) or "Minimize" (folds as OUTDATED via GraphQL API) | Cleanup action executed when an ephemeral bot reply exceeds EphemeralReplyDeleteMinutes. |
| `BotState:GeneralDocumentationLinks` | `object[]` | `[]` | — | General documentation links rendered once in consolidated PR governance review comment footers when at least one triggered review finding requests general contribution guidance. Empty/zero: no general contribution links are appended to consolidated review comment footers. |
<!-- docs:end configuration-basic -->

See [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for the complete reference with defaults and bounds.

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| State lost across restarts | `StateDirectory` is not on a persistent volume | Mount `/state` and point `StateDirectory` there |
| Command unauthorized | Sender lacks repository `triage`+ permission | Verify collaborator/team `triage`+ role and `Metadata: Read-only` permission |

## Internals

Atomic state persistence, corruption recovery, and locale resolution are documented in [internals/bot-control-plane.md](../internals/bot-control-plane.md).
