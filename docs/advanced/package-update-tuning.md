# Package Update Tuning & Candidate Sources

Tune concurrency, cooldown windows, failure caps, rate-limit floors, and upstream pollers (Lookout and crates.io) for automated package updates.

## When to change these settings

- You want to allow or restrict cross-major-version bumps (`AllowCrossMajorVersion`) or patched specs (`SkipPackagesWithPatches`).
- You need to adjust PR throughput (`MaxCandidatesPerSweep`, `MaxConcurrentPullRequests`, `RequestThrottleMilliseconds`).
- You want to customize failure cooldowns (`MaxConsecutiveFailures`, `GiveUpIssueCooldownDays`) or upstream poller endpoints.

## Full PackageUpdate options

<!-- docs:begin configuration-full:PackageUpdate -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `PackageUpdate:Enabled` | `bool` | `false` | — | Master toggle for the automated upstream package update background worker. |
| `PackageUpdate:DryRun` | `bool` | `true` | — | Safety dry-run switch for package updates. |
| `PackageUpdate:TargetRepository` | `string` | `"openRuyi-Project/openRuyi"` | — | Target repository managed by automated package update sweeps. Empty/zero: empty or non-"owner/repo" values fail startup validation. |
| `PackageUpdate:BotLogin` | `string` | `"aqua-rium"` | — | Fallback GitHub login used only in BotPat mode when live IBotIdentityProvider lookup fails. Empty/zero: allowed at startup; ownership and bot-triage checks fail closed if live identity resolution also fails. |
| `PackageUpdate:BotPat` | `string` | `""` | — | Optional Personal Access Token switching all GitHub API calls globally to that PAT user identity. Empty/zero: uses the GitHub App installation token instead (ConversationGuard:ArchiveEnabled=true is disallowed). |
| `PackageUpdate:BranchPrefix` | `string` | `"autoupdate/"` | — | Branch name prefix applied to automated package update branches. Empty/zero: falls back to "autoupdate/". |
| `PackageUpdate:CheckIntervalHours` | `int` | `12` | 1..8760 hours | Interval between automated package update sweeps. |
| `PackageUpdate:Lookout:Enabled` | `bool` | `true` | — | Enables or disables the Lookout candidate source. |
| `PackageUpdate:Lookout:BaseUrl` | `string` | `"https://lookout.openruyi.cn"` | — | Base URL of the Lookout release index service. Empty/zero: Lookout queries cannot run. |
| `PackageUpdate:Lookout:StaleThresholdHours` | `int` | `48` | 1..8760 hours | Maximum age before Lookout candidate observations are treated as stale. |
| `PackageUpdate:Lookout:FirstSeenStatePath` | `string` | `""` | — | Optional local file path for persisting Lookout first-observed timestamps across restarts. Empty/zero: defaults to lookout-first-seen.json under BotState:StateDirectory (/state or local app data directory). |
| `PackageUpdate:RustCratePoller:Enabled` | `bool` | `true` | — | Enables or disables the crates.io candidate poller. |
| `PackageUpdate:RustCratePoller:IndexBaseUrl` | `string` | `"https://index.crates.io"` | — | Base URL of the crates.io sparse index. Empty/zero: crates.io queries cannot run. |
| `PackageUpdate:RustCratePoller:MaxCratesPerSweep` | `int` | `60` | >= 1 crates | Maximum crates queried per sweep slice. |
| `PackageUpdate:RustCratePoller:RequestDelayMilliseconds` | `int` | `300` | >= 0 milliseconds | Delay inserted between crates.io sparse index HTTP requests. Empty/zero: 0 disables request throttling. |
| `PackageUpdate:Obs:BaseUrl` | `string` | `"https://build.openruyi.cn"` | — | Base URL of the Open Build Service (OBS) instance for post-merge verification. Empty/zero: OBS verification is disabled. |
| `PackageUpdate:Obs:Project` | `string` | `"openruyi"` | — | OBS project name containing the monitored packages. Empty/zero: invalid when OBS verification is enabled. |
| `PackageUpdate:Obs:TargetRepository` | `string` | `"riscv64"` | — | OBS repository name (not an architecture). Empty/zero: empty string matches any repository in _result and uses the matched value for freshness checks; if still empty, freshness returns null (treated as unverified). |
| `PackageUpdate:Obs:TargetArch` | `string` | `"riscv64"` | — | Target OBS build architecture filter. Empty/zero: empty string matches any architecture in _result and uses the matched value for freshness checks; if still empty, freshness returns null (treated as unverified). |
| `PackageUpdate:Obs:RequireObsSuccessAfterMerge` | `bool` | `false` | — | Controls whether OBS post-merge failures apply Auto-Update: Blocked. |
| `PackageUpdate:AllowCrossMajorVersion` | `bool` | `false` | — | Controls whether automated updates may cross a major version boundary. |
| `PackageUpdate:SkipPackagesWithPatches` | `bool` | `true` | — | Controls handling of packages carrying downstream Patch directives. |
| `PackageUpdate:MaxCandidatesPerSweep` | `int` | `5` | >= 1 candidates | Maximum candidate updates evaluated per sweep cycle. |
| `PackageUpdate:MaxConcurrentPullRequests` | `int` | `5` | >= 1 pull requests | Maximum open automated update pull requests allowed concurrently (security advisories may use up to +5 additional slots). |
| `PackageUpdate:FailedPrTtlDays` | `int` | `7` | 1..363 days | Days an inactive failed PR stays open before auto-closure and lookback age for merged-branch reclamation (values outside 1..363 fail startup validation). |
| `PackageUpdate:CooldownHours` | `int` | `72` | 0..8760 hours | Minimum stabilization age an upstream release must reach before PR submission (security advisories bypass this delay). Empty/zero: 0 disables the stabilization window so candidates are submitted immediately. |
| `PackageUpdate:MaxConsecutiveFailures` | `int` | `3` | >= 1 failures | Consecutive failure threshold before giving up on a package and entering cooldown. |
| `PackageUpdate:IssueOnGivingUp` | `bool` | `true` | — | Whether to file a tracking issue when a package reaches MaxConsecutiveFailures. |
| `PackageUpdate:GiveUpIssueCooldownDays` | `int` | `30` | 1..3650 days | Shared recovery horizon controlling CI give-up cooldown, failure decay, and fallback OBS cooldown (values outside 1..3650 fail startup validation). |
| `PackageUpdate:GiveUpIssueLabel` | `string` | `"Status: stale-exempt"` | — | Label applied to tracking issues filed after repeated update failures. Empty/zero: falls back to Status: stale-exempt. |
| `PackageUpdate:MinRateLimitRemaining` | `int` | `500` | >= 0 API requests remaining | Minimum remaining core GitHub API quota required to continue candidate sweeps. Empty/zero: 0 disables the API quota floor check. |
| `PackageUpdate:RequestThrottleMilliseconds` | `int` | `2000` | >= 0 milliseconds | Throttle delay inserted after publishing each update pull request to avoid secondary rate limits. Empty/zero: 0 disables inter-PR throttling. |
| `PackageUpdate:MaxArchiveBytes` | `long` | `104857600` | >= 0 bytes | Max compressed tarball bytes accepted before falling back to Git Tree API (decompressed .spec entries stay capped at 4 MiB / 256 MiB). Empty/zero: 0 disables the compressed archive cap and streams any compressed archive size. |
| `PackageUpdate:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended to automated package update PR comments (stepped-aside warnings and failed-PR TTL closures) and OBS blocked tracking issue bodies (before the hidden package marker). Empty/zero: no documentation links are appended to package update PR comments. |
<!-- docs:end configuration-full:PackageUpdate -->

## Lookout poller options

<!-- docs:begin configuration-full:PackageUpdate:Lookout -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `PackageUpdate:Lookout:Enabled` | `bool` | `true` | — | Enables or disables the Lookout candidate source. |
| `PackageUpdate:Lookout:BaseUrl` | `string` | `"https://lookout.openruyi.cn"` | — | Base URL of the Lookout release index service. Empty/zero: Lookout queries cannot run. |
| `PackageUpdate:Lookout:StaleThresholdHours` | `int` | `48` | 1..8760 hours | Maximum age before Lookout candidate observations are treated as stale. |
| `PackageUpdate:Lookout:FirstSeenStatePath` | `string` | `""` | — | Optional local file path for persisting Lookout first-observed timestamps across restarts. Empty/zero: defaults to lookout-first-seen.json under BotState:StateDirectory (/state or local app data directory). |
<!-- docs:end configuration-full:PackageUpdate:Lookout -->

## Rust crates.io poller options

<!-- docs:begin configuration-full:PackageUpdate:RustCratePoller -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `PackageUpdate:RustCratePoller:Enabled` | `bool` | `true` | — | Enables or disables the crates.io candidate poller. |
| `PackageUpdate:RustCratePoller:IndexBaseUrl` | `string` | `"https://index.crates.io"` | — | Base URL of the crates.io sparse index. Empty/zero: crates.io queries cannot run. |
| `PackageUpdate:RustCratePoller:MaxCratesPerSweep` | `int` | `60` | >= 1 crates | Maximum crates queried per sweep slice. |
| `PackageUpdate:RustCratePoller:RequestDelayMilliseconds` | `int` | `300` | >= 0 milliseconds | Delay inserted between crates.io sparse index HTTP requests. Empty/zero: 0 disables request throttling. |
<!-- docs:end configuration-full:PackageUpdate:RustCratePoller -->

## Related pages

- [Package Updates](../modules/package-update.md)
- [OBS Verification](obs-verification.md)
- [Package Updates Internals](../internals/package-update.md)
