using abaci_bot.Modules;
using abaci_bot.Services;
using Microsoft.Extensions.Configuration;
using NSubstitute;
using Octokit.Webhooks;
using Octokit.Webhooks.Events;
using Octokit.Webhooks.Events.IssueComment;
using Octokit.Webhooks.Events.PullRequest;
using Octokit.Webhooks.Events.PullRequestReview;
using Octokit.Webhooks.Events.WorkflowRun;
using Octokit.Webhooks.Models;
using OctokitPullRequest = Octokit.PullRequest;
using OctokitPullRequestFile = Octokit.PullRequestFile;
using WebhookIssue = Octokit.Webhooks.Models.Issue;
using WebhookIssueCommentCreatedEvent = Octokit.Webhooks.Events.IssueComment.IssueCommentCreatedEvent;
using WebhookIssuePullRequest = Octokit.Webhooks.Models.IssuePullRequest;
using WebhookLabel = Octokit.Webhooks.Models.Label;
using WebhookPullRequest = Octokit.Webhooks.Models.PullRequestEvent.PullRequest;
using WebhookPullRequestHead = Octokit.Webhooks.Models.PullRequestEvent.PullRequestHead;
using WebhookPullRequestReviewEvent = Octokit.Webhooks.Events.PullRequestReviewEvent;
using WebhookPullRequestReviewSubmittedEvent = Octokit.Webhooks.Events.PullRequestReview.PullRequestReviewSubmittedEvent;
using WebhookRepository = Octokit.Webhooks.Models.Repository;
using WebhookSimplePullRequest = Octokit.Webhooks.Models.SimplePullRequest;
using WebhookUser = Octokit.Webhooks.Models.User;
using Xunit;

namespace abaci_bot.Tests;

public class GitHubWebhookProcessorTests
{
    private static readonly byte[] SyntheticRpmBytesWithSharedLib = ManagedElfDiffRunnerTests.CreateSyntheticRpm(new[]
    {
        ("usr/lib64/libtest.so.1", "libtest.so.1", new[] { "test_symbol" })
    });

    private static readonly byte[] SyntheticRpmBytesWithoutSharedLib = ManagedElfDiffRunnerTests.CreateSyntheticRpm(
        Array.Empty<(string, string, string[])>()
    );

    private const string AiCheckboxLineChecked = "- [x] I have read the [AI-Assisted Contribution Policy], and this Pull Request includes non-trivial AI-assisted content.";
    private const string AiCheckboxLineUnchecked = "- [ ] I have read the [AI-Assisted Contribution Policy], and this Pull Request includes non-trivial AI-assisted content.";

    #region Existing Blocked / Review Flow Tests

    [Theory]
    [InlineData(true, GitHubLabels.WorkflowInReview)]
    [InlineData(false, GitHubLabels.WorkflowInReview)]
    [InlineData(true, GitHubLabels.WorkflowReadyForReview)]
    [InlineData(false, GitHubLabels.WorkflowReadyForReview)]
    [InlineData(true, GitHubLabels.CommitsUpdated)]
    [InlineData(false, GitHubLabels.CommitsUpdated)]
    public async Task NonBlockedLabelChangesDoNotRunBlockedWorkflow(bool isLabeled, string labelName)
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        PullRequestEvent payload = isLabeled
            ? LabeledEvent(labelName)
            : UnlabeledEvent(labelName);
        var action = isLabeled ? PullRequestAction.Labeled : PullRequestAction.Unlabeled;

        await processor.ProcessPullRequestAsync(payload, action);

        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task BlockedLabelAddedRemovesReviewWorkflowLabels()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);

        await processor.ProcessPullRequestAsync(
            LabeledEvent(GitHubLabels.WorkflowBlocked, new[] { GitHubLabels.WorkflowInReview, GitHubLabels.WorkflowReadyForReview }),
            PullRequestAction.Labeled);

        Assert.Equal(
            new[] { $"remove:{GitHubLabels.WorkflowInReview}", $"remove:{GitHubLabels.WorkflowReadyForReview}" },
            github.LabelOperations);
    }

    [Fact]
    public async Task BlockedLabelRemovedRestoresInReview()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);

        await processor.ProcessPullRequestAsync(UnlabeledEvent(GitHubLabels.WorkflowBlocked), PullRequestAction.Unlabeled);

        Assert.Equal(new[] { $"add:{GitHubLabels.WorkflowInReview}" }, github.LabelOperations);
    }

    [Fact]
    public async Task BlockedSynchronizeAddsCommitsUpdatedButDoesNotAddReadyForReview()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestSynchronizeEvent>(labels: new[] { GitHubLabels.WorkflowBlocked });

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Synchronize);

        Assert.Contains($"add:{GitHubLabels.CommitsUpdated}", github.LabelOperations);
        Assert.DoesNotContain($"add:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
    }

    [Fact]
    public async Task AuthorCommentDoesNotRemoveCommitsUpdated()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);

        await processor.ProcessIssueCommentAsync(IssueCommentEvent(author: "contributor", sender: "contributor"), IssueCommentAction.Created);

        Assert.DoesNotContain($"remove:{GitHubLabels.CommitsUpdated}", github.LabelOperations);
    }

    [Fact]
    public async Task CaptainCommentRemovesCommitsUpdated()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);

        await processor.ProcessIssueCommentAsync(
            IssueCommentEvent(author: "contributor", sender: "captain", labels: new[] { GitHubLabels.CommitsUpdated }),
            IssueCommentAction.Created);

        Assert.Contains($"remove:{GitHubLabels.CommitsUpdated}", github.LabelOperations);
    }

    [Fact]
    public async Task AuthorCaptainCommentDoesNotRemoveCommitsUpdated()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);

        await processor.ProcessIssueCommentAsync(IssueCommentEvent(author: "captain", sender: "captain"), IssueCommentAction.Created);

        Assert.DoesNotContain($"remove:{GitHubLabels.CommitsUpdated}", github.LabelOperations);
    }

    [Fact]
    public async Task AuthorReviewDoesNotRemoveCommitsUpdated()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);

        await processor.ProcessPullRequestReviewAsync(PullRequestReviewEvent(author: "contributor", sender: "contributor"), PullRequestReviewAction.Submitted);

        Assert.DoesNotContain($"remove:{GitHubLabels.CommitsUpdated}", github.LabelOperations);
    }

    [Fact]
    public async Task CaptainReviewRemovesCommitsUpdated()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);

        await processor.ProcessPullRequestReviewAsync(
            PullRequestReviewEvent(author: "contributor", sender: "captain", labels: new[] { GitHubLabels.CommitsUpdated, GitHubLabels.WorkflowReadyForReview }),
            PullRequestReviewAction.Submitted);

        Assert.Contains($"remove:{GitHubLabels.CommitsUpdated}", github.LabelOperations);
    }

    [Fact]
    public async Task AuthorCaptainReviewDoesNotRemoveCommitsUpdated()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);

        await processor.ProcessPullRequestReviewAsync(PullRequestReviewEvent(author: "captain", sender: "captain"), PullRequestReviewAction.Submitted);

        Assert.DoesNotContain($"remove:{GitHubLabels.CommitsUpdated}", github.LabelOperations);
    }

    #endregion

    #region WorkflowStateModule: PR Lifecycle & State Transitions

    [Fact]
    public async Task OpenedNonDraftPrAddsReadyForReviewAndRemovesInDev()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(
            draft: false,
            title: "Feature: Add RISC-V support",
            labels: new[] { GitHubLabels.WorkflowInDev });

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains($"add:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
        Assert.Contains($"remove:{GitHubLabels.WorkflowInDev}", github.LabelOperations);
    }

    [Fact]
    public async Task OpenedDraftPrAddsInDevAndRemovesReadyForReview()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(
            draft: true,
            title: "Feature: Under construction",
            labels: new[] { GitHubLabels.WorkflowReadyForReview });

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains($"add:{GitHubLabels.WorkflowInDev}", github.LabelOperations);
        Assert.Contains($"remove:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
    }

    [Fact]
    public async Task OpenedWipTitlePrAddsInDevAndRemovesReadyForReview()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(
            draft: false,
            title: "wip: not ready yet",
            labels: new[] { GitHubLabels.WorkflowReadyForReview });

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains($"add:{GitHubLabels.WorkflowInDev}", github.LabelOperations);
        Assert.Contains($"remove:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
    }

    [Fact]
    public async Task OpenedNonDraftPrWithExistingInReviewDoesNotAddReadyForReview()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(
            draft: false,
            title: "Normal PR",
            labels: new[] { GitHubLabels.WorkflowInReview, GitHubLabels.WorkflowInDev });

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains($"remove:{GitHubLabels.WorkflowInDev}", github.LabelOperations);
        Assert.DoesNotContain($"add:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
    }

    [Fact]
    public async Task ReopenedActionRunsWorkflowEvaluation()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(draft: false, title: "Ready PR");

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Reopened);

        Assert.Contains($"add:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
    }

    [Fact]
    public async Task ConvertedToDraftActionRunsWorkflowEvaluation()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(draft: true, title: "Draft PR");

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.ConvertedToDraft);

        Assert.Contains($"add:{GitHubLabels.WorkflowInDev}", github.LabelOperations);
    }

    [Fact]
    public async Task ReadyForReviewActionRunsWorkflowEvaluation()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(draft: false, title: "Ready PR");

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.ReadyForReview);

        Assert.Contains($"add:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
    }

    [Fact]
    public async Task OpenedBlockedPrReturnsEarlyWithoutWorkflowLabelChange()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(
            draft: false,
            title: "Blocked PR",
            labels: new[] { GitHubLabels.WorkflowBlocked });

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.DoesNotContain($"add:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
        Assert.DoesNotContain($"add:{GitHubLabels.WorkflowInDev}", github.LabelOperations);
    }

    [Fact]
    public async Task EditedPrOnlyAnalyzesDescription()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestEditedEvent>(body: AiCheckboxLineChecked);

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Edited);

        Assert.Equal(new[] { $"add:{GitHubLabels.AiAssistance}" }, github.LabelOperations);
    }

    [Fact]
    public async Task ClosedMergedPrAddsWorkflowCompleteAndRemovesActiveWorkflowLabels()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestClosedEvent>(
            merged: true,
            labels: new[] { GitHubLabels.WorkflowInDev, GitHubLabels.WorkflowReadyForReview, GitHubLabels.WorkflowInReview });

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Closed);

        Assert.Contains($"add:{GitHubLabels.WorkflowComplete}", github.LabelOperations);
        Assert.Contains($"remove:{GitHubLabels.WorkflowInDev}", github.LabelOperations);
        Assert.Contains($"remove:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
        Assert.Contains($"remove:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Fact]
    public async Task ClosedUnmergedPrRemovesActiveWorkflowLabelsWithoutAddingComplete()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestClosedEvent>(
            merged: false,
            labels: new[] { GitHubLabels.WorkflowInDev, GitHubLabels.WorkflowReadyForReview, GitHubLabels.WorkflowInReview });

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Closed);

        Assert.DoesNotContain($"add:{GitHubLabels.WorkflowComplete}", github.LabelOperations);
        Assert.Contains($"remove:{GitHubLabels.WorkflowInDev}", github.LabelOperations);
        Assert.Contains($"remove:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
        Assert.Contains($"remove:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Fact]
    public async Task ConsecutiveEventsWithStalePayloads_RefreshesRemoteLabelsAndAvoidsCompetingWorkflowLabels()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);

        // Event 1: Opened event arrives with no workflow labels in payload
        var openedPayload = CreatePREvent<PullRequestOpenedEvent>(
            draft: false,
            title: "Feature: New feature",
            labels: Array.Empty<string>());

        await processor.ProcessPullRequestAsync(openedPayload, PullRequestAction.Opened);

        // After opened event, remote state should carry Workflow: Ready For Review
        Assert.Contains(GitHubLabels.WorkflowReadyForReview, github.RemoteLabels);
        Assert.DoesNotContain(GitHubLabels.WorkflowInDev, github.RemoteLabels);

        // Event 2: Converted to draft arrives shortly after, but still carries stale payload with NO workflow labels
        var draftPayload = CreatePREvent<PullRequestConvertedToDraftEvent>(
            draft: true,
            title: "Feature: New feature",
            labels: Array.Empty<string>());

        await processor.ProcessPullRequestAsync(draftPayload, PullRequestAction.ConvertedToDraft);

        Assert.Contains($"remove:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
        Assert.Contains($"add:{GitHubLabels.WorkflowInDev}", github.LabelOperations);
        // Final remote labels must only carry Workflow: In Dev, and NOT Workflow: Ready For Review
        Assert.Contains(GitHubLabels.WorkflowInDev, github.RemoteLabels);
        Assert.DoesNotContain(GitHubLabels.WorkflowReadyForReview, github.RemoteLabels);
    }

    [Fact]
    public async Task UnhandledPrActionDoesNothing()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestAssignedEvent>();

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Assigned);

        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task MissingRepositoryContextReturnsEarly()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var pullRequest = PullRequest();

        // 1. Repository is null
        var payload1 = Create<PullRequestOpenedEvent>(
            (nameof(PullRequestEvent.Number), pullRequest.Number),
            (nameof(PullRequestEvent.PullRequest), pullRequest),
            (nameof(PullRequestEvent.Repository), null),
            (nameof(PullRequestEvent.Sender), User("contributor")));

        await processor.ProcessPullRequestAsync(payload1, PullRequestAction.Opened);

        // 2. Repository owner or name is empty
        var emptyRepo = Create<WebhookRepository>(
            (nameof(WebhookRepository.Name), ""),
            (nameof(WebhookRepository.Owner), User("")));
        var payload2 = Create<PullRequestOpenedEvent>(
            (nameof(PullRequestEvent.Number), pullRequest.Number),
            (nameof(PullRequestEvent.PullRequest), pullRequest),
            (nameof(PullRequestEvent.Repository), emptyRepo),
            (nameof(PullRequestEvent.Sender), User("contributor")));

        await processor.ProcessPullRequestAsync(payload2, PullRequestAction.Opened);

        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task AuthorEmailExceptionContinuesWithoutThrowing()
    {
        var github = new FakeGitHubService { ThrowOnGetAuthorEmail = true };
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        var ex = await Record.ExceptionAsync(async () => await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened));

        Assert.Null(ex);
        Assert.Contains($"add:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
    }

    #endregion

    #region WorkflowStateModule: Reviews & Issue Comments

    [Fact]
    public async Task ReviewSubmittedByCaptainOnNonBlockedPrTransitionsToInReview()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = PullRequestReviewEvent(author: "contributor", sender: "captain", labels: new[] { GitHubLabels.WorkflowReadyForReview });

        await processor.ProcessPullRequestReviewAsync(payload, PullRequestReviewAction.Submitted);

        Assert.Contains($"remove:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
        Assert.Contains($"add:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Fact]
    public async Task ReviewSubmittedByCaptainOnBlockedPrDoesNotTransitionToInReview()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = PullRequestReviewEvent(
            author: "contributor",
            sender: "captain",
            labels: new[] { GitHubLabels.WorkflowBlocked });

        await processor.ProcessPullRequestReviewAsync(payload, PullRequestReviewAction.Submitted);

        Assert.DoesNotContain($"add:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Fact]
    public async Task ReviewSubmittedByNonCaptainDoesNotTransitionToInReview()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = PullRequestReviewEvent(author: "contributor", sender: "other_user");

        await processor.ProcessPullRequestReviewAsync(payload, PullRequestReviewAction.Submitted);

        Assert.DoesNotContain($"add:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Theory]
    [InlineData("CaptainAlice")]
    [InlineData("CAPTAINALICE")]
    [InlineData("captainalice")]
    public async Task ReviewSubmittedByMixedCaseCaptain_TransitionsToInReview(string senderLogin)
    {
        var github = new FakeGitHubService();
        github.TeamMembers.Clear();
        github.TeamMembers.Add("CaptainAlice");

        var processor = CreateProcessor(github);
        var payload = PullRequestReviewEvent(author: "contributor", sender: senderLogin, labels: new[] { GitHubLabels.WorkflowReadyForReview });

        await processor.ProcessPullRequestReviewAsync(payload, PullRequestReviewAction.Submitted);

        Assert.Contains($"remove:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
        Assert.Contains($"add:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Theory]
    [InlineData("CaptainAlice")]
    [InlineData("CAPTAINALICE")]
    [InlineData("captainalice")]
    public async Task IssueCommentByMixedCaseCaptain_TransitionsToInReview(string senderLogin)
    {
        var github = new FakeGitHubService();
        github.TeamMembers.Clear();
        github.TeamMembers.Add("CaptainAlice");

        var processor = CreateProcessor(github);
        var payload = IssueCommentEvent(author: "contributor", sender: senderLogin, labels: new[] { GitHubLabels.WorkflowReadyForReview });

        await processor.ProcessIssueCommentAsync(payload, IssueCommentAction.Created);

        Assert.Contains($"remove:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
        Assert.Contains($"add:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Fact]
    public async Task ReviewNonSubmittedActionDoesNothing()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = PullRequestReviewEvent(author: "contributor", sender: "captain");

        await processor.ProcessPullRequestReviewAsync(payload, PullRequestReviewAction.Dismissed);

        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task ReviewMissingRepoContextOrSenderReturnsEarly()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var pullRequest = Create<WebhookSimplePullRequest>((nameof(WebhookSimplePullRequest.Number), 1L));

        var noRepoPayload = Create<WebhookPullRequestReviewSubmittedEvent>(
            (nameof(WebhookPullRequestReviewSubmittedEvent.PullRequest), pullRequest),
            (nameof(WebhookPullRequestReviewSubmittedEvent.Sender), User("captain")));

        await processor.ProcessPullRequestReviewAsync(noRepoPayload, PullRequestReviewAction.Submitted);

        var noSenderPayload = Create<WebhookPullRequestReviewSubmittedEvent>(
            (nameof(WebhookPullRequestReviewSubmittedEvent.PullRequest), pullRequest),
            (nameof(WebhookPullRequestReviewSubmittedEvent.Repository), Repository()));

        await processor.ProcessPullRequestReviewAsync(noSenderPayload, PullRequestReviewAction.Submitted);

        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task IssueCommentOnRegularIssueWithoutPullRequestDoesNothing()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var issue = Create<WebhookIssue>(
            (nameof(WebhookIssue.Number), 10L),
            (nameof(WebhookIssue.Title), "Just an issue"),
            (nameof(WebhookIssue.PullRequest), null));

        var payload = Create<WebhookIssueCommentCreatedEvent>(
            (nameof(WebhookIssueCommentCreatedEvent.Issue), issue),
            (nameof(WebhookIssueCommentCreatedEvent.Repository), Repository()),
            (nameof(WebhookIssueCommentCreatedEvent.Sender), User("captain")));

        await processor.ProcessIssueCommentAsync(payload, IssueCommentAction.Created);

        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task IssueCommentNonCreatedActionDoesNothing()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = IssueCommentEvent(author: "contributor", sender: "captain");

        await processor.ProcessIssueCommentAsync(payload, IssueCommentAction.Edited);

        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task IssueCommentMissingRepoOrSenderReturnsEarly()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var issue = Create<WebhookIssue>(
            (nameof(WebhookIssue.Number), 1L),
            (nameof(WebhookIssue.PullRequest), Create<WebhookIssuePullRequest>()));

        var noRepoPayload = Create<WebhookIssueCommentCreatedEvent>(
            (nameof(WebhookIssueCommentCreatedEvent.Issue), issue),
            (nameof(WebhookIssueCommentCreatedEvent.Sender), User("captain")));

        await processor.ProcessIssueCommentAsync(noRepoPayload, IssueCommentAction.Created);

        var noSenderPayload = Create<WebhookIssueCommentCreatedEvent>(
            (nameof(WebhookIssueCommentCreatedEvent.Issue), issue),
            (nameof(WebhookIssueCommentCreatedEvent.Repository), Repository()));

        await processor.ProcessIssueCommentAsync(noSenderPayload, IssueCommentAction.Created);

        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task IssueCommentByCaptainOnPRTransitionsToInReviewWhenEligible()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = IssueCommentEvent(author: "contributor", sender: "captain", title: "Clean PR", labels: new[] { GitHubLabels.WorkflowReadyForReview });

        await processor.ProcessIssueCommentAsync(payload, IssueCommentAction.Created);

        Assert.Contains($"remove:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
        Assert.Contains($"add:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Fact]
    public async Task IssueCommentByCaptainOnBlockedPrDoesNotTransitionToInReview()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = IssueCommentEvent(author: "contributor", sender: "captain", labels: new[] { GitHubLabels.WorkflowBlocked });

        await processor.ProcessIssueCommentAsync(payload, IssueCommentAction.Created);

        Assert.DoesNotContain($"add:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Fact]
    public async Task IssueCommentByCaptainOnDraftPrDoesNotTransitionToInReview()
    {
        var draftPr = (OctokitPullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(OctokitPullRequest));
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Draft))?.SetValue(draftPr, true);

        var github = new FakeGitHubService
        {
            PullRequest = draftPr
        };
        var processor = CreateProcessor(github);
        var payload = IssueCommentEvent(author: "contributor", sender: "captain", draft: true);

        await processor.ProcessIssueCommentAsync(payload, IssueCommentAction.Created);

        Assert.DoesNotContain($"add:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Fact]
    public async Task IssueCommentByCaptainOnWipPrDoesNotTransitionToInReview()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = IssueCommentEvent(author: "contributor", sender: "captain", title: "WIP: Not done yet");

        await processor.ProcessIssueCommentAsync(payload, IssueCommentAction.Created);

        Assert.DoesNotContain($"add:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Fact]
    public async Task IssueCommentAuthorFallbackFromPullRequestWhenIssueUserNull()
    {
        var github = new FakeGitHubService
        {
            PullRequest = CreateOctokitPullRequestWithUser("pr_author")
        };
        var processor = CreateProcessor(github);
        var payload = IssueCommentEvent(author: null, sender: "captain", labels: new[] { GitHubLabels.CommitsUpdated });

        await processor.ProcessIssueCommentAsync(payload, IssueCommentAction.Created);

        Assert.Contains($"remove:{GitHubLabels.CommitsUpdated}", github.LabelOperations);
    }

    #endregion

    #region UserContributionModule: Email Domain Recognition

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("invalid-email")]
    [InlineData("user@")]
    public async Task UserEmailNullOrMalformedDoesNotAddContributionLabel(string? email)
    {
        var github = new FakeGitHubService { AuthorEmail = email };
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.DoesNotContain(github.LabelOperations, op => op.Contains("Community:"));
    }

    [Theory]
    [InlineData("staff@iscas.ac.cn")]
    [InlineData("Leader@ISCAS.AC.CN")]
    public async Task UserEmailIscasStaffIsExcludedFromCommunityLabels(string staffEmail)
    {
        var github = new FakeGitHubService { AuthorEmail = staffEmail };
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.DoesNotContain(github.LabelOperations, op => op.Contains("Community:"));
    }

    [Theory]
    [InlineData("alice.oerv@isrc.iscas.ac.cn")]
    [InlineData("bob.or@isrc.iscas.ac.cn")]
    [InlineData("charlie.riscv@isrc.iscas.ac.cn")]
    [InlineData("DAVID.RISCV@ISRC.ISCAS.AC.CN")]
    public async Task UserEmailInternSubdomainsAddStudentContributionLabel(string internEmail)
    {
        var github = new FakeGitHubService { AuthorEmail = internEmail };
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains("add:Community: Student contribution", github.LabelOperations);
    }

    [Theory]
    [InlineData("developer@gmail.com")]
    [InlineData("contributor@163.com")]
    [InlineData("student@pku.edu.cn")]
    public async Task UserEmailOtherDomainsAddCommunityContributionLabel(string communityEmail)
    {
        var github = new FakeGitHubService { AuthorEmail = communityEmail };
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains("add:Community: Contribution", github.LabelOperations);
    }

    #endregion

    #region BuildSystemAnalysisModule: RPM Spec & File Analysis

    [Fact]
    public async Task FileAnalysisGithubDirectoryAddsCILabel()
    {
        var github = new FakeGitHubService
        {
            PullRequestFiles = new[] { CreateOctokitFile(".github/workflows/ci.yml") }
        };
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains("add:CI", github.LabelOperations);
    }

    [Fact]
    public async Task FileAnalysisSpecsDirectoryDoesNotAddTargetRollingLabel()
    {
        var github = new FakeGitHubService
        {
            PullRequestFiles = new[] { CreateOctokitFile("SPECS/package.spec") }
        };
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        // BuildSystemAnalysisModule has been decoupled and refactored; it no longer wrongly assigns Target: Rolling
        Assert.DoesNotContain("add:Target: Rolling", github.LabelOperations);
    }

    [Fact]
    public async Task FileAnalysisRemovedFileDoesNotFetchContent()
    {
        var github = new FakeGitHubService
        {
            PullRequestFiles = new[] { CreateOctokitFile("SPECS/deleted.spec", status: "removed") }
        };
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        // Does not fetch content for removed file
        Assert.DoesNotContain(github.LabelOperations, op => op.Contains("BuildSystem:"));
    }

    [Fact]
    public async Task FileAnalysisNonSpecFileDoesNotCheckBuildSystem()
    {
        var github = new FakeGitHubService
        {
            PullRequestFiles = new[] { CreateOctokitFile("docs/README.md") }
        };
        github.FileContents["docs/README.md"] = "BuildSystem: autotools";
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.DoesNotContain(github.LabelOperations, op => op.Contains("BuildSystem:"));
    }

    [Theory]
    [InlineData("BuildSystem:    autotools\nName: test", "BuildSystem: autotools")]
    [InlineData("buildsystem:    cmake\nName: test", "BuildSystem: cmake")]
    [InlineData("BuildSystem:    golangmodule\nName: test", "BuildSystem: golangmodule")]
    [InlineData("BuildSystem:    golang\nName: test", "BuildSystem: golang")]
    [InlineData("BuildSystem:    rustcrate\nName: test", "BuildSystem: rustcrate")]
    [InlineData("BuildSystem:    rust\nName: test", "BuildSystem: rust")]
    [InlineData("BuildSystem:    meson\nName: test", "BuildSystem: meson")]
    [InlineData("BuildSystem:    pyproject\nName: test", "BuildSystem: pyproject")]
    [InlineData("Name: standard-package\nVersion: 1.0", "BuildSystem: misc")]
    public async Task FileAnalysisSpecBuildSystemsRecognized(string specContent, string expectedLabel)
    {
        var filePath = "mypkg.spec";
        var github = new FakeGitHubService
        {
            PullRequestFiles = new[] { CreateOctokitFile(filePath) }
        };
        github.FileContents[filePath] = specContent;
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains($"add:{expectedLabel}", github.LabelOperations);
    }

    [Fact]
    public async Task FileAnalysisNoMatchingLabelsDoesNotCallAddLabels()
    {
        var github = new FakeGitHubService
        {
            PullRequestFiles = new[] { CreateOctokitFile("src/main.c") }
        };
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.DoesNotContain(github.LabelOperations, op => op.Contains("CI") || op.Contains("Target: Rolling") || op.Contains("BuildSystem:"));
    }

    #endregion

    #region AiAssistanceModule: Checkbox Synchronization

    [Fact]
    public async Task AiAssistanceCheckedWithLowercaseXAddsLabel()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(body: $"Introduction\n{AiCheckboxLineChecked}\nDetails");

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains($"add:{GitHubLabels.AiAssistance}", github.LabelOperations);
        Assert.DoesNotContain($"remove:{GitHubLabels.AiAssistance}", github.LabelOperations);
    }

    [Fact]
    public async Task AiAssistanceCheckedWithUppercaseXAddsLabel()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var uppercaseCheckbox = "- [X] I have read the [AI-Assisted Contribution Policy], and this Pull Request includes non-trivial AI-assisted content.";
        var payload = CreatePREvent<PullRequestOpenedEvent>(body: uppercaseCheckbox);

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains($"add:{GitHubLabels.AiAssistance}", github.LabelOperations);
    }

    [Fact]
    public async Task AiAssistanceUncheckedRemovesLabel()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(
            body: AiCheckboxLineUnchecked,
            labels: new[] { GitHubLabels.AiAssistance });

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains($"remove:{GitHubLabels.AiAssistance}", github.LabelOperations);
        Assert.DoesNotContain($"add:{GitHubLabels.AiAssistance}", github.LabelOperations);
    }

    [Fact]
    public async Task AiAssistanceMissingCheckboxRemovesLabel()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(
            body: "This is a regular description without checkboxes.",
            labels: new[] { GitHubLabels.AiAssistance });

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains($"remove:{GitHubLabels.AiAssistance}", github.LabelOperations);
    }

    [Fact]
    public async Task AiAssistanceNullBodyRemovesLabel()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(
            body: null,
            labels: new[] { GitHubLabels.AiAssistance });

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        Assert.Contains($"remove:{GitHubLabels.AiAssistance}", github.LabelOperations);
    }

    #endregion

    #region Helper & Edge Case Tests

    [Fact]
    public void TestLabelNamesHelperHandlesNullAndWhitespace()
    {
        var labels = new[]
        {
            Label("valid"),
            Label(""),
            Label("   "),
            (WebhookLabel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookLabel))
        };

        var set = GitHubWebhookProcessor.GetLabelNames(labels);
        Assert.Single(set);
        Assert.Contains("valid", set);

        var nullSet = GitHubWebhookProcessor.GetLabelNames(null);
        Assert.Empty(nullSet);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("user@example.com", false)]
    [InlineData("student.oerv@isrc.iscas.ac.cn", true)]
    [InlineData("student.or@isrc.iscas.ac.cn", true)]
    [InlineData("student.riscv@isrc.iscas.ac.cn", true)]
    public void TestIsInternEmail(string? email, bool expected)
    {
        Assert.Equal(expected, EmailDomainHelper.IsInternEmail(email));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("no-at-sign", null)]
    [InlineData("trailing-at@", null)]
    [InlineData("alice@example.com", "example.com")]
    [InlineData("bob@iscas.ac.cn", "iscas.ac.cn")]
    public void TestExtractEmailDomain(string? email, string? expected)
    {
        Assert.Equal(expected, EmailDomainHelper.ExtractEmailDomain(email));
    }

    [Theory]
    [InlineData(null, "alice", false)]
    [InlineData("alice", null, false)]
    [InlineData("", "", false)]
    [InlineData("   ", "   ", false)]
    [InlineData("alice", "bob", false)]
    [InlineData("Alice", "alice", true)]
    public void TestIsSameUser(string? left, string? right, bool expected)
    {
        Assert.Equal(expected, WorkflowHelper.IsSameUser(left, right));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("Other: Label", false)]
    [InlineData("Workflow: Blocked", true)]
    [InlineData("workflow: blocked", true)]
    public void TestIsBlockedLabel(string? label, bool expected)
    {
        Assert.Equal(expected, WorkflowHelper.IsBlockedLabel(label));
    }

    [Fact]
    public void TestHasSender()
    {
        Assert.False(GitHubWebhookProcessor.HasSender(null));

        var emptyUser = (WebhookUser)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookUser));
        Assert.False(GitHubWebhookProcessor.HasSender(emptyUser));

        var validUser = User("CaptainUser");
        Assert.True(GitHubWebhookProcessor.HasSender(validUser));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("Regular PR body", false)]
    [InlineData("- [ ] I have read the [AI-Assisted Contribution Policy], and this Pull Request includes non-trivial AI-assisted content.", false)]
    [InlineData("- [x] I have read the [AI-Assisted Contribution Policy], and this Pull Request includes non-trivial AI-assisted content.", true)]
    [InlineData("- [X] I have read the [AI-Assisted Contribution Policy], and this Pull Request includes non-trivial AI-assisted content.", true)]
    public void TestIsAiAssistedPullRequest(string? body, bool expected)
    {
        Assert.Equal(expected, AiAssistanceHelper.IsAiAssistedPullRequest(body));
    }

    #endregion

    #region Test Factories & Helpers

    private static TestGitHubWebhookProcessor CreateProcessor(FakeGitHubService github)
    {
        var config = new ConfigurationManager
        {
            ["GitHubApp:TeamName"] = "captains"
        };

        return new TestGitHubWebhookProcessor(github, config);
    }

    private static abaci_bot.Pipelines.PullRequestPipeline CreateFullPipeline(
        IGitHubService github,
        abaci_bot.Options.TargetClassificationOptions? targetOptions = null,
        abaci_bot.Options.ChangeTypeClassificationOptions? changeTypeOptions = null,
        abaci_bot.Options.BotDetectionOptions? botOptions = null)
    {
        var mutexEngine = new abaci_bot.Pipelines.LabelMutexEngine();
        var modules = new abaci_bot.Pipelines.IPullRequestModule[]
        {
            new WorkflowStateModule(),
            new StaleUnstaleModule(Microsoft.Extensions.Options.Options.Create(botOptions ?? new abaci_bot.Options.BotDetectionOptions())),
            new ShinyNewPrModule(Microsoft.Extensions.Options.Options.Create(botOptions ?? new abaci_bot.Options.BotDetectionOptions())),
            new UserContributionModule(),
            new TargetClassificationModule(Microsoft.Extensions.Options.Options.Create(targetOptions ?? new abaci_bot.Options.TargetClassificationOptions())),
            new BuildSystemAnalysisModule(),
            new ChangeTypeClassificationModule(options: Microsoft.Extensions.Options.Options.Create(changeTypeOptions ?? new abaci_bot.Options.ChangeTypeClassificationOptions())),
            new AiAssistanceModule()
        };
        return new abaci_bot.Pipelines.PullRequestPipeline(modules, mutexEngine, github);
    }

    private static TestGitHubWebhookProcessor CreateFullProcessor(
        FakeGitHubService github,
        abaci_bot.Options.TargetClassificationOptions? targetOptions = null,
        abaci_bot.Options.ChangeTypeClassificationOptions? changeTypeOptions = null,
        abaci_bot.Options.BotDetectionOptions? botOptions = null,
        IBotIdentityProvider? botIdentity = null)
    {
        var config = new ConfigurationManager
        {
            ["GitHubApp:TeamName"] = "captains",
            ["BotDetection:Whitelist:0"] = "ci-bot",
            ["BotDetection:Whitelist:1"] = "dependabot[bot]"
        };

        var mutexEngine = new abaci_bot.Pipelines.LabelMutexEngine();
        var pipeline = CreateFullPipeline(github, targetOptions, changeTypeOptions, botOptions);
        var lockManager = new abaci_bot.Pipelines.PullRequestLockManager();

        return new TestGitHubWebhookProcessor(github, config, pipeline, lockManager, mutexEngine, botIdentity: botIdentity);
    }

    #region Governance Pipeline End-to-End & Mixed-Case Captains Verification

    [Fact]
    public async Task FullPipeline_MixedCaseCaptainComment_AdvancesPRAndRemovesCommitsUpdated()
    {
        var github = new FakeGitHubService();
        // Captain registered with mixed-case in team
        github.TeamMembers.Clear();
        github.TeamMembers.Add("CaptainAlice");

        var processor = CreateFullProcessor(github);

        // Mixed-case sender comment on a ready PR
        var commentEvent = IssueCommentEvent(
            author: "contributor",
            sender: "CaptainAlice",
            labels: new[] { GitHubLabels.CommitsUpdated, GitHubLabels.WorkflowReadyForReview });

        await processor.ProcessIssueCommentAsync(commentEvent, IssueCommentAction.Created);

        Assert.Contains($"remove:{GitHubLabels.CommitsUpdated}", github.LabelOperations);
        Assert.Contains($"remove:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
        Assert.Contains($"add:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Fact]
    public async Task FullPipeline_MixedCaseCaptainReview_AdvancesPRAndRemovesCommitsUpdated()
    {
        var github = new FakeGitHubService();
        github.TeamMembers.Clear();
        github.TeamMembers.Add("CaptainAlice");

        var processor = CreateFullProcessor(github);

        var reviewEvent = PullRequestReviewEvent(
            author: "contributor",
            sender: "captainalice", // Sender lowercase, team has CaptainAlice
            labels: new[] { GitHubLabels.CommitsUpdated, GitHubLabels.WorkflowReadyForReview });

        await processor.ProcessPullRequestReviewAsync(reviewEvent, PullRequestReviewAction.Submitted);

        Assert.Contains($"remove:{GitHubLabels.CommitsUpdated}", github.LabelOperations);
        Assert.Contains($"remove:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
        Assert.Contains($"add:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Fact]
    public async Task FullPipeline_NewPrOpenedOnMasterWithSpecFile_AppliesAllRelevantPart21Labels()
    {
        var github = new FakeGitHubService();
        github.PullRequestFiles = new[]
        {
            CreateOctokitFile("SPECS/gcc.spec"),
            CreateOctokitFile("README.md")
        };

        var processor = CreateFullProcessor(github);
        var repo = Create<WebhookRepository>(
            (nameof(WebhookRepository.Name), "openRuyi"),
            (nameof(WebhookRepository.Owner), User("openRuyi-Project")));

        var payload = CreatePREvent<PullRequestOpenedEvent>(
            draft: false,
            title: "Package update: GCC 14",
            repository: repo);

        await processor.ProcessPullRequestAsync(payload, PullRequestAction.Opened);

        // 1. WorkflowStateModule -> Workflow: Ready For Review
        Assert.Contains($"add:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
        // 2. ShinyNewPrModule -> new
        Assert.Contains($"add:{GitHubLabels.StatusNew}", github.LabelOperations);
        // 3. TargetClassificationModule -> Target: Rolling (default main/master)
        Assert.Contains($"add:{GitHubLabels.TargetRolling}", github.LabelOperations);
        // 4. ChangeTypeClassificationModule -> Type: Packaging
        Assert.Contains($"add:{GitHubLabels.TypePackaging}", github.LabelOperations);
    }

    [Fact]
    public async Task NonPrIssue_WhenHumanCommentsOnStaleIssue_RemovesStatusStaleViaMutexEngine()
    {
        var github = new FakeGitHubService();
        var processor = CreateFullProcessor(github);

        // Issue with no PullRequest property
        var issue = Create<WebhookIssue>(
            (nameof(WebhookIssue.Number), 101L),
            (nameof(WebhookIssue.Title), "Stale Issue"),
            (nameof(WebhookIssue.User), User("issue-creator")),
            (nameof(WebhookIssue.PullRequest), null),
            (nameof(WebhookIssue.Labels), Labels(new[] { GitHubLabels.StatusStale })));

        var commentEvent = Create<WebhookIssueCommentCreatedEvent>(
            (nameof(WebhookIssueCommentCreatedEvent.Issue), issue),
            (nameof(WebhookIssueCommentCreatedEvent.Repository), Repository()),
            (nameof(WebhookIssueCommentCreatedEvent.Sender), User("active-contributor")));

        await processor.ProcessIssueCommentAsync(commentEvent, IssueCommentAction.Created);

        Assert.Contains($"remove:{GitHubLabels.StatusStale}", github.LabelOperations);
    }

    [Fact]
    public async Task NonPrIssue_WhenBotCommentsOnStaleIssue_DoesNotRemoveStatusStale()
    {
        var github = new FakeGitHubService();
        var processor = CreateFullProcessor(github);

        var issue = Create<WebhookIssue>(
            (nameof(WebhookIssue.Number), 102L),
            (nameof(WebhookIssue.Title), "Stale Issue"),
            (nameof(WebhookIssue.User), User("issue-creator")),
            (nameof(WebhookIssue.PullRequest), null),
            (nameof(WebhookIssue.Labels), Labels(new[] { GitHubLabels.StatusStale })));

        // User name ends with [bot] or matches whitelist
        var botUser = User("ci-bot");

        var commentEvent = Create<WebhookIssueCommentCreatedEvent>(
            (nameof(WebhookIssueCommentCreatedEvent.Issue), issue),
            (nameof(WebhookIssueCommentCreatedEvent.Repository), Repository()),
            (nameof(WebhookIssueCommentCreatedEvent.Sender), botUser));

        await processor.ProcessIssueCommentAsync(commentEvent, IssueCommentAction.Created);

        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task NonPrIssue_WhenSenderMissing_ReturnsEarlyWithoutRemovingLabel()
    {
        var github = new FakeGitHubService();
        var processor = CreateFullProcessor(github);

        var issue = Create<WebhookIssue>(
            (nameof(WebhookIssue.Number), 103L),
            (nameof(WebhookIssue.Title), "Stale Issue"),
            (nameof(WebhookIssue.User), User("issue-creator")),
            (nameof(WebhookIssue.PullRequest), null),
            (nameof(WebhookIssue.Labels), Labels(new[] { GitHubLabels.StatusStale })));

        var commentEvent = Create<WebhookIssueCommentCreatedEvent>(
            (nameof(WebhookIssueCommentCreatedEvent.Issue), issue),
            (nameof(WebhookIssueCommentCreatedEvent.Repository), Repository()));

        await processor.ProcessIssueCommentAsync(commentEvent, IssueCommentAction.Created);

        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task ProcessPullRequestReviewComment_WhenHumanReviewerComments_RemovesNewAndStatusStaleLabels()
    {
        var github = new FakeGitHubService();
        var processor = CreateFullProcessor(github);

        var repo = Create<WebhookRepository>(
            (nameof(WebhookRepository.Name), "openRuyi"),
            (nameof(WebhookRepository.Owner), User("openRuyi-Project")));

        var head = Create<Octokit.Webhooks.Models.SimplePullRequestHead>((nameof(Octokit.Webhooks.Models.SimplePullRequestHead.Sha), "sha123"));
        var @base = Create<Octokit.Webhooks.Models.SimplePullRequestBase>((nameof(Octokit.Webhooks.Models.SimplePullRequestBase.Ref), "main"));

        var pr = Create<WebhookSimplePullRequest>(
            (nameof(WebhookSimplePullRequest.Number), 150L),
            (nameof(WebhookSimplePullRequest.Title), "Feature PR"),
            (nameof(WebhookSimplePullRequest.User), User("contributor-alice")),
            (nameof(WebhookSimplePullRequest.Head), head),
            (nameof(WebhookSimplePullRequest.Base), @base),
            (nameof(WebhookSimplePullRequest.Draft), false),
            (nameof(WebhookSimplePullRequest.Labels), Labels(new[] { GitHubLabels.StatusNew, GitHubLabels.StatusStale })));

        var comment = Create<Octokit.Webhooks.Models.PullRequestReviewComment>(
            (nameof(Octokit.Webhooks.Models.PullRequestReviewComment.Body), "Please check this diff line"),
            (nameof(Octokit.Webhooks.Models.PullRequestReviewComment.User), User("reviewer-bob")));

        var reviewCommentEvent = Create<Octokit.Webhooks.Events.PullRequestReviewComment.PullRequestReviewCommentCreatedEvent>(
            (nameof(Octokit.Webhooks.Events.PullRequestReviewComment.PullRequestReviewCommentCreatedEvent.Repository), repo),
            (nameof(Octokit.Webhooks.Events.PullRequestReviewComment.PullRequestReviewCommentCreatedEvent.PullRequest), pr),
            (nameof(Octokit.Webhooks.Events.PullRequestReviewComment.PullRequestReviewCommentCreatedEvent.Comment), comment),
            (nameof(Octokit.Webhooks.Events.PullRequestReviewComment.PullRequestReviewCommentCreatedEvent.Sender), User("reviewer-bob")));

        await processor.ProcessPullRequestReviewCommentAsync(
            reviewCommentEvent,
            Octokit.Webhooks.Events.PullRequestReviewComment.PullRequestReviewCommentAction.Created);

        Assert.Contains($"remove:{GitHubLabels.StatusNew}", github.LabelOperations);
        Assert.Contains($"remove:{GitHubLabels.StatusStale}", github.LabelOperations);
    }

    #endregion

    #region WorkflowRun ABI Diff Pipeline End-to-End Tests

    [Fact]
    public async Task ProcessWorkflowRun_SuccessWithBreakingAbiChange_ExecutesPipelineAndAppliesImpactLabels()
    {
        var github = new FakeGitHubService();
        github.RemoteLabels.Add(GitHubLabels.WorkflowReadyForReview);

        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_abi_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpm = Path.Combine(tempDir, "libgpg-error-1.61-999.or.x86_64.rpm");
        var baselineRpm = Path.Combine(tempDir, "libgpg-error-baseline.rpm");
        await File.WriteAllBytesAsync(prRpm, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllTextAsync(baselineRpm, "dummy-baseline-data");

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 888L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpm }));

            artifactService.DownloadBaselineRpmAsync("libgpg-error", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baselineRpm));

            abiDiffService.CompareRpmsAsync(baselineRpm, prRpm, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(
                    Succeeded: true,
                    HasAbiChange: true,
                    IsBreakingChange: true,
                    Details: "SONAME changed; 2 removed functions")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(888L, "success", 42);

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            await artifactService.Received(1).DownloadRunRpmArtifactsAsync("owner", "repo", 888L, Arg.Any<string>(), Arg.Any<CancellationToken>());
            await artifactService.Received(1).DownloadBaselineRpmAsync("libgpg-error", Arg.Any<string>(), "x86_64", Arg.Any<CancellationToken>());
            await abiDiffService.Received(1).CompareRpmsAsync(baselineRpm, prRpm, Arg.Any<CancellationToken>());

            Assert.Contains($"add:{GitHubLabels.ImpactAbi}", github.LabelOperations);
            Assert.Contains($"add:{GitHubLabels.ImpactBreakingChange}", github.LabelOperations);
            Assert.Contains(github.CreatedComments, c => c.IssueNumber == 42 && c.Comment.Contains("ABI Breaking Change Detected"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ProcessWorkflowRun_WithDebuginfoArtifacts_PassesDebuginfoToAbiDiffService()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_abi_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var prRpm = Path.Combine(tempDir, "pcre2-10.49-999.or.x86_64.rpm");
            var prDebuginfo = Path.Combine(tempDir, "pcre2-debuginfo-10.49-999.or.x86_64.rpm");
            await File.WriteAllBytesAsync(prRpm, SyntheticRpmBytesWithSharedLib);
            await File.WriteAllBytesAsync(prDebuginfo, new byte[] { 0x01, 0x02 });

            var baselineRpm = Path.Combine(tempDir, "pcre2-baseline.rpm");
            var baselineDebuginfo = Path.Combine(tempDir, "pcre2-debuginfo-baseline.rpm");
            await File.WriteAllBytesAsync(baselineRpm, SyntheticRpmBytesWithSharedLib);
            await File.WriteAllBytesAsync(baselineDebuginfo, new byte[] { 0x03, 0x04 });

            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 999L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(new List<string> { prRpm, prDebuginfo });

            artifactService.DownloadBaselineRpmAsync("pcre2", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(baselineRpm);

            artifactService.DownloadBaselineDebuginfoRpmAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(baselineDebuginfo);

            abiDiffService.CompareRpmsAsync(baselineRpm, prRpm, baselineDebuginfo, prDebuginfo, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(
                    Succeeded: true,
                    HasAbiChange: false,
                    IsBreakingChange: false,
                    Details: "Clean with DWARF")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(999L, "success", 43);

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            await abiDiffService.Received(1).CompareRpmsAsync(baselineRpm, prRpm, baselineDebuginfo, prDebuginfo, Arg.Any<CancellationToken>());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ProcessWorkflowRun_WithoutDebuginfo_DoesNotQueryBaselineDebuginfo()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_nodebug_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            var prRpm = Path.Combine(tempDir, "pcre2-10.49-999.or.x86_64.rpm");
            await File.WriteAllBytesAsync(prRpm, SyntheticRpmBytesWithSharedLib);

            var baselineRpm = Path.Combine(tempDir, "pcre2-baseline.rpm");
            await File.WriteAllBytesAsync(baselineRpm, SyntheticRpmBytesWithSharedLib);

            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 999L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(new List<string> { prRpm });

            artifactService.DownloadBaselineRpmAsync("pcre2", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(baselineRpm);

            abiDiffService.CompareRpmsAsync(baselineRpm, prRpm, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(
                    Succeeded: true,
                    HasAbiChange: false,
                    IsBreakingChange: false,
                    Details: "Clean")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(999L, "success", 43);

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            // Verify baseline debuginfo was NOT queried since PR had no debuginfo
            await artifactService.DidNotReceiveWithAnyArgs().DownloadBaselineDebuginfoRpmAsync(default!, default!, default, default);
            await abiDiffService.Received(1).CompareRpmsAsync(baselineRpm, prRpm, Arg.Any<CancellationToken>());
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ProcessWorkflowRun_FailedConclusion_SkipsAbiAnalysis()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
        var payload = CreateWorkflowRunEvent(888L, "failure", 42);

        await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

        await artifactService.DidNotReceive().DownloadRunRpmArtifactsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await abiDiffService.DidNotReceive().CompareRpmsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task ProcessWorkflowRun_NoAbiChange_DoesNotAddImpactLabels()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_abi_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpm = Path.Combine(tempDir, "libgpg-error-1.61-999.or.x86_64.rpm");
        var baselineRpm = Path.Combine(tempDir, "libgpg-error-baseline.rpm");
        await File.WriteAllBytesAsync(prRpm, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllTextAsync(baselineRpm, "dummy-baseline-data");

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 888L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpm }));

            artifactService.DownloadBaselineRpmAsync("libgpg-error", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baselineRpm));

            abiDiffService.CompareRpmsAsync(baselineRpm, prRpm, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(
                    Succeeded: true,
                    HasAbiChange: false,
                    IsBreakingChange: false,
                    Details: "No ABI changes detected")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(888L, "success", 42);

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            await artifactService.Received(1).DownloadRunRpmArtifactsAsync("owner", "repo", 888L, Arg.Any<string>(), Arg.Any<CancellationToken>());
            await abiDiffService.Received(1).CompareRpmsAsync(baselineRpm, prRpm, Arg.Any<CancellationToken>());

            Assert.DoesNotContain($"add:{GitHubLabels.ImpactAbi}", github.LabelOperations);
            Assert.DoesNotContain($"add:{GitHubLabels.ImpactBreakingChange}", github.LabelOperations);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ProcessWorkflowRun_SuccessWithNoAbiChange_ClearsExistingImpactLabels()
    {
        var github = new FakeGitHubService();
        github.RemoteLabels.Add(GitHubLabels.ImpactAbi);
        github.RemoteLabels.Add(GitHubLabels.ImpactBreakingChange);

        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_abi_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpm = Path.Combine(tempDir, "libgpg-error-1.61-999.or.x86_64.rpm");
        var baselineRpm = Path.Combine(tempDir, "libgpg-error-baseline.rpm");
        await File.WriteAllBytesAsync(prRpm, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllTextAsync(baselineRpm, "dummy-baseline-data");

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 888L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpm }));

            artifactService.DownloadBaselineRpmAsync("libgpg-error", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baselineRpm));

            abiDiffService.CompareRpmsAsync(baselineRpm, prRpm, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(
                    Succeeded: true,
                    HasAbiChange: false,
                    IsBreakingChange: false,
                    Details: "No ABI changes detected")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(888L, "success", 42);

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            Assert.Contains($"remove:{GitHubLabels.ImpactAbi}", github.LabelOperations);
            Assert.Contains($"remove:{GitHubLabels.ImpactBreakingChange}", github.LabelOperations);
            Assert.DoesNotContain($"add:{GitHubLabels.ImpactAbi}", github.LabelOperations);
            Assert.DoesNotContain($"add:{GitHubLabels.ImpactBreakingChange}", github.LabelOperations);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ProcessWorkflowRun_ArtifactsWithSourceRpmAndBinaryRpm_IgnoresSourceRpmAndProcessesBinaryRpm()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_abi_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var srcRpm = Path.Combine(tempDir, "Catch2-3.14.0-999.or.src.rpm");
        var binRpm = Path.Combine(tempDir, "Catch2-3.14.0-999.or.x86_64.rpm");
        var baselineRpm = Path.Combine(tempDir, "Catch2-baseline.rpm");

        await File.WriteAllTextAsync(srcRpm, "dummy-src-data");
        await File.WriteAllBytesAsync(binRpm, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllTextAsync(baselineRpm, "dummy-baseline-data");

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 888L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { srcRpm, binRpm }));

            artifactService.DownloadBaselineRpmAsync("Catch2", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baselineRpm));

            abiDiffService.CompareRpmsAsync(baselineRpm, binRpm, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(
                    Succeeded: true,
                    HasAbiChange: false,
                    IsBreakingChange: false,
                    Details: "No ABI changes detected")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(888L, "success", 42);

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            // Verify src.rpm was NEVER compared
            await abiDiffService.DidNotReceive().CompareRpmsAsync(Arg.Any<string>(), srcRpm, Arg.Any<CancellationToken>());
            // Verify binary RPM was compared exactly once
            await abiDiffService.Received(1).CompareRpmsAsync(baselineRpm, binRpm, Arg.Any<CancellationToken>());

            // Must NOT fail or add StatusAbiUnverified
            Assert.DoesNotContain($"add:{GitHubLabels.StatusAbiUnverified}", github.LabelOperations);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ProcessWorkflowRun_UnparseableRpm_RecordsIncompleteAnalysisAndAddsFailedLabel()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_unparseable_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpm = Path.Combine(tempDir, "corrupted-1.0.0.x86_64.rpm");
        await File.WriteAllTextAsync(prRpm, "corrupted-non-rpm-data");

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 888L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpm }));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(888L, "success", 42);

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            // Baseline download and ABI diff must NOT be attempted for unparseable package
            await artifactService.DidNotReceiveWithAnyArgs().DownloadBaselineRpmAsync(default!, default!, default, default);
            await abiDiffService.DidNotReceive().CompareRpmsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

            // Fail-closed: Must add Status: ABI Unverified
            Assert.Contains($"add:{GitHubLabels.StatusAbiUnverified}", github.LabelOperations);
            Assert.Contains(github.CreatedComments, c => c.IssueNumber == 42 && c.Comment.Contains("could not be parsed"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessWorkflowRun_RpmWithoutSharedLibraries_SkippedWithoutBaselineDownload()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_nosolib_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpm = Path.Combine(tempDir, "doc-only-1.0.0.x86_64.rpm");
        await File.WriteAllBytesAsync(prRpm, SyntheticRpmBytesWithoutSharedLib);

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 888L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpm }));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(888L, "success", 42);

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            // Pre-scan skips the package: no baseline download or comparison is invoked
            await artifactService.DidNotReceiveWithAnyArgs().DownloadBaselineRpmAsync(default!, default!, default, default);
            await abiDiffService.DidNotReceive().CompareRpmsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

            // No impact labels should be added
            Assert.Empty(github.LabelOperations);
            Assert.Empty(github.CreatedComments);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessWorkflowRun_WhenPullRequestNotFound_LogsWarningAndSkips()
    {
        var github = new FakeGitHubService { ReturnNullPullRequest = true };
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
        var payload = CreateWorkflowRunEvent(888L, "success", 42);

        await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

        Assert.Empty(github.LabelOperations);
    }

    private static WorkflowRunCompletedEvent CreateWorkflowRunEvent(
        long runId,
        string conclusion,
        int prNumber,
        string owner = "owner",
        string repoName = "repo",
        string? headSha = null,
        string? workflowName = "build")
    {
        var repo = Create<WebhookRepository>(
            (nameof(WebhookRepository.Name), repoName),
            (nameof(WebhookRepository.Owner), User(owner)));

        var pr = Create<Octokit.Webhooks.Models.WorkflowPullRequest>(
            (nameof(Octokit.Webhooks.Models.WorkflowPullRequest.Number), (object)(long)prNumber));

        var conc = string.Equals(conclusion, "success", StringComparison.OrdinalIgnoreCase)
            ? WorkflowRunConclusion.Success
            : WorkflowRunConclusion.Failure;

        var workflowRun = Create<Octokit.Webhooks.Models.WorkflowRun>(
            (nameof(Octokit.Webhooks.Models.WorkflowRun.Id), (object)runId),
            (nameof(Octokit.Webhooks.Models.WorkflowRun.Name), (object?)workflowName),
            (nameof(Octokit.Webhooks.Models.WorkflowRun.Conclusion), (object)new Octokit.Webhooks.Extensions.StringEnum<WorkflowRunConclusion>(conc)),
            (nameof(Octokit.Webhooks.Models.WorkflowRun.HeadSha), (object?)headSha),
            (nameof(Octokit.Webhooks.Models.WorkflowRun.PullRequests), (object)new[] { pr }));

        return Create<WorkflowRunCompletedEvent>(
            (nameof(WorkflowRunCompletedEvent.WorkflowRun), workflowRun),
            (nameof(WorkflowRunCompletedEvent.Repository), repo),
            (nameof(WorkflowRunCompletedEvent.Sender), User("github-actions[bot]")));
    }

    private static TestGitHubWebhookProcessor CreateAbiProcessor(
        FakeGitHubService github,
        IArtifactService? artifactService = null,
        IAbiDiffService? abiDiffService = null,
        IWebhookDispatcher? dispatcher = null,
        IOpenPullRequestInventoryGateway? prInventoryGateway = null)
    {
        var config = new ConfigurationManager
        {
            ["GitHubApp:TeamName"] = "captains"
        };

        var mutexEngine = new abaci_bot.Pipelines.LabelMutexEngine();
        var abiModule = new AbiComplianceModule(
            abiDiffService ?? Substitute.For<IAbiDiffService>(),
            Microsoft.Extensions.Options.Options.Create(new abaci_bot.Options.AbiComplianceOptions()));

        var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(new abaci_bot.Pipelines.IPullRequestModule[] { abiModule }, mutexEngine, github);
        var lockManager = new abaci_bot.Pipelines.PullRequestLockManager();

        return new TestGitHubWebhookProcessor(
            github,
            config,
            pipeline,
            lockManager,
            mutexEngine,
            artifactService,
            abiDiffService,
            dispatcher: dispatcher,
            prInventoryGateway: prInventoryGateway);
    }

    #endregion

    private static PullRequestLabeledEvent LabeledEvent(string labelName, IReadOnlyList<string>? labels = null)
    {
        var pullRequest = PullRequest(labels: labels);
        return Create<PullRequestLabeledEvent>(
            (nameof(PullRequestLabeledEvent.Number), pullRequest.Number),
            (nameof(PullRequestLabeledEvent.PullRequest), pullRequest),
            (nameof(PullRequestLabeledEvent.Repository), Repository()),
            (nameof(PullRequestLabeledEvent.Sender), User("maintainer")),
            (nameof(PullRequestLabeledEvent.Label), Label(labelName)));
    }

    private static PullRequestUnlabeledEvent UnlabeledEvent(string labelName)
    {
        var pullRequest = PullRequest();
        return Create<PullRequestUnlabeledEvent>(
            (nameof(PullRequestUnlabeledEvent.Number), pullRequest.Number),
            (nameof(PullRequestUnlabeledEvent.PullRequest), pullRequest),
            (nameof(PullRequestUnlabeledEvent.Repository), Repository()),
            (nameof(PullRequestUnlabeledEvent.Sender), User("maintainer")),
            (nameof(PullRequestUnlabeledEvent.Label), Label(labelName)));
    }

    private static T CreatePREvent<T>(
        string title = "Ready PR",
        string? body = "",
        bool draft = false,
        bool? merged = null,
        IReadOnlyList<string>? labels = null,
        WebhookRepository? repository = null)
        where T : PullRequestEvent
    {
        var repo = repository ?? Repository();
        var pullRequest = PullRequest(labels: labels, title: title, body: body, draft: draft, merged: merged);
        return Create<T>(
            (nameof(PullRequestEvent.Number), pullRequest.Number),
            (nameof(PullRequestEvent.PullRequest), pullRequest),
            (nameof(PullRequestEvent.Repository), repo),
            (nameof(PullRequestEvent.Sender), User("contributor")));
    }

    private static WebhookIssueCommentCreatedEvent IssueCommentEvent(
        string? author,
        string sender,
        string title = "Ready PR",
        bool draft = false,
        IReadOnlyList<string>? labels = null)
    {
        var user = author != null ? User(author) : null;
        var issue = Create<WebhookIssue>(
            (nameof(WebhookIssue.Number), 1L),
            (nameof(WebhookIssue.Title), title),
            (nameof(WebhookIssue.User), user),
            (nameof(WebhookIssue.PullRequest), Create<WebhookIssuePullRequest>()),
            (nameof(WebhookIssue.Labels), Labels(labels)));

        return Create<WebhookIssueCommentCreatedEvent>(
            (nameof(WebhookIssueCommentCreatedEvent.Issue), issue),
            (nameof(WebhookIssueCommentCreatedEvent.Repository), Repository()),
            (nameof(WebhookIssueCommentCreatedEvent.Sender), User(sender)));
    }

    private static WebhookPullRequestReviewEvent PullRequestReviewEvent(string author, string sender, IReadOnlyList<string>? labels = null)
    {
        var pullRequest = Create<WebhookSimplePullRequest>(
            (nameof(WebhookSimplePullRequest.Number), 1L),
            (nameof(WebhookSimplePullRequest.Title), "Ready PR"),
            (nameof(WebhookSimplePullRequest.User), User(author)),
            (nameof(WebhookSimplePullRequest.Labels), Labels(labels)));

        return Create<WebhookPullRequestReviewSubmittedEvent>(
            (nameof(WebhookPullRequestReviewSubmittedEvent.PullRequest), pullRequest),
            (nameof(WebhookPullRequestReviewSubmittedEvent.Repository), Repository()),
            (nameof(WebhookPullRequestReviewSubmittedEvent.Sender), User(sender)));
    }

    private static WebhookPullRequest PullRequest(
        IReadOnlyList<string>? labels = null,
        string title = "Ready PR",
        string? body = "",
        bool draft = false,
        bool? merged = null)
    {
        var head = Create<WebhookPullRequestHead>(
            (nameof(WebhookPullRequestHead.Sha), "head-sha"));

        return Create<WebhookPullRequest>(
            (nameof(WebhookPullRequest.Number), 1L),
            (nameof(WebhookPullRequest.Title), title),
            (nameof(WebhookPullRequest.Body), body),
            (nameof(WebhookPullRequest.Draft), draft),
            (nameof(WebhookPullRequest.Merged), merged),
            (nameof(WebhookPullRequest.Head), head),
            (nameof(WebhookPullRequest.User), User("contributor")),
            (nameof(WebhookPullRequest.Labels), Labels(labels)));
    }

    private static WebhookRepository Repository()
    {
        return Create<WebhookRepository>(
            (nameof(WebhookRepository.Name), "repo"),
            (nameof(WebhookRepository.Owner), User("owner")));
    }

    private static WebhookUser User(string login)
    {
        return Create<WebhookUser>(
            (nameof(WebhookUser.Login), login));
    }

    private static IReadOnlyList<WebhookLabel> Labels(IReadOnlyList<string>? names)
    {
        return names?.Select(Label).ToArray() ?? Array.Empty<WebhookLabel>();
    }

    private static WebhookLabel Label(string name)
    {
        return Create<WebhookLabel>(
            (nameof(WebhookLabel.Name), name));
    }

    private static OctokitPullRequestFile CreateOctokitFile(string filename, string status = "modified")
    {
        var file = (OctokitPullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(OctokitPullRequestFile));
        typeof(OctokitPullRequestFile).GetProperty(nameof(OctokitPullRequestFile.FileName))?.SetValue(file, filename);
        typeof(OctokitPullRequestFile).GetProperty(nameof(OctokitPullRequestFile.Status))?.SetValue(file, status);
        return file;
    }

    private static OctokitPullRequest CreateOctokitPullRequestWithUser(string login)
    {
        var user = (Octokit.User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.User));
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Login))?.SetValue(user, login);

        var pr = (OctokitPullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(OctokitPullRequest));
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.User))?.SetValue(pr, user);
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Labels))?.SetValue(pr, Array.Empty<Octokit.Label>());
        return pr;
    }

    private static T Create<T>(params (string PropertyName, object? Value)[] properties)
        where T : class
    {
        var instance = (T)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(T));

        foreach (var (propertyName, value) in properties)
        {
            typeof(T).GetProperty(propertyName)!.SetValue(instance, value);
        }

        return instance;
    }

    private sealed class TestGitHubWebhookProcessor : GitHubWebhookProcessor
    {
        private readonly IGitHubService _testGithub;

        public TestGitHubWebhookProcessor(IGitHubService github, IConfiguration config)
            : base(github, config)
        {
            _testGithub = github;
        }

        public TestGitHubWebhookProcessor(
            IGitHubService github,
            IConfiguration config,
            abaci_bot.Pipelines.PullRequestPipeline pipeline,
            abaci_bot.Pipelines.PullRequestLockManager lockManager,
            abaci_bot.Pipelines.LabelMutexEngine mutexEngine,
            IArtifactService? artifactService = null,
            IAbiDiffService? abiDiffService = null,
            TimeProvider? timeProvider = null,
            IBotIdentityProvider? botIdentity = null,
            IWebhookDispatcher? dispatcher = null,
            IOpenPullRequestInventoryGateway? prInventoryGateway = null,
            IWebhookInboxStore? inboxStore = null,
            RuntimeHealthState? runtimeHealth = null,
            IWebhookDeferredReplaySink? deferredReplaySink = null)
            : base(github, config, pipeline, lockManager, mutexEngine, artifactService: artifactService, abiDiffService: abiDiffService, timeProvider: timeProvider, botIdentity: botIdentity, dispatcher: dispatcher, prInventoryGateway: prInventoryGateway, inboxStore: inboxStore, runtimeHealth: runtimeHealth, deferredReplaySink: deferredReplaySink)
        {
            _testGithub = github;
        }

        public ValueTask ProcessWorkflowRunAsync(WorkflowRunEvent payload, WorkflowRunAction action)
        {
            return ProcessWorkflowRunWebhookAsync(null!, payload, action);
        }

        public ValueTask ProcessWorkflowRunAsync(WebhookHeaders? headers, WorkflowRunEvent payload, WorkflowRunAction action)
        {
            return ProcessWorkflowRunWebhookAsync(headers!, payload, action);
        }

        public ValueTask ProcessPullRequestAsync(PullRequestEvent payload, PullRequestAction action)
        {
            return ProcessPullRequestAsync(null, payload, action);
        }

        public ValueTask ProcessPullRequestAsync(WebhookHeaders? headers, PullRequestEvent payload, PullRequestAction action)
        {
            if (_testGithub is FakeGitHubService fake)
            {
                fake.SyncFromPayload(payload);
            }
            return ProcessPullRequestWebhookAsync(headers!, payload, action);
        }

        public ValueTask ProcessIssueCommentAsync(IssueCommentEvent payload, IssueCommentAction action)
        {
            if (_testGithub is FakeGitHubService fake)
            {
                fake.SyncFromComment(payload);
            }
            return ProcessIssueCommentWebhookAsync(null!, payload, action);
        }

        public ValueTask ProcessPullRequestReviewAsync(WebhookPullRequestReviewEvent payload, PullRequestReviewAction action)
        {
            if (_testGithub is FakeGitHubService fake)
            {
                fake.SyncFromReview(payload);
            }
            return ProcessPullRequestReviewWebhookAsync(null!, payload, action);
        }

        public ValueTask ProcessPullRequestReviewCommentAsync(Octokit.Webhooks.Events.PullRequestReviewCommentEvent payload, Octokit.Webhooks.Events.PullRequestReviewComment.PullRequestReviewCommentAction action)
        {
            if (_testGithub is FakeGitHubService fake)
            {
                fake.SyncFromReviewComment(payload);
            }
            return ProcessPullRequestReviewCommentWebhookAsync(null!, payload, action);
        }
    }

    private sealed class FakeGitHubService : IGitHubService
    {
        public List<string> LabelOperations { get; } = new();

        public HashSet<string> RemoteLabels { get; } = new(StringComparer.OrdinalIgnoreCase);

        public OctokitPullRequest PullRequest { get; set; } = new();

        public HashSet<string> TeamMembers { get; } = new(StringComparer.OrdinalIgnoreCase)
        {
            "captain"
        };

        public IReadOnlyList<OctokitPullRequestFile> PullRequestFiles { get; set; } = Array.Empty<OctokitPullRequestFile>();

        public string? AuthorEmail { get; set; }

        public bool ThrowOnGetAuthorEmail { get; set; }

        public bool ReturnNullPullRequest { get; set; }

        public Dictionary<string, string> FileContents { get; } = new(StringComparer.Ordinal);

        public void SyncFromPayload(PullRequestEvent payload)
        {
            if (payload.PullRequest != null)
            {
                var pr = (OctokitPullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(OctokitPullRequest));
                typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Draft))?.SetValue(pr, payload.PullRequest.Draft);
                typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Title))?.SetValue(pr, payload.PullRequest.Title);
                if (payload.PullRequest.Merged == true)
                {
                    typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.MergedAt))?.SetValue(pr, (DateTimeOffset?)DateTimeOffset.UtcNow);
                }
                var stateStr = payload.PullRequest.State?.StringValue ?? (payload is PullRequestClosedEvent ? "closed" : "open");
                typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.State))?.SetValue(pr, new Octokit.StringEnum<Octokit.ItemState>(string.Equals(stateStr, "closed", StringComparison.OrdinalIgnoreCase) ? Octokit.ItemState.Closed : Octokit.ItemState.Open));
                PullRequest = pr;

                if (payload.PullRequest.Labels != null && RemoteLabels.Count == 0)
                {
                    foreach (var l in payload.PullRequest.Labels)
                    {
                        if (!string.IsNullOrWhiteSpace(l.Name)) RemoteLabels.Add(l.Name);
                    }
                }

                if (payload is PullRequestLabeledEvent labeledEvt && labeledEvt.Label?.Name != null)
                {
                    RemoteLabels.Add(labeledEvt.Label.Name);
                }
                if (payload is PullRequestUnlabeledEvent unlabeledEvt && unlabeledEvt.Label?.Name != null)
                {
                    RemoteLabels.Remove(unlabeledEvt.Label.Name);
                }
            }
        }

        public void SyncFromReview(WebhookPullRequestReviewEvent payload)
        {
            if (payload.PullRequest != null)
            {
                var pr = (OctokitPullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(OctokitPullRequest));
                typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Title))?.SetValue(pr, payload.PullRequest.Title);
                typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Draft))?.SetValue(pr, PullRequest.Draft);
                PullRequest = pr;

                if (payload.PullRequest.Labels != null && RemoteLabels.Count == 0)
                {
                    foreach (var l in payload.PullRequest.Labels)
                    {
                        if (!string.IsNullOrWhiteSpace(l.Name)) RemoteLabels.Add(l.Name);
                    }
                }
            }
        }

        public void SyncFromComment(IssueCommentEvent payload)
        {
            if (payload.Issue != null)
            {
                if (payload.Issue.Labels != null && RemoteLabels.Count == 0)
                {
                    foreach (var l in payload.Issue.Labels)
                    {
                        if (!string.IsNullOrWhiteSpace(l.Name)) RemoteLabels.Add(l.Name);
                    }
                }
            }
        }

        public void SyncFromReviewComment(Octokit.Webhooks.Events.PullRequestReviewCommentEvent payload)
        {
            if (payload.PullRequest != null)
            {
                var pr = (OctokitPullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(OctokitPullRequest));
                typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Title))?.SetValue(pr, payload.PullRequest.Title);
                typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Draft))?.SetValue(pr, PullRequest.Draft);
                PullRequest = pr;

                if (payload.PullRequest.Labels != null && RemoteLabels.Count == 0)
                {
                    foreach (var l in payload.PullRequest.Labels)
                    {
                        if (!string.IsNullOrWhiteSpace(l.Name)) RemoteLabels.Add(l.Name);
                    }
                }
            }
        }

        public Task<IReadOnlyList<OctokitPullRequestFile>> GetPullRequestFilesAsync(
            string owner, string repo, int prNumber, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(PullRequestFiles);
        }

        public Task<string?> GetPullRequestAuthorEmailAsync(
            string owner, string repo, int prNumber, CancellationToken cancellationToken = default)
        {
            if (ThrowOnGetAuthorEmail)
                throw new InvalidOperationException("Simulated GitHub API error");
            return Task.FromResult(AuthorEmail);
        }

        public Task<string> GetFileContentAsync(
            string owner, string repo, string path, string sha, CancellationToken cancellationToken = default)
        {
            if (FileContents.TryGetValue(path, out var content))
                return Task.FromResult(content);
            return Task.FromResult("");
        }

        public Task AddLabelsAsync(
            string owner, string repo, int issueNumber, string[] labels, CancellationToken cancellationToken = default)
        {
            LabelOperations.AddRange(labels.Select(label => $"add:{label}"));
            foreach (var label in labels)
            {
                RemoteLabels.Add(label);
            }
            return Task.CompletedTask;
        }

        public Task RemoveLabelAsync(
            string owner, string repo, int issueNumber, string label, CancellationToken cancellationToken = default)
        {
            LabelOperations.Add($"remove:{label}");
            RemoteLabels.Remove(label);
            return Task.CompletedTask;
        }

        public Task<HashSet<string>> GetTeamMembersAsync(
            string owner, string teamName, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(TeamMembers);
        }

        public Task<OctokitPullRequest?> GetPullRequestAsync(
            string owner, string repo, int prNumber, CancellationToken cancellationToken = default)
        {
            if (ReturnNullPullRequest)
            {
                return Task.FromResult<OctokitPullRequest?>(null);
            }

            if (PullRequest != null && PullRequest.Head != null)
            {
                if (PullRequest.Labels == null || PullRequest.Labels.Count == 0)
                {
                    var prLabels = RemoteLabels.Select(name =>
                    {
                        var l = (Octokit.Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Label));
                        typeof(Octokit.Label).GetProperty(nameof(Octokit.Label.Name))?.SetValue(l, name);
                        return l;
                    }).ToArray();
                    typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Labels))?.SetValue(PullRequest, prLabels);
                }
                return Task.FromResult<OctokitPullRequest?>(PullRequest);
            }

            var pr = (OctokitPullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(OctokitPullRequest));
            var labelObjs = RemoteLabels.Select(name =>
            {
                var l = (Octokit.Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Label));
                typeof(Octokit.Label).GetProperty(nameof(Octokit.Label.Name))?.SetValue(l, name);
                return l;
            }).ToArray();
            typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Number))?.SetValue(pr, prNumber);
            typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Labels))?.SetValue(pr, labelObjs);
            typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Draft))?.SetValue(pr, PullRequest?.Draft ?? false);
            if (PullRequest?.Merged == true)
            {
                typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.MergedAt))?.SetValue(pr, (DateTimeOffset?)DateTimeOffset.UtcNow);
            }
            typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.State))?.SetValue(pr, PullRequest?.State);
            typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Title))?.SetValue(pr, PullRequest?.Title);
            return Task.FromResult<OctokitPullRequest?>(pr);
        }

        public List<int> ClosedIssues { get; } = new();
        public List<(int IssueNumber, string Comment)> CreatedComments { get; } = new();
        public List<Octokit.Issue> StaleCandidates { get; set; } = new();
        public Dictionary<int, Octokit.Issue> RemoteIssues { get; } = new();
        public int? RemainingRateLimit { get; set; } = 5000;
        public int? RemainingSearchRateLimit { get; set; } = 30;

        public Task<Octokit.Issue?> GetIssueAsync(string owner, string repo, int number, CancellationToken ct = default)
        {
            if (RemoteIssues.TryGetValue(number, out var issue))
            {
                return Task.FromResult<Octokit.Issue?>(issue);
            }

            var candidate = StaleCandidates.FirstOrDefault(c => c.Number == number);
            return Task.FromResult<Octokit.Issue?>(candidate);
        }

        public Task<IReadOnlyList<Octokit.Issue>> SearchStaleCandidatesAsync(
            string owner, string repo, DateTimeOffset updatedBefore, bool isPr, string? labelFilter = null, CancellationToken ct = default)
        {
            return Task.FromResult<IReadOnlyList<Octokit.Issue>>(StaleCandidates);
        }

        public Task CloseIssueAsync(string owner, string repo, int number, CancellationToken ct = default)
        {
            ClosedIssues.Add(number);
            return Task.CompletedTask;
        }

        public Task<Octokit.Issue> CreateIssueAsync(
            string owner, string repo, string title, string body, string[]? labels = null, CancellationToken ct = default)
        {
            var issue = (Octokit.Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Issue));
            typeof(Octokit.Issue).GetProperty(nameof(Octokit.Issue.Number))?.SetValue(issue, 999);
            typeof(Octokit.Issue).GetProperty(nameof(Octokit.Issue.Title))?.SetValue(issue, title);
            typeof(Octokit.Issue).GetProperty(nameof(Octokit.Issue.Body))?.SetValue(issue, body);
            return Task.FromResult(issue);
        }

        public Task<Octokit.Issue> UpdateIssueAsync(
            string owner, string repo, int number, string title, string body, CancellationToken ct = default)
        {
            var issue = (Octokit.Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Issue));
            typeof(Octokit.Issue).GetProperty(nameof(Octokit.Issue.Number))?.SetValue(issue, number);
            typeof(Octokit.Issue).GetProperty(nameof(Octokit.Issue.Title))?.SetValue(issue, title);
            typeof(Octokit.Issue).GetProperty(nameof(Octokit.Issue.Body))?.SetValue(issue, body);
            return Task.FromResult(issue);
        }

        public Task CreateCommentAsync(string owner, string repo, int number, string comment, CancellationToken ct = default)
        {
            CreatedComments.Add((number, comment));
            return Task.CompletedTask;
        }

        public Task UpdateCommentAsync(string owner, string repo, long commentId, string comment, CancellationToken ct = default)
        {
            return Task.CompletedTask;
        }

        public Task<GitHubRateLimitSnapshot> GetRateLimitSnapshotAsync(CancellationToken ct = default)
        {
            return Task.FromResult(new GitHubRateLimitSnapshot(RemainingRateLimit, null, RemainingSearchRateLimit, null));
        }

        public Task<IReadOnlyList<(long Id, string Name, long SizeInBytes)>> ListWorkflowRunArtifactsAsync(
            string owner, string repo, long runId, CancellationToken ct = default)
        {
            return Task.FromResult<IReadOnlyList<(long Id, string Name, long SizeInBytes)>>(Array.Empty<(long Id, string Name, long SizeInBytes)>());
        }

        public Task<Stream> DownloadArtifactZipStreamAsync(
            string owner, string repo, long artifactId, CancellationToken ct = default)
        {
            return Task.FromResult<Stream>(new MemoryStream());
        }

        public Task<string?> GetRefShaAsync(
            string owner, string repo, string branchName, CancellationToken ct = default)
        {
            return Task.FromResult<string?>("dummy_ref_sha");
        }

        public Task CreateOrUpdateRefAsync(
            string owner, string repo, string branchName, string commitSha, bool force = true, CancellationToken ct = default)
        {
            return Task.CompletedTask;
        }

        public Task DeleteRefAsync(
            string owner, string repo, string branchName, CancellationToken ct = default)
        {
            return Task.CompletedTask;
        }

        public Task<string> UpdateFileContentAsync(
            string owner, string repo, string path, string message, string content, string branch, CancellationToken ct = default)
        {
            FileContents[path] = content;
            return Task.FromResult("dummy_commit_sha");
        }

        public Task<Octokit.PullRequest?> FindOpenPullRequestByHeadAsync(
            string owner, string repo, string headBranch, CancellationToken ct = default)
        {
            return Task.FromResult<Octokit.PullRequest?>(null);
        }

        public Task<Octokit.PullRequest> CreatePullRequestAsync(
            string owner, string repo, string title, string head, string baseBranch, string body, CancellationToken ct = default)
        {
            return Task.FromResult(PullRequest);
        }

        public Task<Octokit.PullRequest> UpdatePullRequestAsync(
            string owner, string repo, int prNumber, string title, string body, CancellationToken ct = default)
        {
            return Task.FromResult(PullRequest);
        }

        public Task<Stream> DownloadArtifactAsync(
            string owner, string repo, long artifactId, CancellationToken ct = default)
        {
            return Task.FromResult<Stream>(new MemoryStream());
        }

        public Task<IReadOnlyList<Octokit.WorkflowRun>> ListWorkflowRunsAsync(
            string owner, string repo, string? branch = null, CancellationToken ct = default)
        {
            return Task.FromResult<IReadOnlyList<Octokit.WorkflowRun>>(Array.Empty<Octokit.WorkflowRun>());
        }

        public Task<IReadOnlyList<Octokit.PullRequest>> SearchMergedPullRequestsAsync(
            string owner, string repo, string author, DateTimeOffset updatedAfter, CancellationToken ct = default)
        {
            return Task.FromResult<IReadOnlyList<Octokit.PullRequest>>(Array.Empty<Octokit.PullRequest>());
        }

        public Task<BranchCommitInfo?> GetBranchLatestCommitAsync(
            string owner, string repo, string branch, CancellationToken ct = default)
        {
            return Task.FromResult<BranchCommitInfo?>(new BranchCommitInfo(
                "dummy_sha", "commit message", "aqua-rium", "bot@openruyi.org", "web-flow", "noreply@github.com"));
        }

        public Task<IReadOnlyList<Octokit.IssueComment>> GetIssueCommentsAsync(
            string owner, string repo, int number, CancellationToken ct = default)
        {
            return Task.FromResult<IReadOnlyList<Octokit.IssueComment>>(Array.Empty<Octokit.IssueComment>());
        }

        public Task<Octokit.TreeResponse?> GetTreeRecursiveAsync(
            string owner, string repo, string branchOrSha, CancellationToken ct = default)
        {
            return Task.FromResult<Octokit.TreeResponse?>(null);
        }

        public Task<IReadOnlyList<Octokit.Artifact>> ListWorkflowArtifactsAsync(
            string owner, string repo, long runId, CancellationToken ct = default)
        {
            return Task.FromResult<IReadOnlyList<Octokit.Artifact>>(Array.Empty<Octokit.Artifact>());
        }

        public Task EnsureLabelsExistAsync(
            string owner, string repo, IEnumerable<(string Name, string Color, string Description)> labels, CancellationToken ct = default)
        {
            return Task.CompletedTask;
        }

        public List<Octokit.Milestone> Milestones { get; } = new();
        public List<(int PrNumber, int? MilestoneNumber)> MilestoneAssignments { get; } = new();
        public List<Octokit.Issue> MergedPullRequestsWithoutMilestone { get; set; } = new();
        public HashSet<int> LockedIssues { get; } = new();
        public List<long> MinimizedComments { get; } = new();
        public HashSet<int> ArchivedPullRequests { get; } = new();
        public List<Octokit.Issue> ClosedPullRequests { get; set; } = new();

        public Task<IReadOnlyList<Octokit.Milestone>> GetMilestonesAsync(
            string owner, string repo, Octokit.ItemStateFilter state = Octokit.ItemStateFilter.Open, CancellationToken ct = default)
        {
            return Task.FromResult<IReadOnlyList<Octokit.Milestone>>(Milestones);
        }

        public Task<Octokit.Milestone> CreateMilestoneAsync(
            string owner, string repo, string title, DateTimeOffset? dueOn = null, string? description = null, CancellationToken ct = default)
        {
            var ms = (Octokit.Milestone)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Milestone));
            typeof(Octokit.Milestone).GetProperty(nameof(Octokit.Milestone.Number))?.SetValue(ms, Milestones.Count + 1);
            typeof(Octokit.Milestone).GetProperty(nameof(Octokit.Milestone.Title))?.SetValue(ms, title);
            typeof(Octokit.Milestone).GetProperty(nameof(Octokit.Milestone.DueOn))?.SetValue(ms, dueOn);
            typeof(Octokit.Milestone).GetProperty(nameof(Octokit.Milestone.Description))?.SetValue(ms, description);
            Milestones.Add(ms);
            return Task.FromResult(ms);
        }

        public Task<Octokit.Milestone> UpdateMilestoneAsync(
            string owner, string repo, int milestoneNumber, string title, DateTimeOffset? dueOn = null, CancellationToken ct = default)
        {
            var ms = Milestones.FirstOrDefault(m => m.Number == milestoneNumber);
            if (ms != null)
            {
                typeof(Octokit.Milestone).GetProperty(nameof(Octokit.Milestone.Title))?.SetValue(ms, title);
                typeof(Octokit.Milestone).GetProperty(nameof(Octokit.Milestone.DueOn))?.SetValue(ms, dueOn);
            }
            return Task.FromResult(ms ?? (Octokit.Milestone)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Milestone)));
        }

        public Task SetIssueMilestoneAsync(
            string owner, string repo, int issueNumber, int? milestoneNumber, CancellationToken ct = default)
        {
            MilestoneAssignments.Add((issueNumber, milestoneNumber));
            return Task.CompletedTask;
        }

        public Task<GitHubSearchPageResult<Octokit.Issue>> SearchMergedPullRequestsWithoutMilestoneAsync(
            string owner, string repo, DateTimeOffset mergedAfter, CancellationToken ct = default)
        {
            return Task.FromResult(new GitHubSearchPageResult<Octokit.Issue>(
                MergedPullRequestsWithoutMilestone,
                MergedPullRequestsWithoutMilestone.Count,
                false));
        }

        public Task LockIssueAsync(
            string owner, string repo, int issueNumber, Octokit.LockReason? lockReason = null, CancellationToken ct = default)
        {
            LockedIssues.Add(issueNumber);
            return Task.CompletedTask;
        }

        public Task UnlockIssueAsync(
            string owner, string repo, int issueNumber, CancellationToken ct = default)
        {
            LockedIssues.Remove(issueNumber);
            return Task.CompletedTask;
        }

        public Task<bool> IsIssueLockedAsync(
            string owner, string repo, int issueNumber, CancellationToken ct = default)
        {
            return Task.FromResult(LockedIssues.Contains(issueNumber));
        }

        public Task<bool> MinimizeCommentAsync(
            string owner, string repo, long commentId, string? commentNodeId = null, string classifier = "SPAM", CancellationToken ct = default)
        {
            MinimizedComments.Add(commentId);
            return Task.FromResult(true);
        }

        public Task ArchivePullRequestAsync(
            string owner, string repo, int prNumber, string? pullRequestNodeId = null, CancellationToken ct = default)
        {
            ArchivedPullRequests.Add(prNumber);
            return Task.CompletedTask;
        }

        public Task UnarchivePullRequestAsync(
            string owner, string repo, int prNumber, string? pullRequestNodeId = null, CancellationToken ct = default)
        {
            ArchivedPullRequests.Remove(prNumber);
            return Task.CompletedTask;
        }

        public Task<GitHubSearchPageResult<Octokit.Issue>> SearchClosedPullRequestsAsync(
            string owner, string repo, DateTimeOffset closedBefore, CancellationToken ct = default)
        {
            return Task.FromResult(new GitHubSearchPageResult<Octokit.Issue>(
                ClosedPullRequests,
                ClosedPullRequests.Count,
                false));
        }
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_OutdatedHeadSha_SkipsProcessingToPreventStaleOverwrite()
    {
        var github = new FakeGitHubService();
        var fullPr = CreateOctokitPullRequestWithUser("author");
        typeof(Octokit.PullRequest).GetProperty(nameof(Octokit.PullRequest.Number))?.SetValue(fullPr, 42);
        var head = (Octokit.GitReference)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.GitReference));
        typeof(Octokit.GitReference).GetProperty(nameof(Octokit.GitReference.Sha))?.SetValue(head, "new-commit-sha-456");
        typeof(Octokit.PullRequest).GetProperty(nameof(Octokit.PullRequest.Head))?.SetValue(fullPr, head);
        github.PullRequest = fullPr;

        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_sha_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpm = Path.Combine(tempDir, "pkg-1.0.rpm");
        var baseRpm = Path.Combine(tempDir, "pkg-base.rpm");
        await File.WriteAllBytesAsync(prRpm, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllTextAsync(baseRpm, "base");

        try
        {
            // Configure positive outcomes: if processing were NOT skipped, it would definitely add ImpactBreakingChange
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 1001L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpm }));
            artifactService.DownloadBaselineRpmAsync("pkg", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baseRpm));
            abiDiffService.CompareRpmsAsync(baseRpm, prRpm, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(Succeeded: true, HasAbiChange: true, IsBreakingChange: true, Details: "Breaking ABI Change")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);

            var payload = CreateWorkflowRunEvent(1001L, "success", 42, headSha: "old-commit-sha-123");

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            // Verification: Since headSha was outdated, processing was skipped and no labels were applied
            Assert.Empty(github.LabelOperations);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_NoArtifacts_SetsNotPerformedAndAddsCheckFailedLabel()
    {
        var github = new FakeGitHubService();
        var fullPr = CreateOctokitPullRequestWithUser("author");
        typeof(Octokit.PullRequest).GetProperty(nameof(Octokit.PullRequest.Number))?.SetValue(fullPr, 42);
        var head = (Octokit.GitReference)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.GitReference));
        typeof(Octokit.GitReference).GetProperty(nameof(Octokit.GitReference.Sha))?.SetValue(head, "current-commit-sha");
        typeof(Octokit.PullRequest).GetProperty(nameof(Octokit.PullRequest.Head))?.SetValue(fullPr, head);
        github.PullRequest = fullPr;

        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        // 0 RPM artifacts downloaded for run
        artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 1003L, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>()));

        var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
        var payload = CreateWorkflowRunEvent(1003L, "success", 42, headSha: "current-commit-sha");

        await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

        // Verification: Pipeline executed, NotPerformed outcome assigned, Status: ABI Unverified label added and failure comment posted
        Assert.Contains($"add:{GitHubLabels.StatusAbiUnverified}", github.LabelOperations);
        Assert.Contains(github.CreatedComments, c => c.IssueNumber == 42 && c.Comment.Contains("No RPM artifacts found for workflow run"));
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_AbipkgdiffMissingRpmSupport_AppliesAbiCheckFailedLabel()
    {
        var github = new FakeGitHubService();
        github.RemoteLabels.Add(GitHubLabels.ImpactBreakingChange); // previously had breaking change

        var fullPr = CreateOctokitPullRequestWithUser("author");
        typeof(Octokit.PullRequest).GetProperty(nameof(Octokit.PullRequest.Number))?.SetValue(fullPr, 42);
        var head = (Octokit.GitReference)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.GitReference));
        typeof(Octokit.GitReference).GetProperty(nameof(Octokit.GitReference.Sha))?.SetValue(head, "current-commit-sha");
        typeof(Octokit.PullRequest).GetProperty(nameof(Octokit.PullRequest.Head))?.SetValue(fullPr, head);
        github.PullRequest = fullPr;

        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_norpm_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpm = Path.Combine(tempDir, "pkg-1.0.rpm");
        var baseRpm = Path.Combine(tempDir, "pkg-base.rpm");
        await File.WriteAllBytesAsync(prRpm, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllTextAsync(baseRpm, "base");

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 1004L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpm }));
            artifactService.DownloadBaselineRpmAsync("pkg", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baseRpm));

            // Tool output simulates exit 0 with stderr: "Support for rpm hasn't been enabled"
            const string missingRpmStderr = "abipkgdiff: Support for rpm hasn't been enabled.  Please consider enabling it at package configure time";
            var result = ProcessAbiDiffRunner.InterpretExitCode(0, "", missingRpmStderr);

            abiDiffService.CompareRpmsAsync(baseRpm, prRpm, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(result));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(1004L, "success", 42, headSha: "current-commit-sha");

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            // Verification: Result was treated as failure, Status: ABI Unverified label added, stale labels stripped
            Assert.Contains($"add:{GitHubLabels.StatusAbiUnverified}", github.LabelOperations);
            Assert.Contains($"remove:{GitHubLabels.ImpactBreakingChange}", github.LabelOperations);
            Assert.Contains(GitHubLabels.StatusAbiUnverified, github.RemoteLabels);
            Assert.DoesNotContain(GitHubLabels.ImpactBreakingChange, github.RemoteLabels);
            Assert.DoesNotContain(GitHubLabels.ImpactAbi, github.RemoteLabels);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_MultipleRpms_AggregatesWorstCaseBreakingChange()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_multi_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpmClean = Path.Combine(tempDir, "pkg-clean-1.0.rpm");
        var prRpmBreak = Path.Combine(tempDir, "pkg-breaking-1.0.rpm");
        var baseRpmClean = Path.Combine(tempDir, "pkg-clean-base.rpm");
        var baseRpmBreak = Path.Combine(tempDir, "pkg-breaking-base.rpm");

        await File.WriteAllBytesAsync(prRpmClean, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllBytesAsync(prRpmBreak, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllTextAsync(baseRpmClean, "base-clean");
        await File.WriteAllTextAsync(baseRpmBreak, "base-break");

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 1002L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpmClean, prRpmBreak }));

            artifactService.DownloadBaselineRpmAsync("pkg-clean", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baseRpmClean));
            artifactService.DownloadBaselineRpmAsync("pkg-breaking", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baseRpmBreak));

            abiDiffService.CompareRpmsAsync(baseRpmClean, prRpmClean, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(Succeeded: true, HasAbiChange: false, IsBreakingChange: false, Details: "Clean")));
            abiDiffService.CompareRpmsAsync(baseRpmBreak, prRpmBreak, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(Succeeded: true, HasAbiChange: true, IsBreakingChange: true, Details: "Breaking ABI Change")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(1002L, "success", 55, headSha: "commit-sha-match");

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            // Worst-case aggregation must ensure BreakingChange wins over Clean
            Assert.Contains($"add:{GitHubLabels.ImpactBreakingChange}", github.LabelOperations);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_PartialMissingBaseline_AggregatesToFailure()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_missbase_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpmClean = Path.Combine(tempDir, "pkg-clean-1.0.rpm");
        var prRpmMissing = Path.Combine(tempDir, "pkg-nobase-1.0.rpm");
        var baseRpmClean = Path.Combine(tempDir, "pkg-clean-base.rpm");

        await File.WriteAllBytesAsync(prRpmClean, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllBytesAsync(prRpmMissing, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllTextAsync(baseRpmClean, "base-clean");

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 2001L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpmClean, prRpmMissing }));

            artifactService.DownloadBaselineRpmAsync("pkg-clean", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baseRpmClean));
            artifactService.DownloadBaselineRpmAsync("pkg-nobase", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(null)); // Baseline missing!

            abiDiffService.CompareRpmsAsync(baseRpmClean, prRpmClean, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(Succeeded: true, HasAbiChange: false, IsBreakingChange: false, Details: "Clean")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(2001L, "success", 56, headSha: "commit-sha-match");

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            // Incomplete check must NOT be marked clean: it must aggregate to ABI Check Failed
            Assert.Contains($"add:{GitHubLabels.StatusAbiUnverified}", github.LabelOperations);
            Assert.DoesNotContain($"add:{GitHubLabels.ImpactAbi}", github.LabelOperations);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_FailureAndAbiChange_AggregatesToFailure()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_failchange_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpmChange = Path.Combine(tempDir, "pkg-change-1.0.rpm");
        var prRpmFail = Path.Combine(tempDir, "pkg-fail-1.0.rpm");
        var baseRpmChange = Path.Combine(tempDir, "pkg-change-base.rpm");
        var baseRpmFail = Path.Combine(tempDir, "pkg-fail-base.rpm");

        await File.WriteAllBytesAsync(prRpmChange, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllBytesAsync(prRpmFail, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllTextAsync(baseRpmChange, "base-change");
        await File.WriteAllTextAsync(baseRpmFail, "base-fail");

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 2002L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpmChange, prRpmFail }));

            artifactService.DownloadBaselineRpmAsync("pkg-change", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baseRpmChange));
            artifactService.DownloadBaselineRpmAsync("pkg-fail", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baseRpmFail));

            abiDiffService.CompareRpmsAsync(baseRpmChange, prRpmChange, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(Succeeded: true, HasAbiChange: true, IsBreakingChange: false, Details: "ABI Change")));
            abiDiffService.CompareRpmsAsync(baseRpmFail, prRpmFail, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(Succeeded: false, HasAbiChange: false, IsBreakingChange: false, Details: "", ErrorMessage: "abipkgdiff crashed")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(2002L, "success", 57, headSha: "commit-sha-match");

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            // Failure must NOT be masked by non-breaking change: it must aggregate to ABI Check Failed
            Assert.Contains($"add:{GitHubLabels.StatusAbiUnverified}", github.LabelOperations);
            Assert.DoesNotContain($"add:{GitHubLabels.ImpactAbi}", github.LabelOperations);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_FailureAndBreakingChange_AggregatesBothBreakingAndFailedLabels()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_failbreak_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpmBreak = Path.Combine(tempDir, "pkg-break-1.0.rpm");
        var prRpmFail = Path.Combine(tempDir, "pkg-fail-1.0.rpm");
        var baseRpmBreak = Path.Combine(tempDir, "pkg-break-base.rpm");
        var baseRpmFail = Path.Combine(tempDir, "pkg-fail-base.rpm");

        await File.WriteAllBytesAsync(prRpmBreak, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllBytesAsync(prRpmFail, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllTextAsync(baseRpmBreak, "base-break");
        await File.WriteAllTextAsync(baseRpmFail, "base-fail");

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 2003L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpmBreak, prRpmFail }));

            artifactService.DownloadBaselineRpmAsync("pkg-break", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baseRpmBreak));
            artifactService.DownloadBaselineRpmAsync("pkg-fail", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baseRpmFail));

            abiDiffService.CompareRpmsAsync(baseRpmBreak, prRpmBreak, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(Succeeded: true, HasAbiChange: true, IsBreakingChange: true, Details: "SONAME changed")));
            abiDiffService.CompareRpmsAsync(baseRpmFail, prRpmFail, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(Succeeded: false, HasAbiChange: false, IsBreakingChange: false, Details: "", ErrorMessage: "abipkgdiff crashed")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(2003L, "success", 58, headSha: "commit-sha-match");

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            // Breaking change must NOT mask failure: both Breaking Change and Check Failed labels must be applied
            Assert.Contains($"add:{GitHubLabels.ImpactBreakingChange}", github.LabelOperations);
            Assert.Contains($"add:{GitHubLabels.StatusAbiUnverified}", github.LabelOperations);
            Assert.DoesNotContain($"add:{GitHubLabels.ImpactAbi}", github.LabelOperations);

            // Both comments must be submitted
            Assert.Contains(github.CreatedComments, c => c.Comment.Contains("ABI Breaking Change Detected"));
            Assert.Contains(github.CreatedComments, c => c.Comment.Contains("ABI Comparison Not Completed"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_EmptyPullRequestsForForkPr_ResolvesViaHeadShaFallback_AndRunsAbiAnalysis()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"abaci-fork-abi-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var prRpm = Path.Combine(tempDir, "pkg-1.1-1.x86_64.rpm");
            var baseRpm = Path.Combine(tempDir, "pkg-1.0-1.x86_64.rpm");
            await File.WriteAllBytesAsync(prRpm, SyntheticRpmBytesWithSharedLib);
            await File.WriteAllBytesAsync(baseRpm, SyntheticRpmBytesWithSharedLib);

            var github = new FakeGitHubService();
            var fullPr = CreateOctokitPullRequestWithUser("fork-contributor");
            typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Number))?.SetValue(fullPr, 77);
            var head = (Octokit.GitReference)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.GitReference));
            typeof(Octokit.GitReference).GetProperty(nameof(Octokit.GitReference.Sha))?.SetValue(head, "fork-head-sha");
            typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Head))?.SetValue(fullPr, head);
            github.PullRequest = fullPr;

            var prInventory = Substitute.For<IOpenPullRequestInventoryGateway>();
            prInventory.FindOpenPullRequestsByHeadShaAsync("owner", "repo", "external-fork", "fix-abi", "fork-head-sha", Arg.Any<CancellationToken>())
                .Returns(new[] { fullPr });

            var artifactService = Substitute.For<IArtifactService>();
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 9001L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpm }));
            artifactService.DownloadBaselineRpmAsync("pkg", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baseRpm));

            var abiDiffService = Substitute.For<IAbiDiffService>();
            abiDiffService.CompareRpmsAsync(baseRpm, prRpm, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(Succeeded: true, HasAbiChange: true, IsBreakingChange: true, Details: "Fork PR Breaking Change")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService, prInventoryGateway: prInventory);

            var repo = Create<WebhookRepository>(
                (nameof(WebhookRepository.Name), "repo"),
                (nameof(WebhookRepository.Owner), User("owner")));
            var headRepo = Create<Octokit.Webhooks.Models.RepositoryLite>(
                (nameof(Octokit.Webhooks.Models.RepositoryLite.Name), "repo"),
                (nameof(Octokit.Webhooks.Models.RepositoryLite.FullName), "external-fork/repo"),
                (nameof(Octokit.Webhooks.Models.RepositoryLite.Owner), User("external-fork")));
            var workflowRun = Create<Octokit.Webhooks.Models.WorkflowRun>(
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Id), (object)9001L),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Name), (object?)"build"),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Event), (object)"pull_request"),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Conclusion), (object)new Octokit.Webhooks.Extensions.StringEnum<WorkflowRunConclusion>(WorkflowRunConclusion.Success)),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.HeadBranch), (object?)"fix-abi"),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.HeadSha), (object?)"fork-head-sha"),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.HeadRepository), (object)headRepo),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.PullRequests), (object)Array.Empty<Octokit.Webhooks.Models.WorkflowPullRequest>()));
            var payload = Create<WorkflowRunCompletedEvent>(
                (nameof(WorkflowRunCompletedEvent.WorkflowRun), workflowRun),
                (nameof(WorkflowRunCompletedEvent.Repository), repo),
                (nameof(WorkflowRunCompletedEvent.Sender), User("github-actions[bot]")));

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            await prInventory.Received(1).FindOpenPullRequestsByHeadShaAsync(
                "owner", "repo", "external-fork", "fix-abi", "fork-head-sha", Arg.Any<CancellationToken>());
            Assert.Contains($"add:{GitHubLabels.ImpactBreakingChange}", github.LabelOperations);
            Assert.Contains(github.CreatedComments, c => c.IssueNumber == 77 && c.Comment.Contains("ABI Breaking Change Detected"));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ProcessPullRequestAsync_WithDispatcher_EnqueuesAndReleasesDeliveryClaimOnPermanentFailure()
    {
        var github = new FakeGitHubService();
        var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
        var mutexEngine = new abaci_bot.Pipelines.LabelMutexEngine();
        var lockManager = new abaci_bot.Pipelines.PullRequestLockManager();

        var attempts = 0;
        var secondAttemptDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = Substitute.For<abaci_bot.Pipelines.IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<abaci_bot.Contexts.PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<abaci_bot.Contexts.PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                attempts++;
                if (attempts == 1)
                {
                    throw new ArgumentException("Simulated permanent failure");
                }
                ci.Arg<abaci_bot.Contexts.PullRequestContext>().LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                secondAttemptDone.TrySetResult();
            });

        var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(new[] { module }, mutexEngine, github);
        var claimReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var realDispatcher = new WebhookDispatcher(maxConcurrency: 1, maxAttempts: 1);
        await realDispatcher.StartAsync(CancellationToken.None);
        var wrappedDispatcher = new SpyWebhookDispatcher(realDispatcher, claimReleased);

        var processor = new TestGitHubWebhookProcessor(
            github, config, pipeline, lockManager, mutexEngine, dispatcher: wrappedDispatcher);

        var headers = new WebhookHeaders { Delivery = "del-async-perm-fail" };
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        await processor.ProcessPullRequestAsync(headers, payload, PullRequestAction.Opened);
        await claimReleased.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, attempts);

        // Same delivery ID must succeed when GitHub redelivers because permanent failure released claim
        await processor.ProcessPullRequestAsync(headers, payload, PullRequestAction.Opened);
        await secondAttemptDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await realDispatcher.StopAsync(CancellationToken.None);

        Assert.Equal(2, attempts);
        Assert.Contains($"add:{GitHubLabels.WorkflowInReview}", github.LabelOperations);
    }

    [Fact]
    public async Task ProcessPullRequestAsync_WhenDispatcherOverloaded_ReleasesDeliveryClaimAndThrowsOverloadedException()
    {
        var github = new FakeGitHubService();
        var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
        var mutexEngine = new abaci_bot.Pipelines.LabelMutexEngine();
        var lockManager = new abaci_bot.Pipelines.PullRequestLockManager();
        var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(
            Array.Empty<abaci_bot.Pipelines.IPullRequestModule>(), mutexEngine, github);

        var dispatcher = Substitute.For<IWebhookDispatcher>();
        dispatcher.TryEnqueue(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Func<CancellationToken, ValueTask>>(), Arg.Any<Action?>())
            .Returns(false, true);

        var processor = new TestGitHubWebhookProcessor(
            github, config, pipeline, lockManager, mutexEngine, dispatcher: dispatcher);

        var headers = new WebhookHeaders { Delivery = "del-overloaded-503" };
        var payload = CreatePREvent<PullRequestOpenedEvent>();

        await Assert.ThrowsAsync<WebhookDispatcherOverloadedException>(() =>
            processor.ProcessPullRequestAsync(headers, payload, PullRequestAction.Opened).AsTask());

        // Redelivering same delivery ID must NOT be skipped as duplicate because 503 released the claim
        await processor.ProcessPullRequestAsync(headers, payload, PullRequestAction.Opened);

        dispatcher.Received(2).TryEnqueue(
            "del-overloaded-503",
            Arg.Any<string>(),
            Arg.Any<Func<CancellationToken, ValueTask>>(),
            Arg.Any<Action?>());
    }

    [Fact]
    public async Task ProcessPullRequestAsync_WhenPostLockRefreshFailsTransiently_DispatcherRetriesExhaustsAndReleasesClaimForRedelivery()
    {
        var githubMock = Substitute.For<IGitHubService>();
        var pr = new OctokitPullRequest();
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.State))?.SetValue(pr, new Octokit.StringEnum<Octokit.ItemState>(Octokit.ItemState.Open));
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Draft))?.SetValue(pr, true);
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Title))?.SetValue(pr, "Feature: refresh retry");
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Labels))?.SetValue(pr, Array.Empty<Octokit.Label>());

        var refreshAttempts = 0;
        var failRefresh = true;
        var labelsAdded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        githubMock.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref refreshAttempts);
                if (Volatile.Read(ref failRefresh))
                {
                    return Task.FromException<OctokitPullRequest?>(
                        new HttpRequestException("Upstream 503", null, System.Net.HttpStatusCode.ServiceUnavailable));
                }

                return Task.FromResult<OctokitPullRequest?>(pr);
            });
        githubMock.AddLabelsAsync("owner", "repo", 1, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                labelsAdded.TrySetResult();
                return Task.CompletedTask;
            });

        var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
        var health = new RuntimeHealthState();
        var mutexEngine = new abaci_bot.Pipelines.LabelMutexEngine();
        var lockManager = new abaci_bot.Pipelines.PullRequestLockManager();
        var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(
            new abaci_bot.Pipelines.IPullRequestModule[] { new WorkflowStateModule() },
            mutexEngine,
            githubMock,
            runtimeHealth: health);

        var claimReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var realDispatcher = new WebhookDispatcher(
            runtimeHealth: health,
            maxConcurrency: 1,
            maxAttempts: 3,
            retryDelaySelector: _ => TimeSpan.Zero);
        await realDispatcher.StartAsync(CancellationToken.None);
        var wrappedDispatcher = new SpyWebhookDispatcher(realDispatcher, claimReleased);

        try
        {
            var processor = new TestGitHubWebhookProcessor(
                githubMock, config, pipeline, lockManager, mutexEngine, dispatcher: wrappedDispatcher);

            var payload = CreatePREvent<PullRequestOpenedEvent>(draft: true, title: "Feature: refresh retry");
            var headers = new WebhookHeaders { Delivery = "del-postlock-refresh-transient" };

            // 1. Initial delivery fails post-lock refresh transiently across 3 dispatcher attempts x 2 inline attempts = 6 calls
            await processor.ProcessPullRequestAsync(headers, payload, PullRequestAction.Opened);
            await claimReleased.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(6, Volatile.Read(ref refreshAttempts));
            var (lastError, lastErrorAt) = health.GetLastError();
            Assert.NotNull(lastError);
            Assert.NotNull(lastErrorAt);
            await githubMock.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default!, default);

            // 2. Manual redelivery with identical X-GitHub-Delivery runs and applies label once upstream recovers
            Volatile.Write(ref failRefresh, false);
            await processor.ProcessPullRequestAsync(headers, payload, PullRequestAction.Opened);
            await labelsAdded.Task.WaitAsync(TimeSpan.FromSeconds(5));

            await githubMock.Received(1).AddLabelsAsync(
                "owner",
                "repo",
                1,
                Arg.Is<string[]>(labels => labels.Contains(GitHubLabels.WorkflowInDev)),
                Arg.Any<CancellationToken>());
        }
        finally
        {
            await realDispatcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_WhenPerPrPipelineFailsTransiently_PropagatesToDispatcherForRetry()
    {
        var githubMock = Substitute.For<IGitHubService>();
        var pr41 = new OctokitPullRequest();
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Number))?.SetValue(pr41, 41);
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.State))?.SetValue(pr41, new Octokit.StringEnum<Octokit.ItemState>(Octokit.ItemState.Open));
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Labels))?.SetValue(pr41, Array.Empty<Octokit.Label>());

        var pr42 = new OctokitPullRequest();
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Number))?.SetValue(pr42, 42);
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.State))?.SetValue(pr42, new Octokit.StringEnum<Octokit.ItemState>(Octokit.ItemState.Open));
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Labels))?.SetValue(pr42, Array.Empty<Octokit.Label>());

        githubMock.GetPullRequestAsync("owner", "repo", 41, Arg.Any<CancellationToken>()).Returns(pr41);
        githubMock.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>()).Returns(pr42);

        var pr42Attempts = 0;
        var pr42Succeeded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var module = Substitute.For<abaci_bot.Pipelines.IPullRequestModule>();
        module.Priority.Returns(85);
        module.ShouldProcess(Arg.Any<abaci_bot.Contexts.PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<abaci_bot.Contexts.PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<abaci_bot.Contexts.PullRequestContext>();
                if (ctx.PrNumber == 41)
                {
                    throw new ArgumentException("Non-retriable per-PR defect");
                }

                pr42Attempts++;
                if (pr42Attempts == 1)
                {
                    throw new HttpRequestException("Transient 503", null, System.Net.HttpStatusCode.ServiceUnavailable);
                }

                ctx.LabelsToAdd.Add(GitHubLabels.ImpactAbi);
            });

        githubMock.AddLabelsAsync("owner", "repo", 42, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                pr42Succeeded.TrySetResult();
                return Task.CompletedTask;
            });

        var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
        var health = new RuntimeHealthState();
        var mutexEngine = new abaci_bot.Pipelines.LabelMutexEngine();
        var lockManager = new abaci_bot.Pipelines.PullRequestLockManager();
        var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(new[] { module }, mutexEngine, githubMock, runtimeHealth: health);

        using var dispatcher = new WebhookDispatcher(
            runtimeHealth: health,
            maxConcurrency: 1,
            maxAttempts: 2,
            retryDelaySelector: _ => TimeSpan.Zero);
        await dispatcher.StartAsync(CancellationToken.None);

        try
        {
            var artifactService = Substitute.For<IArtifactService>();
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 777L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Array.Empty<string>());

            var processor = new TestGitHubWebhookProcessor(
                githubMock, config, pipeline, lockManager, mutexEngine, artifactService: artifactService, dispatcher: dispatcher);

            var repo = Create<WebhookRepository>(
                (nameof(WebhookRepository.Name), "repo"),
                (nameof(WebhookRepository.Owner), User("owner")));
            var wpr41 = Create<Octokit.Webhooks.Models.WorkflowPullRequest>(
                (nameof(Octokit.Webhooks.Models.WorkflowPullRequest.Number), (object)41L));
            var wpr42 = Create<Octokit.Webhooks.Models.WorkflowPullRequest>(
                (nameof(Octokit.Webhooks.Models.WorkflowPullRequest.Number), (object)42L));
            var workflowRun = Create<Octokit.Webhooks.Models.WorkflowRun>(
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Id), (object)777L),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Name), (object?)"build"),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Conclusion), (object)new Octokit.Webhooks.Extensions.StringEnum<WorkflowRunConclusion>(WorkflowRunConclusion.Success)),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.PullRequests), (object)new[] { wpr41, wpr42 }));
            var payload = Create<WorkflowRunCompletedEvent>(
                (nameof(WorkflowRunCompletedEvent.WorkflowRun), workflowRun),
                (nameof(WorkflowRunCompletedEvent.Repository), repo),
                (nameof(WorkflowRunCompletedEvent.Sender), User("github-actions[bot]")));

            var headers = new WebhookHeaders { Delivery = "del-workflow-run-transient" };
            await processor.ProcessWorkflowRunAsync(headers, payload, WorkflowRunAction.Completed);
            await pr42Succeeded.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, pr42Attempts);
            await githubMock.Received(1).AddLabelsAsync(
                "owner",
                "repo",
                42,
                Arg.Is<string[]>(labels => labels.Contains(GitHubLabels.ImpactAbi)),
                Arg.Any<CancellationToken>());
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_WhenAllPrsFailNonRetriably_DoesNotRetryAndReleasesClaimForRedelivery()
    {
        var githubMock = Substitute.For<IGitHubService>();
        var pr41 = new OctokitPullRequest();
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Number))?.SetValue(pr41, 41);
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.State))?.SetValue(pr41, new Octokit.StringEnum<Octokit.ItemState>(Octokit.ItemState.Open));
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Labels))?.SetValue(pr41, Array.Empty<Octokit.Label>());

        var pr42 = new OctokitPullRequest();
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Number))?.SetValue(pr42, 42);
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.State))?.SetValue(pr42, new Octokit.StringEnum<Octokit.ItemState>(Octokit.ItemState.Open));
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Labels))?.SetValue(pr42, Array.Empty<Octokit.Label>());

        var forbiddenResponse = Substitute.For<Octokit.IResponse>();
        forbiddenResponse.StatusCode.Returns(System.Net.HttpStatusCode.Forbidden);
        forbiddenResponse.Headers.Returns(new Dictionary<string, string>());
        var forbiddenEx = new Octokit.ForbiddenException(forbiddenResponse);

        var pr41Calls = 0;
        var pr42Calls = 0;
        var failRefresh = true;
        githubMock.GetPullRequestAsync("owner", "repo", 41, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var call = Interlocked.Increment(ref pr41Calls);
                // Calls 1 (pre-filter) & 2 (under-lock re-fetch) succeed; Call 3 (Pipeline.RefreshAsync) hits 403 while blocked.
                if (Volatile.Read(ref failRefresh) && call == 3)
                {
                    return Task.FromException<OctokitPullRequest?>(forbiddenEx);
                }

                return Task.FromResult<OctokitPullRequest?>(pr41);
            });
        githubMock.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var call = Interlocked.Increment(ref pr42Calls);
                if (Volatile.Read(ref failRefresh) && call == 3)
                {
                    return Task.FromException<OctokitPullRequest?>(forbiddenEx);
                }

                return Task.FromResult<OctokitPullRequest?>(pr42);
            });

        var module = Substitute.For<abaci_bot.Pipelines.IPullRequestModule>();
        module.Priority.Returns(85);
        module.ShouldProcess(Arg.Any<abaci_bot.Contexts.PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<abaci_bot.Contexts.PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci => ci.Arg<abaci_bot.Contexts.PullRequestContext>().LabelsToAdd.Add(GitHubLabels.ImpactAbi));

        using var recoveredBoth = new CountdownEvent(2);
        githubMock.AddLabelsAsync("owner", "repo", Arg.Any<int>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                recoveredBoth.Signal();
                return Task.CompletedTask;
            });

        var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
        var health = new RuntimeHealthState();
        var mutexEngine = new abaci_bot.Pipelines.LabelMutexEngine();
        var lockManager = new abaci_bot.Pipelines.PullRequestLockManager();
        var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(new[] { module }, mutexEngine, githubMock, runtimeHealth: health);

        var claimReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var realDispatcher = new WebhookDispatcher(
            runtimeHealth: health,
            maxConcurrency: 1,
            maxAttempts: 3,
            retryDelaySelector: _ => TimeSpan.Zero);
        await realDispatcher.StartAsync(CancellationToken.None);
        var wrappedDispatcher = new SpyWebhookDispatcher(realDispatcher, claimReleased);

        try
        {
            var artifactService = Substitute.For<IArtifactService>();
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 778L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Array.Empty<string>());

            var processor = new TestGitHubWebhookProcessor(
                githubMock, config, pipeline, lockManager, mutexEngine, artifactService: artifactService, dispatcher: wrappedDispatcher);

            var repo = Create<WebhookRepository>(
                (nameof(WebhookRepository.Name), "repo"),
                (nameof(WebhookRepository.Owner), User("owner")));
            var wpr41 = Create<Octokit.Webhooks.Models.WorkflowPullRequest>(
                (nameof(Octokit.Webhooks.Models.WorkflowPullRequest.Number), (object)41L));
            var wpr42 = Create<Octokit.Webhooks.Models.WorkflowPullRequest>(
                (nameof(Octokit.Webhooks.Models.WorkflowPullRequest.Number), (object)42L));
            var workflowRun = Create<Octokit.Webhooks.Models.WorkflowRun>(
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Id), (object)778L),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Name), (object?)"build"),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Conclusion), (object)new Octokit.Webhooks.Extensions.StringEnum<WorkflowRunConclusion>(WorkflowRunConclusion.Success)),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.PullRequests), (object)new[] { wpr41, wpr42 }));
            var payload = Create<WorkflowRunCompletedEvent>(
                (nameof(WorkflowRunCompletedEvent.WorkflowRun), workflowRun),
                (nameof(WorkflowRunCompletedEvent.Repository), repo),
                (nameof(WorkflowRunCompletedEvent.Sender), User("github-actions[bot]")));

            var headers = new WebhookHeaders { Delivery = "del-workflow-run-nonretriable-all" };
            await processor.ProcessWorkflowRunAsync(headers, payload, WorkflowRunAction.Completed);
            await claimReleased.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Zero dispatcher retries: each PR attempted once (3 GetPullRequestAsync calls per PR: pre-check, lock fetch, RefreshAsync).
            Assert.Equal(3, Volatile.Read(ref pr41Calls));
            Assert.Equal(3, Volatile.Read(ref pr42Calls));
            await githubMock.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default!, default);

            // Once operator resolves permissions, manual redelivery with identical X-GitHub-Delivery runs cleanly.
            Volatile.Write(ref failRefresh, false);
            await processor.ProcessWorkflowRunAsync(headers, payload, WorkflowRunAction.Completed);
            Assert.True(recoveredBoth.Wait(TimeSpan.FromSeconds(5)));

            await githubMock.Received(1).AddLabelsAsync(
                "owner", "repo", 41, Arg.Is<string[]>(labels => labels.Contains(GitHubLabels.ImpactAbi)), Arg.Any<CancellationToken>());
            await githubMock.Received(1).AddLabelsAsync(
                "owner", "repo", 42, Arg.Is<string[]>(labels => labels.Contains(GitHubLabels.ImpactAbi)), Arg.Any<CancellationToken>());
        }
        finally
        {
            await realDispatcher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_WhenOnePrFailsNonRetriablyAndAnotherSucceeds_ProcessesHealthyPrAndReleasesClaimWithoutRetrying()
    {
        var githubMock = Substitute.For<IGitHubService>();
        var pr41 = new OctokitPullRequest();
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Number))?.SetValue(pr41, 41);
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.State))?.SetValue(pr41, new Octokit.StringEnum<Octokit.ItemState>(Octokit.ItemState.Open));
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Labels))?.SetValue(pr41, Array.Empty<Octokit.Label>());

        var pr42 = new OctokitPullRequest();
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Number))?.SetValue(pr42, 42);
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.State))?.SetValue(pr42, new Octokit.StringEnum<Octokit.ItemState>(Octokit.ItemState.Open));
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Labels))?.SetValue(pr42, Array.Empty<Octokit.Label>());

        var forbiddenResponse = Substitute.For<Octokit.IResponse>();
        forbiddenResponse.StatusCode.Returns(System.Net.HttpStatusCode.Forbidden);
        forbiddenResponse.Headers.Returns(new Dictionary<string, string>());
        var forbiddenEx = new Octokit.ForbiddenException(forbiddenResponse);

        var pr41Calls = 0;
        var pr42Calls = 0;
        githubMock.GetPullRequestAsync("owner", "repo", 41, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref pr41Calls) == 3)
                {
                    return Task.FromException<OctokitPullRequest?>(forbiddenEx);
                }

                return Task.FromResult<OctokitPullRequest?>(pr41);
            });
        githubMock.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref pr42Calls);
                return Task.FromResult<OctokitPullRequest?>(pr42);
            });

        var module = Substitute.For<abaci_bot.Pipelines.IPullRequestModule>();
        module.Priority.Returns(85);
        module.ShouldProcess(Arg.Any<abaci_bot.Contexts.PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<abaci_bot.Contexts.PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci => ci.Arg<abaci_bot.Contexts.PullRequestContext>().LabelsToAdd.Add(GitHubLabels.ImpactAbi));

        var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
        var health = new RuntimeHealthState();
        var mutexEngine = new abaci_bot.Pipelines.LabelMutexEngine();
        var lockManager = new abaci_bot.Pipelines.PullRequestLockManager();
        var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(new[] { module }, mutexEngine, githubMock, runtimeHealth: health);

        var claimReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var realDispatcher = new WebhookDispatcher(
            runtimeHealth: health,
            maxConcurrency: 1,
            maxAttempts: 3,
            retryDelaySelector: _ => TimeSpan.Zero);
        await realDispatcher.StartAsync(CancellationToken.None);
        var wrappedDispatcher = new SpyWebhookDispatcher(realDispatcher, claimReleased);

        try
        {
            var artifactService = Substitute.For<IArtifactService>();
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 779L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Array.Empty<string>());

            var processor = new TestGitHubWebhookProcessor(
                githubMock, config, pipeline, lockManager, mutexEngine, artifactService: artifactService, dispatcher: wrappedDispatcher);

            var repo = Create<WebhookRepository>(
                (nameof(WebhookRepository.Name), "repo"),
                (nameof(WebhookRepository.Owner), User("owner")));
            var wpr41 = Create<Octokit.Webhooks.Models.WorkflowPullRequest>(
                (nameof(Octokit.Webhooks.Models.WorkflowPullRequest.Number), (object)41L));
            var wpr42 = Create<Octokit.Webhooks.Models.WorkflowPullRequest>(
                (nameof(Octokit.Webhooks.Models.WorkflowPullRequest.Number), (object)42L));
            var workflowRun = Create<Octokit.Webhooks.Models.WorkflowRun>(
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Id), (object)779L),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Name), (object?)"build"),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.Conclusion), (object)new Octokit.Webhooks.Extensions.StringEnum<WorkflowRunConclusion>(WorkflowRunConclusion.Success)),
                (nameof(Octokit.Webhooks.Models.WorkflowRun.PullRequests), (object)new[] { wpr41, wpr42 }));
            var payload = Create<WorkflowRunCompletedEvent>(
                (nameof(WorkflowRunCompletedEvent.WorkflowRun), workflowRun),
                (nameof(WorkflowRunCompletedEvent.Repository), repo),
                (nameof(WorkflowRunCompletedEvent.Sender), User("github-actions[bot]")));

            var headers = new WebhookHeaders { Delivery = "del-workflow-run-mixed-nonretriable" };
            await processor.ProcessWorkflowRunAsync(headers, payload, WorkflowRunAction.Completed);
            await claimReleased.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(3, Volatile.Read(ref pr41Calls));
            Assert.Equal(3, Volatile.Read(ref pr42Calls));
            await githubMock.DidNotReceive().AddLabelsAsync("owner", "repo", 41, Arg.Any<string[]>(), Arg.Any<CancellationToken>());
            await githubMock.Received(1).AddLabelsAsync(
                "owner", "repo", 42, Arg.Is<string[]>(labels => labels.Contains(GitHubLabels.ImpactAbi)), Arg.Any<CancellationToken>());
        }
        finally
        {
            await realDispatcher.StopAsync(CancellationToken.None);
        }
    }

    private sealed class SpyWebhookDispatcher : IWebhookDispatcher
    {
        private readonly IWebhookDispatcher _inner;
        private readonly TaskCompletionSource _onClaimReleased;

        public SpyWebhookDispatcher(IWebhookDispatcher inner, TaskCompletionSource onClaimReleased)
        {
            _inner = inner;
            _onClaimReleased = onClaimReleased;
        }

        public bool TryEnqueue(
            string deliveryId,
            string eventSummary,
            Func<CancellationToken, ValueTask> work,
            Action? onPermanentFailure = null)
        {
            return _inner.TryEnqueue(
                deliveryId,
                eventSummary,
                work,
                () =>
                {
                    onPermanentFailure?.Invoke();
                    _onClaimReleased.TrySetResult();
                });
        }
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_NonPackagingWorkflow_SkipsAbiCheckWithoutModifyingAbiLabels()
    {
        var github = new FakeGitHubService();
        github.RemoteLabels.Add(GitHubLabels.ImpactAbi); // Existing ABI label from prior build

        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
        var payload = CreateWorkflowRunEvent(3001L, "success", 58, headSha: "commit-sha-match", workflowName: "Lint and Documentation");

        await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

        // Verification: Artifact download / diff was never invoked, and existing ABI label was untouched
        await artifactService.DidNotReceiveWithAnyArgs().DownloadRunRpmArtifactsAsync(default!, default!, default, default!, default);
        Assert.DoesNotContain($"remove:{GitHubLabels.ImpactAbi}", github.LabelOperations);
        Assert.DoesNotContain($"add:{GitHubLabels.StatusAbiUnverified}", github.LabelOperations);
    }

    [Fact]
    public async Task ProcessWorkflowRunAsync_WildcardWorkflowName_AllowsAnyWorkflow()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var config = new ConfigurationManager
        {
            ["GitHubApp:TeamName"] = "captains",
            ["AbiCompliance:WorkflowNames:0"] = "*"
        };

        var mutexEngine = new abaci_bot.Pipelines.LabelMutexEngine();
        var abiModule = new AbiComplianceModule(
            abiDiffService,
            Microsoft.Extensions.Options.Options.Create(new abaci_bot.Options.AbiComplianceOptions()));

        var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(new abaci_bot.Pipelines.IPullRequestModule[] { abiModule }, mutexEngine, github);
        var lockManager = new abaci_bot.Pipelines.PullRequestLockManager();

        var processor = new TestGitHubWebhookProcessor(github, config, pipeline, lockManager, mutexEngine, artifactService, abiDiffService);
        var payload = CreateWorkflowRunEvent(4002L, "success", 60, headSha: "commit-sha-match", workflowName: "CustomCI");

        await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

        // Wildcard allowed CustomCI workflow to be treated as ABI workflow
        Assert.Contains($"add:{GitHubLabels.StatusAbiUnverified}", github.LabelOperations);
    }

    [Theory]
    [InlineData("Build", null, new[] { "build" }, true)]
    [InlineData("build", null, new[] { "build" }, true)]
    [InlineData("PR Build", null, new[] { "build" }, true)]
    [InlineData("Build documentation", null, new[] { "build" }, true)]
    [InlineData("Build documentation", null, new[] { "build*" }, true)]
    [InlineData(null, ".github/workflows/build.yml", new[] { "build" }, true)]
    [InlineData(null, ".github/workflows/package.yml", new[] { "package.yml" }, true)]
    [InlineData("Release Pipeline", ".github/workflows/release.yml", new[] { "*" }, true)]
    [InlineData("Doc Generator", ".github/workflows/docs.yml", new[] { "package", "rpm" }, false)]
    [InlineData("", null, new[] { "build" }, false)]
    [InlineData(null, "", new[] { "build" }, false)]
    [InlineData(null, null, new[] { "build" }, false)]
    [InlineData("   ", "   ", new[] { "build" }, false)]
    public void IsAuthorizedWorkflow_ExactAndGlobMatching_BehavesCorrectly(
        string? workflowName,
        string? workflowPath,
        string[] configuredNames,
        bool expected)
    {
        var result = GitHubWebhookProcessor.IsAuthorizedWorkflow(workflowName, workflowPath, configuredNames);
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task ProcessWorkflowRun_Riscv64Package_PassesTargetArchToBaselineDownload()
    {
        var github = new FakeGitHubService();
        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_riscv64_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpm = Path.Combine(tempDir, "pcre2-10.42-7.oe2403.riscv64.rpm");
        var prDebuginfo = Path.Combine(tempDir, "pcre2-debuginfo-10.42-7.oe2403.riscv64.rpm");
        var baselineRpm = Path.Combine(tempDir, "pcre2-baseline.rpm");
        var baselineDebuginfo = Path.Combine(tempDir, "pcre2-debuginfo-baseline.rpm");

        await File.WriteAllBytesAsync(prRpm, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllBytesAsync(prDebuginfo, new byte[] { 0x01, 0x02 });
        await File.WriteAllTextAsync(baselineRpm, "dummy-baseline");
        await File.WriteAllTextAsync(baselineDebuginfo, "dummy-debuginfo");

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 555L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpm, prDebuginfo }));

            artifactService.DownloadBaselineRpmAsync("pcre2", Arg.Any<string>(), "riscv64", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baselineRpm));

            artifactService.DownloadBaselineDebuginfoRpmAsync("pcre2-debuginfo", Arg.Any<string>(), "riscv64", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baselineDebuginfo));

            abiDiffService.CompareRpmsAsync(baselineRpm, prRpm, baselineDebuginfo, prDebuginfo, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(true, false, false, "Clean")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);
            var payload = CreateWorkflowRunEvent(555L, "success", 77);

            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            // Assert that targetArch "riscv64" was strictly queried for both baseline RPM and debuginfo
            await artifactService.Received(1).DownloadBaselineRpmAsync("pcre2", Arg.Any<string>(), "riscv64", Arg.Any<CancellationToken>());
            await artifactService.Received(1).DownloadBaselineDebuginfoRpmAsync("pcre2-debuginfo", Arg.Any<string>(), "riscv64", Arg.Any<CancellationToken>());
            await abiDiffService.Received(1).CompareRpmsAsync(baselineRpm, prRpm, baselineDebuginfo, prDebuginfo, Arg.Any<CancellationToken>());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task DuplicateDeliveryId_SkipsSecondWebhookExecution_AndDistinctIdRunsAgain()
    {
        var github = new FakeGitHubService();
        var processor = CreateProcessor(github);
        var payload = CreatePREvent<PullRequestOpenedEvent>(
            draft: false,
            title: "Feature: Test delivery dedup",
            labels: new[] { GitHubLabels.WorkflowInDev });

        var headers1 = new WebhookHeaders { Delivery = "delivery-uuid-1" };
        await processor.ProcessPullRequestAsync(headers1, payload, PullRequestAction.Opened);
        var firstRunOpsCount = github.LabelOperations.Count;
        Assert.True(firstRunOpsCount > 0);

        // Redelivery with identical X-GitHub-Delivery must be skipped even for a new draft payload
        var draftPayload = CreatePREvent<PullRequestOpenedEvent>(
            draft: true,
            title: "Feature: Test delivery dedup draft");
        await processor.ProcessPullRequestAsync(headers1, draftPayload, PullRequestAction.Opened);
        Assert.Equal(firstRunOpsCount, github.LabelOperations.Count);

        // Distinct X-GitHub-Delivery processes normally and applies the new draft state
        var headers2 = new WebhookHeaders { Delivery = "delivery-uuid-2" };
        await processor.ProcessPullRequestAsync(headers2, draftPayload, PullRequestAction.Opened);
        Assert.True(github.LabelOperations.Count > firstRunOpsCount);
        Assert.Contains($"add:{GitHubLabels.WorkflowInDev}", github.LabelOperations);
    }

    [Fact]
    public async Task FailedDeliveryId_ReleasesLockAndAllowsRetry()
    {
        var githubMock = Substitute.For<IGitHubService>();
        var pr = new OctokitPullRequest();
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.State))?.SetValue(pr, new Octokit.StringEnum<Octokit.ItemState>(Octokit.ItemState.Open));
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Draft))?.SetValue(pr, false);
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Title))?.SetValue(pr, "Feature: retry test");
        typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Labels))?.SetValue(pr, Array.Empty<Octokit.Label>());

        // Both initial write and recovery fail while failWrites == true -> AggregateException releases claim
        int calls = 0;
        bool failWrites = true;
        githubMock.GetPullRequestAsync("owner", "repo", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(pr);
        githubMock.AddLabelsAsync("owner", "repo", Arg.Any<int>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Interlocked.Increment(ref calls);
                if (failWrites)
                    throw new InvalidOperationException("Simulated unrecoverable write failure");
                return Task.CompletedTask;
            });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["GitHubApp:TeamName"] = "captains" })
            .Build();
        var processor = new TestGitHubWebhookProcessor(githubMock, config);
        var payload = CreatePREvent<PullRequestOpenedEvent>(draft: false, title: "Feature: retry test");
        var headers = new WebhookHeaders { Delivery = "delivery-retry-1" };

        await Assert.ThrowsAsync<AggregateException>(async () =>
            await processor.ProcessPullRequestAsync(headers, payload, PullRequestAction.Opened));
        var callsAfterFailure = calls;
        Assert.True(callsAfterFailure >= 2);

        // Same delivery ID can now be retried after failure released the claim
        failWrites = false;
        await processor.ProcessPullRequestAsync(headers, payload, PullRequestAction.Opened);
        Assert.Equal(callsAfterFailure + 1, calls);

        // Once succeeded, repeating the same delivery ID is deduplicated
        await processor.ProcessPullRequestAsync(headers, payload, PullRequestAction.Opened);
        Assert.Equal(callsAfterFailure + 1, calls);
    }

    [Fact]
    public async Task DeliveryDeduplication_ExpiresAfterTtl_AndEvictsOldestAtCapacity()
    {
        var github = new FakeGitHubService();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["GitHubApp:TeamName"] = "captains" })
            .Build();
        var mutexEngine = new abaci_bot.Pipelines.LabelMutexEngine();
        var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(
            new abaci_bot.Pipelines.IPullRequestModule[] { new WorkflowStateModule() },
            mutexEngine,
            github);
        var fakeTime = new TestFakeTimeProvider(new DateTimeOffset(2026, 11, 21, 10, 0, 0, TimeSpan.Zero));
        var processor = new TestGitHubWebhookProcessor(
            github, config, pipeline, new abaci_bot.Pipelines.PullRequestLockManager(), mutexEngine, timeProvider: fakeTime)
        {
            MaxTrackedDeliveries = 2
        };

        var readyPayload = CreatePREvent<PullRequestOpenedEvent>(draft: false, title: "Ready PR");
        var draftPayload = CreatePREvent<PullRequestOpenedEvent>(draft: true, title: "Draft PR");

        // 1. d1 executes ready transition
        await processor.ProcessPullRequestAsync(new WebhookHeaders { Delivery = "d1" }, readyPayload, PullRequestAction.Opened);
        var opsAfterD1 = github.LabelOperations.Count;
        Assert.True(opsAfterD1 > 0);

        // 2. Duplicate d1 within 10-minute TTL is skipped
        await processor.ProcessPullRequestAsync(new WebhookHeaders { Delivery = "d1" }, draftPayload, PullRequestAction.Opened);
        Assert.Equal(opsAfterD1, github.LabelOperations.Count);

        // 3. Advance clock past 10-minute TTL -> d1 expires and executes draft transition
        fakeTime.Advance(TimeSpan.FromMinutes(11));
        await processor.ProcessPullRequestAsync(new WebhookHeaders { Delivery = "d1" }, draftPayload, PullRequestAction.Opened);
        Assert.Contains($"add:{GitHubLabels.WorkflowInDev}", github.LabelOperations);
        var opsAfterTtlExpiry = github.LabelOperations.Count;
        Assert.True(opsAfterTtlExpiry > opsAfterD1);

        // 4. Capacity eviction (MaxTrackedDeliveries = 2): d2 then d3 evicts oldest d1; replay of d3 is skipped while replay of d1 executes
        await processor.ProcessPullRequestAsync(new WebhookHeaders { Delivery = "d2" }, readyPayload, PullRequestAction.Opened);
        await processor.ProcessPullRequestAsync(new WebhookHeaders { Delivery = "d3" }, draftPayload, PullRequestAction.Opened);
        var opsBeforeEvictionCheck = github.LabelOperations.Count;

        // d3 is still retained in capacity window -> skipped
        await processor.ProcessPullRequestAsync(new WebhookHeaders { Delivery = "d3" }, readyPayload, PullRequestAction.Opened);
        Assert.Equal(opsBeforeEvictionCheck, github.LabelOperations.Count);

        // d1 was evicted -> replaying d1 executes ready transition
        await processor.ProcessPullRequestAsync(new WebhookHeaders { Delivery = "d1" }, readyPayload, PullRequestAction.Opened);
        Assert.True(github.LabelOperations.Count > opsBeforeEvictionCheck);
    }

    [Fact]
    public async Task NonPrIssue_WhenOwnBotPatLoginCommentsOnStaleIssue_DoesNotRemoveStatusStale()
    {
        var github = new FakeGitHubService();
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("custom-pat-account");
        var processor = CreateFullProcessor(github, botIdentity: botIdentity);

        var issue = Create<WebhookIssue>(
            (nameof(WebhookIssue.Number), 104L),
            (nameof(WebhookIssue.Title), "Stale Issue"),
            (nameof(WebhookIssue.User), User("issue-creator")),
            (nameof(WebhookIssue.PullRequest), null),
            (nameof(WebhookIssue.Labels), Labels(new[] { GitHubLabels.StatusStale })));

        var patBotUser = User("custom-pat-account");
        var commentEvent = Create<WebhookIssueCommentCreatedEvent>(
            (nameof(WebhookIssueCommentCreatedEvent.Issue), issue),
            (nameof(WebhookIssueCommentCreatedEvent.Repository), Repository()),
            (nameof(WebhookIssueCommentCreatedEvent.Sender), patBotUser));

        await processor.ProcessIssueCommentAsync(commentEvent, IssueCommentAction.Created);

        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task ProcessWebhookAsync_WorkflowRunMissingTriggeringActorJson_FallsBackAndAppliesAbiLabels()
    {
        var github = new FakeGitHubService();
        github.RemoteLabels.Add(GitHubLabels.WorkflowReadyForReview);

        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_abi_json_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpm = Path.Combine(tempDir, "libgpg-error-1.61-999.or.x86_64.rpm");
        var baselineRpm = Path.Combine(tempDir, "libgpg-error-baseline.rpm");
        await File.WriteAllBytesAsync(prRpm, SyntheticRpmBytesWithSharedLib);
        await File.WriteAllTextAsync(baselineRpm, "dummy-baseline-data");

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 888L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpm }));

            artifactService.DownloadBaselineRpmAsync("libgpg-error", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(baselineRpm));

            abiDiffService.CompareRpmsAsync(baselineRpm, prRpm, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new AbiDiffResult(
                    Succeeded: true,
                    HasAbiChange: true,
                    IsBreakingChange: true,
                    Details: "SONAME changed; 2 removed functions")));

            var processor = CreateAbiProcessor(github, artifactService, abiDiffService);

            // Live GitHub workflow_run webhooks can omit required Octokit properties such as triggering_actor.
            const string rawJson = """
                {
                  "action": "completed",
                  "workflow_run": {
                    "id": 888,
                    "name": "build",
                    "conclusion": "success",
                    "head_sha": "head-sha-r74",
                    "pull_requests": [
                      { "number": 42 }
                    ]
                  },
                  "repository": {
                    "name": "repo",
                    "owner": { "login": "owner" }
                  },
                  "sender": {
                    "login": "github-actions[bot]"
                  }
                }
                """;

            var headers = new WebhookHeaders { Event = "workflow_run", Delivery = "delivery-r74-tolerant" };
            var webhookEvent = processor.DeserializeWebhookEvent(headers, rawJson);
            await processor.ProcessWebhookAsync(headers, webhookEvent);

            await artifactService.Received(1).DownloadRunRpmArtifactsAsync("owner", "repo", 888L, Arg.Any<string>(), Arg.Any<CancellationToken>());
            await abiDiffService.Received(1).CompareRpmsAsync(baselineRpm, prRpm, Arg.Any<CancellationToken>());

            Assert.Contains($"add:{GitHubLabels.ImpactAbi}", github.LabelOperations);
            Assert.Contains($"add:{GitHubLabels.ImpactBreakingChange}", github.LabelOperations);
            Assert.Contains(github.CreatedComments, c => c.IssueNumber == 42 && c.Comment.Contains("ABI Breaking Change Detected", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void DeserializeWebhookEvent_WorkflowRunMalformedJson_StillThrowsJsonException()
    {
        var github = new FakeGitHubService();
        var processor = CreateAbiProcessor(github);

        Assert.ThrowsAny<System.Text.Json.JsonException>(() =>
            processor.DeserializeWebhookEvent(
                new WebhookHeaders { Event = "workflow_run", Delivery = "delivery-r74-invalid" },
                "{not-valid-json"));
    }

    [Fact]
    public async Task ProcessWorkflowRun_WhenArtifactDownloadOrComparisonThrowsOuterException_AppliesStatusAbiUnverifiedAndRecordsHealth()
    {
        var github = new FakeGitHubService();
        github.RemoteLabels.Add(GitHubLabels.ImpactAbi);
        github.RemoteLabels.Add(GitHubLabels.WorkflowReadyForReview);

        var artifactService = Substitute.For<IArtifactService>();
        var abiDiffService = Substitute.For<IAbiDiffService>();
        var runtimeHealth = new RuntimeHealthState();

        var tempDir = Path.Combine(Path.GetTempPath(), "abaci_test_abi_outer_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prRpm = Path.Combine(tempDir, "libgpg-error-1.61-999.or.x86_64.rpm");
        await File.WriteAllBytesAsync(prRpm, SyntheticRpmBytesWithSharedLib);

        try
        {
            artifactService.DownloadRunRpmArtifactsAsync("owner", "repo", 888L, Arg.Any<string>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { prRpm }));
            artifactService.DownloadBaselineRpmAsync("libgpg-error", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
                .Returns<Task<string?>>(_ => throw new HttpRequestException("502 Bad Gateway"));

            var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
            var mutexEngine = new abaci_bot.Pipelines.LabelMutexEngine();
            var abiModule = new AbiComplianceModule(
                abiDiffService,
                Microsoft.Extensions.Options.Options.Create(new abaci_bot.Options.AbiComplianceOptions()));
            var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(
                new abaci_bot.Pipelines.IPullRequestModule[] { abiModule }, mutexEngine, github);
            var processor = new TestGitHubWebhookProcessor(
                github,
                config,
                pipeline,
                new abaci_bot.Pipelines.PullRequestLockManager(),
                mutexEngine,
                artifactService: artifactService,
                abiDiffService: abiDiffService,
                runtimeHealth: runtimeHealth);

            var payload = CreateWorkflowRunEvent(888L, "success", 42);
            await processor.ProcessWorkflowRunAsync(payload, WorkflowRunAction.Completed);

            Assert.Contains($"add:{GitHubLabels.StatusAbiUnverified}", github.LabelOperations);
            Assert.NotNull(runtimeHealth.GetLastError().LastError);
            Assert.Contains("502 Bad Gateway", runtimeHealth.GetLastError().LastError, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DurableInbox_PersistsBeforeAck_PreservesAcrossShutdown_AndReplaysOnRestart()
    {
        var inboxDir = Path.Combine(Path.GetTempPath(), $"abaci_r84_replay_{Guid.NewGuid():N}");
        try
        {
            var inboxStore = new FileWebhookInboxStore(inboxDir, maxCapacity: 16, maxInboxBytes: 1024 * 1024);
            var enteredFirstRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
            var mutex = new abaci_bot.Pipelines.LabelMutexEngine();
            var lockMgr = new abaci_bot.Pipelines.PullRequestLockManager();

            // 1. First host receives webhook, persists to inbox, starts processing, then shuts down via host cancellation.
            var github1 = Substitute.For<IGitHubService>();
            github1.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
                .Returns(async ci =>
                {
                    enteredFirstRun.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ci.ArgAt<CancellationToken>(3));
                    return (OctokitPullRequest?)new OctokitPullRequest();
                });
            var pipeline1 = new abaci_bot.Pipelines.PullRequestPipeline(
                new abaci_bot.Pipelines.IPullRequestModule[] { new WorkflowStateModule() }, mutex, github1);
            using var dispatcher1 = new WebhookDispatcher(capacity: 8, maxConcurrency: 1, maxAttempts: 1, inboxStore: inboxStore);
            await dispatcher1.StartAsync(CancellationToken.None);
            var processor1 = new TestGitHubWebhookProcessor(
                github1, config, pipeline1, lockMgr, mutex, dispatcher: dispatcher1, inboxStore: inboxStore);

            var link = new { href = "https://api.github.com/repos/owner/repo/pulls/42" };
            var user = new
            {
                login = "alice",
                id = 1L,
                avatar_url = "https://avatars.githubusercontent.com/u/1",
                url = "https://api.github.com/users/alice",
                type = "User"
            };
            var repoOwner = new
            {
                login = "owner",
                id = 2L,
                avatar_url = "https://avatars.githubusercontent.com/u/2",
                url = "https://api.github.com/users/owner",
                type = "Organization"
            };
            var repo = new
            {
                id = 1L,
                node_id = "R_1",
                name = "repo",
                full_name = "owner/repo",
                @private = false,
                owner = repoOwner,
                html_url = "https://github.com/owner/repo",
                url = "https://api.github.com/repos/owner/repo"
            };
            var prJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                action = "opened",
                number = 42L,
                pull_request = new
                {
                    url = "https://api.github.com/repos/owner/repo/pulls/42",
                    id = 100L,
                    node_id = "PR_42",
                    html_url = "https://github.com/owner/repo/pull/42",
                    diff_url = "https://github.com/owner/repo/pull/42.diff",
                    patch_url = "https://github.com/owner/repo/pull/42.patch",
                    issue_url = "https://api.github.com/repos/owner/repo/issues/42",
                    commits_url = "https://api.github.com/repos/owner/repo/pulls/42/commits",
                    review_comments_url = "https://api.github.com/repos/owner/repo/pulls/42/comments",
                    review_comment_url = "https://api.github.com/repos/owner/repo/pulls/comments{/number}",
                    comments_url = "https://api.github.com/repos/owner/repo/issues/42/comments",
                    statuses_url = "https://api.github.com/repos/owner/repo/statuses/sha-r84-replay",
                    number = 42L,
                    state = "open",
                    title = "feat: durable test",
                    draft = false,
                    user,
                    assignees = Array.Empty<object>(),
                    requested_reviewers = Array.Empty<object>(),
                    requested_teams = Array.Empty<object>(),
                    labels = Array.Empty<object>(),
                    head = new { label = "alice:feat", @ref = "feat", sha = "sha-r84-replay", user, repo },
                    @base = new { label = "owner:main", @ref = "main", sha = "base-sha", user, repo },
                    _links = new
                    {
                        self = link,
                        html = link,
                        issue = link,
                        comments = link,
                        review_comments = link,
                        review_comment = link,
                        commits = link,
                        statuses = link
                    },
                    author_association = "NONE",
                    mergeable_state = "clean"
                },
                repository = repo,
                sender = user
            });
            var headers = new WebhookHeaders { Event = "pull_request", Delivery = "del-crash-replay-1" };
            var evt = processor1.DeserializeWebhookEvent(headers, prJson);
            await processor1.ProcessWebhookAsync(headers, evt);

            Assert.True(inboxStore.ContainsPending("del-crash-replay-1"));
            await enteredFirstRun.Task.WaitAsync(TimeSpan.FromSeconds(5));

            using var immediateShutdown = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            await dispatcher1.StopAsync(immediateShutdown.Token);

            // Persisted item MUST still exist on disk after forced shutdown.
            Assert.True(inboxStore.ContainsPending("del-crash-replay-1"));

            // 2. New daemon boots with WebhookInboxReplayService and finishes processing the unfinished delivery deterministically.
            var replayCompleted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var trackingInboxStore = new SignalOnCompleteInboxStore(inboxStore, "del-crash-replay-1", replayCompleted);
            var github2 = new FakeGitHubService();
            var pipeline2 = new abaci_bot.Pipelines.PullRequestPipeline(
                new abaci_bot.Pipelines.IPullRequestModule[] { new WorkflowStateModule() }, mutex, github2);
            using var dispatcher2 = new WebhookDispatcher(capacity: 8, maxConcurrency: 1, maxAttempts: 1, inboxStore: trackingInboxStore);
            await dispatcher2.StartAsync(CancellationToken.None);
            var processor2 = new TestGitHubWebhookProcessor(
                github2, config, pipeline2, lockMgr, mutex, dispatcher: dispatcher2, inboxStore: trackingInboxStore);
            var replayService = new WebhookInboxReplayService(trackingInboxStore, processor2, dispatcher: dispatcher2);

            await replayService.StartAsync(CancellationToken.None);
            var completedId = await replayCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("del-crash-replay-1", completedId);

            Assert.False(inboxStore.ContainsPending("del-crash-replay-1"));
            Assert.Contains($"add:{GitHubLabels.WorkflowReadyForReview}", github2.LabelOperations);
            await dispatcher2.StopAsync(CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(inboxDir))
            {
                Directory.Delete(inboxDir, recursive: true);
            }
        }
    }

    private static string BuildValidPullRequestOpenedPayload(long prNumber, string headSha)
    {
        var link = new { href = $"https://api.github.com/repos/owner/repo/pulls/{prNumber}" };
        var user = new
        {
            login = "alice",
            id = 1L,
            avatar_url = "https://avatars.githubusercontent.com/u/1",
            url = "https://api.github.com/users/alice",
            type = "User"
        };
        var repoOwner = new
        {
            login = "owner",
            id = 2L,
            avatar_url = "https://avatars.githubusercontent.com/u/2",
            url = "https://api.github.com/users/owner",
            type = "Organization"
        };
        var repo = new
        {
            id = 1L,
            node_id = "R_1",
            name = "repo",
            full_name = "owner/repo",
            @private = false,
            owner = repoOwner,
            html_url = "https://github.com/owner/repo",
            url = "https://api.github.com/repos/owner/repo"
        };

        return System.Text.Json.JsonSerializer.Serialize(new
        {
            action = "opened",
            number = prNumber,
            pull_request = new
            {
                url = $"https://api.github.com/repos/owner/repo/pulls/{prNumber}",
                id = 100L + prNumber,
                node_id = $"PR_{prNumber}",
                html_url = $"https://github.com/owner/repo/pull/{prNumber}",
                diff_url = $"https://github.com/owner/repo/pull/{prNumber}.diff",
                patch_url = $"https://github.com/owner/repo/pull/{prNumber}.patch",
                issue_url = $"https://api.github.com/repos/owner/repo/issues/{prNumber}",
                commits_url = $"https://api.github.com/repos/owner/repo/pulls/{prNumber}/commits",
                review_comments_url = $"https://api.github.com/repos/owner/repo/pulls/{prNumber}/comments",
                review_comment_url = "https://api.github.com/repos/owner/repo/pulls/comments{/number}",
                comments_url = $"https://api.github.com/repos/owner/repo/issues/{prNumber}/comments",
                statuses_url = $"https://api.github.com/repos/owner/repo/statuses/{headSha}",
                number = prNumber,
                state = "open",
                title = $"feat: durable test {prNumber}",
                draft = false,
                user,
                assignees = Array.Empty<object>(),
                requested_reviewers = Array.Empty<object>(),
                requested_teams = Array.Empty<object>(),
                labels = Array.Empty<object>(),
                head = new { label = "alice:feat", @ref = "feat", sha = headSha, user, repo },
                @base = new { label = "owner:main", @ref = "main", sha = "base-sha", user, repo },
                _links = new
                {
                    self = link,
                    html = link,
                    issue = link,
                    comments = link,
                    review_comments = link,
                    review_comment = link,
                    commits = link,
                    statuses = link
                },
                author_association = "NONE",
                mergeable_state = "clean"
            },
            repository = repo,
            sender = user
        });
    }

    [Fact]
    public async Task ProcessWebhookAsync_WhenPersistedInboxEntryCannotEnqueue_PreservesInboxFileAndReturnsHttp2xx()
    {
        var inboxDir = Path.Combine(Path.GetTempPath(), $"abaci_r85_p1_4_{Guid.NewGuid():N}");
        try
        {
            var inboxStore = new FileWebhookInboxStore(inboxDir, maxCapacity: 8, maxInboxBytes: 1024 * 1024);
            var rejectingDispatcher = Substitute.For<IWebhookDispatcher>();
            rejectingDispatcher.TryEnqueue(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask>>(),
                Arg.Any<Action?>(),
                Arg.Any<Action?>(),
                Arg.Any<Action<int, DateTimeOffset?>?>(),
                Arg.Any<Action?>(),
                Arg.Any<int>(),
                Arg.Any<TimeSpan?>()).Returns(false);
            rejectingDispatcher.TryEnqueue(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask>>(),
                Arg.Any<Action?>()).Returns(false);

            var github = new FakeGitHubService();
            var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
            var mutex = new abaci_bot.Pipelines.LabelMutexEngine();
            var lockMgr = new abaci_bot.Pipelines.PullRequestLockManager();
            var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(
                new abaci_bot.Pipelines.IPullRequestModule[] { new WorkflowStateModule() }, mutex, github);
            var processor = new TestGitHubWebhookProcessor(
                github, config, pipeline, lockMgr, mutex, dispatcher: rejectingDispatcher, inboxStore: inboxStore);

            var prJson = BuildValidPullRequestOpenedPayload(91L, "sha-p1-4");

            var headers = new WebhookHeaders { Event = "pull_request", Delivery = "del-p1-4-preserve" };
            var evt = processor.DeserializeWebhookEvent(headers, prJson);

            // Must NOT throw WebhookDispatcherOverloadedException (503) and MUST keep inbox file intact.
            await processor.ProcessWebhookAsync(headers, evt);
            Assert.True(inboxStore.ContainsPending("del-p1-4-preserve"));
        }
        finally
        {
            if (Directory.Exists(inboxDir))
            {
                Directory.Delete(inboxDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WebhookInboxReplayService_ReservesLiveHeadroom_DrainsDeferredAndQuarantinesExpiredEntries()
    {
        var inboxDir = Path.Combine(Path.GetTempPath(), $"abaci_r85_replay_budget_{Guid.NewGuid():N}");
        try
        {
            var fakeTime = new TestFakeTimeProvider(new DateTimeOffset(2026, 11, 29, 0, 0, 0, TimeSpan.Zero));
            var inboxStore = new FileWebhookInboxStore(inboxDir, maxCapacity: 16, maxInboxBytes: 1024 * 1024);

            // 1 stale entry older than 72h, plus 4 fresh entries under Capacity=4, MaxConcurrency=2 (startup budget = 2)
            inboxStore.TryPersist(new PersistedWebhookDelivery(
                "del-stale", "pull_request", "pull_request.opened", new Dictionary<string, string>(),
                BuildValidPullRequestOpenedPayload(1, "sha-1"), fakeTime.GetUtcNow().AddHours(-73)));
            for (int i = 1; i <= 4; i++)
            {
                inboxStore.TryPersist(new PersistedWebhookDelivery(
                    $"del-fresh-{i}", "pull_request", "pull_request.opened", new Dictionary<string, string>(),
                    BuildValidPullRequestOpenedPayload(i + 1, $"sha-fresh-{i}"), fakeTime.GetUtcNow().AddMinutes(i)));
            }

            var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var github = Substitute.For<IGitHubService>();
            github.GetPullRequestAsync("owner", "repo", Arg.Any<int>(), Arg.Any<CancellationToken>())
                .Returns(async ci =>
                {
                    firstStarted.TrySetResult();
                    await releaseWork.Task.WaitAsync(ci.ArgAt<CancellationToken>(3));
                    var pr = new OctokitPullRequest();
                    typeof(OctokitPullRequest).GetProperty(nameof(OctokitPullRequest.Labels))?.SetValue(pr, Array.Empty<Octokit.Label>());
                    return (OctokitPullRequest?)pr;
                });

            var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
            var mutex = new abaci_bot.Pipelines.LabelMutexEngine();
            var lockMgr = new abaci_bot.Pipelines.PullRequestLockManager();
            var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(
                new abaci_bot.Pipelines.IPullRequestModule[] { new WorkflowStateModule() }, mutex, github);
            using var dispatcher = new WebhookDispatcher(capacity: 4, maxConcurrency: 2, maxAttempts: 1, inboxStore: inboxStore);
            await dispatcher.StartAsync(CancellationToken.None);

            var allReplayed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var remainingCompleted = 4;
            var trackingStore = new SignalWhenAllCompletedInboxStore(inboxStore, () =>
            {
                if (Interlocked.Decrement(ref remainingCompleted) == 0)
                {
                    allReplayed.TrySetResult();
                }
            });

            var processor = new TestGitHubWebhookProcessor(
                github, config, pipeline, lockMgr, mutex, dispatcher: dispatcher, inboxStore: trackingStore, timeProvider: fakeTime);
            using var replayService = new WebhookInboxReplayService(
                trackingStore,
                processor,
                options: Microsoft.Extensions.Options.Options.Create(new abaci_bot.Options.WebhookDispatcherOptions
                {
                    Capacity = 4,
                    MaxConcurrency = 2,
                    MaxReplayAgeHours = 72
                }),
                dispatcher: dispatcher,
                timeProvider: fakeTime,
                delayAsync: (_, ct) => Task.Delay(10, ct));

            await replayService.StartAsync(CancellationToken.None);
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Stale entry quarantined immediately; at most startupBudget (= 2) slots claimed so 2 live headroom slots stay free!
            Assert.False(inboxStore.ContainsPending("del-stale"));
            Assert.Equal(1, inboxStore.GetStats().QuarantinedCount);
            Assert.True(dispatcher.GetHealthSnapshot().ReservedSlots <= 2);

            // Live headroom allows accepting a concurrent live delivery even while startup backlog waits!
            var liveAccepted = dispatcher.TryEnqueue("del-live-headroom", "pull_request.opened", _ => ValueTask.CompletedTask);
            Assert.True(liveAccepted);

            releaseWork.TrySetResult();
            await allReplayed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await replayService.StopAsync(CancellationToken.None);
            await dispatcher.StopAsync(CancellationToken.None);
            Assert.Equal(0, inboxStore.GetStats().PendingCount);
        }
        finally
        {
            if (Directory.Exists(inboxDir))
            {
                Directory.Delete(inboxDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ProcessWebhookAsync_WhenPersistedButContended_DrainsInProcessViaDeferredReplaySinkWithoutRestart()
    {
        var inboxDir = Path.Combine(Path.GetTempPath(), $"abaci_r86_inproc_drain_{Guid.NewGuid():N}");
        try
        {
            var inboxStore = new FileWebhookInboxStore(inboxDir, maxCapacity: 8, maxInboxBytes: 1024 * 1024);
            var deferredChannel = new WebhookDeferredReplayChannel();
            var blockEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBlocker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var dispatcher = new WebhookDispatcher(capacity: 2, maxConcurrency: 1, maxAttempts: 1, inboxStore: inboxStore);
            await dispatcher.StartAsync(CancellationToken.None);

            // Saturate all 2 dispatcher slots so live TryEnqueue returns false during transient contention.
            Assert.True(dispatcher.TryEnqueue("blocker-1", "pull_request.opened", async ct =>
            {
                blockEntered.TrySetResult();
                await releaseBlocker.Task.WaitAsync(ct);
            }));
            Assert.True(dispatcher.TryEnqueue("blocker-2", "pull_request.opened", _ => ValueTask.CompletedTask));
            await blockEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var drainedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var trackingStore = new SignalOnCompleteInboxStore(inboxStore, "del-contended-live", drainedTcs);

            var github = new FakeGitHubService();
            var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
            var mutex = new abaci_bot.Pipelines.LabelMutexEngine();
            var lockMgr = new abaci_bot.Pipelines.PullRequestLockManager();
            var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(
                new abaci_bot.Pipelines.IPullRequestModule[] { new WorkflowStateModule() }, mutex, github);
            var processor = new TestGitHubWebhookProcessor(
                github,
                config,
                pipeline,
                lockMgr,
                mutex,
                dispatcher: dispatcher,
                inboxStore: trackingStore,
                deferredReplaySink: deferredChannel);

            using var replayService = new WebhookInboxReplayService(
                trackingStore,
                processor,
                options: Microsoft.Extensions.Options.Options.Create(new abaci_bot.Options.WebhookDispatcherOptions
                {
                    Capacity = 4,
                    MaxConcurrency = 1
                }),
                dispatcher: dispatcher,
                delayAsync: (_, ct) => Task.Delay(10, ct),
                deferredChannel: deferredChannel);
            await replayService.StartAsync(CancellationToken.None);

            var headers = new WebhookHeaders { Event = "pull_request", Delivery = "del-contended-live" };
            var evt = processor.DeserializeWebhookEvent(headers, BuildValidPullRequestOpenedPayload(108L, "sha-contended"));

            // Persisted on disk and returns 2xx cleanly while dispatcher is saturated.
            await processor.ProcessWebhookAsync(headers, evt);
            Assert.True(inboxStore.ContainsPending("del-contended-live"));

            // Unblock dispatcher -> in-process deferred loop drains del-contended-live without host restart.
            releaseBlocker.TrySetResult();
            var completedId = await drainedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("del-contended-live", completedId);
            Assert.False(inboxStore.ContainsPending("del-contended-live"));
            Assert.Contains($"add:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);

            await replayService.StopAsync(CancellationToken.None);
            await dispatcher.StopAsync(CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(inboxDir))
            {
                Directory.Delete(inboxDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ProcessWebhookAsync_AnonymousPersistedDeliveryInterruptedAtShutdown_RemainsPendingWithoutQuarantine()
    {
        var inboxDir = Path.Combine(Path.GetTempPath(), $"abaci_r86_anon_shutdown_{Guid.NewGuid():N}");
        try
        {
            var inboxStore = new FileWebhookInboxStore(inboxDir, maxCapacity: 8, maxInboxBytes: 1024 * 1024);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var github = Substitute.For<IGitHubService>();
            github.GetPullRequestAsync("owner", "repo", 109, Arg.Any<CancellationToken>())
                .Returns(async ci =>
                {
                    entered.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ci.ArgAt<CancellationToken>(3));
                    return (OctokitPullRequest?)new OctokitPullRequest();
                });

            var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
            var mutex = new abaci_bot.Pipelines.LabelMutexEngine();
            var lockMgr = new abaci_bot.Pipelines.PullRequestLockManager();
            var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(
                new abaci_bot.Pipelines.IPullRequestModule[] { new WorkflowStateModule() }, mutex, github);
            using var dispatcher = new WebhookDispatcher(capacity: 4, maxConcurrency: 1, maxAttempts: 1, inboxStore: inboxStore);
            await dispatcher.StartAsync(CancellationToken.None);

            var processor = new TestGitHubWebhookProcessor(
                github, config, pipeline, lockMgr, mutex, dispatcher: dispatcher, inboxStore: inboxStore);

            // Omit X-GitHub-Delivery header to exercise anonymous "anon-..." key on forced shutdown.
            var headers = new WebhookHeaders { Event = "pull_request", Delivery = null };
            var evt = processor.DeserializeWebhookEvent(headers, BuildValidPullRequestOpenedPayload(109L, "sha-anon-shut"));
            await processor.ProcessWebhookAsync(headers, evt);

            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var immediateShutdown = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            await dispatcher.StopAsync(immediateShutdown.Token);

            var stats = inboxStore.GetStats();
            Assert.Equal(1, stats.PendingCount);
            Assert.Equal(0, stats.QuarantinedCount);
        }
        finally
        {
            if (Directory.Exists(inboxDir))
            {
                Directory.Delete(inboxDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task WebhookInboxReplayService_InfrastructureErrorLeavesPendingWhileCorruptPayloadQuarantines()
    {
        var inboxDir = Path.Combine(Path.GetTempPath(), $"abaci_r86_nonpoison_{Guid.NewGuid():N}");
        try
        {
            var inboxStore = new FileWebhookInboxStore(inboxDir, maxCapacity: 8, maxInboxBytes: 1024 * 1024);
            inboxStore.TryPersist(new PersistedWebhookDelivery(
                "del-infra-err",
                "pull_request",
                "pull_request.opened",
                new Dictionary<string, string>(),
                BuildValidPullRequestOpenedPayload(110L, "sha-infra"),
                DateTimeOffset.UtcNow));
            inboxStore.TryPersist(new PersistedWebhookDelivery(
                "del-corrupt-json",
                "pull_request",
                "pull_request.opened",
                new Dictionary<string, string>(),
                "{not-valid-json",
                DateTimeOffset.UtcNow.AddSeconds(1)));

            var throwingDispatcher = Substitute.For<IWebhookDispatcher>();
            throwingDispatcher.TryEnqueue(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<Func<CancellationToken, ValueTask>>(),
                Arg.Any<Action?>(),
                Arg.Any<Action?>(),
                Arg.Any<Action<int, DateTimeOffset?>?>(),
                Arg.Any<Action?>(),
                Arg.Any<int>(),
                Arg.Any<TimeSpan?>()).Returns<bool>(_ => throw new IOException("Transient filesystem/socket issue"));

            var github = new FakeGitHubService();
            var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
            var mutex = new abaci_bot.Pipelines.LabelMutexEngine();
            var lockMgr = new abaci_bot.Pipelines.PullRequestLockManager();
            var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(
                new abaci_bot.Pipelines.IPullRequestModule[] { new WorkflowStateModule() }, mutex, github);
            var processor = new TestGitHubWebhookProcessor(
                github, config, pipeline, lockMgr, mutex, dispatcher: throwingDispatcher, inboxStore: inboxStore);

            using var replayService = new WebhookInboxReplayService(inboxStore, processor);
            await replayService.StartAsync(CancellationToken.None);

            // Corrupt payload is quarantined; valid delivery hitting IOException stays pending.
            Assert.True(inboxStore.ContainsPending("del-infra-err"));
            Assert.False(inboxStore.ContainsPending("del-corrupt-json"));
            Assert.Equal(1, inboxStore.GetStats().PendingCount);
            Assert.Equal(1, inboxStore.GetStats().QuarantinedCount);

            await replayService.StopAsync(CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(inboxDir))
            {
                Directory.Delete(inboxDir, recursive: true);
            }
        }
    }

    private sealed class SignalOnCompleteInboxStore(IWebhookInboxStore inner, string targetDeliveryId, TaskCompletionSource<string> tcs)
        : IWebhookInboxStore
    {
        public WebhookInboxPersistResult TryPersist(PersistedWebhookDelivery delivery) => inner.TryPersist(delivery);
        public bool ContainsPending(string deliveryId) => inner.ContainsPending(deliveryId);
        public void UpdateRetryState(string deliveryId, int nextAttempt, DateTimeOffset? nextEligibleAtUtc) =>
            inner.UpdateRetryState(deliveryId, nextAttempt, nextEligibleAtUtc);
        public void MarkCompleted(string deliveryId)
        {
            inner.MarkCompleted(deliveryId);
            if (string.Equals(deliveryId, targetDeliveryId, StringComparison.Ordinal))
            {
                tcs.TrySetResult(deliveryId);
            }
        }
        public void Quarantine(string deliveryId, string reason) => inner.Quarantine(deliveryId, reason);
        public IReadOnlyList<PersistedWebhookDelivery> LoadPendingOrdered() => inner.LoadPendingOrdered();
        public WebhookInboxStats GetStats() => inner.GetStats();
    }

    private sealed class SignalWhenAllCompletedInboxStore(IWebhookInboxStore inner, Action onCompleted) : IWebhookInboxStore
    {
        public WebhookInboxPersistResult TryPersist(PersistedWebhookDelivery delivery) => inner.TryPersist(delivery);
        public bool ContainsPending(string deliveryId) => inner.ContainsPending(deliveryId);
        public void UpdateRetryState(string deliveryId, int nextAttempt, DateTimeOffset? nextEligibleAtUtc) =>
            inner.UpdateRetryState(deliveryId, nextAttempt, nextEligibleAtUtc);
        public void MarkCompleted(string deliveryId)
        {
            inner.MarkCompleted(deliveryId);
            onCompleted();
        }
        public void Quarantine(string deliveryId, string reason) => inner.Quarantine(deliveryId, reason);
        public IReadOnlyList<PersistedWebhookDelivery> LoadPendingOrdered() => inner.LoadPendingOrdered();
        public WebhookInboxStats GetStats() => inner.GetStats();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessWebhookAsync_WhenTryPersistThrowsStorageError_ReleasesClaimAndAllowsImmediateRedeliver(bool useUnauthorizedAccess)
    {
        var inboxDir = Path.Combine(Path.GetTempPath(), $"abaci_r89_persist_fault_{Guid.NewGuid():N}");
        try
        {
            var realInbox = new FileWebhookInboxStore(inboxDir, maxCapacity: 8, maxInboxBytes: 1024 * 1024);
            var deliveryId = useUnauthorizedAccess ? "del-unauth-fault" : "del-io-fault";
            var completedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var throwOnFirstPersist = true;

            var faultyInbox = Substitute.For<IWebhookInboxStore>();
            faultyInbox.ContainsPending(Arg.Any<string>()).Returns(ci => realInbox.ContainsPending(ci.Arg<string>()));
            faultyInbox.TryPersist(Arg.Any<PersistedWebhookDelivery>()).Returns(ci =>
            {
                if (throwOnFirstPersist)
                {
                    throwOnFirstPersist = false;
                    throw useUnauthorizedAccess
                        ? new UnauthorizedAccessException("Permission denied writing inbox file")
                        : new IOException("No space left on device");
                }

                return realInbox.TryPersist(ci.Arg<PersistedWebhookDelivery>());
            });
            faultyInbox.When(s => s.MarkCompleted(Arg.Any<string>())).Do(ci =>
            {
                var id = ci.Arg<string>();
                realInbox.MarkCompleted(id);
                if (string.Equals(id, deliveryId, StringComparison.Ordinal))
                {
                    completedTcs.TrySetResult(id);
                }
            });

            var runtimeHealth = new RuntimeHealthState();
            var fakeTime = new TestFakeTimeProvider(new DateTimeOffset(2026, 11, 29, 15, 0, 0, TimeSpan.Zero));
            var github = new FakeGitHubService();
            var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
            var mutex = new abaci_bot.Pipelines.LabelMutexEngine();
            var lockMgr = new abaci_bot.Pipelines.PullRequestLockManager();
            var pipeline = new abaci_bot.Pipelines.PullRequestPipeline(
                new abaci_bot.Pipelines.IPullRequestModule[] { new WorkflowStateModule() }, mutex, github);
            using var dispatcher = new WebhookDispatcher(capacity: 4, maxConcurrency: 1, maxAttempts: 1, inboxStore: faultyInbox);
            await dispatcher.StartAsync(CancellationToken.None);

            var processor = new TestGitHubWebhookProcessor(
                github, config, pipeline, lockMgr, mutex, timeProvider: fakeTime, dispatcher: dispatcher, inboxStore: faultyInbox, runtimeHealth: runtimeHealth);

            var headers = new WebhookHeaders { Event = "pull_request", Delivery = deliveryId };
            var payload = BuildValidPullRequestOpenedPayload(112L, "sha-persist-fault");

            // 1. First delivery fails during TryPersist -> must surface exception and release 10-minute dedup claim.
            var evt1 = processor.DeserializeWebhookEvent(headers, payload);
            if (useUnauthorizedAccess)
            {
                await Assert.ThrowsAsync<UnauthorizedAccessException>(async () => await processor.ProcessWebhookAsync(headers, evt1));
            }
            else
            {
                await Assert.ThrowsAsync<IOException>(async () => await processor.ProcessWebhookAsync(headers, evt1));
            }

            Assert.Contains($"Failed to persist webhook delivery '{deliveryId}'", runtimeHealth.GetLastError().LastError, StringComparison.Ordinal);
            Assert.Empty(github.LabelOperations);

            // 2. Immediate manual Redeliver within the same timestamp/TTL must NOT be skipped as duplicate.
            var evt2 = processor.DeserializeWebhookEvent(headers, payload);
            await processor.ProcessWebhookAsync(headers, evt2);

            var completedId = await completedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(deliveryId, completedId);
            Assert.Contains($"add:{GitHubLabels.WorkflowReadyForReview}", github.LabelOperations);
            Assert.False(realInbox.ContainsPending(deliveryId));

            await dispatcher.StopAsync(CancellationToken.None);
        }
        finally
        {
            if (Directory.Exists(inboxDir))
            {
                Directory.Delete(inboxDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("not-json-at-all")]
    [InlineData("{\"action\":\"closed\",\"issue\":{\"number\":1}}")]
    public async Task DeserializeAndProcessWebhookAsync_IssuesEvent_IgnoredCleanlyWithoutError(string rawBody)
    {
        var github = new FakeGitHubService();
        var config = new ConfigurationBuilder().Build();
        var runtimeHealth = new RuntimeHealthState();
        var processor = new GitHubWebhookProcessor(
            github,
            config,
            GitHubWebhookProcessor.CreateDefaultPipeline(github),
            new abaci_bot.Pipelines.PullRequestLockManager(),
            new abaci_bot.Pipelines.LabelMutexEngine(),
            runtimeHealth: runtimeHealth);

        var headers = new WebhookHeaders
        {
            Event = "issues",
            Delivery = "deliv-issues-" + Guid.NewGuid().ToString("N")
        };

        var webhookEvent = processor.DeserializeWebhookEvent(headers, rawBody);
        await processor.ProcessWebhookAsync(headers, webhookEvent, CancellationToken.None);

        Assert.NotNull(webhookEvent);
        Assert.Null(runtimeHealth.GetLastError().LastError);
        Assert.Empty(github.LabelOperations);
    }

    [Fact]
    public async Task ReplayPersistedDeliveryAsync_IssuesEvent_MarksInboxDeliveryCompleted()
    {
        var github = new FakeGitHubService();
        var config = new ConfigurationBuilder().Build();
        var inboxStore = Substitute.For<IWebhookInboxStore>();
        var processor = new GitHubWebhookProcessor(
            github,
            config,
            GitHubWebhookProcessor.CreateDefaultPipeline(github),
            new abaci_bot.Pipelines.PullRequestLockManager(),
            new abaci_bot.Pipelines.LabelMutexEngine(),
            inboxStore: inboxStore);

        var deliveryId = "replay-issues-" + Guid.NewGuid().ToString("N");
        var delivery = new PersistedWebhookDelivery(
            deliveryId,
            "issues",
            "issues.closed",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            "{\"action\":\"closed\",\"issue\":{\"number\":1}}",
            DateTimeOffset.UtcNow,
            1,
            DateTimeOffset.UtcNow);

        await processor.ReplayPersistedDeliveryAsync(delivery, CancellationToken.None);

        inboxStore.Received(1).MarkCompleted(deliveryId);
        Assert.Empty(github.LabelOperations);
    }

    private sealed class TestFakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;
        public TestFakeTimeProvider(DateTimeOffset initial) => _utcNow = initial;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    #endregion
}
