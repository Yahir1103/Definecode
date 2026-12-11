# Ilsan.DataMatrix

Lector de Data Matrix / QR para etiquetas **dañadas, borrosas o diminutas**. Dos
motores (ZXing-C++ y libdmtx) sobre una escalera de restauración de imagen, con
filtro por patrón de contenido.

## Uso

```csharp
using var reader = new DataMatrixReader();          // patrones del MES, Balanced
foreach (var r in reader.Read(@"C:\foto.bmp"))
    Console.WriteLine($"{r.PatternName}: {r.Text}");   // SERIAL: EBR80757432922604230935
```

Con opciones:

```csharp
using var reader = new DataMatrixReader(new ReaderOptions
{
    Patterns = new[] { CodePatterns.Serial, CodePattern.Of("LOTE", @"^L\d{8}$")! },
    RequirePatternMatch = true,   // descarta lo que no case
    MaxCodes = 4,
    Effort = Effort.Fast,         // Fast | Balanced (default) | Thorough
    Roi = new Rect(800, 400, 1200, 900),
    RescueSmallSymbols = true,    // localizar símbolos diminutos si no sale nada
});
var results = reader.Read(frameBgr);   // también acepta ruta o byte[] jpg/png
```

`Read` devuelve texto **verbatim**: los patrones filtran y etiquetan, **nunca inventan
caracteres**. Una instancia **no es thread-safe** — una por hilo.

### Lecturas sucias

Un decode puede salir con basura pegada alrededor del payload bueno. `AllowTrimmed`
(por defecto `false`) decide si eso se acepta: si se activa, se recorta al payload y
el resultado viene marcado con `Trimmed = true` para que el MES pueda revisarlo.

Lo que **no** hace, ni con `AllowTrimmed`, es rellenar campos que no leyó. Si el
payload en sí está dañado, el patrón no casa y no hay resultado. Reconstruir un TRAZA
desde el formato conocido daría una cadena compuesta de lo que ya sabías (parte,
fecha, literales) con la única parte informativa —el número de secuencia— inventada.

Sólo se recorta basura que **no** sea letra ni dígito. `SERIAL` exige bordes: en
`EBR29937092260618168763V35` (una lectura corrupta real) casaría
`EBR29937092260618168763`, un serial con formato válido. Letras o dígitos pegados al
serial son corrupción, no basura, y la lectura se rechaza aun con `AllowTrimmed`.

## La escalera

Cada nivel sólo se calcula si el anterior falló. `LastStage` dice cuál acertó.

| Nivel | Qué hace | Para qué |
|---|---|---|
| 1 | gris nativo | el caso normal |
| 2 | CLAHE + histograma global | brillo desigual, reflejo |
| 3 | unsharp (σ=1.0) | **desenfoque de cámara en mano** |
| 3b | unsharp fuerte (σ=2.5) — sólo Thorough | movido feo; mete ruido, por eso no es default |
| 4 | ampliación ×1.5–12, Otsu / adaptativo, cierre morfológico | módulo chico, impresión débil, tinta saltada |
| 5 | localizar candidatos y reintentar sobre cada recorte | **símbolo diminuto perdido en un cuadro grande** |

**Nunca se reduce la imagen**, sólo se amplía. Y en recortes chicos se prueban **tres
factores** de ampliación, no uno: más ampliación no es monotónamente mejor. Medido
sobre símbolos reales de 22 px — uno decodifica a ×3 y no a ×3.5, otro sólo a ×12,
y otro sólo a ×6 y ×10. No hay factor bueno único; hay que bracketear.

libdmtx corre en paralelo desde el arranque, pero **sólo se usa si ZXing no sacó
nada**: sobre símbolos borrosos devuelve lecturas corruptas que igual casan con el
patrón, y un serial falso con formato válido es peor que no leer. Si ZXing ya leyó,
**ni se le espera**: antes cada foto pagaba el presupuesto entero de libdmtx (250 ms en
Fast, 1500 en Thorough) para tirar el resultado.

## Medido sobre capturas AOI reales

Con `MaxCodes = 8` y sin filtro de patrón, que es el peor caso:

| Set | Modo | Archivos con lectura | Códigos | Promedio |
|---|---|---|---|---|
| 21 BMP de 4096×3000 | Fast | **21/21** | 43 (SERIAL + TRAZA c/u) | 1479 ms |
| 21 BMP de 4096×3000 | Thorough | 21/21 | 43 | 4479 ms |
| 15 JPG de 1200×879 | Fast | **15/15** | 15 (sólo SERIAL) | 1252 ms |
| 15 JPG de 1200×879 | Thorough | 15/15 | 15 | 1504 ms |

**Usar `Effort.Fast` en producción**: saca exactamente lo mismo que Thorough y es 3×
más rápido. Fast no apaga el nivel 5: el rescate corre en Thorough sobre cada
candidato. Para video en vivo, además `RescueSmallSymbols = false`.

Después de quitar la espera a libdmtx, con `--fast --max 2` sobre los 21 BMP: **345 →
158 ms** por foto, mismas 42 lecturas. En los 15 JPG no cambia (540 → 530 ms): ahí
manda el nivel 5, que ya tardaba más que libdmtx.

Y **ajustar `MaxCodes` al número de códigos que de verdad hay**. Es un tope de parada
en todos los modos: al juntarlos, el lector deja de trabajar. Mientras falten, se paga
el nivel 5 sobre 20 candidatos. Medido sobre los 21 BMP:

| `MaxCodes` | archivos | códigos | total |
|---|---|---|---|
| 8 | 21/21 | 43 | 30.8 s |
| **2** (los que hay) | 21/21 | 42 | **8.5 s** |

**3.6× más rápido.** El código 43 es de una foto con tres símbolos en cuadro: con
tope 2 se queda en dos, que es justo lo que se pide al fijar el tope. Un ROI sobre la
zona de la etiqueta lo baja aún más.

En los JPG el Data Matrix mide **22 px** (~1.3 px por módulo) porque son pantallazos
reescalados. Aun así salen los 15, con seriales **consecutivos** (…0264 a …0278), que
es la prueba de que son lecturas buenas y no ruido.

El **segundo símbolo de los JPG** (el TRAZA impreso en la placa) no sale, y no es
cuestión de insistir: probado con 81 combinaciones de recorte, tamaño y ampliación,
más los canales R/G/B por separado — cero. Tiene un borrón encima de la fila superior
del patrón de tiempo, y sin patrón de tiempo no hay forma de fijar la rejilla de
módulos. En los BMP a 4K ese mismo código sale sin problema.

### Segundo banco: 341 capturas de otra placa

`\\192.168.1.147\Result M4\EBR30299370\Image(Process)\2026\06` — 1112×814, placa
oscura, símbolo de ~20 px. **242/341 = 71%**, 871 ms de media, 229 seriales distintos.
Sin diferencia entre OK y NG (70.9% / 71.4%), como es de esperar: el veredicto del
AOI no dice nada sobre la legibilidad del código.

Diagnóstico de las que fallan: el localizador **sí** las encuentra, así que llegan al
decodificador. Lo que falla es el remuestreo. En una de ellas, 189 combinaciones de
recorte/tamaño/ampliación dan sólo 6 aciertos, **todas a ×4** y ninguna de ×6 a ×20;
y 16 interpolaciones distintas en un solo salto desde el recorte exacto dan cero.

A ~1 px por módulo el resultado depende del camino de remuestreo y del encuadre al
píxel, no de "más ampliación". Dos intentos de mejora, ambos medidos y **descartados**:

- *Ampliar en dos pasos* de √factor en vez de uno: 12 fotos ganadas, 8 perdidas.
  Ruido. Correr **ambos** caminos daría 254/341 (74.5%) al doble de coste — no
  implementado porque +3.5 puntos no valen 2×.
- *libdmtx también sobre cada candidato localizado*: aportó 2 lecturas y **las dos
  eran basura** (`EBR29937092260618168763V35`, `E96}6492021873H`), cero rescates
  buenos, y duplicó el tiempo. libdmtx se queda sólo en la pasada del cuadro completo.

Ese segundo experimento sí dejó algo: el fantasma `EBR29937092260618168763V35`
**pasaba** el patrón SERIAL original. Ahora `SERIAL` exige que la cola sea sólo
dígitos — validado contra los 229 seriales reales de los tres productos, cero
rechazos legítimos.

**La palanca real es la resolución.** Estas capturas son pantallazos reescalados; con
BMP nativos la misma librería va 21/21 con los dos códigos. Antes de exprimir más el
pantallazo, conviene ver si el AOI puede guardar a resolución nativa.

## Inspector (interfaz)

```powershell
dotnet run --project Inspector
dotnet run --project Inspector -- "C:\fotos"     # abre esa carpeta al arrancar
```

Abre una carpeta (busca en subcarpetas), decodifica cada foto y **muestra la escalera
de restauración paso a paso**: cada variante que el lector genera —gris, contraste,
unsharp, ×3 otsu, ×12 adaptG31, los recortes del localizador— como miniatura, con la
que logró leer marcada en verde. Arriba, la foto original con el recuadro y el texto
de cada código encontrado.

Las miniaturas aparecen **en vivo**, una a una según el lector las calcula — no al
final. Se ve el proceso, no sólo el resultado: cada paso se numera, la barra de estado
dice cuál se está probando, el panel se desplaza solo para seguirlo, y la que acierta
se marca en verde. `Ritmo: rápido / normal / lento` regula la pausa entre pasos
(0 / 90 / 300 ms) para poder seguirlo con la vista.

- Selector `Fast / Balanced / Thorough` que re-procesa la foto seleccionada.
- **"Codigos a leer"**: cuántos se esperan en el cuadro. En cuanto los junta, el
  lector para — ni prueba más variantes ni recorre más candidatos.
- **"Detener escalera"** corta el recorrido en curso. Marcar una zona también lo
  corta solo: si te equivocaste de zona, puedes rehacerla sin esperar.
- **Zoom** en la vista: rueda para acercar (centrado en el cursor), botón derecho
  para mover, doble clic para reiniciar. Por encima de 2.5× pinta píxel a píxel
  en vez de interpolar, para ver el símbolo tal cual es.
- "Escanear carpeta": recorre todo en segundo plano, colorea verde/rojo y va
  mostrando el porcentaje acumulado. Se puede detener: el botón pasa a
  "Deteniendo..." y para al acabar la foto en curso (una lectura no se corta a
  medias; en Thorough sobre un BMP 4K son unos segundos).

La ventana no se congela: la lectura de la foto seleccionada va en segundo plano, y
vaciar el panel de miniaturas al cambiar de foto es de una vez. Antes, con ~650
miniaturas, cambiar de foto congelaba la ventana **73 s** (se vaciaban una a una,
recolocando todas las demás cada vez) y por eso "Detener" no respondía; ahora, 0.5 s.

### Receta: origen + áreas relativas

En vez de buscar el código en toda la placa, se marca un **ancla** y **una o varias
áreas** donde viven los códigos, *relativas a ella*. En cada foto se busca el ancla
por correlación y las áreas se desplazan con ella — así siguen a la placa aunque
llegue corrida en la cinta.

Varias áreas porque los códigos de una placa suelen estar separados: el SERIAL en la
etiqueta y la TRAZA impresa en otra zona.

1. **"1. Marcar origen"** → arrastrar sobre un detalle que siempre esté y siempre
   igual (un conector, un componente, una serigrafía). Sale en azul.
2. **"2. Anadir area"** → arrastrar sobre la zona de un código. Sale en amarillo,
   numerada. **Repetir** para cada zona; se acumulan.
3. **"Limpiar"** borra la receta y vuelve a buscar en toda la imagen.
4. **"Guardar"** deja un `.receta` (un solo archivo: plantilla + rectángulos).
   **"Cargar"** lo recupera. La casilla **"Usar receta"** la activa o desactiva
   para comparar.

Las zonas se recorren en orden hasta juntar `MaxCodes`, así que conviene poner
primero la del código que más importa.

**Cuándo busca fuera de las zonas.** Por defecto sí lo hace, en dos casos:
el ancla no se encuentra (no hay zonas que aplicar), o las zonas no dan nada
(`RoiFallback`). Ambos suben la tasa, pero confunden al ajustar una receta. La
casilla **"Solo dentro de las zonas"** los desactiva: sin ancla no lee nada, y lo
que caiga fuera se ignora. Úsala para afinar la receta y quítala en producción.

En las miniaturas se distingue: llevan `zona N ·` delante cuando la búsqueda es
dentro de una zona, y no llevan nada cuando se está recorriendo la imagen entera.

También desde consola, para lotes sin interfaz (admite varias áreas):

```powershell
dotnet run -- --crear-receta foto.jpg 465,430,75,65 315,540,140,75 700,600,180,120 linea.receta
dotnet run -- --receta linea.receta --max 2 --fast "C:\fotos\*"
```

**Medido sobre las 341 capturas del banco M4**, con un ancla elegida a ojo:

| | leídas | promedio | vs base |
|---|---|---|---|
| sin receta | 242/341 = 71% | 871 ms | — |
| receta, ROI estricto | 265/341 = 77.7% | 152 ms | +40 / **−17** |
| receta + `RoiFallback` | **282/341 = 82.7%** | 407 ms | **+40 / −0** |

El ROI acelera *y* sube la tasa: al recortar desaparecen candidatos que distraían al
localizador. Pero con ROI estricto un ancla mal encontrada hacía **perder** 17 fotos
que sin ROI sí se leían. Por eso `ReaderOptions.RoiFallback` (default `true`) trata
el ROI como acelerador: si ahí no sale nada, mira el resto de la imagen. Con eso es
estrictamente mejor que la base — más lecturas y 2× más rápido, cero regresiones.

Poner `RoiFallback = false` sólo si el ROI existe para **excluir** códigos vecinos.

El caso 10 del auto-test verifica que el área sigue al ancla al desplazar la placa
(±2 px), que con ese ROI el código se lee, y que la receta guardada da el mismo
resultado al recargarla.

`ponytail:` sólo traslación. `MatchTemplate` no cubre giro ni escala; si las placas
llegan giradas hay que pasar a multi-ángulo o a features tipo ORB.

Las miniaturas vienen de `DataMatrixReader.Trace()`, que recorre **el mismo** pipeline
que `Read()` — no hay una copia del algoritmo para la interfaz. El caso 9 del auto-test
verifica que ambos coinciden, para que el Inspector no pueda enseñar una escalera que
no es la que se ejecuta. `Trace()` también recorre libdmtx (como último paso) y la
búsqueda fuera de las zonas (`RoiFallback`); el caso 14 lo verifica. Única diferencia
a propósito: el nivel 5 sólo se traza si la zona no dio nada.

Mientras corre "Escanear carpeta", los botones de receta quedan desactivados: el
escaneo usa la receta desde otro hilo, y liberarla a mitad podía tumbar el programa.

## Probar

```powershell
dotnet run                                       # auto-test: 14 casos, exit 0 si pasa
dotnet run -- "C:\etiqueta.bmp"                  # decodifica (Thorough por defecto)
dotnet run -- --fast "C:\a.bmp" "C:\b.bmp"       # --fast | --balanced | --thorough
dotnet run -- --locate "C:\a.bmp"                # qué candidatos ve el nivel 5
```

`--locate` es la herramienta de ajuste: si una foto no sale, dice si el problema es
que el localizador no ve el símbolo o que sí lo ve y no decodifica.

## Enlazar desde otra app

```powershell
dotnet add TuApp.csproj reference .\Ilsan.DataMatrix.csproj
```

Es un `Exe` para que `dotnet run` sirva de auto-test sin un segundo proyecto; se
referencia como librería igual que un `Library`.

## Límites conocidos

- Desenfoque más allá de ~0.6× el ancho de módulo es irrecuperable: los módulos ya
  no están en la imagen. Se arregla con óptica, no con software.
- Las regex de `CodePatterns` están puestas a ojo — ajustarlas contra etiquetas
  reales antes de producción.
- No captura de cámara, no ROI interactivo, no deduplicado temporal, no logging.
  La librería recibe imágenes y devuelve códigos.
