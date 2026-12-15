using System.Text.Json.Serialization;

namespace Flow.Shared.Contracts.Agents;

public enum AgentMode
{
    Local = 0,
    Subscription = 1
}

public sealed record AgentSettingsResponse(AgentMode Mode, string? LocalModel, string? SubscriptionModel, bool CanRun,
    string? Model = null, string? Variant = null);

public sealed record UpdateAgentSettingsRequest([property: JsonRequired] AgentMode Mode,
    string? Model = null, string? Variant = null);

/// <summary>Только идентификаторы разрешённых моделей и их вариантов, без настроек провайдера.</summary>
public sealed record AgentModelOption(AgentMode Mode, string Model, IReadOnlyList<string> Variants);
public sealed record AgentModelCatalogResponse(IReadOnlyList<AgentModelOption> Models, bool IsFallback);
