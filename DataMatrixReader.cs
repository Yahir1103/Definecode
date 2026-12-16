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

    public int Zone { get; init; }
    public double Scale { get; init; } = 1;
    public string Interpolation { get; init; } = "None";
    public bool IsInferred { get; init; }
    public double? Margin { get; init; }
    public ModuleEvidence? Evidence { get; init; }
}

public sealed record ReaderOptions
{
    /// <summary>Con parte explícita se exige un SERIAL y una TRAZA de esa placa.</summary>
    public string? ExpectedPart { get; init; }
    public bool ReconstructGrid { get; init; } = true;
    public IReadOnlyList<ZoneProfile> Profiles { get; init; } = Array.Empty<ZoneProfile>();
    public Point? Anchor { get; init; }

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
    /// Si el ROI no dio nada, reintentar sobre la imagen completa. Con ExpectedPart
    /// también se recupera la zona pendiente de una pareja. true (default)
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
    /// Control de desenfoque, búsqueda de candidatos, aceleración y validación entre escalas.
    /// </summary>
    public FormatOptions FormatOptions { get; init; } = new();

    /// <summary>
    /// Plantillas de Data Matrix. La deducción requiere una zona de búsqueda o
    /// un perfil absoluto aprendido para TRAZA. Una lista vacía la desactiva.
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

    private readonly List<ReadDiagnostic> _diagnostics = new();
    public IReadOnlyList<ReadDiagnostic> Diagnostics => _diagnostics;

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
            ReturnErrors = true,   // informa símbolos localizados sin texto válido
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
        var found = new Dictionary<string, CodeResult>();
        foreach (var _ in Scan(image, found, trace: false)) { }
        var graded = found.Values.Select(r => Graded(image, r)).ToList();
        LastMs = watch.Elapsed.TotalMilliseconds;
        if (graded.Count > 0)
            Hits++;
        return graded.Select(r => r with { ElapsedMs = LastMs }).ToList();
    }

    /// <summary>Lectura, diagnósticos y veredicto local en una sola llamada. No requiere el Inspector.</summary>
    public InspectionReport Inspect(Mat image) => Report(Read(image));
    public InspectionReport Inspect(string path) => Report(Read(path));
    public InspectionReport Inspect(ReadOnlySpan<byte> encoded) => Report(Read(encoded));

    private InspectionReport Report(IReadOnlyList<CodeResult> results)
    {
        var diagnostics = _diagnostics.ToArray();
        return new(results, diagnostics, BoardValidator.Evaluate(results, _options.MaxCodes,
            _options.ExpectedPart, diagnostics), LastStage, LastMs);
    }

    /// <summary>Los pasos usan imágenes prestadas, válidas hasta avanzar el enumerador.</summary>
    public IEnumerable<TraceStep> Trace(Mat image) => Scan(image, new(), trace: true);

    // Un solo recorrido para la interfaz y la librería. Las ilustraciones de formato
    // solo se solicitan al trazar. Una zona inválida no debe convertirse en el frame entero.
    private IEnumerable<TraceStep> Scan(Mat image, Dictionary<string, CodeResult> found, bool trace)
    {
        ArgumentNullException.ThrowIfNull(image);
        LastStage = NoHits;
        _diagnostics.Clear();
        _seen.Clear();
        bool zoned = _options.Rois.Count != 0;
        var full = new Rect(0, 0, image.Width, image.Height);
        var areas = zoned ? _options.Rois.Select(r => r.Intersect(full)).ToArray() : new[] { full };
        int maxCodes = Math.Max(1, _options.MaxCodes);
        var done = new bool[areas.Length];
        foreach (bool? pass in Passes)
        {
            for (int i = 0; i < areas.Length && found.Count < maxCodes; i++)
            {
                if (done[i] || areas[i].Width <= 0 || areas[i].Height <= 0)
                    continue;
                string prefix = (pass == true ? "aprendido · " : "") + (zoned ? $"zona {i + 1} · " : "");
                int before = found.Count;
                int stopAt = zoned ? Math.Min(before + 1, maxCodes) : maxCodes;
                bool format = pass == true && FormatLearned(i);
                if (format && FormatBeforeFilters(i))
                    foreach (var step in FormatSteps(image, i, areas[i], found, "aprendido · ", trace))
                        yield return step;
                if (found.Count == before)
                    foreach (var step in ScanIn(image, areas[i], found, stopAt, prefix, pass, zoned ? i + 1 : 0, trace))
                        yield return step;
                if (format && found.Count == before && !FormatBeforeFilters(i))
                    foreach (var step in FormatSteps(image, i, areas[i], found, "aprendido · ", trace))
                        yield return step;
                done[i] = zoned && found.Count > before;
            }
        }

        for (int i = 0; zoned && _formats.Count > 0 && i < areas.Length && found.Count < maxCodes; i++)
        {
            if (done[i] || FormatLearned(i) || areas[i].Width <= 0 || areas[i].Height <= 0)
                continue;
            int before = found.Count;
            foreach (var step in FormatSteps(image, i, areas[i], found, "", trace))
                yield return step;
            done[i] = found.Count > before;
        }

        // Cuando no hay receta, sólo una TRAZA localizada por aprendizaje habilita la deducción.
        // Se ejecuta después del lector directo y nunca si falta un ancla obligatoria.
        if (!zoned && _formats.Count > 0 && found.Count < maxCodes && !found.Values.Any(c => c.PatternName == "TRAZA"))
        {
            foreach (var profile in _options.Profiles.Where(p => p is { FormatRegion: true }))
            {
                var rect = profile.Area(image);
                if (rect.Width < 12 || rect.Height < 12 || AlreadyRead(found, rect)) continue;
                foreach (var step in FormatSteps(image, -1, rect, found, "perfil · ", trace, profile)) yield return step;
                if (found.Count >= maxCodes || found.Values.Any(c => c.PatternName == "TRAZA")) break;
            }
        }

        if (!zoned || !_options.RoiFallback || found.Count >= maxCodes)
            yield break;

        // Si ya hay una lectura, ampliar solo la zona pendiente y exigir el otro
        // tipo de código de la misma parte. No mezclar etiquetas en modo genérico.
        bool paired = !string.IsNullOrEmpty(_options.ExpectedPart) && maxCodes == 2;
        if (found.Count == 1 && paired)
        {
            for (int i = 0; i < areas.Length && found.Count < maxCodes; i++)
            {
                var box = areas[i];
                if (done[i] || box.Width <= 0 || box.Height <= 0)
                    continue;
                foreach (int percent in new[] { 25, 50, 100 })
                {
                    int dx = (int)Math.Ceiling(box.Width * percent / 200.0);
                    int dy = (int)Math.Ceiling(box.Height * percent / 200.0);
                    var larger = new Rect(box.X - dx, box.Y - dy, box.Width + 2 * dx, box.Height + 2 * dy).Intersect(full);
                    if (larger == full)
                        break;
                    foreach (var step in ScanIn(image, larger, found, maxCodes, $"zona {i + 1} +{percent}% · ",
                        null, i + 1, trace, widen: true))
                        yield return step;
                    if (found.Count >= maxCodes)
                        yield break;
                }
            }
        }
        if ((found.Count == 0 || paired) && (areas.Length > 1 || areas[0] != full))
        {
            int before = found.Count;
            foreach (var step in ScanIn(image, full, found, maxCodes, "fuera de las zonas · ", null, 0, trace))
                yield return step;
            if (before == 0 && found.Count > 0)
                LastStage += " (fuera de las zonas)";
        }
    }

    private CodeResult Graded(Mat image, CodeResult result)
    {
        // libdmtx marca la zona entera, no el simbolo: su contraste no diria nada.
        double contrast = result.Stage == LibDmtx ? double.NaN : Quality.Contrast(image, result.Corners);
        char reading = result.IsInferred ? 'F'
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
        // Balanced da gris, contraste y unsharp a resolucion nativa antes de lo pesado.
        foreach (var variant in Restoration.Variants(gray, Effort.Balanced).Take(3))
        {
            if (Matches(variant, box, result))
                return variant.Label == "gris" ? 'A' : 'B';
        }
        return 'C';
    }

    private IEnumerable<TraceStep> ScanIn(Mat image, Rect rect, Dictionary<string, CodeResult> found,
        int stopAt, string prefix, bool? pass, int zone, bool trace, bool widen = false)
    {
        using var crop = new Mat(image, rect);
        using var gray = new Mat();
        if (crop.Channels() == 1)
            crop.CopyTo(gray);
        else
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);

        if (!widen && pass != false && _options.Profiles.Count != 0)
        {
            foreach (var p in Learning.Preferred(gray, rect, zone, _options, r => AlreadyRead(found, r)))
            {
                if (AlreadyRead(found, p.Roi))
                    continue;
                yield return Step(p.Variant, prefix + p.Variant.Label, p.Roi, found, stopAt, zone);
                if (found.Count >= stopAt)
                    yield break;
            }
        }

        // libdmtx no se usa para completar una pareja. El trabajador no escribe en
        // el estado del lector y puede finalizar después del primer éxito de ZXing.
        bool useDmtx = _options.UseLibDmtx && found.Count == 0 && Allowed(LibDmtx, pass);
        Task<List<string>>? dmtx = null;
        if (!trace && useDmtx)
        {
            var copy = gray.Clone();
            int budget = DmtxBudgetMs;
            dmtx = Task.Run(() =>
            {
                using (copy)
                    return DecodeWithLibDmtx(copy, budget, stopAt);
            });
        }

        foreach (var v in Ordered(Restoration.Variants(gray, widen ? Effort.Fast : _options.Effort), pass, ""))
        {
            yield return Step(v, prefix + v.Label, rect, found, stopAt, zone);
            if (found.Count >= stopAt)
                yield break;
        }
        if (widen)
            yield break;

        if (_options.RescueSmallSymbols && RescueAllowed(pass))
        {
            int index = 0;
            foreach (var box in Locator.Candidates(gray))
            {
                index++;
                var roi = new Rect(rect.X + box.X, rect.Y + box.Y, box.Width, box.Height);
                if (AlreadyRead(found, roi))
                    continue;
                using var candidate = new Mat(gray, box);
                int before = found.Count;
                foreach (var v in Ordered(Restoration.Variants(candidate, Effort.Thorough), pass, Located))
                {
                    yield return Step(v, $"{prefix}cand {index} ({box.Width}x{box.Height}): {v.Label}", roi, found, stopAt, zone, Located);
                    if (found.Count >= stopAt)
                        yield break;
                    if (found.Count > before)
                        break;
                }
            }
        }

        if (_options.ReconstructGrid && !gray.Empty() && gray.Width >= 10 && gray.Height >= 10
            && (pass != true || _options.Learned.Any(k => k.StartsWith("rejilla ", StringComparison.Ordinal))))
        {
            foreach (var grid in GridReconstruction.Candidates(gray))
            {
                string label = $"rejilla {grid.Symbology} {grid.Modules}x{grid.Modules}";
                if (!Allowed(label, pass))
                    continue;
                var corners = grid.Corners.Select(p => new Point(p.X + rect.X, p.Y + rect.Y)).ToArray();
                if (AlreadyRead(found, Cv2.BoundingRect(corners)))
                    continue;
                Note(DiagnosticKind.Detected, null, grid.Symbology, zone,
                    $"Geometría de {grid.Modules} módulos, paso {grid.Pitch:0.00} px.", label);
                var v = new Variant(grid.Image, label, 1.0, false) { Interpolation = "Subpixel" };
                yield return Step(v, prefix + label, rect, found, stopAt, zone, "", corners, grid.Symbology);
                if (found.Count >= stopAt)
                    yield break;
            }
        }

        if (useDmtx && found.Count == 0)
        {
            var raw = dmtx?.GetAwaiter().GetResult() ?? DecodeWithLibDmtx(gray, DmtxBudgetMs, stopAt);
            var corners = new[] { rect.TopLeft, new Point(rect.Right, rect.Y), rect.BottomRight, new Point(rect.X, rect.Bottom) };
            foreach (string text in raw)
            {
                if (found.Count >= stopAt)
                    break;
                Add(new CodeResult(text, "DataMatrix", null, corners, LibDmtx, 0) { Zone = zone }, found);
            }
            yield return new TraceStep(prefix + LibDmtx, gray, 1, found.Keys.FirstOrDefault());
        }
    }

    private TraceStep Step(Variant variant, string label, Rect roi, Dictionary<string, CodeResult> found,
        int stopAt, int zone, string stagePrefix = "", Point[]? gridCorners = null, string? gridFormat = null)
    {
        int before = found.Count;
        Collect(variant, roi, found, Binarizer.LocalAverage, stopAt, zone, stagePrefix, gridCorners, gridFormat);
        if (variant.TryGlobal)
            Collect(variant, roi, found, Binarizer.GlobalHistogram, stopAt, zone, stagePrefix);
        string? text = found.Count > before ? found.Keys.Skip(before).First() : null;
        return new TraceStep(label, variant.Image, variant.Scale, text);
    }

    // La calibración y la nota prueban un recorte aislado sin contaminar el diagnóstico de la captura.
    internal bool Matches(Variant variant, Rect roi, CodeResult expected)
    {
        var probe = new Dictionary<string, CodeResult>();
        Collect(variant, roi, probe, Binarizer.LocalAverage, 4, probe: true);
        if (variant.TryGlobal && !probe.ContainsKey(expected.Text))
            Collect(variant, roi, probe, Binarizer.GlobalHistogram, 4, probe: true);
        return probe.TryGetValue(expected.Text, out var match) && match.Format == expected.Format;
    }

    private int DmtxBudgetMs => _options.Effort == Effort.Thorough ? 1500 : 250;

    private const string FormatStage = "formato";

    /// <summary>
    /// Deduce el codigo de la zona por formato. El Stage lleva el margen, "zona 2 ·
    /// formato (2.4×)": es una deduccion, y quien la vea tiene que saber cuanto
    /// destaco. Y lleva la zona: se aprende por zona (ver <see cref="FormatLearned"/>).
    /// </summary>
    private CodeResult? FormatIn(Mat image, int index, Rect zone, Dictionary<string, CodeResult> found, List<(string Label, Mat Image)>? pictures = null, ZoneProfile? profile = null)
    {
        profile ??= _options.Profiles.FirstOrDefault(p => p is { Pattern: "TRAZA", Symbology: "DataMatrix" } && p.Zone == index + 1);
        var options = _options.FormatOptions with { Profile = profile ?? _options.FormatOptions.Profile };
        var guess = FormatDecoder.Decode(image, zone, _formats, pictures, out var conflict, options);
        if (conflict != null)
            Note(DiagnosticKind.Rejected, null, "DataMatrix", index + 1, conflict, FormatKey(index));
        if (guess is null)
            return null;
        var result = new CodeResult(guess.Text, "DataMatrix", null, guess.Corners, $"{FormatKey(index)} ({guess.Margin:0.0}×)", 0)
        {
            IsInferred = true,
            Margin = guess.Margin,
            Zone = index + 1,
            Interpolation = "Subpixel",
            Evidence = guess.Evidence,
            Scale = guess.Evidence?.Scale ?? 1,
        };
        if (!zone.Contains(new Point(guess.Corners.Average(c => c.X), guess.Corners.Average(c => c.Y))))
        {
            Note(DiagnosticKind.Rejected, guess.Text, result.Format, result.Zone, "La deducción cae fuera de su zona.", result.Stage);
            return null;
        }
        return Add(result, found);
    }

    private static string FormatKey(int zone) => zone < 0 ? "perfil · formato" : $"zona {zone + 1} · {FormatStage}";

    /// <summary>
    /// Aprendido que esta zona se lee por formato: se prueba en la pasada de lo
    /// aprendido, no despues de toda la escalera. Por zona y no en general: en la
    /// zona del SERIAL un intento por formato fallido serian ~2.5 s tirados.
    /// </summary>
    private bool FormatLearned(int zone) => _formats.Count > 0 && _options.Rois.Count > 0 && _options.Learned.Contains(FormatKey(zone));

    /// <summary>Por encima de todos los filtros en la lista (solo otros formatos delante): va antes que ellos.</summary>
    private bool FormatBeforeFilters(int zone) =>
        _options.Learned.TakeWhile(k => k != FormatKey(zone)).All(k => k.EndsWith(" · " + FormatStage));

    private static bool IsZoneFilter(string key) => !key.StartsWith(Located) && key != LibDmtx
        && !key.EndsWith(" · " + FormatStage) && !key.StartsWith("rejilla ") && !key.StartsWith("perfil · ");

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

    /// <summary>La lectura por formato paso a paso: que se ve, que se ajusto, quien gano y por que.</summary>
    private IEnumerable<TraceStep> FormatSteps(Mat image, int index, Rect area, Dictionary<string, CodeResult> found, string prefix, bool trace, ZoneProfile? profile = null)
    {
        if (!trace)
        {
            FormatIn(image, index, area, found, null, profile);
            yield break;
        }
        var pictures = new List<(string Label, Mat Image)>();
        try
        {
            var hit = FormatIn(image, index, area, found, pictures, profile);
            string key = prefix + FormatKey(index);
            if (pictures.Count == 0)
            {
                using var zone = new Mat(image, area);
                using var gray = new Mat();
                if (zone.Channels() == 1) zone.CopyTo(gray);
                else Cv2.CvtColor(zone, gray, ColorConversionCodes.BGR2GRAY);
                string reason = _diagnostics.LastOrDefault(d => d.Zone == index + 1 &&
                    d.Kind == DiagnosticKind.Rejected && d.Stage == FormatKey(index))?.Reason
                    ?? "no se encontró ningún símbolo del formato";
                yield return new TraceStep($"{key} · {reason}", gray, 1.0, null);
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

    private void Collect(Variant variant, Rect roi, Dictionary<string, CodeResult> found, Binarizer binarizer,
        int maxCodes, int zone = 0, string stagePrefix = "", Point[]? gridCorners = null, string? gridFormat = null, bool probe = false)
    {
        if (found.Count >= maxCodes)
            return;
        Barcode[] barcodes;
        try
        {
            _reader.Binarizer = binarizer;
            barcodes = Decode(variant.Image);
            GC.KeepAlive(variant.Image);
        }
        catch (Exception)
        {
            // Las demás variantes todavía pueden decodificar el símbolo.
            return;
        }

        string stage = stagePrefix + variant.Label;
        try
        {
            foreach (var barcode in barcodes)
            {
                if (found.Count >= maxCodes)
                    break;
                string format = barcode.Format.ToString().Replace(" ", "");
                if (gridFormat != null && format != gridFormat)
                    continue;
                if (!barcode.IsValid || string.IsNullOrEmpty(barcode.Text))
                {
                    if (!probe)
                        Note(DiagnosticKind.Detected, null, format, zone, "Símbolo localizado sin decodificación válida.", stage);
                    continue;
                }
                var result = new CodeResult(barcode.Text, format, null,
                    gridCorners ?? MapCorners(barcode.Position, variant, roi), stage, 0)
                {
                    Zone = zone,
                    Scale = variant.Scale,
                    Interpolation = variant.Interpolation,
                };
                Add(result, found, probe);
            }
        }
        finally
        {
            foreach (var barcode in barcodes)
                barcode.Dispose();
        }
    }

    private readonly HashSet<(DiagnosticKind, string?, string, int, string)> _seen = new();

    // Una sola entrada por evento aunque decenas de variantes lean y rechacen el mismo QR.
    private void Note(DiagnosticKind kind, string? text, string format, int zone, string reason, string stage)
    {
        if (_seen.Add((kind, text, format, zone, reason)))
            _diagnostics.Add(new ReadDiagnostic(kind, text, format, zone, reason, stage));
    }

    private CodeResult? Add(CodeResult raw, Dictionary<string, CodeResult> found, bool probe = false)
    {
        if (found.ContainsKey(raw.Text))
            return null;
        if (!probe && !raw.IsInferred)
        {
            Note(DiagnosticKind.Detected, null, raw.Format, raw.Zone, "Símbolo localizado.", raw.Stage);
            Note(DiagnosticKind.Decoded, raw.Text, raw.Format, raw.Zone, "Texto obtenido del símbolo.", raw.Stage);
        }
        bool valid = Accept(raw.Text, out string? name, out string text, out bool trimmed);
        var result = raw with { Text = text, PatternName = name, Trimmed = trimmed };
        string? problem = valid ? null : trimmed ? "Contenido recortado no permitido." : "El texto no coincide con los patrones activos.";
        if (!probe && !string.IsNullOrEmpty(_options.ExpectedPart))
            problem ??= BoardValidator.Problem(result, _options.ExpectedPart, found.Values);

        if (problem != null)
        {
            if (!probe)
                Note(DiagnosticKind.Rejected, raw.Text, raw.Format, raw.Zone, problem, raw.Stage);
            return null;
        }
        if (!found.TryAdd(text, result))
            return null;
        if (!probe)
        {
            if (LastStage == NoHits)
                LastStage = raw.Stage;
            Note(raw.IsInferred ? DiagnosticKind.Inferred : DiagnosticKind.Accepted, text, raw.Format, raw.Zone,
                raw.IsInferred ? $"Deducción por formato, margen {raw.Margin:0.00}×. {raw.Evidence?.Summary}" : name ?? "Sin filtro de contenido.", raw.Stage);
        }
        return result;
    }

    private static List<string> DecodeWithLibDmtx(Mat gray, int timeoutMs, int maxCount)
    {
        try
        {
            using var bgr = new Mat();
            Cv2.CvtColor(gray, bgr, ColorConversionCodes.GRAY2BGR);
            using var bitmap = OpenCvSharp.Extensions.BitmapConverter.ToBitmap(bgr);
            return new global::DataMatrix.NetCore.DmtxImageDecoder()
                .DecodeImage(bitmap, maxCount, TimeSpan.FromMilliseconds(timeoutMs))
                .Where(text => !string.IsNullOrEmpty(text)).ToList();
        }
        catch (Exception)
        {
            return new();
        }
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

    private static Point[] MapCorners(Position position, Variant variant, Rect roi)
    {
        var raw = new[] { position.TopLeft, position.TopRight, position.BottomRight, position.BottomLeft };
        return raw
            .Select(p => variant.Map(new Point(p.X, p.Y), roi))
            .ToArray();
    }

    public void Dispose() => _reader.Dispose();
}
