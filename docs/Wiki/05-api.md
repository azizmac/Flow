# Flow.Api — хост: JSON-API, Auth-модуль, Blazor-интерфейс и MCP

Проект: H:\Flow (C#/.NET 10, трекер задач). Слой: `src/Flow.Api` — startup-проект и единственный исполняемый хост. Ссылки проектов: `Flow.Application`, `Flow.Client` (Razor-компоненты), `Flow.Auth` (RCL), `Flow.Infrastructure`, `Flow.Shared`. Пакеты: `ModelContextProtocol.AspNetCore` 2.2.0 (MCP-сервер), `Microsoft.AspNetCore.OpenApi` 10.0.12 (документ Swagger), `Swashbuckle.AspNetCore.SwaggerUI` 10.2.3 (только UI), `Microsoft.EntityFrameworkCore.Design` (нужен самому startup-проекту для `dotnet ef`).

## Назначение хоста

Один процесс (`dotnet Flow.Api.dll`, Kestrel) держит в себе всё приложение:

- **JSON-API** — MVC-контроллеры (`Controllers/`), все они уезжают под префикс `/api` (`Routing/ApiPrefixConvention`), принимают только Bearer-токен OpenIddict (`aud = flow-api`); cookie под `/api` не принимается вовсе.
- **Auth-модуль** — RCL `Flow.Auth`: Razor Pages входа (`/account/login`) и смены пароля, OpenIddict server (`/connect/authorize|token|endsession|userinfo`), bootstrap-учётка; подключается `AddAuthModule(builder.Configuration, builder.Environment)`.
- **Blazor Interactive Server** — библиотека компонентов `Flow.Client` рендерится этим же хостом: `Components/App.razor` — корневой документ (замена `index.html` времен WebAssembly), `Components/Routes.razor` — роутер и слои MudBlazor. Режим `InteractiveServerRenderMode(prerender: false)` — prerender выключен намеренно (иначе каждый `OnInitializedAsync` выполняется дважды, а JS-интероп в prerender недоступен). Страницы ходят за данными через `IFlowApi` → `Client/InProcessFlowApi` (внутри процесса, без HTTP).
- **MCP-сервер** — Streamable HTTP на `/mcp` (`Mcp/`) для агентов и IDE, только Bearer.
- **Статика интерфейса** — `wwwroot/` хоста: `css/` (app.css ~177 КБ, mud-overrides.css ~37 КБ, tokens.css ~5 КБ), `js/` (flow-editor.js ~506 КБ — бандл CodeMirror, грузится лениво; flow.js ~34 КБ — pointer-drag, хоткеи, ленивая загрузка редактора, submitPost), `brand/` — svg-логотипы; favicon.png, apple-touch-icon.png, icon-192.png. Отдаётся `app.MapStaticAssets().AllowAnonymous()`.
- **Health-пробы** — `/health/live` и `/health/ready`, анонимные (см. «Bootstrap и миграции при старте»).

HTTP-клиента, `ApiBaseUrl` и sessionStorage у страниц не осталось: серверный рендер заменил отдельный клиент; сессия браузера — cookie `flow.auth`, страницы исполняются в том же процессе, что и Flow.Application.

## Конвейер запроса

### Порядок в Program.cs

1. `Configure<BootstrapOptions>` → `AddAuthModule` (hosted `AuthDatabaseInitializer`) → `AddHostedService<BootstrapOwnerSeeder>` → `AddFlowInfrastructure` → `AddFlowSearch` → `AddFlowApplication` → `AddHostedService<RepositorySyncRecoveryService>` → `IGitSecretProtector` = `DataProtectionGitSecretProtector` → `AddControllers` (фильтр `ApiExceptionFilter`, глобальный `ProducesResponseType<ApiError>(401)`, конвенция `ApiPrefixConvention("api")`) → `AddRazorPages` → `AddFlowSwagger` → `AddFlowMcp`.
2. `AddRazorComponents().AddInteractiveServerComponents()`, `AddCascadingAuthenticationState`, `AddFlowClientServices`, `AddScoped<IFlowApi, InProcessFlowApi>`.
3. `AddResponseCompression` (Brotli + Gzip, `EnableForHttps = true` — тела ответов не содержат секретов, BREACH не применим).
4. `FallbackPolicy = RequireAuthenticatedUser` — закрыто всё; исключения — явные `[AllowAnonymous]`: health-пробы, OIDC-эндпоинты, страница входа, статика, logout, Git-вебхук.
5. `AddHttpContextAccessor`, `AddScoped<IActorAccessor, ClaimsActorAccessor>`.
6. `AddHealthChecks().AddCheck<ReadinessHealthCheck>("ready", tags: ["ready"], timeout: 2s)`.
7. CORS-политика `FlowClient` (пустой список из `Cors:Origins` — оставлена только ради отката на старый WASM-образ).
8. Конвейер: `UseResponseCompression` → `MapStaticAssets().AllowAnonymous()` → `UseCors` → `UseAuthentication` → `UseAuthorization` → `UseAntiforgery` → `UseFlowSwagger` (после UseAuthorization намеренно — иначе FallbackPolicy не накроет статику UI) → `MapHealthChecks` ×2 → `MapPost("/account/logout", …).DisableAntiforgery().AllowAnonymous()` → `MapRazorPages` → `MapControllers` → `MapFlowMcp` → `MapRazorComponents<App>().AddInteractiveServerRenderMode().AddAdditionalAssemblies(typeof(MainLayout).Assembly)`.

### Схема-диспетчер (AuthConstants.SmartScheme, регистрирует Flow.Auth)

Дефолтной схемой стоит policy-scheme `Flow` (`AuthConstants.SmartScheme`, Flow.Auth/Security/AuthConstants.cs), `ForwardDefaultSelector`:

| Запрос | Схема | Почему |
|---|---|---|
| путь под `/api` | OpenIddict Validation (Bearer) — **даже без заголовка Authorization** | клиенту API некуда показать 302 на вход; он получает честный 401 с `WWW-Authenticate` |
| путь под `/mcp` | схема `FlowMcp` (MCP SDK) | токен проверяет та же OpenIddict Validation (`ForwardAuthenticate`), но 401 несёт `resource_metadata` (RFC 9728) для OAuth-discovery клиента MCP |
| остальное + заголовок `Authorization: Bearer` | OpenIddict Validation | любой запрос с Bearer уходит в Bearer независимо от пути |
| остальное | cookie `flow.auth` (Identity Application scheme) | сессия серверных страниц; `SameSite=Lax`, lifetime 8 ч sliding, `LoginPath=/account/login`, `OnValidatePrincipal = CookieSessionValidator.ValidateAsync` (сверка SecurityStamp — cookie деактивированного не доживает 8 часов) |

Практический смысл для маршрутов: `/api/**` и `/mcp` — только Bearer; страницы, `/files/{id}`, `/avatars/...`, `/swagger`, Razor Pages Auth — cookie. Двухсхемность маршрутов `/files/{id}` и `/avatars/...` обеспечивается тем, что они вне префикса и без `[ApiController]` (селектор смотрит на заголовок, а не на путь).

### Актор

`Auth/ClaimsActorAccessor` (scoped, один HttpContext — один actor): claim `sub` JWT, с фолбэком на `ClaimTypes.NameIdentifier` (MapInboundClaims выключен — имя claim не переписывается; читаем оба на всякий случай); не Guid → `null`. Контроллеры зовут `actor.Require()` — нет актора → `UnauthorizedActorException` → 401. В MCP и `InProcessFlowApi` роль актора играют те же claim'ы, но берутся из `HttpContext.User` и `AuthenticationStateProvider` соответственно.

### ApiExceptionFilter (Auth/ApiExceptionFilter.cs)

`IExceptionFilter`, регистрируется глобально на контроллеры:

| Исключение | Код | Тело |
|---|---|---|
| `UnauthorizedActorException` (нет профиля или деактивирован) | 401 | `{ "message": … }` |
| `ForbiddenException` (роль не позволяет) | 403 | `{ "message": … }` |
| `ProjectNotFoundException` (приватный проект — скрыт) | 404 | `{ "message": … }` |
| прочее | не перехватывает | — |

Ошибки ввода (`ArgumentException` / `InvalidOperationException` → 400) контроллеры ловят сами. Тело ошибок — `Controllers/ApiErrors.cs`: `ApiError(message)` (400/401/403/409), `DuplicateAttachmentError(message, attachmentId)` (409 загрузки), `ReindexAccepted(enqueued)` (202). 404 без тела `[ApiController]` превращает в ProblemDetails — поэтому там тела нет. Глобальный `ProducesResponseType<ApiError>(401)` добавлен один раз в `AddControllers` — только метаданные для Swagger.

### Клиент: InProcessFlowApi (Client/)

`IFlowApi` (контракт Flow.Client) реализует partial-класс `InProcessFlowApi` из ~30 файлов (`InProcessFlowApi.cs` + срезы по областям: Boards, Tasks, Users, Attachments, Search, Sprints, Kanban, Git, Dashboards, …). Страницы Blazor не ходят к себе по HTTP:

- **Личность**: `AuthenticationStateProvider.GetAuthenticationStateAsync()` → claim `sub` (токен) или `NameIdentifier` (cookie-схема Identity); не Guid → `UnauthorizedActorException` «Нужно войти заново».
- **Изоляция**: каждый вызов — свой DI-scope (`Scoped<T>`): без этого весь circuit делил бы один `FlowDbContext` и EF падал на параллельных операциях.
- **Коды**: `Guard` повторяет перевод исключений контроллеров один в один (401/403/404/400 + `FqlException` → 400 с `FqlError`), потому что на Ok/NotFound/Conflict/Unauthorized/Forbidden завязаны все экраны; результат — `ApiResult<T>` (`Success(value, HttpStatusCode)` / `Fail(message, code)`, 404 для Delete — `Success(false, NotFound)`).
- **Ответы API сжаты** (`UseResponseCompression` — первым в конвейере): Brotli + Gzip, сжатие и HTML-страниц, и JSON; статика отдаётся `MapStaticAssets` с предсжатыми вариантами по `Accept-Encoding`.
- `Program` объявлен `public partial` — для `WebApplicationFactory` в Flow.Api.Tests и Flow.Auth.Tests.

## Контроллеры

Все маршруты ниже — с префиксом `/api` (его вешает `ApiPrefixConvention` на все `[ApiController]`; без префикса живут только `FilesController`, `AvatarsController`, `GitWebhookController` и минимальные эндпоинты Program.cs). Все контроллеры тонкие: достают actor через `IActorAccessor.Require()`, шлют команду/запрос в MediatR, переводят результат в код. **Права проверяет Flow.Application** (`IPermissionService.Ensure*`), поэтому в колонке «Право» — правило хендлера; исключения прав приходят сюда через `ApiExceptionFilter` (403/404) или ловятся контроллером.

Коды ответов во многих строках опущены до «400/403/404»: это стандартная тройка — `BadRequest(ApiError|{message})` на `ArgumentException`/`InvalidOperationException`, 403/404 из фильтра, 404 «нет сущности» на `null` из запроса.

| Контроллер | Маршруты (метод + путь после /api) | Коды | Право (Application) |
|---|---|---|---|
| `AboutController` | GET `about` | 200 | любая роль (актор не требуется) |
| [AgentsController](../../src/Flow.Api/Controllers/AgentsController.cs) | GET и PUT `agents/boards/{boardId}/settings`, GET `agents/boards/{boardId}/models` | 200/400/403/404 | Чтение настроек по видимости проекта. Полный каталог и запись требуют `ManageGit`. [Поля и примеры](../OpenCode_setup.md) |
| `AgentsController` | GET `agents/boards/{boardId}/run-models` | 200/403/404 | `RunAgent`, выбор модели и уровня в пределах режима проекта |
| [AiController](../../src/Flow.Api/Controllers/Ai/AiController.cs) | POST `ai/specs`, `ai/specs/{id}/decompose`, `ai/specs/{id}/diagram` | 200/400/403/404/409/502 | `RunAgent`, для сохранённой версии проверяются автор и проект. [Контракт и ограничения](07-ai-specs.md) |
| `AgentsController` | POST `agents/task-requirements`, POST `agents/test` | 200/400/403/404/502 | `RunAgent` в выбранном проекте, подтверждение подписки. Для анализа требований также нужна правка или создание задачи |
| `AttachmentsController` | GET `tasks/{taskId}/attachments`; POST `tasks/{taskId}/attachments` (**multipart, поле `file`, RequestSizeLimit 64 МБ**); GET `attachments/{id}/content?inline=` (bool!); DELETE `attachments/{id}` | 200; 201/400/403/404/**409** (`DuplicateAttachmentError`); 200 octet-stream/404; 204/403/404 | upload: Member+ (`EnsureCanAttach`); delete: автор или Admin+; чтение — видимость задачи |
| `AvatarsController` | GET `/avatars/{userId:guid}/{fileName}`; GET `/avatars/{**rest}` → 404 | 200/404 | FallbackPolicy (любая сессия); проверки прав на чтение аватара нет |
| `BoardsController` (CRUD и доступ) | POST `boards` (201/400/403/**409** key taken); GET `boards`; GET `boards/{id}`; PATCH `boards/{id}/name`; DELETE `boards/{id}` (204/403/404); GET `boards/my-access`, GET `boards/{id}/my-access`; GET `boards/{id}/members`; PUT/DELETE `boards/{id}/members/{userId}`; PUT/DELETE `boards/{id}/groups/{groupId}`; PUT `boards/{id}/visibility`; PUT `boards/{id}/default-role` | 200/201/204/400/403/404/409 | Create: глобальный Admin+; rename: RenameProject; delete: глобальный Admin+ и DeleteProject; участники/groups/visibility/default-role: ManageMembers (роль не выше своей; «последний админ приватного» — 400) |
| `BoardsController` (конфигурация) | POST `boards/{id}/task-types`; PATCH `boards/{id}/task-types/{typeId}`; POST `boards/{id}/statuses`; PATCH `boards/{id}/statuses/{statusId}` (wipLimit/clearWipLimit); DELETE `boards/{id}/statuses/{statusId}?moveTo=`; PUT `boards/{id}/statuses/order`; GET/PUT `boards/{id}/workflow` (+`?typeId=` — workflow типа), DELETE `boards/{id}/workflow?typeId=`; PUT `boards/{id}/done-column-days` (1…365); POST `boards/{id}/repositories/{repositoryId}/sync` | 200/400/403/404/409 (sync: уже идёт); 400 workflow — тупики Restricted, чужой статус, дубль пары | ManageConfig (типы/статусы/workflow/экраны/done-columns); sync: ManageGit |
| `BoardTemplatesController` | GET `board-templates`; POST `boards/{id}/save-as-template` (201); DELETE `board-templates/{id}`; POST `boards/{id}/apply-config/preview`; POST `boards/{id}/apply-config` | 200/201/204/400/403/404 | Save/Delete: глобальный Admin+; Apply: ManageConfig в каждой цели |
| `CommentsController` | GET/POST `tasks/{taskId}/comments` (POST 201); PATCH/DELETE `comments/{id}`; GET `tasks/{taskId}/activity` | 200/201/204/400/403/404 | comment: Member+; edit: автор; delete: автор или Admin+; чтение — все роли |
| `CustomFieldsController` | POST `boards/{boardId}/custom-fields`; PATCH `boards/{boardId}/custom-fields/{fieldId}`; PUT `boards/{boardId}/custom-fields/order`; PATCH `tasks/{id}/custom-fields` | 200/400/403/404 (ответ на правку определений — `BoardResponse` целиком) | определения: ManageConfig; значения задачи: правка задачи |
| `DashboardsController` | GET `dashboards`; GET `dashboards/default` (**204** — нет стартового); GET/POST/PATCH/DELETE `dashboards/{id}`; POST `dashboards/{id}/widgets`; PATCH/DELETE `dashboards/{id}/widgets/{widgetId}`; GET `dashboards/{id}/widgets/{widgetId}/data` | 200/201/204/400 (битый FQL — `{message, position, length}`; сетка 12 колонок; ≤ 30 виджетов)/403/404; **ошибка данных виджета — 200 с полем `error`** | правка: автор; удаление: автор, общий — ещё Admin+; данные — права смотрящего |
| `FilesController` | GET `/files/{id:guid}`; GET `/files/{**rest}` → 404 | 200/304/404 | сессия (cookie); без неё 302 на `/account/login?ReturnUrl=…`; прав на чтение вложений в Flow нет |
| `FiltersController` | GET `filters`; GET/PATCH/DELETE `filters/{id}`; POST `filters` (201); PUT/DELETE `filters/{id}/star` | 200/201/204/400 (битый FQL)/403/404 | правка — автор; удаление — автор или Admin+ для общего; чужой личный — 404 |
| `GitController` | GET/POST `git/connections`; PATCH/DELETE `git/connections/{id}`; POST `git/connections/{id}/check`; GET `git/connections/{id}/available-repositories?q=`; POST `git/repositories` (201; вебхук не создался — в ответе `manualWebhookUrl`/`manualWebhookSecret` один раз); DELETE `git/repositories/{id}`; GET `git/repositories/{id}/deliveries`; POST `git/deliveries/{id}/retry` (не Failed — 400); POST `git/repositories/{id}/backfill` (202); GET `boards/{boardId}/repositories`; PUT/DELETE `boards/{boardId}/repositories/{repositoryId}` (PUT — тело необязательно); GET `tasks/{id}/development`; POST `tasks/{id}/development/branch`; POST `tasks/{id}/development/pull-request` | 200/201/202/204/400/403/404 | подключения и репозитории: глобальный Admin+; привязка: ManageGit; ветка/PR: WriteGit; «Разработка» — видимость проекта |
| `GitWebhookController` | POST `/hooks/git/{repositoryId:guid}` (**вне /api, `[AllowAnonymous]`, RequestSizeLimit 5 МБ, `IgnoreAntiforgeryToken`**) | **202** принято / **200** повтор доставки / **401** неверная подпись (без тела) / **404** репозиторий неизвестен или выключен / **400** / **413** тело больше 5 МБ | подпись по сырому телу (`GitWebhookReceiveCommand`); разбор — воркером |
| `GroupsController` | GET `groups`; POST `groups` (201); PATCH/DELETE `groups/{id}`; PUT/DELETE `groups/{id}/members/{userId}` | 200/201/204/400/403/404 | чтение — все; правки — глобальный Admin+ |
| `MilestonesController` | GET `boards/{boardId}/milestones`; GET `milestones/{id}`; POST `boards/{boardId}/milestones`; PATCH `milestones/{id}`; PUT `milestones/{id}/boards` (общая веха); DELETE `milestones/{id}`; PATCH `tasks/{id}/milestone`; PATCH `tasks/{id}/team` | 200/204/400/403/404 (POST — тоже 200) | CRUD/Share: ManageMilestones (Share — право и во владельце, и в каждом добавляемом); поле задачи: правка задачи; team: правка задачи, 400 — группа не «команда» |
| `PermissionSetsController` | GET `permission-sets`; POST `permission-sets` (201); PATCH/DELETE `permission-sets/{id}` | 200/201/204/400/403/404 | чтение — все; правит Owner; встроенные наборы не правятся |
| `ScreensController` | GET `boards/{boardId}/screens`; PUT/DELETE `boards/{boardId}/screens/{type}/{context}` (`type` = `default` или Id типа; `context` = create/detail) | 200/400 (неизвестное поле, дубль, чужой тип)/403/404; ответ — `BoardResponse` | ManageConfig |
| `SearchController` | GET `search?q=&types=&boardId=&includeArchived=&mode=&limit=&offset=&rerank=`; GET `search/status`; POST `search/reindex` | 200/**404 — поиск выключен** (`Search:Enabled=false`)/400 (пустой запрос, неизвестный тип); status: 200/403; reindex: **202** `ReindexAccepted`/400/403 | выдача — любая роль; status: Admin+; reindex: Owner |
| `SprintsController` | GET/POST `boards/{boardId}/sprints`; PATCH `sprints/{id}`; POST `sprints/{id}/start`; POST `sprints/{id}/complete`; DELETE `sprints/{id}`; GET `sprints/{id}/report`; GET `boards/{boardId}/backlog`; PATCH `tasks/{id}/sprint` | 200/204/400 (не запланированный, уже идёт другой, конец ≤ началу; завершённый/чужой спринт)/403/404 (POST — тоже 200) | CRUD: ManageSprints (Developer+); перенос задачи: правка задачи; чтение — любая роль |
| `TaskRecurrenceController` | GET/PUT/DELETE `tasks/{id}/recurrence`; GET/POST `tasks/{id}/recurrence/preview?count=` | 200/204/400 (интервал, день месяца, даты)/403/404 | права — правка задачи-образца |
| `TaskRestructureController` | GET `tasks/by-code/{code}` (живой или прежний код); POST `tasks/{id}/merge`; POST `tasks/{id}/split` (201, 1–20 частей); POST `tasks/{id}/move/preview`; POST `tasks/{id}/move` | 200/201/400/403/404 | merge: правка обеих; split: правка + CreateTask; move: правка каждой задачи поддерева + CreateTask в целевом |
| `TasksController` | см. ниже | — | — |
| `TaskTemplatesController` | GET/POST `boards/{boardId}/task-templates`; PUT/DELETE `task-templates/{id}`; POST `tasks/{id}/save-as-template` (201) | 200/201/204/400/403/404 | ManageTaskTemplates (Developer+); список — все, кто видит проект |
| `UsersController` | POST `users` (201/400/403/**409**); GET `users?includeInactive=`; GET `users/search?q=&limit=`; GET `users/me` (401 — нет профиля); GET/PATCH `users/me/preferences`; PUT/DELETE `users/me/avatar` (**multipart, RequestSizeLimit = AvatarLimits.MaxBytes 5 МБ + 1 МБ**; DELETE — повтор не ошибка); GET `users/{id}`; GET `users/by-username/{username}`; PATCH `users/{id}`; PATCH `users/{id}/username` / `/email` (409 — занято); PATCH `users/{id}/role`; POST `users/{id}/password` (204; свой — с текущим, чужой — сброс Owner); PUT/DELETE `users/{id}/links/{type}`; POST `users/{id}/deactivate` / `/activate`. **DELETE `users/{id}` нет намеренно** — только деактивация | 200/201/204/400/401/403/404/409 | Create: Admin+, не выше своей; профиль/ссылки/аватар: свой или Admin+; username/email/пароль: свой или Owner; роль: матрица + «последний Owner» 400; activate/deactivate: Owner; preferences — только свои (маршрута с `{id}` нет) |

### TasksController (маршруты без общего [Route])

| Метод + путь | Коды | Право |
|---|---|---|
| POST `boards/{boardId}/tasks` (принимает `templateId`, `assigneeId`, `customFields`) | 201/400/403/404 | CreateTask; обязательные поля экрана create |
| GET `boards/{boardId}/tasks?assigneeId=` | 200 | видимость проекта |
| GET `tasks` (фильтры boardId/assigneeId/unassigned/statusId/statusType/q/typeKind/priority/parentId/fql; `cursor` или `offset+limit`; `sort`/`dir`) | 200 `TaskListResponse` (items+matched+total), 400 (битый FQL, неизвестное число enum) | видимость проектов; FQL биндится правами actor |
| GET `tasks/{id}` | 200/404 | видимость |
| PATCH `tasks/{id}` (title/description/statusId/typeId/priority) | 200/400 (**workflow-отказ: `{message, reasons[]}`**)/403/404 | правка задачи |
| PATCH `tasks/{id}/assignee` (null — снять) | 200/400/403/404 | Assign / AssignAnyone |
| PATCH `tasks/{id}/due-date` (null — снять; раньше начала — 400) | 200/400/403/404 | правка |
| PATCH `tasks/{id}/schedule` (startDate+dueDate) | 200/400/403/404 | правка |
| PATCH `tasks/{id}/estimate` (storyPoints/estimateMinutes) | 200/400 (вне диапазона)/403/404 | правка |
| PATCH `tasks/{id}/parent` (null — снять; ниже/чужой уровень — 400) | 200/400/403/404 | правка |
| POST `tasks/{id}/rank` (afterId/beforeId/**statusId**/**sprintId**/**toBacklog**) | 200/400 (workflow при переносе в колонку: `{message, reasons}`)/403/404 | правка; перенос в спринт — через `TaskSprints.MoveAsync` |
| GET `tasks/calendar?from=&to=&…` (окно ≤ 100 дней, лимит 1000 + truncated) | 200/400/404 | видимость |
| GET `tasks/board` (канбан: statusId/statusType/other/offset/limit — догрузка одной колонки) | 200/400/404 | видимость |
| GET `tasks/{id}/transitions` (для каждого статуса — allowed+reasons) | 200/404 | видимость |
| GET `tasks/query/suggest?q=&pos=` | 200 | — |
| GET/POST `tasks/{id}/links` (POST: `targetId`/`targetCode`, `inward`); DELETE `links/{id}` | 200/**201** (cycleWarning — цикл Blocks)/400/403/**409** дубль; 204/404 | правка любой из двух задач |
| GET `boards/{boardId}/blocks` (стрелки роадмапа) | 200/404 | видимость |
| GET/POST `tasks/{id}/checklist`; PATCH/DELETE `tasks/{id}/checklist/{itemId}`; PUT `tasks/{id}/checklist/order` | 200/400/403/404 — ответ чек-листом целиком | правка задачи |
| GET `boards/{boardId}/tree?rootId=&maxDepth=&…` | 200/400/404 | видимость |
| DELETE `tasks/{id}?cascade=` (с подзадачами без флага — 400) | 204/400/403/404 | правка каждой задачи поддерева |
| GET `tasks/{id}/similar?limit=` | 200/404 (поиск выключен) | любая роль |

### Минимальные эндпоинты Program.cs (вне контроллеров)

| Маршрут | Метод | Атрибуты | Что делает |
|---|---|---|---|
| `/health/live` | GET | `AllowAnonymous`, predicate `_ => false` | «процесс жив», БД не трогает; ответ `Healthy`/`Unhealthy` |
| `/health/ready` | GET | `AllowAnonymous`, predicate по тегу `ready` | `ReadinessHealthCheck`: `CanConnectAsync` (таймаут 2 с); Unhealthy — под уходит из Endpoints |
| `/account/logout` | POST | `DisableAntiforgery`, `AllowAnonymous`, `ExcludeFromDescription` | `SignOutAsync(IdentityConstants.ApplicationScheme)` → `LocalRedirect("/")`; только POST — на GET чужая страница смогла бы разлогинить (cookie SameSite=Lax уходит при навигации верхнего уровня); антифоржери-токен не нужен: кросс-сайтовый POST cookie не донесёт, а кнопка живёт внутри circuit (`flow.submitPost`) |
| статика | GET | `MapStaticAssets().AllowAnonymous()` | `wwwroot/` хоста + `_content/` RCL (MudBlazor, Flow.Auth); `MapStaticAssets` сам выбирает предсжатое представление по `Accept-Encoding` |

Признака живости на `/` больше нет: `app.MapGet("/", …)` удалён — он дрался бы за `/` со страницей «Проекты» Razor Components.

### InProcessFlowApi: состав partial-классов

`Client/InProcessFlowApi.cs` — ядро (`ActorAsync`, `Scoped`, `Guard`, фабрики `Ok/NotFound/Missing/Conflict/Invalid`); срезы по областям (каждый — методы `IFlowApi`, зовущие `mediator.Send` с `ActorAsync()`): `.Boards` (крупнейший: CRUD, статусы, типы, workflow, участники, группы, видимость, шаблоны-конфиг), `.Tasks` (список/дерево/канбан/календарь/чек-листы/связи/ранг/планирование), `.Users`, `.Attachments`, `.Comments`, `.Search`, `.Sprints`, `.Kanban`, `.Git`, `.Dashboards`, `.Filters`, `.Groups`, `.Milestones`, `.PermissionSets`, `.Recurrence`, `.Restructure`, `.Screens`, `.TaskRequirements`, `.TaskTemplates`, `.Templates`, `.Workflow`, `.CustomFields`, `.About`, `.AgentRepositories`. Все страницы Flow.Client ходят за данными только через этот интерфейс — своего HTTP-слоя у клиента нет.

### Нестандартные места доставки файлов

**FilesController / AvatarsController** — вне `/api`, без `[ApiController]`, шаблоны с ведущим слэшем (не комбинируются с префиксом). Общая сборка заголовков — `Controllers/AttachmentDelivery.cs` (у `/api/attachments/{id}/content` ETag не ставится — ради него пришлось бы дважды читать строку вложения):

- `X-Content-Type-Options: nosniff` — всегда;
- `Cross-Origin-Resource-Policy: same-origin` — всегда (SameSite=Lax различает сайты, а не origin'ы; CORP не проверяется для CORS-одобренных запросов — `AllowCredentials` в политике `FlowClient` обнулил бы защиту);
- `Content-Security-Policy: sandbox` — только для inline (второй рубеж после белого списка типов);
- `Content-Disposition: inline|attachment` с `filename*` (RFC 5987 — кириллица и пробелы);
- `/files/{id}`: ETag от SHA-256 (`ContentHash`), `If-None-Match` → **304**, `Cache-Control: private, no-cache` (удаление вложения должно действовать мгновенно); поток из S3 — `Content-Encoding: identity` и длина руками;
- `/avatars/{userId}/{fileName}`: `Cache-Control: private, max-age=31536000, immutable` — имя файла новое при каждой загрузке, новый аватар приходит по новому адресу;
- оба контроллера имеют catch-all маршрут (`/files/{**rest}`, `/avatars/{**rest}`) → 404, чтобы мусор в адресе не отдавал HTML-страницу «не найдено» под ссылкой `download`.

**GitWebhookController** — приём доставок GitHub/GitLab/Gitea/Forgejo: сырое тело читается в память (до 5 МБ, `[RequestSizeLimit]` + проверка `ContentLength` → 413), заголовки и тело уходят в `GitWebhookReceiveCommand` — проверка HMAC-подписи, повтор по Id доставки → `Duplicate` (200 без обработки), событие нормализуется и пишется в `GitIntegrationJob`; разбор — фоновым воркером, хостингу отвечает за ~10 секунд. Неверная подпись — 401 без тела и запись в лог Warning.

### RequestSizeLimit (три места)

| Маршрут | Потолок | Смысл |
|---|---|---|
| POST `tasks/{taskId}/attachments` | 64 МБ (`RequestCeilingBytes`) | выше `Attachments:MaxFileBytes` намеренно: настройка может подрасти без пересборки; поднимать настройку выше потолка нельзя |
| PUT `users/me/avatar` | `AvatarLimits.MaxBytes` (5 МБ) + 1 МБ | запас над лимитом на multipart-заголовки |
| POST `/hooks/git/{id}` | 5 МБ | `GitWebhookController.MaxBodyBytes` |

### Форматы ошибок, общие для всех контроллеров

- `{ "message": "…" }` — `ApiError` и анонимные `new { ex.Message }`: 400 (ввод и бизнес-правила), 401/403 (фильтр), 409. В коде контроллеров типы то `ApiError`, то анонимный объект — на клиенте это неважно (поле одно), в Swagger-схеме различаются.
- `{ "message", "position", "length" }` — `FqlErrorResponse` (из Flow.Shared): битый FQL в `GET /tasks?fql=`, `tasks/board`, `tasks/calendar`, `boards/{id}/tree`, `boards/{id}/backlog`, `filters`, `dashboards/{id}/widgets`; place/length подчёркивает клиент в строке запроса.
- `{ "message", "reasons": [ … ] }` — отказ workflow при смене статуса / переносе в колонку (`TaskUpdateCommand` и `SendUpdate` в TasksController): 400, причины — русским текстом от `TransitionGuard`.
- `{ "message", "attachmentId" }` — `DuplicateAttachmentError` (409 загрузки).
- `{ "enqueued" }` — `ReindexAccepted` (202 переиндексации).
- 404 без тела — `[ApiController]` превращает пустой 404 в ProblemDetails (поэтому контроллеры просто зовут `NotFound()`).

### wwwroot (обзор)

| Путь | Размер | Что это |
|---|---|---|
| `css/tokens.css` | ~5 КБ | дизайн-токены Flow (источник истины; копия живёт в Flow.Auth и копируется целиком при правках) |
| `css/app.css` | ~177 КБ | стили из макета: классы экранов, `.ds-*` поля форм, сетки |
| `css/mud-overrides.css` | ~37 КБ | переопределения Material: сброс min-width кнопок, размеры полей, поповеры `.flow-pop`, тосты, `.flow-grid` — новые правила против библиотеки пишем только сюда |
| `js/flow.js` | ~34 КБ | клиентский JS: pointer-drag-зоны (канбан, роадмап, сетка дашбордов), стеки фокуса, хоткеи, ленивый `loadEditor`, `submitPost`, drop-зоны вложений; порядок загрузки в App.razor: flow.js → MudBlazor.min.js → blazor.web.js |
| `js/flow-editor.js` | ~506 КБ | бандл CodeMirror 6 (стадия `editor` в Dockerfile пересобирает его из `src/Flow.Client/editor/flow-editor.src.js` поверх закоммиченного — отставший бандл в образ не попадёт) |
| `brand/`, favicon*.png | — | svg-логотипы и иконки |

Порядок подключения стилей в `App.razor` обязателен: MudBlazor → tokens → app → изолированные стили → mud-overrides; переставишь — поедет форма контролов.

## MCP-сервер (Mcp/)

Streamable HTTP на `/mcp` (пакет `ModelContextProtocol.AspNetCore`, режим `Stateless = true` — actor — claim `sub` текущего HTTP-запроса, балансировщику привязка к экземпляру не нужна). Сервер объявлен как `flow` / `Flow`, версия — из `AssemblyInformationalVersion`. `ServerInstructions` — строка с описанием модели (проект = ключ, задача = код, `me`/`none` для исполнителя) и **каталогом полей FQL из `FqlFields.All`** — тот же источник, что у биндера и подсказок, разойтись нечему. JSON-ответы — enum строками, null-поля не сериализуются (`McpSetup.JsonOptions`).

Инструменты — тонкий слой над `IMediator`, те же команды, что у API: права, видимость приватных проектов и журнал работают одинаково. Удаления, слияния и переноса между проектами нет намеренно (необратимые операции). Ошибки Application проходят через `McpContext.RunAsync` → `McpException` (текст уходит модели с `isError`; любое другое исключение SDK заменил бы безликим «An error occurred»).

### Инструменты

| Имя | Что делает | Параметры |
|---|---|---|
| `list_projects` | видимые пользователю проекты: ключ, имя, число задач | — |
| `get_project` | устройство проекта: статусы (в порядке workflow, с категориями и флагами initial/final), типы (неархивные), пользовательские поля; вызывать перед create/update | `project` — ключ, имя или Id |
| `search_tasks` | отбор задач: FQL и/или фильтры (складываются через AND), страница + `matched`, курсор `next` | `fql`, `project`, `assignee` (username/me/none), `text`, `limit` ≤ 100, `offset` |
| `get_task` | карточка целиком: описание, чек-лист, комментарии (опция) | `task` — код (PROJ-142, живой или прежний) или Id, `includeComments` |
| `create_task` | создаёт задачу (начальный статус, тип по умолчанию — если не переданы) | `project`, `title`, `description`, `type` (имя или вид), `priority`, `status`, `assignee`, `parent` |
| `update_task` | меняет название/описание/статус/тип/приоритет; смена статуса проходит workflow — при отказе причины | `task` + необязательные поля |
| `assign_task` | назначить или снять исполнителя | `task`, `assignee` (username/me/none) |
| `set_due_date` | поставить (`yyyy-MM-dd`) или снять срок | `task`, `dueDate?` |
| `add_comment` | комментарий (Markdown, @упоминания) | `task`, `body` |
| `add_checklist_item` | пункт чек-листа; ответ — чек-лист целиком | `task`, `text` |
| `update_checklist_item` | отметить пункт выполненным и/или изменить его текст | `task`, `itemId`, `done?`, `text?` |
| `whoami` | профиль пользователя, от имени которого работает сервер | — |
| `find_users` | активные люди по части username/имени/фамилии | `query`, `limit` ≤ 50 |
| `search` | поиск по смыслу и словам по задачам, комментариям, вложениям, проектам, людям; понимает `@username`, `PROJ-142`, `проект:KEY`, «мои», «просроченные» | `query`, `project?`, `types?`, `includeClosed`, `limit` ≤ 50 |

Разбор имён — `McpContext`: проект по ключу/имени/Id (скрытый и несуществующий неотличимы), задача по коду или Id, человек по username (можно с `@`)/`me`/`none`/Id, статус по имени или Id, тип по имени/Id/виду. Ответы — `McpViews.cs` (`McpTask`, `McpProject`, `McpUser`, `McpSearchHit`, …): имена вместо Guid, ссылки на карточки `Url` строятся от адреса, пришедшего от самого клиента MCP. `McpContext` scoped — кэш проектов/людей живёт ровно один вызов инструмента, снятый доступ действует со следующего.

### OAuth

- Клиент MCP — публичный `flow-mcp` (секция `Auth:McpClient`, сеет `ClientSeeder` Flow.Auth): code + PKCE + refresh; redirect_uri сверяется строкой целиком (адреса Claude Code/Gemini/Codex `:33418/callback`, VS Code, OpenCode `:19876/mcp/oauth/callback`, Cursor, коннекторы Claude — в appsettings). DCR у OpenIddict нет.
- Диспетчер отправляет `/mcp` в схему `FlowMcp` (MCP SDK): `ForwardAuthenticate` → OpenIddict Validation (та же, что у `/api`), а 401 содержит `resource_metadata`.
- `McpSetup` регистрирует `ProtectedResourceMetadata` (RFC 9728): `Resource = {Auth:Issuer}/mcp` (RFC 8707 — клиент передаёт его в `resource`, OpenIddict 7 отклоняет незарегистрированный), authorization server = issuer, scopes — `flow-api` и `offline_access`, bearer method — header.
- Запрошенные `resource` попадают в `aud` рядом с `flow-api`. Тесты: `Flow.Api.Tests/McpApiTests` (клиент SDK, инструменты), `Flow.Auth.Tests/McpOAuthTests` (401 → метаданные → code+PKCE с resource → /mcp). Настройка клиентов — `docs/MCP.md`.

## OpenAPI / Swagger (OpenApi/SwaggerSetup.cs)

- Документ `/swagger/v1/swagger.json` строит встроенный генератор `Microsoft.AspNetCore.OpenApi` (`AddOpenApi("v1")` + документ-трансформер); UI на `/swagger` — `Swashbuckle.AspNetCore.SwaggerUI` (только страница, документ он не строит).
- Оба за входом: FallbackPolicy закрывает и эндпоинт документа, и статику UI (`UseFlowSwagger` ставится **после** `UseAuthorization`); без сессии браузер уводят на `/account/login`, после входа он возвращается на `/swagger`.
- Две security-схемы (в списке — «или», хватит любой, требование глобальное): `oauth2` — Authorization Code + PKCE у OpenIddict на том же origin (`/connect/authorize`, `/connect/token` — относительные URI, Swagger UI достраивает от origin страницы), публичный клиент `flow-client`, scope `flow-api`; `bearer` — готовый токен вручную. Адрес `{origin}/swagger/oauth2-redirect.html` обязан стоять в `Auth:Client:RedirectUris` (в appsettings — индекс 2), иначе OpenIddict ответит invalid_request.
- В документ попадают только `[ApiController]`-контроллеры; `/account/logout` исключён (`.ExcludeFromDescription()`); `/files/{id}`, `/avatars/...`, `/hooks/git/...`, health — вне документа.
- Схемы ответов — `[ProducesResponseType]` на действиях (действия возвращают `IActionResult`, без атрибута схемы нет); тела ошибок — типы из `Controllers/ApiErrors.cs`; 401 объявлен глобальным фильтром один раз в `AddControllers`.

## Bootstrap и миграции при старте

Порядок `AddHostedService` = порядок старта (хост поднимает hosted-службы строго по очереди регистрации):

1. **`AuthDatabaseInitializer`** (регистрирует `AddAuthModule`, Flow.Auth) — миграции `AuthDbContext` в схему `auth`, сид OpenIddict, bootstrap-учётка из секции `Bootstrap` (Id `11111111-…`).
2. **`BootstrapOwnerSeeder`** (Bootstrap/BootstrapOwnerSeeder.cs) — ждёт БД (`DatabaseReadiness.WaitAsync`, backoff 1→10 с, таймаут `Startup:DatabaseWaitTimeoutSeconds`, по умолчанию 60 с), применяет миграции `FlowDbContext` через `FlowDatabase.MigrateAsync` (Migrate + `ReloadTypesAsync` — pgvector-типы), затем `SeedBootstrapUserCommand` — профиль Owner с тем же Id (идемпотентно; роль отдаёт миграция ролей как самому раннему по CreatedAt). Флаг `Startup:RunMigrations=false` пропускает и миграции, и сидер (кластерный вариант: миграции катит Job).
3. Службы Infrastructure — воркер индексации (`AddFlowInfrastructure` / `AddFlowSearch`; повторный `AddFlowSearch` намеренно — состав сервисов читается в Program.cs, второй вызов ничего не регистрирует).
4. **`RepositorySyncRecoveryService`** (Flow.Infrastructure) — репозиториям в состоянии `Syncing` выставляет Failed («предыдущая синхронизация прервана»).

Особенности старта:

- **Режим `--migrate`**: флаг вырезается из args до создания builder'а (иначе провайдер командной строки съел бы следующий аргумент — строку подключения); Kestrel поднимается на `http://127.0.0.1:0` (loopback, эфемерный порт), `app.StartAsync()` гоняет те же hosted-службы и сразу `StopAsync()`. Отдельной копии логики миграций нет.
- **Идемпотентность**: оба сидера (учётка в Auth-модуле, профиль в ядре) при повторном старте — no-op; повторный запуск контейнера миграции не дублирует.
- **Клиент `flow-client`** сеет `ClientSeeder` Flow.Auth при старте Auth-модуля (его токен берёт Swagger UI); секция `Cors:Origins` и redirectUris WASM-адресов (`:5016`) помечены как снимаемые после отказа от откатного образа.
- **Порт не слушается до конца сидера**: Kestrel регистрируется внутри `builder.Build()` после всех `AddHostedService`, поэтому до миграций отвечает connection refused — не 503. Отсюда требование к манифесту: startupProbe с бюджетом ≥ `DatabaseWaitTimeoutSeconds` + время миграций; у проб `timeoutSeconds ≥ 3` (внутренний таймаут readiness-проверки 2 с).
- **Health**: `/health/live` — predicate `_ => false` (процесс жив, БД не трогает); `/health/ready` — `ReadinessHealthCheck` (тег `ready`, `CanConnectAsync` → Healthy/Unhealthy; причины — только в отчёте для логов). Оба `.AllowAnonymous()` — проба с 401 означала бы «не готов никогда».

## GitIntegration/ (хостовая половина)

Единственный файл — `DataProtectionGitSecretProtector` (singleton, реализует `IGitSecretProtector` из Application): токены Git-хостингов и секреты вебхуков в БД хранятся под DataProtection хоста с purpose **«Flow.Scm»**. Ключи — те же, что у cookie и антифоржери (`DataProtection:KeysPath`, в Docker — том `auth-keys`): при эфемерных ключах после рестарта `TryUnprotect` вернёт `null` (перехват `CryptographicException`), и подключение попросит ввести токен заново, а не упадёт. Purpose исторический «Scm» сохранён: на нём зашифрованы данные уже развёрнутой системы (как секция `Scm` и `SCM_PUBLIC_BASE_URL`).

## Конфигурация

Секции `appsettings.json` (в Docker задаются переменными окружения вида `Секция__Ключ`):

| Секция | Ключи и значения по умолчанию |
|---|---|
| `ConnectionStrings:Postgres` | `Host=localhost;Port=5432;Database=flow;Username=flow;Password=flow` (env `ConnectionStrings__Postgres` в docker) |
| `Startup` | `DatabaseWaitTimeoutSeconds: 60`; `RunMigrations` (по умолчанию true, в файле нет) |
| `Cors:Origins` | пусто — политика `FlowClient` живёт только ради отката на WASM-образ |
| `Auth` | `Issuer: http://localhost:5000`; `Client` — `flow-client` (redirectUris: :5016, :7062, `:5000/swagger/oauth2-redirect.html`); `McpClient` — `flow-mcp` (redirectUris: :33418 ×3, vscode.dev, `:19876/mcp/oauth/callback`, cursor://, claude.ai/com ×2); `BCrypt:WorkFactor: 12`; `AccessTokenLifetimeMinutes: 60`; `RefreshTokenLifetimeDays: 14`; `AllowInsecureHttp: false`; `UseEphemeralKeys: false` (тесты); `SigningCertificate`/`EncryptionCertificate` (PFX; в Docker отсутствующие создаются в volume `auth-certs`) |
| `DataProtection:KeysPath` | null; в compose — том `auth-keys` (cookie, антифоржери, секреты Git) |
| `S3` | `Endpoint: http://localhost:9000`, `AccessKey/SecretKey`, `Bucket: flow`, `UseSsl: false` |
| `OpenCode` | `BaseUrl: http://localhost:4096`, `Username/Password`, `ProviderId: lmstudio`, `ModelId: qwen3.6-35b-a3b`, `TimeoutSeconds: 1800` — для `AgentsController` |
| `Repositories` | `WorkspaceRoot: ./repository-workspaces`, `AgentWorkspaceRoot: /workspaces`, `GitTimeoutSeconds: 180` |
| `Attachments` | `MaxFileBytes: 26214400` (25 МБ), `MaxPerTask: 20`, `MaxTotalBytesPerTask: 104857600` (100 МБ) |
| `Search` | `Enabled: true`; `Embeddings` — `Enabled/Provider=Http/QueryEndpoint(:8081)/Model(Qwen3-Embedding-0.6B)/Dimensions=512/QueryInstruction/BatchSize=16/TimeoutSeconds=5`, `Vision` — `Enabled=false(:8083, Qwen3-VL-Embedding-2B, MaxBytes=8 МБ)`; `Indexing` — `PollIntervalSeconds=5/BatchSize=32/MaxAttempts=10/ChunkTokens=512/ChunkOverlap=64`; `Query` — `VectorTopN=50/TextTopN=50/RrfK=60/MaxLimit=50/HnswEfSearch=100`; `Rerank` — `Enabled=false(:8082, bge-reranker-v2-m3, TopN=10, MaxDocumentChars=1200)` |
| `Bootstrap` | `Enabled: true`, `Id: 11111111-…`, `Username: admin`, `Email: admin@flow.com`, `Password: admin` (читает только Auth-модуль; `BootstrapOptions` в Flow.Api пароль не имеет) |
| `Recurrence` | `Enabled: true`, `IntervalMinutes: 15`, `TimeZone: Europe/Moscow` |
| `Scm` | `PublicBaseUrl: null` (env `SCM_PUBLIC_BASE_URL`), `WorkerEnabled: true`, `PollIntervalSeconds: 5`, `DeliveryRetentionDays: 30`, `BackfillPullRequests: 100`, `BackfillCommitDays: 30`, `BackfillMaxCommits: 1000` — имя секции историческое, маршруты области уже `/api/git` |

Локально (`Properties/launchSettings.json`): профиль `http`, `http://localhost:5000`, `ASPNETCORE_ENVIRONMENT=Development`. В compose приложение слушает 8080 (`EXPOSE 8080` в Dockerfile).

## Dockerfile

Пять стадий, образ один — `flow-api` (отдельного frontend-контейнера нет):

1. **`base`** — `mcr.microsoft.com/dotnet/aspnet:10.0`; ставит `git` (нужен синхронизации репозиториев); `EXPOSE 8080`; комментарий про `USER $APP_UID` нет намеренно: Auth пишет сертификаты (`/certs`) и ключи DataProtection (`/keys`) в volumes, созданные от root.
2. **`editor`** — `node:22-alpine`: `npm ci` + `npx esbuild flow-editor.src.js --bundle --minify --format=iife --target=es2020` из `src/Flow.Client/editor/` — так образ нельзя собрать с бандлом CodeMirror, отставшим от исходника.
3. **`build`** — `dotnet/sdk:10.0`: копируются все семь .csproj (restore по кэшу), затем `COPY src/`, поверх закоммиченного бандла кладётся свежесобранный (`COPY --from=editor` → `wwwroot/js/flow-editor.js`), `dotnet build -o /app/build`.
4. **`publish`** — `dotnet publish … /p:UseAppHost=false` → `/app/publish`.
5. **`final`** — `base` + `ENV TZ=Europe/Moscow` (даты интерфейса форматируются по локальному времени процесса — `Services/Ru.cs`; пояс задаётся дефолтом образа, меняется `TZ` без пересборки) + копируется publish + `ENTRYPOINT ["dotnet", "Flow.Api.dll"]`.

## Сводка и пробелы

Страница собрана по реальному коду `src/Flow.Api` (кроме `bin/`/`obj/`) на дату чтения; факты расходятся с устаревшими комментариями — верить коду. Объём хоста: 23 контроллера + 15 MCP-инструментов + 2 health-пробы + logout + статика + Swagger.

Что прочитано: `Program.cs`; все контроллеры `Controllers/**` (23 контроллера, включая `FilesController`, `AvatarsController`, `GitWebhookController`, `AgentsController`, `AboutController`) и общие типы `ApiErrors`/`AttachmentDelivery`; `Auth/` (ApiExceptionFilter, ClaimsActorAccessor) и `AuthConstants` + схема-диспетчер из Flow.Auth; весь `Mcp/` (Setup, Context, Views, три набора инструментов — 15 инструментов перечислены полностью); весь `Bootstrap/`; `Routing/ApiPrefixConvention`; `OpenApi/SwaggerSetup`; `Client/InProcessFlowApi` (ядро Guard/Scoped/ActorAsync + состав срезов); `GitIntegration/DataProtectionGitSecretProtector`; `Components/App.razor` и `Routes.razor`; `Dockerfile`; `appsettings.json`; `launchSettings.json`; обзор wwwroot.

Пробелы и оговорки (сознательно не выдумывал):

- **Точные HTTP-коды части действий не аннотированы** `[ProducesResponseType]` (многие маршруты Tasks/Boards/Sprints/Milestones и др.): коды в таблице восстановлены по коду экшенов (`NotFound()`, `BadRequest(...)`, `Accepted()`, `CreatedAtAction` и т.п.), но не по атрибутам схемы — где в коде атрибута нет, там он в Swagger и отсутствует.
- **`SynchronizeGitRepositoryCommand`** (POST `boards/{id}/repositories/{repoId}/sync`) и воркеры Infrastructure (`SearchIndexingWorker`, Git-воркер, `RecurrenceWorker`) лежат вне `src/Flow.Api` — их внутренности здесь не разбирались, только регистрация и маршруты.
- **Внутренности Flow.Auth** (OpenIddict-конфигурация, BCrypt, bootstrap-сидер учётки, CookieSessionValidator) описаны по точке подключения в `Program.cs`, по `AuthConstants` и по участку `FlowAuthServiceCollectionExtensions` со схемой-диспетчером; полная картина — в вики-странице про Auth.
- **Содержимое `wwwroot/js` и `css`** описано по именам файлов, комментариям в `App.razor` и первым строкам `flow.js`; построчный разбор JS не делался. `flow-editor.js` — собираемый бандл (стадия editor).
- **Путь `/.well-known/oauth-protected-resource/mcp`** отдаёт middleware `AddMcp` пакета MCP SDK; в коде Flow.Api видна только регистрация `ProtectedResourceMetadata` (`McpSetup`), сам well-known-эндпоинт — ответственность пакета (путь зафиксирован в `docs/MCP.md`).
- **Права в колонке «Право»** взяты из комментариев контроллеров и документации слоя Application (вики `03-application.md`, `docs/TZ_*`), а не из повторного чтения хендлеров Flow.Application: сам Flow.Api права не проверяет, он только переводит исключения.
- Файл создан по состоянию кода на момент написания; при переезде маршрутов между контроллерами (как когда-то `MilestonesController` с `tasks/{id}/team`) таблицу нужно править вместе с кодом.
