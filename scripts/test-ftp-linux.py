"""Run actual CLI lifecycle and FTP operations on Linux using an installed dependency."""
import argparse
import os
from pathlib import Path
import queue
import socket
import subprocess
import sys
import tempfile
import threading

parser = argparse.ArgumentParser()
parser.add_argument('--cli', required=True)
parser.add_argument('--data-dir', required=True)
args = parser.parse_args()
if sys.platform != 'linux':
    raise SystemExit('Linux only: uses SIGTERM to verify graceful CLI shutdown.')

def free_port():
    with socket.socket() as sock:
        sock.bind(('127.0.0.1', 0))
        return sock.getsockname()[1]

with tempfile.TemporaryDirectory(prefix='platform-tools-ftp-') as temporary:
    test = Path(temporary)
    root = test / 'files'
    root.mkdir()
    (root / 'sample.bin').write_bytes(bytes(range(256)) * 32768)
    (test / 'outside-secret.txt').write_text('outside sentinel')
    (root / 'escape').symlink_to(test, target_is_directory=True)
    env = os.environ.copy()
    env['PLATFORMTOOLS_FTP_PASSWORD'] = 'Disposable-ftp-test-password'
    env['PLATFORMTOOLS_FTP_TEST_PASSWORD'] = env['PLATFORMTOOLS_FTP_PASSWORD']
    for writable in (False, True):
        control = free_port()
        passive = free_port()
        while passive == control:
            passive = free_port()
        command = [args.cli, 'ftp', '--action', 'start', '--root', str(root), '--user', 'test',
                   '--port', str(control), '--passive-ports', f'{passive}-{passive}', '--data-dir', args.data_dir]
        if writable:
            command.append('--writable')
        process = subprocess.Popen(command, env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        lines = queue.Queue()
        def read_output():
            for line in process.stdout:
                lines.put(line)
            lines.put(None)
        thread = threading.Thread(target=read_output, daemon=True)
        thread.start()
        try:
            line = lines.get(timeout=120)
            assert line and line.startswith('Local FTP ready:'), (line, process.stderr.read())
            client = [sys.executable, str(Path(__file__).with_name('test-ftp-client.py')), '--port', str(control),
                      '--passive-start', str(passive), '--passive-end', str(passive)]
            if writable:
                client.append('--writable')
            subprocess.run(client, env=env, check=True, timeout=60)
            # A second instance must fail without taking over/stopping the first instance.
            collision = subprocess.run(command, env=env, capture_output=True, text=True, timeout=90)
            assert collision.returncode != 0 and 'Local FTP ready:' not in collision.stdout
            assert process.poll() is None
        finally:
            process.terminate()
            try:
                code = process.wait(timeout=20)
            except subprocess.TimeoutExpired:
                process.kill()
                process.wait()
                raise AssertionError('CLI did not exit on SIGTERM')
        assert code == 0, (code, process.stderr.read())
        for port in (control, passive):
            with socket.socket() as sock:
                sock.settimeout(2)
                assert sock.connect_ex(('127.0.0.1', port)) != 0, f'Listener leaked: {port}'
        print(f'PASS: Linux CLI {"read/write" if writable else "read-only"}, port collision, SIGTERM and listener cleanup')
