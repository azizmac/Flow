# Flow.Client и Flow.Auth — клиентский интерфейс и Auth-модуль

Проект: H:\Flow (C#/.NET 10, трекер задач). Страница о двух Razor-библиотеках: `src/Flow.Client` — страницы, компоненты и сервисы интерфейса; `src/Flow.Auth` — учётные записи, OIDC и страницы входа. Факты — из прочитанного кода (bin/obj исключены).

# Flow.Client

## Назначение

Библиотека Razor-компонентов (`Microsoft.NET.Sdk.Razor`, `net10.0`, `AddRazorSupportForMvc=false`), **не приложение**: её хостит и рендерит `Flow.Api` в режиме Blazor **InteractiveServer** c намеренно выключенным prerender. Своего `wwwroot` у библиотеки нет — вся статика (app.css, mud-overrides.css, tokens.css, flow.js, flow-editor.js) живёт в `Flow.Api/wwwroot`. Пакеты: `MudBlazor` 9.10.0 (UI-кит) и `Markdig` 1.3.2 (Markdown); из проектов — только `Flow.Shared` (DTO). За данными страницы ходят через `Services/IFlowApi`; реализация (`InProcessFlowApi`) лежит в `Flow.Api` и зовёт `IMediator` в том же процессе, без HTTP. `_Imports.razor` содержит `@attribute [Authorize]` — все страницы библиотеки закрыты. Свой `Program.cs` у библиотеки нет: сервисы регистрирует `DependencyInjection/AddFlowClientServices`, вызываемый хостом.

## Состав

| Папка | Содержимое |
|---|---|
| `Pages/` | 18 страниц (у `Tasks.razor` два `@page`-адреса; `NotFound` без параметров); у части страниц — scoped-стили `.razor.css`. |
| `Components/` | ~110 Razor-компонентов + `FlowIcons.cs` (словарь глифов) + вспомогательные типы: `DsSegment`, `DsTab` (параметры фасадов), `SprintDialogMode`, `TaskRestructureMode` (режимы диалогов). |
| `Services/` | 25 файлов: контракты (`IFlowApi`), состояние circuit'а (`AppState`, `ProjectAccessState`, `UserDirectory`, `TeamDirectory`, `PreferencesState`, `SavedFiltersState`), статические справочники (`Permissions`, `TaskMeta`, `ScreenLayout`, `CustomFieldMeta`, `StatusColors`, `SearchPresentation`, `RecurrenceText`, `GitMeta`, `UserLinks`, `Avatars`, `Ru`, `Passwords`, `FlowTheme`), interop (`BrowserInterop`, `HotkeyService`), события (`AttachmentEvents`), размеры картинок (`AttachmentSizes`), тосты (`ToastService`). |
| `Layout/` | `MainLayout.razor`, `Sidebar.razor`, `AuthLayout.razor`. |
| `Markdown/` | `FlowMarkdown.cs`, `MentionInlineParser.cs`, `AttachmentLinks.cs`, `ExternalLinks.cs`. |
| `editor/` | Исходник редактора (`flow-editor.src.js`), `package.json` (CodeMirror 6 + esbuild), `README.md` — сборка в `Flow.Api/wwwroot/js/flow-editor.js`. |
| `DependencyInjection/` | `FlowClientServiceCollectionExtensions.AddFlowClientServices`. |

csproj-комментарий фиксирует переезд: проект перестал быть приложением и стал библиотекой компонентов — отсюда нет пакетов `…Components.WebAssembly*`, своего `wwwroot` и `index.html` (его заменил `Components/App.razor` хоста); вместо Application-SDK — `FrameworkReference Microsoft.AspNetCore.App`.

## Страницы

Все страницы — в `Pages/`, маршруты из `@page`.

| Страница | Маршрут | Краткое описание |
|---|---|---|
| `Boards.razor` | `/` и `/boards` | «Проекты»: карточки проектов (GET /boards), создание с выбором шаблона, счётчик задач. |
| `Tasks.razor` | `/tasks` и `/boards/{Id:guid}` | «Задачи»: список (MudDataGrid, серверная сортировка и пагинация offset/limit) и виды `?view=list|board|tree|backlog|calendar|roadmap`; фильтры в query-string (`?board=`, `?who=`, `?status=`, `?type=`, `?fql=`, `?filter=`); `/boards/{id}` — то же, что `/tasks?board={id}`; хоткей N и `?task=` — слайдер `TaskDrawer`. |
| `TaskPage.razor` | `/tasks/{Id:guid}` | Карточка задачи: свойства по экрану Detail, вложения, блок «Разработка», `TaskTimeline` (комментарии + журнал). |
| `TaskByCodePage.razor` | `/tasks/{Code}` | Резолв кода задачи — живой или прежний после переноса (`GET /tasks/by-code/{code}`) — и редирект на `/tasks/{id}`. |
| `UsersPage.razor` | `/users` | «Люди»: список с ролями (`RolePicker`, оптимистичная смена), «Новый человек» (N), вкладка «Группы» (`GroupsPanel`). |
| `UserPage.razor` | `/users/{Id:guid}` | Профиль: аватар, данные, роль, username/email, внешние ссылки, пароль; права — `Permissions`. |
| `UserByUsernamePage.razor` | `/u/{Username}` | Короткий адрес упоминания `@username`: редирект на `/users/{id}`. |
| `Search.razor` | `/search` | Выдача гибридного поиска: фильтры по типу/проекту, архив, пагинация; всё состояние в query-string (`q`, `type`, `board`, `archived`, `offset`), кнопка «Точнее» (реранкер). |
| `Settings.razor` | `/settings` | Интерфейс, OpenCode, диагностика поиска, интеграции и наборы прав (Admin+), сведения о системе. |
| [OpenCodeSettings](../../src/Flow.Client/Components/OpenCodeSettings.razor) и [OpenCodeProjectSettings](../../src/Flow.Client/Components/OpenCodeProjectSettings.razor) | `/settings?tab=opencode&boardId={id}` | Настройка общая для проекта. Участники видят текущий выбор, для изменения режима, модели и уровня требуется `ManageGit`. При выборе уровня фиксируется модель. Ссылки из ТЗ, репозиториев и проверки агента сохраняют проект. |
| `MilestonesPage.razor` | `/boards/{Id:guid}/milestones` | «Вехи» проекта: список, создание/правка (`MilestoneDialog`), общий доступ между проектами. |
| `MilestonePage.razor` | `/milestones/{Id:guid}` | Веха: плитки прогресса (SP, задачи, прогноз), задачи по FQL `milestone = "…"`. |
| `SprintReportPage.razor` | `/boards/{BoardId:guid}/sprints/{SprintId:guid}/report` | Отчёт спринта: плитки взято/сделано/не сделано, burndown (`BurndownChart`), таблица задач. |
| `WorkflowPage.razor` | `/boards/{Id:guid}/workflow` | Workflow проекта: режим Free/Restricted, матрица переходов с условиями, SVG-граф (перетаскивание узлов и протягивание переходов через `flow.graphAttach`); `?type=` — workflow типа задачи (`inherited`). |
| `BoardRepositories.razor` | `/boards/{BoardId:guid}/repositories` | «Репозитории проекта»: привязка подключённых репозиториев и автоматизация (автопереходы по PR, смарт-коммиты, комментарий в новом PR). |
| `DashboardsPage.razor` | `/dashboards` | Список дашбордов, создание. |
| `DashboardPage.razor` | `/dashboards/{Id:guid}` | Дашборд: сетка 12 колонок, виджеты; автор перетаскивает и меняет размер через `flow.gridAttach`. |
| `AgentTest.razor` | `/agents/test` | «Проверка агента»: запрос к OpenCode-агенту (`AskAgent`) и ревью требований задачи. |
| `NotFound.razor` | `/not-found` | Служебная страница «не найдено». |
## Компоненты

Все — в `Components/`. Таблица: компонент → назначение (по comments в шапках файлов).

| Компонент | Назначение |
|---|---|
| `ApplyConfigDialog` | «Применить настройки к проектам» (этап 3F): флаги переносимых частей, превью и применение конфига. |
| `AssigneeFilter` | Фильтр списка по исполнителю: пилюля-триггер + меню (все / человек / без исполнителя). |
| `AttachmentList` | Вложения задачи: список, загрузка, превью картинок, скачивание/удаление по `/files/{id}`. |
| `AttachmentUpload` | Очередь загрузки файлов: по три файла сразу, ошибка одного не отменяет остальные. |
| `Avatar` | Аватар: картинка по `AvatarUrl` или инициалы на тинте по Id (`Services/Avatars`). |
| `BacklogView` | Бэклог проекта: секции активный/запланированные/бэклог, перетаскивание `MudDropContainer` с откатом. |
| `BoardCard` | Карточка проекта: ключ + меню, название с инлайн-переименованием, пилюли статусов, счётчик задач. |
| `BoardFilter` | Фильтр выдачи по проекту (пилюля + меню проектов). |
| `BoardRepositoriesDialog` | «Репозитории проекта»: привязка/отвязка, настройки автоматизации, галочка «Комментарий в новом PR». |
| `BoardSelect` | Выбор проекта чипом «KEY + название» в топбаре «Задач». |
| `BrandMark` | Знак Flow: круг, разрезанный волной (SVG). |
| `BurndownChart` | Линейный график burndown (`MudChart`): «осталось» акцентом, «идеально» пунктиром. |
| `ConfirmDialog` | Модалка подтверждения (Enter — подтвердить, Esc — закрыть). |
| `CreateBoardDialog` | «Новый проект»: название + ключ (авто-uppercase, валидация), выбор шаблона, образец задач. |
| `CreateUserDialog` | «Новый человек»: имя, username (подсказка транслитом), email, роль, начальный пароль (`Passwords.Generate`). |
| `CustomFieldsDialog` | Модалка «Поля проекта» (ManageConfig): см. подробности ниже. |
| `CustomFieldsEditor` | Значения пользовательских полей задачи: пары «meta-k / meta-v» в сетке карточки; формы — компактные контролы (`MudTextField`/`MudSelect`/`MudDatePicker`/`MudCheckBox`). |
| `DashboardDialog` | Новый дашборд или правка имени и видимости. |
| `DashboardWidgetView` | Рендер виджета по виду (TaskList/Counter/Breakdown/CreatedVsClosed/Burndown/MilestoneProgress/Markdown); ошибка виджета — в поле, не исключение. |
| `Drawer` | Слайдер справа (`MudFocusTrap`-фасад): всегда смонтирован, открытие/закрытие классом. |
| `DsButton` | Фасад `MudButton`: pill-кнопка, Variant primary/secondary/tertiary/danger. |
| `DsCheckbox` | `MudCheckBox` в едином размере и цвете. |
| `DsDateField` | Поле даты: `MudDatePicker` + ввод текстом, подложка как у `DsInput`. |
| `DsIconButton` | Круглая кнопка с иконкой (ghost/accent/solid/glass). |
| `DsInput` | Фасад поля формы на тёмной подложке (`MudTextField`). |
| `DsNumber` | Числовое поле формы (`MudNumericField` в виде `DsInput`). |
| `DsSegment` + `DsSegmented` | Фасад `MudTabs`: сегментный переключатель режима внутри экрана (масштаб календаря/роадмапа, дорожки доски). |
| `DsSelect` | Поле-список формы (`MudSelect` в виде `DsInput`). |
| `DsTab` + `DsTabs` | Вкладки разделов страницы («Настройки», профиль, «Люди»). |
| `DueChip` | Чип срока: просрочено — danger, сегодня/завтра — акцент, финальный статус — нейтрально. |
| `DueDateField` | Срок (или дата начала при `Plain`): нативный `input type=date` + «Снять». |
| `EstimateField` | Оценка: story points + время «1д 2ч 30м» (`Ru.TryParseDuration`, 1д = 8ч); оба значения одним PATCH `/estimate`, отправки сериализуются. |
| `FilterMenu` | Меню сохранённых фильтров экрана «Задачи»: свои и общие, звезда — избранное сайдбара. |
| `FlowIcons.cs` | Не компонент, а статический словарь глифов (icon pack, SVG 24×24, fill=currentColor); рисует `Icon`. |
| `FqlBar` | Строка FQL с подсказками (`GET /tasks/query/suggest?q=&pos=`): второй режим поля поиска топбара, не отдельная полоса. |
| `FqlErrorLine` | Ошибка FQL с подчёркнутым местом (`position`/`length`) под рядом фильтров. |
| `GitCreateDialog` | «Создать ветку» / «Создать PR» из блока «Разработка» (право WriteGit). |
| `GitHostConnectionDialog` | Подключение к Git-хостингу: GitHub/GitLab/Gitea/Forgejo, токен или GitHub App (PEM), проверка соединения. |
| `GitIntegrationJobsDialog` | Диагностика доставок репозитория: см. подробности ниже. |
| `GitIntegrations` | Раздел «Настройки → Интеграции» (Admin+): подключения, репозитории, дозагрузка истории, переход к доставкам. |
| `GitRepositoryDialog` | Добавление репозитория: поиск по репозиториям подключения; секрет вебхука — один раз. |
| `GlobalSearch` | Строка поиска сайдбара: дебаунс 300 мс, отмена предыдущего запроса, дропдаун с группами по типу, ↑↓ Enter Esc. |
| `GroupsPanel` | Вкладка «Люди → Группы»: группы, состав (`UserPicker Multiple`), флаг «Команда», роль группы в проекте. |
| `Icon` | Иконка Flow по ключу из `FlowIcons.Glyphs`. |
| `InlineActions` | «Отмена / Сохранить» при правке на месте. |
| `KeyChip` | Чип ключа проекта. |
| `KanbanBoard` | Канбан экрана «Задачи» — см. подробности ниже. |
| `MarkdownEditor` | CodeMirror-редактор Markdown — см. подробности ниже. |
| `MarkdownView` | Рендер Markdown через `FlowMarkdown.Pipeline` (HTML экранирован, `@username` и `attachment:` оживлены). |
| `MergeTaskDialog` | Слияние задач: эта вливается в выбранную; предупреждение о цикле Blocks (`CycleWarning`). |
| `MilestoneDialog` | Веха: имя, описание, целевая дата, проекты общего доступа. |
| `MilestoneProgressBar` | Полоса прогресса вехи: закрытое + буфер «в работе». |
| `MilestoneSelect` | Поле «Веха» задачи (`PillSelect`): «Нет» и открытые вехи. |
| `MoveTaskDialog` | Перенос в другой проект с превью (`PreviewTaskMove`): карты статусов и типов. |
| `OnOff` | Пилюля «включено/выключено» с индикатором. |
| `ParentSelect` | Родитель задачи: `TaskPicker` в виде пилюли, только уровнем выше (`TaskMeta.Level`). |
| `PermissionSetsMatrix` | «Настройки → Наборы прав»: матрица «право × набор» (Admin+ видит, Owner правит галочками, «Клонировать»); встроенные наборы — сами роли. |
| `PillSelect` | Общий каркас пилюли-селекта «на экране»: статус, тип, приоритет, вид и т.п. |
| `PriorityIcon` / `PrioritySelect` | Глиф приоритета (у None глифа нет) и его пилюля-селект. |
| `ProgressBar` | «Сделано из»: одна на подзадачи, чек-лист, вехи и дерево. |
| `ProjectAccessDialog` | «Доступ» проекта: роль по умолчанию сегментами, участники и группы с `ProjectRoleSelect`, приватность. |
| `ProjectRoleSelect` | Роль участия в пилюле + свой набор прав (`PermissionSet`). |
| `RecurrenceDialog` | Правило повторения: частота, интервал, дни недели, день месяца (или «последний»), превью дат. |
| `RedirectToLogin` | Без сессии — `forceLoad`-переход на `account/login?ReturnUrl=…` (маршрута Blazor с таким адресом нет). |
| `RoleChip` / `RoleSelect` / `RolePicker` | Чип роли workspace; выбор сегментами; роль «в строке» списка людей с откатом при 403. |
| `RowActions` | Действия со строкой-настройкой (группа, статус, тип, поле). |
| `RowMenu` | Меню «…»: задач, проектов, людей; `MudMenu` с собственным активатором, фокус в поповер не уводится. |
| `SaveFilterDialog` | Сохранение фильтра: имя, «виден всем», перезапись своего. |
| `SaveTaskTemplateDialog` | «Сохранить задачу как шаблон» (этап 3G). |
| `SaveTemplateDialog` | «Сохранить проект как шаблон» (этап 3F), глобальный Admin+. |
| `ScreensDialog` | «Экраны задач» (ManageConfig): для пары тип × контекст (Create/Detail) — список полей, обязательность. |
| `SearchBox` | Поле поиска шапки: иконка, инпут, крестик очистки, Esc очищает. |
| `SegCollapse` | Свёрнутый сегмент: одна кнопка, клик выдвигает остальные. |
| `SimilarTasks` | Похожие задачи: в карточке — по вектору задачи (`GET /tasks/{id}/similar`), в форме создания — по названию (дебаунс 400 мс). |
| `Skeleton` | Скелетоны загрузки: Kind="cards" — сетка проектов, "rows" — строки списка. |
| `SortHeader` | Заголовок сортируемой колонки (`MudDataGrid` в серверном режиме: встроенная сортировка выключена). |
| `SplitTaskDialog` | Разделение на 1–20 частей: название, описание; у каждой — связь SplitFrom. |
| `SprintDialog` | Спринт: создание/правка (имя, цель, даты), старт (даты обязательны), завершение (куда девать открытые). |
| `SprintSelect` | Поле «Спринт» задачи: «Бэклог» и незавершённые спринты. |
| `StatusesDialog` | «Статусы» проекта: порядок, виды, финальные, WIP-лимит, удаление с переносом задач (`moveTo`). |
| `StatusFilter` / `StatusSelect` | Фильтр по статусу и статус «в строке» (`PillSelect` с точкой цвета). |
| `StatusTypeFilter` / `StatusTypeSelect` | Фильтр и селект по **виду** статуса (наборы статусов проектов разные). |
| `SubtaskList` | Подзадачи: прогресс, быстрый ввод подзадачи (тип — `TaskMeta.ChildTypeFor`). |
| `TaskCalendar` | Календарь месяц/неделя поверх `GET /tasks/calendar`; задача в каждом дне отрезка; перенос на день — `MudDropContainer` → PATCH `/schedule` со сдвигом. |
| `TaskChecklist` | Чек-лист задачи: прогресс, отметка кликом, правка, порядок; ответы команд — чек-лист целиком. |
| `TaskDevelopment` | Блок «Разработка»: ветки, PR (чип состояния), коммиты; «Создать ветку»/«Создать PR» → `GitCreateDialog`. |
| `TaskDrawer` | Слайдер задачи — см. подробности ниже. |
| `TaskLinks` | Связи задачи: сгруппированы по подписи (`TaskMeta.LinkLabel`), вторая задача — поиск по всем видимым проектам. |
| `TaskOption` | Строка «задача» в любом списке выбора: иконка типа, код, название. |
| `TaskPicker` | Выбор задачи (родитель, связь, слияние): `MudMenu`-поповер с поиском. |
| `TaskRecurrenceBlock` | Блок «Повторение»: правило одной строкой (`RecurrenceText.Describe`) и правка через `RecurrenceDialog`. |
| `TaskRequirementsAssistant` | Кнопка «Что нужно учесть?»: ревью требований задачи агентом (`ReviewTaskRequirements`). |
| `TaskRestructure` | Хост диалогов «Разделить / Слить / Перенести» для карточки и слайдера. |
| `TaskRoadmap` | Роадмап проекта поверх `GET /boards/{id}/tree`: шкала неделя/месяц/квартал, вехи, «Без дат»; полосы тянутся через `flow.roadmapAttach` → PATCH `/schedule`. |
| `TaskTemplatesDialog` | «Шаблоны задач» проекта: список, правка, удаление. |
| `TaskTree` | Дерево задач проекта — см. подробности ниже. |
| `TaskTypeIcon` / `TaskTypeSelect` | Глиф типа по виду и его пилюля-селект (архивные не предлагаются, текущий виден). |
| `TaskTypesDialog` | «Типы задач» проекта (ManageConfig): список, переименование, создание, тип по умолчанию, архив. |
| `TeamSelect` | Поле «Команда» задачи: «Нет» и группы-команды (`TeamDirectory`). |
| `UserCard` | Карточка пользователя в поповере (полная информация по клику). |
| `UserMenu` | Меню «…» человека: профиль, скопировать @username, (Owner) деактивировать/активировать. |
| `UserName` | Имя ссылкой на профиль из `UserDirectory`; пока не загружен — «…». |
| `UserOption` | Строка «человек» в списках выбора: аватар, имя, @username, должность. |
| `UserPicker` | Выбор человека поповером с поиском (`UserDirectory.Filter`); `Multiple` — состав группы; `OnlyUserId` — «назначить только себя». |
| `WidgetDialog` | Настройка виджета дашборда: вид, заголовок, поля своего вида (FQL или счётчики), размер в сетке. |
### Подробно о сложных компонентах

- **`KanbanBoard`** — канбан экрана «Задачи» поверх `GET /tasks/board` (первые 50 карточек колонки + `Count`, догрузка кнопкой «Ещё»). Колонки — статусы проекта, в «Все проекты» — виды статусов + «Другие» (карточки по `UpdatedAt`); финальные колонки показывают задачи, сменившие статус за `DoneColumnDays`. Перетаскивание — `MudDropContainer`: карточка едет оптимистично, при отказе сервера (workflow, права) возвращается с тостом; колонки, куда workflow не пускает, тускнеют при взятии карточки (`GET /tasks/{id}/transitions`), сброс — по `TransactionEnded` (dragend MudBlazor до родителя не доходит). Дорожки (исполнитель/родитель/приоритет) раскладывает клиент по загруженным карточкам; через дорожки не переносят.
- **`TaskTree`** — дерево проекта поверх `GET /boards/{id}/tree`: сначала два верхних уровня (`maxDepth=1`), ветка глубже догружается при раскрытии (`rootId` = узел). Фильтры экрана действуют: подходящие задачи видны, предки — серым «контекстом» (`IsContextOnly`), ветки без подходящих скрыты; прогресс — по всему поддереву. Тот же `MudDataGrid`, что у списка; клавиатура ←/→/↑/↓/Enter. Родитель меняется в слайдере, перетаскивания нет.
- **`TaskDrawer`** — слайдер задачи, два режима: `Mode=Create` — форма новой задачи (состав формы — экран создания проекта `ScreenLayout`; шаблон задачи заполняет поля; `SimilarTasks` по ходу набора; тип, приоритет, исполнитель, поля) и `Mode=View` — правка существующей по экрану карточки (PATCH Title/Description/StatusId/TypeId/Priority, `/assignee`, `/schedule`, `/estimate`, DELETE). «До» для ленты берёт из последнего ответа сервера (`Current`), а не из `Item`.
- **`MarkdownEditor`** — единый редактор для описания, комментария и правки: CodeMirror 6 (`editor/flow-editor.src.js` → бандл `flow-editor.js` хоста, грузится лениво). Тулбар (заголовок, жирный, курсив, зачёркнутый, код, цитата, списки, ссылка) и хоткеи Ctrl B/I/K, Ctrl Enter → `OnSubmit`, Esc → `OnCancel`; `@`-автодополнение из `UserDirectory`. Решение «забрать клавишу себе» принимает JS синхронно по копии состояния .NET (`setMentionOpen`, `hasCancel`), а разбирается клавиша асинхронно (`HandleEditorKeyAsync` → команда обратно через `flowEditor.run`). Вкладки «Написать/Предпросмотр» убраны — разметка видна прямо при наборе.
- **`TaskTimeline`** — комментарии и журнал в одном хронологическом списке: соседние записи одного актёра группируются в пределах 60 с, `CommentAdded` скрывается; фильтр Все/Комментарии/История; `NoteActivity`/`NoteLocalChange` дописывает записи после собственных PATCH без перезагрузки.
- **`CustomFieldsDialog`** — «Поля проекта» (ManageConfig): список полей с типом и ключом для FQL (`cf.key`), флажки «обязательное»/«в архиве», порядок стрелками, форма создания/правки. Ключ и тип после создания не меняются, удаления нет — только архив. Каждое действие — отдельный запрос, ответ — проект целиком (`BoardResponse`), он же уходит наверх через `OnChanged`.
- **`GitIntegrationJobsDialog`** — диагностика доставок репозитория (этап 5B): последние 100 доставок вебхуков и заданий дозагрузки истории с фильтром по состоянию — попытки, ошибка, время следующей попытки (у паузы по лимиту запросов хостинга — время сброса); ошибку можно повторить (`POST /git/deliveries/{id}/retry`), историю — дозагрузить заново (`backfill`).
- **`WidgetDialog`** — настройка виджета дашборда: выбор вида, заголовок, поля своего вида (отбор задач FQL, группировка для Breakdown, спринт/веха для графиков) и размер в сетке 12 колонок (H ≤ 8).
- **`GlobalSearch`** — строка поиска сайдбара: дебаунс 300 мс, предыдущий запрос отменяется через `CancellationTokenSource`, дропдаун с группами по типу источника; ↑↓ Enter Esc перехватывает flow.js по атрибуту `data-listnav` (declarative `@onkeydown` вычисляется на рендер — на клавишу позже).
- **`BacklogView`** — бэклог проекта поверх `GET /boards/{id}/backlog` (секции активный спринт → запланированные → «Бэклог», суммы и нагрузка по исполнителям — сервер) с `MudDropContainer`: перенос оптимистичный, при отказе откат и тост; панель эпиков фильтрует (`?epicId=`).
- **`TaskRoadmap`** — роадмап поверх того же `GET /boards/{id}/tree`, что и дерево, плюс вехи проекта и `GET /boards/{id}/blocks` (стрелки Blocks внутри проекта). Шкала неделя/месяц/квартал, маркер «сегодня», «Без дат»; выводные даты «по подзадачам» (пунктир) считает клиент обратным проходом по обходу. Полосы тянутся через `flow.roadmapAttach` (движение в JS, в .NET только итог в днях) → `PATCH /tasks/{id}/schedule`; выводные не тянутся; право — `CanEdit` от `Tasks.razor`.
- **`TaskCalendar`** — календарь месяц/неделя (`DsSegmented`) поверх `GET /tasks/calendar?from=&to=` (окно ≤ 100 дней, задачи — в каждом дне своего отрезка); 4 задачи в ячейке + «ещё N»; перенос на день — `MudDropContainer` → `PATCH /tasks/{id}/schedule` со сдвигом обеих дат.
- **`ProjectAccessDialog`** — «Доступ» проекта: роль по умолчанию сегментами (Admin — нельзя как «по умолчанию» — сервер вернёт 400), прямые участники и группы с `ProjectRoleSelect` (роль + свой набор прав), добавление людей поиском по `UserDirectory.Filter`; приватность проекта — там же.
- **`StatusesDialog`** — «Статусы» проекта (ManageConfig): список статусов, порядок (полная перестановка — `ReorderStatuses`), вид статуса (`StatusTypeSelect`, фильтры «Задач» работают по видам), признак финального, удаление с переносом задач в указанный статус (`DeleteStatus(moveTo)` — в журнале задач это смена статуса).
- **`PermissionSetsMatrix`** — «Настройки → Наборы прав» (этап 4E): матрица «право × набор» (`Permissions.PermissionLabel` — подписи строк); Admin+ видит раздел, правит галочками Owner; встроенные наборы — сами роли проекта, свои делают клонированием.
- **`GitIntegrations`** — «Настройки → Интеграции» (Admin+): подключения к GitHub/GitLab/Gitea/Forgejo (токен хранится защищённым, проверка соединения `CheckGitHostConnection`), список репозиториев и дозагрузка истории (`BackfillGitRepository`), переход к диагностике доставок.
- **`TaskTemplatesDialog`** — «Шаблоны задач» проекта (право ManageTaskTemplates): список, правка и удаление; шаблон заполняет форму создания в `TaskDrawer` (человек может поправить поля), чек-лист и подзадачи создаст сервер.
- **`FqlBar`** — строка FQL на экране «Задачи»: запрос складывается с панелью фильтров через AND; подсказки — `SuggestQuery(q, pos)` (`GET /tasks/query/suggest`); ошибка — `ApiResult.FqlError` (`message`, `position`, `length`) → `FqlErrorLine` с подчёркнутым местом.
- **`TaskRequirementsAssistant`** — «Что нужно учесть?»: ревью требований задачи агентом (`ReviewTaskRequirements`) по описанию и кодовым базам проекта; кнопка активна при `CanReview`.

## Сервисы

Все — в `Services/`.

| Сервис | Назначение |
|---|---|
| `IFlowApi.cs` | Контракт доступа к данным + `ApiResult<T>`; см. подробности ниже. |
| `AppState` | Состояние circuit'а: `CurrentUserId` (claim sub → ставит `Sidebar`), `LastBoardId`, `SidebarCollapsed` (`bool?`: null — решает ширина окна), событие `Changed`. Scoped. |
| `ProjectAccessState` | Права текущего пользователя в каждом проекте — см. подробности ниже. |
| `UserDirectory` | Справочник людей: один `GET /users?includeInactive=true` на circuit, `Find`/`FindByUsername`/`Filter`, `Put` после правок, событие `Changed`. |
| `TeamDirectory` | Справочник групп-команд: один `GET /groups` на circuit, `Teams`, `Find`, `Invalidate` после правок. |
| `PreferencesState` | Личные настройки (GET/PATCH `/users/me/preferences`) на circuit: `TasksPageSize` (дефолт 100), `TasksView`, `StartPageHrefAsync()` — куда увести с корня (Tasks → `tasks`, MyTasks → `tasks?who={me}` из claims, Dashboard → стартовый дашборд); режим меню сразу уходит в `AppState.SetSidebarMode`. |
| `SavedFiltersState` | Сохранённые фильтры на circuit: один `GET /filters` для сайдбара (избранные) и экрана «Задачи» (`FilterMenu`); `Put`/`Remove` + событие `Changed`. |
| `Permissions` | Зеркало матриц прав для показа кнопок — см. подробности ниже. |
| `TaskMeta` | Подписи/глифы/цвета типов задач и приоритетов; уровень иерархии `Level` (эпик 1 → история 2 → задача/ошибка 3 → подзадача 4), `ChildTypeFor`, `LinkLabel`, `DeleteWarning`, расширение `WithCountsOf` (ответы команд несут нулевые счётчики — клиент переносит известные). |
| `ScreenLayout` | Раскладка экрана задачи — клиентское зеркало `Board.ResolveScreen`: экран типа → экран «все типы» → встроенный `SystemFields`; `OnCreate` = type/priority/assignee/description; `Label`, `IsEmpty` для подсветки обязательных. |
| `CustomFieldMeta` | Подписи типов полей и отображение значений (удалённый вариант — «(удалённое значение)»); `ForTask` — поля типа + архивные с записанным значением. |
| `StatusColors` | Цвет точки статуса по `StatusType` и его подпись («Не начата/В работе/На проверке/Сделана/Без вида»). |
| `FlowTheme` | Тема MudBlazor из токенов — см. подробности ниже. |
| `ToastService` | Фасад над `ISnackbar`: `Ok`/`Error`/`Warning`/`Show`; глифы Flow, длительности 2500 мс (инфо) и 5000 мс (ошибка/предупреждение), классы `.toast`. |
| `BrowserInterop` | Обёртка над `wwwroot/js/flow.js` и `flow-editor.js`: буфер обмена, фокус (push/pop), `submitPost` (выход — POST), зоны приёма файлов (`attachZone`), drag-хелперы (`roadmapAttach`, `gridAttach`, `graphAttach`, `dragDetach`), весь API `flowEditor.*` (mount/destroy/focus/setReadOnly/state/setValue/wrap/link/prefixLines/insertMention/setMentionOpen/run), `loadEditor` (ленивая загрузка бандла), хоткеи, `scrollIntoView`. Все вызовы гасят `JSException` (элемент мог исчезнуть). |
| `HotkeyService` | Глобальные хоткеи: JS-слушатель keydown → `OnKeyDown`; обработчики в стеке, последний подписавшийся получает первым (дровер поверх страницы); `Handled` гасит. |
| `AttachmentEvents` | Событие «файл приложен/удалён» с самим вложением (не просьбой перечесть список): три входа загрузки сходятся в один `AttachmentList`. |
| `AttachmentSizes` | Размеры картинок-вложений по id на circuit: наполняется ДО первого рендера текста — тогда рендер пишет width/height и браузер резервирует место; событие `Changed` — перерисовать текст. |
| `Avatars` | Инициалы и детерминированный по Id тинт аватара-заглушки (8 приглушённых цветов). |
| `Passwords` | Генератор начального пароля: 14 символов без похожих глифов (0/O, 1/l/I), `RandomNumberGenerator`, `MinLength=8`. |
| `RecurrenceText` | Русские подписи правила повторения («каждую неделю по пн, ср», «каждые 2 месяца, последний день»). |
| `SearchPresentation` | Подсветка (`<mark>` из ts_headline разворачивается ПОСЛЕ HTML-экранирования), подписи/иконки типов источника, `Href` результата (комментарий/файл/PR → его задача через `ParentId`). |
| `GitMeta` | Подписи Git-интеграции: хостинги, состояния PR («открыт/влит/закрыт/черновик»), статусы доставок, события, подсказки по токенам, `BotId` профиля GitIntegrationBot. |
| `UserLinks` | Подписи и порядок типов внешних ссылок (`UserLinkType`), «github.com/ilya» вместо полного URL. |
| `Ru` | Русская локализация без ICU (InvariantGlobalization в домене/процессе): склонение числительных, даты «14 авг 2026», регулярки ключа проекта/username/E.164, транслит, `SuggestUsername`/`SuggestFieldKey`/`BranchName`, `Days`, `TryParseDuration`. |
### Жизненный цикл и события

Всё состояние circuit'а — **scoped**: на серверный рендер каждый Blazor-пресет получает свои экземпляры `AppState`, `UserDirectory`, `AttachmentSizes` и т.д. (singleton означал бы общий объект на всех пользователей). Справочники и кэши грузятся один раз на circuit по паттерну `_loading ??= Load()` (параллельные вызовы ждут один запрос; неудача у `PreferencesState` не запоминается — следующий попробует снова) и уведомляют потребителей событием `Changed`, на который компоненты подписываются в `OnInitialized` и перерисовываются через `InvokeAsync(StateHasChanged)` (образец — `Sidebar`). `AttachmentSizes.Remember` возвращает «было ли первое появление размеров» — по нему рендер Markdown перестраивается: размеры должны попасть в разметку **до** первого показа, иначе браузер уже разошлёт запросы на все картинки ленты.

### IFlowApi и ApiResult

`IFlowApi` — единственный канал клиента за данными, ~120 методов, сгруппированных по разделам: Проекты (CRUD, статусы, типы, workflow, шаблоны проектов и задач, перенос конфига), Канбан/Календарь/Спринты/Бэклог/Вехи, Пользовательские поля, Экраны, Слияние/разделение/перенос, Повторение, Git-интеграции, Дашборды, Доступ к проектам (участники, группы, наборы прав, видимость, роль по умолчанию), Задачи (список с FQL/сортировкой/пагинацией, ранг, связи, чек-лист, дерево, `/schedule`, `/estimate`), Комментарии и журнал, Вложения (multipart), Поиск (гибрид, похожие, статус/reindex), Люди (включая аватар `/users/me/avatar` и настройки), «О системе».

Реализации в `Flow.Client` нет: при серверном рендере она ходит в `Flow.Application` через `IMediator` в том же процессе (`InProcessFlowApi` в `Flow.Api`), а Flow.Client по слоям видит только `Flow.Shared`. Контракт результата — `ApiResult<T>(Value, Error, Status)`: `Ok`/`NotFound`/`Conflict`/`Unauthorized`/`Forbidden` — семантика сохранена от HTTP-клиента намеренно, на ней завязаны все экраны; отдельно `FqlError` (`{ message, position, length }`) для подчёркивания места в строке FQL. Коды 401/403 оставлены в контракте даже после ухода HTTP — на них завязана обработка во всём интерфейсе.

### ProjectAccessState

Один `GET /boards/my-access` на circuit (таблица «роль → права» живёт только на сервере; клиент прячет кнопки по списку прав, а не по роли). API: `For(boardId)` → `ProjectAccessResponse?` (до загрузки — null, и всё, что требует прав, скрыто; сервер всё равно проверит), `Can(boardId, permission)`, `CanAnywhere(permission)` (для кнопки «Создать задачу» в сводном списке), `EnsureCoversAsync(boardIds)` — перечитать, если появился неизвестный проект. Параллельные вызовы ждут один и тот же запрос (`_loading ??= …`).

### Permissions (клиентские зеркала матриц)

Статический класс: глобальные права — по глобальной роли (`me.Role >= UserRole.Admin`), проектные — по правам из `ProjectAccessState`. Ключевые: `CanEditTask` = EditAnyTask либо EditOwnTask на своей задаче (`IsOwn` = createdById или assigneeId); `CanAssign` = AssignAnyone либо EditOwnTask+своя (иначе `UserPicker` получает `OnlyUserId`); `CanDeleteBoard` = глобальный Admin+ **и** DeleteProject; `CanDeactivate` — только Owner, не себя и не другого Owner; `AssignableRoles` — себя можно только понизить, Admin не выдаёт Admin/Owner; `CreatableRoles`. Плюс подписи: `RoleLabel`/`RoleHint`, `ProjectRoleLabel`/`ProjectRoleHint`, `PermissionLabel` (строки матрицы наборов прав), `StatusLabel`/`StatusColor`. Источник истины — сервер: на 403 клиент показывает тост.

### FlowTheme (токены)

`MudTheme`, собранный из значений `tokens.css` (источник истины — токены; правим цвет — правим оба места парой). Только `PaletteDark` — светлой палитры у Flow нет (`MudThemeProvider IsDarkMode="true"`). Ключевое: Primary `#FFBA00` (--accent, янтарь), PrimaryContrastText `#0C3B2E`; Secondary/Success/Info `#6D9773` (--sage), Tertiary/Warning `#BB8A52` (--tan) — семантика Mud закрыта палитрой Flow; Error `#E2604F` (--danger); Background `#153E32` (--bg-content), Surface `#1B4A3B`, DrawerBackground `#082019` (--bg-deep, сайдбар темнее контента). Типографика — Inter (500/600/900, шкала из tokens.css); LayoutProperties: радиус 10px, ширина сайдбара 260px. Форма контролов темой не задаётся — она в `mud-overrides.css` (порядок стилей в `App.razor` хоста: MudBlazor.min.css → tokens.css → app.css → mud-overrides.css).

## Markdown

Папка `Markdown/` — общий пайплайн рендера для описания, комментариев и предпросмотра (`MarkdownView`):

- **`FlowMarkdown.Pipeline`** — Markdig, `UseAdvancedExtensions()` + `DisableHtml()` (текст от пользователей не должен становиться разметкой); первым вставляется `MentionInlineParser`. Второй пайплайн — `forAgentResponse` (ответ агента): картинки не грузятся (`url="#"`, класс `md-link-blocked`), autolinks только http/https, внешние ссылки `target=_blank rel=noopener noreferrer`.
- **Правка ссылок — в дереве AST, не регулярками по HTML** (`ToHtml` обходит `LinkInline` до рендера): `AttachmentLinks.Rewrite`, `ExternalLinks.Rewrite`.
- **`MentionInlineParser`** — `@username` → ссылка `u/{username}` с классом `mention` (страница редиректит на `/users/{id}`). Правила как у серверного `MentionParser`: перед @ не буква/цифра/`/`/`_`/`.` (e-mail и пути — не упоминания), длина ≤ 32, хвостовые `.`/`-`/`_` не входят в имя; code-span код разбирает Markdig раньше.
- **`AttachmentLinks`** — схема `attachment:{id}` в тексте остаётся навсегда (ссылка называет вложение, а не место, где оно лежит; по ней же работает проверка «файл упомянут в тексте» перед удалением). При рендере: `href=/files/{id}` (маршрут вне `/api`, авторизуется cookie), `data-attachment={id}` (flow.js вешает `.missing` на не загрузившуюся картинку), картинки — `loading=lazy`, `decoding=async`, класс `md-att-img`, width/height из `AttachmentSizes` + инлайновый `max-width:min(100%, cap)` по потолку высоты 420px (совпадает с CSS; свои размеры автора не перетираются); ссылки — обязателен атрибут `download` (иначе роутер Blazor перехватит клик, а при протухшей cookie сохранилась бы страница входа).
- **`ExternalLinks`** — «голый» адрес (`example.com`) приводится к `https://` и открывается в новой вкладке (иначе роутер SPA открыл бы пустую страницу Flow); `#…`, `/…`, упоминания и вложения не трогаются; опасные схемы (`javascript:`, `data:`, `vbscript:`, `file:`) гасятся в `#` с классом `md-link-blocked`; `mailto:`/`tel:` остаются как есть.

## Редактор

`editor/flow-editor.src.js` — исходник CodeMirror 6 (esbuild-бандл в `Flow.Api/wwwroot/js/flow-editor.js`, ~506 КБ, грузится лениво через `flow.loadEditor()`; пересборка — стадия `editor` в Dockerfile). Разметка Markdown видна прямо при наборе (свои HighlightStyle и тема; символы `**`, `##`, `[ ]` остаются в тексте приглушёнными).

Наружу торчит **`window.flowEditor`**:

- `mount(id, dotNetRef, options)` — создать редактор; `options`: value, placeholder, readOnly, **hasCancel** (есть ли наверху обработчик отмены); dotNetRef должен иметь `[JSInvokable]` `HandleEditorInput(string)` и `HandleEditorKeyAsync(string)`;
- `destroy(id)`, `focus(id)`, `setReadOnly(id, readOnly)`, `setValue(id, value)`;
- `state(id)` → `{ value, start, end }` — значение и выделение (по ним .NET определяет токен упоминания);
- `wrap(id, before, after, placeholder)` — обёрнуть выделение (**, `, [ ]…);
- `link(id, textPlaceholder)` — `[подпись](https://…)`: если выделен адрес — он становится адресом, выделение переезжает на подпись, и наоборот;
- `prefixLines(id, prefix, ordered)` — префикс/нумерация строк выделения;
- `insertMention(id, atPos, username)` — заменить «@частичное» перед кареткой;
- `setMentionOpen(id, open)` и `run(id, cmd)` — управление с .NET: `run` выполняет команду (wrap/link/prefix/mention/action) и отправляет новое значение через `HandleEditorInput`.

Ключи (↑↓ Enter Tab Esc, Ctrl B/I/K, Ctrl Enter) перехватываются `keymap` наивысшего приоритета (`Prec.highest`, не `domEventHandlers` — последние срабатывают не на всякое событие). Решение «забрать клавишу» (`takesKey`) JS принимает **синхронно** по копии состояния .NET (`mentionOpen`, `hasCancel` из mount): спросить компонент синхронно нельзя — при серверном рендере он на другом конце SignalR. Клавиша гасится на месте, а разбирается асинхронно (`HandleEditorKeyAsync`), команда возвращается через `run`; правку текста выполняет сам JS (вложенный JS-вызов во время синхронного ответа .NET не проходит).

Сборка: `npm run build` в `editor/` (esbuild → `../wwwroot/js/flow-editor.js`, minified IIFE, es2020); `npm run check` — собрать и убедиться, что бандл не разошёлся с исходником (`git diff --exit-code`). Зависимости — только CodeMirror 6 (`state`, `view`, `commands`, `language`, `lang-markdown`) и `@lezer/highlight`.

## DI и темы

`DependencyInjection/FlowClientServiceCollectionExtensions.AddFlowClientServices` (вызывает хост из своего `Program.cs`):

- `AddMudServices` с конфигурацией снекбаров Flow: снизу по центру, newest-on-top выключен, без кнопки закрытия, глиф 15px, непрозрачность 100.
- Scoped-сервисы: `UserDirectory`, `TeamDirectory`, `ProjectAccessState`, `BrowserInterop`, `HotkeyService`, `ToastService`, `AppState`, `AttachmentEvents`, `AttachmentSizes`, `PreferencesState`, `SavedFiltersState`. **Scoped, а не Singleton** — принципиально на сервере: singleton означал бы один `AppState.CurrentUserId` на всех (вся матрица прав в `Permissions` поехала бы между сессиями) и одно событие вложений на всех.
- Реализацию `IFlowApi` здесь НЕ регистрируют — её подставляет хост (`Flow.Api`), потому что она ходит в `Flow.Application`, а Flow.Client его не видит. Провайдеры MudBlazor (theme, popover, dialog, snackbar) стоят **выше роутера** в `Components/Routes.razor` хоста (`App.razor` — корневой документ) — слои не должны пересоздаваться при навигации; там же `MudThemeProvider IsDarkMode="true"` с `FlowTheme.Instance`.

Тема и стили: `FlowTheme.cs` (выше) + `Layout/`:

- `Layout/MainLayout.razor` — `.flow-app` (сайдбар + `.main`); `Sidebar` за `AuthorizeView` — `AuthorizeRouteView` рисует Authorizing/NotAuthorized внутри этого же layout, и без сессии сайдбар не должен ни показываться, ни ходить в API. На первом рендере регистрирует глобальные хоткеи.
- `Layout/Sidebar.razor` — навигация: поиск (`GlobalSearch`; в иконочном режиме — иконка), Проекты/Задачи/Люди/Проверка агента/Дашборды/Настройки, раздел «Фильтры» (избранные `SavedFiltersState`), футер с текущим пользователем и выходом (POST `/account/logout` через `flow.submitPost` — на GET чужая страница смогла бы разлогинить). Инициализация: actor id из claim `sub` (токен) или `NameIdentifier` (cookie) → `AppState.SetCurrentUser`; `GET /users/me` → `UserDirectory.Put`; `401` («сессия устарела») → принудительный logout; параллельно грузятся настройки и фильтры. Сворачивание: `SidebarCollapsed` (`null` — авто по ширине < 1366px через CSS, кнопки — переопределение в обе стороны).
- `Layout/AuthLayout.razor` — экран без сайдбара (служебные состояния входа).
# Flow.Auth

## Назначение

Razor Class Library (`Microsoft.NET.Sdk.Razor`, `net10.0`, `AddRazorSupportForMvc=true` — это Razor Pages-модуль, а не Blazor). Модуль аутентификации внутри единственного хоста `Flow.Api`: **ASP.NET Core Identity** (учётные записи `ApplicationUser : IdentityUser<Guid>`) и **OpenIddict 7.7** (server + локальная validation) живут в схеме `auth` общей базы Postgres `flow` (своя история миграций `auth.__EFMigrationsHistory`). Id учётной записи совпадает с `Flow.Domain.User.Id` — связь профиля и аккаунта без доп. таблиц; роли workspace и профиль намеренно здесь отсутствуют (владеет ядро). Пакеты: `OpenIddict.AspNetCore`/`OpenIddict.EntityFrameworkCore` 7.7.0, `Microsoft.AspNetCore.Identity.EntityFrameworkCore` 10.0.0, `Npgsql.EntityFrameworkCore.PostgreSQL`, `BCrypt.Net-Next` 4.2.1; проект-ссылка — `Flow.Auth.Contracts` (публичный контракт `IAccountService`/`AccountResult`). MudBlazor в модуль не тянут: две серверные формы на чистом CSS (`wwwroot/css/auth.css` + копия `tokens.css`, статика отдаётся из `~/_content/Flow.Auth/...`).

`Controllers/` — один `AuthorizationController` (passthrough-эндпоинты OpenIddict, см. «DI»); `Data/` — `ApplicationUser`, `AuthDbContext`, design-time фабрика; `Security/` — см. ниже; `Options/` — `AuthOptions` (секция `Auth`), `BootstrapOptions` (секция `Bootstrap`); `Pages/Account/` — вход и смена пароля; `Migrations/` — 4 миграции.

## Страницы

**`Pages/Account/Login`** (`/account/login`, `[AllowAnonymous]`). Форма «логин + пароль»; логин принимается username **или** email (ветвление по `@`). Что именно неверно — не сообщается («Неверный логин или пароль.»). `CheckPasswordSignInAsync(lockoutOnFailure: true)`: 5 неудач → блокировка 5 минут («Слишком много попыток…»); деактивированный (вечный lockout, `LockoutPolicy.IsDisabled`) → «Доступ закрыт. Обратитесь к основателю workspace.». После входа — `LocalRedirect` на `ReturnUrl` (проверка `Url.IsLocalUrl`, иначе `/`); если `MustChangePassword` — сначала на `/account/change-password?ReturnUrl=…`. Сюда редиректит cookie-схема из `/connect/authorize`; cookie сессии ставит именно эта страница.

**`Pages/Account/ChangePassword`** (`/account/change-password`, `[Authorize(Policy = AuthConstants.CookiePolicy)]` — требует cookie входа). Три поля: текущий, новый, подтверждение; новый ≠ текущему; коды ошибок Identity переводятся на русский. Успех: `MustChangePassword=false`, `PasswordRiskAcceptedAt=null`, `RefreshSignInAsync`, редирект на ReturnUrl (обычно `/connect/authorize` — тогда клиент получает код). Флаг `MustChangePassword` ставят `AuthAccountManager.CreateAsync` (все аккаунты создаются сменой пароля) и `BootstrapUserSeeder`.

Кнопка **«Оставить как есть»** (`OnPostKeepAsync(bool confirm)`) — двухшаговая, случайный клик не снимает защиту:

1. Первый POST (`handler=Keep`, без `confirm`) — только показывает предупреждение (`ConfirmKeep=true`), флаг не трогает; текущий пароль заново не спрашивают: человек только что ввёл его на входе, cookie уже выдана.
2. Второй POST с `confirm=true` — снимает `MustChangePassword`, пишет `PasswordRiskAcceptedAt=UtcNow`, пишет warning в лог и продолжает вход.

Если флаг уже снят («своей волей зашёл сменить пароль») — Keep просто редиректит. `PasswordRiskAcceptedAt` нужен и для аудита, и для `BootstrapUserSeeder`: без него сидер на каждом старте снова ставил бы флаг админу со стандартным паролем; любая смена/сброс пароля поле обнуляет (согласие относилось к прежнему паролю).

**Поток входа целиком** (по комментариям кода): браузерная страница Flow закрыта `FallbackPolicy` хоста → challenge cookie-схемы → 302 на `/account/login?ReturnUrl=…` → POST формы → cookie `flow.auth` → возврат на ReturnUrl (если это `/connect/authorize`) → `AuthorizationController.Authorize` сверяет cookie и `MustChangePassword` и выдаёт OIDC-код публичному клиенту → клиент меняет код на JWT (`/connect/token`, `aud=flow-api`). Для самих JSON-API-вызовов страницы ходят мимо HTTP — через `IFlowApi` в том же процессе; токен нужен Swagger UI и MCP-клиентам.

## Security

- **`AuthAccountManager` : `IAccountService`** (scoped; in-process поверх `UserManager`). `CreateAsync(id, username, email, password)` — Id задаёт ядро (совпадает с профилем), нормализация lower, `EmailConfirmed = !invitations.Enabled`, `RequiresEmailConfirmation = invitations.Enabled`, `MustChangePassword=true`; `ChangeUsernameAsync`/`ChangeEmailAsync` — проверка занятости до `SetUserName/SetEmail`, для пользователей с обязательным подтверждением смена адреса отзывает старую ссылку и требует подтверждения нового адреса; маппинг ошибок: дубликат username/email → `UsernameTaken`/`EmailTaken` (ядро → 409), прочее → `Invalid` (400). `ChangePasswordAsync(id, currentPassword?, newPassword)` — с текущим паролем это смена своего (снимает `MustChangePassword`), без него — сброс Owner'ом (`RemovePasswordAsync`+`AddPasswordAsync`, флаг ставится); оба обнуляют `PasswordRiskAcceptedAt`. `DisableAsync` — `LockoutEnd=MaxValue` + `UpdateSecurityStampAsync` (без stamp cookie деактивированного доживала бы 8 часов — сверяет `CookieSessionValidator`); `EnableAsync` — снять lockout + сбросить счётчик неудач.
- **`BCryptPasswordHasher`** — `IPasswordHasher<ApplicationUser>` вместо PBKDF2 Identity; регистрируется **после** `AddIdentityCore` (иначе Identity вернёт свой хешер). `EnhancedHashPassword` (SHA-384 перед BCrypt — снимает лимит 72 байта), work factor `Auth:BCrypt:WorkFactor` = 12; при work factor ниже текущего — `SuccessRehashNeeded` (Identity перехеширует при входе).
- **`ClientSeeder`** (scoped) — идемпотентный upsert scope'ов и клиентов OpenIddict; смена redirect URI в конфиге подхватывается перезапуском. Scope `flow-api` (resource `flow-api`); клиент **`flow-client`** — публичный Web (code + PKCE + refresh), redirect/post-logout из `Auth:Client:*` (им Swagger UI получает токен; интерфейс больше не пользуется); клиент **`flow-mcp`** — публичный Native для агентов/IDE (code + PKCE + refresh, redirect — loopback с фиксированными портами, сверяются целиком; разрешён ресурс `{Issuer}/mcp`, RFC 8707). Дополнительно удаляет легаси-клиент `flow-api` и scope `auth:admin`. DCR у OpenIddict нет — client_id задаётся в клиенте вручную.
- **`BootstrapUserSeeder`** (scoped) — учётная запись из секции `Bootstrap` (дефолт: Id `11111111-1111-…`, `admin` / `admin@flow.com` / `admin`): хеш пишется напрямую и `CreateAsync` без пароля — валидаторы пароля не применяются (решение оператора), уникальность — да; `MustChangePassword=true`. Если запись уже есть, пароль всё ещё bootstrap-овский и риск не принят (`PasswordRiskAcceptedAt is null`) — флаг ставится при старте. Профиль Owner с тем же Id сеет `BootstrapOwnerSeeder` ядра.
- **`AuthDatabaseInitializer`** (hosted service) — детерминированный порядок старта: `Startup:RunMigrations` (false — пропустить всё) → `DatabaseReadiness.WaitAsync` (БД в отдельном стеке Compose, healthcheck ждать нельзя; таймаут `Startup:DatabaseWaitTimeoutSeconds`) → `MigrateAsync` → `ClientSeeder` → `BootstrapUserSeeder`. До возврата из StartAsync сокет не открыт (Kestrel регистрируется позже), поэтому startupProbe манифесту не нужен.
- **`CookieSessionValidator`** — `OnValidatePrincipal` cookie-схемы: на каждом запросе: user существует, не в lockout и SecurityStamp совпадает; иначе `RejectPrincipal` + sign-out. Не штатный `SecurityStampValidator` (тот зовёт `SignInManager.SignOutAsync`, гасящий три схемы, — упал бы «No sign-out handler»). Оговорка: для открытого circuit'а проверка проходит один раз на рукопожатии WebSocket.
- **`AuthConstants`** — `SmartScheme` = `"Flow"` (схема-диспетчер), `McpScheme` = `"FlowMcp"` (схема пакета MCP SDK: ForwardAuthenticate → OpenIddict Validation, 401 с `resource_metadata`, RFC 9728), `ApiPathPrefix` = `/api`, `McpPathPrefix` = `/mcp`, `ApiScope` = `ApiResource` = `flow-api`, `CookiePolicy` = `"AuthCookie"`, `McpResource(issuer)` = `{issuer}/mcp`.
- **`LockoutPolicy`** — `IsDisabled`: `LockoutEnd` далее чем на 100 лет вперёд (вечный = деактивация, отличается от временного 5-минутного).
- **`SelfSignedCertificates`** — загрузка PFX (`Auth:SigningCertificate`/`Auth:EncryptionCertificate`); нет файла — создаётся самоподписанный (Docker: volume `auth-certs`).
- **`ClaimsActorAccessor`** живёт **не здесь**, а в `Flow.Api/Auth/` (регистрируется в `Program.cs` как `IActorAccessor`): читает actor из claim `sub` запроса. Контракт — `Flow.Application/Abstractions/IActorAccessor`.

## DI (AddAuthModule)

`DependencyInjection/FlowAuthServiceCollectionExtensions.AddAuthModule(services, configuration, environment)` — вызывается в `Program.cs` хоста:

1. **Опции**: `AuthOptions` (секция `Auth`: Issuer, Client, McpClient, BCrypt.WorkFactor=12, AccessTokenLifetimeMinutes=60, RefreshTokenLifetimeDays=14, AllowInsecureHttp, UseEphemeralKeys, PFX-сертификаты), `BootstrapOptions` (секция `Bootstrap`).
2. **`AuthDbContext`**: Npgsql, `MigrationsHistoryTable("__EFMigrationsHistory", "auth")`, `UseOpenIddict()`; `HasDefaultSchema("auth")`. Design-time — `AuthDbContextFactory` (хост не поднимает).
3. **Identity**: `AddIdentityCore<ApplicationUser>` + `AddRoles<IdentityRole<Guid>>` + EF-хранилища + `SignInManager`. Политика пароля: ≥ 8 символов, без требований к классам символов (формат username проверяет ядро до вызова); `RequireUniqueEmail`; допустимые символы username `a-z0-9._-`; lockout 5 неудач → 5 минут. **Затем** `AddScoped<IPasswordHasher, BCryptPasswordHasher>` (порядок важен) и `AddHttpContextAccessor`.
4. **Аутентификация**: дефолтная схема — `AuthConstants.SmartScheme` (policy scheme с `ForwardDefaultSelector`): путь под `/api` → OpenIddict Validation (даже без заголовка — честный 401 с WWW-Authenticate, а не 302 на вход); `/mcp` → `FlowMcp`; есть `Authorization: Bearer` → Validation; иначе → cookie Identity. Cookie: имя `flow.auth`, `SameSite=Lax` (явно), `LoginPath=/account/login`, 8 часов sliding, `OnValidatePrincipal = CookieSessionValidator.ValidateAsync`. Диспетчер вместо мультисхемной политики: при нескольких схемах в одной политике challenge уходит во все сразу, и Bearer (401) дерётся с cookie (302) за код ответа. CSRF: под `/api` cookie не принимается вовсе; страницы — SameSite=Lax + antiforgery.
5. **OpenIddict server**: issuer из `Auth:Issuer`; discovery на двух адресах (`.well-known/openid-configuration` и `.well-known/oauth-authorization-server` — иначе MCP-клиенты получали бы 302); эндпоинты `connect/authorize|token|endsession|userinfo` в **passthrough** (валидирует OpenIddict, решения о пользователе принимает `AuthorizationController`); flows: authorization code (+обязательный PKCE), refresh, client_credentials (под будущих роботов; confidential-клиент не сеется); scopes email/profile/offline_access/`flow-api`; resource `{Issuer}/mcp` (OpenIddict 7 отклоняет незарегистрированный `resource`); access token — подписанный JWT без шифрования, 60 мин, refresh 14 дней; ключи: ephemeral (тесты) → dev-сертификаты (Development) → PFX через `SelfSignedCertificates`; http разрешён в Development или `AllowInsecureHttp`.
6. **Validation**: `UseLocalServer()` — ключи и issuer берутся in-process из server, без discovery/JWKS собственного приложения; `UseAspNetCore()`; audience `flow-api`.
7. **Авторизация**: политика `AuthConstants.CookiePolicy` (cookie-схема + RequireAuthenticatedUser) — для страниц смены пароля.
8. **Прочее**: `AddScoped<IAccountService, AuthAccountManager>`; Data Protection ключи в файл (`DataProtection:KeysPath`) — переживают рестарт контейнера; `ClientSeeder`/`BootstrapUserSeeder` scoped + hosted `AuthDatabaseInitializer`; `WebEncoderOptions` с `UnicodeRanges.All` (Razor не кодирует русские тексты в `&#x…;`).

**`AuthorizationController`** (passthrough): `/connect/authorize` — cookie нет или `prompt=login` → Challenge на вход (TempData-флаг против петли); `prompt=none` без входа → `login_required`; lockout/деактивация → SignOut + `access_denied`; `MustChangePassword` → редирект на change-password; claims — `sub`, `name`, `preferred_username`, `email` (destinations по scopes; **роли и статус workspace в токен не попадают** — ядро читает их из Users на каждую команду); resources = ресурсы scope'ов + явно запрошенные `resource`. `/connect/token` — authorization code и refresh: пользователь перечитывается, деактивированный не получит новых токенов; client_credentials — subject = client_id. `/connect/endsession` — sign-out cookie + OpenIddict SignOut.

## Миграции

`Migrations/` — 4 миграции `AuthDbContext` (схема `auth`), плюс snapshot:

| Миграция | Что делает |
|---|---|
| `20260909144107_InitialAuth` | Таблицы Identity (`AspNet*`) и OpenIddict (`OpenIddict*`). |
| `20260909210308_AddMustChangePassword` | Колонка `MustChangePassword` у `AspNetUsers`. |
| `20260913100121_AddAuthSchema` | Перенос таблиц в схему `auth`. |
| `20260923155943_AddPasswordRiskAcceptedAt` | Колонка `PasswordRiskAcceptedAt DateTimeOffset? null`. |

Создание новых: `dotnet ef migrations add <Name> --project src/Flow.Auth --startup-project src/Flow.Api --output-dir Migrations` (design-time — `AuthDbContextFactory`, сертификаты и секреты не нужны). Актуальная форма моделей зафиксирована в `AuthDbContextModelSnapshot.cs`.

Views страниц — чистый HTML + model binding (`Login.cshtml`, `ChangePassword.cshtml`).

## Стили

`wwwroot/css/auth.css` — вёрстка двух страниц входа: палитра и шкала в соседнем `tokens.css` (копия клиентских токенов; источник — `Flow.Api/wwwroot/css/tokens.css`, правим парой), контролы повторяют `.ds-field`/`.ds-btn` клиентского app.css; фон `--bg-deep`, карточка по центру (тот же экран, что у `.auth-screen` клиента). MudBlazor намеренно нет — обычный CSS. `wwwroot/brand/` — favicon.svg/png.

## Приглашения и ТЗ, 15.12.2026

Ранее эта страница описывала автоматическое подтверждение любого адреса. С коммита `e4d83b1`
поведение зависит от флага приглашений при создании учётной записи.
[AuthAccountManager](../../src/Flow.Auth/Security/AuthAccountManager.cs) сохраняет требование
в профиле Identity. [EmailInvitations](../../src/Flow.Auth/Security/EmailInvitations.cs) передаёт код
во фрагменте ссылки, подтверждение выполняется через POST. [Отправитель SMTP](../../src/Flow.Auth/Security/SmtpInvitationMailer.cs)
требует STARTTLS. При отказе почты остаётся возможность повторить отправку.
Проверки см. в [InvitationTests](../../tests/Flow.Auth.Tests/InvitationTests.cs).

Экран [Specs](../../src/Flow.Client/Pages/Specs.razor) открывается в меню проекта при наличии
`RunAgent`. [AgentRunPicker](../../src/Flow.Client/Components/AgentRunPicker.razor) позволяет менять модель и уровень
для черновика, уточнений, декомпозиции и схемы. [SpecDiagram](../../src/Flow.Client/Components/SpecDiagram.razor)
показывает переходы и формирует файл draw.io локально. Права, источники и версии описаны в [разделе 07](07-ai-specs.md).

## Соседние страницы

- `docs/Wiki/03-application.md` — `Flow.Application`: команды и запросы, хендлеры, `IMediator`.
- `docs/Wiki/05-api.md` — `Flow.Api`: хост, `InProcessFlowApi` (реализация `IFlowApi`, которую инжектят страницы Flow.Client), OpenAPI, MCP, health-пробы.