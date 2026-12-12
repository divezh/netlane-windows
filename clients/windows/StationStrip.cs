using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Netlane {
    // The winter mountain station under the main page: a train along the platform, a shelter with the Netlane
    // sign, lamps and falling snow. 320 frames of 400 × 80 pixel art in Station.bin: a 256-colour palette
    // (BGRA), then each frame as a gzip block of palette indices. Original art drawn by assets/alpine.py
    // (Pillow, fixed seed): run it from the repository root to regenerate Station.bin. Another zlib may
    // compress differently, but the palette and every frame come out the same.
    // It is decoration only: a missing or broken resource hides it and never stops the client.
    // It moves only while the window is the active one and Windows has its UI animations on;
    // otherwise it stays on the current frame.
    internal sealed class StationStrip : Control {
        const int W = 400, H = 80, FrameMs = 40;
        readonly Bitmap picture = new Bitmap(W, H, PixelFormat.Format32bppPArgb);
        readonly byte[] indices = new byte[W * H];
        readonly int[] argb = new int[W * H];
        readonly int[] palette = new int[256];
        readonly byte[][] frames;
        readonly Timer timer = new Timer { Interval = FrameMs };
        readonly System.Diagnostics.Stopwatch elapsed = new System.Diagnostics.Stopwatch();
        int frame, decoded = -1;
        Form host;

        // False when Station.bin could not be read or a frame failed to decode: the page then leaves it out.
        internal bool Available { get; private set; }

        internal StationStrip() {
            Dock = DockStyle.Bottom; Height = 114; TabStop = false;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Ground;
            frames = Load(palette);
            Available = frames != null;
            timer.Tick += delegate {
                int next = (int)((elapsed.ElapsedMilliseconds / FrameMs) % frames.Length);
                if (next != frame) { frame = next; Invalidate(); }
            };
        }

        static byte[][] Load(int[] palette) {
            try {
                using (Stream stream = typeof(StationStrip).Assembly.GetManifestResourceStream("Station.bin")) {
                    if (stream == null) { EngineLog.Write("station: resource Station.bin is missing"); return null; }
                    using (BinaryReader reader = new BinaryReader(stream)) {
                        for (int i = 0; i < 256; i++) palette[i] = reader.ReadInt32() | unchecked((int)0xFF000000);
                        byte[][] frames = new byte[320][];
                        for (int i = 0; i < frames.Length; i++) {
                            int length = reader.ReadInt32();
                            if (length <= 0 || length > W * H * 2) throw new InvalidDataException("frame " + i + " has length " + length);
                            frames[i] = reader.ReadBytes(length);
                            if (frames[i].Length != length) throw new EndOfStreamException("frame " + i);
                        }
                        return frames;
                    }
                }
            } catch (Exception error) {
                EngineLog.Write("station: Station.bin unreadable: " + error.GetType().Name + ": " + error.Message);
                return null;
            }
        }

        // Moves only when it is seen and wanted: visible, the window active and not minimised,
        // animations on in Windows, and not while rendering a screenshot.
        void UpdateRunning() {
            bool run = Available && Visible && !Program.Rendering && host != null && host.WindowState != FormWindowState.Minimized
                && Form.ActiveForm == host && SystemInformation.UIEffectsEnabled;
            if (run == timer.Enabled) return;
            timer.Enabled = run;
            if (run) elapsed.Start(); else elapsed.Stop();
        }
        protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); UpdateRunning(); }
        protected override void OnParentChanged(EventArgs e) { base.OnParentChanged(e); Attach(); }
        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Attach(); }
        void Attach() {
            Form form = FindForm();
            if (form == host) return;
            if (host != null) { host.Activated -= HostChanged; host.Deactivate -= HostChanged; host.Resize -= HostChanged; }
            host = form;
            if (host != null) { host.Activated += HostChanged; host.Deactivate += HostChanged; host.Resize += HostChanged; }
            UpdateRunning();
        }
        void HostChanged(object sender, EventArgs e) { UpdateRunning(); }

        protected override void Dispose(bool disposing) {
            if (disposing) {
                if (host != null) { host.Activated -= HostChanged; host.Deactivate -= HostChanged; host.Resize -= HostChanged; host = null; }
                timer.Dispose(); picture.Dispose();
            }
            base.Dispose(disposing);
        }

        bool Decode() {
            try {
                using (GZipStream input = new GZipStream(new MemoryStream(frames[frame], false), CompressionMode.Decompress)) {
                    int offset = 0;
                    while (offset < indices.Length) {
                        int n = input.Read(indices, offset, indices.Length - offset);
                        if (n == 0) throw new EndOfStreamException("frame " + frame);
                        offset += n;
                    }
                }
            } catch (Exception error) {
                EngineLog.Write("station: frame " + frame + " broken: " + error.GetType().Name + ": " + error.Message);
                Available = false; timer.Enabled = false;
                BeginInvoke((Action)delegate { if (!IsDisposed) { Visible = false; if (Parent != null) Parent.PerformLayout(); } });
                return false;
            }
            // Palette to 32-bit once per frame: GDI+ scales a 32bppPArgb bitmap far faster than an indexed one.
            for (int i = 0; i < indices.Length; i++) argb[i] = palette[indices[i]];
            BitmapData bits = picture.LockBits(new Rectangle(0, 0, W, H), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
            try { Marshal.Copy(argb, 0, bits.Scan0, argb.Length); } finally { picture.UnlockBits(bits); }
            decoded = frame;
            return true;
        }

        protected override void OnPaint(PaintEventArgs e) {
            Graphics g = e.Graphics;
            g.Clear(Parent == null ? Theme.Ground : Parent.BackColor);
            if (!Available || Width < 1 || Height < 1) return;
            if (decoded != frame && !Decode()) return;
            // A whole-number scale only: stretched by 1.68, pixel art gets pixels one and two screen pixels wide
            // and its lettering shimmers. The scale is the smallest whole number that fills the width (2 at 100 %,
            // 3 at 150 %); what does not fit is cut evenly at the sides and from the sky, never squeezed.
            int scale = Math.Max(1, (Width + W - 1) / W);
            int columns = Math.Min(W, (Width + scale - 1) / scale), rows = Math.Min(H, Height / scale);
            if (columns <= 0 || rows <= 0) return;
            int height = rows * scale, y = Height - height;
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using (GraphicsPath path = Shapes.Round(new RectangleF(0, y, Width, height), 8 * DeviceDpi / 96f)) {
                g.SetClip(path);
                g.DrawImage(picture, new Rectangle(0, y, columns * scale, height), (W - columns) / 2, H - rows, columns, rows, GraphicsUnit.Pixel);
                g.ResetClip();
            }
        }
        internal int FrameForTests { get { return frame; } }
        internal bool RunningForTests { get { return timer.Enabled; } }
    }
}
