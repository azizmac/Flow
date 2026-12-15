using Flow.Application.Abstractions;
using Flow.Domain.Entities.Ai;
using Flow.Shared.Contracts.Ai;
using MediatR;

namespace Flow.Application.Features.Ai;

public sealed record ReadAiMemory(Guid ActorId, Guid BoardId, string Scope, Guid? TaskId = null)
    : IRequest<AiMemoryResponse>;
public sealed record ChangeAiMemory(Guid ActorId, AiMemoryRequest Request) : IRequest<AiMemoryResponse>;

internal sealed class MemoryHandler(AiAccess access, IMemoryStore memory, IUnitOfWork work)
    : IRequestHandler<ReadAiMemory, AiMemoryResponse>, IRequestHandler<ChangeAiMemory, AiMemoryResponse>
{
    public async Task<AiMemoryResponse> Handle(ReadAiMemory query, CancellationToken token)
    {
        var partition = new AiPartition(query.ActorId, query.BoardId);
        await access.CheckAsync(partition, query.TaskId, token);
        var scope = ParseScope(query.Scope, query.TaskId);
        return Response(await memory.MemoryAsync(partition, query.TaskId, scope, token));
    }

    public async Task<AiMemoryResponse> Handle(ChangeAiMemory command, CancellationToken token)
    {
        var request = command.Request;
        var partition = new AiPartition(command.ActorId, request.BoardId);
        await access.CheckAsync(partition, request.TaskId, token);
        var scope = ParseScope(request.Scope, request.TaskId);
        if (request.Operations is not { Count: >= 1 and <= 100 })
            throw new ArgumentException("Передайте от 1 до 100 операций с памятью.");

        AiMemoryResponse? result = null;
        try
        {
            await work.InTransactionAsync(async () =>
            {
                // Один ключ защищает и пустую область. Параллельные батчи проверяют бюджет по очереди.
                await memory.LockMemoryAsync(partition, scope, request.TaskId, token);
                var facts = await memory.MemoryAsync(partition, request.TaskId, scope, token);
                var touched = new HashSet<Guid>();
                foreach (var operation in request.Operations)
                {
                    if (operation is null) throw new ArgumentException("Операция не задана.");
                    if (string.Equals(operation.Op, "Add", StringComparison.OrdinalIgnoreCase) && operation.Id is null)
                    {
                        var entry = AiMemoryEntry.Create(partition.ActorId, partition.BoardId, request.TaskId, scope,
                            operation.Content ?? "", Category(operation, MemoryCategory.Convention));
                        facts.Add(entry);
                        memory.Add(entry);
                        continue;
                    }

                    if (operation.Id is not { } id || !touched.Add(id) ||
                        facts.Find(x => x.Id == id) is not { } fact)
                        throw new ArgumentException("Проверьте тип операции и идентификатор факта в этой области.");
                    if (string.Equals(operation.Op, "Replace", StringComparison.OrdinalIgnoreCase))
                        fact.Replace(operation.Content ?? "", Category(operation, fact.Category));
                    else if (string.Equals(operation.Op, "Remove", StringComparison.OrdinalIgnoreCase) &&
                             operation.Content is null && operation.Category is null)
                    {
                        memory.Remove(fact);
                        facts.Remove(fact);
                    }
                    else
                        throw new ArgumentException("Допустимы Add, Replace и Remove.");
                }

                result = Response(facts);
                if (result.Used > result.Budget)
                    throw new ArgumentException($"Для памяти нужно {result.Used} из {result.Budget} символов. Сократите или удалите факты в том же запросе.");
                await work.SaveChangesAsync(token);
            }, token);
        }
        catch
        {
            work.DiscardChanges();
            throw;
        }
        return result!;
    }

    private static MemoryScope ParseScope(string name, Guid? taskId)
    {
        if (!Enum.TryParse<MemoryScope>(name, true, out var scope) || !Enum.IsDefined(scope) ||
            (scope == MemoryScope.Task) != taskId.HasValue)
            throw new ArgumentException("Выберите Global, User, Board или Task. Только для Task нужен taskId.");
        return scope;
    }

    private static MemoryCategory Category(AiMemoryOperation operation, MemoryCategory fallback)
    {
        if (operation.Category is null) return fallback;
        if (Enum.TryParse<MemoryCategory>(operation.Category, true, out var category) && Enum.IsDefined(category))
            return category;
        throw new ArgumentException("Выберите категорию User, Environment, Convention или Lesson.");
    }

    private static AiMemoryResponse Response(List<AiMemoryEntry> entries) =>
        new(entries.Select(x => new AiMemoryItem(x.Id, x.Content, x.Category.ToString(), x.CharWeight)).ToArray(),
            entries.Sum(x => x.CharWeight), AiMemoryEntry.Budget);
}
