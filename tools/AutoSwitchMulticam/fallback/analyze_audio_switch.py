#!/usr/bin/env python3
"""
analyze_audio_switch.py

Analyzes one WAV file per camera (all time-aligned to the same start point on
your VEGAS timeline) and decides, over time, which camera's mic is loudest.
Outputs a simple CSV switch list that the companion VEGAS script
(AutoSwitchMulticam.cs) reads to actually perform the multicam cuts.

WHY THIS EXISTS SEPARATELY FROM THE VEGAS SCRIPT:
VEGAS Pro's scripting API (ScriptPortal.Vegas) is a UI-automation API for
manipulating tracks/events/takes. It does not expose raw PCM sample data, so
"volume" can't be measured from inside a .cs script. This script does the
signal analysis; the .cs script does the timeline editing.

REQUIREMENTS
    pip install numpy

INPUT
    One 16-bit PCM WAV file per camera angle, all starting at the same
    timeline position (e.g. render/export each camera's audio track from
    VEGAS using "Render As" -> WAV, using the same time selection for all of
    them). Files do not need to be the same length; the shortest one bounds
    the analysis.

USAGE
    python analyze_audio_switch.py \
        --inputs cam0_audio.wav cam1_audio.wav cam2_audio.wav \
        --window 0.5 --hysteresis-db 3 --min-hold 1.5 \
        --output switches.csv

    Camera indices in the output correspond to the order files are listed in
    --inputs (0, 1, 2, ...). Make sure that order matches the take order on
    your multicam track in VEGAS (Take 0, Take 1, Take 2, ...).

OUTPUT
    A CSV file with two columns: time_seconds,camera_index
    One row per switch (not one row per window) — i.e. it's already
    compressed to just the moments the active camera should change.
"""

import argparse
import csv
import math
import sys
import wave

import numpy as np


def load_wav_mono(path):
    """Load a WAV file and return (samples as float32 in [-1, 1], sample_rate)."""
    with wave.open(path, "rb") as wf:
        n_channels = wf.getnchannels()
        sampwidth = wf.getsampwidth()
        framerate = wf.getframerate()
        n_frames = wf.getnframes()
        raw = wf.readframes(n_frames)

    if sampwidth == 2:
        dtype = np.int16
        max_val = 32768.0
    elif sampwidth == 1:
        dtype = np.uint8
        max_val = 128.0
    elif sampwidth == 4:
        dtype = np.int32
        max_val = 2147483648.0
    else:
        raise ValueError(
            f"{path}: unsupported sample width {sampwidth * 8}-bit. "
            "Please export as 16-bit PCM WAV."
        )

    data = np.frombuffer(raw, dtype=dtype).astype(np.float32)
    if sampwidth == 1:
        data = data - 128.0  # uint8 WAV is offset-encoded

    if n_channels > 1:
        data = data.reshape(-1, n_channels).mean(axis=1)  # mixdown to mono

    data = data / max_val
    return data, framerate


def rms_db_windows(samples, sample_rate, window_seconds):
    """Return array of RMS dBFS values, one per window."""
    win = max(1, int(round(window_seconds * sample_rate)))
    n_windows = len(samples) // win
    if n_windows == 0:
        return np.array([])
    trimmed = samples[: n_windows * win].reshape(n_windows, win)
    rms = np.sqrt(np.mean(np.square(trimmed), axis=1))
    with np.errstate(divide="ignore"):
        db = 20.0 * np.log10(np.maximum(rms, 1e-9))
    return db


def decide_switches(db_matrix, window_seconds, hysteresis_db, min_hold_seconds, silence_floor_db,
                     lead_seconds=0.0, sustain_seconds=0.0):
    """
    db_matrix: shape (n_cameras, n_windows), dBFS per camera per window.
    lead_seconds: pull each switch this many seconds earlier than the moment
        the volume actually crosses the threshold. Editors typically cut to
        a speaker slightly before they start talking rather than exactly
        on it, since audio always lags the visual "tell" (in-breath, turning
        to speak, etc). 0.2-0.4s is a natural range; don't go so large that
        it eats into the previous speaker's last word.
    sustain_seconds: click/keystroke guard. A candidate camera must stay the
        loudest for at least this many seconds (consecutive windows) before
        it's allowed to take over. A one-off mouse click or keyboard clack
        is loud for one window and then drops back to baseline, so it fails
        this test; real speech doesn't. 0.15-0.3s (roughly 1-2x your window
        size) is usually enough to reject clicks without adding noticeable
        lag to real speaker changes.
    Returns list of (time_seconds, camera_index) switch points, sorted and
    guaranteed strictly increasing in time.
    """
    n_cameras, n_windows = db_matrix.shape
    min_hold_windows = max(1, int(round(min_hold_seconds / window_seconds)))
    sustain_windows = max(2, int(math.ceil(sustain_seconds / window_seconds))) if sustain_seconds > 0 else 1

    raw_switches = []  # (window_index, camera_index)
    current_cam = None
    windows_since_switch = 0
    pending_candidate = None
    pending_count = 0

    for w in range(n_windows):
        levels = db_matrix[:, w]
        candidate = int(np.argmax(levels))
        candidate_level = levels[candidate]

        if current_cam is None:
            # Pick the initial camera regardless of hysteresis/sustain,
            # unless everything is silence, in which case default to camera 0.
            current_cam = candidate if candidate_level > silence_floor_db else 0
            raw_switches.append((0, current_cam))
            windows_since_switch = 0
            pending_candidate = None
            pending_count = 0
            continue

        windows_since_switch += 1

        if candidate == current_cam:
            pending_candidate = None
            pending_count = 0
            continue

        # Track how many consecutive windows this same candidate has been
        # winning. A single-window spike (click, keystroke) never builds up
        # a streak because the next window falls back to whoever's actually
        # talking.
        if candidate == pending_candidate:
            pending_count += 1
        else:
            pending_candidate = candidate
            pending_count = 1

        current_level = levels[current_cam]
        loud_enough = candidate_level > silence_floor_db
        clearly_louder = (candidate_level - current_level) >= hysteresis_db
        held_long_enough = windows_since_switch >= min_hold_windows
        sustained_enough = pending_count >= sustain_windows

        if loud_enough and clearly_louder and held_long_enough and sustained_enough:
            raw_switches.append((w, candidate))
            current_cam = candidate
            windows_since_switch = 0
            pending_candidate = None
            pending_count = 0

    # Convert to seconds and pull each switch (except the very first, which
    # is already at t=0) earlier by lead_seconds, without letting switches
    # collide or go negative.
    switches = []
    last_time = None
    for i, (w, cam) in enumerate(raw_switches):
        t = w * window_seconds
        if i > 0:
            t -= lead_seconds
        t = max(0.0, t)
        if last_time is not None and t <= last_time:
            t = last_time + 0.01
        switches.append((t, cam))
        last_time = t

    # Final safety net: guarantee no resulting segment is shorter than
    # min_hold_seconds, full stop. The window-by-window logic above already
    # tries to enforce this, but the pre-roll shift treats the very first
    # switch differently from the rest (deliberately not shifted), which
    # can compress just that one boundary — and this catches any other
    # edge case too, rather than trying to enumerate them all. A switch
    # that would produce a too-short segment is dropped entirely.
    if len(switches) > 1:
        filtered = [switches[0]]
        for t, cam in switches[1:]:
            if t - filtered[-1][0] < min_hold_seconds:
                continue
            filtered.append((t, cam))
        switches = filtered

    # The check above only guards gaps BETWEEN switches - it never checked
    # the very last segment, which runs from the final switch to the end
    # of the analyzed range rather than to a "next switch". That's a real,
    # confirmed gap (verified via fuzz testing): if the last speaker change
    # happens shortly before the range ends, that final segment could be
    # shorter than min_hold_seconds with nothing catching it. Trim
    # trailing switches until the final segment is long enough too
    # (falling back to whichever camera was active before it).
    total_duration = n_windows * window_seconds
    while len(switches) > 1:
        last_gap = total_duration - switches[-1][0]
        if last_gap < min_hold_seconds:
            switches.pop()
        else:
            break

    return switches


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--inputs", nargs="+", required=True,
                     help="WAV files, one per camera, in take order (cam0 cam1 cam2 ...)")
    ap.add_argument("--window", type=float, default=0.5,
                     help="Analysis window size in seconds (default: 0.5)")
    ap.add_argument("--hysteresis-db", type=float, default=3.0,
                     help="Required dB margin for a new camera to take over (default: 3.0)")
    ap.add_argument("--min-hold", type=float, default=1.5,
                     help="Minimum seconds to hold a camera before switching again (default: 1.5)")
    ap.add_argument("--silence-floor-db", type=float, default=-50.0,
                     help="Below this dBFS, a track is treated as silent and won't be switched to (default: -50)")
    ap.add_argument("--lead-time", type=float, default=0.0,
                     help="Seconds to pull each cut earlier than the volume trigger, so the cut lands just "
                          "before the new speaker starts talking rather than on top of it (default: 0.0)")
    ap.add_argument("--sustain-time", type=float, default=0.15,
                     help="Click/keystroke guard: seconds a candidate camera must stay loudest before it "
                          "takes over, so a single mouse click or keystroke can't trigger a switch on its "
                          "own (default: 0.15). Set to 0 to disable.")
    ap.add_argument("--output", default="switches.csv", help="Output CSV path")
    args = ap.parse_args()

    if len(args.inputs) < 2:
        print("Need at least 2 input WAV files (one per camera).", file=sys.stderr)
        sys.exit(1)

    print(f"Loading {len(args.inputs)} audio files...")
    all_db = []
    sample_rate_ref = None
    for path in args.inputs:
        samples, sr = load_wav_mono(path)
        if sample_rate_ref is None:
            sample_rate_ref = sr
        elif sr != sample_rate_ref:
            print(f"WARNING: {path} sample rate {sr} differs from first file's {sample_rate_ref}. "
                  "Continuing, but check your exports match.", file=sys.stderr)
        db = rms_db_windows(samples, sr, args.window)
        all_db.append(db)

    min_len = min(len(d) for d in all_db)
    if min_len == 0:
        print("One or more input files produced zero analysis windows (too short?).", file=sys.stderr)
        sys.exit(1)
    db_matrix = np.stack([d[:min_len] for d in all_db], axis=0)

    switches = decide_switches(
        db_matrix,
        window_seconds=args.window,
        hysteresis_db=args.hysteresis_db,
        min_hold_seconds=args.min_hold,
        silence_floor_db=args.silence_floor_db,
        lead_seconds=args.lead_time,
        sustain_seconds=args.sustain_time,
    )

    with open(args.output, "w", newline="") as f:
        writer = csv.writer(f)
        writer.writerow(["time_seconds", "camera_index"])
        for t, cam in switches:
            writer.writerow([f"{t:.3f}", cam])

    print(f"Wrote {len(switches)} switch points to {args.output}")
    print("Camera index -> input file:")
    for i, path in enumerate(args.inputs):
        print(f"  {i}: {path}")


if __name__ == "__main__":
    main()
