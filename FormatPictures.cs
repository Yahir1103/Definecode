using OpenCvSharp;

namespace Ilsan.DataMatrix;

/// <summary>
/// La lectura por formato en imagenes, para la escalera del Inspector: que se ve, que
/// se ajusto, que se sabia sin leer, quien gano y por que destaca. Solo se dibuja si
/// se pide (<see cref="DataMatrixReader.Trace"/>); <see cref="DataMatrixReader.Read(Mat)"/> no lo paga.
/// </summary>
internal static class FormatPictures
{
    private const int Zoom = 6;   // pixeles de pantalla por pixel de la foto
    private static readonly Scalar Ink = Scalar.Black, Paper = Scalar.White;
    private static readonly Scalar Unknown = new(235, 170, 70);                                   // azul
    private static readonly Scalar ChangedInk = new(30, 30, 200), ChangedPaper = new(160, 160, 255);   // rojo

    /// <param name="gray">La zona (float), en la que estan <paramref name="box"/> y la geometria.</param>
    /// <param name="y">Los pixeles de <paramref name="box"/>, fila a fila.</param>
    /// <param name="render">Simbolo (oscuridad por modulo) a como sale en la caja, desenfoque incluido.</param>
    /// <param name="window">Pixeles de la caja que se usaron para puntuar.</param>
    /// <param name="p">Geometria: el modulo (u, v) cae en x = p0 + p2 u + p3 v, y = p1 + p4 u + p5 v; p6 = desenfoque.</param>
    public static void Draw(List<(string Label, Mat Image)> output, Mat gray, Rect box, float[] y,
        Func<double[], float[], float[]> render, Func<double[], bool[]> window,
        double[] p, DataFormat format, FormatDecoder.Found found)
    {
        int n = format.Size, w = box.Width, h = box.Height;
        double pitch = Math.Sqrt(Math.Abs(p[2] * p[5] - p[3] * p[4]));
        Point2d At(double u, double v) => new(p[0] + p[2] * u + p[3] * v, p[1] + p[4] * u + p[5] * v);
        string Fields(int[] choice) => string.Join(" ", format.Fields.Select((f, i) => f.Options[choice[i]]));

        // 1. La zona tal cual, con el simbolo encontrado.
        int k1 = Math.Max(2, (int)Math.Round(400.0 / Math.Max(gray.Width, gray.Height)));
        using (var g = Bgr(gray))
        {
            var zone = Big(g, k1);
            var corners = new[] { At(0, 0), At(n, 0), At(n, n), At(0, n) }
                .Select(c => new Point((box.X + c.X) * k1, (box.Y + c.Y) * k1)).ToArray();
            Cv2.Polylines(zone, new[] { corners }, true, Scalar.LimeGreen, 2, LineTypes.AntiAlias);
            output.Add(($"1. la zona: {n}×{n} módulos en ~{n * pitch:0} px ({pitch:0.0} px por módulo), ningún filtro lo lee. En verde, dónde se encontró", zone));
        }

        // 2. La rejilla ajustada sobre los pixeles: donde cae cada modulo.
        using (var roi = new Mat(gray, box))
        using (var patch = Bgr(roi))
        {
            var grid = Big(patch, Zoom);
            using var lines = grid.Clone();
            Point Px(double u, double v) { var a = At(u, v); return new Point(a.X * Zoom, a.Y * Zoom); }
            for (int i = 0; i <= n; i++)
            {
                Cv2.Line(lines, Px(i, 0), Px(i, n), Scalar.Cyan, 1, LineTypes.AntiAlias);
                Cv2.Line(lines, Px(0, i), Px(n, i), Scalar.Cyan, 1, LineTypes.AntiAlias);
            }
            Cv2.AddWeighted(lines, 0.5, grid, 0.5, 0, grid);
            output.Add(($"2. rejilla ajustada: dónde cae cada módulo (posición, giro, tamaño y desenfoque de {Math.Abs(p[6]):0.00} módulos)", grid));
        }

        // 3. Lo que se sabe sin leer nada.
        float[] expected = format.Expected;
        int unknown = expected.Count(e => e is > 0f and < 1f);
        output.Add(($"3. lo que ya se sabe por el formato: la L, el reloj y el texto fijo. En azul, los {unknown} módulos que dependen de la fecha y los números, y de su corrección de errores",
            Symbol(n, j => expected[j] == 1f ? Ink : expected[j] == 0f ? Paper : Unknown)));

        // 4. El ganador, impreso como lo haria la impresora.
        bool[] win = format.SymbolOf(found.Best), second = format.SymbolOf(found.Second);
        long options = format.Fields.Sum(f => (long)f.Options.Length);
        output.Add(($"4. se ordenaron {options:N0} opciones por campo y se puntuaron {found.Combos:N0} textos completos. El mejor: {Fields(found.Best)}",
            Symbol(n, j => win[j] ? Ink : Paper)));

        // 5. Ganador y segundo, desenfocados como la camara, contra la foto.
        bool[] mask = window(p);
        float[] Shown(bool[] symbol)
        {
            // Brillo y contraste como al puntuar: el que mejor encaja en la ventana.
            float[] pred = render(p, symbol.Select(b => b ? 1f : 0f).ToArray());
            double c = 0, sp = 0, sy = 0, spp = 0, spy = 0;
            for (int i = 0; i < y.Length; i++)
            {
                if (!mask[i]) continue;
                c++; sp += pred[i]; sy += y[i]; spp += pred[i] * pred[i]; spy += pred[i] * y[i];
            }
            double gain = (spy - sp * sy / c) / Math.Max(1e-9, spp - sp * sp / c), offset = (sy - gain * sp) / c;
            return pred.Select(v => (float)(offset + gain * v)).ToArray();
        }
        float[] winShown = Shown(win), secondShown = Shown(second);
        float[] winError = winShown.Select((v, i) => Math.Abs(y[i] - v)).ToArray();
        float[] secondError = secondShown.Select((v, i) => Math.Abs(y[i] - v)).ToArray();
        var inside = secondError.Where((_, i) => mask[i]).Order().ToArray();
        double top = Math.Max(1, inside.Length > 0 ? inside[(int)(0.99 * (inside.Length - 1))] : 1);   // misma escala para los dos

        Mat Panel(float[] values, string caption)
        {
            using var f = new Mat(h, w, MatType.CV_32FC1);
            f.SetArray(values);
            using var bgr = Bgr(f);
            var big = Big(bgr, Zoom);
            Caption(big, caption);
            return big;
        }
        Mat Heat(float[] error, string caption)
        {
            using var f = new Mat(h, w, MatType.CV_32FC1);
            // Fuera de la ventana no se puntuo (bordes de la etiqueta, texto): en negro.
            f.SetArray(error.Select((e, i) => mask[i] ? (float)Math.Min(255, 255 * e / top) : 0f).ToArray());
            using var g8 = new Mat();
            f.ConvertTo(g8, MatType.CV_8U);
            using var color = new Mat();
            Cv2.ApplyColorMap(g8, color, ColormapTypes.Inferno);
            var big = Big(color, Zoom);
            Caption(big, caption);
            return big;
        }
        using (var photo = Panel(y, "foto"))
        using (var a = Panel(winShown, "mejor"))
        using (var aError = Heat(winError, "error"))
        using (var b = Panel(secondShown, "segundo"))
        using (var bError = Heat(secondError, "error"))
        using (var upper = new Mat())
        using (var lower = new Mat())
        {
            Cv2.HConcat(new[] { photo, a, aError }, upper);
            Cv2.HConcat(new[] { photo, b, bError }, lower);
            var both = new Mat();
            Cv2.VConcat(new[] { upper, lower }, both);
            output.Add(($"5. cada texto se imprime y se desenfoca como la cámara. Arriba el mejor; abajo el segundo ({Fields(found.Second)}), que deja {found.Margin:0.0}× más error", both));
        }

        // 6. Por que destaca: un cambio de texto mueve modulos por todo el simbolo.
        int changed = Enumerable.Range(0, n * n).Count(j => win[j] != second[j]);
        string change = string.Join(", ", format.Fields
            .Select((f, i) => (f, i))
            .Where(x => found.Best[x.i] != found.Second[x.i])
            .Select(x => $"{x.f.Options[found.Best[x.i]]} → {x.f.Options[found.Second[x.i]]}"));
        output.Add(($"6. por qué destaca: de {change} cambian {changed} de {n * n} módulos (en rojo), repartidos por todo el símbolo por la corrección de errores",
            Symbol(n, j => win[j] != second[j] ? (win[j] ? ChangedInk : ChangedPaper) : (win[j] ? Ink : Paper))));

        // 7. Veredicto: la foto junto a lo deducido, en el mismo sitio y con el mismo giro.
        bool accepted = found.Margin >= FormatDecoder.MinMargin;
        using (var photo = Panel(y, "foto"))
        using (var placed = new Mat(h * Zoom, w * Zoom, MatType.CV_8UC3, new Scalar(200, 200, 200)))
        {
            for (int j = 0; j < n * n; j++)
            {
                int u = j % n, v = j / n;
                var quad = new[] { At(u, v), At(u + 1, v), At(u + 1, v + 1), At(u, v + 1) }
                    .Select(c => new Point(c.X * Zoom, c.Y * Zoom)).ToArray();
                Cv2.FillConvexPoly(placed, quad, win[j] ? Ink : Paper, LineTypes.AntiAlias);
            }
            Caption(placed, accepted ? "deducido" : "mejor, sin destacar");
            var verdict = new Mat();
            Cv2.HConcat(new[] { photo, placed }, verdict);
            output.Add((accepted
                ? $"7. destaca {found.Margin:0.0}× (mínimo {FormatDecoder.MinMargin}×): se acepta"
                : $"7. nada destaca ({found.Margin:0.00}×, mínimo {FormatDecoder.MinMargin}×): no se acepta, mejor no leer que inventar", verdict));
        }
    }

    /// <summary>El simbolo limpio, con un modulo de margen. <paramref name="color"/> por modulo, fila a fila.</summary>
    private static Mat Symbol(int n, Func<int, Scalar> color, int cell = 14)
    {
        var image = new Mat((n + 2) * cell, (n + 2) * cell, MatType.CV_8UC3, Paper);
        for (int j = 0; j < n * n; j++)
            Cv2.Rectangle(image, new Rect((j % n + 1) * cell, (j / n + 1) * cell, cell, cell), color(j), -1);
        return image;
    }

    private static Mat Bgr(Mat gray)
    {
        using var g8 = new Mat();
        gray.ConvertTo(g8, MatType.CV_8U);
        var bgr = new Mat();
        Cv2.CvtColor(g8, bgr, ColorConversionCodes.GRAY2BGR);
        return bgr;
    }

    /// <summary>Ampliado sin suavizar: cada pixel de la foto se ve como un cuadro.</summary>
    private static Mat Big(Mat image, int factor)
    {
        var big = new Mat();
        Cv2.Resize(image, big, new Size(image.Width * factor, image.Height * factor), 0, 0, InterpolationFlags.Nearest);
        return big;
    }

    /// <summary>Solo ASCII: las fuentes de OpenCV no tienen acentos.</summary>
    private static void Caption(Mat image, string text)
    {
        Cv2.PutText(image, text, new Point(5, 16), HersheyFonts.HersheySimplex, 0.45, Scalar.Black, 3, LineTypes.AntiAlias);
        Cv2.PutText(image, text, new Point(5, 16), HersheyFonts.HersheySimplex, 0.45, Scalar.White, 1, LineTypes.AntiAlias);
    }
}
