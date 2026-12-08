#!/usr/bin/env bash
# Read-only checks for an existing VPN node or a new panel server.
set -u
export LC_ALL=C

section() { printf '\n--- %s ---\n' "$1"; }
run() {
  if command -v "$1" >/dev/null 2>&1; then
    "$@" 2>&1 || printf 'Command failed: %s\n' "$1"
  else
    printf 'Not installed: %s\n' "$1"
  fi
}

section 'System'
if [ -r /etc/os-release ]; then
  . /etc/os-release
  printf 'OS: %s\n' "${PRETTY_NAME:-unknown}"
fi
run uname -m
run nproc
run free -h
run df -h /
section 'Listening TCP/UDP sockets'
run ss -lntup
section 'Docker and Compose'
run docker --version
if command -v docker >/dev/null 2>&1; then run docker compose version; fi
section 'Firewall status (UFW only)'
run ufw status
printf '\nCheck provider firewall and routing separately. UFW inactive does not imply that ports are reachable.\n'
printf 'Review output for public IPs and internal details before sharing. Never share passwords, keys, tokens or subscription URLs.\n'
