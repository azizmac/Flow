using Flow.Domain.Entities.Ai;
using Flow.Shared.Contracts.Ai;

namespace Flow.Application.Features.Ai;

public interface ISpecStore
{
    Task LockBoardAsync(Guid boardId, CancellationToken token);
    Task<AiSpec?> FindAsync(AiPartition scope, Guid id, CancellationToken token);
    Task<List<AiSpecSummary>> ListAsync(AiPartition scope, CancellationToken token);
    Task<bool> IsLatestAsync(AiSpec spec, CancellationToken token);
    Task<bool> AllowsSubscriptionAsync(Guid boardId, CancellationToken token);
    Task<AiPlan?> PreviewAsync(Guid specId, CancellationToken token);
    Task<AiPlan?> PlanAsync(Guid specId, Guid planId, CancellationToken token);
    Task<AiPlanApplication?> ReceiptAsync(Guid boardId, Guid planId, Guid operationId, CancellationToken token);
    Task<List<AiCreatedTask>> ReadTasksAsync(Guid boardId, Dictionary<string, Guid> tasks, CancellationToken token);
    void Add(AiSpec spec);
    void Add(AiPlan plan);
    void Add(AiPlanApplication application);
    void RecordRejection(ApplyAiPlan command, string reason);
}

public interface IAiDraftProtector
{
    string Protect(string draft);
    string Unprotect(string token);
}

public sealed record AiExcerpt(AiSpecSource Source, string Text);

public interface IAiKnowledge
{
    Task<List<AiExcerpt>> FindAsync(Guid boardId, string question, bool local, CancellationToken token);
    Task CheckAsync(Guid boardId, IReadOnlyList<AiSpecSource> sources, CancellationToken token);
}
