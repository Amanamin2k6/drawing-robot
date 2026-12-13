using System.Drawing.Drawing2D;
using System.Text;
using System.Text.Json;

namespace ServoCalibration;

internal sealed class TextDrawingWindow : Form
{
    private const float DefaultHeight = BlockLettering.Height;
    private static readonly Color Ink = Color.FromArgb(25, 44, 52);
    private static readonly Color Accent = Color.FromArgb(0, 106, 97);
    private static readonly CrayonColor[] DefaultColors = [CrayonColor.Black, CrayonColor.Yellow, CrayonColor.Brown];
    private readonly RichTextBox editor = new()
    {
        AccessibleName = "Text to draw", DetectUrls = false, HideSelection = false,
        Multiline = false, MaxLength = 128, WordWrap = false, ScrollBars = RichTextBoxScrollBars.None
    };
    private readonly NumericUpDown height = new()
    {
        Minimum = 5, Maximum = (decimal)DefaultHeight, Value = (decimal)DefaultHeight, Increment = 1,
        AccessibleName = "Letter height in millimeters"
    };
    private readonly TextPreview preview = new();
    private readonly Label setupLabel = new();
    private readonly Label status = new();
    private readonly Button[] colorButtons = new Button[3];
    private readonly Func<IReadOnlyList<int[]>, double> checkMotion;
    private readonly Button check, air, draw;
    private readonly bool canPlay;
    private string previousText;
    internal TextCalibration? Setup { get; private set; }
    internal string? Draft => editor.Rtf;
    internal decimal LetterHeight => height.Value;
    internal IReadOnlyList<int[]>? Waypoints { get; private set; }
    internal bool InkRun { get; private set; }

    internal TextDrawingWindow(TextCalibration? setup, string? draft, decimal letterHeight,
        bool canPlay, Func<IReadOnlyList<int[]>, double> checkMotion)
    {
        this.canPlay = canPlay;
        this.checkMotion = checkMotion;
        Setup = setup;
        height.Value = letterHeight;

        Text = "Drawing Robot — Write Text";
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ClientSize = new(Pixels(610), Pixels(438));
        MinimizeBox = MaximizeBox = false;
        Font = new("Segoe UI", 10);
        ForeColor = Ink;
        BackColor = Color.FromArgb(246, 248, 246);

        Add(new Label { Text = "Write text", Font = new("Segoe UI", 24, FontStyle.Bold) }, 25, 13, 300, 46);
        Button("Load text setup…", 423, 19, 162, LoadSetup);
        Add(new Label { Text = "Type letters, spaces or commas. Select letters to choose a crayon color." }, 26, 68, 560, 23);
        editor.Font = new("Segoe UI", 16);
        editor.Text = "ABC";
        if (draft != null) editor.Rtf = draft;
        Add(editor, 26, 97, 559, 39);

        for (int index = 0; index < colorButtons.Length; index++)
        {
            int slot = index;
            colorButtons[index] = Button("", 26 + index * 86, 145, 79, () =>
            {
                if (colorButtons[slot].Tag is CrayonColor color) ApplyColor(color);
            });
        }
        Add(new Label { Text = "Letter height (mm)", TextAlign = ContentAlignment.MiddleRight }, 372, 148, 139, 28);
        Add(height, 518, 149, 67, 28);
        Add(preview, 26, 194, 559, 119);
        Add(setupLabel, 26, 320, 559, 23);
        Add(status, 26, 345, 559, 43);
        check = Button("Check path", 26, 393, 123, () => Prepare(ink: true, play: false));
        air = Button("Air trace", 158, 393, 111, () => Prepare(ink: false, play: true));
        draw = Button("Draw on paper", 278, 393, 141, () => Prepare(ink: true, play: true));
        draw.BackColor = Accent;
        draw.ForeColor = Color.White;
        CancelButton = Button("Close", 492, 393, 93, () => DialogResult = DialogResult.Cancel);

        previousText = editor.Text;
        editor.TextChanged += (_, _) => UpdateText();
        height.ValueChanged += (_, _) => RefreshPreview();
        RefreshPreview();
    }

    private static Color DisplayColor(CrayonColor color) => color switch
    {
        CrayonColor.Yellow => Color.FromArgb(156, 109, 0),
        CrayonColor.Brown => Color.FromArgb(118, 64, 38),
        CrayonColor.Red => Color.FromArgb(178, 48, 48),
        CrayonColor.Green => Color.FromArgb(30, 119, 67),
        CrayonColor.Blue => Color.FromArgb(35, 90, 167),
        _ => Color.Black
    };

    private CrayonColor[] Palette() => Setup?.Crayons.Keys.Order().ToArray() ?? DefaultColors;

    private void UpdateText()
    {
        string text = editor.Text;
        int beginning = 0;
        int sharedLength = Math.Min(previousText.Length, text.Length);
        while (beginning < sharedLength && previousText[beginning] == text[beginning])
            beginning++;
        int trailing = 0;
        while (trailing < sharedLength - beginning && previousText[^(trailing + 1)] == text[^(trailing + 1)])
            trailing++;
        previousText = text;

        int inserted = text.Length - beginning - trailing;
        if (inserted > 0)
        {
            int start = editor.SelectionStart, length = editor.SelectionLength;
            editor.Select(beginning, inserted);
            editor.SelectionColor = Ink;
            editor.Select(start, length);
        }
        RefreshPreview();
    }

    private void ApplyColor(CrayonColor color)
    {
        if (editor.SelectionLength == 0)
        {
            status.Text = "Select one or more letters first.";
            editor.Focus();
            return;
        }
        editor.SelectionColor = DisplayColor(color);
        editor.Focus();
        RefreshPreview();
    }

    private IReadOnlyList<LetterStroke> ReadStrokes(IReadOnlyList<CrayonColor> palette, DemoWord? demo)
    {
        string input = editor.Text;
        var text = new StringBuilder(input.Length);
        var colors = new List<CrayonColor>(input.Length);
        int start = editor.SelectionStart, length = editor.SelectionLength;
        for (int index = 0; index < input.Length; index++)
        {
            char letter = input[index];
            if (letter == ',' || (demo != null && letter == ' ')) continue;
            CrayonColor defaultColor = demo == null ? palette[0] : demo.Colors[text.Length];
            editor.Select(index, 1);
            int swatch = editor.SelectionColor.ToArgb();
            colors.Add(palette.FirstOrDefault(color => DisplayColor(color).ToArgb() == swatch, defaultColor));
            text.Append(letter);
        }
        editor.Select(start, length);
        return BlockLettering.Layout(text.ToString(), colors, demo?.Height ?? (float)height.Value);
    }

    private void RefreshPreview()
    {
        string word = "";
        DemoWord? demo = Setup?.FindDemoWord(editor.Text, out word);
        CrayonColor[] palette = Palette();
        for (int index = 0; index < colorButtons.Length; index++)
        {
            var button = colorButtons[index];
            button.Visible = index < palette.Length;
            if (index >= palette.Length) continue;
            CrayonColor color = palette[index];
            button.Tag = color;
            button.Text = color.ToString();
            button.ForeColor = DisplayColor(color);
        }
        height.Enabled = demo == null;
        setupLabel.Text = Setup == null ? "No text setup loaded." : $"Calibrated crayons: {string.Join(", ", palette)}";
        try
        {
            preview.Strokes = ReadStrokes(palette, demo);
            if (demo != null)
                setupLabel.Text = $"Demo placement for {word} · {demo.Height:g} mm · " +
                    string.Join(", ", preview.Strokes.Select(stroke => stroke.Color).Distinct());
            status.Text = Setup == null ? "Load a text setup for this paper strip to check or draw the path." :
                canPlay ? "Check the path, then run an air trace before drawing." :
                "Enable the arm at the setup’s parked pose to run a path.";
        }
        catch (InvalidDataException error)
        {
            preview.Strokes = [];
            status.Text = error.Message;
        }

        check.Enabled = Setup != null && preview.Strokes.Count > 0;
        air.Enabled = draw.Enabled = check.Enabled && canPlay;
        preview.Invalidate();
    }

    private void LoadSetup()
    {
        using var picker = new OpenFileDialog
        {
            Title = "Load a calibrated text setup",
            Filter = "Text setup (*.json)|*.json"
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            Setup = TextCalibration.Load(picker.FileName);
            RefreshPreview();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            status.Text = error is JsonException ? "Choose a valid text setup JSON file." : error.Message;
        }
    }

    private void Prepare(bool ink, bool play)
    {
        try
        {
            if (Setup == null) throw new InvalidDataException("Load a text setup first.");
            var demo = Setup.FindDemoWord(editor.Text, out _);
            var strokes = ReadStrokes(Palette(), demo);
            var waypoints = Setup.Plan(strokes, ink, demo);
            double seconds = checkMotion(waypoints);
            if (!play)
            {
                status.Text = $"Path fits the calibrated strip and travel limits. Estimated ink time {seconds:F0} seconds.";
                return;
            }
            Waypoints = waypoints;
            InkRun = ink;
            DialogResult = DialogResult.OK;
        }
        catch (InvalidDataException error)
        {
            status.Text = error.Message;
        }
    }

    private int Pixels(int value) => (int)Math.Round(value * DeviceDpi / 96.0);

    private void Add(Control control, int x, int y, int width, int height)
    {
        control.SetBounds(Pixels(x), Pixels(y), Pixels(width), Pixels(height));
        Controls.Add(control);
    }

    private Button Button(string caption, int x, int y, int width, Action click)
    {
        var button = new Button { Text = caption, FlatStyle = FlatStyle.Flat, BackColor = Color.White };
        button.FlatAppearance.BorderColor = Color.FromArgb(190, 203, 198);
        button.Click += (_, _) => click();
        Add(button, x, y, width, 34);
        return button;
    }

    private sealed class TextPreview : Control
    {
        internal IReadOnlyList<LetterStroke> Strokes { get; set; } = [];

        internal TextPreview()
        {
            AccessibleName = "Crayon stroke preview";
            BackColor = Color.White;
            DoubleBuffered = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            using var border = new Pen(Color.FromArgb(190, 203, 198));
            e.Graphics.DrawRectangle(border, 0, 0, Width - 1, Height - 1);
            if (Strokes.Count == 0) return;

            float right = Strokes.Max(stroke => stroke.Points.Max(point => point.X));
            float scale = Math.Min((Width - 34) / Math.Max(1, right), (Height - 30) / DefaultHeight);
            foreach (LetterStroke stroke in Strokes)
            {
                using var pen = new Pen(DisplayColor(stroke.Color), 2.8f)
                    { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
                e.Graphics.DrawLines(pen, stroke.Points.Select(point =>
                    new PointF(17 + point.X * scale, (Height - DefaultHeight * scale) / 2 + point.Y * scale)).ToArray());
            }
        }
    }
}
