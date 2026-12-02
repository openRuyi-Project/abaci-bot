# AI Assistance

Detects contributor AI-assistance disclosures in pull request descriptions and applies `AI Assistance`.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.converted_to_draft`, `pull_request.ready_for_review`, `pull_request.edited` |
| Writes | labels |
| Defaults | Always active (no configuration section) |
| Permissions | Issues: read & write, Pull requests: read |
<!-- docs:end at-a-glance -->

## Quick start

1. AI assistance detection is always active and requires no configuration section in `appsettings.json`.
2. Provision the `AI Assistance` label in the target repository.
3. Contributors trigger the label by checking `- [x] I have read the [AI-Assisted Contribution Policy], and this Pull Request includes non-trivial AI-assisted content.` in the PR body.

## What you will see

<!-- docs:begin labels -->
| Label | Mutex Group |
|---|---|
| `AI Assistance` | Standalone |
<!-- docs:end labels -->

```text
PR body checks "- [x] I have read the [AI-Assisted Contribution Policy], ..." -> AI Assistance label added
Checkbox unchecked or line absent                                          -> AI Assistance label absent
```

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| Label not applied after edit | No line starts with `- [x]` and contains `I have read the [AI-Assisted Contribution Policy], and this Pull Request includes non-trivial AI-assisted content.` | Edit the PR description to check the template checkbox |
| Label remains after unchecking | Only occurs if PR body edit webhook was missed | Trigger a PR edit or remove the label manually |

## Internals

Checkbox matching rules are documented in [internals/ai-assistance.md](../internals/ai-assistance.md).
