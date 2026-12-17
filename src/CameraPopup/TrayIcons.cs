using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace CameraPopup;

// The icon: a screen with a small blue window in its corner. Drawn in code, as in 1.1.
static class TrayIcons
{
    [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

    // The program's own icon (app.ico, made by tools\MakeIcon.ps1), with every size, for windows and the taskbar
    public static Icon WindowIcon()
    {
        using Stream s = typeof(TrayIcons).Assembly.GetManifestResourceStream("app.ico")!;
        return new Icon(s);
    }

    public static Icon AppIcon(int size = 32, bool lightTaskbar = false) =>
        Make(Draw(size, lightTaskbar ? Color.FromArgb(27, 31, 36) : Color.White, Color.Empty));

    public static Icon Make(int size, Color line, Color dot) => Make(Draw(size, line, dot));

    static Icon Make(Bitmap b)
    {
        using (b)
        {
            IntPtr h = b.GetHicon();
            Icon copy = (Icon)Icon.FromHandle(h).Clone();
            DestroyIcon(h);
            return copy;
        }
    }

    public static Bitmap Draw(int size, Color line, Color dot)
    {
        Bitmap b = new(size, size, PixelFormat.Format32bppArgb);
        double u = size / 16.0;
        int w = Math.Max(1, (int)(1.5 * u)), top = (int)Math.Round(2 * u), gap = Math.Max(1, (int)Math.Round(u));
        Rectangle outer = new(0, top, size, size - 2 * top), inner = Rectangle.Inflate(outer, -w, -w);
        int sw = (int)Math.Round(7 * u), sh = (int)Math.Round(5 * u);
        Rectangle small = new(inner.Right - gap - sw, inner.Bottom - gap - sh, sw, sh);
        Color blue = Color.FromArgb(47, 143, 255);
        int across = (int)Math.Round(7 * u);
        Rectangle spot = new(0, 0, across, across), ring = Rectangle.Inflate(spot, gap, gap);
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
}
