# Setup and calibration

Use the [README](README.md) to reproduce the video presentation. The procedures here cover the hardware and the Windows application.

## Wiring

| Connection | Destination |
| --- | --- |
| Mega SDA (pin 20) and SCL (pin 21) | PCA9685 SDA and SCL, address 0x40 |
| Mega 5 V and GND | PCA9685 logic VCC and GND |
| External servo supply | PCA9685 V+ and GND, with a ground shared with the Mega |
| PCA9685 CH 0 | Base yaw |
| PCA9685 CH 1 | Shoulder |
| PCA9685 CH 2 | Elbow |
| PCA9685 CH 3 | Wrist pitch |
| PCA9685 CH 4 | Wrist roll |
| PCA9685 CH 5 | Gripper, unused in the writing setup |

The writing arm uses the ROT3U frame and a three-crayon holder. Power the Mega over USB and use a separate regulated supply rated for the connected servos. The video shows the bench supply set to 5.0 V. The firmware communicates at 115200 baud.

## Prepare the demo park pose

Support the arm and leave external servo power off while setting the initial commands.

1. Connect the app to the Mega, open **Arm control**, and select CH 0–4. Leave CH 5 unchecked.
2. Confirm the support checkbox and press **Enable selected at home**. Set the five targets to the park values below. Use the arrow keys on a focused slider for 5 µs increments.
3. Choose **Move together**. Wait until all five **Commanded** values match the table. The [RGB setup](camera_processing/calibration/demo-abc-hello.json) uses this exact start and end pose.
4. With the arm clear to settle into the raised pose, turn on external servo power. Verify the green crayon is selected at park and the holder clears both the paper and nearby equipment.

| Demo park | CH 0 | CH 1 | CH 2 | CH 3 | CH 4 | CH 5 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Commanded pulse in µs | 1380 | 1840 | 820 | 2125 | 1745 | Off |

| Crayon | CH 4 pulse in µs |
| --- | ---: |
| Red | 2445 |
| Green | 1745 |
| Blue | 1045 |

## Joint control and text calibration

- In single-joint calibration, select the actual PCA9685 channel. Verify the home pulse and usable endpoints with small jogs while watching for clearance. With PWM off, enable **Use saved jog limits** to apply the measured limits. The app stores these settings under the current user's local application data in the DrawingRobot folder.
- In **Arm Control**, **Use saved travel limits** applies the stored ranges to group motion. The firmware accepts pulses between 500 and 2500 µs, with up to 3000 µs for wrist pitch. Determine the physical range on the assembled arm before moving. The Mega acknowledges coordinated updates and limits step size to 5 µs per joint.
- Text playback checks the selected channels, exact park pose, pulse limits, and path length before sending movement. Color changes happen at the setup's raised roll-change pose. **Air trace** leaves the crayon above the sheet. The controller reports commanded pulses, so use the arm or a camera to check the actual position.
- Text profiles specify the raised park and transit poses, each crayon's wrist-roll pulse, and measured contact rows. Each row stores paper reach in millimeters followed by shoulder, elbow, and pitch pulses. Record contact where the crayon touches before the holder does. Recheck clearance during a raised roll sweep when the holder changes.
- The RGB profile includes two preset placements and optional shoulder adjustments for the drawing strokes. The extra adjustments for the tops of C and O apply to those letters using the default demo crayon. The [black-crayon setup](camera_processing/calibration/text-setup-black.json) is available for the earlier mount.
- To sample the alphabet on a sheet, use separate runs of **ABC**, **DEFGH**, **IJKLM**, **NOPQR**, **STUVW**, and **XYZ**. Park before moving the paper to the next clean strip. Text length is limited by the taught strip and the number of motion steps.

## Sketchpad and Cartesian control

The end-effector joystick uses the arm's saved geometry and servo angle measurements. Enter the shoulder height, both link lengths, and the tip offsets in **Setup**. Measure each joint at two clear pulses and save its lower and upper travel. Calibrate again after changing the linkage or holder.

Use **Teach paper** to record light contact at three points on the secured sheet, starting at the upper left, then directly right, then directly below the first point. Set the lift and choose **Use paper area**. In **Sketch**, draw freehand, select a built-in shape, or import an OpenCV stroke file. Set the longest side in millimeters, then check and air-trace the path before drawing.

## Cameras and OpenCV

**Cameras…** opens optional top and side previews with the Microsoft Edge WebView2 Runtime. Assign the two camera devices and enable **Share locally** if using the OpenCV capture tool. Sharing makes the latest frame pair available to processes under the same Windows user account. Stop sharing when finished. The app does not record or upload the previews.

From PowerShell in the repo, install the Python tools and capture a top frame. An overhead photo can also be supplied directly. Keep the four corners of a known-size sheet and the drawing visible.

```powershell
py -3 -m venv .venv
& .\.venv\Scripts\python.exe -m pip install -r .\camera_processing\requirements.txt
& .\.venv\Scripts\python.exe .\camera_processing\scan_drawing.py capture "$env:TEMP\robot-top.png"
& .\.venv\Scripts\python.exe .\camera_processing\scan_drawing.py calibrate "$env:TEMP\robot-top.png" "$env:TEMP\robot-paper.json" --paper letter
& .\.venv\Scripts\python.exe .\camera_processing\scan_drawing.py scan "$env:TEMP\robot-top.png" "$env:TEMP\robot-paper.json" "$env:TEMP\robot-scan" --ink blue
```

Click the four paper corners from top left clockwise and press Enter. For RGB lettering, scan once per color with `--ink red`, `--ink green`, or `--ink blue`. The scanner corrects perspective, extracts strokes, and saves an overlay and a stroke JSON file. Inspect the overlay before using **Sketch → Import scan…**. Recalibrate when the paper or camera moves.

| Script | Use |
| --- | --- |
| [scan_drawing.py](camera_processing/scan_drawing.py) | Capture, calibrate, and measure paper strokes. Use its scan help for region, outline, and circle options. |
| [track_wrist.py](camera_processing/track_wrist.py) | Log the wrist's pixel path from a raised trace in the top-camera feed. |
| [make_circle_path.py](camera_processing/make_circle_path.py) | Generate a circle from measured reach and contact poses. |
| [make_demo_text.py](camera_processing/make_demo_text.py) | Preview uppercase text and export single-crayon pulse paths from a measured contact profile. |

The [standalone prototype](drawing_arm/drawing_arm.ino) uses a physical joystick and a separate turret calibration. The presentation uses the desktop app and its USB serial controller sketch.
