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
            AppPaths.TestCopy = true;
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

