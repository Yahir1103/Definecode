using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace Ilsan.DataMatrix;

/// <summary>Compara cada imagen degradada en memoria con una lectura directa de esa misma BMP.</summary>
internal static class DegradationChecks
{
    public static int Run(string[] args)
    {
        if (args.Length is < 3 or > 4 || (args.Length == 4 && args[3] != "--cpu")
           || !Path.GetExtension(args[2]).Equals(".csv", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Uso --degradacion <modelo> <carpeta BMP> <informe.csv> [--cpu]");
            return 2;
        }
        var model = JsonSerializer.Deserialize<ModelSettings>(File.ReadAllText(Path.Combine(args[0], "modelo.json")),
            new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } })!;
        var files = Directory.GetFiles(args[1], "*.bmp").Order(StringComparer.Ordinal).ToArray();
        string name = new DirectoryInfo(args[0]).Name;
        string recipePath = Path.Combine(args[0], "zonas.receta");
        using var zones = File.Exists(recipePath) ? Fiducial.Load(recipePath) : null;
        if (files.Length == 0 || (zones == null && !model.Profiles.Any(p => p is { FormatRegion: true })) || model.FormatError() != null || model.ActiveFormats().Length == 0 || (model.OnlyZones && zones == null))
        {
            Console.Error.WriteLine("Se requieren BMP y un modelo con formato activo, zonas o perfil de TRAZA.");
            return 2;
        }
        if (args.Length == 4) model.UseGpu = false;
        int wrong = 0, unavailable = 0;
        using var csv = new StreamWriter(args[2], false, new UTF8Encoding(true)) { AutoFlush = true };
        csv.WriteLine("Archivo,Prueba,Original,Resultado,TRAZA,Metodo,Margen,Escalas,Motor,Ampliada,Combinaciones,SigmaPx,Ms,SERIAL,Placa,Motivo");
        var totals = new Dictionary<(string test, string status), int>();
        void Log(string file, string test, string? original, string status, string? read, string method, double? margin,
            ModuleEvidence? evidence, double ms, string? serial, string? board, string? reason)
        {
            string Cell(object? o) => "\"" + (Convert.ToString(o, CultureInfo.InvariantCulture) ?? "").Replace("\"", "\"\"") + "\"";
            object?[] row = [Path.GetFileName(file),test,original,read,status,method,margin,evidence?.Validation,evidence?.Engine,
                evidence?.Expanded,evidence?.Candidates,evidence?.BlurPx,Math.Round(ms,2),serial,board,reason];
            csv.WriteLine(string.Join(",", row.Select(Cell)));
            totals[(test, status)] = totals.GetValueOrDefault((test, status)) + 1;
            Console.WriteLine($"{test} {status} {method} {ms:F0} ms {board}");
        }

        foreach (string file in files)
        {
            using var photo = Cv2.ImDecode(File.ReadAllBytes(file), ImreadModes.Color);
            InspectionReport Read(Mat frame, bool direct = false)
            {
                var options = model.OptionsFor(name, file, frame, zones, out _);
                if (direct) options = options with { Formats = [] };
                using var reader = new DataMatrixReader(options);
                return reader.Inspect(frame);
            }
            var clean = photo.Empty() ? null : Read(photo, true);
            var reference = clean?.Results.FirstOrDefault(c => c.PatternName == "TRAZA" && !c.IsInferred && !c.Trimmed);
            var serial = clean?.Results.FirstOrDefault(c => c.PatternName == "SERIAL" && !c.IsInferred && !c.Trimmed);
            if (reference == null)
            {
                Log(file, "Original", null, "Sin referencia", null, "", null, null, clean?.ElapsedMs ?? 0, serial?.Text, clean?.Decision.Status, clean?.Decision.Reason);
                unavailable++;
                continue;
            }
            Log(file, "Original", reference.Text, "Referencia", reference.Text, "Directa", null, null, clean!.ElapsedMs, serial?.Text, clean.Decision.Status, clean.Decision.Reason);
            foreach (string test in new[] { "Gauss 2 px", "Ruido 12", "JPEG 35" })
            {
                using var degraded = Degrade(photo, test);
                var result = Read(degraded);
                var hit = result.Results.FirstOrDefault(c => c.PatternName == "TRAZA");
                var readSerial = result.Results.FirstOrDefault(c => c.PatternName == "SERIAL");
                string status = hit == null ? "Sin lectura" : hit.Text == reference.Text ? "Coincide" : "Diferente";
                if (status == "Diferente" || (serial != null && readSerial != null && serial.Text != readSerial.Text)) wrong++;
                Log(file, test, reference.Text, status, hit?.Text, hit == null ? "" : hit.IsInferred ? "Deducida" : hit.Stage.Contains("Wiener") ? "Directa con Wiener" : "Directa",
                    hit?.Margin, hit?.Evidence, result.ElapsedMs, readSerial?.Text, result.Decision.Status, result.Decision.Reason);
                if (test != "Gauss 2 px") continue;

                // Control negativo sin intervención del validador de placa. Se altera solo
                // el número de parte fijo en el formato, nunca los píxeles ni la referencia.
                string part = reference.Text.Split(';')[2];
                if (!BoardValidator.IsPart(part)) continue;
                string other = part[..^1] + (part[^1] == '9' ? '0' : (char)(part[^1] + 1));
                var alternative = model.ActiveFormats().Where(f => f.Contains(part, StringComparison.Ordinal))
                    .Select(f => DataFormat.Parse(f.Replace(part, other, StringComparison.Ordinal))).ToArray();

                var opts = model.OptionsFor(name, file, degraded, zones, out _);
                var profile = model.Profiles.FirstOrDefault(p => p.Pattern == "TRAZA" && p.Zone == reference.Zone);
                var area = reference.Zone > 0 && reference.Zone <= opts.Rois.Count ? opts.Rois[reference.Zone - 1]
                    : profile is { FormatRegion: true } ? profile.Area(degraded) : default;
                if (area.Width < 12 || area.Height < 12)
                {
                    Log(file, "Parte incorrecta", null, "Sin zona", null, "", null, null, 0, null, null, null);
                    unavailable++;
                    continue;
                }
                var formats = model.ActiveFormats().Select(DataFormat.Parse).ToArray();
                long start = Stopwatch.GetTimestamp();
                var forced = FormatDecoder.DecodeWithOptions(degraded, area, formats, opts.FormatOptions with { Profile = profile }, out var message);
                if (forced != null && forced.Text != reference.Text) wrong++;
                Log(file, "Formato forzado", reference.Text, forced == null ? "Sin lectura" : forced.Text == reference.Text ? "Coincide" : "Diferente",
                    forced?.Text, "Formato", forced?.Margin, forced?.Evidence, Stopwatch.GetElapsedTime(start).TotalMilliseconds, null, null, message);
                if (alternative.Length == 0) continue;
                start = Stopwatch.GetTimestamp();
                var bad = FormatDecoder.DecodeWithOptions(degraded, area, alternative, opts.FormatOptions with { Profile = profile }, out var reason);
                if (bad != null) wrong++;
                Log(file, "Parte incorrecta", null, bad == null ? "Descartada" : "Falso positivo", bad?.Text, "Formato",
                    bad?.Margin, bad?.Evidence, Stopwatch.GetElapsedTime(start).TotalMilliseconds, null, null, reason);
            }
        }
        foreach (var (key, count) in totals) Console.WriteLine($"{key.test} · {key.status} · {count}");
        Console.WriteLine($"Resultados erróneos {wrong} · pruebas sin referencia o zona {unavailable}");
        return wrong > 0 ? 1 : unavailable > 0 ? 2 : 0;
    }

    internal static Mat Degrade(Mat image, string test)
    {
        if (test == "JPEG 35")
        {
            Cv2.ImEncode(".jpg", image, out byte[] bytes, new ImageEncodingParam(ImwriteFlags.JpegQuality, 35));
            return Cv2.ImDecode(bytes, ImreadModes.Color);
        }
        if (test == "Gauss 2 px")
        {
            var output = new Mat();
            Cv2.GaussianBlur(image, output, new Size(0, 0), 2, 2, BorderTypes.Reflect101);
            return output;
        }
        if (test != "Ruido 12") throw new ArgumentException(nameof(test));
        // Ruido gaussiano de luminancia reproducible, con saturación en 0 y 255.
        var random = new Random(80757432);
        var lut = new short[65536];
        for (int i = 0; i < lut.Length; i++)
            lut[i] = (short)Math.Round(12 * Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble()));
        var pixels = new short[image.Width * image.Height];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = lut[random.Next(lut.Length)];
        using var noise = new Mat(image.Height, image.Width, MatType.CV_16SC1);
        noise.SetArray(pixels);
        using var bgr = new Mat();
        Cv2.Merge([noise, noise, noise], bgr);
        var result = new Mat();
        Cv2.Add(image, bgr, result, dtype: MatType.CV_8U);
        return result;
    }
}
