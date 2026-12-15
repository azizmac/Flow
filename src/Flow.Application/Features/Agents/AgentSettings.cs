using Flow.Application.Abstractions;
using Flow.Application.Exceptions;
using Flow.Application.Features.Agents.Commands;
using Flow.Application.Security;
using Flow.Domain.Entities;
using Flow.Shared.Contracts.Agents;
using MediatR;
using AgentMode = Flow.Shared.Contracts.Agents.AgentMode;
using DomainMode = Flow.Domain.Entities.AgentMode;

namespace Flow.Application.Features.Agents;

public sealed record GetAgentSettingsQuery(Guid ActorId, Guid BoardId) : IRequest<AgentSettingsResponse>;

public sealed record GetAgentModelsQuery(Guid ActorId, Guid BoardId) : IRequest<AgentModelCatalogResponse>;

public sealed record GetAgentRunModelsQuery(Guid ActorId, Guid BoardId) : IRequest<AgentModelCatalogResponse>;

public sealed record UpdateAgentSettingsCommand(Guid ActorId, Guid BoardId, AgentMode Mode,
    string? Model = null, string? Variant = null) : IRequest<AgentSettingsResponse>;

internal sealed class AgentSettingsHandler(
    ActorResolver actors,
    IProjectAccess projectAccess,
    IPermissionService permissions,
    IBoardRepository boards,
    IAgentModels models,
    IAgentModelCatalog catalog,
    IUnitOfWork unitOfWork)
    : IRequestHandler<GetAgentSettingsQuery, AgentSettingsResponse>,
      IRequestHandler<GetAgentModelsQuery, AgentModelCatalogResponse>,
      IRequestHandler<GetAgentRunModelsQuery, AgentModelCatalogResponse>,
      IRequestHandler<UpdateAgentSettingsCommand, AgentSettingsResponse>
{
    public async Task<AgentSettingsResponse> Handle(GetAgentSettingsQuery request, CancellationToken cancellationToken)
    {
        var actor = await actors.ResolveAsync(request.ActorId, cancellationToken);
        var access = await projectAccess.GetAsync(actor, request.BoardId, cancellationToken);
        if (!access.CanView)
            throw new ProjectNotFoundException();

        var profile = await boards.GetAgentProfileAsync(request.BoardId, cancellationToken) ?? throw new ProjectNotFoundException();
        return ToResponse(profile, access);
    }

    public async Task<AgentModelCatalogResponse> Handle(GetAgentModelsQuery request, CancellationToken cancellationToken)
    {
        var actor = await actors.ResolveAsync(request.ActorId, cancellationToken);
        permissions.EnsureCanManageGit(await projectAccess.GetAsync(actor, request.BoardId, cancellationToken));
        if (await boards.GetAgentProfileAsync(request.BoardId, cancellationToken) is null)
            throw new ProjectNotFoundException();
        return await catalog.GetAsync(cancellationToken);
    }

    public async Task<AgentModelCatalogResponse> Handle(GetAgentRunModelsQuery request, CancellationToken cancellationToken)
    {
        var actor = await actors.ResolveAsync(request.ActorId, cancellationToken);
        AgentRequestGuard.EnsureCanRun(await projectAccess.GetAsync(actor, request.BoardId, cancellationToken));
        var profile = await boards.GetAgentProfileAsync(request.BoardId, cancellationToken) ?? throw new ProjectNotFoundException();
        var mode = profile.Mode.ToContract();
        var available = await catalog.GetAsync(cancellationToken);
        return available with { Models = available.Models.Where(m => m.Mode == mode).ToList() };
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
        var profile = await AgentModelSelection.ResolveAsync(new AgentProfile(mode), request.Model, request.Variant,
            models, catalog, cancellationToken);

        if (board.SetAgentProfile(profile))
            await unitOfWork.SaveChangesAsync(cancellationToken);

        return ToResponse(board.GetAgentProfile(), access);
    }

    private AgentSettingsResponse ToResponse(AgentProfile profile, ProjectAccessInfo access) => new(
        profile.Mode.ToContract(),
        models.LocalModel,
        models.SubscriptionModel,
        access.Has(ProjectPermission.RunAgent),
        profile.Model, profile.Variant);
}
