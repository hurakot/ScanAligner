namespace ScanAligner.Core;

public enum DetectionMode { Automatic, Manual }
public enum BackgroundMode { ScanColor, White, Transparent }

public sealed record ProcessingSettings
{
    public const int MaxOffset = 30_000;

    public DetectionMode Mode { get; init; } = DetectionMode.Automatic;
    public int Threshold { get; init; } = 235;
    public bool Align { get; init; } = true;
    public bool Center { get; init; } = true;
    public bool Crop { get; init; } = false;
    public bool ShowContour { get; init; } = true;
    public int Margin { get; init; } = 0;
    public int? TextQuarterTurns { get; init; }   // OCR result, null until analyzed
    public int QuarterTurns { get; init; } = 0;
    public int ManualAngle { get; init; } = 0; // clockwise, degrees
    public int OffsetX { get; init; } = 0;     // original pixels, right
    public int OffsetY { get; init; } = 0;     // original pixels, up (positive Y = up)
    public BackgroundMode Background { get; init; } = BackgroundMode.ScanColor;

    public void Validate()
    {
        if (!Enum.IsDefined(Mode) || !Enum.IsDefined(Background) ||
            Threshold is < 1 or > 254 || Margin is < -10000 or > 10000 ||
            TextQuarterTurns is < 0 or > 3 || QuarterTurns is < 0 or > 3 || ManualAngle is < -180 or > 180)
            throw new ArgumentException("Недопустимые параметры обработки.");
        if (OffsetX is < -MaxOffset or > MaxOffset || OffsetY is < -MaxOffset or > MaxOffset)
            throw new ArgumentException($"Смещения X и Y должны быть в пределах от {-MaxOffset} до {MaxOffset} px.");
    }
}
