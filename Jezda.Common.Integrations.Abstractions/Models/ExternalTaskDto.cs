using Jezda.Common.Integrations.Abstractions.Enums;

namespace Jezda.Common.Integrations.Abstractions.Models;

public sealed class ExternalTaskDto
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public string? Status { get; init; }

    public string? Url { get; init; }

    /// <summary>
    /// The owning project's durable id, equal to <see cref="ExternalProjectDto.Id"/>. Bind the task
    /// to its project by this value.
    /// </summary>
    public required string ProjectId { get; init; }

    /// <summary>
    /// The owning project's display name, equal to <see cref="ExternalProjectDto.Name"/> when the
    /// provider's answer carried it. Null when it did not: show nothing rather than
    /// <see cref="ProjectId"/>, which can be a GUID or a number.
    /// </summary>
    /// <remarks>
    /// For display only. It can change on the provider's side, so never key on it.
    /// </remarks>
    public string? ProjectName { get; init; }

    public required ExternalProvider Provider { get; init; }
}
