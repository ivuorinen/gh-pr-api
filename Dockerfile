# syntax=docker/dockerfile:1

FROM mcr.microsoft.com/dotnet/sdk:11.0@sha256:2794448a07118a6eaf00f29ab5d2bf44928517ce5ff86505a63a69230374f599 AS build
WORKDIR /src

COPY Directory.Build.props ./
COPY Directory.Packages.props ./
COPY global.json ./
COPY src/GhPrApi/GhPrApi.csproj src/GhPrApi/
COPY src/GhPrApi/packages.lock.json src/GhPrApi/
RUN dotnet restore src/GhPrApi/GhPrApi.csproj --locked-mode

COPY src/GhPrApi src/GhPrApi
RUN dotnet publish src/GhPrApi/GhPrApi.csproj -c Release -o /app/publish /p:UseAppHost=false

# The runtime image may run a newer major than the app's TargetFramework (net10.0): the app
# sets RollForward to LatestMajor (Directory.Build.props), so it starts on whatever runtime the
# image carries. The build stage must carry the SDK global.json names, because global.json is
# copied into it. Renovate updates both images, global.json and CI's dotnet-version in one
# group (renovate.json).
FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:8f53668f73aeeaa7a97b2306c11c982889bbb9e2f30f2054e791ebc42658aa1c AS runtime
WORKDIR /app

# The aspnet runtime image ships no HTTP client (no curl/wget/nc), so HEALTHCHECK needs one.
# Deliberately unpinned: pinning curl to an exact apt version breaks the build as soon as
# Ubuntu supersedes it and drops the old one from the archive, and this image is rebuilt on
# every merge -- taking the current patched curl is the safer trade for a network tool.
# hadolint ignore=DL3008
RUN apt-get update \
 && apt-get install -y --no-install-recommends curl \
 && rm -rf /var/lib/apt/lists/*

# The image runs as uid 1654 (app) and a freshly mounted volume is root-owned, so create and
# chown the cache mount point before dropping privileges. Miss this and the app silently falls
# back to the in-memory tier only. 1654 is the aspnet image's APP_UID, written as a literal:
# hadolint (DL3066) cannot resolve a variable to a numeric id, and the host cannot resolve a name.
RUN mkdir -p /data && chown 1654:1654 /data
# Nothing below runs a command at build time, and COPY's ownership does not follow USER, so the
# rest of the stage is unaffected; the HEALTHCHECK command is then declared as this user too.
USER 1654
VOLUME ["/data"]

# Point the cache at the volume by default. The code default is a relative "cache.db", which
# resolves under the read-only /app and would silently drop the image to the in-memory tier for
# anyone running the image without setting this.
ENV GitHub__CachePath=/data/cache.db

ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080

# /health/live, not /health/ready: readiness reports GitHub reachability, and a container
# health check must not restart a working process because an upstream is down.
# Exec form: Docker treats any non-zero exit as a failed probe, so curl's own exit code is
# enough and no shell is needed to normalise it.
HEALTHCHECK --interval=30s --timeout=3s --start-period=10s --retries=3 \
  CMD ["curl", "-fsS", "-o", "/dev/null", "http://localhost:8080/health/live"]

COPY --from=build /app/publish .
# The published image redistributes third-party package binaries (Polly, SQLitePCLRaw, the
# Microsoft.* packages the app brings itself); their licenses require these notices to travel
# with them.
COPY LICENSE THIRD-PARTY-NOTICES.txt ./
ENTRYPOINT ["dotnet", "GhPrApi.dll"]
