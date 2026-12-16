using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace CameraPopup;

// The Settings window: a page drawn by WebView2 (ui/settings.html), with this class doing the real work.
// The page never sees a saved token or key; it can only send a newly typed one here to be tested and stored.
sealed class SettingsWindow : Form
{
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attribute, ref int value, int size);

    readonly WebView2 web = new();
    readonly AppSettings settings;
    readonly string startView;
    readonly CancellationTokenSource closing = new();
    HaSnapshot? ha;
    List<UniFiCamera>? unifi;
    List<FoundCamera> found = new();
    readonly Dictionary<string, (int w, int h)> pictureSizes = new();
    string haStatus = "unknown";      // unknown, connected, refused, unreachable, none
    string? refusedToken;             // a token Home Assistant refused; not sent again
    bool busy;
    static readonly JsonSerializerOptions camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    public event Action? SettingsChanged;

    public SettingsWindow(AppSettings settings, string startView)
    {
        this.settings = settings;
        this.startView = startView;
        Text = "Camera Popup Settings";
        BackColor = Color.FromArgb(0x1d, 0x1d, 0x1f);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1200, 720);
        MinimumSize = new Size(960, 600);
        web.Dock = DockStyle.Fill;
        web.DefaultBackgroundColor = BackColor;
        Controls.Add(web);
        try { Icon = TrayIcons.AppIcon(); } catch { }
        Load += async (_, _) => await Start();
        FormClosed += (_, _) => closing.Cancel();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1;
        try { DwmSetWindowAttribute(Handle, 20, ref on, 4); } catch { }   // dark title bar
    }

    async Task Start()
    {
        CoreWebView2Environment env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppPaths.Data, "WebView2"));
        await web.EnsureCoreWebView2Async(env);
        CoreWebView2Settings s = web.CoreWebView2.Settings;
        s.AreDevToolsEnabled = Environment.GetEnvironmentVariable("CAMERAPOPUP_DEVTOOLS") == "1";
        s.AreDefaultContextMenusEnabled = false;
        s.IsStatusBarEnabled = false;
        s.IsZoomControlEnabled = false;
        s.AreBrowserAcceleratorKeysEnabled = false;
        web.CoreWebView2.SetVirtualHostNameToFolderMapping("settings.camerapopup", AppPaths.Ui, CoreWebView2HostResourceAccessKind.DenyCors);
        web.CoreWebView2.NewWindowRequested += (_, e) => e.Handled = true;
        web.CoreWebView2.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("https://settings.camerapopup/")) e.Cancel = true; };
        web.CoreWebView2.WebMessageReceived += async (_, e) => await OnMessage(e.WebMessageAsJson);
        web.CoreWebView2.Navigate("https://settings.camerapopup/settings.html#" + startView);
    }

    void Send(JsonObject m)
    {
        if (IsDisposed || web.CoreWebView2 == null) return;
        if (InvokeRequired) { BeginInvoke(() => Send(m)); return; }
        web.CoreWebView2.PostWebMessageAsJson(m.ToJsonString());
    }

    async Task OnMessage(string raw)
    {
        JsonNode? m = JsonNode.Parse(raw);
        string cmd = (string?)m?["cmd"] ?? "";
        int id = (int?)m?["id"] ?? 0;
        JsonObject reply = new() { ["reply"] = id };
        try
        {
            JsonNode? data = cmd switch
            {
                "state" => State(),
                "testHa" => await TestHa((string?)m!["address"] ?? "", (string?)m["token"] ?? ""),
                "testUniFi" => await TestUniFi((string?)m!["address"] ?? "", (string?)m["key"] ?? ""),
                "removeUniFi" => RemoveUniFi(),
                "discover" => await Discover(),
                "choose" => Choose(m!),
                "addByAddress" => AddByAddress((string?)m!["name"] ?? "", (string?)m["url"] ?? ""),
                "openHa" => OpenHa(),
                _ => throw new Exception("unknown request " + cmd),
            };
            reply["ok"] = true;
            reply["data"] = data;
        }
        catch (Exception ex)
        {
            reply["ok"] = false;
            reply["error"] = Plain(ex);
            reply["kind"] = ex switch { TokenRefusedException => "refused", UniFiKeyRefusedException => "refused", FormatException => "input", _ => "failed" };
            if (ex is not FormatException) AppPaths.Log("Settings: " + cmd + " failed: " + ex.GetBaseException().Message);
        }
        Send(reply);
    }

    static string Plain(Exception ex) => ex switch
    {
        TokenRefusedException => "Home Assistant refused this token. Check that you copied all of it. Home Assistant can block this PC after several refused tries, so it won't be tried again until you change it.",
        UniFiKeyRefusedException => "UniFi refused this key. Check that you copied all of it and that it was made for UniFi Protect.",
        FormatException f => f.Message,
        OperationCanceledException => "No answer in time. Check the address and that this PC can reach it.",
        System.Net.WebSockets.WebSocketException or HttpRequestException or System.Net.Sockets.SocketException => "Couldn't reach it at that address. Check the address and that it's turned on.",
        _ => ex.GetBaseException().Message,
    };

    JsonObject State() => new()
    {
        ["firstRun"] = !settings.SetupDone,
        ["homeAssistant"] = settings.HomeAssistant,
        ["hasToken"] = Secrets.Has(Secrets.HomeAssistantFile),
        ["unifi"] = settings.UniFi,
        ["hasUniFiKey"] = Secrets.Has(Secrets.UniFiFile),
        ["haStatus"] = haStatus,
        ["cameras"] = JsonSerializer.SerializeToNode(settings.Cameras.Select(c => new { c.Id, c.Name, c.HaEntity, hasDirect = c.DirectUrl != null || c.UniFiId != null }), camel),
    };

    void Busy()
    {
        if (busy) throw new Exception("Still working on the last request.");
        busy = true;
    }

    async Task<JsonNode?> TestHa(string address, string typedToken)
    {
        Uri web = HaConnection.ParseAddress(address);
        string? token = typedToken.Trim().Length > 0 ? typedToken.Trim() : Secrets.Read(Secrets.HomeAssistantFile);
        if (token == null) throw new FormatException("Paste a long-lived access token. In Home Assistant, click your name, then Security, then Create token.");
        if (token == refusedToken) throw new TokenRefusedException();
        Busy();
        try
        {
            await using HaConnection c = await HaConnection.Open(web, token, closing.Token);
            ha = await HaSnapshot.Read(c, closing.Token);
            haStatus = "connected";
            settings.HomeAssistant = web.ToString().TrimEnd('/');
            if (typedToken.Trim().Length > 0) Secrets.Write(Secrets.HomeAssistantFile, token);
            settings.Save();
            SettingsChanged?.Invoke();
            AppPaths.Log("Settings: connected to Home Assistant " + ha.Version);
            found = Discovery.Find(ha, settings, unifi);
            return new JsonObject
            {
                ["version"] = ha.Version,
                ["cameras"] = found.Count,
                ["sensors"] = found.Count(f => f.Motion.Count + f.Doorbell.Count > 0),
                ["doorbells"] = found.Count(f => f.Doorbell.Count > 0),
                ["doors"] = found.Count(f => f.Suggestion != null),
                ["address"] = settings.HomeAssistant,
            };
        }
        catch (TokenRefusedException)
        {
            refusedToken = token;
            haStatus = "refused";
            AppPaths.Log("Settings: Home Assistant refused the token. Not retrying.");
            throw;
        }
        catch (Exception ex) when (ex is not FormatException)
        {
            haStatus = "unreachable";
            throw;
        }
        finally { busy = false; }
    }

    async Task<JsonNode?> TestUniFi(string address, string typedKey)
    {
        string host = UniFiProtect.NormalAddress(address);
        string? key = typedKey.Trim().Length > 0 ? typedKey.Trim() : Secrets.Read(Secrets.UniFiFile);
        if (key == null) throw new FormatException("Paste a UniFi API key. In UniFi, look under Settings, Control Plane, Integrations.");
        Busy();
        try
        {
            (string version, List<UniFiCamera> cams) = await UniFiProtect.Read(host, key, closing.Token);
            unifi = cams;
            settings.UniFi = host;
            if (typedKey.Trim().Length > 0) Secrets.Write(Secrets.UniFiFile, key);
            settings.Save();
            SettingsChanged?.Invoke();
            if (ha != null) found = Discovery.Find(ha, settings, unifi);
            int matched = ha == null ? -1 : found.Count(f => f.UniFi != null);
            return new JsonObject
            {
                ["version"] = version,
                ["cameras"] = cams.Count,
                ["withVideo"] = cams.Count(c => c.Streams.Count > 0),
                ["withoutVideo"] = new JsonArray(cams.Where(c => c.Streams.Count == 0).Select(c => (JsonNode)c.Name).ToArray()),
                ["matched"] = matched,
            };
        }
        finally { busy = false; }
    }

    JsonNode? RemoveUniFi()
    {
        settings.UniFi = null;
        Secrets.Delete(Secrets.UniFiFile);
        unifi = null;
        foreach (CameraSettings c in settings.Cameras) c.UniFiId = null;
        settings.Save();
        SettingsChanged?.Invoke();
        if (ha != null) found = Discovery.Find(ha, settings, unifi);
        return null;
    }

    async Task<JsonNode?> Discover()
    {
        if (ha == null)
        {
            if (settings.HomeAssistant == null || !Secrets.Has(Secrets.HomeAssistantFile)) throw new FormatException("Connect to Home Assistant first.");
            await TestHa(settings.HomeAssistant, "");
        }
        if (unifi == null && settings.UniFi != null && Secrets.Has(Secrets.UniFiFile))
        {
            try { unifi = (await UniFiProtect.Read(settings.UniFi, Secrets.Read(Secrets.UniFiFile)!, closing.Token)).cameras; }
            catch (Exception ex) { AppPaths.Log("Settings: UniFi not available: " + ex.GetBaseException().Message); }
        }
        found = Discovery.Find(ha!, settings, unifi);
        _ = LoadPictures(found.Select(f => f.PictureEntity).Where(p => p != null).Distinct().ToList()!);
        JsonArray list = new();
        foreach (FoundCamera f in found)
        {
            bool isNew = f.ExistingId == null && !settings.Hidden.Contains(f.Key);
            list.Add(new JsonObject
            {
                ["key"] = f.Key,
                ["name"] = f.Name,
                ["picture"] = f.PictureEntity,
                ["motion"] = f.Motion.Count > 0,
                ["doorbell"] = f.Doorbell.Count > 0,
                ["namesake"] = f.SensorsFromNamesake,
                ["suggestion"] = f.Suggestion?.Name,
                ["button"] = f.ExistingId != null ? settings.Cameras.FirstOrDefault(c => c.Id == f.ExistingId)?.Button is { Confirmed: true } b ? b.Label : null : null,
                ["video"] = f.UniFi != null && f.UniFi.Streams.Count > 0 ? "unifi" : f.StreamTypes.Contains("web_rtc") ? "webrtc" : "hls",
                ["unifiNoStream"] = f.UniFi != null && f.UniFi.Streams.Count == 0,
                ["maybeSameAs"] = f.MaybeSameAs == null ? null : found.FirstOrDefault(x => x.Key == f.MaybeSameAs)?.Key,
                ["merged"] = f.Merged.Count,
                // an unanswered "same camera?" stays unticked, so one camera can't pop up twice
                ["chosen"] = f.ExistingId != null || (isNew && !settings.SetupDone && f.MaybeSameAs == null && f.Motion.Count + f.Doorbell.Count > 0),
                ["source"] = SourceName(f.Platform),
                ["existing"] = f.ExistingId != null,
            });
        }
        return new JsonObject
        {
            ["cameras"] = list,
            ["manual"] = JsonSerializer.SerializeToNode(settings.Cameras.Where(c => c.HaEntity == null && !found.Any(f => f.ExistingId == c.Id)).Select(c => new { c.Id, c.Name }), camel),
        };
    }

    static string SourceName(string? platform) => platform switch
    {
        "unifiprotect" => "UniFi Protect",
        "ring" => "Ring",
        "generic" => "a camera address in Home Assistant",
        "mqtt" => "MQTT",
        "onvif" => "ONVIF",
        "reolink" => "Reolink",
        "frigate" => "Frigate",
        "nest" => "Google Nest",
        "blink" => "Blink",
        null or "" => "Home Assistant",
        _ => char.ToUpperInvariant(platform[0]) + platform[1..].Replace('_', ' '),
    };

    async Task LoadPictures(List<string> entities)
    {
        string? token = Secrets.Read(Secrets.HomeAssistantFile);
        if (token == null || settings.HomeAssistant == null) return;
        Uri web = new(settings.HomeAssistant);
        foreach (string e in entities)
        {
            (byte[] data, string type)? p = await HaPictures.Get(web, token, e, closing.Token);
            if (closing.IsCancellationRequested) return;
            if (p == null) { Send(new JsonObject { ["event"] = "picture", ["entity"] = e }); continue; }
            try
            {
                using MemoryStream ms = new(p.Value.data);
                using Image img = Image.FromStream(ms);
                pictureSizes[e] = (img.Width, img.Height);
            }
            catch { }
            Send(new JsonObject { ["event"] = "picture", ["entity"] = e, ["url"] = "data:" + p.Value.type + ";base64," + Convert.ToBase64String(p.Value.data) });
        }
    }

    JsonNode? Choose(JsonNode m)
    {
        List<string> keys = m["keys"]?.AsArray().Select(k => (string?)k ?? "").ToList() ?? new();
        foreach (JsonNode? p in m["same"]?.AsArray() ?? new JsonArray()) settings.Same.Add(p!.AsArray().Select(x => (string?)x ?? "").ToList());
        foreach (JsonNode? p in m["notSame"]?.AsArray() ?? new JsonArray()) settings.NotSame.Add(p!.AsArray().Select(x => (string?)x ?? "").ToList());
        if (ha != null) found = Discovery.Find(ha, settings, unifi);   // a "same camera" answer merges two cards
        // a merged card's key may have gone: its partner's key stands for both
        Discovery.Apply(settings, found, keys, pictureSizes);
        settings.Save();
        SettingsChanged?.Invoke();
        AppPaths.Log("Settings: cameras chosen: " + string.Join(", ", settings.Cameras.Select(c => c.Name)));
        return State();
    }

    JsonNode? AddByAddress(string name, string url)
    {
        name = name.Trim();
        url = url.Trim();
        if (name.Length == 0) throw new FormatException("Give the camera a name, such as Back Yard.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? u) || (u.Scheme != "rtsp" && u.Scheme != "rtsps"))
            throw new FormatException("The address should start with rtsp:// or rtsps://. Your camera's app or manual shows it.");
        string id = CameraSettings.MakeId(name);
        for (int n = 2; settings.Cameras.Any(c => c.Id == id); n++) id = CameraSettings.MakeId(name) + "-" + n;
        settings.Cameras.Add(new CameraSettings { Id = id, Name = name, DirectUrl = url, Video = VideoSource.Direct, Hold = HoldMode.Seconds });
        settings.Save();
        SettingsChanged?.Invoke();
        return State();
    }

    JsonNode? OpenHa()
    {
        if (settings.HomeAssistant != null && Uri.TryCreate(settings.HomeAssistant, UriKind.Absolute, out Uri? u) && (u.Scheme == "http" || u.Scheme == "https"))
            Process.Start(new ProcessStartInfo(u.ToString()) { UseShellExecute = true });
        return null;
    }
}
