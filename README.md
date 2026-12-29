# MovieInfo — Self-Hosted Movie Library, Subtitle Sync & MKV Packaging Studio

MovieInfo is a self-hosted **ASP.NET Core + Blazor Server** (.NET 11) web application backed by **SQLite** for managing a personal movie library, detecting and fetching missing subtitles and TMDB posters, previewing and auto-syncing subtitle timing right in the browser, and muxing everything into a single clean `.mkv` file **without re-encoding**.

## Features

- **Page 1 — Settings (`/settings`):**
  - Persisted in SQLite (no config file editing or container restarts required).
  - Multiple root media folders with recursive scanning enabled by default, **"Test Path"** (checks folder existence, read+write permissions, and video count), ignore folder rules (`Sample`, `Extras`, `Featurettes`, `@eaDir`, `#recycle`), and minimum file size threshold.
  - **TMDB (v3 Read Access Token)** integration with enable toggle & Test Connection.
  - **Subtitle Providers** (`OpenSubtitles.com`, `SubDL`, `SubSource.net`) with enable toggles, priority ordering (Up/Down), credentials, and Test Connection with quota display.
  - **Required Subtitle Languages** (pre-seeded with `en`, `fr`, `ar`), default muxing subtitle track, and automatic legacy encoding conversion (e.g. `Windows-1256` -> `UTF-8`).
  - **Sync & MKV Preferences:** default sync engine (`alass`, `ffsubsync`, or `Auto`), safe temp `.mkv.tmp` verification, backup retention, and loose `.srt` cleanup.
- **Page 2 — Movies Dashboard (`/`):**
  - Summary strip (Total, Complete, Missing Subtitles, Missing Posters, Needs Muxing).
  - Real-time background recursive scanning with live progress updates via SignalR + `System.Threading.Channels`.
  - Responsive **2:3 poster cards** showing embedded covers first, cached TMDB posters second, or a clean placeholder, with status badges (`Embedded`, `TMDB Ready`, `No Poster`), audio pills, and dynamic required subtitle pills.
- **Page 3 — Movie Inspection, Sync Preview & MKV Compile (`/movies/{id}`):**
  - Video/audio/subtitle track breakdown (including companion `.srt` files in the same folder or `Subs/` subfolder).
  - Missing subtitle gap check, **"Fetch Missing"** (file hash first, then IMDb ID + language), and per-language **Search / Swap** modal.
  - TMDB **"Search / Change Poster"** modal for manual poster override.
  - **In-Browser HTML5 Video + WebVTT Preview** with quick dialogue scene jumps, one-click **"Fix Sync"** (`alass` / `ffsubsync`), and manual millisecond offset nudging.
  - **Zero Re-Encoding MKV Compilation** via `mkvmerge` (stream copy, ISO-639-2 language tags, default flags, `cover.jpg` attachment, `.mkv.tmp` verification via `mkvmerge --identify` & `ffprobe` before safe atomic replacement).

## Quick Start with Docker

- **Deploying on ZimaOS:** See [README-ZimaOS.md](README-ZimaOS.md) for ready-to-import ZimaOS Docker Compose YAML using `abuouday/movieinfograbber:latest`.

Or build locally with Docker Compose:

```bash
docker compose up -d --build
```

Then open **http://localhost:8080** in your browser.

Update `./movies:/movies` in `docker-compose.yml` to point to your local movie collection. The container comes preinstalled with `ffmpeg`, `ffprobe`, `mkvmerge` (MKVToolNix), `alass`, and `ffsubsync`.

## Local Development

Requires **.NET 11 SDK** (and `ffmpeg`, `ffprobe`, `mkvmerge`, `alass`, optionally `ffsubsync` in `PATH` or configured in Settings > Advanced CLI Paths):

```bash
dotnet restore
dotnet test
dotnet run --project src/MovieInfo.Web
```
