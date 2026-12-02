# Stale Lifecycle Service

Runs background evaluation sweeps across monitored repositories to mark and automatically close abandoned issues and pull requests.

---

## 1. Purpose and Trigger Events

Prevents issue trackers and PR queues from accumulating inactive or abandoned items. Operates as an independent scheduled background daemon (`IHostedService`), paired with the `StaleUnstaleModule` webhook handler (Priority: 12), which uses `BotDetectionOptions`, `IBotIdentityProvider` (live App/PAT identity), and `PackageUpdate:BotLogin` (fallback when live identity is absent) to exclude bot activity when automatically un-staling active PRs.

### Trigger Mechanism
- Periodic timer configured by `CheckIntervalHours` (default: every 24 hours).
- Does not rely on incoming webhook events.

---

## 2. Evaluation Logic and Workflow

```mermaid
flowchart TD
    Start["Scheduled Sweep Timer"] --> Scan["Scan Monitored Repositories"]
    Scan --> CheckItem["Evaluate Issue / PR"]
    CheckItem --> Exempt{"Has ExemptLabels OR Updated recently?"}
    Exempt -- Yes --> Skip["Skip Item"]
    Exempt -- No --> StaleCheck{"Already marked Status: Stale?"}
    StaleCheck -- No --> Inactive{"Inactive for >= StaleDays?"}
    Inactive -- Yes --> MarkStale["Add Status: Stale<br>Post Stale Comment"]
    Inactive -- No --> Skip
    StaleCheck -- Yes --> Grace{"Inactive for >= CloseDays after Stale?"}
    Grace -- Yes --> CloseItem["Close Item<br>Post Close Comment"]
    Grace -- No --> Skip
```

---

## 3. Managed Labels and Mutex Group

- `Status: Stale`: Applied to inactive items after `StaleDays`. When applied via `LabelMutexEngine` (Group 7: Attention Freshness State), any mutually exclusive `Status: New` label on the item is automatically scheduled for removal while leaving `Status: stale-exempt` untouched.
- `Status: stale-exempt`: Protection label (orthogonal to Group 7). Any item carrying this label (or other labels in `ExemptLabels`) is skipped during evaluation sweeps.

---

## 4. Configuration Options

<!-- docs:begin configuration-full:StaleLifecycle -->
| Option | Type | Default | Range / Allowed | Description |
|---|---|---|---|---|
| `StaleLifecycle:Enabled` | `bool` | `false` | — | Master toggle for the background stale management worker. |
| `StaleLifecycle:DryRun` | `bool` | `true` | — | Safety dry-run switch preventing live GitHub writes. |
| `StaleLifecycle:MonitoredRepositories` | `string[]` | `[]` | — | Repositories monitored for stale lifecycle sweeps. Empty/zero: no repository is scanned, so the worker is effectively idle. |
| `StaleLifecycle:ExcludedRepositories` | `string[]` | `[]` | — | Repositories explicitly excluded from stale management (takes precedence over MonitoredRepositories). Empty/zero: nothing is excluded; entries here win over MonitoredRepositories. |
| `StaleLifecycle:StaleDays` | `int` | `30` | 1..3650 days | Inactive days before an issue or PR is marked with Status: Stale (also used in dry-run candidate previews). Empty/zero: values outside 1..3650 are rejected by startup validation. |
| `StaleLifecycle:CloseDays` | `int` | `7` | 1..3650 days | Grace period in days after Status: Stale before automatic closure (anchored by the stale comment). Empty/zero: values outside 1..3650 are rejected by startup validation. |
| `StaleLifecycle:ExemptLabels` | `string[]` | `["Status: stale-exempt","Workflow: Blocked","Security","Epic"]` | — | Labels that exempt an issue or PR from stale marking and closure. Empty/zero: no label protects an item from stale processing. |
| `StaleLifecycle:StaleCommentTemplate` | `string` | `"This issue or pull request has been automatically marked as stale because it has not had recent activity within the last {StaleDays} days. It will be closed in {CloseDays} days if no further activity occurs. If this is still relevant, please comment or push a commit to keep it active. Thank you for your contributions!"` | — | Comment template posted when an issue or PR is marked with Status: Stale. Empty/zero: the built-in default stale notification message is posted. |
| `StaleLifecycle:CloseCommentTemplate` | `string` | `"This issue or pull request was closed because it has been stalled for over {CloseDays} days with no activity after being marked as stale. Feel free to reopen it or file a new one if you would like to continue the work."` | — | Comment template posted when a stale issue or PR is automatically closed. Empty/zero: the built-in default close notification message is posted. |
| `StaleLifecycle:CheckIntervalHours` | `int` | `24` | 1..8760 hours | Execution interval controlling how often an enabled worker starts a new sweep. Empty/zero: values outside 1..8760 are rejected by startup validation. |
| `StaleLifecycle:RequestThrottleMilliseconds` | `int` | `500` | >= 0 milliseconds | Delay inserted between individual GitHub API candidate operations to prevent burst throttling. Empty/zero: 0 means no delay between GitHub API calls. |
| `StaleLifecycle:MinRateLimitRemaining` | `int` | `100` | >= 0 API requests remaining | Minimum remaining GitHub API quota required before starting a stale sweep. Empty/zero: 0 disables the quota gate so sweeps start regardless of remaining quota. |
| `StaleLifecycle:DocumentationLinks` | `object[]` | `[]` | — | Module-specific documentation links appended to stale warning and auto-close comments. Empty/zero: no documentation links are appended to stale lifecycle comments. |
<!-- docs:end configuration-full:StaleLifecycle -->

---

## 5. Failure Handling and Fallback Semantics

- **Primary Quota Backoff & Secondary Rate Limit Handling**: Before scanning each repository, if Core or Search remaining quota is below watermark, `StaleLifecycleService` waits until GitHub's `reset` timestamp plus a 1-second skew buffer (up to a 30-minute `MaxResetWaitThreshold`; if `serverDelay > 30 minutes`, the service aborts the repository sweep immediately rather than waiting; if GitHub omits the reset timestamp, it falls back to the 60-second `RetryDelay`, max 3 retries). If GitHub returns HTTP 403 secondary/abuse rate limit exceptions or HTTP 429 during a sweep, the service aborts the current sweep immediately and logs the server `Retry-After` (or 60 s minimum).
- **Mutex-Safe Stale & Auto-Close Label Reconciliation**: When applying `Status: Stale` on an item carrying conflicting Group 7 labels (such as `Status: New`), `StaleLifecycleService` removes all conflicting labels computed by `LabelMutexEngine` before adding `Status: Stale` (with a 1-pass state-refresh recovery attempt if a write fails mid-flight), preventing `Status: New` and `Status: Stale` from ever coexisting on the same item. Before auto-closing, it removes pre-existing conflicting Group 7 labels while **preserving `Status: Stale`**; `NotFoundException` (404) is treated as idempotent success, while any other removal failure defers `CloseIssueAsync` so an issue never closes with conflicting labels still attached.
- **Fail-Safe Dry Run**: Starts in `DryRun = true` and `Enabled = false` by default to prevent unintended bulk mutations upon initial deployment.

---

## 6. Minimal Configuration Example

```json
{
  "StaleLifecycle": {
    "Enabled": true,
    "DryRun": false,
    "MonitoredRepositories": [ "openRuyi-Project/openRuyi" ],
    "StaleDays": 30,
    "CloseDays": 7,
    "ExemptLabels": [ "Status: stale-exempt", "Workflow: Blocked" ]
  }
}
```

---

## 7. Relevant Test Suites

- `tests/abaci-bot.Tests/StaleLifecycleServiceTests.cs`
