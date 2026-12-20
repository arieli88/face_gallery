"""Copies chosen files into a new ZIP. The originals are only read."""
import io
import os
import shutil
import time
import uuid
import zipfile

from . import Cancelled
from .imaging import lp


def size_text(b):
    if b >= 1 << 30:
        return f'{b / (1 << 30):.2f} GB'
    if b >= 1 << 20:
        return f'{b / (1 << 20):.1f} MB'
    return f'{(b + 1023) // 1024} KB'


def numbered(name, i):
    stem, ext = os.path.splitext(name)
    return f'{stem} ({i}){ext}'


def _csv(s):
    s = str(s or '')
    if s[:1] in ('=', '+', '-', '@'):  # would run as a formula in Excel
        s = "'" + s
    return '"' + s.replace('"', '""') + '"'


def export(target, root, rows, keep_tree, report, progress=lambda f: None, cancel=None):
    """rows: (path, size, liked, people). Never overwrites: an existing target gets ' (1)'.
    Returns (final zip path, files that could not be read)."""
    folder = os.path.dirname(os.path.abspath(target))
    total = sum(r[1] for r in rows)
    try:
        free = shutil.disk_usage(folder).free
    except OSError:
        free = None
    if free is not None and free < total + (10 << 20):
        raise OSError(f'אין מספיק מקום בכונן היעד: דרושים {size_text(total)} ופנויים {size_text(free)}.')

    partial = os.path.join(folder, f'{os.path.basename(target)}.{uuid.uuid4().hex[:8]}.partial')
    skipped, used = [], {'report.csv'} if report else set()
    lines = ['שם בארכיון,נתיב מקורי,אנשים,לייק']
    done = 0
    try:
        # Photos and videos are already compressed: storing them is many times faster for about the same size.
        with zipfile.ZipFile(partial, 'x', zipfile.ZIP_STORED, allowZip64=True) as z:
            for path, size, liked, people in rows:
                if cancel is not None and cancel.is_set():
                    raise Cancelled
                name = os.path.relpath(path, root).replace('\\', '/') if keep_tree else os.path.basename(path)
                candidate, i = name, 1
                while candidate.lower() in used:
                    candidate, i = numbered(name, i), i + 1
                try:
                    src = open(lp(path), 'rb')
                except OSError:
                    skipped.append(path)
                    done += size
                    continue
                used.add(candidate.lower())
                with src:
                    info = zipfile.ZipInfo(candidate, time.localtime(max(os.fstat(src.fileno()).st_mtime, 315532800))[:6])
                    with z.open(info, 'w', force_zip64=size > 0xFFFF0000) as dst:
                        while chunk := src.read(1 << 20):
                            if cancel is not None and cancel.is_set():
                                raise Cancelled
                            dst.write(chunk)
                            done += len(chunk)
                            progress(done / total if total else 1)
                lines.append(f'{_csv(candidate)},{_csv(path)},{_csv(people)},{"כן" if liked else "לא"}')
            if report:
                z.writestr('report.csv', ('\ufeff' + '\r\n'.join(lines) + '\r\n').encode('utf-8'))  # BOM: Excel needs it for Hebrew
        if len(skipped) == len(rows):
            raise OSError('אי אפשר לקרוא אף אחד מהקבצים שנבחרו, ולכן לא נוצר ארכיון.')
        i = 0
        while True:
            final = target if i == 0 else numbered(target, i)
            if not os.path.exists(final):
                try:
                    os.rename(partial, final)  # fails rather than replaces when the name got taken meanwhile
                    return final, skipped
                except FileExistsError:
                    pass
            i += 1
    except BaseException:
        if os.path.exists(partial):
            os.remove(partial)
        raise
