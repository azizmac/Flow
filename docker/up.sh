#!/bin/sh
# Поднимает оба стека одной командой: сеть и тома → данные → приложение. Compose не умеет
# depends_on между проектами, поэтому порядок задаёт скрипт. Порядок при этом не критичен:
# сервис, стартовавший раньше базы, дожидается её сам (Startup:DatabaseWaitTimeoutSeconds).
# Все шаги идемпотентны — скрипт можно запускать и на первом старте, и на обновлении.
# Windows-аналог — docker/up.ps1. См. docs/TZ_infra_data_split.md.
# Стек данных включает OpenCode; LM Studio разработчик запускает отдельно. См. docs/OpenCode_setup.md.
#
#   sh docker/up.sh                        # поднять всё, образы приложения пересобрать
#   sh docker/up.sh --no-build             # без пересборки
#   DATA_ROOT=/mnt/flow sh docker/up.sh    # при первом запуске: данные на своём каталоге
set -eu

ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
BUILD=--build

for arg in "$@"; do
    case $arg in
        --no-build)
            BUILD=
            ;;
        -h|--help)
            sed -n '2,12p' "$0" | sed 's/^# \{0,1\}//'
            exit 0
            ;;
        *)
            echo "неизвестный аргумент: $arg (см. --help)" >&2
            exit 2
            ;;
    esac
done

cd "$ROOT"

# Не заменяем значения в существующем файле при обновлении.
if [ ! -f .env ]; then
    (
        umask 077
        bootstrap=$(openssl rand -hex 24)
        agent=$(openssl rand -hex 24)
        sed -e "s/^BOOTSTRAP_PASSWORD=$/BOOTSTRAP_PASSWORD=$bootstrap/" \
            -e "s/^OPENCODE_SERVER_PASSWORD=$/OPENCODE_SERVER_PASSWORD=$agent/" .env.example > .env
    )
    echo ".env создан. Начальный пароль владельца находится в BOOTSTRAP_PASSWORD."
    echo
fi

sh docker/data/init-env.sh

echo
echo "== данные =="
# Учитываем .env и переменные процесса в том же порядке, что и Compose.
config=$(docker compose config --environment)
enabled=$(printf '%s\n' "$config" | sed -n 's/^OPENCODE_ENABLED=//p' | tr '[:upper:]' '[:lower:]')
url=$(printf '%s\n' "$config" | sed -n 's/^OPENCODE_API_URL=//p')
unset config
url=${url:-http://opencode:4096}
if [ "${enabled:-true}" = true ] && [ "${url%/}" = http://opencode:4096 ]; then
    docker compose -f docker-compose.data.yml up -d
else
    docker compose -f docker-compose.data.yml up -d --scale opencode=0 --scale opencode-egress=0
fi

echo
echo "== приложение =="
docker compose up -d $BUILD

# .env читает Compose, а не этот скрипт — порт достаём оттуда только ради сообщения.
# Порт один: интерфейс, JSON-API и страницы входа отдаёт один и тот же сервис api.
API_PORT=$(sed -n 's/^API_PORT=//p' .env 2>/dev/null | tail -1)

echo
echo "Готово. Flow: http://localhost:${API_PORT:-8080}"
echo "Состояние:  docker compose ps && docker compose -f docker-compose.data.yml ps"
