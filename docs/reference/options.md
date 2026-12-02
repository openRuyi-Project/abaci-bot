# Configuration reference

Every configuration option supported by `abaci-bot`, generated from `[ConfigField]` metadata in
`Options/*.cs` and `Services/ConfigSchemaCatalog.cs`.

To change how you deploy or supply secrets, see [Configure the bot](../guides/configure.md).

<!-- docs:begin options-reference -->
## GitHubApp

Source: `none (validated by Program.cs at startup; no code defaults)`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `GitHubApp:AppId` | `int` | `null` | >= 1 | GitHub App numeric application ID. |
| `GitHubApp:InstallationId` | `long` | `null` | >= 1 | GitHub App installation ID for the target repository or organization. |
| `GitHubApp:PrivateKey` | `string` | `null` | — | GitHub App RSA private key used to sign installation access tokens. When empty: missing or unparsable value aborts startup. |
| `GitHubApp:WebhookSecret` | `string` | `null` | — | Shared HMAC secret used to verify incoming GitHub webhook payloads. When empty: missing aborts startup; wrong value rejects every webhook delivery with HTTP 400. |
| `GitHubApp:TeamName` | `string` | `null` | — | GitHub organization team slug whose members hold captain privileges. When empty: missing aborts startup; unknown team causes captain-only transitions to fail. |

## Kestrel

Source: `ASP.NET Core defaults, overridden by ASPNETCORE_HTTP_PORTS and the Docker image (port 3456)`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `Kestrel:Endpoints:Http:Url` | `string` | `"http://0.0.0.0:3456"` | — | Listening URL bound by Kestrel for webhook HTTP traffic. When empty: 0.0.0.0 is reachable through container port mapping; 127.0.0.1 is loopback-only. Defaults to http://0.0.0.0:3456 in container. |

## TargetClassification

Source: `Options/TargetClassificationOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `TargetClassification:LtsRepositories` | `string[]` | `[]` | — | Optional repositories dedicated exclusively to LTS releases. When empty: LTS classification is decided solely by LtsBranchPrefixes. |
| `TargetClassification:LtsBranchPrefixes` | `string[]` | `["lts/","lts-"]` | — | Base branch name prefixes indicating LTS tracking. When empty: no branch is classified as LTS by prefix. |
| `TargetClassification:RollingBranches` | `string[]` | `["main","master","rolling"]` | — | Exact base branch names representing the standard Rolling track. When empty: no branch is explicitly Rolling; DefaultTarget applies. |
| `TargetClassification:DefaultTarget` | `string` | `"Rolling"` | "Rolling", "LTS", or null | Fallback target classification when a base branch matches neither RollingBranches nor LtsBranchPrefixes. When empty: null or unrecognized values leave unmatched branches without a Target label. |

## ChangeTypeClassification

Source: `Options/ChangeTypeClassificationOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `ChangeTypeClassification:DocumentationExtensions` | `string[]` | `[".md",".txt",".rst"]` | — | File extensions recognized as purely documentation. When empty: extension-based documentation detection is disabled. |
| `ChangeTypeClassification:DocumentationDirectories` | `string[]` | `["docs/","doc/"]` | — | Directory prefixes recognized as documentation directories. When empty: directory-based documentation detection is disabled. |
| `ChangeTypeClassification:PackagingExtensions` | `string[]` | `[".spec",".patch",".diff"]` | — | File extensions recognized as RPM packaging changes. When empty: extension-based packaging detection is disabled. |
| `ChangeTypeClassification:PackagingDirectories` | `string[]` | `["SPECS/","SOURCES/"]` | — | Directory prefixes recognized as RPM packaging areas. When empty: directory-based packaging detection is disabled. |
| `ChangeTypeClassification:FrontendExtensions` | `string[]` | `[".vue",".ts",".js",".jsx",".tsx",".html",".css",".scss",".less"]` | — | File extensions recognized as frontend code (evaluated only for HomepageRepositories). When empty: Type: Frontend is never applied. |
| `ChangeTypeClassification:PackageRepositories` | `string[]` | `["openRuyi"]` | — | Repository names using the package strategy (others fall back to documentation/CI heuristics). When empty: no repository uses the package strategy; unlisted repositories use the generic strategy. |
| `ChangeTypeClassification:HomepageRepositories` | `string[]` | `["homepage"]` | — | Repository names using frontend change-type detection rules. When empty: frontend rules never apply to any repository. |

## StaleLifecycle

Source: `Options/StaleLifecycleOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `StaleLifecycle:Enabled` | `bool` | `false` | — | Master toggle for the background stale management worker. |
| `StaleLifecycle:DryRun` | `bool` | `true` | — | Safety dry-run switch preventing live GitHub writes. |
| `StaleLifecycle:MonitoredRepositories` | `string[]` | `[]` | — | Repositories monitored for stale lifecycle sweeps. When empty: no repository is scanned, so the worker is effectively idle. |
| `StaleLifecycle:ExcludedRepositories` | `string[]` | `[]` | — | Repositories explicitly excluded from stale management (takes precedence over MonitoredRepositories). When empty: nothing is excluded; entries here win over MonitoredRepositories. |
| `StaleLifecycle:StaleDays` | `int` | `30` | 1..3650 days | Inactive days before an issue or PR is marked with Status: Stale (also used in dry-run candidate previews). |
| `StaleLifecycle:CloseDays` | `int` | `7` | 1..3650 days | Grace period in days after Status: Stale before automatic closure (anchored by the stale comment). |
| `StaleLifecycle:ExemptLabels` | `string[]` | `["Status: stale-exempt","Workflow: Blocked","Security","Epic"]` | — | Labels that exempt an issue or PR from stale marking and closure. When empty: no label protects an item from stale processing. |
| `StaleLifecycle:StaleCommentTemplate` | `string` | `"This issue or pull request has been automatically marked as stale because it has not had recent activity within the last {StaleDays} days. It will be closed in {CloseDays} days if no further activity occurs. If this is still relevant, please comment or push a commit to keep it active. Thank you for your contributions!"` | — | Comment template posted when an issue or PR is marked with Status: Stale. When empty: the built-in default stale notification message is posted. |
| `StaleLifecycle:CloseCommentTemplate` | `string` | `"This issue or pull request was closed because it has been stalled for over {CloseDays} days with no activity after being marked as stale. Feel free to reopen it or file a new one if you would like to continue the work."` | — | Comment template posted when a stale issue or PR is automatically closed. When empty: the built-in default close notification message is posted. |
| `StaleLifecycle:CheckIntervalHours` | `int` | `24` | 1..8760 hours | Execution interval controlling how often an enabled worker starts a new sweep. |
| `StaleLifecycle:RequestThrottleMilliseconds` | `int` | `500` | >= 0 milliseconds | Delay inserted between individual GitHub API candidate operations to prevent burst throttling. |
| `StaleLifecycle:MinRateLimitRemaining` | `int` | `100` | >= 0 API requests remaining | Minimum remaining GitHub API quota required before starting a stale sweep. |
| `StaleLifecycle:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended to stale warning and auto-close comments. When empty: no documentation links are appended to stale lifecycle comments. |

## BotDetection

Source: `Options/BotDetectionOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `BotDetection:Whitelist` | `string[]` | `["github-actions","github-actions[bot]","abaci-bot","abaci-bot[bot]","dependabot","dependabot[bot]"]` | — | Explicit GitHub logins or "[bot]" slugs treated as bots when guarding human triage transitions. When empty: only GitHub's own bot markers ("type=Bot" and the "[bot]" suffix) are recognized; listed accounts no longer suppress triage-label removal. |

## SpdxCompliance

Source: `Options/SpdxComplianceOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `SpdxCompliance:Enabled` | `bool` | `true` | — | Enables or disables the SPDX license compliance scanning module. |
| `SpdxCompliance:UpdateRemoteUrl` | `string` | `"https://spdx.org/licenses/licenses.json"` | — | Remote URL of the official SPDX licenses JSON index. When empty: the embedded license list is used and no remote refresh is attempted. |
| `SpdxCompliance:UpdateExceptionsRemoteUrl` | `string` | `"https://spdx.org/licenses/exceptions.json"` | — | Remote URL of the official SPDX exceptions JSON index. When empty: the embedded exception list is used and no remote refresh is attempted. |
| `SpdxCompliance:AutoUpdateIntervalHours` | `double` | `24` | 0..8760 hours | Periodic background update interval for SPDX data. |
| `SpdxCompliance:AllowLegacyAliases` | `bool` | `true` | — | Whether known RPM legacy license aliases (GPLv2+, ASL 2.0, etc.) are accepted. |
| `SpdxCompliance:MaxDegreeOfParallelism` | `int` | `8` | >= 1 concurrent workers | Maximum concurrency used for parallel spec evaluation. |
| `SpdxCompliance:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended to the consolidated PR review footer when SpdxCompliance triggers a license compliance notice. When empty: no SPDX-specific documentation links are appended. |

## CveSecurity

Source: `Options/CveSecurityOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `CveSecurity:Enabled` | `bool` | `true` | — | Enables or disables the CVE security vulnerability tracking module. |
| `CveSecurity:OsvApiBaseUrl` | `string` | `"https://api.osv.dev/v1/vulns/"` | — | Base URL for the OSV.dev vulnerability lookup API. When empty: OSV lookup is skipped while NVD fallback is still attempted. |
| `CveSecurity:NvdApiBaseUrl` | `string` | `"https://services.nvd.nist.gov/rest/json/cves/2.0"` | — | Base URL for the NIST NVD CVE 2.0 API. When empty: NVD fallback lookup is skipped and only OSV is used. |
| `CveSecurity:NvdApiKey` | `string` | `null` | — | Optional NIST NVD API key used to increase query rate limits. When empty: null or empty uses unauthenticated NVD rate limits. |
| `CveSecurity:CacheExpirationHours` | `double` | `12` | 0..8760 hours | In-memory cache duration for confirmed CVE lookup results. |
| `CveSecurity:UnknownCacheExpirationHours` | `double` | `1` | 0..8760 hours | In-memory cache duration for unknown/unindexed CVE records before re-querying. |
| `CveSecurity:RequestTimeoutSeconds` | `double` | `15` | 0.1..300 seconds | HTTP request timeout applied to each OSV/NVD request. |
| `CveSecurity:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended to the consolidated PR review footer when VulnerabilityModule posts a CVE security breakdown notice. When empty: no CVE-specific documentation links are appended. |

## RebuildImpact

Source: `Options/RebuildImpactOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `RebuildImpact:Enabled` | `bool` | `true` | — | Enables or disables downstream RPM rebuild impact analysis and merge gating. |
| `RebuildImpact:PrimaryXmlUrl` | `string` | `null` | — | Remote URL to repomd.xml or a primary.xml(.gz/.zst) file. When empty: null falls back to the repository derived from AbiCompliance:StableRpmBaseUrl; if neither is set, no dependency graph is loaded and no Rebuild label is applied. |
| `RebuildImpact:LocalCachePath` | `string` | `null` | — | Path to a local primary metadata FILE (.xml or .xml.gz), not a directory. When empty: null means no local snapshot is read. |
| `RebuildImpact:RefreshIntervalHours` | `double` | `6` | > 0 hours | Polling interval for refreshing repository repodata (must be finite and <= 8760; values below 0.1 are clamped to 0.1). |
| `RebuildImpact:CalculationMode` | `string` | `"Transitive"` | "Transitive" (full reverse closure) or "Direct" (immediate dependents) | Dependency graph traversal mode. |
| `RebuildImpact:MaxDepth` | `int` | `null` | >= 1 or null dependency hops | Maximum recursive traversal depth for transitive closure calculation. When empty: null enables unlimited traversal depth. |
| `RebuildImpact:BlockThreshold` | `int` | `1001` | >= 0 affected packages | Affected package threshold triggering Workflow: Blocked on TargetBranchToBlock (0 blocks every change). |
| `RebuildImpact:TargetBranchToBlock` | `string` | `"Rolling"` | — | Target release branch subject to rebuild impact merge blocking. When empty: falls back to "Rolling" when omitted. |
| `RebuildImpact:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended dynamically to the consolidated PR review footer when RebuildImpact triggers a blocked rebuild gate (deduplicated against inline body URLs and BotState:GeneralDocumentationLinks). When empty: no rebuild-specific documentation links are appended. |

## AbiCompliance

Source: `Options/AbiComplianceOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `AbiCompliance:Enabled` | `bool` | `true` | — | Enables or disables binary ABI compliance checking. |
| `AbiCompliance:AbipkgdiffExecutablePath` | `string` | `"abipkgdiff"` | — | Executable name or absolute path for the Libabigail abipkgdiff binary. When empty: the startup probe fails and the deployment gate decides whether startup continues. |
| `AbiCompliance:EnableFallback` | `bool` | `true` | — | Enables automatic fallback to the managed C# ELF/RPM symbol diff engine when native abipkgdiff is unavailable. |
| `AbiCompliance:AllowManagedFallback` | `bool` | `false` | — | Explicit deployment consent to use managed symbol-level ABI comparison when native abipkgdiff is unavailable. |
| `AbiCompliance:StrictEngine` | `bool` | `false` | — | Strict native-tool enforcement switch. |
| `AbiCompliance:WorkflowNames` | `string[]` | `["build","package","rpm"]` | — | Workflow name or path substrings authorized to trigger ABI analysis on workflow_run events. When empty: built-in defaults build, package, and rpm are used. |
| `AbiCompliance:StableRpmBaseUrl` | `string` | `null` | — | Absolute base URL of the stable RPM repository root for baseline package lookups. When empty: null disables baseline lookups so every check ends as Status: ABI Unverified. |
| `AbiCompliance:TempExtractionDirectory` | `string` | `null` | — | Working directory used for temporary RPM extraction during ABI comparison. When empty: null uses the system temporary directory. |
| `AbiCompliance:TimeoutSeconds` | `int` | `300` | > 0 seconds | Process timeout applied to a single abipkgdiff invocation. |
| `AbiCompliance:MaxTotalPayloadBytes` | `long` | `1073741824` | > 0 bytes | Maximum uncompressed payload processed by the managed engine (exceeding it fails the check instead of exhausting memory). |
| `AbiCompliance:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended to the consolidated PR review footer when AbiCompliance posts an ABI breaking-change or unverified notice. When empty: no ABI-specific documentation links are appended. |

## FileCache

Source: `Options/FileCacheOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `FileCache:MaxSizeBytes` | `long` | `52428800` | >= 0 bytes | Maximum total bytes retained in the in-memory Git blob/file content cache before LRU eviction (50 MiB). |

## PackageUpdate

Source: `Options/PackageUpdateOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `PackageUpdate:Enabled` | `bool` | `false` | — | Master toggle for the automated upstream package update background worker. |
| `PackageUpdate:DryRun` | `bool` | `true` | — | Safety dry-run switch for package updates. |
| `PackageUpdate:TargetRepository` | `string` | `"openRuyi-Project/openRuyi"` | — | Target repository managed by automated package update sweeps. When empty: empty or non-"owner/repo" values fail startup validation. |
| `PackageUpdate:BotLogin` | `string` | `"aqua-rium"` | — | Fallback GitHub login used only in BotPat mode when live IBotIdentityProvider lookup fails. When empty: allowed at startup; ownership and bot-triage checks fail closed if live identity resolution also fails. |
| `PackageUpdate:BotPat` | `string` | `""` | — | Optional Personal Access Token switching all GitHub API calls globally to that PAT user identity. When empty: uses the GitHub App installation token instead (ConversationGuard:ArchiveEnabled=true is disallowed). |
| `PackageUpdate:BranchPrefix` | `string` | `"autoupdate/"` | — | Branch name prefix applied to automated package update branches. When empty: falls back to "autoupdate/". |
| `PackageUpdate:CheckIntervalHours` | `int` | `12` | 1..8760 hours | Interval between automated package update sweeps. |
| `PackageUpdate:Lookout:Enabled` | `bool` | `true` | — | Enables or disables the Lookout candidate source. |
| `PackageUpdate:Lookout:BaseUrl` | `string` | `"https://lookout.openruyi.cn"` | — | Base URL of the Lookout release index service. When empty: Lookout queries cannot run. |
| `PackageUpdate:Lookout:StaleThresholdHours` | `int` | `48` | 1..8760 hours | Maximum age before Lookout candidate observations are treated as stale. |
| `PackageUpdate:Lookout:FirstSeenStatePath` | `string` | `""` | — | Optional local file path for persisting Lookout first-observed timestamps across restarts. When empty: defaults to lookout-first-seen.json under BotState:StateDirectory (/state or local app data directory). |
| `PackageUpdate:RustCratePoller:Enabled` | `bool` | `true` | — | Enables or disables the crates.io candidate poller. |
| `PackageUpdate:RustCratePoller:IndexBaseUrl` | `string` | `"https://index.crates.io"` | — | Base URL of the crates.io sparse index. When empty: crates.io queries cannot run. |
| `PackageUpdate:RustCratePoller:MaxCratesPerSweep` | `int` | `60` | >= 1 crates | Maximum crates queried per sweep slice. |
| `PackageUpdate:RustCratePoller:RequestDelayMilliseconds` | `int` | `300` | >= 0 milliseconds | Delay inserted between crates.io sparse index HTTP requests. |
| `PackageUpdate:Obs:BaseUrl` | `string` | `"https://build.openruyi.cn"` | — | Base URL of the Open Build Service (OBS) instance for post-merge verification. When empty: OBS verification is disabled. |
| `PackageUpdate:Obs:Project` | `string` | `"openruyi"` | — | OBS project name containing the monitored packages. When empty: invalid when OBS verification is enabled. |
| `PackageUpdate:Obs:TargetRepository` | `string` | `"riscv64"` | — | OBS repository name (not an architecture). When empty: empty string matches any repository in _result and uses the matched value for freshness checks; if still empty, freshness returns null (treated as unverified). |
| `PackageUpdate:Obs:TargetArch` | `string` | `"riscv64"` | — | Target OBS build architecture filter. When empty: empty string matches any architecture in _result and uses the matched value for freshness checks; if still empty, freshness returns null (treated as unverified). |
| `PackageUpdate:Obs:RequireObsSuccessAfterMerge` | `bool` | `false` | — | Controls whether OBS post-merge failures apply Auto-Update: Blocked. |
| `PackageUpdate:AllowCrossMajorVersion` | `bool` | `false` | — | Controls whether automated updates may cross a major version boundary. |
| `PackageUpdate:SkipPackagesWithPatches` | `bool` | `true` | — | Controls handling of packages carrying downstream Patch directives. |
| `PackageUpdate:MaxCandidatesPerSweep` | `int` | `5` | >= 1 candidates | Maximum candidate updates evaluated per sweep cycle. |
| `PackageUpdate:MaxConcurrentPullRequests` | `int` | `5` | >= 1 pull requests | Maximum open automated update pull requests allowed concurrently (security advisories may use up to +5 additional slots). |
| `PackageUpdate:FailedPrTtlDays` | `int` | `7` | 1..363 days | Days an inactive failed PR stays open before auto-closure and lookback age for merged-branch reclamation (values outside 1..363 fail startup validation). |
| `PackageUpdate:CooldownHours` | `int` | `72` | 0..8760 hours | Minimum stabilization age an upstream release must reach before PR submission (security advisories bypass this delay). |
| `PackageUpdate:MaxConsecutiveFailures` | `int` | `3` | >= 1 failures | Consecutive failure threshold before giving up on a package and entering cooldown. |
| `PackageUpdate:IssueOnGivingUp` | `bool` | `true` | — | Whether to file a tracking issue when a package reaches MaxConsecutiveFailures. |
| `PackageUpdate:GiveUpIssueCooldownDays` | `int` | `30` | 1..3650 days | Shared recovery horizon controlling CI give-up cooldown, failure decay, and fallback OBS cooldown (values outside 1..3650 fail startup validation). |
| `PackageUpdate:GiveUpIssueLabel` | `string` | `"Status: stale-exempt"` | — | Label applied to tracking issues filed after repeated update failures. When empty: falls back to Status: stale-exempt. |
| `PackageUpdate:MinRateLimitRemaining` | `int` | `500` | >= 0 API requests remaining | Minimum remaining core GitHub API quota required to continue candidate sweeps. |
| `PackageUpdate:RequestThrottleMilliseconds` | `int` | `2000` | >= 0 milliseconds | Throttle delay inserted after publishing each update pull request to avoid secondary rate limits. |
| `PackageUpdate:MaxArchiveBytes` | `long` | `104857600` | >= 0 bytes | Max compressed tarball bytes accepted before falling back to Git Tree API (decompressed .spec entries stay capped at 4 MiB / 256 MiB). |
| `PackageUpdate:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended to automated package update PR comments (stepped-aside warnings and failed-PR TTL closures) and OBS blocked tracking issue bodies (before the hidden package marker). When empty: no documentation links are appended to package update PR comments. |

## CveActiveWatch

Source: `Options/CveActiveWatchOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `CveActiveWatch:Enabled` | `bool` | `false` | — | Master toggle for the active CVE vulnerability watch background worker. |
| `CveActiveWatch:DryRun` | `bool` | `true` | — | Safety dry-run switch preventing issue writes during proactive CVE scans. |
| `CveActiveWatch:TargetRepository` | `string` | `"openRuyi-Project/openRuyi"` | — | Target repository scanned for CVE exposure across RPM specs. When empty: empty or non-"owner/repo" values fail startup validation. |
| `CveActiveWatch:CheckIntervalHours` | `int` | `24` | 1..8760 hours | Interval between proactive CVE watch sweeps. |
| `CveActiveWatch:OsvBatchSize` | `int` | `1000` | 1..1000 packages per batch | Number of package queries batched into each OSV API request. |
| `CveActiveWatch:PackagesPerSweep` | `int` | `0` | >= 0 packages per sweep | Packages evaluated per sweep using a persisted repository-scoped 2PC watermark in bot-state.json when DryRun=false. |
| `CveActiveWatch:IncludeUnverifiedNativePackages` | `bool` | `false` | — | Controls best-effort OSV querying of native RPM specs lacking an authoritative upstream ecosystem. |
| `CveActiveWatch:MaxNvdQueriesPerDay` | `int` | `200` | >= 0 queries per day | Daily cap on fallback queries dispatched to NIST NVD when OSV lacks CVSS scores. |
| `CveActiveWatch:NvdRequestDelayMilliseconds` | `int` | `6500` | >= 0 milliseconds | Delay inserted between NVD requests to avoid HTTP 429 rate limits. |
| `CveActiveWatch:MaxConcurrentOsvRequests` | `int` | `8` | >= 1 concurrent requests | Maximum concurrent HTTP requests dispatched when resolving OSV vulnerability details. |
| `CveActiveWatch:IssueLabel` | `string` | `"Vulnerability: Detected"` | — | Label applied to proactive CVE tracking issues. When empty: falls back to Vulnerability: Detected. |
| `CveActiveWatch:CacheExpirationHours` | `int` | `168` | 1..8760 hours | Duration before cached proactive CVE query results expire. |
| `CveActiveWatch:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended to proactive CVE notices, auto-resolution comments, and tracking issue bodies (before the hidden package marker). When empty: no documentation links are appended to proactive CVE comments. |

## MilestoneSync

Source: `Options/MilestoneSyncOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `MilestoneSync:Enabled` | `bool` | `false` | — | Enables or disables automated monthly milestone synchronization on merged pull requests. |
| `MilestoneSync:DryRun` | `bool` | `true` | — | Safety dry-run switch for milestone synchronization. |
| `MilestoneSync:RepositoryAllowList` | `string[]` | `[]` | — | Repository allowlist eligible for automated milestone assignment and backfill. When empty: milestone synchronization is disabled globally across all repositories. |
| `MilestoneSync:CreationEnabled` | `bool` | `false` | — | Permits automatic creation of missing monthly milestones (YYYY.MM). |
| `MilestoneSync:DueDayOfMonth` | `int` | `25` | 1..28 day of month | Target due day of the month configured when creating a new monthly milestone. |
| `MilestoneSync:BackfillDays` | `int` | `30` | 1..365 days | Historical time window for backfilling merged pull requests lacking a milestone. |
| `MilestoneSync:SweepIntervalHours` | `int` | `24` | 1..168 hours | Execution interval for the background milestone backfill sweep service. |
| `MilestoneSync:TimeZoneId` | `string` | `"Asia/Shanghai"` | — | IANA or system timezone identifier used when determining the YYYY.MM release milestone month (handles UTC offsets and DST). When empty: empty or unrecognized timezone IDs fail startup validation fast. |

## ConversationGuard

Source: `Options/ConversationGuardOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `ConversationGuard:Enabled` | `bool` | `false` | — | Enables or disables conversation guard mention commands and closed PR locking. |
| `ConversationGuard:DryRun` | `bool` | `true` | — | Safety dry-run switch for conversation moderation actions. |
| `ConversationGuard:RepositoryAllowList` | `string[]` | `[]` | — | Repository allowlist eligible for conversation guard moderation and inactive lock sweeps. When empty: conversation moderation is disabled globally across all repositories. |
| `ConversationGuard:ArchiveEnabled` | `bool` | `false` | — | Independent safety switch enabling pull request archiving via GraphQL (@<bot> archive; strictly read-only until unarchived out-of-band). |
| `ConversationGuard:InactiveCloseDays` | `int` | `60` | 7..365 days | Threshold based on closed_at after which inactive closed PRs are automatically locked. |
| `ConversationGuard:SweepIntervalHours` | `int` | `12` | 1..72 hours | Execution interval for the background closed PR lock sweep service. |
| `ConversationGuard:AuthorLockConfirmTimeoutMinutes` | `int` | `15` | 1..60 minutes | Time window for the PR author to reply with @<bot> lock confirm (or archive confirm) before expiry. |
| `ConversationGuard:MaxLocksPerSweep` | `int` | `50` | 1..500 pull requests per repository per sweep | Maximum inactive closed PRs locked per repository per sweep (500 is the search transport cap; remaining PRs defer to the next sweep). |
| `ConversationGuard:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended to persistent ConversationGuard announcements and replies (omitted on ephemeral replies and dry-run logs). When empty: no documentation links are appended to ConversationGuard comments. |

## BotState

Source: `Options/BotStateOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `BotState:StateDirectory` | `string` | `""` | — | Absolute local directory path for persisting bot-state.json and default lookout-first-seen.json (relative paths fail startup validation). When empty: resolves LocalApplicationData/abaci-bot -> $XDG_DATA_HOME/abaci-bot -> $HOME/.local/share/abaci-bot (skipped when HOME="/") -> <temp>/abaci-bot-state (with warning). |
| `BotState:LocaleRetentionDays` | `int` | `180` | 1..3650 days | Retention period for user language preferences before inactive entries are pruned. |
| `BotState:DefaultLocale` | `string` | `"en"` | "en", "zh", and "en-*" / "zh-*" locale tags (normalized on validation) | Global fallback locale used when neither repository policy nor user preference is set. When empty: empty or unrecognized values fail startup validation. |
| `BotState:RepositoryForcedLocales` | `map` | `{}` | map values: "en", "zh", or "en-*" / "zh-*" locale tag | Per-repository forced locales disabling user language overrides for matched repositories. When empty: no repositories force a global language; users may select their preferred language. |
| `BotState:RepositoryDefaultLocales` | `map` | `{}` | map values: "en", "zh", or "en-*" / "zh-*" locale tag | Per-repository default locales applied when a user has no personal preference. When empty: repositories fall back to DefaultLocale. |
| `BotState:EphemeralReplyDeleteMinutes` | `int` | `5` | 0..1440 minutes | Delay before ephemeral bot usage and rejection replies are cleaned up. |
| `BotState:EphemeralReplyAction` | `enum` | `Delete` | "Delete" (deletes via REST API) or "Minimize" (folds as OUTDATED via GraphQL API) | Cleanup action executed when an ephemeral bot reply exceeds EphemeralReplyDeleteMinutes. |
| `BotState:GeneralDocumentationLinks` | `object[]` | `[]` | — | General documentation links rendered once in consolidated PR governance review comment footers when at least one triggered review finding requests general contribution guidance. When empty: no general contribution links are appended to consolidated review comment footers. |

## WipDraft

Source: `Options/WipDraftOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `WipDraft:Enabled` | `bool` | `true` | — | Enables or disables WIP-to-Draft TIP reminder comment reconciliation on pull requests. |
| `WipDraft:DryRun` | `bool` | `false` | — | Dry-run mode that logs intended TIP comment actions without mutating GitHub comments. |
| `WipDraft:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links rendered inside WIP/Ready TIP reminder comments. When empty: no external documentation links are appended to TIP comments. |

## WebhookDispatcher

Source: `Options/WebhookDispatcherOptions.cs`

| Option | Type | Default | Range or allowed | Description |
|---|---|---|---|---|
| `WebhookDispatcher:Capacity` | `int` | `256` | 1..10000 deliveries | Maximum total number of queued, active, and delayed-retry webhook deliveries tracked simultaneously (including persisted inbox items). |
| `WebhookDispatcher:MaxConcurrency` | `int` | `4` | 1..64 workers | Maximum number of background webhook worker tasks executing deliveries concurrently. |
| `WebhookDispatcher:MaxAttempts` | `int` | `3` | 1..10 attempts | Maximum total delivery attempts (initial attempt plus retries) for transient errors and rate limits. |
| `WebhookDispatcher:InlineRetryBlockThresholdSeconds` | `int` | `15` | 0..300 seconds | Retry delays up to this threshold run inline inside the worker; longer delays move to delayed timer scheduling while retaining their reserved capacity slot. |
| `WebhookDispatcher:MaxRateLimitDelayMinutes` | `int` | `65` | 1..180 minutes | Upper clamp applied to parsed rate-limit Reset / Retry-After delays before rescheduling. |
| `WebhookDispatcher:MaxInboxBytes` | `long` | `67108864` | 65536..1073741824 bytes | Maximum cumulative disk space permitted for pending durable webhook inbox files under BotState:StateDirectory/webhook-inbox. |
| `WebhookDispatcher:ShutdownTimeoutSeconds` | `int` | `45` | 1..300 seconds | Host shutdown grace timeout allocated for draining active webhook workers cleanly before persisted unfinished deliveries are left on disk for startup replay. |
| `WebhookDispatcher:MaxReplayAgeHours` | `int` | `72` | 0..720 hours | Maximum age in hours for persisted durable webhook inbox entries to be replayed at startup before being quarantined as stale. |
<!-- docs:end options-reference -->
