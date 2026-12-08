# Labels and mutex rules

This page documents every label managed by `abaci-bot`, the single-choice mutex groups enforced by
`LabelMutexEngine`, and the commands to provision labels in target repositories.

## Background

`Services/GitHubLabels.cs` is the single source of truth for managed label names. GitHub does not
create missing labels automatically when the bot applies a tag.

> [!IMPORTANT]
> Create every managed label in your target repository before deploying `abaci-bot`. Attempting to
> apply a missing label fails the pipeline write for that event.

## Label taxonomy and mutex groups

When a module schedules a label that belongs to a mutex group, `LabelMutexEngine` automatically
schedules removal of every other label in that group. `Status: stale-exempt` is orthogonal to the
freshness group and is never stripped automatically.

<!-- docs:begin labels-reference -->
### Mutex groups

| Group | Labels |
|---|---|
| **Workflow** | `Workflow: In Dev`, `Workflow: Ready For Review`, `Workflow: In Review`, `Workflow: Blocked`, `Workflow: Complete` |
| **Contribution** | `Community: Student contribution`, `Community: Contribution` |
| **Target** | `Target: Rolling`, `Target: LTS` |
| **Severity** | `Severity: 1`, `Severity: 2`, `Severity: 3`, `Severity: 4` |
| **Vulnerability Lifecycle** | `Vulnerability: Detected`, `Vulnerability: Fixed-Pending`, `Vulnerability: Resolved`, `Vulnerability: Dismissed` |
| **Rebuild** | `Rebuild: 0`, `Rebuild: 1-10`, `Rebuild: 11-100`, `Rebuild: 101-500`, `Rebuild: 501-1000`, `Rebuild: 1001-2500`, `Rebuild: 2501-5000`, `Rebuild: 5001+` |
| **Attention Freshness** | `Status: New`, `Status: Stale` |

### Managed labels

| Label | Mutex group | Managed by |
|---|---|---|
| `AI Assistance` | Standalone | AI Assistance |
| `Auto-Update` | Standalone | Package Updates |
| `Auto-Update: Blocked` | Standalone | Package Updates |
| `Auto-Update: rustcrate` | Standalone | Package Updates |
| `BuildSystem: autotools` | Standalone | Build System |
| `BuildSystem: cmake` | Standalone | Build System |
| `BuildSystem: golang` | Standalone | Build System |
| `BuildSystem: golangmodule` | Standalone | Build System |
| `BuildSystem: meson` | Standalone | Build System |
| `BuildSystem: misc` | Standalone | Build System |
| `BuildSystem: pyproject` | Standalone | Build System |
| `BuildSystem: rust` | Standalone | Build System |
| `BuildSystem: rustcrate` | Standalone | Build System |
| `CI` | Standalone | Build System |
| `Commits: Updated` | Standalone | Workflow State |
| `Community: Contribution` | Contribution | Contributor Classification |
| `Community: Student contribution` | Contribution | Contributor Classification |
| `Compliance: License Issue` | Standalone | SPDX Compliance |
| `Impact: ABI` | Standalone | ABI Compliance |
| `Impact: Breaking Change` | Standalone | ABI Compliance |
| `Rebuild: 0` | Rebuild | Rebuild Impact |
| `Rebuild: 1-10` | Rebuild | Rebuild Impact |
| `Rebuild: 1001-2500` | Rebuild | Rebuild Impact |
| `Rebuild: 101-500` | Rebuild | Rebuild Impact |
| `Rebuild: 11-100` | Rebuild | Rebuild Impact |
| `Rebuild: 2501-5000` | Rebuild | Rebuild Impact |
| `Rebuild: 5001+` | Rebuild | Rebuild Impact |
| `Rebuild: 501-1000` | Rebuild | Rebuild Impact |
| `Severity: 1` | Severity | CVE Security, Active CVE Watch |
| `Severity: 2` | Severity | CVE Security, Active CVE Watch |
| `Severity: 3` | Severity | CVE Security, Active CVE Watch |
| `Severity: 4` | Severity | CVE Security, Active CVE Watch |
| `Status: ABI Unverified` | Standalone | ABI Compliance |
| `Status: New` | Attention Freshness | New PR Triage |
| `Status: Stale` | Attention Freshness | Stale Lifecycle |
| `Status: stale-exempt` | Standalone | Package Updates, Active CVE Watch |
| `Target: LTS` | Target | Target Stream |
| `Target: Rolling` | Target | Target Stream |
| `Type: Build Failure` | Standalone | Reserved constant (not written) |
| `Type: Documentation` | Standalone | Change Type |
| `Type: Frontend` | Standalone | Change Type |
| `Type: Infrastructure` | Standalone | Change Type |
| `Type: Packaging` | Standalone | Change Type |
| `Vulnerability: Detected` | Vulnerability Lifecycle | CVE Security, Active CVE Watch |
| `Vulnerability: Dismissed` | Vulnerability Lifecycle | CVE Security |
| `Vulnerability: Fixed-Pending` | Vulnerability Lifecycle | CVE Security |
| `Vulnerability: Resolved` | Vulnerability Lifecycle | CVE Security, Active CVE Watch |
| `Workflow: Blocked` | Workflow | Rebuild Impact |
| `Workflow: Complete` | Workflow | Workflow State |
| `Workflow: In Dev` | Workflow | Workflow State |
| `Workflow: In Review` | Workflow | Workflow State |
| `Workflow: Ready For Review` | Workflow | Workflow State |
<!-- docs:end labels-reference -->

## Provision labels with GitHub CLI

Run the following commands with `gh` to create or update all required labels in a package
repository.

```bash
REPO="openRuyi-Project/openRuyi"

# Workflow lifecycle
gh label create "Workflow: In Dev" --repo "$REPO" --color "fbca04" --description "Work in progress or draft pull request." --force
gh label create "Workflow: Ready For Review" --repo "$REPO" --color "0e8a16" --description "Pull request is ready for maintainer review." --force
gh label create "Workflow: In Review" --repo "$REPO" --color "1d76db" --description "Pull request is actively under review by maintainers." --force
gh label create "Workflow: Blocked" --repo "$REPO" --color "b60205" --description "Pull request is blocked due to excessive rebuild impact or review hold." --force
gh label create "Workflow: Complete" --repo "$REPO" --color "6f42c1" --description "Pull request has been merged." --force

# Status and triage
gh label create "Status: New" --repo "$REPO" --color "c5def5" --description "Newly opened pull request awaiting initial human review." --force
gh label create "Status: Stale" --repo "$REPO" --color "ffffff" --description "Inactive issue or pull request subject to automated closure." --force
gh label create "Status: stale-exempt" --repo "$REPO" --color "ffffff" --description "Protected from automated stale lifecycle sweeps." --force
gh label create "Status: ABI Unverified" --repo "$REPO" --color "ededed" --description "ABI comparison could not be completed (tool or baseline unavailable)." --force

# Release target streams
gh label create "Target: Rolling" --repo "$REPO" --color "bfdadc" --description "Targets the rolling release branch." --force
gh label create "Target: LTS" --repo "$REPO" --color "d4c5f9" --description "Targets a Long-Term Support release branch." --force

# Contributor classification
gh label create "Community: Student contribution" --repo "$REPO" --color "006b75" --description "Contribution from recognized student email domains." --force
gh label create "Community: Contribution" --repo "$REPO" --color "bfd4f2" --description "General community contribution." --force

# Change types
gh label create "Type: Packaging" --repo "$REPO" --color "c2e0c6" --description "Modifies RPM packaging, specs, or patches." --force
gh label create "Type: Documentation" --repo "$REPO" --color "0075ca" --description "Modifies documentation files exclusively." --force
gh label create "Type: Infrastructure" --repo "$REPO" --color "ed9121" --description "Modifies repository workflows or infrastructure." --force

# Build systems and CI
gh label create "CI" --repo "$REPO" --color "5319e7" --description "Modifies continuous integration configuration." --force
gh label create "BuildSystem: autotools" --repo "$REPO" --color "d4c5f9" --description "Spec builds using GNU Autotools." --force
gh label create "BuildSystem: cmake" --repo "$REPO" --color "d4c5f9" --description "Spec builds using CMake." --force
gh label create "BuildSystem: golangmodule" --repo "$REPO" --color "d4c5f9" --description "Spec builds using Go modules." --force
gh label create "BuildSystem: golang" --repo "$REPO" --color "d4c5f9" --description "Spec builds using standard Go." --force
gh label create "BuildSystem: rustcrate" --repo "$REPO" --color "d4c5f9" --description "Spec builds using Rust Cargo crates." --force
gh label create "BuildSystem: rust" --repo "$REPO" --color "d4c5f9" --description "Spec builds using Rust toolchain." --force
gh label create "BuildSystem: meson" --repo "$REPO" --color "d4c5f9" --description "Spec builds using Meson." --force
gh label create "BuildSystem: pyproject" --repo "$REPO" --color "d4c5f9" --description "Spec builds using Python pyproject." --force
gh label create "BuildSystem: misc" --repo "$REPO" --color "d4c5f9" --description "Fallback applied when spec declares no recognized BuildSystem header." --force

# Compliance and notifications
gh label create "Compliance: License Issue" --repo "$REPO" --color "6699cc" --description "Spec declares a missing or non-standard SPDX license identifier." --force
gh label create "Commits: Updated" --repo "$REPO" --color "d93f0b" --description "New commits pushed while pull request was in Workflow: Blocked." --force
gh label create "AI Assistance" --repo "$REPO" --color "0052cc" --description "Author declared AI assistance in the pull request description." --force

# ABI and breaking changes
gh label create "Impact: ABI" --repo "$REPO" --color "ff7619" --description "Binary interface changes detected (compatible or incompatible)." --force
gh label create "Impact: Breaking Change" --repo "$REPO" --color "d93f0b" --description "Binary interface breaking change detected (SONAME change or removed symbols)." --force

# CVE severity and lifecycle
gh label create "Severity: 1" --repo "$REPO" --color "ff0000" --description "Critical CVE severity (CVSS 9.0-10.0)." --force
gh label create "Severity: 2" --repo "$REPO" --color "ff6600" --description "High CVE severity (CVSS 7.0-8.9)." --force
gh label create "Severity: 3" --repo "$REPO" --color "ffcc00" --description "Medium CVE severity (CVSS 4.0-6.9)." --force
gh label create "Severity: 4" --repo "$REPO" --color "cccccc" --description "Low CVE severity (CVSS < 4.0, including 0.0)." --force
gh label create "Vulnerability: Detected" --repo "$REPO" --color "b60205" --description "CVE mentioned; security verification active or upstream unverified." --force
gh label create "Vulnerability: Fixed-Pending" --repo "$REPO" --color "fbca04" --description "CVE fix undergoing maintainer review." --force
gh label create "Vulnerability: Resolved" --repo "$REPO" --color "0e8a16" --description "CVE fix merged into repository." --force
gh label create "Vulnerability: Dismissed" --repo "$REPO" --color "e4e669" --description "CVE tracking dismissed by repository maintainers." --force

# Rebuild impact tiers
gh label create "Rebuild: 0" --repo "$REPO" --color "c2e0c6" --description "No downstream package rebuilds required." --force
gh label create "Rebuild: 1-10" --repo "$REPO" --color "c2e0c6" --description "1 to 10 downstream packages affected." --force
gh label create "Rebuild: 11-100" --repo "$REPO" --color "bfdadc" --description "11 to 100 downstream packages affected." --force
gh label create "Rebuild: 101-500" --repo "$REPO" --color "fef2c0" --description "101 to 500 downstream packages affected." --force
gh label create "Rebuild: 501-1000" --repo "$REPO" --color "fef2c0" --description "501 to 1000 downstream packages affected." --force
gh label create "Rebuild: 1001-2500" --repo "$REPO" --color "d4c5f9" --description "1001 to 2500 downstream packages affected." --force
gh label create "Rebuild: 2501-5000" --repo "$REPO" --color "f9d0c4" --description "2501 to 5000 downstream packages affected." --force
gh label create "Rebuild: 5001+" --repo "$REPO" --color "e99695" --description "Over 5000 downstream packages affected." --force

# Automated package updates
gh label create "Auto-Update" --repo "$REPO" --color "0366d6" --description "Pull request automatically created for package updates." --force
gh label create "Auto-Update: rustcrate" --repo "$REPO" --color "dea584" --description "Pull request automatically created for Rust crate updates." --force
gh label create "Auto-Update: Blocked" --repo "$REPO" --color "d73a4a" --description "Package updates blocked due to repeated CI failures or post-merge OBS failures." --force
```

### Optional: Homepage repository label

`Type: Frontend` applies only to repositories listed in `ChangeTypeClassification:HomepageRepositories`:

```bash
REPO="openRuyi-Project/homepage"
gh label create "Type: Frontend" --repo "$REPO" --color "e99695" --description "Modifies frontend assets (.vue, .ts, .css)." --force
```

## Migrate renamed labels

When upgrading an older repository or sandbox, create the replacement label first, re-tag open
items, and then delete the retired label:

| Retired label | Replacement label |
|---|---|
| `new` | `Status: New` |
| `Status: Pinned` | `Status: stale-exempt` |
| `Impact: ABI Check Failed` | `Status: ABI Unverified` |
| `Vulnerability: Pending Verification` | `Vulnerability: Detected` |

## Related resources

- [Change a managed label](../guides/change-a-label.md) — developer steps for modifying labels.
- [Governance pipeline](governance-pipeline.md) — how mutex arbitration runs before GitHub writes.
