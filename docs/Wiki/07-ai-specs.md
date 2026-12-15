# Технические задания в Flow

Проверено 15.12.2026 на ветке `codex/flow-mobile-opencode`.

## Переходы между слоями

[Экран](../../src/Flow.Client/Pages/Specs.razor) и [подтверждение](../../src/Flow.Client/Components/SpecPlan.razor)
используют [InProcessFlowApi](../../src/Flow.Api/Client/InProcessFlowApi.Specs.cs). JSON-клиенты обращаются
в [AiController](../../src/Flow.Api/Controllers/Ai/AiController.cs). Оба пути вызывают
[одни команды](../../src/Flow.Application/Features/Ai/SpecRequests.cs).
Документы принадлежат конкретному автору в конкретном проекте. Ссылка в описании задачи
ведёт к заголовку сохранённой версии. Другому участнику API возвращает 404.

## Передача данных

[Обработчик](../../src/Flow.Application/Features/Ai/SpecHandler.cs) требует `RunAgent`, сверяет
режим проекта и подтверждение подписки. Для подписки разрешены открытые проекты.
В ChatGPT через OpenCode могут уйти вопрос, фрагменты текущих задач проекта, текст ТЗ
из режима подписки и названия типов. Локальная версия остаётся в локальном режиме.
Личные факты, выдержки из вложений и ревизии репозитория не подмешиваются в запрос подписки.

[Поиск](../../src/Flow.Infrastructure/Persistence/Repositories/Ai/AiKnowledge.cs) использует
совпадения по словам и коду задачи. У вложений проверяются проект, задача и время загрузки.
В локальном режиме доступен каталог `docs/` синхронизированных репозиториев и
[чтение связей несжатого draw.io](../../src/Flow.Infrastructure/Repositories/DiagramKnowledge.cs).
Для выбранных фрагментов проверяются ревизии перед обращением к модели и записью.

## Сохранение и подтверждение

Черновик передаётся в защищённом [контейнере Data Protection](../../src/Flow.Api/Controllers/Ai/AiDraftProtector.cs)
со сроком действия 12 часов. Сохранение идемпотентно по идентификатору черновика.
[Миграция](../../src/Flow.Infrastructure/Migrations/20261215190919_AddAiSpecs.cs) устанавливает
`ai_artifacts`, `ai_plans` и `ai_plan_applications`.
[Применение плана](../../src/Flow.Application/Features/Ai/ApplyAiPlanHandler.cs) выполняется
внутри транзакции с блокировкой строки проекта. Требуются актуальная версия, права
`RunAgent` и `CreateTask`. Пункты создаёт обычная команда создания задач.
При неопределённом результате повторяется тот же запрос с прежним идентификатором операции.
Конфликт требует обновить предпросмотр. Ошибка пункта отменяет всю запись.

## Источники проверки

- [Сценарии API с PostgreSQL](../../tests/Flow.Api.Tests/AiSpecApiTests.cs)
- [Устаревшие фрагменты](../../tests/Flow.Infrastructure.Tests/Ai/AiKnowledgeTests.cs)
- [Браузерная регрессия](../../tests/Browser/README.md)
- [Контракт и ограничения](../AI/README.md)
- [Проверки ветки](../QA_flow.md)
