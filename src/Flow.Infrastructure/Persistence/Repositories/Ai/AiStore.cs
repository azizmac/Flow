using Flow.Application.Features.Ai;
using Flow.Domain.Entities.Ai;
using Microsoft.EntityFrameworkCore;

namespace Flow.Infrastructure.Persistence.Repositories.Ai;

internal sealed class AiStore(FlowDbContext db) : IMemoryStore, ISessionStore
{
    public Task LockMemoryAsync(AiPartition partition, MemoryScope scope, Guid? taskId, CancellationToken token) =>
        LockAsync($"memory:{partition.BoardId}:{partition.ActorId}:{scope}:{taskId}", token);

    public Task<List<AiMemoryEntry>> MemoryAsync(AiPartition partition, Guid? taskId, MemoryScope? scope, CancellationToken token)
    {
        var query = db.AiMemoryEntries.Where(x => x.BoardId == partition.BoardId && x.ActorId == partition.ActorId);
        query = scope.HasValue
            ? query.Where(x => x.Scope == scope.Value && x.TaskId == taskId)
            : query.AsNoTracking().Where(x => x.TaskId == null || x.TaskId == taskId);
        return query.OrderBy(x => x.Scope).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(token);
    }

    public Task<AiSession?> SessionAsync(AiPartition partition, Guid id, CancellationToken token) =>
        db.AiSessions.SingleOrDefaultAsync(x => x.Id == id && x.BoardId == partition.BoardId &&
            x.ActorId == partition.ActorId, token);

    public Task<List<AiMessage>> MessagesAsync(AiSession session, int after, int take, CancellationToken token) =>
        db.AiMessages.AsNoTracking()
            .Where(x => x.SessionId == session.Id && x.Sequence > after && x.Sequence <= session.MessageCount)
            .OrderBy(x => x.Sequence).Take(take).ToListAsync(token);

    public Task<List<AiSummary>> SummariesAsync(AiSession session, int after, int through, CancellationToken token) =>
        db.AiSummaries.AsNoTracking()
            .Where(x => x.SessionId == session.Id && x.Through > after && x.Through <= through)
            .OrderBy(x => x.Through).ToListAsync(token);

    public async Task CheckVersionAsync(AiSession session, CancellationToken token)
    {
        // Модель уже ответила. Блокировку держим только до коммита, не во время сетевого запроса.
        await LockAsync($"session:{session.Id}", token);
        if (!await db.AiSessions.AsNoTracking().AnyAsync(x =>
                x.Id == session.Id && x.MessageCount == session.MessageCount, token))
            throw new AiSessionConflictException();
    }

    private Task LockAsync(string key, CancellationToken token) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", token);

    public void Add(AiMemoryEntry entry) => db.AiMemoryEntries.Add(entry);
    public void Remove(AiMemoryEntry entry) => db.AiMemoryEntries.Remove(entry);
    public void Add(AiSession session) => db.AiSessions.Add(session);
    public void Add(AiMessage message) => db.AiMessages.Add(message);
    public void Add(AiSummary summary) => db.AiSummaries.Add(summary);
}
