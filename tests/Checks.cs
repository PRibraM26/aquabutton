using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

sealed class CheckButton : MicButton
{
    const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;

    internal void Pointer(int message, int id, Point client)
    {
        Point screen = PointToScreen(client);
        long packed = (ushort)screen.X | ((long)(ushort)screen.Y << 16);
        Message m = Message.Create(Handle, message, (IntPtr)id, (IntPtr)packed);
        base.WndProc(ref m);
    }

    internal FieldInfo Field(string name) { return typeof(MicButton).GetField(name, Fields); }
    internal object Get(string name) { return Field(name).GetValue(this); }

    internal Bitmap Render()
    {
        Bitmap frame = new Bitmap(Width, Height);
        using (Graphics g = Graphics.FromImage(frame))
        using (PaintEventArgs paint = new PaintEventArgs(g, ClientRectangle))
            base.OnPaint(paint);
        return frame;
    }
}

static class Checks
{
    static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
        Console.WriteLine("OK " + name);
    }

    static void CheckCommands()
    {
        int toggles = 0;
        bool recording = false;
        Handy handy = new Handy(() => new HandyState(true, recording), () => toggles++);
        handy.Update(0);
        handy.Request(true);
        handy.Update(220);
        handy.Request(false);
        handy.Update(240);
        Check(toggles == 1 && handy.Pending, "a stop waits for a preceding start to be observed");
        recording = true;
        handy.Update(450);
        Check(toggles == 2 && handy.Pending && handy.Recording, "stop dispatches after start is confirmed");
        recording = false;
        handy.Update(700);
        Check(!handy.Pending && !handy.Failed, "stop confirmation clears the request");
        handy.Request(false);
        handy.Update(710);
        Check(toggles == 2, "requesting an existing state does not toggle");
        handy.Request(true);
        handy.Update(750);
        handy.Update(7000);
        Check(toggles == 3 && !handy.Pending && handy.Failed, "a timed-out toggle is not retried");
        Handy unavailable = new Handy(() => new HandyState(false, false), () => toggles++);
        unavailable.Request(true);
        unavailable.Update(0);
        Check(toggles == 3 && unavailable.Failed, "a missing Handy process is not invoked");
    }

    static void AddPanel(Graphics g, Bitmap frame, int y)
    {
        GraphicsState save = g.Save();
        g.TranslateTransform(42, y);
        g.ScaleTransform(2f, 2f);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        Rectangle bounds = new Rectangle(Point.Empty, frame.Size);
        MethodInfo rounded = typeof(MicButton).GetMethod("Rounded", BindingFlags.Static | BindingFlags.NonPublic);
        using (GraphicsPath mask = (GraphicsPath)rounded.Invoke(null, new object[] { bounds, typeof(MicButton).GetField("Radius", BindingFlags.Static | BindingFlags.NonPublic).GetRawConstantValue() }))
        using (ImageAttributes glass = new ImageAttributes())
        {
            g.SetClip(mask);
            glass.SetColorMatrix(new ColorMatrix { Matrix33 = 0.9f });
            g.DrawImage(frame, bounds, 0, 0, frame.Width, frame.Height, GraphicsUnit.Pixel, glass);
        }
        g.Restore(save);
    }

    static void Preview(Bitmap idle, Bitmap recording, string path)
    {
        using (Bitmap preview = new Bitmap(640, 464))
        using (Graphics g = Graphics.FromImage(preview))
        using (LinearGradientBrush backdrop = new LinearGradientBrush(new Rectangle(0, 0, 640, 464),
               Color.FromArgb(14, 21, 37), Color.FromArgb(58, 64, 87), 27f))
        using (Font font = new Font("Segoe UI", 13))
        {
            g.FillRectangle(backdrop, 0, 0, preview.Width, preview.Height);
            g.DrawString("Ready", font, Brushes.White, 42, 24);
            g.DrawString("Recording", font, Brushes.White, 42, 244);
            AddPanel(g, idle, 57);
            AddPanel(g, recording, 277);
            preview.Save(path, ImageFormat.Png);
        }
    }

    [STAThread]
    static void Main(string[] args)
    {
        CheckCommands();
        Check(Marshal.SizeOf(typeof(Keyboard).GetNestedType("Input", BindingFlags.NonPublic)) == 40,
              "Windows x64 keyboard input layout");
        Application.EnableVisualStyles();
        using (CheckButton button = new CheckButton())
        {
            const int down = 0x0246, up = 0x0247, lost = 0x024C;
            Timer repeat = (Timer)button.Get("backRepeat");
            button.Pointer(down, 7, new Point(230, -1));
            Check((int)button.Get("activePointerId") == -1, "press starts inside panel");
            button.Field("activePointerId").SetValue(button, 7);
            repeat.Start();
            button.Pointer(up, 8, new Point(-10, -10));
            Check(repeat.Enabled, "unrelated touch cannot release active touch");
            button.Pointer(up, 7, new Point(-10, -10));
            Check(!repeat.Enabled && (int)button.Get("activePointerId") == -1, "release outside stops repeat");
            button.Pointer(down, 9, new Point(165, 35));
            Check((bool)button.Get("enterPending"), "touch hits the Enter zone");
            repeat.Start();
            button.Pointer(lost, 9, Point.Empty);
            Check(!repeat.Enabled && !(bool)button.Get("enterPending"), "capture loss cancels without sending Enter");
            button.Field("flashEAt").SetValue(button, 0);

            bool live = false;
            Handy handy = new Handy(() => new HandyState(true, live), () => { });
            button.Field("handy").SetValue(button, handy);
            handy.Update(0);
            using (Bitmap idle = button.Render())
            {
                live = true;
                handy.Update(250);
                using (Bitmap recording = button.Render())
                {
                    Check(idle.GetPixel(102, 24) != recording.GetPixel(102, 24), "recording rendering differs");
                    if (args.Length != 0) Preview(idle, recording, args[0]);
                }
            }
        }
    }
}
