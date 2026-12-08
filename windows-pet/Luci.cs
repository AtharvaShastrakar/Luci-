// Luci — a penguin desktop pet for Windows.
//
// A borderless, per-pixel-transparent, always-on-top window that never takes focus.
// Transparent pixels let clicks fall through to whatever is underneath, so the
// pet never gets in the way. Control it from its tray icon or by right-clicking it.
//
// Written in C# 5 so the compiler that ships with Windows (.NET Framework 4.x
// csc.exe) can build it — run build.bat, no SDK needed.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Luci
{
    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            bool created;
            using (var mutex = new System.Threading.Mutex(true, "LuciDesktopPet_SingleInstance", out created))
            {
                if (!created) return; // already running
                try { SetProcessDPIAware(); } catch { }
                Application.EnableVisualStyles();
                Bitmap sheet = LoadSheet();
                if (sheet == null)
                {
                    MessageBox.Show("Could not find penguin_spritesheet.png next to Luci.exe.", "Luci");
                    return;
                }
                Application.Run(new PetForm(sheet));
            }
        }

        static Bitmap LoadSheet()
        {
            // 1) a sheet sitting next to the exe wins (lets you swap in new art without rebuilding)
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            string[] candidates = {
                Path.Combine(dir, "penguin_spritesheet.png"),
                Path.Combine(dir, Path.Combine("sprites", "penguin_spritesheet.png")),
                Path.Combine(dir, Path.Combine("..", Path.Combine("sprites", "penguin_spritesheet.png"))),
            };
            foreach (string c in candidates)
                if (File.Exists(c))
                    using (var raw = new Bitmap(c)) return ToArgb(raw);

            // 2) otherwise use the copy embedded in the exe by build.bat
            Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("penguin_spritesheet.png");
            if (s == null) return null;
            using (s) using (var raw = new Bitmap(s)) return ToArgb(raw);
        }

        static Bitmap ToArgb(Bitmap raw)
        {
            var bmp = new Bitmap(raw.Width, raw.Height, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(raw, new Rectangle(0, 0, raw.Width, raw.Height),
                            new Rectangle(0, 0, raw.Width, raw.Height), GraphicsUnit.Pixel);
            }
            return bmp;
        }
    }

    class AnimDef
    {
        public string Name; public int Row, Count, LoopStart; public double Fps; public bool Loop;
        public AnimDef(string name, int row, int count, double fps, bool loop, int loopStart)
        { Name = name; Row = row; Count = count; Fps = fps; Loop = loop; LoopStart = loopStart; }
    }

    enum Mode { Idle, Walk, Run, Sit, Sleep, Play, Stretch, Chase, Air, Drag, Fetch, Mail }

    partial class PetForm : Form
    {
        // ------------------------------------------------------------------ sprite sheet layout
        // Mirrors sprites/penguin_spritesheet.json
        const int CELL = 56;
        const int FEET_ROW = 54;            // pixel row (in a cell) where the feet meet the ground
        static readonly AnimDef[] Defs = {
            new AnimDef("idle",    0, 8,  6, true,  0),
            new AnimDef("walk",    1, 8, 10, true,  0),
            new AnimDef("run",     2, 6, 14, true,  0),
            new AnimDef("sit",     3, 8,  6, true,  4),
            new AnimDef("sleep",   4, 6,  3, true,  0),
            new AnimDef("jump",    5, 8, 12, false, 0),
            new AnimDef("play",    6, 8,  9, true,  0),
            new AnimDef("stretch", 7, 8,  7, false, 0),
        };
        const int JUMP_ROW = 5;
        // The jump frames have the hop height painted in; real physics moves the window
        // instead, so this offset is cancelled out when positioning.
        static readonly int[] JumpBakedDy = { 0, -5, -11, -13, -10, -4, 0, 0 };

        // ------------------------------------------------------------------ Win32
        const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_TOPMOST = 0x8, WS_EX_NOACTIVATE = 0x8000000;
        const int ULW_ALPHA = 2;
        static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10;

        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; public POINT(int x, int y) { X = x; Y = y; } }
        [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; public SIZE(int w, int h) { cx = w; cy = h; } }
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
        [StructLayout(LayoutKind.Sequential)]
        struct BITMAPINFOHEADER
        {
            public int biSize, biWidth, biHeight; public short biPlanes, biBitCount;
            public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
        }

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);
        [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hWnd);
        [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr hDC);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
        [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr hObject);
        [DllImport("gdi32.dll")]
        static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr bits, IntPtr hSection, uint offset);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int cmd);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] static extern IntPtr GetDesktopWindow();
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr hWnd, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr hWnd, int id);
        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr hIcon);
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEINFO
        {
            public IntPtr hIcon; public int iIcon; public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        static extern IntPtr SHGetFileInfo(string path, uint attrs, ref SHFILEINFO info, uint size, uint flags);
        const int WM_HOTKEY = 0x312, HOTKEY_FIND = 1;
        const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_NOREPEAT = 0x4000;

        // ------------------------------------------------------------------ state
        readonly Bitmap sheet;
        IntPtr[,,] frames;                 // [row, frame, 0=right / 1=left]
        int baseScale, scale;
        readonly Random rnd = new Random();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Timer timer = new Timer();
        double lastT;

        // body: (fx, fy) is the point between the feet, in screen pixels
        double fx, fy, vx, vy;
        int dir = 1;
        Mode mode = Mode.Idle;
        int phase;
        double modeT, modeDur, targetX = double.NaN, energy = 0.85;
        Mode afterAir = Mode.Idle;
        double jumpRefV, jumpCooldown, chaseUntil, playOverride;
        bool sleepingBecauseAway, hardLanding;

        // animation
        string animName = "idle";
        int[] animIntro = new int[0], animLoop = { 0 };
        double animFps = 6, animT;
        bool animDone;
        int forcedFrame = -1;

        // mouse
        Point cursor, lastCursor;
        double mouseSpeed, lastMouseMove;
        bool pressing, dragging;
        Point pressPos;
        double grabDX, grabDY, dragVX, dragVY;
        readonly List<double> clickTimes = new List<double>();
        double lastClickAt = -10, pendingClickAt = -1;
        Point lastClickPos;

        // file finder
        FinderForm finder;
        bool searching;

        // window
        int lastLeft = int.MinValue, lastTop, lastRow = -1, lastFrame = -1, lastDir;
        bool hiddenForFullscreen, lastHidden;
        double nextTopmost, nextFullscreenCheck;

        // settings
        bool chaseEnabled = true;
        int sizeStep;                      // -1 small, 0 medium, 1 large, 2 huge
        NotifyIcon tray;
        ContextMenuStrip menu;
        ToolStripMenuItem chaseItem, startupItem;
        readonly List<ToolStripMenuItem> sizeItems = new List<ToolStripMenuItem>();

        public PetForm(Bitmap sheet)
        {
            this.sheet = sheet;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            Text = "Luci";

            float dpi;
            using (var g = Graphics.FromHwnd(IntPtr.Zero)) dpi = g.DpiX;
            baseScale = Math.Max(1, (int)Math.Round(2 * dpi / 96.0));
            LoadSettings();
            scale = Math.Max(1, baseScale + sizeStep);
            BuildFrames();
            Size = new Size(CELL * scale, CELL * scale);
            BuildMenu();

            // entrance: drop in from the top of the primary screen and land on the taskbar
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            fx = wa.Left + wa.Width * (0.25 + rnd.NextDouble() * 0.5);
            fy = wa.Top + CELL * scale;
            lastMouseMove = 0;
            StartAir(0, 0, Mode.Stretch, false);

            timer.Interval = 15;
            timer.Tick += OnTick;
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE;
                return cp;
            }
        }
        protected override bool ShowWithoutActivation { get { return true; } }
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            lastT = clock.Elapsed.TotalSeconds;
            cursor = lastCursor = Cursor.Position;
            Render(true);
            timer.Start();
            RegisterHotKey(Handle, HOTKEY_FIND, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.F);  // Ctrl+Alt+F: find a file
            RegisterHotKey(Handle, HOTKEY_CHAT, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, (uint)Keys.M);  // Ctrl+Alt+M: chat
            chat = new ChatCenter(this);
            tray.BalloonTipClicked += delegate { OpenChat(); };
            OnChatUnreadChanged();
        }

        // ================================================================== sprites
        void BuildFrames()
        {
            FreeFrames();
            int sz = CELL * scale;
            frames = new IntPtr[Defs.Length, 8, 2];
            using (var wrap = new ImageAttributes())
            {
                wrap.SetWrapMode(WrapMode.TileFlipXY); // avoids half-pixel bleed at cell edges
                foreach (AnimDef d in Defs)
                {
                    for (int f = 0; f < d.Count; f++)
                    {
                        using (Bitmap cell = sheet.Clone(new Rectangle(f * CELL, d.Row * CELL, CELL, CELL), PixelFormat.Format32bppArgb))
                        using (var big = new Bitmap(sz, sz, PixelFormat.Format32bppArgb))
                        {
                            // jumps are real physics, so drop the painted ground shadow from them
                            if (d.Row == JUMP_ROW) StripShadow(cell);
                            using (Graphics g = Graphics.FromImage(big))
                            {
                                g.InterpolationMode = InterpolationMode.NearestNeighbor;
                                g.PixelOffsetMode = PixelOffsetMode.Half;
                                g.CompositingMode = CompositingMode.SourceCopy;
                                g.DrawImage(cell, new Rectangle(0, 0, sz, sz), 0, 0, CELL, CELL, GraphicsUnit.Pixel, wrap);
                            }
                            frames[d.Row, f, 0] = ToPremultipliedDib(big);
                            big.RotateFlip(RotateFlipType.RotateNoneFlipX);
                            frames[d.Row, f, 1] = ToPremultipliedDib(big);
                        }
                    }
                }
            }
        }

        static void StripShadow(Bitmap b)
        {
            for (int y = 0; y < b.Height; y++)
                for (int x = 0; x < b.Width; x++)
                {
                    Color c = b.GetPixel(x, y);
                    if (c.A > 0 && c.A < 90 && c.R < 70 && c.G < 80 && c.B < 120) b.SetPixel(x, y, Color.Transparent);
                }
        }

        // UpdateLayeredWindow wants a 32-bit DIB with premultiplied alpha
        static IntPtr ToPremultipliedDib(Bitmap bmp)
        {
            int w = bmp.Width, h = bmp.Height;
            var bi = new BITMAPINFOHEADER();
            bi.biSize = Marshal.SizeOf(typeof(BITMAPINFOHEADER));
            bi.biWidth = w; bi.biHeight = -h; bi.biPlanes = 1; bi.biBitCount = 32;
            IntPtr bits;
            IntPtr hbmp = CreateDIBSection(IntPtr.Zero, ref bi, 0, out bits, IntPtr.Zero, 0);
            BitmapData data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            var px = new int[w * h];
            for (int y = 0; y < h; y++)
                Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), px, y * w, w);
            bmp.UnlockBits(data);
            for (int i = 0; i < px.Length; i++)
            {
                int p = px[i];
                int a = (p >> 24) & 255;
                if (a == 255) continue;
                if (a == 0) { px[i] = 0; continue; }
                int r = ((p >> 16) & 255) * a / 255, g = ((p >> 8) & 255) * a / 255, b = (p & 255) * a / 255;
                px[i] = (a << 24) | (r << 16) | (g << 8) | b;
            }
            Marshal.Copy(px, 0, bits, px.Length);
            return hbmp;
        }

        void FreeFrames()
        {
            if (frames == null) return;
            foreach (IntPtr h in frames) if (h != IntPtr.Zero) DeleteObject(h);
            frames = null;
        }

        static AnimDef Def(string name)
        {
            foreach (AnimDef d in Defs) if (d.Name == name) return d;
            return Defs[0];
        }

        // ================================================================== animation player
        void SetAnim(string name)
        {
            AnimDef d = Def(name);
            int[] intro, loop;
            if (!d.Loop) { intro = Range(0, d.Count); loop = new int[0]; }
            else { intro = Range(0, d.LoopStart); loop = Range(d.LoopStart, d.Count); }
            SetAnimSeq(name, intro, loop, d.Fps);
        }

        void SetAnimIf(string name) { if (animName != name || forcedFrame >= 0) SetAnim(name); }

        void SetAnimSeq(string name, int[] intro, int[] loop, double fps)
        {
            animName = name; animIntro = intro; animLoop = loop; animFps = fps;
            animT = 0; animDone = false; forcedFrame = -1;
        }

        static int[] Range(int from, int to)
        {
            var r = new int[Math.Max(0, to - from)];
            for (int i = 0; i < r.Length; i++) r[i] = from + i;
            return r;
        }

        int CurrentFrame()
        {
            if (forcedFrame >= 0) return forcedFrame;
            int idx = (int)(animT * animFps);
            if (idx < animIntro.Length) return animIntro[idx];
            if (animLoop.Length == 0) { animDone = true; return animIntro[animIntro.Length - 1]; }
            return animLoop[(idx - animIntro.Length) % animLoop.Length];
        }

        // ================================================================== main loop
        void OnTick(object sender, EventArgs e)
        {
            double now = clock.Elapsed.TotalSeconds;
            double dt = Math.Min(0.05, now - lastT);
            lastT = now;

            SampleMouse(dt, now);
            if (now >= nextFullscreenCheck) { nextFullscreenCheck = now + 1; CheckFullscreen(); }
            if (now >= nextTopmost)
            {
                nextTopmost = now + 2;
                SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }

            // a single click waits out the double-click time, so a double-click can open the finder
            if (pendingClickAt > 0 && now >= pendingClickAt) { pendingClickAt = -1; OnPetClicked(); }
            if (mailQueue.Count > 0 && CanStartMail) StartMail(true);

            animT += dt;
            modeT += dt;
            jumpCooldown -= dt;
            Step(dt, now);
            Render(false);
            UpdateCarry();
            UpdateBubble();
        }

        void SampleMouse(double dt, double now)
        {
            cursor = Cursor.Position;
            double d = Dist(cursor, lastCursor);
            if (d > 0.5) lastMouseMove = now;
            double inst = dt > 0 ? d / dt : 0;
            mouseSpeed = mouseSpeed * 0.85 + inst * 0.15;
            lastCursor = cursor;
        }

        static double Dist(Point a, Point b) { double dx = a.X - b.X, dy = a.Y - b.Y; return Math.Sqrt(dx * dx + dy * dy); }

        // walkable area for whichever monitor the pet is on
        void Area(out double left, out double right, out double ground, out Rectangle work)
        {
            Screen scr = Screen.FromPoint(new Point((int)fx, (int)(fy - 20 * scale)));
            work = scr.WorkingArea;
            double half = 17 * scale;
            left = work.Left + half;
            right = work.Right - half;
            ground = work.Bottom;
        }

        bool CursorOnMyScreen()
        {
            Screen a = Screen.FromPoint(cursor);
            Screen b = Screen.FromPoint(new Point((int)fx, (int)(fy - 20 * scale)));
            return a.DeviceName == b.DeviceName;
        }

        double WalkSpeed { get { return 24 * scale; } }
        double RunSpeed { get { return 85 * scale; } }
        double Gravity { get { return 950 * scale; } }

        void Step(double dt, double now)
        {
            double L, R, ground; Rectangle work;
            Area(out L, out R, out ground, out work);
            if (mode != Mode.Air && mode != Mode.Drag && mode != Mode.Mail)
            {
                // stay glued to the taskbar even if it moves or resolution changes
                if (fy < ground - 2) { StartAir(0, 0, mode == Mode.Sleep ? Mode.Idle : mode, false); return; }
                fy = ground;
                if (fx < L) fx = L;
                if (fx > R) fx = R;
            }

            switch (mode)
            {
                case Mode.Idle:
                    if (chaseEnabled && CursorOnMyScreen() && mouseSpeed > 900 &&
                        Math.Abs(cursor.X - fx) < 260 * scale / 2.0 && energy > 0.3 && rnd.NextDouble() < dt * 1.2)
                    { EnterMode(Mode.Chase); break; }
                    if (modeT > modeDur) ChooseNext(now);
                    break;

                case Mode.Walk:
                case Mode.Run:
                {
                    double speed = mode == Mode.Run ? RunSpeed : WalkSpeed;
                    double dx = targetX - fx;
                    dir = dx >= 0 ? 1 : -1;
                    double move = Math.Min(Math.Abs(dx), speed * dt);
                    fx += dir * move;
                    energy -= dt * (mode == Mode.Run ? 0.03 : 0.006);
                    bool blocked = (fx <= L + 0.5 && dir < 0) || (fx >= R - 0.5 && dir > 0);
                    if (Math.Abs(targetX - fx) < 1 || blocked || modeT > 14)
                    {
                        if (mode == Mode.Run && rnd.NextDouble() < 0.4) EnterMode(Mode.Sit);
                        else if (rnd.NextDouble() < 0.25) EnterMode(Mode.Sit);
                        else EnterMode(Mode.Idle);
                    }
                    break;
                }

                case Mode.Sit:
                    if (finder != null && phase == 0) modeT = 0;   // keeps you company while you search
                    if (phase == 0 && modeT > modeDur)
                    {
                        if (energy < 0.3 && rnd.NextDouble() < 0.7) { EnterSleep(true, false); break; }
                        phase = 1;
                        SetAnimSeq("sit", new[] { 3, 2, 1, 0 }, new int[0], 8);
                    }
                    else if (phase == 1 && animDone) EnterMode(Mode.Idle);
                    energy = Math.Min(1, energy + dt * 0.004);
                    break;

                case Mode.Sleep:
                    if (phase == 0 && animDone) { phase = 1; modeT = 0; SetAnim("sleep"); }
                    else if (phase == 1)
                    {
                        energy = Math.Min(1, energy + dt * 0.03);
                        bool userBack = sleepingBecauseAway && now - lastMouseMove < 0.5;
                        if ((!sleepingBecauseAway && modeT > modeDur) || (userBack && modeT > 2))
                        {
                            phase = 2;
                            SetAnimSeq("sit", new[] { 3, 2, 1, 0 }, new int[0], 6);
                        }
                    }
                    else if (phase == 2 && animDone) EnterMode(Mode.Stretch);
                    break;

                case Mode.Play:
                    energy -= dt * 0.015;
                    if (searching) modeT = 0;                      // rummaging until results arrive
                    if (modeT > modeDur) EnterMode(rnd.NextDouble() < 0.3 || finder != null ? Mode.Sit : Mode.Idle);
                    break;

                case Mode.Stretch:
                    if (animDone) EnterMode(Mode.Idle);
                    break;

                case Mode.Chase:
                    StepChase(dt, now, L, R, ground);
                    break;

                case Mode.Air:
                    StepAir(dt, L, R, ground, work);
                    break;

                case Mode.Fetch:
                    StepFetch(dt, now, L, R, ground);
                    break;

                case Mode.Mail:
                    StepMail(dt, now);
                    break;

                case Mode.Drag:
                {
                    double nfx = cursor.X + grabDX, nfy = cursor.Y + grabDY;
                    if (dt > 0)
                    {
                        dragVX = dragVX * 0.6 + (nfx - fx) / dt * 0.4;
                        dragVY = dragVY * 0.6 + (nfy - fy) / dt * 0.4;
                    }
                    fx = nfx; fy = nfy;
                    if (Math.Abs(dragVX) > 30) dir = dragVX > 0 ? 1 : -1;
                    // dangle: wide eyes, flippers up; wiggle when shaken
                    forcedFrame = Math.Abs(dragVX) + Math.Abs(dragVY) > 1500 * scale / 2.0 ? 3 : 2;
                    animName = "jump";
                    break;
                }
            }
            energy = Math.Max(0, Math.Min(1, energy));
        }

        void StepChase(double dt, double now, double L, double R, double ground)
        {
            if (!chaseEnabled || !CursorOnMyScreen() || now > chaseUntil || now - lastMouseMove > 5 || energy < 0.08)
            {
                EnterMode(energy < 0.25 ? Mode.Sit : Mode.Idle);
                return;
            }
            energy -= dt * 0.02;
            double dx = cursor.X - fx;
            double h = ground - cursor.Y;            // cursor height above the taskbar
            double head = 40 * scale;                // top of the head above the feet
            if (Math.Abs(dx) > 16 * scale)
            {
                dir = dx > 0 ? 1 : -1;
                bool far = Math.Abs(dx) > 110 * scale;
                SetAnimIf(far ? "run" : "walk");
                fx += dir * Math.Min(Math.Abs(dx), (far ? RunSpeed : WalkSpeed * 1.4) * dt);
                if (fx < L) fx = L;
                if (fx > R) fx = R;
            }
            else if (h > head && h < head + 120 * scale && jumpCooldown <= 0)
            {
                // the cursor is just out of reach — pounce!
                double height = Math.Max(14 * scale, Math.Min(120 * scale, h - head + 10 * scale));
                double v = Math.Sqrt(2 * Gravity * height);
                double tApex = v / Gravity;
                jumpCooldown = 1.1;
                StartJump(dx / tApex * 0.8, height, Mode.Chase);
            }
            else if (h <= head + 6 * scale)
            {
                SetAnimIf("play");                   // batting at the cursor
            }
            else
            {
                SetAnimIf("idle");                   // cursor too high: watch it
            }
        }

        void StepAir(double dt, double L, double R, double ground, Rectangle work)
        {
            if (phase == 0)
            {
                forcedFrame = 0;                     // crouch
                if (modeT > 0.09) { phase = 1; vy = -jumpRefV; modeT = 0; }
                return;
            }
            if (phase == 1)
            {
                vy += Gravity * dt;
                fx += vx * dt;
                fy += vy * dt;
                if (fx < L) { fx = L; vx = Math.Abs(vx) * 0.5; }
                if (fx > R) { fx = R; vx = -Math.Abs(vx) * 0.5; }
                double headTop = fy - 44 * scale;
                if (headTop < work.Top) { fy = work.Top + 44 * scale; if (vy < 0) vy = 0; }
                if (Math.Abs(vx) > 40) dir = vx > 0 ? 1 : -1;

                double r = Math.Max(1, jumpRefV);
                if (vy < -0.45 * r) forcedFrame = 1;
                else if (vy < -0.12 * r) forcedFrame = 2;
                else if (vy < 0.12 * r) forcedFrame = 3;
                else if (vy < 0.5 * r) forcedFrame = 4;
                else forcedFrame = 5;

                if (fetchGrabPending && vy >= 0)
                {
                    fetchGrabPending = false;
                    carrying = true;                 // got it!
                    forcedFrame = 3;
                }

                if (fy >= ground && vy > 0)
                {
                    hardLanding = vy > 900 * scale;
                    fy = ground; vy = 0; vx = 0;
                    phase = 2; modeT = 0;
                }
                return;
            }
            // phase 2: landing squash, then recover
            double squash = hardLanding ? 0.35 : 0.1;
            forcedFrame = modeT < squash ? 6 : 7;
            if (modeT > squash + 0.12)
            {
                Mode next = afterAir;
                if (hardLanding && next == Mode.Idle) next = Mode.Stretch; // shake it off
                EnterMode(next);
            }
        }

        // ================================================================== mode changes
        void EnterMode(Mode m)
        {
            // anything that interrupts a fetch (a click, being dragged...) still delivers the file
            if (fetchPath != null && m != Mode.Fetch) FinishFetch(false);
            if (mailActive && m != Mode.Mail) FinishMail();
            mode = m; phase = 0; modeT = 0; forcedFrame = -1;
            switch (m)
            {
                case Mode.Idle:
                    SetAnim("idle"); modeDur = 1.5 + rnd.NextDouble() * 3; break;
                case Mode.Walk:
                case Mode.Run:
                {
                    double L, R, g; Rectangle w; Area(out L, out R, out g, out w);
                    if (double.IsNaN(targetX))
                    {
                        double minDist = (m == Mode.Run ? 200 : 60) * scale / 2.0;
                        for (int i = 0; i < 10; i++)
                        {
                            targetX = L + rnd.NextDouble() * (R - L);
                            if (Math.Abs(targetX - fx) > minDist) break;
                        }
                    }
                    targetX = Math.Max(L, Math.Min(R, targetX));
                    dir = targetX >= fx ? 1 : -1;
                    SetAnim(m == Mode.Run ? "run" : "walk");
                    break;
                }
                case Mode.Sit:
                    SetAnim("sit"); modeDur = 3 + rnd.NextDouble() * 5; break;
                case Mode.Play:
                    SetAnim("play");
                    modeDur = playOverride > 0 ? playOverride : 3 + rnd.NextDouble() * 3;
                    playOverride = 0;
                    break;
                case Mode.Stretch:
                    SetAnim("stretch"); break;
                case Mode.Chase:
                    if (lastT > chaseUntil) chaseUntil = lastT + 10 + rnd.NextDouble() * 10;
                    SetAnim("walk");
                    break;
                case Mode.Sleep:
                    EnterSleep(false, false); return;
                case Mode.Fetch:
                    SetAnim("idle"); break;
                case Mode.Mail:
                    SetAnim("run"); break;
            }
            if (m != Mode.Walk && m != Mode.Run) targetX = double.NaN;
        }

        void EnterSleep(bool alreadySitting, bool becauseAway)
        {
            mode = Mode.Sleep; modeT = 0; forcedFrame = -1;
            sleepingBecauseAway = becauseAway;
            modeDur = 15 + rnd.NextDouble() * 25;
            if (alreadySitting) { phase = 1; SetAnim("sleep"); }
            else { phase = 0; SetAnimSeq("sit", new[] { 0, 1, 2, 3 }, new int[0], 6); }
        }

        void StartJump(double vxStart, double height, Mode after)
        {
            jumpRefV = Math.Sqrt(2 * Gravity * height);
            vx = vxStart;
            afterAir = after;
            mode = Mode.Air; phase = 0; modeT = 0;
            animName = "jump"; forcedFrame = 0;
        }

        // falling / thrown, no crouch
        void StartAir(double vxStart, double vyStart, Mode after, bool keepRef)
        {
            if (!keepRef) jumpRefV = 260 * scale;
            vx = vxStart; vy = vyStart;
            afterAir = after;
            mode = Mode.Air; phase = 1; modeT = 0;
            animName = "jump"; forcedFrame = 4;
        }

        void ChooseNext(double now)
        {
            if (finder != null) { EnterMode(Mode.Sit); return; }
            bool away = now - lastMouseMove > 120;
            if (away && rnd.NextDouble() < 0.7) { EnterSleep(false, true); return; }
            if (energy < 0.18) { if (rnd.NextDouble() < 0.75) EnterSleep(false, false); else EnterMode(Mode.Sit); return; }

            double e = energy;
            bool chaseOk = chaseEnabled && CursorOnMyScreen() && now - lastMouseMove < 3;
            double[] w = {
                30,                     // walk
                10 * e,                 // run
                14,                     // sit
                6 * (1 - e),            // sleep
                10 * e,                 // play
                6,                      // stretch
                10,                     // idle a bit longer
                6 * e,                  // hop
                chaseOk ? 14 * e : 0,   // chase the cursor
            };
            double total = 0; foreach (double x in w) total += x;
            double pick = rnd.NextDouble() * total;
            int k = 0;
            for (; k < w.Length - 1; k++) { if (pick < w[k]) break; pick -= w[k]; }
            switch (k)
            {
                case 0: EnterMode(Mode.Walk); break;
                case 1: EnterMode(Mode.Run); break;
                case 2: EnterMode(Mode.Sit); break;
                case 3: EnterSleep(false, false); break;
                case 4: EnterMode(Mode.Play); break;
                case 5: EnterMode(Mode.Stretch); break;
                case 6: EnterMode(Mode.Idle); break;
                case 7: StartJump((rnd.NextDouble() - 0.5) * 120 * scale, (16 + rnd.NextDouble() * 14) * scale, Mode.Idle); break;
                default: EnterMode(Mode.Chase); break;
            }
        }

        // ================================================================== clicks & dragging
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Left) { pressing = true; dragging = false; pressPos = Cursor.Position; }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (pressing && !dragging && Dist(Cursor.Position, pressPos) > 5)
            {
                dragging = true;
                grabDX = fx - pressPos.X;
                grabDY = fy - pressPos.Y;
                dragVX = dragVY = 0;
                mode = Mode.Drag; phase = 0; modeT = 0;
                animName = "jump"; forcedFrame = 2;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Right) { menu.Show(Cursor.Position); return; }
            if (e.Button != MouseButtons.Left) return;
            if (dragging)
            {
                // let go: it gets thrown with the speed of your flick
                double max = 1600 * scale / 2.0;
                StartAir(Math.Max(-max, Math.Min(max, dragVX)), Math.Max(-max, Math.Min(max, dragVY)), Mode.Idle, false);
            }
            else if (pressing) OnRawClick();
            pressing = dragging = false;
        }

        void OnRawClick()
        {
            double now = clock.Elapsed.TotalSeconds;
            Point p = Cursor.Position;
            bool isDouble = now - lastClickAt <= SystemInformation.DoubleClickTime / 1000.0 &&
                            Math.Abs(p.X - lastClickPos.X) <= SystemInformation.DoubleClickSize.Width &&
                            Math.Abs(p.Y - lastClickPos.Y) <= SystemInformation.DoubleClickSize.Height;
            lastClickAt = isDouble ? -10 : now;   // a third click starts a new pair
            lastClickPos = p;

            clickTimes.Add(now);
            clickTimes.RemoveAll(t => now - t > 2);
            if (clickTimes.Count >= 5 && mode != Mode.Air && mode != Mode.Drag)
            {
                // too many pokes: it runs off somewhere quieter
                clickTimes.Clear();
                pendingClickAt = -1;
                double L, R, g; Rectangle w; Area(out L, out R, out g, out w);
                targetX = fx - L > R - fx ? L + (R - L) * 0.1 * rnd.NextDouble() : R - (R - L) * 0.1 * rnd.NextDouble();
                StartJump(0, 12 * scale, Mode.Run);
                return;
            }
            if (isDouble) { pendingClickAt = -1; OpenFinder(); return; }
            pendingClickAt = now + SystemInformation.DoubleClickTime / 1000.0;
        }

        void OnPetClicked()
        {
            if (mode == Mode.Air || mode == Mode.Drag) return;
            if (mode == Mode.Sleep)
            {
                StartJump(0, 26 * scale, Mode.Stretch);   // startled awake
                return;
            }
            double r = rnd.NextDouble();
            if (r < 0.55) { playOverride = 1.5 + rnd.NextDouble(); StartJump(0, 24 * scale, Mode.Play); }
            else if (r < 0.8) { playOverride = 2.5; EnterMode(Mode.Play); }
            else EnterMode(Mode.Stretch);
            energy = Math.Min(1, energy + 0.05);
        }

        // ================================================================== file finder
        public void OpenFinder()
        {
            if (finder == null || finder.IsDisposed)
            {
                finder = new FinderForm(this);
                finder.PlaceAbove(new Point((int)fx, (int)(fy - 44 * scale)));
                finder.Show();
                if (mode != Mode.Air && mode != Mode.Drag) StartJump(0, 18 * scale, Mode.Sit);  // "I'll help!"
            }
            else
            {
                finder.Activate();
            }
        }

        public void OnFinderClosed()
        {
            finder = null;
            searching = false;
            if (mode == Mode.Sit && phase == 0) modeT = modeDur;   // stand up and carry on
        }

        public void OnSearchStarted()
        {
            searching = true;
            if (mode != Mode.Air && mode != Mode.Drag) { playOverride = 1; EnterMode(Mode.Play); }   // rummaging
        }

        public void OnFinderIdle()
        {
            searching = false;
        }

        public void OnSearchFinished(int count)
        {
            searching = false;
            if (mode == Mode.Air || mode == Mode.Drag) return;
            if (count > 0) StartJump(0, 22 * scale, Mode.Sit);                 // found it!
            else EnterMode(Mode.Sit);
        }

        public void OnFileOpened()
        {
            if (mode != Mode.Air && mode != Mode.Drag) StartJump(0, 26 * scale, Mode.Idle);
        }

        // ================================================================== fetch
        // Luci runs to the File Explorer window, jumps up, grabs the file, brings it back and opens it.
        string fetchPath;
        int fetchStage;
        double fetchStart, fetchHomeX;
        Rectangle? fetchTarget;
        bool fetchGrabPending, carrying;
        CarryWindow carry;

        public void Fetch(string path)
        {
            if (fetchPath != null) FinishFetch(false);
            fetchPath = path;
            fetchStage = 0;
            fetchStart = clock.Elapsed.TotalSeconds;
            fetchHomeX = fx;
            fetchTarget = null;
            fetchGrabPending = carrying = false;
            if (carry == null) carry = new CarryWindow();
            carry.SetImage(FileIcon(path), 20 * scale);
            try { Process.Start("explorer.exe", "/select,\"" + path + "\""); } catch { }   // the file waits in Explorer
            if (mode == Mode.Air) afterAir = Mode.Fetch;          // mid-hop: go after landing
            else if (mode == Mode.Drag) FinishFetch(false);       // being held: just open it
            else EnterMode(Mode.Fetch);
        }

        void StepFetch(double dt, double now, double L, double R, double ground)
        {
            if (fetchPath == null) { EnterMode(Mode.Idle); return; }
            if (now - fetchStart > 20) { FinishFetch(true); return; }   // never get stuck
            switch (fetchStage)
            {
                case 0:   // wait for the Explorer window to come up
                {
                    SetAnimIf("idle");
                    Rectangle? r = now - fetchStart > 0.45 ? FrontExplorerWindow() : null;
                    if (r.HasValue) { fetchTarget = r; fetchStage = 1; }
                    else if (now - fetchStart > 2.5) fetchStage = 1;
                    break;
                }
                case 1:   // run underneath it
                {
                    double tx = fetchTarget.HasValue ? fetchTarget.Value.Left + fetchTarget.Value.Width / 2.0 : fx;
                    tx = Math.Max(L, Math.Min(R, tx));
                    if (Math.Abs(tx - fx) > 2)
                    {
                        dir = tx > fx ? 1 : -1;
                        SetAnimIf("run");
                        fx += dir * Math.Min(Math.Abs(tx - fx), RunSpeed * 1.2 * dt);
                    }
                    else
                    {
                        // leap so the head reaches the bottom edge of the Explorer window
                        double reach = fetchTarget.HasValue ? ground - fetchTarget.Value.Bottom : 0;
                        double height = Math.Max(26 * scale, Math.Min(reach - 36 * scale, 900 * scale));
                        fetchStage = 2;
                        fetchGrabPending = true;
                        StartJump(0, height, Mode.Fetch);
                    }
                    break;
                }
                case 2:   // landed holding the file: bring it back
                {
                    double tx = Math.Max(L, Math.Min(R, fetchHomeX));
                    if (Math.Abs(tx - fx) > 2)
                    {
                        dir = tx > fx ? 1 : -1;
                        SetAnimIf("run");
                        fx += dir * Math.Min(Math.Abs(tx - fx), RunSpeed * dt);
                    }
                    else
                    {
                        fetchStage = 3;
                        StartJump(0, 22 * scale, Mode.Fetch);   // ta-da!
                    }
                    break;
                }
                default:  // present it
                    FinishFetch(true);
                    break;
            }
        }

        void FinishFetch(bool celebrate)
        {
            if (fetchPath == null) return;
            string path = fetchPath;
            fetchPath = null;
            carrying = fetchGrabPending = false;
            if (carry != null) carry.HideCarry();
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
            if (celebrate) { playOverride = 1.5; EnterMode(Mode.Play); }
        }

        // the top-most visible File Explorer window
        static Rectangle? FrontExplorerWindow()
        {
            Rectangle? found = null;
            EnumWindows(delegate (IntPtr h, IntPtr l)
            {
                if (!IsWindowVisible(h) || IsIconic(h)) return true;
                var sb = new StringBuilder(64);
                GetClassName(h, sb, 64);
                if (sb.ToString() != "CabinetWClass") return true;
                RECT r;
                if (GetWindowRect(h, out r) && r.Right - r.Left > 200 && r.Bottom - r.Top > 120)
                {
                    found = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                    return false;   // windows come top-most first
                }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        static Bitmap FileIcon(string path)
        {
            var info = new SHFILEINFO();
            SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf(typeof(SHFILEINFO)), 0x100 /* SHGFI_ICON | large */);
            if (info.hIcon == IntPtr.Zero) return SystemIcons.Application.ToBitmap();
            Bitmap bmp;
            using (Icon ic = Icon.FromHandle(info.hIcon)) bmp = ic.ToBitmap();
            DestroyIcon(info.hIcon);
            return bmp;
        }

        // keep the grabbed file's icon in Luci's flippers, just above the head
        void UpdateCarry()
        {
            if (!carrying || carry == null) return;
            int size = 20 * scale;
            int top = (int)Math.Round(fy - 44 * scale - size * 0.55);
            carry.MoveTo((int)Math.Round(fx - size / 2.0), top);
        }

        // A tiny click-through layered window that shows the carried file's icon.
        class CarryWindow : Form
        {
            IntPtr hbmp = IntPtr.Zero;
            int size;
            int lastX = int.MinValue, lastY;
            bool shown;

            public CarryWindow()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.Manual;
                TopMost = true;
            }

            protected override CreateParams CreateParams
            {
                get
                {
                    CreateParams cp = base.CreateParams;
                    cp.ExStyle |= WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE | 0x20 /* click-through */;
                    return cp;
                }
            }
            protected override bool ShowWithoutActivation { get { return true; } }
            protected override void OnPaintBackground(PaintEventArgs e) { }

            public void SetImage(Bitmap icon, int px)
            {
                if (hbmp != IntPtr.Zero) DeleteObject(hbmp);
                size = px;
                using (icon)
                using (var big = new Bitmap(px, px, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(big))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(icon, new Rectangle(0, 0, px, px));
                    }
                    hbmp = ToPremultipliedDib(big);
                }
                lastX = int.MinValue;
            }

            public void MoveTo(int x, int y)
            {
                if (!shown) { Show(); shown = true; }
                if (x == lastX && y == lastY) return;
                lastX = x; lastY = y;
                IntPtr screenDc = GetDC(IntPtr.Zero);
                IntPtr memDc = CreateCompatibleDC(screenDc);
                IntPtr old = SelectObject(memDc, hbmp);
                var dst = new POINT(x, y);
                var sz = new SIZE(size, size);
                var src = new POINT(0, 0);
                var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                UpdateLayeredWindow(Handle, screenDc, ref dst, ref sz, memDc, ref src, 0, ref blend, ULW_ALPHA);
                SelectObject(memDc, old);
                DeleteDC(memDc);
                ReleaseDC(IntPtr.Zero, screenDc);
                ShowWindow(Handle, 4);   // SW_SHOWNOACTIVATE
            }

            public void HideCarry()
            {
                if (shown) ShowWindow(Handle, 0);   // SW_HIDE
                lastX = int.MinValue;
            }
        }

        // ================================================================== rendering
        void Render(bool force)
        {
            if (frames == null || !IsHandleCreated) return;
            AnimDef d = Def(animName);
            int f = CurrentFrame();
            if (f >= d.Count) f = d.Count - 1;
            int sz = CELL * scale;
            int baked = d.Row == JUMP_ROW ? JumpBakedDy[f] : 0;
            int left = (int)Math.Round(fx - sz / 2.0);
            int top = (int)Math.Round(fy - (FEET_ROW + baked) * scale);
            int di = dir < 0 ? 1 : 0;
            if (!force && left == lastLeft && top == lastTop && d.Row == lastRow && f == lastFrame && di == lastDir && petHidden == lastHidden) return;
            lastLeft = left; lastTop = top; lastRow = d.Row; lastFrame = f; lastDir = di; lastHidden = petHidden;

            IntPtr screenDc = GetDC(IntPtr.Zero);
            IntPtr memDc = CreateCompatibleDC(screenDc);
            IntPtr old = SelectObject(memDc, frames[d.Row, f, di]);
            var dst = new POINT(left, top);
            var size = new SIZE(sz, sz);
            var src = new POINT(0, 0);
            // fully transparent while Luci is off-screen delivering a note
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = (byte)(petHidden ? 0 : 255), AlphaFormat = 1 };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA);
            SelectObject(memDc, old);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }

        // hide while a full-screen app (game, video, presentation) is in front on the same monitor
        void CheckFullscreen()
        {
            bool full = false;
            IntPtr fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != Handle && fg != GetDesktopWindow() && fg != GetShellWindow())
            {
                var sb = new StringBuilder(256);
                GetClassName(fg, sb, 256);
                string cls = sb.ToString();
                RECT r;
                if (cls != "WorkerW" && cls != "Progman" && cls != "Shell_TrayWnd" && GetWindowRect(fg, out r))
                {
                    Rectangle b = Screen.FromHandle(fg).Bounds;
                    full = r.Left <= b.Left && r.Top <= b.Top && r.Right >= b.Right && r.Bottom >= b.Bottom
                        && Screen.FromPoint(new Point((int)fx, (int)fy - 10)).DeviceName == Screen.FromHandle(fg).DeviceName;
                }
            }
            if (full != hiddenForFullscreen)
            {
                hiddenForFullscreen = full;
                ShowWindow(Handle, full ? 0 : 4); // SW_HIDE / SW_SHOWNOACTIVATE
                if (!full) Render(true);
            }
        }

        // ================================================================== tray & menu
        void BuildMenu()
        {
            menu = new ContextMenuStrip();
            var title = new ToolStripMenuItem("Luci") { Enabled = false };
            menu.Items.Add(title);
            menu.Items.Add(new ToolStripSeparator());
            var findItem = new ToolStripMenuItem("Find a file...", null, delegate { OpenFinder(); });
            findItem.Font = new Font(findItem.Font, FontStyle.Bold);
            menu.Items.Add(findItem);
            chatItem = new ToolStripMenuItem("Chat...", null, delegate { OpenChat(); });
            chatItem.ShortcutKeyDisplayString = "Ctrl+Alt+M";
            menu.Items.Add(chatItem);
            menu.Items.Add("Come here", null, delegate { CallHere(); });
            menu.Items.Add("Play", null, delegate { if (mode != Mode.Air && mode != Mode.Drag) EnterMode(Mode.Play); });
            menu.Items.Add("Go to sleep", null, delegate { if (mode != Mode.Air && mode != Mode.Drag) EnterSleep(mode == Mode.Sit, false); });
            menu.Items.Add("Wake up", null, delegate { if (mode == Mode.Sleep) StartJump(0, 20 * scale, Mode.Stretch); });

            chaseItem = new ToolStripMenuItem("Chase my mouse") { CheckOnClick = true, Checked = chaseEnabled };
            chaseItem.CheckedChanged += delegate { chaseEnabled = chaseItem.Checked; SaveSettings(); };
            menu.Items.Add(chaseItem);

            var sizeMenu = new ToolStripMenuItem("Size");
            string[] names = { "Small", "Medium", "Large", "Huge" };
            for (int i = 0; i < names.Length; i++)
            {
                int step = i - 1;
                var item = new ToolStripMenuItem(names[i]) { Checked = step == sizeStep, Tag = step };
                item.Click += delegate { SetSize(step); };
                sizeItems.Add(item);
                sizeMenu.DropDownItems.Add(item);
            }
            menu.Items.Add(sizeMenu);

            startupItem = new ToolStripMenuItem("Start with Windows") { CheckOnClick = true, Checked = IsStartup() };
            startupItem.CheckedChanged += delegate { SetStartup(startupItem.Checked); };
            menu.Items.Add(startupItem);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Exit", null, delegate { Quit(); });

            tray = new NotifyIcon();
            tray.Icon = MakeTrayIcon();
            tray.Text = "Luci";
            tray.ContextMenuStrip = menu;
            tray.DoubleClick += delegate { CallHere(); };
            tray.Visible = true;
        }

        Icon MakeTrayIcon()
        {
            // build.bat compiles penguin.ico into the exe; fall back to drawing one from the sheet
            try
            {
                Icon exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (exeIcon != null && File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "luci.ico")))
                    return new Icon(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "luci.ico"), SystemInformation.SmallIconSize);
                if (exeIcon != null) return exeIcon;
            }
            catch { }
            using (var bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.NearestNeighbor;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    g.DrawImage(sheet, new Rectangle(0, 0, 32, 32), new Rectangle(10, 12, 36, 36), GraphicsUnit.Pixel);
                }
                return Icon.FromHandle(bmp.GetHicon());
            }
        }

        // drop the penguin in from the top of whichever screen the mouse is on
        void CallHere()
        {
            Rectangle wa = Screen.FromPoint(Cursor.Position).WorkingArea;
            fx = Math.Max(wa.Left + 20 * scale, Math.Min(wa.Right - 20 * scale, Cursor.Position.X));
            fy = wa.Top + 44 * scale;
            StartAir(0, 0, Mode.Idle, false);
        }

        void SetSize(int step)
        {
            sizeStep = step;
            foreach (ToolStripMenuItem it in sizeItems) it.Checked = (int)it.Tag == step;
            scale = Math.Max(1, baseScale + sizeStep);
            BuildFrames();
            Render(true);
            SaveSettings();
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string SettingsKey = @"Software\Luci";
        const string RunValue = "Luci";

        bool IsStartup()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey))
                return k != null && k.GetValue(RunValue) != null;
        }

        void SetStartup(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (k == null) return;
                if (on) k.SetValue(RunValue, "\"" + Application.ExecutablePath + "\"");
                else if (k.GetValue(RunValue) != null) k.DeleteValue(RunValue);
            }
        }

        void LoadSettings()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(SettingsKey))
                {
                    if (k == null) return;
                    chaseEnabled = (int)k.GetValue("Chase", 1) != 0;
                    sizeStep = Math.Max(-1, Math.Min(2, (int)k.GetValue("Size", 0)));
                }
            }
            catch { }
        }

        void SaveSettings()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.CreateSubKey(SettingsKey))
                {
                    k.SetValue("Chase", chaseEnabled ? 1 : 0, RegistryValueKind.DWord);
                    k.SetValue("Size", sizeStep, RegistryValueKind.DWord);
                }
            }
            catch { }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_FIND) { OpenFinder(); return; }
            if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HOTKEY_CHAT) { OpenChat(); return; }
            base.WndProc(ref m);
        }

        void Quit()
        {
            UnregisterHotKey(Handle, HOTKEY_FIND);
            UnregisterHotKey(Handle, HOTKEY_CHAT);
            if (chat != null) chat.Goodbye();
            timer.Stop();
            tray.Visible = false;
            tray.Dispose();
            FreeFrames();
            Application.Exit();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (tray != null) tray.Visible = false;
            FreeFrames();
            base.OnFormClosed(e);
        }
    }
}
