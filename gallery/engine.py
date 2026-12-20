"""Finds faces and turns each into a unit vector.

InsightFace (buffalo_sc) is used when it loads; otherwise YuNet + SFace through OpenCV.
Vectors of different engines are never comparable, hence `name`.
"""
import os
import threading

import cv2
import numpy as np
import onnxruntime as ort

DET = 640
MIN_FACE = 24  # fewer pixels than this cannot tell people apart
# Where the 5 landmarks (eyes, nose, mouth corners) land in the 112x112 input both recognisers were trained on.
TEMPLATE = np.array([[38.2946, 51.6963], [73.5318, 51.5014], [56.0252, 71.7366], [41.5493, 92.3655], [70.7299, 92.2041]], np.float32)


class Face:
    __slots__ = ('box', 'kps', 'score', 'emb', 'quality')


def similarity(src, dst):
    """Least-squares scale + rotation + shift that maps src points onto dst, as a 2x3 matrix."""
    sm, dm = src.mean(0), dst.mean(0)
    s, d = src - sm, dst - dm
    var = float((s ** 2).sum())
    a = float((s * d).sum()) / var
    b = float((s[:, 0] * d[:, 1] - s[:, 1] * d[:, 0]).sum()) / var
    rot = np.array([[a, -b], [b, a]], np.float32)
    return np.hstack([rot, (dm - rot @ sm)[:, None]]).astype(np.float32)


def _read(path):
    # Bytes, not a path: OpenCV cannot open files under folders with Hebrew names.
    return np.fromfile(path, np.uint8)


class FaceEngine:
    def __init__(self, model_dir, log=print, force_fallback=False):
        self.insight = False
        self._local = threading.local()
        if not force_fallback:
            try:
                opts = ort.SessionOptions()
                # One thread per call: parallelism comes from analysing several files at once, which scales better.
                opts.intra_op_num_threads = opts.inter_op_num_threads = 1
                opts.log_severity_level = 3
                cpu = ['CPUExecutionProvider']
                self._det = ort.InferenceSession(_read(os.path.join(model_dir, 'det_500m.onnx')).tobytes(), opts, providers=cpu)
                self._rec = ort.InferenceSession(_read(os.path.join(model_dir, 'w600k_mbf.onnx')).tobytes(), opts, providers=cpu)
                self.insight = True
                self._embed(np.zeros((112, 112, 3), np.uint8), [_blank()])  # prove both models run before relying on them
                self.analyze(np.zeros((112, 112, 3), np.uint8))
            except Exception as e:
                self.insight = False
                log(f'InsightFace did not load, using the fallback engine: {e}')
        if not self.insight:
            self._yunet = _read(os.path.join(model_dir, 'yunet.onnx'))
            self._sface = _read(os.path.join(model_dir, 'sface.onnx'))
            self.analyze(np.zeros((112, 112, 3), np.uint8))

    name = property(lambda self: 'insightface' if self.insight else 'sface')
    display_name = property(lambda self: 'InsightFace' if self.insight else 'YuNet + SFace (גיבוי)')

    @property
    def thresholds(self):
        """Cosine needed to join an existing person / for two new groups to be joined.
        Strict on purpose: merging by hand is easy, untangling a wrong merge is not."""
        return (0.38, 0.45) if self.insight else (0.52, 0.60)

    def analyze(self, img):
        """Faces in a BGR image, in its pixel coordinates."""
        return self._insightface(img) if self.insight else self._fallback(img)

    # ---- InsightFace ----

    def _insightface(self, img):
        h, w = img.shape[:2]
        s = min(DET / w, DET / h)
        nw, nh = max(1, int(w * s)), max(1, int(h * s))
        canvas = np.zeros((DET, DET, 3), np.uint8)
        canvas[:nh, :nw] = cv2.resize(img, (nw, nh), interpolation=cv2.INTER_AREA if s < 1 else cv2.INTER_LINEAR)
        blob = cv2.dnn.blobFromImage(canvas, 1 / 128, (DET, DET), (127.5, 127.5, 127.5), swapRB=True)
        out = self._det.run(None, {self._det.get_inputs()[0].name: blob})
        boxes, scores, kpss = [], [], []
        for i, stride in enumerate((8, 16, 32)):
            score = out[i][:, 0]
            keep = np.nonzero(score >= 0.55)[0]
            if not len(keep):
                continue
            n = DET // stride
            # Two anchors per grid cell, cells in row order; each centre is (x, y).
            centres = np.repeat(np.stack(np.mgrid[:n, :n][::-1], -1).reshape(-1, 2) * stride, 2, axis=0)[keep].astype(np.float32)
            dist = out[i + 3][keep] * stride
            boxes.append(np.hstack([centres - dist[:, :2], centres + dist[:, 2:]]))
            scores.append(score[keep])
            kpss.append(centres[:, None, :] + out[i + 6][keep].reshape(-1, 5, 2) * stride)
        if not boxes:
            return []
        faces = self._keep(img, np.vstack(boxes) / s, np.concatenate(scores), np.vstack(kpss) / s)
        if faces:
            crops = [cv2.warpAffine(img, similarity(f.kps, TEMPLATE), (112, 112), borderValue=(0, 0, 0)) for f in faces]
            self._embed_batch(crops, faces)
        return faces

    def _embed(self, img, faces):
        crops = [cv2.warpAffine(img, similarity(f.kps, TEMPLATE), (112, 112)) for f in faces]
        self._embed_batch(crops, faces)

    def _embed_batch(self, crops, faces):
        blob = cv2.dnn.blobFromImages(crops, 1 / 127.5, (112, 112), (127.5, 127.5, 127.5), swapRB=True)
        raw = self._rec.run(None, {self._rec.get_inputs()[0].name: blob})[0]
        for f, e in zip(faces, raw):
            _finish_vector(f, e)

    @staticmethod
    def _keep(img, boxes, scores, kpss):
        """Drops overlapping duplicates and faces too small to recognise."""
        h, w = img.shape[:2]
        xywh = [[float(b[0]), float(b[1]), float(b[2] - b[0]), float(b[3] - b[1])] for b in boxes]
        faces = []
        for i in np.array(cv2.dnn.NMSBoxes(xywh, scores.astype(float).tolist(), 0.0, 0.4)).flatten():
            x1, y1, x2, y2 = np.clip(boxes[i], 0, [w, h, w, h])
            if min(x2 - x1, y2 - y1) < MIN_FACE:
                continue
            f = Face()
            f.box, f.kps, f.score = (float(x1), float(y1), float(x2 - x1), float(y2 - y1)), kpss[i].astype(np.float32), float(scores[i])
            faces.append(f)
        return faces

    # ---- YuNet + SFace ----

    def _cv(self):
        # OpenCV's network objects are not thread-safe: one pair per worker thread.
        loc = self._local
        if not hasattr(loc, 'det'):
            empty = np.array([], np.uint8)
            loc.det = cv2.FaceDetectorYN.create('onnx', self._yunet, empty, (320, 320), 0.7, 0.3, 5000)
            loc.rec = cv2.FaceRecognizerSF.create('onnx', self._sface, empty)
        return loc.det, loc.rec

    def _fallback(self, img):
        det, rec = self._cv()
        h, w = img.shape[:2]
        s = min(1.0, DET / max(w, h))
        small = cv2.resize(img, (max(1, int(w * s)), max(1, int(h * s))), interpolation=cv2.INTER_AREA) if s < 1 else img
        det.setInputSize((small.shape[1], small.shape[0]))
        rows = det.detect(small)[1]
        faces = []
        for row in rows if rows is not None else []:
            row = row.copy()
            row[:14] /= s
            x, y, bw, bh = np.clip(row[:4], 0, None)
            bw, bh = min(bw, w - x), min(bh, h - y)
            if min(bw, bh) < MIN_FACE:
                continue
            f = Face()
            f.box, f.kps, f.score = (float(x), float(y), float(bw), float(bh)), row[4:14].reshape(5, 2), float(row[14])
            _finish_vector(f, rec.feature(rec.alignCrop(img, row)).flatten())
            faces.append(f)
        return faces


def _finish_vector(f, e):
    # Sharp, frontal faces tend to give a longer raw vector, so its length doubles as a quality score.
    n = float(np.linalg.norm(e))
    f.quality = n
    f.emb = (e / n if n > 0 else e).astype(np.float32)


def _blank():
    f = Face()
    f.kps = TEMPLATE
    return f
