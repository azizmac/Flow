using Flow.Domain.Entities.Ai;

namespace Flow.Application.Features.Ai;

public readonly record struct AiPartition(Guid ActorId, Guid BoardId);

public interface IMemoryStore
{
    Task LockMemoryAsync(AiPartition partition, MemoryScope scope, Guid? taskId, CancellationToken token);
    Task<List<AiMemoryEntry>> MemoryAsync(AiPartition partition, Guid? taskId, MemoryScope? scope, CancellationToken token);
    void Add(AiMemoryEntry entry);
    void Remove(AiMemoryEntry entry);
}

public interface ISessionStore
{
    Task<AiSession?> SessionAsync(AiPartition partition, Guid id, CancellationToken token);
    Task<List<AiMessage>> MessagesAsync(AiSession session, int after, int take, CancellationToken token);
    Task<List<AiSummary>> SummariesAsync(AiSession session, int after, int through, CancellationToken token);
    Task CheckVersionAsync(AiSession session, CancellationToken token);
    void Add(AiSession session);
    void Add(AiMessage message);
    void Add(AiSummary summary);
}

public sealed class AiSessionConflictException() : Exception("Диалог изменился. Обновите историю и повторите вопрос.");
