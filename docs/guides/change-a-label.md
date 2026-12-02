# Change a managed label

Add, rename, or retire a label managed by `abaci-bot` while keeping code, mutex rules,
documentation, and provisioning scripts in sync.

## Overview

`Services/GitHubLabels.cs` is the single source of truth for label names. Automated contract tests
fail the build if a label constant is missing from `docs/concepts/labels.md` or lacks a
`gh label create` provisioning command.

## Before you begin

- Decide whether the label is standalone or belongs to a single-choice mutex group in
  `Pipelines/LabelMutexEngine.cs`.
- Never hardcode label strings in modules or tests; always reference a `GitHubLabels` constant.

## Update code and mutex groups

1. Add or rename the constant in `Services/GitHubLabels.cs`.
2. If the label is mutually exclusive with other labels, add or update it in
   `Pipelines/LabelMutexEngine.cs` (`NamedMutexGroups`).
3. Update every module that reads or writes the label, including its `ManagedLabels` collection.
4. Update unit tests to assert the exact new `GitHubLabels` constant.

## Update generated docs and provisioning commands

1. Regenerate the label and mutex tables in `docs/concepts/labels.md`:

   ```powershell
   $env:UPDATE_DOCS="1"; dotnet test -c Release --filter DocsGenerated_MatchesRepository; Remove-Item Env:UPDATE_DOCS
   ```

2. Add or update the corresponding `gh label create` command in
   [Labels and mutex rules](../concepts/labels.md#provision-labels-with-github-cli).
3. If you renamed or retired an existing label, add a row to the migration table in
   [Labels and mutex rules](../concepts/labels.md#migrate-renamed-labels) and include migration
   instructions in your pull request description.

## Verify

Run the build and test suite to confirm all label, mutex, and provisioning contract tests pass:

```bash
dotnet build -c Release -warnaserror
dotnet test -c Release
```

## See also

- [Labels and mutex rules](../concepts/labels.md) — current label taxonomy and mutex groups.
- [Add a governance module](add-a-module.md) — full module onboarding checklist.
