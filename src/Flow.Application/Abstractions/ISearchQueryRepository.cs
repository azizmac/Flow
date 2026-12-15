using Flow.Domain.Entities;
using Flow.Shared.Contracts.Search;

namespace Flow.Application.Abstractions;

/// <summary>
/// Чтение поискового индекса. Реализация в Flow.Infrastructure — один SQL с двумя CTE (вектор и
/// полнотекст), слиянием RRF и свёрткой чанков в источники. Абстракция здесь не ради тестов, а ради
/// той самой развилки из ТЗ: если pgvector перестанет тянуть объём, меняется только реализация.
/// </summary>
public interface ISearchQueryRepository
{
    /// <summary>После вызова модели перечитываем профиль и прямое попадание без кэша отслеживаемых сущностей.</summary>
    Task<(User? Actor, TaskItem? Task)> RefreshAccessAsync(Guid actorId, Guid? taskId, CancellationToken cancellationToken);

    Task<SearchPage> SearchAsync(SearchCriteria criteria, CancellationToken cancellationToken);

    /// <summary>
    /// Похожие задачи по вектору самой задачи — без повторного инференса: он уже посчитан при
    /// индексации. Исходная задача из выдачи исключается, закрытые не показываются.
    /// Пустой список — у задачи ещё нет чанков (индексация не дошла).
    /// </summary>
    /// <param name="boardId">Проверенный проект исходной задачи. Ограничивает выборку до отсечения ближайших.</param>
    Task<IReadOnlyList<SearchHit>> FindSimilarAsync(Guid taskId, Guid boardId, int limit, CancellationToken cancellationToken);
}

/// <param name="Query">Нормализованная строка запроса — уходит в websearch_to_tsquery и в подсветку.</param>
/// <param name="QueryEmbedding">Вектор запроса; null — векторная половина не выполняется (режим Text или деградация).</param>
/// <param name="VisionQueryEmbedding">Тот же запрос в визуальном пространстве; null — визуальная половина
/// выключена или модель не ответила. Ищет среди чанков картинок и сливается в тот же RRF.</param>
/// <param name="UseText">Выполнять ли полнотекстовую половину (в режиме Semantic — нет).</param>
/// <param name="Types">Типы источников; пусто — все.</param>
/// <param name="IncludeArchived">Включать ли задачи в финальном статусе.</param>
/// <param name="AssigneeId">Фильтр по исполнителю (@username или «мои»).</param>
/// <param name="StatusIds">Статусы с подходящим названием: имя статуса своё у каждого проекта.</param>
/// <param name="OverdueOnly">Только просроченные: срок в прошлом и задача не закрыта.</param>
/// <param name="UpdatedSince">Окно по дате источника («за неделю»).</param>
/// <param name="VisibleBoardIds">Проекты, которые видит actor (docs/TZ_project_access.md, 4B); null — все.
/// Чанки без проекта (люди) видны всем: справочник людей общий.</param>
/// <param name="ExcludedTaskId">Задача, уже закреплённая по коду. Не входит в окно кандидатов и счётчик индекса.</param>
public sealed record SearchCriteria(
    string Query,
    float[]? QueryEmbedding,
    bool UseText,
    IReadOnlyCollection<SearchSourceType> Types,
    Guid? BoardId,
    bool IncludeArchived,
    int VectorTopN,
    int TextTopN,
    int RrfK,
    int Limit,
    int Offset,
    Guid? AssigneeId = null,
    IReadOnlyCollection<Guid>? StatusIds = null,
    bool OverdueOnly = false,
    DateTime? UpdatedSince = null,
    float[]? VisionQueryEmbedding = null,
    IReadOnlyCollection<Guid>? VisibleBoardIds = null,
    Guid? ExcludedTaskId = null)
{
    /// <summary>
    /// Есть ли фильтры, которых нет в чанке: исполнитель, статус, срок. Они живут в TaskItems,
    /// поэтому включают join и сужают выдачу до задач — проект или человек «просроченными» не бывают.
    /// </summary>
    public bool HasTaskFilters => AssigneeId is not null || StatusIds is { Count: > 0 } || OverdueOnly;
}

public sealed record SearchPage(IReadOnlyList<SearchHit> Items, int Total);

/// <param name="ParentId">Задача комментария: сам комментарий открыть негде, открывают его задачу.</param>
/// <param name="Content">Лучший чанк источника без подсветки — то, что читает реранкер. Наружу не уходит:
/// клиенту показывается Snippet с &lt;mark&gt;, а модели нужен чистый текст.</param>
/// <param name="IsClosed">Флаг чанка: задача в финальном статусе. Уходит наружу пометкой «архив».</param>
/// <param name="IsVisual">Лучший чанк источника — из визуальной половины: картинку нашли по кадру, а в её
/// <paramref name="Content"/> лежит только имя файла. Реранкер такую находку не видит (см. SearchQueryHandler).</param>
public sealed record SearchHit(
    SearchSourceType SourceType,
    Guid SourceId,
    Guid? BoardId,
    string Title,
    string Snippet,
    double Score,
    string? TaskCode,
    DateTime UpdatedAt,
    Guid? ParentId,
    string Content = "",
    bool IsClosed = false,
    bool IsVisual = false);
