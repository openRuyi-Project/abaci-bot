using System.Collections.Concurrent;
using System.Net;
using abaci_bot.Options;
using abaci_bot.Services;
using Octokit;
using Octokit.Webhooks;
using Octokit.Webhooks.Events;
using Octokit.Webhooks.Events.IssueComment;
using Octokit.Webhooks.Events.PullRequest;
using Octokit.Webhooks.Events.PullRequestReview;
using Octokit.Webhooks.Events.PullRequestReviewComment;
using PullRequest = Octokit.PullRequest;
using PullRequestAction = Octokit.Webhooks.Events.PullRequest.PullRequestAction;
using PullRequestFile = Octokit.PullRequestFile;
using PullRequestReviewAction = Octokit.Webhooks.Events.PullRequestReview.PullRequestReviewAction;
using PullRequestReviewCommentAction = Octokit.Webhooks.Events.PullRequestReviewComment.PullRequestReviewCommentAction;
using WebhookPullRequestReviewEvent = Octokit.Webhooks.Events.PullRequestReviewEvent;

namespace abaci_bot.Contexts;

public enum PullRequestEventType
{
    PullRequest,
    Review,
    IssueComment,
    ReviewComment,
    WorkflowRun
}

/// <summary>
/// Categorizes the outcome of a post-lock <see cref="PullRequestContext.RefreshAsync"/> call.
/// </summary>
public enum RefreshOutcome
{
    Unknown = 0,
    Refreshed,
    Gone,
    NonRetriableFailure,
    InvalidState,
    TransientFailure
}

/// <summary>
/// Typed outcome returned by <see cref="PullRequestContext.RefreshAsync"/> so callers can distinguish
/// expected 404 removals, non-retriable client/state errors, and transient infrastructure failures.
/// </summary>
public readonly record struct RefreshResult(RefreshOutcome Outcome, Exception? Error = null)
{
    public bool IsRefreshed => Outcome == RefreshOutcome.Refreshed;
}

/// <summary>
/// Represents a governance module finding section queued for consolidated pull request comment output.
/// </summary>
public sealed record PendingCommentSection(
    string Body,
    bool IncludeGeneralDocs = false,
    IReadOnlyList<DocumentationLink>? DocumentationLinks = null,
    bool IsRebuildGate = false);

/// <summary>
/// Represents an idempotent single-marker notice comment lifecycle action queued by a module
/// and flushed by <see cref="Pipelines.PullRequestPipeline"/> after label synchronization.
/// </summary>
public sealed record NoticeIntent(string Marker, string? Body, long? ExistingCommentId = null, bool Delete = false);

/// <summary>
/// Encapsulates the runtime context and lazy-loaded dependencies for evaluating pull request governance rules.
/// Pulls complexity downward by sharing file content caches, author emails, and team rosters across all modules.
/// </summary>
public class PullRequestContext
{
    private readonly IGitHubService _gitHubService;
    private readonly IFileContentCache _fileContentCache;
    private bool _isRefreshed;

    /// <summary>
    /// Thread-safe file content and Git blob cache shared across modules or pipeline events.
    /// </summary>
    public IFileContentCache FileContentCache => _fileContentCache;

    /// <summary>
    /// Cancellation token associated with the current pipeline execution.
    /// </summary>
    public CancellationToken CancellationToken { get; }

    /// <summary>
    /// Raw HTTP webhook delivery headers, if provided by the webhook endpoint.
    /// </summary>
    public WebhookHeaders? Headers { get; }

    /// <summary>
    /// The category of GitHub webhook event that initiated this governance context.
    /// </summary>
    public PullRequestEventType EventType { get; }

    /// <summary>
    /// The repository owner or organization login.
    /// </summary>
    public string Owner { get; }

    /// <summary>
    /// The repository name.
    /// </summary>
    public string Repo { get; }

    /// <summary>
    /// The pull request number.
    /// </summary>
    public int PrNumber { get; }

    /// <summary>
    /// The SHA of the pull request HEAD commit.
    /// </summary>
    public string HeadSha { get; private set; }

    /// <summary>
    /// The target branch name of the pull request.
    /// </summary>
    public string? BaseBranch { get; private set; }

    /// <summary>
    /// Indicates whether the pull request is marked as a draft.
    /// </summary>
    public bool IsDraft { get; private set; }

    /// <summary>
    /// Indicates whether the pull request has been merged, or null if undetermined at event ingestion time.
    /// </summary>
    public bool? IsMerged { get; private set; }

    /// <summary>
    /// Effective locale resolved for user-facing governance replies on this pull request.
    /// </summary>
    public string? PreferredLocale { get; set; }

    /// <summary>
    /// The remote pull request state string (e.g. "open", "closed") from the authoritative PR entity.
    /// </summary>
    public string? RemoteState { get; private set; }

    /// <summary>
    /// The title of the pull request or associated issue.
    /// </summary>
    public string Title { get; private set; }

    /// <summary>
    /// Prior title carried on pull request <c>edited</c> webhook deliveries when the title changed.
    /// </summary>
    public string? PreviousTitle { get; }

    /// <summary>
    /// The markdown description body of the pull request or comment.
    /// </summary>
    public string? Body { get; private set; }

    /// <summary>
    /// The GitHub login username of the user who triggered the webhook event.
    /// </summary>
    public string? SenderLogin { get; }

    /// <summary>
    /// The account type of the sender (e.g., "User", "Bot").
    /// </summary>
    public string? SenderType { get; }

    /// <summary>
    /// The GitHub login username of the pull request author.
    /// </summary>
    public string? AuthorLogin { get; }

    /// <summary>
    /// Action verb from the GitHub webhook payload (e.g. "opened", "synchronize", "submitted", "created").
    /// </summary>
    public string Action { get; }

    /// <summary>
    /// The action sub-type if this context originated from a pull request event.
    /// </summary>
    public PullRequestAction? PullRequestAction { get; }

    /// <summary>
    /// The action sub-type if this context originated from a pull request review event.
    /// </summary>
    public PullRequestReviewAction? PullRequestReviewAction { get; }

    /// <summary>
    /// The action sub-type if this context originated from an issue comment event.
    /// </summary>
    public IssueCommentAction? IssueCommentAction { get; }

    /// <summary>
    /// The action sub-type if this context originated from a pull request review comment event.
    /// </summary>
    public PullRequestReviewCommentAction? PullRequestReviewCommentAction { get; }

    /// <summary>
    /// Original pull request webhook event payload, if applicable.
    /// </summary>
    public PullRequestEvent? PullRequestEvent { get; }

    /// <summary>
    /// Original review webhook event payload, if applicable.
    /// </summary>
    public WebhookPullRequestReviewEvent? PullRequestReviewEvent { get; }

    /// <summary>
    /// Original comment webhook event payload, if applicable.
    /// </summary>
    public IssueCommentEvent? IssueCommentEvent { get; }

    /// <summary>
    /// Original review comment webhook event payload, if applicable.
    /// </summary>
    public PullRequestReviewCommentEvent? PullRequestReviewCommentEvent { get; }

    /// <summary>
    /// Lazily fetches the list of files modified by this pull request.
    /// Evaluated at most once per webhook delivery and shared across all modules.
    /// </summary>
    public Lazy<Task<IReadOnlyList<PullRequestFile>>> ChangedFiles { get; }

    /// <summary>
    /// Lazily fetches the commit author's email via the base repository API.
    /// Catches transient API errors and returns null rather than crashing the pipeline.
    /// </summary>
    public Lazy<Task<string?>> AuthorEmail { get; }

    /// <summary>
    /// Indicates whether fetching the commit author's email failed due to a transient API or network exception.
    /// Used by identity governance modules to avoid clearing valid contributor labels on uncertainty.
    /// </summary>
    public bool AuthorEmailLookupFailed { get; private set; }

    /// <summary>
    /// Holds the typed outcome from the most recent call to <see cref="RefreshAsync"/>, if any.
    /// </summary>
    public RefreshResult? LastRefreshResult { get; private set; }

    /// <summary>
    /// Holds the exception encountered during the most recent call to <see cref="RefreshAsync"/>, if any.
    /// Derived from <see cref="LastRefreshResult"/> to preserve a single source of truth.
    /// </summary>
    public Exception? LastRefreshException => LastRefreshResult?.Error;

    /// <summary>
    /// Lazily fetches the captain team member logins for authorization checks.
    /// </summary>
    public Lazy<Task<HashSet<string>>> TeamCaptains { get; }

    /// <summary>
    /// Lazily fetches existing issue/PR comments for idempotent self-healing comment checks.
    /// </summary>
    public Lazy<Task<IReadOnlyList<IssueComment>>> IssueComments { get; }

    /// <summary>
    /// Lazily fetches the fresh, authoritative remote pull request object from the GitHub API.
    /// Evaluated at most once per webhook delivery and shared across all modules.
    /// </summary>
    public Lazy<Task<PullRequest>> PullRequest { get; private set; }

    /// <summary>
    /// Case-insensitive set of label names currently applied to the pull request.
    /// Initialized from the webhook payload or populated lazily.
    /// </summary>
    public HashSet<string> ExistingLabels { get; }

    /// <summary>
    /// Indicates whether the pull request currently carries the "Workflow: Blocked" label.
    /// </summary>
    public bool IsBlocked => ExistingLabels.Contains(GitHubLabels.WorkflowBlocked);

    /// <summary>
    /// Indicates whether the pull request is currently in the open state.
    /// </summary>
    public bool IsOpen => !IsClosed;

    /// <summary>
    /// Indicates whether the pull request is closed or merged.
    /// When refreshed post-lock, the refreshed remote entity state is authoritative.
    /// </summary>
    public bool IsClosed => _isRefreshed
        ? (IsMerged == true || string.Equals(RemoteState, "closed", StringComparison.OrdinalIgnoreCase))
        : (IsMerged == true ||
           PullRequestAction == Octokit.Webhooks.Events.PullRequest.PullRequestAction.Closed ||
           string.Equals(RemoteState, "closed", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(PullRequestEvent?.PullRequest?.State?.StringValue, "closed", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(PullRequestReviewEvent?.PullRequest?.State?.StringValue, "closed", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(PullRequestReviewCommentEvent?.PullRequest?.State?.StringValue, "closed", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Indicates whether the pull request has reached a terminal lifecycle state (closed, merged, or tagged as Complete).
    /// </summary>
    public bool IsTerminal => IsClosed || ExistingLabels.Contains(GitHubLabels.WorkflowComplete);

    /// <summary>
    /// Labels that governance modules intend to add to the pull request.
    /// The pipeline applies mutual-exclusion rules and syncs these in a batch at the end.
    /// Preserves insertion order to support deterministic conflict resolution.
    /// </summary>
    public ISet<string> LabelsToAdd { get; } = new OrderedSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Labels that governance modules intend to remove from the pull request.
    /// Preserves insertion order to support deterministic conflict resolution.
    /// </summary>
    public ISet<string> LabelsToRemove { get; } = new OrderedSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The label set this run intends after the modules that already ran: existing labels minus
    /// those staged for removal plus those staged for addition. Lets a later module read a state
    /// that an earlier, lower-priority module has already decided, instead of the stale pre-run
    /// snapshot. Mutex arbitration happens after every module, so an addition here is still
    /// provisional and must be treated as "likely" rather than "confirmed".
    /// </summary>
    public IReadOnlyCollection<string> EffectiveLabels
    {
        get
        {
            var effective = new HashSet<string>(ExistingLabels, StringComparer.OrdinalIgnoreCase);
            effective.ExceptWith(LabelsToRemove);
            effective.UnionWith(LabelsToAdd);
            return effective;
        }
    }

    /// <summary>
    /// Pending comment sections to be consolidated and posted to the pull request.
    /// </summary>
    public List<PendingCommentSection> PendingComments { get; } = new();

    /// <summary>
    /// Queues a formatted finding section onto <see cref="PendingComments"/>.
    /// </summary>
    public void AddPendingComment(
        string body,
        bool includeGeneralDocs = false,
        IReadOnlyList<DocumentationLink>? documentationLinks = null,
        bool isRebuildGate = false)
    {
        var linksSnapshot = documentationLinks
            ?.Select(static link => link is null ? null! : link with { })
            .ToArray();
        var normalizedIsRebuildGate = isRebuildGate ||
            (!string.IsNullOrEmpty(body) &&
             body.Contains(Services.GovernanceCommentFormatter.RebuildGateCommentMarker, StringComparison.Ordinal));
        PendingComments.Add(new PendingCommentSection(body, includeGeneralDocs, linksSnapshot, normalizedIsRebuildGate));
    }

    /// <summary>
    /// Standalone single-marker notice lifecycle intents (create/update/delete) flushed after consolidated comments.
    /// </summary>
    public List<NoticeIntent> PendingNotices { get; } = new();

    /// <summary>
    /// Cross-module item dictionary for passing lightweight intermediate state between modules.
    /// </summary>
    public ConcurrentDictionary<string, object?> Items { get; } = new();

    /// <summary>
    /// Binary ABI difference analysis result, if evaluated during workflow run or CI completion.
    /// </summary>
    public AbiDiffResult? AbiResult { get; set; }

    /// <summary>
    /// Target milestone number to assign to the pull request after label writes and recovery complete.
    /// Executed in its own isolated post-label stage without rolling back committed labels on failure.
    /// </summary>
    public int? TargetMilestone { get; set; }

    public PullRequestContext(
        IGitHubService gitHubService,
        string teamName,
        WebhookHeaders? headers,
        PullRequestEventType eventType,
        string owner,
        string repo,
        int prNumber,
        string headSha,
        string? baseBranch,
        bool isDraft,
        bool? isMerged,
        string title,
        string? body,
        string? senderLogin,
        string? authorLogin,
        string action,
        IEnumerable<string> existingLabels,
        PullRequestAction? prAction = null,
        PullRequestReviewAction? reviewAction = null,
        IssueCommentAction? commentAction = null,
        PullRequestEvent? prEvent = null,
        string? senderType = null,
        WebhookPullRequestReviewEvent? reviewEvent = null,
        IssueCommentEvent? commentEvent = null,
        PullRequestReviewCommentAction? reviewCommentAction = null,
        PullRequestReviewCommentEvent? reviewCommentEvent = null,
        IFileContentCache? fileContentCache = null,
        string? previousTitle = null,
        CancellationToken cancellationToken = default)
    {
        _gitHubService = gitHubService;
        _fileContentCache = fileContentCache ?? new FileContentCache();
        CancellationToken = cancellationToken;
        Headers = headers;
        EventType = eventType;
        Owner = owner;
        Repo = repo;
        PrNumber = prNumber;
        HeadSha = headSha;
        BaseBranch = baseBranch;
        IsDraft = isDraft;
        IsMerged = isMerged;
        Title = title;
        PreviousTitle = previousTitle ?? (prEvent as PullRequestEditedEvent)?.Changes?.Title?.From;
        Body = body;
        SenderLogin = senderLogin;
        SenderType = senderType;
        AuthorLogin = authorLogin;
        Action = action;
        PullRequestAction = prAction;
        PullRequestReviewAction = reviewAction;
        IssueCommentAction = commentAction;
        PullRequestReviewCommentAction = reviewCommentAction;
        PullRequestEvent = prEvent;
        PullRequestReviewEvent = reviewEvent;
        IssueCommentEvent = commentEvent;
        PullRequestReviewCommentEvent = reviewCommentEvent;
        RemoteState = prEvent?.PullRequest?.State?.StringValue
            ?? reviewEvent?.PullRequest?.State?.StringValue
            ?? reviewCommentEvent?.PullRequest?.State?.StringValue;

        ExistingLabels = new HashSet<string>(existingLabels, StringComparer.OrdinalIgnoreCase);

        ChangedFiles = new Lazy<Task<IReadOnlyList<PullRequestFile>>>(() =>
            _gitHubService.GetPullRequestFilesAsync(Owner, Repo, PrNumber, CancellationToken));

        AuthorEmail = new Lazy<Task<string?>>(async () =>
        {
            try
            {
                var email = await _gitHubService.GetPullRequestAuthorEmailAsync(Owner, Repo, PrNumber, CancellationToken);
                AuthorEmailLookupFailed = false;
                return email;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                AuthorEmailLookupFailed = true;
                // Define error out of existence: an email lookup failure should not block governance.
                Console.WriteLine($"Warning: Failed to get commit author email for PR #{PrNumber}: {ex.Message}");
                return null;
            }
        });

        TeamCaptains = new Lazy<Task<HashSet<string>>>(async () =>
        {
            var members = await _gitHubService.GetTeamMembersAsync(Owner, teamName, CancellationToken);
            return new HashSet<string>(members, StringComparer.OrdinalIgnoreCase);
        });

        IssueComments = new Lazy<Task<IReadOnlyList<IssueComment>>>(() =>
            _gitHubService.GetIssueCommentsAsync(Owner, Repo, PrNumber, CancellationToken));

        // Invariant assertion: PullRequestPipeline aborts before executing modules if RefreshAsync fails or returns 404.
        // This guard guarantees downstream modules receive an authoritative non-null PullRequest instance.
        PullRequest = new Lazy<Task<PullRequest>>(async () =>
            await _gitHubService.GetPullRequestAsync(Owner, Repo, PrNumber, CancellationToken)
            ?? throw new InvalidOperationException($"Pull request #{PrNumber} not found on repository {Owner}/{Repo}."));
    }


    /// <summary>
    /// Creates a PullRequestContext from a native GitHub pull request event.
    /// </summary>
    public static PullRequestContext FromPullRequestEvent(
        IGitHubService gitHub,
        string teamName,
        WebhookHeaders? headers,
        PullRequestEvent prEvent,
        PullRequestAction action,
        CancellationToken cancellationToken = default) =>
        FromPullRequestEvent(gitHub, teamName, headers, prEvent, action, fileContentCache: null, cancellationToken);

    /// <summary>
    /// Creates a PullRequestContext from a native GitHub pull request event with an explicit file content cache.
    /// </summary>
    public static PullRequestContext FromPullRequestEvent(
        IGitHubService gitHub,
        string teamName,
        WebhookHeaders? headers,
        PullRequestEvent prEvent,
        PullRequestAction action,
        IFileContentCache? fileContentCache,
        CancellationToken cancellationToken = default)
    {
        var owner = prEvent.Repository?.Owner?.Login ?? string.Empty;
        var repo = prEvent.Repository?.Name ?? string.Empty;
        var prNumber = (int)prEvent.PullRequest.Number;
        var labels = GitHubWebhookProcessor.GetLabelNames(prEvent.PullRequest.Labels);

        return new PullRequestContext(
            gitHubService: gitHub,
            teamName: teamName,
            headers: headers,
            eventType: PullRequestEventType.PullRequest,
            owner: owner,
            repo: repo,
            prNumber: prNumber,
            headSha: prEvent.PullRequest.Head?.Sha ?? string.Empty,
            baseBranch: prEvent.PullRequest.Base?.Ref,
            isDraft: prEvent.PullRequest.Draft,
            isMerged: prEvent.PullRequest.Merged,
            title: prEvent.PullRequest.Title ?? string.Empty,
            body: prEvent.PullRequest.Body,
            senderLogin: prEvent.Sender?.Login,
            authorLogin: prEvent.PullRequest.User?.Login,
            action: action.ToString(),
            existingLabels: labels,
            prAction: action,
            prEvent: prEvent,
            senderType: prEvent.Sender?.Type?.ToString(),
            fileContentCache: fileContentCache,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Creates a PullRequestContext from an authoritative Octokit PullRequest model.
    /// </summary>
    public static PullRequestContext FromPullRequest(
        IGitHubService gitHub,
        string teamName,
        string owner,
        string repo,
        PullRequest pullRequest,
        WebhookHeaders? headers = null,
        CancellationToken cancellationToken = default) =>
        FromPullRequest(gitHub, teamName, owner, repo, pullRequest, headers, fileContentCache: null, cancellationToken);

    /// <summary>
    /// Creates a PullRequestContext from an authoritative Octokit PullRequest model with an explicit file content cache.
    /// </summary>
    public static PullRequestContext FromPullRequest(
        IGitHubService gitHub,
        string teamName,
        string owner,
        string repo,
        PullRequest pullRequest,
        WebhookHeaders? headers,
        IFileContentCache? fileContentCache,
        CancellationToken cancellationToken = default)
    {
        return FromPullRequestInternal(
            gitHub,
            teamName,
            owner,
            repo,
            pullRequest,
            PullRequestEventType.PullRequest,
            action: PullRequestAction.Synchronize.ToString(),
            prAction: PullRequestAction.Synchronize,
            headers: headers,
            fileContentCache: fileContentCache,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Creates a PullRequestContext from a GitHub workflow_run event associated with a pull request.
    /// </summary>
    public static PullRequestContext FromWorkflowRun(
        IGitHubService gitHub,
        string teamName,
        string owner,
        string repo,
        PullRequest pullRequest,
        AbiDiffResult? abiResult = null,
        WebhookHeaders? headers = null,
        CancellationToken cancellationToken = default) =>
        FromWorkflowRun(gitHub, teamName, owner, repo, pullRequest, abiResult, headers, fileContentCache: null, cancellationToken);

    /// <summary>
    /// Creates a PullRequestContext from a GitHub workflow_run event associated with a pull request with an explicit file content cache.
    /// </summary>
    public static PullRequestContext FromWorkflowRun(
        IGitHubService gitHub,
        string teamName,
        string owner,
        string repo,
        PullRequest pullRequest,
        AbiDiffResult? abiResult,
        WebhookHeaders? headers,
        IFileContentCache? fileContentCache,
        CancellationToken cancellationToken = default)
    {
        var ctx = FromPullRequestInternal(
            gitHub,
            teamName,
            owner,
            repo,
            pullRequest,
            PullRequestEventType.WorkflowRun,
            action: "completed",
            prAction: null,
            headers: headers,
            fileContentCache: fileContentCache,
            cancellationToken: cancellationToken);

        ctx.AbiResult = abiResult;
        return ctx;
    }

    private static PullRequestContext FromPullRequestInternal(
        IGitHubService gitHub,
        string teamName,
        string owner,
        string repo,
        PullRequest pullRequest,
        PullRequestEventType eventType,
        string action,
        PullRequestAction? prAction,
        WebhookHeaders? headers,
        IFileContentCache? fileContentCache = null,
        CancellationToken cancellationToken = default)
    {
        var labels = pullRequest.Labels?
            .Select(l => l.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return new PullRequestContext(
            gitHubService: gitHub,
            teamName: teamName,
            headers: headers,
            eventType: eventType,
            owner: owner,
            repo: repo,
            prNumber: pullRequest.Number,
            headSha: pullRequest.Head?.Sha ?? string.Empty,
            baseBranch: pullRequest.Base?.Ref,
            isDraft: pullRequest.Draft,
            isMerged: pullRequest.Merged,
            title: pullRequest.Title ?? string.Empty,
            body: pullRequest.Body,
            senderLogin: pullRequest.User?.Login,
            authorLogin: pullRequest.User?.Login,
            action: action,
            existingLabels: labels,
            prAction: prAction,
            senderType: pullRequest.User?.Type?.ToString(),
            fileContentCache: fileContentCache,
            cancellationToken: cancellationToken);
    }


    /// <summary>
    /// Creates a PullRequestContext from a native GitHub pull request review event.
    /// </summary>
    public static PullRequestContext FromReviewEvent(
        IGitHubService gitHub,
        string teamName,
        WebhookHeaders? headers,
        WebhookPullRequestReviewEvent reviewEvent,
        PullRequestReviewAction action,
        CancellationToken cancellationToken = default) =>
        FromReviewEvent(gitHub, teamName, headers, reviewEvent, action, fileContentCache: null, cancellationToken);

    /// <summary>
    /// Creates a PullRequestContext from a native GitHub pull request review event with an explicit file content cache.
    /// </summary>
    public static PullRequestContext FromReviewEvent(
        IGitHubService gitHub,
        string teamName,
        WebhookHeaders? headers,
        WebhookPullRequestReviewEvent reviewEvent,
        PullRequestReviewAction action,
        IFileContentCache? fileContentCache,
        CancellationToken cancellationToken = default)
    {
        var owner = reviewEvent.Repository?.Owner?.Login ?? string.Empty;
        var repo = reviewEvent.Repository?.Name ?? string.Empty;
        var prNumber = (int)reviewEvent.PullRequest.Number;
        var labels = GitHubWebhookProcessor.GetLabelNames(reviewEvent.PullRequest.Labels);

        return new PullRequestContext(
            gitHubService: gitHub,
            teamName: teamName,
            headers: headers,
            eventType: PullRequestEventType.Review,
            owner: owner,
            repo: repo,
            prNumber: prNumber,
            headSha: reviewEvent.PullRequest.Head?.Sha ?? string.Empty,
            baseBranch: reviewEvent.PullRequest.Base?.Ref,
            isDraft: reviewEvent.PullRequest.Draft,
            isMerged: null,
            title: reviewEvent.PullRequest.Title ?? string.Empty,
            body: reviewEvent.PullRequest.Body,
            senderLogin: reviewEvent.Sender?.Login,
            authorLogin: reviewEvent.PullRequest.User?.Login,
            action: action.ToString(),
            existingLabels: labels,
            reviewAction: action,
            senderType: reviewEvent.Sender?.Type?.ToString(),
            reviewEvent: reviewEvent,
            fileContentCache: fileContentCache,
            cancellationToken: cancellationToken);
    }


    /// <summary>
    /// Creates a PullRequestContext from an issue comment event on a pull request.
    /// Avoids upfront remote PR API calls; PR details are loaded on-demand via the Lazy PullRequest property.
    /// </summary>
    public static PullRequestContext FromIssueCommentEvent(
        IGitHubService gitHub,
        string teamName,
        WebhookHeaders? headers,
        IssueCommentEvent commentEvent,
        IssueCommentAction action,
        CancellationToken cancellationToken = default) =>
        FromIssueCommentEvent(gitHub, teamName, headers, commentEvent, action, fileContentCache: null, cancellationToken);

    /// <summary>
    /// Creates a PullRequestContext from an issue comment event on a pull request with an explicit file content cache.
    /// </summary>
    public static PullRequestContext FromIssueCommentEvent(
        IGitHubService gitHub,
        string teamName,
        WebhookHeaders? headers,
        IssueCommentEvent commentEvent,
        IssueCommentAction action,
        IFileContentCache? fileContentCache,
        CancellationToken cancellationToken = default)
    {
        var owner = commentEvent.Repository?.Owner?.Login ?? string.Empty;
        var repo = commentEvent.Repository?.Name ?? string.Empty;
        var prNumber = (int)commentEvent.Issue.Number;
        var labels = GitHubWebhookProcessor.GetLabelNames(commentEvent.Issue.Labels);
        var author = commentEvent.Issue.User?.Login;

        return new PullRequestContext(
            gitHubService: gitHub,
            teamName: teamName,
            headers: headers,
            eventType: PullRequestEventType.IssueComment,
            owner: owner,
            repo: repo,
            prNumber: prNumber,
            headSha: string.Empty,
            baseBranch: null,
            isDraft: false,
            isMerged: null,
            title: commentEvent.Issue.Title ?? string.Empty,
            body: commentEvent.Comment?.Body,
            senderLogin: commentEvent.Sender?.Login,
            authorLogin: author,
            action: action.ToString(),
            existingLabels: labels,
            commentAction: action,
            senderType: commentEvent.Sender?.Type?.ToString(),
            commentEvent: commentEvent,
            fileContentCache: fileContentCache,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Creates a PullRequestContext from a native GitHub pull request inline review comment event.
    /// </summary>
    public static PullRequestContext FromReviewCommentEvent(
        IGitHubService gitHub,
        string teamName,
        WebhookHeaders? headers,
        PullRequestReviewCommentEvent reviewCommentEvent,
        PullRequestReviewCommentAction action,
        CancellationToken cancellationToken = default) =>
        FromReviewCommentEvent(gitHub, teamName, headers, reviewCommentEvent, action, fileContentCache: null, cancellationToken);

    /// <summary>
    /// Creates a PullRequestContext from a native GitHub pull request inline review comment event with an explicit file content cache.
    /// </summary>
    public static PullRequestContext FromReviewCommentEvent(
        IGitHubService gitHub,
        string teamName,
        WebhookHeaders? headers,
        PullRequestReviewCommentEvent reviewCommentEvent,
        PullRequestReviewCommentAction action,
        IFileContentCache? fileContentCache,
        CancellationToken cancellationToken = default)
    {
        var owner = reviewCommentEvent.Repository?.Owner?.Login ?? string.Empty;
        var repo = reviewCommentEvent.Repository?.Name ?? string.Empty;
        var prNumber = (int)reviewCommentEvent.PullRequest.Number;
        var labels = GitHubWebhookProcessor.GetLabelNames(reviewCommentEvent.PullRequest.Labels);

        return new PullRequestContext(
            gitHubService: gitHub,
            teamName: teamName,
            headers: headers,
            eventType: PullRequestEventType.ReviewComment,
            owner: owner,
            repo: repo,
            prNumber: prNumber,
            headSha: reviewCommentEvent.PullRequest.Head?.Sha ?? string.Empty,
            baseBranch: reviewCommentEvent.PullRequest.Base?.Ref,
            isDraft: reviewCommentEvent.PullRequest.Draft,
            isMerged: null,
            title: reviewCommentEvent.PullRequest.Title ?? string.Empty,
            body: reviewCommentEvent.Comment?.Body,
            senderLogin: reviewCommentEvent.Sender?.Login,
            authorLogin: reviewCommentEvent.PullRequest.User?.Login,
            action: action.ToString(),
            existingLabels: labels,
            reviewCommentAction: action,
            reviewCommentEvent: reviewCommentEvent,
            senderType: reviewCommentEvent.Sender?.Type?.ToString(),
            fileContentCache: fileContentCache,
            cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Asynchronous overload for backward compatibility with existing callers.
    /// </summary>
    public static Task<PullRequestContext> FromIssueCommentEventAsync(
        IGitHubService gitHub,
        string teamName,
        WebhookHeaders? headers,
        IssueCommentEvent commentEvent,
        IssueCommentAction action,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(FromIssueCommentEvent(gitHub, teamName, headers, commentEvent, action, fileContentCache: null, cancellationToken));

    /// <summary>
    /// Asynchronous overload for backward compatibility with an explicit file content cache.
    /// </summary>
    public static Task<PullRequestContext> FromIssueCommentEventAsync(
        IGitHubService gitHub,
        string teamName,
        WebhookHeaders? headers,
        IssueCommentEvent commentEvent,
        IssueCommentAction action,
        IFileContentCache? fileContentCache,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(FromIssueCommentEvent(gitHub, teamName, headers, commentEvent, action, fileContentCache, cancellationToken));
    }

    /// <summary>
    /// Fetches file contents with thread-safe path-and-SHA caching.
    /// Subsequent calls for the same path and SHA return the cached content without network I/O.
    /// </summary>
    public Task<string> GetFileContentAsync(string path, string? sha = null, CancellationToken cancellationToken = default) =>
        GetFileContentAsync(path, sha, blobSha: null, cancellationToken);

    /// <summary>
    /// Fetches file contents with thread-safe path-and-SHA caching.
    /// Subsequent calls for the same path and SHA/blobSha return the cached content without network I/O.
    /// Supports cross-context caching by blobSha (when available) to avoid redundant requests on multi-commit PRs.
    /// </summary>
    public Task<string> GetFileContentAsync(string path, string? sha, string? blobSha, CancellationToken cancellationToken = default)
    {
        var targetSha = sha ?? HeadSha;
        var cacheRef = !string.IsNullOrWhiteSpace(blobSha) ? blobSha : targetSha;
        var key = $"{Owner}/{Repo}:{path}@{cacheRef}";
        var token = cancellationToken != default ? cancellationToken : CancellationToken;

        var sharedTask = _fileContentCache.GetOrCreateAsync(
            key,
            () => _gitHubService.GetFileContentAsync(Owner, Repo, path, targetSha, CancellationToken.None));

        return token.CanBeCanceled ? sharedTask.WaitAsync(token) : sharedTask;
    }

    /// <summary>
    /// Refreshes the pull request state and existing labels from GitHub after acquiring the concurrency lock.
    /// Ensures that modules and mutex calculation evaluate against current remote state rather than stale webhook payloads.
    /// Returns a typed <see cref="RefreshResult"/> distinguishing authoritative refresh, 404 <see cref="RefreshOutcome.Gone"/>,
    /// non-retriable failures, invalid remote payloads, and transient infrastructure failures (in which case
    /// <see cref="LastRefreshException"/> is populated and webhook payload state is retained).
    /// </summary>
    public async Task<RefreshResult> RefreshAsync(CancellationToken cancellationToken = default)
    {
        RefreshResult Record(RefreshResult result)
        {
            LastRefreshResult = result;
            return result;
        }

        var token = cancellationToken != default ? cancellationToken : CancellationToken;
        PullRequest? freshPr;
        try
        {
            freshPr = await _gitHubService.GetPullRequestAsync(Owner, Repo, PrNumber, token);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (NotFoundException ex)
        {
            return Record(new RefreshResult(RefreshOutcome.Gone, ex));
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return Record(new RefreshResult(RefreshOutcome.Gone, ex));
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return Record(new RefreshResult(RefreshOutcome.Gone, ex));
        }
        catch (Exception ex)
        {
            var outcome = TransientErrorPolicy.IsNonRetriable(ex)
                ? RefreshOutcome.NonRetriableFailure
                : RefreshOutcome.TransientFailure;
            return Record(new RefreshResult(outcome, ex));
        }

        if (freshPr == null)
            return Record(new RefreshResult(RefreshOutcome.Gone));

        if (freshPr.Labels == null)
        {
            var invalidEx = new InvalidOperationException(
                $"Refresh for {Owner}/{Repo}#{PrNumber} returned a pull request without a Labels collection.");
            return Record(new RefreshResult(RefreshOutcome.InvalidState, invalidEx));
        }

        ExistingLabels.Clear();
        foreach (var label in freshPr.Labels)
        {
            if (!string.IsNullOrWhiteSpace(label.Name))
            {
                ExistingLabels.Add(label.Name);
            }
        }

        // The post-lock remote state is authoritative for draft, merge, and lifecycle state.
        // Webhook event actions determine whether governance executes, but fresh entity determines actual state.
        IsDraft = freshPr.Draft;
        IsMerged = freshPr.Merged;
        RemoteState = freshPr.State.StringValue;
        _isRefreshed = true;
        if (!string.IsNullOrEmpty(freshPr.Title))
            Title = freshPr.Title;
        if (EventType != PullRequestEventType.IssueComment && freshPr.Body != null)
            Body = freshPr.Body;
        if (!string.IsNullOrEmpty(freshPr.Head?.Sha))
            HeadSha = freshPr.Head.Sha;
        if (!string.IsNullOrEmpty(freshPr.Base?.Ref))
            BaseBranch = freshPr.Base.Ref;

        PullRequest = new Lazy<Task<PullRequest>>(() => Task.FromResult(freshPr));
        return Record(new RefreshResult(RefreshOutcome.Refreshed));
    }

    /// <summary>
    /// Declaratively reconciles a set of module-managed labels against a predicate.
    /// Labels satisfying the predicate are staged in <see cref="LabelsToAdd"/>;
    /// pre-existing labels that do not satisfy the predicate are staged in <see cref="LabelsToRemove"/>.
    /// </summary>
    public void ReconcileLabels(IReadOnlyCollection<string> managedLabels, Func<string, bool> isDesired)
    {
        foreach (var label in managedLabels)
        {
            if (isDesired(label))
            {
                LabelsToAdd.Add(label);
            }
            else if (ExistingLabels.Contains(label))
            {
                LabelsToRemove.Add(label);
            }
        }
    }

    /// <summary>
    /// Declaratively reconciles a set of module-managed labels against an exact desired label.
    /// If <paramref name="desiredLabel"/> matches a managed label, it is staged for addition;
    /// all other pre-existing managed labels are staged for removal.
    /// If <paramref name="desiredLabel"/> is null, all pre-existing managed labels are staged for removal.
    /// </summary>
    public void ReconcileLabels(IReadOnlyCollection<string> managedLabels, string? desiredLabel)
    {
        ReconcileLabels(managedLabels, label => string.Equals(label, desiredLabel, StringComparison.OrdinalIgnoreCase));
    }
    /// <summary>
    /// Evaluates whether the sender who triggered this webhook event is either the pull request author,
    /// a declared bot account, or matches known bot patterns/whitelists.
    /// Pulls complexity downward by preventing individual modules from duplicating bot detection logic.
    /// </summary>
    public bool IsSenderAuthorOrBot(IEnumerable<string>? botWhitelist = null)
    {
        if (string.IsNullOrWhiteSpace(SenderLogin))
            return false;

        // 1. Check if sender is the PR author
        if (!string.IsNullOrWhiteSpace(AuthorLogin) &&
            string.Equals(SenderLogin, AuthorLogin, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 2. Delegate to centralized bot detector
        return BotDetectionHelper.IsBot(SenderLogin, SenderType, botWhitelist);
    }
}
