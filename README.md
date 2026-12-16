# Ilsan.DataMatrix

Biblioteca .NET 10 para Windows que lee Data Matrix y QR con OpenCV, ZXing-C++ y
libdmtx. El reconocimiento, los perfiles de aprendizaje, la lectura por formato y
la validación de placas funcionan localmente. El proceso no consulta el MES.

## Usar un modelo del Inspector en otra aplicación

```csharp
using Ilsan.DataMatrix;

using var model = InspectionModel.Load(@"C:\Modelos\EBR80757432 JPG 1200");
var report = model.Inspect(@"C:\fotos\placa.jpg");
Console.WriteLine($"{report.Decision.Status}  {report.Decision.Reason}");
foreach (var r in report.Results)
    Console.WriteLine($"{r.PatternName} {r.Text}  {(r.IsInferred ? "deducido" : "directo")}");
```

La carpeta contiene `modelo.json` y, cuando hay ancla, `zonas.receta`. Al abrirla
se cargan sus filtros, combinaciones aprendidas y reglas de validación. Reutiliza
el modelo para varias fotos del mismo producto y resolución. También acepta bytes
de una imagen codificada o un `Mat` de OpenCV. Si la decisión es `PENDIENTE`,
`PARCIAL`, `RECHAZADO` o `NG`, la inspección requiere revisión.

### Veredicto local y diagnóstico

Para configurar la validación sin un archivo de modelo, usa `MaxCodes = 2`,
`ExpectedPart = "EBR80757432"` y llama a `DataMatrixReader.Inspect`. Un OK
requiere un SERIAL completo con el prefijo de parte y una TRAZA de la misma
parte con fecha válida. Un contenido ajeno o un segundo serial se descartan
antes de ocupar el lugar de la TRAZA. Una pareja válida puede salir aunque
en la misma imagen se haya descartado otro código.

El Inspector activa la validación cuando espera dos códigos y reconoce la
parte. La parte explícita tiene prioridad sobre el identificador EBR del
nombre del modelo. Si ambos faltan, reconoce las fotos de EBR80757432 por
su prefijo. Para etiquetas de proveedor se puede desactivar la validación
de placa y el filtro de patrones. En la biblioteca, `RequirePatternMatch = false`
sin parte esperada permite leer texto libre.

`report.Diagnostics` conserva detecciones, textos decodificados, rechazos con
su motivo, lecturas aceptadas y deducciones. Cada resultado conserva zona,
simbología, variante, escala e interpolación. Las deducciones indican
`IsInferred` y `Margin`. Para aprobar una deducción se exige un margen de
al menos 1.5×, centro dentro de la zona y una lectura directa que permita
comprobar la parte. Dos formatos que den candidatos distintos por encima del
umbral invalidan la deducción. El estado **OK con deducción** indica que se
cumplen los controles locales. Los identificadores de secuencia de SERIAL y
TRAZA son independientes y la coincidencia de parte no demuestra por sí
sola que procedan de la misma unidad.

## Recuperación y comprobación de TRAZA

En el Inspector elige el modelo correspondiente a la resolución. Las BMP de este lote usan
`I{fecha}-{###}-{#####};MAIN;EBR80757432;1;` y las JPG de enero usan
`I{fecha}-{####}-{####};MAIN;EBR80757432;1;`. En una distribución con
`portable.ini` junto al ejecutable se usan las carpetas locales de modelos, registros
y preferencias. El Inspector instalado conserva sus propias preferencias.

El lector utiliza los perfiles aprendidos con lecturas directas. Guarda el centro, el
ángulo, el tamaño, la dispersión de posición y tamaño, y un índice de desenfoque.
Para códigos grandes en la región aprendida, prueba un recorte más amplio si falla
el primero. Si los bordes son anchos, prueba deconvolución de Wiener y vuelve a
decodificar. Si hay ruido fino, ensaya suavizado. Una lectura de ZXing con su
corrección de errores sobre ese recorte sigue siendo **directa**.

`InspectionModel.Inspect(ruta)` puede leer solo las filas necesarias de una BMP
de 32 bits sin compresión con dos perfiles absolutos y una parte conocida. Corrige
las coordenadas al marco de la foto. Si la pareja queda incompleta o junto al borde,
reintenta con la imagen completa. Las llamadas con `Mat` o bytes procesan la imagen
ya cargada.

En **Configuración → Lectura por formato** se pueden ajustar cuatro controles.

| Control | Efecto |
|---|---|
| Búsqueda adaptativa | En formatos de tres campos compara hasta 28 valores de cada uno. Si no hay margen suficiente, amplía de 21 952 a un máximo de 99 727 combinaciones únicas por búsqueda. |
| Estimar y corregir desenfoque | Mide los bordes para elegir la restauración del recorte y añade un punto de partida al ajuste óptico por formato. |
| GPU automática | Puntúa combinaciones de tres campos mediante OpenCL con doble precisión. La CPU revisa a los finalistas y asume el cálculo si no hay GPU compatible. |
| Confirmar a otra escala | Remuestrea tanto la imagen como la predicción óptica. Si el contraste entre los finalistas es insuficiente, la placa queda pendiente. Una contradicción firme descarta la deducción. |

En la API corresponden a `ReaderOptions.FormatOptions` y sus propiedades
`Adaptive`, `EstimateBlur`, `UseGpu` y `ValidateScales`. El margen mínimo es 1.50×.
La segunda escala usa la misma foto y comprueba estabilidad. Para verificar la
exactitud del texto hace falta una referencia independiente.

Tras una deducción, pulsa **F8** o **Inspección → Mapa de módulos**. El visor
presenta el recorte, las diferencias entre los dos candidatos, la sensibilidad
óptica y las cuadrículas de ambos. Mueve el puntero, fija la celda con un clic
o usa las flechas. Los datos están disponibles en `CodeResult.Evidence` junto
con el motor, el número de combinaciones de la búsqueda principal ganadora,
la escala, el margen de comprobación, el paso de módulo y la sigma estimada
en píxeles de la imagen original. La sensibilidad de 0 a 255 mide cuánto
cambiaría la imagen prevista al invertir esa celda. No expresa una probabilidad.

### Ensayo reproducible con las BMP

Desde la carpeta del proyecto, ejecuta en PowerShell

```powershell
dotnet run -c Release -- --degradacion ".\bin\Modelos\EBR80757432 BMP 4K" . ".\bin\pruebas.csv"
```

Añade `--cpu` al final para desactivar OpenCL. El ensayo toma la TRAZA
directa de cada BMP con formato desactivado. Genera en memoria desenfoque
gaussiano de σ 2 px, ruido de luminancia de σ 12 niveles y JPEG de calidad 35.
Cada variante pasa por el lector completo. Además, con la imagen borrosa,
ejecuta exclusivamente el formato y repite la búsqueda cambiando la parte
literal cuando figura en la plantilla. Así se comprueba también el caso
negativo antes de la validación de placa. El CSV distingue aciertos, errores,
falta de lectura y falta de referencia. El tiempo del lector excluye abrir la
foto, generar la degradación y localizar el ancla. El código de salida 1 indica
una discrepancia y 2 una configuración o referencia incompleta. Una abstención
se cuenta por separado y debe revisarse en el CSV.

### Resultados de control de la versión 1.1.0

| Ensayo con el modelo BMP 4K | Coincidencias de TRAZA | Mediana de lectura |
|---|---:|---:|
| BMP originales | 21 referencias directas | 4.61 ms |
| Desenfoque gaussiano de σ 2 px | 21/21 directas con Wiener | 81.90 ms |
| Misma imagen borrosa, solo formato | 21/21 deducciones | 544.07 ms |
| Ruido de luminancia | 21/21 directas | 8.99 ms |
| JPEG de calidad 35 | 21/21 directas | 4.41 ms |
| Plantilla con parte incorrecta | 21/21 descartadas | 3242.45 ms |

La búsqueda se amplió en 8 de las 21 deducciones forzadas. Se verificaron
las TRAZA con la lectura directa del original. También coincidieron los SERIAL
en las tres degradaciones. Los tiempos pueden variar con la carga y el
encuadre. Con ruido, el percentil 95 llegó a 1011 ms. Este ensayo usa las
mismas fotos de calibración con alteraciones sintéticas.

En otra ejecución con los modelos cargados, la mediana **incluyendo abrir
el archivo** fue de 4.77 ms por BMP original y 287.60 ms por JPG original.
Las 15 JPG se contrastaron con lecturas previas del programa. Ninguna cuenta
con una TRAZA de referencia independiente. CPU y GPU devolvieron los mismos
textos por formato en las 21 BMP borrosas y las 15 JPG.

## Uso

```csharp
using var reader = new DataMatrixReader();          // patrones locales, Balanced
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

`Read` devuelve candidatos y `Inspect` incluye además el veredicto local y el diagnóstico.
Usa una instancia por hilo. Los patrones filtran y etiquetan el contenido.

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
| 6 | reconstruir la cuadrícula y decodificarla | perspectiva, giro y módulos pequeños |

La reconstrucción geométrica está activa por defecto. Para Data Matrix ECC200
cuadrado ajusta los bordes sólidos en L y el patrón alterno. Para QR estándar
usa los tres localizadores y el patrón de sincronización. Estima el número de
módulos y su tamaño, ajusta las esquinas y corrige la perspectiva con una
homografía. Toma nueve muestras subpíxel por celda en la foto original y pasa
el resultado con margen blanco a ZXing. Las esquinas vuelven a las coordenadas
de la captura. En imágenes grandes también se usa una vista reducida para
localizar posibles símbolos. Desactiva esta etapa con `ReconstructGrid = false`
o `--sin-rejilla`. El rescate geométrico descarta candidatos por debajo de
0.95 píxeles por módulo. La deducción por formato es otra etapa.

libdmtx corre en paralelo desde el arranque, pero **sólo se usa si ZXing no sacó
nada**: sobre símbolos borrosos devuelve lecturas corruptas que igual casan con el
patrón, y un serial falso con formato válido es peor que no leer. Si ZXing ya leyó,
**ni se le espera**: antes cada foto pagaba el presupuesto entero de libdmtx (250 ms en
Fast, 1500 en Thorough) para tirar el resultado.

## Pruebas con las capturas EBR80757432

En Release y Fast se calibró un modelo por resolución. Cada foto se evaluó
con lo aprendido de las demás. El tiempo medio mide la lectura del lector
en esta máquina, sin abrir el archivo ni localizar el ancla.

| Capturas | Sin perfil | Con aprendizaje | Resultados conservados |
|---|---:|---:|---|
| 21 BMP de 4096 × 3000 | 155 ms | 19 ms | 42 textos directos |
| 15 JPG de 1200 × 879 | 613 ms | 431 ms | 15 seriales directos y 15 TRAZA deducidas |

La comparación mide consistencia con las lecturas previas. Las TRAZA de
las JPG carecen de una referencia independiente. Para estas fotos se usó
el formato de enero, una zona por código y un ancla en la primera imagen.
Las dos configuraciones se probaron también desde una aplicación externa
con el paquete NuGet. Para calibrar otro producto, usa fotos de ese producto.

## Mediciones anteriores sobre capturas AOI reales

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
es un indicio de consistencia.

El **segundo símbolo de los JPG** (el TRAZA impreso en la placa) no sale con la
escalera, y no es cuestión de filtros. Mide los mismos ~22 px que el SERIAL pero lleva
~40 caracteres, así que tiene unos 22×22 módulos: **~1 px por módulo**, menos píxeles
que módulos. Probado con 36 450 variantes por foto (canales, ampliación ×3–×10,
enfoque, Otsu, adaptativo, giros) en las 15 JPG: cero. La prueba inversa lo confirma:
el TRAZA de un BMP 4K (68 px) reducido y guardado en JPG se lee hasta la mitad de
tamaño (34 px, ~1.5 px/módulo) y deja de leerse a 1/2.5 (27 px). Las JPG están a
1/3.4. En esas capturas se emplea la **lectura por formato** descrita a continuación.

### Lectura por formato

Cuando se sabe **cómo es** el texto, no hace falta ver cada módulo. En las capturas de enero el patrón es `I{fecha}-{####}-{####};MAIN;EBR80757432;1;`: solo cambian la fecha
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

- `{fecha}` cubre fechas en AAAAMMDD de los últimos dos años y hasta mañana.
  Los campos `{#}` a `{#####}` representan de una a cinco cifras, con ceros
  delante. El resto del contenido es literal.
- El modelo puede priorizar la deducción en una zona aprendida. Sin receta se
  requiere un perfil absoluto de TRAZA y se intenta primero la lectura directa.
  Cuando dos formatos con margen suficiente dan textos diferentes se descarta
  la deducción.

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

Las secuencias observadas en las JPG son coherentes entre sí, pero carecen de
referencia independiente. La prueba 16 usa un símbolo generado con texto conocido
a unos 0.9 px por módulo. Comprueba que la deducción recupera ese texto, que ambos
motores concuerdan y que una plantilla incompatible se descarta.

La deducción por formato admite Data Matrix ECC200 de hasta 26 × 26 módulos con
codificación ASCII. Las fechas que quedan fuera de la ventana configurada por
`DataFormat` se excluyen de la búsqueda.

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

El veredicto aparece debajo de la lista. **OK** confirma los requisitos del
modelo, **PARCIAL** indica que falta algún código, **NG** indica ausencia de
lecturas aceptadas, **PENDIENTE** exige contrastar una deducción y **RECHAZADO**
explica un conflicto de contenido. Las deducciones se identifican en naranja
sobre la foto. El detalle conserva los textos descartados y sus motivos.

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

El Inspector selecciona hasta 30 fotos repartidas por la carpeta. Para cada
zona y símbolo mide el centro relativo al ancla o a la zona, el tamaño habitual
y el ángulo. En recortes con lectura directa compara filtros, escalas exactas,
interpolaciones y correcciones de giro. Conserva intentos, aciertos, porcentaje
y duración media por combinación. No se guardan los textos en los perfiles.

La pestaña **Perfiles por zona** permite revisar estos datos. Se prueban hasta
tres combinaciones del perfil y queda disponible el recorrido completo de
respaldo. El orden manual de filtros se conserva por separado. Las deducciones
pueden priorizar el formato de una zona, pero se excluyen de las referencias
para medir interpolación. Al modificar las zonas se descarta la geometría anterior.

La validación excluye la propia foto de su entrenamiento y compara contenido,
patrón, simbología y zona. Avisa si cambia un texto, se pierde una lectura
o una deducción sustituye una lectura directa.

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

En **Modelo** se configuran esfuerzo, códigos esperados, parte, validación de
placa, cuadrícula, filtros, zonas y formatos de deducción. **Orden de la escalera**
permite priorizar filtros y **Perfiles por zona** muestra lo aprendido.
En **General** se eligen las carpetas de modelos, registros y fotos para revisión.
Las preferencias se guardan en `%APPDATA%\Ilsan.DataMatrix\inspector.json`.

### Registro de lecturas

Cada inspección añade una fila a
`Documentos\Ilsan DataMatrix\Registros\lecturas_AAAAMMDD.csv`. Además del
resultado y los tiempos se guardan parte esperada, motivo, zonas, simbologías,
origen directo o deducido, métodos, márgenes y diagnósticos. Si el archivo del
día usa el esquema anterior, se crea otro con sufijo `_v2`. **Ver → Tasa de
lectura** reúne ambos por día y modelo, con los cinco estados y las notas.

Con **Fotos no OK**, cada imagen que necesita revisión se copia a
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

**Cuándo busca fuera de las zonas.** Si falta el ancla o las zonas no dan
resultados, `RoiFallback` permite buscar en el cuadro entero. Cuando falta
uno de los dos códigos de una placa con parte definida, amplía la zona
pendiente un 25 %, 50 % y 100 % antes de probar la foto completa.
Activa **Solo dentro de las zonas** para excluir etiquetas vecinas.

En las miniaturas se distingue: llevan `zona N ·` delante cuando la búsqueda es
dentro de una zona, y `fuera de las zonas ·` en la búsqueda de rescate.

También desde consola, para lotes sin interfaz (admite varias áreas):

```powershell
dotnet run -- --crear-receta foto.jpg 465,430,75,65 315,540,140,75 700,600,180,120 linea.receta
dotnet run -- --receta linea.receta --max 2 --fast (Get-ChildItem C:\fotos -File).FullName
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

Las miniaturas de `DataMatrixReader.Trace()` siguen el mismo recorrido que
`Read()`, incluyendo el rescate parcial, la cuadrícula y las variantes aprendidas.
Solo `Trace()` genera las imágenes explicativas de la deducción.

Mientras corre "Inspeccionar carpeta", el modelo y las zonas quedan bloqueados: el
escaneo los usa desde otro hilo, y liberarlos a mitad podía tumbar el programa.

## Probar

```powershell
dotnet run                                       # auto-test: 24 casos, exit 0 si pasa
dotnet run -- "C:\etiqueta.bmp"                  # decodifica (Thorough por defecto)
dotnet run -- --fast "C:\a.bmp" "C:\b.bmp"       # --fast | --balanced | --thorough
dotnet run -- --parte EBR80757432 --fast --diagnostico "C:\fotos\placa.bmp"
dotnet run -- --locate "C:\a.bmp"                # qué candidatos ve el nivel 5
dotnet run -- --receta linea.receta --parte EBR80757432 --fast --formato "I{fecha}-{####}-{####};MAIN;EBR80757432;1;" (Get-ChildItem C:\fotos -File).FullName
                                                 # lectura por formato (repetible; necesita --receta)
```

`--locate` es la herramienta de ajuste: si una foto no sale, dice si el problema es
que el localizador no ve el símbolo o que sí lo ve y no decodifica.

## Enlazar desde otra app

```powershell
dotnet add TuApp.csproj reference .\Ilsan.DataMatrix.csproj
```

También se puede distribuir como paquete NuGet local para `net10.0-windows`.
El paquete excluye la consola, la interfaz y las pruebas. Mantiene las
dependencias de OpenCV, ZXing-C++ y DataMatrix.NetCore.

```powershell
dotnet pack -c Release -p:LibraryOnly=true -p:PackageVersion=1.1.0 -o .\bin\Library\Release
dotnet add TuApp.csproj package Ilsan.DataMatrix --version 1.1.0 --source .\bin\Library\Release --no-restore
dotnet restore TuApp.csproj --source .\bin\Library\Release --source https://api.nuget.org/v3/index.json
```

## Límites conocidos

- Un desenfoque intenso puede borrar las diferencias entre candidatos. Los
  resultados de un lote no garantizan la misma recuperación con otras placas.
- Las regex de `CodePatterns` están puestas a ojo — ajustarlas contra etiquetas
  reales antes de producción.
- No captura de cámara, no ROI interactivo, no deduplicado temporal, no logging.
  La librería recibe imágenes y devuelve códigos.
