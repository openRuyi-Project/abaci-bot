# Troubleshoot common issues

Diagnose and resolve common startup, webhook, permission, and moderation issues in `abaci-bot`.

## ABI engine startup aborted

**Symptom**: Startup aborts with `ABI compliance engine: native tool 'abipkgdiff' is unavailable or lacks RPM support`.

**Cause**: `AbiEngineProbe` could not run `abipkgdiff` with RPM support, and managed fallback is
not explicitly allowed.

**Solution**:
1. On production hosts, run the official Fedora 45 container image or install `libabigail`, `rpm`,
   and `cpio` on the host.
2. In development or non-Linux environments where symbol-only diffing is acceptable, set
   `AbiCompliance:StrictEngine` to `false` and enable `AbiCompliance:AllowManagedFallback` (or set
   `ABACI_ALLOW_MANAGED_FALLBACK=1`).

**For more information**: See [ABI engine tiers and fallback gate](../concepts/safety.md#abi-engine-tiers-and-fallback-gate).

## Unprovisioned GitHub label fails pipeline write

**Symptom**: Webhook processing logs a `422 Unprocessable Entity` or missing-label error and stops
applying labels for that pull request.

**Cause**: GitHub does not create missing labels automatically when `abaci-bot` tags a pull request.

**Solution**:
1. Run the `gh label create` commands in
   [Labels and mutex rules](../concepts/labels.md#provision-labels-with-github-cli) against the
   target repository.
2. Redeliver the failed webhook from **GitHub App Settings > Advanced > Recent Deliveries**.

**For more information**: See [Labels and mutex rules](../concepts/labels.md).

## Webhook signature rejected or events dropped

**Symptom**: GitHub delivery history shows HTTP `401`, HTTP `503`, or duplicate deliveries appear
skipped.

**Cause**:
- HTTP `401`: `GitHubApp:WebhookSecret` does not match the secret configured in the GitHub App.
- HTTP `503`: The durable webhook inbox (`webhook-inbox/`) reached its disk or entry-count limit.
- Skipped delivery: The same `X-GitHub-Delivery` UUID arrived within the 10-minute deduplication
  window.

**Solution**:
1. For `401`, verify `GitHubApp:WebhookSecret` matches the GitHub App settings and restart the
   service.
2. For `503`, inspect `dispatcher.inboxPendingCount` and `dispatcher.inboxQuarantinedCount` in
   `GET /health?verbose=true`, verify write permissions on `BotState:StateDirectory` (`uid 1654`),
   and check logs for upstream GitHub API errors.

**For more information**: See [Monitor the bot](monitor.md).

## Package update blocked by OBS verification

**Symptom**: `abaci-bot` opens an `Auto-Update: Blocked` issue or stops opening updates for a
package.

**Cause**: Repeated CI failures or a post-merge OBS build failure triggered the cooldown gate in
`ObsPostMergeVerifier` or `PackageUpdateService`.

**Solution**:
1. Fix the packaging or build error in the repository and verify the OBS build succeeds.
2. Close the tracking issue (or run `@<bot> unignore <package>` if the package was ignored).

**For more information**: See [Modules reference](../reference/modules.md).

## Unarchive a pull request

**Symptom**: A pull request was archived with `@<bot> archive` (or `@<bot> archive confirm`) and
needs to be restored.

**Cause**: GitHub's UI does not expose an **Unarchive pull request** button for archived threads.

**Solution**: Run a GraphQL mutation with `gh api graphql` using the pull request's node ID:

```bash
PR_ID=$(gh pr view <pr-number> --repo <owner>/<repo> --json id -q .id)
gh api graphql -f query='mutation($id: ID!) { unarchivePullRequest(input: { pullRequestId: $id }) { pullRequest { id } } }' -f id="$PR_ID"
```

**For more information**: See [Mention command confirmation](../concepts/safety.md#mention-command-confirmation).

## Stale sweep or CVE watch skipped

**Symptom**: `GET /health?verbose=true` shows a source in `degraded` or `failed` status, or a
scheduled sweep produces no updates.

**Cause**: Primary or secondary GitHub rate limits were approached, an upstream API (Lookout,
OSV.dev, or NVD) returned errors, or the service is still in `DryRun: true`.

**Solution**:
1. Check `modules` and `sources` in `GET /health?verbose=true` to confirm `enabled: true` and
   `dryRun: false`.
2. Configure `CveSecurity:NvdApiKey` if NVD requests are throttled.
3. Wait for the next scheduled interval; `abaci-bot` preserves `lastSuccessAt` and retries
   automatically.

**For more information**: See [Configure the bot](configure.md).
