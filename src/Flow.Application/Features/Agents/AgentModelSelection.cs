using Flow.Application.Abstractions;
using Flow.Domain.Entities;
using ContractMode = Flow.Shared.Contracts.Agents.AgentMode;

namespace Flow.Application.Features.Agents;

internal static class AgentModelSelection
{
    public static ContractMode ToContract(this AgentMode mode) => mode switch
    {
        AgentMode.Local => ContractMode.Local,
        AgentMode.Subscription => ContractMode.Subscription,
        _ => throw new InvalidOperationException("Неизвестный режим OpenCode в настройках проекта.")
    };

    // Без переопределения не требуем живого каталога. Явная модель без уровня использует
    // стандартный уровень этой модели, даже если у проекта сохранён другой.
    public static async Task<AgentProfile> ResolveAsync(AgentProfile project, string? model, string? variant,
        IAgentModels models, IAgentModelCatalog catalog, CancellationToken token)
    {
        if (model is null && variant is null) return project;
        var selected = model ?? project.Model ??
            (project.Mode == AgentMode.Local ? models.LocalModel : models.SubscriptionModel);
        var result = new AgentProfile(project.Mode, selected, variant);
        result.Validate();
        var available = await catalog.GetAsync(token);
        var mode = project.Mode.ToContract();
        if (!available.Models.Any(m => m.Mode == mode && m.Model == selected &&
            (variant is null || m.Variants.Contains(variant, StringComparer.Ordinal))))
            throw new InvalidOperationException("Модель или уровень рассуждения недоступны. Обновите список OpenCode.");
        return result;
    }
}
