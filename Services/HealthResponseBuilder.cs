using abaci_bot.Options;
using Microsoft.AspNetCore.Http;

namespace abaci_bot.Services;

/// <summary>
/// Builds the <c>/health</c> response payload, separating minimal liveness + immutable build identity
/// from optional diagnostic details (<c>?verbose=true</c>).
/// </summary>
public static class HealthResponseBuilder
{
    public static bool IsDegraded(WebhookDispatcherHealthSnapshot? dispatcherHealth) =>
        dispatcherHealth is { ConfiguredWorkers: > 0, AliveWorkers: 0 };

    public static IResult BuildHttpResult(
        bool verbose,
        RuntimeHealthState runtimeHealth,
        PackageUpdateOptions packageUpdate,
        CveActiveWatchOptions cveActiveWatch,
        MilestoneSyncOptions milestoneSync,
        StaleLifecycleOptions staleLifecycle,
        ConversationGuardOptions conversationGuard,
        AbiComplianceOptions abiCompliance,
        RebuildImpactOptions rebuildImpact,
        SpdxComplianceOptions spdxCompliance,
        CveSecurityOptions cveSecurity,
        WipDraftOptions? wipDraft = null,
        WebhookDispatcherHealthSnapshot? dispatcherHealth = null)
    {
        var payload = Build(
            verbose,
            runtimeHealth,
            packageUpdate,
            cveActiveWatch,
            milestoneSync,
            staleLifecycle,
            conversationGuard,
            abiCompliance,
            rebuildImpact,
            spdxCompliance,
            cveSecurity,
            wipDraft,
            dispatcherHealth);

        return IsDegraded(dispatcherHealth)
            ? Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable)
            : Results.Ok(payload);
    }

    public static object Build(
        bool verbose,
        RuntimeHealthState runtimeHealth,
        PackageUpdateOptions packageUpdate,
        CveActiveWatchOptions cveActiveWatch,
        MilestoneSyncOptions milestoneSync,
        StaleLifecycleOptions staleLifecycle,
        ConversationGuardOptions conversationGuard,
        AbiComplianceOptions abiCompliance,
        RebuildImpactOptions rebuildImpact,
        SpdxComplianceOptions spdxCompliance,
        CveSecurityOptions cveSecurity,
        WipDraftOptions? wipDraft = null,
        WebhookDispatcherHealthSnapshot? dispatcherHealth = null)
    {
        var effectiveWipDraft = wipDraft ?? new WipDraftOptions();
        var now = runtimeHealth.GetUtcNow();
        var status = IsDegraded(dispatcherHealth)
            ? "degraded"
            : "healthy";
        if (!verbose)
        {
            return new
            {
                status,
                timestamp = now.UtcDateTime,
                version = BuildIdentity.Version,
                commit = BuildIdentity.Commit,
                imageDigest = BuildIdentity.ImageDigest,
                buildTime = BuildIdentity.BuildTime,
                deployment = BuildIdentity.Deployment
            };
        }

        var (lastError, lastErrorAt) = runtimeHealth.GetLastError();
        return new
        {
            status,
            timestamp = now.UtcDateTime,
            version = BuildIdentity.Version,
            commit = BuildIdentity.Commit,
            imageDigest = BuildIdentity.ImageDigest,
            buildTime = BuildIdentity.BuildTime,
            deployment = BuildIdentity.Deployment,
            startedAt = runtimeHealth.StartedAtUtc,
            uptimeSeconds = runtimeHealth.GetUptimeSeconds(),
            capabilities = new
            {
                abiEngine = AbiEngineProbe.ActiveEngineTier,
                conversationGuardPermission = runtimeHealth.GetCapabilityStatus("conversationGuardPermission"),
                packageUpdatePermission = runtimeHealth.GetCapabilityStatus("packageUpdatePermission")
            },
            modules = new
            {
                packageUpdate = new { enabled = packageUpdate.Enabled, dryRun = packageUpdate.DryRun },
                cveActiveWatch = new { enabled = cveActiveWatch.Enabled, dryRun = cveActiveWatch.DryRun },
                milestoneSync = new { enabled = milestoneSync.Enabled, dryRun = milestoneSync.DryRun },
                staleLifecycle = new { enabled = staleLifecycle.Enabled, dryRun = staleLifecycle.DryRun },
                conversationGuard = new { enabled = conversationGuard.Enabled, dryRun = conversationGuard.DryRun, archiveEnabled = conversationGuard.ArchiveEnabled },
                abiCompliance = new { enabled = abiCompliance.Enabled, allowManagedFallback = abiCompliance.AllowManagedFallback },
                rebuildImpact = new { enabled = rebuildImpact.Enabled },
                spdxCompliance = new { enabled = spdxCompliance.Enabled },
                vulnerability = new { enabled = cveSecurity.Enabled },
                wipDraft = new { enabled = effectiveWipDraft.Enabled, dryRun = effectiveWipDraft.DryRun }
            },
            dispatcher = dispatcherHealth == null
                ? null
                : new
                {
                    capacity = dispatcherHealth.Capacity,
                    reservedSlots = dispatcherHealth.ReservedSlots,
                    queuedCount = dispatcherHealth.QueuedCount,
                    activeCount = dispatcherHealth.ActiveCount,
                    delayedRetryCount = dispatcherHealth.DelayedRetryCount,
                    configuredWorkers = dispatcherHealth.ConfiguredWorkers,
                    aliveWorkers = dispatcherHealth.AliveWorkers,
                    lastCompletedAtUtc = dispatcherHealth.LastCompletedAtUtc,
                    inboxPendingCount = dispatcherHealth.InboxPendingCount,
                    inboxPendingBytes = dispatcherHealth.InboxPendingBytes,
                    inboxQuarantinedCount = dispatcherHealth.InboxQuarantinedCount
                },
            runtime = new
            {
                lastError,
                lastErrorAt
            },
            sources = runtimeHealth.GetSourceHealth()
        };
    }
}
