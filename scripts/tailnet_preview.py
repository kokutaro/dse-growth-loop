"""Serve a loopback demo to the Mac owner's Tailscale devices for this session."""
import http.client
import json
from pathlib import Path
import re
import shutil
import signal
import socket
import subprocess
import time


def owner(status: dict) -> tuple[str, str]:
    device = status.get("Self") or {}
    profile = (status.get("User") or {}).get(str(device.get("UserID"))) or {}
    host = (device.get("DNSName") or "").rstrip(".").lower()
    login = profile.get("LoginName") or ""
    if (status.get("BackendState") != "Running" or not device.get("Online") or device.get("Tags")
            or not re.fullmatch(r"[a-z0-9-]+(?:\.[a-z0-9-]+)*\.ts\.net", host)
            or not re.fullmatch(r"[\x21-\x7e]+", login)):
        raise ValueError("Tailscale の利用者と端末名を確認できません。個人の端末で接続してください。")
    return host, login


def check_port(config: dict, https_port: int = 443) -> None:
    # Never replace an existing service or a public listener.
    suffix = f":{https_port}"
    if (str(https_port) in (config.get("TCP") or {}) or any(key.endswith(suffix) for key in (config.get("Web") or {}))
            or any(key.endswith(suffix) and on for key, on in (config.get("AllowFunnel") or {}).items())):
        raise ValueError(f"Tailscale の HTTPS {https_port} 番は使用中です。既存の設定は変更していません。")
    for session in (config.get("Foreground") or {}).values():
        check_port(session, https_port)


def wait_for_guard(server, host: str, port: int) -> None:
    # The preview must reject a direct request, even with the correct hostname.
    for _ in range(150):
        if server.poll() is not None:
            raise ValueError("アプリを起動できませんでした。")
        conn = http.client.HTTPConnection("127.0.0.1", port, timeout=2)
        try:
            conn.request("GET", "/health/live", headers={"Host": host})
            if conn.getresponse().status != 403 or server.poll() is not None:
                raise ValueError("アプリのアクセス制限を確認できませんでした。")
            return
        except (OSError, http.client.HTTPException):
            time.sleep(.2)
        finally:
            conn.close()
    raise ValueError("アプリの起動がタイムアウトしました。")


def stop(child) -> None:
    if child and child.poll() is None:
        child.terminate()
        try:
            child.wait(timeout=8)
        except subprocess.TimeoutExpired:
            child.kill()
            child.wait()


def serve(command: list[str], clean: dict[str, str], settings: dict[str, str], port: int,
          *, https_port: int | None = None) -> None:
    mac = Path("/Applications/Tailscale.app/Contents/MacOS/Tailscale")
    cli = str(mac) if mac.is_file() else shutil.which("tailscale")
    if not cli:
        raise ValueError("Tailscale が見つかりません。")
    cli_env = {**clean, "TAILSCALE_BE_CLI": "1"}

    def status(*args):
        return json.loads(subprocess.check_output([cli, *args, "--json"], env=cli_env, timeout=15)) or {}

    host, login = owner(status("status"))
    if https_port is None:
        https_port = 9444 if settings.get("Data__EngineeringOnly") == "true" else 443
    authority = host if https_port == 443 else f"{host}:{https_port}"
    check_port(status("serve", "status"), https_port)
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", port))

    def shutdown(*_):
        raise SystemExit(0)

    signal.signal(signal.SIGTERM, shutdown)
    server = tunnel = None
    try:
        server = subprocess.Popen(command, env={
            **clean, **settings, "AllowedHosts": host,
            "TailnetPreview__Host": host, "TailnetPreview__Login": login,
        })
        wait_for_guard(server, authority, port)
        check_port(status("serve", "status"), https_port)
        # Foreground Serve automatically removes only this route when stopped.
        tunnel = subprocess.Popen([cli, "serve", f"--https={https_port}", f"http://127.0.0.1:{port}"],
                                  env=cli_env, stdin=subprocess.DEVNULL)
        while server.poll() is None and tunnel.poll() is None:
            time.sleep(.5)
        raise ValueError("アプリまたは Tailscale Serve が停止しました。")
    except KeyboardInterrupt:
        pass
    finally:
        stop(tunnel)
        stop(server)
