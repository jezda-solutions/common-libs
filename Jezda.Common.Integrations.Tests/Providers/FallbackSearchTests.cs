using Jezda.Common.Integrations.Abstractions;
using Jezda.Common.Integrations.Abstractions.Enums;
using Jezda.Common.Integrations.Abstractions.Models;
using Xunit;

namespace Jezda.Common.Integrations.Tests.Providers;

/// <summary>
/// Covers the default implementation of <see cref="IExternalTaskProvider.SearchTasksAsync"/> — the
/// one every provider without a native search inherits (Jira, Trello, ClickUp, Monday).
/// </summary>
public class FallbackSearchTests
{
    [Fact]
    public async Task FansOutOverProjectsAndMatchesTitleCaseInsensitively()
    {
        IExternalTaskProvider provider = new FakeProvider(
            projects: ["alpha", "beta"],
            tasksByProject: new()
            {
                ["alpha"] = [("1", "Fix WEBHOOK retry"), ("2", "Unrelated")],
                ["beta"] = [("3", "webhook cleanup")]
            });

        var result = await provider.SearchTasksAsync("token", "webhook");

        Assert.Equal(2, result.Count);
        Assert.Equal(["1", "3"], result.Select(t => t.Id));
        // ProjectId survives the fan-out — it is what a consumer keys a stored row on.
        Assert.Equal("alpha", result[0].ProjectId);
        Assert.Equal("beta", result[1].ProjectId);
        // The project walked names a task whose own payload did not.
        Assert.Equal("Alpha project", result[0].ProjectName);
        Assert.Equal("Beta project", result[1].ProjectName);
    }

    [Fact]
    public async Task KeepsTheProjectNameATaskAlreadyCarries()
    {
        IExternalTaskProvider provider = new FakeProvider(
            projects: ["alpha"],
            tasksByProject: new() { ["alpha"] = [("1", "webhook")] },
            taskProjectName: "Name from the task");

        var result = await provider.SearchTasksAsync("token", "webhook");

        Assert.Equal("Name from the task", Assert.Single(result).ProjectName);
    }

    [Fact]
    public async Task MatchesOnExternalIdAsWellAsTitle()
    {
        IExternalTaskProvider provider = new FakeProvider(
            projects: ["alpha"],
            tasksByProject: new() { ["alpha"] = [("412", "Nothing to do with the term")] });

        var result = await provider.SearchTasksAsync("token", "412");

        Assert.Single(result);
    }

    [Fact]
    public async Task StopsCallingProjectsOnceTheLimitIsReached()
    {
        var provider = new FakeProvider(
            projects: ["alpha", "beta", "gamma"],
            tasksByProject: new()
            {
                ["alpha"] = [("1", "match"), ("2", "match")],
                ["beta"] = [("3", "match")],
                ["gamma"] = [("4", "match")]
            });

        var result = await ((IExternalTaskProvider)provider).SearchTasksAsync("token", "match", limit: 2);

        Assert.Equal(2, result.Count);
        // Every extra project is another HTTP round trip nobody is waiting for: after "alpha"
        // filled the limit, "beta" and "gamma" must not be fetched.
        Assert.Equal(["alpha"], provider.RequestedProjects);
    }

    [Fact]
    public async Task TrimsOverflowFromTheLastProjectToTheLimit()
    {
        IExternalTaskProvider provider = new FakeProvider(
            projects: ["alpha"],
            tasksByProject: new() { ["alpha"] = [("1", "match"), ("2", "match"), ("3", "match")] });

        var result = await provider.SearchTasksAsync("token", "match", limit: 2);

        Assert.Equal(2, result.Count);
    }

    [Theory]
    [InlineData("", 20)]
    [InlineData("   ", 20)]
    [InlineData("match", 0)]
    [InlineData("match", -1)]
    public async Task NothingToSearchFor_ReturnsEmptyWithoutTouchingTheProvider(string term, int limit)
    {
        // A blank term must never become "every task in the account" — that is the enumeration this
        // whole route exists to stop doing.
        var provider = new FakeProvider(projects: ["alpha"], tasksByProject: new() { ["alpha"] = [("1", "match")] });

        var result = await ((IExternalTaskProvider)provider).SearchTasksAsync("token", term, limit);

        Assert.Empty(result);
        Assert.False(provider.ProjectsRequested);
    }

    /// <summary>
    /// Implements only the three original members, so <c>SearchTasksAsync</c> resolves to the
    /// interface's default body — which is exactly what is under test.
    /// </summary>
    private sealed class FakeProvider(
        List<string> projects,
        Dictionary<string, List<(string Id, string Title)>> tasksByProject,
        string? taskProjectName = null) : IExternalTaskProvider
    {
        public List<string> RequestedProjects { get; } = [];

        public bool ProjectsRequested { get; private set; }

        public ExternalProvider Provider => ExternalProvider.Jira;

        public Task<ConnectionValidationResult> ValidateConnectionAsync(string accessToken, string? baseUrl = null, CancellationToken cancellationToken = default)
            => Task.FromResult(ConnectionValidationResult.Accepted);

        public Task<IReadOnlyList<ExternalProjectDto>> GetProjectsAsync(string accessToken, string? baseUrl = null, CancellationToken cancellationToken = default)
        {
            ProjectsRequested = true;

            return Task.FromResult<IReadOnlyList<ExternalProjectDto>>(
                [.. projects.Select(p => new ExternalProjectDto { Id = p, Path = p, Name = $"{char.ToUpperInvariant(p[0])}{p[1..]} project", Provider = ExternalProvider.Jira })]);
        }

        public Task<IReadOnlyList<ExternalTaskDto>> GetTasksAsync(string accessToken, string projectId, string? baseUrl = null, CancellationToken cancellationToken = default)
        {
            RequestedProjects.Add(projectId);

            var tasks = tasksByProject.TryGetValue(projectId, out var t) ? t : [];

            return Task.FromResult<IReadOnlyList<ExternalTaskDto>>(
                [.. tasks.Select(x => new ExternalTaskDto
                {
                    Id = x.Id,
                    Title = x.Title,
                    ProjectId = projectId,
                    ProjectName = taskProjectName,
                    Provider = ExternalProvider.Jira
                })]);
        }
    }
}
