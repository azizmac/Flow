using Flow.Shared.Contracts.Agents;

namespace Flow.Client.Services;

internal static class AgentDisplay
{
    public static string? DefaultModel(AgentSettingsResponse settings) =>
        settings.Mode == AgentMode.Local ? settings.LocalModel : settings.SubscriptionModel;

    public static string? Model(AgentSettingsResponse settings) => settings.Model ?? DefaultModel(settings);

    public static string Mode(AgentMode mode) => mode == AgentMode.Local ? "Локальная модель" : "По подписке";

    public static string Variant(string? variant) => variant switch
    {
        null or "" => "По умолчанию",
        "xhigh" => "XHigh",
        _ => char.ToUpperInvariant(variant[0]) + variant[1..]
    };
}
