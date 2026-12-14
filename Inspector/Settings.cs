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
public sealed class ModelConfig
{
    private int _maxCodes = 2;

    [Category("Lectura"), DisplayName("Esfuerzo")]
    [Description("Fast: lo recomendado en produccion. Balanced y Thorough prueban variantes mas caras, para fotos dificiles.")]
    public Effort Effort { get; set; } = Effort.Fast;

    [Category("Lectura"), DisplayName("Codigos a leer")]
    [Description("Cuantos codigos hay por placa (SERIAL + TRAZA = 2). Al juntarlos, el lector para. Si lee menos, el resultado es PARCIAL.")]
    public int MaxCodes { get => _maxCodes; set => _maxCodes = Math.Clamp(value, 1, 20); }

    [Category("Lectura"), DisplayName("Solo formatos conocidos")]
    [Description("Descarta lo que no sea SERIAL o TRAZA: etiquetas de caja, QR de proveedor.")]
    public bool OnlyKnownFormats { get; set; }

    [Category("Zonas"), DisplayName("Solo dentro de las zonas")]
    [Description("Sin ancla no se lee nada, y lo que caiga fuera de las zonas se ignora. Sirve para afinar el modelo; en produccion conviene apagarlo: si la zona no da nada, se busca en toda la foto.")]
    public bool OnlyZones { get; set; }

    [Category("Lectura por formato"), DisplayName("Activada")]
    [Description("Para la TRAZA demasiado borrosa para leerla (~1 px por modulo): prueba cada texto posible de los formatos de abajo y se queda con el que, impreso, se parece a la foto. Solo en las zonas que no dieron nada. Si ningun texto destaca claramente no inventa: queda sin leer. Cuesta ~0.5 s si la encuentra y ~2.5 s si no.")]
    public bool FormatReading { get; set; }

    [Category("Lectura por formato"), DisplayName("Formatos")]
    [Description("Uno por linea: el texto fijo tal cual y lo que cambia como campo. {fecha} = AAAAMMDD de los ultimos 2 años; {#} a {#####} = numero de 1 a 5 cifras. Ej.: I{fecha}-{####}-{####};MAIN;EBR80757432;1;")]
    [Editor(typeof(MultilineStringEditor), typeof(UITypeEditor))]
    public string Formats { get; set; } = "";

    /// <summary>Los formatos que usa el lector: ninguno si esta apagada.</summary>
    public string[] ActiveFormats() => FormatReading
        ? Formats.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        : Array.Empty<string>();

    /// <returns>El primer formato no valido y por que, o null si todos valen.</returns>
    public string? FormatError() => ActiveFormats()
        .Select(f => DataFormat.TryParse(f, out string error) ? null : $"{f}\n{error}")
        .FirstOrDefault(e => e is not null);

    /// <summary>Lo que aprendio "Aprender": se prueba primero. Se ve en la barra de estado; no se edita a mano.</summary>
    [Browsable(false)]
    public List<string> Learned { get; set; } = new();
}

/// <summary>Preferencias del Inspector, comunes a todos los modelos.</summary>
public sealed class AppSettings
{
    private static readonly string Home = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Ilsan DataMatrix");

    private static readonly string FilePath = Path.Combine(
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
    [Description("Un CSV por dia con cada foto inspeccionada: fecha, modelo, archivo, resultado (OK / PARCIAL / NG), codigos y ruta. Se abre con Excel.")]
    public bool LogEnabled { get; set; } = true;

    [Category("Registro"), DisplayName("Carpeta de registros")]
    [Editor(typeof(FolderNameEditor), typeof(UITypeEditor))]
    public string LogFolder { get; set; } = Path.Combine(Home, "Registros");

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
    private const string Header = "fecha;modo;modelo;archivo;resultado;leidos;esperados;codigos;formatos;variante;ms;ruta";
    private static readonly object Gate = new();

    public static string Verdict(int read, int expected) =>
        read == 0 ? "NG" : read >= expected ? "OK" : "PARCIAL";

    public static string FileFor(string folder) => Path.Combine(folder, $"lecturas_{DateTime.Now:yyyyMMdd}.csv");

    /// <returns>Ruta del CSV donde quedo.</returns>
    public static string Append(string folder, string? model, string path, IReadOnlyList<CodeResult> results,
        int expected, string stage, long ms, string mode)
    {
        var fields = new[]
        {
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), mode, model ?? "", Path.GetFileName(path),
            Verdict(results.Count, expected), results.Count.ToString(), expected.ToString(),
            string.Join(" | ", results.Select(r => r.Text)),
            string.Join(" | ", results.Select(r => r.PatternName ?? r.Format)),
            stage, ms.ToString(), path,
        };
        // Todo entre comillas: la TRAZA lleva ';' dentro y partiria la fila.
        string line = string.Join(";", fields.Select(f => "\"" + f.Replace("\"", "\"\"") + "\""));

        string file = FileFor(folder);
        lock (Gate)   // la carpeta se escanea en otro hilo
        {
            Directory.CreateDirectory(folder);
            bool isNew = !File.Exists(file);
            // BOM: sin el, Excel rompe acentos y los nombres en coreano.
            using var writer = new StreamWriter(file, append: true, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            if (isNew)
                writer.WriteLine(Header);
            writer.WriteLine(line);
        }
        return file;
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
            using (var zones = new Fiducial(reference, new Rect(15, 15, 50, 40), new[] { new Rect(100, 100, 50, 50) }))
                ModelStore.Save(root, "EBR prueba", new ModelConfig
                {
                    Effort = Effort.Thorough, MaxCodes = 3, OnlyZones = true, Learned = { "gris", "localizado · gris x otsu" },
                    FormatReading = true, Formats = "I{fecha}-{####}-{####};MAIN;EBR80757432;1;\r\n\r\n  I{fecha}-0{##}-{#####};MAIN;EBR80757432;1;  ",
                }, zones);
            var (config, loaded) = ModelStore.Load(root, "EBR prueba");
            using (loaded)
                Check(config.Effort == Effort.Thorough && config.MaxCodes == 3 && config.OnlyZones && loaded?.SearchAreas.Count == 1
                  && config.Learned.SequenceEqual(new[] { "gris", "localizado · gris x otsu" })
                  && config.ActiveFormats().SequenceEqual(new[] { "I{fecha}-{####}-{####};MAIN;EBR80757432;1;", "I{fecha}-0{##}-{#####};MAIN;EBR80757432;1;" }),
                    "el modelo no vuelve igual");

            // Formatos: apagada no pasa ninguno; uno mal escrito se detecta.
            Check(new ModelConfig { Formats = "I{fecha}" }.ActiveFormats().Length == 0, "lectura por formato apagada paso formatos");
            Check(config.FormatError() is null && new ModelConfig { FormatReading = true, Formats = "SIN CAMPOS" }.FormatError() is not null,
                "validacion de formatos");
            Check(ModelStore.Names(root).SequenceEqual(new[] { "EBR prueba" }), "lista de modelos");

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
                Array.Empty<OpenCvSharp.Point>(), "gris", 10);
            string file = ReadLog.Append(root, "m", @"C:\x\foto.jpg", new[] { traza }, 2, "gris", 10, "foto");
            ReadLog.Append(root, "m", @"C:\x\otra.jpg", Array.Empty<CodeResult>(), 2, "sin detecciones", 5, "carpeta");
            var lines = File.ReadAllLines(file, Encoding.UTF8);
            Check(lines.Length == 3 && lines[0].StartsWith("fecha;"), "cabecera o filas del CSV");
            Check(lines[1].Contains("\"I20260420-006-00177;MAIN;EBR80757432;1;\"") && lines[1].Contains("\"PARCIAL\""), "fila con TRAZA");
            Check(lines[2].Contains("\"NG\""), "fila sin lectura");
            Check(ReadLog.Verdict(0, 2) == "NG" && ReadLog.Verdict(1, 2) == "PARCIAL" && ReadLog.Verdict(2, 2) == "OK", "veredicto");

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
