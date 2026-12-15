using System.Net;
using Flow.Application.Features.Ai;
using Flow.Client.Services;
using Flow.Shared.Contracts.Ai;
using MediatR;

namespace Flow.Api.Client;

internal sealed partial class InProcessFlowApi
{
    public Task<ApiResult<AiDraftResponse>> DraftSpec(AiDraftRequest request, CancellationToken ct = default) =>
        SendSpec<AiDraftResponse>(actor => new DraftAiSpec(actor, request), ct);

    public Task<ApiResult<AiDiagramResponse>> GenerateDiagram(Guid specId, AiDiagramRequest request, CancellationToken ct = default) =>
        SendSpec<AiDiagramResponse>(actor => new GenerateAiDiagram(actor, specId, request), ct);

    public Task<ApiResult<AiSpecResponse>> SaveSpec(AiSaveRequest request, CancellationToken ct = default) =>
        SendSpec<AiSpecResponse>(actor => new SaveAiSpec(actor, request), ct);

    public Task<ApiResult<AiSpecResponse>> GetSpec(Guid boardId, Guid specId, CancellationToken ct = default) =>
        SendSpec<AiSpecResponse>(actor => new ReadAiSpec(actor, boardId, specId), ct);

    public Task<ApiResult<IReadOnlyList<AiSpecSummary>>> GetSpecs(Guid boardId, CancellationToken ct = default) =>
        SendSpec<IReadOnlyList<AiSpecSummary>>(actor => new ListAiSpecs(actor, boardId), ct);

    public Task<ApiResult<AiPlanResponse>> DecomposeSpec(Guid specId, AiPlanRequest request, CancellationToken ct = default) =>
        SendSpec<AiPlanResponse>(actor => new DecomposeAiSpec(actor, specId, request), ct);

    public Task<ApiResult<AiApplyResponse>> ApplyPlan(Guid specId, AiApplyRequest request, CancellationToken ct = default) =>
        SendSpec<AiApplyResponse>(actor => new ApplyAiPlan(actor, specId, request), ct);

    private Task<ApiResult<T>> SendSpec<T>(Func<Guid, IRequest<T>> createRequest, CancellationToken ct) =>
        Scoped(async mediator =>
        {
            try
            {
                return Ok(await mediator.Send(createRequest(await ActorAsync()), ct));
            }
            catch (AiSpecConflictException ex)
            {
                return Conflict<T>(ex.Message);
            }
            catch (HttpRequestException)
            {
                return ApiResult<T>.Fail("Не удалось получить корректный ответ от OpenCode. Повторите запрос.", HttpStatusCode.BadGateway);
            }
            catch (Exception ex) when (ex is TimeoutException || ex is OperationCanceledException && !ct.IsCancellationRequested)
            {
                return ApiResult<T>.Fail("Истекло время ожидания. Повторите запрос.", HttpStatusCode.GatewayTimeout);
            }
        });
}
