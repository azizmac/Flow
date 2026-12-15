# CI/CD: выкатка на хост self-hosted раннера

Kubernetes убран. Сервер, на котором зарегистрирован self-hosted раннер (метка `flow`), сам и есть хост Flow:
выкатка — это те же два стека docker compose, что у разработчика (`docker-compose.data.yml` и
`docker-compose.yml`), только `.env` собирается из GitHub Variables/Secrets, а образ api берётся из реестра
по digest'у. Прежнее ТЗ — `docs/TZ_cicd_k8s.md`, оставлено как история.

## Пайплайн (`.github/workflows/ci.yml`)

```
проверки ─┐
сборка ───┼─ тесты ── образ flow-api (Docker Hub, digest) ── выкатка · хост ([self-hosted, flow])
          └────────────────────────────────────────────────────────────┘
```

- **Проверки и тесты** — на `ubuntu-latest`, как и раньше.
- **Образ** публикуется только с `main` и не из PR.
- **Выкатка** — push в `main` и ручной запуск с `main`, после зелёных проверок и тестов. Образ не
  пересобирался (api не менялся) — на сервере остаётся прежний, применяются только настройки и compose-файлы.
  Джоба в `environment: production` (можно повесить ручное подтверждение) и в группе `deploy-host`:
  две выкатки не идут одновременно.

Шаги выкатки:

1. В `DEPLOY_DIR` (по умолчанию `/opt/flow`) копируются compose-файлы и `docker/{ai,data,caddy,opencode}`, пишется `.env`
   (права 600). Рабочий каталог раннера не годится: checkout чистит его перед каждой джобой, а в
   `DEPLOY_DIR` живут `backups/` и bind-монтирования стека данных.
2. `docker/data/init-env.sh` — сеть `flow-network` и внешние тома (идемпотентно).
3. Ручной запуск с `pull_models` — веса моделей в `flow-models-data`.
4. Стек данных: `postgres` и `s3` до healthy, `s3-init` создаёт бакет (провал роняет выкатку), `backup`
   и `ai` — по `BACKUP_ENABLED` / `AI_ENABLED`; при правке `models.ini` сервис `ai` пересоздаётся.
5. `docker pull` образа api (логин во временный `DOCKER_CONFIG`, токен не остаётся на сервере).
6. Миграции — `docker compose run --rm api --migrate` новым образом **до** замены контейнера:
   упали — старый api продолжает работать.
7. `docker compose -p flow up -d --no-build api`, затем проверка, что контейнер на ожидаемом образе,
   и ожидание 200 от `http://127.0.0.1:$API_PORT/health/ready` (`DEPLOY_TIMEOUT`, 300 с).
8. Уборка своих неиспользуемых образов (по метке `org.opencontainers.image.source`), итог в Job Summary.

## Подготовка сервера (один раз)

1. Docker Engine с плагином compose, `curl`. Для `AI_BACKEND=cuda` — NVIDIA Container Toolkit.
2. Раннер: Settings → Actions → Runners → New self-hosted runner, при `config.sh` добавить метку `flow`
   (`--labels flow`), запустить как сервис (`svc.sh install && svc.sh start`).
3. Пользователь раннера — в группе `docker`, каталог установки его:
   `sudo mkdir -p /opt/flow && sudo chown <runner-user> /opt/flow`.
4. Либо открыть наружу порт `API_PORT` (8080) и жить по http, либо включить HTTPS через Caddy (ниже).

## Variables и Secrets

Полный список с описаниями — `deploy/required-vars.txt`, его же проверяет джоба «Проверка · переменные».

| Обязательно | Что |
|---|---|
| Variables | `IMAGE_PREFIX`, `AUTH_ISSUER` (адрес, который видит браузер) |
| Secrets | `REGISTRY_USERNAME`, `REGISTRY_PASSWORD`, `POSTGRES_PASSWORD`, `MINIO_ROOT_USER`, `MINIO_ROOT_PASSWORD`, `AUTH_CERT_PASSWORD`, `BOOTSTRAP_PASSWORD` |

Всё остальное необязательно: пустая переменная в `.env` не пишется, действует дефолт compose. Внутренние
адреса (`postgres`, `http://s3:9000`, `http://ai:8081/v1`) задавать не нужно — оба стека на одном хосте
в общей сети. Значения пишутся в `.env` в одинарных кавычках, поэтому одинарной кавычки в них быть не должно.

## HTTPS через Caddy

По голому http пароль при входе и cookie сессии идут открытым текстом, поэтому для доступа из интернета
перед api ставится Caddy (сервис `caddy` в `docker-compose.yml`, профиль `proxy`, конфиг
`docker/caddy/Caddyfile`). Он сам получает и продлевает сертификат Let's Encrypt, редиректит http → https
и проксирует WebSocket серверного рендера.

1. Домен (подойдёт бесплатный DuckDNS), A-запись — на белый IP сервера. На голый IP Let's Encrypt
   обычный сертификат не выдаёт.
2. Роутер пробрасывает на сервер TCP 80 и 443 (плюс UDP 443 для HTTP/3). 8080 наружу больше не нужен.
3. Variables: `AUTH_ISSUER=https://домен` — без порта и без `/` в конце, из него же Caddy берёт домен;
   `PROXY_ENABLED=true`.

Остальное CI выводит из `PROXY_ENABLED` сам (явно заданная переменная главнее):

- `API_BIND=127.0.0.1` — api снаружи виден только через Caddy. Это не косметика: с прокси api включает
  `ASPNETCORE_FORWARDEDHEADERS_ENABLED` и верит `X-Forwarded-*` от любого источника, а без этого OpenIddict
  видел бы внутренний http и не выдавал токены, редиректы и cookie уходили бы без https.
- `AUTH_ALLOW_INSECURE_HTTP=false`.

Выкатка поднимает Caddy после готовности api и проверяет `https://домен/health/ready` через него самого.
Провал этой проверки — предупреждение, а не красная выкатка: первый сертификат зависит от DNS и роутера,
которых CI не видит. Сертификаты лежат в томе `flow_caddy-data`; `down -v` его уносит, а у Let's Encrypt
лимит 5 одинаковых сертификатов в неделю.

## Поиск с моделями

1. Ручной запуск CI с `pull_models` (при `VISION_ENABLED=true` качаются и визуальные веса).
2. `AI_ENABLED=true`, при карте — `AI_BACKEND=cuda` (буферы 2048/512/512 подставятся сами).

## Агент OpenCode

OpenCode включается независимо от `AI_ENABLED`. Если агент не нужен, оставьте его настройки пустыми. CI отключит запросы Flow к агенту.

1. Для включённого bootstrap задайте секрет `BOOTSTRAP_PASSWORD`. Для агента нужен отдельный секрет `OPENCODE_SERVER_PASSWORD`. Каждый должен содержать не менее 16 символов. Пароли в Git и Variables не записывают.
2. Для встроенного сервера оставьте `OPENCODE_API_URL` пустым либо укажите `http://opencode:4096`. CI запускает `opencode` и `opencode-egress` во внутренней сети и пересоздаёт их при изменении конфигурации. Только Flow.Api читает снимки кода, агент получает выбранные фрагменты.
3. Для внешнего `opencode serve` задайте защищённый адрес, доступный из контейнера API, и `OPENCODE_WORKSPACE_ROOT` с абсолютным путём к пустому каталогу на сервере CLI. Настройте сетевые ограничения на самом сервере. При переходе на внешний CLI или отключении агента CI удаляет контейнеры `opencode` и `opencode-egress` своего Compose-проекта с сохранением тома авторизации.
4. Для подписки войдите в CLI v2 на целевом сервере. Задайте Variables `OPENCODE_SUBSCRIPTION_PROVIDER_ID=openai` и `OPENCODE_SUBSCRIPTION_MODEL_ID=gpt-6-astra`, если вашему аккаунту доступна эта модель. Вход на рабочем компьютере не переносится. Настройка проекта требует `ManageGit`, запуск агента требует `RunAgent`. Проверьте ответ по [инструкции OpenCode](OpenCode_setup.md).

## Откат

Итог выкатки печатает предыдущий образ. На сервере: вернуть его в `DEPLOY_DIR/.env`
(`FLOW_API_IMAGE='…'`) и `docker compose -p flow -f docker-compose.yml up -d --no-build api` — образ
дотянется из реестра (старые образы выкатка удаляет; для приватного репозитория сначала `docker login`).
Миграции назад не катятся — откат через границу миграции требует восстановления бэкапа
(`docker/data/restore.sh`).

## Что удалено

`k8s/**`, `.github/actions/{k8s-tools,kube-apply}`, `scripts/{check-manifests.py,resolve-images.py}`,
`deploy/runner-rbac.yaml`, мёртвые `build.yml`/`compose.yml`/`docker.yml`. Секреты `KUBE_DEPLOY_B64`,
`GH_RUNNERS_READ_TOKEN` и переменные `K8S_*`, `WORKER_NODE`, `GPU_NODE`, `STORAGE_CLASS`, `INGRESS_CLASS`,
`PUBLIC_*`, `AI_CPU_LIMIT`, `BACKUP_TZ`, `*_IMAGE` для postgres/MinIO больше не читаются — их можно удалить
из настроек репозитория.
