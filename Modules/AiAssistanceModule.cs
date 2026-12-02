using abaci_bot.Contexts;
using abaci_bot.Options;
using abaci_bot.Pipelines;
using abaci_bot.Services;
using Octokit.Webhooks.Events.PullRequest;

namespace abaci_bot.Modules;

/// <summary>
/// AI-assisted contribution declaration module (Priority: 40).
/// Synchronizes the "AI Assistance" label based on whether the contributor
/// checked the AI-assisted contribution policy checkbox in the pull request description.
/// </summary>
[ModuleDoc(
    Slug = "ai-assistance",
    DisplayName = "AI Assistance",
    Summary = "Detects author disclosures regarding AI assistance in pull request descriptions.",
    Triggers = ["pull_request.opened", "pull_request.synchronize", "pull_request.reopened", "pull_request.converted_to_draft", "pull_request.ready_for_review", "pull_request.edited"],
    Writes = ["labels"],
    Permissions = ["Issues: read & write", "Pull requests: read"],
    DisplayOrder = 90)]
public class AiAssistanceModule : IPullRequestModule
{
    public string ModuleName => "AiAssistanceModule";

    public int Priority => 40;

    public IReadOnlyCollection<string> ManagedLabels => [GitHubLabels.AiAssistance];

    /// <summary>
    /// Determines whether the module should run based on whether the pull request was opened,
    /// synchronized, reopened, transitioned to/from draft, or had its description edited.
    /// </summary>
    public bool ShouldProcess(PullRequestContext context)
    {
        return context.EventType == PullRequestEventType.PullRequest &&
               (context.PullRequestAction == PullRequestAction.Opened ||
                context.PullRequestAction == PullRequestAction.Synchronize ||
                context.PullRequestAction == PullRequestAction.Reopened ||
                context.PullRequestAction == PullRequestAction.ConvertedToDraft ||
                context.PullRequestAction == PullRequestAction.ReadyForReview ||
                context.PullRequestAction == PullRequestAction.Edited);
    }

    public Task ProcessAsync(PullRequestContext context, CancellationToken cancellationToken)
    {
        // The pull request description is the source of truth for AI assistance.
        // When checked, apply the label; otherwise, ensure it is removed.
        if (AiAssistanceHelper.IsAiAssistedPullRequest(context.Body))
        {
            context.LabelsToAdd.Add(GitHubLabels.AiAssistance);
            context.LabelsToRemove.Remove(GitHubLabels.AiAssistance);
        }
        else
        {
            context.LabelsToRemove.Add(GitHubLabels.AiAssistance);
            context.LabelsToAdd.Remove(GitHubLabels.AiAssistance);
        }

        return Task.CompletedTask;
    }
}
