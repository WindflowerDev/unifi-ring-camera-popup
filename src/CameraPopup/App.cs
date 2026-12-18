using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CameraPopup;

// What the Settings window can ask the running app to do
interface IAppControl
{
    bool Paused { get; set; }
    bool StartsWithWindows { get; }
    bool CanSetStartup { get; }
    void SetStartup(bool on);
    (int side, int end, bool custom) Location { get; }
    void SetLocation(int side, int end);
    void ResetSize(string? cameraName);
    void Test(CameraSettings camera);
    string HaStatus { get; }
    bool HasMpv { get; }
    string? DirectUrlFor(CameraSettings c);   // UniFi address when known, else the typed one
    List<(string id, string label)> Monitors { get; }
    string Monitor { get; }
    void SetMonitor(string id);
}

// The tray icon, the Home Assistant listener and the pop-up. Behaviour carried over from 1.1.
sealed class TrayApp : ApplicationContext, IAppControl
{
    readonly NotifyIcon tray = new();
    readonly Control ui = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 100 };
    AppSettings settings;
    SettingsWindow? window;
    HaListener? listener;
    string listenerKey = "";
    readonly Dictionary<string, string> states = new();   // latest state of each watched entity
    readonly Dictionary<string, string> unifiUrls = new(); // UniFi camera id -> rtsps address (kept in memory only)
    bool paused, connected, tokenProblem, lightTaskbar;
    DateTime lostAt = DateTime.Now;
    string? iconLook;
    const int QuietSeconds = 15, AfterMotion = 10, LongestSeconds = 300;

    // the pop-up
    PopupForm? popup, oldPopup;
    IVideo? video, oldVideo;
    List<Func<PopupForm, IVideo?>> sources = new();
    int sourceIndex;
    CameraSettings? current;
    DateTime hideAt, startedAt, sourceStartedAt, motionSince;
    bool testing, forceX;

    public static TrayApp? Current;

    public void OpenSettingsFromAnotherStart() => OnUi(() => OpenSettings(null));

    public TrayApp(bool openSettings)
    {
        Current = this;
        ui.CreateControl();
        _ = ui.Handle;
        settings = AppSettings.Load();
        AppPaths.Log("Started version " + Program.Version + ". Settings folder: " + AppPaths.Data + (AppPaths.TestCopy ? " (test copy)" : ""));
        tray.Text = "Camera Popup";
        tray.DoubleClick += (_, _) => OpenSettings(null);
        tray.BalloonTipClicked += (_, _) => { if (updateUrl != null) Process.Start(new ProcessStartInfo(updateUrl) { UseShellExecute = true }); };
        BuildMenu();
        ReadTheme();
        try { Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, _) => OnUi(ReadTheme); } catch { }
        tray.Visible = true;
        timer.Tick += (_, _) => Tick();
        timer.Start();
        _ = WebViews.Environment();   // start the browser engine now, so the first pop-up is quicker
        Apply();
        bool firstRun = !settings.SetupDone || settings.HomeAssistant == null || !Secrets.Has(Secrets.HomeAssistantFile);
        if (firstRun || openSettings) OpenSettings(firstRun ? "connections" : null);
        _ = CheckForUpdates();
    }

    void OnUi(Action a) { try { ui.BeginInvoke(a); } catch { } }

    void BuildMenu()
    {
        ContextMenuStrip menu = new();
        menu.Items.Add("Settings...", null, (_, _) => OpenSettings(null));
        menu.Items.Add(new ToolStripSeparator());
        foreach (CameraSettings c in settings.Cameras)
        {
            CameraSettings cam = c;
            menu.Items.Add("Test: " + cam.Name, null, (_, _) => Show(cam, "test"));
        }
        if (settings.Cameras.Count > 0) menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Hide pop-up now", null, (_, _) => HidePopup("hidden from menu"));
        ToolStripMenuItem pause = new("Pause pop-ups") { Checked = paused };
        pause.Click += (_, _) => Paused = !Paused;
        menu.Items.Add(pause);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => { HidePopup("exit"); tray.Visible = false; listener?.Dispose(); ExitThread(); });
        ContextMenuStrip? old = tray.ContextMenuStrip;
        tray.ContextMenuStrip = menu;
        old?.Dispose();
    }

    // Settings changed: reconnect only if what Home Assistant must watch, or how to reach it, changed
    void Apply()
    {
        BuildMenu();
        List<string> watch = settings.Cameras.SelectMany(c => c.MotionTriggers().Concat(c.Doorbell)).ToList();
        watch.AddRange(settings.Cameras.Where(c => c.Button is { Enabled: true, Confirmed: true }).Select(c => c.Button!.Entity));
        string? token = Secrets.Read(Secrets.HomeAssistantFile);
        string key = settings.HomeAssistant + "|" + (token == null ? "" : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token)))) + "|" + string.Join(",", watch.Distinct().OrderBy(x => x));
        if (key != listenerKey)
        {
            listenerKey = key;
            listener?.Dispose();
            listener = null;
            connected = false;
            states.Clear();
            if (settings.HomeAssistant != null && token != null)
            {
                tokenProblem = false;
                lostAt = DateTime.Now;
                listener = new HaListener(new Uri(settings.HomeAssistant), token, watch, a => OnUi(a));
                listener.ConnectionChanged += ok => { if (connected && !ok) lostAt = DateTime.Now; connected = ok; if (!ok) states.Clear(); if (ok && !linkTried) { linkTried = true; _ = LinkUpgraded(); } };
                listener.TokenRefused += () =>
                {
                    tokenProblem = true;
                    tray.ShowBalloonTip(10000, "Camera Popup", "Home Assistant rejected the token. Open Settings to enter a new one.", ToolTipIcon.Error);
                };
                listener.StateChanged += OnState;
                listener.CommandRefused += (id, msg) => { if (id == doorCommand || doorCommand == 0) DoorFailed("refused by Home Assistant: " + msg); };
                listener.Start();
            }
        }
        _ = RefreshUniFi();
    }

    string unifiAsked = "";
    DateTime unifiAskedAt;

    // Cameras carried over from 1.1 aren't tied to Home Assistant yet: tie them once, after the first connection
    bool linkTried;

    async Task LinkUpgraded()
    {
        if (settings.HomeAssistant == null || !settings.Cameras.Any(c => c.HaEntity == null)) return;
        string? token = Secrets.Read(Secrets.HomeAssistantFile);
        if (token == null) return;
        try
        {
            HaSnapshot ha;
            await using (HaConnection c = await HaConnection.Open(new Uri(settings.HomeAssistant), token, CancellationToken.None))
                ha = await HaSnapshot.Read(c, CancellationToken.None);
            List<UniFiCamera>? unifi = null;
            string? key = Secrets.Read(Secrets.UniFiFile);
            if (settings.UniFi != null && key != null)
                try { unifi = (await UniFiProtect.Read(settings.UniFi, key, CancellationToken.None)).Item2; } catch { }
            List<FoundCamera> found = Discovery.Find(ha, settings, unifi);
            OnUi(() =>
            {
                int n = Discovery.LinkUpgraded(settings, found);
                if (n == 0) return;
                settings.Save();
                AppPaths.Log("Linked " + n + " camera(s) from version 1.1 to Home Assistant");
                Apply();
                window?.CamerasChanged();
            });
        }
        catch (Exception ex) { AppPaths.Log("Couldn't link cameras to Home Assistant yet: " + ex.GetBaseException().Message); }
    }

    // Asks UniFi for its video addresses only when the UniFi setup changes, or once a while after a failure (it limits how often it can be asked)
    async Task RefreshUniFi()
    {
        string? key = Secrets.Read(Secrets.UniFiFile);
        if (settings.UniFi == null || key == null || !settings.Cameras.Any(c => c.UniFiId != null)) { unifiUrls.Clear(); unifiAsked = ""; return; }
        string ask = settings.UniFi + "|" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
        bool missing = settings.Cameras.Any(c => c.UniFiId != null && !unifiUrls.ContainsKey(c.UniFiId));
        if (ask == unifiAsked && (!missing || DateTime.Now - unifiAskedAt < TimeSpan.FromMinutes(2))) return;
        unifiAsked = ask;
        unifiAskedAt = DateTime.Now;
        try
        {
            (_, List<UniFiCamera> cams) = await UniFiProtect.Read(settings.UniFi, key, CancellationToken.None);
            unifiUrls.Clear();
            foreach (UniFiCamera u in cams)
            {
                string? url = u.Streams.GetValueOrDefault("medium") ?? u.Streams.GetValueOrDefault("high") ?? u.Streams.Values.FirstOrDefault();
                if (url != null) unifiUrls[u.Id] = url;
            }
        }
        catch (Exception ex) { AppPaths.Log("UniFi isn't reachable, using Home Assistant video: " + ex.GetBaseException().Message); }
    }

    public string? DirectUrlFor(CameraSettings c) =>
        c.UniFiId != null && unifiUrls.TryGetValue(c.UniFiId, out string? u) ? u : c.DirectUrl;

    void OpenSettings(string? view)
    {
        if (window != null && !window.IsDisposed)
        {
            if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
            window.Activate();
            return;
        }
        window = new SettingsWindow(settings, view ?? "cameras", this);
        window.SettingsChanged += () => OnUi(Apply);
        window.FormClosed += (_, _) => window = null;
        window.Show();
        window.WindowState = FormWindowState.Normal;   // Windows may ask a newly started program to open minimized
        window.Activate();
    }

    // ---------- motion, doorbell and door states ----------
    static bool IsEvent(string entity) => entity.StartsWith("event.");

    void OnState(string entity, string? was, string now, bool first)
    {
        states[entity] = now;
        if (first) return;
        bool fired = IsEvent(entity)
            ? now != was && now != "unknown" && now != "unavailable" && was != null   // an event's state is the time it happened
            : now == "on" && was == "off";                                          // ignores sensors coming back from "unavailable"
        if (!fired) return;
        foreach (CameraSettings c in settings.Cameras)
        {
            bool motion = c.MotionTriggers().Contains(entity) && c.ShowWhen != ShowWhen.Doorbell;
            bool bell = c.Doorbell.Contains(entity) && c.ShowWhen != ShowWhen.Motion;
            if (motion || bell) Show(c, entity);
        }
    }

    bool CanStayUntilMotionStops(CameraSettings c) => c.MotionTriggers().Any(m => !IsEvent(m));

    int HoldSeconds(CameraSettings c) =>
        testing ? settings.Seconds
        : c.Hold == HoldMode.UntilMotionStops && CanStayUntilMotionStops(c) ? AfterMotion
        : c.Hold == HoldMode.Seconds ? c.HoldSeconds : settings.Seconds;

    bool StillMoving()
    {
        if (current == null || testing || current.Hold != HoldMode.UntilMotionStops || (DateTime.Now - motionSince).TotalSeconds > LongestSeconds) return false;
        return current.MotionTriggers().Any(t => !IsEvent(t) && states.TryGetValue(t, out string? v) && v == "on");
    }

    // ---------- the pop-up ----------
    public void Test(CameraSettings camera) => Show(camera, "test");

    void Show(CameraSettings c, string why)
    {
        if (paused && why != "test") return;
        if (current != null && current.Id != c.Id && c.Priority < current.Priority)
        {
            AppPaths.Log(c.Name + " skipped, " + current.Name + " is showing");
            return;
        }
        AppPaths.Log(c.Name + ": " + why);
        testing = why == "test";
        motionSince = DateTime.Now;
        if (current != null && current.Id == c.Id && why != "test")   // already showing: keep it up for longer
        {
            if (popup!.Revealed) hideAt = DateTime.Now.AddSeconds(HoldSeconds(c));
            return;
        }
        if (current != null && current.Id == c.Id) HidePopup("test again");
        hideAt = DateTime.Now.AddSeconds(30 + c.StartupSeconds);   // longest wait for the video to start
        if (popup != null && popup.Revealed)
        {
            CloseOld();
            oldPopup = popup;
            oldVideo = video;
            video = null;
        }
        else if (popup != null) { video?.Dispose(); video = null; popup.Close(); popup.Dispose(); }
        current = c;
        popup = new PopupForm();
        PopupForm mine = popup;
        popup.CloseX.Click += (_, _) => OnUi(() => { if (mine == popup) HidePopup("closed with the X"); else if (mine == oldPopup) CloseOld(); });
        CameraSettings forCamera = c;
        popup.Changed += () => SaveSpot(forCamera, mine.Bounds);
        ButtonSettings? b = ActiveButton(c);
        if (b != null) popup.DoorTexts = new[] { b.Label, b.Busy, b.Done, "That didn't work", "Not connected", "Device not found" };
        popup.Door.Pressed += () => { if (mine == popup) PressDoor(); };
        popup.TalkButton.Pressed += () => { if (mine == popup) PressTalk(); };
        talkProblem = null;
        doorStep = 0;
        popup.Place(SpotFor(c));
        popup.Show();
        popup.Place(SpotFor(c));
        sources = SourcesFor(c);
        sourceIndex = -1;
        startedAt = DateTime.Now;
        NextSource(null);
    }

    static ButtonSettings? ActiveButton(CameraSettings c) => c.Button is { Enabled: true, Confirmed: true } b && b.Entity.Length > 0 ? b : null;

    // Automatic: UniFi direct, then Home Assistant WebRTC, then Home Assistant HLS, then a typed address
    List<Func<PopupForm, IVideo?>> SourcesFor(CameraSettings c)
    {
        List<Func<PopupForm, IVideo?>> list = new();
        string log = CameraSettings.MakeId(c.Name);
        string? token = Secrets.Read(Secrets.HomeAssistantFile);
        Uri? web = settings.HomeAssistant != null ? new Uri(settings.HomeAssistant) : null;
        string? unifi = c.UniFiId != null && unifiUrls.TryGetValue(c.UniFiId, out string? u) ? u : null;
        void Direct(string url, string kind) => list.Add(p => new MpvVideo(p.Video, url, c.LensK1, c.LensK2, kind, log));
        void Ha()
        {
            if (c.HaEntity == null || web == null || token == null) return;
            list.Add(p => new WebRtcVideo(p.Video, web, token, c.HaEntity, c.LensK1, c.LensK2, c.Talk));
            list.Add(p => new HlsVideo(p.Video, web, token, c.HaEntity, c.LensK1, c.LensK2, log));
        }
        switch (c.Video)
        {
            case VideoSource.Direct:
                if (c.DirectUrl != null) Direct(c.DirectUrl, "direct address");
                else if (unifi != null) Direct(unifi, "UniFi direct");
                break;
            case VideoSource.HomeAssistant:
                Ha();
                break;
            default:
                if (unifi != null) Direct(unifi, "UniFi direct");
                Ha();
                if (c.DirectUrl != null) Direct(c.DirectUrl, "direct address");
                break;
        }
        return list;
    }

    void NextSource(string? why)
    {
        if (popup == null || current == null) return;
        if (video != null)
        {
            AppPaths.Log(current.Name + ": " + video.Kind + " didn't work (" + why + ")");
            video.Dispose();
            video = null;
        }
        sourceIndex++;
        if (sourceIndex >= sources.Count) { HidePopup(sources.Count == 0 ? "no way to get its video" : "the video would not play"); return; }
        sourceStartedAt = DateTime.Now;
        video = sources[sourceIndex](popup);
        if (video == null) { NextSource("not available"); return; }
        video.Start();
    }

    // How long one source may take before the next is tried
    int SourceSeconds(IVideo v) => v is WebRtcVideo ? 8 + current!.StartupSeconds : v is HlsVideo ? 15 : 6 + current!.StartupSeconds;

    void Tick()
    {
        SetTrayIcon();
        if (testHooks) TestOpen();
        if (current == null || popup == null) return;
        if (popup.Revealed && StillMoving()) hideAt = DateTime.Now.AddSeconds(AfterMotion);
        if (DateTime.Now >= hideAt) { HidePopup(current.Hold == HoldMode.UntilMotionStops && !testing ? "motion ended" : "time is up"); return; }
        bool busy = (oldPopup?.Dragging ?? false) || popup.Dragging;
        if (busy && hideAt < DateTime.Now.AddSeconds(5)) hideAt = DateTime.Now.AddSeconds(5);   // never closes while you are moving it
        if (video != null)
        {
            video.Poll();
            if (popup.SetLive(video.Live) && video.Live)
                AppPaths.Log(current.Name + ": live after " + (DateTime.Now - startedAt).TotalSeconds.ToString("0.0") + " s (" + video.Kind + ")");
            if (video.Failure != null) NextSource(video.Failure);
            else if (!video.Live && !popup.Revealed && (DateTime.Now - sourceStartedAt).TotalSeconds > SourceSeconds(video)) NextSource("no picture in time");
            if (popup == null || current == null) return;
        }
        if (popup.ReadyToReveal && !busy)
        {
            popup.Revealed = true;
            popup.Place(SpotFor(current));
            popup.ShowGlass();
            AppPaths.Log(current.Name + ": showing at " + popup.Left + "," + popup.Top + " size " + popup.Width + "x" + popup.Height);
            CloseOld();
            hideAt = DateTime.Now.AddSeconds(HoldSeconds(current));   // the full time, counted from when it can be seen
        }
        if (popup.Revealed && testHooks) TestHook();
        if (popup.Revealed) { UpdateDoor(); UpdateTalk(); popup.UpdateCloseButton(forceX); }
        if (oldPopup != null)
        {
            if (oldPopup.Door.Visible) oldPopup.Door.Hide();
            if (oldPopup.TalkButton.Visible) oldPopup.TalkButton.Hide();
            oldPopup.UpdateCloseButton(false);
        }
    }

    // Only in a test copy started with CAMERAPOPUP_TEST=1: a file "test-press" in the settings folder shows the controls and presses the button
    static readonly bool testHooks = AppPaths.TestCopy && Environment.GetEnvironmentVariable("CAMERAPOPUP_TEST") == "1";

    // Test copy only: a file "test-open" holding a camera name opens that camera as a test pop-up
    void TestOpen()
    {
        string f = Path.Combine(AppPaths.Data, "test-open");
        if (!File.Exists(f)) return;
        string name = File.ReadAllText(f).Trim();
        File.Delete(f);
        CameraSettings? cam = settings.Cameras.FirstOrDefault(c => c.Name == name);
        AppPaths.Log("Test: opening " + (cam?.Name ?? "(no camera called that)"));
        if (cam != null) Show(cam, "test");
    }

    void TestHook()
    {
        string f = Path.Combine(AppPaths.Data, "test-press");
        if (File.Exists(Path.Combine(AppPaths.Data, "test-show"))) forceX = true;
        string tt = Path.Combine(AppPaths.Data, "test-talk");
        if (File.Exists(tt)) { File.Delete(tt); forceX = true; talkShown = DateTime.MinValue; AppPaths.Log("Test: pressing Talk"); PressTalk(); }
        string ts = Path.Combine(AppPaths.Data, "test-talk-sound");   // the same, sending a recording instead of the microphone
        if (File.Exists(ts) && TalkVideo is WebRtcVideo tw)
        {
            File.Delete(ts); forceX = true;
            if (tw.Talking) { tw.Talk(false); AppPaths.Log("Test: stopped the recording"); }
            else { talkSince = DateTime.Now; tw.Talk(true, "test-voice.wav"); AppPaths.Log("Test: talking with a recording"); }
        }
        if (!File.Exists(f)) return;
        File.Delete(f);
        forceX = true;
        doorShown = DateTime.MinValue;
        AppPaths.Log("Test: pressing the button");
        PressDoor();
    }

    void CloseOld()
    {
        oldVideo?.Dispose();
        oldVideo = null;
        if (oldPopup != null) { oldPopup.Close(); oldPopup.Dispose(); }
        oldPopup = null;
    }

    void HidePopup(string why)
    {
        if (current == null) return;
        AppPaths.Log(current.Name + ": " + (why.StartsWith("closed") ? why : "closed, " + why));
        video?.Dispose();
        video = null;
        CloseOld();
        current = null;
        popup?.Close();
        popup?.Dispose();
        popup = null;
    }

    // ---------- the door button: one click does it ----------
    int doorStep;   // 0 ready, 2 sent, 3 failed
    int doorCommand;
    DateTime doorAt, doorShown;

    string? StateOf(string entity) => states.TryGetValue(entity, out string? v) ? v : null;

    void PressDoor()
    {
        ButtonSettings? a = current == null ? null : ActiveButton(current);
        if (a == null || StateOf(a.Entity) != a.ReadyState || doorStep != 0) return;
        if ((DateTime.Now - doorShown).TotalSeconds < 0.5) return;   // a click already on its way when the button appeared
        doorStep = 2;
        doorAt = DateTime.Now;
        doorCommand = 0;
        AppPaths.Log(current!.Name + ": \"" + a.Label + "\" pressed, asking Home Assistant for " + a.Service);
        _ = SendDoor(a);
    }

    async Task SendDoor(ButtonSettings a)
    {
        try
        {
            if (listener == null) throw new Exception("not connected");
            doorCommand = await listener.CallService(a.Service, a.Entity);
        }
        catch (Exception ex) { OnUi(() => DoorFailed(ex.GetBaseException().Message)); }
    }

    void DoorFailed(string why)
    {
        if (doorStep != 2) return;
        AppPaths.Log("The door button didn't work: " + why);
        doorStep = 3;
        doorAt = DateTime.Now;
    }

    void UpdateDoor()
    {
        ButtonSettings? a = ActiveButton(current!);
        if (a == null || popup == null) return;
        string? state = StateOf(a.Entity);
        double since = (DateTime.Now - doorAt).TotalSeconds;
        if (doorStep == 2 && state == a.DoneState) { AppPaths.Log(a.Entity + " is now " + state); doorStep = 0; }
        if (doorStep == 2 && since > 30) DoorFailed("no change after 30 seconds");
        if (doorStep == 3 && since > 5) doorStep = 0;
        if (doorStep == 2)   // don't close in the middle of it
        {
            DateTime keep = DateTime.Now.AddSeconds(5);
            if (hideAt < keep) hideAt = keep;
        }
        Color dark = Color.FromArgb(153, 0, 0, 0);   // see-through black, like the Talk button
        popup.Door.Symbol = a.Entity.StartsWith("lock.") ? ActionButton.LockIcon : a.Entity.StartsWith("cover.") ? ActionButton.GarageIcon : "";
        if (doorStep == 2) popup.Door.Set(a.Busy, dark, false);
        else if (doorStep == 3) popup.Door.Set("That didn't work", Color.FromArgb(235, 120, 30, 30), false);
        else if (state == a.ReadyState) popup.Door.Set(a.Label, dark, true);
        else if (state == a.DoneState) popup.Door.Set(a.Done, Color.FromArgb(235, 22, 110, 60), false);
        else popup.Door.Set(state == null ? (connected ? "Device not found" : "Not connected") : char.ToUpper(state[0]) + state[1..], dark, false);

        Rectangle v = popup.Bounds;
        bool want = forceX || doorStep != 0 || v.Contains(Cursor.Position);
        Rectangle spot = popup.ButtonSpots().door;
        if (want && !popup.Door.Visible) { doorShown = DateTime.Now; popup.Door.Appear(spot); }
        else if (want && popup.Door.Bounds != spot) popup.Door.Bounds = spot;
        else if (!want && popup.Door.Visible) popup.Door.Hide();
    }

    // ---------- Talk: click to talk through the camera, click again to stop ----------
    DateTime talkSince, talkShown, talkProblemAt;
    string? talkProblem;

    // Only Home Assistant's live video can talk, and only for a camera with Talk switched on
    WebRtcVideo? TalkVideo => video is WebRtcVideo w && w.CanTalk && w.Live ? w : null;

    void PressTalk()
    {
        WebRtcVideo? w = TalkVideo;
        if (w == null || current == null) return;
        if ((DateTime.Now - talkShown).TotalSeconds < 0.5) return;   // a click already on its way when the button appeared
        if (w.Talking) { w.Talk(false); AppPaths.Log(current.Name + ": talking stopped"); }
        else { talkSince = DateTime.Now; w.Talk(true); AppPaths.Log(current.Name + ": talking started"); }
    }

    void UpdateTalk()
    {
        if (popup == null || current == null) return;
        WebRtcVideo? w = TalkVideo;
        popup.HasTalk = w != null;
        if (w == null) { if (popup.TalkButton.Visible) popup.TalkButton.Hide(); return; }
        if (w.TalkProblem != talkProblem)
        {
            talkProblem = w.TalkProblem;
            talkProblemAt = DateTime.Now;
            if (talkProblem != null) AppPaths.Log(current.Name + ": Talk didn't work: " + talkProblem);
        }
        if (w.Talking)
        {
            if ((DateTime.Now - talkSince).TotalMinutes >= 5) { w.Talk(false); AppPaths.Log(current.Name + ": talking stopped after 5 minutes"); }
            DateTime keep = DateTime.Now.AddSeconds(10);   // stays open while talking
            if (hideAt < keep) hideAt = keep;
        }
        popup.TalkButton.Symbol = ActionButton.MicIcon;
        bool problem = talkProblem != null && (DateTime.Now - talkProblemAt).TotalSeconds < 4;
        if (problem) popup.TalkButton.Set(talkProblem is "NotFoundError" or "NotAllowedError" or "NotReadableError" ? "No microphone" : "Talk didn't work", Color.FromArgb(235, 120, 30, 30), true);
        else if (w.Talking) popup.TalkButton.Set("Talking", Color.FromArgb(255, 214, 10), true, Color.FromArgb(58, 47, 0));
        else popup.TalkButton.Set("Talk", Color.FromArgb(153, 0, 0, 0), true);

        bool want = forceX || w.Talking || problem || popup.Bounds.Contains(Cursor.Position);
        Rectangle spot = popup.ButtonSpots().talk;
        if (want && !popup.TalkButton.Visible) { talkShown = DateTime.Now; popup.TalkButton.Appear(spot); }
        else if (want && popup.TalkButton.Bounds != spot) popup.TalkButton.Bounds = spot;
        else if (!want && popup.TalkButton.Visible) popup.TalkButton.Hide();
    }

    // ---------- where the pop-up goes (position.json, as in 1.1): one place for all cameras, a size for each ----------
    static string PlacePath => Path.Combine(AppPaths.Data, "position.json");
    Dictionary<string, JsonElement>? place;

    void LoadPlace()
    {
        try { place = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(PlacePath)); } catch { }
        place ??= new();
    }

    int Saved(string key, int otherwise)
    {
        if (place == null) LoadPlace();
        try { return place!.TryGetValue(key, out JsonElement o) && o.ValueKind == JsonValueKind.Number ? (int)Math.Round(o.GetDouble()) : otherwise; } catch { return otherwise; }
    }

    void Put(string key, object value) { if (place == null) LoadPlace(); place![key] = JsonSerializer.SerializeToElement(value); }

    void WritePlace()
    {
        try { File.WriteAllText(PlacePath, JsonSerializer.Serialize(place)); } catch (Exception ex) { AppPaths.Log("Couldn't save the position: " + ex.Message); }
    }

    Rectangle SpotFor(CameraSettings c)
    {
        if (place == null) LoadPlace();
        Screen on = Screen.PrimaryScreen!;
        if (place!.TryGetValue("screen", out JsonElement name) && name.ValueKind == JsonValueKind.String)
            foreach (Screen x in Screen.AllScreens) if (x.DeviceName == name.GetString()) on = x;   // unplugged: use the main one
        Rectangle wa = on.WorkingArea;
        double h = Saved("height " + c.Name, Math.Max(200, (int)(Screen.PrimaryScreen!.Bounds.Height * c.Height)));
        h = Math.Min(h, Math.Min(wa.Height, wa.Width / c.Aspect));
        int hh = (int)Math.Round(h), ww = (int)Math.Round(h * c.Aspect), dx = Saved("fromSide", 16), dy = Saved("fromEnd", 16);
        Rectangle b = new(Along(Saved("side", 1), wa.X, wa.Right, ww, dx), Along(Saved("end", 1), wa.Y, wa.Bottom, hh, dy), ww, hh);
        return PopupForm.Inside(b, wa);
    }

    static int Along(int third, int from, int to, int size, int gap) =>
        third < 0 ? from + gap : third > 0 ? to - size - gap : (from + to) / 2 + gap - size / 2;

    static int Third(int center, int from, int to)
    {
        double f = (double)(center - from) / (to - from);
        return f < 1 / 3.0 ? -1 : f > 2 / 3.0 ? 1 : 0;
    }

    static int Gap(int third, int from, int to, int start, int size) =>
        third < 0 ? start - from : third > 0 ? to - start - size : start + size / 2 - (from + to) / 2;

    void SaveSpot(CameraSettings c, Rectangle b)
    {
        Screen on = Screen.FromRectangle(b);
        Rectangle wa = on.WorkingArea;
        int side = Third(b.X + b.Width / 2, wa.X, wa.Right), end = Third(b.Y + b.Height / 2, wa.Y, wa.Bottom);
        Put("screen", on.DeviceName);
        Put("side", side);
        Put("end", end);
        Put("fromSide", Gap(side, wa.X, wa.Right, b.X, b.Width));
        Put("fromEnd", Gap(end, wa.Y, wa.Bottom, b.Y, b.Height));
        Put("height " + c.Name, b.Height);
        WritePlace();
        AppPaths.Log(c.Name + ": moved to " + b.X + "," + b.Y + " size " + b.Width + "x" + b.Height);
    }

    public (int side, int end, bool custom) Location
    {
        get
        {
            int side = Saved("side", 1), end = Saved("end", 1);
            bool custom = Saved("fromSide", 16) != (side == 0 ? 0 : 16) || Saved("fromEnd", 16) != (end == 0 ? 0 : 16);
            return (side, end, custom);
        }
    }

    public void SetLocation(int side, int end)
    {
        Put("side", side);
        Put("end", end);
        Put("fromSide", side == 0 ? 0 : 16);
        Put("fromEnd", end == 0 ? 0 : 16);
        WritePlace();
        if (popup != null && current != null) popup.Place(SpotFor(current));
    }

    public List<(string id, string label)> Monitors =>
        Screen.AllScreens.Select((s, i) => (s.DeviceName, (s.Primary ? "Main monitor" : "Monitor " + (i + 1)) + " (" + s.Bounds.Width + " x " + s.Bounds.Height + ")")).ToList();

    public string Monitor
    {
        get
        {
            if (place == null) LoadPlace();
            string? n = place!.TryGetValue("screen", out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
            return Screen.AllScreens.FirstOrDefault(s => s.DeviceName == n)?.DeviceName ?? Screen.PrimaryScreen!.DeviceName;
        }
    }

    public void SetMonitor(string id)
    {
        if (!Screen.AllScreens.Any(s => s.DeviceName == id)) return;
        Put("screen", id);
        WritePlace();
        if (popup != null && current != null) popup.Place(SpotFor(current));
    }

    public void ResetSize(string? cameraName)
    {
        if (place == null) LoadPlace();
        foreach (string k in place!.Keys.Where(k => k.StartsWith("height ") && (cameraName == null || k == "height " + cameraName)).ToList()) place.Remove(k);
        WritePlace();
    }

    // ---------- pause, start with Windows, status ----------
    public bool Paused
    {
        get => paused;
        set
        {
            paused = value;
            if (paused) HidePopup("paused");
            BuildMenu();
            AppPaths.Log(paused ? "Pop-ups paused" : "Pop-ups resumed");
        }
    }

    public string HaStatus =>
        tokenProblem ? "refused" : listener == null ? "none" : connected ? "connected" : (DateTime.Now - lostAt).TotalSeconds > QuietSeconds ? "unreachable" : "connecting";

    public bool HasMpv => MpvVideo.Find() != null;

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    static string Exe => Environment.ProcessPath ?? Path.Combine(AppPaths.Program, "CameraPopup.exe");

    // A test copy (started with --data) never touches the real start-up entry
    public bool CanSetStartup => !AppPaths.TestCopy;

    public bool StartsWithWindows
    {
        get
        {
            try
            {
                using Microsoft.Win32.RegistryKey? k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
                string? v = k?.GetValue("CameraPopup") as string;
                if (v == null || !string.Equals(v.Trim().Trim('"'), Exe, StringComparison.OrdinalIgnoreCase)) return false;
                using Microsoft.Win32.RegistryKey? a = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ApprovedKey);
                byte[]? mark = a?.GetValue("CameraPopup") as byte[];
                return !(mark != null && mark.Length > 0 && (mark[0] & 1) == 1);   // switched off in Task Manager or Settings
            }
            catch { return false; }
        }
    }

    public void SetStartup(bool on)
    {
        if (!CanSetStartup) return;
        try
        {
            using (Microsoft.Win32.RegistryKey k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue("CameraPopup", "\"" + Exe + "\"");
                else k.DeleteValue("CameraPopup", false);
            }
            if (on)
                using (Microsoft.Win32.RegistryKey? k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(ApprovedKey, true))
                    k?.DeleteValue("CameraPopup", false);
            AppPaths.Log("Start with Windows turned " + (on ? "on" : "off"));
        }
        catch (Exception ex) { AppPaths.Log("Couldn't change Start with Windows: " + ex.Message); }
    }

    // ---------- new versions: tell, never install ----------
    string? updateUrl;

    async Task CheckForUpdates()
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromMinutes(2));
            if (settings.CheckForUpdates)
            {
                try
                {
                    using HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("CameraPopup/" + Program.Version);
                    JsonNode? r = JsonNode.Parse(await http.GetStringAsync("https://api.github.com/repos/WindflowerDev/unifi-ring-camera-popup/releases/latest"));
                    string tag = ((string?)r?["tag_name"] ?? "").TrimStart('v', 'V');
                    string url = (string?)r?["html_url"] ?? "";
                    if (Version.TryParse(tag, out Version? latest) && latest > Version.Parse(Program.Version) && url.StartsWith("https://github.com/WindflowerDev/"))
                    {
                        updateUrl = url;
                        tray.ShowBalloonTip(15000, "Camera Popup " + tag + " is available", "Click to see what's new. Nothing is installed unless you download it.", ToolTipIcon.Info);
                        AppPaths.Log("Version " + tag + " is available");
                        await Task.Delay(TimeSpan.FromDays(7));
                        continue;
                    }
                }
                catch (Exception ex) { AppPaths.Log("Couldn't check for a new version: " + ex.GetBaseException().Message); }
            }
            await Task.Delay(TimeSpan.FromDays(1));
        }
    }

    // ---------- tray icon: red dot = no link to Home Assistant, yellow dot = paused ----------
    void ReadTheme()
    {
        try
        {
            object? v = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0);
            lightTaskbar = v is int i && i == 1;
        }
        catch { }
        iconLook = null;
        SetTrayIcon();
    }

    void SetTrayIcon()
    {
        bool red = tokenProblem || (listener != null && !connected && (DateTime.Now - lostAt).TotalSeconds > QuietSeconds);
        Color dot = red ? Color.FromArgb(240, 58, 48) : paused ? Color.FromArgb(255, 200, 0) : Color.Empty;
        int size = Math.Max(16, SystemInformation.SmallIconSize.Width);
        string look = size + (lightTaskbar ? " light" : " dark") + (red ? ", red dot" : paused ? ", yellow dot" : "");
        if (look == iconLook) return;
        if (iconLook != null) AppPaths.Log("Tray icon: " + look);
        iconLook = look;
        tray.Text = tokenProblem ? "Camera Popup: Home Assistant refused the token" : red ? "Camera Popup: can't reach Home Assistant" : paused ? "Camera Popup: paused" : "Camera Popup";
        Icon? old = tray.Icon;
        tray.Icon = TrayIcons.Make(size, lightTaskbar ? Color.FromArgb(27, 31, 36) : Color.White, dot);
        old?.Dispose();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { HidePopup("exit"); listener?.Dispose(); tray.Visible = false; tray.Dispose(); }
        base.Dispose(disposing);
    }
}

// Home Assistant HLS, played by mpv: the last resort
sealed class HlsVideo : IVideo
{
    readonly Control host;
    readonly Uri web;
    readonly string token, entity, logName;
    readonly double k1, k2;
    MpvVideo? player;
    bool disposed;
    public string Kind => "Home Assistant HLS";
    public bool Live => player?.Live ?? false;
    public string? Failure { get; private set; }

    public HlsVideo(Control host, Uri web, string token, string entity, double k1, double k2, string logName)
    {
        this.host = host; this.web = web; this.token = token; this.entity = entity; this.k1 = k1; this.k2 = k2; this.logName = logName;
    }

    public async void Start()
    {
        try
        {
            await using HaConnection c = await HaConnection.Open(web, token, CancellationToken.None);
            string path = (string?)(await c.Ask(new JsonObject { ["type"] = "camera/stream", ["entity_id"] = entity, ["format"] = "hls" }, CancellationToken.None))?["url"]
                ?? throw new Exception("no HLS address");
            if (disposed) return;
            player = new MpvVideo(host, new Uri(web, path).ToString(), k1, k2, Kind, logName);
            player.Start();
        }
        catch (Exception ex) { Failure = ex.GetBaseException().Message; }
    }

    public void Poll()
    {
        player?.Poll();
        if (player?.Failure != null) Failure = player.Failure;
    }

    public void Dispose()
    {
        disposed = true;
        player?.Dispose();
    }
}
