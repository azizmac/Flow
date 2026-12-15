# Поднимает оба стека одной командой (Windows). Аналог docker/up.sh: сеть и тома → данные →
# приложение. Compose не умеет depends_on между проектами, поэтому порядок задаёт скрипт;
# сервис, стартовавший раньше базы, дожидается её сам (Startup:DatabaseWaitTimeoutSeconds).
# Все шаги идемпотентны.
# Стек данных включает OpenCode; LM Studio разработчик запускает отдельно. См. docs/OpenCode_setup.md.
#
#   powershell -ExecutionPolicy Bypass -File docker/up.ps1
#   powershell -ExecutionPolicy Bypass -File docker/up.ps1 -NoBuild
#   $env:DATA_ROOT="D:\flow"; powershell -ExecutionPolicy Bypass -File docker/up.ps1
param([switch]$NoBuild)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

# Не заменяем значения в существующем файле при обновлении.
if (-not (Test-Path ".env")) {
    $secrets = [Security.Cryptography.RandomNumberGenerator]::Create()
    try {
        $lines = foreach ($line in [IO.File]::ReadAllLines((Join-Path $root ".env.example"))) {
            if ($line -match '^(BOOTSTRAP_PASSWORD|OPENCODE_SERVER_PASSWORD)=$') {
                $bytes = New-Object byte[] 24
                $secrets.GetBytes($bytes)
                $line + [BitConverter]::ToString($bytes).Replace('-', '')
            } else { $line }
        }
        [IO.File]::WriteAllLines((Join-Path $root ".env"), [string[]]$lines)
    } finally { $secrets.Dispose() }
    Write-Host ".env создан. Начальный пароль владельца находится в BOOTSTRAP_PASSWORD."
    Write-Host ""
}

powershell -ExecutionPolicy Bypass -File "docker/data/init-env.ps1"
if ($LASTEXITCODE -ne 0) { throw "init-env.ps1 завершился с ошибкой" }

Write-Host ""
Write-Host "== данные =="
$settings = docker compose config --environment | Where-Object { $_ -match '^OPENCODE_(ENABLED|API_URL)=' }
if ($LASTEXITCODE -ne 0) { throw "Не удалось прочитать конфигурацию Compose." }
$enabled = ($settings | Where-Object { $_ -match '^OPENCODE_ENABLED=' }) -replace '^OPENCODE_ENABLED=', ''
$url = ($settings | Where-Object { $_ -match '^OPENCODE_API_URL=' }) -replace '^OPENCODE_API_URL=', ''
if ((!$enabled -or $enabled -eq 'true') -and (!$url -or $url.TrimEnd('/') -eq 'http://opencode:4096')) {
    docker compose -f docker-compose.data.yml up -d
} else {
    docker compose -f docker-compose.data.yml up -d --scale opencode=0 --scale opencode-egress=0
}
if ($LASTEXITCODE -ne 0) { throw "стек данных не поднялся" }

Write-Host ""
Write-Host "== приложение =="
if ($NoBuild) { docker compose up -d } else { docker compose up -d --build }
if ($LASTEXITCODE -ne 0) { throw "стек приложения не поднялся" }

# .env читает Compose, а не этот скрипт — порт достаём оттуда только ради сообщения.
# Порт один: интерфейс, JSON-API и страницы входа отдаёт один и тот же сервис api. Прежний CLIENT_PORT
# (5016) принадлежал отдельному контейнеру клиента, которого больше нет, — скрипт вёл на мёртвый адрес.
$apiPort = (Select-String -Path ".env" -Pattern "^API_PORT=(.+)$" | Select-Object -Last 1).Matches.Groups[1].Value
if (-not $apiPort) { $apiPort = "8080" }

Write-Host ""
Write-Host "Готово. Flow: http://localhost:$apiPort"
Write-Host "Состояние:  docker compose ps; docker compose -f docker-compose.data.yml ps"
