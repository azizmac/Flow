using Flow.Shared.Contracts.Agents;

namespace Flow.Application.Abstractions;

/// <summary>Профили, настроенные оператором сервера. Клиенту доступны только идентификаторы моделей.</summary>
public interface IAgentModels
{
    string? LocalModel { get; }
    string? SubscriptionModel { get; }
}

public interface IAgentModelCatalog
{
    Task<AgentModelCatalogResponse> GetAsync(CancellationToken token);
}
