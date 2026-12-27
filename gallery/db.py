"""Everything the app knows. Source files are never written to; likes, names and groups live only here."""
import json
import os
import sqlite3
import threading
from contextlib import contextmanager

import numpy as np

PENDING, DONE, FAILED, CLOUD = 0, 1, 2, 3

SCHEMA = """
CREATE TABLE IF NOT EXISTS files(
  id INTEGER PRIMARY KEY, path TEXT NOT NULL UNIQUE, size INTEGER NOT NULL, mtime INTEGER NOT NULL, is_video INTEGER NOT NULL,
  width INTEGER NOT NULL DEFAULT 0, height INTEGER NOT NULL DEFAULT 0, taken INTEGER NOT NULL, duration_ms INTEGER NOT NULL DEFAULT 0,
  liked INTEGER NOT NULL DEFAULT 0, status INTEGER NOT NULL DEFAULT 0, error TEXT, hash TEXT, missing INTEGER NOT NULL DEFAULT 0);
CREATE TABLE IF NOT EXISTS thumbs(file_id INTEGER PRIMARY KEY REFERENCES files(id) ON DELETE CASCADE, jpg BLOB NOT NULL);
CREATE TABLE IF NOT EXISTS persons(id INTEGER PRIMARY KEY, name TEXT);
CREATE TABLE IF NOT EXISTS faces(
  id INTEGER PRIMARY KEY, file_id INTEGER NOT NULL REFERENCES files(id) ON DELETE CASCADE,
  person_id INTEGER REFERENCES persons(id) ON DELETE SET NULL, engine TEXT NOT NULL,
  x REAL, y REAL, w REAL, h REAL, quality REAL NOT NULL, ts_ms INTEGER, emb BLOB NOT NULL, crop BLOB NOT NULL);
CREATE INDEX IF NOT EXISTS faces_file ON faces(file_id);
CREATE INDEX IF NOT EXISTS faces_person ON faces(person_id, quality);
CREATE TABLE IF NOT EXISTS rejections(face_id INTEGER NOT NULL REFERENCES faces(id) ON DELETE CASCADE,
  person_id INTEGER NOT NULL REFERENCES persons(id) ON DELETE CASCADE, PRIMARY KEY(face_id, person_id));
CREATE TABLE IF NOT EXISTS distinct_people(a INTEGER NOT NULL REFERENCES persons(id) ON DELETE CASCADE,
  b INTEGER NOT NULL REFERENCES persons(id) ON DELETE CASCADE, PRIMARY KEY(a, b), CHECK(a < b));
"""

# Runs once on libraries made before locations and people groups existed.
UPGRADE = """
ALTER TABLE files ADD COLUMN lat REAL;
ALTER TABLE files ADD COLUMN lon REAL;
ALTER TABLE files ADD COLUMN geo INTEGER NOT NULL DEFAULT 0;
CREATE TABLE groups(id INTEGER PRIMARY KEY, name TEXT NOT NULL UNIQUE);
CREATE TABLE person_groups(person_id INTEGER NOT NULL REFERENCES persons(id) ON DELETE CASCADE,
  group_id INTEGER NOT NULL REFERENCES groups(id) ON DELETE CASCADE, PRIMARY KEY(person_id, group_id));
CREATE TABLE walks(root TEXT PRIMARY KEY, folders INTEGER NOT NULL);
INSERT INTO groups(name) VALUES('חברים'), ('משפחה'), ('עבודה');
PRAGMA user_version = 1;
"""

# Paths under a folder form one contiguous index range: ']' is the character right after '\'.
UNDER = "path > ? AND path < ? AND missing = 0"


def _under(root):
    r = root.rstrip('\\')
    return r + '\\', r + ']'


CHANGED = "files.size <> excluded.size OR files.mtime <> excluded.mtime"
UPSERT = f"""
INSERT INTO files(path, size, mtime, is_video, taken, status) VALUES(?, ?, ?, ?, ?, ?)
ON CONFLICT(path) DO UPDATE SET missing = 0,
  status = CASE WHEN excluded.status = 3 THEN CASE files.status WHEN 1 THEN 1 ELSE 3 END
                WHEN {CHANGED} OR files.status <> 1 THEN 0 ELSE 1 END,
  hash = CASE WHEN {CHANGED} THEN NULL ELSE files.hash END,
  taken = CASE WHEN {CHANGED} THEN excluded.taken ELSE files.taken END,
  size = excluded.size, mtime = excluded.mtime
RETURNING id, status
"""


class Db:
    def __init__(self, path):
        os.makedirs(os.path.dirname(path), exist_ok=True)
        self.path = path
        self._write_lock = threading.RLock()  # held by every writer, so grouping never races with a merge or rename
        self._local = threading.local()
        self.conn().executescript(SCHEMA)
        if self.read("PRAGMA user_version")[0][0] < 1:
            try:
                self.conn().executescript('BEGIN IMMEDIATE;' + UPGRADE + 'COMMIT;')
            except BaseException:
                if self.conn().in_transaction:
                    self.conn().execute('ROLLBACK')  # all or nothing: a half-upgraded library would not open again
                raise

    def conn(self):
        # One connection per thread: with WAL, readers never wait for the scanner's writes.
        c = getattr(self._local, 'c', None)
        if c is None:
            c = sqlite3.connect(self.path, timeout=60, isolation_level=None, check_same_thread=False)
            c.execute('PRAGMA journal_mode=WAL')
            c.execute('PRAGMA synchronous=NORMAL')
            c.execute('PRAGMA foreign_keys=ON')
            self._local.c = c
        return c

    @contextmanager
    def write(self):
        with self._write_lock:
            c = self.conn()
            c.execute('BEGIN IMMEDIATE')
            try:
                yield c
                c.execute('COMMIT')
            except BaseException:
                c.execute('ROLLBACK')
                raise

    def read(self, sql, args=()):
        return self.conn().execute(sql, args).fetchall()

    # ---- files ----

    def files(self, root):
        return self.read(f"""SELECT id, path, size, is_video, width, height, taken, duration_ms, liked, status, error, hash, mtime, lat, lon
                             FROM files WHERE {UNDER}""", _under(root))

    def file(self, file_id):
        r = self.read("SELECT path, is_video, status FROM files WHERE id = ?", (file_id,))
        return r[0] if r else None

    def sync(self, root, on_disk):
        """Brings the index in line with the disk; returns what needs analysis: new, changed and previously failed files.
        Files that vanished are only flagged, so their likes and faces come back with them."""
        todo = []
        with self.write() as c:
            c.execute(f"UPDATE files SET missing = 1 WHERE {UNDER}", _under(root))
            for f in on_disk:
                fid, status = c.execute(UPSERT, (f['path'], f['size'], f['mtime'], int(f['is_video']), f['mtime'] // 1_000_000, f['status'])).fetchone()
                if status == PENDING:
                    todo.append(dict(f, id=fid))
        return todo

    def folders(self, root):
        """How many folders the last complete walk of this root went through; 0 when there was none."""
        r = self.read("SELECT folders FROM walks WHERE root = ?", (root,))
        return r[0][0] if r else 0

    def set_folders(self, root, n):
        with self.write() as c:
            c.execute("INSERT OR REPLACE INTO walks VALUES(?, ?)", (root, n))

    def save(self, batch, engine):
        with self.write() as c:
            for f in batch:
                c.execute("UPDATE files SET width=?, height=?, taken=COALESCE(?, taken), duration_ms=?, status=?, error=?, lat=?, lon=?, geo=1 WHERE id=?",
                          (f['width'], f['height'], f['taken'], f['duration_ms'], f['status'], f['error'], *(f.get('gps') or (None, None)), f['id']))
                if f.get('thumb'):
                    c.execute("INSERT OR REPLACE INTO thumbs VALUES(?, ?)", (f['id'], f['thumb']))
                if f['status'] != DONE:
                    continue
                c.execute("DELETE FROM faces WHERE file_id = ?", (f['id'],))
                c.executemany("INSERT INTO faces(file_id, engine, x, y, w, h, quality, ts_ms, emb, crop) VALUES(?,?,?,?,?,?,?,?,?,?)",
                              [(f['id'], engine, x['x'], x['y'], x['w'], x['h'], x['quality'], x['ts'], x['emb'].tobytes(), x['crop']) for x in f['faces']])

    def count_failed(self, root):
        return self.read(f"SELECT COUNT(*) FROM files WHERE status = 2 AND {UNDER}", _under(root))[0][0]

    def thumb(self, file_id):
        r = self.read("SELECT jpg FROM thumbs WHERE file_id = ?", (file_id,))
        return r[0][0] if r else None

    def crop(self, face_id):
        r = self.read("SELECT crop FROM faces WHERE id = ?", (face_id,))
        return r[0][0] if r else None

    def set_liked(self, ids, liked):
        with self.write() as c:
            c.executemany("UPDATE files SET liked = ? WHERE id = ?", [(int(liked), i) for i in ids])

    def set_hashes(self, rows):
        with self.write() as c:
            c.executemany("UPDATE files SET hash = ? WHERE id = ?", [(h, i) for i, h in rows])

    def unlocated(self, root):
        """Files analysed before locations were read."""
        return self.read(f"SELECT id, path FROM files WHERE geo = 0 AND status = 1 AND {UNDER}", _under(root))

    def set_gps(self, rows):
        with self.write() as c:
            c.executemany("UPDATE files SET lat = ?, lon = ?, geo = 1 WHERE id = ?", [(*(g or (None, None)), i) for i, g in rows])

    def export_rows(self, ids):
        """Path, size, like and the people in it, for each chosen file."""
        return self.read("""
            SELECT files.path, files.size, files.liked,
                   (SELECT group_concat(COALESCE(p.name, 'אדם ' || p.id), '; ')
                    FROM (SELECT DISTINCT person_id FROM faces WHERE file_id = files.id AND person_id IS NOT NULL) x
                    JOIN persons p ON p.id = x.person_id)
            FROM files WHERE id IN (SELECT value FROM json_each(?)) ORDER BY path""", (json.dumps(ids),))

    # ---- people ----

    def faces(self, root):
        return self.read(f"""SELECT f.id, f.file_id, f.person_id, f.x, f.y, f.w, f.h, f.ts_ms FROM faces f
                             JOIN files ON files.id = f.file_id WHERE {UNDER}""", _under(root))

    def persons(self):
        return self.read("SELECT p.id, p.name, (SELECT id FROM faces WHERE person_id = p.id ORDER BY quality DESC LIMIT 1) FROM persons p")

    def person_named(self, name):
        r = self.read("SELECT id FROM persons WHERE name = ?", (name.strip(),))
        return r[0][0] if r else None

    def rename(self, person, name):
        name = (name or '').strip() or None
        with self.write() as c:
            c.execute("UPDATE persons SET name = ? WHERE id = ?", (name, person))

    def merge(self, src, dst):
        """Returns the faces that moved, so the merge can be undone."""
        if src == dst:
            return []
        with self.write() as c:
            moved = [r[0] for r in c.execute("SELECT id FROM faces WHERE person_id = ?", (src,))]
            c.execute("""INSERT OR IGNORE INTO distinct_people SELECT min(o, :dst), max(o, :dst)
                         FROM (SELECT a + b - :src AS o FROM distinct_people WHERE :src IN (a, b)) WHERE o <> :dst""", dict(src=src, dst=dst))
            c.execute("UPDATE faces SET person_id = ? WHERE person_id = ?", (dst, src))
            c.execute("INSERT OR IGNORE INTO person_groups SELECT ?, group_id FROM person_groups WHERE person_id = ?", (dst, src))
            c.execute("UPDATE persons SET name = COALESCE(name, (SELECT name FROM persons WHERE id = ?)) WHERE id = ?", (src, dst))
            c.execute("DELETE FROM persons WHERE id = ?", (src,))
        return moved

    def split(self, faces):
        """Undoes a merge: these faces become an unnamed person of their own."""
        with self.write() as c:
            pid = c.execute("INSERT INTO persons(name) VALUES(NULL) RETURNING id").fetchone()[0]
            c.executemany("UPDATE faces SET person_id = ? WHERE id = ?", [(pid, f) for f in faces])

    def set_distinct(self, a, b):
        with self.write() as c:
            c.execute("INSERT OR IGNORE INTO distinct_people VALUES(?, ?)", (min(a, b), max(a, b)))

    def groups(self):
        members = {}
        for g, p in self.read("SELECT group_id, person_id FROM person_groups"):
            members.setdefault(g, []).append(p)
        return [[g, name, members.get(g, [])] for g, name in self.read("SELECT id, name FROM groups ORDER BY id")]

    def add_group(self, name):
        """Id of the group with this name, made when there is none."""
        with self.write() as c:
            c.execute("INSERT OR IGNORE INTO groups(name) VALUES(?)", (name,))
            return c.execute("SELECT id FROM groups WHERE name = ?", (name,)).fetchone()[0]

    def delete_group(self, group):
        with self.write() as c:
            c.execute("DELETE FROM groups WHERE id = ?", (group,))

    def set_group(self, person, group, member):
        with self.write() as c:
            c.execute("INSERT OR IGNORE INTO person_groups VALUES(?, ?)" if member else
                      "DELETE FROM person_groups WHERE person_id = ? AND group_id = ?", (person, group))

    def reject(self, faces):
        """Takes faces out of their person and remembers it, so a later scan will not put them back."""
        with self.write() as c:
            for f in faces:
                c.execute("INSERT OR IGNORE INTO rejections SELECT id, person_id FROM faces WHERE id = ? AND person_id IS NOT NULL", (f,))
                c.execute("UPDATE faces SET person_id = NULL WHERE id = ?", (f,))

    def assign(self, face, name):
        """Puts a face under a name, creating the person when the name is new. Leaving another person counts as a rejection there."""
        name = name.strip()
        if not name:
            return
        with self.write() as c:
            row = c.execute("SELECT id FROM persons WHERE name = ?", (name,)).fetchone()
            pid = row[0] if row else c.execute("INSERT INTO persons(name) VALUES(?) RETURNING id", (name,)).fetchone()[0]
            c.execute("INSERT OR IGNORE INTO rejections SELECT id, person_id FROM faces WHERE id = ? AND person_id IS NOT NULL AND person_id <> ?", (face, pid))
            c.execute("DELETE FROM rejections WHERE face_id = ? AND person_id = ?", (face, pid))
            c.execute("UPDATE faces SET person_id = ? WHERE id = ?", (pid, face))

    @staticmethod
    def _sums(c, engine):
        sums = {}
        for pid, emb in c.execute("SELECT person_id, emb FROM faces WHERE person_id IS NOT NULL AND engine = ?", (engine,)):
            v = np.frombuffer(emb, np.float32)
            if pid in sums:
                sums[pid][0] += v
                sums[pid][1] += 1
            else:
                sums[pid] = [v.copy(), 1]
        return sums

    def group(self, engine, thresholds):
        """Groups every face that has no person yet. Existing people and manual decisions are kept."""
        with self.write() as c:
            c.execute("DELETE FROM persons WHERE name IS NULL AND NOT EXISTS(SELECT 1 FROM faces WHERE person_id = persons.id)")
            cl = Clusterer(*thresholds)
            for pid, (s, n) in self._sums(c, engine).items():
                cl.add_person(pid, s, n)
            rejected = set(c.execute("SELECT face_id, person_id FROM rejections").fetchall())
            for fid, emb in c.execute("SELECT id, emb FROM faces WHERE person_id IS NULL AND engine = ? ORDER BY quality DESC", (engine,)).fetchall():
                cl.add_face(fid, np.frombuffer(emb, np.float32), rejected)
            for g in cl.finish(rejected):
                pid = g.person or c.execute("INSERT INTO persons(name) VALUES(NULL) RETURNING id").fetchone()[0]
                c.executemany("UPDATE faces SET person_id = ? WHERE id = ?", [(pid, f) for f in g.faces])

    def look_alikes(self, engine, threshold, limit=60):
        """Pairs that may be one person split in two, most alike first. Skips pairs already answered and pairs with two names."""
        c = self.conn()
        sums = self._sums(c, engine)
        if len(sums) < 2:
            return []
        ids = np.array(sorted(sums))
        units = np.array([sums[i][0] / max(np.linalg.norm(sums[i][0]), 1e-9) for i in ids.tolist()])
        pairs = []
        for i in range(0, len(ids), 512):  # in slices: thousands of people squared would not fit a small computer's memory
            sims = units[i:i + 512] @ units.T
            for a, b in np.argwhere(sims >= threshold):
                if a + i < b:
                    pairs.append((float(sims[a, b]), int(ids[a + i]), int(ids[b])))
        named = {r[0] for r in c.execute("SELECT id FROM persons WHERE name IS NOT NULL")}
        done = set(c.execute("SELECT a, b FROM distinct_people").fetchall())
        return [(a, b) for _, a, b in sorted(pairs, reverse=True) if (a, b) not in done and not (a in named and b in named)][:limit]

    def most_similar(self, person):
        """Other people ordered by how much they look like this one, for the merge list."""
        c = self.conn()
        row = c.execute("SELECT engine FROM faces WHERE person_id = ? LIMIT 1", (person,)).fetchone()
        if not row:
            return []
        sums = self._sums(c, row[0])
        me = sums[person][0] / np.linalg.norm(sums[person][0])
        others = [(float(me @ (s / np.linalg.norm(s))), p) for p, (s, _) in sums.items() if p != person]
        return [p for _, p in sorted(others, reverse=True)]


class Group:
    __slots__ = ('person', 'sum', 'count', 'faces', 'row', 'alive')

    def __init__(self, person, vec, count, row):
        self.person, self.sum, self.count, self.faces, self.row, self.alive = person, vec.astype(np.float32).copy(), count, [], row, True


class Clusterer:
    """Compares each face with one average vector per group instead of with every other face:
    O(faces x groups) rather than O(faces²), and later scans extend existing groups.
    Faces should arrive best-quality first so that averages start out reliable."""

    def __init__(self, join, merge):
        self.join, self.merge = join, merge
        self.groups = []
        self.units = np.zeros((64, 512), np.float32)

    def _put(self, g):
        if g.row >= len(self.units):
            self.units = np.vstack([self.units, np.zeros_like(self.units)])
        self.units[g.row] = g.sum / max(np.linalg.norm(g.sum), 1e-9)

    def _new(self, person, vec, count):
        if not self.groups and vec.shape[0] != self.units.shape[1]:
            self.units = np.zeros((64, vec.shape[0]), np.float32)
        g = Group(person, vec, count, len(self.groups))
        self.groups.append(g)
        self._put(g)
        return g

    def add_person(self, pid, vec_sum, count):
        self._new(pid, vec_sum, count)

    def _best(self, v, threshold, allowed):
        if not self.groups:
            return None
        sims = self.units[:len(self.groups)] @ v
        for i in np.argsort(-sims):
            if sims[i] < threshold:
                return None
            if allowed(self.groups[i]):
                return self.groups[i]
        return None

    def add_face(self, fid, v, rejected):
        g = self._best(v, self.join, lambda g: g.alive and not (g.person and (fid, g.person) in rejected))
        if g is None:
            g = self._new(None, v, 0)
        g.sum += v
        g.count += 1
        g.faces.append(fid)
        self._put(g)

    def finish(self, rejected):
        """Joins new groups that turned out to be one person; returns groups that gained faces. A face seen once stays unidentified."""
        changed = True
        while changed:
            changed = False
            for g in sorted((g for g in self.groups if g.alive and g.person is None), key=lambda g: g.count):
                if not g.alive:
                    continue
                v = self.units[g.row].copy()
                best = self._best(v, self.merge, lambda o: o is not g and o.alive and not (o.person and any((f, o.person) in rejected for f in g.faces)))
                if best is None:
                    continue
                best.sum += g.sum
                best.count += g.count
                best.faces += g.faces
                g.alive = False
                self.units[g.row] = 0
                self._put(best)
                changed = True
        return [g for g in self.groups if g.alive and g.faces and (g.person or len(g.faces) >= 2)]
