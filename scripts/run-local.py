#!/usr/bin/env python3
"""Serve the demo UI and API on loopback. Only --openai enables paid inference."""
import argparse
import os
import subprocess

from env_config import ROOT, load_env


def runtime_settings(live: bool, source: dict[str, str], *, tailnet: bool = False,
                     engineers: bool = False, engineers_only: bool = False) -> dict[str, str]:
    # Import only the requested key from .env. Never inherit Azure data, operators,
    # telemetry, AI modes or spending approvals from a deployment configuration.
    prefix = "tailnet" if tailnet else "local"
    if engineers_only:
        prefix += "-engineers"
    suffix = "openai" if live else "mock"
    settings = {
        "ASPNETCORE_ENVIRONMENT": "Development",
        "DOTNET_ENVIRONMENT": "Development",
        "AllowedHosts": "127.0.0.1;localhost",
        "Data__Mode": "Demo",
        "Data__LocalPath": str(ROOT / ".artifacts" / f"{prefix}-{suffix}"),
        "Ingestion__RunWorker": "true",
        "Profile__SecondaryWorkFragments": "true",
        "BusinessAnalysis__DemoFixtures": "false" if engineers_only else "true",
        "BusinessAnalysis__Enabled": "true" if live else "false",
        "Ai__Mode": "Live" if live else "Mock",
        "AiUsage__Stopped": "false",
        "AiUsage__LiveOptIn": "true" if live else "false",
        "AiUsage__AccountingMode": "Disabled",
        "AiUsage__MaxAttempts": "1",
        "AiUsage__MaxConcurrency": "1",
        "AiUsage__MaxInputTokens": "16000",
        # Luna's completion also contains reasoning tokens. The previous 4096
        # limit truncated a project even though the JSON itself was smaller.
        "AiUsage__MaxOutputTokens": "8000" if live else "4096",
        "AiUsage__TimeoutSeconds": "60",
    }
    if engineers or engineers_only:
        settings["Data__EngineeringDemo"] = "true"
    if engineers_only:
        settings["Data__EngineeringOnly"] = "true"
    if live:
        key = source.get("OPENAI_API_KEY", "")
        if not key or not all("!" <= c <= "~" for c in key):
            raise ValueError("OPENAI_API_KEY を環境変数または .env に設定してください。")
        settings.update({
            "OPENAI_API_KEY": key,
            "BusinessAnalysis__TimeoutSeconds": "75",
            "OpenAI__ModelId": "gpt-6-luna",
            "OpenAI__OutputLimit": settings["AiUsage__MaxOutputTokens"],
            "OpenAI__InputUsdPerMillion": "0.10",
            "OpenAI__OutputUsdPerMillion": "0.50",
        })
    return settings


def main() -> None:
    parser = argparse.ArgumentParser(description="ダミーデータで UI と API をローカル起動", allow_abbrev=False)
    parser.add_argument("--openai", action="store_true", help="OpenAI にデータを送信して実行（有料）")
    parser.add_argument("--tailscale", action="store_true", help="同じ Tailscale アカウントの端末から HTTPS で操作する")
    people = parser.add_mutually_exclusive_group()
    people.add_argument("--engineers", action="store_true", help="機械設計・電子技術の架空協力者4人を追加する")
    people.add_argument("--engineers-only", action="store_true", help="相談者と架空協力者4人だけで別の保存先を使う（Tailscale は HTTPS 9444 番）")
    parser.add_argument("--port", type=int, default=5190)
    args = parser.parse_args()
    if not 1 <= args.port <= 65535:
        parser.error("ポート番号が範囲外です。")
    try:
        settings = runtime_settings(args.openai, load_env(ROOT / ".env") if args.openai else {},
                                    tailnet=args.tailscale, engineers=args.engineers, engineers_only=args.engineers_only)
    except ValueError as error:
        parser.error(str(error))

    # Keep the key out of the build, browser, and command line. Serve Vite's static
    # build from Kestrel so Ctrl+C only needs to stop a single server.
    excluded = ("OPENAI_", "VITE_", "AI_", "ASPNETCORE_", "AZURE_", "APPLICATIONINSIGHTS_", "OTEL_")
    clean = {k: v for k, v in os.environ.items()
             if "__" not in k and not k.upper().startswith(excluded)}

    def build(*command: str) -> None:
        subprocess.run(command, cwd=ROOT, env=clean, check=True)

    if not (ROOT / "web/node_modules/.bin/vite").is_file():
        build("npm", "--prefix", "web", "ci")
    build("npm", "--prefix", "web", "run", "build")
    build("dotnet", "build", "src/Dse.Api", "-m:1", "-p:RestoreLockedMode=true")
    url = f"http://127.0.0.1:{args.port}"
    print("OpenAI API 使用中（有料）。ダミーデータ専用。" if args.openai else "Mock 使用中。外部 AI 呼び出しなし。")
    os.chdir(ROOT / "src/Dse.Api")
    command = ["dotnet", "bin/Debug/net10.0/Dse.Api.dll", "--urls", url, "--webroot", str(ROOT / "web/dist")]
    if args.tailscale:
        from tailnet_preview import serve
        os.umask(0o077)
        try:
            serve(command, clean, settings, args.port)
        except (ValueError, OSError, subprocess.TimeoutExpired) as error:
            parser.error(str(error))
        return
    print(f"検索を試す  {url}/validation.html\nワークスペース  {url}/", flush=True)
    os.execvpe("dotnet", command, {**clean, **settings})


if __name__ == "__main__":
    try:
        main()
    except subprocess.CalledProcessError as error:
        raise SystemExit(error.returncode) from None
