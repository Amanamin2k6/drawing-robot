# Writing Robot

A five-axis robotic arm that writes uppercase block letters on paper. A Windows app turns typed text into servo motion, lifts the crayon between strokes, and rotates the holder to select red, green, or blue. An Arduino Mega 2560 drives the arm through a PCA9685 PWM board.

## Reproduce the presentation

The presentation shows coordinated joint control at **0:26**, the red, green, and blue **ABC** run starting at **0:29**, and the all-blue **HELLO** run starting at **1:27**. Both jobs return the arm to the raised park pose and select green. The paper result is shown at **2:13**.

1. Install the **.NET 8 SDK** on Windows. Upload the [controller sketch](servo_calibration/servo_calibration.ino) to an Arduino Mega 2560 using the Arduino IDE and the **Adafruit PWM Servo Driver Library**.
2. Connect the Mega over USB and run [Start Calibration.cmd](servo_calibration/desktop/Start%20Calibration.cmd). Select the Mega's serial port and click **Connect**.
3. Secure a blank sheet. With the arm supported and external servo power off, prepare the five drawing channels at the raised park pose. Follow the [park setup and wiring guide](HANDOFF.md#prepare-the-demo-park-pose).
4. Open **Arm Control → Write text…** and load the [RGB demo setup](camera_processing/calibration/demo-abc-hello.json). Check that the paper, crayon holder, and surrounding area are clear. Turn on servo power when the arm can settle freely into the park pose.
5. Enter **A, B, C**, choose **Check path**, and run **Air trace** on a newly positioned sheet. Choose **Draw on paper** and confirm the job. The default colors are red A, green B, and blue C.
6. After ABC completes and the arm parks, reopen **Write text…** and enter **hello**. The preview and path use uppercase **HELLO**, all in blue by default. Check the raised path and draw again. The supplied setup places this word beside ABC on the same sheet.

The motion prompt shows the number of coordinated segments and an estimated duration. **Hold position** stops a running job at its current commanded pose. **Signal off** releases PWM, so support the arm before using it.

## Write your own text

The app and the Python text tool share one [A–Z stroke font](camera_processing/alphabet.json). The app converts lowercase input to uppercase, uses spaces as gaps, and skips commas. Select letters in the text field and click an available crayon color to change their strokes. The preview displays the colors and geometry the planner will use.

A text setup defines the reachable strip, park pose, crayon roll positions, and contact heights. Use **Check path** before drawing. Shorten a job or use fewer color changes if it exceeds the motion budget. For custom text, a smaller letter height can help a word fit the strip. The supplied RGB setup records the demo arm's contact calibration. Verify it again if the holder, crayons, paper position, or arm geometry changes.

## Repository contents

| Path | Purpose |
| --- | --- |
| [servo_calibration/desktop](servo_calibration/desktop) | Windows joint control, text preview and playback, sketchpad, and local camera previews |
| [servo_calibration/servo_calibration.ino](servo_calibration/servo_calibration.ino) | USB serial controller for the Mega and PCA9685 |
| [camera_processing](camera_processing) | Shared alphabet, demo calibration, and OpenCV tools for measuring or importing a paper drawing |
| [HANDOFF.md](HANDOFF.md) | Wiring, calibration, motion controls, and camera workflow |
| [drawing_arm](drawing_arm) | Earlier standalone joystick prototype |

The presentation video and the STL files are separate submission items.
