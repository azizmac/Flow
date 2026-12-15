# Flow.Infrastructure — слой персистентности и интеграций

Слой: `src/Flow.Infrastructure` (C#/.NET 10). Зависит от `Flow.Application` (и через него от `Flow.Domain`, `Flow.Shared`, `Flow.Auth.Contracts`). Реализует абстракции `Flow.Application/Abstractions` поверх EF Core (Npgsql + pgvector), S3, HTTP-API Git-хостингов, llama-server и OpenCode. Про HTTP/cookie/Identity не знает — это территория Flow.Api.

## Назначение слоя

- **EF Core-персистенция**: `FlowDbContext` (схема `public`), конфигурации всех сущностей, EF-репозитории и `UnitOfWork` — единственный способ коммита (`IUnitOfWork.SaveChangesAsync`).
- **Миграции** ядра (41 шт., `Migrations/`) и сырой SQL того, что EF не умеет: HNSW/GIN/pg_trgm, SQL-функции `flow_cf_*`, рекурсивный CTE дерева, `FOR UPDATE SKIP LOCKED`.
- **Поисковый индекс** (`Search/`): очередь индексации, фоновый воркер, текстовый/визуальный эмбеддеры, реранкер, извлечение текста из вложений (`Extraction/`), гибридная выдача одним SQL (`SearchQueryRepository`).
- **Хранилище вложений** (`Storage/`): `IFileStorage` поверх S3-совместимого сервиса (в стеке — MinIO).
- **Интеграции** (`GitIntegration/`, `Repositories/`, `OpenCode/`): клиент API GitHub/GitLab/Gitea/Forgejo, разбор доставок вебхуков, локальные git-checkout'ы репозиториев для анализа, HTTP-клиент к OpenCode.
- **Фоновые воркеры** (`BackgroundService`): `SearchIndexingWorker`, `GitWorker`, `RecurrenceWorker`, `RepositorySyncRecoveryService`. Отдельного Worker-хоста нет — всё живёт в процессе Flow.Api (в комментарии `SearchIndexingWorker` явно сказано: вынести позже можно без изменения кода, выставив `Search:Indexing:Enabled=false` в Api).

## FlowDbContext

`Persistence/FlowDbContext.cs` — `sealed`, primary-constructor, единственный `DbContext` ядра. Доменные `DbSet` публичные; **поисковые internal**: `SearchChunk` и `SearchIndexRequest` — «проекция, а не домен» (комментарий в коде), наружу из сборки не торчат, Application работает через `ISearchIndexQueue`/`ISearchIndexRepository`.

- `OnModelCreating`: `ApplyConfigurationsFromAssembly` (26 конфигураций в `Persistence/Configurations/`) + `CustomFieldSql.Register(modelBuilder)` — регистрация DbFunction `flow_cf_text/number/date/any` (схема `public`, параметр `customFields` — `jsonb`).
- **Схема `public`** — ядро; учётные записи (Identity + OpenIddict) живут в схеме `auth` отдельного `AuthDbContext` (Flow.Auth), связь — по одному Guid (`AspNetUsers.Id = Users.Id`). Design-time фабрика у Auth — `Flow.Auth/Data/AuthDbContextFactory` (`IDesignTimeDbContextFactory<AuthDbContext>`); у `FlowDbContext` своей фабрики нет, миграции применяются приложением (`Flow.Api`) и в тестах.
- `Persistence/FlowDatabase.MigrateAsync(scopedServices)`: `Database.MigrateAsync` + **`NpgsqlDataSource.ReloadTypesAsync`**. Второе обязательно из-за pgvector: `CREATE EXTENSION vector` выполняется миграцией, а Npgsql читает каталог типов один раз при первом подключении — без перезагрузки запись `halfvec` падает с «Cannot resolve halfvec» до перезапуска процесса.
- Строка подключения — `ConnectionStrings:Postgres` (env `ConnectionStrings__Postgres`); без неё `AddFlowInfrastructure` бросает `InvalidOperationException`.
- `Persistence/CustomFieldSql.cs` — тела SQL-функций `flow_cf_*` как константы (`CreateFunctionsSql`/`DropFunctionsSql`), которые исполняет миграция `AddCustomFields`. Функции `LANGUAGE sql IMMUTABLE PARALLEL SAFE`, берут значение одного поля по Id; число/дата приводятся, только если в jsonb лежит значение нужного вида, иначе NULL — битое значение не роняет запрос. Методы-обёртки в C# бросают `InvalidOperationException` (вызываются только как DbFunction в запросе).

## Схема БД

Все таблицы — схема `public`, PK `uuid` (у значимой части сущностей `ValueGeneratedNever` — Id задаёт домен; иначе EF новый элемент коллекции уже сохранённого агрегата принял бы за существующий и отправил UPDATE на 0 строк — это повторящееся замечание в конфигурациях Status, TaskType, CustomField, TaskScreen, TaskLink, TaskTemplate, BoardTemplate, DashboardWidget, Group, Sprint, Milestone, SavedFilter, TaskRecurrence, PermissionSet и всех `Git*`).

### Boards / Statuses / TaskTypes / StatusTransitions (агрегат Board)

- **Boards**: `Key varchar(10)` unique, `Name (200)`, `NextTaskNumber`, `DefaultRole int null` (null — роль в проекте равна глобальной), `Visibility int` (0 = Open), `WorkflowMode int`, `DoneColumnDays int` default = `Board.DefaultDoneColumnDays` (14). Каскады от Board: Statuses, TaskTypes, TaskItems, Screens, CustomFields, Transitions (`BoardConfiguration`).
- **Statuses**: `Name (100)`, `SortOrder`, `IsInitial`, `IsFinal`, `Type int null` (вид), `WipLimit int null`, `GraphX/GraphY double null` (ручная раскладка графа). Unique `(BoardId, SortOrder)` и `(BoardId, Name)` — страховка гонки; регистр имён проверяет домен.
- **TaskTypes**: `Name (50)`, `Kind int`, `SortOrder`, `IsDefault`, `IsArchived`; unique `(BoardId, Name)`. `Level` — computed, в БД нет (`builder.Ignore`).
- **StatusTransitions**: FK на Board и оба статуса — **cascade** (удалить статус = убрать его переходы), FK на `TaskType` — cascade (переходы типа уходят с типом; `TaskTypeId null` — проектный workflow). Unique `(BoardId, TaskTypeId, FromStatusId, ToStatusId)` с `AreNullsDistinct(false)` (NULLS NOT DISTINCT): иначе Postgres считал бы два перехода «из любого» разными. Условия — скалярные колонки `MinRole`/`RequireAssignee`/`RequireChildrenDone`/`RequireChecklistDone`; вычисляемое свойство `Conditions` — `Ignore`; `RequireFields` — `PrimitiveCollection<Guid>` колонкой `uuid[]` (миграция `AddScreensAndRequireFields`).

### TaskItems и owned-коллекции

- **TaskItems** (ядро списка): `Code varchar(20)` unique + value-converter `TaskCode` (в выражениях EF конвертер не разворачивает — см. «Репозитории»), `Title (200)`, `Description (4000)`, `Priority int`, `StartDate/DueDate date`, `StoryPoints numeric(5,1)`, `EstimateMinutes int`, `UpdatedAt`, `StatusChangedAt timestamptz` (окно финальной колонки канбана), `Rank varchar(200) COLLATE "C"` — **COLLATE "C" обязателен**: по правилам локали 'a' < 'B', порядок ключей дробного индекса сломался бы.
- FK и поведение удаления: `StatusId` **Restrict** (инвариант «статус не удалить, пока на нём задачи»), `TypeId` Restrict + индекс (удаление типов — только через `BoardRepository.RemoveAsync`), `AssigneeId`/`CreatedById` Restrict + индексы (людей не удаляют, а деактивируют — FK страхует), `ParentId` → TaskItems **Restrict** + индекс (поддерево удаляет хендлер: каскад БД прошёл бы мимо журнала, очереди индексации и S3), `SprintId`/`MilestoneId`/`TeamId` **SetNull** + индексы.
- Unique `(BoardId, Rank)` = `IX_TaskItems_BoardId_Rank` — `UnitOfWork` переводит по нему 23505 в `RankConflictException`.
- `CustomFields jsonb not null default '{}'` + GIN `jsonb_path_ops` (сырой SQL миграции); чтение — функции `flow_cf_*`.
- Триграммные индексы `gin_trgm_ops` по `Title` и `Code` (миграция `AddTaskTrigramIndexes`): ILIKE с ведущим `%` btree не использует вовсе — без них seq scan, причём трижды за запрос (выборка + два CountAsync).
- **TaskChecklistItems** — owned-коллекция: FK `TaskId` cascade, `Id ValueGeneratedNever`, индекс `(TaskId, SortOrder)`; грузится вместе с задачей (нужен прогресс «4/5»).

### Users и доступ

- **Users**: `Username`/`Email` unique (значения нормализованы доменом в lower — обычный индекс даёт регистронезависимость), `Role int`, `Status int`, `StatusChangedAt`; `IsActive`/`CanBeAssigned`/`FullName` — `Ignore` (вычисляются; запросы фильтруют по `Status`). Настройки — complex type колонками `PrefSidebarMode`/`PrefStartPage`/`PrefTasksPageSize`/`PrefTasksView`. `UserLinks` — owned, PK `(UserId, Type)`.
- **BoardMembers**: PK `(BoardId, UserId)`; FK Board cascade, User и AddedBy — Restrict; `PermissionSetId` SetNull (+ индекс); индексы `UserId` («мои проекты»), `AddedById`.
- **Groups / GroupMembers / BoardGroups**: PK `(GroupId, UserId)` и `(BoardId, GroupId)`; каскад от группы и проекта, люди — Restrict; у `BoardGroup` — `Role`, `PermissionSetId` SetNull, индексы GroupId/AddedById/PermissionSetId. `Group.Name` unique (регистр проверяет Application, индекс страхует точные дубли).
- **PermissionSets**: `Permissions` — колонка `int[]` (PrimitiveCollection, числа `ProjectPermission`); `Name` unique.
- **SavedFilters / SavedFilterStars**: владелец Restrict; звёзды — каскад от фильтра и от пользователя, PK `(FilterId, UserId)`.

### Задачи: связи, лента, вложения, планирование

- **TaskLinks**: каскад на **обе** задачи (связь без одной из них смысла не имеет), unique `(SourceTaskId, TargetTaskId, Type)`, индекс `(TargetTaskId, Type)` — под входящие и счётчик блокировок, `CreatedById` Restrict.
- **TaskComments**: каскад от задачи, автор Restrict, индекс `(TaskId, CreatedAt)`; owned `TaskCommentMentions` PK `(CommentId, UserId)` (User — Restrict).
- **TaskActivities**: каскад от задачи, `ActorId` Restrict; `OldValue`/`NewValue` — `text` без лимита; `Source`/`SourceUrl` (для записей из Git-источника); индекс `(TaskId, CreatedAt)`.
- **Attachments**: каскад от задачи, `UploadedById` Restrict; **unique `(TaskId, ContentHash)`** — дубль в задаче отсекается и на уровне БД; индексы `(TaskId, UploadedAt)`, `UploadedById`; `Width`/`Height int null` (индекса нет — по ним не фильтруют).
- **Sprints**: `SprintCommitments` — owned PK `(SprintId, TaskId, Kind)`, `StoryPoints numeric(5,1)`; **FK на задачу в снимке нет намеренно** — удалённая задача остаётся в «взято на старте». Частичный unique `IX_Sprints_BoardId_Active` с фильтром `"State" = 1` — «один активный спринт на проект» как страховка к проверке в Application.
- **Milestones**: `SharedBoardIds uuid[]` (общие вехи — массивом, как `TaskTypeIds`; удалённый проект из массива просто перестаёт значить), unique `(BoardId, Name)`, индекс `(BoardId, SortOrder)`.
- **CustomFields**: unique `(BoardId, Key)` (Key по регулярке, неизменяем); `Options` — owned `ToJson()` (одна jsonb-колонка: варианты читают всегда целиком); `TaskTypeIds uuid[]`.
- **TaskScreens**: `Fields` — owned `ToJson()`; unique `(BoardId, TaskTypeId, Context)` NULLS NOT DISTINCT (тип null — «для всех типов», и он тоже один); FK TaskType cascade.
- **TaskRecurrences**: unique `TemplateTaskId` (одно правило на задачу), каскад от задачи и проекта, автор Restrict, индекс `IsActive`; правило — complex type колонками `RuleFrequency/RuleInterval/RuleWeekDays/RuleMonthDay`. **TaskRecurrenceOccurrences**: PK `(RecurrenceId, OccursOn)` — дедуп у двух хостов; `TaskId` SetNull + индекс: удалённая копия оставляет вхождение, чтобы дата не сгенерировалась заново.
- **TaskCodeAliases**: PK — сам код (`Code`, до 32); FK на задачу cascade; `GetAsync` через `FindAsync` по нормализованному верхнему регистру.
- **Dashboards / DashboardWidgets**: виджеты — каскад, `Config` jsonb; владелец Restrict. **BoardTemplates**: `Payload` jsonb. **TaskTemplates**: `CustomFields`/`Subtasks` jsonb, `Checklist` `text[]`; каскад от проекта, `TypeId` **SetNull** (при удалении проекта RESTRICT на типе мог бы сработать раньше удаления шаблона).

### Git-интеграция (таблицы `Git*`, переименованы из `Scm*`)

- **GitHostConnections**: `Name`, `BaseUrl` (self-hosted), `SecretProtected` (шифруется в Flow.Api), `AuthKind` + `AppId/InstallationId` (GitHub App), `CheckedLogin`, `LastError`; `CreatedById` Restrict.
- **GitRepositories**: unique `(ConnectionId, ExternalId)`, каскад от подключения; `SyncState` — **concurrency token** (состояние локальной копии), `LastSyncedCommit`, `LastSyncedAt`, `LastSyncError`.
- **GitRepositoryBoards**: PK `(RepositoryId, BoardId)`, каскад от обоих; `OnPullRequestOpenedStatusId`/`OnPullRequestMergedStatusId` — FK SetNull (статус автоперехода удалили — автопереход выключается); `SmartCommits`, `CommentOnPullRequests` — колонки автоматизации.
- **GitDevelopmentLinks**: unique `(TaskId, RepositoryId, Kind, ExternalId)` + индекс `(RepositoryId, Kind, ExternalId)`; каскад от задачи и репозитория; `AuthorUserId` SetNull; `Note` — причина отказа автоперехода (не ошибка доставки).
- **GitIntegrationJobs**: `Payload` jsonb (нормализованное событие), unique `(RepositoryId, DeliveryId)` (идемпотентность вебхука), индекс `(Status, NextAttemptAt)` — выборка воркера, каскад от репозитория.

### Поисковый индекс (internal-сущности)

- **SearchChunks**: `Id`, `SourceType int`, `SourceId`, `BoardId null` (у человека — null), `ChunkIndex`, `Content text` (чистый текст **без шапки** — подсветка и FTS по нему), `ContentHash bytea` (SHA-256), `Embedding halfvec(512) NULL` (fp16 вдвое легче; NULL — чанк проиндексирован без модели, векторная половина такие чанки пропускает явным `Embedding IS NOT NULL`), `IsClosed`, `ModelVersion`, `SourceUpdatedAt`, `IndexedAt`. Столбец-тень **`Tsv tsvector` computed stored** = `to_tsvector('russian', "Content")` — считается самой БД при вставке, в EF-сущности его нет (имя — `SearchChunkConfiguration.TsvProperty`).
- Индексы SearchChunks: EF — `(SourceType, SourceId)`, `(BoardId, IsClosed)`, `ContentHash`, unique `(SourceType, SourceId, ChunkIndex, ModelVersion)` (чанки старой версии живут рядом с новыми до конца переиндексации). Сырой SQL миграции `AddSearchIndex`: **HNSW** `USING hnsw ("Embedding" halfvec_cosine_ops) WITH (m = 16, ef_construction = 64)` и **GIN** по `Tsv`. Размерность столбца — `SearchDimensions.Stored = 512`, отдельно от настройки `Search:Embeddings:Dimensions` (тип фиксирует миграция, настройка режет только вниз).
- **SearchIndexQueue**: `SourceType/SourceId/BoardId/Operation`, `Priority` (0 — живые правки, 1 — массовая переиндексация), `EnqueuedAt`, `AttemptCount`, `NextAttemptAt`, `LastError`. Unique `(SourceType, SourceId, Operation)`; индекс **`(Priority, EnqueuedAt)`** — второй столбец обязан совпадать с ORDER BY воркера, иначе Postgres сортировал весь отфильтрованный набор перед LIMIT (миграция `AddTaskTrigramIndexes` заменила прежний `(Priority, NextAttemptAt)`).

## Миграции

Порядок — по имени файла в `src/Flow.Infrastructure/Migrations` (история `public`, таблица `__EFMigrationsHistory`). 41 миграция:

| # | Миграция | Что делает |
|---|---|---|
| 1 | `InitialCreate` | `Boards`, `Statuses`, `TaskItems` — базовая схема ядра |
| 2 | `AddUsers` | Таблица `Users` |
| 3 | `AddTaskAssignee` | `TaskItems.AssigneeId` + FK/индекс |
| 4 | `AddUserRoleAndStatus` | `Role`/`Status`/`StatusChangedAt` вместо `IsActive`; **Up переписан руками**: данные переносятся SQL'ом (самый ранний по `CreatedAt` — Owner); плюс `TaskItems.CreatedById` |
| 5 | `AddTaskCommentsAndActivity` | `TaskComments`, `TaskCommentMentions`, `TaskActivities`, `TaskItems.DueDate` |
| 6 | `AddSearchIndex` | `CREATE EXTENSION vector`; `SearchChunks` (`halfvec(512)` NOT NULL, generated `Tsv`) и `SearchIndexQueue`; HNSW (`halfvec_cosine_ops`, m=16, ef_construction=64) и GIN по `Tsv` — сырым SQL. Down расширение **не** снимает |
| 7 | `AddAttachments` | Таблица `Attachments` |
| 8 | `MakeSearchEmbeddingOptional` | `Embedding` → nullable (индексация без модели); Down возможен, только пока нет NULL'ов |
| 9 | `AddTaskTrigramIndexes` | `CREATE EXTENSION pg_trgm`; GIN `gin_trgm_ops` по `Title` и `Code`; индекс очереди `(Priority, NextAttemptAt)` → `(Priority, EnqueuedAt)` |
| 10 | `AddAttachmentDimensions` | `Attachments.Width`/`Height` |
| 11 | `AddUserPreferences` | `Users.PrefSidebarMode/PrefStartPage/PrefTasksPageSize` (существующим — размер страницы 100) |
| 12 | `AddTaskTypesAndPlanning` | Таблица `TaskTypes`; `Priority/StartDate/StoryPoints/EstimateMinutes/TypeId/UpdatedAt` у задач. **Up переписан руками** (EF предлагал `TypeId NOT NULL` с пустым Guid): колонки nullable → таблица → 5 типов по умолчанию каждому проекту (CROSS JOIN VALUES) → задачи на тип «Задача» → `UpdatedAt = CreatedAt` → NOT NULL → FK/индекс |
| 13 | `AddProjectAccess` | `BoardMembers`, `Boards.DefaultRole`; данных не переносит — производная роль даёт прежнее поведение |
| 14 | `AddBoardVisibility` | `Boards.Visibility` (default 0 = Open) |
| 15 | `AddTaskHierarchyAndRank` | `ParentId`, `Rank`; существующим задачам ранги `d0001…` по `CreatedAt` внутри проекта (SQL с `row_number()`); unique `(BoardId, Rank)` |
| 16 | `AddTaskLinksAndChecklists` | `TaskLinks`, `TaskChecklistItems` |
| 17 | `AddSavedFilters` | `SavedFilters`, `SavedFilterStars` |
| 18 | `AddWorkflow` | `Boards.WorkflowMode`, `StatusTransitions` |
| 19 | `AddKanban` | `TaskItems.StatusChangedAt` (бэкфилл из журнала: max `CreatedAt` записи `Type = 3`), `Statuses.WipLimit`, `Boards.DoneColumnDays`, `Users.PrefTasksView` |
| 20 | `AddSprints` | `Sprints` (+частичный unique Active), `SprintCommitments`, `TaskItems.SprintId` |
| 21 | `AddMilestones` | `Milestones`, `TaskItems.MilestoneId` |
| 22 | `AddCustomFields` | Таблица `CustomFields`; `TaskItems.CustomFields jsonb` + GIN `jsonb_path_ops`; **создаёт функции `flow_cf_text/number/date/any`** из `CustomFieldSql.CreateFunctionsSql` |
| 23 | `AddScreensAndRequireFields` | `TaskScreens`; `StatusTransitions.RequireFields uuid[]` |
| 24 | `AddDashboards` | `Dashboards`, `DashboardWidgets` |
| 25 | `AddTaskCodeAliases` | `TaskCodeAliases` (PK — код) |
| 26 | `AddTaskRecurrences` | `TaskRecurrences`, `TaskRecurrenceOccurrences` |
| 27 | `AddScmIntegration` | Git-интеграция под прежними именами: `ScmConnections`, `ScmRepositories`, `ScmRepositoryBoards`, `ScmLinks`, `ScmDeliveries` |
| 28 | `AddScmGitHubApp` | Колонки GitHub App (`AuthKind`, `AppId`, `InstallationId`) |
| 29 | `AddScmAutomation` | Статусы автоперехода, `SmartCommits` и прочие колонки автоматизации привязок |
| 30 | `AddSharedMilestones` | `Milestones.SharedBoardIds uuid[]` |
| 31 | `AddStatusGraphLayout` | `Statuses.GraphX`/`GraphY` (double) |
| 32 | `AddTypeWorkflows` | `TaskTypes.OwnWorkflowMode`, `StatusTransitions.TaskTypeId`, unique NULLS NOT DISTINCT |
| 33 | `AddBoardTemplates` | `BoardTemplates` (`Payload jsonb`) |
| 34 | `AddTaskTemplates` | `TaskTemplates` |
| 35 | `AddGroups` | `Groups`, `GroupMembers`, `BoardGroups` |
| 36 | `AddTeams` | `Groups.IsTeam`, `TaskItems.TeamId` + индекс |
| 37 | `AddPermissionSets` | `PermissionSets`; `PermissionSetId` у участников и групп (SetNull) |
| 38 | `AddScmPullRequestComments` | `CommentOnPullRequests` у привязки |
| 39 | `IndexScmLinksInSearch` | Ставит существующие PR/коммиты (`Kind <> 0`, SourceType 6 = Development) в очередь поиска фоновым приоритетом 1: `INSERT … SELECT … ON CONFLICT DO NOTHING` |
| 40 | `AddGitRepositoryWorkspaceSync` | Колонки синхронизации локальных копий: `SyncState`, `LastSyncedCommit`, `LastSyncedAt`, `LastSyncError` |
| 41 | `RenameScmTablesToGit` | Переименование `Scm*` → `Git*` (таблицы, PK, FK, индексы) с сохранением данных; Down переименовывает обратно |

Миграции Auth (`src/Flow.Auth/Migrations`, история `auth.__EFMigrationsHistory`, 4 шт.): `InitialAuth` (таблицы Identity + OpenIddict), `AddMustChangePassword`, `AddAuthSchema` (переезд в схему `auth`), `AddPasswordRiskAcceptedAt` (`PasswordRiskAcceptedAt` — человек принял риск bootstrap-пароля).

Применяет оба контекста хост: `AuthDatabaseInitializer` (миграции Auth + сид OpenIddict + bootstrap-аккаунт) и `BootstrapOwnerSeeder` (миграции `FlowDbContext` через `FlowDatabase.MigrateAsync` + профиль Owner). В выкатке — `run --rm api --migrate` до замены контейнера.

## Репозитории и UnitOfWork

### UnitOfWork (`Persistence/UnitOfWork.cs`)

Единственный способ коммита. Нетривиальная логика:

- **`TouchModifiedTasks()` перед сохранением**: `TaskItem.UpdatedAt` ставится здесь, а не в доменных методах (новое поле, забывшее «тронуть» дату, иначе тихо сломало бы сортировку «по изменению»). Пропускает сущности, изменённые **только в `Rank`** (перестановка в ручном порядке — положение, а не изменение). Если изменён `StatusId` — заодно `MarkStatusChanged(now)` (окно финальной колонки канбана).
- **Чек-лист**: owned-пункты — отдельные записи трекера, сама задача остаётся Unchanged; UnitOfWork собирает владельцев изменённых `TaskChecklistItem` (для Deleted — из `OriginalValue`) и «трогает» задачи по Id. Сначала собрать владельцев, потом трогать: `Entries()` зовёт `DetectChanges` и меняет трекер под перечислением.
- **Очередь индексации в той же транзакции**: если `SearchIndexQueue.HasPending` — явная транзакция: `SaveChangesAsync` + `FlushAsync` очереди (сырой `INSERT … ON CONFLICT` — свой запрос вне EF; без общей транзакции откат правки оставил бы в очереди источник, которого нет). При внешней транзакции (тесты) — просто дописывается в неё.
- **RankConflict**: `catch (DbUpdateException)` с `PostgresException { SqlState = UniqueViolation, ConstraintName = IX_TaskItems_BoardId_Rank }` → `RankConflictException` (Application: `TaskRanks.SaveAsync` пересчитывает ключ по свежим соседям, до трёх попыток).
- `InTransactionAsync(action)` — вложенная транзакция для применения конфигурации по цели (каждая цель — своя); `DiscardChanges()` — `ChangeTracker.Clear()` + `searchQueue.Clear()`.

### Репозитории (`Persistence/Repositories/`, все — scoped, реализуют интерфейсы из `Flow.Application/Abstractions`)

- **BoardRepository**: `GetByIdAsync`/`GetAllAsync` — `Include` статусов, типов, переходов, полей, экранов и привязок репозиториев + `AsSplitQuery` (много коллекций — один JOIN-запрос дал бы взрывной декартов продукт). **`RemoveAsync(board)`** — порядок важен: FK `TaskItems.StatusId`/`TypeId` — Restrict, поэтому сначала догрузить `board.Tasks` и `RemoveRange` задач, и только потом `Remove(board)`; иначе EF либо упёрся бы в 23503, либо бросил «severed required relationship».
- **TaskItemRepository** (самый большой):
  - `SearchAsync`: offset-режим (страницы + сортировка по колонке) или **keyset** (`CreatedAt < at OR (== and Id <)` — страницы не разъезжаются при добавлении задач; работает только с порядком по умолчанию).
  - `Ordered()`: навигационных свойств у TaskItem нет — соседние таблицы подтягиваются **коррелированными подзапросами** (`db.Statuses.Where(…).Select(s => s.SortOrder).FirstOrDefault()` и т.п.). Сортировка по коду — по `Board.Key` + `CreatedAt` (лексикографически WEB-10 встал бы перед WEB-2; номера в проекте последовательны). Пустые (`AssigneeId == null`, `DueDate == null`) — всегда в конец независимо от направления. `Id` в конце — стабильность страниц.
  - `Filtered()`: общий предикат списка — BoardId, `VisibleBoardIds` (приватные проекты), исполнитель/unassigned, статус, вид статуса через `db.Statuses.Any(…)`, **окно канбана** `DoneWindowAt` (сравнение с `StatusChangedAt >= now - Boards.DoneColumnDays` — окно из доски каждой задачи), вид типа через `TaskTypes.Any(Kind)`, приоритет, родитель, FQL-условие (`TaskFilterTranslator`), текстовый поиск: `ILIKE` по Title/Description с экранированием `\ % _` + **сырой подзапрос** `SELECT "Id" FROM "TaskItems" WHERE "Code" ILIKE …` — ILIKE по `Code` через EF не собирается из-за value-converter `TaskCode`.
  - `CountAsync`: один GROUP BY по статусу с подтягиванием вида (`StatusType`) — счётчики по статусам и типам за один проход; фильтр статуса намеренно снят.
  - `GroupCountAsync` (виджеты): по пользовательскому полю — **в памяти** по одной колонке jsonb под фильтром, предел `MaxGroupRows = 20000`; пустое — отдельная группа.
  - `CountByMilestonesAsync` / `CountChildrenAsync`: один GROUP BY с join статусов (финальность — признак статуса) — не N+1.
  - `GetTreeAsync(boardId, rootId)`: **рекурсивный CTE** с путём из рангов — `(Rank || '/') COLLATE "C"`, сортировка по пути даёт обход «родитель, затем поддерево»; разделитель '/' меньше любой цифры base-62, поэтому дети `a0` встают между `a0` и `a0V`. Потом пачкой догружают сами задачи.
  - `GetMaxRankAsync` / `GetNeighborRankAsync` — ключи ранга для `TaskRanks`; `GetByCodeAsync` — живой код, потом алиас; `GetByStatusIdAsync`, `GetChildrenAsync`, `MatchingIdsAsync`, `CountByBoardIdsAsync` (один GROUP BY для счётчиков проектов), `StatusBelongsToBoardAsync`.
- **TaskFilterTranslator** (internal static): `TaskFilterNode` → `Expression<Func<TaskItem,bool>>` **выражениями, а не SQL** — EF параметризует значения и кладёт подзапросы (виды, связи) в тот же оператор. Значения идут через замыкание-коробку `Box<T>` (параметры, а не константы — иначе каждое значение дало бы новый план). Отрицание — C#-семантика null: «assignee != X» включает задачи без исполнителя. Узлы: And/Or/Not (склейка через `ReplaceParameter`), In по ссылкам (nullable-версии), IsEmpty, виды типов/статусов, Compare (priority/created/updated/startDate/due/SP/estimate), Text (ILIKE title/description + сырой подзапрос по коду), **Blocked** (входящий Blocks от незакрытой — два `Any`), **PullRequest** (`GitDevelopmentLinks.Any` по состоянию Open/Draft/Merged/нет), **CustomField** (`cf.*`): IsEmpty — `JsonExists` (пустое домен не хранит — пусто = ключа нет), Any — `flow_cf_any`, Contains — ILIKE через `flow_cf_text`, число/дата — сравнения через `flow_cf_number`/`flow_cf_date`; Id поля — параметр.
- **BoardMemberRepository**: `AccessRows` — потолок проекта, участие и **роли групп** одним запросом (подзапросные колонки `Direct` и `ViaGroups` с `AccessGrant(role, permissionSetId)` — этапы 4C/4E). `GetVisibleBoardIdsAsync` возвращает **null**, если приватных проектов в БД нет вовсе (фильтр не нужен — запросы идут как до этапа 4B).
- **TaskCommentRepository**: `GetByTaskIdAsync` — `AsNoTracking` (обычные списки); **`GetByTaskIdForUpdateAsync`** — с трекингом (правка/перенос комментариев: `TransferTo`, дубликаты). `CountByTaskIdsAsync` — GROUP BY.
- **TaskActivityRepository**: `GetByTaskIdAsync`, `GetByTaskIdsAsync(types)`; **`GetTaskIdsWithValueAsync(type, value)`** — кандидаты burndown (журнал `SprintChanged`/`StatusChanged` со значением = id спринта).
- **AttachmentRepository**: `GetUsageAsync` — счёт и сумма одним запросом (лимиты перед загрузкой); `FindDuplicateAsync` (защита 409); `GetByTaskIdForUpdateAsync` (Relocate при переносе).
- **UserRepository**: `SearchAsync` — ILIKE по username/имени/фамилии, только активные, `%`/`_` экранированы; `GetByUsernamesAsync` — деактивированных **не** фильтрует (упоминание ушедшего остаётся ссылкой); `CountByRoleAsync` — «последний Owner».
- **GitIntegrationJobRepository**: `ExistsAsync` (идемпотентность доставки), `GetDueIdsAsync` (Pending + `NextAttemptAt <= now`, по `ReceivedAt`), `GetFailedCountsAsync`, `PurgeProcessedAsync` — `ExecuteDeleteAsync` обработанных старше срока.
- **GitDevelopmentLinkRepository**: `FindAsync` (unique-четвёрка), `GetByBranchAsync`, `GetLatestPullRequestStatesAsync` — состояние последнего PR на пачку задач (значок в списке).
- Остальные — тонкие CRUD-обёртки: `TaskLinkRepository` (+ `CountBlockersAsync` двумя join'ами, `GetBlockedTargetsAsync`, `GetBlocksWithinBoardAsync` — стрелки роадмапа), `SprintRepository` (сортировка Active → Planned → Completed в памяти; `HasActiveAsync`), `MilestoneRepository` (свои + общие через `_sharedBoardIds.Contains`), `SavedFilterRepository`, `GroupRepository`, `PermissionSetRepository`, `BoardTemplateRepository`, `TaskTemplateRepository`, `TaskRecurrenceRepository` (`GetActiveIdsAsync`, `OccurrenceExistsAsync`), `TaskCodeAliasRepository` (`FindAsync`), `DashboardRepository`, `GitHostConnectionRepository`, `GitRepositoryCatalog`, `GitRepositoryBoardRepository`.

## Поиск

Слой `Search/` — «проекция, а не домен»: инвариантов у записей нет, `HalfVector` — деталь хранилища, поэтому сущности internal, а Flow.Domain про pgvector не знает. Все выключатели — в `SearchOptions` (секция `Search`): `Enabled` (нет ни эндпоинтов, ни очереди), `Embeddings:Enabled` (умный поиск), отдельные `Vision:Enabled`/`Rerank:Enabled` (средний гасит и те, и другие).

### Индексация

- **`SearchIndexQueue`** (`ISearchIndexQueue`): `Enqueue` только копит запись в scope'е (как репозитории — Add без своего SaveChanges); пишет её `UnitOfWork` одной транзакцией с правкой. Пишется **не через EF**, а `INSERT … ON CONFLICT (SourceType, SourceId, Operation) DO UPDATE`: `BoardId = COALESCE(EXCLUDED, существующий)`, `Priority = LEAST(…)` (живая правка поверх массовой не уезжает в конец), `AttemptCount = 0`, `LastError = NULL` — повтор не плодит строк и оживляет упавшее. При `Search:Enabled=false` — молчаливый no-op.
- **`SearchIndexingWorker`** (BackgroundService): стартует только при `Enabled && Indexing:Enabled`. На старте — `BackfillMissingVectorsAsync` (один раз: `ISearchIndexRepository.EnqueueMissingVectorsAsync` — источники с чанками без вектора; ошибка не мешает воркеру). Цикл: свой scope на проход (`SearchIndexingRunner.RunOnceAsync`); ошибка — лог и сон, не смерть воркера; **очередь не пуста — сразу следующий батч без сна**.
- **`SearchIndexingRunner.RunOnceAsync`**: одна транзакция на батч. `ClaimAsync` — `SELECT … WHERE "NextAttemptAt" <= @now AND "AttemptCount" < @maxAttempts ORDER BY "Priority", "EnqueuedAt" LIMIT @batchSize **FOR UPDATE SKIP LOCKED**` (несколько экземпляров Api не берут одну запись дважды; «пора» сравнивается **по часам приложения**, не `now()` базы — при отставании часов Docker VM свежие записи «проваливались»). На каждый источник — **savepoint** `item`: ошибка одного не откатывает батч. Успех — запись удаляется из очереди; ошибка — `FailAsync`: `AttemptCount++`, `NextAttemptAt` — backoff `5с · 2^(attempt-1)`, потолок 5 мин, `LastError` (цепочка inner-исключений через ` → `, обрезка 1000). После `MaxAttempts` запись **остаётся** и видна в `queueStuck`.
- **Текстовый upsert** (`UpsertChunksAsync`): существующие чанки фильтраются **по своей `ModelVersion`**; «устарели» — новых нет, или `Embedding IS NULL`, или `ContentHash` не совпал. В эмбеддер уходит только остаток **одним батчем**; перед этим — поиск готового вектора того же хеша и версии среди **других источников** (продублированные задачи, шаблонные комментарии — `EmbedAsync` строит словарь hash → embedding). Если `Embeddings:Enabled=false` — чанки пишутся без вектора (текст ищется FTS). Лишние чанки (источник стал короче) удаляются.
- **Визуальный upsert** (`UpsertVisualChunksAsync`): отдельные чанки со своей `vision.ModelVersion` (другое векторное пространство; `Content` — подпись кадра, вектор — по самим байтам). Тот же кадр (hash байт совпал) — только обновить флаги, модель не зовут (прогон дороже текстового на порядок). Картинки нет / половина выключена — старые чанки удаляются.
- **Удаление**: по источнику — все чанки **без фильтра по версии** (уйти должны текстовые и визуальные); удаление проекта (`Board`) — ещё и все чанки с его `BoardId` (сами задачи уже ушли каскадом БД).
- **`SearchSourceReader`**: источник → `SourceSnapshot(BoardId, IsClosed, SourceUpdatedAt, Chunks, Images)`. Типы: Task (название + описание + **текстовые пользовательские поля** «Имя поля: значение»), Comment (IsClosed=false — закрытость только у задач), Board (один короткий чанк), User (@username, ФИО, ссылки; BoardId=null), Attachment (имя файла **первой строкой** — шапка уходит только в вектор, FTS ищет по Content; плюс кадры), Development (PR/коммит; ветки — нет; закрытость от задачи). Чанковость — `TextChunker.Split(text, ChunkTokens, ChunkOverlap)`; шапка (`ChunkHeaderBuilder`, живёт в Flow.Application) приклеивается только к `EmbeddingInput`.
- **`Extraction/`**: снаружи один `ITextExtractor` — `CompositeTextExtractor` (выбор по формату, обрезка по `Indexing:MaxDocumentChars` минимум 1000, ошибки гасит в пустой текст — из-за одного битого файла очередь не встаёт). `PlainTextExtractor` (.txt/.md/.markdown/.log/.csv и `text/*`, BOM-детект); `PdfTextExtractor` (PdfPig, **`ContentOrderTextExtractor`** — порядок чтения, а не команд рисования; скан без слоя → пусто); `OpenXmlTextExtractor` (.docx — абзацы, .xlsx — строка листа = строка текста с разбором `SharedStringTable` (в ячейке индекс, не текст), .pptx — `Drawing.Text`; бинарные .doc/.xls не поддерживаются); `PdfPageImageExtractor` — страницы PDF без текста (сканы): самое крупное изображение страницы, JPEG отдаётся как есть (сигнатура `FF D8 FF`), остальное в PNG; растеризатор не тащат; `Seekable` — перематывание потока для PdfPig.
- **Эмбеддер** (`HttpEmbeddingGenerator`, `IEmbeddingGenerator`): сайдкар llama-server, OpenAI-совместимый `POST {endpoint}/embeddings`; **два HttpClient** — `embeddings-query` (таймаут из настроек) и `embeddings-indexing` (60 с), могут смотреть на разные машины; батчи по `BatchSize`. `IsAvailableAsync` — пинг «ping»; недоступность — деградация, не сбой. **`Qwen3Embeddings`** (чистые функции): `Reduce` — MRL-урезание до `Dimensions` + L2-перенормализация (урезать можно только вниз; нулевой вектор — ошибка); `WrapQuery` — `Instruct: {instruction}\nQuery: {query}` (асимметрия обязательна); `BuildModelVersion` = `{модель}:{размерность}:{8 символов SHA-256 дискриминатора}` — у текстовой половины дискриминатор — инструкция запроса. `Provider=Onnx` — `NotSupportedException` (точка выбора заложена, реализации нет).
- **Кэш векторов запроса** (`MemoryCachedQueryEmbeddings`, singleton): IMemoryCache, TTL 10 мин, ключ `search:q:{ModelVersion}:{normalizedQuery}` (после смены модели старые векторы несравнимы). Таймаут модели (`Embeddings:TimeoutSeconds`) — `TimeoutException` → поиск уйдёт в полнотекстовый режим; отмена пользователя отличается по токену.
- **Визуальная модель** (`HttpVisionEmbeddingGenerator`, `IVisionEmbeddingGenerator`): тот же llama-server в router-режиме (третья секция `models.ini` с `mmproj`), **не** vLLM (на Turing bf16 нет, fp16-веса 4.26 ГБ при 4 ГБ VRAM). Форма запроса — собственная: `{"model":…, "input":[{"prompt_string":"<маркер>","multimodal_data":[base64]}]}`; vLLM-форма (`messages`+`image_url`) llama-server на эмбеддингах не разбирает и молча эмбеддит текстовый остаток. Маркер медиа — из `GET /props?model=<имя>` (**в корне сервера**, `/v1/props` — 404), генерируется заново при каждом старте процесса модели; кэшируется, протухание (500 «Failed to tokenize prompt») ловится одной повторной попыткой со свежим маркером. `ModelVersion` включает **имя файла весов** (смена квантизации при том же имени модели должна запустить переиндексацию). Два клиента: query (`TimeoutSeconds`) и indexing (**120 с** — первая картинка после загрузки модели занимает ~31 с: сборка CUDA-графа).
- **Реранкер** (`HttpReranker`, `IReranker`): `POST /rerank` — контракт Jina/Cohere/llama.cpp; модель `Rerank:Model`. Оценка — `relevance_score`, запасной `score` (у части сборок); чужие индексы в ответе игнорируются молча; провал — исключение с логом (Application гасит и оставляет гибридный порядок).
- **`SearchIndexRepository`** (`ISearchIndexRepository`): статистика (`GetStatisticsAsync` — чанки только текущей `ModelVersion`); `EnqueueAllAsync` (POST /search/reindex) — по типу, **пачками по 1000** `INSERT … SELECT` на стороне БД с `NOT EXISTS` по очереди (условие остановки цикла) и `ON CONFLICT DO NOTHING`; перед циклом — `ResetFailedSql`: упавшим записям своих источников `AttemptCount=0`, `LastError=NULL`, `NextAttemptAt=now` (иначе NOT EXISTS отсёк бы их навсегда, и reindex после починки модели ничего бы не вернул в работу; отдельным UPDATE, а не в ON CONFLICT, иначе цикл с LIMIT крутился бы по обновлённым строкам вечно). `EnqueueMissingVectorsAsync` — то же для источников с `Embedding IS NULL`. `SourceQuery(type)` — константные SELECT'ы источников (Development — `Kind <> 0`, User — BoardId NULL).

### Выдача (`SearchQueryRepository`)

Один SQL, а не два параллельных запроса. Структура:

- `CommonFilter` — одинаков для всех половин: `ModelVersion = @model`, `SourceType = ANY(@types)`, проект, **видимые проекты** (`@visible` — фильтр внутри HNSW/GIN, иначе фильтр после слияния съел бы окно ANN), архив, `SourceUpdatedAt >= @since`.
- Векторная половина: CTE `vector_hits` — `row_number()` **поверх LIMIT** (окно по урезанной выборке; иначе Postgres отсортировал бы весь индекс); `Embedding <=> @query`, `Embedding IS NOT NULL`. Визуальная половина — то же по `@visionQuery` и `@visionModel`. Текстовая: `ts_rank_cd(Tsv, websearch_to_tsquery('russian', @text))`.
- **RRF**: `SUM(1.0 / (@rrfK + rank))` по половинам — складываются обратные ранги, косинус и ts_rank несравнимы. Если половин нет (строка только из фильтров) — отбор по фильтру с сортировкой по `SourceUpdatedAt DESC`.
- Свёртка в источники: `DISTINCT ON (SourceType, SourceId) … ORDER BY score DESC` — лучший чанк, он же в подсветку; `ts_headline` с `StartSel=<mark>`; заголовки/коды — `COALESCE` по LEFT JOIN'ам всех типов (комментарий → задача → ParentId); деактивированные люди отсекаются (`SourceType <> 4 OR u."Status" <> 2`); `count(*) OVER ()` — `Total` без второго запроса; `IsVisual` — лучший чанк из визуального пространства (реранкер его не видит).
- Транзакция с `SET LOCAL hnsw.ef_search = <clamped 1..1000>; SET LOCAL hnsw.iterative_scan = relaxed_order` — сессионные настройки pgvector; iterative_scan обязателен из-за фильтров (без него HNSW отдаёт N ближайших, и после WHERE почти ничего не остаётся).
- **`FindSimilarAsync`**: вектор — первый чанк самой задачи (инференса нет); `near` — HNSW по базе (не по проекту: дубль заводят в соседнем), `IsClosed = false`, сама задача исключена, `visibleBoardIds` **внутри** подзапроса; окно `limit * 5` с запасом на DISTINCT ON; `Score = 1 - distance` (косинус 0..1, не RRF).

## S3-хранилище

`Storage/S3FileStorage.cs` — `IFileStorage` поверх AWSSDK (`AmazonS3Client`, синглтон). Клиент намеренно не родной MinIO: замена хранилища обсуждается (docs/TZ_infra_data_split.md).

- Методы: `PutAsync` (`AutoCloseStream = false` — поток закрывает вызывающая сторона; `DisablePayloadSigning` включать **нельзя** — SDK требует для него HTTPS, а внутри compose всё по http), `OpenReadAsync` (404 → **null** с логом: строка в БД есть, файл пропал), `CopyAsync` (server-side CopyObject — байты не идут через хост; отсутствующий источник → false), `DeleteAsync` (S3 считает удаление несуществующего ключа успехом — повтор безопасен), **`DeleteByPrefixAsync`** — постраничный `ListObjectsV2` (≤1000 ключей за раз) + пакетный `DeleteObjects` по continuation-token; так удаление проекта сводится к префиксу `attachments/{boardId}/…`.
- Конфигурация клиента (в DI): `ServiceURL`, **`ForcePathStyle = true`** (адресация по поддомену бакета у MinIO не работает), `UseHttp = !UseSsl`, **`RequestChecksumCalculation = WHEN_REQUIRED`** и `ResponseChecksumValidation = WHEN_REQUIRED` (часть S3-совместимых хранилищ не понимает контрольные суммы AWS v4).
- `S3Options` — секция `S3`: `Endpoint` (в compose `http://s3:9000`), `AccessKey`, `SecretKey`, `Bucket` (default `flow`), `UseSsl`.
- Порядок операций с файлом задаёт Application (валидация → объект в S3 → транзакция; удаление — наоборот), хранилище — только транспорт.

## Git-провайдеры

`GitIntegration/GitProviderClient.cs` — `IGitProviderClient`, один класс на GitHub/GitLab/Gitea/Forgejo:

- **Корень API**: GitHub — `https://api.github.com/` или `{BaseUrl}/api/v3/` (Enterprise); GitLab — `{BaseUrl}/api/v4/`; Gitea/Forgejo — `{BaseUrl}/api/v1/` (протокол общий; тип вебхука — `gitea` или `forgejo`).
- **Авторизация** в заголовке каждого запроса (BaseAddress у HttpClient не задан — подключений много, у каждого свой): GitHub — `Bearer`, GitLab — `PRIVATE-TOKEN`, Gitea/Forgejo — `token`. Клиент `git` с таймаутом 20 с. Тело — `StringContent` с Content-Length (чанки простые прокси не любят).
- **GitHub App**: закрытый ключ (PEM) → JWT RS256 (`iss` = AppId, `iat` на минуту в прошлое — часы расходятся, `exp` +9 мин — GitHub принимает ≤10) → токен установки (`app/installations/{id}/access_tokens`), кэш `GitHubAppTokens` (singleton; ключ = Id подключения + AppId + InstallationId + 16 символов SHA-256 ключа — сменили ключ, старый токен не отдастся; запас 5 мин до истечения).
- **Ошибки**: 401 — «токен не принят» (для пути `app…` — «приложение не принято»); 403 — «не хватает прав»; 404 — «не найдено — или прав не хватает»; недоступность/таймаут — `GitProviderException`. **Rate-limit**: 429 всегда, 403 — если `X-RateLimit-Remaining = 0` или есть `Retry-After` (вторичный лимит GitHub) → `GitRateLimitException(reset)`; время сброса — Retry-After, иначе `X-RateLimit-Reset`/`RateLimit-Reset` (unix), иначе через минуту.
- Операции: проверка подключения (`user` / `app`), список репозиториев (GitHub не ищет по списку — фильтруем сами; GitHub App — `installation/repositories`), вебхуки (GitHub events `push, pull_request, create, delete`), история (`GetHistoryAsync`: PR `state=all` + коммиты ветки по умолчанию с `since`; Gitea — страница 50, у старого Gitea нет `since` — отсекают сами), создание ветки (GitHub: sha головы → `git/refs`; GitLab: `repository/branches?ref=`; Gitea: `old_branch_name`), создание PR (GitLab draft — префикс `Draft:` в заголовке, Gitea — `WIP:`; разбор через `GitPayloadParser`), комментарий к PR.
- **`GitWorker`** (BackgroundService, при `Scm:WorkerEnabled`): раз в `Scm:PollIntervalSeconds` берёт due-доставки (`GitDueIntegrationJobsQuery`) и разбирает каждую **в своём scope** (`GitIntegrationJobProcessCommand`); сбой — `GitIntegrationJobFailCommand` (backoff 5 с → 5 мин, после 8 попыток — Failed); раз в час — purge обработанных старше `Scm:DeliveryRetentionDays`. Обработал >0 — сразу следующий проход без сна.
- **Рабочие копии репозиториев** (`Repositories/GitRepositoryWorkspaceService.cs`, `IRepositoryWorkspaceService`): `SynchronizeAsync` — `git clone --depth 1 --single-branch --branch <default>` в staging-каталог, затем перемещение в `WorkspaceRoot/{repositoryId:N}/{commit}` (иммутабельные ревизии); git-процесс с `GIT_TERMINAL_PROMPT=0`, `GIT_CONFIG_NOSYSTEM/GLOBAL`, `GIT_LFS_SKIP_SMUDGE=1`, `-c protocol.file/ext.allow=never`, таймаут `Repositories:GitTimeoutSeconds` (180). `CreateAnalysisDirectoryAsync` — каталог анализа OpenCode: ключ контекста — SHA-256 от набора `id:commit`; чек-уты копируются в `.agent-analyses/{key}/repository-{id:N}` **с исключениями** (`.git`, `bin`, `obj`, `node_modules`, `.env*`, ключи `.pem/.key/.pfx…`, файлы `credentials/secrets/token/…`), симлинки и reparse-point'ы запрещены, готовый каталог валидируется повторным проходом; сборка через staging + атомарный `Directory.Move` (гонка двух запросов на один набор ревизий переживает). Опции — секция `Repositories`: `WorkspaceRoot` (`./repository-workspaces`), `AgentWorkspaceRoot` (`/workspaces` — путь в контейнере OpenCode).
- **`RepositorySyncRecoveryService`** (IHostedService): на старте хоста репозитории с `SyncState = Syncing` помечаются `FailSync("Предыдущая синхронизация была прервана…")` — прерванный процесс не оставляет вечно «синхронизирующимся».

## Recurrence-воркер

`Recurrence/RecurrenceWorker.cs` (BackgroundService, при `Recurrence:Enabled`): раз в `Recurrence:IntervalMinutes` (мин 1) — `RecurrenceActiveIdsQuery` в одном scope, затем **на каждое правило свой scope** (`RecurrenceGenerateCommand(id, today)`; сорвавшееся правило не оставляет грязный трекер следующему). Ошибка правила — лог + `RecurrenceRecordErrorCommand` (текст в `TaskRecurrence.LastError`), повтор на следующем проходе. Дубли при двух экземплярах хоста отсекает PK вхождения `(RecurrenceId, OccursOn)` — второй получит 23505 и пропустит правило. «Сегодня» берётся из `RecurrenceOptions.Today(DateTime.UtcNow)` (часовой пояс — в опциях).

## OpenCode

Проверено 15.12.2026 по [адаптеру](../../src/Flow.Infrastructure/OpenCode/OpenCodeClient.cs), [каталогу](../../src/Flow.Infrastructure/OpenCode/OpenCodeModelCatalog.cs) и [настройкам провайдеров](../../src/Flow.Infrastructure/OpenCode/OpenCodeOptions.cs).

- Миграция [AddBoardAgentProfile](../../src/Flow.Infrastructure/Migrations/20261215200823_AddBoardAgentProfile.cs) добавляет в `Boards` два необязательных поля. `AgentModel` хранит `provider/id` (до 256 символов), `AgentVariant` хранит уровень (до 64). Существующие проекты продолжают использовать серверные значения своего режима.
- `IAgentModelCatalog` читает `GET api/model` с фильтром `types=chat` и рабочим каталогом OpenCode. Доступны включённые модели со статусом active, beta или alpha у провайдеров из настроек Flow. При сбое или таймауте до 5 секунд возвращаются серверные значения без уровней и `isFallback=true`. Размер ответа ограничен 4 МиБ. Конфигурация доступа в DTO не попадает.
- В `POST api/session` передаются `providerID`, `id` и, при выборе уровня, `variant`. До `prompt` клиент проверяет совпадение модели и уровня, агента `plan` и единственного правила запрета всех инструментов. Чтение файлов агенту не разрешено. Для анализа кода Flow сам формирует фрагменты из снимка. После `wait` клиент читает текст последнего ответа. При отмене или таймауте пытается выполнить `interrupt`.
- Локальный провайдер по умолчанию - `lmstudio`. Другой задаётся через `CustomLocalProvider`. Для подписки нужны отдельный `SubscriptionProviderId` и `SubscriptionModelId`. Подробности и границы передачи данных приведены в [инструкции OpenCode](../OpenCode_setup.md).

## DI

`AddFlowInfrastructure(configuration)` (`DependencyInjection/FlowInfrastructureServiceCollectionExtensions.cs`) — точка подключения слоя в `Flow.Api/Program.cs`:

1. Строка `ConnectionStrings:Postgres` (иначе `InvalidOperationException`); `NpgsqlDataSourceBuilder` + **`UseVector()`** (ADO-уровень) → singleton `NpgsqlDataSource`; `AddDbContext<FlowDbContext>(o => o.UseNpgsql(dataSource, o => o.UseVector()))` (EF-уровень) — маппинг halfvec регистрируется на **двух** уровнях.
2. Все EF-репозитории — **scoped** (список из ~25 пар интерфейс→реализация, см. «Репозитории»), `IUnitOfWork → UnitOfWork` scoped.
3. Git: `GitOptions` (секция `Scm`) singleton; `AddHttpClient("git", timeout 20с)`; `GitHubAppTokens` singleton; `IGitProviderClient` scoped; `GitWorker` — только при `Scm:WorkerEnabled`.
4. Recurrence: `RecurrenceOptions` singleton; `RecurrenceWorker` — при `Recurrence:Enabled`.
5. `RepositoryWorkspaceOptions` (секция `Repositories`) + singleton `IRepositoryWorkspaceService` (сервис stateless, живёт singleton'ом).
6. OpenCode использует `Configure<OpenCodeOptions>`, singleton `IAgentModels` и `IAgentModelCatalog`, HTTP-клиент `flow-opencode` с отключёнными перенаправлениями и cookies и scoped `IFlowAgentClient`.
7. Вложения: `AttachmentOptions` + `S3Options` (секции `Attachments`/`S3`) + singleton `IAmazonS3` (ForcePathStyle, WHEN_REQUIRED) + scoped `IFileStorage → S3FileStorage`.
8. В конце — `AddFlowSearch(configuration)`.

`AddFlowSearch(configuration)` (`FlowSearchServiceCollectionExtensions.cs`) — **идемпотентна** (выход, если `SearchOptions` уже зарегистрирован; вызывается и из `AddFlowInfrastructure`, и повторно из `Program.cs` — очередь нужна хендлерам Application всегда, а тесты поднимают инфраструктуру без Program.cs):

- `SearchOptions` (секция `Search`) — `Configure` + singleton values (перечитывать не нужно: смена модели требует переиндексации).
- `SearchIndexQueue` scoped; `ISearchIndexQueue` — **тот же инстанс** (форвард-резолв); `ISearchIndexRepository`, `ISearchQueryRepository` scoped.
- `AddMemoryCache` + singleton `IQueryEmbeddingCache` (кэш векторов запросов).
- Извлечение: форматные экстракторы — **своими типами** (иначе композит попал бы в собственный список и вызвал сам себя); `ITextExtractor` → `CompositeTextExtractor([plain, pdf, openXml])` singleton; `PdfPageImageExtractor` singleton; `SearchSourceReader` и `SearchIndexingRunner` scoped.
- Эмбеддер: `Provider=Onnx` → `NotSupportedException`; иначе два HttpClient (`embeddings-query` — `TimeoutSeconds`, `embeddings-indexing` — 60 с; `IndexingEndpoint` по умолчанию = `QueryEndpoint`) и `TryAddSingleton<IEmbeddingGenerator, HttpEmbeddingGenerator>` (TryAdd — тесты подменяют фейком).
- Vision: два HttpClient (`flow-embeddings-vl` — `TimeoutSeconds`; `flow-embeddings-vl-indexing` — **120 с**) + `TryAddSingleton<IVisionEmbeddingGenerator>`; клиент регистрируется всегда, включает половина флаг `Vision:Enabled` + адрес.
- Реранкер: HttpClient `flow-reranker` всегда + `TryAddSingleton<IReranker, HttpReranker>`; включает `Rerank:Enabled` + кнопка «Точнее».
- `SearchIndexingWorker` — только при `Search:Enabled && Search:Indexing:Enabled`.
- `Normalize(endpoint)` — хвостовой слэш обязателен, иначе относительный `"embeddings"` съест последний сегмент пути; `ApiKey` (если задан) — Bearer-заголовок.

## Быстрая карта файлов

| Папка/файл | Роль |
|---|---|
| `Persistence/FlowDbContext.cs` | DbContext ядра (схема `public`), internal search-DbSet'ы |
| `Persistence/UnitOfWork.cs` | Коммит: Touch UpdatedAt/StatusChangedAt, транзакция с очередью, 23505 → RankConflict |
| `Persistence/FlowDatabase.cs` | Migrate + ReloadTypesAsync (pgvector) |
| `Persistence/CustomFieldSql.cs` | DbFunction `flow_cf_*` + тела для миграции |
| `Persistence/Configurations/*.cs` | 26 конфигураций: таблицы, FK, индексы, owned/jsonb |
| `Persistence/Repositories/*.cs` | EF-репозитории + `TaskFilterTranslator` (FQL → выражения) |
| `Migrations/*.cs` | 41 миграция ядра (+ сырой SQL: HNSW, GIN, pg_trgm, функции, CTE-бэкфиллы) |
| `Search/SearchIndexQueue.cs` | Outbox индексации: accumulate + raw INSERT ON CONFLICT |
| `Search/SearchIndexingWorker.cs` / `SearchIndexingRunner.cs` | Фоновый цикл / один проход: SKIP LOCKED, savepoint, backoff |
| `Search/SearchSourceReader.cs` | Источник → чанки (текст + шапка для эмбеддера + кадры) |
| `Search/SearchIndexRepository.cs` | Статистика, reindex пачками, оживление упавших записей |
| `Search/SearchQueryRepository.cs` | Гибридная выдача одним SQL (HNSW+GIN CTE, RRF, DISTINCT ON) |
| `Search/Qwen3Embeddings.cs` | MRL-урезание, нормализация, `Instruct:`-обёртка, ModelVersion |
| `Search/HttpEmbeddingGenerator.cs` / `HttpVisionEmbeddingGenerator.cs` / `HttpReranker.cs` | HTTP-клиенты к llama-server / визуальной модели / реранкеру |
| `Search/MemoryCachedQueryEmbeddings.cs` | Кэш векторов запросов (TTL 10 мин) |
| `Search/Extraction/*.cs` | Извлечение текста: plain/PDF(PdfPig)/OpenXml + страницы сканов |
| `Storage/S3FileStorage.cs` | `IFileStorage` поверх MinIO (DeleteByPrefix — постранично) |
| `GitIntegration/GitProviderClient.cs` | API GitHub/GitLab/Gitea/Forgejo + rate-limit |
| `GitIntegration/GitHubApp.cs` | JWT RS256 приложения + кэш токенов установок |
| `GitIntegration/GitWorker.cs` | Разбор доставок вебхуков + purge |
| `Repositories/GitRepositoryWorkspaceService.cs` | git clone в иммутабельные ревизии + каталоги анализа |
| `Repositories/RepositorySyncRecoveryService.cs` | FailSync прерванных на старте хоста |
| `Recurrence/RecurrenceWorker.cs` | Генератор копий повторяющихся задач |
| `OpenCode/OpenCodeClient.cs` и `OpenCode/OpenCodeModelCatalog.cs` | `IFlowAgentClient` и `IAgentModelCatalog`, создание сессии и выбор модели |
| `DependencyInjection/*.cs` | `AddFlowInfrastructure` + `AddFlowSearch` |

## Сводка

Слой — единственная точка касания приложения с Postgres, S3 и внешними HTTP-API. Ключевые инварианты, которые держит именно Infrastructure:

1. **Один коммит на правку** — `IUnitOfWork.SaveChangesAsync`: правка домена и запись в очередь индексации уходят одной транзакцией; `UpdatedAt`/`StatusChangedAt` проставляет он же (доменные методы о них не знают); unique `(BoardId, Rank)` превращает гонку рангов в `RankConflictException` с ретраем на стороне Application.
2. **Порядок удаления задаёт БД, а не каскады**: Restrict-FK (`StatusId`, `TypeId`, люди) означают, что `BoardRepository.RemoveAsync` обязан сначала пометить задачи удалёнными, а хендлеры поддерево/вложения убирают сами (журнал, очередь, S3).
3. **Поиск — проекция с явными границами**: очередь как outbox (raw SQL, идемпотентна), воркер с SKIP LOCKED и backoff, чанки изолированы по `ModelVersion`, видимость приватных проектов — **внутри** HNSW/GIN-подзапросов, а не после слияния.
4. **Все «не-EF» возможности Postgres — сырым SQL миграций**: HNSW (`halfvec_cosine_ops`, m=16, ef=64), GIN по generated `Tsv`, pg_trgm, `flow_cf_*`, `FOR UPDATE SKIP LOCKED` в рантайме, `SET LOCAL hnsw.*` в выдаче.
5. **Деградация вместо отказа**: недоступная модель эмбеддинга/реранкера/хостинга — лог и упрощённое поведение (полный текст, гибридный порядок, `GitRateLimitException` с временем сброса), а не 500.

## Пробелы (что не покрыто чтением кода)

- `TextChunker.Split` и `ChunkHeaderBuilder` живут в `Flow.Application/Features/Search` — в Infrastructure только вызываются; их внутренности (алгоритм чанкования, формат шапок) на этой странице не описаны.
- `SearchOptions`/`GitOptions`/`RecurrenceOptions`/`AttachmentOptions` — классы настроек в Application; конкретные дефолты полей (кроме прочитанных в коде: HNSW m/ef, batch 1000, backoff 5с→5мин, vision-indexing 120с, OpenCode 1800с) не перечислялись.
- `DataProtectionGitSecretProtector`, `ApiExceptionFilter`, контроллеры и `InProcessFlowApi` — Flow.Api; шифрование секретов Git-подключений в Infrastructure не читалось (в конфигурациях зафиксировано только поле `SecretProtected`).
- Тела миграций прочитаны выборочно (крупные и с переписанным Up — полностью); описания средних `Add*`-миграций даны по именам колонок/таблиц из них же и по именам в сводке, без построчного разбора каждого `CreateIndex`.
- `Flow.Auth` (AuthDbContext, схема `auth`) — за пределами этого слоя; приведены только имена его 4 миграций и факт design-time фабрики.
- Поведение `GitRepositoryWorkspaceService` за пределами прочитанного (хвост `RunGitAsync` — разбор stderr/кода возврата) не описан детально.
