using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CameraPopup;

// Where a pop-up's picture comes from
interface IVideo : IDisposable
{
    string Kind { get; }       // for the log: "UniFi direct", "Home Assistant WebRTC", ...
    bool Live { get; }         // first picture is on screen
    string? Failure { get; }   // set when it gave up
    void Start();
    void Poll();               // called ten times a second
}

// mpv drawing into the pop-up's panel: UniFi direct, a typed address, or Home Assistant HLS
sealed class MpvVideo : IVideo
{
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    readonly Control host;
    readonly string url, logName;
    readonly double k1, k2;
    Process? player;
    int starts;
    DateTime nextStart;
    public string Kind { get; }
    public bool Live { get; private set; }
    public string? Failure { get; private set; }

    public MpvVideo(Control host, string url, double k1, double k2, string kind, string logName)
    {
        this.host = host; this.url = url; this.k1 = k1; this.k2 = k2; this.logName = logName;
        Kind = kind;
    }

    public static string? Find()
    {
        string? over = Environment.GetEnvironmentVariable("CAMERAPOPUP_MPV");
        if (!string.IsNullOrEmpty(over)) return over;
        List<string> roots = new();
        foreach (string baseDir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
        {
            string pk = Path.Combine(baseDir, "Microsoft", "WinGet", "Packages");
            if (baseDir == Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) pk = Path.Combine(baseDir, "WinGet", "Packages");
            if (Directory.Exists(pk)) roots.AddRange(Directory.GetDirectories(pk, "mpv-player.mpv*"));
        }
        foreach (string r in roots)
        {
            string[] f = Directory.GetFiles(r, "mpv.exe", SearchOption.AllDirectories);
            if (f.Length > 0) return f[0];
        }
        return null;
    }

    public void Start() => Launch();

    void Launch()
    {
        string? mpv = Find();
        if (mpv == null) { Failure = "the video player (mpv) isn't installed"; return; }
        starts++;
        StringBuilder a = new();
        a.Append("--no-config --load-scripts=no --no-audio --osc=no --osd-level=0 --input-default-bindings=no ");
        a.Append("--input-vo-keyboard=no --no-terminal --cache=no --rtsp-transport=tcp ");
        a.Append("--player-operation-mode=cplayer --force-window=no --media-controls=no ");
        if ((k1 != 0 || k2 != 0) && starts < 3)   // a third try goes without the correction
            a.Append(string.Format(CultureInfo.InvariantCulture, "--hwdec=no \"--vf=lavfi=[lenscorrection=k1={0}:k2={1}:i=bilinear]\" ", k1, k2));
        else a.Append("--hwdec=auto-safe ");
        if (starts == 1) a.Append("--profile=low-latency ");   // a retry uses the player's normal, more tolerant settings
        a.Append("\"--log-file=" + Path.Combine(AppPaths.Data, "player-" + logName + ".log") + "\" ");
        a.Append("--wid=" + host.Handle.ToInt64() + " \"" + url + "\"");
        player = Process.Start(new ProcessStartInfo(mpv, a.ToString()) { UseShellExecute = false, CreateNoWindow = true });
    }

    public void Poll()
    {
        if (Failure != null) return;
        Live = GetWindow(host.Handle, 5) != IntPtr.Zero;   // the player adds its own window inside the panel when video begins
        if (player != null && player.HasExited)
        {
            AppPaths.Log(logName + ": stream ended, exit code " + player.ExitCode);
            player.Dispose();
            player = null;
            Live = false;
            nextStart = DateTime.Now.AddSeconds(1);
        }
        if (player == null && DateTime.Now >= nextStart)
        {
            if (starts < 5) Launch();
            else Failure = "the stream would not play";
        }
    }

    public void Dispose()
    {
        Process? p = player;
        player = null;
        if (p == null) return;
        try { if (!p.HasExited) { p.Kill(); p.WaitForExit(2000); } } catch { }
        p.Dispose();
    }
}

// Live video set-up through Home Assistant (camera/webrtc/*), shared by pop-ups and the Settings preview.
// Home Assistant and the page swap descriptions through here; the video itself goes straight to the page.
sealed class WebRtcSignal : IDisposable
{
    readonly Uri web;
    readonly string token, entity;
    readonly Action<JsonObject> toPage;
    readonly Action<string> failed;
    readonly CancellationTokenSource stop = new();
    HaConnection? c;
    string? session;
    int offerId;

    public WebRtcSignal(Uri web, string token, string entity, Action<JsonObject> toPage, Action<string> failed)
    {
        this.web = web; this.token = token; this.entity = entity; this.toPage = toPage; this.failed = failed;
    }

    public async Task Begin(double k1, double k2, bool talk = false)
    {
        try
        {
            c = await HaConnection.Open(web, token, stop.Token);
            JsonNode? cfg = null;
            try { cfg = (await c.Ask(new JsonObject { ["type"] = "camera/webrtc/get_client_config", ["entity_id"] = entity }, stop.Token))?["configuration"]; }
            catch (HaCommandException) { }
            toPage(new JsonObject { ["start"] = new JsonObject { ["config"] = cfg?.DeepClone() ?? new JsonObject(), ["k1"] = k1, ["k2"] = k2, ["talk"] = talk } });
        }
        catch (Exception ex) { failed(ex is TokenRefusedException ? "Home Assistant refused the token" : ex.GetBaseException().Message); }
    }

    public async Task FromPage(JsonNode m)
    {
        try
        {
            if (c == null) return;
            if ((string?)m["offer"] is string offer)
            {
                offerId = await c.Send(new JsonObject { ["type"] = "camera/webrtc/offer", ["entity_id"] = entity, ["offer"] = offer }, stop.Token);
                _ = Task.Run(Read);
            }
            else if (m["candidate"] is JsonNode cand && session != null)
                await c.Send(new JsonObject { ["type"] = "camera/webrtc/candidate", ["entity_id"] = entity, ["session_id"] = session, ["candidate"] = cand.DeepClone() }, stop.Token);
        }
        catch (Exception ex) { if (!stop.IsCancellationRequested) failed(ex.GetBaseException().Message); }
    }

    async Task Read()
    {
        try
        {
            while (!stop.IsCancellationRequested && c != null)
            {
                JsonNode? m = await c.Next(stop.Token);
                if (m == null) { failed("Home Assistant closed the connection"); return; }
                if ((int?)m["id"] != offerId) continue;
                if ((string?)m["type"] == "result")
                {
                    if ((bool?)m["success"] != true) { failed((string?)m["error"]?["message"] ?? "refused"); return; }
                    continue;
                }
                JsonNode? ev = m["event"];
                switch ((string?)ev?["type"])
                {
                    case "session": session = (string?)ev!["session_id"]; break;
                    case "answer": toPage(new JsonObject { ["answer"] = (string?)ev!["answer"] }); break;
                    case "candidate": toPage(new JsonObject { ["candidate"] = ev!["candidate"]?.DeepClone() }); break;
                    case "error": failed((string?)ev!["message"] ?? "the camera refused"); return;
                }
            }
        }
        catch (Exception ex) { if (!stop.IsCancellationRequested) failed(ex.GetBaseException().Message); }
    }

    // Closing the connection ends the camera's session, so a doorbell isn't left streaming
    public void Dispose()
    {
        stop.Cancel();
        c?.Abort();
        c = null;
    }
}

static class WebViews
{
    static Task<CoreWebView2Environment>? env;

    // One browser engine for the whole app, started early so pop-ups open sooner
    public static Task<CoreWebView2Environment> Environment() =>
        // Sound may play without a click inside the page: a pop-up never gets one, and its sound is muted unless talking
        env ??= CoreWebView2Environment.CreateAsync(null, Path.Combine(AppPaths.Data, "WebView2"),
            new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required"));

    public static void Lock(CoreWebView2 w, string page, bool microphone = false)
    {
        CoreWebView2Settings s = w.Settings;
        s.AreDevToolsEnabled = System.Environment.GetEnvironmentVariable("CAMERAPOPUP_DEVTOOLS") == "1";
        s.AreDefaultContextMenusEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsZoomControlEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
        w.SetVirtualHostNameToFolderMapping("settings.camerapopup", AppPaths.Ui, CoreWebView2HostResourceAccessKind.DenyCors);
        w.NewWindowRequested += (_, e) => e.Handled = true;
        w.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("https://settings.camerapopup/") && e.Uri != "about:blank") e.Cancel = true; };
        // Forget any microphone answer the engine kept from before, so the handler below always decides
        _ = w.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Microphone, "https://settings.camerapopup", CoreWebView2PermissionState.Default);
        // Everything is refused, except the microphone for a pop-up whose camera has Talk switched on
        w.PermissionRequested += (_, e) =>
        {
            bool allow = microphone && e.PermissionKind == CoreWebView2PermissionKind.Microphone && e.Uri.StartsWith("https://settings.camerapopup/");
            e.State = allow ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            e.SavesInProfile = false;   // asked fresh each time, so an old answer is never reused
            if (e.PermissionKind == CoreWebView2PermissionKind.Microphone) AppPaths.Log("Microphone " + (allow ? "allowed" : "refused") + " for " + page);
        };
    }
}

// Home Assistant WebRTC in a WebView2 inside the pop-up's panel
sealed class WebRtcVideo : IVideo
{
    readonly Control host;
    readonly Uri web;
    readonly string token, entity;
    readonly double k1, k2;
    WebView2? view;
    WebRtcSignal? signal;
    bool disposed;
    public string Kind => "Home Assistant WebRTC";
    public bool Live { get; private set; }
    public string? Failure { get; private set; }
    public readonly bool CanTalk;                      // Talk is switched on for this camera
    public bool Talking { get; private set; }
    public string? TalkProblem { get; private set; }   // why the last Talk click didn't work
    public event Action? TalkChanged;

    public WebRtcVideo(Control host, Uri web, string token, string entity, double k1, double k2, bool talk = false)
    {
        this.host = host; this.web = web; this.token = token; this.entity = entity; this.k1 = k1; this.k2 = k2; CanTalk = talk;
    }

    // Opens or closes the microphone; the page answers with "talking" or "talkError"
    // sound: test copy only, a recording in the ui folder sent in place of the microphone
    public void Talk(bool on, string? sound = null)
    {
        if (!CanTalk || disposed || view?.CoreWebView2 == null) return;
        TalkProblem = null;
        view.CoreWebView2.PostWebMessageAsJson(new JsonObject { ["talk"] = on, ["sound"] = sound }.ToJsonString());
    }

    public async void Start()
    {
        try
        {
            view = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Black, Enabled = false };
            host.Controls.Add(view);
            await view.EnsureCoreWebView2Async(await WebViews.Environment());
            if (disposed) return;
            WebViews.Lock(view.CoreWebView2, "video", CanTalk);
            signal = new WebRtcSignal(web, token, entity,
                m => host.BeginInvoke(() => { if (!disposed) view.CoreWebView2?.PostWebMessageAsJson(m.ToJsonString()); }),
                why => host.BeginInvoke(() => Failure ??= why));
            view.CoreWebView2.WebMessageReceived += async (_, e) =>
            {
                JsonNode? m = JsonNode.Parse(e.WebMessageAsJson);
                if (m == null || disposed) return;
                if (m["frame"] != null) Live = true;
                else if (m["talking"] is JsonNode t) { Talking = (bool)t; TalkChanged?.Invoke(); }
                else if ((string?)m["talkError"] is string te) { Talking = false; TalkProblem = te; TalkChanged?.Invoke(); }
                else if ((string?)m["error"] is string err) Failure ??= err;
                else if ((string?)m["state"] == "failed") Failure ??= "the connection failed";
                else if (m["ready"] != null) await signal.Begin(k1, k2, CanTalk);
                else await signal.FromPage(m);
            };
            view.CoreWebView2.Navigate("https://settings.camerapopup/video.html");
        }
        catch (Exception ex) { Failure ??= ex.GetBaseException().Message; }
    }

    public void Poll() { }

    public void Dispose()
    {
        disposed = true;
        signal?.Dispose();
        try { view?.CoreWebView2?.Navigate("about:blank"); } catch { }
        view?.Dispose();
    }
}
