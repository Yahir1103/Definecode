using OpenCvSharp;
using OpenCvSharp.Extensions;
using Point = System.Drawing.Point;
using Size = System.Drawing.Size;
using Color = System.Drawing.Color;

namespace Ilsan.DataMatrix.Inspector;

/// <summary>Solo usa la evidencia de la lectura elegida. Nunca vuelve a inferir el texto.</summary>
internal sealed class ModuleExplorer : Form
{
    private readonly ComboBox codes = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 370 };
    private readonly ComboBox mode = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 220 };
    private readonly Label details = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly Label cell = new() { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft };
    private readonly PictureBox photo = new() { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom };
    private readonly Panel grid = new Surface { Dock = DockStyle.Fill, TabStop = true };
    private readonly CodeResult[] hits;
    private readonly Mat image;
    private Rect area;
    private int selected;
    private bool pinned;
    private ModuleEvidence Data => hits[Math.Max(0, codes.SelectedIndex)].Evidence!;
    private sealed class Surface : Panel { public Surface() { DoubleBuffered = true; } }

    internal ModuleExplorer(CodeResult[] results, Mat source)
    {
        hits = results; image = source;
        Text = "Data Matrix · Evidencia de la deducción";
        StartPosition = FormStartPosition.CenterParent; ClientSize = new Size(1000, 725);
        MinimumSize = new Size(760, 590);
        BackColor = Color.FromArgb(13, 28, 43); ForeColor = Color.WhiteSmoke;
        Font = new Font("Segoe UI", 10);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 6, Padding = new Padding(18) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        foreach (int h in new[] { 44, 59, 32, 0, 62, 68 })
            layout.RowStyles.Add(new RowStyle(h == 0 ? SizeType.Percent : SizeType.Absolute, h == 0 ? 100 : h));
        void Wide(Control c, int y) { layout.Controls.Add(c, 0, y); layout.SetColumnSpan(c, 2); }
        var bar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        mode.Items.AddRange(["Diferencias entre finalistas", "Sensibilidad óptica", "Ganador", "Segundo candidato"]);
        foreach (var r in hits) codes.Items.Add($"{r.PatternName} · {r.Text}");
        bar.Controls.AddRange([codes, mode]);
        Wide(bar, 0); Wide(details, 1);
        Label Title(string s) => new() { Text = s, ForeColor = Color.Aquamarine, TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill };
        layout.Controls.Add(Title("Recorte original"), 0, 2);
        layout.Controls.Add(Title("Cuadrícula orientada"), 1, 2);
        layout.Controls.Add(photo, 0, 3); layout.Controls.Add(grid, 1, 3);
        Wide(cell, 4);
        Wide(new Label { Text = "El recuadro azul sitúa la celda en ambas vistas. Haz clic para fijarla o usa las flechas. El naranja marca diferencias entre candidatos. La sensibilidad va de rojo a verde según el efecto óptico de cambiar la celda. No expresa una probabilidad.", Dock = DockStyle.Fill, ForeColor = Color.LightSteelBlue }, 5);
        Controls.Add(layout);
        photo.Paint += PaintSelection;
        grid.Paint += PaintGrid;
        grid.MouseMove += (_, e) => { if (!pinned) SelectCell(e.Location); };
        grid.MouseClick += (_, e) => { SelectCell(e.Location); pinned = !pinned; RefreshCell(); };
        grid.Resize += (_, _) => grid.Invalidate();
        mode.SelectedIndexChanged += (_, _) => { if (codes.SelectedIndex >= 0) RefreshCell(); };
        codes.SelectedIndexChanged += (_, _) => Reload();
        KeyPreview = true;
        KeyDown += (_, e) =>
        {
            int n = Data.Side;
            if (e.KeyCode == Keys.Escape) { Close(); return; }
            int offset = e.KeyCode switch { Keys.Left => -1, Keys.Right => 1, Keys.Down => n, Keys.Up => -n, _ => 0 };
            if (offset != 0 && !mode.DroppedDown && !codes.DroppedDown)
            {
                e.Handled = true; selected = Math.Clamp(selected + offset, 0, n * n - 1); pinned = true; RefreshCell();
            }
        };
        mode.SelectedIndex = 0; codes.SelectedIndex = 0;
    }

    private void Reload()
    {
        var hit = hits[codes.SelectedIndex];
        var box = Cv2.BoundingRect(hit.Corners);
        int pad = (int)Math.Ceiling(Data.PitchPx * 3);
        area = new Rect(box.X - pad, box.Y - pad, box.Width + 2 * pad, box.Height + 2 * pad)
            .Intersect(new Rect(0, 0, image.Width, image.Height));
        using var crop = new Mat(image, area);
        using var big = new Mat();
        Cv2.Resize(crop, big, new OpenCvSharp.Size(), 8, 8, InterpolationFlags.Nearest);
        photo.Image?.Dispose(); photo.Image = BitmapConverter.ToBitmap(big);
        details.Text = $"Deducida · margen {hit.Margin:0.00}× · {Data.Side} × {Data.Side} módulos · {Data.Different.Count(x => x)} diferencias · {(Data.Expanded ? "búsqueda ampliada" : "búsqueda inicial")}\r\n{Data.Summary}";
        pinned = false; selected = Math.Max(0, Array.IndexOf(Data.Different, true)); RefreshCell();
    }
    private (int X, int Y, int Pixel) LayoutGrid()
    {
        int p = Math.Max(1, (Math.Min(grid.Width, grid.Height) - 8) / Data.Side);
        return ((grid.Width - p * Data.Side) / 2, (grid.Height - p * Data.Side) / 2, p);
    }
    private void SelectCell(Point pt)
    {
        var (x, y, p) = LayoutGrid();
        int n = Data.Side;
        if (pt.X < x || pt.Y < y || pt.X >= x + p * n || pt.Y >= y + p * n) return;
        selected = (pt.Y - y) / p * n + (pt.X - x) / p; RefreshCell();
    }
    private void RefreshCell()
    {
        int n = Data.Side;
        bool dark = Data.Dark[selected], diff = Data.Different[selected];
        string comparison = mode.SelectedIndex == 3 ? $"Segundo candidato · {Data.RunnerUpText}"
            : diff ? "Los dos candidatos difieren aquí." : "Los dos candidatos coinciden aquí.";
        string scale = Data.OtherScale is double alt ? $"verificación {alt:0.00}×" : "verificación desactivada";
        cell.Text = $"Fila {selected / n + 1} · columna {selected % n + 1}     Ganador {(dark ? 1 : 0)}     Segundo {(dark ^ diff ? 1 : 0)}     Sensibilidad {Data.Sensitivity[selected]}/255     {(pinned ? "Fijado" : "")}\r\n" +
            $"Escala inicial {Data.Scale:0.00}× · {scale} · {comparison}";
        photo.Invalidate();
        grid.Invalidate();
    }
    private void PaintSelection(object? sender, PaintEventArgs args)
    {
        if (photo.Image == null || area.Width <= 0 || area.Height <= 0 || codes.SelectedIndex < 0) return;
        var corners = hits[codes.SelectedIndex].Corners;
        if (corners.Length != 4) return;
        float scale = Math.Min((float)photo.ClientSize.Width / area.Width, (float)photo.ClientSize.Height / area.Height);
        float x = (photo.ClientSize.Width - scale * area.Width) / 2;
        float y = (photo.ClientSize.Height - scale * area.Height) / 2;
        int n = Data.Side, col = selected % n, row = selected / n;
        PointF At(int i, int j)
        {
            float u = (float)i / n, v = (float)j / n;
            float Lerp(float a, float b, float c, float d) => (1 - v) * ((1 - u) * a + u * b) + v * ((1 - u) * d + u * c);
            float px = Lerp(corners[0].X, corners[1].X, corners[2].X, corners[3].X);
            float py = Lerp(corners[0].Y, corners[1].Y, corners[2].Y, corners[3].Y);
            return new PointF(x + scale * (px - area.X), y + scale * (py - area.Y));
        }
        using var outline = new Pen(Color.DeepSkyBlue, 2);
        args.Graphics.DrawPolygon(outline, new[] { At(col, row), At(col + 1, row), At(col + 1, row + 1), At(col, row + 1) });
    }

    private void PaintGrid(object? sender, PaintEventArgs args)
    {
        var (x, y, p) = LayoutGrid();
        var m = Data;
        using var brush = new SolidBrush(Color.White);
        using var border = new Pen(Color.DeepSkyBlue, 3);
        for (int i = 0; i < m.Dark.Length; i++)
        {
            var r = new Rectangle(x + i % m.Side * p, y + i / m.Side * p, p - 1, p - 1);
            bool dark = m.Dark[i] ^ (mode.SelectedIndex == 3 && m.Different[i]);
            int v = m.Sensitivity[i];
            brush.Color = mode.SelectedIndex switch
            {
                0 when m.Different[i] => dark ? Color.DarkOrange : Color.PeachPuff,
                1 => Color.FromArgb(242 - v * 2 / 3, 58 + v * 2 / 3, 66 + v / 3),
                _ => dark ? Color.FromArgb(2, 6, 10) : Color.WhiteSmoke
            };
            args.Graphics.FillRectangle(brush, r);
            if (i == selected) args.Graphics.DrawRectangle(border, r);
        }
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) photo.Image?.Dispose();
        base.Dispose(disposing);
    }
}
