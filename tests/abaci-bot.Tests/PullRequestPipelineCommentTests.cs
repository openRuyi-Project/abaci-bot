using System.Net;
using abaci_bot.Contexts;
using abaci_bot.Modules;
using abaci_bot.Pipelines;
using abaci_bot.Services;
using NSubstitute;
using Octokit;
using Octokit.Webhooks.Events.PullRequest;
using Xunit;

namespace abaci_bot.Tests;

public class PullRequestPipelineCommentTests
{
    private readonly IGitHubService _gitHub = Substitute.For<IGitHubService>();
    private readonly LabelMutexEngine _mutexEngine = new();

    private PullRequestContext CreateContext(string headSha = "head123")
    {
        var pr = new PullRequest();
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(pr, Array.Empty<Label>());
        _gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(pr);

        return new PullRequestContext(
            gitHubService: _gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "openRuyi-Project",
            repo: "openRuyi",
            prNumber: 77,
            headSha: headSha,
            baseBranch: "main",
            isDraft: false,
            isMerged: null,
            title: "Test PR",
            body: "PR body",
            senderLogin: "contributor",
            authorLogin: "contributor",
            action: "opened",
            existingLabels: Array.Empty<string>(),
            prAction: PullRequestAction.Opened);
    }

    private class TestCommentModule : IPullRequestModule
    {
        private readonly string _comment;

        public TestCommentModule(string comment, int priority)
        {
            _comment = comment;
            Priority = priority;
            ModuleName = $"TestModule_{priority}";
        }

        public string ModuleName { get; }
        public int Priority { get; }
        public bool ShouldProcess(PullRequestContext context) => true;

        public Task ProcessAsync(PullRequestContext context, CancellationToken cancellationToken)
        {
            context.AddPendingComment(_comment);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ExecuteAsync_ConsolidatesMultipleModuleComments_IntoSingleGitHubComment()
    {
        var module1 = new TestCommentModule("#### Module 1 Warning: Check SPDX", 10);
        var module2 = new TestCommentModule("#### Module 2 Notice: CVE detected", 20);

        var pipeline = new PullRequestPipeline(new[] { module1, module2 }, _mutexEngine, _gitHub);
        var context = CreateContext();

        await pipeline.ExecuteAsync(context, CancellationToken.None);

        await _gitHub.Received(1).CreateCommentAsync(
            "openRuyi-Project",
            "openRuyi",
            77,
            Arg.Is<string>(c =>
                c.Contains("abaci-bot Review Notes") &&
                c.Contains("Module 1 Warning") &&
                c.Contains("Module 2 Notice")),
            Arg.Any<CancellationToken>());

        Assert.Empty(context.PendingComments);
    }

    [Fact]
    public async Task ExecuteAsync_NoPendingComments_DoesNotCallCreateComment()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub);
        var context = CreateContext();

        await pipeline.ExecuteAsync(context, CancellationToken.None);

        await _gitHub.DidNotReceive().CreateCommentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_NonRetriableCommentApiThrows_DoesNotCrashPipeline()
    {
        var module = new TestCommentModule("Some warning", 10);
        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub);
        var context = CreateContext();

        var forbiddenResp = Substitute.For<IResponse>();
        forbiddenResp.StatusCode.Returns(HttpStatusCode.Forbidden);
        _gitHub.CreateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new ForbiddenException(forbiddenResp));

        // Non-retriable comment failure records health and completes without crashing pipeline
        await pipeline.ExecuteAsync(context, CancellationToken.None);
    }

    [Fact]
    public async Task ExecuteAsync_EditedEventWithNoLabelDiffAndNoStateTransition_PerformsZeroWrites()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(callInfo =>
            {
                var ctx = callInfo.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.Rebuild1001To2500);
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowBlocked);
            });

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub);

        var pr = new PullRequest();
        var label1 = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(label1, GitHubLabels.Rebuild1001To2500);
        var label2 = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(label2, GitHubLabels.WorkflowBlocked);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(pr, new[] { label1, label2 });

        _gitHub.GetPullRequestAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(pr);

        var context = new PullRequestContext(
            gitHubService: _gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "openRuyi-Project",
            repo: "openRuyi",
            prNumber: 77,
            headSha: "head123",
            baseBranch: "main",
            isDraft: false,
            isMerged: null,
            title: "Test PR edited title",
            body: "PR body",
            senderLogin: "contributor",
            authorLogin: "contributor",
            action: "edited",
            existingLabels: new[] { GitHubLabels.Rebuild1001To2500, GitHubLabels.WorkflowBlocked },
            prAction: PullRequestAction.Edited);

        await pipeline.ExecuteAsync(context, CancellationToken.None);

        await _gitHub.DidNotReceive().AddLabelsAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string[]>(), Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().RemoveLabelAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().CreateCommentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_WithTargetMilestone_CallsSetIssueMilestoneAsync()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(callInfo =>
            {
                var ctx = callInfo.Arg<PullRequestContext>();
                ctx.TargetMilestone = 42;
            });

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub);
        var context = CreateContext();

        await pipeline.ExecuteAsync(context, CancellationToken.None);

        await _gitHub.Received(1).SetIssueMilestoneAsync("openRuyi-Project", "openRuyi", 77, 42, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_TargetMilestoneThrowsException_CatchesGracefullyWithoutRollingBack()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(callInfo =>
            {
                var ctx = callInfo.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowComplete);
                ctx.TargetMilestone = 42;
                ctx.AddPendingComment("#### After milestone error");
                ctx.PendingNotices.Add(new NoticeIntent(GovernanceCommentFormatter.WipDraftTipMarker, "Notice after milestone error"));
            });

        _gitHub.SetIssueMilestoneAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("Milestone API failure"));

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub);
        var context = CreateContext();

        var execTask = pipeline.ExecuteAsync(context, CancellationToken.None);
        var completed = await Task.WhenAny(execTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(execTask, completed);
        var ex = await Record.ExceptionAsync(() => execTask);
        Assert.Null(ex);
        await _gitHub.Received(1).AddLabelsAsync(
            "openRuyi-Project",
            "openRuyi",
            77,
            Arg.Is<string[]>(labels => labels.Contains(GitHubLabels.WorkflowComplete)),
            Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().RemoveLabelAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), GitHubLabels.WorkflowComplete, Arg.Any<CancellationToken>());
        await _gitHub.Received(2).CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_TargetMilestoneCancelled_RethrowsOperationCanceledException()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(callInfo =>
            {
                var ctx = callInfo.Arg<PullRequestContext>();
                ctx.TargetMilestone = 42;
                ctx.AddPendingComment("#### Deferred on cancel");
                ctx.PendingNotices.Add(new NoticeIntent(GovernanceCommentFormatter.WipDraftTipMarker, "Deferred notice on cancel"));
            });

        using var cts = new CancellationTokenSource();
        _gitHub.SetIssueMilestoneAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub);
        var context = CreateContext();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ExecuteAsync(context, cts.Token));
        await _gitHub.DidNotReceive().CreateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_TargetMilestoneHttpTimeout_LogsWarningAndStillDeliversCommentsAndNotices()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(callInfo =>
            {
                var ctx = callInfo.Arg<PullRequestContext>();
                ctx.TargetMilestone = 42;
                ctx.AddPendingComment("#### Delivered after milestone HTTP timeout");
                ctx.PendingNotices.Add(new NoticeIntent(GovernanceCommentFormatter.WipDraftTipMarker, "Notice after milestone HTTP timeout"));
            });

        var milestoneTokenCanBeCanceled = false;
        _gitHub.SetIssueMilestoneAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns<Task>(ci =>
            {
                milestoneTokenCanBeCanceled = ci.Arg<CancellationToken>().CanBeCanceled;
                throw new TaskCanceledException("Simulated HttpClient timeout");
            });

        var health = new RuntimeHealthState();
        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub, runtimeHealth: health);
        var context = CreateContext();

        var execTask = pipeline.ExecuteAsync(context, CancellationToken.None);
        var completed = await Task.WhenAny(execTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(execTask, completed);
        var ex = await Record.ExceptionAsync(() => execTask);
        Assert.Null(ex);
        Assert.True(milestoneTokenCanBeCanceled);
        await _gitHub.Received(2).CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Contains("Milestone assignment failure", health.GetLastError().LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_TargetMilestoneCancelledAfterLabelWrite_DoesNotTriggerLabelRecovery()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(callInfo =>
            {
                var ctx = callInfo.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowComplete);
                ctx.TargetMilestone = 42;
                ctx.AddPendingComment("#### Deferred after cancelled milestone");
            });

        using var cts = new CancellationTokenSource();
        _gitHub.SetIssueMilestoneAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub);
        var context = CreateContext();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ExecuteAsync(context, cts.Token));

        await _gitHub.Received(1).AddLabelsAsync(
            "openRuyi-Project", "openRuyi", 77, Arg.Any<string[]>(), Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().CreateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_CommentTransientFailureAfterLabelWrite_DoesNotTriggerLabelRecovery()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(callInfo =>
            {
                var ctx = callInfo.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowComplete);
                ctx.TargetMilestone = 88;
                ctx.AddPendingComment("#### Transient failure after label write");
            });

        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable));

        var pipeline = new PullRequestPipeline(
            new[] { module },
            _mutexEngine,
            _gitHub,
            commentRetryDelayAsync: (_, _) => Task.CompletedTask);
        var context = CreateContext();

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => pipeline.ExecuteAsync(context, CancellationToken.None));
        Assert.Equal("CommentPostingTransientException", thrown.GetType().Name);

        await _gitHub.Received(1).AddLabelsAsync(
            "openRuyi-Project", "openRuyi", 77, Arg.Any<string[]>(), Arg.Any<CancellationToken>());
        await _gitHub.Received(1).SetIssueMilestoneAsync("openRuyi-Project", "openRuyi", 77, 88, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_TargetMilestoneHangsPastTimeout_TimesOutRecordsHealthAndDeliversCommentsAndNotices()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(callInfo =>
            {
                var ctx = callInfo.Arg<PullRequestContext>();
                ctx.TargetMilestone = 42;
                ctx.AddPendingComment("#### Comment after milestone timeout");
                ctx.PendingNotices.Add(new NoticeIntent(GovernanceCommentFormatter.WipDraftTipMarker, "Notice after milestone timeout"));
            });

        _gitHub.SetIssueMilestoneAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int?>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                var milestoneCt = ci.Arg<CancellationToken>();
                Assert.True(milestoneCt.CanBeCanceled);
                await Task.Delay(Timeout.Infinite, milestoneCt);
            });

        var postedBodies = new List<string>();
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                postedBodies.Add(ci.ArgAt<string>(3));
                return Task.FromResult(new IssueComment());
            });

        var health = new RuntimeHealthState();
        var pipeline = new PullRequestPipeline(
            new[] { module },
            _mutexEngine,
            _gitHub,
            runtimeHealth: health,
            milestoneTimeout: TimeSpan.FromMilliseconds(50));
        var context = CreateContext();

        var execTask = pipeline.ExecuteAsync(context, CancellationToken.None);
        var completed = await Task.WhenAny(execTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(execTask, completed);
        var ex = await Record.ExceptionAsync(() => execTask);
        Assert.Null(ex);
        await _gitHub.Received(1).SetIssueMilestoneAsync("openRuyi-Project", "openRuyi", 77, 42, Arg.Any<CancellationToken>());
        Assert.Equal(2, postedBodies.Count);
        Assert.Contains(postedBodies, b => b.Contains("Comment after milestone timeout", StringComparison.Ordinal));
        Assert.Contains(postedBodies, b => b.Contains("Notice after milestone timeout", StringComparison.Ordinal));
        Assert.Contains("Milestone assignment failure", health.GetLastError().LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_CommentCancelledAfterLabelWrite_DoesNotTriggerLabelRecovery()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(callInfo =>
            {
                var ctx = callInfo.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowComplete);
                ctx.TargetMilestone = 88;
                ctx.AddPendingComment("#### Cancelled during comment flush");
                ctx.PendingNotices.Add(new NoticeIntent(GovernanceCommentFormatter.WipDraftTipMarker, "Should not run after comment cancel"));
            });

        using var cts = new CancellationTokenSource();
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub);
        var context = CreateContext();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ExecuteAsync(context, cts.Token));

        await _gitHub.Received(1).AddLabelsAsync(
            "openRuyi-Project", "openRuyi", 77, Arg.Any<string[]>(), Arg.Any<CancellationToken>());
        await _gitHub.Received(1).GetPullRequestAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>());
        await _gitHub.Received(1).SetIssueMilestoneAsync("openRuyi-Project", "openRuyi", 77, 88, Arg.Any<CancellationToken>());
        await _gitHub.Received(1).CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void AddPendingComment_BodyContainingRebuildGateMarker_IsNormalizedToRebuildGate()
    {
        var ctx = CreateContext();

        ctx.AddPendingComment($"gate body\n\n{GovernanceCommentFormatter.RebuildGateCommentMarker}");
        ctx.AddPendingComment("plain body");
        ctx.AddPendingComment("explicit", isRebuildGate: true);

        Assert.True(ctx.PendingComments[0].IsRebuildGate);
        Assert.False(ctx.PendingComments[1].IsRebuildGate);
        Assert.True(ctx.PendingComments[2].IsRebuildGate);
    }

    [Fact]
    public async Task ExecuteAsync_NoticeCommentListFetchFails_AttemptsRemoteFetchOnlyOncePerFlush()
    {
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<IssueComment>>>(_ => throw new InvalidOperationException("list failed"));

        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.PendingNotices.Add(new NoticeIntent("<!-- abaci-bot:notice-a -->", "Notice A\n\n<!-- abaci-bot:notice-a -->"));
                ctx.PendingNotices.Add(new NoticeIntent("<!-- abaci-bot:notice-b -->", "Notice B\n\n<!-- abaci-bot:notice-b -->"));
            });

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub, botIdentity: botIdentity);
        var context = CreateContext();

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() =>
            pipeline.ExecuteAsync(context, CancellationToken.None));
        Assert.Equal("CommentPostingTransientException", thrown.GetType().Name);

        await _gitHub.Received(1).GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().CreateCommentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_NoticeCommentListNonRetriableFailure_SkipsSubsequentNoticesWithoutCreating()
    {
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var forbiddenResp = Substitute.For<IResponse>();
        forbiddenResp.StatusCode.Returns(HttpStatusCode.Forbidden);
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<IssueComment>>>(_ => throw new ForbiddenException(forbiddenResp));

        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.PendingNotices.Add(new NoticeIntent("<!-- abaci-bot:notice-a -->", "Notice A\n\n<!-- abaci-bot:notice-a -->"));
                ctx.PendingNotices.Add(new NoticeIntent("<!-- abaci-bot:notice-b -->", "Notice B\n\n<!-- abaci-bot:notice-b -->"));
            });

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub, botIdentity: botIdentity);
        var context = CreateContext();

        await pipeline.ExecuteAsync(context, CancellationToken.None);

        await _gitHub.Received(1).GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().CreateCommentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_NonGateCommentCreateFailsOnceThenSucceeds_RetriesInline()
    {
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowBlocked);
                ctx.AddPendingComment("> [!TIP]\n> SPDX notice", includeGeneralDocs: true);
            });

        var commentAttempts = 0;
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                commentAttempts++;
                if (commentAttempts == 1)
                {
                    return Task.FromException(new HttpRequestException("transient 502", null, HttpStatusCode.BadGateway));
                }
                return Task.CompletedTask;
            });

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub, commentRetryDelayAsync: (_, _) => Task.CompletedTask);
        var context = CreateContext();

        await pipeline.ExecuteAsync(context, CancellationToken.None);

        Assert.Equal(2, commentAttempts);
        await _gitHub.DidNotReceive().RemoveLabelAsync(
            "openRuyi-Project", "openRuyi", 77, GitHubLabels.WorkflowBlocked, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_RebuildGateCommentTransient503_RetainsWorkflowBlocked_SingleAttempt_RecordsHealthAndRethrows()
    {
        var health = new RuntimeHealthState();
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowBlocked);
                ctx.AddPendingComment($"> [!IMPORTANT]\n> Hold\n{GovernanceCommentFormatter.RebuildGateCommentMarker}", includeGeneralDocs: true, isRebuildGate: true);
            });

        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ =>
                Task.FromException(new HttpRequestException("persistent 503", null, HttpStatusCode.ServiceUnavailable)));

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub, runtimeHealth: health);
        var context = CreateContext();

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => pipeline.ExecuteAsync(context, CancellationToken.None));
        Assert.IsType<HttpRequestException>(ex.InnerException);

        // Rebuild-gate comment relies on WebhookDispatcher retries rather than nested 3x3 inline retries
        await _gitHub.Received(1).CreateCommentAsync(
            "openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().RemoveLabelAsync(
            "openRuyi-Project", "openRuyi", 77, GitHubLabels.WorkflowBlocked, Arg.Any<CancellationToken>());
        Assert.Contains("PullRequestPipeline", health.GetLastError().LastError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task ExecuteAsync_RebuildGateCommentNonRetriable4xx_RetainsWorkflowBlocked_RecordsHealthWithoutThrowing(HttpStatusCode statusCode)
    {
        var health = new RuntimeHealthState();
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowBlocked);
                ctx.AddPendingComment($"> [!IMPORTANT]\n> Hold\n{GovernanceCommentFormatter.RebuildGateCommentMarker}", includeGeneralDocs: true, isRebuildGate: true);
            });

        var resp = Substitute.For<IResponse>();
        resp.StatusCode.Returns(statusCode);
        Exception apiEx = statusCode switch
        {
            HttpStatusCode.Forbidden => new ForbiddenException(resp),
            HttpStatusCode.NotFound => new NotFoundException(resp),
            _ => new ApiException("Unprocessable Entity", statusCode)
        };

        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => Task.FromException(apiEx));

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub, runtimeHealth: health);
        var context = CreateContext();

        await pipeline.ExecuteAsync(context, CancellationToken.None);

        await _gitHub.Received(1).CreateCommentAsync(
            "openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().RemoveLabelAsync(
            "openRuyi-Project", "openRuyi", 77, GitHubLabels.WorkflowBlocked, Arg.Any<CancellationToken>());
        Assert.NotNull(health.GetLastError().LastError);
    }

    [Fact]
    public async Task ExecuteAsync_NonGateCommentFailsWithNewlyAddedWorkflowBlocked_RetainsBlockCapsAtTwoAttemptsAndSurfacesTransientError()
    {
        var health = new RuntimeHealthState();
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(10);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowBlocked);
                ctx.AddPendingComment("> [!TIP]\n> SPDX notice without rebuild marker", includeGeneralDocs: true);
            });

        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ =>
                Task.FromException(new HttpRequestException("persistent 503", null, HttpStatusCode.ServiceUnavailable)));

        var pipeline = new PullRequestPipeline(
            new[] { module }, _mutexEngine, _gitHub, commentRetryDelayAsync: (_, _) => Task.CompletedTask, runtimeHealth: health);
        var context = CreateContext();

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => pipeline.ExecuteAsync(context, CancellationToken.None));
        Assert.IsType<HttpRequestException>(ex.InnerException);

        await _gitHub.Received(2).CreateCommentAsync(
            "openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().RemoveLabelAsync(
            "openRuyi-Project", "openRuyi", 77, GitHubLabels.WorkflowBlocked, Arg.Any<CancellationToken>());
        Assert.NotNull(health.GetLastError().LastError);
    }

    [Fact]
    public async Task ExecuteAsync_ConsolidatedSpdxAndRebuildGateComment_PreservesSpdxSectionAcrossRetry()
    {
        var spdxModule = Substitute.For<IPullRequestModule>();
        spdxModule.Priority.Returns(60);
        spdxModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        spdxModule.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.ComplianceLicenseIssue);
                if (!ctx.ExistingLabels.Contains(GitHubLabels.ComplianceLicenseIssue))
                {
                    ctx.AddPendingComment("> [!TIP]\n> **SPDX Notice**\n> Invalid license expression", includeGeneralDocs: true);
                }
            });

        var rebuildModule = Substitute.For<IPullRequestModule>();
        rebuildModule.Priority.Returns(80);
        rebuildModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        rebuildModule.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowBlocked);
                ctx.AddPendingComment($"> [!IMPORTANT]\n> Hold\n{GovernanceCommentFormatter.RebuildGateCommentMarker}", includeGeneralDocs: true, isRebuildGate: true);
            });

        var postedBodies = new List<string>();
        var commentCall = 0;
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                commentCall++;
                postedBodies.Add(ci.ArgAt<string>(3));
                if (commentCall == 1)
                {
                    return Task.FromException(new HttpRequestException("502 Bad Gateway", null, HttpStatusCode.BadGateway));
                }

                return Task.CompletedTask;
            });

        var pipeline = new PullRequestPipeline(
            new[] { spdxModule, rebuildModule },
            _mutexEngine,
            _gitHub,
            commentRetryDelayAsync: (_, _) => Task.CompletedTask);

        // Attempt 1: labels succeed, consolidated SPDX + RebuildGate comment hits 502 -> propagates for dispatcher retry
        var contextAttempt1 = CreateContext();
        await Assert.ThrowsAnyAsync<Exception>(() => pipeline.ExecuteAsync(contextAttempt1, CancellationToken.None));

        // Attempt 2: remote PR already carries Compliance: License Issue so spdxModule skips emitting SPDX comment
        var refreshedPrAfterAttempt1 = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(refreshedPrAfterAttempt1, new StringEnum<ItemState>(ItemState.Open));
        var spdxLabel = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(spdxLabel, GitHubLabels.ComplianceLicenseIssue);
        var blockedLabel = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(blockedLabel, GitHubLabels.WorkflowBlocked);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(refreshedPrAfterAttempt1, new[] { spdxLabel, blockedLabel });
        _gitHub.GetPullRequestAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PullRequest?>(refreshedPrAfterAttempt1));

        var contextAttempt2 = CreateContext();
        await pipeline.ExecuteAsync(contextAttempt2, CancellationToken.None);

        Assert.Equal(2, postedBodies.Count);
        Assert.Contains("Invalid license expression", postedBodies[1], StringComparison.Ordinal);
        Assert.Contains(GovernanceCommentFormatter.RebuildGateCommentMarker, postedBodies[1], StringComparison.Ordinal);
        // Rebuild-gate marker must appear exactly once
        Assert.Equal(1, postedBodies[1].Split(GovernanceCommentFormatter.RebuildGateCommentMarker, StringSplitOptions.None).Length - 1);

        // Attempt 3: carryover cleared after Attempt 2 succeeded, so unrelated subsequent run without new comments posts nothing
        spdxModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(false);
        rebuildModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(false);
        await pipeline.ExecuteAsync(CreateContext(), CancellationToken.None);
        Assert.Equal(2, postedBodies.Count);
    }

    [Fact]
    public async Task ExecuteAsync_CarryoverPinnedToHeadSha_EvictsStaleCommentsWhenCommitAdvances()
    {
        var spdxModule = Substitute.For<IPullRequestModule>();
        spdxModule.Priority.Returns(60);
        spdxModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        spdxModule.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                if (string.Equals(ctx.HeadSha, "sha-old", StringComparison.Ordinal))
                {
                    ctx.AddPendingComment("> [!TIP]\n> Old commit SPDX error", includeGeneralDocs: true);
                }
            });

        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => Task.FromException(new HttpRequestException("502", null, HttpStatusCode.BadGateway)));

        var pipeline = new PullRequestPipeline(
            new[] { spdxModule },
            _mutexEngine,
            _gitHub,
            commentRetryDelayAsync: (_, _) => Task.CompletedTask);

        // Head commit A fails to post SPDX comment -> stored in carryover keyed by sha-old
        await Assert.ThrowsAnyAsync<Exception>(() => pipeline.ExecuteAsync(CreateContext("sha-old"), CancellationToken.None));

        // Now head advances to sha-new where SPDX issue is fixed; old comment must be evicted and never posted on sha-new
        _gitHub.ClearReceivedCalls();
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await pipeline.ExecuteAsync(CreateContext("sha-new"), CancellationToken.None);

        await _gitHub.DidNotReceive().CreateCommentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_NonGateSpdxOnlyTransientFailure_PropagatesForDispatcherRetryAndPreservesComment()
    {
        var spdxModule = Substitute.For<IPullRequestModule>();
        spdxModule.Priority.Returns(60);
        spdxModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        spdxModule.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.ComplianceLicenseIssue);
                if (!ctx.ExistingLabels.Contains(GitHubLabels.ComplianceLicenseIssue))
                {
                    ctx.AddPendingComment("> [!TIP]\n> Pure SPDX-only report", includeGeneralDocs: true);
                }
            });

        var postedBodies = new List<string>();
        var calls = 0;
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                calls++;
                postedBodies.Add(ci.ArgAt<string>(3));
                return calls <= 2
                    ? Task.FromException(new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable))
                    : Task.CompletedTask;
            });

        var pipeline = new PullRequestPipeline(
            new[] { spdxModule },
            _mutexEngine,
            _gitHub,
            commentRetryDelayAsync: (_, _) => Task.CompletedTask);

        // Attempt 1 exhausts 2 inline tries and throws CommentPostingTransientException for WebhookDispatcher retry
        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => pipeline.ExecuteAsync(CreateContext("sha-1"), CancellationToken.None));
        Assert.IsType<HttpRequestException>(thrown.InnerException);
        Assert.Equal(2, calls);

        // Attempt 2 (dispatcher retry on same headSha after label already applied) posts preserved SPDX comment
        var prWithLabel = new PullRequest();
        var spdxLabel = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(spdxLabel, GitHubLabels.ComplianceLicenseIssue);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(prWithLabel, new[] { spdxLabel });
        _gitHub.GetPullRequestAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(prWithLabel);

        await pipeline.ExecuteAsync(CreateContext("sha-1"), CancellationToken.None);

        Assert.Equal(3, calls);
        Assert.Contains("Pure SPDX-only report", postedBodies[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_WhenGateCommentCreatedBeforeTimeout_SkipsCarriedOverGateOnRetryWhenConfirmedOnRemote()
    {
        var confirmedOnRemote = false;
        var rebuildModule = Substitute.For<IPullRequestModule>();
        rebuildModule.Priority.Returns(80);
        rebuildModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        rebuildModule.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowBlocked);
                if (confirmedOnRemote)
                {
                    ctx.Items[abaci_bot.Modules.RebuildImpactModule.RebuildGateCommentConfirmedOnRemoteItemKey] = true;
                    return;
                }

                ctx.AddPendingComment($"> [!IMPORTANT]\n> Hold\n{GovernanceCommentFormatter.RebuildGateCommentMarker}", includeGeneralDocs: true, isRebuildGate: true);
            });

        var createCalls = 0;
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                createCalls++;
                // Simulate comment created remotely on Attempt 1, followed by transient HTTP response timeout.
                return Task.FromException(new HttpRequestException("Gateway timeout after commit", null, HttpStatusCode.GatewayTimeout));
            });

        var pipeline = new PullRequestPipeline(
            new[] { rebuildModule },
            _mutexEngine,
            _gitHub,
            commentRetryDelayAsync: (_, _) => Task.CompletedTask);

        // Attempt 1 throws transient error and saves gate comment into carryover.
        await Assert.ThrowsAnyAsync<Exception>(() => pipeline.ExecuteAsync(CreateContext("sha-timeout"), CancellationToken.None));
        Assert.Equal(1, createCalls);

        // Attempt 2 sees the gate comment already live on GitHub (RebuildGateCommentConfirmedOnRemoteItemKey = true).
        confirmedOnRemote = true;
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await pipeline.ExecuteAsync(CreateContext("sha-timeout"), CancellationToken.None);

        // Carried-over gate comment must be suppressed and cleared without reposting.
        Assert.Equal(1, createCalls);

        // Subsequent run without confirmation must also remain silent because carryover was cleared.
        confirmedOnRemote = false;
        rebuildModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(false);
        await pipeline.ExecuteAsync(CreateContext("sha-timeout"), CancellationToken.None);
        Assert.Equal(1, createCalls);
    }

    [Fact]
    public async Task ExecuteAsync_UsesLiveBotIdentityDisplayName_InConsolidatedCommentHeader()
    {
        var spdxModule = Substitute.For<IPullRequestModule>();
        spdxModule.Priority.Returns(60);
        spdxModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        spdxModule.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci => ci.Arg<PullRequestContext>().AddPendingComment("> [!TIP]\n> Fix SPDX tag", includeGeneralDocs: true));

        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot-test[bot]");

        var formatter = new GovernanceCommentFormatter(
            Microsoft.Extensions.Options.Options.Create(new Options.BotStateOptions
            {
                GeneralDocumentationLinks = new List<Options.DocumentationLink>
                {
                    new() { Title = "Review Docs", Url = "https://docs.openruyi.org/review" }
                }
            }));

        string? capturedBody = null;
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                capturedBody = ci.ArgAt<string>(3);
                return Task.CompletedTask;
            });

        var pipeline = new PullRequestPipeline(
            new[] { spdxModule },
            _mutexEngine,
            _gitHub,
            formatter: formatter,
            botIdentity: botIdentity);

        await pipeline.ExecuteAsync(CreateContext("sha-dyn-name"), CancellationToken.None);

        Assert.NotNull(capturedBody);
        Assert.StartsWith("Thank you for your contribution! We have identified a few points that require your attention:", capturedBody, StringComparison.Ordinal);
        Assert.Contains("## abaci-bot-test Review Notes", capturedBody, StringComparison.Ordinal);
        Assert.Contains("[Review Docs](https://docs.openruyi.org/review)", capturedBody, StringComparison.Ordinal);
        Assert.True(
            capturedBody.IndexOf("Fix SPDX tag", StringComparison.Ordinal) <
            capturedBody.IndexOf("For more details, see:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_FindingsWithoutIncludeGeneralDocsOrModuleLinks_OmitsReferenceLinksFooter()
    {
        var cveModule = Substitute.For<IPullRequestModule>();
        cveModule.Priority.Returns(70);
        cveModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        cveModule.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci => ci.Arg<PullRequestContext>().AddPendingComment("> [!NOTE]\n> CVE-2025-0001 summary", includeGeneralDocs: false));

        var formatter = new GovernanceCommentFormatter(
            Microsoft.Extensions.Options.Options.Create(new Options.BotStateOptions
            {
                GeneralDocumentationLinks = new List<Options.DocumentationLink>
                {
                    new() { Title = "Review Docs", Url = "https://docs.openruyi.org/review" }
                }
            }));

        string? capturedBody = null;
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                capturedBody = ci.ArgAt<string>(3);
                return Task.CompletedTask;
            });

        var pipeline = new PullRequestPipeline(new[] { cveModule }, _mutexEngine, _gitHub, formatter: formatter);
        await pipeline.ExecuteAsync(CreateContext("sha-no-docs"), CancellationToken.None);

        Assert.NotNull(capturedBody);
        Assert.Contains("CVE-2025-0001 summary", capturedBody, StringComparison.Ordinal);
        Assert.DoesNotContain("For more details, see:", capturedBody, StringComparison.Ordinal);
        Assert.DoesNotContain("https://docs.openruyi.org/review", capturedBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_CarriedOverComments_Survive130MinutesWithRefreshFailureAndExpireAfter3Hours()
    {
        var timeProvider = new MutableTimeProvider(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero));
        var formatter = new GovernanceCommentFormatter(
            Microsoft.Extensions.Options.Options.Create(new Options.BotStateOptions
            {
                GeneralDocumentationLinks = new List<Options.DocumentationLink>
                {
                    new() { Title = "SPDX Guide", Url = "https://docs.openruyi.org/spdx" }
                }
            }));

        var spdxModule = Substitute.For<IPullRequestModule>();
        spdxModule.Priority.Returns(60);
        spdxModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        spdxModule.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.ComplianceLicenseIssue);
                if (!ctx.ExistingLabels.Contains(GitHubLabels.ComplianceLicenseIssue))
                {
                    ctx.AddPendingComment("> [!TIP]\n> Preserved 130m SPDX finding", includeGeneralDocs: true);
                }
            });

        var failComments = true;
        var postedBodies = new List<string>();
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                if (failComments)
                {
                    return Task.FromException(new HttpRequestException("429", null, HttpStatusCode.TooManyRequests));
                }

                postedBodies.Add(ci.ArgAt<string>(3));
                return Task.CompletedTask;
            });

        var openPr = new PullRequest();
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(openPr, Array.Empty<Label>());

        var prWithLabel = new PullRequest();
        var spdxLabel = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(spdxLabel, GitHubLabels.ComplianceLicenseIssue);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(prWithLabel, new[] { spdxLabel });

        var pipeline = new PullRequestPipeline(
            new[] { spdxModule },
            _mutexEngine,
            _gitHub,
            formatter: formatter,
            commentRetryDelayAsync: (_, _) => Task.CompletedTask,
            timeProvider: timeProvider);

        static PullRequestContext BuildRawContext(IGitHubService gh, string headSha) => new(
            gitHubService: gh,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "openRuyi-Project",
            repo: "openRuyi",
            prNumber: 77,
            headSha: headSha,
            baseBranch: "main",
            isDraft: false,
            isMerged: null,
            title: "Test PR",
            body: "PR body",
            senderLogin: "contributor",
            authorLogin: "contributor",
            action: "opened",
            existingLabels: Array.Empty<string>(),
            prAction: PullRequestAction.Opened);

        // T0: Attempt 1 fails transiently on comments after label applied -> saves carryover (3h TTL)
        _gitHub.GetPullRequestAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(openPr);
        var thrown1 = await Assert.ThrowsAnyAsync<Exception>(
            () => pipeline.ExecuteAsync(BuildRawContext(_gitHub, "sha-ttl-130"), CancellationToken.None));
        Assert.Equal("CommentPostingTransientException", thrown1.GetType().Name);

        // T0 + 65m: Attempt 2 fails transiently during GetPullRequestAsync refresh (before FlushPendingComments)
        timeProvider.Advance(TimeSpan.FromMinutes(65));
        _gitHub.GetPullRequestAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns<PullRequest?>(_ => throw new HttpRequestException("65m refresh timeout", null, HttpStatusCode.ServiceUnavailable));
        await Assert.ThrowsAsync<HttpRequestException>(
            () => pipeline.ExecuteAsync(BuildRawContext(_gitHub, "sha-ttl-130"), CancellationToken.None));

        // T0 + 130m (> 2h old TTL, < 3h new TTL): Attempt 3 sees label on PR (module adds nothing),
        // so ONLY carried-over IncludeGeneralDocs section + reference footer are delivered.
        timeProvider.Advance(TimeSpan.FromMinutes(65));
        _gitHub.GetPullRequestAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(prWithLabel);
        failComments = false;

        await pipeline.ExecuteAsync(BuildRawContext(_gitHub, "sha-ttl-130"), CancellationToken.None);

        var delivered = Assert.Single(postedBodies);
        Assert.Contains("Preserved 130m SPDX finding", delivered, StringComparison.Ordinal);
        Assert.Contains("[SPDX Guide](https://docs.openruyi.org/spdx)", delivered, StringComparison.Ordinal);
        Assert.True(
            delivered.IndexOf("Preserved 130m SPDX finding", StringComparison.Ordinal) <
            delivered.IndexOf("For more details, see:", StringComparison.Ordinal));

        // T0 -> fail -> T0 + 181m (> 3h TTL) -> expired carryover produces 0 CreateCommentAsync writes
        postedBodies.Clear();
        failComments = true;
        _gitHub.GetPullRequestAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(openPr);
        await Assert.ThrowsAnyAsync<Exception>(
            () => pipeline.ExecuteAsync(BuildRawContext(_gitHub, "sha-ttl-expired"), CancellationToken.None));

        timeProvider.Advance(TimeSpan.FromMinutes(181));
        _gitHub.GetPullRequestAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(prWithLabel);
        failComments = false;

        await pipeline.ExecuteAsync(BuildRawContext(_gitHub, "sha-ttl-expired"), CancellationToken.None);
        Assert.Empty(postedBodies);
    }

    [Fact]
    public async Task ExecuteAsync_PendingNoticeErrors_HandleNonRetriableAndTransientFailures()
    {
        var noticeModule = Substitute.For<IPullRequestModule>();
        noticeModule.Priority.Returns(22);
        noticeModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        noticeModule.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci => ci.Arg<PullRequestContext>().PendingNotices.Add(
                new NoticeIntent(GovernanceCommentFormatter.WipDraftTipMarker, "> [!TIP]\n> Notice body")));

        var health = new RuntimeHealthState();
        var pipeline = new PullRequestPipeline(new[] { noticeModule }, _mutexEngine, _gitHub, runtimeHealth: health);

        var forbiddenResp = Substitute.For<IResponse>();
        forbiddenResp.StatusCode.Returns(HttpStatusCode.Forbidden);
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new ForbiddenException(forbiddenResp));

        // Non-retriable notice error is recorded without throwing or reverting labels
        await pipeline.ExecuteAsync(CreateContext("sha-notice-403"), CancellationToken.None);
        Assert.Contains("Non-retriable notice failure", health.GetLastError().LastError);

        // Transient notice error wraps into CommentPostingTransientException for dispatcher retry
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable));

        var thrownNotice = await Assert.ThrowsAnyAsync<Exception>(
            () => pipeline.ExecuteAsync(CreateContext("sha-notice-503"), CancellationToken.None));
        Assert.Equal("CommentPostingTransientException", thrownNotice.GetType().Name);
    }

    [Fact]
    public async Task ExecuteAsync_SameShaPullRequestAndWorkflowRun_UseDistinctEventScopedMarkersWithoutOverwriting()
    {
        var createdBodies = new List<string>();
        var commentsOnGitHub = new List<IssueComment>();
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(_ => commentsOnGitHub.ToList());
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var body = ci.ArgAt<string>(3);
                createdBodies.Add(body);
                var comment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
                typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(comment, 100L + createdBodies.Count);
                typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(comment, body);
                var user = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
                typeof(User).GetProperty(nameof(User.Login))?.SetValue(user, "abaci-bot[bot]");
                typeof(User).GetProperty(nameof(User.Type))?.SetValue(user, AccountType.Bot);
                typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(comment, user);
                commentsOnGitHub.Add(comment);
                return Task.CompletedTask;
            });

        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(50);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.AddPendingComment(ctx.EventType == PullRequestEventType.WorkflowRun
                    ? "#### ABI Compliance Report"
                    : "#### SPDX License Notice");
            });

        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub);

        await pipeline.ExecuteAsync(CreateContext("shared-sha-1"), CancellationToken.None);

        var wfPr = new PullRequest();
        typeof(PullRequest).GetProperty(nameof(PullRequest.Labels))?.SetValue(wfPr, Array.Empty<Label>());
        _gitHub.GetPullRequestAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>()).Returns(wfPr);
        var wfCtx = new PullRequestContext(
            gitHubService: _gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.WorkflowRun,
            owner: "openRuyi-Project",
            repo: "openRuyi",
            prNumber: 77,
            headSha: "shared-sha-1",
            baseBranch: "main",
            isDraft: false,
            isMerged: null,
            title: "Test PR",
            body: "PR body",
            senderLogin: "contributor",
            authorLogin: "contributor",
            action: "completed",
            existingLabels: Array.Empty<string>());

        await pipeline.ExecuteAsync(wfCtx, CancellationToken.None);

        Assert.Equal(2, createdBodies.Count);
        var expectedPrMarker = PullRequestPipeline.BuildConsolidatedCommentMarker(
            "shared-sha-1",
            string.Empty,
            PullRequestEventType.PullRequest,
            new[] { new abaci_bot.Contexts.PendingCommentSection("#### SPDX License Notice", false) });
        var expectedWfMarker = PullRequestPipeline.BuildConsolidatedCommentMarker(
            "shared-sha-1",
            string.Empty,
            PullRequestEventType.WorkflowRun,
            new[] { new abaci_bot.Contexts.PendingCommentSection("#### ABI Compliance Report", false) });
        Assert.Contains(expectedPrMarker, createdBodies[0], StringComparison.Ordinal);
        Assert.Contains(expectedWfMarker, createdBodies[1], StringComparison.Ordinal);
        await _gitHub.DidNotReceive().UpdateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_InlineRetryAfterRemoteCreate_RefetchesCommentsAndAvoidsDuplicatePost()
    {
        var remoteComments = new List<IssueComment>();
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(_ => remoteComments.ToList());

        var createAttempts = 0;
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                createAttempts++;
                var body = ci.ArgAt<string>(3);
                var comment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
                typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(comment, 200L);
                typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(comment, body);
                var user = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
                typeof(User).GetProperty(nameof(User.Login))?.SetValue(user, "abaci-bot[bot]");
                typeof(User).GetProperty(nameof(User.Type))?.SetValue(user, AccountType.Bot);
                typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(comment, user);
                remoteComments.Add(comment);
                return Task.FromException(new HttpRequestException("502 after commit", null, HttpStatusCode.BadGateway));
            });

        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");

        var module = new TestCommentModule("#### SPDX Finding", 50);
        var pipeline = new PullRequestPipeline(
            new[] { module },
            _mutexEngine,
            _gitHub,
            botIdentity: botIdentity,
            commentRetryDelayAsync: (_, _) => Task.CompletedTask);

        await pipeline.ExecuteAsync(CreateContext("sha-inline-dedup"), CancellationToken.None);

        Assert.Equal(1, createAttempts);
        await _gitHub.Received(2).GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().UpdateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_ExistingRebuildGateComment_NeverOverwrittenByGateFreeBody()
    {
        var gateCoverMarker = PullRequestPipeline.BuildConsolidatedCommentMarker(
            "sha-gate-preserve",
            string.Empty,
            PullRequestEventType.PullRequest,
            new[] { new abaci_bot.Contexts.PendingCommentSection("> [!IMPORTANT]\n> Hold", true) });
        var remoteGateBody =
            "## abaci-bot Review Notes\n\n" +
            "> [!IMPORTANT]\n> Hold\n" +
            GovernanceCommentFormatter.RebuildGateCommentMarker + "\n\n" +
            gateCoverMarker;
        var gateComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(gateComment, 301L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(gateComment, remoteGateBody);
        var botUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(botUser, "abaci-bot[bot]");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(botUser, AccountType.Bot);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(gateComment, botUser);

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(new[] { gateComment });

        var createdSeparate = new List<string>();
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                createdSeparate.Add(ci.ArgAt<string>(3));
                return Task.CompletedTask;
            });

        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");

        // Case A: new section ALREADY exists inside remote gate comment -> skip both update and create
        var alreadyCoveredModule = new TestCommentModule("> [!IMPORTANT]\n> Hold", 50);
        var pipeline = new PullRequestPipeline(new[] { alreadyCoveredModule }, _mutexEngine, _gitHub, botIdentity: botIdentity);
        await pipeline.ExecuteAsync(CreateContext("sha-gate-preserve"), CancellationToken.None);
        Assert.Empty(createdSeparate);
        await _gitHub.DidNotReceive().UpdateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        // Case B: distinct gate-free section -> leave gate comment untouched and create separate comment
        var distinctModule = new TestCommentModule("#### Separate SPDX Advisory", 50);
        var pipeline2 = new PullRequestPipeline(new[] { distinctModule }, _mutexEngine, _gitHub, botIdentity: botIdentity);
        await pipeline2.ExecuteAsync(CreateContext("sha-gate-preserve"), CancellationToken.None);
        var created = Assert.Single(createdSeparate);
        Assert.Contains("Separate SPDX Advisory", created, StringComparison.Ordinal);
        await _gitHub.DidNotReceive().UpdateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_ConsolidatedCommentLookup_RejectsSpoofedHumanOrForeignBot_AndFallsBackOnUpdate404()
    {
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");

        var marker = PullRequestPipeline.BuildConsolidatedCommentMarker(
            "sha-spoof-check",
            string.Empty,
            PullRequestEventType.PullRequest,
            new[] { new abaci_bot.Contexts.PendingCommentSection("#### Genuine Section", false) });
        var spoofedHuman = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(spoofedHuman, 401L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(spoofedHuman, $"Fake {marker}");
        var humanUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(humanUser, "spoof-user");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(humanUser, AccountType.User);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(spoofedHuman, humanUser);

        var foreignBot = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(foreignBot, 402L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(foreignBot, $"Other {marker}");
        var foreignUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(foreignUser, "other-bot[bot]");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(foreignUser, AccountType.Bot);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(foreignBot, foreignUser);

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(new[] { spoofedHuman, foreignBot });

        var createdBodies = new List<string>();
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                createdBodies.Add(ci.ArgAt<string>(3));
                return Task.CompletedTask;
            });

        var pipeline = new PullRequestPipeline(
            new[] { new TestCommentModule("#### Genuine Section", 50) },
            _mutexEngine,
            _gitHub,
            botIdentity: botIdentity);

        await pipeline.ExecuteAsync(CreateContext("sha-spoof-check"), CancellationToken.None);

        Assert.Single(createdBodies);
        await _gitHub.DidNotReceive().UpdateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());

        // Now simulate genuine owned comment deleted mid-flight -> UpdateCommentAsync throws 404 -> falls back to CreateCommentAsync
        createdBodies.Clear();
        var genuineBotComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(genuineBotComment, 403L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(genuineBotComment, $"Old body\n\n{marker}");
        var botUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(botUser, "abaci-bot[bot]");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(botUser, AccountType.Bot);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(genuineBotComment, botUser);

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(new[] { genuineBotComment });
        var notFoundResp = Substitute.For<IResponse>();
        notFoundResp.StatusCode.Returns(HttpStatusCode.NotFound);
        _gitHub.UpdateCommentAsync("openRuyi-Project", "openRuyi", 403L, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new NotFoundException(notFoundResp));

        await pipeline.ExecuteAsync(CreateContext("sha-spoof-check"), CancellationToken.None);

        await _gitHub.Received(1).UpdateCommentAsync("openRuyi-Project", "openRuyi", 403L, Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Single(createdBodies);
    }

    [Fact]
    public async Task ExecuteAsync_SameEventTypeSameSha_DifferentSectionSets_PreservesEarlierCommentAndDedupsIdentical()
    {
        var remoteComments = new List<IssueComment>();
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(_ => remoteComments.ToList());
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var body = ci.ArgAt<string>(3);
                var comment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
                typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(comment, 900L + remoteComments.Count);
                typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(comment, body);
                var user = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
                typeof(User).GetProperty(nameof(User.Login))?.SetValue(user, "abaci-bot[bot]");
                typeof(User).GetProperty(nameof(User.Type))?.SetValue(user, AccountType.Bot);
                typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(comment, user);
                remoteComments.Add(comment);
                return Task.CompletedTask;
            });

        var nextSection = "#### Section A (SPDX)";
        var module = Substitute.For<IPullRequestModule>();
        module.Priority.Returns(50);
        module.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        module.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci => ci.Arg<PullRequestContext>().AddPendingComment(nextSection));

        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub, botIdentity: botIdentity);

        await pipeline.ExecuteAsync(CreateContext("same-sha-multi"), CancellationToken.None);

        nextSection = "#### Section B (CVE)";
        await pipeline.ExecuteAsync(CreateContext("same-sha-multi"), CancellationToken.None);

        // Retry identical Section B -> must dedup cleanly without posting a third comment
        await pipeline.ExecuteAsync(CreateContext("same-sha-multi"), CancellationToken.None);

        Assert.Equal(2, remoteComments.Count);
        Assert.Contains(remoteComments, c => c.Body.Contains("Section A (SPDX)", StringComparison.Ordinal));
        Assert.Contains(remoteComments, c => c.Body.Contains("Section B (CVE)", StringComparison.Ordinal));
        await _gitHub.DidNotReceive().UpdateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_PatUserAuthoredConsolidatedComment_IsReusedIdempotently_WhilePatBotAccountRejected()
    {
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-pat");
        botIdentity.IsPatMode.Returns(true);

        var marker = PullRequestPipeline.BuildConsolidatedCommentMarker(
            "sha-pat-idempotent",
            string.Empty,
            PullRequestEventType.PullRequest,
            new[] { new abaci_bot.Contexts.PendingCommentSection("#### PAT Mode Section", false) });

        var spoofBotAccount = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(spoofBotAccount, 949L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(spoofBotAccount, $"Fake bot in PAT mode\n\n{marker}");
        var spoofBotUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(spoofBotUser, "abaci-pat[bot]");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(spoofBotUser, AccountType.Bot);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(spoofBotAccount, spoofBotUser);

        var remoteComments = new List<IssueComment> { spoofBotAccount };
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(_ => remoteComments.ToList());
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var body = ci.ArgAt<string>(3);
                var comment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
                typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(comment, 950L + remoteComments.Count);
                typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(comment, body);
                var patUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
                typeof(User).GetProperty(nameof(User.Login))?.SetValue(patUser, "abaci-pat");
                typeof(User).GetProperty(nameof(User.Type))?.SetValue(patUser, AccountType.User);
                typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(comment, patUser);
                remoteComments.Add(comment);
                return Task.CompletedTask;
            });

        var module = new TestCommentModule("#### PAT Mode Section", 50);
        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub, botIdentity: botIdentity);

        // Run 1 ignores abaci-pat[bot] and creates the genuine PAT User comment; Run 2 reuses it.
        await pipeline.ExecuteAsync(CreateContext("sha-pat-idempotent"), CancellationToken.None);
        await pipeline.ExecuteAsync(CreateContext("sha-pat-idempotent"), CancellationToken.None);

        Assert.Equal(2, remoteComments.Count);
        await _gitHub.Received(1).CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().UpdateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_AppModeBareSlugPlainUserComment_IsRejectedAndNotOverwritten()
    {
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-spoofapp");
        botIdentity.IsPatMode.Returns(false);

        var marker = PullRequestPipeline.BuildConsolidatedCommentMarker(
            "sha-bare-slug",
            string.Empty,
            PullRequestEventType.PullRequest,
            new[] { new abaci_bot.Contexts.PendingCommentSection("#### Genuine Finding", false) });

        var bareSlugHuman = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(bareSlugHuman, 970L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(bareSlugHuman, $"Human comment spoofing bare slug\n\n{marker}");
        var bareSlugUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(bareSlugUser, "abaci-spoofapp");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(bareSlugUser, AccountType.User);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(bareSlugHuman, bareSlugUser);

        var remoteComments = new List<IssueComment> { bareSlugHuman };
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(_ => remoteComments.ToList());
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var created = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
                typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(created, 971L);
                typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(created, ci.ArgAt<string>(3));
                remoteComments.Add(created);
                return Task.CompletedTask;
            });

        var module = new TestCommentModule("#### Genuine Finding", 50);
        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub, botIdentity: botIdentity);

        await pipeline.ExecuteAsync(CreateContext("sha-bare-slug"), CancellationToken.None);

        Assert.Equal(2, remoteComments.Count);
        Assert.Contains("Human comment spoofing bare slug", remoteComments[0].Body, StringComparison.Ordinal);
        await _gitHub.DidNotReceive().UpdateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_WhenBotIdentityUnresolved_FailsClosedAndDoesNotReuseForeignBotComment()
    {
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>())
            .Returns<Task<string>>(_ => throw new InvalidOperationException("Identity lookup unavailable"));

        var marker = PullRequestPipeline.BuildConsolidatedCommentMarker(
            "sha-unresolved-id",
            string.Empty,
            PullRequestEventType.PullRequest,
            new[] { new abaci_bot.Contexts.PendingCommentSection("#### Genuine Section", false) });

        var foreignBot = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(foreignBot, 980L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(foreignBot, $"Foreign bot body\n\n{marker}");
        var foreignUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(foreignUser, "unrelated-other-bot[bot]");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(foreignUser, AccountType.Bot);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(foreignBot, foreignUser);

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(new[] { foreignBot });

        var module = new TestCommentModule("#### Genuine Section", 50);
        var pipeline = new PullRequestPipeline(new[] { module }, _mutexEngine, _gitHub, botIdentity: botIdentity);

        await pipeline.ExecuteAsync(CreateContext("sha-unresolved-id"), CancellationToken.None);

        await _gitHub.Received(1).CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().UpdateCommentAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<long>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_WhenCommentPostingThrowsTransientError_StillAppliesTargetMilestone()
    {
        var milestoneModule = Substitute.For<IPullRequestModule>();
        milestoneModule.Priority.Returns(60);
        milestoneModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        milestoneModule.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.TargetMilestone = 88;
                ctx.AddPendingComment("#### Needs retry");
            });

        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable));

        var pipeline = new PullRequestPipeline(
            new[] { milestoneModule },
            _mutexEngine,
            _gitHub,
            commentRetryDelayAsync: (_, _) => Task.CompletedTask);

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => pipeline.ExecuteAsync(CreateContext("sha-milestone-first"), CancellationToken.None));
        Assert.Equal("CommentPostingTransientException", thrown.GetType().Name);
        var inner = Assert.IsType<HttpRequestException>(thrown.InnerException);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, inner.StatusCode);

        await _gitHub.Received(1).SetIssueMilestoneAsync("openRuyi-Project", "openRuyi", 77, 88, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FlushPendingNotices_WhenSecondNoticeFailsTransiently_RetryDoesNotDuplicateFirstNotice()
    {
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        botIdentity.IsPatMode.Returns(false);

        var noticeModule = Substitute.For<IPullRequestModule>();
        noticeModule.Priority.Returns(60);
        noticeModule.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        noticeModule.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.PendingNotices.Add(new NoticeIntent("<!-- notice:first -->", ExistingCommentId: null, Body: "First notice\n<!-- notice:first -->"));
                ctx.PendingNotices.Add(new NoticeIntent("<!-- notice:second -->", ExistingCommentId: null, Body: "Second notice\n<!-- notice:second -->"));
            });

        var createCalls = new List<string>();
        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                var body = ci.ArgAt<string>(3);
                createCalls.Add(body);
                if (body.Contains("<!-- notice:second -->", StringComparison.Ordinal) &&
                    createCalls.Count(b => b.Contains("<!-- notice:second -->", StringComparison.Ordinal)) == 1)
                {
                    throw new HttpRequestException("503", null, HttpStatusCode.ServiceUnavailable);
                }
                return Task.CompletedTask;
            });

        var botUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(botUser, "abaci-bot[bot]");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(botUser, AccountType.Bot);
        var postedFirst = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(postedFirst, 701L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(postedFirst, botUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(postedFirst, "First notice\n<!-- notice:first -->");

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<IssueComment>(), new[] { postedFirst });

        var pipeline = new PullRequestPipeline(
            new[] { noticeModule },
            _mutexEngine,
            _gitHub,
            botIdentity: botIdentity);

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => pipeline.ExecuteAsync(CreateContext("sha-notice-retry"), CancellationToken.None));
        Assert.Equal("CommentPostingTransientException", thrown.GetType().Name);

        await pipeline.ExecuteAsync(CreateContext("sha-notice-retry"), CancellationToken.None);

        Assert.Equal(1, createCalls.Count(b => b.Contains("<!-- notice:first -->", StringComparison.Ordinal)));
        Assert.Equal(2, createCalls.Count(b => b.Contains("<!-- notice:second -->", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task ExecuteAsync_NoticeCancelledAfterLabelWrite_PropagatesWithoutLabelRecovery()
    {
        using var cts = new CancellationTokenSource();
        var mod = Substitute.For<IPullRequestModule>();
        mod.Priority.Returns(60);
        mod.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        mod.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci =>
            {
                var ctx = ci.Arg<PullRequestContext>();
                ctx.LabelsToAdd.Add(GitHubLabels.WorkflowInDev);
                ctx.PendingNotices.Add(new NoticeIntent("<!-- notice:cancel -->", ExistingCommentId: null, Body: "Cancel notice"));
            });

        _gitHub.CreateCommentAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });

        var pipeline = new PullRequestPipeline(new[] { mod }, _mutexEngine, _gitHub);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pipeline.ExecuteAsync(CreateContext("sha-notice-cancel"), cts.Token));
        await _gitHub.Received(1).AddLabelsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<string[]>(), Arg.Any<CancellationToken>());
        await _gitHub.DidNotReceive().RemoveLabelAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_DefaultMilestoneTimeout_UsesTenSecondsAndDistinctLinkedToken()
    {
        var mod = Substitute.For<IPullRequestModule>();
        mod.Priority.Returns(60);
        mod.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        mod.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci => ci.Arg<PullRequestContext>().TargetMilestone = 99);

        using var callerCts = new CancellationTokenSource();
        CancellationToken capturedToken = default;
        _gitHub.SetIssueMilestoneAsync("openRuyi-Project", "openRuyi", 77, 99, Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                capturedToken = ci.ArgAt<CancellationToken>(4);
                return Task.CompletedTask;
            });

        Assert.Equal(TimeSpan.FromSeconds(10), PullRequestPipeline.DefaultMilestoneTimeout);
        var pipeline = new PullRequestPipeline(new[] { mod }, _mutexEngine, _gitHub);
        await pipeline.ExecuteAsync(CreateContext("sha-ms-token"), callerCts.Token);

        Assert.True(capturedToken.CanBeCanceled);
        Assert.NotEqual(callerCts.Token, capturedToken);
    }

    [Fact]
    public async Task ExecuteAsync_RebuildGateCountChangedOnNewHeadSha_CreatesNewCommentWithoutOverwritingPriorSha()
    {
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        botIdentity.IsPatMode.Returns(false);

        var formatter = new GovernanceCommentFormatter();
        var priorAdvisory = formatter.FormatRebuildGateBlocked(["glibc"], 1500, 1001, "Rolling");
        var updatedAdvisory = formatter.FormatRebuildGateBlocked(["glibc"], 2200, 1001, "Rolling");

        var botUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(botUser, "abaci-bot[bot]");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(botUser, AccountType.Bot);
        var priorShaComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(priorShaComment, 809L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(priorShaComment, botUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            priorShaComment,
            $"CVE-2024-0001\n\n---\n\n{priorAdvisory}\n<!-- abaci-bot:review-notes:sha:sha-old:pr:oldhash -->");

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(new[] { priorShaComment });

        var mod = Substitute.For<IPullRequestModule>();
        mod.Priority.Returns(80);
        mod.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        mod.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci => ci.Arg<PullRequestContext>().AddPendingComment(updatedAdvisory, isRebuildGate: true));

        var pipeline = new PullRequestPipeline(new[] { mod }, _mutexEngine, _gitHub, botIdentity: botIdentity);
        await pipeline.ExecuteAsync(CreateContext("sha-new"), CancellationToken.None);

        await _gitHub.DidNotReceive().UpdateCommentAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<long>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await _gitHub.Received(1).CreateCommentAsync(
            "openRuyi-Project",
            "openRuyi",
            77,
            Arg.Is<string>(b => b.Contains("**2200**", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ExecuteAsync_RebuildGateCountChangedOnSameShaMultiSection_DoesNotOverwriteOtherSections()
    {
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        botIdentity.IsPatMode.Returns(false);

        var formatter = new GovernanceCommentFormatter();
        var priorAdvisory = formatter.FormatRebuildGateBlocked(["glibc"], 1500, 1001, "Rolling");
        var updatedAdvisory = formatter.FormatRebuildGateBlocked(["glibc"], 2200, 1001, "Rolling");

        var botUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(botUser, "abaci-bot[bot]");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(botUser, AccountType.Bot);
        var multiSectionComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(multiSectionComment, 810L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(multiSectionComment, botUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            multiSectionComment,
            $"CVE-2024-0001\n\n{priorAdvisory}\n<!-- abaci-bot:review-notes:sha:sha-same:pr:oldhash -->");

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(new[] { multiSectionComment });

        var mod = Substitute.For<IPullRequestModule>();
        mod.Priority.Returns(80);
        mod.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        mod.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci => ci.Arg<PullRequestContext>().AddPendingComment(updatedAdvisory, isRebuildGate: true));

        var pipeline = new PullRequestPipeline(new[] { mod }, _mutexEngine, _gitHub, botIdentity: botIdentity);
        await pipeline.ExecuteAsync(CreateContext("sha-same"), CancellationToken.None);

        await _gitHub.DidNotReceive().UpdateCommentAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<long>(),
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await _gitHub.Received(1).CreateCommentAsync(
            "openRuyi-Project",
            "openRuyi",
            77,
            Arg.Is<string>(b => b.Contains("**2200**", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FlushPendingNotices_InjectedMarkerInsideConsolidatedReviewComment_DoesNotOverwriteReviewComment()
    {
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        botIdentity.IsPatMode.Returns(false);

        var botUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(botUser, "abaci-bot[bot]");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(botUser, AccountType.Bot);
        var reviewComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(reviewComment, 811L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(reviewComment, botUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            reviewComment,
            $"SPDX declared `GPL-3.0 {GovernanceCommentFormatter.WipDraftTipMarker}`\n\n<!-- abaci-bot:review-notes:sha:sha-inj:pr:abc123 -->");

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 77, Arg.Any<CancellationToken>())
            .Returns(new[] { reviewComment });

        var noticeMod = Substitute.For<IPullRequestModule>();
        noticeMod.Priority.Returns(60);
        noticeMod.ShouldProcess(Arg.Any<PullRequestContext>()).Returns(true);
        noticeMod.When(m => m.ProcessAsync(Arg.Any<PullRequestContext>(), Arg.Any<CancellationToken>()))
            .Do(ci => ci.Arg<PullRequestContext>().PendingNotices.Add(
                new NoticeIntent(GovernanceCommentFormatter.WipDraftTipMarker, ExistingCommentId: null, Body: $"WIP tip\n\n{GovernanceCommentFormatter.WipDraftTipMarker}")));

        var pipeline = new PullRequestPipeline(new[] { noticeMod }, _mutexEngine, _gitHub, botIdentity: botIdentity);
        await pipeline.ExecuteAsync(CreateContext("sha-inj"), CancellationToken.None);

        await _gitHub.DidNotReceive().UpdateCommentAsync(
            Arg.Any<string>(),
            Arg.Any<string>(),
            811L,
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
        await _gitHub.Received(1).CreateCommentAsync(
            "openRuyi-Project",
            "openRuyi",
            77,
            Arg.Is<string>(b => b.EndsWith(GovernanceCommentFormatter.WipDraftTipMarker, StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public MutableTimeProvider(DateTimeOffset initialUtcNow) => _utcNow = initialUtcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }
}
