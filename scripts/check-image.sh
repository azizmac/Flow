#!/usr/bin/env bash
# Проверяем собранный образ до push. У сканера нет доступа к Docker socket и рабочему каталогу.
set -euo pipefail
image=${1:?Укажите локальный образ Flow.Api}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
scanner=aquasec/trivy:0.77.0@sha256:6c905f47039ccead7e05e9c452b9a880e02d5a410d7eb6b70fa71fd9f7f54a36

docker image save --output "$work/image.tar" "$image"
docker run --rm --volume "$work/image.tar:/scan.tar:ro" "$scanner" image \
  --input /scan.tar --scanners vuln --severity HIGH,CRITICAL --ignorefile '' \
  --no-progress --format json > "$work/report.json"

# Нулевой результат без разбора манифеста или runtime не является успешной проверкой.
jq -e '
  any(.Results[]; .Class == "os-pkgs")
  and any(.Results[]; .Type == "dotnet-core" and (.Target | endswith("/Flow.Api.deps.json")))
  and any(.Results[]; .Type == "dotnet-core" and (.Target | endswith("/Microsoft.AspNetCore.App.deps.json")))
  and any(.Results[]; .Type == "dotnet-core" and (.Target | endswith("/Microsoft.NETCore.App.deps.json")))
' "$work/report.json" >/dev/null || {
  echo "Trivy не проверил все компоненты Flow.Api, .NET и базовой ОС." >&2
  exit 1
}
jq -r '
  .Results[] | .Target as $target
  | [$target, (.Vulnerabilities | length)] | @tsv
' "$work/report.json"
jq -r '
  .Results[].Vulnerabilities[]?
  | [.Severity, .VulnerabilityID, .PkgName, .InstalledVersion, .FixedVersion] | @tsv
' "$work/report.json"
jq -e 'all(.Results[]; .Vulnerabilities | length == 0)' "$work/report.json" >/dev/null || {
  echo "Публикация остановлена. Trivy обнаружил High или Critical в образе." >&2
  exit 1
}
