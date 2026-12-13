using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServoCalibration;

internal sealed class ArmWindow : Form
{
    private const int Step = 5;
    private const int DefaultFrameIntervalMs = 80;
    private const int FastFrameIntervalMs = 60;
    internal static readonly string[] JointNames = ["Base", "Shoulder", "Elbow", "Wrist pitch", "Wrist roll", "Gripper"];
    private static readonly Color Accent = Color.FromArgb(0, 106, 97);

    private readonly Func<string, bool> send;
    private readonly Action<string> disconnect;
    private readonly IReadOnlyDictionary<int, Travel> limits;
    private readonly bool homeSupported;
    private readonly JointRow[] joints;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Label status = new();
    private readonly CheckBox useSavedTravel = new() { Text = "Use saved travel limits", AutoSize = true };
    private readonly CheckBox supported = new()
    {
        Text = "Arm is supported and the selected joints are clear to move",
        AutoSize = true
    };
    private readonly Button enable, move, hold, off, joystick, playPath, writeText;
    private TextCalibration? textCalibration;
    private string? textDraft;
    private decimal textHeight = 20;
    private EffectorWindow? effector;
    private int[] current = new int[JointNames.Length];
    private int[]? pending;
    private CoordinatedMove? movement;
    private Queue<CoordinatedMove>? path;
    private bool connected = true;
    private bool stopping;
    private bool closing;
    private string? stopReason;
    private long lastFrame;
    private long commandSent;
    private int frame;
    private int frameIntervalMs = DefaultFrameIntervalMs;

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
        Add(new Label { Text = "Travel range", AutoSize = true }, 561, 112, 130, 25);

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
                Minimum = Travel.MinimumPulse / Step,
                Maximum = Travel.MaximumPulseFor(channel) / Step
            };
            slider.Value = home / Step;
            var target = new Label();
            var range = new Label { Text = $"{slider.Minimum * Step}–{slider.Maximum * Step} µs" };
            joints[channel] = new JointRow(chosen, actual, slider, target, range, home);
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
        Add(useSavedTravel, 28, 525, 240, 29);
        writeText = MakeButton("Write text…", 304, 519, 176, (_, _) => WriteText());
        playPath = MakeButton("Play pulse path…", 489, 519, 199, (_, _) => PlayPath());
        useSavedTravel.CheckedChanged += (_, _) => UpdateTravelRanges();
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

    private void UpdateTravelRanges()
    {
        for (int channel = 0; channel < joints.Length; channel++)
        {
            JointRow joint = joints[channel];
            Travel? travel = limits.GetValueOrDefault(channel);
            int lower = Travel.MinimumPulse;
            int upper = Travel.MaximumPulseFor(channel);
            if (useSavedTravel.Checked)
            {
                lower = travel?.Lower ?? Math.Max(lower, joint.Home - 25);
                upper = travel?.Upper ?? Math.Min(upper, joint.Home + 25);
            }
            joint.Slider.SetRange((lower + Step - 1) / Step, upper / Step);
            joint.Range.Text = $"{joint.Slider.Minimum * Step}–{joint.Slider.Maximum * Step} µs";
        }
        Render();
    }

    private void Render()
    {
        bool idle = connected && !stopping && pending == null && movement == null;
        useSavedTravel.Enabled = idle && !IsArmed;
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
        playPath.Enabled = idle && IsArmed && supported.Checked;
        writeText.Enabled = idle;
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
        frameIntervalMs = DefaultFrameIntervalMs;
        lastFrame = clock.ElapsedMilliseconds - frameIntervalMs;
        status.Text = "Moving selected joints together…";
        Render();
    }

    private void PlayPath()
    {
        using var picker = new OpenFileDialog
        {
            Title = "Choose an arm pulse path",
            Filter = "Arm pulse path (*.json)|*.json"
        };
        if (picker.ShowDialog(this) != DialogResult.OK || !playPath.Enabled) return;

        try
        {
            var (segments, interval) = ReadPulsePath(picker.FileName);
            StartPath(segments, "Play pulse path", interval);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            status.Text = error is JsonException ? "Choose a valid version 1 pulse path JSON file." : error.Message;
        }
    }

    private void WriteText()
    {
        using var window = new TextDrawingWindow(textCalibration, textDraft, textHeight, playPath.Enabled,
            poses => PathSeconds(BuildPulsePath(poses, playPath.Enabled)));
        DialogResult result = window.ShowDialog(this);
        textCalibration = window.Setup;
        textDraft = window.Draft;
        textHeight = window.LetterHeight;
        if (result != DialogResult.OK || !playPath.Enabled || window.Waypoints == null) return;

        try
        {
            var loaded = BuildPulsePath(window.Waypoints);
            StartPath(loaded, window.InkRun ? "Draw text on paper" : "Trace text in the air");
        }
        catch (InvalidDataException error)
        {
            status.Text = error.Message;
        }
    }

    private static double PathSeconds(Queue<CoordinatedMove> segments, int interval = DefaultFrameIntervalMs) =>
        segments.Sum(segment => segment.Frames) * interval / 1000.0;

    private void StartPath(Queue<CoordinatedMove> segments, string title, int interval = DefaultFrameIntervalMs)
    {
        var choice = MessageBox.Show(this,
            $"Play {segments.Count} coordinated moves in about {PathSeconds(segments, interval):F1} seconds? Keep the arm clear.",
            title, MessageBoxButtons.OKCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
        if (choice != DialogResult.OK || !playPath.Enabled) return;
        path = segments;
        movement = path.Dequeue();
        frame = 0;
        frameIntervalMs = interval;
        lastFrame = clock.ElapsedMilliseconds - frameIntervalMs;
        status.Text = "Playing pulse path. Hold position to stop.";
        Render();
    }

    private (Queue<CoordinatedMove> Segments, int Interval) ReadPulsePath(string filename)
    {
        using var file = File.OpenRead(filename);
        if (file.Length > 1_048_576) throw new InvalidDataException("The pulse path file is too large.");
        var plan = JsonSerializer.Deserialize<PulsePath>(file);
        if (plan is not { Version: 1, Waypoints: not null })
            throw new InvalidDataException("Use a version 1 file with 2 to 512 pulse waypoints.");
        int interval = plan.FrameInterval ?? DefaultFrameIntervalMs;
        if (interval is not (DefaultFrameIntervalMs or FastFrameIntervalMs))
            throw new InvalidDataException("The pulse path frame interval must be 60 or 80 milliseconds.");
        return (BuildPulsePath(plan.Waypoints), interval);
    }

    private Queue<CoordinatedMove> BuildPulsePath(IReadOnlyList<int[]> waypoints, bool requireCurrent = true)
    {
        if (waypoints.Count is < 2 or > 512)
            throw new InvalidDataException("Use 2 to 512 pulse waypoints. Split longer text into sections.");
        if (waypoints[0] is not { Length: 6 } || (requireCurrent && !waypoints[0].SequenceEqual(current)))
            throw new InvalidDataException("Move to the verified first pose before playing the path.");

        var segments = new Queue<CoordinatedMove>();
        int[] selection = waypoints[0];
        int[] previous = selection;
        int totalFrames = 0;
        foreach (int[] waypoint in waypoints)
        {
            if (waypoint is not { Length: 6 }) throw new InvalidDataException("Each waypoint needs six channel pulses.");
            for (int channel = 0; channel < joints.Length; channel++)
            {
                int pulse = waypoint[channel];
                TrackBar slider = joints[channel].Slider;
                if ((pulse == 0) != (selection[channel] == 0) || pulse % Step != 0 ||
                    (pulse != 0 && (pulse / Step < slider.Minimum || pulse / Step > slider.Maximum)))
                    throw new InvalidDataException($"A CH {channel} waypoint is outside the displayed range or selection.");
            }
            var segment = new CoordinatedMove(previous, waypoint);
            if (segment.Frames != 0)
            {
                totalFrames += segment.Frames;
                if (totalFrames > 1500)
                    throw new InvalidDataException("The path exceeds 1500 motion frames. Use a shorter path or fewer color changes.");
                segments.Enqueue(segment);
            }
            previous = waypoint;
        }
        if (segments.Count == 0) throw new InvalidDataException("The pulse path has no movement.");
        return segments;
    }

    private void SyncPathTargets(int[] pose)
    {
        for (int channel = 0; channel < joints.Length; channel++)
        {
            if (pose[channel] != 0) joints[channel].Slider.Value = pose[channel] / Step;
        }
    }

    private void HoldPosition()
    {
        if (path != null) SyncPathTargets(pending ?? current);
        path = null;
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
        path = null;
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
        if (movement == null || pending != null || stopping || now - lastFrame < frameIntervalMs) return;
        lastFrame = now;
        SendFrame(movement.At(++frame));
    }

    internal void Receive(string message)
    {
        if (message == "OFF")
        {
            current = new int[joints.Length];
            pending = null;
            path = null;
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
            if (path is { Count: > 0 })
            {
                movement = path.Dequeue();
                frame = 0;
            }
            else
            {
                bool finishedPath = path != null;
                if (finishedPath) SyncPathTargets(current);
                path = null;
                movement = null;
                status.Text = finishedPath ? "Pulse path completed. Holding the final pose."
                    : "All selected targets commanded. PWM remains on.";
            }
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
        path = null;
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

    private sealed record JointRow(CheckBox Chosen, Label Commanded, TrackBar Slider, Label Target, Label Range, int Home);

    private sealed record PulsePath(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("joint_waypoints_us")] int[][]? Waypoints,
        [property: JsonPropertyName("frame_interval_ms")] int? FrameInterval);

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
