"""Local web server behind the app window. Listens on 127.0.0.1 only and answers only the window that holds the token."""
import datetime as dt
import json
import logging
import os
import subprocess
import threading
import time

from flask import Flask, Response, abort, jsonify, redirect, request, send_file, send_from_directory

from . import Cancelled, exporter, imaging
from .places import city
from .scanner import Scanner, canonical

log = logging.getLogger('gallery')
WEB = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'web')
NATIVE = {'.jpg', '.jpeg', '.jfif', '.png', '.webp', '.gif', '.bmp', '.avif'}  # the window shows these as they are
dialog_lock = threading.Lock()
CHOICES = {'theme': ('light', 'dark', 'auto'), 'size': ('small', 'medium', 'large'), 'map': (True, False), 'hide_small': (True, False)}
DEFAULTS = {'theme': 'light', 'size': 'medium', 'map': True, 'hide_small': True, 'skip': []}
SYSTEM_FOLDERS = [canonical(p) for v in ('SystemRoot', 'ProgramFiles', 'ProgramFiles(x86)', 'ProgramData') if os.path.isdir(p := os.environ.get(v, ''))]


def _tk():
    import tkinter as tk
    root = tk.Tk()
    root.withdraw()
    root.attributes('-topmost', True)  # otherwise the dialog can open behind the app window
    return root


class App:
    def __init__(self, db, engine, token, port, settings_path):
        self.db, self.engine, self.token, self.port = db, engine, token, port
        self.settings_path, self.settings_lock = settings_path, threading.Lock()
        self.settings = self._load_settings()
        self.version = 0
        self.last_seen = time.monotonic()
        self.scan = dict(running=False, paused=False, phase='', done=0, total=0, percent=0, folders=0, eta=None, error=None, root=None, failed=0)
        self.export = dict(running=False, progress=0, result=None, error=None, skipped=0)
        self.scanner = None
        self.export_cancel = threading.Event()

    def _load_settings(self):
        try:
            with open(self.settings_path, encoding='utf-8') as fh:
                return json.load(fh)
        except (OSError, ValueError):
            return {'recent': []}

    def remember(self, root):
        recent = [root] + [r for r in self.settings.get('recent', []) if r.lower() != root.lower()]
        self.change_settings(recent=recent[:8])

    def change_settings(self, **changes):
        with self.settings_lock:
            new = {**self.settings, **changes}
            tmp = self.settings_path + '.tmp'
            with open(tmp, 'w', encoding='utf-8') as fh:
                json.dump(new, fh, ensure_ascii=False)
            os.replace(tmp, self.settings_path)
            self.settings = new

    def preferences(self):
        return {k: self.settings.get(k, v) for k, v in DEFAULTS.items()}

    def bump(self):
        self.version += 1

    # ---- scan ----

    def start_scan(self, root):
        self.scanner = s = Scanner(self.db, self.engine, self.scan, self.preferences()['skip'])
        s.on_update = self.bump
        self.scan.update(running=True, paused=False, phase='מתחיל', done=0, total=0, eta=None, error=None, root=root, failed=0)

        def run():
            try:
                s.run(root)
                self.scan['phase'] = 'הסריקה הסתיימה'
            except Cancelled:
                self.scan['phase'] = 'הסריקה נעצרה. מה שנסרק נשמר, והסריקה הבאה תמשיך מאותה נקודה.'
            except Exception as e:
                log.exception('scan failed')
                self.scan['error'] = f'הסריקה נכשלה: {e}'
            finally:
                self.scan.update(running=False, paused=False, eta=None, failed=self.db.count_failed(root))
                self.bump()
        threading.Thread(target=run, daemon=True, name='scan').start()

    def stop(self):
        if self.scanner:
            self.scanner.cancel.set()
            self.scanner.running.set()
        self.export_cancel.set()


def create(app_state):
    st = app_state
    app = Flask(__name__, static_folder=None)
    app.json.ensure_ascii = False
    hosts = {f'127.0.0.1:{st.port}', f'localhost:{st.port}'}

    @app.before_request
    def guard():
        # Another site open in a browser could otherwise call this server; the Host check also blocks DNS rebinding.
        if request.host not in hosts:
            abort(403)
        if request.path == '/api/alive':
            return None
        if request.path == '/' and request.args.get('t') == st.token:
            r = redirect('/')
            r.set_cookie('t', st.token, httponly=True, samesite='Strict')
            return r
        if request.cookies.get('t') != st.token:
            abort(403)
        st.last_seen = time.monotonic()

    @app.after_request
    def headers(r):
        r.headers['X-Content-Type-Options'] = 'nosniff'
        r.headers.setdefault('Cache-Control', 'no-store')
        r.headers['Content-Security-Policy'] = "default-src 'self'; img-src 'self' blob:; media-src 'self'; style-src 'self' 'unsafe-inline'; frame-src https://www.govmap.gov.il https://www.photopea.com"
        r.headers['Referrer-Policy'] = 'no-referrer'
        return r

    def body():
        return request.get_json(force=True, silent=True) or {}

    def ok(**kw):
        return jsonify(ok=True, **kw)

    def fail(message, code=400):
        return jsonify(ok=False, error=message), code

    @app.get('/')
    def index():
        # The theme is in the page from the start, so a dark window does not flash white.
        with open(os.path.join(WEB, 'index.html'), encoding='utf-8') as fh:
            return Response(fh.read().replace('<html ', f'<html data-theme="{st.preferences()["theme"]}" ', 1), mimetype='text/html')

    @app.get('/static/<path:name>')
    def static_file(name):
        return send_from_directory(WEB, name)

    @app.get('/api/alive')
    def alive():
        return 'ok'

    @app.get('/api/state')
    def state():
        return jsonify(engine=st.engine.display_name, recent=st.settings.get('recent', []), version=st.version,
                       settings=st.preferences(), system_folders=SYSTEM_FOLDERS)

    @app.post('/api/settings')
    def settings():
        b, new = body(), {}
        for key, allowed in CHOICES.items():
            if key in b:
                if b[key] not in allowed:
                    return fail('ערך לא מוכר')
                new[key] = b[key]
        if 'skip' in b:
            if not isinstance(b['skip'], list) or not all(isinstance(p, str) and os.path.isabs(p) for p in b['skip']):
                return fail('נתיב תיקייה לא תקין')
            new['skip'] = sorted({p.lower(): p for p in map(canonical, b['skip'])}.values(), key=str.lower)
        st.change_settings(**new)
        if 'skip' in new:
            st.bump()
        return ok(settings=st.preferences())

    @app.get('/api/status')
    def status():
        return jsonify(scan=st.scan, export=st.export, version=st.version)

    @app.get('/api/library')
    def library():
        root = canonical(request.args.get('root', ''))
        people = dict(faces=[[x[0], x[1], x[2], round(x[3], 4), round(x[4], 4), round(x[5], 4), round(x[6], 4), x[7]] for x in st.db.faces(root)],
                      persons=[list(p) for p in st.db.persons()], groups=st.db.groups())
        if request.args.get('people'):  # after naming or merging: the window already has the files, by far the larger part
            return jsonify(root=root, **people)
        version = st.version  # taken first: a change made while reading then triggers another load
        cut = len(root.rstrip('\\')) + 1
        # Only folders inside the root: someone who opens a skipped folder itself wants to see it.
        inside = root.rstrip('\\').lower() + '\\'
        hidden = tuple(s.lower() + '\\' for s in st.preferences()['skip'] if s.lower().startswith(inside) and s.lower() != inside)
        files = [[f[0], f[1][cut:], f[2], f[3], f[4], f[5], f[6], f[7], f[8], f[9], f[10], f[11], f[12] // 1_000_000]
                 + ([f[13], f[14], city(round(f[13], 3), round(f[14], 3))] if f[13] is not None else []) for f in st.db.files(root) if not (hidden and f[1].lower().startswith(hidden))]
        return jsonify(root=root, files=files, version=version, **people)

    @app.post('/api/pick-folder')
    def pick_folder():
        from tkinter import filedialog
        with dialog_lock:
            root = _tk()
            try:
                path = filedialog.askdirectory(parent=root, title='בחירת תיקייה', initialdir=body().get('start') or None)
            finally:
                root.destroy()
        return ok(path=os.path.normpath(path) if path else '')

    @app.post('/api/scan')
    def scan():
        if st.scan['running']:
            return fail('כבר מתבצעת סריקה', 409)
        raw = (body().get('root') or '').strip().strip('"')
        if not raw:
            return fail('יש לבחור תיקייה')
        root = canonical(raw)
        if not os.path.isdir(imaging.lp(root)):
            return fail('התיקייה לא נמצאה. בדקו את הנתיב.')
        st.remember(root)
        st.start_scan(root)
        return ok(root=root)

    @app.post('/api/pause')
    def pause():
        if st.scanner:
            st.scanner.running.clear()
            st.scan['paused'] = True
        return ok()

    @app.post('/api/resume')
    def resume():
        if st.scanner:
            st.scanner.running.set()
            st.scan['paused'] = False
        return ok()

    @app.post('/api/stop')
    def stop():
        if st.scanner:
            st.scanner.cancel.set()
            st.scanner.running.set()
        return ok()

    @app.post('/api/like')
    def like():
        b = body()
        st.db.set_liked([int(i) for i in b.get('ids', [])], bool(b.get('liked')))
        return ok()

    @app.post('/api/person/rename')
    def rename():
        b = body()
        pid, name = int(b['id']), (b.get('name') or '').strip()
        other = st.db.person_named(name) if name else None
        if other and other != pid:
            return ok(conflict=other)  # the window offers to merge instead
        st.db.rename(pid, name)
        return ok()

    @app.post('/api/person/merge')
    def merge():
        b = body()
        return ok(moved=st.db.merge(int(b['src']), int(b['dst'])))

    @app.post('/api/person/split')
    def split():
        st.db.split([int(i) for i in body().get('faces', [])])
        return ok()

    @app.post('/api/person/distinct')
    def distinct():
        b = body()
        st.db.set_distinct(int(b['a']), int(b['b']))
        return ok()

    @app.get('/api/people/look-alikes')
    def look_alikes():
        return jsonify(st.db.look_alikes(st.engine.name, st.engine.thresholds[0]))

    @app.post('/api/group/add')
    def group_add():
        name = ' '.join((body().get('name') or '').split())[:40]
        return ok(id=st.db.add_group(name)) if name else fail('כתבו שם לקבוצה')

    @app.post('/api/group/delete')
    def group_delete():
        st.db.delete_group(int(body()['id']))
        return ok()

    @app.post('/api/group/member')
    def group_member():
        b = body()
        st.db.set_group(int(b['person']), int(b['group']), bool(b.get('member')))
        return ok()

    @app.get('/api/person/<int:pid>/similar')
    def similar(pid):
        return jsonify(st.db.most_similar(pid))

    @app.post('/api/faces/reject')
    def reject():
        st.db.reject([int(i) for i in body().get('ids', [])])
        return ok()

    @app.post('/api/face/assign')
    def assign():
        b = body()
        st.db.assign(int(b['id']), b.get('name') or '')
        return ok()

    @app.get('/thumb/<int:fid>')
    def thumb(fid):
        data = st.db.thumb(fid)
        if data is None:
            abort(404)
        return Response(data, mimetype='image/jpeg', headers={'Cache-Control': 'private, max-age=604800'})

    @app.get('/crop/<int:face>')
    def crop(face):
        data = st.db.crop(face)
        if data is None:
            abort(404)
        return Response(data, mimetype='image/jpeg', headers={'Cache-Control': 'private, max-age=604800'})

    def source(fid):
        f = st.db.file(fid)
        if not f or not os.path.exists(imaging.lp(f[0])):
            abort(404)
        return f

    @app.get('/view/<int:fid>')
    def view(fid):
        path = source(fid)[0]
        if os.path.splitext(path)[1].lower() in NATIVE:
            return send_file(imaging.lp(path), conditional=True, max_age=300)
        try:
            img = imaging.load_image(path, 2560)[0]
        except Exception:
            abort(415)
        return Response(imaging.jpeg(img, quality=90), mimetype='image/jpeg', headers={'Cache-Control': 'private, max-age=300'})

    @app.get('/original/<int:fid>')
    def original(fid):
        return send_file(imaging.lp(source(fid)[0]), mimetype='application/octet-stream', max_age=0)

    @app.get('/media/<int:fid>')
    def media(fid):
        path, is_video, _ = source(fid)
        if not is_video:
            abort(404)
        ext = os.path.splitext(path)[1].lower()
        kind = 'video/webm' if ext == '.webm' else 'video/mp4'  # .mov/.m4v are usually H.264 and play as mp4
        return send_file(imaging.lp(path), mimetype=kind, conditional=True, max_age=0)

    @app.post('/api/open')
    def open_file():
        os.startfile(imaging.lp(source(int(body()['id']))[0]))
        return ok()

    @app.post('/api/reveal')
    def reveal():
        path = source(int(body()['id']))[0]
        subprocess.Popen(['explorer.exe', '/select,', path])
        return ok()

    @app.post('/api/export')
    def export():
        if st.export['running']:
            return fail('כבר מתבצע ייצוא', 409)
        b = body()
        ids = [int(i) for i in b.get('ids', [])]
        root = canonical(b.get('root') or '')
        rows = st.db.export_rows(ids)
        if not rows:
            return fail('לא נבחרו קבצים')
        from tkinter import filedialog
        with dialog_lock:
            tk = _tk()
            try:
                target = filedialog.asksaveasfilename(
                    parent=tk, title='שמירת קובץ ZIP', defaultextension='.zip', filetypes=[('ZIP', '*.zip')],
                    initialdir=os.path.join(os.path.expanduser('~'), 'Desktop'),
                    initialfile=f'{os.path.basename(root) or "גלריה"} {dt.date.today():%Y-%m-%d}.zip', confirmoverwrite=False)
            finally:
                tk.destroy()
        if not target:
            return ok(cancelled=True)
        target = os.path.normpath(target)
        st.export_cancel.clear()
        st.export.update(running=True, progress=0, result=None, error=None, skipped=0)

        def run():
            try:
                final, skipped = exporter.export(target, root, rows, bool(b.get('keep_tree')), bool(b.get('report')),
                                                 lambda p: st.export.__setitem__('progress', p), st.export_cancel)
                st.export.update(result=final, skipped=len(skipped))
            except Cancelled:
                st.export['error'] = 'הייצוא בוטל. לא נוצר קובץ.'
            except Exception as e:
                log.exception('export failed')
                st.export['error'] = str(e) if isinstance(e, OSError) and not e.errno else f'הייצוא נכשל: {e}'
            finally:
                st.export['running'] = False
        threading.Thread(target=run, daemon=True, name='export').start()
        return ok()

    @app.post('/api/export/cancel')
    def export_cancel():
        st.export_cancel.set()
        return ok()

    @app.post('/api/export/reveal')
    def export_reveal():
        if st.export.get('result'):
            subprocess.Popen(['explorer.exe', '/select,', st.export['result']])
        return ok()

    return app

