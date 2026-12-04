# syntax=docker/dockerfile:1

# Built from the repository root (`docker build -f api/Dockerfile .`): the image
# carries the worker (daemon/) as well, as downloads for every platform.
# The `test` stage runs the API's and the daemon's tests; CI builds it before
# the image (see .github/workflows/api.yml). The final image is the published
# API plus the worker builds under /app/workers.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Project files first, so the restore layer is cached until a dependency changes.
COPY api/Foreman.slnx api/
COPY api/Foreman.Api/Foreman.Api.csproj api/Foreman.Api/
COPY api/Foreman.Api.Tests/Foreman.Api.Tests.csproj api/Foreman.Api.Tests/
COPY daemon/Foreman.Daemon.slnx daemon/
COPY daemon/Foreman.Daemon/Foreman.Daemon.csproj daemon/Foreman.Daemon/
COPY daemon/Foreman.Daemon.Tests/Foreman.Daemon.Tests.csproj daemon/Foreman.Daemon.Tests/
RUN dotnet restore api/Foreman.slnx && dotnet restore daemon/Foreman.Daemon.slnx
COPY api/ api/
COPY daemon/ daemon/
RUN dotnet build api/Foreman.slnx -c Release --no-restore \
 && dotnet build daemon/Foreman.Daemon.slnx -c Release --no-restore

FROM build AS test
# The daemon's tests make real git worktrees: git needs an identity.
RUN git config --global user.email "test@foreman.invalid" && git config --global user.name "Foreman tests"
RUN dotnet test api/Foreman.slnx -c Release --no-build \
 && dotnet test daemon/Foreman.Daemon.slnx -c Release --no-build

FROM build AS publish
RUN dotnet publish api/Foreman.Api/Foreman.Api.csproj -c Release --no-build -o /app/publish

# The worker, one self-contained file per platform, and release.json: the
# version and each file's SHA-256, which the API serves and the worker checks
# before it replaces itself.
FROM build AS workers
# The commit the image is built from (CI passes sha-<12 hex>); "dev" never updates.
# Not VERSION: build arguments are environment variables, and MSBuild would
# take that one for the project's own $(Version).
ARG FOREMAN_VERSION=dev
RUN set -eu; \
    for rid in win-x64 linux-x64 linux-arm64 osx-arm64; do \
      dotnet publish daemon/Foreman.Daemon/Foreman.Daemon.csproj -c Release -r "$rid" --self-contained \
        -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:DebugType=none \
        -p:InformationalVersion="$FOREMAN_VERSION" -o "/app/workers/$rid"; \
      find "/app/workers/$rid" -type f ! -name 'foreman-worker' ! -name 'foreman-worker.exe' -delete; \
    done; \
    cd /app/workers; \
    { printf '{"version":"%s","files":[' "$FOREMAN_VERSION"; sep=''; \
      for rid in win-x64 linux-x64 linux-arm64 osx-arm64; do \
        file=$(ls "$rid"); \
        printf '%s{"rid":"%s","file":"%s","sha256":"%s","size":%s}' "$sep" "$rid" "$file" \
          "$(sha256sum "$rid/$file" | cut -d' ' -f1)" "$(stat -c %s "$rid/$file")"; \
        sep=','; \
      done; \
      printf ']}'; } > release.json; \
    cat release.json

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=publish /app/publish .
COPY --from=workers /app/workers ./workers
# Non-root user that the aspnet image provides. It listens on 8080
# (ASPNETCORE_HTTP_PORTS). Health: GET /api/health.
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Foreman.Api.dll"]
