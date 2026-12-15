using Flow.Application.Abstractions;
using Flow.Application.Features.Ai;
using Flow.Shared.Contracts.Ai;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Flow.Api.Controllers.Ai;

[ApiController]
[Route("ai")]
public sealed class AiController(IMediator mediator, IActorAccessor actor) : ControllerBase
{
    [HttpPost("specs")]
    [RequestSizeLimit(512000)]
    public Task<ActionResult<AiDraftResponse>> Draft(AiDraftRequest request, CancellationToken token) =>
        Send(new DraftAiSpec(actor.Require(), request), token);

    [HttpPost("specs/save")]
    [RequestSizeLimit(512000)]
    public Task<ActionResult<AiSpecResponse>> Save(AiSaveRequest request, CancellationToken token) =>
        Send(new SaveAiSpec(actor.Require(), request), token);

    [HttpGet("specs")]
    public Task<ActionResult<IReadOnlyList<AiSpecSummary>>> Specs(Guid boardId, CancellationToken token) =>
        Send(new ListAiSpecs(actor.Require(), boardId), token);

    [HttpGet("specs/{id:guid}")]
    public Task<ActionResult<AiSpecResponse>> Spec(Guid id, Guid boardId, CancellationToken token) =>
        Send(new ReadAiSpec(actor.Require(), boardId, id), token);

    [HttpPost("specs/{id:guid}/decompose")]
    public Task<ActionResult<AiPlanResponse>> Decompose(Guid id, AiPlanRequest request, CancellationToken token) =>
        Send(new DecomposeAiSpec(actor.Require(), id, request), token);

    [HttpPost("specs/{id:guid}/diagram")]
    public Task<ActionResult<AiDiagramResponse>> Diagram(Guid id, AiDiagramRequest request, CancellationToken token) =>
        Send(new GenerateAiDiagram(actor.Require(), id, request), token);

    [HttpPost("specs/{id:guid}/apply")]
    [RequestSizeLimit(512000)]
    public Task<ActionResult<AiApplyResponse>> Apply(Guid id, AiApplyRequest request, CancellationToken token) =>
        Send(new ApplyAiPlan(actor.Require(), id, request), token);

    [HttpPost("chat")]
    public Task<ActionResult<AiChatResponse>> Chat(AiChatRequest request, CancellationToken token) =>
        Send(new AskAi(actor.Require(), request), token);

    [HttpGet("sessions/{id:guid}")]
    public Task<ActionResult<AiSessionResponse>> Session(Guid id, Guid boardId, CancellationToken token, int after = 0) =>
        Send(new ReadAiSession(actor.Require(), boardId, id, after), token);

    [HttpGet("memory")]
    public Task<ActionResult<AiMemoryResponse>> Memory(Guid boardId, string scope, Guid? taskId, CancellationToken token) =>
        Send(new ReadAiMemory(actor.Require(), boardId, scope, taskId), token);

    [HttpPost("memory")]
    public Task<ActionResult<AiMemoryResponse>> ChangeMemory(AiMemoryRequest request, CancellationToken token) =>
        Send(new ChangeAiMemory(actor.Require(), request), token);

    private async Task<ActionResult<T>> Send<T>(IRequest<T> request, CancellationToken token)
    {
        try { return Ok(await mediator.Send(request, token)); }
        catch (AiSessionConflictException ex) { return Conflict(new ApiError(ex.Message)); }
        catch (AiSpecConflictException ex) { return Conflict(new ApiError(ex.Message)); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new ApiError(ex.Message));
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException ||
                                    ex is OperationCanceledException && !token.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new ApiError("Агент не ответил. Повторите запрос позже."));
        }
    }
}
