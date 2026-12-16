using System.Drawing;
using DataMatrix.NetCore;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using Point = OpenCvSharp.Point;
using Size = OpenCvSharp.Size;

namespace Ilsan.DataMatrix;

/// <summary>
/// Punto de entrada doble:
///   sin argumentos -> auto-test (exit 0 si pasa, 1 si no);
///   con rutas      -> decodifica esas imagenes en modo Thorough e imprime lo que salga.
/// </summary>
public static class SelfCheck
{
    private const string Serial = "EBR42005101922503310365";
    private const string Traza = "I20250327-0055-0289;MAIN;EBR42005101;1;";

    public static int Main(string[] args)
    {
        return args.Length > 0 ? DecodeFiles(args) : RunChecks();
    }

    // ---------- herramienta: decodificar imagenes reales ----------

    private static int DecodeFiles(string[] args)
    {
        if (args[0] == "--degradacion")
            return DegradationChecks.Run(args[1..]);
        if (args[0] == "--locate")
            return DumpCandidates(args[1..]);

        // --crear-receta <img> origen area [area...] <salida.receta>
        // rectangulos como x,y,w,h — se admiten varias areas.
        if (args[0] == "--crear-receta")
        {
            using var reference = Cv2.ImDecode(File.ReadAllBytes(args[1]), ImreadModes.Color);
            var areas = args[3..^1].Select(ParseRect).ToList();
            using var made = new Fiducial(reference, ParseRect(args[2]), areas);
            made.Save(args[^1]);
            Console.WriteLine($"receta guardada en {args[^1]} ({areas.Count} area(s))");
            return 0;
        }

        // Las opciones se aceptan en cualquier orden, también para el modo de calibración.
        var paths = new List<string>();
        var formats = new List<string>();
        string? recipePath = null, part = null;
        int? limit = null;
        bool learn = false, verbose = false, grid = true;
        var effort = Effort.Thorough;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--receta" when i + 1 < args.Length: recipePath = args[++i]; break;
                case "--parte" when i + 1 < args.Length: part = args[++i].ToUpperInvariant(); break;
                case "--formato" when i + 1 < args.Length: formats.Add(args[++i]); break;
                case "--max" when i + 1 < args.Length && int.TryParse(args[i + 1], out int n) && n > 0: limit = n; i++; break;
                case "--fast": effort = Effort.Fast; break;
                case "--balanced": effort = Effort.Balanced; break;
                case "--thorough": effort = Effort.Thorough; break;
                case "--aprender": learn = true; break;
                case "--diagnostico": verbose = true; break;
                case "--sin-rejilla": grid = false; break;
                default:
                    if (args[i].StartsWith("--"))
                    {
                        Console.Error.WriteLine($"Opción inválida o incompleta «{args[i]}».");
                        return 2;
                    }
                    paths.Add(args[i]);
                    break;
            }
        }
        if (paths.Count == 0 || (part != null && (!BoardValidator.IsPart(part) || (limit ?? 2) != 2))
            || (formats.Count > 0 && recipePath == null))
        {
            Console.Error.WriteLine("Se requieren fotos. --parte necesita una parte válida y dos códigos. --formato requiere --receta.");
            return 2;
        }

        using var recipe = recipePath == null ? null : Fiducial.Load(recipePath);
        ReaderOptions Options(Mat image, IReadOnlyList<string> learned)
        {
            Point? anchor = null;
            var zones = recipe?.Locate(image, out _, out anchor);
            return new ReaderOptions
            {
                Effort = effort,
                MaxCodes = limit ?? (part == null ? 8 : 2),
                RequirePatternMatch = learn || part != null,
                ExpectedPart = part,
                Rois = zones ?? new List<Rect>(),
                Anchor = anchor,
                Learned = learned,
                Formats = formats,
                ReconstructGrid = grid,
            };
        }
        if (learn)
        {
            var report = Learning.Calibrate(paths, Options);
            Console.WriteLine($"{report.Photos} foto(s). Códigos {report.CodesBefore} antes, {report.CodesAfter} después. Pérdidas en {report.Lost}, sustituciones en {report.Changed}.");
            Console.WriteLine($"Promedio {report.MsBefore:0} ms -> {report.MsAfter:0} ms (cada foto con lo aprendido de las demás).");
            foreach (var (key, wins) in report.Wins)
                Console.WriteLine($"  {wins,3}  {key}");
            foreach (var p in report.Profiles)
            {
                Console.WriteLine($"Zona {p.Zone} · {p.Pattern} {p.Symbology}, {p.Samples} muestras, lado {p.SizePx:0.0} px, {p.AngleDeg:0.0}°, centro ({p.OffsetX:0.0}, {p.OffsetY:0.0}) relativo a {(p.RelativeToAnchor ? "ancla" : "zona")}");
                foreach (var c in p.Combinations)
                    Console.WriteLine($"  {c.Filter} ×{c.Scale} {c.Interpolation} {c.RotationDeg}° {c.Successes}/{c.Attempts} ({c.SuccessRate:P1}) {c.MeanMs:0.00} ms");
            }
            return report.Lost == 0 && report.Changed == 0 ? 0 : 1;
        }

        int failures = 0;
        foreach (string path in paths)
        {
            try
            {
                using var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
                if (image.Empty())
                    throw new IOException("No se pudo abrir la foto.");
                using var reader = new DataMatrixReader(Options(image, Array.Empty<string>()));
                var report = reader.Inspect(image);
                var results = report.Results;
                if (verbose)
                    foreach (var d in report.Diagnostics)
                        Console.WriteLine($"  {d.Kind} · zona {d.Zone} · {d.Format} · {d.Stage} · {d.Text} · {d.Reason}");
                if (verbose || part != null || results.Any(r => r.IsInferred))
                    Console.WriteLine($"{path} -> {report.Decision.Status} {report.Decision.Reason}");
                if (results.Count == 0)
                    Console.WriteLine($"{path} -> {(report.Diagnostics.Count == 0 ? "sin detecciones" : "sin códigos aceptados")} ({reader.LastMs:0} ms)");
                if (results.Count == 0 || ((part != null || results.Any(r => r.IsInferred)) && report.Decision.Status != "OK"))
                    failures++;
                foreach (var r in results)
                {
                    // Caja del codigo: sirve para dibujar recetas sin abrir la interfaz.
                    int x = r.Corners.Min(p => p.X), y = r.Corners.Min(p => p.Y);
                    int w = r.Corners.Max(p => p.X) - x, h = r.Corners.Max(p => p.Y) - y;
                    Console.WriteLine($"{path} -> {r.PatternName ?? "-",-6} | {r.Format,-10} | {r.Text} | @{x},{y},{w},{h} | {r.Stage} | nota {r.Grade} ({r.Contrast:P0}) | {r.ElapsedMs:0} ms");
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{path} -> ERROR: {ex.Message}");
                failures++;
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static Rect ParseRect(string text)
    {
        var n = text.Split(',').Select(int.Parse).ToArray();
        return new Rect(n[0], n[1], n[2], n[3]);
    }

    /// <summary>Diagnostico: que candidatos ve el localizador. Para ajustar en campo.</summary>
    private static int DumpCandidates(string[] paths)
    {
        foreach (string path in paths)
        {
            using var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Grayscale);
            var boxes = Locator.Candidates(image);
            Console.WriteLine($"{Path.GetFileName(path)} ({image.Width}x{image.Height}): {boxes.Count} candidatos");
            foreach (var box in boxes)
                Console.WriteLine($"    ({box.X},{box.Y}) {box.Width}x{box.Height}");
        }
        return 0;
    }

    // ---------- auto-test ----------

    private static int RunChecks()
    {
        int failed = 0;
        void Check(string name, Action body)
        {
            LastStage = "-";
            try
            {
                body();
                Console.WriteLine($"  OK   {name}  [{LastStage}]");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  FALLA {name}: {ex.Message}");
                failed++;
            }
        }

        Console.WriteLine("Auto-test Ilsan.DataMatrix");

        Check("1. simbolo limpio se lee y se etiqueta SERIAL", () =>
        {
            using var image = Encode(Serial);
            var r = ReadOne(image);
            Assert(r.Text == Serial, $"texto '{r.Text}'");
            Assert(r.PatternName == "SERIAL", $"patron '{r.PatternName}'");
        });

        Check("2. borroso (gauss sigma 2.0) sigue decodificando", () =>
        {
            using var clean = Encode(Serial);
            using var blurred = new Mat();
            Cv2.GaussianBlur(clean, blurred, new Size(0, 0), 2.0);
            Assert(ReadOne(blurred).Text == Serial, "no decodifico borroso");
        });

        Check("3. dañado (~15% del simbolo tapado) sigue decodificando", () =>
        {
            using var damaged = Encode(Serial);
            Damage(damaged, 0.15);
            Assert(ReadOne(damaged).Text == Serial, "no decodifico dañado");
        });

        // El caso duro. sigma 2.4 sobre modulo de 4 px + 10% tapado esta justo
        // debajo del acantilado (a 2.6 no lo saca nada: los modulos ya no existen).
        // Se exige ademas que NO lo resuelva el nivel 1, o el caso no probaria nada.
        Check("4. borroso fuerte + dañado: lo saca el nivel pesado, no el nivel 1", () =>
        {
            using var clean = Encode(Serial);
            Damage(clean, 0.10);
            using var hard = new Mat();
            Cv2.GaussianBlur(clean, hard, new Size(0, 0), 2.4);

            var r = ReadOne(hard);
            Assert(r.Text == Serial, $"texto '{r.Text}'");
            Assert(r.Stage != "gris", "lo resolvio el nivel 1: la degradacion ya no prueba la escalera");
        });

        Check("5. libdmtx no compite con ZXing (evita seriales fantasma)", () =>
        {
            // Con este desenfoque libdmtx devuelve una lectura corrupta que casa
            // con SERIAL. Un simbolo en cuadro tiene que dar exactamente un texto.
            using var clean = Encode(Serial);
            Damage(clean, 0.10);
            using var blurred = new Mat();
            Cv2.GaussianBlur(clean, blurred, new Size(0, 0), 1.5);

            using var reader = new DataMatrixReader(new ReaderOptions { Effort = Effort.Thorough, MaxCodes = 4 });
            var results = reader.Read(blurred);
            LastStage = reader.LastStage;
            Assert(results.Count == 1, $"{results.Count} textos para un solo simbolo: {string.Join(" | ", results.Select(x => x.Text))}");
            Assert(results[0].Text == Serial, $"texto '{results[0].Text}'");
        });

        // El nivel de rescate: simbolo diminuto perdido en un cuadro grande y con
        // ruido, que es como se ve un Data Matrix en una captura AOI reescalada.
        Check("6. simbolo de ~24 px en un cuadro de 1200x880 con ruido", () =>
        {
            // Se reduce hasta ~40 px, el mismo regimen que una captura AOI
            // reescalada a 1200 px: ~1.3 px por modulo, justo en el limite.
            using var symbol = Encode(Serial);
            using var tiny = new Mat();
            double shrink = 40.0 / Math.Max(symbol.Width, symbol.Height);
            Cv2.Resize(symbol, tiny, new Size(0, 0), shrink, shrink, InterpolationFlags.Area);

            using var frame = new Mat(880, 1200, symbol.Type(), new Scalar(90, 95, 90));
            Cv2.Randn(frame, new Scalar(90, 95, 90), new Scalar(25, 25, 25));   // fondo con textura
            var placed = new Rect(430, 300, tiny.Width, tiny.Height);
            using (var slot = new Mat(frame, placed))
                tiny.CopyTo(slot);

            // Lo que se prueba es el localizador: que la mota salga como candidato
            // entre todo el ruido. Sin esto, en una captura AOI el simbolo no existe
            // para el decodificador.
            using var gray = new Mat();
            Cv2.CvtColor(frame, gray, ColorConversionCodes.BGR2GRAY);
            var boxes = Locator.Candidates(gray);
            Assert(boxes.Any(b => b.Contains(placed)),
                $"el simbolo en {placed} no esta entre los {boxes.Count} candidatos");

            using var reader = new DataMatrixReader(new ReaderOptions { Effort = Effort.Thorough });
            var results = reader.Read(frame);
            LastStage = $"simbolo {tiny.Width}px -> {reader.LastStage}, {reader.LastMs:0} ms";
            Assert(results.Count > 0, "no se leyo el simbolo chico");
            Assert(results[0].Text == Serial, $"texto '{results[0].Text}'");
        });

        Check("7. codigo de trazabilidad se etiqueta TRAZA", () =>
        {
            using var image = Encode(Traza);
            var r = ReadOne(image);
            Assert(r.Text == Traza, $"texto '{r.Text}'");
            Assert(r.PatternName == "TRAZA", $"patron '{r.PatternName}'");
        });

        Check("8. el filtro de patron descarta contenido ajeno", () =>
        {
            using var image = Encode("hola mundo");
            var soloSerial = new[] { CodePatterns.Serial };

            // Sin filtro si se lee: prueba que el cero de abajo viene del patron,
            // no de que el simbolo no se pudiera decodificar.
            using var sinFiltro = new DataMatrixReader(new ReaderOptions
            {
                Patterns = soloSerial,
                RequirePatternMatch = false,
                Effort = Effort.Thorough,
            });
            var libre = sinFiltro.Read(image);
            Assert(libre.Count == 1 && libre[0].Text == "hola mundo", "el simbolo de control no se leyo");
            Assert(libre[0].PatternName is null, "no deberia casar ningun patron");

            using var conFiltro = new DataMatrixReader(new ReaderOptions
            {
                Patterns = soloSerial,
                RequirePatternMatch = true,
                Effort = Effort.Thorough,
            });
            Assert(conFiltro.Read(image).Count == 0, "el filtro dejo pasar un codigo ajeno");
        });

        // Trace alimenta al Inspector. Si se desincroniza del lector real, la
        // interfaz enseñaria una escalera que no es la que de verdad se ejecuta.
        Check("9. Trace coincide con Read (lo que ve el Inspector es real)", () =>
        {
            using var clean = Encode(Serial);
            using var blurred = new Mat();
            Cv2.GaussianBlur(clean, blurred, new Size(0, 0), 2.0);

            using var reader = new DataMatrixReader();
            var results = reader.Read(blurred);
            string winner = reader.LastStage;

            var steps = new List<(string Label, string? Text)>();
            using (var tracer = new DataMatrixReader())
            {
                foreach (var step in tracer.Trace(blurred))
                    steps.Add((step.Label, step.Text));
            }

            Assert(steps.Count > 0, "Trace no devolvio pasos");
            var hits = steps.Where(s => s.Text is not null).ToList();
            Assert(hits.Count > 0, $"Trace no marco ningun paso como leido ({steps.Count} pasos)");
            Assert(hits[0].Text == results[0].Text, $"Trace leyo '{hits[0].Text}' y Read '{results[0].Text}'");
            Assert(hits[0].Label == winner, $"Trace dice que gano '{hits[0].Label}' y Read dice '{winner}'");
            LastStage = $"{steps.Count} pasos, gana {hits[0].Label}";
        });

        // La receta del Inspector: el area de busqueda tiene que seguir a la placa
        // cuando llega corrida en la cinta. Si no, no sirve de nada acotar.
        Check("10. dos areas separadas siguen al origen cuando la placa se mueve", () =>
        {
            using var symbol = Encode(Serial);
            using var other = Encode(Traza);
            using var reference = new Mat(700, 900, symbol.Type(), new Scalar(70, 75, 70));
            Cv2.Randn(reference, new Scalar(70, 75, 70), new Scalar(18, 18, 18));

            // Ancla: algo distintivo, como un conector o una serigrafia.
            Cv2.Rectangle(reference, new Rect(90, 90, 90, 60), Scalar.White, -1);
            Cv2.Line(reference, new Point(90, 90), new Point(180, 150), Scalar.Black, 5);
            Cv2.Line(reference, new Point(180, 90), new Point(90, 150), Scalar.Black, 5);
            var marker = new Rect(85, 85, 100, 70);

            // Dos codigos en sitios distintos, como en una placa real.
            var placed = new Rect(520, 380, symbol.Width, symbol.Height);
            using (var slot = new Mat(reference, placed))
                symbol.CopyTo(slot);
            var second = new Rect(150, 400, other.Width, other.Height);
            using (var slot = new Mat(reference, second))
                other.CopyTo(slot);

            var searchArea = new Rect(placed.X - 25, placed.Y - 25, placed.Width + 50, placed.Height + 50);
            var searchArea2 = new Rect(second.X - 25, second.Y - 25, second.Width + 50, second.Height + 50);

            using var fiducial = new Fiducial(reference, marker, new[] { searchArea, searchArea2 });

            // La misma placa, corrida 60 px a la derecha y 40 hacia arriba.
            const int dx = 60, dy = -40;
            using var shifted = new Mat();
            using var move = Mat.FromArray(new double[,] { { 1, 0, dx }, { 0, 1, dy } });
            Cv2.WarpAffine(reference, shifted, move, reference.Size(), InterpolationFlags.Linear,
                BorderTypes.Constant, new Scalar(70, 75, 70));

            var rois = fiducial.Locate(shifted, out double score);
            Assert(rois.Count == 2, $"esperaba 2 zonas y dio {rois.Count} (correlacion {score:0.00})");
            Assert(Math.Abs(rois[0].X - (searchArea.X + dx)) <= 2 && Math.Abs(rois[0].Y - (searchArea.Y + dy)) <= 2,
                $"la zona 1 no siguio: esperaba ({searchArea.X + dx},{searchArea.Y + dy}) y dio ({rois[0].X},{rois[0].Y})");
            Assert(Math.Abs(rois[1].X - (searchArea2.X + dx)) <= 2 && Math.Abs(rois[1].Y - (searchArea2.Y + dy)) <= 2,
                $"la zona 2 no siguio: esperaba ({searchArea2.X + dx},{searchArea2.Y + dy}) y dio ({rois[1].X},{rois[1].Y})");

            // Y con esas zonas se leen LOS DOS codigos, cada uno en la suya.
            using var reader = new DataMatrixReader(new ReaderOptions { Rois = rois, MaxCodes = 2 });
            var texts = reader.Read(shifted).Select(r => r.Text).ToList();
            Assert(texts.Contains(Serial) && texts.Contains(Traza),
                $"con las zonas de la receta no salieron los dos codigos: {string.Join(" | ", texts)}");

            // El Inspector tiene que poder ver las DOS zonas, no solo la primera:
            // si la segunda no da nada, hay que poder mirar por que.
            using (var tracer = new DataMatrixReader(new ReaderOptions { Rois = rois, MaxCodes = 2 }))
            {
                var labels = tracer.Trace(shifted).Select(s => s.Label).ToList();
                Assert(labels.Any(l => l.StartsWith("zona 1")), "la traza no cubre la zona 1");
                Assert(labels.Any(l => l.StartsWith("zona 2")), "la traza no cubre la zona 2");
            }

            // La receta se guarda y se recupera igual.
            string file = Path.Combine(Path.GetTempPath(), "ilsan_test.receta");
            fiducial.Save(file);
            using (var reloaded = Fiducial.Load(file))
            {
                var again = reloaded.Locate(shifted, out _);
                Assert(again.Count == 2 && again[0].X == rois[0].X && again[1].X == rois[1].X,
                    "la receta guardada no da el mismo resultado");
            }
            File.Delete(file);

            // Anadir una zona a un modelo guardado conserva el ancla original.
            using (var more = fiducial.WithAreas(fiducial.SearchAreas.Append(new Rect(10, 10, 40, 40))))
            {
                var three = more.Locate(shifted, out _);
                Assert(three.Count == 3 && three[0] == rois[0] && three[2].X == 10 + dx,
                    $"WithAreas no conserva el ancla: {three.Count} zonas");
            }

            LastStage = $"ancla {score:0.00}, 2 zonas siguen a ({rois[0].X},{rois[0].Y}) y ({rois[1].X},{rois[1].Y})";
        });

        // MaxCodes tiene que parar de verdad, tambien en Thorough. Si no, el lector
        // sigue trabajando (y leyendo cosas de mas) despues de tener lo que buscaba.
        Check("11. MaxCodes para al juntar los codigos esperados", () =>
        {
            using var a = Encode(Serial);
            using var b = Encode(Traza);
            using var frame = new Mat(400, 900, a.Type(), new Scalar(255, 255, 255));
            using (var slot = new Mat(frame, new Rect(60, 60, a.Width, a.Height)))
                a.CopyTo(slot);
            using (var slot = new Mat(frame, new Rect(480, 60, b.Width, b.Height)))
                b.CopyTo(slot);

            foreach (var effort in new[] { Effort.Fast, Effort.Balanced, Effort.Thorough })
            {
                using var two = new DataMatrixReader(new ReaderOptions { MaxCodes = 2, Effort = effort });
                Assert(two.Read(frame).Count == 2, $"con MaxCodes=2 en {effort} no salieron los dos");

                using var one = new DataMatrixReader(new ReaderOptions { MaxCodes = 1, Effort = effort });
                int n = one.Read(frame).Count;
                Assert(n == 1, $"con MaxCodes=1 en {effort} devolvio {n}: no paro al tener lo que buscaba");
            }
            LastStage = "corta en Fast, Balanced y Thorough";
        });

        // Con zonas explicitas, cada zona para al dar UN codigo: si no, tras leer
        // en la zona 1 seguia rascando esa misma zona buscando el segundo.
        Check("12. con zonas, cada zona para al primer codigo", () =>
        {
            using var a = Encode(Serial);
            using var b = Encode(Traza);
            using var frame = new Mat(400, 900, a.Type(), new Scalar(255, 255, 255));
            using (var slot = new Mat(frame, new Rect(60, 60, a.Width, a.Height)))
                a.CopyTo(slot);
            using (var slot = new Mat(frame, new Rect(480, 60, b.Width, b.Height)))
                b.CopyTo(slot);

            // Una zona ancha que cubre LOS DOS codigos, y otra sobre el segundo.
            var ancha = new Rect(40, 40, 820, 300);
            var soloB = new Rect(460, 40, 400, 300);

            using var zonas = new DataMatrixReader(new ReaderOptions { Rois = new[] { ancha, soloB }, MaxCodes = 2 });
            var conZonas = zonas.Read(frame).Select(r => r.Text).ToList();
            Assert(conZonas.Count == 2, $"esperaba 2 codigos y dio {conZonas.Count}");
            // La zona 1 abarca ambos pero solo aporta uno; el otro sale de la zona 2.
            Assert(conZonas.Contains(Serial) && conZonas.Contains(Traza),
                $"faltan codigos: {string.Join(" | ", conZonas)}");

            // Sin zonas el tope global sigue mandando y ambos salen de una pasada.
            using var libre = new DataMatrixReader(new ReaderOptions { MaxCodes = 2 });
            Assert(libre.Read(frame).Count == 2, "sin zonas deberian salir los dos igual");
            LastStage = "zona 1 aporta uno, zona 2 el otro";
        });

        // El patron TRAZA tiene que rechazar una lectura corrupta con separadores.
        // El anterior ("3 o mas punto y coma") dejaba pasar cualquier cosa.
        Check("13. TRAZA rechaza lecturas corruptas y nunca inventa caracteres", () =>
        {
            var patrones = new[] { CodePatterns.Traza };
            string bueno = "I20260416-003-00260;MAIN;EBR80757432;1;";
            string corrupto = "ab120260416-003-00260;MAIN;EBR80757432;13+";
            string conBasura = "XY" + bueno + "ZW";   // payload intacto, basura pegada

            Assert(CodePatterns.Match(patrones, bueno).Pattern is not null, "el TRAZA bueno no caso");
            Assert(!CodePatterns.Match(patrones, bueno).Trimmed, "el TRAZA bueno salio marcado como recortado");
            Assert(CodePatterns.Match(patrones, corrupto).Pattern is null,
                "una lectura corrupta con separadores paso el filtro TRAZA");

            var hit = CodePatterns.Match(patrones, conBasura);
            Assert(hit.Pattern is not null && hit.Trimmed, "no detecto basura alrededor del payload");
            Assert(hit.Payload == bueno, $"el payload recortado no es el original: '{hit.Payload}'");

            // Y por defecto una lectura con basura NO se acepta sin pedirlo.
            using var estricto = new DataMatrixReader(new ReaderOptions { Patterns = patrones });
            using var permisivo = new DataMatrixReader(new ReaderOptions { Patterns = patrones, AllowTrimmed = true });
            using var image = Encode(conBasura);
            Assert(estricto.Read(image).Count == 0, "acepto una lectura sucia sin AllowTrimmed");
            var laxa = permisivo.Read(image);
            Assert(laxa.Count == 1 && laxa[0].Text == bueno && laxa[0].Trimmed,
                "con AllowTrimmed deberia recortar y marcarlo");
            // El fantasma SERIAL real no entra ni con AllowTrimmed: su prefijo tiene
            // formato valido, pero lo que lleva pegado es corrupcion, no basura.
            var serial = new[] { CodePatterns.Serial };
            string fantasma = "EBR29937092260618168763V35";
            Assert(CodePatterns.Match(serial, fantasma).Pattern is null,
                $"el fantasma SERIAL caso como '{CodePatterns.Match(serial, fantasma).Payload}'");
            var envuelto = CodePatterns.Match(serial, "#" + Serial + "\u001d");
            Assert(envuelto.Pattern is not null && envuelto.Trimmed && envuelto.Payload == Serial,
                "un SERIAL con basura no alfanumerica alrededor deberia recortarse");
            using var serialLaxo = new DataMatrixReader(new ReaderOptions { Patterns = serial, AllowTrimmed = true });
            using var fantasmaImg = Encode(fantasma);
            Assert(serialLaxo.Read(fantasmaImg).Count == 0, "con AllowTrimmed entro el fantasma SERIAL");
            LastStage = "corruptos rechazados (TRAZA y SERIAL), basura recortada y marcada";
        });

        // Trace alimenta al Inspector: si Read lee fuera de las zonas (RoiFallback),
        // Trace tiene que enseñarlo, no quedarse en "no leido".
        Check("14. Trace sigue a Read fuera de las zonas", () =>
        {
            using var symbol = Encode(Serial);
            using var frame = new Mat(500, 800, symbol.Type(), new Scalar(255, 255, 255));
            using (var slot = new Mat(frame, new Rect(500, 250, symbol.Width, symbol.Height)))
                symbol.CopyTo(slot);
            var options = new ReaderOptions { Rois = new[] { new Rect(10, 10, 200, 150) } };   // zona vacia

            using var reader = new DataMatrixReader(options);
            var results = reader.Read(frame);
            Assert(results.Count == 1 && results[0].Text == Serial, "Read no leyo fuera de la zona");
            Assert(reader.LastStage.EndsWith("(fuera de las zonas)"), $"Read dice '{reader.LastStage}'");

            using var tracer = new DataMatrixReader(options);
            var hit = tracer.Trace(frame).Select(s => (s.Label, s.Text)).FirstOrDefault(s => s.Text is not null);
            Assert(hit.Text == Serial, "Trace no marco ningun paso como leido");
            Assert(hit.Label.StartsWith("fuera de las zonas"), $"Trace lo atribuye a '{hit.Label}'");
            LastStage = $"gana {hit.Label}";
        });

        // Lo aprendido solo cambia el ORDEN: tiene que llegar antes al acierto y,
        // si esta mal aprendido, leer igual gracias al resto de la escalera.
        Check("15. lo aprendido acorta el camino y nunca hace perder la lectura", () =>
        {
            using var clean = Encode(Serial);
            Damage(clean, 0.10);
            using var hard = new Mat();
            Cv2.GaussianBlur(clean, hard, new Size(0, 0), 2.4);

            using var plain = new DataMatrixReader();
            var first = plain.Read(hard);
            Assert(first.Count == 1 && first[0].Stage != "gris", "el caso no ejercita la escalera");
            var learned = Learning.Rank(first);
            Assert(learned.SequenceEqual(new[] { Learning.KeyOf(first[0].Stage) }), $"aprendio {string.Join(", ", learned)}");

            int StepsToHit(ReaderOptions options)
            {
                using var tracer = new DataMatrixReader(options);
                int n = 0;
                foreach (var step in tracer.Trace(hard))
                {
                    n++;
                    if (step.Text is not null)
                    {
                        Assert(step.Text == Serial, $"Trace leyo '{step.Text}'");
                        return n;
                    }
                }
                throw new Exception("Trace no leyo nada");
            }

            int without = StepsToHit(new ReaderOptions());
            int with = StepsToHit(new ReaderOptions { Learned = learned });
            Assert(with < without, $"con lo aprendido {with} pasos, sin aprender {without}");

            using var smart = new DataMatrixReader(new ReaderOptions { Learned = learned });
            Assert(smart.Read(hard).Single().Text == Serial, "con lo aprendido no lee lo mismo");

            using var wrong = new DataMatrixReader(new ReaderOptions { Learned = new[] { "localizado · nada" } });
            Assert(wrong.Read(hard).Single().Text == Serial, "un aprendido equivocado hizo perder la lectura");
            LastStage = $"{without} -> {with} pasos hasta leer ({learned[0]})";
        });

        // Con ~1 px por modulo no hay filtro que valga: hay menos pixeles que modulos.
        // Sabiendo el formato si se puede deducir; con un formato equivocado, nada.
        Check("16. TRAZA ilegible (~0.9 px/modulo) se deduce por formato, no se inventa, y aprendido va primero", () =>
        {
            string text = $"I{DateTime.Today.AddDays(-3):yyyyMMdd}-0030-0716;MAIN;EBR80757432;1;";
            using var symbol = Encode(text);   // libdmtx, como lo haria otra impresora
            // Girado 4°, reducido a ~0.9 px/modulo y en JPG calidad 75: como las capturas AOI de enero.
            using var turned = new Mat();
            var center = new Point2f(symbol.Width / 2f, symbol.Height / 2f);
            Cv2.WarpAffine(symbol, turned, Cv2.GetRotationMatrix2D(center, 4, 1), symbol.Size(),
                InterpolationFlags.Linear, BorderTypes.Constant, Scalar.White);
            using var small = new Mat();
            Cv2.Resize(turned, small, new Size(0, 0), 0.225, 0.225, InterpolationFlags.Area);
            using var frame = new Mat(200, 260, small.Type(), new Scalar(60, 90, 60));
            var placed = new Rect(110, 70, small.Width, small.Height);
            using (var slot = new Mat(frame, placed))
                small.CopyTo(slot);
            Cv2.ImEncode(".jpg", frame, out byte[] jpg, new ImageEncodingParam(ImwriteFlags.JpegQuality, 75));
            using var photo = Cv2.ImDecode(jpg, ImreadModes.Color);
            Rect[] zone = { new(placed.X - 8, placed.Y - 8, placed.Width + 16, placed.Height + 16) };

            using var plain = new DataMatrixReader(new ReaderOptions { Effort = Effort.Thorough, Rois = zone, RoiFallback = false });
            Assert(plain.Read(photo).Count == 0, "se leyo sin formato: el caso no prueba nada");

            using var guessed = new DataMatrixReader(new ReaderOptions
            {
                Rois = zone,
                RoiFallback = false,
                Formats = new[] { "I{fecha}-{####}-{####};MAIN;EBR80757432;1;" },
            });
            var results = guessed.Read(photo);
            Assert(results.Count == 1 && results[0].Text == text, $"dedujo '{string.Join(" | ", results.Select(r => r.Text))}'");
            Assert(results[0].PatternName == "TRAZA" && results[0].Stage.StartsWith("zona 1 · formato") && results[0].Grade == 'F',
                $"{results[0].PatternName} / {results[0].Stage} / nota {results[0].Grade}");

            var evidence = results[0].Evidence!;
            Assert(evidence is { Validation: ScaleCheck.Confirmed, OtherMargin: >= FormatDecoder.MinMargin, PitchPx: > 0, BlurPx: > 0 }
                && evidence.Sensitivity.Length == evidence.Side * evidence.Side && evidence.Different.Any(d => d)
                && evidence.Dark.Length == evidence.Sensitivity.Length, "falta el mapa de módulos");
            var forcedCpu = FormatDecoder.DecodeWithOptions(photo, zone[0], [DataFormat.Parse("I{fecha}-{####}-{####};MAIN;EBR80757432;1;")],
                new FormatOptions { UseGpu = false }, out var conflict);
            Assert(conflict == null && forcedCpu?.Text == text && forcedCpu.Evidence?.Engine == "CPU"
                && Math.Abs(forcedCpu.Margin - results[0].Margin!.Value) < 0.000001, "discrepancia entre motores");
            // Aprendido "zona 1 · formato": es lo PRIMERO que se prueba, no lo ultimo tras toda la escalera.
            string key = Learning.Rank(results).Single();
            Assert(key == "zona 1 · formato", $"aprendio '{key}'");
            using var learned = new DataMatrixReader(new ReaderOptions
            {
                Rois = zone,
                RoiFallback = false,
                Formats = new[] { "I{fecha}-{####}-{####};MAIN;EBR80757432;1;" },
                Learned = new[] { key },
            });
            // Todos los pasos son la lectura por formato, explicada en imagenes, y solo el ultimo lee.
            var steps = learned.Trace(photo).Select(s => (s.Label, s.Text, s.Image.Width)).ToList();
            Assert(steps.All(s => s.Label.StartsWith("aprendido · zona 1 · formato") && s.Width > 0) && steps.Count == 7
                   && steps[^1].Text == text && steps.Count(s => s.Text is not null) == 1,
                $"con lo aprendido: {string.Join(" / ", steps.Take(8).Select(s => s.Label))} ({steps.Count} pasos)");
            Assert(learned.Read(photo).SingleOrDefault()?.Text == text, "Read con lo aprendido no lo saco");

            // El formato de abril (3 + 5 cifras) no encaja con este simbolo: no debe salir nada.
            using var wrong = new DataMatrixReader(new ReaderOptions
            {
                Rois = zone,
                RoiFallback = false,
                Formats = new[] { "I{fecha}-0{##}-{#####};MAIN;EBR80757432;1;" },
            });
            Assert(wrong.Read(photo).Count == 0, "con el formato equivocado invento un codigo");
            LastStage = $"{results[0].Stage}, {guessed.LastMs:0} ms";
        });

        // El orden lo pone el usuario en el Inspector: la escalera lo sigue tal cual.
        Check("17. lo aprendido se prueba en el orden de la lista, formato incluido", () =>
        {
            using var clean = Encode(Serial);
            string FirstStep(ReaderOptions options)
            {
                using var reader = new DataMatrixReader(options);
                return reader.Trace(clean).First().Label;
            }
            string a = FirstStep(new ReaderOptions { Learned = new[] { "contraste", "gris" } });
            string b = FirstStep(new ReaderOptions { Learned = new[] { "gris", "contraste" } });
            Assert(a == "aprendido · contraste" && b == "aprendido · gris", $"{a} / {b}");

            Rect[] zone = { new(0, 0, clean.Width, clean.Height) };
            string[] format = { "I{fecha}-{####}-{####};MAIN;EBR80757432;1;" };
            string after = FirstStep(new ReaderOptions { Rois = zone, Formats = format, Learned = new[] { "gris", "zona 1 · formato" } });
            string before = FirstStep(new ReaderOptions { Rois = zone, Formats = format, Learned = new[] { "zona 1 · formato", "gris" } });
            Assert(after == "aprendido · zona 1 · gris" && before.StartsWith("aprendido · zona 1 · formato"), $"{after} / {before}");
            LastStage = $"{a}, {b}";
        });

        // La nota mide el simbolo, no el camino: con lo aprendido lee "contraste" y sigue siendo A.
        Check("18. nota de calidad: limpio A aunque lo aprendido lea con otro filtro, poco contraste D", () =>
        {
            using var clean = Encode(Serial);
            using var plain = new DataMatrixReader();
            var a = plain.Read(clean).Single();
            using var learned = new DataMatrixReader(new ReaderOptions { Learned = new[] { "contraste" } });
            var b = learned.Read(clean).Single();
            Assert(a.Grade == 'A' && a.Contrast > 0.9 && b.Stage == "contraste" && b.Grade == 'A',
                $"limpio {a.Grade} ({a.Contrast:P0}), aprendido {b.Stage} -> {b.Grade}");

            using var faded = new Mat();
            clean.ConvertTo(faded, -1, 0.3, 110);   // gris 110..186: ~30 % de contraste
            var c = ReadOne(faded);
            Assert(c.Grade == 'D' && c.Contrast is > 0.2 and < 0.4, $"desvaido {c.Grade} ({c.Contrast:P0}) via {c.Stage}");
            LastStage = $"limpio A ({a.Contrast:P0}), desvaido {c.Grade} ({c.Contrast:P0})";
        });

        Check("19. rejilla de QR y Data Matrix en perspectiva", GridChecks.Run);
        Check("20. aprendizaje de geometría, interpolación, tiempos y aciertos", LearningChecks.Run);
        Check("21. QR legible, rechazo por contenido y diagnóstico independiente por foto", () =>
        {
            const string foreign = "LOTE-QR-2026-001";
            using var creator = new ZXingCpp.CreatorOptions(ZXingCpp.BarcodeFormat.QRCode);
            using var barcode = new ZXingCpp.Barcode(foreign, creator);
            using var options = new ZXingCpp.WriterOptions { Scale = 4, AddQuietZones = true };
            using var pixels = barcode.ToImage(options);
            using var qr = Mat.FromPixelData(pixels.Height, pixels.Width, MatType.CV_8UC1, pixels.ToArray());
            var config = new ReaderOptions { UseLibDmtx = false, Effort = Effort.Fast, RescueSmallSymbols = false };
            using var strict = new DataMatrixReader(config);
            var rejected = strict.Inspect(qr);
            Assert(rejected.Results.Count == 0 && rejected.Decision.Status == "RECHAZADO", "un QR ajeno consumió el cupo");
            foreach (var kind in new[] { DiagnosticKind.Detected, DiagnosticKind.Decoded, DiagnosticKind.Rejected })
                Assert(rejected.Diagnostics.Any(d => d.Kind == kind && d.Format == "QRCode"), $"sin diagnóstico {kind}");
            Assert(rejected.Diagnostics.Count(d => d.Text == foreign && d.Kind == DiagnosticKind.Rejected) == 1, "rechazo duplicado");
            using var blank = new Mat(80, 80, MatType.CV_8UC1, Scalar.White);
            var empty = strict.Inspect(blank);
            Assert(empty.Decision.Status == "NG" && empty.Diagnostics.Count == 0 && rejected.Diagnostics.Count >= 3, "diagnósticos mezclados");
            using var open = new DataMatrixReader(config with { RequirePatternMatch = false });
            var read = open.Inspect(qr);
            Assert(read.Decision.Status == "OK" && read.Results.Single().Text == foreign, "falló el QR genérico");
        });

        Check("22. validación de pareja, fecha y parte del modelo, sin conexión externa", () =>
        {
            const string part = "EBR42005101";
            var s = new CodeResult(Serial, "DataMatrix", "SERIAL", [], "gris", 1);
            var t = new CodeResult(Traza, "DataMatrix", "TRAZA", [], "gris", 1);
            var inferred = t with { IsInferred = true, Margin = 2.2 };
            string Status(params CodeResult[] results) => BoardValidator.Evaluate(results, 2, part).Status;
            Assert(Status(s, t) == "OK" && Status(t, s) == "OK", "pareja válida rechazada");
            Assert(Status(s) == "PARCIAL" && Status(s, s with { Text = Serial[..^1] + "7" }) == "RECHAZADO", "dos seriales dieron OK");
            Assert(Status(s, t with { Text = Traza.Replace(part, "EBR80757432") }) == "RECHAZADO", "la TRAZA era de otra parte");
            Assert(Status(s, t with { Text = Traza.Replace("20250327", "20250230") }) == "RECHAZADO", "fecha inválida aceptada");
            Assert(Status(s with { Trimmed = true }, t) == "RECHAZADO", "recorte silencioso");
            Assert(BoardValidator.Evaluate([s, t], 2, "EBR80757432").Status == "RECHAZADO", "modelo equivocado");
            Assert(Status(inferred) == "PENDIENTE" && Status(s, inferred) == "OK", "validación local de deducción");
            Assert(Status(s, inferred with { Margin = 1.01 }) == "RECHAZADO", "margen insuficiente aceptado");
        });

        Check("23. zona parcial se recupera sin mezclar otra placa ni saltarse el modo estricto", () =>
        {
            using var a = Encode(Serial);
            using var b = Encode(Traza);
            using var wrong = Encode("EBR80757432922604230935");
            using var frame = new Mat(300, 840, a.Type(), Scalar.White);
            void Place(Mat code, int x)
            {
                using var slot = new Mat(frame, new Rect(x, 60, code.Width, code.Height));
                code.CopyTo(slot);
            }
            Place(wrong, 20);
            Place(a, 280);
            Place(b, 540);
            var config = new ReaderOptions
            {
                ExpectedPart = "EBR42005101",
                MaxCodes = 2,
                Effort = Effort.Fast,
                Rois = [new Rect(5, 10, 190, 240), new Rect(260, 10, 190, 240),
                    new Rect(540, 60, b.Width / 2, b.Height)],
                UseLibDmtx = false,
                RescueSmallSymbols = false,
                ReconstructGrid = false,
            };
            using var strict = new DataMatrixReader(config with { RoiFallback = false });
            var partial = strict.Inspect(frame);
            Assert(partial.Results.Single().Text == Serial && partial.Decision.Status == "RECHAZADO", "zona ajena válida o escape del ROI");
            using var retry = new DataMatrixReader(config);
            var recovered = retry.Inspect(frame);
            Assert(recovered.Decision.Status == "OK" && recovered.Results.Any(r => r.Text == Traza), "no se completó la pareja");
            Assert(recovered.Diagnostics.Any(d => d.Zone == 1 && d.Kind == DiagnosticKind.Rejected), "no informó la placa ajena");
            using var tracer = new DataMatrixReader(config);
            Assert(tracer.Trace(frame).Any(s => s.Text == Traza), "el rescate no aparece en Trace");
            using var none = new DataMatrixReader(config with { Rois = [default], RoiFallback = false });
            Assert(none.Read(frame).Count == 0, "una zona vacía activó la búsqueda completa");
        });
        Check("24. ejecutar un modelo guardado sin interfaz y sin perder sus zonas", () =>
        {
            string folder = Directory.CreateTempSubdirectory("ilsan-model-").FullName;
            string config = Path.Combine(folder, "modelo.json"), recipe = Path.Combine(folder, "zonas.receta");
            try
            {
                using var a = Encode(Serial);
                using var b = Encode(Traza);
                using var frame = new Mat(320, 650, a.Type(), Scalar.White);
                using (var slot = new Mat(frame, new Rect(50, 70, a.Width, a.Height))) a.CopyTo(slot);
                using (var slot = new Mat(frame, new Rect(360, 70, b.Width, b.Height))) b.CopyTo(slot);
                File.WriteAllText(config, """{"Effort":"Fast","OnlyZones":true,"MaxCodes":2,"ExpectedPart":"EBR42005101"}""");
                using var zones = new Fiducial(frame, new Rect(50, 70, a.Width, a.Height),
                    [new Rect(25, 45, 220, 230), new Rect(335, 45, 255, 235)]);
                zones.Save(recipe);
                using var model = InspectionModel.Load(folder);
                Cv2.ImEncode(".png", frame, out byte[] encoded);
                var report = model.Inspect(encoded);
                Assert(report.Decision.Status == "OK" && report.Results[0].Zone == 1 && report.Results[1].Zone == 2,
                    $"modelo en disco: {report.Decision.Reason}");
            }
            finally
            {
                File.Delete(recipe);
                File.Delete(config);
                Directory.Delete(folder);
            }
        });
        Check("25. búsqueda ampliada sin repeticiones y con límite por campo", () =>
        {
            var seen = new HashSet<(int, int, int)>();
            foreach (bool extra in new[] { false, true })
            {
                var plan = FormatDecoder.Plan(128, 256, 128, extra);
                for (int i = 0; i < plan.Length; i += 3)
                {
                    int a = plan[i], b = plan[i + 1] - 128, c = plan[i + 2] - 384;
                    Assert(a is >= 0 and < 128 && b is >= 0 and < 256 && c is >= 0 and < 128, "índice fuera del campo");
                    Assert(seen.Add((a, b, c)), "combinación repetida");
                    Assert(extra ? (a + 1) * (b + 1) * (c + 1) <= 4096 : Math.Max(a, Math.Max(b, c)) < 28, "candidato fuera de cuota");
                }
                Assert(seen.Count == (extra ? 99727 : 21952), "recuento de combinaciones");
            }
            Assert(FormatDecoder.Plan(10, 10, 10, true).Length == 0, "ampliación innecesaria");
        });
        Check("26. segunda escala ambigua, contradictoria y confirmada", () =>
        {
            var serial = new CodeResult(Serial, "DataMatrix", "SERIAL", [], "gris", 1);
            string Verdict(int[]? next, double? margin)
            {
                var state = FormatDecoder.CompareScales([1, 2, 3], next, margin);
                var evidence = new ModuleEvidence(10, new bool[100], new bool[100], new byte[100], 1, .5, 1, margin, .9, state, "CPU", 21952, false);
                var t = new CodeResult(Traza, "DataMatrix", "TRAZA", [], "formato", 10) { Evidence = evidence, Margin = 2, IsInferred = true };
                return BoardValidator.Evaluate([serial, t], 2, "EBR42005101").Status;
            }
            Assert(Verdict([1, 2, 3], 1.5) == "OK" && Verdict([1, 2, 3], 1.49) == "PENDIENTE", "umbral de margen");
            Assert(Verdict([1, 2, 4], 2) == "RECHAZADO" && Verdict([1, 2, 4], 1.01) == "PENDIENTE", "conflicto");
            Assert(Verdict(null, null) == "PENDIENTE" && Verdict([1, 2, 3], double.NaN) == "PENDIENTE", "escala ausente");
        });
        Check("27. degradaciones reproducibles en memoria y recuperación con Wiener", () =>
        {
            using var code = Encode(Serial);
            using var bgr = new Mat();
            Cv2.CvtColor(code, bgr, ColorConversionCodes.BGRA2BGR);
            using var original = bgr.Clone();
            foreach (string scenario in new[] { "Gauss 2 px", "Ruido 12", "JPEG 35" })
            {
                using var a = DegradationChecks.Degrade(bgr, scenario);
                using var b = DegradationChecks.Degrade(bgr, scenario);
                Assert(Cv2.Norm(a, b) == 0 && Cv2.Norm(a, bgr) > 0 && Cv2.Norm(original, bgr) == 0, "degradación no reproducible");
            }
            using var degraded = DegradationChecks.Degrade(bgr, "Gauss 2 px");
            using var gray = new Mat();
            Cv2.CvtColor(degraded, gray, ColorConversionCodes.BGR2GRAY);
            using var clean = new Mat();
            Cv2.CvtColor(bgr, clean, ColorConversionCodes.BGR2GRAY);
            double sigma = FormatDecoder.EdgeBlur(gray);
            Assert(sigma > FormatDecoder.EdgeBlur(clean), "no se identificó el desenfoque");
            using var reader = new DataMatrixReader(new ReaderOptions { UseLibDmtx = false, Effort = Effort.Fast, RescueSmallSymbols = false, ReconstructGrid = false });
            Assert(Restoration.Wiener(gray, sigma).Any(v => reader.Read(v.Image).Any(c => c.Text == Serial && !c.IsInferred)), "Wiener no recuperó el SERIAL");
        });
        Console.WriteLine(failed == 0 ? "Todo OK" : $"{failed} fallo(s)");
        return failed == 0 ? 0 : 1;
    }

    /// <summary>Ultima variante que produjo un acierto; sirve para ver la escalera trabajando.</summary>
    private static string LastStage { get; set; } = "-";

    /// <summary>Lee con las opciones por defecto (Balanced): se prueba el camino real, no el modo lento.</summary>
    private static CodeResult ReadOne(Mat image, Effort effort = Effort.Balanced)
    {
        using var reader = new DataMatrixReader(new ReaderOptions { Effort = effort });
        var results = reader.Read(image);
        LastStage = $"{reader.LastStage}, {reader.LastMs:0} ms";
        Assert(results.Count > 0, $"sin detecciones ({reader.LastMs:0} ms)");
        return results[0];
    }

    /// <summary>Genera un Data Matrix real en memoria: el auto-test no depende de archivos.</summary>
    private static Mat Encode(string text)
    {
        var options = new DmtxImageEncoderOptions { ModuleSize = 4, MarginSize = 20 };
        using Bitmap bitmap = new DmtxImageEncoder().EncodeImage(text, options);
        return BitmapConverter.ToMat(bitmap);
    }

    /// <summary>
    /// Tapa una fraccion del area del simbolo con un rectangulo negro, en el cuadrante
    /// superior derecho para no destruir el patron L (bordes izquierdo e inferior),
    /// que ningun decodificador puede reconstruir.
    /// </summary>
    private static void Damage(Mat image, double areaFraction)
    {
        const int margin = 20;
        int side = Math.Min(image.Width, image.Height) - 2 * margin;
        int block = (int)(side * Math.Sqrt(areaFraction));
        int x = margin + (side - block) / 2 + side / 8;
        int y = margin + (side - block) / 4;
        Cv2.Rectangle(image, new Rect(x, y, block, block), Scalar.Black, -1);
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
