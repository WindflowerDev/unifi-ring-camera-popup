using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CameraPopup;

// settings.json. Version 1.1 and earlier used cameras.json, which is read once and kept as it was.
class AppSettings
{
    public int Version { get; set; } = 2;
    public string? HomeAssistant { get; set; }     // http://host:8123 (the websocket address is worked out from it)
    public string? UniFi { get; set; }             // console address, optional
    public int Seconds { get; set; } = 30;
    public bool CheckForUpdates { get; set; } = true;
    public bool SetupDone { get; set; }            // false until cameras have been chosen once; until then Settings opens at start
    public bool CodeUpdates { get; set; }          // "autoUpdate" from 1.1, kept so it isn't lost
    public List<CameraSettings> Cameras { get; set; } = new();
    public List<string> Hidden { get; set; } = new();      // cameras the user left unticked, so they aren't offered as new every time
    public List<List<string>> NotSame { get; set; } = new(); // pairs the user said are different cameras
    public List<List<string>> Same { get; set; } = new();    // pairs the user said are one camera

    internal static readonly JsonSerializerOptions json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,   // a hand-edited "unifi" still counts
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static AppSettings Load()
    {
        if (File.Exists(AppPaths.SettingsFile))
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile), json) ?? new AppSettings();
        if (File.Exists(AppPaths.LegacyConfigFile))
        {
            AppSettings s = FromLegacy(File.ReadAllText(AppPaths.LegacyConfigFile));
            AppPaths.Log("Read settings from cameras.json (version 1.1). They will be saved in settings.json from now on.");
            return s;
        }
        return new AppSettings();
    }

    public void Save()
    {
        string tmp = AppPaths.SettingsFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, json));
        File.Move(tmp, AppPaths.SettingsFile, true);
    }

    public string ToJson() => JsonSerializer.Serialize(this, json);

    // ws://host:8123/api/websocket -> http://host:8123
    public static string? WebAddressFromWebsocket(string? ws)
    {
        if (string.IsNullOrWhiteSpace(ws)) return null;
        if (!Uri.TryCreate(ws.Trim(), UriKind.Absolute, out Uri? u)) return ws;
        string scheme = u.Scheme == "wss" ? "https" : u.Scheme == "ws" ? "http" : u.Scheme;
        return scheme + "://" + u.Authority;
    }

    public static AppSettings FromLegacy(string text)
    {
        JsonNode root = JsonNode.Parse(text) ?? throw new Exception("cameras.json is empty");
        AppSettings s = new()
        {
            HomeAssistant = WebAddressFromWebsocket((string?)root["homeAssistant"]),
            Seconds = (int?)root["seconds"] ?? 30,
            CodeUpdates = (bool?)root["autoUpdate"] ?? false,
            SetupDone = true,   // an existing user: start quietly as before
        };
        foreach (JsonNode? n in root["cameras"]?.AsArray() ?? new JsonArray())
        {
            if (n == null) continue;
            string name = (string?)n["name"] ?? "Camera";
            List<string> triggers = n["triggers"]?.AsArray().Select(t => (string?)t ?? "").Where(t => t != "").ToList() ?? new();
            CameraSettings c = new()
            {
                Id = CameraSettings.MakeId(name),
                Name = name,
                DirectUrl = (string?)n["stream"],
                Video = VideoSource.Direct,   // 1.1 only knew direct addresses; Automatic can be chosen in Settings
                Motion = triggers.Where(t => !LooksLikeDoorbell(t)).ToList(),
                Doorbell = triggers.Where(LooksLikeDoorbell).ToList(),
                Hold = (bool?)n["untilMotionStops"] == true ? HoldMode.UntilMotionStops : HoldMode.Seconds,
                Aspect = (double?)n["aspect"] ?? 16 / 9.0,
                Height = (double?)n["height"] ?? 0.25,
                Priority = (int?)n["priority"] ?? 1,
                StartupSeconds = (int?)n["startupSeconds"] ?? 2,
                LensK1 = (double?)n["lensK1"] ?? 0,
                LensK2 = (double?)n["lensK2"] ?? 0,
            };
            c.ShowWhen = c.Doorbell.Count > 0 && c.Motion.Count > 0 ? ShowWhen.Both : c.Doorbell.Count > 0 ? ShowWhen.Doorbell : ShowWhen.Motion;
            JsonNode? a = n["action"];
            if (a != null)
                c.Button = new ButtonSettings
                {
                    Enabled = true, Confirmed = true,   // the user set it up by hand
                    Entity = (string?)a["entity"] ?? "", Service = (string?)a["service"] ?? "",
                    Label = (string?)a["label"] ?? "", Busy = (string?)a["busy"] ?? "", Done = (string?)a["done"] ?? "",
                    ReadyState = (string?)a["readyState"] ?? "", DoneState = (string?)a["doneState"] ?? "",
                };
            s.Cameras.Add(c);
        }
        return s;
    }

    // Goes by the name only. "ding" must be a whole word (not Landing or Building), and "doorbell" must be what the
    // sensor is, not just the camera's name (doorbell_motion and doorbell_is_dark aren't presses).
    public static bool LooksLikeDoorbell(string entity)
    {
        string e = System.Text.RegularExpressions.Regex.Replace(entity.ToLowerInvariant(), @"_\d+$", "");   // Home Assistant adds _2 to a name already in use
        if (e.EndsWith("_motion")) return false;
        return e.Split('.', '_').Contains("ding")
            || System.Text.RegularExpressions.Regex.IsMatch(e, @"(doorbell(_(ring|ringing|rang|button|chime))?|[._]ring_button|_press|_pressed)$");
    }
}

enum VideoSource { Automatic, HomeAssistant, Direct }
enum ShowWhen { Motion, Doorbell, Both }
enum HoldMode { UntilMotionStops, Seconds }
enum Detect { AnyMotion, People, Vehicles, PeopleOrVehicles }   // which motion makes it pop up (smart detections, e.g. UniFi)

class CameraSettings
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? HaEntity { get; set; }           // live camera entity in Home Assistant
    public string? HaDevice { get; set; }
    public string? Picture { get; set; }            // entry used for still pictures in Settings
    public string? UniFiId { get; set; }            // camera id in UniFi Protect, when matched
    public string? DirectUrl { get; set; }          // rtsp:// or rtsps:// typed by the user or kept from 1.1
    public VideoSource Video { get; set; } = VideoSource.Automatic;
    public ShowWhen ShowWhen { get; set; } = ShowWhen.Both;
    public List<string> Motion { get; set; } = new();
    public List<string> Doorbell { get; set; } = new();
    public Detect Detect { get; set; } = Detect.AnyMotion;
    public List<string> People { get; set; } = new();     // "person detected" sensors on this camera
    public List<string> Vehicles { get; set; } = new();   // "vehicle detected" sensors on this camera
    public HoldMode Hold { get; set; } = HoldMode.UntilMotionStops;
    public int HoldSeconds { get; set; } = 30;
    public double Aspect { get; set; } = 16 / 9.0;
    public double Height { get; set; } = 0.25;      // share of the screen height
    public int Priority { get; set; } = 1;
    public int StartupSeconds { get; set; } = 2;
    public double LensK1 { get; set; }
    public double LensK2 { get; set; }
    public ButtonSettings? Button { get; set; }
    public bool Talk { get; set; }                  // Talk button on the pop-up (Home Assistant two-way audio)

    // The sensors whose motion makes this camera pop up. Falls back to any motion when the chosen sensors are gone.
    public List<string> MotionTriggers()
    {
        List<string> t = Detect switch
        {
            Detect.People => People.ToList(),
            Detect.Vehicles => Vehicles.ToList(),
            Detect.PeopleOrVehicles => People.Concat(Vehicles).ToList(),
            _ => Motion.ToList(),
        };
        return t.Count > 0 ? t : Motion.ToList();
    }

    public static string MakeId(string name)
    {
        string id = new string(name.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        return id.Length == 0 ? "camera" : id;
    }
}

class ButtonSettings
{
    public bool Enabled { get; set; }
    public bool Confirmed { get; set; }   // a suggestion stays off until the user confirms it
    public string Entity { get; set; } = "";
    public string Service { get; set; } = "";
    public string Label { get; set; } = "";
    public string Busy { get; set; } = "";
    public string Done { get; set; } = "";
    public string ReadyState { get; set; } = "";
    public string DoneState { get; set; } = "";

    public static ButtonSettings For(string entity, string name)
    {
        bool isLock = entity.StartsWith("lock.");
        string what = isLock ? "Door" : name.ToLowerInvariant().Contains("gate") ? "Gate" : "Garage";
        return new ButtonSettings
        {
            Entity = entity,
            Service = isLock ? "lock.unlock" : "cover.open_cover",
            Label = isLock ? "Unlock " + what : "Open " + what,
            Busy = isLock ? "Unlocking..." : "Opening...",
            Done = isLock ? what + " is unlocked" : what + " is open",
            ReadyState = isLock ? "locked" : "closed",
            DoneState = isLock ? "unlocked" : "open",
        };
    }
}
