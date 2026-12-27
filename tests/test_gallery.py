"""python tests/test_gallery.py                 -> checks grouping, storage and ZIP rules on generated data
python tests/test_gallery.py scan <folder> <out> [fallback] -> real scan; writes each face crop, named by person, to <out>"""
import os
import shutil
import sys
import tempfile
import threading
import time
import zipfile

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from gallery import MODELS, Cancelled  # noqa: E402
from gallery.db import DONE, Db  # noqa: E402
from gallery.engine import FaceEngine  # noqa: E402
from gallery.exporter import export  # noqa: E402
from gallery.scanner import Scanner, canonical, walk  # noqa: E402

if sys.argv[1:2] == ['scan']:
    folder, out = canonical(sys.argv[2]), sys.argv[3]
    t = time.monotonic()
    engine = FaceEngine(MODELS, print, len(sys.argv) > 4)
    print(f'engine {engine.name} ready in {time.monotonic() - t:.2f}s')
    shutil.rmtree(out, ignore_errors=True)
    os.makedirs(out)
    db = Db(os.path.join(out, 'lib.db'))
    for p in (1, 2):
        t = time.monotonic()
        Scanner(db, engine).run(folder)
        print(f'pass {p}: {time.monotonic() - t:.2f}s')
    files, faces = db.files(folder), db.faces(folder)
    try:
        import psutil
        mem = f' memory {psutil.Process().memory_info().peak_wset >> 20} MB'
    except ImportError:
        mem = ''
    print(f'files {len(files)} videos {sum(f[3] for f in files)} failed {sum(f[9] == 2 for f in files)} faces {len(faces)} persons {len(db.persons())}{mem}')
    for f in files:
        if f[3] or f[9] == 2:
            print(f'  {f[4]}x{f[5]} {f[7] / 1000:.0f}s status {f[9]} faces {sum(x[1] == f[0] for x in faces)} {os.path.basename(f[1])} {f[10] or ""}')
    for x in faces:
        with open(os.path.join(out, f'p{x[2] or 0:03d}_f{x[0]}.jpg'), 'wb') as fh:
            fh.write(db.crop(x[0]))
    sys.exit(0)

failed = 0


def check(name, ok):
    global failed
    print(('ok   ' if ok else 'FAIL ') + name)
    failed += not ok


tmp = tempfile.mkdtemp(prefix='gallery-test-')
rnd = np.random.default_rng(7)


def unit(v):
    return (v / np.linalg.norm(v)).astype(np.float32)


def noise():
    return unit(rnd.normal(size=512))


def like(a, k=.8):
    return unit(a + k * noise())


def face(e):
    return dict(x=0, y=0, w=.1, h=.1, quality=1.0, ts=None, emb=e, crop=b'1')


# ---- grouping ----
root = os.path.join(tmp, 'אלבום [חוף]')
for d in ('א', 'ב'):
    os.makedirs(os.path.join(root, d))
names = [f'{"א" if i % 2 == 0 else "ב"}\\{i // 2}.jpg' for i in range(12)]


def rows(subset=names):
    out = []
    for n in subset:
        p = os.path.join(root, n)
        if not os.path.exists(p):
            with open(p, 'w', encoding='utf-8') as fh:
                fh.write(n)
        st = os.stat(p)
        out.append(dict(path=p, size=st.st_size, mtime=st.st_mtime_ns, is_video=False, status=0))
    return out


db = Db(os.path.join(tmp, 't.db'))
todo = db.sync(root, rows())
check('all new files need analysis', len(todo) == 12)
dana, roni = noise(), noise()
batch = []
for i, f in enumerate(todo):
    fs = [face(like(dana))] if i < 5 else [face(like(roni))] if i < 10 else [face(like(dana)), face(like(roni))] if i == 10 else [face(noise())]
    batch.append(dict(id=f['id'], width=10, height=10, taken=None, duration_ms=0, thumb=b'1', status=DONE, error=None, faces=fs))
db.save(batch, 'insightface')
db.group('insightface', (.38, .45))
fs = db.faces(root)


def person(i, k=0):
    return [x for x in fs if x[1] == todo[i]['id']][k][2]


check('two people found', len(db.persons()) == 2)
check('same person, same group', all(person(i) == person(0) for i in range(5)) and all(person(i) == person(5) for i in range(5, 10)) and person(0) != person(5))
check('shared photo belongs to both, stored once', person(10) == person(0) and person(10, 1) == person(5) and len(db.files(root)) == 12)
check('person seen once stays unidentified', person(11) is None)

db.rename(person(0), '  דנה ')
wrong = [x for x in fs if x[1] == todo[1]['id']][0][0]
db.reject([wrong])
db.set_liked([todo[2]['id']], True)
db.group('insightface', (.38, .45))
check('removed face is not put back', [x for x in db.faces(root) if x[0] == wrong][0][2] is None)
check('name is trimmed and kept', any(p[1] == 'דנה' for p in db.persons()))
db.assign(wrong, 'דנה')
check('assigning by an existing name joins that person', [x for x in db.faces(root) if x[0] == wrong][0][2] == person(0))
check('similar list puts the other person first', db.most_similar(person(0)) == [person(5)])
db.merge(person(0), person(5))
check('merge keeps the name', [p[1] for p in db.persons()] == ['דנה'])

# ---- groups of people ----
check('starter groups exist', [g[1] for g in db.groups()] == ['חברים', 'משפחה', 'עבודה'])
dana_id, friends, family = db.persons()[0][0], db.groups()[0][0], db.groups()[1][0]
db.assign(wrong, 'זמני')
temp = db.person_named('זמני')
for g in (friends, family):
    db.set_group(temp, g, True)
db.set_group(dana_id, friends, True)
check('one person in several groups', sum(temp in g[2] for g in db.groups()) == 2)
db.merge(temp, dana_id)
check('merge joins the groups of both', [g[2] for g in db.groups()] == [[dana_id], [dana_id], []])
check('same group name is not doubled', db.add_group('חברים') == friends)
db.delete_group(friends)
check('deleting a group keeps the person', db.person_named('דנה') == dana_id and len(db.groups()) == 2)

# ---- library made by the previous version ----
import sqlite3  # noqa: E402
from gallery.db import SCHEMA  # noqa: E402

old = sqlite3.connect(os.path.join(tmp, 'old.db'))
old.executescript(SCHEMA + "INSERT INTO files(path, size, mtime, is_video, taken, liked, status) VALUES('C:\\x\\a.jpg', 1, 1, 0, 1, 1, 1); INSERT INTO persons(name) VALUES('ישן');")
old.close()
for attempt in (1, 2):
    up = Db(os.path.join(tmp, 'old.db'))
    check(f'old library opens, nothing lost ({attempt})', up.files('C:\\x')[0][8] == 1 and up.person_named('ישן') == 1 and len(up.unlocated('C:\\x')) == 1 and len(up.groups()) == 3)

# ---- one person split in two ----
twin = Db(os.path.join(tmp, 'twin.db'))
todo2 = twin.sync('C:\\t', [dict(path=f'C:\\t\\{i}.jpg', size=1, mtime=1, is_video=False, status=0) for i in range(8)])
base, other = unit(rnd.normal(size=512)), unit(rnd.normal(size=512))
near = unit(base + 1.2 * unit(rnd.normal(size=512)))
shots = [base, base, near, near, other, other, unit(-base), unit(-base)]
twin.save([dict(id=f['id'], width=1, height=1, taken=1, duration_ms=0, status=DONE, error=None,
                faces=[dict(x=0, y=0, w=1, h=1, quality=1.0, ts=None, emb=v.astype(np.float32), crop=b'')]) for f, v in zip(todo2, shots)], 'e')
twin.group('e', (0.9, 0.95))
who = [f[2] for f in twin.faces('C:\\t')]
a, b, c2, d2 = who[0], who[2], who[4], who[6]
check('look-alikes: only the split person', twin.look_alikes('e', 0.38) == [(min(a, b), max(a, b))])
moved = twin.merge(b, a)
check('merge can be undone', len(moved) == 2 and twin.look_alikes('e', 0.38) == [])
twin.split(moved)
pair = twin.look_alikes('e', 0.38)
check('split brings the pair back', len(pair) == 1 and len({f[2] for f in twin.faces('C:\\t')}) == 4)
twin.set_distinct(*pair[0][::-1])
check('"different people" is remembered', twin.look_alikes('e', 0.38) == [])
twin.merge(pair[0][1], c2)
check('and survives a merge', twin.read('SELECT a, b FROM distinct_people') == [(min(a, c2), max(a, c2))])
twin.rename(a, 'א'), twin.rename(d2, 'ב')
check('two different names are never suggested', (min(a, d2), max(a, d2)) not in twin.look_alikes('e', -1))

# ---- incremental sync ----
check('unchanged files are skipped', db.sync(root, rows()) == [])
check('vanished file is hidden', db.sync(root, rows([n for i, n in enumerate(names) if i != 2])) == [] and len(db.files(root)) == 11)
db.sync(root, rows())
check('like survives a file that came back', [f for f in db.files(root) if f[0] == todo[2]['id']][0][8] == 1)
os.makedirs(root + '2')
check('sibling folder with a similar name is separate', db.files(root[:-1]) == [])
with open(os.path.join(root, names[3]), 'a', encoding='utf-8') as fh:
    fh.write('changed')
check('changed file is analysed again', [f['path'] for f in db.sync(root, rows())] == [os.path.join(root, names[3])])
check('canonical spelling', canonical(root.upper().replace('אלבום', 'אלבום')) == root)

# ---- estimated percentage while looking for files ----
seen = []
with open(os.path.join(root, 'א', 'index.d.mts'), 'w') as fh:
    fh.write('export {}')
found = walk(root, threading.Event(), lambda n, p, d: seen.append(p))
check('percentage grows to 100', seen == sorted(seen) and seen[-1] == 100)
seen.clear()
walk(root, threading.Event(), lambda n, p, d: seen.append(p), 3)
check('known folder count gives the real percentage', [round(p) for p in seen] == [33, 67, 99, 100])
check('TypeScript files are not videos', len(found) == 12)
part = os.path.join(root, 'א')
left = walk(root, threading.Event(), skip=[part.upper()])
check('skipped folder is not scanned', 0 < len(left) < 12 and not any(f['path'].startswith(part + '\\') for f in left))
check('a skipped folder opened directly is scanned', len(walk(part, threading.Event(), skip=[part])) == 12 - len(left))

# ---- settings ----
from gallery.server import App, create  # noqa: E402


class NoEngine:
    display_name = name = 'x'


prefs = os.path.join(tmp, 'settings.json')
app = App(db, NoEngine, 'tok', 5000, prefs)
web = create(app).test_client()
web.set_cookie('t', 'tok', domain='127.0.0.1')
at = dict(base_url='http://127.0.0.1:5000')
shown = lambda folder: {f[1] for f in web.get('/api/library', query_string={'root': folder}, **at).json['files']}  # noqa: E731
everything = shown(root)
web.post('/api/settings', json={'skip': [part], 'theme': 'dark'}, **at)
check('skipped folder is hidden at once', shown(root) == {p for p in everything if not p.startswith('א\\')} != everything)
check('a skipped folder opened directly is shown', len(shown(part)) == len(everything) - len(shown(root)))
check('settings survive a restart', App(db, NoEngine, 'tok', 5000, prefs).preferences() == {'theme': 'dark', 'size': 'medium', 'map': True, 'hide_small': True, 'skip': [part]})
check('bad settings are refused', web.post('/api/settings', json={'theme': '"><script>'}, **at).status_code == 400 and web.post('/api/settings', json={'skip': ['x']}, **at).status_code == 400)
web.post('/api/settings', json={'skip': []}, **at)
check('folder comes back when removed from the list', shown(root) == everything)

# ---- location ----
from PIL import Image  # noqa: E402
from gallery.imaging import gps  # noqa: E402
from gallery.places import city  # noqa: E402

exif = Image.Exif()
exif[0x8825] = {1: 'N', 2: (32.0, 4.0, 48.0), 3: 'E', 4: (34.0, 46.0, 48.0)}
shot = os.path.join(tmp, 'מיקום.jpg')
Image.new('RGB', (20, 20)).save(shot, exif=exif)
check('GPS read from a photo', gps(shot) == (32.08, 34.78))
with open(os.path.join(tmp, 'x.heic'), 'wb') as fh:
    fh.write(b'\0\0\0\x18ftypheic' + b'infe\0\0Exif\0' * 3 + b'\0\0\0\x06' + exif.tobytes() + b'tail')
check('GPS found inside a HEIC container', gps(os.path.join(tmp, 'x.heic')) == (32.08, 34.78))
exif[0x8825] = {1: 'S', 2: (33.0, 54.0, 0.0), 3: 'W', 4: (18.0, 24.0, 0.0)}
Image.new('RGB', (20, 20)).save(shot, exif=exif)
check('south and west are negative', gps(shot) == (-33.9, -18.4))
check('no location is not an error', gps(os.path.join(root, names[0])) is None)
import av  # noqa: E402

clip = os.path.join(tmp, 'x.mp4')
with av.open(clip, 'w') as c:
    c.metadata['location'] = '+32.0800+034.7800/'
    s = c.add_stream('mpeg4', 10)
    s.width = s.height = 64
    for p in [*s.encode(av.VideoFrame(64, 64, 'yuv420p')), *s.encode()]:
        c.mux(p)
check('GPS read from a video', gps(clip) == (32.08, 34.78))
check('city names', [city(32.08, 34.78), city(30.9, 35.2), city(35.7, 139.7), city(0, -30)] == ['תל אביב-יפו', 'אזור דימונה', 'טוקיו', None])

# ---- zip ----
items = [(os.path.join(root, n), 10, 0, 'דנה; רוני') for n in names] + [(os.path.join(root, 'missing.jpg'), 1, 0, '')]
before = {n: os.stat(os.path.join(root, n)).st_mtime_ns for n in names}
target = os.path.join(tmp, 'יצוא.zip')
flat, skipped = export(target, root, items, False, True)
with zipfile.ZipFile(flat) as z:
    entries = z.namelist()
    check('flat: all files, unique names, report', len(entries) == 13 and len(set(entries)) == 13 and not any('/' in e for e in entries))
    check('flat: clash numbered', '0 (1).jpg' in entries)
    check('report readable', 'דנה; רוני' in z.read('report.csv').decode('utf-8-sig'))
check('unreadable file reported, not fatal', len(skipped) == 1)
tree, _ = export(target, root, items, True, False)
check('existing zip is not overwritten', tree.endswith('יצוא (1).zip') and os.path.exists(target))
with zipfile.ZipFile(tree) as z:
    check('tree: folders kept', 'א/0.jpg' in z.namelist() and len(z.namelist()) == 12)
stop = threading.Event()
stop.set()
try:
    export(target, root, items, False, False, cancel=stop)
    check('cancel stops', False)
except Cancelled:
    pass
check('cancel leaves no partial file', not [f for f in os.listdir(tmp) if f.endswith('.partial')])
check('sources untouched', all(os.stat(os.path.join(root, n)).st_mtime_ns == before[n] for n in names))

# ---- engines ----
for fb in (False, True):
    check(f'engine loads: {"sface" if fb else "insightface"}', FaceEngine(MODELS, lambda m: None, fb).name == ('sface' if fb else 'insightface'))
only = os.path.join(tmp, 'm')
os.makedirs(only)
for m in ('yunet.onnx', 'sface.onnx'):
    shutil.copy(os.path.join(MODELS, m), only)
check('falls back by itself when InsightFace is missing', FaceEngine(only, lambda m: None).name == 'sface')

# ---- Windows decoder (the path HEIC and RAW take) ----
import cv2  # noqa: E402
from gallery import wic  # noqa: E402

pic = (np.indices((300, 500)).sum(0) % 256).astype(np.uint8)
pic = np.dstack([pic, pic[::-1], np.full_like(pic, 90)])
png = os.path.join(tmp, 'תמונה.png')
cv2.imencode('.png', pic)[1].tofile(png)
got, w, h, _ = wic.load(png, 1000)
check('windows decoder: same pixels, same size', (w, h) == (500, 300) and got.shape == pic.shape and np.abs(got.astype(int) - pic).mean() < 1)
small = wic.load(png, 100)[0]
check('windows decoder: shrinks while decoding', small.shape == (60, 100, 3))
try:
    wic.load(os.path.join(tmp, 'missing.heic'), 100)
    check('windows decoder: missing file raises', False)
except OSError:
    check('windows decoder: missing file raises', True)

del db
shutil.rmtree(tmp, ignore_errors=True)
print('ALL PASSED' if not failed else f'{failed} FAILED')
sys.exit(failed)
