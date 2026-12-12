using System.Drawing.Drawing2D;

namespace ServoCalibration;

internal sealed class SketchWindow : Form
{
    private readonly SketchSurface surface;
    private readonly NumericUpDown size = new()
    {
        Minimum = 0.5m, Maximum = 100, Increment = 0.5m, DecimalPlaces = 1,
        AccessibleName = "Longest side in millimeters"
    };
    private readonly Label status = new();
    private readonly Button check, trace, draw, undo, clear;
    private readonly Func<IReadOnlyList<PointF[]>, double, string> checkPath;
    private readonly bool canTrace, canDraw, paperReady;
    internal IReadOnlyList<PointF[]> Strokes => surface.Strokes;
    internal double SizeInMillimeters => (double)size.Value;
    internal bool DrawWithInk { get; private set; }

    internal SketchWindow(List<List<PointF>> strokes, decimal traceSize, bool canTrace, bool canDraw, bool paperReady,
        Func<IReadOnlyList<PointF[]>, double, string> checkPath)
    {
        this.canTrace = canTrace;
        this.canDraw = canDraw;
        this.paperReady = paperReady;
        this.checkPath = checkPath;
        surface = new SketchSurface(strokes);
        size.Value = traceSize;
        Text = "Drawing Robot — Sketch";
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ClientSize = new Size(Pixels(600), Pixels(520));
        MinimizeBox = MaximizeBox = false;
        Font = new Font("Segoe UI", 10);
        BackColor = Color.FromArgb(246, 248, 246);
        ForeColor = Color.FromArgb(25, 44, 52);

        Add(new Label { Text = "Sketch", Font = new Font("Segoe UI", 24, FontStyle.Bold) }, 24, 15, 552, 47);
        Add(new Label { Text = "Draw a stroke with the mouse, or add a preset shape." }, 25, 66, 550, 25);
        Add(surface, 25, 96, 550, 282);
        AddButton("Add L", 25, 389, 79, () => surface.AddPreset(false));
        AddButton("Add square", 111, 389, 115, () => surface.AddPreset(true));
        undo = AddButton("Undo", 234, 389, 62, surface.Undo);
        clear = AddButton("Clear", 303, 389, 62, surface.ClearDrawing);
        Add(new Label { Text = "Longest side (mm)", TextAlign = ContentAlignment.MiddleRight }, 368, 389, 121, 31);
        Add(size, 496, 390, 79, 28);
        Add(status, 25, 429, 550, 38);
        check = AddButton("Check path", 25, 474, 122, Check);
        trace = AddButton("Air trace", 155, 474, 106, () => { DialogResult = DialogResult.OK; }, !paperReady);
        draw = AddButton("Draw on paper", 269, 474, 139, () =>
        {
            DrawWithInk = true;
            DialogResult = DialogResult.OK;
        }, paperReady);
        AddButton("Close", 478, 474, 97, () => { DialogResult = DialogResult.Cancel; });
        surface.Changed += ResetStatus;
        size.ValueChanged += (_, _) => ResetStatus();
        ResetStatus();
    }

    private void Check()
    {
        status.Text = checkPath(Strokes, SizeInMillimeters);
    }

    private void ResetStatus()
    {
        bool hasDrawing = surface.HasDrawing;
        clear.Enabled = undo.Enabled = hasDrawing;
        check.Enabled = hasDrawing;
        trace.Enabled = hasDrawing && canTrace;
        draw.Enabled = hasDrawing && canDraw;
        status.Text = paperReady
            ? "The sketch is centered in the marked area. Air trace runs above the paper."
            : "Air trace runs at the current height. Calibrate the pen and teach the paper area to draw in ink.";
        if (!canTrace)
            status.Text = "You can check a sketch with PWM off. Enable the calibrated arm to run it.";
    }

    private int Pixels(int value) => (int)Math.Round(value * DeviceDpi / 96.0);

    private void Add(Control control, int x, int y, int width, int height)
    {
        control.SetBounds(Pixels(x), Pixels(y), Pixels(width), Pixels(height));
        Controls.Add(control);
    }

    private Button AddButton(string label, int x, int y, int width, Action click, bool accent = false)
    {
        var button = new Button { Text = label, FlatStyle = FlatStyle.Flat, BackColor = Color.White };
        if (accent)
        {
            button.BackColor = Color.FromArgb(0, 106, 97);
            button.ForeColor = Color.White;
        }
        button.Click += (_, _) => click();
        Add(button, x, y, width, 34);
        return button;
    }

    private sealed class SketchSurface : Control
    {
        private const int MaxStrokes = 128;
        private const int MaxPoints = 4096;
        private readonly List<List<PointF>> strokes;
        private List<PointF>? drawing;
        internal bool HasDrawing => strokes.Any(stroke => stroke.Count > 1);
        internal IReadOnlyList<PointF[]> Strokes => strokes.Where(stroke => stroke.Count > 1)
            .Select(stroke => stroke.ToArray()).ToArray();
        internal event Action? Changed;

        internal SketchSurface(List<List<PointF>> strokes)
        {
            this.strokes = strokes;
            AccessibleName = "Freehand drawing canvas";
            BackColor = Color.White;
            Cursor = Cursors.Cross;
            DoubleBuffered = true;
        }

        internal void AddPreset(bool square)
        {
            if (strokes.Count >= MaxStrokes || strokes.Sum(stroke => stroke.Count) + 5 > MaxPoints) return;
            float left = Width * 0.35f, top = Height * 0.25f, side = Height * 0.5f;
            List<PointF> stroke = [new(left, top), new(left, top + side), new(left + side, top + side)];
            if (square) stroke.AddRange([new(left + side, top), new(left, top)]);
            strokes.Add(stroke);
            Changed?.Invoke();
            Invalidate();
        }

        internal void Undo()
        {
            if (strokes.Count == 0) return;
            strokes.RemoveAt(strokes.Count - 1);
            Changed?.Invoke();
            Invalidate();
        }

        internal void ClearDrawing()
        {
            strokes.Clear();
            Changed?.Invoke();
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left || drawing != null || strokes.Count >= MaxStrokes ||
                strokes.Sum(stroke => stroke.Count) + 2 > MaxPoints) return;
            drawing = [e.Location];
            strokes.Add(drawing);
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Record(e.Location);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button != MouseButtons.Left) return;
            Record(e.Location);
            Capture = false;
        }

        protected override void OnMouseCaptureChanged(EventArgs e)
        {
            base.OnMouseCaptureChanged(e);
            if (Capture || drawing == null) return;
            if (drawing.Count < 2) strokes.Remove(drawing);
            drawing = null;
            Changed?.Invoke();
            Invalidate();
        }

        private void Record(Point point)
        {
            if (drawing == null || !Capture || strokes.Sum(stroke => stroke.Count) >= MaxPoints) return;
            var next = new PointF(Math.Clamp(point.X, 2, Width - 3), Math.Clamp(point.Y, 2, Height - 3));
            var last = drawing[^1];
            float dx = next.X - last.X, dy = next.Y - last.Y;
            if (dx * dx + dy * dy < 4) return;
            drawing.Add(next);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var border = new Pen(Color.FromArgb(188, 204, 196));
            e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            using var pen = new Pen(Color.FromArgb(0, 106, 97), 2.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            foreach (var stroke in strokes.Where(stroke => stroke.Count > 1)) e.Graphics.DrawLines(pen, stroke.ToArray());
        }
    }
}
