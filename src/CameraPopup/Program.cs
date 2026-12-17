namespace CameraPopup;

static class Program
{
    public static readonly string Version = typeof(Program).Assembly.GetName().Version!.ToString(3);   // from <Version> in the project file

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int processId);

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
        // started again (from the Start menu, say): ask the running copy to open Settings
        using EventWaitHandle openSettings = new(false, EventResetMode.AutoReset, mutexName + "_settings");
        if (!first)
        {
            AllowSetForegroundWindow(-1);   // lets the running copy bring Settings to the front
            openSettings.Set();
            return;
        }
        new Thread(() => { while (openSettings.WaitOne()) TrayApp.Current?.OpenSettingsFromAnotherStart(); }) { IsBackground = true }.Start();
        ApplicationConfiguration.Initialize();
        Application.ThreadException += (_, e) => AppPaths.Log("ERROR " + e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppPaths.Log("FATAL " + e.ExceptionObject);
        try { Application.Run(new TrayApp(args.Contains("--settings"))); }
        catch (Exception ex) { AppPaths.Log("FATAL " + ex); MessageBox.Show(ex.Message, "Camera Popup"); }
    }
}

