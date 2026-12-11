using System.Diagnostics;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using Point = OpenCvSharp.Point;

namespace Ilsan.DataMatrix.Inspector;

/// <summary>
/// Inspector visual: abre una carpeta, decodifica cada foto y muestra la escalera
/// de restauracion paso a paso, marcando cual variante logro leer el codigo.
/// Sirve para ajustar en campo sin adivinar.
/// </summary>
public class MainForm : Form
{
    private readonly ListView _files = new();
    private readonly PictureBox _preview = new();
    private readonly FlowLayoutPanel _steps = new();
    private readonly ComboBox _effort = new();
    private readonly Label _status = new();
    private readonly TextBox _detail = new();
    private readonly Button _scanAll = new();
    private readonly ProgressBar _progress = new();

    private readonly Button _markOrigin = new();
    private readonly Button _markArea = new();
    private readonly Button _saveRecipe = new();
    private readonly Button _loadRecipe = new();
    private readonly CheckBox _useRecipe = new();
    private readonly Button _clearAreas = new();
    private readonly CheckBox _strict = new();

    private readonly ComboBox _speed = new();
    private readonly NumericUpDown _maxCodes = new();

    private string? _folder;
    private CancellationTokenSource? _scan;
    private CancellationTokenSource? _live;   // trace en vivo de la foto actual

    // Receta: ancla + area relativa. Ver Fiducial en la libreria.
    private Fiducial? _fiducial;
    private Rect? _pendingOrigin;                    // origen marcado, esperando areas
    private readonly List<Rect> _pendingAreas = new();  // se acumulan, no se reemplazan
    private Mat? _currentImage;        // foto mostrada, en coords de imagen
    private enum Marking { None, Origin, Area }
    private Marking _marking = Marking.None;
    private System.Drawing.Point _dragFrom;
    private Rectangle _dragBox;        // en coordenadas del PictureBox

    // Zoom/paneo de la vista. La imagen se pinta a mano en vez de dejarsela al
    // PictureBox, porque hay que poder mapear coordenadas con el zoom aplicado.
    private Bitmap? _shown;
    private double _zoom = 1.0;
    private System.Drawing.Point _pan;
    private System.Drawing.Point _panFrom;
    private bool _panning;
    private readonly Button _stop = new();
    private readonly Button _resetZoom = new();

    // Uno para todas las miniaturas. Antes cada una creaba su ToolTip, que es una
    // ventana nativa que nadie liberaba: una fuga de handles por paso.
    private readonly ToolTip _tips = new();
    private int _showTicket;   // la ultima foto pedida; las lecturas viejas se descartan

    /// <param name="folder">Carpeta a abrir al arrancar (opcional): arrastrar una carpeta sobre el .exe.</param>
    public MainForm(string? folder = null)
    {
        if (folder is not null && Directory.Exists(folder))
            Shown += (_, _) => LoadFolder(folder);

        Text = "Inspector Data Matrix";
        Width = 1400;
        Height = 900;
        StartPosition = FormStartPosition.CenterScreen;

        var open = new Button { Text = "Abrir carpeta...", Width = 130, Dock = DockStyle.Left };
        open.Click += (_, _) => PickFolder();

        _effort.DropDownStyle = ComboBoxStyle.DropDownList;
        _effort.Items.AddRange(new object[] { Effort.Fast, Effort.Balanced, Effort.Thorough });
        _effort.SelectedIndex = 0;
        _effort.Width = 110;
        _effort.Dock = DockStyle.Left;
        _effort.SelectedIndexChanged += (_, _) => ShowSelected();

        _scanAll.Text = "Escanear carpeta";
        _scanAll.Width = 140;
        _scanAll.Dock = DockStyle.Left;
        _scanAll.Click += (_, _) => ToggleScan();

        _progress.Dock = DockStyle.Left;
        _progress.Width = 220;

        _speed.DropDownStyle = ComboBoxStyle.DropDownList;
        _speed.Items.AddRange(new object[] { "Ritmo: rapido", "Ritmo: normal", "Ritmo: lento" });
        _speed.SelectedIndex = 1;
        _speed.Width = 115;
        _speed.Dock = DockStyle.Left;

        // Cuantos codigos se esperan: en cuanto los junta, para.
        _maxCodes.Minimum = 1;
        _maxCodes.Maximum = 20;
        _maxCodes.Value = 2;            // SERIAL + TRAZA por placa
        _maxCodes.Width = 45;
        _maxCodes.Dock = DockStyle.Left;
        _maxCodes.ValueChanged += (_, _) => ShowSelected();
        var maxLabel = new Label { Text = "Codigos a leer:", Dock = DockStyle.Left, Width = 90, TextAlign = ContentAlignment.MiddleRight };

        var bar = new Panel { Dock = DockStyle.Top, Height = 32 };
        // Dock=Left apila en orden inverso al de inserción.
        bar.Controls.AddRange(new Control[] { _progress, _scanAll, _speed, _maxCodes, maxLabel, _effort, open });

        // --- receta: origen + area relativa ---
        _markOrigin.Text = "1. Marcar origen";
        _markOrigin.Width = 120;
        _markOrigin.Dock = DockStyle.Left;
        _markOrigin.Click += (_, _) => StartMarking(Marking.Origin);

        _markArea.Text = "2. Anadir area";
        _markArea.Width = 110;
        _markArea.Dock = DockStyle.Left;
        _markArea.Enabled = false;
        _markArea.Click += (_, _) => StartMarking(Marking.Area);

        _clearAreas.Text = "Limpiar";
        _clearAreas.Width = 70;
        _clearAreas.Dock = DockStyle.Left;
        _clearAreas.Click += (_, _) => ResetRecipe();

        _useRecipe.Text = "Usar receta";
        _useRecipe.Width = 95;
        _useRecipe.Dock = DockStyle.Left;
        _useRecipe.Checked = true;
        _useRecipe.Enabled = false;
        _useRecipe.CheckedChanged += (_, _) => ShowSelected();

        _saveRecipe.Text = "Guardar";
        _saveRecipe.Width = 75;
        _saveRecipe.Dock = DockStyle.Left;
        _saveRecipe.Enabled = false;
        _saveRecipe.Click += (_, _) => SaveRecipe();

        _loadRecipe.Text = "Cargar";
        _loadRecipe.Width = 75;
        _loadRecipe.Dock = DockStyle.Left;
        _loadRecipe.Click += (_, _) => LoadRecipe();

        // Sin esto, si el ancla falla o la zona no da nada, se busca en toda la
        // imagen — que sube la tasa pero confunde al ajustar la receta.
        _strict.Text = "Solo dentro de las zonas";
        _strict.Width = 165;
        _strict.Dock = DockStyle.Left;
        _strict.CheckedChanged += (_, _) => ShowSelected();

        var recipeBar = new Panel { Dock = DockStyle.Top, Height = 32 };
        recipeBar.Controls.AddRange(new Control[] { _loadRecipe, _saveRecipe, _strict, _useRecipe, _resetZoom, _stop, _clearAreas, _markArea, _markOrigin });

        _resetZoom.Text = "Reiniciar zoom";
        _resetZoom.Width = 110;
        _resetZoom.Dock = DockStyle.Left;
        _resetZoom.Click += (_, _) => ResetView();

        _stop.Text = "Detener escalera";
        _stop.Width = 120;
        _stop.Dock = DockStyle.Left;
        _stop.Enabled = false;
        _stop.Click += (_, _) => StopLadder("escalera detenida");

        _preview.MouseDown += PreviewMouseDown;
        _preview.MouseMove += PreviewMouseMove;
        _preview.MouseUp += PreviewMouseUp;
        _preview.Paint += PreviewPaint;
        _preview.MouseWheel += PreviewWheel;
        _preview.MouseDoubleClick += (_, _) => ResetView();
        _preview.Resize += (_, _) => _preview.Invalidate();

        _files.View = View.Details;
        _files.FullRowSelect = true;
        _files.HideSelection = false;
        _files.Dock = DockStyle.Fill;
        _files.Columns.Add("Archivo", 260);
        _files.Columns.Add("Lectura", 230);
        _files.Columns.Add("Variante", 150);
        _files.Columns.Add("ms", 55);
        _files.SelectedIndexChanged += (_, _) => ShowSelected();

        _preview.Dock = DockStyle.Fill;
        _preview.SizeMode = PictureBoxSizeMode.Zoom;
        _preview.BackColor = Color.FromArgb(30, 30, 30);

        _steps.Dock = DockStyle.Fill;
        _steps.AutoScroll = true;
        _steps.BackColor = Color.FromArgb(24, 24, 24);
        _steps.WrapContents = true;

        _detail.Dock = DockStyle.Fill;
        _detail.Multiline = true;
        _detail.ReadOnly = true;
        _detail.ScrollBars = ScrollBars.Vertical;
        _detail.Font = new Font(FontFamily.GenericMonospace, 8.5f);

        _status.Dock = DockStyle.Bottom;
        _status.Height = 22;
        _status.Text = "Abre una carpeta con imagenes.";

        // Minimos para que arrastrar un separador no colapse un panel y parezca
        // que la ventana se rompio.
        // Ni SplitterDistance ni los MinSize se fijan aqui: los setters validan
        // contra el tamaño actual, que todavia es el de por defecto (150 px), y
        // lanzan. Todo eso va en Shown, cuando la ventana ya mide lo que mide.
        var right = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        right.Panel1.Controls.Add(_preview);
        right.Panel2.Controls.Add(_steps);
        right.Panel2.Controls.Add(new Label { Dock = DockStyle.Top, Height = 20, Text = "  Escalera de restauracion — verde = esta variante lo leyo" });

        var left = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        left.Panel1.Controls.Add(_files);
        left.Panel2.Controls.Add(_detail);

        var main = new SplitContainer { Dock = DockStyle.Fill };
        main.Panel1.Controls.Add(left);
        main.Panel2.Controls.Add(right);

        Controls.Add(main);
        Controls.Add(_status);
        Controls.Add(recipeBar);
        Controls.Add(bar);

        // Los SplitContainer ignoran SplitterDistance hasta tener tamaño real.
        Shown += (_, _) =>
        {
            // Reparto inicial + minimos para que arrastrar un separador no colapse
            // un panel. Si la ventana viniera muy chica los setters lanzan: mejor
            // un reparto feo que una ventana que no abre.
            try
            {
                main.SplitterDistance = 560;
                left.SplitterDistance = 520;
                right.SplitterDistance = 420;
                main.Panel1MinSize = 260; main.Panel2MinSize = 320;
                left.Panel1MinSize = 180; left.Panel2MinSize = 100;
                right.Panel1MinSize = 200; right.Panel2MinSize = 160;
            }
            catch (InvalidOperationException) { }
            catch (ArgumentException) { }
        };
    }

    private ReaderOptions Options(IReadOnlyList<Rect>? rois = null) => new()
    {
        Effort = (Effort)_effort.SelectedItem!,
        MaxCodes = (int)_maxCodes.Value,
        RequirePatternMatch = false,   // inspeccionando interesa ver TODO lo que hay
        Rois = rois ?? Array.Empty<Rect>(),
        RoiFallback = !_strict.Checked,
    };

    // ---------- receta: marcar origen y area con el raton ----------

    private void StartMarking(Marking what)
    {
        if (_currentImage is null)
        {
            _status.Text = "Selecciona primero una imagen.";
            return;
        }
        // Marcar tiene prioridad sobre seguir mirando la escalera: si te has
        // equivocado de zona, tienes que poder rehacerla sin esperar.
        StopLadder(null);
        _marking = what;
        _preview.Cursor = Cursors.Cross;
        _status.Text = what == Marking.Origin
            ? "Arrastra sobre un detalle que SIEMPRE este y siempre igual (conector, componente, serigrafia)."
            : "Arrastra sobre la zona donde vive el codigo.";
    }

    private void PreviewMouseDown(object? sender, MouseEventArgs e)
    {
        _preview.Focus();   // sin foco la rueda no llega al control
        // Ctrl+arrastrar mueve, igual que el boton derecho. Ctrl tiene prioridad
        // sobre el marcado: asi se puede encuadrar sin salir del modo marcar.
        if (e.Button == MouseButtons.Right || (e.Button == MouseButtons.Left && ModifierKeys.HasFlag(Keys.Control)))
        {
            _panning = true;
            _panFrom = e.Location;
            _preview.Cursor = Cursors.SizeAll;
            return;
        }
        if (_marking == Marking.None)
            return;
        _dragFrom = e.Location;
        _dragBox = new Rectangle(e.X, e.Y, 0, 0);
    }

    private void PreviewMouseMove(object? sender, MouseEventArgs e)
    {
        if (_panning)
        {
            _pan.X += e.X - _panFrom.X;
            _pan.Y += e.Y - _panFrom.Y;
            _panFrom = e.Location;
            ClampPan();
            _preview.Invalidate();
            return;
        }
        if (_marking == Marking.None || e.Button != MouseButtons.Left)
            return;
        _dragBox = Rectangle.FromLTRB(
            Math.Min(_dragFrom.X, e.X), Math.Min(_dragFrom.Y, e.Y),
            Math.Max(_dragFrom.X, e.X), Math.Max(_dragFrom.Y, e.Y));
        _preview.Invalidate();
    }

    private void PreviewMouseUp(object? sender, MouseEventArgs e)
    {
        if (_panning)
        {
            _panning = false;
            _preview.Cursor = _marking == Marking.None ? Cursors.Default : Cursors.Cross;
            return;
        }
        if (_marking == Marking.None || _currentImage is null)
            return;

        var rect = ToImageRect(_dragBox);
        _dragBox = Rectangle.Empty;
        _preview.Cursor = Cursors.Default;
        var what = _marking;
        _marking = Marking.None;
        _preview.Invalidate();

        if (rect.Width < 8 || rect.Height < 8)
        {
            _status.Text = "Rectangulo demasiado chico, vuelve a intentarlo.";
            return;
        }

        if (what == Marking.Origin)
        {
            _pendingOrigin = rect;
            _pendingAreas.Clear();
            _markArea.Enabled = true;
            _status.Text = $"Origen: {rect.Width}x{rect.Height} en ({rect.X},{rect.Y}). Ahora anade una o mas areas.";
            return;
        }

        if (_pendingOrigin is null)
        {
            _status.Text = "Marca primero el origen.";
            return;
        }

        // Las areas se acumulan: los codigos de una placa suelen estar separados.
        _pendingAreas.Add(rect);
        _fiducial?.Dispose();
        _fiducial = new Fiducial(_currentImage, _pendingOrigin.Value, _pendingAreas);
        _useRecipe.Enabled = true;
        _useRecipe.Checked = true;
        _saveRecipe.Enabled = true;
        _status.Text = $"Receta con {_pendingAreas.Count} area(s). \"2. Anadir area\" para otra, o selecciona una foto para probarla.";
        ShowSelected();
    }

    private void ResetRecipe()
    {
        _fiducial?.Dispose();
        _fiducial = null;
        _pendingOrigin = null;
        _pendingAreas.Clear();
        _markArea.Enabled = false;
        _saveRecipe.Enabled = false;
        _useRecipe.Enabled = false;
        _status.Text = "Receta borrada: se busca en toda la imagen.";
        _preview.Invalidate();
        ShowSelected();
    }

    private Rect ToImageRect(Rectangle box)
    {
        if (_shown is null || box.Width == 0)
            return new Rect(0, 0, 0, 0);

        var drawn = DrawnBounds();
        double scale = (double)_shown.Width / drawn.Width;
        int x = (int)Math.Round((box.X - drawn.X) * scale);
        int y = (int)Math.Round((box.Y - drawn.Y) * scale);
        int w = (int)Math.Round(box.Width * scale);
        int h = (int)Math.Round(box.Height * scale);

        return new Rect(x, y, w, h).Intersect(new Rect(0, 0, _shown.Width, _shown.Height));
    }

    /// <summary>Rectangulo del control donde se pinta la imagen, con zoom y paneo.</summary>
    private Rectangle DrawnBounds()
    {
        var img = _shown!;
        double fit = Math.Min((double)_preview.Width / img.Width, (double)_preview.Height / img.Height);
        double scale = fit * _zoom;
        int w = (int)(img.Width * scale);
        int h = (int)(img.Height * scale);
        return new Rectangle((_preview.Width - w) / 2 + _pan.X, (_preview.Height - h) / 2 + _pan.Y, w, h);
    }

    private Rectangle ToControlRect(Rect r)
    {
        var drawn = DrawnBounds();
        double scale = (double)drawn.Width / _shown!.Width;
        return new Rectangle(
            drawn.X + (int)(r.X * scale), drawn.Y + (int)(r.Y * scale),
            (int)(r.Width * scale), (int)(r.Height * scale));
    }

    /// <summary>Rueda = zoom centrado en el cursor, para no perder de vista lo que miras.</summary>
    private void PreviewWheel(object? sender, MouseEventArgs e)
    {
        if (_shown is null)
            return;
        var before = DrawnBounds();
        double old = _zoom;
        _zoom = Math.Clamp(_zoom * (e.Delta > 0 ? 1.25 : 1 / 1.25), 1.0, 40.0);
        if (Math.Abs(_zoom - old) < 1e-9)
            return;

        // Mantener bajo el cursor el mismo punto de la imagen.
        double fx = before.Width > 0 ? (e.X - before.X) / (double)before.Width : 0.5;
        double fy = before.Height > 0 ? (e.Y - before.Y) / (double)before.Height : 0.5;
        var after = DrawnBounds();
        _pan.X += (int)(e.X - (after.X + fx * after.Width));
        _pan.Y += (int)(e.Y - (after.Y + fy * after.Height));
        ClampPan();

        _status.Text = $"zoom {_zoom:0.#}x — Ctrl+arrastrar o boton derecho para mover, doble clic o \"Reiniciar zoom\" para volver";
        _preview.Invalidate();
    }

    private void ResetView()
    {
        _zoom = 1.0;
        _pan = System.Drawing.Point.Empty;
        _status.Text = "Zoom reiniciado.";
        _preview.Invalidate();
    }

    /// <summary>
    /// Impide que la imagen se vaya fuera del panel. Sin esto, un arrastre largo
    /// la deja fuera de la vista y parece que la ventana se rompio.
    /// </summary>
    private void ClampPan()
    {
        if (_shown is null)
        {
            _pan = System.Drawing.Point.Empty;
            return;
        }
        double fit = Math.Min((double)_preview.Width / _shown.Width, (double)_preview.Height / _shown.Height);
        int w = (int)(_shown.Width * fit * _zoom);
        int h = (int)(_shown.Height * fit * _zoom);
        // Se permite sacarla como mucho hasta dejar un cuarto del panel visible.
        int maxX = Math.Max(0, (w - _preview.Width) / 2) + _preview.Width / 4;
        int maxY = Math.Max(0, (h - _preview.Height) / 2) + _preview.Height / 4;
        _pan.X = Math.Clamp(_pan.X, -maxX, maxX);
        _pan.Y = Math.Clamp(_pan.Y, -maxY, maxY);
    }

    private void PreviewPaint(object? sender, PaintEventArgs e)
    {
        if (_shown is null)
            return;

        // Con zoom alto interesa ver el pixel, no una interpolacion inventada.
        e.Graphics.InterpolationMode = _zoom > 2.5
            ? System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor
            : System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        e.Graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        e.Graphics.DrawImage(_shown, DrawnBounds());

        if (_fiducial is not null && _useRecipe.Checked && _currentImage is not null)
        {
            var anchor = _fiducial.LocateAnchor(_currentImage);
            if (anchor is not null)
                using (var pen = new Pen(Color.DeepSkyBlue, 2))
                    e.Graphics.DrawRectangle(pen, ToControlRect(anchor.Value));

            using var areaPen = new Pen(Color.Gold, 2) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash };
            using var brush = new SolidBrush(Color.Gold);
            int n = 0;
            foreach (var area in _fiducial.Locate(_currentImage, out _))
            {
                var box = ToControlRect(area);
                e.Graphics.DrawRectangle(areaPen, box);
                e.Graphics.DrawString((++n).ToString(), Font, brush, box.X + 3, box.Y + 3);
            }
        }

        if (_dragBox.Width > 0)
            using (var pen = new Pen(_marking == Marking.Origin ? Color.DeepSkyBlue : Color.Gold, 2))
                e.Graphics.DrawRectangle(pen, _dragBox);
    }

    private void SaveRecipe()
    {
        if (_fiducial is null)
            return;
        using var dialog = new SaveFileDialog { Filter = "Receta (*.receta)|*.receta", FileName = "codigo.receta" };
        if (dialog.ShowDialog() != DialogResult.OK)
            return;
        _fiducial.Save(dialog.FileName);
        _status.Text = $"Receta guardada en {dialog.FileName}";
    }

    private void LoadRecipe()
    {
        using var dialog = new OpenFileDialog { Filter = "Receta (*.receta)|*.receta" };
        if (dialog.ShowDialog() != DialogResult.OK)
            return;
        try
        {
            _fiducial?.Dispose();
            _fiducial = Fiducial.Load(dialog.FileName);
            _useRecipe.Enabled = true;
            _useRecipe.Checked = true;
            _saveRecipe.Enabled = true;
            _status.Text = $"Receta cargada: {_fiducial.SearchAreas.Count} area(s)";
            ShowSelected();
        }
        catch (Exception ex)
        {
            _status.Text = $"No se pudo cargar: {ex.Message}";
        }
    }

    /// <summary>Zonas que tocan para esta foto, segun la receta activa.</summary>
    private IReadOnlyList<Rect>? RecipeRois(Mat image, out string note)
    {
        note = "";
        if (_fiducial is null || !_useRecipe.Checked)
            return null;

        var areas = _fiducial.Locate(image, out double score);
        if (areas.Count == 0)
        {
            note = _strict.Checked
                ? $"ANCLA NO ENCONTRADA (correlacion {score:0.00} < {_fiducial.MinScore:0.00}) — con \"solo zonas\" no se lee nada"
                : $"ANCLA NO ENCONTRADA (correlacion {score:0.00} < {_fiducial.MinScore:0.00}) — se busca en TODA la imagen";
            // En estricto se devuelve una zona vacia: asi no se lee fuera.
            return _strict.Checked ? new[] { new Rect(0, 0, 1, 1) } : null;
        }
        note = $"ancla {score:0.00} — {areas.Count} zona(s): " + string.Join(", ", areas.Select(a => $"{a.Width}x{a.Height} en ({a.X},{a.Y})"));
        return areas;
    }

    private void PickFolder()
    {
        using var dialog = new FolderBrowserDialog { Description = "Carpeta con imagenes (busca tambien en subcarpetas)" };
        if (dialog.ShowDialog() != DialogResult.OK)
            return;
        LoadFolder(dialog.SelectedPath);
    }

    private void LoadFolder(string folder)
    {
        _folder = folder;
        _files.Items.Clear();
        var found = Directory.EnumerateFiles(_folder, "*.*", SearchOption.AllDirectories)
            .Where(IsImage)
            .OrderBy(p => p)
            .ToList();

        foreach (string path in found)
        {
            var item = new ListViewItem(Path.GetFileName(path)) { Tag = path };
            item.SubItems.Add("");
            item.SubItems.Add("");
            item.SubItems.Add("");
            _files.Items.Add(item);
        }
        _status.Text = $"{found.Count} imagenes en {_folder}";
    }

    private static bool IsImage(string path)
    {
        string e = Path.GetExtension(path).ToLowerInvariant();
        return e is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".tif" or ".tiff";
    }

    // ---------- una imagen: lectura + escalera visible ----------

    /// <summary>
    /// Lee la foto seleccionada. Decodificar y leer van fuera del hilo de UI: en
    /// Fast son ~1 s y en Thorough sobre un BMP 4K varios, y con la ventana
    /// congelada ese rato no respondia nada (ni "Detener" del escaneo).
    /// </summary>
    private async void ShowSelected()
    {
        if (_files.SelectedItems.Count == 0)
            return;
        var row = _files.SelectedItems[0];
        string path = (string)row.Tag!;
        int ticket = ++_showTicket;   // si mientras tanto se elige otra, esta se descarta

        StopLadder(null);   // la escalera de la foto anterior ya no interesa
        Cursor = Cursors.AppStarting;
        _status.Text = $"leyendo {Path.GetFileName(path)}...";
        try
        {
            using var image = await Task.Run(() => Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color));
            if (ticket != _showTicket)
                return;
            if (image.Empty())
            {
                _status.Text = $"No se pudo decodificar {Path.GetFileName(path)}";
                return;
            }

            _currentImage?.Dispose();
            _currentImage = image.Clone();

            // La receta y las opciones se resuelven aqui, en el hilo de UI: _fiducial
            // solo se toca desde este hilo (y desde el escaneo, ver LockRecipe).
            var roi = RecipeRois(image, out string recipeNote);
            var options = Options(roi);
            var watch = Stopwatch.StartNew();
            var (results, lastStage) = await Task.Run(() =>
            {
                using var reader = new DataMatrixReader(options);
                return (reader.Read(image), reader.LastStage);
            });
            watch.Stop();
            if (ticket != _showTicket)
                return;

            _shown?.Dispose();
            _shown = Annotate(image, results);
            ClampPan();   // la foto nueva puede tener otro tamaño que la anterior

            _detail.Text = string.Join(Environment.NewLine,
                new[] { $"{Path.GetFileName(path)}  {image.Width}x{image.Height}",
                        $"{results.Count} codigo(s) en {watch.ElapsedMilliseconds} ms, variante ganadora: {lastStage}",
                        recipeNote.Length > 0 ? "receta: " + recipeNote : "receta: no", "" }
                .Concat(results.Select(r => $"[{r.PatternName ?? "sin patron"}] {r.Format}\r\n  {r.Text}\r\n  via {r.Stage}")));

            row.SubItems[1].Text = results.Count > 0 ? results[0].Text : "sin detecciones";
            row.SubItems[2].Text = lastStage;
            row.SubItems[3].Text = watch.ElapsedMilliseconds.ToString();
            row.BackColor = results.Count > 0 ? Color.FromArgb(225, 245, 225) : Color.FromArgb(250, 225, 225);

            _preview.Invalidate();   // repinta ancla y area encima de la foto
            ShowLadderLive(image, options);
        }
        catch (Exception ex)
        {
            if (ticket == _showTicket)
                _status.Text = $"Error: {ex.Message}";
        }
        finally
        {
            if (ticket == _showTicket)
                Cursor = Cursors.Default;
        }
    }

    /// <summary>Dibuja el recuadro de cada codigo leido sobre la foto original.</summary>
    private static Bitmap Annotate(Mat image, IReadOnlyList<CodeResult> results)
    {
        using var canvas = image.Clone();
        foreach (var r in results)
        {
            for (int i = 0; i < r.Corners.Length; i++)
                Cv2.Line(canvas, r.Corners[i], r.Corners[(i + 1) % r.Corners.Length], Scalar.LimeGreen, 3);

            var top = new Point(r.Corners.Min(p => p.X), r.Corners.Min(p => p.Y) - 10);
            Cv2.PutText(canvas, r.Text, top, HersheyFonts.HersheySimplex, 0.8, Scalar.LimeGreen, 2);
        }
        return BitmapConverter.ToBitmap(canvas);
    }

    /// <summary>
    /// Muestra la escalera EN VIVO: cada variante aparece en cuanto se calcula, no
    /// al final. Es la diferencia entre ver el resultado y ver el proceso.
    /// </summary>
    /// <summary>Corta la escalera en curso. Se llama al marcar zonas y desde "Detener".</summary>
    private void StopLadder(string? note)
    {
        _live?.Cancel();
        _live = null;
        _stop.Enabled = false;
        if (note is not null)
            _status.Text = note;
    }

    private void ShowLadderLive(Mat image, ReaderOptions options)
    {
        _live?.Cancel();
        var cts = new CancellationTokenSource();
        _live = cts;
        _stop.Enabled = true;

        ClearSteps();

        // El trace corre en otro hilo y la Mat de cada paso solo vale hasta la
        // siguiente iteracion: la miniatura se saca ahi mismo, no despues.
        var copy = image.Clone();
        int delay = _speed.SelectedIndex switch { 0 => 0, 1 => 90, _ => 300 };

        _ = Task.Run(() =>
        {
            try
            {
                using var tracer = new DataMatrixReader(options);
                int n = 0;
                foreach (var step in tracer.Trace(copy))
                {
                    if (cts.IsCancellationRequested)
                        return;
                    n++;
                    var thumb = Thumbnail(step.Image, 150);
                    string label = step.Label;
                    string? text = step.Text;
                    int index = n;

                    try
                    {
                        _steps.BeginInvoke(() => AddTile(thumb, label, text, index, cts));
                    }
                    catch (InvalidOperationException)
                    {
                        return;   // ventana cerrandose
                    }

                    if (delay > 0)
                        Thread.Sleep(delay);
                }
            }
            finally
            {
                copy.Dispose();
                try { _steps.BeginInvoke(() => { if (_live == cts) StopLadder(null); }); }
                catch (InvalidOperationException) { /* ventana cerrandose */ }
            }
        }, cts.Token);
    }

    /// <summary>PictureBox.Dispose() NO libera su Image; con cientos de pasos eso es una fuga.</summary>
    private void ClearSteps()
    {
        // Primero se quitan TODAS de golpe (Clear suspende el layout) y despues se
        // liberan. Liberarlas una a una desde dentro del panel recolocaba todas las
        // restantes en cada paso, O(n²): medido, 73 s de ventana congelada al
        // cambiar de foto con ~650 miniaturas — por eso "Detener" no respondia.
        // Y el foreach sobre la misma coleccion que Dispose va vaciando se saltaba
        // la mitad: quedaban vivas, con sus handles, para siempre.
        var tiles = _steps.Controls.Cast<Control>().ToArray();
        _steps.Controls.Clear();
        _tips.RemoveAll();
        foreach (var tile in tiles)
        {
            foreach (Control child in tile.Controls)
                if (child is PictureBox { Image: { } bmp })
                    bmp.Dispose();
            tile.Dispose();
        }
    }

    private void AddTile(Bitmap thumb, string label, string? text, int index, CancellationTokenSource cts)
    {
        if (cts.IsCancellationRequested || _live != cts)
        {
            thumb.Dispose();
            return;   // llego tarde: ya hay otra imagen seleccionada
        }

        bool hit = text is not null;
        var box = new PictureBox
        {
            Width = 150,
            Height = 150,
            SizeMode = PictureBoxSizeMode.Zoom,
            Image = thumb,
            BackColor = Color.Black,
        };
        var caption = new Label
        {
            Text = (hit ? "LEIDO  " : $"{index}. ") + label,
            Dock = DockStyle.Bottom,
            Height = 30,
            ForeColor = hit ? Color.Black : Color.Gainsboro,
            BackColor = hit ? Color.LimeGreen : Color.FromArgb(40, 40, 40),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        var tile = new Panel
        {
            Width = 156,
            Height = 186,
            BackColor = hit ? Color.LimeGreen : Color.FromArgb(60, 60, 60),
            Padding = new Padding(3),
        };
        tile.Controls.Add(box);
        tile.Controls.Add(caption);
        _tips.SetToolTip(box, hit ? $"{label}\n=> {text}" : label);

        _steps.Controls.Add(tile);
        _steps.ScrollControlIntoView(tile);   // seguir el avance sin tocar la barra
        _status.Text = hit ? $"paso {index}: {label} — LEIDO {text}" : $"paso {index}: {label}";
    }

    /// <summary>Miniatura: la variante puede ser 4K, no se puede mostrar entera.</summary>
    private static Bitmap Thumbnail(Mat source, int maxSide)
    {
        double scale = (double)maxSide / Math.Max(source.Width, source.Height);
        using var small = new Mat();
        if (scale < 1.0)
            Cv2.Resize(source, small, new OpenCvSharp.Size(0, 0), scale, scale, InterpolationFlags.Area);
        else
            source.CopyTo(small);
        return BitmapConverter.ToBitmap(small);
    }

    // ---------- carpeta completa ----------

    private void ToggleScan()
    {
        if (_scan is not null)
        {
            // Para al terminar la foto en curso (Read no se puede cortar a medias):
            // en Thorough sobre un BMP 4K son segundos. Que se vea que el clic llego.
            _scan.Cancel();
            _scanAll.Text = "Deteniendo...";
            _scanAll.Enabled = false;
            return;
        }
        if (_files.Items.Count == 0)
            return;

        _scan = new CancellationTokenSource();
        _scanAll.Text = "Detener";
        LockRecipe(true);
        _ = ScanAll(_scan.Token);
    }

    /// <summary>
    /// El escaneo usa _fiducial desde otro hilo. Anadir area, Limpiar y Cargar lo
    /// liberan, y liberar una Mat nativa mientras MatchTemplate la lee no lanza:
    /// tumba el proceso. Mientras dura el escaneo, la receta no se toca.
    /// </summary>
    private void LockRecipe(bool locked)
    {
        if (locked)
        {
            _marking = Marking.None;   // un marcado a medias tambien acabaria en Dispose
            _preview.Cursor = Cursors.Default;
        }
        _markOrigin.Enabled = _clearAreas.Enabled = _loadRecipe.Enabled = !locked;
        _markArea.Enabled = !locked && _pendingOrigin is not null;
    }

    private async Task ScanAll(CancellationToken token)
    {
        var paths = _files.Items.Cast<ListViewItem>().Select(i => (Item: i, Path: (string)i.Tag!)).ToList();
        var effort = (Effort)_effort.SelectedItem!;
        int maxCodes = (int)_maxCodes.Value;
        // La receta se aplica por foto: el ancla se busca en cada una, que es el
        // punto — que el area siga a la placa aunque venga corrida.
        var fiducial = _useRecipe.Checked ? _fiducial : null;
        bool strict = _strict.Checked;
        _progress.Maximum = paths.Count;
        _progress.Value = 0;

        int hits = 0, done = 0;
        var watch = Stopwatch.StartNew();

        try
        {
            await Task.Run(() =>
            {
                foreach (var (item, path) in paths)
                {
                    if (token.IsCancellationRequested)
                        break;

                    string text, stage;
                    long ms;
                    try
                    {
                        var started = Stopwatch.StartNew();
                        using var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
                        IReadOnlyList<Rect> rois = Array.Empty<Rect>();
                        if (fiducial is not null)
                        {
                            // Sin lock: Locate solo lee la plantilla, y LockRecipe
                            // impide liberarla mientras dura el escaneo.
                            rois = fiducial.Locate(image, out _);
                            // Estricto y sin ancla: zona vacia, no se lee fuera.
                            if (rois.Count == 0 && strict)
                                rois = new[] { new Rect(0, 0, 1, 1) };
                        }

                        using var reader = new DataMatrixReader(new ReaderOptions
                        {
                            Effort = effort,
                            MaxCodes = maxCodes,
                            RequirePatternMatch = false,
                            Rois = rois,
                            RoiFallback = !strict,
                        });
                        var results = reader.Read(image);
                        started.Stop();
                        ms = started.ElapsedMilliseconds;
                        stage = reader.LastStage;
                        text = results.Count > 0 ? string.Join(" | ", results.Select(r => r.Text)) : "sin detecciones";
                        if (results.Count > 0) hits++;
                    }
                    catch (Exception ex)
                    {
                        text = "ERROR: " + ex.Message;
                        stage = "-";
                        ms = 0;
                    }

                    done++;
                    bool ok = !text.StartsWith("sin") && !text.StartsWith("ERROR");
                    int localDone = done, localHits = hits;
                    _files.BeginInvoke(() =>
                    {
                        item.SubItems[1].Text = text;
                        item.SubItems[2].Text = stage;
                        item.SubItems[3].Text = ms.ToString();
                        item.BackColor = ok ? Color.FromArgb(225, 245, 225) : Color.FromArgb(250, 225, 225);
                        _progress.Value = localDone;
                        _status.Text = $"{localDone}/{paths.Count} — leidas {localHits} ({100.0 * localHits / localDone:0.0}%) — {watch.Elapsed:mm\\:ss}";
                    });
                }
            }, token);
        }
        catch (OperationCanceledException)
        {
            // Cancelar es una salida normal, no un error.
        }
        finally
        {
            _scan?.Dispose();
            _scan = null;
            _scanAll.Text = "Escanear carpeta";
            _scanAll.Enabled = true;
            LockRecipe(false);
            _status.Text = $"Terminado: {hits}/{done} leidas ({(done > 0 ? 100.0 * hits / done : 0):0.0}%) en {watch.Elapsed:mm\\:ss}";
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _live?.Cancel();
        _scan?.Cancel();
        base.OnFormClosing(e);
    }

    [STAThread]
    public static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            Application.Run(new MainForm(args.FirstOrDefault()));
        }
        catch (Exception ex)
        {
            // Una WinExe sin consola se muere en silencio; dejar rastro.
            string log = Path.Combine(Path.GetTempPath(), "inspector_error.txt");
            File.WriteAllText(log, ex.ToString());
            MessageBox.Show($"{ex.Message}\n\nDetalle en {log}", "Inspector Data Matrix");
        }
    }
}
