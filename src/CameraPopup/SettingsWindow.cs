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

    readonly IAppControl app;
    WebRtcSignal? preview;

    public SettingsWindow(AppSettings settings, string startView, IAppControl app)
    {
        this.settings = settings;
        this.app = app;
        this.startView = startView;
        Text = "Camera Popup Settings";
        BackColor = Color.FromArgb(0x1d, 0x1d, 0x1f);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1200, 720);
        MinimumSize = new Size(960, 600);
        web.Dock = DockStyle.Fill;
        web.DefaultBackgroundColor = BackColor;
        Controls.Add(web);
        try { Icon = TrayIcons.WindowIcon(); } catch { }
        Load += async (_, _) => await Start();
        FormClosed += (_, _) => { closing.Cancel(); preview?.Dispose(); };
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int on = 1;
        try { DwmSetWindowAttribute(Handle, 20, ref on, 4); } catch { }   // dark title bar
    }

    async Task Start()
    {
        await web.EnsureCoreWebView2Async(await WebViews.Environment());
        WebViews.Lock(web.CoreWebView2, "settings");
        // the page's files change with each version; never run an old cached copy
        try { await web.CoreWebView2.Profile.ClearBrowsingDataAsync(CoreWebView2BrowsingDataKinds.DiskCache); } catch { }
        web.CoreWebView2.WebMessageReceived += async (_, e) => await OnMessage(e.WebMessageAsJson);
        web.CoreWebView2.Navigate("https://settings.camerapopup/settings.html#" + startView);
    }

    void Send(JsonObject m)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(() => Send(m)); } catch (InvalidOperationException) { } return; }
        if (web.CoreWebView2 == null) return;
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
                "cameras" => await CamerasFresh(),
                "doors" => await Doors(),
                "talkSupport" => await TalkSupport((string?)m!["entity"] ?? ""),
                "saveCamera" => SaveCamera(m!["camera"]!),
                "removeCamera" => RemoveCamera((string?)m!["id"] ?? ""),
                "testCamera" => TestCamera(m!["camera"]!),
                "previewStart" => await PreviewStart((string?)m!["entity"] ?? ""),
                "previewStop" => PreviewStop(),
                "preview" => await PreviewMessage(m!["msg"]!),
                "popups" => Popups(),
                "setPopups" => SetPopups(m!),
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
        ["haStatus"] = haStatus == "unknown" ? app.HaStatus : haStatus,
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

    // The running app linked cameras by itself: the page reloads its list if nothing is being edited
    public void CamerasChanged() => Send(new JsonObject { ["event"] = "camerasChanged" });

    // ---------- Cameras screen ----------
    // Opening the screen picks up person and vehicle sensors added in Home Assistant since the camera was set up
    async Task<JsonNode?> CamerasFresh()
    {
        try
        {
            if (ha == null && settings.HomeAssistant != null && Secrets.Has(Secrets.HomeAssistantFile)) await TestHa(settings.HomeAssistant, "");
            if (ha != null && settings.Cameras.Aggregate(false, (any, c) => Discovery.UpdateDetections(c, ha) | any))
            {
                foreach (CameraSettings c in settings.Cameras.Where(c => c.Detect != Detect.AnyMotion && c.People.Count + c.Vehicles.Count == 0)) c.Detect = Detect.AnyMotion;
                settings.Save();
                SettingsChanged?.Invoke();
            }
        }
        catch (Exception ex) { AppPaths.Log("Settings: couldn't check for person and vehicle sensors: " + ex.GetBaseException().Message); }
        return Cameras();
    }

    JsonNode? Cameras()
    {
        JsonArray list = new();
        foreach (CameraSettings c in settings.Cameras)
        {
            JsonObject o = JsonSerializer.SerializeToNode(c, AppSettings.json)!.AsObject();
            string? pic = c.Picture ?? (c.HaEntity != null && !(c.HaEntity.Contains("live_view")) ? c.HaEntity : null);
            o["picture"] = pic;
            o["motionCanEnd"] = c.Motion.Concat(c.People).Concat(c.Vehicles).Any(x => !x.StartsWith("event."));
            o["hasUniFi"] = c.UniFiId != null && settings.UniFi != null;
            o["unifiAddressKnown"] = c.UniFiId != null && app.DirectUrlFor(c) != c.DirectUrl;
            o["route"] = Route(c);
            list.Add(o);
        }
        _ = LoadPictures(settings.Cameras.Select(c => c.Picture ?? (c.HaEntity != null && !c.HaEntity.Contains("live_view") ? c.HaEntity : null)).Where(p => p != null).Distinct().ToList()!);
        return new JsonObject { ["cameras"] = list, ["hasMpv"] = app.HasMpv, ["unifi"] = settings.UniFi != null };
    }

    // What "Automatic" will use for this camera, in plain words
    string Route(CameraSettings c)
    {
        bool unifi = c.UniFiId != null && app.DirectUrlFor(c) != null && app.DirectUrlFor(c) != c.DirectUrl;
        if (unifi) return "UniFi direct (about 0.3 seconds)";
        if (c.HaEntity != null) return "Home Assistant (about 1 to 3 seconds)";
        if (c.DirectUrl != null) return "its direct address";
        return "nothing yet";
    }

    async Task<JsonNode?> Doors()
    {
        if (ha == null)
        {
            if (settings.HomeAssistant == null || !Secrets.Has(Secrets.HomeAssistantFile)) return new JsonArray();
            await TestHa(settings.HomeAssistant, "");
        }
        HashSet<string> tracked = ha!.Entities.Where(e => e.Domain == "device_tracker" && e.DeviceId != null).Select(e => e.DeviceId!).ToHashSet();
        return new JsonArray(ha.Entities
            .Where(e => !e.Hidden && (e.Domain == "lock" || (e.Domain == "cover" && e.DeviceClass is "garage" or "gate" or "door")))
            .Where(e => e.DeviceId == null || !tracked.Contains(e.DeviceId))   // cars and phones aren't offered
            .OrderBy(e => e.Name)
            .Select(e => (JsonNode)new JsonObject { ["entity"] = e.EntityId, ["name"] = e.Name, ["kind"] = e.Domain })
            .ToArray());
    }

    // Whether Home Assistant offers two-way audio for this camera (for Ring, its Labs "Two-way audio" switch must be on)
    async Task<JsonNode?> TalkSupport(string entity)
    {
        string? token = Secrets.Read(Secrets.HomeAssistantFile);
        if (settings.HomeAssistant == null || token == null || !settings.Cameras.Any(c => c.HaEntity == entity)) return new JsonObject { ["supported"] = false };
        await using HaConnection c = await HaConnection.Open(new Uri(settings.HomeAssistant), token, closing.Token);
        JsonNode? r;
        try { r = await c.Ask(new JsonObject { ["type"] = "camera/capabilities", ["entity_id"] = entity }, closing.Token); }
        catch (HaCommandException) { return new JsonObject { ["supported"] = false }; }
        return new JsonObject { ["supported"] = (bool?)r?["two_way_audio"] == true };
    }

    // Reads the editable parts of a camera from the page. Everything else stays as it was.
    CameraSettings Edited(JsonNode n, out CameraSettings original)
    {
        string id = (string?)n["id"] ?? "";
        original = settings.Cameras.FirstOrDefault(c => c.Id == id) ?? throw new Exception("That camera is no longer in Settings.");
        CameraSettings c = JsonSerializer.Deserialize<CameraSettings>(JsonSerializer.Serialize(original, AppSettings.json), AppSettings.json)!;
        CameraSettings p = JsonSerializer.Deserialize<CameraSettings>(n.ToJsonString(), AppSettings.json)!;
        c.ShowWhen = p.ShowWhen;
        c.Detect = p.Detect switch
        {
            Detect.People when c.People.Count > 0 => Detect.People,
            Detect.Vehicles when c.Vehicles.Count > 0 => Detect.Vehicles,
            Detect.PeopleOrVehicles when c.People.Count > 0 && c.Vehicles.Count > 0 => Detect.PeopleOrVehicles,
            _ => Detect.AnyMotion,
        };
        c.Height = Math.Clamp(p.Height, 0.12, 0.7);
        c.LensK1 = Math.Clamp(p.LensK1, -0.6, 0);
        c.LensK2 = Math.Clamp(p.LensK2, -0.06, 0);
        c.Video = p.Video;
        c.Hold = p.Hold;
        c.HoldSeconds = p.HoldSeconds is 30 or 60 ? p.HoldSeconds : 30;
        string? url = p.DirectUrl?.Trim();
        if (c.Video == VideoSource.Direct || !string.IsNullOrEmpty(url))
        {
            if (string.IsNullOrEmpty(url) && c.Video == VideoSource.Direct && c.UniFiId == null)
                throw new FormatException("Type the camera's direct address, starting with rtsp:// or rtsps://.");
            if (!string.IsNullOrEmpty(url) && url != original.DirectUrl && (!Uri.TryCreate(url, UriKind.Absolute, out Uri? u) || (u.Scheme != "rtsp" && u.Scheme != "rtsps")))
                throw new FormatException("The direct address should start with rtsp:// or rtsps://.");
        }
        c.DirectUrl = string.IsNullOrEmpty(url) ? null : url;
        if (c.Video == VideoSource.HomeAssistant && c.HaEntity == null) throw new FormatException("This camera isn't in Home Assistant, so its video has to come from a direct address.");
        if (p.Button is { Enabled: true } b && b.Entity.Length > 0)
        {
            bool same = original.Button != null && original.Button.Entity == b.Entity;
            ButtonSettings nb = same ? original.Button! : ButtonSettings.For(b.Entity, (string?)n["button"]?["name"] ?? "");
            nb.Enabled = true;
            nb.Confirmed = true;   // switching it on is the user's confirmation
            c.Button = nb;
        }
        else if (c.Button != null) c.Button.Enabled = false;
        c.Talk = p.Talk && c.HaEntity != null;
        return c;
    }

    JsonNode? SaveCamera(JsonNode n)
    {
        CameraSettings c = Edited(n, out CameraSettings original);
        if (Math.Abs(c.Height - original.Height) > 0.001) app.ResetSize(c.Name);   // the slider wins over a dragged size
        settings.Cameras[settings.Cameras.IndexOf(original)] = c;
        settings.Save();
        SettingsChanged?.Invoke();
        AppPaths.Log("Settings: saved " + c.Name);
        return Cameras();
    }

    JsonNode? RemoveCamera(string id)
    {
        CameraSettings? c = settings.Cameras.FirstOrDefault(x => x.Id == id);
        if (c == null) return Cameras();
        settings.Cameras.Remove(c);
        if (c.HaEntity != null && !settings.Hidden.Contains(c.HaEntity)) settings.Hidden.Add(c.HaEntity);
        app.ResetSize(c.Name);
        settings.Save();
        SettingsChanged?.Invoke();
        AppPaths.Log("Settings: removed " + c.Name);
        return Cameras();
    }

    // Tests what's on screen now, saved or not
    JsonNode? TestCamera(JsonNode n)
    {
        CameraSettings c = Edited(n, out _);
        app.Test(c);
        return null;
    }

    // ---------- live preview: Home Assistant WebRTC straight into this page ----------
    async Task<JsonNode?> PreviewStart(string entity)
    {
        PreviewStop();
        string? token = Secrets.Read(Secrets.HomeAssistantFile);
        if (settings.HomeAssistant == null || token == null || !settings.Cameras.Any(c => c.HaEntity == entity))
            throw new FormatException("Live preview needs the camera to be in Home Assistant.");
        WebRtcSignal s = new(new Uri(settings.HomeAssistant), token, entity,
            m => Send(new JsonObject { ["event"] = "preview", ["msg"] = m }),
            why => Send(new JsonObject { ["event"] = "previewFailed", ["why"] = why }));
        preview = s;
        await s.Begin(0, 0);   // the page applies the fisheye setting itself, so the slider shows at once
        return null;
    }

    JsonNode? PreviewStop()
    {
        preview?.Dispose();
        preview = null;
        return null;
    }

    async Task<JsonNode?> PreviewMessage(JsonNode msg)
    {
        if (preview != null) await preview.FromPage(msg);
        return null;
    }

    // ---------- Pop-ups screen ----------
    JsonNode? Popups()
    {
        (int side, int end, bool custom) = app.Location;
        return new JsonObject
        {
            ["side"] = side, ["end"] = end, ["custom"] = custom,
            ["monitors"] = new JsonArray(app.Monitors.Select(x => (JsonNode)new JsonObject { ["id"] = x.id, ["label"] = x.label }).ToArray()),
            ["monitor"] = app.Monitor,
            ["startup"] = app.StartsWithWindows, ["canStartup"] = app.CanSetStartup,
            ["paused"] = app.Paused,
            ["updates"] = settings.CheckForUpdates,
        };
    }

    JsonNode? SetPopups(JsonNode m)
    {
        if (m["side"] != null) app.SetLocation(Math.Clamp((int)m["side"]!, -1, 1), Math.Clamp((int)m["end"]!, -1, 1));
        if ((string?)m["monitor"] is string mon) app.SetMonitor(mon);
        if (m["startup"] != null) app.SetStartup((bool)m["startup"]!);
        if (m["paused"] != null) app.Paused = (bool)m["paused"]!;
        if (m["updates"] != null) { settings.CheckForUpdates = (bool)m["updates"]!; settings.Save(); }
        if (m["resetSizes"] != null) app.ResetSize(null);
        return Popups();
    }

    JsonNode? OpenHa()
    {
        if (settings.HomeAssistant != null && Uri.TryCreate(settings.HomeAssistant, UriKind.Absolute, out Uri? u) && (u.Scheme == "http" || u.Scheme == "https"))
            Process.Start(new ProcessStartInfo(u.ToString()) { UseShellExecute = true });
        return null;
    }
}
