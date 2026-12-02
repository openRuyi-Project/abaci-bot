# Testing and Verification Guide

This page describes the automated testing architecture, webhook simulation harness, coverage requirements, and local execution commands for `abaci-bot`.

---

## 1. Testing Framework and Architecture

`abaci-bot` maintains a comprehensive test suite in `tests/abaci-bot.Tests/` built on:
- **xUnit**: Test runner and assertion framework.
- **NSubstitute**: Mocking framework for GitHub API clients, HTTP services, and process runners.
- **Coverlet**: Code coverage instrumentation for line and branch analysis.

The test suite tests end-to-end webhook processing with fake GitHub API responses, verifying label mutations, comments, and concurrency locking.

---

## 2. Webhook Event Trigger Matrix

The test suite simulates GitHub webhook events across various scenarios:

| Event Type | Action | Scenarios Tested |
|---|---|---|
| `pull_request` | `opened` | Tagging `Status: New`, classifying release stream (`Target: Rolling` / `Target: LTS`), checking author email for `Community:`, detecting build system, validating SPDX license, parsing CVEs, computing rebuild impact. |
| `pull_request` | `synchronize` | Updating rebuild impact on new commits, adding `Commits: Updated` if currently in `Workflow: Blocked` (removed only when a non-author Captain responds), triggering re-evaluation of spec licenses. |
| `pull_request` | `closed` | Setting `Workflow: Complete` on merge, transitioning CVE tracking to `Vulnerability: Resolved`. |
| `pull_request` | `ready_for_review` | Transitioning from `Workflow: In Dev` to `Workflow: Ready For Review`. |
| `pull_request` | `converted_to_draft` | Reverting to `Workflow: In Dev`. |
| `pull_request_review` | `submitted` | Team Captain reviews advance PR from `Ready For Review` to `In Review`, removing `Status: New`. |
| `issue_comment` | `created` | First human non-author comment removes `Status: New`. |
| `workflow_run` | `completed` | Downloading RPM artifacts, executing Libabigail `abipkgdiff`, and applying `Impact: ABI`, `Impact: Breaking Change`, or `Status: ABI Unverified`. |
| `pull_request` | `edited` | Re-evaluating `Workflow:*` labels on title changes (`WIP:` added/removed) and updating rebuild impact / WIP TIP reminders on title or body edits. |
| `pull_request` | `labeled` / `unlabeled` | Clearing active `Workflow:*` labels when `Workflow: Blocked` is added, and restoring `Workflow: In Dev` / `Workflow: In Review` when `Workflow: Blocked` is removed without an active workflow label already present. |
| Any webhook (`X-GitHub-Delivery`) | Redelivery / Retry | In-memory bounded TTL deduplication (`10` min / `4096` cap) and file-backed durable inbox persistence (`FileWebhookInboxStore`, `Capacity + MaxConcurrency` entry headroom / `64 MiB` / `MaxReplayAgeHours=72` cap) skipping duplicate delivery IDs, rolling back deduplication claims and recording runtime health on persistence storage failures (`IOException` / `UnauthorizedAccessException`) so immediate redeliveries succeed, draining persisted-but-contended deliveries in-process (`IWebhookDeferredReplaySink`), reserving live headroom during startup replay (`WebhookInboxReplayService`), HTTP `503` overload rejection when inbox capacity is saturated or `/health` detects degraded worker pools, non-retriable `4xx`/invalid-state refresh aborts without retrying, and strict dual-mode comment ownership (`BotCommitOwnership.IsOwnBotComment`: App requires `AccountType.Bot` + `<slug>[bot]` and rejects bare `<slug>` users; `BotPat` requires `Type != AccountType.Bot` + exact PAT login; unresolved identity fails closed) with event/section-scoped consolidated review markers (`sha:<headSha>:<eventKey>:<sectionHash>` / `hash:<sectionHash>:<eventKey>`) preserving multi-section posts on the same SHA plus `<!-- abaci-bot:rebuild-gate -->` preservation and `(owner/repo#pr, headSha)` carryover (`3` hours TTL) across rate-limit retries up to `65` minutes. |

---

## 3. Local Execution Commands

### Run All Tests
```powershell
dotnet test
```

### Run Tests with Code Coverage
```powershell
dotnet test -c Release --verbosity normal --collect:"XPlat Code Coverage" --settings coverlet.runsettings
```

### Filter Specific Tests
```powershell
# Run only ABI compliance tests
dotnet test --filter "FullyQualifiedName~AbiCompliance"

# Run only Rebuild Impact tests
dotnet test --filter "FullyQualifiedName~RebuildImpact"
```

### Release Compilation Gate
Verify that zero warnings and zero compiler diagnostics exist:
```powershell
dotnet build -c Release -warnaserror
```

---

## 4. Quality & Verification Gates

All pull requests and deployment builds must satisfy the following criteria:

| Metric | Required Threshold | Verification Command |
|---|---|---|
| **Compiler Warnings** | **0 warnings** (`-warnaserror`) | `dotnet build -c Release -warnaserror` |
| **Test Pass Rate** | **100%** (0 failures, 0 skipped; requires prior Release build) | `dotnet build -c Release -warnaserror && dotnet test -c Release --no-build` |
| **Line Coverage** | **>= 80.0%** | `dotnet test -c Release --collect:"XPlat Code Coverage" --settings coverlet.runsettings` |
| **Branch Coverage** | **>= 80.0%** | `dotnet test -c Release --collect:"XPlat Code Coverage" --settings coverlet.runsettings` |
| **Obsolete Labels** | **0 occurrences in source code** (excluding docs/migration references) | `git grep` check on `Services/`, `Modules/`, `Pipelines/` |
| **Source & Comment Hygiene** | **0 emojis in source code identifiers/comments and PR governance review outputs (`GovernanceCommentFormatterTests`), 0 internal task codes** | Automated test + codebase audit |

---

## 5. End-to-End Sandbox Testing

When deploying to a testing or staging repository:
1. Provision required labels using `docs/labels.md`.
2. Configure webhook delivery in GitHub repository settings pointing to your testing endpoint (`https://<your-endpoint>/`).
3. Open a test PR modifying a `.spec` file to verify automated labeling and comment posting.

---

## 6. Documentation Contract & Structural Gates

`ModuleDocumentationContractTests`, `DocumentationContractTests`, `DemoConfigurationOptionsTests`, and `LabelDocumentationTests` enforce code-owned documentation contracts on every `dotnet test` run:

1. **Generated region parity (`DocsGenerated_MatchesRepository`)**: All `<!-- docs:begin ... -->` / `<!-- docs:end ... -->` blocks in `README.md`, `docs/modules/*.md`, `docs/advanced/*.md`, and `docs/internals/*.md` must match `ModuleDocsGenerator` (rejected when `CI=true`). Regenerate locally with:

```bash
UPDATE_DOCS=1 dotnet test --filter DocsGenerated_MatchesRepository
```

2. **User-page code contracts (`UserModulePages_SatisfyCodeContracts`)**: Every `docs/modules/<slug>.md` must include non-empty `at-a-glance`, `configuration-basic` (when `OptionsSection` is set), and `labels` (when labels exist) regions and link to `../internals/<slug>.md`.
3. **Config JSON & key validation (`UserModulePages_ConfigBlocksAndKeyReferences_MatchConfigSchemaCatalog`)**: Every ```` ```json ```` block across `docs/modules/`, `docs/advanced/`, and `docs/internals/` and every `Section:Key` backtick reference on user pages must match `ConfigSchemaCatalog` types, ranges, allowed values, and absolute-path rules.
4. **Metadata, bidirectional triggers, labels, demo, and link gates**: Every `IPullRequestModule` and user-facing `IHostedService` must have `[ModuleDoc]`, triggers must match `ShouldProcess` and `ConfigSchemaCatalog` schedule interval options, `EveryOptionProperty_IsMentionedInItsDocumentation` and `RequiredOperationalFacts_ArePresentInDocumentation` enforce option/fact coverage, `ModulePrioritiesAndRegistrations_MatchArchitectureTable`, `BackgroundServices_AreDocumentedInArchitecture`, and `MutexGroups_MatchArchitectureAndLabelsDocumentation` check `docs/architecture.md` and `docs/labels.md` mutex groups, `LabelDocumentationTests` checks `docs/labels.md` provisioning parity, `DemoConfigurationOptionsTests` validates `appsettings.demo.jsonc` golden parity and `ValidatorSource` alignment, and all relative Markdown links must resolve.
