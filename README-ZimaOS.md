# Deploying MovieInfo on ZimaOS (with NVIDIA GPU Support)

This guide explains how to deploy the prebuilt Docker Hub image **`abuouday/movieinfograbber:latest`** on **ZimaOS**, including **NVIDIA GPU hardware acceleration (NVENC)** for smooth in-browser video preview transcoding.

The image already includes `.NET 11`, `ffmpeg` (with NVENC support), `ffprobe`, `mkvmerge` & `mkvextract` (MKVToolNix), `alass`, and `ffsubsync` — no manual CLI installation is needed inside ZimaOS.

---

## Option 1: Install via ZimaOS Custom Install (Docker Compose — Recommended)

1. Open your **ZimaOS Web UI**.
2. Open the **App Store** (or click the **+** button on the dashboard) and choose **Custom Install**.
3. Click **Import** (Docker Compose) and paste the YAML below:

### ZimaOS Docker Compose (NVIDIA GPU Enabled)

```yaml
name: movieinfograbber

services:
  movieinfograbber:
    image: abuouday/movieinfograbber:latest
    container_name: movieinfograbber
    restart: unless-stopped
    runtime: nvidia
    ports:
      - target: 8080
        published: "8080"
        protocol: tcp
    environment:
      - ASPNETCORE_ENVIRONMENT=Production
      - TZ=UTC
      - NVIDIA_VISIBLE_DEVICES=all
      - NVIDIA_DRIVER_CAPABILITIES=compute,video,utility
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

> **Important for NVIDIA on ZimaOS:**
> - Do **not** add `/dev/dri` under `devices:` when using an NVIDIA card — mixing `/dev/dri` (Intel/AMD VAAPI) with `runtime: nvidia` can cause driver errors.
> - If your ZimaOS machine does **not** have an NVIDIA GPU, simply remove the `runtime: nvidia` line (MovieInfo automatically falls back to CPU `libx264`).

4. **Check your Movies path:** Update `/DATA/Media/Movies` to match where your movies are stored on ZimaOS (you can check the exact path in the ZimaOS **Files** app — RAID/external pools usually live under `/media/<StorageName>/...`).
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
| **Runtime (NVIDIA GPU)** | `nvidia` *(enable NVIDIA GPU in ZimaOS container settings)* |
| **Env: `NVIDIA_VISIBLE_DEVICES`** | `all` |
| **Env: `NVIDIA_DRIVER_CAPABILITIES`** | `compute,video,utility` |
| **Env: `TZ`** | Your timezone (e.g., `UTC`, `Europe/Paris`, `America/New_York`) |
| **Env: `MovieInfo__DataDirectory`** | `/data` |
| **Env: `ConnectionStrings__DefaultConnection`** | `Data Source=/data/movieinfo.db` |
| **Restart Policy** | `unless-stopped` |

> **Important:** Always bind `/data` to `/DATA/AppData/movieinfograbber` so your SQLite database and cached posters stay on your data storage and survive container updates.

---

## First-Time Configuration Inside MovieInfo

1. Open MovieInfo from the ZimaOS dashboard (or visit `http://<YOUR-ZIMAOS-IP>:8080`).
2. Go to **Settings**:
   - **1. Media Library Paths:** Add `/movies` (with **Recursive** enabled), click **Test Path** to confirm **Read + Write OK** and detected video count, then click **Add Path**. Configure **Periodic Auto-Scan** and **Parallel Scanner Workers** (e.g., `4` for SSD, `2` for HDD).
   - **2. Third-Party APIs:** Enable **TMDB** (paste your v3 Read Access Token) and enable any subtitle providers (**OpenSubtitles.com**, **SubDL**, **SubSource.net**) you want, then click **Test Connection**.
   - **3. Required Subtitle Languages:** Customize your required languages (pre-seeded with `EN`, `FR`, `AR`) and default muxing track.
   - **4. Preview, Sync & MKV Build Preferences:**
     - Set **In-Browser Preview GPU Hardware Acceleration** to **Auto** (or **NVIDIA GPU (NVENC)**).
     - Leave the CLI paths at their defaults (`ffmpeg`, `ffprobe`, `mkvmerge`, `alass`, `ffsubsync`).
     - Expand **Advanced: External CLI Binary Paths** and click **Check Tool Availability** — all 5 CLI tools **and `NVIDIA NVENC`** should show **Found**.
   - Click **Save All Settings**.
3. Switch to **Movies Dashboard** and click **Scan Library**. Movies will appear live on the dashboard as they are indexed.

---

## Verifying NVIDIA GPU Acceleration on ZimaOS

1. **Check Container Startup Logs:**
   Open MovieInfo container logs in ZimaOS (or run `docker logs movieinfograbber` over SSH). You should see:
   ```text
   [GPU Check] NVIDIA NVENC (h264_nvenc): AVAILABLE | Intel/AMD VAAPI (h264_vaapi): UNAVAILABLE | Setting=Auto
   ```
2. **Check Live Transcode Logs:**
   Open any `.mkv` movie in MovieInfo and click Play or seek on the timeline. Container logs will show:
   ```text
   Starting ffmpeg preview stream for movie #1 (...) at 1200s using '/usr/bin/ffmpeg' [Accel=NvidiaNvenc]
   ```
3. **Check `nvidia-smi` on ZimaOS SSH:**
   While playing/seeking a movie preview in MovieInfo, run `nvidia-smi` on ZimaOS — you will see `ffmpeg` listed under **Processes** using the NVIDIA GPU encoder.

> **Note on what uses GPU vs CPU:**
> - **In-browser MKV/HEVC preview streaming** uses NVIDIA NVENC (`h264_nvenc`) + hardware decoding (`-hwaccel auto`).
> - **MKV compilation (`mkvmerge`)** performs lossless stream copy (zero re-encoding), so it runs at disk speed without needing GPU.
> - **Library scanning (`mkvmerge -J` / `mkvextract`)** reads only MKV headers and completes in milliseconds per file.

---

## Updating to a New Version on ZimaOS

Whenever you publish a new build to Docker Hub using `publish-docker.bat`:

1. In ZimaOS, click the `...` menu on the **MovieInfo** app icon and select **Check for Updates** / **Update** (or recreate after pulling latest).
   - Via ZimaOS SSH/Terminal:
     ```bash
     docker pull abuouday/movieinfograbber:latest
     docker restart movieinfograbber
     ```
2. Your SQLite database, API keys, library paths, and cached posters in `/DATA/AppData/movieinfograbber` are preserved automatically.

---

## Troubleshooting

- **NVIDIA NVENC shows `Missing` / `UNAVAILABLE`:**
  1. Run `nvidia-smi` over ZimaOS SSH to confirm the host ZimaOS driver detects your NVIDIA card.
  2. Confirm the container was deployed with `runtime: nvidia` (not `/dev/dri`) and both `NVIDIA_VISIBLE_DEVICES=all` and `NVIDIA_DRIVER_CAPABILITIES=compute,video,utility`.
  3. MovieInfo will still play previews seamlessly by falling back to CPU `libx264` automatically.
- **Write permission denied on `/movies`:** Ensure the `/movies` mount in ZimaOS is **not** set to Read-Only (`ro`), since MovieInfo needs write permissions to save downloaded `.srt` files and replace `.mkv` files safely via `.mkv.tmp`.
- **Multiple movie folders:** Add extra volume mounts (e.g., `/media/Drive2/Movies` → `/movies2`) in ZimaOS container settings and add `/movies2` in MovieInfo **Settings → Media Library Paths**.
- **Port already in use:** Change the host port in ZimaOS from `8080` to `8088` (keep container port `8080`).
