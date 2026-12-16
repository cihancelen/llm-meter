# syntax=docker/dockerfile:1

FROM --platform=$BUILDPLATFORM node:22-alpine AS dashboard
WORKDIR /repo/dashboard
RUN corepack enable
COPY dashboard/package.json dashboard/pnpm-lock.yaml ./
RUN pnpm install --frozen-lockfile
COPY dashboard/ ./
# Writes to ../src/LlmMeter.Gateway/wwwroot.
RUN pnpm build

FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS build
WORKDIR /repo
# Restoring before copying the code keeps the packages in a layer that survives code changes.
COPY global.json .editorconfig Directory.Build.props Directory.Packages.props ./
COPY src/LlmMeter.Gateway/LlmMeter.Gateway.csproj src/LlmMeter.Gateway/
COPY src/LlmMeter.MockUpstream/LlmMeter.MockUpstream.csproj src/LlmMeter.MockUpstream/
RUN dotnet restore src/LlmMeter.Gateway && dotnet restore src/LlmMeter.MockUpstream
COPY src/LlmMeter.Gateway/ src/LlmMeter.Gateway/
COPY src/LlmMeter.MockUpstream/ src/LlmMeter.MockUpstream/
COPY --from=dashboard /repo/src/LlmMeter.Gateway/wwwroot/ src/LlmMeter.Gateway/wwwroot/
RUN dotnet publish src/LlmMeter.Gateway -c Release --no-restore -p:UseAppHost=false -o /out/gateway \
 && dotnet publish src/LlmMeter.MockUpstream -c Release --no-restore -p:UseAppHost=false -o /out/mock

# The base image listens on 8080 and brings an unprivileged user, whose id is in APP_UID.
FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine AS runtime
WORKDIR /app
USER $APP_UID
EXPOSE 8080

FROM runtime AS mock
COPY --from=build /out/mock ./
ENTRYPOINT ["dotnet", "LlmMeter.MockUpstream.dll"]

# Last, so that `docker build .` builds the gateway.
FROM runtime AS gateway
COPY --from=build /out/gateway ./
HEALTHCHECK --interval=10s --timeout=3s --start-period=30s CMD wget -q --spider http://localhost:8080/healthz || exit 1
ENTRYPOINT ["dotnet", "LlmMeter.Gateway.dll"]
