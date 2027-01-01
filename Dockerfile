# =============================================================================
# Stage 1: Build alass-cli (Automatic Language-Agnostic Subtitle Synchronization)
# =============================================================================
FROM rust:1.85-bookworm AS alass-build
WORKDIR /src
RUN apt-get update && apt-get install -y --no-install-recommends git pkg-config && rm -rf /var/lib/apt/lists/*
RUN git clone --depth 1 https://github.com/kaegi/alass.git . \
    && cargo build --release --bin alass-cli

# =============================================================================
# Stage 2: Build & publish ASP.NET Core + Blazor Server app
# =============================================================================
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS dotnet-build
WORKDIR /src

COPY MovieInfo.sln ./
COPY src/MovieInfo.Core/MovieInfo.Core.csproj src/MovieInfo.Core/
COPY src/MovieInfo.Infrastructure/MovieInfo.Infrastructure.csproj src/MovieInfo.Infrastructure/
COPY src/MovieInfo.Web/MovieInfo.Web.csproj src/MovieInfo.Web/

RUN dotnet restore src/MovieInfo.Web/MovieInfo.Web.csproj

COPY src/ src/
RUN dotnet publish src/MovieInfo.Web/MovieInfo.Web.csproj -c Release -o /app/publish --no-restore \
    && test -f /app/publish/wwwroot/_framework/blazor.web.js

# =============================================================================
# Stage 3: Runtime image with ffmpeg, mkvtoolnix, alass, and ffsubsync
# =============================================================================
FROM mcr.microsoft.com/dotnet/aspnet:11.0 AS final
WORKDIR /app

# Install ffmpeg, mkvtoolnix, python3 for ffsubsync, curl for healthchecks, and English/Arabic fonts for libass burn-in
RUN apt-get update && apt-get install -y --no-install-recommends \
    ffmpeg \
    mkvtoolnix \
    python3 \
    python3-venv \
    python3-pip \
    ca-certificates \
    curl \
    fontconfig \
    fonts-liberation \
    fonts-dejavu-core \
    fonts-noto-core \
    && rm -rf /var/lib/apt/lists/*

# Pre-bundle Scene Cutter's English & Arabic Google Fonts (.ttf) so FFmpeg/libass renders them identically even offline
COPY scripts/bundle-fonts.py /tmp/bundle-fonts.py
RUN python3 /tmp/bundle-fonts.py \
    && rm -f /tmp/bundle-fonts.py \
    && fc-cache -fv

# Install alass binary from Rust build stage
COPY --from=alass-build /src/target/release/alass-cli /usr/local/bin/alass
RUN chmod +x /usr/local/bin/alass && ln -sf /usr/local/bin/alass /usr/local/bin/alass-cli

# Install ffsubsync into an isolated venv (optional fallback sync engine)
RUN python3 -m venv /opt/ffsubsync \
    && /opt/ffsubsync/bin/pip install --no-cache-dir --upgrade pip setuptools wheel \
    && /opt/ffsubsync/bin/pip install --no-cache-dir ffsubsync \
    && ln -sf /opt/ffsubsync/bin/ffsubsync /usr/local/bin/ffsubsync

# Create default data and media directories
RUN mkdir -p /data/posters /data/clips /data/fonts /data/models/tinyasr /movies

ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_EnableDiagnostics=0 \
    NVIDIA_VISIBLE_DEVICES=all \
    NVIDIA_DRIVER_CAPABILITIES=compute,video,utility \
    MovieInfo__DataDirectory=/data \
    ConnectionStrings__DefaultConnection="Data Source=/data/movieinfo.db"

COPY --from=dotnet-build /app/publish ./

VOLUME ["/movies", "/data"]
EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
    CMD curl -fsS http://localhost:8080/api/health || exit 1

ENTRYPOINT ["dotnet", "MovieInfo.Web.dll"]
