using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using ScanAligner.Core;
using Avalonia.Styling;

namespace ScanAligner.App;

public partial class MainWindow : Window
{
    private readonly ScanProcessor _processor = new();
    private ImageDocument? _document;
    private Bitmap? _originalBitmap, _resultBitmap, _clipboardBitmap;
    private int _quarterTurns;
    private bool _busy;
    private string _theme = "System";
    private static readonly FilePickerFileType ScanFiles = new("Сканы JPEG / PNG / TIFF")
    { Patterns = new[] {"*.jpg", "*.jpeg", "*.png", "*.tif", "*.tiff", "*.JPG", "*.JPEG", "*.PNG", "*.TIF", "*.TIFF"} };
    private static readonly FilePickerFileType PngFile = new("PNG") { Patterns = new[] { "*.png" } };
    private static readonly FilePickerFileType TiffFile = new("TIFF") { Patterns = new[] { "*.tiff", "*.tif" } };
    private T Get<T>(string name) where T : Control => this.FindControl<T>(name)!;
    private void Status(string text) => Get<TextBlock>("StatusText").Text = text;

    public MainWindow()
    {
        InitializeComponent();
        Opened += async (_, _) =>
        {
            try { _theme = Preferences.Load(); ApplyTheme(); }
            catch (Exception ex) { Status("Настройки темы: " + ex.Message); }
            if (Program.StartupPath is string path) await RunAsync(() => OpenPathAsync(path));
        };
        Closing += (_, e) => { if (_busy) e.Cancel = true; };
        Closed += (_, _) =>
        {
            Get<Image>("OriginalImage").Source = null;
            Get<Image>("ResultImage").Source = null;
            _originalBitmap?.Dispose(); _resultBitmap?.Dispose();
            _document?.Dispose(); _clipboardBitmap?.Dispose();
        };
        KeyDown += OnKeyDown;
    }
    
    private ProcessingSettings ReadSettings()
    {
        int ReadInt(string name)
        {
            decimal value = Get<NumericUpDown>(name).Value ?? throw new ArgumentException("Введите число.");
            if (value != decimal.Truncate(value)) throw new ArgumentException("Введите целое число.");
            return checked((int)value);
        }
        bool Checked(string name) => Get<CheckBox>(name).IsChecked == true;
        var settings = new ProcessingSettings
        {
            Mode = Get<ComboBox>("ModeBox").SelectedIndex == 1 ? DetectionMode.Manual : DetectionMode.Automatic,
            Threshold = ReadInt("ThresholdBox"), Margin = ReadInt("MarginBox"),
            Align = Checked("AlignBox"), Center = Checked("CenterBox"), Crop = Checked("CropBox"),
            ShowContour = Checked("ContourBox"), QuarterTurns = _quarterTurns
        };
        settings.Validate();
        return settings;
    }

    private void SetSettings(ProcessingSettings s)
    {
        Get<ComboBox>("ModeBox").SelectedIndex = s.Mode == DetectionMode.Manual ? 1 : 0;
        Get<NumericUpDown>("ThresholdBox").Value = s.Threshold;
        Get<NumericUpDown>("MarginBox").Value = s.Margin;
        Get<CheckBox>("AlignBox").IsChecked = s.Align;
        Get<CheckBox>("CenterBox").IsChecked = s.Center;
        Get<CheckBox>("CropBox").IsChecked = s.Crop;
        Get<CheckBox>("ContourBox").IsChecked = s.ShowContour;
        _quarterTurns = s.QuarterTurns;
        Get<TextBlock>("RotationText").Text = $"Поворот: {_quarterTurns * 90}°";
    }

    private ImageDocument Doc() => _document ?? throw new InvalidOperationException("Сначала открой скан.");

    private async Task RunAsync(Func<Task> operation)
    {
        if (_busy) return;
        _busy = true;
        Get<WrapPanel>("Toolbar").IsEnabled = false;
        Get<StackPanel>("EffectsPanel").IsEnabled = false;
        Status("Выполняется операция...");
        try { await operation(); }
        catch (Exception ex) { Status("Ошибка: " + ex.Message); }
        finally
        {
            Get<WrapPanel>("Toolbar").IsEnabled = true;
            Get<StackPanel>("EffectsPanel").IsEnabled = true;
            _busy = false;
        }
    }

    private static Bitmap BitmapFrom(byte[] png)
    {
        using var stream = new MemoryStream(png);
        return new Bitmap(stream);
    }

    private void ReplaceImage(string name, ref Bitmap? old, byte[]? bytes)
    {
        var next = bytes is null ? null : BitmapFrom(bytes);
        Get<Image>(name).Source = next;
        old?.Dispose(); old = next;
    }

    private async Task RefreshAsync()
    {
        var doc = Doc(); var settings = ReadSettings();
        var result = await Task.Run(() => _processor.Preview(doc, settings));
        ReplaceImage("OriginalImage", ref _originalBitmap, result.OriginalPng);
        ReplaceImage("ResultImage", ref _resultBitmap, result.ResultPng);
        Status(result.Status);
    }

    private async Task OpenPathAsync(string path)
    {
        var next = await Task.Run(() => ImageDocument.Open(path));
        _document?.Dispose(); _document = next;
        Title = "ScanAligner - " + Path.GetFileName(path);
        SetSettings(new ProcessingSettings());
        ReplaceImage("OriginalImage", ref _originalBitmap, null);
        ReplaceImage("ResultImage", ref _resultBitmap, null);
        await RefreshAsync();
    }

    private async Task OpenAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { Title = "Открыть скан", AllowMultiple = false, FileTypeFilter = new[] { ScanFiles } });
        if (files.Count == 0) { Status("Открытие отменено."); return; }
        string path = files[0].TryGetLocalPath() ?? throw new IOException("Требуется локальный файл.");
        await OpenPathAsync(path);
    }

    private async Task SaveAsync()
    {
        var doc = Doc(); var s = ReadSettings();
        await Task.Run(() => StateStore.Save(doc, s));
        Status("Сохранено: " + StateStore.PathFor(doc));
    }

    private async Task LoadAsync()
    {
        var doc = Doc();
        SetSettings(await Task.Run(() => StateStore.Load(doc)));
        await RefreshAsync();
    }

    private async Task ExportAsync()
    {
        var doc = Doc(); var s = ReadSettings();
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Экспорт без потерь", SuggestedFileName = Path.GetFileNameWithoutExtension(doc.FilePath) + "-aligned.png",
            DefaultExtension = "png", FileTypeChoices = new[] { PngFile, TiffFile }   
        });
        if (file is null) { Status("Экспорт отменён."); return; }
        string path = file.TryGetLocalPath() ?? throw new IOException("Требуется локальный путь.");
        await Task.Run(() => _processor.Export(doc, s, path));
        await RefreshAsync();
        Status("Экспортировано: " + path);
    }

    private async Task CopyAsync()
    {
        var doc = Doc(); var s = ReadSettings();
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException("Буфер недоступен.");
        var png = await Task.Run(() => _processor.ClipboardPng(doc, s));
        var bitmap = BitmapFrom(png);
        try { await clipboard.SetBitmapAsync(bitmap); }
        catch { bitmap.Dispose(); throw; }
        _clipboardBitmap?.Dispose(); _clipboardBitmap = bitmap;
        await RefreshAsync();
        Status(doc.Is16Bit ? "Скопировано в 8-битный буфер. Для 16 бит используй экспорт файла." : "Полноразмерное изображение скопировано.");
    }

    private async Task RotateAsync(int delta)
    {
        _ = Doc();
        SetSettings(ReadSettings() with { QuarterTurns = (_quarterTurns + delta + 4) % 4});
        await RefreshAsync();
    }

    private void ApplyTheme()
    {
        Application.Current!.RequestedThemeVariant = _theme switch
        { "Dark" => ThemeVariant.Dark, "Light" => ThemeVariant.Light, _ => ThemeVariant.Default };
    }

    private Task ChangeThemeAsync()
    {
        _theme = _theme switch { "System" => "Light", "Light" => "Dark", _ => "System"};
        ApplyTheme(); Preferences.Save(_theme); Status("Тема: " + _theme);
        return Task.CompletedTask;
    }

    private Task HelpAsync()
    {
        var dialog = new Window
        {
            Title = "ScanAligner - справка", Width = 690, Height = 490,
            Content = new ScrollViewer { Content = new TextBlock
                { Text = Cli.Help, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Thickness(16) } }
        };
        return dialog.ShowDialog(this);
    }

    private async void OpenClicked(object? s, RoutedEventArgs e) => await RunAsync(OpenAsync);
    private async void SaveClicked(object? s, RoutedEventArgs e) => await RunAsync(SaveAsync);
    private async void LoadClicked(object? s, RoutedEventArgs e) => await RunAsync(LoadAsync);
    private async void ExportClicked(object? s, RoutedEventArgs e) => await RunAsync(ExportAsync);
    private async void CopyClicked(object? s, RoutedEventArgs e) => await RunAsync(CopyAsync);
    private async void HelpClicked(object? s, RoutedEventArgs e) => await RunAsync(HelpAsync);
    private async void ThemeClicked(object? s, RoutedEventArgs e) => await RunAsync(ChangeThemeAsync);
    private async void ApplyClicked(object? s, RoutedEventArgs e) => await RunAsync(RefreshAsync);
    private async void LeftClicked(object? s, RoutedEventArgs e) => await RunAsync(() => RotateAsync(-1));
    private async void RightClicked(object? s, RoutedEventArgs e) => await RunAsync(() => RotateAsync(1));
    private async void ResetClicked(object? s, RoutedEventArgs e) => await RunAsync(async () =>
    { SetSettings(new ProcessingSettings()); await RefreshAsync(); });

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_busy) return;
        Func<Task>? action = null;
        if (e.Key == Key.F1) action = HelpAsync;
        else if ((e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
            action = e.Key switch
            {
                Key.O => OpenAsync, Key.S => SaveAsync, Key.L => LoadAsync,
                Key.E => ExportAsync, Key.C => CopyAsync, Key.R => () => RotateAsync(1), _ => null
            };
        if (action is null) return;
        e.Handled = true;
        await RunAsync(action);
    }
}