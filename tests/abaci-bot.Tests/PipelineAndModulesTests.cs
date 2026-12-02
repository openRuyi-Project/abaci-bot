using System.Runtime.CompilerServices;
using abaci_bot.Contexts;
using abaci_bot.Modules;
using abaci_bot.Options;
using abaci_bot.Pipelines;
using abaci_bot.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Octokit;
using WebhookIssue = Octokit.Webhooks.Models.Issue;
using WebhookIssueCommentCreatedEvent = Octokit.Webhooks.Events.IssueComment.IssueCommentCreatedEvent;
using WebhookIssueCommentEvent = Octokit.Webhooks.Events.IssueCommentEvent;
using WebhookIssueCommentAction = Octokit.Webhooks.Events.IssueComment.IssueCommentAction;
using WebhookIssuePullRequest = Octokit.Webhooks.Models.IssuePullRequest;
using WebhookLabel = Octokit.Webhooks.Models.Label;
using WebhookPullRequest = Octokit.Webhooks.Models.PullRequestEvent.PullRequest;
using WebhookPullRequestAction = Octokit.Webhooks.Events.PullRequest.PullRequestAction;
using WebhookPullRequestAssignedEvent = Octokit.Webhooks.Events.PullRequest.PullRequestAssignedEvent;
using WebhookPullRequestEvent = Octokit.Webhooks.Events.PullRequestEvent;
using WebhookPullRequestReviewAction = Octokit.Webhooks.Events.PullRequestReview.PullRequestReviewAction;
using WebhookPullRequestReviewEvent = Octokit.Webhooks.Events.PullRequestReviewEvent;
using WebhookPullRequestReviewSubmittedEvent = Octokit.Webhooks.Events.PullRequestReview.PullRequestReviewSubmittedEvent;
using WebhookPullRequestUnlabeledEvent = Octokit.Webhooks.Events.PullRequest.PullRequestUnlabeledEvent;
using WebhookRepository = Octokit.Webhooks.Models.Repository;
using WebhookSimplePullRequest = Octokit.Webhooks.Models.SimplePullRequest;
using WebhookUser = Octokit.Webhooks.Models.User;
using Xunit;

namespace abaci_bot.Tests;

public class PipelineAndModulesTests
{
    #region TheoryData for StringEnums

    public static TheoryData<WebhookPullRequestReviewAction> NonSubmittedReviewActions => new()
    {
        WebhookPullRequestReviewAction.Dismissed,
        WebhookPullRequestReviewAction.Edited
    };

    public static TheoryData<WebhookIssueCommentAction> NonCreatedCommentActions => new()
    {
        WebhookIssueCommentAction.Edited,
        WebhookIssueCommentAction.Deleted
    };

    public static TheoryData<WebhookPullRequestAction> UnhandledPrActions => new()
    {
        WebhookPullRequestAction.Assigned,
        WebhookPullRequestAction.Unassigned,
        WebhookPullRequestAction.ReviewRequested
    };

    #endregion

    #region LabelMutexEngine Tests

    [Fact]
    public void LabelMutexEngine_EvictsOtherMembersInSameWorkflowGroup()
    {
        var engine = new LabelMutexEngine();
        var existing = new[] { GitHubLabels.WorkflowReadyForReview, "CI" };
        var toAdd = new[] { GitHubLabels.WorkflowInDev };
        var toRemove = new List<string>();

        var diff = engine.ComputeDiff(existing, toAdd, toRemove);

        Assert.Contains(GitHubLabels.WorkflowInDev, diff.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowReadyForReview, diff.LabelsToRemove);
        Assert.DoesNotContain("CI", diff.LabelsToRemove);
    }

    [Fact]
    public void LabelMutexEngine_CommunityGroup_EvictsConflictingCommunityLabel()
    {
        var engine = new LabelMutexEngine();
        var existing = new[] { "Community: Contribution" };
        var toAdd = new[] { "Community: Student contribution" };
        var toRemove = new List<string>();

        var diff = engine.ComputeDiff(existing, toAdd, toRemove);

        Assert.Contains("Community: Student contribution", diff.LabelsToAdd);
        Assert.Contains("Community: Contribution", diff.LabelsToRemove);
    }

    [Fact]
    public void LabelMutexEngine_MultipleCandidatesInSameGroup_DeterministicWinnerWithoutAnnihilation()
    {
        var engine = new LabelMutexEngine();
        var existingEmpty = Array.Empty<string>();
        var toAdd = new[] { "Target: Rolling", "Target: LTS" }; // e.g. two modules declared targets
        var toRemove = new List<string>();

        var diff = engine.ComputeDiff(existingEmpty, toAdd, toRemove);

        // The last candidate ("Target: LTS") must win, not annihilate both
        Assert.Single(diff.LabelsToAdd);
        Assert.Contains("Target: LTS", diff.LabelsToAdd);
        Assert.Empty(diff.LabelsToRemove);

        // When existing has LTS and candidates declare [LTS, Rolling], Rolling wins and LTS is evicted:
        var existingLts = new[] { "Target: LTS" };
        var diffReverse = engine.ComputeDiff(existingLts, new[] { "Target: LTS", "Target: Rolling" }, toRemove);
        Assert.Single(diffReverse.LabelsToAdd);
        Assert.Contains("Target: Rolling", diffReverse.LabelsToAdd);
        Assert.Contains("Target: LTS", diffReverse.LabelsToRemove);
    }

    [Fact]
    public void LabelMutexEngine_ConflictResolution_AddTakesPrecedenceOverRemove()
    {
        var engine = new LabelMutexEngine();
        var existing = Array.Empty<string>();
        var toAdd = new[] { GitHubLabels.WorkflowReadyForReview };
        var toRemove = new[] { GitHubLabels.WorkflowReadyForReview };

        var diff = engine.ComputeDiff(existing, toAdd, toRemove);

        Assert.Contains(GitHubLabels.WorkflowReadyForReview, diff.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.WorkflowReadyForReview, diff.LabelsToRemove);
    }

    [Fact]
    public void LabelMutexEngine_NegativePath_EmptyChangesProduceEmptyDiff()
    {
        var engine = new LabelMutexEngine();
        var existing = new[] { "Workflow: In Review", "CI" };

        var diff = engine.ComputeDiff(existing, Array.Empty<string>(), Array.Empty<string>());

        Assert.Empty(diff.LabelsToAdd);
        Assert.Empty(diff.LabelsToRemove);
    }

    [Fact]
    public void LabelMutexEngine_NegativePath_NonMutexLabelsPreservedWithoutInterference()
    {
        var engine = new LabelMutexEngine();
        var existing = new[] { "Custom: One" };
        var toAdd = new[] { "Custom: Two" };
        var toRemove = new List<string>();

        var diff = engine.ComputeDiff(existing, toAdd, toRemove);

        Assert.Contains("Custom: Two", diff.LabelsToAdd);
        Assert.Empty(diff.LabelsToRemove);
    }

    [Fact]
    public void LabelMutexEngine_CompetingLabelsInSameGroup_DeterministicLastWins()
    {
        var engine = new LabelMutexEngine();
        var existing = new[] { GitHubLabels.WorkflowBlocked };
        var toAddForward = new[] { GitHubLabels.WorkflowInDev, GitHubLabels.WorkflowInReview, GitHubLabels.WorkflowReadyForReview };
        var diffForward = engine.ComputeDiff(existing, toAddForward, Array.Empty<string>());

        Assert.Equal(new[] { GitHubLabels.WorkflowReadyForReview }, diffForward.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowBlocked, diffForward.LabelsToRemove);

        // Reversed order should pick the reversed winner (last scheduled addition)
        var toAddReverse = new[] { GitHubLabels.WorkflowReadyForReview, GitHubLabels.WorkflowInDev };
        var diffReverse = engine.ComputeDiff(existing, toAddReverse, Array.Empty<string>());

        Assert.Equal(new[] { GitHubLabels.WorkflowInDev }, diffReverse.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowBlocked, diffReverse.LabelsToRemove);
    }

    [Fact]
    public void LabelMutexEngine_RedundantAdditions_FilteredOut()
    {
        var engine = new LabelMutexEngine();
        var existing = new[] { GitHubLabels.WorkflowInReview, "CI" };
        var toAdd = new[] { "CI" };
        var toRemove = new List<string>();

        var diff = engine.ComputeDiff(existing, toAdd, toRemove);

        Assert.Empty(diff.LabelsToAdd);
        Assert.Empty(diff.LabelsToRemove);
    }

    [Fact]
    public void LabelMutexEngine_RemovalsForMissingLabels_FilteredOut()
    {
        var engine = new LabelMutexEngine();
        var existing = new[] { GitHubLabels.WorkflowInReview };
        var toAdd = Array.Empty<string>();
        var toRemove = new[] { GitHubLabels.WorkflowInDev, GitHubLabels.WorkflowReadyForReview };

        var diff = engine.ComputeDiff(existing, toAdd, toRemove);

        // Neither InDev nor ReadyForReview exist on the PR, so redundant removals are filtered out
        Assert.Empty(diff.LabelsToRemove);
        Assert.Empty(diff.LabelsToAdd);
    }

    [Fact]
    public void LabelMutexEngine_MixedCaseCandidatesAndExisting_DeterministicResolutionAndFiltering()
    {
        var engine = new LabelMutexEngine();
        // Existing has mixed-case label from group 1 ("workflow: in dev")
        var existing = new[] { "workflow: in dev", "ci" };
        // Competing additions with various casings: lowercase then uppercase
        var toAdd = new[] { "workflow: ready for review", "WORKFLOW: IN REVIEW" };
        // Redundant removal with mixed case for a label that does NOT exist
        var toRemove = new[] { "WORKFLOW: BLOCKED" };

        var diff = engine.ComputeDiff(existing, toAdd, toRemove);

        // Deterministic last-wins: "WORKFLOW: IN REVIEW" wins over "workflow: ready for review"
        Assert.Single(diff.LabelsToAdd);
        Assert.Contains("WORKFLOW: IN REVIEW", diff.LabelsToAdd);

        // Existing conflicting member "workflow: in dev" must be evicted
        Assert.Single(diff.LabelsToRemove);
        Assert.Contains(GitHubLabels.WorkflowInDev, diff.LabelsToRemove);

        // Redundant removal "WORKFLOW: BLOCKED" was filtered out because it did not exist
        Assert.DoesNotContain("WORKFLOW: BLOCKED", diff.LabelsToRemove);
    }

    [Fact]
    public void LabelMutexEngine_RedundantAdditionWithDifferentCasing_FilteredOut()
    {
        var engine = new LabelMutexEngine();
        var existing = new[] { "Workflow: In Review" };
        var toAdd = new[] { "workflow: in review" };

        var diff = engine.ComputeDiff(existing, toAdd, Array.Empty<string>());

        Assert.Empty(diff.LabelsToAdd);
        Assert.Empty(diff.LabelsToRemove);
    }

    [Fact]
    public void LabelMutexEngine_SecondRunAfterApplyingDiff_ProducesEmptyDiff()
    {
        var engine = new LabelMutexEngine();
        var initialExisting = new[] { GitHubLabels.WorkflowReadyForReview };
        var desiredAdd = new[] { GitHubLabels.WorkflowInReview };
        var desiredRemove = new[] { GitHubLabels.WorkflowReadyForReview };

        // First run: schedules addition of InReview and removal of ReadyForReview
        var diff1 = engine.ComputeDiff(initialExisting, desiredAdd, desiredRemove);
        Assert.Equal(new[] { GitHubLabels.WorkflowInReview }, diff1.LabelsToAdd);
        Assert.Equal(new[] { GitHubLabels.WorkflowReadyForReview }, diff1.LabelsToRemove);

        // Apply diff to simulate remote state
        var updatedExisting = initialExisting
            .Except(diff1.LabelsToRemove, StringComparer.OrdinalIgnoreCase)
            .Concat(diff1.LabelsToAdd)
            .ToList();

        // Second run with the same module desires: must produce empty diff
        var diff2 = engine.ComputeDiff(updatedExisting, desiredAdd, desiredRemove);

        Assert.Empty(diff2.LabelsToAdd);
        Assert.Empty(diff2.LabelsToRemove);
    }

    [Fact]
    public void LabelMutexEngine_AttentionFreshnessGroup_EvictsNewAndStaleMutuallyWithoutTouchingStaleExempt()
    {
        var engine = new LabelMutexEngine();

        var staleDiff = engine.ComputeDiff(
            new[] { GitHubLabels.StatusNew, GitHubLabels.StatusStaleExempt },
            new[] { GitHubLabels.StatusStale },
            Array.Empty<string>());

        Assert.Equal(new[] { GitHubLabels.StatusStale }, staleDiff.LabelsToAdd);
        Assert.Equal(new[] { GitHubLabels.StatusNew }, staleDiff.LabelsToRemove);
        Assert.DoesNotContain(GitHubLabels.StatusStaleExempt, staleDiff.LabelsToRemove);

        var newDiff = engine.ComputeDiff(
            new[] { GitHubLabels.StatusStale, GitHubLabels.StatusStaleExempt },
            new[] { GitHubLabels.StatusNew },
            Array.Empty<string>());

        Assert.Equal(new[] { GitHubLabels.StatusNew }, newDiff.LabelsToAdd);
        Assert.Equal(new[] { GitHubLabels.StatusStale }, newDiff.LabelsToRemove);
        Assert.DoesNotContain(GitHubLabels.StatusStaleExempt, newDiff.LabelsToRemove);
    }
    #endregion

    #region PullRequestLockManager Tests

    [Fact]
    public async Task PullRequestLockManager_SerializesExecutionOnSamePr()
    {
        var manager = new PullRequestLockManager();
        var executionOrder = new List<int>();
        var task1Acquired = new TaskCompletionSource();

        var task1 = Task.Run(async () =>
        {
            using (await manager.AcquireLockAsync("owner", "repo", 1))
            {
                task1Acquired.SetResult();
                executionOrder.Add(1);
                await Task.Delay(50);
                executionOrder.Add(2);
            }
        });

        // Ensure task1 has acquired the lock before launching task2
        await task1Acquired.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var task2 = Task.Run(async () =>
        {
            using (await manager.AcquireLockAsync("owner", "repo", 1))
            {
                executionOrder.Add(3);
            }
        });

        await Task.WhenAll(task1, task2);

        // task2 must execute only after task1 releases lock
        Assert.Equal(new[] { 1, 2, 3 }, executionOrder);
    }

    [Fact]
    public async Task PullRequestLockManager_AllowsConcurrentExecutionOnDifferentPrs()
    {
        var manager = new PullRequestLockManager();
        var started1 = new TaskCompletionSource();
        var canFinish1 = new TaskCompletionSource();
        var ran2 = false;

        var task1 = Task.Run(async () =>
        {
            using (await manager.AcquireLockAsync("owner", "repo", 1))
            {
                started1.SetResult();
                await canFinish1.Task;
            }
        });

        await started1.Task;

        var task2 = Task.Run(async () =>
        {
            using (await manager.AcquireLockAsync("owner", "repo", 2))
            {
                ran2 = true;
            }
        });

        await task2;
        Assert.True(ran2);

        canFinish1.SetResult();
        await task1;
    }

    [Fact]
    public async Task PullRequestLockManager_EvictsSemaphoreWhenUnused_PreventingMemoryLeak()
    {
        var manager = new PullRequestLockManager();
        Assert.Equal(0, manager.ActiveLockCount);

        // Acquire and release
        using (await manager.AcquireLockAsync("owner", "repo", 100))
        {
            Assert.Equal(1, manager.ActiveLockCount);
        }

        // Must be evicted immediately upon release
        Assert.Equal(0, manager.ActiveLockCount);
    }

    [Fact]
    public async Task PullRequestLockManager_WhenAcquisitionCancelled_CleansUpReferenceCount()
    {
        var manager = new PullRequestLockManager();

        // Thread 1 acquires lock
        var lock1 = await manager.AcquireLockAsync("owner", "repo", 100);
        Assert.Equal(1, manager.ActiveLockCount);

        // Thread 2 attempts to acquire with cancelled token
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await manager.AcquireLockAsync("owner", "repo", 100, cts.Token);
        });

        // Refcount decremented on cancellation; 1 active lock remains (held by thread 1)
        Assert.Equal(1, manager.ActiveLockCount);

        // Disposing thread 1's lock brings count to 0
        lock1.Dispose();
        Assert.Equal(0, manager.ActiveLockCount);
    }

    #endregion

    #region PullRequestPipeline & Fail-Fast Tests

    [Fact]
    public async Task PullRequestPipeline_ExecutesModulesInPriorityOrder()
    {
        var executionList = new List<string>();

        var moduleA = Substitute.For<IPullRequestModule>();
        moduleA.ModuleName.Returns("ModuleA");
        moduleA.Priority.Returns(50);
        moduleA.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        moduleA.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci => { executionList.Add("A"); return Task.CompletedTask; });

        var moduleB = Substitute.For<IPullRequestModule>();
        moduleB.ModuleName.Returns("ModuleB");
        moduleB.Priority.Returns(10);
        moduleB.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        moduleB.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci => { executionList.Add("B"); return Task.CompletedTask; });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { moduleA, moduleB }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, mockRefresh: true);
        await pipeline.ExecuteAsync(context);

        Assert.Equal(new[] { "B", "A" }, executionList);
    }

    [Fact]
    public async Task PullRequestPipeline_FailFast_WhenModuleThrows_DoesNotFlushDirtyState()
    {
        var module1 = Substitute.For<IPullRequestModule>();
        module1.Priority.Returns(10);
        module1.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module1.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add("Dirty: Label");
                return Task.CompletedTask;
            });

        var module2 = Substitute.For<IPullRequestModule>();
        module2.Priority.Returns(20);
        module2.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module2.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("Simulation of external failure"));

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module1, module2 }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, mockRefresh: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => pipeline.ExecuteAsync(context));

        // GitHub API must NEVER be called to write back dirty labels
        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default!);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!);
    }

    [Fact]
    public async Task PullRequestPipeline_NegativePath_NoChangesMakesZeroApiCalls()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub);
        await pipeline.ExecuteAsync(context);

        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default!);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!);
    }

    [Fact]
    public async Task PullRequestPipeline_PartialWriteFailure_RecoversAndRetries()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, prNumber: 100, existingLabels: new[] { GitHubLabels.WorkflowReadyForReview });

        // AddLabelsAsync succeeds
        gitHub.AddLabelsAsync("owner", "repo", 100, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        // First call to RemoveLabelAsync fails with simulated network error
        var removeCallCount = 0;
        gitHub.RemoveLabelAsync("owner", "repo", 100, GitHubLabels.WorkflowReadyForReview, Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                removeCallCount++;
                if (removeCallCount == 1)
                {
                    throw new InvalidOperationException("Simulated transient socket reset");
                }
                return Task.CompletedTask;
            });

        // Fresh PR loaded during recovery reflects the newly added label and old label
        var initialPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        var labelInReview = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(labelInReview, GitHubLabels.WorkflowInReview);
        var labelReady = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(labelReady, GitHubLabels.WorkflowReadyForReview);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(initialPr, new[] { labelReady });
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, new[] { labelInReview, labelReady });

        var prCallCount = 0;
        gitHub.GetPullRequestAsync("owner", "repo", 100, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<PullRequest?>(++prCallCount == 1 ? initialPr : freshPr));

        // Execute pipeline: should catch the partial failure, query GetPullRequestAsync, recompute diff, and retry
        await pipeline.ExecuteAsync(context);

        // Verify recovery fetched fresh PR state and retried removal
        await gitHub.Received(2).GetPullRequestAsync("owner", "repo", 100, Arg.Any<CancellationToken>());
        Assert.Equal(2, removeCallCount);

        // Verify final state: addition occurred once, removal retried to completion
        await gitHub.Received(1).AddLabelsAsync("owner", "repo", 100, Arg.Is<string[]>(a => a.Contains(GitHubLabels.WorkflowInReview)), Arg.Any<CancellationToken>());
        await gitHub.Received(2).RemoveLabelAsync("owner", "repo", 100, GitHubLabels.WorkflowReadyForReview, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PullRequestPipeline_LabelRecoverySucceeded_AppliesMilestoneAndCommentsOnce()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                ctx.TargetMilestone = 42;
                ctx.AddPendingComment("#### Recovered Summary");
                ctx.PendingNotices.Add(new NoticeIntent(GovernanceCommentFormatter.WipDraftTipMarker, "Notice after recovery"));
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);
        var context = CreateMockContext(gitHub, prNumber: 101, existingLabels: Array.Empty<string>());

        var order = new List<string>();
        var addCalls = 0;
        gitHub.AddLabelsAsync("owner", "repo", 101, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                addCalls++;
                if (addCalls == 1)
                {
                    throw new HttpRequestException("502", null, System.Net.HttpStatusCode.BadGateway);
                }
                order.Add("add-retry-ok");
                return Task.CompletedTask;
            });

        gitHub.SetIssueMilestoneAsync("owner", "repo", 101, 42, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                order.Add("milestone");
                return Task.CompletedTask;
            });

        gitHub.CreateCommentAsync("owner", "repo", 101, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var body = ci.ArgAt<string>(3);
                order.Add(body.Contains("Notice after recovery", StringComparison.Ordinal) ? "notice" : "comment");
                return Task.FromResult(new IssueComment());
            });

        var emptyPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(emptyPr, Array.Empty<Label>());
        gitHub.GetPullRequestAsync("owner", "repo", 101, Arg.Any<CancellationToken>())
            .Returns(emptyPr);

        await pipeline.ExecuteAsync(context);

        Assert.Equal(2, addCalls);
        Assert.Equal(new[] { "add-retry-ok", "milestone", "comment", "notice" }, order);
        await gitHub.Received(1).SetIssueMilestoneAsync("owner", "repo", 101, 42, Arg.Any<CancellationToken>());
        await gitHub.Received(2).CreateCommentAsync("owner", "repo", 101, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PullRequestPipeline_LabelRecoveryFailed_ThrowsAggregateExceptionWithoutMilestoneOrComments()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                ctx.TargetMilestone = 42;
                ctx.AddPendingComment("#### Should Not Post");
                ctx.PendingNotices.Add(new NoticeIntent(GovernanceCommentFormatter.WipDraftTipMarker, "Notice Should Not Post"));
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);
        var context = CreateMockContext(gitHub, prNumber: 102, existingLabels: Array.Empty<string>());

        gitHub.AddLabelsAsync("owner", "repo", 102, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new HttpRequestException("502", null, System.Net.HttpStatusCode.BadGateway));

        var initialPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(initialPr, Array.Empty<Label>());
        var prCalls = 0;
        gitHub.GetPullRequestAsync("owner", "repo", 102, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                prCalls++;
                if (prCalls == 1)
                {
                    return Task.FromResult<PullRequest?>(initialPr);
                }
                throw new InvalidOperationException("Simulated recovery fetch failure");
            });

        await Assert.ThrowsAsync<AggregateException>(() => pipeline.ExecuteAsync(context));

        await gitHub.DidNotReceive().SetIssueMilestoneAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<CancellationToken>());
        await gitHub.DidNotReceive().CreateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PullRequestPipeline_LabelRecoverySucceededAndMilestoneFails_StillDeliversCommentsAndNoticesAndRecordsHealth()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                ctx.TargetMilestone = 42;
                ctx.AddPendingComment("#### Comment after recovery and milestone failure");
                ctx.PendingNotices.Add(new NoticeIntent(GovernanceCommentFormatter.WipDraftTipMarker, "Notice after recovery and milestone failure"));
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var health = new RuntimeHealthState();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, runtimeHealth: health);
        var context = CreateMockContext(gitHub, prNumber: 103, existingLabels: Array.Empty<string>());

        var addCalls = 0;
        gitHub.AddLabelsAsync("owner", "repo", 103, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                addCalls++;
                if (addCalls == 1)
                {
                    throw new HttpRequestException("502", null, System.Net.HttpStatusCode.BadGateway);
                }
                return Task.CompletedTask;
            });

        gitHub.SetIssueMilestoneAsync("owner", "repo", 103, 42, Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("Milestone failure after label recovery"));

        var postedBodies = new List<string>();
        gitHub.CreateCommentAsync("owner", "repo", 103, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                postedBodies.Add(ci.ArgAt<string>(3));
                return Task.FromResult(new IssueComment());
            });

        var emptyPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(emptyPr, Array.Empty<Label>());
        gitHub.GetPullRequestAsync("owner", "repo", 103, Arg.Any<CancellationToken>())
            .Returns(emptyPr);

        await pipeline.ExecuteAsync(context);

        Assert.Equal(2, addCalls);
        await gitHub.Received(1).SetIssueMilestoneAsync("owner", "repo", 103, 42, Arg.Any<CancellationToken>());
        Assert.Equal(2, postedBodies.Count);
        Assert.Contains(postedBodies, b => b.Contains("Comment after recovery and milestone failure", StringComparison.Ordinal));
        Assert.Contains(postedBodies, b => b.Contains("Notice after recovery and milestone failure", StringComparison.Ordinal));
        Assert.Contains("Milestone assignment failure", health.GetLastError().LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PullRequestPipeline_RecoveryFailure_ThrowsAggregateException()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);
        var context = CreateMockContext(gitHub, prNumber: 100, existingLabels: new[] { GitHubLabels.WorkflowReadyForReview });

        // Initial write fails
        gitHub.AddLabelsAsync("owner", "repo", 100, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("Initial write failed")));

        var prCallCount = 0;
        var initialPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(initialPr, new[] { (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label)) });

        // Call 1 is post-lock refresh; call 2 is automated recovery
        gitHub.GetPullRequestAsync("owner", "repo", 100, Arg.Any<CancellationToken>())
            .Returns(_ => ++prCallCount == 1
                ? Task.FromResult<PullRequest?>(initialPr)
                : Task.FromException<PullRequest?>(new HttpRequestException("Remote network unreachable")));

        var aggEx = await Assert.ThrowsAsync<AggregateException>(() => pipeline.ExecuteAsync(context));
        Assert.Equal(2, aggEx.InnerExceptions.Count);
        Assert.IsType<InvalidOperationException>(aggEx.InnerExceptions[0]);
        Assert.IsType<HttpRequestException>(aggEx.InnerExceptions[1]);
    }

    [Fact]
    public async Task PullRequestPipeline_RecoveryNullPrState_ThrowsAggregateException()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                ctx.LabelsToRemove.Add(GitHubLabels.WorkflowReadyForReview);
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);
        var context = CreateMockContext(gitHub, prNumber: 100, existingLabels: new[] { GitHubLabels.WorkflowReadyForReview });

        // Initial write fails
        gitHub.AddLabelsAsync("owner", "repo", 100, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("Initial write failed")));

        var prCallCount = 0;
        var initialPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(initialPr, Array.Empty<Label>());

        // Call 1 is post-lock refresh; call 2 is automated recovery
        gitHub.GetPullRequestAsync("owner", "repo", 100, Arg.Any<CancellationToken>())
            .Returns(_ => ++prCallCount == 1 ? Task.FromResult<PullRequest?>(initialPr) : Task.FromResult<PullRequest?>(null));

        var aggEx = await Assert.ThrowsAsync<AggregateException>(() => pipeline.ExecuteAsync(context));
        Assert.Equal(2, aggEx.InnerExceptions.Count);
        Assert.IsType<InvalidOperationException>(aggEx.InnerExceptions[0]);
        Assert.IsType<InvalidOperationException>(aggEx.InnerExceptions[1]);
        Assert.Contains("unable to fetch authoritative remote pull request state or labels", aggEx.InnerExceptions[1].Message);
    }

    [Fact]
    public async Task PullRequestPipeline_RecoveryNullLabels_ThrowsAggregateException()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                ctx.LabelsToRemove.Add(GitHubLabels.WorkflowReadyForReview);
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);
        var context = CreateMockContext(gitHub, prNumber: 100, existingLabels: new[] { GitHubLabels.WorkflowReadyForReview });

        // Initial write fails
        gitHub.AddLabelsAsync("owner", "repo", 100, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("Initial write failed")));

        var prCallCount = 0;
        var initialPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(initialPr, Array.Empty<Label>());

        // Recovery query returns PR with null Labels collection
        var freshPrWithoutLabels = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPrWithoutLabels, null);

        // Call 1 is post-lock refresh; call 2 is automated recovery
        gitHub.GetPullRequestAsync("owner", "repo", 100, Arg.Any<CancellationToken>())
            .Returns(_ => ++prCallCount == 1 ? Task.FromResult<PullRequest?>(initialPr) : Task.FromResult<PullRequest?>(freshPrWithoutLabels));

        var aggEx = await Assert.ThrowsAsync<AggregateException>(() => pipeline.ExecuteAsync(context));
        Assert.Equal(2, aggEx.InnerExceptions.Count);
        Assert.IsType<InvalidOperationException>(aggEx.InnerExceptions[0]);
        Assert.IsType<InvalidOperationException>(aggEx.InnerExceptions[1]);
        Assert.Contains("unable to fetch authoritative remote pull request state or labels", aggEx.InnerExceptions[1].Message);
    }

    [Fact]
    public async Task PullRequestPipeline_CustomRecoveryTimeout_Respected()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var customTimeout = TimeSpan.FromMilliseconds(50);
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, recoveryTimeout: customTimeout);
        var context = CreateMockContext(gitHub, prNumber: 100, existingLabels: new[] { GitHubLabels.WorkflowReadyForReview });

        // Initial write fails
        gitHub.AddLabelsAsync("owner", "repo", 100, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new InvalidOperationException("Initial write failed")));

        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        var labelReady = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(labelReady, GitHubLabels.WorkflowReadyForReview);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, new[] { labelReady });

        var recoveryCallCount = 0;
        // Initial refresh returns immediately; recovery call hangs until recoveryToken is cancelled by custom timeout
        gitHub.GetPullRequestAsync("owner", "repo", 100, Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                recoveryCallCount++;
                if (recoveryCallCount == 1)
                    return (PullRequest?)freshPr;

                var ct = ci.Arg<CancellationToken>();
                await Task.Delay(10000, ct);
                return (PullRequest?)freshPr;
            });

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var aggEx = await Assert.ThrowsAsync<AggregateException>(() => pipeline.ExecuteAsync(context));
        stopwatch.Stop();

        // Must abort promptly via custom timeout (around 50ms) rather than waiting 15s default
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        Assert.Contains(aggEx.InnerExceptions, ex => ex is OperationCanceledException or TaskCanceledException);
    }

    [Fact]
    public async Task PullRequestPipeline_ExecutesModulesWithLiveCancellationToken()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        CancellationToken receivedToken = default;
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                receivedToken = ci.Arg<CancellationToken>();
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);
        var context = CreateMockContext(gitHub, prNumber: 100, mockRefresh: true);

        using var cts = new CancellationTokenSource();
        await pipeline.ExecuteAsync(context, cts.Token);

        Assert.True(receivedToken.CanBeCanceled);
        Assert.Equal(cts.Token, receivedToken);
    }

    [Fact]
    public async Task PullRequestContext_FactoryMethods_PropagateLiveCancellationToken()
    {
        var gitHub = Substitute.For<IGitHubService>();
        using var cts = new CancellationTokenSource();

        var prEvent = (Octokit.Webhooks.Events.PullRequest.PullRequestOpenedEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Events.PullRequest.PullRequestOpenedEvent));
        var pr = (Octokit.Webhooks.Models.PullRequestEvent.PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Models.PullRequestEvent.PullRequest));
        typeof(Octokit.Webhooks.Events.PullRequestEvent).GetProperty(nameof(Octokit.Webhooks.Events.PullRequestEvent.PullRequest))?.SetValue(prEvent, pr);

        var ctx = PullRequestContext.FromPullRequestEvent(gitHub, "captains", null, prEvent, Octokit.Webhooks.Events.PullRequest.PullRequestAction.Opened, cts.Token);
        Assert.True(ctx.CancellationToken.CanBeCanceled);
        Assert.Equal(cts.Token, ctx.CancellationToken);

        // Verify lazy I/O passes the live token to IGitHubService
        gitHub.GetPullRequestFilesAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<Octokit.PullRequestFile>>(Array.Empty<Octokit.PullRequestFile>()));
        await ctx.ChangedFiles.Value;
        await gitHub.Received(1).GetPullRequestFilesAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), cts.Token);
    }

    [Fact]
    public void PullRequestPipeline_HasEligibleModule_ReturnsCorrectStatus()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);
        var context = CreateMockContext(gitHub, prNumber: 100);

        Assert.True(pipeline.HasEligibleModule(context));
    }

    [Fact]
    public async Task PullRequestPipeline_CancellationDuringRecovery_ThrowsOperationCanceledExceptionDirectly()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);
        var context = CreateMockContext(gitHub, prNumber: 100, existingLabels: new[] { GitHubLabels.WorkflowReadyForReview });

        using var cts = new CancellationTokenSource();

        // Initial write fails and cancels token during execution
        gitHub.AddLabelsAsync("owner", "repo", 100, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                cts.Cancel();
                throw new InvalidOperationException("Initial write failed");
            });

        var initialPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(initialPr, Array.Empty<Label>());

        var labelInReview = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(labelInReview, GitHubLabels.WorkflowInReview);
        var recoveryPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(recoveryPr, new[] { labelInReview });

        var prCalls = 0;
        gitHub.GetPullRequestAsync("owner", "repo", 100, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<PullRequest?>(++prCalls == 1 ? initialPr : recoveryPr));

        // Pipeline should throw OperationCanceledException directly without wrapping in AggregateException
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ExecuteAsync(context, cts.Token));
    }

    [Fact]
    public async Task PullRequestPipeline_CancellationAfterPartialWrite_ExecutesRecoveryAndRethrowsCancellation()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                ctx.LabelsToRemove.Add(GitHubLabels.WorkflowReadyForReview);
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, logger);
        var context = CreateMockContext(gitHub, prNumber: 100, existingLabels: new[] { GitHubLabels.WorkflowReadyForReview });

        using var cts = new CancellationTokenSource();

        // Step 1: AddLabelsAsync succeeds, but cancels the token right after
        gitHub.AddLabelsAsync("owner", "repo", 100, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                cts.Cancel(); // Token is cancelled after the write succeeds
                return Task.CompletedTask;
            });

        var initialPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        var labelReadyInitial = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(labelReadyInitial, GitHubLabels.WorkflowReadyForReview);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(initialPr, new[] { labelReadyInitial });

        // Step 2: During recovery, fresh PR state is fetched
        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        var labelInReview = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(labelInReview, GitHubLabels.WorkflowInReview);
        var labelReady = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(labelReady, GitHubLabels.WorkflowReadyForReview);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, new[] { labelInReview, labelReady });

        var getPrCalls = 0;
        gitHub.GetPullRequestAsync("owner", "repo", 100, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<PullRequest?>(++getPrCalls == 1 ? initialPr : freshPr));

        // Step 3: Recovery retries RemoveLabelAsync and succeeds
        gitHub.RemoveLabelAsync("owner", "repo", 100, GitHubLabels.WorkflowReadyForReview, Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        // Execute pipeline: must throw OperationCanceledException
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ExecuteAsync(context, cts.Token));

        // Verify recovery executed: GetPullRequestAsync was called for lock refresh and recovery
        await gitHub.Received(2).GetPullRequestAsync("owner", "repo", 100, Arg.Any<CancellationToken>());

        // Verify RemoveLabelAsync was called during recovery
        await gitHub.Received(1).RemoveLabelAsync("owner", "repo", 100, GitHubLabels.WorkflowReadyForReview, Arg.Any<CancellationToken>());

        // Verify structured warning was logged
        logger.ReceivedWithAnyArgs().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task PullRequestPipeline_InFlightWriteTimeoutWithCallerTokenActive_ExecutesRecoveryAndReconcilesRemoteState()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                ctx.LabelsToRemove.Add(GitHubLabels.WorkflowReadyForReview);
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, logger);
        var context = CreateMockContext(gitHub, prNumber: 100, existingLabels: new[] { GitHubLabels.WorkflowReadyForReview });

        using var callerCts = new CancellationTokenSource();
        var remoteLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { GitHubLabels.WorkflowReadyForReview };

        // Initial write: AddLabelsAsync adds to fake remote state, but throws TaskCanceledException (simulating transport timeout)
        gitHub.AddLabelsAsync("owner", "repo", 100, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var labels = ci.Arg<string[]>();
                foreach (var l in labels)
                {
                    remoteLabels.Add(l);
                }
                throw new TaskCanceledException("HTTP request timed out at transport layer");
            });

        // Set up fresh PR returned during recovery reflecting remote state
        var initialPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        var labelReady = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(labelReady, GitHubLabels.WorkflowReadyForReview);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(initialPr, new[] { labelReady });

        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        var labelInReview = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(labelInReview, GitHubLabels.WorkflowInReview);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, new[] { labelReady, labelInReview });

        var getPrCalls = 0;
        gitHub.GetPullRequestAsync("owner", "repo", 100, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<PullRequest?>(++getPrCalls == 1 ? initialPr : freshPr));

        // Recovery write: RemoveLabelAsync removes label from fake remote state
        gitHub.RemoveLabelAsync("owner", "repo", 100, GitHubLabels.WorkflowReadyForReview, Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                remoteLabels.Remove(ci.ArgAt<string>(3));
                return Task.CompletedTask;
            });

        // Pipeline execution should throw TaskCanceledException after executing recovery
        var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => pipeline.ExecuteAsync(context, callerCts.Token));
        Assert.False(callerCts.IsCancellationRequested);

        // Assert that recovery was entered and executed:
        // 1. Initial lock refresh + recovery fetch = 2 calls to GetPullRequestAsync
        await gitHub.Received(2).GetPullRequestAsync("owner", "repo", 100, Arg.Any<CancellationToken>());

        // 2. Recovery performed removal of Workflow: Ready For Review
        await gitHub.Received(1).RemoveLabelAsync("owner", "repo", 100, GitHubLabels.WorkflowReadyForReview, Arg.Any<CancellationToken>());

        // 3. Fake remote state was reconciled: contains Workflow: In Review and NOT Workflow: Ready For Review
        Assert.Contains(GitHubLabels.WorkflowInReview, remoteLabels);
        Assert.DoesNotContain(GitHubLabels.WorkflowReadyForReview, remoteLabels);

        // 4. Warning was logged indicating recovery commenced
        logger.ReceivedWithAnyArgs().Log(
            LogLevel.Warning,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task PullRequestPipeline_CancellationRequested_AbortsWithoutWrites()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);
        var context = CreateMockContext(gitHub);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ExecuteAsync(context, cts.Token));

        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default(string[])!, default);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_PostLockRefreshTransientFailure_RecordsHealthAndThrowsForDispatcherRetry()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var health = new RuntimeHealthState();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, logger, runtimeHealth: health);
        var context = CreateMockContext(gitHub, prNumber: 42, existingLabels: new[] { "Existing: Label" });

        gitHub.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Simulated 503 failure", null, System.Net.HttpStatusCode.ServiceUnavailable));

        await Assert.ThrowsAsync<HttpRequestException>(() => pipeline.ExecuteAsync(context, CancellationToken.None));

        await gitHub.Received(2).GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>());
        var (lastError, lastErrorAt) = health.GetLastError();
        Assert.NotNull(lastError);
        Assert.NotNull(lastErrorAt);
        Assert.Contains("Post-lock transient refresh failure", lastError);
        logger.ReceivedWithAnyArgs().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("Post-lock refresh failed transiently")),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());

        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default(string[])!, default);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_PostLockRefreshNonRetriable403_RecordsHealthAndThrowsNonRetriableWithoutRetry()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var health = new RuntimeHealthState();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, logger, runtimeHealth: health);
        var context = CreateMockContext(gitHub, prNumber: 42, existingLabels: new[] { "Existing: Label" });

        var forbiddenEx = new Octokit.ForbiddenException(CreateOctokitResponse(System.Net.HttpStatusCode.Forbidden));
        gitHub.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Throws(forbiddenEx);

        var ex = await Assert.ThrowsAsync<NonRetriablePipelineException>(() => pipeline.ExecuteAsync(context, CancellationToken.None));
        Assert.True(TransientErrorPolicy.IsNonRetriable(ex));
        Assert.Same(forbiddenEx, ex.InnerException);

        await gitHub.Received(1).GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>());
        var (lastError, lastErrorAt) = health.GetLastError();
        Assert.NotNull(lastError);
        Assert.NotNull(lastErrorAt);
        Assert.Contains(nameof(RefreshOutcome.NonRetriableFailure), lastError);
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default(string[])!, default);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_PostLockRefreshInvalidNullLabels_RecordsHealthAndThrowsNonRetriableWithoutRetry()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var health = new RuntimeHealthState();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, logger, runtimeHealth: health);
        var context = CreateMockContext(gitHub, prNumber: 42, existingLabels: new[] { "Existing: Label" });

        var invalidPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(invalidPr, null);
        gitHub.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PullRequest?>(invalidPr));

        var ex = await Assert.ThrowsAsync<NonRetriablePipelineException>(() => pipeline.ExecuteAsync(context, CancellationToken.None));
        Assert.True(TransientErrorPolicy.IsNonRetriable(ex));
        Assert.IsType<InvalidOperationException>(ex.InnerException);

        await gitHub.Received(1).GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>());
        var (lastError, lastErrorAt) = health.GetLastError();
        Assert.NotNull(lastError);
        Assert.NotNull(lastErrorAt);
        Assert.Contains(nameof(RefreshOutcome.InvalidState), lastError);
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default(string[])!, default);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_PostLockRefreshReturnsNull_AbortsImmediatelyWithoutRetries()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var health = new RuntimeHealthState();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, logger, runtimeHealth: health);
        var context = CreateMockContext(gitHub, prNumber: 42, existingLabels: new[] { "Existing: Label" });

        gitHub.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PullRequest?>(null));

        await pipeline.ExecuteAsync(context, CancellationToken.None);

        // Crucial distinction: 404/null PR aborts immediately on attempt 0 without retrying or polluting health state
        await gitHub.Received(1).GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>());
        var (lastError, lastErrorAt) = health.GetLastError();
        Assert.Null(lastError);
        Assert.Null(lastErrorAt);
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default(string[])!, default);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_ModuleCancellation_RethrowsWithoutLoggingError()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new OperationCanceledException());

        var gitHub = Substitute.For<IGitHubService>();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, logger);
        var context = CreateMockContext(gitHub, prNumber: 42, mockRefresh: true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ExecuteAsync(context, CancellationToken.None));

        logger.DidNotReceive().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Any<object>(),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task GitHubWebhookProcessor_Cancellation_ReleasesPullRequestLock()
    {
        var lockManager = new PullRequestLockManager();
        var gitHub = Substitute.For<IGitHubService>();

        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        using var cts = new CancellationTokenSource();

        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);
        var context = CreateMockContext(gitHub, prNumber: 999, mockRefresh: true);

        // Process under lock with cancellation token
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using (await lockManager.AcquireLockAsync("owner", "repo", 999, cts.Token))
            {
                await pipeline.ExecuteAsync(context, cts.Token);
            }
        });

        // Verify the lock was cleanly released and can be acquired immediately by a subsequent request
        using var testCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        using var newLock = await lockManager.AcquireLockAsync("owner", "repo", 999, testCts.Token);
        Assert.NotNull(newLock);
    }

    #endregion

    #region Context Caching Tests

    [Fact]
    public async Task PullRequestContext_LazyLoading_CallsApiOnlyOnce()
    {
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetPullRequestFilesAsync("owner", "repo", 42)
            .Returns(new List<PullRequestFile>());

        var context = CreateMockContext(gitHub, prNumber: 42);

        // Access multiple times
        var files1 = await context.ChangedFiles.Value;
        var files2 = await context.ChangedFiles.Value;

        Assert.NotNull(files1);
        Assert.NotNull(files2);
        await gitHub.Received(1).GetPullRequestFilesAsync("owner", "repo", 42);
    }

    [Fact]
    public async Task PullRequestContext_GetFileContentAsync_CachesPerPathAndSha()
    {
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetFileContentAsync("owner", "repo", "test.spec", "sha123")
            .Returns("Content of spec");

        var context = CreateMockContext(gitHub, headSha: "sha123");

        var content1 = await context.GetFileContentAsync("test.spec");
        var content2 = await context.GetFileContentAsync("test.spec");

        Assert.Equal("Content of spec", content1);
        Assert.Equal("Content of spec", content2);
        await gitHub.Received(1).GetFileContentAsync("owner", "repo", "test.spec", "sha123");
    }

    [Fact]
    public async Task PullRequestContext_GetFileContentAsync_IsCaseSensitiveAndThreadSafe()
    {
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetFileContentAsync("owner", "repo", "SPECS/Foo.spec", "sha123", Arg.Any<CancellationToken>())
            .Returns("Content of upper Foo");
        gitHub.GetFileContentAsync("owner", "repo", "SPECS/foo.spec", "sha123", Arg.Any<CancellationToken>())
            .Returns("Content of lower foo");

        // Concurrent uncached key: mock adds simulated delay to guarantee simultaneous contention
        gitHub.GetFileContentAsync("owner", "repo", "SPECS/Concurrent.spec", "sha123", Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Delay(20);
                return "Content of concurrent";
            });

        var context = CreateMockContext(gitHub, headSha: "sha123");

        // 1. Case-sensitivity test (case must not be folded on Linux/git paths)
        var contentUpper = await context.GetFileContentAsync("SPECS/Foo.spec");
        var contentLower = await context.GetFileContentAsync("SPECS/foo.spec");

        Assert.Equal("Content of upper Foo", contentUpper);
        Assert.Equal("Content of lower foo", contentLower);

        // 2. Concurrency test on an uncached key: Lazy execution guarantees underlying loader is invoked strictly once
        var tasks = Enumerable.Range(0, 20)
            .Select(_ => Task.Run(() => context.GetFileContentAsync("SPECS/Concurrent.spec")))
            .ToArray();

        var results = await Task.WhenAll(tasks);
        Assert.All(results, r => Assert.Equal("Content of concurrent", r));
        await gitHub.Received(1).GetFileContentAsync("owner", "repo", "SPECS/Concurrent.spec", "sha123", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PullRequestContext_GetFileContentAsync_WhenOneCallerCancels_DoesNotCancelSharedTaskForOtherCallers()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var tcs = new TaskCompletionSource<string>();

        gitHub.GetFileContentAsync("owner", "repo", "SPECS/IsolatedCancel.spec", "sha123", Arg.Any<CancellationToken>())
            .Returns(_ => tcs.Task);

        var context = CreateMockContext(gitHub, headSha: "sha123");

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Immediately cancelled token for caller 1

        // Caller 1 should be cancelled via token without cancelling shared task
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            context.GetFileContentAsync("SPECS/IsolatedCancel.spec", cancellationToken: cts.Token));

        // Caller 2 initiates or waits on the same shared task with CancellationToken.None
        var caller2Task = context.GetFileContentAsync("SPECS/IsolatedCancel.spec", cancellationToken: CancellationToken.None);

        // Complete the underlying network task
        tcs.SetResult("content of isolated cancel spec");

        var caller2Result = await caller2Task;
        Assert.Equal("content of isolated cancel spec", caller2Result);

        // Caller 3 fetches from cache immediately
        var caller3Result = await context.GetFileContentAsync("SPECS/IsolatedCancel.spec");
        Assert.Equal("content of isolated cancel spec", caller3Result);

        await gitHub.Received(1).GetFileContentAsync("owner", "repo", "SPECS/IsolatedCancel.spec", "sha123", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PullRequestContext_RefreshAsync_UpdatesAllPropertiesAndRefreshesExistingLabels()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        var label = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(label, "Workflow: Ready For Review");
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, new[] { label });
        typeof(PullRequest).GetProperty(nameof(PullRequest.Draft))?.SetValue(freshPr, false);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Title))?.SetValue(freshPr, "Updated Title");
        typeof(PullRequest).GetProperty(nameof(PullRequest.Body))?.SetValue(freshPr, "Updated Body");

        var head = (GitReference)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GitReference));
        typeof(GitReference).GetProperty(nameof(GitReference.Sha))?.SetValue(head, "new-sha");
        typeof(PullRequest).GetProperty(nameof(PullRequest.Head))?.SetValue(freshPr, head);

        var baseRef = (GitReference)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GitReference));
        typeof(GitReference).GetProperty(nameof(GitReference.Ref))?.SetValue(baseRef, "target-branch");
        typeof(PullRequest).GetProperty(nameof(PullRequest.Base))?.SetValue(freshPr, baseRef);

        gitHub.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PullRequest?>(freshPr));

        var context = CreateMockContext(gitHub, prNumber: 42, existingLabels: new[] { "Stale: Label" });
        var refreshed = await context.RefreshAsync();

        Assert.True(refreshed.IsRefreshed);
        Assert.Equal(RefreshOutcome.Refreshed, refreshed.Outcome);
        Assert.Contains("Workflow: Ready For Review", context.ExistingLabels);
        Assert.DoesNotContain("Stale: Label", context.ExistingLabels);
        Assert.Equal("Updated Title", context.Title);
        Assert.Equal("Updated Body", context.Body);
        Assert.Equal("new-sha", context.HeadSha);
        Assert.Equal("target-branch", context.BaseBranch);

        var resolvedPr = await context.PullRequest.Value;
        Assert.Same(freshPr, resolvedPr);
    }

    [Fact]
    public async Task PullRequestContext_RefreshAsync_HandlesReadyForReviewAction()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Draft))?.SetValue(freshPr, true);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, Array.Empty<Octokit.Label>());

        gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PullRequest?>(freshPr));

        var prEvent = (Octokit.Webhooks.Events.PullRequest.PullRequestReadyForReviewEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Events.PullRequest.PullRequestReadyForReviewEvent));
        var pr = (Octokit.Webhooks.Models.PullRequestEvent.PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Models.PullRequestEvent.PullRequest));
        typeof(Octokit.Webhooks.Events.PullRequestEvent).GetProperty(nameof(Octokit.Webhooks.Events.PullRequestEvent.PullRequest))?.SetValue(prEvent, pr);

        var context = PullRequestContext.FromPullRequestEvent(gitHub, "captains", null, prEvent, Octokit.Webhooks.Events.PullRequest.PullRequestAction.ReadyForReview);
        var refreshed = await context.RefreshAsync();

        Assert.True(refreshed.IsRefreshed);
        Assert.True(context.IsDraft);
    }

    [Fact]
    public async Task PullRequestContext_RefreshAsync_SynchronizeAction_BiasesTowardsRemoteDraftStatus()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Draft))?.SetValue(freshPr, true);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, Array.Empty<Octokit.Label>());

        gitHub.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PullRequest?>(freshPr));

        var context = CreateMockContext(
            gitHub,
            prNumber: 42,
            isDraft: false,
            action: nameof(WebhookPullRequestAction.Synchronize),
            prAction: WebhookPullRequestAction.Synchronize);
        Assert.False(context.IsDraft);

        var refreshed = await context.RefreshAsync();
        Assert.True(refreshed.IsRefreshed);
        Assert.True(context.IsDraft);
    }

    [Fact]
    public async Task PullRequestContext_RefreshAsync_IssueCommentEvent_DoesNotOverwriteCommentBody()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Body))?.SetValue(freshPr, "PR description body");
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, Array.Empty<Octokit.Label>());

        gitHub.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PullRequest?>(freshPr));

        var context = CreateMockContext(
            gitHub,
            prNumber: 42,
            body: "/lgtm comment command",
            eventType: PullRequestEventType.IssueComment,
            action: "created");
        Assert.Equal("/lgtm comment command", context.Body);

        var refreshed = await context.RefreshAsync();
        Assert.True(refreshed.IsRefreshed);
        Assert.Equal("/lgtm comment command", context.Body);
    }

    [Fact]
    public async Task PullRequestContext_RefreshAsync_HandlesNullPrResponse()
    {
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PullRequest?>(null));

        var context = CreateMockContext(gitHub, prNumber: 42, existingLabels: new[] { "Original: Label" });
        var refreshed = await context.RefreshAsync();

        Assert.False(refreshed.IsRefreshed);
        Assert.Equal(RefreshOutcome.Gone, refreshed.Outcome);
        Assert.Contains("Original: Label", context.ExistingLabels);
    }

    [Fact]
    public async Task PullRequestContext_RefreshAsync_TransientFailure_PreservesWebhookPayload()
    {
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("Simulated API glitch"));

        var context = CreateMockContext(gitHub, prNumber: 42, existingLabels: new[] { "Original: Label" });
        var refreshed = await context.RefreshAsync();

        Assert.False(refreshed.IsRefreshed);
        Assert.Equal(RefreshOutcome.TransientFailure, refreshed.Outcome);
        Assert.Contains("Original: Label", context.ExistingLabels);
    }

    [Fact]
    public async Task PullRequestContext_RefreshAsync_Cancellation_ThrowsOperationCanceledException()
    {
        var gitHub = Substitute.For<IGitHubService>();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        gitHub.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Throws(new OperationCanceledException(cts.Token));

        var context = CreateMockContext(gitHub, prNumber: 42);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.RefreshAsync(cts.Token));
    }

    [Fact]
    public async Task PullRequestContext_AuthorEmail_WhenApiThrows_ReturnsNullGracefully()
    {
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetPullRequestAuthorEmailAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>())
            .Returns(Task.FromException<string?>(new Exception("API network error")));

        var context = CreateMockContext(gitHub);

        var email = await context.AuthorEmail.Value;

        Assert.Null(email);
    }

    [Fact]
    public async Task PullRequestContext_AuthorEmail_WhenOperationCanceled_Throws()
    {
        var gitHub = Substitute.For<IGitHubService>();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        gitHub.GetPullRequestAuthorEmailAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<string?>(new OperationCanceledException(cts.Token)));

        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 1,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: false,
            title: "PR",
            body: "",
            senderLogin: "user",
            authorLogin: "author",
            action: "opened",
            existingLabels: Array.Empty<string>(),
            cancellationToken: cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => context.AuthorEmail.Value);
    }

    [Fact]
    public async Task PullRequestContext_IsClosedAndIsOpen_EvaluatesAllFiveSources()
    {
        var gitHub = Substitute.For<IGitHubService>();

        // 1. IsMerged == true
        var mergedCtx = new PullRequestContext(gitHub, "captains", null, PullRequestEventType.PullRequest,
            "o", "r", 1, "s", "main", false, isMerged: true, "t", null, "u", "a", "opened", Array.Empty<string>());
        Assert.True(mergedCtx.IsClosed);
        Assert.False(mergedCtx.IsOpen);

        // 2. PullRequestAction == Closed
        var actionClosedCtx = new PullRequestContext(gitHub, "captains", null, PullRequestEventType.PullRequest,
            "o", "r", 1, "s", "main", false, isMerged: null, "t", null, "u", "a", "closed", Array.Empty<string>(),
            prAction: WebhookPullRequestAction.Closed);
        Assert.True(actionClosedCtx.IsClosed);
        Assert.False(actionClosedCtx.IsOpen);

        // 3. RemoteState == "closed" (via RefreshAsync)
        var closedPr = (Octokit.PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.PullRequest));
        typeof(Octokit.PullRequest).GetProperty(nameof(Octokit.PullRequest.State))?.SetValue(closedPr, new Octokit.StringEnum<Octokit.ItemState>(Octokit.ItemState.Closed));
        typeof(Octokit.PullRequest).GetProperty(nameof(Octokit.PullRequest.Labels))?.SetValue(closedPr, Array.Empty<Octokit.Label>());
        gitHub.GetPullRequestAsync("o", "r", 1).Returns(closedPr);
        var remoteClosedCtx = new PullRequestContext(gitHub, "captains", null, PullRequestEventType.PullRequest,
            "o", "r", 1, "s", "main", false, isMerged: null, "t", null, "u", "a", "opened", Array.Empty<string>());
        await remoteClosedCtx.RefreshAsync();
        Assert.True(remoteClosedCtx.IsClosed);
        Assert.False(remoteClosedCtx.IsOpen);

        // 4. PullRequestEvent.PullRequest.State == "closed"
        var prEvent = CreatePullRequestEvent();
        var prStateProp = typeof(WebhookPullRequest).GetProperty(nameof(WebhookPullRequest.State));
        if (prStateProp != null)
        {
            var prStateVal = Activator.CreateInstance(prStateProp.PropertyType, "closed");
            prStateProp.SetValue(prEvent.PullRequest, prStateVal);
        }
        var prEventClosedCtx = PullRequestContext.FromPullRequestEvent(gitHub, "captains", null, prEvent, WebhookPullRequestAction.Opened);
        Assert.True(prEventClosedCtx.IsClosed);
        Assert.False(prEventClosedCtx.IsOpen);

        // 5. PullRequestReviewEvent.PullRequest.State == "closed"
        var reviewEvent = CreateReviewEvent("reviewer");
        var simpleStateProp = typeof(WebhookSimplePullRequest).GetProperty(nameof(WebhookSimplePullRequest.State));
        if (simpleStateProp != null)
        {
            var simpleStateVal = Activator.CreateInstance(simpleStateProp.PropertyType, "closed");
            simpleStateProp.SetValue(reviewEvent.PullRequest, simpleStateVal);
        }
        var reviewEventClosedCtx = PullRequestContext.FromReviewEvent(gitHub, "captains", null, reviewEvent, WebhookPullRequestReviewAction.Submitted);
        Assert.True(reviewEventClosedCtx.IsClosed);
        Assert.False(reviewEventClosedCtx.IsOpen);
    }

    [Fact]
    public async Task PullRequestContext_TeamCaptains_LoadsCaseInsensitiveSet()
    {
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetTeamMembersAsync("owner", "captains")
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CaptainAlice" });

        var context = CreateMockContext(gitHub);

        var captains = await context.TeamCaptains.Value;

        Assert.Contains("captainalice", captains);
        Assert.Contains("CAPTAINALICE", captains);
    }

    #endregion

    #region Action Filtering & Negative Path Tests for Processor

    [Theory]
    [MemberData(nameof(NonSubmittedReviewActions))]
    public async Task Processor_NegativePath_ReviewActionNotSubmitted_IgnoredCompletely(WebhookPullRequestReviewAction action)
    {
        var gitHub = Substitute.For<IGitHubService>();
        var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
        var processor = new TestProcessor(gitHub, config);

        var reviewEvent = CreateReviewEvent(sender: "captain");
        await processor.ProcessReviewAsync(reviewEvent, action);

        // Must NOT call any GitHub API or mutate labels
        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default!);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!);
    }

    [Theory]
    [MemberData(nameof(NonCreatedCommentActions))]
    public async Task Processor_NegativePath_CommentActionNotCreated_IgnoredCompletely(WebhookIssueCommentAction action)
    {
        var gitHub = Substitute.For<IGitHubService>();
        var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
        var processor = new TestProcessor(gitHub, config);

        var commentEvent = CreateCommentEvent(sender: "captain", isPr: true);
        await processor.ProcessCommentAsync(commentEvent, action);

        // Must NOT call GetPullRequestAsync or mutate labels
        await gitHub.DidNotReceiveWithAnyArgs().GetPullRequestAsync(default!, default!, default);
        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default!);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!);
    }

    [Fact]
    public async Task Processor_NegativePath_CommentOnRegularIssue_IgnoredCompletely()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
        var processor = new TestProcessor(gitHub, config);

        // isPr: false -> issueCommentEvent.Issue.PullRequest is null
        var commentEvent = CreateCommentEvent(sender: "captain", isPr: false);
        await processor.ProcessCommentAsync(commentEvent, WebhookIssueCommentAction.Created);

        await gitHub.DidNotReceiveWithAnyArgs().GetPullRequestAsync(default!, default!, default);
        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default!);
    }

    [Theory]
    [MemberData(nameof(UnhandledPrActions))]
    public async Task Processor_NegativePath_UnhandledPullRequestAction_IgnoredCompletely(WebhookPullRequestAction action)
    {
        var gitHub = Substitute.For<IGitHubService>();
        var config = new ConfigurationManager { ["GitHubApp:TeamName"] = "captains" };
        var processor = new TestProcessor(gitHub, config);

        var prEvent = CreatePullRequestEvent();
        await processor.ProcessPrAsync(prEvent, action);

        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default!);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!);
    }

    #endregion

    #region Isolated Module Negative Path Tests

    [Theory]
    [InlineData("staff@iscas.ac.cn")]
    [InlineData("admin@ISCAS.AC.CN")]
    public async Task UserContributionModule_NegativePath_StaffEmailExcluded(string staffEmail)
    {
        var module = new UserContributionModule();
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetPullRequestAuthorEmailAsync("owner", "repo", Arg.Any<int>())
            .Returns(staffEmail);

        var context = CreateMockContext(gitHub);
        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Empty(context.LabelsToAdd);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("invalid-email-without-at")]
    public async Task UserContributionModule_NegativePath_InvalidEmailDoesNotAddLabels(string? invalidEmail)
    {
        var module = new UserContributionModule();
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetPullRequestAuthorEmailAsync("owner", "repo", Arg.Any<int>())
            .Returns(invalidEmail);

        var context = CreateMockContext(gitHub);
        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Empty(context.LabelsToAdd);
    }

    [Fact]
    public async Task BuildSystemAnalysisModule_NegativePath_RemovedFileDoesNotFetchContent()
    {
        var module = new BuildSystemAnalysisModule();
        var gitHub = Substitute.For<IGitHubService>();

        var removedFile = (PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequestFile));
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.FileName))?.SetValue(removedFile, "pkg.spec");
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.Status))?.SetValue(removedFile, "removed");

        gitHub.GetPullRequestFilesAsync("owner", "repo", Arg.Any<int>())
            .Returns(new List<PullRequestFile> { removedFile });

        var context = CreateMockContext(gitHub);
        await module.ProcessAsync(context, CancellationToken.None);

        await gitHub.DidNotReceiveWithAnyArgs().GetFileContentAsync(default!, default!, default!, default!);
        Assert.DoesNotContain(context.LabelsToAdd, l => l.StartsWith("BuildSystem:"));
    }

    [Fact]
    public async Task BuildSystemAnalysisModule_NegativePath_NonSpecFileDoesNotTagBuildSystem()
    {
        var module = new BuildSystemAnalysisModule();
        var gitHub = Substitute.For<IGitHubService>();

        var regularFile = (PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequestFile));
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.FileName))?.SetValue(regularFile, "src/main.c");
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.Status))?.SetValue(regularFile, "modified");

        gitHub.GetPullRequestFilesAsync("owner", "repo", Arg.Any<int>())
            .Returns(new List<PullRequestFile> { regularFile });

        var context = CreateMockContext(gitHub);
        await module.ProcessAsync(context, CancellationToken.None);

        Assert.DoesNotContain(context.LabelsToAdd, l => l.StartsWith("BuildSystem:"));
    }

    [Theory]
    [InlineData("- [ ] I have read the [AI-Assisted Contribution Policy], and this Pull Request includes non-trivial AI-assisted content.")]
    [InlineData("Just a normal description without checkbox")]
    [InlineData(null)]
    public async Task AiAssistanceModule_NegativePath_UncheckedOrMissing_RemovesLabel(string? body)
    {
        var module = new AiAssistanceModule();
        var gitHub = Substitute.For<IGitHubService>();
        var context = CreateMockContext(gitHub, body: body);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.AiAssistance, context.LabelsToRemove);
        Assert.DoesNotContain(GitHubLabels.AiAssistance, context.LabelsToAdd);
    }

    [Fact]
    public async Task WorkflowStateModule_NegativePath_NonCaptainReview_DoesNotTransition()
    {
        var module = new WorkflowStateModule();
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetTeamMembersAsync("owner", "captains")
            .Returns(new HashSet<string> { "captain1" });

        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.Review,
            owner: "owner",
            repo: "repo",
            prNumber: 1,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: null,
            title: "PR",
            body: "",
            senderLogin: "random-user",
            authorLogin: "author",
            action: nameof(WebhookPullRequestReviewAction.Submitted),
            existingLabels: new[] { GitHubLabels.WorkflowReadyForReview },
            reviewAction: WebhookPullRequestReviewAction.Submitted);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.DoesNotContain(GitHubLabels.WorkflowInReview, context.LabelsToAdd);
    }

    [Fact]
    public async Task WorkflowStateModule_NegativePath_CaptainAuthorReview_DoesNotRemoveCommitsUpdated()
    {
        var module = new WorkflowStateModule();
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetTeamMembersAsync("owner", "captains")
            .Returns(new HashSet<string> { "captain-author" });

        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.Review,
            owner: "owner",
            repo: "repo",
            prNumber: 1,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: null,
            title: "PR",
            body: "",
            senderLogin: "captain-author",
            authorLogin: "captain-author",
            action: nameof(WebhookPullRequestReviewAction.Submitted),
            existingLabels: new[] { GitHubLabels.CommitsUpdated },
            reviewAction: WebhookPullRequestReviewAction.Submitted);

        await module.ProcessAsync(context, CancellationToken.None);

        // When captain is the author, their review does NOT acknowledge Commits: Updated
        Assert.DoesNotContain(GitHubLabels.CommitsUpdated, context.LabelsToRemove);
    }

    [Fact]
    public async Task WorkflowStateModule_MergedPr_DoesNotMoveBackToInReview_OnUnlabeledBlocked()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new WorkflowStateModule();

        var prEvent = CreatePullRequestEvent();
        var unlabeledEvent = (WebhookPullRequestUnlabeledEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookPullRequestUnlabeledEvent));
        typeof(WebhookPullRequestEvent).GetProperty(nameof(WebhookPullRequestEvent.Repository))?.SetValue(unlabeledEvent, prEvent.Repository);
        typeof(WebhookPullRequestEvent).GetProperty(nameof(WebhookPullRequestEvent.PullRequest))?.SetValue(unlabeledEvent, prEvent.PullRequest);
        typeof(WebhookPullRequest).GetProperty(nameof(WebhookPullRequest.Merged))?.SetValue(prEvent.PullRequest, true);

        var blockedLabel = (WebhookLabel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookLabel));
        typeof(WebhookLabel).GetProperty(nameof(WebhookLabel.Name))?.SetValue(blockedLabel, GitHubLabels.WorkflowBlocked);
        typeof(WebhookPullRequestUnlabeledEvent).GetProperty(nameof(WebhookPullRequestUnlabeledEvent.Label))?.SetValue(unlabeledEvent, blockedLabel);

        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 100,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: true,
            title: "Merged PR",
            body: null,
            senderLogin: "captain",
            authorLogin: "author",
            action: "unlabeled",
            existingLabels: new[] { GitHubLabels.WorkflowComplete },
            prAction: WebhookPullRequestAction.Unlabeled,
            prEvent: unlabeledEvent);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.DoesNotContain(GitHubLabels.WorkflowInReview, context.LabelsToAdd);
    }

    [Fact]
    public async Task WorkflowStateModule_UnlabeledBlocked_WhenReadyForReviewAlreadyPresent_DoesNotOverwriteWithInReview()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new WorkflowStateModule();

        var prEvent = CreatePullRequestEvent();
        var unlabeledEvent = (WebhookPullRequestUnlabeledEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookPullRequestUnlabeledEvent));
        typeof(WebhookPullRequestEvent).GetProperty(nameof(WebhookPullRequestEvent.Repository))?.SetValue(unlabeledEvent, prEvent.Repository);
        typeof(WebhookPullRequestEvent).GetProperty(nameof(WebhookPullRequestEvent.PullRequest))?.SetValue(unlabeledEvent, prEvent.PullRequest);

        var blockedLabel = (WebhookLabel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookLabel));
        typeof(WebhookLabel).GetProperty(nameof(WebhookLabel.Name))?.SetValue(blockedLabel, GitHubLabels.WorkflowBlocked);
        typeof(WebhookPullRequestUnlabeledEvent).GetProperty(nameof(WebhookPullRequestUnlabeledEvent.Label))?.SetValue(unlabeledEvent, blockedLabel);

        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 100,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: false,
            title: "Unblocked PR",
            body: null,
            senderLogin: "abaci-bot[bot]",
            authorLogin: "author",
            action: "unlabeled",
            existingLabels: new[] { GitHubLabels.WorkflowReadyForReview },
            prAction: WebhookPullRequestAction.Unlabeled,
            prEvent: unlabeledEvent);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.DoesNotContain(GitHubLabels.WorkflowInReview, context.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.WorkflowInDev, context.LabelsToAdd);
    }

    [Fact]
    public void WorkflowStateModule_ShouldProcess_PullRequestEdited_ReturnsTrue()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new WorkflowStateModule();
        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 101,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: false,
            title: "WIP: feat",
            body: null,
            senderLogin: "author",
            authorLogin: "author",
            action: "edited",
            existingLabels: new[] { GitHubLabels.WorkflowReadyForReview },
            prAction: WebhookPullRequestAction.Edited,
            prEvent: CreatePullRequestEvent());

        Assert.True(module.ShouldProcess(context));
    }

    [Fact]
    public async Task WorkflowStateModule_PullRequestEdited_AddingWipPrefix_TransitionsToInDev()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new WorkflowStateModule();
        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 102,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: false,
            title: "WIP: add feature",
            previousTitle: "add feature",
            body: null,
            senderLogin: "author",
            authorLogin: "author",
            action: "edited",
            existingLabels: new[] { GitHubLabels.WorkflowReadyForReview },
            prAction: WebhookPullRequestAction.Edited,
            prEvent: CreatePullRequestEvent());

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowInDev, context.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowReadyForReview, context.LabelsToRemove);
    }

    [Fact]
    public async Task WorkflowStateModule_PullRequestEdited_RemovingWipPrefix_TransitionsToReadyForReview()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new WorkflowStateModule();
        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 103,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: false,
            title: "add feature",
            previousTitle: "WIP: add feature",
            body: null,
            senderLogin: "author",
            authorLogin: "author",
            action: "edited",
            existingLabels: new[] { GitHubLabels.WorkflowInDev },
            prAction: WebhookPullRequestAction.Edited,
            prEvent: CreatePullRequestEvent());

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowReadyForReview, context.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowInDev, context.LabelsToRemove);
    }

    [Fact]
    public async Task WorkflowStateModule_PullRequestEdited_BodyOnlyOnWipInReviewPr_DoesNotMutateLabels()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new WorkflowStateModule();
        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 104,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: false,
            title: "WIP: add feature",
            previousTitle: null,
            body: "Updated body only",
            senderLogin: "author",
            authorLogin: "author",
            action: "edited",
            existingLabels: new[] { GitHubLabels.WorkflowInReview },
            prAction: WebhookPullRequestAction.Edited,
            prEvent: CreatePullRequestEvent());

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Empty(context.LabelsToAdd);
        Assert.Empty(context.LabelsToRemove);
    }

    [Fact]
    public async Task WorkflowStateModule_PullRequestEdited_RemovingWipOnInReviewPr_PreservesInReview()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new WorkflowStateModule();
        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 105,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: false,
            title: "add feature",
            previousTitle: "WIP: add feature",
            body: null,
            senderLogin: "author",
            authorLogin: "author",
            action: "edited",
            existingLabels: new[] { GitHubLabels.WorkflowInReview },
            prAction: WebhookPullRequestAction.Edited,
            prEvent: CreatePullRequestEvent());

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.DoesNotContain(GitHubLabels.WorkflowReadyForReview, context.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.WorkflowInReview, context.LabelsToRemove);
    }

    [Fact]
    public async Task WorkflowStateModule_ClosedPr_DoesNotMoveToInReview_OnCaptainCommentOrReview()
    {
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetTeamMembersAsync("owner", "captains")
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CaptainAlice" });

        var closedPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(closedPr, new Octokit.StringEnum<ItemState>(ItemState.Closed));
        gitHub.GetPullRequestAsync("owner", "repo", 100).Returns(closedPr);

        var module = new WorkflowStateModule();

        // 1. Captain comment on closed PR
        var commentEvent = CreateCommentEvent(sender: "CaptainAlice", isPr: true);
        var commentContext = PullRequestContext.FromIssueCommentEvent(gitHub, "captains", null, commentEvent, WebhookIssueCommentAction.Created);

        await module.ProcessAsync(commentContext, CancellationToken.None);
        Assert.DoesNotContain(GitHubLabels.WorkflowInReview, commentContext.LabelsToAdd);

        // 2. Captain review on closed PR (with Workflow: Complete label)
        var reviewEvent = CreateReviewEvent(sender: "CaptainAlice");
        var reviewContext = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.Review,
            owner: "owner",
            repo: "repo",
            prNumber: 100,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: true,
            title: "Closed PR",
            body: null,
            senderLogin: "CaptainAlice",
            authorLogin: "author",
            action: nameof(WebhookPullRequestReviewAction.Submitted),
            existingLabels: new[] { GitHubLabels.WorkflowComplete },
            reviewAction: WebhookPullRequestReviewAction.Submitted);

        await module.ProcessAsync(reviewContext, CancellationToken.None);
        Assert.DoesNotContain(GitHubLabels.WorkflowInReview, reviewContext.LabelsToAdd);
    }

    [Fact]
    public async Task WorkflowStateModule_MergeEvent_FollowedByUnlabeledEvent_PreservesCompleteAndDoesNotAddInReview()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new WorkflowStateModule();
        var mutexEngine = new LabelMutexEngine();

        // 1. Initial State: PR is open with Blocked and InReview
        var initialLabels = new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.WorkflowInReview };

        // Step A: Process Merge Event (Closed with Merged = true)
        var mergePrEvent = CreatePullRequestEvent();
        typeof(WebhookPullRequest).GetProperty(nameof(WebhookPullRequest.Merged))?.SetValue(mergePrEvent.PullRequest, true);
        var prStateProp = typeof(WebhookPullRequest).GetProperty(nameof(WebhookPullRequest.State));
        if (prStateProp != null)
        {
            var prStateVal = Activator.CreateInstance(prStateProp.PropertyType, "closed");
            prStateProp.SetValue(mergePrEvent.PullRequest, prStateVal);
        }

        var mergeContext = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 100,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: true,
            title: "Merged PR",
            body: null,
            senderLogin: "captain",
            authorLogin: "author",
            action: "closed",
            existingLabels: initialLabels,
            prAction: WebhookPullRequestAction.Closed,
            prEvent: mergePrEvent);

        await module.ProcessAsync(mergeContext, CancellationToken.None);

        // Diff after merge event
        var mergeDiff = mutexEngine.ComputeDiff(initialLabels, mergeContext.LabelsToAdd, mergeContext.LabelsToRemove);
        Assert.Contains(GitHubLabels.WorkflowComplete, mergeDiff.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowInReview, mergeDiff.LabelsToRemove);

        // Remote state after applying merge diff: Blocked (still there) + Complete
        var postMergeLabels = initialLabels
            .Except(mergeDiff.LabelsToRemove, StringComparer.OrdinalIgnoreCase)
            .Concat(mergeDiff.LabelsToAdd)
            .ToList();
        Assert.Contains(GitHubLabels.WorkflowComplete, postMergeLabels);
        Assert.DoesNotContain(GitHubLabels.WorkflowInReview, postMergeLabels);

        // Step B: Subsequent Unlabeled Event (unlabeling Blocked on the now-merged PR)
        var unlabeledEvent = (WebhookPullRequestUnlabeledEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookPullRequestUnlabeledEvent));
        typeof(WebhookPullRequestEvent).GetProperty(nameof(WebhookPullRequestEvent.Repository))?.SetValue(unlabeledEvent, mergePrEvent.Repository);
        typeof(WebhookPullRequestEvent).GetProperty(nameof(WebhookPullRequestEvent.PullRequest))?.SetValue(unlabeledEvent, mergePrEvent.PullRequest);

        var blockedLabel = (WebhookLabel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookLabel));
        typeof(WebhookLabel).GetProperty(nameof(WebhookLabel.Name))?.SetValue(blockedLabel, GitHubLabels.WorkflowBlocked);
        typeof(WebhookPullRequestUnlabeledEvent).GetProperty(nameof(WebhookPullRequestUnlabeledEvent.Label))?.SetValue(unlabeledEvent, blockedLabel);

        var unlabeledContext = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 100,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: true,
            title: "Merged PR",
            body: null,
            senderLogin: "captain",
            authorLogin: "author",
            action: "unlabeled",
            existingLabels: postMergeLabels,
            prAction: WebhookPullRequestAction.Unlabeled,
            prEvent: unlabeledEvent);

        await module.ProcessAsync(unlabeledContext, CancellationToken.None);

        // Must NOT attempt to add InReview, and must NOT remove Complete
        Assert.DoesNotContain(GitHubLabels.WorkflowInReview, unlabeledContext.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.WorkflowComplete, unlabeledContext.LabelsToRemove);
    }

    [Fact]
    public async Task WorkflowStateModule_ClosedPrWithoutComplete_ReviewEvent_DoesNotAddInReview()
    {
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetTeamMembersAsync("owner", "captains", Arg.Any<CancellationToken>())
            .Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "CaptainAlice" });

        var module = new WorkflowStateModule();

        // Review on a closed PR (closed without merging, so NO Workflow: Complete label)
        var reviewEvent = CreateReviewEvent(sender: "CaptainAlice");
        var simpleStateProp = typeof(WebhookSimplePullRequest).GetProperty(nameof(WebhookSimplePullRequest.State));
        if (simpleStateProp != null)
        {
            var simpleStateVal = Activator.CreateInstance(simpleStateProp.PropertyType, "closed");
            simpleStateProp.SetValue(reviewEvent.PullRequest, simpleStateVal);
        }

        var reviewContext = PullRequestContext.FromReviewEvent(
            gitHub,
            "captains",
            null,
            reviewEvent,
            WebhookPullRequestReviewAction.Submitted);

        Assert.True(reviewContext.IsClosed);
        Assert.True(reviewContext.IsTerminal);

        await module.ProcessAsync(reviewContext, CancellationToken.None);

        Assert.DoesNotContain(GitHubLabels.WorkflowInReview, reviewContext.LabelsToAdd);
    }

    #endregion

    #region Helpers & Test Processor

    private sealed class TestProcessor : GitHubWebhookProcessor
    {
        public TestProcessor(IGitHubService github, IConfiguration config)
            : base(github, config)
        {
        }

        public ValueTask ProcessReviewAsync(WebhookPullRequestReviewEvent payload, WebhookPullRequestReviewAction action)
        {
            return ProcessPullRequestReviewWebhookAsync(null!, payload, action);
        }

        public ValueTask ProcessCommentAsync(WebhookIssueCommentEvent payload, WebhookIssueCommentAction action)
        {
            return ProcessIssueCommentWebhookAsync(null!, payload, action);
        }

        public ValueTask ProcessPrAsync(WebhookPullRequestEvent payload, WebhookPullRequestAction action)
        {
            return ProcessPullRequestWebhookAsync(null!, payload, action);
        }
    }

    private static PullRequestContext CreateMockContext(
        IGitHubService gitHub,
        int prNumber = 1,
        string headSha = "headsha",
        string? body = "",
        IEnumerable<string>? existingLabels = null,
        PullRequestEventType eventType = PullRequestEventType.PullRequest,
        bool isDraft = false,
        string action = nameof(WebhookPullRequestAction.Opened),
        WebhookPullRequestAction? prAction = null,
        bool mockRefresh = false)
    {
        var labelsList = (existingLabels ?? Array.Empty<string>()).ToList();

        if (mockRefresh)
        {
            var defaultPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
            typeof(PullRequest).GetProperty(nameof(PullRequest.Draft))?.SetValue(defaultPr, isDraft);
            typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(defaultPr, new StringEnum<ItemState>(ItemState.Open));
            var labelObjs = labelsList.Select(name =>
            {
                var l = (Octokit.Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Label));
                typeof(Octokit.Label).GetProperty(nameof(Octokit.Label.Name))?.SetValue(l, name);
                return l;
            }).ToArray();
            typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(defaultPr, labelObjs);

            gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), prNumber, Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<PullRequest?>(defaultPr));
        }

        return new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: eventType,
            owner: "owner",
            repo: "repo",
            prNumber: prNumber,
            headSha: headSha,
            baseBranch: "main",
            isDraft: isDraft,
            isMerged: false,
            title: "Test PR",
            body: body,
            senderLogin: "contributor",
            authorLogin: "contributor",
            action: action,
            existingLabels: labelsList,
            prAction: prAction ?? WebhookPullRequestAction.Opened);
    }

    private static WebhookPullRequestReviewEvent CreateReviewEvent(string sender)
    {
        var repo = (WebhookRepository)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookRepository));
        typeof(WebhookRepository).GetProperty(nameof(WebhookRepository.Name))?.SetValue(repo, "repo");
        var ownerUser = (WebhookUser)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookUser));
        typeof(WebhookUser).GetProperty(nameof(WebhookUser.Login))?.SetValue(ownerUser, "owner");
        typeof(WebhookRepository).GetProperty(nameof(WebhookRepository.Owner))?.SetValue(repo, ownerUser);

        var senderUser = (WebhookUser)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookUser));
        typeof(WebhookUser).GetProperty(nameof(WebhookUser.Login))?.SetValue(senderUser, sender);

        var pr = (WebhookSimplePullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookSimplePullRequest));
        typeof(WebhookSimplePullRequest).GetProperty(nameof(WebhookSimplePullRequest.Number))?.SetValue(pr, 100L);

        var ev = (WebhookPullRequestReviewEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookPullRequestReviewSubmittedEvent));
        typeof(WebhookPullRequestReviewEvent).GetProperty(nameof(WebhookPullRequestReviewEvent.Repository))?.SetValue(ev, repo);
        typeof(WebhookPullRequestReviewEvent).GetProperty(nameof(WebhookPullRequestReviewEvent.Sender))?.SetValue(ev, senderUser);
        typeof(WebhookPullRequestReviewEvent).GetProperty(nameof(WebhookPullRequestReviewEvent.PullRequest))?.SetValue(ev, pr);

        return ev;
    }

    private static WebhookIssueCommentEvent CreateCommentEvent(string sender, bool isPr)
    {
        var repo = (WebhookRepository)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookRepository));
        typeof(WebhookRepository).GetProperty(nameof(WebhookRepository.Name))?.SetValue(repo, "repo");
        var ownerUser = (WebhookUser)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookUser));
        typeof(WebhookUser).GetProperty(nameof(WebhookUser.Login))?.SetValue(ownerUser, "owner");
        typeof(WebhookRepository).GetProperty(nameof(WebhookRepository.Owner))?.SetValue(repo, ownerUser);

        var senderUser = (WebhookUser)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookUser));
        typeof(WebhookUser).GetProperty(nameof(WebhookUser.Login))?.SetValue(senderUser, sender);

        var issue = (WebhookIssue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookIssue));
        typeof(WebhookIssue).GetProperty(nameof(WebhookIssue.Number))?.SetValue(issue, 100);

        if (isPr)
        {
            var issuePr = (WebhookIssuePullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookIssuePullRequest));
            typeof(WebhookIssue).GetProperty(nameof(WebhookIssue.PullRequest))?.SetValue(issue, issuePr);
        }

        var ev = (WebhookIssueCommentEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookIssueCommentCreatedEvent));
        typeof(WebhookIssueCommentEvent).GetProperty(nameof(WebhookIssueCommentEvent.Repository))?.SetValue(ev, repo);
        typeof(WebhookIssueCommentEvent).GetProperty(nameof(WebhookIssueCommentEvent.Sender))?.SetValue(ev, senderUser);
        typeof(WebhookIssueCommentEvent).GetProperty(nameof(WebhookIssueCommentEvent.Issue))?.SetValue(ev, issue);

        return ev;
    }

    private static WebhookPullRequestEvent CreatePullRequestEvent()
    {
        var repo = (WebhookRepository)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookRepository));
        typeof(WebhookRepository).GetProperty(nameof(WebhookRepository.Name))?.SetValue(repo, "repo");
        var ownerUser = (WebhookUser)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookUser));
        typeof(WebhookUser).GetProperty(nameof(WebhookUser.Login))?.SetValue(ownerUser, "owner");
        typeof(WebhookRepository).GetProperty(nameof(WebhookRepository.Owner))?.SetValue(repo, ownerUser);

        var pr = (WebhookPullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookPullRequest));
        typeof(WebhookPullRequest).GetProperty(nameof(WebhookPullRequest.Number))?.SetValue(pr, 100);

        var ev = (WebhookPullRequestEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookPullRequestAssignedEvent));
        typeof(WebhookPullRequestEvent).GetProperty(nameof(WebhookPullRequestEvent.Repository))?.SetValue(ev, repo);
        typeof(WebhookPullRequestEvent).GetProperty(nameof(WebhookPullRequestEvent.PullRequest))?.SetValue(ev, pr);

        return ev;
    }

    #region R12 Regression Tests

    [Fact]
    public async Task PullRequestPipeline_PostLockRefreshFails_StartsNewerRemoteWorkflowLabel_AbortsLabelMutationWithoutStaleWrites()
    {
        var workflowModule = new WorkflowStateModule();
        var gitHub = Substitute.For<IGitHubService>();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { workflowModule }, mutexEngine, gitHub, logger);

        // Stale converted_to_draft payload without workflow labels
        var prEvent = (Octokit.Webhooks.Events.PullRequest.PullRequestConvertedToDraftEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Events.PullRequest.PullRequestConvertedToDraftEvent));
        var pr = (Octokit.Webhooks.Models.PullRequestEvent.PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Models.PullRequestEvent.PullRequest));
        typeof(Octokit.Webhooks.Events.PullRequestEvent).GetProperty(nameof(Octokit.Webhooks.Events.PullRequestEvent.PullRequest))?.SetValue(prEvent, pr);

        var context = PullRequestContext.FromPullRequestEvent(
            gitHub,
            "captains",
            null,
            prEvent,
            Octokit.Webhooks.Events.PullRequest.PullRequestAction.ConvertedToDraft);

        // Remote GitHub already has Workflow: Ready For Review, but refresh fails transiently
        gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Simulated transient network failure"));

        await Assert.ThrowsAsync<HttpRequestException>(() => pipeline.ExecuteAsync(context));

        // Verify pipeline aborted and did not perform stale writes or removals
        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default(string[])!, default);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!, default);
        Assert.Empty(context.LabelsToAdd);
    }

    [Fact]
    public async Task PullRequestContext_RefreshAsync_DelayedConvertedToDraft_AuthoritativeRemoteNonDraftWins()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Draft))?.SetValue(freshPr, false);
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(freshPr, new StringEnum<ItemState>(ItemState.Open));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, Array.Empty<Octokit.Label>());

        gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PullRequest?>(freshPr));

        var prEvent = (Octokit.Webhooks.Events.PullRequest.PullRequestConvertedToDraftEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Events.PullRequest.PullRequestConvertedToDraftEvent));
        var pr = (Octokit.Webhooks.Models.PullRequestEvent.PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Models.PullRequestEvent.PullRequest));
        typeof(Octokit.Webhooks.Events.PullRequestEvent).GetProperty(nameof(Octokit.Webhooks.Events.PullRequestEvent.PullRequest))?.SetValue(prEvent, pr);

        var context = PullRequestContext.FromPullRequestEvent(
            gitHub,
            "captains",
            null,
            prEvent,
            Octokit.Webhooks.Events.PullRequest.PullRequestAction.ConvertedToDraft);

        var refreshed = await context.RefreshAsync();
        Assert.True(refreshed.IsRefreshed);
        Assert.False(context.IsDraft);
    }

    [Fact]
    public async Task PullRequestContext_RefreshAsync_DelayedClosedAction_AuthoritativeRemoteOpenWins()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(freshPr, new StringEnum<ItemState>(ItemState.Open));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, Array.Empty<Octokit.Label>());

        gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PullRequest?>(freshPr));

        var prEvent = (Octokit.Webhooks.Events.PullRequest.PullRequestClosedEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Events.PullRequest.PullRequestClosedEvent));
        var pr = (Octokit.Webhooks.Models.PullRequestEvent.PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Models.PullRequestEvent.PullRequest));
        typeof(Octokit.Webhooks.Events.PullRequestEvent).GetProperty(nameof(Octokit.Webhooks.Events.PullRequestEvent.PullRequest))?.SetValue(prEvent, pr);

        var context = PullRequestContext.FromPullRequestEvent(
            gitHub,
            "captains",
            null,
            prEvent,
            Octokit.Webhooks.Events.PullRequest.PullRequestAction.Closed);

        var refreshed = await context.RefreshAsync();
        Assert.True(refreshed.IsRefreshed);
        Assert.False(context.IsClosed);
        Assert.False(context.IsTerminal);
    }

    [Fact]
    public async Task PullRequestPipeline_TaskCanceledExceptionInitialWrite_RecoveryTimeout_ThrowsAggregateExceptionAndLogsError()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInReview);
                return Task.CompletedTask;
            });

        var gitHub = Substitute.For<IGitHubService>();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var mutexEngine = new LabelMutexEngine();
        // Short recovery timeout for fast test execution
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, logger, TimeSpan.FromMilliseconds(50));
        var context = CreateMockContext(gitHub, prNumber: 100);

        var initialPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(initialPr, Array.Empty<Label>());

        var prCallCount = 0;
        gitHub.GetPullRequestAsync("owner", "repo", 100, Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                var ct = ci.Arg<CancellationToken>();
                if (++prCallCount == 1)
                {
                    return (PullRequest?)initialPr;
                }
                // Simulate recovery timeout by waiting on recoveryToken until canceled
                await Task.Delay(Timeout.Infinite, ct);
                return (PullRequest?)initialPr;
            });

        // Initial write throws TaskCanceledException
        gitHub.AddLabelsAsync("owner", "repo", 100, Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException(new TaskCanceledException("Initial write HTTP timeout")));

        var aggEx = await Assert.ThrowsAsync<AggregateException>(() => pipeline.ExecuteAsync(context));
        Assert.Equal(2, aggEx.InnerExceptions.Count);
        Assert.IsType<TaskCanceledException>(aggEx.InnerExceptions[0]);
        Assert.IsAssignableFrom<OperationCanceledException>(aggEx.InnerExceptions[1]);

        logger.ReceivedWithAnyArgs().Log(
            LogLevel.Error,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("Failed to recover partial label updates")),
            Arg.Any<Exception?>(),
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task WorkflowStateModule_BlockedOnDraft_RemovesInDevAndReadyAndInReview()
    {
        var module = new WorkflowStateModule();
        var gitHub = Substitute.For<IGitHubService>();

        var labeledEvent = (Octokit.Webhooks.Events.PullRequest.PullRequestLabeledEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Events.PullRequest.PullRequestLabeledEvent));
        var blockedLabel = (Octokit.Webhooks.Models.Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Models.Label));
        typeof(Octokit.Webhooks.Models.Label).GetProperty(nameof(Octokit.Webhooks.Models.Label.Name))?.SetValue(blockedLabel, GitHubLabels.WorkflowBlocked);
        typeof(Octokit.Webhooks.Events.PullRequest.PullRequestLabeledEvent).GetProperty(nameof(Octokit.Webhooks.Events.PullRequest.PullRequestLabeledEvent.Label))?.SetValue(labeledEvent, blockedLabel);

        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 1,
            headSha: "sha",
            baseBranch: "main",
            isDraft: true,
            isMerged: false,
            title: "Draft PR",
            body: null,
            senderLogin: "contributor",
            authorLogin: "contributor",
            action: "labeled",
            existingLabels: new[] { GitHubLabels.WorkflowInDev, GitHubLabels.WorkflowBlocked },
            prAction: Octokit.Webhooks.Events.PullRequest.PullRequestAction.Labeled,
            prEvent: labeledEvent);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowInDev, context.LabelsToRemove);
        Assert.Contains(GitHubLabels.WorkflowInReview, context.LabelsToRemove);
        Assert.Contains(GitHubLabels.WorkflowReadyForReview, context.LabelsToRemove);
    }

    [Fact]
    public async Task WorkflowStateModule_UnlabeledBlocked_OnDraftPr_RestoresInDev()
    {
        var module = new WorkflowStateModule();
        var gitHub = Substitute.For<IGitHubService>();

        var unlabeledEvent = (Octokit.Webhooks.Events.PullRequest.PullRequestUnlabeledEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Events.PullRequest.PullRequestUnlabeledEvent));
        var blockedLabel = (Octokit.Webhooks.Models.Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Models.Label));
        typeof(Octokit.Webhooks.Models.Label).GetProperty(nameof(Octokit.Webhooks.Models.Label.Name))?.SetValue(blockedLabel, GitHubLabels.WorkflowBlocked);
        typeof(Octokit.Webhooks.Events.PullRequest.PullRequestUnlabeledEvent).GetProperty(nameof(Octokit.Webhooks.Events.PullRequest.PullRequestUnlabeledEvent.Label))?.SetValue(unlabeledEvent, blockedLabel);

        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 1,
            headSha: "sha",
            baseBranch: "main",
            isDraft: true,
            isMerged: false,
            title: "Draft PR",
            body: null,
            senderLogin: "contributor",
            authorLogin: "contributor",
            action: "unlabeled",
            existingLabels: Array.Empty<string>(),
            prAction: Octokit.Webhooks.Events.PullRequest.PullRequestAction.Unlabeled,
            prEvent: unlabeledEvent);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowInDev, context.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.WorkflowInReview, context.LabelsToAdd);
    }

    [Fact]
    public async Task BuildSystemAnalysisModule_SpecBuildSystemChangedFromCmakeToMeson_RemovesStaleCmakeLabel()
    {
        var module = new BuildSystemAnalysisModule();
        var gitHub = Substitute.For<IGitHubService>();

        var file = (Octokit.PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.PullRequestFile));
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.FileName))?.SetValue(file, "package.spec");
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.Status))?.SetValue(file, "modified");

        gitHub.GetPullRequestFilesAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Returns(new[] { file });

        gitHub.GetFileContentAsync("owner", "repo", "package.spec", "sha", Arg.Any<CancellationToken>())
            .Returns("BuildSystem:    meson\nName: test");

        var context = CreateMockContext(
            gitHub,
            prNumber: 1,
            headSha: "sha",
            existingLabels: new[] { GitHubLabels.BuildSystemCmake },
            prAction: Octokit.Webhooks.Events.PullRequest.PullRequestAction.Synchronize);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.BuildSystemMeson, context.LabelsToAdd);
        Assert.Contains(GitHubLabels.BuildSystemCmake, context.LabelsToRemove);
    }

    [Fact]
    public async Task BuildSystemAnalysisModule_CiFileRemoved_RemovesCiLabel()
    {
        var module = new BuildSystemAnalysisModule();
        var gitHub = Substitute.For<IGitHubService>();

        gitHub.GetPullRequestFilesAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<Octokit.PullRequestFile>());

        var context = CreateMockContext(
            gitHub,
            prNumber: 1,
            headSha: "sha",
            existingLabels: new[] { GitHubLabels.Ci, GitHubLabels.WorkflowReadyForReview },
            prAction: Octokit.Webhooks.Events.PullRequest.PullRequestAction.Synchronize);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.Ci, context.LabelsToRemove);
        Assert.DoesNotContain(GitHubLabels.WorkflowReadyForReview, context.LabelsToRemove);
    }

    [Fact]
    public async Task UserContributionModule_AuthorChangesToStaff_RemovesStaleCommunityLabels()
    {
        var module = new UserContributionModule();
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetPullRequestAuthorEmailAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Returns("staff@iscas.ac.cn");

        var context = CreateMockContext(
            gitHub,
            prNumber: 1,
            existingLabels: new[] { GitHubLabels.CommunityContribution, GitHubLabels.CommunityStudent });

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Empty(context.LabelsToAdd);
        Assert.Contains(GitHubLabels.CommunityContribution, context.LabelsToRemove);
        Assert.Contains(GitHubLabels.CommunityStudent, context.LabelsToRemove);
    }

    [Fact]
    public async Task UserContributionModule_TransientEmailFailure_PreservesExistingCommunityLabel()
    {
        var module = new UserContributionModule();
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetPullRequestAuthorEmailAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("Transient GitHub API gateway timeout"));

        var context = CreateMockContext(
            gitHub,
            prNumber: 1,
            existingLabels: new[] { GitHubLabels.CommunityStudent });

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.True(context.AuthorEmailLookupFailed);
        Assert.Empty(context.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.CommunityStudent, context.LabelsToRemove);
        Assert.DoesNotContain(GitHubLabels.CommunityContribution, context.LabelsToRemove);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("invalid-email-string")]
    public async Task UserContributionModule_MissingOrUnparseableEmail_ClearsCommunityLabels(string? email)
    {
        var module = new UserContributionModule();
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetPullRequestAuthorEmailAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Returns(email);

        var context = CreateMockContext(
            gitHub,
            prNumber: 1,
            existingLabels: new[] { GitHubLabels.CommunityContribution });

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Empty(context.LabelsToAdd);
        Assert.Contains(GitHubLabels.CommunityContribution, context.LabelsToRemove);
    }

    [Fact]
    public void BuildSystemAnalysisModule_ManagedLabels_ExcludesTargetRolling()
    {
        var module = new BuildSystemAnalysisModule();
        Assert.DoesNotContain(GitHubLabels.TargetRolling, BuildSystemAnalysisModule.ManagedLabels);
        Assert.Equal(BuildSystemAnalysisModule.ManagedLabels, ((IPullRequestModule)module).ManagedLabels);
    }

    [Fact]
    public async Task BuildSystemAnalysisModule_SpecsDirectoryRemoved_PreservesTargetRollingLabel()
    {
        var module = new BuildSystemAnalysisModule();
        var gitHub = Substitute.For<IGitHubService>();
        var file = (Octokit.PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.PullRequestFile));
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.FileName))?.SetValue(file, "src/main.c");
        gitHub.GetPullRequestFilesAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Returns(new[] { file });

        var context = CreateMockContext(
            gitHub,
            prNumber: 1,
            existingLabels: new[] { GitHubLabels.TargetRolling },
            prAction: Octokit.Webhooks.Events.PullRequest.PullRequestAction.Synchronize);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.DoesNotContain(GitHubLabels.TargetRolling, context.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.TargetRolling, context.LabelsToRemove);
    }

    [Fact]
    public async Task BuildSystemAnalysisModule_MultipleSpecFilesConcurrently_AssignsAllDeclaredBuildSystemsAndCi()
    {
        var module = new BuildSystemAnalysisModule();
        var gitHub = Substitute.For<IGitHubService>();

        var spec1 = (Octokit.PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.PullRequestFile));
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.FileName))?.SetValue(spec1, "SPECS/pkg1.spec");
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.Status))?.SetValue(spec1, "added");
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.Sha))?.SetValue(spec1, "sha_pkg1");

        var spec2 = (Octokit.PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.PullRequestFile));
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.FileName))?.SetValue(spec2, "SPECS/pkg2.spec");
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.Status))?.SetValue(spec2, "modified");
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.Sha))?.SetValue(spec2, "sha_pkg2");

        var spec3 = (Octokit.PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.PullRequestFile));
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.FileName))?.SetValue(spec3, "SPECS/pkg3.spec");
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.Status))?.SetValue(spec3, "modified");
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.Sha))?.SetValue(spec3, "sha_pkg3");

        var spec4 = (Octokit.PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.PullRequestFile));
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.FileName))?.SetValue(spec4, "SPECS/pkg4.spec");
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.Status))?.SetValue(spec4, "modified");
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.Sha))?.SetValue(spec4, "sha_pkg4");

        var ciFile = (Octokit.PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.PullRequestFile));
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.FileName))?.SetValue(ciFile, ".github/workflows/ci.yml");
        typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.Status))?.SetValue(ciFile, "modified");

        gitHub.GetPullRequestFilesAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Returns(new[] { spec1, spec2, spec3, spec4, ciFile });

        var current = 0;
        var peak = 0;

        gitHub.GetFileContentAsync("owner", "repo", Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async callInfo =>
            {
                var c = Interlocked.Increment(ref current);
                int currentPeak, newPeak;
                do
                {
                    currentPeak = peak;
                    newPeak = Math.Max(currentPeak, c);
                } while (Interlocked.CompareExchange(ref peak, newPeak, currentPeak) != currentPeak);

                await Task.Delay(25);
                Interlocked.Decrement(ref current);

                var path = callInfo.ArgAt<string>(2);
                return path switch
                {
                    "SPECS/pkg1.spec" => "Name: pkg1\nBuildSystem: autotools\n",
                    "SPECS/pkg2.spec" => "Name: pkg2\nBuildSystem: meson\n",
                    "SPECS/pkg3.spec" => "Name: pkg3\nBuildSystem: cmake\n",
                    "SPECS/pkg4.spec" => "Name: pkg4\nBuildSystem: golang\n",
                    _ => "Name: unknown\n"
                };
            });

        var context = CreateMockContext(
            gitHub,
            prNumber: 1,
            existingLabels: Array.Empty<string>(),
            prAction: Octokit.Webhooks.Events.PullRequest.PullRequestAction.Opened);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.Ci, context.LabelsToAdd);
        Assert.Contains(GitHubLabels.BuildSystemAutotools, context.LabelsToAdd);
        Assert.Contains(GitHubLabels.BuildSystemMeson, context.LabelsToAdd);
        Assert.Contains(GitHubLabels.BuildSystemCmake, context.LabelsToAdd);
        Assert.Contains(GitHubLabels.BuildSystemGolang, context.LabelsToAdd);

        // Concurrency peak guardian: peak must be > 1 to prove parallel processing
        Assert.True(peak > 1, $"Expected concurrent fetches, observed peak was {peak}");
    }

    [Fact]
    public void UserContributionModule_ExposesInterfaceManagedLabels()
    {
        var module = new UserContributionModule();
        Assert.Equal(UserContributionModule.ManagedLabels, ((IPullRequestModule)module).ManagedLabels);
    }

    [Fact]
    public async Task PullRequestLockManager_Dispose_CleansUpSemaphoresAndThrowsOnSubsequentCalls()
    {
        var manager = new PullRequestLockManager();
        using (await manager.AcquireLockAsync("owner", "repo", 42))
        {
            // Lock acquired and released
        }

        manager.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            manager.AcquireLockAsync("owner", "repo", 42));
    }

    private static Octokit.IResponse CreateOctokitResponse(System.Net.HttpStatusCode statusCode)
    {
        var response = Substitute.For<Octokit.IResponse>();
        response.StatusCode.Returns(statusCode);
        return response;
    }

    [Fact]
    public async Task PullRequestPipeline_OctokitNotFoundException_AbortsWithoutRetrying()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var notFoundEx = new Octokit.NotFoundException(CreateOctokitResponse(System.Net.HttpStatusCode.NotFound));
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(notFoundEx);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, prNumber: 1);
        await pipeline.ExecuteAsync(context);

        // Gone (404 NotFoundException) should only be attempted once without throwing
        await gitHub.Received(1).GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>());
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_OctokitApiException400_AbortsWithoutRetrying()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var badRequestEx = new Octokit.ApiException(CreateOctokitResponse(System.Net.HttpStatusCode.BadRequest));
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(badRequestEx);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, prNumber: 1);
        var ex = await Assert.ThrowsAsync<NonRetriablePipelineException>(() => pipeline.ExecuteAsync(context));
        Assert.Same(badRequestEx, ex.InnerException);

        // Non-retriable 400 error should only be attempted once
        await gitHub.Received(1).GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>());
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_OctokitApiValidationException422_AbortsWithoutRetrying()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var validationEx = new Octokit.ApiValidationException(CreateOctokitResponse(System.Net.HttpStatusCode.UnprocessableEntity));
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(validationEx);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, prNumber: 1);
        var ex = await Assert.ThrowsAsync<NonRetriablePipelineException>(() => pipeline.ExecuteAsync(context));
        Assert.Same(validationEx, ex.InnerException);

        // Non-retriable 422 error should only be attempted once
        await gitHub.Received(1).GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>());
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_OctokitRateLimitExceededException_RetriesInlineThenThrowsForDispatcher()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var rateLimitEx = (Octokit.RateLimitExceededException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.RateLimitExceededException));
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(rateLimitEx);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, prNumber: 1);
        await Assert.ThrowsAsync<Octokit.RateLimitExceededException>(() => pipeline.ExecuteAsync(context));

        // Rate limit 403 error is transient: performs 2 inline attempts then surfaces for WebhookDispatcher retry
        await gitHub.Received(2).GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>());
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_OctokitAbuseException_RetriesInlineThenThrowsForDispatcher()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var abuseEx = (Octokit.AbuseException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.AbuseException));
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(abuseEx);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, prNumber: 1);
        await Assert.ThrowsAsync<Octokit.AbuseException>(() => pipeline.ExecuteAsync(context));

        // Abuse rate limit 403 error is transient: performs 2 inline attempts then surfaces for WebhookDispatcher retry
        await gitHub.Received(2).GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>());
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_OctokitApiException500_RetriesInlineThenThrowsForDispatcher()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var serverErrorEx = new Octokit.ApiException(CreateOctokitResponse(System.Net.HttpStatusCode.InternalServerError));
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(serverErrorEx);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, prNumber: 1);
        await Assert.ThrowsAsync<Octokit.ApiException>(() => pipeline.ExecuteAsync(context));

        // Server 500 error is transient: performs 2 inline attempts then surfaces for WebhookDispatcher retry
        await gitHub.Received(2).GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>());
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_HttpRequestException400_AbortsWithoutRetrying()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var badRequestEx = new HttpRequestException("Bad request", null, System.Net.HttpStatusCode.BadRequest);
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(badRequestEx);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, prNumber: 1);
        var ex = await Assert.ThrowsAsync<NonRetriablePipelineException>(() => pipeline.ExecuteAsync(context));
        Assert.Same(badRequestEx, ex.InnerException);

        // Non-retriable 400 error should only be attempted once
        await gitHub.Received(1).GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>());
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_OctokitAuthorizationException_AbortsWithoutRetrying()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var authEx = (Octokit.AuthorizationException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.AuthorizationException));
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(authEx);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, prNumber: 1);
        var ex = await Assert.ThrowsAsync<NonRetriablePipelineException>(() => pipeline.ExecuteAsync(context));
        Assert.Same(authEx, ex.InnerException);

        // Non-retriable 401 error should only be attempted once
        await gitHub.Received(1).GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>());
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_OctokitForbiddenException_AbortsWithoutRetrying()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var forbiddenEx = (Octokit.ForbiddenException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.ForbiddenException));
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(forbiddenEx);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, prNumber: 1);
        var ex = await Assert.ThrowsAsync<NonRetriablePipelineException>(() => pipeline.ExecuteAsync(context));
        Assert.Same(forbiddenEx, ex.InnerException);

        // Non-retriable 403 error should only be attempted once
        await gitHub.Received(1).GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>());
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_PostRefreshHasEligibleModuleFalse_ExitsEarly()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        // Initially returns true (if asked), but after refresh returns false
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(false);

        var gitHub = Substitute.For<IGitHubService>();
        var dummyPr = (Octokit.PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.PullRequest));
        typeof(Octokit.PullRequest).GetProperty(nameof(Octokit.PullRequest.Labels))?.SetValue(dummyPr, Array.Empty<Octokit.Label>());
        typeof(Octokit.PullRequest).GetProperty(nameof(Octokit.PullRequest.State))?.SetValue(dummyPr, new Octokit.StringEnum<Octokit.ItemState>(Octokit.ItemState.Open));
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Returns(dummyPr);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, prNumber: 1);
        await pipeline.ExecuteAsync(context);

        // Refresh succeeds, but HasEligibleModule returns false, so module.ProcessAsync is not called
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default!);
    }

    [Fact]
    public async Task PullRequestPipeline_TransientNetworkErrorWithoutStatusCode_RetriesInlineThenThrowsForDispatcher()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var networkEx = new HttpRequestException("Socket connection reset without status code");
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(networkEx);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub);

        var context = CreateMockContext(gitHub, prNumber: 1);
        await Assert.ThrowsAsync<HttpRequestException>(() => pipeline.ExecuteAsync(context));

        // Network error without 4xx status code is transient: 2 inline attempts then throws for WebhookDispatcher
        await gitHub.Received(2).GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>());
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
    }

    [Fact]
    public void PullRequestContext_ReconcileLabels_WithPredicate_AddsAndRemovesCorrectly()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var context = CreateMockContext(gitHub, existingLabels: new[] { "label-a", "label-b", "unmanaged" });
        var managed = new[] { "label-a", "label-b", "label-c" };

        context.ReconcileLabels(managed, l => l == "label-c");

        Assert.Contains("label-c", context.LabelsToAdd);
        Assert.Contains("label-a", context.LabelsToRemove);
        Assert.Contains("label-b", context.LabelsToRemove);
        Assert.DoesNotContain("unmanaged", context.LabelsToRemove);
    }

    [Fact]
    public void PullRequestContext_ReconcileLabels_WithString_AddsAndRemovesCorrectly()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var context = CreateMockContext(gitHub, existingLabels: new[] { "label-a" });
        var managed = new[] { "label-a", "label-b" };

        context.ReconcileLabels(managed, "label-b");

        Assert.Contains("label-b", context.LabelsToAdd);
        Assert.Contains("label-a", context.LabelsToRemove);
    }

    #region R17 Regression Tests

    [Fact]
    public async Task PullRequestContext_RefreshAsync_NullLabels_FailsClosedAndRecordsException()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(freshPr, new StringEnum<ItemState>(ItemState.Open));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, null);

        gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PullRequest?>(freshPr));

        var context = CreateMockContext(gitHub, prNumber: 1, existingLabels: new[] { "existing-label" });

        var success = await context.RefreshAsync();

        Assert.False(success.IsRefreshed);
        Assert.Equal(RefreshOutcome.InvalidState, success.Outcome);
        Assert.NotNull(context.LastRefreshException);
        Assert.IsType<InvalidOperationException>(context.LastRefreshException);
        // Preserves previous existing labels rather than corrupting state
        Assert.Contains("existing-label", context.ExistingLabels);
    }

    [Fact]
    public async Task PullRequestPipeline_DelayedClosedEvent_RemoteReopened_PreservesActiveWorkflowLabels()
    {
        // Scenario 1: Remote is open and has Workflow: In Review. A delayed closed event arrives.
        var remoteLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { GitHubLabels.WorkflowInReview };
        var gitHub = Substitute.For<IGitHubService>();

        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(freshPr, new StringEnum<ItemState>(ItemState.Open));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Draft))?.SetValue(freshPr, false);

        gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var labelList = remoteLabels.Select(name =>
                {
                    var lbl = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
                    typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(lbl, name);
                    return lbl;
                }).ToList();
                typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, labelList);
                return Task.FromResult<PullRequest?>(freshPr);
            });

        gitHub.AddLabelsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                foreach (var l in ci.Arg<string[]>()) remoteLabels.Add(l);
                return Task.CompletedTask;
            });

        gitHub.RemoveLabelAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                remoteLabels.Remove(ci.ArgAt<string>(3));
                return Task.CompletedTask;
            });

        var workflowModule = new WorkflowStateModule();
        var mutexEngine = new LabelMutexEngine();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var pipeline = new PullRequestPipeline(new[] { workflowModule }, mutexEngine, gitHub, logger);

        // Stale closed webhook payload
        var closedEvent = (Octokit.Webhooks.Events.PullRequest.PullRequestClosedEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Events.PullRequest.PullRequestClosedEvent));
        var pr = (Octokit.Webhooks.Models.PullRequestEvent.PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Models.PullRequestEvent.PullRequest));
        typeof(Octokit.Webhooks.Events.PullRequestEvent).GetProperty(nameof(Octokit.Webhooks.Events.PullRequestEvent.PullRequest))?.SetValue(closedEvent, pr);

        var context = PullRequestContext.FromPullRequestEvent(
            gitHub,
            "captains",
            null,
            closedEvent,
            Octokit.Webhooks.Events.PullRequest.PullRequestAction.Closed);

        await pipeline.ExecuteAsync(context);

        // Assert final remote set: In Review was preserved, not wiped!
        Assert.Contains(GitHubLabels.WorkflowInReview, remoteLabels);
        Assert.DoesNotContain(GitHubLabels.WorkflowComplete, remoteLabels);
    }

    [Fact]
    public async Task PullRequestPipeline_DelayedUnlabeledEvent_RemoteReblocked_PreservesWorkflowBlocked()
    {
        // Scenario 2: Remote is re-blocked (Workflow: Blocked). A delayed unlabeled event arrives.
        var remoteLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { GitHubLabels.WorkflowBlocked };
        var gitHub = Substitute.For<IGitHubService>();

        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(freshPr, new StringEnum<ItemState>(ItemState.Open));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Draft))?.SetValue(freshPr, false);

        gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var labelList = remoteLabels.Select(name =>
                {
                    var lbl = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
                    typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(lbl, name);
                    return lbl;
                }).ToList();
                typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, labelList);
                return Task.FromResult<PullRequest?>(freshPr);
            });

        gitHub.AddLabelsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                foreach (var l in ci.Arg<string[]>()) remoteLabels.Add(l);
                return Task.CompletedTask;
            });

        gitHub.RemoveLabelAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                remoteLabels.Remove(ci.ArgAt<string>(3));
                return Task.CompletedTask;
            });

        var workflowModule = new WorkflowStateModule();
        var mutexEngine = new LabelMutexEngine();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var pipeline = new PullRequestPipeline(new[] { workflowModule }, mutexEngine, gitHub, logger);

        // Stale unlabeled webhook payload
        var unlabeledEvent = (Octokit.Webhooks.Events.PullRequest.PullRequestUnlabeledEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Events.PullRequest.PullRequestUnlabeledEvent));
        var blockedLabel = (Octokit.Webhooks.Models.Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Models.Label));
        typeof(Octokit.Webhooks.Models.Label).GetProperty(nameof(Octokit.Webhooks.Models.Label.Name))?.SetValue(blockedLabel, GitHubLabels.WorkflowBlocked);
        typeof(Octokit.Webhooks.Events.PullRequest.PullRequestUnlabeledEvent).GetProperty(nameof(Octokit.Webhooks.Events.PullRequest.PullRequestUnlabeledEvent.Label))?.SetValue(unlabeledEvent, blockedLabel);

        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 1,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: false,
            title: "PR",
            body: null,
            senderLogin: "contributor",
            authorLogin: "contributor",
            action: "unlabeled",
            existingLabels: Array.Empty<string>(),
            prAction: Octokit.Webhooks.Events.PullRequest.PullRequestAction.Unlabeled,
            prEvent: unlabeledEvent);

        await pipeline.ExecuteAsync(context);

        // Assert final remote set: Blocked was preserved and In Review was not added!
        Assert.Contains(GitHubLabels.WorkflowBlocked, remoteLabels);
        Assert.DoesNotContain(GitHubLabels.WorkflowInReview, remoteLabels);
    }

    [Fact]
    public async Task PullRequestPipeline_DelayedLabeledEvent_RemoteUnblocked_PreservesActiveWorkflowLabels()
    {
        // Scenario 3: Remote was unblocked and is In Review. A delayed labeled(Blocked) event arrives.
        var remoteLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { GitHubLabels.WorkflowInReview };
        var gitHub = Substitute.For<IGitHubService>();

        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(freshPr, new StringEnum<ItemState>(ItemState.Open));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Draft))?.SetValue(freshPr, false);

        gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var labelList = remoteLabels.Select(name =>
                {
                    var lbl = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
                    typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(lbl, name);
                    return lbl;
                }).ToList();
                typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, labelList);
                return Task.FromResult<PullRequest?>(freshPr);
            });

        gitHub.AddLabelsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                foreach (var l in ci.Arg<string[]>()) remoteLabels.Add(l);
                return Task.CompletedTask;
            });

        gitHub.RemoveLabelAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                remoteLabels.Remove(ci.ArgAt<string>(3));
                return Task.CompletedTask;
            });

        var workflowModule = new WorkflowStateModule();
        var mutexEngine = new LabelMutexEngine();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var pipeline = new PullRequestPipeline(new[] { workflowModule }, mutexEngine, gitHub, logger);

        // Stale labeled webhook payload
        var labeledEvent = (Octokit.Webhooks.Events.PullRequest.PullRequestLabeledEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Events.PullRequest.PullRequestLabeledEvent));
        var blockedLabel = (Octokit.Webhooks.Models.Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Models.Label));
        typeof(Octokit.Webhooks.Models.Label).GetProperty(nameof(Octokit.Webhooks.Models.Label.Name))?.SetValue(blockedLabel, GitHubLabels.WorkflowBlocked);
        typeof(Octokit.Webhooks.Events.PullRequest.PullRequestLabeledEvent).GetProperty(nameof(Octokit.Webhooks.Events.PullRequest.PullRequestLabeledEvent.Label))?.SetValue(labeledEvent, blockedLabel);

        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 1,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: false,
            title: "PR",
            body: null,
            senderLogin: "contributor",
            authorLogin: "contributor",
            action: "labeled",
            existingLabels: new[] { GitHubLabels.WorkflowInReview },
            prAction: Octokit.Webhooks.Events.PullRequest.PullRequestAction.Labeled,
            prEvent: labeledEvent);

        await pipeline.ExecuteAsync(context);

        // Assert final remote set: In Review was preserved, not stripped!
        Assert.Contains(GitHubLabels.WorkflowInReview, remoteLabels);
        Assert.DoesNotContain(GitHubLabels.WorkflowBlocked, remoteLabels);
    }

    [Fact]
    public async Task PullRequestPipeline_MultiEvent_CiFileRemoved_ConvergesFinalRemoteLabels()
    {
        // Two consecutive pipeline executions:
        // Event 1: PR has .github/workflows/ci.yml -> adds CI.
        // Event 2: PR files changed, CI file removed -> removes CI.
        var remoteLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var currentFiles = new List<string> { ".github/workflows/ci.yml" };
        var gitHub = Substitute.For<IGitHubService>();

        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(freshPr, new StringEnum<ItemState>(ItemState.Open));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Draft))?.SetValue(freshPr, false);

        gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var labelList = remoteLabels.Select(name =>
                {
                    var lbl = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
                    typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(lbl, name);
                    return lbl;
                }).ToList();
                typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, labelList);
                return Task.FromResult<PullRequest?>(freshPr);
            });

        gitHub.GetPullRequestFilesAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                IReadOnlyList<Octokit.PullRequestFile> files = currentFiles.Select(f =>
                {
                    var prFile = (Octokit.PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.PullRequestFile));
                    typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.FileName))?.SetValue(prFile, f);
                    typeof(Octokit.PullRequestFile).GetProperty(nameof(Octokit.PullRequestFile.Status))?.SetValue(prFile, "modified");
                    return prFile;
                }).ToList();
                return Task.FromResult(files);
            });

        gitHub.GetFileContentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns("Name: test\nVersion: 1.0");

        gitHub.AddLabelsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                foreach (var l in ci.Arg<string[]>()) remoteLabels.Add(l);
                return Task.CompletedTask;
            });

        gitHub.RemoveLabelAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                remoteLabels.Remove(ci.ArgAt<string>(3));
                return Task.CompletedTask;
            });

        var module = new BuildSystemAnalysisModule();
        var mutexEngine = new LabelMutexEngine();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, logger);

        // Run Event 1: Opened
        var ctx1 = CreateMockContext(gitHub, prNumber: 1, action: "opened", prAction: Octokit.Webhooks.Events.PullRequest.PullRequestAction.Opened);
        await pipeline.ExecuteAsync(ctx1);
        Assert.Contains(GitHubLabels.Ci, remoteLabels);

        // Run Event 2: Synchronize with CI file removed
        currentFiles.Clear();
        currentFiles.Add("src/main.c");
        var ctx2 = CreateMockContext(gitHub, prNumber: 1, action: "synchronize", prAction: Octokit.Webhooks.Events.PullRequest.PullRequestAction.Synchronize);
        await pipeline.ExecuteAsync(ctx2);

        // Final remote state: CI was cleanly removed
        Assert.DoesNotContain(GitHubLabels.Ci, remoteLabels);
    }

    [Fact]
    public async Task PullRequestPipeline_MultiEvent_CommunityEmailChangedToUnknown_ConvergesFinalRemoteLabels()
    {
        // Event 1: Author has community email -> adds Community: Contribution.
        // Event 2: Author email becomes unparseable/unknown -> removes Community: Contribution.
        var remoteLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? authorEmail = "alice@gmail.com";
        var gitHub = Substitute.For<IGitHubService>();

        var freshPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(freshPr, new StringEnum<ItemState>(ItemState.Open));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Draft))?.SetValue(freshPr, false);

        gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var labelList = remoteLabels.Select(name =>
                {
                    var lbl = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
                    typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(lbl, name);
                    return lbl;
                }).ToList();
                typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(freshPr, labelList);
                return Task.FromResult<PullRequest?>(freshPr);
            });

        gitHub.GetPullRequestAuthorEmailAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => authorEmail);

        gitHub.AddLabelsAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                foreach (var l in ci.Arg<string[]>()) remoteLabels.Add(l);
                return Task.CompletedTask;
            });

        gitHub.RemoveLabelAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                remoteLabels.Remove(ci.ArgAt<string>(3));
                return Task.CompletedTask;
            });

        var module = new UserContributionModule();
        var mutexEngine = new LabelMutexEngine();
        var logger = Substitute.For<ILogger<PullRequestPipeline>>();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, logger);

        // Run Event 1: Opened with community email
        var ctx1 = CreateMockContext(gitHub, prNumber: 1, action: "opened", prAction: Octokit.Webhooks.Events.PullRequest.PullRequestAction.Opened);
        await pipeline.ExecuteAsync(ctx1);
        Assert.Contains(GitHubLabels.CommunityContribution, remoteLabels);

        // Run Event 2: Synchronize with unknown email
        authorEmail = "not-an-email";
        var ctx2 = CreateMockContext(gitHub, prNumber: 1, action: "synchronize", prAction: Octokit.Webhooks.Events.PullRequest.PullRequestAction.Synchronize);
        await pipeline.ExecuteAsync(ctx2);

        // Final remote state: Community: Contribution was cleanly removed
        Assert.DoesNotContain(GitHubLabels.CommunityContribution, remoteLabels);
    }

    #endregion

    #endregion

    #region Event and Context Tests
    [Fact]
    public void PullRequestContext_FromPullRequestEvent_InitializesProperties()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var ev = CreatePullRequestEvent();

        var context = PullRequestContext.FromPullRequestEvent(gitHub, "captains", null, ev, WebhookPullRequestAction.Opened);

        Assert.Equal("owner", context.Owner);
        Assert.Equal("repo", context.Repo);
        Assert.Equal(100, context.PrNumber);
        Assert.Equal(PullRequestEventType.PullRequest, context.EventType);
        Assert.Equal(WebhookPullRequestAction.Opened, context.PullRequestAction);
    }

    [Fact]
    public void PullRequestContext_FromReviewEvent_InitializesProperties()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var ev = CreateReviewEvent("reviewer");

        var context = PullRequestContext.FromReviewEvent(gitHub, "captains", null, ev, WebhookPullRequestReviewAction.Submitted);

        Assert.Equal("owner", context.Owner);
        Assert.Equal("repo", context.Repo);
        Assert.Equal(100, context.PrNumber);
        Assert.Equal(PullRequestEventType.Review, context.EventType);
        Assert.Equal(WebhookPullRequestReviewAction.Submitted, context.PullRequestReviewAction);
    }

    [Fact]
    public void PullRequestContext_FromIssueCommentEvent_InitializesProperties()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var ev = CreateCommentEvent("commenter", isPr: true);

        var context = PullRequestContext.FromIssueCommentEvent(gitHub, "captains", null, ev, WebhookIssueCommentAction.Created);

        Assert.Equal("owner", context.Owner);
        Assert.Equal("repo", context.Repo);
        Assert.Equal(100, context.PrNumber);
        Assert.Equal(PullRequestEventType.IssueComment, context.EventType);
        Assert.Equal(WebhookIssueCommentAction.Created, context.IssueCommentAction);
    }

    [Theory]
    [InlineData("author", "author", "User", true)]
    [InlineData("bot-user[bot]", "author", "Bot", true)]
    [InlineData("whitelisted-bot", "author", "User", true)]
    [InlineData("other-user", "author", "User", false)]
    [InlineData(null, "author", "User", false)]
    public void PullRequestContext_IsSenderAuthorOrBot_EvaluatesCorrectly(
        string? sender, string? author, string? senderType, bool expected)
    {
        var gitHub = Substitute.For<IGitHubService>();
        var context = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 1,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: null,
            title: "PR",
            body: "",
            senderLogin: sender,
            authorLogin: author,
            action: string.Empty,
            existingLabels: Array.Empty<string>(),
            senderType: senderType);

        var isAuthorOrBot = context.IsSenderAuthorOrBot(new[] { "whitelisted-bot" });

        Assert.Equal(expected, isAuthorOrBot);
    }

    [Fact]
    public void BotDetectionHelper_WhenSenderLoginNullOrWhitespace_ReturnsFalse()
    {
        Assert.False(BotDetectionHelper.IsBot(null, "User"));
        Assert.False(BotDetectionHelper.IsBot("", "User"));
        Assert.False(BotDetectionHelper.IsBot("   ", "User"));
    }

    [Fact]
    public void PullRequestContext_FromPullRequestEvent_WithNullRepositoryAndHead_HandlesNullGracefully()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var ev = (WebhookPullRequestEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookPullRequestAssignedEvent));
        var pr = (WebhookPullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookPullRequest));
        typeof(WebhookPullRequestEvent).GetProperty(nameof(WebhookPullRequestEvent.PullRequest))?.SetValue(ev, pr);

        var context = PullRequestContext.FromPullRequestEvent(gitHub, "captains", null, ev, WebhookPullRequestAction.Opened);

        Assert.Equal(string.Empty, context.Owner);
        Assert.Equal(string.Empty, context.Repo);
        Assert.Equal(string.Empty, context.HeadSha);
    }

    [Fact]
    public void PullRequestContext_FromReviewEvent_WithNullRepositoryAndHead_HandlesNullGracefully()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var ev = (WebhookPullRequestReviewEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookPullRequestReviewSubmittedEvent));
        var pr = (WebhookSimplePullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookSimplePullRequest));
        typeof(WebhookPullRequestReviewEvent).GetProperty(nameof(WebhookPullRequestReviewEvent.PullRequest))?.SetValue(ev, pr);

        var context = PullRequestContext.FromReviewEvent(gitHub, "captains", null, ev, WebhookPullRequestReviewAction.Submitted);

        Assert.Equal(string.Empty, context.Owner);
        Assert.Equal(string.Empty, context.Repo);
        Assert.Equal(string.Empty, context.HeadSha);
    }

    [Fact]
    public void PullRequestContext_FromIssueCommentEvent_WithNullRepositoryAndUser_HandlesNullGracefully()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var ev = (WebhookIssueCommentEvent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookIssueCommentCreatedEvent));
        var issue = (WebhookIssue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WebhookIssue));
        typeof(WebhookIssueCommentEvent).GetProperty(nameof(WebhookIssueCommentEvent.Issue))?.SetValue(ev, issue);

        var context = PullRequestContext.FromIssueCommentEvent(gitHub, "captains", null, ev, WebhookIssueCommentAction.Created);

        Assert.Equal(string.Empty, context.Owner);
        Assert.Equal(string.Empty, context.Repo);
        Assert.Null(context.AuthorLogin);
    }

    [Fact]
    public async Task PullRequestPipeline_DuplicateOpenedWebhookDelivery_ProducesZeroDuplicateWrites()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var modules = new IPullRequestModule[]
        {
            new WorkflowStateModule(),
            new ShinyNewPrModule()
        };
        var pipeline = new PullRequestPipeline(modules, mutexEngine, gitHub);

        var appliedLabels = new[] { GitHubLabels.WorkflowReadyForReview, GitHubLabels.StatusNew };
        var ctx = CreateMockContext(
            gitHub,
            prNumber: 77,
            isDraft: false,
            action: nameof(WebhookPullRequestAction.Opened),
            prAction: WebhookPullRequestAction.Opened,
            existingLabels: appliedLabels,
            mockRefresh: true);

        await pipeline.ExecuteAsync(ctx);

        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default!, default);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!, default);
        await gitHub.DidNotReceiveWithAnyArgs().CreateCommentAsync(default!, default!, default, default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_OutOfOrderOpenedWebhookOnClosedMergedPr_DoesNotRegressToInDev()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new IPullRequestModule[] { new WorkflowStateModule() }, mutexEngine, gitHub);

        // Authoritative remote state shows PR #88 is already closed+merged with Workflow: Complete
        var closedMergedPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Draft))?.SetValue(closedMergedPr, false);
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(closedMergedPr, new StringEnum<ItemState>(ItemState.Closed));
        typeof(PullRequest).GetProperty(nameof(PullRequest.MergedAt))?.SetValue(closedMergedPr, (DateTimeOffset?)DateTimeOffset.UtcNow);
        var completeLabel = (Octokit.Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Label));
        typeof(Octokit.Label).GetProperty(nameof(Octokit.Label.Name))?.SetValue(completeLabel, GitHubLabels.WorkflowComplete);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(closedMergedPr, new[] { completeLabel });

        gitHub.GetPullRequestAsync("owner", "repo", 88, Arg.Any<CancellationToken>())
            .Returns(closedMergedPr);

        // Stale out-of-order 'opened' draft payload arrives late
        var staleOpenedCtx = CreateMockContext(
            gitHub,
            prNumber: 88,
            isDraft: true,
            action: nameof(WebhookPullRequestAction.Opened),
            prAction: WebhookPullRequestAction.Opened,
            existingLabels: Array.Empty<string>(),
            mockRefresh: false);

        await pipeline.ExecuteAsync(staleOpenedCtx);

        await gitHub.DidNotReceiveWithAnyArgs().AddLabelsAsync(default!, default!, default, default!, default);
        await gitHub.DidNotReceiveWithAnyArgs().RemoveLabelAsync(default!, default!, default, default!, default);
    }

    [Fact]
    public async Task BuildSystemAnalysisModule_SpecReturnsNotFound_PreservesBuildSystemLabelsAndStillAppliesCi()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var deletedForkSpec = (PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequestFile));
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.FileName))?.SetValue(deletedForkSpec, "SPECS/orphan/orphan.spec");
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.Status))?.SetValue(deletedForkSpec, "modified");

        var ciFile = (PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequestFile));
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.FileName))?.SetValue(ciFile, ".github/workflows/ci.yml");
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.Status))?.SetValue(ciFile, "modified");

        gitHub.GetPullRequestFilesAsync("owner", "repo", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<PullRequestFile> { deletedForkSpec, ciFile });

        var notFoundResp = Substitute.For<IResponse>();
        notFoundResp.StatusCode.Returns(System.Net.HttpStatusCode.NotFound);
        gitHub.GetFileContentAsync("owner", "repo", "SPECS/orphan/orphan.spec", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new NotFoundException(notFoundResp));

        var module = new BuildSystemAnalysisModule();
        var context = CreateMockContext(
            gitHub,
            existingLabels: new[] { GitHubLabels.BuildSystemCmake });

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.Ci, context.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.BuildSystemCmake, context.LabelsToRemove);
        Assert.DoesNotContain(context.LabelsToAdd, l => l.StartsWith("BuildSystem:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(System.Net.HttpStatusCode.Forbidden)]
    [InlineData(System.Net.HttpStatusCode.Gone)]
    public async Task BuildSystemAnalysisModule_SpecReturnsForbiddenOrGone_PreservesBuildSystemLabelsAndStillAppliesCi(System.Net.HttpStatusCode statusCode)
    {
        var gitHub = Substitute.For<IGitHubService>();
        var forkSpec = (PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequestFile));
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.FileName))?.SetValue(forkSpec, "SPECS/fork/fork.spec");
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.Status))?.SetValue(forkSpec, "modified");

        var ciFile = (PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequestFile));
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.FileName))?.SetValue(ciFile, ".github/workflows/ci.yml");
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.Status))?.SetValue(ciFile, "modified");

        gitHub.GetPullRequestFilesAsync("owner", "repo", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<PullRequestFile> { forkSpec, ciFile });

        var resp = Substitute.For<IResponse>();
        resp.StatusCode.Returns(statusCode);
        Exception apiEx = statusCode == System.Net.HttpStatusCode.Forbidden
            ? new ForbiddenException(resp)
            : new ApiException("Gone", statusCode);

        gitHub.GetFileContentAsync("owner", "repo", "SPECS/fork/fork.spec", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => Task.FromException<string>(apiEx));

        var module = new BuildSystemAnalysisModule();
        var context = CreateMockContext(
            gitHub,
            existingLabels: new[] { GitHubLabels.BuildSystemCmake });

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.Ci, context.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.BuildSystemCmake, context.LabelsToRemove);
        Assert.DoesNotContain(context.LabelsToAdd, l => l.StartsWith("BuildSystem:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildSystemAnalysisModule_SpecReturns503_PropagatesTransientException()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var forkSpec = (PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequestFile));
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.FileName))?.SetValue(forkSpec, "SPECS/transient/transient.spec");
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.Status))?.SetValue(forkSpec, "modified");

        gitHub.GetPullRequestFilesAsync("owner", "repo", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<PullRequestFile> { forkSpec });
        gitHub.GetFileContentAsync("owner", "repo", "SPECS/transient/transient.spec", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new ApiException("Service Unavailable", System.Net.HttpStatusCode.ServiceUnavailable));

        var module = new BuildSystemAnalysisModule();
        var context = CreateMockContext(gitHub);

        await Assert.ThrowsAsync<ApiException>(() => module.ProcessAsync(context, CancellationToken.None));
    }

    #region R53 Regression Tests

    public static TheoryData<string, Exception, bool> TransientErrorClassificationCases
    {
        get
        {
            var data = new TheoryData<string, Exception, bool>();
            static ApiException MakeApi(System.Net.HttpStatusCode status) =>
                new ApiException(CreateOctokitResponse(status));

            data.Add("ApiException 408 RequestTimeout", MakeApi(System.Net.HttpStatusCode.RequestTimeout), false);
            data.Add("ApiException 425 TooEarly", MakeApi((System.Net.HttpStatusCode)425), false);
            data.Add("ApiException 429 TooManyRequests", MakeApi(System.Net.HttpStatusCode.TooManyRequests), false);
            data.Add("HttpRequestException 408 RequestTimeout", new HttpRequestException("timeout", null, System.Net.HttpStatusCode.RequestTimeout), false);
            data.Add("HttpRequestException 425 TooEarly", new HttpRequestException("too early", null, (System.Net.HttpStatusCode)425), false);
            data.Add("HttpRequestException 429 TooManyRequests", new HttpRequestException("rate limited", null, System.Net.HttpStatusCode.TooManyRequests), false);
            data.Add("RateLimitExceededException", (RateLimitExceededException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RateLimitExceededException)), false);
            data.Add("SecondaryRateLimitExceededException", (SecondaryRateLimitExceededException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SecondaryRateLimitExceededException)), false);
            data.Add("AbuseException", (AbuseException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AbuseException)), false);
            data.Add("ApiException 500 InternalServerError", MakeApi(System.Net.HttpStatusCode.InternalServerError), false);
            data.Add("ApiException 503 ServiceUnavailable", MakeApi(System.Net.HttpStatusCode.ServiceUnavailable), false);
            data.Add("HttpRequestException 502 BadGateway", new HttpRequestException("bad gw", null, System.Net.HttpStatusCode.BadGateway), false);
            data.Add("HttpRequestException without status", new HttpRequestException("socket reset"), false);

            data.Add("ApiException 400 BadRequest", MakeApi(System.Net.HttpStatusCode.BadRequest), true);
            data.Add("ApiException 401 Unauthorized", MakeApi(System.Net.HttpStatusCode.Unauthorized), true);
            data.Add("ApiException 403 Forbidden", MakeApi(System.Net.HttpStatusCode.Forbidden), true);
            data.Add("ApiException 404 NotFound", MakeApi(System.Net.HttpStatusCode.NotFound), true);
            data.Add("ApiException 422 UnprocessableEntity", MakeApi(System.Net.HttpStatusCode.UnprocessableEntity), true);
            data.Add("HttpRequestException 400 BadRequest", new HttpRequestException("bad", null, System.Net.HttpStatusCode.BadRequest), true);
            data.Add("HttpRequestException 403 Forbidden", new HttpRequestException("forbidden", null, System.Net.HttpStatusCode.Forbidden), true);
            data.Add("HttpRequestException 404 NotFound", new HttpRequestException("not found", null, System.Net.HttpStatusCode.NotFound), true);
            data.Add("HttpRequestException 422 UnprocessableEntity", new HttpRequestException("invalid", null, System.Net.HttpStatusCode.UnprocessableEntity), true);
            data.Add("ForbiddenException", new ForbiddenException(CreateOctokitResponse(System.Net.HttpStatusCode.Forbidden)), true);
            data.Add("AuthorizationException", (AuthorizationException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AuthorizationException)), true);
            data.Add("NotFoundException", new NotFoundException(CreateOctokitResponse(System.Net.HttpStatusCode.NotFound)), true);
            data.Add("ArgumentException", new ArgumentException("bad arg"), true);
            data.Add("NotSupportedException", new NotSupportedException("unsupported"), true);
            data.Add("JsonException", new System.Text.Json.JsonException("bad json"), true);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(TransientErrorClassificationCases))]
    public void TransientErrorPolicy_IsNonRetriable_ClassifiesRateLimitsAndHttpStatusCodesCorrectly(
        string caseName,
        Exception ex,
        bool expectedNonRetriable)
    {
        Assert.False(string.IsNullOrEmpty(caseName));
        Assert.Equal(expectedNonRetriable, TransientErrorPolicy.IsNonRetriable(ex));
    }

    [Fact]
    public async Task PullRequestPipeline_OctokitSecondaryRateLimitExceededException_RetriesInlineThenThrowsForDispatcher()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var health = new RuntimeHealthState();
        var secondaryEx = (SecondaryRateLimitExceededException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
            typeof(SecondaryRateLimitExceededException));
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(secondaryEx);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, runtimeHealth: health);

        var context = CreateMockContext(gitHub, prNumber: 1);
        await Assert.ThrowsAsync<SecondaryRateLimitExceededException>(() => pipeline.ExecuteAsync(context));

        await gitHub.Received(2).GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>());
        Assert.Contains("Post-lock transient refresh failure", health.GetLastError().LastError);
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
    }

    [Fact]
    public async Task PullRequestPipeline_OctokitApiException429_RetriesInlineThenThrowsForDispatcher()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var gitHub = Substitute.For<IGitHubService>();
        var health = new RuntimeHealthState();
        var api429Ex = new ApiException(CreateOctokitResponse(System.Net.HttpStatusCode.TooManyRequests));
        gitHub.GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>())
            .Throws(api429Ex);

        var mutexEngine = new LabelMutexEngine();
        var pipeline = new PullRequestPipeline(new[] { module }, mutexEngine, gitHub, runtimeHealth: health);

        var context = CreateMockContext(gitHub, prNumber: 1);
        await Assert.ThrowsAsync<ApiException>(() => pipeline.ExecuteAsync(context));

        await gitHub.Received(2).GetPullRequestAsync("owner", "repo", 1, Arg.Any<CancellationToken>());
        Assert.Contains("Post-lock transient refresh failure", health.GetLastError().LastError);
        await module.DidNotReceiveWithAnyArgs().ProcessAsync(default!, default);
    }

    [Theory]
    [InlineData("core")]
    [InlineData("secondary")]
    [InlineData("abuse")]
    [InlineData("http429")]
    public async Task BuildSystemAnalysisModule_SpecRateLimitOrAbuse_PropagatesInsteadOfIsolating(string kind)
    {
        var gitHub = Substitute.For<IGitHubService>();
        var specFile = (PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequestFile));
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.FileName))?.SetValue(specFile, "SPECS/curl/curl.spec");
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.Status))?.SetValue(specFile, "modified");

        gitHub.GetPullRequestFilesAsync("owner", "repo", Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<PullRequestFile> { specFile });

        Exception ex = kind switch
        {
            "core" => (RateLimitExceededException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RateLimitExceededException)),
            "secondary" => (SecondaryRateLimitExceededException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SecondaryRateLimitExceededException)),
            "abuse" => (AbuseException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AbuseException)),
            _ => new ApiException(CreateOctokitResponse(System.Net.HttpStatusCode.TooManyRequests))
        };

        gitHub.GetFileContentAsync("owner", "repo", "SPECS/curl/curl.spec", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => Task.FromException<string>(ex));

        var module = new BuildSystemAnalysisModule();
        var context = CreateMockContext(gitHub, existingLabels: new[] { GitHubLabels.BuildSystemCmake });

        var thrown = await Assert.ThrowsAnyAsync<ApiException>(() => module.ProcessAsync(context, CancellationToken.None));
        Assert.Same(ex, thrown);
        Assert.DoesNotContain(GitHubLabels.Ci, context.LabelsToAdd);
    }

    [Fact]
    public async Task PullRequestContext_RefreshResult_DefaultIsUnknownFailClosed_AndTracksSingleTruthError()
    {
        RefreshResult uninitialized = default;
        Assert.Equal(RefreshOutcome.Unknown, uninitialized.Outcome);
        Assert.False(uninitialized.IsRefreshed);
        Assert.Null(uninitialized.Error);

        var gitHub = Substitute.For<IGitHubService>();
        var transientEx = new HttpRequestException("Upstream 503", null, System.Net.HttpStatusCode.ServiceUnavailable);
        var call = 0;
        gitHub.GetPullRequestAsync("owner", "repo", 42, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                call++;
                return call == 1
                    ? Task.FromException<PullRequest?>(transientEx)
                    : Task.FromResult<PullRequest?>(null);
            });

        var context = CreateMockContext(gitHub, prNumber: 42);
        var first = await context.RefreshAsync();
        Assert.Equal(RefreshOutcome.TransientFailure, first.Outcome);
        Assert.Same(transientEx, context.LastRefreshResult?.Error);
        Assert.Same(transientEx, context.LastRefreshException);

        var second = await context.RefreshAsync();
        Assert.Equal(RefreshOutcome.Gone, second.Outcome);
        Assert.Null(second.Error);
        Assert.Equal(RefreshOutcome.Gone, context.LastRefreshResult?.Outcome);
        Assert.Null(context.LastRefreshException);
    }

    [Fact]
    public void TransientErrorPolicy_Raw403WithRateLimitHeaders_ClassifiesAsTransient_AndPlain403AsNonRetriable()
    {
        var retryAfterHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Retry-After"] = "90"
        };
        var retryAfterResp = Substitute.For<IResponse>();
        retryAfterResp.StatusCode.Returns(System.Net.HttpStatusCode.Forbidden);
        retryAfterResp.Headers.Returns(retryAfterHeaders);
        var rawRetryAfter403 = new ForbiddenException(retryAfterResp);

        Assert.True(TransientErrorPolicy.TryGetRateLimitInfo(rawRetryAfter403, out var retryDelay, out var retryType));
        Assert.Equal("Secondary (Retry-After)", retryType);
        Assert.Equal(TimeSpan.FromSeconds(90), retryDelay);
        Assert.False(TransientErrorPolicy.IsNonRetriable(rawRetryAfter403));

        var resetEpoch = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var exhaustedHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-RateLimit-Remaining"] = "0",
            ["X-RateLimit-Reset"] = resetEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        var exhaustedResp = Substitute.For<IResponse>();
        exhaustedResp.StatusCode.Returns(System.Net.HttpStatusCode.Forbidden);
        exhaustedResp.Headers.Returns(exhaustedHeaders);
        var rawCore403 = new ApiException(exhaustedResp);

        Assert.True(TransientErrorPolicy.TryGetRateLimitInfo(rawCore403, out var coreDelay, out var coreType));
        Assert.Equal("Core (Header)", coreType);
        Assert.NotNull(coreDelay);
        Assert.True(coreDelay!.Value > TimeSpan.FromMinutes(3) && coreDelay.Value <= TimeSpan.FromMinutes(5));
        Assert.False(TransientErrorPolicy.IsNonRetriable(rawCore403));

        // Plain 403 without rate-limit headers stays non-retriable
        var plainResp = Substitute.For<IResponse>();
        plainResp.StatusCode.Returns(System.Net.HttpStatusCode.Forbidden);
        plainResp.Headers.Returns(new Dictionary<string, string>());
        var plain403 = new ForbiddenException(plainResp);
        Assert.False(TransientErrorPolicy.TryGetRateLimitInfo(plain403, out _, out _));
        Assert.True(TransientErrorPolicy.IsNonRetriable(plain403));
    }

    [Fact]
    public void TransientErrorPolicy_TryGetRateLimitInfo_UnwrapsNestedInnerExceptions()
    {
        var resetEpoch = DateTimeOffset.UtcNow.AddMinutes(45).ToUnixTimeSeconds();
        var apiInfo = new ApiInfo(
            new Dictionary<string, Uri>(),
            Array.Empty<string>(),
            Array.Empty<string>(),
            "etag",
            new RateLimit(5000, 0, resetEpoch),
            TimeSpan.Zero);
        var coreResp = Substitute.For<IResponse>();
        coreResp.StatusCode.Returns(System.Net.HttpStatusCode.Forbidden);
        coreResp.ApiInfo.Returns(apiInfo);
        var wrappedCore = new InvalidOperationException(
            "wrapped comment failure",
            new RateLimitExceededException(coreResp));

        Assert.True(TransientErrorPolicy.TryGetRateLimitInfo(wrappedCore, out var coreDelay, out var coreType));
        Assert.Equal("Core", coreType);
        Assert.NotNull(coreDelay);
        Assert.True(coreDelay!.Value > TimeSpan.FromMinutes(40) && coreDelay.Value <= TimeSpan.FromMinutes(45));
        Assert.False(TransientErrorPolicy.IsNonRetriable(wrappedCore));

        var retryAfterResp = Substitute.For<IResponse>();
        retryAfterResp.StatusCode.Returns(System.Net.HttpStatusCode.Forbidden);
        retryAfterResp.Headers.Returns(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Retry-After"] = "90"
        });
        var doubleWrappedRetryAfter = new InvalidOperationException(
            "outer",
            new Exception("middle", new ForbiddenException(retryAfterResp)));

        Assert.True(TransientErrorPolicy.TryGetRateLimitInfo(doubleWrappedRetryAfter, out var retryDelay, out var retryType));
        Assert.Equal("Secondary (Retry-After)", retryType);
        Assert.Equal(TimeSpan.FromSeconds(90), retryDelay);
        Assert.False(TransientErrorPolicy.IsNonRetriable(doubleWrappedRetryAfter));

        // Depth beyond cap (depth > 8) stops unwrapping cleanly
        Exception deepWrapped = (SecondaryRateLimitExceededException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
            typeof(SecondaryRateLimitExceededException));
        for (int i = 0; i < 9; i++)
        {
            deepWrapped = new InvalidOperationException($"layer-{i}", deepWrapped);
        }

        Assert.False(TransientErrorPolicy.TryGetRateLimitInfo(deepWrapped, out _, out _));
    }

    [Fact]
    public void TransientErrorPolicy_IsNonRetriable_UnwrapsAggregateExceptionCorrectly()
    {
        var notFound = new NotFoundException(CreateOctokitResponse(System.Net.HttpStatusCode.NotFound));
        var forbidden = new ForbiddenException(CreateOctokitResponse(System.Net.HttpStatusCode.Forbidden));
        var badArg = new ArgumentException("bad arg");
        var transient503 = new HttpRequestException("upstream 503", null, System.Net.HttpStatusCode.ServiceUnavailable);
        var secondaryRateLimit = (SecondaryRateLimitExceededException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
            typeof(SecondaryRateLimitExceededException));

        var allNonRetriable = new AggregateException(notFound, badArg);
        Assert.True(TransientErrorPolicy.IsNonRetriable(allNonRetriable));

        var nestedAllNonRetriable = new AggregateException(new AggregateException(notFound), forbidden);
        Assert.True(TransientErrorPolicy.IsNonRetriable(nestedAllNonRetriable));

        var mixedTransient = new AggregateException(notFound, transient503);
        Assert.False(TransientErrorPolicy.IsNonRetriable(mixedTransient));

        var mixedRateLimit = new AggregateException(notFound, secondaryRateLimit);
        Assert.False(TransientErrorPolicy.IsNonRetriable(mixedRateLimit));

        var emptyAggregate = new AggregateException();
        Assert.False(TransientErrorPolicy.IsNonRetriable(emptyAggregate));
    }

    [Fact]
    public void ShinyNewPrModule_TerminalPr_ShouldProcess_ReturnsFalse()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new ShinyNewPrModule();
        var mergedOpened = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 88,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: true,
            title: "Merged PR",
            body: null,
            senderLogin: "author",
            authorLogin: "author",
            action: "opened",
            existingLabels: Array.Empty<string>(),
            prAction: WebhookPullRequestAction.Opened);

        Assert.True(mergedOpened.IsTerminal);
        Assert.False(module.ShouldProcess(mergedOpened));
    }

    [Fact]
    public async Task ShinyNewPrModule_TerminalPr_Process_DoesNotAddNewLabel()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new ShinyNewPrModule();
        var mergedOpened = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 88,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: true,
            title: "Merged PR",
            body: null,
            senderLogin: "author",
            authorLogin: "author",
            action: "opened",
            existingLabels: Array.Empty<string>(),
            prAction: WebhookPullRequestAction.Opened);

        await module.ProcessAsync(mergedOpened, CancellationToken.None);

        Assert.DoesNotContain(GitHubLabels.StatusNew, mergedOpened.LabelsToAdd);
        Assert.Empty(mergedOpened.LabelsToAdd);
    }

    [Fact]
    public void ShinyNewPrModule_WorkflowCompleteLabel_ShouldProcess_ReturnsFalseForOpened()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new ShinyNewPrModule();
        var completeOpened = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 89,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: false,
            title: "Completed PR",
            body: null,
            senderLogin: "author",
            authorLogin: "author",
            action: "opened",
            existingLabels: new[] { GitHubLabels.WorkflowComplete },
            prAction: WebhookPullRequestAction.Opened);

        Assert.True(completeOpened.IsTerminal);
        Assert.False(module.ShouldProcess(completeOpened));
    }

    [Fact]
    public async Task ShinyNewPrModule_TerminalPr_WithHumanComment_RemovesStatusNew()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new ShinyNewPrModule();
        var mergedComment = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.IssueComment,
            owner: "owner",
            repo: "repo",
            prNumber: 90,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: true,
            title: "Merged PR",
            body: null,
            senderLogin: "reviewer",
            authorLogin: "author",
            action: "created",
            existingLabels: new[] { GitHubLabels.StatusNew },
            commentAction: WebhookIssueCommentAction.Created);

        Assert.True(mergedComment.IsTerminal);
        Assert.True(module.ShouldProcess(mergedComment));

        await module.ProcessAsync(mergedComment, CancellationToken.None);

        Assert.Contains(GitHubLabels.StatusNew, mergedComment.LabelsToRemove);
        Assert.DoesNotContain(GitHubLabels.StatusNew, mergedComment.LabelsToAdd);
    }

    [Fact]
    public async Task WebhookDispatcher_DelayedOpenedOnClosedPr_DoesNotAddStatusNew()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var closedPr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Draft))?.SetValue(closedPr, false);
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(closedPr, new StringEnum<ItemState>(ItemState.Closed));
        typeof(PullRequest).GetProperty(nameof(PullRequest.MergedAt))?.SetValue(closedPr, (DateTimeOffset?)null);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(closedPr, Array.Empty<Octokit.Label>());

        var fetchCalls = 0;
        gitHub.GetPullRequestAsync("owner", "repo", 91, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref fetchCalls) <= 2)
                {
                    return Task.FromException<PullRequest?>(
                        new HttpRequestException("transient refresh failure", null, System.Net.HttpStatusCode.ServiceUnavailable));
                }

                return Task.FromResult<PullRequest?>(closedPr);
            });

        var pipeline = new PullRequestPipeline(
            new IPullRequestModule[] { new WorkflowStateModule(), new ShinyNewPrModule() },
            new LabelMutexEngine(),
            gitHub);

        using var dispatcher = new WebhookDispatcher(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WebhookDispatcher>.Instance,
            retryDelaySelector: _ => TimeSpan.Zero);
        await dispatcher.StartAsync(CancellationToken.None);

        var attempts = 0;
        var workCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(dispatcher.TryEnqueue(
            "del-late-opened-closed",
            "pull_request:opened",
            async ct =>
            {
                Interlocked.Increment(ref attempts);
                var ctx = CreateMockContext(
                    gitHub,
                    prNumber: 91,
                    action: nameof(WebhookPullRequestAction.Opened),
                    prAction: WebhookPullRequestAction.Opened,
                    mockRefresh: false);
                await pipeline.ExecuteAsync(ctx, ct);
                workCompleted.TrySetResult();
            }));

        await workCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);

        Assert.Equal(2, attempts);
        await gitHub.DidNotReceive().AddLabelsAsync(
            "owner",
            "repo",
            91,
            Arg.Is<string[]>(labels => labels.Contains(GitHubLabels.StatusNew)),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("[WIP] add patch", true)]
    [InlineData("(wip) add patch", true)]
    [InlineData("WIP: add patch", true)]
    [InlineData("WIP-fix build", true)]
    [InlineData("WIP：修复构建", true)]
    [InlineData("feat: add wip flag", false)]
    [InlineData("SWIPE optimization", false)]
    public async Task WorkflowStateModule_UsesSharedWipTokenMatching(string title, bool expectedInDev)
    {
        var gitHub = Substitute.For<IGitHubService>();
        var module = new WorkflowStateModule();
        var ctx = new PullRequestContext(
            gitHubService: gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "owner",
            repo: "repo",
            prNumber: 92,
            headSha: "sha",
            baseBranch: "main",
            isDraft: false,
            isMerged: null,
            title: title,
            body: null,
            senderLogin: "author",
            authorLogin: "author",
            action: "opened",
            existingLabels: Array.Empty<string>(),
            prAction: WebhookPullRequestAction.Opened);

        await module.ProcessAsync(ctx, CancellationToken.None);

        if (expectedInDev)
        {
            Assert.Contains(GitHubLabels.WorkflowInDev, ctx.LabelsToAdd);
            Assert.DoesNotContain(GitHubLabels.WorkflowReadyForReview, ctx.LabelsToAdd);
        }
        else
        {
            Assert.Contains(GitHubLabels.WorkflowReadyForReview, ctx.LabelsToAdd);
            Assert.DoesNotContain(GitHubLabels.WorkflowInDev, ctx.LabelsToAdd);
        }
    }

    [Fact]
    public async Task PullRequestPipeline_ConsolidatedCommentIdempotencyMarker_PreventsDuplicateOnReplay()
    {
        var gitHub = Substitute.For<IGitHubService>();

        var createdBodies = new List<string>();
        gitHub.CreateCommentAsync("owner", "repo", 501, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                createdBodies.Add(ci.ArgAt<string>(3));
                return Task.CompletedTask;
            });

        gitHub.GetIssueCommentsAsync("owner", "repo", 501, Arg.Any<CancellationToken>())
            .Returns(_ => createdBodies.Select((b, idx) =>
            {
                var c = (IssueComment)RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
                typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(c, 100L + idx);
                typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(c, b);
                var u = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
                typeof(User).GetProperty(nameof(User.Login))?.SetValue(u, "abaci-bot[bot]");
                typeof(User).GetProperty(nameof(User.Type))?.SetValue(u, AccountType.Bot);
                typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(c, u);
                return c;
            }).ToList());

        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(50);
        module.ModuleName.Returns("DummyCommentModule");
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                ci.ArgAt<PullRequestContext>(0).AddPendingComment("### Test Section\n- Finding X");
                return Task.CompletedTask;
            });

        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var pipeline = new PullRequestPipeline(new[] { module }, new LabelMutexEngine(), gitHub, botIdentity: botIdentity);

        var ctx1 = CreateMockContext(gitHub, prNumber: 501, headSha: "sha-idempotent-1", mockRefresh: true);
        await pipeline.ExecuteAsync(ctx1, CancellationToken.None);
        Assert.Single(createdBodies);
        var expectedMarker = PullRequestPipeline.BuildConsolidatedCommentMarker(
            "sha-idempotent-1",
            string.Empty,
            PullRequestEventType.PullRequest,
            new[] { new abaci_bot.Contexts.PendingCommentSection("### Test Section\n- Finding X", false) });
        Assert.Contains(expectedMarker, createdBodies[0], StringComparison.Ordinal);

        // Durable inbox replay for exact same head SHA skips CreateCommentAsync completely.
        var ctx2 = CreateMockContext(gitHub, prNumber: 501, headSha: "sha-idempotent-1", mockRefresh: true);
        await pipeline.ExecuteAsync(ctx2, CancellationToken.None);
        Assert.Single(createdBodies);
        await gitHub.DidNotReceive().UpdateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PullRequestPipeline_WhenCommentHttpTimeoutOccurs_SavesCarryoverAndSkipsIssueCommentReplay()
    {
        var gitHub = Substitute.For<IGitHubService>();
        gitHub.GetIssueCommentsAsync("owner", "repo", 502, Arg.Any<CancellationToken>()).Returns(Array.Empty<IssueComment>());

        var attempts = 0;
        var createdBodies = new List<string>();
        gitHub.CreateCommentAsync("owner", "repo", 502, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                if (Interlocked.Increment(ref attempts) <= 2)
                {
                    // Simulate HttpClient timeout (TaskCanceledException while outer token is NOT cancelled).
                    throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.");
                }

                createdBodies.Add(ci.ArgAt<string>(3));
                return Task.CompletedTask;
            });

        var postOnFirstOnly = true;
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(50);
        module.ModuleName.Returns("DummyCommentModule");
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                if (postOnFirstOnly)
                {
                    ci.ArgAt<PullRequestContext>(0).AddPendingComment("### Timeout Carryover\n- Important Notice");
                }
                return Task.CompletedTask;
            });

        var pipeline = new PullRequestPipeline(
            new[] { module },
            new LabelMutexEngine(),
            gitHub,
            commentRetryDelayAsync: (_, _) => Task.CompletedTask);

        // 1. Initial run times out on CreateCommentAsync -> must surface transient exception & save carryover.
        var ctx1 = CreateMockContext(gitHub, prNumber: 502, headSha: "sha-timeout-1", mockRefresh: true);
        var transientEx = await Assert.ThrowsAnyAsync<Exception>(() => pipeline.ExecuteAsync(ctx1, CancellationToken.None));
        Assert.IsType<TaskCanceledException>(transientEx.InnerException);

        postOnFirstOnly = false;

        // 2. Unrelated IssueComment event on same SHA must NOT replay PR carryover prematurely.
        var commentCtx = CreateMockContext(gitHub, prNumber: 502, headSha: "sha-timeout-1", eventType: PullRequestEventType.IssueComment, mockRefresh: true);
        await pipeline.ExecuteAsync(commentCtx, CancellationToken.None);
        Assert.Empty(createdBodies);

        // 3. Retry PR event flushes saved carryover cleanly.
        var ctx3 = CreateMockContext(gitHub, prNumber: 502, headSha: "sha-timeout-1", mockRefresh: true);
        await pipeline.ExecuteAsync(ctx3, CancellationToken.None);
        var flushed = Assert.Single(createdBodies);
        Assert.Contains("Important Notice", flushed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RebuildImpactModule_WhenWorkflowBlockedLabelMissingButGateMarkerPresent_SuppressesDuplicateComment()
    {
        var gitHub = Substitute.For<IGitHubService>();

        var existingGateComment = (IssueComment)RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(existingGateComment, 777L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            existingGateComment,
            $"Hold guidance\n\n{GovernanceCommentFormatter.RebuildGateCommentMarker}");
        var botUser = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(botUser, "abaci-bot[bot]");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(botUser, AccountType.Bot);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(existingGateComment, botUser);
        gitHub.GetIssueCommentsAsync("owner", "repo", 503, Arg.Any<CancellationToken>())
            .Returns(new[] { existingGateComment });

        var depService = Substitute.For<IRpmDependencyService>();
        depService.IsMetadataLoaded.Returns(true);
        depService.GetAffectedPackages("core")
            .Returns(Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet());
        depService.MapAffectedCountToRebuildLabel(1200)
            .Returns(GitHubLabels.Rebuild1001To2500);

        var orchestrator = Substitute.For<IRebuildVerificationOrchestrator>();
        orchestrator.RequestVerificationAsync(Arg.Any<RebuildVerificationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RebuildVerificationResult(
                RebuildVerificationState.ManualVerificationRequired,
                AdvisoryComment: "### Rebuild Impact Hold\nPlease hold",
                TrackingUrl: null));

        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var module = new RebuildImpactModule(
            depService,
            Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { Enabled = true, BlockThreshold = 1001 }),
            verificationOrchestrator: orchestrator,
            botIdentity: botIdentity);

        var file = (PullRequestFile)RuntimeHelpers.GetUninitializedObject(typeof(PullRequestFile));
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.FileName))?.SetValue(file, "SPECS/core/core.spec");
        gitHub.GetPullRequestFilesAsync("owner", "repo", 503, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<IReadOnlyList<PullRequestFile>>(new[] { file }));

        // Note: existingLabels intentionally omits Workflow: Blocked to verify marker-based suppression does not depend on the label.
        var ctx = CreateMockContext(
            gitHub,
            prNumber: 503,
            existingLabels: Array.Empty<string>(),
            mockRefresh: false);

        await module.ProcessAsync(ctx, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowBlocked, ctx.LabelsToAdd);
        Assert.Empty(ctx.PendingComments);
    }

    [Fact]
    public async Task ConversationGuardService_LockCommandRetry_ReusesExistingAnnouncementCommentByMarker()
    {
        var gitHub = Substitute.For<IGitHubService>();
        var perms = Substitute.For<IRepositoryPermissionService>();
        perms.GetUserPermissionAsync("owner", "repo", "maintainer", Arg.Any<CancellationToken>())
            .Returns(RepositoryAccessLevel.Maintain);
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot[bot]");

        gitHub.IsIssueLockedAsync("owner", "repo", 504, Arg.Any<CancellationToken>()).Returns(false);

        var createdAnnouncements = new List<(long Id, string Body)>();
        gitHub.CreateCommentAsync("owner", "repo", 504, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                createdAnnouncements.Add((888L + createdAnnouncements.Count, ci.ArgAt<string>(3)));
                return Task.CompletedTask;
            });

        gitHub.GetIssueCommentsAsync("owner", "repo", 504, Arg.Any<CancellationToken>())
            .Returns(_ => createdAnnouncements.Select(entry =>
            {
                var c = (IssueComment)RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
                typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(c, entry.Id);
                typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(c, entry.Body);
                var u = (User)RuntimeHelpers.GetUninitializedObject(typeof(User));
                typeof(User).GetProperty(nameof(User.Login))?.SetValue(u, "abaci-bot[bot]");
                typeof(User).GetProperty(nameof(User.Type))?.SetValue(u, AccountType.Bot);
                typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(c, u);
                return c;
            }).ToList());

        var lockCalls = 0;
        gitHub.LockIssueAsync("owner", "repo", 504, LockReason.TooHeated, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                if (Interlocked.Increment(ref lockCalls) == 1)
                {
                    throw new HttpRequestException("transient lock error");
                }
                return Task.CompletedTask;
            });

        var guard = new ConversationGuardService(
            gitHub,
            perms,
            Microsoft.Extensions.Options.Options.Create(new ConversationGuardOptions
            {
                Enabled = true,
                DryRun = false,
                RepositoryAllowList = new List<string> { "owner/repo" }
            }),
            botIdentity: botIdentity);

        var triggerComment = (Octokit.Webhooks.Models.IssueComment)RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Webhooks.Models.IssueComment));
        typeof(Octokit.Webhooks.Models.IssueComment).GetProperty(nameof(Octokit.Webhooks.Models.IssueComment.Id))?.SetValue(triggerComment, 99123L);
        var commentEvent = (WebhookIssueCommentCreatedEvent)RuntimeHelpers.GetUninitializedObject(typeof(WebhookIssueCommentCreatedEvent));
        typeof(WebhookIssueCommentCreatedEvent).GetProperty(nameof(WebhookIssueCommentCreatedEvent.Comment))?.SetValue(commentEvent, triggerComment);

        var ctx1 = new PullRequestContext(
            gitHub, "captains", null, PullRequestEventType.IssueComment, "owner", "repo", 504,
            "sha", "main", false, false, "title", null, "maintainer", "author", "created",
            Array.Empty<string>(), commentEvent: commentEvent);

        await guard.HandleCommandAsync(ctx1, "@abaci-bot lock", "maintainer", CancellationToken.None);
        var lockAnnouncementsAfterAttempt1 = createdAnnouncements.Count(c => c.Body.Contains("abaci-bot:guard-lock:", StringComparison.Ordinal));
        var countAfterAttempt1 = createdAnnouncements.Count;
        Assert.Equal(1, lockAnnouncementsAfterAttempt1);

        // Retry of the exact same command delivery must reuse the existing lock announcement rather than creating a second one.
        var ctx2 = new PullRequestContext(
            gitHub, "captains", null, PullRequestEventType.IssueComment, "owner", "repo", 504,
            "sha", "main", false, false, "title", null, "maintainer", "author", "created",
            Array.Empty<string>(), commentEvent: commentEvent);
        await guard.HandleCommandAsync(ctx2, "@abaci-bot lock", "maintainer", CancellationToken.None);

        Assert.Equal(countAfterAttempt1, createdAnnouncements.Count);
        Assert.Equal(1, createdAnnouncements.Count(c => c.Body.Contains("abaci-bot:guard-lock:", StringComparison.Ordinal)));
        Assert.Equal(2, lockCalls);
    }

    #endregion

    #endregion

    #endregion
}
