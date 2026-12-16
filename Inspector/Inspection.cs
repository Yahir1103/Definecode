namespace Ilsan.DataMatrix.Inspector;

/// <summary>Resultado único para la pantalla, el registro y la copia de fotos para revisión.</summary>
internal sealed record Inspection(
    IReadOnlyList<CodeResult> Results, string Stage, long Ms, string Note, int Expected,
    string? ExpectedPart, BoardVerdict Decision, IReadOnlyList<ReadDiagnostic> Diagnostics)
{
    public string Verdict => Decision.Status;

    public static Inspection Evaluate(IReadOnlyList<CodeResult> results, string stage, long ms, string note,
        int expected, string? part, IReadOnlyList<ReadDiagnostic> diagnostics)
    {
        var decision = BoardValidator.Evaluate(results, expected, part, diagnostics);
        return new Inspection(results, stage, ms, note, expected, part, decision, diagnostics);
    }

    public static string ZoneLabel(int zone) => zone > 0 ? $"Zona {zone}" : "Imagen completa";

    public static string Source(CodeResult result) => result.IsInferred ? "DEDUCIDO" : "DECODIFICADO";

    public static string Describe(ReadDiagnostic diagnostic)
    {
        string kind = diagnostic.Kind switch
        {
            DiagnosticKind.Detected => "DETECTADO",
            DiagnosticKind.Decoded => "DECODIFICADO",
            DiagnosticKind.Rejected => "RECHAZADO",
            DiagnosticKind.Accepted => "ACEPTADO POR LECTOR",
            DiagnosticKind.Inferred => "DEDUCIDO",
            _ => diagnostic.Kind.ToString(),
        };
        return string.Join(" · ", new[] { kind, ZoneLabel(diagnostic.Zone), diagnostic.Format,
            diagnostic.Text, diagnostic.Reason, diagnostic.Stage }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }
}
