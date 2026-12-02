using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using abaci_bot.Contexts;
using abaci_bot.Services;
using Microsoft.Extensions.Logging;
using Octokit;

namespace abaci_bot.Pipelines;

/// <summary>
/// Orchestrates the execution of registered <see cref="IPullRequestModule"/> instances.
/// Orders modules by priority, applies a fail-fast error policy, and performs best-effort
/// write-back with automated partial-write recovery to reconcile state drift on GitHub.
/// </summary>
public class PullRequestPipeline
{
    private readonly IReadOnlyList<IPullRequestModule> _modules;
    private readonly LabelMutexEngine _mutexEngine;
    private readonly IGitHubService _gitHubService;
    private readonly IGovernanceCommentFormatter _formatter;
    private readonly ILocaleResolver? _localeResolver;
    private readonly IBotIdentityProvider? _botIdentity;
    private readonly ILogger<PullRequestPipeline>? _logger;
    private readonly RuntimeHealthState? _runtimeHealth;
    private readonly TimeSpan _recoveryTimeout;
    private readonly TimeSpan _milestoneTimeout;
    private readonly Func<TimeSpan, CancellationToken, Task> _commentRetryDelayAsync;
    private readonly TimeProvider _timeProvider;
    private readonly IEphemeralCommentGateway? _commentGateway;
    private const int MaxUnflushedCommentEntries = 1024;
    private static readonly TimeSpan UnflushedCommentTtl = TimeSpan.FromHours(3);
    private readonly object _unflushedCommentsLock = new();
    private readonly Dictionary<string, (string? HeadSha, IReadOnlyList<PendingCommentSection> Comments, DateTimeOffset ExpiresAtUtc)> _unflushedCommentsByPr =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Default timeout budget allocated for automated partial write recovery reconciliation.
    /// An independent cancellation source is used so that caller cancellation does not prevent
    /// restoring consistent label state on the remote repository.
    /// </summary>
    public static readonly TimeSpan DefaultRecoveryTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultMilestoneTimeout = TimeSpan.FromSeconds(10);

    public PullRequestPipeline(
        IEnumerable<IPullRequestModule> modules,
        LabelMutexEngine mutexEngine,
        IGitHubService gitHubService,
        ILogger<PullRequestPipeline>? logger = null,
        TimeSpan? recoveryTimeout = null,
        IGovernanceCommentFormatter? formatter = null,
        ILocaleResolver? localeResolver = null,
        Func<TimeSpan, CancellationToken, Task>? commentRetryDelayAsync = null,
        RuntimeHealthState? runtimeHealth = null,
        IBotIdentityProvider? botIdentity = null,
        TimeProvider? timeProvider = null,
        IEphemeralCommentGateway? commentGateway = null,
        TimeSpan? milestoneTimeout = null)
    {
        _modules = modules.OrderBy(m => m.Priority).ToList();
        _mutexEngine = mutexEngine;
        _gitHubService = gitHubService;
        _logger = logger;
        _runtimeHealth = runtimeHealth;
        _recoveryTimeout = recoveryTimeout ?? DefaultRecoveryTimeout;
        _milestoneTimeout = milestoneTimeout is { Ticks: > 0 } && milestoneTimeout.Value <= TimeSpan.FromMilliseconds(int.MaxValue)
            ? milestoneTimeout.Value
            : DefaultMilestoneTimeout;
        _formatter = formatter ?? new GovernanceCommentFormatter();
        _localeResolver = localeResolver;
        _botIdentity = botIdentity ?? gitHubService as IBotIdentityProvider;
        _commentRetryDelayAsync = commentRetryDelayAsync ?? Task.Delay;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _commentGateway = commentGateway ?? gitHubService as IEphemeralCommentGateway;
    }

    /// <summary>
    /// Registered modules in priority-sorted execution order.
    /// </summary>
    public IReadOnlyList<IPullRequestModule> Modules => _modules;

    /// <summary>
    /// Evaluates whether at least one registered module can process the given context.
    /// </summary>
    public bool HasEligibleModule(PullRequestContext context) =>
        _modules.Any(m => m.ShouldProcess(context));

    /// <summary>
    /// Executes the pipeline sequentially across all active modules and synchronizes label changes.
    /// In case of partial write failures, attempts automated recovery by fetching fresh remote state and retrying.
    /// </summary>
    public async Task ExecuteAsync(PullRequestContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Refresh PR state and labels after lock acquisition to ensure workflow decisions
        // and diff calculations evaluate against fresh remote state rather than stale payloads.
        // Perform at most 2 quick inline attempts on transient errors; if still failing, propagate
        // so WebhookDispatcher retries with backoff and releases the delivery claim if exhausted.
        const int maxRefreshAttempts = 2;
        RefreshResult refreshResult = default;
        for (var attempt = 0; attempt < maxRefreshAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            refreshResult = await context.RefreshAsync(cancellationToken);
            if (refreshResult.IsRefreshed || refreshResult.Outcome != RefreshOutcome.TransientFailure)
            {
                break;
            }

            if (attempt < maxRefreshAttempts - 1)
            {
                var delay = TimeSpan.FromMilliseconds(50 * (attempt + 1) + Random.Shared.Next(10, 30));
                _logger?.LogWarning(refreshResult.Error,
                    "Transient error refreshing remote PR {Owner}/{Repo}#{PrNumber} on attempt {Attempt}/{MaxAttempts}; retrying in {DelayMs}ms...",
                    context.Owner, context.Repo, context.PrNumber, attempt + 1, maxRefreshAttempts, delay.TotalMilliseconds);
                await Task.Delay(delay, cancellationToken);
            }
        }

        if (!refreshResult.IsRefreshed)
        {
            switch (refreshResult.Outcome)
            {
                case RefreshOutcome.Gone:
                    _logger?.LogWarning(refreshResult.Error,
                        "Post-lock refresh found pull request {Owner}/{Repo}#{PrNumber} missing (404 Gone); aborting label mutation without retry.",
                        context.Owner, context.Repo, context.PrNumber);
                    return;

                case RefreshOutcome.NonRetriableFailure:
                case RefreshOutcome.InvalidState:
                    _logger?.LogError(refreshResult.Error,
                        "Post-lock refresh failed for {Owner}/{Repo}#{PrNumber} with non-retriable outcome {Outcome}; aborting label mutation without retry.",
                        context.Owner, context.Repo, context.PrNumber, refreshResult.Outcome);
                    _runtimeHealth?.RecordError(
                        nameof(PullRequestPipeline),
                        refreshResult.Error,
                        $"Post-lock refresh failed ({refreshResult.Outcome}) for {context.Owner}/{context.Repo}#{context.PrNumber}");
                    throw new NonRetriablePipelineException(
                        $"Post-lock refresh failed ({refreshResult.Outcome}) for {context.Owner}/{context.Repo}#{context.PrNumber}.",
                        refreshResult.Error);

                default:
                    _logger?.LogError(refreshResult.Error,
                        "Post-lock refresh failed transiently for {Owner}/{Repo}#{PrNumber} after {Attempts} inline attempts; surfacing failure for dispatcher retry.",
                        context.Owner, context.Repo, context.PrNumber, maxRefreshAttempts);
                    _runtimeHealth?.RecordError(
                        nameof(PullRequestPipeline),
                        refreshResult.Error,
                        $"Post-lock transient refresh failure for {context.Owner}/{context.Repo}#{context.PrNumber}");
                    if (refreshResult.Error != null)
                    {
                        ExceptionDispatchInfo.Capture(refreshResult.Error).Throw();
                    }

                    throw new InvalidOperationException(
                        $"Post-lock refresh failed transiently for {context.Owner}/{context.Repo}#{context.PrNumber}.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (_localeResolver != null)
        {
            context.PreferredLocale ??= _localeResolver.ResolveForReply(
                context.Owner,
                context.Repo,
                context.AuthorLogin ?? context.SenderLogin);
        }

        // Evaluate module eligibility against refreshed authoritative remote state
        if (!HasEligibleModule(context))
        {
            _logger?.LogDebug("No eligible governance modules to process {Owner}/{Repo}#{PrNumber} after post-lock refresh.",
                context.Owner, context.Repo, context.PrNumber);
            return;
        }

        foreach (var module in _modules)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!module.ShouldProcess(context))
                continue;

            _logger?.LogDebug("Executing governance module {ModuleName} (Priority: {Priority}) on {Owner}/{Repo}#{PrNumber}",
                module.ModuleName, module.Priority, context.Owner, context.Repo, context.PrNumber);

            try
            {
                // Fail-fast policy: unhandled exceptions abort the pipeline immediately,
                // preventing partial or corrupted label state from being pushed to GitHub.
                await module.ProcessAsync(context, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Governance module {ModuleName} threw an unhandled exception while processing {Owner}/{Repo}#{PrNumber}. Aborting pipeline fail-fast.",
                    module.ModuleName, context.Owner, context.Repo, context.PrNumber);
                throw;
            }
        }

        var diff = _mutexEngine.ComputeDiff(context.ExistingLabels, context.LabelsToAdd, context.LabelsToRemove);
        var tracker = new WriteTracker();

        // Keep automated label recovery scoped strictly to ApplyDiffAsync so milestone assignment and
        // comment/notice delivery execute once afterward without entering label recovery or requiring catch filters.
        try
        {
            await ApplyDiffAsync(context, diff, tracker, cancellationToken);
        }
        catch (Exception ex)
        {
            // If cancellation is requested before any write attempt was sent to GitHub,
            // fail-fast without attempting recovery because remote state has not been touched.
            if ((ex is OperationCanceledException || cancellationToken.IsCancellationRequested) && tracker.AttemptedWrites == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }

            _logger?.LogWarning(ex,
                "Partial label write failure or cancellation on pull request {Owner}/{Repo}#{PrNumber} after {Attempted} attempted ({Completed} completed) writes. Commencing automated recovery.",
                context.Owner, context.Repo, context.PrNumber, tracker.AttemptedWrites, tracker.CompletedWrites);

            // Recovery plan for partial writes or API failures:
            // Fetch fresh labels from GitHub, recalculate diff, and retry the remaining operations.
            // If cancellation arrived after a write succeeded, we use a bounded recovery token to reconcile
            // the partial update on GitHub so competing/mutex labels are not left in an inconsistent state.
            var recoverySucceeded = false;
            WriteTracker? recoveryTracker = null;
            Exception? recoveryFailure = null;

            try
            {
                using var recoveryCts = new CancellationTokenSource(_recoveryTimeout);
                var recoveryToken = recoveryCts.Token;

                var freshPr = await _gitHubService.GetPullRequestAsync(context.Owner, context.Repo, context.PrNumber, recoveryToken);
                if (freshPr?.Labels == null)
                {
                    throw new InvalidOperationException(
                        $"Automated recovery failed: unable to fetch authoritative remote pull request state or labels for {context.Owner}/{context.Repo}#{context.PrNumber}.");
                }

                var freshLabels = freshPr.Labels.Select(l => l.Name);
                var recoveryDiff = _mutexEngine.ComputeDiff(freshLabels, context.LabelsToAdd, context.LabelsToRemove);

                recoveryTracker = new WriteTracker();
                await ApplyDiffAsync(context, recoveryDiff, recoveryTracker, recoveryToken);
                recoverySucceeded = true;
            }
            catch (Exception recEx)
            {
                recoveryFailure = recEx;
            }

            if (recoverySucceeded)
            {
                if (ex is OperationCanceledException || cancellationToken.IsCancellationRequested)
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        _logger?.LogWarning(
                            "Transport timeout during label write after {AttemptedWrites} attempted writes (recovery applied {RecoveryWrites} writes) for pull request {Owner}/{Repo}#{PrNumber}; automated recovery successfully reconciled state. Re-throwing for delivery retry.",
                            tracker.AttemptedWrites, recoveryTracker?.CompletedWrites ?? 0, context.Owner, context.Repo, context.PrNumber);
                    }
                    else
                    {
                        _logger?.LogWarning(
                            "Pipeline cancelled after {AttemptedWrites} attempted writes (recovery applied {RecoveryWrites} writes) for pull request {Owner}/{Repo}#{PrNumber}; automated recovery successfully reconciled state. Re-throwing cancellation.",
                            tracker.AttemptedWrites, recoveryTracker?.CompletedWrites ?? 0, context.Owner, context.Repo, context.PrNumber);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    throw;
                }

                _logger?.LogInformation(
                    "Automated recovery succeeded for pull request {Owner}/{Repo}#{PrNumber} after initial write failure (initial writes: {InitialWrites}, recovery writes: {RecoveryWrites}).",
                    context.Owner, context.Repo, context.PrNumber, tracker.CompletedWrites, recoveryTracker?.CompletedWrites ?? 0);
            }
            else
            {
                _logger?.LogError(recoveryFailure,
                    "Failed to recover partial label updates for pull request {Owner}/{Repo}#{PrNumber} after initial failure.",
                    context.Owner, context.Repo, context.PrNumber);

                throw new AggregateException(
                    (ex is OperationCanceledException || cancellationToken.IsCancellationRequested)
                        ? $"Pipeline cancelled after {tracker.AttemptedWrites} attempted writes and recovery attempt failed."
                        : "Failed to synchronize pull request labels after recovery attempt.",
                    ex, recoveryFailure!);
            }
        }

        await ApplyMilestoneAsync(context, cancellationToken);
        await FlushPendingCommentsAsync(context, cancellationToken);
        await FlushPendingNoticesAsync(context, cancellationToken);
    }

    private async Task ApplyMilestoneAsync(PullRequestContext context, CancellationToken cancellationToken)
    {
        if (!context.TargetMilestone.HasValue)
        {
            return;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var milestoneCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            milestoneCts.CancelAfter(_milestoneTimeout);
            await _gitHubService.SetIssueMilestoneAsync(
                context.Owner,
                context.Repo,
                context.PrNumber,
                context.TargetMilestone.Value,
                milestoneCts.Token);

            _logger?.LogInformation(
                "Successfully assigned milestone {Milestone} to pull request {Owner}/{Repo}#{PrNumber}",
                context.TargetMilestone.Value, context.Owner, context.Repo, context.PrNumber);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Non-cancellation milestone assignment failure (including per-request HTTP timeouts) does not roll back
            // label synchronization or abort comment/notice delivery.
            _logger?.LogWarning(
                ex,
                "Failed to assign milestone {Milestone} to pull request {Owner}/{Repo}#{PrNumber}. Label synchronization remains unaffected.",
                context.TargetMilestone.Value, context.Owner, context.Repo, context.PrNumber);
            _runtimeHealth?.RecordError(
                nameof(PullRequestPipeline),
                ex,
                $"Milestone assignment failure on {context.Owner}/{context.Repo}#{context.PrNumber}");
        }
    }

    private sealed class WriteTracker
    {
        public int AttemptedWrites;
        public int CompletedWrites;
    }

    private async Task ApplyDiffAsync(PullRequestContext context, LabelDiffResult diff, WriteTracker tracker, CancellationToken cancellationToken)
    {
        if (diff.LabelsToAdd.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            tracker.AttemptedWrites++;
            await _gitHubService.AddLabelsAsync(
                context.Owner,
                context.Repo,
                context.PrNumber,
                diff.LabelsToAdd.ToArray(),
                cancellationToken);
            tracker.CompletedWrites++;
        }

        foreach (var label in diff.LabelsToRemove)
        {
            cancellationToken.ThrowIfCancellationRequested();
            tracker.AttemptedWrites++;
            await _gitHubService.RemoveLabelAsync(
                context.Owner,
                context.Repo,
                context.PrNumber,
                label,
                cancellationToken);
            tracker.CompletedWrites++;
        }
    }

    private sealed class CommentPostingTransientException : Exception
    {
        public CommentPostingTransientException(Exception innerException)
            : base(innerException.Message, innerException)
        {
        }
    }

    private IReadOnlyList<PendingCommentSection> MergeWithCarriedOverComments(
        string prKey,
        string? headSha,
        IReadOnlyList<PendingCommentSection> pendingComments,
        bool rebuildGateConfirmedOnRemote = false,
        bool allowCarryoverReplay = true)
    {
        IReadOnlyList<PendingCommentSection>? carried = null;
        if (allowCarryoverReplay)
        {
            var now = _timeProvider.GetUtcNow();
            lock (_unflushedCommentsLock)
            {
                if (_unflushedCommentsByPr.TryGetValue(prKey, out var entry))
                {
                    if (entry.ExpiresAtUtc > now &&
                        string.Equals(entry.HeadSha, headSha, StringComparison.OrdinalIgnoreCase))
                    {
                        carried = entry.Comments;
                    }
                    else
                    {
                        _unflushedCommentsByPr.Remove(prKey);
                    }
                }
            }
        }

        var carriedCount = carried?.Count ?? 0;
        var merged = new List<PendingCommentSection>(carriedCount + pendingComments.Count);
        var indexByBody = new Dictionary<string, int>(StringComparer.Ordinal);
        var hasCurrentRebuildGate = pendingComments.Any(c => c.IsRebuildGate);

        if (carried != null)
        {
            foreach (var prior in carried)
            {
                if ((hasCurrentRebuildGate || rebuildGateConfirmedOnRemote) && prior.IsRebuildGate)
                {
                    continue;
                }

                MergeCommentSection(prior, merged, indexByBody);
            }
        }

        foreach (var current in pendingComments)
        {
            MergeCommentSection(current, merged, indexByBody);
        }

        return merged;
    }

    private static void MergeCommentSection(
        PendingCommentSection section,
        List<PendingCommentSection> merged,
        Dictionary<string, int> indexByBody)
    {
        if (indexByBody.TryGetValue(section.Body, out var existingIndex))
        {
            var existing = merged[existingIndex];
            var mergedIncludeGeneral = existing.IncludeGeneralDocs || section.IncludeGeneralDocs;
            var mergedIsRebuildGate = existing.IsRebuildGate || section.IsRebuildGate;
            IReadOnlyList<Options.DocumentationLink>? mergedLinks = (existing.DocumentationLinks, section.DocumentationLinks) switch
            {
                (null or { Count: 0 }, _) => section.DocumentationLinks,
                (_, null or { Count: 0 }) => existing.DocumentationLinks,
                _ => [.. existing.DocumentationLinks, .. section.DocumentationLinks]
            };
            if (mergedIncludeGeneral != existing.IncludeGeneralDocs ||
                mergedIsRebuildGate != existing.IsRebuildGate ||
                !ReferenceEquals(mergedLinks, existing.DocumentationLinks))
            {
                merged[existingIndex] = existing with
                {
                    IncludeGeneralDocs = mergedIncludeGeneral,
                    DocumentationLinks = mergedLinks,
                    IsRebuildGate = mergedIsRebuildGate
                };
            }
        }
        else
        {
            indexByBody[section.Body] = merged.Count;
            merged.Add(section);
        }
    }

    private void ClearCarriedOverComments(string prKey)
    {
        lock (_unflushedCommentsLock)
        {
            _unflushedCommentsByPr.Remove(prKey);
        }
    }

    private void SaveCarriedOverComments(string prKey, string? headSha, IReadOnlyList<PendingCommentSection> comments)
    {
        if (comments.Count == 0)
        {
            return;
        }

        var now = _timeProvider.GetUtcNow();
        lock (_unflushedCommentsLock)
        {
            if (_unflushedCommentsByPr.Count >= MaxUnflushedCommentEntries && !_unflushedCommentsByPr.ContainsKey(prKey))
            {
                foreach (var expiredKey in _unflushedCommentsByPr
                             .Where(kv => kv.Value.ExpiresAtUtc <= now)
                             .Select(kv => kv.Key)
                             .ToList())
                {
                    _unflushedCommentsByPr.Remove(expiredKey);
                }

                if (_unflushedCommentsByPr.Count >= MaxUnflushedCommentEntries)
                {
                    var oldestKey = _unflushedCommentsByPr.OrderBy(kv => kv.Value.ExpiresAtUtc).First().Key;
                    _unflushedCommentsByPr.Remove(oldestKey);
                }
            }

            _unflushedCommentsByPr[prKey] = (headSha, comments.ToArray(), now + UnflushedCommentTtl);
        }
    }

    private async Task<string?> TryResolveBotDisplayNameAsync(CancellationToken cancellationToken)
    {
        if (_botIdentity == null)
        {
            return null;
        }

        try
        {
            return await _botIdentity.GetBotLoginAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "Could not resolve live bot login for comment header; falling back to default display name.");
            return null;
        }
    }

    private async Task FlushPendingCommentsAsync(
        PullRequestContext context,
        CancellationToken cancellationToken)
    {
        var prKey = $"{context.Owner}/{context.Repo}#{context.PrNumber}";
        var rebuildGateConfirmedOnRemote = context.Items.TryGetValue(
            abaci_bot.Modules.RebuildImpactModule.RebuildGateCommentConfirmedOnRemoteItemKey,
            out var confirmedObj) && confirmedObj is true;
        var allowCarryoverReplay = context.EventType is PullRequestEventType.PullRequest or PullRequestEventType.WorkflowRun;
        var effectiveComments = MergeWithCarriedOverComments(
            prKey,
            context.HeadSha,
            context.PendingComments,
            rebuildGateConfirmedOnRemote,
            allowCarryoverReplay);
        if (effectiveComments.Count == 0)
        {
            if (rebuildGateConfirmedOnRemote)
            {
                ClearCarriedOverComments(prKey);
            }
            return;
        }

        var hasRebuildGateMarker = effectiveComments.Any(c => c.IsRebuildGate);

        var botDisplayName = await TryResolveBotDisplayNameAsync(cancellationToken);
        var sb = new System.Text.StringBuilder();
        sb.AppendLine(_formatter.FormatConsolidatedHeader(context.PreferredLocale, botDisplayName));
        sb.AppendLine();
        foreach (var section in effectiveComments)
        {
            sb.AppendLine(section.Body);
            sb.AppendLine();
        }

        var moduleLinks = new List<Options.DocumentationLink>();
        var includeGeneralDocs = false;
        foreach (var section in effectiveComments)
        {
            if (section.IncludeGeneralDocs)
            {
                includeGeneralDocs = true;
            }

            if (section.DocumentationLinks is { Count: > 0 })
            {
                moduleLinks.AddRange(section.DocumentationLinks);
            }
        }

        if (moduleLinks.Count > 0 || includeGeneralDocs)
        {
            var existingBodyUrls = DocumentationLinkFormatter.ExtractNormalizedHttpUrls(
                effectiveComments.Select(static s => s.Body));
            var footer = _formatter.FormatConsolidatedFooter(
                context.PreferredLocale,
                moduleLinks,
                includeGeneralDocs,
                existingBodyUrls);
            if (!string.IsNullOrWhiteSpace(footer))
            {
                sb.AppendLine(footer);
                sb.AppendLine();
            }
        }

        var rawConsolidatedBody = sb.ToString().TrimEnd();
        var idempotencyMarker = BuildConsolidatedCommentMarker(context.HeadSha, rawConsolidatedBody, context.EventType, effectiveComments);
        var consolidatedComment = $"{rawConsolidatedBody}\n\n{idempotencyMarker}";

        // Rebuild-gate comments rely on WebhookDispatcher retries + live marker self-healing (single pipeline attempt
        // prevents 3x3 amplification); non-gate comments allow one fast inline retry before surfacing to WebhookDispatcher.
        var maxAttempts = hasRebuildGateMarker ? 1 : 2;
        var normalizedDesired = consolidatedComment.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Check remote comments by deterministic marker before writing so retries and durable
                // inbox replays remain idempotent without duplicate review comments.
                var existingComment = await TryFindExistingConsolidatedCommentAsync(
                    context,
                    idempotencyMarker,
                    botDisplayName,
                    cancellationToken,
                    forceRefresh: attempt > 1);

                if (existingComment != null)
                {
                    var normalizedExisting = (existingComment.Body ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
                    if (string.Equals(normalizedExisting, normalizedDesired, StringComparison.Ordinal))
                    {
                        context.PendingComments.Clear();
                        ClearCarriedOverComments(prKey);
                        return;
                    }

                    if (normalizedExisting.Contains(GovernanceCommentFormatter.RebuildGateCommentMarker, StringComparison.Ordinal) &&
                        !hasRebuildGateMarker)
                    {
                        var allSectionsPresent = effectiveComments.All(section =>
                        {
                            var normalizedSection = (section.Body ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
                            return normalizedSection.Length == 0 ||
                                   normalizedExisting.Contains(normalizedSection, StringComparison.Ordinal);
                        });

                        if (allSectionsPresent)
                        {
                            context.PendingComments.Clear();
                            ClearCarriedOverComments(prKey);
                            return;
                        }

                        // Preserve existing rebuild-gate marker rather than overwriting it with a gate-free body.
                        existingComment = null;
                    }
                }

                if (existingComment != null)
                {
                    try
                    {
                        await _gitHubService.UpdateCommentAsync(
                            context.Owner,
                            context.Repo,
                            existingComment.Id,
                            consolidatedComment,
                            cancellationToken);
                    }
                    catch (NotFoundException ex)
                    {
                        _logger?.LogWarning(
                            ex,
                            "Consolidated comment {CommentId} on PR {Owner}/{Repo}#{PrNumber} was deleted externally; creating replacement comment.",
                            existingComment.Id, context.Owner, context.Repo, context.PrNumber);
                        await _gitHubService.CreateCommentAsync(
                            context.Owner,
                            context.Repo,
                            context.PrNumber,
                            consolidatedComment,
                            cancellationToken);
                    }
                }
                else
                {
                    await _gitHubService.CreateCommentAsync(
                        context.Owner,
                        context.Repo,
                        context.PrNumber,
                        consolidatedComment,
                        cancellationToken);
                }

                context.PendingComments.Clear();
                ClearCarriedOverComments(prKey);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (TransientErrorPolicy.IsNonRetriable(ex))
            {
                ClearCarriedOverComments(prKey);
                _logger?.LogError(
                    ex,
                    "Non-retriable error posting consolidated comment on PR {Owner}/{Repo}#{PrNumber}; retaining applied gate labels fail-closed.",
                    context.Owner, context.Repo, context.PrNumber);
                _runtimeHealth?.RecordError(
                    nameof(PullRequestPipeline),
                    ex,
                    $"Non-retriable comment failure on {context.Owner}/{context.Repo}#{context.PrNumber}");
                return;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger?.LogWarning(
                    ex,
                    "Transient error posting consolidated comment on PR {Owner}/{Repo}#{PrNumber} (attempt {Attempt}/{MaxAttempts}); retrying.",
                    context.Owner, context.Repo, context.PrNumber, attempt, maxAttempts);
                await _commentRetryDelayAsync(TimeSpan.FromMilliseconds(100), cancellationToken);
            }
            catch (Exception ex)
            {
                SaveCarriedOverComments(prKey, context.HeadSha, effectiveComments);
                _runtimeHealth?.RecordError(
                    nameof(PullRequestPipeline),
                    ex,
                    $"Transient comment failure on {context.Owner}/{context.Repo}#{context.PrNumber}");

                _logger?.LogWarning(
                    ex,
                    "Transient error posting consolidated comment on PR {Owner}/{Repo}#{PrNumber} (hasRebuildGate={HasRebuildGate}); retaining applied labels fail-closed and surfacing for dispatcher retry.",
                    context.Owner, context.Repo, context.PrNumber, hasRebuildGateMarker);
                throw new CommentPostingTransientException(ex);
            }
        }
    }

    internal static string BuildConsolidatedCommentMarker(
        string? headSha,
        string rawBody,
        PullRequestEventType eventType = PullRequestEventType.PullRequest,
        IReadOnlyList<PendingCommentSection>? sections = null)
    {
        var eventKey = eventType switch
        {
            PullRequestEventType.PullRequest => "pr",
            PullRequestEventType.WorkflowRun => "workflow_run",
            PullRequestEventType.IssueComment => "issue_comment",
            _ => eventType.ToString().ToLowerInvariant()
        };

        var sectionPayload = sections is { Count: > 0 }
            ? string.Join("\n---\n", sections
                .Select(static s => (s.Body ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Trim())
                .Where(static s => s.Length > 0)
                .OrderBy(static s => s, StringComparer.Ordinal))
            : (rawBody ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sectionPayload));
        var sectionHash = Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();

        if (!string.IsNullOrWhiteSpace(headSha))
        {
            return $"<!-- abaci-bot:review-notes:sha:{headSha.Trim()}:{eventKey}:{sectionHash} -->";
        }

        return $"<!-- abaci-bot:review-notes:hash:{sectionHash}:{eventKey} -->";
    }

    private async Task<IssueComment?> TryFindExistingConsolidatedCommentAsync(
        PullRequestContext context,
        string marker,
        string? botDisplayName,
        CancellationToken cancellationToken,
        bool forceRefresh = false)
    {
        if (string.IsNullOrWhiteSpace(botDisplayName))
        {
            _logger?.LogWarning(
                "Consolidated comment deduplication skipped fail-closed on {Owner}/{Repo}#{PrNumber} because own bot identity could not be resolved.",
                context.Owner, context.Repo, context.PrNumber);
            return null;
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var comments = forceRefresh
                ? await _gitHubService.GetIssueCommentsAsync(context.Owner, context.Repo, context.PrNumber, cancellationToken)
                : await context.IssueComments.Value;
            if (comments == null || comments.Count == 0)
            {
                return null;
            }

            var isPatMode = _botIdentity?.IsPatMode ?? false;
            for (int i = comments.Count - 1; i >= 0; i--)
            {
                var comment = comments[i];
                if (comment.Body == null ||
                    !comment.Body.Contains(marker, StringComparison.Ordinal))
                {
                    continue;
                }

                if (BotCommitOwnership.IsOwnBotComment(comment, botDisplayName, isPatMode))
                {
                    return comment;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Could not inspect existing PR comments for idempotent consolidated review marker on {Owner}/{Repo}#{PrNumber}.",
                context.Owner, context.Repo, context.PrNumber);
        }

        return null;
    }

    private IssueComment? FindOwnBotCommentByMarker(
        IReadOnlyList<IssueComment>? comments,
        string marker,
        string botDisplayName)
    {
        if (comments == null || comments.Count == 0)
        {
            return null;
        }

        var isPatMode = _botIdentity?.IsPatMode ?? false;
        for (int i = comments.Count - 1; i >= 0; i--)
        {
            var comment = comments[i];
            if (comment.Body == null)
            {
                continue;
            }

            if (comment.Body.Contains("<!-- abaci-bot:review-notes:", StringComparison.Ordinal))
            {
                continue;
            }

            if (comment.Body.AsSpan().TrimEnd().EndsWith(marker, StringComparison.Ordinal) &&
                BotCommitOwnership.IsOwnBotComment(comment, botDisplayName, isPatMode))
            {
                return comment;
            }
        }

        return null;
    }

    private async Task FlushPendingNoticesAsync(
        PullRequestContext context,
        CancellationToken cancellationToken)
    {
        if (context.PendingNotices.Count == 0)
        {
            return;
        }

        var botDisplayName = await TryResolveBotDisplayNameAsync(cancellationToken);
        IReadOnlyList<IssueComment>? cachedRemoteComments = null;
        var remoteCommentsAttempted = false;
        var remoteCommentsFetchFailed = false;
        Dictionary<string, string>? createdMarkers = null;
        var intents = context.PendingNotices.ToList();
        foreach (var intent in intents)
        {
            var completedOrNonRetriable = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (intent.Delete)
                {
                    if (intent.ExistingCommentId.HasValue && _commentGateway != null)
                    {
                        try
                        {
                            await _commentGateway.DeleteCommentAsync(
                                context.Owner,
                                context.Repo,
                                intent.ExistingCommentId.Value,
                                cancellationToken);
                        }
                        catch (NotFoundException)
                        {
                            _logger?.LogDebug(
                                "Notice comment {CommentId} ({Marker}) already absent on {Owner}/{Repo}#{PrNumber}; treating delete as idempotent.",
                                intent.ExistingCommentId.Value, intent.Marker, context.Owner, context.Repo, context.PrNumber);
                        }
                    }
                }
                else if (intent.ExistingCommentId.HasValue)
                {
                    if (!string.IsNullOrWhiteSpace(intent.Body))
                    {
                        try
                        {
                            await _gitHubService.UpdateCommentAsync(
                                context.Owner,
                                context.Repo,
                                intent.ExistingCommentId.Value,
                                intent.Body,
                                cancellationToken);
                        }
                        catch (NotFoundException)
                        {
                            _logger?.LogDebug(
                                "Notice comment {CommentId} ({Marker}) deleted concurrently on {Owner}/{Repo}#{PrNumber}; clearing update intent.",
                                intent.ExistingCommentId.Value, intent.Marker, context.Owner, context.Repo, context.PrNumber);
                        }
                    }
                }
                else if (!string.IsNullOrWhiteSpace(intent.Body))
                {
                    IssueComment? existingNotice = null;
                    if (!string.IsNullOrWhiteSpace(intent.Marker) && !string.IsNullOrWhiteSpace(botDisplayName))
                    {
                        var normalizedDesiredBody = intent.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
                        if (createdMarkers != null && createdMarkers.TryGetValue(intent.Marker, out var previousBody))
                        {
                            if (!string.Equals(previousBody, normalizedDesiredBody, StringComparison.Ordinal))
                            {
                                _logger?.LogWarning(
                                    "Duplicate pending notice marker {Marker} with differing body in the same flush on {Owner}/{Repo}#{PrNumber}; keeping first-created body.",
                                    intent.Marker, context.Owner, context.Repo, context.PrNumber);
                            }
                            else
                            {
                                _logger?.LogDebug(
                                    "Skipping duplicate pending notice marker {Marker} already created in this flush on {Owner}/{Repo}#{PrNumber}.",
                                    intent.Marker, context.Owner, context.Repo, context.PrNumber);
                            }

                            completedOrNonRetriable = true;
                            continue;
                        }

                        if (!remoteCommentsAttempted)
                        {
                            remoteCommentsAttempted = true;
                            try
                            {
                                cachedRemoteComments = await _gitHubService.GetIssueCommentsAsync(
                                    context.Owner,
                                    context.Repo,
                                    context.PrNumber,
                                    cancellationToken);
                            }
                            catch (Exception ex) when (TransientErrorPolicy.IsNonRetriable(ex))
                            {
                                remoteCommentsFetchFailed = true;
                                throw;
                            }
                        }

                        if (remoteCommentsFetchFailed)
                        {
                            _logger?.LogWarning(
                                "Skipping unverified notice {Marker} on PR {Owner}/{Repo}#{PrNumber} after non-retriable comment list failure.",
                                intent.Marker, context.Owner, context.Repo, context.PrNumber);
                            completedOrNonRetriable = true;
                            continue;
                        }

                        existingNotice = FindOwnBotCommentByMarker(cachedRemoteComments, intent.Marker, botDisplayName);
                    }

                    if (existingNotice != null)
                    {
                        var normalizedExisting = (existingNotice.Body ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
                        var normalizedDesired = intent.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
                        if (!string.Equals(normalizedExisting, normalizedDesired, StringComparison.Ordinal))
                        {
                            try
                            {
                                await _gitHubService.UpdateCommentAsync(
                                    context.Owner,
                                    context.Repo,
                                    existingNotice.Id,
                                    intent.Body,
                                    cancellationToken);
                            }
                            catch (NotFoundException)
                            {
                                await _gitHubService.CreateCommentAsync(
                                    context.Owner,
                                    context.Repo,
                                    context.PrNumber,
                                    intent.Body,
                                    cancellationToken);
                            }
                        }
                    }
                    else
                    {
                        await _gitHubService.CreateCommentAsync(
                            context.Owner,
                            context.Repo,
                            context.PrNumber,
                            intent.Body,
                            cancellationToken);
                        if (!string.IsNullOrWhiteSpace(intent.Marker))
                        {
                            (createdMarkers ??= new Dictionary<string, string>(StringComparer.Ordinal))[intent.Marker] =
                                intent.Body.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
                        }
                    }
                }

                completedOrNonRetriable = true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (TransientErrorPolicy.IsNonRetriable(ex))
            {
                _logger?.LogError(
                    ex,
                    "Non-retriable error flushing notice {Marker} on PR {Owner}/{Repo}#{PrNumber}; retaining applied labels fail-closed.",
                    intent.Marker, context.Owner, context.Repo, context.PrNumber);
                _runtimeHealth?.RecordError(
                    nameof(PullRequestPipeline),
                    ex,
                    $"Non-retriable notice failure ({intent.Marker}) on {context.Owner}/{context.Repo}#{context.PrNumber}");
                completedOrNonRetriable = true;
            }
            catch (Exception ex)
            {
                _runtimeHealth?.RecordError(
                    nameof(PullRequestPipeline),
                    ex,
                    $"Transient notice failure ({intent.Marker}) on {context.Owner}/{context.Repo}#{context.PrNumber}");
                _logger?.LogWarning(
                    ex,
                    "Transient error flushing notice {Marker} on PR {Owner}/{Repo}#{PrNumber}; surfacing for dispatcher retry.",
                    intent.Marker, context.Owner, context.Repo, context.PrNumber);
                throw new CommentPostingTransientException(ex);
            }
            finally
            {
                if (completedOrNonRetriable)
                {
                    context.PendingNotices.Remove(intent);
                }
            }
        }
    }
}
