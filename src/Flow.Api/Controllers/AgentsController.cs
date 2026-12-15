using Flow.Application.Abstractions;
using Flow.Application.Features.Agents;
using Flow.Application.Features.Agents.Commands.AgentTestAskCommand;
using Flow.Application.Features.Agents.Commands.TaskRequirementsReviewCommand;
using Flow.Shared.Contracts.Agents;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace Flow.Api.Controllers;

/// <summary>Запросы к агенту Flow для анализа исходного кода и требований задачи.</summary>
[ApiController]
[Route("agents")]
public class AgentsController(IMediator mediator, IActorAccessor actor) : ControllerBase
{
    /// <summary>Текущий режим проекта и разрешённые модели OpenCode.</summary>
    [HttpGet("boards/{boardId:guid}/settings")]
    public async Task<AgentSettingsResponse> GetSettings(Guid boardId, CancellationToken cancellationToken) =>
        await mediator.Send(new GetAgentSettingsQuery(actor.Require(), boardId), cancellationToken);

    /// <summary>Модели и уровни рассуждения, доступные администратору проекта.</summary>
    [HttpGet("boards/{boardId:guid}/models")]
    public Task<AgentModelCatalogResponse> GetModels(Guid boardId, CancellationToken cancellationToken) =>
        mediator.Send(new GetAgentModelsQuery(actor.Require(), boardId), cancellationToken);

    /// <summary>Модели текущего режима проекта для отдельного вопроса или диалога.</summary>
    [HttpGet("boards/{boardId:guid}/run-models")]
    public Task<AgentModelCatalogResponse> GetRunModels(Guid boardId, CancellationToken cancellationToken) =>
        mediator.Send(new GetAgentRunModelsQuery(actor.Require(), boardId), cancellationToken);

    /// <summary>Изменяет режим, модель и уровень рассуждения для всех пользователей проекта.</summary>
    [HttpPut("boards/{boardId:guid}/settings")]
    [ProducesResponseType<AgentSettingsResponse>(StatusCodes.Status200OK)]
    public async Task<IActionResult> UpdateSettings(
        Guid boardId, UpdateAgentSettingsRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await mediator.Send(
                new UpdateAgentSettingsCommand(actor.Require(), boardId, request.Mode, request.Model, request.Variant),
                cancellationToken));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new ApiError(ex.Message));
        }
    }

    /// <summary>Проверяет черновик требований по готовым ревизиям репозиториев проекта.</summary>
    [HttpPost("task-requirements")]
    [ProducesResponseType<TaskRequirementsResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ApiError>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ApiError>(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ApiError>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ApiError>(StatusCodes.Status502BadGateway)]
    public async Task<IActionResult> ReviewTaskRequirements(TaskRequirementsRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await mediator.Send(new TaskRequirementsReviewCommand(
                actor.Require(), request.BoardId, request.Title, request.Description, request.TaskId, request.ExpectedMode), cancellationToken));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new ApiError(ex.Message));
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new ApiError(ex.Message));
        }
        catch (Exception ex) when (ex is TimeoutException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new ApiError(
                "Агент не завершил анализ за отведённое время. Попробуйте повторить запрос."));
        }
    }

    /// <summary>Отправляет вопрос в OpenCode для готовой ревизии подключённого репозитория.</summary>
    [HttpPost("test")]
    public async Task<IActionResult> Test(AgentTestRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var response = await mediator.Send(
                new AgentTestAskCommand(actor.Require(), request.RepositoryId, request.Question, request.BoardId, request.ExpectedMode),
                cancellationToken);

            return Ok(response);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return BadRequest(new { ex.Message });
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { ex.Message });
        }
        catch (TimeoutException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new ApiError(
                "Агент не завершил анализ за отведённое время. Попробуйте повторить запрос."));
        }
    }
}
