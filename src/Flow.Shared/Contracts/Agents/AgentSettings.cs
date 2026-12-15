using System.Text.Json.Serialization;

namespace Flow.Shared.Contracts.Agents;

public enum AgentMode
{
    Local = 0,
    Subscription = 1
}

public sealed record AgentSettingsResponse(AgentMode Mode, string? LocalModel, string? SubscriptionModel, bool CanRun);

public sealed record UpdateAgentSettingsRequest([property: JsonRequired] AgentMode Mode);
