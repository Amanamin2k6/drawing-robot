namespace ServoCalibration;

internal sealed class PaperFrame
{
    private readonly ToolPoint origin;
    private readonly ToolPoint right;
    private readonly ToolPoint down;
    internal double Width { get; }
    internal double Height { get; }
    internal double ContactHeight => origin.Z;
    internal double LiftedHeight { get; }

    private PaperFrame(ToolPoint origin, ToolPoint right, ToolPoint down, double width, double height, double lift)
    {
        this.origin = origin;
        this.right = right;
        this.down = down;
        Width = width;
        Height = height;
        LiftedHeight = origin.Z + lift;
    }

    internal static PaperFrame? Create(ToolPoint origin, ToolPoint xMark, ToolPoint yMark, double lift, out string reason)
    {
        if (new[] { origin, xMark, yMark }.Any(point => !double.IsFinite(point.X) || !double.IsFinite(point.Y) ||
            !double.IsFinite(point.Z) || point.Z < 0) || !double.IsFinite(lift) || lift is < 0.5 or > 10)
        {
            reason = "Use valid pen contacts and a lift of 0.5–10 mm.";
            return null;
        }
        if (Math.Abs(xMark.Z - origin.Z) > 0.75 || Math.Abs(yMark.Z - origin.Z) > 0.75)
        {
            reason = "The three contacts need to be at the same paper height.";
            return null;
        }
        double x = xMark.X - origin.X, y = xMark.Y - origin.Y;
        double width = Math.Sqrt(x * x + y * y);
        if (width < 1)
        {
            reason = "The X mark needs to be at least 1 mm to the right of the origin.";
            return null;
        }
        var right = new ToolPoint(x / width, y / width, 0);
        double yx = yMark.X - origin.X, yy = yMark.Y - origin.Y;
        double along = right.X * yx + right.Y * yy;
        double across = right.X * yy - right.Y * yx;
        double height = Math.Abs(across);
        if (height < 1 || Math.Abs(along) > Math.Max(0.5, height * 0.15))
        {
            reason = "The Y mark needs to be below the origin at a right angle to the X mark.";
            return null;
        }
        int sign = Math.Sign(across);
        var down = new ToolPoint(-right.Y * sign, right.X * sign, 0);
        reason = "";
        return new PaperFrame(origin, right, down, width, height, lift);
    }

    internal ToolPoint At(double x, double y, double z) => new(origin.X + right.X * x + down.X * y,
        origin.Y + right.Y * x + down.Y * y, z);
}
