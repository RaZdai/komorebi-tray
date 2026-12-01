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

        // Layout, logical px (× S)
        const float BoxW = 188, BoxH = 132, Gap = 26, Margin = 40, HeadH = 40, FootH = 44, Radius = 10;
        const int Cols = 4;

        enum Phase { Idle, Converting, Hold, Done, Error }

        class Spring
        {
            public float X, V;
            public Spring(float x) { X = x; }
            // Stiff, slightly under-damped: settles quickly with a small, satisfying overshoot
            public bool Step(float target, float dt, float k, float d)
            {
                if (Math.Abs(target - X) < 0.0005f && Math.Abs(V) < 0.0005f) { X = target; V = 0; return false; }
                float steps = Math.Max(1, (float)Math.Ceiling(dt / 0.008f)), h = dt / steps;
                for (int i = 0; i < steps; i++) { V += ((target - X) * k - V * d) * h; X += V * h; }
                return true;
            }
        }

        class Box
        {
            public TargetFormat F;
            public PointF Home;                       // centre, px
            public Spring Scale = new Spring(1);
            public float Fade = 1, Hover, Content, Shake;
            public Bitmap Face, Thumb, Card;
            public float Seed;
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
        readonly System.Windows.Forms.Timer tick = new System.Windows.Forms.Timer();
        readonly Stopwatch clock = Stopwatch.StartNew();
        Rectangle screenRect;
        IntPtr screenDc, memDc, dib, oldObj, bits;
        Bitmap surface;
        Graphics gfx;
        PointF[] loop;
        float[] loopLen;
        Color accent;
        Font extFont, noteFont, tagFont, headFont, footFont, capFont;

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
            tick.Tick += (s, e) => Step();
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

            extFont = Mono(40, true); noteFont = Mono(10.5f, false); tagFont = Mono(10, false);
            headFont = Mono(11.5f, true); footFont = Mono(11.5f, false); capFont = Mono(10.5f, true);

            float gridW = Cols * BoxW + (Cols - 1) * Gap, rows = (float)Math.Ceiling(ImageConvert.Formats.Length / (double)Cols);
            float gridH = rows * BoxH + (rows - 1) * Gap;
            int W = (int)Math.Ceiling(P(gridW + 2 * Margin)), H = (int)Math.Ceiling(P(Margin + HeadH + gridH + FootH + Margin));
            var area = Screen.FromPoint(Control.MousePosition).WorkingArea;
            screenRect = new Rectangle(area.X + (area.Width - W) / 2, area.Y + (area.Height - H) / 2, W, H);
            Bounds = screenRect;

            for (int i = 0; i < ImageConvert.Formats.Length; i++)
            {
                int c = i % Cols, r = i / Cols;
                var b = new Box
                {
                    F = ImageConvert.Formats[i],
                    Home = new PointF(P(Margin + c * (BoxW + Gap) + BoxW / 2), P(Margin + HeadH + r * (BoxH + Gap) + BoxH / 2)),
                    Seed = i * 1.618f
                };
                b.Face = RenderFace(b.F);
                boxes.Add(b);
            }
            BuildLoop();
            CreateSurface();
            footer = "Drop pictures on a format";
            footerSub = "saved next to the original" + (lossless ? " · lossless where the format allows" : "");

            var h = Handle;
            opened = lastFrame = clock.Elapsed.TotalMilliseconds;
            Render();
            Show();
            Native.AllowSetForegroundWindow(-1);
            SetForegroundWindow(Handle);
            Activate();
            tick.Interval = 15;
            tick.Start();
        }

        void BeginClose()
        {
            if (closingAt >= 0) return;
            closingAt = clock.Elapsed.TotalMilliseconds;
            tick.Interval = 15;
        }

        void Finish()
        {
            tick.Stop();
            Hide();
            foreach (var b in boxes) { if (b.Face != null) b.Face.Dispose(); if (b.Thumb != null) b.Thumb.Dispose(); if (b.Card != null) b.Card.Dispose(); }
            if (headStrip != null) headStrip.Dispose();
            if (footStrip != null) footStrip.Dispose();
            boxes.Clear();
            foreach (var f in new[] { extFont, noteFont, tagFont, headFont, footFont, capFont }) if (f != null) f.Dispose();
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

        // The extension in big letters and its note, drawn once per box
        Bitmap RenderFace(TargetFormat f)
        {
            int w = (int)Math.Ceiling(P(BoxW)), h = (int)Math.Ceiling(P(BoxH));
            var b = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(b))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                using (var br = new SolidBrush(Color.White))
                    g.DrawString(f.Ext.ToUpperInvariant(), extFont, br, new RectangleF(0, -P(8), w, h), sf);
                using (var br = new SolidBrush(Color.FromArgb(150, 255, 255, 255)))
                    g.DrawString(f.Name == "JPG" ? "quality " + jpgQuality + " · opaque" : (f.Name == "WEBP" || f.Name == "AVIF") && !lossless ? "high quality · transparency" : f.Note,
                                 noteFont, br, new RectangleF(0, h * 0.5f + P(18), w, P(20)), sf);
            }
            return b;
        }

        // The border as a polyline in box-local coordinates, starting at the top-left corner and running
        // clockwise, with the distance along it at each point: the progress line follows it
        void BuildLoop()
        {
            float w = P(BoxW), h = P(BoxH), r = P(Radius), x0 = -w / 2, y0 = -h / 2, x1 = w / 2, y1 = h / 2;
            var pts = new List<PointF>();
            Action<float, float, float, float> line = (ax, ay, bx, by) =>
            {
                int n = Math.Max(2, (int)(Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay)) / P(3)));
                for (int i = 0; i < n; i++) pts.Add(new PointF(ax + (bx - ax) * i / n, ay + (by - ay) * i / n));
            };
            Action<float, float, float> arc = (cx, cy, start) =>
            {
                for (int i = 0; i < 10; i++)
                {
                    double a = (start + 90.0 * i / 10) * Math.PI / 180;
                    pts.Add(new PointF(cx + r * (float)Math.Cos(a), cy + r * (float)Math.Sin(a)));
                }
            };
            line(x0 + r, y0, x1 - r, y0); arc(x1 - r, y0 + r, 270);
            line(x1, y0 + r, x1, y1 - r); arc(x1 - r, y1 - r, 0);
            line(x1 - r, y1, x0 + r, y1); arc(x0 + r, y1 - r, 90);
            line(x0, y1 - r, x0, y0 + r); arc(x0 + r, y0 + r, 180);
            pts.Add(new PointF(x0 + r, y0));
            loop = pts.ToArray();
            loopLen = new float[loop.Length];
            for (int i = 1; i < loop.Length; i++)
            {
                float dx = loop[i].X - loop[i - 1].X, dy = loop[i].Y - loop[i - 1].Y;
                loopLen[i] = loopLen[i - 1] + (float)Math.Sqrt(dx * dx + dy * dy);
            }
        }

        static GraphicsPath Rounded(RectangleF r, float rad)
        {
            var p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        // ---- animation

        double Now { get { return clock.Elapsed.TotalMilliseconds; } }

        static float Smooth(float t) { t = Math.Max(0, Math.Min(1, t)); return 1 - (float)Math.Pow(1 - t, 3); }

        static void Ease(ref float v, float target, float dt, float rate)
        {
            if (Math.Abs(v - target) < 0.002f) { v = target; return; }
            v += (target - v) * Math.Min(1, dt * rate);
        }

        // Each box rises in 35 ms after the one before; all leave together
        float Appear(int i)
        {
            double t = Now;
            float a = Smooth((float)((t - opened - i * 35) / 300));
            if (closingAt >= 0) a *= 1 - Smooth((float)((t - closingAt) / 170));
            return a;
        }

        void Step()
        {
            if (IsDisposed) return;
            double now = Now;
            float dt = (float)Math.Min(0.05, (now - lastFrame) / 1000.0);
            lastFrame = now;
            if (dragLeftAt >= 0 && now - dragLeftAt > 140) { dragging = false; dropBox = -1; dragLeftAt = -1; }

            UpdatePhase(now, dt);

            for (int i = 0; i < boxes.Count; i++)
            {
                var b = boxes[i];
                bool busy = phase == Phase.Converting || phase == Phase.Hold;
                float scale = 1, fade = 1;
                if (active >= 0 && busy) { scale = i == active ? 1.10f : 0.84f; fade = i == active ? 1 : 0.42f; }
                else if (dragging) { scale = i == dropBox ? 1.07f : 0.97f; fade = i == dropBox ? 1 : 0.8f; }
                else if (i == active && (phase == Phase.Done || phase == Phase.Error)) scale = 1.03f;
                if (!busy && !dragging && i == hoverBox) scale *= 1.025f;
                b.Scale.Step(scale, dt, 260, 21);
                Ease(ref b.Fade, fade, dt, 10);
                Ease(ref b.Hover, (i == hoverBox && !dragging) || i == dropBox ? 1 : 0, dt, 12);
                Ease(ref b.Content, i == active && b.Thumb != null && phase != Phase.Idle ? 1 : 0, dt, 9);
                b.Shake = Math.Max(0, b.Shake - dt * 1.8f);
                if (b.Content <= 0.001f && i != active && b.Thumb != null) { b.Thumb.Dispose(); b.Thumb = null; }
            }

            Render();
            if (closingAt >= 0 && now - closingAt > 180) { Finish(); return; }
            // 60 fps while something moves; 30 fps for the idle float
            bool lively = closingAt >= 0 || now - opened < 700 || dragging || phase == Phase.Converting || phase == Phase.Hold || phase == Phase.Error;
            int want = lively ? 15 : 50;
            if (tick.Interval != want) tick.Interval = want;
        }

        void UpdatePhase(double now, float dt)
        {
            switch (phase)
            {
                case Phase.Converting:
                {
                    // At least ~0.65 s for one file (a little more per extra file), so even an instant
                    // conversion draws a full, readable loop; slower ones follow the real progress
                    double minMs = Math.Min(2200, 650 + 140 * (job.Files.Length - 1));
                    float target = Math.Min(job.Progress, (float)((now - phaseAt) / minMs));
                    if (!job.Finished) target = Math.Min(target, 0.985f);
                    prog += (target - prog) * Math.Min(1, dt * 7);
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
                    pulse = Math.Min(1, pulse + dt / 0.6f);
                    if (now - phaseAt > 380) Ease(ref accentVis, 0, dt, 6);
                    if (accentVis <= 0.01f) { accentVis = 0; phase = Phase.Done; phaseAt = now; }
                    break;
                case Phase.Error:
                    if (now - phaseAt > 2600)
                    {
                        Ease(ref accentVis, 0, dt, 8);
                        if (accentVis <= 0.01f) { phase = Phase.Idle; active = -1; accentVis = 0; prog = 0; IdleFooter(); }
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

        // ---- rendering

        PointF Centre(Box b, int i)
        {
            float t = (float)(Now / 1000.0);
            float dx = (float)Math.Sin(t * 0.55 + b.Seed) * P(2.4f) + (float)Math.Sin(t * 1.3 + b.Seed * 2) * P(0.6f);
            float dy = (float)Math.Cos(t * 0.43 + b.Seed * 1.7) * P(3.2f);
            if (b.Shake > 0) dx += (float)Math.Sin(b.Shake * 38) * P(7) * b.Shake;
            float a = Appear(i);
            return new PointF(b.Home.X + dx, b.Home.Y + dy + P(16) * (1 - a));
        }

        void Render()
        {
            if (gfx == null) return;
            var g = gfx;
            g.ResetTransform();
            g.ResetClip();
            // Alpha 1 everywhere: invisible, but the whole window takes the drag and the clicks
            g.Clear(Color.FromArgb(1, 0, 0, 0));

            float all = 1;
            if (closingAt >= 0) all = 1 - Smooth((float)((Now - closingAt) / 170));
            Strip(g, ref headStrip, ref headKey, closeHover ? "h" : "-", P(Margin) - P(8), P(34), DrawHeader, all * Smooth((float)((Now - opened) / 260)));
            // Boxes behind the active one first, so the growing box sits on top
            for (int i = 0; i < boxes.Count; i++) if (i != active) DrawBox(g, boxes[i], i);
            if (active >= 0) DrawBox(g, boxes[active], active);
            Strip(g, ref footStrip, ref footKey, (phase == Phase.Error ? "!" : "") + footer + "\n" + footerSub, FooterTop - P(4), P(36), DrawFooter, all * Smooth((float)((Now - opened - 120) / 300)));
            Push();
        }

        static Color A(Color c, float a) { return Color.FromArgb(Math.Max(0, Math.Min(255, (int)(c.A * a))), c.R, c.G, c.B); }

        void Pill(Graphics g, RectangleF r, float alpha)
        {
            using (var p = Rounded(r, r.Height / 2))
            {
                using (var br = new SolidBrush(A(Color.FromArgb(170, 14, 14, 16), alpha))) g.FillPath(br, p);
                using (var pen = new Pen(A(Color.FromArgb(46, 255, 255, 255), alpha), P(1))) g.DrawPath(pen, p);
            }
        }

        RectangleF CloseRect
        {
            get { float x = P(Margin + Cols * BoxW + (Cols - 1) * Gap) - P(112); return new RectangleF(x, P(Margin) - P(4), P(112), P(26)); }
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

        float FooterTop
        {
            get { float rows = (float)Math.Ceiling(ImageConvert.Formats.Length / (double)Cols); return P(Margin + HeadH) + rows * P(BoxH) + (rows - 1) * P(Gap) + P(14); }
        }

        void DrawHeader(Graphics g, float a)
        {
            if (a <= 0.01f) return;
            string title = "IMAGE CONVERTER";
            float x = P(Margin), y = P(Margin) - P(4);
            float tw = g.MeasureString(title, headFont).Width;
            var r = new RectangleF(x, y, tw + P(26), P(26));
            Pill(g, r, a);
            using (var br = new SolidBrush(A(accent.GetBrightness() < 0.25f ? Color.White : accent, a))) g.FillEllipse(br, r.X + P(11), r.Y + r.Height / 2 - P(3), P(6), P(6));
            using (var br = new SolidBrush(A(Color.FromArgb(235, 255, 255, 255), a)))
            using (var sf = new StringFormat { LineAlignment = StringAlignment.Center })
                g.DrawString(title, headFont, br, new RectangleF(r.X + P(20), r.Y, r.Width, r.Height), sf);

            var cr = CloseRect;
            Pill(g, cr, a * (closeHover ? 1.25f : 1));
            using (var br = new SolidBrush(A(Color.FromArgb(closeHover ? 240 : 170, 255, 255, 255), a)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                g.DrawString("esc  ·  alt+x", tagFont, br, cr, sf);
        }

        void DrawFooter(Graphics g, float a)
        {
            if (a <= 0.01f) return;
            float top = P(Margin + HeadH) + (float)Math.Ceiling(boxes.Count / (double)Cols) * P(BoxH) + ((float)Math.Ceiling(boxes.Count / (double)Cols) - 1) * P(Gap) + P(14);
            string line = footer + (footerSub.Length > 0 ? "   ·   " + footerSub : "");
            var size = g.MeasureString(line, footFont);
            float w = Math.Min(screenRect.Width - P(2 * Margin), size.Width + P(30));
            var r = new RectangleF((screenRect.Width - w) / 2, top, w, P(28));
            Pill(g, r, a);
            Color main = phase == Phase.Error ? Theme.Danger : Color.FromArgb(235, 255, 255, 255);
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
            {
                float fw = g.MeasureString(footer, footFont).Width;
                if (footerSub.Length == 0)
                    using (var br = new SolidBrush(A(main, a))) g.DrawString(footer, footFont, br, r, sf);
                else
                {
                    // main part bright, the rest dim
                    float sx = r.X + (r.Width - size.Width) / 2;
                    using (var br = new SolidBrush(A(main, a))) g.DrawString(footer, footFont, br, sx, r.Y + (r.Height - size.Height) / 2);
                    using (var br = new SolidBrush(A(Color.FromArgb(150, 255, 255, 255), a)))
                    using (var sf2 = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                        g.DrawString("   ·   " + footerSub, footFont, br, new RectangleF(sx + fw - P(6), r.Y + (r.Height - size.Height) / 2, r.Right - (sx + fw - P(6)) - P(10), size.Height), sf2);
                }
            }
        }

        void DrawBox(Graphics g, Box b, int i)
        {
            float appear = Appear(i);
            if (appear <= 0.005f) return;
            float alpha = appear * b.Fade;
            var c = Centre(b, i);
            float sc = b.Scale.X * (0.95f + 0.05f * appear);
            // A card at rest is one cached image, moved by the float: a frame then costs eight bitmap copies
            bool rest = Math.Abs(sc - 1) < 0.003f && b.Hover < 0.003f && b.Content < 0.003f && b.Shake <= 0
                        && !(i == active && phase != Phase.Idle && phase != Phase.Done);
            if (rest)
            {
                if (b.Card == null) b.Card = RenderCard(b, i);
                var st = g.Save();
                g.PixelOffsetMode = PixelOffsetMode.None;
                g.CompositingQuality = CompositingQuality.HighSpeed;
                DrawFaded(g, b.Card, new RectangleF(c.X - b.Card.Width / 2f, c.Y - b.Card.Height / 2f, b.Card.Width, b.Card.Height), alpha);
                g.Restore(st);
                return;
            }
            var saved = g.Save();
            g.TranslateTransform(c.X, c.Y);
            g.ScaleTransform(sc, sc);
            DrawCard(g, b, i, alpha);

            // Progress: an accent line tracing the white border clockwise from the top-left corner
            if (i == active && accentVis > 0.005f && phase != Phase.Idle && phase != Phase.Done)
                DrawProgress(g, phase == Phase.Error ? Theme.Danger : accent, prog, accentVis * alpha);

            g.Restore(saved);
        }

        const float CardPad = 18;   // room around a card for its shadow and corner ticks

        Bitmap RenderCard(Box b, int i)
        {
            int w = (int)Math.Ceiling(P(BoxW + 2 * CardPad)), h = (int)Math.Ceiling(P(BoxH + 2 * CardPad));
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.InterpolationMode = InterpolationMode.Bilinear;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.TranslateTransform(w / 2f, h / 2f);
                DrawCard(g, b, i, 1);
            }
            return bmp;
        }

        // Shadow, glass, content, the white border, corner ticks and the tag, centred on the origin
        void DrawCard(Graphics g, Box b, int i, float alpha)
        {
            float w = P(BoxW), h = P(BoxH);
            var r = new RectangleF(-w / 2, -h / 2, w, h);

            // Soft shadow: floating above the desktop
            for (int k = 3; k >= 1; k--)
                using (var p = Rounded(new RectangleF(r.X - P(k * 2), r.Y + P(5) - P(k * 2) + P(k * 2), r.Width + P(k * 4), r.Height + P(k * 2)), P(Radius + k * 2)))
                using (var br = new SolidBrush(A(Color.FromArgb(18, 0, 0, 0), alpha))) g.FillPath(br, p);

            using (var p = Rounded(r, P(Radius)))
            {
                // Smoked glass, a little lighter under the cursor or a drag
                using (var br = new SolidBrush(A(Color.FromArgb((int)(122 + 34 * b.Hover), 16, 16, 19), alpha))) g.FillPath(br, p);
                using (var lg = new LinearGradientBrush(new RectangleF(r.X, r.Y - 1, r.Width, r.Height * 0.55f + 2), A(Color.FromArgb((int)(26 + 16 * b.Hover), 255, 255, 255), alpha), Color.FromArgb(0, 255, 255, 255), 90f))
                using (var hp = Rounded(new RectangleF(r.X, r.Y, r.Width, r.Height * 0.55f), P(Radius)))
                    g.FillPath(lg, hp);

                // Content: the extension, or the picture once one is dropped here
                float content = Smooth(b.Content);
                if (content < 0.999f && b.Face != null)
                {
                    float fs = 1 + 0.06f * content;
                    var fr = new RectangleF(-w / 2 * fs, -h / 2 * fs, w * fs, h * fs);
                    DrawFaded(g, b.Face, fr, alpha * (1 - content));
                }
                if (content > 0.001f && b.Thumb != null)
                {
                    bool caption = i == active && (phase == Phase.Done || phase == Phase.Hold);
                    var inner = RectangleF.Inflate(r, -P(10), -P(10));
                    if (caption) inner.Height -= P(18);
                    float k = Math.Min(inner.Width / b.Thumb.Width, inner.Height / b.Thumb.Height);
                    float tw = b.Thumb.Width * k, th = b.Thumb.Height * k;
                    float ts = 1.05f - 0.05f * content;
                    var tr = new RectangleF(inner.X + (inner.Width - tw * ts) / 2, inner.Y + (inner.Height - th * ts) / 2, tw * ts, th * ts);
                    using (var clip = Rounded(tr, P(5)))
                    {
                        var st = g.Save();
                        g.SetClip(clip, CombineMode.Intersect);
                        DrawFaded(g, b.Thumb, tr, alpha * content);
                        g.Restore(st);
                    }
                    if (caption && job != null && job.Outputs.Count > 0)
                    {
                        string cap = job.Outputs.Count == 1 ? Path.GetFileName(job.Outputs[0]) : job.Outputs.Count + " pictures";
                        using (var br = new SolidBrush(A(Color.FromArgb(225, 255, 255, 255), alpha * content)))
                        using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap })
                            g.DrawString(cap, capFont, br, new RectangleF(r.X + P(10), r.Bottom - P(26), r.Width - P(20), P(20)), sf);
                    }
                }

                // The border: always white
                using (var pen = new Pen(A(Color.FromArgb((int)(200 + 55 * b.Hover), 255, 255, 255), alpha), P(1.25f))) g.DrawPath(pen, p);
            }

            // Technical marks: corner ticks and a coordinate tag, as in the floating-window look
            using (var pen = new Pen(A(Color.FromArgb(95, 255, 255, 255), alpha), P(1)))
            {
                float o = P(5), l = P(7);
                g.DrawLines(pen, new[] { new PointF(r.X - o, r.Y - o + l), new PointF(r.X - o, r.Y - o), new PointF(r.X - o + l, r.Y - o) });
                g.DrawLines(pen, new[] { new PointF(r.Right + o - l, r.Y - o), new PointF(r.Right + o, r.Y - o), new PointF(r.Right + o, r.Y - o + l) });
                g.DrawLines(pen, new[] { new PointF(r.Right + o, r.Bottom + o - l), new PointF(r.Right + o, r.Bottom + o), new PointF(r.Right + o - l, r.Bottom + o) });
                g.DrawLines(pen, new[] { new PointF(r.X - o + l, r.Bottom + o), new PointF(r.X - o, r.Bottom + o), new PointF(r.X - o, r.Bottom + o - l) });
            }
            using (var br = new SolidBrush(A(Color.FromArgb(140, 255, 255, 255), alpha)))
                g.DrawString((i + 1).ToString("00") + "  " + b.F.Name, tagFont, br, r.X + P(9), r.Y + P(7));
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

        void DrawProgress(Graphics g, Color col, float p, float a)
        {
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
            var head = arr[arr.Length - 1];
            // Glow, then the line itself
            using (var pen = new Pen(A(Color.FromArgb(34, col), a), P(9)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) g.DrawLines(pen, arr);
            using (var pen = new Pen(A(Color.FromArgb(80, col), a), P(4.5f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) g.DrawLines(pen, arr);
            using (var pen = new Pen(A(col, a), P(2.2f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round }) g.DrawLines(pen, arr);
            if (p < 0.999f)
            {
                using (var br = new SolidBrush(A(Color.FromArgb(70, col), a))) g.FillEllipse(br, head.X - P(6), head.Y - P(6), P(12), P(12));
                using (var br = new SolidBrush(A(Color.FromArgb(245, 255, 255, 255), a))) g.FillEllipse(br, head.X - P(2.2f), head.Y - P(2.2f), P(4.4f), P(4.4f));
            }
            // When the loop closes: a ring of light that swells and fades
            if (phase == Phase.Hold && pulse > 0)
            {
                float e = Smooth(pulse), grow = P(2) + P(10) * e;
                var rr = new RectangleF(-P(BoxW) / 2 - grow / 2, -P(BoxH) / 2 - grow / 2, P(BoxW) + grow, P(BoxH) + grow);
                using (var path = Rounded(rr, P(Radius) + grow / 2))
                using (var pen = new Pen(A(Color.FromArgb((int)(150 * (1 - e)), col), a), P(2.5f))) g.DrawPath(pen, path);
            }
        }

        // ---- hit testing

        int BoxAt(Point client)
        {
            for (int i = boxes.Count - 1; i >= 0; i--)
            {
                var b = boxes[i];
                var c = Centre(b, i);
                float sc = b.Scale.X;
                var r = new RectangleF(c.X - P(BoxW) / 2 * sc, c.Y - P(BoxH) / 2 * sc, P(BoxW) * sc, P(BoxH) * sc);
                if (r.Contains(client)) return i;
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
            if (at < 0) BeginClose();   // a click on the empty space around the boxes
        }

        // ---- drop

        static string[] Files(DragEventArgs e)
        {
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop)) return null;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            return files != null && files.Length > 0 ? files : null;
        }

        bool Busy { get { return phase == Phase.Converting || phase == Phase.Hold; } }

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
            if (active >= 0 && active != at && boxes[active].Thumb != null) { /* fades out, then disposed in Step */ }
            if (active >= 0 && boxes[active].Thumb != null) { boxes[active].Thumb.Dispose(); boxes[active].Thumb = null; boxes[active].Content = 0; }
            active = at;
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
