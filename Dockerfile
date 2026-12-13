# syntax=docker/dockerfile:1
#
# VRCX web container.
#
#   frontend  - builds the Vue frontend with vite (output: /build/build/html)
#   backend   - publishes the VRCX-Web ASP.NET Core host for linux-x64
#   runtime   - aspnet runtime image + frontend + backend
#
# The container serves the VRCX web UI on port 8063 and bridges the browser
# to the VRCX .NET backend over the /interop WebSocket (same call surface as
# the desktop builds). See DOCKER.md for usage.

# ---------------------------- frontend -----------------------------
FROM node:24-bookworm-slim AS frontend
WORKDIR /build

# .npmrc carries the repo's engine-strict/min-release-age settings;
# package-lock.json pins every dependency.
COPY package.json package-lock.json .npmrc ./
RUN npm ci --no-audit --no-fund

# vite.config.js reads ../Version relative to src/
COPY Version ./
# onboarding dialogs import ../../../images/VRCX.png from the repo root
COPY images ./images
COPY src ./src

# Stamp the deployed git commit so the UI can offer updates when GitHub has
# newer commits. Pass it at build time, e.g.:
#   VITE_GIT_COMMIT=$(git rev-parse HEAD) docker compose up -d --build
ARG VITE_GIT_COMMIT=""
ENV VITE_GIT_COMMIT=${VITE_GIT_COMMIT}
RUN npx vite build src

# ----------------------------- backend -----------------------------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS backend
WORKDIR /src

# .dockerignore keeps node_modules/, build/, bin/ and obj/ out of the context.
COPY Dotnet ./Dotnet
COPY Version ./Version
COPY images ./images

# Platform=x64 is required by Dotnet/Directory.Build.props.
RUN dotnet publish Dotnet/VRCX-Web/VRCX-Web.csproj \
        -c Release \
        -r linux-x64 \
        -p:Platform=x64 \
        --self-contained false \
        -o /publish \
        --nologo

# ----------------------------- runtime -----------------------------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

# libfontconfig1 is required by SkiaSharp's native library (libSkiaSharp.so).
RUN apt-get update \
    && apt-get install -y --no-install-recommends libfontconfig1 \
    && rm -rf /var/lib/apt/lists/* \
    && useradd --system --create-home --home-dir /home/vrcx vrcx

WORKDIR /app
COPY --from=backend /publish ./
COPY --from=frontend /build/build/html ./html

RUN mkdir -p /app/data \
    && chown -R vrcx:vrcx /app

ENV VRCX_WEB_PORT=8063 \
    VRCX_WEB_ROOT=/app/html \
    VRCX_CONFIG_DIR=/app/data

USER vrcx
EXPOSE 8063

ENTRYPOINT ["dotnet", "VRCX-Web.dll"]