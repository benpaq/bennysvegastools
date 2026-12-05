"""
FaceTrack helper for Benny's VEGAS Tools.

Reads a video, finds the main face over a time range, and plans where a
fixed-size crop window should sit. The window holds still while the face is
inside a central "deadzone" and eases to recenter only when the face has
clearly left it. Output is a small JSON file of keyframes that the VEGAS
script turns into Pan/Crop keyframes.

All positions in the output are in the coordinate space given by
--frame-w/--frame-h (the media size VEGAS reports), so the VEGAS side does no
scaling. Times are media times in seconds.

Progress is printed to stdout as "PROGRESS <0..1>" lines; errors as
"ERROR <text>" with a non-zero exit code.
"""
import argparse
import json
import os
import sys

import cv2
import numpy as np


# ---------------------------------------------------------------- detection

def _resource_dir():
    # Works both as a plain script and inside a PyInstaller bundle.
    if getattr(sys, "frozen", False):
        return getattr(sys, "_MEIPASS", os.path.dirname(sys.executable))
    return os.path.dirname(os.path.abspath(__file__))


class FaceDetector:
    """YuNet (OpenCV DNN) when the model file is present, Haar cascade otherwise."""

    def __init__(self, model_path=None, min_score=0.6):
        self.kind = None
        path = model_path or os.path.join(_resource_dir(), "face_detection_yunet_2023mar.onnx")
        if os.path.isfile(path) and hasattr(cv2, "FaceDetectorYN"):
            self.yunet = cv2.FaceDetectorYN.create(path, "", (320, 320), min_score, 0.3, 50)
            self.kind = "yunet"
            self._size = None
        else:
            cascade = os.path.join(cv2.data.haarcascades, "haarcascade_frontalface_default.xml")
            self.haar = cv2.CascadeClassifier(cascade)
            if self.haar.empty():
                raise RuntimeError("No face model found (YuNet .onnx missing and Haar cascade failed to load)")
            self.kind = "haar"

    def detect(self, img):
        """Return list of (cx, cy, w, h, score) in img pixel coords."""
        h, w = img.shape[:2]
        out = []
        if self.kind == "yunet":
            if self._size != (w, h):
                self.yunet.setInputSize((w, h))
                self._size = (w, h)
            _, faces = self.yunet.detect(img)
            if faces is not None:
                for f in faces:
                    x, y, fw, fh = f[:4]
                    out.append((x + fw / 2, y + fh / 2, fw, fh, float(f[14])))
        else:
            gray = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)
            rects = self.haar.detectMultiScale(gray, 1.1, 5, minSize=(max(24, h // 20),) * 2)
            for (x, y, fw, fh) in rects:
                out.append((x + fw / 2, y + fh / 2, fw, fh, 1.0))
        return out


def scan_video(path, start, end, sample_fps, frame_w, frame_h, detector,
               detect_width=960, min_face=0.04, progress=None):
    """Sample frames in [start, end] and return a list of (t, face_or_None)."""
    cap = cv2.VideoCapture(path)
    if not cap.isOpened():
        raise RuntimeError("Could not open video: %s" % path)
    vw = cap.get(cv2.CAP_PROP_FRAME_WIDTH) or frame_w
    vh = cap.get(cv2.CAP_PROP_FRAME_HEIGHT) or frame_h
    fps = cap.get(cv2.CAP_PROP_FPS) or 30.0

    # Map decoded pixels -> VEGAS media pixels.
    sx, sy = frame_w / vw, frame_h / vh
    scale = min(1.0, detect_width / vw)

    if start > 0:
        cap.set(cv2.CAP_PROP_POS_MSEC, start * 1000.0)

    step = 1.0 / sample_fps
    next_t = start
    samples = []
    prev = None
    frame_idx = 0
    span = max(1e-6, end - start)
    while True:
        if not cap.grab():
            break
        t = cap.get(cv2.CAP_PROP_POS_MSEC) / 1000.0
        if t <= 0 and frame_idx > 0:  # some backends don't report time
            t = start + frame_idx / fps
        frame_idx += 1
        if t < next_t - 0.5 / fps:
            continue
        if t > end + 1e-3:
            break
        ok, img = cap.retrieve()
        if not ok:
            break
        if scale < 1.0:
            img = cv2.resize(img, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA)
        faces = [(cx / scale * sx, cy / scale * sy, fw / scale * sx, fh / scale * sy, s)
                 for (cx, cy, fw, fh, s) in detector.detect(img)]
        faces = [f for f in faces if f[3] >= min_face * frame_h]
        face = pick_face(faces, prev, frame_h)
        if face is not None:
            prev = face
        samples.append((t, face))
        next_t += step
        while next_t < t:  # catch up if the source fps is lower than sample fps
            next_t += step
        if progress:
            progress(min(1.0, (t - start) / span))
    cap.release()
    return samples


def pick_face(faces, prev, frame_h):
    """Choose the face to follow: biggest at first, then the one nearest the previous pick."""
    if not faces:
        return None
    if prev is None:
        return max(faces, key=lambda f: f[2] * f[3] * f[4])

    def cost(f):
        d = np.hypot(f[0] - prev[0], f[1] - prev[1]) / frame_h
        size = (f[2] * f[3]) / max(1.0, prev[2] * prev[3])
        return d - 0.15 * min(size, 2.0) - 0.2 * f[4]

    return min(faces, key=cost)


# ---------------------------------------------------------------- planning

def smooth_track(samples, max_gap=1.0, median_n=5):
    """Fill short detection gaps and median-filter the face centre.

    Returns (times, xs, ys, valid) numpy arrays.
    """
    t = np.array([s[0] for s in samples], dtype=float)
    x = np.array([s[1][0] if s[1] else np.nan for s in samples])
    y = np.array([s[1][1] if s[1] else np.nan for s in samples])
    good = ~np.isnan(x)
    valid = good.copy()
    if good.any():
        # Interpolate gaps up to max_gap seconds; longer gaps stay invalid (camera holds).
        gi = np.flatnonzero(good)
        xi = np.interp(t, t[gi], x[gi])
        yi = np.interp(t, t[gi], y[gi])
        for a, b in zip(gi[:-1], gi[1:]):
            if b - a > 1 and t[b] - t[a] <= max_gap:
                valid[a + 1:b] = True
        lead, tail = gi[0], gi[-1]
        valid[:lead] = False
        valid[tail + 1:] = False
        x, y = xi, yi
    # Centred running median: offline, so it adds no lag and removes single-frame blips.
    k = median_n // 2
    xs, ys = x.copy(), y.copy()
    for i in range(len(t)):
        a, b = max(0, i - k), min(len(t), i + k + 1)
        m = valid[a:b]
        if m.any():
            xs[i] = np.median(x[a:b][m])
            ys[i] = np.median(y[a:b][m])
    return t, xs, ys, valid


def plan_moves(t, fx, fy, valid, frame_w, frame_h, win_w, win_h, init_cx, init_cy,
               deadzone=0.5, react=0.3, recenter=1.0, face_y=0.4,
               min_move=0.35, max_move=1.2, lookahead=0.5, chain_gap=0.8):
    """Simulate a lazy camera. Returns keyframes [{t, cx, cy, type}]."""
    move_x = win_w < frame_w - 1
    move_y = win_h < frame_h - 1

    def clamp(cx, cy):
        cx = min(max(cx, win_w / 2), frame_w - win_w / 2) if move_x else frame_w / 2 if win_w >= frame_w else cx
        cy = min(max(cy, win_h / 2), frame_h - win_h / 2) if move_y else frame_h / 2 if win_h >= frame_h else cy
        return cx, cy

    cx, cy = clamp(init_cx, init_cy)
    # Deadzone half-sizes: face centre may roam inside this box without moving the camera.
    dz_x = win_w * deadzone / 2
    dz_y = win_h * deadzone / 2
    # Where the face should sit inside the window after a recenter (y slightly above middle).
    aim_dy = (face_y - 0.5) * win_h

    def outside(i, cx, cy):
        if not valid[i]:
            return False
        ox = move_x and abs(fx[i] - cx) > dz_x
        oy = move_y and abs(fy[i] - (cy + aim_dy)) > dz_y
        return ox or oy

    def face_at(t0, t1):
        m = valid & (t >= t0) & (t <= t1)
        if not m.any():
            j = int(np.clip(np.searchsorted(t, t0), 0, len(t) - 1))
            return fx[j], fy[j]
        return float(np.median(fx[m])), float(np.median(fy[m]))

    kfs = [{"t": float(t[0]) if len(t) else 0.0, "cx": cx, "cy": cy, "type": "hold"}]
    n = len(t)
    i = 0
    while i < n:
        if not outside(i, cx, cy):
            i += 1
            continue
        # Face is outside the deadzone. Only react if it stays out for `react` seconds.
        j = i
        while j < n and (outside(j, cx, cy) or not valid[j]) and t[j] - t[i] < react:
            j += 1
        if j < n and t[j] - t[i] < react:
            i = j + 1  # came back on its own: ignore the blip
            continue
        t0 = t[i]
        # Estimate the move length, then aim where the face will be when we arrive.
        guess_x, guess_y = face_at(t0, t0 + lookahead)
        dist = np.hypot((guess_x - cx) if move_x else 0, (guess_y - aim_dy - cy) if move_y else 0)
        dur = float(np.clip(min_move + (max_move - min_move) * dist / max(win_w, 1), min_move, max_move))
        ax, ay = face_at(t0 + dur * 0.5, t0 + dur + lookahead * 0.5)
        tx = cx + (ax - cx) * recenter if move_x else cx
        ty = cy + (ay - aim_dy - cy) * recenter if move_y else cy
        tx, ty = clamp(tx, ty)
        if abs(tx - cx) < 1 and abs(ty - cy) < 1:
            i += 1  # pinned against the frame edge already
            continue
        kfs.append({"t": float(t0), "cx": cx, "cy": cy, "type": "smooth"})
        kfs.append({"t": float(t0 + dur), "cx": tx, "cy": ty, "type": "hold"})
        cx, cy = tx, ty
        i = int(np.searchsorted(t, t0 + dur))
    return merge_chained(kfs, chain_gap)


def merge_chained(kfs, chain_gap):
    """When one move ends and the next starts right away in the same direction
    (someone walking across the frame), drop the pause between them so the
    camera glides through instead of stepping."""
    out = list(kfs)
    k = 1
    while k + 3 < len(out):
        start, end, nxt_start, nxt_end = out[k], out[k + 1], out[k + 2], out[k + 3]
        if (end["type"] == "hold" and nxt_start["type"] == "smooth"
                and nxt_start["t"] - end["t"] <= chain_gap):
            d1 = (end["cx"] - start["cx"], end["cy"] - start["cy"])
            d2 = (nxt_end["cx"] - end["cx"], nxt_end["cy"] - end["cy"])
            if d1[0] * d2[0] + d1[1] * d2[1] > 0:  # same direction
                end["type"] = "smooth"
                del out[k + 2]
                continue
        k += 1
    return out


# ---------------------------------------------------------------- main

def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--input", required=True)
    p.add_argument("--out", required=True)
    p.add_argument("--start", type=float, default=0.0, help="media start time (s)")
    p.add_argument("--end", type=float, default=1e9, help="media end time (s)")
    p.add_argument("--frame-w", type=float, required=True)
    p.add_argument("--frame-h", type=float, required=True)
    p.add_argument("--win-w", type=float, required=True)
    p.add_argument("--win-h", type=float, required=True)
    p.add_argument("--init-cx", type=float, default=None)
    p.add_argument("--init-cy", type=float, default=None)
    p.add_argument("--sample-fps", type=float, default=8.0)
    p.add_argument("--deadzone", type=float, default=0.5, help="fraction of window the face may roam (0-1)")
    p.add_argument("--react", type=float, default=0.3, help="seconds the face must stay out before moving")
    p.add_argument("--recenter", type=float, default=1.0, help="1 = fully recenter, 0.5 = halfway")
    p.add_argument("--face-y", type=float, default=0.4, help="vertical face position in window (only if window shorter than frame)")
    p.add_argument("--min-move", type=float, default=0.35)
    p.add_argument("--max-move", type=float, default=1.2)
    p.add_argument("--chain-gap", type=float, default=0.8, help="merge back-to-back moves closer than this (s)")
    p.add_argument("--model", default=None)
    a = p.parse_args(argv)

    def progress(f):
        print("PROGRESS %.3f" % f, flush=True)

    try:
        det = FaceDetector(a.model)
        print("DETECTOR %s" % det.kind, flush=True)
        samples = scan_video(a.input, a.start, a.end, a.sample_fps, a.frame_w, a.frame_h, det,
                             progress=progress)
        if not samples:
            raise RuntimeError("No frames could be read in the selected range")
        t, fx, fy, valid = smooth_track(samples)
        found = int(sum(1 for s in samples if s[1]))
        init_cx = a.init_cx if a.init_cx is not None else a.frame_w / 2
        init_cy = a.init_cy if a.init_cy is not None else a.frame_h / 2
        kfs = plan_moves(t, fx, fy, valid, a.frame_w, a.frame_h, a.win_w, a.win_h, init_cx, init_cy,
                         deadzone=a.deadzone, react=a.react, recenter=a.recenter, face_y=a.face_y,
                         min_move=a.min_move, max_move=a.max_move, chain_gap=a.chain_gap)
        result = {
            "detector": det.kind,
            "samples": len(samples),
            "faces_found": found,
            "keyframes": kfs,
            "track": [[float(a_), (float(b) if v else None), (float(c) if v else None)]
                      for a_, b, c, v in zip(t, fx, fy, valid)],
        }
        with open(a.out, "w") as f:
            json.dump(result, f)
        for k in kfs:  # line format the VEGAS script reads (no JSON parser needed in .NET 4.8)
            print("KF %.4f %.2f %.2f %s" % (k["t"], k["cx"], k["cy"], k["type"]), flush=True)
        print("DONE %d keyframes, face found in %d/%d samples" % (len(kfs), found, len(samples)), flush=True)
        return 0
    except Exception as e:  # report cleanly to the VEGAS script
        print("ERROR %s" % e, flush=True)
        return 1


if __name__ == "__main__":
    sys.exit(main())
