using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using OpenCvSharp;

namespace ScanAligner.Core;

public sealed record TextOrientationResult(int? QuarterTurns, string Message, IReadOnlyList<double> Scores);

public sealed class TextOrientationInput
{
    private readonly byte[][] _preview;
    private readonly byte[][]? _detailed;

    internal TextOrientationInput(ImageDocument doc, ContourResult contour)
    {
        var settings = new ProcessingSettings { Crop = true, Background = BackgroundMode.White };
        var plan = GeometryPlan.Create(doc.Width, doc.Height, contour, settings);
        using var preview = SubjectRenderer.Render(doc, contour, plan, settings, preview: true);
        _preview = EncodeTurns(preview);

        // Sample directly from the original into a bounded, deskewed crop.
        int side = Math.Max(plan.Width, plan.Height);
        double scale = Math.Min(1, 2200.0 / side);
        if (Math.Round(side * scale) < Math.Max(preview.Width, preview.Height) * 1.25) return;
        int width = Math.Max(1, (int)Math.Round(plan.Width * scale));
        int height = Math.Max(1, (int)Math.Round(plan.Height * scale));
        using var matrix = plan.CreateMatrix(doc.Width, doc.Height, doc.Width, doc.Height, width, height);
        double white = doc.Is16Bit ? ushort.MaxValue : byte.MaxValue;
        using var crop = new Mat();
        Cv2.WarpAffine(doc.Original, crop, matrix, new Size(width, height),
            InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(white));
        using var mask = new Mat(height, width, MatType.CV_8UC1, Scalar.All(255));
        var polygon = contour.Outline.Select(p => new Point(
            ((plan.C * p.X + plan.S * p.Y + plan.Tx + .5) * width / plan.Width) - .5,
            ((-plan.S * p.X + plan.C * p.Y + plan.Ty + .5) * height / plan.Height) - .5)).ToArray();
        Cv2.FillPoly(mask, new[] { polygon }, Scalar.All(0));
        crop.SetTo(Scalar.All(white), mask);
        using var detail = ImageDocument.To8Bit(crop);
        _detailed = EncodeTurns(detail);
    }

    private static byte[][] EncodeTurns(Mat source)
    {
        using var gray = new Mat();
        if (source.Channels() == 1) source.CopyTo(gray);
        else Cv2.CvtColor(source, gray, source.Channels() == 4
            ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
        // Small scans and light lettering on dark stock benefit from this OCR-only normalization.
        if (Cv2.Mean(gray).Val0 < 120) Cv2.BitwiseNot(gray, gray);
        double scale = 1050.0 / Math.Max(gray.Width, gray.Height);
        if (scale > 1) Cv2.Resize(gray, gray, new Size(), scale, scale, InterpolationFlags.Cubic);
        using var bordered = new Mat();
        Cv2.CopyMakeBorder(gray, bordered, 12, 12, 12, 12, BorderTypes.Constant, Scalar.All(255));
        using var rotated = new Mat();
        var images = new byte[4][];
        images[0] = ScanProcessor.Png(bordered);
        foreach (var (turn, code) in new[] { (1, RotateFlags.Rotate90Clockwise), (2, RotateFlags.Rotate180),
            (3, RotateFlags.Rotate90Counterclockwise) })
        {
            Cv2.Rotate(bordered, rotated, code);
            images[turn] = ScanProcessor.Png(rotated);
        }
        return images;
    }

    public async Task<TextOrientationResult> RecognizeAsync(CancellationToken cancellationToken = default)
    {
        double[] scores = [];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(35));
        try
        {
            foreach (var images in new[] { _preview, _detailed })
            {
                if (images is null) break;
                var candidates = new Evidence[4];
                for (int turn = 0; turn < 4; turn++)
                    candidates[turn] = Score(await ReadTsvAsync(images[turn], deadline.Token).ConfigureAwait(false));
                scores = candidates.Select(candidate => candidate.Score).ToArray();
                var order = Enumerable.Range(0, 4).OrderByDescending(turn => scores[turn]).ToArray();
                var best = candidates[order[0]];
                if (best.Letters >= 9 && best.Words >= 2 &&
                    best.Score >= 6 && best.Score >= candidates[order[1]].Score * 1.35 + 1.5)
                    return new(order[0], $"Текст: поворот {order[0] * 90}°", scores);
            }
            return new(null, "Ориентация текста не определена", scores);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new(null, "Истекло время распознавания текста", scores);
        }
        catch (Win32Exception)
        {
            return new(null, "Tesseract недоступен", scores);
        }
        catch (IOException ex)
        {
            return new(null, "Ошибка Tesseract: " + ex.Message, scores);
        }
    }

    private readonly record struct Evidence(double Score, int Letters, int Words);

    private static Evidence Score(string tsv)
    {
        int letters = 0, words = 0, noise = 0;
        double weight = 0;
        var lines = new HashSet<(string Block, string Paragraph, string Line)>();
        foreach (string row in tsv.Split('\n'))
        {
            var fields = row.Split('\t', 12);
            if (fields.Length != 12 || fields[0] != "5" ||
                !double.TryParse(fields[10], CultureInfo.InvariantCulture, out double confidence)) continue;
            string word = fields[11].Trim();
            int latin = word.Count(c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z');
            int cyrillic = word.Count(c => c is >= 'А' and <= 'я' or 'Ё' or 'ё');
            int count = Math.Max(latin, cyrillic);
            if (word.Length == 0 || word.All(char.IsDigit)) continue;
            if (confidence < 45 || count < 2 || count * 4 < word.Length * 3)
            {
                noise += word.Length;
                continue;
            }
            letters += count;
            words++;
            double certainty = (confidence - 35) / 65;
            weight += Math.Min(count, 12) * certainty * certainty;
            if (confidence >= 65) lines.Add((fields[2], fields[3], fields[4]));
        }
        double clean = letters / (double)Math.Max(1, letters + noise);
        return new((weight + Math.Min(lines.Count, 8) * .5) * (.55 + .45 * clean), letters, words);
    }

    private static async Task<string> ReadTsvAsync(byte[] png, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string exe = OperatingSystem.IsMacOS() && File.Exists("/opt/homebrew/bin/tesseract")
            ? "/opt/homebrew/bin/tesseract" : "tesseract";
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in new[] { "stdin", "stdout", "-l", "rus+eng", "--psm", "11", "--dpi", "300", "tsv" })
            start.ArgumentList.Add(arg);
        start.Environment["OMP_THREAD_LIMIT"] = "1";
        using var process = Process.Start(start) ?? throw new IOException("не удалось запустить процесс.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        async Task WriteAsync()
        {
            using Stream input = process.StandardInput.BaseStream;
            await input.WriteAsync(png, token).ConfigureAwait(false);
        }
        try
        {
            await WriteAsync().ConfigureAwait(false);
            await process.WaitForExitAsync(token).ConfigureAwait(false);
            string diagnostics = await error.ConfigureAwait(false);
            // Tesseract may continue with only one language model. Treat that as unavailable.
            if (process.ExitCode != 0 || diagnostics.Contains("Failed loading language", StringComparison.Ordinal))
                throw new IOException("проверь языковые модели rus и eng (tesseract --list-langs).");
            return await output.ConfigureAwait(false);
        }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(output, error).ConfigureAwait(false);
        }
    }
}
