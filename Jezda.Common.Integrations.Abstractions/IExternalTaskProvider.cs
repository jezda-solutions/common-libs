using Jezda.Common.Integrations.Abstractions.Enums;
using Jezda.Common.Integrations.Abstractions.Models;

namespace Jezda.Common.Integrations.Abstractions;

public interface IExternalTaskProvider
{
    ExternalProvider Provider { get; }

    /// <summary>
    /// Tells whether the provider accepts the token and, if not, why, asking it unless the token
    /// cannot be sent.
    /// </summary>
    /// <remarks>
    /// What counts as a rejected token differs per provider, with the <see cref="Enums.TokenRejectionReason"/> it gets:
    /// <list type="bullet">
    /// <item><description>Azure DevOps: on the check for projects, 401 is <c>InvalidToken</c> and 403 is <c>AccessDenied</c> (a missing Project scope, Conditional Access, an IP allow list or a WAF). A sign-in page there is <c>SignInPage</c>. On the check for work items, which runs only once projects passed, any refusal is <c>MissingScope</c> (Work Items (Read)).</description></item>
    /// <item><description>GitHub: 401 is <c>InvalidToken</c>. A 403 can be a rate limit, a login-attempt lockout or an address block, so it is not a rejection.</description></item>
    /// <item><description>Jira: 401 is <c>InvalidToken</c>, unless <c>X-Seraph-LoginReason</c> is <c>AUTHENTICATION_DENIED</c>: the CAPTCHA was triggered and needs a sign-in through the website, which throws. A 403 is not a rejection.</description></item>
    /// <item><description>ClickUp: 401 is <c>InvalidToken</c>.</description></item>
    /// <item><description>Monday.com: 401 is <c>InvalidToken</c>; a rejection code in a GraphQL error on status 200 or 403 is <c>MissingScope</c> for <c>missingRequiredPermissions</c>, <c>AccessDenied</c> for <c>USER_ACCESS_DENIED</c> and <c>InvalidToken</c> for the others. An IP restriction or a temporary API block is not a rejection.</description></item>
    /// <item><description>Trello: 401 is <c>InvalidToken</c>, for a bad key as well as a bad token.</description></item>
    /// </list>
    /// GitHub, ClickUp, Monday.com and Trello send the token as it is in a header, so one with a character
    /// outside printable ASCII, such as a pasted smart quote or line break, is <c>NotSendable</c> without a
    /// request. For Trello, so is a key or token with a quote mark or a backslash.
    /// Handle every exception as "could not check", not only the ones listed here, so an outage or a
    /// rate limit does not read as a bad token. The resilience pipeline can also throw Polly's
    /// <c>TimeoutRejectedException</c> or <c>BrokenCircuitException</c>, which derive from none of them.
    /// </remarks>
    /// <returns>
    /// <see cref="ConnectionValidationResult.Accepted"/> if the token is accepted; otherwise a rejection
    /// with its reason, only if the provider rejected the token or it cannot go in a header.
    /// </returns>
    /// <exception cref="HttpRequestException">The request failed, or the provider answered with any other failure.</exception>
    /// <exception cref="OperationCanceledException">The request was cancelled or <c>HttpClient.Timeout</c> elapsed.</exception>
    /// <exception cref="System.Text.Json.JsonException">Monday.com answered status 200 with a body that is not the expected JSON.</exception>
    /// <exception cref="ArgumentException">The base URL is missing where the provider needs one, or the token has the wrong format.</exception>
    Task<ConnectionValidationResult> ValidateConnectionAsync(
        string accessToken,
        string? baseUrl = null,
        CancellationToken cancellationToken = default);

    /// <exception cref="ArgumentException">
    /// GitHub, ClickUp, Monday.com and Trello: the token has a character outside printable ASCII (for
    /// Trello also a quote mark or a backslash), so it cannot go in a header. Thrown before any request,
    /// so it is neither retried nor counted by the circuit breaker.
    /// </exception>
    Task<IReadOnlyList<ExternalProjectDto>> GetProjectsAsync(
        string accessToken,
        string? baseUrl = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the tasks of one project.
    /// </summary>
    /// <param name="accessToken">The provider token.</param>
    /// <param name="projectId">
    /// The project's <see cref="ExternalProjectDto.Id"/>, which keeps working after a rename. Its
    /// current <see cref="ExternalProjectDto.Path"/> is accepted too, so a row stored as a path keeps
    /// working until the project is renamed; after that the call can fail, so migrate such rows to
    /// the id. Whichever was passed, <see cref="ExternalTaskDto.ProjectId"/> is the durable id.
    /// </param>
    /// <param name="baseUrl">The organisation or site address, for providers that need one.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    /// <exception cref="ArgumentException">
    /// GitHub, ClickUp, Monday.com and Trello: the token has a character outside printable ASCII (for
    /// Trello also a quote mark or a backslash), so it cannot go in a header. Thrown before any request,
    /// so it is neither retried nor counted by the circuit breaker.
    /// Also when a provider rejects <paramref name="projectId"/>: every provider, Trello included, rejects
    /// a null or blank one, and ClickUp and Monday.com accept only digits.
    /// </exception>
    Task<IReadOnlyList<ExternalTaskDto>> GetTasksAsync(
        string accessToken,
        string projectId,
        string? baseUrl = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds tasks matching <paramref name="searchTerm"/> without enumerating every project.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This exists for interactive lookups — a user typing into a task picker — where
    /// <see cref="GetProjectsAsync"/> followed by <see cref="GetTasksAsync"/> per project is one
    /// round trip per project and far too slow to sit behind a keystroke.
    /// </para>
    /// <para>
    /// <b>The default implementation is that slow fan-out.</b> It keeps implementors that have
    /// nothing better compiling and working, but it costs <c>1 + N</c> requests and filters in
    /// memory. Any provider whose API can search server-side should override it;
    /// <c>GitHubTaskProvider</c> and <c>AzureDevOpsTaskProvider</c> do.
    /// </para>
    /// <para>
    /// <b>The fallback is best-effort, not exhaustive.</b> It can only see what
    /// <see cref="GetTasksAsync"/> returns, and a provider may return a truncated first page there —
    /// ClickUp takes its API default. A task past that cut is simply not found, and the caller cannot
    /// tell that apart from "no such task". Overriding with a native search is the fix; paging
    /// <see cref="GetTasksAsync"/> is the other. Jira and Monday.com read every page, so nothing is
    /// cut there, but a large project costs one request per 100 issues in Jira and per 500 items in
    /// Monday.com.
    /// </para>
    /// <para>
    /// Matching in the fallback is case-insensitive on <see cref="ExternalTaskDto.Title"/> and
    /// <see cref="ExternalTaskDto.Id"/>. An override may match more (labels, description,
    /// assignee), and may match less where the provider's API leaves no choice — GitHub scopes to
    /// <c>involves:@me</c>, Azure DevOps matches title only. A narrower scope must be documented on
    /// the override, because the picker then behaves differently per provider.
    /// </para>
    /// </remarks>
    /// <param name="searchTerm">
    /// The user's text. Callers are expected to have trimmed it and rejected the empty case; an
    /// implementation given whitespace returns an empty list rather than every task in the account.
    /// </param>
    /// <param name="limit">Maximum number of results to return. Implementations may return fewer.</param>
    /// <exception cref="ArgumentException">
    /// GitHub, ClickUp, Monday.com and Trello: the token has a character outside printable ASCII (for
    /// Trello also a quote mark or a backslash), so it cannot go in a header. Thrown before any request,
    /// so it is neither retried nor counted by the circuit breaker.
    /// </exception>
    Task<IReadOnlyList<ExternalTaskDto>> SearchTasksAsync(
        string accessToken,
        string searchTerm,
        int limit = 20,
        string? baseUrl = null,
        CancellationToken cancellationToken = default)
        => SearchByFanOutAsync(this, accessToken, searchTerm, limit, baseUrl, cancellationToken);

    /// <summary>
    /// The fallback search: list every project, list every task in each, filter in memory.
    /// </summary>
    /// <remarks>
    /// A static helper rather than inline in the default body so an override can still reach it —
    /// a provider whose native search covers only part of its surface can fall back to this for the
    /// rest without reimplementing it.
    /// </remarks>
    static async Task<IReadOnlyList<ExternalTaskDto>> SearchByFanOutAsync(
        IExternalTaskProvider provider,
        string accessToken,
        string searchTerm,
        int limit,
        string? baseUrl,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(searchTerm) || limit <= 0)
        {
            return [];
        }

        var term = searchTerm.Trim();
        var projects = await provider.GetProjectsAsync(accessToken, baseUrl, cancellationToken);
        var matches = new List<ExternalTaskDto>();

        foreach (var project in projects)
        {
            // Stop calling the provider once we have enough: the caller asked for `limit` results,
            // and each extra project is another HTTP round trip nobody is waiting for.
            if (matches.Count >= limit)
            {
                break;
            }

            var tasks = await provider.GetTasksAsync(accessToken, project.Id, baseUrl, cancellationToken);

            // The project being walked is the one place every provider's name is known, so a task whose
            // own payload did not carry it (Trello, ClickUp) still reaches the caller named.
            matches.AddRange(tasks
                .Where(t =>
                    t.Title.Contains(term, StringComparison.OrdinalIgnoreCase)
                    || t.Id.Contains(term, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.ProjectName is not null ? t : new ExternalTaskDto
                {
                    Id = t.Id,
                    Title = t.Title,
                    Status = t.Status,
                    Url = t.Url,
                    ProjectId = t.ProjectId,
                    ProjectName = project.Name,
                    Provider = t.Provider
                }));
        }

        return matches.Count > limit ? matches[..limit] : matches;
    }
}
