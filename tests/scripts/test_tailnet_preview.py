"""Check local Serve preflight without accessing an actual tailnet."""
from pathlib import Path
import sys
import unittest
from unittest.mock import Mock, patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "scripts"))
import tailnet_preview as preview


class TailnetPreviewTests(unittest.TestCase):
    def setUp(self):
        self.status = {
            "BackendState": "Running",
            "Self": {"Online": True, "DNSName": "Mac.Example.ts.net.", "UserID": 1},
            "User": {"1": {"LoginName": "owner@example.invalid"}, "2": {"LoginName": "other@example.invalid"}},
        }

    def test_owner_is_the_signed_in_user_on_an_untagged_device(self):
        self.assertEqual(("mac.example.ts.net", "owner@example.invalid"), preview.owner(self.status))
        for change in [{"Online": False}, {"Tags": ["tag:server"]}, {"UserID": 42},
                       {"DNSName": "example.invalid"}, {"DNSName": "host.ts.net:8443"}]:
            with self.subTest(change=change), self.assertRaises(ValueError):
                preview.owner({**self.status, "Self": {**self.status["Self"], **change}})
        for change in [{"BackendState": "Stopped"}, {"User": {}}, {"User": {"1": {"LoginName": "a\nb"}}}]:
            with self.subTest(change=change), self.assertRaises(ValueError):
                preview.owner({**self.status, **change})

    def test_existing_routes_are_preserved_including_foreground_serve(self):
        guide = {"TCP": {"8443": {"HTTPS": True}}, "Web": {"mac.example.ts.net:8443": {}}}
        preview.check_port({})
        preview.check_port({**guide, "AllowFunnel": None, "Foreground": {"session": guide}})
        for existing in [{"TCP": {"443": {}}}, {"Web": {"mac.example.ts.net:443": {}}},
                         {"AllowFunnel": {"mac.example.ts.net:443": True}}]:
            with self.subTest(existing=existing):
                with self.assertRaises(ValueError):
                    preview.check_port(existing)
                with self.assertRaises(ValueError):
                    preview.check_port({**guide, "Foreground": {"session": existing}})

    def test_engineer_preview_never_replaces_an_existing_listener(self):
        preview.check_port({"TCP": {"443": {}}, "Foreground": {"other": {"TCP": {"9443": {}}}}}, 9444)
        for existing in [{"TCP": {"9444": {}}}, {"Web": {"mac.example.ts.net:9444": {}}},
                         {"AllowFunnel": {"mac.example.ts.net:9444": True}}]:
            with self.subTest(existing=existing), self.assertRaises(ValueError):
                preview.check_port({"Foreground": {"other": existing}}, 9444)

    def test_server_must_deny_direct_requests_before_exposing_any_route(self):
        server = Mock()
        server.poll.return_value = None
        with patch.object(preview.http.client, "HTTPConnection") as connection:
            response = connection.return_value.getresponse.return_value
            response.status = 200
            with self.assertRaises(ValueError):
                preview.wait_for_guard(server, "mac.example.ts.net", 5190)
            response.status = 403
            preview.wait_for_guard(server, "mac.example.ts.net", 5190)
            connection.assert_called_with("127.0.0.1", 5190, timeout=2)
            connection.return_value.request.assert_called_with("GET", "/health/live", headers={"Host": "mac.example.ts.net"})
            self.assertEqual(2, connection.return_value.close.call_count)
