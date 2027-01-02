FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0.101@sha256:d50f6bd1a60bcc7a16eb0ea542e5663a7ddba5308a35f106c53e5c4465873831 AS sdk
FROM --platform=$BUILDPLATFORM node:26.15.1-bookworm@sha256:46b1474ea201f33d5e7e48161021d9951de265d886ec0e638ebfb430ac3e84be AS node

# Prepare SOURCE.tar.gz with eng/source-archive.sh before building. Both producers
# consume that exact source inventory, which is also offered by the publications.
FROM --platform=$BUILDPLATFORM sdk AS source
WORKDIR /source
COPY SOURCE.tar.gz /tmp/SOURCE.tar.gz
RUN tar -xzf /tmp/SOURCE.tar.gz -C /source

FROM --platform=$BUILDPLATFORM source AS catalogs
RUN --mount=type=cache,target=/root/.nuget/packages \
    bash eng/prepare-browser-catalogs.sh /catalogs

FROM --platform=$BUILDPLATFORM node AS frontend
WORKDIR /source
COPY --from=source /source/ ./
COPY --from=catalogs /catalogs ./web/artifacts/catalogs
RUN --mount=type=cache,target=/root/.npm \
    test "$(node --version)" = "v$(cat .node-version)" \
    && npm install --global --ignore-scripts "npm@$(node -p 'require("./web/package.json").engines.npm')" \
    && npm --prefix web ci \
    && npm --prefix web run build

FROM quay.io/keycloak/keycloak:26.8.4-2@sha256:d6fa62cdbf02f731d58ecc23d26dc90d3696a7bd839d6452189ad19b454bb165 AS keycloak

# Keycloak's own sign-in and account pages and their texts, to check ours against.
FROM --platform=$BUILDPLATFORM eclipse-temurin:21-jdk@sha256:a23dfdaf46f0fed2a5332565fe504fc02cfe0149ca68f6a58722ab96020cf68d AS keycloak-pages
COPY --from=keycloak /opt/keycloak/lib/lib/main /keycloak-lib
COPY --from=source /source/deployment/identity-theme/keycloak-login.sha256 /keycloak-login.sha256
# Our login page is a copy of Keycloak's with one button added, so a changed original must be taken over.
RUN mkdir /original && cd /original \
    && jar --extract --file /keycloak-lib/org.keycloak.keycloak-themes-[0-9]*.jar theme/base/login theme/keycloak.v2/login theme/base/account \
    && jar --extract --file /keycloak-lib/org.keycloak.keycloak-account-ui-[0-9]*.jar theme/keycloak.v3/account \
    && jar --extract --file /keycloak-lib/org.keycloak.keycloak-services-[0-9]*.jar theme-resources/templates \
    && { sha256sum --check /keycloak-login.sha256 \
      || { echo 'Keycloak changed its login page: see deployment/identity-theme/login.ftl.' >&2; exit 1; }; }

FROM --platform=$BUILDPLATFORM node AS identity-themes
WORKDIR /source
COPY --from=keycloak-pages /original /keycloak
COPY --from=source /source/web/src/theme/tokens.json ./web/src/theme/tokens.json
COPY --from=source /source/web/public/brand.svg ./web/public/brand.svg
COPY --from=source /source/deployment/identity-theme/ ./deployment/identity-theme/
COPY --from=source /source/deployment/identity-account/ ./deployment/identity-account/
RUN node deployment/identity-theme/check-texts.mjs /keycloak \
    && node deployment/identity-theme/generate.mjs /theme/login \
    && node deployment/identity-account/check-texts.mjs /keycloak \
    && mkdir /theme/account \
    && cp -R deployment/identity-account/theme.properties deployment/identity-account/messages /theme/account/ \
    && find /theme -type d -exec chmod 0755 {} + \
    && find /theme -type f -exec chmod 0644 {} +

FROM --platform=$BUILDPLATFORM eclipse-temurin:21-jdk@sha256:a23dfdaf46f0fed2a5332565fe504fc02cfe0149ca68f6a58722ab96020cf68d AS identity-locale
COPY --from=keycloak /opt/keycloak/lib/lib/main /keycloak-lib
COPY --from=source /source/deployment/identity-locale/ /locale/
RUN mkdir /classes \
    && javac --release 21 -cp '/keycloak-lib/*' -d /classes /locale/ScriptLocaleFactory.java \
    && jar --create --file /claimgrind-script-locale.jar -C /classes . -C /locale META-INF \
    && chmod 0644 /claimgrind-script-locale.jar

FROM --platform=$BUILDPLATFORM eclipse-temurin:21-jdk@sha256:a23dfdaf46f0fed2a5332565fe504fc02cfe0149ca68f6a58722ab96020cf68d AS identity-probe
COPY --from=source /source/deployment/identity-probe/ /probe/
RUN mkdir /classes \
    && javac --release 21 -d /classes /probe/RealmProbe.java \
    && jar --create --file /claimgrind-realm-probe.jar -C /classes . \
    && chmod 0644 /claimgrind-realm-probe.jar

FROM keycloak AS identity
COPY --from=identity-themes /theme /opt/keycloak/themes/claimgrind
COPY --from=identity-locale /claimgrind-script-locale.jar /opt/keycloak/providers/
# Outside providers/: the healthcheck runs it, Keycloak never loads it.
COPY --from=identity-probe /claimgrind-realm-probe.jar /opt/claimgrind/
# Build-time options are fixed here: its own PostgreSQL, health checks, the locale selector, no admin
# console and no device sign-in, where one person approves another device's sign-in by a code. The
# service starts with --optimized and supplies runtime options only.
RUN /opt/keycloak/bin/kc.sh build --db=postgres --health-enabled=true --features-disabled=admin,device-flow,identity-brokering-api,twitter-broker \
    --spi-locale-selector--provider=claimgrind-script

FROM --platform=$BUILDPLATFORM sdk AS build
WORKDIR /source
COPY --from=source /source/ ./
COPY --from=frontend /source/web/dist ./web/dist
# The runtime starts the DLL with dotnet, so the payload carries no native host.
# The published server payload is public and can inherit private source modes.
# Normalize only the publish directory for the non-root runtime user.
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore ClaimGrind.slnx --locked-mode \
    && dotnet publish src/ClaimGrind.Server/ClaimGrind.Server.fsproj --configuration Release --no-restore \
       --self-contained false -p:UseAppHost=false --output /published/server \
    && find /published/server -type d -exec chmod 0755 {} + \
    && find /published/server -type f -exec chmod 0644 {} +

# Alpine (musl) ASP.NET runtime with full ICU data, time-zone data and CA certificates.
FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-alpine3.24-extra@sha256:94bb4a3886fabfaa6568994feefe2f87d4a12f9ff3886d73cc30b92ce58467f9 AS runtime
WORKDIR /app
COPY --from=build /published/server/ ./
# Administration offers the databases the hybrid key exchange alone. OpenSSL ignores a missing file, so
# the file comes with the image instead of a mount.
COPY --from=source --chmod=0644 /source/deployment/database-clients.cnf ./
# Compose mounts the writer's own socket volume here; the writer refuses a directory it does not own.
RUN mkdir -m 0755 /run/claimgrind-writer
# Process memory holds case data in plaintext. The runtime writes no crash dump and opens no
# diagnostics socket through which another process could request one, unless an operator
# deliberately overrides this.
ENV DOTNET_DbgEnableMiniDump=0 DOTNET_EnableDiagnostics=0
USER $APP_UID
ENTRYPOINT ["dotnet", "claimgrind-server.dll"]
