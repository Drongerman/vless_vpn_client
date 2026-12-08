"""Authenticate FakeTLS without logging in to Telegram or exposing proxy secrets.

Implements the ClientHello/ServerHello HMAC documented in mtg v2.3.0's
mtglib/internal/tls/fake/{client_side,server_side}.go. This tests the proxy
handshake only, not a Telegram account or message delivery.
"""
import concurrent.futures
import argparse
import hashlib
import hmac
import json
import os
from pathlib import Path
import socket
import ssl
import struct
import time
import urllib.parse


def read_exact(sock, size):
    result = bytearray()
    while len(result) < size:
        part = sock.recv(size - len(result))
        if not part:
            raise ConnectionError('Peer closed the connection')
        result.extend(part)
    return bytes(result)


def probe_telegram(sock, key, time_offset, dc=2):
    # One unauthenticated req_pq_multi -> resPQ exchange, as in mtg/dcprobe.
    # No account, auth key, messages or persistent Telegram session is created.
    from cryptography.hazmat.primitives.ciphers import Cipher, algorithms, modes
    frame = bytearray(os.urandom(64))
    frame[0] = 0x42
    frame[56:60] = b'\xdd' * 4
    # Negative IDs request the media counterpart of a Telegram DC.
    frame[60:62] = struct.pack('<h', dc)
    reverse = bytes(frame[8:56])[::-1]
    send = Cipher(algorithms.AES(hashlib.sha256(bytes(frame[8:40]) + key).digest()),
                  modes.CTR(bytes(frame[40:56]))).encryptor()
    receive = Cipher(algorithms.AES(hashlib.sha256(reverse[:32] + key).digest()),
                     modes.CTR(reverse[32:48])).decryptor()
    encrypted_header = send.update(bytes(frame))
    frame[56:64] = encrypted_header[56:64]
    nonce = os.urandom(16)
    body = struct.pack('<I', 0xbe7e8ef1) + nonce
    message_id = int((time.time() + time_offset) * (1 << 32)) & ~3
    message = struct.pack('<QQI', 0, message_id, len(body)) + body
    encrypted = bytes(frame) + send.update(struct.pack('<I', len(message)) + message)
    sock.sendall(b'\x14\x03\x03\x00\x01\x01'
                 + b'\x17\x03\x03' + struct.pack('>H', len(encrypted)) + encrypted)
    plain = bytearray()
    while True:
        header = read_exact(sock, 5)
        size = int.from_bytes(header[3:5], 'big')
        if not 0 < size <= 18432:
            raise ValueError('Invalid MTProto TLS record size')
        data = read_exact(sock, size)
        if header[0] != 0x17:
            continue
        plain.extend(receive.update(data))
        if len(plain) < 4:
            continue
        length = int.from_bytes(plain[:4], 'little')
        if not 40 <= length <= 256:
            raise ValueError('Invalid resPQ frame length')
        if len(plain) < length + 4:
            continue
        reply = plain[4:4 + length]
        if reply[20:24] != struct.pack('<I', 0x05162463) or reply[24:40] != nonce:
            raise ValueError('Telegram response did not echo the probe nonce')
        return True


def handshake(link, proxy_port=None, time_offset=0, rpc=False, dc=2):
    query = urllib.parse.parse_qs(urllib.parse.urlsplit(link).query)
    host, port = query['server'][0], int(query['port'][0])
    secret = bytes.fromhex(query['secret'][0])
    assert secret[0] == 0xee and len(secret) > 17
    key, domain = secret[1:17], secret[17:].decode('ascii')
    started = time.monotonic()
    result = {'server': host, 'route': 'vpn' if proxy_port else 'direct'}
    if rpc:
        result['dc'] = dc
    try:
        address = ('127.0.0.1', proxy_port) if proxy_port else (host, port)
        with socket.create_connection(address, timeout=7) as sock:
            sock.settimeout(8)
            if proxy_port:
                sock.sendall(f'CONNECT {host}:{port} HTTP/1.1\r\nHost: {host}:{port}\r\n\r\n'.encode())
                header = bytearray()
                while not header.endswith(b'\r\n\r\n'):
                    header.extend(read_exact(sock, 1))
                    if len(header) > 16384:
                        raise ValueError('Oversized CONNECT response')
                if b' 200 ' not in header.split(b'\r\n')[0]:
                    raise ConnectionError('HTTP proxy rejected CONNECT')
            incoming, outgoing = ssl.MemoryBIO(), ssl.MemoryBIO()
            context = ssl.create_default_context()
            context.minimum_version = ssl.TLSVersion.TLSv1_3
            client = context.wrap_bio(incoming, outgoing, server_side=False, server_hostname=domain)
            try:
                client.do_handshake()
            except ssl.SSLWantReadError:
                pass
            hello = bytearray(outgoing.read())
            assert hello[0] == 0x16 and hello[5] == 1
            hello[11:43] = bytes(32)
            digest = bytearray(hmac.digest(key, hello, hashlib.sha256))
            stamp = struct.pack('<I', int(time.time() + time_offset))
            for i, value in enumerate(stamp):
                digest[28 + i] ^= value
            hello[11:43] = digest
            sock.sendall(hello)
            response = bytearray()
            for expected in [0x16, 0x14, 0x17]:
                header = read_exact(sock, 5)
                if header[0] != expected:
                    raise ValueError('Unexpected TLS record')
                size = int.from_bytes(header[3:5], 'big')
                if not 0 < size <= 18432:
                    raise ValueError('Invalid TLS record size')
                response.extend(header + read_exact(sock, size))
            received = bytes(response[11:43])
            response[11:43] = bytes(32)
            expected = hmac.digest(key, bytes(digest) + response, hashlib.sha256)
            if not hmac.compare_digest(received, expected):
                raise ValueError('Server did not authenticate with the configured secret')
            result['authenticated'] = True
            if rpc:
                result['telegram_rpc'] = probe_telegram(sock, key, time_offset, dc)
    except Exception as exc:
        result.update(authenticated=False, error=type(exc).__name__ + ': ' + str(exc))
    result['seconds'] = round(time.monotonic() - started, 3)
    return result


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--time-offset', type=float, default=0,
                        help='Diagnostic timestamp correction; never changes system time')
    parser.add_argument('--rpc', action='store_true', help='Verify real Telegram resPQ without login')
    parser.add_argument('--dcs', type=int, nargs='+', default=[2],
                        help='DC IDs to probe; negative IDs select media (requires --rpc)')
    parser.add_argument('--server', help='Check only this server from the saved access links')
    parser.add_argument('--route', choices=['both', 'direct', 'vpn'], default='both')
    args = parser.parse_args()
    if any(dc == 0 or not -32768 <= dc <= 32767 for dc in args.dcs):
        parser.error('DC IDs must be nonzero signed 16-bit integers')
    if args.dcs != [2] and not args.rpc:
        parser.error('--dcs requires --rpc')
    root = Path(__file__).resolve().parents[2]
    links = (root / 'out/mtproxy-links.txt').read_text(encoding='utf-8').split()
    if args.server:
        links = [link for link in links if
                 urllib.parse.parse_qs(urllib.parse.urlsplit(link).query)['server'][0] == args.server]
        if not links:
            parser.error('Server not found in saved access links')
    ports = {'both': [None, 10809], 'direct': [None], 'vpn': [10809]}[args.route]
    jobs = [(link, port, args.time_offset, args.rpc, dc)
            for link in links for port in ports for dc in args.dcs]
    with concurrent.futures.ThreadPoolExecutor(max_workers=3) as pool:
        for result in pool.map(lambda args: handshake(*args), jobs):
            print(json.dumps(result), flush=True)
