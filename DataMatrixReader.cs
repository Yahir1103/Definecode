using System.Diagnostics;
using OpenCvSharp;
using ZXingCpp;

namespace Ilsan.DataMatrix;

/// <summary>Un codigo leido. El texto sale verbatim: los patrones filtran y etiquetan, nunca corrigen.</summary>
/// <param name="PatternName">Patron que caso, o null si no habia patrones configurados.</param>
/// <param name="Corners">Esquinas en coordenadas del frame original.</param>
/// <param name="Stage">Que variante lo saco ("unsharp x2 otsu", "libdmtx"), para diagnostico.</param>
/// <param name="Trimmed">
/// true si la lectura traia basura alrededor del payload y se recorto. El texto
/// devuelto son caracteres LEIDOS, nunca inventados — pero una lectura recortada
/// merece revisarse antes de darla por buena.
/// </param>
public sealed record CodeResult(
    string Text,
    string Format,
    string? PatternName,
    Point[] Corners,
    string Stage,
    double ElapsedMs,
    bool Trimmed = false)
{
    /// <summary>Nota de A a D, o F (ver <see cref="Quality"/>). '-' si no se califico.</summary>
    public char Grade { get; init; } = '-';

    /// <summary>Contraste del simbolo en la foto, 0 a 1 (NaN si no se pudo medir).</summary>
    public double Contrast { get; init; } = double.NaN;
}

public sealed class ReaderOptions
{
    /// <summary>Patrones aceptados. Lista vacia = no se filtra ni se etiqueta nada.</summary>
    public IReadOnlyList<CodePattern> Patterns { get; init; } = CodePatterns.Mes;

    /// <summary>true = descarta lo que no case. false = lo devuelve con PatternName null.</summary>
    public bool RequirePatternMatch { get; init; } = true;

    /// <summary>
    /// Aceptar lecturas donde el patron aparece DENTRO de un texto mas largo,
    /// recortando la basura de alrededor (marcadas con <see cref="CodeResult.Trimmed"/>).
    /// false por defecto: una lectura sucia suele ser señal de que algo va mal,
    /// y es mejor no leer que leer a medias sin enterarse.
    /// </summary>
    public bool AllowTrimmed { get; init; }

    /// <summary>
    /// Cuantos codigos se esperan en el cuadro. Es un tope de parada: en cuanto se
    /// juntan, el lector deja de trabajar — no sigue probando variantes ni recorre
    /// candidatos de mas. Ponerlo en el numero real (2 por placa: SERIAL + TRAZA)
    /// es la forma mas barata de que no lea cosas innecesarias.
    /// </summary>
    public int MaxCodes { get; init; } = 1;
    public Effort Effort { get; init; } = Effort.Balanced;

    /// <summary>Motor libdmtx en paralelo. Especialista ECC200: rescata lo que ZXing no saca.</summary>
    public bool UseLibDmtx { get; init; } = true;

    /// <summary>
    /// Zonas donde buscar, en orden. Vacio = imagen completa. Se recorren hasta
    /// juntar <see cref="MaxCodes"/>; varias porque los codigos de una placa suelen
    /// estar separados (el SERIAL en la etiqueta, la TRAZA impresa en otro lado).
    /// </summary>
    public IReadOnlyList<Rect> Rois { get; init; } = Array.Empty<Rect>();

    /// <summary>Atajo para una sola zona. Escribe en <see cref="Rois"/>.</summary>
    public Rect? Roi
    {
        init => Rois = value is null ? Array.Empty<Rect>() : new[] { value.Value };
    }

    /// <summary>
    /// Si el ROI no dio nada, reintentar sobre la imagen completa. true (default)
    /// trata el ROI como acelerador; false, como filtro estricto — solo tiene
    /// sentido si el ROI existe para EXCLUIR codigos vecinos.
    /// </summary>
    public bool RoiFallback { get; init; } = true;

    /// <summary>
    /// Si la escalera no encontro nada, buscar simbolos chicos en el cuadro y
    /// reintentar sobre cada recorte ampliado (ver <see cref="Locator"/>).
    /// Es lo que rescata capturas reescaladas donde el codigo mide ~20 px.
    /// </summary>
    public bool RescueSmallSymbols { get; init; } = true;

    /// <summary>
    /// Variantes que suelen leer en este modelo, aprendidas de muestras (ver
    /// <see cref="Learning"/>). Si hay, primero se prueba SOLO con ellas —tambien
    /// en el rescate, que es donde se va el tiempo—, y el resto de la escalera
    /// queda de respaldo para lo que falte: nunca se lee menos que sin aprender.
    /// </summary>
    public IReadOnlyList<string> Learned { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Lectura por formato (ver <see cref="FormatDecoder"/> y <see cref="DataFormat"/>):
    /// si una ZONA termina sin codigo, se deduce cual de los textos que permite el
    /// formato explica la imagen. Para codigos de ~1 px por modulo, que no se pueden
    /// leer. Vacio = apagado. Solo con <see cref="Rois"/>: en la foto entera no hay
    /// donde buscar. Cuesta ~0.5 s si lo encuentra y ~2.5 s por zona y formato si no.
    /// </summary>
    public IReadOnlyList<string> Formats { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Lector de Data Matrix / QR pensado para etiquetas dañadas o borrosas.
///
/// Dos motores en paralelo (ZXing-C++ y libdmtx) sobre una escalera de variantes
/// de imagen (<see cref="Restoration"/>), cortando en cuanto se llena el cupo.
///
/// NO es thread-safe: una instancia por hilo.
/// </summary>
public sealed class DataMatrixReader : IDisposable
{
    private const string NoHits = "sin detecciones";

    private readonly ReaderOptions _options;
    private readonly BarcodeReader _reader;
    private readonly List<DataFormat> _formats;

    public long DecodeCalls { get; private set; }
    public long Hits { get; private set; }
    public string LastStage { get; private set; } = "-";
    public double LastMs { get; private set; }

    public DataMatrixReader(ReaderOptions? options = null)
    {
        _options = options ?? new ReaderOptions();
        // Un formato mal escrito truena aqui, no a mitad de una carpeta.
        _formats = _options.Formats.Select(DataFormat.Parse).ToList();
        _reader = new BarcodeReader
        {
            Formats = new BarcodeFormats(new[] { BarcodeFormat.DataMatrix, BarcodeFormat.QRCode }),
            TryRotate = true,
            TryInvert = true,
            TryDownscale = true,   // piramide interna de ZXing: esta si, ver Restoration
            TextMode = TextMode.HRI,
            IsPure = false,
            // Holgura sobre MaxCodes para que varios codigos en cuadro salgan en un solo pase.
            MaxNumberOfSymbols = Math.Max(1, _options.MaxCodes) + 4,
        };
    }

    public IReadOnlyList<CodeResult> Read(string imagePath)
    {
        // Los bytes se leen con .NET, no con Cv2.ImRead: imread pasa la ruta como
        // char* estrecho y truena con nombres no-ASCII (coreano, acentos), que aqui
        // son lo normal — "EBR80757432_상부_...jpg".
        byte[] bytes = File.ReadAllBytes(imagePath);
        using var image = Cv2.ImDecode(bytes, ImreadModes.Color);
        if (image.Empty())
            throw new IOException($"No se pudo decodificar la imagen: {imagePath}");
        return Read(image);
    }

    public IReadOnlyList<CodeResult> Read(ReadOnlySpan<byte> encoded)
    {
        using var image = Cv2.ImDecode(encoded.ToArray(), ImreadModes.Color);
        if (image.Empty())
            throw new ArgumentException("Los bytes no son una imagen valida.", nameof(encoded));
        return Read(image);
    }

    /// <summary>Decodifica un frame BGR o gris.</summary>
    public IReadOnlyList<CodeResult> Read(Mat image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var watch = Stopwatch.StartNew();
        DecodeCalls++;

        var full = new Rect(0, 0, image.Width, image.Height);
        int maxCodes = Math.Max(1, _options.MaxCodes);
        var areas = _options.Rois
            .Select(r => r.Intersect(full))
            .Where(r => r.Width > 0 && r.Height > 0)
            .ToList();
        if (areas.Count == 0)
            areas.Add(full);

        var found = new Dictionary<string, CodeResult>();
        string stage = NoHits;
        bool zoned = _options.Rois.Count > 0;
        var done = new bool[areas.Count];

        // Con lo aprendido, dos pasadas: primero solo esas variantes y, si aun
        // faltan codigos, el RESTO de la escalera (no se repite nada).
        foreach (bool? pass in Passes)
        {
            for (int i = 0; i < areas.Count && found.Count < maxCodes; i++)
            {
                if (done[i])
                    continue;
                // Con zonas explicitas, cada zona para en cuanto da UN codigo: se
                // dibuja una zona por codigo, asi que seguir rascando la misma zona
                // es trabajo tirado (y arriesga leer algo que no toca). Sin zonas,
                // el unico tope es MaxCodes.
                int before = found.Count;
                int stopAt = zoned ? Math.Min(found.Count + 1, maxCodes) : maxCodes;
                // Zona que se lee por formato (aprendido o puesto a mano): antes o
                // despues de sus filtros segun donde este en la lista.
                bool format = pass == true && FormatLearned(i);
                if (format && FormatBeforeFilters(i) && FormatIn(image, i, areas[i], found) is { } first)
                {
                    done[i] = true;
                    if (stage == NoHits)
                        stage = first.Stage;
                    continue;
                }
                ReadIn(image, areas[i], found, stopAt, ref stage, pass);
                done[i] = zoned && found.Count > before;
                if (format && !done[i] && !FormatBeforeFilters(i) && FormatIn(image, i, areas[i], found) is { } after)
                {
                    done[i] = true;
                    if (stage == NoHits)
                        stage = after.Stage;
                }
            }
        }

        // Ultimo recurso por zona, antes de rascar la foto entera: deducir por formato.
        for (int i = 0; zoned && _formats.Count > 0 && i < areas.Count && found.Count < maxCodes; i++)
        {
            if (!done[i] && !FormatLearned(i) && FormatIn(image, i, areas[i], found) is { } hit && stage == NoHits)
                stage = hit.Stage;
        }

        // Las zonas son un acelerador, no un filtro. Si no salio nada se mira el
        // resto: medido, un ancla mal encontrada hacia perder 13-17 fotos de 341
        // que sin zona si se leian. Poner RoiFallback=false solo si las zonas
        // existen para EXCLUIR codigos vecinos, no para ir mas rapido.
        if (found.Count == 0 && _options.RoiFallback && (areas.Count > 1 || areas[0] != full))
        {
            ReadIn(image, full, found, maxCodes, ref stage, pass: null);
            if (found.Count > 0)
                stage += " (fuera de las zonas)";
        }

        var graded = found.Values.Select(r => Graded(image, r)).ToList();
        LastMs = watch.Elapsed.TotalMilliseconds;
        LastStage = stage;
        if (found.Count > 0)
            Hits++;

        return graded.Select(r => r with { ElapsedMs = LastMs }).ToList();
    }

    private CodeResult Graded(Mat image, CodeResult result)
    {
        // libdmtx marca la zona entera, no el simbolo: su contraste no diria nada.
        double contrast = result.Stage == LibDmtx ? double.NaN : Quality.Contrast(image, result.Corners);
        char reading = result.Stage.Contains(" · " + FormatStage) ? 'F'
            : result.Stage == "gris" ? 'A'
            : Probe(image, result);
        return result with { Contrast = contrast, Grade = Quality.Worst(reading, Quality.OfContrast(contrast)) };
    }

    /// <summary>
    /// Que tan facil se lee el simbolo, sin importar el orden de la escalera (con lo
    /// aprendido puede leer primero "contraste" algo que en gris ya salia): se vuelve
    /// a probar solo, recortado con su zona de silencio, con lo de resolucion nativa.
    /// </summary>
    /// <returns>A si sale en gris, B con contraste o enfoque, C si necesita mas.</returns>
    private char Probe(Mat image, CodeResult result)
    {
        var box = Cv2.BoundingRect(result.Corners);
        int pad = Math.Max(box.Width, box.Height) / 3;
        box = new Rect(box.X - pad, box.Y - pad, box.Width + 2 * pad, box.Height + 2 * pad)
            .Intersect(new Rect(0, 0, image.Width, image.Height));
        if (box.Width < 8 || box.Height < 8)
            return 'C';

        using var crop = new Mat(image, box);
        using var gray = new Mat();
        if (crop.Channels() == 1)
            crop.CopyTo(gray);
        else
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);
        var probe = new Dictionary<string, CodeResult>();
        // Balanced da gris, contraste y unsharp a resolucion nativa antes de lo pesado.
        foreach (var variant in Restoration.Variants(gray, Effort.Balanced).Take(3))
        {
            Collect(variant, box, probe, Binarizer.LocalAverage, 2);
            Collect(variant, box, probe, Binarizer.GlobalHistogram, 2);
            if (probe.ContainsKey(result.Text))
                return variant.Label == "gris" ? 'A' : 'B';
            probe.Clear();
        }
        return 'C';
    }

    /// <summary>
    /// Busca dentro de una zona, acumulando en <paramref name="found"/>.
    /// Para cuando <paramref name="found"/> llega a <paramref name="stopAt"/>.
    /// </summary>
    private void ReadIn(Mat image, Rect rect, Dictionary<string, CodeResult> found, int stopAt, ref string stage, bool? pass)
    {
        int maxCodes = Math.Max(1, stopAt);

        using var crop = rect == new Rect(0, 0, image.Width, image.Height) ? image.Clone() : new Mat(image, rect);
        using var gray = new Mat();
        if (crop.Channels() == 1)
            crop.CopyTo(gray);
        else
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);

        // libdmtx arranca desde el inicio y corre en paralelo a ZXing sobre el
        // mismo gris. Solo si aun no hay ningun codigo: es el unico caso en que
        // su resultado se usa (ver abajo), p.ej. en la zona 2 ya no hace falta.
        Task<List<CodeResult>>? dmtxTask = null;
        if (_options.UseLibDmtx && found.Count == 0 && Allowed(LibDmtx, pass))
        {
            var copy = gray.Clone();
            int budgetMs = DmtxBudgetMs;
            dmtxTask = Task.Run(() =>
            {
                try { return DecodeWithLibDmtx(copy, rect, budgetMs, maxCodes); }
                finally { copy.Dispose(); }
            });
        }

        foreach (var variant in Ordered(Restoration.Variants(gray, _options.Effort), pass, ""))
        {
            Collect(variant, rect, found, Binarizer.LocalAverage, maxCodes);
            if (variant.TryGlobal)
                Collect(variant, rect, found, Binarizer.GlobalHistogram, maxCodes);

            // Se guarda la PRIMERA variante que acerto: es la mas barata que funciono,
            // que es el dato util. En Thorough el recorrido sigue, pero el stage no cambia.
            if (found.Count > 0 && stage == NoHits)
                stage = variant.Label;
            // MaxCodes corta en TODOS los modos, tambien en Thorough: "thorough"
            // significa probar variantes mas caras, no seguir leyendo de mas.
            if (found.Count >= maxCodes)
                break;
        }

        // Nivel de rescate: faltan codigos. Puede que el simbolo sea una mota que
        // el localizador de ZXing no ve; se buscan candidatos por forma y se
        // reintenta sobre cada uno ampliado. Con MaxCodes=1 (el default) esto solo
        // corre si no salio nada; pedir varios codigos implica pagarlo siempre.
        if (found.Count < maxCodes && _options.RescueSmallSymbols && RescueAllowed(pass))
        {
            foreach (var box in Locator.Candidates(gray))
            {
                var candidateRoi = new Rect(rect.X + box.X, rect.Y + box.Y, box.Width, box.Height);
                if (AlreadyRead(found, candidateRoi))
                    continue;
                using var candidate = new Mat(gray, box);

                int before = found.Count;
                foreach (var variant in Ordered(Restoration.Variants(candidate, Effort.Thorough), pass, Located))
                {
                    Collect(variant, candidateRoi, found, Binarizer.LocalAverage, maxCodes, Located);
                    if (variant.TryGlobal)
                        Collect(variant, candidateRoi, found, Binarizer.GlobalHistogram, maxCodes, Located);
                    if (found.Count > before)
                        break;   // este candidato ya dio; pasar al siguiente
                }

                // ponytail: probado correr libdmtx tambien sobre cada candidato
                // ampliado. Sobre 341 capturas reales aporto 2 lecturas y las DOS
                // eran basura ("EBR29937092260618168763V35", "E96}6492021873H"),
                // cero rescates buenos, y duplico el tiempo (871 -> 1694 ms).
                // libdmtx se queda solo en la pasada del cuadro completo.

                if (found.Count > 0 && stage == NoHits)
                    stage = found.Count > before ? "localizado" : stage;
                if (found.Count >= maxCodes)
                    break;
            }
        }

        // libdmtx SOLO entra si ZXing no saco nada. Comprobado: sobre un simbolo
        // borroso devuelve lecturas corruptas que aun asi casan con el patron
        // (EBR...922503310365 -> EBR...922503319369), y un serial falso con
        // formato valido es peor que no leer. Su valor es rescatar el frame que
        // ZXing no pudo leer, no competir con el que si pudo.
        //
        // Si ZXing ya leyo, ni se espera: la tarea acaba sola y libera su copia.
        // Esperarla costaba su presupuesto entero (250 ms en Fast, 1500 en
        // Thorough) en cada foto, para tirar el resultado.
        // ponytail: la tarea huerfana sigue gastando CPU hasta su presupuesto. Si
        // en lotes Thorough se apilan, arrancar libdmtx despues de ZXing, no en paralelo.
        if (dmtxTask is not null && found.Count == 0)
        {
            List<CodeResult> rescued;
            try { rescued = dmtxTask.Result; }
            catch (Exception) { rescued = new List<CodeResult>(); }

            foreach (var result in rescued.Take(maxCodes))
                found[result.Text] = result;
            if (found.Count > 0)
                stage = "libdmtx";
        }
    }

    private int DmtxBudgetMs => _options.Effort == Effort.Thorough ? 1500 : 250;

    private const string FormatStage = "formato";

    /// <summary>
    /// Deduce el codigo de la zona por formato. El Stage lleva el margen, "zona 2 ·
    /// formato (2.4×)": es una deduccion, y quien la vea tiene que saber cuanto
    /// destaco. Y lleva la zona: se aprende por zona (ver <see cref="FormatLearned"/>).
    /// </summary>
    private CodeResult? FormatIn(Mat image, int index, Rect zone, Dictionary<string, CodeResult> found, List<(string Label, Mat Image)>? pictures = null)
    {
        var guess = FormatDecoder.Decode(image, zone, _formats, pictures);
        if (guess is null || !Accept(guess.Text, out string? patternName, out string text, out bool trimmed) || found.ContainsKey(text))
            return null;
        var result = new CodeResult(text, "DataMatrix", patternName, guess.Corners, $"{FormatKey(index)} ({guess.Margin:0.0}×)", 0, trimmed);
        found[text] = result;
        return result;
    }

    private static string FormatKey(int zone) => $"zona {zone + 1} · {FormatStage}";

    /// <summary>
    /// Aprendido que esta zona se lee por formato: se prueba en la pasada de lo
    /// aprendido, no despues de toda la escalera. Por zona y no en general: en la
    /// zona del SERIAL un intento por formato fallido serian ~2.5 s tirados.
    /// </summary>
    private bool FormatLearned(int zone) => _formats.Count > 0 && _options.Rois.Count > 0 && _options.Learned.Contains(FormatKey(zone));

    /// <summary>Por encima de todos los filtros en la lista (solo otros formatos delante): va antes que ellos.</summary>
    private bool FormatBeforeFilters(int zone) =>
        _options.Learned.TakeWhile(k => k != FormatKey(zone)).All(k => k.EndsWith(" · " + FormatStage));

    private static bool IsZoneFilter(string key) => !key.StartsWith(Located) && key != LibDmtx && !key.EndsWith(" · " + FormatStage);

    /// <summary>
    /// Las variantes de una pasada. En la de lo aprendido, en el orden de
    /// <see cref="ReaderOptions.Learned"/>: la primera de la lista se prueba en cuanto
    /// sale de la escalera (lo normal es que lea, y ya no se calcula mas); las demas se
    /// copian y se prueban al final, por orden. En las otras pasadas, la escalera tal cual.
    /// </summary>
    /// <param name="prefix"><see cref="Located"/> para las del rescate, "" para las de la zona.</param>
    private IEnumerable<Variant> Ordered(IEnumerable<Variant> ladder, bool? pass, string prefix)
    {
        if (pass != true)
        {
            foreach (var variant in ladder)
                if (Allowed(Learning.KeyOf(prefix + variant.Label), pass))
                    yield return variant;
            yield break;
        }
        var keys = _options.Learned.Where(k => prefix.Length > 0 ? k.StartsWith(prefix) : IsZoneFilter(k)).ToList();
        if (keys.Count == 0)
            yield break;
        var later = new List<(int Rank, Variant Copy)>();
        try
        {
            foreach (var variant in ladder)
            {
                int rank = keys.IndexOf(Learning.KeyOf(prefix + variant.Label));
                if (rank == 0)
                    yield return variant;
                else if (rank > 0)
                    later.Add((rank, variant with { Image = variant.Image.Clone() }));
            }
            foreach (var (_, copy) in later.OrderBy(l => l.Rank))
                yield return copy;
        }
        finally
        {
            foreach (var (_, copy) in later)
                copy.Image.Dispose();
        }
    }

    private const string LibDmtx = "libdmtx";
    /// <summary>Prefijo del Stage de lo que saco el rescate, para aprenderlo aparte.</summary>
    private const string Located = "localizado · ";

    /// <summary>Sin aprendido, una pasada normal (null); con aprendido, true = solo eso, false = el resto.</summary>
    private bool?[] Passes => _options.Learned.Count > 0 ? new bool?[] { true, false } : new bool?[] { null };

    private bool Allowed(string key, bool? pass) => pass is null || _options.Learned.Contains(key) == pass;

    /// <summary>
    /// El candidato es un simbolo que ya se leyo (su centro cae dentro): rascarlo
    /// otra vez son ~64 variantes para sacar el mismo texto. Pasa al buscar el
    /// segundo codigo, y en la segunda pasada con lo aprendido.
    /// </summary>
    private static bool AlreadyRead(Dictionary<string, CodeResult> found, Rect candidate) =>
        // libdmtx no da esquinas (marca la zona entera): su centro no dice nada.
        found.Values.Any(r => r.Stage != LibDmtx && candidate.Contains(new Point(r.Corners.Average(p => p.X), r.Corners.Average(p => p.Y))));

    /// <summary>En la pasada de lo aprendido el rescate solo corre si algo aprendido salio de el.</summary>
    private bool RescueAllowed(bool? pass) => pass != true || _options.Learned.Any(k => k.StartsWith(Located));

    /// <summary>Un paso de la escalera, con lo que decodifico (null si nada).</summary>
    /// <param name="Image">Valida SOLO hasta la siguiente iteracion.</param>
    public readonly record struct TraceStep(string Label, Mat Image, double Scale, string? Text);

    /// <summary>
    /// Recorre la MISMA escalera que <see cref="Read(Mat)"/> pero sin cortar al
    /// primer acierto, devolviendo cada variante con lo que sacó. Es para ver por
    /// qué una foto se lee o no; el pipeline es uno solo, esto no lo duplica.
    /// </summary>
    public IEnumerable<TraceStep> Trace(Mat image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var full = new Rect(0, 0, image.Width, image.Height);
        var areas = _options.Rois
            .Select(r => r.Intersect(full))
            .Where(r => r.Width > 0 && r.Height > 0)
            .ToList();
        if (areas.Count == 0)
            areas.Add(full);

        var found = new Dictionary<string, CodeResult>();
        int maxCodes = Math.Max(1, _options.MaxCodes);

        // Se trazan TODAS las zonas, no solo la primera: si la segunda no da nada,
        // hay que poder ver por que en vez de quedarse a oscuras. Y se etiquetan
        // aunque sea una sola, para que se distinga de una busqueda sin zonas.
        bool zoned = _options.Rois.Count > 0;
        var done = new bool[areas.Count];
        // Mismas dos pasadas que Read cuando hay aprendido.
        foreach (bool? pass in Passes)
        {
            for (int i = 0; i < areas.Count; i++)
            {
                if (done[i])
                    continue;
                string prefix = (pass == true ? "aprendido · " : "") + (zoned ? $"zona {i + 1} · " : "");
                // Mismo tope por zona que en Read: una zona, un codigo.
                int before = found.Count;
                int stopAt = zoned ? Math.Min(found.Count + 1, maxCodes) : maxCodes;
                bool format = pass == true && FormatLearned(i);
                if (format && FormatBeforeFilters(i))
                {
                    foreach (var step in TraceFormat(image, i, areas[i], found, "aprendido · "))
                        yield return step;
                    done[i] = found.Count > before;
                }
                if (!done[i])
                {
                    foreach (var step in TraceIn(image, areas[i], found, stopAt, prefix, pass))
                        yield return step;
                    done[i] = zoned && found.Count > before;
                }
                if (format && !done[i] && !FormatBeforeFilters(i))
                {
                    foreach (var step in TraceFormat(image, i, areas[i], found, "aprendido · "))
                        yield return step;
                    done[i] = found.Count > before;
                }
                if (found.Count >= maxCodes)
                    yield break;
            }
        }

        // Misma lectura por formato que Read, un paso por zona vacia.
        for (int i = 0; zoned && _formats.Count > 0 && i < areas.Count && found.Count < maxCodes; i++)
        {
            if (done[i] || FormatLearned(i))
                continue;
            foreach (var step in TraceFormat(image, i, areas[i], found, ""))
                yield return step;
        }

        // Mismo RoiFallback que Read: si las zonas no dieron nada, el resto de la
        // imagen. Sin esto el Inspector decia "no leido" donde Read si leia.
        if (found.Count == 0 && _options.RoiFallback && (areas.Count > 1 || areas[0] != full))
        {
            foreach (var step in TraceIn(image, full, found, maxCodes, "fuera de las zonas · ", pass: null))
                yield return step;
        }
    }

    /// <summary>La lectura por formato paso a paso: que se ve, que se ajusto, quien gano y por que.</summary>
    private IEnumerable<TraceStep> TraceFormat(Mat image, int index, Rect area, Dictionary<string, CodeResult> found, string prefix)
    {
        var pictures = new List<(string Label, Mat Image)>();
        try
        {
            var hit = FormatIn(image, index, area, found, pictures);
            string key = prefix + FormatKey(index);
            if (pictures.Count == 0)
            {
                using var zone = new Mat(image, area);
                using var gray = new Mat();
                if (zone.Channels() == 1) zone.CopyTo(gray);
                else Cv2.CvtColor(zone, gray, ColorConversionCodes.BGR2GRAY);
                yield return new TraceStep($"{key} · no se encontró ningún símbolo del formato", gray, 1.0, null);
                yield break;
            }
            for (int k = 0; k < pictures.Count - 1; k++)
                yield return new TraceStep($"{key} · {pictures[k].Label}", pictures[k].Image, 1.0, null);
            var (label, last) = pictures[^1];
            yield return new TraceStep(hit is not null ? $"{prefix}{hit.Stage} · {label}" : $"{key} · {label}", last, 1.0, hit?.Text);
        }
        finally
        {
            foreach (var (_, picture) in pictures)
                picture.Dispose();
        }
    }

    private IEnumerable<TraceStep> TraceIn(Mat image, Rect rect, Dictionary<string, CodeResult> found, int stopAt, string prefix, bool? pass)
    {
        var full = new Rect(0, 0, image.Width, image.Height);
        using var crop = rect == full ? image.Clone() : new Mat(image, rect);
        using var gray = new Mat();
        if (crop.Channels() == 1)
            crop.CopyTo(gray);
        else
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);

        int before = found.Count;
        foreach (var variant in Ordered(Restoration.Variants(gray, _options.Effort), pass, ""))
        {
            yield return Step(variant, prefix + variant.Label, rect, found, stopAt);
            if (found.Count >= stopAt)
                yield break;
        }

        // El rescate solo se traza si esta zona no dio nada, a diferencia de Read
        // (que lo corre mientras falten codigos). Si no, serian cientos de pasos ilegibles.
        int maxCodes = Math.Max(1, stopAt);
        if (found.Count == before && _options.RescueSmallSymbols && RescueAllowed(pass))
        {
            // Mismos cortes que Read: si no, el Inspector enseñaria trabajo que el
            // lector real nunca hace.
            int index = 0;
            foreach (var box in Locator.Candidates(gray))
            {
                index++;
                var candidateRoi = new Rect(rect.X + box.X, rect.Y + box.Y, box.Width, box.Height);
                if (AlreadyRead(found, candidateRoi))
                    continue;
                using var candidate = new Mat(gray, box);

                int hadBefore = found.Count;
                foreach (var variant in Ordered(Restoration.Variants(candidate, Effort.Thorough), pass, Located))
                {
                    yield return Step(variant, $"{prefix}cand {index} ({box.Width}x{box.Height}): {variant.Label}", candidateRoi, found, stopAt);
                    if (found.Count > hadBefore)
                        break;   // este candidato ya dio; pasar al siguiente
                }
                if (found.Count >= maxCodes)
                    yield break;
            }
        }

        // libdmtx, con la misma regla que Read: solo cuenta si no hay NINGUN codigo.
        // Aqui corre al final y no en paralelo, pero decide lo mismo.
        if (_options.UseLibDmtx && found.Count == 0 && Allowed(LibDmtx, pass))
        {
            foreach (var result in DecodeWithLibDmtx(gray, rect, DmtxBudgetMs, maxCodes).Take(maxCodes))
                found[result.Text] = result;
            string? text = found.Count > 0 ? found.Keys.First() : null;
            yield return new TraceStep(prefix + LibDmtx, gray, 1.0, text);
        }
    }

    private TraceStep Step(Variant variant, string label, Rect roi, Dictionary<string, CodeResult> found, int stopAt)
    {
        int before = found.Count;
        Collect(variant, roi, found, Binarizer.LocalAverage, Math.Max(1, stopAt));
        if (variant.TryGlobal)
            Collect(variant, roi, found, Binarizer.GlobalHistogram, Math.Max(1, stopAt));
        // Dictionary conserva el orden de insercion mientras no se borre nada.
        string? text = found.Count > before ? found.Keys.Skip(before).First() : null;
        return new TraceStep(label, variant.Image, variant.Scale, text);
    }

    private void Collect(Variant variant, Rect roi, Dictionary<string, CodeResult> found, Binarizer binarizer, int maxCodes, string stagePrefix = "")
    {
        if (found.Count >= maxCodes)
            return;

        Barcode[] barcodes;
        try
        {
            _reader.Binarizer = binarizer;
            var image = variant.Image;
            barcodes = Decode(image);
            GC.KeepAlive(image);
        }
        catch (Exception)
        {
            // Un pase que truena no debe tirar el frame: quedan mas variantes.
            return;
        }

        foreach (var barcode in barcodes)
        {
            using (barcode)
            {
                string raw = barcode.Text ?? "";
                if (raw.Length == 0 || found.ContainsKey(raw))
                    continue;
                if (!Accept(raw, out string? patternName, out string text, out bool trimmed))
                    continue;
                if (found.ContainsKey(text))
                    continue;
                // Una sola pasada de ZXing puede traer varios simbolos: el tope se
                // respeta aqui, no solo entre variantes. Si no, pedir 1 codigo
                // devolvia 2 cuando ambos caian en la misma lectura.
                if (found.Count >= maxCodes)
                    break;

                found[text] = new CodeResult(
                    text,
                    barcode.Format.ToString().Replace(" ", ""),   // "Data Matrix" -> "DataMatrix"
                    patternName,
                    MapCorners(barcode.Position, variant.Scale, roi),
                    stagePrefix + variant.Label,
                    0,
                    trimmed);
            }
        }
    }

    private List<CodeResult> DecodeWithLibDmtx(Mat gray, Rect roi, int timeoutMs, int maxCount)
    {
        var results = new List<CodeResult>();
        try
        {
            // libdmtx espera un Bitmap 24bpp.
            using var bgr = new Mat();
            Cv2.CvtColor(gray, bgr, ColorConversionCodes.GRAY2BGR);
            using var bitmap = OpenCvSharp.Extensions.BitmapConverter.ToBitmap(bgr);

            // global:: porque nuestro namespace Ilsan.DataMatrix tapa el root DataMatrix.
            var texts = new global::DataMatrix.NetCore.DmtxImageDecoder()
                .DecodeImage(bitmap, maxCount, TimeSpan.FromMilliseconds(timeoutMs));

            // ponytail: libdmtx no reporta esquinas; se marca el ROI completo.
            var corners = new[]
            {
                new Point(roi.X, roi.Y),
                new Point(roi.X + roi.Width, roi.Y),
                new Point(roi.X + roi.Width, roi.Y + roi.Height),
                new Point(roi.X, roi.Y + roi.Height),
            };

            foreach (var text in texts)
            {
                if (string.IsNullOrEmpty(text) || !Accept(text, out string? patternName, out string payload, out bool trimmed))
                    continue;
                results.Add(new CodeResult(payload, "DataMatrix", patternName, corners, "libdmtx", 0, trimmed));
            }
        }
        catch (Exception)
        {
            // Si libdmtx truena, ZXing ya dio lo suyo; no tirar el frame.
        }
        return results;
    }

    /// <summary>
    /// Filtro de contenido. Un codigo ajeno (etiqueta de caja, QR de proveedor) se
    /// descarta sin consumir cupo de MaxCodes, para que no tape al que si importa.
    /// </summary>
    private bool Accept(string text, out string? patternName, out string payload, out bool trimmed)
    {
        patternName = null;
        payload = text;
        trimmed = false;
        if (_options.Patterns.Count == 0)
            return true;

        var hit = CodePatterns.Match(_options.Patterns, text);
        if (hit.Pattern is null)
            return !_options.RequirePatternMatch;

        patternName = hit.Pattern.Name;
        trimmed = hit.Trimmed;

        // Sin filtro estricto se devuelve el texto CRUDO: en modo inspeccion hay
        // que ver lo que de verdad salio, no una version limpiada por detras.
        if (!_options.RequirePatternMatch)
            return true;

        // Con filtro estricto, una lectura con basura pegada solo pasa si se pidio.
        if (hit.Trimmed && !_options.AllowTrimmed)
            return false;

        payload = hit.Payload;
        return true;
    }

    private Barcode[] Decode(Mat image)
    {
        var view = new ImageView(image.Data, image.Width, image.Height, ImageFormat.Lum, (int)image.Step(), 1);
        var barcodes = _reader.From(view);
        // Sin esto el GC podia finalizar la vista a mitad de From: el texto salia bien
        // pero las esquinas multiplicadas por ~10^5 (BMP 4K leidos tras unas JPG).
        GC.KeepAlive(view);
        return barcodes;
    }

    private static Point[] MapCorners(Position position, double scale, Rect roi)
    {
        var raw = new[] { position.TopLeft, position.TopRight, position.BottomRight, position.BottomLeft };
        return raw
            .Select(p => new Point((int)(p.X / scale) + roi.X, (int)(p.Y / scale) + roi.Y))
            .ToArray();
    }

    public void Dispose() => _reader.Dispose();
}
