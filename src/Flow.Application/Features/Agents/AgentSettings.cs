using Flow.Application.Abstractions;
using Flow.Application.Exceptions;
using Flow.Application.Security;
using Flow.Shared.Contracts.Agents;
using MediatR;
using DomainMode = Flow.Domain.Entities.AgentMode;

namespace Flow.Application.Features.Agents;

public sealed record GetAgentSettingsQuery(Guid ActorId, Guid BoardId) : IRequest<AgentSettingsResponse>;

public sealed record UpdateAgentSettingsCommand(Guid ActorId, Guid BoardId, AgentMode Mode) : IRequest<AgentSettingsResponse>;

internal sealed class AgentSettingsHandler(
    ActorResolver actors,
    IProjectAccess projectAccess,
    IPermissionService permissions,
    IBoardRepository boards,
    IAgentModels models,
    IUnitOfWork unitOfWork)
    : IRequestHandler<GetAgentSettingsQuery, AgentSettingsResponse>,
      IRequestHandler<UpdateAgentSettingsCommand, AgentSettingsResponse>
{
    public async Task<AgentSettingsResponse> Handle(GetAgentSettingsQuery request, CancellationToken cancellationToken)
    {
        var actor = await actors.ResolveAsync(request.ActorId, cancellationToken);
        var access = await projectAccess.GetAsync(actor, request.BoardId, cancellationToken);
        if (!access.CanView)
            throw new ProjectNotFoundException();

        var mode = await boards.GetAgentModeAsync(request.BoardId, cancellationToken) ?? throw new ProjectNotFoundException();
        return ToResponse(mode, access);
    }

    public async Task<AgentSettingsResponse> Handle(UpdateAgentSettingsCommand request, CancellationToken cancellationToken)
    {
        var actor = await actors.ResolveAsync(request.ActorId, cancellationToken);
        var access = await projectAccess.GetAsync(actor, request.BoardId, cancellationToken);
        permissions.EnsureCanManageGit(access);

        var board = await boards.GetByIdAsync(request.BoardId, cancellationToken) ?? throw new ProjectNotFoundException();
        var mode = request.Mode switch
        {
            AgentMode.Local when models.LocalModel is null =>
                throw new InvalidOperationException("На сервере не настроен локальный провайдер OpenCode."),
            AgentMode.Local => DomainMode.Local,
            AgentMode.Subscription when string.IsNullOrWhiteSpace(models.SubscriptionModel) =>
                throw new InvalidOperationException("На сервере не настроена модель OpenCode по подписке."),
            AgentMode.Subscription => DomainMode.Subscription,
            _ => throw new ArgumentException("Неизвестный режим OpenCode.", nameof(request.Mode))
        };
        if (board.SetAgentMode(mode))
            await unitOfWork.SaveChangesAsync(cancellationToken);

        return ToResponse(board.AgentMode, access);
    }

    private AgentSettingsResponse ToResponse(DomainMode mode, ProjectAccessInfo access) => new(
        mode switch
        {
            DomainMode.Local => AgentMode.Local,
            DomainMode.Subscription => AgentMode.Subscription,
            _ => throw new InvalidOperationException("Неизвестный режим OpenCode в настройках проекта.")
        },
        models.LocalModel,
        models.SubscriptionModel,
        access.Has(Domain.Entities.ProjectPermission.RunAgent));
}
