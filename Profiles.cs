using System.Diagnostics;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ilsan.DataMatrix;

/// <summary>Combinación probada en los recortes de calibración. Tiempo de preparación y decodificación juntos.</summary>
public sealed record FilterStats(
    string Filter, double Scale, string Interpolation, double RotationDeg,
    int Attempts, int Successes, double MeanMs)
{
    /// <summary>Fracción de aciertos (0 a 1), recalculada con los contadores al cargar el modelo.</summary>
    public double SuccessRate => Attempts > 0 ? (double)Successes / Attempts : 0;
}

/// <summary>
/// Geometría típica, sin guardar fotos ni textos. Zona 0 indica la imagen completa.
/// OffsetX/Y sitúan el centro respecto del ancla o, sin ella, de la esquina de la zona.
/// </summary>
public sealed record ZoneProfile(
    int Zone, string Pattern, string Symbology, int Samples, double SizePx, double AngleDeg,
    double OffsetX, double OffsetY, bool RelativeToAnchor, List<FilterStats> Combinations)
{
    public double PositionSpreadPx { get; init; }
    public double SizeSpreadPx { get; init; }
    public double BlurIndex { get; init; }

    internal bool FormatRegion => Zone == 0 && !RelativeToAnchor && Pattern == "TRAZA" && Symbology == "DataMatrix"
        && Samples > 0 && SizePx is >= 6 and <= 800 && double.IsFinite(OffsetX) && double.IsFinite(OffsetY);

    internal Rect Area(Mat frame) => Area(frame.Width, frame.Height);

    internal Rect Area(int width, int height)
    {
        // El lado del símbolo y la dispersión de los centros fijan el margen de la zona.
        double spread = double.IsFinite(PositionSpreadPx) ? Math.Clamp(PositionSpreadPx, 0, 2 * SizePx) : 0;
        int half = (int)Math.Round(Math.Max(SizePx * 2.4, SizePx + 3 * spread));
        if (!double.IsFinite(OffsetX) || !double.IsFinite(OffsetY) || OffsetX < 0 || OffsetX >= width || OffsetY < 0 || OffsetY >= height) return default;
        return new Rect((int)Math.Round(OffsetX) - half, (int)Math.Round(OffsetY) - half, 2 * half, 2 * half)
            .Intersect(new Rect(0, 0, width, height));
    }
}

internal readonly record struct FilterPlan(string Filter, double Scale, string Interpolation, double RotationDeg = 0);

public static partial class Learning
{
    private sealed record Trial(FilterPlan Plan, bool Hit, double Ms);
    private sealed record Observation(int Photo, int Zone, string Pattern, string Symbology, int Slot,
        double Size, double Angle, double Dx, double Dy, bool Anchored, double Blur, List<Trial> Trials);

    // Se ensaya cada combinación en el mismo recorte que tendrá en producción.
    // Un fallo también aporta tiempo y cuenta en el denominador. La referencia
    // es una lectura directa de esta foto, nunca una deducción ni un recorte de texto.
    private static IEnumerable<Observation> Measure(int photo, Mat image, DataMatrixReader reader,
        ReaderOptions options, IReadOnlyList<CodeResult> codes, CancellationToken token)
    {
        var full = new Rect(0, 0, image.Width, image.Height);
        var hits = codes.Where(c => !c.IsInferred && !c.Trimmed && c.Stage != "libdmtx" && c.Corners.Length == 4)
            .OrderBy(c => c.Corners.Average(p => p.X)).ThenBy(c => c.Corners.Average(p => p.Y));
        var slots = new Dictionary<(int, string?, string), int>();
        foreach (var code in hits)
        {
            if (code.Zone < 0 || code.Zone > options.Rois.Count)
                continue;
            var zone = code.Zone == 0 ? full : options.Rois[code.Zone - 1].Intersect(full);
            var origin = options.Anchor ?? new Point(zone.X, zone.Y);
            var p = code.Corners;
            double x = p.Average(v => v.X), y = p.Average(v => v.Y);
            double size = Math.Max((p[0].DistanceTo(p[1]) + p[2].DistanceTo(p[3])) / 2,
                (p[1].DistanceTo(p[2]) + p[3].DistanceTo(p[0])) / 2);
            double angle = Math.Atan2(p[1].Y - p[0].Y, p[1].X - p[0].X) * 180 / Math.PI;
            if (Window(zone, x, y, size) is not { } roi)
                continue;

            using var crop = new Mat(image, roi);
            using var gray = new Mat();
            if (crop.Channels() == 1) crop.CopyTo(gray);
            else Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
            var trials = new List<Trial>();
            foreach (var plan in Plans(code, size, angle).Distinct())
            {
                token.ThrowIfCancellationRequested();
                long start = Stopwatch.GetTimestamp();
                foreach (var variant in Restoration.Trained(gray, plan))
                {
                    bool hit = reader.Matches(variant, roi, code);
                    trials.Add(new Trial(plan, hit, Stopwatch.GetElapsedTime(start).TotalMilliseconds));
                }
            }

            // Sin zonas puede haber dos etiquetas del mismo tipo en posiciones diferentes.
            var key = (code.Zone, code.PatternName, code.Format);
            int slot = slots.GetValueOrDefault(key);
            slots[key] = slot + 1;
            yield return new Observation(photo, code.Zone, code.PatternName ?? "", code.Format, slot,
                size, angle, x - origin.X, y - origin.Y, options.Anchor.HasValue, FormatDecoder.EdgeBlur(gray), trials);
        }
    }

    private static IEnumerable<FilterPlan> Plans(CodeResult code, double size, double angle)
    {
        // Recuperamos el filtro de la escalera, pero la escala exacta viene del
        // decodificador para no depender de cómo se redondeó o formateó el texto.
        string filter = Regex.Replace(code.Stage.Replace("localizado · ", ""), @" x[\d.,]+", "");
        yield return new(filter, code.Scale, code.Interpolation);
        yield return new("gris", 1, "None");
        yield return new("contraste", 1, "None");

        // Muestreo acotado por símbolo, sin multiplicar toda la escalera por cada
        // interpolación. También se prueba ×4 para los módulos de pocos píxeles.
        double factor = code.Scale > 1 ? code.Scale : size < 48 ? 4 : 2;
        foreach (string mode in new[] { "Cubic", "Linear", "Nearest" })
        {
            yield return new("gris", factor, mode);
            yield return new(filter, factor, mode);
        }
        if (size < 48)
        {
            // Escalas comunes en todas las muestras pequeñas. Así se compara,
            // por ejemplo, ×12 también en las fotos donde antes ganó ×3.
            foreach (int scale in new[] { 3, 4, 6, 12 })
            {
                yield return new("gris", scale, "Cubic");
                yield return new("gris otsu", scale, "Cubic");
            }
            yield return new("gris adaptG31", 6, "Cubic");
        }
        // ZXing ya admite giros de 90°. Corregir sólo la fracción restante.
        double turn = Math.Round(Math.IEEERemainder(angle, 90));
        if (Math.Abs(turn) >= 2)
        {
            yield return new("gris", code.Scale, "Linear", turn);
            yield return new(filter, code.Scale, "Cubic", turn);
        }
    }

    private static List<ZoneProfile> ProfilesOf(IEnumerable<Observation> observations)
    {
        var result = new List<ZoneProfile>();
        foreach (var group in observations.GroupBy(s => (s.Zone, s.Pattern, s.Symbology, s.Slot, s.Anchored)))
        {
            var stats = group.SelectMany(s => s.Trials).GroupBy(t => t.Plan)
                .Select(g => new FilterStats(g.Key.Filter, g.Key.Scale, g.Key.Interpolation, g.Key.RotationDeg,
                    g.Count(), g.Count(t => t.Hit), g.Average(t => t.Ms)))
                // Suavizado de Laplace: una sola victoria no desplaza a 19/20.
                .OrderByDescending(c => (c.Successes + 1.0) / (c.Attempts + 2.0)).ThenBy(c => c.MeanMs)
                .ToList();
            // Media circular: 179° y -179° apuntan a 180°, no a cero.
            double angle = Math.Atan2(group.Sum(s => Math.Sin(s.Angle * Math.PI / 180)),
                group.Sum(s => Math.Cos(s.Angle * Math.PI / 180))) * 180 / Math.PI;
            double mx = Median(group.Select(s => s.Dx)), my = Median(group.Select(s => s.Dy)), side = Median(group.Select(s => s.Size));
            result.Add(new ZoneProfile(group.Key.Zone, group.Key.Pattern, group.Key.Symbology, group.Count(),
                side, angle, mx, my, group.Key.Anchored, stats)
            {
                PositionSpreadPx = Median(group.Select(s => double.Hypot(s.Dx - mx, s.Dy - my))),
                SizeSpreadPx = Median(group.Select(s => Math.Abs(s.Size - side))),
                BlurIndex = Median(group.Select(s => s.Blur))
            });
        }
        return result;
    }

    private static double Median(IEnumerable<double> values)
    {
        var v = values.Order().ToArray();
        return (v[(v.Length - 1) / 2] + v[v.Length / 2]) / 2;
    }

    private static Rect? Window(Rect zone, double cx, double cy, double size)
    {
        if (size is not (>= 6 and <= 800) || !double.IsFinite(cx) || !double.IsFinite(cy)
            || !zone.Contains(new Point((int)Math.Round(cx), (int)Math.Round(cy))))
            return null;
        int pad = (int)Math.Ceiling(size * 0.95 + 2);
        var box = new Rect((int)Math.Round(cx) - pad, (int)Math.Round(cy) - pad, pad * 2, pad * 2)
            .Intersect(zone);
        return Math.Min(box.Width, box.Height) < 8 ? null : box;
    }

    /// <summary>
    /// Prueba hasta tres combinaciones ganadoras por símbolo sin salirse de la zona
    /// activa. El lector continúa con la escalera normal si ninguna da resultado.
    /// </summary>
    internal static IEnumerable<(Variant Variant, Rect Roi)> Preferred(Mat gray, Rect rect, int zone, ReaderOptions options, Func<Rect, bool>? alreadyRead = null)
    {
        foreach (var profile in options.Profiles)
        {
            if (profile is null || profile.Zone != zone || profile.Combinations is null
                || (profile.RelativeToAnchor && options.Anchor is null))
                continue;
            var origin = profile.RelativeToAnchor ? options.Anchor!.Value : new Point(rect.X, rect.Y);
            if (Window(rect, origin.X + profile.OffsetX, origin.Y + profile.OffsetY, profile.SizePx) is not { } roi)
                continue;
            if (alreadyRead?.Invoke(roi) == true) continue;
            using var crop = new Mat(gray, new Rect(roi.X - rect.X, roi.Y - rect.Y, roi.Width, roi.Height));
            foreach (var c in profile.Combinations.Where(c => c is { Successes: > 0, SuccessRate: >= 0.2 }).Take(3))
            {
                var plan = new FilterPlan(c.Filter, c.Scale, c.Interpolation, c.RotationDeg);
                foreach (var variant in Restoration.Trained(crop, plan))
                    yield return (variant, roi);
                if (alreadyRead?.Invoke(roi) == true) break;
            }
            if (profile.SizePx is < 52 or > 160 || profile.Symbology != "DataMatrix" ||
                alreadyRead?.Invoke(roi) == true) continue;

            // Con desplazamientos del orden de medio símbolo el recorte original
            // puede cortar el borde. Probar un área mayor, sin salir de la zona.
            int pad = (int)Math.Ceiling(profile.SizePx * 1.5 / 24) * 24;
            var wide = new Rect((int)Math.Round(origin.X + profile.OffsetX) - pad,
                (int)Math.Round(origin.Y + profile.OffsetY) - pad, pad * 2, pad * 2).Intersect(rect);
            if (wide.Width < 12 || wide.Height < 12 || alreadyRead?.Invoke(wide) == true) continue;
            using var large = new Mat(gray, new Rect(wide.X - rect.X, wide.Y - rect.Y, wide.Width, wide.Height));
            yield return (new Variant(large, "perfil · gris ampliado", 1, true), wide);
            if (!options.FormatOptions.EstimateBlur || alreadyRead?.Invoke(wide) == true) continue;
            double blur = FormatDecoder.EdgeBlur(large);
            if (blur < Math.Max(1.15, profile.BlurIndex * 1.15))
            {
                // Con ruido fino se conservan los bordes. Evitar amplificar el ruido
                // con la inversión del desenfoque y probar un suavizado leve.
                using var smooth = new Mat();
                foreach (double sigma in new[] { 0.6, 0.9 })
                {
                    Cv2.GaussianBlur(large, smooth, new Size(5, 5), sigma);
                    yield return (new Variant(smooth, $"perfil · suavizado σ {sigma:0.0}", 1, true), wide);
                    if (alreadyRead?.Invoke(wide) == true) break;
                }
                continue;
            }
            foreach (var variant in Restoration.Wiener(large, blur))
            {
                yield return (variant, wide);
                if (alreadyRead?.Invoke(wide) == true) break;
            }
        }
    }
}
