namespace Flow.Application.Abstractions;

/// <summary>Профили, настроенные оператором сервера. Клиенту доступны только идентификаторы моделей.</summary>
public interface IAgentModels
{
    string? LocalModel { get; }
    string? SubscriptionModel { get; }
}
