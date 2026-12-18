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

// A rounded "pill" button drawn with see-through edges (a layered window), so it sits softly over the video
sealed class ActionButton : OverlayForm
{
    const int WS_EX_LAYERED = 0x80000;
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] struct BLEND { public byte op, flags, alpha, format; }
    [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dst, ref POINT at, ref SIZE size, IntPtr src, ref POINT from, int key, ref BLEND blend, int flags);
    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr h, IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr o);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr o);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, byte[] info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    string text = "", icon = "";
    Color back = Color.Empty, fore = Color.White;
    bool hot, usable;
    Point? downAt;   // where a left press began on the button
    public event Action? Pressed;
    readonly Font iconFont;

    public ActionButton() : base(true, 1)
    {
        Font = new Font("Segoe UI Semibold", 10f);
        iconFont = new Font(FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets", 10f);
        MouseEnter += (_, _) => { hot = true; Draw(); };
        MouseLeave += (_, _) => { hot = false; Draw(); };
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

    protected override CreateParams CreateParams
    {
        get { CreateParams cp = base.CreateParams; cp.ExStyle |= WS_EX_LAYERED; return cp; }
    }

    // The little picture before the words: an open lock, a microphone, or nothing
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)] public string Symbol { get => icon; set { if (icon != value) { icon = value; Draw(); } } }
    public const string LockIcon = "\uE785", MicIcon = "\uE720", GarageIcon = "garage";   // the garage is drawn by hand: the icon font has none

    // Width for the longest of these wordings
    public int WidthFor(string[] wordings)
    {
        int w = 0;
        foreach (string t in wordings) w = Math.Max(w, TextRenderer.MeasureText(t, Font).Width);
        return w + (icon == "" ? 0 : iconFont.Height + 4) + RowHeight;
    }

    public int FitWidth => WidthFor(new[] { text });   // just wide enough for what it says now

    public int RowHeight => Font.Height + 14;

    // Colour may be see-through (alpha below 255): the video shows through it
    public void Set(string t, Color c, bool canPress, Color? textColor = null)
    {
        Color f = textColor ?? (canPress ? Color.White : Color.FromArgb(205, 205, 205));
        if (t == text && c == back && canPress == usable && f == fore) return;
        text = t; back = c; usable = canPress; fore = f;
        Cursor = canPress ? Cursors.Hand : Cursors.Default;
        Draw();
    }

    // Placed before and again after it's shown, because Windows can shift a new window
    public void Appear(Rectangle at)
    {
        Bounds = at;
        Show();
        Bounds = at;
        Draw();
    }

    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); Draw(); }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (Visible) Draw(); }
    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    // A little garage: a pointed roof over an opening with door panels across it
    static void DrawGarage(Graphics g, Color c, float x, float cy, float s)
    {
        using Pen p = new(c, Math.Max(1.2f, s / 11f)) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
        float top = cy - s / 2, bottom = cy + s / 2, l = x + s * 0.06f, r = x + s * 0.94f, eave = top + s * 0.32f;
        g.DrawLines(p, new[] { new PointF(l, bottom), new PointF(l, eave), new PointF(x + s / 2, top), new PointF(r, eave), new PointF(r, bottom) });
        float dl = l + s * 0.2f, dr = r - s * 0.2f;
        for (int i = 0; i < 3; i++) { float y = eave + s * 0.2f + i * s * 0.17f; g.DrawLine(p, dl, y, dr, y); }
    }

    static Color Lighter(Color c, int by) =>
        Color.FromArgb(Math.Min(255, c.A + by), Math.Min(255, c.R + by), Math.Min(255, c.G + by), Math.Min(255, c.B + by));

    void Draw()
    {
        if (!IsHandleCreated || Width < 4 || Height < 4) return;
        using Bitmap bmp = new(Width, Height, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.Transparent);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            float r = (Height - 1) / 2f;
            using GraphicsPath pill = new();
            pill.AddArc(0.5f, 0.5f, 2 * r, 2 * r, 90, 180);
            pill.AddArc(Width - 1.5f - 2 * r, 0.5f, 2 * r, 2 * r, 270, 180);
            pill.CloseFigure();
            Color fill = hot && usable ? Lighter(back, 30) : back;
            using (SolidBrush b = new(fill)) g.FillPath(b, pill);

            using StringFormat mid = new() { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap };
            SizeF words = g.MeasureString(text, Font, PointF.Empty, mid);
            float iw = icon == "" ? 0 : iconFont.Height + 4;
            float x = Math.Max(r * 0.6f, (Width - iw - words.Width) / 2f);
            using SolidBrush ink = new(fore);
            if (icon == GarageIcon) DrawGarage(g, fore, x, Height / 2f, iconFont.Height * 0.8f);
            else if (icon != "") g.DrawString(icon, iconFont, ink, new RectangleF(x, 1, iw, Height), mid);
            g.DrawString(text, Font, ink, new RectangleF(x + iw, 0, Width - x - iw - r * 0.6f, Height), mid);
        }
        // Windows wants each colour already mixed with its see-through amount; copying the bitmap straight across keeps that
        // (the usual GetHbitmap route loses it, which left light fringes on the rounded edges)
        byte[] info = new byte[40];
        BitConverter.GetBytes(40).CopyTo(info, 0); BitConverter.GetBytes(Width).CopyTo(info, 4); BitConverter.GetBytes(-Height).CopyTo(info, 8);
        BitConverter.GetBytes((short)1).CopyTo(info, 12); BitConverter.GetBytes((short)32).CopyTo(info, 14);
        IntPtr screen = GetDC(IntPtr.Zero), mem = CreateCompatibleDC(screen), hb = CreateDIBSection(screen, info, 0, out IntPtr bits, IntPtr.Zero, 0), old = SelectObject(mem, hb);
        var data = bmp.LockBits(new Rectangle(0, 0, Width, Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        byte[] px = new byte[Width * Height * 4];
        for (int row = 0; row < Height; row++) Marshal.Copy(data.Scan0 + row * data.Stride, px, row * Width * 4, Width * 4);
        bmp.UnlockBits(data);
        Marshal.Copy(px, 0, bits, px.Length);
        try
        {
            SIZE size = new() { cx = Width, cy = Height };
            POINT at = new() { x = Left, y = Top }, from = new();
            BLEND blend = new() { op = 0, flags = 0, alpha = 255, format = 1 };
            UpdateLayeredWindow(Handle, screen, ref at, ref size, mem, ref from, 0, ref blend, 2);
        }
        finally { SelectObject(mem, old); DeleteObject(hb); DeleteDC(mem); ReleaseDC(IntPtr.Zero, screen); }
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

    // Near the bottom of the video, centred: the door button and Talk side by side with a gap between, or one alone
    public (Rectangle door, Rectangle talk) ButtonSpots()
    {
        Rectangle v = Bounds;
        int h = Door.RowHeight, edge = Math.Max(14, v.Height / 22), gap = Math.Max(16, v.Width / 16);
        int wd = DoorTexts == null ? 0 : Door.FitWidth, wt = HasTalk ? TalkButton.FitWidth : 0;
        int room = v.Width - 2 * edge - (wd > 0 && wt > 0 ? gap : 0);
        if (wd + wt > room)
        {
            double k = (double)room / (wd + wt);
            wd = (int)(wd * k); wt = (int)(wt * k);
        }
        int y = v.Bottom - h - edge;
        if (wd > 0 && wt > 0)
        {
            int mid = v.X + v.Width / 2;   // each grows outward from the middle, so neither moves when the other's words change
            mid = Math.Clamp(mid, v.X + edge + wd + gap / 2, v.Right - edge - wt - gap / 2);   // a long wording pushes the pair over rather than off the video
            return (new Rectangle(mid - gap / 2 - wd, y, wd, h), new Rectangle(mid + gap / 2, y, wt, h));
        }
        return (new Rectangle(v.X + (v.Width - wd) / 2, y, wd, h), new Rectangle(v.X + (v.Width - wt) / 2, y, wt, h));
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
