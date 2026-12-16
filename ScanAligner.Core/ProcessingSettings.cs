namespace ScanAligner.Core;

public enum DetectionMode { Automatic, Manual }

public sealed record ProcessingSettings
{
    public DetectionMode Mode { get; init; } = DetectionMode.Automatic;
    public int Threshold { get; init; } = 235;
    public bool Align { get; init; } = true;
    public bool Center { get; init; } = true;
    public bool Crop { get; init; } = false;
    public bool ShowContour { get; init; } = true;
    public int Margin { get; init; } = 0;
    public int QuarterTurns { get; init; } = 0;

    public void Validate()
    {
        if (!Enum.IsDefined(Mode) || Threshold is < 1 or > 254 ||
        Margin is < -10000 or > 10000 || QuarterTurns is < 0 or > 3)
        throw new ArgumentException("Недопустимые параметры обработки.");
    }
}