"""Generate a short block-letter job for the arm's measured drawing area."""

import argparse
import json
import math
from pathlib import Path

import cv2
import numpy as np

from scan_drawing import write_image, write_json


HEIGHT_MM = 20
LETTER_PITCH_MM = 16
FONT = json.loads(Path(__file__).with_name("alphabet.json").read_text(encoding="utf-8"))
LETTERS = FONT["letters"]
LETTER_ADVANCES = FONT["advance_mm"]


def text_strokes(word):
    word = word.replace(",", "").strip().upper()
    if not word or any(letter not in LETTERS and letter != " " for letter in word):
        raise ValueError("Enter letters A through Z, spaces, or commas.")
    strokes = []
    left = 0
    for letter in word:
        strokes.extend([(x + left, y) for x, y in stroke] for stroke in LETTERS.get(letter, ()))
        left += LETTER_ADVANCES.get(letter, LETTER_PITCH_MM)
    return strokes


def sample_stroke(stroke):
    yield stroke[0]
    for (x0, y0), (x1, y1) in zip(stroke, stroke[1:]):
        steps = max(1, math.ceil(math.hypot(x1 - x0, y1 - y0) / 2))
        for step in range(1, steps + 1):
            yield x0 + (x1 - x0) * step / steps, y0 + (y1 - y0) * step / steps


def pulse_paths(strokes, profile, start_at_contact=False):
    contact = profile["first_contact_us"]
    gain = np.asarray(profile["us_per_mm"], dtype=float)
    lift = profile["lift_offsets_us"]
    limits = np.asarray(profile["joint_limits_us"], dtype=float)
    press = profile.get("ink_shoulder_press_us", 0)
    if (len(contact) != 6 or contact[-1] != 0 or not all(type(value) is int and value % 5 == 0 for value in contact)
            or gain.shape != (4,) or not np.isfinite(gain).all()
            or limits.shape != (5, 2) or not np.isfinite(limits).all() or (limits[:, 0] > limits[:, 1]).any()
            or len(lift) != 2 or not all(type(value) is int and value % 5 == 0 for value in lift)
            or lift[0] <= 0 or lift[1] >= 0 or type(press) is not int or press < 0 or press % 5):
        raise ValueError("Provide the confirmed six-channel contact, measured motion gains, joint limits and lift offsets.")

    rows = profile.get("contact_rows_us")
    if rows is not None:
        rows = np.asarray(rows, dtype=float)
        if (rows.ndim != 2 or rows.shape[0] < 2 or rows.shape[1] != 4 or not np.isfinite(rows).all()
                or (np.diff(rows[:, 0]) <= 0).any() or rows[0, 0] > 0 or rows[-1, 0] < HEIGHT_MM):
            raise ValueError("Contact rows must cover the full lettering height in increasing paper Y order.")
        center = [np.interp(HEIGHT_MM / 2, rows[:, 0], joint) for joint in rows[:, 1:].T]
        if (5 * np.rint(np.asarray(center) / 5)).tolist() != contact[1:4]:
            raise ValueError("The midpoint of the contact rows must match the first contact pose.")

    def at(x, y, raised, apply_press=True):
        delta_y = y - HEIGHT_MM / 2
        base = contact[0] + gain[0] * x
        joints = (np.asarray(contact[1:4]) + gain[1:] * delta_y if rows is None else
                  [np.interp(y, rows[:, 0], joint) for joint in rows[:, 1:].T])
        pose = (5 * np.rint(np.r_[base, joints] / 5)).astype(int).tolist()
        if raised:
            pose[1] += lift[0]
            pose[3] += lift[1]
        elif apply_press:
            pose[1] -= press
        pose += contact[4:]
        if ((np.asarray(pose[:5]) < limits[:, 0]) | (np.asarray(pose[:5]) > limits[:, 1])).any():
            raise ValueError("The text would move outside the calibrated pulse limits.")
        return pose

    air = []
    ink = []
    for index, stroke in enumerate(strokes):
        if index == 0 and start_at_contact:
            if press:
                ink.append(at(*stroke[0], raised=False, apply_press=False))
        else:
            ink.append(at(*stroke[0], raised=True))
        air.extend(at(*point, raised=True) for point in sample_stroke(stroke))
        ink.extend(at(*point, raised=False) for point in sample_stroke(stroke))
        ink.append(at(*stroke[-1], raised=True))

    # Return above the first letter so the next replay starts from a known pose.
    first_raised = at(*strokes[0][0], raised=True)
    for poses in (air, ink):
        poses.append(first_raised)
        frames = sum(max(abs(a - b) for a, b in zip(start, end)) // 5 for start, end in zip(poses, poses[1:]))
        if len(poses) > 512 or frames > 1500:
            raise ValueError("The text exceeds the controller's playback capacity.")
    return air, ink


def preview(strokes):
    scale, margin = 12, 18
    width = int(max(x for stroke in strokes for x, _ in stroke) * scale)
    image = np.full((HEIGHT_MM * scale + 2 * margin, width + 2 * margin, 3), 255, np.uint8)
    for stroke in strokes:
        points = np.rint(np.asarray(stroke) * scale + margin).astype(np.int32)
        cv2.polylines(image, [points], False, (25, 25, 25), 3, cv2.LINE_AA)
    return image


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("profile", type=Path)
    parser.add_argument("output", type=Path, help="Output filename prefix, without an extension")
    parser.add_argument("--text", help="Text to draw using letters A through Z, spaces, or commas")
    parser.add_argument("--start-at-contact", action="store_true", help="Match an already confirmed contact pose")
    args = parser.parse_args()
    try:
        word = (args.text or input("Type letters A through Z: ")).strip().upper()
        strokes = text_strokes(word)
        profile = json.loads(args.profile.read_text(encoding="utf-8-sig"))
        air, ink = pulse_paths(strokes, profile, args.start_at_contact)
        data = {"version": 1, "text": word, "units": "mm", "strokes": strokes}
        for name, poses in (("air", air), ("ink", ink)):
            write_json(args.output.with_name(args.output.name + f"-{name}.json"), {**data, "joint_waypoints_us": poses})
        write_image(args.output.with_name(args.output.name + "-preview.png"), preview(strokes))
        print(f"Created {word} with {len(strokes)} strokes. Check the preview and run the raised path before inking.")
    except (EOFError, OSError, KeyError, TypeError, ValueError, cv2.error) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
