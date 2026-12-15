using Flow.Shared.Contracts.Agents;
using MediatR;

namespace Flow.Application.Features.Agents.Commands.TaskRequirementsReviewCommand;

/// <summary>
/// Обработчик - <see cref="TaskRequirementsReviewCommandHandler"/>
/// </summary>
public sealed record TaskRequirementsReviewCommand(
    Guid ActorId,
    Guid BoardId,
    string Title,
    string Description,
    Guid? TaskId = null,
    AgentMode? ExpectedMode = null) : IRequest<TaskRequirementsResponse>;
