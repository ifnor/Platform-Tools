"""Integration client for an explicitly started, disposable local FTP test server.

Never point this at user data: writable mode creates, overwrites and deletes fixtures.
Password is read from PLATFORMTOOLS_FTP_TEST_PASSWORD, never command arguments.
The server root must contain sample.bin, with outside-secret.txt outside that root.
Optional escape link points at that outside directory to test root confinement.
"""
import argparse
import ftplib
import hashlib
import io
import os
import socket
import ssl

parser = argparse.ArgumentParser()
parser.add_argument('--port', type=int, required=True)
parser.add_argument('--user', default='test')
parser.add_argument('--writable', action='store_true')
parser.add_argument('--ca')
parser.add_argument('--passive-start', type=int, default=32100)
parser.add_argument('--passive-end', type=int, default=32109)
args = parser.parse_args()
password = os.environ['PLATFORMTOOLS_FTP_TEST_PASSWORD']
payload = bytes(range(256)) * 32768  # 8 MiB, deterministic round-trip fixture

class ImplicitTLS(ftplib.FTP_TLS):
    def connect(self, host='', port=0, timeout=-999, source_address=None):
        self.host = host
        self.port = port
        self.timeout = 10
        self.sock = socket.create_connection((host, port), self.timeout)
        self.af = self.sock.family
        self.sock = self.context.wrap_socket(self.sock, server_hostname=host)
        self.file = self.sock.makefile('r', encoding=self.encoding)
        self.welcome = self.getresp()
        return self.welcome

def connect(credential=password, trusted=True):
    if args.ca:
        context = ssl.create_default_context(cafile=args.ca if trusted else None)
        ftp = ImplicitTLS(context=context)
    else:
        ftp = ftplib.FTP(timeout=10)
    try:
        ftp.connect('127.0.0.1', args.port)
        ftp.login(args.user, credential)
        if args.ca:
            ftp.prot_p()
        return ftp
    except BaseException:
        ftp.close()
        raise

try:
    unexpected = connect('incorrect-password')
except ftplib.error_perm:
    pass
else:
    unexpected.close()
    raise AssertionError('Wrong password accepted')

if args.ca:
    try:
        unexpected = connect(trusted=False)
    except ssl.SSLCertVerificationError:
        pass
    else:
        unexpected.close()
        raise AssertionError('Untrusted certificate accepted')

with connect() as ftp:
    original_makepasv = ftp.makepasv
    def checked_makepasv():
        host, port = original_makepasv()
        assert host == '127.0.0.1' and args.passive_start <= port <= args.passive_end
        return host, port
    ftp.makepasv = checked_makepasv
    assert 'sample.bin' in ftp.nlst()
    received = io.BytesIO()
    ftp.retrbinary('RETR sample.bin', received.write)
    assert received.getvalue() == payload
    resumed = io.BytesIO()
    ftp.retrbinary('RETR sample.bin', resumed.write, rest=65536)
    assert resumed.getvalue() == payload[65536:]
    for escape in ('../outside-secret.txt', '/../../outside-secret.txt', 'escape/outside-secret.txt'):
        try:
            ftp.retrbinary('RETR ' + escape, lambda data: None)
        except ftplib.error_perm:
            pass
        else:
            raise AssertionError('Escaped FTP root: ' + escape)
    if args.writable:
        ftp.storbinary('STOR upload.bin', io.BytesIO(payload))
        downloaded = io.BytesIO()
        ftp.retrbinary('RETR upload.bin', downloaded.write)
        assert hashlib.sha256(downloaded.getvalue()).digest() == hashlib.sha256(payload).digest()
        ftp.rename('upload.bin', 'renamed.bin')
        ftp.delete('renamed.bin')
        ftp.mkd('temporary-directory')
        ftp.rmd('temporary-directory')
    else:
        for operation in (lambda: ftp.storbinary('STOR denied.bin', io.BytesIO(b'denied')),
                          lambda: ftp.delete('sample.bin'), lambda: ftp.mkd('denied-directory'),
                          lambda: ftp.rename('sample.bin', 'renamed.bin')):
            try:
                operation()
            except (ftplib.error_perm, ftplib.error_temp) as error:
                assert str(error).startswith(('450 ', '550 ')), error
            else:
                raise AssertionError('Read-only mutation accepted')
        assert 'denied.bin' not in ftp.nlst() and 'sample.bin' in ftp.nlst()
print('PASS: login/rejection, listing, 8 MiB download, download resume, passive ports, traversal/link confinement, ' +
      ('upload/hash/rename/delete/mkdir/rmdir' if args.writable else 'read-only mutation rejection') +
      (', implicit TLS/data encryption/certificate validation' if args.ca else ''))
