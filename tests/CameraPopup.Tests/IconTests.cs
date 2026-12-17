using CameraPopup;

namespace CameraPopup.Tests;

public class IconTests
{
    [Fact]
    public void The_program_icon_loads_for_windows_and_the_taskbar()
    {
        using Icon icon = TrayIcons.WindowIcon();
        Assert.True(icon.Width >= 16);
        using Icon large = new(TrayIcons.WindowIcon(), 48, 48);
        using Bitmap b = large.ToBitmap();
        Assert.Equal(48, b.Width);
        Assert.True(b.GetPixel(24, 24).A > 0);   // not an empty picture
    }
}
