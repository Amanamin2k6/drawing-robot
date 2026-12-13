using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServoCalibration;

internal enum CrayonColor { Black, Yellow, Brown, Red, Green, Blue }

internal sealed record LetterStroke(char Letter, int LetterIndex, CrayonColor Color, PointF[] Points);

internal static class BlockLettering
{
    internal const float Height = 20;
    private const float Advance = 16;
    private static readonly LetterFont Font = LoadLetters();

    internal static IReadOnlyList<LetterStroke> Layout(string text, IReadOnlyList<CrayonColor> colors, float height)
    {
        var strokes = new List<LetterStroke>();
        float scale = height / Height;
        float top = (Height - height) / 2;
        int first = text.Length - text.TrimStart(' ').Length;
        float left = 0;
        for (int index = first; index < text.Length; index++)
        {
            char letter = char.ToUpperInvariant(text[index]);
            if (letter == ' ')
            {
                left += Advance;
                continue;
            }
            if (!Font.Letters.TryGetValue(letter, out var glyph))
                throw new InvalidDataException("Use letters A through Z and spaces.");
            foreach (PointF[] stroke in glyph)
                strokes.Add(new(letter, index, colors[index], stroke.Select(p =>
                    new PointF((left + p.X) * scale, top + p.Y * scale)).ToArray()));
            left += Font.Advances.GetValueOrDefault(letter, Advance);
        }
        if (strokes.Count == 0) throw new InvalidDataException("Type at least one letter.");
        return strokes;
    }

    private static LetterFont LoadLetters()
    {
        using var resource = typeof(BlockLettering).Assembly.GetManifestResourceStream("DrawingRobot.Alphabet.json")!;
        var source = JsonSerializer.Deserialize<LetterFontFile>(resource)!;
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
        if (source.Letters.Count != alphabet.Length || alphabet.Any(letter =>
            !source.Letters.TryGetValue(letter.ToString(), out var glyph) ||
            glyph is not { Length: > 0 } || glyph.Any(stroke => stroke is not { Length: >= 2 } ||
                stroke.Any(point => point is not { Length: 2 } ||
                    !float.IsFinite(point[0]) || point[0] < 0 ||
                    !float.IsFinite(point[1]) || point[1] < 0 || point[1] > Height))))
            throw new InvalidDataException("The block font needs drawable strokes for all letters A through Z.");
        var letters = source.Letters.ToDictionary(pair => pair.Key[0], pair => pair.Value.Select(stroke =>
            stroke.Select(p => new PointF(p[0], p[1])).ToArray()).ToArray());
        return new(letters, source.Advances.ToDictionary(pair => pair.Key[0], pair => pair.Value));
    }

    private sealed record LetterFont(Dictionary<char, PointF[][]> Letters, Dictionary<char, float> Advances);

    private sealed record LetterFontFile(
        [property: JsonPropertyName("letters")] Dictionary<string, float[][][]> Letters,
        [property: JsonPropertyName("advance_mm")] Dictionary<string, float> Advances);
}

internal sealed record TextCalibration(
    [property: JsonPropertyName("parked_us")] int[] Park,
    [property: JsonPropertyName("transit_us")] int[] Transit,
    [property: JsonPropertyName("roll_change_us")] int[]? RollChange,
    [property: JsonPropertyName("crayons")] Dictionary<CrayonColor, CrayonCalibration> Crayons,
    [property: JsonPropertyName("demo_words")] Dictionary<string, DemoWord>? DemoWords = null)
{
    internal static TextCalibration Load(string filename)
    {
        using var file = File.OpenRead(filename);
        if (file.Length > 1_048_576) throw new InvalidDataException("The text setup file is too large.");
        var options = new JsonSerializerOptions();
        options.Converters.Add(new JsonStringEnumConverter<CrayonColor>(allowIntegerValues: false));
        var setup = JsonSerializer.Deserialize<TextCalibration>(file, options);
        if (setup is null || !ValidPose(setup.Park, 6) || !ValidPose(setup.Transit, 4) ||
            (setup.RollChange != null && !ValidPose(setup.RollChange, 4)) ||
            setup.Crayons is not { Count: > 0 and <= 3 })
            throw new InvalidDataException("The text setup needs a parked pose, raised transit pose, and crayon calibration.");
        foreach (var calibration in setup.Crayons.Values)
        {
            if (calibration is null) throw new InvalidDataException("Each crayon needs a contact calibration.");
            calibration.Validate();
        }
        if (!setup.Crayons.Values.Any(crayon => crayon.Roll == setup.Park[4]))
            throw new InvalidDataException("The parked wrist roll must match one of the calibrated crayons.");
        if (setup.Crayons.Values.Select(crayon => crayon.Roll).Distinct().Count() != setup.Crayons.Count)
            throw new InvalidDataException("Each crayon must have a distinct wrist-roll pulse.");
        if (setup.DemoWords != null)
        {
            foreach (var (word, placement) in setup.DemoWords)
            {
                if (word.Length is < 1 or > 128 || word.Any(letter => letter is < 'A' or > 'Z') ||
                    placement == null || placement.Colors == null || placement.Colors.Length != word.Length ||
                    placement.Colors.Any(color => !setup.Crayons.ContainsKey(color)) ||
                    placement.Height is < 5 or > BlockLettering.Height ||
                    placement.BaseOffset is < -2000 or > 2000 || placement.BaseOffset % 5 != 0 ||
                    (placement.InkShoulderPress is int press && (press < 0 || press % 5 != 0)))
                    throw new InvalidDataException("A demo word needs uppercase letters, one calibrated color per letter, and a valid placement.");
                if (placement.TopStrokeExtraPress?.Any(entry => entry.Key.Length != 1 ||
                    !word.Contains(entry.Key, StringComparison.Ordinal) || entry.Value < 0 || entry.Value % 5 != 0) == true)
                    throw new InvalidDataException("Extra top-stroke press needs a letter from the demo word and a nonnegative 5 µs increment.");
                var strokes = BlockLettering.Layout(word, placement.Colors, placement.Height);
                _ = setup.Plan(strokes, ink: true, placement);
                _ = setup.Plan(strokes, ink: false, placement);
            }
        }
        return setup;
    }

    internal DemoWord? FindDemoWord(string text, out string word)
    {
        word = text.Replace(",", "").Replace(" ", "").ToUpperInvariant();
        return DemoWords?.GetValueOrDefault(word);
    }

    internal static bool ValidPose(int[]? pose, int length) => pose is not null && pose.Length == length &&
        pose.Select((pulse, channel) => channel == 5 ? pulse == 0 :
            pulse % 5 == 0 && pulse >= Travel.MinimumPulse && pulse <= Travel.MaximumPulseFor(channel)).All(valid => valid);

    internal IReadOnlyList<int[]> Plan(IReadOnlyList<LetterStroke> strokes, bool ink, DemoWord? placement = null)
    {
        var path = new List<int[]> { Park };
        int baseOffset = placement?.BaseOffset ?? 0;
        double topBandEnd = placement == null ? 0 :
            (BlockLettering.Height - placement.Height) / 2 + placement.Height / 4;
        int roll = Park[4];
        CrayonCalibration? active = null;

        void Add(int[] pose)
        {
            if (!pose.SequenceEqual(path[^1])) path.Add(pose);
        }

        void AddWithRoll(int[] pose) => Add([.. pose, roll, 0]);

        void ReturnToTransit()
        {
            if (active != null)
            {
                Add(active.At(0, BlockLettering.Height / 2, raised: true, baseOffset: baseOffset));
                Add(active.At(0, BlockLettering.Height / 2, raised: true, transitBase: Transit[0]));
            }
            AddWithRoll(Transit);
        }

        void SelectRoll(int next)
        {
            if (next == roll) return;
            if (RollChange == null)
                throw new InvalidDataException("Teach a raised wrist-roll change pose before using multiple colors.");
            AddWithRoll(RollChange);
            roll = next;
            AddWithRoll(RollChange);
            AddWithRoll(Transit);
        }

        foreach (LetterStroke stroke in strokes)
        {
            if (!Crayons.TryGetValue(stroke.Color, out var crayon))
                throw new InvalidDataException($"Load a contact calibration for {stroke.Color.ToString().ToLowerInvariant()}.");
            if (active != crayon)
            {
                ReturnToTransit();
                SelectRoll(crayon.Roll);
                Add(crayon.At(0, BlockLettering.Height / 2, raised: true, transitBase: Transit[0]));
                Add(crayon.At(0, BlockLettering.Height / 2, raised: true, baseOffset: baseOffset));
                active = crayon;
            }

            bool usesDemoCrayon = placement != null && placement.Colors[stroke.LetterIndex] == stroke.Color;
            double normalPress = (usesDemoCrayon ? placement!.InkShoulderPress : null) ?? crayon.Press;
            int topExtraPress = usesDemoCrayon
                ? placement!.TopStrokeExtraPress?.GetValueOrDefault(stroke.Letter.ToString()) ?? 0
                : 0;
            void AddDrawingPoint(double x, double y)
            {
                double press = y <= topBandEnd ? normalPress + topExtraPress : normalPress;
                Add(crayon.At(x, y, raised: !ink, baseOffset: baseOffset, inkShoulderPress: press));
            }

            PointF first = stroke.Points[0];
            Add(crayon.At(first.X, first.Y, raised: true, baseOffset: baseOffset));
            AddDrawingPoint(first.X, first.Y);
            for (int index = 1; index < stroke.Points.Length; index++)
            {
                PointF start = stroke.Points[index - 1], end = stroke.Points[index];
                double dx = end.X - start.X, dy = end.Y - start.Y;
                int steps = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(dx * dx + dy * dy) / 2));
                for (int step = 1; step <= steps; step++)
                    AddDrawingPoint(start.X + dx * step / steps, start.Y + dy * step / steps);
            }
            PointF last = stroke.Points[^1];
            Add(crayon.At(last.X, last.Y, raised: true, baseOffset: baseOffset));
        }
        ReturnToTransit();
        SelectRoll(Park[4]);
        Add(Park);
        return path;
    }
}

internal sealed record DemoWord(
    [property: JsonPropertyName("colors")] CrayonColor[] Colors,
    [property: JsonPropertyName("height_mm")] float Height,
    [property: JsonPropertyName("base_offset_us")] int BaseOffset,
    [property: JsonPropertyName("ink_shoulder_press_us")] int? InkShoulderPress,
    [property: JsonPropertyName("top_stroke_extra_press_us")] Dictionary<string, int>? TopStrokeExtraPress);

internal sealed record CrayonCalibration(
    [property: JsonPropertyName("first_contact_us")] int[] Contact,
    [property: JsonPropertyName("contact_rows_us")] double[][] Rows,
    [property: JsonPropertyName("us_per_mm")] double[] Gains,
    [property: JsonPropertyName("lift_offsets_us")] int[] Lift,
    [property: JsonPropertyName("ink_shoulder_press_us")] int Press,
    [property: JsonPropertyName("joint_limits_us")] int[][] Limits)
{
    internal int Roll => Contact[4];

    internal void Validate()
    {
        if (!TextCalibration.ValidPose(Contact, 6) || Gains is not { Length: 4 } ||
            Gains.Any(gain => !double.IsFinite(gain)) || Gains[0] == 0 ||
            Lift is not { Length: 2 } || Lift[0] <= 0 || Lift[1] >= 0 || Lift.Any(pulse => pulse % 5 != 0) ||
            Press < 0 || Press % 5 != 0 || Limits is not { Length: 5 } ||
            Limits.Where((limit, channel) => limit is not { Length: 2 } || limit[0] > limit[1] ||
                limit[0] < Travel.MinimumPulse || limit[1] > Travel.MaximumPulseFor(channel)).Any() ||
            Rows is not { Length: >= 2 } || Rows.Any(row => row is not { Length: 4 } || row.Any(value => !double.IsFinite(value))) ||
            Rows[0][0] != 0 || Rows[^1][0] != BlockLettering.Height ||
            Rows.Zip(Rows.Skip(1)).Any(pair => pair.First[0] >= pair.Second[0]))
            throw new InvalidDataException("Each crayon needs ordered contact rows covering 0 to 20 mm, lift offsets, and travel limits.");

        if (!At(0, BlockLettering.Height / 2, raised: false, applyPress: false).SequenceEqual(Contact))
            throw new InvalidDataException("A crayon's 10 mm row must match its first contact pose.");
        foreach (double[] row in Rows)
        {
            _ = At(0, row[0], raised: true);
            _ = At(0, row[0], raised: false);
        }
    }

    internal int[] At(double x, double y, bool raised, int? transitBase = null, bool applyPress = true,
        int baseOffset = 0, double? inkShoulderPress = null)
    {
        int upper = Array.FindIndex(Rows, 1, row => row[0] >= y);
        double[] low = Rows[upper - 1], high = Rows[upper];
        double ratio = (y - low[0]) / (high[0] - low[0]);
        double Interpolate(int channel) => low[channel] + (high[channel] - low[channel]) * ratio;
        double Step(double pulse) => 5 * Math.Round(pulse / 5);

        double[] pose = [
            Step(Contact[0] + Gains[0] * x) + baseOffset,
            Step(Interpolate(1)) + (raised ? Lift[0] : applyPress ? -(inkShoulderPress ?? Press) : 0),
            Step(Interpolate(2)),
            Step(Interpolate(3)) + (raised ? Lift[1] : 0),
            Roll, 0
        ];
        for (int channel = 0; channel < Limits.Length; channel++)
        {
            if (!double.IsFinite(pose[channel]) || pose[channel] < Limits[channel][0] || pose[channel] > Limits[channel][1])
                throw new InvalidDataException(channel == 0
                    ? "Text is wider than the calibrated strip. Reduce the letter height or draw it in sections."
                    : $"The text needs a {ArmWindow.JointNames[channel].ToLowerInvariant()} pose outside the crayon calibration.");
        }
        if (transitBase.HasValue) pose[0] = transitBase.Value;
        return pose.Select(pulse => (int)pulse).ToArray();
    }
}
