using OpenCvSharp;
using Size = OpenCvSharp.Size;

namespace Ilsan.DataMatrix;

/// <summary>Cuanto esfuerzo se le mete a un frame antes de rendirse.</summary>
public enum Effort
{
    /// <summary>
    /// Gris + contraste, resolucion nativa. Ojo: el rescate de simbolos chicos
    /// (<see cref="ReaderOptions.RescueSmallSymbols"/>) corre en Thorough sobre cada
    /// candidato aunque se pida Fast. Para video en vivo, apagar tambien el rescate.
    /// </summary>
    Fast,
    /// <summary>Agrega deblur, y el nivel pesado solo si el recorte es chico. Default.</summary>
    Balanced,
    /// <summary>Todo, sin cortar al primer acierto. Para fotos fijas.</summary>
    Thorough,
}

/// <summary>Una version de la imagen lista para pasarle al decodificador.</summary>
/// <param name="Image">Valida SOLO hasta la siguiente iteracion; el enumerador la libera.</param>
/// <param name="Label">De donde salio, para diagnostico ("unsharp x2 otsu").</param>
/// <param name="Scale">Factor aplicado; se usa para mapear esquinas de vuelta.</param>
/// <param name="TryGlobal">Si vale la pena gastar tambien un pase con binarizador global.</param>
public readonly record struct Variant(Mat Image, string Label, double Scale, bool TryGlobal);

/// <summary>
/// Escalera de restauracion de imagen para Data Matrix dañados o borrosos.
///
/// INVARIANTE: nunca se reduce la imagen. El modulo de estos codigos esta en el
/// limite de resolucion y un downscale lo vuelve sub-pixel — se pierde el codigo
/// entero. Solo se hace upscale acotado, y solo cuando el recorte ya es chico.
/// (ZXing trae su propia piramide interna con TryDownscale; esa si se deja.)
///
/// El enumerador es perezoso a proposito: si el nivel 1 ya acerto, los niveles
/// caros nunca se calculan.
/// </summary>
public static class Restoration
{
    /// <summary>Debajo de este lado corto, el recorte se considera chico y entra el nivel pesado.</summary>
    public const int SmallSide = 540;
    private const int MaxUpscaleDim = 1600;
    private const int MaxThoroughDim = 3500;

    public static IEnumerable<Variant> Variants(Mat gray, Effort effort)
    {
        // Nivel 1 — gris nativo, la pasada mas barata.
        yield return new Variant(gray, "gris", 1.0, TryGlobal: true);

        // Nivel 2 — contraste local, aun resolucion nativa.
        using var clahe = new Mat();
        using (var op = Cv2.CreateCLAHE(2.0, new Size(8, 8)))
            op.Apply(gray, clahe);
        yield return new Variant(clahe, "contraste", 1.0, TryGlobal: true);

        if (effort == Effort.Fast)
            yield break;

        // Nivel 3 — deblur. Este es el que rescata los borrosos de camara en mano.
        using var unsharp = Unsharp(gray, sigma: 1.0, amount: 1.8);
        yield return new Variant(unsharp, "unsharp", 1.0, TryGlobal: true);

        // Nivel 3b — deblur agresivo. Solo en Thorough: mete mucho ruido y en un
        // codigo apenas borroso estorba, pero es lo unico que saca los muy movidos.
        using var unsharpHard = effort == Effort.Thorough ? Unsharp(gray, sigma: 2.5, amount: 2.5) : null;
        if (unsharpHard is not null)
            yield return new Variant(unsharpHard, "unsharp fuerte", 1.0, TryGlobal: true);

        // Nivel 4 — pesado: solo con recorte chico, o cuando se pidio thorough.
        double scale = UpscaleFactor(gray.Size(), effort);
        bool small = Math.Min(gray.Width, gray.Height) < SmallSide;
        if (effort != Effort.Thorough && scale <= 1.0 && !small)
            yield break;

        var sources = new List<(string, Mat)> { ("gris", gray), ("contraste", clahe), ("unsharp", unsharp) };
        if (unsharpHard is not null)
            sources.Add(("unsharp fuerte", unsharpHard));

        foreach (double factor in ScaleLadder(scale, small))
        {
            foreach (var (name, source) in sources)
            {
                using var scaled = Resize(source, factor);
                string label = factor > 1.0 ? $"{name} x{factor:0.##}" : name;

                if (factor > 1.0)
                    yield return new Variant(scaled, label, factor, TryGlobal: effort == Effort.Thorough);

                foreach (var variant in Binarized(scaled, label, factor, effort))
                    yield return variant;
            }
        }
    }

    /// <summary>Umbralizados + cierre morfologico, que es lo que repara modulos rotos o debiles.</summary>
    private static IEnumerable<Variant> Binarized(Mat gray, string label, double scale, Effort effort)
    {
        using var otsu = new Mat();
        Cv2.Threshold(gray, otsu, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);
        yield return new Variant(otsu, $"{label} otsu", scale, TryGlobal: false);

        // Cierra huecos de un modulo: impresion debil, tinta saltada, rayon fino.
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(2, 2));
        using var closed = new Mat();
        Cv2.MorphologyEx(otsu, closed, MorphTypes.Close, kernel);
        yield return new Variant(closed, $"{label} otsu close", scale, TryGlobal: false);

        if (Math.Min(gray.Width, gray.Height) <= 31)
            yield break;

        using var adaptive = new Mat();
        Cv2.AdaptiveThreshold(gray, adaptive, 255, AdaptiveThresholdTypes.GaussianC, ThresholdTypes.Binary, 31, 5);
        yield return new Variant(adaptive, $"{label} adaptG31", scale, TryGlobal: false);

        if (effort != Effort.Thorough)
            yield break;

        using var adaptiveClosed = new Mat();
        Cv2.MorphologyEx(adaptive, adaptiveClosed, MorphTypes.Close, kernel);
        yield return new Variant(adaptiveClosed, $"{label} adaptG31 close", scale, TryGlobal: false);
    }

    /// <summary>Mascara de enfoque. sigma = que tan ancho es el desenfoque a revertir.</summary>
    private static Mat Unsharp(Mat gray, double sigma, double amount)
    {
        using var soft = new Mat();
        Cv2.GaussianBlur(gray, soft, new Size(0, 0), sigma);
        var sharp = new Mat();
        Cv2.AddWeighted(gray, amount, soft, -(amount - 1.0), 0, sharp);
        return sharp;
    }

    /// <summary>
    /// Factores de ampliacion a probar. Mas ampliacion NO es monotonamente mejor:
    /// la interpolacion inventa detalle y el que acierta depende del simbolo.
    /// Medido: un codigo decodifica a x3 y no a x3.5; otro solo sale a x12.
    /// Por eso en recortes chicos se prueban dos. Nunca se amplia una imagen
    /// grande — ahi la lista es un solo factor de 1.0.
    /// </summary>
    private static IEnumerable<double> ScaleLadder(double scale, bool small)
    {
        yield return scale;
        if (!small)
            yield break;

        // Medido sobre un simbolo de 22 px que fallaba: decodifica a x6 y x10,
        // no a x3 ni a x12. Con dos factores caia justo en el hueco; el del medio
        // es el que lo rescata.
        double half = Math.Round(scale / 2, 2);
        if (half >= 1.5 && Math.Abs(half - scale) > 0.3)
            yield return half;

        if (Math.Abs(scale - 3.0) > 0.3 && Math.Abs(half - 3.0) > 0.3)
            yield return 3.0;
    }

    /// <summary>Factor de upscale acotado. Devuelve 1.0 si no vale la pena escalar.</summary>
    public static double UpscaleFactor(Size size, Effort effort)
    {
        int shortSide = Math.Min(size.Width, size.Height);
        int longSide = Math.Max(size.Width, size.Height);
        if (longSide <= 0)
            return 1.0;

        double factor;
        if (shortSide < SmallSide)
            // El tope alto importa: un simbolo de 23 px en una captura reescalada
            // necesita ~12x para que ZXing vea los modulos. Con tope 3x no salia.
            factor = Math.Clamp(480.0 / shortSide, 1.5, 12.0);
        else if (effort == Effort.Thorough)
            factor = 1.5;
        else
            return 1.0;

        int maxDim = effort == Effort.Thorough ? MaxThoroughDim : MaxUpscaleDim;
        if (longSide * factor > maxDim)
            factor = (double)maxDim / longSide;

        return factor > 1.05 ? Math.Round(factor, 2) : 1.0;
    }

    private static Mat Resize(Mat image, double scale)
    {
        if (scale <= 1.0)
            return image.Clone();

        // ponytail: probado ampliar en dos pasos de sqrt(scale) para factores
        // grandes. Sobre 341 capturas reales: 12 fotos ganadas, 8 perdidas, neto
        // +1 punto — ruido, no mejora. Se queda en un solo paso. Correr AMBOS
        // caminos si daria +3.5 puntos (union 254/341), al doble de coste.
        var resized = new Mat();
        Cv2.Resize(image, resized, new Size(0, 0), scale, scale, InterpolationFlags.Cubic);
        return resized;
    }
}
