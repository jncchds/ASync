# Both build stages run on the builder's own platform: their output (static files, a portable .NET publish) is the same
# for every target, so a multi-platform build compiles once and never under emulation.

# ── Stage 1: Build React UI ───────────────────────────────────────────────────
FROM --platform=$BUILDPLATFORM node:22-alpine AS ui-build
WORKDIR /ui
COPY src/async-ui/package*.json ./
RUN npm ci
COPY src/async-ui/ ./
COPY VERSION /VERSION
# Build to ./dist (override the dev outDir pointing to ASP.NET wwwroot)
RUN npx vite build --outDir ./dist --emptyOutDir

# ── Stage 2: Build .NET API ───────────────────────────────────────────────────
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS api-build
WORKDIR /src

# Copy project files first (layer caching). VERSION comes later: it changes with every release and would redo the restore.
COPY Directory.Build.props Directory.Packages.props ./
COPY src/ASync.Contracts/ASync.Contracts.csproj src/ASync.Contracts/
COPY src/ASync.Core/ASync.Core.csproj src/ASync.Core/
COPY src/ASync.Engine/ASync.Engine.csproj src/ASync.Engine/
COPY src/ASync.Storage/ASync.Storage.csproj src/ASync.Storage/
COPY src/ASync.Infrastructure/ASync.Infrastructure.csproj src/ASync.Infrastructure/
COPY src/ASync.Api/ASync.Api.csproj src/ASync.Api/
RUN dotnet restore src/ASync.Api/ASync.Api.csproj

# Copy source and build (publish restores again: quick, the packages are in the layer above, and it picks up VERSION).
# No apphost: it would be the builder's architecture, and the entry point is `dotnet ASync.Api.dll`.
COPY VERSION ./
COPY src/ASync.Contracts/ src/ASync.Contracts/
COPY src/ASync.Core/ src/ASync.Core/
COPY src/ASync.Engine/ src/ASync.Engine/
COPY src/ASync.Storage/ src/ASync.Storage/
COPY src/ASync.Infrastructure/ src/ASync.Infrastructure/
COPY src/ASync.Api/ src/ASync.Api/
RUN dotnet publish src/ASync.Api/ASync.Api.csproj -c Release -o /app/publish -p:UseAppHost=false

# ── Stage 3: Runtime ──────────────────────────────────────────────────────────
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
# Npgsql probes for GSSAPI on every connection and prints an error when the library is missing.
RUN apt-get update && apt-get install -y --no-install-recommends libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=api-build /app/publish ./

# Copy React build output into wwwroot
COPY --from=ui-build /ui/dist ./wwwroot

# Local storage back-ends live under /data (Storage__LocalRoots); mount a volume or host directory there.
RUN mkdir -p /data && chown app:app /data
VOLUME /data
# Run unprivileged (the .NET image's "app" user). Host directories mounted at /data must be writable by it (uid 1654).
USER $APP_UID
EXPOSE 8080
ENV ASPNETCORE_URLS=http://+:8080
ENTRYPOINT ["dotnet", "ASync.Api.dll"]
