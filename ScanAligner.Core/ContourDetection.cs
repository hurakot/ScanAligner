using OpenCvSharp;

namespace ScanAligner.Core;

public sealed record ContourResult(Point2f[] Outline, Point2f[] Corners,
    Point2f Center, double Angle);

public interface IContourDetector
{
    ContourResult? Detect(ImageDocument document, ProcessingSettings settings);
}

public abstract class ThresholdDetector : IContourDetector
{
    protected abstract double GetThreshold(Mat gray, ProcessingSettings settings);

    public ContourResult? Detect(ImageDocument document, ProcessingSettings settings)
    {
        using var gray = new Mat();
        var preview = document.Preview;
        if (preview.Channels() == 1) preview.CopyTo(gray);
        else Cv2.CvtColor(preview, gray, preview.Channels() == 4
            ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        Cv2.GaussianBlur(gray, gray, new Size(5, 5), 0);
        using var mask = new Mat();
        Cv2.Threshold(gray, mask, GetThreshold(gray, settings), 255, ThresholdTypes.BinaryInv);
        int k = Math.Clamp((int)Math.Round(Math.Max(gray.Cols, gray.Rows)/150.0), 3, 15) | 1;
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(k, k));
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        Cv2.FindContours(mask, out Point[][] contours, out HierarchyIndex[] _, 
            RetrievalModes.External, ContourApproximationModes.ApproxSimple);

        Point[]? best = null;
        double bestArea = 0;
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
            if (area > bestArea) { best = contour; bestArea = area; }
        }
        if (best is null) return null;

        // Координаты центров пикселей: рабочая копия -> оригинал.
        double sx = (double)document.Width / preview.Cols;
        double sy = (double)document.Height / preview.Rows;
        var outline = best.Select(p => new Point2f(
            (float)((p.X + 0.5) * sx - 0.5),
            (float)((p.Y + 0.5) * sy - 0.5))).ToArray();
        var fullRect = Cv2.MinAreaRect(outline);
        var corners = fullRect.Points();
        var a = corners[0];
        var b = corners[1];
        double angle = Math.Atan2(b.Y - a.Y, b.X - a.X) * 180 / Math.PI;
        // Отклонение от ближайшей горизонтали/вертикали, а не абсолютная ориентация.
        while (angle >= 45) angle -= 90;
        while (angle < -45) angle += 90;
        return new ContourResult(outline, corners, fullRect.Center, angle);
    }
}

public sealed class AutomaticContourDetector : ThresholdDetector
{
    protected override double GetThreshold(Mat gray, ProcessingSettings settings)
    {
        var border = new List<byte>();
        int rows = gray.Rows;
        int cols = gray.Cols;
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
        return Math.Clamp(border[border.Count / 2] - 18, 1, 254);
    }
}

public sealed class ManualContourDetector : ThresholdDetector
{
    protected override double GetThreshold(Mat gray, ProcessingSettings settings) => settings.Threshold;
}