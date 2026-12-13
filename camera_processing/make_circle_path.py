"""Generate a circle for Arm Control from measured paper-contact poses."""

import argparse
import json
from pathlib import Path

import cv2
import numpy as np

from scan_drawing import write_json


def circle_path(calibration, diameter, reach_offset=0.0):
    distances = np.asarray(calibration["reach_offsets_mm"], dtype=float)
    contacts = np.asarray(calibration["contact_pulses_us"], dtype=float)
    sweeps = np.asarray(calibration["sweep_us_per_mm"], dtype=float)
    raised = calibration["raised_pulses_us"]
    center = calibration["base_center_us"]
    if (distances.shape != (3,) or contacts.shape != (3, 3) or sweeps.shape != (3,)
            or not np.isfinite(np.r_[distances, contacts.ravel(), sweeps, center]).all()
            or (np.diff(distances) <= 0).any() or not (sweeps > 0).all()
            or len(raised) != 6 or not all(type(value) is int and value % 5 == 0 for value in raised)):
        raise ValueError("Supply three ordered contacts with shoulder, elbow and pitch pulses, and a six-channel raised pose.")
    radius = diameter / 2
    if (not np.isfinite([radius, reach_offset]).all() or radius < 2
            or reach_offset - radius < distances[0] or reach_offset + radius > distances[-1]):
        raise ValueError("Choose a circle at least 4 mm across and inside the measured reach.")
    radius_px = round(radius * 100)
    points = cv2.ellipse2Poly((0, 0), (radius_px, radius_px), 0, 0, 360, 5)[:-1][::-1]
    points = np.roll(points, -int(np.argmin(points[:, 0])), axis=0)
    points = np.vstack([points, points[0]]) / 100
    # Interpolate pitch and height smoothly across the three measured reaches.
    reach_model = np.polynomial.polynomial.polyfit(distances, contacts, 2)
    def contact_pose(x, reach):
        base = center + x * np.interp(reach, distances, sweeps)
        joints = np.polynomial.polynomial.polyval(reach, reach_model)
        return (5 * np.rint(np.r_[base, joints] / 5)).astype(int).tolist() + raised[4:]

    waypoints = []
    for x, reach in points:
        pose = contact_pose(x, reach + reach_offset)
        if not waypoints or pose != waypoints[-1]:
            waypoints.append(pose)
    if len(waypoints) < 4 or waypoints[0] != waypoints[-1]:
        raise ValueError("The circle does not resolve into a closed path at this scale.")
    if reach_offset:
        reference = contact_pose(*points[0])
        raised = [lift + shifted - start for lift, shifted, start in zip(raised, waypoints[0], reference)]
    return {"version": 1, "units": "mm", "diameter_mm": diameter,
            "strokes": [np.round(points + radius, 3).tolist()],
            "joint_waypoints_us": [*waypoints, raised]}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("calibration", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--diameter-mm", type=float, required=True)
    parser.add_argument("--reach-offset-mm", type=float, default=0,
                        help="Shift the circle along the measured reach axis in millimeters")
    args = parser.parse_args()
    try:
        calibration = json.loads(args.calibration.read_text(encoding="utf-8-sig"))
        plan = circle_path(calibration, args.diameter_mm, args.reach_offset_mm)
        write_json(args.output, plan)
        print(f"Saved {len(plan['joint_waypoints_us'])} waypoints to {args.output}")
    except (OSError, KeyError, TypeError, ValueError, cv2.error) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
