using Flow.Application.Abstractions;
using Flow.Application.Exceptions;
using Flow.Application.Features.Agents.Commands;
using Flow.Application.Security;
using Flow.Domain.Entities;

namespace Flow.Application.Features.Ai;

internal sealed class AiAccess(ActorResolver actors, IProjectAccess projects, IBoardRepository boards,
    ITaskItemRepository tasks)
{
    public async Task<AgentProfile> CheckAsync(AiPartition partition, Guid? taskId, CancellationToken token)
    {
        var actor = await actors.ResolveAsync(partition.ActorId, token);
        var access = await projects.GetAsync(actor, partition.BoardId, token);
        AgentRequestGuard.EnsureCanRun(access);
        if (taskId is { } id && (await tasks.GetByIdAsync(id, token))?.BoardId != partition.BoardId)
            throw new ProjectNotFoundException();
        return await boards.GetAgentProfileAsync(partition.BoardId, token) ?? throw new ProjectNotFoundException();
    }
}
