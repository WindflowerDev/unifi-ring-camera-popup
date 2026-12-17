using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace CameraPopup;

// ---------- Windows that stay on top and never take focus (carried over from 1.1) ----------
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
        AutoScaleMode = AutoScaleMode.None;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            if (!clickable) cp.Style |= WS_DISABLED;   // a stray click can't pull focus out of a game
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int v = corners;
        try { DwmSetWindowAttribute(Handle, 33, ref v, 4); } catch { }   // 33 = window corner preference
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x21) { m.Result = new IntPtr(3); return; }   // WM_MOUSEACTIVATE: take the click, not the focus
        base.WndProc(ref m);
    }

    public void StayOnTop(OverlayForm? below)
    {
        // NOSIZE | NOMOVE | NOACTIVATE | NOOWNERZORDER, directly under "below" or at the very top
        if (Visible)
            SetWindowPos(Handle, below != null && below.Visible ? below.Handle : new IntPtr(-1), 0, 0, 0, 0, 0x1 | 0x2 | 0x10 | 0x200);
    }
}

// The X. It's a window of its own because the live video would draw over anything inside the pop-up.
sealed class CloseButton : OverlayForm
{
    bool hot;

    public CloseButton() : base(true, 3)
    {
        DoubleBuffered = true;
        BackColor = Color.FromArgb(32, 32, 32);
        MouseEnter += (_, _) => { hot = true; Invalidate(); };
        MouseLeave += (_, _) => { hot = false; Invalidate(); };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(hot ? Color.FromArgb(196, 43, 28) : BackColor);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float a = ClientSize.Width * 0.33f, b = ClientSize.Width - 1 - a;
        using Pen p = new(Color.White, Math.Max(1.5f, ClientSize.Width / 16f));
        e.Graphics.DrawLine(p, a, a, b, b);
        e.Graphics.DrawLine(p, a, b, b, a);
    }
}

sealed class ActionButton : OverlayForm
{
    string text = "";
    Color back = Color.Empty;
    bool hot, usable;
    Point? downAt;   // where a left press began on the button
    public event Action? Pressed;

    public ActionButton() : base(true, 2)
    {
        DoubleBuffered = true;
        Font = new Font("Segoe UI Semibold", 10f);
        MouseEnter += (_, _) => { hot = true; Invalidate(); };
        MouseLeave += (_, _) => { hot = false; Invalidate(); };
        // Acts only on a real click: pressed and released on the button without moving.
        // Grabbing it to drag the pop-up does nothing (acting on mouse-down opened a door during a drag).
        MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) downAt = e.Location; };
        MouseMove += (_, e) => { if (downAt is Point d && (Math.Abs(e.X - d.X) > 4 || Math.Abs(e.Y - d.Y) > 4)) downAt = null; };
        MouseUp += (_, e) =>
        {
            bool click = e.Button == MouseButtons.Left && downAt != null && ClientRectangle.Contains(e.Location);
            downAt = null;
            if (click && usable) Pressed?.Invoke();
        };
    }

    // One size for every wording, so the button never moves or stretches when its text changes
    public int WidthFor(string[] wordings)
    {
        int w = 0;
        foreach (string t in wordings) w = Math.Max(w, TextRenderer.MeasureText(t, Font).Width + 36);
        return w;
    }

    public int RowHeight => Font.Height + 18;

    Color fore = Color.White;

    public void Set(string t, Color c, bool canPress, Color? textColor = null)
    {
        Color f = textColor ?? (canPress ? Color.White : Color.FromArgb(205, 205, 205));
        if (t == text && c == back && canPress == usable && f == fore) return;
        text = t; back = c; usable = canPress; fore = f;
        BackColor = c;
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
        TextRenderer.DrawText(e.Graphics, text, Font, ClientRectangle, fore,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }
}

// A see-through sheet over the video that catches the mouse, because the video would otherwise take it
sealed class DragGlass : OverlayForm
{
    public DragGlass() : base(true, 2)
    {
        BackColor = Color.Black;
        Opacity = 0.01;
    }
}

sealed class VideoPanel : Panel
{
    public VideoPanel() { DoubleBuffered = true; }
}

sealed class PopupForm : OverlayForm
{
    public readonly VideoPanel Video = new();
    public readonly CloseButton CloseX = new();
    public readonly ActionButton Door = new();
    public readonly ActionButton TalkButton = new();
    public readonly DragGlass Glass = new();
    public bool Dragging;
    public event Action? Changed;      // moved or resized by the user
    public string[]? DoorTexts;        // null when this camera has no button
    public static readonly string[] TalkTexts = { "Talk", "Talking", "No microphone", "Talk didn't work" };
    public bool HasTalk;               // shown when the camera's live video can talk

    // The door button and Talk sit side by side, centred at the bottom of the video
    public (Rectangle door, Rectangle talk) ButtonSpots()
    {
        Rectangle v = Bounds;
        int h = Door.RowHeight, gap = 8;
        int wd = DoorTexts == null ? 0 : Door.WidthFor(DoorTexts), wt = HasTalk ? TalkButton.WidthFor(TalkTexts) : 0;
        int room = v.Width - 20 - (wd > 0 && wt > 0 ? gap : 0);
        if (wd + wt > room)
        {
            double k = (double)room / (wd + wt);
            wd = (int)(wd * k); wt = (int)(wt * k);
        }
        int total = wd + wt + (wd > 0 && wt > 0 ? gap : 0);
        int x = v.X + (v.Width - total) / 2, y = v.Bottom - h - 14;
        return (new Rectangle(x, y, wd, h), new Rectangle(x + wd + (wd > 0 ? gap : 0), y, wt, h));
    }
    const int Left1 = 1, Right1 = 2, Top1 = 4, Bottom1 = 8, SmallestHeight = 150;
    int zone;
    Point grabbed;
    Rectangle before;
    double aspect = 1;
    readonly System.Windows.Forms.Timer spin = new();
    readonly Stopwatch clock = Stopwatch.StartNew();
    bool live;
    DateTime liveAt;
    public bool Revealed;

    public PopupForm() : base(false, 2)
    {
        BackColor = Color.Black;
        Video.Dock = DockStyle.Fill;
        Video.BackColor = Color.Black;
        Video.Paint += (_, e) => PaintSpinner(e.Graphics);
        Controls.Add(Video);
        Glass.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            zone = ZoneAt(Cursor.Position);
            grabbed = Cursor.Position;
            before = Bounds;
            Dragging = true;
        };
        Glass.MouseMove += (_, _) =>
        {
            if (Dragging) Follow(Cursor.Position);
            else Glass.Cursor = CursorFor(ZoneAt(Cursor.Position));
        };
        Glass.MouseUp += (_, _) => EndDrag();
        Glass.MouseCaptureChanged += (_, _) => EndDrag();
        spin.Interval = 15;
        spin.Tick += (_, _) => Video.Invalidate(SpinnerArea());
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
        const double cycle = 2.0;
        double t = clock.Elapsed.TotalSeconds, n = Math.Floor(t / cycle), u = t / cycle - n;
        double head = Ease(Math.Min(1, u * 2)), tail = Ease(Math.Max(0, u * 2 - 1));
        float start = (float)((-90 + 200 * t + 260 * (n + tail)) % 360);
        float sweep = (float)(14 + 260 * (head - tail));
        Rectangle a = SpinnerArea();
        float w = Math.Max(3f, a.Width / 12f);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using Pen p = new(Color.White, w) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(p, a.X + 4 + w / 2, a.Y + 4 + w / 2, a.Width - 8 - w, a.Height - 8 - w, start, sweep);
    }

    static double Ease(double x) => x * x * (3 - 2 * x);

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
        if (CloseX == null || Door == null || TalkButton == null || Glass == null) return;   // still being built
        int s = Math.Max(26, Screen.PrimaryScreen!.Bounds.Height / 45);
        CloseX.Bounds = new Rectangle(Right - s - 10, Top + 10, s, s);
        if (Glass.Visible) Glass.Bounds = Bounds;
        var (door, talk) = ButtonSpots();
        if (DoorTexts != null && Door.Visible) Door.Bounds = door;
        if (HasTalk && TalkButton.Visible) TalkButton.Bounds = talk;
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
        Changed?.Invoke();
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
        // front to back: the X, the buttons, then the video under whichever of them is lowest
        Door.StayOnTop(null);
        TalkButton.StayOnTop(null);
        CloseX.StayOnTop(null);
        Glass.StayOnTop(Door.Visible ? Door : TalkButton.Visible ? TalkButton : CloseX);
        StayOnTop(Glass);
    }

    // The video source says when the first picture is on screen
    public bool SetLive(bool now)
    {
        if (now == live) return false;
        live = now;
        liveAt = DateTime.Now;
        spin.Enabled = !live;
        if (!live) Video.Invalidate();
        return live;
    }

    // True a moment after video begins, so the first frame is already drawn
    public bool ReadyToReveal => !Revealed && live && (DateTime.Now - liveAt).TotalMilliseconds > 250;

    protected override void Dispose(bool disposing)
    {
        if (disposing) { spin.Dispose(); CloseX.Dispose(); Door.Dispose(); TalkButton.Dispose(); Glass.Dispose(); }
        base.Dispose(disposing);
    }
}
