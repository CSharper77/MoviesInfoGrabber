# Deploying MovieInfo on ZimaOS

This guide explains how to deploy the prebuilt Docker Hub image **`abuouday/movieinfograbber:latest`** on **ZimaOS**.

The image already includes `.NET 11`, `ffmpeg`, `ffprobe`, `mkvmerge` (MKVToolNix), `alass`, and `ffsubsync` — no manual CLI installation is needed inside ZimaOS.

---

## Option 1: Install via ZimaOS Custom Install (Docker Compose — Recommended)

1. Open your **ZimaOS Web UI**.
2. Open the **App Store** (or click the **+** button on the dashboard) and choose **Custom Install**.
3. Click **Import** (Docker Compose) and paste the YAML below:

```yaml
name: movieinfograbber

services:
  movieinfograbber:
    image: abuouday/movieinfograbber:latest
    container_name: movieinfograbber
    restart: unless-stopped
    ports:
      - target: 8080
        published: "8080"
        protocol: tcp
    environment:
      - ASPNETCORE_ENVIRONMENT=Production
      - TZ=UTC
      - MovieInfo__DataDirectory=/data
      - ConnectionStrings__DefaultConnection=Data Source=/data/movieinfo.db
    volumes:
      # Persistent SQLite database, DataProtection keys, and cached poster thumbnails
      - type: bind
        source: /DATA/AppData/movieinfograbber
        target: /data
        bind:
          create_host_path: true

      # Replace the source path below with your actual ZimaOS Movies folder
      # Examples: /DATA/Media/Movies  OR  /media/YourPoolName/Movies
      - type: bind
        source: /DATA/Media/Movies
        target: /movies
        bind:
          create_host_path: true
```

4. **Check your Movies path:** Update `/DATA/Media/Movies` to match where your movies are stored on ZimaOS (you can verify the exact path in the ZimaOS **Files** app — external/RAID pools usually live under `/media/<StorageName>/...`).
5. **Check port `8080`:** If another app on ZimaOS already uses port `8080`, change `published: "8080"` to another free port such as `published: "8088"`.
6. Click **Install**.

---

## Option 2: Manual Custom Install Form (Without YAML Import)

If you prefer filling out the ZimaOS **Custom Install** form manually:

| Field | Value |
| :--- | :--- |
| **Docker Image** | `abuouday/movieinfograbber:latest` |
| **Title** | `MovieInfo` |
| **Web UI Port** | `8080` (HTTP) |
| **Port Mapping** | Host: `8080` (or `8088`) → Container: `8080` (TCP) |
| **Volume 1 (App Data)** | Host: `/DATA/AppData/movieinfograbber` → Container: `/data` |
| **Volume 2 (Movies)** | Host: `/DATA/Media/Movies` *(or `/media/<Pool>/Movies`)* → Container: `/movies` |
| **Env: `TZ`** | Your timezone (e.g., `UTC`, `Europe/Paris`, `America/New_York`) |
| **Env: `MovieInfo__DataDirectory`** | `/data` |
| **Env: `ConnectionStrings__DefaultConnection`** | `Data Source=/data/movieinfo.db` |
| **Restart Policy** | `unless-stopped` |

> **Important:** Always bind `/data` to `/DATA/AppData/movieinfograbber` so your SQLite database and cached posters stay on your data storage and survive container updates.

---

## First-Time Configuration Inside MovieInfo

1. Open MovieInfo from the ZimaOS dashboard (or visit `http://<YOUR-ZIMAOS-IP>:8080`).
2. Go to **Settings**:
   - **1. Media Library Paths:** Add `/movies` (with **Recursive** enabled), click **Test Path** to confirm **Read + Write OK** and detected video count, then click **Add Path**.
   - **2. Third-Party APIs:** Enable **TMDB** (paste your v3 Read Access Token) and enable any subtitle providers (**OpenSubtitles.com**, **SubDL**, **SubSource.net**) you want, then click **Test Connection**.
   - **3. Required Subtitle Languages:** Customize your required languages (pre-seeded with `EN`, `FR`, `AR`) and default muxing track.
   - **4. Sync & MKV Build Preferences:** Leave the CLI paths at their defaults (`ffmpeg`, `ffprobe`, `mkvmerge`, `alass`, `ffsubsync`). Expand **Advanced: External CLI Binary Paths** and click **Check Tool Availability** — all 5 tools should show **Found**.
   - Click **Save All Settings**.
3. Switch to **Movies Dashboard** and click **Scan Library**. Movies will appear live on the dashboard as they are indexed.

---

## Updating to a New Version on ZimaOS

Whenever you publish a new build to Docker Hub using `publish-docker.bat`:

1. In ZimaOS, click the `...` menu on the **MovieInfo** app icon.
2. Select **Check for Updates** / **Update** (or open **Settings** → **Rebuild / Pull Latest**).
   - Alternatively, via ZimaOS SSH/Terminal:
     ```bash
     docker pull abuouday/movieinfograbber:latest
     docker restart movieinfograbber
     ```
     *(If using Compose via CLI: `docker compose pull && docker compose up -d`.)*
3. Your SQLite database, API keys, library paths, and cached posters in `/DATA/AppData/movieinfograbber` are preserved automatically.

---

## Troubleshooting

- **Write permission denied on `/movies`:** Ensure the `/movies` mount in ZimaOS is **not** set to Read-Only (`ro`), since MovieInfo needs write permissions to save downloaded `.srt` files and replace `.mkv` files safely via `.mkv.tmp`.
- **Multiple movie folders:** You can add extra volume mounts (e.g., `/media/Drive2/Movies` → `/movies2`) in ZimaOS container settings and add `/movies2` in MovieInfo **Settings → Media Library Paths**.
- **Port already in use:** Change the host port in ZimaOS from `8080` to `8088` (keep the container port as `8080`).
