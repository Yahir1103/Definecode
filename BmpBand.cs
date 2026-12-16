using System.Buffers;
using System.Buffers.Binary;
using OpenCvSharp;

namespace Ilsan.DataMatrix;

public sealed partial class InspectionModel
{
    // Solo BMP BGRA sin comprimir y perfiles absolutos. El lector normal siempre
    // conserva la última palabra si el recorte no contiene la pareja completa.
    private InspectionReport? InspectBand(string path)
    {
        if (_zones != null || _settings.OnlyZones || _settings.BoardPart(_name, path) == null ||
            _settings.Profiles.Count != 2 || !_settings.Profiles.Any(p => p is { FormatRegion: true }) ||
            !_settings.Profiles.Any(p => p is { Pattern: "SERIAL", Zone: 0, RelativeToAnchor: false, SizePx: >= 6 and <= 800 }) ||
            !Path.GetExtension(path).Equals(".bmp", StringComparison.OrdinalIgnoreCase))
            return null;
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[54];
        if (file.Length < 54) return null;
        file.ReadExactly(header);
        if (header[0] != 'B' || header[1] != 'M' || BinaryPrimitives.ReadInt32LittleEndian(header[10..]) != 54 ||
           BinaryPrimitives.ReadInt32LittleEndian(header[14..]) != 40 ||
           BinaryPrimitives.ReadInt16LittleEndian(header[26..]) != 1 ||
           BinaryPrimitives.ReadInt16LittleEndian(header[28..]) != 32 ||
           BinaryPrimitives.ReadInt32LittleEndian(header[30..]) != 0) return null;
        int w = BinaryPrimitives.ReadInt32LittleEndian(header[18..]);
        int h = BinaryPrimitives.ReadInt32LittleEndian(header[22..]);
        if (w is < 512 or > 16384 || h is < 512 or > 16384 || file.Length != 54 + 4L * w * h) return null;
        var zones = _settings.Profiles.Select(p => p.Area(w, h)).ToArray();
        if (zones.Any(r => r.Width < 12 || r.Height < 12)) return null;
        int x = zones.Min(r => r.X), y = zones.Min(r => r.Y);
        int width = zones.Max(r => r.Right) - x, height = zones.Max(r => r.Bottom) - y;
        int stride = 4 * w, bytes = stride * height;
        if (height > h / 2 || bytes > 64 * 1024 * 1024) return null;
        byte[] data = ArrayPool<byte>.Shared.Rent(bytes);
        try
        {
            file.Position = 54L + (h - y - height) * stride;
            file.ReadExactly(data.AsSpan(0, bytes));
            using var strip = Mat.FromPixelData(height, w, MatType.CV_8UC4, data);
            using var crop = new Mat(strip, new Rect(x, 0, width, height));
            using var frame = new Mat();
            Cv2.CvtColor(crop, frame, ColorConversionCodes.BGRA2BGR);
            Cv2.Flip(frame, frame, FlipMode.X);
            var opts = _settings.OptionsFor(_name, path, frame, null, out _);
            using var reader = new DataMatrixReader(opts with
            {
                Profiles = opts.Profiles.Select(p => p with { OffsetX = p.OffsetX - x, OffsetY = p.OffsetY - y }).ToArray(),
                Formats = [],
                UseLibDmtx = false,
                RescueSmallSymbols = false,
                ReconstructGrid = false,
                Effort = Effort.Fast
            });
            var hit = reader.Inspect(frame);
            if (hit.Decision.Status != "OK" || hit.Results.Count != 2 ||
                hit.Results.Any(r => r.IsInferred || r.Trimmed || r.Corners.Any(p => p.X < 5 || p.Y < 5 || p.X >= width - 5 || p.Y >= height - 5)))
                return null;
            return hit with
            {
                Results = hit.Results.Select(r => r with { Corners = r.Corners.Select(p => new Point(p.X + x, p.Y + y)).ToArray() }).ToArray()
            };
        }
        finally { ArrayPool<byte>.Shared.Return(data); }
    }
}
