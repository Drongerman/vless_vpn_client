#!/usr/bin/env python3
"""Panel-local Ubuntu node provisioning. No public API or stored admin JWT."""
import argparse
import base64
import copy
import hashlib
import hmac
import ipaddress
import json
import os
from pathlib import Path
import re
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request

STATE = Path("/var/lib/remna-provision")
CONFIG = Path("/etc/remna-provision/settings.json")
HERE = Path(__file__).resolve().parent


def command(args, **kwargs):
    p = subprocess.run(args, capture_output=True, text=True, **kwargs)
    if p.returncode:
        raise RuntimeError("Command failed: " + args[0] + " (exit " + str(p.returncode) + ")")
    return p.stdout


def save(path, data):
    path.parent.mkdir(parents=True, exist_ok=True, mode=0o700)
    temp = path.with_suffix(".tmp")
    temp.write_text(json.dumps(data, indent=2), encoding="utf-8")
    temp.chmod(0o600)
    temp.replace(path)


def b64(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=")


class Panel:
    def __init__(self, settings):
        self.url = settings["api_url"]
        # Intentionally loopback only: root on the panel already owns these credentials.
        parsed = urllib.parse.urlsplit(self.url)
        if parsed.hostname != "127.0.0.1" or parsed.scheme != "http":
            raise RuntimeError("Panel API must use local loopback HTTP")
        db = json.loads(command(["docker", "inspect", "remnawave-db"]))[0]
        env = dict(x.split("=", 1) for x in db["Config"]["Env"] if "=" in x)
        self.admin = json.loads(command(["docker", "exec", "remnawave-db", "psql", "-U", env.get("POSTGRES_USER", "postgres"), "-d", env.get("POSTGRES_DB", "postgres"), "-At", "-c", "select row_to_json(a) from (select uuid,username,role from admin order by created_at limit 1) a"]))
        backend = json.loads(command(["docker", "inspect", "remnawave"]))[0]
        self.secret = dict(x.split("=", 1) for x in backend["Config"]["Env"] if "=" in x)["APP_SECRET"]

    def api(self, path, method="GET", data=None):
        now = int(time.time())
        part = b64(b'{"alg":"HS256","typ":"JWT"}') + b"." + b64(json.dumps({**self.admin, "iat": now, "exp": now + 300}).encode())
        jwt = (part + b"." + b64(hmac.new(self.secret.encode(), part, hashlib.sha256).digest())).decode()
        request = urllib.request.Request(self.url + path, method=method, data=json.dumps(data).encode() if data is not None else None, headers={"Authorization": "Bearer " + jwt, "Content-Type": "application/json", "X-Forwarded-Proto": "https", "X-Remnawave-Client-Type": "browser"})
        try:
            with urllib.request.urlopen(request, timeout=30) as response:
                body = response.read()
                return json.loads(body).get("response") if body else None
        except urllib.error.HTTPError as exc:
            raise RuntimeError("Panel API " + method + " " + path.split("?")[0] + ": HTTP " + str(exc.code)) from None


def validate_args(args, settings):
    ip = ipaddress.ip_address(args.ip)
    if ip.version != 4 or not ip.is_global or str(ip) == settings["panel_ip"]:
        raise ValueError("Use a public IPv4 different from the panel")
    if not re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9_-]{2,29}", args.name or ""):
        raise ValueError("--name: 3-30 Latin letters, digits, underscores or hyphens")
    if not re.fullmatch(r"[A-Z]{2}", args.country):
        raise ValueError("--country must be a two-letter code, e.g. PL")
    if not 1 <= args.ssh_port <= 65535 or not 1 <= args.port <= 65535:
        raise ValueError("Invalid port")
    all_ports = [args.ssh_port, args.port, 2222] + ([443] if args.tcp else [])
    if len(set(all_ports)) != len(all_ports):
        raise ValueError("SSH, XHTTP, TCP and management ports must differ")


def merge_inbounds(existing, added):
    return list(dict.fromkeys([x if isinstance(x, str) else x["uuid"] for x in existing] + added))


def make_profile(source, private, public, port, tcp):
    cfg = copy.deepcopy(source)
    selected = []
    for inbound in cfg["inbounds"]:
        stream = inbound.get("streamSettings", {})
        xhttp = stream.get("network") == "xhttp"
        if not xhttp and not (tcp and stream.get("network") in ("tcp", "raw")):
            continue
        inbound["tag"] = "AUTO-XHTTP" if xhttp else "AUTO-TCP"
        inbound["port"] = port if xhttp else 443
        inbound["settings"]["clients"] = []
        stream["realitySettings"]["privateKey"] = private
        stream["realitySettings"]["shortIds"] = [os.urandom(8).hex()]
        if xhttp:
            inbound["settings"].pop("flow", None)
            stream["xhttpSettings"] = {"path": "/connect-" + os.urandom(12).hex(), "mode": "auto"}
        selected.append(inbound)
    if len(selected) != (2 if tcp else 1) or not any(x["tag"] == "AUTO-XHTTP" for x in selected):
        raise RuntimeError("Template must contain one XHTTP and one TCP REALITY inbound")
    cfg["inbounds"] = selected
    return {"config": cfg, "public_key": public}


def ssh_options(args, interactive=False):
    return ["-p", str(args.ssh_port), "-o", "ConnectTimeout=12", "-o", "StrictHostKeyChecking=" + ("ask" if interactive else "yes"), "-o", "UserKnownHostsFile=" + str(STATE / "known_hosts"), "-o", "KexAlgorithms=curve25519-sha256", "-o", "IdentitiesOnly=yes", "-i", str(STATE / "id_ed25519")] + ([] if interactive else ["-o", "BatchMode=yes"])


def authorize(args):
    key = STATE / "id_ed25519"
    if not key.exists():
        command(["ssh-keygen", "-q", "-t", "ed25519", "-N", "", "-C", "remna-provision", "-f", str(key)])
    target = "root@" + args.ip
    result = subprocess.run(["ssh", *ssh_options(args), target, "true"], capture_output=True)
    if result.returncode == 0:
        return
    print("Подтверди SSH-отпечаток нового VPS и введи его root-пароль. Пароль не сохраняется.", flush=True)
    # ssh-copy-id prompts through /dev/tty, and refuses a changed host key.
    opts = ssh_options(args, interactive=True)
    opts = opts[:opts.index("-i")]  # ssh-copy-id has its own -i (public key)
    rc = subprocess.run(["ssh-copy-id", "-i", str(key) + ".pub", *opts, target]).returncode
    if rc:
        raise RuntimeError("SSH key installation failed; verify host fingerprint/access")
    command(["ssh", *ssh_options(args), target, "true"])


def remote(args, payload):
    source = (HERE / "node_install.py").read_text(encoding="utf-8")
    # Only code (no credentials) is in argv; the secret-bearing payload uses SSH stdin.
    encoded = base64.b64encode(source.encode()).decode()
    remote_command = "python3 -c \"import base64;exec(base64.b64decode('" + encoded + "'))\""
    p = subprocess.run(["ssh", *ssh_options(args), "root@" + args.ip, remote_command], input=json.dumps(payload), text=True, capture_output=True)
    try:
        result = json.loads(p.stdout)
    except ValueError:
        raise RuntimeError("Remote helper failed; verify SSH and python3 on the VPS") from None
    if p.returncode or result.get("error"):
        raise RuntimeError(result.get("error", "Remote helper failed"))
    return result


def validate_config(config, image, work):
    path = work / "validate.json"
    save(path, config)
    try:
        command(["docker", "run", "--rm", "--network", "none", "--entrypoint", "/usr/local/bin/rw-core", "-v", str(path) + ":/check.json:ro", image, "-test", "-config", "/check.json"])
    finally:
        path.unlink(missing_ok=True)


def test_connection(args, panel, saved, settings):
    user = panel.api("users/by-username/" + urllib.parse.quote(settings["test_user"], safe=""))
    if user["status"] != "ACTIVE":
        raise RuntimeError("Test user is not ACTIVE")
    config = {"log": {"loglevel": "warning"}, "inbounds": [], "outbounds": [], "routing": {"rules": []}}
    checks = []
    for inbound in saved["prepared"]["config"]["inbounds"]:
        stream = inbound["streamSettings"]
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        tag = "probe-" + str(len(checks))
        config["inbounds"].append({"tag": tag, "listen": "127.0.0.1", "port": port, "protocol": "socks", "settings": {"auth": "noauth", "udp": False}})
        reality = stream["realitySettings"]
        transport = {"network": stream["network"], "security": "reality", "realitySettings": {"serverName": reality["serverNames"][0], "fingerprint": "firefox", "publicKey": saved["prepared"]["public_key"], "shortId": reality["shortIds"][0]}}
        credentials = {"id": user["vlessUuid"], "encryption": "none"}
        if stream["network"] == "xhttp":
            transport["xhttpSettings"] = {**stream["xhttpSettings"], "extra": {"xmux": {"maxConnections": 1}}}
        else:
            credentials["flow"] = "xtls-rprx-vision"
        config["outbounds"].append({"tag": tag, "protocol": "vless", "settings": {"vnext": [{"address": args.ip, "port": inbound["port"], "users": [credentials]}]}, "streamSettings": transport})
        config["routing"]["rules"].append({"type": "field", "inboundTag": [tag], "outboundTag": tag})
        checks.append((port, stream["network"]))
    with tempfile.TemporaryDirectory(prefix="remna-probe-") as temp:
        path = Path(temp) / "config.json"
        save(path, config)
        name = Path(temp).name
        try:
            command(["docker", "run", "-d", "--name", name, "--network", "host", "--entrypoint", "/usr/local/bin/rw-core", "-v", str(path) + ":/probe.json:ro", settings["image"], "-config", "/probe.json"])
            time.sleep(1)
            for port, network in checks:
                curl = ["curl", "--noproxy", "", "--proxy", "socks5h://127.0.0.1:" + str(port), "--http1.1", "--connect-timeout", "8", "--max-time", "25", "-fsS"]
                last = None
                for attempt in range(3):
                    try:
                        if command(curl + ["https://api.ipify.org"]).strip() != args.ip:
                            raise RuntimeError("Unexpected egress IP")
                        count = command(curl + ["-o", "/dev/null", "-w", "%{size_download}", "https://speed.cloudflare.com/__down?bytes=1000000"])
                        if int(count) != 1000000:
                            raise RuntimeError("Download was incomplete")
                        last = None
                        break
                    except RuntimeError as exc:
                        last = exc
                        time.sleep(2)
                if last:
                    raise RuntimeError("End-to-end " + network + " test failed; host was not published") from None
                print("Проверка " + network + ": IP совпал, 1 МБ скачан.", flush=True)
        finally:
            subprocess.run(["docker", "rm", "-f", name], capture_output=True)


def verify_subscription(args, panel, settings):
    user = panel.api("users/by-username/" + urllib.parse.quote(settings["test_user"], safe=""))
    request = urllib.request.Request(settings["api_url"] + "sub/" + user["shortUuid"], headers={"User-Agent": "Happ/2.0.0"})
    try:
        with urllib.request.urlopen(request, timeout=25) as response:
            raw = response.read().decode("utf-8")
        if not raw.startswith("vless://"):
            raw = base64.b64decode(raw + "===").decode("utf-8")
        actual = set()
        for line in raw.splitlines():
            if not line.startswith("vless://"):
                continue
            uri = urllib.parse.urlsplit(line)
            if uri.hostname == args.ip:
                query = urllib.parse.parse_qs(uri.query)
                actual.add((uri.port, query.get("type", ["tcp"])[0]))
        expected = {(args.port, "xhttp")} | ({(443, "tcp")} if args.tcp else set())
        if actual != expected:
            raise ValueError("Missing or unexpected node profiles")
    except Exception:
        raise RuntimeError("Subscription validation failed; inspect the new Hosts in the panel") from None


def provision(args, settings, panel):
    validate_args(args, settings)
    work = STATE / "nodes" / args.ip
    work.mkdir(parents=True, exist_ok=True, mode=0o700)
    state_path = work / "state.json"
    saved = json.loads(state_path.read_text()) if state_path.exists() else {}
    spec = {k: getattr(args, k) for k in ["ip", "name", "country", "port", "tcp", "ssh_port"]}
    if saved and saved["spec"] != spec:
        raise RuntimeError("Parameters differ from the saved installation; use the original command")
    marker = "remna-provision:" + args.ip
    nodes = panel.api("nodes")
    node = next((n for n in nodes if n["address"] == args.ip), None)
    if node and node.get("note") != marker:
        raise RuntimeError("This address already belongs to a manually managed node")
    if any(n["name"] == args.name and n["address"] != args.ip for n in nodes):
        raise RuntimeError("Node name already exists; choose another --name")
    if not saved:
        saved = {"spec": spec, "created": int(time.time()), "stage": "prepared"}
        save(work / "before.json", {"nodes": nodes, "hosts": panel.api("hosts"), "groups": panel.api("internal-squads")})
        save(state_path, saved)
    authorize(args)
    payload = {"action": "preflight", "owner": marker, "ssh_port": args.ssh_port, "ports": [args.port] + ([443] if args.tcp else []), "node_port": 2222, "panel_ip": settings["panel_ip"]}
    print("Проверка нового сервера...", flush=True)
    remote(args, payload)
    if "prepared" not in saved:
        source = panel.api("config-profiles/" + settings["template_profile"])["config"]
        output = command(["docker", "run", "--rm", "--network", "none", "--entrypoint", "/usr/local/bin/rw-core", settings["image"], "x25519"])
        keys = dict(line.split(":", 1) for line in output.splitlines() if ":" in line)
        private = keys["PrivateKey"].strip()
        public = keys["Password (PublicKey)"].strip()
        saved["prepared"] = make_profile(source, private, public, args.port, args.tcp)
        validate_config(saved["prepared"]["config"], settings["image"], work)
        save(state_path, saved)
    payload["compose"] = {"services": {"remnanode": {"image": settings["image"], "container_name": "remnanode", "hostname": "remnanode", "restart": "always", "network_mode": "host", "environment": {"NODE_PORT": "2222", "SECRET_KEY": panel.api("keygen")["secretKey"]}, "logging": {"driver": "json-file", "options": {"max-size": "10m", "max-file": "3"}}}}}
    payload["action"] = "install"
    print("Установка Docker, firewall и Remnawave Node...", flush=True)
    remote(args, payload)
    profile_name = "AUTO-" + args.ip.replace(".", "-")
    profile = next((p for p in panel.api("config-profiles")["configProfiles"] if p["name"] == profile_name), None)
    if profile:
        profile = panel.api("config-profiles/" + profile["uuid"])
        if profile["config"] != saved["prepared"]["config"]:
            raise RuntimeError("Existing generated profile differs; refusing to overwrite")
    else:
        profile = panel.api("config-profiles", "POST", {"name": profile_name, "config": saved["prepared"]["config"]})
        profile = panel.api("config-profiles/" + profile["uuid"])
    saved["profile_uuid"] = profile["uuid"]
    save(state_path, saved)
    inbound_ids = [i["uuid"] for i in profile["inbounds"]]
    if node is None:
        node = panel.api("nodes", "POST", {"name": args.name, "address": args.ip, "port": 2222, "countryCode": args.country, "note": marker, "configProfile": {"activeConfigProfileUuid": profile["uuid"], "activeInbounds": inbound_ids}})
    if (node.get("configProfile") or {}).get("activeConfigProfileUuid") != profile["uuid"]:
        raise RuntimeError("Node profile changed outside installer; refusing to overwrite")
    saved["node_uuid"] = node["uuid"]
    save(state_path, saved)
    for group in panel.api("internal-squads")["internalSquads"]:
        wanted = merge_inbounds(group["inbounds"], inbound_ids)
        current = merge_inbounds(group["inbounds"], [])
        if wanted != current:
            panel.api("internal-squads", "PATCH", {"uuid": group["uuid"], "inbounds": wanted})
    print("Ожидание связи панели с нодой...", flush=True)
    for attempt in range(20):
        current = next(n for n in panel.api("nodes") if n["uuid"] == node["uuid"])
        if current["isConnected"]:
            break
        time.sleep(3)
    else:
        raise RuntimeError("Panel cannot reach node; check provider firewall TCP 2222 from panel IP")
    test_connection(args, panel, saved, settings)
    # Publish only after authenticating and downloading data through the actual node.
    hosts = panel.api("hosts")
    for inbound in profile["inbounds"]:
        source = next(i for i in saved["prepared"]["config"]["inbounds"] if i["tag"] == inbound["tag"])
        old = next((h for h in hosts if h["address"] == args.ip and h["port"] == source["port"]), None)
        if old:
            if old["inbound"]["configProfileInboundUuid"] != inbound["uuid"]:
                raise RuntimeError("Host collision; refusing to overwrite")
            continue
        xhttp = source["streamSettings"]["network"] == "xhttp"
        data = {"inbound": {"configProfileUuid": profile["uuid"], "configProfileInboundUuid": inbound["uuid"]}, "remark": args.country + " - " + args.name + (" - XHTTP" if xhttp else " - TCP"), "address": args.ip, "port": source["port"], "nodes": [node["uuid"]], "fingerprint": "firefox", "sni": source["streamSettings"]["realitySettings"]["serverNames"][0], "isDisabled": False, "isHidden": False, "internalSquads": {"mode": "EXCLUDE", "squads": []}}
        if xhttp:
            data["xhttpExtraParams"] = {"xmux": {"maxConnections": 1}}
        panel.api("hosts", "POST", data)
    verify_subscription(args, panel, settings)
    saved["stage"] = "complete"
    save(state_path, saved)
    print("Готово: " + args.name + " (" + args.ip + "). Обновите подписки. Доступность из РФ проверяется отдельно.")


def main():
    parser = argparse.ArgumentParser(description="Добавить Ubuntu VPS в Remnawave с сервера панели")
    parser.add_argument("ip", nargs="?")
    parser.add_argument("--name")
    parser.add_argument("--country", default="PL")
    parser.add_argument("--port", type=int, default=9443, help="XHTTP port (default 9443)")
    parser.add_argument("--ssh-port", type=int, default=22)
    parser.add_argument("--tcp", action="store_true", help="Also publish TCP+REALITY on 443")
    parser.add_argument("--check", action="store_true", help="Read-only panel/template/image compatibility check")
    args = parser.parse_args()
    if os.geteuid() != 0:
        parser.error("Run as root on the panel server")
    os.umask(0o077)
    try:
        settings = json.loads(CONFIG.read_text())
        panel = Panel(settings)
        if args.check:
            source = panel.api("config-profiles/" + settings["template_profile"])
            assert any(i.get("streamSettings", {}).get("network") == "xhttp" for i in source["config"]["inbounds"])
            command(["docker", "image", "inspect", settings["image"]])
            user = panel.api("users/by-username/" + settings["test_user"])
            assert user["status"] == "ACTIVE"
            for binary in ["ssh", "ssh-copy-id", "ssh-keygen", "curl"]:
                if not shutil.which(binary):
                    raise RuntimeError("Missing command: " + binary)
            print("OK: API, XHTTP template, pinned image, test user and SSH tools available. No changes made.")
            return 0
        if not args.ip:
            parser.error("Specify IPv4 and --name, or use --check")
        STATE.mkdir(mode=0o700, parents=True, exist_ok=True)
        import fcntl
        with (STATE / ".lock").open("w") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            provision(args, settings, panel)
        return 0
    except (Exception, KeyboardInterrupt) as exc:
        # Do not dump tracebacks, request payloads, credentials or secret URLs.
        message = str(exc) if isinstance(exc, (RuntimeError, ValueError)) else type(exc).__name__
        print("Ошибка: " + message, file=sys.stderr)
        print("Состояние сохранено в /var/lib/remna-provision/nodes/. После устранения причины повторите ту же команду.", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
