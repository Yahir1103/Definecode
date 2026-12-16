using OpenCvSharp;

namespace Ilsan.DataMatrix;

/// <summary>El lector directo siempre está disponible sin acelerador ni receta.</summary>
public sealed record FormatOptions
{
    public bool Adaptive { get; init; } = true;
    public bool UseGpu { get; init; } = true;
    public bool ValidateScales { get; init; } = true;
    public bool EstimateBlur { get; init; } = true;
    public ZoneProfile? Profile { get; init; }
}

public enum ScaleCheck { Disabled, Confirmed, Unconfirmed, Conflict }

/// <summary>La sensibilidad expresa cuánto se modifica la predicción al invertir el módulo.
/// Un valor bajo indica poca evidencia óptica. No es una probabilidad de acierto.</summary>
public sealed record ModuleEvidence(int Side, bool[] Dark, bool[] Different, byte[] Sensitivity,
    double PitchPx, double BlurPx, double Scale, double? OtherMargin, double? OtherScale,
    ScaleCheck Validation, string Engine, long Candidates, bool Expanded)
{
    public string? RunnerUpText { get; init; }
    public string Summary => $"{Engine} · σ {BlurPx:0.00} px · {PitchPx:0.00} px/módulo · {Candidates:N0} candidatos · " +
        (Validation switch
        {
            ScaleCheck.Confirmed => $"confirmada en dos escalas ({OtherMargin:0.00}×)",
            ScaleCheck.Unconfirmed => "segunda escala sin confirmar",
            ScaleCheck.Conflict => "escalas en conflicto",
            _ => "una escala"
        });
}

public static partial class FormatDecoder
{
    // Una estimación inicial basada en el ancho relativo de los bordes.
    // La geometría, el contraste y la sigma final se optimizan con los píxeles del símbolo.
    internal static double EdgeBlur(Mat gray)
    {
        using var lap = new Mat();
        using var dx = new Mat();
        using var dy = new Mat();
        Cv2.Laplacian(gray, lap, MatType.CV_32F);
        Cv2.Sobel(gray, dx, MatType.CV_32F, 1, 0, 3, 0.125);
        Cv2.Sobel(gray, dy, MatType.CV_32F, 0, 1, 3, 0.125);
        double lapPower = Cv2.Norm(lap, NormTypes.L2SQR);
        if (lapPower < 1e-6) return 0;
        return Math.Clamp(Math.Sqrt((Cv2.Norm(dx, NormTypes.L2SQR) + Cv2.Norm(dy, NormTypes.L2SQR)) / lapPower), 0, 4);
    }

    private static ModuleEvidence ExplainModules(DataFormat format, Found found, double[] p,
        float[][] columns, double scale, ScaleCheck validation, double? otherMargin, double? otherScale)
    {
        var dark = format.SymbolOf(found.Best);
        var alt = format.SymbolOf(found.Second);
        var different = new bool[dark.Length];
        var sensitivity = new byte[dark.Length];
        // Comparar energía de la columna con un módulo ideal del mismo tamaño.
        double pitch = Math.Sqrt(Math.Abs(p[2] * p[5] - p[3] * p[4]));
        for (int j = 0; j < columns.Length; j++)
        {
            different[j] = dark[j] != alt[j];
            double energy = 0;
            foreach (float v in columns[j]) energy += v * v;
            sensitivity[j] = (byte)Math.Clamp(Math.Round(255 * Math.Sqrt(energy) / pitch), 0, 255);
        }
        return new(format.Size, dark, different, sensitivity, pitch / scale, Math.Abs(p[6]) / scale, scale,
            otherMargin, otherScale, validation, found.Engine, found.Evaluated, found.Expanded)
        { RunnerUpText = format.TextOf(found.Second) };
    }

    // Se conserva la ubicación, pero se vuelven a medir las columnas y se eligen los
    // textos desde cero antes de contrastar los finalistas de ambas búsquedas.
    private static (ScaleCheck Status, double? Margin, double? Scale) VerifyScale(
        Rect box, double[] p, DataFormat format, Found first, FormatOptions options, double scale,
        float[][] columns, float[] target, bool[] mask)
    {
        if (!options.ValidateScales) return (ScaleCheck.Disabled, null, null);
        double pitch = Math.Sqrt(p[2] * p[5] - p[3] * p[4]);
        var check = At(pitch >= 1.25 ? 0.90 : 1.5);
        if (check.Status != ScaleCheck.Unconfirmed || !options.Adaptive) return check;
        return At(pitch >= 1.25 ? 1.35 : 0.9);

        (ScaleCheck Status, double? Margin, double? Scale) At(double factor)
        {
            // Remuestrear el modelo óptico Y los píxeles con el mismo operador. Escalar
            // solo el paso de la rejilla ignora la mezcla de luz entre módulos vecinos.
            int w = box.Width, h = box.Height;
            int width = (int)Math.Round(w * factor), height = (int)Math.Round(h * factor);
            double sx = (double)width / w, sy = (double)height / h;
            var index = new int[mask.Length];
            int n = 0;
            for (int i = 0; i < mask.Length; i++) index[i] = mask[i] ? n++ : -1;
            var weights = new List<(int A, int B, int C, int D, float Wa, float Wb, float Wc, float Wd)>();
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    double xx = (x + .5) / sx - .5, yy = (y + .5) / sy - .5;
                    if (xx < 0 || yy < 0 || xx >= w - 1 || yy >= h - 1) continue;
                    int k = (int)yy * w + (int)xx;
                    int a = index[k], b = index[k + 1], c = index[k + w], d = index[k + w + 1];
                    if (a < 0 || b < 0 || c < 0 || d < 0) continue;
                    float dx = (float)(xx - (int)xx), dy = (float)(yy - (int)yy);
                    weights.Add((a, b, c, d, (1 - dx) * (1 - dy), dx * (1 - dy), (1 - dx) * dy, dx * dy));
                }
            var points = weights.ToArray();
            float[] Resample(float[] source)
            {
                var result = new float[points.Length];
                for (int i = 0; i < result.Length; i++)
                {
                    ref readonly var q = ref points[i];
                    result[i] = q.Wa * source[q.A] + q.Wb * source[q.B] + q.Wc * source[q.C] + q.Wd * source[q.D];
                }
                return result;
            }
            var altColumns = columns.Select(Resample).ToArray();
            var altTarget = Resample(target);
            var next = points.Length >= 50 ? Search(format, altColumns, altTarget, options) : null;
            double actualScale = scale * Math.Sqrt(sx * sy);
            var check = CompareScales(first.Best, next?.Best, next?.Margin);
            if (next is null || check == ScaleCheck.Conflict) return (check, next?.Margin, actualScale);

            // Si el orden por campo cambió, uno de los finalistas puede quedar fuera
            // de la cuota. Contrastar la unión de ambas parejas con el modelo completo.
            // Una contradicción firme ya se rechazó arriba y no se puede sobrescribir.
            double Error(int[] choice)
            {
                bool[] dark = format.SymbolOf(choice);
                var prediction = new float[altTarget.Length];
                for (int j = 0; j < dark.Length; j++)
                {
                    if (!dark[j]) continue;
                    var col = altColumns[j];
                    for (int i = 0; i < prediction.Length; i++) prediction[i] += col[i];
                }
                return Model.Residual(prediction, altTarget, null);
            }
            var all = new[] { first.Best, first.Second, next.Best, next.Second }
                .DistinctBy(format.TextOf).Select(pick => (pick, error: Error(pick)))
                .Where(v => v.error > 0 && v.error < double.MaxValue).OrderBy(v => v.error).ToArray();
            if (all.Length < 2) return (ScaleCheck.Unconfirmed, null, actualScale);
            double ratio = all[1].error / all[0].error;
            return (CompareScales(first.Best, all[0].pick, ratio), ratio, actualScale);
        }
    }

    internal static ScaleCheck CompareScales(int[] first, int[]? next, double? margin)
    {
        if (next is null || margin is not >= MinMargin || !double.IsFinite(margin.Value)) return ScaleCheck.Unconfirmed;
        return first.SequenceEqual(next) ? ScaleCheck.Confirmed : ScaleCheck.Conflict;
    }
}
