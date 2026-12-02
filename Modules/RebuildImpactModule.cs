using System.Text.RegularExpressions;
using abaci_bot.Contexts;
using abaci_bot.Options;
using abaci_bot.Pipelines;
using abaci_bot.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Octokit;
using Octokit.Webhooks.Events.PullRequest;

namespace abaci_bot.Modules;

/// <summary>
/// Governance module measuring downstream RPM rebuild impact scale using repository dependency DAGs.
/// Assigns Rebuild:* tier labels and enforces gating by applying Workflow: Blocked when impact >= 1001 on Rolling branch.
/// </summary>
[ModuleDoc(
    Slug = "rebuild-impact",
    DisplayName = "Rebuild Impact",
    Summary = "Computes transitive reverse build dependencies via RPM repodata; gates heavy PRs.",
    OptionsSection = "RebuildImpact",
    AdvancedDocPath = "../advanced/obs-verification.md",
    Triggers = ["pull_request.opened", "pull_request.synchronize", "pull_request.reopened", "pull_request.ready_for_review", "pull_request.edited"],
    Writes = ["labels", "comments"],
    Permissions = ["Issues: read & write", "Pull requests: read"],
    DisplayOrder = 120)]
public partial class RebuildImpactModule : IPullRequestModule
{
    internal const string RebuildGateCommentConfirmedOnRemoteItemKey = "RebuildImpact:GateCommentConfirmedOnRemote";

    private readonly IRpmDependencyService _dependencyService;
    private readonly RebuildImpactOptions _options;
    private readonly IRebuildVerificationOrchestrator _verificationOrchestrator;
    private readonly IBotIdentityProvider? _botIdentity;
    private readonly string? _configuredBotLogin;
    private readonly bool _configuredPatMode;
    private readonly ILogger<RebuildImpactModule>? _logger;

    public string ModuleName => nameof(RebuildImpactModule);
    public int Priority => 80;

    internal static readonly IReadOnlyCollection<string> RebuildTierLabels =
    [
        GitHubLabels.Rebuild0,
        GitHubLabels.Rebuild1To10,
        GitHubLabels.Rebuild11To100,
        GitHubLabels.Rebuild101To500,
        GitHubLabels.Rebuild501To1000,
        GitHubLabels.Rebuild1001To2500,
        GitHubLabels.Rebuild2501To5000,
        GitHubLabels.Rebuild5001Plus
    ];

    public IReadOnlyCollection<string> ManagedLabels =>
    [
        .. RebuildTierLabels,
        GitHubLabels.WorkflowBlocked
    ];

    [GeneratedRegex(@"(?:^|[/\\])SPECS[/\\]([^/\\]+)[/\\]", RegexOptions.IgnoreCase)]
    private static partial Regex PackageSpecDirRegex();

    [GeneratedRegex(@"([^/\\]+)\.spec$", RegexOptions.IgnoreCase)]
    private static partial Regex SpecFileRegex();

    [GeneratedRegex(@"\*\*(\d+)\*\*\s*(?:downstream packages|个软件包)", RegexOptions.CultureInvariant)]
    private static partial Regex RebuildGateAffectedCountRegex();

    public RebuildImpactModule(
        IRpmDependencyService dependencyService,
        IOptions<RebuildImpactOptions> options,
        IRebuildVerificationOrchestrator verificationOrchestrator,
        IBotIdentityProvider? botIdentity = null,
        IOptions<PackageUpdateOptions>? packageUpdateOptions = null,
        ILogger<RebuildImpactModule>? logger = null)
    {
        _dependencyService = dependencyService ?? throw new ArgumentNullException(nameof(dependencyService));
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Value;
        _verificationOrchestrator = verificationOrchestrator ?? throw new ArgumentNullException(nameof(verificationOrchestrator));
        _botIdentity = botIdentity;
        var pkgOpts = packageUpdateOptions?.Value;
        _configuredPatMode = !string.IsNullOrWhiteSpace(pkgOpts?.BotPat);
        _configuredBotLogin = _configuredPatMode ? pkgOpts!.BotLogin : null;
        _logger = logger;
    }

    public bool ShouldProcess(PullRequestContext context)
    {
        if (!_options.Enabled || context.IsTerminal)
            return false;

        return context.EventType == PullRequestEventType.PullRequest &&
               (context.PullRequestAction == PullRequestAction.Opened ||
                context.PullRequestAction == PullRequestAction.Synchronize ||
                context.PullRequestAction == PullRequestAction.Reopened ||
                context.PullRequestAction == PullRequestAction.ReadyForReview ||
                context.PullRequestAction == PullRequestAction.Edited);
    }

    public async Task ProcessAsync(PullRequestContext context, CancellationToken cancellationToken)
    {
        var files = await context.ChangedFiles.Value;
        var specFiles = files
            .Where(f => f.FileName.EndsWith(".spec", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(f.Status, "removed", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (specFiles.Count == 0)
        {
            context.ReconcileLabels(RebuildTierLabels, _ => false);
            RemoveRebuildBlockIfPresent(context);
            return;
        }

        var changedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in specFiles)
        {
            var dirMatch = PackageSpecDirRegex().Match(file.FileName);
            if (dirMatch.Success)
            {
                changedPackages.Add(dirMatch.Groups[1].Value);
            }
            else
            {
                var fileMatch = SpecFileRegex().Match(file.FileName);
                if (fileMatch.Success)
                {
                    changedPackages.Add(fileMatch.Groups[1].Value);
                }
            }
        }

        if (changedPackages.Count == 0)
        {
            // All spec files have been removed
            context.ReconcileLabels(RebuildTierLabels, _ => false);
            RemoveRebuildBlockIfPresent(context);
            return;
        }

        // Fail-safe protection: if repository dependency metadata has not been loaded,
        // do not assign false Rebuild: 0 labels. Log warning and skip label mutation.
        if (!_dependencyService.IsMetadataLoaded)
        {
            _logger?.LogWarning("RPM repository metadata is not loaded; skipping rebuild impact assessment for PR #{PrNumber}",
                context.PrNumber);
            return;
        }

        var totalAffected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pkg in changedPackages)
        {
            var affected = _dependencyService.GetAffectedPackages(pkg);
            foreach (var a in affected)
            {
                totalAffected.Add(a);
            }
        }

        var totalCount = totalAffected.Count;
        var rebuildLabel = _dependencyService.MapAffectedCountToRebuildLabel(totalCount);
        context.ReconcileLabels(RebuildTierLabels, rebuildLabel);

        _logger?.LogInformation(
            "Rebuild impact for PR #{PrNumber}: {PackageCount} packages modified, {AffectedCount} downstream packages affected. Assigned: {Label}",
            context.PrNumber, changedPackages.Count, totalCount, rebuildLabel);

        // Admission gate evaluation: Block if >= BlockThreshold and target branch is configured target
        var targetBranch = string.IsNullOrWhiteSpace(_options.TargetBranchToBlock) ? "Rolling" : _options.TargetBranchToBlock;
        var isRollingTarget = context.LabelsToAdd.Contains(GitHubLabels.TargetRolling) ||
                              context.ExistingLabels.Contains(GitHubLabels.TargetRolling) ||
                              string.Equals(context.BaseBranch, targetBranch, StringComparison.OrdinalIgnoreCase) ||
                              (string.Equals(targetBranch, "Rolling", StringComparison.OrdinalIgnoreCase) &&
                               (string.Equals(context.BaseBranch, "main", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(context.BaseBranch, "master", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(context.BaseBranch, "rolling", StringComparison.OrdinalIgnoreCase)));

        if (totalCount >= _options.BlockThreshold && isRollingTarget)
        {
            var verificationRequest = new RebuildVerificationRequest(
                context.Owner,
                context.Repo,
                context.PrNumber,
                context.HeadSha,
                targetBranch,
                changedPackages.ToList(),
                totalCount,
                _options.BlockThreshold,
                context.PreferredLocale);

            var outcome = await _verificationOrchestrator.RequestVerificationAsync(verificationRequest, cancellationToken);
            if (outcome.ShouldBlockMerge)
            {
                context.LabelsToAdd.Add(GitHubLabels.WorkflowBlocked);

                var hasExistingGateComment =
                    outcome.State == RebuildVerificationState.ManualVerificationRequired &&
                    await HasExistingRebuildGateCommentAsync(context, totalCount, cancellationToken);
                if (hasExistingGateComment)
                {
                    context.Items[RebuildGateCommentConfirmedOnRemoteItemKey] = true;
                }

                var suppressDuplicateManualGuide = hasExistingGateComment;

                if (!suppressDuplicateManualGuide &&
                    !string.IsNullOrWhiteSpace(outcome.AdvisoryComment))
                {
                    context.AddPendingComment(
                        outcome.AdvisoryComment,
                        includeGeneralDocs: true,
                        documentationLinks: _options.DocumentationLinks,
                        isRebuildGate: true);
                }

                _logger?.LogWarning(
                    "PR #{PrNumber} blocked due to excessive rebuild impact ({Count} >= {Threshold}, verification state: {State}, tracking: {TrackingUrl}).",
                    context.PrNumber, totalCount, _options.BlockThreshold, outcome.State, outcome.TrackingUrl ?? "none");
            }
            else
            {
                RemoveRebuildBlockIfPresent(context);

                if (!string.IsNullOrWhiteSpace(outcome.AdvisoryComment))
                {
                    context.AddPendingComment(outcome.AdvisoryComment, includeGeneralDocs: false);
                }

                _logger?.LogInformation(
                    "PR #{PrNumber} cleared rebuild impact gate ({Count} >= {Threshold}, verification state: {State}, tracking: {TrackingUrl}).",
                    context.PrNumber, totalCount, _options.BlockThreshold, outcome.State, outcome.TrackingUrl ?? "none");
            }
        }
        else
        {
            RemoveRebuildBlockIfPresent(context);
        }
    }

    private void RemoveRebuildBlockIfPresent(PullRequestContext context)
    {
        var hadRebuildBlock = context.ExistingLabels.Any(l => IsBlockingRebuildLabel(l, _options.BlockThreshold));
        if (hadRebuildBlock && context.ExistingLabels.Contains(GitHubLabels.WorkflowBlocked))
        {
            context.LabelsToRemove.Add(GitHubLabels.WorkflowBlocked);

            if (!context.IsTerminal && !context.ExistingLabels.Contains(GitHubLabels.WorkflowInReview))
            {
                context.LabelsToAdd.Add(context.IsDraft || WipTitleHelper.IsWip(context.Title)
                    ? GitHubLabels.WorkflowInDev
                    : GitHubLabels.WorkflowReadyForReview);
            }
        }
    }

    private async Task<bool> HasExistingRebuildGateCommentAsync(PullRequestContext context, int currentAffectedCount, CancellationToken cancellationToken)
    {
        try
        {
            var comments = await context.IssueComments.Value;
            if (comments == null || comments.Count == 0)
            {
                return false;
            }

            var (resolvedLogin, isPatMode) = await BotCommitOwnership.ResolveOwnBotCommentIdentityAsync(
                _botIdentity,
                _configuredBotLogin,
                _configuredPatMode,
                cancellationToken);

            if (string.IsNullOrWhiteSpace(resolvedLogin))
            {
                _logger?.LogDebug(
                    "Unable to resolve own bot identity while inspecting rebuild gate comments on PR #{PrNumber}; failing closed without suppressing.",
                    context.PrNumber);
                return false;
            }

            for (int i = comments.Count - 1; i >= 0; i--)
            {
                var comment = comments[i];
                if (comment is null || string.IsNullOrWhiteSpace(comment.Body))
                {
                    continue;
                }

                var body = comment.Body;
                if (BotCommitOwnership.IsOwnBotComment(comment, resolvedLogin, isPatMode) &&
                    (body.Contains(GovernanceCommentFormatter.RebuildGateCommentMarker, StringComparison.Ordinal) ||
                     IsLegacyRebuildGateHeading(body)))
                {
                    var hasExplicitCount = GovernanceCommentFormatter.TryParseRebuildGateCount(body, out var existingCount);
                    if (!hasExplicitCount)
                    {
                        var countMatch = RebuildGateAffectedCountRegex().Match(body);
                        hasExplicitCount = countMatch.Success && int.TryParse(countMatch.Groups[1].Value, out existingCount);
                    }

                    if (hasExplicitCount && existingCount != currentAffectedCount)
                    {
                        return false;
                    }

                    return true;
                }
            }

            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "Could not inspect existing rebuild gate comments on PR #{PrNumber}; posting explanatory comment to self-heal.", context.PrNumber);
            return false;
        }
    }

    private static bool IsLegacyRebuildGateHeading(string body) =>
        body.Contains("Rebuild Impact Gate", StringComparison.Ordinal) ||
        body.Contains("Rebuild Impact Hold", StringComparison.Ordinal) ||
        body.Contains("Rebuild 规模准入", StringComparison.Ordinal) ||
        body.Contains("Rebuild 影响范围暂缓合并", StringComparison.Ordinal);

    /// <summary>
    /// Evaluates whether a given label represents a rebuild tier that reaches or exceeds the block threshold.
    /// Eliminates hardcoded rebuild tiers and prevents desynchronization when BlockThreshold is customized.
    /// </summary>
    public static bool IsBlockingRebuildLabel(string label, int blockThreshold)
    {
        var upperBound = label switch
        {
            GitHubLabels.Rebuild0 => 0,
            GitHubLabels.Rebuild1To10 => 10,
            GitHubLabels.Rebuild11To100 => 100,
            GitHubLabels.Rebuild101To500 => 500,
            GitHubLabels.Rebuild501To1000 => 1000,
            GitHubLabels.Rebuild1001To2500 => 2500,
            GitHubLabels.Rebuild2501To5000 => 5000,
            GitHubLabels.Rebuild5001Plus => int.MaxValue,
            _ => -1
        };

        return upperBound >= blockThreshold && upperBound >= 0;
    }
}
