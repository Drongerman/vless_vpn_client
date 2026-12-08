"""Exercise a real userspace WireGuard client/server over loopback.

No OS interfaces/routes are installed. Tests use disposable peers and processes,
the existing desktop SOCKS5 proxy, and no Telegram/VPN account credentials.
"""
import base64
import json
import os
from pathlib import Path
import socket
import struct
import subprocess
import time
import urllib.request
import uuid

from prepare import keypair, server_config


ROOT = Path(__file__).resolve().parents[2]
DIRECTORY = ROOT / 'out/router-gateway'
BINARY = DIRECTORY / 'router-gateway.exe'


def free_port(kind):
    with socket.socket(socket.AF_INET, kind) as sock:
        sock.bind(('127.0.0.1', 0))
        return sock.getsockname()[1]


def read_exact(sock, size):
    result = bytearray()
    while len(result) < size:
        data = sock.recv(size - len(result))
        if not data:
            raise ConnectionError('Connection closed')
        result.extend(data)
    return bytes(result)


def dns_probe(proxy_port):
    with socket.create_connection(('127.0.0.1', proxy_port), timeout=12) as control:
        control.sendall(b'\x05\x01\x00')
        assert read_exact(control, 2) == b'\x05\x00'
        control.sendall(b'\x05\x03\x00\x01' + bytes(6))
        response = read_exact(control, 4)
        assert response[:2] == b'\x05\x00'
        assert response[3] == 1
        relay_host = socket.inet_ntoa(read_exact(control, 4))
        if relay_host == '0.0.0.0':
            relay_host = '127.0.0.1'
        relay_port = struct.unpack('!H', read_exact(control, 2))[0]
        transaction = os.urandom(2)
        question = b'\x07example\x03com\x00\x00\x01\x00\x01'
        query = transaction + b'\x01\x00\x00\x01' + bytes(6) + question
        packet = b'\x00\x00\x00\x01' + socket.inet_aton('10.77.55.1') + struct.pack('!H', 53) + query
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
            udp.settimeout(15)
            udp.sendto(packet, (relay_host, relay_port))
            data, _ = udp.recvfrom(65535)
        assert data[:3] == bytes(3)
        offset = 10 if data[3] == 1 else 22 if data[3] == 4 else 7 + data[4]
        reply = data[offset:]
        assert reply[:2] == transaction and (reply[3] & 15) == 0
        assert int.from_bytes(reply[6:8], 'big') > 0


def udp_probe(proxy_port):
    # A single NTP query tests real upstream SOCKS5 UDP (DNS is converted to DoH).
    # This never sets or adjusts the workstation clock.
    with socket.create_connection(('127.0.0.1', proxy_port), timeout=12) as control:
        control.sendall(b'\x05\x01\x00')
        assert read_exact(control, 2) == b'\x05\x00'
        control.sendall(b'\x05\x03\x00\x01' + bytes(6))
        header = read_exact(control, 4)
        assert header[:2] == b'\x05\x00' and header[3] == 1
        relay_host = socket.inet_ntoa(read_exact(control, 4))
        relay_host = '127.0.0.1' if relay_host == '0.0.0.0' else relay_host
        relay_port = struct.unpack('!H', read_exact(control, 2))[0]
        request = bytearray(48)
        request[0] = 0x23
        request[40:48] = os.urandom(8)
        packet = b'\x00\x00\x00\x01' + socket.inet_aton('162.159.200.1') + struct.pack('!H', 123) + request
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
            udp.settimeout(12)
            udp.sendto(packet, (relay_host, relay_port))
            response, _ = udp.recvfrom(1024)
        offset = 10 if response[3] == 1 else 22 if response[3] == 4 else 7 + response[4]
        reply = response[offset:]
        assert len(reply) >= 48 and reply[0] & 7 == 4
        assert reply[24:32] == request[40:48]


def snapshot():
    # PID + start time protect against an accidental restart/PID reuse.
    script = ("$x=@{}; $x.processes=@(Get-Process VlessVPN,xray -ErrorAction SilentlyContinue | "
              "Select-Object Id,@{n='Started';e={$_.StartTime.ToUniversalTime().Ticks}}); "
              "$x.proxy=Get-ItemProperty 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings' "
              "| Select-Object ProxyEnable,ProxyServer; "
              "$x.defaults=@(Get-NetRoute -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' "
              "| Select-Object InterfaceIndex,NextHop,RouteMetric); $x | ConvertTo-Json -Depth 5 -Compress")
    p = subprocess.run(['powershell.exe', '-NoProfile', '-Command', script],
                       capture_output=True, text=True, timeout=15, check=True)
    return json.loads(p.stdout)


if __name__ == '__main__':
    before = snapshot()
    work = DIRECTORY / ('test-' + uuid.uuid4().hex)
    work.mkdir()
    processes, logs = [], []

    def launch(name, config):
        path = work / (name + '.json')
        path.write_text(json.dumps(config), encoding='utf-8')
        result = subprocess.run([str(BINARY), 'check', '-c', str(path)],
                                capture_output=True, text=True, timeout=15)
        if result.returncode:
            raise RuntimeError('Test config rejected: ' + result.stderr[-700:])
        log = (work / (name + '.stderr.log')).open('wb')
        logs.append(log)
        proc = subprocess.Popen([str(BINARY), 'run', '-c', str(path)],
                                stdout=subprocess.DEVNULL, stderr=log,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        processes.append(proc)
        time.sleep(0.7)
        if proc.poll() is not None:
            raise RuntimeError(name + ' exited; inspect ' + str(work))
        return proc

    def start_pair(socks_port, suffix):
        keys = {'server': keypair(), 'router': keypair(),
                'preshared': base64.b64encode(os.urandom(32)).decode()}
        port, client_port = free_port(socket.SOCK_DGRAM), free_port(socket.SOCK_STREAM)
        launch('server-' + suffix, server_config(keys, '127.0.0.1', port, socks_port))
        client = {
            'log': {'level': 'warn'},
            'inbounds': [{'type': 'mixed', 'tag': 'test-proxy', 'listen': '127.0.0.1', 'listen_port': client_port}],
            'endpoints': [{'type': 'wireguard', 'tag': 'test-wg', 'system': False,
                           'address': ['10.77.55.2/32'], 'private_key': keys['router']['private'],
                           'inet4_bind_address': '127.0.0.1', 'workers': 2,
                           'peers': [{'address': '127.0.0.1', 'port': port,
                                      'public_key': keys['server']['public'],
                                      'pre_shared_key': keys['preshared'], 'allowed_ips': ['0.0.0.0/0']}]}],
            'dns': {'servers': [{'type': 'udp', 'tag': 'via-wg', 'server': '10.77.55.1', 'detour': 'test-wg'}],
                    'final': 'via-wg', 'strategy': 'ipv4_only'},
            'route': {'final': 'test-wg', 'default_domain_resolver': 'via-wg'},
        }
        launch('client-' + suffix, client)
        return client_port

    def fetch(port, url, timeout=25):
        opener = urllib.request.build_opener(urllib.request.ProxyHandler({'https': 'http://127.0.0.1:' + str(port)}))
        with opener.open(url, timeout=timeout) as response:
            return response.read(2 * 1024 * 1024)

    try:
        with socket.create_connection(('127.0.0.1', 10808), timeout=3):
            pass
        expected_ip = json.loads(fetch(10809, 'https://api.ipify.org?format=json'))['ip']
        proxy_port = start_pair(10808, 'working')
        dns_probe(proxy_port)
        print(json.dumps({'wireguard_dns_udp_via_doh': True}), flush=True)
        udp_probe(proxy_port)
        print(json.dumps({'wireguard_upstream_socks_udp': True}), flush=True)
        actual_ip = json.loads(fetch(proxy_port, 'https://api.ipify.org?format=json'))['ip']
        assert actual_ip == expected_ip
        print(json.dumps({'wireguard_tcp_tls': True, 'same_exit_as_desktop': True, 'exit_ip': actual_ip}), flush=True)
        started = time.monotonic()
        data = fetch(proxy_port, 'https://proof.ovh.net/files/1Mb.dat')
        assert len(data) == 1048576
        print(json.dumps({'download_bytes': len(data), 'seconds': round(time.monotonic() - started, 2)}), flush=True)
        bad_port = free_port(socket.SOCK_STREAM)
        bad_proxy = start_pair(bad_port, 'unavailable-upstream')
        try:
            fetch(bad_proxy, 'https://1.1.1.1/cdn-cgi/trace', timeout=5)
        except (OSError, TimeoutError):
            print(json.dumps({'unavailable_upstream_has_no_direct_fallback': True}), flush=True)
        else:
            raise AssertionError('Unexpected direct fallback')
    finally:
        for proc in processes:
            if proc.poll() is None:
                proc.terminate()
        for proc in processes:
            try:
                proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=5)
        for log in logs:
            log.close()
        after = snapshot()
        assert before == after, 'Desktop VPN/process/default-route/system-proxy state changed'
        print(json.dumps({'desktop_vpn_state_unchanged': True, 'test_processes_stopped': True}), flush=True)
