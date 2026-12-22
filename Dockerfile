# Build stage: Ubuntu 24.04 / Noble with .NET SDK
FROM mcr.microsoft.com/dotnet/sdk:10.0-noble@sha256:ed034a8bf0b24ded0cbbac07e17825d8e9ebfe21e308191d0f7421eaf5ad4664 AS build
ARG TARGETARCH

WORKDIR /src

RUN test "$TARGETARCH" = amd64 && \
    printf '%s\n' \
      'Types: deb' \
      'URIs: https://snapshot.ubuntu.com/ubuntu/20260731T000000Z/' \
      'Suites: noble noble-updates noble-security' \
      'Components: main universe' \
      'Signed-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg' \
      > /etc/apt/sources.list.d/ubuntu.sources && \
    apt-get update && \
    apt-get install -y --no-install-recommends \
      git=1:2.43.0-1ubuntu7.3 \
      build-essential=12.10ubuntu1 \
      binutils=2.42-4ubuntu2.10 \
      cmake=3.28.3-1build7 \
      ninja-build=1.11.1-2 \
      ca-certificates=20260601~24.04.1 \
      pkg-config=1.8.1-2build1 \
      libssl-dev=3.0.13-0ubuntu3.12 \
      libsodium-dev=1.0.18-1ubuntu0.24.04.1 \
      libzmq3-dev=4.3.5-1build2 \
      libboost-all-dev=1.83.0.1ubuntu2 \
      libgmp-dev=2:6.3.0+dfsg-2ubuntu6.1 \
    && rm -rf /var/lib/apt/lists/* && \
    groupadd --system --gid 10001 builder && \
    useradd --system --uid 10001 --gid builder --create-home \
      --home-dir /home/builder --shell /usr/sbin/nologin builder && \
    chown builder:builder /src && \
    install -d -o builder -g builder /app

COPY --chown=builder:builder . .

USER builder:builder

RUN dotnet restore src/Miningcore/Miningcore.csproj --locked-mode && \
    dotnet publish src/Miningcore/Miningcore.csproj --no-restore \
    -c Release \
    -p:UseAppHost=true \
    -o /app/build

# Runtime stage: Ubuntu 24.04 / Noble with ASP.NET runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble@sha256:1fa23fc4872d95fd71c2833ebe65d7e84a43b2d51a31d119516852f13d9505a7 AS runtime
ARG TARGETARCH

WORKDIR /app

RUN test "$TARGETARCH" = amd64 && \
    printf '%s\n' \
      'Types: deb' \
      'URIs: https://snapshot.ubuntu.com/ubuntu/20260731T000000Z/' \
      'Suites: noble noble-updates noble-security' \
      'Components: main universe' \
      'Signed-By: /usr/share/keyrings/ubuntu-archive-keyring.gpg' \
      > /etc/apt/sources.list.d/ubuntu.sources && \
    apt-get update && \
    apt-get install -y --no-install-recommends \
      ca-certificates=20260601~24.04.1 \
      libssl3t64=3.0.13-0ubuntu3.12 \
      libsodium23=1.0.18-1ubuntu0.24.04.1 \
      libzmq5=4.3.5-1build2 \
      libgmp10=2:6.3.0+dfsg-2ubuntu6.1 \
      curl=8.5.0-2ubuntu10.11 \
      tzdata=2025b-0ubuntu0.24.04.1 \
    && rm -rf /var/lib/apt/lists/* && \
    groupadd --system --gid 10001 miningcore && \
    useradd --system --uid 10001 --gid miningcore --no-create-home \
      --home-dir /nonexistent --shell /usr/sbin/nologin miningcore

COPY --chown=miningcore:miningcore --from=build /app/build/ /app/

USER miningcore:miningcore

EXPOSE 4000

ENTRYPOINT ["./Miningcore"]
CMD ["-c", "/config/config.json"]
