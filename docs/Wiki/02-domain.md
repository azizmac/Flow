# Flow.Domain + Flow.Shared — сущности, инварианты и DTO-контракты

Проект: H:\Flow (C#/.NET 10, трекер задач по проектам). Слои: `src/Flow.Domain` (доменная модель) и `src/Flow.Shared` (DTO-контракты). Страница собрана построчным чтением кода; каждый факт привязан к файлу и методу.

## Назначение слоя

- **Flow.Domain — чистая C#-библиотека**: `Flow.Domain.csproj` не содержит ни `ProjectReference`, ни `PackageReference`. Нет EF Core, нет MediatR; из BCL используется только `System.Text.Json` (`TaskItem.CustomFieldsJson`, `TaskTemplate.SubtasksJson`, `CustomFieldValidator`) и `System.Text.RegularExpressions` (`GeneratedRegex`).
- Domain знает **только собственные инварианты**: уникальность имён внутри агрегата, уровни иерархии, workflow-графы, диапазоны/regex-поля, правила переходов состояний, дробные ранги. Чего Domain **не знает и проверять не может** (проверяет Flow.Application, у которого есть доступ к соседним сущностям и людям): уникальность username/email между пользователями, «последний Owner», активность исполнителя, принадлежность спринта/типа/поля другой сущности (кроме переданной аргументом), права, видимость проектов, «не больше одного Active-спринта» (соседние спринты не загружены).
- Ошибки домена — `ArgumentException` (неверный вход) и `InvalidOperationException` (нарушение инварианта/состояния). Никаких Result-типов и своего `DomainException`. **Папки `src/Flow.Domain/Exceptions` не существует** — исключения актора и прав (`ForbiddenException`, `UnauthorizedActorException`, `ProjectNotFoundException`, `RankConflictException`) живут в `Flow.Application/Exceptions` (см. `03-application.md`).
- Все сущности — `{ get; private set; }`, конструкторы приватные (плюс пустой `// EF Core` для Materialization). Создание — публичные статические фабрики (`Create`, `CreateWithId`). Мутаторы с внутренними правилами — `internal` (вызываются только из aggregate root'а того же assembly), внешние — `public`.
- **Flow.Shared — тоже чистая библиотека без зависимостей** (`Flow.Shared.csproj` пустой). Он **намеренно не ссылается на Domain**: DTO-контракты (`Contracts/<Area>/*.cs`) описывают JSON-границу API, контроллеров и MCP, и не должны тянуть за собой доменную модель. Цена — enum'ы-зеркала (`TaskPriority`, `StatusType`, `TaskTypeKind`, `UserRole`, `UserStatus`, `ProjectRole`, `ProjectPermission`, `WorkflowMode`, `TaskView` и др.): копия значения и комментария «зеркало Flow.Domain.Entities.X. Значения = порядковые, менять нельзя». Расхождение значений зеркала с доменом — тихая порча данных (int хранится в БД), поэтому значения совпадают побайтово.
- **Маппинг Domain → DTO живёт не в Shared**, а в Flow.Application: `Features/Users/UserMappingExtensions.cs`, `Features/Tasks/TaskMappingExtensions.cs`, `Features/Boards/BoardMappingExtensions.cs`, `Features/Sprints/SprintMappingExtensions.cs`, `Features/Attachments/AttachmentMappingExtensions.cs` (проверено grep'ом: в `src/Flow.Shared` слов `ToResponse`/`MappingExtensions` нет).

## Карта сущностей

Файлы — относительно `src/Flow.Domain/Entities/` (если не указано иное). «Owned» — внутренняя коллекция, грузится вместе с владельцем.

| Сущность | Файл | Агрегат/owned | Кратко |
|---|---|---|---|
| Board | `Board.cs` (~1057 строк) | aggregate root | Проект: статусы, типы, поля, экраны, workflow, привязки репозиториев; счётчик кодов задач |
| Status | `Status.cs` | owned Board | Колонка: имя ≤100, IsInitial/IsFinal, WipLimit 1–999, координаты графа |
| TaskType | `TaskType.cs` | owned Board | Тип задачи: имя ≤50, Kind, ровно один IsDefault, архивация |
| StatusTransition | `Workflow.cs` | owned Board | Переход workflow: From? (null — из любого), To, условия, TaskTypeId? (свой workflow типа) |
| TaskItem | `TaskItem.cs` | отдельный агрегат | Задача: код, ранг, иерархия, оценки, планирование; создаётся только `Board.CreateTask` |
| TaskChecklistItem | `TaskChecklistItem.cs` | owned TaskItem | Пункт чек-листа: текст ≤500, IsDone/DoneAt/DoneById |
| TaskCode | `TaskCode.cs` | value object (record) | «FLW-42»: ключ доски + номер ≥1 |
| TaskCodeAlias | `TaskCodeAlias.cs` | отдельная сущность | Прежний код после переноса; PK = код |
| User | `User.cs` | отдельный агрегат | Профиль: username/email, роль/статус, аватар, ссылки, настройки; паролей нет (Flow.Auth) |
| UserLink | `UserLink.cs` | owned User | Внешняя ссылка, ≤1 на UserLinkType, http(s) ≤500 |
| UserPreferences | `UserPreferences.cs` | value object в User | Настройки интерфейса: SidebarMode, StartPage, TasksPageSize, TasksView |
| Sprint | `Sprint.cs` | отдельный агрегат | Спринт Planned→Active→Completed; owned SprintCommitment (снимки SP) |
| Milestone | `Milestone.cs` | отдельный агрегат | Веха Open↔Closed, общая для ≤20 проектов |
| TaskLink | `TaskLink.cs` | отдельная сущность | Связь двух задач (могут быть в разных проектах) |
| TaskComment | `TaskComment.cs` | отдельная сущность | Комментарий Markdown ≤10000; owned TaskCommentMention |
| TaskActivity | `TaskActivity.cs` | append-only журнал | Запись «кто что менял»; только фабрики по типу |
| Attachment | `Attachment.cs` | отдельная сущность | Файл задачи: ключ S3, SHA-256, размеры картинки |
| TaskRecurrence | `TaskRecurrence.cs` | отдельный агрегат | Правило повторения + owned TaskRecurrenceOccurrence (идемпотентность) |
| RecurrenceRule | `RecurrenceRule.cs` | value object (complex type) | Частота/интервал/дни недели/день месяца; `Occurrences(...)` |
| TaskTemplate | `TaskTemplate.cs` | отдельный агрегат | Шаблон задачи: TitlePattern `{date}`/`{n}`, поля, чек-лист, ≤20 подзадач |
| CustomFieldDefinition | `CustomFieldDefinition.cs` | owned Board | Поле проекта: Key `^[a-z][a-z0-9_]{1,29}$`, 9 типов, варианты |
| TaskScreen | `TaskScreen.cs` | owned Board | Экран Create/Detail: системные/пользовательские поля |
| BoardMember | `BoardMember.cs` | отдельная сущность | Участие человека в проекте: роль + PermissionSetId? |
| Group / GroupMember / BoardGroup | `Group.cs` | отдельные сущности | Группа workspace; IsTeam = команда; роль группы в проекте |
| PermissionSet | `PermissionSet.cs` | отдельный агрегат | Именованный набор прав; BaseRole; ViewProject всегда |
| BoardTemplate | `BoardTemplate.cs` | отдельный агрегат | Сохранённый шаблон проекта: Version + Payload jsonb (строка) |
| SavedFilter / SavedFilterStar | `SavedFilter.cs` | отдельные сущности | Сохранённый FQL-фильтр (имя ≤80, запрос ≤4000) |
| Dashboard / DashboardWidget | `Dashboard.cs` | Dashboard + owned | Дашборд ≤30 виджетов; сетка 12 колонок |
| GitHostConnection | `GitIntegration/GitHostConnection.cs` | отдельный агрегат | Подключение к хостингу: токен/App, зашифрованные секреты |
| GitRepository | `GitIntegration/GitRepository.cs` | отдельный агрегат | Репозиторий: вебхук + секрет, состояние синхронизации |
| GitRepositoryBoard | `GitIntegration/GitRepositoryBoard.cs` | owned Board (`_repositoryBindings`) | Привязка репо к проекту + автоматизация |
| GitDevelopmentLink | `GitIntegration/GitDevelopmentLink.cs` | отдельная сущность | Ветка/коммит/PR задачи; unique (задача, репо, вид, ExternalId) |
| GitIntegrationJob | `GitIntegration/GitIntegrationJob.cs` | отдельная сущность | Очередь вебхуков/backfill: 8 попыток, backoff |
| GitIntegrationBot | `GitIntegration/GitIntegrationBot.cs` | фабрика | Фиксированный User Id `…f10b`, username `flow-bot`, Deactivate'нут |

Enum'ы и пресеты: `StatusType.cs`, `TaskTypeKind.cs` (+`Level()`), `TaskPriority.cs`, `TaskView.cs`, `TaskLinkType.cs`, `TaskActivityType.cs` (28 значений, 0–27), `UserRole.cs` (0–4), `UserStatus.cs`, `UserLinkType.cs`, `BoardVisibility.cs`, `SidebarMode.cs`, `StartPage.cs`, `ProjectRole.cs` (+`ToProjectRole()`), `ProjectPermission.cs` (0–17), `Workflow.cs` (WorkflowMode/TransitionConditions/TransitionContext/TransitionCheck), `DefaultStatuses.cs` (4 статуса), `DefaultTaskTypes.cs` (5 типов), `TaskScreen.cs` (ScreenContext, ScreenField, ScreenFields), `Dashboard.cs` (WidgetType 0–6), `SavedFilter.cs` (SavedFilterVisibility), `Sprint.cs` (SprintState, SprintCommitmentKind), `Milestone.cs` (MilestoneState), `GitIntegration/GitIntegrationEnums.cs` (GitProvider/AuthKind/LinkKind/LinkState/JobStatus), `GitIntegration/GitWorkspaceSyncState.cs` (Pending/Syncing/Ready/Failed).

## Ключевые агрегаты

### Board (`Entities/Board.cs`)

**Поля**: `Id`, `Key` (regex `^[A-Z][A-Z0-9]{1,9}$`, trim+upper; префикс кодов задач), `Name` (непустое, trim), `CreatedAt`, `NextTaskNumber`, `DefaultRole : ProjectRole?` (потолок роли по умолчанию без участия; Admin не принимается), `Visibility : BoardVisibility`, `WorkflowMode`, `DoneColumnDays` (default 14, `SetDoneColumnDays` — 1…365). Внутренние списки: `_statuses`, `_taskTypes`, `_tasks`, `_transitions`, `_customFields`, `_screens`, `_repositoryBindings` (GitRepositoryBoard). Задачи агрегат по сутти не держит («доска своих задач не держит» — комментарий у `RemoveStatus`; «в конец проекта» ранг вычисляет хендлер по max в БД).

**Фабрики**: `Create(name, key)` — засевает 4 статуса из `DefaultStatuses.All` (Не начата [initial] / В работе / На проверке / Сделана [final]) и 5 типов из `DefaultTaskTypes.All` (Эпик, История, Задача [default], Ошибка, Подзадача). `Create(name, key, BoardBlueprint)` — `blueprint.Validate()`, статусы чертежа (с WipLimit), типы только чертежа (встроенные — если в чертеже типов нет), затем `ApplyBlueprintTypes(archiveExtras:false)/Fields/Workflow/Screens`.

**Публичные мутаторы** (инвариант → исключение):
- `Rename`, `SetVisibility` (не-op enum → ArgumentException), `SetDefaultRole` (Viewer/Member/Developer или null; Admin → ArgumentException).
- `AddStatus(name, type?, isInitial, isFinal)`: второй initial → InvalidOperationException; initial+final вместе → InvalidOperationException; имя уникально без учёта регистра (`EnsureStatusNameFree`) → InvalidOperationException; SortOrder = max+1.
- `SetInitialStatus(id)` — финальный в начальное → InvalidOperationException; флаг переносится (прочим — false). `RenameStatus`. `SetStatusFinal(id, false)` для единственного финального → InvalidOperationException. `SetStatusType`. `SetStatusWipLimit` → `Status.SetWipLimit` (1…999).
- `ReorderStatuses(ids)` — полный список Id ровно по разу, иначе ArgumentException; SortOrder переписывается значениями выше текущего максимика (unique `(BoardId, SortOrder)` переживает перестановку без DEFERRABLE). `RemoveStatus(id, moveTasksTo)` — `moveTasksTo == id` → InvalidOperationException; начальный и последний финальный удалить нельзя; переходы статуса удаляются вместе со статусом.
- `AddTaskType(name, kind, isDefault)` — имя ≤50, уникально без учёта регистра; первый тип становится дефолтным сам; `isDefault` переносит флаг. `SetDefaultTaskType` (архивный → InvalidOperationException), `SetTaskTypeArchived` (дефолтный архивировать нельзя), `RenameTaskType`. Удаления типов нет — только архив.
- `AddCustomField(key, name, type, options?, isRequired, taskTypeIds?)` — Key по `^[a-z][a-z0-9_]{1,29}$`, уникален (в т.ч. среди архивных); имя уникально; у полей без вариантов labels запрещены. `UpdateCustomField(...)` — PATCH (null — не трогать); **Key и Type неизменяемы**. `ReorderCustomFields` — полная перестановка. `MissingRequiredFields(task, typeId)` — обязательные поля типа без значения.
- `SetScreen(taskTypeId?, context, fields)` — дубль поля → InvalidOperationException; `system:<имя>` должно быть в `ScreenFields.System`; на Create — только `ScreenFields.OnCreate`; `custom:<Id>` — поле этого проекта; совпадающий экран правится на месте. `ResetScreen`, `ResolveScreen(taskTypeId, context)` — экран типа → экран «все типы» → `ScreenFields.Default`. `MissingOnCreateScreen(task)` — подписи незаполненных обязательных полей Create.
- `CreateTask(title, description?, statusId?, createdById?, typeId?, rank?)`: без typeId → дефолтный тип (нет — InvalidOperationException); архивный тип → InvalidOperationException; без statusId → initial; в **Restricted** создание сразу в не-initial статус — только если есть переход «из любого» (`FromStatusId is null`) в него; **rank валидируется до `NextTaskNumber++`** (отказ не сжигает номер); код — `TaskCode.Create(Key, ++NextTaskNumber)`.
- `ReceiveTask(task, statusId, typeId, rank, customFieldsJson, keepParent)` — приём задачи из другого проекта (перенос): task должен быть чужой, статус/тип свои (тип не архивный), ранг валиден; **workflow не проверяется** (служебный перенос); возвращает прежний код; вызывает `task.Relocate` (internal).
- Workflow: `SetWorkflow(mode, transitions, taskTypeId?)` — статусы должны быть проекта, переход в себя запрещён, пары `(From, To)` не повторяются, `RequireFields` — существующие поля; в **Restricted** `DeadEnds` (нефинальный статус без исходящих переходов, с учётом «из любого») обязан быть пуст — иначе InvalidOperationException со списком тупиков; заменяет все переходы владельца (проекта или типа) целиком. `ResetTypeWorkflow(typeId)` — тип снова по workflow проекта. `WorkflowModeFor(taskTypeId)` — `OwnWorkflowMode` типа ?? проектный. `TransitionsFor(taskTypeId)`. `CheckTransition(from, to, TransitionContext, taskTypeId?)` — same/Free → `TransitionCheck.Ok`; иначе кандидаты (прямые первыми, потом «из любого»), у первого выполненные условия → Ok; иначе `Denied` с причинами по **первому** подходящему переходу: `MinRole` («Переход доступен роли «X» и выше»), `RequireAssignee`, `RequireChildrenDone`, `RequireChecklistDone`, `RequireFields` («Заполните поле «X»»). Admin/Owner граф не обходит.
- `SetStatusLayout(positions)` — координаты 0…`Status.MaxGraphCoordinate` (5000), статусы вне списка получают null (автораскладку).
- Чертежи: `ToBlueprint()` (снимок: `custom:Id` → `custom:Key`, архивные типы кроме дефолтного и архивные поля не входят), `SuggestStatusMap` (имя → вид → финальный → initial), `ApplyBlueprintStatuses` (имена меняются через временные `"~"+Id` — обмен A↔B одним UPDATE не сохранится; лишние статусы возвращаются в `Removals`, их задачи переносит вызывающий и зовёт `RemoveStatus`), `ParkStatusNames`/`RestoreStatusNames` (запись в два шага), `Map*` — только карты Id, `ApplyBlueprintTypes(blueprint, archiveExtras)`, `ApplyBlueprintFields` (поле того же Key другого вида → InvalidOperationException; варианты — по подписи, прежние Id сохраняются), `ApplyBlueprintWorkflow` (пропущенные статусы/поля отбрасываются; свой workflow типа, отсутствующий в чертеже, снимается), `ApplyBlueprintScreens` (замена целиком, совпавший экран правится на месте).

### TaskItem (`Entities/TaskItem.cs`)

**Константы**: `MaxStoryPoints = 999.9m`, `MaxEstimateMinutes = 999*8*60` (999 рабочих дней по 8 ч), `MaxChecklistItems = 100`.

**Поля**: `Id`, `BoardId`, `Code : TaskCode`, `Title` (непустое, trim), `Description?`, `StatusId`, `AssigneeId?`, `CreatedById?` (null — задачи до ролей; «своя задача» у Member), `CreatedAt`, `DueDate?` (DateOnly; прошедшие допустимы), `StartDate?`, `TypeId`, `Priority : TaskPriority`, `StoryPoints?` (0…999.9, максимум один знак после запятой), `EstimateMinutes?` (0…Max), `UpdatedAt` и `StatusChangedAt` — **ставит `IUnitOfWork`** (`Touch(utcNow)`, `MarkStatusChanged(utcNow)`), не доменные методы; `SprintId?`, `MilestoneId?`, `TeamId?` (FK SetNull), `CustomFieldsJson` (по умолчанию `"{}"`; ключ — **Id поля**, не Key), `ParentId?`, `Rank` (по умолчанию `FractionalIndex.First`), owned `Checklist`.

**Создание**: internal-конструктор — только `Board.CreateTask` / `Board.ReceiveTask`→`Relocate`.

**Публичные мутаторы**:
- `Rename`, `UpdateDescription`, `ChangeStatus(statusId)` (принадлежность статусу доске не известна — проверяет вызывающая сторона), `Assign(userId)` (Empty → ArgumentException; активность пользователя проверяет Application), `Unassign`.
- `SetDueDate(due)` = `SetSchedule(StartDate, due)`; `SetSchedule(start, due)` — `start > due` → ArgumentException. `SetPriority` (Enum.IsDefined).
- `ChangeType(type, parentLevel?, minChildLevel?)` — тип того же проекта, не архивный (кроме текущего), уровень строго между уровнем родителя и уровнем самого высокого ребёнка. `SetParent(parent?, ownType, parentType?)` — `ownType` обязан быть типом задачи; parent — не сама задача, тот же проект, `parentType.Level < ownType.Level`; циклы невозможны по построению (уровень растёт вниз).
- `SetRank(rank)` — только проверка формата (`FractionalIndex.Validate`); значение считает сервер по соседям.
- `SetStoryPoints(decimal?)`, `SetEstimate(int?)` — диапазоны + шаг 0.1 у SP.
- Чек-лист: `AddChecklistItem` (≥100 → InvalidOperationException), `EditChecklistItem` (тот же текст → false, no-op), `SetChecklistItemDone(itemId, isDone, actorId)` (то же состояние → false; пишет DoneAt/DoneById), `RemoveChecklistItem`, `ReorderChecklist(ids)` — полная перестановка.
- `SetSprint(sprint?)` — спринт того же проекта; **в завершённый нельзя**. `SetMilestone(milestone?)` — `IsAvailableIn(BoardId)` (владелец или общий); **в закрытую нельзя**.
- `SetTeam(teamId?)` — Empty запрещён; «что это группа-команда» проверяет Application.
- Поля: `GetCustomField(fieldId)` → `JsonElement?` (копия), `CustomFieldValues()`, `SetCustomField(field, value)` → `(Old, New)?` или null (no-op): поле того же проекта, `AppliesTo(TypeId)`, значение через `CustomFieldValidator.Validate`, **обязательное не очищается**; `CopyCustomFieldsFrom(source)` — только внутри одного проекта.
- `Relocate(...)` (internal) — сбрасывает `SprintId`/`MilestoneId` (принадлежат проекту), `ParentId` — только при `keepParent`.

### User (`Entities/User.cs`)

Профиль, не учётная запись: паролей нет (живут в Flow.Auth, связь по тому же Guid). **Поля и ограничения**: `Username` — lower, `^[a-z0-9][a-z0-9._-]{0,30}[a-z0-9]$`, ≤32 (`UsernameMaxLength`); `Email` — lower, ≤254, ровно один `@`, не на краях, без пробелов; `FirstName`/`LastName` — ≤100; `JobTitle` ≤100, `Bio` ≤1000 (пустая строка → null); `PhoneNumber` — E.164 `^\+[1-9]\d{6,14}$`, из «+7 (999) 123-45-67» убираются пробелы/скобки/дефисы; `AvatarUrl` — `/avatars/{Id}/{имя}` (`AvatarPathPrefix`), имя файла `^[a-z0-9]{8,64}\.(png|jpg|gif|webp)$`; `Role : UserRole` (default Member), `Status : UserStatus` (Invited при создании); `IsActive`/`CanBeAssigned` — вычисляемые (`Status != Deactivated`); `Preferences : UserPreferences` (default `UserPreferences.Default`). owned `Links` — не более одной `UserLink` на тип.

**Фабрики**: `Create(username, email, firstName, lastName)`; `CreateWithId(id, …)` — для bootstrap-профиля с Id учётки Auth (Empty id → ArgumentException).

**Мутаторы**: `ChangeUsername/ChangeEmail/ChangeName` (те же валидаторы); `SetAvatar(fileName)` — версионный путь, имя меняет Application при каждой загрузке (кэш браузера вечный); `RemoveAvatar()` → bool; `UploadedAvatarFileName()` — имя, если аватар загружен через Flow (для сверки «текущий файл»); `ChangeJobTitle/ChangeBio/ChangePhoneNumber`; `SetLink(type, url)` — заменяет URL существующей того же типа либо добавляет; `RemoveLink(type)`; `ChangePreferences(p)` → bool (no-op без сохранения); `ChangeRole(role)` (Enum.IsDefined; «последний Owner» и «не выше своей» — Application); `MarkActive()` — Invited→Active, для Active no-op, для Deactivated — InvalidOperationException («используйте Activate»); `Deactivate()` — Owner → InvalidOperationException, повторный вызов → InvalidOperationException; `Activate()` — только из Deactivated. Уникальность username/email — Application (домен людей не видит).

### Sprint (`Entities/Sprint.cs`)

Свой агрегат. `Name` ≤60, `Goal` ≤500 (пустая → null), `StartDate/EndDate : DateOnly?`, `State : SprintState` (Planned 0 → Active 1 → Completed 2, назад нет), `StartedAt/CompletedAt`, `SortOrder`. owned `Commitments` — `SprintCommitment(SprintId, TaskId, Kind, StoryPoints?)`; Kind: Committed (на старте) / CarriedOver (уехало при завершении).

- `Create(boardId, name, goal, sortOrder, start?, end?)` → всегда Planned.
- `Rename` — работает **и у завершённого** (единственное, что можно); `SetGoal`/`SetDates` — `EnsureNotCompleted` → InvalidOperationException; `SetDates`: end ≤ start → ArgumentException; у Active обе даты обязательны.
- `Start(start, end, tasks, utcNow)` — только из Planned; end > start; снимает `Committed`-обязательства по `task.StoryPoints` текущим составом (оценки потом могут поменять — отчёт считает «взято» по снимку).
- `Complete(openTasks, moveOpenTo, utcNow)` → `IReadOnlyList<TaskItem>` (переехавшие — хендлеру для журнала): только из Active; `moveOpenTo` — другой незавершённый спринт того же проекта или null (бэклог), иначе InvalidOperationException; пишет `CarriedOver` и зовёт `task.SetSprint(moveOpenTo)`. «Не больше одного Active» — Application + частичный unique-индекс в БД.

### Milestone (`Entities/Milestone.cs`)

`Name` ≤80 (уникальность — Application + unique в БД), `Description` ≤2000, `TargetDate?` (прошедшая допустима), `State : MilestoneState` (Open/Closed, reopen возможен), `SortOrder`, `_sharedBoardIds` (≤`MaxSharedBoards` = 20). `Create(boardId, name, description, targetDate, sortOrder)`. `ShareWith(ids)` — владелец и дубли отбрасываются, >20 → ArgumentException. `Close(utcNow)`/`Reopen()` — повтор → InvalidOperationException. `IsAvailableIn(boardId)` — владелец или общий. Закрытая веха принимает только уже бывшие в ней задачи (проверка в `TaskItem.SetMilestone`).

### TaskLink (`Entities/TaskLink.cs`)

Отдельная сущность (задачи могут быть в разных проектах). Поля: `Id`, `SourceTaskId`, `TargetTaskId`, `Type : TaskLinkType` (Blocks 0 / Duplicates 1 / RelatesTo 2 / Clones 3 / SplitFrom 4), `CreatedById`, `CreatedAt`. Единственная точка создания — `Create(source, target, type, createdById)`: Empty id → ArgumentException; связь на себя → InvalidOperationException; `RelatesTo` **упорядочивает концы** (меньший Guid — источник), иначе A→B и B→A были бы двумя записями под unique `(Source, Target, Type)`. Хелперы: `OtherTaskId(taskId)`, `IsOutwardFor(taskId)` (для «блокирует/заблокирована»). Удаление — физическое; след — журнал обеих задач (`LinkAdded/LinkRemoved`).

### TaskComment (`Entities/TaskComment.cs`)

`Body` — Markdown, Trim, непустое, ≤`BodyMaxLength` = 10 000. `Create(taskId, authorId, body, mentions)` — mentions уже разрешены (UserId), дубли отбрасываются, Empty id упоминания → ArgumentException. `Edit(body, mentions)` → bool: тот же текст — no-op без `EditedAt`. `TransferTo(taskId, sourceCode)` — при слиянии: в начало тела «_из PROJ-12_», при превышении лимита хвост обрезается. owned `Mentions` (`TaskCommentMention`: CommentId+UserId). Удаление физическое, след — `CommentDeleted` в журнале.

### TaskActivity (`Entities/TaskActivity.cs`)

Append-only журнал: мутаций нет, только статические фабрики по типу (`Created`, `TitleChanged`, `DescriptionChanged`, `StatusChanged`, `AssigneeChanged`, `DueDateChanged`, `StartDateChanged`, `PriorityChanged`, `TypeChanged`, `StoryPointsChanged`, `EstimateChanged`, `ParentChanged`, `ChildAdded`, `ChildRemoved`, `LinkAdded/LinkRemoved`, `ChecklistChanged`, `SprintChanged`, `MilestoneChanged`, `TeamChanged`, `CustomFieldChanged`, `CreatedByRecurrence`, `Merged`, `Split`, `Moved`, `CommentAdded/CommentDeleted`, `AttachmentAdded/AttachmentRemoved`). Форматы `OldValue`/`NewValue` (string?): Guid — строкой, даты — `yyyy-MM-dd` (`DateFormat`), приоритет — число enum'а строкой, чек-лист — «3/5», связь — вид со стороны задачи (`Blocks` / `Blocks:in`), вложение — в `NewValue` имя файла, в `OldValue` id (запись переживает удаление файла). `FromSource(source, url)` — пометка источника один раз после создания («PR #42», «коммит a1b2c3d»); `Source` ≤100 (`SourceMaxLength`), `SourceUrl` >1000 символов → null.

### Attachment (`Entities/Attachment.cs`)

Файл принадлежит **задаче** (комментарий ссылается текстом); мутаций нет, только `Create` и `Relocate`. `Create(taskId, boardId, fileName, contentType, sizeBytes, contentHash, uploadedById, width?, height?)`: Empty id → ArgumentException; `sizeBytes <= 0` → ArgumentOutOfRangeException; `contentHash` ровно 32 байта (SHA-256); `FileName` ≤255 после `Sanitize` (последний сегмент пути, без управляющих символов, trim); `ContentType` ≤100, пустой → `application/octet-stream`; `Width`/`Height` — пара или null (одинокая сторона бесполезна). `StorageKey` = `attachments/{boardId}/{taskId}/{id}{ext}` — **имя файла в ключ не входит** (кириллица/«../»); расширение ≤16 символов из букв/цифр, иначе ключ без расширения. `Relocate(taskId, boardId)` → прежний ключ (при слиянии/переносе; объект копирует хендлер до транзакции, старый удаляет после коммита). Статики: `BoardPrefix(boardId)`, `TaskPrefix(boardId, taskId)` — каскадное удаление по префиксу, уносит и мусор незавершённых загрузок.

### Git-интеграция (`Entities/GitIntegration/`)

- **GitHostConnection** (`GitHostConnection.cs`): `Provider : GitProvider` (GitHub 0 / GitLab 1 / Gitea 2 / Forgejo 3), `Name` ≤80, `BaseUrl?` ≤500 (self-hosted; у GitHub.com null), `AuthKind : GitAuthenticationKind` (Token 0 / GitHubApp 1), `SecretProtected` — токен или PEM-ключ GitHub App, **зашифрованный** (IDataProtector; домен видит непрозрачную строку), `AppId?`/`InstallationId?` (long). `Create(...)`: не-GitHub без `baseUrl` → ArgumentException; GitHubApp не для GitHub → ArgumentException. `Update(name, baseUrl, secretProtected?)` — смена токена сбрасывает результат проверки; `SetApp(appId, installationId)` — положительные Id, иначе ArgumentException, тоже сбрасывает проверку; `MarkChecked(login, error, utcNow)` — `LastError` ≤500. `NormalizeUrl(url)` (статик) — только http(s), ≤500, без хвостового «/».
- **GitRepository** (`GitRepository.cs`): `ExternalId` (Id у хостинга строкой), `FullName` (org/repo) ≤`NameMaxLength` = 300, `WebUrl`, `DefaultBranch` (по умолчанию "main"), `WebhookId?`, `WebhookSecretProtected`, `IsActive`, `SyncState : GitWorkspaceSyncState` (Pending/Syncing/Ready/Failed), `LastSyncedCommit` (regex `^[0-9a-fA-F]{7,128}$`, lower), `LastSyncError` ≤1000. `Create(connectionId, externalId, fullName, webUrl, defaultBranch?, webhookSecretProtected)`; `SetDefaultBranch` — сбрасывает состояние синхронизации; `Deactivate()` (связи задач **остаются**); `Reactivate(newSecret)` — новый секрет, WebhookId = null; `StartSync()` (параллельная синхронизация → InvalidOperationException); `CompleteSync(commit)` / `FailSync(error)`.
- **GitRepositoryBoard** (`GitRepositoryBoard.cs`): owned Board. PK (RepositoryId, BoardId). `OnPullRequestOpenedStatusId?`/`OnPullRequestMergedStatusId?` — автопереходы (null — выключено), `SmartCommits` (смарт-коммиты в ветку по умолчанию), `CommentOnPullRequests` (комментарий в новом PR). `Configure(...)` — принадлежность статусов проекту проверяет хендлер. Смысл привязки: коды задач связываются **только в привязанных проектах** (иначе «fix WEB-12» из публичного репо прицепился бы к приватному проекту).
- **GitDevelopmentLink** (`GitDevelopmentLink.cs`): `Kind : GitDevelopmentLinkKind` (Branch/Commit/PullRequest), `ExternalId` (sha/номер PR/имя ветки) ≤255, `Url` (trim ≤1000), `Title` ≤500 (недоверенный текст — показывается как текст), `State : GitDevelopmentLinkState?` (Open/Draft/Merged/Closed), `AuthorLogin?` ≤100, `AuthorUserId?`, `SourceBranch?`/`TargetBranch?`, `OccurredAt`/`UpdatedAt`, `Note?` ≤500 («что Flow не сделал: автопереход не разрешён workflow…»). `Create(taskId, repositoryId, kind, externalId)`; `Apply(...)` — свежие данные события; unique в БД `(TaskId, RepositoryId, Kind, ExternalId)`.
- **GitIntegrationJob** (`GitIntegrationJob.cs`): очередь доставок. `DeliveryId` ≤100, `Event` ≤60, `Payload` jsonb (нормализованное событие, не исходный push), `Status : GitIntegrationJobStatus` (Pending/Done/Failed/Ignored), `MaxAttempts` = 8. `Create(...)`: payload null → сразу Ignored. `CreateBackfill(repositoryId)` — событие `flow:backfill` (дозагрузка истории, тот же воркер). `Postpone(until, reason)` — только Pending, без траты попытки (лимит запросов хостинга); `Retry(utcNow)` — только Failed, `Attempts = 0`; `MarkDone()`; `MarkFailed(error, utcNow)` — backoff `min(300, 5·2^(Attempts-1))` секунд, после 8-й попытки → Failed.
- **GitIntegrationBot** (`GitIntegrationBot.cs`): `Id = 00000000-0000-0000-0000-00000000f10b` (фиксированный), `Username = "flow-bot"`; `Create()` — `User.CreateWithId` + `Deactivate()` (профиль без учётки, в workflow — роль Member).

### TaskTemplate (`Entities/TaskTemplate.cs`)

Отдельный агрегат проекта. `Name` ≤80 (уникальность в проекте — Application), `TitlePattern` ≤500 (`{date}` → дд.мм.гггг UTC, `{n}` → `UsageCount + 1`; рендер — `RenderTitle(DateOnly)`), `TypeId?` (FK SetNull; свой/не архивный — проверяет Application), `Priority`, `Description` ≤20000, `CustomFieldsJson` (как у задачи; пишет `SetCustomFields(IReadOnlyDictionary<Guid, JsonNode>)`), `_checklist` — `List<string>` (≤100 пунктов, каждый ≤500), `SubtasksJson` — jsonb `TaskTemplateSubtask(Title ≤500, TypeId?, Checklist)` (record; ≤`MaxSubtasks` = 20). `Create(boardId, name, titlePattern, createdById, sortOrder)`, `Rename`, `SetTitlePattern`, `SetDefaults(typeId, priority, description)` (неизвестный priority → ArgumentOutOfRangeException), `SetChecklist`, `SetSubtasks`, `SetSortOrder`, `MarkUsed()` (UsageCount++). Каждый сеттер двигает `UpdatedAt` (`Touch`).

### CustomFieldDefinition (`Entities/CustomFieldDefinition.cs`)

Часть агрегата Board. `Key` — `^[a-z][a-z0-9_]{1,29}$`, **неизменяем** (по нему FQL `cf.<key>`); `Name` ≤60 (уникально без учёта регистра — Board); `Type : CustomFieldType` (Text 0 / LongText 1 / Number 2 / Date 3 / Select 4 / MultiSelect 5 / User 6 / Checkbox 7 / Url 8) — **не меняется**; `Options` — owned `CustomFieldOption(Guid Id, Label ≤60, Color? #RRGGBB)`: ≥1 и ≤100 (`MaxOptions`), метки уникальны без учёта регистра, Id варианта хранит значение задачи — переименование его не трогает; `IsRequired`, `TaskTypeIds` (пусто — все типы), `SortOrder`, `IsArchived` (удаления нет). `AppliesTo(taskTypeId)` = не архивное И (пусто или содержит тип). Валидация значений — **`CustomFieldValidator.Validate(field, JsonElement)`** (чистая функция): Text ≤500, LongText ≤10000, Url ≤2000 http(s), Date «yyyy-MM-dd», Select/MultiSelect — Id существующего варианта строкой (MultiSelect — массив с Distinct), User — Guid, Checkbox — bool, Number — decimal; пустая строка/пустой список → **null = «очистить»**; `JsonOptions` — `UnsafeRelaxedJsonEscaping` (кириллица в журнале читается). «Пользователь существует и активен» — Application.

### TaskRecurrence + RecurrenceRule

**TaskRecurrence** (`TaskRecurrence.cs`): одно правило на задачу-образец; owned `TaskRecurrenceOccurrence` (PK RecurrenceId+OccursOn, `TaskId?` SetNull — идемпотентность и защита от возврата удалённой копии). Поля: `Rule : RecurrenceRule`, `StartsOn`, `EndsOn?`, `LeadDays` 0…60 (`MaxLeadDays`), `DueOffsetDays?` 0…365 (`MaxDueOffsetDays`), `CopyAssignee`, `CopyChecklist`, `IsActive`, `CreatedById`, `GeneratedUntil?`, `LastError?` ≤500. `Create(template, createdById, rule, startsOn, endsOn, leadDays, dueOffsetDays, copyAssignee, copyChecklist)`; `Update(...)` — end < start / диапазоны → ArgumentException; `Resume(actorId)` (берёт автора возобновления себе), `Pause(reason)`, `RecordError`. `DueDates(today)` — даты `(max(StartsOn, today−CatchUpDays=7, GeneratedUntil+1), min(today+LeadDays, EndsOn)]`; `NextDates(today, count)` — превью; `MarkGenerated(until)` — только вперёд, сбрасывает LastError.

**RecurrenceRule** (`RecurrenceRule.cs`) — value object (EF complex type, колонки Rule* в TaskRecurrences): `Frequency` (Daily/Weekly/Monthly/Yearly), `Interval` 1…99, `WeekDays` — битовая маска по DayOfWeek (бит 0 — воскресенье; 0 — день недели даты начала), `MonthDay?` 1…31 или −1 (`LastDayOfMonth`). `Create(...)` валидирует; `Occurrences(startsOn, from, to)` — даты в окне; интервал считается **от даты начала** (недели с понедельника); день месяца длиннее месяца / 29 февраля — сдвигается на последний день месяца.

### Шаблоны проектов (`Templates/`)

**BoardBlueprint** (`Templates/BoardBlueprint.cs`) — record-чертёж конфигурации без задач и Id (`Version` = `CurrentVersion` = 1, `SampleTasks` ≤`MaxSampleTasks` = 50). Состав: `BlueprintStatus(Key, Name, Type?, IsInitial, IsFinal, WipLimit?)`, `BlueprintTransition(From?, To, Name?, MinRole?, RequireAssignee/ChildrenDone/ChecklistDone, RequireFieldKeys?, TypeKey?)`, `BlueprintTaskType(Key, Name, Kind, IsDefault, OwnWorkflowMode?)`, `BlueprintField(Key, Name, Type, Options?, IsRequired, TypeKeys?)`, `BlueprintScreen(TypeKey?, Context, Fields)`, `BlueprintScreenField(Field, Required, Section?)` (поле — «system:имя» или «custom:ключ»). `Validate()`: статусы непусты, **ровно один** initial (не финальный), ≥1 final, ключи статусов/типов/полей уникальны, если типы есть — ровно один default, образцов ≤50. `[Flags] BlueprintParts` (Statuses/Workflow/Types/Fields/Screens/All), `BlueprintStatusResult(StatusIds, Removals)`.

**BuiltInBoardTemplates** (`Templates/BuiltInBoardTemplates.cs`): 4 встроенных шаблона в коде (в БД не лежат), постоянные Id `0f10a000-…-00000000000{1..4}`: **«Простой»** (4 статуса DefaultStatuses, Free, дефолтные типы), **«Kanban»** (Бэклог/К работе WipLimit 10/В работе 5/Проверка 3/Готово final), **«Scrum»** (4 типа без «Ошибка», экран Detail), **«Баг-трекер»** (Restricted: Новая→Подтверждена→В работе (RequireAssignee)→Исправлена→Проверена; «Отклонить» — «из любого»; 2 типа; 3 поля — Окружение/Шаги/Серьёзность Select; экран Create). `Find(id)`.

**BoardTemplate** (`Entities/BoardTemplate.cs`) — сохранённый людьми шаблон: `Name` ≤80, `Description` ≤500, `Version` ≥1, `Payload` — JSON-строка чертежа (разбор и апгрейд версий — Application: `Features/Templates/BoardBlueprintJson`). `Create(name, description, createdById, version, payload)`, `Rename`.

### Остальные сущности кратко

- **BoardMember** (`BoardMember.cs`): PK (BoardId, UserId), `Role : ProjectRole`, `PermissionSetId?` (свой набор прав; `Role` тогда — базовая роль набора), `AddedById`. `Create` (Empty id → ArgumentException, неизвестная роль → ArgumentException), `ChangeRole(role, permissionSetId?)` → bool (no-op при равенстве). Итоговая роль — **максимум** из роли по умолчанию (`Board.DefaultRole` потолок, `UserRole.ToProjectRole()`) и участия; скрытый проект (`Visibility = Private`) не виден без участия или глобальных Admin/Owner — это Application.
- **Group / GroupMember / BoardGroup** (`Group.cs`): `Group.Name` ≤80 (уникальность — Application), `Description` ≤500, `IsTeam` (команда — та же группа с флагом; `TaskItem.TeamId` ссылается на неё; снятие флага задачи не трогает). `GroupMember` — PK (GroupId, UserId); деактивированный остаётся (история). `BoardGroup` — PK (BoardId, GroupId), `Role`, `PermissionSetId?`; роль группы в проекте получает каждый участник, если она выше прочих.
- **PermissionSet** (`PermissionSet.cs`): `Name` ≤60, `Description` ≤300, `BaseRole : ProjectRole` (место на лестнице; после создания не меняется), `Permissions` — **ViewProject всегда добавляется** (`Update`), неизвестное право → ArgumentException. Встроенные наборы — сами 4 роли, в коде, не редактируются (Application).
- **Dashboard / DashboardWidget** (`Dashboard.cs`): `Dashboard.Name` ≤80, `Visibility : SavedFilterVisibility` (Private/Shared), `IsDefault` (у владельца один — следит хендлер), owned виджеты ≤`MaxWidgets` = 30. `AddWidget` без координат ищет первое свободное место (`FreeSlot`, перебор сверху вниз); `IsVisibleTo(userId)`. `DashboardWidget`: сетка 12 колонок — `X` 0…11, `W` 1…12 (X+W ≤ 12), `Y` ≥0, `H` 1…8 (`MaxHeight`), `Title` ≤80, `Config` — JSON-объект ≤20000 (`Update` проверяет `{` в начале); `WidgetType` 0–6 (TaskList/Counter/Breakdown/CreatedVsClosed/SprintBurndown/MilestoneProgress/Markdown). Данные виджета считаются правами смотрящего (Application).
- **SavedFilter** (`SavedFilter.cs`): `Name` ≤80, `Query` ≤4000 (правильность FQL — Application), `View` (по умолчанию "list"), `Visibility`; `IsVisibleTo(userId)` = свой или Shared. `SavedFilterStar` — избранное (PK FilterId+UserId). Дашборд хранит запросы, а не задачи — приватный проект не раскрывается.
- **TaskScreen / ScreenField / ScreenFields** (`TaskScreen.cs`): `ScreenContext` (Create/Detail); `ScreenField(Field, Required, Section? ≤40)`; `ScreenFields.System` — 14 имён (type, parent, sprint, milestone, priority, assignee, team, start, due, estimate, description, checklist, links, attachments), `OnCreate` = {type, priority, assignee, description}, `Label(name)` — русские подписи, `Default(board, typeId, context)` — встроенный экран (системные + все применимые неархивные поля).
- **TaskCodeAlias** (`TaskCodeAlias.cs`): PK = `Code`, `TaskId`, `CreatedAt`. `Create(code, taskId)`; `Repoint(taskId)` — переназначить после переноса. Прежний код продолжает находить задачу (Application: `GetByCodeAsync`).
- **Status** (`Status.cs`): `Name` ≤100 (`NameMaxLength`), `SortOrder`, `IsInitial`, `IsFinal`, `Type : StatusType?` (NotStarted 0 / InProgress 1 / InReview 2 / Done 3 — общий ключ фильтров), `WipLimit?` (1…`MaxWipLimit` = 999, мягкий — только подсветка), `GraphX?`/`GraphY?` (≤`MaxGraphCoordinate` = 5000; null — автораскладка). Все мутаторы `internal` — только через Board.
- **TaskType** (`TaskType.cs`): `Name` ≤50, `Kind : TaskTypeKind` (Epic 0 / Story 1 / Task 2 / Bug 3 / Subtask 4), `SortOrder`, `IsDefault`, `IsArchived`, `OwnWorkflowMode?`; `Level => Kind.Level()` — 1/2/3/3/4. Мутаторы `internal`.
- **Workflow.cs**: `WorkflowMode` (Free/Restricted); `TransitionConditions` (record: MinRole?, RequireAssignee, RequireChildrenDone, RequireChecklistDone, RequireFields?); `StatusTransition` — `Name` ≤60, `TaskTypeId?` (null — workflow проекта), `FromStatusId?` (null — «из любого»), `ToStatusId`, условия; `TransitionSpec` — как присылает редактор; `TransitionContext(ActorRole, HasAssignee, ChildrenDone, ChecklistDone, FilledFields?)` — приносит хендлер; `TransitionCheck(Allowed, Reasons)` + `Ok`/`Denied(...)`.
- **Board.Visibility** (`BoardVisibility.cs`): Open 0 / Private 1. **UserRole** (0–4): Reader/Member/Developer/Admin/Owner — порядок = сила, сравнивать `>=`. **UserStatus**: Invited 0 / Active 1 / Deactivated 2. **TaskPriority** (0–4): None/Low/Medium/High/Critical. **TaskView** (0–5): List/Board/Tree/Backlog/Calendar/Roadmap. **UserLinkType** (0–6) + `UserLink`: URL — абсолютный http/https ≤500.

## Инварианты и правила (сводка)

Носитель — метод, указанный в скобках. Все нарушения — `ArgumentException` (вход) или `InvalidOperationException` (состояние), если не указано иное.

### Справочник enum'ов домена (значения хранятся в БД как int — только дописывать в конец)

| Enum | Файл | Значения |
|---|---|---|
| StatusType | `StatusType.cs` | NotStarted 0, InProgress 1, InReview 2, Done 3 |
| TaskTypeKind | `TaskTypeKind.cs` | Epic 0, Story 1, Task 2, Bug 3, Subtask 4 (+`Level()`: 1/2/3/3/4) |
| TaskPriority | `TaskPriority.cs` | None 0, Low 1, Medium 2, High 3, Critical 4 |
| TaskView | `TaskView.cs` | List 0, Board 1, Tree 2, Backlog 3, Calendar 4, Roadmap 5 |
| TaskLinkType | `TaskLinkType.cs` | Blocks 0, Duplicates 1, RelatesTo 2, Clones 3, SplitFrom 4 |
| TaskActivityType | `TaskActivityType.cs` | Created 0 … TeamChanged 27 (Created, TitleChanged, DescriptionChanged, StatusChanged, AssigneeChanged, DueDateChanged, CommentAdded, CommentDeleted, AttachmentAdded, AttachmentRemoved, PriorityChanged, StartDateChanged, StoryPointsChanged, EstimateChanged, TypeChanged, ParentChanged, ChildAdded, ChildRemoved, LinkAdded, LinkRemoved, ChecklistChanged, SprintChanged 21, MilestoneChanged 22, CustomFieldChanged 23, Merged 24, Split 25, Moved 26, TeamChanged 27) |
| UserRole | `UserRole.cs` | Reader 0, Member 1, Developer 2, Admin 3, Owner 4 (порядок = сила, сравнение `>=`) |
| UserStatus | `UserStatus.cs` | Invited 0, Active 1, Deactivated 2 |
| UserLinkType | `UserLinkType.cs` | GitHub 0, GitLab 1, Telegram 2, LinkedIn 3, Website 4, Other 5, Gitea 6 |
| BoardVisibility | `BoardVisibility.cs` | Open 0, Private 1 |
| SidebarMode | `SidebarMode.cs` | Auto 0, Expanded 1, Collapsed 2 |
| StartPage | `StartPage.cs` | Projects 0, Tasks 1, MyTasks 2, Dashboard 3 |
| ProjectRole | `ProjectRole.cs` | Viewer 0, Member 1, Developer 2, Admin 3 (+`ToProjectRole()`) |
| ProjectPermission | `ProjectPermission.cs` | ViewProject 0 … WriteGit 17 (CreateTask 1, EditOwnTask 2, EditAnyTask 3, AssignAnyone 4, Comment 5, Attach 6, DeleteAnyComment 7, DeleteAnyAttachment 8, ManageConfig 9, ManageMembers 10, RenameProject 11, DeleteProject 12, ManageSprints 13, ManageMilestones 14, ManageGit 15, ManageTaskTemplates 16, WriteGit 17) |
| WorkflowMode | `Workflow.cs` | Free 0, Restricted 1 |
| CustomFieldType | `CustomFieldDefinition.cs` | Text 0, LongText 1, Number 2, Date 3, Select 4, MultiSelect 5, User 6, Checkbox 7, Url 8 |
| SprintState / SprintCommitmentKind | `Sprint.cs` | Planned 0, Active 1, Completed 2 / Committed 0, CarriedOver 1 |
| MilestoneState | `Milestone.cs` | Open 0, Closed 1 |
| SavedFilterVisibility | `SavedFilter.cs` | Private 0, Shared 1 |
| WidgetType | `Dashboard.cs` | TaskList 0, Counter 1, Breakdown 2, CreatedVsClosed 3, SprintBurndown 4, MilestoneProgress 5, Markdown 6 |
| ScreenContext | `TaskScreen.cs` | Create 0, Detail 1 |
| RecurrenceFrequency | `RecurrenceRule.cs` | Daily 0, Weekly 1, Monthly 2, Yearly 3 |
| GitProvider | `GitIntegration/GitIntegrationEnums.cs` | GitHub 0, GitLab 1, Gitea 2, Forgejo 3 |
| GitAuthenticationKind | там же | Token 0, GitHubApp 1 |
| GitDevelopmentLinkKind / GitDevelopmentLinkState | там же | Branch 0, Commit 1, PullRequest 2 / Open 0, Draft 1, Merged 2, Closed 3 |
| GitIntegrationJobStatus | там же | Pending 0, Done 1, Failed 2, Ignored 3 |
| GitWorkspaceSyncState | `GitIntegration/GitWorkspaceSyncState.cs` | Pending 0, Syncing 1, Ready 2, Failed 3 |

Правило хранения (комментарии к enum'ам): значения — порядковые, «только дописывать в конец»; `SearchSourceType` в Shared стартует с 1 (0 не используется).

### Машины состояний (по коду)

- **User.Status**: `Invited` — при создании; `Active` — после первого входа (`MarkActive`, вызывается на каждом GET /users/me); `Deactivated` — только `Deactivate()` (Owner нельзя); обратно — только `Activate()` (не в Invited).
- **Sprint.State**: `Planned` → `Start()` → `Active` → `Complete()` → `Completed`; переходов назад нет (`EnsureNotCompleted` блокирует всё кроме Rename).
- **Milestone.State**: `Open` ↔ `Closed` (`Close`/`Reopen`; повтор — InvalidOperationException).
- **GitWorkspaceSyncState** (репозиторий): `Pending` → `StartSync()` → `Syncing` → `CompleteSync` → `Ready` или `FailSync` → `Failed`; `SetDefaultBranch` возвращает в `Pending`. На приём вебхуков не влияет (комментарий в коде).
- **GitIntegrationJob.Status**: `Pending` → `MarkDone` → `Done`; ошибка → `MarkFailed` (Pending обратно с backoff до 8-й попытки, затем `Failed`); `Failed` → `Retry` → `Pending` (попытки с нуля); доставка без payload при создании → `Ignored`.
- **Board.WorkflowMode / TaskType.OwnWorkflowMode**: Free ↔ Restricted; свой режим типа снимается `ResetTypeWorkflow` (переходы типа удаляются).

### Инварианты

1. **Board.Key** — `^[A-Z][A-Z0-9]{1,9}$`, lower→upper при входе (`Board.ValidateKey`).
2. **Ровно один начальный статус; ≥1 финальный; initial не final** (`Board.AddStatus/SetInitialStatus/SetStatusFinal/RemoveStatus`).
3. **Имена статусов, типов, полей уникальны в проекте без учёта регистра** (`Board.EnsureStatusNameFree/EnsureTaskTypeNameFree/EnsureCustomFieldNameFree`); в БД — unique-индексы (Infrastructure).
4. **Ровно один тип по умолчанию; дефолтный не архивируется; архивный не дефолтный** (`Board.AddTaskType/SetDefaultTaskType/SetTaskTypeArchived`).
5. **Перестановка статусов** выдаёт SortOrder выше текущего максимума (`Board.ReorderStatuses`) — unique `(BoardId, SortOrder)` переживает обмен значений.
6. **Уровни иерархии**: Epic 1 < Story 2 < Task/Bug 3 < Subtask 4 (`TaskTypeKind.Level()`); родитель строго выше (`TaskItem.SetParent/ChangeType`) — циклы невозможны по построению.
7. **Workflow**: Restricted — только переходы графа (`Board.CheckTransition`); в Restricted нет тупиков нефинальных статусов (`Board.DeadEnds`, проверяет `SetWorkflow`); переход в себя запрещён; пары (from,to) уникальны; Admin/Owner граф не обходят.
8. **Создание в не-initial статус (Restricted)** — только через переход «из любого» (`Board.CreateTask`).
9. **Rank**: формат — `FractionalIndex.Validate`; unique `(BoardId, Rank)` в БД; конфликт — Infrastructure (`RankConflictException`, retry в Application); смена ранга `UpdatedAt` не двигает.
10. **Спринт**: Planned→Active→Completed без отката (`Sprint.Start/Complete`); завершённый принимает только Rename; в завершённый спринт задачу не кладут (`TaskItem.SetSprint`); Active — не больше одного (Application + частичный unique-индекс).
11. **Веха**: в закрытую новые задачи не добавляют (`TaskItem.SetMilestone`); общая — ≤20 проектов (`Milestone.ShareWith`).
12. **TaskLink**: нет связи на себя; RelatesTo упорядочен (`TaskLink.Create`); unique `(Source, Target, Type)` в БД.
13. **Оценки**: SP 0…999.9 шаг 0.1 (`TaskItem.SetStoryPoints`); минуты 0…479 520 (`SetEstimate`); чек-лист ≤100 (`AddChecklistItem`), пункт ≤500 (`TaskChecklistItem.ValidateText`).
14. **Даты**: начало ≤ срок (`TaskItem.SetSchedule`); прошедшие даты допустимы; у активного спринта обе даты (`Sprint.SetDates`).
15. **Пользовательские поля**: Key неизменяем и уникален; Type не меняется; значение — только `CustomFieldValidator.Validate`; обязательное не очищается (`TaskItem.SetCustomField`); обязательные проверяются при создании и смене типа (`Board.MissingRequiredFields`, вызывается Application).
16. **Экраны**: на Create — только заполняемые при создании поля (`Board.SetScreen`, `ScreenFields.OnCreate`); дублей полей нет; неизвестное поле — отказ.
17. **Повторы**: интервал 1…99, LeadDays 0…60, DueOffsetDays 0…365, догон не старше 7 дней (`RecurrenceRule.Create`, `TaskRecurrence.Update/DueDates`); идемпотентность — PK вхождения.
18. **Git**: токен/секреты только зашифрованные; GitHubApp — только GitHub; адрес только http(s) (`GitHostConnection.Create/NormalizeUrl`); коммит — hex 7…128 (`GitRepository.CompleteSync`); доставка — 8 попыток, backoff 5 с→5 мин (`GitIntegrationJob.MarkFailed`), 429 — `Postpone` без траты попытки; коды задач связываются только в привязанных проектах (`GitRepositoryBoard`).
19. **Attachment**: хеш ровно 32 байта; имя файла не в ключе S3; дубль в задаче — unique `(TaskId, ContentHash)` в БД (Application ловит 409).
20. **User**: username/email — lower + regex/проверки; Owner не деактивируется (`User.Deactivate`); Deactivated не оживляется `MarkActive` — только `Activate`.

## Value objects и утилиты

- **TaskCode** (`TaskCode.cs`) — record `"{KEY}-{N}"`; `Create(boardKey, number ≥1)`; `FromValue(value)` — для EF value converter; в БД хранится строкой.
- **FractionalIndex** (`Ranking/FractionalIndex.cs`) — дробный индекс ручного порядка (порт алгоритма Дэвида Гринспена). Ключ = целая часть переменной длины (первый символ задаёт длину: `'a'` — 2 символа … `'z'` — 27; заглавные — отрицательные: `'Z'` — 2 … `'A'` — 27) + дробная часть **без хвостового нуля**. Base-62 в порядке ASCII (`Digits = "0123456789ABC…xyz"`); сравнение — **только ординально** (в Postgres колонка `COLLATE "C"`, иначе порядок ключей ломается). `First = "a0"`; `Between(a?, b?)` — ключ строго между (или за краями); `Sequence(a?, count)` — подряд; `Validate` — не пустой, не зарезервированный `SmallestInteger` (`"A"` + 26 нулей), только Digits, дробная часть не оканчивается на `'0'`; `RebalanceLength = 48` — порог перенумерации. Добавление в конец дешёвое (ключ растёт как логарифм), вставка между соседями меняет одну строку.
- **UserPreferences** (`UserPreferences.cs`) — value object внутри User (EF complex type, колонки `Pref*` в Users): `SidebarMode` (Auto/Expanded/Collapsed), `StartPage` (Projects/Tasks/MyTasks/Dashboard), `TasksPageSize` — только из `AllowedTasksPageSizes` = {10, 25, 50, 100}, `TasksView`; `Default` = Auto/Projects/100/List; `With(...)` — PATCH-копия; `SameAs` — для no-op в `ChangePreferences`.
- **RecurrenceRule** — см. выше (complex type `TaskRecurrence`).
- **CustomFieldValidator** — чистая функция нормализации значений полей; `JsonOptions` с `UnsafeRelaxedJsonEscaping`.
- **ScreenFields** — каталог системных имён и подписей (используется Board и клиентом через DTO).
- **ProjectRoleExtensions.ToProjectRole** — Reader→Viewer, Member→Member, Developer→Developer, Admin/Owner→Admin.
- **DefaultStatuses / DefaultTaskTypes** — переиспользуемые пресеты засева.

## Flow.Shared — контракты и DTO

Чистая библиотека без зависимостей; всё в `Contracts/<Area>/`. Area-папок 12: About, Agents, Attachments, Boards, CustomFields, Dashboards, Filters, GitIntegration, Milestones, Search, Sprints, Tasks, Users. Формат: `sealed record` (позиционные, с хвостовыми значениями по умолчанию — старые клиенты и тесты не ломаются), комментарии документируют семантику полей.

- **Зеркала enum'ов** (значения = порядковые, «только дописывать»): `Tasks/TaskPriority.cs`, `Tasks/TaskActivityType.cs`, `Tasks/TaskLinkType.cs`, `Tasks/TaskSortField.cs`, `Boards/StatusType.cs`, `Boards/TaskTypeKind.cs`, `Boards/ProjectRole.cs`, `Boards/ProjectPermission.cs`, `Boards/WorkflowContracts.cs` (WorkflowMode), `Boards/BoardVisibility.cs`, `Users/UserRole.cs`, `Users/UserStatus.cs`, `Users/UserLinkType.cs`, `Users/SidebarMode.cs`, `Users/StartPage.cs`, `Users/TaskView.cs`, `CustomFields/CustomFieldContracts.cs` (CustomFieldType), `Sprints/SprintContracts.cs` (SprintState), `Milestones/MilestoneContracts.cs` (MilestoneState), `Dashboards/DashboardContracts.cs` (WidgetType), `Search/SearchSourceType.cs` (1–6: Task/Comment/Board/User/Attachment/Development), `Search/SearchMode.cs`, `GitIntegration/GitContracts.cs` (GitProvider и др.), `Tasks/TaskRecurrenceContracts.cs` (RecurrenceFrequency), `Boards/ScreenContracts.cs` (ScreenContext).
- **Ключевые DTO**: `Tasks/TaskResponse.cs` — TaskResponse (Id, BoardId, Code, Title, Description?, StatusId, AssigneeId?, CreatedAt, CreatedById?, DueDate?, CommentCount, TypeId, Priority, StartDate?, StoryPoints?, EstimateMinutes?, UpdatedAt, ParentId?, ChildCount, ChildDoneCount, BlockedByCount, ChecklistDone/Total, SprintId?, MilestoneId?, CustomFields?, PullRequestState?, TeamId?) + TaskCalendarResponse. `TaskListResponse` — **Total** (весь отбор без фильтра статуса) и **Matched** (со всеми фильтрами; по нему страницы). `BoardResponse` — TaskCount/NextTaskNumber (анти-N+1), Statuses, TaskTypes (включая архивные), DefaultRole?, Visibility, WorkflowMode, DoneColumnDays, CustomFields?, Screens?. `Users/UserResponse` — Role/Status из БД (не из токена), IsActive производный. Запросы — PATCH-семантика: `UpdateTaskRequest` (null — не трогать), `CreateTaskRequest` (+`TemplateId`, `AssigneeId`, `CustomFields`), `RankTaskRequest(AfterId, BeforeId, StatusId?, SprintId?, ToBacklog)` (хотя бы один сосед; ключ считает сервер).
- `Agents/*` — контракты агентских эндпоинтов (AgentTestRequest/Response, TaskRequirementsRequest/Response + TaskRequirementsRepository) — в AGENTS.md не описаны, фактическая папка кода.
- **Workflow-контракты** (`Boards/WorkflowContracts.cs`, прочитано построчно): `WorkflowResponse(BoardId, Mode, Transitions, DeadEnds, Layout?, TaskTypeId?, Inherited)` — `DeadEnds` — нефинальные статусы без исходящих переходов (клиент подсвечивает их в Restricted; в Free список может быть непустым и не запрещён); `Layout` — позиции узлов графа (`StatusPosition(StatusId, X, Y)`), этап 3D; `Inherited = true` — ответ про workflow проекта, у которого свои переходы снимены. `SetWorkflowRequest(Mode, Transitions, Layout?, TaskTypeId?)`: `Layout = null` — не менять, `[]` — вернуть автораскладку всем; `TaskTypeId` — свой workflow типа (этап 3E). `TransitionConditionsDto` — зеркало доменного `TransitionConditions`. `TaskTransitionResponse(StatusId, Allowed, Reasons)` — для `GET /tasks/{id}/transitions` (клиент тускнит недоступные статусы в Restricted до отправки запроса).
- Запросы с PATCH-семантикой (null — не трогать) — соглашение контрактов, подтверждённое комментариями у `UpdateTaskRequest` («заполненные поля меняются, null — не трогать»), `UpdateUserPreferencesRequest` («экран настроек сохраняет каждое поле сразу и шлёт только его») и парами вместе: `SetTaskScheduleRequest(StartDate, DueDate)` — обе даты задаются вместе, null снимает, StartDate позже DueDate — 400. Та же семантика у `UpdateStatusRequest`, `UpdateTaskTypeRequest`, `UpdateUserProfileRequest`, `UpdateSavedFilterRequest`, `UpdateGitBindingRequest` и др.

## Связи с другими слоями

Зависимости csproj (проверено по `ProjectReference`):

| Проект | Ссылается на |
|---|---|
| Flow.Domain | — (чистый) |
| Flow.Shared | — (чистый) |
| Flow.Auth.Contracts | — |
| Flow.Application | Flow.Domain, Flow.Shared, Flow.Auth.Contracts |
| Flow.Infrastructure | Flow.Domain, Flow.Application |
| Flow.Client | Flow.Shared |
| Flow.Auth | Flow.Auth.Contracts |
| Flow.Api | Flow.Application, Flow.Client, Flow.Auth, Flow.Infrastructure, Flow.Shared |

Domain не знает ни о ком; Shared знает ни о ком; Application связывает домен с DTO и границей Auth. EF-маппинг сущностей Domain (конфигурации, value converters, индексы) живёт в Flow.Infrastructure (см. `04-infrastructure.md`); контроллеры и MCP-сервер переводят DTO ↔ команды через IMediator (см. `03`, `05`).

## Как пользоваться страницей

- Правило изменилось в UI → сначала найди его в «Инварианты и правила» (носитель — метод), затем открой подраздел сущности: там сигнатура метода, тип исключения и точные границы (длина, диапазон, regex).
- Новое поле задачи → `TaskItem` + `CustomFieldDefinition` + `CustomFieldValidator` (формы хранения) + экраны (`ScreenFields`, `Board.SetScreen`).
- Новый enum → дописывать в конец (значения в БД), и зеркалом в `Flow.Shared` с тем же значением; маппинг — в `*MappingExtensions` Flow.Application.
- Поведение «между людьми» (последний Owner, уникальность, права) в домене **отсутствует по построению** — ищи его в Flow.Application (`03-application.md`), не трать время на поиск здесь.

## Пробелы

- `src/Flow.Domain` прочитан **полностью** (все файлы `Entities/**`, `Ranking/FractionalIndex.cs`, `Templates/**`; папки `Exceptions` в домене нет — проверено glob'ом).
- Flow.Shared прочитан **выборочно**: построчно — TaskResponse, BoardResponse, UserResponse, TaskListResponse, CreateTaskRequest, UpdateTaskRequest, RankTaskRequest, WorkflowContracts, SearchSourceType, AvatarLimits, ProjectRole, TaskPriority; по имени и XML-комментарию — остальные контракты (полный список records/enums по файлам есть выше, в разделе «Flow.Shared» и карте). Тела `GitContracts.cs`, `DashboardContracts.WidgetConfig`, `BoardTemplateContracts.cs`, `TaskRestructureContracts.cs`, `FqlContracts.cs`, `SprintContracts.cs`, `MilestoneContracts.cs` построчно не читались — при работе с ними открывай исходник.
- Зеркала enum'ов в Shared сверены с доменом выборочно (TaskPriority, ProjectRole, WorkflowMode); остальные приняты по соглашению «значения = порядковые» — при сомнении сверяй с доменным enum'ом.
- Маппинг-классы (`*MappingExtensions`) лежат в Flow.Application — на этой странице только зафиксировано их расположение; их содержимое — на странице `03-application.md`.
