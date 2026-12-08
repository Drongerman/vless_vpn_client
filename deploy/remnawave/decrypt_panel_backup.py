"""Verify/decrypt a panel backup using the Windows account that created it.

Default: verify only. --output writes a sensitive tar.gz without extracting it.
Requires Python and cryptography, and the original Windows user profile.
"""
import argparse
import base64
import ctypes
from ctypes import wintypes
import hashlib
import io
import json
import os
from pathlib import Path
import tarfile

from cryptography.hazmat.primitives.ciphers.aead import AESGCM


def decrypt(path):
    if os.name != 'nt':
        raise RuntimeError('DPAPI requires the original Windows user account')
    package = json.loads(path.read_text(encoding='utf-8'))
    if package.get('format') != 'aes-256-gcm+windows-dpapi-current-user/v1':
        raise ValueError('Unsupported backup format')

    class Blob(ctypes.Structure):
        _fields_ = [('size', wintypes.DWORD), ('data', ctypes.POINTER(ctypes.c_ubyte))]

    protected = base64.b64decode(package['protected_key'], validate=True)
    buffer = ctypes.create_string_buffer(protected)
    source = Blob(len(protected), ctypes.cast(buffer, ctypes.POINTER(ctypes.c_ubyte)))
    result = Blob()
    unprotect = ctypes.windll.crypt32.CryptUnprotectData
    unprotect.argtypes = [ctypes.POINTER(Blob), ctypes.c_void_p, ctypes.c_void_p,
                          ctypes.c_void_p, ctypes.c_void_p, wintypes.DWORD, ctypes.POINTER(Blob)]
    unprotect.restype = wintypes.BOOL
    if not unprotect(ctypes.byref(source), None, None, None, None, 1, ctypes.byref(result)):
        raise ctypes.WinError()
    try:
        key = ctypes.string_at(result.data, result.size)
    finally:
        free = ctypes.windll.kernel32.LocalFree
        free.argtypes = [ctypes.c_void_p]
        free.restype = ctypes.c_void_p
        free(result.data)
    archive = AESGCM(key).decrypt(
        base64.b64decode(package['nonce'], validate=True),
        base64.b64decode(package['ciphertext'], validate=True),
        base64.b64decode(package['aad'], validate=True))
    if hashlib.sha256(archive).hexdigest() != package['archive_sha256']:
        raise ValueError('Archive checksum mismatch')
    with tarfile.open(fileobj=io.BytesIO(archive), mode='r:gz') as tar:
        if not any(member.name.endswith('/database.dump') for member in tar):
            raise ValueError('PostgreSQL backup missing')
    return archive


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('backup', type=Path)
    parser.add_argument('--output', type=Path, help='Create a new unencrypted archive; never overwrite')
    args = parser.parse_args()
    archive = decrypt(args.backup)
    if args.output:
        with args.output.open('xb') as output:
            output.write(archive)
    print(json.dumps({'verified': True, 'archive_bytes': len(archive),
                      'plaintext_written': args.output is not None}))
