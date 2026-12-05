#!/usr/bin/env python3
# VERSION: 1
"""
transcribe_words.py - word-level transcription helper for AutoCaptions.cs

Runs faster-whisper (local, offline after the first model download) on one
audio file and writes every recognised word with its start/end time to a
tab-separated file:

    <start_seconds>\t<end_seconds>\t<word>

The VEGAS script does the caption timing/line-breaking from that file, so you
can re-tune caption style instantly without re-transcribing.

Progress is reported on stdout as lines the VEGAS script understands:
    STATUS <text>          human-readable stage
    LANGUAGE <code> <p>    detected language and confidence
    PROGRESS <0-100>       rough percent complete
    DONE <word_count>      finished OK

Exit codes: 0 ok, 2 bad arguments / unreadable audio, 3 faster-whisper not
installed, 4 transcription failed.

Requirements:  python -m pip install faster-whisper
"""

import argparse
import os
import sys


def say(kind, text=""):
    print(("%s %s" % (kind, text)).rstrip(), flush=True)


def clean_word(text):
    # collapse all whitespace (including tabs/newlines) so the TSV stays valid
    return " ".join(str(text).split())


def words_from_segment(seg):
    """Yield (start, end, text, probability) for one segment, falling back to
    an even split of the segment text if the model gave no word timings."""
    words = getattr(seg, "words", None)
    if words:
        for w in words:
            text = clean_word(w.word)
            if text:
                prob = getattr(w, "probability", None)
                yield float(w.start), float(w.end), text, (1.0 if prob is None else float(prob))
        return
    tokens = clean_word(seg.text).split(" ")
    tokens = [t for t in tokens if t]
    if not tokens:
        return
    start, end = float(seg.start), float(seg.end)
    step = (end - start) / len(tokens)
    # No per-word confidence available in this fallback path; use the
    # segment's own average log-probability, converted to a rough 0-1 scale.
    avg_logprob = getattr(seg, "avg_logprob", 0.0) or 0.0
    approx_conf = max(0.0, min(1.0, 1.0 + avg_logprob))
    for i, t in enumerate(tokens):
        yield start + i * step, start + (i + 1) * step, t, approx_conf


def is_probably_hallucination(seg):
    # Whisper sometimes invents text ("Thanks for watching!") over silence or
    # noise. Segments the model itself flags as very likely non-speech AND
    # low-confidence are dropped; ordinary quiet speech is not affected.
    nsp = getattr(seg, "no_speech_prob", 0.0) or 0.0
    lp = getattr(seg, "avg_logprob", 0.0) or 0.0
    return nsp > 0.85 and lp < -1.0


def is_cuda_related_error(exc):
    # Deliberately specific: real CUDA/cuDNN load failures name a specific
    # library or a recognizable CUDA runtime phrase. Generic words like
    # "gpu" or "cuda" alone are too easy to false-match against unrelated
    # error text (confirmed by testing: an unrelated error that merely
    # mentioned "GPUs" in passing was wrongly caught by an earlier, looser
    # version of this check).
    text = str(exc).lower()
    signatures = (
        "cublas", "cudnn", "cutensor", "libcudart", "nvcuda", "cuda_error",
        "cuda driver", "cuda runtime", "no cuda-capable device", "cuda error",
    )
    return any(sig in text for sig in signatures)


def run_transcription(model_cls, model_name, device, compute_type, audio, language, beam_size, no_vad, prompt):
    """Loads the model and fully consumes the transcription generator,
    reporting progress via say(). Raises on failure (caller decides whether
    to retry on a different device)."""
    say("STATUS", "Loading model '%s' (the first run downloads it - this can take a few minutes)..." % model_name)
    model = model_cls(model_name, device=device, compute_type=compute_type)

    say("STATUS", "Transcribing...")
    segments, info = model.transcribe(
        audio,
        language=language,
        beam_size=beam_size,
        word_timestamps=True,
        vad_filter=not no_vad,
        condition_on_previous_text=False,  # avoids repetition loops on long files
        initial_prompt=prompt,
    )

    total = float(getattr(info, "duration", 0.0) or 0.0)
    out_words = []
    last_pct = -1
    for seg in segments:  # generator: transcription happens as we iterate
        if not is_probably_hallucination(seg):
            out_words.extend(words_from_segment(seg))
        if total > 0:
            pct = min(99, int(float(seg.end) / total * 100.0))
            if pct != last_pct:
                last_pct = pct
                say("PROGRESS", str(pct))
    return out_words, info


def main(argv=None):
    ap = argparse.ArgumentParser(description="Word-level transcription for AutoCaptions")
    ap.add_argument("--audio")
    ap.add_argument("--out")
    ap.add_argument("--model", default="small")
    ap.add_argument("--language", default="auto", help="'auto' or a language code such as en, es, de")
    ap.add_argument("--device", default="auto", help="auto, cpu or cuda")
    ap.add_argument("--compute-type", default="auto")
    ap.add_argument("--beam-size", type=int, default=5)
    ap.add_argument("--no-vad", action="store_true", help="disable voice-activity filtering")
    ap.add_argument("--prompt-file", default="", help="UTF-8 text file with names/jargon to bias recognition")
    ap.add_argument("--check", action="store_true", help="only verify faster-whisper can be imported")
    args = ap.parse_args(argv)

    try:
        from faster_whisper import WhisperModel
    except ImportError:
        sys.stderr.write("ERROR faster-whisper is not installed. Run:  python -m pip install faster-whisper\n")
        return 3

    if args.check:
        say("OK")
        return 0

    if not args.audio or not args.out:
        sys.stderr.write("ERROR --audio and --out are required\n")
        return 2
    if not os.path.isfile(args.audio):
        sys.stderr.write("ERROR audio file not found: %s\n" % args.audio)
        return 2

    prompt = None
    if args.prompt_file and os.path.isfile(args.prompt_file):
        with open(args.prompt_file, "r", encoding="utf-8-sig") as f:
            prompt = f.read().strip() or None

    language = None if args.language.strip().lower() in ("", "auto") else args.language.strip().lower()
    device = args.device.strip().lower() or "auto"

    try:
        try:
            out_words, info = run_transcription(WhisperModel, args.model, device, args.compute_type,
                                                  args.audio, language, args.beam_size, args.no_vad, prompt)
        except Exception as exc:
            # A GPU that can't actually be used (missing CUDA/cuDNN DLLs is the
            # common case) shouldn't be a dead end when the person didn't
            # explicitly ask for CPU - fall back once and keep going.
            if device != "cpu" and is_cuda_related_error(exc):
                first_line = str(exc).strip().splitlines()[0][:120] if str(exc).strip() else "GPU error"
                say("STATUS", "GPU acceleration unavailable (%s) - falling back to CPU..." % first_line)
                out_words, info = run_transcription(WhisperModel, args.model, "cpu", args.compute_type,
                                                      args.audio, language, args.beam_size, args.no_vad, prompt)
            else:
                raise

        say("LANGUAGE", "%s %.2f" % (info.language, info.language_probability))

        out_dir = os.path.dirname(os.path.abspath(args.out))
        os.makedirs(out_dir, exist_ok=True)
        with open(args.out, "w", encoding="utf-8", newline="\n") as f:
            for start, end, text, confidence in out_words:
                f.write("%.3f\t%.3f\t%.3f\t%s\n" % (start, max(end, start), confidence, text))

        say("PROGRESS", "100")
        say("DONE", str(len(out_words)))
        return 0
    except Exception as exc:  # noqa: BLE001 - report anything to the VEGAS script
        sys.stderr.write("ERROR transcription failed: %s\n" % exc)
        return 4


if __name__ == "__main__":
    sys.exit(main())
