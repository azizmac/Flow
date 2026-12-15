# Flow — Repo Wiki для LLM

Структурированная база знаний проекта **Flow** — трекера задач по проектам (C#/.NET 10, Blazor Interactive Server, EF Core/Postgres, MudBlazor). Вики написана плотным facts-first текстом: каждая страница опирается на прочитанный код, а не на предположения. Расхождения с `AGENTS.md` помечены явно.

## Как пользоваться (инструкция для агента)

1. **Не читай весь репозиторий целиком.** Начни с этой страницы, затем открой страницу нужного слоя — на ней есть «карта файлов» и ссылки на конкретный код.
2. Порядок чтения при типичных задачах:
   - *править бизнес-правило* → `02-domain.md` (инвариант-носитель), затем `03-application.md` (хендлер-потребитель);
   - *новый эндпоинт / MCP-инструмент* → `05-api.md`, затем `03-application.md` (контракты);
   - *схема БД, миграции, индексы, поиск* → `04-infrastructure.md`;
   - *UI, маршруты, компоненты, вход/сессия* → `06-client-auth.md`.
3. В конце каждой страницы есть раздел **«Пробелы»** — что автор страницы не успел прочитать построчно. Если факт нужен из этой зоны, читай исходник напрямую.
4. Вышестоящий контекст: `AGENTS.md` в корне — сжатая выжимка инвариантов и соглашений (обновляется вручную). ТЗ — `docs/TZ_*.md`. При расхождении вики и кода **прав код**; вики — производная.

## Страницы

| # | Файл | Область | О чём |
|---|------|---------|-------|
| 01 | — | (этот файл) | Навигация и правила чтения |
| 02 | `02-domain.md` | `src/Flow.Domain`, `src/Flow.Shared` | Сущности, агрегаты, инварианты, value objects, DTO-контракты |
| 03 | `03-application.md` | `src/Flow.Application` | Фичи (MediatR), права, конвейер запроса, FQL, скрещенные правила |
| 04 | `04-infrastructure.md` | `src/Flow.Infrastructure` | EF Core, схема БД, 41 миграция, репозитории, поиск (pgvector/RRF), S3, Git-воркеры |
| 05 | `05-api.md` | `src/Flow.Api` | Хост: контроллеры, MCP-сервер, SmartScheme, Swagger, bootstrap, Dockerfile |
| 06 | [06-client-auth.md](06-client-auth.md) | `src/Flow.Client`, `src/Flow.Auth` | Экраны, настройки OpenCode по проектам, Markdown, редактор, Identity и OpenIddict |
| 07 | [07-ai-specs.md](07-ai-specs.md) | ТЗ в Flow | Источники знаний, OpenCode, версии, подтверждение и повтор операций |

## Карта системы одной строкой

```
Flow.Api (единственный хост: контроллеры /api, /mcp, страницы, Swagger)
 ├─ Flow.Client    → Razor-компоненты (InteractiveServer, без prerender), данные через IFlowApi → InProcessFlowApi → IMediator (в том же процессе, без HTTP)
 ├─ Flow.Auth      → RCL: Identity + OpenIddict в схеме auth; вход cookie flow.auth; /api — только Bearer
 │    └─ Flow.Auth.Contracts → IAccountService (граница ядра с учётками)
 ├─ Flow.Application → Features/{Entity}/{Commands,Queries}, права, журнал, очередь индексации
 │    └─ Flow.Domain + Flow.Shared (+ Auth.Contracts)
 └─ Flow.Infrastructure → EF Core (Postgres + pgvector), S3, эмбеддинги, Git-провайдеры, воркеры
```

Данные: Postgres 16 (pgvector), S3-совместимое хранилище (MinIO), опционально llama-server для эмбеддингов/реранкинга/агента. Развёртывание — docker compose (два стека: данные и приложение), см. `docs/TZ_infra_data_split.md`, `docs/TZ_cicd_host.md`.

## Из чего собрана

Wiki сгенерирована мультиагентным обходом кода (декабрь 2026): каждая страница — результат чтения соответствующей части `src/`. Источники первого приближения: `AGENTS.md` и ТЗ в `docs/`. Страницы 02–06 не заменяют код — они экономят ему часы чтения; спорные факты всегда проверяй по исходникам.