using OpenCvSharp;
using Size = OpenCvSharp.Size;

namespace Ilsan.DataMatrix;

/// <summary>
/// Localiza candidatos a simbolo cuando el decodificador no encuentra nada en el
/// cuadro completo.
///
/// El caso que resuelve: una captura reescalada (p.ej. pantallazo AOI de 1200x879)
/// donde el Data Matrix mide 23 px. A esa escala el localizador de ZXing no ve una
/// mota tan chica perdida entre el resto de la placa, pero si se recorta ajustado
/// y se amplia, decodifica sin problema.
///
/// Heuristica: un Data Matrix, tras umbralizar y cerrar, es una mancha oscura
/// densa y casi cuadrada. Se sacan los mejores candidatos por esa forma.
/// </summary>
public static class Locator
{
    private const int MinSide = 10;    // debajo de esto no quedan modulos que leer
    private const int MaxSide = 260;   // mas grande ya lo saca la escalera normal

    public static List<Rect> Candidates(Mat gray, int max = 20)
    {
        using var binary = new Mat();
        Cv2.AdaptiveThreshold(gray, binary, 255, AdaptiveThresholdTypes.MeanC, ThresholdTypes.BinaryInv, 25, 10);

        // Cerrar une los modulos sueltos en un solo bloque; sin esto cada modulo
        // seria su propio contorno y no habria forma que medir.
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(2, 2));
        using var blobs = new Mat();
        Cv2.MorphologyEx(binary, blobs, MorphTypes.Close, kernel, iterations: 1);

        // List, no External: el simbolo suele quedar ENCERRADO dentro del contorno
        // de la placa o de la etiqueta, y External solo devuelve los de mas afuera.
        Cv2.FindContours(blobs, out Point[][] contours, out _,
            RetrievalModes.List, ContourApproximationModes.ApproxSimple);

        var scored = new List<(double Score, Rect Box)>();
        foreach (var contour in contours)
        {
            var box = Cv2.BoundingRect(contour);
            int shortSide = Math.Min(box.Width, box.Height);
            int longSide = Math.Max(box.Width, box.Height);
            if (shortSide < MinSide || shortSide > MaxSide || longSide == 0)
                continue;

            double squareness = (double)shortSide / longSide;
            if (squareness < 0.65)
                continue;

            double fill = Cv2.ContourArea(contour) / (box.Width * (double)box.Height);
            if (fill < 0.35)
                continue;

            scored.Add((squareness * fill, Expand(box, gray.Size())));
        }

        return scored
            .OrderByDescending(c => c.Score)
            .Take(max)
            .Select(c => c.Box)
            .ToList();
    }

    /// <summary>Margen del 30%: Data Matrix necesita zona de silencio alrededor.</summary>
    private static Rect Expand(Rect box, Size limit)
    {
        int margin = Math.Max(4, (int)(Math.Max(box.Width, box.Height) * 0.3));
        var grown = new Rect(box.X - margin, box.Y - margin, box.Width + 2 * margin, box.Height + 2 * margin);
        return grown.Intersect(new Rect(0, 0, limit.Width, limit.Height));
    }
}
