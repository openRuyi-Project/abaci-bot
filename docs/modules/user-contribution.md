# Contributor Classification

Tags pull requests from student or external community contributors based on commit author email addresses.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.converted_to_draft`, `pull_request.ready_for_review` |
| Writes | labels |
| Defaults | Always active (no configuration section) |
| Permissions | Issues: read & write, Pull requests: read, Contents: read |
<!-- docs:end at-a-glance -->

## Quick start

1. Contributor classification is always active and requires no configuration section in `appsettings.json`.
2. Provision the `Community: Student contribution` and `Community: Contribution` labels in the repository.
3. Ensure the GitHub App has `Pull requests: Read`, `Contents: Read`, and `Issues: Read & write` permissions.

## What you will see

<!-- docs:begin labels -->
| Label | Mutex Group |
|---|---|
| `Community: Contribution` | Contribution |
| `Community: Student contribution` | Contribution |
<!-- docs:end labels -->

```text
Ends with .oerv/.or/.riscv@isrc.iscas.ac.cn -> Community: Student contribution
Domain iscas.ac.cn                            -> No community label
Any other parseable domain                    -> Community: Contribution
```

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| No community label added | Author commits use an `@iscas.ac.cn` email address | Expected behavior for internal ISCAS contributors |
| `Community: Contribution` instead of Student | Email does not end with `.oerv/.or/.riscv@isrc.iscas.ac.cn` | Expected behavior; only those three intern subdomains map to Student |

## Internals

Email domain matching rules and commit inspection details are documented in [internals/user-contribution.md](../internals/user-contribution.md).
