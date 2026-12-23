using OpenCvSharp;

namespace ScanAligner.Core;

// Геометрия именно того кадра, который отображается на экране.
public sealed record PreviewFrame(GeometryPlan Plan, ContourResult Contour)
{
    // x/y — координаты центра пикселя в полном выходном холсте.
    public bool Contains(double x, double y)
    {
        if (x < -0.5 || y < -0.5 || x >= Plan.Width - 0.5 || y >= Plan.Height - 0.5)
            return false;
        // Обратное преобразование: результат -> оригинал.
        double dx = x - Plan.Tx, dy = y - Plan.Ty;
        double sx = Plan.C * dx - Plan.S * dy;
        double sy = Plan.S * dx + Plan.C * dy;
        var p = Contour.Outline;
        bool inside = false;
        for (int i = 0, j = p.Length - 1; i < p.Length; j = i++)
        {
            if ((p[i].Y > sy) != (p[j].Y > sy) &&
                sx < (p[j].X - p[i].X) * (sy - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X)
                inside = !inside;
        }
        return inside;
    }
}

public sealed record PreviewResult(byte[] OriginalPng, byte[]? ResultPng, string Status,
    double Threshold, PreviewFrame? Frame = null);

public sealed class ScanProcessor
{
    // Кешируем только контур и порог, а не тяжёлые матрицы.
    // Один экземпляр ScanProcessor используется последовательно, не из двух потоков сразу.
    private ImageDocument? _cachedDoc;
    private DetectionMode _cachedMode;
    private int _cachedThreshold;
    private double _usedThreshold;
    private ContourResult? _cachedContour;

    public ContourResult? Analyze(ImageDocument doc, ProcessingSettings settings)
    {
        settings.Validate();
        int key = settings.Mode == DetectionMode.Manual ? settings.Threshold : 0;
        if (!ReferenceEquals(doc, _cachedDoc) || settings.Mode != _cachedMode || key != _cachedThreshold)
        {
            ThresholdDetector detector = settings.Mode == DetectionMode.Automatic
                ? new AutomaticContourDetector() : new ManualContourDetector();
            var contour = detector.Detect(doc, settings);
            _cachedContour = contour;
            _usedThreshold = detector.LastThreshold;
            _cachedDoc = doc;
            _cachedMode = settings.Mode;
            _cachedThreshold = key;
        }
        return _cachedContour;
    }

    public TextOrientationInput? PrepareTextOrientation(ImageDocument doc, ProcessingSettings settings)
    {
        var contour = Analyze(doc, settings);
        return contour is null ? null : new TextOrientationInput(doc, contour);
    }

    public PreviewResult Preview(ImageDocument doc, ProcessingSettings settings)
    {
        var contour = Analyze(doc, settings);
        using var overlay = new Mat();
        if (doc.Preview.Channels() == 1) Cv2.CvtColor(doc.Preview, overlay, ColorConversionCodes.GRAY2BGR);
        else if (doc.Preview.Channels() == 4) Cv2.CvtColor(doc.Preview, overlay, ColorConversionCodes.BGRA2BGR);
        else doc.Preview.CopyTo(overlay);
        if (contour is not null && settings.ShowContour)
            DrawContour(overlay, contour, p => PreviewPoint(p.X, p.Y, overlay, doc.Width, doc.Height));
        byte[] original = Png(overlay);
        if (contour is null)
            return new PreviewResult(original, null, "Контур не найден. Измени режим/порог.", _usedThreshold);
        var plan = GeometryPlan.Create(doc.Width, doc.Height, contour, settings);
        using var result = SubjectRenderer.Render(doc, contour, plan, settings, true);
        if (settings.ShowContour)
        {
            if (result.Channels() == 1)
                Cv2.CvtColor(result, result, ColorConversionCodes.GRAY2BGR);
            DrawContour(result, contour, p => PreviewPoint(
                plan.C * p.X + plan.S * p.Y + plan.Tx,
                -plan.S * p.X + plan.C * p.Y + plan.Ty,
                result, plan.Width, plan.Height));
        }
        string warning = plan.ClipsSubject ? "; часть объекта за холстом" : "";
        double orientation = (Math.Round(GeometryPlan.AppliedRotation(contour, settings), 2) % 360 + 360) % 360;
        return new PreviewResult(original, Png(result),
            $"{doc.Width}×{doc.Height} → {plan.Width}×{plan.Height}; {doc.PixelType}; " +
            $"исходный наклон {contour.Angle:F2}°; поворот от оригинала {orientation:0.##}°; " +
            $"ручная поправка {settings.ManualAngle + settings.QuarterTurns * 90}°" + warning,
            _usedThreshold, new PreviewFrame(plan, contour));
    }

    private static Point PreviewPoint(double x, double y, Mat image, int width, int height) => new(
        (int)Math.Round((x + 0.5) * image.Cols / width - 0.5),
        (int)Math.Round((y + 0.5) * image.Rows / height - 0.5));

    private static void DrawContour(Mat overlay, ContourResult contour, Func<Point2f, Point> map)
    {
        var color = new Scalar(255, 100, 0, 255);
        var points = contour.Outline.Select(map).ToArray();
        Cv2.Polylines(overlay, new[] { points }, true, color, 1, LineTypes.AntiAlias);
        var corners = contour.ExtractionOutline is null ? contour.Corners : contour.Outline;
        foreach (var p in corners.Select(map))
        {
            Cv2.Rectangle(overlay, new Point(p.X - 3, p.Y - 3),
                new Point(p.X + 3, p.Y + 3), new Scalar(255, 255, 255, 255), -1);
            Cv2.Rectangle(overlay, new Point(p.X - 3, p.Y - 3),
                new Point(p.X + 3, p.Y + 3), color, 1);
        }
        var center = map(contour.Center);
        Cv2.Line(overlay, new Point(center.X - 5, center.Y), new Point(center.X + 5, center.Y), color, 1);
        Cv2.Line(overlay, new Point(center.X, center.Y - 5), new Point(center.X, center.Y + 5), color, 1);
    }

    public Mat RenderFull(ImageDocument doc, ProcessingSettings settings)
    {
        var contour = Analyze(doc, settings) ?? throw new InvalidOperationException("Контур не найден.");
        var plan = GeometryPlan.Create(doc.Width, doc.Height, contour, settings);
        return SubjectRenderer.Render(doc, contour, plan, settings, false);
    }

    public static byte[] Png(Mat image)
    {
        Cv2.ImEncode(".png", image, out byte[] bytes);
        if (bytes is null || bytes.Length == 0)
            throw new IOException("Не удалось закодировать PNG.");
        return bytes;
    }

    public byte[] ClipboardPng(ImageDocument doc, ProcessingSettings settings)
    {
        using var full = RenderFull(doc, settings);
        using var display = ImageDocument.To8Bit(full);
        return Png(display);
    }

    public void Export(ImageDocument doc, ProcessingSettings settings, string path)
    {
        using var full = RenderFull(doc, settings);
        SaveNew(full, path);
    }

    public static void SaveNew(Mat image, string path)
    {
        path = Path.GetFullPath(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".png" or ".tif" or ".tiff"))
            throw new ArgumentException("Экспорт без потерь: PNG или TIFF.");
        if (File.Exists(path)) throw new IOException("Файл уже существует. Выбери новое имя.");
        string temp = Path.Combine(Path.GetDirectoryName(path)!, $".scan-{Guid.NewGuid():N}{ext}");
        try
        {
            // TIFF compression=1 означает отсутствие сжатия (без потерь).
            var ok = ext == ".png" ? Cv2.ImWrite(temp, image)
                : Cv2.ImWrite(temp, image, new ImageEncodingParam(ImwriteFlags.TiffCompression, 1));
            if (!ok) throw new IOException("Не удалось записать изображение.");
            File.Move(temp, path, overwrite: false);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
