# WIP Draft Guidance

Posts and reconciles a single tip comment when a pull request's `WIP` title prefix disagrees with its GitHub draft state.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `pull_request.opened`, `pull_request.reopened`, `pull_request.edited`, `pull_request.synchronize`, `pull_request.converted_to_draft`, `pull_request.ready_for_review`, `pull_request.closed` |
| Writes | comments |
| Defaults | `Enabled=true`, `DryRun=false` |
| Permissions | Issues: read & write, Pull requests: read |
<!-- docs:end at-a-glance -->

## Quick start

1. Add or adjust the `WipDraft` section in `appsettings.json` (enabled by default).
2. Set `Enabled` to `false` to disable tip comments without affecting `Workflow: In Dev` labels.

```json
{
  "WipDraft": {
    "Enabled": true
  }
}
```

## What you will see

<!-- docs:begin examples -->
```text
Thank you for your contribution! We have identified a few points that require your attention:

## abaci-bot Review Notes

> [!TIP]
> This pull request title contains `WIP`. If it is not ready for review, use **Convert to draft** under the pull request description.
>
> [Open the pull request](https://github.com/openRuyi-Project/openRuyi/pull/42)

<!-- abaci-bot:wip-tip:draft -->
```
<!-- docs:end examples -->

## Configuration

<!-- docs:begin configuration-basic -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `WipDraft:Enabled` | `bool` | `true` | — | Enables or disables WIP-to-Draft TIP reminder comment reconciliation on pull requests. |
| `WipDraft:DryRun` | `bool` | `false` | — | Dry-run mode that logs intended TIP comment actions without mutating GitHub comments. |
| `WipDraft:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links rendered inside WIP/Ready TIP reminder comments. Empty/zero: no external documentation links are appended to TIP comments. |
<!-- docs:end configuration-basic -->

See [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for the complete reference with defaults and bounds.

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| No tip comment posted | `WipDraft:Enabled` is `false` or title matches draft state | Verify `WipDraft:Enabled` is `true` |
| Tip comment not removed | PR was not edited or converted after fixing title | Edit the PR title or toggle draft status to re-trigger |

## Internals

Comment reconciliation markers and trigger details are documented in [internals/wip-draft.md](../internals/wip-draft.md).
