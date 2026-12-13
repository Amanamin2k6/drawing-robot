"""Track a point on the wrist housing in the shared overhead camera."""

import argparse
from pathlib import Path
import struct
import time

import cv2
import numpy as np

from scan_drawing import write_image, write_json


PIPE = r"\\.\pipe\DrawingRobot.CameraViews"


def read_frame():
    with open(PIPE, "rb+", buffering=0) as stream:
        header = stream.read(4)
        if len(header) != 4:
            raise ValueError("The camera closed before sending its frame header.")
        length, = struct.unpack("<I", header)
        if not 0 <= length <= 4 * 1024 * 1024:
            raise ValueError("Unexpected camera frame size.")
        payload = bytearray()
        while len(payload) < length:
            chunk = stream.read(length - len(payload))
            if not chunk:
                raise ValueError("The camera closed before sending its full frame.")
            payload.extend(chunk)
        stream.write(b"\x01")
        return payload


def capture(seconds):
    start = time.perf_counter()
    previous = None
    while time.perf_counter() - start < seconds:
        try:
            payload = read_frame()
        except FileNotFoundError as error:
            raise ValueError("Open Cameras and enable Share locally before recording.") from error
        if payload and payload != previous:
            frame = cv2.imdecode(np.frombuffer(payload, dtype=np.uint8), cv2.IMREAD_COLOR)
            if frame is None or frame.shape[:2] != (760, 1920):
                raise ValueError("Unexpected camera layout.")
            yield time.perf_counter() - start, frame[40:, :960].copy()
            previous = payload
        time.sleep(0.04)


def track(frames, region, anchor):
    x, y, width, height = region
    try:
        first_time, first = next(frames)
    except StopIteration as error:
        raise ValueError("No camera frames arrived during the recording.") from error
    if min(x, y) < 0 or min(width, height) < 8 or x + width > first.shape[1] or y + height > first.shape[0]:
        raise ValueError("Choose a feature region inside the overhead view.")
    previous_gray = cv2.cvtColor(first, cv2.COLOR_BGR2GRAY)
    points = cv2.goodFeaturesToTrack(previous_gray[y:y + height, x:x + width],
                                     maxCorners=60, qualityLevel=0.04, minDistance=5)
    if points is None or len(points) < 8:
        raise ValueError("Choose a sharper region that contains only features on the moving wrist.")
    points += np.array([x, y], np.float32)
    reference = points.copy()
    samples = [{"time_s": round(first_time, 3), "position_px": list(anchor), "inliers": len(points)}]
    overlay = first.copy()
    for tick, frame in frames:
        gray = cv2.cvtColor(frame, cv2.COLOR_BGR2GRAY)
        found, valid, _ = cv2.calcOpticalFlowPyrLK(previous_gray, gray, points, None, maxLevel=3)
        if found is None:
            break
        returned, valid_back, _ = cv2.calcOpticalFlowPyrLK(gray, previous_gray, found, None, maxLevel=3)
        if returned is None:
            break
        error = np.linalg.norm((returned - points).reshape(-1, 2), axis=1)
        keep = valid.ravel().astype(bool) & valid_back.ravel().astype(bool) & (error < 1.0)
        if np.count_nonzero(keep) < 6:
            break
        transform, inliers = cv2.estimateAffinePartial2D(reference[keep], found[keep],
                                                         ransacReprojThreshold=1.75)
        if transform is None or np.count_nonzero(inliers) < 6:
            break
        position = transform @ [*anchor, 1]
        samples.append({"time_s": round(tick, 3), "position_px": np.round(position, 2).tolist(),
                        "inliers": int(np.count_nonzero(inliers))})
        accepted = inliers.ravel().astype(bool)
        reference, points = reference[keep][accepted], found[keep][accepted]
        previous_gray = gray

    path = np.array([sample["position_px"] for sample in samples])
    if len(samples) < 6:
        raise ValueError("Tracking did not find enough frames with a stable match.")
    cv2.polylines(overlay, [np.rint(path).astype(np.int32)], False, (0, 210, 255), 2, cv2.LINE_AA)
    cv2.rectangle(overlay, (x, y), (x + width, y + height), (255, 200, 0), 1)
    return samples, overlay


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="Output path for the pixel coordinates in JSON")
    parser.add_argument("--seconds", type=float, default=15)
    parser.add_argument("--region", type=int, nargs=4, required=True, metavar=("X", "Y", "WIDTH", "HEIGHT"))
    parser.add_argument("--anchor", type=int, nargs=2, required=True, metavar=("X", "Y"))
    args = parser.parse_args()
    if not 1 <= args.seconds <= 60:
        parser.error("Choose a recording duration from 1 to 60 seconds.")
    try:
        print("Recording overhead camera positions", flush=True)
        samples, overlay = track(capture(args.seconds), args.region, args.anchor)
        write_json(args.output, {"coordinate_frame": "overhead image pixels", "samples": samples})
        write_image(args.output.with_name(args.output.stem + "-overlay.png"), overlay)
        position = np.array([sample["position_px"] for sample in samples])
        width, height = np.ptp(position, axis=0)
        print(f"Tracked {len(samples)} frames over {samples[-1]['time_s']:g} s. Span: {width:.1f} by {height:.1f} px.")
    except (OSError, ValueError, cv2.error) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
