"""Walks a folder, analyses new and changed files in parallel, groups the faces, finds identical files."""
import hashlib
import logging
import os
import threading
import time
from collections import defaultdict
from concurrent.futures import FIRST_COMPLETED, ThreadPoolExecutor, wait

import numpy as np

from . import Cancelled, imaging
from .db import CLOUD, DONE, FAILED, PENDING

WORK, THUMB, CROP = 1280, 360, 128
ICON = 64  # pictures up to this size are icons: looking for faces in them costs a lot and finds nothing useful
SYSTEM, RECALL_ON_OPEN, RECALL_ON_ACCESS = 0x4, 0x40000, 0x400000
MEDIA = imaging.PHOTOS | imaging.VIDEOS
log = logging.getLogger('gallery')


def canonical(path):
    """The folder as it is really spelled on disk, so 'c:\\pics' and 'C:\\Pics' share one index."""
    path = os.path.abspath(path.strip().strip('"'))
    drive, rest = os.path.splitdrive(path)
    result = drive.upper() + '\\' if len(drive) == 2 else drive + '\\'
    for part in [p for p in rest.split('\\') if p]:
        real = part
        try:
            with os.scandir(imaging.lp(result)) as it:
                real = next((e.name for e in it if e.name.lower() == part.lower() and e.is_dir()), part)
        except OSError:
            pass  # parent not listable: keep what was typed
        result = os.path.join(result, real)
    return result


def walk(root, cancel, report=lambda found, percent, folders: None, expected=0, skip=()):
    """Every photo and video under root. Skips folder links (they can loop), system files and the folders in `skip`.
    The total is unknown until the end, so the percentage is an estimate: by the folder count of the last walk
    (`expected`) when there is one, otherwise each folder's share is split evenly between itself and its subfolders."""
    skip = {s.lower() for s in skip}
    stack, found, finished, folders = [(root, 100.0)], [], 0.0, 0
    while stack:
        folder, share = stack.pop()
        folders += 1
        inside = len(stack)
        try:
            entries = os.scandir(imaging.lp(folder))
        except OSError:
            finished += share
            continue
        with entries:
            for e in entries:
                if cancel.is_set():
                    raise Cancelled
                try:
                    if e.is_dir(follow_symlinks=False):
                        if os.path.join(folder, e.name).lower() in skip:
                            continue
                        if not (e.is_junction() or e.is_symlink()) and not e.stat(follow_symlinks=False).st_file_attributes & SYSTEM:
                            stack.append((os.path.join(folder, e.name), 0.0))
                        continue
                    ext = os.path.splitext(e.name)[1].lower()
                    if ext not in MEDIA or e.name.startswith('._'):  # '._x.jpg' is macOS bookkeeping, not a picture
                        continue
                    st = e.stat(follow_symlinks=False)
                    if ext == '.mts' and st.st_size < 1 << 20:  # TypeScript source, not a camcorder clip
                        continue
                    if st.st_file_attributes & SYSTEM:
                        continue
                    # A cloud-only file would be downloaded the moment it is read; this app stays offline.
                    cloud = st.st_file_attributes & (RECALL_ON_OPEN | RECALL_ON_ACCESS)
                    found.append(dict(path=os.path.join(folder, e.name), size=st.st_size, mtime=st.st_mtime_ns,
                                      is_video=ext in imaging.VIDEOS, status=CLOUD if cloud else PENDING))
                except OSError:
                    continue
        part = share / (len(stack) - inside + 1)
        stack[inside:] = [(f, part) for f, _ in stack[inside:]]
        finished += part
        report(len(found), min(100 * folders / expected, 99.0) if expected else min(finished, 99.0), folders)
    report(len(found), 100.0, folders)
    return found


def explain(e):
    if isinstance(e, PermissionError):
        return 'אין הרשאה לקרוא את הקובץ'
    if isinstance(e, FileNotFoundError):
        return 'הקובץ לא נמצא'
    if type(e) is OSError and e.winerror in (32, 33):  # sharing / lock violation
        return 'הקובץ נעול על ידי תוכנה אחרת'
    return 'הקובץ פגום, או שהפורמט לא נתמך'


def _ms(when):
    return int(when.timestamp() * 1000) if when else None


class Scanner:
    def __init__(self, db, engine, progress=None, skip=()):
        self.db, self.engine, self.skip = db, engine, skip
        self.running = threading.Event()
        self.running.set()  # cleared = paused
        self.cancel = threading.Event()
        self.progress = progress if progress is not None else {}
        self.on_update = lambda: None  # called when stored data changed enough to be worth showing

    def wait_if_paused(self):
        while not self.running.wait(0.2):
            if self.cancel.is_set():
                raise Cancelled
        if self.cancel.is_set():
            raise Cancelled

    def run(self, root):
        self.progress.update(phase='מאתר קבצים', done=0, total=0, eta=None, percent=0, folders=0)
        found = walk(root, self.cancel, lambda n, percent, folders: self.progress.update(done=n, percent=percent, folders=folders), self.db.folders(root), self.skip)
        self.db.set_folders(root, self.progress['folders'])
        cloud = {f['path'] for f in found if f['status'] == CLOUD}  # includes files that were on disk when last scanned
        todo = self.db.sync(root, found)
        self.on_update()
        # Leave about half the cores to the rest of the computer.
        workers = max(1, min(6, (os.cpu_count() or 2) // 2))
        self._analyse_all('מזהה פנים בתמונות', [f for f in todo if not f['is_video']], workers, self._photo)
        self._analyse_all('מזהה פנים בסרטונים', [f for f in todo if f['is_video']], max(1, min(2, workers // 2)), self._video)
        self._locate([r for r in self.db.unlocated(root) if r[1] not in cloud], workers)
        self._duplicates(root, cloud)

    def _analyse_all(self, title, rows, workers, analyse):
        if not rows:
            return
        self.progress.update(phase=title, done=0, total=len(rows), eta=None)
        done, batch, last_save = 0, [], time.monotonic()
        busy, started = 0.0, time.monotonic()
        try:
            with ThreadPoolExecutor(workers) as pool:
                pending, queue = set(), iter(rows)
                while True:
                    # Only a few files in flight at a time: memory stays flat however big the folder.
                    while len(pending) < workers * 2 and not self.cancel.is_set():
                        if not self.running.is_set():
                            busy += time.monotonic() - started
                            try:
                                self.wait_if_paused()
                            except Cancelled:
                                break
                            started = time.monotonic()
                        row = next(queue, None)
                        if row is None:
                            break
                        pending.add(pool.submit(self._safely, analyse, row))
                    if not pending:
                        break
                    finished, pending = wait(pending, return_when=FIRST_COMPLETED)
                    for fut in finished:
                        result = fut.result()
                        if result is not None:
                            batch.append(result)
                            done += 1
                    elapsed = busy + time.monotonic() - started
                    self.progress.update(done=done, eta=elapsed / done * (len(rows) - done) if done >= 5 else None)
                    # One transaction per file would make the disk the bottleneck.
                    if len(batch) >= 50 or time.monotonic() - last_save > 1:
                        self.db.save(batch, self.engine.name)
                        batch, last_save = [], time.monotonic()
        finally:
            if batch:
                self.db.save(batch, self.engine.name)
            self.db.group(self.engine.name, self.engine.thresholds)
            self.on_update()
        if self.cancel.is_set():
            raise Cancelled

    def _safely(self, analyse, row):
        try:
            return analyse(row)
        except Cancelled:
            return None  # not saved: the file stays pending and is analysed next time
        except Exception as e:
            log.warning('%s: %r', row['path'], e)
            return dict(id=row['id'], width=0, height=0, taken=None, duration_ms=0, thumb=None, status=FAILED, error=explain(e), faces=[])

    def _face(self, f, img, ts):
        h, w = img.shape[:2]
        x, y, bw, bh = f.box
        return dict(x=x / w, y=y / h, w=bw / w, h=bh / h, quality=f.quality, ts=ts, emb=f.emb,
                    crop=imaging.jpeg(imaging.crop_face(img, f.box), CROP))

    def _photo(self, row):
        img, w, h, taken = imaging.load_image(row['path'], WORK)
        faces = [self._face(f, img, None) for f in (self.engine.analyze(img) if max(w, h) > ICON else [])]
        return dict(id=row['id'], width=w, height=h, taken=_ms(taken), duration_ms=0, thumb=imaging.jpeg(img, THUMB), status=DONE, error=None, faces=faces, gps=imaging.gps(row['path']))

    def _video(self, row):
        v = imaging.Video(row['path'])
        try:
            # shortcut: at most 400 samples per video, so beyond ~13 minutes the gap grows past 2s; raise it if brief appearances in long films matter.
            step = max(2.0, v.duration / 400)
            thumb, people, t, failures = None, [], 0.0, 0
            join = self.engine.thresholds[0]
            while t <= v.duration or (thumb is None and t <= v.duration + 4 * step):
                self.wait_if_paused()
                try:
                    got = v.frame(t, WORK)
                except Exception as e:  # one damaged spot should not lose the whole video
                    failures += 1
                    if failures > 20 and thumb is None:
                        raise e
                    got = None
                t += step
                if got is None:
                    continue  # sparse key frames: the same picture as last time
                img, at = got
                if thumb is None:
                    thumb = imaging.jpeg(img, THUMB)
                for f in self.engine.analyze(img):
                    # One entry per person in the video: the first moment seen, with the best-looking crop.
                    same = next((p for p in people if float(p['emb'] @ f.emb) > join), None)
                    if same is None:
                        people.append(self._face(f, img, int(at * 1000)))
                    elif f.quality > same['quality']:
                        same.update(self._face(f, img, same['ts']))
            if thumb is None:
                raise ValueError('no frame could be decoded')
            w, h = (v.height, v.width) if v.rotated else (v.width, v.height)
            return dict(id=row['id'], width=w, height=h, taken=_ms(v.taken), duration_ms=int(v.duration * 1000), thumb=thumb, status=DONE, error=None, faces=people, gps=imaging.gps(row['path']))
        finally:
            v.close()

    def _locate(self, rows, workers):
        if not rows:
            return
        self.progress.update(phase='קורא מיקומים', done=0, total=len(rows), eta=None)
        with ThreadPoolExecutor(workers) as pool:
            for i in range(0, len(rows), 500):
                self.wait_if_paused()
                part = rows[i:i + 500]
                self.db.set_gps(list(zip([r[0] for r in part], pool.map(imaging.gps, [r[1] for r in part]))))
                self.progress['done'] += len(part)
        self.on_update()

    def _duplicates(self, root, cloud):
        """Only files that share a size can be identical, so only those are read."""
        by_size = defaultdict(list)
        for fid, path, size, *_, status, _err, h, _m, _lat, _lon in self.db.files(root):
            if status != CLOUD and size > 0 and path not in cloud:
                by_size[size].append((fid, path, h))
        todo = [(fid, path) for group in by_size.values() if len(group) > 1 for fid, path, h in group if h is None]
        if not todo:
            return
        self.progress.update(phase='מחפש קבצים זהים', done=0, total=len(todo), eta=None)
        hashes, lock = [], threading.Lock()

        def digest(item):
            fid, path = item
            self.wait_if_paused()
            try:
                with open(imaging.lp(path), 'rb') as fh:
                    d = hashlib.file_digest(fh, 'sha256').hexdigest()
                with lock:
                    hashes.append((fid, d))
            except OSError as e:
                log.warning('%s: %r', path, e)
            with lock:
                self.progress['done'] += 1

        with ThreadPoolExecutor(2) as pool:
            list(pool.map(digest, todo))
        self.db.set_hashes(hashes)
        self.on_update()
