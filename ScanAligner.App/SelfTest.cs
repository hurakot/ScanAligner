using System.Security.Cryptography;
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
            var rectangle = new RotatedRect(new Point2f(360, 250), new Size2f(420, 240), 12);
            var corners = rectangle.Points().Select(p => new Point((int)Math.Round(p.X), (int)Math.Round(p.Y))).ToArray();
            Cv2.FillConvexPoly(image, corners, new Scalar(50, 100, 160));
            ScanProcessor.SaveNew(image, path);
            byte[] hash = SHA256.HashData(File.ReadAllBytes(path));
            using var doc = ImageDocument.Open(path);
            var processor = new ScanProcessor();
            var settings = new ProcessingSettings();
            var contour = processor.Analyze(doc, settings) ?? throw new Exception("Контур не найден.");
            Check(Math.Abs(contour.Angle - 12) < 2, "angle +12°");
            Check(Math.Abs(contour.Center.X - 360) < 4 && Math.Abs(contour.Center.Y - 250) < 4, "detected centre");
            var plan = GeometryPlan.Create(doc.Width, doc.Height, contour, settings);
            Check(Math.Abs(plan.C * contour.Center.X + plan.S * contour.Center.Y + plan.Tx - (plan.Width - 1) / 2.0) < 1e-6, "centering X");
            Check(Math.Abs(-plan.S * contour.Center.X + plan.C * contour.Center.Y + plan.Ty - (plan.Height - 1) / 2.0) < 1e-6, "centering Y");
            var crop = settings with { Crop = true };
            var a = GeometryPlan.Create(doc.Width, doc.Height, contour, crop);
            var b = GeometryPlan.Create(doc.Width, doc.Height, contour, crop with { Margin = 10 });
            Check(b.Width == a.Width + 20 && b.Height == a.Height + 20, "crop +10 px");
            using var aligned = processor.RenderFull(doc, crop);
            using var turned = processor.RenderFull(doc, crop with { QuarterTurns = 1 });
            using var expected = new Mat();
            Cv2.Rotate(aligned, expected, RotateFlags.Rotate90Clockwise);
            Check(turned.Cols == aligned.Rows && turned.Rows == aligned.Cols && Cv2.Norm(turned, expected, NormTypes.INF) == 0, "90° exact pixel permutation");
            var saved = crop with { QuarterTurns = 3, Margin = 10 };
            StateStore.Save(doc, saved);
            Check(StateStore.Load(doc) == saved, "JSON round-trip");
            string output = Path.Combine(dir, "result.png");
            processor.Export(doc, crop, output);
            using var reread = Cv2.ImRead(output, ImreadModes.Unchanged);
            Check(Cv2.Norm(aligned, reread, NormTypes.INF) == 0, "PNG lossless encoding");
            bool rejected = false;
            try { processor.Export(doc, crop, path); } catch (IOException) { rejected = true; }
            Check(rejected && hash.SequenceEqual(SHA256.HashData(File.ReadAllBytes(path))), "source unchanged; overwrite refused");
            using var deep = new Mat(30, 40, MatType.CV_16UC1, new Scalar(40000));
            string tiff = Path.Combine(dir, "deep.tiff");
            ScanProcessor.SaveNew(deep, tiff);
            using var decoded = Cv2.ImRead(tiff, ImreadModes.Unchanged);
            Check(decoded.Type() == deep.Type() && Cv2.Norm(deep, decoded, NormTypes.INF) == 0, "16-bit TIFF");
            string blankPath = Path.Combine(dir, "blank.png");
            using var blank = new Mat(100, 100, MatType.CV_8UC1, new Scalar(245));
            ScanProcessor.SaveNew(blank, blankPath);
            using var blankDoc = ImageDocument.Open(blankPath);
            Check(processor.Analyze(blankDoc, settings) is null, "blank scan rejected");
            Console.WriteLine("SELF-TEST OK");
            return 0;
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}