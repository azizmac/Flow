using Flow.Application.Features.Ai;
using Flow.Domain.Entities;
using Flow.Domain.Entities.Ai;
using Flow.Shared.Contracts.Ai;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Flow.Infrastructure.Persistence.Repositories.Ai;

internal sealed class SpecStore(FlowDbContext db, ILogger<SpecStore> logger) : ISpecStore
{
    // После ожидания блокировки обработчик заново читает права, номер версии и статус плана.
    public Task LockBoardAsync(Guid boardId, CancellationToken token) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"Boards\" WHERE \"Id\" = {boardId} FOR UPDATE", token);

    private IQueryable<AiSpec> Owned(AiPartition scope) =>
        db.AiSpecs.AsNoTracking().Where(s => s.BoardId == scope.BoardId && s.ActorId == scope.ActorId);

    public Task<AiSpec?> FindAsync(AiPartition scope, Guid id, CancellationToken token) =>
        Owned(scope).SingleOrDefaultAsync(s => s.Id == id, token);

    public Task<List<AiSpecSummary>> ListAsync(AiPartition scope, CancellationToken token) =>
        Owned(scope).OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Id)
            .Select(s => new AiSpecSummary(s.Id, s.Version, s.ParentId, s.CreatedAt, s.Title)).ToListAsync(token);

    public async Task<bool> IsLatestAsync(AiSpec spec, CancellationToken token) =>
        !await db.AiSpecs.AnyAsync(s => s.DocumentId == spec.DocumentId && s.Version > spec.Version, token);

    public Task<bool> AllowsSubscriptionAsync(Guid boardId, CancellationToken token) =>
        db.Boards.AnyAsync(b => b.Id == boardId && b.Visibility == BoardVisibility.Open &&
            b.AgentMode == AgentMode.Subscription, token);

    public Task<AiPlan?> PreviewAsync(Guid specId, CancellationToken token) =>
        db.AiPlans.SingleOrDefaultAsync(p => p.SpecId == specId && p.State == AiPlanState.Reviewed, token);

    public Task<AiPlan?> PlanAsync(Guid specId, Guid planId, CancellationToken token) =>
        db.AiPlans.SingleOrDefaultAsync(p => p.SpecId == specId && p.Id == planId, token);

    public Task<AiPlanApplication?> ReceiptAsync(Guid boardId, Guid planId, Guid operationId, CancellationToken token) =>
        db.AiPlanApplications.AsNoTracking().FirstOrDefaultAsync(
            a => a.BoardId == boardId && (a.PlanId == planId || a.OperationId == operationId), token);

    public async Task<List<AiCreatedTask>> ReadTasksAsync(Guid boardId, Dictionary<string, Guid> tasks, CancellationToken token)
    {
        var ids = tasks.Values.ToArray();
        var rows = await db.TaskItems.AsNoTracking().Where(t => t.BoardId == boardId && ids.Contains(t.Id))
            .Select(t => new { t.Id, t.Code }).ToDictionaryAsync(t => t.Id, token);
        if (rows.Count != ids.Length)
            throw new AiSpecConflictException("Часть созданных задач перемещена или удалена.");
        return tasks.Select(pair => new AiCreatedTask(pair.Key, pair.Value, rows[pair.Value].Code.Value)).ToList();
    }

    public void Add(AiSpec spec) => db.AiSpecs.Add(spec);
    public void Add(AiPlan plan) => db.AiPlans.Add(plan);
    public void Add(AiPlanApplication application) => db.AiPlanApplications.Add(application);

    // Событие отказа должно пережить откат. Не пишем текст ТЗ, значения полей и сообщения исключений.
    public void RecordRejection(ApplyAiPlan command, string reason) =>
        logger.LogWarning("Отклонено применение плана {PlanId} ТЗ {SpecId} в проекте {BoardId}. " +
            "Операция {OperationId}, автор {ActorId}, причина {Reason}",
            command.Request.PlanId, command.SpecId, command.Request.BoardId, command.Request.OperationId,
            command.ActorId, reason);
}
