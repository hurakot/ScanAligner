using System.Globalization;
using ScanAligner.Core;

namespace ScanAligner.App;

internal static class Cli
{
    public const string Help = """
        ScanAligner - обработка сканов
        GUI: ScanAligner [путь-к-скану]
        CLI: ScanAligner --cli <скан> --output <новый.png|новый.tiff> [параметры]
          --mode auto|manual режим обнаружения
          --threshold 235 порог 1-254 (для manual)
          --align / --no-align горизонтальное выравнивание
          --center / --no-center центровка
          --crop обрезка по прямоугольнику
          --margin N отступ от контура в исходных px (-10000..10000)
          --rotate 0|90|180|270 ручной поворот по часовой стрелке
          --load-state загрузить JSON перед применением флагов
          --save-state сохранить настройки в JSON после экспорта 
          --self-test встроенные проверки (без GUI)
          --help эта справка
        GUI: Ctrl/Cmd+O открыть; S сохранить JSON; L загрузить JSON;
        E экспорт; C копировать; R повернуть +90°; F1 справка.
    """;
    public static int Run(string[] args)
    {
        if (args.Length < 2) throw new ArgumentException("После --cli укажи путь к скану.");
        using var doc = ImageDocument.Open(args[1]);
        var settings = args.Skip(2).Contains("--load-state") ? StateStore.Load(doc) : new ProcessingSettings();   
        string? output = null;
        bool save = false;
        for (int i = 2; i < args.Length; i++)
        {
            string Next() => ++i < args.Length ? args[i] : throw new ArgumentException("Не хватает значения параметра.");
            int Number() => int.Parse(Next(), CultureInfo.InvariantCulture);
            switch (args[i])
            {
                case "--output": output = Next(); break;
                case "--mode": settings = settings with { Mode = Next() switch
                    { "auto" => DetectionMode.Automatic, "manual" => DetectionMode.Manual,
                        _ => throw new ArgumentException("Режим: auto или normal.")} }; break;
                case "--threshold": settings = settings with { Threshold = Number() }; break;
                case "--align": settings = settings with {Align = true}; break;
                case "--no-align": settings = settings with {Align = false}; break;
                case "--center": settings = settings with { Center = true }; break;
                case "--no-center": settings = settings with {Center = false}; break;
                case "--crop": settings = settings with {Crop = true}; break;
                case "--no-crop": settings = settings with {Crop = false}; break;
                case "--margin": settings = settings with { Margin = Number() }; break;
                case "--rotate": 
                    int angle = Number();
                    if (angle is not (0 or 90 or 180 or 270)) throw new ArgumentException("Поворот: 0, 90, 180, 270/");
                    settings = settings with {QuarterTurns = angle / 90}; break;
                case "--load-state": break;
                case "--save-state": save = true; break;
                default: throw new ArgumentException($"Неизвестный параметр: {args[i]}");
            }
        }
        settings.Validate();
        if (output is null) throw new ArgumentException("Укажи --output и новое имя файла.");
        new ScanProcessor().Export(doc, settings, output);
        if (save) StateStore.Save(doc, settings);
        Console.WriteLine($"Готово: {Path.GetFullPath(output)}");
        return 0;
    }
}