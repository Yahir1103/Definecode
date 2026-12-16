using System.ComponentModel;
using System.ComponentModel.Design;
using System.Drawing.Design;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Forms.Design;
using OpenCvSharp;

namespace Ilsan.DataMatrix.Inspector;

/// <summary>Como se lee una placa. Se guarda con el modelo; se edita en Configuracion.</summary>
public sealed class ModelConfig : ModelSettings
{

    [Category("Lectura"), DisplayName("Esfuerzo")]
    [Description("Fast: lo recomendado en produccion. Balanced y Thorough prueban variantes mas caras, para fotos dificiles.")]
    public override Effort Effort { get => base.Effort; set => base.Effort = value; }

    [Category("Lectura"), DisplayName("Codigos a leer")]
    [Description("Cantidad esperada en la foto. Usa 2 para la validación de placa con SERIAL y TRAZA.")]
    public override int MaxCodes { get => base.MaxCodes; set => base.MaxCodes = value; }

    [Category("Lectura"), DisplayName("Solo formatos conocidos")]
    [Description("Descarta textos distintos de SERIAL o TRAZA. Cuando se identifica la parte y se valida la placa, este filtro se aplica siempre.")]
    public override bool OnlyKnownFormats { get => base.OnlyKnownFormats; set => base.OnlyKnownFormats = value; }

    [Category("Lectura"), DisplayName("Reconstruir cuadrícula")]
    [Description("Si falla la lectura normal, busca el contorno de Data Matrix o los tres localizadores de QR y vuelve a leer la cuadrícula rectificada.")]
    public override bool ReconstructGrid { get => base.ReconstructGrid; set => base.ReconstructGrid = value; }

    [Category("Validación de placa"), DisplayName("Validar SERIAL y TRAZA")]
    [Description("Para dos códigos y una parte reconocida, exige un SERIAL y una TRAZA de esa parte. Las deducciones siempre se validan con los datos de la foto y del modelo.")]
    public override bool ValidateBoard { get => base.ValidateBoard; set => base.ValidateBoard = value; }

    [Category("Validación de placa"), DisplayName("Parte esperada")]
    [Description("Ejemplo EBR80757432. En blanco se reconoce el número EBR del modelo o el prefijo EBR80757432 de la foto. La parte explícita tiene prioridad.")]
    public override string ExpectedPart { get => base.ExpectedPart; set => base.ExpectedPart = value; }

    [Category("Zonas"), DisplayName("Solo dentro de las zonas")]
    [Description("Con una receta activa, exige encontrar el ancla y excluye códigos fuera de las zonas. Al desactivarlo se permite ampliar una zona fallida y buscar en la foto completa.")]
    public override bool OnlyZones { get => base.OnlyZones; set => base.OnlyZones = value; }

    [Category("Lectura por formato"), DisplayName("Búsqueda adaptativa")]
    [Description("Si los 28 valores por campo no bastan, amplía la búsqueda para formatos de tres campos.")]
    public override bool AdaptiveSearch { get => base.AdaptiveSearch; set => base.AdaptiveSearch = value; }

    [Category("Lectura por formato"), DisplayName("GPU automática")]
    [Description("Usa OpenCL de doble precisión para comparar combinaciones. Si no está disponible, usa CPU.")]
    public override bool UseGpu { get => base.UseGpu; set => base.UseGpu = value; }

    [Category("Lectura por formato"), DisplayName("Confirmar a otra escala")]
    [Description("Exige coincidencia con margen suficiente al remuestrear. Deja pendiente una deducción no confirmada.")]
    public override bool ValidateScales { get => base.ValidateScales; set => base.ValidateScales = value; }

    [Category("Lectura por formato"), DisplayName("Estimar y corregir desenfoque")]
    [Description("Aplica Wiener en recortes aprendidos de Data Matrix grandes y añade un ajuste geométrico cuando la imagen está borrosa.")]
    public override bool EstimateBlur { get => base.EstimateBlur; set => base.EstimateBlur = value; }

    [Category("Lectura por formato"), DisplayName("Activada")]
    [Description("Para TRAZA borrosa en las zonas. Compara los candidatos con la foto y exige un margen mínimo. La deducción queda marcada y se comprueba contra el código leído directamente.")]
    public override bool FormatReading { get => base.FormatReading; set => base.FormatReading = value; }

    [Category("Lectura por formato"), DisplayName("Formatos")]
    [Description("Uno por linea: el texto fijo tal cual y lo que cambia como campo. {fecha} = AAAAMMDD de los ultimos 2 años; {#} a {#####} = numero de 1 a 5 cifras. Ej.: I{fecha}-{####}-{####};MAIN;EBR80757432;1;")]
    [Editor(typeof(MultilineStringEditor), typeof(UITypeEditor))]
    public override string Formats { get => base.Formats; set => base.Formats = value; }

    [Browsable(false)]
    public override List<string> Learned { get => base.Learned; set => base.Learned = value; }

    [Browsable(false)]
    public override List<ZoneProfile> Profiles { get => base.Profiles; set => base.Profiles = value; }
}

/// <summary>Preferencias del Inspector, comunes a todos los modelos.</summary>
public sealed class AppSettings
{
    // La distribución portátil conserva modelos, historial y preferencias junto al ejecutable.
    private static readonly bool Portable = File.Exists(Path.Combine(AppContext.BaseDirectory, "portable.ini"));
    private static readonly string Home = Portable ? AppContext.BaseDirectory : Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Ilsan DataMatrix");

    private static readonly string FilePath = Portable ? Path.Combine(Home, "inspector.json") : Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Ilsan.DataMatrix", "inspector.json");

    internal static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private int _ladderDelayMs = 90;

    [Category("Modelos"), DisplayName("Carpeta de modelos")]
    [Description("Cada modelo es una subcarpeta con su configuracion (modelo.json) y sus zonas (zonas.receta).")]
    [Editor(typeof(FolderNameEditor), typeof(UITypeEditor))]
    public string ModelsFolder { get; set; } = Path.Combine(Home, "Modelos");

    [Category("Registro"), DisplayName("Guardar registro de lecturas")]
    [Description("CSV diario con cada inspección, veredicto, códigos, origen de la lectura, diagnósticos y ruta. Se abre con Excel.")]
    public bool LogEnabled { get; set; } = true;

    [Category("Registro"), DisplayName("Carpeta de registros")]
    [Editor(typeof(FolderNameEditor), typeof(UITypeEditor))]
    public string LogFolder { get; set; } = Path.Combine(Home, "Registros");

    [Category("Registro"), DisplayName("Guardar fotos que no son OK")]
    [Description("Copia las fotos NG, PARCIAL, PENDIENTE y RECHAZADO en una subcarpeta por día, con el resultado delante del nombre. Sirven para revisión o aprendizaje.")]
    public bool SaveFailed { get; set; } = true;

    [Category("Registro"), DisplayName("Carpeta de fotos no OK")]
    [Editor(typeof(FolderNameEditor), typeof(UITypeEditor))]
    public string FailedFolder { get; set; } = Path.Combine(Home, "No OK");

    [Category("Escalera"), DisplayName("Mostrar escalera al inspeccionar")]
    [Description("Enseña cada variante que prueba el lector. Apagada, inspeccionar una foto es mas rapido.")]
    public bool ShowLadder { get; set; } = true;

    [Category("Escalera"), DisplayName("Pausa entre pasos (ms)")]
    [Description("0 = lo mas rapido posible; 300 = para seguirla con la vista.")]
    public int LadderDelayMs { get => _ladderDelayMs; set => _ladderDelayMs = Math.Clamp(value, 0, 2000); }

    [Category("Inicio"), DisplayName("Abrir la ultima carpeta al arrancar")]
    public bool ReopenLastFolder { get; set; } = true;

    [Browsable(false)] public string? LastFolder { get; set; }
    [Browsable(false)] public string? LastModel { get; set; }

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new()
                : new();
        }
        catch (Exception)
        {
            // Preferencias corruptas: arrancar con las de fabrica, no dejar de abrir.
            return new();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
    }

    /// <summary>Copia para editar en un dialogo que se puede cancelar.</summary>
    public static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Json), Json)!;
}

/// <summary>Modelos en disco: una carpeta por modelo, con modelo.json y zonas.receta.</summary>
public static class ModelStore
{
    private const string ConfigFile = "modelo.json";
    private const string ZonesFile = "zonas.receta";
    private const string HistoryFile = "historial.json";
    private static readonly object HistoryGate = new();

    public static List<string> Names(string root) =>
        Directory.Exists(root)
            ? Directory.GetDirectories(root)
                .Where(d => File.Exists(Path.Combine(d, ConfigFile)))
                .Select(d => Path.GetFileName(d))
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList()
            : new();

    /// <summary>Nombre de carpeta valido y sin trucos de ruta (Delete borra esa carpeta).</summary>
    public static bool IsValidName(string name) =>
        name.Trim().Length > 0
        && name == name.Trim()
        && name.Trim('.').Length > 0
        && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    public static (ModelConfig Config, Fiducial? Zones) Load(string root, string name)
    {
        string dir = Path.Combine(root, name);
        var config = JsonSerializer.Deserialize<ModelConfig>(File.ReadAllText(Path.Combine(dir, ConfigFile)), AppSettings.Json) ?? new();
        string zones = Path.Combine(dir, ZonesFile);
        return (config, File.Exists(zones) ? Fiducial.Load(zones) : null);
    }

    public static void Save(string root, string name, ModelConfig config, Fiducial? zones)
    {
        if (!IsValidName(name))
            throw new ArgumentException($"Nombre de modelo no valido: '{name}'", nameof(name));
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ConfigFile), JsonSerializer.Serialize(config, AppSettings.Json));
        string file = Path.Combine(dir, ZonesFile);
        if (zones is not null)
            zones.Save(file);
        else
            File.Delete(file);
    }

    /// <summary>Cuantas veces leyo cada variante con este modelo (inspecciones y Aprender).</summary>
    public static Dictionary<string, int> History(string root, string name)
    {
        string file = Path.Combine(root, name, HistoryFile);
        try
        {
            return File.Exists(file)
                ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(file)) ?? new()
                : new();
        }
        catch (Exception)
        {
            return new();   // historial roto: se empieza de cero, no se deja de leer
        }
    }

    /// <summary>Suma lecturas al historial del modelo. Solo si el modelo esta guardado.</summary>
    public static void AddHistory(string root, string name, IEnumerable<string> keys)
    {
        string dir = Path.Combine(root, name);
        lock (HistoryGate)   // la carpeta se escanea en otro hilo
        {
            if (!IsValidName(name) || !File.Exists(Path.Combine(dir, ConfigFile)))
                return;
            var counts = History(root, name);
            foreach (string key in keys)
                counts[key] = counts.GetValueOrDefault(key) + 1;
            File.WriteAllText(Path.Combine(dir, HistoryFile), JsonSerializer.Serialize(counts, AppSettings.Json));
        }
    }

    public static void Delete(string root, string name)
    {
        string dir = Path.Combine(root, name);
        // Solo se borra lo que de verdad es un modelo: nunca una carpeta cualquiera.
        if (!IsValidName(name) || !File.Exists(Path.Combine(dir, ConfigFile)))
            throw new InvalidOperationException($"'{name}' no es un modelo.");
        Directory.Delete(dir, recursive: true);
    }
}

/// <summary>Registro de lecturas: un CSV por dia, separado por ';' (Excel en español).</summary>
public static class ReadLog
{
    // Conserva las posiciones del registro anterior, incluidas las notas en la columna 13.
    private const string Header = "fecha;modo;modelo;archivo;resultado;leidos;esperados;codigos;formatos;variante;ms;ruta;notas"
        + ";parte_esperada;motivo;zonas;simbologias;origen;metodos;margenes;diagnosticos";
    private static readonly object Gate = new();

    public static string FileFor(string folder)
    {
        string stem = Path.Combine(folder, $"lecturas_{DateTime.Now:yyyyMMdd}");
        return File.Exists(stem + "_v2.csv") ? stem + "_v2.csv" : stem + ".csv";
    }

    /// <returns>Ruta del CSV donde quedo.</returns>
    public static string Append(string folder, string? model, string path, IReadOnlyList<CodeResult> results,
        int expected, string stage, long ms, string mode) =>
        Append(folder, model, path, Inspection.Evaluate(results, stage, ms, "", expected, null, []), mode);

    internal static string Append(string folder, string? model, string path, Inspection run, string mode)
    {
        var results = run.Results;
        var fields = new[]
        {
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), mode, model ?? "", Path.GetFileName(path),
            run.Verdict, results.Count.ToString(), run.Expected.ToString(),
            string.Join(" | ", results.Select(r => r.Text)),
            string.Join(" | ", results.Select(r => r.PatternName ?? r.Format)),
            run.Stage, run.Ms.ToString(), path,
            string.Join(" | ", results.Select(r => r.Grade)),
            run.ExpectedPart ?? "", run.Decision.Reason,
            string.Join(" | ", results.Select(r => Inspection.ZoneLabel(r.Zone))),
            string.Join(" | ", results.Select(r => r.Format)),
            string.Join(" | ", results.Select(Inspection.Source)),
            string.Join(" | ", results.Select(r => r.Stage)),
            string.Join(" | ", results.Select(r => r.Margin?.ToString("0.00") ?? "")),
            string.Join(" | ", run.Diagnostics.Select(Inspection.Describe)),
        };
        // Todo entre comillas: la TRAZA lleva ';' dentro y partiria la fila.
        string line = string.Join(";", fields.Select(f => "\"" + f.Replace("\"", "\"\"") + "\""));

        lock (Gate)   // la carpeta se escanea en otro hilo
        {
            Directory.CreateDirectory(folder);
            string file = FileFor(folder);
            // Si ya hay un registro de antes de la actualización, no se reescribe ni se
            // mezclan filas con esquemas distintos en un mismo archivo.
            if (!file.EndsWith("_v2.csv", StringComparison.Ordinal) && File.Exists(file)
                && File.ReadLines(file).FirstOrDefault() is { } previous && previous != Header)
                file = file[..^4] + "_v2.csv";
            bool isNew = !File.Exists(file) || new FileInfo(file).Length == 0;
            // BOM: sin el, Excel rompe acentos y los nombres en coreano.
            using var writer = new StreamWriter(file, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            if (isNew)
                writer.WriteLine(Header);
            writer.WriteLine(line);
            return file;
        }
    }

    /// <summary>Un dia de un modelo: cuantas fotos, como salieron y que notas sacaron sus codigos.</summary>
    /// <param name="Grades">Codigos con nota A, B, C, D y F, en ese orden.</param>
    public sealed record Rate(string Day, string Model, int Photos, int Ok, int Partial, int Ng, int Pending, int Rejected, int[] Grades);

    public const string GradeLetters = "ABCDF";

    /// <summary>Tasa de lectura por dia y modelo, de todos los CSV de la carpeta. El dia mas reciente primero.</summary>
    public static List<Rate> Rates(string folder)
    {
        // No conservar códigos ni diagnósticos de todo el historial en memoria.
        var rows = new List<(string Day, string Model, string Verdict, string Grades)>();
        lock (Gate)   // que no se lea una fila a medio escribir
        {
            foreach (string file in Directory.Exists(folder) ? Directory.GetFiles(folder, "lecturas_*.csv") : Array.Empty<string>())
            {
                // FileShare.ReadWrite: con el CSV abierto en Excel tambien se puede leer.
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var parser = new Microsoft.VisualBasic.FileIO.TextFieldParser(stream, Encoding.UTF8)
                {
                    Delimiters = new[] { ";" },
                    HasFieldsEnclosedInQuotes = true,
                };
                parser.ReadLine();   // cabecera
                while (!parser.EndOfData)
                    if (parser.ReadFields() is { Length: >= 5 } fields)
                        rows.Add((fields[0].Length >= 10 ? fields[0][..10] : fields[0], fields[2], fields[4],
                            fields.Length > 12 ? fields[12] : ""));
            }
        }
        return rows
            .GroupBy(f => (f.Day, f.Model))
            .OrderByDescending(g => g.Key.Day).ThenBy(g => g.Key.Model, StringComparer.OrdinalIgnoreCase)
            .Select(g => new Rate(g.Key.Day, g.Key.Model, g.Count(),
                g.Count(f => f.Verdict == "OK"), g.Count(f => f.Verdict == "PARCIAL"), g.Count(f => f.Verdict == "NG"),
                g.Count(f => f.Verdict == "PENDIENTE"), g.Count(f => f.Verdict == "RECHAZADO"),
                GradeLetters.Select(letter => g.Sum(f => f.Grades.Count(c => c == letter))).ToArray()))
            .ToList();
    }

    /// <summary>
    /// Copia una foto que no salio OK a <c>carpeta\AAAAMMDD\NG_foto.jpg</c>. Una foto que ya
    /// esta en esa carpeta (se esta revisando) no se vuelve a copiar.
    /// </summary>
    /// <returns>Donde quedo, o null si no se copio.</returns>
    public static string? KeepFailed(string folder, string path, string verdict)
    {
        string root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (Path.GetFullPath(path).StartsWith(root, StringComparison.OrdinalIgnoreCase))
            return null;
        string day = Path.Combine(folder, DateTime.Now.ToString("yyyyMMdd"));
        Directory.CreateDirectory(day);
        string target = Path.Combine(day, $"{verdict}_{Path.GetFileName(path)}");
        File.Copy(path, target, overwrite: true);
        return target;
    }
}

/// <summary>
/// Auto-test de lo que no se ve en pantalla: modelos y registro en disco.
/// <c>Ilsan.DataMatrix.Inspector.exe --autotest</c>, exit 0 si pasa.
/// </summary>
internal static class InspectorChecks
{
    public static int Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "ilsan_inspector_check_" + Guid.NewGuid().ToString("N"));
        string report = Path.Combine(Path.GetTempPath(), "inspector_autotest.txt");
        try
        {
            // Modelo: ida y vuelta con configuracion y zonas.
            using var reference = new Mat(200, 300, MatType.CV_8UC3, Scalar.All(40));
            Cv2.Rectangle(reference, new Rect(20, 20, 40, 30), Scalar.White, -1);
            var map = new ModuleEvidence(10, new bool[100], new bool[100], new byte[100], 2, 1, .5, 2, .45, ScaleCheck.Confirmed, "CPU", 21952, false);
            map.Different[17] = true;
            var hit = new CodeResult("I20260420-006-00177;MAIN;EBR80757432;1;", "DataMatrix", "TRAZA",
                [new(20, 20), new(40, 20), new(40, 40), new(20, 40)], "formato", 0)
            { Evidence = map, IsInferred = true, Margin = 2.3 };
            using (var viewer = new ModuleExplorer([hit], reference))
            using (var shot = new Bitmap(viewer.Width, viewer.Height))
            {
                viewer.CreateControl();
                viewer.DrawToBitmap(shot, viewer.ClientRectangle);
                Check(shot.GetPixel(30, 300).A != 0, "visor de módulos vacío");
            }
            var stats = new FilterStats("gris otsu", 3.14159, "Cubic", -2.0, 4, 3, 1.25);
            var profile = new ZoneProfile(1, "SERIAL", "DataMatrix", 4, 24.5, 2.2, 105.2, 92.1, true, [stats]);
            using (var zones = new Fiducial(reference, new Rect(15, 15, 50, 40), new[] { new Rect(100, 100, 50, 50) }))
                ModelStore.Save(root, "EBR prueba", new ModelConfig
                {
                    Effort = Effort.Thorough,
                    MaxCodes = 3,
                    OnlyZones = true,
                    Learned = { "gris", "localizado · gris x otsu" },
                    ExpectedPart = " ebr80757432 ",
                    ReconstructGrid = false,
                    Profiles = { profile },
                    UseGpu = false,
                    ValidateScales = false,
                    AdaptiveSearch = false,
                    EstimateBlur = false,
                    FormatReading = true,
                    Formats = "I{fecha}-{####}-{####};MAIN;EBR80757432;1;\r\n\r\n  I{fecha}-0{##}-{#####};MAIN;EBR80757432;1;  ",
                }, zones);
            var (config, loaded) = ModelStore.Load(root, "EBR prueba");
            using (loaded)
            {
                Check(config.Effort == Effort.Thorough && config.MaxCodes == 3 && config.OnlyZones && loaded?.SearchAreas.Count == 1
                  && config.Learned.SequenceEqual(new[] { "gris", "localizado · gris x otsu" })
                  && config.ActiveFormats().SequenceEqual(new[] { "I{fecha}-{####}-{####};MAIN;EBR80757432;1;", "I{fecha}-0{##}-{#####};MAIN;EBR80757432;1;" }),
                    "el modelo no vuelve igual");
                Check(config.ExpectedPart == "EBR80757432" && !config.ReconstructGrid
                    && config.Profiles.Single().Combinations.Single() == stats && config.Profiles[0].Combinations[0].SuccessRate == 0.75,
                    "persistencia de perfiles y parte del modelo");
                var options = MainForm.ReaderFor(config, "EBR prueba", "foto.jpg", reference, loaded, out _);
                Check(options.FormatOptions is { UseGpu: false, ValidateScales: false, Adaptive: false, EstimateBlur: false }, "opciones de formato");
                Check(options.Anchor is { X: 15, Y: 15 } && options.Profiles[0].OffsetX == 105.2
                    && options.Rois.Count == 1 && !options.ReconstructGrid && options.ExpectedPart is null,
                    "opciones aprendidas y posición del ancla");
                var clone = AppSettings.Clone(config);
                clone.Learned.Add("zona 1 · formato");
                clone.ResetGeometry();
                Check(clone.Profiles.Count == 0 && clone.Learned.SequenceEqual(config.Learned) && config.Profiles.Count == 1,
                    "cambiar las zonas debe invalidar solo el aprendizaje relativo a ellas");
            }
            var legacy = JsonSerializer.Deserialize<ModelConfig>("{\"MaxCodes\":2}", AppSettings.Json)!;
            Check(legacy.Profiles.Count == 0 && legacy.ReconstructGrid && legacy.BoardPart("libre", "foto.jpg") is null
                && legacy.BoardPart("QR BORROSO", "EBR80757432_a.jpg") == "EBR80757432"
                && legacy.BoardPart(null, "RECHAZADO_EBR80757432_a.jpg") == "EBR80757432"
                && legacy.BoardPart("Línea EBR42005101", "EBR80757432_a.jpg") == "EBR42005101",
                "compatibilidad de modelos, prioridad del nombre y parte por archivo");
            legacy.ExpectedPart = "ABC123456";
            Check(legacy.BoardPart("EBR42005101", "EBR80757432_a.jpg") == "ABC123456", "prioridad de parte explícita");
            legacy.ValidateBoard = false;
            Check(legacy.BoardPart("EBR42005101", "EBR80757432_a.jpg") is null, "desactivar validación de placa");

            // Formatos: apagada no pasa ninguno; uno mal escrito se detecta.
            Check(new ModelConfig { Formats = "I{fecha}" }.ActiveFormats().Length == 0, "lectura por formato apagada paso formatos");
            Check(config.FormatError() is null && new ModelConfig { FormatReading = true, Formats = "SIN CAMPOS" }.FormatError() is not null,
                "validacion de formatos");
            Check(ModelStore.Names(root).SequenceEqual(new[] { "EBR prueba" }), "lista de modelos");

            // Historial: suma por variante y solo en modelos guardados.
            ModelStore.AddHistory(root, "EBR prueba", new[] { "gris", "zona 2 · formato" });
            ModelStore.AddHistory(root, "EBR prueba", new[] { "gris" });
            ModelStore.AddHistory(root, "no guardado", new[] { "gris" });
            var history = ModelStore.History(root, "EBR prueba");
            Check(history.Count == 2 && history["gris"] == 2 && history["zona 2 · formato"] == 1
                  && ModelStore.History(root, "no guardado").Count == 0 && !Directory.Exists(Path.Combine(root, "no guardado")),
                "historial de lecturas");

            // Sin zonas se borra el archivo de zonas viejo.
            ModelStore.Save(root, "EBR prueba", config, null);
            Check(ModelStore.Load(root, "EBR prueba").Zones is null, "guardar sin zonas dejo las viejas");

            Check(!ModelStore.IsValidName("..") && !ModelStore.IsValidName("a/b") && !ModelStore.IsValidName(" x")
                  && !ModelStore.IsValidName("") && ModelStore.IsValidName("EBR80757432"), "validacion de nombres");
            Directory.CreateDirectory(Path.Combine(root, "no-es-modelo"));
            Check(Throws(() => ModelStore.Delete(root, "no-es-modelo")), "borro una carpeta que no es modelo");
            ModelStore.Delete(root, "EBR prueba");
            Check(ModelStore.Names(root).Count == 0, "eliminar modelo");

            // Registro: la TRAZA lleva ';' y tiene que quedar en UNA columna.
            var traza = new CodeResult("I20260420-006-00177;MAIN;EBR80757432;1;", "DataMatrix", "TRAZA",
                Array.Empty<OpenCvSharp.Point>(), "gris", 10)
            { Grade = 'C' };
            string file = ReadLog.Append(root, "m", @"C:\x\foto.jpg", new[] { traza }, 2, "gris", 10, "foto");
            ReadLog.Append(root, "m", @"C:\x\otra.jpg", Array.Empty<CodeResult>(), 2, "sin detecciones", 5, "carpeta");
            var lines = File.ReadAllLines(file, Encoding.UTF8);
            Check(lines.Length == 3 && lines[0].StartsWith("fecha;"), "cabecera o filas del CSV");
            Check(lines[1].Contains("\"I20260420-006-00177;MAIN;EBR80757432;1;\"") && lines[1].Contains("\"PARCIAL\""), "fila con TRAZA");
            Check(lines[2].Contains("\"NG\""), "fila sin lectura");

            // Tasa por dia y modelo, con las notas; una fila vieja sin columna de notas no rompe nada.
            File.AppendAllText(file, "\"2020-01-02 08:00:00\";\"foto\";\"m\";\"v.jpg\";\"OK\";\"2\";\"2\";\"a | b\";\"\";\"gris\";\"9\";\"C:\\v.jpg\"\r\n", new UTF8Encoding(true));
            var rates = ReadLog.Rates(root);
            Check(rates.Count == 2 && rates[0].Photos == 2 && rates[0].Partial == 1 && rates[0].Ng == 1 && rates[0].Ok == 0
                  && rates[0].Grades.Sum() == 1 && rates[1].Day == "2020-01-02" && rates[1].Ok == 1 && rates[1].Grades.Sum() == 0,
                "tasa de lectura por dia");

            // Registro existente el mismo día de la actualización. Los nuevos estados y el
            // detalle se escriben en otro CSV sin alterar el antiguo. Las tasas combinan ambos.
            var oldDir = Directory.CreateDirectory(Path.Combine(root, "previo")).FullName;
            string oldFile = ReadLog.FileFor(oldDir);
            string oldText = "fecha;modo;modelo;archivo;resultado\r\n" + $"{DateTime.Today:yyyy-MM-dd};foto;m;antes.jpg;OK\r\n";
            File.WriteAllText(oldFile, oldText, Encoding.UTF8);
            var inferred = traza with { IsInferred = true, Margin = 2.5, Zone = 2, Grade = 'F', Stage = "zona 2 · formato" };
            var pending = Inspection.Evaluate([inferred], inferred.Stage, 10, "", 2, "EBR80757432",
                [new ReadDiagnostic(DiagnosticKind.Inferred, inferred.Text, inferred.Format, 2, "Por formato", inferred.Stage)]);
            var rejected = Inspection.Evaluate([], "sin detecciones", 15, "", 2, "EBR80757432",
                [new ReadDiagnostic(DiagnosticKind.Detected, null, "QRCode", 1, "Localizado", "gris"),
                 new ReadDiagnostic(DiagnosticKind.Decoded, "LOTE-1", "QRCode", 1, "Decodificado", "gris"),
                 new ReadDiagnostic(DiagnosticKind.Rejected, "LOTE-1", "QRCode", 1, "No coincide", "gris")]);
            string nextFile = ReadLog.Append(oldDir, "m", "traza.jpg", pending, "foto");
            ReadLog.Append(oldDir, "m", "ajena.jpg", rejected, "foto");
            var combined = ReadLog.Rates(oldDir).Single();
            string log = File.ReadAllText(nextFile);
            Check(oldFile != nextFile && File.ReadAllText(oldFile) == oldText && combined.Photos == 3
                && combined.Pending == 1 && combined.Rejected == 1 && combined.Ok == 1 && combined.Ng == 0
                && log.Contains("DEDUCIDO") && log.Contains("DETECTADO") && log.Contains("DECODIFICADO")
                && log.Contains("RECHAZADO") && log.Contains("No coincide") && log.Contains("QRCode"),
                "veredictos de placa, diagnósticos y continuidad del registro");

            // Fotos no OK: se copian por dia; una que ya esta ahi no se copia sobre si misma.
            string photo = Path.Combine(root, "foto.jpg");
            File.WriteAllText(photo, "x");
            string? kept = ReadLog.KeepFailed(Path.Combine(root, "No OK"), photo, "NG");
            Check(kept is not null && File.Exists(kept) && Path.GetFileName(kept) == "NG_foto.jpg"
                  && ReadLog.KeepFailed(Path.Combine(root, "No OK"), kept, "NG") is null, "copia de fotos no OK");

            File.WriteAllText(report, "Todo OK");
            return 0;
        }
        catch (Exception ex)
        {
            File.WriteAllText(report, ex.ToString());
            return 1;
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static bool Throws(Action action)
    {
        try { action(); return false; }
        catch (Exception) { return true; }
    }

    private static void Check(bool ok, string what)
    {
        if (!ok)
            throw new InvalidOperationException("FALLA: " + what);
    }
}
