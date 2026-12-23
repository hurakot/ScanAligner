using System.Globalization;
using ScanAligner.Core;

namespace ScanAligner.App;

internal static class Cli
{
    public const string Help = """
        ScanAligner — обработка сканов
        GUI: ScanAligner [путь-к-скану]
        CLI: ScanAligner --cli <скан> --output <новый.png|новый.tiff> [параметры]
          --mode auto|manual     режим обнаружения
          --threshold 235       порог 1–254 (для manual)
          --align / --no-align   выравнивание наклона и текста или отключение коррекции
          --auto-orient          определить направление текста заново, в том числе с --load-state
          --center / --no-center центровка
          --crop / --no-crop     обрезка по прямоугольнику
          --margin N            отступ от контура в исходных px (-10000..10000)
          --rotate 0|90|180|270 ручной поворот по часовой стрелке
          --angle N             дополнительный угол по часовой (-180..180)
          --offset-x N          смещение вправо, исходные px
          --offset-y N          смещение вверх (+), вниз (-), исходные px
          --background scan|white|transparent
          --load-state          загрузить JSON перед применением флагов
          --save-state          сохранить настройки в JSON после экспорта
          --self-test           встроенные проверки (без GUI)
          --help                эта справка
        GUI: Ctrl/Cmd+O открыть; S сохранить настройки; L загрузить настройки;
        E экспорт; C копировать; R повернуть +90°; F1 справка.
        Без обрезки холст расширяется только при выходе объекта (+15 px).
        При обрезке поля следуют за объектом; смещения не видны.
        GUI: сними галочку «Центрировать», чтобы перетащить объект мышью.
        При перетаскивании обрезка отключается.
        «Автоматически выровнять» определяет направление текста через Tesseract (rus+eng).
        Явный ручной поворот в CLI пропускает новое OCR, если не указан --auto-orient.
        """;

    public static int Run(string[] args)
    {
        if (args.Length < 2) throw new ArgumentException("После --cli укажи путь к скану.");
        using var doc = ImageDocument.Open(args[1]);
        var processor = new ScanProcessor();
        var settings = new ProcessingSettings();
        if (args.Skip(2).Contains("--load-state"))
        {
            settings = StateStore.Load(doc);
            var contour = processor.Analyze(doc, settings);
            if (contour is not null)
            {
                var (safe, _) = GeometryPlan.ConstrainOffsets(doc.Width, doc.Height, contour, settings);
                if (safe != settings)
                    Console.Error.WriteLine($"Смещение из JSON ограничено до X={safe.OffsetX}, Y={safe.OffsetY} px.");
                settings = safe;
            }
        }
        string? output = null;
        bool save = false, manualRotation = false, autoOrient = false;
        for (int i = 2; i < args.Length; i++)
        {
            string Next() => ++i < args.Length ? args[i] : throw new ArgumentException("Не хватает значения параметра.");
            int Number() => int.Parse(Next(), CultureInfo.InvariantCulture);
            switch (args[i])
            {
                case "--output": output = Next(); break;
                case "--mode": settings = settings with { Mode = Next() switch
                    { "auto" => DetectionMode.Automatic, "manual" => DetectionMode.Manual,
                        _ => throw new ArgumentException("Режим: auto или manual.") } }; break;
                case "--threshold": settings = settings with { Threshold = Number() }; break;
                case "--align": settings = settings with { Align = true }; break;
                case "--no-align": settings = settings with { Align = false }; break;
                case "--center": settings = settings with { Center = true }; break;
                case "--no-center": settings = settings with { Center = false }; break;
                case "--crop": settings = settings with { Crop = true }; break;
                case "--no-crop": settings = settings with { Crop = false }; break;
                case "--margin": settings = settings with { Margin = Number() }; break;
                case "--auto-orient": autoOrient = true; break;
                case "--rotate":
                    manualRotation = true;
                    int angle = Number();
                    if (angle is not (0 or 90 or 180 or 270)) throw new ArgumentException("Поворот: 0, 90, 180, 270.");
                    settings = settings with { QuarterTurns = angle / 90 }; break;
                case "--angle": manualRotation = true; settings = settings with { ManualAngle = Number() }; break;
                case "--offset-x": settings = settings with { OffsetX = Number() }; break;
                case "--offset-y": settings = settings with { OffsetY = Number() }; break;
                case "--background": settings = settings with { Background = Next() switch
                    { "scan" => BackgroundMode.ScanColor, "white" => BackgroundMode.White,
                      "transparent" => BackgroundMode.Transparent,
                      _ => throw new ArgumentException("Фон: scan, white или transparent.") } }; break;
                case "--load-state": break;
                case "--save-state": save = true; break;
                default: throw new ArgumentException($"Неизвестный параметр: {args[i]}");
            }
        }
        settings.Validate();
        if (output is null) throw new ArgumentException("Укажи --output и новое имя файла.");
        if (settings.Align && (autoOrient || (!manualRotation && settings.TextQuarterTurns is null)))
        {
            var input = processor.PrepareTextOrientation(doc, settings);
            if (input is not null)
            {
                var orientation = input.RecognizeAsync().GetAwaiter().GetResult();
                settings = settings with { TextQuarterTurns = orientation.QuarterTurns ?? 0 };
                string scores = string.Join(", ", orientation.Scores.Select(n => n.ToString("F1", CultureInfo.InvariantCulture)));
                Console.Error.WriteLine(orientation.Message + (scores.Length == 0 ? "" : $" (0/90/180/270°: {scores})"));
            }
        }
        processor.Export(doc, settings, output);
        if (save) StateStore.Save(doc, settings);
        Console.WriteLine($"Готово: {Path.GetFullPath(output)}");
        return 0;
    }
}
