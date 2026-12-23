using OpenCvSharp;

namespace ScanAligner.Core;

internal static class PaperEdges
{
    private readonly record struct Line(double X, double Y, double Distance, double Guard);
    private readonly record struct Sample(double Along, double Offset);

    internal static ContourResult? Refine(ImageDocument document, Point2f[] outline, RotatedRect box)
    {
        double area = box.Size.Width * (double)box.Size.Height;
        if (area <= 0 || Cv2.ContourArea(outline) < .94 * area) return null;
        var corners = box.Points();
        double scale = Math.Max((double)document.Width / document.Preview.Width,
            (double)document.Height / document.Preview.Height);
        // Preserve silhouettes whose corners already differ from a rectangle.
        if (corners.Any(p => Cv2.PointPolygonTest(outline, p, true) < -5 * scale)) return null;
        double radius = Math.Min(25 * scale, Math.Min(box.Size.Width, box.Size.Height) * .045);
        double step = Math.Max(1, scale / 3);
        int reach = (int)(radius / step);
        if (reach < 7) return null;

        var lines = new Line[4];
        for (int side = 0; side < 4; side++)
        {
            if (TraceSide(document.Original, corners[side], corners[(side + 1) % 4],
                    box.Center, reach, step, scale) is not { } line) return null;
            lines[side] = line;
        }

        for (int i = 0; i < 4; i++)
        {
            var a = lines[i];
            var b = lines[(i + 1) % 4];
            if (Math.Abs(a.X * b.X + a.Y * b.Y) > .025) return null;
        }
        var physical = Intersections(lines, guarded: false);
        if (!Cv2.IsContourConvex(physical) || Cv2.ContourArea(physical) / area is < .87 or > 1.13 ||
            physical.Any(p => p.X < -.5 || p.Y < -.5 || p.X > document.Width - .5 || p.Y > document.Height - .5))
            return null;

        // Averaging the two longer, independently fitted sides avoids letting a single
        // corner dictate the deskew angle. The displayed polygon retains all four lines.
        int longSide = DistanceSquared(corners[0], corners[1]) >= DistanceSquared(corners[1], corners[2]) ? 0 : 1;
        var first = lines[longSide];
        var opposite = lines[(longSide + 2) % 4];
        double degrees = Math.Atan2(first.X - opposite.X, opposite.Y - first.Y) * 180 / Math.PI;
        var center = IntersectDiagonals(physical);
        return new ContourResult(physical, Cv2.MinAreaRect(physical).Points(), center, ThresholdDetector.NormalizeAngle(degrees))
        {
            ExtractionOutline = Intersections(lines, guarded: true)
        };
    }

    private static double DistanceSquared(Point2f a, Point2f b) =>
        (a.X - b.X) * (double)(a.X - b.X) + (a.Y - b.Y) * (double)(a.Y - b.Y);

    private static Point2f IntersectDiagonals(Point2f[] p)
    {
        double ax = p[2].X - p[0].X, ay = p[2].Y - p[0].Y;
        double bx = p[3].X - p[1].X, by = p[3].Y - p[1].Y;
        double t = ((p[1].X - p[0].X) * by - (p[1].Y - p[0].Y) * bx) / (ax * by - ay * bx);
        return new Point2f((float)(p[0].X + t * ax), (float)(p[0].Y + t * ay));
    }

    private static Point2f[] Intersections(Line[] lines, bool guarded)
    {
        var corners = new Point2f[4];
        for (int i = 0; i < 4; i++)
        {
            var a = lines[(i + 3) % 4];
            var b = lines[i];
            double da = a.Distance - (guarded ? a.Guard : 0);
            double db = b.Distance - (guarded ? b.Guard : 0);
            double cross = a.X * b.Y - a.Y * b.X;
            corners[i] = new Point2f((float)((da * b.Y - a.Y * db) / cross),
                (float)((a.X * db - da * b.X) / cross));
        }
        return corners;
    }

    private static Line? TraceSide(Mat source, Point2f a, Point2f b, Point2f center,
        int reach, double step, double scale)
    {
        double length = Math.Sqrt(DistanceSquared(a, b));
        double ux = (b.X - a.X) / length, uy = (b.Y - a.Y) / length;
        double nx = -uy, ny = ux;
        if (nx * (center.X - a.X) + ny * (center.Y - a.Y) < 0) (nx, ny) = (-nx, -ny);
        int rows = source.Rows, cols = source.Cols, channels = source.Channels();
        bool deep = source.ElemSize1() == 2;
        const int count = 32;
        var samples = new List<Sample>(count);
        var profile = new Vec3d[2 * reach + 1];
        for (int i = 0; i < count; i++)
        {
            // Avoid the corners, which can be round or damaged.
            double along = length * (.10 + .80 * (i + .5) / count);
            double x = a.X + ux * along, y = a.Y + uy * along;
            if (Math.Min(x - Math.Abs(nx) * reach * step, y - Math.Abs(ny) * reach * step) < 1 ||
                x + Math.Abs(nx) * reach * step >= cols - 1 || y + Math.Abs(ny) * reach * step >= rows - 1)
                continue;
            for (int j = -reach; j <= reach; j++)
                profile[j + reach] = Pixel(source, (int)Math.Round(y + ny * j * step),
                    (int)Math.Round(x + nx * j * step), channels, deep);

            Vec3d bed = Mean(profile, 0, 5);
            double best = 0;
            int peak = 0;
            for (int j = 5; j < profile.Length - 5; j++)
            {
                var outside = Mean(profile, j - 4, 4);
                var inside = Mean(profile, j + 1, 4);
                double contrast = ColorDifference(outside, inside);
                double bedError = ColorDifference(outside, bed);
                double score = contrast / (1 + bedError * .13);
                if (contrast >= 4 && bedError < 12 && score > best)
                {
                    best = score;
                    peak = j;
                }
            }
            if (best < 3.5) continue;
            // The broad response can begin in the shadow. Refine it locally with
            // a narrower gradient to place the line closer to the paper edge.
            int start = Math.Max(2, peak - 2), end = Math.Min(profile.Length - 3, peak + 7);
            int edge = Enumerable.Range(start, end - start + 1).MaxBy(j =>
                ColorDifference(Mean(profile, j - 2, 2), Mean(profile, j + 1, 2)));
            samples.Add(new Sample(along, (edge - reach) * step));
        }

        double tolerance = Math.Max(2.5, 1.15 * scale);
        var inliers = new List<Sample>();
        // Deterministic consensus: printed details or local defects must not set a side.
        foreach (var left in samples.Where(s => s.Along < length * .40))
        foreach (var right in samples.Where(s => s.Along > length * .60))
        {
            double slope = (right.Offset - left.Offset) / (right.Along - left.Along);
            if (Math.Abs(slope) > .035) continue;
            var close = samples.Where(s => Math.Abs(s.Offset - left.Offset -
                slope * (s.Along - left.Along)) <= tolerance).ToList();
            if (close.Count > inliers.Count) inliers = close;
        }
        if (inliers.Count < 21 || inliers.Count(s => s.Along < length * .5) < 8 ||
            inliers.Count(s => s.Along >= length * .5) < 8) return null;

        double meanAlong = inliers.Average(s => s.Along), meanOffset = inliers.Average(s => s.Offset);
        double fit = inliers.Sum(s => (s.Along - meanAlong) * (s.Offset - meanOffset)) /
            inliers.Sum(s => Math.Pow(s.Along - meanAlong, 2));
        double offset = meanOffset - fit * meanAlong;
        double norm = Math.Sqrt(1 + fit * fit);
        var residuals = inliers.Select(s => offset + fit * s.Along - s.Offset).Order().ToArray();
        double guard = Math.Max(1.5, residuals[residuals.Length * 9 / 10] + step);
        return new Line((nx - fit * ux) / norm, (ny - fit * uy) / norm,
            ((nx - fit * ux) * a.X + (ny - fit * uy) * a.Y + offset) / norm, guard);
    }

    private static Vec3d Pixel(Mat source, int y, int x, int channels, bool deep)
    {
        if (!deep)
        {
            if (channels == 1) { var v = source.At<byte>(y, x); return new Vec3d(v, v, v); }
            if (channels == 3) { var v = source.At<Vec3b>(y, x); return new Vec3d(v.Item0, v.Item1, v.Item2); }
            var rgba = source.At<Vec4b>(y, x);
            return new Vec3d(rgba.Item0, rgba.Item1, rgba.Item2);
        }
        if (channels == 1) { var v = source.At<ushort>(y, x) / 257.0; return new Vec3d(v, v, v); }
        if (channels == 3) { var v = source.At<Vec3w>(y, x); return new Vec3d(v.Item0 / 257.0, v.Item1 / 257.0, v.Item2 / 257.0); }
        var deepRgba = source.At<Vec4w>(y, x);
        return new Vec3d(deepRgba.Item0 / 257.0, deepRgba.Item1 / 257.0, deepRgba.Item2 / 257.0);
    }

    private static Vec3d Mean(Vec3d[] profile, int start, int count)
    {
        double b = 0, g = 0, r = 0;
        for (int i = start; i < start + count; i++)
        {
            b += profile[i].Item0; g += profile[i].Item1; r += profile[i].Item2;
        }
        return new Vec3d(b / count, g / count, r / count);
    }

    private static double ColorDifference(Vec3d a, Vec3d b) =>
        Math.Max(Math.Abs(a.Item0 - b.Item0), Math.Max(Math.Abs(a.Item1 - b.Item1), Math.Abs(a.Item2 - b.Item2)));
}
