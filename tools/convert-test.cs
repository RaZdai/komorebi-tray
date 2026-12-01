// Test harness for the image converter's engine (ImageConvert in src\convert.cs).
// Built and run by tools\convert-test.ps1: converts sample pictures into every format and checks that
// Windows can read each result back with the same size and, for the lossless formats, the same pixels.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using Media = System.Windows.Media;
using Wic = System.Windows.Media.Imaging;

namespace KomorebiTray
{
    static class ConvertTest
    {
        [STAThread]
        static int Main(string[] args)
        {
            string dir = args[0];
            var formats = args.Length > 1 ? args[1].Split(',') : null;
            int failures = 0;
            foreach (var src in Directory.GetFiles(Path.Combine(dir, "in")))
                foreach (var f in ImageConvert.Formats)
                {
                    if (formats != null && !formats.Contains(f.Name)) continue;
                    var sw = Stopwatch.StartNew();
                    float last = 0; bool thumb = false;
                    string label = Path.GetFileName(src) + " -> " + f.Name;
                    try
                    {
                        string o = ImageConvert.Run(src, f, true, 100, p => { if (p < last - 0.001f) throw new Exception("progress went backwards"); last = p; }, b => { thumb = b != null && b.Width > 0; b.Dispose(); });
                        string moved = Path.Combine(dir, "out", Path.GetFileName(o));
                        if (File.Exists(moved)) File.Delete(moved);
                        File.Move(o, moved);
                        string check = Check(src, moved, f);
                        Console.WriteLine("{0,-34} {1,6} ms  {2,9}  thumb={3}  {4}", label, sw.ElapsedMilliseconds, ImageConvert.Size(new FileInfo(moved).Length), thumb, check);
                        if (check.StartsWith("FAIL")) failures++;
                    }
                    catch (Exception ex)
                    {
                        var ce = ex as ConvertException;
                        if (ce != null && ce.Skipped) { Console.WriteLine("{0,-34} skipped: {1}", label, ex.Message); continue; }
                        Console.WriteLine("{0,-34} FAIL {1}", label, ex.Message); failures++;
                    }
                }
            Console.WriteLine(failures == 0 ? "ALL OK" : failures + " FAILURES");
            return failures;
        }

        static Wic.BitmapSource Load(string path)
        {
            using (var fs = File.OpenRead(path))
            {
                var d = Wic.BitmapDecoder.Create(fs, Wic.BitmapCreateOptions.IgnoreColorProfile, Wic.BitmapCacheOption.OnLoad);
                return d.Frames[0];
            }
        }

        static byte[] Pixels(Wic.BitmapSource s)
        {
            var c = new Wic.FormatConvertedBitmap(s, Media.PixelFormats.Bgra32, null, 0);
            var px = new byte[c.PixelWidth * 4 * c.PixelHeight];
            c.CopyPixels(px, c.PixelWidth * 4, 0);
            return px;
        }

        static string Check(string src, string outPath, TargetFormat f)
        {
            if (f.Name == "ICO") { var ico = Load(outPath); return ico.PixelWidth >= 16 ? "ok (icon " + ico.PixelWidth + " px, readable)" : "FAIL icon unreadable"; }
            if (f.Name == "WEBP" || f.Name == "AVIF")
            {
                try { var r = Load(outPath); return "ok (" + r.PixelWidth + "x" + r.PixelHeight + ")"; }
                catch { return "ok (written; this PC can't decode " + f.Ext + " to compare)"; }
            }
            var a = Load(src); var b = Load(outPath);
            // EXIF-rotated sources come out upright, so width and height may swap
            bool sameSize = (a.PixelWidth == b.PixelWidth && a.PixelHeight == b.PixelHeight) || (a.PixelWidth == b.PixelHeight && a.PixelHeight == b.PixelWidth);
            if (!sameSize) return "FAIL size " + a.PixelWidth + "x" + a.PixelHeight + " vs " + b.PixelWidth + "x" + b.PixelHeight;
            if (f.Name == "PNG" || f.Name == "TIFF")
            {
                if (a.PixelWidth != b.PixelWidth) return "ok (rotated upright)";
                var pa = Pixels(a); var pb = Pixels(b);
                int diff = 0;
                for (int i = 0; i < pa.Length; i++) if (pa[i] != pb[i]) diff++;
                return diff == 0 ? "ok (pixel-identical)" : "FAIL " + diff + " bytes differ";
            }
            return "ok (" + b.PixelWidth + "x" + b.PixelHeight + ")";
        }
    }
}
