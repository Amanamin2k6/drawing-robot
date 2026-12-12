using System.Diagnostics;

namespace ServoCalibration;

internal sealed class ArmWindow : Form
{
    private const int Step = 5;
    private const int FrameIntervalMs = 80;
    internal static readonly string[] JointNames = ["Base", "Shoulder", "Elbow", "Wrist pitch", "Wrist roll", "Gripper"];
    private static readonly Color Accent = Color.FromArgb(0, 106, 97);

    private readonly Func<string, bool> send;
    private readonly Action<string> disconnect;
    private readonly IReadOnlyDictionary<int, Travel> limits;
    private readonly bool homeSupported;
    private readonly JointRow[] joints;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Label status = new();
    private readonly CheckBox supported = new()
    {
        Text = "Arm is supported and the selected joints are clear to move",
        AutoSize = true
    };
    private readonly Button enable, move, hold, off, joystick;
    private EffectorWindow? effector;
    private int[] current = new int[JointNames.Length];
    private int[]? pending;
    private CoordinatedMove? movement;
    private bool connected = true;
    private bool stopping;
    private bool closing;
    private string? stopReason;
    private long lastFrame;
    private long commandSent;
    private int frame;

    internal ArmWindow(Func<string, bool> send, Action<string> disconnect, IReadOnlyDictionary<int, Travel> limits,
        bool homeSupported)
    {
        this.send = send;
        this.disconnect = disconnect;
        this.limits = limits;
        this.homeSupported = homeSupported;
        Text = "Drawing Robot — Arm Control";
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new Size(Pixels(716), Pixels(595));
        BackColor = Color.FromArgb(246, 248, 246);
        ForeColor = Color.FromArgb(25, 44, 52);
        Font = new Font("Segoe UI", 10);

        Add(new Label { Text = "Coordinated arm control", Font = new Font("Segoe UI", 23, FontStyle.Bold) }, 24, 16, 460, 50);
        joystick = MakeButton("End effector joystick…", 489, 25, 199, (_, _) => OpenJoystick());
        Add(status, 28, 71, 660, 31);
        Add(new Label { Text = "Joint", AutoSize = true }, 29, 112, 110, 25);
        Add(new Label { Text = "Commanded", AutoSize = true }, 224, 112, 103, 25);
        Add(new Label { Text = "Target", AutoSize = true }, 345, 112, 140, 25);
        Add(new Label { Text = "Travel limits", AutoSize = true }, 561, 112, 130, 25);

        joints = new JointRow[JointNames.Length];
        for (int channel = 0; channel < joints.Length; channel++)
        {
            int y = 145 + channel * 47;
            Travel? travel = limits.GetValueOrDefault(channel);
            int home = travel?.StartPulse ?? Travel.DefaultHome;
            var chosen = new CheckBox { Text = $"CH {channel}   {JointNames[channel]}", AutoSize = true };
            var actual = new Label { Text = "Off" };
            var slider = new TrackBar
            {
                AutoSize = false, TickStyle = TickStyle.None, AccessibleName = $"{JointNames[channel]} target",
                Minimum = ((travel?.Lower ?? Math.Max(1000, home - 25)) + Step - 1) / Step,
                Maximum = (travel?.Upper ?? Math.Min(2000, home + 25)) / Step
            };
            slider.Value = home / Step;
            var target = new Label();
            var range = new Label { Text = $"{slider.Minimum * Step}–{slider.Maximum * Step} µs" };
            joints[channel] = new JointRow(chosen, actual, slider, target, home);
            Add(chosen, 28, y, 185, 26);
            Add(actual, 224, y + 2, 99, 25);
            Add(slider, 337, y - 2, 140, 32);
            Add(target, 484, y + 2, 73, 25);
            Add(range, 561, y + 2, 122, 25);
            chosen.CheckedChanged += (_, _) => Render();
            slider.ValueChanged += (_, _) => Render();
        }

        Add(supported, 28, 432, 657, 29);
        enable = MakeButton("Enable selected at home", 28, 473, 204, (_, _) => ArmSelected(), Accent);
        move = MakeButton("Move together", 241, 473, 152, (_, _) => StartMove(), Accent);
        hold = MakeButton("Hold position", 402, 473, 137, (_, _) => HoldPosition());
        off = MakeButton("Signal off", 548, 473, 140, (_, _) => Stop(), Color.FromArgb(158, 59, 43));
        Add(new Label { Text = "Set wider travel in single-joint calibration. Each move uses the displayed limits." }, 28, 525, 660, 29);
        Add(new Label { Text = "If a joint stalls, support the arm and switch off servo power." }, 28, 555, 660, 29);
        supported.CheckedChanged += (_, _) =>
        {
            if (!supported.Checked && HasOutput) Stop();
            Render();
        };
        status.Text = "Select the joints to drive, then set their target positions.";
        Render();
    }

    private bool HasOutput => current.Any(pulse => pulse != 0) || pending != null || stopping;
    private bool IsArmed => current.Any(pulse => pulse != 0);
    private int[] Targets() => joints.Select(joint => joint.Chosen.Checked ? joint.Slider.Value * Step : 0).ToArray();
    private int Pixels(int logical) => (int)Math.Round(logical * DeviceDpi / 96.0);

    private void Add(Control control, int x, int y, int width, int height)
    {
        control.SetBounds(Pixels(x), Pixels(y), Pixels(width), Pixels(height));
        Controls.Add(control);
    }

    private Button MakeButton(string text, int x, int y, int width, EventHandler action, Color? fill = null)
    {
        var button = new Button
        {
            Text = text, FlatStyle = FlatStyle.Flat, BackColor = fill ?? Color.White,
            ForeColor = fill.HasValue ? Color.White : ForeColor
        };
        button.FlatAppearance.BorderColor = fill ?? Color.FromArgb(204, 215, 211);
        button.Click += action;
        Add(button, x, y, width, 37);
        return button;
    }

    private void Render()
    {
        bool idle = connected && !stopping && pending == null && movement == null;
        for (int channel = 0; channel < joints.Length; channel++)
        {
            JointRow joint = joints[channel];
            joint.Chosen.Enabled = idle && !IsArmed;
            joint.Slider.Enabled = idle && joint.Chosen.Checked;
            joint.Commanded.Text = current[channel] == 0 ? "Off" : $"{current[channel]} µs";
            joint.Target.Text = joint.Chosen.Checked ? $"{joint.Slider.Value * Step} µs" : "—";
        }
        enable.Enabled = idle && !IsArmed && supported.Checked && joints.Any(joint => joint.Chosen.Checked) &&
            (homeSupported || joints.All(joint => !joint.Chosen.Checked || joint.Home == Travel.DefaultHome));
        move.Enabled = idle && IsArmed && !Targets().SequenceEqual(current);
        hold.Enabled = connected && movement != null && !stopping;
        off.Enabled = connected && HasOutput && !stopping;
        joystick.Enabled = idle && !IsArmed;
        effector?.UpdateArm(current, pending != null, stopping, connected);
    }

    private void OpenJoystick()
    {
        using var window = new EffectorWindow(limits, SendFrame, () => Stop(), homeSupported);
        effector = window;
        try { window.ShowDialog(this); }
        finally
        {
            effector = null;
            if (connected && HasOutput && !stopping) Stop();
        }
    }

    private void ArmSelected()
    {
        status.Text = "Enabling selected joints at their home pulses…";
        SendFrame(joints.Select(joint => joint.Chosen.Checked ? joint.Home : 0).ToArray(), arming: true);
    }

    private void StartMove()
    {
        movement = new CoordinatedMove(current, Targets());
        if (movement.Frames == 0)
        {
            movement = null;
            return;
        }
        frame = 0;
        lastFrame = clock.ElapsedMilliseconds - FrameIntervalMs;
        status.Text = "Moving selected joints together…";
        Render();
    }

    private void HoldPosition()
    {
        movement = null;
        status.Text = "Holding the last commanded positions.";
        Render();
    }

    private void SendFrame(int[] positions, bool arming = false)
    {
        pending = positions;
        commandSent = clock.ElapsedMilliseconds;
        send($"{(arming && homeSupported ? "H" : "G")} {string.Join(' ', positions)}");
        Render();
    }

    private void Stop(string? reason = null)
    {
        movement = null;
        pending = null;
        stopping = true;
        stopReason = reason;
        commandSent = clock.ElapsedMilliseconds;
        status.Text = reason ?? "Turning off group PWM…";
        send("OFF");
        Render();
        if (reason != null) effector?.Report(reason);
    }

    internal void Tick()
    {
        if (!connected) return;
        long now = clock.ElapsedMilliseconds;
        if ((pending != null || stopping) && now - commandSent > 1100)
        {
            disconnect("The Mega did not acknowledge the arm command. Check the arm and switch off servo power.");
            return;
        }
        if (effector != null)
        {
            effector.Tick();
            return;
        }
        if (movement == null || pending != null || stopping || now - lastFrame < FrameIntervalMs) return;
        lastFrame = now;
        SendFrame(movement.At(++frame));
    }

    internal void Receive(string message)
    {
        if (message == "OFF")
        {
            current = new int[joints.Length];
            pending = null;
            movement = null;
            stopping = false;
            string? reason = stopReason;
            status.Text = stopReason ?? "PWM off. You can change the selected joints.";
            stopReason = null;
            Render();
            if (reason != null) effector?.Report(reason);
            if (closing) Close();
            return;
        }
        if (message.StartsWith("ERR ", StringComparison.Ordinal))
        {
            if (stopping) disconnect(message[4..]);
            else Stop(message[4..]);
            return;
        }
        if (stopping) return;
        if (pending == null || message != $"GROUP {string.Join(' ', pending)}")
        {
            Stop("The Mega reported an unexpected arm position.");
            return;
        }

        current = pending;
        pending = null;
        if (movement != null && frame == movement.Frames)
        {
            movement = null;
            status.Text = "All selected targets commanded. PWM remains on.";
        }
        else if (movement == null && status.Text.StartsWith("Enabling", StringComparison.Ordinal))
        {
            status.Text = "Selected joints enabled at home.";
        }
        Render();
    }

    internal void ConnectionLost(string reason)
    {
        connected = false;
        pending = null;
        movement = null;
        stopping = false;
        status.Text = reason;
        Render();
        effector?.Report(reason);
        if (closing) Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (connected && HasOutput && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            closing = true;
            if (!stopping) Stop();
        }
        base.OnFormClosing(e);
    }

    private sealed record JointRow(CheckBox Chosen, Label Commanded, TrackBar Slider, Label Target, int Home);

    private sealed class CoordinatedMove(int[] start, int[] target)
    {
        internal int Frames { get; } = start.Zip(target, (from, to) => Math.Abs(to - from) / Step).Max();

        internal int[] At(int frame) => start.Select((pulse, channel) =>
        {
            int delta = (target[channel] - pulse) / Step;
            // Distribute each joint's steps so every changing joint reaches its target on the last frame.
            int steps = Math.Abs(delta) * frame / Frames;
            return pulse + Math.Sign(delta) * steps * Step;
        }).ToArray();
    }
}
