using System.Globalization;
using System.Text.Json;

namespace ServoCalibration;

internal sealed class CartesianSetup : Form
{
    private static readonly string ProfilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DrawingRobot", "end-effector.json");
    private static readonly string DraftPath = Path.Combine(Path.GetDirectoryName(ProfilePath)!, "end-effector-draft.json");
    private readonly TextBox[] measurements = new TextBox[5];
    private readonly TextBox[,] jointAngles = new TextBox[4, 4];
    private readonly Label error = new() { ForeColor = Color.Firebrick };
    internal CartesianProfile? Profile { get; private set; }

    internal CartesianSetup(CartesianProfile? profile, IReadOnlyDictionary<int, Travel> limits)
    {
        Text = "Drawing Robot — End Effector Setup";
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        ClientSize = new Size(Pixels(725), Pixels(625));
        Font = new Font("Segoe UI", 10);

        Add(new Label { Text = "End effector setup", Font = new Font("Segoe UI", 23, FontStyle.Bold) }, 24, 15, 675, 50);
        Add(new Label { Text = "Measure from pivot center to pivot center. Use the paper or table as Z = 0." }, 26, 70, 675, 28);

        SetupDraft? draft = ReadSaved<SetupDraft>(DraftPath);
        if (draft?.IsValid != true) draft = null;
        string[] names = ["Height of shoulder", "Shoulder to elbow", "Elbow to wrist pitch",
            "Wrist to tip, forward with tool level", "Wrist to tip, down with tool level"];
        double?[] values = [profile?.ShoulderHeight, profile?.UpperLength, profile?.ForearmLength, profile?.ToolForward, profile?.ToolDrop];
        for (int i = 0; i < names.Length; i++)
        {
            int y = 104 + i * 33;
            Add(new Label { Text = $"{names[i]} (mm)" }, 26, y + 2, 345, 25);
            measurements[i] = AddEntry(names[i], values[i], 379, y, 107);
            if (draft != null) measurements[i].Text = draft.Measurements[i];
        }

        Add(new Label { Text = "Joint angles in degrees", Font = new Font("Segoe UI", 12, FontStyle.Bold) }, 26, 281, 675, 29);
        Add(new Label { Text = "Base zero points forward. Shoulder zero is horizontal. Positive angles go left or up." }, 26, 311, 675, 27);
        Add(new Label { Text = "Elbow is relative to the upper arm. Wrist pitch is relative to the forearm." }, 26, 338, 675, 27);
        Add(new Label { Text = "First pulse (µs)" }, 183, 378, 133, 26);
        Add(new Label { Text = "First angle (°)" }, 310, 378, 133, 26);
        Add(new Label { Text = "Second pulse (µs)" }, 432, 378, 142, 26);
        Add(new Label { Text = "Second angle (°)" }, 570, 378, 134, 26);
        for (int channel = 0; channel < CartesianModel.JointCount; channel++)
        {
            string joint = ArmWindow.JointNames[channel];
            int y = 405 + channel * 33;
            var sample = profile?.Joints.ElementAtOrDefault(channel);
            int home = limits.GetValueOrDefault(channel)?.StartPulse ?? Travel.DefaultHome;
            Add(new Label { Text = $"CH {channel}   {joint}" }, 26, y + 2, 155, 25);
            jointAngles[channel, 0] = AddEntry($"{joint} first pulse", sample?.AnchorPulse ?? home, 183, y, 107);
            jointAngles[channel, 1] = AddEntry($"{joint} first angle", sample?.CenterDegrees, 310, y, 103);
            jointAngles[channel, 2] = AddEntry($"{joint} second pulse", sample?.ReferencePulse, 432, y, 109);
            jointAngles[channel, 3] = AddEntry($"{joint} second angle", sample?.ReferenceDegrees, 570, y, 109);
            if (draft != null)
                for (int field = 0; field < 4; field++) jointAngles[channel, field].Text = draft.JointAngles[channel][field];
        }

        Add(new Label { Text = "With zero tool offsets, skip wrist pitch. Leave the second base reading blank for side-view motion." }, 26, 541, 675, 25);
        Add(error, 26, 570, 480, 46);
        var save = new Button { Text = "Save setup" };
        save.Click += (_, _) => Save();
        Add(save, 546, 569, 151, 37);
        AcceptButton = save;
    }

    private int Pixels(int logical) => (int)Math.Round(logical * DeviceDpi / 96.0);

    private void Add(Control control, int x, int y, int width, int height)
    {
        control.SetBounds(Pixels(x), Pixels(y), Pixels(width), Pixels(height));
        Controls.Add(control);
    }

    private TextBox AddEntry(string name, double? value, int x, int y, int width)
    {
        var entry = new TextBox { AccessibleName = name, Text = value?.ToString(CultureInfo.CurrentCulture) ?? "" };
        Add(entry, x, y, width, 29);
        return entry;
    }

    private void Save()
    {
        var dimensions = new double[measurements.Length];
        for (int i = 0; i < dimensions.Length; i++)
        {
            if (!double.TryParse(measurements[i].Text, NumberStyles.Float, CultureInfo.CurrentCulture, out dimensions[i]))
            {
                error.Text = "Enter all five measurements. Use 0 for either tool offset if it is zero.";
                measurements[i].Focus();
                return;
            }
        }
        bool wristOnly = dimensions[3] == 0 && dimensions[4] == 0;
        var samples = new AngleSample?[wristOnly ? CartesianModel.WristPivotJointCount : CartesianModel.JointCount];
        for (int channel = 0; channel < samples.Length; channel++)
        {
            if (wristOnly && channel == 0 && string.IsNullOrWhiteSpace(jointAngles[0, 2].Text) &&
                string.IsNullOrWhiteSpace(jointAngles[0, 3].Text)) continue;
            if (!int.TryParse(jointAngles[channel, 0].Text, out int firstPulse) ||
                !double.TryParse(jointAngles[channel, 1].Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double firstAngle) ||
                !int.TryParse(jointAngles[channel, 2].Text, out int secondPulse) ||
                !double.TryParse(jointAngles[channel, 3].Text, NumberStyles.Float, CultureInfo.CurrentCulture, out double secondAngle) ||
                !(samples[channel] = new AngleSample(firstAngle, secondPulse, secondAngle, firstPulse)).IsValidFor(channel))
            {
                error.Text = $"CH {channel} needs two different pulses and two measured angles.";
                jointAngles[channel, 0].Focus();
                return;
            }
        }
        var edited = new CartesianProfile(dimensions[0], dimensions[1], dimensions[2], dimensions[3], dimensions[4], samples);
        if (!edited.IsValid)
        {
            error.Text = "Enter finite distances. Shoulder height and both link lengths must be positive.";
            return;
        }
        try
        {
            Store(ProfilePath, edited);
            Profile = edited;
            DialogResult = DialogResult.OK;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error.Text = "The setup could not be saved. Check the application data folder.";
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        try
        {
            if (DialogResult == DialogResult.OK)
            {
                File.Delete(DraftPath);
            }
            else
            {
                var draft = new SetupDraft(measurements.Select(field => field.Text).ToArray(),
                    Enumerable.Range(0, CartesianModel.JointCount).Select(channel =>
                        Enumerable.Range(0, 4).Select(field => jointAngles[channel, field].Text).ToArray()).ToArray());
                Store(DraftPath, draft);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        base.OnFormClosing(e);
    }

    internal static CartesianProfile? LoadProfile()
    {
        var profile = ReadSaved<CartesianProfile>(ProfilePath);
        return profile?.IsValid == true ? profile : null;
    }

    private static T? ReadSaved<T>(string path) where T : class
    {
        try
        {
            if (File.Exists(path)) return JsonSerializer.Deserialize<T>(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    private static void Store<T>(string path, T data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, path, true);
    }

    private sealed record SetupDraft(string[] Measurements, string[][] JointAngles)
    {
        internal bool IsValid => Measurements is { Length: 5 } &&
            JointAngles is { Length: CartesianModel.JointCount } && JointAngles.All(row => row is { Length: 4 });
    }
}
