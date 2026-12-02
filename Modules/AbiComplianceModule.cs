using abaci_bot.Contexts;
using abaci_bot.Options;
using abaci_bot.Pipelines;
using abaci_bot.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace abaci_bot.Modules;

/// <summary>
/// Governance module assessing binary ABI compatibility changes using Libabigail abidiff.
/// Flags PRs with Impact: ABI and Impact: Breaking Change when ABI breakage is detected.
/// </summary>
[ModuleDoc(
    Slug = "abi-compliance",
    DisplayName = "ABI Compliance",
    Summary = "Compares compiled RPMs using Libabigail `abipkgdiff` to detect binary breaking changes.",
    OptionsSection = "AbiCompliance",
    Triggers = ["workflow_run.completed"],
    Writes = ["labels", "comments"],
    Permissions = ["Issues: read & write", "Pull requests: read", "Actions: read"],
    DisplayOrder = 130)]
public class AbiComplianceModule : IPullRequestModule
{
    private readonly IAbiDiffService _abiDiffService;
    private readonly AbiComplianceOptions _options;
    private readonly IGovernanceCommentFormatter _formatter;
    private readonly ILogger<AbiComplianceModule>? _logger;

    public string ModuleName => nameof(AbiComplianceModule);
    public int Priority => 85;

    public IReadOnlyCollection<string> ManagedLabels => new[]
    {
        GitHubLabels.ImpactAbi,
        GitHubLabels.ImpactBreakingChange,
        GitHubLabels.StatusAbiUnverified
    };

    public AbiComplianceModule(
        IAbiDiffService abiDiffService,
        IOptions<AbiComplianceOptions> options,
        IGovernanceCommentFormatter? formatter = null,
        ILogger<AbiComplianceModule>? logger = null)
    {
        _abiDiffService = abiDiffService;
        _options = options.Value;
        _formatter = formatter ?? new GovernanceCommentFormatter();
        _logger = logger;
    }

    public bool ShouldProcess(PullRequestContext context)
    {
        if (!_options.Enabled || context.IsTerminal)
            return false;

        return context.AbiResult != null;
    }

    public Task ProcessAsync(PullRequestContext context, CancellationToken cancellationToken)
    {
        if (context.AbiResult != null)
        {
            ApplyAbiResult(context, context.AbiResult);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Applies the outcome of an ABI diff analysis directly to the governance context.
    /// </summary>
    public void ApplyAbiResult(PullRequestContext context, AbiDiffResult result)
    {
        var hasFailed = !result.Succeeded || result.HasFailedChecks;
        var hasBreaking = result.IsBreakingChange;
        var hasAbi = result.HasAbiChange;

        if (hasFailed)
        {
            _logger?.LogWarning("ABI analysis was not completed for PR #{PrNumber}: {Error}",
                context.PrNumber, result.ErrorMessage);
        }

        context.ReconcileLabels(ManagedLabels, label =>
            (hasFailed && string.Equals(label, GitHubLabels.StatusAbiUnverified, StringComparison.OrdinalIgnoreCase)) ||
            (hasBreaking && string.Equals(label, GitHubLabels.ImpactBreakingChange, StringComparison.OrdinalIgnoreCase)) ||
            (hasAbi && !hasFailed && string.Equals(label, GitHubLabels.ImpactAbi, StringComparison.OrdinalIgnoreCase)));

        if (hasFailed && !context.ExistingLabels.Contains(GitHubLabels.StatusAbiUnverified))
        {
            var reason = !string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? result.ErrorMessage
                : (!string.IsNullOrWhiteSpace(result.Details) ? result.Details : "Unknown engine error");
            var comment = _formatter.FormatAbiCheckFailed(reason, context.PreferredLocale);
            context.AddPendingComment(comment, includeGeneralDocs: false, documentationLinks: _options.DocumentationLinks);
        }

        if (hasBreaking)
        {
            if (!context.ExistingLabels.Contains(GitHubLabels.ImpactBreakingChange))
            {
                var report = _formatter.FormatAbiBreakingChange(result.Details, context.PreferredLocale);
                context.AddPendingComment(report, includeGeneralDocs: true, documentationLinks: _options.DocumentationLinks);
            }
            _logger?.LogWarning("PR #{PrNumber} flagged with ABI breaking changes.", context.PrNumber);
        }
    }
}
