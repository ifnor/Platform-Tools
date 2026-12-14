"""Linux headless process tests. Uses a local cloudflared stand-in; never publishes online."""
import hashlib
import json
import os
from pathlib import Path
import signal
import socket
import subprocess
import sys
import tempfile
import time
import zlib


def wait_for(predicate, process, message):
    deadline = time.monotonic() + 15
    while time.monotonic() < deadline:
        if predicate():
            return
        if process.poll() is not None:
            raise AssertionError(f'{message}: exited {process.returncode}')
        time.sleep(0.05)
    raise AssertionError(message)


def verify(executable):
    executable = str(Path(executable).resolve())
    with tempfile.TemporaryDirectory(prefix='platform-tools-cli-test-') as temp:
        root = Path(temp)
        data = root / 'data'
        (data / 'config').mkdir(parents=True)
        (data / 'config' / '.migration-complete').write_text('1')
        fake = root / 'cloudflared'
        fake.write_text('#!' + sys.executable + '\n' + '''
import os, pathlib, socket, sys, time
args = sys.argv[1:]
pathlib.Path(os.environ['CLI_TEST_CHILD_PID']).write_text(str(os.getpid()))
if args == ['--version']:
    print('cloudflared test fixture'); sys.exit(0)
if args[:2] == ['tunnel', 'login']:
    credentials = pathlib.Path(os.environ['USERPROFILE']) / '.cloudflared' / 'cert.pem'
    credentials.write_text('test certificate')
    print('https://dash.cloudflare.com/argotunnel?callback=test', flush=True)
    sys.exit(0)
if args[0] == 'access':
    host, port = args[args.index('--url') + 1].rsplit(':', 1)
    listener = socket.socket(); listener.bind((host, int(port))); listener.listen()
    print('https://team.cloudflareaccess.com/cdn-cgi/access/cli?token=test-secret', flush=True)
else:
    assert args[:2] == ['tunnel', '--no-autoupdate']
    print('https://smoke.trycloudflare.com', flush=True)
    print('Registered tunnel connection', flush=True)
while True: time.sleep(1)
''')
        fake.chmod(0o755)
        env = dict(os.environ, PLATFORMTOOLS_DATA_HOME=str(data), PLATFORMTOOLS_CLOUDFLARED=str(fake), CLI_TEST_CHILD_PID=str(root / 'child.pid'))
        env.pop('DISPLAY', None)
        env.pop('WAYLAND_DISPLAY', None)
        env.pop('CLOUDFLARE_API_TOKEN', None)
        def run(*args, expected=0):
            result = subprocess.run([executable, *args], env=env, capture_output=True, text=True, timeout=15)
            assert result.returncode == expected, (args, result.returncode, result.stderr)
            return result
        assert 'publish' in run('--help').stdout
        assert run('--version').stdout.strip()
        run('publish', '--url', 'ssh://localhost:22', expected=2)
        run('publish', '--url', '8080', '--protected', expected=2)
        run('doctor')
        run('login')
        assert (data / 'config' / '.cloudflared' / 'cert.pem').read_text() == 'test certificate'
        assert not list((data / 'config').glob('login-*'))

        def session(args, ready, action, expected):
            stdout_path, stderr_path = root / 'stdout', root / 'stderr'
            with stdout_path.open('w') as stdout, stderr_path.open('w') as stderr:
                process = subprocess.Popen([executable, *args], env=env, stdout=stdout, stderr=stderr)
                try:
                    wait_for(lambda: ready in stdout_path.read_text(), process, f'Not ready: {args}')
                    child = int((root / 'child.pid').read_text())
                    action(process, child)
                    assert process.wait(timeout=10) == expected, stderr_path.read_text()
                    assert not Path(f'/proc/{child}').exists(), 'Child process leaked'
                finally:
                    if process.poll() is None:
                        process.terminate()
                        try: process.wait(timeout=10)
                        except subprocess.TimeoutExpired:
                            process.kill(); process.wait()
            return stdout_path.read_text(), stderr_path.read_text()

        # Exercise the default path on fresh server accounts. Earlier tests
        # supplied PLATFORMTOOLS_DATA_HOME and missed a nonexistent ~/.local/share.
        explicit_env = env.copy()
        for mode in ('home', 'xdg', 'relative-xdg'):
            env = explicit_env.copy()
            env.pop('PLATFORMTOOLS_DATA_HOME', None)
            fresh_home = root / ('fresh-' + mode)
            fresh_home.mkdir()
            env['HOME'] = str(fresh_home)
            env.pop('XDG_DATA_HOME', None)
            parent = fresh_home / '.local' / 'share'
            if mode == 'xdg':
                parent = root / 'new-xdg-data'
                env['XDG_DATA_HOME'] = str(parent)
            elif mode == 'relative-xdg':
                env['XDG_DATA_HOME'] = 'relative-data-is-not-valid-xdg'
            assert not parent.exists()
            run('--help')
            run('--version')
            run('publish', '--url', 'http://localhost:8080', '--check')
            assert not parent.exists(), 'Read-only commands created runtime data'
            session(['publish', '--url', 'http://localhost:8080'], 'Share code:',
                    lambda process, child: process.send_signal(signal.SIGTERM), 0)
            assert (parent / 'platform-tools-cli' / 'config' / '.migration-complete').is_file()
        env = explicit_env
        print('Fresh Linux account: default HOME/XDG paths, relative XDG fallback, first publish and cleanup passed.')

        exported = root / 'web.ptlink'
        def stop_publisher(process, child):
            raw = exported.read_bytes()
            assert raw[:6] == b'PTLK\x02\x00'
            assert hashlib.sha256(raw[:-32]).digest() == raw[-32:]
            assert json.loads(zlib.decompress(raw[6:-32], -zlib.MAX_WBITS))['Protocol'] == 'https'
            process.send_signal(signal.SIGTERM)
        session(['publish', '--url', '8080', '--export', str(exported)], 'Share code:', stop_publisher, 0)
        assert json.loads(run('inspect', '--file', str(exported)).stdout)['Hostname'] == 'https://smoke.trycloudflare.com'
        assert run('connect', '--file', str(exported)).stdout.strip() == 'https://smoke.trycloudflare.com'

        with socket.socket() as listener:
            listener.bind(('127.0.0.1', 0)); port = listener.getsockname()[1]
        profile = root / 'ssh.ptlink'
        profile.write_text(json.dumps(dict(Version=1, Name='SSH test', Protocol='ssh', Hostname='ssh.example.com', SuggestedLocalPort=port, RequiresAccess=True)))
        args = ['connect', '--file', str(profile), '--user', 'alice']
        stdout, stderr = session(args, 'HostKeyAlias=', lambda process, child: process.send_signal(signal.SIGINT), 0)
        assert 'test-secret' not in stderr
        with socket.socket() as listener:
            listener.bind(('127.0.0.1', port))
        session(args, 'HostKeyAlias=', lambda process, child: os.kill(child, signal.SIGKILL), 1)
        def stop_after_auth_url(process, child):
            wait_for(lambda: 'test-secret' in (root / 'stderr').read_text(), process, 'Private Access URL was not displayed')
            process.send_signal(signal.SIGTERM)
        session(args + ['--show-auth-url'], 'HostKeyAlias=', stop_after_auth_url, 0)
        with socket.socket() as listener:
            listener.bind(('127.0.0.1', port)); listener.listen()
            run(*args, expected=1)
        print('Linux CLI smoke passed: help, validation, login, publish/export, inspect, web/SSH connect, signals, crash, port conflict, cleanup.')

        # Real cloudflared opens a local listener without contacting the protected
        # application until a business client connects. Do not probe that socket.
        bundled = Path(executable).parent / 'tools' / 'cloudflared'
        assert bundled.is_file(), 'Missing bundled cloudflared'
        env['PLATFORMTOOLS_CLOUDFLARED'] = str(bundled)
        real_data = root / 'real-data'
        (real_data / 'config').mkdir(parents=True)
        (real_data / 'config' / '.migration-complete').write_text('1')
        env['PLATFORMTOOLS_DATA_HOME'] = str(real_data)
        with (root / 'real-out').open('w') as stdout, (root / 'real-err').open('w') as stderr:
            process = subprocess.Popen([executable, *args], env=env, stdout=stdout, stderr=stderr)
            try:
                wait_for(lambda: 'HostKeyAlias=' in (root / 'real-out').read_text(), process, 'Real cloudflared not ready')
                children = {int(pid) for path in Path(f'/proc/{process.pid}/task').glob('*/children') for pid in path.read_text().split()}
                assert children, 'Real child process not found'
                assert any(Path(f'/proc/{child}/exe').resolve() == bundled.resolve() for child in children)
                process.send_signal(signal.SIGTERM)
                assert process.wait(timeout=10) == 0, (root / 'real-err').read_text()
                assert all(not Path(f'/proc/{child}').exists() for child in children), 'Real cloudflared leaked'
                with socket.socket() as listener:
                    listener.bind(('127.0.0.1', port))
            finally:
                if process.poll() is None:
                    process.terminate()
                    try: process.wait(timeout=10)
                    except subprocess.TimeoutExpired:
                        process.kill(); process.wait()
        print('Real cloudflared: Linux /proc listener ownership, SIGTERM cleanup and port release passed; no remote business connection attempted.')


if __name__ == '__main__':
    verify(sys.argv[1])
