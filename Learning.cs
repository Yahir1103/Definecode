using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ilsan.DataMatrix;

/// <summary>
/// Aprender, por modelo, que variantes de la escalera leen sus fotos.
///
/// No es una red neuronal: es contar. Un modelo es la misma placa, la misma
/// etiqueta y la misma camara, asi que las variantes que leen se repiten. Se leen
/// unas muestras con la escalera completa, se anota cual gano cada codigo y, con
/// eso en <see cref="ReaderOptions.Learned"/>, el lector prueba primero solo esas.
/// Lo que mas ahorra es el rescate: sin aprender, cada candidato que NO es un
/// codigo se lleva ~64 variantes antes de descartarse.
/// </summary>
public static class Learning
{
    /// <summary>
    /// "contraste x12 otsu" y "contraste x6 otsu" son el mismo filtro a distinta
    /// escala: el factor sale del tamaño del recorte, que varia de foto a foto.
    /// Igual "formato (2.4×)": el margen cambia en cada foto.
    /// </summary>
    public static string KeyOf(string stage) => Regex.Replace(Regex.Replace(stage, @" x[\d.]+", " x"), @" \([\d.]+×\)$", "");

    /// <summary>Las variantes que leyeron, de la que mas codigos saco a la que menos.</summary>
    /// <remarks>
    /// "zona N · formato" va arriba de todo: solo gana en una zona donde los filtros no
    /// leyeron, y ahi tiene que ir antes que ellos. Sus victorias no se comparan con las
    /// de "gris", que suma las de todas las zonas. Quien la quiera despues de los
    /// filtros (zona casi siempre nitida) la baja a mano en el Inspector.
    /// </remarks>
    public static List<string> Rank(IEnumerable<CodeResult> results) => results
        .GroupBy(r => KeyOf(r.Stage))
        .OrderByDescending(g => g.Key.EndsWith(" · formato"))
        .ThenByDescending(g => g.Count())
        .ThenBy(g => g.Key, StringComparer.Ordinal)
        .Select(g => g.Key)
        .ToList();

    /// <param name="Learned">Lo aprendido de TODAS las muestras: lo que se guarda en el modelo.</param>
    /// <param name="Wins">Cuantos codigos saco cada variante.</param>
    /// <param name="Lost">Fotos con menos codigos despues que antes. Deberia ser 0: lo aprendido solo cambia el orden.</param>
    public sealed record Report(
        IReadOnlyList<string> Learned,
        IReadOnlyList<(string Key, int Wins)> Wins,
        int Photos,
        int CodesBefore,
        int CodesAfter,
        double MsBefore,
        double MsAfter,
        int Lost);

    /// <summary>
    /// Lee cada muestra con la escalera completa, aprende, y vuelve a leer cada foto
    /// con lo aprendido DE LAS DEMAS (se deja fuera la propia). Asi el "despues" es
    /// lo que se ganaria con fotos nuevas, no con las que ya vio.
    /// </summary>
    /// <param name="optionsFor">Opciones del modelo para esa foto (zonas incluidas) con ese aprendido.</param>
    public static Report Calibrate(
        IReadOnlyList<string> paths,
        Func<Mat, IReadOnlyList<string>, ReaderOptions> optionsFor,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        var before = new List<IReadOnlyList<CodeResult>>();
        double msBefore = 0, msAfter = 0;
        int codesAfter = 0, lost = 0;

        for (int i = 0; i < paths.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report($"Aprendiendo {i + 1}/{paths.Count}: {Path.GetFileName(paths[i])}");
            using var image = Load(paths[i]);
            using var reader = new DataMatrixReader(optionsFor(image, Array.Empty<string>()));
            if (i == 0)
                reader.Read(image);   // calentar: la primera lectura paga el JIT y no es justo cargarsela al "antes"
            before.Add(reader.Read(image));
            msBefore += reader.LastMs;
        }

        for (int i = 0; i < paths.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report($"Comprobando {i + 1}/{paths.Count}: {Path.GetFileName(paths[i])}");
            var others = Rank(before.Where((_, j) => j != i).SelectMany(r => r));
            using var image = Load(paths[i]);
            using var reader = new DataMatrixReader(optionsFor(image, others));
            int read = reader.Read(image).Count;
            msAfter += reader.LastMs;
            codesAfter += read;
            if (read < before[i].Count)
                lost++;
        }

        var all = before.SelectMany(r => r).ToList();
        var wins = all.GroupBy(r => KeyOf(r.Stage)).Select(g => (g.Key, g.Count())).OrderByDescending(w => w.Item2).ToList();
        int n = Math.Max(1, paths.Count);
        return new Report(Rank(all), wins, paths.Count, all.Count, codesAfter, msBefore / n, msAfter / n, lost);
    }

    private static Mat Load(string path)
    {
        var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
        if (image.Empty())
            throw new IOException($"No se pudo decodificar la imagen: {path}");
        return image;
    }
}
