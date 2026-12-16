using OpenCvSharp;

namespace ScanAligner.Core;

public sealed record PreviewResult(byte[] OriginalPng, byte[]? ResultPng, string Status);

public sealed class ScanProcessor
{
    public ContourResult? Analyze(ImageDocument doc, ProcessingSettings settings)
    {
        settings.Validate();
        IContourDetector detector = settings.Mode == DetectionMode.Automatic
            ? new AutomaticContourDetector() : new ManualContourDetector();
        return detector.Detect(doc, settings);
    }

    public PreviewResult Preview(ImageDocument doc, ProcessingSettings settings)
    {
        var contour = Analyze(doc, settings);
        using var overlay = new Mat();
        if (doc.Preview.Channels() == 1) Cv2.CvtColor(doc.Preview, overlay, ColorConversionCodes.GRAY2BGR);
        else if (doc.Preview.Channels() == 4) Cv2.CvtColor(doc.Preview, overlay, ColorConversionCodes.BGRA2BGR);
        else doc.Preview.CopyTo(overlay);
        if (contour is not null && settings.ShowContour)
        {
            Point Map(Point2f p) => new(
                (int)Math.Round((p.X + 0.5) * overlay.Cols / doc.Width - 0.5),
                (int)Math.Round((p.Y + 0.5) * overlay.Rows / doc.Height - 0.5));
            void Draw(Point2f[] points, Scalar color)
            {
                for (int i = 0; i < points.Length; i++)
                    Cv2.Line(overlay, Map(points[i]), Map(points[(i + 1) % points.Length]), color, 2);
            }
            Draw(contour.Outline, new Scalar(0, 200, 0));
            Draw(contour.Corners, new Scalar(255, 100, 0));
            Cv2.Circle(overlay, Map(contour.Center), 5, new Scalar(0, 0, 255), -1);
        }
        byte[] original = Png(overlay);
        if (contour is null && (settings.Align || settings.Center || settings.Crop))
            return new PreviewResult(original, null, "Контур не найден. Измени режим/порог.");
        var plan = GeometryPlan.Create(doc.Width, doc.Height, contour, settings);
        using var result = plan.Render(doc.Preview, doc.Width, doc.Height, true);
        int w = settings.QuarterTurns % 2 == 0 ? plan.Width : plan.Height;
        int h = settings.QuarterTurns % 2 == 0 ? plan.Height : plan.Width;
        string angle = contour is null ? "нет контура" : $"угол {contour.Angle:F2}°";
        return new PreviewResult(original, Png(result),
            $"{doc.Width}×{doc.Height} → {w}×{h}; {doc.PixelType}; {angle}; поворот {settings.QuarterTurns * 90}°");
    }

    public Mat RenderFull(ImageDocument doc, ProcessingSettings settings)
    {
        var contour = Analyze(doc, settings);
        var plan = GeometryPlan.Create(doc.Width, doc.Height, contour, settings);
        return plan.Render(doc.Original, doc.Width, doc.Height, false);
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

    public static void SaveNew (Mat image, string path)
    {
        path = Path.GetFullPath(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".png" or ".tif" or ".tiff"))
            throw new ArgumentException("Экспорт без потерь: PNG или TIFF.");
        if (File.Exists(path)) throw new IOException("Файл уже существует. Выбери новое имя.");
        string temp = Path.Combine(Path.GetDirectoryName(path)!, $".scan-{Guid.NewGuid():N}{ext}");
        try
        {
            // TIFF compression=1 значит отсутствие сжатия (без потерь).
            var ok = ext == ".png" ? Cv2.ImWrite(temp, image)
                : Cv2.ImWrite(temp, image, new ImageEncodingParam(ImwriteFlags.TiffCompression, 1));
            if (!ok) throw new IOException("Не удалось записать изображение.");
            File.Move(temp, path, overwrite: false); 
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}