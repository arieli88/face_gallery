"""Reading photos and video frames, upright and no bigger than needed."""
import datetime as dt
import io
import mmap
import os
import re

import cv2
import numpy as np
from PIL import Image, ImageOps

from . import wic

cv2.setNumThreads(1)  # files are analysed in parallel already; nested threads only fight over cores
Image.MAX_IMAGE_PIXELS = 400_000_000  # allow big panoramas, still refuse absurd files

PHOTOS = {'.jpg', '.jpeg', '.jfif', '.png', '.webp', '.bmp', '.gif', '.tif', '.tiff'} | wic.EXTS
VIDEOS = {'.mp4', '.mov', '.avi', '.mkv', '.m4v', '.wmv', '.webm', '.3gp', '.mts', '.m2ts'}


def lp(path):
    """Long-path form, so files deeper than 260 characters still open."""
    if os.name != 'nt' or path.startswith('\\\\?\\') or len(path) < 240:
        return path
    return '\\\\?\\UNC\\' + path[2:] if path.startswith('\\\\') else '\\\\?\\' + path


def _exif_date(exif):
    v = exif.get_ifd(0x8769).get(0x9003) or exif.get(0x132)
    try:
        return dt.datetime.strptime(str(v).strip()[:19], '%Y:%m:%d %H:%M:%S') if v else None
    except ValueError:
        return None


# PNG, GIF and BMP practically never carry a location, and Pillow would decode the whole picture to look for one.
LOCATED = VIDEOS | wic.EXTS | {'.jpg', '.jpeg', '.jfif', '.tif', '.tiff', '.webp'}


def gps(path):
    """(latitude, longitude) written by the camera, or None."""
    ext = os.path.splitext(path)[1].lower()
    if ext not in LOCATED:
        return None
    try:
        if ext in VIDEOS:
            import av
            with av.open(lp(path)) as c:
                tags = {**c.metadata, **{k: v for s in c.streams for k, v in s.metadata.items()}}
            m = next(filter(None, (re.match(r'([+-]\d+(?:\.\d+)?)([+-]\d+(?:\.\d+)?)', v) for k, v in tags.items() if 'location' in k.lower())), None)
            lat, lon = (float(m[1]), float(m[2])) if m else (0, 0)
        else:
            with open(lp(path), 'rb') as fh:
                if ext in wic.HEIF:
                    # The EXIF block sits somewhere inside the HEIF container; it is a small TIFF file of its own.
                    with mmap.mmap(fh.fileno(), 0, access=mmap.ACCESS_READ) as data:
                        m = re.search(rb'(?:Exif\0\0|\0\0\0\0)(?=II\*\0|MM\0\*)', data)
                        if not m:
                            return None
                        exif = Image.Exif()
                        exif.load(data[m.end():m.end() + 262144])
                        g = exif.get_ifd(0x8825)
                elif ext in wic.RAW:  # most RAW formats are TIFF files themselves
                    exif = Image.Exif()
                    exif.load_from_fp(fh)
                    g = exif.get_ifd(0x8825)
                else:
                    with Image.open(fh) as im:
                        g = im.getexif().get_ifd(0x8825)
            lat, lon = (sum(float(v) / 60 ** i for i, v in enumerate(g[k])) for k in (2, 4))
            lat, lon = -lat if str(g.get(1)).upper().startswith('S') else lat, -lon if str(g.get(3)).upper().startswith('W') else lon
    except Exception:
        return None  # no location, or one that cannot be read: never a reason to fail the file
    # 0,0 is what cameras write before they find their position
    return (round(lat, 5), round(lon, 5)) if (lat or lon) and abs(lat) <= 90 and abs(lon) <= 180 else None


def fit(img, side):
    h, w = img.shape[:2]
    s = side / max(h, w)
    return cv2.resize(img, (max(1, round(w * s)), max(1, round(h * s))), interpolation=cv2.INTER_AREA) if s < 1 else img


def load_image(path, side):
    """Upright BGR image no larger than `side`, the original upright size, and the date taken (local time)."""
    if os.path.splitext(path)[1].lower() in wic.EXTS:
        img, w, h, taken = wic.load(lp(path), side)
        return fit(img, side), w, h, taken
    data = np.fromfile(lp(path), np.uint8)
    w = h = 0
    taken, orient = None, 1
    try:
        with Image.open(io.BytesIO(data.data)) as im:  # header only, nothing decoded yet
            w, h = im.size
            exif = im.getexif()
            orient, taken = exif.get(0x112, 1), _exif_date(exif)
    except Exception:
        pass
    flag = cv2.IMREAD_COLOR
    # JPEG can decode straight at 1/2, 1/4 or 1/8 size: several times faster than decoding everything and shrinking.
    for f, code in ((8, cv2.IMREAD_REDUCED_COLOR_8), (4, cv2.IMREAD_REDUCED_COLOR_4), (2, cv2.IMREAD_REDUCED_COLOR_2)):
        if max(w, h) / f >= side:
            flag = code
            break
    img = cv2.imdecode(data, flag)  # applies the EXIF rotation
    if img is None:
        with Image.open(io.BytesIO(data.data)) as im:
            im.draft('RGB', (side, side))
            img = cv2.cvtColor(np.asarray(ImageOps.exif_transpose(im).convert('RGB')), cv2.COLOR_RGB2BGR)
    if orient in (5, 6, 7, 8):
        w, h = h, w
    if not w:
        h, w = img.shape[:2]
    return fit(img, side), w, h, taken


def jpeg(img, side=None, quality=82):
    ok, buf = cv2.imencode('.jpg', fit(img, side) if side else img, [cv2.IMWRITE_JPEG_QUALITY, quality])
    if not ok:
        raise ValueError('JPEG encoding failed')
    return buf.tobytes()


def crop_face(img, box):
    """Square crop around a face with some margin, kept inside the image."""
    x, y, w, h = box
    ih, iw = img.shape[:2]
    side = max(1, min(int(max(w, h) * 1.5), iw, ih))
    left = int(min(max(x + w / 2 - side / 2, 0), iw - side))
    top = int(min(max(y + h / 2 - side / 2, 0), ih - side))
    return img[top:top + side, left:left + side]


class Video:
    """Key frames of a video. Jumping to key frames only is many times cheaper than decoding every frame."""

    def __init__(self, path):
        import av
        self._av = av
        self.c = av.open(lp(path))
        self.s = self.c.streams.video[0]
        self.s.thread_type = 'AUTO'
        cc = self.s.codec_context
        self.width, self.height = cc.width, cc.height
        if self.c.duration:
            self.duration = self.c.duration / av.time_base
        else:
            self.duration = float(self.s.duration * self.s.time_base) if self.s.duration else 0.0
        self.taken = None
        created = self.c.metadata.get('creation_time') or self.s.metadata.get('creation_time')
        if created:
            try:
                self.taken = dt.datetime.fromisoformat(created.replace('Z', '+00:00')).astimezone().replace(tzinfo=None)
            except ValueError:
                pass
        if not self.width or not self.height:
            raise ValueError('no readable video stream')
        self.rotated = False
        self._last = None

    def frame(self, t, side):
        """(upright BGR frame, its real time in seconds) at or before t; None when it is the same key frame as last time."""
        tb = self.s.time_base
        self.c.seek(int(t / tb) + (self.s.start_time or 0), stream=self.s)
        f = next(self.c.decode(self.s), None)
        if f is None or f.pts == self._last:
            return None
        self._last = f.pts
        s = min(1.0, side / max(f.width, f.height))
        img = f.reformat(width=max(2, round(f.width * s)), height=max(2, round(f.height * s)), format='bgr24').to_ndarray()
        # Phones store portrait video sideways plus a rotation note; ffmpeg reports it counter-clockwise.
        k = round((getattr(f, 'rotation', 0) or 0) / 90) % 4
        if k:
            img = np.ascontiguousarray(np.rot90(img, k))
            self.rotated = k % 2 == 1
        start = (self.s.start_time or 0) * tb
        return img, max(0.0, float(f.pts * tb - start)) if f.pts is not None else t

    def close(self):
        self.c.close()
