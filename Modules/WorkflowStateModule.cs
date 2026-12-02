using abaci_bot.Contexts;
using abaci_bot.Options;
using abaci_bot.Pipelines;
using abaci_bot.Services;
using Octokit;
using Octokit.Webhooks.Events.PullRequest;
using Octokit.Webhooks.Events.PullRequestReview;
using Octokit.Webhooks.Events.IssueComment;

namespace abaci_bot.Modules;

/// <summary>
/// Primary pull request workflow state machine module (Priority: 10).
/// Governs transitions across In Dev, Ready For Review, In Review, Blocked, and Complete states,
/// and manages the Commits: Updated notification flag during captain reviews.
/// </summary>
[ModuleDoc(
    Slug = "workflow-state",
    DisplayName = "Workflow State",
    Summary = "Tracks review progression, WIP titles, draft states, and merge completion.",
    Triggers = ["pull_request.opened", "pull_request.synchronize", "pull_request.reopened", "pull_request.edited", "pull_request.converted_to_draft", "pull_request.ready_for_review", "pull_request.closed", "pull_request.labeled", "pull_request.unlabeled", "pull_request_review.submitted", "issue_comment.created"],
    Writes = ["labels"],
    Permissions = ["Issues: read & write", "Pull requests: read", "Organization members: read"],
    DisplayOrder = 10)]
public class WorkflowStateModule : IPullRequestModule
{
    public string ModuleName => "WorkflowStateModule";

    public int Priority => 10;

    public IReadOnlyCollection<string> ManagedLabels =>
    [
        GitHubLabels.WorkflowInDev,
        GitHubLabels.WorkflowReadyForReview,
        GitHubLabels.WorkflowInReview,
        GitHubLabels.WorkflowComplete,
        GitHubLabels.CommitsUpdated
    ];

    /// <summary>
    /// Filters events to only those that can trigger workflow state changes.
    /// </summary>
    public bool ShouldProcess(PullRequestContext context)
    {
        return context.EventType switch
        {
            PullRequestEventType.PullRequest =>
                context.PullRequestAction == PullRequestAction.Opened ||
                context.PullRequestAction == PullRequestAction.Synchronize ||
                context.PullRequestAction == PullRequestAction.Reopened ||
                context.PullRequestAction == PullRequestAction.Edited ||
                context.PullRequestAction == PullRequestAction.ConvertedToDraft ||
                context.PullRequestAction == PullRequestAction.ReadyForReview ||
                context.PullRequestAction == PullRequestAction.Closed ||
                context.PullRequestAction == PullRequestAction.Labeled ||
                context.PullRequestAction == PullRequestAction.Unlabeled,
            PullRequestEventType.Review => context.PullRequestReviewAction == PullRequestReviewAction.Submitted,
            PullRequestEventType.IssueComment => context.IssueCommentAction == IssueCommentAction.Created,
            _ => false
        };
    }

    public async Task ProcessAsync(PullRequestContext context, CancellationToken cancellationToken)
    {
        switch (context.EventType)
        {
            case PullRequestEventType.PullRequest:
                await ProcessPullRequestEventAsync(context);
                break;

            case PullRequestEventType.Review:
                await ProcessReviewEventAsync(context);
                break;

            case PullRequestEventType.IssueComment:
                await ProcessIssueCommentEventAsync(context);
                break;
        }
    }

    private static Task ProcessPullRequestEventAsync(PullRequestContext context)
    {
        var action = context.PullRequestAction;
        if (action == PullRequestAction.Edited && context.PreviousTitle is null)
        {
            return Task.CompletedTask;
        }

        var isBlocked = context.IsBlocked;

        // When "Workflow: Blocked" is added, temporarily remove active review and development labels
        // only if the refreshed remote state confirms the PR is currently blocked.
        if (action == PullRequestAction.Labeled)
        {
            if (context.PullRequestEvent is PullRequestLabeledEvent labeledEvent &&
                WorkflowHelper.IsBlockedLabel(labeledEvent.Label?.Name))
            {
                if (context.IsBlocked)
                {
                    context.LabelsToRemove.Add(GitHubLabels.WorkflowInReview);
                    context.LabelsToRemove.Add(GitHubLabels.WorkflowReadyForReview);
                    context.LabelsToRemove.Add(GitHubLabels.WorkflowInDev);
                }
            }
            return Task.CompletedTask;
        }

        // When "Workflow: Blocked" is removed, restore the pull request to development or review
        // provided the PR is open, not already completed or merged, and not currently re-blocked on remote.
        if (action == PullRequestAction.Unlabeled)
        {
            if (context.PullRequestEvent is PullRequestUnlabeledEvent unlabeledEvent &&
                WorkflowHelper.IsBlockedLabel(unlabeledEvent.Label?.Name))
            {
                if (!context.IsBlocked && !context.IsTerminal &&
                    !context.ExistingLabels.Contains(GitHubLabels.WorkflowReadyForReview) &&
                    !context.ExistingLabels.Contains(GitHubLabels.WorkflowInDev) &&
                    !context.ExistingLabels.Contains(GitHubLabels.WorkflowInReview))
                {
                    if (context.IsDraft || WipTitleHelper.IsWip(context.Title))
                    {
                        context.LabelsToAdd.Add(GitHubLabels.WorkflowInDev);
                    }
                    else
                    {
                        context.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                    }
                }
            }
            return Task.CompletedTask;
        }

        // Clean up active workflow labels when closed; tag as Complete if merged.
        // Gated on remote state: if PR was already reopened remotely, ignore stale closed webhook.
        if (action == PullRequestAction.Closed)
        {
            if (context.IsClosed)
            {
                if (context.IsMerged == true)
                {
                    context.LabelsToAdd.Add(GitHubLabels.WorkflowComplete);
                }
                context.LabelsToRemove.Add(GitHubLabels.WorkflowInDev);
                context.LabelsToRemove.Add(GitHubLabels.WorkflowReadyForReview);
                context.LabelsToRemove.Add(GitHubLabels.WorkflowInReview);
            }
            return Task.CompletedTask;
        }

        // When new commits arrive on a blocked PR, notify reviewers via "Commits: Updated"
        if (action == PullRequestAction.Synchronize && isBlocked)
        {
            context.LabelsToAdd.Add(GitHubLabels.CommitsUpdated);
        }

        // Closed, merged, or blocked PRs should not advance their workflow state
        if (context.IsTerminal || isBlocked)
        {
            return Task.CompletedTask;
        }

        // Draft PRs and WIP titles indicate work-in-progress development
        if (context.IsDraft || WipTitleHelper.IsWip(context.Title))
        {
            context.LabelsToAdd.Add(GitHubLabels.WorkflowInDev);
            context.LabelsToRemove.Add(GitHubLabels.WorkflowReadyForReview);
        }
        else
        {
            context.LabelsToRemove.Add(GitHubLabels.WorkflowInDev);
            if (!context.ExistingLabels.Contains(GitHubLabels.WorkflowInReview))
            {
                context.LabelsToAdd.Add(GitHubLabels.WorkflowReadyForReview);
            }
        }

        return Task.CompletedTask;
    }

    private static async Task ProcessReviewEventAsync(PullRequestContext context)
    {
        if (context.IsTerminal)
            return;

        var captains = await context.TeamCaptains.Value;
        var sender = context.SenderLogin;
        var author = context.AuthorLogin;

        if (string.IsNullOrWhiteSpace(sender))
            return;

        // Captain reviews advance the PR to "In Review" unless blocked
        if (captains.Contains(sender) && !context.IsBlocked)
        {
            context.LabelsToRemove.Add(GitHubLabels.WorkflowReadyForReview);
            context.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
        }

        // A response from a non-author captain acknowledges the author's previous updates
        if (captains.Contains(sender) && !WorkflowHelper.IsSameUser(sender, author))
        {
            context.LabelsToRemove.Add(GitHubLabels.CommitsUpdated);
        }
    }

    private static async Task ProcessIssueCommentEventAsync(PullRequestContext context)
    {
        if (context.IsTerminal)
            return;

        var captains = await context.TeamCaptains.Value;
        var sender = context.SenderLogin;
        var author = context.AuthorLogin;

        if (string.IsNullOrWhiteSpace(sender))
            return;

        var pullRequest = await context.PullRequest.Value;
        if (string.Equals(pullRequest.State.StringValue, "closed", StringComparison.OrdinalIgnoreCase) || pullRequest.Merged)
            return;

        var effectiveAuthor = author ?? pullRequest.User?.Login;
        var isDraft = pullRequest.Draft;

        // Captain comments on ready PRs count as active review
        if (captains.Contains(sender) &&
            !context.IsBlocked &&
            !isDraft &&
            !WipTitleHelper.IsWip(context.Title))
        {
            context.LabelsToRemove.Add(GitHubLabels.WorkflowReadyForReview);
            context.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
        }

        // A response from a non-author captain acknowledges the author's previous updates
        if (captains.Contains(sender) && !WorkflowHelper.IsSameUser(sender, effectiveAuthor))
        {
            context.LabelsToRemove.Add(GitHubLabels.CommitsUpdated);
        }
    }
}
