using OpenCvSharp;

namespace ScanAligner.Core;

public readonly record struct OffsetLimits(int MinOffsetX, int MaxOffsetX, int MinOffsetY, int MaxOffsetY);

public sealed record GeometryPlan(double C, double S, double Tx, double Ty,
    int Width, int Height, bool ClipsSubject, int OriginX, int OriginY)
{
    public static GeometryPlan Create(int width, int height, ContourResult? contour,
        ProcessingSettings settings)
    {
        if (contour is null)
            throw new InvalidOperationException("Контур не найден. Измени режим или порог.");
        var canvas = new Canvas(width, height, contour, settings);
        var plan = canvas.At(settings.OffsetX, settings.OffsetY);
        if (!ImageDocument.IsSizeAllowed(plan.Width, plan.Height))
        {
            var safe = canvas.Clamp(settings, 0, 0);
            var range = canvas.Limits(safe.OffsetX, safe.OffsetY);
            throw new InvalidOperationException(
                $"Смещение X={settings.OffsetX}, Y={settings.OffsetY} превышает лимит холста. " +
                $"Допустимая пара: X={safe.OffsetX}, Y={safe.OffsetY}. " +
                $"При Y={safe.OffsetY}: X от {range.MinOffsetX} до {range.MaxOffsetX}; " +
                $"при X={safe.OffsetX}: Y от {range.MinOffsetY} до {range.MaxOffsetY}.");
        }
        return plan;
    }

    public static (ProcessingSettings Settings, OffsetLimits Limits) ConstrainOffsets(
        int width, int height, ContourResult contour, ProcessingSettings settings,
        int anchorX = 0, int anchorY = 0)
    {
        if (Math.Abs((long)anchorX) > ProcessingSettings.MaxOffset || Math.Abs((long)anchorY) > ProcessingSettings.MaxOffset)
            throw new ArgumentOutOfRangeException(nameof(anchorX));
        var canvas = new Canvas(width, height, contour, settings);
        var safe = canvas.Clamp(settings, anchorX, anchorY);
        return (safe, canvas.Limits(safe.OffsetX, safe.OffsetY));
    }

    private sealed class Canvas
    {
        private readonly int _width, _height, _margin;
        private readonly bool _crop;
        private readonly double _c, _s, _tx, _ty, _minX, _maxX, _minY, _maxY;

        public Canvas(int width, int height, ContourResult contour, ProcessingSettings settings)
        {
            settings.Validate();
            _width = width;
            _height = height;
            _crop = settings.Crop;
            _margin = settings.Margin;
            // В системе координат изображения Y направлена вниз.
            // Автоматический угол компенсируем; ручной — по часовой стрелке.
            double degrees = -AppliedRotation(contour, settings);
            double radians = degrees * Math.PI / 180;
            double Snap(double v) => Math.Abs(v - Math.Round(v)) < 1e-12 ? Math.Round(v) : v;
            double c = Snap(Math.Cos(radians)), s = Snap(Math.Sin(radians));
            double cx = contour.Center.X, cy = contour.Center.Y;
            double targetX = (settings.Center ? (width - 1) / 2.0 : cx);
            double targetY = (settings.Center ? (height - 1) / 2.0 : cy);
            double tx = targetX - (c * cx + s * cy);
            double ty = targetY - (-s * cx + c * cy);

            var bounds = contour.ExtractionOutline is null ? contour.Corners
                : settings.Crop ? contour.Outline : contour.MaskOutline;
            var subject = bounds.Select(p =>
                (X: c * p.X + s * p.Y + tx, Y: -s * p.X + c * p.Y + ty)).ToArray();
            double minX = subject.Min(p => p.X), maxX = subject.Max(p => p.X);
            double minY = subject.Min(p => p.Y), maxY = subject.Max(p => p.Y);
            (_c, _s, _tx, _ty) = (c, s, tx, ty);
            (_minX, _maxX, _minY, _maxY) = (minX, maxX, minY, maxY);
        }

        private (int Left, int Top, int Width, int Height) Bounds(int x, int y)
        {
            double minX = _minX + x, maxX = _maxX + x;
            double minY = _minY - y, maxY = _maxY - y;
            // Границы выражены в координатах исходного холста.
            // right/bottom — исключающие границы (как в Rect).
            int left = 0, top = 0, right = _width, bottom = _height;
            const int padding = 15;
            if (_crop)
            {
                left = checked((int)Math.Floor(minX + 1e-8) - _margin);
                top = checked((int)Math.Floor(minY + 1e-8) - _margin);
                right = checked((int)Math.Ceiling(maxX - 1e-8) + _margin + 1);
                bottom = checked((int)Math.Ceiling(maxY - 1e-8) + _margin + 1);
            }
            else
            {
                // Расширение только там, где объект действительно выходит за холст.
                if (minX < -0.5) left = checked((int)Math.Floor(minX) - padding);
                if (minY < -0.5) top = checked((int)Math.Floor(minY) - padding);
                if (maxX > _width - 0.5) right = checked((int)Math.Ceiling(maxX) + padding + 1);
                if (maxY > _height - 0.5) bottom = checked((int)Math.Ceiling(maxY) + padding + 1);
            }
            int w = checked(right - left), h = checked(bottom - top);
            return (left, top, w, h);
        }

        public GeometryPlan At(int x, int y)
        {
            var (left, top, width, height) = Bounds(x, y);
            return new GeometryPlan(_c, _s, _tx + x - left, _ty - y - top,
                width, height, false, left, top);
        }

        private bool Fits(int x, int y)
        {
            var bounds = Bounds(x, y);
            return ImageDocument.IsSizeAllowed(bounds.Width, bounds.Height);
        }

        public ProcessingSettings Clamp(ProcessingSettings requested, int anchorX, int anchorY)
        {
            if (!Fits(anchorX, anchorY))
            {
                (anchorX, anchorY) = (0, 0);
                if (!Fits(0, 0))
                    throw new InvalidOperationException("При текущем повороте, центрировании или обрезке холст выходит за допустимые размеры даже при нулевом смещении.");
            }
            if (Fits(requested.OffsetX, requested.OffsetY)) return requested;
            int dx = requested.OffsetX - anchorX, dy = requested.OffsetY - anchorY;
            int steps = Math.Max(Math.Abs(dx), Math.Abs(dy));
            int X(int step) => anchorX + (int)Math.Round((long)dx * step / (double)steps);
            int Y(int step) => anchorY + (int)Math.Round((long)dy * step / (double)steps);
            int last = LastAllowed(steps, i => Fits(X(i), Y(i)));
            return requested with { OffsetX = X(last), OffsetY = Y(last) };
        }

        public OffsetLimits Limits(int x, int y)
        {
            const int limit = ProcessingSettings.MaxOffset;
            return new OffsetLimits(
                x - LastAllowed(x + limit, i => Fits(x - i, y)),
                x + LastAllowed(limit - x, i => Fits(x + i, y)),
                y - LastAllowed(y + limit, i => Fits(x, y - i)),
                y + LastAllowed(limit - y, i => Fits(x, y + i)));
        }

        private static int LastAllowed(int max, Func<int, bool> fits)
        {
            int min = 0;
            while (min < max)
            {
                int middle = min + (max - min + 1) / 2;
                if (fits(middle)) min = middle;
                else max = middle - 1;
            }
            return min;
        }
    }

    internal static double AppliedRotation(ContourResult contour, ProcessingSettings settings) =>
        settings.ManualAngle + settings.QuarterTurns * 90 +
        (settings.Align ? (settings.TextQuarterTurns ?? 0) * 90 - contour.Angle : 0);

    internal Mat CreateMatrix(int sourceWidth, int sourceHeight,
        int originalWidth, int originalHeight, int targetWidth, int targetHeight)
    {
        // D * A * P^-1: из пикселей preview в пиксели результата.
        double sx = (double)sourceWidth / originalWidth;
        double sy = (double)sourceHeight / originalHeight;
        double dx = (double)targetWidth / Width, dy = (double)targetHeight / Height;
        double ox = 0.5 / sx - 0.5, oy = 0.5 / sy - 0.5;
        var matrix = new Mat(2, 3, MatType.CV_64FC1);
        matrix.Set<double>(0, 0, dx * C / sx);
        matrix.Set<double>(0, 1, dx * S / sy);
        matrix.Set<double>(0, 2, dx * (C * ox + S * oy + Tx + 0.5) - 0.5);
        matrix.Set<double>(1, 0, -dy * S / sx);
        matrix.Set<double>(1, 1, dy * C / sy);
        matrix.Set<double>(1, 2, dy * (-S * ox + C * oy + Ty + 0.5) - 0.5);
        return matrix;
    }
}
