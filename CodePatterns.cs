using System.Text.RegularExpressions;

namespace Ilsan.DataMatrix;

/// <summary>
/// Patron de contenido esperado. Sirve para tres cosas: descartar codigos ajenos
/// (etiqueta de caja, QR de proveedor), etiquetar el que si importa, y detectar
/// lecturas con basura alrededor.
///
/// La regex va SIN anclas (^ $) a proposito: asi se puede distinguir entre que
/// el texto entero case (lectura limpia) y que el patron aparezca dentro de algo
/// mas largo (lectura con basura pegada). Nunca modifica caracteres del payload.
/// </summary>
public sealed record CodePattern(string Name, Regex Regex)
{
    /// <summary>Crea un patron; devuelve null si la regex es invalida.</summary>
    public static CodePattern? Of(string name, string pattern)
    {
        try
        {
            return new CodePattern(name, new Regex(pattern, RegexOptions.Compiled));
        }
        catch (ArgumentException)
        {
            // Regex mala en configuracion: se ignora en vez de tirar la app.
            return null;
        }
    }
}

/// <summary>Resultado de contrastar un texto con un patron.</summary>
/// <param name="Pattern">Patron que caso, o null si ninguno.</param>
/// <param name="Payload">El trozo que caso. Igual al texto si la lectura fue limpia.</param>
/// <param name="Trimmed">true si hubo que recortar basura de alrededor.</param>
public readonly record struct PatternHit(CodePattern? Pattern, string Payload, bool Trimmed);

public static class CodePatterns
{
    // Formatos del MES. Puntos de partida — ajustar contra etiquetas reales.

    /// <summary>
    /// Serial: prefijo de letras + digitos, p.ej. EBR42005101922503310365.
    /// Exigir que la cola sea SOLO digitos no es cosmetico: valida contra 229
    /// seriales reales de tres productos distintos, y rechaza lecturas corruptas
    /// como "EBR29937092260618168763V35" que un [A-Za-z0-9]+ generico dejaba pasar.
    ///
    /// Los bordes (?&lt;!..) (?!..) impiden que ese mismo fantasma vuelva por
    /// AllowTrimmed: sin ellos casaba "EBR29937092260618168763" dentro de el, que
    /// tiene formato de serial valido. Letras o digitos pegados al serial no son
    /// basura que se pueda recortar: son una lectura corrupta.
    /// </summary>
    public static readonly CodePattern Serial =
        new("SERIAL", new Regex(@"(?<![A-Za-z0-9])[A-Z]{2,4}\d{16,24}(?![A-Za-z0-9])", RegexOptions.Compiled));

    /// <summary>
    /// Trazabilidad, p.ej. I20260420-006-00177;MAIN;EBR80757432;1;
    ///   I + fecha(8) - lote(3) - secuencia(5) ; seccion ; parte ; indice ;
    /// Validado contra 31 lecturas reales de dos productos: casan las 31.
    ///
    /// La version anterior era `(?:[^;]*;){3,}` — "tres o mas punto y coma" — y
    /// dejaba pasar cualquier basura con separadores, p.ej. una lectura corrupta
    /// como "ab120260416-003-00260;MAIN;EBR80757432;13+". Esta exige la estructura.
    /// </summary>
    public static readonly CodePattern Traza =
        new("TRAZA", new Regex(@"I\d{8}-\d{3,5}-\d{4,6};[A-Z]+;[A-Z]{2,4}\d{6,10};\d+;", RegexOptions.Compiled));

    /// <summary>
    /// Defaults del MES. TRAZA va primero por ser el mas especifico
    /// (SERIAL no casa con puntos y coma, pero el orden deja clara la intencion).
    /// </summary>
    public static IReadOnlyList<CodePattern> Mes { get; } = new[] { Traza, Serial };

    /// <summary>
    /// Contrasta el texto con los patrones. Distingue lectura limpia (el patron
    /// cubre todo el texto) de lectura con basura pegada (el patron aparece
    /// dentro de algo mas largo). NUNCA inventa caracteres: si el payload en si
    /// esta dañado, el patron no casa y no hay resultado.
    /// </summary>
    public static PatternHit Match(IReadOnlyList<CodePattern> patterns, string text)
    {
        for (int i = 0; i < patterns.Count; i++)
        {
            var m = patterns[i].Regex.Match(text);
            if (m.Success)
                return new PatternHit(patterns[i], m.Value, m.Length != text.Length);
        }
        return new PatternHit(null, text, false);
    }
}
