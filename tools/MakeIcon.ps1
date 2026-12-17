# Makes src\CameraPopup\app.ico: the same drawing as TrayIcons.cs (a screen with a small blue window),
# on a dark screen so it shows on light and dark backgrounds. Run once when the drawing changes.
param([string]$Out = "$PSScriptRoot\..\src\CameraPopup\app.ico")
Add-Type -ReferencedAssemblies System.Drawing -TypeDefinition @'
using System; using System.Drawing; using System.Drawing.Imaging; using System.IO;
public static class IconMaker {
  static double Cover(Rectangle r, double radius, int px, int py) {
    int n = 0; radius = Math.Max(0, radius);
    for (int i = 0; i < 64; i++) {
      double x = px + (i % 8 + 0.5) / 8, y = py + (i / 8 + 0.5) / 8;
      if (x < r.Left || x > r.Right || y < r.Top || y > r.Bottom) continue;
      double dx = Math.Max(0, Math.Max(r.Left + radius - x, x - r.Right + radius)), dy = Math.Max(0, Math.Max(r.Top + radius - y, y - r.Bottom + radius));
      if (dx * dx + dy * dy <= radius * radius) n++;
    }
    return n / 64.0;
  }
  static Color Mix(Color a, Color b, double t) { return Color.FromArgb((int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t)); }
  public static byte[] Png(int size) {
    Bitmap b = new Bitmap(size, size, PixelFormat.Format32bppArgb);
    double u = size / 16.0;
    int w = Math.Max(1, (int)(1.5 * u)), top = (int)Math.Round(2 * u), gap = Math.Max(1, (int)Math.Round(u));
    Rectangle outer = new Rectangle(0, top, size, size - 2 * top), inner = Rectangle.Inflate(outer, -w, -w);
    int sw = (int)Math.Round(7 * u), sh = (int)Math.Round(5 * u);
    Rectangle small = new Rectangle(inner.Right - gap - sw, inner.Bottom - gap - sh, sw, sh);
    Color blue = Color.FromArgb(47, 143, 255), dark = Color.FromArgb(27, 31, 36), white = Color.White;
    for (int y = 0; y < size; y++) for (int x = 0; x < size; x++) {
      double all = Cover(outer, 2.8 * u, x, y); if (all <= 0) continue;
      double inside = Cover(inner, 2.8 * u - w, x, y), fill = Cover(small, 0.8 * u, x, y);
      Color c = Mix(Mix(white, dark, inside), blue, fill);
      b.SetPixel(x, y, Color.FromArgb((int)(255 * all), c));
    }
    using (MemoryStream m = new MemoryStream()) {
      if (size >= 256) { b.Save(m, ImageFormat.Png); b.Dispose(); return m.ToArray(); }   // only the largest size is compressed
      BinaryWriter o = new BinaryWriter(m);
      int maskRow = ((size + 31) / 32) * 4;
      o.Write(40); o.Write(size); o.Write(size * 2); o.Write((short)1); o.Write((short)32);
      o.Write(0); o.Write(size * size * 4 + maskRow * size); o.Write(0); o.Write(0); o.Write(0); o.Write(0);
      for (int y = size - 1; y >= 0; y--) for (int x = 0; x < size; x++) { Color c = b.GetPixel(x, y); o.Write(c.B); o.Write(c.G); o.Write(c.R); o.Write(c.A); }
      for (int y = size - 1; y >= 0; y--) for (int i = 0; i < maskRow; i++) {
        byte bits = 0;
        for (int k = 0; k < 8; k++) { int x = i * 8 + k; if (x < size && b.GetPixel(x, y).A == 0) bits |= (byte)(0x80 >> k); }
        o.Write(bits);
      }
      o.Flush(); b.Dispose(); return m.ToArray();
    }
  }
  public static void Write(string path) {
    int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
    byte[][] pngs = new byte[sizes.Length][];
    for (int i = 0; i < sizes.Length; i++) pngs[i] = Png(sizes[i]);
    using (BinaryWriter o = new BinaryWriter(File.Create(path))) {
      o.Write((short)0); o.Write((short)1); o.Write((short)sizes.Length);
      int offset = 6 + 16 * sizes.Length;
      for (int i = 0; i < sizes.Length; i++) {
        o.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); o.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
        o.Write((byte)0); o.Write((byte)0); o.Write((short)1); o.Write((short)32);
        o.Write(pngs[i].Length); o.Write(offset); offset += pngs[i].Length;
      }
      foreach (byte[] p in pngs) o.Write(p);
    }
  }
}
'@
[IconMaker]::Write([IO.Path]::GetFullPath($Out)); "Wrote $Out"
