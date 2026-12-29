#!/usr/bin/env python3
"""Read-only, owner-only Tailscale preview for the four fictional workbooks and recorded results."""
import argparse
import base64
import hashlib
import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import os
from pathlib import Path
import subprocess
import sys
from urllib.parse import unquote, urlsplit

from tailnet_preview import serve

FOLDER = Path(__file__).resolve().parents[1] / "outputs" / "01a2b5e1-3629-7441-ab42-4dfb1c76f47b"
FILES = ("index.html", "M01-mechanical.xlsx", "M02-mechanical.xlsx", "E01-electronics.xlsx",
         "E02-electronics.xlsx", "engineering-skills.zip")
TYPES = {".html": "text/html; charset=utf-8", ".zip": "application/zip",
         ".xlsx": "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"}
LOCAL_PORT = 49173
HTTPS_PORT = 9443


def handler(host: str, login: str):
    if not host or not login:
        raise ValueError("Tailscale の接続先と所有者が必要です。")

    class Page(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def do_HEAD(self):
            self.asset(False)

        def do_GET(self):
            self.asset(True)

        def asset(self, send_body: bool):
            identities = self.headers.get_all("Tailscale-User-Login", [])
            if (self.headers.get_all("Host", []) != [f"{host}:{HTTPS_PORT}"] or len(identities) != 1
                    or not hmac.compare_digest(unquote(identities[0]).casefold().encode(), login.casefold().encode())):
                self.send_error(403)
                return
            route = urlsplit(self.path).path
            name = "index.html" if route == "/" else route.removeprefix("/")
            if name not in FILES or FOLDER.is_symlink():
                self.send_error(404)
                return
            path = FOLDER / name
            if path.is_symlink() or not path.is_file():
                self.send_error(404)
                return
            content = path.read_bytes()
            self.send_response(200)
            self.send_header("Content-Type", TYPES[path.suffix])
            if name == "index.html":
                script = content.partition(b"<script>")[2].partition(b"</script>")[0]
                digest = base64.b64encode(hashlib.sha256(script).digest()).decode()
                self.send_header("Content-Security-Policy",
                                 f"default-src 'none'; style-src 'unsafe-inline'; script-src 'sha256-{digest}'; "
                                 "img-src data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'")
            else:
                self.send_header("Content-Disposition", f'attachment; filename="{name}"')
            self.send_header("Cache-Control", "private, no-store")
            self.send_header("Referrer-Policy", "no-referrer")
            self.send_header("X-Content-Type-Options", "nosniff")
            self.send_header("X-Robots-Tag", "noindex, nofollow")
            self.send_header("Content-Length", str(len(content)))
            self.end_headers()
            if send_body:
                self.wfile.write(content)

    return Page


def main():
    parser = argparse.ArgumentParser(description="架空の4人のExcelと記録済みの照合結果を、本人のTailscale端末で閲覧")
    parser.add_argument("--serve-files", action="store_true", help=argparse.SUPPRESS)
    args = parser.parse_args()
    if any(not (FOLDER / name).is_file() or (FOLDER / name).is_symlink() for name in FILES) or FOLDER.is_symlink():
        parser.error("閲覧ページと4冊のExcel、ZIPを確認してください。")
    try:
        if args.serve_files:
            page = handler(os.getenv("TailnetPreview__Host", ""), os.getenv("TailnetPreview__Login", ""))
            with ThreadingHTTPServer(("127.0.0.1", LOCAL_PORT), page) as server:
                server.serve_forever()
        else:
            clean = {k: os.environ[k] for k in ("PATH", "HOME", "TMPDIR") if k in os.environ}
            serve([sys.executable, "-Es", str(Path(__file__).resolve()), "--serve-files"],
                  clean, {}, LOCAL_PORT, https_port=HTTPS_PORT)
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
