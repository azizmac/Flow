# Flow.Application — слой фич и бизнес-логики

Проект: H:\Flow (C#/.NET 10, трекер задач). Слой: `src/Flow.Application`. Зависимости: `Flow.Domain` (сущности и инварианты), `Flow.Shared` (DTO-контракты), `Flow.Auth.Contracts` (`IAccountService`). Реализация репозиториев, EF Core, S3, эмбеддингов — в `Flow.Infrastructure`; транспорт (MVC-контроллеры, MCP-сервер) — в `Flow.Api`.

## Назначение слоя

- Слой организует бизнес-логику как набор фич поверх MediatR: каждая команда/запрос — публичный `sealed record` в `Features/<Entity>/{Commands,Queries}/<Name>/`, хендлер `IRequestHandler<,>` может быть `internal` — MediatR находит его рефлексией независимо от модификатора доступа (`DependencyInjection/FlowApplicationServiceCollectionExtensions.cs`).
- Хендлеры — единственное место, где соединяются: доменные инварианты (`Flow.Domain`), права (`Security/*`), журнал `TaskActivity`, очередь поискового индекса (`ISearchIndexQueue`), файлы (`IFileStorage`), учётные записи (`IAccountService` из Flow.Auth) и коммит (`IUnitOfWork.SaveChangesAsync`).
- Чего слой **не знает**: EF Core и SQL (только интерфейсы репозиториев из `Abstractions/`), HTTP и контроллеров (актор приходит как `Guid ActorId` в контракте запроса; `IActorAccessor` реализует Flow.Api), cookie/Identity (это Flow.Auth). Типов из Infrastructure в Application нет.
- Ошибки: доменные — `ArgumentException` / `InvalidOperationException` (не Result-типы, не свой DomainException); права — собственные исключения из `Exceptions/`. Маппинг в HTTP-коды делает Flow.Api (`Auth/ApiExceptionFilter`).
- Счётчики и ответы для чтения собирают общие сервисы (`TaskResponses`, `TaskLinkResponses`, `MilestoneProgressCalculator`) — один GROUP BY на все задачи, а не N+1.

## Карта фич

Папок в `Features/` (18): About, Agents, Attachments, Boards, Bootstrap, CustomFields, Dashboards, Filters, GitIntegration, Groups, Milestones, PermissionSets, Search, Sprints, Tasks, TaskTemplates, Templates, Users. (Agents нет в AGENTS.md — фактическая папка кода; содержит `AgentTestAskCommand` и `TaskRequirementsReviewCommand` поверх `IFlowAgentClient` и `IRepositoryWorkspaceService`.)

Общие для всех изменяющих команд, если не сказано иное: `ActorResolver.ResolveAsync` (401 при отсутствии профиля/деактивации), проверка прав, журнал `TaskActivity` у задачи, `ISearchIndexQueue.Enqueue` рядом с правкой, `IUnitOfWork.SaveChangesAsync` как единственный коммит.

| Папка | Команды/Запросы (кратко) | Право | Побочные эффекты |
|---|---|---|---|
| `About` | `AboutQuery` | без ActorId, любой роли | нет записи; читает `AssemblyInformationalVersion` входной сборки, флаги `SearchOptions`/`AttachmentOptions`, время старта процесса |
| `Agents` | `AgentTestAskCommand`, `TaskRequirementsReviewCommand` | `AgentTestAsk`: видимость хотя бы одного привязанного проекта (иначе `ArgumentException` «Репозиторий не найден» — утечкой existence не делимся); `TaskRequirementsReview`: `EnsureCanEditTask` (с TaskId) либо `EnsureCanCreateTask` | записи в БД нет; зовёт `IFlowAgentClient.AskAsync` по каталогу workspace (`IRepositoryWorkspaceService.GetAgentDirectory`), требует репозиторий в состоянии Ready/Failed |
| `Attachments` | `AttachmentUploadCommand`, `AttachmentDeleteCommand`; `AttachmentListQuery`, `AttachmentContentQuery`, `AttachmentMetaQuery` | Upload: `EnsureCanAttach`; Delete: `EnsureCanDeleteAttachment` (автор+Attach либо `DeleteAnyAttachment`); чтение — видимость задачи | Upload: валидация → объект в S3 → транзакция (строка + журнал) → `Enqueue(Attachment, Upsert)`; Delete: сначала транзакция, потом S3 best-effort; `Enqueue(Attachment, Delete)` |
| `Boards` | Create/Rename/Delete, MemberSet/MemberRemove, VisibilitySet, DefaultRoleSet, DoneColumnDaysSet, StatusCreate/Update/Delete/Reorder, TaskTypeCreate/TaskTypeUpdate, ScreenSet/ScreenReset, WorkflowGet/Set/ResetType, TaskTransitions; BoardList/Get/Members/MyAccess | Create: глобальный Admin+ (`EnsureCanCreateBoard`); Rename: `RenameProject`; Delete: глобальный Admin+ **и** `DeleteProject`; статусы/типы/экраны/workflow/done-columns: `ManageConfig`; участники/visibility/defaultRole: `ManageMembers` | BoardCreate: `Enqueue(Board, Upsert)` (+ `Enqueue(Task, Upsert)` задачам образца шаблона); BoardRename: `Enqueue(Board, Upsert)`; BoardDelete: одна запись `Enqueue(Board, Delete)` — чанки задач и комментариев убирает воркер по BoardId; StatusDelete/StatusUpdate(смена IsFinal): `Enqueue(Task, Upsert)` затронутым задачам; удаление доски — репозиторий сначала помечает задачи Deleted (FK Restrict) |
| `Bootstrap` | `SeedBootstrapUserCommand` | нет (сидер хоста) | `User.CreateWithId` + `ChangeRole(Owner)` + `MarkActive`; профиль уже есть — no-op (`false`) |
| `CustomFields` | CustomFieldCreate/Update/Reorder; `TaskSetCustomFieldsCommand` | Create/Update/Reorder: `ManageConfig`, ответ `BoardResponse`; значения задачи: `EnsureCanEditTask` | значения — только через `TaskCustomFields.ApplyAsync` (см. «Скрещенные правила»); изменился Text/LongText → `Enqueue(Task, Upsert)` |
| `Dashboards` | DashboardList/Get/Default/Create/Update/Delete, WidgetAdd/WidgetUpdate/WidgetRemove, `WidgetDataQuery` | правка — `EnsureCanEditDashboard` (автор); удаление — `EnsureCanDeleteDashboard` (автор; общий — ещё Admin+) | `WidgetDataQuery` считает данные правами **смотрящего**; ошибка виджета — поле `error` в 200, не исключение |
| `Filters` | SavedFilterList/Get/Create/Update/Delete/Star | List/Get — свои + общие (чужой личный — 404); Create/Update — `EnsureCanEditSavedFilter` (автор); Delete — `EnsureCanDeleteSavedFilter` | при Create/Update FQL-запрос проверяется биндингом (`ValidateAsync`) — сохранённый запрос обязан разбираться |
| `GitIntegration` | подключения (List/Create/Update/Delete/Check, AvailableRepositories, RepositoryAdd/Disable), JobsQuery, JobRetry, Backfill; `GitBindCommand`, `TaskDevelopmentQuery`; `TaskGitBranchCreateCommand`, `TaskGitPullRequestCreateCommand`; `SynchronizeGitRepositoryCommand`; вебхуки: `GitWebhookReceiveCommand`, `GitDueIntegrationJobsQuery`, `GitIntegrationJobProcess/Fail/PurgeCommand` | подключения и репозитории: `EnsureCanManageIntegrations` (глобальный Admin+); привязка/синхронизация: `EnsureCanManageGit`; ветка/PR: `EnsureCanWriteGit`; `TaskDevelopmentQuery` — видимость проекта; вебхук- и воркерные команды — без ActorId (для контроллера и Infrastructure-воркера) | Receive: HMAC-подпись по сырому телу до разбора, повтор доставки → `Duplicate` без обработки, событие нормализуется и пишется в `GitIntegrationJob`; Backfill: `EnqueueBackfillAsync` — уже стоящее не дублируется; разбор: новые/изменённые связи → `GitSearch.Upsert` (приоритет 0, дозагрузка — 1), `GitAutomation` — автопереходы через `TransitionGuard`, комментарий бота → `Enqueue(Comment, Upsert)`, статусная правка → `Enqueue(Task, Upsert)` |
| `Groups` | GroupList/Create/Update/Delete, GroupMemberSet, BoardGroupSet/Remove; `TaskSetTeamCommand` | группы и состав: `EnsureCanManageGroups` (глобальный Admin+); роль группы в проекте: `EnsureCanManageMembers` (+ выдаваемая не выше своей); команда задачи: `EnsureCanEditTask` | TaskSetTeam: журнал `TeamChanged`; снять флаг «команда» у группы — старые задачи не трогает, новой такой группе назначить нельзя |
| `Milestones` | MilestoneList/Get/Create/Update/Delete/Share; `TaskSetMilestoneCommand` | CRUD/Share: `EnsureCanManageMilestones` (Share — право и во владельце, и в каждом добавляемом проекте); поле задачи: `EnsureCanEditTask` | Share: задачи из убранных проектов выходят с журналом; прогресс — `MilestoneProgressCalculator` (прогноз по закрытым за 14 дней); удаление — снимает веху с задач с журналом |
| `PermissionSets` | PermissionSetList/Create/Update/Delete | правит только Owner (`EnsureCanManagePermissionSets`); список читают все | встроенные наборы ролей не правятся и не удаляются |
| `Search` | `SearchQuery`, `SimilarTasksQuery`, `SearchStatusQuery`, `ReindexCommand` | Search/Similar — любое право + фильтр по `VisibleBoardIdsAsync`; Status: `EnsureCanViewSearchDiagnostics` (Admin+); Reindex: `EnsureCanReindex` (Owner) | Reindex: массовая постановка в `ISearchIndexQueue` и сброс `AttemptCount/LastError/NextAttemptAt` упавшим записям своих источников |
| `Sprints` | SprintCreate/Update/Start/Complete/Delete, `TaskSetSprintCommand`; SprintList, Backlog, `SprintReportQuery` | CRUD спринтов: `EnsureCanManageSprints` (Developer+); перенос задачи: `EnsureCanEditTask`; чтение — любая роль проекта | Start: только из Planned, снимок `SprintCommitments`; Complete: незакрытые — `CarriedOver` (другой незавершённый спринт или бэклог); перенос — `TaskSprints.MoveAsync`, журнал `SprintChanged`, индекс **не** трогается |
| `Tasks` | Create/Update/Delete/Assign/Rank/SetParent/SetSchedule/SetDueDate/SetEstimate, Checklist{Add,Update,Delete,Reorder}, Comment{Add,Edit,Delete}, Link{Create,Delete}; Restructure: Merge/Split/MovePreview/Move/GetByCode; Recurrence: Get/Set/Delete/Preview + воркерные `RecurrenceActiveIdsQuery`/`RecurrenceGenerateCommand`/`RecurrenceRecordErrorCommand`; запросы: List/Search/Get/Board/Calendar/Tree/Checklist/LinkList/CommentList/ActivityList/BoardBlockLinks | Create: `EnsureCanCreateTask`; правки (Update/Delete/Rank/Checklist/Link/Schedule/Estimate/DueDate/Parent/Recurrence/Restructure): `EnsureCanEditTask`, Split/Move в целевой — ещё `EnsureCanCreateTask`; Comment add: `EnsureCanComment`; edit/delete: `EnsureCanEdit/DeleteComment`; Delete — право на каждой задаче поддерева | см. «Скрещенные правила»: журнал, `Enqueue(Task/Comment/Attachment/Development, Upsert/Delete)`, retry рангов, S3 после коммита |
| `TaskTemplates` | TaskTemplateList/Create/Update/Delete, `TaskTemplateFromTaskCommand` | `EnsureCanManageTaskTemplates` (Developer+); список — все, кто видит проект | создание задачи по шаблону (`TaskCreateCommand.TemplateId`) добавляет чек-лист и подзадачи той же транзакцией и вызывает `MarkUsed` |
| `Templates` | BoardTemplateList/Save/Delete; `BoardCreateCommand(…, TemplateId)`; `BoardApplyConfigPreviewQuery`/`BoardApplyConfigCommand` | Save/Delete шаблона: глобальный Admin+; Apply: `EnsureCanManageConfig` **в каждой** цели до первой правки | Apply: каждая цель — своя транзакция (`IUnitOfWork.InTransactionAsync`), отказ — `DiscardChanges()` + строка результата; служебный перенос задач лишних статусов → `Enqueue(Task, Upsert)`; переименование статусов в два шага (`ParkStatusNames` — обмен имён циклом, одним UPDATE unique `(BoardId, Name)` не сохраняется) |
| `Users` | Create/UpdateProfile/ChangeUsername/ChangeEmail/ChangePassword/ChangeRole/Activate/Deactivate, SetLink/RemoveLink, SetAvatar/RemoveAvatar, UpdatePreferences; UserList/Get/GetByUsername/GetMe/Search/Avatar/GetPreferences | Create: `EnsureCanCreateUser` (Admin+, не выше своей; Admin не выдаёт Admin/Owner); профиль/ссылки/аватар: `EnsureCanEditProfile` (свой или Admin+); username/email/пароль: `EnsureCanEditCredentials` (свой или Owner); activate/deactivate: только Owner; роль: `EnsureCanChangeRole`; preferences — только свои (UserId в контракте нет) | UserCreate: сначала `IAccountService.CreateAsync` (Flow.Auth), при успехе — профиль; Deactivate: `DisableAsync` до смены статуса, `Enqueue(User, Delete)`; Create/Activate/ChangeUsername/UpdateProfile: `Enqueue(User, Upsert)`; «последний Owner» — проверка в хендлере через `CountByRoleAsync` |

## Конвейер обработки запроса

Канонический порядок в хендлере (одинаков во всех change-командах, пример — `TaskUpdateCommandHandler`):

1. **Контроллер** (Flow.Api) берёт `Guid ActorId` из `IActorAccessor.Require()` — claim `sub` Bearer-токена; нет sub → `UnauthorizedActorException` → 401. ActorId кладётся в контракт запроса.
2. `ActorResolver.ResolveAsync(actorId)`: профиль не найден или `!IsActive` → `UnauthorizedActorException` → **401** (учётка в Auth может пережить профиль или токен — пока не истёк access token).
3. Сущность грузится по Id; нет — возврат `null` / `TaskUpdateResult.NotFound()` (не исключение).
4. `IProjectAccess.GetAsync(actor, boardId)` → `ProjectAccessInfo`. `Role = null` (скрытый или отсутствующий проект) → первая же `Ensure*` бросает `ProjectNotFoundException` → **404**.
5. `IPermissionService.Ensure*` → `ForbiddenException` → **403** с `{ message }` (текст — для пользователя, по-русски).
6. Бизнес-инварианты: `ArgumentException` / `InvalidOperationException` → **400**. Инварианты сущности (`Board.CreateTask`, `task.ChangeType`, `task.SetSprint`) живут в Domain и попадают сюда же. Инварианты «между людьми» (последний Owner) — в хендлере через репозиторий.
7. Коммит — `IUnitOfWork.SaveChangesAsync` (единственный способ). Команды с рангом — через `TaskRanks.SaveAsync` (retry при конфликте). Workflow-проверка (`TransitionGuard`) — **до любых правок**, чтобы отказ не оставлял полдела.

Маппинг исключений:

| Исключение (Flow.Application/Exceptions) | HTTP | Смысл |
|---|---|---|
| `UnauthorizedActorException(message)` | 401 | нет sub / нет профиля / деактивирован |
| `ForbiddenException(message)` | 403 | actor есть, прав не хватает; `message` показывается человеку |
| `ProjectNotFoundException()` («Не найдено.») | 404 | проект скрыт (приватный, actor не участник) — **не 403**: ссылка с кодом задачи из приватного проекта не должна подтверждать его существование |
| `RankConflictException(inner)` | — | не уходит наружу: ловит `TaskRanks`, пересчитывает ранг по свежим соседям, до 3 попыток; бросает Infrastructure из `IUnitOfWork` при 23505 по unique `(BoardId, Rank)` |
| `InvalidOperationException` | 400 | бизнес-отказ |
| `ArgumentException` | 400 | невалидные данные |
| `FqlException(message, position, length)` | 400 | `{ message, position, length }`; Place/Length подчёркивает клиент |

## Права

### Матрица ProjectRoles.PermissionsOf (`Security/ProjectRoles.cs`)

Таблица `Defaults` — чистые функции, без репозиториев:

| Роль проекта (`RoleNames`: русское имя) | Права `ProjectPermission` |
|---|---|
| Viewer («Читатель») | ViewProject |
| Member («Участник») | ViewProject, CreateTask, EditOwnTask, Comment, Attach |
| Developer («Разработчик») | + EditAnyTask, AssignAnyone, ManageSprints, ManageMilestones, ManageTaskTemplates, WriteGit |
| Admin («Администратор») | все значения enum (в т.ч. ManageConfig, ManageMembers, ManageGit, RenameProject, DeleteProject, DeleteAnyComment, DeleteAnyAttachment) |

Запретов (deny) нет намеренно: «с ними и группами получаются матрицы, которые никто не предскажет».

### Effective — роль в проекте

`ProjectRoles.Effective(globalRole, visibility, defaultRole, memberRole)`:

- производная роль: `UserRole.ToProjectRole()` (Reader→Viewer, Member→Member, Developer→Developer, Admin/Owner→Admin);
- глобальные Admin/Owner → всегда `ProjectRole.Admin`, **в том числе в приватном** (администраторы везде);
- `BoardVisibility.Private` → роль только у участника (`memberRole`), иначе `null` — проект не виден;
- открытый проект: производная режется потолком `Board.DefaultRole` (`ceiling < derived`), затем максимум с прямой ролью участника;
- без участников и потолка роль равна глобальной — поведение прежнее.

### Resolve — права с наборами (этап 4E)

`ProjectRoles.Resolve(globalRole, data, sets)` → `ProjectAccessInfo(BoardId, Role?, Permissions)`:

- роль — как Effective (максимум источников); `globalRole.ToProjectRole() == Admin` → права Admin;
- иначе права — **объединение**: `ViewProject` всегда; в открытом проекте — права производной роли под потолком `DefaultRole`; затем права каждого участия из `data.Grants` (прямой `BoardMember` + через `BoardGroup`): у участия с `PermissionSetId` — `set.Permissions`, иначе — `PermissionsOf(grant.Role)`;
- `BoardAccessData.MemberRole` — уже максимум ролей всех Grants; `AccessGrant(Role, PermissionSetId?)`;
- свой набор в открытом проекте не отнимает то, что даёт роль — урезать могут только потолок проекта или приватность;
- `Role = null` → пустое множество; `ProjectAccessInfo.CanView => Role is not null`, `Has(permission)` — проверка для хендлеров.

### IProjectAccess (`Security/ProjectAccess.cs`)

- `GetAsync(actor, boardId)` — один лёгкий запрос (`IBoardMemberRepository.GetAccessDataAsync`); **без кэша намеренно**: снятие участника должно действовать сразу, а scope не всегда равен запросу (корневой провайдер в тестах, IMediator на весь circuit Blazor). Проекта нет — считается открытым без ограничений, хендлер сам ответит 404 по своей загрузке.
- `VisibleBoardIdsAsync(actor)`: `null` — actor видит все (глобальный Admin+), фильтр не нужен; иначе список Id видимых проектов для `TaskListFilter.VisibleBoardIds` и `SearchCriteria.VisibleBoardIds` (и страница, и счётчики считаются только по ним).
- `SetsAsync` — свои наборы участий грузятся отдельным запросом и только когда на них ссылаются (обычно нет).

### Глобальные проверки PermissionService

- Admin+: `EnsureCanCreateBoard`, `EnsureCanManageUsers`, `EnsureCanManageGroups`, `EnsureCanManageIntegrations`, `EnsureCanViewSearchDiagnostics`.
- Только Owner: `EnsureCanManagePermissionSets`, `EnsureCanDeactivate` (и активация тоже — один метод), `EnsureCanReindex`.
- `EnsureCanCreateUser(actor, role)`: Admin+; роль ≤ своей; Admin не назначает Admin/Owner (только Owner).
- `EnsureCanChangeRole`: Admin+; новая роль ≤ своей; себя повысить нельзя; Admin не трогает цели Admin/Owner и не назначает Admin/Owner.
- `EnsureCanEditProfile` — свой или Admin+; `EnsureCanEditCredentials` — свой или Owner.
- `EnsureCanDeleteBoard(actor, access)` — **оба уровня**: глобальный Admin+ и `DeleteProject` в проекте.

### Правила внутри проекта

- `EnsureCanEditTask`: `EditAnyTask` — любую задачу; иначе `EditOwnTask` и «своя» — `CreatedById == actor.Id || AssigneeId == actor.Id` (`IsOwn`).
- `EnsureCanAssign`: `AssignAnyone` — любого; иначе только свою задачу, и только назначить/снять **себя** (`assignsSelf`/`unassignsSelf`); Member не переназначает других.
- `EnsureCanComment` — право `Comment` (Viewer только читает); `EnsureCanEditComment` — автор **и** сохранившееся право Comment (понизили до читателя — не правит); `EnsureCanDeleteComment` — автор+Comment или `DeleteAnyComment`.
- `EnsureCanDeleteAttachment`: `UploadedById == actor` + Attach, или `DeleteAnyAttachment`.
- `EnsureCanManageMembers(access, grantedRole)`: право ManageMembers + выдаваемая роль ≤ своей в проекте.
- Фильтры и дашборды: правит автор (`OwnerId`); удалить чужой **общий** — ещё Admin+.
- Каждый `Ensure*` для проекта начинается с `RequireVisible`: скрытый проект → `ProjectNotFoundException` раньше любой проверки прав.

## FQL (`Features/Tasks/Fql/`)

Живёт внутри фичи Tasks. Все стадии чистые, кроме биндера (асинхронный из-за lookup к репозиториям).

1. **`FqlTokenizer.Tokenize(query)`** → список `FqlToken` (слова, строки, операторы, скобки, запятые, конец).
2. **`FqlParser.Parse(query)`** → `FqlQuery(FqlExpr? Where, IReadOnlyList<FqlOrder> Orders)`. Рекурсивный спуск: OR слабее AND, AND слабее NOT, скобки группируют; ключевые слова без учёта регистра: `AND, OR, NOT, IN, IS, EMPTY, ORDER, BY, ASC, DESC`; поддерживаются `IN (…)`, `IS [NOT] EMPTY`, `= EMPTY`, функции; `ORDER BY поле [ASC|DESC], …` — несколько ключей.
3. **`FqlBinder.BindAsync(query, lookup, actorId, today)`** → `FqlBound(TaskFilterNode? Filter, IReadOnlyList<TaskOrder> Orders)`:
   - имена (проекты, статусы, типы, люди, спринты, вехи, команды) разрешает через **`IFqlLookup`**; реализация `FqlLookup` видит **только проекты actor'а** (`VisibleBoardsAsync` режет по `IProjectAccess.VisibleBoardIdsAsync`) — ключ скрытого проекта отвечает «не найден», как и несуществующий;
   - имя статуса/типа ищется во всех видимых проектах: `status = Сделана` в «все проекты» — все статусы с таким именем;
   - `cf.<key>` — пользовательские поля; `FqlFields.Future` — поля будущих этапов с внятной ошибкой (сейчас пуст);
   - относительные даты — от UTC-даты сервера (`today`);
   - неизвестное имя — ошибка с местом в строке, а не пустая выдача.
4. **Результат** — `TaskFilterNode` (`Abstractions/TaskFilter.cs`: And/Or/Not, In по ссылкам, IsEmpty, Compare, Text, Blocked, PullRequest) + `TaskOrder`. В список условие складывается с панелью фильтров через AND (`TaskListFilter.Condition`); ORDER BY в offset-режиме заменяет `Sort/Descending`.

**Каталог `FqlFields`** — один на биндер и подсказки (чтобы подсказка не предлагала того, что биндер не примет):

- поля (`All`): `project, key, type, typeKind, status, statusCategory, priority, assignee, creator, parent, created, updated, start, due, points, estimate, text, linked, sprint, milestone, development, team`;
- словари с русскими синонимами: `Kinds` (epic/эпик, story/история, task/задача, bug/ошибка, subtask/подзадача), `StatusTypes` (notStarted/не начата, inProgress/в работе, inReview/на проверке, done/сделана), `Priorities` (none/без … critical/критический), `Development` (openPR/открытый, mergedPR/смёржен, noPR/без PR);
- функции: даты `today(), startOfWeek(), startOfMonth(), startOfYear()`; связи `linkedTo(), blockedBy(), isBlocked()`;
- `Orders`: created/updated/due/priority/rank/key/title/status/assignee → `TaskSortField`.

**Подсказки**: `FqlSuggester.Analyze` (слот у курсора по последним токенам) + `FqlSuggestQuery(ActorId, Query, Position)` → `GET /tasks/query/suggest?q=&pos=`.

**Ошибки**: `FqlException(message, position, length)` — синтаксис или биндинг; текст по-русски показывается как есть; `Length >= 1` (`Math.Max(1, length)`); Flow.Api отвечает 400 `{ message, position, length }` (`ApiResult.FqlError` в `InProcessFlowApi`).

## Ключевые скрещенные правила

### Журнал TaskActivity — только в хендлерах Application

`ITaskActivityRepository.Add` в той же `SaveChangesAsync`; доменных событий в проекте нет намеренно. Подтверждённые точки записи:

- `TaskCreate` → `Created` (+ `ChildAdded` у родителя; подзадачи шаблона — свои `Created`+`ChildAdded`); приоритет и значения полей при создании в журнал **не** дублируются (запись Created фиксирует начальное состояние).
- `TaskUpdate` → по записи на каждое реально изменённое поле: `TitleChanged`, `DescriptionChanged`, `StatusChanged`, `TypeChanged`, `PriorityChanged`; то же значение — без записи; смена типа/приоритета индексу не передётся (не входят в текст чанка).
- `TaskSprints.MoveAsync` → `SprintChanged`; `TaskMilestones.MoveAsync` → `MilestoneChanged`; `TaskSetTeamCommand` → `TeamChanged`; `TaskCustomFields.ApplyAsync` → `CustomFieldChanged` по каждому изменённому полю (флаг `journal`); Checklist — `ChecklistChanged` только при смене прогресса (по коду фичи); Link — `LinkAdded/LinkRemoved` у обеих задач; Restructure — свои типы (Merge/Split/Move).
- Запросы (чтение) журнал не пишут; `TaskActivityListQuery` возвращает null, если задачи нет (404).

### Очередь поискового индекса — outbox рядом с правкой

`ISearchIndexQueue.Enqueue(sourceType, sourceId, boardId, operation, priority)` коммитится тем же `SaveChangesAsync`, что и изменение сущности. Повтор по `(SourceType, SourceId, Operation)` не плодит строк — берётся минимальный приоритет. Приоритет: 0 — живые правки, 1 — массовая переиндексация/дозагрузка Git-истории. Подтверждённые точки (grep по коду):

- Task: Create (и подзадачи шаблона), Update (только если изменился текст — title/description — или статус; статусный Upsert реэмбеддинга не вызывает: воркер увидит тот же `ContentHash` и обновит лишь `IsClosed`), Delete (по каждой задаче поддерева — `Delete`), Rank (Upsert), Restructure (Merge/Split/Move — Upsert под новым проектом), Recurrence-копия (Upsert).
- Comment: Add/Edit → Upsert; Delete → Delete; при удалении задачи — Delete по всем её комментариям (строки уйдут каскадом, а чанки привязаны к своим Id).
- Board: Create/Rename → Upsert; Delete — одна запись Delete (чанки задач и комментариев воркер убирает по BoardId).
- User: Create/UpdateProfile/ChangeUsername/Activate → Upsert; Deactivate → Delete.
- Attachment: Upload → Upsert; Delete → Delete; удаление задачи — Delete по каждому вложению.
- Development: только через `GitSearch.Upsert/Delete` (расширения над очередью): индексируются PR и коммиты, **ветки — нет** (`IsIndexed(kind) != Branch`); текст чанка — `Snapshot` (Title + ветки); разбор доставки ставит Upsert приоритетом 0, дозагрузка истории — 1 («сотни связей не должны обгонять правки людей»).
- Не трогают индекс: Assign, DueDate, Schedule, Estimate, смена спринта/вехи/команды (текст задачи тот же).

### TransitionGuard (`Features/Tasks/TransitionGuard.cs`)

Одна проверка перехода для всех путей смены статуса: собирает `TransitionContext` (роль actor'а в проекте — `access.Role ?? Viewer`, есть ли исполнитель, закрыты ли подзадачи, выполнен ли чек-лист, заполненные пользовательские поля) и спрашивает `Board.CheckTransition(from, to, ctx, task.TypeId)` — workflow типа задачи (свой или проектный, этап 3E). Подзадачи грузятся из репозитория, только если режим Restricted и какой-то переход требует `RequireChildrenDone`. Зовётся:

- `TaskUpdateCommandHandler` — **до любых правок** (отказ → `TaskUpdateResult.TransitionNotAllowed(reasons)` → 400);
- `TaskRankCommandHandler` (перетаскивание на канбане со `StatusId`);
- `GitAutomation` — автопереходы по PR (обхода графа нет; Admin/Owner не обходят — обход это переход с `MinRole = Admin` в самом графе).

Служебный перенос задач при удалении статуса guard не проходит намеренно.

### TaskRanks.SaveAsync

Сохранение с рангом: ключ считает сервер по соседям из БД (`GetMaxRankAsync` / `GetNeighborRankAsync`), два параллельных запроса в одно место получают одинаковый ключ → unique `(BoardId, Rank)` отвергает второй (`RankConflictException` из Infrastructure) → пересчёт по свежим соседям (`reassignRank`) → повтор, максимум 3 попытки. Откат транзакции оставляет сущности в прежнем состоянии трекера, поэтому повторный `SaveChanges` отправит ту же правку с новым ключом. Смена одного ранга `UpdatedAt` не двигает и журнал не пишет.

### TaskCustomFields.ApplyAsync (`Features/CustomFields/TaskCustomFields.cs`)

Единственный путь записи значений полей (создание и PATCH): поле ищется в `board.CustomFields` (нет → 400); `User`-поле проверяет «человек существует и активен» (домен людей не видит — проверка здесь); `task.SetCustomField(field, value)` — доменная нормализация; возврат `true` при изменении Text/LongText → задаче нужен `Enqueue(Task, Upsert)` (эти значения входят в чанк). `EnsureRequired(board, task, typeId)` — обязательные поля типа; вызывается в TaskCreate (значения приходят в команде) и в TaskUpdate **до смены типа** и до любых правок.

### GitAutomation (этап 5C)

Всё, что меняет задачу от имени события хостинга, идёт тем же путём, что правка человека: `TransitionGuard`, журнал, очередь поиска. Actor автоперехода — автор PR, если он сопоставлен, активен и проходит `EnsureCanEditTask`, иначе `GitIntegrationBot` (бот смарт-коммиты не выполняет — иначе любой с правом push закрывал бы задачи). Смарт-коммиты — только push в ветку по умолчанию, только сопоставленный активный автор с правами. Отказ автоматизации — не ошибка доставки, а пометка `GitDevelopmentLink.Note`, видимая в блоке «Разработка».

### Удаление задачи (`TaskDeleteCommandHandler`)

Поддерево собирает хендлер обходом по уровням, а не каскад БД (каскад прошёл бы мимо очереди индексации и S3). Без `Cascade` и с детьми → `InvalidOperationException` (400). Право `EnsureCanEditTask` — на каждой задаче поддерева. Порядок: `Enqueue(Delete)` для комментариев, задачи, Git-связей и вложений → `tasks.Remove` (дети раньше родителей — EF упорядочит сам) → коммит → `IFileStorage.DeleteByPrefixAsync` best-effort (недоступное хранилище не роняет запрос; мусор в бакете — приемлемая цена).

### Прочее

- **`TaskResponses`** — один сборщик `TaskResponse` со счётчиками (комментарии, подзадачи, блокировки, `PullRequestState`): по одному GROUP BY на все задачи; новый счётчик добавлять туда, а не в хендлеры запросов. В ответах команд счётчиков нет (0) — клиент держит свои.
- **Restructure** (`TaskRestructureFeatures`): Merge — правка обеих задач; Split — правка исходной + `EnsureCanCreateTask`; Move — правка каждой задачи поддерева + `EnsureCanCreateTask` в целевом проекте; вложения, комментарии и Git-связи переходят к новой задаче с `Enqueue(Upsert)` под новым проектом.
- **Mentions**: `MentionParser.Parse(body)` — `@username` по regex (правило User, 2..32 символа, lower), не после буквы/цифры/`/`, не внутри code-span/fenced-блоков (код вырезается отдельной регуляркой); `MentionResolver` → `IUserRepository.GetByUsernamesAsync` → UserId; неизвестные имена остаются текстом; уведомлений нет.
- **Search-интент**: `QueryIntentParser.Parse(text)` — детерминированный разбор строки на `[GeneratedRegex]` (`@username`, `PROJ-142`, `проект:KEY`, `статус:…`, «мои», «просроченные», период) в `SearchIntent` + остаток текста в гибрид; нераспознанное остаётся текстом. Код задачи — прямое попадание: задача читается напрямую и идёт первой, при пустом остатке в индекс не ходят (`SearchMode.Filters`).

## DI (`DependencyInjection/FlowApplicationServiceCollectionExtensions.cs`)

`AddFlowApplication()`:

- `services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(FlowApplicationServiceCollectionExtensions).Assembly))` — рефлексивное сканирование: хендлеры фич могут быть `internal`, Flow.Api работает только через `IMediator` и публичные контракты.
- Scoped-сервисы (внедряются в конструкторы хендлеров): `IPermissionService → PermissionService`, `ActorResolver`, `IProjectAccess → ProjectAccess`, `MentionResolver`, `GitAutomation`, `TaskResponses`, `TaskLinkResponses`, `TransitionGuard`, `BoardConfigApplier`, `TaskSprints`, `TaskMilestones`, `TaskCustomFields`, `MilestoneProgressCalculator`.
- `TryAddSingleton` с умолчаниями: `RecurrenceOptions`, `GitOptions` — реальные секции «Recurrence»/«Git» привязывает Flow.Infrastructure вместе с воркерами; здесь — для тестов и хостов без них.
- Опции (`SearchOptions`, `AttachmentOptions`) регистрируются выше по стеку (Flow.Api/Infrastructure); Application только потребляет их в конструкторах.

## Abstractions (кратко)

38 интерфейсов + 3 контракта фильтров. Ключевые (сигнатуры подтверждены чтением):

- **`IActorAccessor`** — `Guid? ActorId` (claim sub); Flow.Api реализует `ClaimsActorAccessor`; extension `Require()` → `UnauthorizedActorException` при null.
- **`IUnitOfWork`** — `SaveChangesAsync`, `DiscardChanges()` (забыть правки и накопленную очередь — для хендлеров с несколькими коммитами по очереди, как ApplyConfig), `InTransactionAsync(action)` (несколько SaveChanges одной транзакцией).
- **`IPermissionService`** — все `Ensure*` (см. «Права»).
- **`IProjectAccess`** — в `Security/ProjectAccess.cs` (интерфейс объявлен там же).
- **`IBoardMemberRepository`** — `GetAccessDataAsync` (один запрос: `BoardAccessData(BoardId, Visibility, DefaultRole, Grants)`; `MemberRole` = максимум ролей Grants), `GetAccessDataForUserAsync` (my-access), `GetVisibleBoardIdsAsync` (null — приватных проектов нет), CRUD участников и `BoardGroup`.
- **`ITaskItemRepository`** — `SearchAsync(TaskListFilter)` (страница), `CountAsync` (счётчики одним проходом, фильтры статуса игнорируются — для кнопок), `MatchingIdsAsync` (дерево), `GetTreeAsync` (порядок обхода с глубиной), `GetByCodeAsync`, `StatusBelongsToBoardAsync`, `GetChildrenAsync`, `CountChildrenAsync`, `GetMaxRankAsync`/`GetNeighborRankAsync` (из БД, не из трекера), `GroupCountAsync`/`DailyCountsAsync` (дашборды), `CountByMilestonesAsync`, `Add/Remove`.
- **`ISearchIndexQueue`** — outbox `Enqueue(...)` (см. выше).
- **`IFileStorage`** — S3-хранилище вложений: `DeleteByPrefixAsync` (удаление задачи/проекта).
- Прочие репозитории по сущностям: `IBoardRepository`, `IUserRepository` (`GetByUsernamesAsync` для @упоминаний, `SearchAsync` для автодополнения), `ITaskCommentRepository`, `ITaskActivityRepository`, `ITaskLinkRepository`, `ITaskTemplateRepository`, `ISprintRepository`, `IMilestoneRepository`, `IGroupRepository`, `IPermissionSetRepository`, `ISavedFilterRepository`, `IDashboardRepository`, `IAttachmentRepository`, `ITaskCodeAliasRepository`, `ITaskRecurrenceRepository`, Git-группа (`IGitHostConnectionRepository`, `IGitRepositoryCatalog`, `IGitRepositoryBoardRepository`, `IGitDevelopmentLinkRepository`, `IGitIntegrationJobRepository`), `IBoardTemplateRepository`.
- Инфраструктурные порты для Search/AI: `IEmbeddingGenerator`, `IVisionEmbeddingGenerator`, `IReranker`, `IQueryEmbeddingCache`, `ISearchIndexRepository`, `ISearchQueryRepository`, `ITextExtractor`.
- Git: `IGitProviderClient` (HTTP-клиент хостинга), `IFlowAgentClient` (агент), `IRepositoryWorkspaceService` (каталоги checkout'ов).
- Контракты отбора: `TaskFilter` (узлы `TaskFilterNode`), `TaskListFilter` (record всех фильтров списка: BoardId=null — все проекты, VisibleBoardIds, Condition из FQL, Orders, две взаимоисключающие пагинации — keyset `BeforeCreatedAt/BeforeId` и `Offset`; `UntypedStatus`/`DoneWindowAt` — канбан), `TaskHierarchy` (деревянные структуры).

## Контракты по фичам (полный перечень)

Все имена — из исходников (`public sealed record … : IRequest<…>`), сгруппированы по папкам. У запросов чтения, кроме `AboutQuery`, первым параметром идёт `ActorId`.

**Tasks** — команды: `TaskCreateCommand`, `TaskUpdateCommand`, `TaskDeleteCommand(Cascade)`, `TaskAssignCommand`, `TaskRankCommand(afterId/beforeId/statusId/sprintId/toBacklog)`, `TaskSetParentCommand`, `TaskSetScheduleCommand`, `TaskSetDueDateCommand`, `TaskSetEstimateCommand`, `TaskChecklist{Add,Update,Delete,Reorder}Command`, `TaskComment{Add,Edit,Delete}Command`, `TaskLinkCreateCommand(Type, TargetId?, TargetCode?, Inward)`, `TaskLinkDeleteCommand`; Restructure: `TaskMergeCommand`, `TaskSplitCommand(Parts)`, `TaskMovePreviewQuery`, `TaskMoveCommand`, `TaskGetByCodeQuery`; Recurrence: `TaskRecurrence{Get,Set,Delete,Preview}`, воркерные `RecurrenceActiveIdsQuery`, `RecurrenceGenerateCommand(RecurrenceId, Today)`, `RecurrenceRecordErrorCommand`; запросы: `TaskListQuery`, `TaskSearchQuery`, `TaskGetQuery`, `TaskBoardQuery`, `TaskCalendarQuery`, `TaskTreeQuery`, `TaskChecklistQuery`, `TaskLinkListQuery`, `TaskCommentListQuery`, `TaskActivityListQuery`, `BoardBlockLinksQuery`; FQL: `FqlSuggestQuery`. Результаты-обёртки: `TaskUpdateResult` (NotFound | InvalidStatus | InvalidType | TransitionNotAllowed | Success), `TaskAssignResult`, `TaskCommentResult`, `TaskLinkCreateResult` (в т.ч. `CycleWarning`).

**Boards** — команды: `BoardCreateCommand(TemplateId?)` → `BoardCreateResult` (KeyTaken | Success), `BoardRenameCommand`, `BoardDeleteCommand`, `BoardMemberSetCommand(Role, PermissionSetId?)` → `BoardMemberResult`, `BoardMemberRemoveCommand`, `BoardVisibilitySetCommand`, `BoardDefaultRoleSetCommand`, `BoardDoneColumnDaysSetCommand`, `StatusCreateCommand`, `StatusUpdateCommand`, `StatusDeleteCommand(MoveToStatusId)`, `StatusReorderCommand`, `TaskTypeCreateCommand`, `TaskTypeUpdateCommand`, `ScreenSetCommand`, `ScreenResetCommand`; Workflow: `WorkflowGetQuery(TaskTypeId?)`, `WorkflowSetCommand`, `WorkflowResetTypeCommand`, `TaskTransitionsQuery`; запросы: `BoardListQuery`, `BoardGetQuery`, `BoardMembersQuery`, `BoardMyAccessQuery(BoardId?)`.

**Users** — команды: `UserCreateCommand`, `UserUpdateProfileCommand`, `UserChangeUsernameCommand`, `UserChangeEmailCommand`, `UserChangePasswordCommand(CurrentPassword?)`, `UserChangeRoleCommand`, `UserActivateCommand`, `UserDeactivateCommand`, `UserSetLinkCommand`, `UserRemoveLinkCommand`, `UserSetAvatarCommand`, `UserRemoveAvatarCommand`, `UserUpdatePreferencesCommand`; запросы: `UserListQuery(IncludeInactive)`, `UserGetQuery`, `UserGetByUsernameQuery`, `UserGetMeQuery`, `UserSearchQuery`, `UserAvatarQuery`, `UserGetPreferencesQuery`. Общий результат правок — `UserUpdateResult` (NotFound | ConflictError | Success); создание — `UserCreateResult` (IsUsernameTaken/IsEmailTaken).

**Search** — `SearchQuery(Text, Types?, BoardId?, …)` → `SearchResponse?` (null при выключенном поиске), `SimilarTasksQuery(Limit)`, `SearchStatusQuery`, `ReindexCommand(Types?, BoardId?)`.

**Sprints** — `SprintCreateCommand`, `SprintUpdateCommand`, `SprintStartCommand(StartDate, EndDate)`, `SprintCompleteCommand(MoveOpenTo?)`, `SprintDeleteCommand`, `TaskSetSprintCommand`; запросы: `SprintListQuery`, `BacklogQuery(EpicId?, …)`, `SprintReportQuery`.

**Milestones** — `MilestoneCreateCommand`, `MilestoneUpdateCommand`, `MilestoneDeleteCommand`, `MilestoneShareCommand(BoardIds)`, `TaskSetMilestoneCommand`; запросы: `MilestoneListQuery`, `MilestoneGetQuery`.

**Groups** — `GroupCreateCommand(IsTeam)`, `GroupUpdateCommand`, `GroupDeleteCommand`, `GroupMemberSetCommand(Member)`, `BoardGroupSetCommand(Role, PermissionSetId?)`, `BoardGroupRemoveCommand`, `TaskSetTeamCommand(TeamId?)`; запрос: `GroupListQuery`.

**PermissionSets** — `PermissionSetCreateCommand(BaseRole, Permissions)`, `PermissionSetUpdateCommand`, `PermissionSetDeleteCommand`; запрос: `PermissionSetListQuery`.

**Filters** — `SavedFilterCreateCommand(Name, Query, Shared)`, `SavedFilterUpdateCommand`, `SavedFilterDeleteCommand`, `SavedFilterStarCommand(Starred)`; запросы: `SavedFilterListQuery`, `SavedFilterGetQuery`.

**Dashboards** — `DashboardCreateCommand(Shared)`, `DashboardUpdateCommand(Name?, Shared?, IsDefault?)`, `DashboardDeleteCommand`, `WidgetAddCommand(Type, Title, Config, X, Y, W, H)`, `WidgetUpdateCommand`, `WidgetRemoveCommand`; запросы: `DashboardListQuery`, `DashboardGetQuery`, `DashboardDefaultQuery`, `WidgetDataQuery`.

**CustomFields** — `CustomFieldCreateCommand`, `CustomFieldUpdateCommand`, `CustomFieldReorderCommand(FieldIds)`; `TaskSetCustomFieldsCommand(Values)`.

**Attachments** — `AttachmentUploadCommand`, `AttachmentDeleteCommand`; запросы: `AttachmentListQuery`, `AttachmentContentQuery`, `AttachmentMetaQuery`.

**TaskTemplates** — `TaskTemplateCreateCommand(SaveTaskTemplateRequest)`, `TaskTemplateUpdateCommand`, `TaskTemplateDeleteCommand`, `TaskTemplateFromTaskCommand(Name)`; запрос: `TaskTemplateListQuery`.

**Templates** — `BoardTemplateSaveCommand(IncludeTasks)`, `BoardTemplateDeleteCommand`; `BoardApplyConfigPreviewQuery(Targets, Parts)`, `BoardApplyConfigCommand(Targets, Parts)`; запрос: `BoardTemplateListQuery`.

**GitIntegration** — админские: `GitHostConnection{Create,Update,Delete,Check}Command`, `GitRepositoryAddCommand`, `GitRepositoryDisableCommand`, `GitIntegrationJobRetryCommand`, `GitBackfillCommand`, `SynchronizeGitRepositoryCommand`; проектные: `GitBindCommand(Bound, Settings?)`; задачи: `TaskGitBranchCreateCommand`, `TaskGitPullRequestCreateCommand`; вебхуки/воркер: `GitWebhookReceiveCommand` → `GitWebhookResult` (NotFound | Unauthorized | BadRequest | Duplicate | Accepted | Ignored), `GitDueIntegrationJobsQuery`, `GitIntegrationJobProcessCommand`, `GitIntegrationJobFailCommand`, `GitPurgeIntegrationJobsCommand`; запросы: `GitHostConnectionListQuery`, `GitAvailableRepositoriesQuery`, `GitBoardRepositoriesQuery`, `TaskDevelopmentQuery`, `GitIntegrationJobsQuery`. Вспомогательные чистые типы рядом: `TaskCodeDetector`, `GitSignatures`, `GitPayloadParser`, `SmartCommitParser`, `GitUrls`, `GitEvent`, `GitOptions`.

**Bootstrap** — `SeedBootstrapUserCommand(Id, Username, Email, FirstName, LastName)`. **About** — `AboutQuery`. **Agents** — `AgentTestAskCommand(RepositoryId, Question)`, `TaskRequirementsReviewCommand(BoardId, TaskId?, Title, Description, …)`.

## Соглашения раскладки (по фактической структуре каталогов)

- Метод фичи: `Features/<Entity>/{Commands|Queries}/<Name>/<Name>.cs` (контракт + `Result`-тип) и `<Name>Handler.cs` (обработчик). Исключение — фичи, сложенные в один файл: `GroupFeatures.cs`, `SavedFilterFeatures.cs`, `PermissionSetFeatures.cs`, `MilestoneFeatures.cs`, `DashboardFeatures.cs`, `CustomFieldFeatures.cs`, `TaskTemplateFeatures.cs`, `BoardTemplateFeatures.cs`, `BoardApplyConfigFeatures.cs`, `WorkflowFeatures.cs`, `TaskRecurrenceFeatures.cs`, `TaskRestructureFeatures.cs` (контракт, маппинг и несколько handler'ов вместе) и `GitFeatures.cs`, `GitWebhooks.cs`, `GitTaskActions.cs`.
- Маппинг Domain/Shared → `*MappingExtensions.ToResponse()` в папке фичи: `TaskMappingExtensions`, `BoardMappingExtensions`, `UserMappingExtensions`, `SprintMappingExtensions`, `AttachmentMappingExtensions`, а внутри single-file фич — `internal static` классы (`GitMapping`, `SavedFilterMapping`).
- Общие сервисы фич — `internal sealed class` в корне папки фичи и регистрируются в DI: `TransitionGuard`, `TaskRanks` (статик), `TaskResponses`, `TaskLinkResponses`, `TaskSprints`, `TaskMilestones`, `TaskCustomFields`, `MilestoneProgressCalculator`, `BoardConfigApplier`, `GitAutomation`, `ActorResolver`.
- Чистые разборщики без зависимостей — `public static partial class` с `[GeneratedRegex]`: `MentionParser`, `QueryIntentParser`, `SmartCommitParser`, `TaskCodeDetector`, `GitSignatures`, `GitPayloadParser`, `GitUrls`, `FqlTokenizer`, `FqlParser`, `FqlSuggester` — тесты без БД.
- Публичный контракт наружу — только `sealed record` команды/запроса и его ответ (`TaskResponse`, `BoardResponse`, `UserResponse` и т.д. из `Flow.Shared`); handler'ы `internal` — Flow.Api их и не видит.

## Search: детали выдачи (SearchQueryHandler)

Прочитано по коду handler'а:

- Порядок в хендлере: `ActorResolver` → если `!SearchOptions.Enabled` — `null` (контроллер отвечает 404) → `QueryIntentParser.Parse(text)` → пустой запрос без фильтров → `ArgumentException` → `VisibleBoardIdsAsync` одним запросом на весь поиск (фильтруются и выдача индекса по `BoardId` чанка, и разбор строки: `проект:KEY`, статусы, код задачи — скрытый проект не угадывается даже по ключу).
- Типы поиска по умолчанию (`AllTypes`): Task, Comment, Board, User, Attachment, Development — вложения входят наравне с остальным, «файл, который виден только при явном фильтре „Файлы“, для человека всё равно что не найден».
- Код задачи в строке — прямое попадание: задача читается напрямую и идёт первой; сниппет описания — `DirectSnippetLength = 160` символов. Если распознан только код и остаток пуст (`SearchMode.Filters`) — в индекс не ходят вовсе, ответ из одной задачи.
- `SimilarTasksQuery` вектор берёт у первого чанка самой задачи (инференса нет), закрытые и сама задача исключены (по AGENTS.md; тело handler'а не читалось — см. «Пробелы»).

## Исключения слоя (Exceptions/)

Полный список — четыре файла:

- `Exceptions/UnauthorizedActorException.cs` — «действовать некому»: нет sub, профиля или он деактивирован → 401. Отдельно от Forbidden намеренно: там actor известен, но прав не хватает.
- `Exceptions/ForbiddenException.cs` — actor есть, роль не позволяет → 403 `{ message }`; текст — для пользователя.
- `Exceptions/ProjectNotFoundException.cs` — «Не найдено.»: приватный проект без участия → 404, не 403 (существование не подтверждается).
- `Exceptions/RankConflictException.cs` — конкурентный ранг (23505); наружу не уходит, обрабатывает `TaskRanks`.

## Пробелы (что не проверялось)

- Тела handler'ов читались выборочно (Security, FQL, TaskCreate/Update/Delete, часть Search/Agents/Git + grep всех `EnsureCan*`/`Enqueue`/контрактов). Для Boards/Templates/Restructure/Recurrence/Dashboards/Users-команд права и эффекты взяты из grep и XML-комментариев — точные детали (условия Split, бурында отчёта спринта, поведение WidgetDataQuery по каждому типу виджета) стоит сверять с кодом.
- Содержимое не всех 38 интерфейсов `Abstractions` читалось — выведено из вызовов в handler'ах и комментариев.
- Маппинг исключений → HTTP-коды подтверждён XML-комментариями исключений и AGENTS.md; сам `ApiExceptionFilter` лежит в Flow.Api и в этой сессии не открывался.
- `FqlTokenizer`, `FqlSuggester`, `TaskRestructureFeatures`, `BoardConfigApplier`, `MilestoneProgressCalculator` прочитаны только по signatures/комментариям — поведение внутри не детализировано.
- Фичи `Agents`, `SynchronizeGitRepositoryCommand`, `UserAvatars`, `AttachmentOptions/FileTypes` в задании не были названы, но существуют в коде — включены в карту по факту; их внутренности описаны лишь поверху.
- Страница описывает только Flow.Application; маппинг исключений в HTTP и контроллеры (`IActorAccessor.Require()` в действии) остаются зоной Flow.Api (wiki-страница 04).