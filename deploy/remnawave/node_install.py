#!/usr/bin/env python3
"""Private helper streamed over SSH by remna-add-node; never a public endpoint."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys


def run(args):
    p = subprocess.run(args, capture_output=True, text=True, env={**os.environ, "LC_ALL": "C"})
    if p.returncode:
        raise RuntimeError("Command failed: " + args[0])
    return p.stdout


def ports(text):
    result = set()
    for line in text.splitlines():
        fields = line.split()
        if len(fields) < 5:
            continue
        address = fields[3]
        if address.startswith(("127.", "[::1]:")):
            continue
        try:
            result.add(int(address.rsplit(":", 1)[1]))
        except ValueError:
            pass
    return result


def preflight(payload):
    if os.geteuid() != 0:
        raise RuntimeError("Run as root")
    os_release = dict(line.split("=", 1) for line in Path("/etc/os-release").read_text().splitlines() if "=" in line)
    distro = os_release.get("ID", "").strip('"')
    if distro != "ubuntu":
        raise RuntimeError("This installer supports Ubuntu only")
    if int(os_release["VERSION_ID"].strip('"').split(".")[0]) < 22:
        raise RuntimeError("Ubuntu 22.04 or newer is required")
    marker = Path("/opt/remnanode/.provision-owner")
    owned = marker.exists() and marker.read_text().strip() == payload["owner"]
    if Path("/opt/remnanode").exists() and not owned:
        raise RuntimeError("Existing /opt/remnanode is not managed by this installer")
    if not owned and shutil.which("docker"):
        if run(["docker", "ps", "-aq", "--filter", "name=^/remnanode$"]).strip():
            raise RuntimeError("Existing remnanode container; refusing to overwrite")
    listening = ports(run(["ss", "-H", "-lnt"]))
    udp = ports(run(["ss", "-H", "-lnu"])) - {68, 546}  # DHCP client sockets
    wanted = {payload["node_port"], *payload["ports"]}
    if not owned and wanted & listening:
        raise RuntimeError("Requested TCP ports already in use: " + str(sorted(wanted & listening)))
    active = shutil.which("ufw") and "Status: active" in run(["ufw", "status"])
    if not active and not owned and (listening - {payload["ssh_port"]} or udp):
        raise RuntimeError("Inactive UFW and existing public TCP/UDP services: configure their firewall first")
    if not owned and shutil.disk_usage("/").free < 2 * 1024**3:
        raise RuntimeError("At least 2 GiB free disk space required")
    return {"os": distro, "owned": owned, "ufw_active": bool(active), "ports": sorted(listening)}


def install(payload):
    state = preflight(payload)
    os.umask(0o077)
    # Never expose package command output or the Compose environment to stdout.
    with open("/var/log/remna-provision-install.log", "a") as log:
        def command(args):
            p = subprocess.run(args, stdout=log, stderr=log, env={**os.environ, "DEBIAN_FRONTEND": "noninteractive", "LC_ALL": "C"})
            if p.returncode:
                raise RuntimeError("Install command failed; see /var/log/remna-provision-install.log")
        packages = []
        if not shutil.which("docker"):
            packages += ["docker.io", "docker-compose-v2"]
        elif subprocess.run(["docker", "compose", "version"], capture_output=True).returncode:
            packages += ["docker-compose-v2"]
        if not shutil.which("ufw"):
            packages += ["ufw"]
        if packages:
            command(["apt-get", "update", "-qq"])
            command(["apt-get", "install", "-y", *packages])
        command(["systemctl", "enable", "--now", "docker"])
        command(["ufw", "allow", str(payload["ssh_port"]) + "/tcp"])
        for port in payload["ports"]:
            command(["ufw", "allow", str(port) + "/tcp"])
        # Insert before any broad pre-existing allow rule, including IPv6 rules.
        command(["ufw", "insert", "1", "deny", str(payload["node_port"]) + "/tcp"])
        command(["ufw", "insert", "1", "allow", "from", payload["panel_ip"], "to", "any", "port", str(payload["node_port"]), "proto", "tcp"])
        if not state["ufw_active"]:
            command(["ufw", "default", "deny", "incoming"])
            command(["ufw", "default", "allow", "outgoing"])
            command(["ufw", "--force", "enable"])
        directory = Path("/opt/remnanode")
        directory.mkdir(mode=0o700, exist_ok=True)
        (directory / ".provision-owner").write_text(payload["owner"])
        target = directory / "docker-compose.yml"
        temp = directory / "docker-compose.tmp"
        temp.write_text(json.dumps(payload["compose"], indent=2))
        temp.chmod(0o600)
        temp.replace(target)
        command(["docker", "compose", "-f", str(target), "up", "-d"])
    return {"installed": True}


def main():
    payload = json.load(sys.stdin)
    try:
        result = preflight(payload) if payload["action"] == "preflight" else install(payload)
        print(json.dumps(result))
    except Exception as exc:
        print(json.dumps({"error": str(exc)}))
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
