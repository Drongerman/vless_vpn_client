"""Read-only capture when this PC next joins its home Wi-Fi.

Does not reconnect networks, flush caches, change DNS/proxy/routes, or stop VPNs.
Exits after one capture or ten minutes. Output has no VPN keys or Wi-Fi passwords.
"""
import json
from pathlib import Path
import subprocess
import time

ROOT = Path(__file__).resolve().parents[2]
OUTPUT = ROOT / 'out/router-gateway/home-network-diagnostic.json'
NO_WINDOW = subprocess.CREATE_NO_WINDOW


def powershell(source, timeout=12):
    prefix = '[Console]::OutputEncoding=[Text.UTF8Encoding]::new($false); '
    p = subprocess.run(['powershell.exe', '-NoProfile', '-Command', prefix + source],
                       capture_output=True, encoding='utf-8-sig', errors='replace',
                       timeout=timeout, creationflags=NO_WINDOW)
    if p.returncode:
        return {'error': p.stderr[-700:]}
    return json.loads(p.stdout) if p.stdout.strip() else None


def save(data):
    temporary = OUTPUT.with_suffix('.tmp')
    temporary.write_text(json.dumps(data, ensure_ascii=False, indent=2), encoding='utf-8')
    temporary.replace(OUTPUT)


def command(args, timeout=7):
    try:
        p = subprocess.run(args, capture_output=True, text=True, errors='replace',
                           timeout=timeout, creationflags=NO_WINDOW)
        return {'exit': p.returncode, 'stdout': p.stdout[-1800:], 'stderr': p.stderr[-700:]}
    except subprocess.TimeoutExpired:
        return {'timeout': True}


def current_addresses():
    return powershell('@(Get-NetIPAddress -AddressFamily IPv4 | Select-Object InterfaceIndex,IPAddress) | ConvertTo-Json -Compress') or []


if __name__ == '__main__':
    data = {'status': 'waiting_for_home_wifi', 'read_only': True}
    save(data)
    deadline = time.monotonic() + 600
    while time.monotonic() < deadline:
        addresses = current_addresses()
        if isinstance(addresses, list) and any(x['IPAddress'].startswith('192.168.0.') for x in addresses):
            break
        time.sleep(2)
    else:
        data['status'] = 'timed_out_waiting'
        save(data)
        raise SystemExit(0)
    time.sleep(3)
    data['status'] = 'capturing'
    data['network'] = powershell(
        "$x=@{}; $x.ip=@(Get-NetIPConfiguration | Select-Object InterfaceAlias,"
        "@{n='IPv4';e={$_.IPv4Address.IPAddress}},@{n='Gateway';e={$_.IPv4DefaultGateway.NextHop}}); "
        "$x.dns=@(Get-DnsClientServerAddress -AddressFamily IPv4 | Where-Object {$_.ServerAddresses.Count -gt 0} "
        "| Select-Object InterfaceAlias,ServerAddresses); "
        "$x.routes=@(Get-NetRoute -AddressFamily IPv4 | Where-Object {$_.DestinationPrefix -notmatch '^(224\\.|255\\.)'} "
        "| Select-Object InterfaceAlias,DestinationPrefix,NextHop,RouteMetric); "
        "$x.proxy=Get-ItemProperty 'HKCU:\\Software\\Microsoft\\Windows\\CurrentVersion\\Internet Settings' "
        "| Select-Object ProxyEnable,ProxyServer,ProxyOverride; "
        "$x.gatewayRunning=($null -ne (Get-Process router-gateway -ErrorAction SilentlyContinue)); "
        "$x | ConvertTo-Json -Depth 5 -Compress")
    save(data)
    data['checks'] = {}
    checks = {
        'router_without_proxy': ['curl.exe', '--noproxy', '*', '--connect-timeout', '2', '--max-time', '4',
                                 '-sS', '-o', 'NUL', '-w', '%{http_code} %{remote_ip}', 'http://192.168.0.1/'],
        'internet_ip_without_dns_or_proxy': ['curl.exe', '--noproxy', '*', '--connect-timeout', '2', '--max-time', '4',
                                             '-sS', '-o', 'NUL', '-w', '%{http_code} %{remote_ip}',
                                             'https://1.1.1.1/cdn-cgi/trace'],
        'dns_system': ['nslookup.exe', '-timeout=1', '-retry=1', 'example.com'],
        'dns_router': ['nslookup.exe', '-timeout=1', '-retry=1', 'example.com', '192.168.0.1'],
        'dns_public': ['nslookup.exe', '-timeout=1', '-retry=1', 'example.com', '1.1.1.1'],
        'website_without_proxy': ['curl.exe', '--noproxy', '*', '--connect-timeout', '2', '--max-time', '4',
                                   '-sS', '-o', 'NUL', '-w', '%{http_code} %{remote_ip}', 'https://ya.ru/'],
        'website_through_desktop_vpn': ['curl.exe', '--noproxy', '', '--proxy', 'http://127.0.0.1:10809',
                                        '--connect-timeout', '2', '--max-time', '5', '-sS', '-o', 'NUL',
                                        '-w', '%{http_code} %{remote_ip}', 'https://api.ipify.org/'],
    }
    for name, args in checks.items():
        data['checks'][name] = command(args)
        save(data)
    data['addresses_at_end'] = current_addresses()
    data['status'] = 'complete'
    save(data)
