# syntax=docker/dockerfile:1

# The `test` stage runs the tests; CI builds it before the image (see
# .github/workflows/build.yml). The final image is the published API only.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
# Project files first, so the restore layer is cached until a dependency changes.
COPY Foreman.slnx ./
COPY Foreman.Api/Foreman.Api.csproj Foreman.Api/
COPY Foreman.Api.Tests/Foreman.Api.Tests.csproj Foreman.Api.Tests/
RUN dotnet restore Foreman.slnx
COPY . .
RUN dotnet build Foreman.slnx -c Release --no-restore

FROM build AS test
RUN dotnet test Foreman.slnx -c Release --no-build

FROM build AS publish
RUN dotnet publish Foreman.Api/Foreman.Api.csproj -c Release --no-build -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
COPY --from=publish /app/publish .
# Non-root user that the aspnet image provides. It listens on 8080
# (ASPNETCORE_HTTP_PORTS). Health: GET /api/health.
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Foreman.Api.dll"]
