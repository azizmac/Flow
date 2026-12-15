using Flow.Application.Abstractions;
using Flow.Domain.Entities;

namespace Flow.Application.Tests.Fakes;

/// <summary>
/// Выдача без БД: запоминает критерии, с которыми пришёл хендлер, и отдаёт заданный ответ.
/// Так проверяется решение хендлера — какие половины гибрида выполнять и с какими лимитами,
/// — а не SQL (его проверяют интеграционные тесты).
/// </summary>
public sealed class FakeSearchQueryRepository(FakeUserRepository users, FakeTaskItemRepository tasks) : ISearchQueryRepository
{
    public async Task<(User? Actor, TaskItem? Task)> RefreshAccessAsync(Guid actorId, Guid? taskId, CancellationToken cancellationToken) =>
        (await users.GetByIdAsync(actorId, cancellationToken),
            taskId is { } id ? await tasks.GetByIdAsync(id, cancellationToken) : null);

    public SearchCriteria? LastCriteria { get; private set; }

    public SearchPage Page { get; set; } = new([], 0);

    public IReadOnlyList<SearchHit> Similar { get; set; } = [];

    public Task<SearchPage> SearchAsync(SearchCriteria criteria, CancellationToken cancellationToken)
    {
        LastCriteria = criteria;
        return Task.FromResult(Page);
    }

    public Task<IReadOnlyList<SearchHit>> FindSimilarAsync(Guid taskId, Guid boardId, int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<SearchHit>>(Similar.Where(hit => hit.BoardId == boardId).Take(limit).ToArray());
}

/// <summary>Кэш векторов запроса: либо отдаёт вектор фейкового эмбеддера, либо падает, изображая погашенную модель.</summary>
public sealed class FakeQueryEmbeddingCache(FakeEmbeddingGenerator embedder) : IQueryEmbeddingCache
{
    public Action? OnRequest { get; set; }

    public bool Fails { get; set; }

    public int Calls { get; private set; }

    public Task<float[]> GetAsync(string normalizedQuery, CancellationToken cancellationToken)
    {
        Calls++;
        OnRequest?.Invoke();

        if (Fails)
            throw new TimeoutException("Эмбеддер не ответил (фейк).");

        return embedder.EmbedQueryAsync(normalizedQuery, cancellationToken);
    }
}
