FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY AgentJob.Api/AgentJob.Api.csproj AgentJob.Api/
RUN dotnet restore AgentJob.Api/AgentJob.Api.csproj
COPY AgentJob.Api/ AgentJob.Api/
RUN dotnet publish AgentJob.Api/AgentJob.Api.csproj -c Release -o /app/publish --no-restore /p:UseAppHost=false

# uv provides uvx, which starts the JobSpy MCP server. Installed from PyPI so
# the build does not depend on ghcr.io (unreachable on some networks).
FROM python:3.12-slim AS uvtool
RUN pip install --no-cache-dir uv \
    && mkdir -p /uvbin \
    && cp "$(command -v uv)" /uvbin/uv \
    && cp "$(command -v uvx)" /uvbin/uvx

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

COPY --from=uvtool /uvbin/uv /uvbin/uvx /usr/local/bin/

COPY --from=build /app/publish .

# Browser automation runs Chrome/Chromium against a virtual display inside the container.
ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
# The apt mirror can be swapped with --build-arg when a network blocks the defaults.
ARG APT_MIRROR=archive.ubuntu.com
ARG APT_SECURITY_MIRROR=security.ubuntu.com
RUN if [ -f /etc/apt/sources.list.d/ubuntu.sources ]; then \
        sed -i \
            -e "s|http://archive.ubuntu.com/ubuntu|http://${APT_MIRROR}/ubuntu|g" \
            -e "s|http://security.ubuntu.com/ubuntu|http://${APT_SECURITY_MIRROR}/ubuntu|g" \
            /etc/apt/sources.list.d/ubuntu.sources; \
    fi \
    && apt-get update \
    && apt-get install -y --no-install-recommends xvfb libatomic1 \
    && rm -rf /var/lib/apt/lists/* \
    && NODE_BIN="$(find /app/.playwright/node -type f -name node | head -n 1)" \
    && test -n "$NODE_BIN" \
    && "$NODE_BIN" /app/.playwright/package/cli.js install --with-deps chromium \
    && rm -rf /var/lib/apt/lists/*

ENV ASPNETCORE_URLS=http://+:5229 \
    ASPNETCORE_ENVIRONMENT=Production \
    Storage__DatabasePath=App_Data/autojob.db \
    DOTNET_CLI_TELEMETRY_OPTOUT=1

COPY AgentJob.Api/docker-entrypoint.sh /app/docker-entrypoint.sh
RUN chmod +x /app/docker-entrypoint.sh

EXPOSE 5229

ENTRYPOINT ["/app/docker-entrypoint.sh"]
