# Add a governance module

Implement, register, document, and test a new pull-request governance module in `abaci-bot`.

## Overview

Every pull-request governance rule implements `IPullRequestModule`. Modules declare label,
milestone, and comment intent on `PullRequestContext` rather than calling GitHub directly.

## Before you begin

- Read [Governance pipeline](../concepts/governance-pipeline.md) and
  [System architecture](../internals/architecture.md).
- Pick a unique integer `Priority` that fits the execution order in
  [System architecture](../internals/architecture.md#module-priority-order).

## Implement the module

1. Create `Modules/<YourModuleName>Module.cs` implementing `IPullRequestModule`:
   - Return your unique `Priority`.
   - Implement `ShouldProcess(PullRequestContext context)` using explicit event and action checks.
   - Implement `ProcessAsync(PullRequestContext context, CancellationToken ct)` to record intent on
     `context` without direct GitHub write calls.
   - Return every `GitHubLabels` constant the module writes from `ManagedLabels`.
2. Annotate the class with `[ModuleDoc(...)]`, setting `Slug`, `DisplayName`, `Summary`,
   `OptionsSection` (if configurable), `Triggers`, `Writes`, `Permissions`, and `DisplayOrder`.

## Optional: Add configuration options

If the module needs settings:

1. Create `Options/<YourModuleName>Options.cs` with code defaults and `[ConfigField]` metadata on
   every property.
2. Add an `IValidateOptions<T>` validator if invalid values could cause destructive behavior.
3. Register the options section in `Services/ConfigSchemaCatalog.cs` and bind it in `Program.cs`.
4. Regenerate `appsettings.demo.jsonc`:

   ```powershell
   $env:UPDATE_DEMO_CONFIG="1"; dotnet test -c Release --filter GeneratedDemo_MatchesRepositoryFile; Remove-Item Env:UPDATE_DEMO_CONFIG
   ```

## Register and document the module

1. Register `builder.Services.AddSingleton<IPullRequestModule, <YourModuleName>Module>();` in
   `Program.cs`.
2. Add the module row to the priority table in
   [System architecture](../internals/architecture.md#module-priority-order).
3. Regenerate the reference pages (`docs/reference/modules.md`, `docs/reference/options.md`, and
   `docs/concepts/labels.md`):

   ```powershell
   $env:UPDATE_DOCS="1"; dotnet test -c Release --filter DocsGenerated_MatchesRepository; Remove-Item Env:UPDATE_DOCS
   ```

## Add tests and verify

1. Add a unit test file under `tests/abaci-bot.Tests/` (named after your module) asserting exact
   label strings, defaults, and failure paths.
2. Run the full build and test gate:

   ```bash
   dotnet build -c Release -warnaserror
   dotnet test -c Release
   ```

## See also

- [Change a managed label](change-a-label.md) — required steps if your module introduces new labels.
- [Testing and quality gates](../internals/testing.md) — contract tests enforced in CI.
