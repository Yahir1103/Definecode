using System.Text.Json;
using OpenCvSharp;
using ZXingCpp;

namespace Ilsan.DataMatrix;

internal static class LearningChecks
{
    public static void Run()
    {
        const string text = "EBR42005101922503310365";
        using var creator = new CreatorOptions(BarcodeFormat.QRCode);
        using var barcode = new Barcode(text, creator);
        using var writer = new WriterOptions { Scale = 4, AddQuietZones = false };
        using var pixels = barcode.ToImage(writer);
        using var code = Mat.FromPixelData(pixels.Height, pixels.Width, MatType.CV_8UC1, pixels.ToArray());
        var paths = new List<string>();
        try
        {
            ReaderOptions Settings(int dx) => new()
            {
                Anchor = new Point(30 + dx, 50), Roi = new Rect(50 + dx, 20, 220, 220),
                RoiFallback = false, Effort = Effort.Fast, UseLibDmtx = false,
            };
            // Mismo QR inclinado y dos posiciones del ancla. El cambio supera el
            // margen del recorte para que unas coordenadas absolutas fallen.
            foreach (int dx in new[] { 0, 110 })
            {
                using var source = new Mat(260, 420, MatType.CV_8UC1, Scalar.White);
                using (var slot = new Mat(source, new Rect(160 + dx - code.Width / 2, 130 - code.Height / 2, code.Width, code.Height)))
                    code.CopyTo(slot);
                using var photo = new Mat();
                using var rotation = Cv2.GetRotationMatrix2D(new Point2f(160 + dx, 130), -12, 1);
                Cv2.WarpAffine(source, photo, rotation, source.Size(), InterpolationFlags.Linear, BorderTypes.Constant, Scalar.White);
                Cv2.ImEncode(".png", photo, out byte[] png);
                paths.Add(Path.GetTempFileName());
                File.WriteAllBytes(paths[^1], png);
            }

            var report = Learning.Calibrate(paths, (path, _, learned) =>
                Settings(path == paths[0] ? 0 : 110) with { Learned = learned });
            Require(report is { Lost: 0, Changed: 0, CodesBefore: 2, CodesAfter: 2 }, "Cambió una lectura al validar.");
            string json = JsonSerializer.Serialize(report.Profiles);
            Require(!json.Contains(text), "El perfil guardó el texto del código.");
            var profile = JsonSerializer.Deserialize<List<ZoneProfile>>(json)!.Single();
            Require(profile is { Zone: 1, Samples: 2, RelativeToAnchor: true }
                && Math.Abs(profile.OffsetX - 130) < 3 && Math.Abs(profile.OffsetY - 80) < 3
                && Math.Abs(profile.SizePx - code.Width) < 4 && Math.Abs(Math.IEEERemainder(profile.AngleDeg, 90) - 12) < 2,
                "La geometría aprendida no sigue al ancla.");
            Require(profile.Combinations.Any(c => c.Successes == 2 && c.SuccessRate == 1 && c.MeanMs > 0)
                && profile.Combinations.Any(c => c.RotationDeg != 0)
                && profile.Combinations.Select(c => c.Interpolation).Distinct().Count() >= 3,
                "Faltan muestras de tiempo, acierto, giro o interpolación.");

            var options = Settings(110) with { Learned = report.Learned, Profiles = report.Profiles };
            using var reader = new DataMatrixReader(options);
            var hit = reader.Read(paths[1]).Single();
            Require(hit.Text == text && hit.Stage.Contains("perfil"), "Se omitió el perfil preferente.");
            using var testImage = Cv2.ImDecode(File.ReadAllBytes(paths[1]), ImreadModes.Color);
            var firstStep = reader.Trace(testImage).Select(s => (s.Label, s.Text)).First();
            Require(firstStep.Label.Contains("perfil") && firstStep.Text == text, "Trace omitió el perfil preferente.");
            Require(!Learning.Preserves([hit], [hit with { Text = "otro" }])
                && !Learning.Preserves([hit], [hit with { Zone = 2 }])
                && !Learning.Preserves([hit], [hit with { IsInferred = true }]), "Se aceptó una sustitución de código.");
            Require(Learning.Rank([hit with { Trimmed = true }]).Count == 0, "Se aprendió del texto recortado.");

            var forced = profile with { Combinations = [new("gris", 3.25, "Cubic", 12, 1, 1, 1)] };
            using var turned = new DataMatrixReader(options with { Profiles = [forced] });
            var rotated = turned.Read(paths[1]).Single();
            Require(rotated is { Scale: 3.25, Interpolation: "Cubic" } && rotated.Text == text
                && Math.Abs(rotated.Corners.Average(p => p.X) - 270) < 3
                && Math.Abs(rotated.Corners[1].Y - rotated.Corners[0].Y) > 10,
                "La escala exacta o la transformación inversa del giro son incorrectas.");

            using var stale = new DataMatrixReader(options with { Profiles = [profile with { OffsetX = 900 }] });
            Require(stale.Read(paths[1]).Single().Text == text, "Un perfil obsoleto bloqueó el respaldo.");
        }
        finally
        {
            foreach (string path in paths)
                File.Delete(path);
        }
    }

    private static void Require(bool value, string message)
    {
        if (!value)
            throw new InvalidOperationException(message);
    }
}
