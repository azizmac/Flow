using Flow.Shared.Contracts.Ai;
using MediatR;

namespace Flow.Application.Features.Ai;

public sealed record DraftAiSpec(Guid ActorId, AiDraftRequest Request) : IRequest<AiDraftResponse>;
public sealed record SaveAiSpec(Guid ActorId, AiSaveRequest Request) : IRequest<AiSpecResponse>;
public sealed record ReadAiSpec(Guid ActorId, Guid BoardId, Guid SpecId) : IRequest<AiSpecResponse>;
public sealed record ListAiSpecs(Guid ActorId, Guid BoardId) : IRequest<IReadOnlyList<AiSpecSummary>>;
public sealed record DecomposeAiSpec(Guid ActorId, Guid SpecId, AiPlanRequest Request) : IRequest<AiPlanResponse>;
public sealed record GenerateAiDiagram(Guid ActorId, Guid SpecId, AiDiagramRequest Request) : IRequest<AiDiagramResponse>;
public sealed record ApplyAiPlan(Guid ActorId, Guid SpecId, AiApplyRequest Request) : IRequest<AiApplyResponse>;

public sealed class AiSpecConflictException(string message = "Версия или план изменились. Обновите предпросмотр.")
    : Exception(message);
