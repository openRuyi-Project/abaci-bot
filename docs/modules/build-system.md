# Build System

Inspects `.spec` files in pull requests to tag build ecosystems (`cmake`, `meson`, `rust`, `golang`, etc.) and `CI`.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.converted_to_draft`, `pull_request.ready_for_review` |
| Writes | labels |
| Defaults | Always active (no configuration section) |
| Permissions | Issues: read & write, Pull requests: read, Contents: read |
<!-- docs:end at-a-glance -->

## Quick start

1. Build system detection is always active and requires no configuration section in `appsettings.json`.
2. Provision all `BuildSystem:*` and `CI` labels in the repository before enabling webhooks.
3. Ensure the GitHub App has `Contents: Read` permission to read `.spec` files.

## What you will see

<!-- docs:begin labels -->
| Label | Mutex Group |
|---|---|
| `BuildSystem: autotools` | Standalone |
| `BuildSystem: cmake` | Standalone |
| `BuildSystem: golang` | Standalone |
| `BuildSystem: golangmodule` | Standalone |
| `BuildSystem: meson` | Standalone |
| `BuildSystem: misc` | Standalone |
| `BuildSystem: pyproject` | Standalone |
| `BuildSystem: rust` | Standalone |
| `BuildSystem: rustcrate` | Standalone |
| `CI` | Standalone |
<!-- docs:end labels -->

```text
Spec header "BuildSystem: cmake" + workflow file -> BuildSystem: cmake, CI
Spec without explicit BuildSystem header         -> BuildSystem: misc
```

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| `BuildSystem: misc` assigned | Spec lacks an explicit `BuildSystem: <name>` header | Add `BuildSystem: <name>` to the `.spec` file (macros alone default to `misc`) |
| No `BuildSystem:*` label applied | PR does not modify any `.spec` files | Expected behavior for non-packaging PRs |

## Internals

Macro regexes and spec inspection rules are documented in [internals/build-system.md](../internals/build-system.md).
