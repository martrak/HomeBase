# The personal instance: a release build of the host in a container (see "My instance" in README.md).
# docker compose --profile mine up -d --build

FROM node:22-bookworm-slim AS web
WORKDIR /app/web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
# vite.config.ts builds into ../src/Homebase.Host/wwwroot
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /app
COPY src/ src/
COPY --from=web /app/src/Homebase.Host/wwwroot src/Homebase.Host/wwwroot
RUN dotnet publish src/Homebase.Host -c Release -o /out --nologo

FROM mcr.microsoft.com/dotnet/aspnet:10.0
# Npgsql probes for GSSAPI on connect; without the library it logs an error each time.
RUN apt-get update && apt-get install -y --no-install-recommends libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/*
# The host binds its own port (--listen/--port); stop the image's default 8080 binding warning.
ENV ASPNETCORE_HTTP_PORTS=
WORKDIR /app
COPY --from=build /out ./
VOLUME /data
EXPOSE 5300
ENTRYPOINT ["dotnet", "Homebase.dll", "--listen", "0.0.0.0", "--port", "5300", "--data", "/data"]
