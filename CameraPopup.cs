// CameraPopup - shows a live camera in the corner of the screen when Home Assistant reports motion.
// Built on this PC by Setup.cmd with the C# compiler included in Windows (C# 5 syntax only).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

class Camera
{
    public string Name, Url;
    public string[] Triggers;
    public double Aspect, Height;   // Height = share of the screen height
    public double LensK1, LensK2;   // flattens a fisheye picture; 0 = leave it alone
    public int Priority, StartupSeconds;
    public bool UntilMotionStops;
    public DoorAction Action;
}

// A button on the pop-up that asks Home Assistant to do one thing, such as open the garage
class DoorAction
{
    public string Label, Busy, Done, Entity, ReadyState, DoneState, Service;
}

static class Program
{
    public static string Dir = AppDomain.CurrentDomain.BaseDirectory;
    public static bool IsWindows = Environment.OSVersion.Platform == PlatformID.Win32NT;
    static readonly object logLock = new object();

    public static void Log(string s)
    {
        try
        {
            lock (logLock)
            {
                string p = Path.Combine(Dir, "popup.log");
                if (File.Exists(p) && new FileInfo(p).Length > 500000)
                {
                    File.Delete(p + ".old");
                    File.Move(p, p + ".old");
                }
                File.AppendAllText(p, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + s + Environment.NewLine);
            }
        }
        catch { }
    }

    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static void Main(string[] args)
    {
        bool first;
        using (Mutex m = new Mutex(true, "CameraPopup_single_instance", out first))
        {
            if (!first && Array.IndexOf(args, "--restart") >= 0)
            {
                // started by an update: give the old copy time to close
                try { first = m.WaitOne(15000); } catch (AbandonedMutexException) { first = true; }
            }
            if (!first) { MessageBox.Show("Camera Popup is already running. Look for its icon near the clock."); return; }
            if (IsWindows) { try { SetProcessDPIAware(); } catch { } }
            Application.EnableVisualStyles();
            Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Log("ERROR " + e.Exception); };
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e) { Log("FATAL " + e.ExceptionObject); };
            try { Application.Run(new App()); }
            catch (Exception ex) { Log("FATAL " + ex); MessageBox.Show(ex.Message, "Camera Popup"); }
        }
    }
}

// ---------- Windows that stay on top and never take focus ----------
class OverlayForm : Form
{
    const int WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WS_DISABLED = 0x08000000;
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int hgt, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);

    readonly bool clickable;
    readonly int corners;   // Windows 11 corner style: 2 = round, 3 = small round

    public OverlayForm(bool clickable, int corners)
    {
        this.clickable = clickable;
        this.corners = corners;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            if (Program.IsWindows)
            {
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                if (!clickable) cp.Style |= WS_DISABLED;   // a stray click can't pull focus out of a game
            }
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (!Program.IsWindows) return;
        int v = corners;
        try
        {
            int r = DwmSetWindowAttribute(Handle, 33, ref v, 4);   // 33 = window corner preference
            if (r != 0) Program.Log("Rounded corners aren't available (0x" + r.ToString("x") + ")");
        }
        catch { }
    }

    protected override void WndProc(ref Message m)
    {
        if (Program.IsWindows && m.Msg == 0x21) { m.Result = new IntPtr(3); return; }   // WM_MOUSEACTIVATE: take the click, not the focus
        base.WndProc(ref m);
    }

    public void StayOnTop(OverlayForm below)
    {
        // NOSIZE | NOMOVE | NOACTIVATE | NOOWNERZORDER, directly under "below" or at the very top
        if (Program.IsWindows && Visible)
            SetWindowPos(Handle, below != null && below.Visible ? below.Handle : new IntPtr(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x200);
    }
}

// The X. It's a window of its own because the live video would draw over anything inside the pop-up.
class CloseButton : OverlayForm
{
    bool hot;

    public CloseButton() : base(true, 3)
    {
        DoubleBuffered = true;
        BackColor = Color.FromArgb(32, 32, 32);
        MouseEnter += delegate { hot = true; Invalidate(); };
        MouseLeave += delegate { hot = false; Invalidate(); };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(hot ? Color.FromArgb(196, 43, 28) : BackColor);
        e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        float a = ClientSize.Width * 0.33f, b = ClientSize.Width - 1 - a;
        using (Pen p = new Pen(Color.White, Math.Max(1.5f, ClientSize.Width / 16f)))
        {
            e.Graphics.DrawLine(p, a, a, b, b);
            e.Graphics.DrawLine(p, a, b, b, a);
        }
    }
}

class ActionButton : OverlayForm
{
    string text = "";
    Color back = Color.Empty;
    bool hot, usable;
    public event Action Pressed;

    public ActionButton() : base(true, 2)
    {
        DoubleBuffered = true;
        Font = new Font("Segoe UI Semibold", 10f);
        MouseEnter += delegate { hot = true; Invalidate(); };
        MouseLeave += delegate { hot = false; Invalidate(); };
        MouseDown += delegate(object o, MouseEventArgs e) { if (e.Button == MouseButtons.Left && usable && Pressed != null) Pressed(); };
    }

    // One size for every wording, so the button never moves or stretches when its text changes
    public Rectangle Spot(string[] wordings, Rectangle video)
    {
        int h = Font.Height + 18, w = 0;
        foreach (string t in wordings) w = Math.Max(w, TextRenderer.MeasureText(t, Font).Width + 36);
        w = Math.Min(video.Width - 20, w);
        w += (video.Width - w) % 2;   // keeps it exactly in the middle
        return new Rectangle(video.X + (video.Width - w) / 2, video.Bottom - h - 14, w, h);
    }

    public void Set(string t, Color c, bool canPress)
    {
        if (t == text && c == back && canPress == usable) return;
        text = t; back = c; usable = canPress;
        BackColor = c;   // so even the very first frame is the right color
        Cursor = canPress ? Cursors.Hand : Cursors.Default;
        Invalidate();
        if (Visible) Update();
    }

    // Placed before and again after it's shown, because Windows can shift a new window
    public void Appear(Rectangle at)
    {
        Bounds = at;
        Show();
        Bounds = at;
        Update();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(hot && usable ? ControlPaint.Light(back, 0.25f) : back);
        TextRenderer.DrawText(e.Graphics, text, Font, ClientRectangle, usable ? Color.White : Color.FromArgb(205, 205, 205),
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }
}

// A see-through sheet over the video that catches the mouse, because the player would otherwise take it
class DragGlass : OverlayForm
{
    public DragGlass() : base(true, 2)
    {
        BackColor = Color.Black;
        if (Program.IsWindows) Opacity = 0.01;
    }
}

class VideoPanel : Panel
{
    public VideoPanel() { DoubleBuffered = true; }
}

class PopupForm : OverlayForm
{
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);

    public readonly VideoPanel Video = new VideoPanel();
    public readonly CloseButton CloseX = new CloseButton();
    public readonly ActionButton Door = new ActionButton();
    public readonly DragGlass Glass = new DragGlass();
    public bool Dragging;
    public event Action Changed;      // moved or resized by the user
    public string[] DoorTexts;        // null when this camera has no button
    const int Left1 = 1, Right1 = 2, Top1 = 4, Bottom1 = 8, SmallestHeight = 150;
    int zone;
    Point grabbed;
    Rectangle before;
    double aspect = 1;
    readonly System.Windows.Forms.Timer spin = new System.Windows.Forms.Timer();
    readonly Stopwatch clock = Stopwatch.StartNew();
    bool live;
    DateTime liveAt;
    public bool Revealed;

    public PopupForm() : base(false, 2)
    {
        BackColor = Color.Black;
        Video.Dock = DockStyle.Fill;
        Video.BackColor = Color.Black;
        Video.Paint += delegate(object o, PaintEventArgs e) { PaintSpinner(e.Graphics); };
        Controls.Add(Video);
        Glass.MouseDown += delegate(object o, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            zone = ZoneAt(Cursor.Position);
            grabbed = Cursor.Position;
            before = Bounds;
            Dragging = true;
        };
        Glass.MouseMove += delegate
        {
            if (Dragging) Follow(Cursor.Position);
            else Glass.Cursor = CursorFor(ZoneAt(Cursor.Position));
        };
        Glass.MouseUp += delegate { EndDrag(); };
        Glass.MouseCaptureChanged += delegate { EndDrag(); };
        spin.Interval = 15;
        spin.Tick += delegate { Video.Invalidate(SpinnerArea()); };
        spin.Start();
    }

    Rectangle SpinnerArea()
    {
        int d = Math.Max(36, Video.Height / 9);
        return new Rectangle((Video.Width - d) / 2 - 4, (Video.Height - d) / 2 - 4, d + 8, d + 8);
    }

    // A ring like the Windows 11 one: the arc grows and shrinks while it turns. Live video covers it.
    void PaintSpinner(Graphics g)
    {
        const double cycle = 2.0;   // seconds to grow and shrink once
        double t = clock.Elapsed.TotalSeconds, n = Math.Floor(t / cycle), u = t / cycle - n;
        double head = Ease(Math.Min(1, u * 2)), tail = Ease(Math.Max(0, u * 2 - 1));
        float start = (float)((-90 + 200 * t + 260 * (n + tail)) % 360);
        float sweep = (float)(14 + 260 * (head - tail));
        Rectangle a = SpinnerArea();
        float w = Math.Max(3f, a.Width / 12f);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using (Pen p = new Pen(Color.White, w))
        {
            p.StartCap = p.EndCap = System.Drawing.Drawing2D.LineCap.Round;
            g.DrawArc(p, a.X + 4 + w / 2, a.Y + 4 + w / 2, a.Width - 8 - w, a.Height - 8 - w, start, sweep);
        }
    }

    static double Ease(double x) { return x * x * (3 - 2 * x); }

    // Until there is video it waits just below every screen, where it can load without being seen
    public void Place(Rectangle spot)
    {
        aspect = (double)spot.Width / spot.Height;
        Bounds = Revealed ? spot : new Rectangle(spot.X, SystemInformation.VirtualScreen.Bottom + 200, spot.Width, spot.Height);
        Arrange();
    }

    protected override void OnLocationChanged(EventArgs e) { base.OnLocationChanged(e); Arrange(); }
    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); Arrange(); }

    // Keeps the X, the button and the glass attached to the video
    void Arrange()
    {
        if (CloseX == null || Door == null || Glass == null) return;   // still being built
        int s = Math.Max(26, Screen.PrimaryScreen.Bounds.Height / 45);
        CloseX.Bounds = new Rectangle(Right - s - 10, Top + 10, s, s);
        if (Glass.Visible) Glass.Bounds = Bounds;
        if (DoorTexts != null && Door.Visible) Door.Bounds = Door.Spot(DoorTexts, Bounds);
    }

    public void ShowGlass()
    {
        if (Glass.Visible) return;
        Glass.Bounds = Bounds;
        Glass.Show();
        Glass.Bounds = Bounds;
    }

    // --- dragging moves it; dragging a corner resizes it and keeps its shape ---
    int ZoneAt(Point p)
    {
        const int corner = 22;
        bool l = p.X < Left + corner, rr = p.X >= Right - corner, t = p.Y < Top + corner, b = p.Y >= Bottom - corner;
        return (l || rr) && (t || b) ? (l ? Left1 : Right1) | (t ? Top1 : Bottom1) : 0;
    }

    static Cursor CursorFor(int z)
    {
        if (z == 0) return Cursors.SizeAll;
        if (z == (Left1 | Top1) || z == (Right1 | Bottom1)) return Cursors.SizeNWSE;
        return Cursors.SizeNESW;
    }

    void Follow(Point p)
    {
        int dx = p.X - grabbed.X, dy = p.Y - grabbed.Y;
        if (zone == 0) { Location = new Point(before.X + dx, before.Y + dy); return; }
        Rectangle wa = Screen.FromRectangle(before).WorkingArea;
        double h = Math.Max((before.Width + ((zone & Right1) != 0 ? dx : -dx)) / aspect, before.Height + ((zone & Bottom1) != 0 ? dy : -dy));
        h = Math.Max(SmallestHeight, Math.Min(h, Math.Min(wa.Height, wa.Width / aspect)));
        int hh = (int)Math.Round(h), ww = (int)Math.Round(h * aspect);
        Bounds = new Rectangle((zone & Left1) != 0 ? before.Right - ww : before.X, (zone & Top1) != 0 ? before.Bottom - hh : before.Y, ww, hh);
    }

    void EndDrag()
    {
        if (!Dragging) return;
        Dragging = false;
        if (Bounds == before) return;
        Bounds = Inside(Bounds, Screen.FromRectangle(Bounds).WorkingArea);
        if (Changed != null) Changed();
    }

    public static Rectangle Inside(Rectangle b, Rectangle area)
    {
        b.X = Math.Max(area.X, Math.Min(b.X, area.Right - b.Width));
        b.Y = Math.Max(area.Y, Math.Min(b.Y, area.Bottom - b.Height));
        return b;
    }

    // The X appears only while the mouse is near the top right corner of the video
    public void UpdateCloseButton(bool force)
    {
        int reach = CloseX.Width * 3;
        bool near = force || new Rectangle(Right - reach, Top, reach, reach).Contains(Cursor.Position);
        if (near && !CloseX.Visible)
        {
            Rectangle at = CloseX.Bounds;
            CloseX.Show();
            CloseX.Bounds = at;
        }
        else if (!near && CloseX.Visible) CloseX.Hide();
        // front to back: the X, the door button, then the video under whichever of them is lowest
        Door.StayOnTop(null);
        CloseX.StayOnTop(null);
        Glass.StayOnTop(Door.Visible ? (OverlayForm)Door : CloseX);
        StayOnTop(Glass);
    }

    // The player adds its own window inside the panel when live video begins. Returns true once, at that moment.
    public bool CheckLive()
    {
        bool now = Program.IsWindows ? GetWindow(Video.Handle, 5) != IntPtr.Zero   // 5 = GW_CHILD
                                     : clock.Elapsed.TotalSeconds > 5;             // only for testing away from Windows
        if (now == live) return false;
        live = now;
        liveAt = DateTime.Now;
        spin.Enabled = !live;
        if (!live) Video.Invalidate();
        return live;
    }

    // True a moment after video begins, so the first frame is already drawn
    public bool ReadyToReveal { get { return !Revealed && live && (DateTime.Now - liveAt).TotalMilliseconds > 250; } }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { spin.Dispose(); CloseX.Dispose(); Door.Dispose(); Glass.Dispose(); }
        base.Dispose(disposing);
    }
}

// ---------- Tray icon, timers and pop-up control ----------
class App : ApplicationContext
{
    readonly NotifyIcon tray = new NotifyIcon();
    readonly Control ui = new Control();
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
    readonly List<Camera> cameras = new List<Camera>();
    bool forceX;
    static bool codeUpdates;   // "autoUpdate" in cameras.json, off unless set
    MenuItem pauseItem, updateItem;
    DateTime codeSeen, configSeen, nextCheck;
    PopupForm popup;
    Process player;
    PopupForm oldPopup;   // the camera already on screen stays there until its replacement has video
    Process oldPlayer;
    Camera current;
    DateTime hideAt, startedAt, nextStart;
    int starts, seconds;
    const int AfterMotion = 10, LongestSeconds = 300;   // stay this long after motion ends; give up on a sensor stuck "on"
    bool testing;
    DateTime motionSince;
    readonly Dictionary<string, string> sensors = new Dictionary<string, string>();   // latest state of each motion sensor
    bool paused;
    string haUrl, mpv;
    CancellationTokenSource link;
    volatile ClientWebSocket live;   // the signed-in connection
    static readonly SemaphoreSlim sending = new SemaphoreSlim(1, 1);
    static int lastId;

    public App()
    {
        ui.CreateControl();
        IntPtr force = ui.Handle;
        LoadConfig();
        mpv = FindMpv();
        if (mpv == null) throw new Exception("The video player (mpv) wasn't found. Run Setup.cmd again.");

        List<MenuItem> items = new List<MenuItem>();
        foreach (Camera c in cameras)
        {
            Camera cam = c;
            items.Add(new MenuItem("Test: " + cam.Name, delegate { Show(cam, "test"); }));
        }
        items.Add(new MenuItem("-"));
        items.Add(new MenuItem("Hide pop-up now", delegate { HidePopup("hidden from menu"); }));
        items.Add(LocationMenu());
        items.Add(new MenuItem("Reset size", delegate
        {
            foreach (Camera c in cameras) place.Remove("height " + c.Name);
            WritePlace();
            MoveNow();
        }));
        pauseItem = new MenuItem("Pause pop-ups", delegate { paused = !paused; pauseItem.Checked = paused; if (paused) HidePopup("paused"); });
        items.Add(pauseItem);
        MenuItem startup = new MenuItem("Start with Windows");
        startup.Click += delegate { SetStartup(!StartsWithWindows()); startup.Checked = StartsWithWindows(); };
        items.Add(startup);
        updateItem = new MenuItem("Automatic updates", delegate
        {
            updateItem.Checked = !updateItem.Checked;
            if (updateItem.Checked) File.Delete(NoUpdatePath); else File.WriteAllText(NoUpdatePath, "");
        });
        updateItem.Checked = !File.Exists(NoUpdatePath);
        if (codeUpdates) items.Add(updateItem);
        items.Add(new MenuItem("Change Home Assistant token...", delegate { if (AskToken()) { tokenProblem = false; connected = false; lostAt = DateTime.Now; Connect(); } }));
        items.Add(new MenuItem("-"));
        items.Add(new MenuItem("Exit", delegate { HidePopup("exit"); tray.Visible = false; ExitThread(); }));
        tray.ContextMenu = new ContextMenu(items.ToArray());
        tray.ContextMenu.Popup += delegate { startup.Checked = StartsWithWindows(); };
        ReadTheme();
        try { Microsoft.Win32.SystemEvents.UserPreferenceChanged += delegate { OnUi(ReadTheme); }; } catch { }   // Windows switched between dark and light
        tray.Visible = true;

        // a code file newer than this program means an update arrived while it was closed
        codeSeen = File.GetLastWriteTimeUtc(Exe);
        configSeen = File.GetLastWriteTimeUtc(ConfigPath);
        nextCheck = DateTime.Now.AddSeconds(5);
        timer.Interval = 100;
        timer.Tick += delegate { Tick(); };
        timer.Start();
        Program.Log("Started version 1.1.1. Tray icon: " + iconLook + ". Player: " + mpv);

        bool starts = StartsWithWindows();
        if (!starts && !SwitchedOffInWindows() && !File.Exists(NoStartupPath)) { SetStartup(true); starts = StartsWithWindows(); }   // missing: put it back, unless it was turned off here
        Program.Log("Start with Windows: " + (starts ? "on" : SwitchedOffInWindows() ? "off (switched off in Task Manager or Settings)" : "off"));

        if (ReadToken() == null && !AskToken())
        {
            tokenProblem = true;
            tray.ShowBalloonTip(8000, "Camera Popup", "No Home Assistant token yet. Right-click this icon to add one.", ToolTipIcon.Warning);
            return;
        }
        Connect();
        SelfTest();
    }

    // If a file named "selftest" holds a camera's name, show that camera once at start and save two pictures
    // of the pop-up (only the pop-up's own area) so an update can be checked.
    async void SelfTest()
    {
        string f = Path.Combine(Program.Dir, "selftest");
        if (!File.Exists(f)) return;
        try
        {
            string name = File.ReadAllText(f).Trim();
            File.Delete(f);
            Camera cam = cameras.Find(delegate(Camera c) { return c.Name == name; });
            if (cam == null) return;
            await Task.Delay(1000);
            Show(cam, "test");
            await Task.Delay(900);
            Capture("selftest-1.png");
            await Task.Delay(8000);
            forceX = true;
            for (int n = 0; n < 60 && popup != null && !popup.Door.Visible && popup.Revealed && cam.Action != null; n++) await Task.Delay(5);
            for (int n = 1; n <= 4; n++) { Capture("selftest-b" + n + ".png"); await Task.Delay(n == 1 ? 60 : 250); }
            Capture("selftest-2.png");
            if (popup != null)
            {
                Rectangle was = popup.Bounds;
                popup.Bounds = new Rectangle(was.X - was.Width * 3 / 5, was.Y - was.Height * 3 / 5, was.Width * 3 / 2, was.Height * 3 / 2);
                await Task.Delay(900);
                Capture("selftest-3.png");
                if (popup != null) popup.Bounds = was;
                await Task.Delay(300);
            }
            if (popup != null) Program.Log("Positions: video " + RealSpot(popup.Handle) + ", button " + RealSpot(popup.Door.Handle) + ", X " + RealSpot(popup.CloseX.Handle) +
                ", glass " + RealSpot(popup.Glass.Handle) + ", screen " + Screen.PrimaryScreen.Bounds + ", work area " + Screen.PrimaryScreen.WorkingArea);
        }
        catch (Exception ex) { Program.Log("Self-test: " + ex.Message); }
        forceX = false;
        HidePopup("self-test finished");
    }

    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, int[] ltrb);

    static string RealSpot(IntPtr h)
    {
        int[] b = new int[4];
        if (Program.IsWindows) GetWindowRect(h, b);
        return b[0] + "," + b[1] + " to " + b[2] + "," + b[3];
    }

    void Capture(string file)
    {
        if (popup == null) return;
        Rectangle b = popup.Bounds;
        using (Bitmap m = new Bitmap(b.Width, b.Height))
        {
            using (Graphics g = Graphics.FromImage(m)) g.CopyFromScreen(b.Location, Point.Empty, b.Size);
            m.Save(Path.Combine(Program.Dir, file), System.Drawing.Imaging.ImageFormat.Png);
        }
    }

    // --- starting with Windows ---
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    static string NoStartupPath { get { return Path.Combine(Program.Dir, "startup-off"); } }

    static bool StartsWithWindows()
    {
        try
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey))
            {
                string v = k == null ? null : k.GetValue("CameraPopup") as string;
                if (v == null || !string.Equals(v.Trim().Trim('"'), Exe, StringComparison.OrdinalIgnoreCase)) return false;
            }
            // Task Manager and Settings keep their own on/off mark here; an odd first byte means switched off
            return !SwitchedOffInWindows();
        }
        catch { return false; }
    }

    static bool SwitchedOffInWindows()
    {
        try
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ApprovedKey))
            {
                byte[] mark = k == null ? null : k.GetValue("CameraPopup") as byte[];
                return mark != null && mark.Length > 0 && (mark[0] & 1) == 1;
            }
        }
        catch { return false; }
    }

    static void SetStartup(bool on)
    {
        try
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue("CameraPopup", "\"" + Exe + "\"");
                else k.DeleteValue("CameraPopup", false);
            }
            if (on)
                using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ApprovedKey, true))
                    if (k != null) k.DeleteValue("CameraPopup", false);
            if (on) File.Delete(NoStartupPath); else File.WriteAllText(NoStartupPath, "");
            Program.Log("Start with Windows turned " + (on ? "on" : "off"));
        }
        catch (Exception ex) { Program.Log("Couldn't change Start with Windows: " + ex.Message); }
    }

    // --- tray icon: a screen with a small window in its corner ---
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);
    IntPtr iconHandle;
    string iconLook;
    bool lightTaskbar, connected, tokenProblem;
    DateTime lostAt = DateTime.Now;
    const int QuietSeconds = 15;   // a short drop, such as a Home Assistant restart, doesn't turn the dot red right away

    void ReadTheme()
    {
        bool light = false;
        try
        {
            object v = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0);
            light = v is int && (int)v == 1;
        }
        catch { }
        lightTaskbar = light;
        SetTrayIcon();
    }

    // Red dot: no working link to Home Assistant, so no alerts. Yellow dot: pop-ups are paused.
    void SetTrayIcon()
    {
        bool red = tokenProblem || (!connected && (DateTime.Now - lostAt).TotalSeconds > QuietSeconds);
        Color dot = red ? Color.FromArgb(240, 58, 48) : paused ? Color.FromArgb(255, 200, 0) : Color.Empty;
        int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        string look = size + (lightTaskbar ? " light" : " dark") + (red ? ", red dot" : paused ? ", yellow dot" : "");
        if (look == iconLook) return;
        if (iconLook != null) Program.Log("Tray icon: " + look);
        iconLook = look;
        tray.Text = tokenProblem ? "Camera Popup: needs a Home Assistant token" : red ? "Camera Popup: can't reach Home Assistant" : paused ? "Camera Popup: paused" : "Camera Popup";
        using (Bitmap b = DrawIcon(size, lightTaskbar ? Color.FromArgb(27, 31, 36) : Color.White, dot))
        {
            IntPtr old = iconHandle;
            iconHandle = b.GetHicon();
            tray.Icon = Icon.FromHandle(iconHandle);
            if (old != IntPtr.Zero && Program.IsWindows) DestroyIcon(old);
        }
    }

    static Bitmap DrawIcon(int size, Color line, Color dot)
    {
        Bitmap b = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        double u = size / 16.0;
        int w = Math.Max(1, (int)(1.5 * u)), top = (int)Math.Round(2 * u), gap = Math.Max(1, (int)Math.Round(u));
        Rectangle outer = new Rectangle(0, top, size, size - 2 * top), inner = Rectangle.Inflate(outer, -w, -w);
        int sw = (int)Math.Round(7 * u), sh = (int)Math.Round(5 * u);
        Rectangle small = new Rectangle(inner.Right - gap - sw, inner.Bottom - gap - sh, sw, sh);
        Color blue = Color.FromArgb(47, 143, 255);
        int across = (int)Math.Round(7 * u);   // the dot, in the top left corner, clear of the blue window, with an empty ring around it
        Rectangle spot = new Rectangle(0, 0, across, across), ring = Rectangle.Inflate(spot, gap, gap);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                double frame = Cover(outer, 2.8 * u, x, y) - Cover(inner, 2.8 * u - w, x, y), fill = Cover(small, 0.8 * u, x, y);
                if (!dot.IsEmpty)
                {
                    double on = Cover(spot, across / 2.0, x, y), keep = 1 - Cover(ring, ring.Width / 2.0, x, y);
                    if (on > 0) { b.SetPixel(x, y, Color.FromArgb((int)(255 * on), dot)); continue; }
                    frame *= keep;
                    fill *= keep;
                }
                if (fill > 0) b.SetPixel(x, y, Color.FromArgb((int)(255 * fill), blue));
                else if (frame > 0) b.SetPixel(x, y, Color.FromArgb((int)(255 * frame), line));
            }
        return b;
    }

    // How much of one pixel lies inside a rounded rectangle, 0 to 1
    static double Cover(Rectangle r, double radius, int px, int py)
    {
        int n = 0;
        radius = Math.Max(0, radius);
        for (int i = 0; i < 64; i++)
        {
            double x = px + (i % 8 + 0.5) / 8, y = py + (i / 8 + 0.5) / 8;
            if (x < r.Left || x > r.Right || y < r.Top || y > r.Bottom) continue;
            double dx = Math.Max(0, Math.Max(r.Left + radius - x, x - r.Right + radius)), dy = Math.Max(0, Math.Max(r.Top + radius - y, y - r.Bottom + radius));
            if (dx * dx + dy * dy <= radius * radius) n++;
        }
        return n / 64.0;
    }

    // --- settings ---
    void LoadConfig() { ReadConfig(cameras, out haUrl, out seconds); }

    static void ReadConfig(List<Camera> cameras, out string haUrl, out int seconds)
    {
        JavaScriptSerializer js = new JavaScriptSerializer();
        Dictionary<string, object> d = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(ConfigPath));
        haUrl = (string)d["homeAssistant"];
        seconds = Convert.ToInt32(d["seconds"]);
        codeUpdates = d.ContainsKey("autoUpdate") && (bool)d["autoUpdate"];
        foreach (object o in (ArrayList)d["cameras"])
        {
            Dictionary<string, object> c = (Dictionary<string, object>)o;
            Camera cam = new Camera();
            cam.Name = (string)c["name"];
            cam.Url = (string)c["stream"];
            cam.Triggers = (string[])((ArrayList)c["triggers"]).ToArray(typeof(string));
            if (c.ContainsKey("lensK1")) cam.LensK1 = Convert.ToDouble(c["lensK1"]);
            if (c.ContainsKey("lensK2")) cam.LensK2 = Convert.ToDouble(c["lensK2"]);
            cam.UntilMotionStops = c.ContainsKey("untilMotionStops") && (bool)c["untilMotionStops"];
            if (c.ContainsKey("action"))
            {
                Dictionary<string, object> a = (Dictionary<string, object>)c["action"];
                DoorAction d1 = new DoorAction();
                d1.Label = (string)a["label"]; d1.Busy = (string)a["busy"]; d1.Done = (string)a["done"];
                d1.Entity = (string)a["entity"]; d1.Service = (string)a["service"];
                d1.ReadyState = (string)a["readyState"]; d1.DoneState = (string)a["doneState"];
                if (d1.Service.Split('.').Length != 2) throw new Exception("\"service\" must look like cover.open_cover");
                cam.Action = d1;
            }
            cam.Aspect = Convert.ToDouble(c["aspect"]);
            cam.Height = Convert.ToDouble(c["height"]);
            cam.Priority = Convert.ToInt32(c["priority"]);
            cam.StartupSeconds = Convert.ToInt32(c["startupSeconds"]);
            cameras.Add(cam);
        }
    }

    static string FindMpv()
    {
        string over = Environment.GetEnvironmentVariable("CAMERAPOPUP_MPV");
        if (!string.IsNullOrEmpty(over)) return over;
        List<string> roots = new List<string>();
        string pk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WinGet\Packages");
        if (Directory.Exists(pk)) roots.AddRange(Directory.GetDirectories(pk, "mpv-player.mpv-CI.MSVC*"));
        string pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"WinGet\Packages");
        if (Directory.Exists(pf)) roots.AddRange(Directory.GetDirectories(pf, "mpv-player.mpv-CI.MSVC*"));
        foreach (string r in roots)
        {
            string[] f = Directory.GetFiles(r, "mpv.exe", SearchOption.AllDirectories);
            if (f.Length > 0) return f[0];
        }
        return null;
    }

    // --- token, encrypted for this Windows user ---
    static string TokenPath { get { return Path.Combine(Program.Dir, "token.dat"); } }

    static string ReadToken()
    {
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(TokenPath), null, DataProtectionScope.CurrentUser)); }
        catch { return null; }
    }

    static bool AskToken()
    {
        using (Form f = new Form())
        {
            f.Text = "Camera Popup";
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.StartPosition = FormStartPosition.CenterScreen;
            f.AutoScaleMode = AutoScaleMode.Font;
            f.Font = new Font("Segoe UI", 9f);
            f.MinimizeBox = f.MaximizeBox = false;
            f.ClientSize = new Size(440, 130);
            Label l = new Label();
            l.Text = "Paste your Home Assistant long-lived access token.\r\nIt is encrypted and stays on this PC.";
            l.SetBounds(12, 10, 416, 40);
            TextBox t = new TextBox();
            t.UseSystemPasswordChar = true;
            t.SetBounds(12, 54, 416, 24);
            Button ok = new Button();
            ok.Text = "Save";
            ok.DialogResult = DialogResult.OK;
            ok.SetBounds(338, 90, 90, 28);
            f.Controls.AddRange(new Control[] { l, t, ok });
            f.AcceptButton = ok;
            f.TopMost = true;
            if (f.ShowDialog() != DialogResult.OK || t.Text.Trim().Length == 0) return false;
            File.WriteAllBytes(TokenPath, ProtectedData.Protect(Encoding.UTF8.GetBytes(t.Text.Trim()), null, DataProtectionScope.CurrentUser));
            return true;
        }
    }

    // --- pop-up ---
    void Show(Camera c, string why)
    {
        if (paused && why != "test") return;
        if (current != null && current != c && c.Priority < current.Priority)
        {
            Program.Log(c.Name + " skipped, " + current.Name + " is showing");
            return;
        }
        Program.Log(c.Name + ": " + why);
        testing = why == "test";
        motionSince = DateTime.Now;
        if (current == c)   // already showing: keep it up for longer
        {
            if (popup.Revealed) hideAt = DateTime.Now.AddSeconds(HoldSeconds(c));
            return;
        }
        hideAt = DateTime.Now.AddSeconds(30 + c.StartupSeconds);   // longest wait for the video to start

        if (popup != null && popup.Revealed)
        {
            CloseOld();
            oldPopup = popup;
            oldPlayer = player;
            player = null;
        }
        else if (popup != null) { StopPlayer(); popup.Close(); popup.Dispose(); }
        current = c;
        starts = 0;
        popup = new PopupForm();
        PopupForm mine = popup;
        popup.CloseX.Click += delegate
        {
            OnUi(delegate { if (mine == popup) HidePopup("closed with the X"); else if (mine == oldPopup) CloseOld(); });
        };
        Camera forCamera = c;
        popup.Changed += delegate { SaveSpot(forCamera, mine.Bounds); };
        if (c.Action != null) popup.DoorTexts = new string[] { c.Action.Label, c.Action.Busy, c.Action.Done, "That didn't work", "Not connected", "Device not found" };
        popup.Door.Pressed += delegate { if (mine == popup) PressDoor(); };
        doorStep = 0;
        popup.Place(SpotFor(c));
        popup.Show();
        popup.Place(SpotFor(c));
        StartPlayer();
    }

    void StartPlayer()
    {
        starts++;
        startedAt = DateTime.Now;
        StringBuilder a = new StringBuilder();
        a.Append("--no-config --load-scripts=no --no-audio --osc=no --osd-level=0 --input-default-bindings=no ");
        a.Append("--input-vo-keyboard=no --no-terminal --cache=no --rtsp-transport=tcp ");
        a.Append("--player-operation-mode=cplayer --force-window=no ");   // no black window before there is video
        if ((current.LensK1 != 0 || current.LensK2 != 0) && starts < 3)   // a third try goes without the correction
            a.Append(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "--hwdec=no \"--vf=lavfi=[lenscorrection=k1={0}:k2={1}:i=bilinear]\" ", current.LensK1, current.LensK2));
        else a.Append("--hwdec=auto-safe ");
        if (starts == 1) a.Append("--profile=low-latency ");   // a retry uses the player's normal, more tolerant settings
        if (Program.IsWindows) a.Append("--media-controls=no ");
        a.Append("\"--log-file=" + Path.Combine(Program.Dir, "player-" + current.Name.Replace(" ", "") + ".log") + "\" ");
        a.Append("--wid=" + popup.Video.Handle.ToInt64() + " \"" + current.Url + "\"");
        ProcessStartInfo si = new ProcessStartInfo(mpv, a.ToString());
        si.UseShellExecute = false;
        si.CreateNoWindow = true;
        player = Process.Start(si);
    }

    int HoldSeconds(Camera c) { return c.UntilMotionStops && !testing ? AfterMotion : seconds; }

    bool StillMoving()
    {
        if (!current.UntilMotionStops || testing || (DateTime.Now - motionSince).TotalSeconds > LongestSeconds) return false;
        foreach (string t in current.Triggers)
        {
            string v;
            if (sensors.TryGetValue(t, out v) && v == "on") return true;
        }
        return false;
    }

    // --- where the pop-up goes: one place shared by all cameras, the last one it was left in. Each camera keeps its own size. ---
    // Cameras have different shapes, so near an edge the gap to that edge is kept, and around the middle the center point is.
    static string PlacePath { get { return Path.Combine(Program.Dir, "position.json"); } }
    Dictionary<string, object> place;

    void LoadPlace()
    {
        try { place = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(PlacePath)); }
        catch { }
        if (place == null) place = new Dictionary<string, object>();
    }

    int Saved(string key, int otherwise)
    {
        object o;
        try { return place.TryGetValue(key, out o) ? Convert.ToInt32(o) : otherwise; } catch { return otherwise; }
    }

    Rectangle SpotFor(Camera c)
    {
        if (place == null) LoadPlace();
        Screen on = Screen.PrimaryScreen;
        object name;
        if (place.TryGetValue("screen", out name))
            foreach (Screen x in Screen.AllScreens) if (x.DeviceName == name as string) on = x;   // unplugged: use the main one
        Rectangle wa = on.WorkingArea;
        double h = Saved("height " + c.Name, Math.Max(200, (int)(Screen.PrimaryScreen.Bounds.Height * c.Height)));
        h = Math.Min(h, Math.Min(wa.Height, wa.Width / c.Aspect));
        int hh = (int)Math.Round(h), ww = (int)Math.Round(h * c.Aspect), dx = Saved("fromSide", 16), dy = Saved("fromEnd", 16);
        Rectangle b = new Rectangle(Along(Saved("side", 1), wa.X, wa.Right, ww, dx), Along(Saved("end", 1), wa.Y, wa.Bottom, hh, dy), ww, hh);
        return PopupForm.Inside(b, wa);
    }

    // third: -1 = left or top, 0 = middle, 1 = right or bottom
    static int Along(int third, int from, int to, int size, int gap)
    {
        return third < 0 ? from + gap : third > 0 ? to - size - gap : (from + to) / 2 + gap - size / 2;
    }

    static int Third(int center, int from, int to)
    {
        double f = (double)(center - from) / (to - from);
        return f < 1 / 3.0 ? -1 : f > 2 / 3.0 ? 1 : 0;
    }

    static int Gap(int third, int from, int to, int start, int size)
    {
        return third < 0 ? start - from : third > 0 ? to - start - size : start + size / 2 - (from + to) / 2;
    }

    // The nine ready-made places in the tray menu
    MenuItem LocationMenu()
    {
        LoadPlace();
        string[] names = { "Top left", "Top center", "Top right", "Center left", "Center", "Center right", "Bottom left", "Bottom center", "Bottom right" };
        MenuItem menu = new MenuItem("Location");
        for (int n = 0; n < 9; n++)
        {
            int side = n % 3 - 1, end = n / 3 - 1;
            if (n == 3 || n == 6) menu.MenuItems.Add("-");
            MenuItem spot = new MenuItem(names[n], delegate
            {
                place["side"] = side;
                place["end"] = end;
                place["fromSide"] = side == 0 ? 0 : 16;
                place["fromEnd"] = end == 0 ? 0 : 16;
                WritePlace();
                MoveNow();
            });
            spot.RadioCheck = true;
            spot.Tag = new int[] { side, end };
            menu.MenuItems.Add(spot);
        }
        menu.Popup += delegate   // a dot beside the one in use; none if it was dragged somewhere else
        {
            foreach (MenuItem x in menu.MenuItems)
            {
                int[] t = x.Tag as int[];
                if (t != null) x.Checked = Saved("side", 1) == t[0] && Saved("end", 1) == t[1]
                    && Saved("fromSide", 16) == (t[0] == 0 ? 0 : 16) && Saved("fromEnd", 16) == (t[1] == 0 ? 0 : 16);
            }
        };
        return menu;
    }

    void MoveNow()
    {
        if (popup != null) popup.Place(SpotFor(current));
        if (popup != null && popup.Revealed) Program.Log(current.Name + ": placed at " + popup.Left + "," + popup.Top + " size " + popup.Width + "x" + popup.Height);
    }

    void WritePlace()
    {
        try { File.WriteAllText(PlacePath, new JavaScriptSerializer().Serialize(place)); } catch (Exception ex) { Program.Log("Couldn't save the position: " + ex.Message); }
    }

    void SaveSpot(Camera c, Rectangle b)
    {
        if (place == null) LoadPlace();
        Screen on = Screen.FromRectangle(b);
        Rectangle wa = on.WorkingArea;
        int side = Third(b.X + b.Width / 2, wa.X, wa.Right), end = Third(b.Y + b.Height / 2, wa.Y, wa.Bottom);
        place["screen"] = on.DeviceName;
        place["side"] = side;
        place["end"] = end;
        place["fromSide"] = Gap(side, wa.X, wa.Right, b.X, b.Width);
        place["fromEnd"] = Gap(end, wa.Y, wa.Bottom, b.Y, b.Height);
        place["height " + c.Name] = b.Height;
        WritePlace();
        Program.Log(c.Name + ": moved to " + b.X + "," + b.Y + " size " + b.Width + "x" + b.Height);
    }

    // --- the door button: one click does it ---
    int doorStep;   // 0 ready, 2 sent, 3 failed
    int doorCommand;
    DateTime doorAt, doorShown;

    string StateOf(string entity) { string v; return sensors.TryGetValue(entity, out v) ? v : null; }

    void PressDoor()
    {
        DoorAction a = current == null ? null : current.Action;
        if (a == null || StateOf(a.Entity) != a.ReadyState) return;
        if (doorStep != 0) return;
        if ((DateTime.Now - doorShown).TotalSeconds < 0.5) return;   // a click already on its way when the button appeared
        doorStep = 2;
        doorAt = DateTime.Now;
        doorCommand = 0;
        Program.Log(current.Name + ": \"" + a.Label + "\" pressed, asking Home Assistant for " + a.Service);
        string[] sv = a.Service.Split('.');
        JavaScriptSerializer js = new JavaScriptSerializer();
        SendDoor("\"type\":\"call_service\",\"domain\":" + js.Serialize(sv[0]) + ",\"service\":" + js.Serialize(sv[1]) +
            ",\"target\":{\"entity_id\":" + js.Serialize(a.Entity) + "}");
    }

    async void SendDoor(string body)
    {
        ClientWebSocket ws = live;
        try
        {
            if (ws == null) throw new Exception("not connected");
            using (CancellationTokenSource t = new CancellationTokenSource(5000)) doorCommand = await Command(ws, body, t.Token);
        }
        catch (Exception ex) { DoorFailed(ex.GetBaseException().Message); }
    }

    void DoorFailed(string why)
    {
        if (doorStep != 2) return;
        Program.Log("The door button didn't work: " + why);
        doorStep = 3;
        doorAt = DateTime.Now;
    }

    void UpdateDoor()
    {
        DoorAction a = current.Action;
        if (a == null) return;
        string state = StateOf(a.Entity);
        double since = (DateTime.Now - doorAt).TotalSeconds;
        if (doorStep == 2 && state == a.DoneState) { Program.Log(a.Entity + " is now " + state); doorStep = 0; }
        if (doorStep == 2 && since > 30) DoorFailed("no change after 30 seconds");
        if (doorStep == 3 && since > 5) doorStep = 0;
        if (doorStep == 2)   // don't close in the middle of it
        {
            DateTime keep = DateTime.Now.AddSeconds(5);
            if (hideAt < keep) hideAt = keep;
        }

        Color dark = Color.FromArgb(32, 32, 32);
        Rectangle v = popup.Bounds;
        if (doorStep == 2) popup.Door.Set(a.Busy, dark, false);
        else if (doorStep == 3) popup.Door.Set("That didn't work", Color.FromArgb(120, 30, 30), false);
        else if (state == a.ReadyState) popup.Door.Set(a.Label, Color.FromArgb(0, 95, 184), true);
        else if (state == a.DoneState) popup.Door.Set(a.Done, Color.FromArgb(22, 110, 60), false);
        else popup.Door.Set(state == null ? (connected ? "Device not found" : "Not connected") : char.ToUpper(state[0]) + state.Substring(1), dark, false);

        bool want = forceX || doorStep != 0 || v.Contains(Cursor.Position);
        Rectangle spot = popup.Door.Spot(popup.DoorTexts, v);
        if (want && !popup.Door.Visible) { doorShown = DateTime.Now; popup.Door.Appear(spot); }
        else if (want && popup.Door.Bounds != spot) popup.Door.Bounds = spot;
        else if (!want && popup.Door.Visible) popup.Door.Hide();
    }

    static void Stop(Process p)
    {
        if (p == null) return;
        try { if (!p.HasExited) { p.Kill(); p.WaitForExit(2000); } } catch { }
        p.Dispose();
    }

    void StopPlayer()
    {
        Stop(player);
        player = null;
    }

    void CloseOld()
    {
        Stop(oldPlayer);
        oldPlayer = null;
        if (oldPopup != null) { oldPopup.Close(); oldPopup.Dispose(); }
        oldPopup = null;
    }

    void HidePopup(string why)
    {
        if (current == null) return;
        Program.Log(current.Name + ": " + (why.StartsWith("closed") ? why : "closed, " + why));
        StopPlayer();
        CloseOld();
        current = null;
        popup.Close();
        popup.Dispose();
        popup = null;
    }

    void Tick()
    {
        SetTrayIcon();
        if (current == null) { CheckForUpdate(); return; }   // never updates while a camera is showing
        if (popup.Revealed && StillMoving()) hideAt = DateTime.Now.AddSeconds(AfterMotion);
        if (DateTime.Now >= hideAt) { HidePopup(current.UntilMotionStops && !testing ? "motion ended" : "time is up"); return; }
        bool busy = (oldPopup != null && oldPopup.Dragging) || popup.Dragging;
        if (busy && hideAt < DateTime.Now.AddSeconds(5)) hideAt = DateTime.Now.AddSeconds(5);   // never closes while you are moving it
        if (popup.ReadyToReveal && !busy)
        {
            popup.Revealed = true;
            popup.Place(SpotFor(current));
            popup.ShowGlass();
            Program.Log(current.Name + ": showing at " + popup.Left + "," + popup.Top + " size " + popup.Width + "x" + popup.Height);
            CloseOld();
            hideAt = DateTime.Now.AddSeconds(HoldSeconds(current));   // the full time, counted from when it can be seen
        }
        if (popup.Revealed) { UpdateDoor(); popup.UpdateCloseButton(forceX); }
        if (oldPopup != null)
        {
            if (oldPopup.Door.Visible) oldPopup.Door.Hide();
            oldPopup.UpdateCloseButton(false);
        }
        if (popup.CheckLive()) Program.Log(current.Name + ": live after " + (DateTime.Now - startedAt).TotalSeconds.ToString("0.0") + " s");
        if (player != null && player.HasExited)
        {
            Program.Log(current.Name + ": stream ended after " + (int)(DateTime.Now - startedAt).TotalSeconds + " s, exit code " + player.ExitCode);
            StopPlayer();
            nextStart = DateTime.Now.AddSeconds(1);
        }
        if (player == null && DateTime.Now >= nextStart)
        {
            if (starts < 5) StartPlayer();
            else HidePopup("the stream would not play");
        }
    }

    // --- updates: a changed cameras.json is applied automatically, and so is CameraPopup.cs if "autoUpdate" is true ---
    static string Exe { get { return Path.Combine(Program.Dir, "CameraPopup.exe"); } }
    static string Code { get { return Path.Combine(Program.Dir, "CameraPopup.cs"); } }
    static string ConfigPath { get { return Path.Combine(Program.Dir, "cameras.json"); } }
    static string NoUpdatePath { get { return Path.Combine(Program.Dir, "updates-off"); } }

    void CheckForUpdate()
    {
        if (DateTime.Now < nextCheck) return;
        nextCheck = DateTime.Now.AddSeconds(5);
        if (!File.Exists(Code) || !File.Exists(ConfigPath)) return;
        DateTime code = File.GetLastWriteTimeUtc(Code), config = File.GetLastWriteTimeUtc(ConfigPath);
        bool newCode = codeUpdates && updateItem.Checked && code > codeSeen, newConfig = config != configSeen;
        if (!newCode && !newConfig) return;
        DateTime newest = code > config ? code : config;
        if ((DateTime.UtcNow - newest).TotalSeconds < 4) return;   // let the files finish saving
        if (newCode) codeSeen = code;       // a version that fails is tried once, not over and over
        configSeen = config;
        try
        {
            string u; int n;
            ReadConfig(new List<Camera>(), out u, out n);   // throws if the settings file is damaged
            if (newCode) Build();
        }
        catch (Exception ex)
        {
            Program.Log("Update failed, keeping the current version: " + ex.Message);
            tray.ShowBalloonTip(8000, "Camera Popup", "An update didn't work, so the current version is still running.", ToolTipIcon.Warning);
            return;
        }
        Program.Log(newCode ? "Updated to a new version, restarting" : "Settings changed, restarting");
        if (link != null) link.Cancel();
        tray.Visible = false;
        Process.Start(Exe, "--restart");
        ExitThread();
    }

    static void Build()
    {
        string fresh = Path.Combine(Program.Dir, "CameraPopup.new.exe"), old = Path.Combine(Program.Dir, "CameraPopup.old.exe");
        File.Delete(fresh);
        string csc = Program.IsWindows ? Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "csc.exe") : "mcs";
        ProcessStartInfo si = new ProcessStartInfo(csc, "-nologo -target:winexe -platform:anycpu \"-out:" + fresh +
            "\" -r:System.Windows.Forms.dll,System.Drawing.dll,System.Web.Extensions.dll,System.Security.dll \"" + Code + "\"");
        si.UseShellExecute = false;
        si.CreateNoWindow = true;
        si.RedirectStandardOutput = true;
        using (Process p = Process.Start(si))
        {
            string text = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            File.WriteAllText(Path.Combine(Program.Dir, "build.log"), text);
            if (p.ExitCode != 0 || !File.Exists(fresh)) throw new Exception("the new version did not build, see build.log");
        }
        File.Delete(old);
        File.Move(Exe, old);   // Windows allows renaming a running program; kept as the previous version
        File.Move(fresh, Exe);
    }

    // --- Home Assistant connection ---
    void Connect()
    {
        if (link != null) link.Cancel();
        link = new CancellationTokenSource();
        CancellationToken ct = link.Token;
        string token = ReadToken();
        Task.Run(delegate { return Listen(token, ct); });
    }

    void OnUi(Action a) { try { ui.BeginInvoke(a); } catch { } }

    async Task Listen(string token, CancellationToken ct)
    {
        int wait = 2;
        while (!ct.IsCancellationRequested)
        {
            string problem = "connection closed";
            bool rejected = false;
            try
            {
                using (ClientWebSocket ws = new ClientWebSocket())
                using (CancellationTokenSource dead = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    dead.CancelAfter(20000);
                    await ws.ConnectAsync(new Uri(haUrl), dead.Token);
                    Dictionary<string, string> last = new Dictionary<string, string>();
                    JavaScriptSerializer js = new JavaScriptSerializer();
                    js.MaxJsonLength = int.MaxValue;
                    Task<string> read = Receive(ws, dead.Token);
                    while (true)
                    {
                        Task done = await Task.WhenAny(read, Task.Delay(20000, dead.Token));
                        dead.Token.ThrowIfCancellationRequested();
                        if (done != read)
                        {
                            // quiet: ask Home Assistant if it's still there; no answer within the limit drops the link
                            await Command(ws, "\"type\":\"ping\"", dead.Token);
                            continue;
                        }
                        string msg = await read;
                        if (msg == null) break;
                        dead.CancelAfter(60000);
                        Dictionary<string, object> m = js.Deserialize<Dictionary<string, object>>(msg);
                        string type = m.ContainsKey("type") ? m["type"] as string : null;
                        if (type == "auth_required")
                            await Send(ws, "{\"type\":\"auth\",\"access_token\":" + js.Serialize(token) + "}", dead.Token);
                        else if (type == "auth_invalid") { rejected = true; break; }
                        else if (type == "auth_ok")
                        {
                            List<string> ids = new List<string>();
                            foreach (Camera c in cameras)
                            {
                                ids.AddRange(c.Triggers);
                                if (c.Action != null) ids.Add(c.Action.Entity);
                            }
                            lastId = 0;
                            await Command(ws, "\"type\":\"subscribe_entities\",\"entity_ids\":" + js.Serialize(ids), dead.Token);
                            live = ws;
                            Program.Log("Connected to Home Assistant");
                            OnUi(delegate { connected = true; tokenProblem = false; });
                            wait = 2;
                        }
                        else if (type == "result" && m.ContainsKey("success") && !(bool)m["success"])
                        {
                            Program.Log("Home Assistant refused a request: " + msg);
                            int refused = Convert.ToInt32(m["id"]);
                            OnUi(delegate { if (refused == doorCommand || doorCommand == 0) DoorFailed("refused by Home Assistant"); });
                        }
                        else if (type == "event") HandleEvent((Dictionary<string, object>)m["event"], last);
                        read = Receive(ws, dead.Token);
                    }
                }
            }
            catch (Exception ex) { problem = ex.GetBaseException().Message; }
            live = null;

            if (ct.IsCancellationRequested) return;
            if (rejected)
            {
                // Never retry a bad token: Home Assistant bans an address after repeated failed logins.
                Program.Log("Home Assistant rejected the token. Not retrying.");
                OnUi(delegate
                {
                    connected = false;
                    tokenProblem = true;
                    tray.ShowBalloonTip(10000, "Camera Popup", "Home Assistant rejected the token. Right-click this icon to enter a new one.", ToolTipIcon.Error);
                });
                return;
            }
            Program.Log("Disconnected (" + problem + "). Trying again in " + wait + " s");
            OnUi(delegate { if (connected) lostAt = DateTime.Now; connected = false; sensors.Clear(); });
            try { await Task.Delay(wait * 1000, ct); } catch { return; }
            wait = Math.Min(wait * 2, 60);
        }
    }

    void Remember(string entity, string state) { OnUi(delegate { sensors[entity] = state; }); }

    void HandleEvent(Dictionary<string, object> e, Dictionary<string, string> last)
    {
        object o;
        if (e.TryGetValue("a", out o))   // starting states: remember them, don't pop up
            foreach (KeyValuePair<string, object> kv in (Dictionary<string, object>)o)
            {
                last[kv.Key] = (string)((Dictionary<string, object>)kv.Value)["s"];
                Remember(kv.Key, last[kv.Key]);
            }
        if (!e.TryGetValue("c", out o)) return;
        foreach (KeyValuePair<string, object> kv in (Dictionary<string, object>)o)
        {
            object plus, s;
            if (!((Dictionary<string, object>)kv.Value).TryGetValue("+", out plus)) continue;
            if (!((Dictionary<string, object>)plus).TryGetValue("s", out s)) continue;
            string was;
            last.TryGetValue(kv.Key, out was);
            last[kv.Key] = (string)s;
            Remember(kv.Key, (string)s);
            if ((string)s != "on" || was != "off") continue;   // ignores sensors coming back from "unavailable"
            foreach (Camera c in cameras)
            {
                if (Array.IndexOf(c.Triggers, kv.Key) < 0) continue;
                Camera cam = c;
                string why = kv.Key;
                OnUi(delegate { Show(cam, why); });
            }
        }
    }

    // Home Assistant needs each command to have a higher number than the last, sent in order
    static async Task<int> Command(ClientWebSocket ws, string body, CancellationToken ct)
    {
        await sending.WaitAsync(ct);
        try
        {
            int id = ++lastId;
            await Send(ws, "{\"id\":" + id + "," + body + "}", ct);
            return id;
        }
        finally { sending.Release(); }
    }

    static Task Send(ClientWebSocket ws, string s, CancellationToken ct)
    {
        return ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(s)), WebSocketMessageType.Text, true, ct);
    }

    static async Task<string> Receive(ClientWebSocket ws, CancellationToken ct)
    {
        byte[] buf = new byte[16384];
        using (MemoryStream ms = new MemoryStream())
        {
            while (true)
            {
                WebSocketReceiveResult r = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct);
                if (r.MessageType == WebSocketMessageType.Close) return null;
                ms.Write(buf, 0, r.Count);
                if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }
}
