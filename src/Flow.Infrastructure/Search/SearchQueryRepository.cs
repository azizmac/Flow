using System.Text;
using Flow.Application.Abstractions;
using Flow.Application.Features.Search;
using Flow.Domain.Entities;
using Flow.Infrastructure.Persistence;
using Flow.Shared.Contracts.Search;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Pgvector;

namespace Flow.Infrastructure.Search;

/// <summary>
/// Гибридная выдача одним запросом. Обе половины — векторная (HNSW) и полнотекстовая (GIN) — берут
/// свои топ-N чанков, дальше слияние RRF, свёртка чанков в источники и подсветка. Один SQL, а не два
/// параллельных: так это один заход в базу и одно соединение из пула, а обе половины и без того
/// укладываются в десятки миллисекунд на своих индексах.
/// </summary>
internal sealed class SearchQueryRepository(FlowDbContext db, IEmbeddingGenerator embedder, IVisionEmbeddingGenerator vision, SearchOptions options)
    : ISearchQueryRepository
{
    /// <summary>
    /// Условие, одинаковое для обеих половин: своя версия модели, выбранные типы, проект и архив.
    /// Чанки прошлой ModelVersion лежат рядом до конца переиндексации — искать по ним нельзя,
    /// они из другого векторного пространства.
    /// </summary>
    private const string CommonFilter =
        """
        c."ModelVersion" = @model
            AND c."SourceType" = ANY(@types)
            AND (@boardId::uuid IS NULL OR c."BoardId" = @boardId)
            AND (@visible::uuid[] IS NULL OR c."SourceType" = 4 OR c."BoardId" = ANY(@visible))
            AND (@excludedTaskId::uuid IS NULL OR c."SourceType" <> 1 OR c."SourceId" <> @excludedTaskId)
            AND (@includeArchived OR c."IsClosed" = false)
            AND (@since::timestamptz IS NULL OR c."SourceUpdatedAt" >= @since)
        """;

    // Воркер может отставать. Чанк допустим только пока источник существует в том же проекте.
    // Это проверяется до LIMIT каждой ветки, включая картинки, а не при обогащении готовой страницы.
    // После переноса старый текст может содержать поля, недоступные уже в новом проекте.
    private const string CurrentSource =
        """
        AND CASE c."SourceType"
            WHEN 1 THEN EXISTS (
                SELECT 1 FROM "TaskItems" t
                WHERE t."Id" = c."SourceId" AND t."BoardId" = c."BoardId")
            WHEN 2 THEN EXISTS (
                SELECT 1 FROM "TaskComments" m JOIN "TaskItems" t ON t."Id" = m."TaskId"
                WHERE m."Id" = c."SourceId" AND t."BoardId" = c."BoardId")
            WHEN 3 THEN EXISTS (
                SELECT 1 FROM "Boards" b
                WHERE b."Id" = c."SourceId" AND b."Id" = c."BoardId")
            WHEN 4 THEN c."BoardId" IS NULL AND EXISTS (
                SELECT 1 FROM "Users" u WHERE u."Id" = c."SourceId" AND u."Status" <> 2)
            WHEN 5 THEN EXISTS (
                SELECT 1 FROM "Attachments" a JOIN "TaskItems" t ON t."Id" = a."TaskId"
                WHERE a."Id" = c."SourceId" AND a."BoardId" = t."BoardId" AND t."BoardId" = c."BoardId")
            WHEN 6 THEN EXISTS (
                SELECT 1 FROM "GitDevelopmentLinks" l JOIN "TaskItems" t ON t."Id" = l."TaskId"
                WHERE l."Id" = c."SourceId" AND l."Kind" IN (1, 2) AND t."BoardId" = c."BoardId")
            ELSE false
        END
        """;

    /// <summary>
    /// Фильтры из строки запроса, которых в чанке нет: исполнитель, статус, просроченность.
    /// Живут в TaskItems, поэтому идут вместе с join и только по задачам (см. SearchCriteria.HasTaskFilters).
    /// </summary>
    private const string TaskFilter =
        """
        AND c."SourceType" = 1 AND ti."BoardId" = c."BoardId"
            AND (@assignee::uuid IS NULL OR ti."AssigneeId" = @assignee)
            AND (@statuses::uuid[] IS NULL OR ti."StatusId" = ANY(@statuses))
            AND (NOT @overdue OR (ti."DueDate" IS NOT NULL AND ti."DueDate" < CURRENT_DATE AND c."IsClosed" = false))
        """;

    public async Task<(User? Actor, TaskItem? Task)> RefreshAccessAsync(Guid actorId, Guid? taskId, CancellationToken cancellationToken)
    {
        var actor = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == actorId, cancellationToken);
        var task = taskId is { } id && actor is { IsActive: true }
            ? await db.TaskItems.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, cancellationToken)
            : null;
        return (actor, task);
    }

    public async Task<SearchPage> SearchAsync(SearchCriteria criteria, CancellationToken cancellationToken)
    {
        var useVector = criteria.QueryEmbedding is not null;
        var useVision = criteria.VisionQueryEmbedding is not null;
        var sql = BuildSql(useVector, criteria.UseText, criteria.HasTaskFilters, useVision);
        var parameters = BuildParameters(criteria);

        List<SearchRow> rows;
        if (useVector || useVision)
        {
            // ef_search и iterative_scan — сессионные настройки pgvector, поэтому нужна транзакция
            // с SET LOCAL. iterative_scan обязателен из-за фильтров: без него HNSW отдаёт свои N
            // ближайших, и после WHERE по типу и проекту от них может не остаться почти ничего.
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            await db.Database.ExecuteSqlRawAsync(
                $"SET LOCAL hnsw.ef_search = {Math.Clamp(options.Query.HnswEfSearch, 1, 1000)}; " +
                "SET LOCAL hnsw.iterative_scan = relaxed_order;",
                cancellationToken);

            rows = await db.Database.SqlQueryRaw<SearchRow>(sql, parameters).ToListAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        else
        {
            rows = await db.Database.SqlQueryRaw<SearchRow>(sql, parameters).ToListAsync(cancellationToken);
        }

        var total = rows.Count == 0 ? 0 : (int)rows[0].Total;
        // Для пустой страницы SQL возвращает одну строку только ради Total.
        return new SearchPage(criteria.Offset >= total || criteria.Limit == 0 ? [] : rows.Select(ToHit).ToArray(), total);
    }

    private static string BuildSql(bool useVector, bool useText, bool taskFilters, bool useVision)
    {
        var sql = new StringBuilder();
        var halves = new List<string>();

        // Источник обеих половин: при задачных фильтрах — чанки задач, склеенные с самими задачами.
        var source = taskFilters
            ? "\"SearchChunks\" c JOIN \"TaskItems\" ti ON ti.\"Id\" = c.\"SourceId\""
            : "\"SearchChunks\" c";

        var filter = CommonFilter + "\n    " + (taskFilters ? TaskFilter : CurrentSource);
        // Визуальная половина ищет среди чанков своей модели: это другое векторное пространство,
        // и отделено оно единственным признаком — версией модели в чанке.
        var visionFilter = filter.Replace("@model", "@visionModel");

        sql.Append("WITH ");

        if (useVector)
        {
            // Окно считается по уже урезанной выборке: row_number поверх LIMIT, а не наоборот —
            // иначе PostgreSQL отсортировал бы весь индекс и HNSW стал бы бесполезен.
            sql.Append(
                $"""
                 vector_hits AS (
                     SELECT v."Id", row_number() OVER (ORDER BY v.distance, v."Id") AS rank
                     FROM (
                         SELECT c."Id", c."Embedding" <=> @query AS distance
                         FROM {source}
                         WHERE {filter} AND c."Embedding" IS NOT NULL
                         ORDER BY c."Embedding" <=> @query
                         LIMIT @vectorTopN
                     ) v
                 )
                 """);
            halves.Add("SELECT \"Id\" AS id, 1.0 / (@rrfK + rank) AS score FROM vector_hits");
        }

        if (useVision)
        {
            if (useVector)
                sql.Append(",\n");

            // Та же механика, что у текстовой векторной половины, но в другом пространстве и по своей
            // версии модели: в выдачу попадают картинки, похожие на запрос по смыслу кадра.
            sql.Append(
                $"""
                 vision_hits AS (
                     SELECT v."Id", row_number() OVER (ORDER BY v.distance, v."Id") AS rank
                     FROM (
                         SELECT c."Id", c."Embedding" <=> @visionQuery AS distance
                         FROM {source}
                         WHERE {visionFilter} AND c."Embedding" IS NOT NULL
                         ORDER BY c."Embedding" <=> @visionQuery
                         LIMIT @vectorTopN
                     ) v
                 )
                 """);
            halves.Add("SELECT \"Id\" AS id, 1.0 / (@rrfK + rank) AS score FROM vision_hits");
        }

        if (useText)
        {
            if (useVector || useVision)
                sql.Append(",\n");

            sql.Append(
                $"""
                 text_hits AS (
                     SELECT t."Id", row_number() OVER (ORDER BY t.text_rank DESC, t."Id") AS rank
                     FROM (
                         SELECT c."Id", ts_rank_cd(c."Tsv", tsq) AS text_rank
                         FROM {source}, websearch_to_tsquery('russian', @text) tsq
                         WHERE {filter} AND c."Tsv" @@ tsq
                         ORDER BY ts_rank_cd(c."Tsv", tsq) DESC, c."Id"
                         LIMIT @textTopN
                     ) t
                 )
                 """);
            halves.Add("SELECT \"Id\" AS id, 1.0 / (@rrfK + rank) AS score FROM text_hits");
        }

        if (halves.Count == 0)
        {
            // Искать нечего — в строке были только фильтры («мои просроченные»): отбираем по ним
            // и сортируем по дате источника. Оценка у всех одна, порядок задаёт ORDER BY ниже.
            sql.Clear();
            sql.Append(
                $"""
                 WITH merged AS (
                     SELECT c."Id" AS id, 0.0 AS score
                     FROM {source}
                     WHERE {filter}
                     ORDER BY c."SourceUpdatedAt" DESC, c."Id"
                     LIMIT @vectorTopN
                 )
                 """);
        }
        else
        {
            // RRF: складываются обратные ранги, а не сами оценки — косинус и ts_rank несравнимы.
            sql.Append(",\nmerged AS (\n    SELECT id, SUM(score) AS score FROM (\n        ");
            sql.Append(string.Join("\n        UNION ALL\n        ", halves));
            sql.Append("\n    ) both_halves GROUP BY id\n)");
        }

        // Лучший чанк из визуального пространства — картинку нашли по кадру, а текста у неё нет: это
        // признак для реранкера (SearchHit.IsVisual). Без визуальной половины таких чанков в merged не бывает.
        var isVisual = useVision ? "b.\"ModelVersion\" = @visionModel" : "false";

        // Свёртка чанков в источники: у источника остаётся его лучший чанк, он же идёт в подсветку.
        sql.Append(
            $"""
            ,
            best AS (
                SELECT DISTINCT ON (c."SourceType", c."SourceId")
                       c."SourceType", c."SourceId", c."BoardId", c."Content", c."SourceUpdatedAt", c."IsClosed", c."ModelVersion", m.score
                FROM merged m JOIN "SearchChunks" c ON c."Id" = m.id
                ORDER BY c."SourceType", c."SourceId", m.score DESC, c."Id"
            ),
            totals AS (
                SELECT count(*) AS n FROM best
            )
            SELECT b."SourceType" AS "SourceType",
                   b."SourceId" AS "SourceId",
                   b."BoardId" AS "BoardId",
                   COALESCE(ti."Title", ct."Title", bd."Name", at."FileName", sl."Title",
                            NULLIF(btrim(COALESCE(u."FirstName", '') || ' ' || COALESCE(u."LastName", '')), ''),
                            u."Username", '') AS "Title",
                   ts_headline('russian', b."Content", websearch_to_tsquery('russian', @text),
                               'MaxFragments=2, MinWords=5, MaxWords=20, StartSel=<mark>, StopSel=</mark>') AS "Snippet",
                   b.score::double precision AS "Score",
                   COALESCE(ti."Code", ct."Code", att."Code", slt."Code") AS "TaskCode",
                   b."SourceUpdatedAt" AS "UpdatedAt",
                   COALESCE(cm."TaskId", at."TaskId", sl."TaskId") AS "ParentId",
                   b."Content" AS "Content",
                   b."IsClosed" AS "IsClosed",
                   {isVisual} AS "IsVisual",
                   totals.n AS "Total"
            FROM best b CROSS JOIN totals
            LEFT JOIN "TaskItems" ti ON b."SourceType" = 1 AND ti."Id" = b."SourceId"
            LEFT JOIN "TaskComments" cm ON b."SourceType" = 2 AND cm."Id" = b."SourceId"
            LEFT JOIN "TaskItems" ct ON ct."Id" = cm."TaskId"
            LEFT JOIN "Boards" bd ON b."SourceType" = 3 AND bd."Id" = b."SourceId"
            LEFT JOIN "Users" u ON b."SourceType" = 4 AND u."Id" = b."SourceId"
            LEFT JOIN "Attachments" at ON b."SourceType" = 5 AND at."Id" = b."SourceId"
            LEFT JOIN "TaskItems" att ON att."Id" = at."TaskId"
            LEFT JOIN "GitDevelopmentLinks" sl ON b."SourceType" = 6 AND sl."Id" = b."SourceId"
            LEFT JOIN "TaskItems" slt ON slt."Id" = sl."TaskId"
            ORDER BY b.score DESC, b."SourceUpdatedAt" DESC, b."SourceType", b."SourceId"
            LIMIT GREATEST(1, @limit)
            OFFSET (SELECT GREATEST(0, LEAST(@offset, n - 1)) FROM totals)
            """);

        return sql.ToString();
    }

    private static SearchHit ToHit(SearchRow row) =>
        new((SearchSourceType)row.SourceType,
            row.SourceId,
            row.BoardId,
            row.Title,
            row.Snippet,
            row.Score,
            row.TaskCode,
            row.UpdatedAt,
            row.ParentId,
            row.Content,
            row.IsClosed,
            row.IsVisual);

    private NpgsqlParameter[] BuildParameters(SearchCriteria criteria)
    {
        var parameters = new List<NpgsqlParameter>
        {
            new("model", embedder.ModelVersion),
            new("types", NpgsqlDbType.Array | NpgsqlDbType.Integer) { Value = criteria.Types.Select(type => (int)type).ToArray() },
            new("boardId", NpgsqlDbType.Uuid) { Value = (object?)criteria.BoardId ?? DBNull.Value },
            new("excludedTaskId", NpgsqlDbType.Uuid) { Value = (object?)criteria.ExcludedTaskId ?? DBNull.Value },
            // Видимые проекты — в общем условии обеих половин (и в HNSW, и в GIN): фильтр после слияния съел бы окно.
            new("visible", NpgsqlDbType.Array | NpgsqlDbType.Uuid) { Value = (object?)criteria.VisibleBoardIds?.ToArray() ?? DBNull.Value },
            new("includeArchived", criteria.IncludeArchived),
            new("text", criteria.Query),
            new("rrfK", criteria.RrfK),
            new("limit", criteria.Limit),
            new("offset", criteria.Offset),
            new("since", NpgsqlDbType.TimestampTz) { Value = (object?)criteria.UpdatedSince ?? DBNull.Value },
            // vectorTopN задаёт и размер окна выдачи «только по фильтрам» — она тоже не безразмерна.
            new("vectorTopN", criteria.VectorTopN)
        };

        if (criteria.QueryEmbedding is { } embedding)
            parameters.Add(new NpgsqlParameter("query", new HalfVector(embedding.Select(value => (Half)value).ToArray())));

        if (criteria.VisionQueryEmbedding is { } visionEmbedding)
        {
            parameters.Add(new NpgsqlParameter("visionQuery", new HalfVector(visionEmbedding.Select(value => (Half)value).ToArray())));
            parameters.Add(new NpgsqlParameter("visionModel", vision.ModelVersion));
        }

        if (criteria.UseText)
            parameters.Add(new NpgsqlParameter("textTopN", criteria.TextTopN));

        if (criteria.HasTaskFilters)
        {
            parameters.Add(new NpgsqlParameter("assignee", NpgsqlDbType.Uuid) { Value = (object?)criteria.AssigneeId ?? DBNull.Value });
            parameters.Add(new NpgsqlParameter("statuses", NpgsqlDbType.Array | NpgsqlDbType.Uuid)
            {
                Value = criteria.StatusIds is { Count: > 0 } statuses ? statuses.ToArray() : DBNull.Value
            });
            parameters.Add(new NpgsqlParameter("overdue", criteria.OverdueOnly));
        }

        return parameters.ToArray();
    }

    /// <summary>
    /// Похожие задачи: вектор берётся у первого чанка самой задачи — он посчитан при индексации,
    /// и модель здесь не нужна вовсе. Сначала ближайшие чанки по HNSW, потом свёртка в задачи:
    /// иначе DISTINCT ON пришлось бы считать по всей таблице и индекс не работал бы.
    /// </summary>
    public async Task<IReadOnlyList<SearchHit>> FindSimilarAsync(Guid taskId, Guid boardId, int limit, CancellationToken cancellationToken)
    {
        var parameters = new NpgsqlParameter[]
        {
            new("model", embedder.ModelVersion),
            new("taskId", taskId),
            new("limit", Math.Max(1, limit)),
            // Запас на свёртку: у длинной задачи несколько чанков, и после DISTINCT ON их станет меньше.
            new("scan", Math.Max(1, limit) * 5),
            new("boardId", boardId)
        };

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        await db.Database.ExecuteSqlRawAsync(
            $"SET LOCAL hnsw.ef_search = {Math.Clamp(options.Query.HnswEfSearch, 1, 1000)}; " +
            "SET LOCAL hnsw.iterative_scan = relaxed_order;",
            cancellationToken);

        var rows = await db.Database.SqlQueryRaw<SearchRow>(
            """
            WITH source AS (
                SELECT c."Embedding" FROM "SearchChunks" c
                JOIN "TaskItems" t ON t."Id" = c."SourceId" AND t."BoardId" = c."BoardId"
                WHERE c."SourceType" = 1 AND c."SourceId" = @taskId AND c."ModelVersion" = @model
                  AND c."BoardId" = @boardId AND c."Embedding" IS NOT NULL
                ORDER BY c."ChunkIndex"
                LIMIT 1
            ),
            near AS (
                SELECT c."SourceId", c."BoardId", c."Content", c."SourceUpdatedAt",
                       c."Embedding" <=> (SELECT "Embedding" FROM source) AS distance
                FROM "SearchChunks" c
                WHERE c."SourceType" = 1
                  AND c."ModelVersion" = @model
                  AND c."Embedding" IS NOT NULL
                  AND c."IsClosed" = false
                  AND c."SourceId" <> @taskId
                  AND c."BoardId" = @boardId
                  AND EXISTS (
                      SELECT 1 FROM "TaskItems" t JOIN "Statuses" s ON s."Id" = t."StatusId"
                      WHERE t."Id" = c."SourceId" AND t."BoardId" = @boardId AND NOT s."IsFinal")
                  AND EXISTS (SELECT 1 FROM source)
                ORDER BY c."Embedding" <=> (SELECT "Embedding" FROM source)
                LIMIT @scan
            ),
            best AS (
                SELECT DISTINCT ON ("SourceId") "SourceId", "BoardId", "Content", "SourceUpdatedAt", distance
                FROM near
                ORDER BY "SourceId", distance
            )
            SELECT 1 AS "SourceType",
                   b."SourceId" AS "SourceId",
                   b."BoardId" AS "BoardId",
                   COALESCE(ti."Title", '') AS "Title",
                   left(b."Content", 200) AS "Snippet",
                   (1 - b.distance)::double precision AS "Score",
                   ti."Code" AS "TaskCode",
                   b."SourceUpdatedAt" AS "UpdatedAt",
                   NULL::uuid AS "ParentId",
                   b."Content" AS "Content",
                   false AS "IsClosed",
                   false AS "IsVisual",
                   count(*) OVER () AS "Total"
            FROM best b JOIN "TaskItems" ti ON ti."Id" = b."SourceId"
            ORDER BY b.distance, b."SourceId"
            LIMIT @limit
            """,
            parameters).ToListAsync(cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return rows.Select(ToHit).ToArray();
    }

    /// <summary>Строка выдачи: имена свойств совпадают с псевдонимами столбцов в SQL.</summary>
    private sealed class SearchRow
    {
        public int SourceType { get; init; }

        public Guid SourceId { get; init; }

        public Guid? BoardId { get; init; }

        public string Title { get; init; } = string.Empty;

        public string Snippet { get; init; } = string.Empty;

        public double Score { get; init; }

        public string? TaskCode { get; init; }

        public DateTime UpdatedAt { get; init; }

        /// <summary>Задача комментария; у остальных типов null.</summary>
        public Guid? ParentId { get; init; }

        /// <summary>Лучший чанк источника: уходит в реранкер, наружу не отдаётся.</summary>
        public string Content { get; init; } = string.Empty;

        /// <summary>Задача (или задача-владелец) в финальном статусе — пометка «архив» в выдаче.</summary>
        public bool IsClosed { get; init; }

        /// <summary>Лучший чанк — визуальный: в реранкер такая находка не идёт.</summary>
        public bool IsVisual { get; init; }

        /// <summary>Количество доступных источников до разбиения на страницы.</summary>
        public long Total { get; init; }
    }
}
