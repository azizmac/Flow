using Flow.Application.Abstractions;
using Flow.Domain.Entities;

namespace Flow.Infrastructure.OpenCode;

/// <summary>Подключение Flow к HTTP API OpenCode.</summary>
public sealed class OpenCodeOptions : IAgentModels
{
    public const string SectionName = "OpenCode";

    public bool Enabled { get; set; } = true;

    public string BaseUrl { get; set; } = "http://localhost:4096";

    public string Username { get; set; } = "opencode";

    public string Password { get; set; } = string.Empty;

    public string ProviderId { get; set; } = "lmstudio";

    public string? CustomLocalProvider { get; set; }

    public string ModelId { get; set; } = "qwen3.6-35b-a3b";

    public string? SubscriptionProviderId { get; set; }

    public string? SubscriptionModelId { get; set; }

    public int TimeoutSeconds { get; set; } = 1800;

    // До разделения профилей ProviderId мог вести в облако. Для любого провайдера
    // кроме штатного LM Studio оператор должен явно указать локальное подключение.
    private string? LocalProvider => !string.IsNullOrWhiteSpace(CustomLocalProvider)
        ? CustomLocalProvider.Trim()
        : ProviderId.Trim() == "lmstudio" ? "lmstudio" : null;

    public string? LocalModel => Enabled && LocalProvider is { } provider && !string.IsNullOrWhiteSpace(ModelId)
        ? $"{provider}/{ModelId.Trim()}"
        : null;

    public string? SubscriptionModel =>
        Enabled && !string.IsNullOrWhiteSpace(SubscriptionProviderId) && !string.IsNullOrWhiteSpace(SubscriptionModelId)
        && SubscriptionProviderId.Trim() != LocalProvider
            ? $"{SubscriptionProviderId.Trim()}/{SubscriptionModelId.Trim()}"
            : null;

    internal (string Provider, string Model) Resolve(AgentMode mode) => mode switch
    {
        AgentMode.Local when LocalModel is not null => (LocalProvider!, ModelId.Trim()),
        AgentMode.Subscription when SubscriptionModel is not null
            => (SubscriptionProviderId!.Trim(), SubscriptionModelId!.Trim()),
        _ => throw new InvalidOperationException("Выбранная модель OpenCode не настроена на сервере.")
    };
}
