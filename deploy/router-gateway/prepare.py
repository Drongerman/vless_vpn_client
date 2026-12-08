"""Prepare a userspace WireGuard -> existing desktop SOCKS5 gateway.

No adapters, routes, system proxy, services, or firewall settings are changed.
Run under the desktop Windows account; generated secrets belong in ignored out/.
"""
import argparse
import base64
import hashlib
import ipaddress
import json
import os
from pathlib import Path
import subprocess

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey


def keypair():
    private = X25519PrivateKey.generate()
    encode = lambda data: base64.b64encode(data).decode('ascii')
    return {
        'private': encode(private.private_bytes(serialization.Encoding.Raw,
                          serialization.PrivateFormat.Raw, serialization.NoEncryption())),
        'public': encode(private.public_key().public_bytes(serialization.Encoding.Raw,
                        serialization.PublicFormat.Raw)),
    }


def server_config(keys, listen_ip, port, socks_port, lan_cidr=None, log_file=None):
    allowed = ['10.77.55.2/32']
    if lan_cidr:
        allowed.append(str(ipaddress.IPv4Network(lan_cidr)))
    endpoint = {
        'type': 'wireguard', 'tag': 'router-wg', 'system': False,
        'address': ['10.77.55.1/24'], 'private_key': keys['server']['private'],
        'listen_port': port, 'mtu': 1408, 'workers': 2,
        'inet4_bind_address': str(ipaddress.IPv4Address(listen_ip)),
        'peers': [{'public_key': keys['router']['public'],
                   'pre_shared_key': keys['preshared'], 'allowed_ips': allowed}],
    }
    log = {'level': 'warn', 'timestamp': True}
    if log_file:
        log['output'] = str(log_file)
    return {
        'log': log,
        'endpoints': [endpoint],
        'outbounds': [{'type': 'socks', 'tag': 'desktop-vpn', 'server': '127.0.0.1',
                       'server_port': socks_port, 'version': '5'}],
        'dns': {'servers': [{'type': 'https', 'tag': 'dns-via-vpn', 'server': '1.1.1.1',
                             'path': '/dns-query', 'detour': 'desktop-vpn',
                             'tls': {'enabled': True, 'server_name': 'cloudflare-dns.com'}}],
                'final': 'dns-via-vpn', 'strategy': 'ipv4_only'},
        'route': {'rules': [{'ip_version': 6, 'action': 'reject'},
                             {'inbound': ['router-wg'], 'port': 53, 'action': 'hijack-dns'}],
                  'final': 'desktop-vpn'},
    }


def router_config(keys, listen_ip, port, diagnostic=False):
    # AX55 stock firmware does not accept desktop wg-quick hooks, MTU, or IPv6 here.
    # Probe by literal IP: DNS and the default Internet route stay untouched.
    dns = '' if diagnostic else '\nDNS = 10.77.55.1'
    allowed = '10.77.55.1/32, 1.1.1.1/32' if diagnostic else '0.0.0.0/0'
    return ('[Interface]\nPrivateKey = ' + keys['router']['private']
            + '\nAddress = 10.77.55.2/32' + dns + '\n\n[Peer]\nPublicKey = '
            + keys['server']['public'] + '\nPresharedKey = ' + keys['preshared']
            + '\nAllowedIPs = ' + allowed + '\nEndpoint = ' + listen_ip + ':' + str(port)
            + '\nPersistentKeepalive = 25\n')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--listen-ip', required=True)
    parser.add_argument('--router-ip', required=True)
    parser.add_argument('--lan-cidr', required=True)
    parser.add_argument('--port', type=int, default=51822)
    parser.add_argument('--socks-port', type=int, default=10808)
    parser.add_argument('--profile', choices=['diagnostic', 'internet'], default='diagnostic')
    parser.add_argument('--directory', type=Path, default=Path('out/router-gateway'))
    args = parser.parse_args()
    network = ipaddress.IPv4Network(args.lan_cidr)
    for address in [args.listen_ip, args.router_ip]:
        if ipaddress.IPv4Address(address) not in network:
            parser.error('PC and router must be in the given LAN')
    if not 1024 <= args.port <= 65535 or not 1 <= args.socks_port <= 65535:
        parser.error('Invalid port')
    directory = args.directory.resolve()
    directory.mkdir(parents=True, exist_ok=True)
    secrets = directory / 'keys.json'
    if secrets.exists():
        keys = json.loads(secrets.read_text(encoding='utf-8'))
    else:
        keys = {'server': keypair(), 'router': keypair(),
                'preshared': base64.b64encode(os.urandom(32)).decode('ascii')}
        with secrets.open('x', encoding='utf-8') as output:
            json.dump(keys, output)
    config = server_config(keys, args.listen_ip, args.port, args.socks_port,
                           args.lan_cidr, directory / 'gateway.log')
    candidate = directory / 'gateway.candidate.json'
    candidate.write_text(json.dumps(config, indent=2), encoding='utf-8')
    binary = directory / 'router-gateway.exe'
    result = subprocess.run([str(binary), 'check', '-c', str(candidate)],
                            capture_output=True, text=True, timeout=15)
    if result.returncode:
        raise RuntimeError('Gateway config rejected: ' + result.stderr[-1000:])
    candidate.replace(directory / 'gateway.json')
    profile_name = 'Archer-AX55-DIAGNOSTIC.conf' if args.profile == 'diagnostic' else 'Archer-AX55.conf'
    (directory / profile_name).write_text(
        router_config(keys, args.listen_ip, args.port, diagnostic=args.profile == 'diagnostic'), encoding='ascii')
    metadata = {'listen_ip': args.listen_ip, 'router_ip': args.router_ip,
                'lan_cidr': args.lan_cidr, 'port': args.port, 'socks_port': args.socks_port,
                'profile': args.profile, 'router_config_name': profile_name,
                'binary_sha256': hashlib.sha256(binary.read_bytes()).hexdigest()}
    (directory / 'gateway-settings.json').write_text(json.dumps(metadata, indent=2), encoding='utf-8')
    print(json.dumps({'prepared': True, 'config_valid': True, 'endpoint': args.listen_ip + ':' + str(args.port),
                      'profile': args.profile, 'router_config': str(directory / profile_name), 'started': False}))
