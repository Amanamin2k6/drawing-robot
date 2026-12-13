namespace ServoCalibration;

internal sealed record AngleSample(double CenterDegrees, int ReferencePulse, double ReferenceDegrees, int? FirstPulse = null)
{
    internal int AnchorPulse => FirstPulse ?? Travel.DefaultHome;
    private double DegreesPerPulse => (ReferenceDegrees - CenterDegrees) / (ReferencePulse - AnchorPulse);
    internal double Angle(int pulse) => (CenterDegrees + (pulse - AnchorPulse) * DegreesPerPulse) * Math.PI / 180;
    internal double Pulse(double radians) => AnchorPulse + (radians * 180 / Math.PI - CenterDegrees) / DegreesPerPulse;

    internal bool IsValidFor(int channel) => AnchorPulse >= Travel.MinimumPulse && AnchorPulse <= Travel.MaximumPulseFor(channel) &&
        ReferencePulse >= Travel.MinimumPulse && ReferencePulse <= Travel.MaximumPulseFor(channel) &&
        ReferencePulse != AnchorPulse &&
        double.IsFinite(CenterDegrees) && double.IsFinite(ReferenceDegrees) && CenterDegrees != ReferenceDegrees;
}

internal sealed record CartesianProfile(
    double ShoulderHeight, double UpperLength, double ForearmLength,
    double ToolForward, double ToolDrop, AngleSample?[] Joints)
{
    internal bool HasBaseCalibration => Joints[0] != null;
    internal bool WristOnly => Joints.Length == CartesianModel.WristPivotJointCount;

    internal bool IsValid => ShoulderHeight > 0 && UpperLength > 0 && ForearmLength > 0 &&
        double.IsFinite(ShoulderHeight) && double.IsFinite(UpperLength) && double.IsFinite(ForearmLength) &&
        double.IsFinite(ToolForward) && double.IsFinite(ToolDrop) &&
        Joints is { Length: CartesianModel.WristPivotJointCount or CartesianModel.JointCount } &&
        (!WristOnly || ToolForward == 0 && ToolDrop == 0) &&
        Enumerable.Range(1, Joints.Length - 1).All(channel => Joints[channel]?.IsValidFor(channel) == true) &&
        (HasBaseCalibration ? Joints[0]!.IsValidFor(0) : WristOnly);
}

internal readonly record struct ToolPoint(double X, double Y, double Z)
{
    internal ToolPoint Advance(ToolPoint direction, double distance) =>
        new(X + direction.X * distance, Y + direction.Y * distance, Z + direction.Z * distance);
}

internal sealed record TraceFrame(int[] Pulses, string Status);

internal sealed class CartesianModel
{
    internal const int WristPivotJointCount = 3;
    internal const int JointCount = 4;
    internal const int MaxPulseStep = 5;
    private readonly CartesianProfile profile;
    private readonly Travel[] limits;
    private readonly double[] homeAngles;
    private readonly double toolPitch;
    private readonly int elbowDirection;
    internal ToolPoint Home { get; }
    internal int[] HomePulses { get; }
    internal bool HasBaseCalibration => profile.HasBaseCalibration;
    internal bool WristOnly => profile.WristOnly;
    internal bool CanDrawOnPaper => !WristOnly && (profile.ToolForward != 0 || profile.ToolDrop != 0);

    private CartesianModel(CartesianProfile profile, Travel[] limits)
    {
        this.profile = profile;
        this.limits = limits;
        HomePulses = limits.Select(limit => limit.StartPulse).ToArray();
        homeAngles = profile.Joints.Select((joint, channel) => joint?.Angle(HomePulses[channel]) ?? 0).ToArray();
        toolPitch = homeAngles.Length == JointCount ? homeAngles[1] + homeAngles[2] + homeAngles[3] : 0;
        elbowDirection = Math.Sign(Math.IEEERemainder(homeAngles[2], Math.Tau));
        Home = Position(HomePulses);
    }

    internal static CartesianModel? Create(
        CartesianProfile? profile, IReadOnlyDictionary<int, Travel> saved, out string reason)
    {
        if (profile == null || !profile.IsValid)
        {
            reason = "Enter your measurements and joint angles in Setup.";
            return null;
        }

        var limits = new Travel[JointCount];
        for (int channel = 0; channel < limits.Length; channel++)
        {
            var sample = channel < profile.Joints.Length ? profile.Joints[channel] : null;
            if (sample == null)
            {
                limits[channel] = saved.GetValueOrDefault(channel) ?? new Travel(null, null);
                continue;
            }
            if (!saved.TryGetValue(channel, out var limit) || !limit.IsValidFor(channel) || limit.Lower == null || limit.Upper == null)
            {
                reason = $"Save both travel limits for CH {channel} ({ArmWindow.JointNames[channel]}) in Servo calibration.";
                return null;
            }
            if (sample.ReferencePulse < limit.Lower || sample.ReferencePulse > limit.Upper ||
                sample.AnchorPulse < limit.Lower || sample.AnchorPulse > limit.Upper)
            {
                reason = $"A measured pulse for CH {channel} is outside its saved limits.";
                return null;
            }
            if (profile.WristOnly)
            {
                int lower = Math.Min(sample.AnchorPulse, sample.ReferencePulse);
                int upper = Math.Max(sample.AnchorPulse, sample.ReferencePulse);
                if (limit.StartPulse < lower || limit.StartPulse > upper)
                {
                    reason = $"Measure CH {channel} on both sides of home or use home as one reading.";
                    return null;
                }
                limit = limit with { Lower = lower, Upper = upper };
            }
            limits[channel] = limit;
        }

        var model = new CartesianModel(profile, limits);
        if (!model.TrySolve(model.Home, out var home, out _) || !home.SequenceEqual(model.HomePulses))
        {
            reason = "The home pose is unsuitable. Check the angle signs, bend the elbow, and keep the tip above the work surface.";
            return null;
        }
        reason = "Setup complete. Verify that the arm is clear at the saved home pose.";
        return model;
    }

    internal ToolPoint Position(IReadOnlyList<int> pulses)
    {
        double yaw = profile.Joints[0]?.Angle(pulses[0]) ?? 0;
        double shoulder = profile.Joints[1]!.Angle(pulses[1]);
        double forearm = shoulder + profile.Joints[2]!.Angle(pulses[2]);
        double pitch = profile.WristOnly ? 0 : forearm + profile.Joints[3]!.Angle(pulses[3]);
        double radius = profile.UpperLength * Math.Cos(shoulder) + profile.ForearmLength * Math.Cos(forearm) +
            profile.ToolForward * Math.Cos(pitch) + profile.ToolDrop * Math.Sin(pitch);
        double height = profile.ShoulderHeight + profile.UpperLength * Math.Sin(shoulder) +
            profile.ForearmLength * Math.Sin(forearm) + profile.ToolForward * Math.Sin(pitch) -
            profile.ToolDrop * Math.Cos(pitch);
        return new ToolPoint(radius * Math.Cos(yaw), radius * Math.Sin(yaw), height);
    }

    internal bool TrySolve(ToolPoint point, out int[] pulses, out string reason)
    {
        pulses = new int[JointCount];
        if (point.Z < 0)
        {
            reason = "Work surface reached.";
            return false;
        }
        if (!HasBaseCalibration && Math.Abs(point.Y) > 1e-6)
        {
            reason = "Measure the base angle in Setup to move sideways.";
            return false;
        }

        double radius = Math.Sqrt(point.X * point.X + point.Y * point.Y);
        double wristX = radius - profile.ToolForward * Math.Cos(toolPitch) - profile.ToolDrop * Math.Sin(toolPitch);
        double wristZ = point.Z - profile.ShoulderHeight - profile.ToolForward * Math.Sin(toolPitch) +
            profile.ToolDrop * Math.Cos(toolPitch);
        double upper = profile.UpperLength;
        double forearm = profile.ForearmLength;
        double cosine = (wristX * wristX + wristZ * wristZ - upper * upper - forearm * forearm) / (2 * upper * forearm);
        if (radius < 1 || !double.IsFinite(cosine) || Math.Abs(cosine) >= 0.995 || elbowDirection == 0)
        {
            reason = "End of reachable travel. Jog back toward the arm’s center.";
            return false;
        }

        double elbow = elbowDirection * Math.Acos(cosine);
        double shoulder = Math.Atan2(wristZ, wristX) - Math.Atan2(forearm * Math.Sin(elbow), upper + forearm * Math.Cos(elbow));
        double[] angles = [Math.Atan2(point.Y, point.X), shoulder, elbow, toolPitch - shoulder - elbow];
        pulses[0] = HomePulses[0];
        pulses[3] = HomePulses[3];
        for (int channel = 0; channel < profile.Joints.Length; channel++)
        {
            var sample = profile.Joints[channel];
            if (sample == null) continue;
            double angle = homeAngles[channel] + Math.IEEERemainder(angles[channel] - homeAngles[channel], Math.Tau);
            double pulse = sample.Pulse(angle);
            if (!double.IsFinite(pulse) || pulse < limits[channel].Lower!.Value - 1e-6 ||
                pulse > limits[channel].Upper!.Value + 1e-6)
            {
                reason = $"{ArmWindow.JointNames[channel]} reached its saved travel limit.";
                return false;
            }
            pulses[channel] = (int)Math.Round(pulse);
        }
        reason = "";
        return true;
    }

    internal bool TryPlanL(IReadOnlyList<int> start, double side, out Queue<TraceFrame> frames, out string reason)
    {
        frames = new();
        if (side is < 0.5 or > 20 || !double.IsFinite(side))
        {
            reason = "Set the L side length between 0.5 and 20 mm.";
            return false;
        }
        if (Position(start).Z < 5)
        {
            reason = "Raise the wrist or pen before running the L above the work surface.";
            return false;
        }

        int[] previous = start.Take(JointCount).ToArray();
        if (WristOnly) return TryPlanWristL(previous, side, frames, out reason);

        var origin = Position(previous);
        return TryAppendLine(origin, new(1, 0, 0), side, ref previous, frames, out reason) &&
            TryAppendLine(origin.Advance(new(1, 0, 0), side), new(0, 1, 0), side, ref previous, frames, out reason);
    }

    internal bool TryPlanSketch(IReadOnlyList<int> start, IReadOnlyList<PointF[]> strokes, double size,
        out Queue<TraceFrame> frames, out string reason)
    {
        frames = new();
        if (!HasBaseCalibration)
        {
            reason = "Finish the base calibration before tracing a drawing.";
            return false;
        }
        var origin = Position(start);
        if (origin.Z < 5)
        {
            reason = "Raise the tool before tracing the drawing in the air.";
            return false;
        }
        if (!TryGetSketchBounds(strokes, size, out var bounds, out double scale, out reason)) return false;
        double centerX = bounds.X + bounds.Width / 2.0, centerY = bounds.Y + bounds.Height / 2.0;
        var previousPoint = origin;
        int[] previous = start.Take(JointCount).ToArray();
        foreach (var stroke in strokes)
        {
            for (int index = 0; index < stroke.Length; index++)
            {
                var point = new ToolPoint(origin.X + (centerY - stroke[index].Y) * scale,
                    origin.Y + (centerX - stroke[index].X) * scale, origin.Z);
                if (!TryAppendMove(previousPoint, point, ref previous, frames, out reason,
                    index == 0 ? "Moving to the next stroke above the surface." : "Tracing the sketch above the surface."))
                    return false;
                previousPoint = point;
            }
        }
        reason = frames.Any(frame => !frame.Pulses.SequenceEqual(start.Take(JointCount)))
            ? "" : "The sketch is too small for the controller to resolve.";
        return reason.Length == 0;
    }

    internal bool TryPlanPaperSketch(IReadOnlyList<int> start, IReadOnlyList<PointF[]> strokes, double size,
        PaperFrame paper, bool ink, out Queue<TraceFrame> frames, out string reason)
    {
        frames = new();
        if (!CanDrawOnPaper)
        {
            reason = "Mount and calibrate the pen in Setup before using the paper.";
            return false;
        }
        if (!TryGetSketchBounds(strokes, size, out var bounds, out double scale, out reason)) return false;
        double marginX = (paper.Width - bounds.Width * scale) / 2;
        double marginY = (paper.Height - bounds.Height * scale) / 2;
        if (marginX < -1e-6 || marginY < -1e-6)
        {
            reason = "The drawing is larger than the marked paper area. Reduce the longest side.";
            return false;
        }

        ToolPoint Map(PointF point, double height) => paper.At(marginX + (point.X - (double)bounds.X) * scale,
            marginY + (point.Y - (double)bounds.Y) * scale, height);
        var current = Position(start);
        if (current.Z < paper.ContactHeight - 0.75)
        {
            reason = "Jog the pen above the paper before starting the sketch.";
            return false;
        }
        int[] previous = start.Take(JointCount).ToArray();
        bool traced = false;
        double drawingHeight = ink ? paper.ContactHeight : paper.LiftedHeight;
        foreach (var stroke in strokes.Where(stroke => stroke.Length > 1))
        {
            double travelHeight = Math.Max(current.Z, paper.LiftedHeight);
            var raised = current with { Z = travelHeight };
            var aboveStart = Map(stroke[0], travelHeight);
            var first = Map(stroke[0], drawingHeight);
            if (!TryAppendMove(current, raised, ref previous, frames, out reason, "Lifting the pen for travel.") ||
                !TryAppendMove(raised, aboveStart, ref previous, frames, out reason, "Moving to the next stroke above the paper.") ||
                !TryAppendMove(aboveStart, first, ref previous, frames, out reason,
                    ink ? "Lowering the pen onto the paper." : "Moving to the air trace height."))
                return false;
            current = first;
            for (int index = 1; index < stroke.Length; index++)
            {
                var point = Map(stroke[index], drawingHeight);
                int[] before = previous;
                if (!TryAppendMove(current, point, ref previous, frames, out reason,
                    ink ? "Drawing a stroke on the paper." : "Tracing a stroke above the paper."))
                    return false;
                traced |= !before.SequenceEqual(previous);
                current = point;
            }
            var lifted = current with { Z = paper.LiftedHeight };
            if (!TryAppendMove(current, lifted, ref previous, frames, out reason, "Lifting the pen after the stroke."))
                return false;
            current = lifted;
        }
        reason = traced ? "" : "The sketch is too small for the controller to resolve.";
        return traced;
    }

    private static bool TryGetSketchBounds(IReadOnlyList<PointF[]> strokes, double size,
        out RectangleF bounds, out double scale, out string reason)
    {
        bounds = RectangleF.Empty;
        scale = 0;
        var points = strokes.Where(stroke => stroke.Length > 1).SelectMany(stroke => stroke).ToArray();
        if (points.Length < 2 || points.Any(point => !float.IsFinite(point.X) || !float.IsFinite(point.Y)) ||
            !double.IsFinite(size) || size is < 0.5 or > 100)
        {
            reason = "Draw a stroke and set its size between 0.5 and 100 mm.";
            return false;
        }
        bounds = RectangleF.FromLTRB(points.Min(point => point.X), points.Min(point => point.Y),
            points.Max(point => point.X), points.Max(point => point.Y));
        double extent = Math.Max(bounds.Width, bounds.Height);
        if (extent <= 0 || !double.IsFinite(extent))
        {
            reason = "Draw a stroke with more than one point.";
            return false;
        }
        scale = size / extent;
        reason = "";
        return true;
    }

    private bool TryAppendMove(ToolPoint from, ToolPoint to, ref int[] previous, Queue<TraceFrame> frames,
        out string reason, string status)
    {
        double x = to.X - from.X, y = to.Y - from.Y, z = to.Z - from.Z;
        double length = Math.Sqrt(x * x + y * y + z * z);
        reason = "";
        if (length <= 1e-6) return true;
        if (!double.IsFinite(length) || Math.Ceiling(length / 0.1) > 10000 - frames.Count)
        {
            reason = "This sketch is too long for one run. Use a smaller size or split it into shorter sketches.";
            return false;
        }
        return TryAppendLine(from, new(x / length, y / length, z / length), length, ref previous, frames,
            out reason, false, status);
    }

    private bool TryPlanWristL(int[] start, double side, Queue<TraceFrame> frames, out string reason)
    {
        var baseTravel = limits[0];
        if (baseTravel.Lower is not int lowBase || baseTravel.Upper is not int highBase)
        {
            reason = "Save the tested lower and upper base limits before running the floor preview.";
            return false;
        }
        int baseHome = HomePulses[0];
        int shoulderStart = (limits[1].Lower!.Value + limits[1].Upper!.Value) / 2;
        int[] ready = [baseHome, shoulderStart, limits[2].Upper!.Value, HomePulses[3]];
        int[] alternate = [baseHome, shoulderStart, limits[2].Lower!.Value, HomePulses[3]];
        static double ReachSquared(ToolPoint point) => point.X * point.X + point.Y * point.Y;
        if (ReachSquared(Position(alternate)) > ReachSquared(Position(ready))) ready = alternate;

        if (!TryAppendBlend(start, ready, MaxPulseStep, "Moving above the floor to the starting pose.", frames, out reason))
            return false;
        for (int i = 0; i < 8; i++) frames.Enqueue(new TraceFrame(ready, "Starting the floor trace."));
        var origin = Position(ready);
        var previous = ready;
        double reach = Math.Sqrt(ReachSquared(origin));
        if (reach < 1)
        {
            reason = "The floor trace needs a starting pose farther from the base.";
            return false;
        }
        var inward = new ToolPoint(-origin.X / reach, -origin.Y / reach, 0);
        if (!TryAppendLine(origin, inward, side, ref previous, frames, out reason)) return false;

        for (int i = 0; i < 8; i++) frames.Enqueue(new TraceFrame(previous, "At the corner. Holding the wrist height."));
        if (HasBaseCalibration)
        {
            var sideways = new ToolPoint(inward.Y, -inward.X, 0);
            return TryAppendLine(origin.Advance(inward, side), sideways, side, ref previous, frames, out reason);
        }
        int[] end = (int[])previous.Clone();
        end[0] = highBase - baseHome >= baseHome - lowBase
            ? Math.Min(highBase, baseHome + 25)
            : Math.Max(lowBase, baseHome - 25);
        return TryAppendBlend(previous, end, 1, "Turning the base at the same wrist height.", frames, out reason);
    }

    private bool TryAppendLine(ToolPoint origin, ToolPoint direction, double side, ref int[] previous,
        Queue<TraceFrame> frames, out string reason, bool requireMotion = true,
        string status = "Tracing a straight leg at constant height.")
    {
        int subdivisions = (int)Math.Ceiling(side / 0.1);
        int[] legStart = previous;
        for (int step = 1; step <= subdivisions; step++)
        {
            if (!TrySolve(origin.Advance(direction, side * step / subdivisions), out var pulses, out reason)) return false;
            if (pulses.Zip(previous).Any(pair => Math.Abs(pair.First - pair.Second) > MaxPulseStep))
            {
                reason = "The path requires too large a joint step. Reduce the trace size and retry.";
                return false;
            }
            frames.Enqueue(new TraceFrame(pulses, status));
            previous = pulses;
        }
        reason = requireMotion && legStart.SequenceEqual(previous) ? "This leg is shorter than the controller can resolve." : "";
        return reason.Length == 0;
    }

    private bool TryAppendBlend(int[] start, int[] end, int pulseStep, string status, Queue<TraceFrame> frames, out string reason)
    {
        int steps = (start.Zip(end).Max(pair => Math.Abs(pair.Second - pair.First)) + pulseStep - 1) / pulseStep;
        for (int step = 1; step <= steps; step++)
        {
            var pulses = start.Zip(end, (from, to) => from + (int)Math.Round((to - from) * (double)step / steps)).ToArray();
            if (Position(pulses).Z < 5)
            {
                reason = "The move to the floor trace needs more clearance.";
                return false;
            }
            frames.Enqueue(new TraceFrame(pulses, status));
        }
        reason = "";
        return true;
    }

    internal bool TryAdvance(ToolPoint start, ToolPoint direction, double distance, IReadOnlyList<int> current,
        out ToolPoint next, out int[] pulses, out string reason)
    {
        // Shorten the requested movement close to a limit or when the joint slews would be too large.
        reason = "";
        for (int attempt = 0; attempt < 8; attempt++, distance *= 0.5)
        {
            next = start.Advance(direction, distance);
            if (!TrySolve(next, out pulses, out string problem))
            {
                reason = problem;
                continue;
            }
            if (!HasBaseCalibration) pulses[0] = current[0];
            bool smallEnough = true;
            for (int channel = 0; channel < JointCount; channel++)
                smallEnough &= Math.Abs(current[channel] - pulses[channel]) <= MaxPulseStep;
            if (smallEnough)
            {
                reason = "";
                return true;
            }
        }
        next = start;
        pulses = [];
        if (reason.Length == 0) reason = "The requested direction reaches a joint’s step limit here.";
        return false;
    }
}
