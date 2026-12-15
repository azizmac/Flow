using System.Net;
using Flow.Application.Features.Agents;
using Flow.Application.Features.Agents.Commands.AgentTestAskCommand;
using Flow.Application.Features.GitIntegration;
using Flow.Client.Services;
using Flow.Shared.Contracts.Agents;

namespace Flow.Api.Client;

internal sealed partial class InProcessFlowApi
{
    public Task<ApiResult<AgentSettingsResponse>> GetAgentSettings(Guid boardId, CancellationToken ct = default) =>
        Scoped(async mediator => Ok(await mediator.Send(new GetAgentSettingsQuery(await ActorAsync(), boardId), ct)));

    public Task<ApiResult<AgentModelCatalogResponse>> GetAgentModels(Guid boardId, CancellationToken ct = default) =>
        Scoped(async mediator => Ok(await mediator.Send(new GetAgentModelsQuery(await ActorAsync(), boardId), ct)));

    public Task<ApiResult<AgentModelCatalogResponse>> GetAgentRunModels(Guid boardId, CancellationToken ct = default) =>
        Scoped(async mediator => Ok(await mediator.Send(new GetAgentRunModelsQuery(await ActorAsync(), boardId), ct)));

    public Task<ApiResult<AgentSettingsResponse>> UpdateAgentSettings(
        Guid boardId, UpdateAgentSettingsRequest request, CancellationToken ct = default) =>
        Scoped(async mediator => Ok(await mediator.Send(
            new UpdateAgentSettingsCommand(await ActorAsync(), boardId, request.Mode, request.Model, request.Variant), ct)));

    public Task<ApiResult<bool>> SynchronizeGitRepository(Guid boardId, Guid repositoryId, CancellationToken ct = default) =>
        Scoped(async mediator =>
        {
            var result = await mediator.Send(new SynchronizeGitRepositoryCommand(await ActorAsync(), boardId, repositoryId), ct);
            return result is null ? NotFound<bool>() : Ok(result.Value);
        });

    public Task<ApiResult<AgentTestResponse>> AskAgent(AgentTestRequest request, CancellationToken ct = default) =>
        Scoped(async mediator =>
        {
            try
            {
                return Ok(await mediator.Send(new AgentTestAskCommand(
                    await ActorAsync(), request.RepositoryId, request.Question, request.BoardId, request.ExpectedMode), ct));
            }
            catch (HttpRequestException ex)
            {
                return ApiResult<AgentTestResponse>.Fail(ex.Message, HttpStatusCode.BadGateway);
            }
            catch (TimeoutException)
            {
                return ApiResult<AgentTestResponse>.Fail(
                    "Агент не завершил анализ за отведённое время. Попробуйте повторить запрос.",
                    HttpStatusCode.BadGateway);
            }
        });
}
