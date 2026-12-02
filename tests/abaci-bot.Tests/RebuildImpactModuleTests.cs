using System.IO.Compression;
using System.Text;
using abaci_bot.Contexts;
using abaci_bot.Modules;
using abaci_bot.Options;
using abaci_bot.Pipelines;
using abaci_bot.Services;
using Microsoft.Extensions.Options;
using NSubstitute;
using Octokit;
using Octokit.Webhooks.Events.PullRequest;
using Xunit;

namespace abaci_bot.Tests;

public class RebuildImpactModuleTests
{
    private readonly IGitHubService _gitHub = Substitute.For<IGitHubService>();
    private readonly IHttpClientFactory _httpClientFactory = Substitute.For<IHttpClientFactory>();

    private static RebuildImpactModule CreateModule(
        IRpmDependencyService dependencyService,
        IOptions<RebuildImpactOptions> options,
        IRebuildVerificationOrchestrator? verificationOrchestrator = null,
        IBotIdentityProvider? botIdentity = null,
        IOptions<PackageUpdateOptions>? packageUpdateOptions = null)
    {
        var orchestrator = verificationOrchestrator
            ?? new ManualGuideRebuildVerificationOrchestrator(new GovernanceCommentFormatter(), options);
        return new RebuildImpactModule(
            dependencyService,
            options,
            orchestrator,
            botIdentity: botIdentity,
            packageUpdateOptions: packageUpdateOptions);
    }

    private static PullRequestFile CreateFile(string filename)
    {
        var file = (PullRequestFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequestFile));
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.FileName))?.SetValue(file, filename);
        typeof(PullRequestFile).GetProperty(nameof(PullRequestFile.Status))?.SetValue(file, "modified");
        return file;
    }

    private PullRequestContext CreateContext(
        IReadOnlyList<PullRequestFile> files,
        string baseBranch = "main",
        IEnumerable<string>? existingLabels = null,
        PullRequestAction? prAction = null,
        bool isDraft = false)
    {
        var effectiveAction = prAction ?? PullRequestAction.Opened;
        _gitHub.GetPullRequestFilesAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(files);

        return new PullRequestContext(
            gitHubService: _gitHub,
            teamName: "captains",
            headers: null,
            eventType: PullRequestEventType.PullRequest,
            owner: "openRuyi-Project",
            repo: "openRuyi",
            prNumber: 55,
            headSha: "head123",
            baseBranch: baseBranch,
            isDraft: isDraft,
            isMerged: null,
            title: "Rebuild trigger",
            body: "Rebuild impact test",
            senderLogin: "contributor",
            authorLogin: "contributor",
            action: effectiveAction.ToString().ToLowerInvariant(),
            existingLabels: existingLabels ?? Array.Empty<string>(),
            prAction: effectiveAction);
    }

    private static Stream CreateGzippedXmlStream(string xmlContent)
    {
        var bytes = Encoding.UTF8.GetBytes(xmlContent);
        var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
        {
            gz.Write(bytes, 0, bytes.Length);
        }
        ms.Position = 0;
        return ms;
    }

    [Fact]
    public async Task RpmDependencyService_StreamingParse_BuildsAccurateGraph()
    {
        // glibc -> openssl -> curl -> git
        var xml = """
        <metadata xmlns="http://linux.duke.edu/metadata/common" xmlns:rpm="http://linux.duke.edu/metadata/rpm">
          <package type="rpm">
            <name>glibc</name>
            <format>
              <rpm:provides>
                <rpm:entry name="libc.so.6"/>
              </rpm:provides>
            </format>
          </package>
          <package type="rpm">
            <name>openssl</name>
            <format>
              <rpm:provides>
                <rpm:entry name="libssl.so.3"/>
              </rpm:provides>
              <rpm:requires>
                <rpm:entry name="libc.so.6"/>
              </rpm:requires>
            </format>
          </package>
          <package type="rpm">
            <name>curl</name>
            <format>
              <rpm:provides>
                <rpm:entry name="libcurl.so.4"/>
              </rpm:provides>
              <rpm:requires>
                <rpm:entry name="libssl.so.3"/>
              </rpm:requires>
            </format>
          </package>
          <package type="rpm">
            <name>git</name>
            <format>
              <rpm:requires>
                <rpm:entry name="libcurl.so.4"/>
              </rpm:requires>
            </format>
          </package>
        </metadata>
        """;

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { CalculationMode = "Transitive" });
        var service = new RpmDependencyService(_httpClientFactory, options);

        using var stream = CreateGzippedXmlStream(xml);
        await service.LoadMetadataAsync(stream, isGzipped: true);

        // Transitive: glibc affects openssl, curl, git (3 downstream packages)
        var affectedByGlibc = service.GetAffectedPackages("glibc");
        Assert.Equal(3, affectedByGlibc.Count);
        Assert.Contains("openssl", affectedByGlibc);
        Assert.Contains("curl", affectedByGlibc);
        Assert.Contains("git", affectedByGlibc);

        // MaxDepth = 1: glibc only affects direct dependent openssl
        var directOnly = service.GetAffectedPackages("glibc", maxDepth: 1);
        Assert.Single(directOnly);
        Assert.Contains("openssl", directOnly);
    }

    [Theory]
    [InlineData(0, GitHubLabels.Rebuild0)]
    [InlineData(5, GitHubLabels.Rebuild1To10)]
    [InlineData(50, GitHubLabels.Rebuild11To100)]
    [InlineData(300, GitHubLabels.Rebuild101To500)]
    [InlineData(800, GitHubLabels.Rebuild501To1000)]
    [InlineData(1500, GitHubLabels.Rebuild1001To2500)]
    [InlineData(4000, GitHubLabels.Rebuild2501To5000)]
    [InlineData(9000, GitHubLabels.Rebuild5001Plus)]
    public void MapAffectedCountToRebuildLabel_AccurateTierMapping(int count, string expectedLabel)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions());
        var service = new RpmDependencyService(_httpClientFactory, options);
        var label = service.MapAffectedCountToRebuildLabel(count);
        Assert.Equal(expectedLabel, label);
    }

    [Fact]
    public async Task ProcessAsync_ModerateImpact_AssignsRebuildLabelWithoutBlocking()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        dependencyService.GetAffectedPackages("testpkg", Arg.Any<int?>())
            .Returns(new HashSet<string> { "dep1", "dep2", "dep3" });
        dependencyService.MapAffectedCountToRebuildLabel(3).Returns(GitHubLabels.Rebuild1To10);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);

        var file = CreateFile("SPECS/testpkg/testpkg.spec");
        var context = CreateContext(new[] { file });

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.Rebuild1To10, context.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.Empty(context.PendingComments);
    }

    [Fact]
    public async Task ProcessAsync_HighImpactOnRolling_EnforcesAdmissionBlockAndComment()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(new[] { file }, baseBranch: "main");

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.Rebuild1001To2500, context.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.NotEmpty(context.PendingComments);
        Assert.True(context.PendingComments[0].IncludeGeneralDocs);
        Assert.Contains("Rebuild Impact Hold", context.PendingComments[0].Body);
        Assert.Contains("1200", context.PendingComments[0].Body);
        Assert.Contains("we place merges to `Rolling` on hold", context.PendingComments[0].Body);
        Assert.Contains("Maintainers will coordinate isolated downstream rebuild verification", context.PendingComments[0].Body);
        Assert.DoesNotContain("OBS", context.PendingComments[0].Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(GovernanceCommentFormatter.RebuildGateCommentMarker, context.PendingComments[0].Body);
        Assert.DoesNotContain("Staging", context.PendingComments[0].Body);
    }

    [Fact]
    public async Task ProcessAsync_HighImpactOnRolling_AlreadyBlocked_WithExistingMarkerComment_DoesNotDuplicateComment()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);

        var botUser = (Octokit.User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.User));
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Login))?.SetValue(botUser, "abaci-bot[bot]");
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Type))?.SetValue(botUser, Octokit.AccountType.Bot);

        var existingComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(existingComment, botUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            existingComment,
            "## abaci-bot Review Notes\n\n> [!IMPORTANT]\n" + GovernanceCommentFormatter.RebuildGateCommentMarker);
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new List<IssueComment> { existingComment });

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Edited);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.Rebuild1001To2500, context.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.Empty(context.PendingComments);
    }

    [Fact]
    public async Task ProcessAsync_HighImpactOnRolling_AlreadyBlockedWithoutAdvisoryComment_SelfHealsAndEmitsComment()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(Array.Empty<IssueComment>());

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Synchronize);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.Single(context.PendingComments);
        Assert.Contains(GovernanceCommentFormatter.RebuildGateCommentMarker, context.PendingComments[0].Body);
    }

    [Fact]
    public async Task ProcessAsync_HumanCommentMentioningRebuildImpactHold_DoesNotSuppressBotGateComment()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);

        var humanUser = (Octokit.User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.User));
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Login))?.SetValue(humanUser, "alice");
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Type))?.SetValue(humanUser, Octokit.AccountType.User);

        var humanComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(humanComment, humanUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            humanComment,
            "Why did Rebuild Impact Hold appear on this PR?");

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new List<IssueComment> { humanComment });

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Synchronize);

        await module.ProcessAsync(context, CancellationToken.None);

        // Human comment quoting legacy text must NOT suppress the bot's explanatory gate comment
        Assert.Single(context.PendingComments);
        Assert.Contains(GovernanceCommentFormatter.RebuildGateCommentMarker, context.PendingComments[0].Body);

        // Legacy text authored by our own bot account DOES suppress duplicate posting when identity is known
        var ownBotIdentity = Substitute.For<IBotIdentityProvider>();
        ownBotIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var ownIdentityModule = CreateModule(
            dependencyService,
            options,
            botIdentity: ownBotIdentity);
        var botUser = (Octokit.User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.User));
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Login))?.SetValue(botUser, "abaci-bot[bot]");
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Type))?.SetValue(botUser, Octokit.AccountType.Bot);
        var legacyBotComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(legacyBotComment, botUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            legacyBotComment,
            "### Rebuild Impact Hold");
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new List<IssueComment> { legacyBotComment });

        var contextWithBotComment = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Edited);
        await ownIdentityModule.ProcessAsync(contextWithBotComment, CancellationToken.None);
        Assert.Empty(contextWithBotComment.PendingComments);
    }

    [Fact]
    public async Task ProcessAsync_WhenBotIdentityLookupFails_FailsClosedAndDoesNotSuppressWithUnverifiedBotMarker()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var failingIdentityProvider = Substitute.For<IBotIdentityProvider>();
        failingIdentityProvider.GetBotLoginAsync(Arg.Any<CancellationToken>())
            .Returns<string>(_ => throw new HttpRequestException("Transient /app failure", null, System.Net.HttpStatusCode.BadGateway));
        var module = CreateModule(dependencyService, options, botIdentity: failingIdentityProvider);

        var unverifiedBotUser = (Octokit.User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.User));
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Login))?.SetValue(unverifiedBotUser, "other-bot[bot]");
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Type))?.SetValue(unverifiedBotUser, Octokit.AccountType.Bot);

        var legacyOnlyComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(legacyOnlyComment, unverifiedBotUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(legacyOnlyComment, "### Rebuild Impact Hold");
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new List<IssueComment> { legacyOnlyComment });

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var contextLegacy = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Synchronize);

        await module.ProcessAsync(contextLegacy, CancellationToken.None);

        // Plain-text legacy heading must NOT suppress when own identity cannot be resolved.
        Assert.Single(contextLegacy.PendingComments);
        Assert.Contains(GovernanceCommentFormatter.RebuildGateCommentMarker, contextLegacy.PendingComments[0].Body);

        var markerComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(markerComment, unverifiedBotUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            markerComment,
            "## abaci-bot Review Notes\n\n" + GovernanceCommentFormatter.RebuildGateCommentMarker);
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new List<IssueComment> { markerComment });

        var contextMarker = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Synchronize);

        await module.ProcessAsync(contextMarker, CancellationToken.None);

        // Fail closed: unverified third-party bot marker also does NOT suppress when own identity cannot be resolved.
        Assert.Single(contextMarker.PendingComments);
        Assert.Contains(GovernanceCommentFormatter.RebuildGateCommentMarker, contextMarker.PendingComments[0].Body);
    }

    [Fact]
    public async Task ProcessAsync_AppModeBareSlugPlainUserGateComment_DoesNotSuppressBotGateComment()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var appIdentity = Substitute.For<IBotIdentityProvider>();
        appIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-spoofapp");
        appIdentity.IsPatMode.Returns(false);
        var module = CreateModule(dependencyService, options, botIdentity: appIdentity);

        var bareSlugUser = (Octokit.User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.User));
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Login))?.SetValue(bareSlugUser, "abaci-spoofapp");
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Type))?.SetValue(bareSlugUser, Octokit.AccountType.User);

        var bareSlugComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(bareSlugComment, bareSlugUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            bareSlugComment,
            "## abaci-bot Review Notes\n\n" + GovernanceCommentFormatter.RebuildGateCommentMarker);

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new List<IssueComment> { bareSlugComment });

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Synchronize);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Single(context.PendingComments);
        Assert.Contains(GovernanceCommentFormatter.RebuildGateCommentMarker, context.PendingComments[0].Body);
    }

    [Fact]
    public async Task ProcessAsync_HumanCommentContainingRebuildGateMarker_DoesNotSuppressBotGateComment()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);

        var humanUser = (Octokit.User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.User));
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Login))?.SetValue(humanUser, "alice");
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Type))?.SetValue(humanUser, Octokit.AccountType.User);

        var humanComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(humanComment, humanUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            humanComment,
            "Quoting bot note: " + GovernanceCommentFormatter.RebuildGateCommentMarker);

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new List<IssueComment> { humanComment });

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Synchronize);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Single(context.PendingComments);
        Assert.Contains(GovernanceCommentFormatter.RebuildGateCommentMarker, context.PendingComments[0].Body);
    }

    [Fact]
    public async Task ProcessAsync_PatUserBotCommentWithMarker_SuppressesDuplicateGateComment()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var pkgOptions = Microsoft.Extensions.Options.Options.Create(new PackageUpdateOptions
        {
            BotPat = "ghp_test_pat",
            BotLogin = "openruyi-bot"
        });
        var module = CreateModule(dependencyService, options, packageUpdateOptions: pkgOptions);

        var patBotUser = (Octokit.User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.User));
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Login))?.SetValue(patBotUser, "openruyi-bot");
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Type))?.SetValue(patBotUser, Octokit.AccountType.User);

        var patBotComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(patBotComment, patBotUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            patBotComment,
            "## abaci-bot Review Notes\n\n" + GovernanceCommentFormatter.RebuildGateCommentMarker);

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new List<IssueComment> { patBotComment });

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Synchronize);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Empty(context.PendingComments);
    }

    [Fact]
    public async Task ProcessAsync_ThirdPartyBotCommentWithMarker_DoesNotSuppressOwnBotGateComment()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("openruyi-bot");
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);

        var thirdPartyBot = (Octokit.User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.User));
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Login))?.SetValue(thirdPartyBot, "dependabot[bot]");
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Type))?.SetValue(thirdPartyBot, Octokit.AccountType.Bot);

        var thirdPartyComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(thirdPartyComment, thirdPartyBot);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            thirdPartyComment,
            "Third-party bot copied: " + GovernanceCommentFormatter.RebuildGateCommentMarker);

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new List<IssueComment> { thirdPartyComment });

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Synchronize);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Single(context.PendingComments);
        Assert.Contains(GovernanceCommentFormatter.RebuildGateCommentMarker, context.PendingComments[0].Body);
    }

    [Fact]
    public async Task ProcessAsync_DefaultAppModeWithDefaultPackageUpdateOptions_WhenIdentityLookupFails_FailsClosedWithoutMarkerFallback()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        // Default PackageUpdateOptions has BotLogin = "aqua-rium" and BotPat = null (App mode).
        var defaultPkgOptions = Microsoft.Extensions.Options.Options.Create(new PackageUpdateOptions());
        var failingIdentityProvider = Substitute.For<IBotIdentityProvider>();
        failingIdentityProvider.GetBotLoginAsync(Arg.Any<CancellationToken>())
            .Returns<string>(_ => throw new HttpRequestException("Transient /app outage", null, System.Net.HttpStatusCode.BadGateway));

        var module = CreateModule(
            dependencyService,
            options,
            botIdentity: failingIdentityProvider,
            packageUpdateOptions: defaultPkgOptions);

        var appBotUser = (Octokit.User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.User));
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Login))?.SetValue(appBotUser, "abaci-bot-test[bot]");
        typeof(Octokit.User).GetProperty(nameof(Octokit.User.Type))?.SetValue(appBotUser, Octokit.AccountType.Bot);

        var markerComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(markerComment, appBotUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(
            markerComment,
            "## abaci-bot Review Notes\n\n" + GovernanceCommentFormatter.RebuildGateCommentMarker);
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new List<IssueComment> { markerComment });

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var contextWithMarker = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Synchronize);

        await module.ProcessAsync(contextWithMarker, CancellationToken.None);

        // Fail closed when live identity lookup fails in App mode (even with default BotLogin="aqua-rium").
        Assert.Single(contextWithMarker.PendingComments);
        Assert.Contains(GovernanceCommentFormatter.RebuildGateCommentMarker, contextWithMarker.PendingComments[0].Body);

        var legacyOnlyComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(legacyOnlyComment, appBotUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(legacyOnlyComment, "### Rebuild Impact Hold");
        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new List<IssueComment> { legacyOnlyComment });

        var contextLegacyOnly = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Synchronize);

        await module.ProcessAsync(contextLegacyOnly, CancellationToken.None);

        // Legacy prose heading without hidden marker still does not suppress during identity outage.
        Assert.Single(contextLegacyOnly.PendingComments);
    }

    [Fact]
    public async Task ProcessAsync_HighImpactOnStagingBranch_DoesNotBlock()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1500).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1500).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(new[] { file }, baseBranch: "staging-24.09");

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.Rebuild1001To2500, context.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.Empty(context.PendingComments);
    }

    [Fact]
    public async Task RpmDependencyService_ZstdMetadataStream_DecompressesAndBuildsGraph()
    {
        var xml = """
        <metadata xmlns="http://linux.duke.edu/metadata/common" xmlns:rpm="http://linux.duke.edu/metadata/rpm">
          <package type="rpm">
            <name>kernel</name>
            <format>
              <rpm:provides>
                <rpm:entry name="kernel-core"/>
              </rpm:provides>
            </format>
          </package>
          <package type="rpm">
            <name>kernel-modules</name>
            <format>
              <rpm:requires>
                <rpm:entry name="kernel-core"/>
              </rpm:requires>
            </format>
          </package>
        </metadata>
        """;

        using var compressor = new ZstdSharp.Compressor();
        var compressedBytes = compressor.Wrap(Encoding.UTF8.GetBytes(xml)).ToArray();
        using var stream = new MemoryStream(compressedBytes);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { CalculationMode = "Transitive" });
        var service = new RpmDependencyService(_httpClientFactory, options);

        await service.LoadMetadataAsync(stream);

        var affected = service.GetAffectedPackages("kernel");
        Assert.Single(affected);
        Assert.Contains("kernel-modules", affected);
    }

    [Fact]
    public async Task RpmDependencyService_ChunkedNonSeekableZstdStream_DetectsMagicAndLoadsMetadata()
    {
        var xml = """
        <metadata xmlns="http://linux.duke.edu/metadata/common" xmlns:rpm="http://linux.duke.edu/metadata/rpm">
          <package type="rpm">
            <name>kernel</name>
            <format>
              <rpm:provides>
                <rpm:entry name="kernel-core"/>
              </rpm:provides>
            </format>
          </package>
          <package type="rpm">
            <name>kernel-modules</name>
            <format>
              <rpm:requires>
                <rpm:entry name="kernel-core"/>
              </rpm:requires>
            </format>
          </package>
        </metadata>
        """;

        using var compressor = new ZstdSharp.Compressor();
        var compressedBytes = compressor.Wrap(Encoding.UTF8.GetBytes(xml)).ToArray();
        using var stream = new OneByteChunkedStream(compressedBytes);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { CalculationMode = "Transitive" });
        var service = new RpmDependencyService(_httpClientFactory, options);

        await service.LoadMetadataAsync(stream);

        var affected = service.GetAffectedPackages("kernel");
        Assert.Single(affected);
        Assert.Contains("kernel-modules", affected);
    }

    private class OneByteChunkedStream : Stream
    {
        private readonly byte[] _data;
        private int _pos;

        public OneByteChunkedStream(byte[] data) => _data = data;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _data.Length || count <= 0) return 0;
            buffer[offset] = _data[_pos++];
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pos >= _data.Length || buffer.Length <= 0) return ValueTask.FromResult(0);
            buffer.Span[0] = _data[_pos++];
            return ValueTask.FromResult(1);
        }
    }

    [Fact]
    public async Task ProcessAsync_ImpactDropsBelowThreshold_RemovesWorkflowBlockedLabel()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        dependencyService.GetAffectedPackages("leafpkg", Arg.Any<int?>())
            .Returns(new HashSet<string> { "dep1" });
        dependencyService.MapAffectedCountToRebuildLabel(1).Returns(GitHubLabels.Rebuild1To10);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);

        var file = CreateFile("SPECS/leafpkg/leafpkg.spec");
        var context = CreateContext(new[] { file }, baseBranch: "main", existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 });

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowBlocked, context.LabelsToRemove);
        Assert.DoesNotContain(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowReadyForReview, context.LabelsToAdd);
        Assert.Empty(context.PendingComments);
    }

    [Fact]
    public async Task ProcessAsync_ImpactDropsBelowThreshold_PreservesInReviewAndUsesInDevForWipOrDraft()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        dependencyService.GetAffectedPackages("leafpkg", Arg.Any<int?>())
            .Returns(new HashSet<string> { "dep1" });
        dependencyService.MapAffectedCountToRebuildLabel(1).Returns(GitHubLabels.Rebuild1To10);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var module = CreateModule(dependencyService, options);
        var file = CreateFile("SPECS/leafpkg/leafpkg.spec");

        var inReviewCtx = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500, GitHubLabels.WorkflowInReview });
        await module.ProcessAsync(inReviewCtx, CancellationToken.None);
        Assert.Contains(GitHubLabels.WorkflowBlocked, inReviewCtx.LabelsToRemove);
        Assert.DoesNotContain(GitHubLabels.WorkflowReadyForReview, inReviewCtx.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.WorkflowInDev, inReviewCtx.LabelsToAdd);

        var draftCtx = CreateContext(
            new[] { file },
            baseBranch: "main",
            isDraft: true,
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 });
        await module.ProcessAsync(draftCtx, CancellationToken.None);
        Assert.Contains(GitHubLabels.WorkflowBlocked, draftCtx.LabelsToRemove);
        Assert.Contains(GitHubLabels.WorkflowInDev, draftCtx.LabelsToAdd);
    }

    [Fact]
    public async Task ProcessAsync_RetargetFromRollingToLts_ClearsWorkflowBlockedLabel()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1500).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1500).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001, TargetBranchToBlock = "Rolling" });
        var module = CreateModule(dependencyService, options);

        var file = CreateFile("SPECS/glibc/glibc.spec");
        // PR was previously blocked on main (Rolling), then retargeted to LTS branch via Edited action without new commits
        var context = CreateContext(
            new[] { file },
            baseBranch: "lts-24.03",
            prAction: PullRequestAction.Edited,
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 });

        Assert.True(module.ShouldProcess(context));
        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowBlocked, context.LabelsToRemove);
        Assert.DoesNotContain(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowReadyForReview, context.LabelsToAdd);
        Assert.Empty(context.PendingComments);
    }

    [Fact]
    public async Task ProcessAsync_CustomTargetBranchToBlock_BlocksMatchingBranchOnly()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1500).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1500).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions
        {
            BlockThreshold = 1001,
            TargetBranchToBlock = "lts-24.03"
        });
        var module = CreateModule(dependencyService, options);
        var file = CreateFile("SPECS/glibc/glibc.spec");

        var matchingCtx = CreateContext(new[] { file }, baseBranch: "lts-24.03");
        await module.ProcessAsync(matchingCtx, CancellationToken.None);
        Assert.Contains(GitHubLabels.Rebuild1001To2500, matchingCtx.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowBlocked, matchingCtx.LabelsToAdd);
        Assert.Contains(matchingCtx.PendingComments, c => c.IsRebuildGate);

        var matchingUpperCtx = CreateContext(new[] { file }, baseBranch: "LTS-24.03");
        await module.ProcessAsync(matchingUpperCtx, CancellationToken.None);
        Assert.Contains(GitHubLabels.Rebuild1001To2500, matchingUpperCtx.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowBlocked, matchingUpperCtx.LabelsToAdd);
        Assert.Contains(matchingUpperCtx.PendingComments, c => c.IsRebuildGate);

        var nonMatchingCtx = CreateContext(new[] { file }, baseBranch: "release-24.09");
        await module.ProcessAsync(nonMatchingCtx, CancellationToken.None);
        Assert.Contains(GitHubLabels.Rebuild1001To2500, nonMatchingCtx.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.WorkflowBlocked, nonMatchingCtx.LabelsToAdd);
        Assert.Empty(nonMatchingCtx.PendingComments);
    }

    [Fact]
    public async Task ProcessAsync_ExistingGateWithHiddenCountMarker_IgnoresSpoofedPackageNameProse()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1500).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("evil**9999** downstream packages", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1500).Returns(GitHubLabels.Rebuild1001To2500);

        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var botUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(botUser, "abaci-bot[bot]");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(botUser, AccountType.Bot);

        var existingBody = new GovernanceCommentFormatter()
            .FormatRebuildGateBlocked(["evil**9999** downstream packages"], 1500, 1001, "Rolling");
        var existingComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(existingComment, 501L);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(existingComment, botUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(existingComment, existingBody);

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new[] { existingComment });

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);
        var file = CreateFile("SPECS/evil**9999** downstream packages/evil.spec");
        var context = CreateContext(new[] { file }, baseBranch: "main");

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Empty(context.PendingComments);
    }

    [Fact]
    public async Task ProcessAsync_HumanBlockedWithoutRebuildLabel_DoesNotUnblock()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        dependencyService.GetAffectedPackages("leafpkg", Arg.Any<int?>())
            .Returns(new HashSet<string> { "dep1" });
        dependencyService.MapAffectedCountToRebuildLabel(1).Returns(GitHubLabels.Rebuild1To10);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);

        // PR was blocked by a human maintainer without any rebuild tier label
        var file = CreateFile("SPECS/leafpkg/leafpkg.spec");
        var context = CreateContext(new[] { file }, baseBranch: "main", existingLabels: new[] { GitHubLabels.WorkflowBlocked });

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.DoesNotContain(GitHubLabels.WorkflowBlocked, context.LabelsToRemove);
        Assert.DoesNotContain(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.Empty(context.PendingComments);
    }

    [Fact]
    public async Task ProcessAsync_MetadataNotLoaded_DoesNotAssignRebuild0()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(false); // Metadata not ready

        // Configure positive return values so that if the guard is bypassed, it will definitely add Rebuild1To10
        dependencyService.GetAffectedPackages("pkg", Arg.Any<int?>())
            .Returns(new HashSet<string> { "dep1", "dep2" });
        dependencyService.MapAffectedCountToRebuildLabel(2)
            .Returns(GitHubLabels.Rebuild1To10);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);

        var file = CreateFile("SPECS/pkg/pkg.spec");
        var context = CreateContext(new[] { file }, baseBranch: "main");

        await module.ProcessAsync(context, CancellationToken.None);

        // Fail-safe: No Rebuild:* labels should be added when metadata is missing
        Assert.DoesNotContain(context.LabelsToAdd, l => l.StartsWith("Rebuild:"));
        Assert.DoesNotContain(GitHubLabels.Rebuild1To10, context.LabelsToAdd);
    }

    [Fact]
    public async Task ProcessAsync_AllSpecsRemoved_UnblocksOnlyIfPreviouslyCarriedBlockingRebuild()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var module = CreateModule(dependencyService, options, botIdentity: botIdentity);

        // Case 1: PR previously carried Rebuild: 1001-2500 and Workflow: Blocked; all specs now removed
        var context1 = CreateContext(
            Array.Empty<PullRequestFile>(),
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 });

        await module.ProcessAsync(context1, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowBlocked, context1.LabelsToRemove);
        Assert.Contains(GitHubLabels.Rebuild1001To2500, context1.LabelsToRemove);

        // Case 2: PR previously carried Rebuild: 0 and Workflow: Blocked (e.g. human block); all specs now removed
        var context2 = CreateContext(
            Array.Empty<PullRequestFile>(),
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild0 });

        await module.ProcessAsync(context2, CancellationToken.None);

        Assert.DoesNotContain(GitHubLabels.WorkflowBlocked, context2.LabelsToRemove);
        Assert.Contains(GitHubLabels.Rebuild0, context2.LabelsToRemove);
    }

    [Fact]
    public async Task RpmDependencyService_ScriptletPathsLikeBinSh_AreExcludedFromDAG()
    {
        var xml = """
        <metadata xmlns="http://linux.duke.edu/metadata/common" xmlns:rpm="http://linux.duke.edu/metadata/rpm">
          <package type="rpm">
            <name>bash</name>
            <format>
              <rpm:provides>
                <rpm:entry name="/bin/sh"/>
                <rpm:entry name="/bin/bash"/>
              </rpm:provides>
            </format>
          </package>
          <package type="rpm">
            <name>myapp</name>
            <format>
              <rpm:requires>
                <rpm:entry name="/bin/sh"/>
              </rpm:requires>
            </format>
          </package>
        </metadata>
        """;

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { CalculationMode = "Transitive" });
        var service = new RpmDependencyService(_httpClientFactory, options);

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(xml));
        await service.LoadMetadataAsync(ms, isGzipped: false);

        // myapp requires /bin/sh which is a scriptlet interpreter path, not a rebuild dependency
        var affectedByBash = service.GetAffectedPackages("bash");
        Assert.Empty(affectedByBash);
    }

    [Fact]
    public void ExtractPrimaryLocationFromRepomd_ValidRepomdXml_ExtractsPrimaryLocationHref()
    {
        var repomdXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <repomd xmlns="http://linux.duke.edu/metadata/repo">
          <data type="other">
            <location href="repodata/other.xml.gz"/>
          </data>
          <data type="primary">
            <location href="repodata/cc770dc7d453b304ee20d67373e4b033323267ed7ba33069583d97ac2cf1a5d5-primary.xml.gz"/>
            <timestamp>1728900000</timestamp>
          </data>
          <data type="filelists">
            <location href="repodata/filelists.xml.gz"/>
          </data>
        </repomd>
        """;

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(repomdXml));
        var href = RpmDependencyService.ExtractPrimaryLocationFromRepomd(stream);

        Assert.Equal("repodata/cc770dc7d453b304ee20d67373e4b033323267ed7ba33069583d97ac2cf1a5d5-primary.xml.gz", href);
    }

    [Fact]
    public async Task ResolveEffectivePrimaryUrlAsync_ConfiguredWithRepomd_ResolvesFullPrimaryUrl()
    {
        var repomdXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <repomd xmlns="http://linux.duke.edu/metadata/repo">
          <data type="primary">
            <location href="repodata/1234abcd-primary.xml.gz"/>
          </data>
        </repomd>
        """;

        var handler = new HttpHandlerStub(req =>
        {
            if (req.RequestUri!.ToString().EndsWith("repomd.xml"))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(repomdXml, Encoding.UTF8, "application/xml")
                };
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });

        var client = new HttpClient(handler);
        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions());
        var service = new RpmDependencyService(_httpClientFactory, options);

        var resolved = await service.ResolveEffectivePrimaryUrlAsync(
            client,
            "https://repo.openeuler.org/openEuler-24.03-LTS/OS/x86_64/repodata/repomd.xml",
            CancellationToken.None);

        Assert.Equal("https://repo.openeuler.org/openEuler-24.03-LTS/OS/x86_64/repodata/1234abcd-primary.xml.gz", resolved);
    }

    [Fact]
    public async Task ResolveEffectivePrimaryUrlAsync_HashedPrimaryReturns404_FallsBackToRepomd()
    {
        var repomdXml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <repomd xmlns="http://linux.duke.edu/metadata/repo">
          <data type="primary">
            <location href="repodata/new-primary.xml.gz"/>
          </data>
        </repomd>
        """;

        var handler = new HttpHandlerStub(req =>
        {
            if (req.RequestUri!.ToString().Contains("old-primary.xml.gz"))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
            }
            if (req.RequestUri!.ToString().EndsWith("repomd.xml"))
            {
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(repomdXml, Encoding.UTF8, "application/xml")
                };
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        });

        var client = new HttpClient(handler);
        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions());
        var service = new RpmDependencyService(_httpClientFactory, options);

        var resolved = await service.ResolveEffectivePrimaryUrlAsync(
            client,
            "https://repo.openeuler.org/openEuler-24.03-LTS/OS/x86_64/repodata/old-primary.xml.gz",
            CancellationToken.None);

        Assert.Equal("https://repo.openeuler.org/openEuler-24.03-LTS/OS/x86_64/repodata/new-primary.xml.gz", resolved);
    }

    [Fact]
    public async Task RefreshMetadataAsync_EmptyOptions_ReturnsFalseSafely()
    {
        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions
        {
            LocalCachePath = null,
            PrimaryXmlUrl = null
        });
        var service = new RpmDependencyService(_httpClientFactory, options);

        var result = await service.RefreshMetadataAsync(CancellationToken.None);
        Assert.False(result);
    }

    [Fact]
    public async Task RefreshMetadataAsync_WithValidLocalGzipCache_LoadsSuccessfully()
    {
        var xml = """
        <metadata xmlns="http://linux.duke.edu/metadata/common" xmlns:rpm="http://linux.duke.edu/metadata/rpm">
          <package type="rpm">
            <name>local-pkg-a</name>
            <format>
              <rpm:provides><rpm:entry name="liblocala.so.1"/></rpm:provides>
            </format>
          </package>
        </metadata>
        """;

        var tempGz = Path.Combine(Path.GetTempPath(), $"test-cache-{Guid.NewGuid():N}.xml.gz");
        try
        {
            using (var fs = File.Create(tempGz))
            using (var gz = new GZipStream(fs, CompressionMode.Compress))
            {
                var bytes = Encoding.UTF8.GetBytes(xml);
                await gz.WriteAsync(bytes);
            }

            var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions
            {
                LocalCachePath = tempGz
            });
            var service = new RpmDependencyService(_httpClientFactory, options);

            var success = await service.RefreshMetadataAsync(CancellationToken.None);
            Assert.True(success);
            Assert.Contains(GitHubLabels.Rebuild0, service.MapAffectedCountToRebuildLabel(0));
        }
        finally
        {
            if (File.Exists(tempGz)) File.Delete(tempGz);
        }
    }

    [Fact]
    public async Task RefreshMetadataAsync_WithCorruptLocalCache_CatchesAndFallsThrough()
    {
        var tempCorrupt = Path.Combine(Path.GetTempPath(), $"test-corrupt-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(tempCorrupt, "corrupt non-xml data");

            var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions
            {
                LocalCachePath = tempCorrupt,
                PrimaryXmlUrl = null
            });
            var service = new RpmDependencyService(_httpClientFactory, options);

            var success = await service.RefreshMetadataAsync(CancellationToken.None);
            Assert.False(success);
        }
        finally
        {
            if (File.Exists(tempCorrupt)) File.Delete(tempCorrupt);
        }
    }

    [Fact]
    public async Task LoadMetadataAsync_EmptyXmlNoPackages_ThrowsInvalidDataException()
    {
        var emptyXml = """
        <metadata xmlns="http://linux.duke.edu/metadata/common" xmlns:rpm="http://linux.duke.edu/metadata/rpm" packages="0">
        </metadata>
        """;

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions());
        var service = new RpmDependencyService(_httpClientFactory, options);

        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(emptyXml));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.LoadMetadataAsync(ms, isGzipped: false));
    }

    [Fact]
    public async Task RefreshMetadataAsync_EmptyPackagesLocalCache_ReturnsFalseAndMetadataNotLoaded()
    {
        var emptyXml = """
        <metadata xmlns="http://linux.duke.edu/metadata/common" xmlns:rpm="http://linux.duke.edu/metadata/rpm" packages="0">
        </metadata>
        """;

        var tempEmpty = Path.Combine(Path.GetTempPath(), $"test-empty-{Guid.NewGuid():N}.xml");
        try
        {
            await File.WriteAllTextAsync(tempEmpty, emptyXml);

            var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions
            {
                LocalCachePath = tempEmpty,
                PrimaryXmlUrl = null
            });
            var service = new RpmDependencyService(_httpClientFactory, options);

            var success = await service.RefreshMetadataAsync(CancellationToken.None);
            Assert.False(success);

            // Metadata must NOT be marked as loaded
            Assert.False(service.IsMetadataLoaded);
            Assert.Null(service.GetPackageLocation("pkg-a"));
        }
        finally
        {
            if (File.Exists(tempEmpty)) File.Delete(tempEmpty);
        }
    }

    [Fact]
    public async Task RefreshMetadataAsync_WithRemoteUrl_SuccessLoadsMetadata()
    {
        var xml = """
        <metadata xmlns="http://linux.duke.edu/metadata/common" xmlns:rpm="http://linux.duke.edu/metadata/rpm">
          <package type="rpm">
            <name>remote-pkg-x</name>
            <format>
              <rpm:provides><rpm:entry name="libremotex.so.1"/></rpm:provides>
            </format>
          </package>
        </metadata>
        """;

        var handler = new HttpHandlerStub(req =>
            new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(xml, Encoding.UTF8, "application/xml")
            });

        var client = new HttpClient(handler);
        var clientFactory = Substitute.For<IHttpClientFactory>();
        clientFactory.CreateClient("RpmMetadataClient").Returns(client);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions
        {
            LocalCachePath = null,
            PrimaryXmlUrl = "https://repo.example.org/primary.xml"
        });
        var service = new RpmDependencyService(clientFactory, options);

        var success = await service.RefreshMetadataAsync(CancellationToken.None);
        Assert.True(success);
    }

    [Fact]
    public async Task RefreshMetadataAsync_WithRemoteUrl_HttpError_ReturnsFalse()
    {
        var handler = new HttpHandlerStub(req =>
            new HttpResponseMessage(System.Net.HttpStatusCode.InternalServerError));

        var client = new HttpClient(handler);
        var clientFactory = Substitute.For<IHttpClientFactory>();
        clientFactory.CreateClient("RpmMetadataClient").Returns(client);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions
        {
            LocalCachePath = null,
            PrimaryXmlUrl = "https://repo.example.org/primary.xml"
        });
        var service = new RpmDependencyService(clientFactory, options);

        var success = await service.RefreshMetadataAsync(CancellationToken.None);
        Assert.False(success);
    }

    [Fact]
    public async Task LoadMetadataAsync_MultiArchPackages_ResolvesExactArchitectureAndFallback()
    {
        var xml = """
        <metadata xmlns="http://linux.duke.edu/metadata/common" xmlns:rpm="http://linux.duke.edu/metadata/rpm">
          <package type="rpm">
            <name>pcre2</name>
            <arch>x86_64</arch>
            <location href="Packages/pcre2-10.42-1.x86_64.rpm"/>
            <format>
              <rpm:provides><rpm:entry name="libpcre2-8.so.0"/></rpm:provides>
            </format>
          </package>
          <package type="rpm">
            <name>pcre2</name>
            <arch>riscv64</arch>
            <location href="Packages/pcre2-10.42-1.riscv64.rpm"/>
            <format>
              <rpm:provides><rpm:entry name="libpcre2-8.so.0"/></rpm:provides>
            </format>
          </package>
          <package type="rpm">
            <name>shared-doc</name>
            <arch>noarch</arch>
            <location href="Packages/shared-doc-1.0.noarch.rpm"/>
          </package>
        </metadata>
        """;

        using var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));
        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions());
        var service = new RpmDependencyService(_httpClientFactory, options);

        await service.LoadMetadataAsync(ms, isGzipped: false);

        Assert.True(service.IsMetadataLoaded);
        Assert.Equal("Packages/pcre2-10.42-1.riscv64.rpm", service.GetPackageLocation("pcre2", "riscv64"));
        Assert.Equal("Packages/pcre2-10.42-1.x86_64.rpm", service.GetPackageLocation("pcre2", "x86_64"));
        Assert.Equal("Packages/pcre2-10.42-1.riscv64.rpm", service.GetPackageLocation("pcre2"));
        Assert.Equal("Packages/shared-doc-1.0.noarch.rpm", service.GetPackageLocation("shared-doc", "riscv64"));
        Assert.Equal("Packages/shared-doc-1.0.noarch.rpm", service.GetPackageLocation("shared-doc"));
        Assert.Null(service.GetPackageLocation("non-existent", "riscv64"));
    }

    [Fact]
    public async Task ProcessAsync_HighImpactWithReferenceLinks_IncludesAllSeeAlsoLinks()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        const string guideUrl1 = "https://openruyi.org/docs/guide/build-platform-tips";
        const string guideUrl2 = "https://build.openruyi.cn/";
        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions
        {
            BlockThreshold = 1001,
            DocumentationLinks = new List<DocumentationLink>
            {
                new() { Title = "OBS Reverse-Dependency Guide", Url = guideUrl1 },
                new() { Title = "openRuyi OBS Portal", Url = guideUrl2 }
            }
        });
        var module = CreateModule(dependencyService, options);

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(new[] { file }, baseBranch: "main");

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.Single(context.PendingComments);
        Assert.True(context.PendingComments[0].IncludeGeneralDocs);
        Assert.Equal(options.Value.DocumentationLinks, context.PendingComments[0].DocumentationLinks);
        Assert.DoesNotContain("**See also**:", context.PendingComments[0].Body);
    }

    [Theory]
    [InlineData(RebuildVerificationState.ManualVerificationRequired)]
    [InlineData(RebuildVerificationState.Pending)]
    [InlineData(RebuildVerificationState.Failed)]
    public async Task ProcessAsync_CustomVerificationOrchestratorNonPassedStates_KeepMergeBlocked(RebuildVerificationState state)
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var orchestrator = Substitute.For<IRebuildVerificationOrchestrator>();
        orchestrator.RequestVerificationAsync(Arg.Any<RebuildVerificationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RebuildVerificationResult(
                State: state,
                AdvisoryComment: $"Status: {state}",
                TrackingUrl: "https://build.openruyi.cn/project/show/home:bot:pr-1"));

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var module = CreateModule(dependencyService, options, orchestrator);

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(new[] { file }, baseBranch: "main");

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.DoesNotContain(GitHubLabels.WorkflowBlocked, context.LabelsToRemove);
        Assert.Contains(context.PendingComments, c => c.Body == $"Status: {state}");
    }

    [Fact]
    public async Task ProcessAsync_CustomVerificationOrchestratorPassed_UnblocksAndPostsAdvisory()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var orchestrator = Substitute.For<IRebuildVerificationOrchestrator>();
        orchestrator.RequestVerificationAsync(Arg.Any<RebuildVerificationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RebuildVerificationResult(
                State: RebuildVerificationState.Passed,
                AdvisoryComment: "OBS automated verification passed.",
                TrackingUrl: "https://build.openruyi.cn/project/show/home:bot:pr-1"));

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var module = CreateModule(dependencyService, options, orchestrator);

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 });

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.DoesNotContain(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.Contains(GitHubLabels.WorkflowBlocked, context.LabelsToRemove);
        Assert.Contains(context.PendingComments, c => c.Body == "OBS automated verification passed." && !c.IncludeGeneralDocs);
    }

    [Fact]
    public async Task ProcessAsync_CustomVerificationOrchestratorBlockedWithoutComment_DoesNotAddEmptyComment()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var orchestrator = Substitute.For<IRebuildVerificationOrchestrator>();
        orchestrator.RequestVerificationAsync(Arg.Any<RebuildVerificationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RebuildVerificationResult(State: RebuildVerificationState.ManualVerificationRequired, AdvisoryComment: null));

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var module = CreateModule(dependencyService, options, orchestrator);

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(new[] { file }, baseBranch: "main");

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.Empty(context.PendingComments);
    }

    [Fact]
    public void Constructor_NullDependencies_ThrowsArgumentNullException()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions());
        var orchestrator = Substitute.For<IRebuildVerificationOrchestrator>();

        Assert.Throws<ArgumentNullException>(() => new RebuildImpactModule(null!, options, orchestrator));
        Assert.Throws<ArgumentNullException>(() => new RebuildImpactModule(dependencyService, null!, orchestrator));
        Assert.Throws<ArgumentNullException>(() => new RebuildImpactModule(dependencyService, options, null!));
    }

    [Fact]
    public async Task ProcessAsync_AlreadyBlocked_FailedTransitionPostsNewAdvisory_WhileNullAdvisorySuppresses()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1200).Returns(GitHubLabels.Rebuild1001To2500);

        var orchestrator = Substitute.For<IRebuildVerificationOrchestrator>();
        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var module = CreateModule(dependencyService, options, orchestrator);
        var file = CreateFile("SPECS/glibc/glibc.spec");

        // 1. State transition to Failed with non-null AdvisoryComment posts status update even when Workflow: Blocked is already present
        orchestrator.RequestVerificationAsync(Arg.Any<RebuildVerificationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RebuildVerificationResult(
                State: RebuildVerificationState.Failed,
                AdvisoryComment: "Automated OBS verification failed for downstream package foo."));

        var blockedContext = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 });

        await module.ProcessAsync(blockedContext, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowBlocked, blockedContext.LabelsToAdd);
        Assert.Single(blockedContext.PendingComments);
        Assert.Contains("Automated OBS verification failed", blockedContext.PendingComments[0].Body);

        // 2. Subsequent Pending/Failed poll with unchanged state returns null AdvisoryComment and posts nothing
        orchestrator.RequestVerificationAsync(Arg.Any<RebuildVerificationRequest>(), Arg.Any<CancellationToken>())
            .Returns(new RebuildVerificationResult(State: RebuildVerificationState.Pending, AdvisoryComment: null));

        var unchangedContext = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 });

        await module.ProcessAsync(unchangedContext, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowBlocked, unchangedContext.LabelsToAdd);
        Assert.Empty(unchangedContext.PendingComments);
    }

    [Fact]
    public async Task ProcessAsync_PassesPreferredLocaleToVerificationOrchestrator_AndEmitsChineseGateComment()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var largeSet = Enumerable.Range(1, 1500).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(largeSet);
        dependencyService.MapAffectedCountToRebuildLabel(1500).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var orchestrator = new ManualGuideRebuildVerificationOrchestrator(new GovernanceCommentFormatter(), options);
        var module = new RebuildImpactModule(dependencyService, options, orchestrator);

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(new[] { file }, baseBranch: "main");
        context.PreferredLocale = "zh";

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Contains(GitHubLabels.WorkflowBlocked, context.LabelsToAdd);
        Assert.Single(context.PendingComments);
        Assert.Contains("Rebuild 影响范围暂缓合并", context.PendingComments[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProcessAsync_BlockedPrWithChangedAffectedCount_PostsUpdatedAdvisory()
    {
        var dependencyService = Substitute.For<IRpmDependencyService>();
        dependencyService.IsMetadataLoaded.Returns(true);
        var updatedSet = Enumerable.Range(1, 2200).Select(i => $"pkg-{i}").ToHashSet();
        dependencyService.GetAffectedPackages("glibc", Arg.Any<int?>()).Returns(updatedSet);
        dependencyService.MapAffectedCountToRebuildLabel(2200).Returns(GitHubLabels.Rebuild1001To2500);

        var options = Microsoft.Extensions.Options.Options.Create(new RebuildImpactOptions { BlockThreshold = 1001 });
        var botIdentity = Substitute.For<IBotIdentityProvider>();
        botIdentity.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        var orchestrator = new ManualGuideRebuildVerificationOrchestrator(new GovernanceCommentFormatter(), options);
        var module = new RebuildImpactModule(dependencyService, options, orchestrator, botIdentity: botIdentity);

        var formatter = new GovernanceCommentFormatter();
        var oldBody = formatter.FormatRebuildGateBlocked(new[] { "glibc" }, 1500, 1001, "Rolling");
        var existingComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        var botUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(botUser, "abaci-bot[bot]");
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(botUser, AccountType.Bot);
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(existingComment, botUser);
        typeof(IssueComment).GetProperty(nameof(IssueComment.Body))?.SetValue(existingComment, oldBody);

        _gitHub.GetIssueCommentsAsync("openRuyi-Project", "openRuyi", 55, Arg.Any<CancellationToken>())
            .Returns(new List<IssueComment> { existingComment });

        var file = CreateFile("SPECS/glibc/glibc.spec");
        var context = CreateContext(
            new[] { file },
            baseBranch: "main",
            existingLabels: new[] { GitHubLabels.WorkflowBlocked, GitHubLabels.Rebuild1001To2500 },
            prAction: PullRequestAction.Synchronize);

        await module.ProcessAsync(context, CancellationToken.None);

        Assert.Single(context.PendingComments);
        Assert.Contains("**2200**", context.PendingComments[0].Body, StringComparison.Ordinal);
        Assert.False(context.Items.ContainsKey(RebuildImpactModule.RebuildGateCommentConfirmedOnRemoteItemKey));
    }

    private sealed class HttpHandlerStub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public HttpHandlerStub(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_handler(request));
        }
    }
}


