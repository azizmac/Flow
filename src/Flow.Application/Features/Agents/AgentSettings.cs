using Flow.Application.Abstractions;
using Flow.Application.Exceptions;
using Flow.Application.Security;
using Flow.Domain.Entities;
using Flow.Shared.Contracts.Agents;
using MediatR;
using AgentMode = Flow.Shared.Contracts.Agents.AgentMode;
using DomainMode = Flow.Domain.Entities.AgentMode;

namespace Flow.Application.Features.Agents;

public sealed record GetAgentSettingsQuery(Guid ActorId, Guid BoardId) : IRequest<AgentSettingsResponse>;

public sealed record GetAgentModelsQuery(Guid ActorId, Guid BoardId) : IRequest<AgentModelCatalogResponse>;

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
        var configured = mode == DomainMode.Local ? models.LocalModel! : models.SubscriptionModel!;
        // Явный уровень фиксируется за конкретной моделью, даже если на сервере позже сменится дефолт.
        var selected = request.Model ?? (request.Variant != null ? configured : null);
        var profile = new AgentProfile(mode, selected, request.Variant);
        profile.Validate();
        if (selected is not null)
        {
            var available = await catalog.GetAsync(cancellationToken);
            var model = available.Models.FirstOrDefault(m => m.Mode == request.Mode && m.Model == selected);
            if (model is null || request.Variant != null && !model.Variants.Contains(request.Variant, StringComparer.Ordinal))
                throw new InvalidOperationException("Модель или уровень рассуждения недоступны. Обновите список OpenCode.");
        }

        if (board.SetAgentProfile(profile))
            await unitOfWork.SaveChangesAsync(cancellationToken);

        return ToResponse(board.GetAgentProfile(), access);
    }

    private AgentSettingsResponse ToResponse(AgentProfile profile, ProjectAccessInfo access) => new(
        profile.Mode switch
        {
            DomainMode.Local => AgentMode.Local,
            DomainMode.Subscription => AgentMode.Subscription,
            _ => throw new InvalidOperationException("Неизвестный режим OpenCode в настройках проекта.")
        },
        models.LocalModel,
        models.SubscriptionModel,
        access.Has(ProjectPermission.RunAgent),
        profile.Model, profile.Variant);
}
