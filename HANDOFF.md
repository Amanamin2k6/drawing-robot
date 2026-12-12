# Drawing Robot Project Handoff

Start with the [team README](README.md) for the current Windows sketchpad and Mega firmware. The [desktop servo calibration](#desktop-servo-calibration) section below covers the current workflow in more detail.

## Standalone prototype notes

The original hardware joystick and pen revolver design below documents the standalone prototype as of December 6, 2026.

## Goal
Build a 3-DOF robot that draws on paper:
- **Joystick** moves the pen (velocity control in Cartesian X/Y on the paper).
- **Buttons** select pen color via a **pen revolver** (multi-pen turret) at the end effector; one button toggles pen up/down.
- **Webcam** (optional, later) to monitor/correct the pen position.

## Hardware the user OWNS
| Item | Notes |
|---|---|
| ELEGOO Mega 2560 R3 (ATmega2560) | Main controller. I2C on pins 20 (SDA) / 21 (SCL). |
| HUAREW PCA9685 16-ch PWM servo driver (×2) | Only one needed (I2C addr 0x40); second is spare. |
| diymore ROT3U 6DOF aluminium robot arm kit, with 6× MG996R servos | Joints: base yaw, shoulder, elbow, wrist pitch, wrist roll, gripper. |

## Hardware still NEEDED (not yet confirmed purchased)
- **6 V, 10 A power supply** for servos → PCA9685 **V+ screw terminal** (never power servos from the Mega 5V). Add ~1000 µF capacitor on V+.
- Analog thumb joystick module (KY-023) + 4 push buttons.
- 3D-printed **4-pen revolver drum** to replace the claw, with **spring-loaded pen holders** (essential — arm Z accuracy is ±few mm).
- USB webcam (optional, later phase).

## Key design decisions (already made — don't re-litigate without reason)
1. **The ROT3U kit is the robot.** 3 user DOF = base + shoulder + elbow → X/Y/Z of pen tip.
2. **Pen up/down = Z move** via IK (no separate lift servo).
3. **Wrist pitch is automatic**: `wrist = -(shoulder + elbow)` keeps the tool axis horizontal.
4. **Wrist roll = pen revolver.** Drum with 4 pens radially at **60° spacing** (fits MG996R's 180° range: 0/60/120/180°), mounted on the roll bracket; the pen pointing straight down is active. Claw/gripper removed (channel 5 free).
5. **Standalone firmware on the Mega** (no PC needed). PC/webcam added later over USB serial.
6. Joystick = velocity control: dead zone 8%, squared expo, MAX_SPEED 40 mm/s (slow because MG996R jitter).
7. Elbow-up IK solution only (never switch configurations mid-stroke).
8. Expected precision ~±2–3 mm (MG996R deadband + kit bracket slop; kit MG996Rs are often counterfeit). Accepted for v1.

### Upgrade path discussed (not chosen)
Earlier in the conversation we considered a SCARA build with NEMA17 steppers + TMC2209 drivers for sharper lines. Dropped once the user revealed the ROT3U kit. Could revisit if precision is insufficient.

## Wiring
| From | To |
|---|---|
| Mega 20 (SDA) / 21 (SCL) | PCA9685 SDA / SCL |
| Mega 5V / GND | PCA9685 VCC / GND (logic only) |
| 6 V PSU + / − | PCA9685 V+ terminal |
| Joystick VRx / VRy / SW | A0 / A1 / D2 |
| Color buttons 1–4 | D3, D4, D5, D6 → other leg to GND (INPUT_PULLUP) |
| **All grounds common** | Mega, PCA9685, PSU |

### PCA9685 channel map
| Ch | Servo | Role |
|---|---|---|
| 0 | Base | yaw (left/right) |
| 1 | Shoulder | IK |
| 2 | Elbow | IK |
| 3 | Wrist pitch | auto-level |
| 4 | Wrist roll | pen revolver |
| 5 | Gripper | unused / removed |

## Firmware
File: [`drawing_arm/drawing_arm.ino`](drawing_arm/drawing_arm.ino)
Requires **Adafruit PWM Servo Driver Library**.
**Status:** Builds for the Mega 2560. Drawing motion is still untested. The IK was hand-checked with sample link lengths (computed joint positions land on the target).

What it does:
- `ik(x,y,z)` → base yaw, shoulder (from horizontal, up +), elbow (relative, elbow-up = negative), wrist pitch (auto-level).
- `applyPose()` maps joint angles → servo degrees via per-joint `offset` + `sign`, then to µs (500–2500).
- 50 Hz loop: joystick → integrate X/Y → clamp to work area → IK → servos. If IK fails, position isn't updated.
- D2 toggles pen (smooth Z ramp). D3–D6 change color: lift → rotate roll servo → wait 600 ms → lower if it was down.
- **Serial calibration mode** (115200, Newline): `"<ch> <deg>"` moves one servo directly and pauses joystick; `"go"` resumes.

Coordinate frame: x = forward from base, y = left, z = up from paper surface. Work area x 110–200, y ±80 mm (placeholder).

### Placeholders the user must fill in
- `BASE_H`, `L_UPPER`, `L_FORE`, `TOOL_X`, `TOOL_DROP` — measure the real arm (mm). Current values are guesses.
- `joints[].offset` / `.sign` — from the calibration procedure below.
- `Z_DOWN`, `Z_UP`, `TURRET_ANGLE[]`, possibly `US_MIN/US_MAX`.

## Bring-up procedure (next steps, in order)
1. **Calibrate** (arm lifted off table): use Serial `"<ch> <deg>"` to find, for ch 0–3, the servo angle at each joint's zero pose → `offset`. Nudge +10° to determine `sign` (shoulder/elbow: up = +).
2. **First draw test with one pen held in the original claw** (set `TOOL_X`/`TOOL_DROP` to claw geometry). Verify the stick moves the pen the right way in mm.
3. Tune `Z_DOWN` for solid lines without lifting the arm.
4. Design + print the revolver drum, mount on wrist roll, tune `TURRET_ANGLE[]`.
5. **Webcam phase (optional):** overhead camera; ArUco markers on paper corners → `cv2.findHomography` (pixels→mm); marker on end effector for tracking; Python/OpenCV on PC reads serial, overlays crosshair + current color, optionally sends position corrections.

## Open items / offered next work
- [ ] User to measure arm dimensions and report them.
- [ ] User's **pen diameter** is unknown → needed to design the revolver drum (OpenSCAD offered, sized for MG996R horn).
- [ ] Optional: standalone servo-calibration sketch.
- [ ] Optional: Python joystick/webcam controller and a serial protocol (e.g. `M x y`, `P up|down`, `C n`) for PC control.
- [ ] Confirm whether user has the 6 V 10 A PSU, joystick, buttons, 3D printer.

## Known risks / gotchas
- Servo brownouts if powered from the Mega or an undersized PSU → resets / erratic motion.
- Joystick center is sampled at boot — don't touch the stick at power-up.
- `rampZ()` and `changeColor()` are blocking (fine for now).
- IK guard rejects `|c2| > 0.98` (near-straight/folded arm); points near work-area edges may be unreachable depending on real dimensions — adjust X/Y limits after measuring.
- If a joint moves backwards, flip its `sign` (don't rewire).

## Desktop servo calibration

Use [the calibration sketch](servo_calibration/servo_calibration.ino) on the Mega and launch [the Windows calibration panel](servo_calibration/desktop/Start%20Calibration.cmd). The panel builds with the .NET 8 SDK. It uses USB serial at 115200 and the PCA9685 at `0x40`.

1. With servo power off, plug one unloaded servo into the PCA9685 and note the channel printed next to its connector. Keep the Mega and PCA9685 grounds connected.
2. Connect to the Mega in the panel and select the physical channel. The joint name shows the intended wiring from the table above. Use **Home pulse** to save a starting pulse you have verified for that joint. For an unverified joint, disconnect the linkage and check the starting pulse first. Turn on servo power, then select **Enable** at the pulse shown.
3. Use the joystick or choose a jog amount of 5, 10, 25, or 50 µs. The target slider previews a position until you click **Move to target**. Each move stays inside the displayed range and uses acknowledged steps of at most 5 µs. **Hold position** cancels the rest of a move while keeping PWM on.
4. Manual jog defaults to 1000–2000 µs on all channels. With PWM off, select **Use saved jog limits** to apply the stored limits to manual jog. In that mode, an unsaved endpoint starts 25 µs from home and can be extended in 25 µs increments. Save each endpoint inside the freely moving range. **Signal off** releases the servo before you select another channel. Switch off servo power if the joint binds or buzzes.

The panel saves commanded pulse limits by channel in `%LOCALAPPDATA%\DrawingRobot\servo-limits.json`. The MG996R provides no position feedback through the PCA9685, so verify which joint moved and where it moves freely by watching it. The drawing sketch has its own calibration values.

### Coordinated arm control

Turn off single-joint PWM and open **Arm control** in the desktop panel. Select the joints you want to drive, set their targets, and choose **Enable selected at home**, followed by **Move together**. The panel uses each saved limit when available and starts with up to 25 µs on either side of the home pulse for unsaved travel. The Mega acknowledges each simultaneous update and limits every joint to a 5 µs step per update. **Hold position** pauses the move at the last command. **Signal off** turns off the selected joints and lets you change the selection.

Support the arm while setting up, and size the servo supply for the selected joints before a powered group test. These controls use commanded pulse widths and coordinate timing across joints.

### End effector joystick

If the Cartesian calibration is incomplete, the joystick opens in joint jog mode. Hold left or right to jog the base, up or down to jog the shoulder, and use the elbow buttons for the elbow. Wrist pitch holds at its home pulse. This mode uses small moves around home and honors any tighter saved travel limits.

With group PWM off, open **Arm control → End effector joystick → Setup**. Save usable lower and upper pulses in single-joint calibration for the base, shoulder, elbow, and wrist pitch (channels 0–3). Measure the shoulder height above the work surface, the shoulder-to-elbow and elbow-to-wrist distances, and the forward and down offsets from the wrist pivot to the tip with the tool level.

For each of those four joints, record its signed angle at two tested pulses within its saved travel. Base zero points forward. Shoulder zero is horizontal. The elbow and wrist angles are measured relative to their preceding link, with positive angles raising the next link. At the saved home pose, keep the elbow bent and the tool clear of the work surface.

The joystick moves the commanded tip forward, backward, left, and right. Hold **Raise** or **Lower** for Z. The tool keeps its home-pose pitch, and release holds the current position. The panel calculates poses inside saved joint limits and keeps the tip above the work surface. It estimates position from the arm model and requires visual checks for physical clearance.

With both tool offsets set to zero, calibrate the shoulder and elbow to control the wrist pivot. Leaving the base reference blank holds the current base command during manual jog. Save tested base limits to enable the floor preview. **Run L** checks the full path before it moves. A wrist-only trace first moves to a raised starting pose, then traces a straight reach followed by a short base arc at the same height. With base-angle calibration, the sideways leg is straight. With pen offsets and wrist pitch calibrated, the raised L starts from the current pose. **Hold trace** stops the trace and holds the current command.

### Draw from the sketchpad

Open **Sketch** to draw with the mouse or add an L or square. Set **Longest side (mm)** to choose the physical size. With only the wrist calibrated, **Check path** checks a raised preview centered around the current position, or home while PWM is off. Use **Air trace** with the arm enabled to run that preview.

1. Mount the pen and finish **Setup** with its offsets, wrist pitch readings, and tested limits for all four joints. Keep the pen at the intended drawing angle in the home pose.
2. Tape the paper down. In **Teach paper**, jog the tip to just touch the upper-left point of a reachable drawing area, a mark directly right of it, and a mark directly below it. Record each point. Set the lift and choose **Use paper area**. The marks use the commanded pen position. Teach them again after moving the paper or reopening the joystick.
3. In **Sketch**, use **Check path**, then **Air trace** to preview over the marked area. If that looks right, choose **Draw on paper**. The controller centers the drawing in the marked rectangle, preserves its proportions and stroke order, and lifts the pen between strokes and at the end. The app checks the full route against the saved travel limits before sending it.

The sketchpad uses calibrated geometry and taught marks. The camera can help check the motion, and the app can run without a camera feed.
