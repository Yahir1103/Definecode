using OpenCvSharp;

namespace Ilsan.DataMatrix;

/// <summary>
/// Marcador de origen + area de busqueda relativa a el.
///
/// Se define una vez sobre una foto de referencia: un recorte que sirva de ancla
/// (un conector, un componente, una serigrafia — algo que siempre este y siempre
/// igual) y el rectangulo donde vive el codigo. En cada foto nueva se busca el
/// ancla por correlacion y el area de busqueda se desplaza con ella.
///
/// Resuelve dos cosas: el decodificador deja de recorrer la placa entera, y el
/// area sigue a la placa cuando queda corrida en la cinta.
///
/// ponytail: solo traslacion. MatchTemplate no cubre giro ni escala; si las placas
/// llegan giradas hay que pasar a matchTemplate multi-angulo o a features (ORB).
/// </summary>
public sealed class Fiducial : IDisposable
{
    /// <summary>Recorte del ancla, en gris.</summary>
    public Mat Template { get; }

    /// <summary>Donde estaba el ancla en la foto de referencia.</summary>
    public Point Anchor { get; }

    /// <summary>
    /// Areas donde viven los codigos, en coordenadas de la foto de referencia.
    /// Varias porque un mismo tablero suele traer los codigos separados — el
    /// SERIAL en la etiqueta y la TRAZA impresa en otra zona.
    /// </summary>
    public IReadOnlyList<Rect> SearchAreas { get; }

    /// <summary>Correlacion minima para dar por encontrada el ancla (0..1).</summary>
    public double MinScore { get; }

    public Fiducial(Mat reference, Rect marker, IEnumerable<Rect> searchAreas, double minScore = 0.65)
    {
        ArgumentNullException.ThrowIfNull(reference);
        var bounds = new Rect(0, 0, reference.Width, reference.Height);
        marker = marker.Intersect(bounds);
        if (marker.Width < 8 || marker.Height < 8)
            throw new ArgumentException("El marcador de origen es demasiado chico.", nameof(marker));

        var areas = searchAreas.Select(a => a.Intersect(bounds)).Where(a => a.Width > 0 && a.Height > 0).ToList();
        if (areas.Count == 0)
            throw new ArgumentException("Hace falta al menos un area de busqueda.", nameof(searchAreas));

        using var gray = ToGray(reference);
        Template = new Mat(gray, marker).Clone();
        Anchor = new Point(marker.X, marker.Y);
        SearchAreas = areas;
        MinScore = minScore;
    }

    private Fiducial(Mat template, Point anchor, IReadOnlyList<Rect> searchAreas, double minScore)
    {
        Template = template;
        Anchor = anchor;
        SearchAreas = searchAreas;
        MinScore = minScore;
    }

    /// <summary>
    /// Busca el ancla y devuelve TODAS las areas ya desplazadas.
    /// Lista vacía si el ancla no aparece. Una zona fuera de cuadro conserva
    /// su índice con un rectángulo vacío para no desplazar los perfiles.
    /// </summary>
    public List<Rect> Locate(Mat image, out double score) => Locate(image, out score, out _);

    /// <summary>También devuelve el origen observado para aprender desplazamientos relativos.</summary>
    public List<Rect> Locate(Mat image, out double score, out Point? anchor)
    {
        score = 0;
        anchor = null;
        ArgumentNullException.ThrowIfNull(image);
        var areas = new List<Rect>();
        if (image.Width < Template.Width || image.Height < Template.Height)
            return areas;

        using var gray = ToGray(image);
        using var map = new Mat();
        Cv2.MatchTemplate(gray, Template, map, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(map, out _, out double best, out _, out Point at);
        score = best;
        if (best < MinScore)
            return areas;

        anchor = at;
        int dx = at.X - Anchor.X, dy = at.Y - Anchor.Y;
        var bounds = new Rect(0, 0, image.Width, image.Height);
        foreach (var area in SearchAreas)
        {
            var shifted = new Rect(area.X + dx, area.Y + dy, area.Width, area.Height).Intersect(bounds);
            areas.Add(shifted.Width > 0 && shifted.Height > 0 ? shifted : default);
        }
        return areas;
    }

    /// <summary>
    /// La misma ancla con otras areas (en coordenadas de la foto de referencia).
    /// Para anadir una zona a un modelo ya guardado sin volver a recortar el ancla
    /// de otra foto, que la dejaria desplazada.
    /// </summary>
    public Fiducial WithAreas(IEnumerable<Rect> areas)
    {
        var list = areas.Where(a => a.Width > 0 && a.Height > 0).ToList();
        if (list.Count == 0)
            throw new ArgumentException("Hace falta al menos un area de busqueda.", nameof(areas));
        return new Fiducial(Template.Clone(), Anchor, list, MinScore);
    }

    /// <summary>Donde quedo el ancla en esta foto, para dibujarla. null si no aparecio.</summary>
    public Rect? LocateAnchor(Mat image)
    {
        if (image.Width < Template.Width || image.Height < Template.Height)
            return null;
        using var gray = ToGray(image);
        using var map = new Mat();
        Cv2.MatchTemplate(gray, Template, map, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(map, out _, out double best, out _, out Point at);
        return best < MinScore ? null : new Rect(at.X, at.Y, Template.Width, Template.Height);
    }

    // ---------- receta en un solo archivo ----------

    public void Save(string path)
    {
        Cv2.ImEncode(".png", Template, out byte[] png);
        var lines = new List<string>
        {
            "ilsan-datamatrix-receta 2",
            $"anchor {Anchor.X} {Anchor.Y}",
            $"score {MinScore.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            $"areas {SearchAreas.Count}",
        };
        lines.AddRange(SearchAreas.Select(a => $"area {a.X} {a.Y} {a.Width} {a.Height}"));
        lines.Add(Convert.ToBase64String(png));
        File.WriteAllLines(path, lines);
    }

    public static Fiducial Load(string path)
    {
        string[] lines = File.ReadAllLines(path);
        if (lines.Length < 5 || !lines[0].StartsWith("ilsan-datamatrix-receta"))
            throw new InvalidDataException($"No parece una receta: {path}");

        var anchor = lines[1].Split(' ');
        var point = new Point(int.Parse(anchor[1]), int.Parse(anchor[2]));

        // v1 tenia un area sola; se sigue leyendo para no invalidar recetas viejas.
        if (lines[0].EndsWith(" 1"))
        {
            var one = lines[2].Split(' ');
            return new Fiducial(
                Cv2.ImDecode(Convert.FromBase64String(lines[4]), ImreadModes.Grayscale),
                point,
                new[] { new Rect(int.Parse(one[1]), int.Parse(one[2]), int.Parse(one[3]), int.Parse(one[4])) },
                double.Parse(lines[3].Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture));
        }

        double score = double.Parse(lines[2].Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
        int count = int.Parse(lines[3].Split(' ')[1]);
        var areas = new List<Rect>();
        for (int i = 0; i < count; i++)
        {
            var n = lines[4 + i].Split(' ');
            areas.Add(new Rect(int.Parse(n[1]), int.Parse(n[2]), int.Parse(n[3]), int.Parse(n[4])));
        }
        var template = Cv2.ImDecode(Convert.FromBase64String(lines[4 + count]), ImreadModes.Grayscale);
        return new Fiducial(template, point, areas, score);
    }

    private static Mat ToGray(Mat image)
    {
        if (image.Channels() == 1)
            return image.Clone();
        var gray = new Mat();
        Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
        return gray;
    }

    public void Dispose() => Template.Dispose();
}
