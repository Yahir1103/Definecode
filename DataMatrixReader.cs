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
    bool Trimmed = false);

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

    public long DecodeCalls { get; private set; }
    public long Hits { get; private set; }
    public string LastStage { get; private set; } = "-";
    public double LastMs { get; private set; }

    public DataMatrixReader(ReaderOptions? options = null)
    {
        _options = options ?? new ReaderOptions();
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

        foreach (var area in areas)
        {
            // Con zonas explicitas, cada zona para en cuanto da UN codigo: se
            // dibuja una zona por codigo, asi que seguir rascando la misma zona
            // es trabajo tirado (y arriesga leer algo que no toca). Sin zonas,
            // el unico tope es MaxCodes.
            int stopAt = zoned ? Math.Min(found.Count + 1, maxCodes) : maxCodes;
            ReadIn(image, area, found, stopAt, ref stage);
            if (found.Count >= maxCodes)
                break;
        }

        // Las zonas son un acelerador, no un filtro. Si no salio nada se mira el
        // resto: medido, un ancla mal encontrada hacia perder 13-17 fotos de 341
        // que sin zona si se leian. Poner RoiFallback=false solo si las zonas
        // existen para EXCLUIR codigos vecinos, no para ir mas rapido.
        if (found.Count == 0 && _options.RoiFallback && (areas.Count > 1 || areas[0] != full))
        {
            ReadIn(image, full, found, maxCodes, ref stage);
            if (found.Count > 0)
                stage += " (fuera de las zonas)";
        }

        LastMs = watch.Elapsed.TotalMilliseconds;
        LastStage = stage;
        if (found.Count > 0)
            Hits++;

        return found.Values.Select(r => r with { ElapsedMs = LastMs }).ToList();
    }

    /// <summary>
    /// Busca dentro de una zona, acumulando en <paramref name="found"/>.
    /// Para cuando <paramref name="found"/> llega a <paramref name="stopAt"/>.
    /// </summary>
    private void ReadIn(Mat image, Rect rect, Dictionary<string, CodeResult> found, int stopAt, ref string stage)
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
        if (_options.UseLibDmtx && found.Count == 0)
        {
            var copy = gray.Clone();
            int budgetMs = DmtxBudgetMs;
            dmtxTask = Task.Run(() =>
            {
                try { return DecodeWithLibDmtx(copy, rect, budgetMs, maxCodes); }
                finally { copy.Dispose(); }
            });
        }

        foreach (var variant in Restoration.Variants(gray, _options.Effort))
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
        if (found.Count < maxCodes && _options.RescueSmallSymbols)
        {
            foreach (var box in Locator.Candidates(gray))
            {
                using var candidate = new Mat(gray, box);
                var candidateRoi = new Rect(rect.X + box.X, rect.Y + box.Y, box.Width, box.Height);

                int before = found.Count;
                foreach (var variant in Restoration.Variants(candidate, Effort.Thorough))
                {
                    Collect(variant, candidateRoi, found, Binarizer.LocalAverage, maxCodes);
                    if (variant.TryGlobal)
                        Collect(variant, candidateRoi, found, Binarizer.GlobalHistogram, maxCodes);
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
        for (int i = 0; i < areas.Count; i++)
        {
            string prefix = zoned ? $"zona {i + 1} · " : "";
            // Mismo tope por zona que en Read: una zona, un codigo.
            int stopAt = zoned ? Math.Min(found.Count + 1, maxCodes) : maxCodes;
            foreach (var step in TraceIn(image, areas[i], found, stopAt, prefix))
                yield return step;
            if (found.Count >= maxCodes)
                yield break;
        }

        // Mismo RoiFallback que Read: si las zonas no dieron nada, el resto de la
        // imagen. Sin esto el Inspector decia "no leido" donde Read si leia.
        if (found.Count == 0 && _options.RoiFallback && (areas.Count > 1 || areas[0] != full))
        {
            foreach (var step in TraceIn(image, full, found, maxCodes, "fuera de las zonas · "))
                yield return step;
        }
    }

    private IEnumerable<TraceStep> TraceIn(Mat image, Rect rect, Dictionary<string, CodeResult> found, int stopAt, string prefix)
    {
        var full = new Rect(0, 0, image.Width, image.Height);
        using var crop = rect == full ? image.Clone() : new Mat(image, rect);
        using var gray = new Mat();
        if (crop.Channels() == 1)
            crop.CopyTo(gray);
        else
            Cv2.CvtColor(crop, gray, ColorConversionCodes.BGR2GRAY);

        int before = found.Count;
        foreach (var variant in Restoration.Variants(gray, _options.Effort))
        {
            yield return Step(variant, prefix + variant.Label, rect, found, stopAt);
            if (found.Count >= stopAt)
                yield break;
        }

        // El rescate solo se traza si esta zona no dio nada, a diferencia de Read
        // (que lo corre mientras falten codigos). Si no, serian cientos de pasos ilegibles.
        int maxCodes = Math.Max(1, stopAt);
        if (found.Count == before && _options.RescueSmallSymbols)
        {
            // Mismos cortes que Read: si no, el Inspector enseñaria trabajo que el
            // lector real nunca hace.
            int index = 0;
            foreach (var box in Locator.Candidates(gray))
            {
                index++;
                using var candidate = new Mat(gray, box);
                var candidateRoi = new Rect(rect.X + box.X, rect.Y + box.Y, box.Width, box.Height);

                int hadBefore = found.Count;
                foreach (var variant in Restoration.Variants(candidate, Effort.Thorough))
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
        if (_options.UseLibDmtx && found.Count == 0)
        {
            foreach (var result in DecodeWithLibDmtx(gray, rect, DmtxBudgetMs, maxCodes).Take(maxCodes))
                found[result.Text] = result;
            string? text = found.Count > 0 ? found.Keys.First() : null;
            yield return new TraceStep(prefix + "libdmtx", gray, 1.0, text);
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

    private void Collect(Variant variant, Rect roi, Dictionary<string, CodeResult> found, Binarizer binarizer, int maxCodes)
    {
        if (found.Count >= maxCodes)
            return;

        Barcode[] barcodes;
        try
        {
            _reader.Binarizer = binarizer;
            var image = variant.Image;
            var view = new ImageView(image.Data, image.Width, image.Height, ImageFormat.Lum, (int)image.Step(), 1);
            barcodes = _reader.From(view);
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
                    variant.Label,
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

    private static Point[] MapCorners(Position position, double scale, Rect roi)
    {
        var raw = new[] { position.TopLeft, position.TopRight, position.BottomRight, position.BottomLeft };
        return raw
            .Select(p => new Point((int)(p.X / scale) + roi.X, (int)(p.Y / scale) + roi.Y))
            .ToArray();
    }

    public void Dispose() => _reader.Dispose();
}
