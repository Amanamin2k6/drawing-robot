using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.IO.Ports;
using System.Text.Json;

namespace ServoCalibration;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (args is ["--cameras"])
        {
            using var instance = new Mutex(true, @"Local\DrawingRobot.Cameras", out bool isFirst);
            if (isFirst) Application.Run(new CameraWindow());
            else MessageBox.Show("The camera window is already open.", "Drawing Robot Cameras");
        }
        else Application.Run(new CalibrationWindow());
    }
}

internal sealed record Travel(int? Lower, int? Upper, int? Home = null)
{
    internal const int MinimumPulse = 500;
    internal const int DefaultHome = 1500;
    internal const int WristPitchChannel = 3;
    internal static int MaximumPulseFor(int channel) => channel == WristPitchChannel ? 3000 : 2500;
    internal int StartPulse => Home ?? DefaultHome;
    internal bool IsValidFor(int channel) => StartPulse >= MinimumPulse && StartPulse <= MaximumPulseFor(channel) &&
        StartPulse % 5 == 0 && (Lower == null || Lower >= MinimumPulse && Lower < StartPulse) &&
        (Upper == null || Upper > StartPulse && Upper <= MaximumPulseFor(channel));
}

internal sealed class CalibrationWindow : Form
{
    private const int Step = 5;
    private const int TargetIntervalMs = 120;
    private static readonly int[] JogAmounts = [5, 10, 25, 50];
    private static readonly Color Ink = Color.FromArgb(25, 44, 52);
    private static readonly Color Accent = Color.FromArgb(0, 106, 97);
    private static readonly Color Paper = Color.FromArgb(246, 248, 246);
    private static readonly Color Muted = Color.FromArgb(75, 96, 102);
    private static readonly string LimitsFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DrawingRobot", "servo-limits.json");

    private readonly ComboBox ports = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox channels = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox jogAmount = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Jog amount per click" };
    private readonly TrackBar targetSlider = new()
    {
        AutoSize = false, TickStyle = TickStyle.None, LargeChange = 5, AccessibleName = "Target pulse"
    };
    private readonly Label status = new();
    private readonly Label position = new();
    private readonly Label allowed = new();
    private readonly Label targetLabel = new();
    private readonly Label saved = new();
    private readonly JogPad pad = new();
    private readonly CheckBox useSavedJogLimits = new() { Text = "Use saved jog limits", AutoSize = true };
    private readonly CheckBox unloaded = new() { Text = "Servo is unloaded and has room to turn", AutoSize = true };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 20 };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Dictionary<int, Travel> limits = LoadLimits();
    private readonly Button connect, armControl, homeControl, enable, stop, left, right, hold, moveTo, widenLower, widenUpper, markLower, markUpper, clearSaved;

    private SerialPort? serial;
    private ArmWindow? arm;
    private string input = "";
    private string? fault;
    private bool ready;
    private bool groupSupported;
    private bool homeSupported;
    private bool resetting;
    private bool waiting;
    private bool stopping;
    private int active = -1;
    private int pulse = Travel.DefaultHome;
    private int? destination;
    private int lower;
    private int upper;
    private long lastMessage;
    private long lastPoll;
    private long lastJog;
    private long commandSent;

    public CalibrationWindow()
    {
        Text = "Drawing Robot — Servo Calibration";
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new Size(Pixels(660), Pixels(621));
        BackColor = Paper;
        ForeColor = Ink;
        Font = new Font("Segoe UI", 10);

        Add(new Label { Text = "Servo calibration", Font = new Font("Segoe UI", 25, FontStyle.Bold) }, 24, 16, 440, 51);
        MakeButton("Cameras…", 480, 21, 152, (_, _) =>
            Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--cameras")));
        status.ForeColor = Muted;
        Add(status, 28, 72, 322, 36);
        homeControl = MakeButton("Home pulse…", 355, 66, 115, (_, _) => EditHome());
        armControl = MakeButton("Arm control…", 480, 66, 152, (_, _) => OpenArmControl());
        Add(new Label { Text = "USB port", AutoSize = true }, 28, 108, 100, 25);
        Add(new Label { Text = "Expected joint from wiring", AutoSize = true }, 260, 108, 275, 25);
        Add(ports, 28, 136, 116, 32);
        connect = MakeButton("Connect", 155, 134, 90, (_, _) => ToggleConnection());
        Add(channels, 260, 136, 372, 32);
        channels.Items.AddRange(ArmWindow.JointNames.Select((name, channel) => (object)$"CH {channel}   {name}").ToArray());

        Add(unloaded, 28, 186, 340, 30);
        enable = MakeButton("Enable at home", 356, 178, 158, (_, _) =>
        {
            if (enable!.Enabled) RequestPosition(Saved.StartPulse, arming: true);
        }, Accent);
        stop = MakeButton("Signal off", 524, 178, 108, (_, _) => StopSignal(), Color.FromArgb(158, 59, 43));

        position.Font = new Font("Segoe UI", 20, FontStyle.Bold);
        Add(position, 28, 230, 277, 43);
        allowed.TextAlign = ContentAlignment.MiddleRight;
        Add(allowed, 308, 233, 324, 38);
        Add(pad, 28, 277, 604, 69);
        Add(new Label { Text = "Drag left or right to jog. Release to hold position.", ForeColor = Muted }, 28, 352, 420, 24);
        Add(useSavedJogLimits, 480, 351, 152, 24);
        left = MakeButton("−5 µs", 28, 379, 78, (_, _) => QueueMove(pulse - JogAmount));
        right = MakeButton("+5 µs", 114, 379, 78, (_, _) => QueueMove(pulse + JogAmount));
        jogAmount.Items.AddRange(JogAmounts.Select(amount => (object)$"{amount} µs per click").ToArray());
        jogAmount.SelectedIndex = 0;
        jogAmount.SelectedIndexChanged += (_, _) => UpdateJogLabels();
        Add(jogAmount, 202, 382, 155, 30);
        hold = MakeButton("Hold position", 480, 379, 152, (_, _) => HoldPosition());

        Add(targetLabel, 28, 429, 425, 24);
        Add(targetSlider, 28, 453, 430, 34);
        moveTo = MakeButton("Move to target", 480, 439, 152, (_, _) => QueueMove(Target), Accent);
        targetSlider.ValueChanged += (_, _) => RenderTarget();

        saved.ForeColor = Muted;
        Add(saved, 28, 500, 465, 26);
        clearSaved = MakeButton("Clear saved", 524, 494, 108, (_, _) => ClearSaved());
        widenLower = MakeButton("Extend lower by 25", 28, 539, 145, (_, _) => { lower = Math.Max(Minimum, lower - 25); Render(); });
        markLower = MakeButton("Save lower here", 181, 539, 141, (_, _) => SaveLimit(false));
        markUpper = MakeButton("Save upper here", 338, 539, 141, (_, _) => SaveLimit(true));
        widenUpper = MakeButton("Extend upper by 25", 487, 539, 145, (_, _) => { upper = Math.Min(Maximum, upper + 25); Render(); });
        Add(new Label { Text = "If the joint binds or buzzes, switch off servo power.", ForeColor = Muted }, 28, 588, 604, 26);

        channels.SelectedIndexChanged += (_, _) => ResetRange();
        useSavedJogLimits.CheckedChanged += (_, _) => ResetRange();
        unloaded.CheckedChanged += (_, _) =>
        {
            if (!unloaded.Checked && (active >= 0 || waiting)) StopSignal();
            Render();
        };
        channels.SelectedIndex = 0;
        RefreshPorts();
        status.Text = "Connect to the Mega to begin.";
        timer.Tick += (_, _) => Poll();
        timer.Start();
        FormClosed += (_, _) => { timer.Dispose(); Disconnect(); };
        Render();
    }

    private Travel Saved => limits.GetValueOrDefault(channels.SelectedIndex) ?? new Travel(null, null);
    private int Minimum => (useSavedJogLimits.Checked ? Saved.Lower : null) ?? Travel.MinimumPulse;
    private int Maximum => (useSavedJogLimits.Checked ? Saved.Upper : null) ?? Travel.MaximumPulseFor(channels.SelectedIndex);
    private int JogAmount => JogAmounts[jogAmount.SelectedIndex];
    private int Target => targetSlider.Value * Step;
    private bool CanJog => ready && active >= 0 && !waiting && destination == null;

    private void Add(Control control, int x, int y, int width, int height)
    {
        control.SetBounds(Pixels(x), Pixels(y), Pixels(width), Pixels(height));
        Controls.Add(control);
    }

    private int Pixels(int logical) => (int)Math.Round(logical * DeviceDpi / 96.0);

    private Button MakeButton(string text, int x, int y, int width, EventHandler action, Color? fill = null)
    {
        var button = new Button { Text = text, FlatStyle = FlatStyle.Flat };
        button.BackColor = fill ?? Color.White;
        button.ForeColor = fill.HasValue ? Color.White : Ink;
        button.FlatAppearance.BorderColor = fill ?? Color.FromArgb(204, 215, 211);
        button.Click += action;
        Add(button, x, y, width, 36);
        return button;
    }

    private void RefreshPorts()
    {
        string prefer = ports.Text;
        ports.Items.Clear();
        ports.Items.AddRange(SerialPort.GetPortNames().Order().Cast<object>().ToArray());
        int index = ports.Items.IndexOf(prefer);
        if (ports.Items.Count > 0) ports.SelectedIndex = index >= 0 ? index : 0;
    }

    private void ResetRange()
    {
        int home = Saved.StartPulse;
        lower = useSavedJogLimits.Checked ? Saved.Lower ?? Math.Max(Minimum, home - 25) : Minimum;
        upper = useSavedJogLimits.Checked ? Saved.Upper ?? Math.Min(Maximum, home + 25) : Maximum;
        if (active >= 0)
        {
            lower = Math.Min(lower, pulse);
            upper = Math.Max(upper, pulse);
        }
        UpdateSliderRange();
        targetSlider.Value = home / Step;
        Render();
    }

    private void ToggleConnection()
    {
        if (serial != null)
        {
            Disconnect();
            status.Text = "Disconnected.";
            return;
        }

        RefreshPorts();
        if (ports.SelectedIndex < 0)
        {
            status.Text = "No serial port found. Check the Mega’s USB connection.";
            return;
        }

        try
        {
            serial = new SerialPort(ports.Text, 115200) { WriteTimeout = 200 };
            serial.Open();
            serial.DtrEnable = false;
            serial.RtsEnable = false;
            resetting = true;
            lastMessage = clock.ElapsedMilliseconds;
            lastPoll = lastMessage;
            status.Text = $"Waiting for the Mega on {ports.Text}…";
            Render();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LinkFailed(error.Message);
        }
    }

    private void Disconnect()
    {
        if (serial != null)
        {
            try { if (serial.IsOpen) serial.Write("OFF\n"); }
            catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException) { }
            serial.Dispose();
        }
        serial = null;
        ready = false;
        groupSupported = false;
        homeSupported = false;
        resetting = false;
        waiting = false;
        stopping = false;
        fault = null;
        destination = null;
        active = -1;
        input = "";
        pad.Release();
        Render();
    }

    private void LinkFailed(string reason)
    {
        Disconnect();
        status.Text = reason;
        arm?.ConnectionLost(reason);
    }

    private void OpenArmControl()
    {
        using var window = new ArmWindow(Send, LinkFailed, limits, homeSupported);
        arm = window;
        try { window.ShowDialog(this); }
        finally { arm = null; }
    }

    private bool Send(string message)
    {
        try
        {
            if (serial == null) return false;
            serial.Write(message + "\n");
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or TimeoutException)
        {
            LinkFailed("Serial connection lost. Switch off servo power if the joint is still holding.");
            return false;
        }
    }

    private void Poll()
    {
        if (serial == null) return;
        long now = clock.ElapsedMilliseconds;
        try
        {
            if (resetting)
            {
                if (now - lastPoll < 300) return;
                serial.DiscardInBuffer();
                serial.DtrEnable = true;
                serial.RtsEnable = true;
                resetting = false;
                lastPoll = now + 1200;
                return;
            }
            input += serial.ReadExisting();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            LinkFailed("Serial connection lost. Switch off servo power if the joint is still holding.");
            return;
        }

        int end;
        while ((end = input.IndexOf('\n')) >= 0)
        {
            string message = input[..end].Trim();
            input = input[(end + 1)..];
            Receive(message);
            if (serial == null) return;
        }
        if (input.Length > 1024) input = "";

        if (now - lastMessage > (ready ? 2200 : 6500))
        {
            LinkFailed(ready ? "The Mega stopped responding." : "Calibration sketch did not respond.");
            return;
        }
        if (waiting && now - commandSent > 1100)
        {
            LinkFailed("The Mega did not acknowledge the last command. Check the servo before reconnecting.");
            return;
        }
        if (now - lastPoll >= 300)
        {
            lastPoll = now;
            if (!Send(ready ? "PING" : "HELLO")) return;
        }
        if (arm != null)
        {
            arm.Tick();
            return;
        }
        if (destination is int target)
        {
            if (!waiting && now - lastJog >= TargetIntervalMs)
            {
                lastJog = now;
                RequestPosition(pulse + Math.Clamp(target - pulse, -Step, Step));
            }
        }
        else if (pad.Direction != 0 && now - lastJog >= 420 - 260 * Math.Abs(pad.Direction))
        {
            lastJog = now;
            Jog(pad.Direction < 0 ? -Step : Step);
        }
    }

    private void Receive(string message)
    {
        if (arm != null && (message == "OFF" || message.StartsWith("GROUP ", StringComparison.Ordinal) ||
                            message.StartsWith("ERR ", StringComparison.Ordinal)))
        {
            lastMessage = clock.ElapsedMilliseconds;
            arm.Receive(message);
            return;
        }
        if (message == "SERVO_CAL_V1")
        {
            if (!ready)
            {
                ready = true;
                StopSignal();
                Send("CAPS");
            }
        }
        else if (ready && message == "ARM_GROUP_V1")
        {
            groupSupported = true;
        }
        else if (ready && message == "ARM_HOME_V1")
        {
            homeSupported = true;
        }
        else if (ready && message == "PONG")
        {
            lastMessage = clock.ElapsedMilliseconds;
            return;
        }
        else if (ready && message == "OFF")
        {
            waiting = false;
            stopping = false;
            active = -1;
            destination = null;
            pad.Release();
            status.Text = fault == null ? $"Connected on {ports.Text} · PWM off" : $"{fault} PWM is off.";
            fault = null;
        }
        else if (ready && message.StartsWith("POS ", StringComparison.Ordinal))
        {
            if (stopping) return;
            var fields = message.Split(' ');
            if (fields.Length != 3 || !int.TryParse(fields[1], out int channel) ||
                !int.TryParse(fields[2], out int value) || channel != channels.SelectedIndex ||
                value < Minimum || value > Maximum)
            {
                LinkFailed("Unexpected position from the Mega. Check the channel and switch off servo power.");
                return;
            }
            active = channel;
            pulse = value;
            waiting = false;
            if (destination == pulse) destination = null;
            status.Text = destination is int target ? $"CH {channel} moving toward {target} µs." :
                $"Driving CH {channel} only. Check which joint actually moved.";
        }
        else if (message.StartsWith("ERR ", StringComparison.Ordinal))
        {
            if (!ready || message.Contains("turn PWM off", StringComparison.Ordinal))
            {
                LinkFailed(message[4..]);
                return;
            }
            fault = message[4..];
            StopSignal();
        }
        else return;

        lastMessage = clock.ElapsedMilliseconds;
        Render();
    }

    private void RequestPosition(int target, bool arming = false)
    {
        waiting = Send($"{(arming && homeSupported ? "A" : "P")} {channels.SelectedIndex} {target}");
        commandSent = clock.ElapsedMilliseconds;
        Render();
    }

    private void Jog(int delta)
    {
        if (!CanJog) return;
        int target = Math.Clamp(pulse + delta, lower, upper);
        if (target != pulse) RequestPosition(target);
    }

    private void QueueMove(int requested)
    {
        if (!CanJog) return;
        int target = Math.Clamp(requested, lower, upper);
        if (target == pulse) return;
        pad.Release();
        destination = target;
        targetSlider.Value = Math.Clamp(target / Step, targetSlider.Minimum, targetSlider.Maximum);
        lastJog = clock.ElapsedMilliseconds - TargetIntervalMs;
        Render();
    }

    private void HoldPosition()
    {
        destination = null;
        pad.Release();
        status.Text = $"Holding CH {active} at the last commanded pulse.";
        Render();
    }

    private void StopSignal()
    {
        destination = null;
        pad.Release();
        waiting = Send("OFF");
        stopping = waiting;
        commandSent = clock.ElapsedMilliseconds;
        Render();
    }

    private void SaveLimit(bool high)
    {
        var previous = Saved;
        var updated = high ? previous with { Upper = pulse } : previous with { Lower = pulse };
        var edited = new Dictionary<int, Travel>(limits) { [active] = updated };
        if (!WriteLimits(edited)) return;
        limits[active] = updated;
        if (useSavedJogLimits.Checked)
        {
            if (high) upper = pulse;
            else lower = pulse;
        }
        Render();
    }

    private void ClearSaved()
    {
        if (MessageBox.Show(this, $"Clear both saved limits for CH {channels.SelectedIndex}?",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        var edited = new Dictionary<int, Travel>(limits);
        int channel = channels.SelectedIndex;
        var cleared = Saved with { Lower = null, Upper = null };
        if (cleared.Home.HasValue) edited[channel] = cleared;
        else edited.Remove(channel);
        if (!WriteLimits(edited)) return;
        if (cleared.Home.HasValue) limits[channel] = cleared;
        else limits.Remove(channel);
        ResetRange();
    }

    private void EditHome()
    {
        pad.Release();
        int channel = channels.SelectedIndex;
        var saved = Saved;
        int lowest = saved.Lower is int lowerLimit ? (lowerLimit / Step + 1) * Step : Travel.MinimumPulse;
        int highest = saved.Upper is int upperLimit ? ((upperLimit - 1) / Step) * Step : Travel.MaximumPulseFor(channel);
        int initial = active == channel ? (int)Math.Round((double)pulse / Step) * Step : saved.StartPulse;
        using var dialog = new Form
        {
            Text = $"CH {channel} · Home pulse", ClientSize = new Size(Pixels(455), Pixels(176)),
            StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false, MaximizeBox = false, Font = Font
        };
        var instructions = new Label
        {
            Text = "Choose a pulse that you’ve checked for clearance on this joint. Use it as the starting position the next time you enable PWM.",
            Left = Pixels(16), Top = Pixels(13), Width = Pixels(419), Height = Pixels(52)
        };
        var input = new NumericUpDown
        {
            AccessibleName = "Home pulse in microseconds", Minimum = lowest, Maximum = highest, Increment = Step,
            Value = Math.Clamp(initial, lowest, highest),
            Left = Pixels(16), Top = Pixels(72), Width = Pixels(110)
        };
        var units = new Label { Text = "µs", AutoSize = true, Left = Pixels(134), Top = Pixels(74) };
        var save = new Button
        {
            Text = "Save home", DialogResult = DialogResult.OK,
            Left = Pixels(310), Top = Pixels(121), Width = Pixels(124), Height = Pixels(35)
        };
        dialog.Controls.AddRange([instructions, input, units, save]);
        dialog.AcceptButton = save;
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        int home = Math.Clamp((int)Math.Round((double)input.Value / Step) * Step, lowest, highest);
        var updated = saved with { Home = home };
        var edited = new Dictionary<int, Travel>(limits) { [channel] = updated };
        if (!WriteLimits(edited)) return;
        limits[channel] = updated;
        ResetRange();
        status.Text = $"CH {channel} home saved at {home} µs.";
    }

    private bool WriteLimits(Dictionary<int, Travel> edited)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LimitsFile)!);
            string tempFile = LimitsFile + ".tmp";
            File.WriteAllText(tempFile, JsonSerializer.Serialize(edited, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tempFile, LimitsFile, true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            status.Text = "Could not save the limit. The current range is still in use.";
            return false;
        }
    }

    private static Dictionary<int, Travel> LoadLimits()
    {
        try
        {
            if (File.Exists(LimitsFile))
            {
                var stored = JsonSerializer.Deserialize<Dictionary<int, Travel>>(File.ReadAllText(LimitsFile));
                if (stored != null)
                    return stored.Where(pair => pair.Key is >= 0 and <= 5 && pair.Value?.IsValidFor(pair.Key) == true).ToDictionary();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    private void Render()
    {
        bool jogging = ready && active >= 0;
        ports.Enabled = serial == null;
        connect.Text = serial == null ? "Connect" : "Disconnect";
        channels.Enabled = active < 0 && !waiting;
        armControl.Enabled = ready && groupSupported && active < 0 && !waiting;
        homeControl.Enabled = channels.SelectedIndex >= 0 && !waiting && destination == null;
        enable.Text = $"Enable at {Saved.StartPulse} µs";
        enable.Enabled = ready && active < 0 && !waiting && unloaded.Checked &&
            (homeSupported || Saved.StartPulse == Travel.DefaultHome);
        stop.Enabled = ready && (active >= 0 || waiting);
        pad.Enabled = jogging && destination == null && !stopping;
        useSavedJogLimits.Enabled = active < 0 && !waiting;
        left.Enabled = CanJog && pulse > lower;
        right.Enabled = CanJog && pulse < upper;
        hold.Enabled = destination != null;
        widenLower.Enabled = CanJog && lower > Minimum;
        widenUpper.Enabled = CanJog && upper < Maximum;
        markLower.Enabled = CanJog && pulse < Saved.StartPulse && pulse != Saved.Lower;
        markUpper.Enabled = CanJog && pulse > Saved.StartPulse && pulse != Saved.Upper;
        clearSaved.Enabled = active < 0 && !waiting && (Saved.Lower.HasValue || Saved.Upper.HasValue);
        position.Text = active >= 0 ? $"{pulse} µs" : waiting ? "Waiting for Mega" : "Signal off";
        allowed.Text = $"Jog range  {lower}–{upper} µs";
        saved.Text = $"Saved travel    lower {Saved.Lower?.ToString() ?? "—"}    /    upper {Saved.Upper?.ToString() ?? "—"}    µs";
        UpdateSliderRange();
        RenderTarget();
    }

    private void UpdateJogLabels()
    {
        left.Text = $"−{JogAmount} µs";
        right.Text = $"+{JogAmount} µs";
    }

    private void UpdateSliderRange()
    {
        targetSlider.Minimum = (lower + Step - 1) / Step;
        targetSlider.Maximum = upper / Step;
    }

    private void RenderTarget()
    {
        targetLabel.Text = $"Target position   {Target} µs";
        targetSlider.Enabled = CanJog;
        moveTo.Enabled = CanJog && Target != pulse;
    }
}

internal sealed class JogPad : Control
{
    public double Direction { get; private set; }

    public JogPad()
    {
        DoubleBuffered = true;
        Cursor = Cursors.SizeWE;
        AccessibleName = "Servo jog joystick";
    }

    public void Release()
    {
        Direction = 0;
        Capture = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        Capture = true;
        PointAt(e.X);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (Capture) PointAt(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e) => Release();
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) { Direction = 0; Invalidate(); }
        base.OnMouseCaptureChanged(e);
    }

    private void PointAt(int x)
    {
        double value = Math.Clamp((x - Width / 2.0) / (Width / 2.0 - 30), -1, 1);
        Direction = Math.Abs(value) > 0.12 ? value : 0;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.Clear(Color.FromArgb(231, 239, 235));
        using var track = new Pen(Color.FromArgb(174, 194, 186), 3);
        float mid = Height / 2f;
        e.Graphics.DrawLine(track, 30, mid, Width - 30, mid);
        float x = Width / 2f + (float)Direction * (Width / 2f - 30);
        using var knob = new SolidBrush(Enabled ? Color.FromArgb(0, 106, 97) : Color.FromArgb(118, 144, 137));
        e.Graphics.FillEllipse(knob, x - 19, mid - 19, 38, 38);
    }
}
