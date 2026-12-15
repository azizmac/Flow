# ТЗ: MCP-сервер Flow (Model Context Protocol)

Статус: **draft** (этапы M1–M3 не начаты). Часть плана развития: после блока 5 (`TZ_git_integration.md`) — блок «агенты снаружи»: Flow уже умеет давать совет агенту (`/api/agents/*`), теперь внешние агенты (OpenCode, Claude и любой MCP-клиент) получают руки и глаза Flow.

## Исходное требование

Внешние LLM-агенты (OpenCode в data stack, локальный OpenCode/Claude на машине разработчика, другие MCP-хосты) должны обращаться к Flow по протоколу **MCP (Model Context Protocol)**: читать проекты/задачи/поиск и выполнять действия (создание и правка задач, комментарии, статусы) — с теми же правами, журналом и инвариансами, что и интерфейс.

## Принятые решения

- **MCP-сервер — отдельный проект `Flow.Mcp` (консольное приложение `flow-mcp`), а не эндпоинт внутри `Flow.Api`.**
  Сервер MCP — это *клиент* Flow, как и `Flow.Client`: он видит только `Flow.Shared` и ходит в JSON-API `/api` по HTTP. Никакой ссылки на `Flow.Application`/`Flow.Domain` — слойная архитектура не нарушается, и ни один инвариант (права, workflow, журнал, очередь поиска) не дублируется: всё это уже стоит на пути HTTP-запроса. Эндпоинт внутри хоста, наоборот, тащит в Blazor-хост долгоживущие MCP-сессии и смешивает «страницы + REST + протокол агентов» в одном процессе — против философии «один хост — один тип трафика».
- **Транспорт — stdio по умолчанию.** MCP-сервер stdio **запускается самим клиентом** (OpenCode/Claude запускают процесс): ни портов, ни compose-сервиса, ни нового контейнера — это важно, потому что Flow принципиально не публикует лишних портов. Streamable HTTP — опциональный режим (`serve --http`) для удалённых клиентов, этап M3.
- **Сервер действует от имени реального пользователя Flow, а не «бота».** Все команды Flow несут `ActorId`, права считаются по ролям в проекте, приватные проекты видят только участники. Если MCP работал бы от имени общего робота (grant `client_credentials`), ему пришлось бы выдать глобальный Owner — и модель прав из этапа 4A–4E перестала бы работать. Поэтому серверу выдаётся **MCP-токен пользователя** (этап M1): все действия приписываются этому пользователю, а 403/404 — это нормальные ответы, которые LLM учитывает. Grant `client_credentials` остаётся зарезервированным под настоящих роботов (как уже записано в `FlowAuthServiceCollectionExtensions`), для MCP он не используется.
- **SDK — официальный C# SDK `ModelContextProtocol` 2.2.0** (stable, 2026-08) + `ModelContextProtocol.AspNetCore` для HTTP-транспорта. Инструменты — декларативные типы `[McpServerToolType]`, транспорт stdio — `McpServer…RunAsync(stdin, stdout)`.
- **Инструменты — кураторский каталог (~30), а не 1:1-обёртка над 100+ эндпоинтами.** LLM лучше работает с меньшим набором осмысленных инструментов; остальное достижимо через FQL в `flow_list_tasks` (у Flow уже есть полноценный запрос-язык — это и есть главный «инструмент поиска»).
- **Описания инструментов — по-русски** (язык проекта и пользователей), имена — `flow_*`, snake_case. `instructions` сервера — русская шпаргалка для модели (см. §4).
- **Чтение и запись — в одном сервере**, но с выключателем `FLOW_MCP_READ_ONLY` (по умолчанию off): «дать агенту только посмотреть» — одним флагом, без отдельного образа.
- **Файлы, вложения, аватары, управление пользователями/ролями/конфигурацией — не в каталоге.** Загрузка файлов multipart-схемой из MCP нечестная (байты через JSON), а админ-операции (роли, деактивация, наборы прав) из LLM — источник катастроф. Это сознательно не закрываем: если понадобится — отдельным решением.

## 1. Состав и зависимости

```
src/Flow.Mcp/
  Flow.Mcp.csproj            net10.0, Exe, сборка `flow-mcp`
    refs: Flow.Shared, ModelContextProtocol (2.2.0), ModelContextProtocol.AspNetCore (2.2.0)
  Program.cs                 CLI: serve [--http --port 8901] | check | tools
  Options/McpOptions.cs      FLOW_API_URL, FLOW_MCP_TOKEN, FLOW_MCP_READ_ONLY,
                             FLOW_MCP_TIMEOUT_SECONDS (60), FLOW_MCP_AGENT_TIMEOUT_SECONDS (1800),
                             FLOW_MCP_MAX_RESULTS (50)
  Api/FlowApiClient.cs       typed-клиент поверх /api: DTO из Flow.Shared (те же формы JSON,
                             что отдаёт API), заголовок Authorization: Bearer <токен>
  Api/FlowApiError.cs        статус + message + (для FQL) position/length
  Tools/…                    [McpServerToolType]: BoardTools, TaskTools, SearchTools,
                             UserTools, WriteTools (M2: Checklist/Links/Sprint/Milestone)
  Resources/FlowResources.cs (M2) flow://me, flow://board/{key}, flow://task/{code}
tests/Flow.Mcp.Tests/
  Unit:  маппинг tool→HTTP (fake HttpMessageHandler): путь, query, тело, заголовки; таблица ошибок
  Integ: реальный хост Flow (Testcontainers, как Api.Tests) + MCP-сервер в памяти
        (SDK: RunAsync по паре стримов): initialize → tools/list → вызовы инструментов →
        проверка эффектов в БД через API
```

`Flow.slnx`: проект в папку `/src/`, тесты — в `/tests/`. Сборка и тесты — в CI как все остальные.

Порядок вызова: `flow-mcp serve` (stdio) → клиент MCP запускает процесс → `initialize` → `tools/list` → `tools/call flow_*` → `FlowApiClient` → `http://…/api/…` (Bearer) → Flow.Api (MediatR, права, журнал — без изменений).

## 2. Аутентификация: MCP-токен (этап M1)

### 2.1. Что это

Личный токен доступа пользователя к API Flow — по смыслу PAT (GitHub-style), а не пароль и не OAuth-флоу:

- выдаётся пользователем **для себя**, любой активной ролью (как личные настройки — «свои ключи меняет сам»);
- бессрочен, пока не отозван; отозван — мгновенно мёртв (хэш в БД, не JWT);
- принимается **везде под `/api`** как `Authorization: Bearer flow_mcp_…` — то есть это ещё и нормальный способ ходить в JSON-API без браузера (Swagger, curl, скрипты).

Почему не OAuth code+PKCE (`flow-client`): он работает, но требует браузера и loopback-порта, а токен живёт 60 минут и требует refresh-механики на клиенте. Для headless-агента PAT проще и безопаснее (мгновенный отзыв), а интерактивность — не требование. Почему не `client_credentials`: см. «Принятые решения» — нужен именно пользователь.

### 2.2. Модель

```
McpAccessTokens: Id (guid), UserId (FK Users, restrict), Name (≤ 80, подпись «за что/откуда»),
  TokenHash (varchar(64), unique) — SHA-256 от секрета,
  Prefix (varchar(12)) — для отображения «flow_mcp_ab…»,
  CreatedAt, LastUsedAt?
```

- Секрет: `flow_mcp_` + 24 случайных байта base64url (~43 символа). В БД — только SHA-256; сам секрет возвращается **один раз** в ответе на выдачу.
- `LastUsedAt` обновляется троттлингом (не на каждый запрос — не реже раза в минуту), best-effort, не блокирует ответ.
- Отказ в выдаче: нет (это самообслуживание, как `PUT /users/me/preferences`); деактивированный пользователь — `ActorResolver` как у всех команд (401).
- Миграция `AddMcpAccessTokens` — `Flow.Infrastructure`; хеширование секрета — в Application (чистая функция, тестируется без БД).

### 2.3. Приём токена в Bearer-конвейере

`/api` обслуживает OpenIddict Validation (JWT). Паттерн расширения — событие `OnMessageReceived` валидатора (подключается из `Flow.Api/Auth/McpBearerTokenHandler.cs` после `AddAuthModule`, т.к. нужен scoped-хранилище):

- заголовок `Authorization: Bearer flow_mcp_…` → поиск по `TokenHash` → успех: `context.Result = Success(claims { sub = UserId }, scheme)` — дальше всё как у JWT: `ClaimsActorAccessor` берёт `sub`, `ActorResolver` проверяет профиль, `FallbackPolicy` и CSRF-рассуждения не меняются;
- нет/отозван/чужой формат → `Failure` → честный 401 `{ message: "Недействительный MCP-токен." }` (без различения «нет» и «отозван» — не раскрывать);
- JWT-токены проходят ровно так, как сейчас (префикс `flow_mcp_` — маркер ветвления, JWT им не начинаются);
- cookie под `/api` по-прежнему не принимается вообще — инвариант «под `/api` только Bearer» сохраняется, просто Bearer расширяется вторым родным типом Flow.

Рассмотренная альтернатива (эндпоинт «обмен PAT → JWT» + кэш в MCP-сервере) отклонена: больше движущих частей на обе стороны, а JWT-чистота конвейера — косметика; PAT — собственное удостоверение Flow, а не чужое.

### 2.4. API

| Метод | Путь | Ответ |
|---|---|---|
| POST | `/api/mcp/tokens` `{ name? }` | 201 `{ id, name, token, createdAt }` — `token` показывается один раз |
| GET | `/api/mcp/tokens` | 200 список своих: `{ id, name, prefix, createdAt, lastUsedAt?, revoked? }` (отозванные — в конце, для истории) |
| DELETE | `/api/mcp/tokens/{id}` | 204; не свой — 404 (не 403 — не раскрывать существование) |

Команды/запрос — `Flow.Application/Features/Mcp/` (`McpTokenCreateCommand`, `McpTokenRevokeCommand`, `McpTokenListQuery`), хранилище — `IMcpAccessTokenStore` (Abstractions) + EF-реализация. Контракт — `Flow.Shared/Contracts/Mcp/McpTokenResponse.cs`.

### 2.5. Безопасность (инварианты)

- Токен не логируется нигде (ни в Flow.Api, ни в `flow-mcp`): логгеры не пишут заголовки Authorization; `check` показывает только префикс.
- Токен не попадает в вывод инструментов ни при каких условиях.
- Лимит выдачи: не более 10 активных токенов на пользователя (11-й — 400 «сначала отзовите старые»).
- `FLOW_MCP_TOKEN` в `.env`/конфиге клиента — `.env` уже в `.gitignore`; в `docker-compose.data.yml` токен — из `.env` (секрет раннера), в образ и логи не пишется.
- Выданный токен — полные права пользователя. UI (M2) и описание в `MCP_setup.md` предупреждают: токен выдавать только доверенному агенту.

## 3. Протокол, транспорт, сервер

- Спецификация MCP **2025-06-18** (реализация — SDK 2.2.0). Возможности сервера: `tools` (M1), `resources` + templates (M2), `prompts` (M3, опционально). Sampling, elicitation, roots — не используются.
- `serverInfo`: `name: flow`, `version` — InformationalVersion сборки (как `/api/about`).
- **`instructions`** (видит модель, это «AGENTS.md для Flow» — пишем один раз, качественно):

  > Flow — трекер задач: проекты (ключ `PROJ`) и задачи (код `PROJ-123`).
  > Поиск: `flow_search` — свободным языком (задачи, комментарии, проекты, люди, файлы, PR/коммиты);
  > `flow_list_tasks` — структурно, поддерживает FQL (`assignee = me`, `status = «в работе»`, `due < завтра` и т.д.; синтаксис подскажет `flow_fql_suggest`).
  > Задача по коду: `flow_find_task_by_code`. Статусы и типы — из `flow_get_project`;
  > разрешённые переходы — `flow_task_transitions` (workflow может запрещать переход — ответ 400 с причинами).
  > 404 — задача/проект не существует **или** это приватный проект без прав (не различается — не гадать, спросить).
  > 403 — нет права (роль в проекте). Списки пагинируются: `offset`/`limit ≤ 100`.
  > Писать (создавать/менять задачи) — только явными инструментами записи; ответ создания содержит код задачи.

- **stdio-режим**: `flow-mcp serve` — читает JSON-RPC из stdin, пишет в stdout. Диагностика и логи — **только в stderr** (stdout — канал протокола; мусор в stdout ломает сессию).
- **HTTP-режим (M3)**: `flow-mcp serve --http --port 8901` — Streamable HTTP на `/mcp` (`ModelContextProtocol.AspNetCore`). Приватность — тот же токен, что и в stdio (заголовок клиента); наружу порт не публикуется, в data stack сервис живёт во внутренней сети.
- Команды CLI:
  - `serve` (по умолчанию) — stdio;
  - `serve --http --port N [--host 127.0.0.1]` — Streamable HTTP;
  - `check` — диагностика цепочки: Flow достижим → `GET /users/me` (кто, роль) → число видимых проектов → число зарегистрированных инструментов → 0/1 как exit code. Аналог `/health/ready` для MCP-цепочки;
  - `tools` — распечатка каталога инструментов со схемами (для отладки).
- Таймауты: `FLOW_MCP_TIMEOUT_SECONDS` = 60 на инструмент; инструменты, уходящие во встроенного агента (`flow_agent_*`, M3), — `FLOW_MCP_AGENT_TIMEOUT_SECONDS` = 1800 (ответ OpenCode может ждать минуты).
- Лимиты: `limit` любого списка — `min(limit, FLOW_MCP_MAX_RESULTS)`, дефолт 50; `flow-mcp` не запрашивает у API больше 100 за раз.

## 4. Каталог инструментов

Права — те же, что у эндпоинта (MCP не обходит ничего: 403/404 проходят как есть). «Чтение» — без изменений состояния; «запись» — меняет данные (в read-only режиме скрыта).

### M1 — ядро (18)

| Инструмент | API | Назначение (коротко, как в описании) |
|---|---|---|
| `flow_whoami` | GET `/users/me` | Кто я: username, имя, роль, статус — модель сразу знает, от чьего имени работает |
| `flow_list_projects` | GET `/boards` | Видимые проекты: id, ключ, название, число задач, моя роль и права |
| `flow_get_project` | GET `/boards/{id}` | Проект целиком: статусы (вид/порядок), типы задач, пользовательские поля, мой доступ |
| `flow_project_my_access` | GET `/boards/my-access` | Роль и набор прав в каждом видимом проекте — «что я могу» |
| `flow_list_tasks` | GET `/tasks` | **Рабочая лошадка**: `boardId?`, `fql?` (полная FQL), `assigneeId?`, `q?`, `typeKind?`, `priority?`, `statusId?`, `sort?`, `dir?`, `offset`, `limit≤100`; ответ — строки + `matched` (под фильтром) и `total` |
| `flow_fql_suggest` | GET `/tasks/query/suggest?q&pos` | Подсказка синтаксиса FQL по префиксу — модель учит язык запросов |
| `flow_get_task` | GET `/tasks/{id}` | Задача целиком: описание, тип, приоритет, даты, оценка, чек-лист, ссылки, спринт/веха, счётчики (комментарии, подзадачи, блокировки), кастомные поля |
| `flow_find_task_by_code` | GET `/tasks/by-code/{code}` | Та же задача по коду `PROJ-123` (живой или прежний через алиас) — главный идентификатор для LLM |
| `flow_task_activity` | GET `/tasks/{id}/activity` | Журнал: кто что менял, с чего на что, откуда (PR/коммит) |
| `flow_task_comments` | GET `/tasks/{id}/comments` | Комментарии ленты (Markdown, авторы) |
| `flow_search` | GET `/search` | **Гибридный поиск** (семантика + полнотекст) по задачам, комментариям, проектам, людям, файлам, PR/коммитам: `q`, `types?`, `boardId?`, `includeArchived?`, `mode? (hybrid|semantic|text)`, `limit`, `offset`; ответ с `intent` (распознанные фильтры) и `degraded` (модель не ответила — выдача по словам, **это не ошибка**) |
| `flow_similar_tasks` | GET `/tasks/{id}/similar?limit=` | Похожие задачи (антидубль перед созданием) |
| `flow_task_transitions` | GET `/tasks/{id}/transitions` | Для каждого статуса проекта: `allowed` + причины — workflow-карта до изменения статуса |
| `flow_create_task` | POST `/boards/{boardId}/tasks` | `{ title, description?, typeId?, priority?, assigneeId?, startDate?, dueDate?, storyPoints?, estimateMinutes?, parentId?, customFields?, templateId? }` → 201, в ответе **код** задачи; обязательные поля экрана создания — 400 со списком |
| `flow_update_task` | PATCH `/tasks/{id}` | `{ title?, description?, statusId?, typeId?, priority? }`; смена статуса — через workflow (400 `{ message, reasons }` при отказе) |
| `flow_set_task_assignee` | PATCH `/tasks/{id}/assignee` | `{ assigneeId }` (null — снять); только активные пользователи — 400 иначе |
| `flow_set_task_due_date` | PATCH `/tasks/{id}/due-date` | `{ dueDate? }` (null — снять); раньше даты начала — 400 |
| `flow_add_comment` | POST `/tasks/{id}/comments` | `{ body }` Markdown ≤ 10000, `@упоминания` разбирает сервер → 201 |
| `flow_list_users` | GET `/users?includeInactive=false` | Люди (username, имя, роль) — для поиска исполнителя перед `flow_set_task_assignee` |

### M2 — остальное (18)

| Инструмент | API |
|---|---|
| `flow_task_tree` | GET `/boards/{id}/tree?rootId=&maxDepth=` — иерархия с прогрессом |
| `flow_task_links` / `flow_link_tasks` / `flow_unlink_task` | GET `/tasks/{id}/links` / POST `/tasks/{id}/links { type, targetId?\|targetCode?, inward? }` (Blocks/Duplicates/RelatesTo; дубль — 409, цикл Blocks — `cycleWarning`) / DELETE `/links/{id}` |
| `flow_checklist_add` / `flow_checklist_set` | POST `/tasks/{id}/checklist` / PATCH `/tasks/{id}/checklist/{itemId} { text?, isDone? }` (≤ 100 пунктов) |
| `flow_set_task_schedule` | PATCH `/tasks/{id}/schedule { startDate, dueDate }` |
| `flow_set_task_estimate` | PATCH `/tasks/{id}/estimate { storyPoints?, estimateMinutes? }` |
| `flow_set_task_parent` | PATCH `/tasks/{id}/parent { parentId? }` (только уровнем выше — 400 иначе) |
| `flow_rank_task` | POST `/tasks/{id}/rank { afterId?, beforeId? }` — ручной порядок (гонка рангов — 409 с пересчётом, клиент повторяет) |
| `flow_list_sprints` / `flow_sprint_report` / `flow_backlog` | GET `/boards/{id}/sprints` / GET `/sprints/{id}/report` (взято/сделано/burndown) / GET `/boards/{id}/backlog` |
| `flow_set_task_sprint` | PATCH `/tasks/{id}/sprint { sprintId? }` (null — бэклог) |
| `flow_list_milestones` / `flow_get_milestone` | GET `/boards/{id}/milestones` / GET `/milestones/{id}` (прогресс) |
| `flow_set_task_milestone` | PATCH `/tasks/{id}/milestone { milestoneId? }` (закрытая веха — 400) |
| `flow_task_development` | GET `/tasks/{id}/development` — ветки, PR, коммиты, репозитории проекта |
| `flow_edit_comment` / `flow_delete_comment` | PATCH `/comments/{id}` / DELETE `/comments/{id}` (автор / автор или Admin+) |
| `flow_delete_task` | DELETE `/tasks/{id}?cascade=` — **опасный инструмент**: описание требует явного `cascade=true` при наличии подзадачек, иначе 400; в read-only скрыт |
| Ресурсы | `flow://me`, `flow://board/{key}`, `flow://task/{code}` — те же JSON, что у инструментов чтения; клиент может подгрузить контекст без tool-call |
| UI токенов | «Настройки → MCP»: создать (показать один раз), список, «отозвать» — над endpoints §2.4 |

### M3 — интеграции (4)

| Инструмент | API | Примечание |
|---|---|---|
| `flow_create_branch` | POST `/tasks/{id}/development/branch` | право `WriteGit`; имя — `GitUrls.ValidateBranch` |
| `flow_create_pull_request` | POST `/tasks/{id}/development/pull-request` | право `WriteGit`; отказ хостинга — 400 с его текстом |
| `flow_agent_requirements_review` | POST `/api/agents/task-requirements` | **встроенный агент Flow**: «Что нужно учесть?» по черновику задачи и синхронизированным репозиториям проекта; долгий (таймаут 1800 с), ответ — Markdown |
| `flow_agent_ask_repository` | POST `/api/agents/test` | вопрос агенту по ревизии репозитория; долгий |

Смысл `flow_agent_*`: внешняя модель может делегировать глубокое чтение кода встроенному агенту Flow (у того свой контекст — снимки ревизий, права, лимиты) и вернуть в диалог готовый Markdown. Это не дубль: OpenCode в data stack — исполняющая среда, `flow_agent_*` — экспертиза Flow.

Не включено сознательно: вложения (multipart), управление пользователями/ролями/группами/наборами прав, дашборды, экраны/workflow-конфигурация, шаблоны, повторения, слияние/разделение/перенос задач, Git-админка (подключения/репозитории). Если LLM попросит — инструмент не найдётся, и это правильно.

## 5. Формат ответов и ошибки

- Успех: содержимое tool-result — `[ { type: text, text: <JSON> } ]` — сериализованный DTO из `Flow.Shared` (те же поля, что отдаёт API, camelCase). Для списков — сам массив + обёртка `{ items, total, offset, limit, matched? }`. JSON — потому что его LLM читает надёжнее прозы, а DTO у Flow уже плотные.
- Ошибка: tool-result `isError: true`, текст — **русская причина** (текст Flow):

  | От Flow | В MCP |
  |---|---|
  | 400 `{ message }` (домен, workflow `reasons`, обязательные поля) | `isError`, message + reasons списком |
  | 400 FQL `{ message, position, length }` | `isError`, текст с подчёркнутой ошибкой (как `FqlErrorLine` в клиенте) |
  | 401 (нет токена / мёртвый токен / деактивированный профиль) | `isError`, «токен недействителен или пользователь деактивирован — проверьте FLOW_MCP_TOKEN» (сервер сам не переподключается — это дело клиента) |
  | 403 | `isError`, message + «у роли в проекте нет права» |
  | 404 | `isError`, message — **и приватный проект тоже 404, не различать** |
  | 409 (дубль, занятый ключ, ранг) | `isError`, message (для ранга — повторить вызов) |
  | 413 / 5xx / сеть | `isError`, «Flow недоступен (…)` — пометить, что можно повторить |
  | таймаут | `isError`, «запрос не завершился за N с» |
  | `degraded: true` в поиске | **не ошибка**: результат + поле `note: "модель поиска недоступна, выдача по словам"` |

- Ни в одном выводе нет токена, cookie и внутренних URL.
- Идиомпотентность: `flow_create_task` не идемпотентен (повтор = дубль) — в описании: «перед созданием проверьте `flow_similar_tasks`/`flow_list_tasks`».

## 6. Конфигурация

| Переменная | Дефолт | Назначение |
|---|---|---|
| `FLOW_API_URL` | `http://localhost:8080/api` | корень JSON-API (в Docker data stack — `http://api:5000/api`) |
| `FLOW_MCP_TOKEN` | — | MCP-токен (§2) **или** любой действующий Bearer (JWT из Swagger) — сервер не различает, посылает как есть |
| `FLOW_MCP_READ_ONLY` | `false` | true — инструменты записи не регистрируются |
| `FLOW_MCP_TIMEOUT_SECONDS` | `60` | таймаут инструмента |
| `FLOW_MCP_AGENT_TIMEOUT_SECONDS` | `1800` | таймаут `flow_agent_*` |
| `FLOW_MCP_MAX_RESULTS` | `50` | потолок `limit` списков |
| `FLOW_MCP_HTTP_PORT` / `FLOW_MCP_HTTP_HOST` | `8901` / `127.0.0.1` | HTTP-режим (M3) |

Токен не имеет дефолта: без него `serve` стартует, а `check` и любой tool — понятная ошибка «задайте FLOW_MCP_TOKEN».

## 7. Интеграция с MCP-клиентами

- **OpenCode (data stack, M3)**: сервис `mcp` (образ `flow-mcp`, HTTP-режим) в `docker-compose.data.yml`, внутренняя сеть `flow-network`, наружу — только `127.0.0.1:MCP_PORT`; в `docker/opencode/opencode.jsonc` — MCP-секция на `http://mcp:8901/mcp` с заголовком `Authorization: Bearer …` (формат по документации OpenCode). Тогда агент Flow, работающий над кодом, сам умеет читать и двигать задачи Flow — петля «описание → код → статус задачи» замыкается.
- **OpenCode / Claude на машине разработчика (M1)**: stdio-запись в конфиг клиента: команда `flow-mcp` (путь в PATH или `dotnet run --project src/Flow.Mcp` в dev), env `FLOW_API_URL=http://localhost:8080/api`, `FLOW_MCP_TOKEN=…`. Проверка — `flow-mcp check`.
- **Swagger** — не меняется (он и так умеет Bearer; PAT для него — удобный вариант).
- Документ — `docs/MCP_setup.md` (как `OpenCode_setup.md`): выдача токена, конфиг OpenCode/Claude, `check`, диагностика, безопасность.

## 8. Docker и CI (M3)

- `docker/mcp/Dockerfile` — второй Dockerfile (мультистадийный, как у api, без стадии editor): `flow-mcp` publish → образ `flow-mcp`. Второй Dockerfile — осознанно: образ MCP-сервера не несёт Blazor/Auth/EF и строится отдельно; hadolint в CI добавить его в список.
- `docker-compose.data.yml`: сервис `mcp` (включается `MCP_ENABLED=true`, дефолт off — как `AI_ENABLED`): image `flow-mcp`, `FLOW_API_URL=http://api:5000/api`, `FLOW_MCP_TOKEN=${FLOW_MCP_TOKEN}`, сеть `flow-network`, bind `127.0.0.1:MCP_PORT`.
- CI: `Flow.Mcp` + `Flow.Mcp.Tests` в стадию тестов (Unit без Docker, Integ — с Testcontainers, как Api.Tests); `scripts/check-compose-env.sh` покрывает новые переменные; `deploy/required-vars.txt` — не меняется (токен — локальная вещь, не переменная выкатки).

## 9. Тесты

Разбивка — по правилу «правило там, где живёт»:

- **`Flow.Application.Tests`** (фейки): `IMcpAccessTokenStore`-команды — выдача/отзыв/список, лимит 10, чужой токен — 404, хеширование секрета (детерминированный случай), формат/префикс.
- **`Flow.Api.Tests`**: маршруты `/api/mcp/tokens` (коды 201/204/404/400), Swagger-схемы новых действий (`[ProducesResponseType]` — как у всех), `check`-эндпоинты не трогает.
- **`Flow.Auth.Tests`** (единственное место с настоящим конвейером валидации): **приём PAT в Bearer** — выдача токена (сессией), запрос `/api/users/me` с `Bearer flow_mcp_…` → 200 и `sub` = пользователь; чужой/отозванный/мусорный — 401; JWT по-прежнему проходит (регрессия); деактивированный владелец — 401. В Api.Tests это не проверить: там схема подменена на тестовую JwtBearer.
- **`Flow.Mcp.Tests`**:
  - Unit (без Docker): каждый tool → ожидаемый HTTP-запрос (метод/путь/query/тело/заголовок) через fake-handler; таблица ответов Flow → tool-result (400/401/403/404/409/FQL/timeout/degraded); read-only режим скрывает запись; лимиты `limit`.
  - Integ (Testcontainers, хост как в Api.Tests): MCP-сессия в памяти (SDK-клиент над `McpServer.RunAsync` по паре стримов): `initialize` → `tools/list` (все инструменты M1) → `flow_list_projects` → `flow_create_task` (проверить код в ответе и строку в БД через API) → `flow_set_task_assignee` → `flow_update_task` (статус) → `flow_add_comment` → `flow_search` находит задачу по слову из описания → `flow_find_task_by_code`. Плюс сценарий «workflow запрещает переход» → `isError` с причинами (проект в Restricted-режиме).

## 10. Этапы

| Этап | Состав | Критерий готовности |
|---|---|---|
| **M1** | `Flow.Mcp` (stdio, CLI, клиент API, ошибки), 18 инструментов ядра, PAT-токен в Flow.Api (модель, endpoints, Bearer-hook, UI-контракты), `docs/MCP_setup.md`, тесты §9 | На машине разработчика: OpenCode/Claude с `flow-mcp` находит задачу по коду, создаёт задачу с исполнителем и комментарием, отвечает на вопрос `flow_search`; `check` зелёный; все тесты в CI |
| **M2** | 18 инструментов M2 + ресурсы `flow://…`, `FLOW_MCP_READ_ONLY`, UI «Настройки → MCP», FQL-подсветка в ответах | Полный рабочий цикл спринта (бэклог → спринт → отчёт) из MCP; read-only режим подтверждён тестом; токен выдан/отозван из UI |
| **M3** | Git-инструменты, `flow_agent_*`, HTTP-транспорт + образ `flow-mcp` + сервис в data stack + проводка OpenCode, prompts (опционально), CI | В data stack: агент OpenCode создаёт ветку и PR по задаче, вызывает `flow_agent_requirements_review` и получает Markdown; `flow-mcp check` из контейнера mcp |

## Открытые вопросы

1. **Язык описаний** — по ТЗ: русский. Если модель/клиенты начнут хуже работать с русскими описаниями — переключаем на английский одной константой (тексты в `Tools/*.cs`), API и DTO не меняются.
2. **UI для токенов** — в M2. Если согласовывать раньше, можно поднять в M1 (эндпоинты M1 всё равно нужны).
3. **`flow_agent_*` в M3** — внешняя LLM вызывает LLM внутри Flow (двойной инференс, двойной таймаут). Оставить? Альтернатива — не выставлять и держать «агента Flow» только в UI.
4. **Ресурсы `flow://…`** — SDK 2.2.0 поддерживает; если конкретный клиент MCP-хоста ими не пользуется, можно выкинуть из M2 без потери инструментов.
5. **Второй Dockerfile** — против «Dockerfile ровно один» из AGENTS.md. Обоснование: разные образы (`flow-api` несёт Blazor+EF+Auth, `flow-mcp` — 20 МБ CLI). Если принципиально один — добавить стадию в `src/Flow.Api/Dockerfile` и строить два образа из одного контекста (худшее из двух, но одно правило).
