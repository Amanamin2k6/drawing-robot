using System.Drawing.Drawing2D;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServoCalibration;

internal sealed class SketchWindow : Form
{
    private const int MaxStrokes = 128;
    private const int MaxPoints = 4096;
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

        Add(new Label { Text = "Sketch", Font = new Font("Segoe UI", 24, FontStyle.Bold) }, 24, 15, 270, 47);
        Add(new Label { Text = "Longest side (mm)", TextAlign = ContentAlignment.MiddleRight }, 368, 25, 121, 31);
        Add(size, 496, 26, 79, 28);
        Add(new Label { Text = "Draw with the mouse, add a shape, or import a camera scan." }, 25, 66, 550, 25);
        Add(surface, 25, 96, 550, 282);
        AddButton("Add L", 25, 389, 63, () => surface.AddPreset(false));
        AddButton("Add square", 94, 389, 93, () => surface.AddPreset(true));
        AddButton("Demo shapes", 193, 389, 108, surface.AddDemoShapes);
        undo = AddButton("Undo", 307, 389, 60, surface.Undo);
        clear = AddButton("Clear", 373, 389, 60, surface.ClearDrawing);
        AddButton("Import scan…", 439, 389, 136, ImportScan);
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

    private void ImportScan()
    {
        using var picker = new OpenFileDialog
        {
            Title = "Import a camera scan",
            Filter = "Camera stroke file (*.json)|*.json"
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var (points, bounds) = ReadScan(picker.FileName);
            if (surface.HasDrawing && MessageBox.Show(this, "Replace the current sketch with the imported scan?",
                    "Import camera scan", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            float extent = Math.Max(bounds.Width, bounds.Height);
            size.Value = Math.Min(size.Maximum, Math.Round((decimal)extent, size.DecimalPlaces));
            surface.ShowScan(points, bounds);
            status.Text = extent > (float)size.Maximum
                ? $"Scan measured {extent:F1} mm across. Drawing size set to the {size.Maximum:F0} mm maximum."
                : $"Imported {points.Count} stroke(s). Longest side measured {extent:F1} mm.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            status.Text = error is JsonException ? "Choose a valid camera stroke JSON file." : error.Message;
        }
    }

    private static (List<PointF[]> Strokes, RectangleF Bounds) ReadScan(string filename)
    {
        using var file = File.OpenRead(filename);
        if (file.Length > 1_048_576) throw new InvalidDataException("The camera stroke file is too large.");
        var scan = JsonSerializer.Deserialize<CameraScan>(file);
        if (scan is not { Version: 1, Units: "mm", Strokes.Length: > 0 and <= MaxStrokes })
            throw new InvalidDataException("Choose a version 1 camera stroke file measured in millimeters.");

        var result = new List<PointF[]>();
        int count = 0;
        foreach (var stroke in scan.Strokes)
        {
            if (stroke == null || stroke.Length < 2 || stroke.Length > MaxPoints - count ||
                stroke.Any(point => point is not { Length: 2 } ||
                    point.Any(coordinate => !float.IsFinite(coordinate) || coordinate is < 0 or > 750)))
                throw new InvalidDataException("The scan contains malformed points or exceeds the sketch limits.");

            var points = stroke.Select(point => new PointF(point[0], point[1])).ToArray();
            if (points.Skip(1).All(point => point == points[0]))
                throw new InvalidDataException("The scan contains a stroke with no movement.");
            result.Add(points);
            count += points.Length;
        }

        var all = result.SelectMany(stroke => stroke).ToArray();
        var bounds = RectangleF.FromLTRB(all.Min(point => point.X), all.Min(point => point.Y),
            all.Max(point => point.X), all.Max(point => point.Y));
        if (Math.Max(bounds.Width, bounds.Height) < 0.5f)
            throw new InvalidDataException("The scan is smaller than the minimum drawing size of 0.5 mm.");
        return (result, bounds);
    }

    private sealed record CameraScan(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("units")] string? Units,
        [property: JsonPropertyName("strokes")] float[][][]? Strokes);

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

        internal void AddDemoShapes()
        {
            const int circleSegments = 32;
            const int demoPoints = 5 + 5 + circleSegments + 1;
            if (strokes.Count + 3 > MaxStrokes || strokes.Sum(stroke => stroke.Count) + demoPoints > MaxPoints)
                return;

            float side = Math.Min(Width / 5f, Height / 3f);
            float top = Height * 0.28f - side / 2;
            strokes.Add(ClosedRectangle(Width * 0.30f - side * 0.7f, top, side * 1.4f, side));
            strokes.Add(ClosedRectangle(Width * 0.70f - side / 2, top, side, side));

            var circle = new List<PointF>(circleSegments + 1);
            for (int segment = 0; segment < circleSegments; segment++)
            {
                double angle = segment * Math.Tau / circleSegments;
                circle.Add(new(Width * 0.50f + side / 2 * (float)Math.Cos(angle),
                    Height * 0.72f + side / 2 * (float)Math.Sin(angle)));
            }
            circle.Add(circle[0]);
            strokes.Add(circle);
            Changed?.Invoke();
            Invalidate();
        }

        private static List<PointF> ClosedRectangle(float left, float top, float width, float height) =>
            [new(left, top), new(left, top + height), new(left + width, top + height),
                new(left + width, top), new(left, top)];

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

        internal void ShowScan(IReadOnlyList<PointF[]> points, RectangleF bounds)
        {
            const float margin = 14;
            float scale = Math.Min((Width - 2 * margin) / Math.Max(bounds.Width, 0.01f),
                (Height - 2 * margin) / Math.Max(bounds.Height, 0.01f));
            float left = (Width - bounds.Width * scale) / 2;
            float top = (Height - bounds.Height * scale) / 2;
            strokes.Clear();
            strokes.AddRange(points.Select(stroke => stroke.Select(point =>
                new PointF(left + (point.X - bounds.X) * scale, top + (point.Y - bounds.Y) * scale)).ToList()));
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
