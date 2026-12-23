using Avalonia;
using ScanAligner.Core;

namespace ScanAligner.App;

internal static class Program
{
    internal static string? StartupPath {get; private set;}

    [STAThread]
    public static int Main(string[] args)
    {
        // До первого обращения к OpenCV. Можно задать меньший лимит снаружи.
        if (Environment.GetEnvironmentVariable("OPENCV_IO_MAX_IMAGE_PIXELS") is null)
            Environment.SetEnvironmentVariable("OPENCV_IO_MAX_IMAGE_PIXELS", ImageDocument.MaxPixels.ToString());
        try
        {
            if (args.Length == 1 && args[0] == "--help") { Console.WriteLine(Cli.Help); return 0; }
            if (args.Length == 1 && args[0] == "--self-test") return SelfTest.Run();
            if (args.Length > 0 && args[0] == "--cli") return Cli.Run(args);
            if (args.Length > 1 || (args.Length == 1 && args[0].StartsWith("--")))
                throw new ArgumentException("Неверные аргументы. Используй --help.");
            return RunDesktop(args.Length == 1 ? args[0] : null);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static int RunDesktop(string? path)
    {
        using var instance = new Mutex(false, "ScanAligner.Desktop");
        bool acquired;
        try { acquired = instance.WaitOne(0); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired)
        {
            Console.WriteLine("ScanAligner уже запущен. Используй открытое окно.");
            return 0;
        }

        try
        {
            StartupPath = path;
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(Array.Empty<string>());
        }
        finally { instance.ReleaseMutex(); }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect().LogToTrace();
}