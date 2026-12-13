using System.Diagnostics;
using System.Drawing.Drawing2D;

namespace ServoCalibration;

internal sealed class EffectorWindow : Form
{
    private const int IntervalMs = 80;
    private static readonly Color Ink = Color.FromArgb(25, 44, 52);
    private static readonly Color Accent = Color.FromArgb(0, 106, 97);
    private readonly Action<int[], bool> sendFrame;
    private readonly Action stop;
    private readonly IReadOnlyDictionary<int, Travel> limits;
    private readonly bool homeSupported;
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly Label status = new();
    private readonly Label coordinates = new();
    private readonly Label directionLabel = new() { AutoSize = true };
    private readonly Label speedLabel = new() { Text = "Jog speed (mm/s)", AutoSize = true };
    private readonly Label lLabel = new() { AutoSize = true };
    private readonly Label paperStatus = new();
    private readonly XYPad pad = new();
    private readonly NumericUpDown speed = new()
    {
        Minimum = 2, Maximum = 20, Value = 8, AccessibleName = "Jog speed in millimeters per second"
    };
    private readonly NumericUpDown lSide = new()
    {
        Minimum = 0.5m, Maximum = 20, Increment = 0.5m, DecimalPlaces = 1, Value = 2.5m,
        AccessibleName = "L side length in millimeters"
    };
    private readonly CheckBox clear = new() { Text = "The arm is supported and its home pose is clear", AutoSize = true };
    private readonly Button setup, enable, off, up, down, runL, holdL, sketch, teachPaper;
    private readonly int[] homePulses;
    private readonly (int Lower, int Upper)[] jointJogRanges;
    private CartesianProfile? profile = CartesianSetup.LoadProfile();
    private CartesianModel? model;
    private ToolPoint desired;
    private int[] current = [];
    private bool connected = true;
    private bool pending;
    private bool stopping;
    private bool enabled;
    private Queue<TraceFrame>? lFrames;
    private readonly List<List<PointF>> sketchStrokes = [];
    private decimal sketchSize = 1.5m;
    private PaperFrame? paper;
    private PaperSetupWindow? paperWindow;
    private string traceCompletion = "Floor trace completed. Holding the final position.";
    private bool syncAfterHold;
    private int zDirection;
    private long lastJog;

    internal EffectorWindow(IReadOnlyDictionary<int, Travel> limits, Action<int[], bool> sendFrame, Action stop,
        bool homeSupported)
    {
        this.limits = limits;
        this.sendFrame = sendFrame;
        this.stop = stop;
        this.homeSupported = homeSupported;
        var travel = Enumerable.Range(0, CartesianModel.JointCount)
            .Select(channel => limits.GetValueOrDefault(channel) ?? new Travel(null, null)).ToArray();
        homePulses = travel.Select(joint => joint.StartPulse).ToArray();
        jointJogRanges = travel.Select((joint, channel) => (
            Math.Max(joint.Lower ?? Travel.MinimumPulse, joint.StartPulse - (joint.Lower.HasValue ? 50 : 25)),
            Math.Min(joint.Upper ?? Travel.MaximumPulseFor(channel), joint.StartPulse + (joint.Upper.HasValue ? 50 : 25)))).ToArray();
        Text = "Drawing Robot — End Effector Joystick";
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new Size(Pixels(660), Pixels(624));
        BackColor = Color.FromArgb(246, 248, 246);
        ForeColor = Ink;
        Font = new Font("Segoe UI", 10);

        Add(new Label { Text = "End effector joystick", Font = new Font("Segoe UI", 23, FontStyle.Bold) }, 23, 18, 605, 46);
        Add(status, 27, 76, 605, 44);
        coordinates.Font = new Font("Segoe UI", 12, FontStyle.Bold);
        Add(coordinates, 27, 122, 605, 31);
        Add(pad, 27, 165, 365, 255);
        Add(directionLabel, 423, 170, 157, 25);
        up = MakeButton("↑  Raise", 421, 199, 210, (_, _) => { });
        down = MakeButton("↓  Lower", 421, 245, 210, (_, _) => { });
        BindHeight(up, 1);
        BindHeight(down, -1);
        Add(speedLabel, 423, 310, 202, 27);
        Add(speed, 421, 337, 106, 28);
        setup = MakeButton("Setup…", 421, 382, 100, (_, _) => EditSetup());
        sketch = MakeButton("Sketch…", 531, 382, 100, (_, _) => EditSketch());
        Add(new Label { Text = "Hold a direction to move. Release to hold position." }, 27, 425, 605, 27);
        Add(lLabel, 27, 468, 267, 26);
        Add(lSide, 290, 462, 90, 28);
        runL = MakeButton("Run L", 421, 457, 100, (_, _) => RunL(), Accent);
        holdL = MakeButton("Hold trace", 531, 457, 100, (_, _) => HoldL());
        Add(paperStatus, 27, 519, 423, 32);
        teachPaper = MakeButton("Teach paper…", 477, 510, 154, (_, _) => EditPaper());
        Add(clear, 27, 578, 340, 29);
        enable = MakeButton("Enable at home", 373, 571, 141, (_, _) => EnableArm(), Accent);
        off = MakeButton("Signal off", 524, 571, 108, (_, _) => stop(), Color.FromArgb(158, 59, 43));
        clear.CheckedChanged += (_, _) =>
        {
            if (!clear.Checked && (enabled || pending) && !stopping && connected) stop();
            Render();
        };
        Deactivate += (_, _) => ReleaseControls();
        Prepare();
    }

    private int Pixels(int logical) => (int)Math.Round(logical * DeviceDpi / 96.0);

    private void Add(Control control, int x, int y, int width, int height)
    {
        control.SetBounds(Pixels(x), Pixels(y), Pixels(width), Pixels(height));
        Controls.Add(control);
    }

    private Button MakeButton(string label, int x, int y, int width, EventHandler click, Color? color = null)
    {
        var button = new Button
        {
            Text = label, BackColor = color ?? Color.White, ForeColor = color.HasValue ? Color.White : Ink,
            FlatStyle = FlatStyle.Flat
        };
        button.Click += click;
        Add(button, x, y, width, 37);
        return button;
    }

    private void BindHeight(Button button, int direction)
    {
        button.MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) zDirection = direction; };
        button.MouseUp += (_, _) => zDirection = 0;
        button.MouseCaptureChanged += (_, _) => { if (!button.Capture) zDirection = 0; };
        button.KeyDown += (_, e) => { if (e.KeyCode == Keys.Space) zDirection = direction; };
        button.KeyUp += (_, e) => { if (e.KeyCode == Keys.Space) zDirection = 0; };
        button.LostFocus += (_, _) => zDirection = 0;
    }

    private void EditSetup()
    {
        using var dialog = new CartesianSetup(profile, limits);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        profile = dialog.Profile;
        paper = null;
        Prepare();
    }

    private void EditPaper()
    {
        if (model is not { CanDrawOnPaper: true })
        {
            status.Text = "Mount the pen and enter its offsets and wrist angles in Setup.";
            return;
        }
        if (!enabled)
        {
            status.Text = "Enable the arm so you can jog the pen to the paper marks.";
            return;
        }
        if (paperWindow != null)
        {
            paperWindow.Activate();
            return;
        }
        ReleaseControls();
        paperWindow = new PaperSetupWindow(PaperPosition, frame =>
        {
            paper = frame;
            status.Text = "Paper area saved. Open Sketch to check or run a drawing.";
        });
        paperWindow.FormClosed += (_, _) =>
        {
            paperWindow = null;
            Render();
        };
        paperWindow.OpenBeside(this);
        Render();
    }

    private ToolPoint? PaperPosition() => enabled && !pending && !stopping && lFrames == null &&
        model is { CanDrawOnPaper: true } ? model.Position(current) : null;

    private void EditSketch()
    {
        ReleaseControls();
        bool canTrace = enabled && !pending && !stopping && model is { HasBaseCalibration: true };
        bool paperReady = paper != null && model is { CanDrawOnPaper: true };
        using var window = new SketchWindow(sketchStrokes, sketchSize, canTrace, canTrace && paperReady, paperReady, CheckSketch);
        var result = window.ShowDialog(this);
        sketchSize = (decimal)window.SizeInMillimeters;
        if (result != DialogResult.OK || model == null || !enabled || pending || stopping || lFrames != null) return;
        bool ink = window.DrawWithInk;
        if (!TryBuildSketch(current, window.Strokes, window.SizeInMillimeters, ink, out var frames, out string reason))
        {
            status.Text = reason;
            return;
        }
        BeginTrace(frames, ink ? "Drawing on the paper." : "Running the raised sketch trace.",
            ink ? "Drawing completed. Holding the pen above the paper."
                : "Sketch trace completed. Holding the final position.");
    }

    private string CheckSketch(IReadOnlyList<PointF[]> strokes, double size)
    {
        if (model == null) return "Finish the end-effector measurements in Setup.";
        bool ink = paper != null;
        if (!TryBuildSketch(enabled ? current : model.HomePulses, strokes, size, ink, out var frames, out string reason))
            return reason;
        string path = ink ? "Paper drawing is in range." : "Air trace is in range.";
        return $"{path} Estimated motion time {frames.Count * IntervalMs / 1000.0:F1} s.";
    }

    private bool TryBuildSketch(IReadOnlyList<int> start, IReadOnlyList<PointF[]> strokes, double size, bool ink,
        out Queue<TraceFrame> frames, out string reason)
    {
        if (paper != null) return model!.TryPlanPaperSketch(start, strokes, size, paper, ink, out frames, out reason);
        if (!ink) return model!.TryPlanSketch(start, strokes, size, out frames, out reason);
        frames = new();
        reason = "Teach the paper area before drawing in ink.";
        return false;
    }

    private void Prepare()
    {
        model = CartesianModel.Create(profile, limits, out var reason);
        if (!CanEnableHome)
        {
            model = null;
            reason = "Update the Mega calibration sketch to enable custom home pulses.";
        }
        else if (model == null)
        {
            reason = "Joint jog is ready. Open Setup to finish Cartesian calibration.";
        }
        else if (!model.HasBaseCalibration) reason = "Wrist calibration ready. The floor preview uses a short base turn.";
        else if (model.WristOnly) reason = "Wrist XY calibration ready for raised traces.";
        bool jointJog = model == null;
        pad.SideView = model is { HasBaseCalibration: false };
        directionLabel.Text = jointJog ? "Elbow" : "Height";
        up.Text = jointJog ? "+  Elbow" : "↑  Raise";
        down.Text = jointJog ? "−  Elbow" : "↓  Lower";
        speedLabel.Visible = speed.Visible = !jointJog;
        lLabel.Text = pad.SideView ? "Floor preview reach (mm)" : "Floor L (mm per side)";
        pad.JointJog = jointJog;
        status.Text = reason;
        Render();
    }

    private bool CanEnableHome => homeSupported || homePulses.All(pulse => pulse == Travel.DefaultHome);

    private void EnableArm()
    {
        if (!CanEnableHome) return;
        if (model != null) desired = model.Home;
        status.Text = "Enabling the base, shoulder, elbow, and wrist pitch at their home pulses…";
        sendFrame([..homePulses, 0, 0], true);
    }

    internal void UpdateArm(int[] pulses, bool awaiting, bool turningOff, bool linked)
    {
        bool wasEnabled = enabled;
        current = pulses;
        pending = awaiting;
        stopping = turningOff;
        connected = linked;
        enabled = linked && pulses.Length >= CartesianModel.JointCount &&
            pulses.Take(CartesianModel.JointCount).All(pulse => pulse > 0);
        if (!enabled || stopping)
        {
            lFrames = null;
            syncAfterHold = false;
            ReleaseControls();
        }
        if (enabled && !wasEnabled) status.Text = "Enabled. Hold the joystick to jog from home.";
        if (!enabled && wasEnabled && linked) status.Text = "PWM off.";
        Render();
    }

    internal void Report(string reason) => status.Text = reason;

    internal void Tick()
    {
        if (!enabled || pending || stopping) return;
        if (syncAfterHold && model != null)
        {
            desired = model.Position(current);
            syncAfterHold = false;
        }
        if (lFrames != null)
        {
            PlayL();
            return;
        }
        var xy = pad.Direction;
        if (pad.SideView) xy.X = 0;
        if (xy.IsEmpty && zDirection == 0) return;
        long now = clock.ElapsedMilliseconds;
        if (now - lastJog < IntervalMs) return;
        lastJog = now;
        if (model == null)
        {
            JogJoints(xy);
            return;
        }

        double norm = Math.Max(1, Math.Sqrt(xy.X * xy.X + xy.Y * xy.Y + zDirection * zDirection));
        var direction = new ToolPoint(-xy.Y / norm, -xy.X / norm, zDirection / norm);
        double distance = (double)speed.Value * IntervalMs / 1000;
        if (!model.TryAdvance(desired, direction, distance, current, out var next, out var pulses, out var reason))
        {
            status.Text = reason;
            return;
        }

        desired = next;
        status.Text = "Jogging in calibrated coordinates. Release to hold.";
        if (!pulses.SequenceEqual(current.Take(CartesianModel.JointCount)))
            sendFrame([..pulses, 0, 0], false);
    }

    private void RunL()
    {
        if (model == null || !enabled || pending || stopping || lFrames != null) return;
        if (!model.TryPlanL(current, (double)lSide.Value, out var frames, out string reason))
        {
            status.Text = reason;
            return;
        }
        BeginTrace(frames, "Running the floor-parallel trace.", "Floor trace completed. Holding the final position.");
    }

    private void BeginTrace(Queue<TraceFrame> frames, string running, string completed)
    {
        ReleaseControls();
        lFrames = frames;
        lastJog = clock.ElapsedMilliseconds;
        traceCompletion = completed;
        status.Text = running;
        Render();
    }

    private void PlayL()
    {
        long now = clock.ElapsedMilliseconds;
        if (now - lastJog < IntervalMs) return;
        lastJog = now;
        if (lFrames!.TryDequeue(out var frame))
        {
            status.Text = frame.Status;
            if (!frame.Pulses.SequenceEqual(current.Take(CartesianModel.JointCount))) sendFrame([..frame.Pulses, 0, 0], false);
            return;
        }
        lFrames = null;
        desired = model!.Position(current);
        status.Text = traceCompletion;
        Render();
    }

    private void HoldL()
    {
        lFrames = null;
        syncAfterHold = true;
        status.Text = "Trace stopped. Holding the last commanded position.";
        Render();
    }

    private void JogJoints(PointF xy)
    {
        int[] directions = [Math.Abs(xy.X) >= 0.25f ? Math.Sign(xy.X) : 0,
            Math.Abs(xy.Y) >= 0.25f ? -Math.Sign(xy.Y) : 0, zDirection];
        int[] pulses = (int[])current.Clone();
        for (int channel = 0; channel < directions.Length; channel++)
        {
            var (lower, upper) = jointJogRanges[channel];
            pulses[channel] = Math.Clamp(current[channel] + directions[channel] * CartesianModel.MaxPulseStep, lower, upper);
        }
        if (pulses.SequenceEqual(current)) return;
        status.Text = "Jogging joints. Release to hold position.";
        sendFrame(pulses, false);
    }

    private void ReleaseControls()
    {
        pad.Release();
        zDirection = 0;
    }

    private void Render()
    {
        bool canJog = enabled && !stopping && lFrames == null;
        pad.Enabled = up.Enabled = down.Enabled = canJog;
        setup.Enabled = !enabled && !pending && !stopping && paperWindow == null;
        sketch.Enabled = !pending && !stopping && lFrames == null && paperWindow == null;
        teachPaper.Enabled = !pending && !stopping && lFrames == null;
        paperStatus.Text = paper != null ? $"Paper area {paper.Width:F1} × {paper.Height:F1} mm"
            : model is { CanDrawOnPaper: true } ? "Teach the paper area to draw in ink." : "Ink mode needs a mounted, calibrated pen.";
        clear.Enabled = connected && CanEnableHome;
        enable.Enabled = clear.Enabled && clear.Checked && !enabled && !pending && !stopping;
        off.Enabled = connected && (enabled || pending) && !stopping;
        lSide.Enabled = model != null && lFrames == null;
        runL.Enabled = model != null && canJog && !pending && paperWindow == null;
        holdL.Enabled = lFrames != null && !stopping;
        if (enabled && model != null)
        {
            ToolPoint tip = model.Position(current);
            coordinates.Text = pad.SideView
                ? $"Commanded reach {tip.X:F1} mm   Height {tip.Z:F1} mm   Base {current[0]} µs"
                : $"Commanded X {tip.X:F1}   Y {tip.Y:F1}   Z {tip.Z:F1} mm";
        }
        else if (enabled)
            coordinates.Text = $"Base {current[0]} µs   Shoulder {current[1]} µs   Elbow {current[2]} µs";
        else coordinates.Text = "PWM off";
    }

    private sealed class XYPad : Control
    {
        private bool jointJog;
        public PointF Direction { get; private set; }
        public bool SideView { get; set; }
        public bool JointJog
        {
            get => jointJog;
            set
            {
                jointJog = value;
                AccessibleName = value ? "Joint joystick. Horizontal is base. Vertical is shoulder." :
                    SideView ? "Side-view joystick. Up is forward. Down is back." : "XY joystick. Up is forward. Left is left.";
                Invalidate();
            }
        }

        public XYPad()
        {
            DoubleBuffered = true;
            Cursor = Cursors.SizeAll;
            AccessibleName = "XY joystick. Up is forward. Left is left.";
        }

        public void Release()
        {
            Direction = PointF.Empty;
            if (Capture) Capture = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            Capture = true;
            Aim(e.Location);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (Capture) Aim(e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e) => Release();

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            if (!Capture) Release();
            base.OnMouseCaptureChanged(e);
        }

        private float Radius => Math.Min(Width, Height) * 0.36f;

        private void Aim(Point point)
        {
            float x = (point.X - Width / 2f) / Radius;
            float y = (point.Y - Height / 2f) / Radius;
            float distance = MathF.Sqrt(x * x + y * y);
            float scale = Math.Max(1, distance);
            Direction = distance > 0.12f ? new PointF(x / scale, y / scale) : PointF.Empty;
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            e.Graphics.Clear(Color.FromArgb(231, 239, 235));
            float x = Width / 2f, y = Height / 2f, r = Radius;
            using var ring = new Pen(Color.FromArgb(167, 189, 182), 2);
            using var knob = new SolidBrush(Enabled ? Accent : Color.FromArgb(118, 144, 137));
            e.Graphics.DrawEllipse(ring, x - r, y - r, 2 * r, 2 * r);
            e.Graphics.DrawLine(ring, x - r, y, x + r, y);
            e.Graphics.DrawLine(ring, x, y - r, x, y + r);
            float knobRadius = r * 0.16f;
            e.Graphics.FillEllipse(knob, x + Direction.X * r - knobRadius, y + Direction.Y * r - knobRadius,
                2 * knobRadius, 2 * knobRadius);
            TextRenderer.DrawText(e.Graphics, JointJog ? "Shoulder +" : "Forward", Font, new Point((int)(x - 32), 7), Ink);
            if (!SideView)
            {
                TextRenderer.DrawText(e.Graphics, JointJog ? "Base −" : "Left", Font, new Point((int)(x - r - 55), (int)(y - 9)), Ink);
                TextRenderer.DrawText(e.Graphics, JointJog ? "Base +" : "Right", Font, new Point((int)(x + r + 9), (int)(y - 9)), Ink);
            }
        }
    }
}
