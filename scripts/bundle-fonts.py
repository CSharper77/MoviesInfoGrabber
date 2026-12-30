#!/usr/bin/env python3
"""Pre-bundle Scene Cutter Studio's English & Arabic Google Fonts (.ttf) for FFmpeg/libass."""

import os
import re
import urllib.request

TARGET_DIR = "/usr/share/fonts/truetype/movieinfo"
TTF_USER_AGENT = (
    "Mozilla/5.0 (Linux; U; Android 4.0.3; en-us; LG-L160L Build/IML74K) "
    "AppleWebKit/534.30 (KHTML, like Gecko) Version/4.0 Mobile Safari/534.30"
)

GOOGLE_FONTS = {
    "Cairo": "Cairo:wght@400;700",
    "Amiri": "Amiri:ital,wght@0,400;0,700;1,400;1,700",
    "Tajawal": "Tajawal:wght@400;700",
    "Almarai": "Almarai:wght@400;700",
    "Noto_Sans_Arabic": "Noto+Sans+Arabic:wght@400;700",
    "Readex_Pro": "Readex+Pro:wght@400;700",
    "Roboto": "Roboto:ital,wght@0,400;0,700;1,400;1,700",
    "Montserrat": "Montserrat:ital,wght@0,400;0,700;1,400;1,700",
    "Poppins": "Poppins:ital,wght@0,400;0,700;1,400;1,700",
    "Oswald": "Oswald:wght@400;700",
}


def main() -> None:
    os.makedirs(TARGET_DIR, exist_ok=True)
    url_pattern = re.compile(r"url\(\s*['\"]?(https://[^'\"\)\s]+\.(?:ttf|otf))['\"]?\s*\)")

    for slug, query in GOOGLE_FONTS.items():
        try:
            css_url = f"https://fonts.googleapis.com/css2?family={query}"
            req = urllib.request.Request(css_url, headers={"User-Agent": TTF_USER_AGENT})
            with urllib.request.urlopen(req, timeout=20) as resp:
                css = resp.read().decode("utf-8", errors="ignore")

            urls = list(dict.fromkeys(url_pattern.findall(css)))
            saved = 0
            for idx, font_url in enumerate(urls):
                ext = ".otf" if font_url.lower().endswith(".otf") else ".ttf"
                out_path = os.path.join(TARGET_DIR, f"{slug}_{idx}{ext}")
                font_req = urllib.request.Request(font_url, headers={"User-Agent": TTF_USER_AGENT})
                with urllib.request.urlopen(font_req, timeout=20) as f_resp:
                    data = f_resp.read()
                if len(data) > 1024:
                    with open(out_path, "wb") as fh:
                        fh.write(data)
                    saved += 1

            print(f"[fonts] Bundled {slug}: {saved} face(s)")
        except Exception as exc:
            print(f"[fonts] Warning: could not bundle {slug}: {exc}")


if __name__ == "__main__":
    main()
