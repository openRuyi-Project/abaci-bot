# Target Stream

Classifies pull requests by base branch into `Target: Rolling` or `Target: LTS` release streams.

<!-- docs:begin at-a-glance -->
| Item | Value |
|---|---|
| Triggers | `pull_request.opened`, `pull_request.synchronize`, `pull_request.reopened`, `pull_request.ready_for_review`, `pull_request.converted_to_draft`, `pull_request.edited` |
| Writes | labels |
| Defaults | Section `TargetClassification` |
| Permissions | Issues: read & write, Pull requests: read |
<!-- docs:end at-a-glance -->

## Quick start

1. Configure `TargetClassification` in `appsettings.json` if your LTS or Rolling branch prefixes differ from defaults.
2. Ensure `Target: Rolling` and `Target: LTS` labels exist in the repository.

```json
{
  "TargetClassification": {
    "RollingBranches": ["main", "master", "rolling"],
    "LtsBranchPrefixes": ["lts-", "release-"]
  }
}
```

## What you will see

<!-- docs:begin labels -->
| Label | Mutex Group |
|---|---|
| `Target: Rolling` | Target |
| `Target: LTS` | Target |
<!-- docs:end labels -->

```text
Base branch: main / rolling -> Target: Rolling
Base branch: lts-24.09      -> Target: LTS
```

## Configuration

<!-- docs:begin configuration-basic -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `TargetClassification:LtsRepositories` | `string[]` | `[]` | — | Optional repositories dedicated exclusively to LTS releases. Empty/zero: LTS classification is decided solely by LtsBranchPrefixes. |
| `TargetClassification:LtsBranchPrefixes` | `string[]` | `["lts/","lts-"]` | — | Base branch name prefixes indicating LTS tracking. Empty/zero: no branch is classified as LTS by prefix. |
| `TargetClassification:RollingBranches` | `string[]` | `["main","master","rolling"]` | — | Exact base branch names representing the standard Rolling track. Empty/zero: no branch is explicitly Rolling; DefaultTarget applies. |
| `TargetClassification:DefaultTarget` | `string` | `"Rolling"` | "Rolling", "LTS", or null | Fallback target classification when a base branch matches neither RollingBranches nor LtsBranchPrefixes. Empty/zero: null or unrecognized values leave unmatched branches without a Target label. |
<!-- docs:end configuration-basic -->

See [appsettings.demo.jsonc](../../appsettings.demo.jsonc) for the complete reference with defaults and bounds.

## Troubleshooting

| Symptom | Likely cause | Action |
|---|---|---|
| Wrong target label applied | Base branch does not match `LtsBranchPrefixes` | Add the branch prefix to `TargetClassification:LtsBranchPrefixes` |
| Missing `Target:*` label | Managed label not provisioned in repository | Provision `Target: Rolling` and `Target: LTS` |

## Internals

Branch matching order and mutex arbitration are documented in [internals/target-classification.md](../internals/target-classification.md).
