using OpenCvSharp;

namespace ScanAligner.Core;

internal static class SubjectRenderer
{
    private static Scalar EstimateBackground(Mat original, bool preview)
    {
        // Четыре маленьких угловых участка. Медиана их средних — оценка фона.
        int side = Math.Max(1, Math.Min(32, Math.Min(original.Cols, original.Rows) / 20));
        var means = new List<Scalar>();
        foreach (int y in new[] { 0, original.Rows - side })
        foreach (int x in new[] { 0, original.Cols - side })
        {
            using var patch = new Mat(original, new Rect(x, y, side, side));
            means.Add(Cv2.Mean(patch));
        }
        double scale = preview && original.ElemSize1() == 2 ? 1.0 / 257 : 1;
        double Median(Func<Scalar, double> channel)
        {
            var v = means.Select(channel).OrderBy(n => n).ToArray();
            return (v[1] + v[2]) * 0.5 * scale;
        }
        double max = preview || original.ElemSize1() == 1 ? 255 : 65535;
        double b = Median(p => p.Val0);
        return original.Channels() == 1 ? new Scalar(b, b, b, max)
            : new Scalar(b, Median(p => p.Val1), Median(p => p.Val2), max);
    }

    public static Mat Render(ImageDocument doc, ContourResult contour,
        GeometryPlan plan, ProcessingSettings settings, bool preview)
    {
        Mat source = preview ? doc.Preview : doc.Original;
        double scale = preview ? Math.Min(1.0,
            (double)ImageDocument.PreviewSide / Math.Max(plan.Width, plan.Height)) : 1;
        int w = Math.Max(1, (int)Math.Round(plan.Width * scale));
        int h = Math.Max(1, (int)Math.Round(plan.Height * scale));
        bool transparent = settings.Background == BackgroundMode.Transparent;
        long pixels = (long)w * h;
        long srcPixels = (long)source.Cols * source.Rows;
        // Грубая оценка: оригинал, preview, маски и временные цветные матрицы.
        long bpp = source.ElemSize();
        long outBpp = transparent ? 4 * source.ElemSize1() : bpp;
        long estimate = (long)doc.Width * doc.Height * doc.Original.ElemSize()
            + (long)doc.Preview.Rows * doc.Preview.Cols * doc.Preview.ElemSize()
            + srcPixels + pixels * (1 + bpp + 2 * outBpp);
        if (!preview && estimate > 3L * 1024 * 1024 * 1024)
            throw new InvalidOperationException("Слишком много памяти для экспорта. Уменьши исходный скан или область обрезки.");

        // Маска: внешний контур заполняем целиком, включая светлые детали внутри.
        using var mask = new Mat(source.Rows, source.Cols, MatType.CV_8UC1, new Scalar(0));
        var polygon = contour.MaskOutline.Select(p => new Point(
            Math.Clamp((int)Math.Round((p.X + 0.5) * source.Cols / doc.Width - 0.5), 0, source.Cols - 1),
            Math.Clamp((int)Math.Round((p.Y + 0.5) * source.Rows / doc.Height - 0.5), 0, source.Rows - 1))).ToArray();
        Cv2.FillPoly(mask, new[] { polygon }, new Scalar(255));
        using var matrix = plan.CreateMatrix(source.Cols, source.Rows, doc.Width, doc.Height, w, h);
        using var movedMask = new Mat();
        using var moved = new Mat();
        double max = source.ElemSize1() == 2 ? 65535 : 255;
        Scalar background = settings.Background == BackgroundMode.White
            ? new Scalar(max, max, max, max) : EstimateBackground(doc.Original, preview);
        var size = new Size(w, h);
        Cv2.WarpAffine(mask, movedMask, matrix, size, InterpolationFlags.Nearest,
            BorderTypes.Constant, new Scalar(0));
        Cv2.WarpAffine(source, moved, matrix, size, InterpolationFlags.Linear,
            BorderTypes.Constant, background);

        // Новый холст не поворачиваем и не переносим. Копируем только объект.
        using var bgra = new Mat();
        Mat foreground = moved;
        if (transparent && moved.Channels() != 4)
        {
            Cv2.CvtColor(moved, bgra, moved.Channels() == 1
                ? ColorConversionCodes.GRAY2BGRA : ColorConversionCodes.BGR2BGRA);
            foreground = bgra;
        }
        var result = new Mat(h, w, foreground.Type(), transparent ? new Scalar(0, 0, 0, 0) : background);
        try
        {
            foreground.CopyTo(result, movedMask);
            return result;
        }
        catch { result.Dispose(); throw; }
    }
}
