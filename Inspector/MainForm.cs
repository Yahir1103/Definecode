using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OpenCvSharp;
using OpenCvSharp.Extensions;
using Point = OpenCvSharp.Point;
using Size = System.Drawing.Size;

namespace Ilsan.DataMatrix.Inspector;

/// <summary>
/// Inspector visual. Flujo: abrir una carpeta, elegir el modelo de la placa,
/// seleccionar una foto e Inspeccionar (F5). Seleccionar solo MUESTRA la foto:
/// leer siempre es una accion explicita. La escalera enseña cada variante que
/// prueba el lector, con la que leyo en verde.
/// </summary>
public class MainForm : Form
{
    private const string NoModel = "(sin modelo)";
    private const string StepsTitle = "  Escalera de restauración · verde para lectura directa, naranja para deducción";

    private AppSettings _settings = AppSettings.Load();

    // ---- modelo activo: como se lee (config) + donde (ancla y zonas) ----
    private ModelConfig _model = new();
    private string? _modelName;          // null = sin modelo
    private bool _dirty;                 // cambios sin guardar en el modelo
    private Fiducial? _fiducial;
    private Rect? _pendingOrigin;        // ancla recien marcada, esperando su primera zona
    private bool _zonesOn = true;        // "Usar zonas": para comparar con y sin
    private bool _switchingModel;

    // ---- fotos y resultados (siempre con la config actual: si cambia, se borran) ----
    private readonly Dictionary<string, ListViewItem> _rows = new();
    private readonly Dictionary<string, Inspection> _runs = new();
    private string? _currentPath;
    private Mat? _currentImage;
    private Bitmap? _shown;
    private Rect? _anchorBox;                                   // overlay ya calculado:
    private IReadOnlyList<Rect> _zoneBoxes = Array.Empty<Rect>();  // pintar no busca el ancla
    private int _ticket;                 // la ultima foto pedida; lo viejo se descarta
    private int _modelRevision;          // una inspección en curso ya no sirve si cambian las reglas

    private CancellationTokenSource? _scan;
    private bool _stopping;
    private CancellationTokenSource? _live;   // escalera en vivo

    // ---- marcado y vista ----
    private enum Marking { None, Origin, Area }
    private Marking _marking;
    private System.Drawing.Point _dragFrom;
    private Rectangle _dragBox;
    private double _zoom = 1.0;
    private System.Drawing.Point _pan;
    private System.Drawing.Point _panFrom;
    private bool _panning;

    // ---- controles ----
    private readonly ListView _files = new();
    private readonly PictureBox _preview = new();
    private readonly FlowLayoutPanel _steps = new();
    private readonly Label _stepsHeader = new();
    private readonly Label _verdict = new();
    private readonly TextBox _detail = new();
    private readonly ToolTip _tips = new();   // uno para todas las miniaturas: no fuga handles
    private readonly ToolStripComboBox _models = new();
    private readonly ToolStripButton _useZones = new("Usar zonas");
    private readonly ToolStripMenuItem _useZonesMenu = new("Usar zonas del modelo");
    private readonly ToolStripMenuItem _showLadderMenu = new("Mostrar escalera al inspeccionar");
    private readonly ToolStripStatusLabel _status = new();
    private readonly ToolStripStatusLabel _modelInfo = new();
    private readonly ToolStripProgressBar _progress = new();

    /// <summary>Cada boton y opcion de menu, con cuando esta disponible. RefreshUi los recorre.</summary>
    private readonly List<(ToolStripItem Item, Func<bool> When)> _rules = new();

    /// <param name="folder">Carpeta a abrir al arrancar (opcional): arrastrar una carpeta sobre el .exe.</param>
    public MainForm(string? folder = null)
    {
        Text = "Inspector Data Matrix";
        Size = new Size(1400, 900);
        MinimumSize = new Size(900, 600);
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;

        bool idle() => _scan is null;
        bool hasImage() => _currentImage is not null;

        var open = Command("Abrir carpeta…", PickFolder, idle, Keys.Control | Keys.O);
        var openFiles = Command("Abrir fotos…", PickFiles, idle);
        var inspect = Command("▶ Inspeccionar", InspectCurrent, () => idle() && hasImage(), Keys.F5,
            "Lee la foto seleccionada (F5). También: Enter o doble clic en la lista.");
        var modules = Command("Mapa de módulos", ShowModules, () => idle() && _currentPath is not null
            && _runs.TryGetValue(_currentPath, out var inspected) && inspected.Results.Any(r => r.Evidence != null), Keys.F8,
            "Explora los módulos de una deducción y compara los dos finalistas (F8).");
        var scanAll = Command("▶▶ Inspeccionar carpeta", StartScan, () => idle() && _files.Items.Count > 0, Keys.F6,
            "Lee todas las fotos de la lista (F6) y las anota en el registro.");
        var stop = Command("■ Detener", StopAll, () => (_scan is not null && !_stopping) || _live is not null,
            tip: "Detiene la carpeta o la escalera (Esc).");
        stop.Menu.ShortcutKeyDisplayString = "Esc";
        var save = Command("Guardar", () => SaveModel(asNew: false), idle, Keys.Control | Keys.S,
            "Guarda la configuración y las zonas en el modelo (Ctrl+S).");
        save.Menu.Text = "Guardar modelo";
        var saveAs = Command("Guardar como nuevo modelo…", () => SaveModel(asNew: true), idle);
        var delete = Command("Eliminar modelo…", DeleteModel, () => idle() && _modelName is not null);
        var anchor = Command("⚓ Marcar ancla", () => StartMarking(Marking.Origin), () => idle() && hasImage(),
            tip: "Arrastra sobre algo que siempre esté y siempre igual: un conector, un componente, una serigrafía.");
        var zone = Command("▭ Añadir zona", () => StartMarking(Marking.Area),
            () => idle() && hasImage() && (_pendingOrigin is not null || _fiducial is not null),
            tip: "Arrastra sobre la zona de un código. Repite para cada código.");
        var clear = Command("Borrar zonas", ClearZones, () => idle() && (_fiducial is not null || _pendingOrigin is not null));
        var import = Command("Importar receta (.receta)…", ImportRecipe, idle);
        var learn = Command("🧠 Aprender", Learn, () => idle() && _files.Items.Count > 0,
            tip: "Lee unas fotos de la lista, aprende qué filtros leen en este modelo y los prueba primero. "
                + "Mide antes y después, y tú decides si se usa.");
        learn.Menu.Text = "🧠 Aprender de las fotos…";
        var forget = Command("Olvidar lo aprendido", ForgetLearned, () => idle() && (_model.Learned.Count > 0 || _model.Profiles.Count > 0));
        var settings = Command("⚙ Configuración", OpenSettings, idle, Keys.Control | Keys.Oemcomma,
            "Esfuerzo, códigos a leer, solo zonas, registro… (Ctrl+,)");
        settings.Menu.ShortcutKeyDisplayString = "Ctrl+,";
        settings.Menu.Text = "Configuración…";

        _useZones.CheckOnClick = true;
        _useZones.Checked = true;
        _useZones.ToolTipText = "Buscar solo en las zonas del modelo. Quítalo para comparar con la foto entera.";
        _useZones.CheckedChanged += (_, _) => SetZonesOn(_useZones.Checked);
        _useZonesMenu.CheckOnClick = true;
        _useZonesMenu.Checked = true;
        _useZonesMenu.CheckedChanged += (_, _) => SetZonesOn(_useZonesMenu.Checked);
        _rules.Add((_useZones, () => idle() && _fiducial is not null));
        _rules.Add((_useZonesMenu, () => idle() && _fiducial is not null));

        _showLadderMenu.CheckOnClick = true;
        _showLadderMenu.Checked = _settings.ShowLadder;
        _showLadderMenu.CheckedChanged += (_, _) => { _settings.ShowLadder = _showLadderMenu.Checked; TrySaveSettings(); };

        // --- menu ---
        var menu = new MenuStrip();
        menu.Items.Add(MenuOf("Archivo", open.Menu, openFiles.Menu, new ToolStripSeparator(), Item("Salir", Close)));
        menu.Items.Add(MenuOf("Inspección", inspect.Menu, scanAll.Menu, stop.Menu, new ToolStripSeparator(), modules.Menu));
        menu.Items.Add(MenuOf("Modelo", save.Menu, saveAs.Menu, delete.Menu, new ToolStripSeparator(),
            anchor.Menu, zone.Menu, clear.Menu, _useZonesMenu, new ToolStripSeparator(),
            learn.Menu, forget.Menu, new ToolStripSeparator(),
            import.Menu, Item("Abrir carpeta de modelos", () => OpenInExplorer(_settings.ModelsFolder))));
        menu.Items.Add(MenuOf("Ver", Item("Reiniciar zoom", ResetView, Keys.Control | Keys.D0), _showLadderMenu,
            new ToolStripSeparator(), Item("Tasa de lectura…", ShowRates),
            Item("Abrir carpeta de registros", () => OpenInExplorer(_settings.LogFolder)),
            Item("Abrir carpeta de fotos no OK", () => OpenInExplorer(_settings.FailedFolder))));
        menu.Items.Add(MenuOf("Herramientas", settings.Menu));
        menu.Items.Add(MenuOf("Ayuda", Item("Cómo se usa", ShowHelp, Keys.F1)));
        MainMenuStrip = menu;

        // --- barra de herramientas ---
        _models.DropDownStyle = ComboBoxStyle.DropDownList;
        _models.AutoSize = false;
        _models.Width = 220;
        _models.ToolTipText = "Modelo de placa: zonas donde están los códigos + cómo leerlos.";
        _models.SelectedIndexChanged += (_, _) => ModelPicked();
        _rules.Add((_models, idle));

        inspect.Button.Font = new Font(Font, FontStyle.Bold);
        settings.Button.Alignment = ToolStripItemAlignment.Right;
        var tools = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(6, 3, 6, 3) };
        tools.Items.AddRange(new ToolStripItem[]
        {
            open.Button, new ToolStripSeparator(),
            new ToolStripLabel("Modelo:"), _models, save.Button, new ToolStripSeparator(),
            inspect.Button, scanAll.Button, stop.Button, new ToolStripSeparator(),
            anchor.Button, zone.Button, clear.Button, _useZones, new ToolStripSeparator(),
            learn.Button,modules.Button,
            settings.Button,
        });

        // --- barra de estado ---
        _status.Spring = true;
        _status.TextAlign = ContentAlignment.MiddleLeft;
        _progress.Size = new Size(200, 16);
        _progress.Visible = false;
        var statusStrip = new StatusStrip();
        statusStrip.Items.AddRange(new ToolStripItem[] { _status, _progress, _modelInfo });

        // --- lista de fotos ---
        _files.View = View.Details;
        _files.FullRowSelect = true;
        _files.HideSelection = false;
        _files.Dock = DockStyle.Fill;
        _files.Columns.Add("Archivo", 220);
        _files.Columns.Add("Resultado", 106);
        _files.Columns.Add("Nota", 50);
        _files.Columns.Add("Códigos", 220);
        _files.Columns.Add("ms", 55, HorizontalAlignment.Right);
        _files.SelectedIndexChanged += (_, _) => ShowSelected();
        _files.DoubleClick += (_, _) => InspectCurrent();
        _files.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                InspectCurrent();
                e.Handled = e.SuppressKeyPress = true;
            }
        };

        // --- resultado ---
        _verdict.Dock = DockStyle.Top;
        _verdict.Height = 52;
        _verdict.TextAlign = ContentAlignment.MiddleCenter;
        _verdict.Font = new Font(Font.FontFamily, 15f, FontStyle.Bold);
        _detail.Dock = DockStyle.Fill;
        _detail.Multiline = true;
        _detail.ReadOnly = true;
        _detail.BackColor = Color.White;
        _detail.ScrollBars = ScrollBars.Vertical;
        _detail.Font = new Font("Consolas", 10f);

        // --- vista ---
        _preview.Dock = DockStyle.Fill;
        _preview.BackColor = Color.FromArgb(30, 30, 30);
        _preview.MouseDown += PreviewMouseDown;
        _preview.MouseMove += PreviewMouseMove;
        _preview.MouseUp += PreviewMouseUp;
        _preview.Paint += PreviewPaint;
        _preview.MouseWheel += PreviewWheel;
        _preview.MouseDoubleClick += (_, _) => ResetView();
        _preview.Resize += (_, _) => _preview.Invalidate();

        // --- escalera ---
        _steps.Dock = DockStyle.Fill;
        _steps.AutoScroll = true;
        _steps.BackColor = Color.FromArgb(24, 24, 24);
        _steps.WrapContents = true;
        _stepsHeader.Dock = DockStyle.Top;
        _stepsHeader.Height = 22;
        _stepsHeader.TextAlign = ContentAlignment.MiddleLeft;
        _stepsHeader.Text = StepsTitle;

        // Ni SplitterDistance ni los MinSize se fijan aqui: los setters validan contra
        // el tamaño por defecto (150 px) y lanzan. Van en Shown.
        var left = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        left.Panel1.Controls.Add(_files);
        left.Panel2.Controls.Add(_detail);
        left.Panel2.Controls.Add(_verdict);
        var right = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        right.Panel1.Controls.Add(_preview);
        right.Panel2.Controls.Add(_steps);
        right.Panel2.Controls.Add(_stepsHeader);
        var main = new SplitContainer { Dock = DockStyle.Fill };
        main.Panel1.Controls.Add(left);
        main.Panel2.Controls.Add(right);

        // Dock: lo ultimo que se agrega queda por fuera.
        Controls.Add(main);
        Controls.Add(tools);
        Controls.Add(menu);
        Controls.Add(statusStrip);

        // Arrastrar una carpeta o fotos sobre la ventana las abre.
        foreach (Control target in new Control[] { this, _files, _preview })
        {
            target.AllowDrop = true;
            target.DragEnter += (_, e) =>
                e.Effect = _scan is null && e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
            target.DragDrop += (_, e) => DropFiles(e);
        }

        KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Escape)
                return;
            if (_marking != Marking.None)
                CancelMarking("Marcado cancelado.");
            else
                StopAll();
            e.Handled = true;
        };

        Shown += async (_, _) =>
        {
            try
            {
                main.SplitterDistance = 600;
                left.SplitterDistance = 470;
                right.SplitterDistance = 480;
                main.Panel1MinSize = 300; main.Panel2MinSize = 320;
                left.Panel1MinSize = 160; left.Panel2MinSize = 120;
                right.Panel1MinSize = 200; right.Panel2MinSize = 120;
            }
            catch (InvalidOperationException) { }
            catch (ArgumentException) { }

            ReloadModels(_settings.LastModel);
            if (_models.SelectedIndex > 0)
                LoadModel((string)_models.SelectedItem!);

            string? start = folder ?? (_settings.ReopenLastFolder ? _settings.LastFolder : null);
            if (start is not null)
                await LoadFolder(start);
            else
                _status.Text = "Abre una carpeta (Ctrl+O) o arrastra fotos a la ventana. F1 = ayuda.";
            RefreshUi();
        };

        ShowRun(null);
        RefreshUi();
    }

    // ================= comandos, menu y estado de la interfaz =================

    private (ToolStripMenuItem Menu, ToolStripButton Button) Command(
        string text, Action run, Func<bool> when, Keys keys = Keys.None, string? tip = null)
    {
        var menu = new ToolStripMenuItem(text, null, (_, _) => run()) { ShortcutKeys = keys };
        string shortcut = keys == Keys.None ? "" : $" ({new KeysConverter().ConvertToString(keys)})";
        var button = new ToolStripButton(text, null, (_, _) => run()) { ToolTipText = tip ?? text + shortcut };
        _rules.Add((menu, when));
        _rules.Add((button, when));
        return (menu, button);
    }

    private static ToolStripMenuItem MenuOf(string text, params ToolStripItem[] items)
    {
        var menu = new ToolStripMenuItem(text);
        menu.DropDownItems.AddRange(items);
        return menu;
    }

    private static ToolStripMenuItem Item(string text, Action run, Keys keys = Keys.None) =>
        new(text, null, (_, _) => run()) { ShortcutKeys = keys };

    /// <summary>Habilita cada accion segun el estado, y pone titulo y resumen del modelo.</summary>
    private void RefreshUi()
    {
        if (IsDisposed)
            return;
        foreach (var (item, when) in _rules)
            item.Enabled = when();
        Text = $"Inspector Data Matrix — {_modelName ?? "sin modelo"}{(_dirty ? " *" : "")}";
        string zones = _fiducial is not null ? $"{_fiducial.SearchAreas.Count} zona(s)"
            : _pendingOrigin is not null ? "ancla sin zonas" : "sin zonas";
        _modelInfo.Text = $"{_model.Effort} · {_model.MaxCodes} código(s)"
            + (_model.OnlyZones ? " · solo zonas" : "")
            + (_model.OnlyKnownFormats ? " · solo SERIAL/TRAZA" : "")
            + (_model.ActiveFormats().Length > 0 ? $" · por formato ({_model.ActiveFormats().Length})" : "")
            + $" · {zones}"
            + (_model.Learned.Count > 0 ? $" · aprendido ({_model.Learned.Count})" : "")
            + (_model.Profiles.Count > 0 ? $" · perfiles ({_model.Profiles.Count})" : "");
    }

    private void ShowHelp() => MessageBox.Show(this,
        "Inspeccionar\n" +
        "  1. Abre una carpeta (Ctrl+O) o arrastra fotos a la ventana.\n" +
        "  2. Elige arriba el modelo de la placa (o trabaja sin modelo).\n" +
        "  3. Selecciona una foto y pulsa ▶ Inspeccionar (F5, Enter o doble clic).\n" +
        "  4. ▶▶ Inspeccionar carpeta (F6) lee todas y las anota en el registro.\n\n" +
        "Crear un modelo\n" +
        "  1. Abre una foto de referencia.\n" +
        "  2. ⚓ Marcar ancla: arrastra sobre algo que siempre esté igual.\n" +
        "  3. ▭ Añadir zona: arrastra sobre cada código.\n" +
        "  4. ⚙ Configuración: esfuerzo, códigos a leer, solo zonas.\n" +
        "  5. Guardar (Ctrl+S) y ponle nombre, p. ej. el número de parte.\n" +
        "  6. 🧠 Aprender mide filtros y posiciones. Consulta los perfiles en Configuración.\n" +
        "  7. TRAZA muy borrosa: en ⚙ Configuración › Lectura por formato,\n" +
        "     actívala y escribe su formato, p. ej. I{fecha}-{####}-{####};MAIN;...\n" +
        "     Se deduce el texto que encaja con la foto; si ninguno destaca, no inventa.\n\n" +
        "Vista: rueda = zoom · arrastrar o botón derecho = mover · doble clic = reiniciar.\n" +
        "Esc = detener, o cancelar el marcado.\n\n" +
        "OK exige los códigos esperados. PARCIAL indica que faltan códigos y NG que no se leyó ninguno.\n" +
        "Por placa se comprueban SERIAL, TRAZA y parte. RECHAZADO indica datos incompatibles.\n" +
        "Las deducciones se validan con los datos de la foto y del modelo. PENDIENTE indica que\n" +
        "faltan datos para confirmarlas. El detalle distingue las deducciones de las lecturas directas.\n" +
        "Las notas A … F combinan contraste y dificultad. F puede indicar bajo contraste o deducción.",
        "Cómo se usa", MessageBoxButtons.OK, MessageBoxIcon.Information);

    private void OpenInExplorer(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _status.Text = $"No se pudo abrir {folder}: {ex.Message}";
        }
    }

    private void TrySaveSettings()
    {
        try { _settings.Save(); }
        catch (Exception ex) { _status.Text = $"No se pudieron guardar las preferencias: {ex.Message}"; }
    }

    // ================= configuracion =================

    private void OpenSettings()
    {
        var model = AppSettings.Clone(_model);
        var app = AppSettings.Clone(_settings);

        using var dialog = new Form
        {
            Text = "Configuración",
            Size = new Size(820, 600),
            MinimumSize = new Size(460, 400),
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
        };
        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(SettingsPage($"Modelo: {_modelName ?? "sin modelo"}", model));
        var (orderPage, order) = LadderOrderPage(model.Learned, _modelName is null ? null : ModelStore.History(_settings.ModelsFolder, _modelName));
        tabs.TabPages.Add(orderPage);
        tabs.TabPages.Add(ProfilesPage(model.Profiles));
        tabs.TabPages.Add(SettingsPage("General", app));
        var ok = new Button { Text = "Aceptar", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(6) };
        buttons.Controls.AddRange(new Control[] { cancel, ok });
        var hint = new Label
        {
            Dock = DockStyle.Bottom,
            AutoSize = false,
            Height = 36,
            Padding = new Padding(8, 4, 8, 0),
            Text = "Lo de \"Modelo\" y el orden de la escalera se guardan con el modelo (Ctrl+S). Lo de \"General\" vale para todos y se guarda solo.",
        };
        dialog.Controls.Add(tabs);
        dialog.Controls.Add(hint);
        dialog.Controls.Add(buttons);
        dialog.AcceptButton = ok;
        dialog.CancelButton = cancel;
        dialog.FormClosing += (_, e) =>
        {
            // Un formato mal escrito: avisar y dejar el dialogo abierto para corregirlo.
            if (dialog.DialogResult == DialogResult.OK && model.FormatError() is { } error)
            {
                MessageBox.Show(dialog, "Este formato no vale:\n\n" + error, "Lectura por formato", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                e.Cancel = true;
            }
            if (dialog.DialogResult == DialogResult.OK && model.ValidateBoard && model.ExpectedPart.Length > 0
                && !BoardValidator.IsPart(model.ExpectedPart))
            {
                MessageBox.Show(dialog, "Para la parte esperada usa de 2 a 4 letras seguidas de 6 a 10 cifras, por ejemplo EBR80757432.",
                    "Validación de placa", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                e.Cancel = true;
            }
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;

        model.Learned = order();
        if (JsonSerializer.Serialize(model, AppSettings.Json) != JsonSerializer.Serialize(_model, AppSettings.Json))
        {
            _model = model;
            _dirty = true;
            InvalidateRuns();   // lo leido con la config anterior ya no vale
        }
        bool modelsMoved = !string.Equals(app.ModelsFolder, _settings.ModelsFolder, StringComparison.OrdinalIgnoreCase);
        _settings = app;
        _showLadderMenu.Checked = _settings.ShowLadder;
        TrySaveSettings();
        if (modelsMoved)
            ReloadModels(_modelName);
        RefreshUi();
    }

    /// <summary>
    /// La escalera a mano: lo marcado se prueba primero, de arriba abajo, y lo demas
    /// sigue en su orden de siempre si eso no lee. Al lado, cuanto leyo cada uno.
    /// </summary>
    /// <param name="history">null = modelo sin guardar, sin historial.</param>
    /// <returns>La pestaña y como sacar de ella la lista nueva de <see cref="ModelConfig.Learned"/>.</returns>
    private static (TabPage Page, Func<List<string>> Order) LadderOrderPage(List<string> learned, Dictionary<string, int>? history)
    {
        var page = new TabPage("Orden de la escalera");
        var list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            CheckBoxes = true,
            FullRowSelect = true,
            HideSelection = false,
            MultiSelect = false,
        };
        list.Columns.Add("Filtro", 330);
        list.Columns.Add("Lecturas", 80, HorizontalAlignment.Right);
        list.Columns.Add("%", 60, HorizontalAlignment.Right);
        int total = history?.Values.Sum() ?? 0;
        ListViewItem Row(string key, bool on)
        {
            int n = history?.GetValueOrDefault(key) ?? 0;
            return new ListViewItem(new[] { key, history is null ? "—" : n.ToString(), total == 0 ? "—" : $"{100.0 * n / total:0}" })
            { Checked = on, Tag = n };
        }
        foreach (string key in learned)
            list.Items.Add(Row(key, true));
        foreach (var (key, _) in (history ?? new()).Where(h => !learned.Contains(h.Key)).OrderByDescending(h => h.Value))
            list.Items.Add(Row(key, false));

        void Move(int delta)
        {
            if (list.SelectedItems.Count == 0)
                return;
            var item = list.SelectedItems[0];
            int to = item.Index + delta;
            if (to < 0 || to >= list.Items.Count)
                return;
            bool on = item.Checked;
            list.Items.Remove(item);
            list.Items.Insert(to, item);
            item.Checked = on;
            item.Selected = item.Focused = true;
            item.EnsureVisible();
            list.Focus();
        }
        void ByReads()
        {
            var items = list.Items.Cast<ListViewItem>().OrderByDescending(i => (int)i.Tag!).ToList();
            var on = items.Select(i => i.Checked).ToList();
            list.Items.Clear();
            for (int k = 0; k < items.Count; k++)
            {
                list.Items.Add(items[k]);
                items[k].Checked = on[k];
            }
        }
        Button Push(string text, Action action)
        {
            var button = new Button { Text = text, AutoSize = true };
            button.Click += (_, _) => action();
            return button;
        }
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(4) };
        buttons.Controls.AddRange(new Control[] { Push("▲ Subir", () => Move(-1)), Push("▼ Bajar", () => Move(1)), Push("Ordenar por lecturas", ByReads) });
        var help = new Label
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 92,
            Padding = new Padding(6, 6, 6, 0),
            Text = "Los filtros marcados se prueban en orden tras los perfiles de posición. Si fallan, se usan los demás filtros. "
                 + "Lecturas = cuántas veces leyó cada filtro con este modelo (inspecciones y Aprender).\n"
                 + "Los \"localizado · …\" se prueban después de los filtros de la zona, en cada símbolo pequeño que se encuentre. "
                 + "\"zona N · formato\" va antes o después de los filtros según dónde esté en la lista."
                 + (history is null ? "\nGuarda el modelo para que lleve su historial de lecturas." : ""),
        };
        page.Controls.Add(list);
        page.Controls.Add(help);
        page.Controls.Add(buttons);
        return (page, () => list.Items.Cast<ListViewItem>().Where(i => i.Checked).Select(i => i.Text).ToList());
    }

    private static TabPage ProfilesPage(IReadOnlyList<ZoneProfile> profiles)
    {
        var page = new TabPage("Perfiles por zona");
        var list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            ShowGroups = true,
        };
        list.Columns.Add("Filtro", 222);
        list.Columns.Add("Escala", 70, HorizontalAlignment.Right);
        list.Columns.Add("Interpolación", 108);
        foreach (string header in new[] { "Giro", "Intentos", "Éxitos", "Tasa", "ms/uso" })
            list.Columns.Add(header, 71, HorizontalAlignment.Right);

        foreach (var profile in profiles)
        {
            var label = string.Join(" · ", new[] { Inspection.ZoneLabel(profile.Zone), profile.Pattern, profile.Symbology }
                .Where(s => !string.IsNullOrEmpty(s)));
            string origin = profile.RelativeToAnchor ? "ancla" : profile.Zone == 0 ? "imagen" : "zona";
            var group = new ListViewGroup($"{label} · {profile.Samples} muestras · {profile.SizePx:0.#} px"
                + $" · {profile.AngleDeg:0.#}° · {origin} ({profile.OffsetX:0.#}, {profile.OffsetY:0.#}) · dispersión {profile.PositionSpreadPx:0.#} px · índice de desenfoque {profile.BlurIndex:0.00}");
            list.Groups.Add(group);
            foreach (var item in profile.Combinations)
                list.Items.Add(new ListViewItem(new[]
                {
                    item.Filter, $"{item.Scale:G}×", item.Interpolation, $"{item.RotationDeg:0.#}°",
                    item.Attempts.ToString(), item.Successes.ToString(), $"{item.SuccessRate:P1}", $"{item.MeanMs:0.00}",
                }, group));
        }
        page.Controls.Add(list);
        page.Controls.Add(new Label
        {
            Dock = DockStyle.Top,
            Height = 60,
            Padding = new Padding(8, 6, 8, 0),
            Text = profiles.Count == 0 ? "Este modelo aún no tiene perfiles. Abre las fotos y elige Modelo › Aprender."
                : "Cada grupo resume tamaño, ángulo y posición en píxeles. En recortes de lecturas directas se mide el tiempo medio "
                    + "por intento y el porcentaje con texto y simbología exactos. Se prueban hasta tres combinaciones de cada perfil antes de los filtros.",
        });
        return page;
    }

    /// <summary>Ver › Tasa de lectura: por dia y modelo, de todos los CSV del registro.</summary>
    private void ShowRates()
    {
        List<ReadLog.Rate> rates;
        try { rates = ReadLog.Rates(_settings.LogFolder); }
        catch (Exception ex)
        {
            _status.Text = $"No se pudo leer el registro: {ex.Message}";
            return;
        }

        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = true };
        list.Columns.Add("Día", 90);
        list.Columns.Add("Modelo", 170);
        foreach (string column in new[] { "Fotos", "OK %", "OK", "PARCIAL", "NG", "PENDIENTE", "RECHAZADO" }.Concat(ReadLog.GradeLetters.Select(c => c.ToString())))
            list.Columns.Add(column, column.Length > 7 ? 104 : column.Length > 1 ? 72 : 40, HorizontalAlignment.Right);
        foreach (var r in rates)
            list.Items.Add(new ListViewItem(new[]
            {
                r.Day, r.Model.Length > 0 ? r.Model : "sin modelo", r.Photos.ToString(), $"{100.0 * r.Ok / r.Photos:0}",
                r.Ok.ToString(), r.Partial.ToString(), r.Ng.ToString(), r.Pending.ToString(), r.Rejected.ToString(),
            }.Concat(r.Grades.Select(n => n.ToString())).ToArray()));

        using var dialog = new Form
        {
            Text = "Tasa de lectura",
            Size = new Size(1080, 480),
            StartPosition = FormStartPosition.CenterParent,
            ShowInTaskbar = false,
            MinimizeBox = false,
        };
        dialog.Controls.Add(list);
        dialog.Controls.Add(new Label
        {
            Dock = DockStyle.Top,
            AutoSize = false,
            Height = 52,
            Padding = new Padding(8, 6, 8, 0),
            Text = rates.Count == 0 ? $"Aún no hay lecturas en {_settings.LogFolder}."
                : "Cada inspección cuenta una vez. El porcentaje OK incluye todas las fotos en el denominador. "
                  + "Las columnas A … F cuentan códigos. F puede indicar contraste bajo o una deducción por formato.",
        });
        dialog.ShowDialog(this);
    }

    private static TabPage SettingsPage(string title, object target)
    {
        var page = new TabPage(title);
        page.Controls.Add(new PropertyGrid
        {
            Dock = DockStyle.Fill,
            SelectedObject = target,
            ToolbarVisible = false,
            PropertySort = PropertySort.Categorized,
            HelpVisible = true,
        });
        return page;
    }

    // ================= modelos =================

    private void ReloadModels(string? select)
    {
        _switchingModel = true;
        try
        {
            _models.Items.Clear();
            _models.Items.Add(NoModel);
            try
            {
                foreach (string name in ModelStore.Names(_settings.ModelsFolder))
                    _models.Items.Add(name);
            }
            catch (Exception ex)
            {
                _status.Text = $"No se pudo leer la carpeta de modelos: {ex.Message}";
            }
            int index = select is null ? 0 : _models.Items.IndexOf(select);
            _models.SelectedIndex = Math.Max(0, index);
        }
        finally
        {
            _switchingModel = false;
        }
    }

    private void ModelPicked()
    {
        if (_switchingModel)
            return;
        string? picked = _models.SelectedItem is string s && s != NoModel ? s : null;
        if (picked == _modelName)
            return;
        if (!ConfirmDiscard())
        {
            ReloadModels(_modelName);   // volver a dejar elegido el que estaba
            return;
        }
        if (picked is null)
            SetModel(null, new ModelConfig(), null);
        else
            LoadModel(picked);
    }

    private void LoadModel(string name)
    {
        try
        {
            var (config, zones) = ModelStore.Load(_settings.ModelsFolder, name);
            SetModel(name, config, zones);
            _status.Text = $"Modelo \"{name}\": {(zones is null ? "sin zonas, se busca en toda la foto" : $"{zones.SearchAreas.Count} zona(s)")}.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"No se pudo abrir el modelo \"{name}\":\n{ex.Message}", "Modelo",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            ReloadModels(_modelName);
        }
    }

    private void SetModel(string? name, ModelConfig config, Fiducial? zones)
    {
        _modelName = name;
        _model = config;
        _pendingOrigin = null;
        ReplaceZones(zones, keepProfiles: true);
        _dirty = false;
        _settings.LastModel = name;
        RefreshUi();
    }

    /// <summary>Si hay cambios sin guardar, pregunta. false = el usuario cancelo.</summary>
    private bool ConfirmDiscard()
    {
        if (!_dirty)
            return true;
        var answer = MessageBox.Show(this,
            $"El modelo \"{_modelName ?? "sin modelo"}\" tiene cambios sin guardar.\n¿Guardarlos?",
            "Cambios sin guardar", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Warning);
        return answer switch
        {
            DialogResult.Yes => SaveModel(asNew: false),
            DialogResult.No => true,
            _ => false,
        };
    }

    private bool SaveModel(bool asNew)
    {
        string? name = _modelName;
        if (asNew || name is null)
        {
            string suggestion = name ?? (_currentPath is null ? "" : Path.GetFileNameWithoutExtension(_currentPath).Split('_')[0]);
            name = Prompt(asNew ? "Guardar como nuevo modelo" : "Guardar modelo",
                "Nombre del modelo (p. ej. el número de parte):", suggestion);
            if (name is null)
                return false;
            if (!ModelStore.IsValidName(name))
            {
                MessageBox.Show(this, "Ese nombre no sirve como nombre de carpeta.", "Modelo", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
            bool exists = ModelStore.Names(_settings.ModelsFolder).Contains(name, StringComparer.OrdinalIgnoreCase);
            if (exists && name != _modelName && MessageBox.Show(this, $"Ya existe el modelo \"{name}\". ¿Reemplazarlo?",
                    "Modelo", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return false;
        }

        try
        {
            ModelStore.Save(_settings.ModelsFolder, name, _model, _fiducial);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"No se pudo guardar el modelo:\n{ex.Message}", "Modelo", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        bool renamed = _modelName != name;
        _modelName = name;
        if (renamed)
            InvalidateRuns(); // el nombre puede identificar otra parte
        _dirty = false;
        _settings.LastModel = name;
        ReloadModels(name);
        _status.Text = $"Modelo \"{name}\" guardado en {_settings.ModelsFolder}."
            + (_pendingOrigin is not null && _fiducial is null ? " Ojo: el ancla sin zonas no se guarda." : "");
        RefreshUi();
        return true;
    }

    private void DeleteModel()
    {
        if (_modelName is null)
            return;
        if (MessageBox.Show(this, $"¿Eliminar el modelo \"{_modelName}\"?\nSe borra su carpeta, con la configuración y las zonas.",
                "Eliminar modelo", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        try
        {
            ModelStore.Delete(_settings.ModelsFolder, _modelName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"No se pudo eliminar:\n{ex.Message}", "Modelo", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        string gone = _modelName;
        SetModel(null, new ModelConfig(), null);
        ReloadModels(null);
        _status.Text = $"Modelo \"{gone}\" eliminado.";
    }

    private void ImportRecipe()
    {
        using var dialog = new OpenFileDialog { Filter = "Receta (*.receta)|*.receta", Title = "Importar zonas de una receta" };
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            _pendingOrigin = null;
            ReplaceZones(Fiducial.Load(dialog.FileName));
            _dirty = true;
            _status.Text = $"Zonas importadas: {_fiducial!.SearchAreas.Count}. Guarda el modelo (Ctrl+S) para conservarlas.";
            RefreshUi();
        }
        catch (Exception ex)
        {
            _status.Text = $"No se pudo importar: {ex.Message}";
        }
    }

    private void ClearZones()
    {
        _pendingOrigin = null;
        ReplaceZones(null);
        _dirty = true;
        _status.Text = "Zonas borradas: se busca en toda la foto.";
        RefreshUi();
    }

    /// <summary>
    /// Cambia las zonas. Liberar la anterior es seguro: mientras se escanea una
    /// carpeta (el unico otro hilo que la usa) todo lo que llega aqui esta desactivado.
    /// </summary>
    private void ReplaceZones(Fiducial? zones, bool keepProfiles = false)
    {
        if (!ReferenceEquals(zones, _fiducial))
            _fiducial?.Dispose();
        _fiducial = zones;
        if (!keepProfiles)
            _model.ResetGeometry();
        UpdateOverlay();
        InvalidateRuns();
    }

    private void SetZonesOn(bool on)
    {
        if (on == _zonesOn)
            return;
        _zonesOn = on;
        _useZones.Checked = on;
        _useZonesMenu.Checked = on;
        UpdateOverlay();
        InvalidateRuns();
        RefreshUi();
    }

    /// <summary>Ancla y zonas en la foto actual. Se calcula una vez, no en cada repintado.</summary>
    private void UpdateOverlay()
    {
        _anchorBox = null;
        _zoneBoxes = Array.Empty<Rect>();
        if (_fiducial is not null && _zonesOn && _currentImage is not null)
        {
            _zoneBoxes = _fiducial.Locate(_currentImage, out _, out Point? anchor);
            if (anchor is { } at)
                _anchorBox = new Rect(at, _fiducial.Template.Size());
        }
        _preview.Invalidate();
    }

    private string? Prompt(string title, string label, string value)
    {
        using var form = new Form
        {
            Text = title,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterParent,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        var text = new TextBox { Text = value, Width = 380 };
        var ok = new Button { Text = "Aceptar", DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "Cancelar", DialogResult = DialogResult.Cancel, AutoSize = true };
        var buttons = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Dock = DockStyle.Fill };
        buttons.Controls.AddRange(new Control[] { cancel, ok });
        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Padding = new Padding(12) };
        layout.Controls.Add(new Label { Text = label, AutoSize = true });
        layout.Controls.Add(text);
        layout.Controls.Add(buttons);
        form.Controls.Add(layout);
        form.AcceptButton = ok;
        form.CancelButton = cancel;
        return form.ShowDialog(this) == DialogResult.OK ? text.Text.Trim() : null;
    }

    // ================= fotos =================

    private async void PickFolder()
    {
        using var dialog = new FolderBrowserDialog { Description = "Carpeta con fotos (busca también en subcarpetas)" };
        if (_settings.LastFolder is not null)
            dialog.InitialDirectory = _settings.LastFolder;
        if (dialog.ShowDialog(this) == DialogResult.OK)
            await LoadFolder(dialog.SelectedPath);
    }

    private void PickFiles()
    {
        using var dialog = new OpenFileDialog
        {
            Multiselect = true,
            Title = "Abrir fotos",
            Filter = "Imágenes|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff|Todos|*.*",
        };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            ShowFiles(dialog.FileNames.ToList(), $"{dialog.FileNames.Length} foto(s) elegidas");
    }

    private async void DropFiles(DragEventArgs e)
    {
        if (_scan is not null || e.Data?.GetData(DataFormats.FileDrop) is not string[] dropped || dropped.Length == 0)
            return;
        if (dropped.Length == 1 && Directory.Exists(dropped[0]))
            await LoadFolder(dropped[0]);
        else
            ShowFiles(dropped.Where(f => File.Exists(f) && IsImage(f)).ToList(), "lo arrastrado");
    }

    /// <summary>Busca en otro hilo: una carpeta de red lenta no congela la ventana.</summary>
    private async Task LoadFolder(string folder)
    {
        _status.Text = $"Buscando fotos en {folder}…";
        List<string>? found;
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            found = await Task.Run(() => Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*.*", options).Where(IsImage).Order(StringComparer.OrdinalIgnoreCase).ToList()
                : null);
        }
        catch (Exception ex)
        {
            _status.Text = $"No se pudo leer {folder}: {ex.Message}";
            return;
        }
        if (found is null)
        {
            _status.Text = $"La carpeta {folder} no existe o no está disponible.";
            return;
        }
        _settings.LastFolder = folder;
        ShowFiles(found, folder);
    }

    private void ShowFiles(List<string> paths, string label)
    {
        StopLadder();
        ++_ticket;
        _files.BeginUpdate();
        _files.Items.Clear();
        _rows.Clear();
        _runs.Clear();
        foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var item = new ListViewItem(new[] { Path.GetFileName(path), "", "", "", "" }) { Tag = path, ToolTipText = path };
            _rows[path] = item;
            _files.Items.Add(item);
        }
        _files.EndUpdate();

        _currentPath = null;
        _currentImage?.Dispose();
        _currentImage = null;
        UpdateOverlay();
        ShowRun(null);
        ClearSteps();
        _status.Text = paths.Count == 0
            ? $"No hay fotos en {label}."
            : $"{paths.Count} foto(s) en {label}. Selecciona una y pulsa ▶ Inspeccionar (F5), o ▶▶ Inspeccionar carpeta (F6).";
        RefreshUi();
    }

    private static bool IsImage(string path)
    {
        string e = Path.GetExtension(path).ToLowerInvariant();
        return e is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".tif" or ".tiff";
    }

    /// <summary>
    /// Muestra la foto seleccionada. NO la lee: leer es explicito (F5). Si ya se
    /// inspecciono con la config actual, enseña ese resultado.
    /// </summary>
    private async void ShowSelected()
    {
        if (_files.SelectedItems.Count == 0)
            return;
        string path = (string)_files.SelectedItems[0].Tag!;
        int ticket = ++_ticket;
        StopLadder();
        _status.Text = $"Abriendo {Path.GetFileName(path)}…";
        try
        {
            var image = await Task.Run(() => Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color));
            if (ticket != _ticket || image.Empty())
            {
                bool empty = image.Empty();
                image.Dispose();
                if (empty && ticket == _ticket)
                    _status.Text = $"No se pudo abrir {Path.GetFileName(path)}: no es una imagen válida.";
                return;
            }

            _currentImage?.Dispose();
            _currentImage = image;
            _currentPath = path;
            ClearSteps();
            _stepsHeader.Text = StepsTitle;
            UpdateOverlay();
            var run = _runs.GetValueOrDefault(path);
            ShowRun(run);
            _status.Text = run is null
                ? $"{Path.GetFileName(path)} — {image.Width}×{image.Height}. Pulsa ▶ Inspeccionar (F5)."
                : $"{Path.GetFileName(path)} — {run.Verdict} (de la inspección anterior). F5 para repetirla con la escalera.";
            RefreshUi();
        }
        catch (Exception ex)
        {
            if (ticket == _ticket)
                _status.Text = $"No se pudo abrir {Path.GetFileName(path)}: {ex.Message}";
        }
    }

    // ================= inspeccion =================

    internal static ReaderOptions ReaderFor(ModelConfig model, string? modelName, string path, Mat image,
        Fiducial? fiducial, out string note, IReadOnlyList<string>? learned = null) =>
        model.OptionsFor(modelName, path, image, fiducial, out note, learned);

    /// <summary>
    /// Lee una foto y la anota: registro, historial del modelo y copia si no salio OK.
    /// Corre fuera del hilo de UI; <paramref name="settings"/> no se toca, solo se reemplaza.
    /// </summary>
    private static (Inspection Run, string? LogError) Execute(Mat image, ReaderOptions options, string note,
        string? model, string path, string mode, AppSettings settings)
    {
        using var reader = new DataMatrixReader(options);
        var report = reader.Inspect(image);
        var run = new Inspection(report.Results, report.Stage, (long)report.ElapsedMs, note,
            options.MaxCodes, options.ExpectedPart, report.Decision, report.Diagnostics);
        try
        {
            if (model is not null && run.Verdict is "OK" or "PARCIAL")
                ModelStore.AddHistory(settings.ModelsFolder, model, run.Results.Select(r => Learning.KeyOf(r.Stage)));
            if (settings.LogEnabled)
                ReadLog.Append(settings.LogFolder, model, path, run, mode);
            if (settings.SaveFailed && run.Verdict != "OK")
                ReadLog.KeepFailed(settings.FailedFolder, path, run.Verdict);
            return (run, null);
        }
        catch (Exception ex)
        {
            return (run, $"No se pudo escribir el registro, el historial o la copia de la foto: {ex.Message}");
        }
    }

    private string? LogTarget() => _settings.LogEnabled ? _settings.LogFolder : null;

    private void ShowModules()
    {
        if (_currentPath == null || _currentImage == null || !_runs.TryGetValue(_currentPath, out var run)) return;
        var hits = run.Results.Where(r => r.Evidence != null).ToArray();
        if (hits.Length == 0) return;
        using var dialog = new ModuleExplorer(hits, _currentImage);
        dialog.ShowDialog(this);
    }

    private async void InspectCurrent()
    {
        if (_scan is not null)
            return;
        if (_currentImage is null || _currentPath is null)
        {
            _status.Text = "Selecciona primero una foto.";
            return;
        }
        int ticket = ++_ticket;
        int revision = _modelRevision;
        StopLadder();
        CancelMarking(null);
        string path = _currentPath;
        var image = _currentImage.Clone();   // la seleccion puede cambiar mientras se lee
        string? model = _modelName;
        var settings = _settings;
        string? log = LogTarget();
        SetVerdict(null, busy: true);
        _status.Text = $"Inspeccionando {Path.GetFileName(path)}…";
        try
        {
            var options = ReaderFor(_model, model, path, image, _zonesOn ? _fiducial : null, out string note);
            var (run, logError) = await Task.Run(() => Execute(image, options, note, model, path, "foto", settings));
            if (ticket != _ticket || revision != _modelRevision)
                return;
            Record(path, run);
            ShowRun(run);
            _status.Text = logError
                ?? $"{Path.GetFileName(path)}: {run.Verdict} — {run.Results.Count}/{run.Expected} código(s) en {run.Ms} ms"
                   + (log is null ? "" : " · anotado en el registro");
            if (_settings.ShowLadder)
                ShowLadderLive(image, options);
            else
                _stepsHeader.Text = "  Escalera desactivada (Ver › Mostrar escalera al inspeccionar).";
        }
        catch (Exception ex)
        {
            if (ticket == _ticket && revision == _modelRevision)
            {
                SetVerdict(null);
                _status.Text = $"Error al inspeccionar: {ex.Message}";
            }
        }
        finally
        {
            image.Dispose();   // la escalera trabaja con su propia copia
            RefreshUi();
        }
    }

    private void Record(string path, Inspection run)
    {
        _runs[path] = run;
        if (_rows.TryGetValue(path, out var row))
            PaintRow(row, run);
    }

    private static void PaintRow(ListViewItem row, Inspection? run)
    {
        row.SubItems[1].Text = run?.Verdict ?? "";
        row.SubItems[2].Text = run is null ? "" : string.Join(" ", run.Results.Select(r => r.Grade));
        row.SubItems[3].Text = run is null ? ""
            : run.Results.Count > 0 ? string.Join(" | ", run.Results.Select(r => r.Text))
            : run.Stage.StartsWith("ERROR") ? run.Stage : "—";
        row.SubItems[4].Text = run?.Ms.ToString() ?? "";
        row.BackColor = run?.Verdict switch
        {
            "OK" => Color.FromArgb(225, 245, 225),
            "PARCIAL" => Color.FromArgb(255, 243, 205),
            "PENDIENTE" => Color.FromArgb(224, 236, 255),
            "RECHAZADO" => Color.FromArgb(255, 218, 218),
            "NG" => Color.FromArgb(250, 225, 225),
            _ => SystemColors.Window,
        };
    }

    /// <summary>Lo leido con la config o las zonas anteriores ya no vale: se borra.</summary>
    private void InvalidateRuns()
    {
        _modelRevision++;
        StopLadder();
        if (_runs.Count > 0)
        {
            _runs.Clear();
            _files.BeginUpdate();
            foreach (var row in _rows.Values)
                PaintRow(row, null);
            _files.EndUpdate();
        }
        ClearSteps();
        _stepsHeader.Text = StepsTitle;
        ShowRun(null);
    }

    /// <summary>Foto (anotada si hay resultado), veredicto y detalle.</summary>
    private void ShowRun(Inspection? run)
    {
        _shown?.Dispose();
        _shown = _currentImage is null ? null
            : run is null ? BitmapConverter.ToBitmap(_currentImage)
            : Annotate(_currentImage, run);
        ClampPan();
        _preview.Invalidate();
        SetVerdict(run);

        if (_currentImage is null || _currentPath is null)
        {
            _detail.Text = "";
            return;
        }
        var lines = new List<string>
        {
            $"{Path.GetFileName(_currentPath)}   {_currentImage.Width}×{_currentImage.Height}",
            $"Modelo: {_modelName ?? "sin modelo"} ({_model.Effort}, {_model.MaxCodes} código(s)"
                + (_model.Learned.Count > 0 || _model.Profiles.Count > 0 ? ", aprendido)" : ")"),
        };
        if (_model.BoardPart(_modelName, _currentPath) is { } part)
            lines.Add($"Se esperan SERIAL y TRAZA de {part}.");
        if (run is null)
        {
            lines.Add("");
            lines.Add("Sin inspeccionar. Pulsa ▶ Inspeccionar (F5), Enter o doble clic.");
        }
        else
        {
            if (run.Note.Length > 0)
                lines.Add("Zonas: " + run.Note);
            if (!string.IsNullOrWhiteSpace(run.Decision.Reason))
                lines.Add(run.Decision.Reason);
            lines.Add("");
            foreach (var r in run.Results)
            {
                lines.Add($"[{r.PatternName ?? "sin formato"}]  {r.Text}");
                lines.Add($"      {Inspection.Source(r)} · {Inspection.ZoneLabel(r.Zone)} · {r.Format}"
                    + (r.Margin is { } margin ? $" · margen {margin:0.00}×" : ""));
                lines.Add($"      {r.Stage}{(r.Trimmed ? " · RECORTADO" : "")}"
                    + (r.Interpolation != "None" ? $" · {r.Interpolation}" : ""));
                if (r.Evidence is { } map) lines.Add($"      F8 · {map.Summary}");
                lines.Add($"      nota {r.Grade}" + (double.IsNaN(r.Contrast) ? "" : $" · contraste {r.Contrast:P0}"));
            }
            lines.Add($"Lectura en {run.Ms} ms · {run.Stage}");
            if (run.Diagnostics.Count > 0)
            {
                lines.Add("");
                lines.Add("Diagnóstico del lector");
                lines.AddRange(run.Diagnostics.Select(Inspection.Describe));
            }
        }
        _detail.Text = string.Join(Environment.NewLine, lines);
    }

    private void SetVerdict(Inspection? run, bool busy = false)
    {
        (string text, Color back, Color fore) = busy ? ("Inspeccionando…", Color.FromArgb(60, 110, 170), Color.White)
            : _currentImage is null ? ("Sin foto", Color.FromArgb(225, 225, 225), Color.DimGray)
            : run is null ? ("Sin inspeccionar · F5", Color.FromArgb(225, 225, 225), Color.DimGray)
            : run.Verdict switch
            {
                "OK" when run.Results.Any(r => r.IsInferred) => ("OK · con deducción", Color.FromArgb(35, 123, 77), Color.White),
                "OK" => ($"OK · {run.Results.Count}/{run.Expected} códigos", Color.FromArgb(46, 160, 67), Color.White),
                "PARCIAL" => ($"PARCIAL · {run.Results.Count}/{run.Expected} códigos", Color.FromArgb(240, 170, 0), Color.Black),
                "PENDIENTE" => ("PENDIENTE · revisar", Color.FromArgb(51, 95, 155), Color.White),
                "RECHAZADO" => ("RECHAZADO", Color.FromArgb(162, 31, 47), Color.White),
                _ => ("NG · ningún código", Color.FromArgb(200, 50, 50), Color.White),
            };
        _verdict.Text = text;
        _verdict.BackColor = back;
        _verdict.ForeColor = fore;
    }

    /// <summary>Dibuja el recuadro de cada codigo leido sobre la foto original.</summary>
    private static Bitmap Annotate(Mat image, Inspection run)
    {
        using var canvas = image.Clone();
        foreach (var r in run.Results)
        {
            if (r.Corners.Length == 0)
                continue;
            var color = run.Verdict == "RECHAZADO" ? Scalar.Red : r.IsInferred ? Scalar.Orange : Scalar.LimeGreen;
            for (int i = 0; i < r.Corners.Length; i++)
                Cv2.Line(canvas, r.Corners[i], r.Corners[(i + 1) % r.Corners.Length], color, 3);

            var top = new Point(r.Corners.Min(p => p.X), r.Corners.Min(p => p.Y) - 10);
            Cv2.PutText(canvas, $"[{r.Grade}] {(r.IsInferred ? "DEDUCIDO " : "")}{r.Text}", top, HersheyFonts.HersheySimplex, 0.8, color, 2);
        }
        return BitmapConverter.ToBitmap(canvas);
    }

    // ================= carpeta completa =================

    private async void StartScan()
    {
        if (_scan is not null || _files.Items.Count == 0)
            return;
        StopLadder();
        CancelMarking(null);
        var paths = _files.Items.Cast<ListViewItem>().Select(i => (string)i.Tag!).ToList();
        var model = AppSettings.Clone(_model);
        var zones = _zonesOn ? _fiducial : null;   // no se puede cambiar mientras dura (RefreshUi)
        string? modelName = _modelName;
        var settings = _settings;
        string? log = LogTarget();

        _scan = new CancellationTokenSource();
        var token = _scan.Token;
        _stopping = false;
        _progress.Maximum = paths.Count;
        _progress.Value = 0;
        _progress.Visible = true;
        RefreshUi();

        int ok = 0, partial = 0, ng = 0, pending = 0, rejected = 0, done = 0;
        string Totals() => $"OK {ok} · PARCIAL {partial} · NG {ng} · PENDIENTE {pending} · RECHAZADO {rejected}";
        string? logError = null;
        var watch = Stopwatch.StartNew();
        try
        {
            await Task.Run(() =>
            {
                foreach (string path in paths)
                {
                    if (token.IsCancellationRequested)
                        break;
                    Inspection run;
                    try
                    {
                        using var image = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
                        if (image.Empty())
                            throw new InvalidDataException("no es una imagen válida");
                        // Sin lock: Locate solo lee la plantilla, y mientras dura el
                        // escaneo no se puede cambiar ni liberar el modelo.
                        var options = ReaderFor(model, modelName, path, image, zones, out string note);
                        var (result, error) = Execute(image, options, note, modelName, path, "carpeta", settings);
                        run = result;
                        logError ??= error;
                    }
                    catch (Exception ex)
                    {
                        run = new Inspection([], "ERROR: " + ex.Message, 0, "", model.MaxCodes, model.BoardPart(modelName, path),
                            new BoardVerdict("NG", ex.Message), []);
                    }

                    switch (run.Verdict)
                    {
                        case "OK": ok++; break;
                        case "PARCIAL": partial++; break;
                        case "PENDIENTE": pending++; break;
                        case "RECHAZADO": rejected++; break;
                        default: ng++; break;
                    }
                    int count = ++done;
                    string summary = $"{count}/{paths.Count} — {Totals()} — {watch.Elapsed:mm\\:ss}";
                    try
                    {
                        BeginInvoke(() =>
                        {
                            Record(path, run);
                            if (path == _currentPath)
                                ShowRun(run);
                            _progress.Value = count;
                            _status.Text = summary;
                        });
                    }
                    catch (InvalidOperationException)
                    {
                        break;   // ventana cerrandose
                    }
                }
            }, token);
        }
        catch (OperationCanceledException)
        {
            // Cancelar antes de empezar es una salida normal.
        }
        finally
        {
            _scan.Dispose();
            _scan = null;
            _stopping = false;
            if (!IsDisposed)
            {
                _progress.Visible = false;
                _status.Text = $"{(token.IsCancellationRequested ? "Detenido" : "Terminado")}: {done} foto(s) — "
                    + $"{Totals()} en {watch.Elapsed:mm\\:ss}"
                    + (logError is not null ? " — " + logError : log is not null ? $" — registro: {ReadLog.FileFor(log)}" : "");
                RefreshUi();
            }
        }
    }

    // ================= aprender =================

    /// <summary>Muestras por aprendizaje. Mas apenas cambia lo aprendido y alarga la espera.</summary>
    private const int LearnSamples = 30;

    /// <summary>
    /// Calibra el modelo con fotos de la lista (ver <see cref="Learning"/>). Va por
    /// el mismo carril que la carpeta completa: bloquea el modelo y se para con Detener.
    /// </summary>
    private async void Learn()
    {
        if (_scan is not null || _files.Items.Count == 0)
            return;
        StopLadder();
        CancelMarking(null);
        var all = _files.Items.Cast<ListViewItem>().Select(i => (string)i.Tag!).ToList();
        // Repartidas por toda la lista y no las primeras: la carpeta suele ir por
        // hora, y la luz o el lote cambian a lo largo del dia.
        int count = Math.Min(LearnSamples, all.Count);
        var paths = Enumerable.Range(0, count).Select(k => all[k * all.Count / count]).ToList();
        var model = AppSettings.Clone(_model);
        string? modelName = _modelName;
        var zones = _zonesOn ? _fiducial : null;

        _scan = new CancellationTokenSource();
        var token = _scan.Token;
        _stopping = false;
        _progress.Maximum = paths.Count * 2;
        _progress.Value = 0;
        _progress.Visible = true;
        RefreshUi();
        var progress = new Progress<string>(text =>
        {
            if (IsDisposed)
                return;
            _status.Text = text;
            _progress.Value = Math.Min(_progress.Maximum, _progress.Value + 1);
        });

        Learning.Report? report = null;
        string? error = null;
        try
        {
            report = await Task.Run(() => Learning.Calibrate(paths,
                (path, image, learned) => ReaderFor(model, modelName, path, image, zones, out _, learned),
                progress, token), token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { error = ex.Message; }
        finally
        {
            _scan.Dispose();
            _scan = null;
            _stopping = false;
            if (!IsDisposed)
            {
                _progress.Visible = false;
                RefreshUi();
            }
        }
        if (IsDisposed)
            return;
        if (report is null)
        {
            _status.Text = error is null ? "Aprendizaje detenido." : $"No se pudo aprender: {error}";
            return;
        }
        if (_modelName is not null)
        {
            try { ModelStore.AddHistory(_settings.ModelsFolder, _modelName, report.Wins.SelectMany(w => Enumerable.Repeat(w.Key, w.Wins))); }
            catch (Exception) { }   // ponytail: el historial es informativo, no frena el aprendizaje
        }
        OfferLearned(report, model.MaxCodes);
    }

    private void OfferLearned(Learning.Report r, int expectedPerPhoto)
    {
        if (r.Learned.Count == 0)
        {
            MessageBox.Show(this, $"En {r.Photos} foto(s) no se leyó ningún código: no hay nada que aprender.",
                "Aprender", MessageBoxButtons.OK, MessageBoxIcon.Information);
            _status.Text = "Nada que aprender.";
            return;
        }

        // ponytail: 10 % de margen para no llamar mejora al ruido de medir.
        bool changed = r.Lost > 0 || r.Changed > 0;
        bool better = !changed && r.MsAfter < r.MsBefore * 0.9;
        var text = new StringBuilder();
        text.AppendLine($"Muestras: {r.Photos} foto(s) de la lista.");
        text.AppendLine($"Tiempo medio por foto: {r.MsBefore:0} ms → {r.MsAfter:0} ms"
            + (r.MsAfter > 0 ? $" ({r.MsBefore / r.MsAfter:0.0}×)" : ""));
        text.AppendLine($"Códigos leídos: {r.CodesBefore} → {r.CodesAfter}");
        text.AppendLine($"Fotos con menos códigos: {r.Lost}. Fotos con lecturas sustituidas: {r.Changed}.");
        text.AppendLine($"Perfiles de posición y filtros: {r.Profiles.Count}. Combinaciones medidas: {r.Profiles.Sum(p => p.Combinations.Count)}.");
        text.AppendLine("Cada foto se comprobó con lo aprendido de las demás, como si fuera nueva.");
        text.AppendLine();
        text.AppendLine("Filtros que leyeron:");
        foreach (var (key, wins) in r.Wins.Take(8))
            text.AppendLine($"   {wins,3} ×  {key}");
        if (r.Wins.Count > 8)
            text.AppendLine($"   … y {r.Wins.Count - 8} más");
        int expected = expectedPerPhoto * r.Photos;
        if (r.CodesBefore < expected)
        {
            text.AppendLine();
            text.AppendLine($"Se esperaban {expected} códigos y se leyeron {r.CodesBefore}. Buscar un código que no "
                + "sale recorre la escalera entera en cada foto, se aprenda lo que se aprenda.");
        }
        text.AppendLine();
        text.Append(changed ? "Hubo pérdidas o cambios de contenido, origen o zona. Se recomienda conservar la configuración anterior. ¿Aplicar lo aprendido de todos modos?"
            : better ? "¿Usar lo aprendido en este modelo?" : "El tiempo medio no mejoró un 10 %. ¿Usar lo aprendido de todos modos?");

        var answer = MessageBox.Show(this, text.ToString(), "Aprender", MessageBoxButtons.YesNo,
            changed ? MessageBoxIcon.Warning : better ? MessageBoxIcon.Question : MessageBoxIcon.Information,
            better ? MessageBoxDefaultButton.Button1 : MessageBoxDefaultButton.Button2);
        if (answer != DialogResult.Yes)
        {
            _status.Text = "No se aplicó lo aprendido.";
            return;
        }
        _model.Learned = r.Learned.ToList();
        _model.Profiles = r.Profiles.ToList();
        _dirty = true;
        InvalidateRuns();
        RefreshUi();
        _status.Text = $"Se aprendieron {r.Learned.Count} filtro(s) y {r.Profiles.Count} perfil(es). Guarda el modelo (Ctrl+S) para conservarlos.";
    }

    private void ForgetLearned()
    {
        _model.Learned = new();
        _model.Profiles = new();
        _dirty = true;
        InvalidateRuns();
        RefreshUi();
        _status.Text = "Olvidado lo aprendido: vuelve la escalera completa en su orden.";
    }

    /// <summary>Esc / "Detener": para la carpeta (al acabar la foto en curso) y la escalera.</summary>
    private void StopAll()
    {
        if (_scan is not null && !_stopping)
        {
            // Read no se puede cortar a medias: en Thorough sobre un BMP 4K son
            // segundos. Que se vea que el clic llego.
            _scan.Cancel();
            _stopping = true;
            _status.Text = "Deteniendo: termina la foto en curso…";
        }
        if (_live is not null)
        {
            StopLadder();
            _stepsHeader.Text = "  Escalera detenida.";
        }
        RefreshUi();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!ConfirmDiscard())
        {
            e.Cancel = true;
            return;
        }
        _live?.Cancel();
        _scan?.Cancel();
        TrySaveSettings();
        base.OnFormClosing(e);
    }

    // ================= escalera en vivo =================

    private void StopLadder()
    {
        _live?.Cancel();
        _live = null;
        RefreshUi();
    }

    /// <summary>
    /// Muestra la escalera EN VIVO: cada variante aparece en cuanto se calcula, no
    /// al final. Es la diferencia entre ver el resultado y ver el proceso.
    /// </summary>
    private const int MaxTiles = 200;

    private void ShowLadderLive(Mat image, ReaderOptions options)
    {
        _live?.Cancel();
        var cts = new CancellationTokenSource();
        _live = cts;
        ClearSteps();
        RefreshUi();

        // El trace corre en otro hilo y la Mat de cada paso solo vale hasta la
        // siguiente iteracion: la miniatura se saca ahi mismo, no despues.
        var copy = image.Clone();
        int delay = _settings.LadderDelayMs;

        _ = Task.Run(() =>
        {
            int n = 0, shown = 0;
            try
            {
                using var tracer = new DataMatrixReader(options);
                foreach (var step in tracer.Trace(copy))
                {
                    if (cts.IsCancellationRequested)
                        return;
                    n++;
                    // La lectura por formato se explica en imagenes: esas siempre se
                    // ven, y se guardan enteras para ampliarlas con un clic.
                    bool explains = step.Label.Contains(" · formato");
                    // ponytail: tope fijo. Una JPG da ~1150 pasos; tantas miniaturas
                    // (3 ventanas cada una) ahogan la UI. Pasado el tope solo se
                    // muestran las que leyeron.
                    if (shown >= MaxTiles && step.Text is null && !explains)
                        continue;
                    shown++;
                    var thumb = Thumbnail(step.Image, 150);
                    var full = explains ? BitmapConverter.ToBitmap(step.Image) : null;
                    string label = step.Label;
                    string? text = step.Text;
                    int index = n;

                    try
                    {
                        _steps.BeginInvoke(() => AddTile(thumb, full, label, text, index, cts));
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
                int total = n, visible = shown;
                try
                {
                    _steps.BeginInvoke(() =>
                    {
                        if (_live != cts)
                            return;
                        StopLadder();
                        string hidden = visible < total ? $" ({total - visible} sin lectura no se muestran)" : "";
                        _stepsHeader.Text = $"  Escalera: {total} paso(s){hidden} · verde para lectura directa, naranja para deducción";
                    });
                }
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
            {
                if (child is PictureBox { Image: { } bmp })
                    bmp.Dispose();
                (child.Tag as Bitmap)?.Dispose();
            }
            tile.Dispose();
        }
    }

    private void AddTile(Bitmap thumb, Bitmap? full, string label, string? text, int index, CancellationTokenSource cts)
    {
        if (cts.IsCancellationRequested || _live != cts)
        {
            thumb.Dispose();
            full?.Dispose();
            return;   // llego tarde: ya hay otra foto seleccionada
        }

        bool hit = text is not null;
        bool inferred = hit && label.Contains(" · formato");
        string origin = inferred ? "DEDUCIDO" : "LEÍDO";
        Color highlight = inferred ? Color.Orange : Color.LimeGreen;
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
            Text = (hit ? origin + "  " : $"{index}. ") + label,
            Dock = DockStyle.Bottom,
            Height = 30,
            ForeColor = hit ? Color.Black : Color.Gainsboro,
            BackColor = hit ? highlight : Color.FromArgb(40, 40, 40),
            TextAlign = ContentAlignment.MiddleLeft,
        };
        var tile = new Panel
        {
            Width = 156,
            Height = 186,
            BackColor = hit ? highlight : Color.FromArgb(60, 60, 60),
            Padding = new Padding(3),
        };
        tile.Controls.Add(box);
        tile.Controls.Add(caption);
        string tip = hit ? $"{label}\n=> {text}" : label;
        if (full is not null)
        {
            string title = $"{index}. {tip}";
            box.Tag = full;   // ClearSteps lo libera
            box.Cursor = Cursors.Hand;
            box.Click += (_, _) => ShowBig(full, title);
            tip += "\n(clic para ampliar)";
        }
        _tips.SetToolTip(box, tip);

        _steps.Controls.Add(tile);
        _steps.ScrollControlIntoView(tile);   // seguir el avance sin tocar la barra
        _stepsHeader.Text = hit ? $"  Paso {index}: {label} — {origin} {text}" : $"  Paso {index}: {label}";
    }

    /// <summary>Un paso de la lectura por formato, en grande y con su explicacion entera.</summary>
    private void ShowBig(Bitmap image, string label)
    {
        double scale = Math.Min(2.0, Math.Min(1100.0 / image.Width, 760.0 / image.Height));
        using var view = new Form
        {
            Text = "Lectura por formato",
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size((int)(image.Width * scale), (int)(image.Height * scale) + 64),
            MinimizeBox = false,
            ShowInTaskbar = false,
            BackColor = Color.Black,
        };
        view.Controls.Add(new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom, Image = image });
        view.Controls.Add(new Label
        {
            Dock = DockStyle.Bottom,
            Height = 64,
            Padding = new Padding(10, 6, 10, 6),
            Text = label,
            ForeColor = Color.White,
            BackColor = Color.FromArgb(40, 40, 40),
        });
        view.KeyPreview = true;
        view.KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) view.Close(); };
        view.ShowDialog(this);   // el Bitmap es de la miniatura: la ventana no lo libera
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

    // ================= marcar ancla y zonas con el raton =================

    private void StartMarking(Marking what)
    {
        if (_currentImage is null)
        {
            _status.Text = "Selecciona primero una foto.";
            return;
        }
        // Marcar tiene prioridad sobre seguir mirando la escalera.
        StopLadder();
        _marking = what;
        _preview.Cursor = Cursors.Cross;
        _status.Text = what == Marking.Origin
            ? "Arrastra sobre un detalle que SIEMPRE esté y siempre igual (conector, componente, serigrafía). Esc cancela."
            : "Arrastra sobre la zona donde está el código. Esc cancela.";
        _preview.Invalidate();
    }

    private void CancelMarking(string? note)
    {
        if (_marking == Marking.None)
            return;
        _marking = Marking.None;
        _dragBox = Rectangle.Empty;
        _preview.Cursor = Cursors.Default;
        _preview.Invalidate();
        if (note is not null)
            _status.Text = note;
    }

    private void PreviewMouseDown(object? sender, MouseEventArgs e)
    {
        _preview.Focus();   // sin foco la rueda no llega al control
        // Mover: boton derecho, Ctrl+arrastrar, o arrastrar sin estar marcando.
        bool pan = e.Button == MouseButtons.Right
            || (e.Button == MouseButtons.Left && (ModifierKeys.HasFlag(Keys.Control) || _marking == Marking.None));
        if (pan)
        {
            _panning = true;
            _panFrom = e.Location;
            _preview.Cursor = Cursors.SizeAll;
            return;
        }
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
        var what = _marking;
        CancelMarking(null);

        if (rect.Width < 8 || rect.Height < 8)
        {
            _status.Text = "Rectángulo demasiado chico, vuelve a intentarlo.";
            return;
        }

        if (what == Marking.Origin)
        {
            _pendingOrigin = rect;
            ReplaceZones(null);
            _dirty = true;
            RefreshUi();
            // Flujo guiado: tras el ancla, directo a marcar la primera zona.
            StartMarking(Marking.Area);
            _status.Text = $"Ancla marcada ({rect.Width}×{rect.Height}). Ahora arrastra sobre la zona del primer código. Esc cancela.";
            return;
        }

        try
        {
            if (_pendingOrigin is { } origin)
            {
                ReplaceZones(new Fiducial(_currentImage, origin, new[] { rect }));
                _pendingOrigin = null;
            }
            else if (_fiducial is not null)
            {
                // La zona se marca en ESTA foto, pero se guarda en coordenadas de la
                // de referencia: se descuenta lo que se movio el ancla.
                if (_anchorBox is not { } found)
                {
                    _status.Text = "No encuentro el ancla del modelo en esta foto: marca la zona en una foto donde se vea, o marca un ancla nueva.";
                    return;
                }
                var inReference = new Rect(rect.X - (found.X - _fiducial.Anchor.X), rect.Y - (found.Y - _fiducial.Anchor.Y), rect.Width, rect.Height);
                ReplaceZones(_fiducial.WithAreas(_fiducial.SearchAreas.Append(inReference)));
            }
            else
            {
                _status.Text = "Marca primero el ancla.";
                return;
            }
        }
        catch (ArgumentException ex)
        {
            _status.Text = ex.Message;
            return;
        }
        _dirty = true;
        _status.Text = $"{_fiducial!.SearchAreas.Count} zona(s). Añade otra, o pulsa ▶ Inspeccionar (F5) para probar. Ctrl+S guarda el modelo.";
        RefreshUi();
    }

    // ================= vista: zoom, paneo y dibujo =================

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

        double fx = before.Width > 0 ? (e.X - before.X) / (double)before.Width : 0.5;
        double fy = before.Height > 0 ? (e.Y - before.Y) / (double)before.Height : 0.5;
        var after = DrawnBounds();
        _pan.X += (int)(e.X - (after.X + fx * after.Width));
        _pan.Y += (int)(e.Y - (after.Y + fy * after.Height));
        ClampPan();
        _preview.Invalidate();
    }

    private void ResetView()
    {
        _zoom = 1.0;
        _pan = System.Drawing.Point.Empty;
        _preview.Invalidate();
    }

    /// <summary>Impide que la imagen se vaya fuera del panel.</summary>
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
        int maxX = Math.Max(0, (w - _preview.Width) / 2) + _preview.Width / 4;
        int maxY = Math.Max(0, (h - _preview.Height) / 2) + _preview.Height / 4;
        _pan.X = Math.Clamp(_pan.X, -maxX, maxX);
        _pan.Y = Math.Clamp(_pan.Y, -maxY, maxY);
    }

    private void PreviewPaint(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        if (_shown is null)
        {
            string hint = _files.Items.Count == 0
                ? "Arrastra aquí una carpeta o fotos\n\no usa  Archivo › Abrir carpeta  (Ctrl+O)"
                : "Selecciona una foto de la lista";
            using var font = new Font(Font.FontFamily, 13f);
            using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(hint, font, Brushes.Gray, _preview.ClientRectangle, format);
            return;
        }

        // Con zoom alto interesa ver el pixel, no una interpolacion inventada.
        g.InterpolationMode = _zoom > 2.5
            ? System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor
            : System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
        g.DrawImage(_shown, DrawnBounds());

        using (var anchorPen = new Pen(Color.DeepSkyBlue, 2))
        using (var pendingPen = new Pen(Color.DeepSkyBlue, 2) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash })
        using (var areaPen = new Pen(Color.Gold, 2) { DashStyle = System.Drawing.Drawing2D.DashStyle.Dash })
        {
            if (_anchorBox is { } anchor)
            {
                var box = ToControlRect(anchor);
                g.DrawRectangle(anchorPen, box);
                g.DrawString("ancla", Font, Brushes.DeepSkyBlue, box.X, box.Bottom + 2);
            }
            if (_pendingOrigin is { } pending)
            {
                var box = ToControlRect(pending);
                g.DrawRectangle(pendingPen, box);
                g.DrawString("ancla nueva", Font, Brushes.DeepSkyBlue, box.X, box.Bottom + 2);
            }
            int n = 0;
            foreach (var area in _zoneBoxes)
            {
                n++;
                if (area.Width <= 0 || area.Height <= 0)
                    continue;
                var box = ToControlRect(area);
                g.DrawRectangle(areaPen, box);
                g.DrawString($"zona {n}", Font, Brushes.Gold, box.X + 3, box.Y + 3);
            }
        }

        if (_dragBox.Width > 0)
            using (var pen = new Pen(_marking == Marking.Origin ? Color.DeepSkyBlue : Color.Gold, 2))
                g.DrawRectangle(pen, _dragBox);

        if (_marking != Marking.None)
        {
            string banner = _marking == Marking.Origin
                ? "Arrastra sobre el ANCLA: algo que siempre esté igual · Esc cancela"
                : "Arrastra sobre la ZONA de un código · Esc cancela";
            using var back = new SolidBrush(Color.FromArgb(200, 20, 20, 20));
            var size = g.MeasureString(banner, Font);
            var bar = new RectangleF((_preview.Width - size.Width) / 2 - 10, 8, size.Width + 20, size.Height + 8);
            g.FillRectangle(back, bar);
            g.DrawString(banner, Font, _marking == Marking.Origin ? Brushes.DeepSkyBlue : Brushes.Gold, bar.X + 10, bar.Y + 4);
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args is ["--autotest"])
            return InspectorChecks.Run();

        ApplicationConfiguration.Initialize();
        try
        {
            Application.Run(new MainForm(args.FirstOrDefault()));
            return 0;
        }
        catch (Exception ex)
        {
            // Una WinExe sin consola se muere en silencio; dejar rastro.
            string log = Path.Combine(Path.GetTempPath(), "inspector_error.txt");
            File.WriteAllText(log, ex.ToString());
            MessageBox.Show($"{ex.Message}\n\nDetalle en {log}", "Inspector Data Matrix");
            return 1;
        }
    }
}
