FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble AS base
# Без USER $APP_UID: Auth-модуль пишет сертификаты (/certs) и ключи Data Protection (/keys) в volumes,
# которые Docker создаёт от root. При переходе на non-root нужно chown этих каталогов.
RUN apt-get update \
    && apt-get install -y --no-install-recommends git=1:2.43.0-1ubuntu7.5 \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
EXPOSE 8080

# Markdown-редактор: бандл CodeMirror собирается из исходника, а не берётся готовым из репозитория —
# так образ нельзя собрать с бандлом, отставшим от editor/flow-editor.src.js (см. editor/README.md).
# Стадия переехала сюда из src/Flow.Client/Dockerfile вместе с интерфейсом: отдельного образа клиента
# больше нет, статику отдаёт этот же хост.
FROM node:22-alpine AS editor
WORKDIR /editor
COPY ["src/Flow.Client/editor/package.json", "src/Flow.Client/editor/package-lock.json", "./"]
RUN npm ci --no-audit --no-fund
COPY ["src/Flow.Client/editor/flow-editor.src.js", "./"]
RUN npm run bundle -- --outfile=/editor/flow-editor.js

FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
COPY ["src/Flow.Api/Flow.Api.csproj", "src/Flow.Api/"]
COPY ["src/Flow.Application/Flow.Application.csproj", "src/Flow.Application/"]
COPY ["src/Flow.Auth/Flow.Auth.csproj", "src/Flow.Auth/"]
COPY ["src/Flow.Auth.Contracts/Flow.Auth.Contracts.csproj", "src/Flow.Auth.Contracts/"]
COPY ["src/Flow.Domain/Flow.Domain.csproj", "src/Flow.Domain/"]
COPY ["src/Flow.Shared/Flow.Shared.csproj", "src/Flow.Shared/"]
COPY ["src/Flow.Infrastructure/Flow.Infrastructure.csproj", "src/Flow.Infrastructure/"]
COPY ["src/Flow.Client/Flow.Client.csproj", "src/Flow.Client/"]
RUN dotnet restore "src/Flow.Api/Flow.Api.csproj" -p:NuGetAuditMode=all -warnaserror:NU1900,NU1903,NU1904,NU1905
COPY src/ src/
# Свежесобранный бандл кладём поверх закоммиченного — в образ попадает он.
COPY --from=editor /editor/flow-editor.js src/Flow.Api/wwwroot/js/flow-editor.js
WORKDIR "/src/src/Flow.Api"
RUN dotnet build "./Flow.Api.csproj" --no-restore -c $BUILD_CONFIGURATION -o /app/build

FROM build AS publish
ARG BUILD_CONFIGURATION=Release
RUN dotnet publish "./Flow.Api.csproj" --no-restore -c $BUILD_CONFIGURATION -o /app/publish /p:UseAppHost=false \
    && test -s /app/publish/wwwroot/_framework/blazor.web.js \
    && test -s /app/publish/wwwroot/js/flow-editor.js

FROM base AS final
WORKDIR /app
# Даты интерфейса форматируются по локальному времени процесса (Services/Ru.cs). При WebAssembly это был
# пояс браузера, при серверном рендере — пояс контейнера, а у него по умолчанию UTC. Поэтому пояс задаётся
# явно: команда в одном поясе, «локальное время» у всех одно. Значение — дефолт образа, меняется
# переменной TZ в compose и в манифесте, без пересборки.
ENV TZ=Europe/Moscow
COPY --from=publish /app/publish .
ENTRYPOINT ["dotnet", "Flow.Api.dll"]
