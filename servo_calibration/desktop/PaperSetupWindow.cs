namespace ServoCalibration;

internal sealed class PaperSetupWindow : Form
{
    private readonly ToolPoint?[] marks = new ToolPoint?[3];
    private readonly Func<ToolPoint?> position;
    private readonly Action<PaperFrame> save;
    private readonly Label status = new();
    private readonly NumericUpDown lift = new()
    {
        Minimum = 0.5m, Maximum = 10, Increment = 0.5m, DecimalPlaces = 1, Value = 2,
        AccessibleName = "Pen lift in millimeters"
    };

    internal PaperSetupWindow(Func<ToolPoint?> position, Action<PaperFrame> save)
    {
        this.position = position;
        this.save = save;
        Text = "Drawing Robot — Paper Setup";
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        StartPosition = FormStartPosition.Manual;
        ClientSize = new Size(Pixels(470), Pixels(326));
        Font = new Font("Segoe UI", 10);
        BackColor = Color.FromArgb(246, 248, 246);
        ForeColor = Color.FromArgb(25, 44, 52);

        Add(new Label { Text = "Teach the paper area", Font = new Font("Segoe UI", 19, FontStyle.Bold) }, 20, 12, 430, 38);
        Add(new Label { Text = "Tape down the paper. Use the joystick to bring the pen just into contact at each mark." },
            20, 56, 430, 43);
        AddMark(0, "Record origin", "Upper-left of the drawing area");
        AddMark(1, "Record X mark", "To the right of the origin");
        AddMark(2, "Record Y mark", "Directly below the origin");
        Add(new Label { Text = "Pen lift (mm)", TextAlign = ContentAlignment.MiddleLeft }, 20, 223, 112, 30);
        Add(lift, 135, 225, 71, 25);
        AddButton("Use paper area", 310, 223, 140, () => SaveFrame());
        Add(status, 20, 265, 430, 49);
        status.Text = "Choose reachable marks. Raise the pen with the joystick when moving between them.";
    }

    internal void OpenBeside(Form owner)
    {
        Rectangle screen = Screen.FromControl(owner).WorkingArea;
        int x = owner.Right + 8;
        if (x + Width > screen.Right) x = Math.Max(screen.Left, owner.Left - Width - 8);
        int y = Math.Clamp(owner.Top, screen.Top, Math.Max(screen.Top, screen.Bottom - Height));
        Location = new Point(x, y);
        Show(owner);
    }

    private void AddMark(int index, string label, string description)
    {
        int y = 108 + index * 37;
        var result = new Label { Text = description, TextAlign = ContentAlignment.MiddleLeft };
        Add(result, 180, y, 270, 31);
        AddButton(label, 20, y, 151, () =>
        {
            if (position() is not ToolPoint point)
            {
                status.Text = "Enable the arm and release the joystick. Wait for the current move to finish.";
                return;
            }
            marks[index] = point;
            result.Text = $"Recorded  X {point.X:F1}   Y {point.Y:F1}   Z {point.Z:F1} mm";
            status.Text = "Mark recorded at the commanded pen position.";
        });
    }

    private void SaveFrame()
    {
        if (marks[0] is not ToolPoint origin || marks[1] is not ToolPoint right || marks[2] is not ToolPoint down)
        {
            status.Text = "Record all three marks first.";
            return;
        }
        if (position() is not ToolPoint)
        {
            status.Text = "Enable the arm and wait for the current move to finish before saving.";
            return;
        }
        var paper = PaperFrame.Create(origin, right, down, (double)lift.Value, out string reason);
        if (paper == null)
        {
            status.Text = reason;
            return;
        }
        save(paper);
        Close();
    }

    private int Pixels(int value) => (int)Math.Round(value * DeviceDpi / 96.0);

    private void Add(Control control, int x, int y, int width, int height)
    {
        control.SetBounds(Pixels(x), Pixels(y), Pixels(width), Pixels(height));
        Controls.Add(control);
    }

    private void AddButton(string text, int x, int y, int width, Action click)
    {
        var button = new Button { Text = text, FlatStyle = FlatStyle.Flat, BackColor = Color.White };
        button.Click += (_, _) => click();
        Add(button, x, y, width, 31);
    }
}
