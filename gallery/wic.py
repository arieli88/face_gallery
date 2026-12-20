"""HEIC/HEIF/AVIF and camera RAW through Windows' own codecs (WIC).
The decoders come from Microsoft's HEIF, HEVC, AV1 and Raw Image extensions: signed, so Smart App Control lets them load."""
import ctypes
import datetime as dt
import threading
import uuid
from ctypes import POINTER, byref, c_double, c_int, c_uint, c_ulong, c_void_p, c_wchar_p

import numpy as np

HEIF = {'.heic', '.heif', '.avif'}
RAW = {'.dng', '.cr2', '.cr3', '.crw', '.nef', '.nrw', '.arw', '.srf', '.sr2', '.orf', '.rw2', '.raf', '.pef', '.srw', '.3fr', '.rwl', '.mrw', '.erf', '.kdc', '.x3f'}
EXTS = HEIF | RAW


class GUID(ctypes.Structure):
    _fields_ = [('data', ctypes.c_ubyte * 16)]


def _guid(s):
    return GUID.from_buffer_copy(uuid.UUID(s).bytes_le)


CLSID_FACTORY = _guid('cacaf262-9370-4615-a13b-9f5539da4c0a')
IID_FACTORY = _guid('ec5ec8a9-c395-4314-9c77-54d7a935ff70')
BGR24 = _guid('6fddc324-4e03-4bfe-b185-3d77768dc90c')
ole32 = ctypes.oledll.ole32
_local = threading.local()


def _call(obj, index, argtypes, *args):
    """Calls method number `index` of a COM interface; a failed HRESULT raises OSError."""
    vtbl = ctypes.cast(obj, POINTER(POINTER(c_void_p))).contents
    return ctypes.WINFUNCTYPE(ctypes.HRESULT, c_void_p, *argtypes)(vtbl[index])(obj, *args)


def _release(obj):
    if obj:
        vtbl = ctypes.cast(obj, POINTER(POINTER(c_void_p))).contents
        ctypes.WINFUNCTYPE(c_ulong, c_void_p)(vtbl[2])(obj)


def _new(objs, owner, index, *args, argtypes=()):
    out = c_void_p()
    _call(owner, index, (*argtypes, POINTER(c_void_p)), *args, byref(out))
    objs.append(out)
    return out


def _property(reader, name):
    """Value of a Windows photo property (System.Photo.*), or None."""
    pv = (ctypes.c_ubyte * 24)()
    try:
        _call(reader, 5, (c_wchar_p, c_void_p), name, pv)
    except OSError:
        return None
    try:
        vt = int.from_bytes(bytes(pv[0:2]), 'little')
        if vt == 18:  # VT_UI2
            return int.from_bytes(bytes(pv[8:10]), 'little')
        if vt == 64:  # VT_FILETIME, UTC
            ft = int.from_bytes(bytes(pv[8:16]), 'little')
            return (dt.datetime(1601, 1, 1, tzinfo=dt.timezone.utc) + dt.timedelta(microseconds=ft // 10)).astimezone().replace(tzinfo=None)
        return None
    finally:
        ole32.PropVariantClear(pv)


def _orient(img, o):
    if o == 2:
        return img[:, ::-1]
    if o == 3:
        return img[::-1, ::-1]
    if o == 4:
        return img[::-1]
    if o == 5:
        return img.transpose(1, 0, 2)
    if o == 6:
        return np.rot90(img, -1)
    if o == 7:
        return np.rot90(img, 1)[::-1]
    if o == 8:
        return np.rot90(img, 1)
    return img


def load(path, side):
    """Upright BGR image no larger than `side`, the upright original size, and the date taken."""
    if not getattr(_local, 'com', False):
        try:
            ole32.CoInitializeEx(None, 0)
        except OSError:
            pass  # this thread already uses COM in another mode, which works just as well here
        _local.com = True
    objs = []
    try:
        factory = c_void_p()
        ole32.CoCreateInstance(byref(CLSID_FACTORY), None, 1, byref(IID_FACTORY), byref(factory))
        objs.append(factory)
        decoder = _new(objs, factory, 3, path, None, 0x80000000, 0, argtypes=(c_wchar_p, c_void_p, c_uint, c_int))
        frame = _new(objs, decoder, 13, 0, argtypes=(c_uint,))
        w, h = c_uint(), c_uint()
        _call(frame, 3, (POINTER(c_uint), POINTER(c_uint)), byref(w), byref(h))
        orient, taken = 1, None
        try:
            reader = _new(objs, frame, 8)
            orient, taken = _property(reader, 'System.Photo.Orientation') or 1, _property(reader, 'System.Photo.DateTaken')
        except OSError:
            pass  # no metadata
        s = min(1.0, side / max(w.value, h.value))
        tw, th, src = w.value, h.value, frame
        if s < 1:
            tw, th = max(1, round(w.value * s)), max(1, round(h.value * s))
            src = _new(objs, factory, 11)
            _call(src, 8, (c_void_p, c_uint, c_uint, c_int), frame, tw, th, 3)  # Fant: good quality when shrinking
        conv = _new(objs, factory, 10)
        _call(conv, 8, (c_void_p, POINTER(GUID), c_int, c_void_p, c_double, c_int), src, byref(BGR24), 0, None, 0.0, 0)
        stride = (tw * 3 + 3) & ~3
        buf = np.empty((th, stride), np.uint8)
        _call(conv, 7, (c_void_p, c_uint, c_uint, c_void_p), None, stride, buf.size, buf.ctypes.data)
    finally:
        for o in reversed(objs):
            _release(o)
    img = buf[:, :tw * 3].reshape(th, tw, 3)
    W, H = w.value, h.value
    # HEIF stores rotation in the picture itself and the decoder applies it; RAW decoders hand over the sensor's orientation.
    if not path.lower().endswith(tuple(HEIF)) and orient in range(2, 9):
        img = _orient(img, orient)
        if orient >= 5:
            W, H = H, W
    return np.ascontiguousarray(img), W, H, taken
