"""Verify the report's fixed read-only routes without a Tailscale or OpenAI connection."""
import http.client
import importlib.util
import os
from pathlib import Path
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch

SCRIPTS = Path(__file__).resolve().parents[2] / "scripts"
sys.path.insert(0, str(SCRIPTS))
spec = importlib.util.spec_from_file_location("engineering_preview", SCRIPTS / "preview-engineering.py")
preview = importlib.util.module_from_spec(spec)
spec.loader.exec_module(preview)


class EngineeringPreviewTests(unittest.TestCase):
    def test_start_passes_only_runtime_environment_to_the_private_server(self):
        with tempfile.TemporaryDirectory() as tmp, patch.object(preview, "FOLDER", Path(tmp)), \
                patch.dict(os.environ, {"OPENAI_API_KEY": "dummy"}), patch.object(sys, "argv", ["preview"]), \
                patch.object(preview, "serve") as serve:
            for name in preview.FILES:
                (Path(tmp) / name).touch()
            preview.main()
            command, env, settings, port = serve.call_args.args
            self.assertEqual("--serve-files", command[-1])
            self.assertEqual({}, settings)
            self.assertEqual(49173, port)
            self.assertEqual(9443, serve.call_args.kwargs["https_port"])
            self.assertNotIn("OPENAI_API_KEY", env)
            self.assertNotIn("dummy", command)

    def test_only_the_owner_can_read_the_six_assets_and_no_writes_are_served(self):
        host, login = "demo.example.ts.net", "owner@example.invalid"
        page = preview.handler(host, login)
        with tempfile.TemporaryDirectory() as tmp, patch.object(preview, "FOLDER", Path(tmp)), \
                preview.ThreadingHTTPServer(("127.0.0.1", 0), page) as server:
            for name in preview.FILES:
                (Path(tmp) / name).write_text("<script>0</script>" if name == "index.html" else name)
            (Path(tmp) / "records.json").write_text("private")
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()

            def fetch(path, user=login, method="GET", authority=host + ":9444"):
                conn = http.client.HTTPConnection(*server.server_address, timeout=3)
                try:
                    headers = {"Host": authority}
                    if user:
                        headers["Tailscale-User-Login"] = user
                    conn.request(method, path, headers=headers)
                    response = conn.getresponse()
                    return response.status, response.headers, response.read()
                finally:
                    conn.close()

            try:
                authority = host + ":9443"
                self.assertEqual(403, fetch("/")[0])
                for user in (None, "another@example.invalid"):
                    self.assertEqual(403, fetch("/", user, authority=authority)[0])
                for path in ["/records.json", "/.env", "/../records.json", "/api/config", "/%2e%2e/index.html"]:
                    self.assertEqual(404, fetch(path, authority=authority)[0])
                status, headers, content = fetch("/", authority=authority)
                self.assertEqual(200, status)
                self.assertIn("script-src 'sha256-", headers["Content-Security-Policy"])
                self.assertEqual(b"<script>0</script>", content)
                self.assertEqual(501, fetch("/", method="POST", authority=authority)[0])
                for name in preview.FILES[1:]:
                    status, headers, content = fetch("/" + name, method="HEAD", authority=authority)
                    self.assertEqual(200, status)
                    self.assertEqual("private, no-store", headers["Cache-Control"])
                    self.assertIn("attachment", headers["Content-Disposition"])
                    self.assertEqual(b"", content)
                    self.assertEqual(name.encode(), fetch("/" + name, authority=authority)[2])
            finally:
                server.shutdown()
                thread.join()
