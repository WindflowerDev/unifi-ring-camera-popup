namespace CameraPopup;

static class Program
{
    public const string Version = "1.2.0";

    [STAThread]
    static void Main(string[] args)
    {
        int d = Array.IndexOf(args, "--data");
        if (d >= 0 && d + 1 < args.Length)
        {
            AppPaths.Data = Path.GetFullPath(args[d + 1]);
            Directory.CreateDirectory(AppPaths.Data);
        }
        // one copy per settings folder, so a test copy can run beside an installed one
        string mutexName = "CameraPopup2_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(AppPaths.Data.ToLowerInvariant())))[..16];
        using Mutex m = new(true, mutexName, out bool first);
        if (!first)
        {
            MessageBox.Show("Camera Popup is already running. Look for its icon near the clock.", "Camera Popup");
            return;
        }
        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) => AppPaths.Log("ERROR " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppPaths.Log("FATAL " + e.ExceptionObject);
        try { Application.Run(new TrayApp(args.Contains("--settings"))); }
        catch (Exception ex) { AppPaths.Log("FATAL " + ex); MessageBox.Show(ex.Message, "Camera Popup"); }
    }
}

// The tray icon. Pop-ups are added in the next stage; for now it opens Settings.
sealed class TrayApp : ApplicationContext
{
    readonly NotifyIcon tray = new();
    readonly AppSettings settings;
    SettingsWindow? window;

    public TrayApp(bool openSettings)
    {
        settings = AppSettings.Load();
        AppPaths.Log("Started version " + Program.Version + ". Settings folder: " + AppPaths.Data);
        ContextMenuStrip menu = new();
        menu.Items.Add("Settings...", null, (_, _) => OpenSettings(null));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => { tray.Visible = false; ExitThread(); });
        tray.ContextMenuStrip = menu;
        tray.Icon = TrayIcons.AppIcon();
        tray.Text = "Camera Popup";
        tray.DoubleClick += (_, _) => OpenSettings(null);
        tray.Visible = true;

        bool firstRun = !settings.SetupDone || settings.HomeAssistant == null || !Secrets.Has(Secrets.HomeAssistantFile);
        if (firstRun || openSettings) OpenSettings(firstRun ? "connections" : null);
    }

    void OpenSettings(string? view)
    {
        if (window != null && !window.IsDisposed)
        {
            if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
            window.Activate();
            return;
        }
        window = new SettingsWindow(settings, view ?? "cameras");
        window.FormClosed += (_, _) => window = null;
        window.Show();
        window.WindowState = FormWindowState.Normal;   // Windows may ask a newly started program to open minimized
        window.Activate();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { tray.Visible = false; tray.Dispose(); }
        base.Dispose(disposing);
    }
}
