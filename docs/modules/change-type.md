# Change Type

Classifies pull requests into `Type: Packaging`, `Type: Documentation`, `Type: Infrastructure`, or `Type: Frontend` based on changed file paths.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.ready_for_review`, `pull_request.converted_to_draft` |
| Writes | labels |
| Defaults | Section `ChangeTypeClassification` |
| Permissions | Issues: read & write, Pull requests: read |
<!-- docs:end at-a-glance -->

## Quick start

1. `ChangeTypeClassification` is enabled by default with standard path rules.
2. Customize directory or extension lists in `appsettings.json` if your repository layout differs.

```json
{
  "ChangeTypeClassification": {
    "DocumentationDirectories": ["docs/", "doc/"]
  }
}
```

## What you will see

<!-- docs:begin labels -->
| Label | Mutex Group |
|---|---|
| `Type: Packaging` | Standalone |
| `Type: Documentation` | Standalone |
| `Type: Infrastructure` | Standalone |
| `Type: Frontend` | Standalone |
<!-- docs:end labels -->

```text
Modified SPECS/foo/foo.spec -> Type: Packaging
Modified docs/guide.md      -> Type: Documentation
Modified .github/workflows/ -> Type: Infrastructure
```

## Configuration

<!-- docs:begin configuration-basic -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `ChangeTypeClassification:DocumentationExtensions` | `string[]` | `[".md",".txt",".rst"]` | — | File extensions recognized as purely documentation. Empty/zero: extension-based documentation detection is disabled. |
| `ChangeTypeClassification:DocumentationDirectories` | `string[]` | `["docs/","doc/"]` | — | Directory prefixes recognized as documentation directories. Empty/zero: directory-based documentation detection is disabled. |
| `ChangeTypeClassification:PackagingExtensions` | `string[]` | `[".spec",".patch",".diff"]` | — | File extensions recognized as RPM packaging changes. Empty/zero: extension-based packaging detection is disabled. |
| `ChangeTypeClassification:PackagingDirectories` | `string[]` | `["SPECS/","SOURCES/"]` | — | Directory prefixes recognized as RPM packaging areas. Empty/zero: directory-based packaging detection is disabled. |
| `ChangeTypeClassification:FrontendExtensions` | `string[]` | `[".vue",".ts",".js",".jsx",".tsx",".html",".css",".scss",".less"]` | — | File extensions recognized as frontend code (evaluated only for HomepageRepositories). Empty/zero: Type: Frontend is never applied. |
| `ChangeTypeClassification:PackageRepositories` | `string[]` | `["openRuyi"]` | — | Repository names using the package strategy (others fall back to documentation/CI heuristics). Empty/zero: no repository uses the package strategy; unlisted repositories use the generic strategy. |
| `ChangeTypeClassification:HomepageRepositories` | `string[]` | `["homepage"]` | — | Repository names using frontend change-type detection rules. Empty/zero: frontend rules never apply to any repository. |
<!-- docs:end configuration-basic -->

See [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for the complete reference with defaults and bounds.

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| Expected `Type:*` label missing | File path does not match configured prefixes or extensions | Add the path pattern under `ChangeTypeClassification` |
| Stale `Type:*` label remains | File path still matches a configured prefix | Review `ChangeTypeClassification` prefixes or remove manually |

## Internals

Path matching precedence and label reconciliation are documented in [internals/change-type.md](../internals/change-type.md).
