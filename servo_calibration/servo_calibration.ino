#include <Wire.h>
#include <Adafruit_PWMServoDriver.h>
#include <stdlib.h>
#include <string.h>

const uint8_t DRIVER_ADDRESS = 0x40;
const uint8_t JOINT_COUNT = 6;
Adafruit_PWMServoDriver pwm(DRIVER_ADDRESS);
const int CENTER = 1500;
const int MIN_PULSE = 500;
const int MAX_PULSE = 2500;
const uint8_t WRIST_PITCH_CHANNEL = 3;
const int WRIST_PITCH_MAX_PULSE = 3000;
const int JOG_STEP = 5;
const unsigned long HEARTBEAT_TIMEOUT = 1500;

bool driverReady = false;
int activeChannel = -1;
int activePulse = CENTER;
bool groupActive = false;
int groupPulses[JOINT_COUNT] = {};
float ticksPerMicrosecond;
unsigned long lastHeartbeat;
unsigned long lastStopAttempt;
char line[40];
uint8_t length = 0;
bool overflow = false;

void reportPosition() {
  Serial.print(F("POS "));
  Serial.print(activeChannel);
  Serial.print(' ');
  Serial.println(activePulse);
}

int maximumPulseForChannel(uint8_t channel) {
  return channel == WRIST_PITCH_CHANNEL ? WRIST_PITCH_MAX_PULSE : MAX_PULSE;
}

uint16_t pulseTicks(int pulse) {
  return pulse > 0 ? static_cast<uint16_t>(pulse * ticksPerMicrosecond + 0.5f) : 4096;
}

bool writeGroup(const int pulses[JOINT_COUNT]) {
  // Auto-increment is enabled by setPWMFreq. Update all six channels in one bus transaction.
  uint8_t bytes[1 + 4 * JOINT_COUNT] = { PCA9685_LED0_ON_L };
  for (uint8_t channel = 0; channel < JOINT_COUNT; channel++) {
    const uint16_t ticks = pulseTicks(pulses[channel]);
    bytes[3 + 4 * channel] = lowByte(ticks);
    bytes[4 + 4 * channel] = highByte(ticks);
  }
  Wire.beginTransmission(DRIVER_ADDRESS);
  Wire.write(bytes, sizeof(bytes));
  return Wire.endTransmission() == 0;
}

void signalOff() {
  const int off[JOINT_COUNT] = {};
  if ((groupActive && !writeGroup(off)) ||
      (activeChannel >= 0 && pwm.setPWM(activeChannel, 0, 4096) != 0)) {
    Serial.println(F("ERR Could not turn PWM off. Switch off servo power."));
    return;
  }
  activeChannel = -1;
  groupActive = false;
  Serial.println(F("OFF"));
}

void handleGroup(const char *next, bool arming) {
  if (activeChannel >= 0) {
    Serial.println(F("ERR Turn off single-joint PWM before enabling a group."));
    return;
  }
  if (arming && groupActive) {
    Serial.println(F("ERR Turn off group PWM before setting a new home pose."));
    return;
  }

  int requested[JOINT_COUNT] = {};
  bool anySelected = false;
  for (uint8_t channel = 0; channel < JOINT_COUNT; channel++) {
    char *end;
    long pulse = strtol(next, &end, 10);
    const char delimiter = channel + 1 == JOINT_COUNT ? '\0' : ' ';
    if (end == next || *end != delimiter || (pulse != 0 && (pulse < MIN_PULSE || pulse > maximumPulseForChannel(channel)))) {
      Serial.println(F("ERR Invalid group position."));
      return;
    }
    const int previous = groupPulses[channel];
    if ((!groupActive && !arming && pulse != 0 && pulse != CENTER) ||
        (groupActive && ((pulse == 0) != (previous == 0) || labs(pulse - previous) > JOG_STEP))) {
      Serial.println(F("ERR Enable the group at home, then jog in 5 us steps."));
      return;
    }
    requested[channel] = static_cast<int>(pulse);
    anySelected |= pulse != 0;
    next = end + 1;
  }
  if (!anySelected) {
    Serial.println(F("ERR Select at least one joint."));
    return;
  }

  groupActive = true;
  lastHeartbeat = millis();
  if (!writeGroup(requested)) {
    Serial.println(F("ERR Could not set group PWM."));
    signalOff();
    return;
  }
  memcpy(groupPulses, requested, sizeof(groupPulses));
  Serial.print(F("GROUP"));
  for (int pulse : groupPulses) {
    Serial.print(' ');
    Serial.print(pulse);
  }
  Serial.println();
}

void handleCommand(const char *command) {
  if (!driverReady) {
    Serial.println(F("ERR PCA9685 unavailable at 0x40."));
    return;
  }

  if (strcmp(command, "HELLO") == 0) {
    Serial.println(F("SERVO_CAL_V1"));
    return;
  }
  if (strcmp(command, "CAPS") == 0) {
    Serial.println(F("ARM_GROUP_V1"));
    Serial.println(F("ARM_HOME_V1"));
    return;
  }
  if (strcmp(command, "PING") == 0) {
    lastHeartbeat = millis();
    Serial.println(F("PONG"));
    return;
  }
  if (strcmp(command, "OFF") == 0) {
    signalOff();
    return;
  }

  if ((command[0] == 'G' || command[0] == 'H') && command[1] == ' ') {
    handleGroup(command + 2, command[0] == 'H');
    return;
  }

  const bool arming = command[0] == 'A';
  if ((!arming && command[0] != 'P') || command[1] != ' ') return;
  if (groupActive) {
    Serial.println(F("ERR Turn off group PWM before enabling a single joint."));
    return;
  }
  if (arming && activeChannel >= 0) {
    Serial.println(F("ERR Turn off single-joint PWM before setting a new home pulse."));
    return;
  }
  char *end;
  const char *channelStart = command + 2;
  long channel = strtol(channelStart, &end, 10);
  if (end == channelStart || *end != ' ' || channel < 0 || channel >= JOINT_COUNT) {
    Serial.println(F("ERR Invalid channel."));
    return;
  }
  const char *pulseStart = end + 1;
  long pulse = strtol(pulseStart, &end, 10);
  if (end == pulseStart || *end || pulse < MIN_PULSE || pulse > maximumPulseForChannel(channel)) {
    Serial.println(F("ERR Invalid pulse."));
    return;
  }
  if ((activeChannel < 0 && !arming && pulse != CENTER) ||
      (activeChannel >= 0 && (channel != activeChannel || labs(pulse - activePulse) > JOG_STEP))) {
    Serial.println(F("ERR Enable one channel at home, then jog in 5 us steps."));
    return;
  }

  // Remember which output to turn off even if an I2C write fails partway.
  activeChannel = static_cast<int>(channel);
  lastHeartbeat = millis();
  if (pwm.setPWM(activeChannel, 0, pulseTicks(static_cast<int>(pulse))) != 0) {
    Serial.println(F("ERR Could not set PWM."));
    signalOff();
    return;
  }
  activePulse = static_cast<int>(pulse);
  reportPosition();
}

void setup() {
  Serial.begin(115200);
  Wire.begin();
  Wire.setWireTimeout(25000, true);
  if (!pwm.begin()) return;
  pwm.setPWMFreq(50);
  for (uint8_t channel = 0; channel < 16; channel++) {
    if (pwm.setPWM(channel, 0, 4096) != 0) return;
  }
  ticksPerMicrosecond = (pwm.getOscillatorFrequency() / 1000000.0f) / (pwm.readPrescale() + 1);
  driverReady = true;
}

void loop() {
  // Limit work per pass so serial traffic cannot starve the watchdog.
  for (uint8_t count = 0; count < 32 && Serial.available(); count++) {
    char next = Serial.read();
    if (next == '\r') continue;
    if (next == '\n') {
      line[length] = '\0';
      if (!overflow && length) handleCommand(line);
      length = 0;
      overflow = false;
    } else if (length < sizeof(line) - 1) {
      line[length++] = next;
    } else {
      overflow = true;
    }
  }

  const unsigned long now = millis();
  if ((activeChannel >= 0 || groupActive) && now - lastHeartbeat >= HEARTBEAT_TIMEOUT &&
      now - lastStopAttempt >= 250) {
    lastStopAttempt = now;
    signalOff();
  }
}
