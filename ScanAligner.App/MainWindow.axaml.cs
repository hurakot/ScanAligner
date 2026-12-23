using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using ScanAligner.Core;

namespace ScanAligner.App;

public partial class MainWindow : Window
{
    private readonly ScanProcessor _processor = new();
    private ImageDocument? _document;
    private Bitmap? _originalBitmap, _resultBitmap, _clipboardBitmap;
    private int _quarterTurns;
    private int? _textQuarterTurns;
    private CancellationTokenSource? _ocrCancellation;
    private (ImageDocument Doc, DetectionMode Mode, int Threshold)? _ocrKey;
    private TextOrientationResult? _ocrResult;
    private PreviewFrame? _frame;
    private IPointer? _dragPointer;
    private Point _dragStart;
    private int _dragStartX, _dragStartY;
    private double _viewScale, _viewLeft, _viewTop;
    private double _dragScale, _dragAnchorX, _dragAnchorY;
    private bool _busy, _previewRunning, _settingControls, _closeRequested;
    private long _revision, _renderedRevision = -1, _failedRevision = -1;
    private ProcessingSettings? _renderedSettings;
    private OffsetLimits? _offsetLimits;
    private string? _offsetNotice;
    private readonly DispatcherTimer _previewTimer = new() { Interval = TimeSpan.FromMilliseconds(60) };
    private string _theme = "System";
    private static readonly FilePickerFileType ScanFiles = new("Сканы JPEG / PNG / TIFF")
    { Patterns = new[] { "*.jpg", "*.jpeg", "*.png", "*.tif", "*.tiff", "*.JPG", "*.JPEG", "*.PNG", "*.TIF", "*.TIFF" } };
    private static readonly FilePickerFileType PngFile = new("PNG") { Patterns = new[] { "*.png" } };
    private static readonly FilePickerFileType TiffFile = new("TIFF") { Patterns = new[] { "*.tiff", "*.tif" } };
    private T Get<T>(string name) where T : Control => this.FindControl<T>(name)!;
    private void Status(string text) => Get<TextBlock>("StatusText").Text = text;

    public MainWindow()
    {
        InitializeComponent();
        // Подписка после создания элементов: не реагируем на начальную разметку.
        Get<ComboBox>("ModeBox").SelectionChanged += (_, _) =>
        {
            if (!_settingControls) Get<TextBlock>("ThresholdInfo").Text = "Порог: вычисляется…";
            DetectionChanged();
        };
        Get<ComboBox>("BackgroundBox").SelectionChanged += (_, _) => SettingsChanged();
        Get<NumericUpDown>("ThresholdBox").ValueChanged += (_, _) => DetectionChanged();
        Get<NumericUpDown>("MarginBox").ValueChanged += (_, _) => SettingsChanged();
        foreach (var name in new[] { "AlignBox", "CenterBox", "CropBox", "ContourBox" })
            Get<CheckBox>(name).IsCheckedChanged += (_, _) => SettingsChanged();
        foreach (var name in new[] { "AngleSlider", "XSlider", "YSlider" })
            Get<Slider>(name).ValueChanged += (_, _) => SettingsChanged();
        var viewport = Get<Canvas>("ResultViewport");
        viewport.SizeChanged += (_, _) => LayoutResult();
        viewport.PointerPressed += ResultPressed;
        viewport.PointerMoved += ResultMoved;
        viewport.PointerReleased += ResultReleased;
        viewport.PointerCaptureLost += ResultCaptureLost;
        _previewTimer.Tick += PreviewTick;
        UpdateControls();
        async void OpenStartupImage(object? sender, EventArgs args)
        {
            Opened -= OpenStartupImage;
            try { _theme = Preferences.Load(); ApplyTheme(); }
            catch (Exception ex) { Status("Настройки темы: " + ex.Message); }
            if (Program.StartupPath is string path) await RunAsync(() => OpenPathAsync(path));
        }
        Opened += OpenStartupImage;
        Closing += (_, e) =>
        {
            if (!_busy && !_previewRunning) return;
            e.Cancel = true;
            _closeRequested = true;
            _previewTimer.Stop();
            Status("Окно закроется после завершения текущей операции.");
        };
        Closed += (_, _) =>
        {
            CancelOrientation();
            _previewTimer.Stop();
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
            var field = Get<NumericUpDown>(name);
            decimal value = field.Value ?? (name == "ThresholdBox" && Get<ComboBox>("ModeBox").SelectedIndex == 0
                ? 235m : name == "MarginBox" && Get<CheckBox>("CropBox").IsChecked != true
                    ? 0m : throw new ArgumentException("Введите число."));
            if (value != decimal.Truncate(value)) throw new ArgumentException("Введите целое число.");
            return checked((int)value);
        }
        bool Checked(string name) => Get<CheckBox>(name).IsChecked == true;
        var settings = new ProcessingSettings
        {
            Mode = Get<ComboBox>("ModeBox").SelectedIndex == 1 ? DetectionMode.Manual : DetectionMode.Automatic,
            Threshold = ReadInt("ThresholdBox"), Margin = ReadInt("MarginBox"),
            Align = Checked("AlignBox"), Center = Checked("CenterBox"), Crop = Checked("CropBox"),
            ShowContour = Checked("ContourBox"), QuarterTurns = _quarterTurns,
            TextQuarterTurns = _textQuarterTurns,
            ManualAngle = SliderInt("AngleSlider"), OffsetX = SliderInt("XSlider"), OffsetY = SliderInt("YSlider"),
            Background = (BackgroundMode)Get<ComboBox>("BackgroundBox").SelectedIndex
        };
        settings.Validate();
        return settings;
    }

    private int SliderInt(string name) => (int)Math.Round(Get<Slider>(name).Value);

    private void UpdateControls()
    {
        Get<NumericUpDown>("ThresholdBox").IsEnabled = Get<ComboBox>("ModeBox").SelectedIndex == 1;
        Get<NumericUpDown>("MarginBox").IsEnabled = Get<CheckBox>("CropBox").IsChecked == true;
        Get<TextBlock>("RotationText").Text = $"Шаговый поворот: {_quarterTurns * 90}°";
        Get<TextBlock>("AngleText").Text = $"Доп. угол: {SliderInt("AngleSlider")}°";
        Get<TextBlock>("XText").Text = $"Смещение X: {SliderInt("XSlider")} px";
        Get<TextBlock>("YText").Text = $"Смещение Y: {SliderInt("YSlider")} px (+ вверх)";
        bool crop = Get<CheckBox>("CropBox").IsChecked == true;
        bool centered = Get<CheckBox>("CenterBox").IsChecked == true;
        Get<Slider>("XSlider").IsEnabled = !crop && !centered;
        Get<Slider>("YSlider").IsEnabled = !crop && !centered;
        Get<Button>("ResetOffsetButton").IsEnabled = !crop && !centered;
        Get<TextBlock>("CropHint").Text = centered
            ? "Объект закреплён в центре. Сними галочку «Центрировать», чтобы переместить его."
            : crop
            ? "Обрезка следует за объектом. Перетаскивание отключит обрезку."
            : "Перетащи объект мышью. Y: плюс вверх, минус вниз.";
    }

    private void ApplySettings(ProcessingSettings s)
    {
        _settingControls = true;
        try
        {
            Get<ComboBox>("ModeBox").SelectedIndex = s.Mode == DetectionMode.Manual ? 1 : 0;
            Get<NumericUpDown>("ThresholdBox").Value = s.Threshold;
            Get<NumericUpDown>("MarginBox").Value = s.Margin;
            Get<CheckBox>("AlignBox").IsChecked = s.Align;
            Get<CheckBox>("CenterBox").IsChecked = s.Center;
            Get<CheckBox>("CropBox").IsChecked = s.Crop;
            Get<CheckBox>("ContourBox").IsChecked = s.ShowContour;
            Get<ComboBox>("BackgroundBox").SelectedIndex = (int)s.Background;
            _quarterTurns = s.QuarterTurns;
            _textQuarterTurns = s.TextQuarterTurns;
            Get<Slider>("AngleSlider").Value = s.ManualAngle;
            SetOffsets(s, _offsetLimits);
        }
        finally { _settingControls = false; }
        UpdateControls();
    }

    private void SetOffsets(ProcessingSettings s, OffsetLimits? limits)
    {
        const int limit = ProcessingSettings.MaxOffset;
        if (s.Center)
        {
            s = s with { OffsetX = 0, OffsetY = 0 };
            limits = new OffsetLimits(0, 0, 0, 0);
        }
        void Set(string name, int min, int max, int value)
        {
            var slider = Get<Slider>(name);
            slider.Minimum = -limit;
            slider.Maximum = limit;
            slider.Value = value;
            slider.Minimum = min;
            slider.Maximum = max;
        }
        Set("XSlider", limits?.MinOffsetX ?? -limit, limits?.MaxOffsetX ?? limit, s.OffsetX);
        Set("YSlider", limits?.MinOffsetY ?? -limit, limits?.MaxOffsetY ?? limit, s.OffsetY);
    }

    private void SetSettings(ProcessingSettings s)
    {
        _offsetLimits = null;
        ApplySettings(s);
        SettingsChanged();
    }

    private void NoteOffsetCorrection(ProcessingSettings before, ProcessingSettings after)
    {
        if (before.OffsetX == after.OffsetX && before.OffsetY == after.OffsetY) return;
        _offsetNotice = $"Предел холста: смещение ограничено до X={after.OffsetX}, Y={after.OffsetY} px.";
        Status(_offsetNotice);
    }

    private void SettingsChanged()
    {
        if (_settingControls) return;
        _revision++;
        if (Get<CheckBox>("CenterBox").IsChecked == true)
        {
            if (_dragPointer is not null) EndDrag();
            _settingControls = true;
            try { SetOffsets(new ProcessingSettings(), null); }
            finally { _settingControls = false; }
        }
        try
        {
            if (_document is { } doc && _frame is { } frame && _renderedSettings is { } rendered)
            {
                var requested = ReadSettings();
                if (requested.Mode == rendered.Mode &&
                    (requested.Mode == DetectionMode.Automatic || requested.Threshold == rendered.Threshold))
                {
                    var (safe, limits) = GeometryPlan.ConstrainOffsets(doc.Width, doc.Height, frame.Contour, requested);
                    NoteOffsetCorrection(requested, safe);
                    _offsetLimits = limits;
                    _settingControls = true;
                    try { SetOffsets(safe, limits); }
                    finally { _settingControls = false; }
                }
            }
        }
        catch (ArgumentException)
        {
            // A numeric input can be temporarily empty while the user edits it.
        }
        catch (InvalidOperationException ex)
        {
            RejectPreview(ex.Message);
        }
        UpdateControls();
        SchedulePreview();
    }

    private void RejectPreview(string message)
    {
        _offsetNotice = null;
        if (_renderedSettings is { } settings)
        {
            _offsetLimits = _frame is { } frame && _document is { } doc
                ? GeometryPlan.ConstrainOffsets(doc.Width, doc.Height, frame.Contour, settings).Limits : null;
            ApplySettings(settings);
            _renderedRevision = _revision;
        }
        _failedRevision = _revision;
        Status("Изменение отклонено: " + message);
    }

    private void SchedulePreview()
    {
        // Coalescing: не перезапускаем таймер при каждом движении ползунка.
        if (!_closeRequested && _document is not null && !_busy && !_previewRunning &&
            _revision != _renderedRevision && _revision != _failedRevision && !_previewTimer.IsEnabled)
            _previewTimer.Start();
    }

    private async void PreviewTick(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
        if (_closeRequested || _busy || _previewRunning || _document is null || (_revision == _renderedRevision || _revision == _failedRevision)) return;
        _previewRunning = true;
        // Настройки остаются доступны, но открыть другой файл/экспортировать нельзя до конца задачи.
        Get<WrapPanel>("Toolbar").IsEnabled = false;
        long revision = _revision;
        try { await RefreshAsync(); }
        catch (Exception ex)
        {
            if (revision == _revision)
            {
                RejectPreview(ex.Message);
                if (_renderedSettings is { Align: true, TextQuarterTurns: null } previous && _ocrResult is not null)
                {
                    _ocrResult = new TextOrientationResult(null, "Поворот по тексту превышает допустимый размер холста", []);
                    ApplySettings(previous with { TextQuarterTurns = 0 });
                    _renderedSettings = previous with { TextQuarterTurns = 0 };
                }
            }
        }
        finally
        {
            _previewRunning = false;
            Get<WrapPanel>("Toolbar").IsEnabled = true;
            FinishOperation();
        }
    }

    private ImageDocument Doc() => _document ?? throw new InvalidOperationException("Сначала открой скан.");

    private async Task RunAsync(Func<Task> operation)
    {
        if (_closeRequested || _busy || _previewRunning || _dragPointer is not null) return;
        _previewTimer.Stop();
        _busy = true;
        Get<WrapPanel>("Toolbar").IsEnabled = false;
        Get<StackPanel>("EffectsPanel").IsEnabled = false;
        Status("Выполняется операция…");
        try { await operation(); }
        catch (Exception ex) { Status("Ошибка: " + ex.Message); }
        finally
        {
            Get<WrapPanel>("Toolbar").IsEnabled = true;
            Get<StackPanel>("EffectsPanel").IsEnabled = true;
            _busy = false;
            FinishOperation();
        }
    }

    private void FinishOperation()
    {
        if (_closeRequested) Close();
        else SchedulePreview();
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

    private void DetectionChanged()
    {
        if (_settingControls) return;
        CancelOrientation();
        _textQuarterTurns = null;
        SettingsChanged();
    }

    private void CancelOrientation()
    {
        _ocrCancellation?.Cancel();
        _ocrCancellation = null;
        _ocrKey = null;
        _ocrResult = null;
    }

    private async Task RecognizeOrientationAsync(TextOrientationInput input,
        (ImageDocument Doc, DetectionMode Mode, int Threshold) key)
    {
        using var cancellation = new CancellationTokenSource();
        _ocrCancellation = cancellation;
        _ocrKey = key;
        try
        {
            var result = await input.RecognizeAsync(cancellation.Token);
            if (cancellation.IsCancellationRequested || _closeRequested) return;
            _ocrResult = result;
            SettingsChanged();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (cancellation.IsCancellationRequested || _closeRequested) return;
            _ocrResult = new TextOrientationResult(null, "Ошибка OCR: " + ex.Message, []);
            SettingsChanged();
        }
        finally
        {
            if (ReferenceEquals(_ocrCancellation, cancellation)) _ocrCancellation = null;
        }
    }

    private string OrientationStatus(ProcessingSettings settings)
    {
        if (!settings.Align) return "Автовыравнивание выключено";
        if (settings.TextQuarterTurns is null) return "Определяется ориентация текста…";
        return _ocrResult?.Message ?? $"Сохранённый поворот содержимого: {settings.TextQuarterTurns * 90}°";
    }

    private async Task RefreshAsync()
    {
        var doc = Doc(); var settings = ReadSettings();
        var key = (doc, settings.Mode, settings.Mode == DetectionMode.Manual ? settings.Threshold : 0);
        if (_ocrKey != key) CancelOrientation();
        var oriented = settings.Align && settings.TextQuarterTurns is null && _ocrResult is { } ocr
            ? settings with { TextQuarterTurns = ocr.QuarterTurns ?? 0 } : settings;
        bool needsOcr = oriented.Align && oriented.TextQuarterTurns is null && _ocrCancellation is null;
        long revision = _revision;
        var (result, safe, limits, input) = await Task.Run(() =>
        {
            var contour = _processor.Analyze(doc, oriented);
            if (contour is null)
                return (_processor.Preview(doc, oriented), oriented, (OffsetLimits?)null, (TextOrientationInput?)null);
            var valid = GeometryPlan.ConstrainOffsets(doc.Width, doc.Height, contour, oriented);
            var input = needsOcr ? _processor.PrepareTextOrientation(doc, oriented) : null;
            return (_processor.Preview(doc, valid.Settings), valid.Settings, (OffsetLimits?)valid.Limits, input);
        });
        if (!ReferenceEquals(doc, _document) || revision != _revision) return;
        if (result.Frame is null && _frame is not null)
        {
            RejectPreview(result.Status);
            return;
        }
        NoteOffsetCorrection(settings, safe);
        _offsetLimits = limits;
        ApplySettings(safe);
        ReplaceImage("OriginalImage", ref _originalBitmap, result.OriginalPng);
        ReplaceImage("ResultImage", ref _resultBitmap, result.ResultPng);
        _frame = result.Frame;
        _renderedSettings = safe;
        LayoutResult();
        Get<TextBlock>("ThresholdInfo").Text = result.Frame is null ? "Порог не выбран" : $"Порог использован: {result.Threshold:F0}";
        string status = result.Frame is null ? result.Status : result.Status + " · " + OrientationStatus(safe);
        Status(_offsetNotice is null ? status : status + " · " + _offsetNotice);
        _offsetNotice = null;
        _failedRevision = -1;
        _renderedRevision = revision;
        if (input is not null && _ocrCancellation is null && _ocrResult is null)
            _ = RecognizeOrientationAsync(input, key);
    }

    private async Task OpenPathAsync(string path)
    {
        CancelOrientation();
        var next = await Task.Run(() => ImageDocument.Open(path));
        _document?.Dispose(); _document = next;
        Title = "ScanAligner — " + Path.GetFileName(path);
        _frame = null;
        _renderedSettings = null;
        _offsetNotice = null;
        SetSettings(new ProcessingSettings());
        try { await RefreshAsync(); }
        catch (Exception ex) { RejectPreview(ex.Message); }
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
        RequireOrientation(s);
        await Task.Run(() => StateStore.Save(doc, s));
        Status("Сохранено: " + StateStore.PathFor(doc));
    }

    private async Task LoadAsync()
    {
        var doc = Doc();
        var saved = await Task.Run(() => StateStore.Load(doc));
        CancelOrientation();
        SetSettings(saved);
        if (_failedRevision == _revision) return;
        try { await RefreshAsync(); }
        catch (Exception ex) { RejectPreview(ex.Message); }
    }

    private async Task ExportAsync()
    {
        if (_frame is null || _renderedRevision != _revision)
            throw new InvalidOperationException("Дождись актуального предпросмотра.");
        var doc = Doc(); var s = ReadSettings();
        RequireOrientation(s);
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
        if (_frame is null || _renderedRevision != _revision)
            throw new InvalidOperationException("Дождись актуального предпросмотра.");
        var doc = Doc(); var s = ReadSettings();
        RequireOrientation(s);
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard ?? throw new InvalidOperationException("Буфер недоступен.");
        var png = await Task.Run(() => _processor.ClipboardPng(doc, s));
        var bitmap = BitmapFrom(png);
        try { await clipboard.SetBitmapAsync(bitmap); }
        catch { bitmap.Dispose(); throw; }
        _clipboardBitmap?.Dispose(); _clipboardBitmap = bitmap;
        await RefreshAsync();
        Status(doc.Is16Bit ? "Скопировано в 8-битный буфер. Для 16 бит используй экспорт файла." : "Полноразмерное изображение скопировано.");
    }

    private Task RotateAsync(int delta)
    {
        if (_document is null) return Task.CompletedTask;
        _quarterTurns = (_quarterTurns + delta + 4) % 4;
        SettingsChanged();
        return Task.CompletedTask;
    }

    private void ResetOffsetsClicked(object? sender, RoutedEventArgs e)
    {
        SetSettings(ReadSettings() with { OffsetX = 0, OffsetY = 0 });
    }

    private void RequireOrientation(ProcessingSettings settings)
    {
        if (_frame is not null && settings.Align && settings.TextQuarterTurns is null)
            throw new InvalidOperationException("Дождись определения ориентации текста.");
    }

    private void AutoAlignClicked(object? sender, RoutedEventArgs e)
    {
        if (_closeRequested || _busy || _dragPointer is not null || _document is null) return;
        try
        {
            SetSettings(ReadSettings() with
            {
                Align = true, TextQuarterTurns = null, ManualAngle = 0, QuarterTurns = 0
            });
        }
        catch (ArgumentException ex) { Status(ex.Message); }
    }

    private void LayoutResult()
    {
        if (_frame is null || _resultBitmap is null) { _viewScale = 0; return; }
        var viewport = Get<Canvas>("ResultViewport");
        var image = Get<Image>("ResultImage");
        var p = _frame.Plan;
        if (viewport.Bounds.Width <= 0 || viewport.Bounds.Height <= 0) return;
        if (_dragPointer is not null)
        {
            // Во время жеста масштаб и начало мировой системы фиксированы.
            _viewScale = _dragScale;
            _viewLeft = _dragAnchorX + p.OriginX * _viewScale;
            _viewTop = _dragAnchorY + p.OriginY * _viewScale;
        }
        else
        {
            double centerX = p.Width / 2.0, centerY = p.Height / 2.0;
            if (_renderedSettings?.Center == true)
            {
                var center = _frame.Contour.Center;
                centerX = p.C * center.X + p.S * center.Y + p.Tx + 0.5;
                centerY = -p.S * center.X + p.C * center.Y + p.Ty + 0.5;
            }
            _viewScale = Math.Min(
                viewport.Bounds.Width / (2 * Math.Max(centerX, p.Width - centerX)),
                viewport.Bounds.Height / (2 * Math.Max(centerY, p.Height - centerY)));
            _viewLeft = viewport.Bounds.Width / 2 - centerX * _viewScale;
            _viewTop = viewport.Bounds.Height / 2 - centerY * _viewScale;
        }
        image.Width = p.Width * _viewScale;
        image.Height = p.Height * _viewScale;
        Canvas.SetLeft(image, _viewLeft);
        Canvas.SetTop(image, _viewTop);
    }

    private void ResultPressed(object? sender, PointerPressedEventArgs e)
    {
        var viewport = Get<Canvas>("ResultViewport");
        if (_busy || _dragPointer is not null || _frame is null ||
            Get<CheckBox>("CenterBox").IsChecked == true ||
            _renderedRevision != _revision || _viewScale <= 0 ||
            !e.GetCurrentPoint(viewport).Properties.IsLeftButtonPressed) return;
        var mouse = e.GetPosition(viewport);
        double x = (mouse.X - _viewLeft) / _viewScale - 0.5;
        double y = (mouse.Y - _viewTop) / _viewScale - 0.5;
        if (!_frame.Contains(x, y)) return;
        _dragStart = mouse;
        _dragStartX = SliderInt("XSlider");
        _dragStartY = SliderInt("YSlider");
        _dragScale = _viewScale;
        _dragAnchorX = _viewLeft - _frame.Plan.OriginX * _dragScale;
        _dragAnchorY = _viewTop - _frame.Plan.OriginY * _dragScale;
        _dragPointer = e.Pointer;
        e.Pointer.Capture(viewport);
        if (Get<CheckBox>("CropBox").IsChecked == true)
        {
            Get<CheckBox>("CropBox").IsChecked = false;
            if (Get<CheckBox>("CropBox").IsChecked == true)
            {
                EndDrag();
                return;
            }
            _dragStartX = SliderInt("XSlider");
            _dragStartY = SliderInt("YSlider");
        }
        e.Handled = true;
    }

    private void MoveDrag(Point mouse)
    {
        if (_frame is null || _document is not { } doc ||
            Get<CheckBox>("CenterBox").IsChecked == true) return;
        const int limit = ProcessingSettings.MaxOffset;
        int Offset(double value) => (int)Math.Round(Math.Clamp(value, -limit, limit));
        ProcessingSettings current;
        try { current = ReadSettings(); }
        catch (ArgumentException) { return; }
        var requested = current with
        {
            OffsetX = Offset(_dragStartX + (mouse.X - _dragStart.X) / _dragScale),
            OffsetY = Offset(_dragStartY - (mouse.Y - _dragStart.Y) / _dragScale)
        };
        var (safe, limits) = GeometryPlan.ConstrainOffsets(doc.Width, doc.Height,
            _frame.Contour, requested, _dragStartX, _dragStartY);
        NoteOffsetCorrection(requested, safe);
        if (safe.OffsetX == SliderInt("XSlider") && safe.OffsetY == SliderInt("YSlider")) return;
        _offsetLimits = limits;
        _settingControls = true;
        try { SetOffsets(safe, limits); }
        finally { _settingControls = false; }
        SettingsChanged();
    }

    private void ResultMoved(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _dragPointer)) return;
        var viewport = Get<Canvas>("ResultViewport");
        if (!e.GetCurrentPoint(viewport).Properties.IsLeftButtonPressed) { EndDrag(); return; }
        MoveDrag(e.GetPosition(viewport));
        e.Handled = true;
    }

    private void ResultReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _dragPointer)) return;
        MoveDrag(e.GetPosition(Get<Canvas>("ResultViewport")));
        EndDrag(); e.Handled = true;
    }

    private void ResultCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (ReferenceEquals(e.Pointer, _dragPointer)) EndDrag();
    }

    private void EndDrag()
    {
        var pointer = _dragPointer;
        _dragPointer = null; // до Capture(null), чтобы не вызвать рекурсию
        pointer?.Capture(null);
        LayoutResult();
        SchedulePreview();
    }

    private void ApplyTheme()
    {
        Application.Current!.RequestedThemeVariant = _theme switch
        { "Dark" => ThemeVariant.Dark, "Light" => ThemeVariant.Light, _ => ThemeVariant.Default };
    }

    private Task ChangeThemeAsync()
    {
        _theme = _theme switch { "System" => "Light", "Light" => "Dark", _ => "System" };
        ApplyTheme(); Preferences.Save(_theme); Status("Тема: " + _theme);
        return Task.CompletedTask;
    }

    private Task HelpAsync()
    {
        var dialog = new Window
        {
            Title = "ScanAligner — справка", Width = 690, Height = 490,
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
    private async void LeftClicked(object? s, RoutedEventArgs e) => await RotateAsync(-1);
    private async void RightClicked(object? s, RoutedEventArgs e) => await RotateAsync(1);
    private void ResetClicked(object? s, RoutedEventArgs e) => SetSettings(new ProcessingSettings());

    private async void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_closeRequested || _busy || _previewRunning || _dragPointer is not null) return;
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
