"""Measure a drawing in a calibrated overhead image and export its strokes."""

import argparse
import json
import math
from pathlib import Path
import subprocess
import tempfile

import cv2
import numpy as np


PAPER_SIZES = {"letter": (215.9, 279.4), "a4": (210.0, 297.0)}
PIXELS_PER_MM = 4
INK_RANGES = {
    "yellow": [((15, 40, 100), (42, 255, 255))],
    "dark": [],
    "blue": [((88, 45, 45), (135, 255, 255))],
    "green": [((42, 45, 45), (87, 255, 255))],
    "red": [((0, 55, 55), (12, 255, 255)), ((165, 55, 55), (179, 255, 255))],
}
CORNER_NAMES = ("top left", "top right", "bottom right", "bottom left")


def read_image(path):
    image = cv2.imdecode(np.frombuffer(path.read_bytes(), dtype=np.uint8), cv2.IMREAD_COLOR)
    if image is None:
        raise ValueError(f"Could not read the image {path}.")
    return image


def write_image(path, image):
    ok, encoded = cv2.imencode(path.suffix, image)
    if not ok:
        raise ValueError(f"Could not encode {path}.")
    path.write_bytes(encoded.tobytes())


def write_json(path, data):
    path.write_text(json.dumps(data, indent=2, allow_nan=False) + "\n", encoding="utf-8")


def capture(args):
    exporter = Path(__file__).resolve().parents[1] / "servo_calibration/desktop/Get-CameraViews.ps1"
    with tempfile.TemporaryDirectory() as temporary:
        pair = Path(temporary) / "camera-pair.jpg"
        subprocess.run(
            ["powershell.exe", "-NoProfile", "-NonInteractive", "-File", str(exporter), "-OutputPath", str(pair)],
            check=True, timeout=10, stdout=subprocess.DEVNULL,
        )
        image = read_image(pair)
    if image.shape[:2] != (760, 1920):
        raise ValueError("Unexpected camera layout. Use a saved overhead image for calibration and scanning.")
    write_image(args.output, image[40:, :960])
    print(f"Saved the overhead frame to {args.output}")


def select_corners(image):
    height, width = image.shape[:2]
    scale = min(1, 1100 / width, 700 / height)
    preview = cv2.resize(image, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA)
    corners = []
    window = "Paper corners"

    def on_click(event, x, y, _flags, _data):
        if event == cv2.EVENT_LBUTTONDOWN and len(corners) < 4:
            corners.append((x / scale, y / scale))

    cv2.namedWindow(window, cv2.WINDOW_AUTOSIZE)
    cv2.setMouseCallback(window, on_click)
    try:
        while True:
            shown = preview.copy()
            for index, point in enumerate(corners, 1):
                pixel = tuple(int(round(value * scale)) for value in point)
                cv2.circle(shown, pixel, 5, (0, 150, 255), -1)
                cv2.putText(shown, str(index), (pixel[0] + 9, pixel[1] + 5),
                            cv2.FONT_HERSHEY_SIMPLEX, 0.55, (0, 150, 255), 2)
            message = (f"Click {CORNER_NAMES[len(corners)]}   R: reset   Esc: cancel"
                       if len(corners) < 4 else "Enter: save   R: reset   Esc: cancel")
            cv2.rectangle(shown, (0, 0), (shown.shape[1], 29), (30, 30, 30), -1)
            cv2.putText(shown, message, (8, 20), cv2.FONT_HERSHEY_SIMPLEX, 0.55, (255, 255, 255), 1)
            cv2.imshow(window, shown)
            key = cv2.waitKey(30) & 0xff
            if key in (10, 13) and len(corners) == 4:
                return corners
            if key == ord("r"):
                corners.clear()
            if key == 27 or cv2.getWindowProperty(window, cv2.WND_PROP_VISIBLE) < 1:
                raise ValueError("Calibration cancelled.")
    finally:
        cv2.destroyAllWindows()


def paper_transform(corners, size_mm, image_shape):
    height, width = image_shape[:2]
    points = np.asarray(corners, dtype=np.float32)
    dimensions = np.asarray(size_mm, dtype=float)
    if (points.shape != (4, 2) or not np.isfinite(points).all()
            or (points < 0).any() or (points >= (width, height)).any()):
        raise ValueError("Supply four paper corners inside the image.")
    if dimensions.shape != (2,) or not np.isfinite(dimensions).all() or ((dimensions < 10) | (dimensions > 750)).any():
        raise ValueError("Paper dimensions must be 10–750 mm.")
    if not cv2.isContourConvex(points) or cv2.contourArea(points, oriented=True) < 100:
        raise ValueError("Click distinct corners in clockwise order around the paper, starting at top left.")

    columns, rows = (int(round(value * PIXELS_PER_MM)) for value in dimensions)
    target = np.array([(0, 0), (columns, 0), (columns, rows), (0, rows)], dtype=np.float32)
    transform = cv2.getPerspectiveTransform(points, target)
    return transform, (columns + 1, rows + 1), dimensions / (columns, rows)


def calibrate(args):
    image = read_image(args.image)
    size = args.size_mm if args.size_mm else PAPER_SIZES[args.paper]
    if args.landscape and not args.size_mm:
        size = size[::-1]
    corners = np.asarray(args.corners).reshape(4, 2).tolist() if args.corners else select_corners(image)
    paper_transform(corners, size, image.shape)
    write_json(args.calibration, {
        "version": 1,
        "image_size_px": list(image.shape[1::-1]),
        "paper_size_mm": list(size),
        "corners_px": corners,
    })
    print(f"Saved the {size[0]} × {size[1]} mm paper calibration to {args.calibration}")


def ink_mask(image, ink, custom_range, min_area, dark_contrast):
    if ink == "dark" and not custom_range:
        gray = cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
        mask = cv2.adaptiveThreshold(gray, 255, cv2.ADAPTIVE_THRESH_GAUSSIAN_C, cv2.THRESH_BINARY_INV,
                                     21, dark_contrast)
    else:
        hsv = cv2.cvtColor(image, cv2.COLOR_BGR2HSV)
        ranges = INK_RANGES[ink]
        if custom_range:
            lower, upper = custom_range[:3], custom_range[3:]
            if any(not 0 <= a <= b <= cap for a, b, cap in zip(lower, upper, (179, 255, 255))):
                raise ValueError("HSV limits must be ordered. Hue is 0–179 and saturation/value are 0–255.")
            ranges = [(lower, upper)]
        mask = np.zeros(image.shape[:2], np.uint8)
        for lower, upper in ranges:
            mask |= cv2.inRange(hsv, np.array(lower), np.array(upper))
    _, labels, stats, _ = cv2.connectedComponentsWithStats(mask, connectivity=8)
    keep = stats[:, cv2.CC_STAT_AREA] >= min_area
    keep[0] = False
    return keep[labels].astype(np.uint8) * 255


def skeleton_paths(skeleton):
    pixels = set(map(tuple, np.argwhere(skeleton)))
    if len(pixels) > 100_000:
        raise ValueError("Too many foreground pixels. Crop to the drawing or narrow the color threshold.")

    def neighbors(pixel):
        y, x = pixel
        for dy, dx in ((-1, 0), (0, -1), (0, 1), (1, 0), (-1, -1), (-1, 1), (1, -1), (1, 1)):
            candidate = (y + dy, x + dx)
            # A diagonal is needed only when the two pixels have no common orthogonal connection.
            if candidate in pixels and (not (dy and dx) or ((y + dy, x) not in pixels and (y, x + dx) not in pixels)):
                yield candidate

    graph = {pixel: tuple(neighbors(pixel)) for pixel in sorted(pixels)}
    used = set()

    def edge(a, b):
        return (a, b) if a < b else (b, a)

    # Trace endpoints and junctions first, then any untouched loops.
    for start in sorted(graph, key=lambda p: (len(graph[p]) == 2, p)):
        for neighbor in graph[start]:
            if edge(start, neighbor) in used:
                continue
            path = [start, neighbor]
            used.add(edge(start, neighbor))
            previous, current = start, neighbor
            while current != start and len(graph[current]) == 2:
                other = next(pixel for pixel in graph[current] if pixel != previous)
                if edge(current, other) in used:
                    break
                used.add(edge(current, other))
                path.append(other)
                previous, current = current, other
            yield path


def vectorize(mask, origin, mm_per_pixel, epsilon, min_length):
    skeleton = cv2.ximgproc.thinning(mask)
    paths = []
    for path in skeleton_paths(skeleton):
        points = (np.array(path)[:, ::-1] + origin) * mm_per_pixel
        if np.linalg.norm(np.diff(points, axis=0), axis=1).sum() < min_length:
            continue
        closed = path[0] == path[-1]
        simplified = cv2.approxPolyDP(points.astype(np.float32), epsilon, closed)[:, 0, :]
        if len(simplified) < (3 if closed else 2):
            continue
        if closed:
            simplified = np.vstack([simplified, simplified[0]])
        paths.append(simplified)
    return paths


def fit_quadrilateral(mask, origin, mm_per_pixel):
    pixels = np.column_stack(np.nonzero(mask)[::-1]).astype(np.float32)
    if not len(pixels):
        raise ValueError("No ink in the outline region.")
    center = np.percentile(pixels, (5, 95), axis=0).mean(axis=0)
    candidates = cv2.HoughLinesP(mask, 1, np.pi / 180, threshold=12,
                                 minLineLength=18, maxLineGap=6)
    names = ("top", "right", "bottom", "left")
    best = {}
    segments = [] if candidates is None else candidates[:, 0]
    for x1, y1, x2, y2 in segments:
        start = np.array([x1, y1], dtype=float)
        delta = np.array([x2, y2], dtype=float) - start
        length = np.linalg.norm(delta)
        middle = start + delta / 2
        if abs(delta[1]) <= abs(delta[0]) * 0.58:
            side = "top" if middle[1] < center[1] else "bottom"
        elif abs(delta[0]) <= abs(delta[1]) * 0.58:
            side = "left" if middle[0] < center[0] else "right"
        else:
            continue
        if side not in best or length > best[side][0]:
            best[side] = (length, start, delta / length)

    lines = []
    band = 0.65 / min(mm_per_pixel)
    for side in names:
        if side not in best:
            raise ValueError(f"Could not detect the {side} side. Tighten the scan region or adjust the ink threshold.")
        _, start, direction = best[side]
        distances = np.abs((pixels - start) @ np.array([-direction[1], direction[0]]))
        nearby = pixels[distances <= band]
        vx, vy, x, y = cv2.fitLine(nearby, cv2.DIST_HUBER, 0, 0.01, 0.01).ravel()
        lines.append((np.array([x, y]), np.array([vx, vy])))

    corners = []
    for index, (point, direction) in enumerate(lines):
        previous_point, previous_direction = lines[index - 1]
        matrix = np.column_stack((direction, -previous_direction))
        if abs(np.linalg.det(matrix)) < 0.5:
            raise ValueError("The detected sides do not form a supported four-sided outline.")
        along, _ = np.linalg.solve(matrix, previous_point - point)
        corners.append(point + direction * along)
    corners = np.asarray(corners, dtype=np.float32)
    if (not cv2.isContourConvex(corners) or cv2.contourArea(corners, oriented=True) <= 0
            or (corners < 0).any() or (corners > np.array(mask.shape[::-1]) - 1).any()):
        raise ValueError("The four lines do not close inside the scan region.")

    closed = np.vstack([corners, corners[0]])
    coverage = []
    for name, start, end in zip(names, closed[:-1], closed[1:]):
        delta = end - start
        length = np.linalg.norm(delta)
        if length < PIXELS_PER_MM * 5:
            raise ValueError("The fitted outline has a side shorter than 5 mm.")
        direction = delta / length
        along = (pixels - start) @ direction
        distance = np.abs((pixels - start) @ np.array([-direction[1], direction[0]]))
        bins = np.unique(np.floor(along[(distance <= band) & (along >= 0) & (along < length)]))
        fraction = len(bins) / math.ceil(length)
        if fraction < 0.35:
            raise ValueError(f"Too little visible ink supports the {name} side of the fit.")
        coverage.append(round(fraction, 2))
    return ((closed + origin) * mm_per_pixel).astype(np.float32), dict(zip(names, coverage))


def measurements(path):
    extent = np.ptp(path, axis=0)
    lengths = np.linalg.norm(np.diff(path, axis=0), axis=1)
    closed = np.array_equal(path[0], path[-1])
    oriented = sorted(cv2.minAreaRect(path)[1], reverse=True)
    return {
        "closed": closed,
        "bounds_mm": [round(float(value), 2) for value in np.r_[path.min(axis=0), extent]],
        "oriented_size_mm": [round(value, 2) for value in oriented],
        "length_mm": round(float(lengths.sum()), 2),
        "segments_mm": [round(float(value), 2) for value in lengths],
        "enclosed_area_mm2": round(cv2.contourArea(path), 2) if closed else None,
    }


def inspect_circle(mask, origin, mm_per_pixel, expected_diameter):
    """Fit a reference ellipse to the ink and measure gaps without closing the stroke."""
    if not math.isfinite(expected_diameter) or not 5 <= expected_diameter <= 150:
        raise ValueError("The expected circle diameter must be 5–150 mm.")
    ink = np.column_stack(np.nonzero(mask)[::-1]) * mm_per_pixel
    if len(ink) < 20:
        raise ValueError("Too little ink to inspect the circle.")
    band = max(1.0, expected_diameter * 0.06)

    def check_fit(points):
        center, diameter, angle = cv2.fitEllipse(points.astype(np.float32))
        if (not np.isfinite((*center, *diameter, angle)).all()
                or not all(0.55 * expected_diameter <= value <= 1.55 * expected_diameter for value in diameter)
                or (np.array(center) < 0).any() or (np.array(center) >= mask.shape[::-1] * mm_per_pixel).any()):
            raise ValueError("Could not fit an ellipse near the expected size. Crop around just the circle.")
        return center, np.array(diameter) / 2, angle

    def rim_points(center, radii, angle):
        offsets = ink - center
        angle = math.radians(angle)
        rotation = np.array([[math.cos(angle), -math.sin(angle)], [math.sin(angle), math.cos(angle)]])
        scaled = np.linalg.norm((offsets @ rotation) / radii, axis=1)
        distance = np.linalg.norm(offsets, axis=1)
        rim_distance = np.divide(distance, scaled, out=np.zeros_like(distance), where=scaled > 0)
        return ink[(scaled > 0) & (np.abs(distance - rim_distance) <= band)]

    center, radii, angle = check_fit(ink)
    for _ in range(2):
        supported = rim_points(center, radii, angle)
        if len(supported) < 20:
            raise ValueError("Too little ink near the fitted perimeter.")
        center, radii, angle = check_fit(supported)

    supported = rim_points(center, radii, angle) - center
    angles = np.degrees(np.arctan2(supported[:, 1], supported[:, 0])) % 360
    step_degrees = 5
    count = 360 // step_degrees
    occupied = np.zeros(count, dtype=bool)
    occupied[(angles / step_degrees).astype(int) % count] = True
    if occupied.mean() < 0.5:
        raise ValueError("Less than half the perimeter is visible. Use a clearer image to locate the gaps.")

    gaps = []
    first = int(np.flatnonzero(occupied)[0])
    gap_start = None
    for index in range(first + 1, first + count + 1):
        if not occupied[index % count]:
            if gap_start is None:
                gap_start = index
        elif gap_start is not None:
            span = step_degrees * (index - gap_start)
            if span >= 10:
                gaps.append({"start_deg": step_degrees * (gap_start % count),
                             "end_deg": step_degrees * (index % count), "span_deg": span})
            gap_start = None

    return {"center_mm": np.round(center + origin * mm_per_pixel, 2).tolist(),
            "diameters_mm": sorted(np.round(2 * radii, 2).tolist(), reverse=True),
            "perimeter_ink_fraction": round(float(occupied.mean()), 2),
            "angle_reference": "clockwise from the right in the corrected image",
            "gaps": gaps}


def scan(args):
    image = read_image(args.image)
    calibration = json.loads(args.calibration.read_text(encoding="utf-8-sig"))
    if calibration.get("version") != 1 or calibration.get("image_size_px") != list(image.shape[1::-1]):
        raise ValueError("The image size differs from the calibration, or the calibration format is unsupported.")
    transform, dimensions, scale = paper_transform(calibration["corners_px"], calibration["paper_size_mm"], image.shape)
    rectified = cv2.warpPerspective(image, transform, dimensions)
    offset = np.array([0, 0])
    crop = rectified
    if args.region_mm:
        x, y, width, height = args.region_mm
        if not all(math.isfinite(value) for value in (x, y, width, height)) or min(x, y) < 0 or min(width, height) <= 0:
            raise ValueError("The scan region needs a nonnegative origin and positive size.")
        offset = np.floor(np.array([x, y]) / scale).astype(int)
        end = np.ceil(np.array([x + width, y + height]) / scale).astype(int)
        if (end >= dimensions).any():
            raise ValueError("The scan region must fit inside the calibrated paper.")
        crop = rectified[offset[1]:end[1] + 1, offset[0]:end[0] + 1]

    if not all(math.isfinite(value) and value > 0 for value in (args.simplify_mm, args.min_length_mm, args.min_area_mm2)):
        raise ValueError("The simplification, length and area thresholds must be positive.")
    if not 0 < args.dark_contrast <= 50:
        raise ValueError("Use a dark-ink contrast from 1 to 50.")
    mask = ink_mask(crop, args.ink, args.hsv, math.ceil(args.min_area_mm2 / np.prod(scale)), args.dark_contrast)
    if not 0 <= args.margin_mm <= 10:
        raise ValueError("Use a border margin from 0 to 10 mm.")
    if not args.region_mm and args.margin_mm:
        inset_x, inset_y = np.ceil(args.margin_mm / scale).astype(int)
        mask[:inset_y] = mask[-inset_y:] = 0
        mask[:, :inset_x] = mask[:, -inset_x:] = 0
    write_image(args.output.with_name(args.output.name + "-mask.png"), mask)
    if args.inspect_circle is not None and (not args.region_mm or args.fit_outline):
        raise ValueError("To inspect a circle, set a tight --region-mm and leave --fit-outline off.")
    circle = (inspect_circle(mask, offset, scale, args.inspect_circle)
              if args.inspect_circle is not None else None)
    coverage = None
    if args.fit_outline:
        if not args.region_mm:
            raise ValueError("Set a tight --region-mm around one outline before fitting four sides.")
        outline, coverage = fit_quadrilateral(mask, offset, scale)
        paths = [outline]
    else:
        paths = vectorize(mask, offset, scale, args.simplify_mm, args.min_length_mm)
    if not paths:
        raise ValueError("No strokes found. Inspect the mask and check the ink color, paper lighting and scan region.")
    if len(paths) > 128 or sum(len(path) for path in paths) > 4096:
        raise ValueError("Too many strokes for Sketch. Scan a smaller region or increase the noise thresholds.")
    overview = crop.copy()
    for path in paths:
        cv2.polylines(overview, [np.rint(path / scale - offset).astype(np.int32)],
                      False, (220, 105, 5), 1, cv2.LINE_AA)
    write_image(args.output.with_name(args.output.name + "-overlay.png"), overview)
    report = [measurements(path) for path in paths]
    output_json = args.output.with_name(args.output.name + "-strokes.json")
    export = {
        "version": 1,
        "units": "mm",
        "paper_size_mm": calibration["paper_size_mm"],
        "strokes": [np.round(path.astype(float), 3).tolist() for path in paths],
        "measurements": report,
    }
    if coverage is not None:
        export["outline_fit"] = {"method": "four fitted lines", "visible_edge_fraction": coverage}
        print("Fitted outline. Fraction of each side supported by visible ink:")
        print(", ".join(f"{side} {fraction:.0%}" for side, fraction in coverage.items()))
    if circle is not None:
        export["circle_inspection"] = circle
        major, minor = circle["diameters_mm"]
        print(f"Circle: {major:g} x {minor:g} mm fitted diameter, {circle['perimeter_ink_fraction']:.0%} perimeter coverage")
        for gap in circle["gaps"]:
            print(f"Gap: {gap['start_deg']} to {gap['end_deg']} degrees clockwise from the right ({gap['span_deg']} degrees)")
    write_json(output_json, export)
    for index, measurement in enumerate(report, 1):
        width, height = measurement["oriented_size_mm"]
        kind = "closed" if measurement["closed"] else "open"
        print(f"Stroke {index}: {width:g} x {height:g} mm, {measurement['length_mm']:g} mm long, {kind}")
    print(f"Import the drawing into Sketch from {output_json}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    camera = commands.add_parser("capture", help="Save the top camera from the Windows app")
    camera.add_argument("output", type=Path)
    camera.set_defaults(action=capture)
    setup = commands.add_parser("calibrate", help="Map four paper corners to millimeters")
    setup.add_argument("image", type=Path)
    setup.add_argument("calibration", type=Path)
    paper = setup.add_mutually_exclusive_group(required=True)
    paper.add_argument("--paper", choices=PAPER_SIZES)
    paper.add_argument("--size-mm", nargs=2, type=float, metavar=("WIDTH", "HEIGHT"))
    setup.add_argument("--landscape", action="store_true", help="Turn a standard sheet sideways")
    setup.add_argument("--corners", nargs=8, type=float, metavar="PIXEL", help="x y pairs in clockwise order from top left")
    setup.set_defaults(action=calibrate)
    analysis = commands.add_parser("scan", help="Extract, measure and export strokes")
    analysis.add_argument("image", type=Path)
    analysis.add_argument("calibration", type=Path)
    analysis.add_argument("output", type=Path, help="Filename prefix for the JSON and preview images")
    analysis.add_argument("--ink", default="yellow", choices=INK_RANGES)
    analysis.add_argument("--hsv", nargs=6, type=int, metavar="VALUE", help="Custom low H S V followed by high H S V")
    analysis.add_argument("--dark-contrast", type=int, default=6,
                          help="Minimum local brightness difference for dark ink")
    analysis.add_argument("--fit-outline", action="store_true",
                          help="Fit four mostly horizontal and vertical sides in the specified scan region")
    analysis.add_argument("--inspect-circle", type=float, metavar="DIAMETER_MM",
                          help="Measure the visible perimeter and gaps around a circle in the specified region")
    analysis.add_argument("--region-mm", nargs=4, type=float, metavar=("X", "Y", "WIDTH", "HEIGHT"))
    analysis.add_argument("--margin-mm", type=float, default=2, help="Ignore the border of a full-sheet scan")
    analysis.add_argument("--min-area-mm2", type=float, default=0.5)
    analysis.add_argument("--min-length-mm", type=float, default=2)
    analysis.add_argument("--simplify-mm", type=float, default=0.35)
    analysis.set_defaults(action=scan)
    args = parser.parse_args()
    try:
        args.action(args)
    except (OSError, ValueError, KeyError, TypeError, subprocess.SubprocessError, cv2.error) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
