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
payload en sí está dañado, el patrón no casa y no hay resultado. Rellenar un TRAZA
desde el formato conocido daría una cadena compuesta de lo que ya sabías (parte,
fecha, literales) con la única parte informativa —el número de secuencia— inventada.
La [lectura por formato](#lectura-por-formato) es otra cosa: no rellena nada, elige
el texto cuyo símbolo impreso coincide con los píxeles, y si ninguno destaca no
devuelve nada.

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

El **segundo símbolo de los JPG** (el TRAZA impreso en la placa) no sale con la
escalera, y no es cuestión de filtros. Mide los mismos ~22 px que el SERIAL pero lleva
~40 caracteres, así que tiene unos 22×22 módulos: **~1 px por módulo**, menos píxeles
que módulos. Probado con 36 450 variantes por foto (canales, ampliación ×3–×10,
enfoque, Otsu, adaptativo, giros) en las 15 JPG: cero. La prueba inversa lo confirma:
el TRAZA de un BMP 4K (68 px) reducido y guardado en JPG se lee hasta la mitad de
tamaño (34 px, ~1.5 px/módulo) y deja de leerse a 1/2.5 (27 px). Las JPG están a
1/3.4. Ningún binarizador lo va a leer; la **lectura por formato** sí (abajo). Guardar
la foto a **≥ 2048 px de ancho** (o el BMP completo) sigue siendo lo mejor.

### Lectura por formato

Cuando se sabe **cómo es** el texto, no hace falta ver cada módulo. La TRAZA de esta
línea es siempre `I{fecha}-{####}-{####};MAIN;EBR80757432;1;`: solo cambian la fecha
y dos números. En vez de binarizar, se **imprime** cada candidato como lo haría la
impresora (mismo ECC200, misma corrección Reed-Solomon), se desenfoca como la cámara
y se compara con los píxeles. Gana el que más se parece.

```csharp
using var reader = new DataMatrixReader(new ReaderOptions
{
    Rois = zonas,                    // solo dentro de zonas: buscar en toda la foto saldría carísimo
    Formats = new[] { "I{fecha}-{####}-{####};MAIN;EBR80757432;1;" },
});
```

- `{fecha}` = `AAAAMMDD` de los últimos 2 años (y mañana). `{#}` a `{#####}` = un
  número de 1 a 5 cifras, con ceros delante. Lo demás es literal. Varios formatos =
  se prueban todos y gana el que mejor encaja.
- **No inventa.** La corrección de errores hace que dos textos que difieren en un
  dígito difieran en ~80 módulos, así que el bueno destaca: se exige que el segundo
  mejor tenga **≥ 1.5×** su error. En las fotos reales el bueno sale con 2.2–3.5×;
  con un formato equivocado el mejor sale con 1.00–1.04× y se descarta. El resultado
  lo dice: variante `zona 2 · formato (2.6×)`.
- Solo corre en las zonas que no dieron nada, después de la escalera.

**En el Inspector se ve paso a paso.** Al inspeccionar una foto, la escalera enseña
la deducción en 7 miniaturas (clic = en grande, con su explicación): 1. la zona y
dónde se encontró el símbolo; 2. la rejilla ajustada sobre los píxeles; 3. lo que ya
se sabía por el formato (en azul, lo que hay que deducir); 4. el ganador impreso;
5. ganador y segundo desenfocados como la cámara, junto a la foto y a su mapa de
error; 6. los módulos que separan a los dos (en rojo); 7. el veredicto, con lo
deducido sobre la misma geometría que la foto. Si nada destaca, las mismas imágenes
explican por qué no se aceptó. Lo dibuja `FormatPictures`, y solo `Trace()` lo paga.

Medido sobre las 15 JPG, con el formato de enero y `--fast --max 2`:

| zonas | TRAZA | tiempo total (con el SERIAL) |
|---|---|---|
| ajustadas (≈50×50 px) | **15/15**, las mismas que el prototipo en Python | 16 s |
| holgadas (≈100×100 px, dibujadas a mano en el Inspector) | **15/15**, idénticas | 17 s |
| formato equivocado (`I{fecha}-0{##}-{#####}…`, el de abril) | **0/15** inventadas | 41 s |

Los números de secuencia salen seguidos (0715–0729 y 1052–1122), que es la prueba de
que son lecturas y no ruido. El caso 16 del auto-test lo hace con un símbolo generado
a ~0.9 px/módulo: la escalera no lo lee, el formato correcto saca el texto exacto y
el de otra línea no saca nada.

`ponytail:` el coste es la geometría, no los candidatos (que se puntúan con sumas
precalculadas: ~20 000 combinaciones en ~30 ms). Una zona sin TRAZA del formato tarda
~2.5 s en rendirse porque prueba 3 sitios. Si molesta, apagarla en esos modelos.
Límites: símbolos de hasta 26×26 módulos, codificación ASCII (la que usa esta
impresora), y fechas fuera de los últimos 2 años no se prueban.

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
dotnet run --project Inspector -- --autotest     # modelos, nombres y registro CSV; exit 0 si pasa
```

**Abrir no es inspeccionar.** Se abre una carpeta (Ctrl+O, busca en subcarpetas),
unas fotos sueltas, o se arrastran a la ventana. Elegir una foto sólo la muestra
—"Sin inspeccionar · F5"— y la lectura empieza cuando se pide:

| | |
|---|---|
| **▶ Inspeccionar** (F5, Enter o doble clic) | lee la foto elegida y enseña la escalera |
| **▶▶ Inspeccionar carpeta** (F6) | recorre todas en segundo plano |
| **■ Detener** (Esc) | corta lo que esté corriendo; pasa a "Deteniendo…" y para al acabar la foto en curso |

El resultado sale grande debajo de la lista: **OK** (verde, leyó todos los códigos
que el modelo espera), **PARCIAL** (ámbar, algunos) o **NG** (rojo, ninguno), con el
detalle de cada código. La fila de la lista queda del mismo color y el resultado se
recuerda: volver a una foto ya inspeccionada lo enseña sin releer. Cambiar el modelo
o sus zonas borra esos resultados, porque ya no valen.

**La escalera en vivo.** Cada variante que prueba el lector —gris, contraste,
unsharp, ×3 otsu, ×12 adaptG31, los recortes del localizador— aparece como miniatura
según se calcula, numerada; la que lee se marca en verde. Se desactiva en
Ver → Mostrar escalera. `ponytail:` se enseñan las primeras 200 y, después, sólo las
que leen: una JPG da ~1150 pasos y tantas miniaturas ahogaban la ventana.

**Zoom** en la vista: rueda (centrado en el cursor), arrastrar para mover, Ctrl+0
para reiniciar. Por encima de 2.5× pinta píxel a píxel, para ver el símbolo tal cual.

La ventana no se congela: leer y abrir fotos va en segundo plano. Antes, con ~650
miniaturas, cambiar de foto congelaba la ventana **73 s** (se vaciaban una a una,
recolocando todas las demás cada vez) y por eso "Detener" no respondía; ahora, 0.5 s.

### Modelos

Un **modelo** es lo que se guarda por número de parte: cómo leer (esfuerzo, cuántos
códigos esperar, solo formatos conocidos, solo dentro de las zonas) y, si se
marcaron, el ancla y las zonas. Se elige en la barra (**Modelo:**); el título dice
cuál está activo y lleva `*` si tiene cambios sin guardar. Guardar es Ctrl+S, la
primera vez pide nombre (propone el prefijo del archivo, p. ej. `EBR80757432`).

Cada modelo es una carpeta dentro de la carpeta de modelos
(`Documentos\Ilsan DataMatrix\Modelos` por defecto) con `modelo.json` y, si tiene
zonas, `zonas.receta`. Modelo → Importar receta… trae un `.receta` de antes.

### Aprender (🧠)

Cada modelo puede **aprender qué filtros leen sus fotos**. Con una carpeta abierta,
🧠 Aprender lee hasta 30 fotos repartidas por la lista con la escalera completa y
anota qué variante sacó cada código. Las que ganan se guardan en el modelo, y desde
entonces el lector **prueba primero solo esas**, también en el rescate de símbolos
chicos, que es donde se va el tiempo: sin aprender, cada candidato que *no* es un
código se lleva ~64 variantes antes de descartarse. El resto de la escalera queda de
respaldo, así que **nunca se lee menos** que sin aprender (el caso 15 del auto-test
lo verifica, incluso con un aprendido equivocado).

No es una red neuronal, es contar. Un modelo es la misma placa, la misma etiqueta y
la misma cámara, así que las variantes que leen se repiten. `contraste x12 otsu` y
`contraste x6 otsu` cuentan como el mismo filtro: la escala sale del tamaño del
recorte, no del filtro.

Antes de aplicarlo enseña un informe con el antes y el después. Cada foto se
comprueba con lo aprendido **de las demás**, como si fuera nueva, para no hacer
trampa. Si no sale al menos un 10 % más rápido, lo dice y propone no usarlo.
Modelo → Olvidar lo aprendido lo deshace. En la escalera, los pasos de la primera
pasada llevan `aprendido ·` delante. Medido así:

| fotos | códigos esperados | sin aprender | aprendido |
|---|---|---|---|
| 15 JPG reescaladas | 1 | 596 ms | **324 ms** (1.8×), 15/15 igual |
| 21 BMP 4K | 2 | 145 ms | 132 ms: siempre gana `gris`, no hay qué aprender |
| 15 JPG reescaladas | 2 | 959 ms | 1045 ms, **peor** |
| 15 JPG reescaladas, con lectura por formato | 2 | 870 ms, 30/30 | **619 ms** (1.4×), 30/30 |

La penúltima fila es el límite sin formato: la escalera no lee la TRAZA de esas JPG,
así que cada foto la recorre entera buscándola, aprenda lo que aprenda, y la pasada
de lo aprendido se suma. El informe avisa cuando se leyeron menos códigos de los
esperados.

Con la lectura por formato se aprende **por zona**: `zona 2 · formato`. Aprender la
pone arriba de la lista, así que en esa zona la deducción va antes que cualquier
filtro, porque es lo que la lee; en las demás zonas no se intenta hasta el final (en
la del SERIAL sería un intento de ~2.5 s tirado). Los ~600 ms que quedan son casi
todos la propia deducción.

### Orden de la escalera (a mano)

En Configuración, la pestaña **Orden de la escalera** enseña cada filtro que ha leído
con este modelo, cuántas veces y qué porcentaje. El historial se lleva solo: cada
inspección (foto o carpeta) y cada Aprender suman en `historial.json`, dentro de la
carpeta del modelo, en cuanto el modelo está guardado.

Lo **marcado** es lo que se prueba primero, **en ese orden, de arriba abajo**; si nada
de eso lee, sigue el resto de la escalera como siempre, así que reordenar nunca hace
leer menos. ▲ Subir y ▼ Bajar mueven la fila elegida, *Ordenar por lecturas* las pone
de más a menos. Al aceptar, el orden pasa al modelo (Ctrl+S para guardarlo). Por zona
el orden es: los filtros de la zona, luego los `localizado · …` en cada símbolo chico
que encuentre el rescate, y libdmtx al final. `zona N · formato` va **antes** de los
filtros si está por encima de todos ellos en la lista, y **después** si no: sirve para
una zona casi siempre nítida donde la deducción (~0.5 s) es el último recurso.

Medido en las 15 JPG con las zonas del modelo `QR BORROSO`: `zona 2 · formato` arriba,
661 ms por foto; debajo de `gris`, 729 ms. Los mismos 30/30 códigos.

Desde consola, para medir sin interfaz:

```powershell
dotnet run -- --max 1 --fast --aprender (Get-ChildItem C:\fotos\*.jpg).FullName
```

### Configuración (Ctrl+,)

Tres pestañas. **Modelo**: esfuerzo (Fast / Balanced / Thorough), códigos esperados
—en cuanto los junta, el lector para—, solo formatos conocidos y **solo dentro de las
zonas**, y **Lectura por formato**: *Activada* (sí/no) y *Formatos*, uno por línea
(la flecha del campo abre un editor de varias líneas). Un formato mal escrito no deja
aceptar y dice por qué; la barra de estado enseña `por formato (N)` cuando está
encendida. **Orden de la escalera**: ver arriba. **General**: carpeta de modelos, registro de lecturas y su carpeta, fotos no OK y su carpeta, escalera
y su ritmo, y reabrir la última carpeta al arrancar. Las preferencias viven en
`%APPDATA%\Ilsan.DataMatrix\inspector.json`.

### Registro de lecturas

Cada inspección (foto o carpeta) añade una fila a
`Documentos\Ilsan DataMatrix\Registros\lecturas_AAAAMMDD.csv`: fecha, modo, modelo,
archivo, resultado, leídos/esperados, códigos, formatos, variante, ms, ruta y notas.
Separado por `;` y entre comillas, con BOM, para que Excel lo abra tal cual (la TRAZA
lleva `;` dentro y sigue en una sola columna). Ver → Abrir carpeta de registros.

**Ver → Tasa de lectura** junta todos esos CSV por día y modelo: fotos, % OK, OK /
PARCIAL / NG y cuántos códigos sacaron cada nota. Es para ver la tendencia: un modelo
que baja de % OK, o cuyas notas se corren hacia C, D y F, avisa de que la impresión,
la luz o la cámara se degradan antes de que salgan NG.

**Fotos no OK**: cada foto NG o PARCIAL se copia (sin tocar la original) a
`Documentos\Ilsan DataMatrix\No OK\AAAAMMDD\NG_foto.jpg`, para revisarlas o para
Aprender con ellas. Se apaga en Configuración → General; ojo, un BMP 4K son ~25 MB.
Ver → Abrir carpeta de fotos no OK.

### Nota de calidad

Cada código leído lleva una nota, A (mejor) a D, o F. **No es la ISO/IEC 15415**, que
pide un verificador calibrado y luz controlada; junta dos cosas que el lector ya mide
en la foto, y la nota es la peor de las dos:

- **Contraste**: percentil 95 menos percentil 5 del gris dentro del símbolo, con los
  cortes de la ISO (A ≥ 70 %, B ≥ 55, C ≥ 40, D ≥ 20).
- **Lectura**: el símbolo solo, recortado, se vuelve a leer con lo mínimo: sale en gris
  (A), con contraste o enfoque (B), solo con lo pesado de la escalera (C), o no salió y
  se **dedujo por formato (F)**. Se vuelve a probar a propósito: con lo aprendido puede
  leer primero `contraste` un código que en gris ya salía, y la nota no debe depender
  del orden de la escalera.

En las fotos de prueba: SERIAL de los BMP 4K, A (80–84 %); TRAZA de los BMP, C (su
contraste es 52–56 %); SERIAL de las JPG reescaladas, C (solo sale ampliado); TRAZA
de las JPG, F. Se ve en el detalle, en la columna *Nota* de la lista y sobre la foto.

### Ancla y zonas

En vez de buscar el código en toda la placa, se marca un **ancla** y **una o varias
zonas** donde viven los códigos, *relativas a ella*. En cada foto se busca el ancla
por correlación y las zonas se desplazan con ella — así siguen a la placa aunque
llegue corrida en la cinta.

1. **⚓ Marcar ancla** → arrastrar sobre un detalle que siempre esté y siempre igual
   (un conector, un componente, una serigrafía). Sale en azul, y queda lista para
   marcar la primera zona.
2. Arrastrar sobre la zona de un código. Sale en amarillo, numerada.
   **▭ Añadir zona** para cada código más. Esc cancela.
3. **Borrar zonas** vuelve a buscar en toda la imagen; **Usar zonas** las activa o
   desactiva para comparar. Ctrl+S las guarda con el modelo.

Las zonas se recorren en orden hasta juntar los códigos esperados, así que conviene
poner primero la del código que más importa.

**Cuándo busca fuera de las zonas.** Por defecto sí lo hace, en dos casos:
el ancla no se encuentra, o las zonas no dan nada (`RoiFallback`). Ambos suben la
tasa, pero confunden al ajustar. **Solo dentro de las zonas** (en Configuración) los
desactiva: sin ancla no lee nada, y lo que caiga fuera se ignora. Úsala para afinar
el modelo y quítala en producción.

En las miniaturas se distingue: llevan `zona N ·` delante cuando la búsqueda es
dentro de una zona, y `fuera de las zonas ·` en la búsqueda de rescate.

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

Mientras corre "Inspeccionar carpeta", el modelo y las zonas quedan bloqueados: el
escaneo los usa desde otro hilo, y liberarlos a mitad podía tumbar el programa.

## Probar

```powershell
dotnet run                                       # auto-test: 18 casos, exit 0 si pasa
dotnet run -- "C:\etiqueta.bmp"                  # decodifica (Thorough por defecto)
dotnet run -- --fast "C:\a.bmp" "C:\b.bmp"       # --fast | --balanced | --thorough
dotnet run -- --locate "C:\a.bmp"                # qué candidatos ve el nivel 5
dotnet run -- --receta linea.receta --max 2 --fast --formato "I{fecha}-{####}-{####};MAIN;EBR80757432;1;" "C:\fotos\*"
                                                 # lectura por formato (repetible; necesita --receta)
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
