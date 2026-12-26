using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

enum Mode { Idle, Pressed, Latched }

class MicButton : Form
{
    static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AquaButton");
    static readonly string PosFile = Path.Combine(SettingsDirectory, "panel-pos.txt");
    static readonly string ModeFile = Path.Combine(SettingsDirectory, "panel-mode.txt");
    readonly Handy handy = new Handy();
    readonly Stopwatch clock = Stopwatch.StartNew();
    const int ZoneWidth = 66;
    const int SidePadding = 7;
    const int VerticalPadding = 5;
    const int ZoneHeight = 76;
    const int W = 4 * ZoneWidth + 2 * SidePadding;
    const int H = ZoneHeight + 2 * VerticalPadding;
    const int FormH = H;
    const int ZBack = SidePadding + ZoneWidth;
    const int ZMic = ZBack + ZoneWidth;
    const int ZEnter = ZMic + ZoneWidth;
    const int Radius = 27;

    static readonly Color Mint = Color.FromArgb(104, 247, 185);
    static readonly Color Rose = Color.FromArgb(255, 116, 144);
    static readonly Color Coral = Color.FromArgb(255, 82, 93);
    static readonly Color Blue = Color.FromArgb(118, 172, 255);
    static readonly Color Cyan = Color.FromArgb(91, 233, 255);

    Mode mode = Mode.Idle;
    DateTime pressAt;
    Timer autoStop;
    Timer anim;
    Timer backRepeat;
    int lastDownTicks;
    int activePointerId = -1;
    bool mousePressed;
    int lastSendTicks;
    int lastBackTicks;
    int lastScreenCheck;
    int lastTopCheck;
    string placedOn = "";
    bool alwaysOnTop = true;

    float press;          // 0..1 яркость подсветки нажатия
    float hoverB, hoverM, hoverE, hoverP;   // плавная подсветка зон под курсором
    int flashBAt, flashMAt, flashEAt, flashPAt;   // TickCount последнего нажатия в зоне
    DateTime animStart = DateTime.Now;

    bool enterPending;      // «↑» ждут отпускания: короткий тап — Enter, долгий — меню
    DateTime enterAt;

    bool dragging;
    bool moved;
    Point dragOffset;
    ContextMenuStrip menu;

    const int HoldThresholdMs = 350;
    const int AutoStopSeconds = 180;

    public MicButton()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        alwaysOnTop = LoadMode();
        TopMost = alwaysOnTop;
        DoubleBuffered = true;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(W, FormH);
        BackColor = Color.FromArgb(12, 17, 26);
        Opacity = 0.9;
        Cursor = Cursors.Hand;
        // цель — экран планшета (spacedesk, второй экран), если он подключён;
        // без планшета кнопка остаётся на основном мониторе
        Screen target = TargetScreen();
        Rectangle wa = target.WorkingArea;
        Point saved = LoadPos();
        if (saved.IsEmpty || !wa.Contains(new Rectangle(saved, new Size(Width, Height))))
            Location = new Point(wa.Right - Width - 40, wa.Top + 40);
        else
            Location = Clamp(saved, wa);   // не оставляем половину за краем экрана
        placedOn = target.DeviceName;
        Log("screen " + target.DeviceName + " " + wa);

        menu = new ContextMenuStrip();
        menu.Items.Add("Закрепить здесь", null, delegate
        {
            SavePos(Location);
            Log("pin " + Location.X + "," + Location.Y);
        });
        menu.Items.Add("Вернуть в правый верхний угол", null, delegate
        {
            SnapToCorner();
            SavePos(Location);
            Log("pin corner " + Location.X + "," + Location.Y);
        });
        menu.Items.Add(new ToolStripSeparator());
        ToolStripMenuItem topItem = new ToolStripMenuItem("Поверх всех окон");
        topItem.Checked = alwaysOnTop;
        topItem.CheckOnClick = true;
        topItem.Click += delegate { SetAlwaysOnTop(topItem.Checked); };
        menu.Items.Add(topItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Закрыть", null, delegate { Application.Exit(); });

        autoStop = new Timer();
        autoStop.Interval = AutoStopSeconds * 1000;
        autoStop.Tick += delegate { autoStop.Stop(); if (mode == Mode.Latched) StopRecording(); };

        anim = new Timer();
        anim.Interval = 16;
        anim.Tick += delegate { Animate(); };
        anim.Start();

        ApplyShape();

        backRepeat = new Timer();
        backRepeat.Interval = 450;
        backRepeat.Tick += delegate
        {
            SendBackspace(true);
            backRepeat.Interval = 55;
        };
    }

    static Point LoadPos()
    {
        try
        {
            if (!System.IO.File.Exists(PosFile)) return Point.Empty;
            string[] parts = System.IO.File.ReadAllText(PosFile).Split(',');
            return new Point(int.Parse(parts[0]), int.Parse(parts[1]));
        }
        catch { return Point.Empty; }
    }

    static void SavePos(Point p)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            File.WriteAllText(PosFile, p.X + "," + p.Y);
        }
        catch (IOException ex) { Log(ex.Message); }
        catch (UnauthorizedAccessException ex) { Log(ex.Message); }
    }

    static bool LoadMode()
    {
        try
        {
            if (!System.IO.File.Exists(ModeFile)) return true;
            return System.IO.File.ReadAllText(ModeFile).Trim() != "desktop";
        }
        catch { return true; }
    }

    static void SaveMode(bool onTop)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            File.WriteAllText(ModeFile, onTop ? "top" : "desktop");
        }
        catch (IOException ex) { Log(ex.Message); }
        catch (UnauthorizedAccessException ex) { Log(ex.Message); }
    }

    [DllImport("user32.dll")]
    static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
    const uint SWP_NOSIZE = 0x0001;
    const uint SWP_NOMOVE = 0x0002;
    const uint SWP_NOACTIVATE = 0x0010;
    const uint SWP_NOOWNERZORDER = 0x0200;

    void ApplyTopmost()
    {
        try
        {
            SetWindowPos(Handle, alwaysOnTop ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0,
                         SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
        }
        catch { }
    }

    void SetAlwaysOnTop(bool on)
    {
        alwaysOnTop = on;
        TopMost = on;
        ApplyTopmost();
        SaveMode(on);
        Log("always-on-top " + on);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplayDevices(string dev, uint n, ref DISPLAY_DEVICE dd, uint flags);

    /// <summary>Виртуальный экран spacedesk (планшет)? Смотрим на имя адаптера.</summary>
    static bool IsTabletScreen(string deviceName)
    {
        try
        {
            DISPLAY_DEVICE dd = new DISPLAY_DEVICE();
            dd.cb = Marshal.SizeOf(typeof(DISPLAY_DEVICE));
            for (uint i = 0; EnumDisplayDevices(null, i, ref dd, 0); i++)
                if (string.Equals(dd.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                    return dd.DeviceString != null &&
                           dd.DeviceString.IndexOf("spacedesk", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch { }
        return false;
    }

    static Screen TargetScreen()
    {
        foreach (Screen s in Screen.AllScreens)
            if (IsTabletScreen(s.DeviceName)) return s;
        return Screen.PrimaryScreen;
    }

    static Screen ScreenAt(Point p)
    {
        foreach (Screen s in Screen.AllScreens)
            if (s.WorkingArea.Contains(p)) return s;
        return TargetScreen();
    }

    /// <summary>Зажать координаты так, чтобы окно целиком лежало в рабочей области.</summary>
    static Point Clamp(Point p, Rectangle wa)
    {
        int x = Math.Max(wa.Left, Math.Min(p.X, wa.Right - W));
        int y = Math.Max(wa.Top, Math.Min(p.Y, wa.Bottom - FormH));
        return new Point(x, y);
    }

    void SnapToCorner()
    {
        Rectangle wa = TargetScreen().WorkingArea;
        Location = new Point(wa.Right - Width - 40, wa.Top + 40);
    }

    void ApplyShape()
    {
        using (GraphicsPath pill = Rounded(new Rectangle(0, 0, W, H), Radius))
            Region = new Region(pill);
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= 0x08000000;
            cp.ExStyle |= 0x00000080;
            return cp;
        }
    }

    public static void Log(string s)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            string path = Path.Combine(SettingsDirectory, "aquabutton.log");
            if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024)
                File.WriteAllText(path, string.Empty);
            System.IO.File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss.fff") + " " + s + Environment.NewLine);
        }
        catch { }
    }

    /// <summary>Плавное приближение значения к цели; true — если что-то изменилось.</summary>
    static bool Ease(ref float v, float target)
    {
        float next = v + (target - v) * 0.22f;
        if (Math.Abs(next - v) > 0.004f) { v = next; return true; }
        if (Math.Abs(v - target) > 0.002f) { v = target; return true; }
        return false;
    }

    bool lastReady;
    bool lastRecording;

    void Animate()
    {
        bool changed = false;

        // Re-evaluate the target when the tablet connects or the desktop is rearranged.
        int nowT = Environment.TickCount;
        if (unchecked(nowT - lastScreenCheck) > 2000 || lastScreenCheck == 0)
        {
            lastScreenCheck = nowT;
            Screen cur = TargetScreen();
            Rectangle cwa = cur.WorkingArea;
            Point was = Location;
            bool onScreen = cwa.Contains(new Rectangle(Location, new Size(Width, Height)));
            if (!dragging && (placedOn != cur.DeviceName || !onScreen))
            {
                Point psaved = LoadPos();
                if (!psaved.IsEmpty && cwa.Contains(new Rectangle(psaved, new Size(Width, Height))))
                    Location = Clamp(psaved, cwa);
                else
                    Location = new Point(cwa.Right - Width - 40, cwa.Top + 40);
                placedOn = cur.DeviceName;
                Log("screen heal: " + cur.DeviceName + " " + cwa + " was " + was);
                ApplyShape();
                changed = true;
            }
        }

        handy.Update(clock.ElapsedMilliseconds);
        bool ready = handy.Available && !handy.Failed;
        if (ready != lastReady)
        {
            lastReady = ready;
            changed = true;
        }
        if (handy.Recording != lastRecording)
        {
            lastRecording = handy.Recording;
            changed = true;
        }

        if (!handy.Pending && mode != Mode.Pressed)
        {
            if (mode == Mode.Idle && handy.Recording)
            {
                mode = Mode.Latched;
                animStart = DateTime.Now;
                changed = true;
            }
            else if (mode == Mode.Latched && !handy.Recording)
            {
                mode = Mode.Idle;
                autoStop.Stop();
                changed = true;
            }
        }

        float target = mode == Mode.Idle ? 0f : (mode == Mode.Pressed ? 0.95f : 0.55f);
        if (mode == Mode.Latched)
        {
            double t = (DateTime.Now - animStart).TotalSeconds;
            target = 0.55f + 0.35f * (float)Math.Sin(t * 4.2);
        }

        float next = press + (target - press) * 0.35f;
        if (Math.Abs(next - press) > 0.005f) { press = next; changed = true; }
        else if (Math.Abs(target - press) > 0.001f) { press = target; changed = true; }

        // подсветка зон под курсором
        // Режим «поверх всех» возвращаем силой: Windows и сторонние окна
        // иногда снимают нашу верхнюю позицию, флаг при этом остаётся.
        if (alwaysOnTop && (unchecked(nowT - lastTopCheck) > 2000 || lastTopCheck == 0))
        {
            lastTopCheck = nowT;
            ApplyTopmost();
        }

        try
        {
            Point mp = PointToClient(Cursor.Position);
            bool inside = ClientRectangle.Contains(mp);
            changed |= Ease(ref hoverB, inside && InBack(mp) ? 1f : 0f);
            changed |= Ease(ref hoverM, inside && InMic(mp) ? 1f : 0f);
            changed |= Ease(ref hoverE, inside && InEnter(mp) ? 1f : 0f);
            changed |= Ease(ref hoverP, inside && InPaste(mp) ? 1f : 0f);
        }
        catch { }

        // вспышки живут 450 мс — пока они горят, кадры нужны непрерывно
        int tick = Environment.TickCount;
        if (unchecked(tick - flashBAt) < 500 || unchecked(tick - flashEAt) < 500
            || unchecked(tick - flashMAt) < 500 || unchecked(tick - flashPAt) < 500)
            changed = true;

        if (changed || handy.Recording) Invalidate();
    }

    static GraphicsPath Rounded(Rectangle r, int radius)
    {
        GraphicsPath p = new GraphicsPath();
        int d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static GraphicsPath RoundedF(RectangleF r, float radius)
    {
        GraphicsPath p = new GraphicsPath();
        float d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static void ArrowLeft(Graphics g, int cx, int cy, float s)
    {
        using (Pen p = new Pen(Color.FromArgb(246, 255, 255, 255), 2.9f))
        {
            p.StartCap = LineCap.Round;
            p.EndCap = LineCap.Round;
            p.LineJoin = LineJoin.Round;
            g.DrawLine(p, cx + 10 * s, cy, cx - 9 * s, cy);
            g.DrawLines(p, new PointF[] {
                new PointF(cx - 1 * s, cy - 7 * s),
                new PointF(cx - 9 * s, cy),
                new PointF(cx - 1 * s, cy + 7 * s) });
        }
    }

    static void ArrowUp(Graphics g, int cx, int cy, float s)
    {
        using (Pen p = new Pen(Color.FromArgb(246, 255, 255, 255), 2.9f))
        {
            p.StartCap = LineCap.Round;
            p.EndCap = LineCap.Round;
            p.LineJoin = LineJoin.Round;
            g.DrawLine(p, cx, cy + 10 * s, cx, cy - 10 * s);
            g.DrawLines(p, new PointF[] {
                new PointF(cx - 7 * s, cy - 2 * s),
                new PointF(cx, cy - 10 * s),
                new PointF(cx + 7 * s, cy - 2 * s) });
        }
    }

    static void Mic(Graphics g, int cx, int cy, Color color)
    {
        // капсула с лёгким градиентом — так объёмнее, чем плоская заливка
        RectangleF cap = new RectangleF(cx - 6.5f, cy - 18, 13, 21);
        using (GraphicsPath cp = RoundedF(cap, 6.5f))
        using (LinearGradientBrush b = new LinearGradientBrush(
                   cap, color,
                   Color.FromArgb((int)(color.A * 0.72f), color.R, color.G, color.B),
                   LinearGradientMode.Vertical))
        {
            g.FillPath(b, cp);
        }
        using (Pen p = new Pen(color, 2.5f))
        {
            p.StartCap = LineCap.Round;
            p.EndCap = LineCap.Round;
            g.DrawArc(p, cx - 12, cy - 12, 24, 26, 0, 180);
            g.DrawLine(p, cx, cy + 14, cx, cy + 19);
            g.DrawLine(p, cx - 6.5f, cy + 19, cx + 6.5f, cy + 19);
        }
    }

    static void FillZone(Graphics g, Rectangle r, Color accent, bool active, float feedback)
    {
        RectangleF tile = new RectangleF(r.X + 3, r.Y + 5, r.Width - 6, r.Height - 10);
        using (GraphicsPath shape = RoundedF(tile, 17f))
        using (LinearGradientBrush tint = new LinearGradientBrush(tile,
                   Color.FromArgb(active ? 122 : 61, accent),
                   Color.FromArgb(active ? 64 : 28, accent), LinearGradientMode.Vertical))
        using (Pen rim = new Pen(Color.FromArgb(active ? 174 : 63, accent), 1f))
        {
            g.FillPath(tint, shape);
            g.DrawPath(rim, shape);
            if (feedback > 0.01f)
                using (SolidBrush shine = new SolidBrush(Color.FromArgb((int)(86 * feedback), accent)))
                    g.FillPath(shine, shape);
        }

        RectangleF light = new RectangleF(r.X + 20, active ? r.Y + 10 : r.Bottom - 14, r.Width - 40, 4);
        using (GraphicsPath glow = RoundedF(light, 2f))
        using (SolidBrush halo = new SolidBrush(Color.FromArgb(active ? 135 : 65, accent)))
        using (Pen line = new Pen(Color.FromArgb(active ? 255 : 191, accent), 1f))
        {
            g.FillPath(halo, glow);
            g.DrawLine(line, light.Left + 2, light.Y + 2, light.Right - 2, light.Y + 2);
        }
    }

    /// <summary>Яркость вспышки зоны: 1 сразу после нажатия, 0 через 450 мс.</summary>
    static float Flash(int at)
    {
        if (at == 0) return 0f;
        float dt = unchecked(Environment.TickCount - at) / 450f;
        if (dt <= 0f) return 1f;
        if (dt >= 1f) return 0f;
        return (1f - dt) * (1f - dt);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(BackColor);

        bool recording = handy.Recording;
        Rectangle rect = new Rectangle(0, 0, W - 1, H - 1);
        Rectangle mid = new Rectangle(ZBack, VerticalPadding, ZoneWidth, ZoneHeight);
        Rectangle enter = new Rectangle(ZMic, VerticalPadding, ZoneWidth, ZoneHeight);
        Rectangle paste = new Rectangle(ZEnter, VerticalPadding, ZoneWidth, ZoneHeight);
        int cy = H / 2;

        float fb = Flash(flashBAt), fm = Flash(flashMAt);
        float fe = Flash(flashEAt), fp = Flash(flashPAt);

        using (GraphicsPath pill = Rounded(rect, Radius))
        {
            g.SetClip(pill);

            using (LinearGradientBrush glass = new LinearGradientBrush(rect,
                       Color.FromArgb(38, 49, 67), BackColor, LinearGradientMode.Vertical))
                g.FillPath(glass, pill);

            FillZone(g, new Rectangle(SidePadding, VerticalPadding, ZoneWidth, ZoneHeight), Mint, false, 0.2f * hoverB + 0.7f * fb);
            FillZone(g, mid, recording ? Coral : Rose, recording, 0.15f * hoverM + 0.5f * fm + 0.3f * press);
            FillZone(g, enter, Blue, false, 0.2f * hoverE + 0.7f * fe);
            FillZone(g, paste, Cyan, false, 0.2f * hoverP + 0.7f * fp);

            g.ResetClip();
        }

        // тонкая светлая кромка изнутри — читается как настоящая кнопка
        using (GraphicsPath inner = RoundedF(new RectangleF(1.5f, 1.5f, W - 3, H - 3), Radius - 1.5f))
        using (Pen p = new Pen(Color.FromArgb(85, 211, 231, 255), 1f))
            g.DrawPath(p, inner);

        int micX = (ZBack + ZMic) / 2;
        ArrowLeft(g, SidePadding + ZoneWidth / 2, cy, 1f);
        ArrowUp(g, (ZMic + ZEnter) / 2, cy, 1f);
        PasteGlyph(g, ZEnter + ZoneWidth / 2, cy);
        // Amber indicates an unavailable Handy process or unconfirmed command.
        Mic(g, micX, cy - 1, (handy.Available && !handy.Failed) ? Color.White : Color.FromArgb(255, 198, 96));

        if (recording)
        {
            double t = (DateTime.Now - animStart).TotalSeconds;

            // два расходящихся кольца — «слушаю»
            for (int i = 0; i < 2; i++)
            {
                float ph = (float)((t * 0.75 + i * 0.5) % 1.0);
                float r = 20 + ph * 15;
                int a = (int)(85 * (1 - ph));
                if (a <= 0) continue;
                using (Pen ring = new Pen(Color.FromArgb(a, 255, 232, 224), 2f))
                    g.DrawEllipse(ring, micX - r, cy - r, r * 2, r * 2);
            }

        }
    }

    bool InBack(Point p) { return p.Y < H && p.X < ZBack; }
    bool InMic(Point p) { return p.Y < H && p.X >= ZBack && p.X < ZMic; }
    bool InEnter(Point p) { return p.Y < H && p.X >= ZMic && p.X < ZEnter; }
    bool InPaste(Point p) { return p.Y < H && p.X >= ZEnter; }

    static void PasteGlyph(Graphics g, int cx, int cy)
    {
        using (GraphicsPath back = Rounded(new Rectangle(cx - 12, cy - 11, 14, 17), 3))
        using (SolidBrush b = new SolidBrush(Color.FromArgb(150, 255, 255, 255)))
            g.FillPath(b, back);
        using (GraphicsPath front = Rounded(new Rectangle(cx - 3, cy - 6, 14, 17), 3))
        using (SolidBrush b = new SolidBrush(Color.White))
            g.FillPath(b, front);
    }

    void StartRecording() { handy.Request(true); }

    void StopRecording()
    {
        handy.Request(false);
        autoStop.Stop();
        mode = Mode.Idle;
        Invalidate();
        Log("stop");
    }

    void SendEnter()
    {
        int now = Environment.TickCount;
        if (unchecked(now - lastSendTicks) < 400) return;
        lastSendTicks = now;
        Keyboard.Tap(0x0D);
        Log("enter");
    }

    void SendBackspace(bool repeat)
    {
        int now = Environment.TickCount;
        if (!repeat)
        {
            if (unchecked(now - lastBackTicks) < 120) return;
            lastBackTicks = now;
            Log("back");
        }
        Keyboard.Tap(0x08);
    }

    void OnPress(Point p)
    {
        int now = Environment.TickCount;

        if (InPaste(p))
        {
            flashPAt = now;
            Keyboard.Paste();
            Log("paste");
            Invalidate();
            return;
        }

        if (InBack(p))
        {
            flashBAt = now;
            SendBackspace(false);
            backRepeat.Stop();
            backRepeat.Interval = 450;
            backRepeat.Start();
            Invalidate();
            return;
        }
        if (InEnter(p))
        {
            flashEAt = now;
            enterAt = DateTime.Now;
            enterPending = true;
            Invalidate();
            return;
        }

        if (unchecked(now - lastDownTicks) < 400) return;
        lastDownTicks = now;
        flashMAt = now;

        if (mode == Mode.Latched) { StopRecording(); return; }
        if (mode != Mode.Idle || !handy.Available) return;

        mode = Mode.Pressed;
        pressAt = DateTime.Now;
        animStart = DateTime.Now;
        Invalidate();
        StartRecording();
    }

    void OnRelease()
    {
        backRepeat.Stop();

        if (enterPending)
        {
            enterPending = false;
            double heldMs = (DateTime.Now - enterAt).TotalMilliseconds;
            // короткий тап — Enter; удержание — меню (на сенсоре правой кнопки нет)
            if (heldMs < 800) SendEnter();
            else menu.Show(Cursor.Position);
        }

        if (mode != Mode.Pressed) return;

        double held = (DateTime.Now - pressAt).TotalMilliseconds;
        if (held >= HoldThresholdMs) StopRecording();
        else
        {
            mode = Mode.Latched;
            animStart = DateTime.Now;
            Invalidate();
            autoStop.Stop();
            autoStop.Start();
            Log("latch");
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && activePointerId < 0 && !mousePressed)
        {
            Log(string.Format("mouse down client=({0},{1}) win=({2},{3})", e.X, e.Y, Location.X, Location.Y));
            mousePressed = true;
            Capture = true;
            OnPress(e.Location);
        }
        else if (e.Button == MouseButtons.Right)
        {
            dragging = true;
            moved = false;
            dragOffset = new Point(Cursor.Position.X - Location.X, Cursor.Position.Y - Location.Y);
        }
    }

    protected override void WndProc(ref Message m)
    {
        const int WM_POINTERDOWN = 0x0246;
        const int WM_POINTERUP = 0x0247;
        const int WM_POINTERCAPTURECHANGED = 0x024C;
        const int WM_MOUSEACTIVATE = 0x0021;
        const int MA_NOACTIVATE = 3;

        // Клик по кнопке не должен забирать фокус: иначе распознанный текст
        // вставляется в пустое окошко кнопки, а не в поле ввода приложения.
        if (m.Msg == WM_MOUSEACTIVATE)
        {
            m.Result = (IntPtr)MA_NOACTIVATE;
            return;
        }

        if (m.Msg == WM_POINTERDOWN || m.Msg == WM_POINTERUP || m.Msg == WM_POINTERCAPTURECHANGED)
        {
            int pointerId = (int)((long)m.WParam & 0xFFFF);
            if (m.Msg != WM_POINTERDOWN)
            {
                if (pointerId != activePointerId) return;
                activePointerId = -1;
                if (m.Msg == WM_POINTERUP) OnRelease();
                else CancelPress();
                return;
            }

            int sx = (short)((long)m.LParam & 0xFFFF);
            int sy = (short)(((long)m.LParam >> 16) & 0xFFFF);
            Point client = PointToClient(new Point(sx, sy));
            if (activePointerId >= 0 || mousePressed || !ClientRectangle.Contains(client)) return;
            activePointerId = pointerId;
            OnPress(client);
            return;
        }
        base.WndProc(ref m);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (dragging)
        {
            Location = new Point(Cursor.Position.X - dragOffset.X, Cursor.Position.Y - dragOffset.Y);
            moved = true;
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Left && mousePressed)
        {
            mousePressed = false;
            OnRelease();
            Capture = false;
        }
        if (e.Button == MouseButtons.Right)
        {
            dragging = false;
            if (!moved) menu.Show(Cursor.Position);
            else
            {
                Location = Clamp(Location, ScreenAt(Cursor.Position).WorkingArea);
                SavePos(Location);
            }
        }
    }

    void CancelPress()
    {
        enterPending = false;
        backRepeat.Stop();
        if (mode == Mode.Pressed) StopRecording();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture && mousePressed)
        {
            mousePressed = false;
            CancelPress();
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        Log("closing: " + e.CloseReason);
        base.OnFormClosing(e);
    }
}

static class Program
{
    // Keep ownership for the entire WinForms message loop.
    static System.Threading.Mutex mutex;

    [STAThread]
    static void Main()
    {
        bool createdNew;
        mutex = new System.Threading.Mutex(true, "AquaButton_SingleInstance_9f2c", out createdNew);
        if (!createdNew) return;

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += delegate(object s, System.Threading.ThreadExceptionEventArgs e)
        {
            MicButton.Log("UI exception: " + e.Exception.GetType().Name + ": " + e.Exception.Message);
        };
        AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
        {
            MicButton.Log("unhandled: " + e.ExceptionObject);
        };
        MicButton b = new MicButton();
        Application.Run(b);
        GC.KeepAlive(mutex);
    }
}
