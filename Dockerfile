# App + dnsmasq in one container. Use this image for running dnsmasq (and the UI) in Docker.
# Both run as root; file permissions work because config dirs are in the container.
# For dnsmasq on the host, use the self-contained publish (scripts/publish-self-contained.sh)
# or run the app on the host; see DnsmasqOptions XML doc for permissions and ReloadCommand scope.
#
# Dnsmasq install mode for the test harness:
# - DNSMASQ_VERSION=latest (default): build the latest stable upstream dnsmasq release.
# - DNSMASQ_VERSION=<version>       : build that exact upstream release (e.g. 2.91).
# - DNSMASQ_VERSION=distro          : use the distro package from apt.
#
# This keeps day-to-day harness use close to upstream while still allowing pinned-version testing.

ARG DNSMASQ_VERSION=
FROM mcr.microsoft.com/dotnet/aspnet:10.0.15 AS base
WORKDIR /app
EXPOSE 8080
EXPOSE 8081

FROM mcr.microsoft.com/dotnet/sdk:10.0.404 AS build
WORKDIR /src
COPY Directory.Build.props global.json NuGet.Config ./
COPY ["src/DnsmasqWebUI/DnsmasqWebUI.csproj", "src/DnsmasqWebUI/packages.lock.json", "src/DnsmasqWebUI/"]
RUN dotnet restore "src/DnsmasqWebUI/DnsmasqWebUI.csproj" --locked-mode
COPY . .
WORKDIR "/src/src/DnsmasqWebUI"
RUN dotnet build "DnsmasqWebUI.csproj" -c Release -o /app/build --no-restore

FROM build AS publish
RUN dotnet publish "DnsmasqWebUI.csproj" -c Release -o /app/publish --no-restore /p:UseAppHost=false

FROM base AS final
ARG DNSMASQ_VERSION=latest
ARG DNSMASQ_FEATURES=default
WORKDIR /app
# Containers need an all-interface listener for their internal network. Control
# host exposure with the Docker/Compose port mapping rather than copying this
# value into a host installation.
ENV ASPNETCORE_URLS=http://+:8080
# Install dnsmasq either from the distro package or by building an upstream release.
RUN case "$DNSMASQ_FEATURES" in \
      default) DNSMASQ_COPTS=""; DNSMASQ_BUILD_DEPS="" ;; \
      dnssec-nftset) DNSMASQ_COPTS="-DHAVE_DNSSEC -DHAVE_NFTSET"; DNSMASQ_BUILD_DEPS="nettle-dev libgmp-dev libnftables-dev pkg-config" ;; \
      *) echo "Unknown DNSMASQ_FEATURES: $DNSMASQ_FEATURES" >&2; exit 1 ;; \
    esac \
    && if [ "$DNSMASQ_VERSION" = "distro" ]; then \
    test "$DNSMASQ_FEATURES" = default \
    && apt-get update && apt-get install -y --no-install-recommends dnsmasq procps util-linux \
    && rm -rf /var/lib/apt/lists/*; \
    else \
    apt-get update && apt-get install -y --no-install-recommends procps util-linux curl build-essential xz-utils ca-certificates $DNSMASQ_BUILD_DEPS \
    && rm -rf /var/lib/apt/lists/* \
    && if [ "$DNSMASQ_VERSION" = "latest" ]; then \
         DNSMASQ_VERSION="$(curl -fsSL https://thekelleys.org.uk/dnsmasq/ | grep -o 'dnsmasq-[0-9][0-9.]*\.tar\.xz' | sed 's/^dnsmasq-//; s/\.tar\.xz$//' | sort -V | tail -n1)"; \
       fi \
    && test -n "$DNSMASQ_VERSION" \
    && echo "Building dnsmasq $DNSMASQ_VERSION from upstream source" \
    && curl -fsSL "https://thekelleys.org.uk/dnsmasq/dnsmasq-${DNSMASQ_VERSION}.tar.xz" -o /tmp/dnsmasq.tar.xz \
    && tar -C /tmp -xJf /tmp/dnsmasq.tar.xz \
    && make -C /tmp/dnsmasq-${DNSMASQ_VERSION} -j"$(nproc)" COPTS="$DNSMASQ_COPTS" \
    && make -C /tmp/dnsmasq-${DNSMASQ_VERSION} install PREFIX=/usr COPTS="$DNSMASQ_COPTS" \
    && rm -rf /tmp/dnsmasq-${DNSMASQ_VERSION} /tmp/dnsmasq.tar.xz \
    && apt-get purge -y build-essential curl xz-utils \
    && apt-get autoremove -y --purge \
    && rm -rf /var/lib/apt/lists/*; \
    fi \
    && dnsmasq --version
COPY scripts/entrypoint.sh scripts/dnsmasq-status.sh scripts/restart-dnsmasq.sh ./
RUN chmod +x entrypoint.sh dnsmasq-status.sh restart-dnsmasq.sh
# curl for HEALTHCHECK (aspnet image has no curl/wget)
RUN apt-get update && apt-get install -y --no-install-recommends curl && rm -rf /var/lib/apt/lists/*
# .NET publish last - only this layer invalidates when code changes
COPY --from=publish /app/publish .
ENTRYPOINT ["./entrypoint.sh"]
HEALTHCHECK --interval=30s --timeout=5s --start-period=5s --retries=3 \
  CMD curl -f -s http://localhost:8080/healthz/ready || exit 1
