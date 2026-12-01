// Image converter (Alt+X): drop pictures on a format box and they are converted next to the original.
// Decoding uses Windows' own codecs (WIC, through WPF imaging, loaded only when something is converted),
// so anything Windows can open is accepted: JPG, PNG, WebP, HEIC/AVIF, JPEG XL, camera RAW, GIF, BMP,
// TIFF, ICO. PNG, JPG, GIF, BMP and TIFF are written by WIC too, ICO by hand; WebP and AVIF by the bundled
// libwebp / libavif encoders in tray\encoders, which only run while a conversion is going.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using Media = System.Windows.Media;
using Wic = System.Windows.Media.Imaging;

namespace KomorebiTray
{
    class TargetFormat
    {
        public string Name, Ext, Note;
        public TargetFormat(string name, string ext, string note) { Name = name; Ext = ext; Note = note; }
    }

    class ConvertException : Exception
    {
        public readonly bool Skipped;
        public ConvertException(string message) : base(message) { }
        public ConvertException(string message, bool skipped) : base(message) { Skipped = skipped; }
    }

    static class ImageConvert
    {
        // komorebi-tray.json, edited in Alt+C → Image converter
        public const string PrefLossless = "convert_lossless", PrefJpgQuality = "convert_jpg_quality";

        public static readonly TargetFormat[] Formats =
        {
            new TargetFormat("PNG", ".png", "lossless · transparency"),
            new TargetFormat("JPG", ".jpg", "max quality · no transparency"),
            new TargetFormat("WEBP", ".webp", "lossless · transparency"),
            new TargetFormat("AVIF", ".avif", "lossless · transparency"),
            new TargetFormat("ICO", ".ico", "icon · 16 to 256 px"),
            new TargetFormat("GIF", ".gif", "256 colours"),
            new TargetFormat("BMP", ".bmp", "uncompressed · opaque"),
            new TargetFormat("TIFF", ".tiff", "lossless · print"),
        };

        public static string EncoderDir { get { return Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "encoders"); } }

        static string Normal(string ext)
        {
            ext = (ext ?? "").ToLowerInvariant();
            if (ext == ".jpeg" || ext == ".jpe" || ext == ".jfif") return ".jpg";
            if (ext == ".tif") return ".tiff";
            return ext;
        }

        // Converts one file; returns the new file's path. progress: 0..1 for this file. thumb: called once
        // with a small preview (premultiplied ARGB) as soon as the picture is decoded.
        public static string Run(string src, TargetFormat f, bool lossless, int jpgQuality, Action<float> progress, Action<Bitmap> thumb)
        {
            if (Directory.Exists(src)) throw new ConvertException("folders can't be converted", true);
            if (!File.Exists(src)) throw new ConvertException("file not found");
            if (Normal(Path.GetExtension(src)) == f.Ext) throw new ConvertException("already " + f.Ext, true);
            progress(0.02f);

            Wic.BitmapDecoder dec;
            Wic.BitmapSource img;
            System.Collections.ObjectModel.ReadOnlyCollection<Media.ColorContext> colour = null;
            try
            {
                using (var fs = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    // The pixels exactly as stored; the colour profile travels along into the new file
                    // (converting colours on the way would change pixel values)
                    dec = Wic.BitmapDecoder.Create(fs, Wic.BitmapCreateOptions.IgnoreColorProfile | Wic.BitmapCreateOptions.PreservePixelFormat, Wic.BitmapCacheOption.OnLoad);
                    if (dec.Frames.Count == 0) throw new NotSupportedException();
                    try { colour = dec.Frames[0].ColorContexts; } catch { }
                    img = Orient(dec.Frames[0]);
                }
            }
            catch (ConvertException) { throw; }
            catch (Exception)
            {
                string ext = Path.GetExtension(src).ToLowerInvariant();
                string hint = ext == ".webp" ? " (install the WebP Image Extension from the Microsoft Store)"
                            : ext == ".heic" || ext == ".heif" || ext == ".avif" ? " (install the HEIF Image Extension from the Microsoft Store)"
                            : "";
                throw new ConvertException("Windows can't read this " + (ext.Length > 1 ? ext : "file") + hint);
            }
            bool animatedGif = dec is Wic.GifBitmapDecoder && dec.Frames.Count > 1;
            progress(0.18f);
            if (thumb != null) { try { thumb(Thumbnail(img, 460)); } catch { } }
            progress(0.22f);

            string dest = Destination(src, f.Ext);
            lastJpgQuality = Math.Max(1, Math.Min(100, jpgQuality));
            try
            {
                switch (f.Ext)
                {
                    case ".png": Save(new Wic.PngBitmapEncoder(), img, colour, dest); break;
                    case ".jpg": Save(new Wic.JpegBitmapEncoder { QualityLevel = Math.Max(1, Math.Min(100, jpgQuality)) }, Flatten(img), colour, dest); break;
                    case ".gif": Save(new Wic.GifBitmapEncoder(), img, null, dest); break;
                    // BMP's transparency is read by almost nothing, so like JPG it gets a white background
                    case ".bmp": Save(new Wic.BmpBitmapEncoder(), Flatten(img), null, dest); break;
                    case ".tiff": Save(new Wic.TiffBitmapEncoder { Compression = Wic.TiffCompressOption.Zip }, img, colour, dest); break;
                    case ".ico": WriteIco(img, dest); break;
                    case ".webp":
                        if (animatedGif)
                            Encode("gif2webp.exe", (lossless ? "-mt" : "-lossy -q 85 -m 6 -mt") + " \"" + src + "\" -o \"" + dest + "\"", progress, false, Megapixels(img) * dec.Frames.Count * 0.15);
                        else
                            ViaPng(img, colour, tmp => Encode("cwebp.exe", (lossless ? "-lossless -exact" : "-q 90 -m 6") + " -mt -metadata icc -progress \"" + tmp + "\" -o \"" + dest + "\"", progress, true, 0));
                        break;
                    case ".avif":
                        ViaPng(img, colour, tmp => Encode("avifenc.exe", (lossless ? "-l -s 7" : "-q 80 -s 6") + " -j all \"" + tmp + "\" \"" + dest + "\"", progress, false, Megapixels(img) * (lossless ? 1.2 : 0.5)));
                        break;
                    default: throw new ConvertException("unknown format");
                }
            }
            catch
            {
                try { if (File.Exists(dest) && new FileInfo(dest).Length == 0) File.Delete(dest); } catch { }
                try { if (File.Exists(dest)) File.Delete(dest); } catch { }
                throw;
            }
            progress(1f);
            return dest;
        }

        static double Megapixels(Wic.BitmapSource s) { return s.PixelWidth * (double)s.PixelHeight / 1e6; }

        // Rotates / mirrors as the EXIF orientation says, so the converted picture stands upright
        static Wic.BitmapSource Orient(Wic.BitmapFrame fr)
        {
            int o = 1;
            var md = fr.Metadata as Wic.BitmapMetadata;
            if (md != null)
                foreach (var q in new[] { "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}" })
                {
                    try { object v = md.GetQuery(q); if (v != null) { o = Convert.ToInt32(v); break; } } catch { }
                }
            if (o < 2 || o > 8) return fr;
            var tg = new Media.TransformGroup();
            if (o == 2 || o == 5 || o == 7) tg.Children.Add(new Media.ScaleTransform(-1, 1));
            if (o == 4) tg.Children.Add(new Media.ScaleTransform(1, -1));
            int angle = o == 3 ? 180 : (o == 6 || o == 7) ? 90 : (o == 5 || o == 8) ? 270 : 0;
            if (angle != 0) tg.Children.Add(new Media.RotateTransform(angle));
            var tb = new Wic.TransformedBitmap(fr, tg);
            tb.Freeze();
            return tb;
        }

        // Next to the original; "name (2).ext" when taken. Falls back to Pictures\Converted when the
        // original's folder can't be written (a zip, a read-only drive).
        static string Destination(string src, string ext)
        {
            string dir = Path.GetDirectoryName(src), name = Path.GetFileNameWithoutExtension(src);
            string p = Unique(dir, name, ext);
            try { using (new FileStream(p, FileMode.CreateNew, FileAccess.Write)) { } File.Delete(p); return p; }
            catch (Exception)
            {
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Converted");
                Directory.CreateDirectory(dir);
                return Unique(dir, name, ext);
            }
        }

        static string Unique(string dir, string name, string ext)
        {
            string p = Path.Combine(dir, name + ext);
            for (int i = 2; File.Exists(p); i++) p = Path.Combine(dir, name + " (" + i + ")" + ext);
            return p;
        }

        static void Save(Wic.BitmapEncoder enc, Wic.BitmapSource s, System.Collections.ObjectModel.ReadOnlyCollection<Media.ColorContext> colour, string path)
        {
            if (colour != null && colour.Count > 0)
            {
                // Not every encoder takes a colour profile: then the file is written without one
                try
                {
                    enc.Frames.Add(Wic.BitmapFrame.Create(s, null, null, colour));
                    using (var ms = new MemoryStream()) { enc.Save(ms); File.WriteAllBytes(path, ms.ToArray()); }
                    return;
                }
                catch (Exception) { if (File.Exists(path)) File.Delete(path); enc = (Wic.BitmapEncoder)Activator.CreateInstance(enc.GetType()); CopySettings(enc); }
            }
            enc.Frames.Add(Wic.BitmapFrame.Create(s));
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write)) enc.Save(fs);
        }

        // A fresh encoder of the same type loses its settings; only these two have any
        static int lastJpgQuality = 100;
        static void CopySettings(Wic.BitmapEncoder enc)
        {
            var j = enc as Wic.JpegBitmapEncoder; if (j != null) j.QualityLevel = lastJpgQuality;
            var t = enc as Wic.TiffBitmapEncoder; if (t != null) t.Compression = Wic.TiffCompressOption.Zip;
        }

        static void ViaPng(Wic.BitmapSource s, System.Collections.ObjectModel.ReadOnlyCollection<Media.ColorContext> colour, Action<string> run)
        {
            string dir = Path.Combine(Path.GetTempPath(), "komorebi-tray");
            Directory.CreateDirectory(dir);
            string tmp = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".png");
            try { Save(new Wic.PngBitmapEncoder(), s, colour, tmp); run(tmp); }
            finally { try { File.Delete(tmp); } catch { } }
        }

        // Runs a bundled encoder. cwebp reports its own percentage (-progress); the others get an estimate
        // that eases towards 95 % over the expected time.
        static void Encode(string exe, string args, Action<float> progress, bool reportsPercent, double expectedSeconds)
        {
            string path = Path.Combine(EncoderDir, exe);
            if (!File.Exists(path)) throw new ConvertException(exe + " is missing: run komorebi-tray-setup.exe again");
            var psi = new ProcessStartInfo(path, args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
                WorkingDirectory = EncoderDir
            };
            string last = "";
            float pct = 0;
            using (var p = Process.Start(psi))
            {
                p.OutputDataReceived += (s, e) => { };
                p.BeginOutputReadLine();
                var reader = new Thread(() =>
                {
                    var buf = new char[512];
                    var line = new StringBuilder();
                    int n;
                    try
                    {
                        while ((n = p.StandardError.Read(buf, 0, buf.Length)) > 0)
                            for (int i = 0; i < n; i++)
                            {
                                char c = buf[i];
                                if (c != '\r' && c != '\n') { line.Append(c); continue; }
                                string l = line.ToString().Trim();
                                line.Length = 0;
                                if (l.Length == 0) continue;
                                var m = Regex.Match(l, @"(\d{1,3})\s*%");
                                if (m.Success) pct = Math.Min(100, int.Parse(m.Groups[1].Value)) / 100f;
                                else last = l;
                            }
                    }
                    catch { }
                }) { IsBackground = true };
                reader.Start();
                var clock = Stopwatch.StartNew();
                double expected = Math.Max(0.4, expectedSeconds);
                while (!p.WaitForExit(40))
                {
                    float f = reportsPercent ? pct : (float)(0.95 * (1 - Math.Exp(-clock.Elapsed.TotalSeconds / expected)));
                    progress(0.25f + 0.72f * f);
                    if (clock.Elapsed.TotalMinutes > 10) { try { p.Kill(); } catch { } throw new ConvertException(exe + " took too long"); }
                }
                reader.Join(1000);
                if (p.ExitCode != 0) throw new ConvertException(Path.GetFileNameWithoutExtension(exe) + " failed" + (last.Length > 0 ? ": " + last : ""));
            }
        }

        static bool HasTransparency(Wic.BitmapSource s, out byte[] px, out int stride)
        {
            var c = new Wic.FormatConvertedBitmap(s, Media.PixelFormats.Bgra32, null, 0);
            stride = c.PixelWidth * 4;
            px = new byte[stride * c.PixelHeight];
            c.CopyPixels(px, stride, 0);
            for (int i = 3; i < px.Length; i += 4) if (px[i] != 255) return true;
            return false;
        }

        // JPG has no transparency: transparent parts become white
        static Wic.BitmapSource Flatten(Wic.BitmapSource s)
        {
            byte[] px; int stride;
            if (!HasTransparency(s, out px, out stride)) return s;
            for (int i = 0; i < px.Length; i += 4)
            {
                int a = px[i + 3];
                if (a == 255) continue;
                int inv = 255 - a;
                px[i] = (byte)((px[i] * a + 255 * inv + 127) / 255);
                px[i + 1] = (byte)((px[i + 1] * a + 255 * inv + 127) / 255);
                px[i + 2] = (byte)((px[i + 2] * a + 255 * inv + 127) / 255);
                px[i + 3] = 255;
            }
            var r = Wic.BitmapSource.Create(s.PixelWidth, s.PixelHeight, s.DpiX, s.DpiY, Media.PixelFormats.Bgr32, null, px, stride);
            r.Freeze();
            return r;
        }

        static Wic.BitmapSource Scaled(Wic.BitmapSource s, int maxSide)
        {
            int m = Math.Max(s.PixelWidth, s.PixelHeight);
            if (m <= maxSide) return s;
            double k = maxSide / (double)m;
            var tb = new Wic.TransformedBitmap(s, new Media.ScaleTransform(k, k));
            tb.Freeze();
            return tb;
        }

        // WIC pixels into a GDI+ bitmap (premultiplied, as the menu draws it)
        static Bitmap ToGdi(Wic.BitmapSource s, bool premultiplied)
        {
            var c = new Wic.FormatConvertedBitmap(s, premultiplied ? Media.PixelFormats.Pbgra32 : Media.PixelFormats.Bgra32, null, 0);
            var b = new Bitmap(c.PixelWidth, c.PixelHeight, premultiplied ? PixelFormat.Format32bppPArgb : PixelFormat.Format32bppArgb);
            var d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.WriteOnly, b.PixelFormat);
            try { c.CopyPixels(new System.Windows.Int32Rect(0, 0, c.PixelWidth, c.PixelHeight), d.Scan0, d.Stride * d.Height, d.Stride); }
            finally { b.UnlockBits(d); }
            return b;
        }

        public static Bitmap Thumbnail(Wic.BitmapSource s, int maxSide) { return ToGdi(Scaled(s, maxSide), true); }

        // A multi-size icon: 16 to 256 px, each a PNG (Vista+ icons), the picture centred on a square
        static void WriteIco(Wic.BitmapSource s, string path)
        {
            int[] sizes = { 16, 24, 32, 48, 64, 128, 256 };
            var images = new List<byte[]>();
            using (var src = ToGdi(Scaled(s, 512), false))
                foreach (int n in sizes)
                    using (var b = new Bitmap(n, n, PixelFormat.Format32bppArgb))
                    {
                        using (var g = Graphics.FromImage(b))
                        using (var ia = new ImageAttributes())
                        {
                            g.Clear(Color.Transparent);
                            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                            g.CompositingQuality = CompositingQuality.HighQuality;
                            ia.SetWrapMode(WrapMode.TileFlipXY);
                            float k = Math.Min(n / (float)src.Width, n / (float)src.Height);
                            int w = Math.Max(1, (int)Math.Round(src.Width * k)), h = Math.Max(1, (int)Math.Round(src.Height * k));
                            g.DrawImage(src, new Rectangle((n - w) / 2, (n - h) / 2, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
                        }
                        using (var ms = new MemoryStream()) { b.Save(ms, System.Drawing.Imaging.ImageFormat.Png); images.Add(ms.ToArray()); }
                    }
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var w = new BinaryWriter(fs))
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)images.Count);
                int offset = 6 + 16 * images.Count;
                for (int i = 0; i < images.Count; i++)
                {
                    int n = sizes[i];
                    w.Write((byte)(n >= 256 ? 0 : n)); w.Write((byte)(n >= 256 ? 0 : n));
                    w.Write((byte)0); w.Write((byte)0);
                    w.Write((short)1); w.Write((short)32);
                    w.Write(images[i].Length); w.Write(offset);
                    offset += images[i].Length;
                }
                foreach (var data in images) w.Write(data);
            }
        }

        public static string Size(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
            return (bytes / 1048576.0).ToString("0.0") + " MB";
        }
    }


    // ---- the menu
    // A collage of floating cards in the look of the X-Ray Gallery design: each card a thin white frame
    // around a smoked-glass panel, a white tag on its top-left corner, different sizes and shapes that
    // overlap and drift on their own slow paths. Dropping pictures on a card sends every other card away
    // and brings that one to the centre, where an accent line traces its frame as the conversion runs.

    class ConverterMenu : Form
    {
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT dst, ref SIZE size, IntPtr hdcSrc, ref POINT src, int key, ref BLENDFUNCTION blend, int flags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] static extern bool GdiFlush();
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int W, H; public SIZE(int w, int h) { W = w; H = h; } }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte Op, Flags, Alpha, Format; }
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight; public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }

        // The collage, logical px: x, y, width, height of each card in ImageConvert.Formats order
        // (PNG, JPG, WEBP, AVIF, ICO, GIF, BMP, TIFF). The large PNG card sits at the bottom of the stack.
        static readonly float[,] Layout =
        {
            { 330, 150, 320, 210 },
            { 190, 118, 124, 172 },
            { 240,  22, 150, 148 },
            { 600,  52, 205, 128 },
            {  58, 252, 190, 126 },
            { 630, 268, 140, 112 },
            {  30,  64, 118, 150 },
            { 455, 336, 172, 104 },
        };
        const float CompW = 830, CompH = 445;            // the collage's extent
        const float Margin = 56, HeadH = 46, FootH = 52;  // around it: room for the drift, header and footer
        const float Gap = 7;                               // between a card's white frame and its glass panel
        const float Drift = 20;                            // how far a card wanders, logical px
        const float CardPad = 22;                          // room around a cached card for its shadow and tag
        const float ExtPx = 30;                            // the extension's size, the same on every card

        enum Phase { Idle, Converting, Hold, Done, Error }

        class Spring
        {
            public float X, V;
            public Spring(float x) { X = x; }
            // Stiff, slightly under-damped: settles quickly with a small, satisfying overshoot
            public void Step(float target, float dt, float k, float d)
            {
                if (Math.Abs(target - X) < 0.0005f && Math.Abs(V) < 0.0005f) { X = target; V = 0; return; }
                float steps = Math.Max(1, (float)Math.Ceiling(dt / 0.008f)), h = dt / steps;
                for (int i = 0; i < steps; i++) { V += ((target - X) * k - V * d) * h; X += V * h; }
            }
        }

        class Box
        {
            public TargetFormat F;
            public int Index;
            public float W, H;                         // px
            public PointF Home;                        // centre, px
            public Spring Scale = new Spring(1), Focus = new Spring(0);
            public float Fade = 1, Hover, Content, Shake, Delay;
            public Bitmap Face, Thumb;
            public Bitmap[] Cards = new Bitmap[16];   // the card pre-drawn at each quarter-pixel offset
            public float Seed;
            public PointF[] Loop; public float[] LoopLen;
        }

        class Job
        {
            public string[] Files;
            public TargetFormat F;
            public bool Lossless;
            public int Quality;
            public volatile int Index;
            public volatile float FileProgress;
            public volatile bool Finished;
            public readonly List<string> Outputs = new List<string>();
            public readonly List<string> Errors = new List<string>();
            public int Skipped;
            public float Progress { get { return Files.Length == 0 ? 1 : Math.Min(1, (Index + FileProgress) / Files.Length); } }
        }

        static ConverterMenu current;

        readonly float S;
        readonly List<Box> boxes = new List<Box>();
        readonly Stopwatch clock = Stopwatch.StartNew();
        Rectangle screenRect;
        IntPtr screenDc, memDc, dib, oldObj, bits;
        Bitmap surface;
        Graphics gfx;
        Color accent;
        Font noteFont, tagFont, headFont, footFont, capFont;
        PointF stage;                                   // where the chosen card goes: the collage's centre

        double lastFrame, opened, closingAt = -1;
        Phase phase = Phase.Idle;
        double phaseAt;
        int active = -1, hoverBox = -1, dropBox = -1;
        bool dragging, draggingOut, closeHover;
        double dragLeftAt = -1;
        float prog, accentVis, pulse;
        Job job;
        string footer = "", footerSub = "";
        Point downAt;
        bool down;
        bool lossless = true;
        int jpgQuality = 100;

        public static bool IsOpen { get { return current != null && !current.IsDisposed; } }

        public static void Toggle()
        {
            if (IsOpen) { current.BeginClose(); return; }
            current = new ConverterMenu();
            current.Open();
        }

        public static void CloseIfOpen() { if (IsOpen) current.BeginClose(); }

        ConverterMenu()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            KeyPreview = true;
            AllowDrop = true;
            using (var g = CreateGraphics()) S = g.DpiX / 96f;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80000 | 0x80 | 0x8;   // WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST
                return cp;
            }
        }

        protected override void OnPaint(PaintEventArgs e) { }
        protected override void OnPaintBackground(PaintEventArgs e) { }

        float P(float v) { return v * S; }

        Font Mono(float px, bool bold) { return new Font(Theme.Mono.FontFamily, px * S, bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel); }

        // ---- open / close

        void Open()
        {
            var prefs = AccentBorder.LoadPrefs();
            object v;
            Theme.Refresh(AccentBorder.Follows(prefs));
            accent = Theme.Accent;
            lossless = !prefs.TryGetValue(ImageConvert.PrefLossless, out v) || Convert.ToBoolean(v);
            jpgQuality = prefs.TryGetValue(ImageConvert.PrefJpgQuality, out v) ? Convert.ToInt32(v) : 100;

            noteFont = Mono(10, false); tagFont = Mono(9, true);
            headFont = Mono(11.5f, true); footFont = Mono(11.5f, false); capFont = Mono(10.5f, true);

            int W = (int)Math.Ceiling(P(CompW + 2 * Margin)), H = (int)Math.Ceiling(P(Margin + HeadH + CompH + FootH + Margin));
            var area = Screen.FromPoint(Control.MousePosition).WorkingArea;
            screenRect = new Rectangle(area.X + (area.Width - W) / 2, area.Y + (area.Height - H) / 2, W, H);
            Bounds = screenRect;
            stage = new PointF(P(Margin + CompW / 2), P(Margin + HeadH + CompH / 2));

            for (int i = 0; i < ImageConvert.Formats.Length && i < Layout.GetLength(0); i++)
            {
                var b = new Box
                {
                    F = ImageConvert.Formats[i], Index = i,
                    W = P(Layout[i, 2]), H = P(Layout[i, 3]),
                    Home = new PointF(P(Margin + Layout[i, 0] + Layout[i, 2] / 2), P(Margin + HeadH + Layout[i, 1] + Layout[i, 3] / 2)),
                    Seed = i * 2.399f
                };
                b.Face = RenderFace(b);
                BuildLoop(b);
                boxes.Add(b);
            }
            CreateSurface();
            IdleFooter();

            var h = Handle;
            opened = lastFrame = clock.Elapsed.TotalMilliseconds;
            Render();
            Show();
            Native.AllowSetForegroundWindow(-1);
            SetForegroundWindow(Handle);
            Activate();
            StartPacer();
        }

        void BeginClose()
        {
            if (closingAt >= 0) return;
            closingAt = clock.Elapsed.TotalMilliseconds;
        }

        void Finish()
        {
            pacing = false;
            Hide();
            foreach (var b in boxes)
            {
                if (b.Face != null) b.Face.Dispose();
                if (b.Thumb != null) b.Thumb.Dispose();
                foreach (var cb in b.Cards) if (cb != null) cb.Dispose();
            }
            boxes.Clear();
            if (headStrip != null) headStrip.Dispose();
            if (footStrip != null) footStrip.Dispose();
            foreach (var f in new[] { noteFont, tagFont, headFont, footFont, capFont }) if (f != null) f.Dispose();
            DestroySurface();
            if (current == this) current = null;
            Close();
            Dispose();
            Native.Trim();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { BeginClose(); e.Handled = true; return; }
            base.OnKeyDown(e);
        }

        // ---- surface: one top-down premultiplied DIB that GDI+ draws into and UpdateLayeredWindow reads,
        // so a frame costs no copies or allocations

        void CreateSurface()
        {
            screenDc = GetDC(IntPtr.Zero);
            memDc = CreateCompatibleDC(screenDc);
            var bmi = new BITMAPINFOHEADER { biSize = 40, biWidth = screenRect.Width, biHeight = -screenRect.Height, biPlanes = 1, biBitCount = 32 };
            dib = CreateDIBSection(screenDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
            oldObj = SelectObject(memDc, dib);
            surface = new Bitmap(screenRect.Width, screenRect.Height, screenRect.Width * 4, PixelFormat.Format32bppPArgb, bits);
            gfx = Graphics.FromImage(surface);
            gfx.SmoothingMode = SmoothingMode.AntiAlias;
            gfx.PixelOffsetMode = PixelOffsetMode.HighQuality;
            gfx.InterpolationMode = InterpolationMode.Bilinear;
            gfx.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        }

        void DestroySurface()
        {
            if (gfx != null) gfx.Dispose();
            if (surface != null) surface.Dispose();
            if (memDc != IntPtr.Zero) { SelectObject(memDc, oldObj); DeleteDC(memDc); }
            if (dib != IntPtr.Zero) DeleteObject(dib);
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
            gfx = null; surface = null; memDc = dib = screenDc = IntPtr.Zero;
        }

        void Push()
        {
            GdiFlush();
            var size = new SIZE(screenRect.Width, screenRect.Height);
            var src = new POINT(0, 0);
            var dst = new POINT(screenRect.X, screenRect.Y);
            var blend = new BLENDFUNCTION { Op = 0, Flags = 0, Alpha = 255, Format = 1 };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, 2);
        }

        string NoteFor(TargetFormat f)
        {
            if (f.Name == "JPG") return "quality " + jpgQuality + " · opaque";
            if ((f.Name == "WEBP" || f.Name == "AVIF") && !lossless) return "high quality · transparency";
            return f.Note;
        }

        // The extension in big letters, sized to its card, and the note when it fits: drawn once per card
        Bitmap RenderFace(Box box)
        {
            int w = (int)Math.Ceiling(box.W), h = (int)Math.Ceiling(box.H);
            var b = new Bitmap(Math.Max(1, w), Math.Max(1, h), PixelFormat.Format32bppPArgb);
            // One size and weight on every card: bold Cascadia Mono, drawn as a path with a thin outline of
            // its own colour so the strokes are as heavy on a small card as on the large one
            using (var g = Graphics.FromImage(b))
            using (var path = new GraphicsPath(FillMode.Winding))   // Cascadia's glyphs overlap: alternate fill cuts holes
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap })
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                path.AddString(box.F.Ext.ToUpperInvariant(), Theme.Mono.FontFamily, (int)FontStyle.Bold, P(ExtPx), new RectangleF(0, 0, w, h), sf);
                g.FillPath(Brushes.White, path);
                using (var pen = new Pen(Color.White, P(0.9f)) { LineJoin = LineJoin.Round }) g.DrawPath(pen, path);
            }
            return b;
        }

        // The frame as a polyline in card-local coordinates, starting at the top-left corner and running
        // clockwise, with the distance along it at each point: the progress line follows it
        void BuildLoop(Box b)
        {
            float x0 = -b.W / 2, y0 = -b.H / 2, x1 = b.W / 2, y1 = b.H / 2;
            var pts = new List<PointF>();
            Action<float, float, float, float> line = (ax, ay, bx, by) =>
            {
                int n = Math.Max(2, (int)(Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay)) / P(3)));
                for (int i = 0; i < n; i++) pts.Add(new PointF(ax + (bx - ax) * i / n, ay + (by - ay) * i / n));
            };
            line(x0, y0, x1, y0); line(x1, y0, x1, y1); line(x1, y1, x0, y1); line(x0, y1, x0, y0);
            pts.Add(new PointF(x0, y0));
            b.Loop = pts.ToArray();
            b.LoopLen = new float[b.Loop.Length];
            for (int i = 1; i < b.Loop.Length; i++)
            {
                float dx = b.Loop[i].X - b.Loop[i - 1].X, dy = b.Loop[i].Y - b.Loop[i - 1].Y;
                b.LoopLen[i] = b.LoopLen[i - 1] + (float)Math.Sqrt(dx * dx + dy * dy);
            }
        }

        // ---- animation

        double frameAt = -1;   // the refresh the current frame is for (set by the pacer)
        double Now { get { return frameAt >= 0 ? frameAt : clock.Elapsed.TotalMilliseconds; } }

        static float Smooth(float t) { t = Math.Max(0, Math.Min(1, t)); return 1 - (float)Math.Pow(1 - t, 3); }

        static void Ease(ref float v, float target, float dt, float rate)
        {
            if (Math.Abs(v - target) < 0.002f) { v = target; return; }
            v += (target - v) * Math.Min(1, dt * rate);
        }

        // Each card rises in 40 ms after the one before; all leave together
        float Appear(int i)
        {
            double t = Now;
            float a = Smooth((float)((t - opened - i * 40) / 340));
            if (closingAt >= 0) a *= 1 - Smooth((float)((t - closingAt) / closeMs));
            return a;
        }

        bool Busy { get { return phase == Phase.Converting || phase == Phase.Hold; } }

        void Step()
        {
            if (IsDisposed) return;
            double now = Now;
            float dt = (float)Math.Min(0.05, (now - lastFrame) / 1000.0);
            lastFrame = now;
            if (dragLeftAt >= 0 && now - dragLeftAt > 140) { dragging = false; dropBox = -1; dragLeftAt = -1; }

            UpdatePhase(now, dt);

            double since = now - phaseAt;
            // After a successful conversion the menu fades out as it is: the other cards stay gone and the
            // chosen one stays in the centre (nothing springs back during the fade)
            bool finishing = phase == Phase.Done && closingAt >= 0;
            for (int i = 0; i < boxes.Count; i++)
            {
                var b = boxes[i];
                float scale = 1, fade = 1, focus = 0;
                if (active >= 0 && (Busy || finishing))
                {
                    // The others shrink away one after another, nearest first; the chosen card comes forward
                    if (i == active) { scale = FocusScale(b); focus = 1; }
                    else if (since > b.Delay || finishing) { scale = 0; fade = 0; }
                }
                else if (dragging) { scale = i == dropBox ? 1.06f : 0.95f; fade = i == dropBox ? 1 : 0.75f; }
                else if (i == active && (phase == Phase.Done || phase == Phase.Error)) scale = 1.04f;
                if (!Busy && !dragging && i == hoverBox) scale *= 1.03f;
                // Coming back after a conversion: staggered too
                if (!Busy && !finishing && i != active && b.Scale.X < 0.5f && since < b.Delay) { scale = b.Scale.X; fade = b.Fade; }
                b.Scale.Step(scale, dt, 230, 20);
                b.Focus.Step(focus, dt, 120, 17);
                Ease(ref b.Fade, fade, dt, 9);
                Ease(ref b.Hover, (i == hoverBox && !dragging) || i == dropBox ? 1 : 0, dt, 12);
                Ease(ref b.Content, i == active && b.Thumb != null && phase != Phase.Idle ? 1 : 0, dt, 9);
                b.Shake = Math.Max(0, b.Shake - dt * 1.8f);
                if (b.Content <= 0.001f && i != active && b.Thumb != null) { b.Thumb.Dispose(); b.Thumb = null; }
            }

            Render();
            if (closingAt >= 0 && now - closingAt > closeMs + 10) { Finish(); return; }
        }

        // ---- frame pacing: a background thread waits for each display refresh (DwmFlush) and asks for a
        // frame every ~16.7 ms, so frames land on vsync at a steady 60 fps on 60, 120 or 240 Hz screens
        // (a WinForms timer ticks at 64 Hz and beats against the refresh rate, which reads as judder)

        Thread pacer;
        volatile bool pacing, framePending;
        float closeMs = 180;

        void StartPacer()
        {
            pacing = true;
            pacer = new Thread(() =>
            {
                var sw = Stopwatch.StartNew();
                double last = -100;
                while (pacing)
                {
                    double before = sw.Elapsed.TotalMilliseconds;
                    if (Native.DwmFlush() != 0 || sw.Elapsed.TotalMilliseconds - before < 1) Thread.Sleep(4);   // no composition: plain sleep
                    double t = sw.Elapsed.TotalMilliseconds;
                    if (t - last < 15.5 || framePending) continue;
                    last = t;
                    framePending = true;
                    // Positions are computed for the refresh this frame will be shown on, not for whenever
                    // the UI thread gets to it, so every step of the drift is the same size
                    double shownAt = clock.Elapsed.TotalMilliseconds + 16.7;
                    try { BeginInvoke((MethodInvoker)(() => { framePending = false; if (!pacing) return; frameAt = shownAt; Step(); })); }
                    catch { framePending = false; }
                }
            }) { IsBackground = true, Name = "converter frames", Priority = ThreadPriority.AboveNormal };
            pacer.Start();
        }

        // How big the chosen card gets in the centre: about the size of the large card, whatever its shape
        float FocusScale(Box b) { return Math.Max(1.15f, Math.Min(P(380) / b.W, P(270) / b.H)); }

        // Stagger by distance to the chosen card: the nearest go (and come back) first
        void SetDelays()
        {
            if (active < 0) return;
            var a = boxes[active].Home;
            foreach (var b in boxes)
            {
                float dx = b.Home.X - a.X, dy = b.Home.Y - a.Y;
                b.Delay = (float)Math.Sqrt(dx * dx + dy * dy) / S * 0.22f;
            }
        }

        void UpdatePhase(double now, float dt)
        {
            switch (phase)
            {
                case Phase.Converting:
                {
                    // At least ~0.9 s for one file (a little more per extra file), so even an instant
                    // conversion draws a full, readable loop; slower ones follow the real progress
                    double minMs = Math.Min(2400, 900 + 140 * (job.Files.Length - 1));
                    float target = Math.Min(job.Progress, (float)((now - phaseAt - 250) / minMs));
                    if (!job.Finished) target = Math.Min(target, 0.985f);
                    prog += (Math.Max(0, target) - prog) * Math.Min(1, dt * 7);
                    accentVis = 1;
                    int shown = Math.Min(job.Files.Length, job.Index + 1);
                    footer = "Converting " + Path.GetFileName(job.Files[Math.Min(job.Index, job.Files.Length - 1)]) + "  →  " + job.F.Ext;
                    footerSub = job.Files.Length > 1 ? shown + " of " + job.Files.Length : "";
                    if (job.Finished && prog > 0.993f)
                    {
                        prog = 1;
                        if (job.Outputs.Count == 0) Fail(job.Errors.Count > 0 ? job.Errors[0] : "nothing converted");
                        else { phase = Phase.Hold; phaseAt = now; pulse = 0; Summarise(); }
                    }
                    break;
                }
                case Phase.Hold:
                    // The loop closed: a beat to see it complete, then the whole menu fades away quickly
                    if (now - phaseAt > 120) { phase = Phase.Done; phaseAt = now; closeMs = 160; BeginClose(); }
                    break;
                case Phase.Error:
                    if (now - phaseAt > 2600)
                    {
                        Ease(ref accentVis, 0, dt, 8);
                        if (accentVis <= 0.01f) { phase = Phase.Idle; active = -1; accentVis = 0; prog = 0; phaseAt = now; IdleFooter(); }
                    }
                    break;
            }
        }

        void IdleFooter()
        {
            footer = "Drop pictures on a format";
            footerSub = "saved next to the original" + (lossless ? " · lossless where the format allows" : "");
        }

        void Summarise()
        {
            string first = job.Outputs[0];
            long size = 0;
            foreach (var o in job.Outputs) try { size += new FileInfo(o).Length; } catch { }
            footer = job.Outputs.Count == 1 ? "Saved " + Path.GetFileName(first) + "  ·  " + ImageConvert.Size(size)
                                            : "Saved " + job.Outputs.Count + " pictures  ·  " + ImageConvert.Size(size);
            int failed = job.Errors.Count, skipped = job.Skipped;
            string extra = failed > 0 ? failed + " failed (" + job.Errors[0] + ")  ·  " : skipped > 0 ? skipped + " skipped  ·  " : "";
            footerSub = extra + "drag the card out to move it, or click it to show it in Explorer";
        }

        void Fail(string message)
        {
            phase = Phase.Error;
            phaseAt = Now;
            accentVis = 1;
            prog = 1;
            if (active >= 0) boxes[active].Shake = 1;
            footer = message.Length > 0 ? char.ToUpper(message[0]) + message.Substring(1) : "Couldn't convert";
            footerSub = job != null && job.Files.Length > 1 ? "none of the " + job.Files.Length + " pictures were converted" : "";
        }

        // ---- layout

        // Where a card is now: its home plus a slow organic wander (two sines per axis at unrelated speeds),
        // pulled towards the stage while it is the chosen one
        PointF Centre(Box b)
        {
            float t = (float)(Now / 1000.0), s = b.Seed;
            float dx = (float)(Math.Sin(t * 0.47 + s) * 0.7 + Math.Sin(t * 0.83 + s * 1.9) * 0.3);
            float dy = (float)(Math.Cos(t * 0.39 + s * 1.3) * 0.7 + Math.Sin(t * 0.71 + s * 0.6) * 0.3);
            float f = Math.Max(0, Math.Min(1.2f, b.Focus.X));
            float wander = P(Drift) * (1 - 0.75f * Math.Min(1, f));
            float x = b.Home.X + dx * wander, y = b.Home.Y + dy * wander;
            x += (stage.X - x) * f; y += (stage.Y - y) * f;
            if (b.Shake > 0) x += (float)Math.Sin(b.Shake * 38) * P(8) * b.Shake;
            return new PointF(x, y + P(18) * (1 - Appear(b.Index)));
        }

        float ScaleOf(Box b) { return Math.Max(0, b.Scale.X) * (0.94f + 0.06f * Appear(b.Index)); }

        // Bottom to top: the stack order, then the card under the cursor or a drag, then the chosen one
        List<Box> DrawOrder()
        {
            var list = new List<Box>(boxes);
            int lift = dragging ? dropBox : hoverBox;
            if (lift >= 0 && lift != active) { var h = boxes[lift]; list.Remove(h); list.Add(h); }
            if (active >= 0) { var a = boxes[active]; list.Remove(a); list.Add(a); }
            return list;
        }

        // ---- rendering

        void Render()
        {
            if (gfx == null) return;
            var g = gfx;
            g.ResetTransform();
            g.ResetClip();
            // Alpha 1 everywhere: invisible, but the whole window takes the drag and the clicks
            g.Clear(Color.FromArgb(1, 0, 0, 0));

            float all = 1;
            if (closingAt >= 0) all = 1 - Smooth((float)((Now - closingAt) / closeMs));
            Strip(g, ref headStrip, ref headKey, closeHover ? "h" : "-", P(Margin) - P(6), P(34), DrawHeader, all * Smooth((float)((Now - opened) / 260)));
            foreach (var b in DrawOrder()) DrawBox(g, b);
            // No status line: only a failed conversion says why, until the cards come back
            if (phase == Phase.Error)
                Strip(g, ref footStrip, ref footKey, "!" + footer + "\n" + footerSub, FooterTop - P(4), P(36), DrawFooter, all * Smooth((float)((Now - phaseAt) / 200)));
            Push();
        }

        static Color A(Color c, float a) { return Color.FromArgb(Math.Max(0, Math.Min(255, (int)(c.A * a))), c.R, c.G, c.B); }

        static GraphicsPath Pill(RectangleF r)
        {
            var p = new GraphicsPath();
            float d = r.Height;
            p.AddArc(r.X, r.Y, d, d, 90, 180);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 180);
            p.CloseFigure();
            return p;
        }

        void DrawPill(Graphics g, RectangleF r, float alpha)
        {
            using (var p = Pill(r))
            {
                using (var br = new SolidBrush(A(Color.FromArgb(170, 14, 14, 16), alpha))) g.FillPath(br, p);
                using (var pen = new Pen(A(Color.FromArgb(46, 255, 255, 255), alpha), P(1))) g.DrawPath(pen, p);
            }
        }

        // Header and footer are drawn into a strip only when their text changes; a frame just copies it
        Bitmap headStrip, footStrip;
        string headKey, footKey;

        void Strip(Graphics g, ref Bitmap bmp, ref string key, string newKey, float top, float height, Action<Graphics, float> draw, float alpha)
        {
            if (alpha <= 0.01f) return;
            int y = (int)Math.Floor(top), h = (int)Math.Ceiling(height);
            if (bmp == null || key != newKey)
            {
                if (bmp == null) bmp = new Bitmap(screenRect.Width, h, PixelFormat.Format32bppPArgb);
                using (var sg = Graphics.FromImage(bmp))
                {
                    sg.Clear(Color.Transparent);
                    sg.SmoothingMode = SmoothingMode.AntiAlias;
                    sg.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    sg.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    sg.TranslateTransform(0, -y);
                    draw(sg, 1);
                }
                key = newKey;
            }
            var st = g.Save();
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            DrawFaded(g, bmp, new RectangleF(0, y, bmp.Width, bmp.Height), alpha);
            g.Restore(st);
        }

        float FooterTop { get { return P(Margin + HeadH + CompH) + P(14); } }

        RectangleF CloseRect { get { return new RectangleF(P(Margin + CompW) - P(112), P(Margin) - P(2), P(112), P(26)); } }

        void DrawHeader(Graphics g, float a)
        {
            var cr = CloseRect;
            DrawPill(g, cr, a * (closeHover ? 1.25f : 1));
            using (var br = new SolidBrush(A(Color.FromArgb(closeHover ? 240 : 170, 255, 255, 255), a)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("esc  ·  alt+x", noteFont, br, cr, sf);
        }

        void DrawFooter(Graphics g, float a)
        {
            float top = FooterTop;
            string sep = footerSub.Length > 0 ? "   ·   " : "";
            var mainSize = g.MeasureString(footer, footFont);
            var subSize = g.MeasureString(sep + footerSub, footFont);
            float maxW = screenRect.Width - P(2 * Margin);
            float w = Math.Min(maxW, mainSize.Width + subSize.Width + P(26));
            var r = new RectangleF((screenRect.Width - w) / 2, top, w, P(28));
            DrawPill(g, r, a);
            Color main = phase == Phase.Error ? Theme.Danger : Color.FromArgb(235, 255, 255, 255);
            float ty = r.Y + (r.Height - mainSize.Height) / 2, sx = r.X + P(13);
            using (var br = new SolidBrush(A(main, a))) g.DrawString(footer, footFont, br, sx, ty);
            if (footerSub.Length > 0)
                using (var br = new SolidBrush(A(Color.FromArgb(150, 255, 255, 255), a)))
                using (var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                {
                    float x2 = sx + mainSize.Width - P(4);
                    g.DrawString(sep + footerSub, footFont, br, new RectangleF(x2, ty, r.Right - x2 - P(10), mainSize.Height), sf);
                }
        }

        void DrawBox(Graphics g, Box b)
        {
            int i = b.Index;
            float appear = Appear(i);
            float sc = ScaleOf(b);
            float alpha = appear * b.Fade;
            if (appear <= 0.005f || sc <= 0.01f || alpha <= 0.01f) return;
            var c = Centre(b);
            // A card at rest is one cached image, moved by the drift: a frame then costs a few bitmap copies
            bool rest = Math.Abs(sc - 1) < 0.003f && b.Hover < 0.003f && b.Content < 0.003f && b.Shake <= 0
                        && !(i == active && phase != Phase.Idle && phase != Phase.Done);
            if (rest)
            {
                // Sub-pixel drift without resampling every frame: each card is pre-drawn at quarter-pixel
                // offsets (made as they are first needed) and the right one is copied onto whole pixels,
                // so the motion moves in 1/4 px steps instead of jumping a whole pixel at a time
                float cw = (float)Math.Ceiling(b.W + 2 * P(CardPad)), ch = (float)Math.Ceiling(b.H + 2 * P(CardPad));
                float x = c.X - cw / 2f, y = c.Y - ch / 2f;
                int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
                int qx = (int)Math.Round((x - ix) * Phases), qy = (int)Math.Round((y - iy) * Phases);
                if (qx == Phases) { qx = 0; ix++; }
                if (qy == Phases) { qy = 0; iy++; }
                int k = qy * Phases + qx;
                if (b.Cards[k] == null) b.Cards[k] = RenderCard(b, qx / (float)Phases, qy / (float)Phases);
                var card = b.Cards[k];
                if (alpha >= 0.995f) { g.DrawImageUnscaled(card, ix, iy); return; }
                var st = g.Save();
                g.PixelOffsetMode = PixelOffsetMode.None;
                g.CompositingQuality = CompositingQuality.HighSpeed;
                DrawFaded(g, card, new RectangleF(ix, iy, card.Width, card.Height), alpha);
                g.Restore(st);
                return;
            }
            var saved = g.Save();
            g.TranslateTransform(c.X, c.Y);
            g.ScaleTransform(sc, sc);
            DrawCard(g, b, alpha, false);
            // Progress: an accent line tracing the white frame clockwise from the top-left corner
            if (i == active && accentVis > 0.005f && phase != Phase.Idle && phase != Phase.Done)
                DrawProgress(g, b, phase == Phase.Error ? Theme.Danger : accent, prog, accentVis * alpha);
            DrawTag(g, b, alpha);
            g.Restore(saved);
        }

        const int Phases = 4;   // quarter-pixel positions per axis for the cached cards

        Bitmap RenderCard(Box b, float fx, float fy)
        {
            int w = (int)Math.Ceiling(b.W + 2 * P(CardPad)) + 1, h = (int)Math.Ceiling(b.H + 2 * P(CardPad)) + 1;
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.TranslateTransform((float)Math.Ceiling(b.W + 2 * P(CardPad)) / 2f + fx, (float)Math.Ceiling(b.H + 2 * P(CardPad)) / 2f + fy);
                DrawCard(g, b, 1);
            }
            return bmp;
        }

        // Shadow, white frame, glass panel with its content, and the tag, centred on the origin
        void DrawCard(Graphics g, Box b, float alpha) { DrawCard(g, b, alpha, true); }

        void DrawCard(Graphics g, Box b, float alpha, bool withTag)
        {
            int i = b.Index;
            var r = new RectangleF(-b.W / 2, -b.H / 2, b.W, b.H);

            // A soft shadow under the whole card: it floats above the desktop
            using (var br = new SolidBrush(A(Color.FromArgb(26, 0, 0, 0), alpha))) g.FillRectangle(br, r.X - P(2), r.Y + P(6), r.Width + P(4), r.Height + P(4));
            using (var br = new SolidBrush(A(Color.FromArgb(18, 0, 0, 0), alpha))) g.FillRectangle(br, r.X - P(6), r.Y + P(4), r.Width + P(12), r.Height + P(12));

            // Smoked glass right up to the frame, a little lighter at the top
            using (var br = new SolidBrush(A(Color.FromArgb((int)(150 + 30 * b.Hover), 14, 14, 17), alpha))) g.FillRectangle(br, r);
            using (var lg = new LinearGradientBrush(new RectangleF(r.X, r.Y - 1, r.Width, r.Height * 0.5f + 2), A(Color.FromArgb((int)(22 + 14 * b.Hover), 255, 255, 255), alpha), Color.FromArgb(0, 255, 255, 255), 90f))
                g.FillRectangle(lg, r.X, r.Y, r.Width, r.Height * 0.5f);

            // Content: the extension, or the picture once one is dropped here
            float content = Smooth(b.Content);
            if (content < 0.999f && b.Face != null)
            {
                float fs = 1 + 0.06f * content;
                var fr = new RectangleF(-r.Width * fs / 2, -r.Height * fs / 2, r.Width * fs, r.Height * fs);
                DrawFaded(g, b.Face, fr, alpha * (1 - content));
            }
            if (content > 0.001f && b.Thumb != null)
            {
                // The picture covers the whole card up to the frame: scaled to fill, the overflow cropped
                float k = Math.Max(r.Width / b.Thumb.Width, r.Height / b.Thumb.Height) * (1.05f - 0.05f * content);
                float tw = b.Thumb.Width * k, th = b.Thumb.Height * k;
                var tr = new RectangleF(-tw / 2, -th / 2, tw, th);
                var st = g.Save();
                g.SetClip(r, CombineMode.Intersect);
                DrawFaded(g, b.Thumb, tr, alpha * content);
                g.Restore(st);
            }

            // The frame: always white
            using (var pen = new Pen(A(Color.FromArgb((int)(205 + 50 * b.Hover), 255, 255, 255), alpha), P(1.2f))) g.DrawRectangle(pen, r.X, r.Y, r.Width, r.Height);

            if (withTag) DrawTag(g, b, alpha);
        }

        // The tag: a small white label on the frame's top-left corner, dark text; always the top layer of
        // its card, above the progress line too
        void DrawTag(Graphics g, Box b, float alpha)
        {
            int i = b.Index;
            var r = new RectangleF(-b.W / 2, -b.H / 2, b.W, b.H);
            // Centred on the glyphs' real ink (MeasureString pads text unevenly), so the label sits exactly in its box
            string tag = (i + 1).ToString("00") + " · " + b.F.Name;
            using (var path = new GraphicsPath(FillMode.Winding))
            {
                path.AddString(tag, Theme.Mono.FontFamily, (int)FontStyle.Bold, P(9), PointF.Empty, StringFormat.GenericTypographic);
                var ink = path.GetBounds();
                var tagRect = new RectangleF(r.X + P(3), r.Y - P(6), (float)Math.Round(ink.Width + P(8)), (float)Math.Round(P(12)));
                using (var br = new SolidBrush(A(Color.FromArgb(235, 255, 255, 255), alpha))) g.FillRectangle(br, tagRect);
                using (var m = new Matrix())
                {
                    m.Translate(tagRect.X + (tagRect.Width - ink.Width) / 2 - ink.X, tagRect.Y + (tagRect.Height - ink.Height) / 2 - ink.Y);
                    path.Transform(m);
                }
                using (var br = new SolidBrush(A(Color.FromArgb(235, 16, 16, 18), alpha))) g.FillPath(br, path);
            }
        }

        void DrawFaded(Graphics g, Bitmap bmp, RectangleF dst, float a)
        {
            if (a <= 0.004f) return;
            if (a >= 0.995f) { g.DrawImage(bmp, dst); return; }
            using (var ia = new ImageAttributes())
            {
                ia.SetColorMatrix(new ColorMatrix { Matrix33 = a });
                g.DrawImage(bmp, new[] { dst.Location, new PointF(dst.Right, dst.Top), new PointF(dst.Left, dst.Bottom) },
                            new RectangleF(0, 0, bmp.Width, bmp.Height), GraphicsUnit.Pixel, ia);
            }
        }

        void DrawProgress(Graphics g, Box b, Color col, float p, float a)
        {
            var loop = b.Loop; var loopLen = b.LoopLen;
            float total = loopLen[loopLen.Length - 1], len = total * Math.Max(0, Math.Min(1, p));
            if (len < P(1)) return;
            var pts = new List<PointF>();
            for (int k = 0; k < loop.Length; k++)
            {
                if (loopLen[k] <= len) { pts.Add(loop[k]); continue; }
                float seg = loopLen[k] - loopLen[k - 1], f = seg > 0 ? (len - loopLen[k - 1]) / seg : 0;
                pts.Add(new PointF(loop[k - 1].X + (loop[k].X - loop[k - 1].X) * f, loop[k - 1].Y + (loop[k].Y - loop[k - 1].Y) * f));
                break;
            }
            if (pts.Count < 2) return;
            var arr = pts.ToArray();
            // The border itself fills up: a line exactly as thin as the white frame, laid over it
            using (var pen = new Pen(A(col, a), P(1.2f)) { StartCap = LineCap.Square, EndCap = LineCap.Flat, LineJoin = LineJoin.Miter }) g.DrawLines(pen, arr);
        }

        // ---- hit testing

        RectangleF RectOf(Box b)
        {
            var c = Centre(b);
            float sc = ScaleOf(b);
            return new RectangleF(c.X - b.W / 2 * sc, c.Y - b.H / 2 * sc, b.W * sc, b.H * sc);
        }

        int BoxAt(Point client)
        {
            var order = DrawOrder();
            for (int k = order.Count - 1; k >= 0; k--)
            {
                var b = order[k];
                if (b.Fade < 0.3f || b.Scale.X < 0.3f) continue;
                if (RectOf(b).Contains(client)) return b.Index;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            hoverBox = BoxAt(e.Location);
            closeHover = CloseRect.Contains(e.Location);
            Cursor = closeHover || (hoverBox == active && hoverBox >= 0 && phase == Phase.Done) ? Cursors.Hand : Cursors.Default;
            // Drag the result out of its card into any folder or app
            if (down && phase == Phase.Done && active >= 0 && job != null && (Math.Abs(e.X - downAt.X) > 5 || Math.Abs(e.Y - downAt.Y) > 5))
            {
                down = false;
                var files = new System.Collections.Specialized.StringCollection();
                foreach (var o in job.Outputs) if (File.Exists(o)) files.Add(o);
                if (files.Count == 0) return;
                var data = new DataObject();
                data.SetFileDropList(files);
                draggingOut = true;
                try { DoDragDrop(data, DragDropEffects.Copy | DragDropEffects.Move); }
                finally { draggingOut = false; }
            }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hoverBox = -1; closeHover = false; }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            down = true;
            downAt = e.Location;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!down || e.Button != MouseButtons.Left) return;
            down = false;
            if (CloseRect.Contains(e.Location)) { BeginClose(); return; }
            int at = BoxAt(e.Location);
            if (at >= 0 && at == active && phase == Phase.Done && job != null && job.Outputs.Count > 0)
            {
                string o = job.Outputs[0];
                if (File.Exists(o)) Run.Shell("explorer.exe", "/select,\"" + o + "\"");
                else { footer = "That picture was moved"; footerSub = ""; }
                return;
            }
            if (at < 0 && e.Y > P(Margin + HeadH) - P(10) && e.Y < FooterTop) BeginClose();   // a click on empty space
        }

        // ---- drop

        static string[] Files(DragEventArgs e)
        {
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return null;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            return files != null && files.Length > 0 ? files : null;
        }

        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            dragLeftAt = -1;
            if (draggingOut || Busy || Files(e) == null || closingAt >= 0) { e.Effect = DragDropEffects.None; return; }
            dragging = true;
            OnDragOver(e);
        }

        protected override void OnDragOver(DragEventArgs e)
        {
            base.OnDragOver(e);
            if (draggingOut || Busy || !dragging) { e.Effect = DragDropEffects.None; return; }
            dropBox = BoxAt(PointToClient(new Point(e.X, e.Y)));
            e.Effect = dropBox >= 0 ? DragDropEffects.Copy : DragDropEffects.None;
            if (dropBox >= 0)
            {
                footer = "Release to convert to " + boxes[dropBox].F.Ext;
                var files = Files(e);
                footerSub = files != null && files.Length > 1 ? files.Length + " files" : "";
            }
            else { footer = "Drop on a format"; footerSub = ""; }
        }

        protected override void OnDragLeave(EventArgs e)
        {
            base.OnDragLeave(e);
            dragLeftAt = Now;
            if (!Busy && phase != Phase.Done && phase != Phase.Error) IdleFooter();
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            var files = Files(e);
            int at = BoxAt(PointToClient(new Point(e.X, e.Y)));
            dragging = false; dropBox = -1; dragLeftAt = -1;
            if (files == null || at < 0 || Busy || draggingOut) return;
            Start(at, files);
        }

        void Start(int at, string[] files)
        {
            if (active >= 0 && boxes[active].Thumb != null) { boxes[active].Thumb.Dispose(); boxes[active].Thumb = null; boxes[active].Content = 0; }
            active = at;
            SetDelays();
            phase = Phase.Converting;
            phaseAt = Now;
            prog = 0; pulse = 0; accentVis = 1;
            var j = new Job { Files = files, F = boxes[at].F, Lossless = lossless, Quality = jpgQuality };
            job = j;
            var t = new Thread(() => Work(j)) { IsBackground = true, Name = "convert" };
            t.SetApartmentState(ApartmentState.STA);
            t.Start();
            Activate();
        }

        void Work(Job j)
        {
            for (int i = 0; i < j.Files.Length; i++)
            {
                j.Index = i;
                j.FileProgress = 0;
                try
                {
                    string o = ImageConvert.Run(j.Files[i], j.F, j.Lossless, j.Quality, p => j.FileProgress = p, bmp => Post(() =>
                    {
                        if (IsDisposed || job != j || active < 0) { bmp.Dispose(); return; }
                        var b = boxes[active];
                        if (b.Thumb != null) b.Thumb.Dispose();
                        b.Thumb = bmp;
                    }, bmp));
                    lock (j) j.Outputs.Add(o);
                    Log.Write("converted " + Path.GetFileName(j.Files[i]) + " -> " + Path.GetFileName(o));
                }
                catch (ConvertException ex)
                {
                    lock (j) { if (ex.Skipped) j.Skipped++; j.Errors.Add(ex.Message); }
                }
                catch (Exception ex)
                {
                    lock (j) j.Errors.Add(ex.Message);
                    Log.Write("convert: " + ex.Message);
                }
            }
            j.FileProgress = 1;
            j.Index = j.Files.Length - 1;
            j.Finished = true;
        }

        void Post(MethodInvoker a, IDisposable orDispose)
        {
            try { if (!IsDisposed && IsHandleCreated) { BeginInvoke(a); return; } } catch { }
            if (orDispose != null) orDispose.Dispose();
        }
    }
}
