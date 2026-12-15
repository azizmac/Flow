namespace Flow.Application.Abstractions;

/// <summary>Клиент агента Flow для вопросов по рабочему каталогу исходного кода.</summary>
public interface IFlowAgentClient
{
    Task<OpenCodeAnswer> AskAsync(FlowAgentRequest request, CancellationToken cancellationToken);
}

/// <summary>Готовый вопрос и выбранный проектом профиль. Файловая система модели недоступна.</summary>
public sealed record FlowAgentRequest(
    string Question,
    Flow.Domain.Entities.AgentMode Mode);

/// <param name="SessionId">Идентификатор сессии OpenCode, в которой был обработан вопрос.</param>
/// <param name="Text">Финальный текстовый ответ агента.</param>
public sealed record OpenCodeAnswer(string SessionId, string Text);
