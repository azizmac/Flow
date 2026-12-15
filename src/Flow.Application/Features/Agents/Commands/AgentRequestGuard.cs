using Flow.Domain.Entities;
using Flow.Application.Exceptions;
using Flow.Application.Security;
using ExpectedMode = Flow.Shared.Contracts.Agents.AgentMode;

namespace Flow.Application.Features.Agents.Commands;

internal static class AgentRequestGuard
{
    public static void EnsureCanRun(ProjectAccessInfo access)
    {
        if (!access.CanView) throw new ProjectNotFoundException();
        if (!access.Has(ProjectPermission.RunAgent))
            throw new ForbiddenException("Нет права запускать OpenCode в этом проекте.");
    }

    // Старые клиенты не подтверждают передачу данных внешнему провайдеру.
    // Значение от клиента только сверяем. Выбирать модель может исключительно проект.
    public static void CheckMode(AgentMode mode, ExpectedMode? expected)
    {
        var matches = mode switch
        {
            AgentMode.Local => expected is null or ExpectedMode.Local,
            AgentMode.Subscription => expected is ExpectedMode.Subscription,
            _ => false
        };
        if (!matches)
            throw new InvalidOperationException(
                "Режим OpenCode не подтверждён или изменился. Обновите страницу и проверьте выбранную модель.");
    }
}
