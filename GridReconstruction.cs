using OpenCvSharp;

namespace Ilsan.DataMatrix;

/// <summary>Image es prestada hasta el siguiente MoveNext. Corners sigue el orden lógico del símbolo.</summary>
internal sealed record GridCandidate(Mat Image, Point[] Corners, string Symbology, int Modules, double Pitch);

/// <summary>
/// Rescate geométrico para ECC200 cuadrado y QR estándar. La plantilla sirve para localizar
/// y medir la retícula. Todos los módulos de la salida proceden de muestras de la foto.
/// </summary>
internal static class GridReconstruction
{
    private static readonly int[] DmSizes =
        { 10, 12, 14, 16, 18, 20, 22, 24, 26, 32, 36, 40, 44, 48, 52, 64, 72, 80, 88, 96, 104, 120, 132, 144 };
    private static readonly int[] QrSizes = Enumerable.Range(0, 40).Select(v => 21 + v * 4).ToArray();

    public static IEnumerable<GridCandidate> Candidates(Mat gray)
    {
        if (gray.Empty() || gray.Type() != MatType.CV_8UC1 || Math.Min(gray.Width, gray.Height) < 10)
            yield break;

        foreach (var area in Areas(gray))
        {
            using var crop = new Mat(gray, area);
            // Una copia contigua permite muestrear también submatrices con stride no contiguo.
            using var contiguous = crop.Clone();
            contiguous.GetArray(out byte[] pixels);
            var photo = new Plane(pixels, crop.Width, crop.Height);
            foreach (var fit in Find(contiguous, photo))
            {
                var corners = fit.Grid.Corners.Select(p =>
                    new Point(Math.Clamp(area.X + (int)Math.Round(p.X), 0, gray.Width - 1),
                        Math.Clamp(area.Y + (int)Math.Round(p.Y), 0, gray.Height - 1))).ToArray();
                foreach (var rebuilt in Rebuild(fit))
                    yield return new GridCandidate(rebuilt, corners, fit.Qr ? "QRCode" : "DataMatrix",
                        fit.N, Perimeter(fit.Grid.Corners) / (4 * fit.N));
            }
        }
    }

    private static IEnumerable<Rect> Areas(Mat gray)
    {
        if (Math.Max(gray.Width, gray.Height) <= 1024)
            yield return new Rect(0, 0, gray.Width, gray.Height);
        else
        {
            // Un símbolo grande queda fuera del rango del localizador de símbolos pequeños.
            // En la vista reducida solo se busca su posición. La retícula siempre se mide de nuevo.
            using var overview = new Mat();
            double scale = 960.0 / Math.Max(gray.Width, gray.Height);
            if (Math.Min(gray.Width, gray.Height) * scale >= 21)
            {
                Cv2.Resize(gray, overview, new Size(0, 0), scale, scale, InterpolationFlags.Area);
                overview.GetArray(out byte[] pixels);
                var photo = new Plane(pixels, overview.Width, overview.Height);
                var seen = new List<Rect>();
                foreach (var fit in Find(overview, photo))
                {
                    var q = fit.Grid.Corners.Select(p => new Point2f((float)(p.X / scale), (float)(p.Y / scale)));
                    var area = Cv2.BoundingRect(q);
                    int pad = Math.Max(area.Width, area.Height) / 5;
                    var box = new Rect(area.X - pad, area.Y - pad, area.Width + 2 * pad, area.Height + 2 * pad);
                    var clipped = box.Intersect(new Rect(0, 0, gray.Width, gray.Height));
                    if (Math.Min(clipped.Width, clipped.Height) < 10 ||
                        seen.Any(b => b.Contains(new Point(clipped.X + clipped.Width / 2, clipped.Y + clipped.Height / 2))))
                        continue;
                    seen.Add(clipped);
                    yield return clipped;
                }
            }
            foreach (var box in Locator.Candidates(gray, 8))
                yield return box;
        }
    }

    private sealed record Plane(byte[] Pixels, int Width, int Height)
    {
        public double Bilinear(double x, double y)
        {
            x = Math.Clamp(x, 0, Width - 1);
            y = Math.Clamp(y, 0, Height - 1);
            int i = Math.Min((int)x, Width - 2), j = Math.Min((int)y, Height - 2);
            double dx = x - i, dy = y - j;
            int k = j * Width + i;
            return (1 - dy) * ((1 - dx) * Pixels[k] + dx * Pixels[k + 1])
                + dy * ((1 - dx) * Pixels[k + Width] + dx * Pixels[k + Width + 1]);
        }
    }

    // Homografía inversa del cuadrado unidad a la foto. Se interpola una sola vez, en
    // las coordenadas originales, sin redondeos intermedios de los centros de módulo.
    private sealed class Projection
    {
        private static readonly Point2f[] Unit = { new(0, 0), new(1, 0), new(1, 1), new(0, 1) };
        private readonly double[] _h;
        private readonly Plane _photo;
        public Point2f[] Corners { get; }

        public Projection(Plane photo, Point2f[] corners)
        {
            _photo = photo;
            Corners = corners;
            using var map = Cv2.GetPerspectiveTransform(Unit, corners);
            map.GetArray(out _h);
        }

        public double At(double u, double v)
        {
            double z = _h[6] * u + _h[7] * v + _h[8];
            return _photo.Bilinear((_h[0] * u + _h[1] * v + _h[2]) / z,
                (_h[3] * u + _h[4] * v + _h[5]) / z);
        }
    }

    private sealed record Fit(Projection Grid, int N, bool Qr, double Score, bool Inverse);

    private static IEnumerable<Fit> Find(Mat gray, Plane photo)
    {
        // El detector de QR localiza los tres buscadores sin intentar decodificar el contenido.
        if (Math.Min(gray.Width, gray.Height) >= 21)
        {
            using var detector = new QRCodeDetector();
            if (detector.Detect(gray, out var qr) && qr.Length == 4 && Valid(qr))
            {
                var fit = Measure(photo, OuterEdges(qr), true);
                if (fit is not null)
                {
                    yield return fit;
                    // En perspectiva, el vértice opuesto al buscador puede quedar desplazado.
                    var refined = Refine(photo, fit);
                    if (refined.Grid != fit.Grid)
                        yield return refined;
                }
            }
        }

        var best = new List<Fit>();
        foreach (var quad in Quadrilaterals(gray))
        {
            for (int k = 0; k < 4; k++)
            {
                // Girar los vértices, no la imagen. La L sólida debe quedar a izquierda y abajo.
                var corners = Enumerable.Range(0, 4).Select(i => quad[(i + k) % 4]).ToArray();
                var fit = Measure(photo, corners, false);
                if (fit is not null)
                    best.Add(fit);
            }
        }
        foreach (var hit in best.OrderByDescending(f => f.Score).Take(4))
        {
            var refined = Refine(photo, hit);
            if (Score(refined.Grid, hit.N, false).Quality >= 0.63)
                yield return refined;
        }
    }

    private static IEnumerable<Point2f[]> Quadrilaterals(Mat gray)
    {
        using var mask = new Mat();
        for (int pass = 0; pass < 2; pass++)
        {
            if (pass == 0)
                Cv2.Threshold(gray, mask, 0, 255, ThresholdTypes.BinaryInv | ThresholdTypes.Otsu);
            else
                Cv2.AdaptiveThreshold(gray, mask, 255, AdaptiveThresholdTypes.MeanC, ThresholdTypes.BinaryInv, 25, 7);

            var contours = Cv2.FindContoursAsArray(mask, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
            var ranked = contours.Where(c => c.Length >= 4)
                .Select(c => (Points: c, Box: Cv2.BoundingRect(c)))
                .Where(t => Math.Min(t.Box.Width, t.Box.Height) >= 10 &&
                    Math.Min(t.Box.Width, t.Box.Height) >= 0.55 * Math.Max(t.Box.Width, t.Box.Height))
                .OrderByDescending(t => t.Box.Width * t.Box.Height).Take(12);
            foreach (var (contour, box) in ranked)
            {
                var hull = Cv2.ConvexHull(contour);
                if (Cv2.ContourArea(hull) < 0.35 * box.Width * box.Height)
                    continue;
                var poly = Cv2.ApproxPolyDP(hull, Math.Max(0.8, Cv2.ArcLength(hull, true) * 0.0025), true);
                var vertices = ExtendSides(poly);
                if (vertices is not null && Valid(vertices))
                    yield return OuterEdges(vertices);
                // En símbolos de ~20 px el chaflán del reloj puede tener un solo píxel.
                // En ese caso estimar las cuatro esquinas con el rectángulo orientado es más estable.
                var rotated = Cv2.MinAreaRect(hull).Points();
                if (Valid(rotated))
                    yield return OuterEdges(rotated);
            }
        }
    }

    // En un Data Matrix la esquina superior derecha es blanca. Intersectar las cuatro
    // aristas dominantes evita tomar la última celda negra como vértice del símbolo.
    private static Point2f[]? ExtendSides(Point[] polygon)
    {
        if (polygon.Length < 4)
            return null;
        var lines = Enumerable.Range(0, polygon.Length)
            .Select(i => (A: polygon[i], D: polygon[(i + 1) % polygon.Length] - polygon[i], Index: i))
            .OrderByDescending(s => s.D.X * s.D.X + s.D.Y * s.D.Y).Take(4).OrderBy(s => s.Index).ToArray();
        var corners = new Point2f[4];
        static double Cross(Point a, Point b) => a.X * b.Y - a.Y * b.X;
        for (int i = 0; i < 4; i++)
        {
            var prev = lines[(i + 3) % 4];
            var side = lines[i];
            double det = Cross(prev.D, side.D);
            if (det <= 0)
                return null;
            double t = Cross(side.A - prev.A, side.D) / det;
            if (t < 0.8 || t > 2)
                return null;
            corners[i] = new Point2f((float)(prev.A.X + t * prev.D.X), (float)(prev.A.Y + t * prev.D.Y));
        }
        return corners;
    }

    private static double Perimeter(Point2f[] q) =>
        q[0].DistanceTo(q[1]) + q[1].DistanceTo(q[2]) + q[2].DistanceTo(q[3]) + q[3].DistanceTo(q[0]);

    private static bool Valid(Point2f[] q)
    {
        double side = Perimeter(q) / 4;
        if (side < 9 || !double.IsFinite(side))
            return false;
        for (int i = 0; i < 4; i++)
        {
            var a = q[(i + 1) % 4] - q[i];
            var b = q[(i + 2) % 4] - q[(i + 1) % 4];
            if (a.X * b.Y - a.Y * b.X < side * side * 0.4)
                return false;
        }
        return true;
    }

    private static Point2f[] OuterEdges(Point2f[] q)
    {
        // Los contornos están sobre centros de píxel. El borde físico está medio píxel más allá.
        double x = q.Average(p => p.X), y = q.Average(p => p.Y);
        double scale = 4 / Perimeter(q);
        return q.Select(p => new Point2f((float)(p.X + (p.X - x) * scale), (float)(p.Y + (p.Y - y) * scale))).ToArray();
    }

    private static Fit? Measure(Plane photo, Point2f[] q, bool qr)
    {
        var grid = new Projection(photo, q);
        double side = Perimeter(q) / 4;
        Fit? best = null;
        foreach (int n in qr ? QrSizes : DmSizes)
        {
            // Debajo de ~1 px por módulo preferimos ceder a la deducción por formato.
            if (side / n < 0.95)
                break;
            var (quality, inverse) = Score(grid, n, qr);
            if (quality > 0.56 && (best is null || quality > best.Score))
                best = new Fit(grid, n, qr, quality, inverse);
        }
        return best;
    }

    private static (double Quality, bool Inverse) Score(Projection grid, int n, bool qr)
    {
        // Separación de dos clases sobre patrones conocidos. La polaridad también se mide.
        int dark = 0, light = 0;
        double d = 0, l = 0, squares = 0;
        void Probe(int x, int y, bool black)
        {
            double v = grid.At((x + 0.5) / n, (y + 0.5) / n);
            squares += v * v;
            if (black) { dark++; d += v; }
            else { light++; l += v; }
        }

        if (qr)
        {
            for (int y = 0; y < 7; y++)
            for (int x = 0; x < 7; x++)
            {
                bool black = Math.Max(Math.Abs(x - 3), Math.Abs(y - 3)) != 2;
                Probe(x, y, black);
                Probe(n - 7 + x, y, black);
                Probe(x, n - 7 + y, black);
            }
            for (int i = 8; i < n - 8; i++)
            {
                Probe(i, 6, i % 2 == 0);
                Probe(6, i, i % 2 == 0);
            }
        }
        else
        {
            for (int i = 0; i < n; i++)
            {
                Probe(i, 0, i % 2 == 0);
                Probe(n - 1, i, i % 2 == 1);
                Probe(i, n - 1, true);
                Probe(0, i, true);
            }
        }
        double contrast = l / light - d / dark;
        double variance = Math.Max(0, (squares - l * l / light - d * d / dark) / (dark + light));
        // El término 20² evita considerar buena una plantilla uniforme con muy poco ruido.
        return (Math.Abs(contrast) / Math.Sqrt(contrast * contrast + 4 * variance + 400), contrast < 0);
    }

    // Reajustar cada vértice a fracciones del paso. En sellos diminutos hasta medio píxel
    // basta para mezclar dos celdas. El reloj ancla la fase y el contraste interior la afina.
    private static Fit Refine(Plane photo, Fit start)
    {
        int n = start.N;
        double Quality(Projection grid)
        {
            var (score, inverse) = Score(grid, n, start.Qr);
            if (inverse != start.Inverse)
                return 0;
            double sum = 0, squares = 0;
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                double v = grid.At((x + 0.5) / n, (y + 0.5) / n);
                sum += v;
                squares += v * v;
            }
            double avg = sum / (n * n);
            return score + Math.Sqrt(Math.Max(0, squares / (n * n) - avg * avg)) / 90;
        }

        var best = start.Grid;
        double pitch = Perimeter(best.Corners) / (4 * n);
        double quality = Quality(best);
        foreach (double step in new[] { 0.32, 0.20, 0.12, 0.06 })
        {
            for (int k = 0; k < 8; k++)
            {
                var current = best.Corners;
                for (int sign = 1; sign >= -1; sign -= 2)
                {
                    var corners = (Point2f[])current.Clone();
                    float d = (float)(pitch * step * sign);
                    if ((k & 1) == 0) corners[k / 2].X += d;
                    else corners[k / 2].Y += d;
                    if (!Valid(corners))
                        continue;
                    var trial = new Projection(photo, corners);
                    double q = Quality(trial);
                    if (q > quality)
                    {
                        quality = q;
                        best = trial;
                    }
                }
            }
        }
        return start with { Grid = best };
    }

    private static IEnumerable<Mat> Rebuild(Fit fit)
    {
        // Promedio subpíxel central. Evitamos los límites entre celdas, sensibles al desenfoque.
        int n = fit.N;
        var samples = new byte[n * n];
        for (int y = 0; y < n; y++)
        for (int x = 0; x < n; x++)
        {
            double sum = 0;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                sum += fit.Grid.At((x + 0.5 + dx * 0.18) / n, (y + 0.5 + dy * 0.18) / n);
            samples[y * n + x] = (byte)Math.Round(sum / 9);
        }

        using var cells = Mat.FromPixelData(n, n, MatType.CV_8UC1, samples);
        // Con módulos pequeños la luz del vecino contamina el centro. Se resta una parte
        // del promedio local antes de comparar el umbral global con el de los dos relojes.
        bool tiny = !fit.Qr && Perimeter(fit.Grid.Corners) / (4 * n) < 2.5;
        if (tiny)
        {
            using var soft = new Mat();
            Cv2.GaussianBlur(cells, soft, new Size(3, 3), 0.8);
            Cv2.AddWeighted(cells, 2, soft, -1, 0, cells);
        }

        using var binary = new Mat();
        var polarity = fit.Inverse ? ThresholdTypes.BinaryInv : ThresholdTypes.Binary;
        double otsu = Cv2.Threshold(cells, binary, 0, 255, polarity | ThresholdTypes.Otsu);
        double clock = 0;
        if (tiny)
            for (int i = 0; i < n; i++)
                clock += (cells.At<byte>(0, i) + cells.At<byte>(i, n - 1)) / (2.0 * n);
        double[] thresholds = tiny && Math.Abs(clock - otsu) > 5
            ? new[] { clock, otsu, (clock + otsu) / 2 }
            : new[] { otsu };
        using var padded = new Mat();
        foreach (double threshold in thresholds)
        {
            if (thresholds.Length > 1)
                Cv2.Threshold(cells, binary, threshold, 255, polarity);
            Cv2.CopyMakeBorder(binary, padded, 4, 4, 4, 4, BorderTypes.Constant, Scalar.White);
            using var rebuilt = new Mat();
            Cv2.Resize(padded, rebuilt, new Size(0, 0), 5, 5, InterpolationFlags.Nearest);
            yield return rebuilt;
        }
    }
}

