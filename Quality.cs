using OpenCvSharp;

namespace Ilsan.DataMatrix;

/// <summary>
/// Nota de una lectura: A a D, o F. NO es la ISO/IEC 15415 (esa pide un verificador
/// calibrado y luz controlada); junta dos cosas que el lector ya puede medir en la foto:
/// <list type="bullet">
/// <item>Contraste: p95 - p5 del gris dentro del simbolo, con los cortes de la ISO
/// (A &gt;= 70 %, B &gt;= 55, C &gt;= 40, D &gt;= 20, F por debajo).</item>
/// <item>Lectura: el simbolo solo, recortado, se lee en gris (A), con contraste o
/// enfoque (B), solo con lo pesado de la escalera (C), o ni asi y se dedujo por
/// formato (F).</item>
/// </list>
/// La nota es la peor de las dos. Sirve para la tendencia: la misma placa pasando de
/// A a C avisa de que la impresion o la camara se degradan antes de que salgan NG.
/// </summary>
public static class Quality
{
    public static char OfContrast(double contrast) =>
        double.IsNaN(contrast) ? 'A'   // no se pudo medir: que decida la lectura
        : contrast >= 0.70 ? 'A' : contrast >= 0.55 ? 'B' : contrast >= 0.40 ? 'C' : contrast >= 0.20 ? 'D' : 'F';

    public static char Worst(char a, char b) => (char)Math.Max(a, b);

    /// <returns>0 a 1, o NaN si las esquinas no dejan medir.</returns>
    public static double Contrast(Mat image, Point[] corners)
    {
        if (corners.Length < 3)
            return double.NaN;
        var hull = Cv2.ConvexHull(corners);
        var box = Cv2.BoundingRect(hull).Intersect(new Rect(0, 0, image.Width, image.Height));
        if (box.Width < 3 || box.Height < 3)
            return double.NaN;

        using var crop = new Mat(image, box);
        using var gray = new Mat();
        if (crop.Channels() == 1)
            crop.CopyTo(gray);
        else
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        using var mask = new Mat(box.Size, MatType.CV_8UC1, Scalar.Black);
        Cv2.FillConvexPoly(mask, hull.Select(p => new Point(p.X - box.X, p.Y - box.Y)).ToArray(), Scalar.White);
        using var hist = new Mat();
        Cv2.CalcHist(new[] { gray }, new[] { 0 }, mask, hist, 1, new[] { 256 }, new[] { new Rangef(0, 256) });
        hist.GetArray(out float[] counts);

        double total = counts.Sum();
        if (total == 0)
            return double.NaN;
        int Percentile(double q)
        {
            double sum = 0;
            for (int v = 0; v < 256; v++)
                if ((sum += counts[v]) >= q * total)
                    return v;
            return 255;
        }
        // Percentiles y no min/max: un reflejo o una mota no cambian la nota.
        return (Percentile(0.95) - Percentile(0.05)) / 255.0;
    }
}
