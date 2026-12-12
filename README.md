# Drawing Robot

A Windows sketchpad and joystick for a ROT3U robotic arm driven by an ELEGOO Mega 2560 and a PCA9685. Draw freehand or add an L or square, choose the physical size, and preview the motion above the work surface. With a mounted, calibrated pen, the app maps the sketch onto a taught paper area and lifts the pen between strokes.

## Run the demo

1. With the arm supported and servo power off, connect the Mega over USB. If the Mega needs firmware, open [servo_calibration.ino](servo_calibration/servo_calibration.ino) in Arduino IDE, install the **Adafruit PWM Servo Driver Library**, and upload to the **Arduino Mega 2560**. This is the firmware for the Windows app.
2. On Windows, install the **.NET 8 SDK** and run [Start Calibration.cmd](servo_calibration/desktop/Start%20Calibration.cmd). Select the Mega's COM port and click **Connect**. The demo laptop used **COM3**.
3. Verify the saved joint homes and travel limits on the actual arm. Open **Arm control → End effector joystick**. Once the arm is clear and supported, turn on external servo power and choose **Enable at home**.
4. Open **Sketch**, choose **Add L** or draw freehand, and set **Longest side (mm)**. Use **Check path** first, then **Air trace** to preview above the surface. The tested demo used a 1.5 mm L.

## Hardware and calibration

| Connection | Mapping |
| --- | --- |
| Mega SDA (20) and SCL (21) | PCA9685 SDA and SCL, address `0x40` |
| Mega 5 V and GND | PCA9685 logic VCC and GND |
| External servo supply | PCA9685 V+ and GND, with common ground to the Mega |
| PCA9685 CH 0–3 | Base, shoulder, elbow, wrist pitch |

The demo arm uses 25 kg-class servos on the base and shoulder and a 20 kg-class servo at the elbow. The wrist model uses a **127 mm** shoulder height and **101.6 mm** for each link. The table records the last saved settings for this physical arm.

| Joint | Home (µs) | Saved limits (µs) | Wrist-model angle samples |
| --- | ---: | --- | --- |
| Base | 1530 | 1520–1545 | 1520 µs at −0.70°, 1545 µs at +1.05° |
| Shoulder | 1525 | 1500–2000 | 1515 µs at −5.8°, 1675 µs at +6.8° |
| Elbow | 1375 | 1350–1450 | 1350 µs at −40°, 1425 µs at −35.5° |
| Wrist pitch | 1525 | Pending | Pending |

The wrist-only model limits its moves to the sampled pulse intervals. Use these readings as a reference for the demo arm and recheck them after moving a horn or replacing a servo. The app saves settings on each Windows computer under `%LOCALAPPDATA%\DrawingRobot`.

## Draw on paper

1. Mount the pen. In **Setup**, enter the pen-tip offsets and the two wrist-pitch angle readings. Save tested travel limits for all four joints.
2. Tape down the paper and open **Teach paper**. Use the joystick to bring the pen tip into light contact at three reachable marks. Record the top-left mark, a mark to its right, and a mark directly below it. Set the pen lift and choose **Use paper area**.
3. In **Sketch**, use **Check path** and **Air trace** to preview the scaled drawing over the marked area. Choose **Draw on paper** for ink. Teach the paper again if it moves or you reopen the joystick.

The wrist traced the sample L on hardware at a constant commanded height. The overhead view left actual height unverified. The two-stroke ink route and pen lifts passed a software test. The first physical ink test is pending the pen mount and calibration. The app uses the arm geometry and taught marks to plan motion. A camera is optional for observing the result.

See [the project handoff](HANDOFF.md#desktop-servo-calibration) for the detailed calibration steps. The [standalone joystick and pen-turret sketch](drawing_arm/drawing_arm.ino) is an earlier prototype that requires its own hardware and calibration.
