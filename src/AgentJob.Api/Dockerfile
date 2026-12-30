# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore in its own layer against only the project file, so editing code does not
# re-download packages; the BuildKit mount keeps the NuGet cache across builds.
COPY AgentJob.Api/AgentJob.Api.csproj AgentJob.Api/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore AgentJob.Api/AgentJob.Api.csproj

COPY AgentJob.Api/ AgentJob.Api/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish AgentJob.Api/AgentJob.Api.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

COPY --from=build /app/publish .

# The container ships no browser: the desk runs in the user's own browser and the Chrome
# extension does the form filling there. Browser-only steps of the API (the Playwright
# fallback for LinkedIn pages and the apply-page search) are skipped when no Chromium is
# present; the direct scrapers and the guest posting fragment work without one.
ENV ASPNETCORE_URLS=http://+:5229 \
    ASPNETCORE_ENVIRONMENT=Production \
    Storage__DatabasePath=App_Data/autojob.db \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

EXPOSE 5229
ENTRYPOINT ["dotnet", "AgentJob.Api.dll"]
