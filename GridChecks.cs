using OpenCvSharp;
using ZXingCpp;

namespace Ilsan.DataMatrix;

internal static class GridChecks
{
    public static void Run()
    {
        const string text = "I20260422-014-00107;MAIN;EBR80757432;1;";
        using var reader = new BarcodeReader
        {
            Formats = new BarcodeFormats(new[] { BarcodeFormat.DataMatrix, BarcodeFormat.QRCode })
        };

        foreach (var format in new[] { BarcodeFormat.DataMatrix, BarcodeFormat.QRCode })
        {
            using var creator = new CreatorOptions(format);
            using var barcode = new Barcode(text, creator);
            using var options = new WriterOptions { Scale = 10, AddQuietZones = false };
            using var raw = barcode.ToImage(options);
            using var symbol = Mat.FromPixelData(raw.Height, raw.Width, MatType.CV_8UC1, raw.ToArray());
            int modules = raw.Width / options.Scale;

            // La perspectiva deforma los dos ejes y desplaza la cuarta esquina.
            Point2f[] src = { new(0, 0), new(raw.Width, 0), new(raw.Width, raw.Height), new(0, raw.Height) };
            Point2f[] target = { new(50, 20), new(178, 42), new(141, 175), new(25, 139) };
            using var map = Cv2.GetPerspectiveTransform(src, target);
            using var photo = new Mat();
            Cv2.WarpPerspective(symbol, photo, map, new Size(220, 200),
                InterpolationFlags.Linear, BorderTypes.Constant, Scalar.White);
            Cv2.GaussianBlur(photo, photo, new Size(5, 5), 0.85);
            Check(photo, target, modules, format);

            // Imagen pequeña no contigua, con mezcla entre módulos vecinos.
            int side = format == BarcodeFormat.DataMatrix ? 28 : 46;
            using var frame = new Mat(200, 240, MatType.CV_8UC1, Scalar.White);
            using var area = new Mat(frame, new Rect(18, 5, 180, 180));
            int a = (area.Width - side) / 2, b = a + side;
            using (var slot = new Mat(area, new Rect(a, a, side, side)))
                Cv2.Resize(symbol, slot, slot.Size(), 0, 0, InterpolationFlags.Area);
            Cv2.GaussianBlur(area, area, new Size(3, 3), 0.5);
            Check(area, new Point2f[] { new(a, a), new(b, a), new(b, b), new(a, b) }, modules, format);
        }

        using var blank = new Mat(100, 100, MatType.CV_8UC1, Scalar.White);
        if (GridReconstruction.Candidates(blank).Any())
            throw new InvalidOperationException("Retícula espuria en una imagen vacía.");

        void Check(Mat photo, Point2f[] target, int n, BarcodeFormat format)
        {
            string type = format == BarcodeFormat.DataMatrix ? "DataMatrix" : "QRCode";
            // Priorizar solo la rejilla para comprobar su conexión al lector y al Inspector.
            string key = $"rejilla {type} {n}x{n}";
            using var pipeline = new DataMatrixReader(new ReaderOptions
            {
                Learned = [key], Effort = Effort.Fast, UseLibDmtx = false, RescueSmallSymbols = false,
            });
            var read = pipeline.Inspect(photo);
            if (read.Results.SingleOrDefault() is not { } hit || hit.Text != text || hit.Stage != key ||
                hit.Format != type || hit.IsInferred || hit.Corners.Select((p, i) =>
                    new Point2f(p.X, p.Y).DistanceTo(target[i])).Max() >= 4)
                throw new InvalidOperationException($"Falló la integración de {key} con la lectura directa.");
            if (!pipeline.Trace(photo).Any(s => s.Label.Contains(key) && s.Text == text))
                throw new InvalidOperationException($"Falta la reconstrucción de {key} en Trace.");
            foreach (var candidate in GridReconstruction.Candidates(photo))
            {
                if (candidate.Symbology != type || candidate.Modules != n ||
                    candidate.Corners.Select((p, i) => new Point2f(p.X, p.Y).DistanceTo(target[i])).Max() >= 4)
                    continue;
                var image = candidate.Image;
                var view = new ImageView(image.Data, image.Width, image.Height, ImageFormat.Lum, (int)image.Step(), 1);
                bool found = false;
                foreach (var code in reader.From(view))
                {
                    using (code)
                        found |= code.Text == text && code.Format == format;
                }
                GC.KeepAlive(view);
                GC.KeepAlive(image);
                if (found)
                    return;
            }
            throw new InvalidOperationException($"No se reconstruyó la retícula de {type} en {photo.Size()}.");
        }
    }
}

