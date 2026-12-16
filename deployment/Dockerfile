FROM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:2a660309f71c98a08ed4f643fa97af262918c1ceb692121c05b08ad9b5e36e01 AS sdk
FROM node:26.15.0-bookworm@sha256:b355f0cc26c413eda7a4e04be3d14a992b5aa37ee2a5d772f626f01f77c47255 AS node

# Prepare SOURCE.tar.gz with eng/source-archive.sh before building. Both producers
# consume that exact source inventory, which is also offered by the publications.
FROM sdk AS source
WORKDIR /source
COPY SOURCE.tar.gz /tmp/SOURCE.tar.gz
RUN tar -xzf /tmp/SOURCE.tar.gz -C /source

FROM source AS catalogs
RUN --mount=type=cache,target=/root/.nuget/packages \
    bash eng/prepare-browser-catalogs.sh /catalogs

FROM node AS frontend
WORKDIR /source
COPY --from=source /source/ ./
COPY --from=catalogs /catalogs ./web/artifacts/catalogs
RUN --mount=type=cache,target=/root/.npm \
    test "$(node --version)" = "v$(cat .node-version)" \
    && npm install --global --ignore-scripts "npm@$(node -p 'require("./web/package.json").engines.npm')" \
    && npm --prefix web ci \
    && npm --prefix web run build

FROM node AS identity-theme
WORKDIR /source
COPY --from=source /source/web/src/theme/tokens.json ./web/src/theme/tokens.json
COPY --from=source /source/web/public/brand.svg ./web/public/brand.svg
COPY --from=source /source/deployment/identity-theme/ ./deployment/identity-theme/
RUN node deployment/identity-theme/generate.mjs /theme \
    && find /theme -type d -exec chmod 0755 {} + \
    && find /theme -type f -exec chmod 0644 {} +

FROM quay.io/keycloak/keycloak:26.8.3@sha256:d4b6ba7b426d96b94d4b47d631d6eaa435c86a4857785491522aec92c51bc222 AS keycloak
FROM eclipse-temurin:21-jdk@sha256:a23dfdaf46f0fed2a5332565fe504fc02cfe0149ca68f6a58722ab96020cf68d AS identity-locale
COPY --from=keycloak /opt/keycloak/lib/lib/main /keycloak-lib
COPY --from=source /source/deployment/identity-locale/ /locale/
RUN mkdir /classes \
    && javac --release 21 -cp '/keycloak-lib/*' -d /classes /locale/ScriptLocaleFactory.java \
    && jar --create --file /claimgrind-script-locale.jar -C /classes . -C /locale META-INF \
    && chmod 0644 /claimgrind-script-locale.jar

FROM keycloak AS identity
COPY --from=identity-theme /theme /opt/keycloak/themes/claimgrind/login
COPY --from=identity-locale /claimgrind-script-locale.jar /opt/keycloak/providers/

FROM sdk AS build
WORKDIR /source
COPY --from=source /source/ ./
COPY --from=frontend /source/web/dist ./web/dist
# Public assets can inherit checkout modes. Package them for non-root readers.
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore ClaimGrind.slnx --locked-mode \
    && dotnet publish src/ClaimGrind.Server/ClaimGrind.Server.fsproj --configuration Release --no-restore --output /published/server \
    && find /published/server/wwwroot -type d -exec chmod 0755 {} + \
    && find /published/server/wwwroot -type f -exec chmod 0644 {} +

FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-resolute-chiseled-extra@sha256:62902a8f21a98ade71a906ba685357939da9c385528ca7b36a3708f04e676e7f AS runtime
WORKDIR /app
COPY --from=build /published/server/ ./
USER $APP_UID
ENTRYPOINT ["dotnet", "claimgrind-server.dll"]
