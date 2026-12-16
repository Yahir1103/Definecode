using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCvSharp;

namespace Ilsan.DataMatrix;

/// <summary>Opciones persistentes del modelo, compartidas por la biblioteca y el Inspector.</summary>
public class ModelSettings
{
    private int _maxCodes = 2;
    private string _part = "";

    public virtual Effort Effort { get; set; } = Effort.Fast;

    public virtual int MaxCodes { get => _maxCodes; set => _maxCodes = Math.Clamp(value, 1, 20); }

    public virtual bool OnlyKnownFormats { get; set; }

    public virtual bool ReconstructGrid { get; set; } = true;

    public virtual bool ValidateBoard { get; set; } = true;

    public virtual string ExpectedPart { get => _part; set => _part = (value ?? "").Trim().ToUpperInvariant(); }

    public string? BoardPart(string? modelName, string path)
    {
        if (!ValidateBoard || MaxCodes != 2)
            return null;
        if (ExpectedPart.Length != 0)
            return ExpectedPart;

        // Un nombre libre (por ejemplo "QR BORROSO") no identifica la placa.
        foreach (string token in (modelName ?? "").ToUpperInvariant().Split(' ', '-', '_', '(', ')'))
            if (token.StartsWith("EBR", StringComparison.Ordinal) && BoardValidator.IsPart(token))
                return token;

        // También reconocer las copias de revisión creadas por KeepFailed.
        string name = Path.GetFileNameWithoutExtension(path).ToUpperInvariant();
        foreach (string prefix in new[] { "NG_", "PARCIAL_", "RECHAZADO_", "PENDIENTE_" })
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                name = name[prefix.Length..];
                break;
            }
        return name.Split('_', '-', ' ')[0] == "EBR80757432" ? "EBR80757432" : null;
    }

    public virtual bool OnlyZones { get; set; }

    public virtual bool AdaptiveSearch { get; set; } = true;
    public virtual bool UseGpu { get; set; } = true;
    public virtual bool ValidateScales { get; set; } = true;
    public virtual bool EstimateBlur { get; set; } = true;

    public virtual bool FormatReading { get; set; }

    public virtual string Formats { get; set; } = "";

    /// <summary>Los formatos que usa el lector: ninguno si esta apagada.</summary>
    public string[] ActiveFormats() => FormatReading
        ? Formats.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        : Array.Empty<string>();

    /// <returns>El primer formato no valido y por que, o null si todos valen.</returns>
    public string? FormatError() => ActiveFormats()
        .Select(f => DataFormat.TryParse(f, out string error) ? null : $"{f}\n{error}")
        .FirstOrDefault(e => e is not null);

    /// <summary>Orden preferente de variantes seguido por el resto de la escalera.</summary>
    public virtual List<string> Learned { get; set; } = new();

    public virtual List<ZoneProfile> Profiles { get; set; } = new();

    public void ResetGeometry()
    {
        Profiles = new();
        Learned.RemoveAll(key => key.StartsWith("zona ", StringComparison.Ordinal));
    }

    public ReaderOptions OptionsFor(string? modelName, string path, Mat image,
        Fiducial? fiducial, out string note, IReadOnlyList<string>? learned = null)
    {
        Point? anchor = null;
        IReadOnlyList<Rect> areas = [];
        note = "";
        if (fiducial is not null)
        {
            areas = fiducial.Locate(image, out double score, out anchor);
            int visible = areas.Count(a => a.Width > 0 && a.Height > 0);
            if (areas.Count > 0)
                note = $"ancla {score:0.00} — {visible}/{areas.Count} zona(s) visibles";
            else
            {
                note = (anchor is null ? $"ANCLA NO ENCONTRADA (correlación {score:0.00})" : "ZONAS FUERA DE LA FOTO")
                    + (OnlyZones ? " — solo zonas activado" : " — se busca en toda la foto");
                if (OnlyZones)
                    areas = [default(Rect)]; // el lector omite áreas vacías sin ampliar a toda la foto
                anchor = null;
            }
        }
        string? part = BoardPart(modelName, path);
        return new ReaderOptions
        {
            Learned = learned ?? Learned.ToArray(),
            Profiles = Profiles.ToArray(),
            Anchor = anchor,
            ReconstructGrid = ReconstructGrid,
            Effort = Effort,
            MaxCodes = MaxCodes,
            ExpectedPart = part,
            RequirePatternMatch = OnlyKnownFormats || part is not null,
            Rois = areas,
            RoiFallback = !OnlyZones,
            FormatOptions = new() { Adaptive = AdaptiveSearch, UseGpu = UseGpu, ValidateScales = ValidateScales, EstimateBlur = EstimateBlur },
            Formats = FormatError() is null ? ActiveFormats() : Array.Empty<string>(),
        };
    }
}

/// <summary>Ejecuta un modelo local guardado por el Inspector, sin dependencia de Windows Forms.</summary>
public sealed partial class InspectionModel : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };
    private readonly Fiducial? _zones;
    private readonly string _name;
    private readonly ModelSettings _settings;

    private InspectionModel(string name, ModelSettings settings, Fiducial? zones)
    {
        _name = name;
        _settings = settings;
        _zones = zones;
    }

    public static InspectionModel Load(string folder)
    {
        var config = JsonSerializer.Deserialize<ModelSettings>(File.ReadAllText(Path.Combine(folder, "modelo.json")), Json)
            ?? throw new InvalidDataException("El archivo de modelo está vacío.");
        if (config.ValidateBoard && config.ExpectedPart.Length > 0 && !BoardValidator.IsPart(config.ExpectedPart))
            throw new InvalidDataException("Número de parte inválido en el modelo.");
        if (config.FormatError() is { } error)
            throw new InvalidDataException(error);
        string recipe = Path.Combine(folder, "zonas.receta");
        if (!File.Exists(recipe) && (config.OnlyZones || (config.ActiveFormats().Length > 0 && !config.Profiles.Any(p => p is { FormatRegion: true }))))
            throw new InvalidDataException("Este modelo requiere el archivo zonas.receta.");
        return new InspectionModel(new DirectoryInfo(folder).Name, config, File.Exists(recipe) ? Fiducial.Load(recipe) : null);
    }

    public InspectionReport Inspect(string path) => InspectBand(path) ?? Inspect(File.ReadAllBytes(path), path);

    public InspectionReport Inspect(ReadOnlySpan<byte> encoded, string fileName = "")
    {
        using var frame = Cv2.ImDecode(encoded.ToArray(), ImreadModes.Color);
        return Inspect(frame, fileName);
    }

    public InspectionReport Inspect(Mat frame, string fileName = "")
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Empty())
            throw new ArgumentException("La imagen está vacía o no se pudo abrir.", nameof(frame));
        using var reader = new DataMatrixReader(_settings.OptionsFor(_name, fileName, frame, _zones, out _));
        return reader.Inspect(frame);
    }

    public void Dispose() => _zones?.Dispose();
}
