using System.Globalization;
using System.Text.RegularExpressions;

namespace Ilsan.DataMatrix;

public enum DiagnosticKind { Detected, Decoded, Rejected, Accepted, Inferred }

/// <summary>El texto crudo solo existe después de decodificar. Una deducción nunca se marca como decodificación.</summary>
public sealed record ReadDiagnostic(DiagnosticKind Kind, string? Text, string Format, int Zone, string Reason, string Stage);

public sealed record BoardVerdict(string Status, string Reason);
public sealed record InspectionReport(IReadOnlyList<CodeResult> Results, IReadOnlyList<ReadDiagnostic> Diagnostics,
    BoardVerdict Decision, string Stage, double ElapsedMs);

/// <summary>Validación local. El modelo identifica la parte y los dos tipos de contenido obligatorios.</summary>
public static class BoardValidator
{
    public static bool IsPart(string? part) => part != null && Regex.IsMatch(part, @"\A[A-Z]{2,4}[0-9]{6,10}\z");

    // Volver a contrastar el texto completo. Nunca confiar solo en el nombre del patrón
    // de una extensión, que también podría llamarse SERIAL o TRAZA.
    internal static string? Problem(CodeResult result, string part, IEnumerable<CodeResult> previous)
    {
        if (!IsPart(part))
            return "Número de parte del modelo inválido.";
        var hit = CodePatterns.Match(CodePatterns.Mes, result.Text);
        if (result.Trimmed || hit.Trimmed || hit.Pattern is null || hit.Pattern.Name != result.PatternName ||
            result.Text.Any(c => !char.IsAscii(c)))
            return "Se exige un SERIAL o una TRAZA completos, sin recortes.";

        if (result.PatternName == "SERIAL")
        {
            if (!result.Text.StartsWith(part, StringComparison.Ordinal))
                return $"El SERIAL no corresponde a {part}.";
        }
        else
        {
            var fields = result.Text.Split(';');
            if (fields[2] != part)
                return $"La parte de la TRAZA ({fields[2]}) difiere de {part}.";
            if (!DateOnly.TryParseExact(fields[0].AsSpan(1, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                return "Fecha de TRAZA inválida.";
        }

        if (previous.Any(p => p.PatternName == result.PatternName))
            return $"Ya existe un {result.PatternName} en esta placa.";
        return null;
    }

    /// <summary>
    /// Sin modelo se respeta el modo genérico por cantidad. Una deducción siempre
    /// requiere un margen suficiente y contraste con el otro identificador de la placa.
    /// </summary>
    public static BoardVerdict Evaluate(IReadOnlyList<CodeResult> results, int expected, string? expectedPart = null,
        IReadOnlyList<ReadDiagnostic>? diagnostics = null)
    {
        var decision = EvaluateResults(results, expected, expectedPart);
        if ((decision.Status == "NG" || (decision.Status == "PARCIAL" && !string.IsNullOrEmpty(expectedPart)))
            && diagnostics?.FirstOrDefault(d => d.Kind == DiagnosticKind.Rejected) is { } rejected)
            return new("RECHAZADO", rejected.Reason);
        return decision;
    }

    private static BoardVerdict EvaluateResults(IReadOnlyList<CodeResult> results, int expected, string? expectedPart)
    {
        bool inferred = results.Any(r => r.IsInferred);
        if (results.Count == 0)
            return new("NG", "Sin códigos aceptados.");
        if (inferred)
        {
            if (results.Any(r => r.IsInferred && (r.Margin is not double margin ||
                !double.IsFinite(margin) || margin < FormatDecoder.MinMargin || r.Trimmed)))
                return new("RECHAZADO", "La deducción no tiene margen suficiente o contiene un recorte.");
            if (results.Any(r => r.IsInferred && r.Evidence?.Validation == ScaleCheck.Conflict))
                return new("RECHAZADO", "Conflicto entre escalas.");
            if (results.Any(r => r.IsInferred && r.Evidence?.Validation == ScaleCheck.Unconfirmed))
                return new("PENDIENTE", "La segunda escala no confirmó la deducción.");
            if (results.Count < 2 || results.All(r => r.IsInferred))
                return new("PENDIENTE", "Falta un código leído directamente para contrastar la deducción.");
            if (string.IsNullOrEmpty(expectedPart))
            {
                var trace = results.FirstOrDefault(r => r.PatternName == "TRAZA");
                expectedPart = trace?.Text.Split(';').ElementAtOrDefault(2);
                if (!IsPart(expectedPart))
                    return new("PENDIENTE", "Falta una TRAZA que identifique la parte de la deducción.");
            }
        }
        if (!string.IsNullOrEmpty(expectedPart))
        {
            for (int i = 0; i < results.Count; i++)
                if (Problem(results[i], expectedPart, results.Take(i)) is { } error)
                    return new("RECHAZADO", error);
            if (results.Count < 2)
                return new("PARCIAL", results[0].PatternName == "SERIAL" ? "Falta la TRAZA." : "Falta el SERIAL.");
            if (expected > 2)
                return new("PARCIAL", "El modelo de placa cubre dos códigos.");
            return new("OK", inferred ? $"Par de {expectedPart} validado localmente con deducción por formato."
                : $"SERIAL y TRAZA corresponden a {expectedPart}.");
        }
        return results.Count >= expected ? new("OK", "") : new("PARCIAL", "Faltan códigos.");
    }
}
