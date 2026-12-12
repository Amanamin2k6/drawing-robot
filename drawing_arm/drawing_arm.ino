// drawing_arm.ino — ROT3U 6DOF arm as a 3-DOF joystick drawing robot with pen revolver
// Hardware: ELEGOO Mega 2560 + PCA9685 (I2C 0x40) + MG996R servos
// Library:  Adafruit PWM Servo Driver Library (Arduino Library Manager)
// STATUS:   UNTESTED — never compiled or run on hardware. IK math hand-checked only.

#include <Wire.h>
#include <Adafruit_PWMServoDriver.h>
#include <math.h>

Adafruit_PWMServoDriver pwm(0x40);

// ---------- Measure on YOUR arm (mm) — placeholders ----------
const float BASE_H    = 75;   // table -> shoulder axis
const float L_UPPER   = 105;  // shoulder axis -> elbow axis
const float L_FORE    = 95;   // elbow axis -> wrist-pitch axis
const float TOOL_X    = 60;   // wrist-pitch axis -> revolver centre
const float TOOL_DROP = 45;   // revolver centre -> pen tip

// ---------- Drawing area (x = forward, y = left, z = up from paper) ----------
const float X_MIN = 110, X_MAX = 200, Y_MIN = -80, Y_MAX = 80;
const float Z_DOWN = -2;      // slightly into the paper; spring absorbs it
const float Z_UP   = 15;

// ---------- Servo calibration ----------
// offset = servo angle when the joint is at its ZERO pose:
//   base: pointing straight forward     shoulder: upper arm horizontal
//   elbow: forearm in line with upper   wrist: tool in line with forearm
// sign = +1 or -1 so positive angles go the right way (shoulder/elbow: up = +)
struct Joint { uint8_t ch; float offset; float sign; };
Joint joints[4] = { {0, 90, +1}, {1, 90, +1}, {2, 90, +1}, {3, 90, +1} };

const uint8_t CH_ROLL = 4;    // wrist roll = pen revolver
const int NUM_COLORS = 4;
const float TURRET_ANGLE[NUM_COLORS] = { 0, 60, 120, 180 };
const int US_MIN = 500, US_MAX = 2500;               // MG996R pulse range

// ---------- Control ----------
const int JOY_X = A0, JOY_Y = A1;
const float MAX_SPEED = 40;     // mm/s – keep slow for MG996R
const float DEADZONE = 0.08;

float px = 150, py = 0, pz = Z_UP;
bool penDown = false, manual = false;
int color = 0, joyX0 = 512, joyY0 = 512;

struct Btn { int pin; bool prev; unsigned long t; };
Btn penBtn = { 2, false, 0 };
Btn colorBtn[NUM_COLORS] = { {3,false,0}, {4,false,0}, {5,false,0}, {6,false,0} };

// ---------- Low level ----------
void writeServo(uint8_t ch, float deg) {
  deg = constrain(deg, 0, 180);
  pwm.writeMicroseconds(ch, (uint16_t)(US_MIN + (US_MAX - US_MIN) * deg / 180.0));
}

// q[0]=base yaw, q[1]=shoulder (from horizontal), q[2]=elbow (relative), q[3]=wrist
bool ik(float x, float y, float z, float q[4]) {
  float r  = sqrt(x*x + y*y);
  float rw = r - TOOL_X;                    // wrist axis: horizontal distance
  float hw = z + TOOL_DROP - BASE_H;        // wrist axis: height vs shoulder
  float c2 = (rw*rw + hw*hw - L_UPPER*L_UPPER - L_FORE*L_FORE) / (2*L_UPPER*L_FORE);
  if (c2 < -0.98 || c2 > 0.98) return false;
  float t2 = -acos(c2);                                    // elbow-up solution
  float t1 = atan2(hw, rw) + atan2(L_FORE*sin(-t2), L_UPPER + L_FORE*cos(t2));
  q[0] = degrees(atan2(y, x));
  q[1] = degrees(t1);
  q[2] = degrees(t2);
  q[3] = -(q[1] + q[2]);                                   // keep tool level
  return true;
}

bool applyPose(float x, float y, float z) {
  float q[4];
  if (!ik(x, y, z, q)) return false;
  for (int i = 0; i < 4; i++)
    writeServo(joints[i].ch, joints[i].offset + joints[i].sign * q[i]);
  return true;
}

void rampZ(float target) {                                 // smooth pen up/down
  while (fabs(pz - target) > 0.5) {
    pz += constrain(target - pz, -1.5, 1.5);
    applyPose(px, py, pz);
    delay(20);
  }
  pz = target;
  applyPose(px, py, pz);
}

// ---------- Inputs ----------
float readAxis(int pin, int center) {
  float v = (analogRead(pin) - center) / 512.0;
  if (fabs(v) < DEADZONE) return 0;
  float s = constrain(sq((fabs(v) - DEADZONE) / (1 - DEADZONE)), 0, 1);
  return v > 0 ? s : -s;
}

bool fell(Btn &b) {
  bool down = digitalRead(b.pin) == LOW;
  if (down != b.prev && millis() - b.t > 30) { b.prev = down; b.t = millis(); return down; }
  return false;
}

void setPen(bool down) { penDown = down; rampZ(down ? Z_DOWN : Z_UP); }

void changeColor(int i) {
  if (i == color) return;
  bool wasDown = penDown;
  if (wasDown) rampZ(Z_UP);
  writeServo(CH_ROLL, TURRET_ANGLE[i]);
  delay(600);
  color = i;
  if (wasDown) rampZ(Z_DOWN);
  Serial.print(F("Color ")); Serial.println(i + 1);
}

// Serial calibration: "3 110" -> channel 3 to 110 deg (manual mode); "go" -> resume
void handleSerial() {
  if (!Serial.available()) return;
  String s = Serial.readStringUntil('\n'); s.trim();
  if (s == "go") { manual = false; Serial.println(F("Joystick mode")); return; }
  int sp = s.indexOf(' ');
  if (sp > 0) {
    manual = true;
    int ch = s.substring(0, sp).toInt();
    float deg = s.substring(sp + 1).toFloat();
    writeServo(ch, deg);
    Serial.print(F("ch ")); Serial.print(ch); Serial.print(F(" -> ")); Serial.println(deg);
  }
}

// ---------- Main ----------
void setup() {
  Serial.begin(115200);
  Serial.setTimeout(50);
  pwm.begin();
  pwm.setOscillatorFrequency(27000000);
  pwm.setPWMFreq(50);

  pinMode(penBtn.pin, INPUT_PULLUP);
  for (auto &b : colorBtn) pinMode(b.pin, INPUT_PULLUP);
  joyX0 = analogRead(JOY_X);        // leave the stick centred at power-up
  joyY0 = analogRead(JOY_Y);

  writeServo(CH_ROLL, TURRET_ANGLE[0]);
  applyPose(px, py, pz);
  delay(1000);
  Serial.println(F("Ready. Send '<ch> <deg>' to calibrate, 'go' to resume."));
}

void loop() {
  static unsigned long last = millis();
  handleSerial();
  if (manual) return;

  if (fell(penBtn)) setPen(!penDown);
  for (int i = 0; i < NUM_COLORS; i++) if (fell(colorBtn[i])) changeColor(i);

  unsigned long now = millis();
  if (now - last < 20) return;                       // 50 Hz
  float dt = (now - last) / 1000.0;
  last = now;

  float jx = -readAxis(JOY_Y, joyY0);                // stick up   = forward (+x)
  float jy = -readAxis(JOY_X, joyX0);                // stick left = left    (+y)
  float nx = constrain(px + jx * MAX_SPEED * dt, X_MIN, X_MAX);
  float ny = constrain(py + jy * MAX_SPEED * dt, Y_MIN, Y_MAX);

  if (applyPose(nx, ny, pz)) { px = nx; py = ny; }
}
