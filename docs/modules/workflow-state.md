# Workflow State

Automatically tracks PR review progression, draft/WIP status, merge completion, and new-PR triage labels.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.edited`, `pull_request.converted_to_draft`, `pull_request.ready_for_review`, `pull_request.closed`, `pull_request.labeled`, `pull_request.unlabeled`, `pull_request_review.submitted`, `issue_comment.created`, `pull_request_review_comment.created` |
| Writes | labels |
| Defaults | Always active (no configuration section) |
| Permissions | Issues: read & write, Pull requests: read, Organization members: read |
<!-- docs:end at-a-glance -->

## Quick start

1. Workflow tracking is always active and has no dedicated section in `appsettings.json`. `GitHubApp:TeamName` governs captain-driven transitions (`Workflow: In Review`, `Commits: Updated`), while `Status: New` is cleared automatically on the first human non-author review or comment.
2. Ensure all `Workflow:*`, `Status: New`, and `Commits: Updated` labels exist in the target repository before enabling webhooks.
3. Bot account detection for excluding automated reviews/comments from human transitions is configured globally via `BotDetection:Whitelist` (see [appsettings.demo.jsonc](../../appsettings.demo.jsonc)).

## What you will see

### Shiny New PR Governance

New PRs receive `Status: New` until the first human non-author review or comment.

<!-- docs:begin labels -->
| Label | Mutex Group |
|---|---|
| `Workflow: In Dev` | Workflow |
| `Workflow: Ready For Review` | Workflow |
| `Workflow: In Review` | Workflow |
| `Workflow: Complete` | Workflow |
| `Commits: Updated` | Standalone |
| `Status: New` | Attention Freshness |
<!-- docs:end labels -->

Related state labels: `Workflow: Blocked` (written by Rebuild Impact or maintainers; reacted to on `labeled`/`unlabeled`).

```text
Opened draft PR               -> Workflow: In Dev, Status: New
Ready for review              -> Workflow: Ready For Review
Non-author human responds     -> removes Status: New
Captain comments or reviews   -> Workflow: In Review (also removes Status: New)
Merged PR                     -> Workflow: Complete
```

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| PR stays in `Workflow: In Dev` | Title starts with `WIP` or PR is still a draft | Mark PR ready for review and remove `WIP` prefix |
| `Status: New` not removed | Only author or bot accounts have commented/reviewed | Wait for a non-author human review or comment (`GitHubApp:TeamName` governs `Workflow: In Review`, not `Status: New`) |
| Labels fail to apply | Managed label missing from GitHub repository | Provision missing labels from [labels.md](../labels.md) |

## Internals

Evaluation rules, shiny new PR triage (`#shiny-new-pr-governance`), and state transitions are documented in [internals/workflow-state.md](../internals/workflow-state.md).
