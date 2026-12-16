namespace CameraPopup;

static class AppPaths
{
    // Settings, token and logs live beside the program, as in earlier versions. "--data <folder>" points elsewhere (used for testing).
    public static string Data { get; set; } = AppContext.BaseDirectory;
    public static bool TestCopy { get; set; }   // started with --data: leaves Windows start-up settings alone
    public static string Program => AppContext.BaseDirectory;
    public static string Ui => Path.Combine(AppContext.BaseDirectory, "ui");
    public static string SettingsFile => Path.Combine(Data, "settings.json");
    public static string LegacyConfigFile => Path.Combine(Data, "cameras.json");

    static readonly object logLock = new();

    public static void Log(string s)
    {
        try
        {
            lock (logLock)
            {
                string p = Path.Combine(Data, "popup.log");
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
}
