using System.Security.Cryptography;
using System.Text.Json.Nodes;
using OpenCvSharp;
using ScanAligner.Core;

namespace ScanAligner.App;

internal static class SelfTest
{
    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException("FAIL: " + name);
        Console.WriteLine("PASS: " + name);
    }

    public static int Run()
    {
        string dir = Path.Combine(Path.GetTempPath(), "scan-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var smoke = new Mat(10, 10, MatType.CV_8UC1, new Scalar(255));
            Check(Cv2.CountNonZero(smoke) == 100, "OpenCV native");
            string path = Path.Combine(dir, "scan.png");
            using var image = new Mat(600, 900, MatType.CV_8UC3, new Scalar(242, 242, 242));
            var rectangle = new RotatedRect(new Point2f(250, 250), new Size2f(220, 120), 12);
            var corners = rectangle.Points().Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray();
            Cv2.FillConvexPoly(image, corners, new Scalar(50, 100, 160));
            // Светлая деталь внутри объекта не должна превратиться в дырку.
            Cv2.Circle(image, new Point(250, 250), 15, new Scalar(255, 255, 255), -1);
            ScanProcessor.SaveNew(image, path);
            byte[] hash = SHA256.HashData(File.ReadAllBytes(path));
            using var doc = ImageDocument.Open(path);
            var processor = new ScanProcessor();
            var settings = new ProcessingSettings();
            var contour = processor.Analyze(doc, settings) ?? throw new Exception("Контур не найден.");
            Check(Math.Abs(contour.Angle - 12) < 2, "detected angle +12°");
            Check(Math.Abs(contour.Center.X - 250) < 4 && Math.Abs(contour.Center.Y - 250) < 4, "detected centre");
            var preview = processor.Preview(doc, settings);
            var replay = new ManualContourDetector().Detect(doc, settings with { Threshold = (int)preview.Threshold });
            Check(replay is not null && replay.Corners.SequenceEqual(contour.Corners) &&
                preview.ResultPng is not null, "selected threshold reproduces automatic boundary");
            Check(ReferenceEquals(contour, processor.Analyze(doc, settings with { ManualAngle = 15 })), "cached contour");
            var manual = processor.Preview(doc, settings with { Mode = DetectionMode.Manual, Threshold = 200 });
            Check(manual.Threshold == 200, "actual manual threshold");
            var shifted = settings with { OffsetX = 100, OffsetY = 30, ManualAngle = 25 };
            var plan = GeometryPlan.Create(doc.Width, doc.Height, contour, shifted);
            Check(Math.Abs(plan.C * contour.Center.X + plan.S * contour.Center.Y + plan.Tx - 549.5) < 1e-6, "centering + offset X");
            Check(Math.Abs(-plan.S * contour.Center.X + plan.C * contour.Center.Y + plan.Ty - 269.5) < 1e-6, "positive Y moves up");
            var fixedPlan = GeometryPlan.Create(doc.Width, doc.Height, contour,
                settings with { Align = false, Center = false, QuarterTurns = 1 });
            Check(fixedPlan.C == 0 && fixedPlan.S == -1 && fixedPlan.Width == 900 && fixedPlan.Height == 600, "90° on fixed canvas");
            // Ни один из этих поворотов не должен менять размер базового холста.
            foreach (int turns in Enumerable.Range(0, 4))
            foreach (int angle in new[] { 0, 45, -45, 180 })
            {
                var f = GeometryPlan.Create(doc.Width, doc.Height, contour,
                    settings with { QuarterTurns = turns, ManualAngle = angle });
                Check(f.Width == 900 && f.Height == 600 && f.OriginX == 0 && f.OriginY == 0,
                    $"fixed canvas {turns * 90 + angle}°");
            }
            var up = GeometryPlan.Create(doc.Width, doc.Height, contour, settings with { OffsetY = 100 });
            var down = GeometryPlan.Create(doc.Width, doc.Height, contour, settings with { OffsetY = -100 });
            Check(up.Ty < down.Ty && Math.Abs(down.Ty - up.Ty - 200) < 1e-6, "Y direction both ways");
            foreach (var (x, y) in new[] { (500, 0), (-500, 0), (0, 400), (0, -400) })
            {
                var f = GeometryPlan.Create(doc.Width, doc.Height, contour, settings with { OffsetX = x, OffsetY = y });
                var pts = contour.Corners.Select(p => (X: f.C * p.X + f.S * p.Y + f.Tx,
                    Y: -f.S * p.X + f.C * p.Y + f.Ty)).ToArray();
                Check(pts.Min(p => p.X) >= -0.5 && pts.Min(p => p.Y) >= -0.5 &&
                    pts.Max(p => p.X) <= f.Width - 0.5 && pts.Max(p => p.Y) <= f.Height - 0.5, "expanded canvas contains object");
                Check(x == 500 ? f.Width - 1 - pts.Max(p => p.X) >= 15 - 1e-6 && f.OriginX == 0 && f.Height == 600 :
                    x == -500 ? pts.Min(p => p.X) >= 15 - 1e-6 && f.OriginX < 0 && f.Height == 600 :
                    y == 400 ? pts.Min(p => p.Y) >= 15 - 1e-6 && f.OriginY < 0 && f.Width == 900 :
                    f.Height - 1 - pts.Max(p => p.Y) >= 15 - 1e-6 && f.OriginY == 0 && f.Width == 900, "one-sided padding 15");
            }
            var restored = GeometryPlan.Create(doc.Width, doc.Height, contour, settings);
            Check(restored.Width == 900 && restored.Height == 600, "no accumulated expansion");
            CheckTextOrientation(dir);
            CheckPaperEdges(dir);
            var frame = processor.Preview(doc, shifted).Frame!;
            Check(frame.Contains(549.5, 269.5) && !frame.Contains(0, 0), "hit test object vs background");
            var visible = shifted with { ShowContour = true, Background = BackgroundMode.Transparent };
            var hidden = visible with { ShowContour = false };
            var marked = processor.Preview(doc, visible);
            var plain = processor.Preview(doc, hidden);
            using var markedResult = Cv2.ImDecode(marked.ResultPng!, ImreadModes.Unchanged);
            var cross = markedResult.At<Vec4b>((int)Math.Round(269.5), (int)Math.Round(549.5));
            Check(cross.Item0 == 255 && cross.Item1 == 100 && cross.Item2 == 0 && cross.Item3 == 255,
                "result cross at shifted centre on transparent background");
            Check(!marked.OriginalPng.SequenceEqual(plain.OriginalPng) &&
                !marked.ResultPng!.SequenceEqual(plain.ResultPng!), "contour toggle updates both previews");
            Check(processor.ClipboardPng(doc, visible).SequenceEqual(processor.ClipboardPng(doc, hidden)),
                "clipboard independent of preview overlays");
            var crop = settings with { Crop = true };
            var a = GeometryPlan.Create(doc.Width, doc.Height, contour, crop);
            var b = GeometryPlan.Create(doc.Width, doc.Height, contour, crop with { Margin = 10 });
            var smaller = GeometryPlan.Create(doc.Width, doc.Height, contour, crop with { Margin = -10 });
            Check(b.Width == a.Width + 20 && b.Height == a.Height + 20 && smaller.Width == a.Width - 20, "crop margin ±10 px");
            var cropMoved = GeometryPlan.Create(doc.Width, doc.Height, contour, crop with { OffsetX = 100, OffsetY = 30 });
            Check(a.Width == cropMoved.Width && a.Height == cropMoved.Height &&
                Math.Abs(a.Tx - cropMoved.Tx) < 1e-6 && Math.Abs(a.Ty - cropMoved.Ty) < 1e-6, "crop follows object by design");
            bool invalidCrop = false;
            try { _ = GeometryPlan.Create(doc.Width, doc.Height, contour, crop with { Margin = -10000 }); }
            catch (InvalidOperationException) { invalidCrop = true; }
            Check(invalidCrop, "invalid crop refused");
            using var full = processor.RenderFull(doc, shifted);
            Check(full.Cols == 900 && full.Rows == 600, "fixed canvas dimensions");
            using var blue = new Mat();
            Cv2.ExtractChannel(full, blue, 0);
            Check(blue.At<byte>(0, 0) == 242 && blue.At<byte>(599, 899) == 242 && blue.At<byte>(250, 250) == 242, "static background; no old object");
            Check(blue.At<byte>(270, 550) > 245 && blue.At<byte>(270, 590) < 100, "white detail retained and object moved");
            using var white = processor.RenderFull(doc, shifted with { Background = BackgroundMode.White });
            Cv2.ExtractChannel(white, blue, 0);
            Check(blue.At<byte>(0, 0) == 255, "white background");
            using var transparent = processor.RenderFull(doc, shifted with { Background = BackgroundMode.Transparent });
            using var alpha = new Mat();
            Cv2.ExtractChannel(transparent, alpha, 3);
            Check(transparent.Type() == MatType.CV_8UC4 && alpha.At<byte>(0, 0) == 0 && alpha.At<byte>(270, 550) == 255, "transparent background and filled mask");
            var saved = shifted with { QuarterTurns = 3, Margin = 10, Background = BackgroundMode.Transparent, TextQuarterTurns = 2 };
            StateStore.Save(doc, saved);
            Check(StateStore.Load(doc) == saved, "JSON v4 round-trip");
            var node = JsonNode.Parse(File.ReadAllText(StateStore.PathFor(doc)))!.AsObject();
            node["Version"] = 2;
            node["Settings"]!["OffsetY"] = -30;
            File.WriteAllText(StateStore.PathFor(doc), node.ToJsonString());
            Check(StateStore.Load(doc) == (saved with { TextQuarterTurns = 0 }), "JSON v2 Y migration");
            node["Version"] = 1;
            var oldSettings = node["Settings"]!.AsObject();
            foreach (string key in new[] { "ManualAngle", "OffsetX", "OffsetY", "Background" }) oldSettings.Remove(key);
            File.WriteAllText(StateStore.PathFor(doc), node.ToJsonString());
            Check(StateStore.Load(doc) == (saved with { ManualAngle = 0, OffsetX = 0, OffsetY = 0, Background = BackgroundMode.ScanColor, TextQuarterTurns = 0 }), "JSON v1 defaults");
            string output = Path.Combine(dir, "result.png");
            processor.Export(doc, shifted, output);
            using var reread = Cv2.ImRead(output, ImreadModes.Unchanged);
            Check(Cv2.Norm(full, reread, NormTypes.INF) == 0, "PNG lossless encoding");
            bool rejected = false;
            try { processor.Export(doc, shifted, path); } catch (IOException) { rejected = true; }
            Check(rejected && hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))), "source unchanged; overwrite refused");
            using var deep = new Mat(120, 160, MatType.CV_16UC1, new Scalar(62000));
            Cv2.Rectangle(deep, new Rect(30, 30, 90, 60), new Scalar(20000), -1);
            string tiff = Path.Combine(dir, "deep.tiff");
            ScanProcessor.SaveNew(deep, tiff);
            using var deepDoc = ImageDocument.Open(tiff);
            using var deepResult = processor.RenderFull(deepDoc, settings with { Background = BackgroundMode.Transparent });
            Cv2.ExtractChannel(deepResult, alpha, 3);
            Check(deepResult.Type() == MatType.CV_16UC4 && alpha.At<ushort>(0, 0) == 0 && alpha.At<ushort>(60, 80) == 65535, "16-bit transparent output");
            string deepOutput = Path.Combine(dir, "deep-result.tiff");
            ScanProcessor.SaveNew(deepResult, deepOutput);
            using var decoded = Cv2.ImRead(deepOutput, ImreadModes.Unchanged);
            Check(decoded.Type() == deepResult.Type() && Cv2.Norm(deepResult, decoded, NormTypes.INF) == 0, "16-bit TIFF round-trip");
            string blankPath = Path.Combine(dir, "blank.png");
            using var blank = new Mat(100, 100, MatType.CV_8UC1, new Scalar(245));
            ScanProcessor.SaveNew(blank, blankPath);
            using var blankDoc = ImageDocument.Open(blankPath);
            Check(processor.Preview(blankDoc, settings).ResultPng is null, "blank scan rejected");
            string pairPath = Path.Combine(dir, "pair.png");
            using var pair = new Mat(180, 320, MatType.CV_8UC1, new Scalar(245));
            foreach (int x in new[] { 30, 190 })
                Cv2.Rectangle(pair, new Rect(x, 40, 100, 80), new Scalar(60), -1);
            ScanProcessor.SaveNew(pair, pairPath);
            using var pairDoc = ImageDocument.Open(pairPath);
            Check(processor.Preview(pairDoc, settings).ResultPng is null, "ambiguous equal objects rejected");

            string dimPath = Path.Combine(dir, "dim.png");
            using var dim = new Mat(180, 320, MatType.CV_8UC1, new Scalar(180));
            Cv2.Rectangle(dim, new Rect(45, 50, 180, 80), new Scalar(170), -1);
            ScanProcessor.SaveNew(dim, dimPath);
            using var dimDoc = ImageDocument.Open(dimPath);
            var adaptive = processor.Preview(dimDoc, settings);
            Check(adaptive.ResultPng is not null && adaptive.Threshold >= 170 && adaptive.Threshold < 180,
                "adaptive search finds pale object below starting range");
            CheckOffsetLimits(dir, doc, contour, settings);
            Console.WriteLine("SELF-TEST OK");
            return 0;
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    private static void CheckPaperEdges(string dir)
    {
        string path = Path.Combine(dir, "edge-refinement.png");
        using var scan = new Mat(1300, 1900, MatType.CV_8UC3, Scalar.All(245));
        var rectangle = new RotatedRect(new Point2f(950, 650), new Size2f(1050, 640), 13);
        var expected = rectangle.Points();
        Point[] Polygon(RotatedRect shape) => shape.Points()
            .Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray();
        var shadow = rectangle;
        shadow.Size = new Size2f(1068, 658);
        Cv2.FillConvexPoly(scan, Polygon(shadow), Scalar.All(238));
        Cv2.FillConvexPoly(scan, Polygon(rectangle), new Scalar(220, 228, 234));
        var edge = expected[0] * .7 + expected[1] * .3;
        var patch = edge * .982 + rectangle.Center * .018;
        Cv2.Circle(scan, new Point((int)Math.Round(patch.X), (int)Math.Round(patch.Y)), 4, Scalar.All(250), -1);
        ScanProcessor.SaveNew(scan, path);
        using var doc = ImageDocument.Open(path);
        var processor = new ScanProcessor();
        var settings = new ProcessingSettings { Crop = true, Background = BackgroundMode.Transparent };
        var contour = processor.Analyze(doc, settings) ?? throw new Exception("Missing pale paper contour");
        Check(contour.Outline.Length == 4 && expected.All(p => contour.Outline.Min(c =>
            Math.Sqrt(Math.Pow(c.X - p.X, 2) + Math.Pow(c.Y - p.Y, 2))) < 4),
            "physical paper corners exclude the synthetic shadow");
        Check(Math.Abs(contour.Angle - 13) < .2, "deskew angle agrees with fitted sides");
        var rotated = settings with { ManualAngle = 27 };
        var preview = processor.Preview(doc, rotated);
        var frame = preview.Frame!;
        var plan = frame.Plan;
        Check(ReferenceEquals(contour, frame.Contour), "corner refinement cached after rotation");
        using var rendered = processor.RenderFull(doc, rotated);
        int x = (int)Math.Round(plan.C * patch.X + plan.S * patch.Y + plan.Tx);
        int y = (int)Math.Round(-plan.S * patch.X + plan.C * patch.Y + plan.Ty);
        var pixel = rendered.At<Vec4b>(y, x);
        Check(pixel.Item3 == 255 && pixel.Item0 > 245, "near-edge light detail kept after crop and rotation");
        using var overlay = Cv2.ImDecode(preview.ResultPng!, ImreadModes.Unchanged);
        var side = (contour.Outline[0] + contour.Outline[1]) * .5;
        int screenX = (int)Math.Round((plan.C * side.X + plan.S * side.Y + plan.Tx + .5) *
            overlay.Width / plan.Width - .5);
        int screenY = (int)Math.Round((-plan.S * side.X + plan.C * side.Y + plan.Ty + .5) *
            overlay.Height / plan.Height - .5);
        bool blue = false;
        int bottom = Math.Min(overlay.Height - 1, screenY + 2);
        int right = Math.Min(overlay.Width - 1, screenX + 2);
        for (int row = Math.Max(0, screenY - 2); row <= bottom; row++)
        for (int col = Math.Max(0, screenX - 2); col <= right; col++)
        {
            var ink = overlay.At<Vec4b>(row, col);
            blue |= ink.Item0 > 210 && ink.Item1 < 150 && ink.Item2 < 100;
        }
        Check(blue, "blue overlay follows the refined edge after rotation");

        string irregularPath = Path.Combine(dir, "irregular-outline.png");
        scan.SetTo(Scalar.All(245));
        Point[] irregular = [new(400, 345), new(1400, 345), new(1400, 590),
            new(790, 590), new(790, 950), new(400, 950)];
        Cv2.FillPoly(scan, new[] { irregular }, new Scalar(55, 85, 110));
        ScanProcessor.SaveNew(scan, irregularPath);
        using var irregularDoc = ImageDocument.Open(irregularPath);
        var preventCenter = settings with { Align = false, Center = false, Crop = false };
        var irregularFrame = processor.Preview(irregularDoc, preventCenter).Frame!;
        using var irregularRender = processor.RenderFull(irregularDoc, preventCenter);
        Check(irregularFrame.Contour.Outline.Length > 4 && !irregularFrame.Contains(1050, 780) &&
            irregularRender.At<Vec4b>(780, 1050).Item3 == 0, "concave outline does not fill the missing corner");
    }

    private static void CheckTextOrientation(string dir)
    {
        using var sheet = new Mat(630, 1000, MatType.CV_8UC3, new Scalar(220, 230, 235));
        string[] lines = ["DOCUMENT ARCHIVE", "This page records a shipment.",
            "Please read the complete report.", "Approved by the library committee."];
        for (int i = 0; i < lines.Length; i++)
            Cv2.PutText(sheet, lines[i], new Point(55, 100 + i * 110), HersheyFonts.HersheySimplex,
                1.45, new Scalar(15, 15, 15), 3, LineTypes.AntiAlias);
        Cv2.Circle(sheet, new Point(72, 542), 14, new Scalar(12, 19, 220), -1);
        foreach (int sourceTurns in Enumerable.Range(0, 4))
        {
            using var rotated = new Mat();
            if (sourceTurns == 0) sheet.CopyTo(rotated);
            else Cv2.Rotate(sheet, rotated, sourceTurns switch
            {
                1 => RotateFlags.Rotate90Clockwise, 2 => RotateFlags.Rotate180,
                _ => RotateFlags.Rotate90Counterclockwise
            });
            using var scan = new Mat(1120, 1120, MatType.CV_8UC3, Scalar.All(255));
            using var area = new Mat(scan, new Rect((scan.Width - rotated.Width) / 2,
                (scan.Height - rotated.Height) / 2, rotated.Width, rotated.Height));
            rotated.CopyTo(area);
            string path = Path.Combine(dir, $"ocr-{sourceTurns}.png");
            ScanProcessor.SaveNew(scan, path);
            using var doc = ImageDocument.Open(path);
            var processor = new ScanProcessor();
            var settings = new ProcessingSettings { Crop = true, ShowContour = false };
            var input = processor.PrepareTextOrientation(doc, settings) ?? throw new Exception("Missing OCR test contour");
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            try
            {
                input.RecognizeAsync(canceled.Token).GetAwaiter().GetResult();
                throw new Exception("Canceled OCR did not stop");
            }
            catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
            var result = input.RecognizeAsync().GetAwaiter().GetResult();
            if (sourceTurns == 0 && (result.Message == "Tesseract недоступен" ||
                result.Message.Contains("tesseract --list-langs", StringComparison.Ordinal)))
            {
                Check(result.QuarterTurns is null, "missing OCR falls back to geometry");
                Console.WriteLine("SKIP: OCR integration. " + result.Message);
                return;
            }
            Check(result.QuarterTurns == (4 - sourceTurns) % 4, $"text upright from {sourceTurns * 90}°");
            var applied = settings with { TextQuarterTurns = result.QuarterTurns };
            using var rendered = processor.RenderFull(doc, applied);
            var marker = rendered.At<Vec3b>(rendered.Height - 88, 72);
            Check(marker.Item2 > 200 && marker.Item0 < 30, "upright asymmetric marker retained");
            var manual = applied with { ManualAngle = 107, QuarterTurns = 3 };
            var realigned = manual with { TextQuarterTurns = result.QuarterTurns, ManualAngle = 0, QuarterTurns = 0 };
            Check(realigned == applied, "auto-align resets manual turns");
            StateStore.Save(doc, applied);
            Check(StateStore.Load(doc) == applied, "JSON preserves OCR orientation");
            string output = Path.Combine(dir, $"ocr-{sourceTurns}-export.png");
            Cli.Run(["--cli", path, "--output", output, "--load-state"]);
            using var exported = Cv2.ImRead(output);
            using var preview = Cv2.ImDecode(processor.Preview(doc, applied).ResultPng!, ImreadModes.Color);
            Check(Cv2.Norm(preview, rendered, NormTypes.INF) == 0 &&
                Cv2.Norm(exported, rendered, NormTypes.INF) == 0, "preview and CLI export use the same text orientation");
        }

        string portraitPath = Path.Combine(dir, "portrait-text.png");
        using var portrait = new Mat(1050, 630, MatType.CV_8UC3, Scalar.All(255));
        Cv2.Rectangle(portrait, new Rect(162, 35, 305, 970), new Scalar(215, 225, 235), -1);
        string[] shortLines = ["STOCK REPORT", "Handle with care", "Keep the receipt", "Return to sender"];
        for (int i = 0; i < shortLines.Length; i++)
            Cv2.PutText(portrait, shortLines[i], new Point(182, 130 + i * 175), HersheyFonts.HersheySimplex,
                .85, Scalar.All(25), 2, LineTypes.AntiAlias);
        ScanProcessor.SaveNew(portrait, portraitPath);
        using var portraitDoc = ImageDocument.Open(portraitPath);
        var portraitInput = new ScanProcessor().PrepareTextOrientation(portraitDoc, new ProcessingSettings())!;
        Check(portraitInput.RecognizeAsync().GetAwaiter().GetResult().QuarterTurns == 0,
            "upright text preserves a tall portrait layout");

        string photoPath = Path.Combine(dir, "no-text.png");
        using var photo = new Mat(340, 460, MatType.CV_8UC3, Scalar.All(250));
        Cv2.Rectangle(photo, new Rect(80, 55, 320, 230), new Scalar(90, 110, 130), -1);
        Cv2.Circle(photo, new Point(125, 95), 20, new Scalar(200, 225, 240), -1);
        ScanProcessor.SaveNew(photo, photoPath);
        using var photoDoc = ImageDocument.Open(photoPath);
        var photoInput = new ScanProcessor().PrepareTextOrientation(photoDoc, new ProcessingSettings())!;
        Check(photoInput.RecognizeAsync().GetAwaiter().GetResult().QuarterTurns is null,
            "no text means no extra rotation");
    }

    private static void CheckOffsetLimits(string dir, ImageDocument doc, ContourResult contour,
        ProcessingSettings settings)
    {
        const int size = 14160;
        var box = new RotatedRect(new Point2f(7100, 6750), new Size2f(11138, 6285), -16);
        var corners = box.Points();
        var large = new ContourResult(corners, corners, box.Center, -16);
        bool Fits(ProcessingSettings request)
        {
            try { GeometryPlan.Create(size, size, large, request); return true; }
            catch (InvalidOperationException) { return false; }
        }

        foreach (int turn in new[] { 0, 1, 2, 3 })
        foreach (int angle in new[] { 0, 45 })
        {
            var rotated = settings with { QuarterTurns = turn, ManualAngle = angle };
            var (_, limits) = GeometryPlan.ConstrainOffsets(size, size, large, rotated);
            var edges = new[]
            {
                (limits.MinOffsetX, 0, -1, 0), (limits.MaxOffsetX, 0, 1, 0),
                (0, limits.MinOffsetY, 0, -1), (0, limits.MaxOffsetY, 0, 1)
            };
            foreach (var (x, y, dx, dy) in edges)
                Check(Fits(rotated with { OffsetX = x, OffsetY = y }) &&
                    !Fits(rotated with { OffsetX = x + dx, OffsetY = y + dy }),
                    $"rotation {turn * 90 + angle}° offset boundary ({x}, {y})");
            var diagonal = rotated with { OffsetX = limits.MaxOffsetX, OffsetY = limits.MaxOffsetY };
            var (safe, _) = GeometryPlan.ConstrainOffsets(size, size, large, diagonal);
            Check(!Fits(diagonal) && Fits(safe) && safe != diagonal, "combined axis limits");
            var (drag, _) = GeometryPlan.ConstrainOffsets(size, size, large, diagonal, limits.MaxOffsetX, 0);
            Check(Fits(drag), "diagonal drag from a safe position");
        }

        var (repositioned, _) = GeometryPlan.ConstrainOffsets(size, size, large,
            settings with { QuarterTurns = 1, OffsetY = 5000 });
        var returned = GeometryPlan.Create(size, size, large, repositioned with { OffsetX = 0, OffsetY = 0 });
        Check(returned.Width == size && returned.Height == size, "return to initial canvas after constrained movement");
        Check(!Fits(settings with { Crop = true, Margin = 10000 }), "reject canvas too large at zero offset");

        string output = Path.Combine(dir, "offset-export.png");
        var (_, small) = GeometryPlan.ConstrainOffsets(doc.Width, doc.Height, contour, settings);
        var max = settings with { OffsetX = small.MaxOffsetX, TextQuarterTurns = 0 };
        StateStore.Save(doc, max with { OffsetX = small.MaxOffsetX + 1 });
        string statePath = StateStore.PathFor(doc);
        byte[] originalState = File.ReadAllBytes(statePath);
        try
        {
            Cli.Run(["--cli", doc.FilePath, "--output", output, "--rotate", "0", "--offset-x", (small.MaxOffsetX + 1).ToString()]);
            throw new Exception("CLI accepted an invalid offset");
        }
        catch (InvalidOperationException ex)
        {
            Check(ex.Message.Contains("Допустимая пара") && !File.Exists(output), "CLI rejects invalid offset without output");
        }
        Check(Cli.Run(["--cli", doc.FilePath, "--output", output, "--load-state"]) == 0 &&
            originalState.SequenceEqual(File.ReadAllBytes(statePath)), "CLI corrects saved offset without rewriting JSON");
        using var decoded = Cv2.ImRead(output);
        var plan = GeometryPlan.Create(doc.Width, doc.Height, contour, max);
        Check(decoded.Cols == plan.Width && decoded.Rows == plan.Height, "full export at maximum allowed offset");
    }

}
