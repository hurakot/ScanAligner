using OpenCvSharp;

namespace ScanAligner.Core;

public sealed record ContourResult(Point2f[] Outline, Point2f[] Corners,
    Point2f Center, double Angle)
{
    internal Point2f[]? ExtractionOutline { get; init; }
    internal Point2f[] MaskOutline => ExtractionOutline ?? Outline;
}

public interface IContourDetector
{
    ContourResult? Detect(ImageDocument document, ProcessingSettings settings);
}

public abstract class ThresholdDetector : IContourDetector
{
    public double LastThreshold { get; protected set; }

    protected abstract Point[]? Select(Mat gray, Mat mask, Mat kernel, Mat distance,
        Point[][] paper, ProcessingSettings settings);

    private static Point[][] FindPaper(Mat preview, Mat distance)
    {
        // Sample the scanner bed. Estimate noise separately in each channel.
        using var bgr = new Mat();
        if (preview.Channels() == 4)
            Cv2.CvtColor(preview, bgr, ColorConversionCodes.BGRA2BGR);
        else preview.CopyTo(bgr);
        int rows = bgr.Rows, cols = bgr.Cols;
        var channels = Cv2.Split(bgr);
        using var foreground = Mat.Zeros(rows, cols, MatType.CV_8UC1).ToMat();
        try
        {
            foreach (var channel in channels)
            {
                var rim = new List<int>();
                int step = Math.Max(1, Math.Min(rows, cols) / 100);
                for (int x = 0; x < cols; x += step)
                {
                    rim.Add(channel.At<byte>(0,x));
                    rim.Add(channel.At<byte>(rows-1,x));
                }
                for (int y = 0; y < rows; y += step)
                {
                    rim.Add(channel.At<byte>(y,0));
                    rim.Add(channel.At<byte>(y,cols-1));
                }
                rim.Sort();
                int background = rim[rim.Count/2];
                var deviations = rim.Select(v => Math.Abs(v-background)).Order().ToArray();
                int tolerance = Math.Max(4, deviations[deviations.Length*95/100]+2);
                using var diff = new Mat();
                Cv2.Absdiff(channel, new Scalar(background), diff);
                using var normalized = new Mat();
                diff.ConvertTo(normalized, MatType.CV_8U, 32.0 / tolerance);
                Cv2.Max(distance, normalized, distance);
                Cv2.Threshold(diff, diff, tolerance, 255, ThresholdTypes.Binary);
                Cv2.BitwiseOr(foreground, diff, foreground);
            }
        }
        finally { foreach (var channel in channels) channel.Dispose(); }

        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3,3));
        Cv2.MorphologyEx(foreground, foreground, MorphTypes.Close, kernel);
        Cv2.FindContours(foreground, out Point[][] candidates, out _, RetrievalModes.External,
            ContourApproximationModes.ApproxSimple);
        double minimum = rows * (double)cols * 0.0095;
        return candidates.Where(p => p.Length >= 4 && Cv2.ContourArea(p) >= minimum)
            .OrderByDescending(p => Cv2.ContourArea(p)).ToArray();
    }

    protected static Point[] PaperOutline(Point[][] candidates, Point[] seed, Size size)
    {
        var seedRect = Cv2.MinAreaRect(seed);
        double seedArea = Cv2.ContourArea(seed);
        var candidate = candidates.Where(p => p.Length >= 4 && Cv2.ContourArea(p) >= seedArea * 0.95)
            .Where(p => Cv2.PointPolygonTest(p, seedRect.Center, false) >= 0)
            .FirstOrDefault();
        if (candidate != null)
        {
            var rect = Cv2.MinAreaRect(candidate);
            double area = rect.Size.Width * rect.Size.Height;
            // A rectangular silhouette supported by the colour boundary.
            if (area < size.Height * (double)size.Width * 0.98 && Cv2.ContourArea(candidate) >= 0.93*area &&
                seed.All(p => Cv2.PointPolygonTest(candidate, new Point2f(p.X,p.Y), true) >= -3))
                return ExpandedBox(rect, 1);
        }
        return seed;
    }

    private static Point[] ExpandedBox(RotatedRect rect, float padding)
    {
        rect.Size = new Size2f(rect.Size.Width + 2*padding, rect.Size.Height + 2*padding);
        return rect.Points().Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray();
    }

    public ContourResult? Detect(ImageDocument document, ProcessingSettings settings)
    {
        using var gray = new Mat();
        var preview = document.Preview;
        if (preview.Channels() == 1) preview.CopyTo(gray);
        else Cv2.CvtColor(preview, gray, preview.Channels() == 4
            ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        Cv2.GaussianBlur(gray, gray, new Size(5, 5), 0);
        using var mask = new Mat();
        int k = Math.Clamp((int)Math.Round(Math.Max(gray.Cols, gray.Rows) / 150.0), 3, 15) | 1;
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(k, k));
        using var distance = new Mat(gray.Size(), MatType.CV_8UC1, Scalar.All(0));
        var paper = FindPaper(preview, distance);
        var best = Select(gray, mask, kernel, distance, paper, settings);
        if (best is null) return null;

        // Координаты центров пикселей: рабочая копия -> оригинал.
        double sx = (double)document.Width / preview.Cols;
        double sy = (double)document.Height / preview.Rows;
        var outline = best.Select(p => new Point2f(
            (float)((p.X + 0.5) * sx - 0.5),
            (float)((p.Y + 0.5) * sy - 0.5))).ToArray();
        var fullRect = Cv2.MinAreaRect(outline);
        if (PaperEdges.Refine(document, outline, fullRect) is { } refined) return refined;
        var corners = fullRect.Points();
        var a = corners[0];
        var b = corners[1];
        double angle = Math.Atan2(b.Y - a.Y, b.X - a.X) * 180 / Math.PI;
        return new ContourResult(outline, corners, fullRect.Center, NormalizeAngle(angle));
    }

    // Deskew preserves the nearest quarter-turn for the separate OCR stage.
    internal static double NormalizeAngle(double angle)
    {
        while (angle >= 45) angle -= 90;
        while (angle < -45) angle += 90;
        return angle;
    }

    protected static IEnumerable<Point[]> Seeds(Mat gray, Mat mask, Mat kernel, int threshold)
    {
        Cv2.Threshold(gray, mask, threshold, 255, ThresholdTypes.BinaryInv);
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        Cv2.FindContours(mask, out Point[][] contours, out HierarchyIndex[] _,
            RetrievalModes.External, ContourApproximationModes.ApproxSimple);


        double total = (double)gray.Cols * gray.Rows;
        foreach (var contour in contours)
        {
            double area = Cv2.ContourArea(contour);
            if (contour.Length < 4 || area < total * 0.01 || area > total * 0.98) continue;
            var rect = Cv2.MinAreaRect(contour);
            double boxArea = (double)rect.Size.Width * rect.Size.Height;
            if (boxArea <= 0 || area / boxArea < 0.40) continue;
            var bounds = Cv2.BoundingRect(contour);
            if (bounds.X <= 1 && bounds.Y <= 1 &&
                bounds.Right >= gray.Cols - 1 && bounds.Bottom >= gray.Rows - 1) continue;
            yield return contour;
        }
    }
}

public sealed class AutomaticContourDetector : ThresholdDetector
{
    private static readonly int[] StartingThresholds = [215, 220, 225, 230, 235, 240];

    private sealed record Candidate(int Threshold, Point[] Outline, RotatedRect Box,
        RotatedRect Seed, double Edge, double Shape);

    protected override Point[]? Select(Mat gray, Mat mask, Mat kernel, Mat distance,
        Point[][] paper, ProcessingSettings settings)
    {
        var border = BorderSamples(gray);
        int background = border[border.Length / 2];
        int spread = Math.Max(3, background - border[border.Length / 10]);
        var trials = new SortedDictionary<int, List<Candidate>>();
        void TryThreshold(int value)
        {
            int threshold = Math.Clamp(value, 1, 254);
            if (trials.ContainsKey(threshold)) return;
            var candidates = new List<Candidate>();
            trials.Add(threshold, candidates);
            foreach (var seed in Seeds(gray, mask, kernel, threshold))
            {
                var outline = PaperOutline(paper, seed, gray.Size());
                var box = Cv2.MinAreaRect(outline);
                double shape = Cv2.ContourArea(outline) / (box.Size.Width * box.Size.Height);
                double edge = EdgeSupport(box, distance);
                // A closed colour silhouette enclosing the seed is independent evidence
                // for pale paper. Its fitted box can extend beyond the measured edge.
                if (!ReferenceEquals(outline, seed) && edge >= .12)
                    edge = .70 + .30 * edge;
                candidates.Add(new(threshold, outline, box, Cv2.MinAreaRect(seed), edge, Math.Min(1, shape)));
            }
        }

        foreach (int threshold in StartingThresholds) TryThreshold(threshold);
        TryThreshold(background - 18);
        var best = Rank(trials, out bool reliable);
        if (!reliable || best?.Threshold == trials.Keys.First() || best?.Threshold == trials.Keys.Last())
        {
            int pivot = best?.Threshold ?? background - 2 * spread;
            int direction = pivot == trials.Keys.First() ? -1 : 1;
            foreach (int value in new[] { pivot + 5 * direction, pivot + 10 * direction,
                background - spread, background - 3 * spread })
                TryThreshold(value);
            best = Rank(trials, out reliable);
        }
        LastThreshold = reliable ? best!.Threshold : double.NaN;
        if (!reliable || best is null) return null;
        // Recover pale notches along an otherwise rectangular paper edge.
        // The hull uses observed points and preserves rounded card corners.
        return best.Shape >= .75 && best.Edge >= .45
            ? Cv2.ConvexHull(best.Outline) : best.Outline;
    }

    // Measure the transition from paper to scanner bed along all four sides.
    // Distance measures colour deviation from the bed in units of local noise (32 = tolerance).
    private static double EdgeSupport(RotatedRect box, Mat distance)
    {
        var corners = box.Points();
        double sum = 0, weakest = 1;
        double offset = Math.Clamp(Math.Min(box.Size.Width, box.Size.Height) * .012, 2, 8);
        for (int side = 0; side < 4; side++)
        {
            var a = corners[side]; var b = corners[(side + 1) % 4];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double length = Math.Sqrt(dx * dx + dy * dy);
            double nx = -dy / length, ny = dx / length;
            if (nx * (box.Center.X - a.X) + ny * (box.Center.Y - a.Y) < 0)
                (nx, ny) = (-nx, -ny);
            double support = 0;
            for (int i = 0; i < 24; i++)
            {
                double t = (i + .5) / 24;
                double x = a.X + dx * t, y = a.Y + dy * t;
                int Sample(double shift)
                {
                    int col = (int)Math.Round(x + nx * shift), row = (int)Math.Round(y + ny * shift);
                    return col < 0 || row < 0 || col >= distance.Cols || row >= distance.Rows
                        ? -1 : distance.At<byte>(row, col);
                }
                int inside = Sample(offset), outside = Sample(-offset);
                if (inside >= 0 && outside >= 0)
                    support += Math.Clamp((inside - outside) / 36.0, 0, 1)
                        * Math.Clamp((90 - outside) / 58.0, 0, 1);
            }
            support /= 24;
            sum += support;
            weakest = Math.Min(weakest, support);
        }
        return .8 * sum / 4 + .2 * weakest;
    }

    // Match rotated corners regardless of which side OpenCV reports first.
    // The mismatch includes changes in position, dimensions and angle.
    private static double Similarity(RotatedRect a, RotatedRect b)
    {
        var x = a.Points(); var y = b.Points();
        double best = double.MaxValue;
        for (int shift = 0; shift < 4; shift++)
        {
            double error = 0;
            for (int i = 0; i < 4; i++)
            {
                var q = y[(i + shift) % 4];
                error += Math.Pow(x[i].X - q.X, 2) + Math.Pow(x[i].Y - q.Y, 2);
            }
            best = Math.Min(error, best);
        }
        double scale = Math.Max(2, .13 * Math.Min(a.Size.Width, a.Size.Height));
        return Math.Max(0, 1 - Math.Sqrt(best / 4) / scale);
    }

    private static Candidate? Rank(SortedDictionary<int, List<Candidate>> trials, out bool reliable)
    {
        var groups = trials.Values.ToArray();
        var scored = new List<(Candidate Item, double Score, double Balance)>();
        for (int i = 0; i < groups.Length; i++)
        foreach (var c in groups[i])
        {
            double Match(int index) => index < 0 || index >= groups.Length ? 0 :
                groups[index].Select(n => .5 * Similarity(c.Box, n.Box) +
                    .5 * Similarity(c.Seed, n.Seed)).DefaultIfEmpty().Max();
            double left = Match(i - 1), right = Match(i + 1);
            double stability = .75 * Math.Max(left, right) + .25 * Math.Min(left, right);
            scored.Add((c, .65 * c.Edge + .25 * stability + .10 * c.Shape,
                -Math.Abs(i - (groups.Length - 1) / 2.0)));
        }
        var ranked = scored.OrderByDescending(x => x.Score).ThenByDescending(x => x.Balance).ToArray();
        reliable = false;
        if (ranked.Length == 0) return null;
        var top = ranked[0];
        reliable = top.Item.Edge >= .2 && top.Score >= .50 &&
            !ranked.Skip(1).Any(r => top.Score - r.Score < .035 && Similarity(top.Item.Box, r.Item.Box) < .25);
        return top.Item;
    }

    private static byte[] BorderSamples(Mat gray)
    {
        var border = new List<byte>();
        int rows = gray.Rows, cols = gray.Cols;
        int step = Math.Max(1, Math.Min(rows, cols) / 100);
        for (int x = 0; x < cols; x += step)
        {
            border.Add(gray.At<byte>(0, x));
            border.Add(gray.At<byte>(rows - 1, x));
        }
        for (int y = 0; y < rows; y += step)
        {
            border.Add(gray.At<byte>(y, 0));
            border.Add(gray.At<byte>(y, cols - 1));
        }
        border.Sort();
        return border.ToArray();
    }
}

public sealed class ManualContourDetector : ThresholdDetector
{
    protected override Point[]? Select(Mat gray, Mat mask, Mat kernel, Mat distance,
        Point[][] paper, ProcessingSettings settings)
    {
        LastThreshold = settings.Threshold;
        var seed = Seeds(gray, mask, kernel, settings.Threshold).MaxBy(p => Cv2.ContourArea(p));
        return seed is null ? null : PaperOutline(paper, seed, gray.Size());
    }
}
