using OpenCvSharp;

namespace ScanAligner.Core;

public sealed record GeometryPlan(double C, double S, double Tx, double Ty, 
    int Width, int Height, int QuarterTurns)
{
    public static GeometryPlan Create(int width, int height, ContourResult? contour,
        ProcessingSettings settings)
    {
        settings.Validate();
        if (contour is null && (settings.Align || settings.Center || settings.Crop))
            throw new InvalidOperationException("Контур не найден. Измени порог или отключи эффекты, требующие контура.");
        
        double radians = (settings.Align ? contour!.Angle : 0) * Math.PI/180;
        double c = Math.Cos(radians), s = Math.Sin(radians);
        (double X, double Y) Rotate(double x, double y) => (c * x + s * y, -s * x + c * y);
        var canvas = new[] {Rotate(0, 0), Rotate(width - 1, 0),
            Rotate(width - 1, height - 1), Rotate(0, height - 1) };
        var subject = contour?.Corners.Select(p => Rotate(p.X, p.Y)).ToArray() ?? canvas;
        var center = contour is null ? Rotate((width - 1) / 2.0, (height - 1) / 2.0)
            : Rotate(contour.Center.X, contour.Center.Y);

        double minX = canvas.Min(p => p.X), maxX = canvas.Max(p => p.X);
        double minY = canvas.Min(p => p.Y), maxY = canvas.Max(p => p.Y);
        int w, h;
        double tx, ty;
        if (settings.Crop)
        {
            // Положительный N оставляет рамку, отрицательный N режет внутрь.
            minX = Math.Floor(subject.Min(p => p.X)) - settings.Margin;
            maxX = Math.Ceiling(subject.Max(p => p.X)) + settings.Margin;
            minY = Math.Floor(subject.Min(p => p.Y)) - settings.Margin;
            maxY = Math.Ceiling(subject.Max(p => p.Y)) + settings.Margin;
            w = checked((int)(maxX - minX + 1));
            h = checked((int)(maxY - minY + 1));
            tx = -minX; ty = -minY;
        }
        else if (settings.Center)
        {
            // Сохраняем не меньше размера повёрнутого холста и вмещаем объект.
            double rx = subject.Max(p => Math.Abs(p.X - center.X));
            double ry = subject.Max(p => Math.Abs(p.Y - center.Y));
            w = checked((int)Math.Ceiling(Math.Max(maxX - minX, 2 * rx)) + 1);
            h = checked((int)Math.Ceiling(Math.Max(maxY - minY, 2 * ry)) + 1);
            tx = (w - 1) / 2.0 - center.X;
            ty = (h - 1) / 2.0 - center.Y;
        }
        else
        {
            w = checked((int)Math.Ceiling(maxX - minX) + 1);
            h = checked((int)Math.Ceiling(maxY - minY) + 1);
            tx = -minX; ty = -minY;
        }
        ImageDocument.CheckSize(w, h);
        return new GeometryPlan(c, s, tx, ty, w, h, settings.QuarterTurns);
    }

    internal Mat Render(Mat source, int originalWidth, int originalHeight, bool preview)
    {
        // A maps original pixel сentres to final pixel centres. For preview use D*A*inverse(P).
        double sx = (double)source.Cols / originalWidth, sy = (double)source.Rows / originalHeight;
        double scale = preview ? Math.Min(1.0, (double)ImageDocument.PreviewSide / Math.Max(Width, Height)) : 1;
        int w = Math.Max(1, (int)Math.Round(Width * scale));
        int h = Math.Max(1, (int)Math.Round(Height * scale));
        double dx = (double)w / Width, dy = (double)h / Height;
        double ox = 0.5 / sx -0.5, oy = 0.5 / sy - 0.5;
        using var matrix = new Mat(2, 3, MatType.CV_64FC1);
        matrix.Set<double>(0, 0, dx * C / sx);
        matrix.Set<double>(0, 1, dx * S / sy);
        matrix.Set<double>(0, 2, dx * (C * ox + S * oy + Tx + 0.5) - 0.5);
        matrix.Set<double>(1, 0, -dy * S / sx);
        matrix.Set<double>(1, 1, dy * C / sy);
        matrix.Set<double>(1, 2, dy * (-S * ox + C * oy + Ty + 0.5) - 0.5);
        var warped = new Mat();
        double white = source.ElemSize1() == 2 ? 65535 : 255;
        try
        {
            Cv2.WarpAffine(source, warped, matrix, new Size(w, h), InterpolationFlags.Linear,
                BorderTypes.Constant, new Scalar(white, white, white, white));
            
        }
        catch { warped.Dispose(); throw; }
        if (QuarterTurns == 0) return warped;
        var rotated = new Mat();
        try
        {
            Cv2.Rotate(warped, rotated, QuarterTurns switch
            {
               1 => RotateFlags.Rotate90Clockwise,
               2 => RotateFlags.Rotate180,
               3 => RotateFlags.Rotate90Counterclockwise,
               _ => throw new ArgumentOutOfRangeException(nameof(QuarterTurns)) 
            });
            return rotated;
        }
        catch { rotated.Dispose(); throw; }
        finally { warped.Dispose(); }
    }
}