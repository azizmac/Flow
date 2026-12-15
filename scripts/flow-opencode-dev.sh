#!/bin/sh
# Локальная разработка. Использует авторизацию CLI текущего пользователя без копирования токенов.
set -eu
umask 077
cd "$(dirname "$0")/.."
bin=${OPENCODE_BIN:-}
mac_cli='/Applications/OpenCode.app/Contents/Resources/opencode-cli'
if [ -z "$bin" ]; then
    if [ -x "$mac_cli" ]; then bin=$mac_cli; else bin=$(command -v opencode || true); fi
fi
case "$bin" in
    /*) test -x "$bin" || { echo "Не найден исполняемый файл OpenCode" >&2; exit 1; } ;;
    *) echo "Укажите абсолютный путь к CLI v2 в OPENCODE_BIN" >&2; exit 1 ;;
esac
port=${FLOW_OPENCODE_PORT:-14096}
case "$port" in ''|*[!0-9]*) echo "Неверный FLOW_OPENCODE_PORT" >&2; exit 1 ;; esac
dir=$(mktemp -d "${TMPDIR:-/tmp}/flow-opencode.XXXXXXXX")
pid=
cleanup() {
    if [ -n "$pid" ]; then
        kill "$pid" 2>/dev/null || :
        wait "$pid" 2>/dev/null || :
    fi
    rm -rf "$dir"
}
trap cleanup EXIT
trap 'exit 130' INT TERM HUP
mkdir "$dir/work" "$dir/config"
sed 's/host\.docker\.internal/127.0.0.1/g' docker/opencode/opencode.jsonc > "$dir/config/opencode.jsonc"
secret=$(openssl rand -hex 24)
(
    cd "$dir/work"
    exec env -i PATH="$PATH" HOME="$HOME" USER="${USER:-}" TMPDIR="${TMPDIR:-/tmp}" \
        XDG_CONFIG_HOME="$dir/config" OPENCODE_CONFIG="$dir/config/opencode.jsonc" \
        OPENCODE_DISABLE_AUTOUPDATE=true OPENCODE_PASSWORD="$secret" \
        "$bin" serve --hostname 127.0.0.1 --port "$port"
) > "$dir/cli.log" 2>&1 &
pid=$!
url=http://127.0.0.1:$port
check() {
    # В разных выпусках v2 адрес health различается. Проверяем используемый Flow API.
    printf 'user = "opencode:%s"\n' "$1" | curl -q --config - --noproxy '*' -fs --max-time 3 \
        -o /dev/null "$url/api/session?limit=1"
}
i=0
until check "$secret"; do
    i=$((i + 1))
    if [ "$i" -gt 40 ] || ! kill -0 "$pid" 2>/dev/null; then
        echo "Не удалось запустить OpenCode v2. Проверьте OPENCODE_BIN и порт $port." >&2
        exit 1
    fi
    sleep 1
done
kill -0 "$pid"
if check invalid; then echo "Сервер OpenCode не требует пароль." >&2; exit 1; fi
export OpenCode__Enabled=true OpenCode__BaseUrl=$url OpenCode__Username=opencode OpenCode__Password=$secret
export OpenCode__SubscriptionProviderId=openai OpenCode__SubscriptionModelId=${OPENCODE_SUBSCRIPTION_MODEL_ID:-gpt-6-astra}
export Repositories__AgentWorkspaceRoot="$dir/work"
export ASPNETCORE_ENVIRONMENT=Development DOTNET_ENVIRONMENT=Development
export ASPNETCORE_URLS=${ASPNETCORE_URLS:-http://127.0.0.1:5187}
echo "Flow + OpenCode v2 ($url), профиль подписки openai/$OpenCode__SubscriptionModelId"
dotnet run --no-launch-profile --project src/Flow.Api "$@"
