#!/bin/sh
# Тест использует собственные контейнеры, том и две внутренние сети, без подписки и живого провайдера.
set -eu
cd "$(dirname "$0")/.."
work=$(mktemp -d)
name=flow-agent-check-$(basename "$work" | tr -cd '[:alnum:]' | tr '[:upper:]' '[:lower:]')
export OPENCODE_SERVER_PASSWORD=$(openssl rand -hex 24)
export OPENCODE_PORT=0 OPENCODE_BIND=127.0.0.1
cat > "$work/isolated.yml" <<EOF
networks:
  flow-opencode:
    name: $name
  opencode-uplink:
    internal: true
EOF
compose() {
    docker compose --env-file .env.example -p "$name" -f docker-compose.data.yml -f "$work/isolated.yml" "$@"
}
docker network create --internal "$name" >/dev/null
cleanup() {
    compose down -v >/dev/null 2>&1 || true
    docker network rm "$name" >/dev/null
    rm -f "$work/isolated.yml"
    rmdir "$work"
}
trap cleanup EXIT
compose up -d opencode
compose exec -T opencode /bin/sh -eu <<'SH'
auth=$(printf 'opencode:%s' "$OPENCODE_PASSWORD" | base64 | tr -d '\n')
api() {
    wget -Y off -T 8 -qO- --header="Authorization: Basic $auth" --header="Content-Type: application/json" "$@"
}
i=0
until api 'http://127.0.0.1:4096/api/session?limit=1' 2>/dev/null | grep -q '"data":'; do
    i=$((i + 1))
    [ "$i" -lt 30 ] || exit 1
    sleep 1
done
echo 'Check mount and default route'
test -z "$(ls -A /workspaces)"
awk '$2 == "00000000" { exit 1 }' /proc/net/route
echo 'Check unauthenticated access'
if wget -Y off -T 2 -qO- http://127.0.0.1:4096/api/session >/dev/null 2>&1; then exit 1; fi
echo 'Check effective session permissions'
payload='{"title":"Flow QA","agent":"plan","model":{"providerID":"lmstudio","id":"qwen3.6-35b-a3b"},"location":{"directory":"/workspaces"},"permissions":[{"action":"*","resource":"*","effect":"deny"}]}'
session=$(api --post-data="$payload" http://127.0.0.1:4096/api/session)
echo "$session" | grep -q '"effect":"deny"' || { echo "$session" | cut -c1-700; exit 1; }
echo "$session" | grep -q '"plan"'
echo "$session" | grep -q '"providerID":"lmstudio"'
echo "$session" | grep -q '"id":"qwen3.6-35b-a3b"'
echo 'Check proxy'
status=$(http_proxy="$HTTP_PROXY" wget -Y on -T 6 -S -O /dev/null http://blocked.invalid/ 2>&1 || :)
echo "$status"
echo "$status" | grep -q 'HTTP/1.[01] 403'
SH
echo 'OpenCode: isolated, authenticated, no repository mount, tools denied, external destination denied.'
