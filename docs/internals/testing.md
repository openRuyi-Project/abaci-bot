# Test suites and quality gates

This maintainer guide explains the automated test suites, documentation contract gates, and
sandbox verification workflow for `abaci-bot`.

## Required build and test checks

Run both commands before opening or merging a pull request:

```bash
dotnet build -c Release -warnaserror
dotnet test -c Release
```

Both commands run offline with no GitHub network access required.

## Documentation and schema contract gates

`dotnet test` executes five documentation and configuration test suites automatically:

| Test file | What it enforces |
|---|---|
| `DemoConfigurationOptionsTests.cs` | `[ConfigField]` metadata completeness and `appsettings.demo.jsonc` golden-file parity (`UPDATE_DEMO_CONFIG=1`). |
| `ModuleDocumentationContractTests.cs` | `[ModuleDoc]` completeness, `IHostedService` registration parity, JSON snippet schema validation, and generated drift for `options.md`, `modules.md`, and `labels.md` (`UPDATE_DOCS=1`). |
| `DocumentationContractTests.cs` | Relative links and anchors, hardcoded C# doc URLs, `gh label create` coverage, module priorities, background worker headings, mutex groups, and `[ModuleDoc]` trigger parity with `ShouldProcess`. |
| `LabelDocumentationTests.cs` | Every `GitHubLabels` constant appears in `docs/concepts/labels.md`. |
| `DocumentationStyleTests.cs` | Approved `docs/` directories, `docs/index.md` reachability (no orphan pages), single H1, heading hierarchy, no leading `-ing` gerunds on H1/H2, prose line length (≤ 200 chars), banned and non-inclusive words across all docs (including `docs/reference/`, excluding `docs/style-guide.md`), and zero `Empty/zero:` boilerplate. |

## Regenerate derived artifacts

When you change options, defaults, `[ModuleDoc]` attributes, or `GitHubLabels`, regenerate derived
files before running the full test suite:

```powershell
$env:UPDATE_DEMO_CONFIG="1"; dotnet test -c Release --filter GeneratedDemo_MatchesRepositoryFile; Remove-Item Env:UPDATE_DEMO_CONFIG
$env:UPDATE_DOCS="1"; dotnet test -c Release --filter DocsGenerated_MatchesRepository; Remove-Item Env:UPDATE_DOCS
```

Never set `UPDATE_DOCS=1` or `UPDATE_DEMO_CONFIG=1` in CI; both tests fail if `CI=true`.

## Sandbox validation

Use the dedicated sandbox repository (`5teve2NT/openRuyi`) for live GitHub App webhook testing,
label provisioning verification, and end-to-end pull-request trials. Never run write operations
against production repositories during development or investigation without explicit approval.

## Related resources

- [Documentation style guide](../style-guide.md) — writing rules enforced by `DocumentationStyleTests.cs`.
- [System architecture](architecture.md) — module priorities and hosted services verified by tests.
