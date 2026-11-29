using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using abaci_bot.Services;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Octokit;
using Xunit;

namespace abaci_bot.Tests;

public class GitHubServiceTests
{
    private static (string privateKeyPem, RSA rsa) GenerateRsaKeyPair()
    {
        var rsa = RSA.Create(2048);
        return (rsa.ExportRSAPrivateKeyPem(), rsa);
    }

    private static (GitHubService service, IGitHubClient client) CreateTestService(
        string privateKeyPem,
        int appId = 123456,
        long installationId = 789012,
        ILogger<GitHubService>? logger = null)
    {
        var client = Substitute.For<IGitHubClient>();
        var connection = Substitute.For<IConnection>();
        client.Connection.Returns(connection);

        var appsClient = Substitute.For<IGitHubAppsClient>();
        client.GitHubApps.Returns(appsClient);

        var tokenResponse = CreateInstallationToken("test-installation-token", DateTimeOffset.UtcNow.AddHours(1));
        appsClient.CreateInstallationToken(Arg.Any<long>()).Returns(Task.FromResult(tokenResponse));

        var service = new GitHubService(appId, privateKeyPem, installationId, client, logger);
        return (service, client);
    }

    private static ApiInfo CreateMockApiInfo(int remaining)
    {
        var rateLimit = (RateLimit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RateLimit));
        typeof(RateLimit).GetProperty(nameof(RateLimit.Remaining))?.SetValue(rateLimit, remaining);

        var apiInfo = (ApiInfo)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ApiInfo));
        typeof(ApiInfo).GetProperty(nameof(ApiInfo.RateLimit))?.SetValue(apiInfo, rateLimit);
        return apiInfo;
    }

    private static AccessToken CreateInstallationToken(string token, DateTimeOffset expiresAt)
    {
        // Octokit.AccessToken has internal or private setters, create via uninitialized object or reflection
        var inst = (AccessToken)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(AccessToken));
        typeof(AccessToken).GetProperty(nameof(AccessToken.Token))?.SetValue(inst, token);
        typeof(AccessToken).GetProperty(nameof(AccessToken.ExpiresAt))?.SetValue(inst, expiresAt);
        return inst;
    }

    [Fact]
    public void PublicConstructorInstantiatesSuccessfully()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var service = new GitHubService(12345, pem, 67890);
        Assert.NotNull(service);
    }

    [Fact]
    public async Task EnsureAuthenticatedAsyncGeneratesValidJwtAndFetchesInstallationToken()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem, appId: 9999, installationId: 5555);

        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);
        prClient.Files("owner", "repo", 1).Returns(Task.FromResult<IReadOnlyList<PullRequestFile>>(Array.Empty<PullRequestFile>()));

        await service.GetPullRequestFilesAsync("owner", "repo", 1);

        await client.GitHubApps.Received(1).CreateInstallationToken(5555);
        Assert.NotNull(client.Connection.Credentials);
        Assert.Equal("test-installation-token", client.Connection.Credentials.Password);

        // Calling a second time within 5 minutes should NOT generate JWT or request token again
        await service.GetPullRequestFilesAsync("owner", "repo", 1);
        await client.GitHubApps.Received(1).CreateInstallationToken(5555);
    }

    [Fact]
    public async Task GitHubService_UsesConfiguredInstallationId_AndReusesValidToken()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem, appId: 9999, installationId: 1000);

        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);
        prClient.Files("owner", "repo", 1).Returns(Task.FromResult<IReadOnlyList<PullRequestFile>>(Array.Empty<PullRequestFile>()));

        // First call with installation 1000
        await service.GetPullRequestFilesAsync("owner", "repo", 1);
        await client.GitHubApps.Received(1).CreateInstallationToken(1000);

        // Subsequent call reuses the cached token
        await service.GetPullRequestFilesAsync("owner", "repo", 1);
        await client.GitHubApps.Received(1).CreateInstallationToken(1000);
    }

    [Fact]
    public async Task EnsureAuthenticatedAsync_ConcurrentCallers_UsesDoubleCheckedLockingToPreventDuplicateTokenCreation()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem, appId: 9999, installationId: 1000);

        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);
        prClient.Files("owner", "repo", 1).Returns(Task.FromResult<IReadOnlyList<PullRequestFile>>(Array.Empty<PullRequestFile>()));

        // Run 10 concurrent requests simultaneously when cache is cold
        var tasks = Enumerable.Range(0, 10)
            .Select(_ => service.GetPullRequestFilesAsync("owner", "repo", 1))
            .ToArray();

        await Task.WhenAll(tasks);

        // Exactly 1 installation token should be generated thanks to double-checked lock
        await client.GitHubApps.Received(1).CreateInstallationToken(1000);
    }

    [Fact]
    public async Task GetPullRequestFilesAsyncReturnsFiles()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);
        var expectedFiles = new List<PullRequestFile>();
        prClient.Files("owner", "repo", 42).Returns(Task.FromResult<IReadOnlyList<PullRequestFile>>(expectedFiles));

        var result = await service.GetPullRequestFilesAsync("owner", "repo", 42);

        Assert.Same(expectedFiles, result);
        await prClient.Received(1).Files("owner", "repo", 42);
    }

    [Fact]
    public async Task GetPullRequestAuthorEmailAsyncWithCommitsReturnsLatestAuthorEmail()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);

        var commit1 = CreatePullRequestCommit("old@example.com");
        var commit2 = CreatePullRequestCommit("latest@example.com");
        IReadOnlyList<PullRequestCommit> commits = new[] { commit1, commit2 };

        prClient.Commits("owner", "repo", 10).Returns(Task.FromResult(commits));

        var email = await service.GetPullRequestAuthorEmailAsync("owner", "repo", 10);

        Assert.Equal("latest@example.com", email);
    }

    [Fact]
    public async Task GetPullRequestAuthorEmailAsyncWithEmptyCommitsReturnsNull()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);

        IReadOnlyList<PullRequestCommit> commits = Array.Empty<PullRequestCommit>();
        prClient.Commits("owner", "repo", 10).Returns(Task.FromResult(commits));

        var email = await service.GetPullRequestAuthorEmailAsync("owner", "repo", 10);

        Assert.Null(email);
    }

    [Fact]
    public async Task GetFileContentAsyncReturnsDecodedUtf8String()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var repoClient = Substitute.For<IRepositoriesClient>();
        var contentClient = Substitute.For<IRepositoryContentsClient>();
        client.Repository.Returns(repoClient);
        repoClient.Content.Returns(contentClient);

        var bytes = Encoding.UTF8.GetBytes("BuildSystem: autotools\nName: test");
        contentClient.GetRawContentByRef("owner", "repo", "SPECS/test.spec", "sha-123")
            .Returns(Task.FromResult(bytes));

        var content = await service.GetFileContentAsync("owner", "repo", "SPECS/test.spec", "sha-123");

        Assert.Equal("BuildSystem: autotools\nName: test", content);
    }

    [Fact]
    public async Task AddLabelsAsyncCallsIssuesLabelsAddToIssue()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        var issueLabelsClient = Substitute.For<IIssuesLabelsClient>();
        client.Issue.Returns(issueClient);
        issueClient.Labels.Returns(issueLabelsClient);

        await service.AddLabelsAsync("owner", "repo", 100, new[] { "label1", "label2" });

        await issueLabelsClient.Received(1).AddToIssue("owner", "repo", 100, Arg.Is<string[]>(l => l.SequenceEqual(new[] { "label1", "label2" })));
    }

    [Fact]
    public async Task RemoveLabelAsyncCallsRemoveFromIssue()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        var issueLabelsClient = Substitute.For<IIssuesLabelsClient>();
        client.Issue.Returns(issueClient);
        issueClient.Labels.Returns(issueLabelsClient);

        await service.RemoveLabelAsync("owner", "repo", 100, "label1");

        await issueLabelsClient.Received(1).RemoveFromIssue("owner", "repo", 100, "label1");
    }

    [Fact]
    public async Task RemoveLabelAsyncSwallowsNotFoundException()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        var issueLabelsClient = Substitute.For<IIssuesLabelsClient>();
        client.Issue.Returns(issueClient);
        issueClient.Labels.Returns(issueLabelsClient);

        issueLabelsClient.RemoveFromIssue("owner", "repo", 100, "label1")
            .Returns(Task.FromException<IReadOnlyList<Label>>(new NotFoundException("Label not found", System.Net.HttpStatusCode.NotFound)));

        var exception = await Record.ExceptionAsync(() =>
            service.RemoveLabelAsync("owner", "repo", 100, "label1"));

        Assert.Null(exception);
    }

    [Fact]
    public async Task GetTeamMembersAsync_PreservesOriginalCasing_WithCaseInsensitiveComparer()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var orgClient = Substitute.For<IOrganizationsClient>();
        var teamsClient = Substitute.For<ITeamsClient>();
        client.Organization.Returns(orgClient);
        orgClient.Team.Returns(teamsClient);

        var team = CreateTeam(999, "captains");
        teamsClient.GetByName("owner", "captains").Returns(Task.FromResult(team));

        var user1 = CreateUser("CaptainAlice");
        var user2 = CreateUser("CAPTAINBOB");
        IReadOnlyList<User> members = new[] { user1, user2 };
        teamsClient.GetAllMembers(999).Returns(Task.FromResult(members));

        var result = await service.GetTeamMembersAsync("owner", "Captains");

        // Verifies case-insensitive lookup
        Assert.Contains("CaptainAlice", result);
        Assert.Contains("captainalice", result);
        Assert.Contains("captainbob", result);
        Assert.Contains("CAPTAINBOB", result);
        Assert.Equal(2, result.Count);

        // Verify original casing preservation
        Assert.Contains(result, m => m == "CaptainAlice");
        Assert.Contains(result, m => m == "CAPTAINBOB");

        // Verify that raw elements preserved their original casing
        var rawList = result.ToList();
        Assert.Contains("CaptainAlice", rawList);
        Assert.Contains("CAPTAINBOB", rawList);
    }

    [Fact]
    public async Task SearchStaleCandidatesAsync_QueriesIssuesWithPagination()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var searchClient = Substitute.For<ISearchClient>();
        client.Search.Returns(searchClient);

        var issue1 = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
        typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(issue1, 101);

        var searchResult = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(searchResult, new List<Issue> { issue1 });
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.TotalCount))?.SetValue(searchResult, 1);

        searchClient.SearchIssues(Arg.Any<SearchIssuesRequest>()).Returns(Task.FromResult(searchResult));

        var candidates = await service.SearchStaleCandidatesAsync("owner", "repo", DateTimeOffset.UtcNow, isPr: false, "-label:\"Status: Stale\"");

        Assert.Single(candidates);
        Assert.Equal(101, candidates[0].Number);
    }

    [Fact]
    public async Task CloseIssueAsync_UpdatesStateToClosed()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        client.Issue.Returns(issueClient);

        await service.CloseIssueAsync("owner", "repo", 202);

        await issueClient.Received(1).Update("owner", "repo", 202, Arg.Is<IssueUpdate>(u => u.State == ItemState.Closed));
    }

    [Fact]
    public async Task CreateCommentAsync_PostsComment()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        var commentsClient = Substitute.For<IIssueCommentsClient>();
        client.Issue.Returns(issueClient);
        issueClient.Comment.Returns(commentsClient);

        await service.CreateCommentAsync("owner", "repo", 303, "Test Comment");

        await commentsClient.Received(1).Create("owner", "repo", 303, "Test Comment");
    }

    [Fact]
    public async Task GetRateLimitSnapshotAsync_ReturnsCoreAndSearchQuotasAndResets()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var rateLimitClient = Substitute.For<IRateLimitClient>();
        client.RateLimit.Returns(rateLimitClient);

        var coreResetTime = DateTimeOffset.UtcNow.AddMinutes(50);
        var searchResetTime = DateTimeOffset.UtcNow.AddMinutes(1);
        var coreRateLimit = new RateLimit(5000, 4800, coreResetTime.ToUnixTimeSeconds());
        var searchRateLimit = new RateLimit(30, 25, searchResetTime.ToUnixTimeSeconds());

        var resources = (ResourceRateLimit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ResourceRateLimit));
        typeof(ResourceRateLimit).GetProperty(nameof(ResourceRateLimit.Core))?.SetValue(resources, coreRateLimit);
        typeof(ResourceRateLimit).GetProperty(nameof(ResourceRateLimit.Search))?.SetValue(resources, searchRateLimit);

        var miscRateLimit = (MiscellaneousRateLimit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MiscellaneousRateLimit));
        typeof(MiscellaneousRateLimit).GetProperty(nameof(MiscellaneousRateLimit.Rate))?.SetValue(miscRateLimit, coreRateLimit);
        typeof(MiscellaneousRateLimit).GetProperty(nameof(MiscellaneousRateLimit.Resources))?.SetValue(miscRateLimit, resources);

        rateLimitClient.GetRateLimits().Returns(Task.FromResult(miscRateLimit));

        var snapshot = await service.GetRateLimitSnapshotAsync();

        Assert.Equal(4800, snapshot.CoreRemaining);
        Assert.Equal(coreResetTime.ToUnixTimeSeconds(), snapshot.CoreReset?.ToUnixTimeSeconds());
        Assert.Equal(25, snapshot.SearchRemaining);
        Assert.Equal(searchResetTime.ToUnixTimeSeconds(), snapshot.SearchReset?.ToUnixTimeSeconds());
    }

    [Fact]
    public async Task GetRateLimitSnapshotAsync_WhenApiThrows_FallsBackToLastApiInfo()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var rateLimitClient = Substitute.For<IRateLimitClient>();
        client.RateLimit.Returns(rateLimitClient);
        rateLimitClient.GetRateLimits().Returns(Task.FromException<MiscellaneousRateLimit>(new Exception("Network error")));

        var lastApiInfo = (ApiInfo)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ApiInfo));
        typeof(ApiInfo).GetProperty(nameof(ApiInfo.RateLimit))?.SetValue(lastApiInfo, new RateLimit(5000, 4200, 123456789));
        client.GetLastApiInfo().Returns(lastApiInfo);

        var snapshot = await service.GetRateLimitSnapshotAsync();

        Assert.Equal(4200, snapshot.CoreRemaining);
        Assert.Equal(123456789, snapshot.CoreReset?.ToUnixTimeSeconds());
        Assert.Null(snapshot.SearchRemaining);
        Assert.Null(snapshot.SearchReset);
    }

    [Fact]
    public async Task GetPullRequestAsync_WhenNotFound_ReturnsNull()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);

        var notFoundEx = (NotFoundException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(NotFoundException));
        prClient.Get("owner", "repo", 999).Returns(Task.FromException<PullRequest>(notFoundEx));

        var result = await service.GetPullRequestAsync("owner", "repo", 999);

        Assert.Null(result);
    }

    [Fact]
    public async Task EnsureAuthenticatedAsync_WhenCalledConcurrently_SerializesTokenCreation()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        // Run 5 concurrent API calls that require authentication
        var tasks = Enumerable.Range(1, 5)
            .Select(i => service.CloseIssueAsync("owner", "repo", i))
            .ToList();

        await Task.WhenAll(tasks);

        // Even with 5 concurrent requests, installation token should only be created once
        await client.GitHubApps.Received(1).CreateInstallationToken(Arg.Any<long>());
    }

    [Fact]
    public async Task SearchStaleCandidatesAsync_WhenMultiplePages_FetchesUntilTotalReachedOrPerPage()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var searchClient = Substitute.For<ISearchClient>();
        client.Search.Returns(searchClient);

        var page1Items = Enumerable.Range(1, 100).Select(i =>
        {
            var issue = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
            typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(issue, i);
            return issue;
        }).ToList();

        var page2Items = Enumerable.Range(101, 50).Select(i =>
        {
            var issue = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
            typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(issue, i);
            return issue;
        }).ToList();

        var res1 = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(res1, page1Items);
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.TotalCount))?.SetValue(res1, 150);

        var res2 = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(res2, page2Items);
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.TotalCount))?.SetValue(res2, 150);

        searchClient.SearchIssues(Arg.Is<SearchIssuesRequest>(r => r.Page == 1)).Returns(Task.FromResult(res1));
        searchClient.SearchIssues(Arg.Is<SearchIssuesRequest>(r => r.Page == 2)).Returns(Task.FromResult(res2));

        var candidates = await service.SearchStaleCandidatesAsync("owner", "repo", DateTimeOffset.UtcNow, isPr: false);

        Assert.Equal(150, candidates.Count);
    }

    [Fact]
    public async Task GetRateLimitSnapshotAsync_WhenApiAndLastApiInfoThrow_ReturnsNullCoreRemaining()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var rateLimitClient = Substitute.For<IRateLimitClient>();
        client.RateLimit.Returns(rateLimitClient);
        rateLimitClient.GetRateLimits().Returns(Task.FromException<MiscellaneousRateLimit>(new Exception("Auth failed 401")));
        client.GetLastApiInfo().Returns((ApiInfo?)null);

        var snapshot = await service.GetRateLimitSnapshotAsync();

        Assert.Null(snapshot.CoreRemaining);
        Assert.Null(snapshot.SearchRemaining);
    }

    [Fact]
    public async Task GetRateLimitSnapshotAsync_WhenAuthorizationException_ReturnsNullSnapshot()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var rateLimitClient = Substitute.For<IRateLimitClient>();
        client.RateLimit.Returns(rateLimitClient);
        rateLimitClient.GetRateLimits().Returns(Task.FromException<MiscellaneousRateLimit>(new AuthorizationException()));

        var snapshot = await service.GetRateLimitSnapshotAsync();

        Assert.Null(snapshot.CoreRemaining);
        Assert.Null(snapshot.SearchRemaining);
    }

    [Fact]
    public async Task GetRateLimitSnapshotAsync_WhenApiThrowsNonAuthAndLastApiInfoHasValue_ReturnsLastRemaining()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var rateLimitClient = Substitute.For<IRateLimitClient>();
        client.RateLimit.Returns(rateLimitClient);
        rateLimitClient.GetRateLimits().Returns(Task.FromException<MiscellaneousRateLimit>(new WebException("Temporary network glitch")));
        client.GetLastApiInfo().Returns(CreateMockApiInfo(42));

        var snapshot = await service.GetRateLimitSnapshotAsync();

        Assert.Equal(42, snapshot.CoreRemaining);
        Assert.Null(snapshot.SearchRemaining);
    }

    [Fact]
    public async Task GetRateLimitSnapshotAsync_WhenOperationCanceled_ThrowsOperationCanceledException()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var rateLimitClient = Substitute.For<IRateLimitClient>();
        client.RateLimit.Returns(rateLimitClient);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        rateLimitClient.GetRateLimits().Returns(Task.FromException<MiscellaneousRateLimit>(new OperationCanceledException(cts.Token)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetRateLimitSnapshotAsync(cts.Token));
    }

    [Fact]
    public async Task SearchStaleCandidatesAsync_WhenRateLimitExceededDuringPagination_LogsDebugAndRethrows()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var logger = Substitute.For<ILogger<GitHubService>>();
        var (service, client) = CreateTestService(pem, logger: logger);

        var searchClient = Substitute.For<ISearchClient>();
        client.Search.Returns(searchClient);

        var page1Items = Enumerable.Range(1, 100).Select(i =>
        {
            var issue = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
            typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(issue, i);
            return issue;
        }).ToList();

        var res1 = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(res1, page1Items);
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.TotalCount))?.SetValue(res1, 200);

        searchClient.SearchIssues(Arg.Is<SearchIssuesRequest>(r => r.Page == 1)).Returns(Task.FromResult(res1));

        var rateLimitEx = (RateLimitExceededException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RateLimitExceededException));
        searchClient.SearchIssues(Arg.Is<SearchIssuesRequest>(r => r.Page == 2)).Returns(Task.FromException<SearchIssuesResult>(rateLimitEx));

        var ex = await Assert.ThrowsAsync<RateLimitExceededException>(() =>
            service.SearchStaleCandidatesAsync("owner", "repo", DateTimeOffset.UtcNow, isPr: false));

        Assert.Same(rateLimitEx, ex);

        // Verify diagnostic log includes page number and count of discarded items
        logger.ReceivedWithAnyArgs().Log(
            LogLevel.Debug,
            Arg.Any<EventId>(),
            Arg.Is<object>(o => o.ToString()!.Contains("page 2") && o.ToString()!.Contains("100")),
            rateLimitEx,
            Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task SearchStaleCandidatesAsync_WhenResultsExceedMaxPages_LogsWarningAndTruncates()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var logger = Substitute.For<ILogger<GitHubService>>();
        var (service, client) = CreateTestService(pem, logger: logger);

        var searchClient = Substitute.For<ISearchClient>();
        client.Search.Returns(searchClient);

        searchClient.SearchIssues(Arg.Any<SearchIssuesRequest>()).Returns(callInfo =>
        {
            var req = callInfo.Arg<SearchIssuesRequest>();
            var pageItems = Enumerable.Range(req.Page * 100, 100).Select(i =>
            {
                var issue = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
                typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(issue, i);
                return issue;
            }).ToList();

            var res = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
            typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(res, pageItems);
            typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.TotalCount))?.SetValue(res, 600);
            return Task.FromResult(res);
        });

        var candidates = await service.SearchStaleCandidatesAsync("owner", "repo", DateTimeOffset.UtcNow, isPr: false);

        Assert.Equal(500, candidates.Count);
        logger.ReceivedWithAnyArgs().Log(LogLevel.Warning, Arg.Any<EventId>(), Arg.Any<object>(), Arg.Any<Exception?>(), Arg.Any<Func<object, Exception?, string>>());
    }

    [Fact]
    public async Task GetPullRequestAsyncReturnsPullRequest()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);

        var expectedPr = new PullRequest();
        prClient.Get("owner", "repo", 77).Returns(Task.FromResult(expectedPr));

        var result = await service.GetPullRequestAsync("owner", "repo", 77);

        Assert.Same(expectedPr, result);
        await prClient.Received(1).Get("owner", "repo", 77);
    }

    [Fact]
    public async Task SearchStaleCandidatesAsync_WhenItemsEmpty_BreaksImmediately()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var searchClient = Substitute.For<ISearchClient>();
        client.Search.Returns(searchClient);

        var emptyRes = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(emptyRes, new List<Issue>());
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.TotalCount))?.SetValue(emptyRes, 0);

        searchClient.SearchIssues(Arg.Any<SearchIssuesRequest>()).Returns(Task.FromResult(emptyRes));

        var items = await service.SearchStaleCandidatesAsync("owner", "repo", DateTimeOffset.UtcNow, isPr: false);

        Assert.Empty(items);
        await searchClient.Received(1).SearchIssues(Arg.Any<SearchIssuesRequest>());
    }

    [Fact]
    public async Task SearchStaleCandidatesAsync_WhenCancelled_ThrowsOperationCanceledException()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.SearchStaleCandidatesAsync("owner", "repo", DateTimeOffset.UtcNow, isPr: false, ct: cts.Token));
    }

    private static PullRequestCommit CreatePullRequestCommit(string authorEmail)
    {
        var commit = (Commit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Commit));
        var committer = (Committer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Committer));
        typeof(Committer).GetProperty(nameof(Committer.Email))?.SetValue(committer, authorEmail);
        typeof(Commit).GetProperty(nameof(Commit.Author))?.SetValue(commit, committer);

        var prCommit = (PullRequestCommit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequestCommit));
        typeof(PullRequestCommit).GetProperty(nameof(PullRequestCommit.Commit))?.SetValue(prCommit, commit);

        return prCommit;
    }

    private static Team CreateTeam(int id, string name)
    {
        var team = (Team)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Team));
        typeof(Team).GetProperty(nameof(Team.Id))?.SetValue(team, id);
        typeof(Team).GetProperty(nameof(Team.Name))?.SetValue(team, name);
        return team;
    }

    private static User CreateUser(string login)
    {
        var user = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(user, login);
        return user;
    }

    private static NotFoundException CreateNotFoundException()
    {
        return (NotFoundException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(NotFoundException));
    }

    [Fact]
    public async Task GetPullRequestAsync_EnforcesTransportLayerCancellation()
    {
        var (pem, _) = GenerateRsaKeyPair();
        using var cts = new CancellationTokenSource();
        CancellationToken receivedTokenInTransport = default;

        var handler = new ControllableHttpMessageHandler(async (req, ct) =>
        {
            // Handle installation token request first
            if (req.RequestUri?.AbsolutePath.Contains("access_tokens") == true)
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { token = "ghs_test", expires_at = DateTimeOffset.UtcNow.AddHours(1) }),
                        Encoding.UTF8,
                        "application/json")
                };
            }

            // For the API request, record token and trigger cancellation at transport layer
            receivedTokenInTransport = ct;
            cts.Cancel();
            await Task.Delay(10000, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var service = new GitHubService(12345, pem, 67890, handler);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetPullRequestAsync("owner", "repo", 1, cts.Token));
        stopwatch.Stop();

        // Must abort promptly at transport layer
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3));
        Assert.True(receivedTokenInTransport.CanBeCanceled);
        Assert.True(receivedTokenInTransport.IsCancellationRequested);
    }

    [Fact]
    public async Task AddLabelsAsync_EnforcesTransportLayerCancellation()
    {
        var (pem, _) = GenerateRsaKeyPair();
        using var cts = new CancellationTokenSource();
        CancellationToken receivedTokenInTransport = default;

        var handler = new ControllableHttpMessageHandler(async (req, ct) =>
        {
            if (req.RequestUri?.AbsolutePath.Contains("access_tokens") == true)
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        JsonSerializer.Serialize(new { token = "ghs_test", expires_at = DateTimeOffset.UtcNow.AddHours(1) }),
                        Encoding.UTF8,
                        "application/json")
                };
            }

            receivedTokenInTransport = ct;
            cts.Cancel();
            await Task.Delay(10000, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var service = new GitHubService(12345, pem, 67890, handler);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.AddLabelsAsync("owner", "repo", 1, new[] { "label-1" }, cts.Token));
        stopwatch.Stop();

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3));
        Assert.True(receivedTokenInTransport.CanBeCanceled);
        Assert.True(receivedTokenInTransport.IsCancellationRequested);
    }

    [Fact]
    public async Task EnsureAuthenticatedAsync_AbortsAtTransportLayer_WhenTokenCancelled()
    {
        var (pem, _) = GenerateRsaKeyPair();
        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Pre-cancelled token

        var handler = new ControllableHttpMessageHandler((req, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });

        var service = new GitHubService(12345, pem, 67890, handler);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetPullRequestAsync("owner", "repo", 1, cts.Token));
    }

    [Fact]
    public async Task GetMilestonesAsync_CallsMilestonesGetAllForRepository()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        var milestonesClient = Substitute.For<IMilestonesClient>();
        client.Issue.Returns(issueClient);
        issueClient.Milestone.Returns(milestonesClient);

        milestonesClient.GetAllForRepository("owner", "repo", Arg.Any<MilestoneRequest>())
            .Returns(Task.FromResult<IReadOnlyList<Milestone>>(Array.Empty<Milestone>()));

        var result = await service.GetMilestonesAsync("owner", "repo", ItemStateFilter.All);

        Assert.NotNull(result);
        await milestonesClient.Received(1).GetAllForRepository("owner", "repo", Arg.Is<MilestoneRequest>(r => r.State == ItemStateFilter.All));
    }

    [Fact]
    public async Task CreateMilestoneAsync_CalibratesDueOnDateWhenMismatched()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        var milestonesClient = Substitute.For<IMilestonesClient>();
        client.Issue.Returns(issueClient);
        issueClient.Milestone.Returns(milestonesClient);

        var targetDue = new DateTimeOffset(2026, 11, 25, 0, 0, 0, TimeSpan.Zero);
        var createdMismatched = (Milestone)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Milestone));
        typeof(Milestone).GetProperty(nameof(Milestone.Number))?.SetValue(createdMismatched, 10);
        typeof(Milestone).GetProperty(nameof(Milestone.DueOn))?.SetValue(createdMismatched, (DateTimeOffset?)new DateTimeOffset(2026, 11, 24, 0, 0, 0, TimeSpan.Zero));

        milestonesClient.Create("owner", "repo", Arg.Any<NewMilestone>())
            .Returns(Task.FromResult(createdMismatched));
        milestonesClient.Update("owner", "repo", 10, Arg.Any<MilestoneUpdate>())
            .Returns(Task.FromResult(createdMismatched));

        var result = await service.CreateMilestoneAsync("owner", "repo", "2026.11", targetDue, "desc");

        Assert.NotNull(result);
        await milestonesClient.Received(1).Update("owner", "repo", 10, Arg.Is<MilestoneUpdate>(u => u.DueOn == targetDue));
    }

    [Fact]
    public async Task UpdateMilestoneAsync_CallsMilestonesUpdate()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        var milestonesClient = Substitute.For<IMilestonesClient>();
        client.Issue.Returns(issueClient);
        issueClient.Milestone.Returns(milestonesClient);

        var ms = (Milestone)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Milestone));
        milestonesClient.Update("owner", "repo", 5, Arg.Any<MilestoneUpdate>()).Returns(Task.FromResult(ms));

        var result = await service.UpdateMilestoneAsync("owner", "repo", 5, "new-title");
        Assert.NotNull(result);
        await milestonesClient.Received(1).Update("owner", "repo", 5, Arg.Is<MilestoneUpdate>(u => u.Title == "new-title"));
    }

    [Fact]
    public async Task SetIssueMilestoneAsync_UpdatesIssueWithMilestoneNumber()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        client.Issue.Returns(issueClient);

        var issueObj = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
        issueClient.Update("owner", "repo", 42, Arg.Any<IssueUpdate>())
            .Returns(Task.FromResult(issueObj));

        await service.SetIssueMilestoneAsync("owner", "repo", 42, 5);

        await issueClient.Received(1).Update("owner", "repo", 42, Arg.Is<IssueUpdate>(u => u.Milestone == 5));
    }

    [Fact]
    public async Task LockIssueAsync_CallsLockUnlockClient()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        var lockUnlock = Substitute.For<ILockUnlockClient>();
        client.Issue.Returns(issueClient);
        issueClient.LockUnlock.Returns(lockUnlock);

        await service.LockIssueAsync("owner", "repo", 42, LockReason.TooHeated);

        await lockUnlock.Received(1).Lock("owner", "repo", 42L, LockReason.TooHeated);
    }

    [Fact]
    public async Task UnlockIssueAsync_CallsLockUnlockClient()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        var lockUnlock = Substitute.For<ILockUnlockClient>();
        client.Issue.Returns(issueClient);
        issueClient.LockUnlock.Returns(lockUnlock);

        await service.UnlockIssueAsync("owner", "repo", 42);

        await lockUnlock.Received(1).Unlock("owner", "repo", 42L);
    }

    [Fact]
    public async Task IsIssueLockedAsync_ReturnsLockedState()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        client.Issue.Returns(issueClient);

        var issueObj = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
        typeof(Issue).GetProperty(nameof(Issue.Locked))?.SetValue(issueObj, true);

        issueClient.Get("owner", "repo", 42).Returns(Task.FromResult(issueObj));

        var locked = await service.IsIssueLockedAsync("owner", "repo", 42);
        Assert.True(locked);
    }

    [Fact]
    public async Task MinimizeCommentAsync_ExecutesGraphQLPost()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        await service.MinimizeCommentAsync("owner", "repo", 100, "node_100", "SPAM");

        await client.Connection.Received(1).Post<object>(
            new Uri("graphql", UriKind.Relative),
            Arg.Any<object>(),
            "application/json",
            "application/json",
            (IDictionary<string, string>?)null,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MinimizeCommentAsync_WhenNodeIdMissing_FetchesAndReturnsWhenUnavailable()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var issueClient = Substitute.For<IIssuesClient>();
        var commentsClient = Substitute.For<IIssueCommentsClient>();
        client.Issue.Returns(issueClient);
        issueClient.Comment.Returns(commentsClient);
        commentsClient.GetAllForIssue("owner", "repo", Arg.Any<long>())
            .Returns(Task.FromResult<IReadOnlyList<IssueComment>>(Array.Empty<IssueComment>()));

        var result = await service.MinimizeCommentAsync("owner", "repo", 100, null, "SPAM");

        Assert.False(result);
        await client.Connection.DidNotReceiveWithAnyArgs().Post<object>(default!, default!, default!, default!, (IDictionary<string, string>?)null, default);
    }

    [Fact]
    public async Task MinimizeCommentAsync_WhenNodeIdMissingAndCommentIdExceedsInt32_FetchesUsingInt64AndMinimizes()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        const long largeCommentId = 7_059_426_126L;
        var issueComment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.Id))?.SetValue(issueComment, largeCommentId);
        typeof(IssueComment).GetProperty(nameof(IssueComment.NodeId))?.SetValue(issueComment, "IC_kwDO_large");

        var issueClient = Substitute.For<IIssuesClient>();
        var commentsClient = Substitute.For<IIssueCommentsClient>();
        client.Issue.Returns(issueClient);
        issueClient.Comment.Returns(commentsClient);
        commentsClient.Get("owner", "repo", largeCommentId)
            .Returns(Task.FromResult(issueComment));

        var apiResponse = Substitute.For<IApiResponse<object>>();
        apiResponse.Body.Returns(new Dictionary<string, object>());
        client.Connection.Post<object>(
                new Uri("graphql", UriKind.Relative),
                Arg.Any<object>(),
                "application/json",
                "application/json",
                (IDictionary<string, string>?)null,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(apiResponse));

        var result = await service.MinimizeCommentAsync("owner", "repo", largeCommentId, null, "OUTDATED");

        Assert.True(result);
        await commentsClient.Received(1).Get("owner", "repo", largeCommentId);
        await client.Connection.Received(1).Post<object>(
            new Uri("graphql", UriKind.Relative),
            Arg.Is<object>(p => new Octokit.Internal.SimpleJsonSerializer().Serialize(p).Contains("IC_kwDO_large", StringComparison.Ordinal)),
            "application/json",
            "application/json",
            (IDictionary<string, string>?)null,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task MinimizeCommentAsync_WhenGraphQlReturnsErrors_ReturnsFalse()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var apiResponse = Substitute.For<IApiResponse<object>>();
        var errorDict = new Dictionary<string, object> { ["errors"] = new[] { "Something went wrong" } };
        apiResponse.Body.Returns(errorDict);

        client.Connection.Post<object>(
                new Uri("graphql", UriKind.Relative),
                Arg.Any<object>(),
                "application/json",
                "application/json",
                (IDictionary<string, string>?)null,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(apiResponse));

        var result = await service.MinimizeCommentAsync("owner", "repo", 100, "node_100", "SPAM");
        Assert.False(result);
    }

    [Fact]
    public async Task ArchivePullRequestAsync_ExecutesGraphQLPost()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        await service.ArchivePullRequestAsync("owner", "repo", 42, "PR_kwDO123");

        await client.Connection.Received(1).Post<object>(
            new Uri("graphql", UriKind.Relative),
            Arg.Any<object>(),
            "application/json",
            "application/json",
            (IDictionary<string, string>?)null,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ArchivePullRequestAsync_WhenNodeIdMissing_ThrowsInvalidOperationException()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);
        prClient.Get("owner", "repo", 42).Returns(Task.FromResult<PullRequest?>(null));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ArchivePullRequestAsync("owner", "repo", 42, null));

        await client.Connection.DidNotReceiveWithAnyArgs().Post<object>(default!, default!, default!, default!, (IDictionary<string, string>?)null, default);
    }

    [Fact]
    public async Task ArchivePullRequestAsync_WhenGraphQlReturnsErrors_ThrowsInvalidOperationException()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var apiResponse = Substitute.For<IApiResponse<object>>();
        var errorJson = JsonDocument.Parse("{\"errors\":[{\"message\":\"Forbidden\"}]}").RootElement;
        apiResponse.Body.Returns(errorJson);

        client.Connection.Post<object>(
                new Uri("graphql", UriKind.Relative),
                Arg.Any<object>(),
                "application/json",
                "application/json",
                (IDictionary<string, string>?)null,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(apiResponse));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ArchivePullRequestAsync("owner", "repo", 42, "PR_kwDO123"));
    }

    [Fact]
    public async Task UnarchivePullRequestAsync_ExecutesGraphQLPost()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        await service.UnarchivePullRequestAsync("owner", "repo", 42, "PR_kwDO123");

        await client.Connection.Received(1).Post<object>(
            new Uri("graphql", UriKind.Relative),
            Arg.Any<object>(),
            "application/json",
            "application/json",
            (IDictionary<string, string>?)null,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UnarchivePullRequestAsync_WhenNodeIdMissing_ThrowsInvalidOperationException()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);
        prClient.Get("owner", "repo", 42).Returns(Task.FromResult<PullRequest?>(null));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.UnarchivePullRequestAsync("owner", "repo", 42, null));

        await client.Connection.DidNotReceiveWithAnyArgs().Post<object>(default!, default!, default!, default!, (IDictionary<string, string>?)null, default);
    }

    [Fact]
    public async Task SearchClosedPullRequestsAsync_ExecutesSearchWithDateThreshold()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var searchClient = Substitute.For<ISearchClient>();
        client.Search.Returns(searchClient);

        var searchResult = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(searchResult, Array.Empty<Issue>());

        searchClient.SearchIssues(Arg.Any<SearchIssuesRequest>())
            .Returns(Task.FromResult(searchResult));

        var result = await service.SearchClosedPullRequestsAsync("owner", "repo", DateTimeOffset.UtcNow);
        Assert.NotNull(result);
        await searchClient.Received(1).SearchIssues(Arg.Any<SearchIssuesRequest>());
    }

    [Fact]
    public async Task SearchMergedPullRequestsWithoutMilestoneAsync_ExecutesSearchWithNoMilestone()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var searchClient = Substitute.For<ISearchClient>();
        client.Search.Returns(searchClient);

        var searchResult = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(searchResult, Array.Empty<Issue>());

        searchClient.SearchIssues(Arg.Any<SearchIssuesRequest>())
            .Returns(Task.FromResult(searchResult));

        var result = await service.SearchMergedPullRequestsWithoutMilestoneAsync("owner", "repo", DateTimeOffset.UtcNow);
        Assert.NotNull(result);
        await searchClient.Received(1).SearchIssues(Arg.Any<SearchIssuesRequest>());
    }

    [Fact]
    public async Task SearchMergedPullRequestsWithoutMilestoneAsync_PaginatesAcrossMultiplePages()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var searchClient = Substitute.For<ISearchClient>();
        client.Search.Returns(searchClient);

        var page1Items = Enumerable.Range(1, 100).Select(i =>
        {
            var issue = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
            typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(issue, i);
            return issue;
        }).ToList();

        var page2Items = Enumerable.Range(101, 20).Select(i =>
        {
            var issue = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
            typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(issue, i);
            return issue;
        }).ToList();

        var res1 = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(res1, page1Items);
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.TotalCount))?.SetValue(res1, 120);

        var res2 = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(res2, page2Items);
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.TotalCount))?.SetValue(res2, 120);

        searchClient.SearchIssues(Arg.Is<SearchIssuesRequest>(r => r.Page == 1)).Returns(Task.FromResult(res1));
        searchClient.SearchIssues(Arg.Is<SearchIssuesRequest>(r => r.Page == 2)).Returns(Task.FromResult(res2));

        var result = await service.SearchMergedPullRequestsWithoutMilestoneAsync("owner", "repo", DateTimeOffset.UtcNow);

        Assert.Equal(120, result.Items.Count);
        Assert.Equal(120, result.TotalCount);
        Assert.False(result.IsTruncated);
        await searchClient.Received(2).SearchIssues(Arg.Any<SearchIssuesRequest>());
    }

    [Fact]
    public async Task SearchClosedPullRequestsAsync_WhenExceedingMaxPages_MarksResultAsTruncated()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var searchClient = Substitute.For<ISearchClient>();
        client.Search.Returns(searchClient);

        var fullPage = Enumerable.Range(1, 100).Select(i =>
        {
            var issue = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
            typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(issue, i);
            return issue;
        }).ToList();

        var pageResult = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(pageResult, fullPage);
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.TotalCount))?.SetValue(pageResult, 650);

        searchClient.SearchIssues(Arg.Any<SearchIssuesRequest>()).Returns(Task.FromResult(pageResult));

        var result = await service.SearchClosedPullRequestsAsync("owner", "repo", DateTimeOffset.UtcNow);

        Assert.Equal(500, result.Items.Count);
        Assert.Equal(650, result.TotalCount);
        Assert.True(result.IsTruncated);
    }

    [Theory]
    [InlineData("admin", null, RepositoryAccessLevel.Admin)]
    [InlineData("maintain", "write", RepositoryAccessLevel.Maintain)]
    [InlineData(null, "write", RepositoryAccessLevel.Write)]
    [InlineData("triage", "read", RepositoryAccessLevel.Triage)]
    [InlineData(null, "read", RepositoryAccessLevel.Read)]
    [InlineData("none", "none", RepositoryAccessLevel.None)]
    [InlineData("custom", null, RepositoryAccessLevel.None)]
    public async Task GetUserPermissionAsync_MapsRoleAndLegacyPermissionLevels(
        string? roleName, string? permission, RepositoryAccessLevel expected)
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var reposClient = Substitute.For<IRepositoriesClient>();
        var collabClient = Substitute.For<IRepoCollaboratorsClient>();
        client.Repository.Returns(reposClient);
        reposClient.Collaborator.Returns(collabClient);

        var resp = (CollaboratorPermissionResponse)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(CollaboratorPermissionResponse));
        typeof(CollaboratorPermissionResponse).GetProperty(nameof(CollaboratorPermissionResponse.RoleName))?.SetValue(resp, roleName);
        typeof(CollaboratorPermissionResponse).GetProperty(nameof(CollaboratorPermissionResponse.Permission))?.SetValue(resp, permission);

        collabClient.ReviewPermission("owner", "repo", "alice").Returns(Task.FromResult(resp));

        var actual = await service.GetUserPermissionAsync("owner", "repo", "alice");
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task GetUserPermissionAsync_NotFoundOrEmptyUsername_ReturnsNone_AndForbiddenPropagates()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        Assert.Equal(RepositoryAccessLevel.None, await service.GetUserPermissionAsync("owner", "repo", "  "));

        var reposClient = Substitute.For<IRepositoriesClient>();
        var collabClient = Substitute.For<IRepoCollaboratorsClient>();
        client.Repository.Returns(reposClient);
        reposClient.Collaborator.Returns(collabClient);

        var notFoundResp = Substitute.For<IResponse>();
        notFoundResp.StatusCode.Returns(HttpStatusCode.NotFound);
        var notFoundEx = new NotFoundException(notFoundResp);
        collabClient.ReviewPermission("owner", "repo", "ghost")
            .Returns(Task.FromException<CollaboratorPermissionResponse>(notFoundEx));

        Assert.Equal(RepositoryAccessLevel.None, await service.GetUserPermissionAsync("owner", "repo", "ghost"));

        var forbiddenResp = Substitute.For<IResponse>();
        forbiddenResp.StatusCode.Returns(HttpStatusCode.Forbidden);
        var forbiddenEx = new ForbiddenException(forbiddenResp);
        collabClient.ReviewPermission("owner", "repo", "blocked")
            .Returns(Task.FromException<CollaboratorPermissionResponse>(forbiddenEx));

        await Assert.ThrowsAsync<ForbiddenException>(() => service.GetUserPermissionAsync("owner", "repo", "blocked"));
    }

    [Fact]
    public async Task VerifyCollaboratorPermissionProbeAsync_CallsReviewPermission_AndAllowsNotFound()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var reposClient = Substitute.For<IRepositoriesClient>();
        var collabClient = Substitute.For<IRepoCollaboratorsClient>();
        client.Repository.Returns(reposClient);
        reposClient.Collaborator.Returns(collabClient);

        var appModel = (GitHubApp)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GitHubApp));
        typeof(GitHubApp).GetProperty(nameof(GitHubApp.Slug))?.SetValue(appModel, "abaci-bot");
        client.GitHubApps.GetCurrent().Returns(Task.FromResult(appModel));

        // 1. 200 OK succeeds
        collabClient.ReviewPermission("owner", "repo1", "abaci-bot")
            .Returns(Task.FromResult(new CollaboratorPermissionResponse("read", "read", new Collaborator())));
        await service.VerifyCollaboratorPermissionProbeAsync("owner", "repo1");
        await collabClient.Received(1).ReviewPermission("owner", "repo1", "abaci-bot");

        // 2. 404 NotFound still confirms ReviewPermission endpoint authorization succeeded
        var (service2, client2) = CreateTestService(pem);
        var reposClient2 = Substitute.For<IRepositoriesClient>();
        var collabClient2 = Substitute.For<IRepoCollaboratorsClient>();
        client2.Repository.Returns(reposClient2);
        reposClient2.Collaborator.Returns(collabClient2);
        client2.GitHubApps.GetCurrent().Returns(Task.FromResult(appModel));

        var notFoundResp = Substitute.For<IResponse>();
        notFoundResp.StatusCode.Returns(HttpStatusCode.NotFound);
        collabClient2.ReviewPermission("owner", "repo2", "abaci-bot")
            .Returns<Task<CollaboratorPermissionResponse>>(_ => throw new NotFoundException(notFoundResp));
        await service2.VerifyCollaboratorPermissionProbeAsync("owner", "repo2");
        await collabClient2.Received(1).ReviewPermission("owner", "repo2", "abaci-bot");

        // 3. 403 Forbidden fails closed by throwing ForbiddenException
        var (service3, client3) = CreateTestService(pem);
        var reposClient3 = Substitute.For<IRepositoriesClient>();
        var collabClient3 = Substitute.For<IRepoCollaboratorsClient>();
        client3.Repository.Returns(reposClient3);
        reposClient3.Collaborator.Returns(collabClient3);
        client3.GitHubApps.GetCurrent().Returns(Task.FromResult(appModel));

        var forbiddenResp = Substitute.For<IResponse>();
        forbiddenResp.StatusCode.Returns(HttpStatusCode.Forbidden);
        collabClient3.ReviewPermission("owner", "repo3", "abaci-bot")
            .Returns<Task<CollaboratorPermissionResponse>>(_ => throw new ForbiddenException(forbiddenResp));
        await Assert.ThrowsAsync<ForbiddenException>(() => service3.VerifyCollaboratorPermissionProbeAsync("owner", "repo3"));
        await collabClient3.Received(1).ReviewPermission("owner", "repo3", "abaci-bot");
    }

    [Fact]
    public async Task MinimizeCommentAsync_WhenRawHttpResponseContainsGraphQlErrorsOrInvalidJson_HandlesCorrectly()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var httpRespErr = Substitute.For<IResponse>();
        httpRespErr.Body.Returns("{\"errors\":[{\"message\":\"bad\"}]}");
        var apiRespErr = Substitute.For<IApiResponse<object>>();
        apiRespErr.Body.Returns((object?)null);
        apiRespErr.HttpResponse.Returns(httpRespErr);

        client.Connection.Post<object>(
                new Uri("graphql", UriKind.Relative),
                Arg.Any<object>(),
                "application/json",
                "application/json",
                (IDictionary<string, string>?)null,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(apiRespErr));

        Assert.False(await service.MinimizeCommentAsync("owner", "repo", 10, "node_10", "SPAM"));

        var httpRespMalformed = Substitute.For<IResponse>();
        httpRespMalformed.Body.Returns("not-json \"errors\"");
        var apiRespMalformed = Substitute.For<IApiResponse<object>>();
        apiRespMalformed.HttpResponse.Returns(httpRespMalformed);

        client.Connection.Post<object>(
                new Uri("graphql", UriKind.Relative),
                Arg.Any<object>(),
                "application/json",
                "application/json",
                (IDictionary<string, string>?)null,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(apiRespMalformed));

        Assert.True(await service.MinimizeCommentAsync("owner", "repo", 10, "node_10", "SPAM"));
    }

    [Fact]
    public async Task GitAndWorkflowHelperMethods_CoverAllBranches()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        // 1. Refs: GetRefShaAsync, CreateOrUpdateRefAsync, DeleteRefAsync
        var gitClient = Substitute.For<IGitDatabaseClient>();
        var refClient = Substitute.For<IReferencesClient>();
        client.Git.Returns(gitClient);
        gitClient.Reference.Returns(refClient);

        var refObj = (Reference)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Reference));
        var tagObj = (TagObject)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(TagObject));
        typeof(TagObject).GetProperty(nameof(TagObject.Sha))?.SetValue(tagObj, "sha123");
        typeof(Reference).GetProperty(nameof(Reference.Object))?.SetValue(refObj, tagObj);

        refClient.Get("owner", "repo", "heads/feat").Returns(Task.FromResult(refObj));
        Assert.Equal("sha123", await service.GetRefShaAsync("owner", "repo", "feat"));
        Assert.Equal("sha123", await service.GetRefShaAsync("owner", "repo", "heads/feat"));

        var notFoundResp = Substitute.For<IResponse>();
        notFoundResp.StatusCode.Returns(HttpStatusCode.NotFound);
        var notFoundEx = new NotFoundException(notFoundResp);
        refClient.Get("owner", "repo", "heads/missing")
            .Returns(Task.FromException<Reference>(notFoundEx));
        Assert.Null(await service.GetRefShaAsync("owner", "repo", "missing"));

        await service.CreateOrUpdateRefAsync("owner", "repo", "refs/heads/feat", "sha456");
        await refClient.Received(1).Update("owner", "repo", "heads/feat", Arg.Any<ReferenceUpdate>());

        await service.CreateOrUpdateRefAsync("owner", "repo", "heads/missing", "sha456");
        await refClient.Received(1).Create("owner", "repo", Arg.Is<NewReference>(r => r.Ref == "refs/heads/missing"));

        await service.DeleteRefAsync("owner", "repo", "refs/heads/feat");
        await refClient.Received(1).Delete("owner", "repo", "heads/feat");
        refClient.Delete("owner", "repo", "heads/missing")
            .Returns(Task.FromException(notFoundEx));
        await service.DeleteRefAsync("owner", "repo", "heads/missing");

        // 2. Content: UpdateFileContentAsync (update existing + create new on 404)
        var reposClient = Substitute.For<IRepositoriesClient>();
        var contentClient = Substitute.For<IRepositoryContentsClient>();
        client.Repository.Returns(reposClient);
        reposClient.Content.Returns(contentClient);

        var existingContent = (RepositoryContent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RepositoryContent));
        typeof(RepositoryContent).GetProperty(nameof(RepositoryContent.Sha))?.SetValue(existingContent, "blobsha");
        contentClient.GetAllContentsByRef("owner", "repo", "a.spec", "feat")
            .Returns(Task.FromResult<IReadOnlyList<RepositoryContent>>(new[] { existingContent }));

        var updatedChangeSet = (RepositoryContentChangeSet)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RepositoryContentChangeSet));
        var commit1 = (Octokit.Commit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Commit));
        typeof(Octokit.Commit).GetProperty(nameof(Octokit.Commit.Sha))?.SetValue(commit1, "commit_upd");
        typeof(RepositoryContentChangeSet).GetProperty(nameof(RepositoryContentChangeSet.Commit))?.SetValue(updatedChangeSet, commit1);
        contentClient.UpdateFile("owner", "repo", "a.spec", Arg.Any<UpdateFileRequest>()).Returns(Task.FromResult(updatedChangeSet));
        Assert.Equal("commit_upd", await service.UpdateFileContentAsync("owner", "repo", "a.spec", "msg", "body", "feat"));

        contentClient.GetAllContentsByRef("owner", "repo", "new.spec", "feat")
            .Returns(Task.FromException<IReadOnlyList<RepositoryContent>>(notFoundEx));
        var createdChangeSet = (RepositoryContentChangeSet)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RepositoryContentChangeSet));
        var commit2 = (Octokit.Commit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Commit));
        typeof(Octokit.Commit).GetProperty(nameof(Octokit.Commit.Sha))?.SetValue(commit2, "commit_new");
        typeof(RepositoryContentChangeSet).GetProperty(nameof(RepositoryContentChangeSet.Commit))?.SetValue(createdChangeSet, commit2);
        contentClient.CreateFile("owner", "repo", "new.spec", Arg.Any<CreateFileRequest>()).Returns(Task.FromResult(createdChangeSet));
        Assert.Equal("commit_new", await service.UpdateFileContentAsync("owner", "repo", "new.spec", "msg", "body", "feat"));

        // 3. Branch latest commit
        var branchesClient = Substitute.For<IRepositoryBranchesClient>();
        var commitsClient = Substitute.For<IRepositoryCommitsClient>();
        reposClient.Branch.Returns(branchesClient);
        reposClient.Commit.Returns(commitsClient);

        var branchModel = (Branch)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Branch));
        var branchCommit = (GitReference)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GitReference));
        typeof(GitReference).GetProperty(nameof(GitReference.Sha))?.SetValue(branchCommit, "headsha");
        typeof(Branch).GetProperty(nameof(Branch.Commit))?.SetValue(branchModel, branchCommit);
        branchesClient.Get("owner", "repo", "feat").Returns(Task.FromResult(branchModel));

        var ghCommit = (GitHubCommit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GitHubCommit));
        typeof(GitHubCommit).GetProperty(nameof(GitHubCommit.Sha))?.SetValue(ghCommit, "headsha");
        var gitCommitObj = (Octokit.Commit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Commit));
        typeof(Octokit.Commit).GetProperty(nameof(Octokit.Commit.Message))?.SetValue(gitCommitObj, "bump");
        var authorIdentity = (Committer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Committer));
        typeof(Committer).GetProperty(nameof(Committer.Email))?.SetValue(authorIdentity, "author@openruyi.org");
        typeof(Octokit.Commit).GetProperty(nameof(Octokit.Commit.Author))?.SetValue(gitCommitObj, authorIdentity);
        var committerIdentity = (Committer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Committer));
        typeof(Committer).GetProperty(nameof(Committer.Email))?.SetValue(committerIdentity, "noreply@github.com");
        typeof(Octokit.Commit).GetProperty(nameof(Octokit.Commit.Committer))?.SetValue(gitCommitObj, committerIdentity);
        typeof(GitHubCommit).GetProperty(nameof(GitHubCommit.Commit))?.SetValue(ghCommit, gitCommitObj);
        var ghAuthorUser = (Author)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Author));
        typeof(Author).GetProperty(nameof(Author.Login))?.SetValue(ghAuthorUser, "aqua-rium");
        typeof(GitHubCommit).GetProperty(nameof(GitHubCommit.Author))?.SetValue(ghCommit, ghAuthorUser);
        var ghCommitterUser = (Author)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Author));
        typeof(Author).GetProperty(nameof(Author.Login))?.SetValue(ghCommitterUser, "web-flow");
        typeof(GitHubCommit).GetProperty(nameof(GitHubCommit.Committer))?.SetValue(ghCommit, ghCommitterUser);
        commitsClient.Get("owner", "repo", "headsha").Returns(Task.FromResult(ghCommit));

        var latest = await service.GetBranchLatestCommitAsync("owner", "repo", "feat");
        Assert.NotNull(latest);
        Assert.Equal("headsha", latest.Sha);
        Assert.Equal("aqua-rium", latest.AuthorLogin);
        Assert.Equal("web-flow", latest.CommitterLogin);

        branchesClient.Get("owner", "repo", "gone")
            .Returns(Task.FromException<Branch>(notFoundEx));
        Assert.Null(await service.GetBranchLatestCommitAsync("owner", "repo", "gone"));

        // 4. FindOpenPullRequestByHeadAsync
        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);
        var prItem = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Number))?.SetValue(prItem, 77);
        prClient.GetAllForRepository("owner", "repo", Arg.Any<PullRequestRequest>())
            .Returns(Task.FromResult<IReadOnlyList<PullRequest>>(new[] { prItem }));
        Assert.Equal(77, (await service.FindOpenPullRequestByHeadAsync("owner", "repo", "refs/heads/feat"))?.Number);

        // 5. Actions workflows / artifacts
        var actionsClient = Substitute.For<IActionsClient>();
        var workflowsClient = Substitute.For<IActionsWorkflowsClient>();
        var runsClient = Substitute.For<IActionsWorkflowRunsClient>();
        var artifactsClient = Substitute.For<IActionsArtifactsClient>();
        client.Actions.Returns(actionsClient);
        actionsClient.Workflows.Returns(workflowsClient);
        workflowsClient.Runs.Returns(runsClient);
        actionsClient.Artifacts.Returns(artifactsClient);

        var runsResp = (WorkflowRunsResponse)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WorkflowRunsResponse));
        typeof(WorkflowRunsResponse).GetProperty(nameof(WorkflowRunsResponse.WorkflowRuns))?.SetValue(runsResp, Array.Empty<WorkflowRun>());
        runsClient.List("owner", "repo", Arg.Any<WorkflowRunsRequest>()).Returns(Task.FromResult(runsResp));
        Assert.Empty(await service.ListWorkflowRunsAsync("owner", "repo", "feat"));

        var artifactsResp = (ListArtifactsResponse)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ListArtifactsResponse));
        var artifact = (Artifact)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Artifact));
        typeof(Artifact).GetProperty(nameof(Artifact.Id))?.SetValue(artifact, 9L);
        typeof(Artifact).GetProperty(nameof(Artifact.Name))?.SetValue(artifact, "rpms");
        typeof(Artifact).GetProperty(nameof(Artifact.SizeInBytes))?.SetValue(artifact, 1024);
        typeof(ListArtifactsResponse).GetProperty(nameof(ListArtifactsResponse.Artifacts))?.SetValue(artifactsResp, new List<Artifact> { artifact });
        artifactsClient.ListWorkflowArtifacts("owner", "repo", 50L).Returns(Task.FromResult(artifactsResp));

        Assert.Single(await service.ListWorkflowRunArtifactsAsync("owner", "repo", 50L));
        Assert.Single(await service.ListWorkflowArtifactsAsync("owner", "repo", 50L));

        // 6. Labels & Issue creation + SearchMergedPullRequestsAsync
        var issueClient = Substitute.For<IIssuesClient>();
        var labelsClient = Substitute.For<IIssuesLabelsClient>();
        client.Issue.Returns(issueClient);
        issueClient.Labels.Returns(labelsClient);
        var existingLabel = (Label)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Label));
        typeof(Label).GetProperty(nameof(Label.Name))?.SetValue(existingLabel, "Existing");
        labelsClient.GetAllForRepository("owner", "repo").Returns(Task.FromResult<IReadOnlyList<Label>>(new[] { existingLabel }));

        await service.EnsureLabelsExistAsync("owner", "repo", new[]
        {
            ("Existing", "ffffff", "already exists"),
            ("NewLabel", "#d73a4a", "created")
        });
        await labelsClient.Received(1).Create("owner", "repo", Arg.Is<NewLabel>(l => l.Name == "NewLabel"));

        var createdIssue = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
        typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(createdIssue, 33);
        issueClient.Create("owner", "repo", Arg.Any<NewIssue>()).Returns(Task.FromResult(createdIssue));
        var issueRes = await service.CreateIssueAsync("owner", "repo", "t", "b", new[] { "L1" });
        Assert.Equal(33, issueRes.Number);

        var searchClient = Substitute.For<ISearchClient>();
        client.Search.Returns(searchClient);
        var mergedIssue = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
        typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(mergedIssue, 77);
        var mergedSearchRes = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(mergedSearchRes, new List<Issue> { mergedIssue });
        searchClient.SearchIssues(Arg.Any<SearchIssuesRequest>()).Returns(Task.FromResult(mergedSearchRes));
        prClient.Get("owner", "repo", 77).Returns(Task.FromResult(prItem));
        var mergedPrs = await service.SearchMergedPullRequestsAsync("owner", "repo", "aqua-rium", DateTimeOffset.UtcNow);
        Assert.Single(mergedPrs);
    }

    [Fact]
    public async Task GitAndWorkflowErrorFallbackPaths_AreHandledCleanly()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);

        var notFoundResp = Substitute.For<IResponse>();
        notFoundResp.StatusCode.Returns(HttpStatusCode.NotFound);
        var notFoundEx = new NotFoundException(notFoundResp);

        // Rate limit catch paths: AuthorizationException + fallback to GetLastApiInfo
        var rateClient = Substitute.For<IRateLimitClient>();
        client.RateLimit.Returns(rateClient);
        rateClient.GetRateLimits().Returns(Task.FromException<MiscellaneousRateLimit>(new AuthorizationException()));
        var authFail = await service.GetRateLimitSnapshotAsync();
        Assert.Null(authFail.CoreRemaining);

        rateClient.GetRateLimits().Returns(Task.FromException<MiscellaneousRateLimit>(new InvalidOperationException("network error")));
        client.GetLastApiInfo().Returns(CreateMockApiInfo(1234));
        var fallback = await service.GetRateLimitSnapshotAsync();
        Assert.Equal(1234, fallback.CoreRemaining);

        // Actions artifacts download & error catches
        var actionsClient = Substitute.For<IActionsClient>();
        var artifactsClient = Substitute.For<IActionsArtifactsClient>();
        client.Actions.Returns(actionsClient);
        actionsClient.Artifacts.Returns(artifactsClient);

        artifactsClient.ListWorkflowArtifacts("owner", "repo", 1L)
            .Returns(Task.FromException<ListArtifactsResponse>(notFoundEx));
        Assert.Empty(await service.ListWorkflowRunArtifactsAsync("owner", "repo", 1L));

        artifactsClient.ListWorkflowArtifacts("owner", "repo", 2L)
            .Returns(Task.FromException<ListArtifactsResponse>(new InvalidOperationException("boom")));
        Assert.Empty(await service.ListWorkflowRunArtifactsAsync("owner", "repo", 2L));
        Assert.Empty(await service.ListWorkflowArtifactsAsync("owner", "repo", 2L));

        var stream = new MemoryStream(new byte[] { 1, 2, 3 });
        artifactsClient.DownloadArtifact("owner", "repo", 10L, "zip").Returns(Task.FromResult<Stream>(stream));
        using (var downloaded = await service.DownloadArtifactAsync("owner", "repo", 10L))
        {
            Assert.Equal(3, downloaded.Length);
        }

        artifactsClient.DownloadArtifact("owner", "repo", 11L, "zip")
            .Returns(Task.FromException<Stream>(new InvalidOperationException("dl err")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DownloadArtifactZipStreamAsync("owner", "repo", 11L));

        // FindOpenPullRequestByHeadAsync empty + "heads/" prefix
        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);
        prClient.GetAllForRepository("owner", "repo", Arg.Any<PullRequestRequest>())
            .Returns(Task.FromResult<IReadOnlyList<PullRequest>>(Array.Empty<PullRequest>()));
        Assert.Null(await service.FindOpenPullRequestByHeadAsync("owner", "repo", "heads/feat"));
        Assert.Null(await service.FindOpenPullRequestByHeadAsync("owner", "repo", "feat"));

        // EnsureLabelsExistAsync failure paths (fail-closed)
        var issueClient = Substitute.For<IIssuesClient>();
        var labelsClient = Substitute.For<IIssuesLabelsClient>();
        client.Issue.Returns(issueClient);
        issueClient.Labels.Returns(labelsClient);
        labelsClient.GetAllForRepository("owner", "repo")
            .Returns(Task.FromException<IReadOnlyList<Label>>(new InvalidOperationException("list err")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.EnsureLabelsExistAsync("owner", "repo", new[] { ("L1", "ffffff", "d") }));

        labelsClient.GetAllForRepository("owner", "repo")
            .Returns(Task.FromResult<IReadOnlyList<Label>>(Array.Empty<Label>()));
        labelsClient.Create("owner", "repo", Arg.Any<NewLabel>())
            .Returns(Task.FromException<Label>(new InvalidOperationException("create err")));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.EnsureLabelsExistAsync("owner", "repo", new[] { ("L1", "ffffff", "d") }));

        // GetBranchLatestCommitAsync: empty branchModel.Commit, author fallback when Committer is null
        var reposClient = Substitute.For<IRepositoriesClient>();
        var branchesClient = Substitute.For<IRepositoryBranchesClient>();
        var commitsClient = Substitute.For<IRepositoryCommitsClient>();
        client.Repository.Returns(reposClient);
        reposClient.Branch.Returns(branchesClient);
        reposClient.Commit.Returns(commitsClient);

        var emptyBranch = (Branch)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Branch));
        branchesClient.Get("owner", "repo", "empty").Returns(Task.FromResult(emptyBranch));
        Assert.Null(await service.GetBranchLatestCommitAsync("owner", "repo", "empty"));

        var validBranch = (Branch)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Branch));
        var bCommit = (GitReference)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GitReference));
        typeof(GitReference).GetProperty(nameof(GitReference.Sha))?.SetValue(bCommit, "abc");
        typeof(Branch).GetProperty(nameof(Branch.Commit))?.SetValue(validBranch, bCommit);
        branchesClient.Get("owner", "repo", "author-only").Returns(Task.FromResult(validBranch));

        var authorCommit = (GitHubCommit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GitHubCommit));
        typeof(GitHubCommit).GetProperty(nameof(GitHubCommit.Sha))?.SetValue(authorCommit, "abc");
        var innerCommit = (Octokit.Commit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Commit));
        var innerAuthor = (Committer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Committer));
        typeof(Committer).GetProperty(nameof(Committer.Email))?.SetValue(innerAuthor, "author@openruyi.org");
        typeof(Octokit.Commit).GetProperty(nameof(Octokit.Commit.Author))?.SetValue(innerCommit, innerAuthor);
        typeof(GitHubCommit).GetProperty(nameof(GitHubCommit.Commit))?.SetValue(authorCommit, innerCommit);
        var ghAuthor = (Author)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Author));
        typeof(Author).GetProperty(nameof(Author.Login))?.SetValue(ghAuthor, "alice");
        typeof(GitHubCommit).GetProperty(nameof(GitHubCommit.Author))?.SetValue(authorCommit, ghAuthor);
        commitsClient.Get("owner", "repo", "abc").Returns(Task.FromResult(authorCommit));

        var authorMeta = await service.GetBranchLatestCommitAsync("owner", "repo", "author-only");
        Assert.NotNull(authorMeta);
        Assert.Equal("alice", authorMeta.AuthorLogin);
        Assert.Equal("author@openruyi.org", authorMeta.AuthorEmail);
        Assert.Equal(string.Empty, authorMeta.CommitterLogin);

        // Additional simple branches: null ReviewPermission, RateLimitExceeded during paginated search, milestone matching date
        var collabClient = Substitute.For<IRepoCollaboratorsClient>();
        reposClient.Collaborator.Returns(collabClient);
        collabClient.ReviewPermission("owner", "repo", "nullresp").Returns(Task.FromResult<CollaboratorPermissionResponse>(null!));
        Assert.Equal(RepositoryAccessLevel.None, await service.GetUserPermissionAsync("owner", "repo", "nullresp"));

        var searchClient = Substitute.For<ISearchClient>();
        client.Search.Returns(searchClient);
        var rateEx = (RateLimitExceededException)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RateLimitExceededException));
        searchClient.SearchIssues(Arg.Any<SearchIssuesRequest>()).Returns(Task.FromException<SearchIssuesResult>(rateEx));
        await Assert.ThrowsAsync<RateLimitExceededException>(() => service.SearchClosedPullRequestsAsync("owner", "repo", DateTimeOffset.UtcNow));

        var milestonesClient = Substitute.For<IMilestonesClient>();
        issueClient.Milestone.Returns(milestonesClient);
        var exactDue = new DateTimeOffset(2026, 12, 25, 23, 59, 59, TimeSpan.Zero);
        var createdExact = (Milestone)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Milestone));
        typeof(Milestone).GetProperty(nameof(Milestone.Number))?.SetValue(createdExact, 99);
        typeof(Milestone).GetProperty(nameof(Milestone.DueOn))?.SetValue(createdExact, (DateTimeOffset?)exactDue);
        milestonesClient.Create("owner", "repo", Arg.Any<NewMilestone>()).Returns(Task.FromResult(createdExact));
        await service.CreateMilestoneAsync("owner", "repo", "2026.12", exactDue, null);
        await milestonesClient.DidNotReceive().Update("owner", "repo", 99, Arg.Any<MilestoneUpdate>());

        // Empty search page break & Unarchive GraphQL error & CreateFile when existing content list is empty
        var emptySearchRes = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
        typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(emptySearchRes, Array.Empty<Issue>());
        searchClient.SearchIssues(Arg.Any<SearchIssuesRequest>()).Returns(Task.FromResult(emptySearchRes));
        var emptyClosed = await service.SearchClosedPullRequestsAsync("owner", "repo", DateTimeOffset.UtcNow);
        Assert.Empty(emptyClosed.Items);

        var apiRespErr = Substitute.For<IApiResponse<object>>();
        apiRespErr.Body.Returns(new Dictionary<string, object> { ["errors"] = new[] { "failed" } });
        client.Connection.Post<object>(
                new Uri("graphql", UriKind.Relative),
                Arg.Any<object>(),
                "application/json",
                "application/json",
                (IDictionary<string, string>?)null,
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(apiRespErr));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.UnarchivePullRequestAsync("owner", "repo", 42, "PR_kwDO42"));

        var contentClient = Substitute.For<IRepositoryContentsClient>();
        reposClient.Content.Returns(contentClient);
        contentClient.GetAllContentsByRef("owner", "repo", "empty.spec", "main")
            .Returns(Task.FromResult<IReadOnlyList<RepositoryContent>>(Array.Empty<RepositoryContent>()));
        var createdSet = (RepositoryContentChangeSet)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RepositoryContentChangeSet));
        var createdCommit = (Octokit.Commit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Commit));
        typeof(Octokit.Commit).GetProperty(nameof(Octokit.Commit.Sha))?.SetValue(createdCommit, "created_sha");
        typeof(RepositoryContentChangeSet).GetProperty(nameof(RepositoryContentChangeSet.Commit))?.SetValue(createdSet, createdCommit);
        contentClient.CreateFile("owner", "repo", "empty.spec", Arg.Any<CreateFileRequest>()).Returns(Task.FromResult(createdSet));
        Assert.Equal("created_sha", await service.UpdateFileContentAsync("owner", "repo", "empty.spec", "msg", "body", "main"));
    }

    [Fact]
    public void GitHubService_Dispose_CanBeCalledSafely()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            var (service, _) = CreateTestService(pem);
            service.Dispose();
        }
    }

    [Fact]
    public async Task GraphQlMutations_PreserveCamelCaseVariableNamesUnderOctokitSerializer()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            var (service, client) = CreateTestService(pem);
            var capturedPayloads = new List<object>();
            var okResponse = Substitute.For<IApiResponse<object>>();

            client.Connection.Post<object>(
                    new Uri("graphql", UriKind.Relative),
                    Arg.Do<object>(p => capturedPayloads.Add(p)),
                    "application/json",
                    "application/json",
                    (IDictionary<string, string>?)null,
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(okResponse));

            await service.MinimizeCommentAsync("owner", "repo", 10, "IC_kwDO10", "SPAM");
            await service.ArchivePullRequestAsync("owner", "repo", 42, "PR_kwDO42");
            await service.UnarchivePullRequestAsync("owner", "repo", 42, "PR_kwDO42");

            Assert.Equal(3, capturedPayloads.Count);
            var serializer = new Octokit.Internal.SimpleJsonSerializer();

            var minimizeJson = serializer.Serialize(capturedPayloads[0]);
            Assert.Contains("\"subjectId\":\"IC_kwDO10\"", minimizeJson);
            Assert.Contains("\"classifier\":\"SPAM\"", minimizeJson);
            Assert.DoesNotContain("subject_id", minimizeJson);

            var archiveJson = serializer.Serialize(capturedPayloads[1]);
            Assert.Contains("\"pullRequestId\":\"PR_kwDO42\"", archiveJson);
            Assert.DoesNotContain("pull_request_id", archiveJson);

            var unarchiveJson = serializer.Serialize(capturedPayloads[2]);
            Assert.Contains("\"pullRequestId\":\"PR_kwDO42\"", unarchiveJson);
            Assert.DoesNotContain("pull_request_id", unarchiveJson);
        }
    }

    [Fact]
    public async Task VerifyArchivePermissionProbeAsync_RejectsAppOnlyModeAndValidatesBotPatTriage()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            // 1. GitHub App-only mode (even with Administration == Write) always fails fast
            var (appService, appClient) = CreateTestService(pem);
            var appsClient = Substitute.For<IGitHubAppsClient>();
            appClient.GitHubApps.Returns(appsClient);

            var writePerms = (InstallationPermissions)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(InstallationPermissions));
            typeof(InstallationPermissions).GetProperty(nameof(InstallationPermissions.Administration))?.SetValue(
                writePerms, (StringEnum<InstallationReadWritePermissionLevel>?)new StringEnum<InstallationReadWritePermissionLevel>(InstallationReadWritePermissionLevel.Write));
            var writeInst = (Installation)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Installation));
            typeof(Installation).GetProperty(nameof(Installation.Permissions))?.SetValue(writeInst, writePerms);
            appsClient.GetInstallationForCurrent(789012).Returns(Task.FromResult(writeInst));

            var exApp = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                appService.VerifyArchivePermissionProbeAsync("owner", "repo"));
            Assert.Contains("App-only", exApp.Message);
            Assert.Contains("PackageUpdate:BotPat", exApp.Message);
            await appsClient.DidNotReceiveWithAnyArgs().GetInstallationForCurrent(default);

            // 2. BotPat mode: Triage+ succeeds; Read-only fails
            var patClient = Substitute.For<IGitHubClient>();
            patClient.Connection.Returns(Substitute.For<IConnection>());
            var reposClient = Substitute.For<IRepositoriesClient>();
            patClient.Repository.Returns(reposClient);
            var patService = new GitHubService(123456, pem, 789012, "ghp_testpat", patClient);

            var triageRepo = (Repository)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Repository));
            typeof(Repository).GetProperty(nameof(Repository.Permissions))?.SetValue(
                triageRepo, new RepositoryPermissions(admin: false, maintain: false, push: false, triage: true, pull: true));
            reposClient.Get("owner", "repo").Returns(Task.FromResult(triageRepo));

            await patService.VerifyArchivePermissionProbeAsync("owner", "repo");

            var readOnlyRepo = (Repository)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Repository));
            typeof(Repository).GetProperty(nameof(Repository.Permissions))?.SetValue(
                readOnlyRepo, new RepositoryPermissions(admin: false, maintain: false, push: false, triage: false, pull: true));
            reposClient.Get("owner", "repo").Returns(Task.FromResult(readOnlyRepo));

            var exPat = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                patService.VerifyArchivePermissionProbeAsync("owner", "repo"));
            Assert.Contains("BotPat lacks triage+ permission", exPat.Message);
        }
    }

    [Fact]
    public async Task OpenRepositoryTarballStreamAsync_HandlesSuccessNotFoundErrorAndCancellation()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            var expectedBytes = new byte[] { 0x1F, 0x8B, 0x08, 0x00 };
            Uri? capturedUri = null;
            string? capturedAuth = null;

            using var archiveHandler = new ControllableHttpMessageHandler((req, _) =>
            {
                capturedUri = req.RequestUri;
                capturedAuth = req.Headers.Authorization?.ToString();

                var path = req.RequestUri?.AbsolutePath ?? string.Empty;
                if (path.Contains("/repos/owner/repo/tarball/"))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(expectedBytes)
                    });
                }

                if (path.Contains("/repos/owner/missing/tarball/"))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadGateway));
            });

            var client = Substitute.For<IGitHubClient>();
            var connection = Substitute.For<IConnection>();
            connection.BaseAddress.Returns(new Uri("https://api.github.com/"));
            client.Connection.Returns(connection);
            var appsClient = Substitute.For<IGitHubAppsClient>();
            client.GitHubApps.Returns(appsClient);
            appsClient.CreateInstallationToken(Arg.Any<long>())
                .Returns(Task.FromResult(CreateInstallationToken("test-installation-token", DateTimeOffset.UtcNow.AddHours(1))));

            using var service = new GitHubService(123456, pem, 789012, client, logger: null, archiveHttpHandler: archiveHandler);

            // 1. Success -> streams bytes with Bearer token
            await using (var stream = await service.OpenRepositoryTarballStreamAsync("owner", "repo", "main"))
            {
                Assert.NotNull(stream);
                using var ms = new MemoryStream();
                await stream!.CopyToAsync(ms);
                Assert.Equal(expectedBytes, ms.ToArray());
            }
            Assert.Equal("https://api.github.com/repos/owner/repo/tarball/main", capturedUri?.ToString());
            Assert.Equal("Bearer test-installation-token", capturedAuth);

            // 2. 404 NotFound -> returns null
            Assert.Null(await service.OpenRepositoryTarballStreamAsync("owner", "missing", "main"));

            // 3. Unexpected 502 BadGateway -> logs warning and returns null
            Assert.Null(await service.OpenRepositoryTarballStreamAsync("owner", "broken", "main"));

            // 4. Pre-cancelled token -> throws OperationCanceledException
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                service.OpenRepositoryTarballStreamAsync("owner", "repo", "main", ct: cts.Token));
        }
    }

    [Fact]
    public async Task OpenRepositoryTarballStreamAsync_RejectsOversizedContentLengthWithoutReading_AndAbortsChunkedOverrunMidStream()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            var headerTracker = new CountingZeroStream(1024);
            var chunkedTracker = new CountingZeroStream(1024 * 1024);

            using var archiveHandler = new ControllableHttpMessageHandler((req, _) =>
            {
                var path = req.RequestUri?.AbsolutePath ?? string.Empty;
                if (path.Contains("/repos/owner/header-too-big/"))
                {
                    var content = new StreamContent(headerTracker);
                    content.Headers.ContentLength = 500;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = content
                    });
                }

                // No Content-Length header -> simulates chunked transfer encoding
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(chunkedTracker)
                });
            });

            var client = Substitute.For<IGitHubClient>();
            var connection = Substitute.For<IConnection>();
            connection.BaseAddress.Returns(new Uri("https://api.github.com/"));
            client.Connection.Returns(connection);
            var appsClient = Substitute.For<IGitHubAppsClient>();
            client.GitHubApps.Returns(appsClient);
            appsClient.CreateInstallationToken(Arg.Any<long>())
                .Returns(Task.FromResult(CreateInstallationToken("test-token", DateTimeOffset.UtcNow.AddHours(1))));

            using var service = new GitHubService(123456, pem, 789012, client, logger: null, archiveHttpHandler: archiveHandler);

            // 1. Content-Length > maxArchiveBytes rejects immediately with 0 bytes consumed
            var headerRejected = await service.OpenRepositoryTarballStreamAsync("owner", "header-too-big", "main", maxArchiveBytes: 100);
            Assert.Null(headerRejected);
            Assert.Equal(0, headerTracker.BytesReadFromUnderlying);

            // 2. Chunked stream without Content-Length aborts mid-stream once limit exceeded
            await using var chunkedStream = await service.OpenRepositoryTarballStreamAsync("owner", "chunked-too-big", "main", maxArchiveBytes: 100);
            Assert.NotNull(chunkedStream);
            var buf = new byte[4096];
            await Assert.ThrowsAsync<ArchiveSizeLimitExceededException>(async () =>
            {
                while (await chunkedStream!.ReadAsync(buf) > 0)
                {
                }
            });
            Assert.InRange(chunkedTracker.BytesReadFromUnderlying, 101, 256);

            // 3. Exact limit stream reads cleanly through EOF
            using var exactInner = new MemoryStream(new byte[100], writable: false);
            await using var exactBounded = new BoundedReadStream(exactInner, maxBytes: 100);
            var drained = new byte[256];
            var total = 0;
            while (true)
            {
                var n = await exactBounded.ReadAsync(drained);
                if (n == 0)
                    break;
                total += n;
            }
            Assert.Equal(100, total);
        }
    }

    private sealed class CountingZeroStream : Stream
    {
        private readonly long _totalLength;
        private long _position;

        public CountingZeroStream(long totalLength) => _totalLength = totalLength;

        public long BytesReadFromUnderlying => _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var remaining = _totalLength - _position;
            if (remaining <= 0)
                return 0;

            var toRead = (int)Math.Min(count, remaining);
            Array.Fill(buffer, (byte)'A', offset, toRead);
            _position += toRead;
            return toRead;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task OpenRepositoryTarballStreamAsync_PrivateRepoRedirectToCodeload_StripsAuthorizationAcrossHosts()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            using var apiListener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            using var codeloadListener = new System.Net.Sockets.TcpListener(IPAddress.IPv6Loopback, 0);
            apiListener.Start();
            codeloadListener.Start();

            var apiPort = ((IPEndPoint)apiListener.LocalEndpoint).Port;
            var codeloadPort = ((IPEndPoint)codeloadListener.LocalEndpoint).Port;
            var payload = new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0xCA, 0xFE, 0xBA, 0xBE };

            static async Task<string> ReadHttpRequestHeadAsync(System.Net.Sockets.NetworkStream netStream)
            {
                var sb = new StringBuilder();
                var buf = new byte[1024];
                while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var n = await netStream.ReadAsync(buf);
                    if (n == 0) break;
                    sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                }
                return sb.ToString();
            }

            string? hop1Request = null;
            string? hop2Request = null;

            var serverTask = Task.Run(async () =>
            {
                using (var c1 = await apiListener.AcceptTcpClientAsync())
                await using (var s1 = c1.GetStream())
                {
                    hop1Request = await ReadHttpRequestHeadAsync(s1);
                    var redirect = $"HTTP/1.1 302 Found\r\nLocation: http://[::1]:{codeloadPort}/owner/private-repo/legacy.tar.gz/main?token=signed-5m\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                    await s1.WriteAsync(Encoding.ASCII.GetBytes(redirect));
                }

                using (var c2 = await codeloadListener.AcceptTcpClientAsync())
                await using (var s2 = c2.GetStream())
                {
                    hop2Request = await ReadHttpRequestHeadAsync(s2);
                    var okHeader = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                    await s2.WriteAsync(okHeader);
                    await s2.WriteAsync(payload);
                }
            });

            var client = Substitute.For<IGitHubClient>();
            var connection = Substitute.For<IConnection>();
            connection.BaseAddress.Returns(new Uri($"http://127.0.0.1:{apiPort}/"));
            client.Connection.Returns(connection);
            var appsClient = Substitute.For<IGitHubAppsClient>();
            client.GitHubApps.Returns(appsClient);
            appsClient.CreateInstallationToken(Arg.Any<long>())
                .Returns(Task.FromResult(CreateInstallationToken("private-install-token", DateTimeOffset.UtcNow.AddHours(1))));

            // Default HttpClient (no custom archiveHttpHandler) exercises real cross-host 302 redirect behavior
            using var service = new GitHubService(123456, pem, 789012, client);
            await using var stream = await service.OpenRepositoryTarballStreamAsync("owner", "private-repo", "main");
            await serverTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.NotNull(stream);
            using var ms = new MemoryStream();
            await stream!.CopyToAsync(ms);
            Assert.Equal(payload, ms.ToArray());

            Assert.Contains("Authorization: Bearer private-install-token", hop1Request, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("GET /owner/private-repo/legacy.tar.gz/main?token=signed-5m HTTP/1.1", hop2Request, StringComparison.Ordinal);
            Assert.DoesNotContain("Authorization:", hop2Request, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task VerifyPackageUpdateWritePermissionAsync_ValidatesAllAppInstallationScopes_AndPatPermissions()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            // 1. App mode: requires Contents=Write, PullRequests=Write, Issues=Write, Actions=Read (or Write)
            var (appService, appClient) = CreateTestService(pem);
            var appsClient = Substitute.For<IGitHubAppsClient>();
            appClient.GitHubApps.Returns(appsClient);

            static Installation MakeInstallation(
                InstallationReadWritePermissionLevel? contentsLevel,
                InstallationReadWritePermissionLevel? pullRequestsLevel,
                InstallationReadWritePermissionLevel? issuesLevel,
                InstallationReadWritePermissionLevel? actionsLevel)
            {
                var perms = (InstallationPermissions)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(InstallationPermissions));
                if (contentsLevel.HasValue)
                {
                    typeof(InstallationPermissions).GetProperty(nameof(InstallationPermissions.Contents))?.SetValue(
                        perms, (StringEnum<InstallationReadWritePermissionLevel>?)new StringEnum<InstallationReadWritePermissionLevel>(contentsLevel.Value));
                }
                if (pullRequestsLevel.HasValue)
                {
                    typeof(InstallationPermissions).GetProperty(nameof(InstallationPermissions.PullRequests))?.SetValue(
                        perms, (StringEnum<InstallationReadWritePermissionLevel>?)new StringEnum<InstallationReadWritePermissionLevel>(pullRequestsLevel.Value));
                }
                if (issuesLevel.HasValue)
                {
                    typeof(InstallationPermissions).GetProperty(nameof(InstallationPermissions.Issues))?.SetValue(
                        perms, (StringEnum<InstallationReadWritePermissionLevel>?)new StringEnum<InstallationReadWritePermissionLevel>(issuesLevel.Value));
                }
                if (actionsLevel.HasValue)
                {
                    typeof(InstallationPermissions).GetProperty(nameof(InstallationPermissions.Actions))?.SetValue(
                        perms, (StringEnum<InstallationReadWritePermissionLevel>?)new StringEnum<InstallationReadWritePermissionLevel>(actionsLevel.Value));
                }

                var inst = (Installation)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Installation));
                typeof(Installation).GetProperty(nameof(Installation.Permissions))?.SetValue(inst, perms);
                return inst;
            }

            appsClient.GetRepositoryInstallationForCurrent("openRuyi-Project", "openRuyi")
                .Returns(Task.FromResult(MakeInstallation(
                    InstallationReadWritePermissionLevel.Write,
                    InstallationReadWritePermissionLevel.Write,
                    InstallationReadWritePermissionLevel.Write,
                    InstallationReadWritePermissionLevel.Read)));
            await appService.VerifyPackageUpdateWritePermissionAsync("openRuyi-Project", "openRuyi");

            appsClient.GetRepositoryInstallationForCurrent("openRuyi-Project", "openRuyi")
                .Returns(Task.FromResult(MakeInstallation(
                    InstallationReadWritePermissionLevel.Read,
                    InstallationReadWritePermissionLevel.Write,
                    InstallationReadWritePermissionLevel.Write,
                    InstallationReadWritePermissionLevel.Read)));
            var exContents = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                appService.VerifyPackageUpdateWritePermissionAsync("openRuyi-Project", "openRuyi"));
            Assert.Contains("Contents='read'", exContents.Message);
            Assert.Contains("Contents: Read and write", exContents.Message);

            appsClient.GetRepositoryInstallationForCurrent("openRuyi-Project", "openRuyi")
                .Returns(Task.FromResult(MakeInstallation(
                    InstallationReadWritePermissionLevel.Write,
                    InstallationReadWritePermissionLevel.Read,
                    InstallationReadWritePermissionLevel.Write,
                    InstallationReadWritePermissionLevel.Read)));
            var exPrs = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                appService.VerifyPackageUpdateWritePermissionAsync("openRuyi-Project", "openRuyi"));
            Assert.Contains("Pull requests='read'", exPrs.Message);

            appsClient.GetRepositoryInstallationForCurrent("openRuyi-Project", "openRuyi")
                .Returns(Task.FromResult(MakeInstallation(
                    InstallationReadWritePermissionLevel.Write,
                    InstallationReadWritePermissionLevel.Write,
                    InstallationReadWritePermissionLevel.Read,
                    InstallationReadWritePermissionLevel.Read)));
            var exIssues = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                appService.VerifyPackageUpdateWritePermissionAsync("openRuyi-Project", "openRuyi"));
            Assert.Contains("Issues='read'", exIssues.Message);

            appsClient.GetRepositoryInstallationForCurrent("openRuyi-Project", "openRuyi")
                .Returns(Task.FromResult(MakeInstallation(
                    InstallationReadWritePermissionLevel.Write,
                    InstallationReadWritePermissionLevel.Write,
                    InstallationReadWritePermissionLevel.Write,
                    null)));
            var exActions = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                appService.VerifyPackageUpdateWritePermissionAsync("openRuyi-Project", "openRuyi"));
            Assert.Contains("Actions='none'", exActions.Message);
            Assert.Contains("Actions: Read-only", exActions.Message);

            // 2. BotPat mode: Push=true + Actions read OK passes; Push=false throws; missing Actions read throws
            var patClient = Substitute.For<IGitHubClient>();
            patClient.Connection.Returns(Substitute.For<IConnection>());
            var reposClient = Substitute.For<IRepositoriesClient>();
            var actionsClient = Substitute.For<IActionsClient>();
            var workflowsClient = Substitute.For<IActionsWorkflowsClient>();
            var runsClient = Substitute.For<IActionsWorkflowRunsClient>();
            actionsClient.Workflows.Returns(workflowsClient);
            workflowsClient.Runs.Returns(runsClient);
            patClient.Repository.Returns(reposClient);
            patClient.Actions.Returns(actionsClient);
            var patService = new GitHubService(123456, pem, 789012, "ghp_pat", patClient);

            var pushRepo = (Repository)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Repository));
            typeof(Repository).GetProperty(nameof(Repository.Permissions))?.SetValue(
                pushRepo, new RepositoryPermissions(admin: false, maintain: false, push: true, triage: true, pull: true));
            reposClient.Get("openRuyi-Project", "openRuyi").Returns(Task.FromResult(pushRepo));
            var emptyRuns = (WorkflowRunsResponse)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(WorkflowRunsResponse));
            runsClient.List("openRuyi-Project", "openRuyi", Arg.Any<WorkflowRunsRequest>(), Arg.Any<ApiOptions>())
                .Returns(Task.FromResult(emptyRuns));

            await patService.VerifyPackageUpdateWritePermissionAsync("openRuyi-Project", "openRuyi");
            await runsClient.Received(1).List(
                "openRuyi-Project",
                "openRuyi",
                Arg.Any<WorkflowRunsRequest>(),
                Arg.Is<ApiOptions>(o => o.PageSize == 1 && o.PageCount == 1));

            var triageRepo = (Repository)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Repository));
            typeof(Repository).GetProperty(nameof(Repository.Permissions))?.SetValue(
                triageRepo, new RepositoryPermissions(admin: false, maintain: false, push: false, triage: true, pull: true));
            reposClient.Get("openRuyi-Project", "openRuyi").Returns(Task.FromResult(triageRepo));
            var exPat = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                patService.VerifyPackageUpdateWritePermissionAsync("openRuyi-Project", "openRuyi"));
            Assert.Contains("push+", exPat.Message);

            reposClient.Get("openRuyi-Project", "openRuyi").Returns(Task.FromResult(pushRepo));
            var forbiddenResp = Substitute.For<IResponse>();
            forbiddenResp.StatusCode.Returns(HttpStatusCode.Forbidden);
            runsClient.List("openRuyi-Project", "openRuyi", Arg.Any<WorkflowRunsRequest>(), Arg.Any<ApiOptions>())
                .Returns<Task<WorkflowRunsResponse>>(_ => throw new ForbiddenException(forbiddenResp));
            var exPatActions = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                patService.VerifyPackageUpdateWritePermissionAsync("openRuyi-Project", "openRuyi"));
            Assert.Contains("Actions: Read-only", exPatActions.Message);
        }
    }

    [Fact]
    public async Task VerifyBotPatTeamReadPermissionAsync_VerifiesOrganizationTeamAndSkipsPersonalUserRepo()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            var patClient = Substitute.For<IGitHubClient>();
            patClient.Connection.Returns(Substitute.For<IConnection>());
            var reposClient = Substitute.For<IRepositoriesClient>();
            var orgClient = Substitute.For<IOrganizationsClient>();
            var teamClient = Substitute.For<ITeamsClient>();
            orgClient.Team.Returns(teamClient);
            patClient.Repository.Returns(reposClient);
            patClient.Organization.Returns(orgClient);

            var patService = new GitHubService(123456, pem, 789012, "ghp_pat", patClient);

            static Repository MakeRepoWithOwnerType(AccountType ownerType)
            {
                var ownerUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
                typeof(User).GetProperty(nameof(User.Type))?.SetValue(ownerUser, ownerType);
                var repo = (Repository)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Repository));
                typeof(Repository).GetProperty(nameof(Repository.Owner))?.SetValue(repo, ownerUser);
                return repo;
            }

            // 1. Personal user repo -> skips organization team lookup
            reposClient.Get("5teve2NT", "openRuyi").Returns(Task.FromResult(MakeRepoWithOwnerType(AccountType.User)));
            await patService.VerifyBotPatTeamReadPermissionAsync("5teve2NT", "openRuyi", "captains");
            await teamClient.DidNotReceiveWithAnyArgs().GetByName(default!, default!);

            // 2. Organization repo with read:org -> succeeds
            reposClient.Get("openRuyi-Project", "openRuyi").Returns(Task.FromResult(MakeRepoWithOwnerType(AccountType.Organization)));
            var teamObj = (Team)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Team));
            typeof(Team).GetProperty(nameof(Team.Id))?.SetValue(teamObj, 42);
            teamClient.GetByName("openRuyi-Project", "captains").Returns(Task.FromResult(teamObj));
            teamClient.GetAllMembers(42).Returns(Task.FromResult<IReadOnlyList<User>>(Array.Empty<User>()));
            await patService.VerifyBotPatTeamReadPermissionAsync("openRuyi-Project", "openRuyi", "captains");

            // 3. Organization repo missing read:org -> throws actionable InvalidOperationException
            var forbiddenResp = Substitute.For<IResponse>();
            forbiddenResp.StatusCode.Returns(HttpStatusCode.Forbidden);
            teamClient.GetByName("openRuyi-Project", "captains")
                .Returns<Task<Team>>(_ => throw new ForbiddenException(forbiddenResp));
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                patService.VerifyBotPatTeamReadPermissionAsync("openRuyi-Project", "openRuyi", "captains"));
            Assert.Contains("read:org", ex.Message);
        }
    }

    [Fact]
    public async Task SearchOpenIssuesByLabelAsync_ReturnsTruncationMetadataWhenTotalExceedsReturnedItems()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            var (service, client) = CreateTestService(pem);
            var searchClient = Substitute.For<ISearchClient>();
            client.Search.Returns(searchClient);

            var pageItems = Enumerable.Range(1, 100).Select(i =>
            {
                var issue = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
                typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(issue, i);
                return issue;
            }).ToList();

            var pageResult = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
            typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(pageResult, pageItems);
            typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.TotalCount))?.SetValue(pageResult, 600);

            searchClient.SearchIssues(Arg.Any<SearchIssuesRequest>()).Returns(Task.FromResult(pageResult));

            var result = await service.SearchOpenIssuesByLabelAsync("owner", "repo", GitHubLabels.VulnerabilityDetected);

            Assert.Equal(500, result.Items.Count);
            Assert.Equal(600, result.TotalCount);
            Assert.True(result.IsTruncated);
        }
    }

    [Fact]
    public async Task ListOpenPullRequestsByHeadPrefixAsync_FiltersByPrefixAndMapsRequests()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);
        var prClient = Substitute.For<IPullRequestsClient>();
        client.PullRequest.Returns(prClient);

        var baseRepo = (Repository)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Repository));
        typeof(Repository).GetProperty(nameof(Repository.FullName))?.SetValue(baseRepo, "owner/repo");

        var pr1 = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Number))?.SetValue(pr1, 101);
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(pr1, new StringEnum<ItemState>(ItemState.Open));
        var head1 = (GitReference)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GitReference));
        typeof(GitReference).GetProperty(nameof(GitReference.Ref))?.SetValue(head1, "autoupdate/rust-zip");
        typeof(GitReference).GetProperty(nameof(GitReference.Label))?.SetValue(head1, "owner:autoupdate/rust-zip");
        typeof(GitReference).GetProperty(nameof(GitReference.Repository))?.SetValue(head1, baseRepo);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Head))?.SetValue(pr1, head1);

        var pr2 = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
        typeof(PullRequest).GetProperty(nameof(PullRequest.Number))?.SetValue(pr2, 102);
        typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(pr2, new StringEnum<ItemState>(ItemState.Open));
        var head2 = (GitReference)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GitReference));
        typeof(GitReference).GetProperty(nameof(GitReference.Ref))?.SetValue(head2, "feature/manual-pr");
        typeof(GitReference).GetProperty(nameof(GitReference.Label))?.SetValue(head2, "owner:feature/manual-pr");
        typeof(GitReference).GetProperty(nameof(GitReference.Repository))?.SetValue(head2, baseRepo);
        typeof(PullRequest).GetProperty(nameof(PullRequest.Head))?.SetValue(pr2, head2);

        IReadOnlyList<PullRequest> prs = new[] { pr1, pr2 };
        prClient.GetAllForRepository("owner", "repo", Arg.Any<PullRequestRequest>(), Arg.Any<ApiOptions>())
            .Returns(Task.FromResult(prs));
        prClient.GetAllForRepository("owner", "repo", Arg.Any<PullRequestRequest>())
            .Returns(Task.FromResult(prs));
        prClient.GetAllForRepository("owner", "repo", Arg.Any<ApiOptions>())
            .Returns(Task.FromResult(prs));

        var result = await ((IOpenPullRequestInventoryGateway)service)
            .ListOpenPullRequestsByHeadPrefixAsync("owner", "repo", "autoupdate/");

        var matched = Assert.Single(result);
        Assert.Equal(101, matched.Number);
    }

    [Fact]
    public async Task EnsureRequiredLabelsVerifiedAsync_HandlesExistingCreateRaceAndFailureFailClosed()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var existingLabel = new Label(1, "", "Auto-Update", "", "ededed", "", false);
        var createdLabel = new Label(2, "", "Status: stale-exempt", "", "ededed", "", false);

        // 1. Missing label created cleanly -> returns true
        var (svc1, client1) = CreateTestService(pem);
        var issues1 = Substitute.For<IIssuesClient>();
        var labels1 = Substitute.For<IIssuesLabelsClient>();
        client1.Issue.Returns(issues1);
        issues1.Labels.Returns(labels1);
        labels1.GetAllForRepository("owner", "repo")
            .Returns(Task.FromResult<IReadOnlyList<Label>>(new[] { existingLabel }));
        labels1.Create("owner", "repo", Arg.Any<NewLabel>())
            .Returns(Task.FromResult(createdLabel));

        var ok1 = await ((IOpenPullRequestInventoryGateway)svc1).EnsureRequiredLabelsVerifiedAsync(
            "owner",
            "repo",
            new[] { ("Auto-Update", "ededed", "desc1"), ("Status: stale-exempt", "ededed", "desc2") });
        Assert.True(ok1);
        await labels1.Received(1).Create("owner", "repo", Arg.Is<NewLabel>(l => l.Name == "Status: stale-exempt"));

        // 2. 422 race on Create where re-check sees label -> returns true
        var (svc2, client2) = CreateTestService(pem);
        var issues2 = Substitute.For<IIssuesClient>();
        var labels2 = Substitute.For<IIssuesLabelsClient>();
        client2.Issue.Returns(issues2);
        issues2.Labels.Returns(labels2);
        labels2.GetAllForRepository("owner", "repo").Returns(
            Task.FromResult<IReadOnlyList<Label>>(new[] { existingLabel }),
            Task.FromResult<IReadOnlyList<Label>>(new[] { existingLabel, createdLabel }));
        var unprocessableResp = Substitute.For<IResponse>();
        unprocessableResp.StatusCode.Returns(HttpStatusCode.UnprocessableEntity);
        labels2.Create("owner", "repo", Arg.Any<NewLabel>())
            .Returns<Task<Label>>(_ => throw new ApiValidationException(unprocessableResp));

        var ok2 = await ((IOpenPullRequestInventoryGateway)svc2).EnsureRequiredLabelsVerifiedAsync(
            "owner",
            "repo",
            new[] { ("Auto-Update", "ededed", "desc1"), ("Status: stale-exempt", "ededed", "desc2") });
        Assert.True(ok2);

        // 3. Create fails with non-race error -> fails closed returning false
        var (svc3, client3) = CreateTestService(pem);
        var issues3 = Substitute.For<IIssuesClient>();
        var labels3 = Substitute.For<IIssuesLabelsClient>();
        client3.Issue.Returns(issues3);
        issues3.Labels.Returns(labels3);
        labels3.GetAllForRepository("owner", "repo")
            .Returns(Task.FromResult<IReadOnlyList<Label>>(Array.Empty<Label>()));
        labels3.Create("owner", "repo", Arg.Any<NewLabel>())
            .Returns<Task<Label>>(_ => throw new HttpRequestException("permission denied"));

        var ok3 = await ((IOpenPullRequestInventoryGateway)svc3).EnsureRequiredLabelsVerifiedAsync(
            "owner",
            "repo",
            new[] { ("Auto-Update", "ededed", "desc1") });
        Assert.False(ok3);
    }

    [Fact]
    public async Task SearchMergedPullRequestsAsync_PaginatesUpToThreePages_AndStopsWhenPageIncomplete()
    {
        var (pem, _) = GenerateRsaKeyPair();
        var (service, client) = CreateTestService(pem);
        var searchClient = Substitute.For<ISearchClient>();
        var prClient = Substitute.For<IPullRequestsClient>();
        client.Search.Returns(searchClient);
        client.PullRequest.Returns(prClient);

        prClient.Get("owner", "repo", Arg.Any<int>()).Returns(callInfo =>
        {
            var number = callInfo.ArgAt<int>(2);
            var pr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
            typeof(PullRequest).GetProperty(nameof(PullRequest.Number))?.SetValue(pr, number);
            typeof(PullRequest).GetProperty(nameof(PullRequest.Title))?.SetValue(pr, $"chore(pkg-{number}): update");
            typeof(PullRequest).GetProperty(nameof(PullRequest.MergedAt))?.SetValue(pr, (DateTimeOffset?)DateTimeOffset.UtcNow);
            return Task.FromResult(pr);
        });

        static Issue MakeMergedPrIssue(int number)
        {
            var prRef = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
            var issue = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
            typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(issue, number);
            typeof(Issue).GetProperty(nameof(Issue.Title))?.SetValue(issue, $"chore(pkg-{number}): update");
            typeof(Issue).GetProperty(nameof(Issue.HtmlUrl))?.SetValue(issue, $"https://github.com/owner/repo/pull/{number}");
            typeof(Issue).GetProperty(nameof(Issue.UpdatedAt))?.SetValue(issue, (DateTimeOffset?)DateTimeOffset.UtcNow);
            typeof(Issue).GetProperty(nameof(Issue.ClosedAt))?.SetValue(issue, (DateTimeOffset?)DateTimeOffset.UtcNow);
            typeof(Issue).GetProperty(nameof(Issue.PullRequest))?.SetValue(issue, prRef);
            return issue;
        }

        searchClient.SearchIssues(Arg.Any<SearchIssuesRequest>()).Returns(callInfo =>
        {
            var req = callInfo.Arg<SearchIssuesRequest>();
            int count = req.Page switch
            {
                1 => 100,
                2 => 100,
                _ => 5
            };
            var items = Enumerable.Range((req.Page - 1) * 100 + 1, count).Select(MakeMergedPrIssue).ToList();
            var res = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
            typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(res, items);
            typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.TotalCount))?.SetValue(res, 205);
            return Task.FromResult(res);
        });

        var merged = await service.SearchMergedPullRequestsAsync("owner", "repo", "aqua-rium", DateTimeOffset.UtcNow.AddDays(-7));
        Assert.Equal(205, merged.Count);
        await searchClient.Received(3).SearchIssues(Arg.Any<SearchIssuesRequest>());
    }

    [Fact]
    public async Task TransportConstructors_JwtCallsDoNotOverwriteSharedInstallationCredentials()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            var appEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseApp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var sawNonBearerOnPr = false;
            string? prAuthHeader = null;

            var handler = new ControllableHttpMessageHandler(async (req, ct) =>
            {
                var path = req.RequestUri?.AbsolutePath ?? string.Empty;
                var authHeader = req.Headers.Authorization?.ToString() ?? string.Empty;

                if (path.EndsWith("/access_tokens", StringComparison.Ordinal))
                {
                    Assert.StartsWith("Bearer ", authHeader, StringComparison.Ordinal);
                    return new HttpResponseMessage(HttpStatusCode.Created)
                    {
                        Content = new StringContent(
                            JsonSerializer.Serialize(new { token = "ghs_install_tok", expires_at = DateTimeOffset.UtcNow.AddHours(1) }),
                            Encoding.UTF8,
                            "application/json")
                    };
                }

                if (string.Equals(path, "/app", StringComparison.Ordinal))
                {
                    Assert.StartsWith("Bearer ", authHeader, StringComparison.Ordinal);
                    appEntered.TrySetResult();
                    await releaseApp.Task.WaitAsync(ct);
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { id = 1, slug = "abaci-bot" }), Encoding.UTF8, "application/json")
                    };
                }

                if (path.EndsWith("/pulls/1", StringComparison.Ordinal))
                {
                    prAuthHeader = authHeader;
                    sawNonBearerOnPr = !authHeader.StartsWith("Bearer ", StringComparison.Ordinal);
                    releaseApp.TrySetResult();
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(JsonSerializer.Serialize(new { id = 1, number = 1, title = "pr" }), Encoding.UTF8, "application/json")
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var service = new GitHubService(12345, pem, 67890, handler);

            // Warm installation token first
            await service.GetPullRequestAsync("owner", "repo", 1);
            Assert.Contains("ghs_install_tok", prAuthHeader, StringComparison.Ordinal);

            // Reset signal and start /app JWT request in flight, then issue concurrent installation request
            appEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            releaseApp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            prAuthHeader = null;
            sawNonBearerOnPr = false;

            var botLoginTask = service.GetBotLoginAsync();
            await appEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var prTask = service.GetPullRequestAsync("owner", "repo", 1);
            await Task.WhenAll(botLoginTask, prTask);

            Assert.Equal("abaci-bot", await botLoginTask);
            Assert.True(sawNonBearerOnPr);
            Assert.Contains("ghs_install_tok", prAuthHeader, StringComparison.Ordinal);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.VerifyArchivePermissionProbeAsync("owner", "repo"));

            // Shared client still retains installation credentials after archive fail-fast probe
            prAuthHeader = null;
            await service.GetPullRequestAsync("owner", "repo", 1);
            Assert.Contains("ghs_install_tok", prAuthHeader, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task VerifyCollaboratorPermissionProbeAsync_InPatMode_AlwaysProbesNonSelfLogin()
    {
        var (pem, _) = GenerateRsaKeyPair();

        var patUser = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(patUser, "pat-bot");

        // 1. Repository owner != PAT user -> probes owner instead of PAT self
        var client1 = Substitute.For<IGitHubClient>();
        client1.Connection.Returns(Substitute.For<IConnection>());
        var usersClient1 = Substitute.For<IUsersClient>();
        usersClient1.Current().Returns(Task.FromResult(patUser));
        client1.User.Returns(usersClient1);
        var repos1 = Substitute.For<IRepositoriesClient>();
        var collab1 = Substitute.For<IRepoCollaboratorsClient>();
        repos1.Collaborator.Returns(collab1);
        client1.Repository.Returns(repos1);
        collab1.ReviewPermission("openRuyi-Project", "openRuyi", "openRuyi-Project")
            .Returns(Task.FromResult(new CollaboratorPermissionResponse("read", "read", new Collaborator())));

        var svc1 = new GitHubService(12345, pem, 67890, "ghp_pat_token", client1);
        await svc1.VerifyCollaboratorPermissionProbeAsync("openRuyi-Project", "openRuyi");
        await collab1.Received(1).ReviewPermission("openRuyi-Project", "openRuyi", "openRuyi-Project");
        await collab1.DidNotReceive().ReviewPermission("openRuyi-Project", "openRuyi", "pat-bot");

        // 2. Repository owner == PAT user -> falls back to probing "ghost" instead of PAT self
        var client2 = Substitute.For<IGitHubClient>();
        client2.Connection.Returns(Substitute.For<IConnection>());
        var usersClient2 = Substitute.For<IUsersClient>();
        usersClient2.Current().Returns(Task.FromResult(patUser));
        client2.User.Returns(usersClient2);
        var repos2 = Substitute.For<IRepositoriesClient>();
        var collab2 = Substitute.For<IRepoCollaboratorsClient>();
        repos2.Collaborator.Returns(collab2);
        client2.Repository.Returns(repos2);
        var notFoundResp = Substitute.For<IResponse>();
        notFoundResp.StatusCode.Returns(HttpStatusCode.NotFound);
        collab2.ReviewPermission("pat-bot", "personal-repo", "ghost")
            .Returns<Task<CollaboratorPermissionResponse>>(_ => throw new NotFoundException(notFoundResp));

        var svc2 = new GitHubService(12345, pem, 67890, "ghp_pat_token", client2);
        await svc2.VerifyCollaboratorPermissionProbeAsync("pat-bot", "personal-repo");
        await collab2.Received(1).ReviewPermission("pat-bot", "personal-repo", "ghost");
        await collab2.DidNotReceive().ReviewPermission("pat-bot", "personal-repo", "pat-bot");

        // 3. Private repo invisible to PAT -> Repository.Get throws NotFoundException and must NOT be swallowed (G1)
        var client3 = Substitute.For<IGitHubClient>();
        client3.Connection.Returns(Substitute.For<IConnection>());
        var usersClient3 = Substitute.For<IUsersClient>();
        usersClient3.Current().Returns(Task.FromResult(patUser));
        client3.User.Returns(usersClient3);
        var repos3 = Substitute.For<IRepositoriesClient>();
        repos3.Get("org", "private-repo").Returns<Task<Repository>>(_ => throw new NotFoundException(notFoundResp));
        client3.Repository.Returns(repos3);

        var svc3 = new GitHubService(12345, pem, 67890, "ghp_pat_token", client3);
        await Assert.ThrowsAsync<NotFoundException>(() => svc3.VerifyCollaboratorPermissionProbeAsync("org", "private-repo"));

        // 4. Public repo visible to PAT with only Triage permission (Push=false) -> fails fast (S1 defense-in-depth)
        var client4 = Substitute.For<IGitHubClient>();
        client4.Connection.Returns(Substitute.For<IConnection>());
        var usersClient4 = Substitute.For<IUsersClient>();
        usersClient4.Current().Returns(Task.FromResult(patUser));
        client4.User.Returns(usersClient4);
        var repos4 = Substitute.For<IRepositoriesClient>();
        var readOnlyPerms = new RepositoryPermissions(admin: false, push: false, triage: true, maintain: false, pull: true);
        var publicRepoObj = (Repository)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Repository));
        typeof(Repository).GetProperty(nameof(Repository.Permissions))?.SetValue(publicRepoObj, readOnlyPerms);
        repos4.Get("org", "public-repo").Returns(Task.FromResult(publicRepoObj));
        client4.Repository.Returns(repos4);

        var svc4 = new GitHubService(12345, pem, 67890, "ghp_pat_token", client4);
        await Assert.ThrowsAsync<InvalidOperationException>(() => svc4.VerifyCollaboratorPermissionProbeAsync("org", "public-repo"));
    }

    [Fact]
    public async Task GetFileContentWithShaAsync_AndUpdateFileContentIfUnchangedAsync_PassesExpectedShaAndPropagates409Conflict()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            var (service, client) = CreateTestService(pem);
            var reposClient = Substitute.For<IRepositoriesClient>();
            var contentClient = Substitute.For<IRepositoryContentsClient>();
            reposClient.Content.Returns(contentClient);
            client.Repository.Returns(reposClient);

            // 1. Populated Content + Sha returns directly without GetRawContentByRef
            var rcDirect = (RepositoryContent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RepositoryContent));
            typeof(RepositoryContent).GetProperty(nameof(RepositoryContent.Sha))?.SetValue(rcDirect, "blob-sha-1");
            typeof(RepositoryContent).GetProperty(nameof(RepositoryContent.EncodedContent))?.SetValue(
                rcDirect, Convert.ToBase64String(Encoding.UTF8.GetBytes("Name: curl\nVersion: 8.21.0\n")));
            contentClient.GetAllContentsByRef("owner", "repo", "SPECS/curl/curl.spec", "main")
                .Returns(Task.FromResult<IReadOnlyList<RepositoryContent>>(new[] { rcDirect }));

            var snapshot1 = await service.GetFileContentWithShaAsync("owner", "repo", "SPECS/curl/curl.spec", "main");
            Assert.NotNull(snapshot1);
            Assert.Equal("blob-sha-1", snapshot1!.BlobSha);
            Assert.Contains("Version: 8.21.0", snapshot1.Content);
            await contentClient.DidNotReceiveWithAnyArgs().GetRawContentByRef(default!, default!, default!, default!);

            // 2. Empty Content falls back to GetRawContentByRef while retaining authoritative Sha
            var rcFallback = (RepositoryContent)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RepositoryContent));
            typeof(RepositoryContent).GetProperty(nameof(RepositoryContent.Sha))?.SetValue(rcFallback, "blob-sha-raw");
            contentClient.GetAllContentsByRef("owner", "repo", "SPECS/big/big.spec", "main")
                .Returns(Task.FromResult<IReadOnlyList<RepositoryContent>>(new[] { rcFallback }));
            contentClient.GetRawContentByRef("owner", "repo", "SPECS/big/big.spec", "main")
                .Returns(Task.FromResult(Encoding.UTF8.GetBytes("Name: big\n")));

            var snapshot2 = await service.GetFileContentWithShaAsync("owner", "repo", "SPECS/big/big.spec", "main");
            Assert.NotNull(snapshot2);
            Assert.Equal("blob-sha-raw", snapshot2!.BlobSha);
            Assert.Equal("Name: big\n", snapshot2.Content);

            // 3. UpdateFileContentIfUnchangedAsync passes expectedBlobSha directly without re-fetching GetAllContentsByRef
            contentClient.ClearReceivedCalls();
            var updatedSet = (RepositoryContentChangeSet)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(RepositoryContentChangeSet));
            var updatedCommit = (Octokit.Commit)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Octokit.Commit));
            typeof(Octokit.Commit).GetProperty(nameof(Octokit.Commit.Sha))?.SetValue(updatedCommit, "commit-cas-ok");
            typeof(RepositoryContentChangeSet).GetProperty(nameof(RepositoryContentChangeSet.Commit))?.SetValue(updatedSet, updatedCommit);
            contentClient.UpdateFile("owner", "repo", "SPECS/curl/curl.spec", Arg.Any<UpdateFileRequest>())
                .Returns(Task.FromResult(updatedSet));

            var commitSha = await service.UpdateFileContentIfUnchangedAsync(
                "owner", "repo", "SPECS/curl/curl.spec", "bump curl", "new-body", "autoupdate/curl", "blob-sha-1");
            Assert.Equal("commit-cas-ok", commitSha);
            await contentClient.DidNotReceiveWithAnyArgs().GetAllContentsByRef(default!, default!, default!, default!);
            await contentClient.Received(1).UpdateFile(
                "owner",
                "repo",
                "SPECS/curl/curl.spec",
                Arg.Is<UpdateFileRequest>(r => r.Sha == "blob-sha-1" && r.Branch == "autoupdate/curl"));

            // 4. Empty expectedBlobSha rejected; 409 Conflict propagates unmodified
            await Assert.ThrowsAsync<ArgumentException>(() =>
                service.UpdateFileContentIfUnchangedAsync("owner", "repo", "SPECS/curl/curl.spec", "msg", "body", "branch", ""));

            contentClient.UpdateFile("owner", "repo", "SPECS/curl/curl.spec", Arg.Any<UpdateFileRequest>())
                .Returns<Task<RepositoryContentChangeSet>>(_ => throw new ApiException("Conflict", HttpStatusCode.Conflict));
            var conflictEx = await Assert.ThrowsAsync<ApiException>(() =>
                service.UpdateFileContentIfUnchangedAsync("owner", "repo", "SPECS/curl/curl.spec", "msg", "body", "branch", "stale-sha"));
            Assert.Equal(HttpStatusCode.Conflict, conflictEx.StatusCode);
        }
    }

    [Fact]
    public async Task FindOpenPullRequestsByHeadShaAsync_UsesDirectHeadFilterAndFallsBackToSearchWithShaMatch()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            var (service, client) = CreateTestService(pem);
            var prClient = Substitute.For<IPullRequestsClient>();
            var searchClient = Substitute.For<ISearchClient>();
            client.PullRequest.Returns(prClient);
            client.Search.Returns(searchClient);

            static PullRequest MakePr(int number, string headSha, ItemState state = ItemState.Open)
            {
                var pr = (PullRequest)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(PullRequest));
                typeof(PullRequest).GetProperty(nameof(PullRequest.Number))?.SetValue(pr, number);
                typeof(PullRequest).GetProperty(nameof(PullRequest.State))?.SetValue(pr, new StringEnum<ItemState>(state));
                var head = (GitReference)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GitReference));
                typeof(GitReference).GetProperty(nameof(GitReference.Sha))?.SetValue(head, headSha);
                typeof(PullRequest).GetProperty(nameof(PullRequest.Head))?.SetValue(pr, head);
                return pr;
            }

            // 1. Direct fork head lookup strips refs/heads/ and matches Head.Sha without hitting Search
            prClient.GetAllForRepository(
                    "owner",
                    "repo",
                    Arg.Is<PullRequestRequest>(r => r.State == ItemStateFilter.Open && r.Head == "fork-user:feat"))
                .Returns(Task.FromResult<IReadOnlyList<PullRequest>>(new[]
                {
                    MakePr(10, "other-sha"),
                    MakePr(11, "target-sha")
                }));

            var direct = await service.FindOpenPullRequestsByHeadShaAsync("owner", "repo", "fork-user", "refs/heads/feat", "target-sha");
            Assert.Single(direct);
            Assert.Equal(11, direct[0].Number);
            await searchClient.DidNotReceiveWithAnyArgs().SearchIssues(default!);

            // 2. Empty direct result falls back to Search API and filters strictly by Open + Head.Sha
            prClient.GetAllForRepository("owner", "repo", Arg.Any<PullRequestRequest>())
                .Returns(Task.FromResult<IReadOnlyList<PullRequest>>(Array.Empty<PullRequest>()));

            var issueMatch = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
            typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(issueMatch, 22);
            var issueClosed = (Issue)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Issue));
            typeof(Issue).GetProperty(nameof(Issue.Number))?.SetValue(issueClosed, 23);
            var searchRes = (SearchIssuesResult)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SearchIssuesResult));
            typeof(SearchIssuesResult).GetProperty(nameof(SearchIssuesResult.Items))?.SetValue(searchRes, new List<Issue> { issueMatch, issueClosed });
            searchClient.SearchIssues(Arg.Is<SearchIssuesRequest>(r => r.Term.Contains("fallback-sha"))).Returns(Task.FromResult(searchRes));

            prClient.Get("owner", "repo", 22).Returns(Task.FromResult(MakePr(22, "fallback-sha", ItemState.Open)));
            prClient.Get("owner", "repo", 23).Returns(Task.FromResult(MakePr(23, "fallback-sha", ItemState.Closed)));

            var fallback = await service.FindOpenPullRequestsByHeadShaAsync("owner", "repo", "fork-user", "feat", "fallback-sha");
            Assert.Single(fallback);
            Assert.Equal(22, fallback[0].Number);
        }
    }

    [Fact]
    public async Task VerifyPackageUpdateWritePermissionAsync_ClassicPatVsFineGrainedPat_ReportsVerifiedOrPartialAndFailsFast()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            // 1. GitHub App installation returns "verified"
            var (appService, appClient) = CreateTestService(pem);
            var appsClient = Substitute.For<IGitHubAppsClient>();
            appClient.GitHubApps.Returns(appsClient);
            var perms = (InstallationPermissions)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(InstallationPermissions));
            var writePerm = (StringEnum<InstallationReadWritePermissionLevel>?)new StringEnum<InstallationReadWritePermissionLevel>(InstallationReadWritePermissionLevel.Write);
            var readPerm = (StringEnum<InstallationReadWritePermissionLevel>?)new StringEnum<InstallationReadWritePermissionLevel>(InstallationReadWritePermissionLevel.Read);
            typeof(InstallationPermissions).GetProperty(nameof(InstallationPermissions.Contents))?.SetValue(perms, writePerm);
            typeof(InstallationPermissions).GetProperty(nameof(InstallationPermissions.PullRequests))?.SetValue(perms, writePerm);
            typeof(InstallationPermissions).GetProperty(nameof(InstallationPermissions.Issues))?.SetValue(perms, writePerm);
            typeof(InstallationPermissions).GetProperty(nameof(InstallationPermissions.Actions))?.SetValue(perms, readPerm);
            var inst = (Installation)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Installation));
            typeof(Installation).GetProperty(nameof(Installation.Permissions))?.SetValue(inst, perms);
            appsClient.GetRepositoryInstallationForCurrent("owner", "repo").Returns(Task.FromResult(inst));

            Assert.Equal("verified", await appService.VerifyPackageUpdateWritePermissionAsync("owner", "repo"));

            // 2. Classic PAT with X-OAuth-Scopes: repo -> "verified"; missing repo -> fails fast
            var patClient = Substitute.For<IGitHubClient>();
            var conn = Substitute.For<IConnection>();
            patClient.Connection.Returns(conn);
            var reposClient = Substitute.For<IRepositoriesClient>();
            var contentClient = Substitute.For<IRepositoryContentsClient>();
            reposClient.Content.Returns(contentClient);
            var prClient = Substitute.For<IPullRequestsClient>();
            var issueClient = Substitute.For<IIssuesClient>();
            var labelsClient = Substitute.For<IIssuesLabelsClient>();
            issueClient.Labels.Returns(labelsClient);
            var actionsClient = Substitute.For<IActionsClient>();
            var wfClient = Substitute.For<IActionsWorkflowsClient>();
            var runsClient = Substitute.For<IActionsWorkflowRunsClient>();
            wfClient.Runs.Returns(runsClient);
            actionsClient.Workflows.Returns(wfClient);
            patClient.Repository.Returns(reposClient);
            patClient.PullRequest.Returns(prClient);
            patClient.Issue.Returns(issueClient);
            patClient.Actions.Returns(actionsClient);

            var pushRepo = (Repository)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Repository));
            typeof(Repository).GetProperty(nameof(Repository.Permissions))?.SetValue(
                pushRepo, new RepositoryPermissions(admin: false, maintain: false, push: true, triage: true, pull: true));
            typeof(Repository).GetProperty(nameof(Repository.Private))?.SetValue(pushRepo, true);

            static IApiResponse<Repository> MakeRepoResponse(Repository repoObj, IReadOnlyDictionary<string, string> headers)
            {
                var httpResp = Substitute.For<IResponse>();
                httpResp.Headers.Returns(headers);
                var apiResp = Substitute.For<IApiResponse<Repository>>();
                apiResp.Body.Returns(repoObj);
                apiResp.HttpResponse.Returns(httpResp);
                return apiResp;
            }

            var classicOkResp = MakeRepoResponse(pushRepo, new Dictionary<string, string> { ["X-OAuth-Scopes"] = "repo, read:org" });
            conn.Get<Repository>(ApiUrls.Repository("owner", "repo"), Arg.Any<IDictionary<string, string>>(), "application/vnd.github+json", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(classicOkResp));

            var classicSvc = new GitHubService(123456, pem, 789012, "ghp_classic", patClient);
            Assert.Equal("verified", await classicSvc.VerifyPackageUpdateWritePermissionAsync("owner", "repo"));

            var classicMissingScopeResp = MakeRepoResponse(pushRepo, new Dictionary<string, string> { ["X-OAuth-Scopes"] = "read:org" });
            conn.Get<Repository>(ApiUrls.Repository("owner", "repo"), Arg.Any<IDictionary<string, string>>(), "application/vnd.github+json", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(classicMissingScopeResp));
            var exMissingScope = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                classicSvc.VerifyPackageUpdateWritePermissionAsync("owner", "repo"));
            Assert.Contains("X-OAuth-Scopes", exMissingScope.Message);

            // 3. Fine-grained PAT (no X-OAuth-Scopes) passing 4 probes (404 empty repo tolerated on Contents) -> "partial"; 403 on PullRequests fails fast
            var finePatResp = MakeRepoResponse(pushRepo, new Dictionary<string, string>());
            conn.Get<Repository>(ApiUrls.Repository("owner", "repo"), Arg.Any<IDictionary<string, string>>(), "application/vnd.github+json", Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(finePatResp));
            var notFoundResp = Substitute.For<IResponse>();
            notFoundResp.StatusCode.Returns(HttpStatusCode.NotFound);
            contentClient.GetAllContents("owner", "repo").Returns<Task<IReadOnlyList<RepositoryContent>>>(_ => throw new NotFoundException(notFoundResp));

            var fineSvc = new GitHubService(123456, pem, 789012, "github_pat_fine", patClient);
            Assert.Equal("partial", await fineSvc.VerifyPackageUpdateWritePermissionAsync("owner", "repo"));

            var forbiddenResp = Substitute.For<IResponse>();
            forbiddenResp.StatusCode.Returns(HttpStatusCode.Forbidden);
            prClient.GetAllForRepository("owner", "repo", Arg.Any<PullRequestRequest>(), Arg.Any<ApiOptions>())
                .Returns<Task<IReadOnlyList<PullRequest>>>(_ => throw new ForbiddenException(forbiddenResp));
            var exPrForbidden = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                fineSvc.VerifyPackageUpdateWritePermissionAsync("owner", "repo"));
            Assert.Contains("Pull requests: Read and write", exPrForbidden.Message);
        }
    }

    [Fact]
    public async Task GetIssueCommentsAsync_PassesPageSize100ApiOptionsForEfficientFullPagination()
    {
        var (pem, rsa) = GenerateRsaKeyPair();
        using (rsa)
        {
            var (service, client) = CreateTestService(pem);
            var issueClient = Substitute.For<IIssuesClient>();
            var commentsClient = Substitute.For<IIssueCommentsClient>();
            issueClient.Comment.Returns(commentsClient);
            client.Issue.Returns(issueClient);
            commentsClient.GetAllForIssue("owner", "repo", 55L, Arg.Any<ApiOptions>())
                .Returns(Task.FromResult<IReadOnlyList<IssueComment>>(Array.Empty<IssueComment>()));

            var comments = await service.GetIssueCommentsAsync("owner", "repo", 55);

            Assert.Empty(comments);
            await commentsClient.Received(1).GetAllForIssue(
                "owner",
                "repo",
                55L,
                Arg.Is<ApiOptions>(o => o.PageSize == 100 && o.PageCount == null));
        }
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData(null, false)]
    [InlineData("ghp_pat_token", true)]
    public void IsPatMode_ReflectsPresenceOfBotPat(string? botPat, bool expectedPatMode)
    {
        var (pem, _) = GenerateRsaKeyPair();
        var client = Substitute.For<IGitHubClient>();
        var service = new GitHubService(123456, pem, 789012, botPat, client);

        Assert.Equal(expectedPatMode, service.IsPatMode);
    }

    [Theory]
    [InlineData("abaci-bot[bot]", AccountType.Bot, "abaci-bot", false, true)]
    [InlineData("abaci-bot[bot]", AccountType.Bot, "abaci-bot[bot]", false, true)]
    [InlineData("abaci-bot", AccountType.User, "abaci-bot", false, false)]
    [InlineData("abaci-bot[bot]", AccountType.User, "abaci-bot", false, false)]
    [InlineData("abaci-bot[bot]", null, "abaci-bot", false, false)]
    [InlineData("other-bot[bot]", AccountType.Bot, "abaci-bot", false, false)]
    [InlineData("abaci-pat", AccountType.User, "abaci-pat", true, true)]
    [InlineData("abaci-pat", null, "abaci-pat", true, true)]
    [InlineData("abaci-pat[bot]", AccountType.Bot, "abaci-pat", true, false)]
    [InlineData("abaci-bot[bot]", AccountType.Bot, "", false, false)]
    public void BotCommitOwnership_IsOwnBotComment_EnforcesStrictModeAndAccountType(
        string? authorLogin,
        AccountType? accountType,
        string? resolvedBotLogin,
        bool isPatMode,
        bool expected)
    {
        var user = (User)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(User));
        typeof(User).GetProperty(nameof(User.Login))?.SetValue(user, authorLogin);
        typeof(User).GetProperty(nameof(User.Type))?.SetValue(user, accountType);

        var comment = (IssueComment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(IssueComment));
        typeof(IssueComment).GetProperty(nameof(IssueComment.User))?.SetValue(comment, user);

        Assert.Equal(expected, BotCommitOwnership.IsOwnBotComment(comment, resolvedBotLogin, isPatMode));
    }

    [Fact]
    public async Task BotCommitOwnership_ResolveOwnBotCommentIdentityAsync_HandlesLiveFallbackAndFailure()
    {
        var appProvider = Substitute.For<IBotIdentityProvider>();
        appProvider.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-bot");
        appProvider.IsPatMode.Returns(false);
        Assert.Equal(("abaci-bot", false), await BotCommitOwnership.ResolveOwnBotCommentIdentityAsync(appProvider, "ignored", false));

        var patProvider = Substitute.For<IBotIdentityProvider>();
        patProvider.GetBotLoginAsync(Arg.Any<CancellationToken>()).Returns("abaci-pat");
        patProvider.IsPatMode.Returns(true);
        Assert.Equal(("abaci-pat", true), await BotCommitOwnership.ResolveOwnBotCommentIdentityAsync(patProvider, null, false));

        var failingProvider = Substitute.For<IBotIdentityProvider>();
        failingProvider.GetBotLoginAsync(Arg.Any<CancellationToken>())
            .Returns<string>(_ => throw new HttpRequestException("Down"));
        Assert.Equal(("fallback-pat", true), await BotCommitOwnership.ResolveOwnBotCommentIdentityAsync(failingProvider, "fallback-pat", configuredPatMode: true));
        Assert.Equal((null, false), await BotCommitOwnership.ResolveOwnBotCommentIdentityAsync(failingProvider, null, configuredPatMode: false));

        Assert.Equal(("aqua-rium", false), await BotCommitOwnership.ResolveOwnBotCommentIdentityAsync(null, "aqua-rium", configuredPatMode: false));
    }

    private sealed class ControllableHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public ControllableHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return _handler(request, cancellationToken);
        }
    }
}
