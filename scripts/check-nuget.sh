#!/usr/bin/env bash
# Аудит всего графа решения, включая инструменты EF и тестовые проекты.
set -euo pipefail

report=$(mktemp)
trap 'rm -f "$report"' EXIT

dotnet package list --project Flow.slnx --no-restore --include-transitive --vulnerable --format json > "$report"
jq -e '
  .version == 1 and (.projects | length > 0) and (.sources | length > 0)
  and (.problems // [] | length == 0)
' "$report" >/dev/null || {
  echo "Отчёт NuGet недоступен или неполон." >&2
  exit 1
}

# Команда list возвращает 0 даже при наличии уязвимостей.
jq -r '
  .projects[] | .path as $project | .frameworks[]?
  | (.topLevelPackages[]?, .transitivePackages[]?) as $package
  | $package.vulnerabilities[] | [$project, $package.id, $package.resolvedVersion, .severity, .advisoryurl] | @tsv
' "$report"
jq -e '
  all(.projects[] | .frameworks[]? | (.topLevelPackages[]?, .transitivePackages[]?) | .vulnerabilities[];
      (.severity | ascii_downcase) as $level | $level == "low" or $level == "moderate")
' "$report" >/dev/null || {
  echo "Сборка остановлена. Обнаружен риск High, Critical или неизвестной степени." >&2
  exit 1
}
