using OpenCvSharp;

namespace ScanAligner.Core;

public sealed class ImageDocument : IDisposable
{
    public const int PreviewSide = 1600;
    public const long MaxPixels = 210_000_000;
    public const int MaxSide = 30_000;
    internal Mat Original { get; }
    internal Mat Preview { get; }
    public string FilePath { get; }
    public int Width => Original.Cols;
    public int Height => Original.Rows;
    public bool Is16Bit => Original.ElemSize1() == 2;
    public string PixelType => Original.Type().ToString();

    private ImageDocument(string path, Mat original, Mat preview)
    {
        FilePath = path;
        Original = original;
        Preview = preview;
    }

    internal static bool IsSizeAllowed(int width, int height) =>
        width > 0 && height > 0 && width <= MaxSide && height <= MaxSide &&
        (long)width * height <= MaxPixels;

    public static void CheckSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide ||
        (long)width * height > MaxPixels)
        throw new InvalidOperationException("Размер изображения превышает лимит программы.");
    }

    public static ImageDocument Open(string path)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path)) throw new FileNotFoundException("Файл не найден.", path);
        if (Path.GetExtension(path).ToLowerInvariant() is not
            (".jpg" or ".jpeg" or ".png" or ".tif" or ".tiff"))
            throw new ArgumentException("Поддерживаются JPEG, PNG, и TIFF.");

        var original = Cv2.ImRead(path, ImreadModes.Unchanged);
        Mat? preview = null;
        try
        {
            if (original.Empty()) throw new InvalidDataException("Не удалось прочитать изображение.");
            CheckSize(original.Cols, original.Rows);
            var type = original.Type();
            if (type != MatType.CV_8UC1 && type != MatType.CV_8UC3 && type != MatType.CV_8UC4 &&
            type != MatType.CV_16UC1 && type != MatType.CV_16UC3 && type != MatType.CV_16UC4)
            throw new NotSupportedException("Нужен скан с 1, 3 или 4 каналами, 8/16 бит на канал.");

            double scale = Math.Min(1.0, (double)PreviewSide / Math.Max(original.Cols, original.Rows));
            using var small = new Mat();
            if (scale < 1)
                Cv2.Resize(original, small, new Size(
                    Math.Max(1, (int)Math.Round(original.Cols * scale)),
                    Math.Max(1, (int)Math.Round(original.Rows * scale))),
                    0, 0, InterpolationFlags.Area);
            else original.CopyTo(small);
            preview = To8Bit(small);
            return new ImageDocument(path, original, preview);
        }
        catch
        {
            preview?.Dispose();
            original.Dispose();
            throw;
        }

    }

    internal static Mat To8Bit(Mat source)
    {
        var result = new Mat();
        try
        {
            // 65535 / 257 = 255; число каналов сохраняется.
            source.ConvertTo(result, MatType.CV_8U, source.ElemSize1() == 2 ? 1.0 / 257 : 1.0);
            return result;
        }
        catch {result.Dispose(); throw; }
    }

    public void Dispose()
    {
        Preview.Dispose();
        Original.Dispose();
    }
}