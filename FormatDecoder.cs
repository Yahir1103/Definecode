using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ilsan.DataMatrix;

/// <summary>
/// Formato esperado de un codigo, para <see cref="FormatDecoder"/>: texto fijo con
/// campos. <c>{fecha}</c> = AAAAMMDD de los ultimos 2 años; <c>{####}</c> = tantas
/// cifras como almohadillas (de 1 a 5). Ejemplo, la TRAZA de enero:
/// <c>I{fecha}-{####}-{####};MAIN;EBR80757432;1;</c>
/// </summary>
public sealed class DataFormat
{
    private static readonly Regex FieldRegex = new(@"\{(fecha|#{1,5})\}", RegexOptions.Compiled);
    private static readonly ConcurrentDictionary<string, DataFormat> Cache = new();

    /// <summary>Un campo: los codewords de datos que toca y su valor para cada opcion.</summary>
    internal sealed record Field(int Start, int Length, int[] Positions, string[] Options, int[][] Values);

    public string Pattern { get; }
    internal int Size { get; }
    internal int DataCount { get; }
    internal int EccCount { get; }
    internal Field[] Fields { get; }
    /// <summary>Por codeword, sus 8 modulos (indice en el simbolo), del bit alto al bajo.</summary>
    internal int[][] ModulesOf { get; }
    /// <summary>Simbolo con los campos a cero: lo demas es fijo.</summary>
    internal bool[] Base { get; }
    /// <summary>Probabilidad de que cada modulo sea oscuro, sin saber los campos.</summary>
    internal float[] Expected { get; }

    private readonly string _reference;

    /// <summary>Se guarda por dia: parsear un campo de 5 cifras son 100 000 textos.</summary>
    public static DataFormat Parse(string pattern) =>
        Cache.GetOrAdd($"{DateTime.Today:yyyyMMdd}|{pattern}", _ => new DataFormat(pattern));

    public static bool TryParse(string pattern, out string error)
    {
        try { Parse(pattern); error = ""; return true; }
        catch (ArgumentException ex) { error = ex.Message; return false; }
    }

    private DataFormat(string pattern)
    {
        Pattern = pattern;
        var fields = new List<(int Start, int Length, string[] Options)>();
        var text = new StringBuilder();
        int last = 0;
        foreach (Match m in FieldRegex.Matches(pattern))
        {
            text.Append(pattern, last, m.Index - last);
            string[] options = m.Groups[1].Value == "fecha" ? Dates() : Numbers(m.Groups[1].Value.Length);
            fields.Add((text.Length, options[0].Length, options));
            text.Append(options[0]);
            last = m.Index + m.Length;
        }
        text.Append(pattern, last, pattern.Length - last);
        _reference = text.ToString();
        if (fields.Count == 0)
            throw new ArgumentException($"\"{pattern}\": sin campos ({{fecha}}, {{####}}) no hay nada que deducir.");
        if (_reference.Any(c => c < 32 || c > 126 || c == '{' || c == '}'))
            throw new ArgumentException($"\"{pattern}\": solo ASCII imprimible, y como campos {{fecha}} o de {{#}} a {{#####}}.");

        var (codewords, starts) = Ecc200.Ascii(_reference);
        (Size, DataCount, EccCount) = Ecc200.SizeFor(codewords.Count, pattern);

        // Que codewords toca cada campo. Los campos son solo cifras, asi que los
        // pares de digitos caen siempre igual, valga lo que valga el campo.
        int End(int k) => k + 1 < starts.Count ? starts[k + 1] : _reference.Length;
        var owner = new int[codewords.Count];
        Array.Fill(owner, -1);
        Fields = new Field[fields.Count];
        for (int f = 0; f < fields.Count; f++)
        {
            var (start, length, options) = fields[f];
            int[] positions = Enumerable.Range(0, codewords.Count)
                .Where(k => starts[k] < start + length && End(k) > start).ToArray();
            foreach (int k in positions)
            {
                // Un par de cifras con medio campo de cada lado no se puede repartir.
                if (owner[k] >= 0)
                    throw new ArgumentException($"\"{pattern}\": dos campos pegados comparten un par de cifras; sepáralos con un carácter fijo.");
                owner[k] = f;
            }
            char[] chars = _reference.ToCharArray();
            var values = new int[options.Length][];
            for (int o = 0; o < options.Length; o++)
            {
                options[o].CopyTo(0, chars, start, length);
                var cw = Ecc200.Ascii(new string(chars)).Codewords;
                values[o] = positions.Select(k => cw[k]).ToArray();
            }
            Fields[f] = new Field(start, length, positions, options, values);
        }

        int n = Size;
        int[] place = Ecc200.Placement(n - 2);
        ModulesOf = new int[DataCount + EccCount][];
        for (int k = 0; k < ModulesOf.Length; k++)
            ModulesOf[k] = new int[8];
        Base = new bool[n * n];
        for (int i = 0; i < n; i++)
        {
            Base[i * n] = true;                  // L: columna izquierda
            Base[(n - 1) * n + i] = true;        // L: fila de abajo
            if (i % 2 == 0) Base[i] = true;      // reloj de arriba
            if (i % 2 == 1) Base[i * n + n - 1] = true;   // reloj de la derecha
        }
        for (int r = 0; r < n - 2; r++)
        {
            for (int c = 0; c < n - 2; c++)
            {
                int p = place[r * (n - 2) + c], module = (r + 1) * n + c + 1;
                if (p >= 0)
                    ModulesOf[p >> 3][p & 7] = module;
                else
                    Base[module] = p == -2;
            }
        }

        int[] data = Ecc200.Pad(codewords, DataCount);
        foreach (var field in Fields)
            foreach (int k in field.Positions)
                data[k] = 0;
        foreach (int module in Modules(Stream(data)))
            Base[module] ^= true;

        Expected = Base.Select(b => b ? 1f : 0f).ToArray();
        for (int k = DataCount; k < DataCount + EccCount; k++)
            foreach (int module in ModulesOf[k])
                Expected[module] = 0.5f;   // la correccion depende de todo el texto
        foreach (var field in Fields)
            for (int i = 0; i < field.Positions.Length; i++)
                for (int b = 0; b < 8; b++)
                    Expected[ModulesOf[field.Positions[i]][b]] = (float)field.Values.Average(v => (v[i] >> (7 - b)) & 1);
    }

    /// <summary>Modulos que cambia esa opcion del campo, correccion de errores incluida (es lineal: se suman con XOR).</summary>
    internal int[] Delta(Field field, int option)
    {
        var data = new int[DataCount];
        for (int i = 0; i < field.Positions.Length; i++)
            data[field.Positions[i]] = field.Values[option][i];
        return Modules(Stream(data)).ToArray();
    }

    /// <summary>El simbolo completo de esa eleccion (true = modulo oscuro), fila a fila.</summary>
    internal bool[] SymbolOf(int[] choice)
    {
        var symbol = (bool[])Base.Clone();
        for (int f = 0; f < Fields.Length; f++)
            foreach (int module in Delta(Fields[f], choice[f]))
                symbol[module] ^= true;
        return symbol;
    }

    internal string TextOf(int[] choice)
    {
        char[] chars = _reference.ToCharArray();
        for (int f = 0; f < Fields.Length; f++)
            Fields[f].Options[choice[f]].CopyTo(0, chars, Fields[f].Start, Fields[f].Length);
        return new string(chars);
    }

    private int[] Stream(int[] data) => data.Concat(Ecc200.Ecc(data, EccCount)).ToArray();

    private IEnumerable<int> Modules(int[] stream)
    {
        for (int k = 0; k < stream.Length; k++)
            for (int b = 0; b < 8; b++)
                if (((stream[k] >> (7 - b)) & 1) != 0)
                    yield return ModulesOf[k][b];
    }

    private static string[] Dates()
    {
        // ponytail: ultimos 2 años (+1 dia por husos). Fotos mas viejas: ampliar aqui.
        var today = DateTime.Today;
        return Enumerable.Range(-730, 732)
            .Select(d => today.AddDays(d).ToString("yyyyMMdd", CultureInfo.InvariantCulture)).ToArray();
    }

    private static string[] Numbers(int digits) =>
        Enumerable.Range(0, (int)Math.Pow(10, digits)).Select(i => i.ToString("D" + digits, CultureInfo.InvariantCulture)).ToArray();
}

/// <summary>
/// Lectura por formato, para codigos con ~1 px por modulo: hay menos pixeles que
/// modulos y ningun decodificador puede leerlos modulo a modulo, con ningun filtro.
///
/// No lee: deduce. Se sabe el formato (p.ej. la TRAZA), asi que se ajusta la
/// geometria del simbolo con lo que ya se conoce de el (la L, el reloj, el texto
/// fijo), se dibuja cada texto posible tal como saldria en la foto y gana el que
/// mejor explica los pixeles. Lo que lo hace posible es la correccion de errores:
/// cambiar UNA cifra cambia ~80 modulos, asi que el bueno destaca aunque cada
/// modulo por separado se vea mal.
///
/// Para no puntuar millones de combinaciones, dos etapas: cada campo se ordena por
/// separado con solo sus modulos, y se combinan los mejores de cada uno.
///
/// Devuelve el margen sobre el segundo mejor y solo acepta si es claro
/// (<see cref="MinMargin"/>). Medido en 15 JPG reales: el bueno gana por 1.8-3.0x;
/// con un formato equivocado nada pasa de ~1.05x.
/// </summary>
public static partial class FormatDecoder
{
    /// <param name="Margin">Cuanto peor encaja el segundo candidato que el primero.</param>
    public sealed record Guess(string Text, Point[] Corners, double Margin)
    {
        /// <summary>Dibuja como se llego al resultado. Solo dentro de <see cref="Decode"/>: usa su recorte.</summary>
        public ModuleEvidence? Evidence { get; init; }
        internal Action<List<(string Label, Mat Image)>>? Explain { get; init; }
    }

    /// <summary>El ganador, el segundo (para el margen y para enseñarlo) y cuantos textos completos se puntuaron.</summary>
    internal sealed record Found(int[] Best, int[] Second, double Margin, long Combos)
    {
        public string Engine { get; init; } = "CPU";
        public long Evaluated { get; init; } = Combos;
        public bool Expanded { get; init; }
    }

    public const double MinMargin = 1.5;

    /// <summary>Combinaciones a puntuar con correccion de errores, repartidas entre los campos.</summary>
    private const int Budget = 20000;
    /// <summary>Mas grande se reduce: el modelo cuesta por pixel, y a mas de ~3 px/modulo ya lee la escalera normal.</summary>
    private const int MaxSide = 400;

    private static readonly double[] Angles =
        (from k in Enumerable.Range(0, 4)
         from t in new[] { -12, -8, -4, 0, 4, 8, 12 }
         select (k * 90 + t) * Math.PI / 180).ToArray();

    /// <summary>Busca en <paramref name="zone"/> (con un margen) un simbolo de alguno de los formatos.</summary>
    /// <param name="pictures">Si no es null, se llena con imagenes de como se llego al resultado (tambien si no se acepta).</param>
    public static Guess? Decode(Mat image, Rect zone, IReadOnlyList<DataFormat> formats, List<(string Label, Mat Image)>? pictures = null)
        => Decode(image, zone, formats, pictures, out _);

    public static Guess? DecodeWithOptions(Mat image, Rect zone, IReadOnlyList<DataFormat> formats,
        FormatOptions options, out string? conflict) => Decode(image, zone, formats, null, out conflict, options);

    internal static Guess? Decode(Mat image, Rect zone, IReadOnlyList<DataFormat> formats,
        List<(string Label, Mat Image)>? pictures, out string? conflict, FormatOptions? settings = null)
    {
        var options = settings ?? new();
        conflict = null;
        int pad = Math.Max(8, Math.Max(zone.Width, zone.Height) / 4);
        var area = new Rect(zone.X - pad, zone.Y - pad, zone.Width + 2 * pad, zone.Height + 2 * pad)
            .Intersect(new Rect(0, 0, image.Width, image.Height));
        if (area.Width < 12 || area.Height < 12)
            return null;

        using var crop = new Mat(image, area);
        double scale = Math.Min(1.0, (double)MaxSide / Math.Max(area.Width, area.Height));
        if (options.Adaptive && (options.Profile?.SizePx >= 52 || Math.Max(area.Width, area.Height) >= 420))
            scale = Math.Min(scale, 0.5);
        using var resized = new Mat();
        if (scale < 1) Cv2.Resize(crop, resized, new Size(0, 0), scale, scale, InterpolationFlags.Area);
        var pixels = scale < 1 ? resized : crop;
        using var gray8 = new Mat();
        if (pixels.Channels() == 1) pixels.CopyTo(gray8);
        else Cv2.CvtColor(pixels, gray8, ColorConversionCodes.BGR2GRAY);
        using var gray = new Mat();
        gray8.ConvertTo(gray, MatType.CV_32F);
        double blur = options.EstimateBlur ? EdgeBlur(gray) : 0;

        Guess? best = null;
        string? winner = null;
        foreach (var format in formats)
        {
            var guess = DecodeOne(gray, format, options, scale, blur);
            if (guess is null || !double.IsFinite(guess.Margin))
                continue;
            // El margen solo es comparable dentro de una misma búsqueda. Si dos
            // formatos plausibles explican la zona con textos distintos, abstenerse.
            if (guess.Margin >= MinMargin)
            {
                if (guess.Evidence?.Validation == ScaleCheck.Conflict)
                {
                    conflict = "Dos escalas proponen textos distintos para la misma zona.";
                    return null;
                }
                if (winner != null && winner != guess.Text)
                {
                    conflict = "Dos formatos proponen textos distintos para la misma zona.";
                    return null;
                }
                winner = guess.Text;
            }
            if (best is null || guess.Margin > best.Margin)
                best = guess;
        }
        if (pictures is not null)
            best?.Explain?.Invoke(pictures);
        if (best is null || best.Margin < MinMargin)
            return null;
        return best with
        {
            Corners = best.Corners.Select(p => new Point(area.X + p.X / scale, area.Y + p.Y / scale)).ToArray(),
            Explain = null,
        };
    }

    /// <summary>
    /// La plantilla a veces encaja mejor en otra cosa de la zona (texto, una pista) que
    /// en el simbolo: se prueban los 3 mejores sitios y decide la decodificacion.
    /// </summary>
    private static Guess? DecodeOne(Mat gray, DataFormat format, FormatOptions options, double scale, double blur)
    {
        Guess? best = null;
        double expected = options.Profile is { SizePx: > 0 } profile ? scale * profile.SizePx / format.Size : 0;
        double tolerance = options.Profile is { SizeSpreadPx: > 0, SizePx: > 0 } prior
            ? Math.Clamp(3 * prior.SizeSpreadPx / prior.SizePx, 0.22, 0.5) : 0.22;
        var places = Locate(gray, format, expected, options.Profile?.AngleDeg, tolerance);
        for (int i = 0; i < places.Count; i++)
        {
            var guess = DecodeAt(gray, format, places[i], i == 0 ? 3 : 1, options, scale, blur, expected, tolerance);
            if (guess is not null && (best is null || guess.Margin > best.Margin))
                best = guess;
            if (best?.Margin >= MinMargin)
                return best;
        }
        // Un perfil antiguo no debe bloquear otra orientación o tamaño. Reintentar
        // el mejor sitio sin restricciones, siempre dentro de la misma región.
        if (options.Profile != null)
        {
            var wide = Locate(gray, format, 0, null, tolerance);
            if (wide.Count > 0 && !places.Contains(wide[0]))
            {
                var guess = DecodeAt(gray, format, wide[0], 3, options, scale, blur, 0, tolerance);
                if (guess != null && (best == null || best.Margin < guess.Margin)) best = guess;
            }
        }
        return best;
    }

    private static Guess? DecodeAt(Mat gray, DataFormat format, (double X, double Y, double Angle, double Pitch) place, int tries, FormatOptions options, double scale, double blur, double expected, double tolerance)
    {
        int n = format.Size;
        var (cx, cy, angle, pitch) = place;
        int half = (int)Math.Ceiling(n * pitch * 0.85) + 4;
        var box = new Rect((int)cx - half, (int)cy - half, 2 * half, 2 * half).Intersect(new Rect(0, 0, gray.Width, gray.Height));
        if (box.Width < 12 || box.Height < 12)
            return null;
        float[] y;
        using (var sub = new Mat(gray, box))
        using (var patch = sub.Clone())
            patch.GetArray(out y);
        var model = new Model(box.Width, box.Height, n, 4);

        // Geometria. A ~1 px por modulo el error tiene un minimo local cada medio
        // modulo, y el ajuste a la plantilla no distingue bien el bueno (medido: 910
        // el equivocado, ~905 el correcto). Lo que si distingue es decodificar: con la
        // geometria buena un candidato destaca. Asi que rejilla ancha con un modelo
        // barato, y desde los 3 mejores puntos distintos, Nelder-Mead + busqueda hasta
        // que uno destaque. Una sola bajada acertaba 11 de 15 fotos reales; asi, 15.
        double Cost(double[] p) => model.Cost(p, format.Expected, y);

        double[] Start(double x, double yy, double a, double k)
        {
            double c = Math.Cos(a) * k, s = Math.Sin(a) * k;
            return new[] { x - (c - s) * n / 2, yy - (s + c) * n / 2, c, -s, s, c, 0.35 };
        }
        var grid = new List<(double Cost, double Dx, double Dy, double Da, double[] P)>();
        {
            var slices = new (double Cost, double Dx, double Dy, double Da, double[] P)[9][];
            Parallel.For(0, 9, new ParallelOptions { MaxDegreeOfParallelism = 4 }, a =>
            {
                var local = new Model(box.Width, box.Height, n, 2);
                var output = slices[a] = new (double Cost, double Dx, double Dy, double Da, double[] P)[245];
                int cursor = 0;
                double da = a * 2 - 8;
                for (double dx = -1.5; dx <= 1.5; dx += 0.5)
                    for (double dy = -1.5; dy <= 1.5; dy += 0.5)
                        foreach (double k in new[] { 0.94, 0.97, 1.0, 1.03, 1.06 })
                        {
                            var p = Start(cx - box.X + dx, cy - box.Y + dy, angle + da * Math.PI / 180, pitch * k);
                            output[cursor++] = (local.Cost(p, format.Expected, y), dx, dy, da, p);
                        }
            });
            foreach (var slice in slices) grid.AddRange(slice);
        }
        var starts = new List<(double Cost, double Dx, double Dy, double Da, double[] P)>();
        foreach (var g in grid.OrderBy(g => g.Cost))
        {
            if (starts.Count == tries || g.Cost == double.MaxValue)
                break;
            if (starts.All(s => Math.Abs(s.Dx - g.Dx) + Math.Abs(s.Dy - g.Dy) > 0.5 || Math.Abs(s.Da - g.Da) > 2))
                starts.Add(g);
        }
        // Semilla adicional para bordes anchos, sin desplazar las originales.
        if (blur > 0.65 && starts.Count > 0)
        {
            var extra = starts[0];
            extra.P = (double[])extra.P.Clone();
            extra.P[6] = Math.Clamp(blur, 0.55, pitch);
            starts.Add(extra);
        }
        double step = 0.03 * pitch;
        Guess? best = null;
        foreach (var s in starts)
        {
            var fit = NelderMead(Cost, s.P, new[] { 0.5, 0.5, step, step, step, step, 0.15 }, 900);
            fit = NelderMead(Cost, fit, new[] { 0.25, 0.25, step / 2, step / 2, step / 2, step / 2, 0.08 }, 400);
            if (Cost(fit) == double.MaxValue)
                continue;
            double measured = Math.Sqrt(fit[2] * fit[5] - fit[3] * fit[4]);
            if (expected > 0 && Math.Abs(measured - expected) > Math.Max(.25, tolerance) * expected) continue;
            var (columns, target) = model.Design(fit, y);
            var found = Search(format, columns, target, options);
            if (found is null || (best is not null && found.Margin <= best.Margin))
                continue;
            var corners = new[] { (0, 0), (n, 0), (n, n), (0, n) }
                .Select(c => new Point(box.X + fit[0] + fit[2] * c.Item1 + fit[3] * c.Item2, box.Y + fit[1] + fit[4] * c.Item1 + fit[5] * c.Item2))
                .ToArray();
            var second = found.Margin >= MinMargin && double.IsFinite(found.Margin)
                ? VerifyScale(box, fit, format, found, options, scale, columns, target, model.Window(fit)) : (ScaleCheck.Disabled, null, null);
            best = new Guess(format.TextOf(found.Best), corners, found.Margin)
            {
                Evidence = ExplainModules(format, found, fit, columns, scale, second.Item1, second.Item2, second.Item3),
                Explain = pictures => FormatPictures.Draw(pictures, gray, box, y, model.Render, model.Window, fit, format, found),
            };
            if (found.Margin >= MinMargin)
                break;   // ya destaco: las otras geometrias solo cuestan tiempo
        }
        return best;
    }

    /// <summary>Hasta 3 sitios distintos (centro, giro, paso) donde mejor encaja la plantilla, a varios tamaños y giros.</summary>
    private static List<(double X, double Y, double Angle, double Pitch)> Locate(Mat gray, DataFormat format, double expected, double? angleHint, double tolerance)
    {
        int n = format.Size;
        var found = new List<(double Score, (double X, double Y, double Angle, double Pitch) Place)>();
        for (double pitch = 0.6; pitch <= 3.0; pitch *= 1.1)
        {
            int side = (int)Math.Ceiling(n * pitch + 3 * pitch) + 4;
            if (side >= gray.Width || side >= gray.Height)
                break;
            if (expected > 0 && Math.Abs(pitch - expected) > tolerance * expected) continue;
            var model = new Model(side, side, n, 2);
            foreach (double angle in Angles)
            {
                if (angleHint is double a && Math.Abs(Math.IEEERemainder(angle * 180 / Math.PI - a, 360)) > 20) continue;
                double c = Math.Cos(angle) * pitch, s = Math.Sin(angle) * pitch;
                double[] p = { side / 2.0 - (c - s) * n / 2, side / 2.0 - (s + c) * n / 2, c, -s, s, c, 0.5 };
                float[] dark = model.Render(p, format.Expected);
                using var template = new Mat(side, side, MatType.CV_32FC1);
                template.SetArray(dark.Select(d => 255f - 200f * d).ToArray());
                using var result = new Mat();
                Cv2.MatchTemplate(gray, template, result, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(result, out _, out double score, out _, out Point at);
                found.Add((score, (at.X + side / 2.0, at.Y + side / 2.0, angle, pitch)));
            }
        }
        var places = new List<(double X, double Y, double Angle, double Pitch)>();
        foreach (var (_, p) in found.OrderByDescending(f => f.Score))
        {
            if (places.Count == 3)
                break;
            if (places.All(q => double.Hypot(p.X - q.X, p.Y - q.Y) > n * Math.Max(p.Pitch, q.Pitch) / 2))
                places.Add(p);
        }
        return places;
    }

    /// <summary>
    /// Elige la opcion de cada campo (indice por campo), o null si no hay al menos
    /// dos candidatos que comparar.
    /// </summary>
    private static Found? Search(DataFormat format, float[][] a, float[] y, FormatOptions options)
    {
        var fields = format.Fields;
        var fit = new Fit(a, y);
        float[] expected = format.Expected;

        // Etapa 1: cada campo por separado. Lo demas se deja en su valor esperado y
        // solo cambian los modulos de datos del campo (la correccion, sin el resto, no se sabe).
        double[] ge = fit.Times(expected);
        double spE = 0, spyE = 0, sppE = 0;
        for (int j = 0; j < expected.Length; j++)
        {
            spE += expected[j] * fit.S[j];
            spyE += expected[j] * fit.C[j];
            sppE += expected[j] * ge[j];
        }
        int perField = fields.Length == 1 ? Budget : Math.Max(8, (int)Math.Ceiling(Math.Pow(Budget, 1.0 / fields.Length)));
        var top = new int[fields.Length][];
        for (int f = 0; f < fields.Length; f++)
        {
            var field = fields[f];
            int[] modules = field.Positions.SelectMany(k => format.ModulesOf[k]).ToArray();
            var scores = ScoreField(field, modules, expected, fit, ge, spE, spyE, sppE);
            int limit = options.Adaptive && fields.Length == 3 ? (f == 1 ? 256 : 128) : perField;
            top[f] = Enumerable.Range(0, scores.Length).OrderBy(o => scores[o]).Take(limit).ToArray();
        }

        if (fields.Length == 3) return RankThree(format, fit, top, options);

        // Etapa 2: combinar los mejores, ahora con la correccion de errores. El campo
        // con mas opciones va en el bucle de dentro, que solo suma lo que cambia.
        int lastField = Enumerable.Range(0, fields.Length).MaxBy(f => top[f].Length);
        var deltas = new int[fields.Length][][];
        for (int f = 0; f < fields.Length; f++)
            deltas[f] = top[f].Select(o => format.Delta(fields[f], o)).ToArray();

        // Pares de modulos vecinos dentro de cada cambio del campo de dentro: el termino
        // cuadratico del cambio, sin buscar vecinos en cada combinacion.
        var inDelta = new bool[fit.N];
        var pairs = deltas[lastField].Select(flip =>
        {
            foreach (int j in flip)
                inDelta[j] = true;
            var list = new List<(int J, int K, float G)>();
            foreach (int j in flip)
                foreach (var (k, g) in fit.Neighbors[j])
                    if (inDelta[k])
                        list.Add((j, k, g));
            foreach (int j in flip)
                inDelta[j] = false;
            return list.ToArray();
        }).ToArray();

        double best = double.MaxValue, second = double.MaxValue;
        int[]? bestChoice = null, secondChoice = null;
        var pick = new int[fields.Length];   // indice dentro de top[f]
        var symbol = new bool[fit.N];
        var sign = new double[fit.N];        // +1 si el cambio oscurece el modulo, -1 si lo aclara
        var gp = new double[fit.N];
        long combos = 0;
        while (true)
        {
            Array.Copy(format.Base, symbol, symbol.Length);
            for (int f = 0; f < fields.Length; f++)
                if (f != lastField)
                    foreach (int module in deltas[f][pick[f]])
                        symbol[module] ^= true;
            double spP = 0, spyP = 0, sppP = 0;
            Array.Clear(gp);
            for (int j = 0; j < fit.N; j++)
            {
                if (!symbol[j])
                    continue;
                spP += fit.S[j];
                spyP += fit.C[j];
                foreach (var (k, g) in fit.Neighbors[j])
                    gp[k] += g;
            }
            for (int j = 0; j < fit.N; j++)
            {
                sign[j] = symbol[j] ? -1 : 1;
                if (symbol[j])
                    sppP += gp[j];
            }

            for (int i = 0; i < top[lastField].Length; i++)
            {
                double sp = spP, spy = spyP, spp = sppP;
                foreach (int j in deltas[lastField][i])
                {
                    sp += sign[j] * fit.S[j];
                    spy += sign[j] * fit.C[j];
                    spp += 2 * sign[j] * gp[j];
                }
                foreach (var (j, k, g) in pairs[i])
                    spp += sign[j] * sign[k] * g;

                double sse = fit.Residual(sp, spy, spp);
                combos++;
                if (sse < best)
                {
                    (second, secondChoice) = (best, bestChoice);
                    best = sse;
                    pick[lastField] = i;
                    bestChoice = Enumerable.Range(0, fields.Length).Select(f => top[f][pick[f]]).ToArray();
                }
                else if (sse < second)
                {
                    second = sse;
                    secondChoice = Enumerable.Range(0, fields.Length).Select(f => top[f][f == lastField ? i : pick[f]]).ToArray();
                }
            }

            // Siguiente combinacion de los otros campos (cuenta tipo odometro).
            int next = 0;
            for (; next < fields.Length; next++)
            {
                if (next == lastField)
                    continue;
                if (++pick[next] < top[next].Length)
                    break;
                pick[next] = 0;
            }
            if (next == fields.Length)
                break;
        }

        if (bestChoice is null || secondChoice is null || best <= 0)
            return null;
        return new Found(bestChoice, secondChoice, second / best, combos);
    }

    /// <summary>
    /// El error de un candidato sin tocar los pixeles: la prediccion es una suma de
    /// columnas, asi que basta con la suma de cada una (S), su producto con la foto
    /// (C) y el de cada par de modulos vecinos (G). Cada candidato cuesta lo que
    /// cambia, no lo que mide la ventana.
    /// </summary>
    private sealed class Fit
    {
        public readonly int N;
        public readonly double[] S, C;
        public readonly float[] G;
        public readonly (int K, float G)[][] Neighbors;
        private readonly double _count, _sy, _syy;
        public double Count => _count;
        public double SumY => _sy;
        public double SumYY => _syy;

        public Fit(float[][] a, float[] y)
        {
            N = a.Length;
            S = new double[N];
            C = new double[N];
            G = new float[N * N];
            var touching = new List<(int Module, float Value)>[y.Length];
            for (int i = 0; i < y.Length; i++)
                touching[i] = new List<(int, float)>();
            for (int j = 0; j < N; j++)
            {
                for (int i = 0; i < y.Length; i++)
                {
                    float v = a[j][i];
                    if (Math.Abs(v) < 1e-7f)
                        continue;
                    S[j] += v;
                    C[j] += v * y[i];
                    touching[i].Add((j, v));
                }
            }
            foreach (var list in touching)
                foreach (var (j, vj) in list)
                    foreach (var (k, vk) in list)
                        G[j * N + k] += vj * vk;
            // ponytail: las colas del desenfoque dan ~100 vecinos de peso despreciable;
            // por debajo de 1e-4 de la diagonal no mueven el error y multiplican el coste.
            float floor = 1e-4f * Enumerable.Range(0, N).Max(j => G[j * N + j]);
            Neighbors = new (int, float)[N][];
            for (int j = 0; j < N; j++)
                Neighbors[j] = Enumerable.Range(0, N).Where(k => Math.Abs(G[j * N + k]) > floor).Select(k => (k, G[j * N + k])).ToArray();

            _count = y.Length;
            foreach (float v in y)
            {
                _sy += v;
                _syy += (double)v * v;
            }
        }

        public double[] Times(float[] m)
        {
            var result = new double[N];
            for (int j = 0; j < N; j++)
                foreach (var (k, g) in Neighbors[j])
                    result[j] += g * m[k];
            return result;
        }

        /// <summary>Lo mismo que <see cref="Model.Residual"/>, con las sumas ya hechas.</summary>
        public double Residual(double sp, double spy, double spp)
        {
            if (_count < 50)
                return double.MaxValue;
            double cov = spy - sp * _sy / _count, variance = spp - sp * sp / _count;
            if (cov >= 0 || variance <= 1e-9)
                return double.MaxValue;
            return (_syy - _sy * _sy / _count - cov * cov / variance) / _count;
        }
    }

    private static double[] NelderMead(Func<double[], double> f, double[] x0, double[] step, int maxEvals)
    {
        int d = x0.Length;
        var points = new double[d + 1][];
        var values = new double[d + 1];
        for (int i = 0; i <= d; i++)
        {
            points[i] = (double[])x0.Clone();
            if (i > 0) points[i][i - 1] += step[i - 1];
            values[i] = f(points[i]);
        }
        int evals = d + 1;
        double[] Along(double[] from, double[] to, double t) => from.Select((v, k) => v + t * (to[k] - v)).ToArray();
        while (evals < maxEvals)
        {
            var order = Enumerable.Range(0, d + 1).OrderBy(i => values[i]).ToArray();
            points = order.Select(i => points[i]).ToArray();
            values = order.Select(i => values[i]).ToArray();
            if (values[d] - values[0] <= 1e-7 * Math.Abs(values[0]) + 1e-12)
                break;
            var centroid = new double[d];
            for (int i = 0; i < d; i++)
                for (int k = 0; k < d; k++)
                    centroid[k] += points[i][k] / d;
            var reflected = Along(points[d], centroid, 2);
            double fr = f(reflected); evals++;
            if (fr < values[0])
            {
                var expanded = Along(points[d], centroid, 3);
                double fe = f(expanded); evals++;
                (points[d], values[d]) = fe < fr ? (expanded, fe) : (reflected, fr);
            }
            else if (fr < values[d - 1])
            {
                (points[d], values[d]) = (reflected, fr);
            }
            else
            {
                var contracted = Along(points[d], centroid, 0.5);
                double fc = f(contracted); evals++;
                if (fc < values[d])
                {
                    (points[d], values[d]) = (contracted, fc);
                }
                else
                {
                    for (int i = 1; i <= d; i++)
                    {
                        points[i] = Along(points[0], points[i], 0.5);
                        values[i] = f(points[i]); evals++;
                    }
                }
            }
        }
        return points[Enumerable.Range(0, d + 1).MinBy(i => values[i])];
    }

    /// <summary>
    /// Como sale el simbolo en la foto: cada modulo (u, v) cae en
    /// x = p0 + p2*u + p3*v, y = p1 + p4*u + p5*v; desenfoque gaussiano p6; y cada
    /// pixel promedia su area (submuestreo S x S).
    /// </summary>
    private sealed class Model(int width, int height, int n, int s)
    {
        public float[] Render(double[] p, float[] darkness) => Render(p, darkness, Index(p));

        private float[] Render(double[] p, float[] darkness, int[] index)
        {
            var hr = new float[index.Length];
            for (int i = 0; i < index.Length; i++)
                hr[i] = index[i] >= 0 ? darkness[index[i]] : 0f;
            return Blur(hr, p[6]);
        }

        private float[]? workBig, workSmall;
        private double CompactCost(double[] p, float[] darkness, float[] y)
        {
            // Área mínima que contiene el símbolo y el margen de desenfoque.
            double xa = p[0], xb = p[0] + n * p[2], xc = p[0] + n * p[3], xd = p[0] + n * (p[2] + p[3]);
            double ya = p[1], yb = p[1] + n * p[4], yc = p[1] + n * p[5], yd = p[1] + n * (p[4] + p[5]);
            int pad = 2 + (int)Math.Ceiling(4 * Math.Abs(p[6]));
            int x0 = Math.Max(0, (int)Math.Floor(Math.Min(Math.Min(xa, xb), Math.Min(xc, xd))) - pad);
            int x1 = Math.Min(width, (int)Math.Ceiling(Math.Max(Math.Max(xa, xb), Math.Max(xc, xd))) + pad);
            int y0 = Math.Max(0, (int)Math.Floor(Math.Min(Math.Min(ya, yb), Math.Min(yc, yd))) - pad);
            int y1 = Math.Min(height, (int)Math.Ceiling(Math.Max(Math.Max(ya, yb), Math.Max(yc, yd))) + pad);
            int w = (x1 - x0) * s, h = (y1 - y0) * s;
            if (w < 2 || h < 2) return double.MaxValue;
            workBig ??= new float[width * height * s * s];
            workSmall ??= new float[width * height];
            var (ia, ib, ic, id) = Inverse(p);
            for (int r = 0; r < h; r++)
            {
                double dy = (r + y0 * s + 0.5) / s - p[1];
                for (int c = 0; c < w; c++)
                {
                    double dx = (c + x0 * s + 0.5) / s - p[0];
                    double u = ia * dx + ib * dy, v = ic * dx + id * dy;
                    workBig[r * w + c] = u >= 0 && u < n && v >= 0 && v < n ? darkness[(int)v * n + (int)u] : 0f;
                }
            }
            using var big = Mat.FromPixelData(h, w, MatType.CV_32FC1, workBig);
            using var tiny = Mat.FromPixelData(h / s, w / s, MatType.CV_32FC1, workSmall);
            double sigma = Math.Abs(p[6]) * s;
            if (sigma > 0.05) Cv2.GaussianBlur(big, big, new Size(0, 0), sigma);
            Cv2.Resize(big, tiny, new Size(w / s, h / s), 0, 0, InterpolationFlags.Area);
            const double margin = 0.8;
            double count = 0, sp = 0, sy = 0, spp = 0, spy = 0, syy = 0;
            for (int r = y0; r < y1; r++)
            {
                double dy = r + 0.5 - p[1];
                for (int c = x0; c < x1; c++)
                {
                    double dx = c + 0.5 - p[0], u = ia * dx + ib * dy, v = ic * dx + id * dy;
                    if (!(u > -margin && u < n + margin && v > -margin && v < n + margin * 0.6)) continue;
                    double a = workSmall[(r - y0) * (x1 - x0) + c - x0], b = y[r * width + c];
                    count++; sp += a; sy += b; spp += a * a; spy += a * b; syy += b * b;
                }
            }
            if (count < 50) return double.MaxValue;
            double cov = spy - sp * sy / count, variance = spp - sp * sp / count;
            if (cov >= 0 || variance <= 1e-9) return double.MaxValue;
            return (syy - sy * sy / count - cov * cov / variance) / count;
        }
        public double Cost(double[] p, float[] darkness, float[] y)
        {
            double pitch = Math.Sqrt(Math.Abs(p[2] * p[5] - p[3] * p[4]));
            if (p[2] * p[5] - p[3] * p[4] <= 0 || pitch < 0.4 || pitch > 4 || Math.Abs(p[6]) > 3)
                return double.MaxValue;
            return CompactCost(p, darkness, y);
        }

        /// <summary>Una columna por modulo: lo que oscurece cada pixel de la ventana si ese modulo es tinta.</summary>
        public (float[][] Columns, float[] Y) Design(double[] p, float[] y)
        {
            int[] index = Index(p);
            bool[] window = Window(p);
            int[] keep = Enumerable.Range(0, window.Length).Where(i => window[i]).ToArray();
            var columns = new float[n * n][];
            {
                int chunk = (columns.Length + 7) / 8;
                Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 4 }, part =>
                {
                    float[] high = new float[index.Length], low = new float[width * height];
                    using var big = Mat.FromPixelData(height * s, width * s, MatType.CV_32FC1, high);
                    using var small = Mat.FromPixelData(height, width, MatType.CV_32FC1, low);
                    double k = Math.Abs(p[6]) * s;
                    for (int j = part * chunk; j < Math.Min((part + 1) * chunk, columns.Length); j++)
                    {
                        for (int i = 0; i < high.Length; i++) high[i] = index[i] == j ? 1f : 0f;
                        if (k > 0.05) Cv2.GaussianBlur(big, big, new Size(0, 0), k);
                        Cv2.Resize(big, small, new Size(width, height), 0, 0, InterpolationFlags.Area);
                        columns[j] = new float[keep.Length];
                        for (int i = 0; i < keep.Length; i++) columns[j][i] = low[keep[i]];
                    }
                });
                return (columns, keep.Select(i => y[i]).ToArray());
            }
        }

        /// <summary>Pixeles que miran el simbolo y un poco de su margen; abajo menos, porque suele haber texto impreso.</summary>
        public bool[] Window(double[] p)
        {
            const double margin = 0.8;
            var (ia, ib, ic, id) = Inverse(p);
            var window = new bool[width * height];
            for (int r = 0; r < height; r++)
            {
                for (int c = 0; c < width; c++)
                {
                    double dx = c + 0.5 - p[0], dy = r + 0.5 - p[1];
                    double u = ia * dx + ib * dy, v = ic * dx + id * dy;
                    window[r * width + c] = u > -margin && u < n + margin && v > -margin && v < n + margin * 0.6;
                }
            }
            return window;
        }

        private int[] Index(double[] p)
        {
            var (ia, ib, ic, id) = Inverse(p);
            int w = width * s, h = height * s;
            var index = new int[w * h];
            for (int r = 0; r < h; r++)
            {
                double dy = (r + 0.5) / s - p[1];
                for (int c = 0; c < w; c++)
                {
                    double dx = (c + 0.5) / s - p[0];
                    double u = ia * dx + ib * dy, v = ic * dx + id * dy;
                    index[r * w + c] = u >= 0 && u < n && v >= 0 && v < n ? (int)v * n + (int)u : -1;
                }
            }
            return index;
        }

        private static (double, double, double, double) Inverse(double[] p)
        {
            double det = p[2] * p[5] - p[3] * p[4];
            return (p[5] / det, -p[3] / det, -p[4] / det, p[2] / det);
        }

        private float[] Blur(float[] hr, double sigma)
        {
            using var big = new Mat(height * s, width * s, MatType.CV_32FC1);
            big.SetArray(hr);
            double k = Math.Abs(sigma) * s;
            if (k > 0.05)
                Cv2.GaussianBlur(big, big, new Size(0, 0), k);
            using var small = new Mat();
            Cv2.Resize(big, small, new Size(width, height), 0, 0, InterpolationFlags.Area);
            small.GetArray(out float[] result);
            return result;
        }

        /// <summary>Error cuadratico medio tras ajustar brillo y contraste; la tinta tiene que oscurecer.</summary>
        public static double Residual(float[] predicted, float[] y, bool[]? mask)
        {
            double count = 0, sp = 0, sy = 0, spp = 0, spy = 0, syy = 0;
            for (int i = 0; i < y.Length; i++)
            {
                if (mask is not null && !mask[i])
                    continue;
                double a = predicted[i], b = y[i];
                count++; sp += a; sy += b; spp += a * a; spy += a * b; syy += b * b;
            }
            if (count < 50)
                return double.MaxValue;
            double cov = spy - sp * sy / count, variance = spp - sp * sp / count;
            if (cov >= 0 || variance <= 1e-9)
                return double.MaxValue;
            return (syy - sy * sy / count - cov * cov / variance) / count;
        }
    }
}

/// <summary>
/// Lo minimo de Data Matrix ECC200 para GENERAR simbolos: codificacion ASCII (con
/// pares de digitos, como las impresoras de etiquetas), relleno, Reed-Solomon y
/// colocacion (ISO 16022, anexo F). Solo cuadrados de una region, de 10x10 a 26x26:
/// un codigo que llega a ~1 px por modulo es chico por fuerza.
/// </summary>
internal static class Ecc200
{
    private static readonly (int Size, int Data, int Ecc)[] Sizes =
    {
        (10, 3, 5), (12, 5, 7), (14, 8, 10), (16, 12, 12), (18, 18, 14),
        (20, 22, 18), (22, 30, 20), (24, 36, 24), (26, 44, 28),
    };

    private static readonly int[] Exp = new int[512];
    private static readonly int[] Log = new int[256];
    private static readonly ConcurrentDictionary<int, int[]> Generators = new();

    static Ecc200()
    {
        for (int i = 0, x = 1; i < 255; i++)
        {
            Exp[i] = x;
            Log[x] = i;
            x <<= 1;
            if ((x & 0x100) != 0)
                x ^= 0x12D;
        }
        for (int i = 255; i < 512; i++)
            Exp[i] = Exp[i - 255];
    }

    public static (int Size, int Data, int Ecc) SizeFor(int dataCodewords, string pattern) =>
        Sizes.FirstOrDefault(s => s.Data >= dataCodewords) is { Size: > 0 } size
            ? size
            : throw new ArgumentException($"\"{pattern}\": {dataCodewords} codewords no caben en un símbolo de hasta 26x26.");

    private static int Mul(int a, int b) => a == 0 || b == 0 ? 0 : Exp[Log[a] + Log[b]];

    public static int[] Ecc(int[] data, int count)
    {
        int[] g = Generators.GetOrAdd(count, c =>
        {
            int[] gen = { 1 };
            for (int i = 1; i <= c; i++)
            {
                var next = new int[gen.Length + 1];
                for (int k = 0; k < gen.Length; k++)
                {
                    next[k] ^= gen[k];
                    next[k + 1] ^= Mul(gen[k], Exp[i]);
                }
                gen = next;
            }
            return gen;
        });
        var rem = new int[count];
        foreach (int d in data)
        {
            int f = d ^ rem[0];
            for (int j = 0; j < count - 1; j++)
                rem[j] = rem[j + 1] ^ Mul(f, g[j + 1]);
            rem[count - 1] = Mul(f, g[count]);
        }
        return rem;
    }

    /// <returns>Los codewords y, de cada uno, el primer caracter que cubre (un par de cifras cubre dos).</returns>
    public static (List<int> Codewords, List<int> Starts) Ascii(string text)
    {
        var codewords = new List<int>();
        var starts = new List<int>();
        for (int i = 0; i < text.Length;)
        {
            starts.Add(i);
            if (i + 1 < text.Length && char.IsAsciiDigit(text[i]) && char.IsAsciiDigit(text[i + 1]))
            {
                codewords.Add(130 + (text[i] - '0') * 10 + (text[i + 1] - '0'));
                i += 2;
            }
            else
            {
                codewords.Add(text[i] + 1);
                i++;
            }
        }
        return (codewords, starts);
    }

    public static int[] Pad(List<int> codewords, int count)
    {
        var data = new int[count];
        codewords.CopyTo(data);
        for (int k = codewords.Count; k < count; k++)
        {
            int pad = 129 + 149 * (k + 1) % 253 + 1;
            data[k] = k == codewords.Count ? 129 : pad > 254 ? pad - 254 : pad;
        }
        return data;
    }

    /// <summary>
    /// Donde va cada bit, en la region de datos (side x side): codeword*8 + bit (0 = el
    /// alto); -1 / -2 = modulo fijo apagado / encendido de la esquina.
    /// </summary>
    public static int[] Placement(int side)
    {
        int nrow = side, ncol = side;
        var cells = new int[nrow * ncol];
        Array.Fill(cells, int.MinValue);
        void Module(int r, int c, int ch, int bit)
        {
            if (r < 0) { r += nrow; c += 4 - ((nrow + 4) % 8); }
            if (c < 0) { c += ncol; r += 4 - ((ncol + 4) % 8); }
            cells[r * ncol + c] = ch * 8 + bit - 1;
        }
        void Utah(int r, int c, int ch)
        {
            Module(r - 2, c - 2, ch, 1); Module(r - 2, c - 1, ch, 2);
            Module(r - 1, c - 2, ch, 3); Module(r - 1, c - 1, ch, 4); Module(r - 1, c, ch, 5);
            Module(r, c - 2, ch, 6); Module(r, c - 1, ch, 7); Module(r, c, ch, 8);
        }
        void Corner(int ch, params (int R, int C)[] at)
        {
            for (int b = 0; b < 8; b++)
                Module(at[b].R, at[b].C, ch, b + 1);
        }

        int chr = 0, row = 4, col = 0;
        do
        {
            if (row == nrow && col == 0)
                Corner(chr++, (nrow - 1, 0), (nrow - 1, 1), (nrow - 1, 2), (0, ncol - 2), (0, ncol - 1), (1, ncol - 1), (2, ncol - 1), (3, ncol - 1));
            if (row == nrow - 2 && col == 0 && ncol % 4 != 0)
                Corner(chr++, (nrow - 3, 0), (nrow - 2, 0), (nrow - 1, 0), (0, ncol - 4), (0, ncol - 3), (0, ncol - 2), (0, ncol - 1), (1, ncol - 1));
            if (row == nrow - 2 && col == 0 && ncol % 8 == 4)
                Corner(chr++, (nrow - 3, 0), (nrow - 2, 0), (nrow - 1, 0), (0, ncol - 2), (0, ncol - 1), (1, ncol - 1), (2, ncol - 1), (3, ncol - 1));
            if (row == nrow + 4 && col == 2 && ncol % 8 == 0)
                Corner(chr++, (nrow - 1, 0), (nrow - 1, ncol - 1), (0, ncol - 3), (0, ncol - 2), (0, ncol - 1), (1, ncol - 3), (1, ncol - 2), (1, ncol - 1));
            do
            {
                if (row < nrow && col >= 0 && cells[row * ncol + col] == int.MinValue)
                    Utah(row, col, chr++);
                row -= 2; col += 2;
            } while (row >= 0 && col < ncol);
            row += 1; col += 3;
            do
            {
                if (row >= 0 && col < ncol && cells[row * ncol + col] == int.MinValue)
                    Utah(row, col, chr++);
                row += 2; col -= 2;
            } while (row < nrow && col >= 0);
            row += 3; col += 1;
        } while (row < nrow || col < ncol);

        if (cells[nrow * ncol - 1] == int.MinValue)
        {
            cells[nrow * ncol - 1] = cells[(nrow - 2) * ncol + ncol - 2] = -2;
            cells[nrow * ncol - 2] = cells[(nrow - 2) * ncol + ncol - 1] = -1;
        }
        return cells;
    }
}
