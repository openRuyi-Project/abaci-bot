# AI Assistance Module

Detects author disclosures regarding AI assistance in pull request descriptions.

---

## 1. Purpose and Trigger Events

Supports community transparency policies regarding machine-generated or AI-assisted contributions.

### Trigger Events
- `pull_request` (`opened`, `synchronize`, `reopened`, `converted_to_draft`, `ready_for_review`, `edited`)

---

## 2. Evaluation Logic and Workflow

The module scans the pull request body line by line. A declaration counts only when a single line starts with `- [x]` (the `x` is case-insensitive) and contains the exact policy sentence:
- `I have read the [AI-Assisted Contribution Policy], and this Pull Request includes non-trivial AI-assisted content.`

If a checked declaration is present:
- Adds `AI Assistance`.

If the PR description is subsequently edited to uncheck or remove the declaration:
- Automatically schedules removal of `AI Assistance`.

---

## 3. Managed Labels

- `AI Assistance`

---

## 4. Configuration Options

This module operates without configuration keys.

---

## 5. Failure Handling and Fallback Semantics

- **Empty PR Body**: An empty or null body is treated as not AI-assisted; an existing `AI Assistance` label is removed.
- **Dynamic Uncheck**: Subsequent edits that remove the checkbox safely remove the label.

---

## 6. Minimal Configuration Example

No configuration entries required.

---

## 7. Relevant Test Suites

- `tests/abaci-bot.Tests/PipelineAndModulesTests.cs`
- `tests/abaci-bot.Tests/GitHubWebhookProcessorTests.cs`
