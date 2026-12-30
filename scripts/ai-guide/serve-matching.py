"""Read-only preview of the design and PDF. Bind only to the Mac's loopback."""
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import urlsplit

DOCS = Path(__file__).resolve().parents[2] / "docs" / "diagrams"
ROUTES = {
    "/": ("anonymous-matching.html", "text/html; charset=utf-8"),
    "/anonymous-matching.pdf": ("anonymous-matching.pdf", "application/pdf"),
}
POLICY = ("default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; "
          "img-src data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'")


class Guide(BaseHTTPRequestHandler):
    server_version = "Guide"
    sys_version = ""

    def log_message(self, *args):
        pass

    def do_HEAD(self):
        self.serve(False)

    def do_GET(self):
        self.serve(True)

    def serve(self, body):
        path = urlsplit(self.path).path
        if path not in ROUTES:
            self.send_error(404)
            return
        name, content_type = ROUTES[path]
        file = DOCS / name
        if file.is_symlink() or not file.is_file():
            self.send_error(404)
            return
        data = file.read_bytes()
        self.send_response(200)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        if content_type.startswith("text/html"):
            self.send_header("Content-Security-Policy", POLICY)
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("Cache-Control", "private, no-store")
        self.send_header("Referrer-Policy", "no-referrer")
        self.send_header("X-Robots-Tag", "noindex, nofollow")
        self.end_headers()
        if body:
            self.wfile.write(data)


if __name__ == "__main__":
    with ThreadingHTTPServer(("127.0.0.1", 49171), Guide) as httpd:
        httpd.serve_forever()
