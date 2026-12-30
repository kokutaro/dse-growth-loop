"""Check local launch boundaries without running a server or accessing credentials."""
import contextlib
import importlib.util
import io
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

SCRIPTS = Path(__file__).resolve().parents[2] / "scripts"
sys.path.insert(0, str(SCRIPTS))
spec = importlib.util.spec_from_file_location("run_local", SCRIPTS / "run-local.py")
launcher = importlib.util.module_from_spec(spec)
spec.loader.exec_module(launcher)


class LocalLaunchTests(unittest.TestCase):
    def launch(self, *args, env=None, dotenv=""):
        output = io.StringIO()
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / ".env").write_text(dotenv, encoding="utf-8")
            with (patch.object(launcher, "ROOT", root), patch.dict(os.environ, env or {}, clear=True),
                  patch.object(sys, "argv", ["run-local.py", *args]), patch.object(os, "chdir"),
                  patch.object(launcher.subprocess, "run") as build, patch.object(os, "execvpe") as server,
                  patch.object(os, "umask") as mask, patch("tailnet_preview.serve") as serve,
                  contextlib.redirect_stdout(output)):
                launcher.main()
            if "--tailscale" in args:
                server.assert_not_called()
                mask.assert_called_once_with(0o077)
                serve.assert_called_once()
                argv, clean, settings, port = serve.call_args.args
                self.assertIn(f"http://127.0.0.1:{port}", argv)
                self.assertNotIn("OPENAI_API_KEY", clean)
                self.assertNotIn("TailnetPreview__Login", clean)
                return output.getvalue(), build.call_args_list, argv, settings
            serve.assert_not_called()
            server.assert_called_once()
            _, argv, settings = server.call_args.args
            return output.getvalue(), build.call_args_list, argv, settings

    def test_default_is_free_and_does_not_even_parse_dotenv(self):
        out, _, argv, settings = self.launch(env={"OPENAI_API_KEY": "dummy", "Ai__Mode": "Live"},
                                             dotenv="malformed line")
        self.assertIn("Mock", out)
        self.assertIn("http://127.0.0.1:5190", argv)
        self.assertNotIn("OPENAI_API_KEY", settings)
        self.assertEqual("Mock", settings["Ai__Mode"])
        self.assertEqual("false", settings["AiUsage__LiveOptIn"])
        self.assertTrue(settings["Data__LocalPath"].endswith("local-mock"))

    def test_engineer_roles_are_explicit_and_do_not_enable_live_inference(self):
        _, _, _, regular = self.launch(env={"Data__EngineeringDemo": "true"})
        self.assertNotIn("Data__EngineeringDemo", regular)
        for options in ([], ["--tailscale"]):
            _, _, _, settings = self.launch("--engineers", *options)
            self.assertEqual("true", settings["Data__EngineeringDemo"])
            self.assertEqual("Mock", settings["Ai__Mode"])
            self.assertNotIn("OPENAI_API_KEY", settings)

    def test_engineers_only_isolates_roles_data_and_ai_modes(self):
        for location, flags in [("local", []), ("tailnet", ["--tailscale"])]:
            for mode, extra in [("mock", []), ("openai", ["--openai"])]:
                with self.subTest(location=location, mode=mode):
                    _, _, _, settings = self.launch("--engineers-only", *flags, *extra,
                                                    env={"OPENAI_API_KEY": "dummy"})
                    self.assertTrue(settings["Data__LocalPath"].endswith(f"{location}-engineers-{mode}"))
                    self.assertEqual("true", settings["Data__EngineeringDemo"])
                    self.assertEqual("true", settings["Data__EngineeringOnly"])
                    self.assertEqual("false", settings["BusinessAnalysis__DemoFixtures"])
                    self.assertEqual(mode == "openai", "OPENAI_API_KEY" in settings)
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            self.launch("--engineers-only", "--engineers")

    def test_live_key_is_server_only_and_deployment_settings_are_not_inherited(self):
        key = "dummy-server-only"
        out, builds, argv, settings = self.launch(
            "--openai", "--port", "5191",
            env={"OPENAI_API_KEY": key, "VITE_OPENAI_API_KEY": key, "AZURE_CLIENT_SECRET": key,
                 "Kestrel__Endpoints__Http__Url": "http://*:9000", "ASPNETCORE_URLS": "http://*:9001",
                 "AiUsage__MaxAttempts": "3", "OTEL_EXPORTER_OTLP_ENDPOINT": "dummy"},
            dotenv="OPENAI_API_KEY=lower-priority\nData__Mode=Azure\nAuth__TenantId=other\n")
        self.assertIn("有料", out)
        self.assertIn("http://127.0.0.1:5191", argv)
        self.assertNotIn(key, str((out, builds, argv)))
        self.assertEqual(("npm", "--prefix", "web", "ci"), builds[0].args[0])
        self.assertEqual(key, settings["OPENAI_API_KEY"])
        self.assertEqual(1, list(settings.values()).count(key))
        for name in ("Auth__TenantId", "Kestrel__Endpoints__Http__Url", "ASPNETCORE_URLS",
                     "OTEL_EXPORTER_OTLP_ENDPOINT"):
            self.assertNotIn(name, settings)
        self.assertEqual("Demo", settings["Data__Mode"])
        self.assertTrue(settings["Data__LocalPath"].endswith("local-openai"))
        self.assertEqual("Live", settings["Ai__Mode"])
        self.assertEqual("gpt-6-luna", settings["OpenAI__ModelId"])
        self.assertEqual("0.10", settings["OpenAI__InputUsdPerMillion"])
        self.assertEqual("0.50", settings["OpenAI__OutputUsdPerMillion"])
        self.assertEqual("8000", settings["AiUsage__MaxOutputTokens"])
        self.assertEqual(settings["AiUsage__MaxOutputTokens"], settings["OpenAI__OutputLimit"])
        self.assertEqual("Disabled", settings["AiUsage__AccountingMode"])
        self.assertEqual("1", settings["AiUsage__MaxAttempts"])
        self.assertEqual("1", settings["AiUsage__MaxConcurrency"])

    def test_tailnet_keeps_separate_mock_and_live_data_and_server_only_key(self):
        env = {"OPENAI_API_KEY": "dummy-server-only", "TailnetPreview__Login": "other@example.invalid"}
        for live, name in [(False, "tailnet-mock"), (True, "tailnet-openai")]:
            with self.subTest(live=live):
                opts = ["--tailscale", "--port", "49172"]
                if live:
                    opts.append("--openai")
                out, builds, argv, settings = self.launch(*opts, env=env)
                self.assertIn("http://127.0.0.1:49172", argv)
                self.assertTrue(settings["Data__LocalPath"].endswith(name))
                self.assertNotIn("dummy-server-only", str((out, builds, argv)))
                self.assertEqual(live, "OPENAI_API_KEY" in settings)
                self.assertNotIn("TailnetPreview__Login", settings)

    def test_live_uses_quoted_dotenv_value(self):
        out, builds, argv, settings = self.launch("--openai", dotenv='OPENAI_API_KEY="dummy-from-file"')
        self.assertEqual("dummy-from-file", settings["OPENAI_API_KEY"])
        self.assertNotIn("dummy-from-file", str((out, builds, argv)))

    def test_invalid_key_port_or_abbreviated_opt_in_cannot_start(self):
        for args, value in [(("--openai",), ""), (("--openai",), "bad key"),
                            (("--open",), "dummy"), (("--port", "65536"), "dummy")]:
            err = io.StringIO()
            with self.subTest(args=args), contextlib.redirect_stderr(err), self.assertRaises(SystemExit):
                self.launch(*args, env={"OPENAI_API_KEY": value})
            if value:
                self.assertNotIn(value, err.getvalue())
