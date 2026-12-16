using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ilsan.DataMatrix;

/// <summary>
/// Aprende el orden de las variantes y mide combinaciones concretas en recortes
/// de cada zona. Los perfiles complementan el orden manual y la escalera completa.
/// </summary>
public static partial class Learning
{
    /// <summary>
    /// "contraste x12 otsu" y "contraste x6 otsu" son el mismo filtro a distinta
    /// escala: el factor sale del tamaño del recorte, que varia de foto a foto.
    /// Igual "formato (2.4×)": el margen cambia en cada foto.
    /// </summary>
    public static string KeyOf(string stage) => Regex.Replace(Regex.Replace(stage, @" x[\d.,]+", " x"), @" \([\d.,]+×\)$", "");

    /// <summary>Las variantes que leyeron, de la que mas codigos saco a la que menos.</summary>
    /// <remarks>
    /// "zona N · formato" va arriba de todo: solo gana en una zona donde los filtros no
    /// leyeron, y ahi tiene que ir antes que ellos. Sus victorias no se comparan con las
    /// de "gris", que suma las de todas las zonas. Quien la quiera despues de los
    /// filtros (zona casi siempre nitida) la baja a mano en el Inspector.
    /// </remarks>
    public static List<string> Rank(IEnumerable<CodeResult> results) => results
        .Where(r => !r.Trimmed)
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
        int Lost)
    {
        public List<ZoneProfile> Profiles { get; init; } = new();

        /// <summary>Fotos sin pérdida de cantidad pero con sustitución de código o de zona.</summary>
        public int Changed { get; init; }
    }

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
        CancellationToken token = default) =>
        Calibrate(paths, (_, image, learned) => optionsFor(image, learned), progress, token);

    /// <summary>Versión para modelos que validan el contenido en función del archivo.</summary>
    public static Report Calibrate(
        IReadOnlyList<string> paths,
        Func<string, Mat, IReadOnlyList<string>, ReaderOptions> optionsFor,
        IProgress<string>? progress = null,
        CancellationToken token = default)
    {
        var before = new List<IReadOnlyList<CodeResult>>();
        var samples = new List<Observation>();
        double msBefore = 0, msAfter = 0;
        int codesAfter = 0, lost = 0, changed = 0;

        for (int i = 0; i < paths.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report($"Aprendiendo {i + 1}/{paths.Count}: {Path.GetFileName(paths[i])}");
            using var image = Load(paths[i]);
            var options = optionsFor(paths[i], image, Array.Empty<string>()) with
            {
                Learned = Array.Empty<string>(), Profiles = Array.Empty<ZoneProfile>(),
            };
            using var reader = new DataMatrixReader(options);
            if (i == 0)
                reader.Read(image);   // calentar: la primera lectura paga el JIT y no es justo cargarsela al "antes"
            before.Add(reader.Read(image));
            msBefore += reader.LastMs;
            samples.AddRange(Measure(i, image, reader, options, before[i], token));
        }

        for (int i = 0; i < paths.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report($"Comprobando {i + 1}/{paths.Count}: {Path.GetFileName(paths[i])}");
            var others = Rank(before.Where((_, j) => j != i).SelectMany(r => r));
            using var image = Load(paths[i]);
            var options = optionsFor(paths[i], image, others) with
            {
                Learned = others, Profiles = ProfilesOf(samples.Where(s => s.Photo != i)),
            };
            using var reader = new DataMatrixReader(options);
            var after = reader.Read(image);
            msAfter += reader.LastMs;
            codesAfter += after.Count;
            if (after.Count < before[i].Count)
                lost++;
            else if (!Preserves(before[i], after))
                changed++;
        }

        var all = before.SelectMany(r => r).ToList();
        var wins = all.Where(r => !r.Trimmed).GroupBy(r => KeyOf(r.Stage))
            .Select(g => (g.Key, g.Count())).OrderByDescending(w => w.Item2).ToList();
        int n = Math.Max(1, paths.Count);
        return new Report(Rank(all), wins, paths.Count, all.Count, codesAfter, msBefore / n, msAfter / n, lost)
        {
            Profiles = ProfilesOf(samples), Changed = changed,
        };
    }

    internal static bool Preserves(IReadOnlyList<CodeResult> before, IReadOnlyList<CodeResult> after) =>
        before.All(a => after.Any(b => a.Text == b.Text && a.Format == b.Format && a.Zone == b.Zone
            && a.PatternName == b.PatternName && (!b.IsInferred || a.IsInferred) && (!b.Trimmed || a.Trimmed)));

    private static Mat Load(string path)
    {
        var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
        if (image.Empty())
        {
            image.Dispose();
            throw new IOException($"No se pudo decodificar la imagen: {path}");
        }
        return image;
    }
}
