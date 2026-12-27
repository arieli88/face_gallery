"""Starts the server and opens it in its own window. A second launch just opens another window on the running copy."""
import argparse
import logging
import logging.handlers
import os
import secrets
import socket
import subprocess
import sys
import threading
import time
import urllib.request
import webbrowser

from . import DATA, MODELS

EDGE = [os.path.join(os.environ.get(v, ''), r'Microsoft\Edge\Application\msedge.exe') for v in ('ProgramFiles(x86)', 'ProgramFiles', 'LOCALAPPDATA')]
IDLE = 180  # seconds without a word from the window before the server quits (minimised windows check in about once a minute)


def _running(info):
    try:
        port, token = open(info, encoding='utf-8').read().split()
        with urllib.request.urlopen(f'http://127.0.0.1:{port}/api/alive', timeout=20):
            return int(port), token
    except Exception:
        return None


def _window(url, profile):
    edge = next((e for e in EDGE if os.path.exists(e)), None)
    if not edge:
        webbrowser.open(url)
        return None
    # Its own profile: the window gets its own process, which we can wait on, and leaves the person's browser alone.
    return subprocess.Popen([edge, f'--app={url}', f'--user-data-dir={profile}', '--no-first-run', '--no-default-browser-check',
                             '--disable-features=Translate', '--window-size=1320,860'])


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--port', type=int, default=0)
    ap.add_argument('--token')
    ap.add_argument('--no-window', action='store_true')
    a = ap.parse_args()

    os.makedirs(DATA, exist_ok=True)
    logging.basicConfig(handlers=[logging.handlers.RotatingFileHandler(os.path.join(DATA, 'log.txt'), maxBytes=1 << 20, backupCount=1, encoding='utf-8')],
                        level=logging.WARNING, format='%(asctime)s %(levelname)s %(message)s')
    logging.getLogger('werkzeug').setLevel(logging.WARNING)  # otherwise every request is written to the log
    info, profile = os.path.join(DATA, 'running.txt'), os.path.join(DATA, 'window')
    if not a.no_window and (r := _running(info)):
        _window(f'http://127.0.0.1:{r[0]}/?t={r[1]}', profile)
        return

    # The port listens, and the window opens, before the slow imports: the window's first request simply waits for them.
    sock = socket.socket()
    sock.bind(('127.0.0.1', a.port))
    sock.listen(128)
    port, token = sock.getsockname()[1], a.token or secrets.token_urlsafe(24)
    with open(info, 'w', encoding='utf-8') as fh:
        fh.write(f'{port} {token}')
    url = f'http://127.0.0.1:{port}/?t={token}'
    print(url, flush=True)
    proc = None if a.no_window else _window(url, profile)
    try:
        _serve(a, sock, port, token, proc)
    except Exception:
        logging.exception('the program stopped')
        raise
    finally:
        try:
            if open(info, encoding='utf-8').read().startswith(f'{port} '):
                os.remove(info)
        except OSError:
            pass


def _serve(a, sock, port, token, proc):
    from werkzeug.serving import make_server

    from .db import Db
    from .engine import FaceEngine
    from .server import App, create

    state = App(Db(os.path.join(DATA, 'gallery.db')), FaceEngine(MODELS, logging.warning), token, port, os.path.join(DATA, 'settings.json'))
    server = make_server('127.0.0.1', port, create(state), threaded=True, fd=sock.fileno())
    threading.Thread(target=server.serve_forever, daemon=True).start()
    started = time.monotonic()
    try:
        while True:
            time.sleep(1)
            busy = state.scan['running'] or state.export['running']
            if proc is not None and proc.poll() is not None and time.monotonic() - started > 5 and not busy:
                break  # window closed
            if not a.no_window and not busy and time.monotonic() - state.last_seen > IDLE:
                break  # no window has checked in for a while
    except KeyboardInterrupt:
        pass
    finally:
        state.stop()
        server.shutdown()


if __name__ == '__main__':
    sys.exit(main())
