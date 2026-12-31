"""Check local GuitarSet mono microphone WAVs with same-stem JSON annotations.

Use the jhartquist/guitarset schema (track_id, tempo_bpm, beats_s, notes).
Pass the WAV paths on the command line. No network access or packages needed.
"""
import argparse
import csv
import json
import math
from pathlib import Path
import statistics
import subprocess


def check(path):
    labels = json.loads(path.with_suffix(".json").read_text(encoding="utf-8"))
    exe = Path(__file__).resolve().parents[1] / "AnalysisTests.exe"
    rows = list(csv.reader(subprocess.check_output(
        [str(exe), "--rhythm", str(path)], universal_newlines=True).splitlines()))
    bpm = float(rows[0][1])
    beats = [float(r[1]) for r in rows if r[0] == "beat"]
    actual = labels["beats_s"]
    # One-to-one beat matching in chronological order.
    j, errors = 0, []
    for t in actual:
        while j < len(beats) and beats[j] < t - .070:
            j += 1
        if j < len(beats) and abs(beats[j] - t) <= .070:
            errors.append(1000 * abs(beats[j] - t))
            j += 1

    # String onsets are a proxy. GuitarSet does not label pick direction.
    strokes = [r for r in rows if r[0] == "strum"]
    multi, ordered, agree = 0, 0, 0
    for row in strokes:
        t = float(row[1])
        notes = [n for n in labels["notes"] if t - .025 <= n["onset_s"] < t + .085]
        times = [n["onset_s"] for n in notes]
        strings = [n["string"] for n in notes]
        if len(set(strings)) >= 2:
            multi += 1
        if len(set(strings)) < 3 or max(times) - min(times) < .012:
            continue
        x = [v - statistics.mean(times) for v in times]
        y = [v - statistics.mean(strings) for v in strings]
        corr = sum(a*b for a, b in zip(x, y)) / math.sqrt(sum(a*a for a in x) * sum(b*b for b in y))
        if abs(corr) >= .75:
            ordered += 1
            agree += (corr < 0) == (row[3] == "up")
    return (labels["track_id"], labels["tempo_bpm"], bpm, len(actual), len(beats),
            len(errors), round(statistics.median(errors), 1) if errors else "",
            len(strokes), multi, ordered, agree)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("wavs", type=Path, nargs="+")
    args = parser.parse_args()
    print("track,ref_bpm,bpm,ref_beats,beats,within_70ms,median_ms,strokes,multi_string,ordered,agree")
    for wav in args.wavs:
        print(*check(wav), sep=",")
